using System;
using System.Collections.Generic;

namespace AiNative.Hosting
{
    /// <summary>插值两端的权威快照及比例。恰好命中某一步时，两端均为该步的快照。</summary>
    public readonly struct SnapshotInterpolation<T>
    {
        internal SnapshotInterpolation(T from, T to, double fraction)
        {
            From = from;
            To = to;
            Fraction = fraction;
        }

        public T From { get; }
        public T To { get; }
        public double Fraction { get; }
    }

    /// <summary>播放同一代世界的固定步权威快照。快照可跳步，时间参数均来自调用方的同一单调时钟（秒）。</summary>
    public sealed class SnapshotPlayback<T>
    {
        private readonly int _rate, _historySteps;
        private readonly List<(long Tick, T Snapshot)> _frames = new();
        private double _receivedAt, _advancedAt;
        private bool _started;

        /// <summary>historySteps 应覆盖预期的播放延迟。窗口外额外保留一份用于插值的快照。</summary>
        public SnapshotPlayback(int ticksPerSecond, int historySteps)
        {
            if (ticksPerSecond <= 0)
            { throw new ArgumentOutOfRangeException(nameof(ticksPerSecond)); }
            if (historySteps < 1)
            { throw new ArgumentOutOfRangeException(nameof(historySteps)); }
            _rate = ticksPerSecond;
            _historySteps = historySteps;
        }

        public double Tick { get; private set; }

        /// <summary>保留快照引用，调用方需保持其内容不变。同一步替换最新快照，更老的包忽略。</summary>
        public void Observe(long tick, T snapshot, double receivedAt)
        {
            if (tick < 0)
            { throw new ArgumentOutOfRangeException(nameof(tick)); }
            if (!double.IsFinite(receivedAt))
            { throw new ArgumentOutOfRangeException(nameof(receivedAt)); }
            if (_frames.Count == 0)
            {
                Tick = tick;
                _advancedAt = receivedAt;
            }
            else
            {
                long latest = _frames[^1].Tick;
                if (tick < latest)
                { return; }
                if (tick == latest)
                {
                    _frames[^1] = (tick, snapshot);
                    return;
                }
            }
            _frames.Add((tick, snapshot));
            _receivedAt = receivedAt;
            int remove = 0;
            while (remove + 2 < _frames.Count && _frames[remove + 1].Tick < tick - _historySteps)
            { remove++; }
            if (remove > 0)
            { _frames.RemoveRange(0, remove); }
        }

        /// <summary>按配置的延迟推进播放步，播放速度最多上下调整 10%。到达最新快照后等待，调整延迟不会倒播。</summary>
        public void Advance(double now, double delaySeconds)
        {
            if (!double.IsFinite(now))
            { throw new ArgumentOutOfRangeException(nameof(now)); }
            if (!double.IsFinite(delaySeconds) || delaySeconds < 0)
            { throw new ArgumentOutOfRangeException(nameof(delaySeconds)); }
            if (_frames.Count == 0)
            { return; }
            double steps = Math.Max(0, now - _advancedAt) * _rate;
            _advancedAt = Math.Max(now, _advancedAt);
            long head = _frames[^1].Tick;
            double desired = head + (now - _receivedAt - delaySeconds) * _rate;
            if (!_started && desired > Tick)
            {
                Tick = Math.Min(head, desired);
                _started = true;
            }
            else if (_started)
            {
                double correction = Math.Clamp(desired - Tick - steps, -steps * .1, steps * .1);
                Tick = Math.Min(head, Tick + steps + correction);
            }
            Tick = Math.Max(_frames[0].Tick, Tick);
        }

        /// <summary>查找指定播放步的两端，不移动播放时钟。未收到快照或超出保留区间时返回 false。</summary>
        public bool TrySample(double tick, out SnapshotInterpolation<T> sample)
        {
            sample = default;
            if (!double.IsFinite(tick) || _frames.Count == 0 || tick < _frames[0].Tick || tick > _frames[^1].Tick)
            { return false; }
            int low = 0, high = _frames.Count - 1;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (_frames[middle].Tick < tick)
                { low = middle + 1; }
                else
                { high = middle; }
            }
            var upper = _frames[low];
            if (tick == upper.Tick)
            {
                sample = new SnapshotInterpolation<T>(upper.Snapshot, upper.Snapshot, 0);
                return true;
            }
            var lower = _frames[low - 1];
            sample = new SnapshotInterpolation<T>(lower.Snapshot, upper.Snapshot, (tick - lower.Tick) / (upper.Tick - lower.Tick));
            return true;
        }

        /// <summary>开始新一代世界，丢弃所有快照并清除时钟。</summary>
        public void Reset()
        {
            _frames.Clear();
            Tick = 0;
            _started = false;
        }
    }
}
