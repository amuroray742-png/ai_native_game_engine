using System;

namespace AiNative.Hosting
{
    /// <summary>估算固定频率服务器上的输入目标步。快照从服务器传来时已经落后，输入送回还要再经过一段单程延迟。随网络延迟缓慢校正输入时钟，物理步长保持固定。</summary>
    public sealed class InputTargetClock
    {
        public const int DefaultSlackSteps = 2;
        private readonly int _rate, _maximumLead, _slackSteps;
        private double _time, _tick, _desired;
        private long _latestSnapshot;
        public bool HasSnapshot { get; private set; }
        public InputTargetClock(int ticksPerSecond, int maximumLead) : this(ticksPerSecond, maximumLead, DefaultSlackSteps) { }

        public InputTargetClock(int ticksPerSecond, int maximumLead, int slackSteps)
        {
            if (ticksPerSecond <= 0 || maximumLead < 1)
            { throw new ArgumentOutOfRangeException(); }
            _rate = ticksPerSecond;
            _maximumLead = maximumLead;
            if (slackSteps < 0)
            { throw new ArgumentOutOfRangeException(nameof(slackSteps)); }
            _slackSteps = slackSteps;
        }

        public void Observe(long serverTick, double now, double roundTripSeconds) =>
            Observe(serverTick, now, roundTripSeconds, false);

        // 受控调速的客户端从基线起步，略微增加固定步的执行频率以逐步获得提前量。
        // 即使 RTT 大幅变化，也不直接跳转步号。
        public void Observe(long serverTick, double now, double roundTripSeconds, bool paced)
        {
            _latestSnapshot = serverTick;
            double target = serverTick + Math.Min(_maximumLead, Math.Max(0, roundTripSeconds) * _rate + _slackSteps);
            if (paced)
            { _tick = HasSnapshot ? Math.Clamp(Project(now), serverTick, serverTick + (double)_maximumLead) : serverTick; }
            else if (!HasSnapshot || Math.Abs(Project(now) - target) >= _maximumLead / 2d)
            { _tick = target; }
            else
            { _tick = Project(now); }
            _desired = target;
            _time = now;
            HasSnapshot = true;
        }

        public long Target(double now)
        {
            if (!HasSnapshot)
            { throw new InvalidOperationException("An authoritative snapshot is required."); }
            return (long)Math.Clamp(Math.Floor(Project(now) + 1e-9), _latestSnapshot + 1d, _latestSnapshot + (double)_maximumLead);
        }

        // 从最近一次观察推算时钟，确保 HUD 查询不会影响下一条命令。
        private double Project(double now)
        {
            double elapsed = Math.Max(0, now - _time) * _rate;
            double correction = Math.Clamp(_desired - _tick, -elapsed * .1, elapsed * .1);
            return _tick + elapsed + correction;
        }

        public void Reset() => HasSnapshot = false;
    }
}
