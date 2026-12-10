using System;

namespace AiNative.Hosting
{
    /// <summary>Estimate the target tick on a fixed-rate server. A snapshot starts one return trip behind the
    /// input's arrival there. Slew the input timeline as network delay changes, without changing the physics step.</summary>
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

        // A paced client starts at the baseline and earns its lead by running fixed ticks
        // slightly more often. Even a large change in RTT must not jump the playhead.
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

        // Project from the last observation so reading the HUD cannot affect a future command.
        private double Project(double now)
        {
            double elapsed = Math.Max(0, now - _time) * _rate;
            double correction = Math.Clamp(_desired - _tick, -elapsed * .1, elapsed * .1);
            return _tick + elapsed + correction;
        }

        public void Reset() => HasSnapshot = false;
    }
}
