// Colours and value->colour scales for the desktop app.
//
// Deliberately the same palette and the same thresholds as the terminal UI
// (tui/src/theme.rs), so a reading that looks alarming in one looks alarming in
// the other. The scales exist per-quantity rather than as one shared helper: an
// earlier version of the terminal UI ran every bar through a temperature scale,
// which painted RAM at 69% bright red and made the dashboard lie about whether
// anything was wrong.
using System.Drawing;

namespace LegionApp
{
    internal static class Palette
    {
        public static readonly Color Bg = Rgb(0x0E, 0x11, 0x19);
        public static readonly Color Panel = Rgb(0x16, 0x1A, 0x26);
        public static readonly Color PanelHi = Rgb(0x1C, 0x21, 0x30);
        public static readonly Color Banner = Rgb(0x18, 0x1C, 0x2A);
        public static readonly Color Fg = Rgb(0xE6, 0xE8, 0xF0);
        public static readonly Color Dim = Rgb(0x9A, 0xA3, 0xB8);
        // Was 0x4A5166, which failed to read against the panel fill -- captions like
        // the temperature-source label were effectively invisible. Secondary text
        // still needs to recede, but it has to be legible first.
        public static readonly Color Faint = Rgb(0x7B, 0x86, 0xA0);
        // Genuinely inert chrome (empty gauge cells) keeps the old darker value;
        // it is a surface, not text.
        public static readonly Color Track = Rgb(0x2A, 0x30, 0x42);
        public static readonly Color Ink = Rgb(0x0B, 0x0D, 0x14);

        public static readonly Color Cyan = Rgb(0x22, 0xD3, 0xEE);
        public static readonly Color Magenta = Rgb(0xE8, 0x79, 0xF9);
        public static readonly Color Violet = Rgb(0xA7, 0x8B, 0xFA);
        public static readonly Color Amber = Rgb(0xFB, 0xBF, 0x24);
        public static readonly Color Green = Rgb(0x34, 0xD3, 0x99);
        public static readonly Color Blue = Rgb(0x60, 0xA5, 0xFA);
        public static readonly Color Orange = Rgb(0xFB, 0x92, 0x3C);
        public static readonly Color Red = Rgb(0xF8, 0x71, 0x71);
        public static readonly Color Teal = Rgb(0x2D, 0xD4, 0xBF);

        // Shared severity ladder, so "amber" means the same urgency everywhere.
        public static readonly Color Ok = Green;
        public static readonly Color Warn = Amber;
        public static readonly Color High = Orange;
        public static readonly Color Crit = Red;

        private static Color Rgb(int r, int g, int b) { return Color.FromArgb(255, r, g, b); }

        /// <summary>Silicon temperature. Mobile Ryzen sustains the high 80s by
        /// design, so the alarm point sits near the ~95 C throttle rather than at a
        /// desktop-like 75.</summary>
        public static Color Temp(double? v)
        {
            if (!v.HasValue) return Faint;
            double t = v.Value;
            if (t < 60) return Ok;
            if (t < 78) return Warn;
            if (t < 90) return High;
            return Crit;
        }

        /// <summary>Utilisation of anything that saturates at 100%.</summary>
        public static Color Load(double? v)
        {
            if (!v.HasValue) return Faint;
            double p = v.Value;
            if (p < 50) return Ok;
            if (p < 80) return Warn;
            if (p < 95) return High;
            return Crit;
        }

        /// <summary>Memory pressure — tighter than generic load, because an OS at
        /// 90% RAM is already paging whereas a CPU at 90% is merely busy.</summary>
        public static Color Memory(double? v)
        {
            if (!v.HasValue) return Faint;
            double p = v.Value;
            if (p < 65) return Ok;
            if (p < 85) return Warn;
            if (p < 93) return High;
            return Crit;
        }

        /// <summary>Charge level, inverted: low is the bad end.</summary>
        public static Color Battery(double? v)
        {
            if (!v.HasValue) return Faint;
            double p = v.Value;
            if (p > 50) return Ok;
            if (p > 25) return Warn;
            if (p > 12) return High;
            return Crit;
        }

        public static Color Disk(double? v)
        {
            if (!v.HasValue) return Faint;
            double p = v.Value;
            if (p < 80) return Ok;
            if (p < 90) return Warn;
            if (p < 96) return High;
            return Crit;
        }

        public static Color Health(double? v)
        {
            if (!v.HasValue) return Faint;
            double p = v.Value;
            if (p >= 90) return Ok;
            if (p >= 80) return Warn;
            if (p >= 65) return High;
            return Crit;
        }

        /// <summary>Fan speed relative to the firmware's own ceiling. A spinning
        /// fan is never a fault, so this tops out at "working hard" rather than
        /// red — the temperature scales are what signal real trouble.</summary>
        public static Color Fan(double? rpm, double max)
        {
            if (!rpm.HasValue) return Faint;
            if (max <= 0) return Teal;
            double frac = rpm.Value / max;
            if (frac < 0.01) return Faint;
            if (frac < 0.5) return Teal;
            if (frac < 0.75) return Amber;
            return Orange;
        }
    }
}
