// Entry point for the desktop app.
//
// Built on ApplicationContext rather than Application.Run(form) so the tray icon
// owns the process lifetime. With a Form as the root, closing the window would end
// the message loop; here the window is just one view that can come and go while the
// tray icon persists.
//
// Resource behaviour:
//   * Launched with --tray it never creates the window at all until asked, so a
//     boot-time start costs the tray icon and nothing else.
//   * Closing the window hides it instead of destroying it, so reopening does not
//     re-allocate fonts, buffers or the form itself.
//   * Hiding drops the collector to a lazy cadence over its stdin control channel,
//     since a tray icon showing one temperature does not need per-second data.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace LegionApp
{
    internal sealed class AppContext_ : ApplicationContext
    {
        // Cadence when the dashboard is on screen versus tucked away. The hidden
        // figures are the whole reason the control channel exists.
        private const int VisibleIntervalMs = 1000;
        private const int VisibleSlowMs = 3000;
        private const int HiddenIntervalMs = 5000;
        private const int HiddenSlowMs = 15000;

        private readonly Feed _feed;
        private readonly Tray _tray;
        private readonly Dashboard _window;
        private readonly Process _collectorProc;

        public AppContext_(string collectorPath, Icon appIcon, bool startHidden)
        {
            _feed = new Feed(collectorPath);
            _feed.Start(startHidden ? HiddenIntervalMs : VisibleIntervalMs);
            if (startHidden)
            {
                // Launched to the tray: never pay for the full sensor set until the
                // window is actually opened.
                _feed.SendControl("lite 1");
                _feed.SendControl("tray 1");
                _feed.SendControl("slow " + HiddenSlowMs);
                // Started straight to the tray, so no VisibleChanged will fire to
                // apply these via Throttle.
                Efficiency.SetBackgroundMode(true);
                Efficiency.SetEcoQoS(true);
                Efficiency.PreferEfficiencyCores();
            }
            _collectorProc = null;

            _window = new Dashboard(_feed);
            _window.Icon = appIcon;
            _window.FormClosing += OnWindowClosing;
            _window.VisibleChanged += OnWindowVisibleChanged;

            _tray = new Tray(Application.ExecutablePath, appIcon);
            _tray.ShowRequested += ShowWindow;
            _tray.ExitRequested += ExitApp;

            _feed.FrameArrived += OnFrameArrived;

            if (!startHidden) ShowWindow();
        }

        private void OnFrameArrived()
        {
            // Runs on the feed's reader thread. The tray icon must be touched on the
            // UI thread, so hop across via the window's handle.
            try
            {
                if (_window.IsHandleCreated)
                    _window.BeginInvoke((Action)UpdateTrayAndWindow);
                else
                    UpdateTrayAndWindow();
            }
            catch (Exception) { }
        }

        private bool _lastProcsWanted = true;
        private int _hiddenFrames;

        private void UpdateTrayAndWindow()
        {
            Snapshot s;
            History h;
            _feed.Read(out s, out h);
            _tray.Update(s);
            _window.OnFrame();

            // Trimming once on the way to the tray is not enough: the heap keeps
            // growing afterwards, and a process launched with --tray never fires
            // VisibleChanged at all, so it would otherwise never trim once. Frame
            // 3 catches the post-startup peak; every 60th frame (~5 min at the
            // hidden cadence) keeps it from creeping back up over a long idle.
            if (!_window.Visible)
            {
                _hiddenFrames++;
                if (_hiddenFrames == 3 || _hiddenFrames % 60 == 0) TrimMemory();
            }
            else
            {
                _hiddenFrames = 0;
            }

            // The process list appears and disappears with the window size, so keep
            // the collector's most expensive call in step with what is on screen.
            if (_window.Visible && _window.ProcsVisible != _lastProcsWanted)
            {
                _lastProcsWanted = _window.ProcsVisible;
                SendControl("procs " + (_lastProcsWanted ? 1 : 0));
            }
        }

        private void ShowWindow()
        {
            if (!_window.Visible) _window.Show();
            if (_window.WindowState == FormWindowState.Minimized)
                _window.WindowState = FormWindowState.Normal;
            _window.Activate();
            _window.BringToFront();
        }

        private void OnWindowClosing(object sender, FormClosingEventArgs e)
        {
            // The X button means "get out of my way", not "quit" — Exit lives in the
            // tray menu. Cancelling keeps the form alive so reopening is instant.
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                _window.Hide();
            }
        }

        private void OnWindowVisibleChanged(object sender, EventArgs e)
        {
            Throttle(_window.Visible);
        }

        private int _trimming;

        /// <summary>Compact the heap and hand the pages back to Windows.
        ///
        /// Runs on a background thread, never on the UI thread. A blocking
        /// gen-2 collection with LOH compaction can take hundreds of
        /// milliseconds, and this used to be called straight from the frame
        /// handler -- which is a message-pump callback -- so every trim froze the
        /// window for exactly as long as the collection took. That was the
        /// "sometimes it hangs".
        ///
        /// The interlock matters because trims are triggered on a timer as well
        /// as on hide: two overlapping full collections would serialise on the GC
        /// lock and stall the very thread that is trying to stay responsive.</summary>
        private void TrimMemory()
        {
            if (Interlocked.CompareExchange(ref _trimming, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    // EmptyWorkingSet only evicts pages; if the managed heap is
                    // still holding a frame's worth of dead objects those pages
                    // fault straight back in. Collect first so what we release is
                    // genuinely free. LOH compaction because the chart ring
                    // buffers live there.
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Efficiency.TrimWorkingSet();
                    _feed.TrimCollectorMemory();
                }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref _trimming, 0); }
            });
        }

        private void Throttle(bool visible)
        {
            SendControl("interval " + (visible ? VisibleIntervalMs : HiddenIntervalMs));
            SendControl("slow " + (visible ? VisibleSlowMs : HiddenSlowMs));
            // Hidden: drop to the stripped tray frame. The tray shows one
            // temperature and a short tooltip, so the collector skips the GPU
            // Engine counter set, process enumeration, volume queries and the
            // battery IOCTL, and emits a few flat fields instead of the full
            // frame -- which the reader then decodes without allocating.
            SendControl("lite " + (visible ? 0 : 1));
            SendControl("tray " + (visible ? 0 : 1));
            if (visible) SendControl("procs " + (_window.ProcsVisible ? 1 : 0));
            // All three scheduling knobs follow visibility together, and all
            // three are deliberately OFF while the window is open.
            //
            // Background priority would make a dashboard someone is looking at
            // feel sluggish. EcoQoS and the efficiency-core preference are
            // subtler: both make identical work take more wall time, so they
            // lower power draw but RAISE the %CPU figure this app is itself
            // displaying. Hidden, that is exactly the trade worth making; on
            // screen, it is the opposite of what is wanted.
            Efficiency.SetBackgroundMode(!visible);
            Efficiency.SetEcoQoS(!visible);
            if (visible) Efficiency.ClearEfficiencyCorePreference();
            else Efficiency.PreferEfficiencyCores();
            // Trim after switching, so the pages the full path was using are
            // genuinely idle by the time we release them.
            if (!visible) TrimMemory();
        }

        private void SendControl(string line)
        {
            try { _feed.SendControl(line); }
            catch (Exception) { }
        }

        private void ExitApp()
        {
            _feed.FrameArrived -= OnFrameArrived;
            _tray.Dispose();
            _feed.Dispose();
            try { _window.Dispose(); } catch (Exception) { }
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_tray != null) _tray.Dispose();
                if (_feed != null) _feed.Dispose();
                if (_collectorProc != null) _collectorProc.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // DPI awareness is declared in LegionVitals.exe.manifest (PerMonitorV2)
            // rather than set here. The old SetProcessDPIAware() call was SYSTEM
            // awareness, which pins the scale factor to whatever the primary
            // monitor had at startup and lets Windows bitmap-stretch the window on
            // any display that differs -- the reason the dashboard looked soft on a
            // laptop panel next to a desktop monitor.

            // Note there is no EcoQoS / CPU-set call here: both are applied and
            // withdrawn by AppContext_.Throttle as the window is hidden and
            // shown. See the comment there for why they are wrong to leave on
            // while the dashboard is visible.

            bool startHidden = false;
            foreach (string a in args)
            {
                if (a == "--tray" || a == "/tray") startHidden = true;
            }

            // One instance only: two tray icons reading the same sensors would be
            // confusing and would double the collector cost.
            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\LegionVitals", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("Legion Vitals is already running — look for the pulse icon in the "
                                    + "notification area.", "Legion Vitals",
                                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string collector = FindCollector();
                if (collector == null)
                {
                    MessageBox.Show(
                        "legion-collector.exe was not found next to this program.\n\n"
                        + "Build it with collector/build.sh, then copy it beside "
                        + "LegionVitals.exe.",
                        "Legion Vitals", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }

                Icon appIcon = LoadAppIcon();

                using (var ctx = new AppContext_(collector, appIcon, startHidden))
                {
                    Application.Run(ctx);
                }
                if (appIcon != null) appIcon.Dispose();
            }
            return 0;
        }

        /// <summary>The collector is expected beside the app. Hashed names are also
        /// accepted because install.sh gives each build a content-hashed filename to
        /// work around Windows caching executables by path over WSL interop.</summary>
        private static string FindCollector()
        {
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(dir)) return null;

            string plain = Path.Combine(dir, "legion-collector.exe");
            if (File.Exists(plain)) return plain;

            string newest = null;
            DateTime newestTime = DateTime.MinValue;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "legion-collector-*.exe"))
                {
                    DateTime t = File.GetLastWriteTimeUtc(f);
                    if (t > newestTime) { newestTime = t; newest = f; }
                }
            }
            catch (Exception) { }
            return newest;
        }

        /// <summary>The icon is embedded via csc /win32icon, so it can be pulled back
        /// out of our own executable rather than shipped as a loose file that could
        /// go missing.</summary>
        private static Icon LoadAppIcon()
        {
            try
            {
                Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ico != null) return ico;
            }
            catch (Exception) { }
            return SystemIcons.Application;
        }
    }
}
