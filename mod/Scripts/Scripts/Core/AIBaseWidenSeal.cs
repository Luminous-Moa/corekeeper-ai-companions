// AIBaseWidenSeal — 기지 넓히기 1차 X2 (plan-6 3.3 · 3.4 · 3.5 · 3.7 · 3.9; 4.1 X0 갈래, HEAD 2026-11-19): the pure rules after the dig that
// the X0 probes decided. Unity-free: core-tests BASEWIDENSEAL · BASEWIDENDOORCORE.
//   SealKind     a tile to close: Wall (bare ground, items on it only, **water** — X0-4ⓙ: a wall stands on water, HEAD: water is an ordinary
//                tile) · Break (a natural object — grass, a mushroom, a flower, a rock: X0-4ⓘ the mod refuses a wall over one, 사용자 결정 Q5: break
//                it and wall the tile) · Pull (laid floor, tilled ground, a crop, a person's object, the core / a spawn pad / a statue / a scene
//                object, lava · a pit — the wall goes one tile in) · Unknown (not read). X0-4: a wall stands beside floor · tilled ground · a
//                torch · a chest · a door, so no neighbour kind stops a pull
//   SealTiles    U (the open tiles of T, the exit tiles with no door), R (4-next to U, out of I, not a wall nor a door, not an exit tile) less
//                the original way in (rim0, beside an open B0 tile), the job's door spots · keeps, left_open, the record's door_wait spots;
//                each R tile by SealKind (three failures: Pull); a pull walls every U tile beside it unless one is an exit tile, a door spot's
//                inside tile or failed three times — then the tile is left open. A keep (side) walls the U tiles beside it the same way.
//                At most MaxSealTiles; tiles not read wait
//   SealFailed   the fail count of a tile: every failure (the mod refused, the game did not take it, no stand, the pickup failed) counts;
//                a mob or a person in the way, blocks short, danger do not (3.4 꼭2)
//   SealNote     the count written into the job: new left_open, keeps that could not be pulled → open, a keep with nothing left → kept
//   SealOrder    the walls as gaps (8-next) and batches of 7, the nearest gap first
//   LostDoors    once at the seal's start (doors_judged): fell (the door gone) · side (o in R0, out of J: keep o) · inside (o in J); a spot
//                for fell · inside by ExitSpotOk (X0-2: a door only between two walls; a floor tile takes one), shared when two pick one
//   DoorSource   3.5's order ① the fallen door ② a picked partition door ③ a bag ④ a known chest ⑤ a base chest not tried ⑥ a craft ⑦ none
//   DoorWaitSources  the cheap check's sources (③ ④ ⑥ through the caller's share filter) not in skip
//   DoorItem     the door to make (the lost one's when a station here makes it, else the fewest materials)
//   CraftPlan    the materials: the bag, then the chests within 10 of the bench as the game uses them (X0-9ⓑ), then other allowed chests;
//                a bench chest with the host's share held → everything into the bag first (하3)
//   ChestSpot    a spot for a new block chest (X0-5: a chest is made by hand — no station asked)
//   KeepFor      the natural wall blocks T1 leaves in a member's bag while a job it works on is open (behind SealFlow)
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>What the seal reads of one tile now (the game fills it from the live tile and the objects on it).</summary>
public struct SealCell
{
    public char Code;        // the area code ('.' '=' '~' '^' 'D' 'O' 'N' '#' 'B' 'S' 'f' '?'; '\0' not read)
    public bool Tilled;      // dug-up / watered ground
    public string Obj;       // "" none · "person" (a person's object or a crop) · "natural" (a wild plant, a mushroom, a rock) · "fixed" (core, spawn pad, respawn, statue, scene)
    public bool Items;       // dropped items on it
    public bool KeepOpen;    // current base path, plot or station access
    public static SealCell Of(char code, string obj = "", bool tilled = false, bool items = false) => new SealCell { Code = code, Obj = obj ?? "", Tilled = tilled, Items = items };
}

public enum SealKindOf { Wall, Break, Pull, Unknown }
public enum SealMiss { ModRefused, GameRefused, NoStand, PickFailed, Mob, NoBlocks, Danger, AccessChanged }

/// <summary>One count of the tiles to close (never saved: counted again from the saved fields and the live tiles).</summary>
public sealed class SealPlan
{
    public readonly List<(int x, int y)> U = new List<(int x, int y)>();
    public readonly List<(int x, int y)> R = new List<(int x, int y)>();           // every tile to close (walls, breaks, pulls' reasons)
    public readonly List<(int x, int y)> Walls = new List<(int x, int y)>();       // R tiles that get a wall (Break ones too)
    public readonly List<(int x, int y)> Breaks = new List<(int x, int y)>();      // the natural object to break first (Q5)
    public readonly List<(int ux, int uy, int nx, int ny)> Pulls = new List<(int ux, int uy, int nx, int ny)>();   // a wall at u for n
    public readonly List<((int x, int y) n, string why)> LeftOpen = new List<((int x, int y) n, string why)>();
    internal readonly HashSet<(int x, int y)> Reconsidered = new HashSet<(int x, int y)>();
    public readonly List<(int x, int y)> KeepFailed = new List<(int x, int y)>();  // a side keep whose pulls cannot be made
    public readonly List<(int x, int y)> MakeFailed = new List<(int x, int y)>();  // X14: a made spot whose side wall cannot stand (its spot)
    public readonly List<(int x, int y)> Unknown = new List<(int x, int y)>();     // not read now (waits)
    public bool Over;                                                              // more than MaxSealTiles: the nearest kept
    /// <summary>The tiles that still get a wall now (the walls and the distinct pull tiles).</summary>
    public List<(int x, int y)> Targets()
    {
        var l = new List<(int x, int y)>(Walls); var seen = new HashSet<(int x, int y)>(Walls);
        foreach (var p in Pulls) if (seen.Add((p.ux, p.uy))) l.Add((p.ux, p.uy));
        return l;
    }
    public int Need => Targets().Count;
    public bool Done => Walls.Count == 0 && Pulls.Count == 0 && Unknown.Count == 0;
}

/// <summary>3.5 ⑥ / 3.9: the materials of a craft — taken into the bag first from these chests, or short.</summary>
public sealed class CraftPlan
{
    public bool Ok;
    public readonly List<(int x, int y, string item, int n)> Takes = new List<(int x, int y, string item, int n)>();
    public readonly List<(string item, int n)> Short = new List<(string item, int n)>();
    public string ShortText() => string.Join(", ", Short.ConvertAll(s => s.item + " " + s.n.ToString(CultureInfo.InvariantCulture)));
}

