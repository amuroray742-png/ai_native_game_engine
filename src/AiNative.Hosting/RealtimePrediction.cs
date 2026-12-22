using System;
using System.Collections.Generic;

namespace AiNative.Hosting
{
    /// <summary>客户端拥有并释放该玩家可见状态的预测世界。权威帧可以替换整个预测世界，包括可能参与碰撞的周边物体。</summary>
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

        /// <summary>目标步模式下，输入排队后目标步固定。只有 AdvanceTo 执行物理，以便宿主先采样并按渲染帧分配推进预算。</summary>
        public RealtimePrediction(Action<TWorld, TCommand> apply, Action<TWorld> step, int maximumLead, bool useTargetSteps)
        {
            _apply = apply ?? throw new ArgumentNullException(nameof(apply));
            _step = step ?? throw new ArgumentNullException(nameof(step));
            if (maximumLead < 1)
            { throw new ArgumentOutOfRangeException(nameof(maximumLead)); }
            _maximumLead = maximumLead;
            _useTargetSteps = useTargetSteps;
        }

        /// <summary>同一渲染帧的推进、输入和校正共用物理步预算。包括网络回调在内，宿主在该帧内应提供同一帧编号。</summary>
        public RealtimePrediction(Action<TWorld, TCommand> apply, Action<TWorld> step, int maximumLead,
            bool useTargetSteps, int maximumStepsPerFrame, Func<long> frameNumber)
            : this(apply, step, maximumLead, useTargetSteps)
        {
            if (maximumStepsPerFrame < 1)
            { throw new ArgumentOutOfRangeException(nameof(maximumStepsPerFrame)); }
            _maximumStepsPerFrame = maximumStepsPerFrame;
            _frameNumber = frameNumber ?? throw new ArgumentNullException(nameof(frameNumber));
        }

        /// <summary>本代世界实际首次或重复执行的物理步数。应用快照或在关闭预测时推进时钟不计入此开销。</summary>
        public long ForwardSteps { get; private set; }
        public long ReplaySteps { get; private set; }
        public long FurthestSimulatedTick { get; private set; }

        /// <summary>当前渲染帧实际执行的物理步数。空闲帧或未配置帧时钟时为零，查询不会消耗预算。</summary>
        public int FrameForwardSteps => _frameNumber != null && _budgetFrame == _frameNumber()
            ? _maximumStepsPerFrame - _stepsRemaining - _frameReplaySteps : 0;
        public int FrameReplaySteps => _frameNumber != null && _budgetFrame == _frameNumber() ? _frameReplaySteps : 0;

        public TWorld? World { get; private set; }
        public long Tick { get; private set; }
        public bool HasPending => _pending.Count > 0;
        public bool Enabled { get; private set; } = true;

        /// <summary>切换本机模拟。保留最新的权威基线和待确认输入，重启预测时可直接恢复，无需重新提交输入。</summary>
        public void SetEnabled(bool enabled)
        {
            if (Enabled == enabled)
            { return; }
            Enabled = enabled;
            Rebuild(Tick);
        }

        /// <summary>回执进度必须与该物理步准确对应。恢复函数必须持有接收者可见的不可变帧。</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState) =>
            Correct(tick, processedRequest, restoreVisibleState, null);

        /// <summary>本地输入可能始于延迟画面。根据权威基线重演时，采用记录的服务端目标步。</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState, Func<TCommand, long>? serverStep) =>
            Correct(tick, processedRequest, restoreVisibleState, serverStep, false);

        /// <summary>已确认的持续输入仍有效时，即使最后一个待确认请求已结算，
        /// 快照到下一次输入变化之间仍继续预测。</summary>
        public void Correct(long tick, long processedRequest, Func<TWorld> restoreVisibleState, Func<TCommand, long>? serverStep,
            bool predictFromBaseline)
            => Reconcile(tick, processedRequest, restoreVisibleState, serverStep, predictFromBaseline, false);

        /// <summary>若该步保存的预测状态与权威基线吻合，更新基线时可保留当前世界。仍需保存新恢复点以处理后续拒绝。</summary>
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

        /// <summary>目标步模式下，权威帧可能在补算迟到输入之前发出。request 是该帧尚未处理的一笔输入，
        /// 若其目标步已被该帧越过，保留更早的基线和这笔输入并返回 true，调用方应跳过这次校正。
        /// 基线停留不超过一个前瞻窗口，限制等待时间和被拒绝后的重演成本。</summary>
        public bool HoldUnrevisedFrame(long tick, long request)
        {
            if (!_useTargetSteps || !Enabled || tick > AddLead(_baseline) ||
                !_pending.Exists(input => input.Sequence == request && input.Step > _baseline && input.Step <= tick))
            { return false; }
            _observedTick = Math.Max(_observedTick, tick);
            return true;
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
                // 回执可能先于对应快照到达。暂按服务端结算步保留此输入。
                input.AppliedAt = appliedTick;
                input.Step = appliedTick.Value;
            }
            Rebuild(Tick);
        }

        /// <summary>在采样封存并交由传输前更新其内容，保留原序号与生效步。</summary>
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

        /// <summary>在权威观察允许的前瞻范围内推进预测。配置帧预算后，新增步和重演步共用该预算。</summary>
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
            // 切换房间可能发生在同一个渲染帧内，已用的本帧预算仍需计入。
            Rebuild(0);
        }

        public void Dispose() => Reset();
    }
}
