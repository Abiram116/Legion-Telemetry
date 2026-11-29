// legion-collector: the Windows-side telemetry engine for legion-stat.
//
// Replaces collector.ps1 + monitor.ps1. Measured on a Legion 5 15AKP10, the old
// PowerShell tick cost ~2000 ms (dominated by a 1265 ms Get-Counter and a 241 ms
// Start-ScheduledTask); this one runs a full frame in single-digit milliseconds.
//
// Two-speed design, which is the key to that: the FAST loop only touches things
// that are microseconds cheap (PDH, ntdll, battery IOCTL, NVML, GlobalMemoryStatusEx)
// and therefore never misses its tick deadline. Everything that genuinely requires
// WMI — LibreHardwareMonitor sensors, ACPI thermal zones, the Lenovo helper, process
// enumeration, hardware inventory — runs on a background thread at its own slower
// cadence and publishes into a snapshot the fast loop reads without blocking.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Threading;

namespace LegionCollector
{
    internal sealed class GpuAdapter
    {
        public string Key;          // luid_0x..._0x..._phys_N
        public double Util3d;
        public double UtilCopy;
        public double UtilVideo;
        public double UtilTotal;
        public double DedicatedMb;
        public double SharedMb;
    }

    /// <summary>Everything produced by the slow WMI thread. Swapped in atomically
    /// as one immutable object so the fast loop never sees a torn read.</summary>
    internal sealed class SlowSnapshot
    {
        public double? CpuDieTempC;       // best CPU reading: EC zone 4, else TZ01
        public double? SkinTempC;         // ACPI chassis zone (NOT a die temp)
        public double? SsdTempC;
        public double? EcCpuTempC;
        public string TempSource = "none";
        public List<KeyValuePair<string, double>> Fans = new List<KeyValuePair<string, double>>();
        public List<KeyValuePair<int, double>> EcSensors = new List<KeyValuePair<int, double>>();
        public int FanMinRpm, FanMaxRpm;

        public bool HelperAvailable;
        public int? PowerModeRaw, GpuModeRaw, ThermalModeRaw;
        public double? SsdWearPct;
        public long? SsdPowerOnHours;

        public List<VolumeInfo> Volumes = new List<VolumeInfo>();
        public List<ProcInfo> TopProcs = new List<ProcInfo>();
    }

    internal static class Program
    {
        private static volatile SlowSnapshot _slow = new SlowSnapshot();
        private static readonly Inventory _inv = new Inventory();
        private static volatile bool _running = true;

        // Live cadence, adjustable at runtime via the stdin control channel. The
        // desktop app drops this right down while its window is hidden, since a
        // tray icon showing one temperature does not need per-second data; that
        // turns idle cost into a fraction of the visible-dashboard cost.
        private static volatile int _intervalMs = 1000;
        private static volatile int _slowMs = 3000;

        // Lite mode: gather only what a tray icon can display (CPU temp and load,
        // fan RPM, battery). Everything expensive is skipped -- the GPU Engine PDH
        // set alone carries ~300 instances, and enumerating every process costs more
        // than all the other sensors combined. Toggled by the desktop app when its
        // window is hidden.
        private static volatile bool _lite;
        // Set false when the front-end is not rendering a process list, so the
        // enumeration is skipped even while the window is open.
        private static volatile bool _wantProcs = true;

        // Tray mode: stricter than lite. Lite still emits the full frame shape
        // with the expensive fields blank; tray emits a handful of fields and
        // nothing else, so the front-end can skip real JSON parsing entirely.
        // See BuildFrame for the payload and why it matters.
        private static volatile bool _tray;
        private static int _trayTicks;

