// Number text for the decision model's words, one algorithm on every runtime (scene replay 설계 3판 2.8, 3.3).
// The game runs on Unity's Mono, whose float/double formatting follows the .NET Framework rules: a float is first rounded
// to 7 significant digits (a double to 15), half away from zero on the exact binary value, and "F<n>" then rounds that
// decimal again to n decimals, half away from zero; a result whose digits are all zero has no minus sign; the default
// text ("G") drops trailing zeros and uses E notation from 1E-05 down and from 1E+<precision> up. .NET 10 (core-tests, the
// replay tool) differs (shortest round-trip, banker-like ties, "-0"), so text that must be rebuilt off the game goes
// through here. Matched against Mono 6.13 (Unity 6000.0.59 MonoBleedingEdge) output for 56,044 values, 0 differences;
// core-tests keep 5,640 of them (fixtures/fmt-mono.txt.gz). The game's own Mono is checked live by the test command
// fmtprobe.on (AIFmtProbe). Exact: the digits come from the exact binary value (small big-number arithmetic, no
// floating point in the rounding). Raw/ParseRaw are the canonical text of a float or double kept in a scene (9 / 17
// significant digits, the same text on every runtime, read back to the same bits).
using System;
using System.Collections.Generic;
using System.Text;

public static class AIFmt
{
    public const int FloatDigits = 7, DoubleDigits = 15;

    /// <summary>v.ToString("F" + decimals) as Mono writes it (float: 7 significant digits first).</summary>
    public static string F(float v, int decimals) => Fixed(v, FloatDigits, decimals);
    /// <summary>v.ToString("F" + decimals) as Mono writes it (double: 15 significant digits first).</summary>
    public static string F(double v, int decimals) => Fixed(v, DoubleDigits, decimals);
    /// <summary>v.ToString() / "{v}" as Mono writes it (G7).</summary>
    public static string G(float v) => General(v, FloatDigits);
    /// <summary>v.ToString() / "{v}" as Mono writes it (G15).</summary>
    public static string G(double v) => General(v, DoubleDigits);
    /// <summary>The canonical scene text of a float: 9 significant digits (enough to read back the same bits).</summary>
    public static string Raw(float v) => NegZero(v) ? "-0" : General(v, 9);
    /// <summary>The canonical scene text of a double: 17 significant digits.</summary>
    public static string Raw(double v) => NegZero(v) ? "-0" : General(v, 17);
    static bool NegZero(double v) => v == 0 && BitConverter.DoubleToInt64Bits(v) < 0;
    public static float ParseRaw(string s) => (float)ParseRawD(s);
    public static double ParseRawD(string s)
    {
        switch (s)
        {
            case "-0": return -0.0;
            case "NaN": return double.NaN;
            case "Infinity": return double.PositiveInfinity;
            case "-Infinity": return double.NegativeInfinity;
        }
        return double.Parse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
    }

    static string Special(double v) => double.IsNaN(v) ? "NaN" : v > 0 ? "Infinity" : "-Infinity";

    static string Fixed(double v, int precision, int decimals)
    {
        if (decimals < 0) decimals = 0;
        if (double.IsNaN(v) || double.IsInfinity(v)) return Special(v);
        bool neg = v < 0 || (v == 0 && BitConverter.DoubleToInt64Bits(v) < 0);
        // digits d[0..] with the decimal point after 'point' digits (point may be <= 0 or > d.Length)
        Round(Exact(Math.Abs(v), out int point), point, precision, out var d, out point);
        // second rounding: keep 'point + decimals' digits
        int keep = point + decimals;
        var r = new List<int>(d);
        if (keep < r.Count)
        {
            bool up = keep >= 0 && r[keep] >= 5;
            if (keep < 0) up = false;
            r.RemoveRange(Math.Max(keep, 0), r.Count - Math.Max(keep, 0));
            if (up) point += Inc(r);
            else if (keep < 0) { r.Clear(); }
        }
        var sb = new StringBuilder();
        bool nonzero = r.Exists(x => x != 0);
        if (neg && nonzero) sb.Append('-');
        if (point <= 0) sb.Append('0');
        else for (int i = 0; i < point; i++) sb.Append((char)('0' + (i < r.Count ? r[i] : 0)));
        if (decimals > 0)
        {
            sb.Append('.');
            for (int i = 0; i < decimals; i++) { int at = point + i; sb.Append((char)('0' + (at >= 0 && at < r.Count ? r[at] : 0))); }
        }
        return sb.ToString();
    }

