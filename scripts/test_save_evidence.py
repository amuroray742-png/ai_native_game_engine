"""Synthetic Windows archives exercise validation, never stand in for a Player run."""
import json
from pathlib import Path
import tempfile
import unittest

import verify_saves


class ArchiveTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.write("framework.txt", "a" * 40)
        self.cases = ''.join(f'<test-case name="{name}" fullname="SaveEditorProbe.{name}" result="Passed"/>'
                             for name in ("LaunchWithReload", "LaunchWithoutReload"))
        self.write("editor.xml", "<test-run>" + self.cases + "</test-run>")
        for kind in ("ordinary", "acceptance"):
            self.write(kind + "/assemblies.txt", "AiNative.Save.dll\nAiNative.Save.Storage.dll\nAiNative.UnityCore.Save.dll\nGame.PlayerSave.dll\n")
        self.rows = [dict(mode=mode, samples=200, captureMs=[1, 2, 3], endToEndMs=[1, 2, 3],
                          applyMs=[1, 2, 3], captureAllocationBytes=[1, 2, 3], queueDepth=0,
                          writeBytes=50, sampledManagedPeakBytes=42) for mode in ("full", "incremental")]
        for phase in ("upgrade", "restart", "timing"):
            self.write(phase + ".log", "SAVE_CODEC_OK\nSAVE_OK " + phase + "\n")
        self.timing()

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def timing(self):
        self.write("timing.json", json.dumps(self.rows))
        self.write("timing.log", "SAVE_CODEC_OK\n" + "".join("SAVE_PERF " + json.dumps(r) + "\n" for r in self.rows)
                   + "SAVE_OK timing\n")

    def test_complete_archive_and_missing_allocation_counter(self):
        self.assertEqual(verify_saves.player_report(self.root)["timing"], self.rows)
        self.rows[0]["captureAllocationBytes"] = [0, 0, 0]
        self.timing()
        self.assertIsNone(verify_saves.player_report(self.root)["timing"][0]["captureAllocationBytes"])

    def test_mixed_or_wrong_fixture_results_are_not_a_pass(self):
        for cases in (self.cases + '<test-case name="LaunchWithReload" result="Failed"/>',
                      self.cases.replace("SaveEditorProbe.", "Unrelated.")):
            with self.subTest(cases=cases), self.assertRaises(ValueError):
                self.write("editor.xml", "<test-run>" + cases + "</test-run>")
                verify_saves.player_report(self.root)

    def test_inventory_rejects_leaks_and_missing_runtime(self):
        for inventory in ("AiNative.Save.dll", "AiNative.Save.dll\nAiNative.Save.Storage.dll\nAiNative.UnityCore.Save.dll\nGame.PlayerSave.dll\nSaveEditorProbe.dll",
                          "AiNative.Save.dll\nAiNative.Save.Storage.dll\nAiNative.UnityCore.Save.dll\nGame.PlayerSave.dll\nAiNative.UnityCore.TestSupport.dll"):
            with self.subTest(inventory=inventory), self.assertRaises(ValueError):
                self.write("ordinary/assemblies.txt", inventory)
                verify_saves.player_report(self.root)

    def test_rejects_wrong_phase_duplicate_or_failure(self):
        for evidence in ("SAVE_OK restart-old", "SAVE_OK restart\nSAVE_OK restart", "SAVE_TIMEOUT\nSAVE_OK restart"):
            with self.subTest(evidence=evidence), self.assertRaises(ValueError):
                self.write("restart.log", "SAVE_CODEC_OK\n" + evidence)
                verify_saves.player_report(self.root)

    def test_timing_only_between_codec_and_success_in_timing_phase(self):
        for phase in ("timing", "upgrade"):
            with self.subTest(phase=phase), self.assertRaises(ValueError):
                self.timing()
                rows = (self.root / "timing.log").read_text().splitlines()[1:-1]
                markers = ["SAVE_CODEC_OK", f"SAVE_OK {phase}", *rows]
                self.write(phase + ".log", "\n".join(markers))
                verify_saves.player_report(self.root)

    def test_runtime_and_runner_inventory(self):
        path = "acceptance/assemblies.txt"
        inventory = (self.root / path).read_text()
        for extra in ("Unity.InputSystem.TestFramework.dll", "UnityEditor.TestRunner.dll", "UnityEngine.TestRunner.dll"):
            with self.subTest(dll=extra), self.assertRaises(ValueError):
                self.write(path, inventory + extra)
                verify_saves.player_report(self.root)
        self.write(path, inventory.replace("AiNative.UnityCore.Save.dll", ""))
        with self.assertRaises(ValueError):
            verify_saves.player_report(self.root)

    def test_live_timing_and_archive_require_every_metric(self):
        del self.rows[0]["captureMs"]
        self.timing()
        with self.assertRaises(ValueError):
            verify_saves.check_phase(self.root / "timing.log", "timing")

    def test_timing_must_match_player_log(self):
        self.rows[1]["writeBytes"] += 1
        self.write("timing.json", json.dumps(self.rows))
        with self.assertRaises(ValueError):
            verify_saves.player_report(self.root)

    def test_unknown_revision_is_not_evidence(self):
        self.write("framework.txt", "dirty")
        with self.assertRaises(ValueError):
            verify_saves.player_report(self.root)
