using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Diagnostics;
using AiNative.Server.Transport;
using Google.Protobuf;

namespace AiNative.Server.Gateway;

/// <summary>每条连接各有一个读循环和一个写循环。字节额度包含尚未写完的正文。</summary>
internal sealed class GatewayClientSocket : IGatewayClient
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private readonly TcpClient _tcp;
    private readonly FramedStream _frames;
    private readonly FrameBudget _outbound = new(64, 256 * 1024);
    private readonly Channel<ByteString> _output = Channel.CreateUnbounded<ByteString>(new UnboundedChannelOptions
    { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycle = new();
    private readonly long _accepted = Stopwatch.GetTimestamp();
    private readonly TimeSpan _handshakeTimeout;
    private int _authenticated;
    private Task _cancelled = Task.CompletedTask;
    private bool _closed;
    private bool _flushing;
    private string? _closeReason;
    public string CloseReason => Volatile.Read(ref _closeReason) ?? "local-close";
    private void RecordReason(string reason) => Interlocked.CompareExchange(ref _closeReason, reason, null);

    internal GatewayClientSocket(TcpClient tcp, int handshakeSeconds)
    {
        _tcp = tcp;
        _handshakeTimeout = TimeSpan.FromSeconds(handshakeSeconds);
        _frames = new FramedStream(tcp.GetStream(), MultiplayerCodec.MaximumBytes,
            new FrameBudget(1, MultiplayerCodec.MaximumBytes), new FrameBudget(1, MultiplayerCodec.MaximumBytes));
        _stop.CancelAfter(_handshakeTimeout);
    }

    public Guid Id { get; } = Guid.NewGuid();
    internal bool Authenticated => Volatile.Read(ref _authenticated) != 0;
    internal Task Completion => _finished.Task;

    public bool MarkAuthenticated()
    {
        lock (_lifecycle)
        {
            if (_closed || _flushing)
            { return false; }
            if (Authenticated)
            { return true; }
            if (_stop.IsCancellationRequested || Stopwatch.GetElapsedTime(_accepted) >= _handshakeTimeout)
            { RecordReason("handshake-timeout"); Close(); return false; }
            _stop.CancelAfter(Timeout.InfiniteTimeSpan);
            Volatile.Write(ref _authenticated, 1);
            return true;
        }
    }

    /// <summary>队列持有不可变正文直到写完，已满时只关闭本客户端。</summary>
    public bool TrySend(ByteString wire)
    {
        lock (_lifecycle)
        {
            if (_closed || _flushing)
            { return false; }
            if (wire.Length == 0 || wire.Length > MultiplayerCodec.MaximumBytes || !_outbound.TryReserve(wire.Length))
            { RecordReason("send-queue-rejected"); Close(); return false; }
            if (_output.Writer.TryWrite(wire))
            { return true; }
            _outbound.Release(wire.Length);
            return false;
        }
    }

    public void CloseAfterFlush(string reason = "local-close")
    {
        lock (_lifecycle)
        {
            RecordReason(reason);
            _flushing = true;
            _output.Writer.TryComplete();
        }
    }

    internal void StopForDrain()
    { RecordReason("service-draining"); Close(); }

    public void Close()
    {
        lock (_lifecycle)
        {
            if (_closed)
            { return; }
            _closed = true;
            _output.Writer.TryComplete();
            _cancelled = _stop.CancelAsync();
        }
    }

    internal async Task ReleaseAsync()
    {
        Close();
        await _cancelled.ConfigureAwait(false);
        _tcp.Dispose();
        _stop.Dispose();
    }

    internal void Finish() => _finished.TrySetResult();

    internal async Task RunAsync(Func<GatewayClientSocket, bool> open, Func<Guid, ClientEnvelope, CancellationToken, Task> receive)
    {
        if (_stop.IsCancellationRequested || !open(this))
        { return; }
        CancellationToken token = _stop.Token;
        Task writer = WriteAsync(token);
        Task reader = ReadAsync(receive, token);
        Task heartbeat = HeartbeatAsync(token);
        Task first = await Task.WhenAny(reader, writer, heartbeat).ConfigureAwait(false);
        try
        {
            await first.ConfigureAwait(false);
            if (first == reader)
            {
                bool flushing;
                lock (_lifecycle)
                { flushing = _flushing; }
                if (flushing)
                { await writer.ConfigureAwait(false); }
            }
        }
        catch (Exception error) when (IsConnectionEnd(error))
        {
            string reason = error switch
            {
                FrameReadTimeoutException timeout => timeout.WaitingForFirstByte ? "read-idle-timeout" : "frame-read-timeout",
                OperationCanceledException when !Authenticated && token.IsCancellationRequested => "handshake-timeout",
                OperationCanceledException when first == writer && !token.IsCancellationRequested => "write-timeout",
                OperationCanceledException => "local-close",
                InvalidDataException => "invalid-frame",
                EndOfStreamException => "peer-closed-mid-frame",
                _ => "transport-error"
            };
            RecordReason(reason);
            throw;
        }
        finally
        {
            Close();
            try
            { await Task.WhenAll(writer, reader, heartbeat).ConfigureAwait(false); }
            catch (Exception error) when (IsConnectionEnd(error)) { }
        }
    }

    internal static bool IsConnectionEnd(Exception error) =>
        error is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException;

    private async Task ReadAsync(Func<Guid, ClientEnvelope, CancellationToken, Task> receive, CancellationToken token)
    {
        var rate = new GatewayMessageRate(TimeProvider.System);
        int turns = 0, bytes = 0;
        while (!token.IsCancellationRequested)
        {
            if (turns >= 32 || bytes >= 64 * 1024)
            { turns = 0; bytes = 0; await Task.Yield(); }
            using ReceivedFrame? frame = await _frames.ReadAsync(token, IdleTimeout, FrameTimeout).ConfigureAwait(false);
            if (frame == null)
            { RecordReason("peer-closed"); return; }
            turns++;
            bytes += frame.Body.Length;
            lock (_lifecycle)
            { if (_flushing || _closed) { return; } }
            if (!MultiplayerCodec.TryDecode(frame.Body, MessageDirection.ClientToServer, out var decoded, out var error))
            {
                SendError(null, error.ToString());
                CloseAfterFlush("invalid-message");
                return;
            }
            ClientEnvelope message = decoded!;
            if (!rate.Admit(out bool disconnect))
            {
                SendError(message.RequestId, "RateLimited");
                if (disconnect)
                { CloseAfterFlush("rate-limited"); return; }
                continue;
            }
            if (message.Ping != null || message.Pong != null)
            {
                if (!Authenticated)
                { SendError(message.RequestId, "InvalidMessage"); }
                else if (message.Ping != null)
                {
                    var pong = new Heartbeat { Nonce = message.Ping.Nonce };
                    if (message.RequestId == MultiplayerCodec.UplinkProbeRequestId)
                    {
                        pong.GatewayReceivedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    }
                    SendPublic(new ClientEnvelope { Pong = pong, RequestId = message.RequestId });
                }
                continue;
            }
            // 房间网关 Actor 消费当前输入后才读下一帧，排队压力留在该客户端的 TCP 连接上。
            await receive(Id, message, token).ConfigureAwait(false);
        }
    }

    private void SendError(string? id, string code)
    {
        var envelope = new ClientEnvelope { Error = new() { Code = code, MatchNull = true } };
        if (id != null)
        { envelope.RequestId = id; }
        SendPublic(envelope);
    }

    private bool SendPublic(ClientEnvelope envelope)
    {
        envelope.ProtocolVersion = MultiplayerCodec.Version;
        return TrySend(UnsafeByteOperations.UnsafeWrap(MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient)));
    }

    private async Task WriteAsync(CancellationToken token)
    {
        try
        {
            await foreach (ByteString body in _output.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(FrameTimeout);
                    long reply = ServerMetrics.Start(ServerMetrics.ClientReplyWrite);
                    await _frames.WriteAsync(body.Memory, deadline.Token).ConfigureAwait(false);
                    ServerMetrics.Finish(ServerMetrics.ClientReplyWrite, reply);
                }
                finally { _outbound.Release(body.Length); }
            }
        }
        finally
        {
            _output.Writer.TryComplete();
            while (_output.Reader.TryRead(out ByteString? body))
            { _outbound.Release(body.Length); }
        }
    }

    private async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        long nonce = 0;
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            if (!Authenticated)
            { continue; }
            nonce++;
            SendPublic(new ClientEnvelope { RequestId = "heartbeat-" + nonce.ToString(CultureInfo.InvariantCulture), Ping = new() { Nonce = nonce } });
        }
    }
}

/// <summary>每个客户端独享一个令牌桶，连续拒绝只计入当前过载时段。</summary>
internal sealed class GatewayMessageRate(TimeProvider clock)
{
    private long _updated = clock.GetTimestamp();
    private double _tokens = 40;
    private long? _deniedSince;
    private long? _lastDenied;

    internal bool Admit(out bool disconnect)
    {
        long now = clock.GetTimestamp();
        _tokens = Math.Min(40, _tokens + clock.GetElapsedTime(_updated, now).TotalSeconds * 20);
        _updated = now;
        disconnect = false;
        if (_tokens >= 1)
        { _tokens--; return true; }

        if (_lastDenied == null || clock.GetElapsedTime(_lastDenied.Value, now) > TimeSpan.FromSeconds(1))
        { _deniedSince = now; }
        _lastDenied = now;
        disconnect = clock.GetElapsedTime(_deniedSince!.Value, now) >= TimeSpan.FromSeconds(5);
        return false;
    }
}
