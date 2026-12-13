using System;

namespace AiNative.Server.Rooms;

/// <summary>房间线程每次处理消息最多补四步。保留超额积压和不足一步的余量，冻结后重新计时。</summary>
internal sealed class RoomStepClock(TimeProvider clock)
{
    private long _previous;
    private Int128 _progress;

    public void Reset()
    {
        _previous = clock.GetTimestamp();
        _progress = 0;
    }

    public int TakeDueSteps(int ticksPerSecond)
    {
        long now = clock.GetTimestamp();
        _progress += (Int128)(now - _previous) * ticksPerSecond;
        _previous = now;
        int count = (int)Int128.Min(4, _progress / clock.TimestampFrequency);
        _progress -= (Int128)count * clock.TimestampFrequency;
        return count;
    }

    public TimeSpan NextWake(int ticksPerSecond, TimeSpan deadline)
    {
        // 处理消息和物理步本身也占用时间，定时器只负责唤醒。
        Int128 elapsed = (Int128)(clock.GetTimestamp() - _previous) * ticksPerSecond;
        double seconds = (double)(clock.TimestampFrequency - _progress - elapsed) / clock.TimestampFrequency / ticksPerSecond;
        return TimeSpan.FromSeconds(Math.Min(deadline.TotalSeconds, Math.Max(0.001, seconds)));
    }
}
