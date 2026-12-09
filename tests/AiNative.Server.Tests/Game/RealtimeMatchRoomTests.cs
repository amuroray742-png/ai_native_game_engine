using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class RealtimeMatchRoomTests
{
    private readonly GridRoomFixture _fixture = new();
    private readonly Clock _clock = new();
    private readonly Match _game = new();
    private IReadOnlyList<int>? _roster;

    private PlayerRoom CreateRoom()
    {
        var factory = PlayerRoom.MatchFactory(() => 0, (_, seats, roomId) =>
        {
            Assert.Null(_roster);
            Assert.Equal(_fixture.Route.RoomId, roomId);
            _roster = seats;
            return _game;
        }, ticksPerSecond: 10, snapshotIntervalTicks: 1, _clock);
        return factory(_fixture.Route, () => { });
    }

    private static async Task Join(WorkerRoom room, PlayerBinding player)
    {
        await room.AdmitAsync(player.PlayerId);
        await room.BindAsync(player.PlayerId, player.Connection);
        await room.SynchronizeAsync(player.PlayerId, player.Connection);
    }

    private RoomInput Input(PlayerBinding player, long sequence, bool start = true)
    {
        var bytes = ByteString.CopyFromUtf8(start ? "start" : "stick");
        return RoomInput.FromPayload(_fixture.Relay(player, sequence, 0, bytes), bytes,
            supportsScheduledInput: !start, startsMatch: start);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task OnlyHostCanStartReadyRosterAndRetryKeepsSameWorld(int count)
    {
        await using var room = CreateRoom();
        var host = _fixture.A;
        var guest = _fixture.B;
        await Join(room, host);
        Assert.Equal("PlayersNotReady", (await room.SubmitAsync(Input(host, 1))).Code);
        for (int i = 2; i < count; i++)
        { await Join(room, GridRoomFixture.Player()); }
        await room.AdmitAsync(guest.PlayerId);
        await room.BindAsync(guest.PlayerId, guest.Connection);
        Assert.Equal("PlayersNotReady", (await room.SubmitAsync(Input(host, 2))).Code);
        var waiting = await room.SynchronizeAsync(guest.PlayerId, guest.Connection);
        Assert.Equal("WaitingForPlayers", waiting.Status);
        Assert.Null(waiting.Tick);
        Assert.All(waiting.Players, p => Assert.True(p.Online));
        Assert.Equal("HostOnly", (await room.SubmitAsync(Input(guest, 1))).Code);
        if (count == 4)
        { await Denied("RoomFull", () => room.AdmitAsync(Guid.NewGuid())); }
        var start = Input(host, 3);
        var receipt = await room.SubmitAsync(start);
        Assert.True(receipt.Accepted);
        Assert.Equal(receipt, await room.SubmitAsync(start));
        Assert.Equal(Enumerable.Range(0, count), _roster);
        Assert.Equal("AlreadyStarted", (await room.SubmitAsync(Input(host, 4))).Code);
        await Denied("RoomFull", () => room.AdmitAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task DisconnectCancelsOnlyThatSeatAndItsDeadlineDoesNotPauseOthers()
    {
        await using var room = CreateRoom();
        var host = _fixture.A;
        var guest = _fixture.B;
        var third = GridRoomFixture.Player();
        foreach (var player in new[] { host, guest, third })
        { await Join(room, player); }
        await room.SubmitAsync(Input(host, 1));
        var input = room.SubmitAsync(Input(guest, 1, start: false));
        await room.SnapshotAsync(guest.PlayerId);
        var offline = await room.DisconnectAsync(guest.PlayerId, guest.Connection);
        Assert.Equal("Running", offline.Status);
        Assert.False(offline.Players.Single(p => p.Seat == 1).Online);
        Assert.Equal("SeatDisconnected", (await input.WaitAsync(TimeSpan.FromSeconds(2))).Code);
        _clock.Milliseconds = 1000;
        Assert.True((await room.CheckTimeoutsAsync()).Tick > 0);
        var newLink = guest.Connection with { ConnectionGeneration = 2 };
        await room.BindAsync(guest.PlayerId, newLink);
        Assert.Equal(1, (await room.SynchronizeAsync(guest.PlayerId, newLink)).Seat);
        await Denied("StaleConnection", () => room.DisconnectAsync(guest.PlayerId, guest.Connection));
        // A newer binding can also supersede a still-online connection.
        var thirdLink = newLink with { ConnectionGeneration = 3 };
        await room.BindAsync(guest.PlayerId, thirdLink);
        await room.SynchronizeAsync(guest.PlayerId, thirdLink);
        await room.DisconnectAsync(guest.PlayerId, thirdLink);
        _clock.Milliseconds = 30_999;
        Assert.Equal(3, (await room.CheckTimeoutsAsync()).Players.Count);
        _clock.Milliseconds = 31_000;
        await Denied("NotRoomMember", () => room.BindAsync(guest.PlayerId, thirdLink with { ConnectionGeneration = 4 }));
        Assert.Equal(new[] { guest.PlayerId }, await room.TakeExpiredMembersAsync());
        Assert.Equal(new[] { 1, 1, 1 }, _game.Disconnected);
        Assert.Equal(new[] { 1 }, _game.Forfeited);
        Assert.Equal("Running", (await room.CheckTimeoutsAsync()).Status);
        var left = await room.LeaveAsync(third.PlayerId, third.Connection);
        Assert.Equal(left, await room.LeaveAsync(third.PlayerId, third.Connection));
        Assert.Equal(new[] { 1, 2 }, _game.Forfeited);
    }

    [Fact]
    public async Task WaitingGuestCanLeaveAndSeatCanBeReusedBeforeStart()
    {
        await using var room = CreateRoom();
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
        var third = GridRoomFixture.Player();
        await Join(room, third);
        var left = await room.LeaveAsync(_fixture.B.PlayerId, _fixture.B.Connection);
        Assert.Single(left.Players, p => p.Seat == 2);
        await Join(room, GridRoomFixture.Player());
        Assert.True((await room.SubmitAsync(Input(_fixture.A, 1))).Accepted);
        Assert.Equal(new[] { 0, 1, 2 }, _roster);
        Assert.Empty(_game.Forfeited);
    }

    [Theory]
    [InlineData("GameWon")]
    [InlineData("GameDraw")]
    public async Task FinalOutcomePublishesOneLastWorldAndStopsStepping(string outcome)
    {
        await using var room = CreateRoom();
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
        await room.SubmitAsync(Input(_fixture.A, 1));
        _game.FinishReason = outcome;
        _clock.Milliseconds = 500;
        var finished = await room.SnapshotAsync(_fixture.B.PlayerId);
        Assert.Equal("Finished", finished.Status);
        Assert.Equal(outcome, finished.EndReason);
        Assert.Equal(1, finished.Tick);
        var wire = WorkerWire.Snapshot(_fixture.Route, finished);
        wire.ProtocolVersion = MultiplayerCodec.Version;
        Assert.NotEmpty(MultiplayerCodec.Encode(wire, MessageDirection.ServerToClient));
        _clock.Milliseconds = 2000;
        Assert.Equal(1, (await room.CheckTimeoutsAsync()).Tick);
    }

    private static async Task Denied(string code, Func<Task> attempt)
    {
        var error = await Assert.ThrowsAsync<RoomAdmissionException>(attempt);
        Assert.Equal(code, error.Code);
    }

    private sealed class Match : IRealtimeMatchGame
    {
        private readonly Dictionary<int, Action<string?, long?>> _pending = new();
        public List<int> Disconnected { get; } = [];
        public List<int> Forfeited { get; } = [];
        public long Tick { get; private set; }
        public bool Paused => false;
        public string? FinishReason { get; set; }
        public ByteString Capture() => ByteString.CopyFromUtf8("world");
        public void Step() => Tick++;
        public void Submit(RoomInput request, int seat, Action<string?, long?> complete) => _pending.Add(seat, complete);
        public void DisconnectSeat(int seat)
        {
            Disconnected.Add(seat);
            if (_pending.Remove(seat, out var complete))
            { complete("SeatDisconnected", null); }
        }
        public void ForfeitSeat(int seat) => Forfeited.Add(seat);
        public void CancelPending(string reason)
        {
            foreach (var complete in _pending.Values)
            { complete(reason, null); }
            _pending.Clear();
        }
        public void Dispose() { }
    }

    private sealed class Clock : TimeProvider, ITimer
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => this;
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
