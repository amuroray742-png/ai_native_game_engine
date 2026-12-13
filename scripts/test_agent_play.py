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

    def test_damage_trials_share_a_checkpoint_and_export_v2_replays(self):
        with tempfile.TemporaryDirectory() as tmp:
            output = Path(tmp) / "comparison"
            summary = self.invoke("tune", "--commands", ROOT / "examples/data/grid.trial.commands.json",
                                  "--at", "1", "--field", "attackDamage", "--values", "2", "3", "--output", output)
            self.assertEqual([r["observation"]["units"][1]["health"] for r in summary["results"]], [2, 1])
            record = json.loads((output / "trials.json").read_bytes())
            segments = record["segments"]
            self.assertEqual([s["kind"] for s in segments], ["baseline", "trial", "return", "trial"])
            self.assertEqual(segments[1]["replay"]["commands"], segments[3]["replay"]["commands"])
            self.assertNotEqual(segments[1]["afterHash"], segments[3]["afterHash"])
            for segment in segments:
                start = segment["replay"]["initialSnapshot"]
                for key in ("runtime", "state"):
                    self.assertEqual(start[key], record["checkpoint"][key])
                path = output / "replay.json"
                path.write_text(json.dumps(segment["replay"]))
                replay = subprocess.check_output(["dotnet", EXAMPLES, "replay", "--input", path], cwd=ROOT)
                self.assertEqual(json.loads(replay)["code"], "ReplayMatched")
            with agent_play.session(EXAMPLES, ROOT / "examples/data/grid.scenario.json", 42, {}) as ask:
                self.assertTrue(ask("verifyTrials", record=record)["matched"])
                segments[3]["before"] = 777
                with self.assertRaisesRegex(agent_play.Finding, "InvalidTrial"):
                    ask("verifyTrials", record=record)

    def test_trial_and_run_reject_ambiguous_operations(self):
        with tempfile.TemporaryDirectory() as tmp:
            source = (ROOT / "examples/data/grid.trial.commands.json").read_text(encoding="utf-8")
            commands = Path(tmp) / "invalid.json"
            for invalid in (source.replace('"targetId": 2', '"targetId": 1, "targetId": 2'),
                            source.replace('"formatVersion": 2', '"formatVersion": 2.0')):
                commands.write_text(invalid, encoding="utf-8")
                run = subprocess.run(["dotnet", EXAMPLES, "run", "--commands", commands,
                                      "--scenario", ROOT / "examples/data/grid.scenario.json", "--seed", "42"],
                                     cwd=ROOT, capture_output=True)
                self.assertNotEqual(run.returncode, 0)
                self.invoke("tune", "--commands", commands, "--at", "1", "--field", "attackDamage",
                            "--values", "3", "--output", Path(tmp) / "trial", expected=1)
                self.assertFalse((Path(tmp) / "trial").exists())

    def test_invalid_trials_preserve_queue_checkpoint_and_manual_save(self):
        with agent_play.session(EXAMPLES, ROOT / "examples/data/grid.scenario.json", 42, {}) as ask:
            manual = ask("save")
            ask("submit", command=dict(type="Move", side="A", unitId=1, direction="Right"))
            with self.assertRaisesRegex(agent_play.Finding, "PendingCommands"):
                ask("checkpoint")
            ask("advance")
            snapshot = ask("checkpoint")["snapshot"]
            trial = dict(tick="1", configHash=snapshot["configHash"], field="attackDamage", value=3)
            original = ask("trials")
            for updates, error in [(dict(tick="0"), "StaleTrial"), (dict(configHash="0" * 64), "StaleTrial"),
                                   (dict(value=0), "InvalidConfiguration"),
                                   (dict(field="actionPointsPerTurn", value=1), "RestartRequired")]:
                with self.assertRaisesRegex(agent_play.Finding, error):
                    ask("tune", **{**trial, **updates})
                self.assertEqual(ask("trials"), original)
            ask("submit", command=dict(type="Attack", side="A", unitId=1, targetId=2))
            with self.assertRaisesRegex(agent_play.Finding, "PendingCommands"):
                ask("tune", **trial)
            self.assertEqual(ask("advance")["observation"]["units"][1]["health"], 2)
            with self.assertRaisesRegex(agent_play.Finding, "RevertRequired"):
                ask("tune", **dict(trial, tick="2"))
            ask("revert", tick="2", configHash=snapshot["configHash"])
            ask("tune", **trial)
            self.assertEqual(ask("describe")["configuration"]["attackDamage"], 3)
            ask("restore")
            self.assertEqual(ask("describe")["configuration"]["attackDamage"], 2)
            self.assertEqual(ask("save"), manual)

    def test_drop_trials_use_next_batch_and_restore_random_state(self):
        with agent_play.session(EXAMPLES, ROOT / "examples/data/physics.scenario.json", 42, {}) as ask:
            for _ in range(299):
                ask("advance")
            before = ask("observe")
            snapshot = ask("checkpoint")["snapshot"]
            trial = dict(tick="299", configHash=snapshot["configHash"], field="maxDropBatch", value=1)
            for name in ("dropIntervalSteps", "seats", "workerThreads", "neutralLimit"):
                with self.assertRaisesRegex(agent_play.Finding, "RestartRequired"):
                    ask("tune", **dict(trial, field=name))
            tuned = ask("tune", **trial)
            self.assertEqual(tuned["observation"], before)
            limited = ask("advance")["observation"]
            self.assertEqual(len(limited["bodies"]), len(before["bodies"]) + 1)
            ask("revert", tick="300", configHash=tuned["configHash"])
            self.assertEqual(ask("save"), snapshot)
            normal = ask("advance")["observation"]
            self.assertGreater(len(normal["bodies"]), len(limited["bodies"]))
            ask("revert", tick="300", configHash=snapshot["configHash"])
            self.assertEqual(ask("advance")["observation"], normal)
            record = ask("trials")
            self.assertTrue(ask("verifyTrials", record=record)["matched"])
            self.assertEqual(record["segments"][1]["replay"]["initialSnapshot"]["state"], snapshot["state"])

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
