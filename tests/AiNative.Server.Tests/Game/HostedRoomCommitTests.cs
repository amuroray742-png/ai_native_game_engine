using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed partial class HostedRoomTests
{
    [Fact]
    public async Task HostStartIncludesItsNewReceiptInTheReconnectBudget()
    {
        var game = new OpeningScores();
        var host = _fixture.A;
        await using var room = new HostedRoom(_fixture.Route, () => game, new RoomOptions(StartMode: "host"), () => { });
        await Join(room, host);
        await Join(room, _fixture.B);
        var waiting = await room.SnapshotAsync(host.PlayerId);
        var opening = waiting with
        {
            Status = "Running",
            Tick = 0,
            Revision = waiting.Revision + 1,
            Observation = ByteString.CopyFromUtf8(game.ObserveFor(0).GetRawText())
        };
        // 只有包含本次开局回执才会超限。
        WorkerWire.Encode(new string('a', 64), WorkerWire.Snapshot(_fixture.Route, opening));
        var failure = await Assert.ThrowsAsync<RoomAdmissionException>(() => room.SubmitAsync(Input(host, 1, start: true)));
        Assert.Equal("OutcomeUnknown", failure.Code);
        await room.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        var closed = room.ClosedMembers[host.PlayerId].Snapshot;
        Assert.Equal("Faulted", closed.Status);
        Assert.Equal("ResultEncodingFailed", closed.EndReason);
        Assert.Null(closed.Tick);
        Assert.Null(closed.LastCommandResult);
        Assert.Equal(waiting.Observation, closed.Observation);
    }

    private sealed class OpeningScores() : Scores(0)
    {
        public override JsonElement ObserveFor(int seat) =>
            seat == 0 ? JsonSerializer.SerializeToElement(new string('x', 65270)) : base.ObserveFor(seat);
    }

    [Theory]
    [InlineData("observe")]
    [InlineData("events")]
    [InlineData("receipt")]
    [InlineData("oversize")]
    [InlineData("query-limit")]
    public async Task FailedSecondSeatKeepsBothPrivateViewsAndReceiptsAtLastCommittedTick(string failure)
    {
        var clock = new Clock();
        var game = new FaultingScores(failure);
        await using var room = new HostedRoom(_fixture.Route, () => game, new RoomOptions(), () => { }, clock);
        await using var directory = Directory(room);
        var sent = new List<(Guid Connection, ClientEnvelope Message)>();
        var delivery = Delivery(room, directory, (id, message) => sent.Add((id, message)));
        await JoinDelivery(room, delivery);
        var a = _fixture.A;
        var b = _fixture.B;
        var first = room.SubmitAsync(Input(a, 1));
        await room.SnapshotAsync(a.PlayerId);
        clock.Milliseconds = 50;
        await room.CheckTimeoutsAsync();
        Assert.True((await first).Consumed);
        await room.CollectPublicationsAsync();
        var previous = new[] { await room.SnapshotAsync(a.PlayerId), await room.SnapshotAsync(b.PlayerId) };
        Assert.NotEqual(previous[0].Observation, previous[1].Observation);
        sent.Clear();

        var left = room.SubmitAsync(Input(a, 2, tick: 1));
        var duplicate = room.SubmitAsync(Input(a, 2, tick: 1));
        var right = room.SubmitAsync(Input(b, 1, tick: 1));
        await room.SnapshotAsync(b.PlayerId);
        clock.Milliseconds = 100;
        var error = await Assert.ThrowsAsync<RoomAdmissionException>(() => room.CheckTimeoutsAsync());
        Assert.Equal("OutcomeUnknown", error.Code);
        await room.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        var summary = await room.ClosedSummary;
        Assert.Equal("Faulted", summary.Status);
        string reason = failure is "oversize" or "query-limit" ? "ResultEncodingFailed" : "SimulationFaulted";
        Assert.Equal(reason, summary.EndReason);
        Assert.Equal(1, summary.Tick);
        Assert.Equal(previous[0].Revision + 1, summary.Revision);
        Assert.Empty(room.FinalEvents);
        foreach (var pending in new[] { left, duplicate, right })
        {
            var unknown = await Assert.ThrowsAsync<RoomAdmissionException>(() => pending);
            Assert.Equal("OutcomeUnknown", unknown.Code);
        }
        await delivery.PublishClosedAsync(new ClosedRoom(_fixture.Route, summary, [a, b]));
        foreach (var player in new[] { a, b })
        {
            RoomFrame closed = room.ClosedMembers[player.PlayerId].Snapshot;
            var before = previous[closed.Seat!.Value];
            Assert.Equal(before.Tick, closed.Tick);
            Assert.Equal(before.Observation, closed.Observation);
            Assert.Equal(before.LastCommandResult, closed.LastCommandResult);
            Assert.Equal(before.LastRequestSequence, closed.LastRequestSequence);
            var status = Assert.Single(sent, s => s.Connection == player.Connection.ConnectionId);
            Assert.Equal("Faulted", status.Message.RoomStatus.Status);
        }
        Assert.Equal("RoomLost", (await room.SubmitAsync(Input(b, 1))).Code);
        Assert.Equal(2, game.Tick);
    }

    [Fact]
    public async Task QueuedDisconnectCannotReopenFaultedRoomOrReplaceItsFinalRevision()
    {
        var clock = new Clock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var game = new FaultingScores("observe", () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        });
        await using var room = new HostedRoom(_fixture.Route, () => game, new RoomOptions(), () => { }, clock);
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
        clock.Milliseconds = 50;
        var before = await room.CheckTimeoutsAsync();
        clock.Milliseconds = 100;
        var failing = room.CheckTimeoutsAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = room.DisconnectAsync(_fixture.A.PlayerId, _fixture.A.Connection);
        release.Set();

        Assert.Equal("OutcomeUnknown", (await Assert.ThrowsAsync<RoomAdmissionException>(() => failing)).Code);
        Assert.Equal("RoomLost", (await Assert.ThrowsAsync<RoomAdmissionException>(() => queued)).Code);
        var closed = await room.ClosedSummary;
        Assert.Equal("Faulted", closed.Status);
        Assert.Equal("SimulationFaulted", closed.EndReason);
        Assert.Equal(before.Revision + 1, closed.Revision);
        Assert.Equal(before.Tick, closed.Tick);
        Assert.Equal(2, game.Tick);
    }

    [Fact]
    public async Task BothRequestErrorsReachDeliveryBeforeFaultStatus()
    {
        var clock = new Clock();
        await using var room = new HostedRoom(_fixture.Route, () => new FaultingScores("observe"),
            new RoomOptions(), () => { }, clock);
        await using var directory = Directory(room);
        var sent = new System.Collections.Concurrent.ConcurrentQueue<(Guid Connection, ClientEnvelope Message)>();
        var delivery = Delivery(room, directory, (id, message) => sent.Enqueue((id, message)));
        await JoinDelivery(room, delivery);
        clock.Milliseconds = 50;
        await room.CheckTimeoutsAsync();
        sent.Clear();
        var players = new[] { _fixture.A, _fixture.B };
        var commands = players.Select(player => delivery.DispatchAsync(
            _fixture.Relay(player, 1, 1, ByteString.CopyFromUtf8("1"), "pending"),
            player.PlayerId, player.Connection, CancellationToken.None)).ToArray();
        await room.SnapshotAsync(_fixture.A.PlayerId);
        clock.Milliseconds = 100;
        await Assert.ThrowsAsync<RoomAdmissionException>(() => room.CheckTimeoutsAsync());
        var closing = delivery.PublishClosedAsync(new ClosedRoom(_fixture.Route, await room.ClosedSummary, players));
        await Task.WhenAll(commands.Append(closing)).WaitAsync(TimeSpan.FromSeconds(3));
        foreach (var player in players)
        {
            var messages = sent.Where(m => m.Connection == player.Connection.ConnectionId).Select(m => m.Message);
            Assert.Collection(messages, error =>
            {
                Assert.Equal("pending", error.RequestId);
                Assert.Equal("OutcomeUnknown", error.Error.Code);
            }, final => Assert.Equal("Faulted", final.RoomStatus.Status));
        }
    }

    [Fact]
    public async Task RuleRejectionIsConsumedAndCachedWithoutReplayingTheCommand()
    {
        var game = new RejectedScore();
        await using var room = new HostedRoom(_fixture.Route, () => game, new RoomOptions(), () => { });
        await Join(room, _fixture.A);
        await Join(room, _fixture.B);
        var request = Input(_fixture.A, 1);
        var rejected = await room.SubmitAsync(request);
        Assert.Equal("RuleRejected", rejected.Code);
        Assert.True(rejected.Consumed);
        Assert.False(rejected.Accepted);
        Assert.Equal("NotYourTurn", rejected.RuleError);
        Assert.Equal(rejected, await room.SubmitAsync(request));
        Assert.Equal(1, game.Tick);
        Assert.Equal(1, (await room.SnapshotAsync(_fixture.A.PlayerId)).LastRequestSequence);
    }

    [Fact]
    public async Task LostDeliveryThenReconnectReplaysReceiptWithoutAdvancingOrResendingEvents()
    {
        var game = new Scores(0);
        await using var room = new HostedRoom(_fixture.Route, () => game, new RoomOptions(), () => { });
        await using var directory = Directory(room);
        var sent = new List<ClientEnvelope>();
        var delivery = Delivery(room, directory, (_, message) => sent.Add(message),
            message => message.CommandResult == null || message.RequestId != "lost");
        await JoinDelivery(room, delivery);
        var a = _fixture.A;
        var body = ByteString.CopyFromUtf8("1");
        var request = _fixture.Relay(a, 1, 0, body, "lost");
        await delivery.DispatchAsync(request, a.PlayerId, a.Connection, CancellationToken.None);
        var lost = Assert.Single(sent, e => e.CommandResult != null).CommandResult;
        Assert.True(lost.Consumed);
        var next = a with { Connection = a.Connection with { ConnectionId = Guid.NewGuid(), ConnectionGeneration = 2 } };
        await room.BindAsync(a.PlayerId, next.Connection);
        await Read(delivery, next, "ResumeRoom", "resume");
        Assert.Equal(1, (await room.SnapshotAsync(a.PlayerId)).LastRequestSequence);
        sent.Clear();
        var retry = _fixture.Relay(next, 1, 0, body, "retry");
        await delivery.DispatchAsync(retry, next.PlayerId, next.Connection, CancellationToken.None);
        var replayed = Assert.Single(sent);
        Assert.Equal("retry", replayed.RequestId);
        Assert.Equal(lost, replayed.CommandResult);
        Assert.Equal(1, game.Tick);
        Assert.Equal(1, game.Processed);
        Assert.All(await room.CollectPublicationsAsync(), f =>
            Assert.Empty(Json(f.Frame.Configuration).GetProperty("events").EnumerateArray()));
    }

    [Fact]
    public async Task CachedLeaveAndClosedRosterCannotBeEditedThroughReturnedList()
    {
        await using var room = NewRoom(new RoomOptions());
        var a = _fixture.A;
        await Join(room, a);
        await Join(room, _fixture.B);
        var left = await room.LeaveAsync(a.PlayerId, a.Connection);
        await room.Completion;
        foreach (var frame in new[] { left, await room.ClosedSummary, room.ClosedMembers[a.PlayerId].Snapshot })
        {
            var members = Assert.IsAssignableFrom<IList<RoomMember>>(frame.Players);
            Assert.Throws<NotSupportedException>(() => members[0] = new RoomMember(Guid.Empty, 7, false));
        }
        Assert.Equal(_fixture.B.PlayerId, Assert.Single(room.ClosedMembers[a.PlayerId].Leave!.Reply.Players).PlayerId);
    }

    private sealed class RejectedScore() : Scores(0)
    {
        public override JsonElement Advance()
        {
            base.Advance();
            return JsonSerializer.SerializeToElement(new
            {
                inputs = new[] { new { sequence = "1", accepted = false, error = "NotYourTurn" } },
                events = Array.Empty<int>()
            });
        }
    }

    private sealed class FaultingScores(string failure, Action? beforeFault = null) : Scores(20)
    {
        public override JsonElement ObserveFor(int seat)
        {
            if (Tick == 2 && seat == 1 && failure == "observe")
            {
                beforeFault?.Invoke();
                throw new InvalidOperationException("Second seat projection failed");
            }
            if (Tick == 2 && seat == 1 && failure == "query-limit")
            {
                return JsonSerializer.SerializeToElement(new string('x', 65270));
            }
            return base.ObserveFor(seat);
        }

        public override JsonElement EventsFor(int seat, JsonElement events)
        {
            if (Tick == 2 && seat == 1)
            {
                if (failure == "events")
                {
                    return JsonSerializer.SerializeToElement(42);
                }
                if (failure == "oversize")
                {
                    return JsonSerializer.SerializeToElement(new[] { new string('x', 65536) });
                }
            }
            return base.EventsFor(seat, events);
        }

        public override JsonElement Advance()
        {
            var frame = base.Advance();
            return Tick == 2 && failure == "receipt"
                ? JsonSerializer.SerializeToElement(new { inputs = new[] { frame.GetProperty("inputs")[0] }, events = frame.GetProperty("events") })
                : frame;
        }
    }
}
