"""Exercise the published starter from outside the framework checkout (no Editor needed)."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from new_game import ROOT, create, framework_origin


def run(directory, *args, env=None):
    result = subprocess.run(args, cwd=directory, env=env, capture_output=True)
    if result.returncode:
        raise AssertionError(result.stdout.decode(errors="replace") + result.stderr.decode(errors="replace"))
    return result.stdout.decode("utf-8").strip()


def cli(game, *args):
    return json.loads(run(game, "dotnet", "Runner/bin/Debug/net10.0/Runner.dll", *args))


def check_unitycore(test, game):
    packages = game / "Unity/Packages"
    manifest = json.loads((packages / "manifest.json").read_bytes())
    locked = json.loads((packages / "packages-lock.json").read_bytes())["dependencies"]
    core, unitask = "com.ainative.unitycore", "com.cysharp.unitask"
    path = "file:../../Framework/packages/" + core
    test.assertEqual(manifest["dependencies"][core], path)
    test.assertEqual(locked[core]["version"], path)
    test.assertEqual(locked[core]["dependencies"][unitask], locked[unitask]["version"])
    test.assertTrue(any(unitask in r["scopes"] and r["url"] == locked[unitask]["url"]
                        for r in manifest["scopedRegistries"]))
    assembly = json.loads((game / "Unity/Assets/Game/Game.Play.asmdef").read_bytes())
    test.assertEqual(assembly["references"].count("AiNative.UnityCore"), 1)
    if (game / "Unity/Assets/Game/GameApplication.cs").exists():
        test.assertEqual(assembly["references"].count("UniTask"), 1)


class StarterTests(unittest.TestCase):
    def test_application_owns_startup_without_static_subscribers(self):
        entry = ROOT / "templates/singleplayer/Unity/Assets/Game/GameApplication.cs"
        view = ROOT / "packages/com.ainative.unity/Runtime/GameSessionView.cs"
        self.assertNotIn("static event", entry.read_text(encoding="utf-8"))
        self.assertNotIn("GameSessionView.Opening", entry.read_text(encoding="utf-8"))
        self.assertNotIn("static event Action<GameSessionView> Opening", view.read_text(encoding="utf-8"))
        for feature, folder in (("save", "PlayerSave"), ("multiplayer", "Multiplayer")):
            assets = ROOT / "templates/features" / feature / "Unity/Assets"
            assembly = next((assets / folder).glob("*.asmdef"))
            self.assertNotIn("Game.Play", json.loads(assembly.read_bytes())["references"])
            self.assertNotIn("AiNative.Unity.Multiplayer.Acceptance", json.loads(assembly.read_bytes())["references"])
            for script in (assets / folder).glob("*.cs"):
                self.assertNotIn("GameApplication.", script.read_text(encoding="utf-8"), script)

    def test_application_wiring_uses_game_owned_assembly_guids(self):
        from game_features import update_play_assembly, ASSEMBLY
        from game_files import Changes
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            core = root / "Framework/packages/com.ainative.unitycore/Runtime/AiNative.UnityCore.asmdef.meta"
            core.parent.mkdir(parents=True)
            core.write_text("guid: " + "b" * 32 + "\n")
            play = root / ASSEMBLY
            play.parent.mkdir(parents=True)
            play.write_text(json.dumps({"references": ["GUID:" + "0" * 32]}))
            local = root / "Unity/Assets/PlayerSave/Game.PlayerSave.asmdef.meta"
            local.parent.mkdir()
            guid = "a" * 32
            local.write_text("fileFormatVersion: 2\nguid: " + guid + "\n")
            changes = Changes(root)
            update_play_assembly(changes, {"save"})
            refs = json.loads(changes.edits[play][1])["references"]
            self.assertIn("GUID:" + guid, refs)

    def test_device_and_language_packages_do_not_require_application_services(self):
        for package, adapter in (("com.ainative.unitycore.input", "Input"),
                                 ("com.ainative.unity.localization", "Localization")):
            root = ROOT / "packages" / package
            self.assertNotIn("com.ainative.unitycore", json.loads((root / "package.json").read_bytes())["dependencies"])
            runtime = root / "Runtime"
            standalone = json.loads(next(runtime.glob("*.asmdef")).read_bytes())
            self.assertNotIn("AiNative.UnityCore", standalone["references"])
            module = runtime / "UnityCore" / f"AiNative.UnityCore.{adapter}.asmdef"
            self.assertTrue(module.is_file(), module)
            assembly = json.loads(module.read_bytes())
            self.assertIn("AINATIVE_HAS_UNITYCORE", assembly["defineConstraints"])
            self.assertIn(standalone["name"], assembly["references"])

    def test_save_upgrade_installs_navigation_and_preserves_custom_scripts(self):
        import shutil
        from game_features import migrate_save_companions
        from game_files import Changes
        base = ROOT / "templates/features/save"
        folder = "Unity/Assets/PlayerSave/"
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            shutil.copytree(base / folder, root / folder)
            nav = "PlayerSaveNavigation.cs"
            for name in (nav, nav + ".meta"):
                (root / folder / name).unlink()
            changes = Changes(root)
            migrate_save_companions(changes, base, folder)
            changes.apply()
            for name in (nav, nav + ".meta"):
                self.assertEqual((base / folder / name).read_bytes(), (root / folder / name).read_bytes())
            for name in (nav, "ScoreProgress.cs", "Editor/ScoreRecipe.cs", "Editor/RegisterScoreTools.cs"):
                path = root / folder / name
                original = path.read_bytes()
                path.write_bytes(b"custom")
                with self.assertRaisesRegex(ValueError, "Custom"):
                    migrate_save_companions(Changes(root), base, folder)
                self.assertEqual(b"custom", path.read_bytes())
                path.write_bytes(original)

    def test_custom_entry_is_preserved(self):
        from game_features import stage_entry
        from game_files import Changes
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            entry = Path("Unity/Assets/Game/GameApplication.cs")
            template = root / "Framework/templates/singleplayer" / entry
            template.parent.mkdir(parents=True)
            template.write_bytes(b"template")
            (root / entry).parent.mkdir(parents=True)
            (root / "Hosting").mkdir()
            (root / "Hosting/Game.Hosting.csproj").write_text("<Project/>")
            (root / entry).write_bytes(b"custom")
            changes = Changes(root)
            with self.assertRaisesRegex(ValueError, "Custom Unity/Assets/Game/GameApplication.cs"):
                stage_entry(changes)
            self.assertEqual((root / entry).read_bytes(), b"custom")
            self.assertFalse(changes.edits)

    def test_prepare_merges_legacy_input_packages_and_renames_ui(self):
        with tempfile.TemporaryDirectory(prefix="input-upgrade-") as temp:
            game = create(Path(temp) / "Game", "https://framework.invalid/sdk.git")
            packages = game / "Unity/Packages"
            manifest, lock = packages / "manifest.json", packages / "packages-lock.json"
            data = json.loads(manifest.read_bytes())
            locked = json.loads(lock.read_bytes())
            old, current = "com.ainative.unity.input", "com.ainative.unitycore.input"
            old_ui, current_ui = old + ".ui", current + ".ui"
            data["dependencies"][old] = "file:../../CustomInput"
            data["testables"] = [old, current, old_ui, "com.unity.inputsystem"]
            manifest.write_text(json.dumps(data))
            command = (sys.executable, "Framework/scripts/game.py", "prepare")
            before = manifest.read_bytes(), lock.read_bytes()
            rejected = subprocess.run(command, cwd=game, capture_output=True)
            self.assertNotEqual(rejected.returncode, 0)
            self.assertIn(b"Custom com.ainative.unity.input", rejected.stderr)
            self.assertEqual(before, (manifest.read_bytes(), lock.read_bytes()))

            prompts = "com.ainative.unity.localization.input"
            for name in (old, old_ui, current, prompts):
                data["dependencies"][name] = "file:../../Framework/packages/" + name
                locked["dependencies"][name] = {"version": data["dependencies"][name], "source": "local"}
            locked["dependencies"][current]["dependencies"] = {old: "0.1.0"}
            locked["dependencies"][prompts]["dependencies"] = {old_ui: "0.1.0"}
            manifest.write_text(json.dumps(data))
            lock.write_text(json.dumps(locked))
            assembly = game / "Unity/Assets/Game/Game.Play.asmdef"
            play = json.loads(assembly.read_bytes())
            play["references"].extend(["AiNative.Unity.Input", "AiNative.UnityCore.Input", "AiNative.Unity.Input.UI"])
            assembly.write_text(json.dumps(play))
            run(game, *command)
            migrated = json.loads(manifest.read_bytes())
            self.assertNotIn(old, migrated["dependencies"])
            self.assertNotIn(old_ui, migrated["dependencies"])
            self.assertCountEqual(migrated["testables"], [current, current_ui, "com.unity.inputsystem"])
            self.assertEqual(migrated["dependencies"][current], "file:../../Framework/packages/" + current)
            self.assertEqual(migrated["dependencies"][current_ui], "file:../../Framework/packages/" + current_ui)
            entries = json.loads(lock.read_bytes())["dependencies"]
            self.assertNotIn(old, entries)
            self.assertNotIn(old_ui, entries)
            for name in (current, current_ui, prompts):
                self.assertEqual(entries[name]["version"], migrated["dependencies"][name])
                package = json.loads((game / "Framework/packages" / name / "package.json").read_bytes())
                self.assertEqual(entries[name]["dependencies"], package["dependencies"])
            self.assertIn(current_ui, entries[prompts]["dependencies"])
            self.assertNotIn(old, lock.read_text(encoding="utf-8"))
            play["references"][-1] = "AiNative.UnityCore.Input.UI"
            self.assertEqual(json.loads(assembly.read_bytes()), play)
            before = manifest.read_bytes(), lock.read_bytes(), assembly.read_bytes()
            run(game, *command)
            self.assertEqual(before, (manifest.read_bytes(), lock.read_bytes(), assembly.read_bytes()))

    def test_existing_content_is_preserved(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp)
            file = target / ".keep"
            file.write_bytes(b"game data")
            with self.assertRaisesRegex(ValueError, "empty or new"):
                create(target)
            self.assertEqual(file.read_bytes(), b"game data")

    def test_submodule_url_is_shareable(self):
        self.assertEqual(framework_origin("git@example.org:group/sdk.git"), "git@example.org:group/sdk.git")
        for url in (str(ROOT), "https://user:password@example.org/repo.git"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                framework_origin(url)

    def test_create_edit_replay_and_clone(self):
        with tempfile.TemporaryDirectory(prefix="starter-") as temp:
            folder = Path(temp)
            game = folder / "My Game"
            upstream = "https://framework.invalid/sdk.git"
            run(folder, sys.executable, str(ROOT / "scripts/new_game.py"), str(game), "--framework-url", upstream)
            revision = run(ROOT, "git", "rev-parse", "HEAD")
            self.assertEqual(run(game, "git", "rev-parse", ":Framework"), revision)
            self.assertEqual(run(game, "git", "config", "-f", ".gitmodules", "submodule.Framework.url"), upstream)
            self.assertTrue((game / "Unity/Assets/Plugins/Framework/AiNative.Hosting.dll").is_file())
            check_unitycore(self, game)
            dependencies = json.loads((game / "Unity/Packages/manifest.json").read_bytes())["dependencies"]
            self.assertNotIn("com.ainative.unitycore.network", dependencies)
            self.assertNotIn("com.ainative.unity.input", dependencies)
            self.assertNotIn("com.ainative.unity.input.ui", dependencies)
            self.assertNotIn("com.ainative.unitycore.input", dependencies)
            self.assertNotIn("com.ainative.unitycore.input.ui", dependencies)
            self.assertFalse(any((game / "Unity/Assets").rglob("AiNative.Input.dll")))
            run(game, "dotnet", "build", "Runner")
            scene = "Unity/Assets/StreamingAssets/game.scenario.json"
            command = ("--commands", "click.commands.json")
            self.assertEqual(cli(game, "run", "--scenario", scene, "--seed", "0", *command)["observation"], 1)
            rules = game / "Unity/Assets/Game/Rules/ScoreRules.cs"
            before = rules.read_bytes()
            self.assertIn(b"_score + 1", before)
            rules.write_bytes(before.replace(b"_score + 1", b"_score + 2"))
            run(game, "dotnet", "build", "Runner")
            self.assertEqual(cli(game, "run", "--scenario", scene, "--seed", "0", *command,
                                 "--snapshot-out", "v2.snapshot.json", "--replay-out", "v2.replay.json")["observation"], 2)
            self.assertEqual(cli(game, "replay", "--input", "v2.replay.json")["observation"], 2)
            self.assertEqual(cli(game, "run", "--snapshot", "v2.snapshot.json", *command)["observation"], 4)
            self.assertEqual(run(game / "Framework", "git", "status", "--porcelain"), "")
            run(game, "git", "add", "--", str(rules))
            run(game, "git", "-c", "user.name=Starter Test", "-c", "user.email=test@example.invalid",
                "commit", "-qm", "Create game")

            # 使用当前检出作为发行远程仓库的替身，包括 CI 的分离 HEAD。
            clone = folder / "Fresh clone"
            run(folder, "git", "-c", "protocol.file.allow=always", "-c", f"url.{ROOT.as_uri()}.insteadOf={upstream}",
                "clone", "--recurse-submodules", "--", str(game), str(clone))
            self.assertFalse((clone / "Unity/Assets/Plugins/Framework/AiNative.Hosting.dll").exists())
            run(clone, sys.executable, "Framework/scripts/prepare_game.py", "Unity")
            check_unitycore(self, clone)
            run(clone, "dotnet", "build", "Runner")
            self.assertEqual(cli(clone, "run", "--scenario", scene, "--seed", "0", *command)["observation"], 2)
            self.assertEqual(run(clone, "git", "status", "--porcelain"), "")


if __name__ == "__main__":
    unittest.main()
