using AiNative.Server.Rooms;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Server;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Xunit;
using static AiNative.Server.Tests.Game.GridRoomFixture;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomLifecycleTests
{
    private readonly GridRoomFixture _match = new();
    private readonly ManualClock _clock = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbandonedUnboundSeatFencesLateBindAndKeepsOriginalRecoveryDeadline(bool reconnect)
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        var player = _match.A;
        await room.AdmitAsync(player.PlayerId);
        var (offline, changed) = await room.AbandonAdmissionAsync(player.PlayerId, player.Connection);
        Assert.True(changed);
        Assert.Equal("WaitingForReconnect", offline.Status);
        Assert.Equal("StaleConnection", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            room.BindAsync(player.PlayerId, player.Connection))).Code);
        _clock.Advance(100);
        var duplicate = await room.AbandonAdmissionAsync(player.PlayerId, player.Connection);
        Assert.False(duplicate.Changed);
        Assert.Equal(offline.Revision, duplicate.Snapshot.Revision);
        if (reconnect)
        {
            var fresh = player.Connection with { ConnectionGeneration = 2 };
            await room.BindAsync(player.PlayerId, fresh);
            await room.SynchronizeAsync(player.PlayerId, fresh);
            Assert.Equal("StaleConnection", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
                room.AbandonAdmissionAsync(player.PlayerId, player.Connection))).Code);
            _clock.Advance(21);
            Assert.Equal("WaitingForPlayers", (await room.CheckTimeoutsAsync()).Status);
        }
        else
        {
            _clock.Advance(20);
            await room.CheckTimeoutsAsync();
            await AssertClosed(room, "ReconnectTimeout");
        }
    }

    [Fact]
    public async Task FullDataMailboxPreservesSequenceAndCriticalOverflowClosesOnlyThatRoom()
    {
        var creating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, config =>
        {
            creating.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
            { throw new TimeoutException("Timed out waiting for the test to release the factory."); }
            return CreateHost(config);
        }, _clock);
        await room.AdmitAsync(_match.A.PlayerId);
        var starting = room.AdmitAsync(_match.B.PlayerId);
        await creating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var queuedReads = Enumerable.Range(0, 48).Select(_ => room.SnapshotAsync(_match.A.PlayerId)).ToArray();
            var busy = await room.SubmitAsync(_match.Request(_match.A, 1, 0, MoveRight));
            Assert.Equal("Busy", busy.Code);
            Assert.False(busy.Consumed);
            var controls = Enumerable.Range(0, 15).Select(_ => room.CheckTimeoutsAsync()).ToArray();
            Assert.Equal("Busy", (await Assert.ThrowsAsync<RoomAdmissionException>(() => room.CheckTimeoutsAsync())).Code);
            release.Set();
            await Task.WhenAll(queuedReads);
            await Task.WhenAll(controls);
        }
        finally { release.Set(); }
        await starting;
        var closed = await AssertClosed(room, "RoomOverloaded");
        Assert.Equal(0L, closed.Tick);
        Assert.Equal(0L, closed.LastRequestSequence);
    }

    [Fact]
    public async Task LiveRoomsParkOnDistinctThreadsAndWakeForCommandsAndQueries()
    {
        var other = new GridRoomFixture();
        var otherClock = new ManualClock();
        await using var first = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await using var second = new GridGameRoom(other.Route, ScenarioConfiguration, CreateHost, otherClock);
        await Task.WhenAll(_match.Start(first), other.Start(second));
        var firstThread = _clock.Owner!;
        var secondThread = otherClock.Owner!;
        Assert.NotEqual(firstThread.ManagedThreadId, secondThread.ManagedThreadId);
        Assert.Equal("room-" + _match.Route.RoomId, firstThread.Name);
        Assert.Equal("room-" + other.Route.RoomId, secondThread.Name);
        Assert.True(SpinWait.SpinUntil(() => IsWaiting(firstThread) && IsWaiting(secondThread), TimeSpan.FromSeconds(5)));

        var moved = await first.SubmitAsync(_match.Request(_match.A, 1, 0, MoveRight));
        Assert.Equal("Ok", moved.Code);
        Assert.Equal(firstThread.ManagedThreadId, _clock.LastClockReadOn);
        Assert.Equal(1L, (await first.SnapshotAsync(_match.A.PlayerId)).Tick);
        Assert.Equal(firstThread.ManagedThreadId, _clock.LastClockReadOn);
        Assert.Equal(0L, (await second.SnapshotAsync(other.A.PlayerId)).Tick);
        Assert.Equal(secondThread.ManagedThreadId, otherClock.LastClockReadOn);
        await Task.WhenAll(first.StopAsync(), second.StopAsync());
        Assert.False(firstThread.IsAlive);
        Assert.False(secondThread.IsAlive);
        Assert.Equal(firstThread.ManagedThreadId, _clock.TimerDisposedOn);
        Assert.Equal(secondThread.ManagedThreadId, otherClock.TimerDisposedOn);

        static bool IsWaiting(Thread thread) => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0;
    }

    [Fact]
    public async Task SecondAdmissionCreatesOnOwnerThreadAndBothSeatsNeedTickZeroBaseline()
    {
        int createdOn = 0;
        GridHost? host = null;
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, config =>
        {
            createdOn = Environment.CurrentManagedThreadId;
            return host = CreateHost(config);
        }, _clock);
        var waiting = await room.AdmitAsync(_match.A.PlayerId);
        Assert.Null(waiting.Tick);
        Assert.Null(host);
        await room.BindAsync(_match.A.PlayerId, _match.A.Connection);
        await room.SynchronizeAsync(_match.A.PlayerId, _match.A.Connection);
        var early = await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn));
        Assert.Equal("RoomNotRunning", early.Code);
        Assert.True(early.Consumed);
        Assert.Null(early.Tick);
        var initial = await room.AdmitAsync(_match.B.PlayerId);
        Assert.Equal(0L, initial.Tick);
        Assert.Equal(createdOn, _clock.TimerCreatedOn);
        Assert.Equal(createdOn, _clock.LastClockReadOn);
        Assert.Equal("A", GridWireJson.DecodeObservation(initial.Observation!).GetProperty("activeSide").GetString());
        await room.BindAsync(_match.B.PlayerId, _match.B.Connection);
        var b = await room.SynchronizeAsync(_match.B.PlayerId, _match.B.Connection);
        Assert.NotEqual("Running", b.Status);
        var running = await room.SynchronizeAsync(_match.A.PlayerId, _match.A.Connection);
        Assert.Equal("Running", running.Status);
        Assert.Equal(GridWireJson.DecodeObservation(b.Observation!).GetRawText(), GridWireJson.DecodeObservation(running.Observation!).GetRawText());
        Assert.Equal(1L, running.LastRequestSequence);
        var cached = await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn));
        Assert.Equal(early.Revision, cached.Revision);
        Assert.Equal("RoomNotRunning", cached.Code);
        Assert.Null(cached.Tick);
        await room.StopAsync();
        Assert.True(room.Completion.IsCompletedSuccessfully);
        Assert.Equal(createdOn, _clock.TimerDisposedOn);
        Assert.Throws<ObjectDisposedException>(() => host!.Observe());
    }

    [Fact]
    public async Task ClosedControlGatePrecedesDedupAndReopeningPreservesResults()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        var request = _match.Request(_match.A, 1, 0, EndTurn);
        var result = await room.SubmitAsync(request);
        await room.SetControlAvailableAsync(false);
        var blocked = await room.SubmitAsync(request);
        Assert.Equal("ControlUnavailable", blocked.Code);
        Assert.False(blocked.Consumed);
        await room.SetControlAvailableAsync(true);
        var retry = await room.SubmitAsync(request);
        Assert.Equal("Ok", retry.Code);
        Assert.Equal(result.Revision, retry.Revision);
        Assert.Null(retry.Events);
    }

    [Fact]
    public async Task WaitingDeadlineExpiresAtFiveMinutesWithoutCreatingSimulation()
    {
        int created = 0;
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, config => { created++; return CreateHost(config); }, _clock);
        await room.AdmitAsync(_match.A.PlayerId);
        await room.BindAsync(_match.A.PlayerId, _match.A.Connection);
        await room.SynchronizeAsync(_match.A.PlayerId, _match.A.Connection);
        _clock.Advance(299);
        Assert.Equal("WaitingForPlayers", (await room.CheckTimeoutsAsync()).Status);
        _clock.Advance(1);
        await room.CheckTimeoutsAsync();
        await AssertClosed(room, "WaitingTimeout");
        Assert.Equal(0, created);
    }

    [Theory]
    [InlineData(299, "Running")]
    [InlineData(300, "Closed")]
    public async Task LateSecondAdmissionStartsItsOwnInitialSyncDeadline(int elapsed, string expected)
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await room.AdmitAsync(_match.A.PlayerId);
        await room.BindAsync(_match.A.PlayerId, _match.A.Connection);
        _clock.Advance(299);
        await room.AdmitAsync(_match.B.PlayerId);
        await room.BindAsync(_match.B.PlayerId, _match.B.Connection);
        await room.SynchronizeAsync(_match.A.PlayerId, _match.A.Connection);
        _clock.Advance(elapsed);
        var state = await room.CheckTimeoutsAsync();
        if (elapsed < 300)
        {
            state = await room.SynchronizeAsync(_match.B.PlayerId, _match.B.Connection);
        }
        Assert.Equal(expected, state.Status);
        Assert.Equal(elapsed == 300 ? "WaitingTimeout" : null, state.EndReason);
    }

    [Fact]
    public async Task ReconnectAfterInitialSyncWindowUsesItsOwnDeadline()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        _clock.Advance(600);
        await room.DisconnectAsync(_match.A.PlayerId, _match.A.Connection);
        _clock.Advance(119);
        var replacement = _match.A.Connection with { ConnectionGeneration = 2 };
        await room.BindAsync(_match.A.PlayerId, replacement);
        Assert.Equal("Running", (await room.SynchronizeAsync(_match.A.PlayerId, replacement)).Status);
        Assert.Equal("Ok", (await room.SubmitAsync(_match.Request(_match.A with { Connection = replacement }, 1, 0, EndTurn))).Code);
    }

    [Fact]
    public async Task UnsynchronizedReplacementCannotReplayConflictOrConsumeNewSequence()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        var original = await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn));
        var replacement = _match.A with { Connection = _match.A.Connection with { ConnectionGeneration = 2 } };
        await room.BindAsync(replacement.PlayerId, replacement.Connection);
        foreach (var request in new[] { _match.Request(replacement, 1, 0, EndTurn), _match.Request(replacement, 1, 0, MoveRight),
            _match.Request(replacement, 2, 1, EndTurn) })
        {
            var refused = await room.SubmitAsync(request);
            Assert.Equal("RoomNotRunning", refused.Code);
            Assert.False(refused.Consumed);
        }
        var baseline = await room.SynchronizeAsync(replacement.PlayerId, replacement.Connection);
        Assert.Equal(1L, baseline.LastRequestSequence);
        Assert.Equal(1L, baseline.Tick);
        var replay = await room.SubmitAsync(_match.Request(replacement, 1, 0, EndTurn));
        Assert.Equal(original.Revision, replay.Revision);
        Assert.Equal("Ok", replay.Code);
        var next = await room.SubmitAsync(_match.Request(replacement, 2, 1, EndTurn));
        Assert.Equal(2L, next.Tick);
    }

    [Fact]
    public async Task RebindingDoesNotExtendEarliestDisconnectedSeatsDeadline()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        var paused = await room.DisconnectAsync(_match.A.PlayerId, _match.A.Connection);
        Assert.Equal("WaitingForReconnect", paused.Status);
        _clock.Advance(60);
        await room.DisconnectAsync(_match.B.PlayerId, _match.B.Connection);
        var replacement = new ConnectionRoute("gateway-2", Guid.NewGuid(), Guid.NewGuid(), 2);
        await room.BindAsync(_match.A.PlayerId, replacement);
        _clock.Advance(59);
        Assert.Equal("WaitingForReconnect", (await room.CheckTimeoutsAsync()).Status);
        _clock.Advance(1);
        await room.CheckTimeoutsAsync();
        var closed = await AssertClosed(room, "ReconnectTimeout");
        Assert.Equal(0L, closed.Tick);
        Assert.Null(GridWireJson.DecodeObservation(closed.Observation!).GetProperty("winner").GetString());
    }

    [Fact]
    public async Task OnlySuccessfulGameplayRefreshesIdleDeadline()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        _clock.Advance(1799);
        Assert.Equal("Ok", (await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn))).Code);
        _clock.Advance(1799);
        Assert.Equal("RuleRejected", (await room.SubmitAsync(_match.Request(_match.A, 2, 1, EndTurn))).Code);
        _clock.Advance(1);
        var late = await room.SubmitAsync(_match.Request(_match.B, 1, 2, EndTurn));
        Assert.NotEqual("Ok", late.Code);
        var closed = await AssertClosed(room, "IdleTimeout");
        Assert.Equal(2L, closed.Tick);
    }

    [Fact]
    public async Task TimerClosesIdleRoomWithoutAnotherMessage()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        await room.SnapshotAsync(_match.A.PlayerId);
        Assert.Equal(TimeSpan.FromSeconds(1800), _clock.TimerDue);
        _clock.Advance(1800);
        _clock.FireTimer();
        Assert.Equal(0L, (await AssertClosed(room, "IdleTimeout")).Tick);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinishedKeepsWinnerUntilBothLeaveOrRetentionExpires(bool bothLeave)
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(room);
        await room.SubmitAsync(_match.Request(_match.A, 1, 0, MoveRight));
        await room.SubmitAsync(_match.Request(_match.A, 2, 1, Attack));
        var remaining = await room.LeaveAsync(_match.A.PlayerId, _match.A.Connection);
        Assert.Equal("Finished", remaining.Status);
        if (bothLeave)
        {
            await room.LeaveAsync(_match.B.PlayerId, _match.B.Connection);
        }
        else
        {
            _clock.Advance(119);
            Assert.Equal("Finished", (await room.CheckTimeoutsAsync()).Status);
            _clock.Advance(1);
            await room.CheckTimeoutsAsync();
        }
        var closed = await AssertClosed(room, "GameWon");
        Assert.Equal("A", GridWireJson.DecodeObservation(closed.Observation!).GetProperty("winner").GetString());
    }

    [Fact]
    public async Task FailedHostCreationTerminatesOnlyItsOwnRoom()
    {
        await using var healthy = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost, _clock);
        await _match.Start(healthy);
        await using var broken = new GridGameRoom(_match.Route with { RoomId = Guid.NewGuid() }, ScenarioConfiguration,
            _ => throw new InvalidOperationException("creation failed"), _clock);
        await broken.AdmitAsync(_match.A.PlayerId);
        var failure = await broken.AdmitAsync(_match.B.PlayerId);
        Assert.Equal("Faulted", failure.Status);
        var closed = await AssertClosed(broken, "SimulationFaulted");
        Assert.Null(closed.Tick);
        Assert.Null(closed.Observation);
        Assert.Equal("Ok", (await healthy.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FactoryCannotPublishAnExistingSimulationAsTickZero(bool alreadyAdvanced)
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, config =>
        {
            var host = CreateHost(config);
            host.Submit(new AiNative.GridGame.EndTurn(AiNative.GridGame.Side.A));
            if (alreadyAdvanced)
            { host.AdvanceTick(); }
            return host;
        }, _clock);
        await room.AdmitAsync(_match.A.PlayerId);
        var failed = await room.AdmitAsync(_match.B.PlayerId);
        Assert.Equal("Faulted", failed.Status);
        var closed = await AssertClosed(room, "SimulationFaulted");
        Assert.Null(closed.Tick);
        Assert.Null(closed.Observation);
    }

    private static async Task<RoomFrame> AssertClosed(GridGameRoom room, string reason)
    {
        await room.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await room.ClosedSummary;
        Assert.Equal("Closed", result.Status);
        Assert.Equal(reason, result.EndReason);
        return result;
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _seconds;
        private ManualTimer? _timer;
        internal int TimerCreatedOn { get; private set; }
        internal Thread? Owner { get; private set; }
        internal int TimerDisposedOn { get; private set; }
        internal int LastClockReadOn { get; private set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp()
        {
            LastClockReadOn = Environment.CurrentManagedThreadId;
            return Interlocked.Read(ref _seconds);
        }

        internal void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
        internal void FireTimer() => _timer!.Fire();
        internal TimeSpan TimerDue => _timer!.Due;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCreatedOn = Environment.CurrentManagedThreadId;
            Owner = Thread.CurrentThread;
            _timer = new ManualTimer(callback, state, () => TimerDisposedOn = Environment.CurrentManagedThreadId);
            _timer.Change(dueTime, period);
            return _timer;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, Action disposed) : ITimer
        {
            internal TimeSpan Due { get; private set; }
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime;
                return true;
            }
            public void Dispose() => disposed();
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
