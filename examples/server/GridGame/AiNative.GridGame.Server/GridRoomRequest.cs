using System;
using System.Globalization;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Multiplayer.Protocol.Wire;
using AiNative.Hosting;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.GridGame.Server;

/// <summary>已通过中继信封校验的不可变请求。房间根据当前席位赋予操作阵营。</summary>
public sealed class GridRoomRequest
{
    private readonly Intent? _intent;

    private GridRoomRequest(ServerMessage message, RelayCommandBody relay, Command command) : this(message, relay)
    {
        Digest = JsonData.Hash(JsonData.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("match");
            writer.WriteString("controlEpoch", Route.ControlEpoch);
            writer.WriteString("roomId", Route.RoomId);
            writer.WriteEndObject();
            writer.WriteString("expectedTick", ExpectedTick.ToString(CultureInfo.InvariantCulture));
            writer.WritePropertyName("command");
            GridWireJson.CommandJson(command).WriteTo(writer);
            writer.WriteEndObject();
        }));
        _intent = DecodeIntent(command);
    }

    private GridRoomRequest(ServerMessage message, RelayCommandBody relay)
    {
        OperationId = message.OperationId;
        Route = message.Room!;
        Connection = message.Connection!;
        PlayerId = ServerUuid.Read(relay.PlayerId);
        RequestId = relay.RequestId;
        RequestSequence = relay.RequestSequence;
        ExpectedTick = relay.ExpectedTick;
    }

    public ByteString Payload { get; private init; } = ByteString.Empty;

    public static GridRoomRequest FromPayload(ServerMessage message, ByteString canonical)
    {
        var relay = message.Envelope.RelayCommand;
        return new GridRoomRequest(message, relay)
        {
            Payload = canonical,
            Digest = relay.ExpectedTick.ToString(CultureInfo.InvariantCulture) + "/" + canonical.ToBase64()
        };
    }

    public Guid OperationId { get; }
    public RoomRoute Route { get; }
    public ConnectionRoute Connection { get; }
    public Guid PlayerId { get; }
    public string RequestId { get; }
    public long RequestSequence { get; }
    public long ExpectedTick { get; }
    public string Digest { get; private init; } = "";

    // 固定预算覆盖请求、路由、意图及字符串对象头，另计保留的 UTF-16 内容。
    public int RetainedBytes => 512 + sizeof(char) *
        (Route.WorkerId.Length + Connection.GatewayId.Length + RequestId.Length + Digest.Length) + Payload.Length;

    public static GridRoomRequest FromRelay(ServerMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Envelope.BodyCase != ServerEnvelope.BodyOneofCase.RelayCommand)
        {
            throw new ArgumentException("需要已校验的 RelayCommand 消息。", nameof(message));
        }
        var relay = message.Envelope.RelayCommand;
        return new GridRoomRequest(message, relay, GridWire.ReadCommand(relay.Command));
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

    private static Intent? DecodeIntent(Command command) => command.ActionCase switch
    {
        Command.ActionOneofCase.EndTurn => new EndTurnIntent(),
        Command.ActionOneofCase.Attack => new AttackIntent(command.Attack.UnitId, command.Attack.TargetId),
        Command.ActionOneofCase.Move => command.Move.Direction switch
        {
            "Up" => new MoveIntent(command.Move.UnitId, MoveDirection.Up),
            "Down" => new MoveIntent(command.Move.UnitId, MoveDirection.Down),
            "Left" => new MoveIntent(command.Move.UnitId, MoveDirection.Left),
            "Right" => new MoveIntent(command.Move.UnitId, MoveDirection.Right),
            _ => null
        },
        _ => throw new InvalidOperationException("Unvalidated GridGame command.")
    };
}
