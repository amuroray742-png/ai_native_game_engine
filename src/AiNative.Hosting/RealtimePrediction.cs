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
            public TCommand Command;
            public long Step;
            public long? AppliedAt;

            public Input(long sequence, TCommand command, long step)
            { Sequence = sequence; Command = command; Step = step; }
        }

        private readonly Action<TWorld, TCommand> _apply;
        private readonly Action<TWorld> _step;
        private readonly int _maximumLead;
        private readonly bool _useTargetSteps;
        private readonly List<Input> _pending = new List<Input>();
        private Func<TWorld>? _restore;
        private bool _predictFromBaseline;
        private long _baseline, _observedTick, _processed, _lastIssued;

        public RealtimePrediction(Action<TWorld, TCommand> apply, Action<TWorld> step, int maximumLead = 24)
            : this(apply, step, maximumLead, false) { }

        /// <summary>In target-step mode, queue inputs at immutable ticks. Only AdvanceTo runs physics,
        /// allowing the host to sample controls before advancing and to budget work per render.</summary>
        public RealtimePrediction(Action<TWorld, TCommand> apply, Action<TWorld> step, int maximumLead, bool useTargetSteps)
        {
            _apply = apply ?? throw new ArgumentNullException(nameof(apply));
            _step = step ?? throw new ArgumentNullException(nameof(step));
            if (maximumLead < 1)
            { throw new ArgumentOutOfRangeException(nameof(maximumLead)); }
            _maximumLead = maximumLead;
            _useTargetSteps = useTargetSteps;
        }

        public TWorld? World { get; private set; }
        public long Tick { get; private set; }
        public bool HasPending => _pending.Count > 0;
        public bool Enabled { get; private set; } = true;

        /// <summary>Switch local simulation for this client. Keep the latest authoritative baseline
        /// and outstanding inputs so enabling can resume without submitting any input again.</summary>
        public void SetEnabled(bool enabled)
        {
            if (Enabled == enabled)
            { return; }
            Enabled = enabled;
            Rebuild(Tick);
        }

        /// <summary>The receipt watermark must describe this exact simulation step.
        /// The restore function must own an immutable, recipient-visible frame.</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState) =>
            Correct(tick, processedRequest, restoreVisibleState, null);

        /// <summary>A local input may start from a delayed view. On an authoritative rebase,
        /// replay its recorded server step instead of the step on that older view.</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState, Func<TCommand, long>? serverStep) =>
            Correct(tick, processedRequest, restoreVisibleState, serverStep, false);

        /// <summary>When an acknowledged held input is still active, continue predicting from the
        /// snapshot between input changes, even after its last pending request has been confirmed.</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState, Func<TCommand, long>? serverStep,
            bool predictFromBaseline)
            => Reconcile(tick, processedRequest, restoreVisibleState, serverStep, predictFromBaseline, false);

        /// <summary>Advance the authoritative baseline without losing the live world when its saved
        /// state at this exact tick matches. The new restore point is still needed for later rejection.</summary>
        public void Reconcile(long tick, long processedRequest, Func<TWorld> restoreVisibleState,
            Func<TCommand, long>? serverStep, bool predictFromBaseline, bool matchesAtTick)
        {
            if (tick < _baseline || processedRequest < _processed)
            { return; }
            if (restoreVisibleState == null)
            { throw new ArgumentNullException(nameof(restoreVisibleState)); }
            _baseline = tick;
            _observedTick = tick;
            _processed = processedRequest;
            _lastIssued = Math.Max(_lastIssued, processedRequest);
            _pending.RemoveAll(input => input.Sequence <= processedRequest || input.AppliedAt <= tick);
            foreach (var input in _pending)
            {
                if (serverStep != null)
                {
                    long revised = input.AppliedAt ?? serverStep(input.Command);
                    if (input.Step != revised && Math.Min(input.Step, revised) <= Tick)
                    { matchesAtTick = false; }
                    input.Step = revised;
                }
                if (!_useTargetSteps && input.Step <= tick)
                { input.Step = checked(tick + 1); }
            }
            _restore = restoreVisibleState;
            _predictFromBaseline = predictFromBaseline;
            if (!(matchesAtTick && _useTargetSteps && World != null && tick <= Tick))
            { Rebuild(Tick); }
        }

        public void Predict(long requestSequence, TCommand command) =>
            QueueInput(requestSequence, command, checked(Tick + 1));

        public void Predict(long requestSequence, TCommand command, long requestedStep) =>
            QueueInput(requestSequence, command, _useTargetSteps ? requestedStep :
                Math.Max(checked(_baseline + 1), Math.Min(requestedStep, Horizon)));

        private void QueueInput(long requestSequence, TCommand command, long step)
        {
            if (_restore == null || requestSequence <= _lastIssued)
            { throw new InvalidOperationException("Local inputs require a baseline and an increasing request sequence."); }
            _lastIssued = requestSequence;
            _pending.Add(new Input(requestSequence, command, step));
            if (_useTargetSteps)
            {
                if (step > _baseline && step <= Tick)
                { Rebuild(Tick); }
                return;
            }
            if (step <= Tick)
            { Rebuild(Tick); }
            else
            { AdvanceTo(step); }
        }

        // A partial receipt can advance the clock while its positions still omit another local input.
        // Keep at most one extra window for this overlap, bounding the cost of a rebuild or rejection.
        public bool HoldUnrevisedFrame(long tick)
        {
            long overlapLimit = AddLead(_baseline);
            _observedTick = Math.Max(_observedTick, Math.Min(tick, overlapLimit));
            return tick <= AddLead(overlapLimit);
        }

        private long AddLead(long tick) => tick + Math.Min(long.MaxValue - tick, _maximumLead);
        private long Horizon => AddLead(_observedTick);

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

        /// <summary>Update a local sample before it is sealed for transport. Keep its sequence and application step.</summary>
        public void ReplacePending(long sequence, TCommand command)
        {
            var input = _pending.Find(item => item.Sequence == sequence);
            if (input == null)
            { return; }
            input.Command = command;
            Rebuild(Tick);
        }

        private void Rebuild(long target)
        {
            World?.Dispose();
            World = null;
            Tick = _baseline;
            if (!_useTargetSteps && (HasPending || _predictFromBaseline))
            { AdvanceTo(Math.Max(target, checked(_baseline + 1))); }
        }

        public void AdvanceTo(long tick)
        {
            if (_restore == null || (!HasPending && !_predictFromBaseline))
            { return; }
            long end = Math.Min(tick, Horizon);
            if (Tick >= end)
            { return; }
            if (!Enabled)
            {
                Tick = end;
                return;
            }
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
            _predictFromBaseline = false;
            _baseline = _observedTick = _lastIssued = _processed = 0;
            Rebuild(0);
        }

        public void Dispose() => Reset();
    }
}
