using System;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Protocol;

public sealed class ServerEnvelopeValidationTests
{
    [Fact]
    public void AParsedUnknownFieldCannotBeRepublishedByTheTypedEncoder()
    {
        var body = new ServerEnvelope
        {
            ControlHeartbeat = ControlHeartbeatBody.Parser.ParseFrom(
            new byte[] { 0x08, 0x01, 0x18, 0x07 })
        };
        var worker = new ServerPeer("worker", Guid.NewGuid(), ServerRole.Game);
        var lobby = new ServerPeer("lobby", Guid.NewGuid(), ServerRole.Lobby);
        var epoch = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => ServerCodec.Encode(body, Guid.NewGuid(), worker, lobby, epoch, epoch));
    }

    [Fact]
    public void NilUuidRemainsAnIdentifierOnWireAndCannotMatchADifferentRoomGeneration()
    {
        var worker = new ServerPeer("worker", Guid.NewGuid(), ServerRole.Game);
        var lobby = new ServerPeer("lobby", Guid.NewGuid(), ServerRole.Lobby);
        var epoch = Guid.NewGuid();
        var current = new RoomRoute(epoch, Guid.NewGuid(), worker.ServiceId, worker.BootId, Guid.NewGuid());
        var stale = current with { RoomIncarnation = Guid.Empty };
        var body = new ServerEnvelope
        {
            AdmitPlayer = new()
            {
                Route = stale.ToWire(),
                PlayerId = WireUuid.Encode(Guid.NewGuid()),
                MembershipOperationId = WireUuid.Encode(Guid.NewGuid())
            }
        };
        var bytes = ServerCodec.Encode(body, Guid.Empty, lobby, worker, epoch, epoch);
        Assert.True(ServerCodec.TryDecode(bytes, new(worker, lobby, epoch), out var message, out var error), error.ToString());
        Assert.Equal(Guid.Empty, message!.OperationId);
        Assert.Equal(ServerMessageError.StaleRoute, ServerRouteValidation.CheckRoom(message, current));
        Assert.Throws<ArgumentException>(() => ServerHelloCodec.Encode(new(worker with { BootId = Guid.Empty }, epoch)));
    }
}
