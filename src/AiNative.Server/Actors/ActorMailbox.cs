using System;
using System.Collections.Generic;
using AiNative.Server.Diagnostics;

namespace AiNative.Server.Actors
{
    // 控制预留只影响接纳条件。普通消息和可信控制消息共用 FIFO，按入队顺序处理。
    internal sealed class ActorMailbox<T> where T : notnull
    {
        private readonly object _gate = new object();
        private readonly Queue<(T Message, int Bytes, bool IsControl, long Enqueued)> _queue = new();
        private readonly int _maxMessages;
        private readonly long _maxBytes;
        private readonly Action _wake;
        private readonly int _reservedControlMessages;
        private readonly long _reservedControlBytes;
        private int _regularMessages;
        private long _regularBytes;
        private int _messages;
        private long _bytes;
        private bool _stopped;

        public ActorMailbox(int maxMessages, long maxBytes, Action wake, int reservedControlMessages = 0, long reservedControlBytes = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessages);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
            if (reservedControlMessages < 0 || reservedControlMessages >= maxMessages || reservedControlBytes < 0 || reservedControlBytes >= maxBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(reservedControlMessages), "控制预留必须非负且小于总预算。");
            }
            _reservedControlMessages = reservedControlMessages;
            _reservedControlBytes = reservedControlBytes;
            _maxMessages = maxMessages;
            _maxBytes = maxBytes;
            _wake = wake;
        }

        public PostResult TryPost(T message, int byteCount, bool isControl = false)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
            lock (_gate)
            {
                if (_stopped)
                {
                    return PostResult.Stopped;
                }
                if (_messages == _maxMessages || byteCount > _maxBytes - _bytes ||
                    (!isControl && (_regularMessages >= _maxMessages - _reservedControlMessages || byteCount > _maxBytes - _reservedControlBytes - _regularBytes)))
                {
                    return PostResult.Full;
                }
                _queue.Enqueue((message, byteCount, isControl, ServerMetrics.Start(ServerMetrics.ActorWait)));
                if (!isControl)
                { _regularMessages++; _regularBytes += byteCount; }
                _messages++;
                _bytes += byteCount;
            }
            _wake();
            return PostResult.Accepted;
        }

        // 出队只转交消息，处理完成后由执行器调用 Release 归还额度。
        public bool TryTake(out (T Message, int Bytes, bool IsControl) entry)
        {
            (T Message, int Bytes, bool IsControl, long Enqueued) queued;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out queued))
                { entry = default; return false; }
            }
            entry = (queued.Message, queued.Bytes, queued.IsControl);
            ServerMetrics.Finish(ServerMetrics.ActorWait, queued.Enqueued);
            return true;
        }

        public void Release(int bytes, bool isControl)
        {
            lock (_gate)
            {
                if (!isControl)
                { _regularMessages--; _regularBytes -= bytes; }
                _messages--;
                _bytes -= bytes;
            }
        }

        public bool IsDrained
        {
            get
            {
                lock (_gate)
                {
                    return _stopped && _messages == 0;
                }
            }
        }

        public bool HasPending
        {
            get
            {
                lock (_gate)
                {
                    return _queue.Count > 0;
                }
            }
        }

        public void Stop(bool discardPending)
        {
            lock (_gate)
            {
                _stopped = true;
                if (discardPending)
                {
                    while (_queue.TryDequeue(out var entry))
                    {
                        if (!entry.IsControl)
                        { _regularMessages--; _regularBytes -= entry.Bytes; }
                        _messages--;
                        _bytes -= entry.Bytes;
                    }
                }
            }
            _wake();
        }
    }
}
