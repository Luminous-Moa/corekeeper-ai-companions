// The value set of the number-text cross check (scene replay 설계 3판 3.3): the same floats, written one line each by
// the runtime's own ToString (Runtime) and by AIFmt (Mine). On the game's Mono the two lines must be equal (test command
// fmtprobe.on, AIFmtProbeRun); Tools/core-tests/fixtures/fmt-mono.txt.gz is the Mono 6.13 output of these lines and
// core-tests check AIFmt against it on .NET 10.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class AIFmtProbe
{
    public static IEnumerable<float> Values()
    {
        foreach (var v in new float[] { 0f, -0f, 1f, -1f, 0.5f, 1.5f, 2.5f, -2.5f, 0.05f, 0.15f, 0.25f, 0.35f, 1.15f, 1.25f, 1.35f, 2.675f, 9.95f, 99.95f,
            0.1f, 0.2f, 0.3f, 1e-5f, 1e-7f, 1e7f, 1.5e7f, 123456.7f, 1234567.8f, 16777216f, 3.4e38f, 1.17549435e-38f, 1e-45f,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.045f, 0.0045f, 4.45f, 14.95f, 0.995f, 0.9995f })
            yield return v;
        for (int i = -2000; i <= 2000; i++) { yield return i / 20f; yield return i / 8f; yield return i * 0.01f; yield return i * 0.001f + 0.0005f; }
        uint s = 12345;
        for (int i = 0; i < 20000; i++)
        {
            s = s * 1664525u + 1013904223u;
            yield return (s % 2000000) / 1000f - 1000f;
            s = s * 1664525u + 1013904223u;
            yield return BitConverter.ToSingle(BitConverter.GetBytes(0x3C000000u + (s % 0x08000000u)), 0);
        }
    }

    static string Bits(float v) => BitConverter.ToUInt32(BitConverter.GetBytes(v), 0).ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>bits|G|F0..F4|G(v/3.0)|F1(v/3.0)|F2(v/3.0) by this runtime's ToString.</summary>
    public static string Runtime(float v)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(Bits(v)).Append('|').Append(v.ToString(inv));
        for (int d = 0; d <= 4; d++) sb.Append('|').Append(v.ToString("F" + d, inv));
        double dv = v / 3.0;
        return sb.Append('|').Append(dv.ToString(inv)).Append('|').Append(dv.ToString("F1", inv)).Append('|').Append(dv.ToString("F2", inv)).ToString();
    }

    /// <summary>The same line by AIFmt.</summary>
    public static string Mine(float v)
    {
        var sb = new StringBuilder(Bits(v)).Append('|').Append(AIFmt.G(v));
        for (int d = 0; d <= 4; d++) sb.Append('|').Append(AIFmt.F(v, d));
        double dv = v / 3.0;
        return sb.Append('|').Append(AIFmt.G(dv)).Append('|').Append(AIFmt.F(dv, 1)).Append('|').Append(AIFmt.F(dv, 2)).ToString();
    }

    /// <summary>A line of the fixture, checked by AIFmt: true when AIFmt writes the same line.</summary>
    public static bool Check(string line, out string mine)
    {
        int bar = line.IndexOf('|');
        uint bits = uint.Parse(line.Substring(0, bar), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        mine = Mine(BitConverter.ToSingle(BitConverter.GetBytes(bits), 0));
        return mine == line;
    }
}
