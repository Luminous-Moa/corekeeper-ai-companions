// ExpJson/BPJson serialization for DigFillDebt (AIPlayers/<world>/dig-fill-debt.json).
// Kept separate from Core/AIDigFill.cs so NativeTests.csproj compiles AIDigFill.cs without ExpJson/BPJson.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

public sealed class DigFillDebtRow
{
    public string Who = "";
    public int X, Y, Obj, Depth, Tries;
    public string Source = "";
    public DigFillWhyKind WhyKind;
    public string WhyDetail = "";
    public bool Placed, Told;
    public long CreatedUnix;

    public DigFillDebt.Item ToItem() => new DigFillDebt.Item
    {
        X = X, Y = Y, Obj = Obj, Depth = Depth, Tries = Tries,
        Source = Source ?? "", WhyKind = WhyKind, WhyDetail = WhyDetail ?? "",
        Placed = Placed, Told = Told, CreatedUnix = CreatedUnix, Since = float.NaN,
    };

    public static DigFillDebtRow From(string who, DigFillDebt.Item it) => new DigFillDebtRow
    {
        Who = who ?? "", X = it.X, Y = it.Y, Obj = it.Obj, Depth = it.Depth, Tries = it.Tries,
        Source = it.Source ?? "", WhyKind = it.WhyKind, WhyDetail = it.WhyDetail ?? "",
        Placed = it.Placed, Told = it.Told, CreatedUnix = it.CreatedUnix,
    };
}

public sealed class DigFillDebtBookData
{
    public const int Version = 1;
    public const string FileName = "dig-fill-debt.json";
    public static string RelPath(string world) => Path.Combine("AIPlayers", world ?? "", FileName);

    readonly Dictionary<(string who, int x, int y), DigFillDebtRow> _rows = new Dictionary<(string who, int x, int y), DigFillDebtRow>();
    public Dictionary<string, object> Extra;
    public int Count => _rows.Count;

    public List<DigFillDebtRow> All()
    {
        var l = new List<DigFillDebtRow>(_rows.Values);
        l.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.Who, b.Who);
            if (c != 0) return c;
            if (a.Y != b.Y) return a.Y.CompareTo(b.Y);
            return a.X.CompareTo(b.X);
        });
        return l;
    }

    public void Put(DigFillDebtRow r)
    {
        if (r == null) return;
        string w = r.Who ?? "";
        var key = (w, r.X, r.Y);
        if (!_rows.TryGetValue(key, out var cur) || r.CreatedUnix >= cur.CreatedUnix)
            _rows[key] = r;
    }

    public void Merge(DigFillDebtBookData other)
    {
        if (other == null) return;
        foreach (var r in other._rows.Values) Put(r);
    }

    public static DigFillDebtBookData FromLive(Dictionary<string, object> preserveExtra = null)
    {
        var data = new DigFillDebtBookData { Extra = preserveExtra };
        foreach (var entry in DigFillDebt.CaptureAll())
            data.Put(DigFillDebtRow.From(entry.who, entry.item));
        return data;
    }

    public List<(string who, DigFillDebt.Item item)> ToLiveItems()
    {
        var list = new List<(string who, DigFillDebt.Item item)>(_rows.Count);
        foreach (var r in All()) list.Add((r.Who, r.ToItem()));
        return list;
    }

    public string Write()
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version).Append(",\"debts\":[");
        var l = All();
        for (int i = 0; i < l.Count; i++)
        {
            var r = l[i];
            sb.Append(i > 0 ? ",\n" : "\n").Append('[')
              .Append(ExpJson.S(r.Who)).Append(',')
              .Append(I(r.X)).Append(',').Append(I(r.Y)).Append(',')
              .Append(I(r.Obj)).Append(',').Append(I(r.Depth)).Append(',')
              .Append(ExpJson.S(r.Source)).Append(',')
              .Append(I((int)r.WhyKind)).Append(',')
              .Append(ExpJson.S(r.WhyDetail)).Append(',')
              .Append(r.Placed ? "1" : "0").Append(',')
              .Append(I(r.Tries)).Append(',')
              .Append(r.Told ? "1" : "0").Append(',')
              .Append(r.CreatedUnix.ToString(CultureInfo.InvariantCulture))
              .Append(']');
        }
        sb.Append(l.Count > 0 ? "\n]" : "]");
        BPJson.Extra(sb, Extra);
        sb.Append("}\n");
        return sb.ToString();
    }

    public static AIBasePlanSet.ReadResult TryRead(string text, out DigFillDebtBookData data, List<string> warnings = null)
    {
        data = null;
        Dictionary<string, object> d = null;
        try { d = string.IsNullOrWhiteSpace(text) ? null : ExpJson.Parse(text) as Dictionary<string, object>; } catch { d = null; }
        if (d == null || !(d.TryGetValue("v", out var vv) && vv is double v && v == Math.Floor(v)))
            return AIBasePlanSet.ReadResult.Unreadable;
        if (v > Version) return AIBasePlanSet.ReadResult.Future;
        if (v < 1 || !(d.TryGetValue("debts", out var dv) && dv is List<object> dl))
            return AIBasePlanSet.ReadResult.Unreadable;
        var b = new DigFillDebtBookData { Extra = BPJson.Unknown(d, "v", "debts") };
        for (int i = 0; i < dl.Count; i++)
        {
            if (!(dl[i] is List<object> r) || r.Count < 12
                || !(r[0] is string who)
                || !AIBasePlanSet.Num(r[1], out int x) || !AIBasePlanSet.Num(r[2], out int y)
                || !AIBasePlanSet.Num(r[3], out int obj) || !AIBasePlanSet.Num(r[4], out int depth)
                || !(r[5] is string source)
                || !AIBasePlanSet.Num(r[6], out int whyKind)
                || !(r[7] is string whyDetail)
                || !AIBasePlanSet.Num(r[8], out int placed)
                || !AIBasePlanSet.Num(r[9], out int tries)
                || !AIBasePlanSet.Num(r[10], out int told)
                || !(r[11] is double cu) || cu != Math.Floor(cu))
            {
                warnings?.Add($"debts[{i}]: invalid row shape — skipped");
                continue;
            }
            b.Put(new DigFillDebtRow
            {
                Who = who, X = x, Y = y, Obj = obj, Depth = depth,
                Source = source, WhyKind = (DigFillWhyKind)whyKind, WhyDetail = whyDetail,
                Placed = placed != 0, Tries = tries, Told = told != 0, CreatedUnix = (long)cu,
            });
        }
        data = b;
        return AIBasePlanSet.ReadResult.Ok;
    }

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}
