#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Examples.PhysicsPlay;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using NUnit.Framework;
using UnityEngine;
using V = System.Numerics.Vector3;
using Q = System.Numerics.Quaternion;
using Push = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class SandboxObserverPlayTests
    {
        private static ObservedBody Body(ulong id, float x)
        {
            var def = new BodyDefinition(id, ShapeKind.Box, true, new V(.5f), new V(x, 0, 0), Q.Identity);
            return new ObservedBody(def, def.Position, def.Rotation, V.Zero, V.Zero, true);
        }

        // A ball reaches box 3 at tick 6, and its motion reaches box 4 at tick 12.
        private static float Position(ulong id, double tick) =>
            (float)(id + Math.Max(0, tick - (id == 2 ? 0 : id == 3 ? 6 : 12)) / 60d);

        private static World Frame(long head, long settled, long pushed = 1)
        {
            var world = new World { TrailFirstTick = Math.Max(0, head - 28) };
            for (ulong id = 2; id <= 4; id++)
            {
                var trail = new BodyTrail { Id = id, SettledA = settled, PushedA = pushed };
                for (long tick = world.TrailFirstTick; tick <= head; tick++)
                {
                    trail.Poses.Add(Position(id, tick)); trail.Poses.Add(0); trail.Poses.Add(0);
                    trail.Poses.Add(0); trail.Poses.Add(0); trail.Poses.Add(0); trail.Poses.Add(1);
                }
                world.Trails.Add(trail);
            }
            return world;
        }

        private static Pose At(float x) => new Pose(new Vector3(x, 0, 0), Quaternion.identity);

        [TestCase(30)]
        [TestCase(60)]
        [TestCase(120)]
        public void RemoteGroupUsesOneBoundedClockAndLeavesIndependentMotionAlone(int fps)
        {
            var playback = new SandboxObserverPlayback();
            playback.Reset(0);
            var poses = new[] { At(2), At(3), At(4), At(5) };
            int[] firstMotion = { -1, -1, -1 };
            long lastHead = 0;
            for (int frame = 0; frame <= fps * 3; ++frame)
            {
                double now = (double)frame / fps;
                long head = 24 + 3 * (long)Math.Floor(now * 20 + 1e-8);
                double normalTick = 21 + now * 60;
                if (head != lastHead) { playback.Frame(Frame(head, 22), 1, head, now); }
                lastHead = head;
                playback.BeginDraw(now, normalTick, null, null);
                for (int i = 0; i < poses.Length; ++i)
                {
                    ulong id = (ulong)i + 2;
                    float ordinary = id == 5 ? 5 + (float)now * 3 : Position(id, normalTick);
                    var drawn = playback.Present(i, Body(id, ordinary), At(ordinary), poses[i], 1);
                    if (id == 5) { Assert.AreEqual(ordinary, drawn.position.x); }
                    else
                    {
                        Assert.That(drawn.position.x - poses[i].position.x, Is.InRange(-.0001f, 1.2f / fps + .0002f));
                        if (firstMotion[i] < 0 && drawn.position.x > id + .0001f) { firstMotion[i] = frame; }
                        if (frame == fps * 3) { Assert.That(drawn.position.x, Is.EqualTo(ordinary).Within(.001f)); }
                    }
                    poses[i] = drawn;
                }
            }
            Assert.Greater(firstMotion[0], 0);
            Assert.Greater(firstMotion[1], firstMotion[0]);
            Assert.Greater(firstMotion[2], firstMotion[1]);
        }

        [Test]
        public void SecondLateImpulseNearCatchUpDoesNotCompressAnotherRollbackIntoOneSnapshot()
        {
            var playback = new SandboxObserverPlayback();
            playback.Reset(0);
            Pose shown = At(2);
            for (int frame = 0; frame <= 270; frame++)
            {
                double now = frame / 60d;
                long head = 24 + frame / 3 * 3;
                bool second = head >= 123;
                float Expected(double t) => Position(2, t) + (second ? (float)Math.Max(0, t - 100) / 60 : 0);
                if (frame % 3 == 0)
                {
                    var world = Frame(head, second ? 122 : 22, second ? 101 : 1);
                    for (int i = 0; i < world.Trails[0].Poses.Count; i += 7)
                    { world.Trails[0].Poses[i] = Expected(world.TrailFirstTick + i / 7); }
                    playback.Frame(world, 1, head, now);
                }
                double normal = frame + 21;
                playback.BeginDraw(now, normal, null, null);
                Pose next = playback.Present(0, Body(2, Expected(head)), At(Expected(normal)), shown, 1);
                Assert.That(next.position.x - shown.position.x, Is.InRange(-.0001f, (second ? 2.4f : 1.2f) / 60 + .0002f));
                shown = next;
            }
        }

        [TestCase(30)]
        [TestCase(60)]
        [TestCase(120)]
        public void ConfirmedBallFollowsTheWallBounceAndRejoinsOrdinaryPlayback(int fps)
        {
            var factory = new JoltWorldFactory();
            using var server = factory.Create();
            server.Add(new BodyDefinition(1, ShapeKind.Box, false, new V(.25f, 50, 3), new V(2, 0, 0), Q.Identity, restitution: 1));
            server.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.25f), V.Zero, Q.Identity, restitution: 1));
            server.ApplyImpulse(2, new V(3, 0, 0));
            var frames = new List<IReadOnlyList<ObservedBody>> { server.GetBodies() };
            for (int tick = 1; tick <= 181; tick++)
            {
                server.Step(1f / 60);
                frames.Add(server.GetBodies());
            }

            var playback = new SandboxConfirmedPlayback();
            try
            {
                // At the first confirmed snapshot, the local ball is already 21 steps further along.
                playback.Start(new ulong[] { 2 }, 24, 0);
                long lastHead = -1;
                float previousX = frames[24][1].Position.X, peak = previousX;
                bool sawBounce = false, rejoined = false;
                for (int frame = 0; frame <= fps * 2.5; frame++)
                {
                    double now = (double)frame / fps;
                    int from = 3 * (int)Math.Floor(now * 20 + 1e-8), head = from + 3;
                    if (lastHead != head) { playback.Frame(); lastHead = head; }
                    double ordinary = now * 60;
                    playback.Sample(factory, from, frames[from], head, frames[head], ordinary, now);
                    Assert.False(playback.TryPose(0, 1, out _, out _));
                    bool active = playback.TryPose(1, 2, out var pose, out _);
                    double tick = active ? 24 + now * 48 : ordinary;
                    float expected = Mathf.Lerp(frames[(int)tick][1].Position.X, frames[(int)tick + 1][1].Position.X, (float)(tick % 1));
                    if (active)
                    {
                        Assert.That(pose.position.x, Is.EqualTo(expected).Within(.025f));
                        peak = Mathf.Max(peak, pose.position.x);
                        sawBounce |= pose.position.x < peak - .1f;
                    }
                    else { rejoined = true; }
                    float x = active ? pose.position.x : expected;
                    Assert.That(Mathf.Abs(x - previousX), Is.LessThan(3.1f / fps + .003f));
                    previousX = x;
                }
                Assert.True(sawBounce, "The ball must reverse at the wall during the handoff.");
                Assert.True(rejoined, "The temporary display clock must return control to ordinary interpolation.");
            }
            finally { playback.Reset(); }
        }

        [Test]
        public void ConfirmingADistantBoxKeepsTheFirstBallsPlaybackTime()
        {
            var factory = new JoltWorldFactory();
            using var server = factory.Create();
            server.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.25f), V.Zero, Q.Identity));
            server.Add(new BodyDefinition(3, ShapeKind.Box, true, new V(.25f), new V(0, 0, 6), Q.Identity));
            server.ApplyImpulse(2, V.UnitX);
            var playback = new SandboxConfirmedPlayback();
            try
            {
                var start = server.GetBodies();
                playback.Start(new ulong[] { 2 }, 21, 0);
                playback.Sample(factory, 0, start, 0, start, 0, 0);
                Assert.True(playback.TryPose(0, 2, out var initial, out _));
                Assert.False(playback.TryPose(1, 3, out _, out _));
                for (int step = 0; step < 12; step++) { server.Step(1f / 60); }
                server.ApplyImpulse(3, V.UnitZ);
                var next = server.GetBodies();
                playback.Frame();
                playback.Start(new ulong[] { 3 }, 33, .2);
                playback.Sample(factory, 0, start, 12, next, 12, .2);
                Assert.True(playback.TryPose(0, 2, out var ball, out var ballLead));
                Assert.True(playback.TryPose(1, 3, out var box, out var boxLead));
                Assert.That(ball.position.x - initial.position.x, Is.InRange(.14f, .17f));
                Assert.That(box.position.z - 6, Is.InRange(.32f, .36f));
                Assert.Less(ballLead, boxLead);
            }
            finally { playback.Reset(); }
        }

        [Test]
        public void PushingTheSameRollingBallAgainDoesNotPullItBackToTheOlderSnapshot()
        {
            var factory = new JoltWorldFactory();
            using var server = factory.Create();
            server.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.25f), V.Zero, Q.Identity));
            server.ApplyImpulse(2, V.UnitX);
            var start = server.GetBodies();
            var confirmed = new SandboxConfirmedPlayback();
            var playback = new SandboxObserverPlayback();
            try
            {
                confirmed.Start(new ulong[] { 2 }, 21, 0);
                confirmed.Sample(factory, 0, start, 0, start, 0, 0);
                Assert.True(confirmed.TryPose(0, 2, out var shown, out _));
                playback.BeginDraw(0, 0, null, null, confirmed);
                shown = playback.Present(0, start[0], At(0), shown, 1);
                using var local = new SandboxPredictedBodies(factory, start);
                local.Push(new Command { Target = 2, Action = Push.PushX });
                for (int frame = 1; frame <= 21; frame++)
                {
                    local.Step();
                    playback.BeginDraw(frame / 60d, frame, local.World.GetBodies(), local, confirmed);
                    var next = playback.Present(0, start[0], At(0), shown, 1);
                    Assert.Greater(next.position.x, shown.position.x);
                    shown = next;
                }
            }
            finally { confirmed.Reset(); }
        }

        [Test]
        public void OwnersSeeTheirOwnPredictionAndCanTakeOverARemoteBallWithoutJumping()
        {
            var playback = new SandboxObserverPlayback();
            playback.Reset(0);
            var world = Frame(24, 22);
            var ordinary = At(Position(2, 21));
            var authority = Body(2, Position(2, 24));
            playback.Frame(world, 0, 24, 0);
            playback.BeginDraw(0, 21, null, null);
            Assert.AreEqual(ordinary, playback.Present(0, authority, ordinary, At(2), 1));

            playback.Reset(0);
            playback.Frame(world, 1, 24, 0);
            playback.BeginDraw(0, 21, null, null);
            var start = playback.Present(0, authority, ordinary, At(2), 1);
            using var local = new SandboxPredictedBodies(new JoltWorldFactory(), new[] { authority });
            local.Push(new Command { Target = 2, Action = Push.PushX });
            local.Step();
            playback.BeginDraw(.016, 22, local.World.GetBodies(), local);
            var pushed = playback.Present(0, authority, ordinary, start, 1);
            Assert.That(pushed.position.x - start.position.x, Is.InRange(.001f, .03f));
            playback.BeginDraw(.032, 23, null, null);
            var confirmed = playback.Present(0, authority, ordinary, pushed, 1);
            Assert.That(confirmed.position.x, Is.EqualTo(pushed.position.x).Within(.001f));
        }
    }
}
