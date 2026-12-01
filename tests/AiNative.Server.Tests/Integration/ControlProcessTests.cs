using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Configuration;
using AiNative.Server.Tests.Transport;
using AiNative.Server.Transport;
using Xunit;

namespace AiNative.Server.Tests.Integration;

[Collection(nameof(ServerProcessCollection))]
public sealed class ControlProcessTests
{
    [Fact]
    public async Task RealControlProcessesRegisterTwoWorkersAllocateSeparateRoomsAndBindUniqueSeats()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        CancellationToken token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("ainative-control-");
        var processes = new List<Process>();
        var certificates = new List<X509Certificate2>();
        var ports = new List<TcpListener>();
        try
        {
            string root = HostProcessTests.Root();
            string scenario = Path.Combine(root, "examples", "data", "grid.scenario.json");
            var registry = new GameRegistry(new GridGameModule());
            string digest = JsonData.Hash(registry.ReadScenario(JsonData.Parse(await File.ReadAllBytesAsync(scenario, token))).Configuration);
            JsonObject config = DeploymentConfigurationTests.Sample();
            JsonArray services = config["services"]!.AsArray();
            foreach (var service in services)
            {
                var cert = AuthenticatedServerStreamTests.Certificate(service!["serviceId"]!.GetValue<string>());
                certificates.Add(cert);
                service["certificateSha256"] = cert.GetCertHashString(HashAlgorithmName.SHA256);
                if (service["internalPort"] != null)
                {
                    var port = new TcpListener(IPAddress.Loopback, 0);
                    ports.Add(port);
                    port.Start();
                    service["internalPort"] = ((IPEndPoint)port.LocalEndpoint).Port;
                }
                if (service["role"]!.GetValue<string>() == "game")
                { service["gameId"] = "grid-game"; service["configurationDigest"] = digest; }
            }

            string deployment = Path.Combine(directory.FullName, "deployment.json");
            await File.WriteAllTextAsync(deployment, config.ToJsonString(), token);
            foreach (int index in new[] { 3, 2, 4, 5 })
            {
                ports[index - 2].Stop();
                string id = services[index]!["serviceId"]!.GetValue<string>();
                string role = services[index]!["role"]!.GetValue<string>();
                string pfx = Path.Combine(directory.FullName, id + ".pfx");
                await File.WriteAllBytesAsync(pfx, certificates[index].Export(X509ContentType.Pkcs12), token);
                Process process = role == "game" ? Process.Start(GameWorkerProcessTests.WorkerCommand(root,
                    "--role", role, "--service", id, "--certificate", pfx, "--deployment", deployment,
                    "--scenario", scenario, "--seed", "42", "--control-stdin"))! :
                    HostProcessTests.Start(deployment, id, role, "--certificate", pfx, "--control-stdin");
                processes.Add(process);
                await GameWorkerProcessTests.WaitForReady(process, token);
            }
            var gateway = new ServerPeer("gateway-1", Guid.NewGuid(), ServerRole.Gateway);
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, Port(3), token);
            using var tls = await AuthenticatedServerStream.ConnectAsync(socket.GetStream(), certificates[0],
                new ServerHello(gateway, null), GameWorkerTestPeer.Identity("lobby-1", ServerRole.Lobby, certificates[3]),
                TimeSpan.FromSeconds(5), token);
            Guid epoch = tls.Remote.ControlEpoch!.Value;
            using var lobby = new GameWorkerTestPeer(tls, gateway, epoch, token);
            using var auth = await GameWorkerTestPeer.ConnectAsync(Port(2), gateway, epoch, certificates[0],
                GameWorkerTestPeer.Identity("auth-1", ServerRole.Auth, certificates[2]), token);
            var connections = new Dictionary<Guid, JsonElement>();
            JsonElement first = await Login();
            JsonElement second = await Login();
            Guid player = first.GetProperty("playerId").GetGuid();
            var create = new { type = "Create", gameId = "grid-game", gameVersion = "1" };
            Guid member = Guid.NewGuid();
            var room = await Reserve(player, member, create);
            Assert.Equal("Ok", Code(room));
            JsonElement route = room.GetProperty("route");
            Assert.Equal("worker-1", route.GetProperty("workerId").GetString());
            Assert.True(JsonElement.DeepEquals(room, await Reserve(player, member, create)));
            Assert.Equal("AlreadyInRoom", Code(await Reserve(player, Guid.NewGuid(), create)));

            var other = await Reserve(second.GetProperty("playerId").GetGuid(), Guid.NewGuid(), create);
            Assert.Equal("Ok", Code(other));
            Assert.Equal("worker-2", other.GetProperty("route").GetProperty("workerId").GetString());
            Assert.NotEqual(route.GetProperty("roomId").GetGuid(), other.GetProperty("route").GetProperty("roomId").GetGuid());

            var join = new { type = "Join", match = new { controlEpoch = epoch, roomId = route.GetProperty("roomId").GetGuid() } };
            Assert.Equal("OperationConflict", Code(await Reserve(player, member, join)));
            JsonElement third = await Login();
            JsonElement fourth = await Login();
            Guid opA = await lobby.Send("ReserveMembership", new { membershipOperationId = Guid.NewGuid(), playerId = third.GetProperty("playerId"), connection = third.GetProperty("connection"), intent = join });
            Guid opB = await lobby.Send("ReserveMembership", new { membershipOperationId = Guid.NewGuid(), playerId = fourth.GetProperty("playerId"), connection = fourth.GetProperty("connection"), intent = join });
            var replies = new[] { await lobby.Receive("ReserveMembershipResult"), await lobby.Receive("ReserveMembershipResult") };
            Assert.Equal(new[] { opA, opB }.Order(), replies.Select(r => r.OperationId).Order());
            Assert.Equal(new[] { "Ok", "RoomFull" }, replies.Select(r => Code(r.Payload)).Order());

