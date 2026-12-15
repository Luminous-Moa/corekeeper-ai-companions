// AIBaseAreaAsk — 기지범위LLM S4 C2 (설계 2026-11-14-기지범위LLM design-s4.md 6.5 · 6.6 · 8.2 · 9장, 2026-11-15): asking the host about
// the places the judge was unsure of, and the record's new fields. Unity-free: core-tests BASEAREAASK. Nothing in the mod calls it
// yet (C5 saves, C6 says and hears, C7 pins) — no behaviour changes in C2.
//   Pick      what is asked after a judgement (9.1): a wide zone chosen (1), a zone with a person's trace a door joins to the base's
//             that the judge left out (2), an unsure zone worth asking (3: a strong trace or more than 30 tiles of one, not wide,
//             within 48 of the base); not the rest of the unsure (4), the base's zone put back (5), the stand-in (7); the range much
//             changed against an llm / host record of the same point (6). Rails are no laid floor here (HumanNoRail). Two at a
//             time, the same place twice at most, none while a question is open.
//   Place     the place in a person's words (9.2): from the core / the base, the direction and about how far, the size, the
//             shape and what stands out — no coordinates (two places said the same: '더 북쪽' …; still the same: an x range)
//   Classify  a host's @line while questions are open (9.3, 재검수 N1): an answer or an ask-back only with a word pointing at an open
//             question (its number, a word of its place, '거기' when one is open) and a verdict / question word; everything else
//             is 'other' (the line goes on as now, byte for byte)
//   notes     the note of an answer (120 chars, the box for the judge), NotesFor (the newest 6, 120 each, 600 in all), a record
//             keeps 20
//   closing   Settle after a judgement (resolved · answered after two rejudges · stale), Close (base moved · session end · the
//             member who asked left: N5), Expire (24 h)
//   AreaPins  the host's pins by zone (6.5) and the dug tiles by tile (6.6: PinTiles, the same tiles twice = once)
//   AreaRecordExtra   base-areas.json v1's optional fields r · inner_doors · zones · asks · pins · input (8.2), each read on its own
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// ---------------------------------------------------------------------- row runs [[y, x0, x1], …] (the record's inside, the pins)

public static class AreaTileRuns
{
    public static List<(int y, int x0, int x1)> Of(IEnumerable<(int x, int y)> tiles)
    {
        var l = new List<(int x, int y)>(new HashSet<(int x, int y)>(tiles ?? new (int, int)[0]));
        l.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        var runs = new List<(int y, int x0, int x1)>();
        for (int i = 0; i < l.Count;)
        {
            int j = i;
            while (j + 1 < l.Count && l[j + 1].y == l[i].y && l[j + 1].x == l[j].x + 1) j++;
            runs.Add((l[i].y, l[i].x, l[j].x));
            i = j + 1;
        }
        return runs;
    }
    public static HashSet<(int x, int y)> Tiles(IEnumerable<(int y, int x0, int x1)> runs)
    {
        var s = new HashSet<(int x, int y)>();
        if (runs != null) foreach (var r in runs) for (int x = r.x0; x <= r.x1; x++) s.Add((x, r.y));
        return s;
    }
    public static string Json(IList<(int y, int x0, int x1)> runs)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < runs.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(runs[i].y)).Append(',').Append(I(runs[i].x0)).Append(',').Append(I(runs[i].x1)).Append(']');
        return sb.Append(']').ToString();
    }
    public static bool Read(object v, List<(int y, int x0, int x1)> into)
    {
        if (!(v is List<object> l)) return false;
        var got = new List<(int y, int x0, int x1)>();
        foreach (var t in l)
        {
            if (!(t is List<object> p) || p.Count != 3 || !Num(p[0], out int y) || !Num(p[1], out int x0) || !Num(p[2], out int x1) || x1 < x0) return false;
            got.Add((y, x0, x1));
        }
        into.AddRange(got);
        return true;
    }
    internal static bool Num(object o, out int v) { v = 0; if (!(o is double d) || d != Math.Floor(d) || Math.Abs(d) > 1e9) return false; v = (int)d; return true; }
    internal static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}

// ---------------------------------------------------------------------- the record's new parts

/// <summary>8.2 zones: a zone's summary in the record (the zone ids change from judgement to judgement; the box and size do not).</summary>
public sealed class AreaZoneSum
{
    public string Id = "", State = "";   // base | unsure | out
    public int N, X0, Y0, X1, Y1, Plants, Placed, Floor;
    public static AreaZoneSum Of(AreaZone z, string state) => new AreaZoneSum
    {
        Id = z.id, State = state, N = z.Area, X0 = z.x0, Y0 = z.y0, X1 = z.x1, Y1 = z.y1,
        Plants = z.placed.TryGetValue("plant", out int p) ? p : 0, Placed = z.Placed, Floor = z.FloorNoRail,
    };
}

/// <summary>8.2 asks: one place asked about (9장). Key: the box and the size (the same place: the box ±2 tiles, the size ±20 %).</summary>
public sealed class AreaAsk
{
    public string Key = "", No = "", Place = "", More = "", Short = "", Why = "", State = "", By = "";
    public readonly List<string> Cue = new List<string>();   // the words of its place that point at it (9.3 (나))
    public int X0, Y0, X1, Y1, N, Times, Rejudges;
    public long Unix;
    public bool Heard;                                       // an answer came; the judgement after it settles it
    // C8 검수 H1: the host's last answer to it — "in" (넣어 · 기지야 …) | "out" (빼 · 아니 …) | "" (none, or one that said neither
    // or both); kept after Settle · Close (Heard is not), saved as "took" (only when given: an old file reads as "")
    public string Took = "";
    public string Kind = "";                                 // 기지범위 v2 (4장): an endless one's kind — "edge" (128 seen) | "unseen" (not seen whole); not saved (said once, when opened)
    public int R;                                            // … and the window r it was seen at (not saved)
    public string Box => $"x{AreaTileRuns.I(X0)}~{AreaTileRuns.I(X1)} y{AreaTileRuns.I(Y0)}~{AreaTileRuns.I(Y1)}";
    public static string KeyOf(int x0, int y0, int x1, int y1, int n) => $"x{AreaTileRuns.I(x0)}~{AreaTileRuns.I(x1)} y{AreaTileRuns.I(y0)}~{AreaTileRuns.I(y1)} n{AreaTileRuns.I(n)}";
    public bool Same(int x0, int y0, int x1, int y1, int n)
        => Math.Abs(X0 - x0) <= 2 && Math.Abs(Y0 - y0) <= 2 && Math.Abs(X1 - x1) <= 2 && Math.Abs(Y1 - y1) <= 2 && Math.Abs(N - n) <= 0.2 * Math.Max(N, n);
    public bool Open => State == AIBaseAreaAsk.StOpen;
}

/// <summary>A group of dug tiles (6.6): one a dig job (by "dig:&lt;id&gt;").</summary>
public sealed class AreaTileGroup
{
    public string By = ""; public long Unix;
    public readonly List<(int y, int x0, int x1)> Runs = new List<(int y, int x0, int x1)>();
}

/// <summary>8.2 pins: the host's add / drop by zone (6.5, the tiles of the zones picked) and the dug tiles by tile (6.6).</summary>
public sealed class AreaPins
{
    public readonly List<(int y, int x0, int x1)> Add = new List<(int y, int x0, int x1)>(), Drop = new List<(int y, int x0, int x1)>();
    public long Unix; public string By = "";
    public readonly List<AreaTileGroup> AddTiles = new List<AreaTileGroup>();
    public bool Empty => Add.Count == 0 && Drop.Count == 0 && AddTiles.Count == 0;
    public int Places;   // how many host pins (show / report: 호스트 고정 n곳)

    /// <summary>
    /// 6.5: the host puts a zone in (add) or takes it out (drop): its tiles go to that list and out of the other (the host's last
    /// word wins). Returns whether anything changed.
    /// </summary>
    public bool PinZone(IEnumerable<(int x, int y)> tiles, bool add, string by, long unix)
    {
        var t = new HashSet<(int x, int y)>(tiles ?? new (int, int)[0]);
        if (t.Count == 0) return false;
        var into = AreaTileRuns.Tiles(add ? Add : Drop); var from = AreaTileRuns.Tiles(add ? Drop : Add);
        bool known = into.Overlaps(t) || from.Overlaps(t);
        int before = into.Count + from.Count * 100000;
        into.UnionWith(t); from.ExceptWith(t);
        if (into.Count + from.Count * 100000 == before) return false;
        Set(add ? Add : Drop, into); Set(add ? Drop : Add, from);
        Unix = unix; By = by ?? "";
        if (!known) Places++;   // C2 검수 L4: a new place (pinning the same one again, either way, is not one more)
        return true;
    }
    /// <summary>
    /// 6.6 PinTiles (the game's AIBaseArea.PinTiles calls this, C5b): the dug tiles joined into the group of the same by (row runs
    /// merged, no overlap). The same tiles again change nothing (idempotent: the base design hands the dug tiles again at the next
    /// visit). Returns whether a tile was new.
    /// </summary>
    public bool PinTiles(IEnumerable<(int y, int x0, int x1)> runs, string by, long unix)
    {
        var add = AreaTileRuns.Tiles(runs);
        if (add.Count == 0 || string.IsNullOrEmpty(by)) return false;
        var g = AddTiles.Find(x => x.By == by);
        if (g == null) { g = new AreaTileGroup { By = by, Unix = unix }; AddTiles.Add(g); }
        var have = AreaTileRuns.Tiles(g.Runs);
        int n = have.Count; have.UnionWith(add);
        if (have.Count == n) return false;
        Set(g.Runs, have); g.Unix = unix;
        return true;
    }
    /// <summary>These tiles out of the drop pins (the core room's, which is always the base). Returns whether a drop tile went.</summary>
    public bool Unpin(IEnumerable<(int x, int y)> tiles)
    {
        if (tiles == null || Drop.Count == 0) return false;
        var drop = AreaTileRuns.Tiles(Drop);
        int n = drop.Count; drop.ExceptWith(tiles);
        if (drop.Count == n) return false;
        Set(Drop, drop);
        return true;
    }
    public HashSet<(int x, int y)> DugTiles() { var s = new HashSet<(int x, int y)>(); foreach (var g in AddTiles) s.UnionWith(AreaTileRuns.Tiles(g.Runs)); return s; }
    static void Set(List<(int y, int x0, int x1)> l, IEnumerable<(int x, int y)> tiles) { l.Clear(); l.AddRange(AreaTileRuns.Of(tiles)); }
}

