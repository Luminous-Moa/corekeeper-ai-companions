// AIFacilityLedger — the rules of the base facility ledger (Core/AIPlacedObjects.cs, placed-objects.json). Unity-free (core-tests
// FACILITYLEDGER). The game side (AIFacilityBook.cs) gives the facts of a base stock read (FacilityFacts) and does what the events say.
//   a facility is in one place of the ledger: objects (it stands) or gone (a line: the host has it · it waits to be put back)
//   confirmed    gone from its tile, or newly standing: seen so in ConfirmLooks looks in a row, ConfirmMs after the first one
//   first look   a base with no 'looked' (or another base point): what stands is written, rows with nothing there go, no line opened. One read
//                for UnlookedMs without it is told once, with why (Unlooked)
//   closing      one newly standing facility closes one line, or is one row empty now (moved): the same base and item, in the one order the
//                host's (Settle) and a member's (Placed) go by — 1 the line of its own tile  2 the member's: the line whose drop it picked up,
//                then a line its plan has · the host's: a line the host has, then a row empty now  3 a line that waits. In each, one whose
//                own drop lies there no more comes first (Lying: a drop is of the nearest tile alone), then the lowest number (Line)
//   host         written once, as the line is opened: the host itself took the facility off (no bomb) and its bag has more of the item than
//                when it broke (Held). No line becomes one later. It goes when the host puts one down, or its bag has fewer than such lines (PutAway)
//   wait         every other one. The host may have picked it up: the words say so by its bag now, it is never written
//   claim        the member whose plan has the placing of a line that waits (Core/AIFacilityLines.cs says which line a step is for):
//                written when the plan is taken, let go when a look finds that plan without the placing (Release)
// The words of a line: Core/AIFacilityLines.cs.
// A facility a base design move takes off its tile leaves the ledger there and then (Leave): it is the move's until it is put down.
// Kept in memory only (this object): the looks counted, when each base was read last, the death a line was opened with (the members' bags
// then).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum FacilityKind { None, Chest, Station }

// one line of the ledger's gone list
public sealed class FacilityGone
{
    public const string Host = "host", Wait = "wait";
    public int N, X, Y;
    public string Item = "", By = "", Origin = "", State = Wait, Who = "";
    public long Unix, At;                   // when it was placed · when it was seen gone
    public Dictionary<string, int> Items;   // what the chest held (null: not known)
    public string ClaimBy = "", ClaimSrc = "";   // the member whose plan has its placing, and that plan's source ("": none)
    public const string Ended = "ended";
    public string LastWhy = "", LastBy = "";     // how the last claim went and whose it was ("": none was let go)
    public Dictionary<string, object> Extra;   // the other fields, kept as read
    static readonly string[] Known = { "n", "x", "y", "item", "by", "origin", "unix", "st", "at", "who", "items", "claim", "last" };

    public void Write(StringBuilder sb)
    {
        sb.Append("{\"n\":").Append(I(N)).Append(",\"x\":").Append(I(X)).Append(",\"y\":").Append(I(Y)).Append(",\"item\":").Append(ExpJson.S(Item)).Append(",\"by\":").Append(ExpJson.S(By))
          .Append(",\"origin\":").Append(ExpJson.S(Origin)).Append(",\"unix\":").Append(L(Unix)).Append(",\"st\":").Append(ExpJson.S(State)).Append(",\"at\":").Append(L(At)).Append(",\"who\":").Append(ExpJson.S(Who)).Append(",\"items\":");
        if (Items == null) sb.Append("null");
        else
        {
            var names = new List<string>(Items.Keys); names.Sort(StringComparer.Ordinal);
            sb.Append('{');
            for (int i = 0; i < names.Count; i++) sb.Append(i > 0 ? "," : "").Append(ExpJson.S(names[i])).Append(':').Append(I(Items[names[i]]));
            sb.Append('}');
        }
        sb.Append(",\"claim\":");
        if (ClaimBy == "") sb.Append("null"); else sb.Append("{\"m\":").Append(ExpJson.S(ClaimBy)).Append(",\"src\":").Append(ExpJson.S(ClaimSrc)).Append('}');
        sb.Append(",\"last\":");
        if (LastWhy == "") sb.Append("null"); else sb.Append("{\"why\":").Append(ExpJson.S(LastWhy)).Append(",\"m\":").Append(ExpJson.S(LastBy)).Append('}');
        BPJson.Extra(sb, Extra);
        sb.Append('}');
    }
    // null: out of shape
    public static FacilityGone Read(object o)
    {
        if (!(o is Dictionary<string, object> d) || !Int(d, "n", out int n) || n < 1 || !Int(d, "x", out int x) || !Int(d, "y", out int y)) return null;
        string item = ExpJson.GetS(d, "item"), st = ExpJson.GetS(d, "st");
        if (item == "" || st != Host && st != Wait) return null;
        var g = new FacilityGone { N = n, X = x, Y = y, Item = item, By = ExpJson.GetS(d, "by"), Origin = ExpJson.GetS(d, "origin"), Unix = ExpJson.GetL(d, "unix"), State = st, At = ExpJson.GetL(d, "at"), Who = ExpJson.GetS(d, "who") };
        if (d.TryGetValue("items", out var iv) && iv is Dictionary<string, object> held)
        {
            g.Items = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in held) if (kv.Value is double v && v >= 1) g.Items[kv.Key] = (int)v;
        }
        if (ExpJson.GetO(d, "claim") is Dictionary<string, object> c) { g.ClaimBy = ExpJson.GetS(c, "m"); g.ClaimSrc = ExpJson.GetS(c, "src"); }
        if (ExpJson.GetO(d, "last") is Dictionary<string, object> l) { g.LastWhy = ExpJson.GetS(l, "why"); g.LastBy = ExpJson.GetS(l, "m"); }
        g.Extra = BPJson.Unknown(d, Known);
        return g;
    }
    static bool Int(Dictionary<string, object> d, string k, out int v) { v = 0; return d.TryGetValue(k, out var o) && AIBasePlanSet.Num(o, out v); }
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
}

// a base's first look done: its base point then
public sealed class FacilityLooked { public int X, Y; public long Unix; }

// A facility seen dying on its tile: who broke it ("": no one named), what it held (null: not a chest, or not read) and, at the first
// tick — before anything dropped —, the counts of its item and of what it held in the host's bag (null: not read) and in each member's.
public class FacilityDeath
{
    public int X, Y; public long AtMs;
    public bool Back;                       // one of its item stands on its tile again, and that is accounted for
    public string Item = "", Who = "";
    public Dictionary<string, int> Items, Host;
    public Dictionary<string, Dictionary<string, int>> Members = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
}

// one drop on the ground (the reader's own object)
public class FacilityDrop { public float X, Y; public string Item = ""; public int Count; }

// one base as the base stock read found it
public sealed class FacilityLookBase
{
    public string Id = "";
    public bool Settled;                    // its whole area is surely loaded
    public bool ChestsRead, StationsRead;   // the read of its chests · of its stations is to be trusted (loaded, every kind told)
    public readonly List<(int x, int y, string item)> Seen = new List<(int x, int y, string item)>();   // the facilities standing in it
}

