#nullable enable
using System;

namespace AiNative.Unity
{
    /// <summary>一局的固定步时钟。每次由外层渲染帧打开一个批次，提交一步后才扣除时间。</summary>
    internal sealed class FixedStepDriver
    {
        private const int MaxStepsPerFrame = 4;
        private double _pending;
        private int _remaining;
        private bool _inFrame;
        private bool _advancing;

        internal double Interpolation => Math.Min(1, _pending);
        internal bool HasBacklog => _pending >= 1;

        internal void EnsureOutsideFrame()
        {
            if (_inFrame) { throw new InvalidOperationException("Cannot reenter a fixed-step frame."); }
        }

        internal void EnsureBetweenSteps()
        {
            if (_advancing) { throw new InvalidOperationException("Cannot change session during simulation."); }
        }

        internal Frame BeginFrame(double seconds, int frequency, bool paused)
        {
            EnsureOutsideFrame();
            if (!paused && frequency != 0)
            {
                if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
                { throw new ArgumentOutOfRangeException(nameof(seconds)); }
                _pending += seconds * frequency;
                _remaining = MaxStepsPerFrame;
            }
            else { _remaining = 0; }
            _inFrame = true;
            return new Frame(this);
        }

        internal void Reset()
        {
            _pending = 0;
            _remaining = 0;
            // 切局立即取消旧批次的余量，外层回调返回前仍不能重入。
        }

        internal readonly struct Frame : IDisposable
        {
            private readonly FixedStepDriver _clock;
            internal Frame(FixedStepDriver clock) { _clock = clock; }

            internal bool TryBeginStep()
            {
                if (_clock._remaining == 0 || !_clock.HasBacklog) { return false; }
                _clock._advancing = true;
                return true;
            }

            internal void Commit()
            {
                _clock._pending--;
                _clock._remaining--;
                _clock._advancing = false;
            }

            public void Dispose()
            {
                _clock._advancing = false;
                _clock._inFrame = false;
            }
        }
    }
}