/// <summary>base-areas.json v1's optional fields (8.2): written only when they hold something, each read on its own (검수 M6).</summary>
public static class AreaRecordExtra
{
    static string I(int v) => AreaTileRuns.I(v);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);

    public static void Write(StringBuilder sb, AreaRecord b)
    {
        if (b.R > 0) sb.Append(",\n \"r\":").Append(I(b.R));
        if (b.InnerDoors.Count > 0)
        {
            sb.Append(",\n \"inner_doors\":[");
            for (int i = 0; i < b.InnerDoors.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(b.InnerDoors[i].x)).Append(',').Append(I(b.InnerDoors[i].y)).Append(']');
            sb.Append(']');
        }
        if (b.Zones.Count > 0)
        {
            sb.Append(",\n \"zones\":[");
            for (int i = 0; i < b.Zones.Count; i++)
            {
                var z = b.Zones[i];
                sb.Append(i > 0 ? "," : "").Append("{\"id\":").Append(ExpJson.S(z.Id)).Append(",\"n\":").Append(I(z.N)).Append(",\"box\":[").Append(I(z.X0)).Append(',').Append(I(z.Y0)).Append(',').Append(I(z.X1)).Append(',').Append(I(z.Y1))
                  .Append("],\"plants\":").Append(I(z.Plants)).Append(",\"placed\":").Append(I(z.Placed)).Append(",\"floor\":").Append(I(z.Floor)).Append(",\"state\":").Append(ExpJson.S(z.State)).Append('}');
            }
            sb.Append(']');
        }
        if (b.Asks.Count > 0)
        {
            sb.Append(",\n \"asks\":[");
            for (int i = 0; i < b.Asks.Count; i++)
            {
                var a = b.Asks[i];
                sb.Append(i > 0 ? ",\n  " : "").Append("{\"key\":").Append(ExpJson.S(a.Key)).Append(",\"no\":").Append(ExpJson.S(a.No)).Append(",\"place\":").Append(ExpJson.S(a.Place))
                  .Append(",\"short\":").Append(ExpJson.S(a.Short)).Append(",\"cue\":").Append(ExpJson.Arr(a.Cue)).Append(",\"more\":").Append(ExpJson.S(a.More))
                  .Append(",\"box\":[").Append(I(a.X0)).Append(',').Append(I(a.Y0)).Append(',').Append(I(a.X1)).Append(',').Append(I(a.Y1)).Append("],\"n\":").Append(I(a.N))
                  .Append(",\"why\":").Append(ExpJson.S(a.Why)).Append(",\"unix\":").Append(L(a.Unix)).Append(",\"state\":").Append(ExpJson.S(a.State)).Append(",\"by\":").Append(ExpJson.S(a.By))
                  .Append(",\"times\":").Append(I(a.Times)).Append(",\"rejudges\":").Append(I(a.Rejudges)).Append(",\"heard\":").Append(a.Heard ? "true" : "false");
                if (a.Took != "") sb.Append(",\"took\":").Append(ExpJson.S(a.Took));   // C8 검수 H1: none written when not given (a file without answers as before)
                sb.Append('}');
            }
            sb.Append(']');
        }
        if (!b.Pins.Empty)
        {
            var p = b.Pins;
            sb.Append(",\n \"pins\":{\"add\":").Append(AreaTileRuns.Json(p.Add)).Append(",\"drop\":").Append(AreaTileRuns.Json(p.Drop)).Append(",\"unix\":").Append(L(p.Unix)).Append(",\"by\":").Append(ExpJson.S(p.By))
              .Append(",\"places\":").Append(I(p.Places)).Append(",\"add_tiles\":[");
            for (int i = 0; i < p.AddTiles.Count; i++)
                sb.Append(i > 0 ? "," : "").Append("{\"add_tiles\":").Append(AreaTileRuns.Json(p.AddTiles[i].Runs)).Append(",\"by\":").Append(ExpJson.S(p.AddTiles[i].By)).Append(",\"unix\":").Append(L(p.AddTiles[i].Unix)).Append('}');
            sb.Append("]}");
        }
        if (b.InputFile != "") sb.Append(",\n \"input\":{\"file\":").Append(ExpJson.S(b.InputFile)).Append(",\"hash\":").Append(ExpJson.S(b.InputHash)).Append('}');
        // 기지범위 v2: partial · unseen · disk_seen (only when there)
        if (b.Disk) sb.Append(",\n \"disk\":true");   // 검수 중요 2
        if (b.MapVer >= 2) sb.Append(",\n \"map_ver\":").Append(I(b.MapVer));   // 가상 벽 검수 중요 4 (1: not written)
        if (b.Partial) sb.Append(",\n \"partial\":true,\"unseen\":").Append(AreaTileRuns.Json(b.Unseen));
        if (b.DiskSeenSet) sb.Append(",\n \"disk_seen\":{\"strong\":").Append(I(b.DiskStrong)).Append(",\"floor\":").Append(I(b.DiskFloor)).Append('}');
        if (b.Local) sb.Append(",\n \"local\":true");
        if (b.EmptyCore) sb.Append(",\n \"empty_core\":true");
        if (b.CoreRedone) sb.Append(",\n \"core_redo\":true");
        if (b.EnclSet) sb.Append(",\n \"encl\":{\"box\":[").Append(I(b.EnclX0)).Append(',').Append(I(b.EnclY0)).Append(',').Append(I(b.EnclX1)).Append(',').Append(I(b.EnclY1))
            .Append("],\"out_strong\":").Append(I(b.OutStrong)).Append(",\"out_floor\":").Append(I(b.OutFloor)).Append('}');
    }

    public static void Read(Dictionary<string, object> b, AreaRecord r, List<string> warn)
    {
        void Bad(string what) => warn?.Add($"base-areas.json {r.Id}: {what} 모양이 틀려 버림");
        if (b.TryGetValue("r", out var rv)) { if (AreaTileRuns.Num(rv, out int rr) && rr >= 0) r.R = rr; else Bad("r"); }
        if (b.TryGetValue("inner_doors", out var dv))
        {
            var got = new List<(int x, int y)>(); bool ok = dv is List<object>;
            if (ok) foreach (var t in (List<object>)dv) { if (t is List<object> p && p.Count == 2 && AreaTileRuns.Num(p[0], out int x) && AreaTileRuns.Num(p[1], out int y)) got.Add((x, y)); else { ok = false; break; } }
            if (ok) r.InnerDoors.AddRange(got); else Bad("inner_doors");
        }
        if (b.TryGetValue("zones", out var zv))
        {
            var got = new List<AreaZoneSum>(); bool ok = zv is List<object>;
            if (ok) foreach (var t in (List<object>)zv)
                {
                    if (!(t is Dictionary<string, object> zd) || !Box(zd, out int x0, out int y0, out int x1, out int y1)) { ok = false; break; }
                    got.Add(new AreaZoneSum { Id = ExpJson.GetS(zd, "id"), N = ExpJson.GetI(zd, "n"), X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Plants = ExpJson.GetI(zd, "plants"), Placed = ExpJson.GetI(zd, "placed"), Floor = ExpJson.GetI(zd, "floor"), State = ExpJson.GetS(zd, "state") });
                }
            if (ok) r.Zones.AddRange(got); else Bad("zones");
        }
        if (b.TryGetValue("asks", out var av))
        {
            if (!(av is List<object> al)) Bad("asks");
            else
                foreach (var t in al)
                {
                    // one question out of shape: that one dropped (the rest kept)
                    // one question out of shape — or a number field (times · rejudges · n · unix) not a whole number (C2 검수 L3: a limit must not read as 0) — dropped
                    if (!(t is Dictionary<string, object> ad) || !Box(ad, out int x0, out int y0, out int x1, out int y1) || ExpJson.GetS(ad, "key") == ""
                        || !NumOk(ad, "times") || !NumOk(ad, "rejudges") || !NumOk(ad, "n") || !NumOk(ad, "unix")) { Bad("asks 한 칸"); continue; }
                    var a = new AreaAsk
                    {
                        Key = ExpJson.GetS(ad, "key"), No = AIBaseAreaAsk.NoOf(ExpJson.GetS(ad, "no")), Place = ExpJson.GetS(ad, "place"), Short = ExpJson.GetS(ad, "short"), More = ExpJson.GetS(ad, "more"),
                        X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, N = ExpJson.GetI(ad, "n"), Why = ExpJson.GetS(ad, "why"), Unix = ExpJson.GetL(ad, "unix"), State = ExpJson.GetS(ad, "state"),
                        By = ExpJson.GetS(ad, "by"), Times = ExpJson.GetI(ad, "times"), Rejudges = ExpJson.GetI(ad, "rejudges"), Heard = ad.TryGetValue("heard", out var hv) && hv is bool hb && hb,
                        Took = ExpJson.GetS(ad, "took") is var tk && (tk == "in" || tk == "out") ? tk : "",   // C8 검수 H1: anything else (an old file: none) reads as ""
                    };
                    a.Cue.AddRange(ExpJson.GetSA(ad, "cue"));
                    r.Asks.Add(a);
                }
        }
        if (b.TryGetValue("pins", out var pv))
        {
            var p = new AreaPins(); bool ok = pv is Dictionary<string, object>;
            if (ok)
            {
                var pd = (Dictionary<string, object>)pv;
                ok = (!pd.ContainsKey("add") || AreaTileRuns.Read(pd["add"], p.Add)) && (!pd.ContainsKey("drop") || AreaTileRuns.Read(pd["drop"], p.Drop));
                p.Unix = ExpJson.GetL(pd, "unix"); p.By = ExpJson.GetS(pd, "by"); p.Places = ExpJson.GetI(pd, "places");
                if (ok && pd.TryGetValue("add_tiles", out var gv))
                {
                    if (!(gv is List<object> gl)) ok = false;
                    else foreach (var g in gl)
                        {
                            var grp = new AreaTileGroup();
                            if (!(g is Dictionary<string, object> gd) || !gd.ContainsKey("add_tiles") || !AreaTileRuns.Read(gd["add_tiles"], grp.Runs)) { ok = false; break; }
                            grp.By = ExpJson.GetS(gd, "by"); grp.Unix = ExpJson.GetL(gd, "unix");
                            p.AddTiles.Add(grp);
                        }
                }
            }
            if (ok) r.Pins = p; else Bad("pins");
        }
        if (b.TryGetValue("input", out var iv))
        {
            if (iv is Dictionary<string, object> id) { r.InputFile = ExpJson.GetS(id, "file"); r.InputHash = ExpJson.GetS(id, "hash"); }
            else Bad("input");
        }
        // 기지범위 v2: partial · unseen · disk_seen
        if (b.TryGetValue("partial", out var pv2) && pv2 is bool pb && pb)
        {
            var got = new List<(int y, int x0, int x1)>();
            if (b.TryGetValue("unseen", out var uv) && AreaTileRuns.Read(uv, got)) { r.Partial = true; r.Unseen.AddRange(got); } else Bad("unseen");
        }
        // 가상 벽 검수 중요 4: map_ver (absent: 1, no gaps)
        if (b.TryGetValue("map_ver", out var mv)) { if (AreaTileRuns.Num(mv, out int mvi) && mvi >= 1) r.MapVer = mvi; else Bad("map_ver"); }
        // 검수 중요 2: the disk flag; a file without it (the v2 format before it) — no zone and no inside is the disk
        if (b.TryGetValue("disk", out var dk)) { if (dk is bool db) r.Disk = db; else Bad("disk"); }
        else r.Disk = r.ZonesChosen.Count == 0 && r.Inside.Count == 0;
        if (b.TryGetValue("disk_seen", out var dsv))
        {
            if (dsv is Dictionary<string, object> dd && NumOk(dd, "strong") && NumOk(dd, "floor")) { r.DiskSeenSet = true; r.DiskStrong = ExpJson.GetI(dd, "strong"); r.DiskFloor = ExpJson.GetI(dd, "floor"); }
            else Bad("disk_seen");
        }
        if (b.TryGetValue("local", out var lv)) { if (lv is bool lb) r.Local = lb; else Bad("local"); }
        if (b.TryGetValue("empty_core", out var ev)) { if (ev is bool eb) r.EmptyCore = eb; else Bad("empty_core"); }
        if (b.TryGetValue("core_redo", out var crv)) { if (crv is bool crb) r.CoreRedone = crb; else Bad("core_redo"); }
        if (b.TryGetValue("encl", out var nv))
        {
            if (nv is Dictionary<string, object> nd && Box(nd, out int ex0, out int ey0, out int ex1, out int ey1) && NumOk(nd, "out_strong") && NumOk(nd, "out_floor"))
            { r.EnclSet = true; r.EnclX0 = ex0; r.EnclY0 = ey0; r.EnclX1 = ex1; r.EnclY1 = ey1; r.OutStrong = ExpJson.GetI(nd, "out_strong"); r.OutFloor = ExpJson.GetI(nd, "out_floor"); }
            else Bad("encl");
        }
    }
    static bool NumOk(Dictionary<string, object> d, string k) => !d.TryGetValue(k, out var v) || v is double x && x == Math.Floor(x);
    static bool Box(Dictionary<string, object> d, out int x0, out int y0, out int x1, out int y1)
    {
        x0 = y0 = x1 = y1 = 0;
        return d.TryGetValue("box", out var v) && v is List<object> l && l.Count == 4 && AreaTileRuns.Num(l[0], out x0) && AreaTileRuns.Num(l[1], out y0) && AreaTileRuns.Num(l[2], out x1) && AreaTileRuns.Num(l[3], out y1);
    }
}

// ---------------------------------------------------------------------- the asking rules

/// <summary>A place Pick found strange (9.1): its order, what kind, the zone (null for 'the range changed'), its box and size.</summary>
public sealed class AskPick
{
    public int Order; public string Why = ""; public AreaZone Zone; public string Kind = ""; public int R;
    public int X0, Y0, X1, Y1, N, Prev;
    public string Key => AreaAsk.KeyOf(X0, Y0, X1, Y1, N);
}

// Unsure: a bare answer ("빼") that fits more than one open question — the mod asks for the number (nothing changed)
public enum AskHeardKind { Other, Answer, AskBack, Unsure }
public sealed class AskHeard { public AskHeardKind Kind; public readonly List<AreaAsk> Refs = new List<AreaAsk>(); public AreaNote Note; }

