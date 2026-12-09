using System;
using System.Collections.Generic;

namespace AiNative.Hosting
{
    /// <summary>Decides when one player's complete button sample should be sent in a fixed-step room.</summary>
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

        /// <summary>Call with freshly polled held keys and this sample's one-shot presses when the transport
        /// has a slot. On true, send buttons with the reserved sequence. A skipped poll never commits a send.</summary>
        public bool TrySample(long step, long sequence, ulong heldButtons, ulong pressedButtons, out ulong buttons,
            bool heldValuesChanged = false)
        {
            buttons = heldButtons | pressedButtons;
            bool refreshDue = _awaitingRelease && (_refreshOnResume || step - _lastSentStep >= _interval);
            if (heldButtons == _lastHeld && !heldValuesChanged && pressedButtons == 0 && !refreshDue)
            { return false; }

            // After a non-consuming transport error the next request may reuse its sequence.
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

        /// <summary>Only an accepted all-up sample from the current hold/release cycle can stop refreshes.</summary>
        public void Confirm(long sequence, bool accepted)
        {
            if (!_pendingReleases.Remove(sequence) || !accepted)
            { return; }
            _awaitingRelease = false;
            _pendingReleases.Clear();
        }

        /// <summary>Retire old receipts when the link breaks. Refresh active keys as soon as sending resumes.</summary>
        public void Resynchronize()
        {
            _pendingReleases.Clear();
            _refreshOnResume = _awaitingRelease;
        }

        /// <summary>Begin a new input history when the authoritative room clears its keys.</summary>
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
