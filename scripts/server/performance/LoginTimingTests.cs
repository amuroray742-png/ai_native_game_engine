using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Performance;

[Collection("Server performance")]
public sealed class LoginTimingTests
{
    [Fact]
    public async Task CompareFirstAndRepeatedGuestLoginsOnTheSameClient()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var cluster = new GatewayProcessCluster(limit.Token);
        await cluster.StartAsync();
        int port = cluster.Port("gateway-1");
        var rows = new List<object>();
        try
        {
            // Warm the service path and the driver's pipe/JSON operations before measuring new clients.
            for (int clientIndex = -1; clientIndex < 6; clientIndex++)
            {
                await using var client = new GatewayTestClientProcess(cluster.Root, limit.Token);
                for (int login = 0; login < 3; login++)
                {
                    long start = Stopwatch.GetTimestamp();
                    await client.ConnectAsync(port);
                    long connected = Stopwatch.GetTimestamp();
                    await client.HelloAsync("hello", false);
                    long sent = Stopwatch.GetTimestamp();
                    var welcome = await client.WaitAsync("Welcome", "hello");
                    long done = Stopwatch.GetTimestamp();
                    Assert.NotEqual(Guid.Empty, welcome.GetProperty("playerId").GetGuid());
                    if (clientIndex >= 0)
                    {
                        rows.Add(new { clientIndex, login, connectMs = Ms(start, connected),
                            helloMs = Ms(connected, sent), welcomeMs = Ms(sent, done), totalMs = Ms(start, done) });
                    }
                    await client.DisconnectAsync();
                }
            }
        }
        finally
        {
            PerformanceEvidence.Write("login-timing", rows);
        }
    }

    private static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
}
