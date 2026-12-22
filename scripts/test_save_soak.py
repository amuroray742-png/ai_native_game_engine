"""Synthetic checks for the one-hour save measurements, never device evidence."""
import unittest

from verify_save_soak import parse_log, summarize


class SaveSoakTests(unittest.TestCase):
    def setUp(self):
        self.lines = ["SAVE_CODEC_OK", "SAVE_ROOT probe saves/acceptance", "SAVE_CYCLE 11 9999 100",
                      "SAVE_SOAK 1000 " + "a" * 32]
        for i in range(1, 3601):
            self.lines += [f"SAVE_CYCLE {11+i} {300 if i % 10 == 0 else 100} {100+i%10}",
                           f"SAVE_MEMORY {11+i} {1000*i} 10 20 30 0 {i*100}"]
        self.lines += ["SAVE_MAINTENANCE 64 262144 10 3600", "SAVE_OK soak"]
        self.memory = [dict(unixMs=1000+i, activeMs=i, footprintBytes=4000, rssBytes=8000)
                       for i in range(0, 3600000, 1000)]

    def test_excludes_warmup_and_preserves_cycle_and_window_boundaries(self):
        epoch, _, commits = parse_log(self.lines, "probe")
        report = summarize(commits, self.memory, epoch)
        self.assertEqual(360, report["overall"]["maintenance"]["samples"])
        self.assertEqual(300, report["overall"]["all"]["p95Ms"])
        self.assertEqual(300, report["overall"]["all"]["maxMs"])
        self.assertEqual(100, report["overall"]["ordinary"]["p95Ms"])
        windows = report["tenMinuteWindows"]
        self.assertEqual([599, 600, 600, 600, 600, 601], [r["all"]["samples"] for r in windows])
        self.assertEqual([600] * 6, [r["memorySamples"] for r in windows])
        self.assertEqual(4000, report["overall"]["footprintBytes"]["median"])

    def test_rejects_partial_or_corrupt_player_evidence(self):
        for index, marker in [(4, "SAVE_CYCLE 12 nan 101"), (5, "SAVE_MEMORY 13 1000 10 20 30 0 100"),
                              (4, "SAVE_CYCLE 12 1001.1 101"), (5, "SAVE_MEMORY 12 1000 10 20 0 0 100"),
                              (22, "SAVE_CYCLE 21 300 110"), (-2, "SAVE_MAINTENANCE 64 262144 10 3590"),
                              (-3, "SAVE_MEMORY 3611 3599999 10 20 30 0 360000")]:
            lines = self.lines.copy()
            lines[index] = marker
            with self.assertRaises(ValueError):
                parse_log(lines, "probe")
        for lines in (self.lines[:-1], self.lines[:9] + self.lines[10:], self.lines + ["SAVE_TIMEOUT"]):
            with self.assertRaises(ValueError):
                parse_log(lines, "probe")

    def test_missing_samples_or_sleep_invalidate_continuity(self):
        epoch, _, commits = parse_log(self.lines, "probe")
        for records in (self.memory[5:], self.memory[:-5], self.memory[:10] + self.memory[14:],
                        [dict(r, activeMs=r["activeMs"] // 2) for r in self.memory]):
            with self.assertRaises(ValueError):
                summarize(commits, records, epoch)
