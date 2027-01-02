// AIFarExplore (Core) — the far exploration's pure rules: with nothing new near, walk over remembered ground to a far edge of the seen map.
//   FarExploreLook    from the body's tile: the distance map (AIHomeMap) over the walked ground round the danger zones, the ends (a
//                     walked tile beside an unseen one) by steps, the route to one, and the ores remembered in the blocks it passed —
//                     all in slices (Step · OreStep)
//   FarExploreRules   what is left of the ends (the failure memory, the blocked spots, which zones are given up in turn), which end is
//                     taken (the goal's angle, the model's direction, the deep thought's angle, the mates' destinations), the blocked spots'
//                     growth, the walk's legs, when a result is no longer good, the goal's "angle:N"
//   FarExploreBook    one member's choosing: the goal's and the deep thought's angle, the question out, why and when the next one may go, the
//                     last pick, the blocked spots, what happened
//   FarExploreJson    the side value obs_facts.far_explore, the question's body and its answer
// Directions are seen from the base point: 0 north (y grows), clockwise, eight of 45 degrees.
// Unity-free (core-tests FE). The game side is AIFarExplore.cs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Mathematics;

/// <summary>A walked tile beside an unseen one, and the steps to it from where the search began.</summary>
public struct FarEnd
{
    public int X, Y, Steps;
    public FarEnd(int x, int y, int steps) { X = x; Y = y; Steps = steps; }
}

public enum FarZoneKind { Avoid, Fled, Down, Block }
public struct FarZone
{
    public int X, Y, R; public FarZoneKind Kind;
    public FarZone(int x, int y, int r, FarZoneKind kind) { X = x; Y = y; R = r; Kind = kind; }
    public bool Same(FarZone o) => X == o.X && Y == o.Y && R == o.R && Kind == o.Kind;
}

/// <summary>What the member has for a far destination now. Zero: no end is reached; ZoneShut: only the danger zones keep it from one;
/// Resting: every end left out by a failure that lets go in time.</summary>
public enum FarFound { None, Searching, Asking, Ready, Zero, ZoneShut, Resting, Error }

/// <summary>The far exploration as the move rules see it at one look (null: not an exploration step).</summary>
public sealed class FarMoveFacts
{
    public FarFound Found;
    public bool GoalAngle, GoalArrived;     // the goal names a direction; its first far destination was reached
    public bool Held, Stay;                 // a destination is held (its walk runs or was cut); it is kept until reached, whatever exits come up
    public string Off = "";                 // why the held destination is let go now ("" kept)
    public int WalkLeft = -1;               // the steps left of the far walk that runs (-1: none runs)
    public IReadOnlyList<(int x, int y)> Exits;   // the new exits known when it was left for
}

public sealed class FarExploreLook
{
    private readonly Func<int, int, bool> _seen, _door;
    private readonly Func<int, int, int> _cost;
    private readonly (int x, int y, int r)[] _zones;
    private readonly AIHomeMap _map;
    private readonly AIBoatSearch.BoatGlobalMap _boat;
    private readonly Func<int, int, bool> _water;
    public List<bool> RouteOnBoat { get; private set; }
    private int Distance(int x, int y) => _boat?.DistAt(x, y) ?? _map.DistAt(x, y);
    private readonly List<(int x, int y)> _unseen = new List<(int x, int y)>();
    private readonly HashSet<long> _endKeys = new HashSet<long>();
    private bool _mapDone;
    private int _at, _oreAt;
    private IReadOnlyList<int2> _oreTiles = new int2[0];

    public (int x, int y) Start { get; }
    public bool Done { get; private set; }
    public List<FarEnd> Ends { get; } = new List<FarEnd>();
    /// <summary>A walked tile lay in a danger zone and was not entered.</summary>
    public bool ZoneShut { get; private set; }
    public int Tiles => _boat?.Tiles ?? _map.Tiles;
    public long Bytes => _boat?.Bytes ?? _map.Bytes;
    public bool HasMap => _boat != null ? _boat.Tiles > 0 : _map.HasSource;
    public bool HasBoat { get; }
    public bool RidingBoat { get; }
    public bool OresDone { get; private set; }
    public int OreCells { get; private set; }
    public Dictionary<(int dir, string item), (int n, int near)> Ores { get; } = new Dictionary<(int dir, string item), (int n, int near)>();

    /// <param name="seen">the member's map knows the tile</param>
    /// <param name="cost">the walk's cost of a tile (&lt; 0 no way); every open one counts as one step</param>
    /// <param name="door">a door tile: walked through, never an end</param>
    public FarExploreLook((int x, int y) start, Func<int, int, bool> seen, Func<int, int, int> cost, Func<int, int, bool> door,
        (int x, int y, int r)[] zones, AIHomeMap.BlockPool pool = null, AIBoatSearch.Options boat = null)
    {
        Start = start; _seen = seen; _cost = cost; _door = door; _zones = zones;
        if (boat != null)
        {
            HasBoat = boat.HasBagBoat;
            RidingBoat = boat.RidingBoat;
            _water = boat.Water;
            _boat = new AIBoatSearch.BoatGlobalMap(start, CostOf, boat, int.MaxValue, (x, y) => CostOf(x, y) >= 0);
        }
        else
        {
            _map = new AIHomeMap(CostOf, int.MaxValue, pool);
            _map.Begin(start);
        }
    }

    private int CostOf(int x, int y)
    {
        if (x != Start.x || y != Start.y)
        {
            if (!_seen(x, y)) { _unseen.Add((x, y)); return -1; }
            if (_cost(x, y) < 0 && _water?.Invoke(x, y) != true) return -1;
            if (AITravelRules.AvoidTileBlocked(_zones, x, y, Start.x, Start.y)) { ZoneShut = true; return -1; }
        }
        return 1;
    }
    private static long Key(int x, int y) => ((long)x << 32) ^ (uint)y;

