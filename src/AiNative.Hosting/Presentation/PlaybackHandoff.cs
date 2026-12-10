using System;

namespace AiNative.Hosting
{
    /// <summary>从分离时已显示的预测步平滑并入网络播放步。只选时间，不持有物体或改动物理。</summary>
    public readonly struct PlaybackHandoff
    {
        private readonly double _start, _gap, _duration;

        /// <summary>冻结分离时的帧差和最低速度比例 (0, 1)。下一次分离重新创建。</summary>
        public PlaybackHandoff(double networkTick, double presentedTick, double minimumSpeed)
        {
            if (!double.IsFinite(networkTick) || networkTick < 0)
            { throw new ArgumentOutOfRangeException(nameof(networkTick)); }
            if (!double.IsFinite(presentedTick) || presentedTick < 0)
            { throw new ArgumentOutOfRangeException(nameof(presentedTick)); }
            if (!(minimumSpeed > 0 && minimumSpeed < 1))
            { throw new ArgumentOutOfRangeException(nameof(minimumSpeed)); }
            _start = networkTick;
            _gap = Math.Max(0, presentedTick - networkTick);
            // SmoothStep has maximum slope 1.5. This duration bounds the slowest playback speed.
            _duration = 1.5 * _gap / (1 - minimumSpeed);
        }

        /// <summary>传入同一代不倒退的网络播放步。网络暂停时结果不变，追上后返回网络步本身。</summary>
        public double Sample(double networkTick)
        {
            if (!double.IsFinite(networkTick) || networkTick < _start)
            { throw new ArgumentOutOfRangeException(nameof(networkTick)); }
            double elapsed = networkTick - _start;
            if (elapsed >= _duration)
            { return networkTick; }
            double t = elapsed / _duration;
            return networkTick + _gap * (1 - t * t * (3 - 2 * t));
        }
    }
}
