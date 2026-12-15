// AIPlacedObjects — 기지 설계 ②단계 N0 (설계 2026-11-16-기지설계-2단계 design.md 3.2 '장부 placed-objects.json', 4.5, 6장 N0):
// the world's ledger of the stations, chests and pots a member placed, AIPlayers/<world>/placed-objects.json. The game keeps no
// owner on a placed object (ClaimedByPlayerGuidCD is a bed's), and the members' memories forget after two misses and are each
// member's own, so the base design reads this ledger to tell an AI's object from a person's (or one placed before it). Unity-free:
// core-tests PLACEDOBJ. Written by AIPlacedObjectBook (one line beside each of PlaceSkill's three confirms), always on — the
// ledger is written with the base design off too, so the objects placed before it runs are known. Read by the base design only
// when one of its two ②단계 switches is on (N5).
//   {"v":1,"objects":[[x,y,"Furnace","Gemini","ai",unix,moved],…]}   rows sorted by y, then x
//   x,y      the tile of the object's entity position (the tile it was placed on: 1×1, m0-result.md F)
//   by       the member that placed it (a move: the member that moved it, 4.5)
//   origin   "ai" — first placed by a member; "unknown" — a person's (or one there before), moved here with the host's yes (4.5:
//            kept 'unknown' however often it is moved, 꼭1)
//   moved    the unix time it was moved here (0: never moved — placed here)
//   Note     an object seen placed: kept only within NearBase tiles of some world base (main or outpost); the same tile again replaces
//   Forget   a read of the base (its window) that holds no object of that item on a row's tile drops the row; tiles outside the
//            window are kept (not seen)
//   TryRead  lenient as placed-walls.json: a row out of shape is dropped alone (a warning); a newer "v" is Future (never written over)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class PlacedObject
{
    public int X, Y;
    public string Item = "", By = "", Origin = AIPlacedObjects.Ai;
    public long Unix, Moved;
}

public sealed class AIPlacedObjects
{
    public const int Version = 1;
    public const string FileName = "placed-objects.json";
    public const string Ai = "ai", Unknown = "unknown";
    public const int NearBase = AIPlacedWalls.NearBase;   // the same 128 tiles of a world base as the wall ledger
    public static string RelPath(string world) => System.IO.Path.Combine("AIPlayers", world ?? "", FileName);

    readonly Dictionary<(int x, int y), PlacedObject> _rows = new Dictionary<(int x, int y), PlacedObject>();
    public Dictionary<string, object> Extra;   // top-level fields not known, kept as read
    public int Count => _rows.Count;
    public PlacedObject At(int x, int y) => _rows.TryGetValue((x, y), out var o) ? o : null;
    public List<PlacedObject> All()
    {
        var l = new List<PlacedObject>(_rows.Values);
        l.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return l;
    }

    // false: too far from every world base, or no item (not kept). origin: Ai or Unknown (anything else is Ai); moved 0: placed here
    public bool Note(int x, int y, string item, string by, string origin, long unix, long moved, IEnumerable<(int x, int y)> bases)
    {
        if (string.IsNullOrEmpty(item) || !AIPlacedWalls.NearAny(x, y, bases)) return false;
        _rows[(x, y)] = new PlacedObject { X = x, Y = y, Item = item, By = by ?? "", Origin = origin == Unknown ? Unknown : Ai, Unix = unix, Moved = moved < 0 ? 0 : moved };
        return true;
    }

    public bool Remove(int x, int y) => _rows.Remove((x, y));

