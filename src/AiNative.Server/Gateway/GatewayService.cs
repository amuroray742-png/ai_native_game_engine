using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Server.Actors;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Gateway;

/// <summary>进程内连接索引只负责定位邮箱。每个客户端独占自己的身份、待确认操作和房间路由。</summary>
internal sealed class GatewayService
{
    private readonly GatewayClientListener _listener;
    private readonly SendWorkerMessage _send;
    private readonly Action<bool> _availability;
    private readonly Action<ServerPeer> _resetLink;
    private readonly Dictionary<(RoomRoute Room, ConnectionRoute Connection), long> _departures = new();
    private readonly ConcurrentDictionary<Guid, ClientActor> _clients = new();
    private readonly Dictionary<Guid, Guid> _operations = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, ServerPeer> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<ServerPeer> _registered = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _maxConnections;
    private Task _maintenance = Task.CompletedTask;
    private Guid _probe;
    private long _sequence;
    private long _probeAt;
    private long? _lastReport;
    private bool _started;
    private bool _ready;
    private bool _draining;

    internal GatewayService(ServiceConfiguration config, ServerPeer local, Guid epoch, ServerPeer lobby,
        SendWorkerMessage send, Action<bool> availability, Action<ServerPeer> resetLink, TimeProvider? clock = null, ServerLog? log = null)
    {
        Local = local;
        Log = log;
        Epoch = epoch;
        Lobby = lobby;
        Clock = clock ?? TimeProvider.System;
        _send = send;
        _availability = availability;
        _resetLink = resetLink;
        _maxConnections = config.Budgets.MaxConnections;
        _listener = new GatewayClientListener(config, Open, Receive, Closed);
    }

    internal ServerLog? Log { get; }
    internal ServerPeer Local { get; }
    internal Guid Epoch { get; }
    internal ServerPeer Lobby { get; }
    internal TimeProvider Clock { get; }
    internal ServerPeer? Auth { get { lock (_gate) { return _peers.Values.FirstOrDefault(p => p.Role == ServerRole.Auth); } } }
    internal Task Completion => Task.WhenAny(_listener.Completion, _maintenance).Unwrap();
    internal Task Drained => _empty.Task;

    internal void Start()
    {
        _listener.Start();
        lock (_gate)
        { _started = true; }
        _maintenance = MonitorAsync(_stop.Token);
    }

    internal void Connected(ServerPeer peer)
    {
        lock (_gate)
        {
            _peers[peer.ServiceId] = peer;
            UpdateReady();
        }
    }

    internal bool ConnectedTo(ServerPeer peer)
    { lock (_gate) { return _peers.GetValueOrDefault(peer.ServiceId) == peer; } }

    internal void Disconnected(ServerPeer peer)
    {
        lock (_gate)
        {
            if (_peers.GetValueOrDefault(peer.ServiceId) != peer)
            { return; }
            _peers.Remove(peer.ServiceId);
            foreach (var key in _departures.Keys.Where(k => GatewaySession.Worker(k.Room) == peer).ToArray())
            { _departures.Remove(key); }
            UpdateReady();
        }
        foreach (var client in _clients.Values)
        { client.Lost(peer); }
    }

    private void UpdateReady()
    {
        bool ready = _started && !_draining && _peers.ContainsKey(Lobby.ServiceId) && _peers.Values.Any(p => p.Role == ServerRole.Auth) &&
            _lastReport.HasValue && Clock.GetElapsedTime(_lastReport.Value) < TimeSpan.FromSeconds(10) &&
            _registered.Any(w => _peers.GetValueOrDefault(w.ServiceId) == w);
        if (ready == _ready)
        { return; }
        _ready = ready;
        _availability(ready);
    }

