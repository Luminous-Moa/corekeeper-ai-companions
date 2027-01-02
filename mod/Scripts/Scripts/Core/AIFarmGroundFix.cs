// AIFarmGroundFix — the ground fix's rules: a farm plan tile whose ground is not the ground its crop wants is dug to a pit with a
// 1×1 shovel and filled with a block that makes the wanted ground (the hoe tills it after). A pit the ground fix left in the
// grounds record is filled first by any member in the base (the pit fill). Unity-free (core-tests GROUNDFIX). The game side reads
// the tiles, the bags and the chests, presses and keeps the record; here only what to do with what it read.
//   a new tile     MemberWhy (the switch, in the main base, a 1×1 shovel, no open pit in the base) · HasBlock · the book's
//                  exclusions → Doable; Next: the first doable fix in bed order whose tile reads fit (TileWhy); TakeOrder: the
//                  block to take (base chests first, then my bag; a Ground…Block before a Wall…Block)
//   the record     NewPit is written before the first shovel press; one open row (pit · wall) a base stops every new dig;
//                  done · water rows do not
//   the dig        GroundFixDig: the press limit (the expected presses + 3) and 12 s from the first press; a stop over 2 s
//                  starts the count again. PressWhy before every press (the row mine, the tile safe, the target block in my bag)
//   the fill       BeforeFill (water on top: not filled, CloseWater), AfterFill (filled: Filled — done, or a misfit; a wall
//                  stood: WallStood — mined at once, or the row set to wall without a pickaxe; not filled in 10 s: failed),
//                  PutBack (the target block once more, then the dug block; none: the fix stops). Mine before every press
//   the pit fill   Turn: the open row, its owner (Free: the owner gone, its skill off over 5 s, or its unix not touched for
//                  60 s), the filler (PickFiller: a member in the base, free of other work; a wall row: one with a pickaxe);
//                  Look on the first tick (walkable with no wall: done at once; water: closed water); FillOrder (my bag first,
//                  then the chests; to → was → any other ground)
//   the book       3 min out after a cut (twice: skip), out until the next farm_plan judgement for a misfit or a water row
//                  (a second misfit: skip); the lines said once
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>A block that makes ground of Tileset on a pit or water: a Ground…Block or a Wall…Block, in my bag or a main base chest
/// (the host's bag is never one).</summary>
public struct GroundFixBlock
{
    public string Name, Tileset;
    public bool Ground;      // a Ground…Block (else a Wall…Block)
    public bool InChest;     // a main base chest (else my bag)
    public int N;
    public GroundFixBlock(string name, string tileset, bool ground, bool inChest, int n) { Name = name; Tileset = tileset; Ground = ground; InChest = inChest; N = n; }
}

/// <summary>Prefer a reachable chest, then higher digging damage within the same reachability group.</summary>
public struct GroundFixChestShovel
{
    public string Id { get; private set; }
    public bool NoPath { get; private set; }
    int _damage;

    public void Consider(string id, int damage, bool noPath)
    {
        if (Id != null)
        {
            if (noPath && !NoPath) return;
            if (noPath == NoPath && (damage < _damage || (damage == _damage && string.CompareOrdinal(id, Id) >= 0))) return;
        }
        Id = id;
        NoPath = noPath;
        _damage = damage;
    }
}

/// <summary>A tile as the game read it now.</summary>
public struct GroundFixTile
{
    public string Ground;                           // the ground layer's tileset ("" none: a pit, water)
    public bool Walkable, Wall;
    public bool Water, Lava, Pit;                   // the top layer (lava: water of the lava tileset)
    public bool GroundOrBridge;                     // a ground or bridge layer under a water / pit top
    public bool Crop, Thing, Floor, Rail, Player;   // on the shovel's one tile: a crop, an object, a floor or rug, a rail, a player
    public bool NoDig;                              // a ground the shovel cannot dig
    public bool NearWater;                          // water or lava 4-next
}

/// <summary>A fix tile of the farm plan: (X, Y) to become ground of To.</summary>
public struct GroundFixCell
{
    public int X, Y;
    public string To;
    public GroundFixCell(int x, int y, string to) { X = x; Y = y; To = to; }
}

