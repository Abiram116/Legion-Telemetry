// Temperature / power / fan sources, in descending order of trustworthiness.
//
// Accuracy note for this machine (Legion 5 15AKP10, Ryzen AI 7 350 + RTX 5060):
//   1. LibreHardwareMonitor was supported here once, over its web server. It
//      was removed: LHM polls the RTX through the NVIDIA driver, which held the
//      dGPU awake in Hybrid mode -- the opposite of what a battery-minded
//      monitor should do. No source on this machine gives true die Tctl
//      without a kernel driver, so the CPU figure is the EC's zone 4.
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
