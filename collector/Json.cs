// Minimal allocation-conscious JSON writer.
//
// Hand-rolled rather than pulling in Newtonsoft because the collector must build
// with nothing but the csc.exe that ships in C:\Windows — no NuGet, no restore.
// It also lets a frame be written straight into one reused StringBuilder, which
// matters when we emit a frame every second for hours.
//
// Naming: Put(...) takes non-nullable values, PutN(...) takes nullable ones. They
// are deliberately NOT overloads of the same name — an `int` argument converts
// implicitly to both `long` and `int?`, which C# rejects as ambiguous.
using System;
using System.Globalization;
using System.Text;

namespace LegionCollector
{
    internal sealed class Json
    {
        private readonly StringBuilder _sb = new StringBuilder(8192);
        // Tracks whether the container at each nesting depth already has a member,
        // so we know when to emit a separating comma.
        private readonly bool[] _hasItem = new bool[16];
        private int _depth;

        public void Reset()
        {
            _sb.Length = 0;
            _depth = 0;
            for (int i = 0; i < _hasItem.Length; i++) _hasItem[i] = false;
        }

        private void Sep()
        {
            if (_hasItem[_depth]) _sb.Append(',');
            _hasItem[_depth] = true;
        }

        private void Push(char open)
        {
            _sb.Append(open);
            _depth++;
            if (_depth < _hasItem.Length) _hasItem[_depth] = false;
        }

        private void Pop(char close)
        {
            _depth--;
            _sb.Append(close);
        }

        public Json Obj() { Sep(); Push('{'); return this; }
        public Json Obj(string key) { Key(key); Push('{'); return this; }
        public Json EndObj() { Pop('}'); return this; }
        public Json Arr(string key) { Key(key); Push('['); return this; }
        public Json EndArr() { Pop(']'); return this; }

        private void Key(string key)
        {
            Sep();
            Escape(key);
            _sb.Append(':');
        }

        // ---- non-nullable ----
        public Json Put(string key, string v)
        {
            Key(key);
            if (v == null) _sb.Append("null"); else Escape(v);
            return this;
        }

        public Json Put(string key, bool v)
        {
            Key(key);
            _sb.Append(v ? "true" : "false");
            return this;
        }

        public Json Put(string key, long v)
        {
            Key(key);
            _sb.Append(v.ToString(CultureInfo.InvariantCulture));
            return this;
        }

        public Json Put(string key, double v, int decimals)
        {
            Key(key);
            AppendNum(v, decimals);
            return this;
        }

        // ---- nullable: emit JSON null so the TUI can tell "no sensor" from a real 0 ----
        public Json PutN(string key, int? v)
        {
            Key(key);
            if (v.HasValue) _sb.Append(v.Value.ToString(CultureInfo.InvariantCulture));
            else _sb.Append("null");
            return this;
        }

        public Json PutN(string key, long? v)
        {
            Key(key);
            if (v.HasValue) _sb.Append(v.Value.ToString(CultureInfo.InvariantCulture));
            else _sb.Append("null");
            return this;
        }

        public Json PutN(string key, double? v, int decimals)
        {
            Key(key);
            if (!v.HasValue) { _sb.Append("null"); return this; }
            AppendNum(v.Value, decimals);
            return this;
        }

        public Json PutN(string key, bool? v)
        {
            Key(key);
            if (!v.HasValue) { _sb.Append("null"); return this; }
            _sb.Append(v.Value ? "true" : "false");
            return this;
        }

        // ---- bare array elements ----
        public Json RawVal(double v, int decimals)
        {
            Sep();
            AppendNum(v, decimals);
            return this;
        }

        public Json RawStr(string v)
        {
            Sep();
            if (v == null) _sb.Append("null"); else Escape(v);
            return this;
        }

        private void AppendNum(double v, int decimals)
        {
            // NaN/Infinity are not legal JSON; a dead sensor becomes null.
            if (double.IsNaN(v) || double.IsInfinity(v)) { _sb.Append("null"); return; }
            _sb.Append(Math.Round(v, decimals).ToString("0.####", CultureInfo.InvariantCulture));
        }

        private void Escape(string s)
        {
            _sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': _sb.Append("\\\""); break;
                    case '\\': _sb.Append("\\\\"); break;
                    case '\n': _sb.Append("\\n"); break;
                    case '\r': _sb.Append("\\r"); break;
                    case '\t': _sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == 0x7f)
                            _sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            _sb.Append(c);
                        break;
                }
            }
            _sb.Append('"');
        }

        public override string ToString() { return _sb.ToString(); }
    }
}
