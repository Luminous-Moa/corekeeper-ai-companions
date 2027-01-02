// AIWayMemory — one member's failure memory: a record is one place, one reason and one sub key (a failure's key, a fill kind,
// an act); a failure at the same place for the same reason is the same record whatever activity it came from (Count, Acts).
// Unity-free (core-tests WM). The game side (AIWayLayer.Memory.cs) keeps one per member, fills the evidence and saves it.
//
//   Note    a failure: a new record, or the live one of the same key again (Count + 1, the evidence and the clock anew)
//   Ask     the one judgement of a place a chooser asks about: no live record → Use; a live one → Skip for a choice the code
//           made (Code), UseWithFact for one the upper model or the host named (Named: never left out); with MinFails a walk or an
//           act failed fewer times than that is kept with its fact for Code too (AIWayMemory.Choices.cs)
//   Release a record let go by its caller (a way round found, the exit walked through); Touch: its clock starts again now
//   BodyAt  a zero-step record lets go once the body stands on another cell
// A place is matched only with records of its own kind (an exit with exit records, a tile with tile records, ground
// with ground records); the directional reasons (DeadEnd, Loop, DeadEndByThing, ZeroStep) match only the same way out of a cell.
// A record lets go when its time cap passes (time-capped reasons) or when its evidence differs from now (the member's seen map
// around it, the base plans, the tool, the layer, the ground) — evidence not known on either side counts as not changed.
// SideNone and DarkEnd hold FloorSeconds before their evidence is looked at. Records with no time cap are the ones saved and
// loaded again (Reloads); a let-go record stays as a tombstone (when and why) for the facts said upward.
using System;
using System.Collections.Generic;

public enum WayChooser { Code, Named }

public enum WayPlaceKind { None = 0, Exit = 1, Tile = 2, Ground = 3, Choice = 5 }

// Exit: the exit's mouth cells and the way out at each (dir -1: not known); Tile: a cell and a radius R (Chebyshev, 0: the cell
// only; Blind: a blind dig's end); Ground: new ground and a radius (straight line); Choice: a
// candidate's key (WayNotes.ChoiceKey) and its cell when known (HasCell); None: no place (the sub key). Key: the key of the choice
// that was at that place (reports and logs; matching uses the cells — a Choice its key)
public struct WayPlace
{
    public WayPlaceKind Kind; public int X, Y; public float R; public (int x, int y, int dir)[] Mouth; public bool Blind; public string Key; public bool HasCell;
    public static WayPlace Exit((int x, int y, int dir)[] mouth, string key = "")
    {
        var m = mouth != null && mouth.Length > 0 ? mouth : new (int x, int y, int dir)[0];
        return new WayPlace { Kind = WayPlaceKind.Exit, Mouth = m, X = m.Length > 0 ? m[0].x : 0, Y = m.Length > 0 ? m[0].y : 0, Key = key ?? "" };
    }
    public static WayPlace Gate(int x, int y, int dir, string key = "") => Exit(new[] { (x, y, dir) }, key);
    public static WayPlace Tile(int x, int y, float r = 0f, bool blind = false, string key = "") => new WayPlace { Kind = WayPlaceKind.Tile, X = x, Y = y, R = r, Blind = blind, Key = key ?? "" };
    public static WayPlace Ground(int x, int y, float r, string key = "") => new WayPlace { Kind = WayPlaceKind.Ground, X = x, Y = y, R = r, Key = key ?? "" };
    public static WayPlace NoPlace(string key) => new WayPlace { Kind = WayPlaceKind.None, Key = key ?? "" };
    public static WayPlace Choice(string key, (int x, int y)? at) => new WayPlace { Kind = WayPlaceKind.Choice, Key = key ?? "", X = at?.x ?? 0, Y = at?.y ?? 0, HasCell = at.HasValue };
    public bool Some => Kind != WayPlaceKind.None || !string.IsNullOrEmpty(Key);
    public string Text
    {
        get
        {
            switch (Kind)
            {
                case WayPlaceKind.Exit:
                    var l = new List<string>(); if (Mouth != null) foreach (var m in Mouth) l.Add($"{m.x},{m.y},{m.dir}");
                    return $"exit({string.Join(";", l)})";
                case WayPlaceKind.Tile: return $"tile({X},{Y},{R:0}{(Blind ? ",blind" : "")})";
                case WayPlaceKind.Ground: return $"ground({X},{Y},{R:0})";
                case WayPlaceKind.Choice: return $"choice({Key}{(HasCell ? $"@{X},{Y}" : "")})";
            }
            return $"none({Key})";
        }
    }
}

public enum WayReason
{
    None,
    // ---- let go only by their evidence (saved and loaded again)
    DeadEnd, Loop,            // the corridor ended and every blocked cell beside it is ground (a wall, a root, water, lava, a pit, another layer) / it loops (per way out)
    SideNone, DarkEnd,        // the chosen side seen to its end with no way on / the unseen side's end or the corridor ahead not seen (FloorSeconds first)
    BlindDigFail,             // a blind dig failed again near a first failure (its end, R BlindTiles)
    NoPath,                   // no way to it (judged in range)
    // ---- time-capped (not loaded again)
    DeadEndByThing,           // the corridor ended and a blocked cell beside it is a critter, an object (someone else's door too) or not known
    ExitGone, Relost, ArrivedNothing,
    NavFailed,                // the walk failed (the navigator, every form)
    Failed,                   // a walk skill failed (sub: its failure key)
    Stall = 14,               // no progress (pinned at 14 to keep saved enum ids stable across removed 13)
    ZeroStep,                 // a run that stood where it started (per way out; another cell stood on lets it go)
    HeadLost,                 // a head given up not for SideNone / DarkEnd (a failed walk, a failed exploration, too long, let go twice)
    BlindDigNear,             // a blind dig's first failure (its end, R BlindTiles)
    Fled,                     // a place run away from in a fight (Core/AIWayMemory.Fled.cs)
    // ---- far travel, fill and farm
    TripStop,                 // a far walk's stop
    FillFailed, FillKindOff,  // a fill failed at a cell / a fill kind turned off (sub: the fill kind)
    GroundMismatch, NoStand,  // a plot's ground does not take the seed / no cell to stand on
    FarmNoChange, FarmHarm, FarmSize, FarmHold,   // a farm act at a cell (sub: the act)
    PlanNone,                 // a plan found no way to the cell (null): PlanNoneSeconds, or a way found to it (found · recheck · arrived)
    ActFailed,                // an act that is not a walk failed (sub: its failure key) — always at its Choice place
}

public enum FromRule { Fixed12, Scaled }

// the facts of a flight (Core/AIWayMemory.Fled.cs)
public sealed class FledFacts { public float X, Y; public int Flights; public float FirstAt, LastAt; public float DeferUntil = -1f; public CombatFleeCause Kind; public bool HadDown, AteOnReturn, GateWasOpen, CommitCut; }

