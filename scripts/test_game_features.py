"""Run the optional-dependency matrix in standalone game repositories."""
import hashlib
import json
import os
import platform
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

from build_native import desktop_library, native_revision, toolchain
from game_files import Changes, exclusive
from game_native import host_library, native_files, valid_native
from new_game import ROOT
from server import local_run
from test_new_game import cli, run
from verify_game_editor import install_physics_guide

SCENE = "Unity/Assets/StreamingAssets/game.scenario.json"
GAME = "Framework/scripts/game.py"
ORIGIN = "https://framework.invalid/sdk.git"
LEGACY = "52d4f6d"


def write_json(path, value):
    path.write_bytes((json.dumps(value, indent=2) + "\n").encode())


def rejected(root, *args, env=None):
    result = subprocess.run([sys.executable, GAME, *args], cwd=root, env=env, capture_output=True)
    if not result.returncode:
        raise AssertionError(f"Expected failure: {args}")
    return result.stderr.decode(errors="replace")


def roundtrip(game, score, tag):
    run(game, "dotnet", "build", "Runner")
    replay, snapshot = tag + ".replay.json", tag + ".snapshot.json"
    output = cli(game, "run", "--scenario", SCENE, "--seed", "0", "--commands", "click.commands.json",
                 "--replay-out", replay, "--snapshot-out", snapshot)
    assert output["observation"] == score
    assert cli(game, "replay", "--input", replay)["observation"] == score
    assert cli(game, "run", "--snapshot", snapshot, "--commands", "click.commands.json")["observation"] == score * 2


class ManifestReadTests(unittest.TestCase):
    def test_retry_sharing_violation_only_until_deadline(self):
        path = mock.Mock()
        path.read_text.side_effect = [PermissionError(), '{"state":"stopped"}']
        with mock.patch.object(local_run.time, "sleep") as sleep:
            self.assertEqual(local_run.load(path), {"state": "stopped"})
            sleep.assert_called_once_with(0.02)

        path.read_text.side_effect = PermissionError()
        with mock.patch.object(local_run.time, "monotonic", side_effect=[0, 2]):
            with self.assertRaises(PermissionError):
                local_run.load(path)

        path.read_text.side_effect = FileNotFoundError()
        with self.assertRaises(FileNotFoundError):
            local_run.load(path)


class SaveFeatureTests(unittest.TestCase):
    def test_add_and_prepare_save(self):
        with tempfile.TemporaryDirectory(prefix="save-") as folder:
            parent = Path(folder).resolve()
            game = parent / "Story"
            run(parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(game),
                "--non-interactive", "--framework-url", ORIGIN)
            package = "com.ainative.unitycore.save"
            manifest = game / "Unity/Packages/manifest.json"
            self.assertNotIn(package, json.loads(manifest.read_bytes())["dependencies"])
            run(game, sys.executable, GAME, "add", "save")
            installed = manifest.read_bytes()
            self.assertIn(package, json.loads(installed)["dependencies"])
            self.assertTrue((game / "Unity/Assets/PlayerSave/ScoreProgress.cs").is_file())
            plugin = game / "Unity/Assets/Plugins/Framework/AiNative.Save.Storage.dll"
            self.assertTrue((plugin.parent / "Editor/AiNative.Save.Tools.dll").is_file())
            self.assertFalse((plugin.parent / "AiNative.Save.Tools.dll").exists())
            self.assertTrue(plugin.is_file())
            plugin.unlink()
            run(game, sys.executable, GAME, "prepare")
            self.assertTrue(plugin.is_file())
            self.assertEqual(installed, manifest.read_bytes())


