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
        private EventWaitHandle _showSignal;
        private RegisteredWaitHandle _showWait;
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
            // Create the window's handle now, while hidden. Everything that
            // arrives on another thread (frames, the "open" signal from a second
            // launch) is marshalled with BeginInvoke on this handle, and
            // BeginInvoke fails on a form whose handle does not exist yet --
            // which is exactly the state after a --tray start.
            IntPtr forceHandle = _window.Handle;

            // A second launch signals this to open the dashboard. Waited on by
            // the thread pool's shared wait thread, so it costs no thread of its
            // own and nothing at all until signalled.
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            // Kept in a field: a RegisteredWaitHandle that becomes garbage is
            // finalized, and its finalizer cancels the wait -- so after the first
            // GC (the app forces one on every hide) reopening silently stopped
            // working.
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal, delegate
            {
                try { _window.BeginInvoke((Action)ShowWindow); } catch (Exception ex) { Dbg.Log("BeginInvoke failed: " + ex.Message); }
            }, null, Timeout.Infinite, false);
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
            // Never call UpdateTrayAndWindow here directly: this is not the UI
            // thread, and NotifyIcon is not thread-safe. (It used to do exactly
            // that whenever the window had no handle yet, i.e. after a --tray
            // start; the handle is now created up front.)
            try { _window.BeginInvoke((Action)UpdateTrayAndWindow); }
            catch (Exception) { }
        }

        /// <summary>What was last SENT on the procs control line, not what was
        /// last wanted. -1 means "nothing sent yet", so the first real value
        /// always goes out.
        ///
        /// Tracking the wanted value was the bug: showing the window sent
        /// "procs 0" (the window had not painted yet, so ProcsVisible was still
        /// false) while this field said true. The first paint then set
        /// ProcsVisible true, the comparison found true == true, and "procs 1"
        /// was never sent -- leaving the collector permanently not enumerating
        /// while the panel that displays it was on screen.</summary>
        private int _lastProcsSent = -1;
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
            if (_window.Visible)
            {
                int want = _window.ProcsVisible ? 1 : 0;
                if (want != _lastProcsSent)
                {
                    _lastProcsSent = want;
                    SendControl("procs " + want);
                }
            }
        }

        private void ShowWindow()
        {
            // Belt and braces: never touch a window that is already gone.
            if (_window == null || _window.IsDisposed) return;
            if (!_window.Visible) _window.Show();
            if (_window.WindowState == FormWindowState.Minimized)
                _window.WindowState = FormWindowState.Normal;
            _window.Activate();
            _window.BringToFront();
        }

        private void OnWindowClosing(object sender, FormClosingEventArgs e)
        {
            // Closing the window means "get out of my way", not "quit" — Exit
            // lives in the tray menu. Cancelling keeps the form alive so
            // reopening is instant.
            //
            // This used to cancel only for CloseReason.UserClosing, which WinForms
            // reports only for the X button and Alt+F4. A plain WM_CLOSE from
            // anywhere else (another program, an automation tool, some shell
            // paths) arrives as CloseReason.TaskManagerClosing -- and went through, disposing
            // the dashboard, so the next "Open dashboard" crashed with
            // ObjectDisposedException. Now only a real exit or Windows shutting
            // down is allowed to close it.
            // Note TaskManagerClosing is NOT in the list: WinForms reports any
            // WM_CLOSE that did not come through the system menu that way,
            // which is how the dashboard was being destroyed. If Task Manager
            // really wants it gone, its End task terminates the process anyway.
            bool mustClose = _exiting || e.CloseReason == CloseReason.WindowsShutDown;
            if (!mustClose)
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
            // Showing the window: ask for processes straight away rather than
            // reading ProcsVisible, which still reflects the LAST paint and is
            // false on first show. The panel is displayed at almost every window
            // size, so 1 is the right assumption, and the frame handler above
            // corrects it on the next tick if this layout does not show it.
            //
            // Hiding: forget what was sent. Tray mode ignores procs entirely, so
            // the next show must re-send rather than assume the collector still
            // agrees.
            if (visible) { SendControl("procs 1"); _lastProcsSent = 1; }
            else _lastProcsSent = -1;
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

        private bool _exiting;

        private void ExitApp()
        {
            _exiting = true;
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
        internal const string ShowEventName = @"Local\LegionVitalsShow";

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
                    // Already running: ask that instance to open its dashboard,
                    // which is what clicking the Start menu entry should do.
                    EventWaitHandle show;
                    if (EventWaitHandle.TryOpenExisting(ShowEventName, out show))
                    {
                        using (show) show.Set();
                        return 0;
                    }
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

    /// <summary>Opt-in diagnostics (LEGION_DEBUG=1): appends to
    /// %TEMP%\LegionVitals.log. Off, it costs one boolean test.</summary>
    internal static class Dbg
    {
        private static readonly bool On = Environment.GetEnvironmentVariable("LEGION_DEBUG") == "1";
        public static void Log(string msg)
        {
            if (!On) return;
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "LegionVitals.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch (Exception) { }
        }
    }
}
