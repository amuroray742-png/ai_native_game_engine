"""Run the public agent commands against built examples, including intentional failed checks."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from contextlib import contextmanager
from unittest import mock

import agent_play

from agent_play import EXAMPLES, ROOT


class AgentTests(unittest.TestCase):
    def invoke(self, *args, expected=0):
        result = subprocess.run([sys.executable, "scripts/agent_play.py", *args],
                                cwd=ROOT, capture_output=True, timeout=150)
        self.assertEqual(result.returncode, expected, result.stdout + result.stderr)
        return json.loads(result.stdout) if result.stdout else None

    def test_failure_reduction_preserves_signature_and_full_v2_replay(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "repro"
            self.invoke("fuzz", "--seed", "0", "--seeds", "1", "--ticks", "30", "--output", out,
                        "--invariant", '{"path":["turnIndex"],"max":2}', expected=1)
            for folder in ("failure", "reduced"):
                bundle = out / folder
                report = json.loads((bundle / "failure.json").read_bytes())
                self.assertTrue(report["replayRecorded"])
                self.assertEqual(self.invoke("reproduce", bundle)["reproduced"], 'Observation/["turnIndex"]/max')
                result = subprocess.check_output(["dotnet", EXAMPLES, "replay", "--input", bundle / "replay.json"])
                self.assertEqual(json.loads(result)["code"], "ReplayMatched")
            original = json.loads((out / "failure/failure.json").read_bytes())
            reduced = json.loads((out / "reduced/failure.json").read_bytes())
            self.assertLess(reduced["tick"], original["tick"])
            self.assertEqual(reduced["tick"], 2)
            (out / "reduced/scenario.json").write_bytes(b"{}")
            self.invoke("reproduce", out / "reduced", expected=1)

    def test_timeout_collecting_replay_preserves_original_failure(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "failed"
            args = mock.Mock(action="fuzz", seed=0, seeds=1, ticks=2, budget=0, invariant=None,
                             scenario=ROOT / "examples/data/grid.scenario.json", output=out, policy="random")
            with mock.patch("agent_play.evaluate", return_value=(None, {"signature": "TestFailure"})), \
                    mock.patch("agent_play.subprocess.run", side_effect=subprocess.TimeoutExpired("test", 30)):
                with self.assertRaisesRegex(agent_play.Finding, "TestFailure"):
                    agent_play.batch(args, EXAMPLES)
            self.assertFalse(json.loads((out / "summary.json").read_bytes())["passed"])
            report = json.loads((out / "failure/failure.json").read_bytes())
            self.assertEqual(report["signature"], "TestFailure")
            self.assertFalse(report["replayRecorded"])

    def test_action_failure_after_the_last_tick_repeats_the_query(self):
        original = agent_play.session

        @contextmanager
        def injected(runner, scene, seed, evidence):
            with original(runner, scene, seed, evidence) as ask:
                def request(op, **params):
                    if op == "actions" and evidence["tick"] == 1:
                        evidence["request"] = op
                        raise agent_play.Finding("BrokenQuery")
                    return ask(op, **params)
                yield request

        settings = {"seed": 0, "ticks": 10, "continuity": True, "policy": "random", "invariant": None}
        frames = []
        with mock.patch("agent_play.session", injected):
            for generate in (True, False):
                _, failure = agent_play.evaluate(EXAMPLES, ROOT / "examples/data/grid.scenario.json",
                                                 settings, frames, generate=generate)
                self.assertEqual(len(frames), 1)
                self.assertEqual(failure["signature"], "BrokenQuery")

    def test_snapshot_arguments_cannot_silently_override_seed_or_scenario(self):
        self.invoke("session", "--snapshot", "file", "--scenario", "scene", expected=2)
        self.invoke("session", "--snapshot", "file", "--seed", "0", expected=1)

    def test_completed_games_and_tick_limits_have_separate_denominators(self):
        with tempfile.TemporaryDirectory() as tmp:
            report = self.invoke("balance", "--output", Path(tmp) / "ended", "--policy", "greedy", "--seeds", "2")
            self.assertEqual(report["outcomes"], {"B": 2})
            self.assertEqual(report["ratesAmongCompleted"], {"B": 1.0})
            report = self.invoke("balance", "--output", Path(tmp) / "open", "--ticks", "1", "--seeds", "2")
            self.assertEqual(report["unfinished"], 2)
            self.assertEqual(report["ratesAmongCompleted"], {})

    def test_seeded_continuity_for_grid_and_jolt(self):
        with tempfile.TemporaryDirectory() as tmp:
            for example in ("grid", "physics"):
                options = ["fuzz", "--scenario", ROOT / "examples/data" / (example + ".scenario.json"),
                           "--seed", "2", "--seeds", "1", "--ticks", "25"]
                first = Path(tmp) / (example + "1")
                second = Path(tmp) / (example + "2")
                self.invoke(*options, "--output", first)
                self.invoke(*options, "--output", second)
                self.assertEqual((first / "summary.json").read_bytes(), (second / "summary.json").read_bytes())
                self.invoke(*options, "--output", second, expected=1)


if __name__ == "__main__":
    unittest.main()