public static class AIBaseAreaAsk
{
    public const string StOpen = "open", StResolved = "resolved", StAnswered = "answered", StStale = "stale", StMoved = "base_moved", StSessionEnd = "session_end";
    public const long UnseenGapSec = 60 * 60;   // 검수 v2 사소 3: an unseen endless question once an hour (as the watch's p · q)
    public const int AtOnce = 2, TimesMax = 2, RejudgeMax = 2;            // 9.1: two at a time, the same place twice; 9.3: two rejudges a question
    public const int AsksKept = 30;                                       // C2 검수 L2: the questions kept a base (closed ones dropped, oldest first)
    public const int AskNear = 48, HumanBig = 30;                         // 9.1 차례 3
    public const double DropShare = 0.3, GrowTimes = 2.0;                 // 9.1 차례 6
    public const int NotesKept = 20, NotesSent = 6, NoteChars = 120, NotesChars = 600;   // 9.3 (검수 H1)
    // C2 검수 L1: every unix here is in seconds, as the record, the notes and area-input (ToUnixTimeSeconds; Open, Heard, Expire)
    public const long OpenSec = 24L * 60 * 60;                           // 9.3: closed a day after it was opened
    public const int LineChars = 80;                                      // a question line's width (AIPlanner.Say cut at 80 until 채팅-글자수, 2026-11-23; kept: short lines read well)
    public const int BigTiles = 400;                                      // 9.2: a zone past this is "큰" (D1 F2: placed by its nearest tile)
    // the questions' numbers as the chat font shows them ("1번": the circled ①… are not in the game's font) — Classify takes ①… too
    static readonly string[] Nos = { "1번", "2번", "3번", "4번", "5번", "6번", "7번", "8번", "9번", "10번" };
    static readonly string[] Circled = { "①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧", "⑨", "⑩" };
    /// <summary>A question's number read from a file: an old record's "①" … is "1번" …; anything else as it is.</summary>
    public static string NoOf(string no) { int i = Array.IndexOf(Circled, no ?? ""); return i < 0 ? no ?? "" : Nos[i]; }
    // 검수 v2 중요 3: the smallest number not in used
    static string FreeNo(HashSet<string> used) { foreach (var n in Nos) if (!used.Contains(n)) return n; return Nos[Nos.Length - 1]; }
    /// <summary>검수 v2 중요 4: a question's number as the host says it ("1번" → 1; 0 when not one of Nos).</summary>
    public static int NoDigit(string no) { int i = Array.IndexOf(Nos, NoOf(no)); return i < 0 ? 0 : i + 1; }
    /// <summary>Several questions' numbers in a sentence: "1번·2번".</summary>
    public static string NosText(IEnumerable<AreaAsk> asks) { var l = new List<string>(); if (asks != null) foreach (var a in asks) l.Add(a.No); return string.Join("·", l); }

    // ------------------------------------------------------------------ 9.1 Pick