/// <summary>3.5 ②~⑥: what the members have of doors now (the game fills it; chests already through the share filter).</summary>
public sealed class DoorFacts
{
    public string Worker = "";
    public readonly List<(string member, int n)> Bags = new List<(string member, int n)>();                     // ③ members with a door in the bag (nearest first)
    public readonly List<(int x, int y, int n)> KnownChests = new List<(int x, int y, int n)>();               // ④ base chests known to hold a door (nearest first)
    public readonly List<(int x, int y)> BaseChests = new List<(int x, int y)>();                              // ⑤ every base chest (remembered or not)
    public float FromX, FromY;                                                                                  // ⑤ nearest to here
    public bool CanCraft; public string CraftWhy = "";                                                          // ⑥
}

/// <summary>3.9: where a new block chest may stand (the game fills the tests).</summary>
public sealed class ChestSpotRules
{
    public Func<(int x, int y), bool> Ok;              // OldFilterKept · inside I · no design slot · no path / farm zone · not by a door · not the base point and its 4
    public readonly HashSet<(int x, int y)> Avoid = new HashSet<(int x, int y)>();   // the job's door spots and door_wait spots (and their 4 kept too)
    public Func<(int x, int y), bool> PathOk;          // the base plan's path rule 7 on the map with that chest (the nearest PathChecks only)
    public int PathChecks = 20;
}

public static partial class AIBaseWiden
{
    public const int MaxSealTiles = 170;           // 3.3 '크기': a safety cap (blocks short: P4 waits, Q3 never cuts the job)
    public const int SealFailMax = 3;              // 3.4: three failures at a tile → a pull (R) / left open (a pull tile)
    public const int SealTurnTiles = 14;           // 3.4: two batches a turn
    public const int SealBatch = 7;
    public const string SrcFellPick = "fell_pick", SrcPart = "part", SrcBag = "bag", SrcChest = "chest", SrcLook = "look", SrcCraft = "craft";
    static readonly int[] Qx = { 1, -1, 0, 0 }, Qy = { 0, 0, 1, -1 };
    static bool WallCode(char c) => c == '#' || c == 'B' || c == 'S' || c == 'f';
    static bool OpenCell(SealCell c) => AIBaseAreaMap.IsOpen(c.Code);
    /// <summary>An open tile (ground, floor, water, an object's tile, a spawn pad) — the game side's one reading.</summary>
    public static bool SealOpen(SealCell c) => OpenCell(c);

    // ------------------------------------------------------------------ 3.3 the tiles to close

    /// <summary>3.3 SealKind with the X0 branches (water a wall tile; a natural object broken first — Q5).</summary>
    public static SealKindOf SealKind(SealCell c)
    {
        switch (c.Code)
        {
            case '\0': case '?': return SealKindOf.Unknown;
            case '^': case 'N': case '=': return SealKindOf.Pull;
        }
        if (WallCode(c.Code) || c.Code == 'D') return SealKindOf.Unknown;   // not a tile to close (never asked)
        if (c.KeepOpen || c.Tilled) return SealKindOf.Pull;
        if (c.Obj == "natural") return SealKindOf.Break;
        if (c.Obj == "person" || c.Obj == "fixed" || c.Code == 'O') return SealKindOf.Pull;
        return SealKindOf.Wall;   // '.' bare ground (items on it only), '~' water (X0-4ⓙ, HEAD)
    }
    public const string KeepOpenWhy = "기지 통로·밭·시설 조작 자리";
    static string PullWhy(SealCell c) => c.KeepOpen ? KeepOpenWhy : c.Code == '^' ? "용암·구덩이" : c.Code == '=' ? "깐 바닥" : c.Tilled ? "일군 흙·밭" : c.Code == 'N' ? "받침·보호 칸" : "놓은 물건";

    /// <summary>The fail count of tile t in the job (3.4).</summary>
    public static int FailsAt(BasePlanDig d, (int x, int y) t) { var f = d?.Fails.Find(x => x.X == t.x && x.Y == t.y); return f?.N ?? 0; }
    /// <summary>3.4 꼭2: a failure at t — counted (returns the new count) unless it was a mob / a person in the way, blocks short or danger (0).</summary>
    public static int SealFailed(BasePlanDig d, (int x, int y) t, SealMiss why)
    {
        if (d == null || why == SealMiss.Mob || why == SealMiss.NoBlocks || why == SealMiss.Danger || why == SealMiss.AccessChanged) return 0;
        var f = d.Fails.Find(x => x.X == t.x && x.Y == t.y);
        if (f == null) d.Fails.Add(f = new WidenFail { X = t.x, Y = t.y });
        return ++f.N;
    }

    static HashSet<(int x, int y)> Set(IEnumerable<(int x, int y)> l) => l == null ? new HashSet<(int x, int y)>() : new HashSet<(int x, int y)>(l);

    static HashSet<(int x, int y)> StillLeftOpen(BasePlanDig d, SealPlan p, Func<int, int, SealCell> cell)
    {
        var held = new HashSet<(int x, int y)>();
        foreach (var t in d.LeftOpen)
        {
            if (t.Why == KeepOpenWhy)
            {
                var c = cell(t.X, t.Y);
                if (!c.KeepOpen && c.Code != '?' && c.Code != '\0') { p.Reconsidered.Add((t.X, t.Y)); continue; }
            }
            held.Add((t.X, t.Y));
        }
        return held;
    }

