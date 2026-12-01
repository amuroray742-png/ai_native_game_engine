using System;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Server.Protocol.Messages;

namespace AiNative.GridGame.Server;

/// <summary>已通过中继信封校验的不可变请求。房间根据当前席位赋予操作阵营。</summary>
public sealed class GridRoomRequest
{
    private readonly Intent? _intent;

    private GridRoomRequest(JsonElement payload, Guid operationId)
    {
        JsonElement route = payload.GetProperty("route");
        JsonElement command = payload.GetProperty("command");
        JsonElement expectedTick = payload.GetProperty("expectedTick");
        OperationId = operationId;
        Route = RoomRoute.Read(route);
        Connection = ConnectionRoute.Read(payload.GetProperty("connection"));
        PlayerId = payload.GetProperty("playerId").GetGuid();
        RequestId = payload.GetProperty("requestId").GetString()!;
        RequestSequence = ProtocolJson.Int64(payload.GetProperty("requestSequence"), "$.payload.requestSequence");
        ExpectedTick = ProtocolJson.Int64(expectedTick, "$.payload.expectedTick");
        Digest = JsonData.Hash(JsonSerializer.SerializeToElement(new
        {
            match = new { controlEpoch = Route.ControlEpoch, roomId = Route.RoomId },
            expectedTick,
            command
        }));
        _intent = DecodeIntent(command);
    }

    public Guid OperationId { get; }
    public RoomRoute Route { get; }
    public ConnectionRoute Connection { get; }
    public Guid PlayerId { get; }
    public string RequestId { get; }
    public long RequestSequence { get; }
    public long ExpectedTick { get; }
    public string Digest { get; }

    // 固定预算覆盖请求、路由、意图及字符串对象头，另计保留的 UTF-16 内容。
    public int RetainedBytes => 512 + sizeof(char) *
        (Route.WorkerId.Length + Connection.GatewayId.Length + RequestId.Length + Digest.Length);

    public static GridRoomRequest FromRelay(ServerMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Type != "RelayCommand")
        {
            throw new ArgumentException("需要已校验的 RelayCommand 消息。", nameof(message));
        }
        return new GridRoomRequest(message.Payload, message.OperationId);
    }

    public GridCommand? Prepare(Side side) => _intent?.Prepare(side);

    private abstract record Intent
    {
        public abstract GridCommand Prepare(Side side);
    }

    private sealed record MoveIntent(int UnitId, MoveDirection Direction) : Intent
    {
        public override GridCommand Prepare(Side side) => new Move(side, UnitId, Direction);
    }

    private sealed record AttackIntent(int UnitId, int TargetId) : Intent
    {
        public override GridCommand Prepare(Side side) => new Attack(side, UnitId, TargetId);
    }

    private sealed record EndTurnIntent : Intent
    {
        public override GridCommand Prepare(Side side) => new EndTurn(side);
    }

    private static Intent? DecodeIntent(JsonElement command)
    {
        const string path = "$.payload.command";
        if (!command.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        try
        {
            switch (type.GetString())
            {
                case "Move":
                    ProtocolJson.Object(command, path, "type", "unitId", "direction");
                    int unit = ProtocolJson.Int32(command.GetProperty("unitId"), path + ".unitId");
                    string direction = ProtocolJson.String(command.GetProperty("direction"), path + ".direction");
                    return direction switch
                    {
                        "Up" => new MoveIntent(unit, MoveDirection.Up),
                        "Down" => new MoveIntent(unit, MoveDirection.Down),
                        "Left" => new MoveIntent(unit, MoveDirection.Left),
                        "Right" => new MoveIntent(unit, MoveDirection.Right),
                        _ => null
                    };
                case "Attack":
                    ProtocolJson.Object(command, path, "type", "unitId", "targetId");
                    return new AttackIntent(ProtocolJson.Int32(command.GetProperty("unitId"), path + ".unitId"),
                        ProtocolJson.Int32(command.GetProperty("targetId"), path + ".targetId"));
                case "EndTurn":
                    ProtocolJson.Object(command, path, "type");
                    return new EndTurnIntent();
                default:
                    return null;
            }
        }
        catch (ProtocolException)
        {
            return null;
        }
    }
}