    /// <summary>
    /// The strange places of a judgement (9.1, every order, before the limits): v = the verdict (null: the stand-in — none asked,
    /// 차례 7); range = the range used (pins laid); prev = the record before this judgement (차례 6: only an llm / host one of the
    /// same base point, 검수 L4).
    /// </summary>
    public static List<AskPick> Strange(AreaMap m, AreaVerdict v, AreaRange range, AreaRecord prev, AreaPins pins = null)
    {
        var l = new List<AskPick>();
        if (m == null || v == null || !v.Ok) return l;
        var seen = new HashSet<int>();
        // C2 검수 M2: a zone the host pinned (more than half of its tiles added or dropped) is decided — never asked
        var pinT = pins == null || pins.Empty ? null : AreaTileRuns.Tiles(pins.Add); var pinD = pins == null || pins.Empty ? null : AreaTileRuns.Tiles(pins.Drop);
        bool Pinned(AreaZone z) { if (pinT == null) return false; int a = 0, d = 0; foreach (var t in z.tiles) { if (pinT.Contains(t)) a++; if (pinD.Contains(t)) d++; } return 2 * a > z.OwnArea || 2 * d > z.OwnArea; }
        void Z(int order, string why, AreaZone z) { if (z != null && !Pinned(z) && seen.Add(z.index)) l.Add(new AskPick { Order = order, Why = why, Zone = z, X0 = z.x0, Y0 = z.y0, X1 = z.x1, Y1 = z.y1, N = z.Area }); }
        // 0 (기지범위 v2 4장, 사용자 결정 2026-11-26 "끝없이 넓어서 이번같은 일이 생기면 호스트에게 오류 메세지를 알려"): a chosen zone with no
        // end seen (the last window's edge, or tiles not seen yet) — the host told first ('기지 범위 오류:'); the range stays as chosen
        foreach (var e in v.Endless)
            if (m.ById.TryGetValue(e.id, out var z) && !Pinned(z) && seen.Add(z.index))
                l.Add(new AskPick { Order = 0, Why = "endless", Zone = z, Kind = e.kind, R = m.Input.Radius, X0 = z.x0, Y0 = z.y0, X1 = z.x1, Y1 = z.y1, N = z.Area });
        // 1: a wide zone chosen (in the range with a warning, S1). 기지범위 v2: the base point's zone too (it is no longer put back — a
        // '빼' takes it out)
        foreach (var id in v.Wide) if (m.ById.TryGetValue(id, out var z)) Z(1, "wide", z);
        // 2: a zone of a person's trace a door joins to a chosen zone, left out of base and unsure (기지범위 v2: the chosen zones' doors —
        // the base point's zone stand-in is gone); not a wide one, not one at the window's edge; no chosen zone: none
        var chosenIx = new HashSet<int>(); foreach (var id in v.Base) if (m.ById.TryGetValue(id, out var cz)) chosenIx.Add(cz.index);
        foreach (int ci in chosenIx)
            foreach (int zi in m.Zones[ci].byDoor)
            {
                var z = m.Zones[zi];
                if (z.id == "*" || chosenIx.Contains(zi) || v.Unsure.Contains(z.id) || !z.HumanNoRail || z.Wide || z.edge) continue;
                Z(2, "dropped", z);
            }
        // 3: an unsure zone worth asking (a strong trace, or more than 30 tiles of a person's trace; not wide; near the base)
        foreach (var id in v.Unsure)
            if (m.ById.TryGetValue(id, out var z) && (z.Strong || z.HumanNoRail && z.Area > HumanBig) && !z.Wide && z.baseDist <= AskNear) Z(3, "unsure", z);
        // 6: much changed against the judge's / the host's record of this base point
        // 가상 벽 검수 사소 8: not against a record of an older map or prompt (the code changed, not the world: the first judgement after it)
        if (prev != null && range != null && (prev.Source == "llm" || prev.Source == "host") && prev.X == m.Input.baseX && prev.Y == m.Input.baseY
            && prev.MapVer >= m.Ver && prev.PromptRev >= AIBaseAreaMap.PromptRev)
        {
            var before = prev.InsideTiles();
            int gone = 0; foreach (var t in before) if (!range.Inside.Contains(t)) gone++;
            if (before.Count > 0 && (gone > DropShare * before.Count || range.Inside.Count > GrowTimes * before.Count))
            {
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
                foreach (var t in range.Inside) { x0 = Math.Min(x0, t.x); y0 = Math.Min(y0, t.y); x1 = Math.Max(x1, t.x); y1 = Math.Max(y1, t.y); }
                if (range.Inside.Count > 0) l.Add(new AskPick { Order = 6, Why = "changed", X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, N = range.Inside.Count, Prev = before.Count });
            }
        }
        l.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : (a.Zone?.baseDist ?? 0).CompareTo(b.Zone?.baseDist ?? 0));
        return l;
    }

    /// <summary>
    /// What to ask now (9.1 · 9.2): none while a question of this record is open (one set at a time) — 기지범위 v2 (4장, HEAD 결정): but an
    /// endless one (order 0) goes past an open set, within the two at a time; a place asked twice, or settled (resolved / answered), not
    /// again; two at most, the earlier orders first.
    /// </summary>
    public static List<AskPick> Pick(AreaMap m, AreaVerdict v, AreaRange range, AreaRecord prev, IList<AreaAsk> history, AreaPins pins = null, long nowUnix = 0, bool hostAnswered = false)
    {
        var l = new List<AskPick>();
        int open = 0; if (history != null) foreach (var a in history) if (a.Open) open++;
        foreach (var p in Strange(m, v, range, prev, pins))
        {
            if (open + l.Count >= AtOnce) break;   // 검수 v2 사소 4: no pick past the two at a time (Open would open none of it)
            if (open > 0 && p.Why != "endless") continue;
            // bu02 결함 2 (2026-11-27): a judgement the host's answer (넣어 · 빼) drove changed the range on purpose — 'the range changed
            // much' is not asked about it (a '빼' that turned an endless cave into the disk asked "크게 바뀜, 넣어/빼?" right after "고쳤어")
            if (hostAnswered && p.Why == "changed") continue;
            // 검수 v2 사소 3: an 'unseen' endless question (its key the cave's box and size, which change with the mask) asked within the
            // hour is not asked again under a new key (nowUnix 0: no limit — the old callers)
            if (p.Why == "endless" && p.Kind == "unseen" && nowUnix > 0 && UnseenAskedWithin(history, nowUnix, UnseenGapSec)) continue;
            var a = Find(history, p);
            if (a != null && (a.Open || a.Times >= TimesMax || a.State == StResolved || a.State == StAnswered)) continue;
            l.Add(p);
            if (open + l.Count >= AtOnce) break;
        }
        return l;
    }
    static bool UnseenAskedWithin(IList<AreaAsk> asks, long now, long sec)
    {
        if (asks != null) foreach (var a in asks) if (a.Why == "endless" && a.Kind == "unseen" && a.Unix > 0 && now - a.Unix < sec) return true;
        return false;
    }
    static AreaAsk Find(IList<AreaAsk> asks, AskPick p)
    {
        // C2 검수 M2: the same place by its box and size alone (설계 8.2 key), whatever the kind it was asked as — the times and the
        // settled states hold across kinds (asked unsure, answered, then judged out: not asked again as dropped). Only "the range
        // changed" (no place) is its own.
        if (asks != null) foreach (var a in asks) if ((a.Why == "changed") == (p.Why == "changed") && a.Same(p.X0, p.Y0, p.X1, p.Y1, p.N)) return a;
        return null;
    }

    // ------------------------------------------------------------------ 9.2 Place

    /// <summary>9.2 AskNames: the common ids of the S2 dumps in Korean (not in it: the kind's word).</summary>
    public static readonly Dictionary<string, string> AskNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "Bed", "침대" }, { "InventoryChest", "상자" }, { "OctarineChest", "상자" }, { "Chest", "상자" },
        { "WoodenWorkBench", "작업대" }, { "Furnace", "화로" }, { "TableSaw", "톱 작업대" }, { "SalvageAndRepairStation", "수리 작업대" },
        { "AlchemyTable", "연금술 탁자" }, { "CartographyTable", "지도 탁자" }, { "GlassWorkbench", "유리 작업대" }, { "JewelryWorkBench", "보석 작업대" },
        { "ElectronicsTable", "전자 작업대" }, { "AutomationTable", "자동화 작업대" }, { "FishingWorkBench", "낚시 작업대" }, { "CattleWorkbench", "가축 작업대" },
        { "KeyCraftingTable", "열쇠 작업대" }, { "BoatWorkbench", "배 작업대" }, { "MusicWorkbench", "악기 작업대" }, { "SolariteAnvil", "모루" },
        { "CookingPot", "요리솥" }, { "Sprinkler", "스프링클러" }, { "EggIncubator", "알 부화기" }, { "ElectricityGenerator", "발전기" },
        { "FuryForge", "대장간" }, { "UpgradeForge", "강화 대장간" }, { "RailwayForge", "레일 대장간" }, { "SmelterKiln", "제련로" }, { "GlassSmelter", "유리 제련로" },
        { "Carpenter", "목공대" }, { "LoomSpinningWheel", "물레" }, { "Calendar", "달력" }, { "WashBasin", "세면대" }, { "Pedestal", "받침대" }, { "Torch", "횃불" },
    };
    static string KindWord(string kind) => kind == "chest" ? "상자" : kind == "station" ? "작업대류" : kind == "bed" ? "침대" : kind == "pot" ? "요리솥" : kind == "light" ? "횃불" : "놓은 물건";
    static string Name(AreaObject o) => AskNames.TryGetValue(o.id ?? "", out var n) ? n : KindWord(o.kind);
    static bool Pot(AreaObject o) => (o.id ?? "").IndexOf("Pot", StringComparison.Ordinal) >= 0 && o.kind == "plant";   // a flower pot; any other plant: a field's crop

    /// <summary>The words of a zone (9.2): the reference, the direction, the distance, what stands out, the size, the shape.</summary>
    public sealed class PlaceWords
    {
        public string Ref = "", Dir = "", Dist = "", Size = "", Shape = "", Lead = "";
        public bool At;   // D1 F2: the zone the base point stands in — 기지범위 v2: "스캔을 시작한 곳" (not 'the base': it may not be chosen)
        public readonly List<string> Marks = new List<string>();
        public string Text
        {
            get
            {
                string where = At ? "스캔을 시작한 곳" : Dist == "" ? $"{Ref} 바로 옆" : $"{Ref}에서 {Dir}으로 {Dist}";
                string what = Marks.Count == 0 ? "빈 " : string.Join("·", Marks) + " 있는 ";
                return $"{where}, {what}{(Size != "" ? Size + " " : "")}{Shape}";
            }
        }
        public string Short => At ? $"스캔 시작한 {(Lead != "" ? Lead + " " : "")}{Shape}" : $"{Ref} {(Dir == "" ? "옆" : Dir)} {(Lead != "" ? Lead + " " : "")}{Shape}";
    }

    public static PlaceWords Words(AreaMap m, AreaZone z)
    {
        var a = m.Input; var w = new PlaceWords();
        w.Ref = a.hasCore && a.coreX == a.baseX && a.coreY == a.baseY ? "코어" : "기지";
        double cx, cy;
        if (z.hasBase || z.Area > BigTiles)
        {
            // D1 F2 (HEAD 결정 2026-11-17): the base point's zone or a big one (more than 400 tiles) — from the base point to the
            // nearest tile of it, not to its middle (a 10000-tile cave round the base is not "35 tiles south-east")
            long best = long.MaxValue; cx = cy = 0;
            foreach (var t in z.tiles) { long dx = t.x - a.baseX, dy = t.y - a.baseY, dd = dx * dx + dy * dy; if (dd < best) { best = dd; cx = dx; cy = dy; } }
            w.At = z.hasBase;
        }
        else
        {
            cx = 0; cy = 0; foreach (var t in z.tiles) { cx += t.x; cy += t.y; }
            cx = cx / Math.Max(1, z.Area) - a.baseX; cy = cy / Math.Max(1, z.Area) - a.baseY;
        }
        double d = w.At ? 0 : Math.Sqrt(cx * cx + cy * cy);
        // the direction always (a cue: "동쪽 침실"), the distance only past 8 tiles (within: "바로 옆")
        if (d > 0.5) w.Dir = Dir8(cx, cy);
        if (d > 8) w.Dist = AreaTileRuns.I(Math.Max(5, (int)(Math.Round(d / 5.0) * 5))) + "칸쯤";
        w.Size = z.Area < 30 ? "작은" : z.Area > BigTiles ? "큰" : "";
        // what stands out: bed > chest > a named station > the field · a pot > a named placeable > a torch (alone) > ruins > floor
        var objs = new List<AreaObject>();
        foreach (var o in a.objects)
        {
            foreach (var t in o.tiles) { var oz = m.ZoneAt(t.x, t.y); if (oz == z) { objs.Add(o); break; } }
        }
        int Count(Func<AreaObject, bool> f) { int c = 0; foreach (var o in objs) if (!o.scene && f(o)) c++; return c; }
        string Most(Func<AreaObject, bool> f)
        {
            var c = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var o in objs) if (!o.scene && f(o)) { string n = Name(o); c[n] = c.TryGetValue(n, out int v) ? v + 1 : 1; }
            string best = null; int bv = 0; foreach (var kv in c) if (kv.Value > bv || kv.Value == bv && string.CompareOrdinal(kv.Key, best) < 0) { best = kv.Key; bv = kv.Value; }
            return best;
        }
        string N(string word, int n, string unit = "개") => n > 1 ? $"{word} {n}{unit}" : word;
        var marks = new List<(string mark, string lead)>();
        int beds = Count(o => o.kind == "bed"); if (beds > 0) marks.Add((N("침대", beds), "침대"));
        int chests = Count(o => o.kind == "chest"); if (chests > 0) marks.Add((N("상자", chests), "상자"));
        string st = Most(o => o.kind == "station" && AskNames.ContainsKey(o.id ?? "")); if (st != null) marks.Add((st, st));
        int crops = Count(o => o.kind == "plant" && !Pot(o)); if (crops > 0) marks.Add(($"밭 {crops}칸", "밭"));
        int pots = Count(o => Pot(o)); if (pots > 0) marks.Add((pots > 1 ? $"화분 {pots}개" : "화분", "화분"));
        string pl = Most(o => o.kind == "placeable" && AskNames.ContainsKey(o.id ?? "")); if (pl != null) marks.Add((pl, pl));
        int torches = Count(o => o.kind == "light"); if (torches > 0 && marks.Count == 0) marks.Add((N("횃불", torches), "횃불"));
        if (z.SceneObjects > 0) marks.Add(("유적 물건", "유적"));
        if (z.FloorNoRail > 0) marks.Add(($"깐 바닥 {z.FloorNoRail}칸", "바닥"));
        for (int i = 0; i < marks.Count && i < 2; i++) w.Marks.Add(marks[i].mark);
        if (marks.Count > 0) w.Lead = marks[0].lead;
        // the shape: a cave (wide, or natural walls only and no trace), a passage (long), a room (closed, made walls, floor or things), a space
        bool natural = z.wallB == 0 && z.wallS == 0 && z.wallF == 0;
        int wdt = z.x1 - z.x0 + 1, hgt = z.y1 - z.y0 + 1;
        if (z.Wide || natural && !z.HumanNoRail) w.Shape = "굴";
        else if (Math.Max(wdt, hgt) > 4 * Math.Min(wdt, hgt)) w.Shape = "통로";
        else if (!z.edge && z.wallB + z.wallF >= z.wallHash && (z.FloorNoRail > 0 || z.Placed > 0)) w.Shape = "방";
        else w.Shape = "공간";
        return w;
    }
    static string Dir8(double dx, double dy)
    {
        double ang = Math.Atan2(dy, dx) * 180 / Math.PI; if (ang < 0) ang += 360;   // 0 = east, 90 = north (y up: the top row is the highest y)
        string[] d = { "동쪽", "북동쪽", "북쪽", "북서쪽", "서쪽", "남서쪽", "남쪽", "남동쪽" };
        return d[(int)Math.Floor((ang + 22.5) / 45) % 8];
    }

    /// <summary>9.2 Place: the zone in a person's words — no coordinates, at most 60 chars (a mark dropped, then the size, if longer).</summary>
    public static string Place(AreaMap m, AreaZone z)
    {
        var w = Words(m, z);
        while (w.Text.Length > 60 && w.Marks.Count > 1) w.Marks.RemoveAt(w.Marks.Count - 1);
        if (w.Text.Length > 60) w.Size = "";
        return w.Text;
    }

    /// <summary>9.3 more: what the place joins (by door, across one wall), its crops and things by name, its doors — for an ask-back.</summary>
    public static string More(AreaMap m, AreaZone z)
    {
        var parts = new List<string>();
        string Nb(int zi) { var o = m.Zones[zi]; return o.hasCore ? "코어 있는 곳" : o.hasBase ? "스캔 시작 구역" : Words(m, o).Short.Substring(Words(m, o).Ref.Length + 1); }
        if (z.byDoor.Count > 0) { var l = new List<string>(); foreach (int zi in z.byDoor) { l.Add(Nb(zi)); if (l.Count == 2) break; } parts.Add($"문으로 {string.Join("·", l)}과 이어짐"); }
        else parts.Add("문 없음");
        if (z.byWall.Count > 0) { var l = new List<string>(); foreach (int zi in z.byWall) { l.Add(Nb(zi)); if (l.Count == 2) break; } parts.Add($"벽 하나 너머 {string.Join("·", l)}"); }
        var c = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var o in m.Input.objects)
        {
            if (o.scene || !AIBaseAreaMap.HumanKinds.Contains(o.kind)) continue;
            bool inZ = false; foreach (var t in o.tiles) if (m.ZoneAt(t.x, t.y) == z) { inZ = true; break; }
            if (!inZ) continue;
            string n = o.kind == "plant" ? Regex.Replace(o.id ?? "", "(Plant|Seed)$", "") : Name(o);
            c[n] = c.TryGetValue(n, out int v) ? v + 1 : 1;
        }
        var cl = new List<KeyValuePair<string, int>>(c); cl.Sort((p, q) => p.Value != q.Value ? q.Value.CompareTo(p.Value) : string.CompareOrdinal(p.Key, q.Key));
        if (cl.Count > 0) { var l = new List<string>(); for (int i = 0; i < cl.Count && i < 3; i++) l.Add($"{cl[i].Key} {cl[i].Value}"); parts.Add(string.Join(" · ", l)); }
        parts.Add(z.wallB + z.wallF > 0 ? $"만든 벽 {z.wallB + z.wallF}" : $"자연 벽 {z.wallHash}");
        string s = string.Join(", ", parts);
        return s.Length <= NoteChars ? s : s.Substring(0, NoteChars - 1) + "…";
    }

    // the words of a place that point at it (9.3 (나)): its lead and shape ("밭 공간", "밭공간", "밭 자리"), and with the direction
    // ("북쪽 밭", "동쪽 침실": a bed's room is a 침실, a chest's a 창고). Classify takes none of them followed by 에 · 으로 · 로 (a place
    // to work at, not the question: C2 검수 M1)
    static readonly Dictionary<string, string> LeadAlso = new Dictionary<string, string>(StringComparer.Ordinal) { { "침대", "침실" }, { "상자", "창고" } };
    static List<string> Cues(PlaceWords w)
    {
        var l = new List<string>();
        if (w.Lead == "") return l;
        l.Add($"{w.Lead} {w.Shape}"); l.Add($"{w.Lead}{w.Shape}"); l.Add($"{w.Lead} 자리");
        if (w.Dir != "")
        {
            l.Add($"{w.Dir} {w.Lead}");
            if (LeadAlso.TryGetValue(w.Lead, out var also)) l.Add($"{w.Dir} {also}");
        }
        return l;
    }

    /// <summary>
    /// Opens the questions of picks on the record (one set): their words, cues, numbers ①②, Times + 1, the member who asks. Two places
    /// said the same are told apart by '(더 북쪽)' …, and when still the same by an x range (9.2). Returns the questions opened.
    /// </summary>
    public static List<AreaAsk> Open(AreaRecord rec, AreaMap m, IList<AskPick> picks, string member, long unix)
    {
        var opened = new List<AreaAsk>();
        if (rec == null || picks == null) return opened;
        int was = 0; foreach (var q in rec.Asks) if (q.Open) was++;
        // 기지범위 v2 검수 중요 3: a new question takes the smallest number no open one has (① answered, ② open → the new one is ①,
        // never a second ②: Classify's ByNo finds the first)
        var used = new HashSet<string>(StringComparer.Ordinal); foreach (var q in rec.Asks) if (q.Open && !string.IsNullOrEmpty(q.No)) used.Add(NoOf(q.No));
        for (int i = 0; i < picks.Count && was + i < AtOnce; i++)
        {
            var p = picks[i];
            var a = Find(rec.Asks, p);
            if (a == null) { a = new AreaAsk(); rec.Asks.Add(a); }
            a.Why = p.Why;   // C2 2차 낮음: asked again as another kind — its rules (Settle) are the new kind's
            a.Key = p.Key; a.X0 = p.X0; a.Y0 = p.Y0; a.X1 = p.X1; a.Y1 = p.Y1; a.N = p.N;
            a.Cue.Clear();
            if (p.Zone != null)
            {
                var w = Words(m, p.Zone);
                a.Place = Place(m, p.Zone); a.Short = w.Short; a.More = More(m, p.Zone); a.Cue.AddRange(Cues(w));
            }
            else
            {
                a.Place = $"기지 범위가 크게 바뀜(앞 {p.Prev}칸 → 지금 {p.N}칸)"; a.Short = "기지 범위"; a.More = ""; a.Cue.Add("기지 범위");   // C2 검수 M1: only with a verdict right after it (Classify)
            }
            a.Kind = p.Kind; a.R = p.R;
            if (a.Open) used.Remove(NoOf(a.No));   // asked again while open (tests): its own number is free for it
            a.No = FreeNo(used); used.Add(a.No); a.State = StOpen; a.By = member ?? ""; a.Unix = unix; a.Times++; a.Rejudges = 0; a.Heard = false;
            a.Took = "";   // D1 하1: asked again — an answer to the question before is not this one's (Fixed reads it)
            opened.Add(a);
        }
        // C2 검수 L2: a base keeps AsksKept entries at most — the oldest closed ones go first (an open one never)
        while (rec.Asks.Count > AsksKept) { int old = -1; for (int k = 0; k < rec.Asks.Count; k++) if (!rec.Asks[k].Open && (old < 0 || rec.Asks[k].Unix < rec.Asks[old].Unix)) old = k; if (old < 0) break; rec.Asks.RemoveAt(old); }
        if (opened.Count == 2 && opened[0].Place == opened[1].Place)
        {
            var (p, q) = (opened[0], opened[1]);
            double py = (p.Y0 + p.Y1) / 2.0, qy = (q.Y0 + q.Y1) / 2.0, px = (p.X0 + p.X1) / 2.0, qx = (q.X0 + q.X1) / 2.0;
            if (py != qy) { p.Place += py > qy ? " (더 북쪽)" : " (더 남쪽)"; q.Place += py > qy ? " (더 남쪽)" : " (더 북쪽)"; }
            else if (px != qx) { p.Place += px > qx ? " (더 동쪽)" : " (더 서쪽)"; q.Place += px > qx ? " (더 서쪽)" : " (더 동쪽)"; }
            else { p.Place += $" (x {AreaTileRuns.I(p.X0)}~{AreaTileRuns.I(p.X1)} 근처)"; q.Place += $" (x {AreaTileRuns.I(q.X0)}~{AreaTileRuns.I(q.X1)} 근처)"; }
        }
        return opened;
    }

    /// <summary>
    /// 9.2: the chat lines of the questions opened (each at most 80 chars). C2 2차 (HEAD 결정): the last line shows how to answer —
    /// by number ("답: @멤버 1번 2번 다 넣어 / 2번 빼 (어디인지 물으려면 @멤버 1번 어디?)", C2 3차), so that the host's answers come as Classify reads them best.
    /// </summary>
    public static List<string> Lines(IList<AreaAsk> asks, string member, string chooser = null)
    {
        // 검수 v2 사소 2: the member whose answer chose the place (the judgement's — claude, gpt or gemini), not always 'Claude'
        string by = ChooserName(chooser);
        var l = new List<string>();
        if (asks == null || asks.Count == 0) return l;
        // 기지범위 v2 (4장, 사용자 결정 D3 '오류 메세지'): an endless one in its own lines first — what was seen, then what is done meanwhile
        var rest = new List<AreaAsk>();
        foreach (var a in asks)
        {
            if (a.Why != "endless") { rest.Add(a); continue; }
            string place = string.IsNullOrEmpty(a.Short) ? a.Place : a.Short;
            // 지도 판 3: endless = the person's traces go on past the last window (the enclosure could not close the range)
            l.AddRange(Split(a.Kind == "unseen"
                ? $"기지 범위 오류: {a.No} 아직 다 못 봤지만 {by}가 고른 '{place}'의 사람 흔적이 {a.N}칸 넘게 이어져."
                : $"기지 범위 오류: {a.No} 사람 흔적이 기지점에서 {(a.R > 0 ? a.R : AIBaseAreaMap.AreaMaxR)}칸 넘게 이어져 {by}가 고른 '{place}'({a.N}칸)의 범위를 닫지 못했어."));
            l.Add(EndlessThen(a.No, member));
        }
        if (rest.Count > 0)
        {
            string head = "기지 범위에 넣을지 모르는 곳이 있어.";
            var items = new List<string>(); foreach (var a in rest) items.Add($"{a.No} {a.Place}");
            string cur = head;
            foreach (var it in items) { if (cur.Length + 1 + it.Length <= LineChars) cur += " " + it; else { l.Add(cur); cur = it; } }
            l.Add(cur);
        }
        var tails = AnswerHow(asks, member);   // 검수 v2 중요 4: the example by the opened questions' own numbers
        l.AddRange(tails);
        for (int i = 0; i < l.Count; i++) if (l[i].Length > LineChars) l[i] = l[i].Substring(0, LineChars);
        return l;
    }
    /// <summary>What is done meanwhile with an endless question, and the answer in the form Classify reads (its number, its member).</summary>
    public static string EndlessThen(string no, string member) => $"지금은 그대로 기지로 쳐. 빼려면 '@{member} {no} 빼', 벽을 막았으면 '/ai base 범위 다시'.";
    /// <summary>The answer's example (one line when it fits in 80 chars, else the ask-back part on a line of its own).</summary>
    /// <summary>검수 v2 중요 4: the example by the questions' numbers — an endless ② opened past an open ① says "2번 빼", not "1번".</summary>
    public static List<string> AnswerHow(IList<AreaAsk> asks, string member)
    {
        if (asks == null || asks.Count == 0) return AnswerHow(1, member);
        int a = NoDigit(asks[0].No), b = asks.Count > 1 ? NoDigit(asks[1].No) : 0;
        if (a <= 0) return AnswerHow(asks.Count, member);
        string say = b > 0 ? $"답: @{member} {a}번 {b}번 다 넣어 / {b}번 빼" : $"답: @{member} {a}번 넣어 / {a}번 빼";
        string back = $"(어디인지 물으려면 @{member} {a}번 어디?)";
        return say.Length + 1 + back.Length <= LineChars ? new List<string> { say + " " + back } : new List<string> { say, back };
    }
    /// <summary>검수 v2 사소 2: a judging member's id as said in chat (claude → Claude …; none: "AI").</summary>
    public static string ChooserName(string id)
    {
        switch ((id ?? "").Trim().ToLowerInvariant())
        {
            case "": return "AI";
            case "claude": return "Claude";
            case "gpt": return "GPT";
            case "gemini": return "Gemini";
            case "grok": return "Grok";
            default: return id.Trim();
        }
    }
    public static List<string> AnswerHow(int count, string member)
    {
        string say = count > 1 ? $"답: @{member} 1번 2번 다 넣어 / 2번 빼" : $"답: @{member} 1번 넣어 / 1번 빼";
        string back = $"(어디인지 물으려면 @{member} 1번 어디?)";
        return say.Length + 1 + back.Length <= LineChars ? new List<string> { say + " " + back } : new List<string> { say, back };
    }

    // ------------------------------------------------------------------ 9.3 Classify

    // 9.3 낱말표 (Core 상수; the sentences of 9.3 and of the reviews are the test data)
    public static readonly string[] AnswerWords = { "넣", "빼", "기지야", "기지 맞", "기지 아니", "맞아", "아니", "아냐", "필요 없", "내 거", "내 방", "창고야", "밭이야", "그대로" };
    public static readonly string[] QuestionWords = { "어디", "어느 쪽", "어느", "무슨 곳", "어떤 곳", "모르겠", "몰라" };
    public static readonly string[] ThereWords = { "그곳", "거기", "그 방" };
    // C2 2차 (HEAD 결정): the pointing word must be followed right away by a verdict / question word (a particle between allowed)
    // C2 4차 낮음: 맞 · 아니 only as the word's end ("맞아", "아니야"; not "맞은편", "아니고 서쪽 …")
    const string Right = @"맞(아|아요|음|지|죠|네|다)?(?![가-힣])";
    const string Wrong = @"아니(야|요|에요|다|지|오)?(?![가-힣])";
    const string Verdict = @"(넣|빼|기지|" + Right + "|" + Wrong + @"|아냐|필요 없|내 거|내 방|창고야|밭이야|그대로)";
    const string Question = @"(어디|어느|무슨 곳|어떤 곳|모르|몰라)";
    const string Particle = @"(이야|은|는|이|가|을|를|도|만)(?![가-힣])";
    static readonly string Then = $@"(?=\s*({Particle})?\s*({Verdict}|{Question}))";
    // a number: ①…⑩, N번, 첫째 · 첫 번째 · 둘째 · 두 번째; a list of them joined by a comma, a space, 와 · 과 · 랑 · 이랑 · 하고
    const string Num = @"(?:[①-⑩]|(?<!\d)\d{1,2}\s*번(?!째)|첫\s*번째|첫째|두\s*번째|둘째)";
    // C2 3차 P2: ①② written together, and a bare number before a list ending in 번 ("1, 2번", "1,2번", "1이랑 2번")
    const string Join = @"(?:\s*,\s*|\s*(?:와|과|이랑|랑|하고)\s*|\s+|(?<=[①-⑩])(?=[①-⑩]))";
    const string Bare = @"(?:(?<![\d가-힣])\d{1,2}(?=(?:\s*(?:,|와|과|이랑|랑|하고)\s*\d{1,2})+\s*번))";
    static readonly Regex NumList = new Regex($@"(?:{Bare}|{Num})(?:{Join}(?:{Bare}|{Num}))*(?=\s*({Particle})?\s*(?:(둘\s*다|다|모두|전부)\s*)?({Verdict}|{Question}))");
    static readonly Regex NumOne = new Regex(@"[①-⑩]|(?<!\d)(\d{1,2})(?:\s*번)?|첫\s*번째|첫째|두\s*번째|둘째");
    // 다 · 모두 · 전부 · 둘 다 as the line's first word, then right away 기지야 · 맞(아) · 아니(야) · 아냐 · 그대로 only: every open question.
    // C2 3차 P1 (HEAD 결정): not with 넣 · 빼 (a store order: "다 넣어 줘", "전부 빼") nor a question word ("다 어디 갔어?")
    static readonly Regex All = new Regex(@"^\s*(둘\s*다|다|모두|전부)\s*(은|는|이|가|도)?\s*(기지야|기지 " + Right + "|" + Right + "|" + Wrong + @"|아냐|그대로)");
    // 'the range changed' only by '기지 범위' with a verdict right after it ("기지 범위 맞아 · 아니야 · 그대로")
    const string RangeSaid = @"기지 범위\s*(은|는|가|이)?\s*(" + Right + "|" + Wrong + @"|아냐|그대로)";

    /// <summary>
    /// 9.3 (재검수 N1, C2 2차 HEAD 결정): a host's @line while questions are open. Pointing — the main way is the number:
    /// a number or a list of numbers ("1번, 2번", "1번 2번", "1번이랑 2번"), or '다 · 모두 · 전부' first in the line, followed
    /// (after the list, a particle allowed) right away by a verdict or a question word; when one question alone is open,
    /// '거기 · 그곳 · 그 방' followed by one; a word of a place (its cue, "동쪽 창고") followed right away by a particle
    /// (은 · 는 · 도 · 이 · 가) or a verdict / question word; 'the range changed' by '기지 범위 맞아 · 아니야 · 그대로'.
    /// Then an ask-back when a question word is in the line, else an answer; nothing pointed at: 'other' (the line goes on as now).
    /// </summary>
    public static AskHeard Classify(string text, IList<AreaAsk> open)
    {
        var h = new AskHeard();
        var asks = new List<AreaAsk>(); if (open != null) foreach (var a in open) if (a.Open) asks.Add(a);
        if (asks.Count == 0 || string.IsNullOrWhiteSpace(text)) return h;
        string t = Regex.Replace(text, @"@\S+", " ").Trim();
        void Ref(AreaAsk a) { if (a != null && !h.Refs.Contains(a)) h.Refs.Add(a); }
        AreaAsk ByNo(int n) => n >= 1 && n <= Nos.Length ? asks.Find(a => NoOf(a.No) == Nos[n - 1]) : null;
        foreach (Match list in NumList.Matches(t))
            foreach (Match one in NumOne.Matches(list.Value))
            {
                string s = one.Value; int n;
                if (s.Length == 1 && s[0] >= '①' && s[0] <= '⑩') n = s[0] - '①' + 1;
                else if (one.Groups[1].Success) n = int.Parse(one.Groups[1].Value, CultureInfo.InvariantCulture);
                else n = s.StartsWith("첫", StringComparison.Ordinal) ? 1 : 2;
                Ref(ByNo(n));
            }
        if (All.IsMatch(t) && !t.EndsWith("?", StringComparison.Ordinal)) foreach (var a in asks) Ref(a);   // C2 4차 낮음: "모두 기지야?" asks where they are
        foreach (var a in asks)
        {
            if (a.Why == "changed") { if (Regex.IsMatch(t, RangeSaid)) Ref(a); continue; }
            foreach (var c in a.Cue)
                if (c.Length >= 2 && Regex.IsMatch(t, Regex.Escape(c) + $@"(?=\s*((은|는|도|이|가)(?![가-힣]))?\s*({Verdict}|{Question}))"   /* C2 3차 P1: a verdict right after (a particle between) */)) { Ref(a); break; }
        }
        if (asks.Count == 1) foreach (var w in ThereWords) if (Regex.IsMatch(t, Regex.Escape(w) + Then)) Ref(asks[0]);
        bool Any(string[] words) { foreach (var w in words) if (t.Contains(w)) return true; return false; }
        // a bare answer ("빼", "그대로 둬", "넣어", "아니야": answer words only, no number, no place): the one open question it makes
        // sense for; more than one → Unsure (the mod asks for the number). Not a store order ("다 넣어 줘") nor a question
        if (h.Refs.Count == 0 && BareAnswer(t) && Any(AnswerWords) && !Any(QuestionWords))
        {
            var fits = asks.FindAll(a => Fits(a, t));
            if (asks.Count == 1 && fits.Count == 0) fits.Add(asks[0]);
            if (fits.Count == 1) { Ref(fits[0]); h.Kind = AskHeardKind.Answer; return h; }
            if (fits.Count > 1) { foreach (var a in fits) Ref(a); h.Kind = AskHeardKind.Unsure; return h; }
        }
        if (h.Refs.Count == 0) return h;
        if (Any(QuestionWords)) h.Kind = AskHeardKind.AskBack;
        else if (Any(AnswerWords)) h.Kind = AskHeardKind.Answer;
        else h.Refs.Clear();
        return h;
    }

    // a line of answer words alone: past the verdict words only particles and endings — no place, no '그 · 자리 · 거기' ("그 자리 맞아"
    // points at something), no '다 · 모두 · 전부' ("다 넣어 줘" is a store order)
    static readonly HashSet<string> BareFiller = new HashSet<string>(StringComparer.Ordinal)
    {
        "은", "는", "이", "가", "을", "를", "도", "만", "고", "요", "줘", "주세요", "줄래", "좀", "응", "네", "어", "아", "야", "해", "해줘", "둬", "두", "놔", "놔둬", "둘게", "둘래", "둬줘",
    };
    static bool BareAnswer(string t)
    {
        string s = LeftVerdict.Replace(t ?? "", " ");
        foreach (var w in Regex.Split(s, @"[\s,.!?~·…""'()\[\]]+")) if (w.Length > 0 && !BareFiller.Contains(w)) return false;
        return true;
    }
    // which open question a bare answer makes sense for: endless · wide — take it out or keep it (넣 is 'keep': it is in already);
    // changed — right or wrong (or keep); unsure and the rest — every answer
    static bool Fits(AreaAsk a, string t)
    {
        bool dropKeep = t.Contains("빼") || t.Contains("그대로") || t.Contains("둬") || t.Contains("놔") || t.Contains("넣");
        bool yesNo = Regex.IsMatch(t, Right) || Regex.IsMatch(t, Wrong) || t.Contains("아냐") || t.Contains("기지야") || t.Contains("필요 없") || t.Contains("내 거") || t.Contains("내 방");
        if (a.Why == "endless" || a.Why == "wide") return dropKeep;
        if (a.Why == "changed") return yesNo || t.Contains("그대로");
        return dropKeep || yesNo;
    }

    /// <summary>
    /// A host's @line to member (9.3): only the questions this member opened are looked at; an answer is put in the record's notes
    /// (the questions marked heard: the judgement after it settles them); an ask-back changes nothing. hostX · hostY: where the host
    /// stood when saying it.
    /// </summary>
    public static AskHeard Heard(AreaRecord rec, string member, string text, int hostX, int hostY, long unix)
    {
        var mine = new List<AreaAsk>(); if (rec != null) foreach (var a in rec.Asks) if (a.Open && a.By == member) mine.Add(a);
        var h = Classify(text, mine);
        if (h.Kind != AskHeardKind.Answer) return h;
        h.Note = new AreaNote { Unix = unix, By = "호스트", Text = NoteText(h.Refs, hostX, hostY, text) };
        AddNote(rec, h.Note);
        int says = Says(text);
        // C8 검수 H1: the answer kept past Settle; D1 하1: an answer saying neither or both ("1번 넣고 2번 빼", "1번 그대로 둬") clears
        // an earlier one — Fixed must not tell the host the opposite of the last answer
        foreach (var a in h.Refs) { a.Heard = true; a.Took = says > 0 ? "in" : says < 0 ? "out" : ""; }
        return h;
    }
    /// <summary>Whether an answer to this question may judge again (9.3: two rejudges a question).</summary>
    public static bool CanRejudge(AreaAsk a) => a != null && a.Open && a.Rejudges < RejudgeMax;

    // ------------------------------------------------------------------ notes (9.3, 검수 H1)

    /// <summary>질문 ①(x6~12 y21~25, 코어 북쪽 밭 공간) → 호스트(자리 3,20): "…" — 120 chars at most (the quote cut).</summary>
    public static string NoteText(IList<AreaAsk> refs, int hostX, int hostY, string text)
    {
        var l = new List<string>(); foreach (var a in refs) l.Add($"{a.No}({a.Box}, {a.Short})");
        string head = $"질문 {string.Join(" ", l)} → 호스트(자리 {AreaTileRuns.I(hostX)},{AreaTileRuns.I(hostY)}): ";
        string q = (text ?? "").Trim();
        int room = NoteChars - head.Length - 2;
        if (room < 8) { head = head.Length > NoteChars - 10 ? head.Substring(0, NoteChars - 10) + "…: " : head; room = NoteChars - head.Length - 2; }
        if (q.Length > room) q = q.Substring(0, Math.Max(0, room - 1)) + "…";
        return head + "\"" + q + "\"";
    }
    /// <summary>
    /// The note of a host's line the upper LLM answered with base area_redo: 호스트(자리 x,y)가 {member}에게: "{line}" — 요지: {note},
    /// 120 chars at most (the host's line cut first, then the gist). The tile only when the order had it; no gist: that part left out.
    /// </summary>
    public static string RedoNote(string member, HostOrder from, string note)
    {
        string head = "호스트" + (from != null && from.HasHostTile ? $"(자리 {AreaTileRuns.I(from.HostX)},{AreaTileRuns.I(from.HostY)})" : "")
                      + (string.IsNullOrEmpty(member) ? "" : $"가 {member}에게") + ": ";
        string q = (from?.Text ?? "").Trim(), n = (note ?? "").Trim();
        string tail = n == "" ? "" : (q == "" ? "요지: " : " — 요지: ") + n;
        if (q != "")
        {
            int room = NoteChars - head.Length - tail.Length - 2;
            const int MinQuote = 12;
            if (room < MinQuote) room = Math.Min(q.Length, MinQuote);
            if (q.Length > room) q = q.Substring(0, Math.Max(0, room - 1)) + "…";
            q = "\"" + q + "\"";
        }
        string s = head + q + tail;
        return s.Length <= NoteChars ? s : s.Substring(0, NoteChars - 1) + "…";
    }

    /// <summary>A note kept on the record: the newest NotesKept (20) a base.</summary>
    public static void AddNote(AreaRecord rec, AreaNote n)
    {
        if (rec == null || n == null) return;
        rec.Notes.Add(n);
        while (rec.Notes.Count > NotesKept) rec.Notes.RemoveAt(0);
    }
    /// <summary>The notes put into the judge's text (Brief): the newest 6, each 120 chars at most, 600 in all (the oldest left out first).</summary>
    public static List<string> NotesFor(AreaRecord rec)
    {
        var l = new List<string>();
        if (rec == null) return l;
        for (int i = rec.Notes.Count - 1; i >= 0 && l.Count < NotesSent; i--)
        {
            string s = rec.Notes[i].Text ?? "";
            if (s.Length > NoteChars) s = s.Substring(0, NoteChars - 1) + "…";
            int all = s.Length; foreach (var x in l) all += x.Length;
            if (all > NotesChars) break;
            l.Insert(0, s);
        }
        return l;
    }

    // ------------------------------------------------------------------ closing (9.3)

    /// <summary>
    /// After a judgement of the record's base point: a question answered (heard) is resolved when its place came into the base or
    /// out of base and unsure alike, stays open while still unsure, and is answered (closed, not asked again) after two rejudges; a
    /// question not answered whose place is no longer strange is stale. Returns the questions closed.
    /// </summary>
    /// <summary>bu02 결함 2: an open question of the record the host answered (heard), read before Settle clears it — the judgement is the host's.</summary>
    public static bool HostAnswered(AreaRecord rec)
    {
        if (rec != null) foreach (var a in rec.Asks) if (a.Open && a.Heard) return true;
        return false;
    }

    public static List<AreaAsk> Settle(AreaRecord rec, AreaMap m, AreaVerdict v, AreaRange range, AreaRecord prev)
    {
        var closed = new List<AreaAsk>();
        if (rec == null || m == null || v == null || !v.Ok) return closed;
        var strange = Strange(m, v, range, prev, rec.Pins);
        foreach (var a in rec.Asks)
        {
            if (!a.Open) continue;
            AreaZone z = null;
            foreach (var zz in m.Zones) if (a.Same(zz.x0, zz.y0, zz.x1, zz.y1, zz.Area)) { z = zz; break; }
            if (a.Heard)
            {
                a.Heard = false; a.Rejudges++;
                bool inBase = z != null && v.Base.Contains(z.id), unsure = z != null && v.Unsure.Contains(z.id);
                if (a.Why == "changed" || a.Why == "wide" || a.Why == "endless" || inBase || !unsure) a.State = StResolved;   // 기지범위 v2: endless as wide
                else if (a.Rejudges >= RejudgeMax) a.State = StAnswered;
            }
            else if (!strange.Exists(p => (p.Why == "changed") == (a.Why == "changed") && a.Same(p.X0, p.Y0, p.X1, p.Y1, p.N))) a.State = StStale;
            if (!a.Open) closed.Add(a);
        }
        return closed;
    }
    /// <summary>Closes every open question of the record (T2: base_moved · leaving the world: session_end).</summary>
    public static int Close(AreaRecord rec, string state)
    {
        int n = 0; if (rec != null) foreach (var a in rec.Asks) if (a.Open) { a.State = state; a.Heard = false; n++; }
        return n;
    }
    /// <summary>재검수 N5: the member who asked left the world — its open questions close (session_end); another member asks again later.</summary>
    public static int MemberGone(AreaRecord rec, string member)
    {
        int n = 0; if (rec != null) foreach (var a in rec.Asks) if (a.Open && a.By == member) { a.State = StSessionEnd; a.Heard = false; n++; }
        return n;
    }
    /// <summary>9.3: an open question a day old (real time, unix seconds) closes as stale.</summary>
    public static int Expire(AreaRecord rec, long unixSec)
    {
        int n = 0; if (rec != null) foreach (var a in rec.Asks) if (a.Open && unixSec - a.Unix >= OpenSec) { a.State = StStale; a.Heard = false; n++; }
        return n;
    }

    // ------------------------------------------------------------------ what the mod says itself (재검수 N2)

    /// <summary>The line said at once on an answer: "①은 빼라는 말 받았어. 기지 범위 다시 정할게".</summary>
    /// <summary>What an answer line says (Received's words): 1 put in (넣 · 기지야 · 맞아 …), -1 taken out (빼 · 아니 · 아냐 · 필요 없), 0 neither or both.</summary>
    public static int Says(string text)
    {
        string t = Regex.Replace(text ?? "", @"@\S+", " ");
        bool drop = t.Contains("빼") || t.Contains("아니") || t.Contains("아냐") || t.Contains("필요 없");
        bool add = t.Contains("넣") || t.Contains("기지야") || t.Contains("기지 맞") || t.Contains("맞아") || t.Contains("내 거") || t.Contains("내 방") || t.Contains("창고야") || t.Contains("밭이야");
        return drop == add ? 0 : add ? 1 : -1;
    }
    public static string Received(AskHeard h, string text, bool rejudge = true)
    {
        var nos = new List<string>(); foreach (var a in h.Refs) nos.Add(a.No);
        int says = Says(text);
        string verb = nos.Count == 1 && says != 0 ? (says < 0 ? "빼라는" : "넣으라는") + " 말" : "답";
        // C6 검수 낮음 1: no rejudge left for it (two a question) — not "다시 정할게"
        return Cut($"{string.Join("·", nos)}{(nos.Count == 1 && verb != "답" ? "은" : "")} {verb} 받았어. {(rejudge ? "기지 범위 다시 정할게" : "다음에 기지 범위를 볼 때 같이 볼게")}".Replace("  ", " "));
    }
    /// <summary>
    /// A bare answer that fits more than one question (Unsure): the mod asks which, in the asking member's name — "1번(북쪽 방)이야,
    /// 2번(끝없이 넓은 굴)이야? '@Claude 1번 빼'처럼 번호로 말해 줘." (80 chars a line).
    /// </summary>
    public static List<string> WhichOne(IList<AreaAsk> refs, string member)
    {
        var parts = new List<string>();
        if (refs != null) foreach (var a in refs) parts.Add($"{a.No}({(string.IsNullOrEmpty(a.Short) ? a.Place : a.Short)})이야");
        string ex = refs != null && refs.Count > 0 ? $"'@{member} {refs[0].No} 빼'" : $"'@{member} 1번 빼'";
        return Split($"{string.Join(", ", parts)}? {ex}처럼 번호로 질문한 {member}에게 말해 줘.");
    }
    /// <summary>The mark before a line handed on after Unsure (words past the bare answer): the range is not changed by it.</summary>
    public const string UnsureMark = "[기지 범위 질문의 답으로 보이지만 어느 질문인지 몰라 모드가 번호를 되물었음 — 범위는 바뀌지 않았음. 이 줄의 다른 지시만 따르고, 기지 범위는 '번호로 알려 주면 반영돼'라고만 말할 것]";
    /// <summary>
    /// The mark before a line with open questions that is no answer to them (Other) yet speaks of the base range — so the upper LLM
    /// does not say it was applied; a base order (stop · start · move) goes in the answer's base field, a number is asked only when it
    /// looks like an answer. null: no mark (no question open, no '기지 · 범위' word, or a stop / start word: the base field's own way).
    /// </summary>
    public static string OtherMark(IList<AreaAsk> open, string text)
    {
        var asks = new List<AreaAsk>(); if (open != null) foreach (var a in open) if (a.Open) asks.Add(a);
        string t = Regex.Replace(text ?? "", @"@\S+", " ");
        if (asks.Count == 0 || !(t.Contains("기지") || t.Contains("범위")) || StopWords.IsMatch(t)) return null;
        var l = new List<string>(); foreach (var a in asks) l.Add($"{a.No} {(string.IsNullOrEmpty(a.Short) ? a.Place : a.Short)}");
        return $"[이 말은 기지 범위 질문({string.Join(", ", l)})의 답으로는 읽히지 않았음 — 범위는 그대로. 이 줄이 질문 답이 아닌 다른 기지 지시(인식 멈춤·켜기·기지 옮기기·범위 다시 보기)면 그 지시대로 답의 base 칸으로 처리하고(범위 다시 보기는 area_redo, note에 요지), 질문에 답하려던 것 같을 때만 '1번 빼'처럼 번호로 다시 말해 달라고 할 것]";
    }
    // a stop or start of the recognition ('그만', '멈춰', '꺼' not '꺼내', '다시 켜' …) — such a line goes on as it is (the base field)
    static readonly Regex StopWords = new Regex(@"그만|멈춰|멈춤|멈추|꺼(?!내)|끄|끈다|다시\s*해|다시\s*켜|켜");
    /// <summary>The ask-back said by the mod when the upper LLM cannot (9.3): "①은 코어에서 북쪽으로 25칸쯤이야. …".</summary>
    public static List<string> Explain(AreaAsk a)
    {
        var l = new List<string>();
        if (a == null) return l;
        string p = a.Place ?? ""; string cop = p.EndsWith("통로", StringComparison.Ordinal) ? "야" : "이야";   // 통로야 · 공간이야
        l.Add(Cut($"{a.No}은 {p}{cop}."));
        if (!string.IsNullOrEmpty(a.More)) l.AddRange(Split(a.More));   // D5: up to 120 chars — two lines at a ", ", not cut in a word
        return l;
    }
    static string Cut(string s) => s.Length <= LineChars ? s : s.Substring(0, LineChars);

    // ------------------------------------------------------------------ S4 C6: what goes on to the upper LLM, the result line

    /// <summary>9.3 (검수 M1): the mark put before an answer line handed on to the upper LLM.</summary>
    // C6 검수 M1 (HEAD 결정): only the answer part is the mod's — another order in the same line is still to be followed
    public const string AnswerMark = "[기지 범위 질문의 답 — 답 부분은 모드가 처리함. 이 줄에 다른 지시가 있으면 그것만 따를 것]";
    /// <summary>9.3: the mark before an ask-back line (C6: the places asked about in it — the report's base.area_ask comes in C7).</summary>
    public static string AskBackMark(IList<AreaAsk> refs)
    {
        var l = new List<string>();
        if (refs != null) foreach (var a in refs) l.Add($"{a.No} {a.Place}{(string.IsNullOrEmpty(a.More) ? "" : " · " + a.More)}");
        return $"[기지 범위 질문을 되물음 — 그 장소를 설명해 줘: {string.Join(" / ", l)}]";
    }
    /// <summary>
    /// 9.3 · N2: the host's @line as it goes on to the member's upper LLM — Other: the text itself (the same string, byte for byte);
    /// an answer or an ask-back: the mark, a space and the text when the upper LLM can take it; null when it cannot (the mod said
    /// 'received' / told the place itself, and OnHostSaid would tell the host the line was dropped or waits).
    /// </summary>
    public static string Pass(AskHeard h, string text, bool upperUsable)
    {
        if (h == null || h.Kind == AskHeardKind.Other) return text;
        // C6 검수 M1: an answer with words past it ("1번 빼고 상자 정리해 줘") goes on marked even when the upper LLM cannot take it now
        // (OnHostSaid keeps it for later / tells the host) — only a bare answer is the mod's alone
        if (!upperUsable && !(h.Kind == AskHeardKind.Answer && Leftover(text, h.Refs))) return null;
        return (h.Kind == AskHeardKind.Answer ? AnswerMark : AskBackMark(h.Refs)) + " " + text;
    }

    // C6 검수 M1: what is left of an answer line past the answer itself — the @names, the question numbers, the places' words, the
    // verdict words and the small words round them taken out; a word left (a verb, a thing: "상자 정리해") is another order
    static readonly Regex LeftNum = new Regex(@"[①-⑩]|\d{1,2}\s*번(째)?|\d{1,2}|첫\s*번째|첫째|두\s*번째|둘째");
    static readonly Regex LeftVerdict = new Regex(@"(넣|빼|필요\s*없|기지\s*맞|기지\s*아니|내\s*거|내\s*방|창고야|밭이야|그대로)[가-힣]*|기지(야|예요|이야|임|요|다)?(?![가-힣])|" + Right + "|" + Wrong + @"|아냐");
    static readonly HashSet<string> LeftSmall = new HashSet<string>(StringComparer.Ordinal)
    {
        "은", "는", "이", "가", "을", "를", "도", "만", "와", "과", "랑", "이랑", "하고", "고", "요", "줘", "주세요", "줄래", "좀", "그리고", "다", "모두", "전부", "둘", "둘다",
        "번", "번은", "번도", "번이랑", "그곳", "거기", "그", "방", "자리", "곳", "응", "네", "어", "아", "야", "해", "해줘", "기지", "범위",
        "둬", "두", "놔", "놔둬", "둘게", "둘래", "둬줘",
    };
    public static bool Leftover(string text, IList<AreaAsk> refs)
    {
        string t = Regex.Replace(text ?? "", @"@\S+", " ");
        if (refs != null) foreach (var a in refs) foreach (var c in a.Cue) if (c.Length >= 2) t = t.Replace(c, " ");
        t = LeftNum.Replace(t, " ");
        t = LeftVerdict.Replace(t, " ");
        foreach (var w in Regex.Split(t, @"[\s,.!?~·…""'()\[\]]+"))
            if (w.Length > 0 && !LeftSmall.Contains(w)) return true;
        return false;
    }

    /// <summary>
    /// 9.3 결과 알림: after a judgement, the questions it resolved (an answer came) said — the ones as the host said in one line
    /// "기지 범위를 고쳤어: 북쪽 밭 공간은 넣었어, 서쪽 화분 자리는 뺐어" (in: its zone in the verdict's base; past 80 chars split, Split),
    /// then (D1 하2) each one that did not come out as said in lines of its own — "기지 범위: 기지 북쪽 작은 방은 판단에 남았어" (past 80
    /// chars split) and, whatever the length (사용자 결정 2026-11-19 '늘 나눔'), its bracket in a line apart "(빼려면 거기 서서 /ai base
    /// 범위 여기 빼기)", so its fixing command is never cut; a notice without a bracket is one line. null: none resolved ('the range
    /// changed' ones: kept as it is).
    /// </summary>
    public static List<string> Fixed(IList<AreaAsk> closed, AreaMap m, AreaVerdict v)
    {
        if (closed == null || m == null || v == null) return null;
        var parts = new List<string>(); var odd = new List<string>(); var oddWhy = new List<string>();
        foreach (var a in closed)
        {
            if (a.State != StResolved) continue;
            if (a.Why == "changed") { parts.Add("바뀐 범위는 그대로 뒀어"); continue; }
            AreaZone z = null; foreach (var zz in m.Zones) if (a.Same(zz.x0, zz.y0, zz.x1, zz.y1, zz.Area)) { z = zz; break; }
            bool inBase = z != null && v.Base.Contains(z.id);
            string name = string.IsNullOrEmpty(a.Short) ? a.No : a.Short, topic = name + Topic(name);
            // D1 F3 (HEAD 결정 2026-11-17): '넣었어 / 뺐어' only when the result is what the host said (or the host said neither);
            // else what came of it and why — the base point's zone never goes out (Check)
            // (a notice: its words in odd, its bracket in oddWhy — "" none — said in a line of its own)
            // 기지범위-판정-통일 (2026-11-26, 사용자 결정): a wide zone is no longer the base chest's 20 tiles — every base judgement takes the
            // range as the base design does (AIBaseArea.ShareArea = Covers), so no bracket for it
            if (a.Took == "out" && inBase)
            {
                // 기지범위 v2 (사용자 결정 2026-11-26): the base point's zone goes out as any — no 'cannot' notice for it
                odd.Add($"{topic} 판단에 남았어"); oddWhy.Add("(빼려면 거기 서서 /ai base 범위 여기 빼기)");
            }
            else if (a.Took == "in" && !inBase)
            {
                if (z != null && z.Wide) { odd.Add($"{topic} 넓은 곳이라 판단에서 빠졌어"); oddWhy.Add("(벽을 막은 뒤 다시)"); }
                else { odd.Add($"{topic} 판단에서 빠졌어"); oddWhy.Add("(넣으려면 거기 서서 /ai base 범위 여기 넣기)"); }
            }
            else parts.Add($"{topic} {(inBase ? "넣었어" : "빼 두었어")}");
        }
        if (parts.Count == 0 && odd.Count == 0) return null;
        var l = new List<string>();
        if (parts.Count > 0) l.AddRange(Split("기지 범위를 고쳤어: " + string.Join(", ", parts)));
        for (int i = 0; i < odd.Count; i++)   // D1 하2: a notice in lines of its own; its bracket always a line apart (사용자 결정 2026-11-19)
        {
            l.AddRange(Split("기지 범위: " + odd[i]));
            if (oddWhy[i].Length > 0) l.Add(oddWhy[i]);
        }
        return l;
    }
    /// <summary>D5 (2026-11-17): a text up to 120 chars (More) in lines of 80 at most — split after the last ", " that fits, else at a space.</summary>
    public static List<string> Split(string s)
    {
        var l = new List<string>();
        s = (s ?? "").Trim();
        while (s.Length > LineChars)
        {
            int at = s.LastIndexOf(", ", LineChars - 1, StringComparison.Ordinal);
            int cut = at > 0 ? at + 1 : s.LastIndexOf(' ', LineChars);
            if (cut <= 0) cut = LineChars;
            l.Add(s.Substring(0, cut).TrimEnd());
            s = s.Substring(cut).TrimStart();
        }
        if (s.Length > 0) l.Add(s);
        return l;
    }
    // 은 after a final consonant, 는 after a vowel (a Hangul syllable; anything else: 은)
    static string Topic(string w)
    {
        char c = string.IsNullOrEmpty(w) ? ' ' : w[w.Length - 1];
        return c >= 0xAC00 && c <= 0xD7A3 && (c - 0xAC00) % 28 == 0 ? "는" : "은";
    }
}

