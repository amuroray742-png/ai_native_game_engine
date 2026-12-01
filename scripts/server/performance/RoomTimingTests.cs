using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Performance;

[Collection("Server performance")]
public sealed class RoomTimingTests
{
    [Fact]
    public async Task CompareFirstAndRepeatedRoomsOnTheSameClients()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var cluster = new GatewayProcessCluster(limit.Token);
        await cluster.StartAsync();
        var rows = new List<object>();
        try
        {
            // Warm the driver and the service path with a separate pair.
            for (int pair = -1; pair < 6; pair++)
            {
                await using var a = new GatewayTestClientProcess(cluster.Root, limit.Token);
                await using var b = new GatewayTestClientProcess(cluster.Root, limit.Token);
                for (int game = 0; game < 3; game++)
                {
                    await Task.WhenAll(Login(a, cluster.Port("gateway-1")), Login(b, cluster.Port("gateway-2")));
                    var created = await Timed(a, "CreateRoom", new { gameId = "grid-game", gameVersion = "1" }, "RoomSnapshot");
                    var match = created.GetProperty("match");
                    var joined = await Timed(b, "JoinRoom", new { match }, "RoomSnapshot");
                    Assert.Equal("Running", joined.GetProperty("status").GetString());
                    await a.WaitAsync("RoomStatus", status: "Running");
                    var moved = await Timed(a, "SubmitCommand", new { match, requestSequence = "1", expectedTick = "0",
                        command = new { type = "Move", unitId = 1, direction = "Right" } }, "CommandResult");
                    Assert.Equal("Ok", moved.GetProperty("code").GetString());
                    Assert.Equal("1", moved.GetProperty("tick").GetString());
                    await a.SendAsync("LeaveRoom", "leave", new { match });
                    await a.WaitAsync("RoomLeft", "leave");
                    await Task.WhenAll(a.DisconnectAsync(), b.DisconnectAsync());

                    async Task<JsonElement> Timed(GatewayTestClientProcess client, string operation, object payload, string response)
                    {
                        long start = Stopwatch.GetTimestamp();
                        await client.SendAsync(operation, "request", payload);
                        long sent = Stopwatch.GetTimestamp();
                        var reply = await client.WaitAsync(response, "request");
                        long done = Stopwatch.GetTimestamp();
                        if (pair >= 0)
                        {
                            rows.Add(new { pair, game, operation, sendMs = Stopwatch.GetElapsedTime(start, sent).TotalMilliseconds,
                                replyMs = Stopwatch.GetElapsedTime(sent, done).TotalMilliseconds,
                                totalMs = Stopwatch.GetElapsedTime(start, done).TotalMilliseconds });
                        }
                        return reply;
                    }
                }
            }
        }
        finally
        {
            PerformanceEvidence.Write("room-timing", rows);
        }
    }

    private static async Task Login(GatewayTestClientProcess client, int port)
    {
        await client.ConnectAsync(port);
        await client.HelloAsync("hello", false);
        await client.WaitAsync("Welcome", "hello");
    }
}