    internal bool Send(ServerPeer target, string type, Guid id, object body) =>
        _send(target, type, id, JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web));

    internal bool Track(Guid operation, Guid client)
    {
        lock (_operations)
        { return _operations.Count < 1024 && _operations.TryAdd(operation, client); }
    }

    internal void Forget(Guid operation)
    { lock (_operations) { _operations.Remove(operation); } }

    internal void Deliver(ServerMessage message)
    {
        var p = message.Payload;
        if (message.Type == "GatewayReadyResult" && message.Source == Lobby)
        {
            lock (_gate)
            {
                if (_probe != message.OperationId || p.GetProperty("nonce").GetString() != _sequence.ToString(CultureInfo.InvariantCulture))
                { return; }
                _probe = Guid.Empty;
                _lastReport = Clock.GetTimestamp();
                _registered.Clear();
                foreach (var worker in p.GetProperty("workers").EnumerateArray())
                { _registered.Add(new(worker.GetProperty("workerId").GetString()!, worker.GetProperty("workerBootId").GetGuid(), ServerRole.Game)); }
                UpdateReady();
            }
            return;
        }
        if (message.Type == "WorkerClosed" && message.Source == Lobby)
        {
            var worker = new ServerPeer(p.GetProperty("workerId").GetString()!, p.GetProperty("workerBootId").GetGuid(), ServerRole.Game);
            lock (_gate)
            { _registered.Remove(worker); UpdateReady(); }
            foreach (var client in _clients.Values)
            { client.Lost(worker); }
            return;
        }
        Guid clientId;
        if (p.TryGetProperty("connection", out var connection))
        { clientId = connection.GetProperty("connectionId").GetGuid(); }
        else
        { lock (_operations) { if (!_operations.TryGetValue(message.OperationId, out clientId)) { return; } } }
        if (!_clients.TryGetValue(clientId, out var target) || !target.Deliver(message))
        { ReleaseOrphanBinding(message); }
    }

    // Auth 可能在客户端离开后才确认绑定。只离线应答携带的那一代，旧通知不能断开新客户端。
    internal void ReleaseOrphanBinding(ServerMessage message)
    {
        if (message.Type is not ("AuthenticateResult" or "PrepareBindingResult") || message.Source != Auth ||
            message.Payload.GetProperty("code").GetString() != "Ok" || GatewaySession.ReadRoute(message.Payload) is not { } route)
        { return; }
        RouteLost(route, ConnectionRoute.Read(message.Payload.GetProperty("connection")));
    }

    private bool SendDeparture(RoomRoute route, ConnectionRoute connection) =>
        Send(GatewaySession.Worker(route), "GatewayRouteLost", Guid.NewGuid(), new { route, connection = GatewaySession.Wire(connection) });

    internal void RouteLost(RoomRoute route, ConnectionRoute connection)
    {
        if (SendDeparture(route, connection))
        { return; }
        var worker = GatewaySession.Worker(route);
        lock (_gate)
        {
            // 还有链路但房间发送队列满：保留离线事实直到成功入队或该链路实际退出。
            if (_peers.GetValueOrDefault(worker.ServiceId) != worker)
            { return; }
            if (_departures.ContainsKey((route, connection)))
            { return; }
            if (_departures.Count < _maxConnections)
            { _departures.Add((route, connection), Clock.GetTimestamp()); return; }
        }
        _resetLink(worker);
    }

    internal void RetryDepartures()
    {
        KeyValuePair<(RoomRoute Room, ConnectionRoute Connection), long>[] waiting;
        lock (_gate)
        { waiting = _departures.ToArray(); }
        foreach (var entry in waiting)
        {
            if (SendDeparture(entry.Key.Room, entry.Key.Connection))
            { lock (_gate) { _departures.Remove(entry.Key); } }
            else if (Clock.GetElapsedTime(entry.Value) >= TimeSpan.FromSeconds(5))
            { _resetLink(GatewaySession.Worker(entry.Key.Room)); }
        }
    }

    internal bool AcceptsNewIdentities { get { lock (_gate) { return _ready; } } }

    private async Task MonitorAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), Clock);
        while (!token.IsCancellationRequested)
        {
            Guid probe = Guid.Empty;
            long nonce = 0;
            lock (_gate)
            {
                long now = Clock.GetTimestamp();
                if (!_draining && (_probe == Guid.Empty || Clock.GetElapsedTime(_probeAt) >= TimeSpan.FromSeconds(5)))
                {
                    _probe = probe = Guid.NewGuid();
                    _probeAt = now;
                    nonce = ++_sequence;
                }
                UpdateReady();
            }
            if (probe != Guid.Empty)
            { Send(Lobby, "GatewayReadyQuery", probe, new { nonce = nonce.ToString(CultureInfo.InvariantCulture) }); }
            RetryDepartures();
            foreach (var client in _clients.Values)
            { client.Tick(); }
            await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
        }
    }

    private bool Open(IGatewayClient socket)
    {
        lock (_gate)
        {
            if (!_lastReport.HasValue || _draining || _clients.Count + _departures.Count >= _maxConnections ||
                !_peers.ContainsKey(Lobby.ServiceId) || !_peers.Values.Any(p => p.Role == ServerRole.Auth) ||
                !_peers.Values.Any(p => p.Role == ServerRole.Game))
            { return false; }
            var actor = new ClientActor(this, socket);
            if (!_clients.TryAdd(socket.Id, actor))
            { actor.Close(); return false; }
            _ = ReapAsync(actor, socket.Id);
            return true;
        }
    }

    private async Task ReapAsync(ClientActor actor, Guid id)
    {
        try
        { await actor.Completion.ConfigureAwait(false); }
        catch { /* 单连接故障的 OnStop 已关闭 socket 并通知权威房间。 */ }
        lock (_gate)
        {
            _clients.TryRemove(id, out _);
            if (_draining && _clients.IsEmpty)
            { _empty.TrySetResult(); }
        }
    }

    private Task Receive(Guid id, MultiplayerMessage message, CancellationToken token) =>
        _clients.TryGetValue(id, out var actor) ? actor.ReceiveAsync(message, token) : Task.CompletedTask;
    private void Closed(Guid id)
    { if (_clients.TryGetValue(id, out var actor)) { actor.Close(); } }

    internal void BeginDrain()
    {
        lock (_gate)
        {
            if (_draining)
            { return; }
            _draining = true;
            UpdateReady();
            if (_clients.IsEmpty)
            { _empty.TrySetResult(); }
        }
        _listener.StopAccepting();
        foreach (var client in _clients.Values)
        { client.Drain(); }
    }

    internal async Task StopAsync(CancellationToken token)
    {
        BeginDrain();
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        { await _maintenance.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !token.IsCancellationRequested) { }
        await _listener.StopAsync(token).ConfigureAwait(false);
        foreach (var client in _clients.Values)
        { client.Close(); }
        await _empty.Task.WaitAsync(token).ConfigureAwait(false);
        _stop.Dispose();
    }

    private sealed class ClientActor : IActorBehavior<object>
    {
        private sealed record ClientInput(MultiplayerMessage Message, TaskCompletionSource Consumed);
        private sealed record LostPeer(ServerPeer Peer);
        private enum Signal { Tick, Drain }
        private readonly GatewayService _service;
        private readonly IGatewayClient _socket;
        private readonly GatewaySession _session;
        private readonly SharedActor<object> _actor;
        private int _closed;

        internal ClientActor(GatewayService service, IGatewayClient socket)
        {
            _service = service;
            _socket = socket;
            _session = new(service, socket);
            // 16 个普通消息 / 256 KiB，另留给失联与截止通知。
            _actor = new SharedActor<object>(socket.Id.ToString("D"), 24, 336 * 1024, () => this,
                reservedControlMessages: 8, reservedControlBytes: 80 * 1024);
        }
        internal Task Completion => _actor.Completion;
        internal void Close() { Interlocked.Exchange(ref _closed, 1); _actor.RequestStop(); }
        private bool Post(object item, int bytes, bool control = false)
        {
            if (Volatile.Read(ref _closed) != 0)
            { return false; }
            var result = control ? _actor.Reference.TryPostControl(item, bytes) : _actor.Reference.TryPost(item, bytes);
            if (result == PostResult.Accepted)
            { return true; }
            Close();
            _socket.Close();
            return false;
        }

        internal void Tick() => Post(Signal.Tick, 32, true);
        internal void Drain() => Post(Signal.Drain, 32, true);
        internal void Lost(ServerPeer peer) => Post(new LostPeer(peer), 128, true);
        internal bool Deliver(ServerMessage message) => Post(message, Encoding.UTF8.GetByteCount(message.Payload.GetRawText()) + 128);
        internal async Task ReceiveAsync(MultiplayerMessage message, CancellationToken token)
        {
            var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // 每个 socket 的 reader 等待这一步，下一帧留在 TCP。客户端输入使用独立于推送的预留位。
            if (_actor.Reference.TryPostControl(new ClientInput(message, consumed), Encoding.UTF8.GetByteCount(message.Payload.GetRawText()) + 128) != PostResult.Accepted)
            { Close(); _socket.Close(); return; }
            await Task.WhenAny(consumed.Task, Completion).WaitAsync(token).ConfigureAwait(false);
        }
        public void OnStart() { }
        public void OnMessage(object item)
        {
            if (item is ClientInput input)
            {
                try
                { if (Volatile.Read(ref _closed) == 0) { _session.Receive(input.Message); } }
                finally { input.Consumed.TrySetResult(); }
                return;
            }
            if (Volatile.Read(ref _closed) != 0)
            {
                if (item is ServerMessage orphan)
                { _service.ReleaseOrphanBinding(orphan); }
                return;
            }
            switch (item)
            {
                case ServerMessage response:
                    _session.Handle(response);
                    break;
                case LostPeer lost:
                    _session.Unavailable(lost.Peer);
                    break;
                case Signal.Tick:
                    _session.CheckTimeout();
                    break;
                case Signal.Drain:
                    _session.Draining();
                    break;
            }
        }
        public void OnStop() => _session.Stop();
    }
}
