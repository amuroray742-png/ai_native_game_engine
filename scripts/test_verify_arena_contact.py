import tempfile
import unittest
from pathlib import Path

from server.verify_arena_contact import direction_errors, entry_displacement_error, measure
from server.verify_arena_contact_timing import encounter


class ContactMeasurementTests(unittest.TestCase):
    def test_moving_prediction_entry_only_counts_extra_displacement(self):
        authority = {10: (1., 2.), 13: (1.1, 2.)}
        previous = dict(shownTick=10.5, shownX=3.)
        for x, error_mm in [(3., 0), (3.05, 0), (3.06, 10), (2.95, 100)]:
            with self.subTest(x=x):
                self.assertAlmostEqual(error_mm, entry_displacement_error(
                    previous, dict(shownTick=12., shownX=x), [10, 13], authority))

    def test_compare_surface_contact_on_render_frames_including_missing_visual_hit(self):
        def row(frame, gap, physical):
            return dict(frame=frame, time=frame/60, shownGapM=gap, physical=physical, predTick=frame, predGapM=-.01,
                        shownTick=frame, netTick=frame-2, authAX=0, authBX=1)
        samples = [row(20, .1, False), row(21, .03, True), row(22, -.02, False)]
        result = encounter(samples)
        self.assertEqual(1, result["visualMinusPhysicsFrames"])
        self.assertAlmostEqual(3, result["maxGapDuringPhysicsCm"])
        self.assertAlmostEqual(2, result["maxVisualOverlapCm"])
        self.assertIsNone(encounter(samples[:2])["visualMinusPhysicsFrames"])
        samples[0]["shownGapM"] = -.01
        self.assertEqual(-1, encounter(samples)["visualMinusPhysicsFrames"])

    def test_visual_onset_of_second_collision_does_not_fill_missing_first(self):
        rows = [dict(frame=i, time=i/60, physical=i in (0, 5), shownGapM=.002 if i < 5 else -.003,
                     predGapM=.10 if 1 <= i <= 4 else .002, shownTick=i, predTick=i, netTick=i,
                     authAX=0, authBX=1) for i in range(6)]
        self.assertIsNone(encounter(rows)["visualMinusPhysicsFrames"])
        self.assertEqual(0, encounter(rows)["withinOneCmMinusPhysicsFrames"])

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
