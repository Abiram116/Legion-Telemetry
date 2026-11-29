// Owns legion-collector.exe and turns its NDJSON stream into typed snapshots.
//
// The app deliberately reuses the same collector binary the terminal UI uses,
// rather than re-implementing sensor reading in-process. That collector is the
// piece that knows which thermal zone actually tracks the CPU, how to avoid
// waking a parked dGPU, and which NVMe "sensors" are really SMART thresholds —
// duplicating that logic is how the two front-ends would silently drift apart.
// The cost is one extra process at ~0.9% of a core, measured.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

namespace LegionApp
{
    internal sealed class FanReading
    {
        public string Name;
        public double Rpm;
    }

    internal sealed class ZoneReading
    {
        public int Id;
        public double C;
    }

    internal sealed class DiskReading
    {
        public string Drive;
        public string Label;
        public double TotalGb, UsedGb, FreeGb, Pct;
    }

    internal sealed class ProcReading
    {
        public string Name;
        public double CpuPct, MemMb;
    }

    /// <summary>One decoded frame. Every field is nullable because the collector
    /// emits JSON null for a sensor it could not read, which must stay
    /// distinguishable from a genuine zero.</summary>
    internal sealed class Snapshot
    {
        // Shared immutable empties. A tray frame carries none of these, and
        // handing out one shared instance rather than four fresh Lists per frame
        // is most of what makes the hidden path allocation-free. Safe only
        // because nothing outside Feed.Parse ever mutates them -- the UI reads.
        internal static readonly double[] NoDoubles = new double[0];
        internal static readonly List<FanReading> NoFans = new List<FanReading>();
        internal static readonly List<ZoneReading> NoZones = new List<ZoneReading>();
        internal static readonly List<DiskReading> NoDisks = new List<DiskReading>();
        internal static readonly List<ProcReading> NoProcs = new List<ProcReading>();
        internal static readonly Dictionary<string, string> NoDrivers = new Dictionary<string, string>();

        /// <summary>True for a minimal tray frame: only CPU load/temp and fan
        /// RPM are populated. Everything else is absent because it was never
        /// gathered, not because a sensor failed.</summary>
        public bool IsTray;

        public double? CpuLoad, CpuTemp, CpuPackageW, CpuClockMhz;
        public string CpuTempSource = "";
        /// <summary>Load per LOGICAL processor (thread), not per core.</summary>
        public double[] CpuCores = NoDoubles;
        /// <summary>Physical cores, from the inventory; 0 until it arrives.</summary>
        public int CpuPhysCores;

        public double? RamUsedGb, RamTotalGb, RamPct, CommitUsedGb, CommitTotalGb;
        public long? UptimeSec;

        public double? IgpuLoad, IgpuVramUsed, IgpuVramTotal, IgpuTemp, IgpuPowerW, IgpuClockMhz;
        public bool IgpuDisabled;

        public bool DgpuActive;
        public double? DgpuTemp, DgpuUtil, DgpuPowerW, DgpuVramUsed, DgpuVramTotal, DgpuHotspot;

        public double? BattPct, BattFlowW, BattHealthPct;
        public bool BattCharging, BattDischarging, BattAcOnline;
        public long? BattCycles, BattSecondsLeft;

        public double? NetRx, NetTx, DiskRead, DiskWrite, DiskActive;
        public double? SsdTemp, RamDimmTemp;

        public bool HelperAvailable;
        public string PowerMode = "—";
        public string GpuMode = "—";
        /// <summary>Title-case forms for the tray tooltip ("Quiet", "Hybrid").</summary>
        public string PowerModeName = "";
        public string GpuModeShort = "";
        public double FanMax = 4600;

        public List<FanReading> Fans = NoFans;
        public List<ZoneReading> Zones = NoZones;
        public List<DiskReading> Disks = NoDisks;
        public List<ProcReading> Procs = NoProcs;

        public string CpuModel, DgpuName, BiosVersion, Host, OsName, SsdModel, BoardModel;
        public Dictionary<string, string> Drivers = NoDrivers;

        /// <summary>Human label for whichever temperature source the collector
        /// chose. Only LHM reports true die silicon; the others are
        /// heatsink-coupled and read lower, so the UI always says which is which
        /// rather than presenting them all as "CPU temp".</summary>
        public string TempSourceLabel()
        {
            switch (CpuTempSource)
            {
                case "ec-zone4": return "EC zone 4";
                case "acpi-tz01": return "TZ01";
                default: return CpuTemp.HasValue ? "sensor" : "no sensor";
            }
        }
    }

