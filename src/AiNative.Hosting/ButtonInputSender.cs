using System;
using System.Collections.Generic;

namespace AiNative.Hosting
{
    /// <summary>决定固定步房间何时发送一名玩家的完整按键采样。</summary>
    public sealed class ButtonInputSender
    {
        public const int DefaultResendIntervalSteps = 6;

        private readonly HashSet<long> _pendingReleases = new HashSet<long>();
        private readonly int _interval;
        private ulong _lastHeld;
        private long _lastSentStep;
        private bool _awaitingRelease, _refreshOnResume;

        public ButtonInputSender(int resendIntervalSteps = DefaultResendIntervalSteps)
        {
            if (resendIntervalSteps < 1)
            { throw new ArgumentOutOfRangeException(nameof(resendIntervalSteps)); }
            _interval = resendIntervalSteps;
        }

        /// <summary>传输可写时，传入刚采样的持续键与本次的一次性按键。返回 true 时使用预留序号发送。跳过的采样不计为已发送。</summary>
        public bool TrySample(long step, long sequence, ulong heldButtons, ulong pressedButtons, out ulong buttons,
            bool heldValuesChanged = false)
        {
            buttons = heldButtons | pressedButtons;
            bool refreshDue = _awaitingRelease && (_refreshOnResume || step - _lastSentStep >= _interval);
            if (heldButtons == _lastHeld && !heldValuesChanged && pressedButtons == 0 && !refreshDue)
            { return false; }

            // 传输失败且请求未被消费时，下一条请求可以复用原序号。
            _pendingReleases.Remove(sequence);
            _refreshOnResume = false;
            _lastSentStep = step;
            _lastHeld = heldButtons;
            if (heldButtons != 0)
            {
                _awaitingRelease = true;
                _pendingReleases.Clear();
            }
            else if (_awaitingRelease && buttons == 0)
            { _pendingReleases.Add(sequence); }
            return true;
        }

        /// <summary>只有当前按住和松开周期内的全松采样获确认，才会停止补发。</summary>
        public void Confirm(long sequence, bool accepted)
        {
            if (!_pendingReleases.Remove(sequence) || !accepted)
            { return; }
            _awaitingRelease = false;
            _pendingReleases.Clear();
        }

        /// <summary>断线时使旧回执失效。恢复发送后尽快补发仍按住的键。</summary>
        public void Resynchronize()
        {
            _pendingReleases.Clear();
            _refreshOnResume = _awaitingRelease;
        }

        /// <summary>权威房间清键时开始新的输入历史。</summary>
        public void Reset()
        {
            _refreshOnResume = false;
            _lastHeld = 0;
            _lastSentStep = 0;
            _awaitingRelease = false;
            _pendingReleases.Clear();
        }
    }
}
