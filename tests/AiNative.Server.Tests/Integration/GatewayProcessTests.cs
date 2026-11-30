using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Server.Tests.Integration;

[Collection(nameof(ServerProcessCollection))]
public sealed class GatewayProcessTests
{
    [Fact]
    public async Task LostReplyCrossGatewayRecoveryRestartAndWorkerLinkRecoveryNeverRepeatTick()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync();
        await using var owner = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var witness = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await owner.ConnectAsync(cluster.ClientLink.Port);
        await owner.HelloAsync("hello-owner", resume: false);
        var welcome = await owner.WaitAsync("Welcome", "hello-owner");
        Guid player = welcome.GetProperty("playerId").GetGuid();
        long generation = Counter(welcome, "connectionGeneration");
        Assert.Equal(JsonValueKind.Null, welcome.GetProperty("activeMatch").ValueKind);
        await owner.SendAsync("CreateRoom", "create", new { gameId = "grid-game", gameVersion = "1" });
        var created = await owner.WaitAsync("RoomSnapshot", "create");
        Assert.Equal(0, created.GetProperty("seat").GetInt32());
        var match = created.GetProperty("match");

        await witness.ConnectAsync(cluster.Port("gateway-2"));
        await witness.HelloAsync("hello-witness", resume: false);
        await witness.WaitAsync("Welcome", "hello-witness");
        await witness.SendAsync("JoinRoom", "join", new { match });
        var joined = await witness.WaitAsync("RoomSnapshot", "join");
        Assert.Equal(1, joined.GetProperty("seat").GetInt32());
        Assert.Equal("Running", joined.GetProperty("status").GetString());
        await owner.WaitAsync("RoomStatus", status: "Running");

        // 先封住 Gateway 1 → 客户端方向，再提交。第二位玩家的更新证明此命令已执行。
        cluster.ClientLink.DropReplies();
        var move = new { match, requestSequence = "1", expectedTick = "0", command = new { type = "Move", unitId = 1, direction = "Right" } };
        await owner.SendAsync("SubmitCommand", "lost-result", move);
        var update = await witness.WaitAsync("StateUpdate");
        Assert.Equal("1", update.GetProperty("tick").GetString());
        Assert.Equal("1", update.GetProperty("inputSequence").GetString());
        JsonElement board = update.GetProperty("observation");
        Assert.Equal(1, board.GetProperty("units")[0].GetProperty("x").GetInt32());

        await cluster.CrashGatewayOneAsync();
        await witness.WaitAsync("RoomStatus", status: "WaitingForReconnect");
        await ResumeAndRepeatAsync(cluster.Port("gateway-2"), "cross");
        await cluster.RestartGatewayOneAsync();
        await ResumeAndRepeatAsync(cluster.Port("gateway-1"), "restart");

        // 仅中断 Gateway 1 到原 Worker 的认证链路，客户端链路、Gateway 2 和控制服务仍然在线。
        cluster.WorkerLink.Cut();
        await witness.WaitAsync("RoomStatus", status: "WaitingForReconnect");
        await cluster.WorkerLink.RestoreAsync(deadline.Token);
        await ResumeAndRepeatAsync(cluster.Port("gateway-1"), "partition");
        await witness.SendAsync("GetRoom", "final", new { match });
        var final = await witness.WaitAsync("RoomSnapshot", "final");
        Assert.Equal("1", final.GetProperty("tick").GetString());
        Assert.True(JsonElement.DeepEquals(board, final.GetProperty("observation")));

        var attack = new { type = "Attack", unitId = 1, targetId = 2 };
        var end = new { type = "EndTurn" };
        await Act(owner, "strike", "2", "1", attack);
        await Act(owner, "end-a", "3", "2", end);
        await Act(witness, "end-b", "1", "3", end);
        await Act(owner, "win", "4", "4", attack);
        var terminal = await owner.WaitAsync("StateUpdate", status: "Finished");
        Assert.Equal("A", terminal.GetProperty("observation").GetProperty("winner").GetString());
        await owner.SendAsync("LeaveRoom", "leave", new { match });
        await owner.WaitAsync("RoomLeft", "leave");
        var idle = await owner.ReconnectAsync(cluster.Port("gateway-2"), "after-leave");
        Assert.Equal(JsonValueKind.Null, idle.GetProperty("activeMatch").ValueKind);
        await owner.SendAsync("CreateRoom", "next-room", new { gameId = "grid-game", gameVersion = "1" });
        var next = await owner.WaitAsync("RoomSnapshot", "next-room");
        Assert.NotEqual(match.GetProperty("roomId").GetGuid(), next.GetProperty("match").GetProperty("roomId").GetGuid());