        private static int Main(string[] args)
        {
            int intervalMs = 1000;
            int slowEveryMs = 3000;
            bool once = false;
            bool useNvml = true;
            bool bench = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--once") once = true;
                else if (a == "--no-nvml") useNvml = false;
                else if (a == "--interval-ms" && i + 1 < args.Length)
                    int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out intervalMs);
                else if (a == "--slow-ms" && i + 1 < args.Length)
                    int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out slowEveryMs);
                else if (a == "--bench") bench = true;
                else if (a == "--help" || a == "-h") { PrintHelp(); return 0; }
            }
            if (intervalMs < 100) intervalMs = 100;
            if (slowEveryMs < 500) slowEveryMs = 500;

            // EcoQoS and the efficiency-core preference are applied by the "tray"
            // control command rather than here, mirroring the front-end: both
            // trade wall time for power, which is right when nothing is on screen
            // and wrong when a dashboard is displaying this process's own cost.

            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            stdout.AutoFlush = true;

            using (var pdh = new PdhQuery())
            using (var cpu = new CpuSampler())
            using (var batt = new BatteryMonitor())
            using (var nvml = new Nvml())
            {
                RegisterCounters(pdh);

                if (bench) { RunBench(pdh, cpu, batt, nvml, useNvml); return 0; }

                if (once)
                {
                    _inv.Load();
                    // Rate-style metrics (PDH counters, per-core CPU, per-process CPU)
                    // are all deltas, so a one-shot run has to take two samples.
                    RunSlowOnce();
                    pdh.Collect(); cpu.Sample();
                    Thread.Sleep(600);
                    pdh.Collect(); cpu.Sample();
                    RunSlowOnce();
                    batt.Poll();
                    if (useNvml) PollDgpu(nvml);
                    stdout.WriteLine(BuildFrame(pdh, cpu, batt, nvml, useNvml, true));
                    return 0;
                }

                var invThread = new Thread(delegate() { _inv.Load(); });
                invThread.IsBackground = true;
                invThread.Start();

                _intervalMs = intervalMs;
                _slowMs = slowEveryMs;

                var slowThread = new Thread(SlowLoop);
                slowThread.IsBackground = true;
                slowThread.Start();

                // Control channel. Only the desktop app writes to it; the terminal
                // UI leaves stdin closed, in which case ReadLine returns null
                // immediately and this thread simply retires.
                var ctlThread = new Thread(ControlLoop);
                ctlThread.IsBackground = true;
                ctlThread.Start();

                var sw = new Stopwatch();
                // Prime once so the first emitted frame already has valid rates.
                pdh.Collect(); cpu.Sample();

                while (_running)
                {
                    sw.Restart();

                    Prof.Tick();
                    bool lite = _lite;
                    // PDH and NVML are the costly half of a tick; neither feeds
                    // anything the tray can show.
                    if (!lite)
                    {
                        pdh.Collect();
                        if (useNvml) PollDgpu(nvml);
                    }
                    else if (useNvml)
                    {
                        // Nothing hidden shows the dGPU; hold no session open on it.
                        nvml.Release();
                    }
                    Prof.Mark(0);
                    cpu.Sample();
                    Prof.Mark(1);
                    // The battery IOCTL is only worth its cost if something will
                    // render the result. The tray tooltip does not show charge,
                    // so in tray mode this is pure waste every single tick.
                    if (!_tray) batt.Poll();

                    try
                    {
                        // null = tray frame with nothing new to say.
                        string frame = BuildFrame(pdh, cpu, batt, nvml, useNvml, false);
                        Prof.Mark(2);
                        if (frame != null) stdout.WriteLine(frame);
                        Prof.Mark(3);
                    }
                    catch (IOException) { break; }      // TUI closed the pipe
                    catch (ObjectDisposedException) { break; }

                    // The PDH buffers and process-enumeration arrays the visible
                    // path allocated stay resident long after the dashboard is
                    // hidden. Nothing will read them again until it reopens, so
                    // hand the pages back periodically rather than only once on
                    // the transition into tray mode.
                    if (_tray && (++_trayTicks % 40) == 0) Efficiency.TrimWorkingSet();
                    Prof.Mark(4);
                    Prof.Report();

                    int rest = _intervalMs - (int)sw.ElapsedMilliseconds;
                    if (rest > 0) Thread.Sleep(rest);
                }
            }
            _running = false;
            return 0;
        }

        /// <summary>Per-subsystem timings for the fast loop, so a regression in tick
        /// cost can be attributed instead of guessed at.</summary>
        private static void RunBench(PdhQuery pdh, CpuSampler cpu, BatteryMonitor batt,
                                     Nvml nvml, bool useNvml)
        {
            const int Iters = 30;
            pdh.Collect(); cpu.Sample(); batt.Poll();
            Thread.Sleep(300);
            pdh.Collect();

            var sw = new Stopwatch();
            Action<string, Action> time = delegate(string label, Action body)
            {
                body();                       // warm up, then measure
                sw.Restart();
                for (int i = 0; i < Iters; i++) body();
                double ms = sw.Elapsed.TotalMilliseconds / Iters;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-28} {1,8:F3} ms", label, ms));
            };

            int engineInstances = pdh.Read("gpu_engine").Count;
            Console.WriteLine("GPU Engine instances: {0}", engineInstances);
            Console.WriteLine("Logical processors:   {0}", cpu.CoreCount);
            Console.WriteLine();

            time("pdh.Collect()", delegate { pdh.Collect(); });
            time("pdh.Read(gpu_engine)", delegate { pdh.Read("gpu_engine"); });
            time("pdh.Read(gpu_dedicated)", delegate { pdh.Read("gpu_dedicated"); });
            time("pdh.Read(net_recv)", delegate { pdh.Read("net_recv"); });
            time("AggregateGpu() legacy", delegate { AggregateGpuLegacy(pdh); });
            time("AggregateGpu() cached", delegate { AggregateGpu(pdh); });
            time("cpu.Sample()", delegate { cpu.Sample(); });
            time("batt.Poll()", delegate { batt.Poll(); });
            time("nvml.Poll()", delegate { if (useNvml) nvml.Poll(); });
            time("SysInfo.ReadMemory()", delegate
            {
                double a, b, c, d, e;
                SysInfo.ReadMemory(out a, out b, out c, out d, out e);
            });
            time("BuildFrame() total", delegate
            {
                BuildFrame(pdh, cpu, batt, nvml, useNvml, false);
            });

            // Allocation rate matters more than the microseconds here: this process
            // runs for days, and garbage produced every tick is what eventually
            // forces a collection pause mid-frame.
            try
            {
                AppDomain.MonitoringIsEnabled = true;
                const int AllocIters = 200;

                Func<Action, double> allocPerCall = delegate(Action body)
                {
                    body(); // warm
                    long b0 = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
                    for (int i = 0; i < AllocIters; i++) body();
                    long b1 = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
                    return (b1 - b0) / (double)AllocIters;
                };

                Console.WriteLine();
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-28} {1,10:N0} bytes", "AggregateGpu legacy alloc",
                    allocPerCall(delegate { AggregateGpuLegacy(pdh); })));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-28} {1,10:N0} bytes", "AggregateGpu cached alloc",
                    allocPerCall(delegate { AggregateGpu(pdh); })));

                int gen0Before = GC.CollectionCount(0);
                long before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
                for (int i = 0; i < AllocIters; i++)
                {
                    pdh.Collect();
                    BuildFrame(pdh, cpu, batt, nvml, useNvml, false);
                }
                long after = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
                int gen0After = GC.CollectionCount(0);

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-28} {1,10:N0} bytes", "whole frame alloc",
                    (after - before) / (double)AllocIters));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-28} {1,10} over {2} frames", "gen0 collections",
                    gen0After - gen0Before, AllocIters));
            }
            catch (Exception e)
            {
                Console.WriteLine("allocation stats unavailable: " + e.Message);
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("legion-collector — Windows telemetry engine for legion-stat");
            Console.WriteLine();
            Console.WriteLine("  --once             emit a single merged JSON object and exit");
            Console.WriteLine("  --interval-ms N    fast-loop period (default 1000, min 100)");
            Console.WriteLine("  --slow-ms N        WMI/sensor thread period (default 3000)");
            Console.WriteLine("  --no-nvml          never touch nvml.dll (keeps the dGPU parked)");
            Console.WriteLine();
            Console.WriteLine("Streams one compact JSON object per line on stdout.");
        }

        private static void RegisterCounters(PdhQuery pdh)
        {
            pdh.Add("gpu_engine", @"\GPU Engine(*)\Utilization Percentage");
            pdh.Add("gpu_dedicated", @"\GPU Adapter Memory(*)\Dedicated Usage");
            pdh.Add("gpu_shared", @"\GPU Adapter Memory(*)\Shared Usage");
            pdh.Add("net_recv", @"\Network Interface(*)\Bytes Received/sec");
            pdh.Add("net_sent", @"\Network Interface(*)\Bytes Sent/sec");
            pdh.Add("disk_read", @"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            pdh.Add("disk_write", @"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            pdh.Add("disk_active", @"\PhysicalDisk(_Total)\% Disk Time");
        }

        // ------------------------------------------------------------------ slow thread
        private static readonly ThermalZones _tz = new ThermalZones();
        private static readonly LenovoHelper _helper = new LenovoHelper();
        private static int _slowRound;

        private static void SlowLoop()
        {
            while (_running)
            {
                ulong c0 = Prof.Now();
                try { RunSlowOnce(); }
                catch (Exception) { }
                Prof.Slow(Prof.Now() - c0);
                Thread.Sleep(_slowMs);
            }
        }

        /// <summary>Reads simple commands from stdin so a front-end can retune the
        /// cadence without a restart:
        ///
        ///   interval &lt;ms&gt;   fast-loop period
        ///   slow &lt;ms&gt;       WMI/sensor thread period
        ///
        /// This exists so the desktop app can drop to a lazy cadence when its
        /// window is hidden. Bounds are clamped rather than trusted: a zero would
        /// spin the fast loop, and there is no reason to accept it.</summary>
        private static void ControlLoop()
        {
            try
            {
                string line;
                while (_running && (line = Console.In.ReadLine()) != null)
                {
                    line = line.Trim();
                    int sp = line.IndexOf(' ');
                    if (sp <= 0) continue;
                    string cmd = line.Substring(0, sp);
                    int v;
                    if (!int.TryParse(line.Substring(sp + 1).Trim(),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        continue;

                    if (cmd == "interval" && v >= 100 && v <= 60000) _intervalMs = v;
                    else if (cmd == "slow" && v >= 500 && v <= 120000) _slowMs = v;
                    else if (cmd == "lite") _lite = v != 0;
                    else if (cmd == "procs") _wantProcs = v != 0;
                    // Tray implies lite: there is no combination where the caller
                    // wants the stripped-down frame but the expensive gathering.
                    else if (cmd == "tray")
                    {
                        _tray = v != 0;
                        if (v != 0) _lite = true;
                        _lastTrayKey = -1;   // first frame after a switch always goes out
                        // Follow the front-end down: while the dashboard is
                        // hidden neither process has anything time-sensitive to
                        // do, so both go to background priority, EcoQoS and the
                        // efficiency cores together.
                        Efficiency.SetBackgroundMode(_tray);
                        Efficiency.SetEcoQoS(_tray);
                        if (_tray) { Efficiency.PreferEfficiencyCores(); Efficiency.TrimWorkingSet(); }
                        else Efficiency.ClearEfficiencyCorePreference();
                    }
                }
            }
            catch (Exception) { }
        }

        private static void RunSlowOnce()
        {
            _slowRound++;

            TriggerLenovoHelper();
            // ACPI thermal zones come from a WMI query, the most expensive single
            // call on this thread, and are only a fallback for the CPU temperature.
            // In tray mode skip it whenever the EC already gave a reading.
            if (!_tray || !_helper.EcCpuTempC.HasValue) _tz.Refresh();
            _helper.Refresh();

            var s = new SlowSnapshot();
            s.SkinTempC = _tz.SkinTempC;
            s.EcCpuTempC = _helper.EcCpuTempC;
            s.EcSensors = new List<KeyValuePair<int, double>>(_helper.EcSensors);
            s.FanMinRpm = _helper.FanMinRpm;
            s.FanMaxRpm = _helper.FanMaxRpm;

            // Fans: the Lenovo EC tachometers the helper reads.
            s.Fans = new List<KeyValuePair<string, double>>(_helper.Fans.Count);
            foreach (var f in _helper.Fans)
                s.Fans.Add(new KeyValuePair<string, double>("Fan " + f.Key, f.Value));

            // Truthful provenance so the UI can label the number it shows, ordered by
            // measured coupling to the CPU rather than by what the source is called.
            //
            // tools/verify-cpu-sensor.sh under a 16-thread load:
            //   LHM Tctl/Tdie          true die silicon
            //   EC zone 4   +21.8 C, tau 10s   heatsink-adjacent, tracks CPU
            //   TZ01        +21.3 C, tau  8s   tracks CPU nearly identically
            //   EC zone 1   +6.0 C,  tau 33s   too slow and cool to be the CPU
            //
            // TZ01 is named a "thermal zone" and was long assumed to be case skin,
            // but it responds as fast as the EC's CPU zone, so it is a valid fallback
            // rather than a last resort.
            if (s.EcCpuTempC.HasValue) { s.CpuDieTempC = s.EcCpuTempC; s.TempSource = "ec-zone4"; }
            else if (s.SkinTempC.HasValue) { s.CpuDieTempC = s.SkinTempC; s.TempSource = "acpi-tz01"; }
            else s.TempSource = "none";

            s.HelperAvailable = _helper.Available;
            s.PowerModeRaw = _helper.PowerModeRaw;
            s.GpuModeRaw = _helper.GpuModeRaw;
            s.ThermalModeRaw = _helper.ThermalModeRaw;
            s.SsdWearPct = _helper.SsdWearPct;
            s.SsdPowerOnHours = _helper.SsdPowerOnHours;
            s.SsdTempC = _helper.SsdTempC;

            // Volumes are cheap but pointless when nothing shows them. Process
            // enumeration walks every process on the machine and is by far the most
            // expensive call here, so it is gated on the front-end actually
            // rendering a list.
            if (_lite)
            {
                s.Volumes = new List<VolumeInfo>();
                s.TopProcs = new List<ProcInfo>();
            }
            else
            {
                s.Volumes = SysInfo.ReadVolumes();
                // More than the panel usually shows, so a tall window fills its
                // process list instead of leaving dead space.
                s.TopProcs = _wantProcs ? SysInfo.TopProcesses(28) : new List<ProcInfo>();
            }

            _slow = s;
        }

        // ------------------------------------------------------------ Lenovo helper
        //
        // The Lenovo WMI data needs SYSTEM, which only the LegionTelemetryHelper
        // scheduled task has. The task now runs LegionHelper.exe, which stays
        // resident while it is being asked and exits two minutes after it is not
        // (windows-helper/LegionHelper.cs). Asking is a SetEvent on a named
        // event: no process start, no Task Scheduler round trip.
        //
        // The task is only Run when the helper is not answering, and never more
        // often than RunGap. That bound also matters for an install that still
        // has the old PowerShell helper (no event exists): each of its runs costs
        // ~8.6 s of CPU, and it used to be started on every slow tick -- every
        // 3 s with the dashboard open.
        private const string HelperPollEvent = @"Global\LegionVitalsHelperPoll";
        private static EventWaitHandle _helperPoll;
        private static DateTime _lastTaskRun = DateTime.MinValue;

        private static void TriggerLenovoHelper()
        {
            if (_helperPoll == null)
            {
                EventWaitHandle h;
                if (EventWaitHandle.TryOpenExisting(HelperPollEvent,
                        EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize, out h))
                    _helperPoll = h;
            }
            if (_helperPoll != null)
            {
                try { _helperPoll.Set(); }
                catch (Exception) { _helperPoll.Dispose(); _helperPoll = null; }
            }
            if (HelperFresh()) return;

            // Not answering: not started yet, exited after idling, or the old
            // PowerShell helper. Holding our event handle keeps the event object
            // alive across a helper restart, and the new helper simply opens it.
            TimeSpan runGap = _helperPoll != null ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(60);
            if (DateTime.UtcNow - _lastTaskRun < runGap) return;
            _lastTaskRun = DateTime.UtcNow;
            RunHelperTask();
        }

        /// <summary>The helper's last write is recent enough to count as alive.</summary>
        private static bool HelperFresh()
        {
            long? at = _helper.CollectedAtMs;
            if (!at.HasValue) return false;
            long ageMs = UnixMs() - at.Value;
            return ageMs >= 0 && ageMs < Math.Max(10000, _slowMs * 3L);
        }

        /// <summary>Start the SYSTEM scheduled task via the Task Scheduler COM API
        /// (about a millisecond, against 241 ms for shelling out to
        /// Start-ScheduledTask).</summary>
        private static object _schedService;
        private static bool _schedFailed;

        private static void RunHelperTask()
        {
            if (_schedFailed) return;
            try
            {
                if (_schedService == null)
                {
                    Type t = Type.GetTypeFromProgID("Schedule.Service");
                    if (t == null) { _schedFailed = true; return; }
                    _schedService = Activator.CreateInstance(t);
                    _schedService.GetType().InvokeMember("Connect",
                        BindingFlags.InvokeMethod, null, _schedService, new object[] { });
                }

                object folder = _schedService.GetType().InvokeMember("GetFolder",
                    BindingFlags.InvokeMethod, null, _schedService, new object[] { "\\" });
                object task = folder.GetType().InvokeMember("GetTask",
                    BindingFlags.InvokeMethod, null, folder, new object[] { "LegionTelemetryHelper" });
                task.GetType().InvokeMember("Run",
                    BindingFlags.InvokeMethod, null, task, new object[] { null });
            }
            catch (Exception)
            {
                // Helper not installed, or we lack rights to run it. Either way this
                // is optional data; stop retrying so we don't burn cycles.
                _schedFailed = true;
            }
        }

        // --------------------------------------------------------------- GPU aggregation
        /// <summary>Turn raw PDH instance names into per-adapter totals.
        /// Engine instances look like
        ///   pid_2328_luid_0x00000000_0x00011860_phys_0_eng_0_engtype_3d
        /// and adapter-memory instances like
        ///   luid_0x00000000_0x00011860_phys_0
        /// so both collapse to the same luid_..._phys_N key.</summary>
        /// <summary>A parsed GPU Engine instance name, cached across ticks.</summary>
        private sealed class EngineInstance
        {
            public string Name;      // retained only to verify hash hits
            public string Key;       // luid_..._phys_N
            public int EngType;      // 0 other, 1 3D, 2 copy, 3 video
            public bool Usable;
        }

        // Instance names are stable for the life of a process, so the string
        // scanning below runs once per instance rather than once per instance per
        // tick. Keyed by a hash of the raw LPWSTR so the lookup needs no string.
        private static readonly Dictionary<ulong, EngineInstance> _engineCache =
            new Dictionary<ulong, EngineInstance>();

        private static EngineInstance ParseEngineInstance(IntPtr namePtr)
        {
            ulong hash = PdhQuery.HashWide(namePtr);
            EngineInstance cached;
            if (_engineCache.TryGetValue(hash, out cached)
                && PdhQuery.EqualsWide(namePtr, cached.Name))
            {
                return cached;
            }

            // Cache miss: materialise the string once and parse it.
            //   pid_2328_luid_0x00000000_0x00011860_phys_0_eng_0_engtype_3d
            string inst = Marshal.PtrToStringUni(namePtr) ?? "";
            var e = new EngineInstance();
            e.Name = inst;

            int luidAt = inst.IndexOf("luid_", StringComparison.Ordinal);
            int engAt = luidAt < 0 ? -1 : inst.IndexOf("_eng_", luidAt, StringComparison.Ordinal);
            if (luidAt >= 0 && engAt >= 0)
            {
                e.Key = inst.Substring(luidAt, engAt - luidAt);
                e.Usable = true;
                int etAt = inst.IndexOf("engtype_", StringComparison.Ordinal);
                if (etAt >= 0)
                {
                    string t = inst.Substring(etAt + 8);
                    if (t.Equals("3D", StringComparison.OrdinalIgnoreCase)) e.EngType = 1;
                    else if (t.IndexOf("Copy", StringComparison.OrdinalIgnoreCase) >= 0) e.EngType = 2;
                    else if (t.IndexOf("Video", StringComparison.OrdinalIgnoreCase) >= 0) e.EngType = 3;
                }
            }

            // Processes come and go; without a bound this would grow forever on a
            // long-running dashboard.
            if (_engineCache.Count > 4096) _engineCache.Clear();
            _engineCache[hash] = e;
            return e;
        }

        /// <summary>The pre-optimisation aggregation, retained so --bench can show
        /// the difference rather than assert it. Materialises a managed string for
        /// every GPU Engine instance and re-parses it on every tick.</summary>
        private static List<GpuAdapter> AggregateGpuLegacy(PdhQuery pdh)
        {
            var map = new Dictionary<string, GpuAdapter>();
            foreach (var kv in pdh.Read("gpu_engine"))
            {
                string inst = kv.Key;
                int luidAt = inst.IndexOf("luid_", StringComparison.Ordinal);
                if (luidAt < 0) continue;
                int engAt = inst.IndexOf("_eng_", luidAt, StringComparison.Ordinal);
                if (engAt < 0) continue;

                string key = inst.Substring(luidAt, engAt - luidAt);
                string engtype = "";
                int etAt = inst.IndexOf("engtype_", StringComparison.Ordinal);
                if (etAt >= 0) engtype = inst.Substring(etAt + 8);

                GpuAdapter a;
                if (!map.TryGetValue(key, out a))
                {
                    a = new GpuAdapter();
                    a.Key = key;
                    map[key] = a;
                }
                a.UtilTotal += kv.Value;
                if (engtype.Equals("3D", StringComparison.OrdinalIgnoreCase)) a.Util3d += kv.Value;
                else if (engtype.IndexOf("Copy", StringComparison.OrdinalIgnoreCase) >= 0) a.UtilCopy += kv.Value;
                else if (engtype.IndexOf("Video", StringComparison.OrdinalIgnoreCase) >= 0) a.UtilVideo += kv.Value;
            }
            return new List<GpuAdapter>(map.Values);
        }

        private static List<GpuAdapter> AggregateGpu(PdhQuery pdh)
        {
            var map = new Dictionary<string, GpuAdapter>();

            pdh.ReadRaw("gpu_engine", delegate(IntPtr namePtr, double value)
            {
                EngineInstance e = ParseEngineInstance(namePtr);
                if (!e.Usable) return;

                GpuAdapter a;
                if (!map.TryGetValue(e.Key, out a))
                {
                    a = new GpuAdapter();
                    a.Key = e.Key;
                    map[e.Key] = a;
                }
                a.UtilTotal += value;
                if (e.EngType == 1) a.Util3d += value;
                else if (e.EngType == 2) a.UtilCopy += value;
                else if (e.EngType == 3) a.UtilVideo += value;
            });

            foreach (var kv in pdh.Read("gpu_dedicated"))
            {
                GpuAdapter a;
                if (!map.TryGetValue(kv.Key, out a))
                {
                    a = new GpuAdapter(); a.Key = kv.Key; map[kv.Key] = a;
                }
                a.DedicatedMb = kv.Value / (1024.0 * 1024.0);
            }
            foreach (var kv in pdh.Read("gpu_shared"))
            {
                GpuAdapter a;
                if (!map.TryGetValue(kv.Key, out a))
                {
                    a = new GpuAdapter(); a.Key = kv.Key; map[kv.Key] = a;
                }
                a.SharedMb = kv.Value / (1024.0 * 1024.0);
            }

            var list = new List<GpuAdapter>(map.Values);
            // Engine utilization is summed across every process on that adapter, so
            // it can exceed 100 when several engines are busy; clamp for display.
            foreach (GpuAdapter a in list)
            {
                if (a.Util3d > 100) a.Util3d = 100;
                if (a.UtilTotal > 100) a.UtilTotal = 100;
            }
            return list;
        }

        /// <summary>Decide which PDH adapter is the Radeon 860M.
        ///
        /// Windows always lists extra adapters (Microsoft Basic Render Driver, remote
        /// display shims) that report zero everything, so "smallest dedicated usage"
        /// would pick one of those rather than the real iGPU — drop them first.</summary>
        private static GpuAdapter PickIgpu(List<GpuAdapter> adapters, Nvml nvml, bool useNvml)
        {
            var live = new List<GpuAdapter>();
            foreach (GpuAdapter a in adapters)
                if (a.DedicatedMb > 0 || a.SharedMb > 0 || a.UtilTotal > 0) live.Add(a);
            if (live.Count == 0) return null;

            // When the RTX 5060 is awake it also shows up here. Identify it by matching
            // NVML's own VRAM figure and exclude it, so what remains is the iGPU.
            if (useNvml && nvml.Available && nvml.VramUsedMb.HasValue && live.Count > 1)
            {
                double target = nvml.VramUsedMb.Value;
                GpuAdapter best = null;
                double bestDiff = double.MaxValue;
                foreach (GpuAdapter a in live)
                {
                    double diff = Math.Abs(a.DedicatedMb - target);
                    if (diff < bestDiff) { bestDiff = diff; best = a; }
                }
                if (best != null && bestDiff < Math.Max(64.0, target * 0.25)) live.Remove(best);
            }

            live.Sort(delegate(GpuAdapter x, GpuAdapter y)
            {
                return y.DedicatedMb.CompareTo(x.DedicatedMb);
            });
            return live[0];
        }

        // ------------------------------------------------------------------- dGPU gating
        private static readonly DgpuGate _gate = new DgpuGate();

        /// <summary>Hybrid unless the helper positively says dGPU-only (raw 0).
        /// Not knowing is treated as Hybrid, the mode where a wrong guess costs
        /// battery; in dGPU-only mode the card is awake anyway.</summary>
        private static bool _assumeHybrid =
            Environment.GetEnvironmentVariable("LEGION_ASSUME_HYBRID") == "1";

        private static bool IsHybrid()
        {
            if (_assumeHybrid) return true;   // for testing the Hybrid path from dGPU mode
            SlowSnapshot slow = _slow;
            return !(slow != null && slow.GpuModeRaw.HasValue && slow.GpuModeRaw.Value == 0);
        }

        private static void PollDgpu(Nvml nvml)
        {
            bool hybrid = IsHybrid();
            if (!_gate.ShouldPoll(hybrid, nvml)) return;
            nvml.Poll();
            _gate.AfterPoll(hybrid, nvml);
        }

        // -------------------------------------------------------------------- frame build
        private static readonly Json J = new Json();
        private static long _lastTrayKey = -1, _lastTrayEmit;

        private static string BuildFrame(PdhQuery pdh, CpuSampler cpu, BatteryMonitor batt,
                                        Nvml nvml, bool useNvml, bool includeInventory)
        {
            SlowSnapshot slow = _slow;
            J.Reset();
            J.Obj();

            // --- tray frame: the whole point is that it is tiny ----------------
            // A hidden dashboard renders one number in a 16px icon and a
            // three-line tooltip. Emitting the full ~4 KB frame for that meant
            // the front-end ran a general-purpose JSON deserializer over
            // per-core arrays, process lists and a hardware inventory several
            // times a minute, purely to throw all of it away. This path emits
            // only the fields the tray can display, flat and unnested, which the
            // app reads with an allocation-free scanner (see app/FastJson.cs).
            //
            // Battery is deliberately absent: the tooltip no longer shows charge,
            // so BatteryMonitor.Poll() is skipped entirely in the fast loop and
            // there is nothing to report.
            if (_tray)
            {
                // Say nothing unless something the tray shows has changed. A
                // silent tick means the app's UI thread never wakes at all; an
                // idle machine changes none of these for minutes at a time. A
                // heartbeat every minute keeps the tooltip's load figure honest.
                double? tc = slow.CpuDieTempC.HasValue ? slow.CpuDieTempC : slow.SkinTempC;
                long key = (tc.HasValue ? (long)Math.Round(tc.Value) : 999)
                         | ((long)(cpu.Total / 5.0) << 10)
                         | ((long)(slow.Fans.Count > 0 ? (int)slow.Fans[0].Value : 0) << 20)
                         | ((long)(slow.PowerModeRaw.HasValue ? slow.PowerModeRaw.Value & 0xFF : 0xFF) << 40)
                         | ((long)(slow.GpuModeRaw.HasValue ? slow.GpuModeRaw.Value & 0xF : 0xF) << 48);
                long now = UnixMs();
                if (key == _lastTrayKey && now - _lastTrayEmit < 60000) return null;
                _lastTrayKey = key;
                _lastTrayEmit = now;

                J.Put("t", now);
                J.Put("tray", true);
                J.Put("lite", true);
                J.Put("cpu_load", cpu.Total, 1);
                J.PutN("cpu_die_temp_c", slow.CpuDieTempC, 1);
                J.PutN("cpu_skin_temp_c", slow.SkinTempC, 1);
                J.Put("cpu_temp_source", slow.TempSource);
                if (slow.Fans.Count > 0) J.Put("fan_rpm", slow.Fans[0].Value, 0);
                // Fn+Q mode and GPU mode, for the tooltip. Both come from the
                // helper's file, which the slow loop already reads.
                J.PutN("power_mode_raw", slow.PowerModeRaw);
                J.PutN("gpu_mode_raw", slow.GpuModeRaw);
                J.EndObj();
                return J.ToString();
            }

            J.Put("t", UnixMs());
            J.Put("tray", false);
            J.Put("pdh_primed", pdh.Primed);
            // Tells the front-end that absent fields are skipped-for-cost rather
            // than unreadable, so it does not render them as failed sensors.
            J.Put("lite", _lite);

            // --- CPU ---
            J.Put("cpu_load", cpu.Total, 1);
            J.Arr("cpu_cores");
            for (int i = 0; i < cpu.PerCore.Length; i++) J.RawVal(cpu.PerCore[i], 1);
            J.EndArr();
            J.PutN("cpu_die_temp_c", slow.CpuDieTempC, 1);
            J.PutN("cpu_skin_temp_c", slow.SkinTempC, 1);
            J.Put("cpu_temp_source", slow.TempSource);

            // --- memory ---
            double ramTotal, ramUsed, ramPct, commitTotal, commitUsed;
            SysInfo.ReadMemory(out ramTotal, out ramUsed, out ramPct, out commitTotal, out commitUsed);
            J.Put("ram_total_gb", ramTotal, 2);
            J.Put("ram_used_gb", ramUsed, 2);
            J.Put("ram_used_pct", ramPct, 1);
            J.Put("commit_total_gb", commitTotal, 2);
            J.Put("commit_used_gb", commitUsed, 2);
            J.Put("uptime_sec", SysInfo.UptimeSeconds());

            // --- GPUs ---
            // In lite mode PDH is not collected at all, so aggregating the ~300
            // GPU Engine instances would just re-chew a stale buffer for a value
            // nothing displays.
            bool liteNow = _lite;
            List<GpuAdapter> adapters = liteNow ? new List<GpuAdapter>() : AggregateGpu(pdh);
            GpuAdapter igpu = liteNow ? null : PickIgpu(adapters, nvml, useNvml);
            if (igpu != null)
            {
                J.Put("igpu_load_pct", igpu.Util3d, 1);
                J.Put("igpu_load_total_pct", igpu.UtilTotal, 1);
                J.Put("igpu_copy_pct", igpu.UtilCopy, 1);
                J.Put("igpu_video_pct", igpu.UtilVideo, 1);
                J.Put("igpu_vram_used_mb", igpu.DedicatedMb, 1);
                J.Put("igpu_shared_mb", igpu.SharedMb, 1);
            }
            J.Put("igpu_vram_total_mb", _inv.IgpuVramTotalMb);

            J.Arr("gpu_adapters");
            foreach (GpuAdapter a in adapters)
            {
                J.Obj();
                J.Put("key", a.Key);
                J.Put("util_3d", a.Util3d, 1);
                J.Put("util_total", a.UtilTotal, 1);
                J.Put("dedicated_mb", a.DedicatedMb, 1);
                J.Put("shared_mb", a.SharedMb, 1);
                J.EndObj();
            }
            J.EndArr();

            bool dgpuOn = useNvml && nvml.Available && nvml.TempC.HasValue;
            J.Put("dgpu_active", dgpuOn);
            J.Put("dgpu_powered_off", useNvml && nvml.PoweredOff);
            J.Put("dgpu_dstate", _gate.DState);
            J.Put("dgpu_state", useNvml ? _gate.State : "off");
            J.PutN("dgpu_temp_c", nvml.TempC);
            J.PutN("dgpu_util", nvml.UtilPct);
            J.PutN("dgpu_mem_util", nvml.MemUtilPct);
            J.PutN("dgpu_power_w", nvml.PowerW, 1);
            J.PutN("dgpu_power_limit_w", nvml.PowerLimitW, 1);
            J.PutN("dgpu_clock_mhz", nvml.ClockMhz);
            J.PutN("dgpu_mem_clock_mhz", nvml.MemClockMhz);
            J.PutN("dgpu_fan_pct", nvml.FanPct);
            J.PutN("dgpu_pstate", nvml.PState);
            J.PutN("dgpu_vram_used_mb", nvml.VramUsedMb);
            J.PutN("dgpu_vram_total_mb", nvml.VramTotalMb);

            // --- battery ---
            J.PutN("batt_pct", batt.ChargePct);
            J.PutN("batt_flow_w", batt.FlowW, 2);
            J.PutN("batt_voltage_v", batt.VoltageV, 2);
            J.Put("batt_ac_online", batt.AcOnline);
            J.Put("batt_charging", batt.Charging);
            J.Put("batt_discharging", batt.Discharging);
            J.Put("batt_critical", batt.Critical);
            J.PutN("batt_seconds_left", batt.SecondsLeft);
            J.PutN("batt_remaining_mwh", batt.RemainingMwh);
            J.Put("batt_full_mwh", (long)batt.FullChargeCapacityMwh);
            J.Put("batt_design_mwh", (long)batt.DesignCapacityMwh);
            J.Put("batt_cycles", (long)batt.CycleCount);
            J.PutN("batt_health_pct", batt.HealthPct, 1);
            J.Put("batt_chemistry", batt.Chemistry);

            // --- throughput ---
            if (liteNow)
            {
                // Same reasoning as the GPU block: no fresh PDH data, nothing
                // rendering it.
                J.PutN("net_rx_bps", (double?)null, 0);
                J.PutN("net_tx_bps", (double?)null, 0);
                J.PutN("disk_read_bps", (double?)null, 0);
                J.PutN("disk_write_bps", (double?)null, 0);
                J.PutN("disk_active_pct", (double?)null, 1);
            }
            else
            {
                J.Put("net_rx_bps", pdh.Has("net_recv") ? SumExcludingLoopback(pdh, "net_recv") : 0, 0);
                J.Put("net_tx_bps", pdh.Has("net_sent") ? SumExcludingLoopback(pdh, "net_sent") : 0, 0);
                J.Put("disk_read_bps", pdh.Sum("disk_read"), 0);
                J.Put("disk_write_bps", pdh.Sum("disk_write"), 0);
                J.Put("disk_active_pct", Math.Min(100.0, pdh.Sum("disk_active")), 1);
            }

            // --- Lenovo / thermal extras ---
            J.Put("helper_available", slow.HelperAvailable);
            J.PutN("power_mode_raw", slow.PowerModeRaw);
            J.PutN("gpu_mode_raw", slow.GpuModeRaw);
            J.PutN("thermal_mode_raw", slow.ThermalModeRaw);
            J.PutN("ssd_temp_c", slow.SsdTempC, 1);
            J.PutN("ssd_wear_pct", slow.SsdWearPct, 1);
            J.PutN("ssd_power_on_hours", slow.SsdPowerOnHours);

            J.Arr("fans");
            foreach (var f in slow.Fans)
            {
                J.Obj();
                J.Put("name", f.Key);
                J.Put("rpm", f.Value, 0);
                J.EndObj();
            }
            J.EndArr();
            J.Put("fan_min_rpm", slow.FanMinRpm);
            J.Put("fan_max_rpm", slow.FanMaxRpm);

            // Every EC thermal zone the firmware exposes. Sensor 1 drives fan 1 and is
            // the CPU zone; the rest are reported by number rather than guessed at.
            J.Arr("ec_sensors");
            foreach (var s in slow.EcSensors)
            {
                J.Obj();
                J.Put("id", (long)s.Key);
                J.Put("c", s.Value, 1);
                J.EndObj();
            }
            J.EndArr();

            // --- volumes ---
            J.Arr("disks");
            foreach (VolumeInfo v in slow.Volumes)
            {
                J.Obj();
                J.Put("drive", v.Drive);
                J.Put("label", v.Label);
                J.Put("total_gb", v.TotalGb, 1);
                J.Put("used_gb", v.UsedGb, 1);
                J.Put("free_gb", v.FreeGb, 1);
                J.Put("pct", v.Pct, 1);
                J.EndObj();
            }
            J.EndArr();

            // --- top processes ---
            J.Arr("top_procs");
            foreach (ProcInfo p in slow.TopProcs)
            {
                J.Obj();
                J.Put("pid", p.Pid);
                J.Put("name", p.Name);
                J.Put("cpu_pct", p.CpuPct, 1);
                J.Put("mem_mb", p.MemMb, 1);
                J.EndObj();
            }
            J.EndArr();

            // --- inventory (streamed once it lands, so the TUI can fill in late) ---
            if (_inv.Ready || includeInventory)
            {
                J.Obj("inventory");
                J.Put("cpu_model", _inv.CpuModel);
                J.Put("cpu_cores", _inv.CpuCores);
                J.Put("cpu_threads", _inv.CpuThreads);
                J.Put("igpu_name", _inv.IgpuName);
                J.Put("igpu_driver", _inv.IgpuDriver);
                J.Put("dgpu_name", nvml.Name != null ? nvml.Name : _inv.DgpuName);
                J.Put("dgpu_driver", _inv.DgpuDriver);
                J.Put("dgpu_driver_release", _inv.DgpuDriverRelease);
                J.Put("dgpu_pnp_status", _inv.DgpuPnpStatus);
                J.Put("igpu_vram_total_mb", _inv.IgpuVramTotalMb);
                J.Put("bios_version", _inv.BiosVersion);
                J.Put("board_model", _inv.BoardModel);
                J.Put("host", _inv.Host);
                J.Put("os_name", _inv.OsName);
                J.Put("ssd_model", _inv.SsdModel);
                J.Put("ssd_health", _inv.SsdHealth);
                J.Put("ram_speed_mhz", _inv.RamSpeedMhz);
                J.Obj("drivers");
                foreach (var kv in _inv.Drivers) J.Put(kv.Key, kv.Value);
                J.EndObj();
                J.Arr("problem_devices");
                foreach (string p in _inv.ProblemDevices) { J.RawStr(p); }
                J.EndArr();
                J.EndObj();
            }

            J.EndObj();
            return J.ToString();
        }

        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Computed by hand rather than via DateTimeOffset.ToUnixTimeMilliseconds,
        /// which only exists from .NET Framework 4.6 onward.</summary>
        private static long UnixMs()
        {
            return (long)(DateTime.UtcNow - Epoch).TotalMilliseconds;
        }

        /// <summary>Loopback and filter pseudo-adapters would double-count local
        /// traffic, so they're excluded from the network totals.</summary>
        private static double SumExcludingLoopback(PdhQuery pdh, string counter)
        {
            double total = 0;
            foreach (var kv in pdh.Read(counter))
            {
                string n = kv.Key;
                if (n.IndexOf("Loopback", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (n.IndexOf("isatap", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (n.IndexOf("Teredo", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                total += kv.Value;
            }
            return total;
        }
    }

    /// <summary>Opt-in cycle profiler (LEGION_COLLECTOR_PROF=1): exact CPU cycles
    /// per section of the fast loop and per slow-loop run, reported on stderr
    /// every 30 s. Cycle counts, not wall time or GetThreadTimes, because the
    /// latter is charged in 15.6 ms ticks and cannot see a microsecond wakeup.</summary>
    internal static class Prof
    {
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr h, out ulong c);

        private static readonly bool On =
            Environment.GetEnvironmentVariable("LEGION_COLLECTOR_PROF") == "1";
        private static readonly ulong[] _acc = new ulong[5];
        private static ulong _last, _slowAcc;
        private static int _ticks, _slowRuns;
        private static readonly Stopwatch _since = Stopwatch.StartNew();

        public static ulong Now()
        {
            if (!On) return 0;
            ulong c; QueryThreadCycleTime(GetCurrentThread(), out c); return c;
        }
        public static void Tick() { if (On) { _last = Now(); _ticks++; } }
        public static void Mark(int i) { if (!On) return; ulong n = Now(); _acc[i] += n - _last; _last = n; }
        public static void Slow(ulong c) { if (On) { _slowAcc += c; _slowRuns++; } }

        public static void Report()
        {
            if (!On || _since.ElapsedMilliseconds < 30000) return;
            Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "prof {0} ticks: pdh/nvml {1:N0} cpu {2:N0} frame {3:N0} write {4:N0} trim {5:N0} | slow {6} runs avg {7:N0} cyc",
                _ticks, Avg(0), Avg(1), Avg(2), Avg(3), Avg(4), _slowRuns,
                _slowRuns > 0 ? _slowAcc / (ulong)_slowRuns : 0));
            for (int i = 0; i < _acc.Length; i++) _acc[i] = 0;
            _ticks = 0; _slowAcc = 0; _slowRuns = 0;
            _since.Restart();
        }
        private static ulong Avg(int i) { return _ticks > 0 ? _acc[i] / (ulong)_ticks : 0; }
    }
}