/// <summary>A member as the pit fill sees it (its own look of itself).</summary>
public sealed class GroundFixMember
{
    public string Name = "";
    public bool InWorld = true, InBase, Down, Combat, Danger, Host;
    public bool NewTile;      // finishing the pit this farm skill recorded
    public bool HostFarm;     // the host's work is a farm goal (the ground fix is that work: not let go for it)
    public bool Off;          // it does not take the open row now (the host stopped it there lately: HostStopSeconds)
    public bool Busy;         // another skill of it runs
    public bool Running;      // its ground fix skill holds a pit
    public float OffFor;      // seconds since its ground fix skill stopped (GroundFixWatch; 0 while it runs)
    public bool Pick;         // it has a pickaxe
    public bool BagBlock;     // a block that makes ground in its bag
    public float X, Y;
}

/// <summary>How long each member's ground fix skill has been off (the owner check of the pit fill).</summary>
public sealed class GroundFixWatch
{
    readonly Dictionary<string, float> _off = new Dictionary<string, float>(StringComparer.Ordinal);
    /// <summary>This member's look now: 0 while its skill runs, else the seconds since it was first seen off.</summary>
    public float Seen(string name, bool running, float now)
    {
        if (running) { _off.Remove(name); return 0f; }
        if (!_off.TryGetValue(name, out float at)) { _off[name] = now; return 0f; }
        return now - at;
    }
}

/// <summary>The shovel presses on one tile: the limit and the clock (from the first press, the walk and the aim not in it).</summary>
public sealed class GroundFixDig
{
    public readonly int Expected, Limit;
    public int Presses { get; private set; }
    float _first = -1f, _last = -1f;
    public GroundFixDig(int expected) { Expected = expected; Limit = expected + AIFarmGroundFix.PressSlack; }

    /// <summary>A press made now (a stop over StallSeconds since the last one starts the count and the clock again).</summary>
    public void Pressed(float now)
    {
        Tick(now);
        if (_first < 0f) _first = now;
        Presses++;
        _last = now;
    }
    /// <summary>Every tick: no press for over StallSeconds — the tile's damage is taken as healed, the count and the clock start again.</summary>
    public void Tick(float now)
    {
        if (_last >= 0f && now - _last > AIFarmGroundFix.StallSeconds) { Presses = 0; _first = -1f; _last = -1f; }
    }
    /// <summary>Read after a press's result, the tile not a pit yet: why the dig is cut (null: go on).</summary>
    public string Cut(float now)
    {
        if (Presses >= Limit) return $"{Presses}번 눌러도 깨지지 않음";
        if (_first >= 0f && now - _first > AIFarmGroundFix.PressSeconds) return $"{AIFarmGroundFix.PressSeconds:0}초 안에 깨지지 않음";
        return null;
    }
    public string CutShape(float now)
    {
        if (Presses >= Limit) return "#번 눌러도 깨지지 않음";
        if (_first >= 0f && now - _first > AIFarmGroundFix.PressSeconds) return "#초 안에 깨지지 않음";
        return null;
    }
}

/// <summary>The ground fix's memory of tiles left out and lines said, one a world (not saved).</summary>
public sealed class GroundFixBook
{
    readonly Dictionary<(int x, int y), (int cuts, long until)> _out = new Dictionary<(int x, int y), (int cuts, long until)>();
    readonly HashSet<(int x, int y)> _skip = new HashSet<(int x, int y)>();
    readonly HashSet<(int x, int y)> _untilJudge = new HashSet<(int x, int y)>();
    readonly Dictionary<(int x, int y), int> _misfit = new Dictionary<(int x, int y), int>();
    readonly HashSet<string> _said = new HashSet<string>(StringComparer.Ordinal);
    bool _noBlockSaid; long _noBlockUntil;

    /// <summary>Whether the tile is left out now (3 min out, skip, or out until the next judgement).</summary>
    public bool Out(int x, int y, long unix) => _skip.Contains((x, y)) || _untilJudge.Contains((x, y)) || _out.TryGetValue((x, y), out var o) && unix < o.until;
    public bool Skipped(int x, int y) => _skip.Contains((x, y));

