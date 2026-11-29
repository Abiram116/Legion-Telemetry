// Notification-area icon that renders the current CPU temperature as its image.
//
// The point is to be readable at a glance without opening anything: the number is
// drawn into the icon itself and coloured by the same severity scale as the
// dashboard, so a red tray icon means the same thing a red gauge does.
//
// Handle hygiene matters here more than anywhere else in the app. Bitmap.GetHicon
// allocates an unmanaged icon handle that the GC does not own; recreating the icon
// once a second and letting them accumulate leaks handles until the process
// eventually fails to create any more GDI objects. Every handle produced below is
// explicitly destroyed via DestroyIcon.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LegionApp
{
    internal sealed class Tray : IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        private readonly NotifyIcon _icon;
        private readonly ToolStripMenuItem _startupItem;
        private readonly ToolStripMenuItem _showItem;
        private readonly string _exePath;
        private readonly int _px;

        private Icon _current;
        private IntPtr _currentHandle = IntPtr.Zero;
        private int _lastShownTemp = int.MinValue;
        private int _lastArgb;
        private string _lastTooltip;

        // The icon is redrawn at most once per whole degree of change, but the
        // two fonts it needs never change, so they are built once here instead of
        // per redraw. Fonts are GDI+ handles, not plain objects: churning them is
        // both an allocation and a handle round-trip.
        private Font _fontBig, _fontSmall;

        public event Action ShowRequested;
        public event Action ExitRequested;

        public Tray(string exePath, Icon appIcon)
        {
            _exePath = exePath;
            // Tray icons are requested at the small-icon metric, which is 16px at
            // 100% scaling and larger on high-DPI displays. Rendering at the real
            // size avoids Windows bilinear-scaling our text into mush.
            _px = Math.Max(16, SystemInformation.SmallIconSize.Width);

            var menu = new ContextMenuStrip();
            // Themed to match the dashboard (see CyberMenuRenderer). The drop
            // shadow is a plain rectangle and would show around the cut corner.
            menu.Renderer = new CyberMenuRenderer();
            menu.DropShadowEnabled = false;
            menu.SizeChanged += delegate { ClipMenuCorner(); };

            var header = new ToolStripLabel("LEGION VITALS");
            header.Tag = CyberMenuRenderer.HeaderTag;
            menu.Items.Add(header);
            // The check margin is where ToolStripMenuItem.Checked draws its tick.
            // Turning the image margin off also removes it, so "Start with Windows"
            // looked permanently unchecked even when it was registered.
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = true;

            _showItem = new ToolStripMenuItem("Open dashboard");
            _showItem.Click += delegate { if (ShowRequested != null) ShowRequested(); };
            menu.Items.Add(_showItem);

            menu.Items.Add(new ToolStripSeparator());

            _startupItem = new ToolStripMenuItem("Start with Windows");
            _startupItem.Click += OnToggleStartup;
            menu.Items.Add(_startupItem);

            menu.Items.Add(new ToolStripSeparator());

            var exit = new ToolStripMenuItem("Exit");
            exit.Click += delegate { if (ExitRequested != null) ExitRequested(); };
            menu.Items.Add(exit);

            menu.Opening += delegate { RefreshStartupState(); ScaleMenuForDpi(); };
            _menu = menu;

            _icon = new NotifyIcon();
            _icon.Icon = appIcon;
            _icon.Text = "Legion Vitals";
            _icon.Visible = true;
            _icon.ContextMenuStrip = menu;
            _icon.DoubleClick += delegate { if (ShowRequested != null) ShowRequested(); };

            RefreshStartupState();
        }

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        private ContextMenuStrip _menu;
        private Font _menuFont;
        private float _menuFontScale = -1f;

        /// <summary>Resize the tray menu's font for the display it is opening on.
        ///
        /// Necessary because the app declares PerMonitorV2. That stops Windows
        /// bitmap-stretching the dashboard, which is what we wanted -- but it also
        /// means Windows no longer scales ANYTHING for us, and .NET Framework
        /// WinForms does not rescale ToolStrip fonts on a DPI change by itself.
        /// The result on a 150% laptop panel was a correctly-sized dashboard next
        /// to a tray menu rendered at 100%, i.e. tiny.
        ///
        /// GetDpiForWindow reports the DPI of the monitor the menu is actually
        /// appearing on, which is the right question: the tray lives on whichever
        /// display holds the taskbar, not necessarily the one the window is on.</summary>
        private void ScaleMenuForDpi()
        {
            try
            {
                float scale = 1f;
                if (_menu != null && _menu.IsHandleCreated)
                {
                    uint dpi = GetDpiForWindow(_menu.Handle);
                    if (dpi >= 72) scale = dpi / 96f;
                }
                if (scale <= 0f) scale = 1f;
                if (Math.Abs(scale - _menuFontScale) < 0.01f) return;   // already right

                _menuFontScale = scale;
                Font old = _menuFont;
                _menuFont = new Font(MenuFamily(), 10f * scale, FontStyle.Regular, GraphicsUnit.Point);
                _menu.Font = _menuFont;
                // Room to breathe: the stock item height was sized for 9pt
                // Segoe UI and looks cramped with the bigger tag-style header.
                int v = (int)Math.Round(3 * scale);
                foreach (ToolStripItem it in _menu.Items)
                    if (!(it is ToolStripSeparator)) it.Padding = new Padding(0, v, (int)Math.Round(10 * scale), v);
                if (old != null) old.Dispose();
            }
            catch (Exception) { }
        }

        private static string MenuFamily()
        {
            try { using (new FontFamily("Bahnschrift")) return "Bahnschrift"; }
            catch (ArgumentException) { return "Segoe UI"; }
        }

        /// <summary>Cut the menu's top-right and bottom-left corners to the same
        /// chamfer as the dashboard's panels.</summary>
        private void ClipMenuCorner()
        {
            try
            {
                Rectangle r = _menu.ClientRectangle;
                if (r.Width <= 0 || r.Height <= 0) return;
                using (var path = Render.Chamfer(new RectangleF(0, 0, r.Width, r.Height),
                                                 CyberMenuRenderer.Cut(_menuFontScale)))
                {
                    Region old = _menu.Region;
                    _menu.Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            catch (Exception) { }
        }

        private void RefreshStartupState()
        {
            bool on = StartupEntry.IsEnabled();
            _startupItem.Checked = on;
            // If Windows is suppressing our Run entry, say so rather than showing
            // an unchecked box that ticks back off on its own.
            _startupItem.Text = StartupEntry.IsBlockedByTaskManager()
                ? "Start with Windows (disabled in Task Manager)"
                : "Start with Windows";
        }

        private void OnToggleStartup(object sender, EventArgs e)
        {
            bool target = !StartupEntry.IsEnabled();
            if (!StartupEntry.Set(target, _exePath))
            {
                MessageBox.Show("Could not update the startup setting.", "Legion Vitals",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            RefreshStartupState();
        }

        /// <summary>Redraw the icon for a new reading. Cheap to call every frame:
        /// both the icon and the tooltip early-out unless what they display
        /// actually changed.</summary>
        public void Update(Snapshot s)
        {
            double? temp = s.CpuTemp;
            int shown = temp.HasValue ? (int)Math.Round(temp.Value) : int.MinValue;
            Color color = Palette.Temp(temp);
            int argb = color.ToArgb();

            // Compared as two primitives rather than a formatted key string: this
            // runs on every frame and the old version allocated a string each
            // time purely to discover nothing had changed.
            if (shown != _lastShownTemp || argb != _lastArgb)
            {
                _lastShownTemp = shown;
                _lastArgb = argb;
                string text = temp.HasValue
                    ? shown.ToString(CultureInfo.InvariantCulture)
                    : "--";
                SwapIcon(RenderIcon(text, color));
            }

            // NotifyIcon.Text is not a plain property assignment -- it round-trips
            // through Shell_NotifyIcon. Only pay for that when the text differs.
            string tip = Tooltip(s);
            if (!string.Equals(tip, _lastTooltip, StringComparison.Ordinal))
            {
                _lastTooltip = tip;
                _icon.Text = tip;
            }
        }

        // Reused across calls so building a tooltip allocates only the final
        // string rather than a fresh builder and its buffer every frame.
        private readonly System.Text.StringBuilder _tip = new System.Text.StringBuilder(64);

        /// <summary>Battery is deliberately not shown. It was the only line here
        /// that forced the collector to run a battery IOCTL on every tick while
        /// the dashboard was hidden, and charge level is already one click away
        /// in Windows' own tray.</summary>
        private string Tooltip(Snapshot s)
        {
            _tip.Length = 0;
            _tip.Append("CPU ").Append(Render.Opt(s.CpuTemp, 0, "°C"))
                .Append("  ").Append(Render.Opt(s.CpuLoad, 0, "%"));
            // Fn+Q mode on its own line, since it is the thing most worth a
            // glance: "Quiet mode · Hybrid".
            if (s.PowerModeName.Length > 0)
            {
                _tip.Append('\n').Append(s.PowerModeName).Append(" mode");
                if (s.GpuModeShort.Length > 0) _tip.Append(" · ").Append(s.GpuModeShort);
            }
            if (s.Fans.Count > 0)
                _tip.Append("\nFan ").Append(s.Fans[0].Rpm.ToString("F0", CultureInfo.InvariantCulture))
                    .Append(" rpm");
            // NotifyIcon.Text throws above 63 characters on older shells.
            if (_tip.Length > 63) _tip.Length = 63;
            return _tip.ToString();
        }

        // Immutable and reused: a StringFormat is a GDI+ handle too.
        private static readonly StringFormat CenterFormat = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };

        private Icon RenderIcon(string text, Color color)
        {
            var bmp = new Bitmap(_px, _px, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                // ClearType subpixel output looks wrong composited over the
                // transparent taskbar; grayscale antialiasing stays neutral.
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                // A filled plate behind the digits keeps them legible on both light
                // and dark taskbars.
                var plate = new RectangleF(0, 0, _px, _px);
                using (var path = Render.RoundRect(plate, _px * 0.22f))
                using (var b = new SolidBrush(Color.FromArgb(210, Palette.Ink)))
                    g.FillPath(b, path);
                using (var path = Render.RoundRect(plate, _px * 0.22f))
                using (var pen = new Pen(Color.FromArgb(140, color), Math.Max(1f, _px * 0.07f)))
                    g.DrawPath(pen, path);

                // Shrink-to-fit: three digits need a smaller face than two, and the
                // icon is far too small to allow any clipping.
                if (_fontBig == null)
                {
                    _fontBig = new Font("Segoe UI", _px * 0.68f, FontStyle.Bold, GraphicsUnit.Pixel);
                    _fontSmall = new Font("Segoe UI", _px * 0.52f, FontStyle.Bold, GraphicsUnit.Pixel);
                }
                Font font = text.Length >= 3 ? _fontSmall : _fontBig;
                using (var b = new SolidBrush(color))
                {
                    g.DrawString(text, font, b, plate, CenterFormat);
                }
            }

            IntPtr h = bmp.GetHicon();
            bmp.Dispose();
            // Icon.FromHandle does not take ownership, so the handle is tracked
            // separately and destroyed in SwapIcon/Dispose.
            Icon ico = Icon.FromHandle(h);
            _pendingHandle = h;
            return ico;
        }

        private IntPtr _pendingHandle = IntPtr.Zero;

        private void SwapIcon(Icon fresh)
        {
            Icon oldIcon = _current;
            IntPtr oldHandle = _currentHandle;

            _current = fresh;
            _currentHandle = _pendingHandle;
            _pendingHandle = IntPtr.Zero;
            _icon.Icon = fresh;

            // Release only after the shell has been handed the replacement.
            if (oldIcon != null) oldIcon.Dispose();
            if (oldHandle != IntPtr.Zero) DestroyIcon(oldHandle);
        }

        public void Notify(string title, string body)
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = body;
            _icon.ShowBalloonTip(4000);
        }

        public void Dispose()
        {
            _icon.Visible = false;
            _icon.Dispose();
            if (_menuFont != null) _menuFont.Dispose();
            if (_fontBig != null) _fontBig.Dispose();
            if (_fontSmall != null) _fontSmall.Dispose();
            if (_current != null) _current.Dispose();
            if (_currentHandle != IntPtr.Zero) DestroyIcon(_currentHandle);
            if (_pendingHandle != IntPtr.Zero) DestroyIcon(_pendingHandle);
        }
    }

    /// <summary>Dark neon renderer for the tray menu, matching the dashboard:
    /// panel-coloured background, a lit yellow edge along the cut corner, a
    /// yellow-tinted highlight bar on hover, and a cyan check mark.</summary>
    internal sealed class CyberMenuRenderer : ToolStripRenderer
    {
        public static readonly object HeaderTag = new object();

        public static float Cut(float scale) { return 10f * Math.Max(1f, scale); }

        private static float ScaleOf(ToolStrip ts)
        {
            return ts.Font.SizeInPoints / 10f;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            Rectangle r = e.AffectedBounds;
            using (var b = new LinearGradientBrush(new Rectangle(r.X, r.Y - 1, r.Width, r.Height + 2),
                                                   Palette.PanelTop, Palette.Panel, 90f))
                e.Graphics.FillRectangle(b, r);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float S = Math.Max(1f, ScaleOf(e.ToolStrip));
            var r = new RectangleF(0.5f, 0.5f, e.ToolStrip.Width - 1.5f, e.ToolStrip.Height - 1.5f);
            float c = Cut(S);
            using (var path = Render.Chamfer(r, c))
            using (var pen = new Pen(Palette.A(150, Palette.Yellow), 1.2f * S))
                g.DrawPath(pen, path);
            using (var lit = new Pen(Palette.Yellow, 2f * S))
            {
                g.DrawLine(lit, r.Right - c - 40f * S, r.Y + 0.5f, r.Right - c, r.Y + 0.5f);
                g.DrawLine(lit, r.Right - c, r.Y + 0.5f, r.Right, r.Y + c);
            }
            using (var lit = new Pen(Palette.A(150, Palette.Cyan), 2f * S))
                g.DrawLine(lit, r.X, r.Bottom - c, r.X + c, r.Bottom);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // Nothing: the check margin shares the menu background.
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            float S = Math.Max(1f, ScaleOf(e.ToolStrip));
            var r = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            using (var b = new SolidBrush(Palette.A(34, Palette.Yellow)))
                e.Graphics.FillRectangle(b, r);
            using (var b = new SolidBrush(Palette.Yellow))
                e.Graphics.FillRectangle(b, r.X, r.Y, (int)Math.Round(3 * S), r.Height);
        }

        protected override void OnRenderLabelBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Tag != HeaderTag) return;
            // The header as a slanted tag, like the panel titles on the dashboard.
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float S = Math.Max(1f, ScaleOf(e.ToolStrip));
            SizeF ts = g.MeasureString(e.Item.Text, e.Item.Font);
            float h = ts.Height + 2f * S, w = ts.Width + 10f * S, sk = h * 0.45f;
            float x = 6f * S, y = (e.Item.Height - h) / 2f;
            using (var b = new SolidBrush(Palette.Yellow))
                g.FillPolygon(b, new PointF[] {
                    new PointF(x, y), new PointF(x + w + sk, y),
                    new PointF(x + w, y + h), new PointF(x, y + h) });
            using (var hatch = new Pen(Palette.A(120, Palette.Yellow), 2f * S))
                for (int i = 0; i < 3; i++)
                {
                    float hx = x + w + sk + 6f * S + i * 6f * S;
                    g.DrawLine(hatch, hx + sk * 0.7f, y + 3f * S, hx, y + h - 3f * S);
                }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item.Tag == HeaderTag)
            {
                float S = Math.Max(1f, ScaleOf(e.ToolStrip));
                SizeF ts = e.Graphics.MeasureString(e.Text, e.TextFont);
                float h = ts.Height + 2f * S;
                e.Graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var b = new SolidBrush(Palette.Ink))
                    e.Graphics.DrawString(e.Text, e.TextFont, b, 11f * S, (e.Item.Height - h) / 2f + 1f * S);
                return;
            }
            e.TextColor = !e.Item.Enabled ? Palette.Faint
                        : e.Item.Selected ? Palette.Yellow : Palette.Fg;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Palette.Edge, 1f))
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            float S = Math.Max(1f, ScaleOf(e.ToolStrip));
            using (var pen = new Pen(Palette.Cyan, 2f * S))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[] {
                    new PointF(r.X + r.Width * 0.18f, r.Y + r.Height * 0.52f),
                    new PointF(r.X + r.Width * 0.42f, r.Y + r.Height * 0.76f),
                    new PointF(r.X + r.Width * 0.84f, r.Y + r.Height * 0.26f) });
            }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Palette.Dim;
            base.OnRenderArrow(e);
        }
    }
}
