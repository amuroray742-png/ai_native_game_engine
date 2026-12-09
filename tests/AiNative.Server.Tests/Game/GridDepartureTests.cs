using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Server;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Rooms;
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
        await using var directory = new RoomDirectory(f.Epoch, f.Worker.ServiceId, f.Worker.BootId,
            "grid-game", "1", new string('a', 64), 1, _ => room);
        var delivery = new RoomDelivery(route, room, f.Send, directory, new DepartureOutbox(f.Lobby, f.Send), GridRoomRequest.FromRelay);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var connection = new ConnectionRoute(f.Gateway.ServiceId, f.Gateway.BootId, Guid.NewGuid(), 1);
        await room.AdmitAsync(first);
        await room.BindAsync(first, connection);
        var request = new ServerEnvelope
        {
            RoomRequest = new RoomRequestBody
            {
                Route = route.ToWire(),
                PlayerId = WireUuid.Encode(first),
                Connection = connection.ToWire(),
                RequestType = "ResumeRoom",
                RequestId = "first"
            }
        };
        var bytes = ServerCodec.Encode(request, Guid.NewGuid(), f.Gateway, f.Worker, f.Epoch, f.Epoch);
        Assert.True(ServerCodec.TryDecode(bytes, new(f.Worker, f.Gateway, f.Epoch), out var message, out _));
        await delivery.DispatchAsync(message!, first, connection, CancellationToken.None);
        await room.AdmitAsync(second);
        await delivery.PublishInitialBoardAsync(CancellationToken.None);
        var unbound = connection with { ConnectionId = Guid.NewGuid() };
        await delivery.AbandonAdmissionAsync(second, unbound, CancellationToken.None);
        await delivery.AbandonAdmissionAsync(second, unbound, CancellationToken.None);
        var status = Assert.Single(f.Sent, item => item.Type == "RoomEnvelope" &&
            item.Payload.GetProperty("message").GetProperty("type").GetString() == "RoomStatus");
        var notified = status.Payload.GetProperty("connection");
        Assert.Equal(connection.GatewayId, notified.GetProperty("gatewayId").GetString());
        Assert.Equal(connection.GatewayBootId, notified.GetProperty("gatewayBootId").GetGuid());
        Assert.Equal(connection.ConnectionId, notified.GetProperty("connectionId").GetGuid());
        Assert.Equal("1", notified.GetProperty("connectionGeneration").GetString());
        Assert.Equal("WaitingForReconnect", status.Payload.GetProperty("message").GetProperty("payload").GetProperty("status").GetString());
    }

    [Fact]
    public async Task ClientLeaveIsConfirmedOnlyAfterMatchingLobbyReceiptAndRetriesKeepOriginalMembership()
    {
        var f = new ControlFixture();
        Guid member = Guid.NewGuid(), player = Guid.NewGuid();
        var route = new RoomRoute(f.Epoch, Guid.NewGuid(), f.Worker.ServiceId, f.Worker.BootId, Guid.NewGuid());
        var socket = new ConnectionRoute(f.Gateway.ServiceId, f.Gateway.BootId, Guid.NewGuid(), 1);
        var outbox = new DepartureOutbox(f.Lobby, f.Send);
        var request = Read(f.Gateway, Guid.NewGuid(), new ServerEnvelope
        {
            RoomRequest = new RoomRequestBody
            {
                PlayerId = WireUuid.Encode(player),
                Route = route.ToWire(),
                Connection = socket.ToWire(),
                RequestId = "leave",
                RequestType = "LeaveRoom"
            }
        });
        outbox.Publish(member, player, route, socket, request);
        var replay = outbox.WaitForClientReceiptsAsync(CancellationToken.None, route, player);
        var drain = outbox.WaitForClientReceiptsAsync(CancellationToken.None);
        Assert.True(outbox.WaitForClientReceiptsAsync(CancellationToken.None, route, Guid.NewGuid()).IsCompletedSuccessfully);
        outbox.RetryPending();
        Assert.Equal(2, f.Sent.Count(m => m.Peer == f.Lobby && m.Type == "MembershipLeft" && m.Id == member));
        var released = 0;
        Task Release(RoomRoute room, Guid who, Guid operation)
        {
            Assert.Equal((route, player, member), (room, who, operation));
            Assert.DoesNotContain(f.Sent, m => m.Type == "RoomEnvelope");
            released++;
            return Task.CompletedTask;
        }
        await outbox.ConfirmAsync(Ack(Guid.NewGuid()), Release);
        Assert.DoesNotContain(f.Sent, m => m.Type == "RoomEnvelope");
        Assert.False(replay.IsCompleted);
        Assert.False(drain.IsCompleted);
        var ack = Ack(player);
        await outbox.ConfirmAsync(ack, Release);
        await Task.WhenAll(replay, drain).WaitAsync(TimeSpan.FromSeconds(5));
        await outbox.ConfirmAsync(ack, Release);
        outbox.RetryPending();
        Assert.Equal(1, released);
        Assert.Equal(3, f.Sent.Count);
        var envelope = f.Last("RoomEnvelope");
        Assert.Equal(request.OperationId, envelope.Id);
        Assert.Equal(f.Gateway, envelope.Peer);
        Assert.Equal("RoomLeft", envelope.Payload.GetProperty("message").GetProperty("type").GetString());

        ServerMessage Ack(Guid playerId) => Read(f.Lobby, member, new ServerEnvelope
        {
            MembershipLeftAck = new MembershipLeftAckBody
            {
                MembershipOperationId = WireUuid.Encode(member),
                PlayerId = WireUuid.Encode(playerId),
                Route = route.ToWire()
            }
        });

        ServerMessage Read(ServerPeer source, Guid operation, ServerEnvelope body)
        {
            byte[] bytes = ServerCodec.Encode(body, operation, source, f.Worker, f.Epoch, f.Epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(f.Worker, source, f.Epoch), out var message, out _));
            return message!;
        }
    }
}
