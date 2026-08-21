// Temperature / power / fan sources, in descending order of trustworthiness.
//
// Accuracy note for this machine (Legion 5 15AKP10, Ryzen AI 7 350 + RTX 5060):
//   1. LibreHardwareMonitor, if running with its Remote Web Server enabled,
//      publishes true CPU Tctl/Tdie, package power and per-core clocks over
//      HTTP. This is the only source of a real CPU die temperature here.
//      Confirmed on this machine: /amdcpu/0/temperature/2 = "Core (Tctl/Tdie)".
//      LHM's WMI provider (root\LibreHardwareMonitor / root\Hardware) was tried
//      first but is NOT registered on this LHM build — root\Hardware exists with
//      a schema but zero live instances, and root\LibreHardwareMonitor doesn't
//      exist at all. The web server (Options > Remote Web Server > Run, default
//      port 8085) is what is actually live, so that is the only path used.
//   2. Lenovo's LENOVO_GAMEZONE_DATA GetCPUTemp/GetGPUTemp return 0 on this BIOS
//      (verified), so they are treated as unsupported rather than trusted as 0 C.
//   3. \_TZ.TZ01 is the ONLY ACPI thermal zone present. Measurement
//      (tools/verify-cpu-sensor.sh) shows it tracks the CPU about as well as the
//      Lenovo EC's CPU zone, so despite the name it is a reasonable fallback.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;

namespace LegionCollector
{
    /// <summary>One poll's worth of LibreHardwareMonitor readings, plus when it
    /// was taken. Published as a whole so a reader never sees half of one poll
    /// and half of the next.</summary>
    internal sealed class LhmData
    {
        public double? CpuTempC, CpuPackageW, CpuMaxClockMhz;
        public double? IgpuTempC, IgpuLoadPct, IgpuPowerW, IgpuClockMhz;
        public double? DgpuTempC, DgpuHotspotC;
        public double? SsdTempC, RamDimmTempC;
        public readonly List<KeyValuePair<string, double>> Fans =
            new List<KeyValuePair<string, double>>();
        public readonly List<double> CoreClocks = new List<double>();
        public DateTime StampUtc;
    }

    /// <summary>Reads LibreHardwareMonitor's Remote Web Server (JSON over HTTP).
    /// Entirely optional — everything degrades gracefully when it is not running
    /// or the web server is not enabled.
    ///
    /// The HTTP call happens on its own thread, never on the caller's. Polling
    /// inline meant a LibreHardwareMonitor that was slow, starting up, or being
    /// shut down held the sensor thread for up to the full timeout, which stalled
    /// every OTHER sensor behind it and delayed the very fallback that exists for
    /// exactly that case. Now the sensor thread only ever reads the last
    /// published result: if that result is stale the source is reported
    /// unavailable immediately and the EC/ACPI fallback engages on the same tick.</summary>
    internal sealed class LhmSensors
    {
        /// <summary>Where LibreHardwareMonitor's Remote Web Server is listening.
        /// 8085 is its default, but the port is user-configurable in LHM itself,
        /// so this is overridable with --lhm-url rather than hardcoded.</summary>
        private string _url = "http://localhost:8085/data.json";
        public void SetUrl(string url)
        {
            if (!string.IsNullOrEmpty(url)) _url = url;
        }

        private const int TimeoutMs = 800;

        /// <summary>How old a poll may be and still count as live. Generous
        /// enough to survive one missed poll at the slowest cadence, tight
        /// enough that a dead LibreHardwareMonitor is noticed promptly.</summary>
        private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);

        private readonly JavaScriptSerializer _ser = new JavaScriptSerializer();
        private volatile LhmData _published;
        private Thread _poller;
        private volatile bool _stop;

        /// <summary>Poll period, tracked to the collector's own cadence so tray
        /// mode does not keep polling once a second.</summary>
        private volatile int _pollMs = 2000;
        public void SetPollInterval(int ms)
        {
            _pollMs = ms < 1000 ? 1000 : (ms > 30000 ? 30000 : ms);
        }

        public bool Available { get; private set; }

        // Curated picks the dashboard actually shows.
        public double? CpuTempC, CpuPackageW, CpuMaxClockMhz;
        public double? IgpuTempC, IgpuLoadPct, IgpuPowerW;
        public double? DgpuTempC, DgpuHotspotC;
        public double? SsdTempC;
        public double? IgpuClockMhz;
        public double? RamDimmTempC;
        public readonly List<KeyValuePair<string, double>> Fans =
            new List<KeyValuePair<string, double>>();
        public readonly List<double> CoreClocks = new List<double>();

