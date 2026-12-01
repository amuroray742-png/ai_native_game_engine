using System;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Protocol.Wire;

namespace AiNative.Server.Protocol.Messages;

public enum ServerRole { Gateway, Auth, Lobby, Game }
public enum ServerMessageError { None, InvalidMessage, UnsupportedProtocolVersion, Unauthorized, StaleRoute }

public sealed record ServerPeer(string ServiceId, Guid BootId, ServerRole Role);
public sealed record ServerReceiveContext(ServerPeer Local, ServerPeer Remote, Guid? ControlEpoch, bool AllowRegistration = false);

/// <summary>信封和已解码的公开消息归本次投递所有，来源身份取自经过认证的链路。</summary>
public sealed class ServerMessage
{
    internal ServerMessage(ServerEnvelope envelope, ServerReceiveContext context, Guid? epoch, int wireLength, ClientEnvelope? clientMessage)
    {
        Envelope = envelope;
        Source = context.Remote;
        Target = context.Local;
        ControlEpoch = epoch;
        OperationId = ServerUuid.Read(envelope.OperationId);
        WireLength = wireLength;
        ClientMessage = clientMessage;
        // 内嵌公开消息同时保留已编码正文和解析出的 DTO，单独计入邮箱额度。
        MailboxBytes = wireLength + (envelope.RoomEnvelope?.Message.Length ?? 0) + 128;
        Room = envelope.RoomField is { } room ? RoomRoute.Read(room) : null;
        Connection = envelope.ConnectionField is { } connection ? ConnectionRoute.Read(connection) : null;
    }

    public string Type => Envelope.BodyCase.ToString();
    public ServerEnvelope Envelope { get; }
    public Guid OperationId { get; }
    public ServerPeer Source { get; }
    public ServerPeer Target { get; }
    public Guid? ControlEpoch { get; }
    public RoomRoute? Room { get; }
    public ConnectionRoute? Connection { get; }
    public ClientEnvelope? ClientMessage { get; }
    public int WireLength { get; }
    public int MailboxBytes { get; }
}
