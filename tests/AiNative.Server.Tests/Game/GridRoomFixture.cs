using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Server;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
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

    internal async Task Start(GridGameRoom room)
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
        string requestId = "action", RoomRoute? route = null, bool uppercaseMatch = false)
    {
        route ??= Route;
        ConnectionRoute link = player.Connection;
        var gateway = new ServerPeer(link.GatewayId, link.GatewayBootId, ServerRole.Gateway);
        var worker = new ServerPeer(route.WorkerId, route.WorkerBootId, ServerRole.Game);
        var payload = new
        {
            playerId = player.PlayerId,
            route = new
            {
                controlEpoch = FormatId(route.ControlEpoch),
                roomId = FormatId(route.RoomId),
                workerId = route.WorkerId,
                workerBootId = route.WorkerBootId,
                roomIncarnation = route.RoomIncarnation
            },
            connection = new
            {
                gatewayId = link.GatewayId,
                gatewayBootId = link.GatewayBootId,
                connectionId = link.ConnectionId,
                connectionGeneration = link.ConnectionGeneration.ToString(CultureInfo.InvariantCulture)
            },
            requestId,
            requestSequence = sequence.ToString(CultureInfo.InvariantCulture),
            expectedTick = tick.ToString(CultureInfo.InvariantCulture),
            command = JsonSerializer.Deserialize<JsonElement>(command)
        };
        byte[] frame = ServerCodec.Encode("RelayCommand", Guid.NewGuid(), gateway, worker, route.ControlEpoch,
            JsonSerializer.SerializeToElement(payload), route.ControlEpoch);
        Assert.True(ServerCodec.TryDecode(frame, new ServerReceiveContext(worker, gateway, route.ControlEpoch), out var message, out _));
        return GridRoomRequest.FromRelay(message!);

        string FormatId(Guid id) => uppercaseMatch ? id.ToString("D").ToUpperInvariant() : id.ToString("D");
    }
}
