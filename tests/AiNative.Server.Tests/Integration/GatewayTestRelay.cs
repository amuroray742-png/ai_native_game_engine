using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Server.Tests.Integration;

/// <summary>单个本机测试链路；只转发字节，TLS 认证仍在两个真实角色之间完成。</summary>
internal sealed class GatewayTestRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Task _loop;
    private TcpClient? _client;
    private bool _partitioned;
    private bool _discardReplies;
    private TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GatewayTestRelay(int backendPort)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = RunAsync(backendPort);
    }

    internal int Port { get; }

    internal void DropReplies()
    {
        lock (_gate)
        { _discardReplies = true; }
    }

    internal void Cut()
    {
        lock (_gate)
        {
            _partitioned = true;
            _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _client?.Dispose();
        }
    }

    internal Task RestoreAsync(CancellationToken stop)
    {
        lock (_gate)
        {
            _partitioned = false;
            return _connected.Task.WaitAsync(stop);
        }
    }

    private async Task RunAsync(int backendPort)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var incoming = await _listener.AcceptTcpClientAsync(_stop.Token);
                incoming.NoDelay = true;
                lock (_gate)
                {
                    if (_partitioned)
                    { continue; }
                    _client = incoming;
                }
                using var backend = new TcpClient { NoDelay = true };
                try
                {
                    await backend.ConnectAsync(IPAddress.Loopback, backendPort, _stop.Token);
                    NetworkStream source = incoming.GetStream(), destination = backend.GetStream();
                    lock (_gate)
                    {
                        if (_partitioned)
                        { continue; }
                        _connected.TrySetResult();
                    }
                    Task upstream = source.CopyToAsync(destination, _stop.Token);
                    Task downstream = ForwardRepliesAsync(destination, source);
                    await Task.WhenAny(upstream, downstream);
                    incoming.Dispose();
                    backend.Dispose();
                    await Task.WhenAll(upstream, downstream);
                }
                catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
                { /* 真实端点切断或重启后等待下一条连接。 */ }
                finally
                {
                    lock (_gate)
                    { _client = null; }
                }
            }
        }
        catch (Exception error) when (_stop.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException)
        { }
    }

    private async Task ForwardRepliesAsync(NetworkStream source, NetworkStream destination)
    {
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, _stop.Token)) != 0)
        {
            lock (_gate)
            {
                if (_discardReplies)
                { continue; }
            }
            await destination.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_gate)
        { _client?.Dispose(); }
        try
        { await _loop; }
        finally { _stop.Dispose(); }
    }
}