    /// <summary>Up to `units` more of the work; true when the ends are there.</summary>
    public bool Step(int units)
    {
        if (Done) return true;
        if (!_mapDone) { _mapDone = _boat?.Step(units) ?? _map.Step(units); return false; }
        for (; units > 0 && _at < _unseen.Count; units--) EndsBeside(_unseen[_at++]);
        if (_at < _unseen.Count) return false;
        Ends.Sort((a, b) => a.Steps != b.Steps ? a.Steps.CompareTo(b.Steps) : a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        _unseen.Clear(); _unseen.TrimExcess(); _endKeys.Clear();
        Done = true;
        return true;
    }
    private static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
    // (the tile the search began on is no end: there is nothing to walk to)
    private void EndsBeside((int x, int y) u)
    {
        if (_seen(u.x, u.y)) return;
        for (int d = 0; d < 4; d++)
        {
            int x = u.x + Dx[d], y = u.y + Dy[d], steps = Distance(x, y);
            if (steps == AIHomeMap.None || steps == 0 || _door(x, y)) continue;
            if (_endKeys.Add(Key(x, y))) Ends.Add(new FarEnd(x, y, steps));
        }
    }

    /// <summary>The steps to a tile (-1: not reached, or the map was given back).</summary>
    public int StepsTo(int x, int y) { int d = Distance(x, y); return d == AIHomeMap.None ? -1 : d; }
    /// <summary>The way from beside the start to the tile, the tile included; null: none, or the map was given back.</summary>
    public List<int2> Route(int x, int y)
    {
        if (_boat != null)
        {
            var result = _boat.Route(x, y);
            RouteOnBoat = result?.pathOnBoat;
            return result?.path.ConvertAll(t => new int2(t.x, t.y));
        }
        if (!_map.HasSource || StepsTo(x, y) <= 0) return null;
        var way = new List<(int x, int y)>();
        if (_map.Leg((x, y), int.MaxValue, way, out _, out bool reached) != AIHomeMap.Answer.Ready || !reached) return null;
        var route = new List<int2>(way.Count);
        for (int i = way.Count - 2; i >= 0; i--) route.Add(new int2(way[i].x, way[i].y));   // the last of `way` is the start
        route.Add(new int2(x, y));
        return route;
    }
    /// <summary>The remembered ore tiles to count (OreStep), from the start.</summary>
    public void CountOres(IReadOnlyList<int2> tiles) { _oreTiles = tiles; _oreAt = 0; OreCells = 0; OresDone = false; Ores.Clear(); }
    /// <summary>The distance map's blocks go back to the pool; the ends and the ores stay.</summary>
    public void Release() { _boat?.Release(); _map?.Release(); }

    /// <summary>Counts `cells` more of the ore tiles by their direction; true when all were counted.</summary>
    public bool OreStep(int cells, Func<int, int, string> oreAt, (int x, int y) basePoint)
    {
        for (; cells > 0 && _oreAt < _oreTiles.Count; cells--)
        {
            int x = _oreTiles[_oreAt].x, y = _oreTiles[_oreAt].y;
            _oreAt++; OreCells++;
            string item = oreAt(x, y);
            if (string.IsNullOrEmpty(item)) continue;
            double d = FarExploreRules.Dist(x, y, basePoint.x, basePoint.y);
            if (d <= FarExploreRules.OreBaseTiles) continue;
            var k = (FarExploreRules.Dir(basePoint, x, y), item);
            int near = (int)Math.Round(d);
            Ores[k] = Ores.TryGetValue(k, out var o) ? (o.n + 1, Math.Min(o.near, near)) : (1, near);
        }
        if (_oreAt >= _oreTiles.Count) OresDone = true;
        return OresDone;
    }
}

/// <summary>A failure near an end. Dark: walked to and still an end (let go when its surroundings are seen, not by time).</summary>
public struct FarFail { public int X, Y; public bool Dark; public FarFail(int x, int y, bool dark) { X = x; Y = y; Dark = dark; } }

/// <summary>A spot the far walk could not pass, or was pushed back from (Fled).</summary>
public sealed class FarBlock
{
    public int X, Y, Mult = 1, Dir = -1;
    public float Until; public long Unix; public bool Fled;
    public int R => FarExploreRules.BlockTiles * Mult;
}

public enum FarSettleKind { Ends, SearchAgain, Resting, Zero, ZoneShut }
public sealed class FarSettled
{
    public FarSettleKind Kind; public int Level;       // SearchAgain: the zone level to search with
    public List<FarEnd> Left = new List<FarEnd>();     // Ends: by steps
    public List<FarFail> Kept = new List<FarFail>();   // SearchAgain: the failures that left an end out
}

/// <summary>Which ends belong to a pick: one of the eight directions, a fan round an angle, or all.</summary>
public struct FarFan
{
    private bool _on; private int _dir; private float _centre, _half;
    public static FarFan All => default;
    public static FarFan Of(float centre, float half) => new FarFan { _on = true, _dir = -1, _centre = centre, _half = half };
    public static FarFan OfDir(int dir) => new FarFan { _on = true, _dir = dir };
    public bool Has((int x, int y) basePoint, FarEnd e)
        => !_on || (_dir >= 0 ? FarExploreRules.Dir(basePoint, e.X, e.Y) == _dir
            : FarExploreRules.AngleGap(FarExploreRules.Angle(basePoint, e.X, e.Y), _centre) <= _half);
}

public sealed class FarPickAsk
{
    public IReadOnlyList<FarEnd> Ends; public (int x, int y) Base;
    public (int x, int y)? Resume;               // let go for a near exit that brought nothing: the same destination again
    public int? GoalAngle, DeepAngle;
    public int ModelDir = -1, LastDir = -1;      // the direction picked and not left for yet; the model's last one
    public int Spread;                           // degrees added to the deep thought's angle
    public IReadOnlyList<(int x, int y)> Mates;  // where the others are heading (not those walked with)
}
public sealed class FarPick
{
    public FarEnd End; public string By = ""; public int Angle = -1, Tier = 360, Spread; public bool Apart, Widened;
    public FarFan Fan;
}

/// <summary>One finished search.</summary>
public sealed class FarResult
{
    public (int x, int y) Start; public float At; public long Unix; public int Seen, Gen, Rev, Level;
    public FarZone[] Zones = new FarZone[0];     // every danger zone when it began, also those this level gives up
    public List<FarFail> Kept = new List<FarFail>();   // the failures that left the ends out at the levels before this one
    public FarExploreLook Look;
    public bool ForHold;                         // searched at the held destination's level to go back to it
    public bool Quiet;                           // looked again after 'nothing' as the ground changed: 'nothing' stands until it finds something
}

/// <summary>Going back to the held destination: search from where the body stands · take the way found · not reached any more.</summary>
public enum FarBack { Search, Take, Unreached }

public static class FarExploreRules
{
    public const float SearchErrorSeconds = 10f, OreSeconds = 1f;
    public const float NothingSeconds = 30f;                    // 'nothing' is looked at again at the earliest this long after, once the map changed
    public const int LeaveTiles = 32, SeenGain = 1024;          // a result is dropped once the body is farther than this from its start / this many tiles more were seen
    public const int PeerTiles = 40, PeerMoreSteps = 150, SpreadDegrees = 22;
    public const int ArriveSteps = 24, RejoinTiles = 8;
    public const int LegTiles = 40, LegNextTiles = 12;
    public const float AskLimitSeconds = 8f, AskGapSeconds = 60f, AskRestSeconds = 300f, KeepPickSeconds = 60f;
    public const int AskRestFails = 2;
    public const int BlockTiles = 6, BlockNearTiles = 40, BlockExtraTiles = 12, BlockMaxMult = 16;
    public const float BlockSeconds = 45f, BlockKeepSeconds = 240f;
    public const int DownEntries = 16, DownTiles = 20; public const long DownSeconds = 24 * 3600;
    public const int OreBaseTiles = 20, OreKinds = 3, ReasonChars = 120, EventsMax = 8;

