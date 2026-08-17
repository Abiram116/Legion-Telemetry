// Per-core CPU utilization via NtQuerySystemInformation.
//
// Win32_PerfFormattedData_PerfOS_Processor over WMI measured ~200 ms per tick and
// only gave the _Total aggregate. This reads the same kernel counters directly in
// roughly 20 microseconds AND yields every logical processor, which is what makes
// the per-core strip in the TUI affordable.
//
// The Ryzen AI 7 350 is 8C/16T, so expect 16 entries.
using System;
using System.Runtime.InteropServices;

namespace LegionCollector
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemProcessorPerformanceInformation
    {
        public long IdleTime;
        public long KernelTime;    // NB: includes IdleTime
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
        private uint _pad;
    }

    internal sealed class CpuSampler : IDisposable
    {
        private const int SystemProcessorPerformanceInformationClass = 8;

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(
            int infoClass, IntPtr buffer, int length, out int returnLength);

        private readonly int _cores;
        private readonly IntPtr _buf;
        private readonly int _bufLen;
        private readonly int _stride;
        private long[] _prevIdle, _prevBusy;
        private bool _hasPrev;

        /// <summary>Per-core busy percentage from the last Sample() call.</summary>
        public double[] PerCore { get; private set; }
        /// <summary>Average across all logical processors.</summary>
        public double Total { get; private set; }

        public int CoreCount { get { return _cores; } }

        public CpuSampler()
        {
            _cores = Environment.ProcessorCount;
            _stride = Marshal.SizeOf(typeof(SystemProcessorPerformanceInformation));
            _bufLen = _stride * _cores;
            _buf = Marshal.AllocHGlobal(_bufLen);
            _prevIdle = new long[_cores];
            _prevBusy = new long[_cores];
            PerCore = new double[_cores];
        }

        public void Sample()
        {
            int returned;
            if (NtQuerySystemInformation(
                    SystemProcessorPerformanceInformationClass, _buf, _bufLen, out returned) != 0)
                return;

            double sum = 0;
            int n = Math.Min(_cores, returned / _stride);
            for (int i = 0; i < n; i++)
            {
                var info = (SystemProcessorPerformanceInformation)Marshal.PtrToStructure(
                    new IntPtr(_buf.ToInt64() + i * _stride),
                    typeof(SystemProcessorPerformanceInformation));

                long idle = info.IdleTime;
                // KernelTime already contains IdleTime, so total = kernel + user.
                long busy = (info.KernelTime + info.UserTime) - info.IdleTime;

                if (_hasPrev)
                {
                    long dIdle = idle - _prevIdle[i];
                    long dBusy = busy - _prevBusy[i];
                    long total = dIdle + dBusy;
                    double pct = total > 0 ? (dBusy * 100.0 / total) : 0.0;
                    if (pct < 0) pct = 0;
                    if (pct > 100) pct = 100;
                    PerCore[i] = pct;
                    sum += pct;
                }
                _prevIdle[i] = idle;
                _prevBusy[i] = busy;
            }
            if (_hasPrev && n > 0) Total = sum / n;
            _hasPrev = true;
        }

        public void Dispose()
        {
            if (_buf != IntPtr.Zero) Marshal.FreeHGlobal(_buf);
        }
    }
}