        /// <summary>Start the background poller. Safe to call repeatedly.</summary>
        public void Rescan()
        {
            if (_poller != null) return;
            _poller = new Thread(PollLoop);
            _poller.IsBackground = true;
            _poller.Start();
        }

        public void Stop() { _stop = true; }

        private void PollLoop()
        {
            while (!_stop)
            {
                try
                {
                    Dictionary<string, object> root = FetchTree();
                    if (root != null)
                    {
                        var data = new LhmData();
                        Walk(root, data);
                        data.StampUtc = DateTime.UtcNow;
                        _published = data;
                    }
                    else
                    {
                        // Not running, or the web server is off. Drop the old
                        // reading rather than letting it age out slowly -- the
                        // fallback should engage now, not in twenty seconds.
                        _published = null;
                    }
                }
                catch (Exception) { _published = null; }

                for (int slept = 0; slept < _pollMs && !_stop; slept += 200)
                    Thread.Sleep(200);
            }
        }

        /// <summary>Copy the last published poll into the fields the frame
        /// builder reads. Never blocks.</summary>
        public void Refresh()
        {
            Rescan();   // first call starts the poller

            CpuTempC = CpuPackageW = CpuMaxClockMhz = null;
            IgpuTempC = IgpuLoadPct = IgpuPowerW = IgpuClockMhz = null;
            DgpuTempC = DgpuHotspotC = null;
            SsdTempC = RamDimmTempC = null;
            Fans.Clear();
            CoreClocks.Clear();

            LhmData d = _published;
            if (d == null || DateTime.UtcNow - d.StampUtc > StaleAfter)
            {
                Available = false;
                return;
            }

            CpuTempC = d.CpuTempC; CpuPackageW = d.CpuPackageW; CpuMaxClockMhz = d.CpuMaxClockMhz;
            IgpuTempC = d.IgpuTempC; IgpuLoadPct = d.IgpuLoadPct;
            IgpuPowerW = d.IgpuPowerW; IgpuClockMhz = d.IgpuClockMhz;
            DgpuTempC = d.DgpuTempC; DgpuHotspotC = d.DgpuHotspotC;
            SsdTempC = d.SsdTempC; RamDimmTempC = d.RamDimmTempC;
            Fans.AddRange(d.Fans);
            CoreClocks.AddRange(d.CoreClocks);
            Available = true;
        }

