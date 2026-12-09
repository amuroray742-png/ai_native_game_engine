using System.Collections.Generic;

namespace AiNative.Hosting
{
    /// <summary>One player's immutable input samples. Bits in holdMask repeat through missing ticks.
    /// Other bits are released. The last sample also supplies game-specific data for held buttons.</summary>
    public sealed class ButtonInputHistory<T> where T : class
    {
        private readonly ulong _holdMask;
        private readonly SortedList<long, (ulong Buttons, T Sample)> _samples = new SortedList<long, (ulong, T)>();
        public ButtonInputHistory(ulong holdMask) { _holdMask = holdMask; }

        public ulong At(long tick, out T? sample)
        {
            int lo = 0, hi = _samples.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (_samples.Keys[mid] <= tick)
                { lo = mid + 1; }
                else
                { hi = mid; }
            }
            sample = lo == 0 ? null : _samples.Values[lo - 1].Sample;
            if (lo == 0)
            { return 0; }
            var previous = _samples.Values[lo - 1];
            return _samples.Keys[lo - 1] == tick ? previous.Buttons : previous.Buttons & _holdMask;
        }

        public void Record(long tick, ulong buttons, T sample) => _samples[tick] = (buttons, sample);

        public void PruneBefore(long tick)
        {
            while (_samples.Count > 1 && _samples.Keys[1] <= tick)
            { _samples.RemoveAt(0); }
        }

        public void Clear() => _samples.Clear();
    }
}
