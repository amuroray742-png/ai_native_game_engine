using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Server.Configuration;

namespace AiNative.Server.Gateway;

/// <summary>客户端 TCP 入口。停止监听后，原有连接可继续运行到宿主显式关闭。</summary>
internal sealed class GatewayClientListener
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, GatewayClientSocket> _clients = new();
    private readonly ServiceConfiguration _service;
    private readonly Func<GatewayClientSocket, bool> _open;
    private readonly Func<Guid, MultiplayerMessage, CancellationToken, Task> _receive;
    private readonly Action<Guid> _closed;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _admission = new();
    private Task _acceptLoop = Task.CompletedTask;
    private Exception? _callbackFailure;
    private bool _started;
    private bool _stopped;

    internal GatewayClientListener(ServiceConfiguration service, Func<GatewayClientSocket, bool> open,
        Func<Guid, MultiplayerMessage, CancellationToken, Task> receive, Action<Guid> closed)
    {
        _service = service;
        _open = open;
        _receive = receive;
        _closed = closed;
        _listener = new TcpListener(IPAddress.Parse(service.Address), service.ClientPort ??
            throw new ArgumentException("Gateway 需要客户端端口。", nameof(service)));
    }

    internal IPEndPoint LocalEndpoint => (IPEndPoint)_listener.LocalEndpoint;

    internal Task Completion
    { get { lock (_gate) { return _acceptLoop; } } }

    internal void Start()
    {
        lock (_gate)
        {
            if (_started || _stopped)
            { throw new InvalidOperationException("客户端监听只允许启动一次。"); }
            _listener.Start();
            _started = true;
            _acceptLoop = AcceptAsync(_admission.Token);
        }
    }

    internal void StopAccepting()
    {
        lock (_gate)
        {
            if (_stopped)
            { return; }
            _stopped = true;
            _admission.Cancel();
            _listener.Stop();
        }
    }

    internal async Task StopAsync(CancellationToken token)
    {
        StopAccepting();
        GatewayClientSocket[] clients;
        lock (_gate)
        { clients = _clients.Values.ToArray(); }
        foreach (var client in clients)
        { client.StopForDrain(); }
        try
        { await Completion.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            await Task.WhenAll(clients.Select(c => c.Completion)).WaitAsync(token).ConfigureAwait(false);
            _admission.Dispose();
        }
    }

    private async Task AcceptAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient tcp = await _listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                GatewayClientSocket client;
                lock (_gate)
                {
                    if (_stopped || _clients.Count >= _service.Budgets.MaxConnections ||
                        _clients.Values.Count(c => !c.Authenticated) >= 32)
                    { tcp.Dispose(); continue; }
                    try
                    {
                        tcp.NoDelay = true;
                        client = new GatewayClientSocket(tcp, _service.Budgets.HandshakeSeconds);
                    }
                    catch (Exception error) when (error is SocketException or InvalidOperationException)
                    {
                        // 客户端可能在 accept 与获取 NetworkStream 之间关闭。
                        tcp.Dispose();
                        continue;
                    }
                    _clients.Add(client.Id, client);
                }
                _ = ServeAsync(client);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SocketException) when (stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
        lock (_gate)
        {
            if (_callbackFailure != null)
            { throw new InvalidOperationException("Gateway 客户端回调失败。", _callbackFailure); }
        }
    }

    private void CallbackFailed(Exception failure)
    {
        lock (_gate)
        {
            _callbackFailure ??= failure;
            StopAccepting();
        }
    }

    private async Task ServeAsync(GatewayClientSocket client)
    {
        try
        {
            // 每个客户端独立调度，慢客户端不会阻塞下一次 accept。
            await Task.Yield();
            await client.RunAsync(_open, _receive).ConfigureAwait(false);
        }
        catch (Exception error) when (GatewayClientSocket.IsConnectionEnd(error)) { }
        catch (Exception error) { CallbackFailed(error); }
        finally
        {
            try
            {
                await client.ReleaseAsync().ConfigureAwait(false);
                _closed(client.Id);
            }
            catch (Exception error) { CallbackFailed(error); }
            finally
            {
                lock (_gate)
                {
                    _clients.Remove(client.Id);
                    client.Finish();
                }
            }
        }
    }
}
