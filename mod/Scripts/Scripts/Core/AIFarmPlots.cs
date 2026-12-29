// AIFarmPlots — the world's shared field: Unity-free (Unity.Mathematics only), checked offline (Tools/core-tests FarmPlotsTests).
// The field is a fact of the world, not of a character: every member tends every plot, whoever dug it. The game side
// (AIFarmPlotBook) keeps one ledger per world in AIPlayers/<world>/farm-plots.json. New plots come from the farm room of the base
// tended (the plan's tiles, the farm zone's tiles, the ground inside the base); when the room runs short the base design is asked for it.
//   AIFarmPlots      the ledger: plot tiles with the time they were noted, how often they were seen without dug-up ground, and the
//                    last look at each by any member (See; kept while the world is open, not in the file)
//   FarmLastSeen     the last looks at a field's plots out of view, counted for the report (AIFarmPlots.LastSeen)
//   AIFarmScope      the field to tend now (the base the member stands in, or the nearest base) and whether the member has seen
//                    all of it; the ledger keeps plots inside the bases only; whether a farm answer's where lies in the farm room
//   AIFarmCropRule   a crop on dug-up ground: tended by the farm work, harvested once it has finished growing
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Mathematics;

public sealed class AIFarmPlots
{
    public const int Version = 1;
    public const string FileName = "farm-plots.json";
    public const int GoneLimit = 2;   // seen this many times in a row without dug-up ground: the plot is gone
    public const float LookAgainSeconds = 5f;   // a look like the last one within this time is not written
    public static string RelPath(string world) => System.IO.Path.Combine("AIPlayers", world ?? "", FileName);

    /// <summary>A plot as last looked at; None: not looked at yet, or a big root lay on it.</summary>
    public enum Look { None, Empty, Growing, Dry, Ripe }

    public sealed class Plot
    {
        public int2 Tile; public long Since; public int GoneSeen;
        public Look Seen;
        public float SeenAt, RipeAt = -1f;   // seconds of the game's clock; RipeAt < 0: not known
    }
    readonly Dictionary<int2, Plot> _p = new Dictionary<int2, Plot>();
    internal Dictionary<int2, Plot> RawEntries => _p;

    public int Count => _p.Count;
    public bool Has(int2 t) => _p.ContainsKey(t);
    public IEnumerable<int2> Tiles => _p.Keys;
    public long SinceOf(int2 t) => _p.TryGetValue(t, out var p) ? p.Since : 0;

    /// <summary>A plot tile noted (dug by a member or seen dug in a base); true when it is new.</summary>
    public bool Note(int2 t, long since)
    {
        if (_p.ContainsKey(t)) return false;
        _p[t] = new Plot { Tile = t, Since = since };
        return true;
    }
    public bool Forget(int2 t) => _p.Remove(t);
    public int Clear() { int n = _p.Count; _p.Clear(); return n; }

    /// <summary>A plot tile in view: dug-up ground keeps it (the count back to 0); without it GoneLimit times in a row it is forgotten (true).</summary>
    public bool ObserveGone(int2 t, bool dug)
    {
        if (!_p.TryGetValue(t, out var p)) return false;
        if (dug) { p.GoneSeen = 0; return false; }
        if (++p.GoneSeen < GoneLimit) return false;
        _p.Remove(t);
        return true;
    }

    /// <summary>A look at a plot at now: covered (a big root, no crop) leaves no look; left: the seconds until its crop is ripe (below 0: not known).
    /// The same look again within LookAgainSeconds changes nothing.</summary>
    public void See(int2 t, bool covered, bool crop, bool ripe, bool watered, float left, float now)
    {
        if (!_p.TryGetValue(t, out var p)) return;
        var seen = covered ? Look.None : !crop ? Look.Empty : ripe ? Look.Ripe : watered ? Look.Growing : Look.Dry;
        float ripeAt = seen == Look.Growing && left >= 0f ? now + left : -1f;
        if (seen == p.Seen && (ripeAt >= 0f) == (p.RipeAt >= 0f) && now - p.SeenAt < LookAgainSeconds) return;
        p.Seen = seen; p.SeenAt = now; p.RipeAt = ripeAt;
    }

    /// <summary>The last looks dropped, the plots kept.</summary>
    public void ForgetLooks() { foreach (var p in _p.Values) { p.Seen = Look.None; p.SeenAt = 0f; p.RipeAt = -1f; } }

    /// <summary>The last looks at the field's plots out of view now; null when none of them was looked at.</summary>
    public FarmLastSeen LastSeen(IEnumerable<int2> field, Func<int2, bool> inView, float now)
    {
        var r = new FarmLastSeen();
        float oldest = now, next = -1f;
        foreach (var t in field)
        {
            if (!_p.TryGetValue(t, out var p) || p.Seen == Look.None || inView(t)) continue;
            r.Plots++;
            oldest = Math.Min(oldest, p.SeenAt);
            if (p.Seen == Look.Empty) r.Empty++;
            else if (p.Seen == Look.Ripe) r.Ripe++;
            else if (p.RipeAt >= 0f && p.RipeAt <= now) r.Due++;
            else
            {
                r.Growing++;
                if (p.Seen == Look.Dry) r.Dry++;
                if (p.RipeAt >= 0f && (next < 0f || p.RipeAt < next)) next = p.RipeAt;
            }
        }
        if (r.Plots == 0) return null;
        r.AgoSeconds = (int)Math.Round(now - oldest);
        if (next >= 0f) r.NextRipeSeconds = (int)Math.Ceiling(next - now);
        return r;
    }

