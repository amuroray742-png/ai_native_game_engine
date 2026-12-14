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


class StarterTests(unittest.TestCase):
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
            dependencies = json.loads((game / "Unity/Packages/manifest.json").read_bytes())["dependencies"]
            self.assertNotIn("com.ainative.unity.input", dependencies)
            self.assertNotIn("com.ainative.unity.input.ui", dependencies)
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
            run(clone, "dotnet", "build", "Runner")
            self.assertEqual(cli(clone, "run", "--scenario", scene, "--seed", "0", *command)["observation"], 2)
            self.assertEqual(run(clone, "git", "status", "--porcelain"), "")


if __name__ == "__main__":
    unittest.main()
