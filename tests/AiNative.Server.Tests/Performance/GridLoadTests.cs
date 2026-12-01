using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Performance;

[Collection("Server performance")]
public sealed class GridLoadTests
{
    private sealed record Room(GatewayTestClientProcess A, GatewayTestClientProcess B, Guid Player, JsonElement Match);

    [Fact]
    public async Task SteppedRoomsMixedReadersAndConcurrentRecoveryPreserveResults()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var cluster = new GatewayProcessCluster(deadline.Token);
        await cluster.StartAsync();
        int first = cluster.Port("gateway-1"), second = cluster.Port("gateway-2");
        var clients = new List<GatewayTestClientProcess>();
        var rooms = new List<Room>();
        var timings = new ConcurrentDictionary<string, ConcurrentBag<double>>();
        var phases = new List<object>();
        var reconnectDelays = new ConcurrentBag<int>();
        Dictionary<string, JsonElement>? metrics = null;
        string phase = "warmup";
        string? failure = null;
        var move = new { type = "Move", unitId = 1, direction = "Right" };
        try
        {
            // 先用单独的两人对局预热进程与房间路径，测量窗口不含集群启动。
            Room warm = await CreatePairAsync(record: false);
            await Submit(warm, "warm");
            await Close(warm);
            await warm.A.DisconnectAsync();
            await warm.B.DisconnectAsync();
            phase = "metrics-start";
            await cluster.MeasureAsync("metrics-start", "metrics-started");
            foreach (int count in new[] { 1, 2, 4 })
            {
                phase = $"create-rooms-{count}";
                while (rooms.Count < count)
                { rooms.Add(await CreatePairAsync(record: true)); }
                for (int round = 1; round <= 2; round++)
                {
                    // 每房 A 发 GetRoom；B 保持登录且不主动读取。最大阶梯额外延迟一条活跃连接的读取。
                    phase = $"get-room-{count}-round-{round}";
                    const int slots = 12;
                    Task<JsonElement>[] reads = rooms.Select((room, index) => room.A.LoadAsync("GetRoom",
                        new { match = room.Match }, frames: slots, perSecond: 12,
                        readDelayMs: count == 4 && index == 0 ? 180 : 0)).ToArray();
                    JsonElement[] series;
                    try
                    { series = await Task.WhenAll(reads); }
                    finally
                    {
                        // 某个 CLI 失联时仍保存同轮已返回的报告，未返回的计划量单列为未知。
                        var reports = new List<JsonElement>();
                        foreach (var read in reads.Where(task => task.IsCompletedSuccessfully))
                        { reports.Add(await read); }
                        phases.Add(new
                        {
                            rooms = count,
                            clients = count * 2,
                            round,
                            planned = count * slots,
                            plannedWithoutReport = (count - reports.Count) * slots,
                            streams = reports,
                            successfulLatency = PerformanceEvidence.Percentiles(reports.SelectMany(s => s.GetProperty("latencyMs")
                                .EnumerateArray().Select(item => item.GetDouble()))),
                            fromScheduledArrival = PerformanceEvidence.Percentiles(reports.SelectMany(s => s.GetProperty("scheduleToReplyMs")
                                .EnumerateArray().Select(item => item.GetDouble())))
                        });
                    }
                    foreach (var s in series)
                    {
                        int errors = s.GetProperty("rejected").EnumerateObject().Sum(p => p.Value.GetInt32());
                        int successes = s.GetProperty("latencyMs").GetArrayLength();
                        JsonElement frameBytes = s.GetProperty("requestFrameBytes");
                        CheckStream(frameBytes.GetArrayLength() == s.GetProperty("sent").GetInt32() &&
                            frameBytes.EnumerateArray().All(item => item.GetInt32() > sizeof(int)), "MissingFrameSizes");
                        int failed = s.GetProperty("failed").GetInt32(), timeouts = s.GetProperty("timedOut").GetInt32();
                        CheckStream(slots == successes + errors + failed + timeouts + s.GetProperty("unsent").GetInt32(), "UnaccountedSlots");
                        CheckStream(s.GetProperty("protocolFailed").GetInt32() == 0, "InvalidResponse");
                        CheckStream(failed == 0, "TransportFailure");
                        CheckStream(timeouts == 0, "ResponseTimeout");
                        CheckStream(errors == 0, "RejectedRequest");
                        CheckStream(successes > 0, "NoSuccessfulResponse");
                    }
                }
            }
            phase = "submit-move";
            var results = await Task.WhenAll(rooms.Select(room => Submit(room, "move")));
            await Task.WhenAll(rooms.Select(room => room.A.DisconnectAsync()));
            phase = "reconnect-and-retry";
            await Task.WhenAll(rooms.Select(async (room, i) =>
            {
                await using var relay = new GatewayTestRelay(second);
                relay.Cut();
                var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                long start = Stopwatch.GetTimestamp();
                Task<JsonElement> recovering = room.A.ReconnectAsync(relay.Port, "restore", delay =>
                {
                    reconnectDelays.Add(delay);
                    retry.TrySetResult();
                });
                // 首次失败后才恢复这条路径，确保真实覆盖退避与跨 Gateway 认证。
                await Task.WhenAny(recovering, retry.Task).WaitAsync(deadline.Token);
                if (recovering.IsCompleted)
                { await recovering; }
                Assert.True(retry.Task.IsCompletedSuccessfully);
                await relay.RestoreAsync(deadline.Token);
                JsonElement resumed = await recovering;
                Assert.Equal(room.Player, resumed.GetProperty("playerId").GetGuid());
                Assert.Equal("2", resumed.GetProperty("connectionGeneration").GetString());
                await room.A.SendAsync("ResumeRoom", "baseline", new { match = room.Match });
                JsonElement baseline = await room.A.WaitAsync("RoomSnapshot", "baseline");
                Assert.Equal("1", baseline.GetProperty("tick").GetString());
                Assert.True(JsonElement.DeepEquals(results[i], baseline.GetProperty("lastCommandResult")));
                Record("reconnectToBaseline", start);
                JsonElement replay = await Submit(room, "retry");
                Assert.True(JsonElement.DeepEquals(results[i], replay));
                await Close(room);
            }));
            await Task.WhenAll(rooms.Select(room => room.B.DisconnectAsync()));
            phase = "metrics-stop";
            metrics = await cluster.MeasureAsync("metrics-stop", "metrics-stopped");
            Assert.Equal(6, metrics.Count);
            foreach (var stage in new[] { "server.encode", "server.frame.write", "server.actor.wait",
                         "server.room.advance", "server.gateway.reply.write" })
            {
                Assert.True(metrics.Values.SelectMany(role => role.GetProperty("stages").GetProperty(stage).EnumerateArray())
                    .Sum(bucket => bucket.GetInt64()) > 0, stage);
            }
            phase = "completed";
        }
        catch (Exception error)
        {
            failure ??= error.GetType().Name;
            throw;
        }
        finally
        {
            try
            {
                PerformanceEvidence.Write("s5-grid-load", new
                {
                    phase,
                    failure,
                    warmupRooms = 1,
                    repetitionsPerStep = 2,
                    internalTransport = "mutual TLS",
                    publicTransport = "TCP",
                    outcomes = timings.ToDictionary(k => k.Key,
                    v => PerformanceEvidence.Percentiles(v.Value)),
                    expected = new { login = 8, create = 4, join = 4, move = 4, retry = 4, reconnectToBaseline = 4, leave = 4 },
                    reconnectBackoffMs = reconnectDelays,
                    phases,
                    roles = metrics
                });
            }
            finally
            {
                foreach (GatewayTestClientProcess client in clients)
                { await client.DisposeAsync(); }
            }
        }

