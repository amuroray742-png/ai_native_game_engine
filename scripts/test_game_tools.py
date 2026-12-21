"""Run real tools on standalone, game-owned examples."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

import game_tools
import game_upgrade

from new_game import ROOT, create
from test_new_game import check_unitycore, run

TOOL = (sys.executable, "Framework/scripts/game.py")
URL = "https://framework.invalid/game-tools.git"


class GameToolsTests(unittest.TestCase):
    def test_mac_build_keeps_provenance_outside_the_signed_bundle(self):
        with tempfile.TemporaryDirectory() as tmp:
            game = Path(tmp).resolve()
            output = game / "player"
            args = mock.Mock(target="macos", output=output)

            def build_player(command, **kwargs):
                bundle = Path(command[command.index("--output") + 1])
                manifest = Path(command[command.index("--provenance-path") + 1])
                self.assertEqual(bundle, output / "Game.app")
                self.assertEqual(manifest, output / "unity-build.provenance.json")
                bundle.mkdir()

            with mock.patch("game_tools.doctor"), mock.patch("game_tools.subprocess.run", side_effect=build_player):
                game_tools.build(game, {"multiplayer"}, args)

    def test_templates_finish_replay_and_restore(self):
        with tempfile.TemporaryDirectory(prefix="play-") as tmp:
            parent = Path(tmp).resolve()
            expected = {"turn-based": "Player 1 wins", "realtime": "All flags collected", "realtime-physics": "Gate reached"}
            for preset, outcome in expected.items():
                with self.subTest(preset=preset):
                    game = parent / preset
                    run(parent, sys.executable, str(ROOT / "scripts/game.py"), "create", str(game),
                        "--template", preset, "--mode", "multiplayer", "--non-interactive", "--framework-url", URL)
                    check_unitycore(self, game)
                    run(game, *TOOL, "doctor", "--headless")
                    linux = subprocess.run([*TOOL, "build", "--target", "linux", "--output", "TestResults/linux"],
                                           capture_output=True, cwd=game)
                    self.assertIn(b"multiplayer asset bundle", linux.stderr)
                    self.assertFalse((game / "TestResults/linux").exists())
                    self.assertFalse((game / "Unity/Assets/Game/Rules/ScoreRules.cs").exists())
                    run(game, *TOOL, "verify", "--headless", "--output", "TestResults/verify")
                    result = json.loads(run(game, *TOOL, "report", "TestResults/verify"))
                    self.assertTrue(result["passed"])
                    report = result["reports"][0]
                    self.assertEqual(report["observation"]["result"], outcome)
                    self.assertEqual(report["rejected"], 0)
                    run(game, *TOOL, "fuzz", "--seeds", "1", "--ticks", "12", "--output", "TestResults/fuzz")
                    self.assertTrue(json.loads((game / "TestResults/fuzz/summary.json").read_bytes())["passed"])
                    self.assertEqual(report["replay"], "ReplayMatched")
                    server = json.loads(run(game, "dotnet", "Server/bin/Release/net10.0/Server.dll", "demo"))
                    self.assertEqual(server, report["observation"])
                    self.assertEqual(json.loads(run(game, *TOOL, "run"))["observation"], server)
                    if preset == "turn-based":
                        run(game, *TOOL, "benchmark", "--rounds", "2", "--output", "TestResults/bench")
                        samples = json.loads(run(game, *TOOL, "report", "TestResults/bench"))
                        self.assertEqual(len(samples["reports"][0]["processMs"]), 2)
                        self.assertNotEqual(subprocess.run([*TOOL, "verify", "--headless", "--output", "TestResults/bench"],
                                                          cwd=game, capture_output=True).returncode, 0)

    def test_legacy_test_assembly_with_guids_is_not_mixed_with_names(self):
        with tempfile.TemporaryDirectory() as tmp:
            game = create(Path(tmp) / "Game", URL)
            tests = game / "Unity/Assets/Tests"
            (tests / "ReplayPlayTests.cs").unlink()
            (tests / "ReplayPlayTests.cs.meta").unlink()
            path = tests / "ScorePlayTests.asmdef"
            assembly = json.loads(path.read_bytes())
            from game_features import assembly_guid
            guid = assembly_guid(game / "Unity/Assets/Game/Rules/Game.Rules.asmdef.meta")
            assembly["references"] = [guid]
            path.write_text(json.dumps(assembly))
            before = path.read_bytes()
            with self.assertRaisesRegex(ValueError, "GUID"):
                game_upgrade.prepare(game)
            self.assertEqual(path.read_bytes(), before)
            self.assertFalse((tests / "ReplayPlayTests.cs").exists())

    def test_bootstrap_from_old_game_and_rollback(self):
        with tempfile.TemporaryDirectory(prefix="bootstrap-") as tmp:
            parent = Path(tmp).resolve()
            old, game = parent / "sdk", parent / "game"
            run(parent, "git", "clone", "--quiet", "--no-hardlinks", str(ROOT), str(old))
            run(old, "git", "checkout", "--detach", "2d96cb5")
            run(old, sys.executable, "scripts/game.py", "create", str(game),
                "--non-interactive", "--framework-url", URL)
            rules = game / "Unity/Assets/Game/Rules/ScoreRules.cs"
            probe = game / "Unity/Assets/Tests/ReplayPlayTests.cs"
            self.assertFalse(probe.exists())
            custom = rules.read_bytes().replace(b"_score + 1", b"_score + 2")
            rules.write_bytes(custom)
            sdk = game / "global.json"
            custom_sdk = sdk.read_bytes() + b"\n"
            sdk.write_bytes(custom_sdk)
            run(game, "git", "add", "-A")
            run(game, "git", "-c", "user.name=Tester", "-c", "user.email=test@example.invalid", "commit", "-qm", "Old game")
            target = run(ROOT, "git", "rev-parse", "HEAD")
            run(game / "Framework", "git", "fetch", "--quiet", str(ROOT), target)
            run(game / "Framework", "git", "checkout", "--detach", target)
            module = game / "Unity/Assets/Game/Rules/ScoreModule.cs"
            renamed = module.with_name("CustomScore.cs")
            module.rename(renamed)
            try:
                with self.assertRaisesRegex(ValueError, "Game.Hosting"):
                    game_upgrade.prepare(game)
            finally:
                renamed.rename(module)
            guid = module.with_suffix(".cs.meta").read_bytes()
            with mock.patch("game_upgrade.subprocess.run", side_effect=subprocess.CalledProcessError(1, "prepare")):
                with self.assertRaises(subprocess.CalledProcessError):
                    game_upgrade.prepare(game)
            self.assertFalse(probe.exists())
            failure = subprocess.run([*TOOL, "verify", "--output", "TestResults/missing"], cwd=game, capture_output=True)
            self.assertIn(b"Unity replay test missing", failure.stderr)
            run(game / "Framework", "git", "checkout", "--detach", "2d96cb5")
            self.assertEqual(run(game, "git", "status", "--porcelain"), "")
            run(game, sys.executable, str(ROOT / "scripts/game.py"), "upgrade", target, "--apply", "--headless",
                "--output", "TestResults/migrate")
            report = json.loads((game / "TestResults/migrate/upgrade.json").read_bytes())
            self.assertTrue(report["compatible"])
            self.assertFalse(report["syncSdk"])
            self.assertEqual(sdk.read_bytes(), custom_sdk)
            self.assertEqual(report["before"]["observation"], 2)
            self.assertEqual(run(game / "Framework", "git", "rev-parse", "HEAD"), target)
            check_unitycore(self, game)
            self.assertEqual(rules.read_bytes(), custom)
            self.assertFalse(module.exists())
            self.assertEqual((game / "Unity/Assets/Game/Hosting/ScoreModule.cs.meta").read_bytes(), guid)
            self.assertTrue(probe.is_file())

    def test_upgrade_preview_and_rejected_target_preserve_project(self):
        with tempfile.TemporaryDirectory(prefix="upgrade-") as tmp:
            game = create(Path(tmp) / "Game", URL)
            run(game, "git", "-c", "user.name=Template", "-c", "user.email=test@example.invalid", "commit", "-qm", "Game")
            head = run(game / "Framework", "git", "rev-parse", "HEAD")
            run(game, *TOOL, "upgrade", head, "--headless", "--output", "TestResults/preview")
            self.assertTrue(json.loads((game / "TestResults/preview/verification/summary.json").read_bytes())["passed"])
            failed = subprocess.run([*TOOL, "upgrade", "does-not-exist", "--apply", "--headless",
                                     "--output", "TestResults/bad"], cwd=game, capture_output=True)
            self.assertNotEqual(failed.returncode, 0)
            self.assertEqual(run(game, "git", "status", "--porcelain"), "")
            self.assertEqual(run(game / "Framework", "git", "rev-parse", "HEAD"), head)


if __name__ == "__main__":
    unittest.main()
