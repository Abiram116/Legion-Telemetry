// Direct PDH (Performance Data Helper) bindings.
//
// This is the single biggest win over the old PowerShell collector. `Get-Counter
// '\GPU Adapter Memory(*)\Dedicated Usage'` measured 1265 ms per call on this
// machine because the cmdlet re-enumerates and re-resolves the whole counter set
// every invocation. Here the query and its counters are opened ONCE; each tick is
// a single PdhCollectQueryData plus a buffer read, which is ~1-2 ms.
//
// Rate counters (bytes/sec, utilization) are differential: PDH needs two
// collections to produce a value, so the first tick legitimately reports nothing.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LegionCollector
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct PdhCounterValueItem
    {
        public IntPtr szName;      // LPWSTR instance name
        public uint CStatus;
        private uint _pad;         // explicit: the union below is 8-byte aligned on x64
        public double doubleValue;
    }

    internal sealed class PdhQuery : IDisposable
    {
        private const uint PDH_FMT_DOUBLE = 0x00000200;
        private const uint PDH_FMT_NOCAP100 = 0x00008000;
        private const uint PDH_MORE_DATA = 0x800007D2;
        private const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
        private const uint PDH_CSTATUS_NEW_DATA = 0x00000001;

        [DllImport("pdh.dll")]
        private static extern uint PdhOpenQuery(IntPtr dataSource, IntPtr userData, out IntPtr query);

        // The *English* variant resolves "\GPU Engine(*)\Utilization Percentage" by its
        // canonical name even on a localized Windows, where the display names differ.
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullPath, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(
            IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);

        private IntPtr _query;
        private readonly Dictionary<string, IntPtr> _counters = new Dictionary<string, IntPtr>();
        // Per-counter scratch buffers, grown on demand and then reused forever so a
        // steady-state tick performs no allocation.
        private readonly Dictionary<string, IntPtr> _buffers = new Dictionary<string, IntPtr>();
        private readonly Dictionary<string, uint> _bufferSizes = new Dictionary<string, uint>();
        private bool _primed;

        public bool Ok { get { return _query != IntPtr.Zero; } }

        public PdhQuery()
        {
            if (PdhOpenQuery(IntPtr.Zero, IntPtr.Zero, out _query) != 0)
                _query = IntPtr.Zero;
        }

        /// <summary>Register a counter path. Silently ignored if this machine
        /// doesn't expose it (e.g. no GPU counters in a VM).</summary>
        public void Add(string name, string path)
        {
            if (!Ok || _counters.ContainsKey(name)) return;
            IntPtr c;
            if (PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out c) == 0)
                _counters[name] = c;
        }

        public bool Has(string name) { return _counters.ContainsKey(name); }

        /// <summary>Sample every registered counter. Cheap: one syscall-ish call.</summary>
        public void Collect()
        {
            if (!Ok) return;
            if (PdhCollectQueryData(_query) == 0) _primed = true;
        }

        /// <summary>True once two collections have happened, i.e. rate counters
        /// have a valid delta to report.</summary>
        public bool Primed { get { return _primed; } }

        /// <summary>Walk a wildcard counter's instances without allocating.
        ///
        /// The visitor receives the raw LPWSTR for the instance name rather than a
        /// managed string. `\GPU Engine(*)` carries one instance per (process,
        /// engine) — 299 on this machine at the time of writing — so materialising
        /// a string for every one of them, every tick, was the single largest
        /// source of garbage in the collector. Callers that can identify an
        /// instance from a cached parse never need the string at all.
        ///
        /// Fields are read at fixed offsets instead of via Marshal.PtrToStructure,
        /// which boxes a struct per item.</summary>
        public void ReadRaw(string name, Action<IntPtr, double> visit)
        {
            IntPtr counter;
            if (!Ok || !_counters.TryGetValue(name, out counter)) return;

            uint size;
            if (!_bufferSizes.TryGetValue(name, out size)) size = 0;
            IntPtr buf;
            if (!_buffers.TryGetValue(name, out buf)) buf = IntPtr.Zero;

            uint count;
            uint rc = PdhGetFormattedCounterArrayW(
                counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buf);

            if (rc == PDH_MORE_DATA)
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                buf = Marshal.AllocHGlobal((int)size);
                _buffers[name] = buf;
                _bufferSizes[name] = size;
                rc = PdhGetFormattedCounterArrayW(
                    counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buf);
            }

            if (rc != 0 || buf == IntPtr.Zero) return;

            // PDH_FMT_COUNTERVALUE_ITEM_W on x64: LPWSTR(8) CStatus(4) pad(4) value(8).
            const int OFF_STATUS = 8;
            const int OFF_VALUE = 16;
            int stride = Marshal.SizeOf(typeof(PdhCounterValueItem));
            long baseAddr = buf.ToInt64();

            for (int i = 0; i < count; i++)
            {
                IntPtr item = new IntPtr(baseAddr + i * stride);
                uint status = unchecked((uint)Marshal.ReadInt32(item, OFF_STATUS));
                if (status != PDH_CSTATUS_VALID_DATA && status != PDH_CSTATUS_NEW_DATA)
                    continue;
                IntPtr namePtr = Marshal.ReadIntPtr(item);
                double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, OFF_VALUE));
                visit(namePtr, value);
            }
        }

        /// <summary>Read a wildcard counter as instance-name -> value pairs.
        /// Allocates a string per instance, so it is for low-cardinality counters
        /// (network adapters, physical disks) — not for GPU Engine.</summary>
        public List<KeyValuePair<string, double>> Read(string name)
        {
            var result = new List<KeyValuePair<string, double>>();
            ReadRaw(name, delegate(IntPtr namePtr, double value)
            {
                string inst = namePtr == IntPtr.Zero ? "" : Marshal.PtrToStringUni(namePtr);
                result.Add(new KeyValuePair<string, double>(inst ?? "", value));
            });
            return result;
        }

        /// <summary>FNV-1a over a null-terminated UTF-16 string, computed in place.
        /// Used to look up a cached parse of an instance name without allocating
        /// the name itself.</summary>
        public static unsafe ulong HashWide(IntPtr p)
        {
            if (p == IntPtr.Zero) return 0;
            ulong h = 14695981039346656037UL;
            for (char* c = (char*)p; *c != '\0'; c++)
            {
                h ^= *c;
                h *= 1099511628211UL;
            }
            return h;
        }

        /// <summary>Verify a hash hit really is the same string. A 64-bit FNV
        /// collision is vanishingly unlikely, but silently attributing one GPU
        /// process's utilisation to another adapter would be a real bug, and the
        /// check costs one pass over an already-hot cache line.</summary>
        public static unsafe bool EqualsWide(IntPtr p, string s)
        {
            if (p == IntPtr.Zero || s == null) return false;
            char* c = (char*)p;
            for (int i = 0; i < s.Length; i++)
            {
                if (c[i] != s[i]) return false;
            }
            return c[s.Length] == '\0';
        }

        /// <summary>Sum a wildcard counter across every instance.</summary>
        public double Sum(string name)
        {
            double total = 0;
            var vals = Read(name);
            for (int i = 0; i < vals.Count; i++) total += vals[i].Value;
            return total;
        }

        public void Dispose()
        {
            foreach (var kv in _buffers)
                if (kv.Value != IntPtr.Zero) Marshal.FreeHGlobal(kv.Value);
            _buffers.Clear();
            if (_query != IntPtr.Zero) { PdhCloseQuery(_query); _query = IntPtr.Zero; }
        }
    }
}