    /// <summary>The tiles of other put in (noted before the file was read); the earlier time and the later look stay on a tile both have.</summary>
    public void Merge(AIFarmPlots other)
    {
        if (other == null) return;
        foreach (var o in other._p.Values)
        {
            if (!_p.TryGetValue(o.Tile, out var have)) _p[o.Tile] = have = new Plot { Tile = o.Tile, Since = o.Since };
            else if (o.Since > 0 && (have.Since == 0 || o.Since < have.Since)) have.Since = o.Since;
            if (o.SeenAt > have.SeenAt) { have.Seen = o.Seen; have.SeenAt = o.SeenAt; have.RipeAt = o.RipeAt; }
        }
    }

    public string Write()
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version).Append(",\"plots\":[");
        var l = new List<Plot>(_p.Values);
        l.Sort((a, b) => a.Tile.x != b.Tile.x ? a.Tile.x.CompareTo(b.Tile.x) : a.Tile.y.CompareTo(b.Tile.y));
        for (int i = 0; i < l.Count; i++)
            sb.Append(i > 0 ? "," : "").Append('[').Append(I(l[i].Tile.x)).Append(',').Append(I(l[i].Tile.y)).Append(',').Append(l[i].Since.ToString(CultureInfo.InvariantCulture)).Append(']');
        sb.Append("]}\n");
        return sb.ToString();
    }

    public static AIBasePlanSet.ReadResult TryRead(string text, out AIFarmPlots book)
    {
        book = null;
        Dictionary<string, object> d = null;
        try { d = string.IsNullOrWhiteSpace(text) ? null : ExpJson.Parse(text) as Dictionary<string, object>; } catch { d = null; }
        if (d == null || !(d.TryGetValue("v", out var vv) && vv is double v && v == Math.Floor(v))) return AIBasePlanSet.ReadResult.Unreadable;
        if (v > Version) return AIBasePlanSet.ReadResult.Future;
        if (v < 1 || !(d.TryGetValue("plots", out var pv) && pv is List<object> pl)) return AIBasePlanSet.ReadResult.Unreadable;
        var b = new AIFarmPlots();
        foreach (var o in pl)
            if (o is List<object> r && r.Count >= 3 && AIBasePlanSet.Num(r[0], out int x) && AIBasePlanSet.Num(r[1], out int y) && r[2] is double u && u == Math.Floor(u))
                b.Note(new int2(x, y), (long)u);
        book = b;
        return AIBasePlanSet.ReadResult.Ok;
    }

    public static AIBasePlanStore.Load TryLoad(string path, AIBaseAreaFiles io, out AIFarmPlots book) =>
        AIBasePlanStore.LoadFile(path, io, t => (TryRead(t, out var b), b), () => new AIFarmPlots(), "FARMPLOTS", out book);

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A field's plots out of view as last seen: Growing holds the Dry ones too; Due: seen growing, its ripe time passed since (not in Growing).</summary>
public sealed class FarmLastSeen
{
    public int Plots, AgoSeconds, Empty, Growing, Dry, Ripe, Due;   // AgoSeconds: since the oldest of the looks
    public int NextRipeSeconds = -1;                                // from now to the next of Growing to ripen; -1: not known
}

public static class AIFarmScope
{
    /// <summary>The field to tend now: the base of the base list's Index (its ledger tiles).</summary>
    public struct Pick { public int Index; public int2 Me; public override string ToString() => $"base#{Index}"; }

    /// <summary>A tile's base index unified with the main base's usable farm zones: a tile inside a usable farm zone of the main base
    /// belongs to the main base even if outside its base range or overlapping an outpost; otherwise the base range index stands.</summary>
    public static int BaseAtWithFarm(int baseIdx, int mainIdx, bool inMainFarmZone)
        => mainIdx >= 0 && inMainFarmZone ? mainIdx : baseIdx;

    /// <summary>baseAt: the index of the base a tile is in (-1: in none); bases: the bases' points (the main base first).
    /// The base the member stands in, else the nearest base by its point (a field is a base's: no field outside the bases).</summary>
    public static Pick Choose(int2 me, IReadOnlyList<int2> bases, Func<int2, int> baseAt)
    {
        int at = baseAt(me);
        if (at >= 0) return new Pick { Index = at, Me = me };
        int best = 0; float bd = float.MaxValue;
        for (int i = 0; i < bases.Count; i++) { float d = math.distance((float2)bases[i], (float2)me); if (d < bd) { bd = d; best = i; } }
        return new Pick { Index = best, Me = me };
    }

