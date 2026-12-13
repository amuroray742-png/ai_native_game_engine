import tempfile
import unittest
from pathlib import Path

from server.player_baseline import player_baseline


class PlayerTests(unittest.TestCase):
    def test_counters_samples_and_missing_seat(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for seat in range(4):
                (root / f"startup-{seat}.csv").write_text("menuMs,lobbyMs,connectMs,roomMs,syncToControlMs,menuAllocatedBytes\n4,1,1,2,3,100\n")
                (root / f"bench-{seat}.csv").write_text("kind,trial,tick\n" +
                    "".join(f"jump_ms,{i},0\n" for i in range(1, 21)) + "cpu_ms,20,30\ncpu_ms,20,31\n")
                timing = root / f"timing-{seat}.csv"
                timing.write_text("frame,tick,intervalMs,cpuMs,gpuMs,managedBytes,unityBytes,collections,gcAllocBytes,gcPauseNs,worlds\n"
                                  "1,30,20,18,,100,200,1,,,2\n2,31,15,12,,90,160,2,,,1\n")
            result = player_baseline(root)[0]
            self.assertEqual(result["timeToControlMs"], 11)
            self.assertIsNone(result["gpuMs"])
            self.assertEqual(result["managedBytes"]["peak"], 100)
            self.assertEqual(result["collections"], 1)
            self.assertEqual(result["intervalMs"]["p99"], 20)
            original = timing.read_text()
            for bad in ("1,31,15,", "2,32,15,", "2,31,-1,"):
                timing.write_text(original.replace("2,31,15,", bad))
                with self.assertRaises(ValueError):
                    player_baseline(root)
            timing.write_text(original.split("2,31,15,")[0])
            with self.assertRaises(ValueError):
                player_baseline(root)
            timing.unlink()
            with self.assertRaises(FileNotFoundError):
                player_baseline(root)