    /// <summary>
    /// plan-6 3.3: the tiles to close now. baseNow: the S4 inside ∪ every job's dug tiles; doorWait: the record's open spots; cell: the live
    /// read. raw: R0 — the job's door spots and keeps not left out (LostDoors reads it at the seal's start).
    /// </summary>
    public static SealPlan SealTiles(BasePlanDig d, IEnumerable<(int x, int y)> baseNow, IEnumerable<(int x, int y)> doorWait, Func<int, int, SealCell> cell, bool raw = false)
    {
        var p = new SealPlan();
        if (d == null || cell == null) return p;
        if (d.Resealed && !raw)   // 1차 X4 (plan-6 3.8 reseal): the seal after the edge walls the new gap tiles only, then store
        {
            ResealPlan(d, p, cell, doorWait, baseNow);   // X9 (review-impl1 꼭2 · 하11): failures counted, a natural object broken, a pull left open and told, the way in kept
            return p;
        }
        var now = Set(baseNow);
        var T = AreaOf(d); var B0 = Base0Of(d, now);
        var I = new HashSet<(int x, int y)>(B0); I.UnionWith(T); I.UnionWith(now);
        var E = new HashSet<(int x, int y)>(); foreach (var e in d.Exits0) E.Add((e.X, e.Y));
        var rim = new HashSet<(int x, int y)>(Tiles(d.Rim0));
        var U = new HashSet<(int x, int y)>();
        foreach (var t in T) if (OpenCell(cell(t.x, t.y))) U.Add(t);
        foreach (var e in E) { var c = cell(e.x, e.y); if (c.Code != 'D' && OpenCell(c)) U.Add(e); }
        var X = StillLeftOpen(d, p, cell);
        if (doorWait != null) foreach (var w in doorWait) X.Add(w);
        var spotIn = new HashSet<(int x, int y)>();
        foreach (var e in d.LostDoors)
        {
            if (e.HasSpot) { spotIn.Add((e.AX, e.AY)); if (!raw) X.Add((e.SX, e.SY)); }
            if (e.HasKeep && !raw) X.Add((e.KX, e.KY));
        }
        bool OpenB0((int x, int y) b) { if (!B0.Contains(b)) return false; var c = cell(b.x, b.y); return c.Code != 'D' && OpenCell(c); }
        bool WayIn((int x, int y) n)
        {
            if (d.Snap && !rim.Contains(n)) return false;
            for (int k = 0; k < 4; k++) if (OpenB0((n.x + Qx[k], n.y + Qy[k]))) return true;
            return false;
        }
        var R = new HashSet<(int x, int y)>(); var unknown = new HashSet<(int x, int y)>();
        foreach (var u in U)
            for (int k = 0; k < 4; k++)
            {
                var n = (u.x + Qx[k], u.y + Qy[k]);
                if (I.Contains(n) || E.Contains(n) || R.Contains(n) || X.Contains(n)) continue;
                var c = cell(n.Item1, n.Item2);
                if (c.Code == '\0' || c.Code == '?') { unknown.Add(n); continue; }
                if (WallCode(c.Code) || c.Code == 'D') continue;
                if (WayIn(n)) continue;
                R.Add(n);
            }
        p.U.AddRange(Sorted(U)); p.Unknown.AddRange(Sorted(unknown));
        bool CantPull((int x, int y) u) => E.Contains(u) || spotIn.Contains(u) || cell(u.x, u.y).KeepOpen || FailsAt(d, u) >= SealFailMax;
        void PullAround((int x, int y) n, string why, bool keep)
        {
            var us = new List<(int x, int y)>();
            for (int k = 0; k < 4; k++) { var u = (n.x + Qx[k], n.y + Qy[k]); if (U.Contains(u) && !(keep && E.Contains(u))) us.Add(u); }
            if (us.Exists(CantPull))
            {
                if (keep) p.KeepFailed.Add(n); else p.LeftOpen.Add((n, why));
                return;
            }
            foreach (var u in us) p.Pulls.Add((u.x, u.y, n.x, n.y));
        }
        foreach (var n in Sorted(R))
        {
            p.R.Add(n);
            var c = cell(n.x, n.y);
            if (c.KeepOpen) { p.LeftOpen.Add((n, PullWhy(c))); continue; }
            var kind = FailsAt(d, n) >= SealFailMax ? SealKindOf.Pull : SealKind(c);
            if (kind == SealKindOf.Wall || kind == SealKindOf.Break) { p.Walls.Add(n); if (kind == SealKindOf.Break) p.Breaks.Add(n); }
            else if (kind == SealKindOf.Pull) PullAround(n, FailsAt(d, n) >= SealFailMax ? "세 번 막지 못함" : PullWhy(c), false);
        }
        if (!raw) foreach (var e in d.LostDoors) if (e.HasKeep && e.State != WidenLostDoor.Open) PullAround((e.KX, e.KY), "", true);
        // X14 (HEAD 2026-11-19): a made spot's side tiles get walls (a natural object broken first); three failures or a pull kind there → the spot open
        if (!raw)
            foreach (var e in d.LostDoors)
            {
                if (e.Make.Count == 0 || !e.HasSpot || e.Ended) continue;
                foreach (var m in e.Make)
                {
                    var c = cell(m.x, m.y);
                    if (c.Code == '\0' || c.Code == '?') { if (!p.Unknown.Contains(m)) p.Unknown.Add(m); continue; }
                    if (WallCode(c.Code)) continue;
                    var k = SealKind(c);
                    if (FailsAt(d, m) >= SealFailMax || c.Code == 'D' || k == SealKindOf.Pull || k == SealKindOf.Unknown) { if (!p.MakeFailed.Contains((e.SX, e.SY))) p.MakeFailed.Add((e.SX, e.SY)); continue; }
                    if (p.Walls.Contains(m)) continue;
                    p.R.Add(m); p.Walls.Add(m); if (k == SealKindOf.Break) p.Breaks.Add(m);
                }
            }
        if (p.Walls.Count + p.Pulls.Count > MaxSealTiles)
        {
            p.Over = true;
            int keepWalls = Math.Max(0, MaxSealTiles - p.Pulls.Count);
            if (p.Walls.Count > keepWalls) { var cut = new HashSet<(int x, int y)>(p.Walls.GetRange(keepWalls, p.Walls.Count - keepWalls)); p.Walls.RemoveRange(keepWalls, p.Walls.Count - keepWalls); p.Breaks.RemoveAll(cut.Contains); }
        }
        return p;
    }
    static List<(int x, int y)> Sorted(IEnumerable<(int x, int y)> s) { var l = new List<(int x, int y)>(s); l.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x)); return l; }

    /// <summary>3.3 · 3.5: the count written into the job — the new left_open (returned, told once each), keeps that cannot be pulled → open (and
    /// the keep tile left open), a side whose keep has no open tile beside it any more → kept.</summary>
    public static List<((int x, int y) n, string why)> SealNote(BasePlanDig d, SealPlan p)
    {
        var said = new List<((int x, int y) n, string why)>();
        if (d == null || p == null) return said;
        d.LeftOpen.RemoveAll(l => l.Why == KeepOpenWhy && p.Reconsidered.Contains((l.X, l.Y)));
        foreach (var l in p.LeftOpen)
            if (!d.LeftOpen.Exists(x => x.X == l.n.x && x.Y == l.n.y)) { d.LeftOpen.Add(new WidenLeftOpen { X = l.n.x, Y = l.n.y, Why = l.why }); said.Add(l); }
        foreach (var e in d.LostDoors)
        {
            if (!e.HasKeep || e.Ended) continue;
            if (p.KeepFailed.Contains((e.KX, e.KY))) { e.State = WidenLostDoor.Open; said.Add(((e.KX, e.KY), "문 옆을 막지 못해")); continue; }
            if (!p.Pulls.Exists(x => x.nx == e.KX && x.ny == e.KY)) e.State = WidenLostDoor.Kept;
        }
        // X14: a made spot whose side wall cannot stand — open (told: 직접 막아 줘), its side tiles no longer walled
        foreach (var e in d.LostDoors)
        {
            if (e.Make.Count == 0 || e.Ended || !p.MakeFailed.Contains((e.SX, e.SY))) continue;
            e.State = WidenLostDoor.Open;
            if (!d.LeftOpen.Exists(x => x.X == e.SX && x.Y == e.SY)) d.LeftOpen.Add(new WidenLeftOpen { X = e.SX, Y = e.SY, Why = "문 자리 양옆에 벽을 세울 수 없어서" });
            said.Add(((e.SX, e.SY), "문 자리 양옆에 벽을 세울 수 없어서"));
        }
        return said;
    }

    /// <summary>3.3 '틈 나누기': the tiles to wall as gaps (8-next, AIBaseEdgeCore.Group's joining) cut into batches of 7, the gap nearest (fx, fy) first.</summary>
    public static List<List<(int x, int y)>> SealOrder(IList<(int x, int y)> tiles, float fx, float fy)
    {
        var res = new List<List<(int x, int y)>>();
        if (tiles == null || tiles.Count == 0) return res;
        var left = new HashSet<(int x, int y)>(tiles); var gaps = new List<List<(int x, int y)>>();
        foreach (var t0 in Sorted(tiles))
        {
            if (!left.Remove(t0)) continue;
            var g = new List<(int x, int y)>(); var q = new Queue<(int x, int y)>(); q.Enqueue(t0);
            while (q.Count > 0) { var c = q.Dequeue(); g.Add(c); for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) { var n = (c.x + dx, c.y + dy); if (left.Remove(n)) q.Enqueue(n); } }
            g.Sort((a, b) => Cmp(a, b, fx, fy));
            gaps.Add(g);
        }
        float D((int x, int y) a) => (a.x - fx) * (a.x - fx) + (a.y - fy) * (a.y - fy);
        gaps.Sort((a, b) => D(a[0]).CompareTo(D(b[0])));
        foreach (var g in gaps) for (int i = 0; i < g.Count; i += SealBatch) res.Add(g.GetRange(i, Math.Min(SealBatch, g.Count - i)));
        return res;
    }

    // ------------------------------------------------------------------ 3.5 the exits lost (once at the seal's start)

    /// <summary>
    /// plan-6 3.5 ExitSpotOk (X0-2: a door goes only between two walls — one wall side refused, open ground refused; a floor tile takes one): s ∈
    /// R0, one neighbour along the axis in U or an open tile of I, the other an open tile out of I and R0, the two across the axis a wall now or
    /// an R0 tile that gets a wall (wall: Wall / Break). Returns the inside / outside tiles.
    /// </summary>
    public static bool ExitSpotOk((int x, int y) s, bool ew, ICollection<(int x, int y)> r0, ICollection<(int x, int y)> u, ICollection<(int x, int y)> inside, Func<int, int, SealCell> cell, out (int x, int y) a, out (int x, int y) o)
    {
        a = o = default;
        if (r0 == null || !r0.Contains(s) || cell == null) return false;
        var p1 = ew ? (s.x - 1, s.y) : (s.x, s.y - 1); var p2 = ew ? (s.x + 1, s.y) : (s.x, s.y + 1);
        var q1 = ew ? (s.x, s.y - 1) : (s.x - 1, s.y); var q2 = ew ? (s.x, s.y + 1) : (s.x + 1, s.y);
        bool In((int x, int y) t) => u.Contains(t) || inside.Contains(t) && OpenCell(cell(t.x, t.y));
        bool Out((int x, int y) t) => !inside.Contains(t) && !r0.Contains(t) && OpenCell(cell(t.x, t.y));
        bool Side((int x, int y) t) { var c = cell(t.x, t.y); if (WallCode(c.Code)) return true; if (!r0.Contains(t)) return false; var k = SealKind(c); return k == SealKindOf.Wall || k == SealKindOf.Break; }
        if (!Side(q1) || !Side(q2)) return false;
        if (In(p1) && Out(p2)) { a = p1; o = p2; return true; }
        if (In(p2) && Out(p1)) { a = p2; o = p1; return true; }
        return false;
    }

    /// <summary>
    /// X14 (HEAD 2026-11-19, 사용자 결정 '문 달 자리가 아예 없는 출구'): s made a door spot by walls — as ExitSpotOk (s ∈ R0, one tile along the axis in U
    /// or an open tile of I, the other an open tile out of I and R0), but a tile across the axis that is neither a wall nor an R0 tile getting one
    /// may be walled too: an open tile out of I and R0 whose kind is a wall or a natural object to break (never a pull kind — floor, tilled ground,
    /// a person's object, lava —, a door, a tile not read, nor a base tile). Returns those tiles to wall (empty: none needed — ExitSpotOk holds;
    /// null: s cannot be made a spot this way).
    /// </summary>
    public static List<(int x, int y)> SpotMake((int x, int y) s, bool ew, ICollection<(int x, int y)> r0, ICollection<(int x, int y)> u, ICollection<(int x, int y)> inside, Func<int, int, SealCell> cell, out (int x, int y) a, out (int x, int y) o)
    {
        a = o = default;
        if (r0 == null || !r0.Contains(s) || cell == null) return null;
        var p1 = ew ? (s.x - 1, s.y) : (s.x, s.y - 1); var p2 = ew ? (s.x + 1, s.y) : (s.x, s.y + 1);
        var q1 = ew ? (s.x, s.y - 1) : (s.x - 1, s.y); var q2 = ew ? (s.x, s.y + 1) : (s.x + 1, s.y);
        bool In((int x, int y) t) => u.Contains(t) || inside.Contains(t) && OpenCell(cell(t.x, t.y));
        bool Out((int x, int y) t) => !inside.Contains(t) && !r0.Contains(t) && OpenCell(cell(t.x, t.y));
        if (In(p1) && Out(p2)) { a = p1; o = p2; } else if (In(p2) && Out(p1)) { a = p2; o = p1; } else return null;
        var make = new List<(int x, int y)>();
        foreach (var q in new[] { q1, q2 })
        {
            var c = cell(q.Item1, q.Item2);
            if (WallCode(c.Code)) continue;
            var k = SealKind(c);
            if (r0.Contains(q)) { if (k == SealKindOf.Wall || k == SealKindOf.Break) continue; return null; }
            if (inside.Contains(q) || u.Contains(q) || !OpenCell(c) || c.Code == 'D' || (k != SealKindOf.Wall && k != SealKindOf.Break)) return null;
            make.Add(q);
        }
        return make;
    }

    /// <summary>
    /// plan-6 3.5 '잃은 출입구 판정' (once at the seal's start): each exit e of exits0 — the door gone: fell; standing with o in R0 and out of J:
    /// side (o kept); standing with o in J: inside; else as it was (and a dead end in rim0: nothing). fell · inside get a spot (SpotFor); two
    /// picking one spot share it. r0: SealTiles(raw).
    /// </summary>
    public static List<WidenLostDoor> LostDoors(BasePlanDig d, SealPlan r0, IEnumerable<(int x, int y)> baseNow, Func<int, int, SealCell> cell, IEnumerable<(int x, int y)> keepOut = null)
    {
        var l = new List<WidenLostDoor>();
        if (d == null || r0 == null || cell == null) return l;
        var now = Set(baseNow);
        var T = AreaOf(d); var B0 = Base0Of(d, now);
        var J = new HashSet<(int x, int y)>(B0); J.UnionWith(T);
        var I = new HashSet<(int x, int y)>(J); I.UnionWith(now);
        var R0 = new HashSet<(int x, int y)>(r0.R); var U = new HashSet<(int x, int y)>(r0.U);
        var rim = new HashSet<(int x, int y)>(Tiles(d.Rim0));
        // review-impl2 하A: a made spot's wall never stands on another way out — an exit's tile or its outside tile (a kept host door's too), the
        // caller's keepOut (the record's door_wait spots and their a · o), a tile beside an open tile of B0 (the way in left: WayIn); the spots judged
        // before are checked in SpotFor
        var noWall = new HashSet<(int x, int y)>();
        foreach (var e in d.Exits0) { noWall.Add((e.X, e.Y)); noWall.Add((e.OX, e.OY)); }
        if (keepOut != null) noWall.UnionWith(keepOut);
        bool NoWall((int x, int y) t)
        {
            if (noWall.Contains(t)) return true;
            for (int k = 0; k < 4; k++) { var b = (t.x + Qx[k], t.y + Qy[k]); if (B0.Contains(b) && cell(b.Item1, b.Item2).Code != 'D' && OpenCell(cell(b.Item1, b.Item2))) return true; }
            return false;
        }
        foreach (var e in d.Exits0)
        {
            var o = (e.OX, e.OY);
            if (d.Snap && !J.Contains(o) && !rim.Contains(o)) continue;   // a dead end when made (o in T is never in rim0)
            bool door = cell(e.X, e.Y).Code == 'D';
            string kind = !door ? WidenLostDoor.Fell : R0.Contains(o) && !J.Contains(o) ? WidenLostDoor.Side : J.Contains(o) ? WidenLostDoor.Inside : "";
            if (kind == "") continue;
            var x = new WidenLostDoor { EX = e.X, EY = e.Y, Kind = kind };
            if (kind == WidenLostDoor.Side) { x.HasKeep = true; x.KX = o.Item1; x.KY = o.Item2; }
            else SpotFor(x, e, R0, U, I, cell, l, NoWall);
            l.Add(x);
        }
        return l;
    }

    // 3.5 '문 자리 spot' 차례: 1 the first R0 tile along the old passage outward; 2 the spots of its gap (8-next R0 tiles), nearest it first; 3
    // the spots of the other gaps, nearest e first; 4 none: tile 1 (or the first R0 tile beyond e) written as the spot left open
    static void SpotFor(WidenLostDoor x, WidenDoor e, HashSet<(int x, int y)> r0, HashSet<(int x, int y)> u, HashSet<(int x, int y)> inside, Func<int, int, SealCell> cell, List<WidenLostDoor> before, Func<(int x, int y), bool> noWall = null)
    {
        int sx = Math.Sign(e.OX - e.X), sy = Math.Sign(e.OY - e.Y);
        (int x, int y)? line = null;
        for (int i = 1; i <= 4 && line == null; i++) { var t = (e.X + sx * i, e.Y + sy * i); if (r0.Contains(t)) line = t; }
        bool Ok((int x, int y) s, out bool ew, out (int x, int y) a, out (int x, int y) o)
        {
            ew = e.EW;
            if (ExitSpotOk(s, ew, r0, u, inside, cell, out a, out o)) return true;
            ew = !e.EW;
            return ExitSpotOk(s, ew, r0, u, inside, cell, out a, out o);
        }
        var cands = new List<(int x, int y)>();
        if (line != null) cands.Add(line.Value);
        var gap = new HashSet<(int x, int y)>();
        if (line != null) { var q = new Queue<(int x, int y)>(); q.Enqueue(line.Value); gap.Add(line.Value); while (q.Count > 0) { var c = q.Dequeue(); for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) { var n = (c.x + dx, c.y + dy); if (r0.Contains(n) && gap.Add(n)) q.Enqueue(n); } } }
        var lt = line ?? (e.X, e.Y);
        var inGap = new List<(int x, int y)>(gap); inGap.Sort((p, q) => Cmp(p, q, lt.x, lt.y));
        var other = new List<(int x, int y)>(); foreach (var t in r0) if (!gap.Contains(t)) other.Add(t);
        other.Sort((p, q) => Cmp(p, q, e.X, e.Y));
        cands.AddRange(inGap); cands.AddRange(other);
        foreach (var s in cands)
        {
            if (!Ok(s, out bool ew, out var a, out var o) || before.Exists(b => b.Make.Contains(o))) continue;   // review-impl2 하A: never facing a wall made for a spot before
            x.HasSpot = true; x.SX = s.x; x.SY = s.y; x.SpotEW = ew; x.AX = a.x; x.AY = a.y; x.OX = o.x; x.OY = o.y;
            if (before.Exists(b => b.HasSpot && b.SX == s.x && b.SY == s.y && b.State != WidenLostDoor.Open)) x.State = WidenLostDoor.Shared;
            return;
        }
        // review-impl2 하A: a made spot's walls stand on no other way out (noWall: the exits and their outside tiles, the door_wait spots, the way in
        // left) nor on a spot judged before (its tile, its inside and outside tiles, a kept exit's tile); a spot's outside tile is no wall made before
        bool MadeOn((int x, int y) t) => before.Exists(b => b.Make.Contains(t));
        bool Taken((int x, int y) t) => noWall != null && noWall(t) || before.Exists(b => b.HasSpot && (b.SX == t.x && b.SY == t.y || b.AX == t.x && b.AY == t.y || b.OX == t.x && b.OY == t.y) || b.HasKeep && b.KX == t.x && b.KY == t.y);
        List<(int x, int y)> Make((int x, int y) s, bool ew, out (int x, int y) a, out (int x, int y) o)
        {
            var m = SpotMake(s, ew, r0, u, inside, cell, out a, out o);
            if (m == null || MadeOn(o) || m.Exists(Taken)) return null;
            return m;
        }
        // X14 (HEAD 2026-11-19): no tile between two walls — a spot made one door wide: the first candidate whose side tiles can be walled (the seal walls
        // them, then the door step hangs the door); none: left open and told as before
        foreach (var s in cands)
        {
            bool ew = e.EW; var make = Make(s, ew, out var a, out var o);
            if (make == null) { ew = !e.EW; make = Make(s, ew, out a, out o); }
            if (make == null) continue;
            if (before.Exists(b => b.HasSpot && b.SX == s.x && b.SY == s.y)) continue;
            x.HasSpot = true; x.SX = s.x; x.SY = s.y; x.SpotEW = ew; x.AX = a.x; x.AY = a.y; x.OX = o.x; x.OY = o.y; x.Make.AddRange(make);
            return;
        }
        var at = line;
        if (at == null) { int best = int.MaxValue; foreach (var t in r0) { int dd = Near(t, (e.X, e.Y)); if (dd < best) { best = dd; at = t; } } }
        x.State = WidenLostDoor.Open;
        if (at == null) return;
        x.HasSpot = true; x.SX = at.Value.x; x.SY = at.Value.y; x.SpotEW = e.EW;
        x.AX = at.Value.x - sx; x.AY = at.Value.y - sy; x.OX = at.Value.x + sx; x.OY = at.Value.y + sy;
    }
    static int Near((int x, int y) a, (int x, int y) b) => Math.Abs(a.x - b.x) + Math.Abs(a.y - b.y);
    // nearest to (fx, fy) by the square distance, ties by y then x
    static int Cmp((int x, int y) a, (int x, int y) b, float fx, float fy)
    {
        float da = (a.x - fx) * (a.x - fx) + (a.y - fy) * (a.y - fy), db = (b.x - fx) * (b.x - fx) + (b.y - fy) * (b.y - fy);
        return da != db ? da.CompareTo(db) : a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x);
    }

    /// <summary>
    /// plan-6 3.1 · 3.5 · 3.6 (HEAD 2026-11-19 '이미 판정함'): at the seal's start, once — lost_doors (LostDoors on R0) and part_doors (PartDoors)
    /// written and doors_judged set (so empty results count too). false: judged before (nothing changes).
    /// </summary>
    public static bool JudgeDoors(BasePlanDig d, SealPlan r0, IEnumerable<(int x, int y)> baseNow, Func<int, int, SealCell> cell, IEnumerable<(int x, int y)> keepOut = null)
    {
        if (d == null || d.DoorsJudged || cell == null) return false;
        d.LostDoors.Clear(); d.LostDoors.AddRange(LostDoors(d, r0, baseNow, cell, keepOut));
        d.PartDoors.Clear(); d.PartDoors.AddRange(PartDoors(d, (x, y) => cell(x, y).Code == 'D'));
        d.DoorsJudged = true;
        return true;
    }

    // ------------------------------------------------------------------ 3.5 the door sources

    /// <summary>
    /// plan-6 3.5 '달 문 구하기' (Q7): the first source that gives exit e a door now — ① its fallen door picked (src fell_pick, holder) ② a partition
    /// door this job picked (Q6) ③ a member's bag (the worker first, else the nearest that has one: it takes the work) ④ a base chest known to
    /// hold one (not tried this round) ⑤ a base chest not tried this round (door_tried) ⑥ a craft ⑦ none. Returns the source, the member, the
    /// chest (④ ⑤) and the partition door's index (②).
    /// </summary>
    public static (string src, string member, (int x, int y)? chest, int part) DoorSource(BasePlanDig d, WidenLostDoor e, DoorFacts f)
    {
        if (d == null || e == null) return ("", "", null, -1);
        if (e.Src == SrcFellPick && e.Holder != "") return (SrcFellPick, e.Holder, null, -1);
        for (int i = 0; i < d.PartDoors.Count; i++) { var p = d.PartDoors[i]; if (p.State == WidenPartDoor.Picked && p.Holder != "") return (SrcPart, p.Holder, null, i); }
        if (f == null) return ("", "", null, -1);
        var mine = f.Bags.Find(b => b.member == f.Worker && b.n > 0);
        if (mine.member != null) return (SrcBag, mine.member, null, -1);
        var any = f.Bags.Find(b => b.n > 0);
        if (any.member != null) return (SrcBag, any.member, null, -1);
        foreach (var c in f.KnownChests) if (c.n > 0 && !d.DoorTried.Contains((c.x, c.y))) return (SrcChest, f.Worker, (c.x, c.y), -1);
        var look = DoorLookOrder(f.BaseChests, d.DoorTried, f.FromX, f.FromY, 1);
        if (look.Count > 0) return (SrcLook, f.Worker, look[0], -1);
        if (f.CanCraft) return (SrcCraft, f.Worker, null, -1);
        return ("", "", null, -1);
    }

    /// <summary>plan-6 3.7 '싼 확인' (꼭2): the cheap check's sources — ③ bags ④ known chests ⑥ a craft, already through the caller's share filter — not in skip.</summary>
    public static List<string> DoorWaitSources(WidenDoorWait w, DoorFacts f)
    {
        var keys = new List<string>();
        if (w == null || f == null) return keys;
        foreach (var b in f.Bags) if (b.n > 0) keys.Add(SourceBag(b.member));
        foreach (var c in f.KnownChests) if (c.n > 0) keys.Add(SourceChest(c.x, c.y));
        if (f.CanCraft) keys.Add(SourceCraft);
        return DoorWaitFresh(w, keys);
    }

    /// <summary>plan-6 3.5 ⑥: the door to make — the lost door's item when a recipe here makes it, else the one of fewest materials (ties by name); "" none.</summary>
    public static string DoorItem(string want, IList<(string item, int mats)> recipes)
    {
        if (recipes == null || recipes.Count == 0) return "";
        if (!string.IsNullOrEmpty(want)) foreach (var r in recipes) if (r.item == want) return want;
        string best = ""; int bm = int.MaxValue;
        foreach (var r in recipes) if (r.mats < bm || r.mats == bm && string.CompareOrdinal(r.item, best) < 0) { bm = r.mats; best = r.item; }
        return best;
    }

    /// <summary>
    /// plan-6 3.5 ⑥ · 3.9 (X0-9: the game takes the bench chests' materials itself, nothing taken out first): for count crafts of per (item → n a
    /// craft) — the bag, then the chests within 10 of the bench (bench: chest → item → n), then the other allowed chests (others: what may be
    /// taken) into the bag. benchHeld (하3): a bench chest holds the host's share — the bench chests are not used by the button, everything goes
    /// into the bag first (their allowed part counted with others). Short: not made.
    /// </summary>
    public static CraftPlan CraftNeed(IDictionary<string, int> per, int count, IDictionary<string, int> bag, IList<(int x, int y, Dictionary<string, int> items)> bench,
                                      IList<(int x, int y, Dictionary<string, int> items)> others, bool benchHeld)
    {
        var p = new CraftPlan();
        if (per == null || count <= 0) return p;
        foreach (var kv in per)
        {
            int need = kv.Value * count, have = 0;
            if (bag != null && bag.TryGetValue(kv.Key, out int b)) have += b;
            if (!benchHeld && bench != null) foreach (var c in bench) if (c.items.TryGetValue(kv.Key, out int n)) have += n;
            int left = need - have;
            if (left > 0 && others != null)
                foreach (var c in others)
                {
                    if (left <= 0) break;
                    if (!c.items.TryGetValue(kv.Key, out int n) || n <= 0) continue;
                    int t = Math.Min(n, left); p.Takes.Add((c.x, c.y, kv.Key, t)); left -= t;
                }
            if (left > 0) p.Short.Add((kv.Key, left));
        }
        p.Ok = p.Short.Count == 0;
        if (!p.Ok) p.Takes.Clear();
        return p;
    }

    // ------------------------------------------------------------------ 3.9 the chest spot and what T1 keeps

    /// <summary>plan-6 3.9 ChestSpot: of cands the nearest to want that the rules keep (not a door spot nor a door_wait spot or their 4), the path
    /// rule seen again for the nearest PathChecks of them only. null: none.</summary>
    public static (int x, int y)? ChestSpot((int x, int y) want, IEnumerable<(int x, int y)> cands, ChestSpotRules r)
    {
        if (cands == null || r == null) return null;
        var l = new List<(int x, int y)>();
        foreach (var c in cands)
        {
            if (r.Ok != null && !r.Ok(c)) continue;
            bool near = r.Avoid.Contains(c);
            for (int k = 0; k < 4 && !near; k++) near = r.Avoid.Contains((c.x + Qx[k], c.y + Qy[k]));
            if (!near) l.Add(c);
        }
        l.Sort((a, b) => Cmp(a, b, want.x, want.y));
        for (int i = 0; i < l.Count && i < r.PathChecks; i++) if (r.PathOk == null || r.PathOk(l[i])) return l[i];
        return null;
    }

    /// <summary>The start notice's k (3.3): the rim0 tiles beside T that are no way in (not beside B0) — what the dig opens to the outside when made.</summary>
    public static int StartK(BasePlanDig d)
    {
        if (d == null || !d.Snap) return 0;
        var T = new HashSet<(int x, int y)>(Tiles(d.Area)); var B0 = new HashSet<(int x, int y)>(Tiles(d.Base0));
        int k = 0;
        foreach (var n in Tiles(d.Rim0))
        {
            bool byT = false, byB = false;
            for (int i = 0; i < 4; i++) { var q = (n.x + Qx[i], n.y + Qy[i]); byT |= T.Contains(q); byB |= B0.Contains(q); }
            if (byT && !byB) k++;
        }
        return k;
    }

    /// <summary>
    /// plan-6 3.9 KeepFor (결정 22, behind SealFlow): how many of each natural wall block T1 leaves in member's bag — the most over the open jobs
    /// (dig · seal · door) it works on (the worker, the worker before, or one that dug a tile of it): dig k + |opened| + 8, seal · door the tiles
    /// still to wall (sealLeft: the last count) + 8; store · done nothing. 0 with the flag off.
    /// </summary>
    public static int KeepFor(BasePlanRecord r, WidenState s, string member, Func<BasePlanDig, int> sealLeft)
    {
        if (!SealFlow || r == null || string.IsNullOrEmpty(member)) return 0;
        int keep = 0;
        foreach (var d in r.Digs)
        {
            if (!d.Open || d.Phase == PhEdge || d.Phase == PhStore) continue;
            bool his = s?.Worker(d.Id) == member || s?.Prev(d.Id).member == member || d.ByMember.ContainsKey(member);
            if (!his) continue;
            int n = d.Phase == PhDig ? StartK(d) + new List<(int x, int y)>(Tiles(d.Opened)).Count + 8 : (sealLeft?.Invoke(d) ?? 0) + 8;
            keep = Math.Max(keep, n);
        }
        return keep;
    }
}

