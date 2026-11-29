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

                // Snap threshold is RELATIVE to the value, not a flat 0.05.
                //
                // A flat threshold is wrong because these slots differ by three
                // orders of magnitude. Converging a temperature of 54 to within
                // 0.05 takes about ten frames; a fan at 2100 rpm takes thirteen --
                // and every one of those frames is a full-window repaint costing
                // ~8 ms, for motion that stopped being visible after the third.
                // Measured: this was holding the paint rate at 6-7/s when the data
                // itself only changes once a second.
                //
                // Nothing here is displayed finer than whole units, so a remainder
                // of 0.4% of the value cannot change a single rendered pixel.
                // 0.8% of the value, floor 0.5. Nothing is rendered finer than
                // whole units, so a remainder this small cannot move a pixel --
                // and each frame saved is a full-window repaint not taken.
                double eps = Math.Abs(t) * 0.008;
                if (eps < 0.5) eps = 0.5;

                if (Math.Abs(d) < eps)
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
        /// <summary>Drop every slot to zero so the next Steps sweep up to the real
        /// readings -- the count-up in the window's opening animation.</summary>
        public void ZeroAll()
        {
            for (int i = 0; i < V.Count; i++) _cur[i] = 0;
        }

        public void SnapAll()
        {
            for (int i = 0; i < V.Count; i++) _cur[i] = _tgt[i];
        }
    }
}
