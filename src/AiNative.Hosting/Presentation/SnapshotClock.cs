using System;

namespace AiNative.Hosting
{
    /// <summary>从最近一次权威快照估算显示用的固定步。调用方提供同一单调时钟的秒数。</summary>
    public readonly struct SnapshotClock
    {
        public SnapshotClock(long tick, double receivedAt, int ticksPerSecond)
        {
            if (tick < 0)
            { throw new ArgumentOutOfRangeException(nameof(tick)); }
            if (!double.IsFinite(receivedAt))
            { throw new ArgumentOutOfRangeException(nameof(receivedAt)); }
            if (ticksPerSecond <= 0)
            { throw new ArgumentOutOfRangeException(nameof(ticksPerSecond)); }
            Tick = tick;
            ReceivedAt = receivedAt;
            TicksPerSecond = ticksPerSecond;
        }

        public long Tick { get; }
        public double ReceivedAt { get; }
        public int TicksPerSecond { get; }

        public double ElapsedSteps(double now)
        {
            if (!double.IsFinite(now))
            { throw new ArgumentOutOfRangeException(nameof(now)); }
            return Math.Max(0, now - ReceivedAt) * TicksPerSecond;
        }

        /// <summary>向下取整，且最多外推 maximumLead 步。每次收到新快照后重新定基。</summary>
        public long EstimateTick(double now, int maximumLead)
        {
            if (maximumLead < 0)
            { throw new ArgumentOutOfRangeException(nameof(maximumLead)); }
            long steps = (long)Math.Min(ElapsedSteps(now), maximumLead);
            return Tick + Math.Min(steps, long.MaxValue - Tick);
        }
    }
}
