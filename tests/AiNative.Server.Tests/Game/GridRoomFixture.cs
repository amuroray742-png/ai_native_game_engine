using System;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Server;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

internal sealed class GridRoomFixture
{
    internal const string EndTurn = """{"type":"EndTurn"}""";
    internal const string MoveRight = """{"type":"Move","unitId":1,"direction":"Right"}""";
    internal const string Attack = """{"type":"Attack","unitId":1,"targetId":2}""";
    internal readonly RoomRoute Route = new(Guid.NewGuid(), Guid.NewGuid(), "worker", Guid.NewGuid(), Guid.NewGuid());
    internal readonly PlayerBinding A = Player();
    internal readonly PlayerBinding B = Player();

    internal static JsonElement ScenarioConfiguration { get; } = JsonSerializer.Deserialize<JsonElement>("""
        {"width":4,"height":2,"units":[
            {"id":1,"side":"A","position":{"x":0,"y":0},"health":2},
            {"id":2,"side":"B","position":{"x":2,"y":0},"health":2}],
         "obstacles":[],"actionPointsPerTurn":2,"attackDamage":2}
        """);

    internal static GridHost CreateHost(JsonElement configuration) => new GridGameModule().CreatePlay(configuration, 42);

    internal static PlayerBinding Player() => new(Guid.NewGuid(), new ConnectionRoute("gateway", Guid.NewGuid(), Guid.NewGuid(), 1));

    internal async Task Start(WorkerRoom room)
    {
        await room.AdmitAsync(A.PlayerId);
        await room.AdmitAsync(B.PlayerId);
        foreach (PlayerBinding player in new[] { A, B })
        {
            await room.BindAsync(player.PlayerId, player.Connection);
            await room.SynchronizeAsync(player.PlayerId, player.Connection);
        }
    }

    internal GridRoomRequest Request(PlayerBinding player, long sequence, long tick, string command,
        string requestId = "action", RoomRoute? route = null) =>
        Request(player, sequence, tick, GridWireJson.EncodeCommand(JsonSerializer.Deserialize<JsonElement>(command)), requestId, route);

    internal GridRoomRequest Request(PlayerBinding player, long sequence, long tick, ByteString command,
        string requestId = "action", RoomRoute? route = null) =>
        GridRoomRequest.FromRelay(Relay(player, sequence, tick, command, requestId, route));

    internal ServerMessage Relay(PlayerBinding player, long sequence, long tick, ByteString command,
        string requestId = "action", RoomRoute? route = null)
    {
        route ??= Route;
        var link = player.Connection;
        var gateway = new ServerPeer(link.GatewayId, link.GatewayBootId, ServerRole.Gateway);
        var worker = new ServerPeer(route.WorkerId, route.WorkerBootId, ServerRole.Game);
        var relay = new RelayCommandBody
        {
            PlayerId = WireUuid.Encode(player.PlayerId),
            Route = route.ToWire(),
            Connection = link.ToWire(),
            RequestId = requestId,
            RequestSequence = sequence,
            ExpectedTick = tick,
            Command = command
        };
        byte[] frame = ServerCodec.Encode(new ServerEnvelope { RelayCommand = relay }, Guid.NewGuid(), gateway, worker, route.ControlEpoch, route.ControlEpoch);
        Assert.True(ServerCodec.TryDecode(frame, new(worker, gateway, route.ControlEpoch), out var message, out _));
        return message!;
    }
}
