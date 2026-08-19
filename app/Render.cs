// GDI+ drawing primitives.
//
// WinForms is used only as a window and tray host; every pixel below is drawn by
// hand. That is what keeps this from looking like a stock dialog, and it also
// means the visual language (rounded cards, gradient bars, filled area charts)
// matches the terminal UI one-for-one.
//
// Unlike the terminal version these can use real typography and antialiasing, so
// headline numbers are actual large text rather than glyphs assembled from block
// characters.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;

namespace LegionApp
{
    internal static class Render
    {
        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            // Degenerate radii produce a corrupt path rather than a sharp corner,
            // so collapse to a plain rectangle when there is no room to curve.
            if (radius <= 0.5f || r.Width <= radius * 2 || r.Height <= radius * 2)
            {
                p.AddRectangle(r);
                return p;
            }
            float d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var path = RoundRect(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, path);
        }

        /// <summary>A titled panel. Returns the inner content rectangle.
        ///
        /// The title sits in a filled chip on the top edge, echoing the terminal
        /// UI, so titles read as labels attached to the frame rather than as
        /// another line of content competing with the data.</summary>
        public static RectangleF Panel(Graphics g, RectangleF r, string title, Color accent,
                                       Font titleFont, float scale, bool hero)
        {
            float radius = 10f * scale;
            using (var path = RoundRect(r, radius))
            {
                using (var b = new SolidBrush(hero ? Palette.PanelHi : Palette.Panel))
                    g.FillPath(b, path);
                using (var pen = new Pen(hero ? accent : Palette.Track, hero ? 1.6f * scale : 1f * scale))
                    g.DrawPath(pen, path);
            }

            float pad = 12f * scale;
            float chipY = r.Y + 8f * scale;
            float textTop = chipY;

            if (!string.IsNullOrEmpty(title))
            {
                SizeF ts = g.MeasureString(title, titleFont);
                var chip = new RectangleF(r.X + pad, chipY, ts.Width + 12f * scale, ts.Height + 2f * scale);
                FillRound(g, chip, 4f * scale, accent);
                using (var b = new SolidBrush(Palette.Ink))
                    g.DrawString(title, titleFont, b, chip.X + 6f * scale, chip.Y + 1f * scale);
                textTop = chip.Bottom;
            }

            return new RectangleF(r.X + pad, textTop + 8f * scale,
                                  r.Width - pad * 2, r.Bottom - (textTop + 8f * scale) - pad);
        }

        /// <summary>Horizontal gauge whose fill colour varies along its length,
        /// each slice coloured by the value that slice represents. A CPU bar
        /// therefore runs green to red as it extends, so severity is legible from
        /// the bar's shape and not only by reading the number beside it.</summary>
        public static void GradientBar(Graphics g, RectangleF r, double? pct,
                                       Func<double?, Color> scale, float scaleF)
        {
            float radius = Math.Min(r.Height / 2f, 4f * scaleF);
            using (var path = RoundRect(r, radius))
            using (var b = new SolidBrush(Palette.Track))
                g.FillPath(b, path);

            if (!pct.HasValue) return;
            double p = Math.Max(0, Math.Min(100, pct.Value));
            if (p <= 0) return;

            float w = (float)(r.Width * p / 100.0);
            var fill = new RectangleF(r.X, r.Y, w, r.Height);

            // Clip to the rounded fill so the gradient slices cannot bleed past
            // the bar's cap.
            using (var clip = RoundRect(fill, Math.Min(radius, w / 2f)))
            {
                var saved = g.Save();
                g.SetClip(clip);
                const int Slices = 48;
                for (int i = 0; i < Slices; i++)
                {
                    float x0 = r.X + (w * i / Slices);
                    float x1 = r.X + (w * (i + 1) / Slices);
                    // Colour by the value this slice stands for, not by the total.
                    double sliceVal = p * (i + 0.5) / Slices;
                    using (var b = new SolidBrush(scale(sliceVal)))
                        g.FillRectangle(b, x0, r.Y, (x1 - x0) + 1f, r.Height);
                }
                g.Restore(saved);
            }
        }

