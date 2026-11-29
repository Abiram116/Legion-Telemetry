// The dashboard window. Every pixel is painted here; WinForms only supplies the
// window, the message loop and the tray plumbing.
//
// Cost discipline, which is the whole point of this design:
//   * Painting happens only on Invalidate(), never on a render loop.
//   * A new frame invalidates only if a displayed value actually moved.
//   * The ease-out timer runs while values are converging and then stops itself.
//   * Hiding the window tells the collector to drop to a lazy cadence, so a
//     background tray icon costs a fraction of a visible dashboard.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace LegionApp
{
    internal sealed class Dashboard : Form
    {
        private readonly Feed _feed;
        private readonly Eased _ease = new Eased();
        // The four hero numerals glide on their own easer, so a glide frame only
        // has to repaint the hero row; every other panel shows snapped values.
        private readonly Eased _hero = new Eased();
        private readonly Timer _animTimer;

        // Fonts are created once. Font construction is a GDI handle allocation, so
        // building them inside OnPaint would churn handles at frame rate.
        private Font _fHuge, _fBig, _fBody, _fSmall, _fTiny, _fChip;
        // Combined DPI and window-size scale. Type that is right at 1100px wide is
        // small and lost on a 2500px fullscreen window, and the leftover space reads
        // as emptiness -- so the whole UI grows with the window, not just the DPI.
        private float _scale = 1f;
        private float _builtForScale = -1f;

        /// <summary>Ease values into place over a few frames, or snap them.
        ///
        /// Off by default. Every animation frame is a full-window repaint, and at
        /// a display-sized window that is ~22 ms of CPU for a visual flourish
        /// lasting a fraction of a second. Set true to bring the easing back.</summary>
        private const bool Animate = false;

        private long _seenVersion = -1;
        private string _lastSig = "";

        /// <summary>True when the last paint actually rendered the process list.
        /// Enumerating every process is the collector's most expensive call, so it
        /// is switched off whenever nothing is displaying the result.</summary>
        public bool ProcsVisible { get; private set; }

        public Dashboard(Feed feed)
        {
            _feed = feed;

            Text = "Legion Vitals";
            BackColor = Palette.Bg;
            ForeColor = Palette.Fg;
            StartPosition = FormStartPosition.CenterScreen;

            // Fixed size, chosen from the display it opens on.
            //
            // Briefly made resizable while the sizing was being argued with, but
            // the actual fault was DPI detection (see Dpi()) rather than the size
            // being unknowable: once the scale factor is read correctly the
            // computed size is right, and a free-resizing window would only bring
            // back the problem it was fixed for originally -- every dimension
            // having to look right, including the awkward ones, where bars
            // stretch and fixed-row panels leave holes.
            ClientSize = PickWindowSize(ScreenScale(Screen.PrimaryScreen), Screen.PrimaryScreen);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            SizeGripStyle = SizeGripStyle.Hide;

            DoubleBuffered = true;
            KeyPreview = true;

            BuildFonts();

            _animTimer = new Timer();
            // 30 Hz while converging, and it converges in about five frames (see
            // OnAnimTick). Values change once a second, so this costs roughly five
            // repaints per second rather than the ~14 the old 50 Hz timer produced
            // -- and it still reads as motion rather than a jump.
            _animTimer.Interval = 45;
            _animTimer.Tick += OnAnimTick;

            KeyDown += OnKeyDown;
        }

        /// <summary>Scale factor for the current DPI *and* window size, quantised so
        /// a drag-resize does not rebuild fonts on every pixel of movement.</summary>
        /// <summary>The display's scaling factor on its own (1.0 at 96 DPI).</summary>
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int type, out uint dpiX, out uint dpiY);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point pt, uint flags);

        /// <summary>The real scale factor, asked of Win32 rather than of WinForms.
        ///
        /// Form.DeviceDpi is the obvious source and it is wrong here: on a 150%
        /// panel it kept returning 96 while GetDpiForWindow on the very same
        /// window returned 144. .NET Framework gates that property behind its own
        /// high-DPI opt-in, which depends on the declared target framework and on
        /// config keys csc.exe does not stamp -- so every size and font was being
        /// computed as if the display were at 100%, which is why the window came
        /// out two thirds of its intended size.
        ///
        /// GetDpiForWindow has no such conditions: with PerMonitorV2 declared in
        /// the manifest it reports the DPI of the monitor the window is on, full
        /// stop.</summary>
        private float Dpi()
        {
            try
            {
                if (IsHandleCreated)
                {
                    uint d = GetDpiForWindow(Handle);
                    if (d >= 72) return d / 96f;
                }
            }
            catch (Exception) { }
            return ScreenScale(Screen.FromControl(this));
        }

        /// <summary>Scale factor of a display, for use before a window handle
        /// exists (the constructor has to size the window somehow).</summary>
        private static float ScreenScale(Screen s)
        {
            try
            {
                Rectangle b = (s ?? Screen.PrimaryScreen).Bounds;
                IntPtr mon = MonitorFromPoint(
                    new Point(b.X + b.Width / 2, b.Y + b.Height / 2), 2 /* NEAREST */);
                uint dx, dy;
                if (GetDpiForMonitor(mon, 0 /* EFFECTIVE */, out dx, out dy) == 0 && dx >= 72)
                    return dx / 96f;
            }
            catch (Exception) { }
            return 1f;   // pre-8.1, or the export is missing
        }

        // ------------------------------------------------------------- sizing
        //
        // ONE layout, scaled uniformly. This replaces a window sized as a
        // percentage of each screen with a layout that re-flowed to whatever size
        // came out: the column count, the number of hero cards and which panels
        // fit were all decided per screen, so every display was effectively a
        // different layout, and tuning one (the laptop) kept breaking another
        // (the 27" monitor).
        //
        // Now the dashboard is designed once on a fixed LOGICAL canvas -- the
        // laptop layout, measured and verified with every panel filled and no
        // gaps -- and each screen gets that same picture at a scale that fits it.
        // Nothing can be dropped or left blank on one display but not another,
        // because the arrangement no longer depends on the display at all.

        /// <summary>The design canvas, in logical (96-DPI) pixels: the laptop
        /// window at 150% (2189x1344 physical) divided by 1.5.</summary>
        private const float CanvasW = 1459.3f, CanvasH = 896f;

        /// <summary>How far past the display's own scaling a roomy screen may go.
        /// At 100% the canvas is 1459 px wide, which on a 27" 2560x1440 monitor is
        /// a smallish window with small type; 1.17x brings it to ~1707x1048 there,
        /// the same share of the screen it takes on the laptop. On the laptop the
        /// screen itself is the limit (fit = 1.50), so this never applies.</summary>
        private const float MaxBoost = 1.17f;

        /// <summary>Share of the working area the window may take.</summary>
        private const float FitW = 0.855f, FitH = 0.84f;

        /// <summary>Scale for a display: its own DPI factor (up to MaxBoost more on
        /// a roomy screen), but never larger than fits.
        ///
        ///   laptop  2560x1600 @150%  fit binds    -> 1.50 -> 2189x1344
        ///   monitor 2560x1440 @100%  boost binds  -> 1.17 -> 1707x1048
        ///   1920x1080 @100%          fit binds    -> 0.98 -> 1430x878</summary>
        private static float FitScale(float dpiScale, Screen screen)
        {
            Rectangle wa = (screen ?? Screen.PrimaryScreen).WorkingArea;
            float fit = Math.Min(wa.Width * FitW / CanvasW, wa.Height * FitH / CanvasH);
            float k = Math.Min(dpiScale * MaxBoost, fit);
            // A floor so a tiny screen gets dense rather than illegible; at that
            // point the working-area clamp in PickWindowSize takes over.
            return Math.Max(k, 0.7f);
        }

        /// <summary>The UI scale, taken from the window itself so the canvas
        /// fills it exactly. Not quantised: a fixed window only changes size on a
        /// display change, so fonts are not being rebuilt continuously.</summary>
        private float TargetScale()
        {
            Size c = ClientSize;
            if (c.Width <= 0 || c.Height <= 0) return Dpi();
            return Math.Min(c.Width / CanvasW, c.Height / CanvasH);
        }

        private static Size PickWindowSize(float dpiScale, Screen screen)
        {
            Rectangle wa = (screen ?? Screen.PrimaryScreen).WorkingArea;
            float k = FitScale(dpiScale, screen);
            int w = (int)Math.Round(CanvasW * k, MidpointRounding.AwayFromZero);
            int h = (int)Math.Round(CanvasH * k, MidpointRounding.AwayFromZero);
            // Only reachable below the 0.7 floor; overflowing is worse than dense.
            if (w > wa.Width) w = wa.Width;
            if (h > wa.Height) h = wa.Height;
            return new Size(w, h);
        }

        // ============================================================== motion
        //
        // Three effects, each priced by the area it repaints:
        //
        //   intro   on every open, ~1.1 s: panels power on one after another
        //           behind a scan line, the title types itself out, and every
        //           number and bar counts up from zero. Full-window frames, but
        //           only for that second.
        //   glide   each data frame, the four hero numerals ease to their new
        //           value over ~5 frames. Repaints the hero row only.
        //   ambient a pulsing LIVE marker (its own ~70x20 px) and a short
        //           RGB-split glitch on the title every few seconds (title only).
        //
        // Everything is off when Windows' "Animation effects" setting is off,
        // and the timer stops whenever the window is hidden or minimised.
        private Timer _fx;
        private bool _introOn, _glideOn;
        // Waiting for the first FULL frame after opening from the tray (the
        // collector was sending the tiny tray frame, which has almost nothing a
        // panel can show). The boot screen covers the gap; the panel power-on
        // starts the moment real data lands.
        private bool _bootWait;
        private readonly System.Diagnostics.Stopwatch _bootClock = new System.Diagnostics.Stopwatch();
        private readonly System.Diagnostics.Stopwatch _introClock = new System.Diagnostics.Stopwatch();
        private const float IntroMs = 1100f;
        private Rectangle _clip;
        private RectangleF _heroRow, _titleRect, _liveRect;
        private string _title = "";
        private int _glitchFrames;
        private long _nextGlitchMs;
        private readonly Random _rng = new Random();
        private readonly bool _motion = AnimationsEnabled();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint action, uint param, ref bool value, uint ini);

        /// <summary>Windows' own "Animation effects" switch (Settings >
        /// Accessibility > Visual effects). Respected rather than overridden.</summary>
        private static bool AnimationsEnabled()
        {
            try
            {
                bool on = true;
                if (SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, ref on, 0)) return on;
            }
            catch (Exception) { }
            return true;
        }

        private void KickFx(bool fast)
        {
            if (!_motion || !Visible || WindowState == FormWindowState.Minimized) return;
            if (_fx == null)
            {
                _fx = new Timer();
                _fx.Tick += OnFxTick;
            }
            int want = fast ? 33 : 90;
            if (_fx.Interval != want) _fx.Interval = want;
            if (!_fx.Enabled) _fx.Start();
        }

        private void StopFx()
        {
            if (_fx != null) _fx.Stop();
            _introOn = false;
            _glideOn = false;
            _bootWait = false;
        }

        private void StartIntro()
        {
            if (!_motion) return;
            _ease.ZeroAll();
            _hero.ZeroAll();
            Snapshot cur; History hh;
            _feed.Read(out cur, out hh);
            _bootWait = !_feed.Connected || cur.IsTray;
            _bootClock.Restart();
            _introOn = true;
            _glideOn = true;
            _introClock.Restart();
            _nextGlitchMs = Environment.TickCount + 4000;
            KickFx(true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) StopFx();
            else if (Visible && _motion) KickFx(false);
        }

        private void OnFxTick(object sender, EventArgs e)
        {
            if (!Visible || WindowState == FormWindowState.Minimized) { StopFx(); return; }
            bool fast = false;

            if (_bootWait)
            {
                // Never strand the user on the boot screen: 2.5 s is the cap even
                // if the collector is slow to send a full frame.
                if (_bootClock.ElapsedMilliseconds > 2500) EndBootWait();
                Invalidate();
                KickFx(true);
                return;
            }

            if (_introOn)
            {
                _ease.Step(0.14);
                _hero.Step(0.14);
                if (_introClock.ElapsedMilliseconds >= IntroMs)
                {
                    _introOn = false;
                    _ease.SnapAll();
                }
                Invalidate();
                KickFx(true);
                return;
            }

            if (_glideOn)
            {
                _glideOn = _hero.Step(0.42);
                Invalidate(Rectangle.Inflate(Rectangle.Ceiling(_heroRow), 2, 2));
                fast = _glideOn;
            }

            // Ambient: the LIVE pulse.
            if (!_liveRect.IsEmpty) Invalidate(Rectangle.Ceiling(_liveRect));

            // The occasional title glitch: five frames of jittered RGB split.
            int now = Environment.TickCount;
            if (_glitchFrames == 0 && now - _nextGlitchMs >= 0)
            {
                _glitchFrames = 5;
                _nextGlitchMs = now + 6000 + _rng.Next(4000);
            }
            if (_glitchFrames > 0)
            {
                _glitchFrames--;
                if (!_titleRect.IsEmpty) Invalidate(Rectangle.Ceiling(_titleRect));
                fast = true;
            }

            KickFx(fast);
        }

        private void EndBootWait()
        {
            _bootWait = false;
            _ease.ZeroAll();
            _hero.ZeroAll();
            _introClock.Restart();
        }

        /// <summary>Boot screen: the title glitching in the middle of the black
        /// window, a status line, a segmented progress bar and a scan line.</summary>
        private void DrawBootScreen(Graphics g)
        {
            float S = _scale;
            int W = ClientSize.Width, H = ClientSize.Height;
            g.Clear(Palette.Bg);
            long ms = _bootClock.ElapsedMilliseconds;

            string title = "LEGION VITALS";
            SizeF ts = g.MeasureString(title, _fHuge);
            float x = (W - ts.Width) / 2f, y = H * 0.40f - ts.Height / 2f;
            float o = ((ms / 90) % 3 == 0 ? 4f : 1.5f) * S;
            Render.Text(g, title, _fHuge, Palette.A(110, Palette.Magenta), x - o, y);
            Render.Text(g, title, _fHuge, Palette.A(110, Palette.Cyan), x + o, y);
            Render.Text(g, title, _fHuge, Palette.Yellow, x, y);

            string[] steps = { "LINKING SENSORS", "READING EC", "WAKING CHARTS" };
            string st = steps[(int)(ms / 420) % steps.Length]
                      + new string('.', (int)(ms / 140) % 4);
            SizeF ss = g.MeasureString(st, _fBody);
            Render.Text(g, st, _fBody, Palette.Cyan, (W - ss.Width) / 2f, y + ts.Height + 10f * S);

            // Segmented bar that fills over the 2.5 s cap.
            float bw = 320f * S, bh = 8f * S;
            var bar = new RectangleF((W - bw) / 2f, y + ts.Height + ss.Height + 26f * S, bw, bh);
            Render.SegmentBar(g, bar, Math.Min(100.0, ms / 25.0), delegate(double? v) { return Palette.Yellow; }, S);

            // Scan line sweeping down, wrapping.
            float sy = (ms % 900) / 900f * H;
            using (var beam = new LinearGradientBrush(new RectangleF(0, sy - 40f * S, W, 40f * S),
                                                      Color.FromArgb(0, Palette.Cyan),
                                                      Palette.A(45, Palette.Cyan), 90f))
                g.FillRectangle(beam, 0, sy - 40f * S, W, 40f * S);
        }

        /// <summary>The title, with its chromatic split. While glitching the
        /// split jitters and a slice of the text is displaced sideways; during the
        /// intro it types itself out.</summary>
        private void DrawTitle(Graphics g)
        {
            if (string.IsNullOrEmpty(_title)) return;
            float S = _scale;
            float x = _titleRect.X + 6f * S, y = _titleRect.Y + 1f * S;
            string t = _title;
            if (_introOn)
            {
                float p = Math.Min(1f, _introClock.ElapsedMilliseconds / (IntroMs * 0.55f));
                int n = (int)Math.Ceiling(t.Length * p);
                t = n <= 0 ? "" : t.Substring(0, Math.Min(t.Length, n)) + (n < _title.Length ? "_" : "");
            }
            float o = 1.2f * S;
            float jx = 0f;
            if (_glitchFrames > 0)
            {
                o = (2f + (float)_rng.NextDouble() * 3f) * S;
                jx = ((float)_rng.NextDouble() - 0.5f) * 4f * S;
            }
            Render.Text(g, t, _fBig, Palette.A(_glitchFrames > 0 ? 170 : 95, Palette.Magenta), x - o + jx, y);
            Render.Text(g, t, _fBig, Palette.A(_glitchFrames > 0 ? 170 : 95, Palette.Cyan), x + o + jx, y);
            Render.Text(g, t, _fBig, Palette.Yellow, x + jx, y);
            if (_glitchFrames > 0)
            {
                // A horizontal slice torn out and shifted: the scan-line tear.
                float sh = _titleRect.Height * (0.15f + (float)_rng.NextDouble() * 0.2f);
                float sy = _titleRect.Y + (float)_rng.NextDouble() * (_titleRect.Height - sh);
                GraphicsState st = g.Save();
                g.SetClip(new RectangleF(_titleRect.X, sy, _titleRect.Width, sh));
                Render.Text(g, t, _fBig, Palette.Cyan, x + (6f + (float)_rng.NextDouble() * 6f) * S, y);
                g.Restore(st);
            }
        }

        /// <summary>A recording-style dot that breathes once every 1.6 s.</summary>
        private void DrawLive(Graphics g)
        {
            if (_liveRect.IsEmpty) return;
            float S = _scale;
            double ph = (Environment.TickCount % 1600) / 1600.0;
            float a = (float)(0.5 + 0.5 * Math.Cos(ph * Math.PI * 2));   // 1 -> 0 -> 1
            float d = 8f * S;
            float cx = _liveRect.X + 4f * S, cy = _liveRect.Y + (_liveRect.Height - d) / 2f;
            using (var halo = new SolidBrush(Palette.A((int)(60 * a), Palette.Magenta)))
                g.FillEllipse(halo, cx - 3f * S, cy - 3f * S, d + 6f * S, d + 6f * S);
            using (var dot = new SolidBrush(Palette.A(110 + (int)(145 * a), Palette.Magenta)))
                g.FillEllipse(dot, cx, cy, d, d);
            Render.Text(g, "LIVE", _fTiny, Palette.A(150 + (int)(105 * a), Palette.Magenta),
                        cx + d + 5f * S, _liveRect.Y + 1f * S);
        }

        /// <summary>The power-on: each panel is revealed top to bottom behind a
        /// bright scan line, staggered in reading order, with a faint beam
        /// sweeping the whole window first.</summary>
        private void DrawIntroOverlay(Graphics g)
        {
            float t = _introClock.ElapsedMilliseconds / IntroMs;
            float S = _scale;
            var list = Render.Recorded;
            for (int i = 0; i < list.Count; i++)
            {
                RectangleF r = list[i].Rect;
                float start = 0.08f + i * 0.045f;
                float p = (t - start) / 0.38f;
                if (p >= 1f) continue;
                RectangleF cover = RectangleF.Inflate(r, 7f * S, 7f * S);
                if (p <= 0f)
                {
                    using (var b = new SolidBrush(Palette.Bg)) g.FillRectangle(b, cover);
                    continue;
                }
                // Ease-out so the line decelerates into the bottom edge.
                float e = 1f - (1f - p) * (1f - p);
                float ry = r.Y + r.Height * e;
                using (var b = new SolidBrush(Palette.Bg))
                    g.FillRectangle(b, cover.X, ry, cover.Width, cover.Bottom - ry);
                Color acc = list[i].Accent;
                using (var glow = new SolidBrush(Palette.A(45, acc)))
                    g.FillRectangle(glow, r.X, ry - 10f * S, r.Width, 10f * S);
                using (var line = new Pen(acc, 2f * S))
                    g.DrawLine(line, r.X, ry, r.Right, ry);
                // Flicker: a panel just powering on blinks once.
                if (p < 0.12f)
                    using (var f = new SolidBrush(Palette.A(70, acc)))
                        g.FillRectangle(f, r.X, r.Y, r.Width, ry - r.Y);
            }
            // The opening beam: one fast sweep down the whole window.
            if (t < 0.35f)
            {
                float by = ClientSize.Height * (t / 0.35f);
                using (var beam = new LinearGradientBrush(new RectangleF(0, by - 60f * S, ClientSize.Width, 60f * S),
                                                          Color.FromArgb(0, Palette.Cyan),
                                                          Palette.A(70, Palette.Cyan), 90f))
                    g.FillRectangle(beam, 0, by - 60f * S, ClientSize.Width, 60f * S);
                using (var pen = new Pen(Palette.A(200, Palette.Cyan), 1.5f * S))
                    g.DrawLine(pen, 0, by, ClientSize.Width, by);
            }
        }

        private void BuildFonts()
        {
            _scale = TargetScale();
            _builtForScale = _scale;
            DisposeFonts();
            // Bahnschrift: the DIN-style face Windows has shipped since 2017. Its
            // squared, condensed numerals are most of the cyberpunk look on their
            // own. Segoe UI stands in if it is somehow missing, because GDI+
            // silently substitutes an unrelated face for an unknown family.
            string reg = HasFamily("Bahnschrift") ? "Bahnschrift" : "Segoe UI";
            string semi = HasFamily("Bahnschrift SemiBold") ? "Bahnschrift SemiBold" : "Segoe UI Semibold";
            FontStyle semiStyle = semi.StartsWith("Bahnschrift") ? FontStyle.Regular : FontStyle.Bold;
            _fHuge = new Font(semi, 42f * _scale, semiStyle, GraphicsUnit.Pixel);
            _fBig = new Font(semi, 22f * _scale, semiStyle, GraphicsUnit.Pixel);
            _fBody = new Font(semi, 15f * _scale, semiStyle, GraphicsUnit.Pixel);
            _fSmall = new Font(reg, 14f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
            _fTiny = new Font(reg, 13.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
            _fChip = new Font(semi, 12.5f * _scale, semiStyle, GraphicsUnit.Pixel);
            // New fonts mean new tag sizes; the cached chrome is stale.
            DropChrome();
        }

        private static bool HasFamily(string name)
        {
            try { using (var f = new FontFamily(name)) return true; }
            catch (ArgumentException) { return false; }
        }

        private void DisposeFonts()
        {
            if (_fHuge != null) _fHuge.Dispose();
            if (_fBig != null) _fBig.Dispose();
            if (_fBody != null) _fBody.Dispose();
            if (_fSmall != null) _fSmall.Dispose();
            if (_fTiny != null) _fTiny.Dispose();
            if (_fChip != null) _fChip.Dispose();
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Dark title bar / window chrome. A light caption above a near-black
            // dashboard looks like two different applications stitched together.
            // Attribute 20 is DWMWA_USE_IMMERSIVE_DARK_MODE on Windows 10 2004+ and
            // 11; earlier 10 builds used 19, so try the modern one and fall back.
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int)) != 0)
                    DwmSetWindowAttribute(Handle, 19, ref on, sizeof(int));
            }
            catch (Exception) { }
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            BuildFonts();
            Invalidate();
        }

        // No OnResize override: the window is fixed, so the only thing that can
        // change the scale is a DPI change, which OnDpiChanged already handles.

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            // Escape hides rather than exits: the app lives in the tray, and
            // quitting from a keystroke people use to dismiss dialogs would be a
            // nasty surprise.
            if (e.KeyCode == Keys.Escape) Hide();
        }

        /// <summary>Called from the feed's reader thread.</summary>
        public void OnFrame()
        {
            if (!Visible) return;
            try
            {
                // Marshal to the UI thread; BeginInvoke rather than Invoke so the
                // collector's reader thread is never blocked behind a repaint.
                if (IsHandleCreated) BeginInvoke((Action)PullFrame);
            }
            catch (Exception) { }
        }

        private void PullFrame()
        {
            long v = _feed.Version;
            if (v == _seenVersion) return;
            _seenVersion = v;

            Snapshot s;
            History h;
            _feed.Read(out s, out h);
            if (_bootWait && !s.IsTray) EndBootWait();

            // Draw-on-demand: if nothing a human could see has changed, skip the
            // repaint entirely. Signature is deliberately built from rounded
            // display values, not raw ones, so sensor jitter below display
            // resolution does not trigger work.
            string sig = Signature(s);
            bool changed = sig != _lastSig;
            _lastSig = sig;

            _ease.Set(V.CpuLoad, s.CpuLoad);
            _ease.Set(V.CpuTemp, s.CpuTemp);
            _ease.Set(V.CpuTempBar, TempPct(s.CpuTemp));
            _ease.Set(V.Ram, s.RamPct);
            _ease.Set(V.Commit, Pct(s.CommitUsedGb, s.CommitTotalGb));
            _ease.Set(V.IgpuLoad, s.IgpuLoad);
            _ease.Set(V.IgpuVram, Pct(s.IgpuVramUsed, s.IgpuVramTotal));
            _ease.Set(V.DgpuLoad, s.DgpuUtil);
            _ease.Set(V.DgpuVram, Pct(s.DgpuVramUsed, s.DgpuVramTotal));
            _ease.Set(V.Batt, s.BattPct);
            _ease.Set(V.Fan1, s.Fans.Count > 0 ? (double?)s.Fans[0].Rpm : null);
            _ease.Set(V.Fan2, s.Fans.Count > 1 ? (double?)s.Fans[1].Rpm : null);
            _ease.Set(V.SsdTemp, TempPct(s.SsdTemp));
            _ease.Set(V.RamTemp, TempPct(s.RamDimmTemp));
            _hero.Set(V.CpuTemp, s.CpuTemp);
            _hero.Set(V.Fan1, s.Fans.Count > 0 ? (double?)s.Fans[0].Rpm : null);
            _hero.Set(V.Batt, s.BattPct);
            _hero.Set(V.DgpuLoad, s.DgpuUtil);
            _hero.Set(V.IgpuLoad, s.IgpuLoad);

            if (changed)
            {
                if (Animate)
                {
                    if (!_animTimer.Enabled) _animTimer.Start();
                }
                else
                {
                    // No easing: one repaint per data frame, which is the floor.
                    // Measured at the display-sized window (2190x1344 on a 150%
                    // panel) a full repaint costs ~22 ms, so each extra animation
                    // frame is real CPU -- easing to a new value cost about three
                    // repaints where one will do. Data only arrives at 1 Hz, so
                    // this is 1 paint/s instead of ~3, for motion that lasts a
                    // tenth of a second.
                    // During the opening animation the bars are still sweeping up
                    // from zero; snapping here would cut that short.
                    if (!_introOn) _ease.SnapAll();
                }
                Invalidate();
                // The hero numerals then glide to their new values in a few
                // hero-row-only repaints (see OnFxTick).
                if (_motion) { _glideOn = true; KickFx(true); }
            }
        }

        /// <summary>Compact fingerprint of everything actually rendered, at display
        /// precision. Cheap string building once per second is not worth optimising
        /// away, and it saves a full repaint whenever the machine is truly idle.</summary>
        private static string Signature(Snapshot s)
        {
            var sb = new System.Text.StringBuilder(160);
            sb.Append((int)Math.Round(s.CpuLoad ?? -1)).Append('|');
            sb.Append((int)Math.Round(s.CpuTemp ?? -1)).Append('|');
            sb.Append((int)Math.Round(s.RamPct ?? -1)).Append('|');
            sb.Append((int)Math.Round(s.IgpuLoad ?? -1)).Append('|');
            sb.Append((int)Math.Round(s.DgpuUtil ?? -1)).Append('|');
            sb.Append((int)Math.Round(s.BattPct ?? -1)).Append('|');
            sb.Append(s.Fans.Count > 0 ? (int)s.Fans[0].Rpm : -1).Append('|');
            sb.Append((int)Math.Round(s.SsdTemp ?? -1)).Append('|');
            sb.Append((int)Math.Round(s.CpuPackageW ?? -1)).Append('|');
            sb.Append(s.Procs.Count > 0 ? s.Procs[0].Name : "");
            return sb.ToString();
        }


        /// <summary>The product mark: one ECG beat, in the same proportions the
        /// icon generator uses (app/make-icon.ps1), inked onto whatever chip
        /// rectangle it is handed.</summary>
        private static readonly float[,] PulsePts = {
            { 0.130f, 0.545f }, { 0.330f, 0.545f }, { 0.480f, 0.250f },
            { 0.615f, 0.800f }, { 0.740f, 0.545f }, { 0.880f, 0.545f },
        };

        private static void DrawPulseMark(Graphics g, RectangleF box)
        {
            var pts = new PointF[PulsePts.GetLength(0)];
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = new PointF(
                    box.X + PulsePts[i, 0] * box.Width,
                    box.Y + PulsePts[i, 1] * box.Height);
            }
            using (var pen = new Pen(Palette.Ink, Math.Max(1.4f, box.Height * 0.115f)))
            {
                pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
                pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                g.DrawLines(pen, pts);
            }
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            // Every tick here is a full-window custom repaint, which makes this
            // loop the single largest CPU cost while the dashboard is open. The
            // settle time is what matters perceptually, not the frame rate, so
            // the timer runs at ~22 fps (45 ms) and takes a larger bite of the
            // remaining distance each frame: 0.55 converges in ~4 frames instead
            // of ~5, so a value change costs roughly 4 repaints rather than the
            // ~10 the old 33 ms / 0.42 pairing needed. Motion still reads as
            // smooth because it is short, not because it is dense.
            // 0.85 lands in about two frames. The window is now sized for the
            // display, which on a 150% panel means ~2.9M pixels per repaint --
            // roughly double the old default -- so every frame the animation adds
            // is paid for at double rate. Two frames still reads as movement
            // rather than a jump, and costs a third of what five did.
            bool moving = _ease.Step(0.85);
            Invalidate();
            if (!moving) _animTimer.Stop();
        }

        /// <summary>Windows sends WM_DPICHANGED when the window is dragged to a
        /// display with different scaling (or the scaling is changed under it).
        /// Because the manifest declares PerMonitorV2, Windows does NOT stretch
        /// the old pixels -- it expects the app to redraw at the new scale, and
        /// everything here is drawn from a scale factor, so all that is needed is
        /// to rebuild the fonts and re-pick a size that fits the new display.
        ///
        /// Without this handler PerMonitorV2 would look worse than the old system
        /// awareness: correct pixel density but a layout still measured for the
        /// previous monitor.</summary>
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_EXITSIZEMOVE = 0x0232;

        /// <summary>Own the window size across DPI and display changes.
        ///
        /// WM_DPICHANGED is handled here rather than through WinForms' own
        /// OnDpiChanged/OnDpiChangedAfterParent for two reasons. The obvious one
        /// is that those depend on .NET Framework's high-DPI opt-in, which is the
        /// same plumbing that already proved unreliable here (see Dpi()). The
        /// important one is what the message means: Windows hands over a
        /// SUGGESTED rectangle, which is simply the old rectangle multiplied by
        /// the DPI ratio, and if nothing overrides it that becomes the size.
        ///
        /// That is exactly how a window sized 1700x960 for a 100% monitor arrived
        /// on a 150% laptop panel as 2550x1440 -- almost the whole screen, and a
        /// size this app would never have chosen. The size has to be recomputed
        /// from the layout's own rules for the new scale, not scaled from
        /// whatever it happened to be on the previous display.
        ///
        /// WM_DISPLAYCHANGE covers the case with no DPI change at all: unplugging
        /// a monitor can leave the window sized for a screen that is now gone.</summary>
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            // WM_EXITSIZEMOVE too: dragging between two displays at the SAME scaling
            // sends no DPI message, but they can still differ in size.
            if (m.Msg == WM_DPICHANGED || m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_EXITSIZEMOVE)
                ApplyDpiChange();
        }

        private Size _lastApplied = Size.Empty;

        private void ApplyDpiChange()
        {
            try
            {
                Size want = PickWindowSize(Dpi(), Screen.FromHandle(Handle));
                // Guard against re-entry: setting ClientSize can itself produce
                // further messages, and recomputing the same size in a loop would
                // pin the UI thread.
                if (want == _lastApplied && ClientSize == want) return;
                _lastApplied = want;
                ClientSize = want;
                // A window that grew can now hang off the edge of its display;
                // pull it back inside the working area.
                Rectangle wa = Screen.FromHandle(Handle).WorkingArea;
                Rectangle b = Bounds;
                int nx = Math.Max(wa.Left, Math.Min(b.Left, wa.Right - b.Width));
                int ny = Math.Max(wa.Top, Math.Min(b.Top, wa.Bottom - b.Height));
                if (nx != b.Left || ny != b.Top) Location = new Point(nx, ny);
                BuildFonts();
                _ease.SnapAll();     // no easing across a resize; it reads as a glitch
                Invalidate();
            }
            catch (Exception) { }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
            {
                // Show real numbers immediately rather than animating up from
                // whatever was on screen when it was last hidden.
                PullFrame();
                _ease.SnapAll();
                _hero.SnapAll();
                StartIntro();
                Invalidate();
            }
            else
            {
                _animTimer.Stop();
                StopFx();
                // The chrome cache is a full-window bitmap (7-12 MB). Nothing
                // draws while hidden, so give it back; it rebuilds on first paint.
                DropChrome();
            }
        }

        private static double? Pct(double? used, double? total)
        {
            if (!used.HasValue || !total.HasValue || total.Value <= 0) return null;
            return used.Value / total.Value * 100.0;
        }

        /// <summary>Map a temperature onto 0-100 for gauge purposes. 30-100 C is the
        /// useful span for this hardware; a 0-based scale would leave every bar
        /// looking a third full at idle.</summary>
        private static double? TempPct(double? c)
        {
            if (!c.HasValue) return null;
            double p = (c.Value - 30.0) / 70.0 * 100.0;
            return Math.Max(0, Math.Min(100, p));
        }

        // ==================================================== painting
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // OnPaint covers every pixel (the chrome blit is opaque), so the base
            // fill would only be a wasted full-window pass.
        }

        // ------------------------------------------------------- chrome cache
        // See Render.Panel for the mechanism. Everything that does not change
        // between frames -- backdrop grid, panel frames, glow, title tags,
        // scanlines -- lives in this bitmap and is copied in with one blit.
        private Bitmap _chrome;
        private System.Collections.Generic.List<Render.PanelSpec> _chromeSpecs;

        private void DropChrome()
        {
            if (_chrome != null) { _chrome.Dispose(); _chrome = null; }
            _chromeSpecs = null;
        }

        private bool ChromeMatches()
        {
            if (_chrome == null || _chromeSpecs == null) return false;
            if (_chrome.Width != ClientSize.Width || _chrome.Height != ClientSize.Height) return false;
            var rec = Render.Recorded;
            if (rec.Count != _chromeSpecs.Count) return false;
            for (int i = 0; i < rec.Count; i++)
            {
                Render.PanelSpec a = rec[i], b = _chromeSpecs[i];
                if (a.Rect != b.Rect || a.Hero != b.Hero || a.Accent != b.Accent
                    || !string.Equals(a.Title, b.Title, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private void RebuildChrome()
        {
            Size sz = ClientSize;
            if (sz.Width <= 0 || sz.Height <= 0) return;
            if (_chrome == null || _chrome.Width != sz.Width || _chrome.Height != sz.Height)
            {
                if (_chrome != null) _chrome.Dispose();
                // Premultiplied ARGB is the format GDI+ composites fastest.
                _chrome = new Bitmap(sz.Width, sz.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            }
            using (Graphics cg = Graphics.FromImage(_chrome))
            {
                Render.SetupQuality(cg);
                Render.DrawBackdrop(cg, sz, _scale);
                foreach (Render.PanelSpec p in Render.Recorded)
                    Render.DrawPanelChrome(cg, p.Rect, p.Title, p.Accent, _fChip, _scale, p.Hero);
                cg.SmoothingMode = SmoothingMode.None;
                foreach (Render.PanelSpec p in Render.Recorded)
                    Render.DrawScanlines(cg, p.Rect, _scale);
            }
            _chromeSpecs = new System.Collections.Generic.List<Render.PanelSpec>(Render.Recorded);
        }

        private void BlitChrome(Graphics g)
        {
            CompositingMode cm = g.CompositingMode;
            g.CompositingMode = CompositingMode.SourceCopy;   // straight copy, no blending
            g.DrawImageUnscaled(_chrome, 0, 0);
            g.CompositingMode = cm;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Render.SetupQuality(g);
            if (_bootWait) { DrawBootScreen(g); return; }
            _clip = e.ClipRectangle;

            // Animation frames invalidate only a small rectangle. Those repaint
            // from the cached chrome plus just the panels they touch -- no
            // layout check, no rebuild -- which is what lets the effects run
            // without paying for a full-window repaint each time.
            bool partial = _chrome != null && !_introOn
                           && !_clip.Contains(ClientRectangle);
            if (partial)
            {
                BlitChrome(g);
                if (_liveRect.Contains(_clip)) { DrawLive(g); return; }
                if (_titleRect.Contains(_clip)) { DrawTitle(g); return; }
                PaintRecorded(g);
                return;
            }
            _clip = ClientRectangle;

            bool had = _chrome != null;
            if (had) BlitChrome(g); else g.Clear(Palette.Bg);
            PaintRecorded(g);
            if (!ChromeMatches())
            {
                // Layout moved (or first frame): rebuild, then repaint the values
                // over the new chrome. Happens on size changes and when a panel's
                // row count changes, not per frame.
                RebuildChrome();
                if (_chrome != null) BlitChrome(g);
                PaintRecorded(g);
            }
            if (_introOn) DrawIntroOverlay(g);
        }

        private void PaintRecorded(Graphics g)
        {
            Render.Recorded.Clear();
            Render.ChromeDeferred = true;
            try { PaintContent(g); }
            finally { Render.ChromeDeferred = false; }
        }

        private void PaintContent(Graphics g)
        {
            // Cleared here and set by DrawProcs. Assigned directly rather than
            // published at the end of OnPaint, because the wide-layout branch
            // returns early and would skip it.
            // Only a FULL repaint may conclude the panel is not on screen. The
            // animation frames repaint just the hero row (or the LIVE marker)
            // and skip TOP PROCESSES entirely; resetting here on those made the
            // app tell the collector "procs 0" every second, emptying the list.
            if (_clip.Contains(ClientRectangle)) ProcsVisible = false;

            Snapshot s;
            History h;
            _feed.Read(out s, out h);

            float S = _scale;
            float pad = 12f * S;
            var area = new RectangleF(pad, pad, ClientSize.Width - pad * 2, ClientSize.Height - pad * 2);

            if (!_feed.Connected)
            {
                string msg = _feed.LastError == null
                    ? "connecting to sensors…"
                    : "collector error: " + _feed.LastError;
                Render.Text(g, msg, _fBody, Palette.Amber, area.X, area.Y + 40f * S);
                return;
            }

            // ---- header
            float headerH = 26f * S;
            var headerR = new RectangleF(area.X, area.Y, area.Width, headerH);
            if (headerR.IntersectsWith(_clip)) DrawHeader(g, headerR, s);
            float y = area.Y + headerH + pad;

            // ---- hero row: four cards
            float heroH = 132f * S;
            float gap = pad;
            // Hero cards need ~250px each to stay readable. Rather than squeezing
            // four into a narrow window, show fewer: CPU and COOLING carry the
            // thermal story this tool exists for, then BATTERY, then GPU (which is
            // parked and least informative most of the time).
            int heroCount = (int)Math.Floor((area.Width / S + 12f) / (250f + 12f));
            if (heroCount < 1) heroCount = 1;
            if (heroCount > 4) heroCount = 4;
            float cardW = (area.Width - gap * (heroCount - 1)) / heroCount;
            for (int i = 0; i < heroCount; i++)
            {
                var cr = new RectangleF(area.X + i * (cardW + gap), y, cardW, heroH);
                if (i == 0) _heroRow = new RectangleF(area.X, y, area.Width, heroH);
                if (!cr.IntersectsWith(_clip)) continue;
                if (i == 0) DrawCpuCard(g, cr, s);
                else if (i == 1) DrawCoolingCard(g, cr, s);
                else if (i == 2) DrawBatteryCard(g, cr, s);
                else DrawGpuCard(g, cr, s);
            }
            y += heroH + gap;

            // ---- body: responsive column layout.
            //
            // Two things go wrong if panels simply stretch to fill: bars grow to
            // absurd lengths (a 950px bar for a 15% reading), and fixed-content
            // panels end up mostly empty. So panels are sized to their content, the
            // column count follows the window width, and leftover height goes to the
            // panels that can genuinely use it -- charts gain plots, lists gain rows.
            float bodyH = area.Bottom - y;
            // Breakpoints compare LOGICAL width, so a high-DPI panel does not get a
            // three-column layout it has no physical room for. Deliberately not
            // scaled by _scale, which is itself derived from the width and would make
            // the comparison circular.
            float logicalW = area.Width / S;
            int cols = logicalW >= 1420f ? 3 : (logicalW >= 800f ? 2 : 1);

            // No special wide-layout grid any more. Aligning three columns into
            // fixed rows meant any panel shorter than its row left a visible hole
            // beneath it. Columns now pack tightly from the top and each one ends
            // with a panel that can absorb the remaining height, so every column
            // reaches the bottom edge without padding anything out.
            // colW first: the PER-CORE panel's height depends on how many cores
            // fit per row, which depends on the column width. Computing the plan
            // before the width meant guessing that width, and the guess was wrong.
            float colW = (area.Width - gap * (cols - 1)) / cols;
            var plan = BuildColumns(cols, s, colW);
            for (int ci = 0; ci < plan.Length; ci++)
            {
                float cx = area.X + ci * (colW + gap);
                DrawColumn(g, plan[ci], cx, y, colW, bodyH, gap, s, h);
            }
        }

        // ------------------------------------------------------- layout planning
        private enum P { Compute, Thermal, Cores, History, Throughput, Procs, System }

        private sealed class Slot
        {
            public P Panel;
            public float Height;     // resolved height
            public float Min;        // smallest useful height
            public float Max;        // beyond this, extra height stops helping
            public bool Flex;        // can absorb leftover space usefully
        }

        /// <summary>Assign panels to columns. Fixed groupings rather than automatic
        /// balancing, so related panels stay together and the layout is predictable
        /// at each breakpoint. Every column gets at least one flexible panel, which
        /// is what prevents dead space at the bottom.</summary>
        private Slot[][] BuildColumns(int cols, Snapshot s, float colW)
        {
            Func<P, Slot> mk = delegate(P p)
            {
                var sl = new Slot();
                sl.Panel = p;
                switch (p)
                {
                    case P.Compute: sl.Height = ComputeHeight(s); sl.Min = sl.Height; break;
                    case P.Thermal: sl.Height = ThermalHeight(s); sl.Min = sl.Height; break;
                    case P.Throughput:
                        sl.Height = 100f * _scale; sl.Min = 92f * _scale;
                        sl.Max = 260f * _scale; sl.Flex = true; break;
                    case P.System: sl.Height = SystemHeight(s); sl.Min = sl.Height; break;
                    case P.Cores:
                        // The REAL column width, not a 520px guess. With the
                        // guess the height was reserved for 2 cores per row (8
                        // rows) while DrawCores laid them out 4 per row at the
                        // actual width (4 rows), so half the panel was blank --
                        // and that blank was space the flexible THROUGHPUT panel
                        // below could have used.
                        // Physical inner width, matching what DrawCores passes:
                        // Render.Panel insets by 12*scale on each side, and
                        // CoresPerRow measures against a 104*scale cell, so both
                        // sides of this comparison have to be device pixels.
                        sl.Height = CoresHeight(s, colW - 24f * _scale);
                        sl.Min = sl.Height; break;
                    // Charts get better with height (more plots); a process list gets
                    // better with height (more rows). Both are marked flexible.
                    // Flexible, but bounded: past a point a taller chart just adds
                    // empty air above the trace, and a process list cannot show more
                    // rows than the collector reports.
                    case P.History:
                        sl.Height = 170f * _scale; sl.Min = 130f * _scale;
                        sl.Max = 560f * _scale; sl.Flex = true; break;
                    case P.Procs:
                        sl.Height = 120f * _scale; sl.Min = 70f * _scale;
                        sl.Max = (s.Procs.Count + 1) * 16f * _scale + PanelChrome();
                        sl.Flex = true; break;
                }
                return sl;
            };

            if (cols >= 3)
            {
                // Each column finishes with a flexible panel: charts, a process list
                // and the throughput plots all improve with height, so the columns
                // fill to the bottom with content rather than blank space.
                return new Slot[][] {
                    new Slot[] { mk(P.Compute), mk(P.History) },
                    new Slot[] { mk(P.Thermal), mk(P.Procs) },
                    new Slot[] { mk(P.Cores), mk(P.System), mk(P.Throughput) },
                };
            }
            if (cols == 2)
            {
                return new Slot[][] {
                    new Slot[] { mk(P.Compute), mk(P.Cores), mk(P.History), mk(P.Procs) },
                    new Slot[] { mk(P.Thermal), mk(P.Throughput), mk(P.System) },
                };
            }
            return new Slot[][] {
                new Slot[] { mk(P.Compute), mk(P.Thermal), mk(P.History),
                             mk(P.Throughput), mk(P.System), mk(P.Procs) },
            };
        }

        /// <summary>Resolve one column's heights against the space available, then
        /// draw it. Panels that cannot reach their minimum are dropped rather than
        /// rendered as unreadable slivers.</summary>
        /// <summary>Total height a set of slots occupies, gaps included.</summary>
        private static float SumHeights(System.Collections.Generic.List<Slot> kept, float gap)
        {
            float t = 0;
            for (int i = 0; i < kept.Count; i++) t += kept[i].Height;
            return t + gap * (kept.Count - 1);
        }

        private void DrawColumn(Graphics g, Slot[] slots, float x, float y, float w,
                                float availH, float gap, Snapshot s, History h)
        {
            // Keep only what fits at minimum size, in priority order.
            var kept = new System.Collections.Generic.List<Slot>();
            float used = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                float need = slots[i].Min + (kept.Count > 0 ? gap : 0);
                if (used + need > availH) break;
                kept.Add(slots[i]);
                used += need;
            }
            if (kept.Count == 0) return;

            // Start everyone at their preferred height, clamped to what is left.
            float total = 0;
            for (int i = 0; i < kept.Count; i++)
            {
                kept[i].Height = Math.Max(kept[i].Min, kept[i].Height);
                total += kept[i].Height;
            }
            total += gap * (kept.Count - 1);

            if (total > availH)
            {
                // Over budget: shrink the flexible ones first, they degrade gracefully.
                float excess = total - availH;
                for (int i = kept.Count - 1; i >= 0 && excess > 0; i--)
                {
                    if (!kept[i].Flex) continue;
                    float give = Math.Min(excess, kept[i].Height - kept[i].Min);
                    kept[i].Height -= give;
                    excess -= give;
                }
                // Still over: trim the last panel, which is the least important here.
                if (excess > 0) kept[kept.Count - 1].Height -= excess;
            }
            else if (total < availH)
            {
                // Under budget: hand the surplus to the flexible panels so the column
                // reaches the bottom edge with content rather than blank space.
                float spare = availH - total;
                int flexCount = 0;
                for (int i = 0; i < kept.Count; i++) if (kept[i].Flex) flexCount++;
                if (flexCount > 0)
                {
                    float each = spare / flexCount;
                    for (int i = 0; i < kept.Count; i++)
                    {
                        if (!kept[i].Flex) continue;
                        float want = kept[i].Height + each;
                        kept[i].Height = kept[i].Max > 0 ? Math.Min(want, kept[i].Max) : want;
                    }
                }
                // Anything still spare goes to the LAST flexible panel, which is
                // the one whose content actually scales with height.
                //
                // It emphatically does not get spread across every panel: doing
                // that made each fixed-content box taller than the rows inside it,
                // so instead of one gap at the bottom of the column there was a
                // band of dead space inside COMPUTE, THERMAL, PER-CORE and SYSTEM
                // all at once. A panel that cannot use extra height should not be
                // given any.
                float left = availH - SumHeights(kept, gap);
                if (left > 1f)
                {
                    for (int i = kept.Count - 1; i >= 0; i--)
                    {
                        if (!kept[i].Flex) continue;
                        kept[i].Height += left;
                        break;
                    }
                }
            }

            float cy = y;
            for (int i = 0; i < kept.Count; i++)
            {
                var r = new RectangleF(x, cy, w, kept[i].Height);
                if (!r.IntersectsWith(_clip)) { cy += kept[i].Height + gap; continue; }
                PanelProf.Begin();
                switch (kept[i].Panel)
                {
                    case P.Compute: DrawCompute(g, r, s); break;
                    case P.Thermal: DrawThermal(g, r, s); break;
                    case P.History: DrawHistory(g, r, s, h); break;
                    case P.Throughput: DrawIo(g, r, s, h); break;
                    case P.Procs: DrawProcs(g, r, s); break;
                    case P.System: DrawSystem(g, r, s); break;
                    case P.Cores: DrawCores(g, r, s); break;
                }
                PanelProf.Mark((int)kept[i].Panel);
                cy += kept[i].Height + gap;
            }
        }

        // Chrome each Panel() consumes: title chip band plus bottom padding.
        private float PanelChrome() { return 43f * _scale; }

        // Guards against the final row being rejected by a sub-pixel margin.
        private float RowSlack() { return 5f * _scale; }

        /// <summary>Exact height COMPUTE needs. The row count changes at runtime: the
        /// commit row only appears when the collector reports it, and the dGPU
        /// contributes two rows when awake versus one when parked.</summary>
        private float ComputeHeight(Snapshot s)
        {
            float rowH = 20f * _scale;
            float rows = 2;                                    // CPU, RAM
            if (s.CommitTotalGb.HasValue) rows += 1;
            rows += 0.5f;                                      // group separator
            rows += s.IgpuDisabled ? 1 : 2;                    // iGPU (+ VRAM)
            rows += s.DgpuActive ? 2 : 1;                      // dGPU (+ dVRAM)
            return rows * rowH + PanelChrome() + RowSlack();
        }

        /// <summary>Exact height THERMAL needs. The zone count is whatever the
        /// firmware exposes, and the fan rows must never be what gets squeezed out —
        /// they are the panel's most actionable content.</summary>
        private float ThermalHeight(Snapshot s)
        {
            float rowH = 22f * _scale;
            float rows = 0;
            if (s.CpuTemp.HasValue) rows += 1.7f;              // value + source label
            int cpuZone = s.CpuTempSource == "ec-zone4" ? 4 : -1;
            foreach (ZoneReading z in s.Zones) if (z.Id != cpuZone) rows += 1;
            if (s.SsdTemp.HasValue) rows += 1;
            if (s.RamDimmTemp.HasValue) rows += 1;
            if (s.DgpuActive && s.DgpuHotspot.HasValue) rows += 1;
            rows += 0.4f;                                      // gap before fans
            rows += s.Fans.Count > 0 ? s.Fans.Count : 1;
            return rows * rowH + PanelChrome() + RowSlack();
        }

        /// <summary>"8 cores · 16 threads", or just the thread count until the
        /// inventory (which carries the physical count) has arrived.</summary>
        private static string CoreThreadText(Snapshot s)
        {
            int t = s.CpuCores.Length;
            if (s.CpuPhysCores > 0 && s.CpuPhysCores != t)
                return s.CpuPhysCores.ToString(CultureInfo.InvariantCulture) + " cores · "
                     + t.ToString(CultureInfo.InvariantCulture) + " threads";
            return t.ToString(CultureInfo.InvariantCulture) + " threads";
        }

        /// <summary>Exact height the PER-THREAD grid needs for the given width.</summary>
        private float CoresHeight(Snapshot s, float width)
        {
            if (s.CpuCores.Length == 0) return 0;
            int perRow = CoresPerRow(width, s.CpuCores.Length);
            int rows = (int)Math.Ceiling(s.CpuCores.Length / (double)perRow);
            return rows * 26f * _scale + PanelChrome() + RowSlack();
        }

        private int CoresPerRow(float width) { return CoresPerRow(width, 16); }

        /// <summary>How many cores to place per row.
        ///
        /// Prefers a count that divides the core total, so the grid comes out even
        /// rather than leaving a single orphan on the last row -- 16 cores at three
        /// per row gave five rows plus a lone core 16.</summary>
        private int CoresPerRow(float width, int coreCount)
        {
            // 104 logical px per cell is what allows four across a third-width
            // column. Wider than that and the divisor search falls back to two per
            // row, which doubles the panel's height and squeezed THROUGHPUT out of
            // the column entirely.
            float cell = 104f * _scale;
            int maxFit = (int)Math.Floor(width / cell);
            if (maxFit < 1) maxFit = 1;
            if (coreCount > 0)
            {
                int[] prefer = new int[] { 4, 3, 2 };
                for (int i = 0; i < prefer.Length; i++)
                {
                    if (prefer[i] <= maxFit && coreCount % prefer[i] == 0) return prefer[i];
                }
            }
            return Math.Min(maxFit, 4);
        }

        /// <summary>Every logical processor as its own bar.
        ///
        /// The aggregate CPU figure hides the thing people actually want to know:
        /// whether a load is one pegged thread (single-thread bound) or spread
        /// across all sixteen (properly parallel). This only appears when the window
        /// is wide enough to show it at a readable size.</summary>
        private void DrawCores(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            // Each bar is a THREAD (logical processor), not a core: the Ryzen AI
            // 7 350 is 8 cores with SMT, so Windows schedules on 16. Labelled
            // that way, with the core count beside it, so 16 bars are not read
            // as 16 cores.
            RectangleF in_ = Render.Panel(g, r, "PER-THREAD", Palette.Cyan, _fChip, S, false);
            Render.TextRight(g, CoreThreadText(s), _fTiny, Palette.Faint, r.Right - 12f * S, r.Y + 9f * S);
            if (in_.Height <= 0) return;
            if (s.CpuCores.Length == 0)
            {
                Render.Text(g, "no per-core data", _fTiny, Palette.Dim, in_.X, in_.Y);
                return;
            }

            int perRow = CoresPerRow(in_.Width, s.CpuCores.Length);
            float cellW = in_.Width / perRow;
            float rowH = 26f * S;
            float labelW = 30f * S;
            float valueW = 40f * S;
            float barW = cellW - labelW - valueW - 10f * S;

            for (int i = 0; i < s.CpuCores.Length; i++)
            {
                int col = i % perRow, row = i / perRow;
                float x = in_.X + col * cellW;
                float yy = in_.Y + row * rowH;
                if (yy + rowH > in_.Bottom + 2f * S) break;

                double v = s.CpuCores[i];
                Render.Text(g, (i + 1).ToString(CultureInfo.InvariantCulture),
                            _fTiny, Palette.Dim, x, yy);
                var bar = new RectangleF(x + labelW, yy + 3f * S, Math.Max(10f, barW), 11f * S);
                Render.SegmentBar(g, bar, v, Palette.Load, S);
                Render.TextRight(g, Math.Round(v).ToString("F0", CultureInfo.InvariantCulture) + "%",
                                 _fTiny, Palette.Load(v), bar.Right + valueW, yy);
            }
        }

        /// <summary>Exact height TOP PROCESSES needs for the rows the collector
        /// actually reported. Padding beyond that would be blank.</summary>
        private float ProcsHeight(Snapshot s)
        {
            float rowH = 18f * _scale;
            int rows = s.Procs.Count > 0 ? s.Procs.Count : 3;
            return rows * rowH + PanelChrome() + RowSlack();
        }

        /// <summary>Exact height SYSTEM needs: volumes, four hardware rows, and one
        /// row per driver the inventory reported.</summary>
        private float SystemHeight(Snapshot s)
        {
            float rowH = 18f * _scale;
            float rows = s.Disks.Count + 4 + s.Drivers.Count + 0.5f;
            return rows * rowH + PanelChrome() + RowSlack();
        }

        private void DrawHeader(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            // BoardModel is the marketing name ("Legion 5 15AKP10"), so it stands
            // on its own -- prefixing "LEGION 5" would say it twice.
            string title = string.IsNullOrEmpty(s.BoardModel) || s.BoardModel == "N/A"
                ? "LEGION VITALS"
                : s.BoardModel.ToUpperInvariant();

            var chip = new RectangleF(r.X, r.Y, 22f * S, r.Height - 2f * S);
            using (var b = new SolidBrush(Palette.Yellow))
                g.FillPolygon(b, new PointF[] {
                    new PointF(chip.X, chip.Y), new PointF(chip.Right, chip.Y),
                    new PointF(chip.Right, chip.Bottom - 6f * S), new PointF(chip.Right - 6f * S, chip.Bottom),
                    new PointF(chip.X, chip.Bottom) });
            // The same heartbeat that forms the app icon, drawn rather than set
            // as a glyph: the old "⚡" depended on the shell's emoji font and
            // rendered at a different weight and baseline from machine to
            // machine. A polyline is identical everywhere and scales with DPI.
            DrawPulseMark(g, chip);

            float x = chip.Right + 8f * S;
            SizeF ts = g.MeasureString(title, _fBig);
            _title = title;
            _titleRect = new RectangleF(x - 6f * S, r.Y - 2f * S, ts.Width + 12f * S, ts.Height + 2f * S);
            DrawTitle(g);
            x += ts.Width + 14f * S;

            // Provenance badges: which sensor sources are actually live. Without
            // these the temperature on screen is an unlabelled number.
            x = Badge(g, x, r.Y + 4f * S, "EC", s.HelperAvailable);
            x = Badge(g, x, r.Y + 4f * S, "FANS", s.Fans.Count > 0);
            SizeF ls = g.MeasureString("LIVE", _fTiny);
            _liveRect = new RectangleF(x, r.Y + 2f * S, 14f * S + ls.Width + 4f * S, ls.Height + 4f * S);
            DrawLive(g);

            Render.TextRight(g, "UPTIME " + Render.Uptime(s.UptimeSec), _fSmall, Palette.Dim,
                             r.Right, r.Y + 4f * S);
        }

        private float Badge(Graphics g, float x, float y, string label, bool on)
        {
            float S = _scale;
            Color c = on ? Palette.Green : Palette.Faint;
            string txt = "[" + label + (on ? " ONLINE]" : " OFFLINE]");
            SizeF sz = g.MeasureString(txt, _fTiny);
            Render.Text(g, txt, _fTiny, c, x, y);
            return x + sz.Width + 8f * S;
        }

        // ---------------------------------------------------------- hero cards
        private void DrawCpuCard(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "CPU", Palette.Cyan, _fChip, S, true);
            Color c = Palette.Temp(s.CpuTemp);

            // Footer rows are reserved from the bottom first, so the headline band
            // can never grow into them. An earlier version positioned everything
            // from the top with fixed offsets and the model name landed on top of
            // the numeral.
            float stripH = 9f * S;
            float lineH = 15f * S;
            float footerY = in_.Bottom - stripH - lineH - 2f * S;

            string big = s.CpuTemp.HasValue
                ? Math.Round(_hero.Get(V.CpuTemp)).ToString("F0", CultureInfo.InvariantCulture)
                : "—";
            float bw = Render.BigValue(g, big, "°C", _fHuge, _fBody, c, in_.X, in_.Y);

            float tx = in_.X + bw + 18f * S;
            Render.Text(g, s.TempSourceLabel(), _fTiny, Palette.Faint, tx, in_.Y + 2f * S);
            Render.Text(g, Render.Opt(s.CpuLoad, 0, "% load"), _fSmall,
                        Palette.Load(s.CpuLoad), tx, in_.Y + 2f * S + lineH);
            string clk = s.CpuClockMhz.HasValue
                ? (s.CpuClockMhz.Value / 1000.0).ToString("F2", CultureInfo.InvariantCulture) + " GHz"
                : CoreThreadText(s);
            string pw = s.CpuPackageW.HasValue ? "  " + Render.Opt(s.CpuPackageW, 1, " W") : "";
            Render.Text(g, clk + pw, _fTiny, Palette.Amber, tx, in_.Y + 2f * S + lineH * 2);

            Render.Text(g, s.CpuModel ?? "", _fTiny, Palette.Dim, in_.X, footerY);
            // Per-core strip: shows whether load is one pegged thread or spread out.
            Render.CoreStrip(g, new RectangleF(in_.X, in_.Bottom - stripH, in_.Width, stripH),
                             s.CpuCores, S);
        }

        private void DrawCoolingCard(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "COOLING", Palette.Amber, _fChip, S, true);
            double? rpm = s.Fans.Count > 0 ? (double?)s.Fans[0].Rpm : null;
            Color c = Palette.Fan(rpm, s.FanMax);

            float barH = 8f * S;
            float lineH = 15f * S;
            float footerY = in_.Bottom - barH - lineH - 2f * S;

            string big = rpm.HasValue
                ? Math.Round(_hero.Get(V.Fan1)).ToString("F0", CultureInfo.InvariantCulture)
                : "—";
            float bw = Render.BigValue(g, big, "", _fHuge, _fBody, c, in_.X, in_.Y);

            float tx = in_.X + bw + 18f * S;
            Render.Text(g, rpm.HasValue ? "RPM" : "no fan data", _fTiny, Palette.Faint, tx, in_.Y + 2f * S);
            Render.Text(g, s.PowerMode, _fSmall, ModeColor(s.PowerMode), tx, in_.Y + 2f * S + lineH);
            if (s.Fans.Count > 1)
                Render.Text(g, "fan 2  " + s.Fans[1].Rpm.ToString("F0", CultureInfo.InvariantCulture),
                            _fTiny, Palette.Fan(s.Fans[1].Rpm, s.FanMax), tx, in_.Y + 2f * S + lineH * 2);

            Render.Text(g, "max " + s.FanMax.ToString("F0", CultureInfo.InvariantCulture) + " rpm",
                        _fTiny, Palette.Dim, in_.X, footerY);
            // Scaled against the firmware's own ceiling rather than an assumed max.
            double? fanPct = rpm.HasValue ? (double?)(_hero.Get(V.Fan1) / s.FanMax * 100.0) : null;
            float fanBarW = Math.Min(in_.Width, 320f * S);
            double fmax = s.FanMax;
            Render.SegmentBar(g, new RectangleF(in_.X, in_.Bottom - barH, fanBarW, barH), fanPct,
                              delegate(double? v) { return Palette.Fan(
                                  v.HasValue ? (double?)(v.Value / 100.0 * fmax) : null, fmax); }, S);
        }

        private static Color ModeColor(string mode)
        {
            if (mode == "QUIET") return Palette.Green;
            if (mode == "BALANCED") return Palette.Cyan;
            if (mode == "PERFORMANCE") return Palette.Red;
            return Palette.Dim;
        }

        private void DrawBatteryCard(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "BATTERY", Palette.Green, _fChip, S, true);
            Color c = Palette.Battery(s.BattPct);

            float barH = 8f * S;
            float lineH = 15f * S;
            float footerY = in_.Bottom - barH - lineH - 2f * S;

            string big = s.BattPct.HasValue
                ? Math.Round(_hero.Get(V.Batt)).ToString("F0", CultureInfo.InvariantCulture)
                : "—";
            float bw = Render.BigValue(g, big, "%", _fHuge, _fBody, c, in_.X, in_.Y);

            string state = s.BattCharging ? "CHARGING"
                         : s.BattDischarging ? "ON BATTERY"
                         : s.BattAcOnline ? "PLUGGED IN" : "—";
            Color sc = s.BattCharging ? Palette.Green
                     : s.BattDischarging ? Palette.Amber
                     : s.BattAcOnline ? Palette.Cyan : Palette.Dim;

            float tx = in_.X + bw + 18f * S;
            Render.Text(g, state, _fTiny, sc, tx, in_.Y + 2f * S);
            double flow = s.BattFlowW.HasValue ? Math.Abs(s.BattFlowW.Value) : 0;
            string arrow = s.BattCharging ? "▲" : s.BattDischarging ? "▼" : "◆";
            Render.Text(g, arrow + " " + flow.ToString("F1", CultureInfo.InvariantCulture) + " W",
                        _fSmall, sc, tx, in_.Y + 2f * S + lineH);
            if (s.BattCycles.HasValue)
                Render.Text(g, s.BattCycles.Value + " cycles", _fTiny, Palette.Dim,
                            tx, in_.Y + 2f * S + lineH * 2);

            Render.Text(g, "health " + Render.Opt(s.BattHealthPct, 0, "%"), _fTiny,
                        Palette.Health(s.BattHealthPct), in_.X, footerY);
            float battBarW = Math.Min(in_.Width, 320f * S);
            Render.SegmentBar(g, new RectangleF(in_.X, in_.Bottom - barH, battBarW, barH),
                              _hero.Get(V.Batt), Palette.Battery, S);
        }

        private void DrawGpuCard(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "GPU", Palette.Magenta, _fChip, S, true);

            // Headline whichever GPU is doing work: the RTX when awake, else the
            // Radeon that is actually driving the display.
            bool dgpu = s.DgpuActive;
            double? load = dgpu ? s.DgpuUtil : (s.IgpuDisabled ? null : s.IgpuLoad);
            double eased = dgpu ? _hero.Get(V.DgpuLoad) : _hero.Get(V.IgpuLoad);
            Color c = Palette.Load(load);

            float lineH = 15f * S;
            float footerY = in_.Bottom - lineH * 2 - 2f * S;

            string big = load.HasValue
                ? Math.Round(eased).ToString("F0", CultureInfo.InvariantCulture) : "—";
            float bw = Render.BigValue(g, big, "%", _fHuge, _fBody, c, in_.X, in_.Y);

            float tx = in_.X + bw + 18f * S;
            Render.Text(g, dgpu ? "dGPU load" : (s.IgpuDisabled ? "iGPU disabled" : "iGPU load"),
                        _fTiny, Palette.Faint, tx, in_.Y + 2f * S);
            if (dgpu)
            {
                Render.Text(g, Render.Opt(s.DgpuTemp, 0, "°C") + "  " + Render.Opt(s.DgpuPowerW, 0, "W"),
                            _fSmall, Palette.Temp(s.DgpuTemp), tx, in_.Y + 2f * S + lineH);
                Render.Text(g, Render.Mib(s.DgpuVramUsed) + " / " + Render.Mib(s.DgpuVramTotal),
                            _fTiny, Palette.Dim, tx, in_.Y + 2f * S + lineH * 2);
            }
            else
            {
                // iGPU power and clock come only from LHM, so this reads "parked"
                // rather than a confident zero when it is not running.
                string pw = (s.IgpuPowerW.HasValue && s.IgpuClockMhz.HasValue)
                    ? s.IgpuPowerW.Value.ToString("F1", CultureInfo.InvariantCulture) + " W   "
                      + (s.IgpuClockMhz.Value / 1000.0).ToString("F2", CultureInfo.InvariantCulture) + " GHz"
                    : "dGPU parked";
                Render.Text(g, pw, _fSmall, Palette.Amber, tx, in_.Y + 2f * S + lineH);
                Render.Text(g, Render.Mib(s.IgpuVramUsed) + " / " + Render.Mib(s.IgpuVramTotal),
                            _fTiny, Palette.Dim, tx, in_.Y + 2f * S + lineH * 2);
            }

            Render.Text(g, s.GpuMode, _fTiny, Palette.Magenta, in_.X, footerY);
            Render.Text(g, s.DgpuName ?? "", _fTiny, Palette.Dim, in_.X, footerY + lineH);
        }

        // ------------------------------------------------------------- panels
        private void DrawCompute(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "COMPUTE", Palette.Cyan, _fChip, S, false);
            float rowH = 18f * S;
            float y = in_.Y;
            float labelW = 62f * S;
            float valueW = 96f * S;
            float barW = in_.Width - labelW - valueW;

            GaugeRow(g, in_.X, y, labelW, barW, valueW, "CPU", _ease.Get(V.CpuLoad),
                     s.CpuLoad, Palette.Load, Render.Opt(s.CpuLoad, 0, "%"));
            y += rowH;
            GaugeRow(g, in_.X, y, labelW, barW, valueW, "RAM", _ease.Get(V.Ram),
                     s.RamPct, Palette.Memory,
                     s.RamUsedGb.HasValue
                        ? s.RamUsedGb.Value.ToString("F1", CultureInfo.InvariantCulture) + "/"
                          + Render.Opt(s.RamTotalGb, 0, "G")
                        : "—");
            y += rowH;
            double? commit = Pct(s.CommitUsedGb, s.CommitTotalGb);
            GaugeRow(g, in_.X, y, labelW, barW, valueW, "COMMIT", _ease.Get(V.Commit),
                     commit, Palette.Memory,
                     s.CommitUsedGb.HasValue
                        ? s.CommitUsedGb.Value.ToString("F1", CultureInfo.InvariantCulture) + "/"
                          + Render.Opt(s.CommitTotalGb, 0, "G")
                        : "—");
            y += rowH * 1.5f;

            if (s.IgpuDisabled)
            {
                GaugeRow(g, in_.X, y, labelW, barW, valueW, "iGPU", 0, null, Palette.Load, "DISABLED");
                y += rowH;
            }
            else
            {
                GaugeRow(g, in_.X, y, labelW, barW, valueW, "iGPU", _ease.Get(V.IgpuLoad),
                         s.IgpuLoad, Palette.Load, Render.Opt(s.IgpuLoad, 0, "%"));
                y += rowH;
                double? vram = Pct(s.IgpuVramUsed, s.IgpuVramTotal);
                GaugeRow(g, in_.X, y, labelW, barW, valueW, "VRAM", _ease.Get(V.IgpuVram),
                         vram, Palette.Load,
                         Render.Mib(s.IgpuVramUsed) + "/" + Render.Mib(s.IgpuVramTotal));
                y += rowH;
            }

            if (s.DgpuActive)
            {
                GaugeRow(g, in_.X, y, labelW, barW, valueW, "dGPU", _ease.Get(V.DgpuLoad),
                         s.DgpuUtil, Palette.Load, Render.Opt(s.DgpuUtil, 0, "%"));
                y += rowH;
                double? dv = Pct(s.DgpuVramUsed, s.DgpuVramTotal);
                GaugeRow(g, in_.X, y, labelW, barW, valueW, "dVRAM", _ease.Get(V.DgpuVram),
                         dv, Palette.Load,
                         Render.Mib(s.DgpuVramUsed) + "/" + Render.Mib(s.DgpuVramTotal));
            }
            else
            {
                GaugeRow(g, in_.X, y, labelW, barW, valueW, "dGPU", 0, null, Palette.Load, "PARKED");
            }
        }

        private void GaugeRow(Graphics g, float x, float y, float labelW, float barW,
                              float valueW, string label, double eased, double? actual,
                              Func<double?, Color> scale, string value)
        {
            float S = _scale;
            Render.Text(g, label, _fTiny, Palette.Dim, x, y);
            var bar = new RectangleF(x + labelW, y + 3f * S, barW, 10f * S);
            Render.SegmentBar(g, bar, actual.HasValue ? (double?)eased : null, scale, S);
            Render.TextRight(g, value, _fTiny, scale(actual), bar.Right + valueW, y);
        }

        private void DrawThermal(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "THERMAL", Palette.Orange, _fChip, S, false);
            float rowH = 20f * S;
            float y = in_.Y;
            float labelW = 70f * S;
            float valueW = 62f * S;
            float barW = in_.Width - labelW - valueW;

            if (s.CpuTemp.HasValue)
            {
                TempRow(g, in_.X, y, labelW, barW, valueW, "CPU", _ease.Get(V.CpuTempBar), s.CpuTemp);
                Render.Text(g, s.TempSourceLabel(), _fTiny, Palette.Faint, in_.X + labelW, y + rowH * 0.6f);
                y += rowH * 1.6f;
            }

            // Remaining EC zones, skipping the one already shown as the CPU. Labelled
            // by number: measurement identified which zone tracks the CPU, but not
            // where the rest physically sit, and inventing names is how an earlier
            // build ended up reporting the wrong sensor.
            int cpuZone = s.CpuTempSource == "ec-zone4" ? 4 : -1;
            foreach (ZoneReading z in s.Zones)
            {
                if (z.Id == cpuZone) continue;
                if (y + rowH > in_.Bottom) break;
                TempRow(g, in_.X, y, labelW, barW, valueW, "ZONE " + z.Id, TempPct(z.C) ?? 0, z.C);
                y += rowH;
            }
            if (s.SsdTemp.HasValue && y + rowH <= in_.Bottom)
            {
                TempRow(g, in_.X, y, labelW, barW, valueW, "SSD", _ease.Get(V.SsdTemp), s.SsdTemp);
                y += rowH;
            }
            if (s.RamDimmTemp.HasValue && y + rowH <= in_.Bottom)
            {
                TempRow(g, in_.X, y, labelW, barW, valueW, "RAM", _ease.Get(V.RamTemp), s.RamDimmTemp);
                y += rowH;
            }
            if (s.DgpuActive && s.DgpuHotspot.HasValue && y + rowH <= in_.Bottom)
            {
                TempRow(g, in_.X, y, labelW, barW, valueW, "dGPU hot",
                        TempPct(s.DgpuHotspot) ?? 0, s.DgpuHotspot);
                y += rowH;
            }

            y += rowH * 0.4f;
            if (s.Fans.Count == 0)
            {
                Render.Text(g, s.HelperAvailable ? "fans: not reported by firmware"
                                                 : "fans: install the Lenovo helper",
                            _fTiny, Palette.Dim, in_.X, y);
            }
            else
            {
                for (int i = 0; i < s.Fans.Count; i++)
                {
                    if (y + rowH > in_.Bottom) break;
                    FanReading f = s.Fans[i];
                    double eased = i == 0 ? _ease.Get(V.Fan1) : _ease.Get(V.Fan2);
                    Color c = Palette.Fan(f.Rpm, s.FanMax);
                    Render.Text(g, "FAN " + (i + 1), _fTiny, Palette.Dim, in_.X, y);
                    var fbar = new RectangleF(in_.X + labelW, y + 3f * S, barW, 10f * S);
                    double fanMaxLocal = s.FanMax;
                    Render.SegmentBar(g, fbar, eased / fanMaxLocal * 100.0,
                                      delegate(double? v) { return Palette.Fan(
                                          v.HasValue ? (double?)(v.Value / 100.0 * fanMaxLocal) : null,
                                          fanMaxLocal); }, S);
                    Render.TextRight(g, f.Rpm.ToString("F0", CultureInfo.InvariantCulture) + " rpm",
                                     _fTiny, c, fbar.Right + valueW, y);
                    y += rowH;
                }
            }
        }

        private void TempRow(Graphics g, float x, float y, float labelW, float barW,
                             float valueW, string label, double easedPct, double? actual)
        {
            float S = _scale;
            Color c = Palette.Temp(actual);
            Render.Text(g, label, _fTiny, Palette.Dim, x, y);
            var bar = new RectangleF(x + labelW, y + 3f * S, barW, 10f * S);
            Render.SegmentBar(g, bar, easedPct, Palette.Temp, S);
            Render.TextRight(g, Render.Opt(actual, 1, "°C"), _fTiny, c, bar.Right + valueW, y);
        }

        /// <summary>Stacked filled area charts. The number of plots follows the
        /// available height rather than being fixed: at dashboard size two is right,
        /// and on a tall or fullscreen window the surplus becomes extra metrics
        /// instead of one chart with 400px of empty air above the trace.</summary>
        private void DrawHistory(Graphics g, RectangleF r, Snapshot s, History h)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "HISTORY", Palette.Violet, _fChip, S, false);
            if (in_.Height < 30f * S) return;
            int n = Math.Max(2, (int)in_.Width);

            // Each plot needs a label row plus enough body to read a shape.
            float minPlot = 62f * S;
            int plots = (int)Math.Floor(in_.Height / minPlot);
            if (plots < 1) plots = 1;
            if (plots > 4) plots = 4;

            float ch = in_.Height / plots;
            float y = in_.Y;

            // Ordered by how often they matter, so a short panel keeps the useful two.
            for (int i = 0; i < plots; i++)
            {
                string label;
                double[] data;
                double lo = 0, hi = 100;
                Color col;
                bool auto = false;

                if (i == 0)
                {
                    label = "CPU LOAD  " + Render.Opt(s.CpuLoad, 0, "%");
                    data = h.CpuLoad.Recent(n); col = Palette.Cyan;
                }
                else if (i == 1)
                {
                    label = "CPU TEMP  " + Render.Opt(s.CpuTemp, 0, "°C");
                    data = h.CpuTemp.Recent(n); col = Palette.Orange; auto = true;
                }
                else if (i == 2)
                {
                    label = "MEMORY  " + Render.Opt(s.RamPct, 0, "%");
                    data = h.Ram.Recent(n); col = Palette.Violet;
                }
                else
                {
                    bool dg = s.DgpuActive;
                    label = (dg ? "dGPU LOAD  " : "iGPU LOAD  ")
                          + Render.Opt(dg ? s.DgpuUtil : s.IgpuLoad, 0, "%");
                    data = dg ? h.CpuLoad.Recent(0) : h.IgpuLoad.Recent(n);
                    if (dg) data = h.IgpuLoad.Recent(n);
                    col = Palette.Magenta;
                }

                if (auto && data.Length > 0)
                {
                    double mn = double.MaxValue, mx = double.MinValue;
                    for (int k = 0; k < data.Length; k++)
                    {
                        if (data[k] < mn) mn = data[k];
                        if (data[k] > mx) mx = data[k];
                    }
                    // Auto-ranged: an idle laptop lives in a ten-degree band, so a
                    // fixed 30-100 axis would draw every reading as the same flat line.
                    double padR = Math.Max(2.0, (mx - mn) * 0.25);
                    lo = Math.Max(0, mn - padR);
                    hi = mx + padR;
                    label += "   [" + lo.ToString("F0", CultureInfo.InvariantCulture)
                           + "–" + hi.ToString("F0", CultureInfo.InvariantCulture) + "]";
                }

                Render.Text(g, label, _fTiny, Palette.Dim, in_.X, y);
                Render.AreaChart(g, new RectangleF(in_.X, y + 14f * S, in_.Width, ch - 18f * S),
                                 data, lo, hi, col, S);
                y += ch;
            }
        }

        private void DrawIo(Graphics g, RectangleF r, Snapshot s, History h)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "THROUGHPUT", Palette.Teal, _fChip, S, false);
            float labelW = 54f * S;
            float valueW = 82f * S;
            float sparkW = in_.Width - labelW - valueW;

            // Grow the three plots to fill whatever height this panel was given
            // instead of drawing them at a fixed 17px and leaving the rest blank.
            // This is the panel that absorbs its column's surplus, so it is the one
            // that has to be able to use it -- a taller trace here is genuinely
            // more readable, which is why it was marked flexible in the first place.
            float footerH = 20f * S;
            float rowH = Math.Max(17f * S, (in_.Height - footerH) / 3f);
            float plotH = Math.Max(12f * S, rowH - 5f * S);
            float y = in_.Y;

            IoRow(g, in_.X, y, labelW, sparkW, valueW, "NET ▼", h.NetRx, s.NetRx, Palette.Teal, plotH);
            y += rowH;
            IoRow(g, in_.X, y, labelW, sparkW, valueW, "NET ▲", h.NetTx, s.NetTx, Palette.Blue, plotH);
            y += rowH;
            double? rw = (s.DiskRead ?? 0) + (s.DiskWrite ?? 0);
            IoRow(g, in_.X, y, labelW, sparkW, valueW, "DISK", h.DiskRw, rw, Palette.Violet, plotH);
            y += rowH;
            Render.Text(g, "active " + Render.Opt(s.DiskActive, 0, "%") + "    SSD "
                        + Render.Opt(s.SsdTemp, 0, "°C"),
                        _fTiny, Palette.Dim, in_.X, y);
        }

        private void IoRow(Graphics g, float x, float y, float labelW, float sparkW,
                           float valueW, string label, Series series, double? now, Color c,
                           float plotH)
        {
            float S = _scale;
            Render.Text(g, label, _fTiny, Palette.Dim, x, y);
            var rect = new RectangleF(x + labelW, y + 2f * S, sparkW, plotH);
            double[] vals = series.Recent(Math.Max(2, (int)sparkW));
            // Log scale: these rates span three or four orders of magnitude, and a
            // linear axis against the window peak flattens ordinary traffic into a
            // dead line.
            double peak = 0;
            for (int i = 0; i < vals.Length; i++) if (vals[i] > peak) peak = vals[i];
            var logged = new double[vals.Length];
            double denom = Math.Log(1 + peak);
            for (int i = 0; i < vals.Length; i++)
                logged[i] = denom <= 0 ? 0 : Math.Log(1 + Math.Max(0, vals[i])) / denom * 100.0;
            Render.AreaChart(g, rect, logged, 0, 100, c, S);
            Render.TextRight(g, Render.Rate(now), _fTiny, c, x + labelW + sparkW + valueW, y);
        }

        private void DrawProcs(Graphics g, RectangleF r, Snapshot s)
        {
            ProcsVisible = true;
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "TOP PROCESSES", Palette.Orange, _fChip, S, false);
            float rowH = 18f * S;
            float y = in_.Y;
            for (int i = 0; i < s.Procs.Count && y + rowH <= in_.Bottom; i++)
            {
                ProcReading p = s.Procs[i];
                Render.Text(g, p.Name ?? "?", _fTiny, Palette.Fg, in_.X, y);
                Render.TextRight(g, p.CpuPct.ToString("F1", CultureInfo.InvariantCulture) + "%",
                                 _fTiny, Palette.Load(p.CpuPct), in_.Right - 72f * S, y);
                Render.TextRight(g, p.MemMb.ToString("F0", CultureInfo.InvariantCulture) + "M",
                                 _fTiny, Palette.Violet, in_.Right, y);
                y += rowH;
            }
        }

        private void DrawSystem(Graphics g, RectangleF r, Snapshot s)
        {
            float S = _scale;
            RectangleF in_ = Render.Panel(g, r, "SYSTEM", Palette.Blue, _fChip, S, false);
            float rowH = 18f * S;
            float y = in_.Y;

            foreach (DiskReading d in s.Disks)
            {
                if (y + rowH > in_.Bottom) break;
                Render.Text(g, d.Drive ?? "?", _fTiny, Palette.Fg, in_.X, y);
                float dbW = Math.Min(in_.Width - 130f * S, 240f * S);
                var bar = new RectangleF(in_.X + 32f * S, y + 3f * S, dbW, 10f * S);
                Render.SegmentBar(g, bar, d.Pct, Palette.Disk, S);
                Render.TextRight(g, d.FreeGb.ToString("F0", CultureInfo.InvariantCulture) + "G free",
                                 _fTiny, Palette.Disk(d.Pct), bar.Right + 74f * S, y);
                y += rowH;
            }

            y += 4f * S;
            Kv(g, in_, ref y, rowH, "BIOS", s.BiosVersion);
            Kv(g, in_, ref y, rowH, "SSD", s.SsdModel);
            Kv(g, in_, ref y, rowH, "Host", s.Host);
            Kv(g, in_, ref y, rowH, "OS", s.OsName);
            foreach (var kv in s.Drivers)
            {
                if (y + rowH > in_.Bottom) break;
                Kv(g, in_, ref y, rowH, kv.Key, kv.Value);
            }
        }

        private void Kv(Graphics g, RectangleF in_, ref float y, float rowH, string k, string v)
        {
            if (y + rowH > in_.Bottom) return;
            Render.Text(g, k, _fTiny, Palette.Dim, in_.X, y);
            Render.Text(g, v ?? "—", _fTiny, Palette.Fg, in_.X + 76f * _scale, y);
            y += rowH;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
                DisposeFonts();
                DropChrome();
                if (_fx != null) { _fx.Stop(); _fx.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
}
