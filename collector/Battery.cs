// Battery telemetry straight from the battery class driver via IOCTLs.
//
// Replaces two slow things at once:
//   * Win32_Battery / root\wmi BatteryStatus over WMI (~165 ms per tick), and
//   * `powercfg /batteryreport /XML` — which spawned a process and parsed XML
//     just to learn design vs. full-charge capacity and cycle count.
//
// IOCTL_BATTERY_QUERY_STATUS reports Rate in milliwatts as a SIGNED value, so
// charge/discharge power is exact rather than inferred from separate flags. The
// device is opened once and the handle reused.
using System;
using System.Runtime.InteropServices;

namespace LegionCollector
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryQueryInformation
    {
        public uint BatteryTag;
        public int InformationLevel;
        public int AtRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryInformation
    {
        public uint Capabilities;
        public byte Technology;
        public byte Reserved0, Reserved1, Reserved2;
        public byte Chemistry0, Chemistry1, Chemistry2, Chemistry3;
        public uint DesignedCapacity;      // mWh
        public uint FullChargedCapacity;   // mWh
        public uint DefaultAlert1;
        public uint DefaultAlert2;
        public uint CriticalBias;
        public uint CycleCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryWaitStatus
    {
        public uint BatteryTag;
        public uint Timeout;
        public uint PowerState;
        public uint LowCapacity;
        public uint HighCapacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryStatusRaw
    {
        public uint PowerState;
        public uint Capacity;   // mWh remaining
        public uint Voltage;    // mV
        public int Rate;        // mW; negative while discharging
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemPowerStatus
    {
        public byte ACLineStatus;        // 0 offline, 1 online, 255 unknown
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;      // seconds, -1 unknown
        public int BatteryFullLifeTime;
    }

    internal sealed class BatteryMonitor : IDisposable
    {
        private static readonly Guid GUID_DEVCLASS_BATTERY =
            new Guid(0x72631e54, 0x78a4, 0x11d0, 0xbc, 0xf7, 0x00, 0xaa, 0x00, 0xb7, 0xb3, 0x2a);

        private const int DIGCF_PRESENT = 0x02;
        private const int DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
        private const uint OPEN_EXISTING = 3;

        private const uint IOCTL_BATTERY_QUERY_TAG = 0x294040;
        private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x294044;
        private const uint IOCTL_BATTERY_QUERY_STATUS = 0x29404C;

        private const int BatteryInformationLevel = 0;

        private const uint BATTERY_POWER_ON_LINE = 0x1;
        private const uint BATTERY_DISCHARGING = 0x2;
        private const uint BATTERY_CHARGING = 0x4;
        private const uint BATTERY_CRITICAL = 0x8;

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SetupDiGetClassDevsW(
            ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr devInfo, IntPtr devInfoData, ref Guid interfaceClassGuid,
            uint memberIndex, ref SpDeviceInterfaceData interfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(
            IntPtr devInfo, ref SpDeviceInterfaceData interfaceData,
            IntPtr detailData, uint detailSize, out uint required, IntPtr devInfoData);

        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string name, uint access, uint share, IntPtr sec,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            IntPtr handle, uint code, IntPtr inBuf, int inSize,
            IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        [StructLayout(LayoutKind.Sequential)]
        private struct SpDeviceInterfaceData
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        private IntPtr _handle = new IntPtr(-1);
        private uint _tag;
        private bool _probed;

        // Static-ish facts, read once when the device opens.
        public uint DesignCapacityMwh { get; private set; }
        public uint FullChargeCapacityMwh { get; private set; }
        public uint CycleCount { get; private set; }
        public string Chemistry { get; private set; }

        // Live values.
        public int? ChargePct;
        public double? FlowW;          // signed: + charging, - discharging
        public double? VoltageV;
        public long? RemainingMwh;
        public bool AcOnline, Charging, Discharging, Critical;
        public int? SecondsLeft;
        public double? HealthPct;

        private bool Open()
        {
            if (_probed) return _handle != new IntPtr(-1);
            _probed = true;

            Guid guid = GUID_DEVCLASS_BATTERY;
            IntPtr devInfo = SetupDiGetClassDevsW(
                ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return false;

            try
            {
                var ifData = new SpDeviceInterfaceData();
                ifData.cbSize = Marshal.SizeOf(typeof(SpDeviceInterfaceData));
                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, 0, ref ifData))
                    return false;

                uint required;
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifData, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0) return false;

                IntPtr detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    // Gotcha: cbSize here is the size of the *fixed* part of
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W, which is 8 on x64 (4-byte
                    // DWORD + 4 bytes of padding before the WCHAR array), NOT the
                    // size of the whole buffer.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    uint unused;
                    if (!SetupDiGetDeviceInterfaceDetailW(
                            devInfo, ref ifData, detail, required, out unused, IntPtr.Zero))
                        return false;

                    string path = Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4));
                    if (string.IsNullOrEmpty(path)) return false;

                    _handle = CreateFileW(path, GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (_handle == new IntPtr(-1)) return false;
                }
                finally { Marshal.FreeHGlobal(detail); }

                if (!QueryTag()) return false;
                ReadStaticInfo();
                return true;
            }
            catch (Exception) { return false; }
            finally { SetupDiDestroyDeviceInfoList(devInfo); }
        }

        private bool QueryTag()
        {
            IntPtr inBuf = Marshal.AllocHGlobal(4);
            IntPtr outBuf = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(inBuf, 0);   // wait 0ms
                int returned;
                if (!DeviceIoControl(_handle, IOCTL_BATTERY_QUERY_TAG, inBuf, 4,
                        outBuf, 4, out returned, IntPtr.Zero))
                    return false;
                _tag = (uint)Marshal.ReadInt32(outBuf);
                return _tag != 0;
            }
            finally { Marshal.FreeHGlobal(inBuf); Marshal.FreeHGlobal(outBuf); }
        }

        private void ReadStaticInfo()
        {
            var q = new BatteryQueryInformation();
            q.BatteryTag = _tag;
            q.InformationLevel = BatteryInformationLevel;
            q.AtRate = 0;

            int inSize = Marshal.SizeOf(typeof(BatteryQueryInformation));
            int outSize = Marshal.SizeOf(typeof(BatteryInformation));
            IntPtr inBuf = Marshal.AllocHGlobal(inSize);
            IntPtr outBuf = Marshal.AllocHGlobal(outSize);
            try
            {
                Marshal.StructureToPtr(q, inBuf, false);
                int returned;
                if (!DeviceIoControl(_handle, IOCTL_BATTERY_QUERY_INFORMATION,
                        inBuf, inSize, outBuf, outSize, out returned, IntPtr.Zero))
                    return;

                var info = (BatteryInformation)Marshal.PtrToStructure(outBuf, typeof(BatteryInformation));
                DesignCapacityMwh = info.DesignedCapacity;
                FullChargeCapacityMwh = info.FullChargedCapacity;
                CycleCount = info.CycleCount;
                Chemistry = new string(new char[] {
                    (char)info.Chemistry0, (char)info.Chemistry1,
                    (char)info.Chemistry2, (char)info.Chemistry3 }).Trim('\0', ' ');
                if (DesignCapacityMwh > 0)
                    HealthPct = FullChargeCapacityMwh * 100.0 / DesignCapacityMwh;
            }
            finally { Marshal.FreeHGlobal(inBuf); Marshal.FreeHGlobal(outBuf); }
        }

        public void Poll()
        {
            ChargePct = null; FlowW = null; VoltageV = null; RemainingMwh = null;
            SecondsLeft = null;
            AcOnline = Charging = Discharging = Critical = false;

            // GetSystemPowerStatus is essentially free and always available, so it
            // provides the baseline (and the OS's own runtime estimate).
            SystemPowerStatus sps;
            if (GetSystemPowerStatus(out sps))
            {
                if (sps.BatteryLifePercent <= 100) ChargePct = sps.BatteryLifePercent;
                AcOnline = sps.ACLineStatus == 1;
                if (sps.BatteryLifeTime >= 0) SecondsLeft = sps.BatteryLifeTime;
            }

            if (!Open()) return;

            var wait = new BatteryWaitStatus();
            wait.BatteryTag = _tag;
            int inSize = Marshal.SizeOf(typeof(BatteryWaitStatus));
            int outSize = Marshal.SizeOf(typeof(BatteryStatusRaw));
            IntPtr inBuf = Marshal.AllocHGlobal(inSize);
            IntPtr outBuf = Marshal.AllocHGlobal(outSize);
            try
            {
                Marshal.StructureToPtr(wait, inBuf, false);
                int returned;
                if (!DeviceIoControl(_handle, IOCTL_BATTERY_QUERY_STATUS,
                        inBuf, inSize, outBuf, outSize, out returned, IntPtr.Zero))
                    return;

                var st = (BatteryStatusRaw)Marshal.PtrToStructure(outBuf, typeof(BatteryStatusRaw));
                AcOnline = (st.PowerState & BATTERY_POWER_ON_LINE) != 0;
                Charging = (st.PowerState & BATTERY_CHARGING) != 0;
                Discharging = (st.PowerState & BATTERY_DISCHARGING) != 0;
                Critical = (st.PowerState & BATTERY_CRITICAL) != 0;

                // BATTERY_UNKNOWN_RATE / BATTERY_UNKNOWN_CAPACITY sentinel.
                if (st.Rate != unchecked((int)0x80000000)) FlowW = st.Rate / 1000.0;
                if (st.Capacity != 0xFFFFFFFF) RemainingMwh = st.Capacity;
                if (st.Voltage != 0xFFFFFFFF) VoltageV = st.Voltage / 1000.0;

                // Prefer the driver's own capacity ratio over the coarse integer
                // percentage from GetSystemPowerStatus.
                if (RemainingMwh.HasValue && FullChargeCapacityMwh > 0)
                    ChargePct = (int)Math.Round(RemainingMwh.Value * 100.0 / FullChargeCapacityMwh);
            }
            catch (Exception) { }
            finally { Marshal.FreeHGlobal(inBuf); Marshal.FreeHGlobal(outBuf); }
        }

        public void Dispose()
        {
            if (_handle != new IntPtr(-1)) { CloseHandle(_handle); _handle = new IntPtr(-1); }
        }
    }
}
