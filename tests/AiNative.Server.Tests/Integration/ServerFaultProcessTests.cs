using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Server.Tests.Integration;

[Collection(nameof(ServerProcessCollection))]
public sealed class ServerFaultProcessTests
{
    private static readonly object Create = new { gameId = "grid-game", gameVersion = "1" };

    [Fact]
    public async Task LostWorkerEndsOnlyItsRoomsAndReplacementStartsFresh()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync(workerRoomThreads: 1);
        await using var lostOwner = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var survivor = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var opponent = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var outsider = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        var oldLogin = await Login(lostOwner, cluster.Port("gateway-1"));
        var lost = await CreateRoom(lostOwner);
        await Login(survivor, cluster.Port("gateway-2"));
        var healthy = await CreateRoom(survivor);
        Assert.NotEqual(lost.GetProperty("roomId").GetGuid(), healthy.GetProperty("roomId").GetGuid());
        await Login(opponent, cluster.Port("gateway-1"));
        await opponent.SendAsync("JoinRoom", "join", new { match = healthy });
        await opponent.WaitAsync("RoomSnapshot", "join");
        await survivor.WaitAsync("RoomStatus", status: "Running");
        await Login(outsider, cluster.Port("gateway-2"));

        await cluster.CrashRoleAsync("worker-1");
        var unavailable = await lostOwner.WaitAsync("ServiceStatus");
        Assert.Equal("ServiceUnavailable", unavailable.GetProperty("code").GetString());
        Assert.True(JsonElement.DeepEquals(lost, unavailable.GetProperty("match")));
        await survivor.SendAsync("SubmitCommand", "move", new
        {
            match = healthy,
            requestSequence = "1",
            expectedTick = "0",
            command = new { type = "Move", unitId = 1, direction = "Right" }
        });
        Assert.Equal("1", (await survivor.WaitAsync("CommandResult", "move")).GetProperty("tick").GetString());
        var witnessed = await opponent.WaitAsync("StateUpdate");
        Assert.Equal(1, witnessed.GetProperty("observation").GetProperty("units")[0].GetProperty("x").GetInt32());

        // Lobby 有 30 秒失联窗口。用公开请求观察 Lost，期间另一个 Worker 持续提供同一房间的状态。
        while (true)
        {
            await outsider.SendAsync("JoinRoom", "probe", new { match = lost });
            var refusal = await outsider.WaitAsync("Error", "probe");
            string? code = refusal.GetProperty("code").GetString();
            if (code == "RoomNotFound")
            { break; }
            if (code == "OutcomeUnknown")
            { await outsider.ReconnectAsync(cluster.Port("gateway-2"), "retry-probe-login"); }
            else
            { Assert.Contains(code, new[] { "ControlUnavailable", "ServiceUnavailable", "Busy" }); }
            foreach (var client in new[] { survivor, opponent })
            {
                await client.SendAsync("GetRoom", "healthy", new { match = healthy });
                var snapshot = await client.WaitAsync("RoomSnapshot", "healthy");
                Assert.Equal("1", snapshot.GetProperty("tick").GetString());
                Assert.Equal("Running", snapshot.GetProperty("status").GetString());
            }
            await Task.Delay(500, deadline.Token);
        }

