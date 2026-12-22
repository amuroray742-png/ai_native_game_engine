using System;
using AiNative.Core;
using AiNative.Hosting;
using Xunit;

namespace AiNative.Tests
{
    public sealed class PresentationTests
    {
        [Fact]
        public void HandoffPausesWithNetworkAndMergesWithoutReversing()
        {
            var handoff = new PlaybackHandoff(100, 108, .5);
            double last = handoff.Sample(100);
            Assert.Equal(108d, last);
            for (int i = 1; i <= 48; i++)
            {
                double network = 100 + .5 * i;
                double next = handoff.Sample(network);
                Assert.InRange(next - last, .25, .5);
                Assert.Equal(next, handoff.Sample(network));
                last = next;
            }
            Assert.Equal(124d, last);
            Assert.Equal(140d, handoff.Sample(140));
            Assert.Equal(101d, new PlaybackHandoff(100, 99, .5).Sample(101));
            Assert.Throws<ArgumentOutOfRangeException>(() => new PlaybackHandoff(1, 2, 1));
        }

        private sealed class TestWorld : IDisposable
        {
            public int Total;
            public void Dispose() { }
        }

        [Fact]
        public void BudgetSharesAllAdvancesAndCountsOnlyExecutedPhysicsAcrossRebases()
        {
            long frame = 0;
            using var prediction = new RealtimePrediction<TestWorld, int>((_, _) => { }, _ => { }, 20, true, 2, () => frame);
            prediction.Correct(10, 0, () => new TestWorld(), null, true);
            prediction.AdvanceTo(11);
            prediction.AdvanceTo(18);
            Assert.Equal(12, prediction.Tick);
            Assert.Equal(2, prediction.FrameForwardSteps);
            prediction.Correct(11, 0, () => new TestWorld(), null, true);
            prediction.AdvanceTo(18);
            Assert.Null(prediction.World);
            frame++;
            Assert.Equal(0, prediction.FrameForwardSteps);
            prediction.AdvanceTo(18);
            Assert.Equal(13, prediction.Tick);
            Assert.Equal(1, prediction.FrameForwardSteps);
            Assert.Equal(1, prediction.FrameReplaySteps);
            Assert.Equal(1, prediction.ReplaySteps);
            Assert.Equal(3, prediction.ForwardSteps);
            prediction.SetEnabled(false);
            prediction.AdvanceTo(18);
            Assert.Equal(3, prediction.ForwardSteps);
            Assert.Equal(13, prediction.FurthestSimulatedTick);
            prediction.Reset();
            Assert.Equal(0, prediction.ReplaySteps);
            Assert.Equal(0, prediction.ForwardSteps);
            prediction.SetEnabled(true);
            prediction.Correct(0, 0, () => new TestWorld(), null, true);
            prediction.AdvanceTo(5);
            Assert.Equal(0, prediction.Tick);
            frame++;
            prediction.AdvanceTo(5);
            Assert.Equal(2, prediction.Tick);
        }

        [Fact]
        public void FrameSentBeforeALateInputIsRewoundKeepsThePredictedInput()
        {
            using var prediction = new RealtimePrediction<TestWorld, int>((w, v) => w.Total += v, _ => { }, 10, true);
            prediction.Correct(0, 0, () => new TestWorld(), null, true);
            prediction.Predict(1, 5, 3);
            prediction.AdvanceTo(8);
            Assert.False(prediction.HoldUnrevisedFrame(2, 1)); // 目标步还没到，该帧可以正常校正。
            Assert.True(prediction.HoldUnrevisedFrame(3, 1));
            prediction.AdvanceTo(9);
            Assert.Equal(5, prediction.World!.Total);
            Assert.Equal(0, prediction.ReplaySteps);

            // 同一画面内先校正、再收到未修订的帧时，世界尚未重建，这笔输入仍要保留。
            prediction.Correct(2, 0, () => new TestWorld(), null, true);
            Assert.Null(prediction.World);
            Assert.True(prediction.HoldUnrevisedFrame(3, 1));
            prediction.AdvanceTo(9);
            Assert.Equal(5, prediction.World!.Total);

            prediction.SetEnabled(false);
            Assert.False(prediction.HoldUnrevisedFrame(3, 1));
            prediction.SetEnabled(true);
            prediction.Confirm(1, false, null);
            Assert.False(prediction.HoldUnrevisedFrame(6, 1));
            prediction.AdvanceTo(9);
            Assert.Equal(0, prediction.World!.Total);
        }

