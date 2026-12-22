import unittest
from pathlib import Path
import tempfile

from verify_unity_assets import check_native_leaks, is_expected_injection


class CompilerLogTests(unittest.TestCase):
    def test_zero_exit_does_not_hide_shader_compiler_disconnect(self):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "configure.log"
            log.write_text("Shader compiler: Compile Hidden/ProbeVolume/VoxelizeScene - VoxelizeMesh, "
                           "Vertex Program: Internal error communicating with the shader compiler process.\n"
                           "Exiting batchmode successfully now!\n")
            with self.assertRaisesRegex(RuntimeError, "VoxelizeMesh"):
                check_native_leaks(log)


class InjectedFailureTests(unittest.TestCase):
    def test_inner_injection_does_not_mask_cleanup_failure(self):
        injected = "System.InvalidOperationException: Injected AssetsDemo failure at after-start"
        for outer in ("System.AggregateException: Close failed",
                      "System.InvalidOperationException: Resources remain after shutdown."):
            with self.subTest(outer=outer):
                result = {"success": False, "message": outer + " ---> " + injected}
                self.assertFalse(is_expected_injection(result, "after-start"))