        /// <summary>Segmented gauge — the primary bar style.
        ///
        /// Discrete cells rather than a continuous fill, for two reasons. Visually it
        /// suits the hardware this monitors and reads as deliberate rather than as a
        /// default progress bar. Practically, quantised cells make small values
        /// legible: a continuous 3% fill is an ambiguous sliver a couple of pixels
        /// wide, whereas one lit cell out of thirty is unmistakable.
        ///
        /// `scale` colours each cell by the value that cell represents, so the bar
        /// runs green through amber to red as it extends and severity is visible from
        /// its shape alone.</summary>
        public static void SegmentBar(Graphics g, RectangleF r, double? pct,
                                      Func<double?, Color> scale, float scaleF)
        {
            float segW = Math.Max(3f, 6f * scaleF);
            float gap = Math.Max(1f, 2f * scaleF);
            int count = (int)Math.Floor((r.Width + gap) / (segW + gap));
            if (count < 1) return;

            // Distribute rounding error across the row instead of leaving a ragged
            // gap at the right edge, which is what made the bars look misaligned
            // between panels.
            float step = (r.Width + gap) / count;
            float w = step - gap;

            int lit = pct.HasValue
                ? (int)Math.Round(Math.Max(0, Math.Min(100, pct.Value)) / 100.0 * count)
                : 0;
            // Any non-zero reading should light at least one cell, otherwise a live
            // 1% looks identical to "no data".
            if (pct.HasValue && pct.Value > 0.01 && lit == 0) lit = 1;

            // One brush per colour run, and a plain FillRectangle per cell. Corners
            // are square: at six pixels wide the rounding was invisible anyway.
            //
            // The first version of this built exact-length arrays for
            // FillRectangles, which meant allocating an array per run per bar per
            // frame -- reintroducing by the back door the garbage the batching was
            // meant to remove. Looping FillRectangle costs a few more GDI calls but
            // allocates nothing, and still avoids the real original expense, which
            // was a GraphicsPath and a SolidBrush per individual cell.
            if (lit < count)
            {
                using (var b = new SolidBrush(Palette.Track))
                {
                    for (int i = lit; i < count; i++)
                        g.FillRectangle(b, r.X + i * step, r.Y, w, r.Height);
                }
            }

            if (lit <= 0) return;
            double p = Math.Max(0, Math.Min(100, pct.Value));

            int runStart = 0;
            Color runColor = scale(p * 0.5 / lit);
            for (int i = 0; i <= lit; i++)
            {
                Color c = i < lit ? scale(p * (i + 0.5) / lit) : Color.Empty;
                if (i == lit || c != runColor)
                {
                    using (var b = new SolidBrush(runColor))
                    {
                        for (int k = runStart; k < i; k++)
                            g.FillRectangle(b, r.X + k * step, r.Y, w, r.Height);
                    }
                    runStart = i;
                    runColor = c;
                }
            }
        }

        /// <summary>Flat-coloured gauge, for quantities where position along the
        /// bar is not itself meaningful (battery charge, fan speed).</summary>
        public static void Bar(Graphics g, RectangleF r, double? pct, Color c, float scaleF)
        {
            float radius = Math.Min(r.Height / 2f, 4f * scaleF);
            using (var path = RoundRect(r, radius))
            using (var b = new SolidBrush(Palette.Track))
                g.FillPath(b, path);
            if (!pct.HasValue) return;
            double p = Math.Max(0, Math.Min(100, pct.Value));
            if (p <= 0) return;
            float w = (float)(r.Width * p / 100.0);
            using (var path = RoundRect(new RectangleF(r.X, r.Y, w, r.Height), Math.Min(radius, w / 2f)))
            using (var b = new SolidBrush(c))
                g.FillPath(b, path);
        }

        /// <summary>Filled area chart, newest sample at the right edge.
        ///
        /// Fills under the curve rather than drawing a hairline: at dashboard size
        /// a 1px line reads as noise, while a filled mass shows the shape of load
        /// at a glance. A vertical gradient keeps the fill from flattening into a
        /// solid block.</summary>
        public static void AreaChart(Graphics g, RectangleF r, double[] values,
                                    double lo, double hi, Color color, float scaleF)
        {
            using (var b = new SolidBrush(Palette.Bg))
                g.FillRectangle(b, r);

            // Faint baseline grid: without it a flat trace is ambiguous between
            // "zero" and "no data".
            using (var pen = new Pen(Palette.Track, 1f))
            {
                for (int i = 1; i < 4; i++)
                {
                    float y = r.Y + r.Height * i / 4f;
                    g.DrawLine(pen, r.X, y, r.Right, y);
                }
            }

            if (values == null || values.Length < 2) return;
            double span = hi > lo ? hi - lo : 1;

            // One point per horizontal pixel keeps the polygon small regardless of
            // how much history is retained.
            int n = values.Length;
            var pts = new PointF[n + 2];
            for (int i = 0; i < n; i++)
            {
                double frac = (values[i] - lo) / span;
                if (frac < 0) frac = 0;
                if (frac > 1) frac = 1;
                float x = r.X + (n == 1 ? r.Width : r.Width * i / (float)(n - 1));
                float y = r.Bottom - (float)(frac * r.Height);
                pts[i] = new PointF(x, y);
            }
            // Close the polygon along the baseline so it can be filled.
            pts[n] = new PointF(r.Right, r.Bottom);
            pts[n + 1] = new PointF(r.X, r.Bottom);

            using (var grad = new LinearGradientBrush(
                       new RectangleF(r.X, r.Y, r.Width, r.Height + 1),
                       Color.FromArgb(170, color), Color.FromArgb(20, color), 90f))
                g.FillPolygon(grad, pts);

            // Redraw the trace itself so the top edge stays crisp over the fade.
            var line = new PointF[n];
            Array.Copy(pts, line, n);
            using (var pen = new Pen(color, 1.6f * scaleF))
            {
                pen.LineJoin = LineJoin.Round;
                if (n >= 2) g.DrawLines(pen, line);
            }
        }

