"""Synthetic evidence validates the gate logic only. No device results are produced."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

from save_release import (FIXTURES, REQUIRED, PROBES, PROJECT_FILES, assess, digest, player_report, check_observation,
                          source_inputs, input_digest)


class ReleaseFixture(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.player = self.root / "player"
        self.player.mkdir()
        self.commit = "e" * 40
        self.assembly = "a" * 64
        self.report = {"commit": self.commit, "unverified": [], "failures": [], "skipped": []}

    def fixture(self, allocated=True, latency=50):
        root = self.player
        (root / "framework.txt").write_text(self.commit)
        import xml.etree.ElementTree as ET
        editor = ET.Element("cases", result="Passed", failed="0")
        for name in ("LaunchWithReload", "PlayWhileLockedAndRecover", "FailedOpenStillConsultsExitOwner",
                     "MissingRecoveryDirectoryCannotUnlockExit", "LaunchWithoutReload"):
            ET.SubElement(editor, "test-case", name=name, fullname="SaveEditorProbe." + name, result="Passed")
        ET.ElementTree(editor).write(root / "editor.xml")
        inputs = {"project": {path: "d" * 64 for path in PROBES},
                  "source": {"tests/scaffold/" + Path(path).name: "d" * 64 for path in PROBES}}
        inputs["project"].update({"Unity/" + name: "f" * 64 for name in PROJECT_FILES})
        self.report["inputs"] = input_digest(inputs["source"])
        (root / "inputs.json").write_text(json.dumps(inputs))
        isolation = {"ordinary": "SaveSmoke-" + uuid.uuid4().hex, "acceptance": "SaveProbe-" + uuid.uuid4().hex,
                     "protectedPhases": ["upgrade", "restart", "locked", "timing"]}
        (root / "isolation.json").write_text(json.dumps(isolation))
        for build in ("ordinary", "acceptance"):
            folder = root / build
            folder.mkdir()
            inventory = folder / "assemblies.txt"
            inventory.write_text("AiNative.Save.dll\nAiNative.Save.Storage.dll\nAiNative.UnityCore.Save.dll\nGame.PlayerSave.dll\n")
            identity = {"revision": self.commit, "kind": build, "target": "windows-x64", "probe": build == "acceptance",
                        "inputs": digest(root / "inputs.json"), "product": isolation[build], "settings": "d" * 64,
                        "assembly": self.assembly if build == "ordinary" else "b" * 64,
                        "executable": "c" * 64, "inventory": digest(inventory)}
            (folder / "build.json").write_text(json.dumps(identity))
        ordinary = root / "ordinary"
        (ordinary / "launch.log").write_text("Initialize engine version: 6000.3")
        manifest = ordinary / "manifest.json"
        manifest.write_text(json.dumps(dict(profile="player", revision=1, id=str(uuid.uuid4()))))
        key = digest(manifest).upper().encode()
        (ordinary / "head-1").write_bytes(key + hashlib.sha256(key).hexdigest().upper().encode())
        timing = [dict(mode=mode, samples=200, captureMs=[0.1, 0.2, 0.3], applyMs=[0.1, 0.2, 0.3],
                       endToEndMs=[1, latency, latency + 1], captureAllocationBytes=[100 if allocated else 0] * 3,
                       queueDepth=1, writeBytes=123456, sampledManagedPeakBytes=800000)
                  for mode in ("full", "incremental")]
        (root / "timing.json").write_text(json.dumps(timing))
        traces = {"upgrade": "SAVE_FROZEN_V1 " + digest(FIXTURES / "basic-v1.json") +
                             "\nSAVE_HIT Load A\nSAVE_HIT Add point\nSAVE_HIT Save A",
                  "restart": "SAVE_HIT Continue\nSAVE_HIT Load B",
                  "locked": "SAVE_HIT Add point\nSAVE_HIT Cancel exit\nSAVE_HIT Retry",
                  "timing": "\n".join("SAVE_PERF " + json.dumps(item) for item in timing)}
        for points in (1, 8, 32, 64):
            row = dict(points=points, bytesPerPoint=262144, samples=40, captureMs=[1, 2, 3], publishMs=[1, 2, 3],
                       captureAllocationBytes=[0, 0, 0], queueDepth=1, writeBytes=10500000, sampledManagedPeakBytes=12000000)
            traces["timing"] += "\nSAVE_SCALE " + json.dumps(row)
        for phase, log in traces.items():
            prefix = "SAVE_CODEC_OK\nSAVE_ROOT " + isolation["acceptance"] + " saves/acceptance\n"
            (root / (phase + ".log")).write_text(prefix + log + "\nSAVE_OK " + phase)
        self.reindex()

    def reindex(self):
        (self.player / "archive.json").write_text(json.dumps({name: digest(self.player / name) for name in REQUIRED}))

    def evidence(self, name, observed, assembly=None):
        root = self.root / "windows-x64"
        root.mkdir(exist_ok=True)
        log = root / (name + ".log")
        log.write_text("Unit test only\n")
        (root / (name + ".json")).write_text(json.dumps(dict(
            target="windows-x64", check=name, revision=self.commit, assembly=assembly or self.assembly,
            device="test", observed=observed, logSha256=digest(log))))


class ReleaseTests(ReleaseFixture):
    def test_equivalent_uuids_do_not_prove_a_new_commit(self):
        before = uuid.uuid4()
        record = dict(before=str(before), reopened=before.hex.upper(), retry=str(uuid.uuid4()),
                      injected=False, status="InsufficientSpace")
        check_observation("disk-full", record)
        for retry in (before.hex, str(before).upper(), str(uuid.UUID(int=0))):
            with self.assertRaises(ValueError):
                check_observation("disk-full", dict(record, retry=retry))
        for check in ("suspend", "terminate", "power-loss"):
            data = dict(acknowledged=str(before), reopened=before.hex.upper(), awards=1, durability="Strong")
            check_observation(check, data)
            with self.assertRaises(ValueError):
                check_observation(check, dict(data, reopened=str(uuid.uuid4())))

    def test_dirty_inputs_and_replaced_probe_are_rejected(self):
        self.fixture()
        with patch("save_release.subprocess.check_output", return_value=b" M tests/scaffold/SaveTiming.cs\0"):
            with self.assertRaisesRegex(ValueError, "Clean checkout"):
                source_inputs(self.root)
        self.report["inputs"] = "a" * 64
        with self.assertRaisesRegex(ValueError, "source inputs"):
            assess(self.report, self.player, None, "normal", None)
        path = self.player / "inputs.json"
        manifest = json.loads(path.read_bytes())
        manifest["project"]["PlayerSave/SaveTiming.cs"] = "c" * 64
        path.write_text(json.dumps(manifest))
        self.reindex()
        with self.assertRaisesRegex(ValueError, "Wrong probe"):
            player_report(self.player)

    def test_archived_project_requires_dependency_lock(self):
        self.fixture()
        path = self.player / "inputs.json"
        inputs = json.loads(path.read_bytes())
        del inputs["project"]["Unity/Packages/packages-lock.json"]
        path.write_text(json.dumps(inputs))
        self.reindex()
        with self.assertRaisesRegex(ValueError, "project input fingerprints"):
            player_report(self.player)

    def test_mixed_editor_results_and_partial_markers_do_not_pass(self):
        self.fixture()
        path = self.player / "editor.xml"
        text = path.read_text()
        path.write_text(text.replace('</cases>', '<test-case name="LaunchWithReload" result="Failed"/></cases>'))
        self.reindex()
        with self.assertRaisesRegex(ValueError, "Editor launch"):
            player_report(self.player)
        path.write_text(text)
        path = self.player / "upgrade.log"
        path.write_text(path.read_text().replace("SAVE_OK upgrade", "SAVE_OK upgrade-failed"))
        self.reindex()
        with self.assertRaisesRegex(ValueError, "Missing Player"):
            player_report(self.player)

    def test_reused_player_root_and_missing_point_scale_are_rejected(self):
        self.fixture()
        path = self.player / "timing.log"
        text = path.read_text()
        for invalid, message in ((text.replace("saves/acceptance", "saves/game"), "Missing Player"),
                                 (text.replace("SAVE_SCALE ", ""), "point scale")):
            path.write_text(invalid)
            self.reindex()
            with self.assertRaisesRegex(ValueError, message):
                player_report(self.player)

    def test_release_must_not_reuse_previous_build_outputs(self):
        output = self.root / "verification"
        script = Path(__file__).resolve().with_name("verify_saves.py")
        result = subprocess.run([sys.executable, str(script), "Release", "--no-build", "--output", str(output)],
                                capture_output=True, text=True, timeout=15)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Release must rebuild", result.stderr)
        self.assertFalse(output.exists())

    def test_normal_is_scoped_to_requested_platform_and_measured_build(self):
        self.fixture()
        commit = str(uuid.uuid4())
        self.evidence("disk-full", dict(injected=False, before=commit, reopened=commit, status="InsufficientSpace",
                                        retry=str(uuid.uuid4())))
        for name in ("suspend", "terminate"):
            self.evidence(name, dict(acknowledged=commit, reopened=commit, awards=1))
        assess(self.report, self.player, ["windows-x64"], "normal", self.root)
        self.assertEqual([], self.report["unverified"])
        self.assertEqual([], self.report["failures"])
        (self.root / "windows-x64/terminate.log").write_text("changed")
        with self.assertRaises(ValueError):
            assess(self.report, self.player, ["windows-x64"], "normal", self.root)

    def test_incomplete_unknown_platform_and_strong_remain_unverified(self):
        self.fixture(allocated=False, latency=350)
        assess(self.report, self.player, ["android"], "strong", self.root)
        self.assertIn("windows-x64/allocation", self.report["unverified"])
        self.assertIn("android/power-loss", self.report["unverified"])
        self.assertIn("android/player", self.report["unverified"])
        self.assertEqual(2, len(self.report["performanceWarnings"]))
        self.assertNotIn("windows-x64/terminate", self.report["unverified"])

    def test_wrong_build_and_missing_pointer_evidence_are_rejected(self):
        self.fixture()
        self.evidence("disk-full", {}, assembly="f" * 64)
        with self.assertRaisesRegex(ValueError, "Inconsistent release build"):
            assess(self.report, self.player, ["windows-x64"], "normal", self.root)
        (self.player / "restart.log").write_text("SAVE_OK restart\nSAVE_CODEC_OK\n")
        with self.assertRaisesRegex(ValueError, "changed Player evidence"):
            player_report(self.player)
        self.reindex()
        with self.assertRaisesRegex(ValueError, "Missing Player evidence"):
            player_report(self.player)

    def test_relabelling_previous_builds_cannot_change_the_tested_revision(self):
        self.fixture()
        (self.player / "framework.txt").write_text("c" * 40)
        self.reindex()
        with self.assertRaisesRegex(ValueError, "Wrong build identity"):
            player_report(self.player)
        (self.player / "framework.txt").write_text(self.commit)
        self.player.rename(self.root / "TestResults")
        with patch("save_release.revision", return_value="c" * 40):
            with self.assertRaisesRegex(ValueError, "Framework revision"):
                player_report(self.root)

    def test_wrong_revision_and_injected_space_are_not_release_evidence(self):
        self.fixture()
        self.report["commit"] = "0" * 40
        assess(self.report, self.player, ["windows-x64"], "normal", self.root)
        self.assertIn("Windows Player tested at a different revision", self.report["unverified"])
        self.report["commit"] = self.commit
        self.evidence("disk-full", dict(status="InsufficientSpace", injected=True))
        with self.assertRaisesRegex(ValueError, "real full volume"):
            assess(self.report, self.player, ["windows-x64"], "normal", self.root)