// What a record is compared with now. Each piece has a 'not known' value; a piece compares only when known when noted and now
public sealed class WayEvidence
{
    public long MapRing; public bool MapRingKnown;        // the member's seen map over the ring cells (unseen / walkable / blocked; a critter's block reads walkable)
    public (int x, int y)[] RingAt; public int RingTiles; // the ring: every cell within RingTiles (Chebyshev) of one of these
    public byte[] RingState;                              // SideNone / DarkEnd: each ring cell's state when noted (counted seen cells and flips)
    public int SeenAt = -1;                               // of the ring cells, those seen when noted (-1 not known)
    public byte[] EndWhy;                                 // a dead end: blocked cells beside the corridor, counted by AIMapWhy code (null: not known)
    public (int x, int y) From; public bool FromKnown; public int FromRoom;   // the body's cell and space when noted (room 0: a corridor or not known)
    public FromRule FromRule;
    public int PlaceRoom;                                 // the space the place lies in (ground given up; 0 not known)
    public bool InRange;                                  // judged inside the decision window
    public int Tool = -1;                                 // the dig power the way was planned with (-1 not known)
    public int NeedDamage;                                // minimum target-side wall damage reduction for a tool-short chest seal (> 0)
    public bool ChestToolSeal => NeedDamage > 0;
    public long Layer; public bool LayerKnown;            // a fill: the cell's layers
    public (int x, int y, int ground)[] Grounds; public int Seed = -1;   // a plot: each cell's ground, the seed
    public byte TileState = 255;                          // a farm cell: dug · wet · crop bits (255 not known)
    public string Blocks = "";                            // what blocked, in short words (reports)
    public bool NoWayEnd;                                 // the end's own value said no way (AIOutcomes.NoPath)
    public bool FarmAccessHold;                           // true when a FarmHold came from stand/nav access failure (not harm/no_hand)
    public (int x, int y)[] BlockTiles;                   // observed blocking tiles associated with an access/nav failure
    public FledFacts Fled;
}

public sealed class WayFail
{
    public int Id;
    public WayPlace Place; public WayReason Reason; public string Sub = "";
    public WayEvidence Ev = new WayEvidence();
    public float At;                                      // when its time began (realtime; the handling time)
    public float CheckedAt;                               // when its evidence was last compared (CheckSeconds)
    public long FirstUnix, LastUnix;                      // reports and saving only
    public int Count;
    public int Acts;                                      // the activities that noted it (bits)
    public string Words = "";                             // the words the failure was said with
    // PlanNone: the member's map revision and the session's best dig power when its way was last planned (a recheck is due when
    // either moved on), when it was last rechecked (-1 never). Not saved
    public int RecheckRev; public int RecheckTool = -1; public float RecheckAt = -1f;
    public int RecheckKeyRev = int.MinValue; public int RecheckKeyTool = int.MinValue;
    public HashSet<(int x, int y)> RecheckDone;
    public float ReleasedAt = -1f; public long ReleasedUnix; public string ReleasedBy = "";
    public bool Live => ReleasedBy == "";
}

public enum WayVerdictKind { Use, Skip, UseWithFact }
public struct WayVerdict
{
    public WayVerdictKind Kind; public WayFail Rec; public float ReleaseIn;   // seconds until it lets go by time (+∞: by its evidence only)
    public bool Skip => Kind == WayVerdictKind.Skip;
}

// what the asker knows now (the game side fills it from the member's own map; the tests make one)
public interface IWayNow
{
    float Now { get; }                                    // realtime — the move rules' clock
    long Unix { get; }
    (int x, int y) Body { get; }
    int Room { get; }
    bool InRange(int x, int y);
    byte MapCell(int x, int y);                           // WayRing.Unseen / Walk / Blocked
    byte MapWhy(int x, int y);                            // AIMapWhy code of a blocked cell
    int Tool { get; }                                     // -1 not known
    long Layer(int x, int y);                             // 0 not known
    int GroundAt(int x, int y);                           // -1 not known
    byte TileState(int x, int y);                         // 255 not known
}
// what the asker adds: the reasons asked about (null: all), a record-level exclusion predicate (null: none),
// the sub key of a place-less ask, the seed / act of a plot ask;
// Wherever: a fact read — a PlanNone meets wherever the body stands now; MinFails: for a choice the code makes, a walk or an act
// failed (Failed · ActFailed) fewer times than this is kept with its fact (0: left out at the first)
public struct WayAskFor { public Func<WayReason, bool> Reasons; public Func<WayFail, bool> Ignore; public string Sub; public int Seed; public string Act; public bool HasSeed; public bool Wherever; public int MinFails; }
// a knowledge that tells whether the body's cell was read (one that does not tell: known)
public interface IWayBodyKnown { bool BodyKnown { get; } }

// another clock over the same knowledge: the move rules ask with their own look's time
public sealed class WayNowAt : IWayNow
{
    readonly IWayNow _in; readonly float _now;
    public WayNowAt(IWayNow inner, float now) { _in = inner ?? WayNowNone.It; _now = now; }
    // the body is known: not WayNowNone, and a knowledge that tells (IWayBodyKnown) read it
    public static bool BodyKnown(IWayNow me) => me is WayNowAt a ? BodyKnown(a._in) : me != null && !(me is WayNowNone) && (!(me is IWayBodyKnown k) || k.BodyKnown);
    public float Now => _now; public long Unix => _in.Unix; public (int x, int y) Body => _in.Body; public int Room => _in.Room;
    public bool InRange(int x, int y) => _in.InRange(x, y); public byte MapCell(int x, int y) => _in.MapCell(x, y); public byte MapWhy(int x, int y) => _in.MapWhy(x, y);
    public int Tool => _in.Tool;
    public long Layer(int x, int y) => _in.Layer(x, y); public int GroundAt(int x, int y) => _in.GroundAt(x, y); public byte TileState(int x, int y) => _in.TileState(x, y);
}
// nothing known (no map, no body): what the move rules read when their facts carry no knowledge
public sealed class WayNowNone : IWayNow
{
    public static readonly WayNowNone It = new WayNowNone();
    public float Now => 0f; public long Unix => 0; public (int x, int y) Body => (0, 0); public int Room => 0;
    public bool InRange(int x, int y) => false; public byte MapCell(int x, int y) => WayRing.Unseen; public byte MapWhy(int x, int y) => AIMapWhy.Unknown;
    public int Tool => -1;
    public long Layer(int x, int y) => 0; public int GroundAt(int x, int y) => -1; public byte TileState(int x, int y) => 255;
}

public sealed class WayMemoryParams
{
    public const float DefaultFailSeconds = 45f;
    public const float DefaultStallSeconds = 60f;
    public const float DefaultThingSeconds = 120f;
    public const float DefaultHeadLostSeconds = 120f;
    public const float DefaultBlindNearSeconds = 90f;