        [Fact]
        public void UnrevisedFramesAreHeldForAtMostOneLeadWindow()
        {
            using var prediction = new RealtimePrediction<TestWorld, int>((w, v) => w.Total += v, _ => { }, 10, true);
            prediction.Correct(0, 0, () => new TestWorld(), null, true);
            prediction.Predict(1, 5, 3);
            prediction.AdvanceTo(8);
            Assert.True(prediction.HoldUnrevisedFrame(10, 1));
            prediction.AdvanceTo(20);
            Assert.Equal(20, prediction.Tick);
            Assert.False(prediction.HoldUnrevisedFrame(11, 1));
            prediction.Correct(11, 0, () => new TestWorld(), null, true);
            Assert.False(prediction.HoldUnrevisedFrame(12, 1)); // 越过的输入不会再执行，也不再等待。
            prediction.AdvanceTo(20);
            Assert.Equal(0, prediction.World!.Total);
        }

        [Fact]
        public void CappedImmediateInputsKeepTheirOrderAndResumeDeferredRebuilds()
        {
            long frame = 0;
            using var prediction = new RealtimePrediction<TestWorld, int>((w, v) => w.Total = 10 * w.Total + v,
                _ => { }, 20, false, 1, () => frame);
            prediction.Correct(0, 0, () => new TestWorld());
            for (int sequence = 1; sequence <= 3; sequence++)
            { prediction.Predict(sequence, sequence); }
            Assert.Equal(1, prediction.World!.Total);
            frame++;
            prediction.AdvanceTo(0);
            Assert.Equal(12, prediction.World!.Total);
            frame++;
            prediction.AdvanceTo(0);
            Assert.Equal(123, prediction.World!.Total);
            prediction.Confirm(2, false, null);
            Assert.Null(prediction.World);
            for (int i = 0; i < 3; i++)
            { frame++; prediction.AdvanceTo(0); }
            Assert.Equal(13, prediction.World!.Total);
            Assert.Equal(3, prediction.ReplaySteps);
        }

        [Fact]
        public void NetworkPlaybackSamplesSparseAndRevisedSnapshotsWithoutMovingTheClock()
        {
            var playback = new SnapshotPlayback<string>(60, historySteps: 6);
            Assert.False(playback.TrySample(0, out _));
            playback.Observe(100, "first", 1);
            playback.Observe(103, "old", 1.05);
            playback.Observe(103, "revised", 1.06);
            playback.Observe(101, "stale", 1.07);
            Assert.True(playback.TrySample(101.5, out var sample));
            Assert.Equal(("first", "revised", .5), (sample.From, sample.To, sample.Fraction));
            Assert.Equal(100, playback.Tick);
            Assert.True(playback.TrySample(103, out var exact));
            Assert.Equal(("revised", "revised", 0d), (exact.From, exact.To, exact.Fraction));
            playback.Observe(110, "third", 1.2);
            Assert.False(playback.TrySample(100, out _));
            Assert.True(playback.TrySample(104, out var retained));
            Assert.Equal(("revised", "third"), (retained.From, retained.To));
            Assert.False(playback.TrySample(111, out _));
            playback.Reset();
            Assert.False(playback.TrySample(103, out _));
            playback.Observe(4, "new match", 2);
            Assert.Equal(4, playback.Tick);
        }

        [Fact]
        public void NetworkPlaybackSlewsWhenDelayChangesAndWaitsAtTheNewestSnapshot()
        {
            var playback = new SnapshotPlayback<int>(60, historySteps: 60);
            playback.Observe(100, 100, 1);
            playback.Observe(112, 112, 1.2);
            playback.Advance(1.2, .1);
            Assert.Equal(106, playback.Tick, 7);
            playback.Advance(1.2 + 1d / 60, .3);
            Assert.Equal(106.9, playback.Tick, 7);
            playback.Advance(1.2 + 2d / 60, 0);
            Assert.Equal(108, playback.Tick, 7);
            playback.Advance(4, 0);
            Assert.Equal(112, playback.Tick);
            playback.Observe(115, 115, 4.05);
            playback.Advance(4.05, .3);
            Assert.InRange(playback.Tick, 112, 115);
        }

