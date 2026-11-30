using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Performance;

[CollectionDefinition("Server performance", DisableParallelization = true)]
public sealed class PerformanceCollection { }

[Collection("Server performance")]
public sealed class RoomTurnoverTests
{
    [Fact]
    public async Task OneThreadWorkersRecycleRoomsThroughoutMeasuredWindow()
    {
        const int cycles = 20;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync(workerRoomThreads: 1);
        await using var owner = new GatewayTestClientProcess(cluster.Root, deadline.Token);
        await owner.ConnectAsync(cluster.Port("gateway-1"));
        await owner.HelloAsync("login", false);
        await owner.WaitAsync("Welcome", "login");
        var ids = new HashSet<Guid>();
        var delays = new List<double>();
        await CycleAsync();
        await cluster.MeasureAsync("metrics-start", "metrics-started");
        var window = Stopwatch.StartNew();
        for (int slot = 0; slot < cycles; slot++)
        {
            var until = TimeSpan.FromSeconds(slot) - window.Elapsed;
            if (until > TimeSpan.Zero)
            { await Task.Delay(until, deadline.Token); }
            var start = Stopwatch.GetTimestamp();
            await CycleAsync();
            delays.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        var remaining = TimeSpan.FromSeconds(cycles) - window.Elapsed;
        if (remaining > TimeSpan.Zero)
        { await Task.Delay(remaining, deadline.Token); }
        var roles = await cluster.MeasureAsync("metrics-stop", "metrics-stopped");
        PerformanceEvidence.Write("s5-room-turnover", new
        {
            warmupCycles = 1,
            plannedCycles = cycles,
            completedCycles = delays.Count,
            elapsedMs = window.Elapsed.TotalMilliseconds,
            roomsPerWorkerLimit = 1,
            createToLeaveMs = PerformanceEvidence.Percentiles(delays),
            roles
        });

        async Task CycleAsync()
        {
            await owner.SendAsync("CreateRoom", "create", new { gameId = "grid-game", gameVersion = "1" });
            var match = (await owner.WaitAsync("RoomSnapshot", "create")).GetProperty("match");
            Assert.True(ids.Add(match.GetProperty("roomId").GetGuid()));
            await owner.SendAsync("LeaveRoom", "leave", new { match });
            await owner.WaitAsync("RoomLeft", "leave");
        }
    }
}