    public float FailSeconds = DefaultFailSeconds;
    public float StallSeconds = DefaultStallSeconds;
    public float ThingSeconds = DefaultThingSeconds;
    public float ZeroStepSeconds = 120f;
    public float HeadLostSeconds = DefaultHeadLostSeconds;
    public float BlindNearSeconds = DefaultBlindNearSeconds;
    public float FloorSeconds = 120f;         // SideNone · DarkEnd hold this long before their evidence is read
    public float TripStopSeconds = 600f, FillKindOffSeconds = 600f, FarmSeconds = 120f, FarmAgainSeconds = 600f;
    public float PlanNoneSeconds = 180f;      // a way not found
    public float FillFailedSeconds = 600f;    // a cell not filled (sooner when its layers change; not loaded again)
    // the recheck of the ways not found (AIWayMemory.Targets.cs): a round every RecheckSeconds per member, at most RecheckSearches
    // searches a round (the game counts them), of the targets within RecheckTiles of the body (the decision window: past it a plan
    // is a first leg, no proof)
    public float RecheckSeconds = 5f; public int RecheckSearches = 3; public int RecheckTiles = AIWindowLeg.Radius;
    public float PlanNoneAgainSeconds = 5f;   // a way not found again from about the same place within this changes nothing
    public int SeenGain = 4;                  // SideNone · DarkEnd: more ring cells seen than this lets go
    public float CheckSeconds = 5f;           // a record's evidence is compared at most this often
    public int MaxLive = 512, MaxReleased = 256;
    public int CorridorCells = 64;            // a dead end's corridor: at most this many cells (the farthest from the body)
    public int CorridorRing = 1;              // … and the cells beside them
    public int SideRing = 8;                  // SideNone · DarkEnd · ground given up: the ring around the halt / the ground
    public int BlindTiles = 6;
    public float GroundTiles = 8f;
    public float GroundMergeTiles = 3f;
    public int DestRing = 8;
    public int FromTiles = 12;                // NoPath: the body moved off (FromRule Fixed12)
    public float StatsSeconds = 60f;
    public float ChoiceMovedTiles = 2f;       // a Choice record whose cell is farther than this from the asked one is another target's
    public int ChoiceMinFails = 2;            // the decision model's candidates: a walk or an act failed this often is left out
    public static readonly WayMemoryParams Default = new WayMemoryParams();
}

// the ring of a record: its cells and the member's map over them (a critter's block reads walkable: a critter walking by is no
// change of the ground)
public static class WayRing
{
    public const byte Unseen = 0, Walk = 1, Blocked = 2;
    public static List<(int x, int y)> Cells((int x, int y)[] at, int r)
    {
        var set = new HashSet<(int x, int y)>(); var l = new List<(int x, int y)>();
        if (at == null) return l;
        r = Math.Max(0, r);
        foreach (var c in at) for (int dy = -r; dy <= r; dy++) for (int dx = -r; dx <= r; dx++) set.Add((c.x + dx, c.y + dy));
        l.AddRange(set);
        l.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        return l;
    }
    public static byte State(IWayNow me, int x, int y)
    {
        byte s = me.MapCell(x, y);
        if (s == Blocked && me.MapWhy(x, y) == AIMapWhy.Critter) return Walk;
        return s == Walk || s == Blocked ? s : Unseen;
    }
    public static byte[] States(IWayNow me, List<(int x, int y)> cells)
    {
        var b = new byte[cells.Count];
        for (int i = 0; i < cells.Count; i++) b[i] = State(me, cells[i].x, cells[i].y);
        return b;
    }
    public static long Sig(byte[] states)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            h ^= (ulong)states.Length; h *= 1099511628211UL;
            foreach (var s in states) { h ^= s; h *= 1099511628211UL; }
            return (long)h;
        }
    }
    public static int Seen(byte[] states) { int n = 0; foreach (var s in states) if (s != Unseen) n++; return n; }
    // the evidence of a ring: its signature always; the cells' states too when counted (SideNone · DarkEnd)
    public static WayEvidence Of(IWayNow me, (int x, int y)[] at, int r, bool count, WayEvidence into = null)
    {
        var ev = into ?? new WayEvidence();
        var st = States(me, Cells(at, r));
        ev.RingAt = at; ev.RingTiles = r; ev.MapRing = Sig(st); ev.MapRingKnown = at != null && at.Length > 0; ev.SeenAt = Seen(st);
        if (count) ev.RingState = st;
        return ev;
    }
    // a dead end's corridor cells: the blocked cells beside them (8 around), counted by their reason
    public static byte[] EndWhy(IWayNow me, (int x, int y)[] corridor)
    {
        if (corridor == null || corridor.Length == 0) return null;
        var cells = new HashSet<(int x, int y)>(corridor); var seen = new HashSet<(int x, int y)>(); var n = new byte[AIMapWhy.MaxCode + 1];
        foreach (var c in corridor)
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                var p = (c.x + dx, c.y + dy);
                if (cells.Contains(p) || !seen.Add(p) || me.MapCell(p.Item1, p.Item2) != Blocked) continue;
                byte w = me.MapWhy(p.Item1, p.Item2); if (w > AIMapWhy.MaxCode) w = AIMapWhy.Unknown;
                if (n[w] < 255) n[w]++;
            }
        return n;
    }
    // a dead end held by something that may move: a critter, an object (someone else's door too) or a reason not known beside it
    public static bool ByThing(byte[] endWhy) => endWhy == null || endWhy[AIMapWhy.Unknown] > 0 || endWhy[AIMapWhy.Object] > 0 || endWhy[AIMapWhy.Critter] > 0;
    // … as the seed reads an old record: a blocked cell with no reason kept (a map saved before its reasons were kept) is ground; a
    // critter or an object (someone else's door too) still holds it by a thing; the corridor not found too
    public static bool SeedByThing(byte[] endWhy) => endWhy == null || endWhy[AIMapWhy.Object] > 0 || endWhy[AIMapWhy.Critter] > 0;
    public static string WhyText(byte[] endWhy)
    {
        if (endWhy == null) return "-";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < endWhy.Length && i <= AIMapWhy.MaxCode; i++) if (endWhy[i] > 0) sb.Append(AIMapWhy.Letter((byte)i)).Append(endWhy[i]);
        return sb.Length == 0 ? "0" : sb.ToString();
    }
}

public sealed partial class AIWayMemory
{
    public readonly WayMemoryParams P;
    public AIWayMemory(WayMemoryParams p = null) { P = p ?? WayMemoryParams.Default; }

    readonly List<WayFail> _live = new List<WayFail>();
    readonly List<WayFail> _released = new List<WayFail>();
    readonly Dictionary<int, WayFail> _byId = new Dictionary<int, WayFail>();
    readonly Dictionary<long, List<WayFail>> _cells = new Dictionary<long, List<WayFail>>();    // an exit's mouth cells, a tile without a radius
    readonly Dictionary<long, List<WayFail>> _blocks = new Dictionary<long, List<WayFail>>();   // 16-cell blocks a radius / ground covers
    readonly List<WayFail> _unplaced = new List<WayFail>();
    readonly Dictionary<string, List<WayFail>> _keys = new Dictionary<string, List<WayFail>>(StringComparer.Ordinal);   // the Choice records by key
    readonly List<WayFail> _zero = new List<WayFail>();
    readonly List<WayFail> _fled = new List<WayFail>();   // the places run away from (Core/AIWayMemory.Fled.cs)
    public int NextId = 1;
    public bool Dirty;                                    // a saved record changed since the last save
    public int Ver;                                       // +1 at every change
    public int Asks, Checks, QuickUse;
    public int ChestVer;                                  // +1 when a PlanNone, Failed, or ChestToolSeal of one cell (radius 0) is noted or let go (AIChestWay.Ver)
    static bool ChestKind(WayFail r) => (r.Reason == WayReason.PlanNone || r.Reason == WayReason.Failed || (r.Reason == WayReason.NoPath && r.Ev.ChestToolSeal)) && r.Place.Kind == WayPlaceKind.Tile && r.Place.R <= 0f;
    public double AskMs;                                  // the time the asks took (Ask · Facts · LiveWhere), ms
    static long Tick0() => System.Diagnostics.Stopwatch.GetTimestamp();
    void Took(long t0) { AskMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; }
    public Action<WayFail, bool> Noted;                   // (record, new)
    public Action<WayFail> Released;
    public IReadOnlyList<WayFail> Live => _live;
    public IReadOnlyList<WayFail> Tombs => _released;
    public WayFail ById(int id) => _byId.TryGetValue(id, out var r) && r.Live ? r : null;

