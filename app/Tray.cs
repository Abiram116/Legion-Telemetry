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

            menu.Opening += delegate { RefreshStartupState(); };

            _icon = new NotifyIcon();
            _icon.Icon = appIcon;
            _icon.Text = "Legion Vitals";
            _icon.Visible = true;
            _icon.ContextMenuStrip = menu;
            _icon.DoubleClick += delegate { if (ShowRequested != null) ShowRequested(); };

            RefreshStartupState();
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
            _tip.Append('\n').Append(s.TempSourceLabel());
            if (s.Fans.Count > 0)
                _tip.Append("\nFan ").Append(s.Fans[0].Rpm.ToString("F0", CultureInfo.InvariantCulture))
                    .Append(" rpm");
            // NotifyIcon.Text throws above 63 characters on older shells.
            if (_tip.Length > 62) _tip.Length = 62;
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
            if (_fontBig != null) _fontBig.Dispose();
            if (_fontSmall != null) _fontSmall.Dispose();
            if (_current != null) _current.Dispose();
            if (_currentHandle != IntPtr.Zero) DestroyIcon(_currentHandle);
            if (_pendingHandle != IntPtr.Zero) DestroyIcon(_pendingHandle);
        }
    }
}