        /// <summary>Per-logical-processor strip: one slim bar per thread, each
        /// coloured by its own load. Shows scheduling behaviour (one pegged core
        /// versus a spread load) that a single average hides.</summary>
        public static void CoreStrip(Graphics g, RectangleF r, double[] cores, float scaleF)
        {
            if (cores == null || cores.Length == 0) return;
            float gap = Math.Max(1f, 1.5f * scaleF);
            float w = (r.Width - gap * (cores.Length - 1)) / cores.Length;
            if (w <= 0) return;
            for (int i = 0; i < cores.Length; i++)
            {
                float x = r.X + i * (w + gap);
                using (var b = new SolidBrush(Palette.Track))
                    g.FillRectangle(b, x, r.Y, w, r.Height);
                double v = Math.Max(0, Math.Min(100, cores[i]));
                float h = (float)(r.Height * v / 100.0);
                if (h > 0.5f)
                {
                    using (var b = new SolidBrush(Palette.Load(v)))
                        g.FillRectangle(b, x, r.Bottom - h, w, h);
                }
            }
        }

        // ------------------------------------------------------------- text

        /// <summary>Typographic measurement: excludes the extra side bearing
        /// MeasureString adds by default. Without this, placing a unit suffix
        /// immediately after a large numeral either overlaps the glyph or leaves an
        /// obvious gap, because the padding scales with font size.</summary>
        private static readonly StringFormat TightFmt = BuildTightFormat();

        private static StringFormat BuildTightFormat()
        {
            var f = new StringFormat(StringFormat.GenericTypographic);
            f.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            return f;
        }

        public static SizeF MeasureTight(Graphics g, string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return SizeF.Empty;
            return g.MeasureString(s, f, int.MaxValue, TightFmt);
        }

        /// <summary>Draws an oversized value with its unit set on the numeral's
        /// baseline, returning the total width consumed so callers can lay out a
        /// column beside it without guessing.</summary>
        public static float BigValue(Graphics g, string value, string unit, Font big,
                                     Font unitFont, Color c, float x, float y)
        {
            SizeF vs = MeasureTight(g, value, big);
            using (var b = new SolidBrush(c))
                g.DrawString(value, big, b, x, y, TightFmt);
            float w = vs.Width;
            if (!string.IsNullOrEmpty(unit))
            {
                SizeF us = MeasureTight(g, unit, unitFont);
                using (var b = new SolidBrush(c))
                    g.DrawString(unit, unitFont, b, x + w + 2f, y + vs.Height - us.Height - 2f, TightFmt);
                w += 2f + us.Width;
            }
            return w;
        }

        public static void Text(Graphics g, string s, Font f, Color c, float x, float y)
        {
            if (string.IsNullOrEmpty(s)) return;
            using (var b = new SolidBrush(c))
                g.DrawString(s, f, b, x, y);
        }

        public static void TextRight(Graphics g, string s, Font f, Color c, float right, float y)
        {
            if (string.IsNullOrEmpty(s)) return;
            SizeF sz = g.MeasureString(s, f);
            using (var b = new SolidBrush(c))
                g.DrawString(s, f, b, right - sz.Width, y);
        }

        // ------------------------------------------------------------- format
        public static string Opt(double? v, int decimals, string suffix)
        {
            if (!v.HasValue) return "—";
            return v.Value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture),
                                    CultureInfo.InvariantCulture) + suffix;
        }

        /// <summary>Bytes per second in decimal units, matching what every other
        /// network and disk tool reports.</summary>
        public static string Rate(double? bps)
        {
            if (!bps.HasValue) return "—";
            double b = bps.Value;
            if (b < 1000) return b.ToString("F0", CultureInfo.InvariantCulture) + " B/s";
            if (b < 1000000) return (b / 1000).ToString("F1", CultureInfo.InvariantCulture) + " KB/s";
            if (b < 1000000000) return (b / 1000000).ToString("F1", CultureInfo.InvariantCulture) + " MB/s";
            return (b / 1000000000).ToString("F2", CultureInfo.InvariantCulture) + " GB/s";
        }

        public static string Mib(double? mb)
        {
            if (!mb.HasValue) return "—";
            if (mb.Value >= 1024) return (mb.Value / 1024).ToString("F1", CultureInfo.InvariantCulture) + "G";
            return mb.Value.ToString("F0", CultureInfo.InvariantCulture) + "M";
        }

        public static string Uptime(long? secs)
        {
            if (!secs.HasValue) return "—";
            long s = secs.Value;
            long d = s / 86400, h = (s % 86400) / 3600, m = (s % 3600) / 60;
            if (d > 0) return d + "d " + h + "h " + m + "m";
            return h + "h " + m + "m";
        }

        public static void SetupQuality(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        }
    }
}
