// LegionHelper.exe -- the privileged half of the sensor stack.
//
// Lenovo's WMI interfaces (Fn+Q power mode, GPU mode, fan tachometers, EC
// temperature sensors) refuse standard users with "Access denied", so something
// has to run elevated. It used to be a PowerShell script started by a SYSTEM
// scheduled task on every sample -- and each run cost about 8.6 SECONDS of CPU
// (PowerShell start-up, CIM cmdlets, Get-PhysicalDisk). With the dashboard open
// it was being started every 3 s, which made it, invisibly, the most expensive
// thing the app did by two orders of magnitude.
//
// This replaces it with a small compiled process that is started ONCE by the
// same task and then stays resident only while someone is asking:
//
//   collector --SetEvent("Global\LegionVitalsHelperPoll")--> helper
//   helper    --8 direct WMI method calls, ~ms--> telemetry.json
//
// It waits on the event with a timeout and exits by itself when nobody has
// asked for two minutes, so it never outlives the app by more than that. It
// takes no input other than "poll now": no paths, no arguments, no data.
//
// Read-only: every WMI method called here is a getter.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

internal static class LegionHelper
{
    private const string PollEventName = @"Global\LegionVitalsHelperPoll";
    private const string InstanceMutexName = @"Global\LegionVitalsHelperInstance";
    private const string Dir = @"C:\Program Files\LegionHelper";
    private static readonly string OutPath = Path.Combine(Dir, "telemetry.json");
    private static readonly string TmpPath = Path.Combine(Dir, "telemetry.json.tmp");

    /// <summary>Exit after this long without a request. Longer than the app's
    /// slowest polling cadence (15 s hidden), short enough that closing the app
    /// leaves nothing running for long.</summary>
    private static readonly TimeSpan IdleExit = TimeSpan.FromSeconds(120);

    /// <summary>Requests closer together than this are merged. The collector never
    /// asks faster than every 3 s; this only bounds a misbehaving caller.</summary>
    private const int MinGapMs = 1000;

    private static int Main()
    {
        // One instance at a time. The task is also set to IgnoreNew, but the
        // mutex covers a manual launch too.
        bool owned;
        using (var mutex = new Mutex(true, InstanceMutexName, out owned))
        {
            if (!owned) return 0;
            Quiet();

            using (EventWaitHandle poll = OpenPollEvent())
            {
                var q = new Queries();
                // Being started IS a request: the collector only starts the task
                // when it wants data and the helper is not already running.
                q.CollectAndWrite();

                while (poll.WaitOne(IdleExit))
                {
                    q.CollectAndWrite();
                    Thread.Sleep(MinGapMs);
                }
            }
        }
        return 0;
    }

