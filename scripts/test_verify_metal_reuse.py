import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from verify_metal_reuse import check_samples, check_clocks, compare, digest


class ReuseTests(unittest.TestCase):
    def setUp(self):
        self.trace = [
            "METAL_BEGIN parallel=True rounds=2 burst=0",
            "REUSE_BEGIN held 6000.3.23f1",
            "REUSE_STEP 1 0 30 1 35 100",
            "REUSE_STEP 2 1200 2210 1 35 105",
            "REUSE_CLOSED 2220 0 30",
            "REUSE_IDLE 62240 0 30",
            "REUSE_SWEPT 62290 0 30",
            "REUSE_END held 2",
        ]

    def check(self, mode="held"):
        return check_samples("\n".join(self.trace), mode, 2, 35)

    def test_identity_and_load_count(self):
        self.assertEqual(2210, self.check()["elapsedMs"])
        with self.assertRaises(RuntimeError):
            self.check("reload")
        for bad in ("REUSE_STEP 1 1200 2210 1 35 105", "REUSE_STEP 2 1200 2210 0 35 105",
                    "REUSE_STEP 2 1200 2210 1 34 105", "REUSE_STEP 2 1200 1250 1 35 105"):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError):
                self.trace[3] = bad
                self.check()

    def test_missing_early_or_failed_cleanup(self):
        for bad in ("", "REUSE_IDLE 3200 0 30", "REUSE_IDLE 62240 1 30", "REUSE_IDLE 62240 0 31"):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError):
                self.trace[5] = bad
                self.check()

    def test_no_silent_fallback_to_old_player(self):
        self.trace = ["METAL_BEGIN parallel=True rounds=2 burst=0", "METAL_END rounds=2 burst=0 variants=35"]
        with self.assertRaises(RuntimeError):
            self.check()

    def test_worker_pools_require_complete_trace_and_only_count_unique_pool_only_addresses(self):
        from verify_metal_reuse import worker_pools
        text = """Total entries in autoreleasepools: 5
Thread 0  Thread_123: Main
  ** 0: <NSMutableArray 0x111> [64]
Thread 3  Thread_372: Job.Worker 1
  ** 0: <NSMutableArray 0x222> [64]
  ** 1: <NSMutableArray 0x222> [64]
     2: <NSMutableArray 0x333> [64]
  ** 3: <NSTaggedPointerStringCStringContainer 0x444> [48]
Number of autoreleases coalesced into previous entries: 0"""
        self.assertEqual({"NSMutableArray": 1, "NSTaggedPointerStringCStringContainer": 1}, worker_pools(text))
        missing = text.replace("  ** 3: <NSTaggedPointerStringCStringContainer 0x444> [48]", "")
        for partial in ("", missing, text.split("Number of")[0], text.replace("Job.Worker", "Other")):
            with self.assertRaises(RuntimeError):
                worker_pools(partial)

    @patch("verify_metal_reuse.sys.platform", "darwin")
    @patch("verify_metal_reuse.check_metadata")
    def test_replaced_player_cannot_publish_comparison(self, _metadata):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            version = "6000.3.23f1"
            bundle = root / "test.bundle"
            bundle.write_bytes(b"original")
            manifest = dict(Platform="StandaloneOSX", UnityVersion=version,
                            Bundles=[dict(Name=bundle.name, Sha256=digest(bundle))])
            (root / "catalog.json").write_text(json.dumps(manifest))
            for name in ("MacOS/AssetsDemo", "Frameworks/GameAssembly.dylib", "Frameworks/UnityPlayer.dylib",
                         "Resources/Data/il2cpp_data/Metadata/global-metadata.dat"):
                path = root / "Contents" / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"original")

            def replace_binary(output, executable, content, mode, *args):
                if mode == "held":
                    executable.write_bytes(b"replacement")
                return dict(unity=version)

            with patch("verify_metal_reuse.observe", replace_binary), self.assertRaisesRegex(RuntimeError, "Player"):
                compare(root / "out", root, root, 35, 2)
            self.assertFalse((root / "out/summary.json").exists())
            bundle.write_bytes(b"replacement")
            with self.assertRaisesRegex(RuntimeError, "Bundle"):
                compare(root / "bad-bundle", root, root, 35, 2)

    def test_duplicate_rows_or_wrong_marker_cannot_claim_completion(self):
        for row in (self.trace[2], "REUSE_END reload 2", "REUSE_END held 3"):
            with self.assertRaises(RuntimeError):
                check_samples("\n".join([*self.trace[:-1], row]), "held", 2, 35)

    def test_sleep_or_unobserved_time_rejected(self):
        self.assertAlmostEqual(0, check_clocks([(0, 0), (2, 2), (4, 4)]))
        for bad in ([(0, 0), (1, 6)], [(0, 0), (40, 40)], [(0, 0)], [(0, 0), (1, 1), (0, 2)]):
            with self.assertRaises(RuntimeError):
                check_clocks(bad)

    def test_soak_needs_two_hours_of_observed_uptime(self):
        trace = [(i, i + 20) for i in range(0, 7201, 10)]
        self.assertEqual(0, check_clocks(trace, two_hours=True))
        with self.assertRaises(RuntimeError):
            check_clocks(trace[:-1], two_hours=True)