// 1차 X3 (plan-6 3.4 · 3.12 · 4.2 X3): the parts of the seal run the game reads — why a start failed as a fail kind, the test command's
// hand-over, the tiles no other placing may take, what the WidenState keeps of the last count
public static partial class AIBaseWiden
{
    /// <summary>Returns true when a seal break or place child already satisfied its postcondition and should not count as a miss.</summary>
    public static bool SealAlreadyResolved(SkillEnd end, bool hasWallNow, bool isPlace)
        => end == SkillEnd.TargetGone || (isPlace && hasWallNow);

    /// <summary>3.4 꼭2: a PlaceSkill start that failed, as a fail kind — a person standing on it: Mob (not counted); no stand: NoStand; any other
    /// refusal of the mod (an object there, not a walking tile, a body over it): ModRefused.</summary>
    public static SealMiss SealMissOf(string why)
    {
        why = why ?? "";
        if (why.Contains(KeepOpenWhy)) return SealMiss.AccessChanged;
        if (why.Contains("멈춰 선 사람") || why.Contains("가축 ")) return SealMiss.Mob;
        if (why.Contains("설 칸") || why.Contains("갈 수 없음")) return SealMiss.NoStand;
        if (why.Contains("가방에") && why.Contains("없음")) return SealMiss.NoBlocks;
        return SealMiss.ModRefused;
    }