    /// <summary>The dig was cut (the press limit, 12 s): 3 min out; the second cut — skip. True: skipped now.</summary>
    public bool Cut(int x, int y, long unix)
    {
        _out.TryGetValue((x, y), out var o);
        int n = o.cuts + 1;
        _out[(x, y)] = (n, unix + AIFarmGroundFix.BanSeconds);
        if (n >= 2) { _skip.Add((x, y)); return true; }
        return false;
    }
    /// <summary>A player stands on the tile, or a person or an object came on it during the dig: 3 min out (not a cut); a pit the fill could
    /// not fill: FillBanSeconds out.</summary>
    public void Ban(int x, int y, long unix, long seconds = AIFarmGroundFix.BanSeconds)
    {
        _out.TryGetValue((x, y), out var o);
        _out[(x, y)] = (o.cuts, unix + seconds);
    }
    /// <summary>A filled tile's ground is not its target: out until the next judgement; the second time (after a judgement) — skip.
    /// True: skipped now.</summary>
    public bool Misfit(int x, int y)
    {
        _misfit.TryGetValue((x, y), out int n);
        _misfit[(x, y)] = ++n;
        if (n > AIFarmGroundFix.MisfitRetries) { _skip.Add((x, y)); return true; }
        _untilJudge.Add((x, y));
        return false;
    }
    /// <summary>A recorded pit took water: out until the next judgement.</summary>
    public void Water(int x, int y) => _untilJudge.Add((x, y));
    /// <summary>A new farm_plan judgement: the tiles out until it come back (a cut's 3 min, the skips and the misfit count stay).</summary>
    public void Judged() => _untilJudge.Clear();

    /// <summary>A line said once (key: what it is about).</summary>
    public bool SayOnce(string key) { if (_said.Count > 256) _said.Clear(); return _said.Add(key); }
    /// <summary>No block anywhere for the pit fill: true the first time (the chat line), and no look again for NoBlockLook s.</summary>
    public bool NoBlock(long unix)
    {
        _noBlockUntil = unix + AIFarmGroundFix.NoBlockLook;
        if (_noBlockSaid) return false;
        _noBlockSaid = true;
        return true;
    }
    public bool NoBlockWaits(long unix) => unix < _noBlockUntil;

    readonly Dictionary<(string member, int x, int y), (long until, int n, string why)> _memberFail = new Dictionary<(string member, int x, int y), (long until, int n, string why)>();
    /// <summary>This member failed to fill the pit at (x, y): it does not take it for FillBanSeconds, doubled each time the same why comes
    /// again (up to FillBanMaxSeconds) — other members may take it at once. Returns the seconds.</summary>
    public long MemberFailed(string member, int x, int y, long unix, string why)
    {
        var key = (member ?? "", x, y); string w = AIFarmGroundFix.WhyKey(why);
        _memberFail.TryGetValue(key, out var o);
        int n = o.why == w ? o.n + 1 : 1;
        long secs = Math.Min(AIFarmGroundFix.FillBanSeconds << Math.Min(n - 1, 6), AIFarmGroundFix.FillBanMaxSeconds);
        _memberFail[key] = (unix + secs, n, w);
        return secs;
    }
    public bool MemberOut(string member, int x, int y, long unix) => _memberFail.TryGetValue((member ?? "", x, y), out var o) && unix < o.until;
    /// <summary>The seconds this member still leaves the pit at (x, y); 0: not left.</summary>
    public long MemberLeft(string member, int x, int y, long unix) => _memberFail.TryGetValue((member ?? "", x, y), out var o) && unix < o.until ? o.until - unix : 0;

    readonly Dictionary<(string member, int x, int y), long> _hostStop = new Dictionary<(string member, int x, int y), long>();
    /// <summary>'/ai stop': this member does not take the pit at (x, y) again for HostStopSeconds (other members may).</summary>
    public void HostStopped(string member, int x, int y, long unix) => _hostStop[(member ?? "", x, y)] = unix + AIFarmGroundFix.HostStopSeconds;
    public bool StoppedBy(string member, int x, int y, long unix) => _hostStop.TryGetValue((member ?? "", x, y), out long until) && unix < until;
    /// <summary>A block was found again: the no-block line is said again the next time.</summary>
    public void BlocksSeen() { _noBlockSaid = false; _noBlockUntil = 0; }
}

