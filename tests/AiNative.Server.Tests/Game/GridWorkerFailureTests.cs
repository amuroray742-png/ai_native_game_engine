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
            Assert.True(JsonElement.DeepEquals(broken.route, reply.Payload.GetProperty("route")));
            Assert.True(JsonElement.DeepEquals(broken.connection, reply.Payload.GetProperty("connection")));
            var error = reply.Payload.GetProperty("message");
            Assert.Equal("broken-baseline", error.GetProperty("requestId").GetString());
            Assert.Equal("Error", error.GetProperty("type").GetString());
            Assert.Equal("ResultEncodingFailed", error.GetProperty("payload").GetProperty("code").GetString());
            var closure = await Read(lobby, "RoomClosed");
            Assert.True(JsonElement.DeepEquals(broken.route, closure.Payload.GetProperty("route")));
            Assert.Equal("ResultEncodingFailed", closure.Payload.GetProperty("reason").GetString());

            Guid next = await Deliver(gateway, "RoomRequest", new
            {
                healthy.playerId,
                healthy.route,
                healthy.connection,
                requestId = "healthy-baseline",
                requestType = "ResumeRoom"
            });
            var baseline = await Read(gateway, "RoomEnvelope");
            if (baseline.Payload.GetProperty("message").GetProperty("type").GetString() == "RoomStatus")
            {
                Assert.True(JsonElement.DeepEquals(broken.route, baseline.Payload.GetProperty("route")));
                Assert.Equal("ResultEncodingFailed", baseline.Payload.GetProperty("message").GetProperty("payload")
                    .GetProperty("endReason").GetString());
                baseline = await Read(gateway, "RoomEnvelope");
            }
            Assert.Equal(next, baseline.OperationId);
            Assert.True(JsonElement.DeepEquals(healthy.route, baseline.Payload.GetProperty("route")));
            Assert.Equal("RoomSnapshot", baseline.Payload.GetProperty("message").GetProperty("type").GetString());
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
            Assert.Equal("Ok", allocation.Payload.GetProperty("code").GetString());
            var route = allocation.Payload.GetProperty("route");
            Guid playerId = Guid.NewGuid();
            var connection = JsonSerializer.SerializeToElement(new
            {
                gatewayId = gateway.ServiceId,
                gatewayBootId = gateway.BootId,
                connectionId = Guid.NewGuid(),
                connectionGeneration = "1"
            });
            await Deliver(lobby, "AdmitPlayer", new { membershipOperationId = Guid.NewGuid(), route, playerId });
            Assert.Equal("Ok", (await Read(lobby, "MembershipResult")).Payload.GetProperty("code").GetString());
            await Deliver(auth, "BindPlayer", new { route, playerId, connection });
            Assert.Equal("Ok", (await Read(auth, "BindingResult")).Payload.GetProperty("code").GetString());
            return (playerId, route, connection);
        }

        async Task<Guid> Deliver(ServerPeer peer, string type, object payload)
        {
            Guid operation = Guid.NewGuid();
            var node = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
            byte[] bytes = ServerCodec.Encode(type, operation, peer, worker, epoch, node, epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(worker, peer, epoch), out var message, out _));
            await service.HandleAsync(message!, deadline.Token);
            return operation;
        }

        bool Send(ServerPeer peer, string type, Guid operation, JsonElement payload)
        {
            if (type == "RoomEnvelope" && payload.GetProperty("route").GetProperty("roomId").GetGuid() == brokenId &&
                payload.GetProperty("message").GetProperty("type").GetString() == "RoomSnapshot")
            { throw new ArgumentException("Injected snapshot encoding failure."); }
            byte[] bytes = ServerCodec.Encode(type, operation, worker, peer, epoch, payload, epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(peer, worker, epoch), out var message, out _));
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