    /// <summary>
    /// plan-6 3.1 · 4.2 X3 '/ai baseplan widen seal &lt;id&gt;' (testcmds.on): an open job still digging with dug tiles goes on to seal now whatever
    /// the switch — its put_back tiles move to opened (and its area when it has a snapshot: they are T), the todo left to skip. "" done; else why not.
    /// </summary>
    public static string TestSeal(BasePlanDig d, WidenState s, long unix)
    {
        if (d == null) return "그런 캐기 일감이 없음";
        if (!d.Open) return $"{d.Id}은(는) 이미 끝남({d.State})";
        if (d.Phase != PhDig) return $"{d.Id}은(는) 이미 캐기 뒤 단계({d.Phase})";
        if (d.Dug.Count == 0) return $"{d.Id}은(는) 캔 칸이 없음";
        PutBackToOpened(d);
        return EndDig(d, s, "", unix) == PhSeal ? "" : "막기로 넘기지 못함";
    }

    /// <summary>
    /// plan-6 3.12 (하8) the placing hook's tiles for the jobs after their dig: each one's door spots, pull tiles and its last counted R (lastR:
    /// WidenState), and the record's door_wait spots — no other placing (tidy, a move, a station) puts a thing there.
    /// </summary>
    public static HashSet<(int x, int y)> NoPlaceTiles(BasePlanRecord r, WidenState s)
    {
        var l = new HashSet<(int x, int y)>();
        if (r == null) return l;
        foreach (var d in r.Digs) AddNoPlaceTiles(d, s, l);
        foreach (var w in r.DoorWait) l.Add((w.X, w.Y));
        return l;
    }

