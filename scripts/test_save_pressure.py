"""Synthetic pressure-probe records, not device measurements."""
import unittest

from verify_save_pressure import MS, analyze, schedule, windows


class PressureTests(unittest.TestCase):
    def setUp(self):
        self.plan = schedule("copy", 2, 500, 1500, 2)
        self.workers = [[[i * MS, (i + 500) * MS, 150 * MS, 8] for i in (500, 2000)] for _ in range(2)]
        self.bursts = windows(self.plan, 500 * MS, self.workers)
        self.lines = ["SAVE_CODEC_OK", "SAVE_ROOT probe saves/acceptance", "SAVE_CYCLE 11 900 100"]
        for i in range(400):
            t = (1 + i * 50) * MS
            self.lines.append(f"SAVE_CYCLE {i + 12} 30 {100 + (i + 1) % 10}")
            stamps = " ".join(str(t + offset * MS) for offset in (0, 1, 12, 20, 21, 29, 49))
            self.lines.append(f"SAVE_PRESSURE {i + 12} {stamps} {15 * MS} 2")
        self.lines.extend(["SAVE_MAINTENANCE 64 262144 10 400", "SAVE_OK pressure"])

    def test_warmup_and_actual_worker_overlap(self):
        self.workers[1][0][0] += 40 * MS
        bursts = windows(self.plan, 500 * MS, self.workers)
        rows, report = analyze(self.lines, "probe", bursts)
        self.assertEqual(400, report["all"]["samples"])
        self.assertEqual(40, report["maintenance"]["samples"])
        self.assertEqual(19, report["overlapping"]["samples"])
        self.assertEqual(300, bursts[0]["cpuMs"])
        self.assertEqual(0, rows[10]["burst"])
        self.assertEqual(1, rows[11]["burst"])
        self.assertEqual(2, rows[40]["burst"])

    def test_bounds_and_missing_load(self):
        for args in [("idle", 1, 500, 1500, 2), ("copy", 0, 500, 1500, 2), ("cpu", 49, 500, 1500, 2),
                     ("cpu", 1, 500, 900, 2), ("copy", 1, 500, 1500, 13), ("copy", 1, 500, 1500, 0)]:
            with self.assertRaises(ValueError):
                schedule(*args)
        for workers in [self.workers[:1], [self.workers[0], []]]:
            with self.assertRaises(ValueError):
                windows(self.plan, 500 * MS, workers)
        for bad in [[800, 1000, 100, 5], [500, 999, 100, 2], [500, 1000, 0, 8], [500, 1000, 5, 0]]:
            self.workers[1][0] = [v * MS for v in bad]
            with self.assertRaises(ValueError):
                windows(self.plan, 500 * MS, self.workers)

    def test_wrong_phase_and_corrupt_trace(self):
        for index, invalid in [(-1, "SAVE_OK maintenance"), (3, "SAVE_CYCLE 12 10 101"),
                               (3, "SAVE_CYCLE 12 80 101"), (3, "SAVE_CYCLE 12 30 99"),
                               (4, self.lines[6]), (4, self.lines[4].replace("15000000 2", "50000000 2")),
                               (4, self.lines[4].replace("13000000", "1000000"))]:
            with self.assertRaises(ValueError):
                analyze(self.lines[:index] + [invalid] + (self.lines[index + 1:] if index != -1 else []),
                        "probe", self.bursts)
        with self.assertRaises(ValueError):
            analyze(self.lines[:-3] + self.lines[-2:], "probe", self.bursts)
        with self.assertRaises(ValueError):
            analyze(self.lines, "probe", [dict(self.bursts[0], lastNs=21000 * MS)])

    def test_slow_samples_outside_windows_are_included(self):
        self.lines[-4] = "SAVE_CYCLE 411 300 100"
        t = 19951 * MS
        stamps = " ".join(str(t + offset * MS) for offset in (0, 1, 12, 20, 21, 299, 349))
        self.lines[-3] = f"SAVE_PRESSURE 411 {stamps} {15 * MS} 2"
        _, report = analyze(self.lines, "probe", self.bursts)
        self.assertEqual([411], report["over250Revisions"])
        self.assertEqual(1, report["maintenance"]["over250Ms"])
        self.assertEqual(0, report["overlapping"]["over250Ms"])

    def test_store_stall_spanning_two_bursts_is_counted_once(self):
        self.lines[3] = "SAVE_CYCLE 12 2600 101"
        self.lines[4] = "SAVE_PRESSURE 12 1000000 2000000 3000000 4000000 5000000 2600000000 2649000000 30000000 2"
        for i in range(6, 803, 2):
            parts = self.lines[i].split()
            parts[2:9] = [str(int(v) + 2600 * MS) for v in parts[2:9]]
            self.lines[i] = " ".join(parts)
        rows, report = analyze(self.lines, "probe", self.bursts)
        self.assertEqual((1, 2), (rows[0]["burst"], rows[0]["lastBurst"]))
        self.assertEqual(1, report["overlapping"]["samples"])
        self.assertEqual([12], report["over250Revisions"])

    def test_partial_startup_reaps_only_our_children(self):
        from unittest.mock import Mock, patch
        from verify_save_pressure import launch

        child = Mock()
        child.poll.return_value = None
        with patch("verify_save_pressure.subprocess.Popen", side_effect=[child, OSError("start")]):
            with self.assertRaises(OSError):
                launch("Player", "log", self.plan)
        child.kill.assert_called_once()
        child.wait.assert_called_once()
        child.stdin.close.assert_called_once()
        child.stdout.close.assert_called_once()

    def test_utility_requires_workers_and_confirmed_class(self):
        from verify_save_pressure import worker_classes

        with self.assertRaises(ValueError):
            schedule("idle", 0, 500, 1500, 12, "utility")
        plan = schedule("copy", 2, 500, 1500, 12, "utility")
        self.assertEqual([17], worker_classes(plan, [{"qos": 17}, {"qos": 17}]))
        with self.assertRaises(ValueError):
            worker_classes(plan, [{"qos": 17}, {"qos": 33}])

    def test_fixed_work_requires_all_copies_and_overlapping_workers(self):
        plan = schedule("copy", 2, 500, 1500, 1, copies=8)
        counter = [[500 * MS, 700 * MS, 80 * MS, 8]]
        self.assertEqual(16, windows(plan, 500 * MS, [counter, counter])[0]["copies"])
        for trial in [[500, 700, 7], [500, 1001, 8], [700, 900, 8]]:
            start, end, copies = trial
            with self.assertRaises(ValueError):
                windows(plan, 500 * MS, [counter, [[start * MS, end * MS, 80 * MS, copies]]])
        with self.assertRaises(ValueError):
            schedule("cpu", 2, 500, 1500, 1, copies=8)

    def test_failure_keeps_requested_schedule_and_worker_records(self):
        import json
        from pathlib import Path
        from tempfile import TemporaryDirectory
        from unittest.mock import patch
        import verify_save_pressure as verify

        with TemporaryDirectory() as folder:
            root = Path(folder)
            sentinel = root / "saves/game"
            sentinel.parent.mkdir()
            sentinel.write_bytes(b"probe")
            store = root / "TestResults/acceptance"
            store.mkdir(parents=True)
            (store / "build.json").write_text(json.dumps(dict(executable="exe", assembly="lib")))
            output = root / "out"
            with (patch.object(verify, "TARGET", "macos-arm64"),
                  patch.object(verify, "player_report", return_value={"isolation": {"acceptance": "probe"}}),
                  patch.object(verify, "profile_root", return_value=root),
                  patch.object(verify, "player_binaries", return_value=("exe", "lib")),
                  patch.object(verify.os, "access", return_value=False),
                  patch.object(verify, "digest", side_effect=str),
                  patch.object(verify, "launch", return_value=(253, []))):
                with self.assertRaisesRegex(ValueError, "Missing worker"):
                    verify.run(root, output, self.plan, 1)
            self.assertEqual(dict(plan=self.plan, startNs=253, workers=[]),
                             json.loads((output / "workers-1.json").read_bytes()))
            self.assertFalse((output / "summary.json").exists())

    def test_broken_signal_pipe_does_not_skip_remaining_children_or_player(self):
        from unittest.mock import Mock, patch
        from verify_save_pressure import launch

        first, second, player = Mock(), Mock(), Mock()
        for process in (first, second, player):
            process.poll.return_value = None
        first.stdin.flush.side_effect = [None, BrokenPipeError("signal")]
        first.stdin.close.side_effect = BrokenPipeError("cleanup")
        player.stdin = player.stdout = None
        log = Mock()
        log.read_bytes.return_value = b"SAVE_CYCLE 11 "
        with (patch("verify_save_pressure.subprocess.Popen", side_effect=[first, second, player]),
              patch("verify_save_pressure.time.sleep")):
            with self.assertRaisesRegex(BrokenPipeError, "signal"):
                launch("Player", log, self.plan)
        for process in (first, second, player):
            process.kill.assert_called_once()
            process.wait.assert_called_once()
        second.stdout.close.assert_called_once()
