using System;
using System.Globalization;
using System.Text.Json;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.GridGame.Server;

/// <summary>Worker 出站 v1 JSON。计数是十进制字符串，席位是 JSON 整数。</summary>
internal static class GridWorkerWire
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static JsonElement Payload(object value) => JsonSerializer.SerializeToElement(value, Options);

    private static string? Counter(long? value) => value?.ToString(CultureInfo.InvariantCulture);

    internal static object Match(RoomRoute route) => new { route.ControlEpoch, route.RoomId };

    internal static object Connection(ConnectionRoute route) => new
    {
        route.GatewayId,
        route.GatewayBootId,
        route.ConnectionId,
        connectionGeneration = Counter(route.ConnectionGeneration)
    };

    internal static JsonElement Envelope(RoomRoute route, ConnectionRoute target, string type, string? requestId, object payload) =>
        Payload(new { route, connection = Connection(target), message = new { protocolVersion = 1, type, requestId, payload } });

    internal static void SendError(SendWorkerMessage send, ServerMessage message, RoomRoute route, ConnectionRoute target, string code)
    {
        string id = message.Payload.GetProperty("requestId").GetString()!;
        try
        {
            send(message.Source, "RoomEnvelope", message.OperationId, Envelope(route, target, "Error", id,
                new { match = Match(route), code }));
        }
        catch (ArgumentException)
        {
            // 连最小错误信封也无法交付时，调用方通过超时重同步，其他房间继续使用这条链路。
        }
    }

    internal static object CommandResult(RoomRoute route, GridRoomReply result) => new
    {
        match = Match(route),
        requestSequence = Counter(result.RequestSequence),
        result.Consumed,
        result.Code,
        inputSequence = Counter(result.InputSequence),
        tick = Counter(result.Tick),
        accepted = result.Accepted == true,
        revision = Counter(result.Revision),
        result.RuleError
    };

    internal static object StateUpdate(RoomRoute route, GridRoomReply result) => new
    {
        match = Match(route),
        revision = Counter(result.Revision),
        result.Status,
        tick = Counter(result.Tick),
        inputSequence = Counter(result.InputSequence),
        result.ActorSeat,
        requestSequence = Counter(result.RequestSequence),
        result.Accepted,
        result.RuleError,
        result.Events,
        result.Observation,
        result.EndReason
    };

    internal static object Snapshot(RoomRoute route, GridRoomSnapshot snapshot) => new
    {
        match = Match(route),
        revision = Counter(snapshot.Revision),
        snapshot.Status,
        snapshot.Seat,
        snapshot.Players,
        snapshot.Configuration,
        tick = Counter(snapshot.Tick),
        snapshot.Observation,
        lastRequestSequence = Counter(snapshot.LastRequestSequence),
        snapshot.EndReason,
        lastCommandResult = snapshot.LastCommandResult == null ? null : CommandResult(route, snapshot.LastCommandResult)
    };

    internal static object Status(RoomRoute route, GridRoomSnapshot snapshot) => new
    {
        match = Match(route),
        revision = Counter(snapshot.Revision),
        snapshot.Status,
        snapshot.Players,
        snapshot.EndReason
    };
}
