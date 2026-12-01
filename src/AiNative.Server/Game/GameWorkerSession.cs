using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Configuration;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using ServerBody = AiNative.Server.Protocol.Wire.ServerEnvelope.BodyOneofCase;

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
        private readonly Action _controlExpired;
        private readonly TimeProvider _clock;
        private static readonly TimeSpan RecoveryLimit = TimeSpan.FromSeconds(15);
        private long? _lostAt;
        private ITimer? _deadline;
        private Guid? _inventoryId;
        private bool _awaitingResume;
        private readonly ServerPeer _local;
        private readonly Guid _epoch;
        private readonly int _pageLimit;
        private WorkerInventoryPages? _pages;
        private Task _paused = Task.CompletedTask;
        private int _handlers;
        private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Registered { get { lock (_gate) { return _ready; } } }

        internal GameWorkerSession(IGameWorkerService worker, ServerPeer lobby, SendWorkerMessage send, ServiceConfiguration service,
            Action controlExpired, ServerPeer local, Guid epoch, int lobbyFrameLimit, TimeProvider? clock = null)
        {
            _controlExpired = controlExpired;
            _local = local;
            _epoch = epoch;
            _pageLimit = Math.Min(service.Budgets.MaxFrameBytes, lobbyFrameLimit);
            _clock = clock ?? TimeProvider.System;
            _worker = worker;
            _lobby = lobby;
            _send = send;
            _service = service;
        }

        internal async Task RegisterAsync(CancellationToken cancellationToken)
        {
            var payload = new ServerEnvelope
            {
                RegisterWorker = new()
                {
                    GameId = _service.GameId,
                    GameVersion = _service.GameVersion,
                    ConfigurationDigest = _service.ConfigurationDigest,
                    MaxRoomThreads = _service.Budgets.MaxRoomThreads
                }
            };
            if (!_send(_lobby, _registration, payload))
            { throw new IOException("Worker 注册消息未获接纳。"); }
            await _registered.Task.WaitAsync(TimeSpan.FromSeconds(_service.Budgets.ReadSeconds), cancellationToken).ConfigureAwait(false);
        }

        internal bool SameLobby(ServerPeer peer) => peer == _lobby;

        internal Task SuspendAsync()
        {
            lock (_gate)
            {
                _inventoryId = null;
                _awaitingResume = false;
                _pages = null;
                if (_lostAt.HasValue || _draining)
                { return _paused; }
                // 新失联必须立即开始计时。即使上一轮广播尚未返回，新消息也要排在暂停门禁之后。
                _lostAt = _clock.GetTimestamp();
                _deadline = _clock.CreateTimer(_ => CheckDeadline(), null, RecoveryLimit, Timeout.InfiniteTimeSpan);
                return _paused = PauseAfterAsync(_paused);
            }
        }

        private async Task PauseAfterAsync(Task previous)
        {
            try
            { await previous.ConfigureAwait(false); }
            finally { await _worker.SetControlAvailableAsync(false).ConfigureAwait(false); }
        }

        private bool Expired => _lostAt is long since && _clock.GetElapsedTime(since) >= RecoveryLimit;

        private void CheckDeadline()
        {
            lock (_gate)
            {
                if (_deadline == null || _lostAt is not long since || _draining)
                { return; }
                var remaining = RecoveryLimit - _clock.GetElapsedTime(since);
                if (remaining > TimeSpan.Zero)
                {
                    // 单次定时器可能早于单调时钟的截止点唤醒，调度时向上取整到毫秒。
                    _deadline.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
                    return;
                }
                _deadline.Dispose();
                _deadline = null;
                _controlExpired();
            }
        }

        internal async Task OfferInventoryAsync()
        {
            WorkerInventory inventory = await _worker.InventoryAsync().ConfigureAwait(false);
            Guid operation = Guid.NewGuid();
            lock (_gate)
            {
                if (_draining || !_lostAt.HasValue || Expired)
                { throw new IOException("控制恢复已截止。"); }
                _inventoryId = operation;
                _pages = new WorkerInventoryPages(inventory, _local, _lobby, _epoch, operation, _pageLimit);
                SendInventoryPage(operation);
            }
        }

        private void SendInventoryPage(Guid operation)
        {
            var page = _pages!.Next();
            if (!_send(_lobby, operation, page))
            { throw new IOException("对账清单未能交付。"); }
        }

        private async Task ConfirmInventoryAsync(ServerMessage message, Action markReady)
        {
            Task resumed;
            lock (_gate)
            {
                if (_draining || Expired || message.Source != _lobby || message.OperationId != _inventoryId || _pages == null)
                { throw new IOException("控制对账不匹配或已截止。"); }
                if (message.Envelope.BodyCase == ServerBody.WorkerInventoryPageResult)
                {
                    if (_pages.FinalSent || message.Envelope.WorkerInventoryPageResult.NextOffset != _pages.NextOffset)
                    { throw new IOException("控制清单页确认不匹配。"); }
                    SendInventoryPage(message.OperationId);
                    return;
                }
                if (!_pages.FinalSent || message.Envelope.ResultCode != "Ok")
                { throw new IOException("控制对账被拒绝或已截止。"); }
                if (message.Envelope.BodyCase == ServerBody.ReconcileWorkerResult)
                {
                    if (!_send(_lobby, message.OperationId, new ServerEnvelope { WorkerResumed = new() { ReconciliationId = WireUuid.Encode(message.OperationId) } }))
                    { throw new IOException("控制恢复确认未能交付。"); }
                    _awaitingResume = true;
                    return;
                }
                if (!_awaitingResume)
                { throw new IOException("未提交本次恢复确认。"); }
                _awaitingResume = false;
                _deadline?.Dispose();
                _deadline = null;
                _lostAt = null;
                _inventoryId = null;
                _pages = null;
                _paused = resumed = _worker.SetControlAvailableAsync(true);
            }
            await resumed.ConfigureAwait(false);
            lock (_gate)
            {
                if (!_lostAt.HasValue && !_draining && _paused == resumed)
                { markReady(); }
            }
        }

        internal Task RetirementRequested => _worker.RetirementRequested;
        internal Task DrainRoomsAsync(CancellationToken token) => _worker.DrainRoomsAsync(token);

        internal void BeginDrain()
        {
            lock (_gate)
            {
                _draining = true;
                _deadline?.Dispose();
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
            if (message.Envelope.BodyCase is ServerBody.WorkerInventoryPageResult or ServerBody.ReconcileWorkerResult or ServerBody.WorkerResumeResult)
            {
                await ConfirmInventoryAsync(message, markReady).ConfigureAwait(false);
                return;
            }
            Task paused;
            lock (_gate)
            {
                if (Expired)
                { throw new IOException("控制恢复已截止。"); }
                paused = _paused;
                if (_draining)
                { return; }
                if (message.Envelope.BodyCase == ServerBody.RegisterWorkerResult)
                {
                    if (_ready || message.Source != _lobby || message.OperationId != _registration || message.Envelope.ResultCode != "Ok")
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
            {
                await paused.ConfigureAwait(false);
                await _worker.HandleAsync(message, token).ConfigureAwait(false);
            }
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
