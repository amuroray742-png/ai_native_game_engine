using System;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.Server.Protocol.Messages;

public static class ServerUuid
{
    public static Guid Read(ByteString value) => WireUuid.TryDecode(value, out var result)
        ? result : throw new ArgumentException("无效 UUID。", nameof(value));
}

public sealed record RoomRoute(Guid ControlEpoch, Guid RoomId, string WorkerId, Guid WorkerBootId, Guid RoomIncarnation)
{
    public static RoomRoute Read(Room room) => new(ServerUuid.Read(room.ControlEpoch), ServerUuid.Read(room.RoomId),
        room.WorkerId, ServerUuid.Read(room.WorkerBootId), ServerUuid.Read(room.RoomIncarnation));

    public Room ToWire() => new()
    {
        ControlEpoch = WireUuid.Encode(ControlEpoch),
        RoomId = WireUuid.Encode(RoomId),
        WorkerId = WorkerId,
        WorkerBootId = WireUuid.Encode(WorkerBootId),
        RoomIncarnation = WireUuid.Encode(RoomIncarnation)
    };

    public Match ToMatch() => new() { ControlEpoch = WireUuid.Encode(ControlEpoch), RoomId = WireUuid.Encode(RoomId) };
}

public sealed record ConnectionRoute(string GatewayId, Guid GatewayBootId, Guid ConnectionId, long ConnectionGeneration)
{
    public static ConnectionRoute Read(Connection value) => new(value.GatewayId, ServerUuid.Read(value.GatewayBootId),
        ServerUuid.Read(value.ConnectionId), value.ConnectionGeneration);

    public Connection ToWire() => new()
    {
        GatewayId = GatewayId,
        GatewayBootId = WireUuid.Encode(GatewayBootId),
        ConnectionId = WireUuid.Encode(ConnectionId),
        ConnectionGeneration = ConnectionGeneration
    };
}

public sealed record PlayerBinding(Guid PlayerId, ConnectionRoute Connection);
