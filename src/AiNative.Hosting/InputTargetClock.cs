using System;

namespace AiNative.Hosting
{
    /// <summary>Estimate the target tick on a fixed-rate server. A snapshot starts one return trip behind the
    /// input's arrival there. Slew the input timeline as network delay changes, without changing the physics step.</summary>
    public sealed class InputTargetClock
    {
        private readonly int _rate, _maximumLead;
        private double _time, _tick, _desired;
        private long _latestSnapshot;
        private bool _started;
        public InputTargetClock(int ticksPerSecond, int maximumLead)
        {
            if (ticksPerSecond <= 0 || maximumLead < 1)
            { throw new ArgumentOutOfRangeException(); }
            _rate = ticksPerSecond;
            _maximumLead = maximumLead;
        }

        public void Observe(long serverTick, double now, double roundTripSeconds)
        {
            _latestSnapshot = serverTick;
            double target = serverTick + Math.Min(_maximumLead, Math.Max(0, roundTripSeconds) * _rate + 2);
            if (!_started)
            {
                _started = true;
                _tick = _desired = target;
                _time = now;
                return;
            }
            Advance(now);
            if (Math.Abs(_tick - target) >= _maximumLead / 2d)
            { _tick = target; }
            _desired = target;
        }

        public long Target(double now)
        {
            if (!_started)
            { throw new InvalidOperationException("An authoritative snapshot is required."); }
            Advance(now);
            return (long)Math.Clamp(Math.Floor(_tick + 1e-9), _latestSnapshot + 1d, _latestSnapshot + (double)_maximumLead);
        }

        private void Advance(double now)
        {
            double elapsed = Math.Max(0, now - _time) * _rate;
            double correction = Math.Clamp(_desired - _tick, -elapsed * .1, elapsed * .1);
            _tick += elapsed + correction;
            _desired += elapsed;
            _time = now;
        }

        public void Reset() => _started = false;
    }
}