public static class AIFarmGroundFix
{
    public const string Pit = BasePlanGround.Pit, Done = BasePlanGround.Done, Wall = BasePlanGround.Wall, Water = BasePlanGround.Water;
    public const long BanSeconds = 180;          // a tile left out after a cut or a person on it
    public const long FillBanSeconds = 120;      // a member that failed to fill a recorded pit leaves it this long (doubled for the same why)
    public const long FillBanMaxSeconds = 1800;  // … at most
    public const long HostStopSeconds = 180;     // a member the host stopped ('/ai stop') does not take that pit again for this long
    public const int PressSlack = 3;             // presses over the expected count before the cut
    public const int PressesUnknown = 12;        // the expected count when the ground or the shovel is not in the table
    public const float PressSeconds = 12f;       // from the first press
    public const float StallSeconds = 2f;        // no press for longer: the count starts again
    public const float FillSeconds = 10f;        // the fill not done in this: failed
    public const float OffSeconds = 5f;          // the owner's skill off for longer: the row may be taken
    public const long StaleSeconds = 60;         // the row's unix not touched for longer: the row may be taken
    public const long NoBlockLook = 120;         // no block anywhere: looked for again after this
    public const int MisfitRetries = 1;          // a misfit tile tried again after this many judgements, then skipped

    public enum Step { Fill, Done, Wall, Water, Refuse }
    public enum After { Wait, Done, Misfit, WallStood, Failed }
    public enum Cancel { Nothing, Remove, Keep }

    // ---- a new tile

