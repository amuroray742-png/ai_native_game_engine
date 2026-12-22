using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed partial class HostedRoomTests
{
    private readonly GridRoomFixture _fixture = new();

    [Fact]
    public async Task FourPlayerRoomStartsOnceAfterFourthSeatIsSynchronized()
    {
        int starts = 0;
        await using var room = new HostedRoom(_fixture.Route, () =>
        {
            starts++;
            return new Scores(0);
        }, new RoomOptions(MaxPlayers: 4), () => { });
        var members = new[] { _fixture.A, _fixture.B, GridRoomFixture.Player(), GridRoomFixture.Player() };
        foreach (var member in members.Take(3))
        { await Join(room, member); }
        Assert.Equal("WaitingForPlayers", (await room.SnapshotAsync(members[0].PlayerId)).Status);
        Assert.Equal(0, starts);
        await Join(room, members[3]);
        await room.SynchronizeAsync(members[3].PlayerId, members[3].Connection);
        Assert.Equal("Running", (await room.SnapshotAsync(members[0].PlayerId)).Status);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task HostReturnsToSameSeatThenPassesControlOverAnOfflineMember()
    {
        await using var room = NewRoom(new RoomOptions(2, 4, "host", true, true));
        var a = _fixture.A;
        var b = _fixture.B;
        var c = GridRoomFixture.Player();
        var d = GridRoomFixture.Player();
        foreach (var member in new[] { a, b, c, d })
        { await Join(room, member); }
        await room.DisconnectAsync(a.PlayerId, a.Connection);
        var nextA = a.Connection with { ConnectionGeneration = 2, ConnectionId = Guid.NewGuid() };
        await room.BindAsync(a.PlayerId, nextA);
        var returned = await room.SynchronizeAsync(a.PlayerId, nextA);
        Assert.Equal(0, Json(returned.Configuration).GetProperty("hostSeat").GetInt32());
        await room.DisconnectAsync(b.PlayerId, b.Connection);
        await room.LeaveAsync(a.PlayerId, nextA);
        var inherited = await room.SnapshotAsync(c.PlayerId);
        Assert.Equal(2, Json(inherited.Configuration).GetProperty("hostSeat").GetInt32());
        Assert.Equal("NotRoomHost", (await room.SubmitAsync(Input(d, 1, start: true))).Code);
        Assert.Equal("Ok", (await room.SubmitAsync(Input(c, 1, start: true))).Code);
        var nextB = b.Connection with { ConnectionGeneration = 2, ConnectionId = Guid.NewGuid() };
        await room.BindAsync(b.PlayerId, nextB);
        await room.SynchronizeAsync(b.PlayerId, nextB);
        Assert.Equal(3, (await room.SnapshotAsync(d.PlayerId)).Players.Count);
        Assert.Equal("RoomFull", (await Assert.ThrowsAsync<RoomAdmissionException>(() => room.AdmitAsync(a.PlayerId))).Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task InitiallyFinishedRulesPublishTickZeroAndRejectFurtherInput(int ticks)
    {
        var clock = new Clock();
        await using var room = new HostedRoom(_fixture.Route, () => new FinishedScores(ticks), new RoomOptions(), () => { }, clock);
        var member = _fixture.A;
        await Join(room, member);
        await Join(room, _fixture.B);
        Assert.Equal("Finished", (await room.SnapshotAsync(member.PlayerId)).Status);
        Assert.Equal("RoomNotRunning", (await room.SubmitAsync(Input(member, 1))).Code);
        clock.Milliseconds = 1000;
        Assert.Equal(0, (await room.CheckTimeoutsAsync()).Tick);
    }

    [Fact]
    public async Task HostStartsAfterMinimumLocksEmptySeatsAndProjectsPrivateViewsOnReconnect()
    {
        await using var room = NewRoom(new RoomOptions(2, 4, "host"));
        var a = _fixture.A;
        var b = _fixture.B;
        await Join(room, a);
        Assert.Equal("NotEnoughPlayers", (await room.SubmitAsync(Input(a, 1, start: true))).Code);
        await Join(room, b);
        Assert.Equal("NotRoomHost", (await room.SubmitAsync(Input(b, 1, start: true))).Code);
        Assert.Equal("Ok", (await room.SubmitAsync(Input(a, 2, start: true))).Code);
        var late = await Assert.ThrowsAsync<RoomAdmissionException>(() => room.AdmitAsync(Guid.NewGuid()));
        Assert.Equal("RoomFull", late.Code);

        var command = Input(a, 3);
        var first = await room.SubmitAsync(command);
        var retry = await room.SubmitAsync(command);
        Assert.Equal(first, retry);
        var aFrame = await room.SnapshotAsync(a.PlayerId);
        var bFrame = await room.SnapshotAsync(b.PlayerId);
        Assert.Equal(1, aFrame.Tick);
        Assert.Equal(3, aFrame.LastRequestSequence);
        Assert.Equal(1, bFrame.LastRequestSequence);
        Assert.Equal(1, Json(aFrame.Observation!).GetProperty("score").GetInt32());
        Assert.Equal(0, Json(bFrame.Observation!).GetProperty("score").GetInt32());
        var eventFrame = (await room.CollectPublicationsAsync()).First(u => u.Player == a.PlayerId);
        Assert.Equal(0, Json(eventFrame.Frame.Configuration).GetProperty("events")[0].GetInt32());
        Assert.Empty(Json(aFrame.Configuration).GetProperty("events").EnumerateArray());
        Assert.Empty(Json(bFrame.Configuration).GetProperty("events").EnumerateArray());
        Assert.Equal("WaitingForReconnect", (await room.DisconnectAsync(a.PlayerId, a.Connection)).Status);
        var reconnected = a.Connection with { ConnectionGeneration = 2, ConnectionId = Guid.NewGuid() };
        await room.BindAsync(a.PlayerId, reconnected);
        var resumed = await room.SynchronizeAsync(a.PlayerId, reconnected);
        Assert.Equal("Running", resumed.Status);
        Assert.Equal(3, resumed.LastRequestSequence);
        Assert.Equal(aFrame.Observation, resumed.Observation);
        Assert.Equal("StaleConnection", (await room.SubmitAsync(command)).Code);
    }

    [Fact]
    public async Task FixedStepCombinesBothPlayersInputsAndResumesWithoutCatchup()
    {
        var clock = new Clock();
        await using var room = NewRoom(new RoomOptions(), ticks: 20, clock);
        var a = _fixture.A;
        var b = _fixture.B;
        await Join(room, a);
        await Join(room, b);
        var aInput = room.SubmitAsync(Input(a, 1));
        var aRetry = room.SubmitAsync(Input(a, 1));
        var bInput = room.SubmitAsync(Input(b, 1));
        var before = await room.SnapshotAsync(a.PlayerId);
        Assert.Equal(0, before.Tick);
        Assert.Equal(0, before.LastRequestSequence);
        clock.Milliseconds += 50;
        var after = await room.CheckTimeoutsAsync();
        var aResult = await aInput.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, aResult.Tick);
        Assert.Equal(aResult, await aRetry.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, (await bInput.WaitAsync(TimeSpan.FromSeconds(2))).Tick);
        Assert.Equal(1, after.Tick);
        var aFrame = await room.SnapshotAsync(a.PlayerId);
        Assert.Equal(1, aFrame.LastRequestSequence);
        Assert.Equal(1, Json(aFrame.Observation!).GetProperty("score").GetInt32());
        await room.DisconnectAsync(b.PlayerId, b.Connection);
        clock.Milliseconds += 15000;
        Assert.Equal(1, (await room.CheckTimeoutsAsync()).Tick);
        var replacement = b.Connection with { ConnectionGeneration = 2 };
        await room.BindAsync(b.PlayerId, replacement);
        await room.SynchronizeAsync(b.PlayerId, replacement);
        clock.Milliseconds += 50;
        Assert.Equal(2, (await room.CheckTimeoutsAsync()).Tick);
    }

    [Fact]
    public async Task ContinueAfterPermanentHostDepartureTransfersToEarliestOnlineMemberAndReleasesTimeout()
    {
        var clock = new Clock();
        await using var room = NewRoom(new RoomOptions(2, 4, "host", true, true, 5), clock: clock);
        var a = _fixture.A;
        var b = _fixture.B;
        var c = GridRoomFixture.Player();
        foreach (var member in new[] { a, b, c })
        { await Join(room, member); }
        await room.SubmitAsync(Input(a, 1, start: true));
        Assert.Equal("Running", (await room.DisconnectAsync(a.PlayerId, a.Connection)).Status);
        clock.Milliseconds += 5000;
        Assert.Equal("Running", (await room.CheckTimeoutsAsync()).Status);
        Assert.Equal(new[] { a.PlayerId }, await room.TakeExpiredMembersAsync());
        Assert.Empty(await room.TakeExpiredMembersAsync());
        var snap = await room.SnapshotAsync(c.PlayerId);
        Assert.Equal(1, Json(snap.Configuration).GetProperty("hostSeat").GetInt32());
        Assert.Equal(2, snap.Players.Count);
        var left = await room.LeaveAsync(b.PlayerId, b.Connection);
        Assert.Equal(left, await room.LeaveAsync(b.PlayerId, b.Connection));
        Assert.Equal(2, Json(left.Configuration).GetProperty("hostSeat").GetInt32());
        Assert.Equal("Ok", (await room.SubmitAsync(Input(c, 1))).Code);
        Assert.Equal("Closed", (await room.LeaveAsync(c.PlayerId, c.Connection)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleDeadlineDoesNotShortenAReservedSeatsReconnectWindow(bool running)
    {
        var clock = new Clock();
        await using var room = NewRoom(new RoomOptions(ReconnectSeconds: 3600), clock: clock);
        var a = _fixture.A;
        await Join(room, a);
        if (running)
        { await Join(room, _fixture.B); }
        clock.Milliseconds = (running ? 1799 : 299) * 1000;
        await room.DisconnectAsync(a.PlayerId, a.Connection);
        clock.Milliseconds += 3599000;
        var before = await room.CheckTimeoutsAsync();
        Assert.Equal(running ? "WaitingForReconnect" : "WaitingForPlayers", before.Status);
        var newer = a.Connection with { ConnectionGeneration = 2, ConnectionId = Guid.NewGuid() };
        await room.BindAsync(a.PlayerId, newer);
        var restored = await room.SynchronizeAsync(a.PlayerId, newer);
        Assert.Equal(running ? "Running" : "WaitingForPlayers", restored.Status);
    }

    [Fact]
    public async Task DefaultTimeoutEndsTheRound()
    {
        var clock = new Clock();
        await using var room = NewRoom(new RoomOptions(ReconnectSeconds: 2), clock: clock);
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
        await room.DisconnectAsync(_fixture.B.PlayerId, _fixture.B.Connection);
        clock.Milliseconds = 2000;
        await room.CheckTimeoutsAsync();
        var final = await room.ClosedSummary;
        Assert.Equal("Closed", final.Status);
        Assert.Equal("ReconnectTimeout", final.EndReason);
    }

    [Fact]
    public async Task CardFacesStayPrivateOnInitialUpdateRefreshAndConnectionReplacement()
    {
        var a = _fixture.A;
        var b = _fixture.B;
        await using var room = new HostedRoom(_fixture.Route, () => new Cards(), new RoomOptions(), () => { });
        await Join(room, a);
        await Join(room, b);

        // 开局时庄家给 A 发红桃七。
        Check(await room.SynchronizeAsync(a.PlayerId, a.Connection), a, 1);
        Check(await room.SynchronizeAsync(b.PlayerId, b.Connection), b, 1);
        await room.CollectPublicationsAsync();
        var input = await room.SubmitAsync(Input(a, 1));
        Assert.True(input.Accepted);
        var updates = await room.CollectPublicationsAsync();
        foreach (var who in new[] { a, b })
        {
            var immediate = updates.First(u => u.Player == who.PlayerId);
            var sent = Check(immediate.Frame, who, 2);
            var draw = Json(sent.Configuration).GetProperty("events")[0];
            Assert.Equal("draw", draw.GetProperty("kind").GetString());
            Assert.Equal(2, draw.GetProperty("count").GetInt32());
            Assert.Equal(who == a, draw.TryGetProperty("card", out var face));
            if (who == a)
            { Assert.Equal("hearts-ace", face.GetString()); }
            var refreshed = Check(await room.SnapshotAsync(who.PlayerId, who.Connection), who, 2);
            Assert.Empty(Json(refreshed.Configuration).GetProperty("events").EnumerateArray());
        }

        foreach (var who in new[] { a, b })
        {
            await room.DisconnectAsync(who.PlayerId, who.Connection);
            var newer = who with { Connection = who.Connection with { ConnectionGeneration = 2, ConnectionId = Guid.NewGuid() } };
            await room.BindAsync(who.PlayerId, newer.Connection);
            var recovered = await room.SynchronizeAsync(who.PlayerId, newer.Connection);
            Check(recovered, newer, 2);
            Assert.Empty(Json(recovered.Configuration).GetProperty("events").EnumerateArray());
        }

        RoomSnapshot Check(RoomFrame frame, PlayerBinding who, int count)
        {
            var wire = WorkerWire.Envelope(_fixture.Route, who.Connection, null, WorkerWire.Snapshot(_fixture.Route, frame));
            var bytes = wire.RoomEnvelope.Message;
            Assert.True(MultiplayerCodec.TryDecode(bytes.Memory, MessageDirection.ServerToClient, out var message, out _));
            var snapshot = message!.RoomSnapshot;
            var hand = Json(snapshot.Observation);
            Assert.Equal(count, hand.GetProperty("count").GetInt32());
            if (who.PlayerId == a.PlayerId)
            { Assert.Equal("hearts-seven", hand.GetProperty("cards")[0].GetString()); }
            else
            {
                Assert.False(hand.TryGetProperty("cards", out _));
                Assert.DoesNotContain("hearts-", System.Text.Encoding.UTF8.GetString(bytes.Span));
            }
            return snapshot;
        }
    }

    [Fact]
    public async Task ManualRoomEndsOnItsOwnTimerWithoutPollingOrInput()
    {
        await using var room = NewRoom(new RoomOptions(ReconnectSeconds: 1));
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
        await room.DisconnectAsync(_fixture.B.PlayerId, _fixture.B.Connection);
        var final = await room.ClosedSummary.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Closed", final.Status);
        Assert.Equal("ReconnectTimeout", final.EndReason);
    }

    [Theory]
    [InlineData("GetRoom")]
    [InlineData("ResumeRoom")]
    public async Task RequestedSnapshotFollowsQueuedEventsAndLeavesLaterTicksForNextDelivery(string request)
    {
        var a = _fixture.A;
        var b = _fixture.B;
        await using var room = new HostedRoom(_fixture.Route, () => new Cards(), new RoomOptions(), () => { });
        await using var directory = Directory(room);
        var delivered = new List<(Guid Id, ClientEnvelope Message)>();
        bool inject = false;
        var delivery = Delivery(room, directory, (id, message) =>
        {
            delivered.Add((id, message));
            if (inject && id == a.Connection.ConnectionId && message.RoomSnapshot.Tick == 1)
            {
                inject = false;
                // 发送上一批事件期间，生产者仍可推进。
                Assert.Equal("Ok", room.SubmitAsync(Input(a, 3, tick: 2)).GetAwaiter().GetResult().Code);
            }
        });
        await JoinDelivery(room, delivery);
        delivered.Clear();
        Assert.Equal("Ok", (await room.SubmitAsync(Input(a, 1))).Code);
        Assert.Equal("Ok", (await room.SubmitAsync(Input(a, 2, tick: 1))).Code);

        inject = true;
        await Read(delivery, a, request, "read");
        Assert.False(inject);
        var first = delivered.Where(d => d.Id == a.Connection.ConnectionId).Select(d => d.Message).ToArray();
        Assert.Equal(new long[] { 1, 2, 2 }, first.Select(m => m.RoomSnapshot.Tick));
        Assert.Equal(new[] { 1, 1, 0 }, first.Select(EventCount));
        Assert.Equal("read", first[^1].RequestId);

        await Read(delivery, a, "GetRoom", "again");
        var own = delivered.Where(d => d.Id == a.Connection.ConnectionId).Select(d => d.Message).ToArray();
        Assert.Equal(new long[] { 1, 2, 3 }, own.Where(m => EventCount(m) != 0).Select(m => m.RoomSnapshot.Tick));
        Assert.Equal(3, own[^1].RoomSnapshot.Tick);
        Assert.Equal("again", own[^1].RequestId);
        var other = delivered.Where(d => d.Id == b.Connection.ConnectionId).Select(d => d.Message);
        Assert.Equal(new long[] { 1, 2, 3 }, other.Where(m => EventCount(m) != 0).Select(m => m.RoomSnapshot.Tick));
        Assert.All(other, m => Assert.DoesNotContain("hearts-", m.RoomSnapshot.Configuration.ToStringUtf8()));
    }

    [Fact]
    public async Task PublishedClosureFollowsPreviouslyQueuedEvents()
    {
        var a = _fixture.A;
        var b = _fixture.B;
        await using var room = new HostedRoom(_fixture.Route, () => new Cards(), new RoomOptions(), () => { });
        await using var directory = Directory(room);
        var delivered = new List<ClientEnvelope>();
        var delivery = Delivery(room, directory, (id, msg) => { if (id == a.Connection.ConnectionId) { delivered.Add(msg); } });
        await JoinDelivery(room, delivery);
        delivered.Clear();
        await room.SubmitAsync(Input(a, 1));
        await room.LeaveAsync(b.PlayerId, b.Connection);
        await room.Completion;
        await delivery.PublishClosedAsync(new ClosedRoom(_fixture.Route, await room.ClosedSummary, new[] { a }));
        Assert.Collection(delivered,
            evt => { Assert.Equal(1, evt.RoomSnapshot.Tick); Assert.Equal(1, EventCount(evt)); },
            closed => Assert.Equal("Closed", closed.RoomStatus.Status));
    }

    private static int EventCount(ClientEnvelope message) => Json(message.RoomSnapshot.Configuration).GetProperty("events").GetArrayLength();

    private RoomDirectory Directory(HostedRoom room) => new(_fixture.Route.ControlEpoch, _fixture.Route.WorkerId,
        _fixture.Route.WorkerBootId, "cards", "1", new string('a', 64), 1, _ => room);

    private RoomDelivery Delivery(HostedRoom room, RoomDirectory directory, Action<Guid, ClientEnvelope> receive,
        Func<ClientEnvelope, bool>? accepted = null)
    {
        bool Send(ServerPeer peer, Guid operation, ServerEnvelope envelope)
        {
            var body = envelope.RoomEnvelope;
            Assert.True(MultiplayerCodec.TryDecode(body.Message.Memory, MessageDirection.ServerToClient, out var message, out _));
            receive(ServerUuid.Read(body.Connection.ConnectionId), message!);
            return accepted?.Invoke(message!) ?? true;
        }
        var lobby = new ServerPeer("lobby", Guid.NewGuid(), ServerRole.Lobby);
        return new RoomDelivery(_fixture.Route, room, Send, directory, new DepartureOutbox(lobby, Send),
            message => RoomInput.FromPayload(message, message.Envelope.RelayCommand.Command));
    }

    private async Task JoinDelivery(HostedRoom room, RoomDelivery delivery)
    {
        foreach (var who in new[] { _fixture.A, _fixture.B })
        {
            await room.AdmitAsync(who.PlayerId);
            await room.BindAsync(who.PlayerId, who.Connection);
            await Read(delivery, who, "ResumeRoom", "initial");
        }
    }

    private async Task Read(RoomDelivery delivery, PlayerBinding who, string type, string id)
    {
        var route = _fixture.Route;
        var worker = new ServerPeer(route.WorkerId, route.WorkerBootId, ServerRole.Game);
        var gateway = new ServerPeer(who.Connection.GatewayId, who.Connection.GatewayBootId, ServerRole.Gateway);
        var request = new ServerEnvelope
        {
            RoomRequest = new RoomRequestBody
            {
                PlayerId = WireUuid.Encode(who.PlayerId),
                Route = route.ToWire(),
                Connection = who.Connection.ToWire(),
                RequestType = type,
                RequestId = id
            }
        };
        byte[] bytes = ServerCodec.Encode(request, Guid.NewGuid(), gateway, worker, route.ControlEpoch, route.ControlEpoch);
        Assert.True(ServerCodec.TryDecode(bytes, new(worker, gateway, route.ControlEpoch), out var message, out _));
        await delivery.DispatchAsync(message!, who.PlayerId, who.Connection, CancellationToken.None);
    }

    private HostedRoom NewRoom(RoomOptions options, int ticks = 0, Clock? clock = null) =>
        new(_fixture.Route, () => new Scores(ticks), options, () => { }, clock);

    private RoomInput Input(PlayerBinding who, long sequence, bool start = false, long tick = 0) =>
        RoomInput.FromPayload(_fixture.Relay(who, sequence, tick, ByteString.CopyFromUtf8("{}")), start ? ByteString.Empty : ByteString.CopyFromUtf8("1"));

    private static JsonElement Json(ByteString data) => JsonData.Parse(data.Memory);

    private static async Task Join(WorkerRoom room, PlayerBinding member)
    {
        await room.AdmitAsync(member.PlayerId);
        await room.BindAsync(member.PlayerId, member.Connection);
        await room.SynchronizeAsync(member.PlayerId, member.Connection);
    }

    [Fact]
    public async Task CatchUpKeepsFractionAndBacklogButExcludesFrozenTime()
    {
        var clock = new Clock();
        await using var room = NewRoom(new RoomOptions(), 60, clock);
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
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

    private sealed class Cards() : Scores(0)
    {
        public override JsonElement ObserveFor(int seat)
        {
            string[] cards = Tick == 0 ? new[] { "hearts-seven" } : new[] { "hearts-seven", "hearts-ace" };
            return seat == 0 ? JsonSerializer.SerializeToElement(new { count = cards.Length, cards }) :
                JsonSerializer.SerializeToElement(new { count = cards.Length });
        }

        public override JsonElement EventsFor(int seat, JsonElement events)
        {
            if (events.GetArrayLength() == 0)
            { return events; }
            return seat == 0 ? JsonSerializer.SerializeToElement(new[] { new { kind = "draw", count = 2, card = "hearts-ace" } }) :
                JsonSerializer.SerializeToElement(new[] { new { kind = "draw", count = 2 } });
        }
    }

    private sealed class FinishedScores(int ticks) : Scores(ticks), IGameCompletion
    {
        public bool IsFinished => true;
    }

    private class Scores(int ticks) : IHostedGame, IPlayerGameView, IPlayerGameInput
    {
        private readonly int[] _scores = new int[8];
        private readonly List<(long Sequence, int Seat)> _pending = new();
        public long Tick { get; private set; }
        public long Submitted { get; private set; }
        public long Processed { get; private set; }
        public int Pending => _pending.Count;
        public ulong RandomState => 1;
        public SimulationTiming Timing { get; } = new(ticks);
        public long SubmitFor(int seat, JsonElement input)
        {
            _pending.Add((++Submitted, seat));
            return Submitted;
        }
        public long Submit(JsonElement input) => throw new InvalidOperationException("必须提供房间认证的席位");
        public virtual JsonElement Advance()
        {
            Tick++;
            foreach (var input in _pending)
            { _scores[input.Seat]++; }
            var frame = JsonSerializer.SerializeToElement(new
            {
                inputs = _pending.Select(p => new { sequence = p.Sequence.ToString(), accepted = true, error = (string?)null }),
                events = _pending.Select(p => p.Seat)
            });
            Processed = Submitted;
            _pending.Clear();
            return frame;
        }
        public virtual JsonElement ObserveFor(int seat) => JsonSerializer.SerializeToElement(new { score = _scores[seat] });
        public virtual JsonElement EventsFor(int seat, JsonElement events) =>
            JsonSerializer.SerializeToElement(events.EnumerateArray().Where(e => e.GetInt32() == seat));
        public JsonElement Observe() => throw new InvalidOperationException("私有观察不可广播");
        public JsonElement CaptureGameState() => throw new InvalidOperationException("存档不可广播");
        public void Dispose() { }
    }
}
