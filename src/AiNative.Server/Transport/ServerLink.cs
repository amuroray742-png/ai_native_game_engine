using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Actors;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;

namespace AiNative.Server.Transport
{
    /// <summary>
    /// 一个已认证进程连接的唯一读写所有者。不自动重连/重放，不执行玩法，不把投递或发送成功当业务提交。
    /// deliver/rejected 必须同步、非阻塞，只投递本地消息；每次回调独占已解码 DTO。
    /// </summary>
    public sealed class ServerLink : IDisposable
    {
        private readonly AuthenticatedServerStream _connection;
        private readonly ServerReceiveContext _context;
        private readonly ServerBudgets _budgets;
        private readonly FramedStream _frames;
        private readonly BoundedSendQueue _send;
        private readonly WorkerReceiveQueue? _workerReceive;
        private readonly CancellationTokenSource _abort = new CancellationTokenSource();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken _abortToken;
        private int _started;
        private int _disposed;

        public ServerLink(AuthenticatedServerStream connection, ServerReceiveContext context, ServerBudgets budgets)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(budgets);
            budgets.Validate();
            if (context.AllowRegistration || context.ControlEpoch == null || context.ControlEpoch == Guid.Empty)
            {
                throw new ArgumentException("ServerLink 必须在宿主确认控制 epoch 后建立，不保留空 epoch 注册例外。");
            }
            if (connection.Remote.Peer != context.Remote)
            { throw new ArgumentException("接收上下文必须使用认证对端身份。"); }
            _connection = connection;
            _context = context;
            _budgets = budgets;
            _abortToken = _abort.Token;
            _frames = new FramedStream(connection.Stream, budgets.MaxFrameBytes,
                new FrameBudget(budgets.ReceiveFrames, budgets.ReceiveBytes), new FrameBudget(1, budgets.MaxFrameBytes));
            _send = new BoundedSendQueue(budgets.Send);
            if (_context.Local.Role == ServerRole.Game)
            { _workerReceive = new WorkerReceiveQueue(Dispose); }
        }

        /// <summary>只在循环已启动后接纳。route 消息沿同一 roomId 队列，路由无关消息走控制额度。</summary>
        public SendAdmission TrySend(Guid operationId, ServerEnvelope payload, out Task? written)
        {
            written = null;
            if (Volatile.Read(ref _started) == 0 || Volatile.Read(ref _disposed) != 0)
            { return SendAdmission.Stopped; }
            long encoding = ServerMetrics.Start(ServerMetrics.Encode);
            byte[] bytes = ServerCodec.Encode(payload, operationId, _context.Local, _context.Remote,
                _context.ControlEpoch, _context.ControlEpoch);
            ServerMetrics.Finish(ServerMetrics.Encode, encoding);
            if (bytes.Length > _budgets.MaxFrameBytes)
            { throw new ArgumentException("消息超出本连接配置的帧上限。"); }
            if (payload.RoomField is { } route)
            {
                return _send.TryEnqueueRoute(ServerUuid.Read(route.RoomId), bytes, out written);
            }
            SendAdmission result = _send.TryEnqueueControl(bytes, out written);
            // 控制额度失败不能静默丢失监督/心跳；故障交给进程监督者。
            if (result == SendAdmission.Full)
            { Dispose(); }
            return result;
        }

        /// <summary>停止发送接纳，排空后关闭整条连接；调用方等待 RunAsync，期限到则 Dispose 中断。</summary>
        public void CompleteSending() => _send.Complete();

        public ServerPeer Remote => _context.Remote;

        /// <summary>收发已经终止；已在执行的房间回调可能仍在退出。</summary>
        internal Task Closed => _closed.Task;

        /// <summary>停止接纳新的房间请求，等待已接纳的房间队列排空。</summary>
        public Task DrainWorkerRequestsAsync() => _workerReceive?.StopAsync() ?? Task.CompletedTask;

