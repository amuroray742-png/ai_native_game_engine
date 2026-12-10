import tempfile
import unittest
from pathlib import Path

from server.verify_arena_contact import direction_errors, measure


class ContactMeasurementTests(unittest.TestCase):
    def motion(self, start_x, end_x, authority):
        frames = [{"shownTick": 0, "shownX": start_x}, {"shownTick": 1, "shownX": end_x}]
        return direction_errors(frames, dict(enumerate(authority)))

    def test_wall_check_requires_measured_idle_input_from_both_clients(self):
        with tempfile.TemporaryDirectory() as tmp:
            report = Path(tmp)
            (report / "contact-0.csv").write_text("frame,idleStickX,idleStickZ\n1,0,0\n")
            (report / "contact-1.csv").write_text("frame\n1\n")
            with self.assertRaisesRegex(ValueError, "Both clients must record"):
                measure(report, "push", 0, 0, require_idle_evidence=True)

    def test_motion_against_either_authoritative_direction(self):
        forward = self.motion(1, .998, [(1, 1), (2, 1)])
        reverse = self.motion(1, 1.002, [(2, -1), (1, -1)])
        self.assertAlmostEqual(2, forward["forwardPullbackMm"])
        self.assertAlmostEqual(2, reverse["reversePullbackMm"])

    def test_settling_toward_and_overshooting_a_stationary_ball(self):
        stationary = [(0, -.0000009), (0, -.0000008)]
        settled = self.motion(-.001, 0, stationary)
        self.assertEqual(0, settled["awayWhileStillMm"])
        self.assertEqual(1, settled["maxRestingMotionMm"])
        overshoot = self.motion(-.001, .0008, stationary)
        self.assertAlmostEqual(.8, overshoot["awayWhileStillMm"])
        self.assertAlmostEqual(1.8, overshoot["maxRestingMotionMm"])
