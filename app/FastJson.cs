// Minimal scanner for the handful of fields a tray frame carries.
//
// The full-frame path still uses JavaScriptSerializer, which is fine when the
// dashboard is open and the data is actually being rendered. It is the wrong
// tool for the tray: it boxes every value into a Dictionary<string, object>,
// which for a frame the tray reads four numbers out of is almost entirely
// garbage. At the hidden cadence that allocation churn was the single largest
// thing keeping the process awake.
//
// Callers pass the search needle as a string literal including the quotes and
// colon (e.g. "\"cpu_load\":"). Literals are interned by the runtime, so a
// lookup costs an ordinal IndexOf and nothing else -- no Substring, no
// double.Parse temporaries, no allocation at all on the number path.
//
// This is deliberately NOT a general JSON parser. It does no nesting analysis,
// so it is only safe on the flat tray frame where every key is unique. The full
// frame (which nests "inventory" and "drivers") must keep using the real
// deserializer.
using System;

namespace LegionApp
{
    internal static class FastJson
    {
        /// <summary>Index of the first character of the value for `needle`, or -1.</summary>
        private static int ValueStart(string s, string needle)
        {
            int i = s.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return -1;
            i += needle.Length;
            while (i < s.Length && s[i] == ' ') i++;
            return i < s.Length ? i : -1;
        }

        /// <summary>Number, or null for JSON null / a missing key / anything
        /// unparseable. Hand-rolled so no substring is materialised.</summary>
        public static double? Num(string s, string needle)
        {
            int i = ValueStart(s, needle);
            if (i < 0) return null;

            bool neg = false;
            if (s[i] == '-') { neg = true; i++; }
            else if (s[i] == '+') i++;

            long intPart = 0;
            int digits = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                intPart = intPart * 10 + (s[i] - '0');
                digits++; i++;
            }

            double val = intPart;
            if (i < s.Length && s[i] == '.')
            {
                i++;
                double scale = 0.1;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9')
                {
                    val += (s[i] - '0') * scale;
                    scale *= 0.1;
                    digits++; i++;
                }
            }
            if (digits == 0) return null;   // "null", or a string value
            return neg ? -val : val;
        }

        /// <summary>String value, unescaped only for the plain case. The tray
        /// frame's strings are short identifiers ("lhm-tctl") with no escapes, so
        /// a backslash is treated as end-of-interest rather than decoded.</summary>
        public static string Str(string s, string needle)
        {
            int i = ValueStart(s, needle);
            if (i < 0 || s[i] != '"') return null;
            i++;
            int start = i;
            while (i < s.Length && s[i] != '"' && s[i] != '\\') i++;
            return s.Substring(start, i - start);
        }

        public static bool Flag(string s, string needle)
        {
            int i = ValueStart(s, needle);
            return i >= 0 && s[i] == 't';   // true / false
        }
    }
}