/// <summary>
/// S4 C7 (설계 11.1): the upper LLM report's base area fields — "area" (the range in a line: how it was decided, zones and tiles, the
/// host's pins, the dug tiles, a wide zone not answered, the open questions, the watch's open wall) and "area_ask" (the open
/// questions: no · place · more · box; how to use them is in the brief's base.area_ask line). Also the host's '/ai base 범위' line. Unity-free (core-tests BASEAREAGAME).
/// </summary>
public static class AIBaseAreaReport
{
    static string Ago(long sec)
    {
        if (sec < 0) sec = 0;
        if (sec < 3600) return $"{Math.Max(1, sec / 60).ToString(CultureInfo.InvariantCulture)}분";
        if (sec < 48 * 3600) return $"{(sec / 3600).ToString(CultureInfo.InvariantCulture)}시간";
        return $"{(sec / 86400).ToString(CultureInfo.InvariantCulture)}일";
    }
    static string Cut(string s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n - 1) + "…";

    /// <summary>D1 하4: the base point's zone of the record's judged map (the same base point) when it is wide and chosen in an LLM
    /// or fallback range (a host range: the host chose it); else null.</summary>
    public static AreaZone WideBase(AreaRecord rec, AreaMap m)
    {
        if (rec == null || m == null || m.Input == null || rec.Source == "host" || m.Input.baseX != rec.X || m.Input.baseY != rec.Y) return null;
        var bz = m.Base;
        return bz != null && bz.Wide && rec.ZonesChosen.Contains(bz.id) ? bz : null;
    }