    // ---- directions
    public static readonly string[] DirWords = { "북", "북동", "동", "남동", "남", "남서", "서", "북서" };
    public static readonly string[] DirMarks = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
    public static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    /// <summary>Degrees from the base point to the tile, 0 ≤ a &lt; 360: 0 north, 90 east.</summary>
    public static float Angle((int x, int y) from, int x, int y)
    {
        double a = Math.Atan2(x - from.x, y - from.y) * 180.0 / Math.PI;
        return (float)(a < 0 ? a + 360.0 : a);
    }
    public static int DirOfAngle(float a) => (int)Math.Floor((a + 22.5f) % 360f / 45f);
    public static int Dir((int x, int y) from, int x, int y) => DirOfAngle(Angle(from, x, y));
    public static float AngleGap(float a, float b) => Math.Abs(((a - b) % 360f + 540f) % 360f - 180f);

    // ---- the goal's direction: an exploration's where, "angle:N"
    public const string AngleHead = "angle:";
    public static int? GoalAngle(string where)
    {
        if (where == null || !where.StartsWith(AngleHead, StringComparison.Ordinal)) return null;
        return int.TryParse(where.Substring(AngleHead.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int a) && a <= 359 ? a : (int?)null;
    }
    public static string GoalNote(string where)
    {
        int? a = GoalAngle(where);
        return a.HasValue ? $"({DirWords[DirOfAngle(a.Value)]} {a.Value}° 쪽)" : "";
    }

    // ---- the danger zones
    /// <summary>The downs whose surroundings a far way goes round: with a spot, within DownSeconds, outside the main base.</summary>
    public static List<(int x, int y, long unix, string by)> Downs(IEnumerable<DownEntry> entries, long nowUnix, Func<int, int, bool> inMainBase)
    {
        var l = new List<(int x, int y, long unix, string by)>();
        if (entries == null) return l;
        foreach (var e in entries)
        {
            if (e == null || !e.HasSpot || e.Unix <= 0 || nowUnix - e.Unix > DownSeconds) continue;
            int x = (int)Math.Round(e.X), y = (int)Math.Round(e.Z);
            if (inMainBase != null && inMainBase(x, y)) continue;
            l.Add((x, y, e.Unix, e.Killer ?? ""));
        }
        return l;
    }
    /// <summary>The zones kept at a level: 0 all; 1 without the blocked spots; 2 without the downs too.</summary>
    public static (int x, int y, int r)[] ZonesAt(IReadOnlyList<FarZone> all, int level)
    {
        var l = new List<(int x, int y, int r)>();
        foreach (var z in all)
        {
            if (level >= 1 && z.Kind == FarZoneKind.Block || level >= 2 && z.Kind == FarZoneKind.Down) continue;
            l.Add((z.X, z.Y, z.R));
        }
        return l.ToArray();
    }
    public static bool Has(IReadOnlyList<FarZone> zones, FarZoneKind kind) { foreach (var z in zones) if (z.Kind == kind) return true; return false; }
    /// <summary>A zone of `b` that `a` does not have.</summary>
    public static bool More(IReadOnlyList<FarZone> a, IReadOnlyList<FarZone> b)
    {
        foreach (var z in b)
        {
            bool had = false;
            foreach (var o in a) if (z.Same(o)) { had = true; break; }
            if (!had) return true;
        }
        return false;
    }

    // ---- whether a result is still good. nothing: no end was left to take from it (a zone let go since makes it worth another look)
    public static bool Stale(FarResult r, (int x, int y) me, int seen, int gen, IReadOnlyList<FarZone> zones, bool nothing)
        => r == null || r.Gen != gen || Dist(me.x, me.y, r.Start.x, r.Start.y) > LeaveTiles || seen - r.Seen > SeenGain
            || More(r.Zones, zones) || nothing && More(zones, r.Zones);
    /// <summary>The ground changed since a result that had nothing (a wall opened adds no seen tile).</summary>
    public static bool Reopened(FarResult r, int mapRev, float now) => r.Rev != mapRev && now - r.At >= NothingSeconds;
    /// <summary>A result that gave zones up is not picked from any more: something that had left the ends out is let go, so a way round them is looked for
    /// first again (or it was searched only to go back to the held destination).</summary>
    public static bool Released(FarResult r, IReadOnlyList<FarZone> zones, IReadOnlyList<FarFail> fails)
    {
        if (r.Level == 0) return false;
        if (r.ForHold || More(zones, r.Zones)) return true;
        foreach (var k in r.Kept)
        {
            bool live = false;
            foreach (var f in fails) if (f.X == k.X && f.Y == k.Y && f.Dark == k.Dark) { live = true; break; }
            if (!live) return true;
        }
        return false;
    }
    /// <summary>Before more zones are given up: one this result went round was let go while it was searched — from the start again, with the zones there are now.</summary>
    public static FarSettled Freed(FarResult r, FarSettled left, IReadOnlyList<FarZone> zones)
        => left.Kind == FarSettleKind.SearchAgain && More(zones, r.Zones) ? new FarSettled { Kind = FarSettleKind.SearchAgain } : left;
    /// <summary>way: from the last good result to the held destination (null: none). Only a map searched for going back is taken, and only near the body.</summary>
    public static FarBack Back(FarResult r, int level, IReadOnlyList<int2> way, int2 me)
        => r == null || !r.ForHold || r.Level != level ? FarBack.Search : way == null ? FarBack.Unreached : RouteFrom(way, me, RejoinTiles) != null ? FarBack.Take : FarBack.Search;

    // ---- what is left of the ends. The steps when none is: without the blocked spots' zones, then the ends beside a blocked spot after all, then
    // without the downs' zones
    public static FarSettled Settle(IReadOnlyList<FarEnd> ends, int level, bool zoneShut, IReadOnlyList<FarZone> zones, IReadOnlyList<FarFail> fails, IReadOnlyList<FarBlock> blocks, float now)
    {
        var s = new FarSettled { Level = level };
        var beside = new List<FarEnd>(); int timed = 0;
        var kept = new bool[fails?.Count ?? 0];
        foreach (var e in ends)
        {
            bool fail = false, dark = false;
            for (int i = 0; i < kept.Length; i++)
            {
                var f = fails[i];
                if (Math.Max(Math.Abs(f.X - e.X), Math.Abs(f.Y - e.Y)) > MoveBlindRules.ClusterTiles) continue;
                kept[i] = true;
                if (f.Dark) dark = true; else { fail = true; break; }
            }
            if (fail) { timed++; continue; }
            if (dark) continue;
            (BesideBlock(blocks, e, now) ? beside : s.Left).Add(e);
        }
        if (s.Left.Count > 0) return s;
        for (int i = 0; i < kept.Length; i++) if (kept[i]) s.Kept.Add(fails[i]);
        if (level == 0 && Has(zones, FarZoneKind.Block)) { s.Kind = FarSettleKind.SearchAgain; s.Level = 1; return s; }
        if (beside.Count > 0) { s.Left = beside; return s; }
        if (level < 2 && Has(zones, FarZoneKind.Down)) { s.Kind = FarSettleKind.SearchAgain; s.Level = 2; return s; }
        s.Kind = timed > 0 ? FarSettleKind.Resting : ends.Count == 0 && zoneShut ? FarSettleKind.ZoneShut : FarSettleKind.Zero;
        return s;
    }
    static bool BesideBlock(IReadOnlyList<FarBlock> blocks, FarEnd e, float now)
    {
        if (blocks != null) foreach (var b in blocks) if (now < b.Until && Dist(b.X, b.Y, e.X, e.Y) <= b.R) return true;
        return false;
    }
    /// <summary>The nearest end of each direction (null: none), from ends by steps.</summary>
    public static FarEnd?[] Nearest(IReadOnlyList<FarEnd> ends, (int x, int y) basePoint)
    {
        var d = new FarEnd?[8];
        foreach (var e in ends) { int i = Dir(basePoint, e.X, e.Y); if (!d[i].HasValue) d[i] = e; }
        return d;
    }

    // ---- which end is taken: the first line that has one
    public static FarPick Pick(FarPickAsk a)
    {
        if (a.Ends == null || a.Ends.Count == 0) return null;
        if (a.Resume.HasValue)
            foreach (var e in a.Ends) if (e.X == a.Resume.Value.x && e.Y == a.Resume.Value.y) return new FarPick { End = e, By = "resume", Apart = Apart(e, a.Mates) };
        if (a.GoalAngle.HasValue) return Widen(a, "goal", a.GoalAngle.Value, 0, GoalTiers);
        if (a.ModelDir >= 0 && In(a, FarFan.OfDir(a.ModelDir), out var m)) { m.By = "model"; m.Tier = 22; return m; }
        if (a.LastDir >= 0 && In(a, FarFan.OfDir(a.LastDir), out var l)) { l.By = "last"; l.Tier = 22; return l; }
        if (a.DeepAngle.HasValue) return Widen(a, "deep", a.DeepAngle.Value, a.Spread, DeepTiers);
        // no direction: away from where the mates head, seen from the base
        if (a.Mates != null && a.Mates.Count > 0)
        {
            var away = new List<FarEnd>();
            foreach (var e in a.Ends)
            {
                bool near = false;
                foreach (var t in a.Mates) if (AngleGap(Angle(a.Base, e.X, e.Y), Angle(a.Base, t.x, t.y)) <= 45f) { near = true; break; }
                if (!near) away.Add(e);
            }
            if (away.Count > 0) { var p = Among(away, a.Mates); p.By = "none"; return p; }
        }
        In(a, FarFan.All, out var any); any.By = "none";
        return any;
    }
    static readonly int[] GoalTiers = { 45, 90 }, DeepTiers = { 22, 45, 90 };
    static FarPick Widen(FarPickAsk a, string by, int angle, int spread, int[] tiers)
    {
        FarPick p = null; int tier = 360;
        foreach (int t in tiers) if (In(a, FarFan.Of(angle + spread, t), out p)) { tier = t; break; }
        if (p == null) In(a, FarFan.All, out p);
        p.By = by; p.Angle = angle; p.Spread = spread; p.Tier = tier; p.Widened = tier != tiers[0];
        return p;
    }
    static bool In(FarPickAsk a, FarFan fan, out FarPick p)
    {
        var l = new List<FarEnd>();
        foreach (var e in a.Ends) if (fan.Has(a.Base, e)) l.Add(e);
        p = Among(l, a.Mates);
        if (p != null) p.Fan = fan;
        return p != null;
    }
    // the nearest, or the nearest of those away from every mate's destination when it is not much farther
    static FarPick Among(List<FarEnd> l, IReadOnlyList<(int x, int y)> mates)
    {
        if (l.Count == 0) return null;
        foreach (var e in l)
        {
            if (e.Steps > l[0].Steps + PeerMoreSteps) break;
            if (Apart(e, mates)) return new FarPick { End = e, Apart = true };
        }
        return new FarPick { End = l[0] };
    }
    static bool Apart(FarEnd e, IReadOnlyList<(int x, int y)> mates)
    {
        if (mates != null) foreach (var t in mates) if (Dist(e.X, e.Y, t.x, t.y) <= PeerTiles) return false;
        return true;
    }
    /// <summary>Before leaving: a mate left for the same place meanwhile — another end of the same fan away from every mate's; null: go as picked.</summary>
    public static FarEnd? Other(IReadOnlyList<FarEnd> ends, (int x, int y) basePoint, FarFan fan, FarEnd picked, IReadOnlyList<(int x, int y)> mates)
    {
        if (Apart(picked, mates)) return null;
        var l = new List<FarEnd>();
        foreach (var e in ends) if (fan.Has(basePoint, e)) l.Add(e);
        var p = Among(l, mates);
        return p != null && p.Apart ? p.End : (FarEnd?)null;
    }
    /// <summary>The degrees the index-th of `count` members in the world adds to the deep thought's angle.</summary>
    public static int SpreadOf(int index, int count) => (int)((index - (count - 1) / 2f) * SpreadDegrees);

    // ---- the blocked spots
    /// <summary>The spots let go for longer than BlockKeepSeconds are forgotten.</summary>
    public static void Forget(List<FarBlock> blocks, float now) => blocks.RemoveAll(b => now - b.Until > BlockKeepSeconds);
    /// <summary>Noted: near spots not long let go double it (radius for the ends and time), at most BlockMaxMult times. others: the spots kept elsewhere,
    /// counted too (the blocked ones with the far walk, the pushes back with the member's danger memory).</summary>
    public static FarBlock AddBlock(List<FarBlock> blocks, int x, int y, int dir, bool fled, float now, long unix, IReadOnlyList<FarBlock> others = null)
    {
        Forget(blocks, now);
        int k = 0;
        bool Near(FarBlock b) => Dist(b.X, b.Y, x, y) <= Math.Max(BlockNearTiles, b.R + BlockExtraTiles);
        foreach (var b in blocks) if (Near(b)) k++;
        if (others != null) foreach (var b in others) if (now - b.Until <= BlockKeepSeconds && Near(b)) k++;
        int mult = Math.Min(BlockMaxMult, 1 << Math.Min(k, 8));
        var r = new FarBlock { X = x, Y = y, Dir = dir, Fled = fled, Mult = mult, Unix = unix, Until = now + BlockSeconds * mult };
        blocks.Add(r);
        return r;
    }
    /// <summary>What happened on the far walks, to be told: a flight or a down inside the main base is not.</summary>
    public static List<FarEvent> Told(IReadOnlyList<FarEvent> events, Func<int, int, bool> inBase)
    {
        var l = new List<FarEvent>(events.Count);
        foreach (var e in events) if (!((e.Kind == "fled" || e.Kind == "down") && inBase != null && inBase(e.X, e.Y))) l.Add(e);
        return l;
    }
    /// <summary>Where a far walk was blocked: the first tile of what was left of its route that cannot be walked now, else the body's; null: neither known.</summary>
    public static (int x, int y)? BlockedTile(IReadOnlyList<int2> left, Func<int, int, bool> walkable, (int x, int y)? body, out bool fromRoute)
    {
        fromRoute = false;
        if (left != null) foreach (var t in left) if (!walkable(t.x, t.y)) { fromRoute = true; return (t.x, t.y); }
        return body;
    }
    /// <summary>The way a tile was toward, per direction: downs, blocks and pushes back, the last of each.</summary>
    public static List<FarExp> Experience((int x, int y) basePoint, IReadOnlyList<(int x, int y, long unix, string by)> downs, IReadOnlyList<FarBlock> blocks)
    {
        var by = new FarExp[8];
        FarExp At(int d) => by[d] ?? (by[d] = new FarExp { Dir = d });
        foreach (var w in downs) { var e = At(Dir(basePoint, w.x, w.y)); e.DownN++; if (w.unix >= e.DownAt) { e.DownAt = w.unix; e.DownBy = w.by; } }
        foreach (var b in blocks)
        {
            if (b.Dir < 0) continue;
            var e = At(b.Dir);
            if (b.Fled) { e.FledN++; e.FledAt = Math.Max(e.FledAt, b.Unix); } else { e.BlockN++; e.BlockAt = Math.Max(e.BlockAt, b.Unix); }
        }
        var l = new List<FarExp>();
        foreach (var e in by) if (e != null) l.Add(e);
        return l;
    }

    // ---- the walk along the route
    /// <summary>The route's index the walk heads for next from index `at` (-1: before it): LegTiles on, drawn back from a door or a tile that cannot be
    /// walked now; in a zone the first tile past it. The last tile is taken as it is.</summary>
    public static int LegIndex(IReadOnlyList<int2> route, int at, Func<int2, bool> shut, Func<int2, bool> inZone, Func<int, bool> stopBefore = null)
    {
        int last = route.Count - 1, far = at + LegTiles;
        if (stopBefore != null)
        {
            for (int j = at + 1; j <= last; j++)
                if (stopBefore(j)) { last = j - 1; break; }
        }
        if (far >= last) return last;
        int i = far;
        while (i > at + LegNextTiles && shut(route[i])) i--;
        if (i > at + LegNextTiles && !inZone(route[i])) return i;
        for (int j = far + 1; j < last; j++) if (!shut(route[j]) && !inZone(route[j])) return j;
        return last;
    }
    /// <summary>The route from its tile nearest the body on; null: the body is farther than `within` tiles from it.</summary>
    public static List<int2> RouteFrom(IReadOnlyList<int2> route, int2 me, int within)
    {
        int near = MoveRunState.NearestRouteIndex(route, me, out int dist);
        if (near < 0 || dist > within) return null;
        var l = new List<int2>(route.Count - near);
        for (int i = near; i < route.Count; i++) l.Add(route[i]);
        return l;
    }

    /// <summary>The ores told of each direction: the needed ones first, then the most.</summary>
    public static List<(int dir, string item, int n, int near)> TopOres(Dictionary<(int dir, string item), (int n, int near)> ores, IReadOnlyList<(string item, int? n)> needs)
    {
        bool Needed(string item) { if (needs != null) foreach (var x in needs) if (x.item == item) return true; return false; }
        var all = new List<(int dir, string item, int n, int near)>();
        foreach (var kv in ores) all.Add((kv.Key.dir, kv.Key.item, kv.Value.n, kv.Value.near));
        all.Sort((a, b) =>
        {
            if (a.dir != b.dir) return a.dir.CompareTo(b.dir);
            bool na = Needed(a.item), nb = Needed(b.item);
            if (na != nb) return na ? -1 : 1;
            return a.n != b.n ? b.n.CompareTo(a.n) : string.CompareOrdinal(a.item, b.item);
        });
        var l = new List<(int dir, string item, int n, int near)>(); int dirNow = -1, kinds = 0;
        foreach (var o in all)
        {
            if (o.dir != dirNow) { dirNow = o.dir; kinds = 0; }
            if (kinds++ < OreKinds) l.Add(o);
        }
        return l;
    }
}

public sealed class FarExp { public int Dir, DownN, BlockN, FledN; public long DownAt, BlockAt, FledAt; public string DownBy = ""; }
/// <summary>Kind: pick · arrived · blocked · widen · fled · down. Dir: the way it was heading.</summary>
public struct FarEvent { public string Kind; public int X, Y, Dir; public long Unix; }

/// <summary>Why the next question is asked.</summary>
public enum FarWhy { Leave, Blocked, Down, Fled, Deep }

public sealed class FarLastPick { public int Dir; public bool Model, Left; public float At; public long Unix; }
public sealed class FarQuestion { public int Id; public FarWhy Why; public float At; public bool[] Dirs = new bool[8]; }
public sealed class FarAnswer { public bool Ok; public int Id, Dir = -1; public string Why = "", Error = "", Way = "", Model = ""; public int Ms; }

public sealed class FarExploreBook
{
    public int? DeepAngle { get; private set; }
    public int? LegAngle { get; private set; }             // the goal's direction, and whether its first destination was reached
    public bool LegArrived;
    public FarWhy NextWhy { get; private set; }            // kept until a destination is picked by it
    public FarQuestion Question { get; private set; }      // the one on its way (null: none)
    public FarLastPick Last { get; private set; }
    public bool ByProgram { get; private set; }            // the question was not answered: the next pick is made without asking
    public readonly List<FarBlock> Blocks = new List<FarBlock>();
    public readonly List<FarEvent> Events = new List<FarEvent>();
    private float _leaveAt = -9999f, _blockedAt = -9999f, _restUntil = -9999f;
    private int _fails, _id;