        await cluster.RestartRoleAsync("worker-1");
        var welcome = await lostOwner.ReconnectAsync(cluster.Port("gateway-2"), "relogin");
        Assert.Equal(oldLogin.GetProperty("playerId").GetGuid(), welcome.GetProperty("playerId").GetGuid());
        Assert.Equal(JsonValueKind.Null, welcome.GetProperty("activeMatch").ValueKind);
        await lostOwner.SendAsync("JoinRoom", "lost", new { match = lost });
        Assert.Equal("RoomLost", (await lostOwner.WaitAsync("Error", "lost")).GetProperty("code").GetString());
        // Worker 注册早于各网关完成重连。
        var fresh = await CreateRoomWithRecovery(lostOwner, cluster.Port("gateway-2"));
        Assert.NotEqual(lost.GetProperty("roomId").GetGuid(), fresh.GetProperty("roomId").GetGuid());
        await survivor.SendAsync("SubmitCommand", "end", new
        {
            match = healthy,
            requestSequence = "2",
            expectedTick = "1",
            command = new { type = "EndTurn" }
        });
        var continued = await survivor.WaitAsync("CommandResult", "end");
        Assert.Equal("Ok", continued.GetProperty("code").GetString());
        Assert.Equal("2", continued.GetProperty("tick").GetString());
        Assert.Equal("2", (await opponent.WaitAsync("StateUpdate")).GetProperty("tick").GetString());
    }

    [Theory]
    [InlineData("auth-1")]
    [InlineData("lobby-1")]
    public async Task RestartAfterControlLossFencesOldTokenAndRoom(string control)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync();
        await using var owner = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        var oldLogin = await Login(owner, cluster.Port("gateway-1"));
        var oldMatch = await CreateRoom(owner);
        await cluster.RestartAfterControlCrashAsync(control);
        await owner.ConnectAsync(cluster.Port("gateway-1"));
        await owner.HelloAsync("expired", resume: true);
        Assert.Equal("SessionExpired", (await owner.WaitAsync("Error", "expired")).GetProperty("code").GetString());
        var fresh = await Login(owner, cluster.Port("gateway-2"));
        Assert.NotEqual(oldLogin.GetProperty("controlEpoch").GetGuid(), fresh.GetProperty("controlEpoch").GetGuid());
        Assert.NotEqual(oldLogin.GetProperty("playerId").GetGuid(), fresh.GetProperty("playerId").GetGuid());
        await owner.SendAsync("JoinRoom", "stale", new { match = oldMatch });
        Assert.Equal("StaleRoute", (await owner.WaitAsync("Error", "stale")).GetProperty("code").GetString());
        var newMatch = await CreateRoom(owner);
        Assert.Equal(fresh.GetProperty("controlEpoch").GetGuid(), newMatch.GetProperty("controlEpoch").GetGuid());
    }

    [Fact]
    public async Task FullWorkersRejectNewRoomThenAdmitAfterPreviousRoomCloses()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync(workerRoomThreads: 1);
        await using var a = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var b = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var waiting = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await Login(a, cluster.Port("gateway-1"));
        var retiring = await CreateRoomWithRecovery(a, cluster.Port("gateway-1"));
        await Login(b, cluster.Port("gateway-2"));
        var active = await CreateRoomWithRecovery(b, cluster.Port("gateway-2"));
        await Login(waiting, cluster.Port("gateway-1"));
        await waiting.SendAsync("CreateRoom", "full", Create);
        Assert.Equal("Busy", (await waiting.WaitAsync("Error", "full")).GetProperty("code").GetString());

        await a.SendAsync("LeaveRoom", "release", new { match = retiring });
        await a.WaitAsync("RoomLeft", "release");
        while (true)
        {
            await waiting.SendAsync("CreateRoom", "retry", Create);
            var reply = await waiting.WaitResponseAsync("retry");
            var payload = reply.GetProperty("payload");
            if (reply.GetProperty("type").GetString() == "RoomSnapshot")
            {
                Assert.NotEqual(retiring.GetProperty("roomId").GetGuid(), payload.GetProperty("match").GetProperty("roomId").GetGuid());
                break;
            }
            Assert.Equal("Error", reply.GetProperty("type").GetString());
            Assert.Equal("Busy", payload.GetProperty("code").GetString());
            await Task.Delay(150, deadline.Token);
        }
        await b.SendAsync("GetRoom", "still-open", new { match = active });
        Assert.True(JsonElement.DeepEquals(active, (await b.WaitAsync("RoomSnapshot", "still-open")).GetProperty("match")));
    }

    private static async Task<JsonElement> Login(GatewayTestClientProcess client, int port)
    {
        await client.ConnectAsync(port);
        await client.HelloAsync("login", resume: false);
        return await client.WaitAsync("Welcome", "login");
    }

    private static async Task<JsonElement> CreateRoom(GatewayTestClientProcess client)
    {
        await client.SendAsync("CreateRoom", "create", Create);
        return (await client.WaitAsync("RoomSnapshot", "create")).GetProperty("match");
    }

    private static async Task<JsonElement> CreateRoomWithRecovery(GatewayTestClientProcess client, int port)
    {
        await client.SendAsync("CreateRoom", "create", Create);
        var reply = await client.WaitResponseAsync("create");
        var payload = reply.GetProperty("payload");
        if (reply.GetProperty("type").GetString() == "RoomSnapshot")
        { return payload.GetProperty("match"); }

        Assert.Equal("Error", reply.GetProperty("type").GetString());
        Assert.Contains(payload.GetProperty("code").GetString(),
            new[] { "OutcomeUnknown", "ServiceUnavailable", "ControlUnavailable" });
        // 链路错误可能发生在入席提交后。重连读取原关联，确认空闲后才再提交一次创建。
        var welcome = await client.ReconnectAsync(port, "recover-admission");
        var match = welcome.GetProperty("activeMatch");
        if (match.ValueKind == JsonValueKind.Null)
        { return await CreateRoom(client); }

        await client.SendAsync("ResumeRoom", "recovered-baseline", new { match });
        var baseline = await client.WaitAsync("RoomSnapshot", "recovered-baseline");
        Assert.True(JsonElement.DeepEquals(match, baseline.GetProperty("match")));
        return match;
    }
}