        void CheckStream(bool condition, string reason)
        {
            if (condition)
            { return; }
            failure = reason;
            Assert.Fail(reason);
        }

        void Record(string operation, long start) =>
            timings.GetOrAdd(operation, _ => new()).Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

        async Task<Room> CreatePairAsync(bool record)
        {
            var a = new GatewayTestClientProcess(cluster.Root, deadline.Token);
            clients.Add(a);
            var b = new GatewayTestClientProcess(cluster.Root, deadline.Token);
            clients.Add(b);
            var players = await Task.WhenAll(Login(a, first), Login(b, second));
            long start = Stopwatch.GetTimestamp();
            await a.SendAsync("CreateRoom", "create", new { gameId = "grid-game", gameVersion = "1" });
            JsonElement match = (await a.WaitAsync("RoomSnapshot", "create")).GetProperty("match");
            if (record)
            { Record("create", start); }
            start = Stopwatch.GetTimestamp();
            await b.SendAsync("JoinRoom", "join", new { match });
            Assert.Equal("Running", (await b.WaitAsync("RoomSnapshot", "join")).GetProperty("status").GetString());
            if (record)
            { Record("join", start); }
            await a.WaitAsync("RoomStatus", status: "Running");
            return new Room(a, b, players[0], match);

            async Task<Guid> Login(GatewayTestClientProcess client, int port)
            {
                long started = Stopwatch.GetTimestamp();
                await client.ConnectAsync(port);
                await client.HelloAsync("hello", false);
                var reply = await client.WaitAsync("Welcome", "hello");
                if (record)
                { Record("login", started); }
                return reply.GetProperty("playerId").GetGuid();
            }
        }

        async Task<JsonElement> Submit(Room room, string id)
        {
            long started = Stopwatch.GetTimestamp();
            await room.A.SendAsync("SubmitCommand", id, new { match = room.Match, requestSequence = "1", expectedTick = "0", command = move });
            var result = await room.A.WaitAsync("CommandResult", id);
            Assert.Equal("Ok", result.GetProperty("code").GetString());
            Assert.Equal("1", result.GetProperty("tick").GetString());
            if (id != "warm")
            { Record(id, started); }
            return result;
        }

        async Task Close(Room room)
        {
            long started = Stopwatch.GetTimestamp();
            await room.A.SendAsync("LeaveRoom", "leave", new { match = room.Match });
            await room.A.WaitAsync("RoomLeft", "leave");
            if (rooms.Contains(room))
            { Record("leave", started); }
        }
    }
}