    /// <summary>Fixed-capacity ring of recent samples for the charts.</summary>
    internal sealed class Series
    {
        private readonly double[] _buf;
        private int _count, _head;

        public Series(int capacity) { _buf = new double[capacity]; }

        public int Count { get { return _count; } }

        public void Push(double v)
        {
            _buf[_head] = v;
            _head = (_head + 1) % _buf.Length;
            if (_count < _buf.Length) _count++;
        }

        public void PushOpt(double? v) { if (v.HasValue) Push(v.Value); }

        // Scratch buffer reused across calls. Recent() is called once per chart on
        // every repaint -- seven times a frame, several frames a second -- and each
        // call used to allocate a fresh array of up to 900 doubles purely to hand
        // it to the renderer and drop it. The result is consumed synchronously
        // inside one paint and never retained, so one buffer per series is safe.
        //
        // Length is returned separately because the buffer is deliberately allowed
        // to be longer than the data: callers must respect `count`, not `.Length`.
        private double[] _scratch;

        /// <summary>The most recent `n` samples, oldest first, so charts can draw
        /// left-to-right with the newest value at the right edge. The returned
        /// array is reused -- copy it if you need to keep it.</summary>
        public double[] Recent(int n, out int count)
        {
            int take = Math.Min(n, _count);
            if (_scratch == null || _scratch.Length < take) _scratch = new double[Math.Max(take, 64)];
            for (int i = 0; i < take; i++)
            {
                int idx = ((_head - take + i) % _buf.Length + _buf.Length) % _buf.Length;
                _scratch[i] = _buf[idx];
            }
            count = take;
            return _scratch;
        }

        /// <summary>Allocating overload, for the few callers that want an array
        /// sized exactly to the data.</summary>
        public double[] Recent(int n)
        {
            int take;
            double[] buf = Recent(n, out take);
            var outp = new double[take];
            Array.Copy(buf, outp, take);
            return outp;
        }
    }

    internal sealed class History
    {
        private const int Cap = 900; // 15 minutes at 1 Hz
        public readonly Series CpuLoad = new Series(Cap);
        public readonly Series CpuTemp = new Series(Cap);
        public readonly Series Ram = new Series(Cap);
        public readonly Series IgpuLoad = new Series(Cap);
        public readonly Series Fan1 = new Series(Cap);
        public readonly Series NetRx = new Series(Cap);
        public readonly Series NetTx = new Series(Cap);
        public readonly Series DiskRw = new Series(Cap);

        public void Ingest(Snapshot s)
        {
            CpuLoad.PushOpt(s.CpuLoad);
            CpuTemp.PushOpt(s.CpuTemp);
            Ram.PushOpt(s.RamPct);
            if (!s.IgpuDisabled) IgpuLoad.PushOpt(s.IgpuLoad);
            if (s.Fans.Count > 0) Fan1.Push(s.Fans[0].Rpm);
            NetRx.PushOpt(s.NetRx);
            NetTx.PushOpt(s.NetTx);
            // Combined disk activity: two separate charts for read and write would
            // each be mostly flat, and what people actually want to see is "is the
            // disk busy".
            double rw = (s.DiskRead.HasValue ? s.DiskRead.Value : 0)
                      + (s.DiskWrite.HasValue ? s.DiskWrite.Value : 0);
            DiskRw.Push(rw);
        }
    }

    internal sealed class Feed : IDisposable
    {
        private readonly string _exePath;
        private Process _proc;
        private Thread _reader;
        private volatile bool _stop;

        private readonly object _lock = new object();
        private Snapshot _latest = new Snapshot();
        private readonly History _history = new History();
        private long _version;

        /// <summary>Raised on the reader thread whenever a frame is decoded.
        /// Subscribers must marshal to the UI thread themselves.</summary>
        public event Action FrameArrived;

        public bool Connected { get; private set; }
        public string LastError { get; private set; }

        public Feed(string collectorPath) { _exePath = collectorPath; }

        public long Version { get { return Interlocked.Read(ref _version); } }

        /// <summary>Snapshot and history are handed out under one lock so the UI
        /// never paints a frame's numbers against a different frame's charts.</summary>
        public void Read(out Snapshot snap, out History hist)
        {
            lock (_lock)
            {
                snap = _latest;
                hist = _history;
            }
        }

