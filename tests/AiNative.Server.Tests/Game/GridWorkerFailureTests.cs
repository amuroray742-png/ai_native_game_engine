using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.GridGame.Server;
using AiNative.Server.Configuration;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Configuration;
using AiNative.Server.Tests.Protocol;
using AiNative.Server.Protocol.Wire;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridWorkerFailureTests
{
    [Fact]
    public async Task SnapshotEncoderFailureClosesItsRoomAndAnotherRoomCanStillSynchronize()
    {
        Guid epoch = Guid.NewGuid();
        Guid brokenId = Guid.NewGuid();
        var lobby = new ServerPeer("lobby-1", Guid.NewGuid(), ServerRole.Lobby);
        var auth = new ServerPeer("auth-1", Guid.NewGuid(), ServerRole.Auth);
        var gateway = new ServerPeer("gateway-1", Guid.NewGuid(), ServerRole.Gateway);
        var worker = new ServerPeer("worker-1", Guid.NewGuid(), ServerRole.Game);
        var received = new[] { lobby, auth, gateway }.ToDictionary(peer => peer, _ => Channel.CreateUnbounded<ServerMessage>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var deployment = DeploymentConfiguration.Parse(JsonSerializer.SerializeToUtf8Bytes(DeploymentConfigurationTests.Sample()));
        var config = deployment.Services.Single(service => service.ServiceId == worker.ServiceId);
        var service = new GridWorkerService(worker, epoch, lobby, Send, config, GridRoomFixture.ScenarioConfiguration, 42);
        try
        {
            var broken = await Prepare(brokenId);
            var healthy = await Prepare(Guid.NewGuid());
            Guid operation = await Deliver(gateway, "RoomRequest", new
            {
                broken.playerId,
                broken.route,
                broken.connection,
                requestId = "broken-baseline",
                requestType = "ResumeRoom"
            });
            var reply = await Read(gateway, "RoomEnvelope");
            Assert.Equal(operation, reply.OperationId);
            Assert.True(JsonElement.DeepEquals(broken.route, TestWire.Payload(reply.Envelope).GetProperty("route")));
            Assert.True(JsonElement.DeepEquals(broken.connection, TestWire.Payload(reply.Envelope).GetProperty("connection")));
            var error = TestWire.Payload(reply.Envelope).GetProperty("message");
            Assert.Equal("broken-baseline", error.GetProperty("requestId").GetString());
            Assert.Equal("Error", error.GetProperty("type").GetString());
            Assert.Equal("ResultEncodingFailed", error.GetProperty("payload").GetProperty("code").GetString());
            var closure = await Read(lobby, "RoomClosed");
            Assert.True(JsonElement.DeepEquals(broken.route, TestWire.Payload(closure.Envelope).GetProperty("route")));
            Assert.Equal("ResultEncodingFailed", TestWire.Payload(closure.Envelope).GetProperty("reason").GetString());

            Guid next = await Deliver(gateway, "RoomRequest", new
            {
                healthy.playerId,
                healthy.route,
                healthy.connection,
                requestId = "healthy-baseline",
                requestType = "ResumeRoom"
            });
            var baseline = await Read(gateway, "RoomEnvelope");
            if (TestWire.Payload(baseline.Envelope).GetProperty("message").GetProperty("type").GetString() == "RoomStatus")
            {
                Assert.True(JsonElement.DeepEquals(broken.route, TestWire.Payload(baseline.Envelope).GetProperty("route")));
                Assert.Equal("ResultEncodingFailed", TestWire.Payload(baseline.Envelope).GetProperty("message").GetProperty("payload")
                    .GetProperty("endReason").GetString());
                baseline = await Read(gateway, "RoomEnvelope");
            }
            Assert.Equal(next, baseline.OperationId);
            Assert.True(JsonElement.DeepEquals(healthy.route, TestWire.Payload(baseline.Envelope).GetProperty("route")));
            Assert.Equal("RoomSnapshot", TestWire.Payload(baseline.Envelope).GetProperty("message").GetProperty("type").GetString());
        }
        finally { await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }

        async Task<(Guid playerId, JsonElement route, JsonElement connection)> Prepare(Guid roomId)
        {
            await Deliver(lobby, "AllocateRoom", new
            {
                roomId,
                allocationId = Guid.NewGuid(),
                config.GameId,
                config.GameVersion,
                config.ConfigurationDigest
            });
            var allocation = await Read(lobby, "AllocationResult");
            Assert.Equal("Ok", TestWire.Payload(allocation.Envelope).GetProperty("code").GetString());
            var route = TestWire.Payload(allocation.Envelope).GetProperty("route");
            Guid playerId = Guid.NewGuid();
            var connection = JsonSerializer.SerializeToElement(new
            {
                gatewayId = gateway.ServiceId,
                gatewayBootId = gateway.BootId,
                connectionId = Guid.NewGuid(),
                connectionGeneration = "1"
            });
            await Deliver(lobby, "AdmitPlayer", new { membershipOperationId = Guid.NewGuid(), route, playerId });
            Assert.Equal("Ok", TestWire.Payload((await Read(lobby, "MembershipResult")).Envelope).GetProperty("code").GetString());
            await Deliver(auth, "BindPlayer", new { route, playerId, connection });
            Assert.Equal("Ok", TestWire.Payload((await Read(auth, "BindingResult")).Envelope).GetProperty("code").GetString());
            return (playerId, route, connection);
        }

        async Task<Guid> Deliver(ServerPeer peer, string type, object payload)
        {
            Guid operation = Guid.NewGuid();
            var node = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
            byte[] bytes = ServerCodec.Encode(TestWire.Body(type, node), operation, peer, worker, epoch, epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(worker, peer, epoch), out var message, out _));
            await service.HandleAsync(message!, deadline.Token);
            return operation;
        }

        bool Send(ServerPeer peer, Guid operation, ServerEnvelope body)
        {
            byte[] bytes = ServerCodec.Encode(body, operation, worker, peer, epoch, epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(peer, worker, epoch), out var message, out _));
            if (message!.Room?.RoomId == brokenId && message.ClientMessage?.RoomSnapshot != null)
            { throw new ArgumentException("Injected snapshot encoding failure."); }
            return received[peer].Writer.TryWrite(message!);
        }

        async Task<ServerMessage> Read(ServerPeer peer, string type)
        {
            var message = await received[peer].Reader.ReadAsync(deadline.Token);
            Assert.Equal(type, message.Type);
            return message;
        }
    }
}
