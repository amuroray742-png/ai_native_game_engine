#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.Hosting;

namespace AiNative.Unity
{
    /// <summary>场景独占的推进器。场景在 OnEnable 装配、Update 调用 Pump、OnDisable 释放。</summary>
    public sealed class PlayHost<TCommand, TObservation> : IDisposable
    {
        private IPlaySession<TCommand, TObservation>? _session;
        private readonly FixedStepDriver _clock = new FixedStepDriver();
        private bool _disposed;
        private bool _faulted;
        public SequentialPresentationQueue<TObservation>? Sequential { get; private set; }
        public RealtimePresentationBuffer<TObservation>? Realtime { get; private set; }
        public double Interpolation => _clock.Interpolation;
        public bool IsFaulted => _faulted;

        /// <summary>工厂交付新会话的所有权。初始观察或队列创建失败时保留旧对局。</summary>
        public void Replace(Func<IPlaySession<TCommand, TObservation>> create)
        {
            _clock.EnsureBetweenSteps();
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(PlayHost<TCommand, TObservation>));
            }
            var next = create() ?? throw new InvalidOperationException("Missing candidate session.");
            if (ReferenceEquals(next, _session))
            {
                throw new InvalidOperationException("Replacement requires a new session.");
            }
            SequentialPresentationQueue<TObservation>? sequential = null;
            RealtimePresentationBuffer<TObservation>? realtime = null;
            try
            {
                var initial = next.CaptureObservation();
                if (next.Timing.TicksPerSecond == 0)
                {
                    sequential = new SequentialPresentationQueue<TObservation>(initial);
                }
                else
                {
                    realtime = new RealtimePresentationBuffer<TObservation>(initial);
                }
            }
            catch (Exception preparation)
            {
                try { next.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(preparation, cleanup); }
                throw;
            }
            var previous = _session;
            // 先使旧帧及回调失效，再释放原对局并发布候选。
            _clock.Reset();
            InvalidateFrames();
            try
            {
                previous?.Dispose();
            }
            catch (Exception cleanup)
            {
                // 旧对局可能只释放了一部分，发布任何一个会话都不再安全。
                _session = null;
                Sequential = null;
                Realtime = null;
                _faulted = true;
                try
                {
                    next.Dispose();
                }
                catch (Exception candidateCleanup)
                {
                    throw new AggregateException("Failed to release both sessions.", cleanup, candidateCleanup);
                }
                throw new InvalidOperationException("Previous session cleanup failed; create a new match.", cleanup);
            }
            _session = next;
            Sequential = sequential;
            Realtime = realtime;
            _faulted = false;
        }

        public long Submit(TCommand command)
        {
            _clock.EnsureOutsideFrame();
            return SubmitInput(command);
        }

#if UNITY_EDITOR
        public Action<TCommand>? InputRecorded { get; set; }
#endif
        private long SubmitInput(TCommand command)
        {
            long sequence = Current.Submit(command);
#if UNITY_EDITOR
            InputRecorded?.Invoke(command);
#endif
            return sequence;
        }

        public TickResult<TObservation> AdvanceManual()
        {
            _clock.EnsureOutsideFrame();
            if (Current.Timing.TicksPerSecond != 0)
            {
                throw new InvalidOperationException("Fixed sessions advance in Pump.");
            }
            return Step();
        }

        public void Pump(double deltaSeconds, bool paused) => Pump(deltaSeconds, paused, null);

        /// <summary>固定步模式每帧最多补四步。暂停保留待处理命令及已有积压。观察器在每步完成后同步调用。</summary>
        public void Pump(double deltaSeconds, bool paused, Action<TickResult<TObservation>>? stepCompleted) =>
            Pump(deltaSeconds, paused, stepCompleted, null);

        /// <summary>每个实际固定步前从上一步观察生成附加输入，排在已提交输入之后。
        /// 每步前先判断是否停止，停止时保留积压。提交后回调可切局或关闭，不能递归推进。
        /// 回调异常中止本批并向调用方传播，已经提交的 Tick 仍有效。</summary>
        public void Pump(double deltaSeconds, bool paused, Action<TickResult<TObservation>>? stepCompleted,
            Func<TObservation, IReadOnlyList<TCommand>>? collectStepInputs, Predicate<TObservation>? shouldStop = null)
        {
            using var batch = _clock.BeginFrame(deltaSeconds, Current.Timing.TicksPerSecond, paused);
            while (batch.TryBeginStep())
            {
                if (shouldStop != null && shouldStop(Realtime!.Current.State)) { break; }
                if (collectStepInputs != null)
                {
                    var inputs = collectStepInputs(Realtime!.Current.State);
                    try
                    {
                        for (int index = 0; index < inputs.Count; index++)
                        {
                            SubmitInput(inputs[index]);
                        }
                    }
                    catch
                    {
                        // 部分输入可能已经入队，不能重试这批采样。
                        _faulted = true;
                        throw;
                    }
                }
                var frame = Step();
                batch.Commit();
                stepCompleted?.Invoke(frame);
            }
        }

        private IPlaySession<TCommand, TObservation> Current
        {
            get
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(PlayHost<TCommand, TObservation>));
                }
                if (_faulted)
                {
                    throw new InvalidOperationException("Faulted session must be replaced.");
                }
                return _session ?? throw new InvalidOperationException("No active session.");
            }
        }

        private TickResult<TObservation> Step()
        {
            try
            {
                var frame = Current.AdvanceTick();
                Sequential?.Enqueue(frame);
                Realtime?.Push(frame);
                return frame;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        private void InvalidateFrames()
        {
            Sequential?.Reset(Sequential.Presented);
            Realtime?.Reset(Realtime.Current);
        }

        public void Dispose()
        {
            _clock.EnsureBetweenSteps();
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _clock.Reset();
            InvalidateFrames();
            Sequential = null;
            Realtime = null;
            var session = _session;
            _session = null;
            session?.Dispose();
        }
    }
}