    /// <summary>"본 기지 범위: 구역 7개 1245칸, 2시간 전 claude 판단 · 호스트 고정 2곳 · 호스트에게 물음: ① 밭 공간(답 기다림, 답은 범위 판단이 읽음)".
    /// m (D1 하4): the record's judged map, when there is one — the base point's zone wide and chosen (it is never asked, F1) is told:
    /// " · 기지가 넓은 굴 안(10201칸) — 굴 전체가 기지(판단·기지 상자 모두)" (기지범위-판정-통일 2026-11-26: every base judgement takes the range).</summary>
    public static string Area(AreaRecord rec, long nowSec, string wallNote, AreaMap m = null) => rec == null ? "" : AreaText(BaseAreaFact.Of(rec, nowSec, wallNote, m, null));

    /// <summary>The area line from the values read off the record (BaseAreaFact.Of); "" for null.</summary>
    public static string AreaText(BaseAreaFact f)
    {
        if (f == null) return "";
        int zones = f.Zones, tiles = f.Tiles;
        var sb = new StringBuilder("본 기지 범위: ");
        // 기지범위 v2 (5장): an empty record — no zone chosen, the disk of 20
        if (f.IsEmpty && f.Local) sb.Append($"코드가 정함(흔적 없음, 기지점 방이 없거나 넓음) — 기준점 둘레 {AIBaseAreaMap.DiskR}칸({tiles}칸)으로 봐").Append(zones > 0 ? $" + 호스트가 넣은 곳 {zones}개" : "");
        else if (f.IsEmpty) sb.Append(f.Source == "fallback" ? $"고른 곳 없음(LLM 판단 못 함) — 기준점 둘레 {AIBaseAreaMap.DiskR}칸({tiles}칸)으로 봐"
            : $"고른 곳 없음({(string.IsNullOrEmpty(f.Member) ? "LLM" : f.Member)}: \"{Cut(f.Why, 40)}\") — 기준점 둘레 {AIBaseAreaMap.DiskR}칸({tiles}칸)으로 봐")
            .Append(zones > 0 ? $" + 호스트가 넣은 곳 {zones}개" : "");   // 검수 중요 2: a zone the host added lies over the disk
        else if (f.Source == "fallback") sb.Append($"임시 범위(LLM 판단 못 함{(string.IsNullOrEmpty(f.Why) ? "" : ": " + Cut(f.Why, 50))}), 구역 {zones}개 {tiles}칸");
        else if (f.Source == "host") sb.Append($"호스트가 정한 범위, 구역 {zones}개 {tiles}칸");
        else if (f.Local) sb.Append($"코드가 정함(흔적 없음): 기지점이 있는 방 구역 {zones}개 {tiles}칸, {Ago(f.NowSec - f.Unix)} 전");
        else if (f.EmptyCore) sb.Append($"고른 곳 없음({(string.IsNullOrEmpty(f.Member) ? "LLM" : f.Member)}) — 기지점이 있는 방 {tiles}칸으로 봐");
        else sb.Append($"구역 {zones}개 {tiles}칸, {Ago(f.NowSec - f.Unix)} 전 {(string.IsNullOrEmpty(f.Member) ? "LLM" : f.Member)} 판단");
        if (f.PinPlaces > 0) sb.Append($" · 호스트 고정 {f.PinPlaces}곳");
        int dug = f.Dug;
        if (dug > 0) sb.Append($" · 캐서 넓힌 칸 {dug}");
        var open = f.Open;
        foreach (var a in open) if (a.Why == "wide") sb.Append($" · 넓은 구역 포함({a.N}칸, 호스트 답 없음)");
        foreach (var a in open) if (a.Why == "endless") sb.Append($" · 끝없이 넓은 구역 포함({a.N}칸, 호스트 답 없음)");
        if (f.Partial) sb.Append(" · 아직 못 본 칸에 닿음(보이면 다시 판단)");
        if (f.HasWide) sb.Append($" · 기지가 넓은 굴 안({f.WideArea}칸) — 굴 전체가 기지(판단·기지 상자 모두)");
        var asks = new List<string>(open.Count);
        foreach (var a in open) asks.Add(a.No + " " + a.Short);
        if (open.Count > 0) sb.Append($" · 호스트에게 물음: {string.Join(", ", asks)}(답 기다림 — 답은 모드가 번호로 읽음, 네 말로는 범위가 그대로임 — 범위를 다시 보라는 말이면 base area_redo)");
        if (!string.IsNullOrEmpty(f.WallNote)) sb.Append(" · ").Append(f.WallNote);
        return sb.ToString();
    }