public sealed class FacilityFacts
{
    public AIPlacedObjects Book;
    public long NowMs, Unix;
    public readonly List<FacilityLookBase> Bases = new List<FacilityLookBase>();   // the bases of this read
    public Dictionary<string, (int x, int y)> Points = new Dictionary<string, (int x, int y)>(StringComparer.Ordinal);   // every base's point
    public Func<int, int, string> BaseOf;                  // tile → base id (null: outside every base)
    public Func<string, FacilityKind> KindOf;
    public Func<int, int, bool> TileSure;                  // the tile is surely loaded
    public Func<int, int, bool> SpillSure;                 // spill area (±4 tiles) is surely loaded (null: TileSure fallback)
    public Func<FacilityDrop, bool> ExcludeDrop;           // drop excluded from spill attribution (moved / grave / dead)
    public string PlaceSrc = "";                           // current plan source for member place recovery claim
    public Dictionary<string, HashSet<string>> Includes;   // facility → the lower ones it does the work of
    public HashSet<string> Items = new HashSet<string>(StringComparer.Ordinal);    // the items counted below
    public Dictionary<string, int> Host;                   // the host's bag (null: not read)
    public Dictionary<string, Dictionary<string, int>> Members = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
    public IReadOnlyList<FacilityDeath> Dead = new FacilityDeath[0];   // the facilities seen dying lately, by time (the reader's own objects: each keeps its counts)
    public Func<int, int, string, Dictionary<string, int>> LastItems = (x, y, item) => null;   // what the chest held when last read
    public Func<List<(int x, int y)>, List<FacilityDrop>> ReadGround = tiles => new List<FacilityDrop>();   // every drop round these tiles
    public List<(int x, int y)> Watched = new List<(int x, int y)>();   // the tiles whose ground is read (the lines' and the empty rows')
    List<FacilityDrop> _ground;
    /// <summary>The drops round the watched tiles, read once.</summary>
    public List<FacilityDrop> Ground { get => _ground ?? (_ground = ReadGround(Watched)); set => _ground = value; }
    // for the words of a line (AIFacilityLines)
    public Func<string, string> BaseLabel = id => id;      // base id → its name
    public Func<string, string, List<(int x, int y, int n)>> InChests = (id, item) => new List<(int x, int y, int n)>();   // the base's chests that hold the item
    public Func<int, int, string> TileWord = (x, y) => null;   // what is on a tile ("" nothing, null not loaded)
    public Func<string, FacilityPlan> PlanOf;              // a member's plan, running or held (null: none, or the member is not in the world); null: claims are not looked at

    readonly Dictionary<(int, int), string> _baseAt = new Dictionary<(int, int), string>();
    public string BaseAt(int x, int y)
    {
        if (!_baseAt.TryGetValue((x, y), out var id)) _baseAt[(x, y)] = id = BaseOf(x, y);
        return id;
    }
}

public enum FacilityChange { Moved, Host, Wait, Stands, Cleared, Forgot, Claim, Unclaim, SpillOpened, SpillCleared, SpillForgot, SpillClaim, SpillUnclaim }

public sealed class FacilityEvent
{
    public FacilityChange Kind;
    public int N;                    // the line's number (0: no line was opened)
    public string Item = "", Base = "", Who = "", Why = "";
    public int X, Y, ToX, ToY;       // its tile in the ledger before · (Moved) the tile it stands on now
    public bool Chest;
    public bool Opened;              // a line was opened with it (not: one opened before changed)
    public bool Taken;               // another facility stands on its tile
    public bool ByMember;            // a member of ours put it on its new tile
    public string Got = "";          // (a facility gone) the member whose bag took it
    public Dictionary<string, int> Items, BagThen;   // (ByMember, a chest) what the one before held (null: not known) · that member's counts of it when it broke (null: not known)
    public string Text => $"{Kind.ToString().ToLowerInvariant()} {(N > 0 ? "f" + N.ToString(CultureInfo.InvariantCulture) : "-")} {Item} ({I(X)},{I(Y)}){(Kind == FacilityChange.Moved ? $" → ({I(ToX)},{I(ToY)})" : "")}{(Who != "" ? " who=" + Who : "")}{(Got != "" ? " got=" + Got : "")}{(Why != "" ? ": " + Why : "")}";
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}

// what becomes of the design slot of the tile a facility left
public enum FacilitySlotAct { None, Keep, LetGo, Stands }

public sealed class AIFacilityLedger
{
    public const int ConfirmLooks = 2;
    public const long ConfirmMs = 2000;
    public const long GapMs = 10_000;   // no look for this long: nothing seen before it is compared with
    public const long UnlookedMs = 60_000;   // a base read this long with no first look yet is told of
    public const long RecentMs = 4000;  // a base read this lately is read now (each base in turn, at most every 2 s)
    public const string Unseen = "unseen", ByHost = "host", NoOne = "none";

    class Sight
    {
        public string Base = "", Item = ""; public long First; public int Looks;
        public bool Ready(long now) => Looks >= ConfirmLooks && now - First >= ConfirmMs;
    }
    // a row with nothing of its item on its surely loaded tile (Looks: the trusted reads in a row that showed it so; 0: the base's read is not trusted yet)
    sealed class Missing : Sight { public FacilityDeath Death; public Dictionary<string, int> Items; public string Who => Death == null ? Unseen : Death.Who == "" ? NoOne : Death.Who; }
    sealed class Lack : Sight { public int Least; }

    readonly Dictionary<(int x, int y), Missing> _missing = new Dictionary<(int x, int y), Missing>();
    readonly Dictionary<(int x, int y, string item), Sight> _stands = new Dictionary<(int x, int y, string item), Sight>();   // facilities not in the ledger
    readonly Dictionary<string, Lack> _lack = new Dictionary<string, Lack>(StringComparer.Ordinal);   // item → the host holds fewer than its lines
    readonly Dictionary<(string baseId, FacilityKind kind), long> _readAt = new Dictionary<(string baseId, FacilityKind kind), long>();   // the last whole and trusted read
    readonly Dictionary<int, FacilityDeath> _deathOf = new Dictionary<int, FacilityDeath>();   // line → its facility seen dying (the reader's own object)
    readonly Dictionary<int, Sight> _spillEmpty = new Dictionary<int, Sight>();   // spill line → consecutive empty ground looks
    sealed class Wanting { public long First, Last; public bool Told; }
    readonly Dictionary<string, Wanting> _wanting = new Dictionary<string, Wanting>(StringComparer.Ordinal);   // base with no first look yet → since when it is read
    long _lookedMs;

    public static bool IsSpillChange(FacilityChange kind) => kind == FacilityChange.SpillOpened || kind == FacilityChange.SpillCleared
        || kind == FacilityChange.SpillForgot || kind == FacilityChange.SpillClaim || kind == FacilityChange.SpillUnclaim;

    public void Clear() { Forget(); _deathOf.Clear(); _wanting.Clear(); }
    /// <summary>The bases the last look tells of: read for UnlookedMs with no first look, and why (each base once).</summary>
    public readonly List<(string baseId, string why)> Unlooked = new List<(string baseId, string why)>();
    void Forget() { _missing.Clear(); _stands.Clear(); _lack.Clear(); _readAt.Clear(); _spillEmpty.Clear(); _lookedMs = 0; }

    // ------------------------------------------------------------------ the ledger read

