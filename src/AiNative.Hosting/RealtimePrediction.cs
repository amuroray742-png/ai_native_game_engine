using System;
using System.Collections.Generic;

namespace AiNative.Hosting
{
    /// <summary>Client-owned disposable simulation of the state visible to this player.
    /// An authoritative frame replaces the entire predicted world, including colliding neighbors.</summary>
    public sealed class RealtimePrediction<TWorld, TCommand> : IDisposable where TWorld : class, IDisposable
    {
        private sealed class Input
        {
            public readonly long Sequence;
            public readonly TCommand Command;
            public long Step;
            public long? AppliedAt;

            public Input(long sequence, TCommand command, long step)
            { Sequence = sequence; Command = command; Step = step; }
        }

        private readonly Action<TWorld, TCommand> _apply;
        private readonly Action<TWorld> _step;
        private readonly int _maximumLead;
        private readonly List<Input> _pending = new List<Input>();
        private Func<TWorld>? _restore;
        private long _baseline, _processed, _lastIssued;

        public RealtimePrediction(Action<TWorld, TCommand> apply, Action<TWorld> step, int maximumLead = 24)
        {
            _apply = apply ?? throw new ArgumentNullException(nameof(apply));
            _step = step ?? throw new ArgumentNullException(nameof(step));
            if (maximumLead < 1)
            { throw new ArgumentOutOfRangeException(nameof(maximumLead)); }
            _maximumLead = maximumLead;
        }

        public TWorld? World { get; private set; }
        public long Tick { get; private set; }
        public bool HasPending => _pending.Count > 0;

        /// <summary>The receipt watermark must describe this exact simulation step.
        /// The restore function must own an immutable, recipient-visible frame.</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState)
        {
            if (tick < _baseline || processedRequest < _processed)
            { return; }
            if (restoreVisibleState == null)
            { throw new ArgumentNullException(nameof(restoreVisibleState)); }
            _baseline = tick;
            _processed = processedRequest;
            _lastIssued = Math.Max(_lastIssued, processedRequest);
            _pending.RemoveAll(input => input.Sequence <= processedRequest || input.AppliedAt <= tick);
            foreach (var input in _pending)
            {
                if (input.Step <= tick)
                { input.Step = checked(tick + 1); }
            }
            _restore = restoreVisibleState;
            Rebuild(Tick);
        }

        public void Predict(long requestSequence, TCommand command)
        {
            if (_restore == null || requestSequence <= _lastIssued)
            { throw new InvalidOperationException("Local inputs require a baseline and an increasing request sequence."); }
            _lastIssued = requestSequence;
            long step = checked(Tick + 1);
            _pending.Add(new Input(requestSequence, command, step));
            AdvanceTo(step);
        }

        public void Confirm(long sequence, bool accepted, long? appliedTick)
        {
            var input = _pending.Find(item => item.Sequence == sequence);
            if (input == null)
            { return; }
            if (!accepted || !appliedTick.HasValue || appliedTick.Value <= _baseline)
            {
                _pending.Remove(input);
            }
            else
            {
                input.AppliedAt = appliedTick;
                input.Step = appliedTick.Value;
            }
            Rebuild(Tick);
        }

        private void Rebuild(long target)
        {
            World?.Dispose();
            World = null;
            Tick = _baseline;
            if (HasPending)
            { AdvanceTo(Math.Max(target, checked(_baseline + 1))); }
        }

        public void AdvanceTo(long tick)
        {
            if (_restore == null || !HasPending)
            { return; }
            long end = Math.Min(tick, _baseline + Math.Min(long.MaxValue - _baseline, _maximumLead));
            if (Tick >= end)
            { return; }
            World ??= _restore();
            while (Tick < end)
            {
                long next = Tick + 1;
                foreach (var input in _pending)
                {
                    if (input.Step == next)
                    { _apply(World, input.Command); }
                }
                _step(World);
                Tick = next;
            }
        }

        public void Reset()
        {
            _pending.Clear();
            _restore = null;
            _baseline = _lastIssued = _processed = 0;
            Rebuild(0);
        }

        public void Dispose() => Reset();
    }
}