    // 수리대 챙기기 (2026-11-20, 설계 2.4): "firsts":{"<item>":<unix>} — when an item was first placed (or seen standing) in a world base's
    // reach. Kept in Extra under "firsts" (an older build keeps it there as read; written after "objects" as every kept field), so a
    // file read and written with firstrepair.off is the same bytes. 0: none.
    public const string FirstsKey = "firsts";
    public long First(string item)
    {
        if (string.IsNullOrEmpty(item) || Extra == null || !Extra.TryGetValue(FirstsKey, out var fv) || !(fv is Dictionary<string, object> f)) return 0;
        return f.TryGetValue(item, out var v) && v is double d && d == Math.Floor(d) && d > 0 ? (long)d : 0;
    }
    /// <summary>The first of item put in (unix &gt; 0); false when it was there already (kept as it was) or no item.</summary>
    public bool NoteFirst(string item, long unix)
    {
        if (string.IsNullOrEmpty(item) || First(item) > 0) return false;
        if (Extra == null) Extra = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!Extra.TryGetValue(FirstsKey, out var fv) || !(fv is Dictionary<string, object> f)) Extra[FirstsKey] = f = new Dictionary<string, object>(StringComparer.Ordinal);
        f[item] = (double)Math.Max(1L, unix);
        return true;
    }
    /// <summary>하-4: no first of item yet but a row of it (a row is kept only in a base's reach) — the first from the oldest such row. True when put in.</summary>
    public bool FirstFromRows(string item)
    {
        if (string.IsNullOrEmpty(item) || First(item) > 0) return false;
        long at = 0;
        foreach (var o in _rows.Values) if (o.Item == item && (at == 0 || o.Unix < at)) at = o.Unix;
        return at != 0 && NoteFirst(item, at);
    }

    /// <summary>The rows dropped: a row whose tile is inside the read (inRead) with no object of its item on that tile now
    /// (itemsAt gives the item names standing there). Tiles outside the read are kept (not seen).</summary>
    public List<(int x, int y)> Forget(Func<int, int, bool> inRead, Func<int, int, IEnumerable<string>> itemsAt)
    {
        var gone = new List<(int x, int y)>();
        if (inRead == null || itemsAt == null) return gone;
        foreach (var kv in _rows)
        {
            if (!inRead(kv.Key.x, kv.Key.y)) continue;
            bool there = false;
            var now = itemsAt(kv.Key.x, kv.Key.y);
            if (now != null) foreach (var id in now) if (string.Equals(id, kv.Value.Item, StringComparison.Ordinal)) { there = true; break; }
            if (!there) gone.Add(kv.Key);
        }
        foreach (var k in gone) _rows.Remove(k);
        gone.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        return gone;
    }

    /// <summary>The rows of an area read (AreaInput objects, their tiles): Forget with the read's window and the objects on each tile.</summary>
    public List<(int x, int y)> ForgetRead(AreaInput a)
    {
        if (a == null || a.n <= 0) return new List<(int x, int y)>();
        var at = new Dictionary<(int x, int y), List<string>>();
        foreach (var o in a.objects)
        {
            if (o == null) continue;
            foreach (var t in o.tiles) { if (!at.TryGetValue(t, out var l)) at[t] = l = new List<string>(); l.Add(o.id); }
        }
        return Forget(a.In, (x, y) => at.TryGetValue((x, y), out var l) ? l : null);
    }

    // the rows of other put in (a row on the same tile: the later one); 수리대 챙기기: other's firsts that this one has not (none are noted
    // before the file is read: the game notes a first only into a read ledger)
    public void Merge(AIPlacedObjects other)
    {
        if (other == null) return;
        if (other.Extra != null && other.Extra.TryGetValue(FirstsKey, out var ofv) && ofv is Dictionary<string, object> of)
            foreach (var kv in of) if (kv.Value is double d && d > 0) NoteFirst(kv.Key, (long)d);
        foreach (var o in other._rows.Values)
            if (!_rows.TryGetValue((o.X, o.Y), out var have) || o.Unix >= have.Unix) _rows[(o.X, o.Y)] = o;
    }

    public string Write()
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version).Append(",\"objects\":[");
        var l = All();
        for (int i = 0; i < l.Count; i++)
        {
            var o = l[i];
            sb.Append(i > 0 ? ",\n" : "\n").Append('[').Append(I(o.X)).Append(',').Append(I(o.Y)).Append(',').Append(ExpJson.S(o.Item)).Append(',').Append(ExpJson.S(o.By))
              .Append(',').Append(ExpJson.S(o.Origin)).Append(',').Append(o.Unix.ToString(CultureInfo.InvariantCulture)).Append(',').Append(o.Moved.ToString(CultureInfo.InvariantCulture)).Append(']');
        }
        sb.Append(l.Count > 0 ? "\n]" : "]");
        BPJson.Extra(sb, Extra);
        sb.Append("}\n");
        return sb.ToString();
    }

    public static AIBasePlanSet.ReadResult TryRead(string text, out AIPlacedObjects book, List<string> warnings = null)
    {
        book = null;
        Dictionary<string, object> d = null;
        try { d = string.IsNullOrWhiteSpace(text) ? null : ExpJson.Parse(text) as Dictionary<string, object>; } catch { d = null; }
        if (d == null || !(d.TryGetValue("v", out var vv) && vv is double v && v == Math.Floor(v))) return AIBasePlanSet.ReadResult.Unreadable;
        if (v > Version) return AIBasePlanSet.ReadResult.Future;
        if (v < 1 || !(d.TryGetValue("objects", out var ov) && ov is List<object> ol)) return AIBasePlanSet.ReadResult.Unreadable;
        var b = new AIPlacedObjects { Extra = BPJson.Unknown(d, "v", "objects") };
        for (int i = 0; i < ol.Count; i++)
        {
            if (!(ol[i] is List<object> r) || r.Count < 7 || !AIBasePlanSet.Num(r[0], out int x) || !AIBasePlanSet.Num(r[1], out int y) || !(r[2] is string item) || item == ""
                || !(r[3] is string by) || !(r[4] is string origin) || origin != Ai && origin != Unknown
                || !(r[5] is double u) || u != Math.Floor(u) || !(r[6] is double m) || m != Math.Floor(m) || m < 0)
            { warnings?.Add($"objects[{i}]: [x,y,품목,멤버,ai|unknown,unix,moved] 꼴이 아님 — 버림"); continue; }
            var o = new PlacedObject { X = x, Y = y, Item = item, By = by, Origin = origin, Unix = (long)u, Moved = (long)m };
            if (!b._rows.TryGetValue((x, y), out var have) || o.Unix >= have.Unix) b._rows[(x, y)] = o;
        }
        book = b;
        return AIBasePlanSet.ReadResult.Ok;
    }

    public static AIBasePlanStore.Load TryLoad(string path, AIBaseAreaFiles io, out AIPlacedObjects book, List<string> warnings = null) =>
        AIBasePlanStore.LoadFile(path, io, t => (TryRead(t, out var b, warnings), b), () => new AIPlacedObjects(), "PLACEDOBJ", out book);

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}
