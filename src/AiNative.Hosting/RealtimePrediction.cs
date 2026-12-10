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
        private readonly Func<long>? _frameNumber;
        private readonly int _maximumStepsPerFrame;
        private long? _budgetFrame;
        private int _stepsRemaining, _frameReplaySteps;
        private long _automaticTarget;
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

        /// <summary>Share a physics-step budget across all advances, inputs and corrections in one
        /// render frame. The host supplies a stable frame number, including during network callbacks.</summary>
        public RealtimePrediction(Action<TWorld, TCommand> apply, Action<TWorld> step, int maximumLead,
            bool useTargetSteps, int maximumStepsPerFrame, Func<long> frameNumber)
            : this(apply, step, maximumLead, useTargetSteps)
        {
            if (maximumStepsPerFrame < 1)
            { throw new ArgumentOutOfRangeException(nameof(maximumStepsPerFrame)); }
            _maximumStepsPerFrame = maximumStepsPerFrame;
            _frameNumber = frameNumber ?? throw new ArgumentNullException(nameof(frameNumber));
        }

        /// <summary>Actual first-time and repeated physics steps in this world generation.
        /// Snapshots and disabled prediction advance the clock without counting as work.</summary>
        public long ForwardSteps { get; private set; }
        public long ReplaySteps { get; private set; }
        public long FurthestSimulatedTick { get; private set; }

        /// <summary>Work performed in the current host render frame, zero in idle frames
        /// or without a configured frame clock. Reading these counts never spends budget.</summary>
        public int FrameForwardSteps => _frameNumber != null && _budgetFrame == _frameNumber()
            ? _maximumStepsPerFrame - _stepsRemaining - _frameReplaySteps : 0;
        public int FrameReplaySteps => _frameNumber != null && _budgetFrame == _frameNumber() ? _frameReplaySteps : 0;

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
            QueueInput(requestSequence, command, checked(Math.Max(Tick, Math.Min(_automaticTarget, Horizon)) + 1));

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
            { AdvanceAutomatically(step); }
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
            { AdvanceAutomatically(Math.Max(target, checked(_baseline + 1))); }
            else
            { _automaticTarget = 0; }
        }

        private void AdvanceAutomatically(long tick)
        {
            if (_frameNumber != null)
            { _automaticTarget = Math.Min(Horizon, Math.Max(_automaticTarget, tick)); }
            AdvanceTo(tick);
        }

        public void AdvanceTo(long tick)
        {
            if (_restore == null || (!HasPending && !_predictFromBaseline))
            { return; }
            long end = Math.Min(Math.Max(tick, _automaticTarget), Horizon);
            if (Tick >= end)
            { return; }
            if (!Enabled)
            {
                Tick = end;
                if (Tick >= _automaticTarget)
                { _automaticTarget = 0; }
                return;
            }
            if (_frameNumber != null)
            {
                long frame = _frameNumber();
                if (_budgetFrame != frame)
                {
                    _budgetFrame = frame;
                    _stepsRemaining = _maximumStepsPerFrame;
                    _frameReplaySteps = 0;
                }
                end = Tick + Math.Min(end - Tick, _stepsRemaining);
                if (Tick >= end)
                { return; }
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
                if (_frameNumber != null)
                { _stepsRemaining--; }
                if (next <= FurthestSimulatedTick)
                {
                    ReplaySteps++;
                    if (_frameNumber != null)
                    { _frameReplaySteps++; }
                }
                else
                { ForwardSteps++; FurthestSimulatedTick = next; }
            }
            if (Tick >= _automaticTarget)
            { _automaticTarget = 0; }
        }

        public void Reset()
        {
            _pending.Clear();
            _restore = null;
            _predictFromBaseline = false;
            _baseline = _observedTick = _lastIssued = _processed = 0;
            _automaticTarget = ForwardSteps = ReplaySteps = FurthestSimulatedTick = 0;
            // A room change can occur within the same render. Keep the already spent frame budget.
            Rebuild(0);
        }

        public void Dispose() => Reset();
    }
}
