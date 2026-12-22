import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from build_native import JOLT_COMMIT, JOLTC_COMMIT
import unity_physics


class DesktopBridgeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.native = self.root / "artifacts/native/win-x64"
        self.native.mkdir(parents=True)
        self.library = self.native / "ainative_jolt.dll"
        self.library.write_bytes(b"test bridge")
        self.manifest = self.native / "native-build.json"
        self.valid = dict(abi=5, rid="win-x64", joltCommit=JOLT_COMMIT, joltcCommit=JOLTC_COMMIT,
                          binaryHash=hashlib.sha256(self.library.read_bytes()).hexdigest())
        self.manifest.write_text(json.dumps(self.valid))

    def validate(self):
        unity_physics.validate_desktop_bridge(self.native, self.library.name)

    def test_valid_local_build_does_not_require_a_git_revision(self):
        self.validate()

    def test_invalid_desktop_manifest(self):
        for key, value in dict(abi=4, rid="osx-arm64", joltCommit="old", joltcCommit="old", binaryHash="wrong").items():
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, "build_native.py"):
                self.manifest.write_text(json.dumps({**self.valid, key: value}))
                self.validate()
        for contents in ("{", "{}", "null"):
            with self.subTest(contents=contents), self.assertRaises(RuntimeError):
                self.manifest.write_text(contents)
                self.validate()
        self.manifest.unlink()
        with self.assertRaises(RuntimeError):
            self.validate()

    def test_missing_and_modified_library(self):
        self.library.write_bytes(b"modified")
        with self.assertRaises(RuntimeError):
            self.validate()
        self.library.unlink()
        with self.assertRaises(RuntimeError):
            self.validate()

    def test_old_abi_with_matching_hash_fails_before_copy_or_publish(self):
        self.manifest.write_text(json.dumps({**self.valid, "abi": 4}))
        with (patch.object(unity_physics, "ROOT", self.root),
              patch.object(unity_physics, "local_packages"),
              patch("platform.system", return_value="Windows"),
              patch("platform.machine", return_value="AMD64"),
              patch.object(unity_physics, "copy") as copy,
              patch("subprocess.run") as run):
            with self.assertRaisesRegex(RuntimeError, "ABI 5"):
                unity_physics.prepare()
            run.assert_not_called()
            copy.assert_not_called()


