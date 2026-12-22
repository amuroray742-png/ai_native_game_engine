import tempfile
import unittest
from pathlib import Path

from verify_assets_metal import check_metadata, stress_report


class MetalPreflightTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.log = Path(folder.name) / "player.log"
        self.trace = ["METAL_BEGIN parallel=True rounds=1 burst=0"]
        for i, case in enumerate(("start", "load", "immediate", "cancel", "shared64", "held", "restart",
                                  "beforeSweep", "sweep")):
            delay = 1001 if case in ("immediate", "cancel", "shared64", "restart") else 0
            action = 1052 if case == "held" else 0
            row = 0 if case == "start" else 2 if case in ("beforeSweep", "sweep") else 1
            self.trace.append(f"METAL_SAMPLE {row} {case} {i * 1100} 6 {action} {delay} 0 4096 0 [16,17]")
        self.trace.append("METAL_END rounds=1 burst=0 variants=35")

    def report(self):
        self.log.write_text("\n".join(self.trace), encoding="utf-8")
        return stress_report(self.log, 1, 0)

    def test_complete_run(self):
        report = self.report()
        self.assertEqual(35, report["variants"])
        self.assertEqual(6600, report["loopMs"])
        self.assertEqual(4096, report["restarts"][0]["allocated"])

    def test_normal_soak_does_not_cap_or_force(self):
        from verify_assets_metal import stress_cases
        self.assertEqual([("normal", 1440, 0)], stress_cases(1440, 0))
        self.assertEqual([("normal", 36, 0), ("mixed", 120, 64)], stress_cases(120, 64))
        for rounds, burst in ((0, 64), (1, -1)):
            with self.assertRaises(ValueError):
                stress_cases(rounds, burst)

    def test_direct_recording_must_reach_each_player_run_intact(self):
        from verify_assets_metal import check_recording
        marker = "METAL_RECORDING variants=21"
        reports = {"normal": {"variants": 21}, "mixed": {"variants": 21}}
        check_recording(marker, reports)
        for invalid in ("", marker + "\n" + marker, "METAL_RECORDING variants=0"):
            with self.subTest(log=invalid), self.assertRaises(RuntimeError):
                check_recording(invalid, reports)
        reports["mixed"]["variants"] = 20
        with self.assertRaises(RuntimeError):
            check_recording(marker, reports)

    def test_invalid_soak_measurements(self):
        original = self.trace[7]
        for invalid in (original.replace("6600", "900"), original.replace("4096", "-1"),
                        original.replace("[16,17]", "[-1,17]")):
            self.trace[7] = invalid
            with self.subTest(row=invalid), self.assertRaises(RuntimeError):
                self.report()

    def test_zero_exit_cannot_hide_early_unload(self):
        self.trace[3] = self.trace[3].replace("1001", "8")
        with self.assertRaisesRegex(RuntimeError, "immediate"):
            self.report()

    def test_complete_warmup_cannot_hide_missing_player_variant(self):
        from verify_assets_metal import check_player_log
        self.trace.insert(0, "Initializing Metal device caps: Apple")
        for shader, stage, keywords in (("Hidden/Lit/ProbeGraph", "vertex", "<no keywords>"),
                                        ("Universal Render Pipeline/Lit", "fragment", "_CLUSTER_LIGHT_LOOP")):
            self.trace.insert(3, f"Shader {shader}, subshader 0, pass 0, stage {stage}: variant {keywords} not found.")
            with self.subTest(shader=shader), self.assertRaisesRegex(RuntimeError, "variant"):
                self.report()
            with self.subTest(stage=stage), self.assertRaisesRegex(RuntimeError, "variant"):
                check_player_log(self.log)
            del self.trace[3]

    def test_no_partial_or_duplicate_pass(self):
        for index in (0, 3, -1):
            with self.subTest(index=index):
                saved = self.trace.copy()
                del self.trace[index]
                with self.assertRaises(RuntimeError):
                    self.report()
                self.trace = saved
        self.trace.insert(3, self.trace[3])
        with self.assertRaises(RuntimeError):
            self.report()

    def test_sweep_must_release_detached_objects(self):
        self.trace[-2] = self.trace[-2].replace("0 4096", "3 4096")
        with self.assertRaisesRegex(RuntimeError, "sweep"):
            self.report()

    def test_release_cannot_include_any_acceptance_switch(self):
        check_metadata(b"AssetsDemoBootstrap", False)
        for marker in (b"-assetsStress", b"-assetsSmoke", b"ShaderProbeVerification", b"-assetsQuitPending", b"-assetsCompare", b"-variantExpect"):
            with self.subTest(marker=marker), self.assertRaises(RuntimeError):
                check_metadata(b"AssetsDemoBootstrap" + marker, False)
        with self.assertRaises(RuntimeError):
            check_metadata(b"", False)
        with self.assertRaises(RuntimeError):
            check_metadata(b"AssetsDemoBootstrap-assetsSmoke", True)

    def test_slow_load_does_not_hide_missing_retention(self):
        self.trace[3] = self.trace[3].replace("6 0 1001", "1200 0 0")
        with self.assertRaisesRegex(RuntimeError, "immediate"):
            self.report()

    def test_force_cannot_destroy_unity_object_inside_window(self):
        self.trace = [x.replace("burst=0", "burst=1") for x in self.trace]
        self.trace.insert(-3, "METAL_SAMPLE 1 force 7100 1 0 1 0 4096 0 [16]")
        self.trace.insert(-3, "METAL_SAMPLE 2 force 7200 1 0 1 0 4096 0 [16]")
        self.log.write_text("\n".join(self.trace), encoding="utf-8")
        with self.assertRaisesRegex(RuntimeError, "force"):
            stress_report(self.log, 1, 1)

    def test_mixed_requires_shader_reclamation_even_when_collection_gone(self):
        self.trace = [x.replace("burst=0", "burst=1") for x in self.trace]
        self.trace.insert(-3, "METAL_SAMPLE 1 force 7100 1 0 1 1 4096 0 [16]")
        self.trace.insert(-3, "METAL_SAMPLE 2 force 7200 1 0 1 2 4096 0 [16]")
        self.trace[-3] = self.trace[-3].replace("0 4096", "2 4096")
        def mixed(traces):
            self.log.write_text("\n".join(traces), encoding="utf-8")
            return stress_report(self.log, 1, 1)

        ok = "METAL_RECLAIM shaders=30 remaining=0"
        for extra in ([], [ok, ok], [ok.replace("remaining=0", "remaining=1")], [ok.replace("30", "0")]):
            with self.subTest(extra=extra), self.assertRaises(RuntimeError):
                mixed(self.trace[:-1] + extra + self.trace[-1:])
        result = mixed(self.trace[:-1] + [ok, self.trace[-1]])
        self.assertEqual(30, result["forcedShaders"])
        self.assertEqual(7100, result["loopMs"])

    def test_extra_error_after_expected_failure(self):
        from verify_assets_metal import check_player_log
        failure = "InvalidOperationException: Injected AssetsDemo failure at after-start"
        for extra in ("AiNative.UnityCore.Assets.AssetException: unload", "UnityEngine.Debug:LogError", failure):
            self.log.write_text("Initializing Metal device caps: Apple\n" + failure + "\n" + extra)
            with self.subTest(extra=extra), self.assertRaises(RuntimeError):
                check_player_log(self.log, "after-start")
