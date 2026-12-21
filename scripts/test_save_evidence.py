"""Exercise current archive checks using synthetic evidence only."""
import json
import unittest

import save_release
from test_save_release import ReleaseFixture
from verify_save_maintenance import measurements, run as run_maintenance


class ArchiveTests(ReleaseFixture):
    def setUp(self):
        super().setUp()
        self.fixture()
        self.product = json.loads((self.player / "isolation.json").read_bytes())["acceptance"]

    def test_complete_archive_and_missing_allocation_counter(self):
        timing = save_release.player_report(self.player)["timing"]
        self.assertEqual(["full", "incremental"], [item["mode"] for item in timing])
        self.assertEqual([100] * 3, timing[0]["captureAllocationBytes"])
        for filename in ("timing.log", "timing.json"):
            path = self.player / filename
            path.write_text(path.read_text().replace("[100, 100, 100]", "[0, 0, 0]"))
        self.reindex()
        self.assertIsNone(save_release.player_report(self.player)["timing"][0]["captureAllocationBytes"])

    def test_archive_cannot_supply_maintenance_binaries(self):
        with self.assertRaisesRegex(ValueError, "full generated project"):
            run_maintenance(self.player, self.player / "maintenance")

    def test_mac_archive_cannot_supply_the_windows_baseline(self):
        for kind in ("ordinary", "acceptance"):
            path = self.player / kind / "build.json"
            path.write_text(path.read_text().replace("windows-x64", "macos-arm64"))
        self.reindex()
        save_release.player_report(self.player, target="macos-arm64")
        with self.assertRaisesRegex(ValueError, "Wrong build identity"):
            save_release.assess(self.report, self.player, ["macos-arm64"], "normal", None)

    def test_mixed_or_wrong_fixture_results_are_not_a_pass(self):
        path = self.player / "editor.xml"
        original = path.read_text()
        for xml in (original.replace("</cases>", '<test-case name="LaunchWithReload" result="Failed"/></cases>'),
                    original.replace("SaveEditorProbe.", "Unrelated.")):
            path.write_text(xml)
            self.reindex()
            with self.assertRaisesRegex(ValueError, "Editor launch"):
                save_release.player_report(self.player)

    def test_inventory_rejects_leaks_and_missing_runtime(self):
        names = (self.player / "ordinary/assemblies.txt").read_text().splitlines()
        for invalid in (["AiNative.Save.dll"], names + ["SaveEditorProbe.dll"],
                        names + ["AiNative.UnityCore.TestSupport.dll"]):
            with self.assertRaisesRegex(ValueError, "assembly isolation"):
                save_release.check_inventory(invalid)

    def test_rejects_wrong_phase_duplicate_or_failure(self):
        path = self.player / "restart.log"
        original = path.read_text()
        for evidence in ("SAVE_OK restart-old", "SAVE_OK restart\nSAVE_OK restart", "SAVE_TIMEOUT\nSAVE_OK restart"):
            path.write_text(original.replace("SAVE_OK restart", evidence))
            self.reindex()
            with self.assertRaisesRegex(ValueError, "Missing Player"):
                save_release.player_report(self.player)

    def test_timing_only_between_codec_and_success_in_timing_phase(self):
        timing = (self.player / "timing.log").read_text().splitlines()[2:-1]
        for phase in ("timing", "upgrade"):
            path = self.player / (phase + ".log")
            lines = [line for line in path.read_text().splitlines() if not line.startswith(("SAVE_PERF ", "SAVE_SCALE "))]
            path.write_text("\n".join(lines + timing))
            with self.assertRaises(ValueError):
                save_release.check_phase(path, phase, self.product)

    def test_runtime_and_runner_inventory(self):
        inventory = (self.player / "acceptance/assemblies.txt").read_text().splitlines()
        for extra in ("Unity.InputSystem.TestFramework.dll", "UnityEditor.TestRunner.dll", "UnityEngine.TestRunner.dll"):
            with self.assertRaises(ValueError):
                save_release.check_inventory(inventory + [extra])
        with self.assertRaises(ValueError):
            save_release.check_inventory(set(inventory) - {"AiNative.UnityCore.Save.dll"})

    def test_live_timing_and_archive_require_every_metric(self):
        for filename in ("timing.log", "timing.json"):
            path = self.player / filename
            path.write_text(path.read_text().replace('"captureMs"', '"missing"'))
        self.reindex()
        with self.assertRaisesRegex(ValueError, "captureMs"):
            save_release.player_report(self.player)

    def test_timing_must_match_player_log(self):
        path = self.player / "timing.json"
        rows = json.loads(path.read_bytes())
        rows[1]["writeBytes"] += 1
        path.write_text(json.dumps(rows))
        self.reindex()
        with self.assertRaisesRegex(ValueError, "match Player"):
            save_release.player_report(self.player)

    def test_unknown_revision_is_not_evidence(self):
        (self.player / "framework.txt").write_text("dirty")
        self.reindex()
        with self.assertRaisesRegex(ValueError, "Framework revision"):
            save_release.player_report(self.player)


class MaintenanceTests(unittest.TestCase):
    def setUp(self):
        self.lines = ["SAVE_CODEC_OK", "SAVE_ROOT probe saves/acceptance", "SAVE_CYCLE 11 9999 100"]
        for i in range(1, 401):
            self.lines.append(f"SAVE_CYCLE {i + 11} {i if i % 10 else 300 + i // 10} {100 + i % 10}")
        self.lines.extend(["SAVE_MAINTENANCE 64 262144 10 400", "SAVE_OK maintenance"])

    def test_warmup_excluded_and_nearest_rank_for_each_group(self):
        result = measurements(self.lines, "probe")
        self.assertEqual(400, result["all"]["samples"])
        self.assertEqual(399, result["all"]["maxMs"])
        self.assertEqual(360, result["ordinary"]["samples"])
        self.assertEqual(379, result["ordinary"]["p95Ms"])
        self.assertEqual(40, result["maintenance"]["over250Ms"])
        self.assertEqual(338, result["maintenance"]["p95Ms"])

    def test_missing_duplicate_or_wrong_run(self):
        for rows in (self.lines[:-1], self.lines[:20] + self.lines[21:], self.lines + ["SAVE_TIMEOUT"],
                     self.lines[:4] + [self.lines[3]] + self.lines[5:]):
            with self.assertRaises(ValueError):
                measurements(rows, "probe")
        with self.assertRaises(ValueError):
            measurements(self.lines, "other")

    def test_nonfinite_time_and_incorrect_reclamation(self):
        for index, row in [(3, "SAVE_CYCLE 12 nan 101"), (3, "SAVE_CYCLE 12 1 99"),
                           (12, "SAVE_CYCLE 21 301 110")]:
            with self.assertRaises(ValueError):
                measurements(self.lines[:index] + [row] + self.lines[index + 1:], "probe")