        public Task RunAsync(Func<ServerMessage, PostResult> deliver,
            Action<ServerMessage, PostResult> rejected, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(deliver);
            ArgumentNullException.ThrowIfNull(rejected);
            return RunAsync((message, _) =>
            {
                PostResult admission = deliver(message);
                if (admission != PostResult.Accepted)
                { rejected(message, admission); }
                return Task.CompletedTask;
            }, cancellationToken);
        }

        /// <summary>每条链路最多保留一个在途处理，等待业务接纳或完成后才读取下一帧。</summary>
        public Task RunAsync(Func<ServerMessage, CancellationToken, Task> handle, CancellationToken cancellationToken) =>
            RunCoreAsync(handle, null, cancellationToken);

        /// <summary>已注册 Worker 按房间并发处理；分配和分配查询按 allocationId 排队。</summary>
        public Task RunWorkerAsync(Func<ServerMessage, CancellationToken, Task> handle, Func<bool> registered, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(registered);
            if (_workerReceive == null)
            { throw new InvalidOperationException("仅 Game 角色可以分派房间请求。"); }
            return RunCoreAsync(handle, registered, cancellationToken);
        }

        private async Task RunCoreAsync(Func<ServerMessage, CancellationToken, Task> handle, Func<bool>? registered, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(handle);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            { throw new InvalidOperationException("ServerLink 只能运行一次。"); }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortToken);
            Task reader = ReadLoopAsync(handle, registered, lifetime.Token);
            Task writer = _send.RunAsync(_frames, lifetime.Token, TimeSpan.FromSeconds(_budgets.WriteSeconds));
            Exception? failure = null;
            Task first = await Task.WhenAny(reader, writer).ConfigureAwait(false);
            try
            { await first.ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            finally
            {
                _closed.TrySetResult();
                lifetime.Cancel();
                Dispose();
                try
                { await Task.WhenAll(reader, writer).ConfigureAwait(false); }
                catch (Exception error)
                {
                    if (failure == null && error is not OperationCanceledException)
                    { failure = error; }
                }
                try
                { await DrainWorkerRequestsAsync().ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
            }
            if (failure != null)
            { ExceptionDispatchInfo.Capture(failure).Throw(); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            { return; }
            _send.Complete();
            _abort.Cancel();
            _connection.Dispose();
            _abort.Dispose();
        }

        private async Task ReadLoopAsync(Func<ServerMessage, CancellationToken, Task> handle, Func<bool>? registered, CancellationToken cancellationToken)
        {
            int turnFrames = 0;
            int turnBytes = 0;
            while (true)
            {
                ReceivedFrame? frame;
                try
                {
                    frame = await _frames.ReadAsync(cancellationToken,
                        TimeSpan.FromSeconds(_budgets.ReadSeconds), TimeSpan.FromSeconds(_budgets.FrameSeconds)).ConfigureAwait(false);
                }
                catch (IOException error) when (error.InnerException is ObjectDisposedException &&
                    cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
                {
                    // Local teardown can dispose the TLS stream while a cancelled read is still unwinding.
                    throw new OperationCanceledException("Connection closed during read.", error, cancellationToken);
                }
                if (frame == null)
                { return; }
                try
                {
                    if (!ServerCodec.TryDecode(frame.Body, _context, out ServerMessage? message, out ServerMessageError error))
                    { throw new InvalidDataException($"内部消息拒绝：{error}。"); }
                    turnFrames++;
                    turnBytes += frame.Body.Length;
                    if (registered?.Invoke() == true && _workerReceive!.TryDispatch(message!, frame, handle, cancellationToken))
                    { frame = null; }
                    else
                    { await handle(message!, cancellationToken).ConfigureAwait(false); }
                }
                finally { frame?.Dispose(); }
                if (turnFrames >= 32 || turnBytes >= 64 * 1024)
                {
                    turnFrames = 0;
                    turnBytes = 0;
                    await Task.Yield();
                }
            }
        }
    }
}
