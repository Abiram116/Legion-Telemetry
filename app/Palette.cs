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
        // True black, not the near-black 0x0E1119 this used to be.
        //
        // On an OLED panel a black pixel is an emitter switched off, drawing no
        // power at all; 0x0E1119 is dim but still lit, and the window background
        // is by far the largest area on screen. The difference is real on a
        // laptop running on battery, and costs nothing on an LCD, where the
        // backlight is on regardless and this simply reads as a deeper black.
        //
        // Only the page behind everything goes fully black. The panels stay a
        // shade above it (below), because their edges are what separate one box
        // from the next -- flattening those to black too would lose the layout.
        public static readonly Color Bg = Rgb(0x00, 0x00, 0x00);

        // ---- Night-city neon, softened.
        //
        // The first pass used fully saturated neons (#00F0FF, #FCEE0A) on pure
        // black, which read as glare. These keep the hues but pull saturation and
        // brightness back about 10-15%, so the look survives without the sting.
        //
        // A cyberpunk palette on an OLED is a happy coincidence: the look is
        // "near-black surfaces lit by a few saturated emitters", and on this
        // panel near-black really is unlit. Panels sit a breath above black so
        // their neon edges have something to separate.
        public static readonly Color Panel = Rgb(0x0A, 0x0C, 0x15);
        public static readonly Color PanelTop = Rgb(0x10, 0x13, 0x1F);   // gradient start
        public static readonly Color PanelHi = Rgb(0x0B, 0x0D, 0x18);
        public static readonly Color Banner = Rgb(0x12, 0x14, 0x22);
        public static readonly Color Grid = Rgb(0x0B, 0x0E, 0x19);       // backdrop grid
        public static readonly Color Edge = Rgb(0x1C, 0x20, 0x33);       // resting panel border
        public static readonly Color Fg = Rgb(0xD3, 0xDB, 0xEA);
        public static readonly Color Dim = Rgb(0x88, 0x90, 0xB0);
        // Secondary text still has to be legible first (an earlier, darker value
        // made captions effectively invisible against the panel fill).
        public static readonly Color Faint = Rgb(0x68, 0x70, 0x96);
        // Unlit gauge cells: a surface, not text.
        public static readonly Color Track = Rgb(0x16, 0x19, 0x2A);
        public static readonly Color Ink = Rgb(0x04, 0x05, 0x0A);

        public static readonly Color Yellow = Rgb(0xEE, 0xDD, 0x4C);    // the signature
        public static readonly Color Cyan = Rgb(0x34, 0xD3, 0xE3);
        public static readonly Color Magenta = Rgb(0xEC, 0x4E, 0x84);
        public static readonly Color Violet = Rgb(0xA7, 0x80, 0xEC);
        public static readonly Color Amber = Rgb(0xEE, 0xDD, 0x4C);
        public static readonly Color Green = Rgb(0x45, 0xD9, 0xA0);
        public static readonly Color Blue = Rgb(0x5C, 0xA0, 0xEC);
        public static readonly Color Orange = Rgb(0xF0, 0x95, 0x45);
        public static readonly Color Red = Rgb(0xEE, 0x5D, 0x75);
        public static readonly Color Teal = Rgb(0x3A, 0xCF, 0xBB);

        // Shared severity ladder, so "amber" means the same urgency everywhere.
        public static readonly Color Ok = Green;
        public static readonly Color Warn = Amber;
        public static readonly Color High = Orange;
        public static readonly Color Crit = Red;

        public static Color A(int alpha, Color c) { return Color.FromArgb(alpha, c.R, c.G, c.B); }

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