    /// <summary>The deep thought's angle now (null: none). True: it differs from the one held — the last pick and the question go.</summary>
    public bool TakeDeep(int? angle)
    {
        if (angle == DeepAngle) return false;
        DeepAngle = angle; Last = null; Question = null; ByProgram = false;
        if (NextWhy == FarWhy.Deep) NextWhy = FarWhy.Leave;
        return true;
    }
    /// <summary>The goal's own direction now (null: none). True: it differs from the one before — what was being picked goes.</summary>
    public bool TakeGoal(int? angle)
    {
        if (angle == LegAngle) return false;
        LegAngle = angle; LegArrived = false; Undo();
        return true;
    }
    /// <summary>The leaving that was being picked for does not come: the question, its being unanswered and a pick not left for go.</summary>
    public void Undo() { Question = null; ByProgram = false; if (Last != null && !Last.Left) Last = null; }
    /// <summary>The goal is no exploration any more.</summary>
    public void GoalGone() { Undo(); NextWhy = FarWhy.Leave; LegAngle = null; LegArrived = false; }
    /// <summary>A later reason takes the place of the one before, but a blocked way only of none.</summary>
    public void Ask(FarWhy why) { if (why != FarWhy.Blocked || NextWhy == FarWhy.Leave) NextWhy = why; }