    /// <summary>
    /// '/ai base 범위 다시' answered (11.3; D4 2026-11-17): tr = Trigger's, waiting = JudgeFlow.Waiting before it (a judgement already
    /// waits: "이미 판단을 기다리는 중", not "다시 판단할게" again), waitSec = the seconds to the next host judgement (Limited).
    /// </summary>
    public static string Again(JudgeTrig tr, bool waiting, long waitSec)
    {
        if (tr == JudgeTrig.Limited) return $"기지 범위: 방금 다시 판단했음 — {Math.Max(1, waitSec).ToString(CultureInfo.InvariantCulture)}초 뒤 다시";
        if (tr == JudgeTrig.Refused) return "기지 범위: 판단을 받지 못함";
        if (tr == JudgeTrig.Merged && waiting) return "기지 범위: 이미 판단을 기다리는 중 — 그 판단에 합쳤어";
        return "기지 범위: 다시 판단할게(전에 남긴 말도 함께 봐)";
    }

    /// <summary>
    /// The fields put inside the report's "base":{…} — "" without a record (the report as before). notice: what the mod just told the
    /// host of the range and how many seconds ago, while it is open (area_notice); null: none (the fields as before).
    /// </summary>
    public static string Fields(AreaRecord rec, long nowSec, string wallNote, Func<string, string> esc, AreaMap m = null, (string said, long agoS)? notice = null)
        => rec == null || esc == null ? "" : FieldsOf(BaseAreaFact.Of(rec, nowSec, wallNote, m, notice), esc);

