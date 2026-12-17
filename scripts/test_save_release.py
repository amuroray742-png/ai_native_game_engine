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

from save_release import FIXTURES, REQUIRED, assess, digest, player_report


class ReleaseTests(unittest.TestCase):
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
        (root / "editor.xml").write_text('<cases><test-case result="Passed" name="LaunchWithReload"/>'
                                         '<test-case result="Passed" name="PlayWhileLockedAndRecover"/>'
                                         '<test-case result="Passed" name="FailedOpenStillConsultsExitOwner"/>'
                                         '<test-case result="Passed" name="LaunchWithoutReload"/></cases>')
        for build in ("ordinary", "acceptance"):
            folder = root / build
            folder.mkdir()
            inventory = folder / "assemblies.txt"
            inventory.write_text("AiNative.Save.dll\n")
            identity = {"revision": self.commit, "kind": build, "target": "windows-x64", "probe": build == "acceptance",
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
        for phase, log in traces.items():
            (root / (phase + ".log")).write_text(log + "\nSAVE_CODEC_OK\nSAVE_OK " + phase)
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