    public const int BlockSize = 16;
    static long CellKey(int x, int y) => ((long)x << 32) ^ (uint)y;
    static long BlockKey(int x, int y) => CellKey(FloorDiv(x, BlockSize), FloorDiv(y, BlockSize));
    static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
    static void Add<K>(Dictionary<K, List<WayFail>> d, K k, WayFail r) { if (!d.TryGetValue(k, out var l)) d[k] = l = new List<WayFail>(); if (!l.Contains(r)) l.Add(r); }
    static void Remove<K>(Dictionary<K, List<WayFail>> d, K k, WayFail r) { if (d.TryGetValue(k, out var l)) { l.Remove(r); if (l.Count == 0) d.Remove(k); } }
    static IEnumerable<long> BlocksOf(in WayPlace p)
    {
        int r = (int)Math.Ceiling(p.R);
        int x0 = p.X - r, y0 = p.Y - r, x1 = p.X + r, y1 = p.Y + r;
        var l = new List<long>();
        for (int by = FloorDiv(y0, BlockSize); by <= FloorDiv(y1, BlockSize); by++) for (int bx = FloorDiv(x0, BlockSize); bx <= FloorDiv(x1, BlockSize); bx++) l.Add(CellKey(bx, by));
        return l;
    }
    void Index(WayFail r, bool add)
    {
        var p = r.Place;
        switch (p.Kind)
        {
            case WayPlaceKind.Exit: if (p.Mouth != null) foreach (var m in p.Mouth) { if (add) Add(_cells, CellKey(m.x, m.y), r); else Remove(_cells, CellKey(m.x, m.y), r); } break;
            case WayPlaceKind.Tile when p.R <= 0f: if (add) Add(_cells, CellKey(p.X, p.Y), r); else Remove(_cells, CellKey(p.X, p.Y), r); break;
            case WayPlaceKind.Tile: case WayPlaceKind.Ground: foreach (var k in BlocksOf(p)) { if (add) Add(_blocks, k, r); else Remove(_blocks, k, r); } break;
            case WayPlaceKind.Choice: if (add) Add(_keys, p.Key ?? "", r); else Remove(_keys, p.Key ?? "", r); break;
            default: if (add) _unplaced.Add(r); else _unplaced.Remove(r); break;
        }
        if (r.Reason == WayReason.ZeroStep) { if (add) _zero.Add(r); else _zero.Remove(r); }
        if (r.Reason == WayReason.Fled) { if (add) _fled.Add(r); else _fled.Remove(r); }
    }
    // the records a place may meet (its cells and blocks; a superset — Meets decides)
    List<WayFail> Near(in WayPlace at)
    {
        var l = new List<WayFail>(); var seen = new HashSet<WayFail>();
        void Take(List<WayFail> src) { if (src != null) foreach (var r in src) if (seen.Add(r)) l.Add(r); }
        switch (at.Kind)
        {
            case WayPlaceKind.Exit: if (at.Mouth != null) foreach (var m in at.Mouth) Take(_cells.TryGetValue(CellKey(m.x, m.y), out var cl) ? cl : null); break;
            case WayPlaceKind.Tile:
                Take(_cells.TryGetValue(CellKey(at.X, at.Y), out var tl) ? tl : null);
                Take(_blocks.TryGetValue(BlockKey(at.X, at.Y), out var bl) ? bl : null); break;
            case WayPlaceKind.Ground:
                foreach (var k in BlocksOf(at)) Take(_blocks.TryGetValue(k, out var gl) ? gl : null); break;
            case WayPlaceKind.Choice: Take(_keys.TryGetValue(at.Key ?? "", out var kl) ? kl : null); break;
            default: Take(_unplaced); break;
        }
        return l;
    }

    // Reasons considered by non-farm dig and fill queries (excludes zero-step and farm tile reasons).
    public static readonly Func<WayReason, bool> NonFarmDigReasons = r => r != WayReason.ZeroStep && !IsFarmTileReason(r) && r != WayReason.GroundMismatch;

    // ---- the reasons' table
    public static bool Directional(WayReason w) => w == WayReason.DeadEnd || w == WayReason.Loop || w == WayReason.DeadEndByThing || w == WayReason.ZeroStep;
    public static bool BlindOnly(WayReason w) => w == WayReason.BlindDigFail || w == WayReason.BlindDigNear;
    // let go only by evidence: saved and loaded again (a base plan's signature is of this session only: never saved)
    public static bool Reloads(WayReason w) => w == WayReason.DeadEnd || w == WayReason.Loop || w == WayReason.SideNone || w == WayReason.DarkEnd || w == WayReason.BlindDigFail
        || w == WayReason.NoPath || w == WayReason.GroundMismatch || w == WayReason.NoStand;
    // let go by their time alone (a PlanNone also by a way found to it: its caller's Release)
    public static bool TimeOnly(WayReason w) => w == WayReason.DeadEndByThing || w == WayReason.ExitGone || w == WayReason.Relost || w == WayReason.ArrivedNothing || w == WayReason.NavFailed
        || w == WayReason.Failed || w == WayReason.Stall || w == WayReason.HeadLost || w == WayReason.BlindDigNear || w == WayReason.FillKindOff || w == WayReason.ZeroStep || w == WayReason.PlanNone
        || w == WayReason.ActFailed;
    public float Cap(WayFail r)
    {
        switch (r.Reason)
        {
            case WayReason.DeadEndByThing: return P.ThingSeconds;
            case WayReason.ExitGone: case WayReason.Relost: case WayReason.ArrivedNothing: case WayReason.NavFailed: case WayReason.Failed: case WayReason.ActFailed: return P.FailSeconds;
            case WayReason.Stall: return P.StallSeconds;
            case WayReason.ZeroStep: return P.ZeroStepSeconds;
            case WayReason.HeadLost: return P.HeadLostSeconds;
            case WayReason.BlindDigNear: return P.BlindNearSeconds;
            case WayReason.TripStop: return P.TripStopSeconds;
            case WayReason.FillKindOff: return P.FillKindOffSeconds;
            case WayReason.PlanNone: return P.PlanNoneSeconds;
            case WayReason.FillFailed: return P.FillFailedSeconds;
            case WayReason.FarmNoChange: case WayReason.FarmHarm: case WayReason.FarmSize: case WayReason.FarmHold: return r.Count >= 2 ? P.FarmAgainSeconds : P.FarmSeconds;
        }
        return float.PositiveInfinity;
    }
    public float Floor(WayFail r) => r.Reason == WayReason.SideNone || r.Reason == WayReason.DarkEnd ? P.FloorSeconds : 0f;
    // seconds until it lets go by time (+∞: by its evidence only)
    public float ReleaseIn(WayFail r, float now)
    {
        float age = now - r.At, cap = Cap(r), fl = Floor(r);
        if (!float.IsPositiveInfinity(cap)) return Math.Max(0f, cap - age);
        if (age < fl) return fl - age;
        return float.PositiveInfinity;
    }

