using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using Xunit;

namespace AiNative.Tests
{
    public sealed class ArenaSimulationTests
    {
        private static readonly JoltWorldFactory Factory = new JoltWorldFactory();

        [Fact]
        public void FourSeatsControlTheirOwnBallsAndReleasePreservesInertia()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 3, 2, 0, 1 }, 7, new ArenaRules());
            Assert.Equal(new[] { 0, 1, 2, 3 }, match.Players.Select(p => p.Seat));
            Assert.All(match.Players, p => Assert.Equal(5, p.Lives));
            Assert.Equal(4, match.Players.Select(p => p.BodyId).Distinct().Count());
            Assert.Equal(new Vector3(0, 0, .2f), ArenaRules.StickImpulse(0, 100));
            Assert.Equal(.2f, ArenaRules.StickImpulse(60, 80).Length(), 5);
            Assert.Throws<ArgumentOutOfRangeException>(() => match.SetStick(2, 100, 100));

            var starts = match.Players.Select(p => Ball(match, p.Seat).Position).ToArray();
            for (int step = 0; step < 15; step++)
            { match.Step(); }
            match.SetStick(2, 100, 0);
            for (int step = 0; step < 20; step++)
            { match.Step(); }
            var pressed = Ball(match, 2);
            match.SetStick(2, 0, 0);
            match.Step();
            var released = Ball(match, 2);
            Assert.True(released.Position.X > pressed.Position.X && pressed.Position.X > starts[2].X);
            Assert.True(released.Velocity.X <= pressed.Velocity.X + .001f);
            foreach (int seat in new[] { 0, 1, 3 })
            { Assert.Equal(starts[seat].X, Ball(match, seat).Position.X, 3); }
        }

        [Fact]
        public void RollingIntoRealOpeningCostsOneLifeAndRestoresOrEliminatesTheBall()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 0, 1 }, 18, new ArenaRules(neutralLimit: 0));
            var spawn = Ball(match, 0).Position;
            match.SetStick(0, 0, 22);
            int falls = 0;
            for (int i = 0; i < 1500 && !match.OutcomeTick.HasValue; i++)
            {
                var previous = match.Players[0];
                var before = Ball(match, 0);
                match.Step();
                var current = match.Players[0];
                if (previous.Lives == current.Lives)
                { continue; }
                falls++;
                Assert.Equal(previous.Lives - 1, current.Lives);
                Assert.InRange(before.Position.Y, -1, 0);
                Assert.InRange(before.Position.X, -8, -4);
                Assert.InRange(before.Position.Z, 4, 8);
                Assert.DoesNotContain(match.Bodies, b => b.Id == previous.BodyId);
                if (current.Lives > 0)
                {
                    var respawn = Ball(match, 0);
                    Assert.Equal(spawn, respawn.Position);
                    Assert.Equal(Vector3.Zero, respawn.Velocity);
                    using var restored = ArenaSimulation.Restore(Factory, match.Capture());
                    using var second = ArenaSimulation.Restore(Factory, restored.Capture());
                    Assert.Equal(respawn.Position, Ball(second, 0).Position);
                    restored.Step();
                    second.Step();
                    Assert.Equal(Ball(restored, 0).Position, Ball(second, 0).Position);
                }
            }
            Assert.Equal(5, falls);
            Assert.Equal(0UL, match.Players[0].BodyId);
            Assert.Equal(1, match.WinnerSeat);
            long? decided = match.OutcomeTick;
            match.Step();
            Assert.Equal(decided, match.OutcomeTick);
        }

        [Fact]
        public void LastFallAndForfeitDrawOnlyWhenTheyReallyOccurOnTheSameTick()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 0, 1 }, 18, new ArenaRules(neutralLimit: 0));
            match.SetStick(0, 0, 22);
            using var reference = ArenaSimulation.Restore(Factory, match.Capture());
            while (reference.Tick < 1500 && !reference.OutcomeTick.HasValue)
            { reference.Step(); }
            Assert.NotNull(reference.OutcomeTick);
            long lastFall = reference.Tick;
            for (int i = 0; i < lastFall - 1; i++)
            {
                match.Step();
                Assert.DoesNotContain(match.Bodies, body => body.Dynamic && body.Position.Y <= -1);
            }
            Assert.Equal(1, match.Players[0].Lives);
            using var together = ArenaSimulation.Restore(Factory, match.Capture());
            together.Forfeit(1);
            together.Step();
            Assert.Equal(lastFall, together.OutcomeTick);
            Assert.Equal(-1, together.WinnerSeat);

            match.Step();
            Assert.Equal(lastFall, match.OutcomeTick);
            Assert.Equal(1, match.WinnerSeat);
            match.Forfeit(1);
            match.Step();
            Assert.Equal(1, match.WinnerSeat);
            using var frozen = ArenaSimulation.Restore(Factory, match.Capture());
            Assert.Equal(1, frozen.WinnerSeat);
            Assert.Single(frozen.Bodies, body => body.Dynamic);
        }

        [Fact]
        public void TwoLastBallsFallingTogetherLoseTheirFifthLifeInTheSameStep()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 0, 1 }, 18, new ArenaRules(neutralLimit: 0));
            match.SetStick(0, 0, 22);
            match.SetStick(1, 0, 22);
            for (int i = 0; i < 1500 && !match.OutcomeTick.HasValue; i++)
            { match.Step(); }
            Assert.NotNull(match.OutcomeTick);
            Assert.Equal(-1, match.WinnerSeat);
            Assert.All(match.Players, p => Assert.Equal(0, p.Lives));
        }

        [Fact]
        public void FourPlayerBallsDoNotUseAnyOfTheSixtyNeutralSlots()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 0, 1, 2, 3 }, 5, new ArenaRules(dropIntervalSteps: 1));
            int previous = 0;
            for (int i = 0; i < 30; i++)
            {
                match.Step();
                int count = NeutralBodies(match).Count();
                Assert.InRange(count, previous, Math.Min(60, previous + 12));
                previous = count;
            }
            Assert.Equal(60, previous);
            Assert.Equal(64, match.Bodies.Count(b => b.Dynamic));
        }

        [Fact]
        public void SimultaneousLastEliminationsDrawAndPendingForfeitsSurviveRestore()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 1, 3 }, 5, new ArenaRules());
            match.Forfeit(1);
            match.Forfeit(3);
            using var restored = ArenaSimulation.Restore(Factory, match.Capture());
            restored.Step();
            Assert.Equal(1L, restored.OutcomeTick);
            Assert.Equal(-1, restored.WinnerSeat);
            Assert.All(restored.Players, p => Assert.Equal(0, p.Lives));
            Assert.DoesNotContain(restored.Bodies, body => body.Dynamic);
        }

        [Fact]
        public void DropsUseAvailableSlotsAndDestroyedNeutralsFreeCapacityForTheNextBatch()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 0, 1, 2, 3 }, 11,
                new ArenaRules(dropIntervalSteps: 15, maxDropBatch: 12, neutralLimit: 8));
            int biggest = 0;
            bool hitLimit = false, removed = false, refilled = false;
            var previous = new HashSet<ulong>();
            for (int i = 0; i < 900; i++)
            {
                var before = match.Bodies;
                match.Step();
                var ids = NeutralBodies(match).Select(b => b.Id).ToHashSet();
                int spawned = ids.Except(previous).Count();
                foreach (ulong fallen in previous.Except(ids))
                {
                    Assert.InRange(before.Single(b => b.Id == fallen).Position.Y, -1, 0);
                    removed = true;
                }
                Assert.InRange(ids.Count, 0, 8);
                if (match.Tick % 15 != 0)
                { Assert.Equal(0, spawned); }
                else if (spawned > 0 && removed && hitLimit)
                { refilled = true; }
                biggest = Math.Max(biggest, spawned);
                hitLimit |= ids.Count == 8;
                previous = ids;
            }
            Assert.True(biggest > 1 && hitLimit && removed && refilled);
        }

        [Fact]
        public void DefaultBatchStartsAtFiveSecondsAndRestoredWorldRepeatsRandomDropsAndCollisions()
        {
            using var match = ArenaSimulation.Create(Factory, new[] { 1, 3 }, 145, new ArenaRules());
            for (int i = 0; i < 299; i++)
            { match.Step(); }
            Assert.Empty(NeutralBodies(match));
            using var replay = ArenaSimulation.Restore(Factory, match.Capture());
            for (int i = 0; i <= 315; i++)
            {
                if (i == 10)
                { match.SetStick(3, 20, -40); replay.SetStick(3, 20, -40); }
                if (i == 42)
                { match.SetStick(3, 0, 0); replay.SetStick(3, 0, 0); }
                match.Step();
                replay.Step();
                if (i == 0)
                {
                    Assert.InRange(NeutralBodies(match).Count(), 1, 12);
                    using var dropped = ArenaSimulation.Restore(Factory, match.Capture());
                    using var repeated = ArenaSimulation.Restore(Factory, dropped.Capture());
                    Assert.Equal(match.Bodies.Select(b => b.Position), repeated.Bodies.Select(b => b.Position));
                    dropped.Step();
                    repeated.Step();
                    Assert.Equal(dropped.Bodies.Select(b => (b.Id, b.Position, b.Velocity)),
                        repeated.Bodies.Select(b => (b.Id, b.Position, b.Velocity)));
                }
                Assert.Equal(match.Players, replay.Players);
                Assert.Equal(match.Bodies.Select(b => (b.Id, b.Shape, b.Position, b.Rotation, b.Velocity)),
                    replay.Bodies.Select(b => (b.Id, b.Shape, b.Position, b.Rotation, b.Velocity)));
            }
        }

        private static ObservedBody Ball(ArenaSimulation match, int seat) =>
            match.Bodies.Single(b => b.Id == match.Players.Single(p => p.Seat == seat).BodyId);

        private static IEnumerable<ObservedBody> NeutralBodies(ArenaSimulation match)
        {
            var owners = match.Players.Select(p => p.BodyId).ToHashSet();
            return match.Bodies.Where(b => b.Dynamic && !owners.Contains(b.Id));
        }
    }
}