    static string General(double v, int precision)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return Special(v);
        if (v == 0) return "0";
        bool neg = v < 0;
        Round(Exact(Math.Abs(v), out int point), point, precision, out var d, out point);
        int last = d.Count; while (last > 1 && d[last - 1] == 0) last--;
        d.RemoveRange(last, d.Count - last);
        var sb = new StringBuilder();
        if (neg) sb.Append('-');
        int exp = point - 1;   // the first digit's power of ten
        if (exp >= precision || exp < -4)
        {
            sb.Append((char)('0' + d[0]));
            if (d.Count > 1) { sb.Append('.'); for (int i = 1; i < d.Count; i++) sb.Append((char)('0' + d[i])); }
            sb.Append('E').Append(exp < 0 ? '-' : '+');
            int ae = Math.Abs(exp);
            if (ae < 10) sb.Append('0');
            sb.Append(ae);
            return sb.ToString();
        }
        if (point <= 0)
        {
            sb.Append("0.");
            for (int i = 0; i < -point; i++) sb.Append('0');
            foreach (int x in d) sb.Append((char)('0' + x));
            return sb.ToString();
        }
        for (int i = 0; i < Math.Max(point, d.Count); i++)
        {
            if (i == point) sb.Append('.');
            sb.Append((char)('0' + (i < d.Count ? d[i] : 0)));
        }
        return sb.ToString();
    }

    // round the exact digits to 'precision' significant digits, half away from zero; the result has exactly
    // 'precision' digits (zeros appended), point moves when 9..9 carries
    static void Round(List<int> exact, int point, int precision, out List<int> d, out int pointOut)
    {
        d = exact;
        if (d.Count > precision)
        {
            bool up = d[precision] >= 5;
            d.RemoveRange(precision, d.Count - precision);
            if (up) point += Inc(d);
        }
        while (d.Count < precision) d.Add(0);
        pointOut = point;
    }

    // adds one unit in the last place; returns 1 when a new leading digit appeared (999 -> 1000, kept length)
    static int Inc(List<int> d)
    {
        for (int i = d.Count - 1; i >= 0; i--)
        {
            if (d[i] < 9) { d[i]++; return 0; }
            d[i] = 0;
        }
        d.Insert(0, 1);
        if (d.Count > 1) d.RemoveAt(d.Count - 1);
        return 1;
    }

    // the exact decimal digits of a positive finite double (no leading zeros) and the decimal point position;
    // zero gives one digit 0 and point 1
    static List<int> Exact(double v, out int point)
    {
        long bits = BitConverter.DoubleToInt64Bits(v);
        int be = (int)((bits >> 52) & 0x7FF);
        ulong m = (ulong)bits & 0xFFFFFFFFFFFFFUL;
        if (be == 0) be = 1; else m |= 1UL << 52;
        int e = be - 1075;   // v = m * 2^e
        if (m == 0) { point = 1; return new List<int> { 0 }; }
        var n = new Nat(m);
        int frac = 0;   // digits after the point
        if (e >= 0) n.Shl(e);
        else { for (int i = 0; i < -e; i++) n.MulSmall(5); frac = -e; }
        string s = n.ToDecimal();
        var d = new List<int>(s.Length);
        foreach (char c in s) d.Add(c - '0');
        point = d.Count - frac;
        int lead = 0; while (lead < d.Count - 1 && d[lead] == 0) lead++;
        if (lead > 0) { d.RemoveRange(0, lead); point -= lead; }
        int tail = d.Count; while (tail > 1 && d[tail - 1] == 0) tail--;
        d.RemoveRange(tail, d.Count - tail);
        return d;
    }

    // a small natural number for the exact expansion (little-endian 32-bit limbs)
    sealed class Nat
    {
        readonly List<uint> l = new List<uint>();
        public Nat(ulong v) { l.Add((uint)v); if ((v >> 32) != 0) l.Add((uint)(v >> 32)); }
        public void MulSmall(uint k)
        {
            ulong carry = 0;
            for (int i = 0; i < l.Count; i++) { ulong t = (ulong)l[i] * k + carry; l[i] = (uint)t; carry = t >> 32; }
            if (carry != 0) l.Add((uint)carry);
        }
        public void Shl(int s)
        {
            int words = s / 32, bitsN = s % 32;
            if (bitsN != 0)
            {
                uint carry = 0;
                for (int i = 0; i < l.Count; i++) { uint x = l[i]; l[i] = (x << bitsN) | carry; carry = x >> (32 - bitsN); }
                if (carry != 0) l.Add(carry);
            }
            if (words > 0) l.InsertRange(0, new uint[words]);
        }
        uint DivSmall(uint k)
        {
            ulong rem = 0;
            for (int i = l.Count - 1; i >= 0; i--) { ulong cur = (rem << 32) | l[i]; l[i] = (uint)(cur / k); rem = cur % k; }
            while (l.Count > 1 && l[l.Count - 1] == 0) l.RemoveAt(l.Count - 1);
            return (uint)rem;
        }
        bool Zero => l.Count == 1 && l[0] == 0 || l.Count == 0;
        public string ToDecimal()
        {
            var parts = new List<uint>();
            while (!Zero) parts.Add(DivSmall(1000000000u));
            if (parts.Count == 0) return "0";
            var sb = new StringBuilder();
            sb.Append(parts[parts.Count - 1]);
            for (int i = parts.Count - 2; i >= 0; i--) sb.Append(parts[i].ToString("D9", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
