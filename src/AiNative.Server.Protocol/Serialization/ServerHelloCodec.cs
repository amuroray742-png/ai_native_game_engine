using System;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.Server.Protocol.Serialization;

public sealed record ServerHello(ServerPeer Peer, Guid? ControlEpoch);

public static class ServerHelloCodec
{
    public const int MaximumBytes = 4096;

    public static byte[] Encode(ServerHello hello)
    {
        var body = new LinkHello
        {
            ServerProtocolVersion = ServerCodec.Version,
            ServiceId = hello.Peer.ServiceId,
            BootId = WireUuid.Encode(hello.Peer.BootId),
            Role = hello.Peer.Role.ToString()
        };
        if (hello.ControlEpoch.HasValue)
        { body.ControlEpoch = WireUuid.Encode(hello.ControlEpoch.Value); }
        else
        { body.ControlEpochNull = true; }
        if (!ServerPayloads.Text(body.ServiceId) || hello.Peer.BootId == Guid.Empty || !Enum.IsDefined(hello.Peer.Role))
        { throw new ArgumentException("无效的链路握手身份。"); }
        return body.ToByteArray();
    }

    public static bool TryDecode(ReadOnlyMemory<byte> bytes, string authenticatedServiceId, ServerRole authenticatedRole, out ServerHello? hello)
    {
        hello = null;
        if (bytes.IsEmpty || bytes.Length > MaximumBytes || !WireValidation.TryValidate(bytes.Span, LinkHello.Descriptor, 4))
        { return false; }
        try
        {
            var body = LinkHello.Parser.ParseFrom(bytes.Span);
            if (body.ServerProtocolVersion != ServerCodec.Version || !ServerPayloads.Text(body.ServiceId) ||
                body.ServiceId != authenticatedServiceId || !Enum.IsDefined(authenticatedRole) || body.Role != authenticatedRole.ToString() ||
                !WireUuid.TryDecode(body.BootId, out var boot) || boot == Guid.Empty ||
                !(body.ControlEpochNull || ServerPayloads.Uuid(body.ControlEpoch)))
            { return false; }
            hello = new(new(body.ServiceId, boot, authenticatedRole), body.ControlEpochNull ? null : ServerUuid.Read(body.ControlEpoch));
            return true;
        }
        catch (InvalidProtocolBufferException) { return false; }
    }
}