    /// <summary>Create the poll event, or open it if the collector is still
    /// holding one from a previous helper. SYSTEM gets full control; signed-in
    /// users may only signal it and wait on it. Only SYSTEM, services and admins
    /// can create objects in the Global namespace, so a user cannot pre-create
    /// it with a different ACL.</summary>
    private static EventWaitHandle OpenPollEvent()
    {
        var sec = new EventWaitHandleSecurity();
        sec.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            EventWaitHandleRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify,
            AccessControlType.Allow));
        bool created;
        return new EventWaitHandle(false, EventResetMode.AutoReset, PollEventName, out created, sec);
    }

    // ------------------------------------------------------------------ efficiency
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass,
        ref PowerThrottlingState info, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetPriorityClass(IntPtr process, uint cls);

    /// <summary>Idle priority and EcoQoS: nothing here is time-critical, and a
    /// sample that lands a few milliseconds late changes nothing.</summary>
    private static void Quiet()
    {
        try
        {
            SetPriorityClass(GetCurrentProcess(), 0x40 /* IDLE_PRIORITY_CLASS */);
            var s = new PowerThrottlingState();
            s.Version = 1;
            s.ControlMask = 1;   // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
            s.StateMask = 1;     // ...on: EcoQoS
            SetProcessInformation(GetCurrentProcess(), 4 /* ProcessPowerThrottling */,
                                  ref s, Marshal.SizeOf(typeof(PowerThrottlingState)));
        }
        catch (Exception) { }
    }

    // --------------------------------------------------------------------- queries
    private sealed class Queries
    {
        private ManagementObject _gz;     // LENOVO_GAMEZONE_DATA
        private ManagementObject _om;     // LENOVO_OTHER_METHOD
        private ManagementBaseObject _omIn;
        private int _fanMin, _fanMax;

        // EC sensor ids that actually answered at start-up. Probing all six every
        // time would be six method calls to learn the same "no" again.
        private readonly List<int> _sensorIds = new List<int>();

        private double? _ssdTemp, _ssdWear;
        private long? _ssdHours;
        private DateTime _ssdNext = DateTime.MinValue;
        private static readonly TimeSpan SsdEvery = TimeSpan.FromSeconds(60);

        private readonly StringBuilder _sb = new StringBuilder(512);

        public Queries()
        {
            try
            {
                var scope = new ManagementScope(@"root\wmi");
                scope.Connect();
                _gz = First(scope, "SELECT * FROM LENOVO_GAMEZONE_DATA");
                _om = First(scope, "SELECT * FROM LENOVO_OTHER_METHOD");
                if (_om != null) _omIn = _om.GetMethodParameters("GetFeatureValue");

                ManagementObject ft = First(scope, "SELECT * FROM LENOVO_FAN_TABLE_DATA");
                if (ft != null)
                {
                    _fanMin = ToInt(ft["CurrentFanMinSpeed"]);
                    _fanMax = ToInt(ft["CurrentFanMaxSpeed"]);
                }

                for (int s = 1; s <= 6; s++)
                {
                    int? v = Feature(SensorId(s));
                    if (v.HasValue && v.Value > 0 && v.Value < 125) _sensorIds.Add(s);
                }
            }
            catch (Exception) { }
        }

        private static ManagementObject First(ManagementScope scope, string wql)
        {
            try
            {
                using (var s = new ManagementObjectSearcher(scope, new ObjectQuery(wql)))
                    foreach (ManagementObject o in s.Get()) return o;
            }
            catch (Exception) { }
            return null;
        }

        private static uint SensorId(int s) { return (uint)(0x05000000 | (s << 16)); }

        private int? Gz(string method)
        {
            if (_gz == null) return null;
            try
            {
                ManagementBaseObject r = _gz.InvokeMethod(method, null, null);
                return r == null ? (int?)null : ToInt(r["Data"]);
            }
            catch (Exception) { return null; }
        }

        private int? Feature(uint id)
        {
            if (_om == null || _omIn == null) return null;
            try
            {
                _omIn["IDs"] = id;
                ManagementBaseObject r = _om.InvokeMethod("GetFeatureValue", _omIn, null);
                return r == null ? (int?)null : ToInt(r["value"]);
            }
            catch (Exception) { return null; }
        }

        private static int ToInt(object o)
        {
            if (o == null) return 0;
            try { return Convert.ToInt32(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return 0; }
        }

        /// <summary>SMART-style counters through the Storage WMI provider. This is
        /// the expensive query, and an SSD's temperature and wear do not move in
        /// seconds, so it runs once a minute rather than every sample.</summary>
        private void RefreshSsd()
        {
            if (DateTime.UtcNow < _ssdNext) return;
            _ssdNext = DateTime.UtcNow + SsdEvery;
            try
            {
                var scope = new ManagementScope(@"root\Microsoft\Windows\Storage");
                ManagementObject r = First(scope,
                    "SELECT Temperature, Wear, PowerOnHours FROM MSFT_StorageReliabilityCounter");
                if (r == null) return;
                object t = r["Temperature"], w = r["Wear"], h = r["PowerOnHours"];
                _ssdTemp = t == null ? (double?)null : Convert.ToDouble(t, CultureInfo.InvariantCulture);
                _ssdWear = w == null ? (double?)null : Convert.ToDouble(w, CultureInfo.InvariantCulture);
                _ssdHours = h == null ? (long?)null : Convert.ToInt64(h, CultureInfo.InvariantCulture);
            }
            catch (Exception) { }
        }

        public void CollectAndWrite()
        {
            RefreshSsd();
            StringBuilder b = _sb;
            b.Length = 0;
            b.Append('{');
            Num(b, "collected_at_ms",
                (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
            Num(b, "raw_smart_fan_mode", Gz("GetSmartFanMode"));
            Num(b, "raw_thermal_mode", Gz("GetThermalMode"));
            Num(b, "raw_igpu_mode", Gz("GetIGPUModeStatus"));

            b.Append("\"fans\":[");
            bool first = true;
            for (int f = 1; f <= 2; f++)
            {
                int? rpm = Feature((uint)(0x04030000 | f));
                // A stopped fan legitimately reads 0; only absurd values are dropped.
                if (!rpm.HasValue || rpm.Value < 0 || rpm.Value >= 30000) continue;
                if (!first) b.Append(',');
                first = false;
                b.Append("{\"id\":").Append(f).Append(",\"rpm\":").Append(rpm.Value).Append('}');
            }
            b.Append("],\"lenovo_sensors\":[");
            first = true;
            foreach (int s in _sensorIds)
            {
                int? c = Feature(SensorId(s));
                if (!c.HasValue || c.Value <= 0 || c.Value >= 125) continue;
                if (!first) b.Append(',');
                first = false;
                b.Append("{\"id\":").Append(s).Append(",\"c\":").Append(c.Value).Append('}');
            }
            b.Append("],");
            Num(b, "fan_min_rpm", _fanMin > 0 ? (int?)_fanMin : null);
            Num(b, "fan_max_rpm", _fanMax > 0 ? (int?)_fanMax : null);
            Num(b, "ssd_wear_pct", _ssdWear);
            Num(b, "ssd_temp_c", _ssdTemp);
            Num(b, "ssd_poweronhours", _ssdHours);
            b.Length--;   // trailing comma
            b.Append('}');

            try
            {
                // Temp file then an atomic replace, so the collector can never
                // read a half-written file.
                File.WriteAllText(TmpPath, b.ToString(), new UTF8Encoding(false));
                if (!MoveFileEx(TmpPath, OutPath, 0x1 /* REPLACE_EXISTING */))
                    File.Copy(TmpPath, OutPath, true);
            }
            catch (Exception) { }
        }

        private static void Num(StringBuilder b, string k, long v)
        {
            b.Append('"').Append(k).Append("\":").Append(v.ToString(CultureInfo.InvariantCulture)).Append(',');
        }

        private static void Num(StringBuilder b, string k, long? v)
        {
            b.Append('"').Append(k).Append("\":");
            b.Append(v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
        }

        private static void Num(StringBuilder b, string k, int? v)
        {
            Num(b, k, v.HasValue ? (long?)v.Value : null);
        }

        private static void Num(StringBuilder b, string k, double? v)
        {
            b.Append('"').Append(k).Append("\":");
            b.Append(v.HasValue ? v.Value.ToString("0.##", CultureInfo.InvariantCulture) : "null").Append(',');
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string from, string to, uint flags);
}