    /// <summary>The fields inside "base":{…} from the values read at Gather; "" for null (the report as before without a record).</summary>
    public static string FieldsOf(BaseAreaFact f, Func<string, string> esc)
    {
        if (f == null || esc == null) return "";
        var sb = new StringBuilder();
        sb.Append(",\"area\":\"").Append(esc(AreaText(f))).Append('"');
        if (f.HasNotice && !string.IsNullOrEmpty(f.NoticeSaid))
            sb.Append(",\"area_notice\":{\"said\":\"").Append(esc(f.NoticeSaid)).Append("\",\"ago_s\":").Append(Math.Max(0, f.NoticeAgoS).ToString(CultureInfo.InvariantCulture)).Append('}');
        var open = f.Open;
        if (open.Count > 0)
        {
            sb.Append(",\"area_ask\":[");
            for (int i = 0; i < open.Count; i++)
            {
                var a = open[i];
                sb.Append(i > 0 ? "," : "").Append("{\"no\":\"").Append(esc(a.No)).Append("\",\"place\":\"").Append(esc(a.Place)).Append("\",\"more\":\"").Append(esc(a.More)).Append("\",\"box\":\"").Append(esc(a.Box)).Append("\"}");
            }
            sb.Append(']');
        }
        return sb.ToString();
    }
}

/// <summary>An open host question of the base range as the report says it (copied from AreaAsk at Gather).</summary>
public sealed class BaseAreaAskFact
{
    public string No = "", Place = "", More = "", Short = "", Why = "";
    public int N, X0, Y0, X1, Y1;
    public string Box => $"x{AreaTileRuns.I(X0)}~{AreaTileRuns.I(X1)} y{AreaTileRuns.I(Y0)}~{AreaTileRuns.I(Y1)}";
}

/// <summary>
/// The main base's range as the report's base.area fields need it, read off the record at Gather: how it was decided (Source, Local,
/// IsEmpty, EmptyCore, Member, the judge's Why), zones and tiles in use, host pins, dug tiles, the open questions, a wide base zone
/// (WideArea when HasWide), the record's and the report's time. WallNote is the watch's wall and stop note as the game side says it;
/// NoticeSaid is what the mod told the host of the range (area_notice) and NoticeAgoS its age.
/// </summary>
public sealed class BaseAreaFact
{
    public int Zones, Tiles, PinPlaces, Dug;
    public bool IsEmpty, Local, EmptyCore, Partial;
    public string Source = "", Member = "", Why = "";
    public long Unix, NowSec;
    public bool HasWide; public int WideArea;
    public List<BaseAreaAskFact> Open = new List<BaseAreaAskFact>();
    public string WallNote;
    public bool HasNotice; public string NoticeSaid = ""; public long NoticeAgoS;

    public static BaseAreaFact Of(AreaRecord rec, long nowSec, string wallNote, AreaMap m, (string said, long agoS)? notice)
    {
        if (rec == null) return null;
        var f = new BaseAreaFact
        {
            Zones = rec.ZonesChosen.Count, Tiles = rec.ToRange().Inside.Count,
            IsEmpty = rec.IsEmpty, Local = rec.Local, EmptyCore = rec.EmptyCore, Partial = rec.Partial,
            Source = rec.Source, Member = rec.Member, Why = rec.Why, Unix = rec.Unix, NowSec = nowSec,
            PinPlaces = rec.Pins.Places, Dug = rec.Pins.DugTiles().Count,
            WallNote = wallNote,
        };
        foreach (var a in rec.Asks)
            if (a.Open) f.Open.Add(new BaseAreaAskFact { No = a.No, Place = a.Place, More = a.More, Short = a.Short, Why = a.Why, N = a.N, X0 = a.X0, Y0 = a.Y0, X1 = a.X1, Y1 = a.Y1 });
        var bz = AIBaseAreaReport.WideBase(rec, m);
        if (bz != null) { f.HasWide = true; f.WideArea = bz.Area; }
        if (notice.HasValue) { f.HasNotice = true; f.NoticeSaid = notice.Value.said; f.NoticeAgoS = notice.Value.agoS; }
        return f;
    }
}
