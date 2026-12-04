using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Configuration;
using AiNative.Server.Gateway;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.TestClient;
using AiNative.Server.Transport;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Gateway;

public sealed class GatewayClientTransportTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    [Fact]
    public void TokenBucketCountsControlMessagesAndOnlyDisconnectsAfterSustainedOverload()
    {
        var clock = new Clock();
        var rate = new GatewayMessageRate(clock);
        for (int i = 0; i < 40; i++)
        { Assert.True(rate.Admit(out _)); }
        Assert.False(rate.Admit(out bool close));
        Assert.False(close);
        for (int i = 1; i <= 100; i++)
        {
            clock.Milliseconds = i * 50;
            Assert.True(rate.Admit(out _));
            Assert.False(rate.Admit(out close));
            Assert.Equal(i == 100, close);
        }
        clock.Milliseconds += 3000;
        for (int i = 0; i < 40; i++)
        { Assert.True(rate.Admit(out _)); }
        Assert.False(rate.Admit(out close));
        Assert.False(close);
    }

    [Fact]
    public async Task AuthenticatedSocketSurvivesBadVersionOnOtherClientAndListenerDrain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        var accepted = Channel.CreateUnbounded<GatewayClientSocket>();
        var listener = Create(s => accepted.Writer.TryWrite(s), UnexpectedMessage);
        listener.Start();
        try
        {
            using var first = new TcpClient();
            await first.ConnectAsync(listener.LocalEndpoint, token);
            var socket = await accepted.Reader.ReadAsync(token);
            socket.MarkAuthenticated();
            var frames = Frames(first);
            using var bad = new TcpClient();
            await bad.ConnectAsync(listener.LocalEndpoint, token);
            var rejected = await accepted.Reader.ReadAsync(token);
            var invalidFrames = Frames(bad);
            byte[] wrongVersion = new ClientEnvelope { ProtocolVersion = 9, RequestId = "test", Hello = new() { ResumeTokenNull = true } }.ToByteArray();
            await invalidFrames.WriteAsync(wrongVersion, token);
            using var diagnostic = Assert.IsType<ReceivedFrame>(await invalidFrames.ReadAsync(token));
            var error = Decode(diagnostic);
            Assert.Equal("Error", error.BodyCase.ToString());
            Assert.Equal("UnsupportedProtocolVersion", error.Error.Code);
            Assert.Null(await invalidFrames.ReadAsync(token));
            await rejected.Completion.WaitAsync(token);
            Assert.Equal("invalid-message", rejected.CloseReason);

            listener.StopAccepting();
            await listener.Completion.WaitAsync(token);
            var ping = JsonSerializer.SerializeToElement(new { nonce = "11" });
            await frames.WriteAsync(MultiplayerCodec.Encode(ClientWireJson.ReadRequest("Ping", "keepalive", ping), MessageDirection.ClientToServer), token);
            using var pong = Assert.IsType<ReceivedFrame>(await frames.ReadAsync(token));
            var reply = Decode(pong);
            Assert.Equal("Pong", reply.BodyCase.ToString());
            Assert.Equal("keepalive", reply.RequestId);
            Assert.Equal(11, reply.Pong.Nonce);
            Assert.False(reply.Pong.HasGatewayReceivedUnixMs);

            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await frames.WriteAsync(MultiplayerCodec.Encode(ClientWireJson.ReadRequest("Ping",
                MultiplayerCodec.UplinkProbeRequestId, ping), MessageDirection.ClientToServer), token);
            using var sample = Assert.IsType<ReceivedFrame>(await frames.ReadAsync(token));
            var measured = Decode(sample);
            Assert.Equal(MultiplayerCodec.UplinkProbeRequestId, measured.RequestId);
            Assert.Equal(11, measured.Pong.Nonce);
            Assert.InRange(measured.Pong.GatewayReceivedUnixMs, before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        finally { await listener.StopAsync(token); }
    }

    [Fact]
    public async Task PartialFirstFrameCannotExtendAuthenticationDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var opened = new TaskCompletionSource<GatewayClientSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = Create(socket => opened.TrySetResult(socket), UnexpectedMessage, handshakeSeconds: 1);
        listener.Start();
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(listener.LocalEndpoint, timeout.Token);
            var connection = await opened.Task.WaitAsync(timeout.Token);
            await tcp.GetStream().WriteAsync(new byte[] { 0, 0 }, timeout.Token);
            await connection.Completion.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(connection.Authenticated);
            Assert.Equal("handshake-timeout", connection.CloseReason);
        }
        finally { await listener.StopAsync(timeout.Token); }
    }

    [Theory]
    [InlineData(1, 64)]
    [InlineData(65536, 4)]
    public async Task OutgoingLimitsIncludeAcceptedFramesBeforeWriterStarts(int bytes, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int admissions = 0;
        var listener = Create(socket =>
        {
            if (Interlocked.Increment(ref admissions) == 1)
            {
                var body = new byte[bytes];
                for (int i = 0; i < count; i++)
                { Assert.True(socket.TrySend(ByteString.CopyFrom(body))); }
                outcome.SetResult(socket.TrySend(ByteString.CopyFrom(body)));
            }
            else
            { socket.MarkAuthenticated(); }
            return true;
        }, UnexpectedMessage);
        listener.Start();
        try
        {
            using var full = new TcpClient();
            await full.ConnectAsync(listener.LocalEndpoint, timeout.Token);
            Assert.False(await outcome.Task.WaitAsync(timeout.Token));
            using var next = new TcpClient();
            await next.ConnectAsync(listener.LocalEndpoint, timeout.Token);
            var frames = Frames(next);
            await frames.WriteAsync(MultiplayerCodec.Encode(ClientWireJson.ReadRequest("Ping", "new-client",
                JsonSerializer.SerializeToElement(new { nonce = "1" })), MessageDirection.ClientToServer), timeout.Token);
            using var pong = Assert.IsType<ReceivedFrame>(await frames.ReadAsync(timeout.Token));
            Assert.Equal("Pong", Decode(pong).BodyCase.ToString());
        }
        finally { await listener.StopAsync(timeout.Token); }
    }

    [Fact]
    public async Task SlowBusinessInputPausesOnlyItsOwnSocketAndBurstResumesInOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        var opened = Channel.CreateUnbounded<GatewayClientSocket>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = Channel.CreateUnbounded<string>();
        int delivered = 0;
        var listener = Create(s => { s.MarkAuthenticated(); return opened.Writer.TryWrite(s); },
            async (_, message, closed) =>
            {
                if (Interlocked.Increment(ref delivered) == 1)
                {
                    entered.SetResult();
                    await resume.Task.WaitAsync(closed);
                }
                await inputs.Writer.WriteAsync(message.RequestId!, closed);
            });
        listener.Start();
        try
        {
            using var slow = new TcpClient();
            await slow.ConnectAsync(listener.LocalEndpoint, token);
            var slowSocket = await opened.Reader.ReadAsync(token);
            var slowFrames = Frames(slow);
            var room = JsonSerializer.SerializeToElement(new { match = new { roomId = Guid.NewGuid(), controlEpoch = Guid.NewGuid() } });
            for (int i = 0; i < 24; i++)
            {
                byte[] body = MultiplayerCodec.Encode(ClientWireJson.ReadRequest("GetRoom", $"req-{i}", room), MessageDirection.ClientToServer);
                await slowFrames.WriteAsync(body, token);
            }
            await entered.Task.WaitAsync(token);
            using var quick = new TcpClient();
            await quick.ConnectAsync(listener.LocalEndpoint, token);
            await opened.Reader.ReadAsync(token);
            var quickFrames = Frames(quick);
            await quickFrames.WriteAsync(MultiplayerCodec.Encode(ClientWireJson.ReadRequest("Ping", "progress", JsonSerializer.SerializeToElement(new { nonce = "9" })), MessageDirection.ClientToServer), token);
            using var pong = Assert.IsType<ReceivedFrame>(await quickFrames.ReadAsync(token));
            Assert.Equal("Pong", Decode(pong).BodyCase.ToString());
            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.False(slowSocket.Completion.IsCompleted);
            resume.SetResult();
            for (int i = 0; i < 24; i++)
            { Assert.Equal($"req-{i}", await inputs.Reader.ReadAsync(token)); }
        }
        finally { resume.TrySetResult(); await listener.StopAsync(token); }
    }

    [Fact]
    public async Task ClosingAfterFinalWriteCancelsOutstandingBusinessWait()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        CancellationToken token = timeout.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource<GatewayClientSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = Create(s => { s.MarkAuthenticated(); return opened.TrySetResult(s); },
            async (_, _, closed) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, closed);
            });
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(listener.LocalEndpoint, token);
            var socket = await opened.Task.WaitAsync(token);
            var frames = Frames(client);
            await frames.WriteAsync(MultiplayerCodec.Encode(ClientWireJson.ReadRequest("CreateRoom", "held",
                JsonSerializer.SerializeToElement(new { gameId = "grid", gameVersion = "1" })), MessageDirection.ClientToServer), token);
            await entered.Task.WaitAsync(token);
            byte[] final = MultiplayerCodec.Encode(new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RequestId = "held", Error = new() { Code = "Busy", MatchNull = true } }, MessageDirection.ServerToClient);
            Assert.True(socket.TrySend(ByteString.CopyFrom(final)));
            socket.CloseAfterFlush();
            using var frame = Assert.IsType<ReceivedFrame>(await frames.ReadAsync(token));
            Assert.Equal("Busy", Decode(frame).Error.Code);
            Assert.Null(await frames.ReadAsync(token));
            await socket.Completion.WaitAsync(token);
        }
        finally { await listener.StopAsync(token); }
    }

    private static Task UnexpectedMessage(Guid id, ClientEnvelope message, CancellationToken token)
    {
        Assert.Fail("测试连接不应向业务层交付此消息。");
        return Task.CompletedTask;
    }

    private static GatewayClientListener Create(Func<GatewayClientSocket, bool> open, Func<Guid, ClientEnvelope, CancellationToken, Task> receive,
        int handshakeSeconds = 5)
    {
        var service = new ServiceConfiguration("gateway", ServerRole.Gateway, IPAddress.Loopback, null, 0,
            new string('a', 64), null, null, null, new ServerBudgets { HandshakeSeconds = handshakeSeconds });
        return new GatewayClientListener(service, open, receive, _ => { });
    }

    private static FramedStream Frames(TcpClient tcp) => new(tcp.GetStream(), MultiplayerCodec.MaximumBytes,
        new FrameBudget(16, 256 * 1024), new FrameBudget(1, MultiplayerCodec.MaximumBytes));

    private static ClientEnvelope Decode(ReceivedFrame frame)
    {
        Assert.True(MultiplayerCodec.TryDecode(frame.Body, MessageDirection.ServerToClient, out var message, out var error), error.ToString());
        return message!;
    }
}
