using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Server.Tests.Integration;

[Collection(nameof(ServerProcessCollection))]
public sealed class WorkerPartitionTests
{
    [Fact]
    public async Task UnreconciledWorkerExitsAndOtherWorkerStillAcceptsRooms()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync(proxyWorkerControl: true);
        cluster.LobbyLink!.Cut();
        await cluster.WaitWorkerControlExpiryAsync();
        await using var client = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await client.ConnectAsync(cluster.Port("gateway-2"));
        await client.HelloAsync("fresh", false);
        await client.WaitAsync("Welcome", "fresh");
        await client.SendAsync("CreateRoom", "healthy", new { gameId = "grid-game", gameVersion = "1" });
        Assert.Equal(0, (await client.WaitAsync("RoomSnapshot", "healthy")).GetProperty("seat").GetInt32());
    }

    [Fact]
    public async Task SameWorkerResumesOnlyAfterReconciliationAndRetainsCommandSequence()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync(proxyWorkerControl: true);
        await using var a = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await using var b = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        foreach (var client in new[] { a, b })
        {
            await client.ConnectAsync(cluster.Port("gateway-1"));
            await client.HelloAsync("login", false);
            await client.WaitAsync("Welcome", "login");
        }
        await a.SendAsync("CreateRoom", "create", new { gameId = "grid-game", gameVersion = "1" });
        var match = (await a.WaitAsync("RoomSnapshot", "create")).GetProperty("match");
        await b.SendAsync("JoinRoom", "join", new { match });
        await b.WaitAsync("RoomSnapshot", "join");
        await a.WaitAsync("RoomStatus", status: "Running");
        var move = new { match, requestSequence = "1", expectedTick = "0", command = new { type = "Move", unitId = 1, direction = "Right" } };
        cluster.LobbyLink!.Cut();
        Assert.Equal("ControlUnavailable", (await a.WaitAsync("ServiceStatus")).GetProperty("code").GetString());
        await a.SendAsync("SubmitCommand", "paused", move);
        var denied = await a.WaitAsync("CommandResult", "paused");
        Assert.Equal("ControlUnavailable", denied.GetProperty("code").GetString());
        await cluster.LobbyLink.RestoreAsync(deadline.Token);
        Assert.Equal("ControlAvailable", (await a.WaitAsync("ServiceStatus")).GetProperty("code").GetString());
        await a.SendAsync("SubmitCommand", "move", move);
        var committed = await a.WaitAsync("CommandResult", "move");
        Assert.Equal("Ok", committed.GetProperty("code").GetString());
        var witnessed = await b.WaitAsync("StateUpdate");
        Assert.Equal("1", witnessed.GetProperty("tick").GetString());
        await a.SendAsync("SubmitCommand", "retry", move);
        Assert.True(JsonElement.DeepEquals(committed, await a.WaitAsync("CommandResult", "retry")));
    }
}
