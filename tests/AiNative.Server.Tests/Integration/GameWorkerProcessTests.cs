using System;
using System.Diagnostics;
using System.IO;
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
public sealed class GameWorkerProcessTests
{
    [Fact]
    public Task RegisteredWorkerExecutesOneTickAcrossAuthenticatedPeersAndClosesRoom() => RunWorker("play");

    [Fact]
    public Task StoppingWorkerPublishesRoomClosedForRunningRoomBeforeControlLinkCloses() => RunWorker("active-stop");

    [Fact]
    public Task DrainingWorkerRejectsAllocationFinishesExistingRoomAndReplaysPublishedEvidence() => RunWorker("evidence-drain");

    [Fact]
    public Task EvidenceWriteFailureMakesWorkerShutdownUnclean() => RunWorker("evidence-write-failure");

    [Theory]
    [InlineData("wrong-role")]
    [InlineData("wrong-digest")]
    [InlineData("wrong-registration")]
    public Task InvalidStartupCannotReachReady(string problem) => RunWorker(problem);

    private static async Task RunWorker(string scenarioCase)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "AiNative.sln")))
        { root = root.Parent; }
        Assert.NotNull(root);
        string scenario = Path.Combine(root.FullName, "examples", "data", "grid.scenario.json");
        var module = new GridGameModule();
        var configuration = new GameRegistry(module).ReadScenario(JsonData.Parse(await File.ReadAllBytesAsync(scenario))).Configuration;
        string digest = JsonData.Hash(configuration);
        Guid epoch = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = deadline.Token;
        using var lobbyListener = new TcpListener(IPAddress.Loopback, 0);
        lobbyListener.Start();
        int workerPort;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            workerPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }

        JsonObject deployment = DeploymentConfigurationTests.Sample();
        JsonArray services = deployment["services"]!.AsArray();
        using var firstCertificate = Pin(0);
        using var secondCertificate = Pin(1);
        using var authCertificate = Pin(2);
        using var lobbyCertificate = Pin(3);
        using var workerCertificate = Pin(4);
        services[3]!["internalPort"] = ((IPEndPoint)lobbyListener.LocalEndpoint).Port;
        services[4]!["internalPort"] = workerPort;
        services[4]!["gameId"] = module.Id;
        services[4]!["configurationDigest"] = scenarioCase == "wrong-digest" ? new string('0', 64) : digest;
        var directory = Directory.CreateTempSubdirectory("ainative-worker-");
        try
        {
            string deploymentPath = Path.Combine(directory.FullName, "deployment.json");
            string certificatePath = Path.Combine(directory.FullName, "worker.pfx");
            await File.WriteAllTextAsync(deploymentPath, deployment.ToJsonString(), token);
            await File.WriteAllBytesAsync(certificatePath, workerCertificate.Export(X509ContentType.Pkcs12), token);
            string? evidencePath = scenarioCase switch
            {
                "evidence-drain" => Path.Combine(directory.FullName, "evidence"),
                "evidence-write-failure" => deploymentPath, // 已存在的文件不能充当输出目录。
                _ => null
            };
            string role = scenarioCase == "wrong-role" ? "gateway" : "game";
            var start = WorkerCommand(root.FullName, "--deployment", deploymentPath, "--service", "worker-1", "--role", role,
                "--scenario", scenario, "--seed", "42", "--certificate", certificatePath, "--control-stdin");
            if (evidencePath != null)
            {
                start.ArgumentList.Add("--evidence-dir");
                start.ArgumentList.Add(evidencePath);
            }
            using var process = Process.Start(start)!;
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                if (scenarioCase is "wrong-role" or "wrong-digest")
                {
                    await process.WaitForExitAsync(token);
                    Assert.Equal(2, process.ExitCode);
                    Assert.Empty(await process.StandardOutput.ReadToEndAsync(token));
                    using var error = JsonDocument.Parse(await stderr);
                    Assert.Equal("GameServerFailed", error.RootElement.GetProperty("error").GetString());
                    return;
                }
                var workerIdentity = GameWorkerTestPeer.Identity("worker-1", ServerRole.Game, workerCertificate);
                var lobbyIdentity = new ServerPeer("lobby-1", Guid.NewGuid(), ServerRole.Lobby);
                using var socket = await lobbyListener.AcceptTcpClientAsync(token);
                using var lobby = new GameWorkerTestPeer(await AuthenticatedServerStream.AcceptAsync(socket.GetStream(), lobbyCertificate,
                    new ServerHello(lobbyIdentity, epoch), new[] { workerIdentity }, TimeSpan.FromSeconds(5), token), lobbyIdentity, epoch, token);
                var register = await lobby.Receive("RegisterWorker");
                Assert.Equal("grid-game", register.Payload.GetProperty("gameId").GetString());
                Assert.Equal("1", register.Payload.GetProperty("gameVersion").GetString());
                Assert.Equal(digest, register.Payload.GetProperty("configurationDigest").GetString());
                Assert.Equal("100", register.Payload.GetProperty("maxRoomThreads").GetString());
                if (scenarioCase == "wrong-registration")
                {
                    await lobby.Send("RegisterWorkerResult", new { code = "Ok" }, Guid.NewGuid());
                    await process.WaitForExitAsync(token);
                    Assert.NotEqual(0, process.ExitCode);
                    Assert.DoesNotContain("\"Ready\":true", await process.StandardOutput.ReadToEndAsync(token));
                    return;
                }
                await lobby.Send("RegisterWorkerResult", new { code = "Ok" }, register.OperationId);
                await WaitForReady(process, token);
                using var auth = await Connect("auth-1", ServerRole.Auth, authCertificate);
                using var first = await Connect("gateway-1", ServerRole.Gateway, firstCertificate);
                using var second = await Connect("gateway-2", ServerRole.Gateway, secondCertificate);
                var route = await AllocateRoom(lobby, digest);
                bool stopActiveRoom = scenarioCase == "active-stop";
                bool drain = scenarioCase == "evidence-drain";
                await Play(lobby, auth, first, second, route, leave: !stopActiveRoom, beginDrain: drain ? BeginDrain : null);

                if (!drain)
                {
                    await process.StandardInput.WriteLineAsync("stop");
                    process.StandardInput.Close();
                }
                if (stopActiveRoom)
                {
                    var closed = await lobby.Receive("RoomClosed");
                    Assert.True(JsonElement.DeepEquals(route, closed.Payload.GetProperty("route")));
                    Assert.Equal("ServerStopping", closed.Payload.GetProperty("reason").GetString());
                }
                var stdout = process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync(token);
                if (scenarioCase == "evidence-write-failure")
                {
                    Assert.Equal(1, process.ExitCode);
                    Assert.Contains("unclean-stop", await stdout);
                    using var diagnostic = JsonDocument.Parse(await stderr);
                    Assert.Equal("EvidenceIncomplete", diagnostic.RootElement.GetProperty("error").GetString());
                    Assert.Equal(deployment.ToJsonString(), await File.ReadAllTextAsync(deploymentPath, token));
                    return;
                }
                Assert.Equal(0, process.ExitCode);
                Assert.Contains("stopped", await stdout);
                Assert.Empty(await stderr);
                if (drain)
                {
                    string files = Path.Combine(evidencePath!, route.GetProperty("roomId").GetGuid().ToString("D"));
                    await VerifyReplay(root.FullName, files, token);
                }

                async Task BeginDrain()
                {
                    await process.StandardInput.WriteLineAsync("drain");
                    var capacity = await lobby.Receive("CapacityReport");
                    Assert.True(capacity.Payload.GetProperty("draining").GetBoolean());
                    Assert.Equal("1", capacity.Payload.GetProperty("activeThreads").GetString());
                    var rejected = await lobby.Exchange("AllocateRoom", new
                    {
                        allocationId = Guid.NewGuid(),
                        roomId = Guid.NewGuid(),
                        gameId = "grid-game",
                        gameVersion = "1",
                        configurationDigest = digest
                    }, "AllocationResult");
                    Assert.Equal("Busy", rejected.GetProperty("code").GetString());
                }

                async Task<GameWorkerTestPeer> Connect(string name, ServerRole role, X509Certificate2 cert)
                {
                    var link = await GameWorkerTestPeer.ConnectAsync(workerPort, new ServerPeer(name, Guid.NewGuid(), role),
                        epoch, cert, workerIdentity, token);
                    Assert.Equal(lobby.Worker, link.Worker);
                    return link;
                }
            }
            finally
            {
                if (!process.HasExited)
                { process.Kill(entireProcessTree: true); }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally { directory.Delete(recursive: true); }

        X509Certificate2 Pin(int index)
        {
            var service = services[index]!;
            var cert = AuthenticatedServerStreamTests.Certificate(service["serviceId"]!.GetValue<string>());
            service["certificateSha256"] = cert.GetCertHashString(HashAlgorithmName.SHA256);
            return cert;
        }
    }

    private static async Task<JsonElement> AllocateRoom(GameWorkerTestPeer lobby, string digest)
    {
        Guid allocationId = Guid.NewGuid(), roomId = Guid.NewGuid(), operation = Guid.NewGuid();
        var request = new { allocationId, roomId, gameId = "grid-game", gameVersion = "1", configurationDigest = digest };
        var result = await lobby.Exchange("AllocateRoom", request, "AllocationResult", operation);
        Assert.Equal("Ok", result.GetProperty("code").GetString());
        Assert.Equal(allocationId, result.GetProperty("allocationId").GetGuid());
        JsonElement route = result.GetProperty("route");
        Assert.Equal(roomId, route.GetProperty("roomId").GetGuid());
        Assert.Equal(lobby.Worker.BootId, route.GetProperty("workerBootId").GetGuid());
        var retry = await lobby.Exchange("AllocateRoom", request, "AllocationResult", operation);
        Assert.True(JsonElement.DeepEquals(result, retry));
        var query = await lobby.Exchange("QueryAllocation", new { allocationId }, "AllocationResult");
        Assert.True(JsonElement.DeepEquals(result, query));
        return route;
    }

    internal static async Task WaitForReady(Process process, CancellationToken deadline)
    {
        while (await process.StandardOutput.ReadLineAsync(deadline) is string line)
        {
            using var report = JsonDocument.Parse(line);
            if (report.RootElement.GetProperty("Ready").GetBoolean())
            { return; }
        }
        Assert.Fail("GameWorker exited before registration became ready.");
    }

    private static async Task Play(GameWorkerTestPeer lobby, GameWorkerTestPeer auth, GameWorkerTestPeer first,
        GameWorkerTestPeer second, JsonElement route, bool leave, Func<Task>? beginDrain)
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var ca = Connection(first);
        var cb = Connection(second);
        await Admit(a, 0);
        await Admit(b, 1);
        var staleRoute = JsonNode.Parse(route.GetRawText())!.AsObject();
        staleRoute["roomIncarnation"] = Guid.NewGuid();
        var stale = await auth.Exchange("BindPlayer", new { playerId = a, route = staleRoute, connection = ca }, "BindingResult");
        Assert.Equal("StaleRoute", stale.GetProperty("code").GetString());
        await Bind(a, ca);
        await Bind(b, cb);
        await RoomRequest(first, a, ca, "ResumeRoom", "a-baseline");
        var firstSnapshot = await first.ClientMessage("RoomSnapshot", ca, route);
        Assert.Equal("0", firstSnapshot.GetProperty("payload").GetProperty("tick").GetString());
        await RoomRequest(second, b, cb, "ResumeRoom", "b-baseline");
        var secondSnapshot = await second.ClientMessage("RoomSnapshot", cb, route);
        Assert.Equal("Running", secondSnapshot.GetProperty("payload").GetProperty("status").GetString());
        if (beginDrain != null)
        { await beginDrain(); }

        var command = new
        {
            playerId = a,
            connection = ca,
            route,
            expectedTick = "0",
            requestSequence = "1",
            requestId = "move",
            command = new { type = "Move", unitId = 1, direction = "Right" }
        };
        await first.Send("RelayCommand", command);
        var reply = await first.ClientMessage("CommandResult", ca, route);
        var result = reply.GetProperty("payload");
        Assert.Equal("move", reply.GetProperty("requestId").GetString());
        Assert.Equal("Ok", result.GetProperty("code").GetString());
        Assert.True(result.GetProperty("accepted").GetBoolean());
        Assert.Equal("1", result.GetProperty("tick").GetString());
        JsonElement update = (await first.ClientMessage("StateUpdate", ca, route)).GetProperty("payload");
        JsonElement other = (await second.ClientMessage("StateUpdate", cb, route)).GetProperty("payload");
        Assert.True(JsonElement.DeepEquals(update, other));
        Assert.Equal("1", update.GetProperty("tick").GetString());
        Assert.Equal(1, update.GetProperty("observation").GetProperty("units")[0].GetProperty("x").GetInt32());
        await first.Send("RelayCommand", command);
        JsonElement replay = (await first.ClientMessage("CommandResult", ca, route)).GetProperty("payload");
        Assert.True(JsonElement.DeepEquals(result, replay));
        foreach (var (gateway, player, connection) in new[] { (first, a, ca), (second, b, cb) })
        {
            await RoomRequest(gateway, player, connection, "GetRoom", "after-retry");
            var snapshot = (await gateway.ClientMessage("RoomSnapshot", connection, route)).GetProperty("payload");
            Assert.Equal("1", snapshot.GetProperty("tick").GetString());
            Assert.True(JsonElement.DeepEquals(update.GetProperty("observation"), snapshot.GetProperty("observation")));
        }

        if (!leave)
        { return; }
        await RoomRequest(first, a, ca, "LeaveRoom", "leave");
        var notice = await lobby.Receive("MembershipLeft", "RoomClosed");
        var otherNotice = await lobby.Receive(notice.Type == "RoomClosed" ? "MembershipLeft" : "RoomClosed");
        var departure = notice.Type == "MembershipLeft" ? notice : otherNotice;
        var closed = notice.Type == "RoomClosed" ? notice : otherNotice;
        Assert.Equal(a, departure.Payload.GetProperty("playerId").GetGuid());
        Assert.True(JsonElement.DeepEquals(route, departure.Payload.GetProperty("route")));
        Assert.True(JsonElement.DeepEquals(route, closed.Payload.GetProperty("route")));
        Assert.Equal("PlayerLeft", closed.Payload.GetProperty("reason").GetString());
        // A query on the same connection completes while Lobby is withholding the leave receipt.
        // An early RoomLeft would arrive before this snapshot and fail the check.
        await RoomRequest(first, a, ca, "GetRoom", "before-release");
        var stillQueryable = await first.ClientMessage("RoomSnapshot", ca, route);
        Assert.Equal("before-release", stillQueryable.GetProperty("requestId").GetString());
        await lobby.Send("MembershipLeftAck", departure.Payload, departure.OperationId);
        var left = await first.ClientMessage("RoomLeft", ca, route);
        Assert.Equal("leave", left.GetProperty("requestId").GetString());
        if (beginDrain != null)
        { return; } // 最后一个房间关闭即完成自然排空。
        await RoomRequest(first, a, ca, "GetRoom", "closed-board");
        var retained = (await first.ClientMessage("RoomSnapshot", ca, route)).GetProperty("payload");
        Assert.Equal("Closed", retained.GetProperty("status").GetString());
        Assert.Equal("PlayerLeft", retained.GetProperty("endReason").GetString());
        Assert.Equal("1", retained.GetProperty("lastRequestSequence").GetString());
        Assert.True(JsonElement.DeepEquals(result, retained.GetProperty("lastCommandResult")));
        await RoomRequest(first, Guid.NewGuid(), ca, "GetRoom", "non-member");
        var denied = await first.ClientMessage("Error", ca, route);
        Assert.Equal("NotRoomMember", denied.GetProperty("payload").GetProperty("code").GetString());
        var staleElement = JsonSerializer.SerializeToElement(staleRoute);
        await first.Send("RoomRequest", new
        {
            playerId = a,
            connection = ca,
            route = staleElement,
            requestType = "GetRoom",
            requestId = "stale-room"
        });
        var staleBoard = await first.ClientMessage("Error", ca, staleElement);
        Assert.Equal("StaleRoute", staleBoard.GetProperty("payload").GetProperty("code").GetString());
        await RoomRequest(first, a, ca, "LeaveRoom", "leave");
        var leftAgain = await first.ClientMessage("RoomLeft", ca, route);
        Assert.True(JsonElement.DeepEquals(left, leftAgain));

        async Task Admit(Guid playerId, int seat)
        {
            var payload = new { membershipOperationId = Guid.NewGuid(), playerId, route };
            var member = await lobby.Exchange("AdmitPlayer", payload, "MembershipResult");
            Assert.Equal("Ok", member.GetProperty("code").GetString());
            Assert.Equal(seat, member.GetProperty("seat").GetInt32());
            Assert.True(JsonElement.DeepEquals(member, await lobby.Exchange("QueryMembership", payload, "MembershipResult")));
        }

        async Task Bind(Guid playerId, JsonElement connection)
        {
            var binding = await auth.Exchange("BindPlayer", new { playerId, route, connection }, "BindingResult");
            Assert.Equal("Ok", binding.GetProperty("code").GetString());
            Assert.True(JsonElement.DeepEquals(connection, binding.GetProperty("connection")));
        }

        Task<Guid> RoomRequest(GameWorkerTestPeer peer, Guid playerId, JsonElement connection, string requestType, string requestId) =>
            peer.Send("RoomRequest", new { playerId, connection, route, requestType, requestId });
    }

    private static JsonElement Connection(GameWorkerTestPeer gateway) => JsonSerializer.SerializeToElement(new
    {
        gatewayId = gateway.Local.ServiceId,
        gatewayBootId = gateway.Local.BootId,
        connectionId = Guid.NewGuid(),
        connectionGeneration = "1"
    });

    private static async Task VerifyReplay(string root, string roomDirectory, CancellationToken token)
    {
        var trace = JsonData.Parse(await File.ReadAllBytesAsync(Path.Combine(roomDirectory, "network-trace.json"), token));
        Assert.Equal(JsonValueKind.Null, trace.GetProperty("failure").ValueKind);
        Assert.Single(trace.GetProperty("submissions").EnumerateArray());
        var start = WorkerCommand(root, "replay", "--input", Path.Combine(roomDirectory, "replay.json"));
        using var replay = Process.Start(start)!;
        var stdout = replay.StandardOutput.ReadToEndAsync(token);
        var stderr = replay.StandardError.ReadToEndAsync(token);
        try
        {
            await replay.WaitForExitAsync(token);
            Assert.Equal(0, replay.ExitCode);
            Assert.Empty(await stderr);
            using var response = JsonDocument.Parse(await stdout);
            var result = response.RootElement;
            Assert.Equal("ReplayMatched", result.GetProperty("code").GetString());
            Assert.Equal(1, result.GetProperty("accepted").GetInt32());
            Assert.Equal(3, result.GetProperty("comparedCheckpoints").GetInt32());
            Assert.Equal(1, result.GetProperty("observation").GetProperty("units")[0].GetProperty("x").GetInt32());
        }
        finally
        {
            if (!replay.HasExited)
            { replay.Kill(entireProcessTree: true); }
            await replay.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    internal static ProcessStartInfo WorkerCommand(string root, params string[] args)
    {
        string build = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.Combine(root, "examples", "server", "GridGame", "AiNative.Examples.GameServer", "bin", build, "net10.0", "AiNative.Examples.GameServer.dll");
        Assert.True(File.Exists(dll), $"Expected built GameWorker executable at {dll}");
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add(dll);
        foreach (string arg in args)
        { info.ArgumentList.Add(arg); }
        return info;
    }
}