class DeploymentTests(unittest.TestCase):
    def test_examples_reject_misplaced_plugins_before_build_or_cleanup(self):
        import unity_grid
        for host in (unity_grid, unity_physics):
            for relative in ("User/ainative.core.DLL", "Plugins/Other/AiNative.Core.dll",
                             "Editor/Plugins/AiNative.Hosting.dll", "User/libainative_jolt.dylib"):
                with self.subTest(host=host.__name__, relative=relative), tempfile.TemporaryDirectory() as tmp:
                    project = Path(tmp).resolve()
                    conflict = project / "Assets" / relative
                    conflict.parent.mkdir(parents=True)
                    conflict.write_bytes(b"mine")
                    with (patch.object(host, "PROJECT", project), patch.object(host, "local_packages"),
                          patch("platform.system", return_value="Windows"),
                          patch("platform.machine", return_value="AMD64"),
                          patch.object(unity_physics, "validate_desktop_bridge"),
                          patch("subprocess.run", side_effect=AssertionError("build before validation")),
                          self.assertRaisesRegex(ValueError, conflict.name)):
                        host.prepare()
                    self.assertEqual(conflict.read_bytes(), b"mine")

    def test_game_doctor_checks_installed_hashes_and_duplicate_identity(self):
        import subprocess
        import sys
        from new_game import ROOT
        from test_new_game import run
        with tempfile.TemporaryDirectory() as tmp:
            parent = Path(tmp).resolve()
            root = parent / "game"
            run(parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(root),
                "--non-interactive", "--framework-url", "https://framework.invalid/test.git")
            command = [sys.executable, "Framework/scripts/game.py", "doctor", "--headless"]
            run(root, *command)
            assets = root / "Unity/Assets"
            core = assets / "Plugins/Framework/AiNative.Core.dll"
            saved = core.read_bytes()
            unrelated = assets / "Studio.dll"
            unrelated.write_bytes(b"unrelated native binary")
            output = run(root, *command)
            self.assertIn("Studio.dll", output)
            self.assertEqual(unrelated.read_bytes(), b"unrelated native binary")
            for path, content in ((core, saved + b"changed"), (assets / "Other.dll", saved),
                                  (assets / "AiNative.Core.dll", saved), (assets / "ainative_jolt.dll", b"wrong platform")):
                with self.subTest(path=path.name):
                    path.write_bytes(content)
                    try:
                        result = subprocess.run(command, cwd=root, capture_output=True)
                        self.assertNotEqual(result.returncode, 0)
                        self.assertIn(path.name, result.stderr.decode(errors="replace"))
                        self.assertEqual(path.read_bytes(), content)
                    finally:
                        if path == core:
                            core.write_bytes(saved)
                        else:
                            path.unlink()

    def test_importer_cannot_disable_runtime_or_require_another_editor(self):
        import unity_plugins
        from game_native import host_library
        with tempfile.TemporaryDirectory() as tmp:
            dll = Path(tmp).resolve() / "Assets/Plugins/AiNative.Core.dll"
            dll.parent.mkdir(parents=True)
            dll.write_bytes(b"test")
            meta = dll.with_name(dll.name + ".meta")
            wrong_os = "Windows" if host_library()[0] == "osx-arm64" else "OSX"
            for settings in (f"Editor: Editor\n    second:\n      enabled: 1\n      settings:\n        OS: {wrong_os}",
                             "Any:\n    second:\n      enabled: 0\n  - first:\n      Editor: Editor\n    second:\n      enabled: 1"):
                meta.write_text("PluginImporter:\n  platformData:\n  - first:\n      " + settings + "\n")
                with self.subTest(settings=settings), self.assertRaisesRegex(ValueError, "AiNative.Core.dll"):
                    unity_plugins._check_importer(dll, None)

    def test_example_failed_publish_restores_previous_managed_bytes(self):
        import unity_grid
        from contextlib import ExitStack
        with tempfile.TemporaryDirectory() as tmp, ExitStack() as stack:
            root = Path(tmp).resolve()
            target = root / "Assets/Plugins/AiNative"
            target.mkdir(parents=True)
            core = target / "AiNative.Core.dll"
            core.write_bytes(b"previous")

            def build(cmd, **kwargs):
                if "publish" in cmd:
                    output = Path(cmd[cmd.index("-o") + 1])
                    for name in (*unity_grid.PLUGINS, "AiNative.Save.Tools"):
                        (output / (name + ".dll")).write_bytes(b"new")

            stack.enter_context(patch.object(unity_grid, "PROJECT", root))
            stack.enter_context(patch.object(unity_grid, "local_packages"))
            stack.enter_context(patch("unity_plugins._identities", return_value={str(core): "AiNative.Core"}))
            stack.enter_context(patch("subprocess.run", side_effect=build))
            stack.enter_context(patch.object(unity_grid, "prepare_input", side_effect=ValueError("bad input")))
            with self.assertRaisesRegex(ValueError, "bad input"):
                unity_grid.prepare()
            self.assertEqual(core.read_bytes(), b"previous")
            self.assertFalse((target / "Editor/AiNative.Save.Tools.dll").exists())

    def test_standalone_localization_updates_the_manifest_and_keeps_manual_edits(self):
        import localization
        import unity_plugins
        name = "AiNative.Localization"
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            project = root / "Game"
            layout = unity_plugins.managed_layout(project / "Assets/Plugins/AiNative", [name])
            dll = layout[name]
            dll.parent.mkdir(parents=True)
            dll.write_bytes(b"old")
            built = root / f"src/{name}/bin/Release/netstandard2.1/{name}.dll"
            built.parent.mkdir(parents=True)
            built.write_bytes(b"new")

            def run(cmd, **kwargs):
                if "--out" in cmd:
                    output = Path(cmd[cmd.index("--out") + 1])
                    output.mkdir()
                    (output / "Localization.json").write_text("{}")
                    (output / "TextKeys.json").write_text("{}")

            with (patch.object(localization, "ROOT", root), patch("subprocess.run", side_effect=run),
                  patch("localization_boot.install_bootstrap"),
                  patch.object(unity_plugins, "_identities", side_effect=lambda paths: {str(p): p.stem for p in paths})):
                unity_plugins.record_plugins(project, layout)
                localization.prepare_localization(project)
                self.assertEqual(dll.read_bytes(), b"new")
                unity_plugins.scan(project, layout)
                manifest = unity_plugins.manifest_path(project)
                recorded = manifest.read_bytes()
                built.write_bytes(b"next")
                with self.assertRaisesRegex(ValueError, "stop"):
                    with unity_plugins.publish_example(project, layout):
                        localization.prepare_localization(project)
                        raise ValueError("stop")
                self.assertEqual((dll.read_bytes(), manifest.read_bytes()), (b"new", recorded))
                dll.write_bytes(b"mine")
                with self.assertRaisesRegex(ValueError, "Modified installed assembly"):
                    localization.prepare_localization(project)
                self.assertEqual((dll.read_bytes(), manifest.read_bytes()), (b"mine", recorded))

    def test_shared_scan_rejects_linked_destination_before_a_first_write(self):
        from unity_plugins import managed_layout, scan
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            directory = root / "Game/Assets/Plugins"
            directory.mkdir(parents=True)
            other = root / "Other"
            other.mkdir()
            try:
                (directory / "AiNative").symlink_to(other, target_is_directory=True)
            except OSError as error:
                self.skipTest(str(error))
            with self.assertRaisesRegex(ValueError, "AiNative"):
                scan(root / "Game", managed_layout(directory / "AiNative", ["AiNative.Core"]))

    def test_local_bridge_does_not_need_a_commit_to_record_its_hash(self):
        from unity_plugins import scan
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            native = root / "artifacts/win-x64"
            library = native / "ainative_jolt.dll"
            native.mkdir(parents=True)
            library.write_bytes(b"local")
            digest = hashlib.sha256(library.read_bytes()).hexdigest()
            info = dict(abi=5, rid="win-x64", joltCommit=JOLT_COMMIT, joltcCommit=JOLTC_COMMIT, binaryHash=digest)
            (native / "native-build.json").write_text(json.dumps(info))
            deployed = root / "Assets/Plugins/x86_64" / library.name
            deployed.parent.mkdir(parents=True)
            deployed.write_bytes(library.read_bytes())
            result = scan(root, {}, (deployed, native, "win-x64"), complete=True)
            self.assertEqual(result["native"]["binaryHash"], digest)
            self.assertIsNone(result["native"]["frameworkRevision"])


    def test_android_copy_leaves_desktop_bridge_and_metadata_in_source(self):
        import shutil
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            project = root / "desktop"
            player = root / "android"
            relative = Path("Assets/Plugins/macOS/libainative_jolt.dylib")
            source = project / relative
            source.parent.mkdir(parents=True)
            source.write_bytes(b"desktop")
            meta = source.with_suffix(".dylib.meta")
            meta.write_bytes(b"guid: existing")
            shutil.copytree(project, player)
            with patch.object(unity_physics, "PROJECT", project):
                with self.assertRaises(ValueError):
                    unity_physics.remove_desktop_bridge(project)
                unity_physics.remove_desktop_bridge(player)
            self.assertFalse((player / relative).exists())
            self.assertFalse((player / relative.with_suffix(".dylib.meta")).exists())
            self.assertEqual(source.read_bytes(), b"desktop")
            self.assertEqual(meta.read_bytes(), b"guid: existing")

    def test_any_platform_honors_separate_exclusions(self):
        import unity_plugins
        with tempfile.TemporaryDirectory() as tmp:
            dll = Path(tmp).resolve() / "Assets/AiNative.Hosting.dll"
            dll.parent.mkdir()
            meta = dll.with_name(dll.name + ".meta")
            for name in ("Editor", "Win64"):
                with self.subTest(excluded=name):
                    meta.write_text(f"""PluginImporter:
  platformData:
  - first:
      '': Any
    second:
      enabled: 0
      settings:
        Exclude {name}: 1
  - first:
      Any:
    second:
      enabled: 1
  - first:
      Editor: Editor
    second:
      enabled: 0
""")
                    with self.assertRaisesRegex(ValueError, "AiNative.Hosting.dll"):
                        unity_plugins._check_importer(dll, None, "windows")

    def test_android_prepare_keeps_registered_desktop_bridge_after_build_cache_cleanup(self):
        from contextlib import ExitStack
        with tempfile.TemporaryDirectory() as tmp, ExitStack() as stack:
            root = Path(tmp).resolve()
            project = root / "PhysicsSandbox"
            plugin = project / "Assets/Plugins/macOS/libainative_jolt.dylib"
            plugin.parent.mkdir(parents=True)
            plugin.write_bytes(b"desktop")
            manifest = project / "artifacts/unity-plugins.json"
            manifest.parent.mkdir(parents=True)
            native = dict(path=plugin.relative_to(project).as_posix(), binaryHash=hashlib.sha256(b"desktop").hexdigest(),
                          rid="osx-arm64", abi=5, joltCommit=JOLT_COMMIT, joltcCommit=JOLTC_COMMIT, inputs={},
                          frameworkRevision=None)
            manifest.write_text(json.dumps(dict(managed={}, native=native)))

            def build(cmd, **kwargs):
                if "publish" in cmd:
                    output = Path(cmd[cmd.index("-o") + 1])
                    for name in (*unity_physics.MANAGED, *unity_physics.NETWORK, *unity_physics.SAVE, "AiNative.Save.Tools"):
                        (output / (name + ".dll")).write_bytes(name.encode())

            stack.enter_context(patch.object(unity_physics, "PROJECT", project))
            stack.enter_context(patch.object(unity_physics, "ROOT", root))
            stack.enter_context(patch.object(unity_physics, "local_packages"))
            stack.enter_context(patch("platform.system", return_value="Darwin"))
            stack.enter_context(patch("platform.machine", return_value="arm64"))
            stack.enter_context(patch("subprocess.run", side_effect=build))
            stack.enter_context(patch("unity_plugins._identities", side_effect=lambda paths: {str(p): p.stem for p in paths}))
            for name in ("Input", "Localization"):
                stack.enter_context(patch.object(unity_physics, "prepare_" + name.lower(),
                    side_effect=lambda *args, name=name, **kw: (project / f"Assets/Plugins/AiNative/AiNative.{name}.dll").touch()))
            unity_physics.prepare(desktop=False)
            self.assertEqual(json.loads(manifest.read_bytes())["native"], native)
            self.assertEqual(plugin.read_bytes(), b"desktop")
            plugin.write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "libainative_jolt"):
                unity_physics.prepare(desktop=False)