    // ---- matching
    static bool MouthMeet((int x, int y, int dir)[] a, (int x, int y, int dir)[] b, bool dir)
    {
        if (a == null || b == null) return false;
        foreach (var p in a) foreach (var q in b) if (p.x == q.x && p.y == q.y && (!dir || p.dir < 0 || q.dir < 0 || p.dir == q.dir)) return true;
        return false;
    }
    static int Cheb(int ax, int ay, int bx, int by) => Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by));
    static float Line(int ax, int ay, int bx, int by) => (float)Math.Sqrt((double)(ax - bx) * (ax - bx) + (double)(ay - by) * (ay - by));
    // the record's place meets the asked place (kind for kind; the blind dig records only a blind ask; a Choice the same key, its
    // cell within choiceTiles when both know one)
    public static bool PlaceMeets(WayFail r, in WayPlace at, float choiceTiles = 2f)
    {
        var p = r.Place;
        switch (at.Kind)
        {
            case WayPlaceKind.Exit: return p.Kind == WayPlaceKind.Exit && MouthMeet(at.Mouth, p.Mouth, Directional(r.Reason));
            case WayPlaceKind.Tile:
                if (BlindOnly(r.Reason) && !at.Blind) return false;
                return p.Kind == WayPlaceKind.Tile && Cheb(p.X, p.Y, at.X, at.Y) <= p.R;
            case WayPlaceKind.Ground: return p.Kind == WayPlaceKind.Ground && Line(p.X, p.Y, at.X, at.Y) <= p.R;
            case WayPlaceKind.Choice: return p.Kind == WayPlaceKind.Choice && p.Key == (at.Key ?? "") && (!p.HasCell || !at.HasCell || Cheb(p.X, p.Y, at.X, at.Y) <= choiceTiles);
            default: return p.Kind == WayPlaceKind.None && p.Key == (at.Key ?? "");
        }
    }
    // … and the record is about the asker's situation: a no-way judged for the body elsewhere (moved off into another space) is not this place's when the target is
    // in range now; out of range a no-way judged in range holds; a way not found from elsewhere (past its distance rule) is not
    // this place's for a choice the code makes (a fact read — Wherever — reads it wherever); with the body not known now nothing
    // has moved; another seed or act is another record
    bool Meets(WayFail r, in WayPlace at, IWayNow me, in WayAskFor extra)
    {
        if (r.Reason == WayReason.Fled) return false;
        if (extra.Reasons != null && !extra.Reasons(r.Reason)) return false;
        if (extra.Ignore != null && extra.Ignore(r)) return false;
        if (at.Kind == WayPlaceKind.None && r.Sub != (extra.Sub ?? "")) return false;
        if (!PlaceMeets(r, at, P.ChoiceMovedTiles)) return false;
        if (r.Reason == WayReason.GroundMismatch && extra.HasSeed && r.Ev.Seed >= 0 && extra.Seed != r.Ev.Seed) return false;
        if (extra.Act != null && (r.Reason == WayReason.FarmNoChange || r.Reason == WayReason.FarmHarm || r.Reason == WayReason.FarmSize || r.Reason == WayReason.FarmHold) && r.Sub != extra.Act) return false;
        if (r.Reason == WayReason.NoPath && !(extra.Wherever && r.Ev.ChestToolSeal) && me != null && r.Ev.FromKnown && WayNowAt.BodyKnown(me) && Moved(r, me)) return !me.InRange(r.Place.X, r.Place.Y) && r.Ev.InRange;
        if (r.Reason == WayReason.PlanNone && !extra.Wherever && me != null && r.Ev.FromKnown && WayNowAt.BodyKnown(me) && Moved(r, me)) return !me.InRange(r.Place.X, r.Place.Y) && r.Ev.InRange;
        return true;
    }
    // the body is off where a no-way was judged. Scaled: farther than max(6, an eighth of the way from there to the place);
    // Fixed12: farther than FromTiles and in another space (two known spaces that differ)
    bool Moved(WayFail r, IWayNow me) => MovedFrom(r.Ev, r.Place.X, r.Place.Y, me.Body, me.Room);
    bool MovedFrom(WayEvidence ev, int px, int py, (int x, int y) body, int room)
    {
        float d = Line(body.x, body.y, ev.From.x, ev.From.y);
        if (ev.FromRule == FromRule.Scaled) return d > Math.Max(6f, Line(ev.From.x, ev.From.y, px, py) / 8f);
        return d > P.FromTiles && ev.FromRoom != 0 && room != 0 && ev.FromRoom != room;
    }

    // ---- letting go
    // whether a live record lets go now, and by what (time, map, tool, plan, layer, ground, farm)
    bool LetsGo(WayFail r, IWayNow me, out string by) => LetsGoCore(r, me, false, out by);

    bool LetsGoCore(WayFail r, IWayNow me, bool readOnly, out string by)
    {
        by = "";
        float now = me.Now, age = now - r.At;
        if (age >= Cap(r)) { by = "time"; return true; }
        if (TimeOnly(r.Reason) || r.Reason == WayReason.Fled) return false;
        if (age < Floor(r)) return false;
        if (ToolRoseCore(r, me, readOnly)) { by = "tool"; return true; }
        if (now - r.CheckedAt < P.CheckSeconds) return false;
        if (!readOnly) { r.CheckedAt = now; Checks++; }
        return Changed(r, me, out by);
    }
    bool Changed(WayFail r, IWayNow me, out string by)
    {
        by = ""; var ev = r.Ev;
        switch (r.Reason)
        {
            case WayReason.SideNone: case WayReason.DarkEnd:
                if (ev.RingState == null || ev.RingAt == null) return false;
                {
                    var now = WayRing.States(me, WayRing.Cells(ev.RingAt, ev.RingTiles));
                    if (now.Length != ev.RingState.Length) return false;
                    int gain = 0, flips = 0;
                    for (int i = 0; i < now.Length; i++)
                    {
                        byte a = ev.RingState[i], b = now[i];
                        if (a == WayRing.Unseen && b != WayRing.Unseen) gain++;
                        else if (a != WayRing.Unseen && b != WayRing.Unseen && a != b) flips++;
                    }
                    if (gain > P.SeenGain || flips > 0) { by = "map"; return true; }
                }
                return false;
            case WayReason.FillFailed:
                if (ev.LayerKnown) { long l = me.Layer(r.Place.X, r.Place.Y); if (l != 0 && l != ev.Layer) { by = "layer"; return true; } }
                return false;
            case WayReason.GroundMismatch:
                if (ev.Grounds != null) foreach (var g in ev.Grounds) { int now = me.GroundAt(g.x, g.y); if (now >= 0 && now != g.ground) { by = "ground"; return true; } }
                return false;
            case WayReason.FarmNoChange: case WayReason.FarmHarm: case WayReason.FarmSize: case WayReason.FarmHold:
                if (ev.TileState != 255) { byte t = me.TileState(r.Place.X, r.Place.Y); if (t != 255 && t != ev.TileState) { by = "farm"; return true; } }
                return false;
        }
        if (ev.MapRingKnown && ev.RingAt != null && WayRing.Sig(WayRing.States(me, WayRing.Cells(ev.RingAt, ev.RingTiles))) != ev.MapRing) { by = "map"; return true; }
        return false;
    }
    // the session's best dig power seen (the power read goes to and fro between the hand and a remembered bonus; the best does
    // not): every reading of the tool goes through SeeTool first
    public int ToolHigh = -1;
    public int SeeTool(int raw) => ToolHigh = Math.Max(ToolHigh, raw);
    // a record planned with a dig power below the best one held since (asked at every look, before the evidence's gap)
    bool ToolRose(WayFail r, IWayNow me) => ToolRoseCore(r, me, false);
    bool ToolRoseCore(WayFail r, IWayNow me, bool readOnly)
    {
        if (r.Ev.ChestToolSeal)
            return me.Tool >= 0 && me.Tool > r.Ev.NeedDamage;
        if (r.Ev.Tool < 0) return false;
        int best = readOnly ? Math.Max(ToolHigh, me.Tool) : SeeTool(me.Tool);
        return best >= 0 && best > r.Ev.Tool;
    }
    void Let(WayFail r, string by, float now, long unix)
    {
        if (!r.Live) return;
        _live.Remove(r); Index(r, false);
        r.ReleasedAt = now; r.ReleasedUnix = unix; r.ReleasedBy = by ?? "clear";
        _released.Add(r); if (ChestKind(r)) ChestVer++;
        // past MaxReleased the earliest tombstone of a reason not loaded again goes first (the saved reasons' ones are kept longer)
        while (_released.Count > P.MaxReleased)
        {
            int i = _released.FindIndex(x => !Reloads(x.Reason)); if (i < 0) i = 0;
            var old = _released[i]; _released.RemoveAt(i); _byId.Remove(old.Id);
        }
        Ver++; if (Reloads(r.Reason)) Dirty = true;
        Released?.Invoke(r);
    }
    // the time-capped records whose time passed become tombstones
    public void Sweep(float now, long unix)
    {
        List<WayFail> gone = null;
        foreach (var r in _live) if (now - r.At >= Cap(r)) (gone ?? (gone = new List<WayFail>())).Add(r);
        if (gone != null) foreach (var r in gone) Let(r, "time", now, unix);
    }

    // Removes all non-persistent (time-capped) records and tombstones while keeping evidence-persisted rows intact.
    public int DropTimeCapped()
    {
        int dropped = 0;
        for (int i = _live.Count - 1; i >= 0; i--)
        {
            var r = _live[i];
            if (Reloads(r.Reason)) continue;
            _live.RemoveAt(i);
            Index(r, false);
            _byId.Remove(r.Id);
            if (ChestKind(r)) ChestVer++;
            dropped++;
        }
        for (int i = _released.Count - 1; i >= 0; i--)
        {
            var r = _released[i];
            if (Reloads(r.Reason)) continue;
            _released.RemoveAt(i);
            _byId.Remove(r.Id);
            dropped++;
        }
        _saySpot = null;
        LastGate = false;
        DropDanger();
        if (dropped > 0) Ver++;
        return dropped;
    }

    // ---- noting
    // the live record of the same key: the place (an exit's mouth cells meet — the way out too for a directional reason; ground
    // within GroundMergeTiles; a Choice of the same key within ChoiceMovedTiles, which takes the new cell), the reason and the sub key
    WayFail Same(in WayPlace at, WayReason why, string sub)
    {
        var near = at.Kind == WayPlaceKind.Ground ? Near(WayPlace.Ground(at.X, at.Y, P.GroundMergeTiles)) : Near(at);
        foreach (var r in near)
        {
            if (r.Reason != why || r.Sub != sub || r.Place.Kind != at.Kind) continue;
            switch (at.Kind)
            {
                case WayPlaceKind.Exit: if (MouthMeet(at.Mouth, r.Place.Mouth, Directional(why))) return r; break;
                case WayPlaceKind.Tile: if (r.Place.X == at.X && r.Place.Y == at.Y) return r; break;
                case WayPlaceKind.Ground: if (Line(r.Place.X, r.Place.Y, at.X, at.Y) <= P.GroundMergeTiles) return r; break;
                case WayPlaceKind.Choice: if (PlaceMeets(r, at, P.ChoiceMovedTiles)) return r; break;
                default: if (r.Place.Key == (at.Key ?? "")) return r; break;
            }
        }
        return null;
    }
    public WayFail Note(in WayPlace at, WayReason why, string sub, WayEvidence ev, int act, string words, float now, long unix)
    {
        if (why == WayReason.None || !at.Some) return null;
        sub = sub ?? ""; words = words ?? "";
        var same = Same(at, why, sub);
        if (same != null && now - same.At >= Cap(same)) { Let(same, "time", now, unix); same = null; }
        if (same != null)
        {
            same.Count++; same.LastUnix = unix; same.Acts |= act; same.Ev = ev ?? new WayEvidence(); same.Words = words; same.At = now; same.CheckedAt = now;
            if (at.Kind == WayPlaceKind.Exit)
            {
                var m = new List<(int x, int y, int dir)>(same.Place.Mouth ?? new (int, int, int)[0]);
                bool grew = false; foreach (var c in at.Mouth) if (!m.Contains(c)) { m.Add(c); grew = true; }
                if (grew) { Index(same, false); same.Place.Mouth = m.ToArray(); Index(same, true); }
            }
            if (at.Kind == WayPlaceKind.Choice && at.HasCell) { same.Place.X = at.X; same.Place.Y = at.Y; same.Place.HasCell = true; }
            Ver++; if (Reloads(why)) Dirty = true; if (ChestKind(same)) ChestVer++;
            Noted?.Invoke(same, false);
            return same;
        }
        Sweep(now, unix);
        while (_live.Count >= P.MaxLive)
        {
            WayFail old = null; foreach (var r in _live) if (old == null || r.LastUnix < old.LastUnix || r.LastUnix == old.LastUnix && r.Id < old.Id) old = r;
            Let(old, "over", now, unix);
        }
        var rec = new WayFail { Id = NextId++, Place = at, Reason = why, Sub = sub, Ev = ev ?? new WayEvidence(), At = now, CheckedAt = now, FirstUnix = unix, LastUnix = unix, Count = 1, Acts = act, Words = words };
        if (rec.Place.Kind == WayPlaceKind.Exit) rec.Place.Mouth = (at.Mouth ?? new (int, int, int)[0]).Clone() as (int, int, int)[];
        _live.Add(rec); _byId[rec.Id] = rec; Index(rec, true);
        Ver++; if (Reloads(why)) Dirty = true; if (ChestKind(rec)) ChestVer++;
        Noted?.Invoke(rec, true);
        return rec;
    }
    // a new record as it is (no record of the same key looked for — the places fled keep their own rule of the same spot)
    WayFail Insert(in WayPlace at, WayReason why, WayEvidence ev, float now, long unix)
    {
        var rec = new WayFail { Id = NextId++, Place = at, Reason = why, Ev = ev ?? new WayEvidence(), At = now, CheckedAt = now, FirstUnix = unix, LastUnix = unix, Count = 0 };
        _live.Add(rec); _byId[rec.Id] = rec; Index(rec, true); Ver++;
        return rec;
    }
    // the record's time starts again now (the failure handled now)
    public void Touch(int id, float now) { var r = ById(id); if (r != null) { r.At = now; r.CheckedAt = now; Ver++; } }
    // let go the live records at a place that `which` names (null: all) — returns how many
    public int Release(in WayPlace at, Func<WayFail, bool> which, string by, float now, long unix)
    {
        int n = 0;
        foreach (var r in Near(at)) if (r.Live && PlaceMeets(r, at, P.ChoiceMovedTiles) && (which == null || which(r))) { Let(r, by, now, unix); n++; }
        return n;
    }
    public bool Release(WayFail r, string by, float now, long unix) { if (r == null || !r.Live) return false; Let(r, by, now, unix); return true; }
    // a zero-step record lets go once the body stands on another cell than the one it was made on
    public void BodyAt((int x, int y) cell, float now, long unix)
    {
        if (_zero.Count == 0) return;
        foreach (var r in _zero.ToArray()) if (r.Ev.FromKnown && !r.Ev.From.Equals(cell) || now - r.At >= Cap(r)) Let(r, now - r.At >= Cap(r) ? "time" : "body", now, unix);
    }

    // ---- asking
    // the latest live record that meets the place (those that let go now become tombstones on the way)
    public WayFail Find(in WayPlace at, IWayNow me, WayAskFor extra = default)
    {
        WayFail best = null; var gone = new List<(WayFail r, string by)>();
        foreach (var r in Near(at))
        {
            if (!r.Live || !Meets(r, at, me, extra)) continue;
            if (LetsGo(r, me, out string by)) { gone.Add((r, by)); continue; }
            if (best == null || r.At > best.At || r.At == best.At && r.Id > best.Id) best = r;
        }
        foreach (var g in gone) Let(g.r, g.by, me.Now, me.Unix);
        return best;
    }
    static int VerdictRank(WayVerdictKind k) => k == WayVerdictKind.Skip ? 2 : k == WayVerdictKind.UseWithFact ? 1 : 0;

    bool BetterVerdict(in WayVerdict a, in WayVerdict b)
    {
        int ra = VerdictRank(a.Kind), rb = VerdictRank(b.Kind);
        if (ra != rb) return ra > rb;
        if (a.Rec == null) return false;
        if (b.Rec == null) return true;
        bool infA = float.IsPositiveInfinity(Cap(a.Rec)), infB = float.IsPositiveInfinity(Cap(b.Rec));
        if (infA != infB) return infA;
        if (a.ReleaseIn != b.ReleaseIn) return a.ReleaseIn > b.ReleaseIn;
        if (a.Rec.At != b.Rec.At) return a.Rec.At > b.Rec.At;
        return a.Rec.Id > b.Rec.Id;
    }

    WayVerdict AskPlace(WayChooser who, in WayPlace at, IWayNow me, in WayAskFor extra, int minFails, bool noSkip)
        => AskPlaceCore(who, at, me, extra, minFails, noSkip, false);

    WayVerdict AskPlaceCore(WayChooser who, in WayPlace at, IWayNow me, in WayAskFor extra, int minFails, bool noSkip, bool readOnly)
    {
        var best = new WayVerdict { Kind = WayVerdictKind.Use };
        List<(WayFail r, string by)> gone = null;
        foreach (var r in Near(at))
        {
            if (!r.Live || !Meets(r, at, me, extra)) continue;
            if (LetsGoCore(r, me, readOnly, out string by))
            {
                if (!readOnly) (gone ?? (gone = new List<(WayFail, string)>())).Add((r, by));
                continue;
            }
            var v = JudgeRecord(who, r, me, minFails, noSkip);
            if (BetterVerdict(v, best)) best = v;
        }
        if (!readOnly && gone != null) foreach (var g in gone) Let(g.r, g.by, me.Now, me.Unix);
        return best;
    }

    public WayVerdict Ask(WayChooser who, in WayPlace at, IWayNow me, WayAskFor extra = default)
    {
        Asks++; long t0 = Tick0();
        var v = AskPlace(who, at, me, extra, extra.MinFails, false);
        Took(t0);
        return v;
    }

    // Read-only verdict query matching Ask without mutating counters, timestamps, tombstones, version, or release callbacks.
    public WayVerdict PeekAsk(WayChooser who, in WayPlace at, IWayNow me, WayAskFor extra = default)
        => AskPlaceCore(who, at, me, extra, extra.MinFails, false, true);

    public static (List<(int id, int x, int y)> live, List<Exception> errors) CaptureNoPaths(AIWayMemory mem, IWayNow now)
    {
        List<Exception> errors = null;
        var live = new List<(int, int, int)>();
        foreach (var r in mem.Live)
        {
            if (r == null || !r.Live || r.Id <= 0 || r.Reason != WayReason.NoPath || r.Place.Kind != WayPlaceKind.Tile || r.Place.R != 0) continue;
            var ev = r.Ev;
            if (ev == null || !ev.MapRingKnown || ev.RingAt == null || ev.RingAt.Length != 1
                || ev.RingAt[0].x != r.Place.X || ev.RingAt[0].y != r.Place.Y || ev.RingTiles != mem.P.DestRing) continue;
            try
            {
                var filter = new WayAskFor { Reasons = why => why == WayReason.NoPath, Ignore = other => other.Id != r.Id };
                if (mem.PeekAsk(WayChooser.Named, r.Place, now, filter).Rec?.Id == r.Id)
                    live.Add((r.Id, r.Place.X, r.Place.Y));
            }
            catch (Exception e) { (errors ??= new List<Exception>()).Add(e); }
        }
        return (live, errors);
    }

    // Read-only extraction of a peer's live in-base NoPath, GroundMismatch, and NoStand records without mutating memory state.
    public static (PeerBaseLive live, List<Exception> errors) CaptureBaseLive(
        AIWayMemory mem,
        IWayNow peerNow,
        Func<int, int, int> baseIndexAt,
        Func<string, string> normalizeSeed = null)
    {
        var res = new PeerBaseLive();
        if (mem == null || baseIndexAt == null || mem.Live.Count == 0) return (res, null);
        List<Exception> errors = null;
        foreach (var r in mem.Live)
        {
            if (r == null || !r.Live || r.Id <= 0 || r.Place.Kind != WayPlaceKind.Tile) continue;
            if (r.Reason == WayReason.NoPath)
            {
                if (r.Place.R != 0 || baseIndexAt(r.Place.X, r.Place.Y) < 0) continue;
                var ev = r.Ev;
                if (ev == null || !ev.MapRingKnown || ev.RingAt == null || ev.RingAt.Length != 1
                    || ev.RingAt[0].x != r.Place.X || ev.RingAt[0].y != r.Place.Y || ev.RingTiles != mem.P.DestRing) continue;
                if (peerNow == null) continue;
                try
                {
                    var filter = new WayAskFor { Reasons = why => why == WayReason.NoPath, Ignore = other => other.Id != r.Id };
                    if (mem.PeekAsk(WayChooser.Named, r.Place, peerNow, filter).Rec?.Id == r.Id)
                        res.NoPath.Add((r.Id, r.Place.X, r.Place.Y));
                }
                catch (Exception e) { (errors ??= new List<Exception>()).Add(e); }
            }
            else if (r.Reason == WayReason.GroundMismatch)
            {
                string rawSeed = r.Sub ?? "";
                string seed = normalizeSeed != null ? (normalizeSeed(rawSeed) ?? "") : rawSeed;
                var ev = r.Ev;
                if (ev?.Grounds != null && ev.Grounds.Length > 0)
                {
                    foreach (var g in ev.Grounds)
                    {
                        int b = baseIndexAt(g.x, g.y);
                        if (b < 0) continue;
                        res.FarmGm.Add((g.x, g.y, seed, b, g.ground));
                    }
                }
                else
                {
                    int b = baseIndexAt(r.Place.X, r.Place.Y);
                    if (b >= 0) res.FarmGm.Add((r.Place.X, r.Place.Y, seed, b, -1));
                }
            }
            else if (r.Reason == WayReason.NoStand)
            {
                int b = baseIndexAt(r.Place.X, r.Place.Y);
                if (b < 0 || peerNow == null) continue;
                try
                {
                    var filter = new WayAskFor { Reasons = why => why == WayReason.NoStand, Ignore = other => other.Id != r.Id };
                    if (mem.PeekAsk(WayChooser.Named, r.Place, peerNow, filter).Rec?.Id == r.Id)
                        res.FarmNs.Add((r.Place.X, r.Place.Y, b));
                }
                catch (Exception e) { (errors ??= new List<Exception>()).Add(e); }
            }
        }
        return (res, errors);
    }

    sealed class SealCheckNow : IWayNow, IWayBodyKnown
    {
        readonly IWayNow _in;
        readonly int _tool;
        public SealCheckNow(IWayNow inner, int tool) { _in = inner ?? WayNowNone.It; _tool = tool; }
        public bool BodyKnown => false;
        public float Now => _in.Now;
        public long Unix => _in.Unix;
        public (int x, int y) Body => (0, 0);
        public int Room => 0;
        public bool InRange(int x, int y) => false;
        public byte MapCell(int x, int y) => _in.MapCell(x, y);
        public byte MapWhy(int x, int y) => _in.MapWhy(x, y);
        public int Tool => _tool;
        public long Layer(int x, int y) => _in.Layer(x, y);
        public int GroundAt(int x, int y) => _in.GroundAt(x, y);
        public byte TileState(int x, int y) => _in.TileState(x, y);
    }

    // Read-only extraction of outside-base ChestToolSeal records from a member's AIWayMemory without mutating memory state.
    public static (List<(int x, int y, long unix, int needDamage, int testedDamage)> seals, List<Exception> errors) CaptureChestToolSeals(
        AIWayMemory mem,
        IWayNow peerNow,
        int myPlannedDamage,
        Func<int, int, bool> isInBase = null)
    {
        var seals = new List<(int x, int y, long unix, int needDamage, int testedDamage)>();
        if (mem == null || mem.Live.Count == 0 || peerNow == null) return (seals, null);
        List<Exception> errors = null;
        var checkNow = new SealCheckNow(peerNow, myPlannedDamage);
        foreach (var r in mem.Live)
        {
            if (r == null || !r.Live || r.Id <= 0 || r.Reason != WayReason.NoPath || r.Place.Kind != WayPlaceKind.Tile || r.Place.R > 0f) continue;
            var ev = r.Ev;
            if (ev == null || !ev.ChestToolSeal) continue;
            if (isInBase != null && isInBase(r.Place.X, r.Place.Y)) continue;
            if (myPlannedDamage >= 0 && myPlannedDamage > ev.NeedDamage) continue;
            try
            {
                var filter = new WayAskFor { Reasons = why => why == WayReason.NoPath, Ignore = other => other.Id != r.Id, Wherever = true };
                if (mem.PeekAsk(WayChooser.Named, r.Place, checkNow, filter).Rec?.Id == r.Id)
                    seals.Add((r.Place.X, r.Place.Y, r.LastUnix, ev.NeedDamage, ev.Tool));
            }
            catch (Exception e) { (errors ??= new List<Exception>()).Add(e); }
        }
        return (seals, errors);
    }

    // the latest live record that meets a place by its time at `now` alone (nothing let go, no evidence read) — MoveRunState.WayLeftOut, read by the tests
    public WayFail Peek(in WayPlace at, float now)
    {
        WayFail best = null;
        foreach (var r in Near(at)) if (r.Live && r.Reason != WayReason.Fled && PlaceMeets(r, at) && now - r.At < Cap(r) && (best == null || r.At > best.At || r.At == best.At && r.Id > best.Id)) best = r;
        return best;
    }
    // the live records that meet `which` (their release looked at first)
    public List<WayFail> LiveWhere(Func<WayFail, bool> which, IWayNow me)
    {
        long t0 = Tick0(); var l = new List<WayFail>(); var gone = new List<(WayFail r, string by)>();
        foreach (var r in _live)
        {
            if (which != null && !which(r)) continue;
            if (LetsGo(r, me, out string by)) { gone.Add((r, by)); continue; }
            l.Add(r);
        }
        foreach (var g in gone) Let(g.r, g.by, me.Now, me.Unix);
        Took(t0);
        return l;
    }
    public List<WayFail> PeekLiveWhere(Func<WayFail, bool> which, IWayNow me)
    {
        var live = new List<WayFail>();
        foreach (var r in _live)
            if ((which == null || which(r)) && !LetsGoCore(r, me, readOnly: true, out _)) live.Add(r);
        return live;
    }
    // the facts of a place: its live records and its tombstones, the latest first
    public List<WayFail> Facts(in WayPlace at, IWayNow me, int max = 4)
    {
        long t0 = Tick0(); var l = new List<WayFail>();
        foreach (var r in Near(at)) if (r.Live && r.Reason != WayReason.Fled && PlaceMeets(r, at)) { if (LetsGo(r, me, out string by)) Let(r, by, me.Now, me.Unix); else l.Add(r); }
        foreach (var r in _released) if (r.Reason != WayReason.Fled && PlaceMeets(r, at)) l.Add(r);
        l.Sort((a, b) => b.LastUnix != a.LastUnix ? b.LastUnix.CompareTo(a.LastUnix) : b.Id.CompareTo(a.Id));
        if (l.Count > max) l.RemoveRange(max, l.Count - max);
        Took(t0);
        return l;
    }
}