    /// <summary>The items whose counts a look needs: every row's and every line's.</summary>
    public static HashSet<string> ItemsOf(AIPlacedObjects book)
    {
        var s = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in book.Rows) s.Add(o.Item);
        foreach (var g in book.Gone) s.Add(g.Item);
        return s;
    }
    /// <summary>How many rows of kind the ledger has in a base.</summary>
    public static int Count(FacilityFacts f, string baseId, FacilityKind kind)
    {
        int n = 0;
        foreach (var o in f.Book.Rows) if (f.KindOf(o.Item) == kind && f.BaseAt(o.X, o.Y) == baseId) n++;
        return n;
    }
    /// <summary>"chest:InventoryChest@4,-7" → its item and tile.</summary>
    public static bool ParseKey(string key, out string item, out int x, out int y)
    {
        item = ""; x = y = 0;
        int c = key == null ? -1 : key.IndexOf(':'), a = c < 0 ? -1 : key.IndexOf('@', c), m = a < 0 ? -1 : key.IndexOf(',', a);
        if (m < 0 || a == c + 1) return false;
        item = key.Substring(c + 1, a - c - 1);
        return int.TryParse(key.Substring(a + 1, m - a - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out x)
            && int.TryParse(key.Substring(m + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out y);
    }
    static bool Looked(FacilityFacts f, string baseId) =>
        baseId != null && f.Points.TryGetValue(baseId, out var p) && f.Book.Looked.TryGetValue(baseId, out var l) && l.X == p.x && l.Y == p.y;
    static bool Read(FacilityLookBase b, FacilityKind kind) => kind == FacilityKind.Chest ? b.ChestsRead : kind == FacilityKind.Station && b.StationsRead;

    // ------------------------------------------------------------------ a look (each base stock read)

    /// <summary>The ledger brought to what this read shows. changed: the ledger is to be saved.</summary>
    public List<FacilityEvent> Look(FacilityFacts f, out bool changed)
    {
        var ev = new List<FacilityEvent>(); changed = false;
        if (_lookedMs > 0 && (f.NowMs - _lookedMs > GapMs || f.NowMs < _lookedMs)) Forget();
        _lookedMs = f.NowMs; Unlooked.Clear();
        NoteTiles(f);
        changed |= DropOutside(f, ev);
        foreach (var b in f.Bases)
        {
            if (Looked(f, b.Id)) { Watch(b, f, ev); Settle(b, f, ev); }
            else
            {
                ForgetBase(b.Id);
                string why = FirstLook(b, f, ev); changed |= why == null;
                if (why == null) _wanting.Remove(b.Id); else Want(b, f.NowMs, why);
            }
        }
        PutAway(f, ev);
        DropNotNeeded(f, ev);
        SettleSpills(f, ev);
        Release(f, ev);
        ReleaseSpills(f, ev);
        foreach (int n in new List<int>(_deathOf.Keys)) if (!f.Book.Gone.Exists(g => g.N == n)) _deathOf.Remove(n);
        changed |= ev.Count > 0;
        return ev;
    }

    // the tiles whose ground this look or placing may ask of: gone lines, open spills, empty rows, and recent dead chests
    void NoteTiles(FacilityFacts f)
    {
        foreach (var g in f.Book.Gone) f.Watched.Add((g.X, g.Y));
        foreach (var s in f.Book.Spills) f.Watched.Add((s.X, s.Y));
        f.Watched.AddRange(_missing.Keys);
        if (f.Dead != null)
            foreach (var d in f.Dead)
                if (!d.Back && f.KindOf(d.Item) == FacilityKind.Chest) f.Watched.Add((d.X, d.Y));
    }

    // a line whose tile is in no base goes; a base no longer there is forgotten (looked at anew when it comes back)
    bool DropOutside(FacilityFacts f, List<FacilityEvent> ev)
    {
        foreach (var g in new List<FacilityGone>(f.Book.Gone))
            if (f.BaseAt(g.X, g.Y) == null) Close(f, g, ev, "outside every base");
        var left = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _missing.Values) left.Add(m.Base);
        foreach (var s in _stands.Values) left.Add(s.Base);
        foreach (var k in _readAt.Keys) left.Add(k.baseId);
        left.UnionWith(f.Book.Looked.Keys);
        bool changed = false;
        foreach (var id in left)
        {
            if (f.Points.ContainsKey(id)) continue;
            ForgetBase(id);
            changed |= f.Book.Looked.Remove(id);
        }
        return changed;
    }

    void ForgetBase(string id)
    {
        foreach (var k in new List<(int x, int y)>(_missing.Keys)) if (_missing[k].Base == id) _missing.Remove(k);
        foreach (var k in new List<(int x, int y, string item)>(_stands.Keys)) if (_stands[k].Base == id) _stands.Remove(k);
        _readAt.Remove((id, FacilityKind.Chest)); _readAt.Remove((id, FacilityKind.Station));
    }

    // a base whose first look could not be done: counted from its first read with a facility in it, anew after GapMs without one
    void Want(FacilityLookBase b, long now, string why)
    {
        if (b.Seen.Count == 0) return;
        if (!_wanting.TryGetValue(b.Id, out var w)) _wanting[b.Id] = w = new Wanting { First = now, Last = now };
        if (now - w.Last > GapMs || now < w.Last) w.First = now;
        w.Last = now;
        if (w.Told || now - w.First < UnlookedMs) return;
        w.Told = true; Unlooked.Add((b.Id, why));
    }

    // null: done (the base is marked looked at), else why not
    string FirstLook(FacilityLookBase b, FacilityFacts f, List<FacilityEvent> ev)
    {
        if (!f.Points.TryGetValue(b.Id, out var at)) return "its base point is not known";
        if (!b.Settled) return "its whole range is not loaded at once";
        if (!b.ChestsRead || !b.StationsRead) return $"the read of its {(b.ChestsRead ? "stations" : b.StationsRead ? "chests" : "chests and stations")} is not to be trusted";
        var here = new HashSet<(int x, int y, string item)>(b.Seen);
        var gone = new List<(int x, int y)>();
        foreach (var o in f.Book.Rows)
        {
            if (f.BaseAt(o.X, o.Y) != b.Id || f.KindOf(o.Item) == FacilityKind.None || here.Contains((o.X, o.Y, o.Item))) continue;
            if (!f.TileSure(o.X, o.Y)) return $"the tile ({o.X},{o.Y}) of its {o.Item} is not loaded";
            gone.Add((o.X, o.Y));
        }
        foreach (var t in gone) f.Book.Remove(t.x, t.y);
        foreach (var s in b.Seen)
        {
            var line = f.Book.Gone.Find(g => g.Item == s.item && g.X == s.x && g.Y == s.y);
            if (line != null)
            {
                f.Book.Close(line);
                ev.Add(Stood(f, b.Id, s.item, line.N, line.X, line.Y, s.x, s.y));
                MaybeOpenSpill(f, b.Id, s.item, line.X, line.Y, line.Items, "", "", ev);
            }
            if (f.Book.At(s.x, s.y) == null) f.Book.Stand(s.x, s.y, s.item, f.Unix);
        }
        f.Book.Looked[b.Id] = new FacilityLooked { X = at.x, Y = at.y, Unix = f.Unix };
        return null;
    }

    // the rows of the base with nothing of their item there, and what stands there without a row, counted
    void Watch(FacilityLookBase b, FacilityFacts f, List<FacilityEvent> ev)
    {
        var here = new HashSet<(int x, int y, string item)>(b.Seen);
        var still = new HashSet<(int x, int y)>();
        foreach (var o in f.Book.Rows)
        {
            if (f.BaseAt(o.X, o.Y) != b.Id) continue;
            var kind = f.KindOf(o.Item);
            var at = (o.X, o.Y); _missing.TryGetValue(at, out var m);
            if (here.Contains((o.X, o.Y, o.Item)))
            {
                var died = DeathAt(f, o.X, o.Y, o.Item) ?? m?.Death;
                if (died != null && died.Item == o.Item && !died.Back)
                {
                    var chestItems = kind == FacilityKind.Chest ? (died.Items ?? m?.Items ?? f.LastItems(o.X, o.Y, o.Item)) : null;
                    PutDown(f, o.Item, o.X, o.Y, f.NowMs, died);   // the host put one back on its tile
                    if (chestItems != null && chestItems.Count > 0) MaybeOpenSpill(f, b.Id, o.Item, o.X, o.Y, chestItems, "", "", ev);
                }
                continue;
            }
            if (kind == FacilityKind.None || !f.TileSure(o.X, o.Y)) continue;
            if (m == null || m.Item != o.Item)
                _missing[at] = m = new Missing { Item = o.Item, Items = kind == FacilityKind.Chest ? f.LastItems(o.X, o.Y, o.Item) : null };
            m.Base = b.Id;
            m.Death = DeathAt(f, o.X, o.Y, o.Item) ?? m.Death;
            if (!Read(b, kind)) m.Looks = 0;
            else if (m.Looks++ == 0) m.First = f.NowMs;
            still.Add(at);
        }
        foreach (var k in new List<(int x, int y)>(_missing.Keys)) if (_missing[k].Base == b.Id && !still.Contains(k)) _missing.Remove(k);

        var fresh = new HashSet<(int x, int y, string item)>();
        foreach (var s in b.Seen)
        {
            var o = f.Book.At(s.x, s.y);
            // the row's own facility, or two on one tile (one row a tile), or a row not judged here
            if (o != null && (o.Item == s.item || here.Contains((s.x, s.y, o.Item)) || f.KindOf(o.Item) == FacilityKind.None)) continue;
            if (!fresh.Add(s)) continue;
            if (!_stands.TryGetValue(s, out var st)) _stands[s] = st = new Sight { Item = s.item, First = f.NowMs };
            st.Base = b.Id; st.Looks++;
        }
        foreach (var k in new List<(int x, int y, string item)>(_stands.Keys)) if (_stands[k].Base == b.Id && !fresh.Contains(k)) _stands.Remove(k);
    }

    // ------------------------------------------------------------------ the matching of a look

    // What became of the base's empty rows and where its new facilities came from, an item at a time and all at once: an item is settled
    // in the look in which none of its empty rows and none of its new facilities is still being confirmed.
    //   1–3  a new facility takes a line or an empty row, in the order above (closing)
    //   4  a new one still left is a new row — not while a row of its item is on a tile not loaded (it may be that one: it waits)
    //   5  an empty row still left is judged (Judge), once it is told which of them the host has (Held)
    // Every matched and judged row is off the ledger before the new rows are put in, so facilities that changed places do not wait for
    // one another.
    void Settle(FacilityLookBase b, FacilityFacts f, List<FacilityEvent> ev)
    {
        var rows = new SortedDictionary<string, List<(int x, int y)>>(StringComparer.Ordinal); var fresh = new SortedDictionary<string, List<(int x, int y)>>(StringComparer.Ordinal);
        var items = new SortedSet<string>(StringComparer.Ordinal); var waits = new HashSet<string>(StringComparer.Ordinal);
        void Put(SortedDictionary<string, List<(int x, int y)>> to, Sight s, int x, int y)
        {
            if (s.Base != b.Id) return;
            if (!to.TryGetValue(s.Item, out var l)) to[s.Item] = l = new List<(int x, int y)>();
            l.Add((x, y)); items.Add(s.Item);
            if (!s.Ready(f.NowMs)) waits.Add(s.Item);
        }
        foreach (var kv in _missing) Put(rows, kv.Value, kv.Key.x, kv.Key.y);
        foreach (var kv in _stands) Put(fresh, kv.Value, kv.Key.x, kv.Key.y);
        // a new facility on the tile of another item's row: only in the look that takes that row off
        bool TileFree((int x, int y) t) { var o = f.Book.At(t.x, t.y); return o == null || rows.TryGetValue(o.Item, out var l) && l.Contains(t) && !waits.Contains(o.Item); }
        for (bool again = true; again;)
        {
            again = false;
            foreach (var kv in fresh) if (!waits.Contains(kv.Key) && !kv.Value.TrueForAll(TileFree)) { waits.Add(kv.Key); again = true; }
        }

        var put = new List<(int x, int y, string item)>(); var judged = new List<(PlacedObject o, Missing m, bool held, bool lies)>();
        foreach (var item in items)
        {
            if (waits.Contains(item)) continue;
            var left = fresh.TryGetValue(item, out var fl) ? fl : new List<(int x, int y)>(); var empty = rows.TryGetValue(item, out var rl) ? rl : new List<(int x, int y)>();
            left.Sort((p, q) => { int d = _stands[(p.x, p.y, item)].First.CompareTo(_stands[(q.x, q.y, item)].First); return d != 0 ? d : Order(p.x, p.y, q.x, q.y); });
            var lying = Lying(f, item);
            // those the host took off first among as good ones
            empty.Sort((p, q) =>
            {
                int d = lying.Contains(p).CompareTo(lying.Contains(q));
                if (d == 0) d = (_missing[p].Who == ByHost ? 0 : 1).CompareTo(_missing[q].Who == ByHost ? 0 : 1);
                return d != 0 ? d : Order(p.x, p.y, q.x, q.y);
            });

            // its: the death of the empty row it stands for (null: not seen, or it stands for a line or is a new one)
            void Take((int x, int y) t, int n, int fromX, int fromY, FacilityDeath its)
            {
                PutDown(f, item, t.x, t.y, _stands[(t.x, t.y, item)].First, its);
                left.Remove(t); _stands.Remove((t.x, t.y, item)); put.Add((t.x, t.y, item));
                ev.Add(Stood(f, b.Id, item, n, fromX, fromY, t.x, t.y));
            }
            void TakeLine((int x, int y) t, FacilityGone g)
            {
                f.Book.Close(g);
                Take(t, g.N, g.X, g.Y, null);
                MaybeOpenSpill(f, b.Id, item, g.X, g.Y, g.Items, "", "", ev);
            }
            void TakeLines(string state) { while (left.Count > 0 && Line(f, b.Id, item, lying, l => l.State == state) is FacilityGone g) TakeLine(left[0], g); }
            // 1
            foreach (var t in left.ToArray()) if (f.Book.Gone.Find(l => l.Item == item && l.X == t.x && l.Y == t.y) is FacilityGone own) TakeLine(t, own);
            // 2
            TakeLines(FacilityGone.Host);
            var gone = empty.ConvertAll(r => (o: f.Book.At(r.x, r.y), m: _missing[r])); int taken = Math.Min(left.Count, gone.Count);
            for (int i = 0; i < taken; i++)
            {
                Take(left[0], 0, gone[i].o.X, gone[i].o.Y, gone[i].m.Death);
                MaybeOpenSpill(f, b.Id, item, gone[i].o.X, gone[i].o.Y, gone[i].m.Death?.Items ?? gone[i].m.Items, "", "", ev);
            }
            foreach (var r in empty) { f.Book.Remove(r.x, r.y); _missing.Remove(r); }
            gone.RemoveRange(0, taken); var held = Held(f, gone);
            foreach (var (o, m) in gone) judged.Add((o, m, held.Contains(o), lying.Contains((o.X, o.Y))));
            // 3
            TakeLines(FacilityGone.Wait);
            // 4
            if (left.Count > 0 && !NotLoaded(b, f, item)) foreach (var t in left.ToArray()) Take(t, 0, t.x, t.y, null);
        }
        foreach (var t in put) f.Book.Stand(t.x, t.y, t.item, f.Unix);
        // 5
        // the facilities that do the most others' work first — a lower one is judged knowing them
        int Rank(string item) => f.Includes.TryGetValue(item, out var low) ? low.Count : 0;
        judged.Sort((p, q) => { int d = Rank(q.o.Item).CompareTo(Rank(p.o.Item)); return d != 0 ? d : Order(p.o.X, p.o.Y, q.o.X, q.o.Y); });
        foreach (var (o, m, held, lies) in judged) Judge(o, m, b.Id, f, b.Seen.Exists(s => s.x == o.X && s.y == o.Y), held, lies, ev);
    }
    // a row of the item is on a tile not surely loaded, with nothing of it seen there
    static bool NotLoaded(FacilityLookBase b, FacilityFacts f, string item)
    {
        foreach (var o in f.Book.Rows) if (o.Item == item && f.BaseAt(o.X, o.Y) == b.Id && !f.TileSure(o.X, o.Y) && !b.Seen.Contains((o.X, o.Y, item))) return true;
        return false;
    }

    // a facility off the ledger, gone for good from its tile: not to be put back · the host has it (held) · the host put it away · it waits.
    // lies: its drop is there
    void Judge(PlacedObject o, Missing m, string baseId, FacilityFacts f, bool taken, bool held, bool lies, List<FacilityEvent> ev)
    {
        string state = null, why = "", got = held ? null : Grew(f, m.Death, o.Item);
        if (!Needed(f, baseId, o.Item, 0)) why = "not needed (another does its work)";
        else if (held) state = FacilityGone.Host;
        else if (m.Who == ByHost && got == null && !lies) why = PutAwayWhy;
        else state = FacilityGone.Wait;
        int n = state == null ? 0 : f.Book.Open(o, state, f.Unix, m.Who, m.Death?.Items ?? m.Items).N;
        if (n > 0 && m.Death != null) _deathOf[n] = m.Death;
        var e = Event(state == FacilityGone.Host ? FacilityChange.Host : state == FacilityGone.Wait ? FacilityChange.Wait : FacilityChange.Cleared, n, o.Item, baseId, o.X, o.Y, f);
        e.Who = m.Who; e.Why = why; e.Taken = taken; e.Opened = n > 0; e.Got = got ?? "";
        ev.Add(e);
    }

    // ------------------------------------------------------------------ to be put back?

    /// <summary>Whether a facility of item gone from the base is to be put back (n: its own line, 0 none). Only for the facilities whose
    /// work another does (Includes): not when the base has the same or a higher one standing or in the host's hands, a higher one that
    /// waits, or another line of the item that waits.</summary>
    public static bool Needed(FacilityFacts f, string baseId, string item, int n)
    {
        bool family = f.Includes.ContainsKey(item);
        if (!family) foreach (var low in f.Includes.Values) if (low.Contains(item)) { family = true; break; }
        if (!family) return true;
        bool Higher(string other) => f.Includes.TryGetValue(other, out var low) && low.Contains(item);
        foreach (var o in f.Book.Rows) if ((o.Item == item || Higher(o.Item)) && f.BaseAt(o.X, o.Y) == baseId) return false;
        foreach (var g in f.Book.Gone)
        {
            if (g.N == n || f.BaseAt(g.X, g.Y) != baseId) continue;
            if (Higher(g.Item) || g.Item == item && (g.State == FacilityGone.Host || n == 0 || g.N < n)) return false;
        }
        return true;
    }
    static void DropNotNeeded(FacilityFacts f, List<FacilityEvent> ev)
    {
        foreach (var g in new List<FacilityGone>(f.Book.Gone))
        {
            string id = g.State == FacilityGone.Wait ? f.BaseAt(g.X, g.Y) : null;
            if (id != null && !Needed(f, id, g.Item, g.N)) Close(f, g, ev, "not needed (another does its work)");
        }
    }

    // ------------------------------------------------------------------ the bags

    static int N(Dictionary<string, int> d, string item) => d != null && d.TryGetValue(item, out int n) ? n : 0;
    static FacilityDeath DeathAt(FacilityFacts f, int x, int y, string item)
    {
        for (int i = f.Dead.Count - 1; i >= 0; i--) { var d = f.Dead[i]; if (d.X == x && d.Y == y && d.Item == item) return d; }
        return null;
    }
    // The tiles whose own drop of item lies there still, among those of the lines that wait, the rows seen empty and `rows`: a drop is of the
    // nearest of them alone (AIFacilityLines.Nearest), so the drop of the one beside it does not count for a tile whose own is gone.
    HashSet<(int x, int y)> Lying(FacilityFacts f, string item, params (int x, int y)[] rows)
    {
        var tiles = new List<(int x, int y)>(rows); var lying = new HashSet<(int x, int y)>();
        foreach (var g in f.Book.Gone) if (g.State == FacilityGone.Wait && g.Item == item) tiles.Add((g.X, g.Y));
        foreach (var kv in _missing) if (kv.Value.Item == item) tiles.Add(kv.Key);
        if (tiles.Count == 0) return lying;
        foreach (var d in f.Ground)
        {
            int i = d.Item == item ? AIFacilityLines.Nearest(d, tiles) : -1;
            if (i >= 0) lying.Add(tiles[i]);
        }
        return lying;
    }
    // The member whose bag has more of item than when it broke, the first by name (null: none, or no one saw it break). Only
    // that it is not put away, and for the log: the same one more may be told of two
    static string Grew(FacilityFacts f, FacilityDeath d, string item)
    {
        string best = null;
        if (d != null) foreach (var kv in f.Members) if (d.Members.TryGetValue(kv.Key, out var then) && N(kv.Value, item) > N(then, item) && (best == null || string.CompareOrdinal(kv.Key, best) < 0)) best = kv.Key;
        return best;
    }

    // ------------------------------------------------------------------ what the host has

    const string PutAwayWhy = "put away by the host";

    // Which of the rows of one item, gone from their tiles and settled together, the host has: of those it took off itself as many as its bag
    // has more of the item now than when it had the fewest of them, in their order.
    static List<PlacedObject> Held(FacilityFacts f, List<(PlacedObject o, Missing m)> rows)
    {
        var its = rows.FindAll(r => r.m.Who == ByHost && r.m.Death.Host != null);
        if (its.Count == 0) return new List<PlacedObject>();
        string item = its[0].o.Item; int now = N(f.Host, item), least = int.MaxValue;
        foreach (var r in its) least = Math.Min(least, N(r.m.Death.Host, item));
        return its.GetRange(0, Math.Max(0, Math.Min(its.Count, Math.Min(now, now - least)))).ConvertAll(r => r.o);
    }
    // The host put one of item down at (x, y), first seen standing at first. What broke before that with it in the host's bag is compared with
    // one fewer: all of them, but when it is told which one it stands for (its), those that broke with more in the bag than that one.
    void PutDown(FacilityFacts f, string item, int x, int y, long first, FacilityDeath its)
    {
        var there = DeathAt(f, x, y, item); if (there != null) there.Back = true;
        var deaths = new HashSet<FacilityDeath>(f.Dead); int with = its?.Host == null ? int.MinValue : N(its.Host, item);
        foreach (var m in _missing.Values) if (m.Death != null) deaths.Add(m.Death);
        foreach (var d in deaths) if (d.Item == item && d.Host != null && d.AtMs <= first && N(d.Host, item) > with) d.Host[item] = N(d.Host, item) - 1;
    }

    // a new facility of item stands in the base, still being confirmed
    bool NewOne(string item, string baseId)
    {
        foreach (var s in _stands.Values) if (s.Item == item && s.Base == baseId) return true;
        return false;
    }

    // The host's bag has fewer of an item than the lines it has: as many of those as are short were put away, the lowest numbers first.
    // Counted while every base with such a line was read lately, whole and to be trusted, with no new facility of the item unsettled; closed
    // once each was read since the count was first seen low: there it would be seen standing.
    void PutAway(FacilityFacts f, List<FacilityEvent> ev)
    {
        foreach (var b in f.Bases)
            foreach (var kind in new[] { FacilityKind.Chest, FacilityKind.Station }) if (b.Settled && Looked(f, b.Id) && Read(b, kind)) _readAt[(b.Id, kind)] = f.NowMs;
        var held = new Dictionary<string, List<FacilityGone>>(StringComparer.Ordinal);
        foreach (var g in f.Book.Gone)
        {
            if (g.State != FacilityGone.Host) continue;
            if (!held.TryGetValue(g.Item, out var l)) held[g.Item] = l = new List<FacilityGone>();
            l.Add(g);
        }
        foreach (var item in new List<string>(_lack.Keys)) if (!held.ContainsKey(item)) _lack.Remove(item);
        foreach (var kv in held)
        {
            string item = kv.Key; long read = f.NowMs; bool standing = false;
            foreach (var g in kv.Value)
            {
                string id = f.BaseAt(g.X, g.Y);
                read = Math.Min(read, id != null && _readAt.TryGetValue((id, f.KindOf(item)), out long at) ? at : 0);
                standing |= NewOne(item, id);
            }
            int less = f.Host == null || standing || f.NowMs - read > RecentMs ? 0 : kv.Value.Count - N(f.Host, item);
            if (less <= 0) { _lack.Remove(item); continue; }
            if (!_lack.TryGetValue(item, out var lack)) _lack[item] = lack = new Lack { Item = item, First = f.NowMs, Least = less };
            lack.Looks++; lack.Least = Math.Min(lack.Least, less);
            if (!lack.Ready(f.NowMs) || read < lack.First) continue;
            _lack.Remove(item);
            for (int i = 0; i < lack.Least; i++) Close(f, kv.Value[i], ev, PutAwayWhy);
        }
    }

    // ------------------------------------------------------------------ whose plan has the placing

    // a claim whose member's plan now is another one, or has no placing left for that line (a member gone from the world has no plan): let go
    static void Release(FacilityFacts f, List<FacilityEvent> ev)
    {
        if (f.PlanOf == null) return;
        var members = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var g in f.Book.Gone) if (g.ClaimBy != "") members.Add(g.ClaimBy);
        foreach (var member in members)
        {
            var plan = f.PlanOf(member);
            var kept = plan == null ? new List<FacilityGone>() : AIFacilityLines.Assign(f.Book.Gone.FindAll(g => g.ClaimBy == member && g.ClaimSrc == plan.Source), plan.Places, f.BaseAt, g => true);
            foreach (var g in f.Book.Gone)
            {
                if (g.ClaimBy != member || kept.Contains(g)) continue;
                g.ClaimBy = g.ClaimSrc = ""; g.LastWhy = FacilityGone.Ended; g.LastBy = member;
                var e = Event(FacilityChange.Unclaim, g.N, g.Item, f.BaseAt(g.X, g.Y) ?? "", g.X, g.Y, f);
                e.Who = member; e.Why = g.LastWhy;
                ev.Add(e);
            }
        }
    }

    // ------------------------------------------------------------------ chest spills after recovery

    static bool IsSpillSure(FacilityFacts f, int x, int y) =>
        f.SpillSure != null ? f.SpillSure(x, y) : f.TileSure != null && f.TileSure(x, y);

    static bool IsSpillOpenLoaded(FacilityFacts f, int x, int y) =>
        (f.SpillSure != null && f.SpillSure(x, y)) || (f.TileSure != null && f.TileSure(x, y));

    FacilitySpill MaybeOpenSpill(FacilityFacts f, string baseId, string item, int fromX, int fromY, Dictionary<string, int> items, string claimBy, string claimSrc, List<FacilityEvent> ev)
    {
        if (items == null || items.Count == 0 || f.KindOf(item) != FacilityKind.Chest) return null;
        if (IsSpillOpenLoaded(f, fromX, fromY) && AIFacilityLines.AttributedGroundForCandidate(f.Book, f.Ground, fromX, fromY, items, f.ExcludeDrop).Count == 0)
            return null;
        return OpenSpill(f, baseId, item, fromX, fromY, items, claimBy, claimSrc, ev);
    }

    FacilitySpill OpenSpill(FacilityFacts f, string baseId, string item, int fromX, int fromY, Dictionary<string, int> items, string claimBy, string claimSrc, List<FacilityEvent> ev)
    {
        var existing = f.Book.Spills.Find(s => s.X == fromX && s.Y == fromY);
        if (existing != null)
        {
            foreach (var kv in items)
            {
                if (kv.Value <= 0) continue;
                existing.Items.TryGetValue(kv.Key, out int cur);
                if (kv.Value > cur) existing.Items[kv.Key] = kv.Value;
            }
            existing.At = f.Unix;
            _spillEmpty.Remove(existing.N);
            if (!string.IsNullOrEmpty(claimBy) && (existing.ClaimBy == "" || existing.ClaimBy == claimBy))
            {
                existing.ClaimBy = claimBy;
                existing.ClaimSrc = claimSrc ?? "";
                existing.LastWhy = "";
            }
            var me = Event(FacilityChange.SpillOpened, existing.N, existing.Item, baseId ?? f.BaseAt(fromX, fromY) ?? "", fromX, fromY, f);
            me.Who = claimBy ?? "";
            ev.Add(me);
            return existing;
        }
        var copy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in items) if (kv.Value > 0) copy[kv.Key] = kv.Value;
        if (copy.Count == 0) return null;
        var created = new FacilitySpill
        {
            N = f.Book.NextId(),
            X = fromX,
            Y = fromY,
            Item = item,
            At = f.Unix,
            Items = copy,
            ClaimBy = claimBy ?? "",
            ClaimSrc = string.IsNullOrEmpty(claimBy) ? "" : (claimSrc ?? ""),
        };
        f.Book.Spills.Add(created);
        var e = Event(FacilityChange.SpillOpened, created.N, item, baseId ?? f.BaseAt(fromX, fromY) ?? "", fromX, fromY, f);
        e.Who = claimBy ?? "";
        ev.Add(e);
        return created;
    }

    // Closes open spill lines whose ±4 tile area is surely loaded and shows zero attributed ground drops for ConfirmLooks/ConfirmMs.
    void SettleSpills(FacilityFacts f, List<FacilityEvent> ev)
    {
        foreach (int n in new List<int>(_spillEmpty.Keys))
            if (!f.Book.Spills.Exists(s => s.N == n)) _spillEmpty.Remove(n);
        if (f.Book.Spills.Count == 0) return;
        var attr = AIFacilityLines.AttributeSpillDrops(f.Book, f.Ground, f.ExcludeDrop);
        foreach (var s in new List<FacilitySpill>(f.Book.Spills))
        {
            if (!IsSpillSure(f, s.X, s.Y)) { _spillEmpty.Remove(s.N); continue; }
            int count = attr.TryGetValue(s.N, out var list) ? list.Count : 0;
            if (count > 0) { _spillEmpty.Remove(s.N); continue; }
            if (!_spillEmpty.TryGetValue(s.N, out var sight)) _spillEmpty[s.N] = sight = new Sight { Item = s.Item, First = f.NowMs };
            sight.Looks++;
            if (!sight.Ready(f.NowMs)) continue;
            _spillEmpty.Remove(s.N);
            f.Book.CloseSpill(s);
            var e = Event(FacilityChange.SpillCleared, s.N, s.Item, f.BaseAt(s.X, s.Y) ?? "", s.X, s.Y, f);
            e.Why = "no drops left on ground";
            ev.Add(e);
        }
    }

    static void ReleaseSpills(FacilityFacts f, List<FacilityEvent> ev)
    {
        if (f.PlanOf == null || f.Book.Spills.Count == 0) return;
        var members = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var s in f.Book.Spills) if (s.ClaimBy != "") members.Add(s.ClaimBy);
        foreach (var member in members)
            ReleaseSpillsFor(f.Book, member, f.PlanOf(member), f.BaseAt, ev);
    }

    /// <summary>Releases spill claims owned by member that are not held by member's currently running plan.</summary>
    public static void ReleaseSpillsFor(AIPlacedObjects book, string member, FacilityPlan plan, Func<int, int, string> baseOf, List<FacilityEvent> ev)
    {
        if (book == null || string.IsNullOrEmpty(member) || ev == null || book.Spills.Count == 0) return;
        string activeSrc = plan?.ActiveSource ?? "";
        var owned = book.Spills.FindAll(s => s.ClaimBy == member);
        if (owned.Count == 0) return;
        var kept = new HashSet<FacilitySpill>();
        if (activeSrc != "")
        {
            var samePlan = owned.FindAll(s => s.ClaimSrc == activeSrc);
            if (plan.ActivePickups != null && plan.ActivePickups.Count > 0)
                foreach (var k in AIFacilityLines.AssignSpills(samePlan, plan.ActivePickups, s => true)) kept.Add(k);
            if (plan.ActiveContentsTiles != null && plan.ActiveContentsTiles.Count > 0)
                foreach (var s in samePlan)
                    if (plan.ActiveContentsTiles.Contains((s.X, s.Y))) kept.Add(s);
        }
        foreach (var s in owned)
        {
            if (kept.Contains(s)) continue;
            s.ClaimBy = s.ClaimSrc = "";
            s.LastWhy = FacilityGone.Ended;
            s.LastBy = member;
            ev.Add(new FacilityEvent
            {
                Kind = FacilityChange.SpillUnclaim,
                N = s.N,
                Item = s.Item,
                Base = baseOf != null ? (baseOf(s.X, s.Y) ?? "") : "",
                X = s.X,
                Y = s.Y,
                ToX = s.X,
                ToY = s.Y,
                Chest = true,
                Who = member,
                Why = FacilityGone.Ended,
            });
        }
    }

    // ------------------------------------------------------------------ a member placed one

    /// <summary>
    /// member saw item placed at (x, y); note puts its row in. picked: the line whose drop it picked up for it (0: none). The other facility the ledger has on that tile is judged at once. The new
    /// one is one facility back: the row of its item on that tile, else a line that waits (in the order at the top), else a row with nothing on
    /// its tile now; when that one was no member's (origin not ai), nor is the new one. byMove: it is put down by a base design move (none of this). standing: every
    /// facility standing now. note not done (the tile is too far from every base to keep): nothing changes.
    /// </summary>
    public List<FacilityEvent> Placed(FacilityFacts f, int x, int y, string item, string member, int picked, bool byMove, Func<HashSet<(int x, int y, string item)>> standing, Func<bool> note)
    {
        var ev = new List<FacilityEvent>();
        NoteTiles(f); f.Watched.Add((x, y));
        foreach (var r in f.Book.Rows) if (r.Item == item) f.Watched.Add((r.X, r.Y));
        string id = f.BaseAt(x, y);
        bool looked = Looked(f, id);
        var o = f.Book.At(x, y);
        bool back = o != null && o.Item == item;
        _missing.TryGetValue((x, y), out var prevMissing);
        var died = DeathAt(f, x, y, item);
        bool hadBreak = (died != null && !died.Back) || (prevMissing != null && prevMissing.Item == item);
        Dictionary<string, int> backChestItems = null;
        if (!byMove && back && looked && hadBreak && f.KindOf(item) == FacilityKind.Chest)
            backChestItems = died?.Items ?? prevMissing?.Death?.Items ?? prevMissing?.Items ?? f.LastItems(x, y, item);
        if (!note()) return ev;
        if (died != null) died.Back = true;   // not the host's
        if (looked && o != null && !back && f.KindOf(o.Item) != FacilityKind.None && !standing().Contains((x, y, o.Item))) Displaced(o, id, f, standing(), ev);
        _missing.Remove((x, y)); _stands.Remove((x, y, item));
        if (!looked) return ev;
        string was = back ? o.Origin : null;   // whose the one it stands for was
        if (!byMove && back && backChestItems != null && backChestItems.Count > 0)
            MaybeOpenSpill(f, id, item, x, y, backChestItems, member, f.PlaceSrc, ev);
        if (!byMove && !back)
        {
            var lying = Lying(f, item);
            var line = Line(f, id, item, lying, g => g.State == FacilityGone.Wait && g.X == x && g.Y == y)
                ?? Line(f, id, item, lying, g => g.State == FacilityGone.Wait && g.N == picked)
                ?? Line(f, id, item, lying, g => g.State == FacilityGone.Wait && g.ClaimBy != "" && g.ClaimBy == member)
                ?? Line(f, id, item, lying, g => g.State == FacilityGone.Wait);
            var from = line == null ? EmptyRow(f, id, item, x, y, standing()) : null;
            FacilityEvent e = null;
            Dictionary<string, Dictionary<string, int>> bags = null;
            if (line != null)
            {
                f.Book.Close(line); was = line.Origin; e = Stood(f, id, item, line.N, line.X, line.Y, x, y); e.Items = line.Items;
                if (_deathOf.TryGetValue(line.N, out var seen)) { bags = seen.Members; _deathOf.Remove(line.N); }
            }
            else if (from.HasValue)
            {
                _missing.TryGetValue(from.Value, out var m); _missing.Remove(from.Value);
                var fromDeath = m?.Death ?? DeathAt(f, from.Value.x, from.Value.y, item);
                if (fromDeath != null) fromDeath.Back = true;
                was = f.Book.At(from.Value.x, from.Value.y).Origin;
                f.Book.Remove(from.Value.x, from.Value.y); e = Stood(f, id, item, 0, from.Value.x, from.Value.y, x, y);
                e.Items = fromDeath?.Items ?? m?.Items ?? (f.KindOf(item) == FacilityKind.Chest ? f.LastItems(from.Value.x, from.Value.y, item) : null);
                bags = fromDeath?.Members;
            }
            if (e != null)
            {
                e.ByMember = true;
                if (bags != null && bags.TryGetValue(member, out var then)) e.BagThen = then;
                ev.Add(e);
                MaybeOpenSpill(f, id, item, e.X, e.Y, e.Items, member, f.PlaceSrc, ev);
            }
        }
        if (!byMove && was != null && was != AIPlacedObjects.Ai) f.Book.NotOurs(x, y);
        DropNotNeeded(f, ev);
        return ev;
    }
    // o: the row another facility took the tile of (off the ledger already), its own facility not standing there now
    void Displaced(PlacedObject o, string baseId, FacilityFacts f, HashSet<(int x, int y, string item)> standing, List<FacilityEvent> ev)
    {
        if (!_missing.TryGetValue((o.X, o.Y), out var m) || m.Item != o.Item)
            m = new Missing { Item = o.Item, First = f.NowMs, Items = f.KindOf(o.Item) == FacilityKind.Chest ? f.LastItems(o.X, o.Y, o.Item) : null };
        m.Death = DeathAt(f, o.X, o.Y, o.Item) ?? m.Death;
        (int x, int y)? to = null;   // it stands on another tile now, not in the ledger yet
        foreach (var s in standing)
            if (s.item == o.Item && f.Book.At(s.x, s.y) == null && f.BaseAt(s.x, s.y) == baseId && (to == null || Order(s.x, s.y, to.Value.x, to.Value.y) < 0)) to = (s.x, s.y);
        if (!to.HasValue) { Judge(o, m, baseId, f, true, Held(f, new List<(PlacedObject o, Missing m)> { (o, m) }).Count > 0, Lying(f, o.Item, (o.X, o.Y)).Contains((o.X, o.Y)), ev); return; }
        PutDown(f, o.Item, to.Value.x, to.Value.y, f.NowMs, m.Death);
        _stands.Remove((to.Value.x, to.Value.y, o.Item));
        f.Book.Stand(to.Value.x, to.Value.y, o.Item, f.Unix);
        ev.Add(Stood(f, baseId, o.Item, 0, o.X, o.Y, to.Value.x, to.Value.y));
        MaybeOpenSpill(f, baseId, o.Item, o.X, o.Y, m.Death?.Items ?? m.Items, "", "", ev);
    }
    (int x, int y)? EmptyRow(FacilityFacts f, string baseId, string item, int x, int y, HashSet<(int x, int y, string item)> standing)
    {
        var rows = new List<(int x, int y)>();
        foreach (var o in f.Book.Rows)
            if (o.Item == item && (o.X != x || o.Y != y) && f.BaseAt(o.X, o.Y) == baseId && f.TileSure(o.X, o.Y) && !standing.Contains((o.X, o.Y, item))) rows.Add((o.X, o.Y));
        if (rows.Count == 0) return null;
        var lying = Lying(f, item, rows.ToArray());
        rows.Sort((p, q) => { int d = lying.Contains(p).CompareTo(lying.Contains(q)); return d != 0 ? d : Order(p.x, p.y, q.x, q.y); });
        return rows[0];
    }

    // ------------------------------------------------------------------ a step that is blocked

    /// <summary>The fact of a facility the blocked step needs and that is gone, as a sentence ("": none, or another one that does its work
    /// stands; for a place step: none of its item gone from its base, or the bag has one). A row whose tile is found empty now, before a look
    /// has settled it, is told like a line.</summary>
    public string Blocked(FacilityFacts f, FacilityNeed need, Func<HashSet<(int x, int y, string item)>> standing)
    {
        bool Fits(string item, int x, int y) => need.Named ? x == need.X && y == need.Y && (need.Item != "" ? item == need.Item : f.KindOf(item) == FacilityKind.Chest) : need.Makes != null && need.Makes(item);
        if (need.Itself && need.Have > 0) return "";
        bool Another(string baseId)
        {
            if (need.Named || need.Itself) return false;
            foreach (var o in f.Book.Rows) if (need.Makes(o.Item) && f.BaseAt(o.X, o.Y) == baseId && standing().Contains((o.X, o.Y, o.Item))) return true;
            return false;
        }
        var rows = f.Book.All().FindAll(o => Fits(o.Item, o.X, o.Y));
        var lines = f.Book.Gone.FindAll(g => Fits(g.Item, g.X, g.Y));
        if (rows.Count == 0 && lines.Count == 0 || Another(need.Base)) return "";
        foreach (bool here in new[] { true, false })   // the lines of the member's own base first, by number
            foreach (var g in lines)
            {
                string id = f.BaseAt(g.X, g.Y);
                if ((id == need.Base) == here && (here || need.Named || !need.Itself && !Another(id))) return AIFacilityLines.Fact(f, g);
            }
        foreach (var o in rows)
        {
            string id = f.BaseAt(o.X, o.Y);
            if (id == null || !need.Named && id != need.Base || !f.TileSure(o.X, o.Y) || standing().Contains((o.X, o.Y, o.Item))) continue;
            var d = DeathAt(f, o.X, o.Y, o.Item);
            bool host = d?.Who == ByHost && d.Host != null && N(f.Host, o.Item) > N(d.Host, o.Item);
            return AIFacilityLines.Fact(f, new FacilityGone { X = o.X, Y = o.Y, Item = o.Item, State = host ? FacilityGone.Host : FacilityGone.Wait, At = f.Unix, Who = d?.Who ?? "" });
        }
        return "";
    }

    // ------------------------------------------------------------------ the other readers and writers of the ledger

    /// <summary>A base design move has the facility of (x, y) from now on: its row goes, else the line that waits opened for it (line: its
    /// event, null none). False: neither was there.</summary>
    public static bool Leave(AIPlacedObjects book, int x, int y, string item, out FacilityEvent line)
    {
        line = null;
        if (book.At(x, y)?.Item == item) return book.Remove(x, y);
        var g = book.Gone.Find(l => l.X == x && l.Y == y && l.Item == item && l.State == FacilityGone.Wait);
        if (g == null) return false;
        book.Close(g); line = new FacilityEvent { Kind = FacilityChange.Cleared, N = g.N, Item = item, X = x, Y = y, ToX = x, ToY = y, Why = "a base design move has it" };
        return true;
    }
    /// <summary>The design slot of the event's old tile, the ledger as it is after all of the look's events: Keep — free, and for its item alone
    /// (a line was opened) · LetGo — free (it stands elsewhere now, or its line is closed) · Stands — another facility has the tile (there):
    /// the slot stays placed, by that one · None — as it is (a row settled with no line, or one there the ledger has not yet).</summary>
    public static FacilitySlotAct OldSlot(AIPlacedObjects book, FacilityEvent e, out string there)
    {
        there = "";
        if (IsSpillChange(e.Kind)) return FacilitySlotAct.None;
        if (!(e.Opened || e.Taken || e.Kind == FacilityChange.Moved || (e.Kind == FacilityChange.Cleared || e.Kind == FacilityChange.Forgot) && e.N > 0)) return FacilitySlotAct.None;
        there = book?.At(e.X, e.Y)?.Item ?? "";
        return there != "" ? FacilitySlotAct.Stands : e.Taken ? FacilitySlotAct.None : e.Opened ? FacilitySlotAct.Keep : FacilitySlotAct.LetGo;
    }
    /// <summary>Whether a row is the looks' to judge, not another reader's to drop: a facility in a base (baseId; kind null: not told yet),
    /// or any row while the bases are not read.</summary>
    public static bool Judges(bool basesKnown, string baseId, FacilityKind? kind) => !basesKnown || baseId != null && kind != FacilityKind.None;

    // the line of item in the base that passes: one whose own drop lies there no more (Lying) first, then the lowest number
    static FacilityGone Line(FacilityFacts f, string baseId, string item, HashSet<(int x, int y)> lying, Func<FacilityGone, bool> pass)
    {
        FacilityGone best = null;
        foreach (var g in f.Book.Gone)
            if (g.Item == item && f.BaseAt(g.X, g.Y) == baseId && pass(g) && (best == null || lying.Contains((best.X, best.Y)) && !lying.Contains((g.X, g.Y)))) best = g;
        return best;
    }
    static void Close(FacilityFacts f, FacilityGone g, List<FacilityEvent> ev, string why)
    {
        f.Book.Close(g);
        var e = Event(FacilityChange.Cleared, g.N, g.Item, f.BaseAt(g.X, g.Y) ?? "", g.X, g.Y, f);
        e.Why = why;
        ev.Add(e);
    }
    // it stands at (x, y) now: moved from another tile, or on the tile it was on (or a new one: from its own tile)
    static FacilityEvent Stood(FacilityFacts f, string baseId, string item, int n, int fromX, int fromY, int x, int y)
    {
        var e = Event(fromX != x || fromY != y ? FacilityChange.Moved : FacilityChange.Stands, n, item, baseId, fromX, fromY, f);
        e.ToX = x; e.ToY = y;
        return e;
    }
    static FacilityEvent Event(FacilityChange kind, int n, string item, string baseId, int x, int y, FacilityFacts f) =>
        new FacilityEvent { Kind = kind, N = n, Item = item, Base = baseId, X = x, Y = y, ToX = x, ToY = y, Chest = f.KindOf(item) == FacilityKind.Chest };
    static int Order(int x, int y, int x2, int y2) => y != y2 ? y.CompareTo(y2) : x.CompareTo(x2);
}
