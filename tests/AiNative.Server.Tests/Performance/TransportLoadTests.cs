using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Integration;
using AiNative.Server.Tests.Transport;
using AiNative.Server.Transport;
using Xunit;

namespace AiNative.Server.Tests.Performance;

[Collection("Server performance")]
public sealed class TransportLoadTests
{
    [Fact]
    public async Task FullHotRouteLeavesCapacityForSparseRouteAndControlAcrossMutualTls()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken stop = deadline.Token;
        using var workerCert = AuthenticatedServerStreamTests.Certificate("worker");
        using var lobbyCert = AuthenticatedServerStreamTests.Certificate("lobby");
        var worker = new ServerPeer("worker", Guid.NewGuid(), ServerRole.Game);
        var lobby = new ServerPeer("lobby", Guid.NewGuid(), ServerRole.Lobby);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient { NoDelay = true };
        Task connecting = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, stop).AsTask();
        using var server = await listener.AcceptTcpClientAsync(stop);
        server.NoDelay = true;
        await connecting;
        Task<AuthenticatedServerStream> accepting = AuthenticatedServerStream.AcceptAsync(server.GetStream(), lobbyCert,
            new ServerHello(lobby, Guid.NewGuid()), [GameWorkerTestPeer.Identity("worker", worker.Role, workerCert)],
            TimeSpan.FromSeconds(5), stop);
        using var upstream = await AuthenticatedServerStream.ConnectAsync(client.GetStream(), workerCert,
            new ServerHello(worker, null), GameWorkerTestPeer.Identity("lobby", lobby.Role, lobbyCert), TimeSpan.FromSeconds(5), stop);
        using var downstream = await accepting;
        var send = Frames(upstream);
        var receive = Frames(downstream);
        await send.WriteAsync(new byte[128], stop);
        using (var warm = await receive.ReadAsync(stop))
        { Assert.Equal(128, warm!.Body.Length); }
        var rounds = new List<object>();
        foreach (int bodySize in new[] { 128, 256, 2048, 8192 })
        {
            for (int repeat = 0; repeat < 2; repeat++)
            {
                var queue = new BoundedSendQueue(new SendQueueLimits(100, 2 * 1024 * 1024, 4, 4096, 64, 1024 * 1024, 256, 2));
                Guid hot = Guid.NewGuid(), sparse = Guid.NewGuid();
                var writes = new List<Task>();
                byte[] body = new byte[bodySize];
                for (int i = 0; i < 64; i++)
                {
                    body[1] = checked((byte)i);
                    Assert.Equal(SendAdmission.Accepted, queue.TryEnqueueRoute(hot, body, out var written));
                    writes.Add(written!);
                }
                Assert.Equal(SendAdmission.Full, queue.TryEnqueueRoute(hot, body, out _));
                Assert.Equal(SendAdmission.Accepted, queue.TryEnqueueRoute(sparse, new byte[] { 1, 0 }, out var other));
                Assert.Equal(SendAdmission.Accepted, queue.TryEnqueueControl(new byte[] { 2, 0 }, out var control));
                queue.Complete();
                var clock = Stopwatch.StartNew();
                Task writer = queue.RunAsync(send, stop);
                // 已满的热路由与小流、控制消息同时等待；接收端停读 25 ms 后记录送达顺序。
                await Task.Delay(25, stop);
                int nextHot = 0, sparseIndex = -1, controlIndex = -1;
                var arrivalsMs = new List<double>();
                for (int i = 0; i < 66; i++)
                {
                    using var frame = await receive.ReadAsync(stop);
                    Assert.NotNull(frame);
                    arrivalsMs.Add(clock.Elapsed.TotalMilliseconds);
                    switch (frame.Body.Span[0])
                    {
                        case 0:
                            Assert.Equal(nextHot++, frame.Body.Span[1]);
                            break;
                        case 1:
                            Assert.Equal(-1, sparseIndex);
                            sparseIndex = i;
                            break;
                        case 2:
                            Assert.Equal(-1, controlIndex);
                            controlIndex = i;
                            break;
                        default:
                            Assert.Fail("未发送的帧标记。");
                            break;
                    }
                }
                await Task.WhenAll(writes.Append(other!).Append(control!).Append(writer));
                double elapsedMs = clock.Elapsed.TotalMilliseconds;
                Assert.Equal(64, nextHot);
                Assert.InRange(controlIndex, 0, 1);
                Assert.InRange(sparseIndex, 0, 3);
                int framedBytes = 64 * (bodySize + 4) + 12;
                rounds.Add(new
                {
                    bodySize,
                    repeat,
                    offered = 67,
                    admitted = 66,
                    hotRejected = 1,
                    sparseIndex,
                    controlIndex,
                    elapsedMs,
                    framedBytes,
                    framedBytesPerSecond = framedBytes * 1000 / elapsedMs,
                    fromWriterStartToReceive = PerformanceEvidence.Percentiles(arrivalsMs)
                });
            }
        }
        PerformanceEvidence.Write("s5-transport", new
        {
            transport = "loopback TCP with mutually pinned TLS",
            warmupFrames = 1,
            warmupBytes = 128,
            receiverPausedMs = 25,
            rounds
        });

        static FramedStream Frames(AuthenticatedServerStream tls) =>
            new(tls.Stream, 8192, new FrameBudget(1, 8192), new FrameBudget(1, 8192));
    }
}