    /// <summary>The ledger tiles of the field picked.</summary>
    public static List<int2> Tiles(Pick p, Func<int2, int> baseAt, IEnumerable<int2> ledger)
    {
        var l = new List<int2>();
        foreach (var t in ledger) if (baseAt(t) == p.Index) l.Add(t);
        return l;
    }

    /// <summary>What a farm answer's where is checked against, by the step's mode: the steps that make new plots (hoe, plant, and a farm
    /// with no mode, which hoes too) — the farm room; water and harvest — the farm room or a plot of the field already there; fill (the
    /// can filled at a water tile) — nothing.</summary>
    public enum WhereCheck { None, Room, RoomOrPlot }
    public static WhereCheck WhereCheckOf(string mode) => mode == "fill" ? WhereCheck.None : mode == "water" || mode == "harvest" ? WhereCheck.RoomOrPlot : WhereCheck.Room;

    /// <summary>A farm answer's where tiles lie all outside the bases' farm room (none: false — a where with no tiles of its own). A tile is
    /// in the room when it is inside a base (baseAt ≥ 0) and, for the base with a design (designed: its index, -1 none), inside that
    /// design's farm zones (inZone); with isPlot (water, harvest) a plot of the field inside a base is taken too.</summary>
    public static bool NoneInRoom(IReadOnlyCollection<int2> tiles, Func<int2, int> baseAt, int designed, Func<int2, bool> inZone, Func<int2, bool> isPlot = null)
    {
        if (tiles == null || tiles.Count == 0) return false;
        foreach (var t in tiles)
        {
            int i = baseAt(t);
            if (i >= 0 && (i != designed || inZone != null && inZone(t) || isPlot != null && isPlot(t))) return false;
        }
        return true;
    }

    public static bool InRects(IEnumerable<(int x1, int y1, int x2, int y2)> rects, int2 t)
    {
        if (rects == null) return false;
        foreach (var r in rects) if (t.x >= r.x1 && t.x <= r.x2 && t.y >= r.y1 && t.y <= r.y2) return true;
        return false;
    }

    /// <summary>The rects' bounding box as "(x1,y1)~(x2,y2)" ("" with none).</summary>
    public static string RectsText(IEnumerable<(int x1, int y1, int x2, int y2)> rects)
    {
        int x1 = int.MaxValue, y1 = int.MaxValue, x2 = int.MinValue, y2 = int.MinValue;
        if (rects != null) foreach (var r in rects) { x1 = Math.Min(x1, r.x1); y1 = Math.Min(y1, r.y1); x2 = Math.Max(x2, r.x2); y2 = Math.Max(y2, r.y2); }
        return x1 == int.MaxValue ? "" : $"({x1},{y1})~({x2},{y2})";
    }

    /// <summary>The field's tiles inside the plan's zones (the plan's end looks at these only: an old plot outside the zones does not
    /// keep it open).</summary>
    public static List<int2> Within(IEnumerable<int2> field, Func<int2, bool> inZone)
    {
        var l = new List<int2>();
        foreach (var t in field) if (inZone(t)) l.Add(t);
        return l;
    }

    /// <summary>Every tile of the field is in view now or was checked in this goal step.</summary>
    public static bool FieldSeen(IEnumerable<int2> field, Func<int2, bool> inView, Func<int2, bool> checkedNow)
    {
        foreach (var t in field) if (!inView(t) && !checkedNow(t)) return false;
        return true;
    }
}

public static class AIFarmCropRule
{
    /// <summary>A crop on dug-up ground (a plant or a growing one, the seed stage included).</summary>
    public static bool FieldCrop(bool hasPlant, bool hasGrowing, bool dug) => dug && (hasPlant || hasGrowing);
    /// <summary>A crop on dug-up ground that has not finished growing: left to grow.</summary>
    public static bool FieldUnripe(bool hasPlant, bool hasGrowing, bool finished, bool dug) => FieldCrop(hasPlant, hasGrowing, dug) && !finished;
}

/// <summary>Decides whether an observed dug-up tile joins the shared farm ledger.</summary>
public static class AIFarmAdoptRule
{
    public static bool ShouldAdopt(bool inBase, bool blockedByCoreOrObject, bool inFarmZone, bool hasCrop, bool isWatered, bool hostHoed)
        => inBase && !blockedByCoreOrObject && (inFarmZone || hasCrop || isWatered || hostHoed);
}

// Where a hoe press may make a new plot inside the field's spots (the base's farm room): a tile out of them is
// no field for the press (the size is made smaller or the tile skipped); inside them the inner rule decides (doors, objects).
public sealed class AIFarmSpotField : IFarmField
{
    readonly IFarmField _inner; readonly System.Func<int2, bool> _spot;
    public AIFarmSpotField(IFarmField inner, System.Func<int2, bool> spot) { _inner = inner; _spot = spot; }
    public FieldTag Of(int2 t) => _spot != null && !_spot(t) ? FieldTag.Not("밭 자리 밖") : _inner.Of(t);
}