            // 已分配房间，但 Gateway 到所属 Worker 的链路还没有建立。
            var prepare = new { playerId = player, route, connection = first.GetProperty("connection") };
            Assert.Equal("ServiceUnavailable", Code(await auth.Exchange("PrepareBinding", prepare, "PrepareBindingResult")));
            using var gatewayWorkerLink = await GameWorkerTestPeer.ConnectAsync(Port(4), gateway, epoch, certificates[0],
                GameWorkerTestPeer.Identity("worker-1", ServerRole.Game, certificates[4]), token);
            // 同一链路上的 Ping 确认 Worker 已完成接入，再让 Auth 绑定到这个 Gateway。
            await gatewayWorkerLink.Exchange("LinkPing", new { nonce = "1" }, "LinkPong");
            var bind = await auth.Exchange("PrepareBinding", prepare, "PrepareBindingResult");
            Assert.Equal("Ok", Code(bind));
            var newConnectionId = Guid.NewGuid();
            var loginId = await auth.Send("Authenticate", LoginRequest(newConnectionId, first.GetProperty("resumeToken").GetString()));
            // 登录回复与旧连接撤销通知走不同队列，两者必须各收到一次。
            var loginMessages = new[]
            {
                await auth.Receive("AuthenticateResult", "SessionReplaced"),
                await auth.Receive("AuthenticateResult", "SessionReplaced")
            };
            Assert.All(loginMessages, message => Assert.Equal(loginId, message.OperationId));
            var resumed = Assert.Single(loginMessages, message => message.Type == "AuthenticateResult").Payload;
            var revoked = Assert.Single(loginMessages, message => message.Type == "SessionReplaced").Payload;
            Assert.Equal("Ok", Code(resumed));
            Assert.Equal(newConnectionId, resumed.GetProperty("connection").GetProperty("connectionId").GetGuid());
            Assert.Equal(player, resumed.GetProperty("playerId").GetGuid());
            Assert.Equal(player, revoked.GetProperty("playerId").GetGuid());
            Assert.True(JsonElement.DeepEquals(first.GetProperty("connection"), revoked.GetProperty("connection")));
            Assert.True(JsonElement.DeepEquals(route, resumed.GetProperty("route")));
            var staleReserve = await lobby.Exchange("ReserveMembership", new
            { playerId = player, membershipOperationId = Guid.NewGuid(), connection = first.GetProperty("connection"), intent = create }, "ReserveMembershipResult");
            Assert.Equal("StaleConnection", Code(staleReserve));
            Assert.Equal("2", resumed.GetProperty("connection").GetProperty("connectionGeneration").GetString());
            Assert.Equal(route.GetProperty("roomId").GetGuid(), resumed.GetProperty("activeMatch").GetProperty("roomId").GetGuid());
            Assert.Equal("StaleConnection", Code(await auth.Exchange("PrepareBinding",
                new { playerId = player, route, connection = first.GetProperty("connection") }, "PrepareBindingResult")));

            object LoginRequest(Guid connectionId, string? resumeToken) => new
            {
                connection = new { gatewayId = gateway.ServiceId, gatewayBootId = gateway.BootId, connectionId, connectionGeneration = "0" },
                resumeToken
            };

            async Task<JsonElement> Login()
            {
                var reply = await auth.Exchange("Authenticate", LoginRequest(Guid.NewGuid(), null), "AuthenticateResult");
                Assert.Equal("Ok", Code(reply));
                connections[reply.GetProperty("playerId").GetGuid()] = reply.GetProperty("connection");
                return reply;
            }

            Task<JsonElement> Reserve(Guid playerId, Guid membershipOperationId, object intent) =>
                lobby.Exchange("ReserveMembership", new { playerId, membershipOperationId, connection = connections[playerId], intent }, "ReserveMembershipResult");
            int Port(int index) => services[index]!["internalPort"]!.GetValue<int>();
        }
        finally
        {
            var shutdownErrors = new List<string>();
            foreach (var process in processes.AsEnumerable().Reverse())
            {
                try
                {
                    if (!process.HasExited)
                    {
                        await process.StandardInput.WriteLineAsync("stop");
                        process.StandardInput.Close();
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                    }
                }
                catch (Exception error) when (error is TimeoutException or IOException or InvalidOperationException)
                { shutdownErrors.Add(error.GetType().Name); }
                finally
                {
                    if (!process.HasExited)
                    { process.Kill(true); await process.WaitForExitAsync(); }
                    if (process.ExitCode != 0)
                    { shutdownErrors.Add($"pid {process.Id} exit {process.ExitCode}"); }
                    process.Dispose();
                }
            }
            foreach (var port in ports)
            { port.Stop(); }
            foreach (var cert in certificates)
            { cert.Dispose(); }
            directory.Delete(recursive: true);
            Assert.Empty(shutdownErrors);
        }
    }

    private static string Code(JsonElement reply) => reply.GetProperty("code").GetString()!;
}
