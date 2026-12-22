using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Server;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;
using static AiNative.Server.Tests.Game.GridRoomFixture;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomCommandTests
{
    private readonly GridRoomFixture _match = new();

    [Fact]
    public void ReceiptCannotBeConstructedOrRewrittenWithContradictoryFlags()
    {
        var type = typeof(RoomCommandReply);
        Assert.Empty(type.GetConstructors());
        Assert.All(type.GetProperties(), property => Assert.False(property.SetMethod is { IsPublic: true }, property.Name));
    }

    [Fact]
    public void SettlementRejectsContradictoryRuleResultsAndSuccessAsRejection()
    {
        var request = _match.Request(_match.A, 1, 0, MoveRight);
        Assert.Throws<ArgumentException>(() => RoomCommandReply.Rejected(request, "Ok", consumed: false, tick: null, revision: 0));
        Assert.Throws<ArgumentException>(() => RoomCommandReply.Settled(request, inputSequence: 1, tick: 1,
            accepted: true, ruleError: "Blocked", revision: 3));
        Assert.Throws<ArgumentException>(() => RoomCommandReply.Settled(request, inputSequence: 1, tick: 1,
            accepted: false, ruleError: null, revision: 3));
        Assert.Throws<ArgumentException>(() => RoomCommandReply.Settled(request, inputSequence: 1, tick: 1,
            accepted: false, ruleError: " ", revision: 3));
        Assert.Throws<ArgumentException>(() => RoomCommandReply.Realtime(request, inputSequence: null, tick: 1,
            error: "Ok", revision: 3));
    }

    [Fact]
    public void TurnReceiptOwnsAnAllOrNothingFrameAndReplayCannotRebroadcastIt()
    {
        var request = _match.Request(_match.A, 1, 0, MoveRight);
        RoomCommandReply Make(ByteString events, ByteString observation, string? outcome) =>
            RoomCommandReply.Turn(request, inputSequence: 1, tick: 1, ruleError: null, revision: 4,
                events: events, observation: observation, actorSeat: 0, endReason: outcome);
        Assert.Throws<ArgumentNullException>(() => Make(null!, ByteString.Empty, null));
        Assert.Throws<ArgumentNullException>(() => Make(ByteString.Empty, null!, null));
        Assert.Throws<ArgumentException>(() => Make(ByteString.Empty, ByteString.Empty, " "));
        Assert.Throws<ArgumentException>(() => Make(ByteString.Empty, ByteString.Empty, "RoomLost"));
        Assert.Throws<ArgumentOutOfRangeException>(() => RoomCommandReply.Turn(request, inputSequence: 1,
            tick: 1, ruleError: null, revision: 4, events: ByteString.Empty, observation: ByteString.Empty,
            actorSeat: 2, endReason: null));
        var result = Make(ByteString.Empty, ByteString.Empty, "GameWon");
        Assert.Equal("Finished", result.Status);
        var copy = result.Replay("retry");
        Assert.True(copy.Consumed);
        Assert.True(copy.Accepted);
        Assert.Equal("retry", copy.RequestId);
        Assert.Null(copy.Events);
        Assert.Null(copy.Observation);
        Assert.Null(copy.ActorSeat);
        Assert.Null(copy.Status);
        Assert.Null(copy.EndReason);
        Assert.NotNull(result.Observation);
    }

    [Fact]
    public async Task WireMoveAndAttackAdvanceOnceAndReturnAuthoritativeEvents()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost);
        await _match.Start(room);
        var before = await room.SnapshotAsync(_match.A.PlayerId);
        var request = _match.Request(_match.A, 1, 0, MoveRight);
        var canonical = JsonSerializer.SerializeToElement(new
        {
            match = new { controlEpoch = _match.Route.ControlEpoch, roomId = _match.Route.RoomId },
            expectedTick = "0",
            command = JsonSerializer.Deserialize<JsonElement>(MoveRight)
        });
        Assert.Equal(JsonData.Hash(canonical), request.Digest);
        var moved = await room.SubmitAsync(request);
        Assert.Equal("Ok", moved.Code);
        Assert.True(moved.Accepted);
        Assert.True(moved.Consumed);
        Assert.Equal(1L, moved.Tick);
        Assert.Equal(1L, moved.InputSequence);
        Assert.Equal(before.Revision + 1, moved.Revision);
        Assert.Equal("UnitMoved", GridWireJson.DecodeEvents(moved.Events!)[0].GetProperty("type").GetString());

        var replay = await room.SubmitAsync(_match.Request(_match.A, 1, 0,
            """{ "direction":"R\u0069ght", "unitId":1, "type":"Move" }""", "retry"));
        Assert.Equal("Ok", replay.Code);
        Assert.Equal("retry", replay.RequestId);
        Assert.Equal(moved.Revision, replay.Revision);
        Assert.Equal(moved.InputSequence, replay.InputSequence);
        Assert.Null(replay.Events);
        var state = await room.SnapshotAsync(_match.A.PlayerId);
        Assert.Equal(1, GridWireJson.DecodeObservation(state.Observation!).GetProperty("units")[0].GetProperty("x").GetInt32());
        Assert.Equal(1, GridWireJson.DecodeObservation(state.Observation!).GetProperty("actionPoints").GetInt32());

        var won = await room.SubmitAsync(_match.Request(_match.A, 2, 1, Attack));
        Assert.Equal("Ok", won.Code);
        Assert.Equal(2L, won.Tick);
        Assert.Equal("UnitDamaged", GridWireJson.DecodeEvents(won.Events!)[0].GetProperty("type").GetString());
        Assert.Equal("GameEnded", GridWireJson.DecodeEvents(won.Events!)[1].GetProperty("type").GetString());
        var finished = await room.SnapshotAsync(_match.B.PlayerId);
        Assert.Equal("Finished", finished.Status);
        Assert.Equal("GameWon", finished.EndReason);
        Assert.Equal("A", GridWireJson.DecodeObservation(finished.Observation!).GetProperty("winner").GetString());
    }

    [Fact]
    public async Task UnknownEndTurnFieldReturnsAClientErrorWithoutConsumingTheSequence()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost);
        await _match.Start(room);
        var route = _match.Route;
        await using var directory = new RoomDirectory(route.ControlEpoch, route.WorkerId, route.WorkerBootId,
            "grid-game", "1", new string('a', 64), 1, _ => room);
        ClientEnvelope? delivered = null;
        bool Send(ServerPeer peer, Guid operation, ServerEnvelope envelope)
        {
            Assert.True(MultiplayerCodec.TryDecode(envelope.RoomEnvelope.Message.Memory, MessageDirection.ServerToClient,
                out delivered, out _));
            return true;
        }
        var delivery = new RoomDelivery(route, room, Send, directory,
            new DepartureOutbox(new ServerPeer("lobby", Guid.NewGuid(), ServerRole.Lobby), Send), GridRoomRequest.FromRelay);
        var malformed = _match.Relay(_match.A, 1, 0, ByteString.CopyFrom(Convert.FromHexString("1A020801")));
        await delivery.DispatchAsync(malformed, _match.A.PlayerId, _match.A.Connection, CancellationToken.None);
        Assert.Equal("InvalidMessage", delivered!.Error.Code);
        Assert.Equal("action", delivered.RequestId);
        var before = await room.SnapshotAsync(_match.A.PlayerId);
        Assert.Equal(0L, before.LastRequestSequence);
        Assert.Equal(0L, before.Tick);
        var valid = _match.Relay(_match.A, 1, 0, GridWire.EncodeCommand(new AiNative.GridGame.EndTurn(AiNative.GridGame.Side.A)));
        await delivery.DispatchAsync(valid, _match.A.PlayerId, _match.A.Connection, CancellationToken.None);
        Assert.Equal("Ok", delivered.CommandResult.Code);
        Assert.Equal(1L, delivered.CommandResult.Tick);
    }

    [Theory]
    [InlineData("""{"type":"Move","unitId":1,"direction":"up"}""")]
    [InlineData("""{"type":"Move","unitId":1,"direction":"0"}""")]
    public async Task InvalidIntentIsCachedWithItsOriginalBody(string malformed)
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost);
        await _match.Start(room);
        var rejected = await room.SubmitAsync(_match.Request(_match.A, 1, 0, malformed));
        Assert.Equal("InvalidCommand", rejected.Code);
        Assert.True(rejected.Consumed);
        Assert.Equal(0L, rejected.Tick);
        Assert.Null(rejected.InputSequence);
        var duplicate = await room.SubmitAsync(_match.Request(_match.A, 1, 0, malformed, "retry"));
        Assert.Equal("retry", duplicate.RequestId);
        Assert.Equal("InvalidCommand", duplicate.Code);
        Assert.Equal(rejected.Revision, duplicate.Revision);

        var conflict = await room.SubmitAsync(_match.Request(_match.A, 1, 0, """{"type":"Move","unitId":1,"direction":"Other"}"""));
        Assert.Equal("SequenceConflict", conflict.Code);
        Assert.False(conflict.Consumed);
        var state = await room.SnapshotAsync(_match.A.PlayerId);
        Assert.Equal("WaitingForReconnect", state.Status);
        Assert.Equal(1L, state.LastRequestSequence);
        Assert.Equal("InvalidCommand", state.LastCommandResult!.Code);
        Assert.Equal(0L, state.Tick);
    }

    [Fact]
    public async Task RebindRequiresCurrentRouteBeforeReplayAndPreservesCachedResult()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost);
        await _match.Start(room);
        var first = _match.Request(_match.A, 1, 0, EndTurn);
        var original = await room.SubmitAsync(first);
        var staleRoom = _match.Route with { RoomIncarnation = Guid.NewGuid() };
        Assert.Equal("StaleRoute", (await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn, route: staleRoom))).Code);
        var next = new PlayerBinding(_match.A.PlayerId, new ConnectionRoute("gateway-2", Guid.NewGuid(), Guid.NewGuid(), 2));
        await room.BindAsync(next.PlayerId, next.Connection);
        await room.SynchronizeAsync(next.PlayerId, next.Connection);
        Assert.Equal("StaleConnection", (await room.SubmitAsync(first)).Code);
        var unauthorized = await room.SubmitAsync(_match.Request(Player(), 1, 0, EndTurn));
        Assert.False(unauthorized.Consumed);
        Assert.Equal("NotRoomMember", unauthorized.Code);
        var replay = await room.SubmitAsync(_match.Request(next, 1, 0, EndTurn, "new-gateway"));
        Assert.Equal("Ok", replay.Code);
        Assert.Equal("new-gateway", replay.RequestId);
        Assert.Equal(original.Revision, replay.Revision);
        Assert.Equal(original.InputSequence, replay.InputSequence);
        Assert.Null(replay.Events);
        Assert.Equal(1L, (await room.SnapshotAsync(next.PlayerId)).Tick);
    }

    [Fact]
    public async Task EachSeatConsumesItsOwnSequenceAndRulesRejectOutOfTurnAtNextTick()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost);
        await _match.Start(room);
        var zero = await room.SubmitAsync(_match.Request(_match.B, 0, 0, EndTurn));
        Assert.Equal("SequenceTooOld", zero.Code);
        Assert.False(zero.Consumed);
        var gap = await room.SubmitAsync(_match.Request(_match.B, 2, 0, EndTurn));
        Assert.Equal("SequenceGap", gap.Code);
        Assert.False(gap.Consumed);
        var rejected = await room.SubmitAsync(_match.Request(_match.B, 1, 0, EndTurn));
        Assert.Equal("RuleRejected", rejected.Code);
        Assert.Equal("NotYourTurn", rejected.RuleError);
        Assert.False(rejected.Accepted);
        Assert.True(rejected.Consumed);
        Assert.Equal(1L, rejected.Tick);
        Assert.Equal(1L, rejected.InputSequence);
        var stale = await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn));
        Assert.Equal("StaleTick", stale.Code);
        Assert.True(stale.Consumed);
        Assert.Null(stale.InputSequence);
        var staleRetry = await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn, "retry-stale"));
        Assert.Equal("StaleTick", staleRetry.Code);
        Assert.Equal("retry-stale", staleRetry.RequestId);
        Assert.Equal(stale.Revision, staleRetry.Revision);
        var a = await room.SubmitAsync(_match.Request(_match.A, 2, 1, EndTurn));
        Assert.Equal("Ok", a.Code);
        Assert.Equal(2L, a.Tick);
        var old = await room.SubmitAsync(_match.Request(_match.A, 1, 0, EndTurn));
        Assert.Equal("SequenceTooOld", old.Code);
        Assert.False(old.Consumed);
        var replayB = await room.SubmitAsync(_match.Request(_match.B, 1, 0, EndTurn, "delayed"));
        Assert.Equal("RuleRejected", replayB.Code);
        Assert.Equal(rejected.Revision, replayB.Revision);
        Assert.Equal("NotYourTurn", replayB.RuleError);
        Assert.Equal(1L, replayB.Tick);
        var b = await room.SubmitAsync(_match.Request(_match.B, 2, 2, EndTurn));
        Assert.Equal("Ok", b.Code);
        Assert.Equal(3L, b.Tick);
        Assert.Equal(3L, b.InputSequence);
    }

    [Fact]
    public async Task ConcurrentRetriesProduceOneUpdateAndExpectedTickAloneCanConflict()
    {
        await using var room = new GridGameRoom(_match.Route, ScenarioConfiguration, CreateHost);
        await _match.Start(room);
        var request = _match.Request(_match.A, 1, 0, EndTurn);
        var retry = _match.Request(_match.A, 1, 0, EndTurn, "retry");
        RoomCommandReply[] replies = await Task.WhenAll(room.SubmitAsync(request), room.SubmitAsync(retry));
        Assert.All(replies, reply => Assert.Equal("Ok", reply.Code));
        Assert.Single(replies, reply => reply.Events != null);
        Assert.Equal(replies[0].Revision, replies[1].Revision);
        Assert.Equal(replies[0].InputSequence, replies[1].InputSequence);
        var conflict = await room.SubmitAsync(_match.Request(_match.A, 1, 1, EndTurn));
        Assert.Equal("SequenceConflict", conflict.Code);
        Assert.False(conflict.Consumed);
        Assert.Equal(1L, (await room.SnapshotAsync(_match.A.PlayerId)).Tick);
    }
}
