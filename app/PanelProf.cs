// Per-panel paint profiler. TEMPORARY -- built only to answer "which box costs
// the most", and removed once the answer is known. Kept in its own file so
// deleting it is one command and cannot damage Dashboard.cs.
//
// Enabled only when LEGION_PANEL_PROF=1 is set in the environment, so a stray
// build cannot leave timing overhead in the shipped app.
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace LegionApp
{
    internal static class PanelProf
    {
        public static readonly bool Enabled =
            Environment.GetEnvironmentVariable("LEGION_PANEL_PROF") == "1";

        private static readonly string[] Names =
            { "COMPUTE", "THERMAL", "PER-CORE", "HISTORY", "THROUGHPUT", "TOP PROCESSES", "SYSTEM" };

        private static readonly double[] Total = new double[16];
        private static readonly int[] Count = new int[16];
        private static readonly Stopwatch Sw = new Stopwatch();
        private static DateTime _since = DateTime.UtcNow;

        /// <summary>Start timing the next panel.</summary>
        public static void Begin()
        {
            if (!Enabled) return;
            Sw.Restart();
        }

        /// <summary>Charge the elapsed time to a panel kind.</summary>
        public static void Mark(int kind)
        {
            if (!Enabled) return;
            Sw.Stop();
            if (kind >= 0 && kind < Total.Length)
            {
                Total[kind] += Sw.Elapsed.TotalMilliseconds;
                Count[kind]++;
            }
            Dump();
            Sw.Restart();   // the next panel's clock starts here
        }

        private static void Dump()
        {
            double secs = (DateTime.UtcNow - _since).TotalSeconds;
            if (secs < 15.0) return;

            var sb = new StringBuilder();
            sb.AppendLine("=== per-panel paint cost over " + secs.ToString("F0") + "s ===");
            double grand = 0;
            for (int i = 0; i < Names.Length; i++) grand += Total[i];
            for (int i = 0; i < Names.Length; i++)
            {
                if (Count[i] == 0) continue;
                sb.AppendLine(string.Format(
                    "  {0,-14} paints={1,-5} avg={2,6:F2}ms  total={3,7:F0}ms  {4,5:F1}% of paint time",
                    Names[i], Count[i], Total[i] / Count[i], Total[i],
                    grand > 0 ? Total[i] / grand * 100.0 : 0.0));
                Total[i] = 0; Count[i] = 0;
            }
            try
            {
                File.AppendAllText(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "panel-prof.log"), sb.ToString());
            }
            catch (Exception) { }
            _since = DateTime.UtcNow;
        }
    }
}
