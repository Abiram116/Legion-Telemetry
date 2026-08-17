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

        public void Dispose()
        {
            if (_inited)
            {
                try { Shutdown(); } catch (Exception) { }
                _inited = false;
            }
        }
    }
}
