// Windows power/scheduling knobs for the collector process.
//
// Mirrors app/Efficiency.cs. Kept as a copy rather than a shared file because
// the two build scripts each invoke csc.exe over their own directory, and a
// single 200-line file is not worth introducing a shared assembly for.
//
// Three separate mechanisms, often confused for each other:
//
//   1. EcoQoS (PROCESS_POWER_THROTTLING_EXECUTION_SPEED) -- the knob behind Task
//      Manager's "Efficiency mode" column. Tells the scheduler this process has
//      no latency requirement, so it may run at reduced clocks. Saves power, and
//      can slightly RAISE measured %CPU (same work, slower clock, more wall
//      time). Applied for the whole process lifetime.
//
//   2. Background priority mode (PROCESS_MODE_BACKGROUND_BEGIN) -- drops CPU,
//      I/O and memory priority together. Real %CPU reduction, but it makes a
//      foreground UI feel sluggish, so it is applied only while the dashboard is
//      hidden in the tray.
//
//   3. Default CPU sets -- a SOFT scheduling preference for a chosen subset of
//      logical processors. Used here to prefer the efficiency cores (Zen 5c on
//      this Ryzen AI 7 350; E-cores on Intel hybrids). Deliberately not hard
//      affinity (SetProcessAffinityMask): hard affinity would forbid the other
//      cores outright, which hurts badly if the efficiency cores are already
//      saturated. A default CPU set is a hint the scheduler is free to ignore
//      under load.
//
// Everything here is best-effort. GetSystemCpuSetInformation is Windows 10+, so
// a missing export is caught and ignored rather than gated on a version check.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LegionCollector
{
    internal static class Efficiency
    {
        // ---------------------------------------------------------------- EcoQoS
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(
            IntPtr hProcess, int processInformationClass,
            ref PROCESS_POWER_THROTTLING_STATE info, uint size);

        private const int ProcessPowerThrottling = 4;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        /// <summary>Turn EcoQoS on or off.
        ///
        /// Worth being precise about what this does to a %CPU reading, because it
        /// is counter-intuitive: EcoQoS lowers clocks, so identical work occupies
        /// the CPU for MORE wall time and Task Manager shows a HIGHER percentage
        /// while the machine actually draws less power. That is the right trade
        /// for a process nobody is looking at, and the wrong one for a dashboard
        /// on screen -- so this is toggled with window visibility rather than set
        /// once for the process lifetime.
        ///
        /// Clearing it is not the same as never setting it: ControlMask says
        /// which knobs this call governs, StateMask says what to set them to, so
        /// ControlMask with a zero StateMask explicitly opts back out.</summary>
        public static void SetEcoQoS(bool on)
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = on ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0,
            };
            try
            {
                SetProcessInformation(Process.GetCurrentProcess().Handle,
                    ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
            }
            catch (Exception) { }
        }

        public static void EnableEcoQoS() { SetEcoQoS(true); }

        // ------------------------------------------------------ background mode
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetPriorityClass(IntPtr hProcess, uint priorityClass);

        private const uint PROCESS_MODE_BACKGROUND_BEGIN = 0x00100000;
        private const uint PROCESS_MODE_BACKGROUND_END = 0x00200000;

        public static void SetBackgroundMode(bool on)
        {
            try
            {
                SetPriorityClass(Process.GetCurrentProcess().Handle,
                    on ? PROCESS_MODE_BACKGROUND_BEGIN : PROCESS_MODE_BACKGROUND_END);
            }
            catch (Exception) { }
        }

        // ----------------------------------------------------------- CPU sets
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_CPU_SET_INFORMATION
        {
            public uint Size;
            public uint Type;                  // 0 == CpuSetInformation
            public uint Id;
            public ushort Group;
            public byte LogicalProcessorIndex;
            public byte CoreIndex;
            public byte LastLevelCacheIndex;
            public byte NumaNodeIndex;
            public byte EfficiencyClass;       // 0 == most efficient
            public byte AllFlags;
            public uint Reserved;
            public ulong AllocationTag;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemCpuSetInformation(
            IntPtr information, uint bufferLength, out uint returnedLength,
            IntPtr process, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessDefaultCpuSets(
            IntPtr process, uint[] cpuSetIds, uint cpuSetIdCount);

        /// <summary>Prefer the most efficient core class this machine has.
        ///
        /// On a homogeneous CPU every set reports EfficiencyClass 0, so the
        /// "preferred" set is every core and this is a no-op -- which is the
        /// correct behaviour, not a special case worth branching on.</summary>
        public static int PreferEfficiencyCores()
        {
            IntPtr buf = IntPtr.Zero;
            try
            {
                IntPtr self = Process.GetCurrentProcess().Handle;
                uint needed;
                GetSystemCpuSetInformation(IntPtr.Zero, 0, out needed, self, 0);
                if (needed == 0) return 0;

                buf = Marshal.AllocHGlobal((int)needed);
                uint written;
                if (!GetSystemCpuSetInformation(buf, needed, out written, self, 0)) return 0;

                int stride = Marshal.SizeOf(typeof(SYSTEM_CPU_SET_INFORMATION));
                var ids = new uint[written / (uint)stride + 1];
                int count = 0;
                byte best = byte.MaxValue;

                // Two passes: the lowest EfficiencyClass present is only known
                // after seeing them all.
                for (uint off = 0; off + stride <= written; )
                {
                    var info = (SYSTEM_CPU_SET_INFORMATION)Marshal.PtrToStructure(
                        (IntPtr)(buf.ToInt64() + off), typeof(SYSTEM_CPU_SET_INFORMATION));
                    if (info.Size == 0) break;
                    if (info.Type == 0 && info.EfficiencyClass < best) best = info.EfficiencyClass;
                    off += info.Size;
                }
                if (best == byte.MaxValue) return 0;

                for (uint off = 0; off + stride <= written; )
                {
                    var info = (SYSTEM_CPU_SET_INFORMATION)Marshal.PtrToStructure(
                        (IntPtr)(buf.ToInt64() + off), typeof(SYSTEM_CPU_SET_INFORMATION));
                    if (info.Size == 0) break;
                    if (info.Type == 0 && info.EfficiencyClass == best) ids[count++] = info.Id;
                    off += info.Size;
                }
                if (count == 0) return 0;

                var exact = new uint[count];
                Array.Copy(ids, exact, count);
                SetProcessDefaultCpuSets(self, exact, (uint)count);
                return count;
            }
            catch (Exception)
            {
                // Pre-Windows-10, or the export is missing. Nothing to fall back
                // to and nothing broken by not having it.
                return 0;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
        }

        /// <summary>Hand the process back to the full set of cores. Same
        /// reasoning as SetEcoQoS: parking a visible dashboard on the slow cores
        /// makes its work take longer, which shows up as higher %CPU.</summary>
        public static void ClearEfficiencyCorePreference()
        {
            try
            {
                SetProcessDefaultCpuSets(Process.GetCurrentProcess().Handle, null, 0);
            }
            catch (Exception) { }
        }

        // --------------------------------------------------------- working set
        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        /// <summary>Ask Windows to page out what we are no longer touching.
        ///
        /// Going to the tray leaves a lot of resident memory behind that nothing
        /// will read again until the window reopens: the JIT-ed paint path, GDI
        /// buffers, the parsed inventory. Trimming hands those pages back, which
        /// is the difference between a tray app reporting ~50 MB and one
        /// reporting single digits. The cost is some page-in work when the window
        /// is next shown -- the right trade for something that spends most of its
        /// life minimised.</summary>
        public static void TrimWorkingSet()
        {
            try { EmptyWorkingSet(Process.GetCurrentProcess().Handle); }
            catch (Exception) { }
        }
    }
}
