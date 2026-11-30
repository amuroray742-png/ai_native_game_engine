using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Server;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridDepartureTests
{
    [Fact]
    public async Task AbandonedSecondSeatNotifiesSynchronizedFirstPlayerOnceBeforeAnySecondBinding()
    {
        var f = new ControlFixture();
        var route = new RoomRoute(f.Epoch, Guid.NewGuid(), f.Worker.ServiceId, f.Worker.BootId, Guid.NewGuid());
        await using var room = GridGameRoom.Create(route, GridRoomFixture.ScenarioConfiguration, 42);
        await using var directory = new GridRoomDirectory(f.Epoch, f.Worker.ServiceId, f.Worker.BootId,
            "grid-game", "1", new string('a', 64), 1, _ => room);
        var delivery = new GridRoomDelivery(route, room, f.Send, directory, new GridDepartureOutbox(f.Lobby, f.Send));
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var connection = new ConnectionRoute(f.Gateway.ServiceId, f.Gateway.BootId, Guid.NewGuid(), 1);
        await room.AdmitAsync(first);
        await room.BindAsync(first, connection);
        var request = GridWorkerWire.Payload(new
        {
            route,
            playerId = first,
            connection = GridWorkerWire.Connection(connection),
            requestType = "ResumeRoom",
            requestId = "first"
        });
        var bytes = ServerCodec.Encode("RoomRequest", Guid.NewGuid(), f.Gateway, f.Worker, f.Epoch, request, f.Epoch);
        Assert.True(ServerCodec.TryDecode(bytes, new(f.Worker, f.Gateway, f.Epoch), out var message, out _));
        await delivery.DispatchAsync(message!, first, connection, CancellationToken.None);
        await room.AdmitAsync(second);
        await delivery.PublishInitialBoardAsync(CancellationToken.None);
        var unbound = connection with { ConnectionId = Guid.NewGuid() };
        await delivery.AbandonAdmissionAsync(second, unbound, CancellationToken.None);
        await delivery.AbandonAdmissionAsync(second, unbound, CancellationToken.None);
        var status = Assert.Single(f.Sent, item => item.Type == "RoomEnvelope" &&
            item.Payload.GetProperty("message").GetProperty("type").GetString() == "RoomStatus");
        Assert.Equal(connection, ConnectionRoute.Read(status.Payload.GetProperty("connection")));
        Assert.Equal("WaitingForReconnect", status.Payload.GetProperty("message").GetProperty("payload").GetProperty("status").GetString());
    }

    [Fact]
    public void ClientLeaveIsConfirmedOnlyAfterMatchingLobbyReceiptAndRetriesKeepOriginalMembership()
    {
        var f = new ControlFixture();
        Guid member = Guid.NewGuid(), player = Guid.NewGuid();
        var route = new RoomRoute(f.Epoch, Guid.NewGuid(), f.Worker.ServiceId, f.Worker.BootId, Guid.NewGuid());
        var socket = new ConnectionRoute(f.Gateway.ServiceId, f.Gateway.BootId, Guid.NewGuid(), 1);
        var outbox = new GridDepartureOutbox(f.Lobby, f.Send);
        var request = Read("RoomRequest", f.Gateway, Guid.NewGuid(), new
        {
            playerId = player,
            route,
            connection = GridWorkerWire.Connection(socket),
            requestId = "leave",
            requestType = "LeaveRoom"
        });
        outbox.Publish(member, player, route, socket, request);
        outbox.RetryPending();
        Assert.Equal(2, f.Sent.Count(m => m.Peer == f.Lobby && m.Type == "MembershipLeft" && m.Id == member));
        outbox.Confirm(Read("MembershipLeftAck", f.Lobby, member, new { membershipOperationId = member, playerId = Guid.NewGuid(), route }));
        Assert.DoesNotContain(f.Sent, m => m.Type == "RoomEnvelope");
        var ack = Read("MembershipLeftAck", f.Lobby, member, new { membershipOperationId = member, playerId = player, route });
        outbox.Confirm(ack);
        outbox.Confirm(ack);
        outbox.RetryPending();
        Assert.Equal(3, f.Sent.Count);
        var envelope = f.Last("RoomEnvelope");
        Assert.Equal(request.OperationId, envelope.Id);
        Assert.Equal(f.Gateway, envelope.Peer);
        Assert.Equal("RoomLeft", envelope.Payload.GetProperty("message").GetProperty("type").GetString());

        ServerMessage Read(string type, ServerPeer source, Guid operation, object body)
        {
            byte[] bytes = ServerCodec.Encode(type, operation, source, f.Worker, f.Epoch, GridWorkerWire.Payload(body), f.Epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(f.Worker, source, f.Epoch), out var message, out _));
            return message!;
        }
    }
}
