// NVIDIA Management Library bindings for the RTX 5060 dGPU.
//
// Replaces spawning nvidia-smi.exe (~80-500ms per call, and a whole process) with
// in-process calls that cost microseconds. It also gives an honest answer when the
// card is parked: on this Legion in Hybrid mode the dGPU sits in D3cold and
// nvidia-smi just fails with a misleading "insufficient permissions" message,
// whereas NVML returns a specific error code we can map to "powered off".
//
// Battery note: we deliberately do NOT retry a failed init on every tick. Probing
// a sleeping Optimus GPU too eagerly can hold it awake and burn battery, which is
// exactly what a telemetry tool must not do. A failed init backs off to a slow retry.
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace LegionCollector
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct NvmlUtilization
    {
        public uint Gpu;      // % of time any kernel was executing
        public uint Memory;   // % of time the memory bus was in use
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    internal sealed class Nvml : IDisposable
    {
        private const string DLL = "nvml.dll";

        [DllImport(DLL, EntryPoint = "nvmlInit_v2")] private static extern int Init();
        [DllImport(DLL, EntryPoint = "nvmlShutdown")] private static extern int Shutdown();
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetCount_v2")] private static extern int GetCount(out uint count);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] private static extern int GetHandle(uint index, out IntPtr dev);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetName")] private static extern int GetName(IntPtr dev, StringBuilder name, uint len);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetTemperature")] private static extern int GetTemp(IntPtr dev, uint sensor, out uint temp);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetUtilizationRates")] private static extern int GetUtil(IntPtr dev, out NvmlUtilization util);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetMemoryInfo")] private static extern int GetMem(IntPtr dev, out NvmlMemory mem);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetPowerUsage")] private static extern int GetPower(IntPtr dev, out uint milliwatts);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetClockInfo")] private static extern int GetClock(IntPtr dev, uint type, out uint mhz);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetFanSpeed")] private static extern int GetFan(IntPtr dev, out uint pct);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetPerformanceState")] private static extern int GetPState(IntPtr dev, out uint pstate);
        [DllImport(DLL, EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")] private static extern int GetPowerLimit(IntPtr dev, out uint milliwatts);

        private const uint CLOCK_GRAPHICS = 0;
        private const uint CLOCK_MEM = 2;
        private const uint TEMPERATURE_GPU = 0;

        private bool _inited;
        private IntPtr _dev = IntPtr.Zero;
        private DateTime _nextRetry = DateTime.MinValue;
        private static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(15);

        public string Name { get; private set; }
        public bool Available { get { return _inited && _dev != IntPtr.Zero; } }

        // Live values; null means "the card did not answer this query".
        public int? TempC, UtilPct, MemUtilPct, ClockMhz, MemClockMhz, FanPct, PState;
        public double? PowerW, PowerLimitW;
        public long? VramUsedMb, VramTotalMb;

        /// <summary>True when the driver is present but the GPU is parked (the normal
        /// hybrid-graphics idle state), as opposed to genuinely absent.</summary>
        public bool PoweredOff { get; private set; }

        private bool TryInit()
        {
            if (_inited) return true;
            if (DateTime.UtcNow < _nextRetry) return false;
            _nextRetry = DateTime.UtcNow + RetryBackoff;
            try
            {
                if (Init() != 0) return false;
                _inited = true;
                uint count;
                if (GetCount(out count) != 0 || count == 0) return false;
                IntPtr dev;
                if (GetHandle(0, out dev) != 0) return false;
                _dev = dev;
                var sb = new StringBuilder(96);
                if (GetName(_dev, sb, 96) == 0) Name = sb.ToString();
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (Exception) { return false; }
        }

        /// <summary>Refresh all live values. Returns true if the GPU answered.</summary>
        public bool Poll()
        {
            TempC = null; UtilPct = null; MemUtilPct = null; ClockMhz = null;
            MemClockMhz = null; FanPct = null; PState = null;
            PowerW = null; PowerLimitW = null; VramUsedMb = null; VramTotalMb = null;
            PoweredOff = false;

            if (!TryInit()) return false;

            try
            {
                uint t;
                int rc = GetTemp(_dev, TEMPERATURE_GPU, out t);
                if (rc == 0) TempC = (int)t;
                else
                {
                    // 15 = GPU_IS_LOST, 3 = NOT_SUPPORTED, 999 = UNKNOWN.
                    // On a hybrid laptop these mean the card is asleep, not broken.
                    PoweredOff = true;
                    return false;
                }

                NvmlUtilization u;
                if (GetUtil(_dev, out u) == 0) { UtilPct = (int)u.Gpu; MemUtilPct = (int)u.Memory; }

                NvmlMemory m;
                if (GetMem(_dev, out m) == 0)
                {
                    VramUsedMb = (long)(m.Used / (1024 * 1024));
                    VramTotalMb = (long)(m.Total / (1024 * 1024));
                }

                uint mw;
                if (GetPower(_dev, out mw) == 0) PowerW = mw / 1000.0;
                if (GetPowerLimit(_dev, out mw) == 0) PowerLimitW = mw / 1000.0;

                uint mhz;
                if (GetClock(_dev, CLOCK_GRAPHICS, out mhz) == 0) ClockMhz = (int)mhz;
                if (GetClock(_dev, CLOCK_MEM, out mhz) == 0) MemClockMhz = (int)mhz;

                uint pct;
                if (GetFan(_dev, out pct) == 0) FanPct = (int)pct;

                uint ps;
                if (GetPState(_dev, out ps) == 0) PState = (int)ps;

                return true;
            }
            catch (Exception)
            {
                PoweredOff = true;
                return false;
            }
        }

        /// <summary>Forget every live value. `asleep` marks the card as parked,
        /// which is what the UI keys its "dGPU parked" state on.</summary>
        public void Clear(bool asleep)
        {
            TempC = null; UtilPct = null; MemUtilPct = null; ClockMhz = null;
            MemClockMhz = null; FanPct = null; PState = null;
            PowerW = null; PowerLimitW = null; VramUsedMb = null; VramTotalMb = null;
            PoweredOff = asleep;
        }

        /// <summary>Close the NVML session so the driver holds no handle on the
        /// card's behalf. Cheap to call repeatedly; the next Poll re-initialises.</summary>
        public void Release()
        {
            if (!_inited) return;
            try { Shutdown(); } catch (Exception) { }
            _inited = false;
            _dev = IntPtr.Zero;
            _nextRetry = DateTime.MinValue;
        }

        public void Dispose() { Release(); }
    }

    /// <summary>Reads the RTX's PCI power state (D0 = awake, D3 = parked) from the
    /// Plug and Play manager.
    ///
    /// This is the whole point of the class: it is bookkeeping the kernel already
    /// holds, so reading it costs microseconds and sends nothing to the GPU. An
    /// NVML call, by contrast, is a request the driver must service ON the card,
    /// so it wakes a card in D3cold and resets its idle timer while it is awake.
    /// Polling NVML once a second in Hybrid mode therefore held the RTX on
    /// indefinitely after anything woke it once. It is the same thing
    /// LibreHardwareMonitor and nvidia-smi do.</summary>
    internal static class DgpuPower
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid cls, IntPtr enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data,
            StringBuilder id, int size, out int required);
        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint prop,
            out uint regType, byte[] buffer, ref uint length, uint flags);

        private static Guid DisplayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
        private const uint DIGCF_PRESENT = 0x2;
        private const uint CM_DRP_DEVICE_POWER_DATA = 0x1F;

        private static uint _devInst;
        private static bool _searched;
        private static readonly byte[] _buf = new byte[64];

        /// <summary>0 = unknown, 1 = D0 (awake), 2/3 = D1/D2, 4 = D3 (parked).</summary>
        public static int Read()
        {
            if (_devInst == 0)
            {
                if (_searched) return 0;
                _searched = true;
                _devInst = FindNvidia();
                if (_devInst == 0) return 0;
            }
            uint type, len = (uint)_buf.Length;
            int cr = CM_Get_DevNode_Registry_PropertyW(_devInst, CM_DRP_DEVICE_POWER_DATA,
                                                       out type, _buf, ref len, 0);
            if (cr != 0 || len < 8)
            {
                // Devnode handles die with the device (driver reinstall, MUX
                // switch); look it up again next time rather than give up.
                _devInst = 0; _searched = false;
                return 0;
            }
            return BitConverter.ToInt32(_buf, 4);
        }

        private static uint FindNvidia()
        {
            IntPtr set = SetupDiGetClassDevsW(ref DisplayClass, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return 0;
            try
            {
                var sb = new StringBuilder(512);
                for (uint i = 0; ; i++)
                {
                    var d = new SP_DEVINFO_DATA();
                    d.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                    if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                    int req;
                    if (!SetupDiGetDeviceInstanceIdW(set, ref d, sb, sb.Capacity, out req)) continue;
                    if (sb.ToString().StartsWith("PCI\\VEN_10DE", StringComparison.OrdinalIgnoreCase))
                        return d.DevInst;
                }
            }
            catch (Exception) { }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return 0;
        }
    }

    /// <summary>Decides, tick by tick, whether the collector may talk to NVML.
    ///
    /// dGPU-only mode: always. The RTX is driving the panel, so it is awake
    /// regardless and asking it costs nothing.
    ///
    /// Hybrid: only when the card is ALREADY awake, which the PnP power state
    /// tells us without touching it. Even then, once the card has been idle for a
    /// few samples the session is closed and left alone for a rest period, so the
    /// card's own idle timer can run out and it can drop back to D3. While a game
    /// or anything else is genuinely using it, it is polled normally.</summary>
    internal sealed class DgpuGate
    {
        private const int IdleSamplesBeforeRest = 3;
        private static readonly TimeSpan Rest = TimeSpan.FromSeconds(30);

        public int DState;               // see DgpuPower.Read
        public string State = "unknown"; // on | idle | asleep | unknown
        private int _idle;
        private DateTime _restUntil = DateTime.MinValue;

        public bool ShouldPoll(bool hybrid, Nvml nvml)
        {
            DState = DgpuPower.Read();
            if (!hybrid) { State = "on"; return true; }

            if (DState != 1)
            {
                // Parked, or we cannot tell. Either way, leave it alone: an
                // unknown answer must never be resolved by poking the card.
                nvml.Release();
                nvml.Clear(true);
                State = DState == 0 ? "unknown" : "asleep";
                _idle = 0;
                _restUntil = DateTime.MinValue;
                return false;
            }
            if (DateTime.UtcNow < _restUntil)
            {
                // Awake but idle and being left alone. The last reading stands;
                // an idle card's temperature does not move in 30 seconds.
                State = "idle";
                return false;
            }
            State = "on";
            return true;
        }

        public void AfterPoll(bool hybrid, Nvml nvml)
        {
            if (!hybrid) return;
            int util = nvml.UtilPct.HasValue ? nvml.UtilPct.Value : 0;
            if (util > 2) { _idle = 0; return; }
            if (++_idle < IdleSamplesBeforeRest) return;
            _idle = IdleSamplesBeforeRest - 1;   // after a rest, one idle sample re-rests
            nvml.Release();
            _restUntil = DateTime.UtcNow + Rest;
            State = "idle";
        }
    }
}