    /// <summary>Fallback digging damage by shovel item name when game data is unavailable (0: unknown).</summary>
    public static int ShovelDamageByName(string name)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        if (name.IndexOf("Galaxite", StringComparison.Ordinal) >= 0) return 201;
        if (name.IndexOf("Octarine", StringComparison.Ordinal) >= 0) return 165;
        if (name.IndexOf("Scarlet", StringComparison.Ordinal) >= 0) return 94;
        if (name.IndexOf("Iron", StringComparison.Ordinal) >= 0) return 66;
        if (name.IndexOf("Tin", StringComparison.Ordinal) >= 0) return 41;
        if (name.IndexOf("Copper", StringComparison.Ordinal) >= 0) return 30;
        if (name.IndexOf("Wood", StringComparison.Ordinal) >= 0) return 20;
        return 0;
    }

    static bool IsKnownShovelDamage(int damage)
        => damage == 20 || damage == 30 || damage == 41 || damage == 66 || damage == 94 || damage == 165 || damage == 201;

    /// <summary>The presses a shovel needs to break the ground: ceil(hp ÷ damage) when both are read, else the known ground/shovel table, else PressesUnknown.</summary>
    public static int Expected(string ground, int damage, int hp = 0)
    {
        if (hp > 0 && damage > 0) return (hp + damage - 1) / damage;
        if (IsKnownShovelDamage(damage))
        {
            if (ground == "Dirt") return (60 + damage - 1) / damage;
            if (ground == "Stone") return (180 + damage - 1) / damage;
        }
        return PressesUnknown;
    }

    public static bool IsOpen(BasePlanGround g) => g != null && (g.State == Pit || g.State == Wall);
    /// <summary>The base's open row (pit · wall), the first; null: none. Done and water rows are closed.</summary>
    public static BasePlanGround OpenRow(IList<BasePlanGround> grounds)
    {
        if (grounds != null) foreach (var g in grounds) if (IsOpen(g)) return g;
        return null;
    }

    /// <summary>Why this member digs no new tile now ("" it may): the ground fix off, out of the main base, no shovel, an open
    /// row in the base.</summary>
    public static string MemberWhy(bool groundOn, bool inBase, bool shovel, IList<BasePlanGround> grounds)
        => MemberWhy(groundOn, inBase, shovel, grounds, out _);

    public static string MemberWhy(bool groundOn, bool inBase, bool shovel, IList<BasePlanGround> grounds, out bool noShovel)
    {
        noShovel = false;
        if (!groundOn) return "바닥 고르기 꺼짐";
        if (!inBase) return "본 기지 밖";
        if (!shovel) { noShovel = true; return "삽 없음"; }
        if (OpenRow(grounds) != null) return "기지에 메우지 않은 구덩이가 있음";
        return "";
    }

    /// <summary>A block of the tileset in my bag or a base chest.</summary>
    public static bool HasBlock(IList<GroundFixBlock> blocks, string tileset)
    {
        if (blocks != null) foreach (var b in blocks) if (b.N > 0 && b.Tileset == tileset) return true;
        return false;
    }

    /// <summary>A fix this member can do now (the tile not read): MemberWhy "", a block of its target, not left out.</summary>
    public static bool Doable(GroundFixCell c, string memberWhy, IList<GroundFixBlock> blocks, GroundFixBook book, long unix)
        => memberWhy == "" && HasBlock(blocks, c.To) && !(book != null && book.Out(c.X, c.Y, unix));

    /// <summary>Why the tile is not dug for target to now ("" it may be): its ground is to already, not a ground tile, a crop, near
    /// water, a ground the shovel cannot dig, or something on it.</summary>
    public static string TileWhy(GroundFixTile t, string to)
    {
        if (t.Wall || t.Water || t.Pit || string.IsNullOrEmpty(t.Ground)) return "땅 칸이 아님";
        if (t.Ground == to) return "이미 맞는 바닥";
        if (t.Crop) return "작물이 있음";
        if (t.NearWater) return "물 옆";
        if (t.NoDig) return "삽으로 못 파는 땅";
        if (t.Player) return "사람이 서 있음";
        if (t.Thing) return "물체가 있음";
        if (t.Floor) return "바닥재가 깔림";
        if (t.Rail) return "레일이 있음";
        return "";
    }

    /// <summary>The first fix in bed order this member can do whose tile is in view and reads fit (read: null out of view); null none.</summary>
    public static GroundFixCell? Next(IList<GroundFixCell> fixes, Func<int, int, GroundFixTile?> read, string memberWhy, IList<GroundFixBlock> blocks, GroundFixBook book, long unix)
    {
        if (fixes == null || memberWhy != "") return null;
        foreach (var c in fixes)
        {
            if (!Doable(c, memberWhy, blocks, book, unix)) continue;
            var t = read?.Invoke(c.X, c.Y);
            if (t == null || TileWhy(t.Value, c.To) != "") continue;
            return c;
        }
        return null;
    }

    /// <summary>The blocks of the target to take, in order: base chests first, then my bag; a Ground…Block before a Wall…Block.</summary>
    public static List<GroundFixBlock> TakeOrder(IList<GroundFixBlock> blocks, string to)
    {
        if (blocks == null) return new List<GroundFixBlock>();
        return blocks.Where(b => b.N > 0 && b.Tileset == to).OrderBy(b => b.InChest ? 0 : 1).ThenBy(b => b.Ground ? 0 : 1).ToList();
    }

    // ---- the record

    /// <summary>The row written (and saved) before the first shovel press.</summary>
    public static BasePlanGround NewPit(int x, int y, string was, string me, long unix, string to = "")
        => new BasePlanGround { X = x, Y = y, Was = was ?? "", To = to ?? "", Now = "", State = Pit, By = me ?? "", Unix = unix };

    /// <summary>Why the next shovel press is not made ("" it is): the row not mine, the tile not safe, no target block in my bag.
    /// The caller stops the skill on any.</summary>
    public static string PressWhy(BasePlanGround row, string me, GroundFixTile t, string to, bool toInBag)
    {
        if (!Mine(row, me)) return "다른 멤버가 맡음";
        string why = TileWhy(t, to);
        if (why != "") return why;
        if (!toInBag) return "목표 블록이 가방에 없음";
        return "";
    }

    /// <summary>A stop of the skill, by the tile read at the stop: before the row (nothing); the tile a pit or water (the row kept for the pit
    /// fill); else — ground, the dig not through or the pit filled — the row removed, whoever holds it.</summary>
    public static Cancel OnCancel(bool written, bool pitNow) => !written ? Cancel.Nothing : pitNow ? Cancel.Keep : Cancel.Remove;

    public static void Close(BasePlanGround g, string state, string now) { if (g == null) return; g.State = state; g.Now = now ?? ""; }

    /// <summary>An open row held by me (checked right before every shovel and fill press: not mine — the skill stops).</summary>
    public static bool Mine(BasePlanGround g, string me) => g != null && IsOpen(g) && !string.IsNullOrEmpty(me) && g.By == me;

    /// <summary>The filled tile read ground: the row done with it; a ground not to — the tile out until the next judgement (the
    /// second time: skipped). True: a misfit.</summary>
    public static bool Filled(BasePlanGround g, string ground, string to, GroundFixBook book)
    {
        Close(g, Done, ground);
        if (g == null || ground == to) return false;
        book?.Misfit(g.X, g.Y);
        return true;
    }

    /// <summary>A recorded pit with water on top: not filled — the row closed water (it stops no new dig), the tile out until the next
    /// judgement. The report line, said once a tile (null: said already).</summary>
    public static string CloseWater(BasePlanGround g, string now, GroundFixBook book)
    {
        if (g == null) return null;
        Close(g, Water, now);
        book?.Water(g.X, g.Y);
        return book == null || book.SayOnce($"water|{g.X}|{g.Y}") ? WaterLine(g.X, g.Y) : null;
    }

    // ---- the fill

    /// <summary>Right before a fill press: water on top (not lava) — not filled, the row closed water; walkable with no wall —
    /// done; a pit top with ground under it (FilledUnder) — done; a wall — mined; water over ground or a bridge, or no pit — refused; else
    /// the press.</summary>
    public static Step BeforeFill(GroundFixTile t)
    {
        if (t.Water && !t.Lava && !t.Wall) return Step.Water;
        if (FilledUnder(t)) return Step.Done;   // filled already under the pit layer: done, not refused
        switch (AIFillCross.Before(t.Walkable, t.Wall, t.GroundOrBridge, t.Water || t.Pit))
        {
            case AIFillCross.Press.Press: return Step.Fill;
            case AIFillCross.Press.AlreadyFilled: return Step.Done;
            case AIFillCross.Press.NotFillable: return t.Wall ? Step.Wall : Step.Refuse;
            default: return Step.Refuse;
        }
    }

    /// <summary>After a fill press: a wall stood; filled (walkable, no wall) — done, or a misfit when its ground is not to; not
    /// filled after FillSeconds — failed; else wait.</summary>
    public static After AfterFill(GroundFixTile t, string to, float elapsed)
    {
        if (t.Wall) return After.WallStood;
        if (AIFillCross.Filled(t.Walkable, t.Wall) || FilledUnder(t)) return t.Ground == to ? After.Done : After.Misfit;
        return elapsed > FillSeconds ? After.Failed : After.Wait;
    }

    /// <summary>A wall stood on the filled tile: mined at once with a pickaxe (true); without one the row is set to wall for a
    /// member with a pickaxe (false).</summary>
    public static bool WallStood(BasePlanGround row, bool pick)
    {
        if (pick) return true;
        Close(row, Wall, "");
        return false;
    }

    /// <summary>The fill failed: the tilesets to fill the pit with, in order — the target block once more, then the dug block put
    /// back; with no dug block (a full bag) the target block alone; none: the fix stops (StopText) and the row stays open.</summary>
    public static List<string> PutBack(string to, string was, bool haveTo, bool haveWas)
    {
        var l = new List<string>();
        if (haveTo) l.Add(to);
        if (haveWas) l.Add(was);
        return l;
    }

    // ---- the pit fill

    /// <summary>Down, combat or non-farm host work interrupts either skill. Danger alone interrupts only a leftover pit fill.</summary>
    public static bool LetGo(GroundFixMember m) => m == null || m.Down || m.Combat || (!m.NewTile && m.Danger) || m.Host && !m.HostFarm;

    /// <summary>The owner touches its row's unix every second while its skill runs. True: changed.</summary>
    public static bool Touch(BasePlanGround g, string me, long unix)
    {
        if (g == null || g.By != me || g.Unix == unix) return false;
        g.Unix = unix; return true;
    }

    /// <summary>The row may be taken by me: no owner, mine, the owner not in the world, its skill off over OffSeconds, or the row's
    /// unix not touched for over StaleSeconds.</summary>
    public static bool Free(BasePlanGround g, string me, IList<GroundFixMember> members, long unix)
    {
        if (g == null) return false;
        if (string.IsNullOrEmpty(g.By) || g.By == me) return true;
        GroundFixMember o = null;
        if (members != null) foreach (var m in members) if (m.Name == g.By) o = m;
        if (o == null || !o.InWorld) return true;
        if (!o.Running && o.OffFor > OffSeconds) return true;
        return unix - g.Unix > StaleSeconds;
    }

    /// <summary>The by and the unix written together.</summary>
    public static void TakeOver(BasePlanGround g, string me, long unix) { if (g == null) return; g.By = me; g.Unix = unix; }

    /// <summary>'/ai stop': my hold on the row let go (the row stays open for any member).</summary>
    public static bool Release(BasePlanGround g, string me)
    {
        if (g == null || g.By != me || !IsOpen(g)) return false;
        g.By = ""; return true;
    }

    /// <summary>A member that may fill the row: in the world and the base, free of other work, not letting go; a wall row: with a
    /// pickaxe; a pit row: a block in its bag or the base chests.</summary>
    public static bool CanFill(GroundFixMember m, BasePlanGround g, int chestBlocks)
    {
        if (m == null || g == null || !m.InWorld || !m.InBase || m.Busy || m.Off || LetGo(m)) return false;
        if (g.State == Wall) return m.Pick;
        return m.BagBlock || chestBlocks > 0;
    }

    /// <summary>The filler of the row: of the members that may fill it, one with a block in its bag first (a pit row), then the nearest.
    /// null: none.</summary>
    public static string PickFiller(BasePlanGround g, IList<GroundFixMember> members, int chestBlocks)
    {
        GroundFixMember best = null; float bestD = 0f;
        if (members == null) return null;
        foreach (var m in members)
        {
            if (!CanFill(m, g, chestBlocks)) continue;
            float dx = m.X - g.X, dy = m.Y - g.Y, d = dx * dx + dy * dy;
            bool bag = g.State != Wall && m.BagBlock, bestBag = best != null && g.State != Wall && best.BagBlock;
            if (best == null || bag && !bestBag || bag == bestBag && d < bestD) { best = m; bestD = d; }
        }
        return best?.Name;
    }

    /// <summary>My turn at a step boundary (no skill of mine runs): the base's open row I fill now — mine already, or free and I am its
    /// filler (then the by and the unix are mine); null: nothing for me. Only rows of the record are filled.</summary>
    public static BasePlanGround Turn(IList<BasePlanGround> grounds, string me, IList<GroundFixMember> members, int chestBlocks, long unix)
    {
        var g = OpenRow(grounds);
        if (g == null) return null;
        GroundFixMember self = null;
        if (members != null) foreach (var m in members) if (m.Name == me) self = m;
        if (!CanFill(self, g, chestBlocks)) return null;
        if (g.By == me) return g;
        if (!Free(g, me, members, unix)) return null;
        if (PickFiller(g, members, chestBlocks) != me) return null;
        TakeOver(g, me, unix);
        return g;
    }

    /// <summary>The first tick of a taken row (and after a wall is mined): a wall — the wall row; walkable with no wall, or a pit with ground
    /// under (FilledUnder) — done at once; water on top (not lava) — closed water; else (a pit, lava) — filled.</summary>
    public static Step Look(GroundFixTile t)
    {
        if (t.Wall) return Step.Wall;
        if (t.Walkable || FilledUnder(t)) return Step.Done;
        if (t.Water && !t.Lava) return Step.Water;
        return Step.Fill;
    }

    /// <summary>A pit top with a ground or bridge layer under it and no water: a block (or a hand) filled it already and the pit layer is not
    /// gone yet — taken as filled (a press there would stand a wall); a dug tile is the pit layer alone.</summary>
    public static bool FilledUnder(GroundFixTile t) => t.Pit && t.GroundOrBridge && !t.Water && !t.Wall;

    /// <summary>The blocks the pit fill uses, in order: my bag first, then the base chests; in each the row's to, then its was, then
    /// any other ground; a Ground…Block before a Wall…Block.</summary>
    public static List<GroundFixBlock> FillOrder(IList<GroundFixBlock> blocks, string to, string was)
    {
        if (blocks == null) return new List<GroundFixBlock>();
        return blocks.Where(b => b.N > 0 && !string.IsNullOrEmpty(b.Tileset))
            .OrderBy(b => b.InChest ? 1 : 0).ThenBy(b => b.Tileset == to ? 0 : b.Tileset == was ? 1 : 2).ThenBy(b => b.Ground ? 0 : 1).ToList();
    }

    // ---- words

    /// <summary>A failure's why as one key (its numbers — tiles, counts — left out): the same why on another tile or way is the same.</summary>
    public static string WhyKey(string why) => System.Text.RegularExpressions.Regex.Replace(why ?? "", @"-?\d+", "#");

    public static string WaterLine(int x, int y) => $"바닥 고르기 칸 ({x},{y})에 물이 차 메우지 않음";
    public static string StopText(int x, int y) => $"밭 바닥 고르기를 멈춤 — ({x},{y}) 구덩이를 메우지 못함";
    public static string NoBlockText() => "밭 구덩이를 메울 땅 블록이 가방에도 기지 상자에도 없음";
    public static string LavaNoBlockText(int x, int y) => $"밭 구덩이 ({x},{y})에 용암 — 용암을 받는 블록이 가방에 없음";
    public static string ShovelFact(GroundFixChestShovel chest, IList<string> peers, string brokenId)
    {
        bool shared = peers != null && peers.Count > 0;
        string fact;
        if (chest.Id != null && !chest.NoPath) fact = $"내 가방 삽 없음, 기지 상자에 {chest.Id} 있음";
        else if (chest.NoPath && shared) fact = $"내 가방 삽 없음, 동료 {string.Join("·", peers)} 보유(기지 상자에 {chest.Id} 있음·가는 길 없음)";
        else if (chest.NoPath) fact = $"내 가방 삽 없음, 기지 상자에 {chest.Id} 있음(가는 길 없음)";
        else if (shared) fact = $"내 가방·기지 상자에 삽 없음, 동료 {string.Join("·", peers)} 보유";
        else fact = "가방·기지 상자·동료 모두 삽 없음";
        return string.IsNullOrEmpty(brokenId) ? fact : $"{fact}, 가방의 {brokenId} 망가짐";
    }

    /// <summary>The farm report's ground fix part: "바닥 고르기 남은 4칸(Stone) · 블록 모자람: WallStoneBlock 3개 더 있으면 CarrockSeed 3칸(호스트 가방에 5) · …"
    /// (the fix tiles left and their targets, each crop cut for blocks — its words saved at the judgement, the water lines not said yet); "" with none.</summary>
    public static string ReportLine(int left, IList<string> targets, IList<string> blockShort, IList<string> water, string shovelFact = null)
    {
        var parts = new List<string>();
        if (left > 0)
        {
            string fact = string.IsNullOrEmpty(shovelFact) ? "" : " · " + shovelFact;
            parts.Add($"바닥 고르기 남은 {left}칸({string.Join("·", targets ?? new List<string>())}{fact})");
        }
        if (blockShort != null && blockShort.Count > 0) parts.Add("블록 모자람: " + string.Join(", ", blockShort));
        if (water != null) parts.AddRange(water);
        return string.Join(" · ", parts);
    }
}

/// <summary>Batch-fetch sizing and chest ordering for ground-fix blocks.</summary>
public static class FarmGroundFixBatchRules
{
    public static int AskCount(int needCount, int bagRoom, out bool bagFull)
    {
        if (bagRoom <= 0)
        {
            bagFull = true;
            return 0;
        }
        bagFull = false;
        return Math.Max(1, Math.Min(needCount, bagRoom));
    }

    public static int CompareChestPriority(int cntA, float distA, int ax, int ay, int cntB, float distB, int bx, int by, int ask)
    {
        bool fullA = cntA >= ask;
        bool fullB = cntB >= ask;
        if (fullA != fullB) return fullA ? -1 : 1;
        int cmp = distA.CompareTo(distB);
        if (cmp != 0) return cmp;
        if (ax != bx) return ax.CompareTo(bx);
        return ay.CompareTo(by);
    }
}