        [System.Runtime.InteropServices.DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        /// <summary>Trim the collector's resident set too. As the parent process we
        /// already hold a handle with the rights this needs.</summary>
        public void TrimCollectorMemory()
        {
            try
            {
                if (_proc != null && !_proc.HasExited) EmptyWorkingSet(_proc.Handle);
            }
            catch (Exception) { }
        }

        // Control lines are queued and written by one dedicated thread rather than
        // written inline. Two reasons, both about not freezing the UI:
        //   * These are called from the window's show/hide path, which is a
        //     message-pump callback. Writing to a pipe there means a collector
        //     that is slow to drain its stdin stalls the whole interface.
        //   * A single draining thread preserves order, which matters: "tray 1"
        //     followed by "procs 0" must not arrive reversed.
        private readonly Queue<string> _ctlQueue = new Queue<string>();
        private readonly AutoResetEvent _ctlSignal = new AutoResetEvent(false);
        private Thread _ctlThread;

        /// <summary>Retune the collector's cadence without restarting it.
        /// Accepts "interval &lt;ms&gt;", "slow &lt;ms&gt;", "lite", "tray" and
        /// "procs"; the collector clamps values to sane bounds on its side.
        /// Returns immediately -- the write happens on the writer thread.</summary>
        public void SendControl(string line)
        {
            lock (_ctlQueue)
            {
                // Bound the queue: if the collector has wedged entirely there is no
                // point accumulating retunes that will never be read.
                if (_ctlQueue.Count > 64) return;
                _ctlQueue.Enqueue(line);
            }
            _ctlSignal.Set();
        }

        private void ControlWriteLoop()
        {
            while (!_stop)
            {
                _ctlSignal.WaitOne(500);
                while (!_stop)
                {
                    string line;
                    lock (_ctlQueue)
                    {
                        if (_ctlQueue.Count == 0) break;
                        line = _ctlQueue.Dequeue();
                    }
                    try
                    {
                        if (_proc == null || _proc.HasExited) continue;
                        StreamWriter w = _proc.StandardInput;
                        if (w == null) continue;
                        w.WriteLine(line);
                        w.Flush();
                    }
                    catch (Exception) { }
                }
            }
        }

        public void Start(int intervalMs)
        {
            var psi = new ProcessStartInfo(_exePath, "--interval-ms " + intervalMs.ToString(CultureInfo.InvariantCulture));
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = false;
            // Redirected so the app can retune the sampling cadence at runtime via
            // the collector's control channel.
            psi.RedirectStandardInput = true;
            // Without this a console window flashes up behind the dashboard on
            // every launch, since the collector is a console application.
            psi.CreateNoWindow = true;

            try
            {
                _proc = Process.Start(psi);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return;
            }

            _reader = new Thread(ReadLoop);
            _reader.IsBackground = true;
            _reader.Start();

            _ctlThread = new Thread(ControlWriteLoop);
            _ctlThread.IsBackground = true;
            _ctlThread.Start();
        }

        private void ReadLoop()
        {
            var ser = new JavaScriptSerializer();
            // Frames carry the full hardware inventory plus per-core and per-process
            // arrays; the default 4 MB cap is ample but the depth limit is not.
            ser.MaxJsonLength = 16 * 1024 * 1024;

            try
            {
                StreamReader stdout = _proc.StandardOutput;
                string line;
                while (!_stop && (line = stdout.ReadLine()) != null)
                {
                    // No Trim(): it allocates a copy of every line, and the
                    // collector never emits leading or trailing space anyway.
                    if (line.Length < 2) continue;
                    Snapshot snap;
                    bool tray = FastJson.Flag(line, "\"tray\":");
                    try
                    {
                        if (tray)
                        {
                            snap = ParseTray(line);
                        }
                        else
                        {
                            var d = ser.Deserialize<Dictionary<string, object>>(line);
                            if (d == null) continue;
                            snap = Parse(d);
                        }
                    }
                    catch (Exception)
                    {
                        continue; // a malformed line is not worth tearing the app down
                    }

                    lock (_lock)
                    {
                        _latest = snap;
                        // Tray frames are sampled every few seconds, not at 1 Hz,
                        // and carry none of the series the charts plot. Feeding
                        // them in would stretch the time axis and push fake zeros
                        // into the disk/network history, so the charts simply pause
                        // while the window is hidden.
                        if (!snap.IsTray) _history.Ingest(snap);
                    }
                    Connected = true;
                    Interlocked.Increment(ref _version);

                    Action h = FrameArrived;
                    if (h != null) h();
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        /// <summary>Decode a minimal tray frame. Everything the tray icon and its
        /// tooltip can actually show, and nothing else -- see FastJson for why
        /// this does not go through the real deserializer.</summary>
        private static Snapshot ParseTray(string line)
        {
            var s = new Snapshot();
            s.IsTray = true;
            s.CpuLoad = FastJson.Num(line, "\"cpu_load\":");
            s.CpuTemp = FastJson.Num(line, "\"cpu_die_temp_c\":");
            if (!s.CpuTemp.HasValue) s.CpuTemp = FastJson.Num(line, "\"cpu_skin_temp_c\":");
            s.CpuTempSource = FastJson.Str(line, "\"cpu_temp_source\":") ?? "";

            double? pm = FastJson.Num(line, "\"power_mode_raw\":");
            double? gm = FastJson.Num(line, "\"gpu_mode_raw\":");
            s.PowerModeName = PowerModeName(pm.HasValue ? (int?)(int)pm.Value : null);
            s.GpuModeShort = GpuModeShort(gm.HasValue ? (int?)(int)gm.Value : null);

            double? rpm = FastJson.Num(line, "\"fan_rpm\":");
            if (rpm.HasValue)
            {
                var f = new FanReading();
                f.Name = "Fan 1";
                f.Rpm = rpm.Value;
                s.Fans = new List<FanReading>(1);
                s.Fans.Add(f);
            }
            return s;
        }

        // ------------------------------------------------------------- parsing
        private static Snapshot Parse(Dictionary<string, object> d)
        {
            var s = new Snapshot();

            s.CpuLoad = Dbl(d, "cpu_load");
            s.CpuTemp = Dbl(d, "cpu_die_temp_c");
            if (!s.CpuTemp.HasValue) s.CpuTemp = Dbl(d, "cpu_skin_temp_c");
            s.CpuTempSource = Str(d, "cpu_temp_source") ?? "";
            s.CpuPackageW = Dbl(d, "cpu_package_w");
            s.CpuClockMhz = Dbl(d, "cpu_clock_mhz");
            s.CpuCores = DblArray(d, "cpu_cores");

            s.RamUsedGb = Dbl(d, "ram_used_gb");
            s.RamTotalGb = Dbl(d, "ram_total_gb");
            s.RamPct = Dbl(d, "ram_used_pct");
            s.CommitUsedGb = Dbl(d, "commit_used_gb");
            s.CommitTotalGb = Dbl(d, "commit_total_gb");
            s.UptimeSec = Lng(d, "uptime_sec");

            s.IgpuLoad = Dbl(d, "igpu_load_pct");
            s.IgpuVramUsed = Dbl(d, "igpu_vram_used_mb");
            s.IgpuVramTotal = Dbl(d, "igpu_vram_total_mb");
            s.IgpuTemp = Dbl(d, "igpu_temp_c");
            s.IgpuPowerW = Dbl(d, "igpu_power_w");
            s.IgpuClockMhz = Dbl(d, "igpu_clock_mhz");

            int? gpuMode = Int(d, "gpu_mode_raw");
            // Mode 0 is dGPU-only, which is exactly when the iGPU is powered down.
            // This previously tested for 3 and so never fired, leaving the iGPU
            // panel showing a live-looking 0% while the chip was actually off.
            s.IgpuDisabled = gpuMode.HasValue && gpuMode.Value == 0;
            s.GpuMode = GpuModeText(gpuMode);
            int? pmRaw = Int(d, "power_mode_raw");
            s.PowerMode = PowerModeText(pmRaw);
            s.PowerModeName = PowerModeName(pmRaw);
            s.GpuModeShort = GpuModeShort(gpuMode);

            s.DgpuActive = Bln(d, "dgpu_active");
            s.DgpuTemp = Dbl(d, "dgpu_temp_c");
            s.DgpuUtil = Dbl(d, "dgpu_util");
            s.DgpuPowerW = Dbl(d, "dgpu_power_w");
            s.DgpuVramUsed = Dbl(d, "dgpu_vram_used_mb");
            s.DgpuVramTotal = Dbl(d, "dgpu_vram_total_mb");
            s.DgpuHotspot = Dbl(d, "dgpu_hotspot_c");

            s.BattPct = Dbl(d, "batt_pct");
            s.BattFlowW = Dbl(d, "batt_flow_w");
            s.BattHealthPct = Dbl(d, "batt_health_pct");
            s.BattCharging = Bln(d, "batt_charging");
            s.BattDischarging = Bln(d, "batt_discharging");
            s.BattAcOnline = Bln(d, "batt_ac_online");
            s.BattCycles = Lng(d, "batt_cycles");
            s.BattSecondsLeft = Lng(d, "batt_seconds_left");

            s.NetRx = Dbl(d, "net_rx_bps");
            s.NetTx = Dbl(d, "net_tx_bps");
            s.DiskRead = Dbl(d, "disk_read_bps");
            s.DiskWrite = Dbl(d, "disk_write_bps");
            s.DiskActive = Dbl(d, "disk_active_pct");
            s.SsdTemp = Dbl(d, "ssd_temp_c");
            s.RamDimmTemp = Dbl(d, "ram_dimm_temp_c");

            s.HelperAvailable = Bln(d, "helper_available");
            double? fanMax = Dbl(d, "fan_max_rpm");
            if (fanMax.HasValue && fanMax.Value > 0) s.FanMax = fanMax.Value;

            // Each list is allocated only if the frame actually carries rows, so
            // a frame with (say) no disks keeps the shared empty instance.
            foreach (var row in Rows(d, "fans"))
            {
                double? rpm = Dbl(row, "rpm");
                if (!rpm.HasValue) continue;
                var f = new FanReading();
                f.Name = Str(row, "name");
                f.Rpm = rpm.Value;
                if (s.Fans == Snapshot.NoFans) s.Fans = new List<FanReading>(4);
                s.Fans.Add(f);
            }

            foreach (var row in Rows(d, "ec_sensors"))
            {
                int? id = Int(row, "id");
                double? c = Dbl(row, "c");
                if (!id.HasValue || !c.HasValue) continue;
                var z = new ZoneReading();
                z.Id = id.Value;
                z.C = c.Value;
                if (s.Zones == Snapshot.NoZones) s.Zones = new List<ZoneReading>(8);
                s.Zones.Add(z);
            }

            foreach (var row in Rows(d, "disks"))
            {
                var dk = new DiskReading();
                dk.Drive = Str(row, "drive");
                dk.Label = Str(row, "label");
                dk.TotalGb = Dbl(row, "total_gb") ?? 0;
                dk.UsedGb = Dbl(row, "used_gb") ?? 0;
                dk.FreeGb = Dbl(row, "free_gb") ?? 0;
                dk.Pct = Dbl(row, "pct") ?? 0;
                if (s.Disks == Snapshot.NoDisks) s.Disks = new List<DiskReading>(4);
                s.Disks.Add(dk);
            }

            foreach (var row in Rows(d, "top_procs"))
            {
                var p = new ProcReading();
                p.Name = Str(row, "name");
                p.CpuPct = Dbl(row, "cpu_pct") ?? 0;
                p.MemMb = Dbl(row, "mem_mb") ?? 0;
                if (s.Procs == Snapshot.NoProcs) s.Procs = new List<ProcReading>(28);
                s.Procs.Add(p);
            }

            object invObj;
            if (d.TryGetValue("inventory", out invObj))
            {
                var inv = invObj as Dictionary<string, object>;
                if (inv != null)
                {
                    s.CpuModel = Str(inv, "cpu_model");
                    // Inside "inventory", cpu_cores is the PHYSICAL count (an int);
                    // the top-level cpu_cores is the per-thread load array.
                    int? pc = Int(inv, "cpu_cores");
                    s.CpuPhysCores = pc.HasValue ? pc.Value : 0;
                    s.DgpuName = Str(inv, "dgpu_name");
                    s.BiosVersion = Str(inv, "bios_version");
                    s.Host = Str(inv, "host");
                    s.OsName = Str(inv, "os_name");
                    s.SsdModel = Str(inv, "ssd_model");
                    s.BoardModel = Str(inv, "board_model");
                    object drvObj;
                    if (inv.TryGetValue("drivers", out drvObj))
                    {
                        var drv = drvObj as Dictionary<string, object>;
                        if (drv != null && drv.Count > 0)
                        {
                            s.Drivers = new Dictionary<string, string>(drv.Count);
                            foreach (var kv in drv)
                                s.Drivers[kv.Key] = kv.Value == null ? "—" : kv.Value.ToString();
                        }
                    }
                }
            }

            return s;
        }

        // Mode mappings confirmed on BIOS RYCN29WW by toggling in Legion Space.
        private static string PowerModeText(int? raw)
        {
            string n = PowerModeName(raw);
            return n.Length == 0 ? "—" : n.ToUpperInvariant();
        }

        /// <summary>LENOVO_GAMEZONE_DATA.GetSmartFanMode, i.e. the Fn+Q mode.
        /// 224 is "Extreme", which newer Legion BIOSes add above Performance; it
        /// has not been seen on this one but costs nothing to name.</summary>
        internal static string PowerModeName(int? raw)
        {
            if (!raw.HasValue) return "";
            switch (raw.Value)
            {
                case 1: return "Quiet";
                case 2: return "Balanced";
                case 3: return "Performance";
                case 224: return "Extreme";
                case 0:
                case 255: return "Custom";
                default: return "Mode " + raw.Value.ToString(CultureInfo.InvariantCulture);
            }
        }

        internal static string GpuModeShort(int? raw)
        {
            if (!raw.HasValue) return "";
            switch (raw.Value)
            {
                case 0: return "dGPU";
                case 1: return "Hybrid";
                case 2: return "Hybrid auto";
                default: return "";
            }
        }

        /// <summary>Map LENOVO_GAMEZONE_DATA.GetIGPUModeStatus to a label.
        ///
        /// Established by reading the raw value with Legion Space set to a known
        /// mode, not from the method's name. The previous mapping was guessed and
        /// had it backwards: it reported "Hybrid · iGPU off" for a machine sitting
        /// in dGPU-only mode, and treated 3 as dGPU-only when 3 is not a mode at
        /// all (IsSupportIGPUMode returns 3 on this BIOS -- a capability bitmask,
        /// which is probably where the original guess came from).
        ///
        /// Confirmed on BIOS RYCN29WW:
        ///   0  Legion Space showed "dGPU Mode"     -> iGPU disabled
        ///   1  Legion Space showed "Hybrid Mode"   -> iGPU active
        ///
        /// 2 is Lenovo's auto/switchable variant on models that expose it. It has
        /// not been observed here, so it is labelled without claiming more than is
        /// known, and anything else is reported as unknown rather than guessed.</summary>
        private static string GpuModeText(int? raw)
        {
            if (!raw.HasValue) return "—";
            switch (raw.Value)
            {
                case 0: return "dGPU only";
                case 1: return "Hybrid · iGPU on";
                case 2: return "Hybrid · auto";
                default: return "mode " + raw.Value.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> d, string key)
        {
            var result = new List<Dictionary<string, object>>();
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return result;
            var list = o as IEnumerable;
            if (list == null) return result;
            foreach (object item in list)
            {
                var row = item as Dictionary<string, object>;
                if (row != null) result.Add(row);
            }
            return result;
        }

        private static double[] DblArray(Dictionary<string, object> d, string key)
        {
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return new double[0];
            var list = o as IEnumerable;
            if (list == null) return new double[0];
            var vals = new List<double>();
            foreach (object item in list)
            {
                if (item == null) continue;
                try { vals.Add(Convert.ToDouble(item, CultureInfo.InvariantCulture)); }
                catch (Exception) { }
            }
            return vals.ToArray();
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            object o;
            return (d.TryGetValue(key, out o) && o != null) ? o.ToString() : null;
        }

        private static double? Dbl(Dictionary<string, object> d, string key)
        {
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return null;
            try { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        private static int? Int(Dictionary<string, object> d, string key)
        {
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return null;
            try { return Convert.ToInt32(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        private static long? Lng(Dictionary<string, object> d, string key)
        {
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return null;
            try { return Convert.ToInt64(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        private static bool Bln(Dictionary<string, object> d, string key)
        {
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return false;
            try { return Convert.ToBoolean(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return false; }
        }

        public void Dispose()
        {
            _stop = true;
            try { _ctlSignal.Set(); } catch (Exception) { }   // wake the writer so it can exit
            try
            {
                if (_proc != null && !_proc.HasExited)
                {
                    // Closing our read end breaks the collector's stdout, which it
                    // treats as "the front-end is gone" and exits on. Kill is the
                    // fallback for the case where it is wedged elsewhere.
                    _proc.Kill();
                    _proc.WaitForExit(2000);
                }
            }
            catch (Exception) { }
            try { if (_proc != null) _proc.Dispose(); }
            catch (Exception) { }
        }
    }
}