    /// <summary>The direction picked and not left for yet (-1: none).</summary>
    public int Waiting(float now) => Last != null && !Last.Left && now - Last.At <= FarExploreRules.KeepPickSeconds ? Last.Dir : -1;
    /// <summary>The model's last direction while it is recent (-1: none).</summary>
    public int Recent(float now) => Last != null && Last.Model && now - Last.At <= FarExploreRules.KeepPickSeconds ? Last.Dir : -1;

    /// <summary>null: ask. Else why not, as the log says it ("" with nothing to say: the direction is known, or the question went unanswered).</summary>
    public string WhyNot(float now, bool goalAngle, int dirs, bool upperUsable)
    {
        if (goalAngle || ByProgram || Waiting(now) >= 0) return "";
        if (dirs <= 1) return "one-way";
        if (!upperUsable) return "upper-off";
        if (now < _restUntil) return "rest";
        if (NextWhy == FarWhy.Leave && now - _leaveAt < FarExploreRules.AskGapSeconds || NextWhy == FarWhy.Blocked && now - _blockedAt < FarExploreRules.AskGapSeconds) return "gap";
        return null;
    }
    public FarQuestion Send(float now, FarEnd?[] dirs)
    {
        Question = new FarQuestion { Id = ++_id, Why = NextWhy, At = now };
        for (int i = 0; i < 8; i++) Question.Dirs[i] = dirs[i].HasValue;
        if (NextWhy == FarWhy.Leave) _leaveAt = now; else if (NextWhy == FarWhy.Blocked) _blockedAt = now;
        return Question;
    }
    public bool TimedOut(float now) => Question != null && now - Question.At >= FarExploreRules.AskLimitSeconds;
    public void Unanswered(float now)
    {
        if (Question == null) return;
        Question = null; ByProgram = true;
        if (++_fails >= FarExploreRules.AskRestFails) { _fails = 0; _restUntil = now + FarExploreRules.AskRestSeconds; }
    }
    /// <summary>"" taken; else what is wrong with it (the program picks). null: no question waits — nothing changes.</summary>
    public string Answered(FarAnswer a, float now, long unix)
    {
        if (Question == null) return null;
        string bad = a == null ? "parse" : !a.Ok ? (a.Error == "" ? "parse" : a.Error) : a.Id != Question.Id || a.Dir < 0 || a.Dir > 7 || !Question.Dirs[a.Dir] ? "parse" : "";
        if (bad != "") { Unanswered(now); return bad; }
        Question = null; _fails = 0;
        Last = new FarLastPick { Dir = a.Dir, Model = true, At = now, Unix = unix };
        return "";
    }
    /// <summary>The question goes, answered or not (what it was about changed).</summary>
    public void DropQuestion() { Question = null; }
    /// <summary>A destination was picked. program: by no answer of the model.</summary>
    public void Picked(int dir, bool program, float now, long unix)
    {
        if (program) Last = new FarLastPick { Dir = dir, At = now, Unix = unix };
        else if (Last != null) Last.Left = false;
        ByProgram = false; NextWhy = FarWhy.Leave;
    }
    /// <summary>Picked, or found nothing, with no question to ask: the next one is for leaving again.</summary>
    public void NotAsked() { ByProgram = false; NextWhy = FarWhy.Leave; }
    public void LeftFor() { if (Last != null) Last.Left = true; }
    /// <summary>A block, a down or a push back toward the direction: its pick is not repeated.</summary>
    public void Spoiled(int dir) { if (Last != null && Last.Dir == dir) Last = null; }

