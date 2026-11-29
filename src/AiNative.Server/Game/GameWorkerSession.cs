using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Configuration;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Game
{
    /// <summary>注册只接受原 Lobby 的关联应答。关闭时先封住业务入口，再等已接纳回调和房间退出。</summary>
    internal sealed class GameWorkerSession
    {
        private readonly IGameWorkerService _worker;
        private readonly ServerPeer _lobby;
        private readonly SendWorkerMessage _send;
        private readonly ServiceConfiguration _service;
        private readonly Guid _registration = Guid.NewGuid();
        private readonly object _gate = new();
        private bool _ready;
        private bool _draining;
        private int _handlers;
        private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Registered { get { lock (_gate) { return _ready; } } }

        internal GameWorkerSession(IGameWorkerService worker, ServerPeer lobby, SendWorkerMessage send, ServiceConfiguration service)
        {
            _worker = worker;
            _lobby = lobby;
            _send = send;
            _service = service;
        }

        internal async Task RegisterAsync(CancellationToken cancellationToken)
        {
            JsonElement payload = JsonSerializer.SerializeToElement(new
            {
                gameId = _service.GameId,
                gameVersion = _service.GameVersion,
                configurationDigest = _service.ConfigurationDigest,
                maxRoomThreads = _service.Budgets.MaxRoomThreads.ToString(CultureInfo.InvariantCulture)
            });
            if (!_send(_lobby, "RegisterWorker", _registration, payload))
            { throw new IOException("Worker 注册消息未获接纳。"); }
            await _registered.Task.WaitAsync(TimeSpan.FromSeconds(_service.Budgets.ReadSeconds), cancellationToken).ConfigureAwait(false);
        }

        internal Task RetirementRequested => _worker.RetirementRequested;
        internal Task DrainRoomsAsync(CancellationToken token) => _worker.DrainRoomsAsync(token);

        internal void BeginDrain()
        {
            lock (_gate)
            {
                _draining = true;
                if (_handlers == 0)
                { _idle.TrySetResult(); }
            }
        }

        internal async Task StopAsync(CancellationToken deadline)
        {
            BeginDrain();
            try
            { await _idle.Task.WaitAsync(deadline).ConfigureAwait(false); }
            finally { await _worker.StopAsync(deadline).ConfigureAwait(false); }
        }

        internal async Task DeliverAsync(ServerMessage message, Action markReady, CancellationToken token)
        {
            lock (_gate)
            {
                if (_draining)
                { return; }
                if (message.Type == "RegisterWorkerResult")
                {
                    if (_ready || message.Source != _lobby || message.OperationId != _registration || message.Payload.GetProperty("code").GetString() != "Ok")
                    { throw new InvalidDataException("Worker 注册应答不匹配或被拒绝。"); }
                    markReady();
                    _ready = true;
                    _registered.TrySetResult();
                    return;
                }
                if (!_ready)
                { throw new InvalidDataException("Worker 注册尚未完成。"); }
                _handlers++;
            }
            try
            { await _worker.HandleAsync(message, token).ConfigureAwait(false); }
            finally { ExitHandler(); }
        }

        internal async Task DisconnectAsync(ServerPeer peer, CancellationToken token)
        {
            if (peer.Role != ServerRole.Gateway)
            { return; }
            lock (_gate)
            {
                if (!_ready || _draining)
                { return; }
                _handlers++;
            }
            try
            { await _worker.PeerDisconnectedAsync(peer, token).ConfigureAwait(false); }
            finally { ExitHandler(); }
        }

        private void ExitHandler()
        {
            lock (_gate)
            {
                if (--_handlers == 0 && _draining)
                { _idle.TrySetResult(); }
            }
        }
    }
}