        [Fact]
        public void SnapshotClockUsesWholeStepsAndBoundsPredictionFromEachSnapshot()
        {
            var clock = new SnapshotClock(100, 8, 60);
            Assert.Equal(100, clock.EstimateTick(7.9, 24));
            Assert.Equal(7.5, clock.ElapsedSteps(8.125));
            Assert.Equal(107, clock.EstimateTick(8.125, 24));
            Assert.Equal(124, clock.EstimateTick(10, 24));
            var next = new SnapshotClock(110, 10, 30);
            Assert.Equal(113, next.EstimateTick(10.125, 24));
            Assert.Equal(long.MaxValue, new SnapshotClock(long.MaxValue - 1, 0, 60).EstimateTick(1, 24));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SequentialPlayback_PreservesHistoricalStatesAndDoesNotAdvanceLogic(bool immediate)
        {
            using var game = CoreTests.Create();
            var queue = new SequentialPresentationQueue<string[]>(game.Capture());
            for (int index = 0; index < 3; index++)
            {
                game.Submit(index.ToString());
                queue.Enqueue(game.Advance());
                if (immediate)
                {
                    TickResult<string[]> frame = queue.BeginNext()!;
                    Assert.Equal(index + 1, frame.Observation.State.Length);
                    Assert.True(queue.Complete(frame));
                }
            }
            if (!immediate)
            {
                for (int index = 0; index < 3; index++)
                {
                    TickResult<string[]> frame = queue.BeginNext()!;
                    Assert.Equal(index + 1, frame.Observation.State.Length);
                    Assert.Throws<InvalidOperationException>(() => queue.BeginNext());
                    Assert.True(queue.Complete(frame));
                    Assert.False(queue.Complete(frame));
                }
            }
            Assert.True(queue.IsSettledAt(game.Capture()));
            Assert.Equal(3, game.Tick);
            game.Submit("pending");
            Assert.False(queue.IsSettledAt(game.Capture()));
        }

        [Fact]
        public void Reset_InvalidatesOldAnimationBeforeItWritesAndRejectsForeignFrames()
        {
            using var old = CoreTests.Create();
            using var fresh = CoreTests.Create();
            var queue = new SequentialPresentationQueue<string[]>(old.Capture());
            old.Submit("old");
            TickResult<string[]> frame = old.Advance();
            queue.Enqueue(frame);
            TickResult<string[]> active = queue.BeginNext()!;
            queue.Reset(fresh.Capture());
            bool wrote = false;
            if (queue.IsActive(active))
            {
                wrote = true;
                queue.Complete(active);
            }
            Assert.False(wrote);
            Assert.False(queue.Complete(active));
            Assert.Throws<InvalidOperationException>(() => queue.Enqueue(frame));
            TickResult<string[]> first = fresh.Advance(), second = fresh.Advance();
            Assert.Throws<InvalidOperationException>(() => queue.Enqueue(second));
            queue.Enqueue(first);
            Assert.Throws<InvalidOperationException>(() => queue.Enqueue(first));
        }

        [Fact]
        public void RealtimeBuffer_KeepsTwoFramesWithoutDroppingEventsOrRejectedInputs()
        {
            using var game = CoreTests.Create();
            var buffer = new RealtimePresentationBuffer<string[]>(game.Capture());
            for (int index = 0; index < 10; index++)
            {
                game.Submit(index == 5 ? "reject" : "event");
                buffer.Push(game.Advance());
            }
            Assert.Equal(9, buffer.Previous.Tick);
            Assert.Equal(10, buffer.Current.Tick);
            Assert.Equal(10, buffer.PendingEventBatches);
            Assert.False(buffer.IsAt(game.Capture()));
            for (int index = 0; index < 10; index++)
            {
                PresentationEvents batch = buffer.TakeEvents()!;
                Assert.Equal(index + 1, batch.Tick);
                Assert.True(buffer.IsActive(batch));
                Assert.Equal(index != 5, Assert.Single(batch.Inputs).Result.Succeeded);
                Assert.Equal(index == 5 ? 0 : 1, batch.Events.Count);
            }
            Assert.Null(buffer.TakeEvents());
            Assert.True(buffer.IsAt(game.Capture()));
            game.Submit("new");
            buffer.Push(game.Advance());
            PresentationEvents old = buffer.TakeEvents()!;
            buffer.Reset(game.Capture());
            Assert.False(buffer.IsActive(old));
        }
    }
}