        async Task Act(GatewayTestClientProcess client, string id, string requestSequence, string expectedTick, object command)
        {
            await client.SendAsync("SubmitCommand", id, new { match, requestSequence, expectedTick, command });
            var result = await client.WaitAsync("CommandResult", id);
            Assert.Equal("Ok", result.GetProperty("code").GetString());
        }

        async Task ResumeAndRepeatAsync(int port, string step)
        {
            JsonElement resumed = await owner.ReconnectAsync(port, "hello-" + step);
            Assert.Equal(player, resumed.GetProperty("playerId").GetGuid());
            Assert.True(JsonElement.DeepEquals(match, resumed.GetProperty("activeMatch")));
            long nextGeneration = Counter(resumed, "connectionGeneration");
            Assert.True(nextGeneration > generation);
            generation = nextGeneration;
            await owner.SendAsync("ResumeRoom", "resume-" + step, new { match });
            JsonElement baseline = await owner.WaitAsync("RoomSnapshot", "resume-" + step);
            Assert.True(JsonElement.DeepEquals(match, baseline.GetProperty("match")));
            Assert.Equal("Running", baseline.GetProperty("status").GetString());
            Assert.Equal(0, baseline.GetProperty("seat").GetInt32());
            Assert.Equal("1", baseline.GetProperty("tick").GetString());
            Assert.Equal("1", baseline.GetProperty("lastRequestSequence").GetString());
            Assert.True(JsonElement.DeepEquals(board, baseline.GetProperty("observation")));
            JsonElement cached = baseline.GetProperty("lastCommandResult");
            await owner.SendAsync("SubmitCommand", "retry-" + step, move);
            JsonElement replay = await owner.WaitAsync("CommandResult", "retry-" + step);
            Assert.Equal("Ok", replay.GetProperty("code").GetString());
            Assert.True(replay.GetProperty("consumed").GetBoolean());
            Assert.Equal("1", replay.GetProperty("tick").GetString());
            Assert.Equal("1", replay.GetProperty("inputSequence").GetString());
            Assert.True(JsonElement.DeepEquals(cached, replay));
            await witness.WaitAsync("RoomStatus", status: "Running");
        }
    }

    [Fact]
    public async Task ExistingRoomCanResumeOnDrainingWorkersAndGatewayExitsWithStdinOpen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync();
        await using var owner = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await owner.ConnectAsync(cluster.Port("gateway-1"));
        await owner.HelloAsync("first", resume: false);
        var welcome = await owner.WaitAsync("Welcome", "first");
        await owner.SendAsync("CreateRoom", "create", new { gameId = "grid-game", gameVersion = "1" });
        var initial = await owner.WaitAsync("RoomSnapshot", "create");
        var match = initial.GetProperty("match");

        await cluster.DrainRoleAsync("worker-1");
        await cluster.DrainRoleAsync("worker-2");
        await cluster.WaitUnavailableAsync("gateway-2");
        await cluster.CrashGatewayOneAsync();
        await cluster.RestartGatewayOneAsync(waitForReady: false);
        var restored = await owner.ReconnectAsync(cluster.Port("gateway-1"), "restore");
        Assert.Equal(welcome.GetProperty("playerId").GetGuid(), restored.GetProperty("playerId").GetGuid());
        await owner.SendAsync("ResumeRoom", "baseline", new { match });
        Assert.True(JsonElement.DeepEquals(match, (await owner.WaitAsync("RoomSnapshot", "baseline")).GetProperty("match")));
        await using var newcomer = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await newcomer.ConnectAsync(cluster.Port("gateway-1"));
        await newcomer.HelloAsync("new-login", resume: false);
        var rejected = await newcomer.WaitAsync("Error", "new-login");
        Assert.Equal("ServiceUnavailable", rejected.GetProperty("code").GetString());
        await newcomer.DisconnectAsync();
        await cluster.DrainRoleAsync("gateway-1");
        Assert.Equal("GatewayDraining", (await owner.WaitAsync("ServiceStatus")).GetProperty("code").GetString());
        await owner.DisconnectAsync();
        await cluster.WaitCleanExitAsync("gateway-1");
    }

    private static long Counter(JsonElement payload, string key) =>
        long.Parse(payload.GetProperty(key).GetString()!, CultureInfo.InvariantCulture);
}
