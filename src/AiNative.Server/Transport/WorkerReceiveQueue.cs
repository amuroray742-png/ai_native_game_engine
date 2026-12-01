using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Protocol.Messages;

using ServerBody = AiNative.Server.Protocol.Wire.ServerEnvelope.BodyOneofCase;

namespace AiNative.Server.Transport
{
    /// <summary>每条 Worker 链路独占。每个排队和执行中的 DTO 持有原始帧额度，直至处理完成或连接取消。</summary>
    internal sealed class WorkerReceiveQueue
    {
        private sealed record Entry(ServerMessage Message, ReceivedFrame Frame);
        private readonly record struct Key(Guid Id, bool Allocation);
        private readonly object _gate = new();
        private readonly Dictionary<Key, Queue<Entry>> _queues = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action _abort;
        private Exception? _failure;
        private bool _closed;

        internal WorkerReceiveQueue(Action abort) => _abort = abort;

        // 返回 true 时帧的所有权已转交本队列。控制握手和心跳留在读取循环中。
        internal bool TryDispatch(ServerMessage message, ReceivedFrame frame,
            Func<ServerMessage, CancellationToken, Task> handle, CancellationToken token)
        {
            Key key;
            if (message.Envelope.BodyCase is ServerBody.AllocateRoom or ServerBody.QueryAllocation)
            { key = new Key(ServerUuid.Read((message.Envelope.AllocateRoom?.AllocationId ?? message.Envelope.QueryAllocation.AllocationId)), true); }
            else if (message.Room is { } route)
            { key = new Key(route.RoomId, false); }
            else
            { return false; }

            lock (_gate)
            {
                if (_closed)
                {
                    frame.Dispose();
                    return true;
                }
                if (_queues.TryGetValue(key, out Queue<Entry>? queue))
                {
                    queue.Enqueue(new Entry(message, frame));
                    return true;
                }
                queue = new Queue<Entry>();
                queue.Enqueue(new Entry(message, frame));
                _queues.Add(key, queue);
                _ = Task.Run(() => RunAsync(key, queue, handle, token));
                return true;
            }
        }

        internal Task StopAsync()
        {
            lock (_gate)
            {
                _closed = true;
                CompleteIfDrained();
                return _drained.Task;
            }
        }

        private async Task RunAsync(Key key, Queue<Entry> queue, Func<ServerMessage, CancellationToken, Task> handle, CancellationToken token)
        {
            while (true)
            {
                Entry? entry;
                lock (_gate)
                {
                    if (!queue.TryDequeue(out entry))
                    {
                        _queues.Remove(key);
                        CompleteIfDrained();
                        return;
                    }
                }
                using (entry.Frame)
                {
                    if (token.IsCancellationRequested)
                    { continue; }
                    try
                    { await handle(entry.Message, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception error)
                    {
                        lock (_gate)
                        {
                            _closed = true;
                            _failure ??= error;
                        }
                        _abort();
                    }
                }
            }
        }

        private void CompleteIfDrained()
        {
            if (!_closed || _queues.Count != 0)
            { return; }
            if (_failure == null)
            { _drained.TrySetResult(); }
            else
            { _drained.TrySetException(_failure); }
        }
    }
}
