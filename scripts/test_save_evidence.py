"""Exercise current archive checks using synthetic evidence only."""
import json
import unittest

import save_release
from test_save_release import ReleaseFixture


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