    static void AddNoPlaceTiles(BasePlanDig d, WidenState s, HashSet<(int x, int y)> tiles)
    {
        if (!d.Open || d.Phase == PhDig) return;
        foreach (var e in d.LostDoors) if (e.HasSpot) tiles.Add((e.SX, e.SY));
        foreach (var p in d.Pulls) tiles.Add((p.UX, p.UY));
        if (s != null && s.LastR.TryGetValue(d.Id, out var rr)) tiles.UnionWith(rr);
    }

    /// <summary>
    /// X10 (review-impl1 꼭3 · 하2, plan-6 3.4 블록 출처 ④): the wall blocks a member may take from the base chests it remembers — one filter for
    /// Pick's count (WidenMember.Blocks) and the seal's take (BlockChest): a chest that stands now (chestThere), not one the host has open
    /// (hostUsing: another chest first, 3.10), what the share board lets it take (allowed: item, chest, in chest → may take). Each row: the chest,
    /// the item, how many may be taken; nearest first as remembered.
    /// </summary>
    public static List<(int x, int y, string item, int may)> BlocksTakeable(IEnumerable<(int x, int y, string item, int n)> remembered, Func<(int x, int y), bool> chestThere,
                                                                          Func<(int x, int y), bool> hostUsing, Func<string, int, int, int, int> allowed)
    {
        var l = new List<(int x, int y, string item, int may)>();
        if (remembered == null) return l;
        foreach (var r in remembered)
        {
            if (r.n <= 0 || chestThere != null && !chestThere((r.x, r.y)) || hostUsing != null && hostUsing((r.x, r.y))) continue;
            int may = allowed != null ? Math.Min(r.n, allowed(r.item, r.x, r.y, r.n)) : r.n;
            if (may > 0) l.Add((r.x, r.y, r.item, may));
        }
        return l;
    }
    /// <summary>X13 (review-impl1 하14, plan-6 3.9 결정 22): KeepFor is one count over every natural wall block — the first kind takes what it has of
    /// it, the next the rest (left: -1 before the first; keepFor 0: not a wall block or no job — nothing).</summary>
    public static int KeepShare(int keepFor, int bag, ref int left)
    {
        if (keepFor <= 0 || bag <= 0) return 0;
        if (left < 0) left = keepFor;
        int k = Math.Min(left, bag); left -= k;
        return k;
    }