    public void Note(string kind, int x, int y, long unix, int dir)
    {
        Events.Add(new FarEvent { Kind = kind, X = x, Y = y, Unix = unix, Dir = dir });
        if (Events.Count > FarExploreRules.EventsMax) Events.RemoveAt(0);
    }
}

public sealed class FarMate { public string Id = ""; public int? Angle; public (int x, int y)? To; }
/// <summary>What the bridge is told of the far exploration (obs_facts.far_explore, and `far` of the question).</summary>
public sealed class FarFacts
{
    public bool BaseMain; public (int x, int y) Base, From; public long At;
    public FarEnd?[] Dirs = new FarEnd?[8];
    public List<FarExp> Exp = new List<FarExp>(); public List<FarEvent> Events = new List<FarEvent>(); public List<FarMate> Mates = new List<FarMate>();
}
public sealed class FarAskBody
{
    public string Member = "", World = "", Reason = ""; public int Id, LimitMs; public FarWhy Why;
    public (int x, int y) Me; public int Hp, MaxHp, Hunger;
    public IReadOnlyList<(string item, int? n)> Needs; public FarLastPick Last; public FarFacts Far;
    public IReadOnlyList<(int dir, string item, int n, int near)> Ores;
}

public static class FarExploreJson
{
    public static string WhyWord(FarWhy w) => w == FarWhy.Blocked ? "blocked" : w == FarWhy.Down ? "down" : w == FarWhy.Fled ? "fled" : w == FarWhy.Deep ? "deep" : "leave";

