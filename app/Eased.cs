// Value smoothing for the gauges and headline numbers.
//
// Animation and low idle cost pull in opposite directions, so this resolves them
// by making motion *transient*: values ease toward their target over a few frames
// after a change, then the animation timer stops itself. An idle machine therefore
// settles to zero repaints rather than running a 60 Hz loop forever.
//
// Backed by fixed arrays indexed by the constants below rather than a dictionary,
// because a dictionary keyed by string would allocate on every step (and iterating
// its keys to advance them allocates an enumerator too). This way the whole
// animation system allocates nothing after construction.
using System;

namespace LegionApp
{
    /// <summary>Slot indices for every animated value.</summary>
    internal static class V
    {
        public const int CpuLoad = 0;
        public const int CpuTemp = 1;
        public const int Ram = 2;
        public const int Commit = 3;
        public const int IgpuLoad = 4;
        public const int IgpuVram = 5;
        public const int DgpuLoad = 6;
        public const int DgpuVram = 7;
        public const int Batt = 8;
        public const int Fan1 = 9;
        public const int Fan2 = 10;
        public const int CpuTempBar = 11;
        public const int SsdTemp = 12;
        public const int RamTemp = 13;
        public const int Count = 14;
    }

    internal sealed class Eased
    {
        private readonly double[] _cur = new double[V.Count];
        private readonly double[] _tgt = new double[V.Count];
        private readonly bool[] _seen = new bool[V.Count];

        /// <summary>Point a slot at a new target. The first value for a slot snaps
        /// rather than easing, so opening the window shows real readings instead of
        /// everything sweeping up from zero.</summary>
        public void Set(int slot, double? v)
        {
            double target = v.HasValue ? v.Value : 0.0;
            _tgt[slot] = target;
            if (!_seen[slot])
            {
                _seen[slot] = true;
                _cur[slot] = target;
            }
        }

        public double Get(int slot) { return _cur[slot]; }

        /// <summary>Advance every slot toward its target. `factor` is the fraction
        /// of the remaining distance to cover this frame, which gives exponential
        /// ease-out — fast at first, gentle as it lands.
        ///
        /// Returns true while anything is still moving, which is the signal the
        /// caller uses to decide whether to keep the timer running.</summary>
        public bool Step(double factor)
        {
            bool moving = false;
            for (int i = 0; i < V.Count; i++)
            {
                double c = _cur[i], t = _tgt[i];
                double d = t - c;
                // Snap once the remainder is below display resolution, otherwise the
                // asymptote keeps the timer alive forever for no visible benefit.
                if (Math.Abs(d) < 0.05)
                {
                    _cur[i] = t;
                    continue;
                }
                _cur[i] = c + d * factor;
                moving = true;
            }
            return moving;
        }

        /// <summary>Jump everything to its target, for when the window is being
        /// shown and animating in from stale values would look like a glitch.</summary>
        public void SnapAll()
        {
            for (int i = 0; i < V.Count; i++) _cur[i] = _tgt[i];
        }
    }
}