class LocalizationFeatureTests(unittest.TestCase):
    def test_localization_opt_in_and_incremental_install(self):
        with tempfile.TemporaryDirectory(prefix="text-") as folder:
            parent = Path(folder).resolve()
            for enabled in (False, True):
                game = parent / ("Texts" if enabled else "Plain")
                run(parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(game),
                    "--non-interactive", "--framework-url", ORIGIN,
                    *(["--mode", "multiplayer", "--localization"] if enabled else []))
                book = game / "Localization/Strings.xlsx"
                resources = game / "Unity/Assets/Resources/AiNativeLocalization.json"
                dll = game / "Unity/Assets/Plugins/Framework/AiNative.Localization.dll"
                keys = game / "Unity/Assets/Game/TextKeys.g.cs"
                self.assertEqual([enabled] * 4, [p.exists() for p in (book, resources, dll, keys)])
                if not enabled:
                    run(game, sys.executable, GAME, "add", "localization", "--non-interactive")
                manifest = json.loads((game / "Unity/Packages/manifest.json").read_bytes())["dependencies"]
                self.assertIn("com.ainative.unity.localization", manifest)
                self.assertEqual(enabled, "com.ainative.unitycore.network" in manifest)
                self.assertEqual(["zh-CN", "en"], json.loads(resources.read_bytes())["Languages"])
                self.assertIn("Score(GameLanguage", keys.read_text(encoding="utf-8"))
                self.assertTrue(dll.is_file())
                before = book.read_bytes(), resources.read_bytes()
                run(game, sys.executable, GAME, "prepare")
                self.assertEqual(before, (book.read_bytes(), resources.read_bytes()))
                run(game, "git", "check-ignore", "Localization/.localization.lock")
                resources.write_bytes(b"{}")
                error = rejected(game, "build", "--target", "macos", "--output", str(parent / "never"))
                self.assertIn("stale", error)
                resources.write_bytes(before[1])
                keys.write_text("// own version", encoding="utf-8")
                self.assertIn("Manual TextKeys", rejected(game, "prepare"))
                self.assertEqual("// own version", keys.read_text(encoding="utf-8"))


class FeatureTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        environment = mock.patch.dict(os.environ, {"MSBUILDDISABLENODEREUSE": "1"})
        environment.start()
        cls.addClassCleanup(environment.stop)
        # CI 已在框架检出中构建固定版本的桥接。
        # 新克隆的游戏仅共享经校验的原生缓存，源码、生成的 Unity 插件和游戏输出均独立。
        cls.supports_physics = ((platform.system() == "Darwin" and platform.machine() == "arm64") or
                                (platform.system() in ("Windows", "Linux") and
                                 platform.machine().lower() in ("amd64", "x86_64")))
        if cls.supports_physics:
            native_files(ROOT)

    def test_prepare_restores_dll_without_migrating_owned_files(self):
        if not self.supports_physics:
            self.skipTest("Desktop Jolt required")
        from game_upgrade import prepare as upgrade
        with tempfile.TemporaryDirectory() as tmp:
            game = Path(tmp).resolve() / "Physical Game"
            run(game.parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(game),
                "--framework-url", ORIGIN, "--non-interactive", "--physics")
            templates = Path("templates/features/physics/Runner")
            for name in ("GamePhysicsLoader.cs", "AiNative.Physics.targets"):
                old = subprocess.check_output(["git", "show", "2d96cb5:" + (templates / name).as_posix()], cwd=ROOT)
                (game / "Runner" / name).write_bytes(old.replace(b"\n", b"\r\n"))
            custom = game / "Unity/Assets/Game/Custom.cs"
            custom.write_bytes(b"// game-owned\r\n")
            files = [path for folder in ("Runner", "Rules", "Hosting", "Unity/Assets")
                     for path in (game / folder).rglob("*")
                     if path.suffix in {".cs", ".asmdef", ".csproj", ".targets", ".unity"} and
                     "obj" not in path.parts and "bin" not in path.parts]
            original = {path: path.read_bytes() for path in files}
            plugin = game / "Unity/Assets/Plugins/Framework/AiNative.Physics.Jolt.dll"
            from unity_plugins import manifest_path
            plugin.unlink()
            for _ in range(2):
                run(game, sys.executable, GAME, "prepare")
                report = json.loads(manifest_path(game / "Unity").read_bytes())
                restored = next(entry for entry in report["managed"].values() if entry["path"].endswith(plugin.name))
                self.assertTrue(restored["identity"].startswith("AiNative.Physics.Jolt,"))
                self.assertEqual(restored["sha256"], hashlib.sha256(plugin.read_bytes()).hexdigest())
                self.assertEqual([], [str(path.relative_to(game)) for path in files if path.read_bytes() != original[path]])
            with mock.patch("game_upgrade.subprocess.run", side_effect=subprocess.CalledProcessError(1, "prepare")):
                with self.assertRaises(subprocess.CalledProcessError):
                    upgrade(game)
            self.assertEqual([], [path for path in files if path.read_bytes() != original[path]])
            upgrade(game)
            for name in ("GamePhysicsLoader.cs", "AiNative.Physics.targets"):
                self.assertEqual((ROOT / templates / name).read_bytes(), (game / "Runner" / name).read_bytes())
            self.assertEqual(custom.read_bytes(), original[custom])

    def test_installed_physics_upgrade_respects_custom_loader(self):
        from game_features import upgrade_physics_runner
        with tempfile.TemporaryDirectory() as tmp:
            game = Path(tmp).resolve()
            runner = game / "Runner"
            runner.mkdir()
            templates = Path("templates/features/physics/Runner")
            shutil.copytree(ROOT / templates, game / "Framework" / templates)
            for name in ("GamePhysicsLoader.cs", "AiNative.Physics.targets"):
                old = subprocess.check_output(["git", "show", "2d96cb5:" + (templates / name).as_posix()], cwd=ROOT)
                (runner / name).write_bytes(old.replace(b"\n", b"\r\n"))
            edits = Changes(game)
            upgrade_physics_runner(edits)
            edits.apply()
            for name in ("GamePhysicsLoader.cs", "AiNative.Physics.targets"):
                self.assertEqual((runner / name).read_bytes(), (ROOT / templates / name).read_bytes())
            (runner / "GamePhysicsLoader.cs").write_bytes(b"// customized")
            (runner / "AiNative.Physics.targets").rename(runner / "Custom.targets")
            edits = Changes(game)
            upgrade_physics_runner(edits)
            self.assertFalse(edits.edits)

    def test_physics_references_follow_the_rule_and_hosting_layers(self):
        from game_features import wire_physics_layers
        for direct in (False, True):
            with self.subTest(direct=direct), tempfile.TemporaryDirectory() as tmp:
                game = Path(tmp).resolve()
                shutil.copytree(ROOT / "templates/singleplayer", game, dirs_exist_ok=True)
                edits = Changes(game)
                wire_physics_layers(edits, direct=direct)
                edits.apply()
                for layer, jolt in (("Rules", direct), ("Hosting", True)):
                    project = (game / f"{layer}/Game.{layer}.csproj").read_text()
                    dlls = json.loads((game / f"Unity/Assets/Game/{layer}/Game.{layer}.asmdef").read_bytes())["precompiledReferences"]
                    self.assertIn("/AiNative.Physics.csproj", project)
                    self.assertIn("AiNative.Physics.dll", dlls)
                    self.assertEqual("/AiNative.Physics.Jolt.csproj" in project, jolt)
                    self.assertEqual("AiNative.Physics.Jolt.dll" in dlls, jolt)
                again = Changes(game)
                wire_physics_layers(again, direct=direct)
                self.assertFalse(again.edits)

    def test_platform_mapping(self):
        self.assertEqual(desktop_library("Darwin", "arm64"), ("osx-arm64", "libainative_jolt.dylib"))
        self.assertEqual(desktop_library("Linux", "x86_64"), ("linux-x64", "libainative_jolt.so"))
        self.assertEqual(desktop_library("Windows", "amd64"), ("win-x64", "ainative_jolt.dll"))
        for system, cpu in (("Darwin", "x86_64"), ("Linux", "arm64"), ("Windows", "arm64")):
            with self.assertRaises(RuntimeError):
                desktop_library(system, cpu)

    def test_toolchain_and_dirty_build_diagnostics(self):
        with mock.patch("build_native.shutil.which", return_value=None):
            with self.assertRaisesRegex(RuntimeError, r"C\+\+ compiler"):
                toolchain("Linux")
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            run(root, "git", "init", "-q")
            (root / "native/jolt").mkdir(parents=True)
            (root / "native/jolt/physics_world.cpp").touch()
            self.assertIsNone(native_revision(root))
            rid, library = host_library() if self.supports_physics else ("linux-x64", "libainative_jolt.so")
            self.assertFalse(valid_native(root, "unbuilt", rid, library))

    def test_failed_publication_restores_project_file_and_permissions(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            project = root / "Runner.csproj"
            project.write_bytes(b"original")
            project.chmod(0o640)
            mode = project.stat().st_mode
            changes = Changes(root)
            changes.write(project.name, b"new project")
            changes.write("game.json", b"new state")
            replace = os.replace

            def fail_state(source, target):
                if target.name == "game.json":
                    raise OSError("injected publication failure")
                replace(source, target)

            with mock.patch("game_files.os.replace", side_effect=fail_state), self.assertRaises(OSError):
                changes.apply()
            self.assertEqual(project.read_bytes(), b"original")
            self.assertEqual(project.stat().st_mode, mode)
            self.assertEqual(list(root.iterdir()), [project])
            if os.name == "nt":
                project.chmod(stat.S_IREAD)
                try:
                    changes = Changes(root)
                    changes.write(project.name, b"replacement")
                    with self.assertRaises(PermissionError):
                        changes.apply()
                    self.assertEqual(project.read_bytes(), b"original")
                    self.assertEqual(list(root.iterdir()), [project])
                finally:
                    project.chmod(stat.S_IWRITE)

    def test_other_project_can_wait_for_the_native_cache(self):
        with tempfile.TemporaryDirectory() as tmp:
            lock = Path(tmp) / "cache.lock"
            program = ("from pathlib import Path\nfrom game_files import exclusive\nimport sys\n"
                       "print('waiting', flush=True)\nwith exclusive(Path(sys.argv[1]), wait=True): print('ready')")
            with exclusive(lock):
                child = subprocess.Popen([sys.executable, "-c", program, str(lock)], cwd=ROOT / "scripts",
                                         stdout=subprocess.PIPE, text=True)
                self.assertEqual(child.stdout.readline().strip(), "waiting")
                with self.assertRaises(subprocess.TimeoutExpired):
                    child.wait(timeout=0.5)
            with child:
                self.assertEqual(child.communicate(timeout=10)[0].strip(), "ready")
                self.assertEqual(child.returncode, 0)

    def test_create_combinations_and_relocate(self):
        with tempfile.TemporaryDirectory(prefix="games-") as tmp:
            parent = Path(tmp).resolve()
            for physics in ((False, True) if self.supports_physics else (False,)):
                for multi in (False, True):
                    with self.subTest(physics=physics, multiplayer=multi):
                        game = parent / f"Game {int(physics)}{int(multi)}"
                        flags = ["--mode", "multiplayer"] if multi else []
                        if physics:
                            flags.append("--physics")
                        run(parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(game),
                            "--non-interactive", "--framework-url", ORIGIN, *flags)
                        plugins = game / "Unity/Assets/Plugins/Framework"
                        self.assertEqual((plugins / "Google.Protobuf.dll").is_file(), multi)
                        self.assertEqual((game / "Server/Server.csproj").is_file(), multi)
                        self.assertEqual((plugins / "AiNative.Physics.Jolt.dll").is_file(), physics)
                        if physics:
                            rid, filename = host_library()
                            plugin = plugins / ("macOS" if rid == "osx-arm64" else "x86_64") / filename
                            self.assertEqual(plugin.read_bytes(), (game / "artifacts/physics" / rid / filename).read_bytes())
                        roundtrip(game, 1, "initial")
                        if physics and multi:
                            self.check_clone(game, parent)
                        elif self.supports_physics and (physics or multi):
                            self.check_increment(game, "multiplayer" if physics else "physics")

    def test_custom_game_can_run_its_own_server_after_add_and_clone(self):
        with tempfile.TemporaryDirectory(prefix="rooms-") as tmp:
            parent = Path(tmp).resolve()
            game = parent / "Customized score"
            run(parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(game),
                "--non-interactive", "--framework-url", ORIGIN)
            rules = game / "Unity/Assets/Game/Rules/ScoreRules.cs"
            rules.write_bytes(rules.read_bytes().replace(b"_score + 1", b"_score + 2"))
            scenario = game / SCENE
            scenario.write_bytes(scenario.read_bytes().replace(b'"initialScore": 0', b'"initialScore": 10'))
            scene = game / "Unity/Assets/Scenes/Main.unity"
            scene.write_bytes(scene.read_bytes().replace(b"Add point", b"Add two points"))
            protected = {p: p.read_bytes() for p in (scene, rules, scenario)}
            run(game, sys.executable, GAME, "add", "multiplayer")
            self.assertEqual(protected, {p: p.read_bytes() for p in protected})
            self.assertEqual(run(game, "dotnet", "run", "--project", "Server", "--", "demo").splitlines()[-1], "12")
            run(game, "git", "add", "-A")
            run(game, "git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-qm", "Custom game with rooms")
            clone = parent / "Relocated game"
            run(parent, "git", "-c", "protocol.file.allow=always", "-c", f"url.{ROOT.as_uri()}.insteadOf={ORIGIN}",
                "clone", "--recurse-submodules", "--", str(game), str(clone))
            run(clone, sys.executable, GAME, "prepare")
            self.assertEqual(run(clone, "git", "status", "--porcelain"), "")
            manifest = Path(run(clone, sys.executable, GAME, "server", "start", "--dynamic-ports").splitlines()[-1])
            try:
                state = json.loads(manifest.read_bytes())
                self.assertEqual(state["state"], "ready")
                self.assertEqual(len(state["services"]), 4)
                worker = next(s for s in state["services"] if s["serviceId"] == "worker")
                self.assertEqual(Path(worker["assembly"]), clone / "Server/bin/Debug/net10.0/Server.dll")
            finally:
                run(clone, sys.executable, GAME, "server", "stop", str(manifest))
            self.assertEqual(json.loads(manifest.read_bytes())["state"], "stopped")
            self.assertEqual(list(manifest.parent.glob("*.pfx")), [])

    def check_increment(self, game, feature):
        rules = game / "Unity/Assets/Game/Rules/ScoreRules.cs"
        rules.write_bytes(rules.read_bytes().replace(b"_score + 1", b"_score + 2"))
        protected = [rules, game / "README.md", game / "Unity/Assets/Scenes/Main.unity"]
        originals = [path.read_bytes() for path in protected]
        manifest = game / "Unity/Packages/manifest.json"
        value = json.loads(manifest.read_bytes())
        value["scopedRegistries"] = value.get("scopedRegistries", []) + [
            {"name": "studio", "url": "https://packages.invalid", "scopes": ["com.studio"]}]
        write_json(manifest, value)
        run(game, sys.executable, GAME, "add", feature)
        self.assertIn(value["scopedRegistries"][-1], json.loads(manifest.read_bytes())["scopedRegistries"])
        self.assertEqual(originals, [path.read_bytes() for path in protected])
        state = run(game, "git", "diff")
        run(game, sys.executable, GAME, "add", "physics", "multiplayer")
        self.assertEqual(state, run(game, "git", "diff"))
        install_physics_guide(game)
        roundtrip(game, 2, "custom")
        self.assertEqual(run(game / "Framework", "git", "status", "--porcelain"), "")

    def check_clone(self, game, parent):
        run(game, "git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-qm", "Standalone game")
        clone = parent / "Fresh clone"
        run(parent, "git", "-c", "protocol.file.allow=always", "-c", f"url.{ROOT.as_uri()}.insteadOf={ORIGIN}",
            "clone", "--recurse-submodules", "--", str(game), str(clone))
        manifest = clone / "Unity/Packages/manifest.json"
        value = json.loads(manifest.read_bytes())
        del value["dependencies"]["com.ainative.unitycore.network"]
        write_json(manifest, value)
        run(clone, sys.executable, GAME, "prepare")
        roundtrip(clone, 1, "cloned")
        run(clone, "dotnet", "build", "Server")
        self.assertEqual(run(clone, "git", "status", "--porcelain"), "")
        self.check_deployment(clone)
        self.check_runtime_dependencies(clone)

    def check_deployment(self, game):
        certs = game / "artifacts/certs"
        certs.mkdir()
        template = "Server/deployment.local.json"
        services = json.loads((game / template).read_bytes())["services"]
        for service in services:
            name = service["serviceId"]
            run(certs, "openssl", "req", "-config", str(ROOT / "scripts/server/local-leaf.cnf"), "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                "-subj", "/CN=" + name, "-keyout", name + ".key", "-outform", "DER", "-out", name + ".cer")
        identity = cli(game, "describe", "--scenario", SCENE)
        output = subprocess.check_output(["dotnet", "Server/bin/Debug/net10.0/Server.dll", template, str(certs)],
                                         input=json.dumps(identity).encode(), cwd=game)
        workers = [s for s in json.loads(output)["services"] if s["role"] == "game"]
        self.assertEqual(len(workers), 1)
        self.assertEqual(workers[0]["gameId"], "click-game")
        self.assertEqual(workers[0]["gameVersion"], "1")
        self.assertEqual(workers[0]["configurationDigest"], hashlib.sha256(b'{"initialScore":0}').hexdigest())

    def check_runtime_dependencies(self, game):
        # 使用与开发者安装环境相同的项目引用和原生产物编译。
        probe = game / "DependencyProbe"
        probe.mkdir()
        (probe / "Probe.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="../Server/Server.csproj" /></ItemGroup>
  <ItemGroup><Compile Include="../Runner/GamePhysicsLoader.cs" Link="GamePhysicsLoader.cs" /></ItemGroup>
  <Import Project="../Runner/AiNative.Physics.targets" />
</Project>""", encoding="utf-8")
        shutil.copyfile(ROOT / "tests/scaffold/DependencyProbe.cs", probe / "Program.cs")
        run(game, "dotnet", "build", str(probe), "-m:1")
        self.assertIn("Dependencies verified", run(game, "dotnet", str(probe / "bin/Debug/net10.0/Probe.dll")))

    def test_upgrade_original_starter_and_retry_conflicts(self):
        with tempfile.TemporaryDirectory(prefix="legacy-") as tmp:
            parent = Path(tmp).resolve()
            old = parent / "Framework at PR54"
            run(parent, "git", "clone", "--no-hardlinks", "--no-checkout", "--", str(ROOT), str(old))
            run(old, "git", "checkout", "--detach", LEGACY)
            game = parent / "Earlier game"
            # 使用精确锁定的 DLL 重建 PR54 原始游戏。
            # 已由升级修复的安全公告只对这次历史还原豁免。
            legacy_audit = parent / "pr54-restore.targets"
            legacy_audit.write_text(
                """<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'AiNative.Hosting'">
    <NuGetAuditSuppress Include="https://github.com/advisories/GHSA-jhxf-6qff-p2jg" />
    <NuGetAuditSuppress Include="https://github.com/advisories/GHSA-mr7c-36pq-2g89" />
  </ItemGroup>
</Project>
""", encoding="utf-8")
            run(old, sys.executable, "scripts/new_game.py", str(game), "--framework-url", ORIGIN,
                env=dict(os.environ, CustomAfterMicrosoftCommonTargets=str(legacy_audit)))
            json_dll = game / "Unity/Assets/Plugins/Framework/System.Text.Json.dll"
            legacy_json = json_dll.read_bytes()
            run(game / "Framework", "git", "fetch", str(ROOT), run(ROOT, "git", "rev-parse", "HEAD"))
            run(game / "Framework", "git", "checkout", "--detach", "FETCH_HEAD")
            readme = (game / "README.md").read_bytes()
            manifest = game / "Unity/Packages/manifest.json"
            before = manifest.read_bytes()
            custom = json.loads(before)
            custom["dependencies"]["com.cysharp.unitask"] = "1.0.0"
            write_json(manifest, custom)
            self.assertIn("com.cysharp.unitask", rejected(game, "add", "physics", "multiplayer"))
            self.assertFalse((game / "Runner/AiNative.Physics.targets").exists())
            self.assertFalse((game / "game.json").exists())
            manifest.write_bytes(before)
            if self.supports_physics:
                empty = parent / "empty-toolchain"
                empty.mkdir()
                env = dict(os.environ, LOCALAPPDATA=str(empty), XDG_CACHE_HOME=str(empty))
                if os.name == "nt":
                    env["ProgramFiles(x86)"] = str(empty)
                else:
                    (empty / "git").symlink_to(shutil.which("git"))
                    env.update(PATH=str(empty), CXX="missing-cxx")
                self.assertIn("C++", rejected(game, "add", "physics", env=env))
                self.assertFalse((game / "Runner/AiNative.Physics.targets").exists())
                self.assertFalse((game / "game.json").exists())
            (game / "Server").mkdir()
            user_file = game / "Server/Server.csproj"
            user_file.write_bytes(b"user project")
            self.assertIn("Server", rejected(game, "add", "multiplayer"))
            self.assertEqual(user_file.read_bytes(), b"user project")
            roundtrip(game, 1, "after-failure")
            user_file.unlink()
            plugin = game / "Unity/Assets/Plugins/Framework/Google.Protobuf.dll"
            plugin.write_bytes(b"user dependency")
            self.assertIn("Google.Protobuf.dll", rejected(game, "add", "multiplayer"))
            self.assertEqual(plugin.read_bytes(), b"user dependency")
            plugin.unlink()
            selected = ["multiplayer", "physics"] if self.supports_physics else ["multiplayer"]
            run(game, sys.executable, GAME, "add", *selected)
            self.assertEqual(json.loads((game / "game.json").read_bytes())["features"], selected)
            for path in ("Unity/Assets/Game/ScoreScreen.cs", "Unity/Assets/Tests/ScorePlayTests.cs"):
                self.assertEqual((game / path).read_bytes(), (game / "Framework/templates/singleplayer" / path).read_bytes())
            tests = json.loads((game / "Unity/Assets/Tests/ScorePlayTests.asmdef").read_bytes())
            self.assertIn("Game.Hosting", tests["references"])
            self.assertIn("AiNative.Hosting.dll", tests["precompiledReferences"])
            self.assertIn("System.Text.Json.dll", tests["precompiledReferences"])
            self.assertNotEqual(legacy_json, json_dll.read_bytes())
            self.assertEqual(readme, (game / "README.md").read_bytes())
            self.assertEqual(run(game / "Framework", "git", "status", "--porcelain"), "")


if __name__ == "__main__":
    unittest.main()