        private Dictionary<string, object> FetchTree()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(_url);
                req.Method = "GET";
                req.Timeout = TimeoutMs;
                req.ReadWriteTimeout = TimeoutMs;
                req.KeepAlive = false; // one-shot poll; no benefit to a persistent connection
                // No proxy, explicitly. Left unset, .NET runs WPAD auto-discovery
                // on the first request of the process -- a DNS/DHCP lookup that can
                // block for seconds, and is retried after it expires. For a request
                // to 127.0.0.1 that is pure latency, and it was enough to stall this
                // thread past its own timeout and leave the whole frame stale.
                req.Proxy = null;
                // Nagle costs a round-trip of delay on a small local request, and
                // Expect: 100-continue adds another handshake for no reason here.
                req.ServicePoint.Expect100Continue = false;
                req.ServicePoint.UseNagleAlgorithm = false;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var stream = resp.GetResponseStream())
                using (var reader = new StreamReader(stream))
                {
                    string json = reader.ReadToEnd();
                    return _ser.Deserialize<Dictionary<string, object>>(json);
                }
            }
            catch (Exception)
            {
                // Web server off, LHM not running, port changed, or a stalled
                // response past the timeout — all equally "not available right now".
                return null;
            }
        }

        /// <summary>Depth-first walk of LHM's sensor tree. Every leaf carries a
        /// "HardwareId" (an internal hardware node, e.g. "/amdcpu/0") or the more
        /// specific "SensorId" (e.g. "/amdcpu/0/temperature/2") plus a human "Text"
        /// name and a formatted "Value" string like "41.8 °C". The identifier
        /// scheme matches LHM's WMI-era Identifier field, so the classification
        /// logic below is unchanged from the WMI version — only how the tree is
        /// walked and how each node's fields are read is different.</summary>
        private void Walk(Dictionary<string, object> node, LhmData o)
        {
            string text = GetStr(node, "Text") ?? "";
            string id = GetStr(node, "SensorId") ?? GetStr(node, "HardwareId") ?? "";
            double? v = ParseLeadingDouble(GetStr(node, "Value"));

            if (v.HasValue && id.Length > 0)
            {
                bool isCpu = id.IndexOf("/amdcpu/", StringComparison.OrdinalIgnoreCase) >= 0
                          || id.IndexOf("/intelcpu/", StringComparison.OrdinalIgnoreCase) >= 0
                          || id.IndexOf("/cpu/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isAmdGpu = id.IndexOf("/gpu-amd/", StringComparison.OrdinalIgnoreCase) >= 0
                             || id.IndexOf("/amdgpu/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isNvGpu = id.IndexOf("/gpu-nvidia/", StringComparison.OrdinalIgnoreCase) >= 0
                            || id.IndexOf("/nvidiagpu/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isTemp = id.IndexOf("/temperature/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isPower = id.IndexOf("/power/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isClock = id.IndexOf("/clock/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isLoad = id.IndexOf("/load/", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isFan = id.IndexOf("/fan/", StringComparison.OrdinalIgnoreCase) >= 0
                          || id.IndexOf("/control/", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isTemp)
                {
                    if (isCpu && (text.IndexOf("Tctl", StringComparison.OrdinalIgnoreCase) >= 0
                               || text.IndexOf("Tdie", StringComparison.OrdinalIgnoreCase) >= 0
                               || text.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0
                               || text.Equals("CPU Cores", StringComparison.OrdinalIgnoreCase)))
                    {
                        // Prefer the hottest qualifying CPU sensor.
                        if (!o.CpuTempC.HasValue || v.Value > o.CpuTempC.Value) o.CpuTempC = v;
                    }
                    else if (isAmdGpu) { if (!o.IgpuTempC.HasValue || v.Value > o.IgpuTempC.Value) o.IgpuTempC = v; }
                    else if (isNvGpu)
                    {
                        if (text.IndexOf("Hot", StringComparison.OrdinalIgnoreCase) >= 0) o.DgpuHotspotC = v;
                        else if (!o.DgpuTempC.HasValue || v.Value > o.DgpuTempC.Value) o.DgpuTempC = v;
                    }
                    else if (id.IndexOf("/nvme/", StringComparison.OrdinalIgnoreCase) >= 0
                          || id.IndexOf("/hdd/", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // NVMe drives report several temperature probes PLUS SMART
                        // threshold limits disguised as sensors ("Warning
                        // Temperature", "Critical Temperature" -- firmware limits,
                        // not live readings). Confirmed on this machine: LHM listed
                        // Critical Temperature at 84 C for a drive that actually
                        // measured 43 C. "take the hottest" is right for CPU cores
                        // but wrong here, since it silently picks the limit instead
                        // of the reading. Composite Temperature is the SMART-
                        // standard overall figure and always wins when present;
                        // otherwise the first genuine (non-threshold) probe is kept.
                        bool isThreshold =
                               text.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) >= 0
                            || text.IndexOf("Critical", StringComparison.OrdinalIgnoreCase) >= 0
                            || text.IndexOf("Limit", StringComparison.OrdinalIgnoreCase) >= 0
                            || text.IndexOf("Threshold", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!isThreshold)
                        {
                            bool isComposite = text.IndexOf("Composite", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (isComposite || !o.SsdTempC.HasValue) o.SsdTempC = v;
                        }
                    }
                    else if (id.IndexOf("/memory/dimm/", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // Same trap as the NVMe case: each DIMM node exposes its
                        // real temperature under index 0 ("DIMM #N") plus four
                        // sensor-resolution/threshold entries at indices 1-5
                        // ("Thermal Sensor High Limit", "...Critical High Limit",
                        // etc). Only the exact "DIMM #N" label is a live reading;
                        // everything else on this node is metadata about the
                        // sensor itself, not a temperature to report.
                        if (text.StartsWith("DIMM #", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!o.RamDimmTempC.HasValue || v.Value > o.RamDimmTempC.Value)
                                o.RamDimmTempC = v;
                        }
                    }
                }
                else if (isPower)
                {
                    if (isCpu && text.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0)
                        o.CpuPackageW = v;
                    else if (isAmdGpu) o.IgpuPowerW = v;
                }
                else if (isClock)
                {
                    if (isCpu && text.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        o.CoreClocks.Add(v.Value);
                        if (!o.CpuMaxClockMhz.HasValue || v.Value > o.CpuMaxClockMhz.Value) o.CpuMaxClockMhz = v;
                    }
                    else if (isAmdGpu && text.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
                    {
                        // The iGPU node also carries "GPU SoC" and "GPU Memory"
                        // clocks on the same identifier prefix; matching the exact
                        // label rather than a substring keeps this to the one
                        // figure people mean by "GPU clock".
                        o.IgpuClockMhz = v;
                    }
                }
                else if (isLoad)
                {
                    if (isAmdGpu && text.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0)
                        o.IgpuLoadPct = v;
                }
                else if (isFan && id.IndexOf("/fan/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (v.Value > 0 || o.Fans.Count < 4)
                        o.Fans.Add(new KeyValuePair<string, double>(text, v.Value));
                }
            }

            object childrenObj;
            if (node.TryGetValue("Children", out childrenObj))
            {
                var children = childrenObj as System.Collections.IEnumerable;
                if (children != null)
                {
                    foreach (object child in children)
                    {
                        var childDict = child as Dictionary<string, object>;
                        if (childDict != null) Walk(childDict, o);
                    }
                }
            }
        }

        private static string GetStr(Dictionary<string, object> d, string k)
        {
            object o;
            return (d.TryGetValue(k, out o) && o != null) ? o.ToString() : null;
        }

        /// <summary>LHM formats values as e.g. "41.8 °C", "11.4 W", "34.816"
        /// (unitless). Parses the leading numeric run and ignores the trailing
        /// unit rather than requiring a specific format, since the unit and
        /// decimal precision both change with the user's LHM display settings.</summary>
        private static double? ParseLeadingDouble(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            int i = 0;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            int start = i;
            if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
            bool sawDigit = false;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.'))
            {
                if (char.IsDigit(s[i])) sawDigit = true;
                i++;
            }
            if (!sawDigit) return null;
            double v;
            if (double.TryParse(s.Substring(start, i - start), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out v))
                return v;
            return null;
        }
    }

    /// <summary>ACPI thermal zones. On this Legion only \_TZ.TZ01 exists and it
    /// tracks chassis temperature, so it is reported as a skin sensor.</summary>
    internal sealed class ThermalZones
    {
        public double? SkinTempC;

        public void Refresh()
        {
            SkinTempC = null;
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    @"root\CIMV2",
                    "SELECT Name, HighPrecisionTemperature FROM " +
                    "Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject mo in results)
                    {
                        object raw = mo["HighPrecisionTemperature"];
                        if (raw != null)
                        {
                            double deciK = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                            double c = (deciK / 10.0) - 273.15;
                            // Reject obviously dead zones.
                            if (c > 0 && c < 125 && (!SkinTempC.HasValue || c > SkinTempC.Value))
                                SkinTempC = c;
                        }
                        mo.Dispose();
                    }
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>Reads the optional SYSTEM scheduled-task helper's JSON for the exact
    /// Lenovo power mode / hybrid GPU mode and SSD wear.</summary>
    internal sealed class LenovoHelper
    {
        public const string JsonPath = @"C:\Program Files\LegionHelper\telemetry.json";

        public bool Available;
        public int? PowerModeRaw, GpuModeRaw, ThermalModeRaw;
        public double? SsdTempC, SsdWearPct;
        public long? SsdPowerOnHours;
        public long? CollectedAtMs;

        // Fan tachometers and EC thermal sensors, discovered on this BIOS via
        // LENOVO_OTHER_METHOD.GetFeatureValue (see windows-helper/probe-sensors.ps1).
        public readonly List<KeyValuePair<int, int>> Fans = new List<KeyValuePair<int, int>>();
        public readonly List<KeyValuePair<int, double>> EcSensors = new List<KeyValuePair<int, double>>();
        public int FanMinRpm, FanMaxRpm;

        /// <summary>The EC zone that actually tracks the CPU: sensor 4.
        ///
        /// Established by measurement, not by naming. tools/verify-cpu-sensor.sh
        /// saturated all 16 threads and recorded every zone's response:
        ///
        ///   zone 4   43.2 -> 65.0 C   (+21.8, tau 10s)   <- tracks the CPU
        ///   zone 1   38.0 -> 44.0 C   (+6.0,  tau 33s)   <- slow, weakly coupled
        ///
        /// Zone 1 was the obvious guess because LENOVO_FAN_TABLE_DATA pairs it with
        /// fan 1, but that table pairs fan 1 with BOTH sensor 1 and sensor 4, and it
        /// is sensor 4 that carries the CPU signal. An earlier build used zone 1 and
        /// under-reported CPU temperature by roughly 20 C under load.
        ///
        /// Note this is still a heatsink-adjacent thermistor rather than die
        /// silicon: a true Tctl reading would swing further and settle in a few
        /// seconds, not ten. Only LibreHardwareMonitor exposes actual Tctl/Tdie.
        /// </summary>
        public double? EcCpuTempC
        {
            get
            {
                foreach (var s in EcSensors) if (s.Key == 4) return s.Value;
                return null;
            }
        }

        private readonly JavaScriptSerializer _ser = new JavaScriptSerializer();
        private DateTime _lastWrite = DateTime.MinValue;

        public void Refresh()
        {
            try
            {
                var fi = new FileInfo(JsonPath);
                if (!fi.Exists) { Available = false; return; }
                // Only re-parse when the SYSTEM task has actually rewritten the file.
                if (fi.LastWriteTimeUtc == _lastWrite && Available) return;
                _lastWrite = fi.LastWriteTimeUtc;

                string text = File.ReadAllText(JsonPath).TrimStart('\uFEFF');
                var d = _ser.Deserialize<Dictionary<string, object>>(text);
                if (d == null) { Available = false; return; }

                Available = true;
                CollectedAtMs = GetLong(d, "collected_at_ms");
                PowerModeRaw = GetInt(d, "raw_smart_fan_mode");
                GpuModeRaw = GetInt(d, "raw_igpu_mode");
                ThermalModeRaw = GetInt(d, "raw_thermal_mode");

                Fans.Clear();
                foreach (var row in GetRows(d, "fans"))
                {
                    int? id = GetInt(row, "id");
                    int? rpm = GetInt(row, "rpm");
                    if (id.HasValue && rpm.HasValue)
                        Fans.Add(new KeyValuePair<int, int>(id.Value, rpm.Value));
                }

                EcSensors.Clear();
                foreach (var row in GetRows(d, "lenovo_sensors"))
                {
                    int? id = GetInt(row, "id");
                    double? c = GetDouble(row, "c");
                    if (id.HasValue && c.HasValue)
                        EcSensors.Add(new KeyValuePair<int, double>(id.Value, c.Value));
                }

                int? mn = GetInt(d, "fan_min_rpm");
                int? mx = GetInt(d, "fan_max_rpm");
                FanMinRpm = mn.HasValue ? mn.Value : 0;
                // A sane default ceiling so the gauges still scale if the fan table
                // is unreadable; 4600 is this chassis's reported maximum.
                FanMaxRpm = (mx.HasValue && mx.Value > 0) ? mx.Value : 4600;

                // The Lenovo temp methods return 0 on this BIOS; treat 0 and the
                // out-of-range sentinels as "no reading" rather than a real value.
                SsdTempC = Sane(GetDouble(d, "ssd_temp_c"), 1, 120);
                SsdWearPct = GetDouble(d, "ssd_wear_pct");
                SsdPowerOnHours = GetLong(d, "ssd_poweronhours");
            }
            catch (Exception) { Available = false; }
        }

        private static double? Sane(double? v, double lo, double hi)
        {
            if (!v.HasValue) return null;
            return (v.Value >= lo && v.Value <= hi) ? v : null;
        }

        /// <summary>Pull an array-of-objects field out of the helper's JSON.
        /// JavaScriptSerializer hands these back as ArrayList of Dictionary.</summary>
        private static List<Dictionary<string, object>> GetRows(Dictionary<string, object> d, string k)
        {
            var rows = new List<Dictionary<string, object>>();
            object o;
            if (!d.TryGetValue(k, out o) || o == null) return rows;
            var list = o as System.Collections.IEnumerable;
            if (list == null) return rows;
            foreach (object item in list)
            {
                var row = item as Dictionary<string, object>;
                if (row != null) rows.Add(row);
            }
            return rows;
        }

        private static int? GetInt(Dictionary<string, object> d, string k)
        {
            object o;
            if (!d.TryGetValue(k, out o) || o == null) return null;
            try { return Convert.ToInt32(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        private static long? GetLong(Dictionary<string, object> d, string k)
        {
            object o;
            if (!d.TryGetValue(k, out o) || o == null) return null;
            try { return Convert.ToInt64(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        private static double? GetDouble(Dictionary<string, object> d, string k)
        {
            object o;
            if (!d.TryGetValue(k, out o) || o == null) return null;
            try { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }
    }
}
