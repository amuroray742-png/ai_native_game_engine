using System;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.Server.Protocol.Serialization;

public static class ServerCodec
{
    public const int Version = 2;
    public const int MaximumBytes = 256 * 1024;

    /// <summary>先校验原始线格式，再解码并按认证链路上下文验证身份、角色和代次。不合法的输入通过错误码报告。</summary>
    public static bool TryDecode(ReadOnlyMemory<byte> bytes, ServerReceiveContext context, out ServerMessage? message, out ServerMessageError error)
    {
        message = null;
        error = ServerMessageError.InvalidMessage;
        if (bytes.IsEmpty || bytes.Length > MaximumBytes || !WireValidation.TryValidate(bytes.Span, ServerEnvelope.Descriptor, 32))
        { return false; }
        try
        {
            var envelope = ServerEnvelope.Parser.ParseFrom(bytes.Span);
            error = Validate(envelope, context, out var epoch, out var client);
            if (error != ServerMessageError.None)
            { return false; }
            message = new(envelope, context, epoch, bytes.Length, client);
            return true;
        }
        catch (InvalidProtocolBufferException) { return false; }
    }

    public static byte[] Encode(ServerEnvelope body, Guid operationId, ServerPeer source, ServerPeer target,
        Guid? epoch, Guid? receiverEpoch, bool allowRegistration = false)
    {
        var envelope = body.Clone();
        envelope.ServerProtocolVersion = Version;
        envelope.OperationId = WireUuid.Encode(operationId);
        envelope.SourceServiceId = source.ServiceId;
        envelope.SourceBootId = WireUuid.Encode(source.BootId);
        envelope.TargetServiceId = target.ServiceId;
        envelope.TargetBootId = WireUuid.Encode(target.BootId);
        if (epoch.HasValue)
        { envelope.ControlEpoch = WireUuid.Encode(epoch.Value); }
        else
        { envelope.ControlEpochNull = true; }
        var error = Validate(envelope, new(target, source, receiverEpoch, allowRegistration), out _, out _);
        if (error != ServerMessageError.None || envelope.CalculateSize() > MaximumBytes)
        { throw new ArgumentException($"内部消息校验失败：{error}。", nameof(body)); }
        byte[] bytes = envelope.ToByteArray();
        if (!WireValidation.TryValidate(bytes, ServerEnvelope.Descriptor, 32))
        { throw new ArgumentException("内部信封包含未定义字段。", nameof(body)); }
        return bytes;
    }

    private static ServerMessageError Validate(ServerEnvelope envelope, ServerReceiveContext context, out Guid? epoch, out ClientEnvelope? client)
    {
        epoch = null;
        client = null;
        if (!envelope.HasServerProtocolVersion)
        { return ServerMessageError.InvalidMessage; }
        if (envelope.ServerProtocolVersion != Version)
        { return ServerMessageError.UnsupportedProtocolVersion; }
        if (envelope.BodyCase == ServerEnvelope.BodyOneofCase.None || !ServerPayloads.Uuid(envelope.OperationId) ||
            !ServerPayloads.Text(envelope.SourceServiceId) || !ServerPayloads.Text(envelope.TargetServiceId) ||
            !WireUuid.TryDecode(envelope.SourceBootId, out var sourceBoot) || !WireUuid.TryDecode(envelope.TargetBootId, out var targetBoot) ||
            !(envelope.ControlEpochNull || ServerPayloads.Uuid(envelope.ControlEpoch)))
        { return ServerMessageError.InvalidMessage; }
        if (envelope.SourceServiceId != context.Remote.ServiceId || sourceBoot != context.Remote.BootId ||
            envelope.TargetServiceId != context.Local.ServiceId || targetBoot != context.Local.BootId)
        { return ServerMessageError.StaleRoute; }
        if (!ServerPayloads.IsAllowed(envelope.BodyCase, context.Remote.Role, context.Local.Role))
        { return ServerMessageError.Unauthorized; }
        epoch = envelope.ControlEpochNull ? null : ServerUuid.Read(envelope.ControlEpoch);
        if (!(envelope.RegisterWorker != null && epoch == null && context.AllowRegistration) && (context.ControlEpoch == null || epoch != context.ControlEpoch))
        { return ServerMessageError.StaleRoute; }
        if (!ServerPayloads.Validate(envelope))
        { return ServerMessageError.InvalidMessage; }
        if (envelope.RoomEnvelope is { } room &&
            (!MultiplayerCodec.TryDecode(room.Message.Memory, MessageDirection.ServerToClient, out client, out _) || client == null || !MatchesRoom(client, room.Route)))
        { return ServerMessageError.InvalidMessage; }
        return ServerRouteValidation.MatchesEnvelope(envelope, context) ? ServerMessageError.None : ServerMessageError.StaleRoute;
    }

    private static bool MatchesRoom(ClientEnvelope client, Room room)
    {
        MatchRef? match = client.BodyCase switch
        {
            ClientEnvelope.BodyOneofCase.RoomSnapshot => client.RoomSnapshot.Match,
            ClientEnvelope.BodyOneofCase.CommandResult => client.CommandResult.Match,
            ClientEnvelope.BodyOneofCase.StateUpdate => client.StateUpdate.Match,
            ClientEnvelope.BodyOneofCase.RoomStatus => client.RoomStatus.Match,
            ClientEnvelope.BodyOneofCase.RoomLeft => client.RoomLeft.Match,
            ClientEnvelope.BodyOneofCase.Error => client.Error.Match,
            ClientEnvelope.BodyOneofCase.ServiceStatus when client.ServiceStatus.Code is "ControlAvailable" or "ControlUnavailable" => client.ServiceStatus.Match,
            _ => null
        };
        return match != null && match.RoomId == room.RoomId && match.ControlEpoch == room.ControlEpoch;
    }
}