    /// <summary>X10 (review-impl1 꼭3, P4): the seal short of need blocks — written (at least 1); true only when it changed (the log, the save and
    /// the line once: the same shortage again writes nothing).</summary>
    public static bool SealShortSet(BasePlanDig d, int need)
    {
        if (d == null) return false;
        int v = Math.Max(1, need);
        if (d.SealShort == v) return false;
        d.SealShort = v;
        return true;
    }

    /// <summary>The last count of a job after its dig kept for the placing hook (its R) and KeepFor (the tiles still to wall).</summary>
    public static void SealCounted(WidenState s, BasePlanDig d, SealPlan p)
    {
        if (s == null || d == null || p == null) return;
        s.LastR[d.Id] = new List<(int x, int y)>(p.R);
        s.SealLeft[d.Id] = p.Need;
        if (!s.SealTargets.TryGetValue(d.Id, out var all)) s.SealTargets[d.Id] = all = new HashSet<(int x, int y)>();   // 고침4 검수 중2
        foreach (var t in p.Targets()) all.Add(t);
    }
    /// <summary>
    /// 고침4 검수 중2 (⑨′ 12-7: the last wall placed while another member's look saw R = 0 and moved on — the worker's seal skill cancelled before
    /// it recorded it): at the seal's end, whoever moves it on, every tile the job's counts asked to close (and its one-tile-in pulls) that is a
    /// wall now is recorded as its seal wall (a dig-fill cell of the walks, counted in the notice). cell: the live read. Returns how many were added.
    /// </summary>
    public static int SealDoneWalls(WidenState s, BasePlanDig d, Func<int, int, SealCell> cell)
    {
        if (s == null || d == null || cell == null) return 0;
        var want = new HashSet<(int x, int y)>();
        if (s.SealTargets.TryGetValue(d.Id, out var all)) want.UnionWith(all);
        foreach (var w in d.Pulls) want.Add((w.UX, w.UY));
        int before = s.SealWallCount(d.Id);
        foreach (var t in want) if (WallCode(cell(t.x, t.y).Code)) s.SealWalled(d.Id, t);
        s.SealTargets.Remove(d.Id);
        return s.SealWallCount(d.Id) - before;
    }
}
