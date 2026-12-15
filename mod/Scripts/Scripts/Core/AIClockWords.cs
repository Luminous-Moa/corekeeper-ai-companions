// AIClockWords — the time of a past result in the real-clock form the memory block uses (Tools/ai-bridge/memrender.mjs clockRel /
// clockU1): the same local day "방금" (under 90 s) / "N분 전" (under 5400 s) / "N시간 전", the day before "어제 HH:MM", earlier
// "M/D HH:MM". No time (unix ≤ 0): "". Local time of the machine that builds the report.
using System;

public static class AIClockWords
{
    public static string Rel(long unix, long nowUnix)
    {
        if (unix <= 0) return "";
        var t = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        var n = DateTimeOffset.FromUnixTimeSeconds(Math.Max(nowUnix, 0)).ToLocalTime();
        if (t.Date == n.Date)
        {
            long s = Math.Max(0, nowUnix - unix);
            return s < 90 ? "방금" : s < 5400 ? $"{Round(s / 60.0)}분 전" : $"{Round(s / 3600.0)}시간 전";
        }
        string hm = t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (t.Date == n.Date.AddDays(-1)) return $"어제 {hm}";
        return $"{t.Month}/{t.Day} {hm}";
    }

    // JavaScript Math.round (half up), so the words are the bridge's
    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
