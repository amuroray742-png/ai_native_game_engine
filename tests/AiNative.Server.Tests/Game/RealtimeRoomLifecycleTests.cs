using System;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Game;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class RealtimeRoomLifecycleTests
{
    private readonly GridRoomFixture _fixture = new();
    private readonly Clock _clock = new();
    private readonly DeferredGame _game = new();
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownSettlesOutstandingInputBeforeDisposing(bool failStep)
    {
        _game.FailStep = failStep;
        await using var room = CreateRoom();
        await _fixture.Start(room);
        var pending = room.SubmitAsync(Request());
        await room.SnapshotAsync(_fixture.A.PlayerId);
        Assert.False(pending.IsCompleted);
        if (failStep)
        {
            _clock.Milliseconds += 100;
            var failure = await Assert.ThrowsAsync<RoomAdmissionException>(() => room.CheckTimeoutsAsync());
            Assert.Equal("OutcomeUnknown", failure.Code);
        }
        else
        {
            await room.StopAsync().WaitAsync(Timeout);
        }
        var receipt = await pending.WaitAsync(Timeout);
        Assert.Equal("RoomLost", receipt.Code);
        Assert.True(receipt.Consumed);
        Assert.False(receipt.Accepted);
        await room.Completion.WaitAsync(Timeout);
        Assert.Equal(failStep ? "SimulationFaulted" : "ServerStopping", (await room.ClosedSummary).EndReason);
        Assert.Equal(receipt, room.ClosedMembers[_fixture.A.PlayerId].Snapshot.LastCommandResult);
        Assert.True(_game.Disposed);
    }

    [Fact]
    public async Task FailedCleanupStillReleasesResourcesAndUnblocksTheUnknownOutcome()
    {
        _game.FailCancellation = true;
        var room = CreateRoom();
        await _fixture.Start(room);
        var pending = room.SubmitAsync(Request());
        await room.SnapshotAsync(_fixture.A.PlayerId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => room.StopAsync().WaitAsync(Timeout));
        var error = await Assert.ThrowsAsync<RoomAdmissionException>(() => pending.WaitAsync(Timeout));
        Assert.Equal("OutcomeUnknown", error.Code);
        Assert.Equal("SimulationFaulted", (await room.ClosedSummary).EndReason);
        Assert.True(_game.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubmitFailurePublishesNeitherImmediateNorLateReceipts(bool completeBeforeFailure)
    {
        _game.FailSubmit = true;
        _game.CompleteBeforeSubmitFailure = completeBeforeFailure;
        await using var room = CreateRoom();
        await _fixture.Start(room);
        var error = await Assert.ThrowsAsync<RoomAdmissionException>(() => room.SubmitAsync(Request()).WaitAsync(Timeout));
        Assert.Equal("OutcomeUnknown", error.Code);
        await room.Completion.WaitAsync(Timeout);
        Assert.Equal("SimulationFaulted", (await room.ClosedSummary).EndReason);
        Assert.Null(room.ClosedMembers[_fixture.A.PlayerId].Snapshot.LastCommandResult);
        Assert.True(_game.Disposed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GamePausingDuringCatchupPublishesThatStepOnceAndResumesWithAFreshClock(int pauseAt)
    {
        _game.PauseAt = pauseAt;
        int publications = 0;
        await using var room = CreateRoom(() => publications++);
        await _fixture.Start(room);
        int before = publications;
        var pending = room.SubmitAsync(Request());
        await room.SnapshotAsync(_fixture.A.PlayerId);
        Assert.False(pending.IsCompleted);
        _clock.Milliseconds = 1000;
        var paused = await room.SnapshotAsync(_fixture.A.PlayerId);
        var cancelled = await pending.WaitAsync(Timeout);
        Assert.Equal("RoomNotRunning", cancelled.Code);
        Assert.Equal(1, paused.LastRequestSequence);
        Assert.Equal(cancelled, paused.LastCommandResult);
        Assert.Equal(pauseAt, _game.Tick);
        Assert.Equal(pauseAt, paused.Tick);
        Assert.Equal("paused", paused.Observation!.ToStringUtf8());
        Assert.Equal(before + 1, publications);

        _clock.Milliseconds += 5000;
        Assert.Equal(pauseAt, (await room.CheckTimeoutsAsync()).Tick);
        Assert.Equal("Ok", (await room.SubmitAsync(Request("resume", sequence: 2))).Code);
        Assert.Equal("running", (await room.CheckTimeoutsAsync()).Observation!.ToStringUtf8());
        Assert.Equal(pauseAt, _game.Tick);
        _clock.Milliseconds += 100;
        await room.CheckTimeoutsAsync();
        Assert.Equal(pauseAt + 1, _game.Tick);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1001)]
    public void UnsupportedRatesAreRejectedBeforeTheRoomIsAllocated(int ticksPerSecond)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TwoPlayerRoom.RealtimeFactory(() => _game,
            ticksPerSecond, snapshotIntervalTicks: 2, _clock));
    }

    [Fact]
    public async Task NewRoomsCaptureSettingsAtAllocationEvenBeforeTheFirstRoomStarts()
    {
        int nextWindow = 0;
        var windows = new System.Collections.Generic.List<int>();
        var create = TwoPlayerRoom.RealtimeFactory(() => nextWindow, window =>
        {
            windows.Add(window);
            return new DeferredGame();
        }, ticksPerSecond: 10, snapshotIntervalTicks: 2, _clock);
        await using var first = create(_fixture.Route, () => { });
        nextWindow = 400;
        var secondFixture = new GridRoomFixture();
        await using var second = create(secondFixture.Route, () => { });
        nextWindow = 1000;
        await _fixture.Start(first);
        await secondFixture.Start(second);
        Assert.Equal(new[] { 0, 400 }, windows);
    }

    private TwoPlayerRoom CreateRoom(Action? onFrame = null)
    {
        var createRoom = TwoPlayerRoom.RealtimeFactory(() => _game, ticksPerSecond: 10, snapshotIntervalTicks: 2, _clock);
        return createRoom(_fixture.Route, onFrame ?? (() => { }));
    }

    private RoomInput Request(string text = "defer", long sequence = 1)
    {
        var bytes = ByteString.CopyFromUtf8(text);
        return RoomInput.FromPayload(_fixture.Relay(_fixture.A, sequence, 0, bytes), bytes);
    }

    [Fact]
    public async Task SuccessfulScheduledReplyCanCompleteBeforeItsPredecessor()
    {
        RoomInput Scheduled(string text, long sequence)
        {
            var bytes = ByteString.CopyFromUtf8(text);
            return RoomInput.FromPayload(_fixture.Relay(_fixture.A, sequence, 0, bytes), bytes,
                supportsScheduledInput: true);
        }

        _game.SettleOnStep = true;
        await using var room = CreateRoom();
        await _fixture.Start(room);
        var first = room.SubmitAsync(Scheduled("defer", 1));
        var second = room.SubmitAsync(Scheduled("resume", 2));
        await room.SnapshotAsync(_fixture.A.PlayerId);
        Assert.False(second.IsCompleted);
        _clock.Milliseconds = 100;
        await room.CheckTimeoutsAsync().WaitAsync(Timeout);
        Assert.Equal(1, (await first.WaitAsync(Timeout)).Tick);
        var reply = await second.WaitAsync(Timeout);
        Assert.True(reply.Accepted);
        Assert.Equal(1, reply.Tick);
        Assert.Equal(2, reply.RequestSequence);
        Assert.Equal(1, reply.InputSequence);
        Assert.Equal(reply, (await room.SnapshotAsync(_fixture.A.PlayerId)).LastCommandResult);
    }

    [Fact]
    public async Task CatchUpKeepsFractionAndBacklogButExcludesFrozenTime()
    {
        var clock = _clock;
        var create = TwoPlayerRoom.RealtimeFactory(() => _game, 60, 1, clock);
        await using var room = create(_fixture.Route, () => { });
        await _fixture.Start(room);
        clock.Milliseconds = 200;
        Assert.Equal(4, (await room.CheckTimeoutsAsync()).Tick);
        Assert.Equal(8, (await room.CheckTimeoutsAsync()).Tick);
        Assert.Equal(12, (await room.CheckTimeoutsAsync()).Tick);
        clock.Milliseconds = 216;
        Assert.Equal(12, (await room.CheckTimeoutsAsync()).Tick);
        clock.Milliseconds = 217;
        Assert.Equal(13, (await room.CheckTimeoutsAsync()).Tick);
        await room.SetControlAvailableAsync(false);
        clock.Milliseconds = 1200;
        await room.SetControlAvailableAsync(true);
        Assert.Equal(13, (await room.CheckTimeoutsAsync()).Tick);
        clock.Milliseconds = 1217;
        Assert.Equal(14, (await room.CheckTimeoutsAsync()).Tick);
    }

    private sealed class Clock : TimeProvider, ITimer
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => this;
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DeferredGame : IRealtimeRoomGame
    {
        private Action<string?, long?>? _pending;
        internal bool FailStep, FailSubmit, FailCancellation, CompleteBeforeSubmitFailure, Disposed;
        internal bool SettleOnStep;
        internal int PauseAt;
        public long Tick { get; private set; }
        public bool Paused { get; private set; }
        public ByteString Capture() => ByteString.CopyFromUtf8(Paused ? "paused" : "running");

        public void Step()
        {
            if (FailStep)
            { throw new InvalidOperationException("step failed"); }
            Tick++;
            Paused = Tick == PauseAt;
            if (SettleOnStep)
            {
                _pending?.Invoke(null, 2);
                _pending = null;
            }
        }

        public void Submit(RoomInput request, int seat, Action<string?, long?> complete)
        {
            if (request.Payload.ToStringUtf8() == "resume")
            {
                Paused = false;
                complete(null, 1);
                return;
            }
            _pending = complete;
            if (CompleteBeforeSubmitFailure)
            { complete(null, 1); }
            if (FailSubmit)
            { throw new InvalidOperationException("submit failed"); }
        }

        public void CancelPending(string reason)
        {
            if (FailCancellation)
            { throw new InvalidOperationException("cleanup failed"); }
            _pending?.Invoke(reason, null);
            _pending = null;
        }

        public void Dispose() => Disposed = true;
    }
}