    public static string Far(FarFacts f)
    {
        var b = new StringBuilder();
        b.Append("{\"base\":{\"main\":").Append(f.BaseMain ? "true" : "false").Append(",\"x\":").Append(I(f.Base.x)).Append(",\"y\":").Append(I(f.Base.y))
            .Append("},\"at\":").Append(I(f.At)).Append(",\"from\":[").Append(I(f.From.x)).Append(',').Append(I(f.From.y)).Append("],\"dirs\":[");
        for (int i = 0; i < 8; i++)
        {
            if (i > 0) b.Append(',');
            var d = f.Dirs[i];
            if (d.HasValue) b.Append('[').Append(I(d.Value.Steps)).Append(',').Append(I(d.Value.X)).Append(',').Append(I(d.Value.Y)).Append(']'); else b.Append("null");
        }
        b.Append("],\"exp\":[");
        for (int i = 0; i < f.Exp.Count; i++)
        {
            var e = f.Exp[i];
            b.Append(i > 0 ? "," : "").Append("{\"d\":").Append(I(e.Dir));
            if (e.DownN > 0) { b.Append(",\"down\":[").Append(I(e.DownN)).Append(',').Append(I(e.DownAt)); if (!string.IsNullOrEmpty(e.DownBy)) b.Append(',').Append(ExpJson.S(e.DownBy)); b.Append(']'); }
            if (e.BlockN > 0) b.Append(",\"block\":[").Append(I(e.BlockN)).Append(',').Append(I(e.BlockAt)).Append(']');
            if (e.FledN > 0) b.Append(",\"fled\":[").Append(I(e.FledN)).Append(',').Append(I(e.FledAt)).Append(']');
            b.Append('}');
        }
        b.Append("],\"events\":[");
        for (int i = 0; i < f.Events.Count; i++)
        {
            var e = f.Events[i];
            b.Append(i > 0 ? "," : "").Append('[').Append(ExpJson.S(e.Kind)).Append(',').Append(I(e.X)).Append(',').Append(I(e.Y)).Append(',').Append(I(e.Unix));
            if (e.Dir >= 0) b.Append(',').Append(I(e.Dir));
            b.Append(']');
        }
        b.Append("],\"mates\":[");
        for (int i = 0; i < f.Mates.Count; i++)
        {
            var m = f.Mates[i];
            b.Append(i > 0 ? "," : "").Append("{\"id\":").Append(ExpJson.S(m.Id)).Append(",\"angle\":").Append(m.Angle.HasValue ? I(m.Angle.Value) : "null").Append(",\"to\":")
                .Append(m.To.HasValue ? "[" + I(m.To.Value.x) + "," + I(m.To.Value.y) + "]" : "null").Append('}');
        }
        return b.Append("]}").ToString();
    }