// a fact of the memory as the reports read it (AIWayLayer.FactsFor)
public struct WayFact
{
    public WayReason Reason; public WayPlace Place; public string Words; public long FirstUnix, LastUnix, ReleasedUnix; public int Count, Acts; public bool Live; public string Changed;
    public static WayFact Of(WayFail r) => new WayFact { Reason = r.Reason, Place = r.Place, Words = r.Words, FirstUnix = r.FirstUnix, LastUnix = r.LastUnix, ReleasedUnix = r.ReleasedUnix, Count = r.Count, Acts = r.Acts, Live = r.Live, Changed = r.Live ? "" : r.ReleasedBy };
}

public sealed class PeerBaseLive
{
    public readonly List<(int id, int x, int y)> NoPath = new List<(int, int, int)>();
    // Transient groundId is used outside Enter(peer) to filter ground changes in the reporter's view and is not serialized.
    public readonly List<(int x, int y, string seed, int baseIdx, int groundId)> FarmGm = new List<(int, int, string, int, int)>();
    public readonly List<(int x, int y, int baseIdx)> FarmNs = new List<(int, int, int)>();
    public bool Empty => NoPath.Count == 0 && FarmGm.Count == 0 && FarmNs.Count == 0;
}

public sealed class PeerBaseLivePayload
{
    public int ActiveBase;
    public readonly Dictionary<string, PeerBaseLive> Peers = new Dictionary<string, PeerBaseLive>(StringComparer.Ordinal);
}
