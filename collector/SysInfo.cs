// Memory, volumes, processes and one-shot hardware inventory.
//
// The per-tick items here (memory, uptime, free space) use plain Win32 calls that
// cost microseconds, replacing the Win32_OperatingSystem and Win32_LogicalDisk WMI
// queries that measured 120 ms and 25 ms respectively.
//
// The inventory (BIOS, driver versions, disk models) genuinely needs WMI, but it
// changes only across reboots, so it runs once on a background thread at startup.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text;

namespace LegionCollector
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    internal static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        [DllImport("kernel32.dll")]
        public static extern ulong GetTickCount64();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern uint GetLogicalDriveStringsW(uint bufferLength, char[] buffer);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern uint GetDriveTypeW(string rootPath);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetDiskFreeSpaceExW(
            string directoryName, out ulong freeBytesAvailable,
            out ulong totalBytes, out ulong totalFreeBytes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeInformationW(
            string rootPath, StringBuilder volumeName, int volumeNameSize,
            out uint serialNumber, out uint maxComponentLength,
            out uint fileSystemFlags, StringBuilder fileSystemName, int fileSystemNameSize);
    }

    internal sealed class VolumeInfo
    {
        public string Drive;
        public string Label;
        public double TotalGb;
        public double UsedGb;
        public double FreeGb;
        public double Pct;
    }

    internal sealed class ProcInfo
    {
        public int Pid;
        public string Name;
        public double CpuPct;
        public double MemMb;
    }

    internal static class SysInfo
    {
        public static void ReadMemory(out double totalGb, out double usedGb, out double pct,
                                      out double commitTotalGb, out double commitUsedGb)
        {
            totalGb = usedGb = pct = commitTotalGb = commitUsedGb = 0;
            var m = new MemoryStatusEx();
            m.dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
            if (!Native.GlobalMemoryStatusEx(ref m)) return;

            const double GB = 1024.0 * 1024.0 * 1024.0;
            totalGb = m.ullTotalPhys / GB;
            usedGb = (m.ullTotalPhys - m.ullAvailPhys) / GB;
            pct = m.dwMemoryLoad;
            commitTotalGb = m.ullTotalPageFile / GB;
            commitUsedGb = (m.ullTotalPageFile - m.ullAvailPageFile) / GB;
        }

        public static long UptimeSeconds()
        {
            return (long)(Native.GetTickCount64() / 1000UL);
        }

        private const uint DRIVE_FIXED = 3;

        public static List<VolumeInfo> ReadVolumes()
        {
            var list = new List<VolumeInfo>();
            try
            {
                var buf = new char[512];
                uint len = Native.GetLogicalDriveStringsW((uint)buf.Length, buf);
                if (len == 0 || len > buf.Length) return list;

                var all = new string(buf, 0, (int)len);
                foreach (string root in all.Split('\0'))
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    if (Native.GetDriveTypeW(root) != DRIVE_FIXED) continue;

                    ulong avail, total, free;
                    if (!Native.GetDiskFreeSpaceExW(root, out avail, out total, out free)) continue;
                    if (total == 0) continue;

                    const double GB = 1024.0 * 1024.0 * 1024.0;
                    var v = new VolumeInfo();
                    v.Drive = root.TrimEnd('\\');
                    v.TotalGb = total / GB;
                    v.FreeGb = free / GB;
                    v.UsedGb = (total - free) / GB;
                    v.Pct = (total - free) * 100.0 / total;

                    try
                    {
                        var label = new StringBuilder(64);
                        var fs = new StringBuilder(32);
                        uint sn, mcl, flags;
                        if (Native.GetVolumeInformationW(root, label, label.Capacity,
                                out sn, out mcl, out flags, fs, fs.Capacity))
                            v.Label = label.ToString();
                    }
                    catch (Exception) { }

                    list.Add(v);
                }
            }
            catch (Exception) { }
            return list;
        }

        // --- top processes ------------------------------------------------------
        private static readonly Dictionary<int, TimeSpan> _prevCpu = new Dictionary<int, TimeSpan>();
        private static DateTime _prevProcStamp = DateTime.MinValue;

        public static List<ProcInfo> TopProcesses(int take)
        {
            var result = new List<ProcInfo>();
            DateTime now = DateTime.UtcNow;
            double elapsed = (now - _prevProcStamp).TotalSeconds;
            bool haveBaseline = _prevProcStamp != DateTime.MinValue && elapsed > 0.05;

            var seen = new Dictionary<int, TimeSpan>();
            Process[] procs;
            try { procs = Process.GetProcesses(); }
            catch (Exception) { return result; }

            int cores = Environment.ProcessorCount;
            foreach (Process p in procs)
            {
                try
                {
                    TimeSpan cpu = p.TotalProcessorTime;
                    seen[p.Id] = cpu;

                    if (haveBaseline)
                    {
                        TimeSpan prev;
                        if (_prevCpu.TryGetValue(p.Id, out prev))
                        {
                            double pct = (cpu - prev).TotalSeconds / (elapsed * cores) * 100.0;
                            if (pct < 0) pct = 0;
                            if (pct > 100) pct = 100;
                            var pi = new ProcInfo();
                            pi.Pid = p.Id;
                            pi.Name = p.ProcessName;
                            pi.CpuPct = pct;
                            pi.MemMb = p.WorkingSet64 / (1024.0 * 1024.0);
                            result.Add(pi);
                        }
                    }
                }
                catch (Exception)
                {
                    // Protected/exited processes deny TotalProcessorTime; skip them.
                }
                finally
                {
                    try { p.Dispose(); } catch (Exception) { }
                }
            }

            _prevCpu.Clear();
            foreach (var kv in seen) _prevCpu[kv.Key] = kv.Value;
            _prevProcStamp = now;

            result.Sort(delegate(ProcInfo a, ProcInfo b)
            {
                int c = b.CpuPct.CompareTo(a.CpuPct);
                return c != 0 ? c : b.MemMb.CompareTo(a.MemMb);
            });
            if (result.Count > take) result.RemoveRange(take, result.Count - take);
            return result;
        }
    }

    /// <summary>One-shot hardware inventory. Slow (WMI), so it runs once on a
    /// background thread and is then cached for the life of the process.</summary>
    internal sealed class Inventory
    {
        public string CpuModel = "N/A";
        public int CpuCores, CpuThreads;
        public string IgpuName = "N/A", IgpuDriver = "N/A";
        public string DgpuName = "Not detected", DgpuDriver = "N/A", DgpuPnpStatus = "Absent";
        public string DgpuDriverRelease;
        public string BiosVersion = "N/A";
        public string Host = "N/A", OsName = "N/A";
        public string SsdModel = "N/A", SsdHealth = "N/A";
        public string BoardModel = "N/A";
        public double RamTotalGb;
        public int RamSpeedMhz;
        public int IgpuVramTotalMb;
        public readonly List<KeyValuePair<string, string>> Drivers =
            new List<KeyValuePair<string, string>>();
        public readonly List<string> ProblemDevices = new List<string>();
        public volatile bool Ready;

        public void Load()
        {
            TryEach(new Action[] {
                LoadCpu, LoadOs, LoadBios, LoadGpus, LoadDisks, LoadMemory, LoadDrivers, LoadProblems
            });
            Ready = true;
        }

        private static void TryEach(Action[] steps)
        {
            foreach (Action a in steps)
            {
                try { a(); } catch (Exception) { }
            }
        }

        private static string First(string wmiClass, string prop, string ns)
        {
            using (var s = new ManagementObjectSearcher(ns, "SELECT " + prop + " FROM " + wmiClass))
            using (ManagementObjectCollection r = s.Get())
            {
                foreach (ManagementObject mo in r)
                {
                    object o = mo[prop];
                    mo.Dispose();
                    if (o != null) return o.ToString();
                }
            }
            return null;
        }

        private void LoadCpu()
        {
            using (var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor"))
            using (ManagementObjectCollection r = s.Get())
            {
                foreach (ManagementObject mo in r)
                {
                    if (mo["Name"] != null) CpuModel = mo["Name"].ToString().Trim();
                    if (mo["NumberOfCores"] != null)
                        CpuCores = Convert.ToInt32(mo["NumberOfCores"], CultureInfo.InvariantCulture);
                    if (mo["NumberOfLogicalProcessors"] != null)
                        CpuThreads = Convert.ToInt32(mo["NumberOfLogicalProcessors"], CultureInfo.InvariantCulture);
                    mo.Dispose();
                    break;
                }
            }
        }

        private void LoadOs()
        {
            using (var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT Caption, BuildNumber, CSName FROM Win32_OperatingSystem"))
            using (ManagementObjectCollection r = s.Get())
            {
                foreach (ManagementObject mo in r)
                {
                    string caption = mo["Caption"] == null ? "" : mo["Caption"].ToString();
                    string build = mo["BuildNumber"] == null ? "" : mo["BuildNumber"].ToString();
                    OsName = (caption.Replace("Microsoft ", "") + " (" + build + ")").Trim();
                    if (mo["CSName"] != null) Host = mo["CSName"].ToString();
                    mo.Dispose();
                    break;
                }
            }
        }

        private void LoadBios()
        {
            string v = First("Win32_BIOS", "SMBIOSBIOSVersion", @"root\CIMV2");
            if (v != null) BiosVersion = v;

            // Win32_ComputerSystem.Model is Lenovo's machine-type code ("83F1"),
            // which means nothing to a human. SystemFamily carries the marketing
            // name ("Legion 5 15AKP10"); fall back through the product version and
            // only then to the code.
            string m = First("Win32_ComputerSystem", "SystemFamily", @"root\CIMV2");
            if (string.IsNullOrEmpty(m) || m.Trim().Length == 0)
                m = First("Win32_ComputerSystemProduct", "Version", @"root\CIMV2");
            if (string.IsNullOrEmpty(m) || m.Trim().Length == 0)
                m = First("Win32_ComputerSystem", "Model", @"root\CIMV2");
            if (!string.IsNullOrEmpty(m)) BoardModel = m.Trim();
        }

        private void LoadGpus()
        {
            using (var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController"))
            using (ManagementObjectCollection r = s.Get())
            {
                foreach (ManagementObject mo in r)
                {
                    string name = mo["Name"] == null ? "" : mo["Name"].ToString();
                    string drv = mo["DriverVersion"] == null ? "N/A" : mo["DriverVersion"].ToString();
                    if (name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        DgpuName = name; DgpuDriver = drv; DgpuPnpStatus = "Present";
                    }
                    else if (IgpuName == "N/A")
                    {
                        IgpuName = name; IgpuDriver = drv;
                        // AdapterRAM is the fixed BIOS carve-out for the iGPU. It is a
                        // uint32 and so saturates at 4 GB, which is irrelevant for the
                        // 860M's small dedicated pool but wrong for big dGPUs.
                        object ram = mo["AdapterRAM"];
                        if (ram != null)
                        {
                            try
                            {
                                double mb = Convert.ToDouble(ram, CultureInfo.InvariantCulture) / (1024.0 * 1024.0);
                                if (mb > 0 && mb < 65536) IgpuVramTotalMb = (int)Math.Round(mb);
                            }
                            catch (Exception) { }
                        }
                    }
                    mo.Dispose();
                }
            }

            if (DgpuName == "Not detected") LoadDgpuFromRegistry();
        }

        // Display adapter class GUID. Every installed display driver keeps a subkey
        // here whether or not the device is currently powered.
        private const string DisplayClassKey =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        /// <summary>Find the parked RTX 5060.
        ///
        /// While the dGPU sits in D3cold under hybrid graphics it appears in neither
        /// Win32_VideoController nor Win32_PnPEntity, and Win32_PnPSignedDriver only
        /// carries its *auxiliary* entries ("NVIDIA Platform Controllers and
        /// Framework", the virtual audio device) — never the display driver. The
        /// driver's own class registry key is the one place the real version survives.
        /// </summary>
        private void LoadDgpuFromRegistry()
        {
            try
            {
                using (RegistryKey cls = RegistryKey
                    .OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(DisplayClassKey))
                {
                    if (cls == null) return;
                    foreach (string sub in cls.GetSubKeyNames())
                    {
                        // Only the numbered instance keys (0000, 0001, ...) are adapters.
                        if (sub.Length != 4) continue;
                        using (RegistryKey k = cls.OpenSubKey(sub))
                        {
                            if (k == null) continue;
                            string provider = k.GetValue("ProviderName") as string;
                            string desc = k.GetValue("DriverDesc") as string;
                            if (provider == null && desc == null) continue;
                            bool isNv =
                                (provider != null && provider.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                (desc != null && desc.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!isNv) continue;

                            if (desc != null) DgpuName = desc;
                            string ver = k.GetValue("DriverVersion") as string;
                            if (ver != null)
                            {
                                DgpuDriver = ver;
                                DgpuDriverRelease = NvidiaReleaseVersion(ver);
                            }
                            DgpuPnpStatus = "Parked";
                            return;
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        /// <summary>Convert a Windows NVIDIA driver version to the release number users
        /// actually recognise: 32.0.15.9531 -> "595.31". NVIDIA encodes the release in
        /// the last five digits of the version.</summary>
        private static string NvidiaReleaseVersion(string winVersion)
        {
            try
            {
                string digits = winVersion.Replace(".", "");
                if (digits.Length < 5) return null;
                string last5 = digits.Substring(digits.Length - 5);
                return last5.Substring(0, 3) + "." + last5.Substring(3);
            }
            catch (Exception) { return null; }
        }

        private void LoadDisks()
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                    "SELECT FriendlyName, HealthStatus FROM MSFT_PhysicalDisk"))
                using (ManagementObjectCollection r = s.Get())
                {
                    foreach (ManagementObject mo in r)
                    {
                        if (mo["FriendlyName"] != null) SsdModel = mo["FriendlyName"].ToString();
                        object h = mo["HealthStatus"];
                        if (h != null)
                        {
                            int code = Convert.ToInt32(h, CultureInfo.InvariantCulture);
                            SsdHealth = code == 0 ? "Healthy" : code == 1 ? "Warning"
                                      : code == 2 ? "Unhealthy" : "Unknown";
                        }
                        mo.Dispose();
                        break;
                    }
                }
            }
            catch (Exception)
            {
                string m = First("Win32_DiskDrive", "Model", @"root\CIMV2");
                if (m != null) SsdModel = m;
            }
        }

        private void LoadMemory()
        {
            using (var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT Capacity, Speed FROM Win32_PhysicalMemory"))
            using (ManagementObjectCollection r = s.Get())
            {
                double total = 0;
                foreach (ManagementObject mo in r)
                {
                    if (mo["Capacity"] != null)
                        total += Convert.ToDouble(mo["Capacity"], CultureInfo.InvariantCulture);
                    if (mo["Speed"] != null && RamSpeedMhz == 0)
                        RamSpeedMhz = Convert.ToInt32(mo["Speed"], CultureInfo.InvariantCulture);
                    mo.Dispose();
                }
                RamTotalGb = total / (1024.0 * 1024.0 * 1024.0);
            }
        }

        private void LoadDrivers()
        {
            // One enumeration, pattern-matched into the cards we display.
            //
            // Windows ships a generic Microsoft driver for most of these devices whose
            // DeviceName still matches the obvious keyword (e.g. an "amdppm" or a
            // Microsoft Wi-Fi shim), and it sorts arbitrarily in the enumeration. So a
            // first-match-wins scan reports the Microsoft build number instead of the
            // vendor's real driver version. Each candidate is scored and the
            // vendor-supplied one wins.
            var patterns = new List<KeyValuePair<string, string[]>>();
            patterns.Add(new KeyValuePair<string, string[]>("CPU", new[] { "AMD Processor", "AMD Chipset", "amdppm", "AMD PSP", "AMD SMBus" }));
            patterns.Add(new KeyValuePair<string, string[]>("iGPU", new[] { "Radeon" }));
            patterns.Add(new KeyValuePair<string, string[]>("dGPU", new[] { "NVIDIA" }));
            patterns.Add(new KeyValuePair<string, string[]>("Wi-Fi", new[] { "MT7925", "MediaTek", "Wi-Fi", "Wireless", "802.11" }));
            patterns.Add(new KeyValuePair<string, string[]>("Bluetooth", new[] { "Bluetooth" }));
            // "Realtek" alone would match the Realtek *Audio Universal Service* (a
            // helper service, version 1.0.882.0) rather than the actual codec driver,
            // so the full codec name is tried first.
            patterns.Add(new KeyValuePair<string, string[]>("Audio", new[] { "Realtek High Definition Audio", "High Definition Audio", "Realtek Audio", "Audio" }));
            patterns.Add(new KeyValuePair<string, string[]>("Storage", new[] { "NVMe", "Standard NVM" }));

            var bestVer = new Dictionary<string, string>();
            var bestScore = new Dictionary<string, int>();

            using (var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT DeviceName, DriverVersion, Manufacturer FROM Win32_PnPSignedDriver"))
            using (ManagementObjectCollection r = s.Get())
            {
                foreach (ManagementObject mo in r)
                {
                    string dev = mo["DeviceName"] == null ? null : mo["DeviceName"].ToString();
                    string ver = mo["DriverVersion"] == null ? null : mo["DriverVersion"].ToString();
                    string mfr = mo["Manufacturer"] == null ? "" : mo["Manufacturer"].ToString();
                    mo.Dispose();
                    if (dev == null || ver == null) continue;

                    bool generic = mfr.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0;

                    foreach (var p in patterns)
                    {
                        // Earlier needles are more specific, so they score higher.
                        for (int i = 0; i < p.Value.Length; i++)
                        {
                            if (dev.IndexOf(p.Value[i], StringComparison.OrdinalIgnoreCase) < 0) continue;
                            int score = (p.Value.Length - i) * 10 + (generic ? 0 : 5);
                            int prev;
                            if (!bestScore.TryGetValue(p.Key, out prev) || score > prev)
                            {
                                bestScore[p.Key] = score;
                                bestVer[p.Key] = ver;
                            }
                            break;
                        }
                    }
                }
            }

            // LoadGpus already dug the real display-driver version out of the registry.
            // Prefer it: the only NVIDIA entries WMI can see while the card is parked
            // are the platform-controller and virtual-audio shims, whose versions have
            // nothing to do with the GeForce driver.
            if (DgpuDriver != null && DgpuDriver != "N/A") bestVer["dGPU"] = DgpuDriver;

            foreach (var p in patterns)
            {
                string v;
                Drivers.Add(new KeyValuePair<string, string>(
                    p.Key, bestVer.TryGetValue(p.Key, out v) ? v : "—"));
            }
        }

        private void LoadProblems()
        {
            using (var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0"))
            using (ManagementObjectCollection r = s.Get())
            {
                foreach (ManagementObject mo in r)
                {
                    string n = mo["Name"] == null ? "?" : mo["Name"].ToString();
                    object c = mo["ConfigManagerErrorCode"];
                    ProblemDevices.Add(n + " [code " + (c == null ? "?" : c.ToString()) + "]");
                    mo.Dispose();
                }
            }
        }
    }
}
