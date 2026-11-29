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

        // ------------------------------------------------------------ panel chrome
        //
        // Panel frames, title tags, the backdrop grid and the scanline texture are
        // the most expensive things on screen to draw (antialiased paths, glow
        // passes, hundreds of hairlines) and none of them change from one second
        // to the next. So they are painted ONCE into a cached bitmap and each
        // frame only blits that and draws the live values over it.
        //
        // The mechanism: while a frame is painted with ChromeDeferred set, Panel()
        // draws nothing -- it only records where each frame goes and returns the
        // content rectangle. The dashboard compares that record with the one the
        // cache was built from, and rebuilds the cache only when the layout moved.

        /// <summary>One recorded panel frame.</summary>
        internal struct PanelSpec
        {
            public RectangleF Rect;
            public string Title;
            public Color Accent;
            public bool Hero;
        }

        public static bool ChromeDeferred;
        public static readonly System.Collections.Generic.List<PanelSpec> Recorded =
            new System.Collections.Generic.List<PanelSpec>(16);

        // Title-tag geometry depends only on the font, so it is measured once per
        // font rather than per panel per frame.
        private static Font _tagFont;
        private static float _tagH;

        private static float TagHeight(Graphics g, Font f)
        {
            if (!ReferenceEquals(f, _tagFont))
            {
                _tagFont = f;
                _tagH = g.MeasureString("CPU", f).Height;
            }
            return _tagH;
        }

        /// <summary>A titled panel. Returns the inner content rectangle.</summary>
        public static RectangleF Panel(Graphics g, RectangleF r, string title, Color accent,
                                       Font titleFont, float scale, bool hero)
        {
            float pad = 12f * scale;
            float chipY = r.Y + 8f * scale;
            float textTop = string.IsNullOrEmpty(title)
                ? chipY
                : chipY + TagHeight(g, titleFont) + 2f * scale;

            if (ChromeDeferred)
            {
                var spec = new PanelSpec();
                spec.Rect = r; spec.Title = title; spec.Accent = accent; spec.Hero = hero;
                Recorded.Add(spec);
            }
            else
            {
                DrawPanelChrome(g, r, title, accent, titleFont, scale, hero);
            }

            return new RectangleF(r.X + pad, textTop + 8f * scale,
                                  r.Width - pad * 2, r.Bottom - (textTop + 8f * scale) - pad);
        }

        /// <summary>Frame outline with the top-right and bottom-left corners cut
        /// off -- the angled-HUD silhouette.</summary>
        public static GraphicsPath Chamfer(RectangleF r, float c)
        {
            var p = new GraphicsPath();
            if (c * 2 > Math.Min(r.Width, r.Height)) c = Math.Min(r.Width, r.Height) / 2f;
            p.AddPolygon(new PointF[] {
                new PointF(r.X, r.Y),
                new PointF(r.Right - c, r.Y),
                new PointF(r.Right, r.Y + c),
                new PointF(r.Right, r.Bottom),
                new PointF(r.X + c, r.Bottom),
                new PointF(r.X, r.Bottom - c),
            });
            return p;
        }

        /// <summary>The full frame: gradient fill, resting edge, a lit accent
        /// along the top and around the cut corner, the slanted title tag, and for
        /// hero cards a neon glow. Only ever called while building the cache.</summary>
        public static void DrawPanelChrome(Graphics g, RectangleF r, string title, Color accent,
                                           Font titleFont, float scale, bool hero)
        {
            float S = scale;
            float c = (hero ? 16f : 12f) * S;
            using (GraphicsPath path = Chamfer(r, c))
            {
                if (hero)
                {
                    // Glow: the same outline at decreasing width and increasing
                    // opacity. Three passes reads as light, not as a thick line.
                    using (var p1 = new Pen(Palette.A(12, accent), 9f * S))
                        g.DrawPath(p1, path);
                    using (var p2 = new Pen(Palette.A(28, accent), 4.5f * S))
                        g.DrawPath(p2, path);
                }

                using (var fill = new LinearGradientBrush(
                           new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2),
                           hero ? Palette.A(255, Palette.PanelTop) : Palette.PanelTop,
                           Palette.Panel, 90f))
                    g.FillPath(fill, path);

                using (var edge = new Pen(hero ? Palette.A(165, accent) : Palette.Edge,
                                          (hero ? 1.4f : 1f) * S))
                    g.DrawPath(edge, path);
            }

            // Lit accent: the cut corner and a run along the top edge, so every
            // panel carries its colour even where the border is at rest.
            using (var lit = new Pen(Palette.A(210, accent), 2f * S))
            {
                g.DrawLine(lit, r.Right - c - 70f * S, r.Y, r.Right - c, r.Y);
                g.DrawLine(lit, r.Right - c, r.Y, r.Right, r.Y + c);
            }
            using (var lit = new Pen(Palette.A(150, accent), 2f * S))
                g.DrawLine(lit, r.X, r.Bottom - c, r.X + c, r.Bottom);

            // Corner tick at bottom right: a small L, the classic HUD bracket.
            using (var tick = new Pen(Palette.A(170, accent), 1.4f * S))
            {
                float t = 9f * S;
                g.DrawLine(tick, r.Right - 4f * S - t, r.Bottom - 4f * S, r.Right - 4f * S, r.Bottom - 4f * S);
                g.DrawLine(tick, r.Right - 4f * S, r.Bottom - 4f * S - t, r.Right - 4f * S, r.Bottom - 4f * S);
            }

            if (string.IsNullOrEmpty(title)) return;

            // Slanted tag: a filled parallelogram-ended label in the accent colour
            // with dark text, followed by three hatch strokes.
            float pad = 12f * S;
            float chipY = r.Y + 8f * S;
            SizeF ts = g.MeasureString(title, titleFont);
            float h = ts.Height + 2f * S;
            float w = ts.Width + 14f * S;
            float sk = h * 0.45f;
            float x = r.X + pad;
            var tag = new PointF[] {
                new PointF(x, chipY),
                new PointF(x + w + sk, chipY),
                new PointF(x + w, chipY + h),
                new PointF(x, chipY + h),
            };
            using (var b = new SolidBrush(accent))
                g.FillPolygon(b, tag);
            using (var b = new SolidBrush(Palette.Ink))
                g.DrawString(title, titleFont, b, x + 6f * S, chipY + 1f * S);
            using (var hatch = new Pen(Palette.A(120, accent), 2f * S))
            {
                float hx = x + w + sk + 6f * S;
                for (int i = 0; i < 3; i++)
                {
                    float xx = hx + i * 6f * S;
                    g.DrawLine(hatch, xx + sk * 0.7f, chipY + 3f * S, xx, chipY + h - 3f * S);
                }
            }
        }

        /// <summary>The window backdrop: black (unlit on OLED), a faint perspective-
        /// free grid, and neon corner brackets framing the whole dashboard.</summary>
        public static void DrawBackdrop(Graphics g, Size size, float S)
        {
            g.Clear(Palette.Bg);
            float step = 36f * S;
            using (var pen = new Pen(Palette.Grid, 1f))
            {
                for (float x = step; x < size.Width; x += step) g.DrawLine(pen, x, 0, x, size.Height);
                for (float y = step; y < size.Height; y += step) g.DrawLine(pen, 0, y, size.Width, y);
            }
            float m = 4f * S, L = 26f * S;
            using (var pen = new Pen(Palette.A(120, Palette.Cyan), 1.5f * S))
            {
                g.DrawLine(pen, m, m, m + L, m); g.DrawLine(pen, m, m, m, m + L);
                float rr = size.Width - m, bb = size.Height - m;
                g.DrawLine(pen, rr - L, bb, rr, bb); g.DrawLine(pen, rr, bb - L, rr, bb);
            }
            using (var pen = new Pen(Palette.A(120, Palette.Magenta), 1.5f * S))
            {
                float rr = size.Width - m, bb = size.Height - m;
                g.DrawLine(pen, rr - L, m, rr, m); g.DrawLine(pen, rr, m, rr, m + L);
                g.DrawLine(pen, m, bb, m + L, bb); g.DrawLine(pen, m, bb - L, m, bb);
            }
        }

        /// <summary>CRT scanlines over the panels only. Over pure black they would
        /// be invisible anyway, and on OLED would light pixels for nothing.</summary>
        public static void DrawScanlines(Graphics g, RectangleF r, float S)
        {
            float step = Math.Max(3f, (float)Math.Round(3f * S));
            using (var pen = new Pen(Color.FromArgb(70, 0, 0, 0), 1f))
            {
                for (float y = r.Y + 1; y < r.Bottom; y += step) g.DrawLine(pen, r.X, y, r.Right, y);
            }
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
                pen.DashStyle = DashStyle.Dot;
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
                       Color.FromArgb(130, color), Color.FromArgb(0, color), 90f))
                g.FillPolygon(grad, pts);

            // Redraw the trace itself so the top edge stays crisp over the fade.
            var line = new PointF[n];
            Array.Copy(pts, line, n);
            // Neon trace: a wide faint stroke under a thin bright one.
            using (var glow = new Pen(Color.FromArgb(38, color), 5f * scaleF))
            {
                glow.LineJoin = LineJoin.Round;
                g.DrawLines(glow, line);
            }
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
            // Chromatic split: a magenta copy nudged left and a cyan copy nudged
            // right, under the real numeral -- the signature "glitch" edge. Two
            // extra text draws on four numbers; everything else is cached.
            float o = Math.Max(1f, big.Size * 0.035f);
            using (var b = new SolidBrush(Color.FromArgb(95, Palette.Magenta)))
                g.DrawString(value, big, b, x - o, y, TightFmt);
            using (var b = new SolidBrush(Color.FromArgb(95, Palette.Cyan)))
                g.DrawString(value, big, b, x + o, y, TightFmt);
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