    public static string Ask(FarAskBody a)
    {
        var b = new StringBuilder();
        b.Append("{\"v\":1,\"member\":").Append(ExpJson.S(a.Member)).Append(",\"world\":").Append(ExpJson.S(a.World)).Append(",\"ask_id\":").Append(I(a.Id)).Append(",\"limit_ms\":").Append(I(a.LimitMs))
            .Append(",\"ask\":\"").Append(WhyWord(a.Why)).Append("\",\"me\":{\"x\":").Append(I(a.Me.x)).Append(",\"y\":").Append(I(a.Me.y)).Append(",\"hp\":").Append(I(a.Hp)).Append(",\"max_hp\":").Append(I(a.MaxHp))
            .Append(",\"hunger\":").Append(I(a.Hunger)).Append("},\"reason\":").Append(ExpJson.S(a.Reason)).Append(",\"needs\":[");
        for (int i = 0; a.Needs != null && i < a.Needs.Count; i++)
            b.Append(i > 0 ? "," : "").Append("{\"item\":").Append(ExpJson.S(a.Needs[i].item)).Append(",\"n\":").Append(a.Needs[i].n.HasValue ? I(a.Needs[i].n.Value) : "null").Append('}');
        b.Append("],\"last\":").Append(a.Last == null ? "null" : "{\"d\":" + I(a.Last.Dir) + ",\"at\":" + I(a.Last.Unix) + "}").Append(",\"far\":").Append(Far(a.Far)).Append(",\"ores\":[");
        for (int i = 0; a.Ores != null && i < a.Ores.Count; i++)
            b.Append(i > 0 ? "," : "").Append('[').Append(I(a.Ores[i].dir)).Append(',').Append(ExpJson.S(a.Ores[i].item)).Append(',').Append(I(a.Ores[i].n)).Append(',').Append(I(a.Ores[i].near)).Append(']');
        return b.Append("]}").ToString();
    }

    /// <summary>The bridge's reply; null: not one.</summary>
    public static FarAnswer Read(string text)
    {
        if (string.IsNullOrEmpty(text) || !(ExpJson.Parse(text) is Dictionary<string, object> d) || !(d.TryGetValue("ok", out var ok) && ok is bool good)) return null;
        var a = new FarAnswer { Ok = good, Id = ExpJson.GetI(d, "ask_id"), Why = ExpJson.GetS(d, "why") ?? "", Error = ExpJson.GetS(d, "error") ?? "", Way = ExpJson.GetS(d, "way") ?? "", Model = ExpJson.GetS(d, "model") ?? "", Ms = ExpJson.GetI(d, "ms") };
        if (d.TryGetValue("dir", out var v) && ExpJson.TryInt32(v, out int dir)) a.Dir = dir;
        return a;
    }
    static string I(long v) => v.ToString(CultureInfo.InvariantCulture);
}
