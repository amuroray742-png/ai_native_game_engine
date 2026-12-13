#nullable enable
using System;

namespace AiNative.Unity.Multiplayer
{
    // 仅用单调时间安排重试和计算往返，UTC 用于匹配回复和估计上行。
    internal sealed class RoomLatencyProbe
    {
        private long? _nonce;
        private double _sentAt, _dueAt;

        internal long? UplinkMilliseconds { get; private set; }
        internal double? RoundTripMilliseconds { get; private set; }
        internal bool TimedOut { get; private set; }

        internal void Reset()
        {
            _nonce = null;
            _dueAt = 0;
            UplinkMilliseconds = null;
            RoundTripMilliseconds = null;
            TimedOut = false;
        }

        internal bool IsDue(double now) => now >= _dueAt;

        // 返回上一次请求是否已超时，宿主负责发送和通知。
        internal bool Begin(double now, long nonce)
        {
            if (_nonce.HasValue)
            {
                UplinkMilliseconds = null;
                RoundTripMilliseconds = null;
                TimedOut = true;
            }
            _nonce = nonce;
            _sentAt = now;
            _dueAt = now + 5;
            return TimedOut;
        }

        internal bool Receive(double now, long nonce, long? gatewayReceived)
        {
            if (_nonce != nonce || now >= _dueAt) { return false; }
            double elapsed = (now - _sentAt) * 1000;
            long? upstream = gatewayReceived - nonce;
            UplinkMilliseconds = upstream >= 0 && upstream <= Math.Ceiling(elapsed) ? upstream : null;
            RoundTripMilliseconds = elapsed;
            TimedOut = false;
            _nonce = null;
            _dueAt = now + 2;
            return true;
        }
    }
}
