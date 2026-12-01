using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Auth;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Gateway;
using AiNative.Server.Lobby;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Transport;
using NLog;
using ServerBody = AiNative.Server.Protocol.Wire.ServerEnvelope.BodyOneofCase;

namespace AiNative.Server.Lifecycle
{
    public sealed record HostStatus(string ServiceId, Guid BootId, RoleState State, bool Ready, string Event)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ServerPeer? Peer { get; init; }
    }

    /// <summary>角色传输宿主。按部署角色装配控制服务；GameWorker 由示例入口显式提供。</summary>
    public sealed class RoleHost
    {
        private readonly DeploymentConfiguration _deployment;
        private readonly ServiceConfiguration _service;
        private readonly X509Certificate2 _certificate;
        private readonly Action<HostStatus> _report;
        private readonly ServerLog? _log;
        private readonly RoleLifetime _lifetime = new RoleLifetime();
        private readonly ServerPeer _local;
        private readonly ConcurrentDictionary<long, ServerLink> _links = new ConcurrentDictionary<long, ServerLink>();
        private readonly ConcurrentDictionary<long, Task> _connections = new ConcurrentDictionary<long, Task>();
        private readonly ConcurrentDictionary<string, ServerLink> _peerLinks = new ConcurrentDictionary<string, ServerLink>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<ServerPeer, GatewayBindingWindow> _bindingWindows = new();
        private long _connectionSequence;
        private Guid? _epoch;
        private int _started;
        private int _stopping;
        private readonly object _admissionGate = new object();
        private CancellationTokenSource? _admissionStop;
        private readonly Func<ServerPeer, Guid, ServerPeer, SendWorkerMessage, IGameWorkerService>? _createWorker;
        private GameWorkerSession? _worker;
        private ControlMailbox? _control;
        private GatewayService? _gateway;
        private readonly TaskCompletionSource _lobbyConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _roomDrainRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RoleHost(DeploymentConfiguration deployment, ServiceConfiguration service, X509Certificate2 certificate, Action<HostStatus> report,
            Func<ServerPeer, Guid, ServerPeer, SendWorkerMessage, IGameWorkerService>? createWorker = null, ServerLog? log = null)
        {
            ArgumentNullException.ThrowIfNull(deployment);
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(certificate);
            ArgumentNullException.ThrowIfNull(report);
            if ((service.Role == ServerRole.Game) != (createWorker != null) || !deployment.Services.Contains(service))
            { throw new ArgumentException("角色必须匹配清单，且只有 Game 必须装配 Worker。"); }
            if (!certificate.HasPrivateKey || !string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), service.Certificate.Sha256Fingerprint, StringComparison.OrdinalIgnoreCase))
            { throw new ArgumentException("本地证书必须含私钥且匹配部署身份。"); }
            _deployment = deployment;
            _service = service;
            _certificate = certificate;
            _report = report;
            _log = log;
            _createWorker = createWorker;
            _local = new ServerPeer(service.ServiceId, log?.BootId ?? Guid.NewGuid(), service.Role);
            if (service.Role == ServerRole.Lobby)
            { _epoch = Guid.NewGuid(); }
        }

        public RoleState State => _lifetime.State;
        public void QuiesceLobby()
        {
            if (_service.Role == ServerRole.Lobby)
            { _control?.QuiesceLobby(() => { _lifetime.BeginDrain(); Report("allocation-draining"); }); }
        }

        public bool IsGateway => _service.Role == ServerRole.Gateway;
        public void RequestRoomDrain() => _roomDrainRequested.TrySetResult();
        public void BeginDrain()
        {
            if (Interlocked.Exchange(ref _stopping, 1) != 0)
            { return; }
            foreach (ServerLink link in _links.Values)
            { _ = link.DrainWorkerRequestsAsync(); }
            _lifetime.BeginDrain();
            lock (_admissionGate)
            { _admissionStop?.Cancel(); }
            Report("draining");
        }

        public async Task<RoleStopResult> RunAsync(CancellationToken stop)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
            { throw new InvalidOperationException("角色宿主只能启动一次。"); }
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(stop);
            lock (_admissionGate)
            {
                _admissionStop = admission;
                if (Volatile.Read(ref _stopping) != 0)
                { admission.Cancel(); }
            }
            using var connections = new CancellationTokenSource();
            using var capacity = new SemaphoreSlim(_service.Budgets.MaxConnections);
            using var handshakes = new SemaphoreSlim(_service.Budgets.MaxHandshakes);
            TcpListener? listener = null;
            Task accepting = Task.CompletedTask;
            _lifetime.Register("connections", async deadline =>
            {
                Interlocked.Exchange(ref _stopping, 1);
                foreach (ServerLink link in _links.Values)
                { link.CompleteSending(); }
                using CancellationTokenRegistration abort = deadline.Register(() =>
                {
                    connections.Cancel();
                    foreach (ServerLink link in _links.Values)
                    { link.Dispose(); }
                });
                await Task.WhenAll(_connections.Values).WaitAsync(deadline).ConfigureAwait(false);
                connections.Cancel();
            });
            if (_service.Role == ServerRole.Gateway)
            { _lifetime.Register("gateway-clients", token => _gateway?.StopAsync(token) ?? Task.CompletedTask); }
            if (_service.Role is ServerRole.Auth or ServerRole.Lobby)
            {
                _lifetime.Register("control", token => _control?.StopAsync(token) ?? Task.CompletedTask);
                if (_service.Role == ServerRole.Lobby)
                {
                    _control = new ControlMailbox(_local.ServiceId,
                        new LobbyDirectory(_deployment, _service.Budgets, TrySendWorkerMessage, TimeProvider.System, ControlFailed), ControlFailed);
                }
            }
            if (_createWorker != null)
            {
                _lifetime.Register("worker", async deadline =>
                {
                    try
                    { await Task.WhenAll(_links.Values.Select(link => link.DrainWorkerRequestsAsync())).WaitAsync(deadline).ConfigureAwait(false); }
                    finally
                    {
                        if (_worker != null)
                        { await _worker.StopAsync(deadline).ConfigureAwait(false); }
                    }
                });
            }
            _lifetime.Register("admission", async deadline =>
            {
                admission.Cancel();
                listener?.Stop();
                try
                { await accepting.WaitAsync(deadline).ConfigureAwait(false); }
                catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
            });
            try
            {
                foreach (ServiceConfiguration peer in Outgoing().Where(peer => peer.Role == ServerRole.Lobby))
                {
                    await capacity.WaitAsync(admission.Token).ConfigureAwait(false);
                    var client = new TcpClient { NoDelay = true };
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(admission.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(_service.Budgets.HandshakeSeconds));
                        await client.ConnectAsync(peer.InternalEndpoint!, deadline.Token).ConfigureAwait(false);
                        AuthenticatedServerStream stream = await AuthenticatedServerStream.ConnectAsync(client.GetStream(), _certificate,
                            new ServerHello(_local, _epoch), peer.Certificate, TimeSpan.FromSeconds(_service.Budgets.HandshakeSeconds), deadline.Token).ConfigureAwait(false);
                        _epoch = stream.Remote.ControlEpoch;
                        if (_epoch == null || _epoch == Guid.Empty)
                        { stream.Dispose(); throw new AuthenticationException("Lobby 未提供有效 epoch。"); }
                        if (_service.Role == ServerRole.Gateway)
                        {
                            _gateway = new GatewayService(_service, _local, _epoch.Value, stream.Remote.Peer,
                                TrySendWorkerMessage, ready =>
                                {
                                    if (_lifetime.SetAvailability(ready))
                                    { Report(ready ? "ready" : "unavailable"); }
                                }, ResetPeerLink, log: _log);
                        }
                        if (_service.Role == ServerRole.Auth)
                        {
                            _control = new ControlMailbox(_local.ServiceId, new AuthSessions(_epoch.Value, stream.Remote.Peer,
                                _service.Budgets, TrySendWorkerMessage, TimeProvider.System, ControlFailed), ControlFailed);
                        }
                        if (_createWorker != null)
                        {
                            IGameWorkerService worker = _createWorker(_local, _epoch.Value, stream.Remote.Peer, TrySendWorkerMessage);
                            _worker = new GameWorkerSession(worker, stream.Remote.Peer, TrySendWorkerMessage, _service, ControlFailed,
                                _local, _epoch.Value, peer.Budgets.MaxFrameBytes);
                        }
                        Track(client, stream, peer, capacity, handshakes, admission.Token, connections.Token);
                    }
                    catch { client.Dispose(); capacity.Release(); throw; }
                }
                foreach (ServiceConfiguration peer in Outgoing().Where(peer => peer.Role != ServerRole.Lobby))
                {
                    StartRetryingPeer(peer, capacity, handshakes, admission.Token, connections.Token);
                }
                if (_service.InternalEndpoint != null)
                {
                    listener = new TcpListener(_service.InternalEndpoint);
                    listener.Start();
                    accepting = AcceptLoopAsync(listener, capacity, handshakes, admission.Token, connections.Token);
                }
                _lifetime.MarkLive();
                Report("live");
                _gateway?.Start();
                if (_control != null && !admission.IsCancellationRequested)
                { _lifetime.MarkReady(); Report("ready"); }
                if (_worker != null)
                {
                    await _lobbyConnected.Task.WaitAsync(admission.Token).ConfigureAwait(false);
                    await _worker.RegisterAsync(admission.Token).ConfigureAwait(false);
                }
                Task stopping = _worker == null ? Task.Delay(Timeout.Infinite, admission.Token)
                    : WaitForRoomDrainAsync(_worker, admission.Token);
                if (_gateway != null)
                { await RunGatewayAsync(_gateway, admission.Token).ConfigureAwait(false); }
                else if (listener == null)
                { await stopping.ConfigureAwait(false); }
                else
                { await await Task.WhenAny(accepting, stopping).ConfigureAwait(false); }
            }
            catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
            catch (Exception)
            {
                _lifetime.ReportCriticalFailure();
                Report("startup-or-admission-failed");
            }
            finally { BeginDrain(); }
            RoleStopResult result = await _lifetime.StopAsync(TimeSpan.FromSeconds(_service.Budgets.ShutdownSeconds)).ConfigureAwait(false);
            Report(result.Clean ? "stopped" : "unclean-stop");
            lock (_admissionGate)
            { _admissionStop = null; }
            return result;
        }

        private async Task RunGatewayAsync(GatewayService gateway, CancellationToken stop)
        {
            Task completion = gateway.Completion;
            Task first = await Task.WhenAny(_roomDrainRequested.Task, completion).WaitAsync(stop).ConfigureAwait(false);
            if (first == completion)
            { await completion.ConfigureAwait(false); return; }
            _lifetime.BeginDrain();
            gateway.BeginDrain();
            Report("client-draining");
            try
            { await gateway.Drained.WaitAsync(TimeSpan.FromSeconds(120), stop).ConfigureAwait(false); }
            catch (TimeoutException) { Report("client-drain-deadline"); }
        }

        private void ControlFailed()
        {
            _lifetime.ReportCriticalFailure();
            BeginDrain();
        }

        private async Task WaitForRoomDrainAsync(GameWorkerSession worker, CancellationToken stop)
        {
            await Task.WhenAny(_roomDrainRequested.Task, worker.RetirementRequested).WaitAsync(stop).ConfigureAwait(false);
            _lifetime.BeginDrain();
            Report("room-draining");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromMinutes(30));
            try
            { await worker.DrainRoomsAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested && deadline.IsCancellationRequested)
            { Report("room-drain-deadline"); }
        }

        private IEnumerable<ServiceConfiguration> Outgoing()
        {
            if (_service.Role == ServerRole.Lobby)
            { return Array.Empty<ServiceConfiguration>(); }
            return _deployment.Services.Where(peer => peer.Role == ServerRole.Lobby || (_service.Role != ServerRole.Game && peer.Role == ServerRole.Game) ||
                (_service.Role == ServerRole.Gateway && peer.Role == ServerRole.Auth)).OrderBy(peer => peer.Role == ServerRole.Lobby ? 0 : 1).ThenBy(peer => peer.ServiceId, StringComparer.Ordinal);
        }

        private void StartRetryingPeer(ServiceConfiguration peer, SemaphoreSlim capacity, SemaphoreSlim handshakes,
            CancellationToken admission, CancellationToken connections)
        {
            long id = Interlocked.Increment(ref _connectionSequence);
            var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task task = RetryPeerAsync(begin.Task, id, peer, capacity, handshakes, admission, connections);
            _connections[id] = task;
            begin.SetResult();
        }

        private async Task RetryPeerAsync(Task begin, long id, ServiceConfiguration peer, SemaphoreSlim capacity,
            SemaphoreSlim handshakes, CancellationToken admission, CancellationToken connections)
        {
            await begin.ConfigureAwait(false);
            int failures = 0;
            try
            {
                while (!admission.IsCancellationRequested)
                {
                    await capacity.WaitAsync(admission).ConfigureAwait(false);
                    using var client = new TcpClient { NoDelay = true };
                    try
                    {
                        await handshakes.WaitAsync(admission).ConfigureAwait(false);
                        AuthenticatedServerStream stream;
                        try
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(admission);
                            deadline.CancelAfter(TimeSpan.FromSeconds(_service.Budgets.HandshakeSeconds));
                            await client.ConnectAsync(peer.InternalEndpoint!, deadline.Token).ConfigureAwait(false);
                            stream = await AuthenticatedServerStream.ConnectAsync(client.GetStream(), _certificate,
                                new ServerHello(_local, _epoch), peer.Certificate, TimeSpan.FromSeconds(_service.Budgets.HandshakeSeconds), deadline.Token).ConfigureAwait(false);
                        }
                        finally { handshakes.Release(); }
                        failures = 0;
                        await RunConnectionAsync(id, stream, connections, recoverWorker: _worker != null && peer.Role == ServerRole.Lobby).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (admission.IsCancellationRequested) { break; }
                    catch (Exception) { Report("peer-unavailable"); }
                    finally { capacity.Release(); }
                    int ceiling = Math.Min(5000, 250 << failures);
                    failures = Math.Min(failures + 1, 4);
                    await Task.Delay(Random.Shared.Next(ceiling / 2, ceiling + 1), admission).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
            finally { _connections.TryRemove(id, out _); }
        }

        private async Task AcceptLoopAsync(TcpListener listener, SemaphoreSlim capacity, SemaphoreSlim handshakes,
            CancellationToken admission, CancellationToken connections)
        {
            while (!admission.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(admission).ConfigureAwait(false);
                client.NoDelay = true;
                if (!capacity.Wait(0))
                { client.Dispose(); continue; }
                if (!handshakes.Wait(0))
                { capacity.Release(); client.Dispose(); continue; }
                long id = Interlocked.Increment(ref _connectionSequence);
                var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task task = AuthenticateIncomingAsync(begin.Task, id, client, capacity, handshakes, admission, connections);
                _connections[id] = task;
                begin.SetResult();
            }
        }

        private async Task AuthenticateIncomingAsync(Task begin, long id, TcpClient client, SemaphoreSlim capacity,
            SemaphoreSlim handshakes, CancellationToken admission, CancellationToken connections)
        {
            await begin.ConfigureAwait(false);
            try
            {
                ServerCertificateIdentity[] allowed = _deployment.Services.Where(peer =>
                    _service.Role == ServerRole.Lobby ? peer.Role != ServerRole.Lobby :
                    peer.Role == ServerRole.Gateway || (_service.Role == ServerRole.Game && peer.Role == ServerRole.Auth)).Select(peer => peer.Certificate).ToArray();
                AuthenticatedServerStream stream;
                try
                {
                    stream = await AuthenticatedServerStream.AcceptAsync(client.GetStream(), _certificate, new ServerHello(_local, _epoch),
                        allowed, TimeSpan.FromSeconds(_service.Budgets.HandshakeSeconds), admission).ConfigureAwait(false);
                }
                finally { handshakes.Release(); }
                await RunConnectionAsync(id, stream, connections).ConfigureAwait(false);
            }
            catch (Exception) { Report("connection-closed"); }
            finally { client.Dispose(); capacity.Release(); _connections.TryRemove(id, out _); }
        }

        private void Track(TcpClient client, AuthenticatedServerStream stream, ServiceConfiguration peer, SemaphoreSlim capacity,
            SemaphoreSlim handshakes, CancellationToken admission, CancellationToken cancellationToken)
        {
            long id = Interlocked.Increment(ref _connectionSequence);
            var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task task = RunOutgoingAsync(begin.Task, id, client, stream, peer, capacity, handshakes, admission, cancellationToken);
            _connections[id] = task;
            begin.SetResult();
        }

        private async Task RunOutgoingAsync(Task begin, long id, TcpClient client, AuthenticatedServerStream stream, ServiceConfiguration peer,
            SemaphoreSlim capacity, SemaphoreSlim handshakes, CancellationToken admission, CancellationToken cancellationToken)
        {
            await begin.ConfigureAwait(false);
            try
            { await RunConnectionAsync(id, stream, cancellationToken).ConfigureAwait(false); }
            catch (Exception) { Report("connection-closed"); }
            finally
            {
                client.Dispose();
                capacity.Release();
                _connections.TryRemove(id, out _);
                if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _stopping) == 0 && stream.Remote.Peer.Role == ServerRole.Lobby)
                {
                    if (_worker?.Registered == true && !admission.IsCancellationRequested)
                    { StartRetryingPeer(peer, capacity, handshakes, admission, cancellationToken); }
                    else
                    { ControlFailed(); }
                }
            }
        }

        private async Task RunConnectionAsync(long id, AuthenticatedServerStream stream, CancellationToken cancellationToken, bool recoverWorker = false)
        {
            using (stream)
            {
                if (Volatile.Read(ref _stopping) != 0)
                { return; }
                if (_epoch == null || ((_worker != null || stream.Remote.ControlEpoch != null) && stream.Remote.ControlEpoch != _epoch))
                { throw new AuthenticationException("控制 epoch 不一致。"); }
                if (recoverWorker && !_worker!.SameLobby(stream.Remote.Peer))
                { throw new AuthenticationException("对账要求原 Lobby 进程。"); }
                using var link = new ServerLink(stream, new ServerReceiveContext(_local, stream.Remote.Peer, _epoch), _service.Budgets);
                if (!_peerLinks.TryAdd(stream.Remote.Peer.ServiceId, link))
                { throw new AuthenticationException("同一对端已有活动链路。"); }
                _links[id] = link;
                if (Volatile.Read(ref _stopping) != 0)
                {
                    _peerLinks.TryRemove(stream.Remote.Peer.ServiceId, out _);
                    _links.TryRemove(id, out _);
                    return;
                }
                GatewayBindingWindow? bindings = null;
                if (_worker != null && stream.Remote.Peer.Role == ServerRole.Gateway)
                {
                    bindings = new GatewayBindingWindow();
                    _bindingWindows[stream.Remote.Peer] = bindings;
                }
                _control?.Connected(stream.Remote.Peer);
                using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task Deliver(ServerMessage message, CancellationToken token)
                {
                    if (message.Envelope.BodyCase == ServerBody.LinkPing)
                    {
                        SendAdmission result = link.TrySend(message.OperationId, new ServerEnvelope { LinkPong = new() { Nonce = message.Envelope.LinkPing.Nonce } }, out Task? written);
                        if (written != null)
                        { _ = ObserveSendAsync(written); }
                        if (result != SendAdmission.Accepted)
                        { throw new IOException("心跳应答未获接纳。"); }
                        return Task.CompletedTask;
                    }
                    if (message.Envelope.BodyCase == ServerBody.LinkPong)
                    { return Task.CompletedTask; }
                    if (_worker != null)
                    {
                        if (message.Envelope.BodyCase == ServerBody.RegisterWorkerResult && Volatile.Read(ref _stopping) != 0)
                        { return Task.CompletedTask; }
                        if (message.Envelope.BodyCase == ServerBody.BindPlayer && _worker.Registered)
                        { return DeliverBindingAsync(message, _worker, token); }
                        return _worker.DeliverAsync(message, () => { if (_lifetime.SetAvailability(true)) { Report("ready"); } }, token);
                    }
                    if (_gateway != null)
                    { _gateway.Deliver(message); }
                    else if (_control != null)
                    { _control.Deliver(message); }
                    else
                    { Report("business-not-ready"); }
                    return Task.CompletedTask;
                }
                Task run = _worker == null ? link.RunAsync(Deliver, heartbeatStop.Token) :
                    link.RunWorkerAsync(Deliver, () => _worker.Registered, heartbeatStop.Token);
                _gateway?.Connected(stream.Remote.Peer);
                Report("server-link-opened", stream.Remote.Peer);
                if (stream.Remote.Peer.Role == ServerRole.Lobby)
                { _lobbyConnected.TrySetResult(); }
                Task heartbeat = HeartbeatAsync(link, heartbeatStop.Token);
                try
                {
                    if (_worker != null && stream.Remote.Peer.Role == ServerRole.Lobby)
                    {
                        if (recoverWorker)
                        {
                            try
                            { await _worker.OfferInventoryAsync().ConfigureAwait(false); }
                            catch
                            {
                                link.Dispose();
                                try
                                { await run.ConfigureAwait(false); }
                                catch (Exception) { }
                                throw;
                            }
                        }
                        await Task.WhenAny(link.Closed, run).ConfigureAwait(false);
                        if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
                        {
                            // 控制链路失效即封住玩法入口，无须等待该链路的慢房间回调退出。
                            if (_worker.Registered)
                            {
                                if (_lifetime.SetAvailability(false))
                                { Report("control-unavailable"); }
                                await _worker.SuspendAsync().ConfigureAwait(false);
                            }
                            else
                            { ControlFailed(); }
                        }
                    }
                    await run.ConfigureAwait(false);
                }
                finally
                {
                    heartbeatStop.Cancel();
                    try
                    { await heartbeat.ConfigureAwait(false); }
                    catch (Exception) { }
                    try
                    {
                        if (bindings != null)
                        {
                            _bindingWindows.TryRemove(stream.Remote.Peer, out _);
                            await bindings.End().WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                        if (_worker != null)
                        { await _worker.DisconnectAsync(stream.Remote.Peer, cancellationToken).ConfigureAwait(false); }
                    }
                    finally
                    {
                        _log?.Write("server-link-closed", Volatile.Read(ref _stopping) == 0 ? LogLevel.Warn : LogLevel.Info, peer: stream.Remote.Peer);
                        _gateway?.Disconnected(stream.Remote.Peer);
                        _control?.Disconnected(stream.Remote.Peer);
                        _links.TryRemove(id, out _);
                        _peerLinks.TryRemove(stream.Remote.Peer.ServiceId, out _);
                    }
                }
            }
        }

        private async Task DeliverBindingAsync(ServerMessage request, GameWorkerSession worker, CancellationToken token)
        {
            var p = request.Envelope.BindPlayer;
            var connection = request.Connection!;
            var target = new ServerPeer(connection.GatewayId, connection.GatewayBootId, ServerRole.Gateway);
            if (!_bindingWindows.TryGetValue(target, out var bindings) || !bindings.TryEnter())
            {
                var result = new ServerEnvelope { BindingResult = new() { Code = "ServiceUnavailable", PlayerId = p.PlayerId, Route = p.Route, Connection = p.Connection } };
                TrySendWorkerMessage(request.Source, request.OperationId, result);
                return;
            }
            try
            { await worker.DeliverAsync(request, () => throw new InvalidOperationException(), token).ConfigureAwait(false); }
            finally { bindings.Exit(); }
        }

        private void ResetPeerLink(ServerPeer peer)
        {
            if (_peerLinks.TryGetValue(peer.ServiceId, out var link) && link.Remote == peer)
            { link.Dispose(); }
        }

        private bool TrySendWorkerMessage(ServerPeer target, Guid operationId, ServerEnvelope payload)
        {
            if (!_peerLinks.TryGetValue(target.ServiceId, out ServerLink? link) || link.Remote != target)
            { return false; }
            SendAdmission admission;
            Task? written;
            try
            { admission = link.TrySend(operationId, payload, out written); }
            catch (ArgumentException) when (target.Role == ServerRole.Lobby)
            {
                link.Dispose();
                return false;
            }
            if (written != null)
            { _ = ObserveSendAsync(written); }
            // Lobby 必须获知房间关闭。控制事实无法交付时，沿控制链路丢失流程排空 Worker。
            if (admission != SendAdmission.Accepted && target.Role == ServerRole.Lobby)
            { link.Dispose(); }
            return admission == SendAdmission.Accepted;
        }

        private static async Task HeartbeatAsync(ServerLink link, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            long sequence = 0;
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var payload = new ServerEnvelope { LinkPing = new() { Nonce = checked(++sequence) } };
                if (link.TrySend(Guid.NewGuid(), payload, out Task? written) != SendAdmission.Accepted)
                { return; }
                await written!.ConfigureAwait(false);
            }
        }
        private static async Task ObserveSendAsync(Task written) { try { await written.ConfigureAwait(false); } catch (Exception) { } }
        private void Report(string name, ServerPeer? peer = null)
        {
            try
            {
                RoleState state = _lifetime.State;
                var level = name is "unclean-stop" or "startup-or-admission-failed" ? LogLevel.Error :
                    name is "unavailable" or "control-unavailable" or "peer-unavailable" or "connection-closed" ? LogLevel.Warn : LogLevel.Info;
                _log?.Write(name, level, peer: peer);
                _report(new HostStatus(_local.ServiceId, _local.BootId, state, state == RoleState.Ready, name) { Peer = peer });
            }
            catch (Exception) { _lifetime.ReportCriticalFailure(); }
        }
    }
}
