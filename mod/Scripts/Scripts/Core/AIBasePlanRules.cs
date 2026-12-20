// AIBasePlanRules — 기지 설계 (①단계 B3, 3판 2026-11-22 기지-설계-3판.md 2.2 · 2.5 · 4장): the base_plan answer read and checked against
// the map (AIBasePlanMap). Unity-free: core-tests BASEPLANMAP.
// 3판 (사용자 결정 "설계 오류는 경고만, 거부는 게임이 깨지는 것만", "코드 안 규칙도 다 걷어내자"): only an answer that cannot be read
// (C0: not one JSON object, no zones list; keep:true with no design before) is asked again. Everything else is taken — what cannot
// be done in the game is cut or left out with a warning (A), the rest is kept with a warning (B). The code no longer lays slots of
// its own: the slots are the objects there (seen), the answer's slots and its rows laid tile by tile (4.0).
//   Check
//     C1  zones of a known kind (craft store farm path), whole-number rects (no count limit), an id fixed when empty or twice
//     D   each dig tile through the dig rule (B4 AIBaseDigRules; all the digs in one call); past one job's size (D7): kept, warned
//     C2  cut to the window, kept on the range ∪ this answer's dig tiles ∪ the tiles dug before ∪ an open dig job's tiles
//     C3  overlaps: path > farm > craft > store (warned)
//     C4  farm: ground (. , g) and tilled ground (d p) only; within 2 of rail / laid floor: kept, warned, not counted as room (C4b)
//     C9  a zone the base point does not reach: kept, warned; a path's tiles it does not reach are left out (T7); dig tiles no zone
//         takes are not dug (T8); the zones' rects written again as the tiles left (the record's)
//     slots   seen objects (station · chest · pot in a craft / store zone) → 'seen' slots; the answer's slots (C5 the tile, C6 the
//             size: A; its own zone: B); the rows (4.0 below); the stations to place named on a row's tile of their kind; the moves'
//             targets on a row of their zone (V6)
//     C7a a slot or a row tile that would cut the base point from the core's side, a door's side or the window's edge is not placed
//         (A, warned) — on the map after the digs, and those off the dig tiles on the map of now too (C11)
//     C7b · C7d · C7c (B)  a zone, a path tile or a stand (an object there before, a new slot's) the slots cut off: warned
//     N2  a station with no chest within 10 tiles (centre): warned — an object there before only: '있던 물건' (no turn 2)
//     C9b a station / chest to place with no free row tile of its kind, a farm plan with no farm zone: warned
//     C12 the widen signal not solved: warned (SignalSolved false — the brain counts the try)
//   4.0 rows  {zone, kind, from, to, front}: a straight line laid from → to, one 1×1 slot a tile (station: Use = the row's kind; chest:
//             Use ""), each tile's front tile its aisle. Cut (A): a tile that takes no slot (wall, water, lava, rail, tilled ground,
//             spawn pad, object), an object there (seen, a turn-1 slot placed since), the base point and its 4, outside the range,
//             one that cuts the base point's way (C7a). Kept with a warning (B): outside the row's zone, on a path zone, on another
//             row's aisle, its own front blocked, an earlier row's tile (that row keeps it), an object's last stand covered
//   Warnings  each is this answer's unless it is in Old (the map's, or about the objects there before only, 3판 2.2-3): a verdict
//             with a cut row tile or a warning of this answer asks for turn 2 (NeedsTurn2)
//   Reach     the 4-way walk from the base point (laid floor, rail, tilled ground, a crop, a light, a door — whoever hung it —
//             walkable; objects, walls, water, lava not)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

// B4 fills it: the dig tiles kept of the answer's (walls in its rects), each one dropped told in skipped. B7: userWalls — the
// tiles of the digs items with user_walls on (a person's wall there is dug too); userDug (may be null) gets the kept ones that are
public delegate List<(int x, int y)> PlanDigFilter(BasePlanGrid g, List<(int x, int y)> tiles, List<BasePlanSkip> skipped, Func<int, int, bool> userWalls, HashSet<(int x, int y)> userDug);

public sealed class BasePlanAsk
{
    public int Asked = 1;                                    // how many times this map was asked, this answer included
    public int FarmTotal;                                    // S-farm: the farm plan's total
    public Func<int, int, bool> FarmRoomOk;                  // a farm tile (not a dig tile) that counts as room; null: '.', 'd', 'p', 'g'
    public Func<int, int, bool> DigGroundOk;                 // a dig tile in a farm zone whose ground can be made right (6A.8 estimate); null: each counts
    public Func<string, (int w, int h)?> SizeOf;             // an answer slot item's footprint (prefabTileSize); null or no answer: the slot is dropped
    // the answer's generic "station" / "chest" slot size (F4: the game's commonest station size of the read, AIBasePlan.AskOf); a row
    // tile is 1×1 whatever this is (every station and table measured is 1×1)
    public (int w, int h) StationSize = (1, 1), ChestSize = (1, 1);
    public PlanDigFilter DigFilter;                          // null: B4's AIBaseDigRules on the input (BasePlanInput.DigFacts; 검수 K2)
    public Func<string, string> RowKindOf;                   // 3판 2.5: a station item's row kind (make · smelt · cook · station); null: by name
    // 3판 2.2-8: turn 2 — the turn-1 slots placed since the turn-1 answer was taken (they stand on the tiles now: seen); null: none
    public Func<IList<BasePlanSlot>> Placed;
}

public sealed class TenTileStationReport
{
    public string Item = "";
    public int X, Y;
    public bool Old;
    public double BestRealDist = double.MaxValue;
    public double BestPlannedDist = double.MaxValue;
    public int NearRealCount;
    public int NearTotalCount;
    public int OverflowCount;
    public int OverflowMaterialCount;
    public bool Rank20Tie;
    public int UnopenedNearCount;
    public readonly List<string> OverflowDetails = new List<string>();
}

public sealed class TenTileStockLink
{
    public string Use;
    public int X, Y, ChestX, ChestY, Rank;
    public double Distance = double.PositiveInfinity;
    public string Status => double.IsPositiveInfinity(Distance) ? "unknown"
        : Rank == 0 ? "out_of_range" : Rank > AIStockScope.NearMax ? "outside_top20" : "linked";

    internal bool Matches(ChestStockFact stock)
    {
        if (stock == null || !stock.Opened || stock.Total <= 0) return false;
        return Use == "make" ? stock.Group == "재료" || stock.Group == "블록"
             : Use == "smelt" ? stock.Group == "광물" : Use == "cook" && stock.Group == "음식";
    }
}

public sealed class TenTileReport
{
    public int RealChestCount;
    public int PlannedChestCount;
    public string Basis = ""; // "real" | "planned_fresh"
    public readonly List<TenTileStationReport> Stations = new List<TenTileStationReport>();
    public readonly List<TenTileStockLink> StockLinks = new List<TenTileStockLink>();
    public (int linked, int known, int unknown) StockCounts(string use)
    {
        int linked = 0, known = 0, unknown = 0;
        foreach (var link in StockLinks)
        {
            if (link.Use != use) continue;
            if (link.Status == "unknown") { unknown++; continue; }
            known++;
            if (link.Status == "linked") linked++;
        }
        return (linked, known, unknown);
    }
    public readonly List<string> RealUnmet = new List<string>();
    public readonly List<string> OverflowWarnings = new List<string>();
    public readonly List<string> TieWarnings = new List<string>();
    public int UnopenedNearTotal;
}

public sealed class BasePlanVerdict
{
    public enum Kind { Accept, AskAgain, None }
    public Kind Result = Kind.None;
    public string Error = "", Why = "", RetryNote = "";
    public bool Keep;
    public readonly List<string> Warnings = new List<string>();
    // 3판 2.2-3: the warnings not of this answer (the map's; those about the objects there before only) — shown, never a turn 2
    public readonly HashSet<string> Old = new HashSet<string>(StringComparer.Ordinal);
    public readonly List<(int x, int y, string why)> Cuts = new List<(int x, int y, string why)>();   // 4.0: the row tiles cut (A)
    public readonly List<BasePlanZone> Zones = new List<BasePlanZone>();
    public readonly Dictionary<string, HashSet<(int x, int y)>> ZoneTiles = new Dictionary<string, HashSet<(int x, int y)>>(StringComparer.Ordinal);
    public readonly List<BasePlanSlot> Slots = new List<BasePlanSlot>();
    public readonly List<BasePlanRow> Rows = new List<BasePlanRow>();                 // 3판 2.5: the rows read (laid as slots)
    public readonly List<BasePlanZone> OutOfWindowZones = new List<BasePlanZone>();
    public readonly List<BasePlanRow> OutOfWindowRows = new List<BasePlanRow>();
    public readonly List<BasePlanSlot> OutOfWindowSlots = new List<BasePlanSlot>();
    public TenTileReport TenTilesInfo;
    public readonly List<(string forZone, List<(int x, int y)> tiles)> Digs = new List<(string forZone, List<(int x, int y)> tiles)>();
    public readonly List<BasePlanSkip> DigSkips = new List<BasePlanSkip>();
    // B7 (사용자 결정, digs 항목의 user_walls): of the dig tiles, those that are a person's wall dug because their item kept it on;
    // those whose item turned it off (the dig job keeps them as keep_user_walls: Recheck keeps a person's wall there)
    public readonly HashSet<(int x, int y)> UserWallTiles = new HashSet<(int x, int y)>(), KeepUserWalls = new HashSet<(int x, int y)>();
    public bool UserWallsOff;                                       // some digs item said user_walls false
    public bool DigOff;                                             // B8a (HEAD 결정 5): baseplan-dig.off — the answer's digs were not taken (BasePlanInput.NoDig)
    public readonly List<string> Unplaced = new List<string>();   // demands with neither a matching named slot nor a free row tile
    public bool SignalSolved = true;
    public string SignalWhy = "";
    public readonly List<string> NearUnmet = new List<string>();   // N2: the answer's stations with no chest within 10 tiles
    public readonly List<BasePlanMove> Moves = new List<BasePlanMove>();   // ②단계 N3: the answer's moves kept (N3~N7), their targets set
    public int MovesLeft;   // ②단계 N6 (P7): the objects not fitting the design (movable) the answer left out of its moves
    public readonly List<(int x, int y)> Walls = new List<(int x, int y)>();
    public readonly List<(int x, int y)> Doors = new List<(int x, int y)>();
    public bool BoundaryClosed;
    public int BoundaryLeaks, DoorErrors, OutsideZoneTiles;
    public readonly List<(int x, int y)> BoundaryLeakSamples = new List<(int x, int y)>();
    internal int RejectedDoors;
    internal readonly List<string> WorkIssues = new List<string>();
    public int DigTiles { get { int n = 0; foreach (var d in Digs) n += d.tiles.Count; return n; } }
    /// <summary>3판 2.2-3: this answer's own warning (not the map's, not about the objects there before only).</summary>
    public bool Mine(string w) => !Old.Contains(w);
    /// <summary>3판 2.2: turn 2 is asked — a row tile cut, or a warning of this answer.</summary>
    public bool NeedsTurn2 => Cuts.Count > 0 || Warnings.Exists(Mine);
}

public static partial class AIBasePlanRules
{
    public const int AskMax = 2;                              // an answer that cannot be read is asked once more with why (S1's rule)
    public const int FarmClear = 2;                           // C4b: farm tiles this near rail / laid floor are not tilled by the script
    public static readonly string[] Kinds = { "craft", "store", "farm", "path" };
    public static readonly string[] RowKinds = { "make", "smelt", "cook", "power_src", "power_use", "station", "chest" };
    public const int MaxRowTiles = 64;                        // a row longer than the window: not one row (dropped)
    static int Rank(string kind) => kind == "path" ? 0 : kind == "farm" ? 1 : kind == "craft" ? 2 : 3;
    // the facility demand's order by the item's kind in the game data: chest 0, button station 1 (none of the others),
    // automatic process station 2, cooking pot 3, repair station 4
    public static int DemandRank(bool chest, bool repair, bool pot, bool process) => chest ? 0 : repair ? 4 : pot ? 3 : process ? 2 : 1;
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    static void Warn(BasePlanVerdict v, string w) { if (!v.Warnings.Contains(w)) v.Warnings.Add(w); }
    static void OldWarn(BasePlanVerdict v, string w) { Warn(v, w); v.Old.Add(w); }

    public static BasePlanVerdict Check(BasePlanGrid g, string raw, BasePlanAsk ask = null)
    {
        ask = ask ?? new BasePlanAsk();
        var v = new BasePlanVerdict();
        if (g == null) return Fail(v, "지도 없음", ask);
        foreach (var w in g.Warnings) OldWarn(v, w);   // the map's (재검수 G8): not this answer's
        var d = AIBaseAreaRules.Object(raw, out string bad);
        if (d == null) return Fail(v, bad, ask);
        v.Why = ExpJson.GetS(d, "why");
        v.Keep = d.TryGetValue("keep", out var kv) && kv is bool kb && kb;
        if (v.Keep) return KeepBefore(g, v, ask);
        var pendingDig = AIBasePlanFlow.OpenDigTiles(!g.In.NoDig ? g.In.Previous : null);
        var pendingWalls = AIBasePlanAccess.PendingWalls(g);
        if (!(d.TryGetValue("zones", out var zv) && zv is List<object> zl)) return Fail(v, "zones 칸(구역 목록)이 없음", ask);

        // C1: the zones' shape
        var zones = new List<(BasePlanZone z, int order)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < zl.Count; i++)
        {
            var z = ReadZone(zl[i], out string why);
            if (z == null) { Warn(v, $"zones[{i}] 버림: {why}"); continue; }
            if (z.Id == "" || ids.Contains(z.Id))
            {
                int k = 1;
                while (ids.Contains(z.Kind + k)) k++;
                z.Id = z.Kind + k;
            }
            ids.Add(z.Id);
            zones.Add((z, i));
        }

        // D: the dig tiles (walls in the answer's dig rects, through the dig rule). 검수 K2: no rule given → B4's own on this input
        // (AIBaseDigRules with g.In.DigFacts; empty facts dig nothing). 검수 G3: one call for all the answer's digs
        var digTiles = new HashSet<(int x, int y)>();
        var digWalls = new List<(string forZone, List<(int x, int y)> walls)>(); var allWalls = new List<(int x, int y)>(); var once = new HashSet<(int x, int y)>();
        // B7 (사용자 결정 2026-11-15): each digs item's user_walls — absent (or null): on, a person's wall in its rects is dug too;
        // false: off; anything else: off with a warning. A tile under an item that says off is off
        var userOn = new HashSet<(int x, int y)>(); var userOff = new HashSet<(int x, int y)>();
        // B8a (HEAD 결정 5): baseplan-dig.off — the judge was told it cannot dig; its digs are not taken (no dig tile, no dig job)
        if (g.In.NoDig)
        {
            v.DigOff = true;
            if (d.TryGetValue("digs", out var nv) && nv is List<object> nl && nl.Count > 0) Warn(v, $"digs {nl.Count}개 버림: 벽 캐기 꺼짐(baseplan-dig.off)");
        }
        // 사용자 결정 2026-11-22 "초반에는 확장 없이": the main base's first design takes the open tiles only — its digs are not taken (turn 2
        // reads the same input: none there either); a zone or row on a wall is cut as on any wall (the cut warning asks turn 2)
        else if (g.In.FirstDesign)
        {
            if (d.TryGetValue("digs", out var fv) && fv is List<object> fl && fl.Count > 0) Warn(v, $"digs {fl.Count}개 버림: 이번 설계는 지금 열린 칸만 씀(캐기는 기지를 넓힐 때)");
        }
        bool digDisabled = g.In.NoDig || g.In.FirstDesign;
        if (d.TryGetValue("digs", out var dv) && dv is List<object> dl)
            for (int i = 0; i < dl.Count; i++)
            {
                if (!(dl[i] is Dictionary<string, object> dd) || !(dd.TryGetValue("rects", out var rv) && rv is List<object> rl) || rl.Count == 0)
                { if (!digDisabled) Warn(v, $"digs[{i}] 버림: rects가 없음"); continue; }
                var walls = new List<(int x, int y)>();
                bool shape = true;
                foreach (var r in rl) if (!Rect(r, out _)) { shape = false; break; }
                if (!shape) { if (!digDisabled) Warn(v, $"digs[{i}] 버림: 직사각형이 정수 네 개가 아님"); continue; }
                bool on = UserWallsOn(dd, out string uw);
                if (!digDisabled && uw != "") Warn(v, $"digs[{i}] {uw}");
                if (!digDisabled && !on) v.UserWallsOff = true;
                foreach (var r in rl)
                {
                    Rect(r, out var rc);
                    for (long lx = rc.x1; lx <= rc.x2; lx++)
                        for (long ly = rc.y1; ly <= rc.y2; ly++)
                        {
                            int x = (int)lx, y = (int)ly;
                            if (!g.A.In(x, y))
                            {
                                if (once.Add((x, y))) v.WorkIssues.Add($"굴착 ({x},{y}) 관측 창 밖");
                                continue;
                            }
                            if (!AIBasePlanMap.IsWall(g.At(x, y)) || pendingWalls.Contains((x, y))) continue;
                            if (digDisabled)
                            {
                                if (once.Add((x, y))) v.WorkIssues.Add($"굴착 ({x},{y}) " + (g.In.NoDig ? "캐기 꺼짐" : "첫 설계는 무굴착"));
                                continue;
                            }
                            (on ? userOn : userOff).Add((x, y));
                            if (once.Add((x, y))) { walls.Add((x, y)); allWalls.Add((x, y)); }
                        }
                }
                digWalls.Add((ExpJson.GetS(dd, "for"), walls));
            }
        if (allWalls.Count > 0)
        {
            DigContext ctx = null;
            var filter = ask.DigFilter;
            if (filter == null) { ctx = AIBaseDigRules.Context(g.In, g.In.DigFacts); ctx.NoCap = true; filter = AIBaseDigRules.Filter(ctx); }
            var skipped = new List<BasePlanSkip>();
            foreach (var t in filter(g, allWalls, skipped, (x, y) => userOn.Contains((x, y)) && !userOff.Contains((x, y)), v.UserWallTiles)) digTiles.Add(t);
            foreach (var t in digTiles) if (userOff.Contains(t)) v.KeepUserWalls.Add(t);
            v.UserWallTiles.IntersectWith(digTiles);
            if (v.UserWallTiles.Count > 0) Warn(v, $"digs: 사람이 놓았을 수 있는 벽 {v.UserWallTiles.Count}칸도 캠(user_walls 켬)");
            v.DigSkips.AddRange(skipped);
            var reported = new HashSet<(int, int)>();
            foreach (var s in skipped) reported.Add((s.X, s.Y));
            foreach (var t in allWalls)
                if (!digTiles.Contains(t) && !reported.Contains(t)) v.WorkIssues.Add($"굴착 ({t.x},{t.y}) 굴착 규칙에서 제외");
            if (skipped.Count > 0) Warn(v, $"digs: 캘 수 없는 칸 {skipped.Count}개 뺌");
            // 3판 D7 (B): past one job's size — kept, warned (the time it takes)
            if (ctx != null && ctx.Over > 0)
                Warn(v, $"digs: 캘 칸 {digTiles.Count}칸, 약 {Math.Ceiling(ctx.Seconds / 60f).ToString(CultureInfo.InvariantCulture)}분 — 한 일감 {ctx.F.MaxTiles}칸·약 {(ctx.F.MaxSeconds / 60f).ToString("0", CultureInfo.InvariantCulture)}분보다 큼(공사가 오래 걸림)");
            foreach (var dw in digWalls)
            {
                var kept = dw.walls.FindAll(t => digTiles.Contains(t));
                if (kept.Count > 0) v.Digs.Add((dw.forZone, kept));
            }
        }

        // the map after the digs (C11)
        var post = (char[])g.Sym.Clone();
        foreach (var t in digTiles) post[g.Idx(t.x, t.y)] = 'g';
        foreach (var t in pendingWalls) post[g.Idx(t.x, t.y)] = 'g';
        bool Inside(int x, int y) => g.InRange(x, y) || digTiles.Contains((x, y)) || pendingDig.Contains((x, y)) || g.In.Dug.Contains((x, y));

        // C2: cut to the window and to the range ∪ the dig tiles ∪ the dug tiles
        foreach (var (z, _) in zones)
        {
            var tiles = new HashSet<(int x, int y)>(); var all = new HashSet<(int x, int y)>();
            foreach (var r in z.Rects)
                for (long lx = r.x1; lx <= r.x2; lx++)
                    for (long ly = r.y1; ly <= r.y2; ly++)
                    {
                        int x = (int)lx, y = (int)ly;
                        if (!all.Add((x, y))) continue;
                        if (!g.InPlan(x, y) || !Inside(x, y)) continue;
                        tiles.Add((x, y));
                    }
            if (tiles.Count < all.Count) Warn(v, $"{z.Id}: 창·기지 범위 밖 {all.Count - tiles.Count}칸 자름");
            v.ZoneTiles[z.Id] = tiles;
        }
        foreach (var (z, _) in zones)
            if (v.ZoneTiles[z.Id].Count == 0) Warn(v, $"{z.Id} 버림: 창·기지 범위 안에 남는 칸이 없음");
        zones.RemoveAll(p => v.ZoneTiles[p.z.Id].Count == 0);

        // C3: overlaps — path > farm > craft > store, then the answer's order
        zones.Sort((p, q) => Rank(p.z.Kind) != Rank(q.z.Kind) ? Rank(p.z.Kind).CompareTo(Rank(q.z.Kind)) : p.order.CompareTo(q.order));
        var owner = new Dictionary<(int x, int y), string>();
        foreach (var (z, _) in zones)
        {
            var tiles = v.ZoneTiles[z.Id]; int lost = 0;
            foreach (var t in new List<(int x, int y)>(tiles))
            {
                if (owner.TryGetValue(t, out var o) && o != z.Id) { tiles.Remove(t); lost++; } else owner[t] = z.Id;
            }
            if (lost > 0) Warn(v, $"{z.Id}: 다른 구역과 겹친 {lost}칸 뺌(path > farm > craft > store)");
        }

        // C4: farm tiles — ground only (A); within 2 of rail / laid floor kept with a warning (C4b, B: not tilled, not room)
        var a = g.A;
        foreach (var (z, _) in zones)
        {
            if (z.Kind != "farm") continue;
            var tiles = v.ZoneTiles[z.Id]; int cut = 0, near = 0;
            foreach (var t in new List<(int x, int y)>(tiles))
            {
                char c = post[g.Idx(t.x, t.y)];
                if (!(AIBasePlanMap.IsGround(c) || c == 'd' || c == 'p')) { tiles.Remove(t); cut++; continue; }
                if (NearMark(g, post, t.x, t.y, FarmClear, "r=")) near++;
            }
            if (cut > 0) Warn(v, $"{z.Id}: 땅이 아닌 {cut}칸 뺌(벽·물·바닥·물체 등)");
            if (near > 0) Warn(v, $"{z.Id}: 레일·깐 바닥 {FarmClear}칸 안 {near}칸 — 스크립트가 일구지 않음");
            if (tiles.Count == 0) Warn(v, $"{z.Id} 버림: 남는 칸이 없음");
        }
        zones.RemoveAll(p => v.ZoneTiles[p.z.Id].Count == 0);

        // C9 · T7 · T8: what the base point reaches on the map after the digs — a zone it does not reach is kept with a warning; a
        // path's tiles it does not reach are left out; the dig tiles no zone takes are not dug (the reach looked at again)
        var fill = new Filler(g, post);
        var unreached = new List<string>();
        while (true)
        {
            var r0 = fill.Reach();
            unreached.Clear();
            foreach (var (z, _) in zones)
            {
                if (z.Kind == "path") { v.ZoneTiles[z.Id].RemoveWhere(t => !r0[g.Idx(t.x, t.y)]); continue; }
                if (!fill.ZoneGroup(v.ZoneTiles[z.Id], z.Kind).Exists(i => r0[i])) unreached.Add(z.Id);
            }
            zones.RemoveAll(p => v.ZoneTiles[p.z.Id].Count == 0);
            if (digTiles.Count == 0) break;
            var used = new HashSet<(int x, int y)>();
            foreach (var (z, _) in zones) used.UnionWith(v.ZoneTiles[z.Id]);
            if (digTiles.IsSubsetOf(used)) break;
            int unused = 0; foreach (var t in digTiles) if (!used.Contains(t)) unused++;
            Warn(v, $"digs: 구역 rects에 들지 않는 캘 칸 {unused}칸은 캐지 않음");   // T8 (B): warned
            foreach (var job in v.Digs) job.tiles.RemoveAll(t => !used.Contains(t));
            v.Digs.RemoveAll(dig => dig.tiles.Count == 0);
            foreach (var t in digTiles)
                if (!used.Contains(t) && !pendingWalls.Contains(t))
                {
                    post[g.Idx(t.x, t.y)] = g.At(t.x, t.y);
                    v.WorkIssues.Add($"굴착 ({t.x},{t.y}) 채택된 구역 밖(T8)");
                }
            digTiles.IntersectWith(used);
        }
        v.KeepUserWalls.IntersectWith(digTiles); v.UserWallTiles.IntersectWith(digTiles);   // T8: of the dig tiles left
        foreach (var id in unreached) Warn(v, $"{id}: 기지 지점에서 닿지 않음");
        foreach (var (z, _) in zones)
        {
            var kept = new BasePlanZone { Id = z.Id, Kind = z.Kind, Note = z.Note };
            kept.Rects.AddRange(ToRectangles(v.ZoneTiles[z.Id]));
            v.Zones.Add(kept);
        }

        // the slots: the objects there, the answer's slots, the rows (C5 · C6 · C7 · 4.0)
        fill.Begin(v, ask);
        var kept0 = fill.Seen(v);
        var answerSlots = new List<(string item, int x, int y)>();
        if (d.TryGetValue("slots", out var sv) && sv is List<object> sl)
            foreach (var o in sl)
            {
                if (!(o is Dictionary<string, object> sd) || ExpJson.GetS(sd, "item") == "" || !Whole(sd, "x", out int sx) || !Whole(sd, "y", out int sy)) { Warn(v, "slots 한 칸 버림: {item, x, y} 꼴이 아님"); continue; }
                answerSlots.Add((ExpJson.GetS(sd, "item"), sx, sy));
            }
        fill.AnswerSlots(v, answerSlots, ask);
        fill.LayRows(v, ReadRows(d, v), ask);
        MovesBefore(g, d, v, fill);   // ②단계 N3: the answer's moves (the move switch on)
        fill.MoveTargets(v, ask);     // V6: each on a row tile of its kind in its zone
        pendingDig.UnionWith(digTiles);
        if (pendingDig.Count > 0) fill.PreDig(v, pendingDig);   // C11: off the dig tiles, the way kept on the map of now too
        fill.NameToPlace(v, ask);     // 2.5: match demand only against slots kept after C11
        int n = 0;
        foreach (var s in v.Slots) s.Id = "s" + (++n).ToString(CultureInfo.InvariantCulture);
        MovesAfter(g, v, fill);
        RecordRejectedMoves(g, d, v, fill);
        fill.AfterWarnings(v, zones.ConvertAll(p => p.z), kept0);
        TenTiles(g, v);
        ToPlaceRoom(g, v, ask);
        pendingWalls.UnionWith(digTiles);
        ReadAndCheckBoundary(g, d, v, post, pendingWalls);
        CollectOutOfWindow(g, v);

        // C12: does the answer solve its signal (B: warned, the brain counts the try)
        Signal(g, v, ask, digTiles);
        v.Result = BasePlanVerdict.Kind.Accept;
        return v;
    }

    // Splits rect r by subtracting clip box, returning 0..4 disjoint rects without int overflow.
    static List<(int x1, int y1, int x2, int y2)> SubtractRect((int x1, int y1, int x2, int y2) r, (int x0, int y0, int x1, int y1) clip)
    {
        var outList = new List<(int x1, int y1, int x2, int y2)>();
        int x1 = Math.Min(r.x1, r.x2), x2 = Math.Max(r.x1, r.x2);
        int y1 = Math.Min(r.y1, r.y2), y2 = Math.Max(r.y1, r.y2);
        if (x2 < clip.x0 || x1 > clip.x1 || y2 < clip.y0 || y1 > clip.y1)
        {
            outList.Add((x1, y1, x2, y2));
            return outList;
        }
        int ix1 = Math.Max(x1, clip.x0), ix2 = Math.Min(x2, clip.x1);
        int iy1 = Math.Max(y1, clip.y0), iy2 = Math.Min(y2, clip.y1);
        if (y1 < iy1) outList.Add((x1, y1, x2, iy1 - 1));
        if (iy2 < y2) outList.Add((x1, iy2 + 1, x2, y2));
        if (x1 < ix1) outList.Add((x1, iy1, ix1 - 1, iy2));
        if (ix2 < x2) outList.Add((ix2 + 1, iy1, x2, iy2));
        return outList;
    }

    static List<(int x1, int y1, int x2, int y2)> SubtractPlan(BasePlanGrid g, (int x1, int y1, int x2, int y2) r)
    {
        var list = SubtractRect(r, g.Main);
        if (!g.HasBand || list.Count == 0) return list;
        var next = new List<(int x1, int y1, int x2, int y2)>();
        foreach (var piece in list) next.AddRange(SubtractRect(piece, g.Band));
        return next;
    }

    static List<(int y, int x0, int x1)> MergeRuns(List<(int y, int x0, int x1)> raw)
    {
        var res = new List<(int y, int x0, int x1)>();
        if (raw.Count == 0) return res;
        raw.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x0 != q.x0 ? p.x0.CompareTo(q.x0) : p.x1.CompareTo(q.x1));
        var cur = raw[0];
        for (int i = 1; i < raw.Count; i++)
        {
            var nxt = raw[i];
            if (nxt.y == cur.y && (long)nxt.x0 <= (long)cur.x1 + 1)
                cur = (cur.y, cur.x0, Math.Max(cur.x1, nxt.x1));
            else
            {
                res.Add(cur);
                cur = nxt;
            }
        }
        res.Add(cur);
        return res;
    }

    // Preserves previous zones, rows, and slots lying outside the 64x64+band editing window so redesigns never clip them.
    static void CollectOutOfWindow(BasePlanGrid g, BasePlanVerdict v)
    {
        var prev = g?.In?.Previous;
        if (prev == null) return;
        foreach (var z in prev.Zones)
        {
            var outRects = new List<(int x1, int y1, int x2, int y2)>();
            foreach (var r in z.Rects) outRects.AddRange(SubtractPlan(g, r));
            var rawRuns = new List<(int y, int x0, int x1)>();
            if (z.Inside != null)
            {
                foreach (var run in z.Inside)
                {
                    int rx0 = Math.Min(run.x0, run.x1), rx1 = Math.Max(run.x0, run.x1);
                    foreach (var piece in SubtractPlan(g, (rx0, run.y, rx1, run.y)))
                        rawRuns.Add((piece.y1, piece.x1, piece.x2));
                }
            }
            else
            {
                foreach (var piece in outRects)
                {
                    long rows = (long)piece.y2 - piece.y1 + 1;
                    if (rows <= 0 || rows > (1 << 16)) continue;
                    for (long ly = piece.y1; ly <= piece.y2; ly++) rawRuns.Add(((int)ly, piece.x1, piece.x2));
                }
            }
            var outInside = MergeRuns(rawRuns);
            if (z.Inside != null)
            {
                if (outInside.Count == 0) continue;
                if (outRects.Count == 0)
                    foreach (var run in outInside) outRects.Add((run.x0, run.y, run.x1, run.y));
            }
            else if (outRects.Count == 0)
            {
                continue;
            }
            var copy = new BasePlanZone { Id = z.Id, Kind = z.Kind, Note = z.Note, Extra = z.Extra };
            copy.Rects.AddRange(outRects);
            if (outInside.Count > 0) copy.Inside = outInside;
            v.OutOfWindowZones.Add(copy);
        }
        foreach (var r in prev.Rows)
        {
            if (r == null) continue;
            var tiles = r.Tiles();
            int start = -1;
            for (int i = 0; i <= tiles.Count; i++)
            {
                bool outside = i < tiles.Count && !g.InPlan(tiles[i].x, tiles[i].y);
                if (outside)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    var first = tiles[start];
                    var last = tiles[i - 1];
                    v.OutOfWindowRows.Add(new BasePlanRow { Zone = r.Zone, Kind = r.Kind, X0 = first.x, Y0 = first.y, X1 = last.x, Y1 = last.y, Front = r.Front, Extra = r.Extra });
                    start = -1;
                }
            }
        }
        foreach (var s in prev.Slots)
        {
            if (s == null) continue;
            int w = Math.Max(1, s.W), h = Math.Max(1, s.H);
            bool anyIn = false;
            for (int dx = 0; dx < w && !anyIn; dx++)
                for (int dy = 0; dy < h && !anyIn; dy++)
                {
                    long tx = (long)s.X + dx, ty = (long)s.Y + dy;
                    if (tx >= int.MinValue && tx <= int.MaxValue && ty >= int.MinValue && ty <= int.MaxValue && g.InPlan((int)tx, (int)ty))
                        anyIn = true;
                }
            if (!anyIn)
            {
                var copy = Copy(s);
                copy.ForMove = "";
                v.OutOfWindowSlots.Add(copy);
            }
        }
    }

    // keep:true (3판 2.7 J9 · S7): the design before as it is — this answer's zones, rows, slots, digs and moves are not used. None
    // before: it cannot be done (asked again as C0, the fact said)
    static BasePlanVerdict KeepBefore(BasePlanGrid g, BasePlanVerdict v, BasePlanAsk ask)
    {
        var p = g.In.Previous;
        if (p == null || p.Zones.Count == 0) return Fail(v, "keep:true인데 앞 설계가 없다", ask);
        foreach (var z in p.Zones)
        {
            var c = new BasePlanZone { Id = z.Id, Kind = z.Kind, Note = z.Note, Extra = z.Extra };
            c.Rects.AddRange(z.Rects);
            if (z.Inside != null) c.Inside = new List<(int y, int x0, int x1)>(z.Inside);
            v.Zones.Add(c);
            var tiles = new HashSet<(int x, int y)>();
            if (z.Inside != null) { foreach (var r in z.Inside) for (int x = r.x0; x <= r.x1; x++) tiles.Add((x, r.y)); }
            else foreach (var r in z.Rects) for (int x = r.x1; x <= r.x2; x++) for (int y = r.y1; y <= r.y2; y++) tiles.Add((x, y));
            v.ZoneTiles[z.Id] = tiles;
        }
        foreach (var s in p.Slots) v.Slots.Add(Copy(s));
        foreach (var r in p.Rows) v.Rows.Add(new BasePlanRow { Zone = r.Zone, Kind = r.Kind, X0 = r.X0, Y0 = r.Y0, X1 = r.X1, Y1 = r.Y1, Front = r.Front, Extra = r.Extra });
        Signal(g, v, ask, new HashSet<(int x, int y)>());
        v.Result = BasePlanVerdict.Kind.Accept;
        return v;
    }

    static BasePlanSlot Copy(BasePlanSlot s) => new BasePlanSlot
    {
        Id = s.Id, Zone = s.Zone, Item = s.Item, By = s.By, State = s.State, Seen = s.Seen, PlacedBy = s.PlacedBy, X = s.X, Y = s.Y, W = s.W, H = s.H,
        Unix = s.Unix, Use = s.Use, Pair = s.Pair, Origin = s.Origin, ForMove = s.ForMove, Moved = s.Moved, Extra = s.Extra,
    };

    // C12 (B): the farm room (farm tiles that count — not within 2 of rail / laid floor, C4b — and dig tiles whose ground can be made
    // right) against the plan's total; a free slot of the S-slot key's size and kind (not a seen one)
    static void Signal(BasePlanGrid g, BasePlanVerdict v, BasePlanAsk ask, HashSet<(int x, int y)> digTiles)
    {
        string signal = g.In.Signal ?? "";
        var sig = SlotSignal(signal);
        if (signal == SignalNow.FarmKey || signal == SignalNow.FirstFarmKey)
        {
            int room = 0, total = signal == SignalNow.FirstFarmKey ? 1 : ask.FarmTotal;
            foreach (var z in v.Zones)
            {
                if (z.Kind != "farm" || !v.ZoneTiles.TryGetValue(z.Id, out var tiles)) continue;
                foreach (var t in tiles)
                {
                    if (digTiles.Contains(t)) { if (ask.DigGroundOk == null || ask.DigGroundOk(t.x, t.y)) room++; continue; }
                    if (!g.A.In(t.x, t.y) || NearMark(g, g.Sym, t.x, t.y, FarmClear, "r=")) continue;
                    if (ask.FarmRoomOk != null ? ask.FarmRoomOk(t.x, t.y) : "dpg.".IndexOf(g.At(t.x, t.y)) >= 0) room++;
                }
            }
            if (room < total) { v.SignalSolved = false; v.SignalWhy = $"밭 자리 {room}칸(캘 칸 가운데 바닥을 맞출 수 있는 칸 포함) < 밭 계획 {total}칸"; }
        }
        else if (sig.ok)
        {
            string sigUse = AIBasePlanSlots.IsDedicatedUse(sig.item) ? sig.item : null;
            bool solved = v.Slots.Exists(s =>
                s.By != "seen" && s.W == sig.w && s.H == sig.h && s.State == BasePlanSlot.Free && KindOf(s.Item) == sig.kind
                && AIBasePlanSlots.CanUseSlot(s, sig.item, sig.w, sig.h, sigUse, null, out _, out _));
            if (!solved) { v.SignalSolved = false; v.SignalWhy = $"{sig.item} {sig.w}×{sig.h} 자리가 남지 않음"; }
        }
        if (!v.SignalSolved) Warn(v, "넓힐 까닭을 풀지 못함: " + v.SignalWhy);
    }

    // Analyzes 10-tile reach (separating real chests C from planned chests V) and exact 20-chest top-N Euclidean cap
    // mirroring AIStockScope.Near (NearRange=10, NearMax=20). Shared by Check.TenTiles and AIBasePlanTools.simulate_plan.
    public static TenTileReport AnalyzeTenTiles(BasePlanGrid g, IList<BasePlanSlot> slots, IList<BasePlanMove> moves = null)
    {
        var rep = new TenTileReport();
        if (g?.A == null) return rep;
        var stockByPos = new Dictionary<(int x, int y), ChestStockFact>();
        if (g.In?.ChestStocks != null)
            foreach (var cs in g.In.ChestStocks)
                stockByPos[(cs.X, cs.Y)] = cs;
        var movedFrom = new HashSet<(int x, int y)>();
        if (moves != null)
            foreach (var m in moves)
                if (m != null)
                    for (int dx = 0; dx < Math.Max(1, m.W); dx++)
                        for (int dy = 0; dy < Math.Max(1, m.H); dy++)
                            movedFrom.Add((m.FromX + dx, m.FromY + dy));

        var realChests = new List<(double x, double y, int tx, int ty, string key, ChestStockFact stock)>();
        var plannedChests = new List<(double x, double y, int tx, int ty, string key)>();
        var stations = new List<(double x, double y, string item, BasePlanSlot slot)>();

        var realSeen = new HashSet<(int x, int y)>();
        foreach (var o in g.A.objects)
        {
            if (o.kind != "station" && o.kind != "chest" && o.kind != "pot" || o.tiles.Count == 0) continue;
            var b = AIBasePlanMap.Box(o.tiles);
            if (!g.InPlan(b.x0, b.y0) || !g.InRange(b.x0, b.y0)) continue;
            if (movedFrom.Contains((b.x0, b.y0))) continue;
            double cx = (b.x0 + b.x1) / 2.0, cy = (b.y0 + b.y1) / 2.0;
            if (o.kind == "chest")
            {
                if (realSeen.Add((b.x0, b.y0)))
                {
                    stockByPos.TryGetValue((b.x0, b.y0), out var cs);
                    realChests.Add((cx, cy, b.x0, b.y0, $"chest:{o.id}@{b.x0},{b.y0}", cs));
                }
            }
            else
                stations.Add((cx, cy, o.id, null));
        }
        if (slots != null)
        {
            foreach (var s in slots)
            {
                if (s == null || s.State == BasePlanSlot.Bad || s.By == "seen") continue;
                double cx = s.X + (s.W - 1) / 2.0, cy = s.Y + (s.H - 1) / 2.0;
                if (KindOf(s.Item) == "store")
                {
                    if (!realSeen.Contains((s.X, s.Y)))
                        plannedChests.Add((cx, cy, s.X, s.Y, $"plan:chest@{s.X},{s.Y}"));
                }
                else stations.Add((cx, cy, s.Item, s));
            }
        }

        rep.RealChestCount = realChests.Count;
        rep.PlannedChestCount = plannedChests.Count;
        rep.Basis = realChests.Count > 0 ? "real" : "planned_fresh";

        var checkedSlots = new HashSet<(int x, int y)>();
        foreach (var st in stations)
        {
            var sr = new TenTileStationReport
            {
                Item = st.item,
                X = (int)Math.Floor(st.x),
                Y = (int)Math.Floor(st.y),
                Old = st.slot == null,
            };
            TenTileStockLink link = null;
            var slot = st.slot;
            if (slot != null && slot.State == BasePlanSlot.Free)
            {
                string use = string.IsNullOrEmpty(slot.Use) ? RowKindByName(slot.Item) : slot.Use;
                if ((use == "make" || use == "smelt" || use == "cook") && checkedSlots.Add((slot.X, slot.Y)))
                {
                    link = new TenTileStockLink { Use = use, X = slot.X, Y = slot.Y };
                    rep.StockLinks.Add(link);
                }
            }
            var allNear = new List<(double d, string key, bool real, int tx, int ty, ChestStockFact stock)>();
            foreach (var c in realChests)
            {
                double dd = Math.Sqrt((c.x - st.x) * (c.x - st.x) + (c.y - st.y) * (c.y - st.y));
                if (dd < sr.BestRealDist) sr.BestRealDist = dd;
                if (link != null && dd > AIBasePlanNear.CraftRange && link.Matches(c.stock)
                    && (dd < link.Distance || dd == link.Distance && (c.tx < link.ChestX || c.tx == link.ChestX && c.ty < link.ChestY)))
                {
                    link.Distance = dd;
                    link.ChestX = c.tx;
                    link.ChestY = c.ty;
                }
                if (dd <= AIBasePlanNear.CraftRange)
                {
                    sr.NearRealCount++;
                    allNear.Add((dd, c.key, true, c.tx, c.ty, c.stock));
                    if (c.stock != null && !c.stock.Opened) sr.UnopenedNearCount++;
                }
            }
            foreach (var c in plannedChests)
            {
                double dd = Math.Sqrt((c.x - st.x) * (c.x - st.x) + (c.y - st.y) * (c.y - st.y));
                if (dd < sr.BestPlannedDist) sr.BestPlannedDist = dd;
                if (dd <= AIBasePlanNear.CraftRange)
                    allNear.Add((dd, c.key, false, c.tx, c.ty, null));
            }
            sr.NearTotalCount = allNear.Count;
            allNear.Sort((p, q) => p.d != q.d ? p.d.CompareTo(q.d) : string.CompareOrdinal(p.key, q.key));
            if (link != null)
            {
                // Rank against all nearby chests, including planned ones. Only observed stock can satisfy the use.
                int index = allNear.FindIndex(c => c.real && link.Matches(c.stock));
                if (index >= 0)
                {
                    var c = allNear[index];
                    link.Rank = index + 1;
                    link.Distance = c.d;
                    link.ChestX = c.tx;
                    link.ChestY = c.ty;
                }
            }
            if (allNear.Count > AIStockScope.NearMax)
            {
                sr.OverflowCount = allNear.Count - AIStockScope.NearMax;
                if (Math.Abs(allNear[AIStockScope.NearMax - 1].d - allNear[AIStockScope.NearMax].d) < 1e-4)
                    sr.Rank20Tie = true;
                for (int i = AIStockScope.NearMax; i < allNear.Count; i++)
                {
                    var ov = allNear[i];
                    bool hasMaterials = ov.real && ov.stock != null && ov.stock.Total > 0;
                    if (hasMaterials) sr.OverflowMaterialCount++;
                    if (sr.OverflowDetails.Count < 4)
                    {
                        string grp = ov.stock != null && !string.IsNullOrEmpty(ov.stock.Group) ? $"[{ov.stock.Group}]" : "";
                        sr.OverflowDetails.Add($"#{i + 1} ({ov.tx},{ov.ty}){(ov.real ? grp : "(예정)")} {ov.d.ToString("0.0", CultureInfo.InvariantCulture)}칸");
                    }
                }
                string at = $"({sr.X.ToString(CultureInfo.InvariantCulture)},{sr.Y.ToString(CultureInfo.InvariantCulture)})";
                if (sr.OverflowMaterialCount > 0)
                    rep.OverflowWarnings.Add($"20상자 초과: {sr.Item} {at} 반경 10칸 상자 {sr.NearTotalCount}개 중 21위 밖 재료 상자 {sr.OverflowMaterialCount}개 밀림({string.Join(", ", sr.OverflowDetails)})");
                else if (!sr.Old)
                    rep.OverflowWarnings.Add($"20상자 초과: {sr.Item} {at} 반경 10칸 상자 {sr.NearTotalCount}개(상한 {AIStockScope.NearMax}개 초과 {sr.OverflowCount}개)");
                if (sr.Rank20Tie)
                    rep.TieWarnings.Add($"20·21위 거리 동률: {sr.Item} {at} ({allNear[AIStockScope.NearMax - 1].d.ToString("0.0", CultureInfo.InvariantCulture)}칸)");
            }
            if (sr.UnopenedNearCount > 0) rep.UnopenedNearTotal += sr.UnopenedNearCount;
            if (realChests.Count > 0 && sr.BestRealDist > AIBasePlanNear.CraftRange && !sr.Old)
                rep.RealUnmet.Add($"{sr.Item} ({sr.X.ToString(CultureInfo.InvariantCulture)},{sr.Y.ToString(CultureInfo.InvariantCulture)})");
            rep.Stations.Add(sr);
        }
        return rep;
    }

    // N2 (B): a station with no chest within 10 tiles (centre to centre) — splits real chests (C) vs planned chests (V)
    // and simulates the 20-chest top-N Euclidean cap. When C == 0 (fresh base), planned chests satisfy N2 cleanly.
    static void TenTiles(BasePlanGrid g, BasePlanVerdict v)
    {
        var rep = AnalyzeTenTiles(g, v.Slots, v.Moves);
        v.TenTilesInfo = rep;
        int shown = 0;
        foreach (var sr in rep.Stations)
        {
            double best = rep.RealChestCount > 0 ? sr.BestRealDist : sr.BestPlannedDist;
            if (best <= AIBasePlanNear.CraftRange) continue;
            string at = $"({sr.X.ToString(CultureInfo.InvariantCulture)},{sr.Y.ToString(CultureInfo.InvariantCulture)})";
            string kindWord = rep.RealChestCount > 0 ? "실제 상자" : "상자";
            string far = best < 1e9 ? $"(가장 가까운 {kindWord} {best.ToString("0.0", CultureInfo.InvariantCulture)}칸" +
                (rep.RealChestCount > 0 && sr.BestPlannedDist <= AIBasePlanNear.CraftRange ? $", 예정 상자만 {sr.BestPlannedDist.ToString("0.0", CultureInfo.InvariantCulture)}칸)" : ")") : "(상자 없음)";
            if (!sr.Old) { v.NearUnmet.Add($"{sr.Item} {at}"); Warn(v, $"N2: {sr.Item} {at}에서 {AIBasePlanNear.CraftRange}칸 안에 {kindWord}가 없음{far}"); }
            else if (shown++ < 5) OldWarn(v, $"N2: 있던 {sr.Item} {at}에서 {AIBasePlanNear.CraftRange}칸 안에 {kindWord}가 없음{far}");
        }
        int ovShown = 0;
        foreach (var w in rep.OverflowWarnings) if (ovShown++ < 4) Warn(v, w);
        int tieShown = 0;
        foreach (var w in rep.TieWarnings) if (tieShown++ < 2) Warn(v, w);
    }

    // C9b (B, conditional): a station or a chest to place (ToPlace, 시설 수요) with no free row tile of its kind; a farm plan with no farm zone
    static void ToPlaceRoom(BasePlanGrid g, BasePlanVerdict v, BasePlanAsk ask)
    {
        bool station = false, chest = false;
        foreach (var p in g.In.ToPlace) { if (KindOf(p.item) == "store") chest = true; else station = true; }
        foreach (var f in g.In.FacilityDemand) { if (f.IndexOf(" store ", StringComparison.Ordinal) >= 0) chest = true; else station = true; }
        bool Free(string kind) => v.Slots.Exists(s => s.State == BasePlanSlot.Free && s.By != "seen" && s.ForMove == "" && KindOf(s.Item) == kind);
        if (station && !Free("craft")) Warn(v, "놓을 시설이 있는데 시설을 놓을 빈 자리(줄·slots)가 없음");
        if (chest && !Free("store")) Warn(v, "놓을 상자가 있는데 상자를 놓을 빈 자리(줄·slots)가 없음");
        bool farmPlan = ask.FarmTotal > 0 || g.In.FarmLines.Count > 0;
        if (farmPlan && !v.Zones.Exists(z => z.Kind == "farm")) Warn(v, "밭 계획이 있는데 farm 구역이 없음");
    }

    static void RecordRejectedMoves(BasePlanGrid g, Dictionary<string, object> d, BasePlanVerdict v, Filler fill)
    {
        if (!d.TryGetValue("moves", out var raw) || !(raw is List<object> moves) || moves.Count == 0) return;
        List<PlanMoveObject> objects = null;
        var checkedNumbers = new HashSet<int>();
        foreach (var move in moves)
        {
            if (!(move is Dictionary<string, object> req) || !Whole(req, "n", out int n) || !checkedNumbers.Add(n) || v.Moves.Exists(m => m.N == n)) continue;
            var want = fill.MoveWants.Find(p => p.move.N == n).move;
            if (want != null)
            {
                string why = fill.MoveSlots.TryGetValue(want, out var slot)
                    ? $"원래 위치로 가는 길 차단(N7), 목표 ({slot.X},{slot.Y})"
                    : $"{want.ToZone}에 맞는 예약 자리 없음";
                v.WorkIssues.Add($"이전 #{n} {want.Item} ({want.FromX},{want.FromY}) {why}");
                continue;
            }
            if (!g.In.Move) { v.WorkIssues.Add($"이전 #{n} 이전 기능 꺼짐"); continue; }
            objects = objects ?? AIBasePlanMove.Objects(g);
            var o = objects.Find(p => p.N == n);
            v.WorkIssues.Add(o == null ? $"이전 #{n} 물건 번호 없음" :
                $"이전 #{n} {o.Obj.id} ({o.X},{o.Y}) " + (o.Movable ? "맞는 목표 구역 없음" : o.Blocked));
        }
    }

    // ------------------------------------------------------------------ Base boundary (walls & doors)

    static void ReadAndCheckBoundary(BasePlanGrid g, Dictionary<string, object> d, BasePlanVerdict v, char[] post, HashSet<(int x, int y)> digTiles)
    {
        bool hasWalls = d.TryGetValue("walls", out var wv) && wv != null;
        bool hasDoors = d.TryGetValue("doors", out var drv) && drv != null;
        if (!hasWalls && !hasDoors) return;

        var wallRaw = new List<(int x, int y)>();
        var wallRawSet = new HashSet<(int x, int y)>();
        if (hasWalls)
        {
            if (!(wv is List<object> wl))
            {
                Warn(v, "walls 버림: 목록이 아님");
            }
            else
            {
                for (int i = 0; i < wl.Count; i++)
                {
                    var item = wl[i];
                    if (Rect(item, out var rc))
                    {
                        for (long lx = rc.x1; lx <= rc.x2; lx++)
                            for (long ly = rc.y1; ly <= rc.y2; ly++)
                                if (wallRawSet.Add(((int)lx, (int)ly))) wallRaw.Add(((int)lx, (int)ly));
                    }
                    else
                    {
                        var pt = Pt(item);
                        if (pt.HasValue)
                        {
                            if (wallRawSet.Add(pt.Value)) wallRaw.Add(pt.Value);
                        }
                        else if (item is Dictionary<string, object> wd)
                        {
                            var f = Pt(wd.TryGetValue("from", out var fo) ? fo : null);
                            var t = Pt(wd.TryGetValue("to", out var to) ? to : null);
                            if (f.HasValue && t.HasValue)
                            {
                                int x0 = Math.Min(f.Value.x, t.Value.x), x1 = Math.Max(f.Value.x, t.Value.x);
                                int y0 = Math.Min(f.Value.y, t.Value.y), y1 = Math.Max(f.Value.y, t.Value.y);
                                long ww = (long)x1 - x0 + 1, wh = (long)y1 - y0 + 1;
                                if (ww > 0 && wh > 0 && ww <= (1 << 12) && wh <= (1 << 12) && ww * wh <= (1 << 12))
                                {
                                    for (long lx = x0; lx <= x1; lx++)
                                        for (long ly = y0; ly <= y1; ly++)
                                            if (wallRawSet.Add(((int)lx, (int)ly))) wallRaw.Add(((int)lx, (int)ly));
                                }
                                else Warn(v, $"walls[{i}] 버림: 영역이 너무 큼");
                            }
                            else if (Whole(wd, "x", out int wx) && Whole(wd, "y", out int wy))
                            {
                                if (wallRawSet.Add((wx, wy))) wallRaw.Add((wx, wy));
                            }
                            else Warn(v, $"walls[{i}] 버림: [x1,y1,x2,y2], [x,y] 또는 {{from,to}} 꼴이 아님");
                        }
                        else Warn(v, $"walls[{i}] 버림: [x1,y1,x2,y2], [x,y] 또는 {{from,to}} 꼴이 아님");
                    }
                }
            }
        }

        var doorRaw = new List<(int x, int y)>();
        var doorRawSet = new HashSet<(int x, int y)>();
        if (hasDoors)
        {
            if (!(drv is List<object> drl))
            {
                Warn(v, "doors 버림: 목록이 아님");
            }
            else
            {
                for (int i = 0; i < drl.Count; i++)
                {
                    var item = drl[i];
                    var pt = Pt(item);
                    if (pt.HasValue)
                    {
                        if (doorRawSet.Add(pt.Value)) doorRaw.Add(pt.Value);
                    }
                    else if (item is Dictionary<string, object> dd && Whole(dd, "x", out int dx) && Whole(dd, "y", out int dy))
                    {
                        if (doorRawSet.Add((dx, dy))) doorRaw.Add((dx, dy));
                    }
                    else Warn(v, $"doors[{i}] 버림: [x,y] 또는 {{x,y}} 꼴이 아님");
                }
            }
        }

        // If a tile is in both doors and walls, remove it from walls (door opens 1 tile cleanly).
        if (doorRawSet.Count > 0 && wallRaw.Count > 0)
        {
            wallRaw.RemoveAll(t => doorRawSet.Contains(t));
            wallRawSet.ExceptWith(doorRawSet);
        }
        if (wallRaw.Count == 0 && doorRaw.Count == 0)
        {
            CheckBoundary(g, v, digTiles);
            return;
        }

        AIBasePlanAccess.Footprints(v, out var movedFrom, out var occupied, out var solid);
        var validWallSet = new HashSet<(int x, int y)>();
        var skippedWalls = new List<string>();
        foreach (var t in wallRaw)
        {
            if (g.InPlan(t.x, t.y) && AIBasePlanMap.IsWall(post[g.Idx(t.x, t.y)])) continue;
            string reason = BoundaryConflict(g, t.x, t.y, digTiles, movedFrom, occupied);
            if (reason != null)
            {
                string sample = $"({t.x},{t.y}) {reason}";
                skippedWalls.Add(sample);
                v.WorkIssues.Add("벽 " + sample);
                continue;
            }
            validWallSet.Add(t);
            v.Walls.Add(t);
        }
        if (skippedWalls.Count > 0)
            Warn(v, $"walls: 놓을 수 없는 벽 {skippedWalls.Count}칸 건너뜀 ({string.Join(", ", skippedWalls.GetRange(0, Math.Min(4, skippedWalls.Count)))})");

        foreach (var t in doorRaw)
        {
            if (g.At(t.x, t.y) == 'D' || g.Doors.Contains(t)) continue;
            string reason = BoundaryConflict(g, t.x, t.y, digTiles, movedFrom, occupied);
            if (reason == null && !ExitSpotOk(g, validWallSet, t.x, t.y, digTiles, movedFrom, solid))
                reason = "양옆 벽(N+S 또는 E+W)과 앞뒤 통로 미충족";
            if (reason != null)
            {
                v.RejectedDoors++;
                string issue = $"doors ({t.x},{t.y}) 오류: {reason}(ExitSpotOk)";
                v.WorkIssues.Add(issue);
                Warn(v, issue);
                continue;
            }
            v.Doors.Add(t);
        }

        CheckBoundary(g, v, digTiles);
        if (v.BoundaryLeaks > 0)
        {
            var pts = v.BoundaryLeakSamples.ConvertAll(p => $"({p.x},{p.y})");
            Warn(v, $"기지 경계 미마감: 열린 출구 {v.BoundaryLeaks}곳 ({string.Join(", ", pts)})");
        }
        if (v.OutsideZoneTiles > 0)
            Warn(v, $"기지 경계 밖 구역·자리 {v.OutsideZoneTiles}칸");
    }

    public static bool CanBuildBoundary(BasePlanGrid g, int x, int y, HashSet<(int x, int y)> digTiles = null,
        HashSet<(int x, int y)> movedFrom = null, HashSet<(int x, int y)> newSlots = null)
        => BoundaryConflict(g, x, y, digTiles, movedFrom, newSlots) == null;

    static string BoundaryConflict(BasePlanGrid g, int x, int y, HashSet<(int x, int y)> digTiles,
        HashSet<(int x, int y)> movedFrom, HashSet<(int x, int y)> occupied)
    {
        if (g?.A == null || !g.InPlan(x, y)) return "창 밖";
        var t = (x, y);
        if (g.A.hasCore && t == (g.A.coreX, g.A.coreY) || Math.Abs((long)x - g.A.baseX) + Math.Abs((long)y - g.A.baseY) <= 1)
            return "코어·기지 지점 4방";
        if (occupied != null && occupied.Contains(t)) return "설비 자리와 겹침";
        char c = g.At(x, y);
        if (c == 'p' || g.In.Tiles.TryGetValue(t, out var tile) && tile.Crop) return "작물(p)";
        if (c == 'D' || g.Doors.Contains(t)) return "기존 문";
        bool moved = movedFrom != null && movedFrom.Contains(t);
        if (g.HasPowerTile(x, y) && !(moved && g.ObjAt.TryGetValue(t, out var old) && AIFacilityRules.WalkablePowerByName(old.id)))
            return "전선·매설 장치";
        if (moved) return null;
        if (AIBasePlanMap.IsObject(c) || g.ObjAt.ContainsKey(t)) return "기존 물체";
        if (AIBasePlanMap.IsWall(c) && digTiles != null && digTiles.Contains(t)) return null;
        if (c == 'x') c = g.A.At(x, y);
        return ".,=gdr".IndexOf(c) >= 0 ? null : $"설치 불가({c})";
    }

    public static bool ExitSpotOk(BasePlanGrid g, HashSet<(int x, int y)> plannedWalls, int x, int y,
        HashSet<(int x, int y)> digTiles = null, HashSet<(int x, int y)> movedFrom = null, HashSet<(int x, int y)> newSlots = null)
    {
        if (g?.A == null || !g.InPlan(x, y)) return false;
        char TileAt(int tx, int ty)
        {
            char c = g.At(tx, ty);
            return digTiles != null && digTiles.Contains((tx, ty)) && AIBasePlanMap.IsWall(c) ? 'g' : c;
        }
        bool IsWallBarrier(int tx, int ty)
        {
            if (!g.A.In(tx, ty)) return false;
            if (plannedWalls != null && plannedWalls.Contains((tx, ty))) return true;
            char c = TileAt(tx, ty);
            if (AIBasePlanMap.IsWall(c)) return true;
            if (c == 'x') return AIBasePlanMap.IsWall(g.A.At(tx, ty));
            return false;
        }
        bool IsPassable(int tx, int ty)
        {
            if (!g.InPlan(tx, ty)) return false;
            if (plannedWalls != null && plannedWalls.Contains((tx, ty))) return false;
            if (newSlots != null && newSlots.Contains((tx, ty))) return false;
            if (movedFrom != null && movedFrom.Contains((tx, ty))) return true;
            return g.WalkableChar(TileAt(tx, ty), tx, ty, allowOutsideOpen: true);
        }
        if (!IsPassable(x, y) || g.At(x, y) != 'D' && !CanBuildBoundary(g, x, y, digTiles, movedFrom, newSlots)) return false;
        bool nsWalls = IsWallBarrier(x, y + 1) && IsWallBarrier(x, y - 1) && IsPassable(x - 1, y) && IsPassable(x + 1, y);
        bool ewWalls = IsWallBarrier(x - 1, y) && IsWallBarrier(x + 1, y) && IsPassable(x, y + 1) && IsPassable(x, y - 1);
        return nsWalls || ewWalls;
    }

    public static HashSet<(int x, int y)> CheckBoundary(BasePlanGrid g, BasePlanVerdict v, HashSet<(int x, int y)> digTiles)
        => AIBasePlanAccess.CheckBoundary(g, v, digTiles).Inside;

    static BasePlanVerdict Fail(BasePlanVerdict v, string why, BasePlanAsk ask)
    {
        v.Error = why;
        v.Result = ask.Asked < AskMax ? BasePlanVerdict.Kind.AskAgain : BasePlanVerdict.Kind.None;
        v.RetryNote = RetryText(why);
        return v;
    }
    /// <summary>3판 3.4: the C0 ask-again words (the [답 형식] the turn-1 text gives; no instruction of what to design).</summary>
    public static string RetryText(string why) => $"[앞 답을 읽지 못함: {why}] [답 형식]대로 JSON 하나만 쓴다.";

    /// <summary>3판 2.2-5: a turn-2 answer that keeps turn 1 — one JSON object {"confirm":true} with no zones (read before Check).</summary>
    public static bool Confirm(string raw)
    {
        var d = AIBaseAreaRules.Object(raw, out _);
        return d != null && d.TryGetValue("confirm", out var c) && c is bool cb && cb && !d.ContainsKey("zones");
    }

    // ------------------------------------------------------------------ the rows (4.0)

    public sealed class RowIn { public BasePlanRow Row; public int N; public string Tag = ""; }

    static (int x, int y)? Pt(object o) => o is List<object> p && p.Count == 2 && AIBasePlanSet.Num(p[0], out int x) && AIBasePlanSet.Num(p[1], out int y) ? (x, y) : ((int, int)?)null;

    // the answer's rows read: a row that cannot be laid (no from · to, not straight, no front, a kind not known, longer than a window) is
    // left out with a warning (A); a front along the row, a zone not there or of another kind: laid with a warning (B)
    static List<RowIn> ReadRows(Dictionary<string, object> d, BasePlanVerdict v)
    {
        var l = new List<RowIn>();
        if (!d.TryGetValue("rows", out var rv) || rv == null) return l;
        if (!(rv is List<object> rl)) { Warn(v, "rows 버림: 목록이 아님"); return l; }
        for (int i = 0; i < rl.Count; i++)
        {
            if (!(rl[i] is Dictionary<string, object> r)) { Warn(v, $"줄 {i + 1} 버림: 객체가 아님"); continue; }
            string zone = ExpJson.GetS(r, "zone"), kind = ExpJson.GetS(r, "kind"), front = ExpJson.GetS(r, "front");
            string tag = $"줄 {i + 1}({zone} {kind})";
            var f = Pt(r.TryGetValue("from", out var fo) ? fo : null); var t = Pt(r.TryGetValue("to", out var to) ? to : null);
            if (f == null || t == null) { Warn(v, tag + " 버림: from·to가 [x, y]가 아님"); continue; }
            if (f.Value.x != t.Value.x && f.Value.y != t.Value.y) { Warn(v, tag + " 버림: 가로(같은 y)나 세로(같은 x) 한 줄이 아님"); continue; }
            if (front.Length != 1 || "NSEW".IndexOf(front[0]) < 0) { Warn(v, tag + " 버림: front가 N·S·E·W가 아님"); continue; }
            if (Array.IndexOf(RowKinds, kind) < 0) { Warn(v, tag + $" 버림: kind '{kind}'를 모름"); continue; }
            long rowLen = Math.Max(Math.Abs((long)t.Value.x - f.Value.x), Math.Abs((long)t.Value.y - f.Value.y)) + 1;
            if (rowLen > MaxRowTiles) { Warn(v, tag + $" 버림: {MaxRowTiles}칸보다 긺"); continue; }
            var row = new BasePlanRow { Zone = zone, Kind = kind, X0 = f.Value.x, Y0 = f.Value.y, X1 = t.Value.x, Y1 = t.Value.y, Front = front[0] };
            bool horiz = row.Y0 == row.Y1 && row.X0 != row.X1, vert = row.X0 == row.X1 && row.Y0 != row.Y1;
            if (horiz && (row.Front == 'E' || row.Front == 'W') || vert && (row.Front == 'N' || row.Front == 'S')) Warn(v, tag + ": front가 줄과 나란함(가로 줄은 N/S, 세로 줄은 E/W)");
            var z = v.Zones.Find(q => q.Id == zone);
            if (z == null) Warn(v, tag + $": 구역 '{zone}'이 없음");
            else if ((kind == "chest") != (z.Kind == "store") || kind != "chest" && z.Kind != "craft") Warn(v, tag + $": kind '{kind}'가 {z.Kind} 구역에 맞지 않음");
            v.Rows.Add(row);
            l.Add(new RowIn { Row = row, N = i + 1, Tag = tag });
        }
        return l;
    }

    // ------------------------------------------------------------------ reading helpers

    static BasePlanZone ReadZone(object o, out string why)
    {
        why = "";
        if (!(o is Dictionary<string, object> d)) { why = "객체가 아님"; return null; }
        string kind = ExpJson.GetS(d, "kind");
        if (Array.IndexOf(Kinds, kind) < 0) { why = $"모르는 구역 종류 '{kind}'"; return null; }
        var z = new BasePlanZone { Id = ExpJson.GetS(d, "id").Trim(), Kind = kind, Note = ExpJson.GetS(d, "note") };
        if (!(d.TryGetValue("rects", out var rv) && rv is List<object> rl) || rl.Count == 0) { why = "rects가 없음"; return null; }
        foreach (var r in rl)
        {
            if (!Rect(r, out var rc)) { why = "직사각형이 정수 네 개가 아님"; return null; }
            z.Rects.Add(rc);
        }
        return z;
    }

    public static List<(int x1, int y1, int x2, int y2)> ToRectangles(IEnumerable<(int x, int y)> tiles)
    {
        var rectangles = new List<(int x1, int y1, int x2, int y2)>();
        var last = new Dictionary<(int x0, int x1), int>();
        foreach (var run in ToRuns(tiles))
        {
            var key = (run.x0, run.x1);
            if (last.TryGetValue(key, out int i) && rectangles[i].y2 == run.y - 1)
            {
                var r = rectangles[i];
                rectangles[i] = (r.x1, r.y1, r.x2, run.y);
            }
            else { last[key] = rectangles.Count; rectangles.Add((run.x0, run.y, run.x1, run.y)); }
        }
        return rectangles;
    }

    // [x1,y1,x2,y2] whole numbers (either corner order)
    static bool Rect(object o, out (int x1, int y1, int x2, int y2) r)
    {
        r = (0, 0, 0, 0);
        if (!(o is List<object> p) || p.Count != 4 || !AIBasePlanSet.Num(p[0], out int a) || !AIBasePlanSet.Num(p[1], out int b) || !AIBasePlanSet.Num(p[2], out int c) || !AIBasePlanSet.Num(p[3], out int e)) return false;
        r = (Math.Min(a, c), Math.Min(b, e), Math.Max(a, c), Math.Max(b, e));
        long w = (long)r.x2 - r.x1 + 1, h = (long)r.y2 - r.y1 + 1;
        return w > 0 && h > 0 && w <= (1 << 16) && h <= (1 << 16) && w * h <= (1 << 16);
    }
    static bool Whole(Dictionary<string, object> d, string k, out int v) { v = 0; return d.TryGetValue(k, out var o) && AIBasePlanSet.Num(o, out v); }

    // B7: a digs item's user_walls — absent or null: on (사용자 결정 '값이 없으면 켬'); true / false as given; any other value: off
    // and why (warn)
    public const string UserWallsField = "user_walls";
    public static bool UserWallsOn(Dictionary<string, object> item, out string warn)
    {
        warn = "";
        if (item == null || !item.TryGetValue(UserWallsField, out var o) || o == null) return true;
        if (o is bool b) return b;
        warn = $"{UserWallsField} 값이 true·false가 아님 — 끔으로(사람 벽은 캐지 않음)";
        return false;
    }

    // S-slot's key: station2x2 → (station, 2, 2, craft); chest1x1 → (chest, 1, 1, store); power_use1x1 → (power_use, 1, 1, craft)
    public static (bool ok, string item, int w, int h, string kind) SlotSignal(string signal)
    {
        if (string.IsNullOrEmpty(signal) || !signal.StartsWith("slot:", StringComparison.Ordinal)) return (false, "", 0, 0, "");
        var m = Regex.Match(signal.Substring(5), @"^([A-Za-z_]+?)(\d+)x(\d+)$");
        if (!m.Success) return (false, "", 0, 0, "");
        string item = m.Groups[1].Value;
        return (true, item, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), KindOf(item));
    }
    public static string KindOf(string item) => (item ?? "").IndexOf("chest", StringComparison.OrdinalIgnoreCase) >= 0 ? "store" : "craft";

    /// <summary>
    /// Row kind classification with power roles: chest → chest; cooking pot → cook; power source → power_src; electric consumer → power_use;
    /// furnace/smelter → smelt; WorkBench/Anvil/Repair/ElectronicsTable/AutomationTable → make; other → station.
    /// </summary>
    public static string RowKindByName(string item)
    {
        string s = item ?? "";
        bool Has(string w) => s.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0;
        if (Has("Chest")) return "chest";
        if (Has("CookingPot")) return "cook";
        var role = AIFacilityRules.PowerRoleByName(s);
        if (role == PowerRole.Source) return "power_src";
        if (role == PowerRole.Consumer) return "power_use";
        if (Has("Furnace") || Has("Smelter")) return "smelt";
        if (Has("WorkBench") || Has("Anvil") || Has("Repair") || Has("ElectronicsTable") || Has("AutomationTable")) return "make";
        return "station";
    }
    static string RowKind(BasePlanAsk ask, string item) => KindOf(item) == "store" ? "chest" : ask.RowKindOf?.Invoke(item) ?? RowKindByName(item);

    // ②단계 B-fix 1x1: the stations an AI places first — counted with the read's stations so that a base with none seen still asks
    // the game for a size (WoodenWorkBench · Furnace are the first two of every base so far)
    public static readonly string[] FirstStations = { "WoodenWorkBench", "Furnace" };

    /// <summary>②단계 B-fix 1x1: the commonest size of the list; a tie goes to the smaller area (then the narrower), none: 1×1.</summary>
    public static (int w, int h) CommonSize(IEnumerable<(int w, int h)> sizes)
    {
        var n = new Dictionary<(int w, int h), int>();
        if (sizes != null) foreach (var s in sizes) if (s.w > 0 && s.h > 0) n[s] = n.TryGetValue(s, out int c) ? c + 1 : 1;
        (int w, int h) best = (1, 1); int bestN = 0;
        foreach (var kv in n)
        {
            var s = kv.Key;
            bool better = kv.Value > bestN || kv.Value == bestN && (s.w * s.h < best.w * best.h || s.w * s.h == best.w * best.h && s.w < best.w);
            if (better) { best = s; bestN = kv.Value; }
        }
        return best;
    }

    /// <summary>②단계 B-fix 1x1: the generic station slot's size — CommonSize of the sizes the game gives (sizeOf; null: not known, left
    /// out) for the read's stations and pots (each object once) and FirstStations. Nothing known: 1×1.</summary>
    public static (int w, int h) StationSizeOf(IEnumerable<AreaObject> objects, Func<string, (int w, int h)?> sizeOf)
    {
        var sizes = new List<(int w, int h)>();
        if (sizeOf == null) return (1, 1);
        var items = new List<string>(FirstStations);
        if (objects != null) foreach (var o in objects) if (o != null && (o.kind == "station" || o.kind == "pot") && o.id != "") items.Add(o.id);
        foreach (var id in items)
        {
            (int w, int h)? s = null;
            try { s = sizeOf(id); } catch { s = null; }
            if (s != null) sizes.Add(s.Value);
        }
        return CommonSize(sizes);
    }

    static bool NearMark(BasePlanGrid g, char[] s, int x, int y, int r, string marks)
    {
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                int nx = x + dx, ny = y + dy;
                if (!g.A.In(nx, ny)) continue;
                if (marks.IndexOf(s[g.Idx(nx, ny)]) >= 0) return true;
            }
        return false;
    }
    /// <summary>3판 C4b: a farm tile within 2 of rail or laid floor (the hoe would dig them out: the script does not till it).</summary>
    public static bool NearRailOrFloor(BasePlanGrid g, int x, int y) => NearMark(g, g.Sym, x, y, FarmClear, "r=");

    // the runs [y,x0,x1] of a tile set (the digs' todo, S4 pins)
    public static List<(int y, int x0, int x1)> ToRuns(IEnumerable<(int x, int y)> tiles)
    {
        var l = new List<(int x, int y)>(new HashSet<(int x, int y)>(tiles));
        l.Sort((p, q) => p.y != q.y ? p.y.CompareTo(q.y) : p.x.CompareTo(q.x));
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

    // ------------------------------------------------------------------ the walk and the slots

    // Start on current ground, in the surrounding ring, or around the full footprint of a large base object.
    internal static void SeedWalk(BasePlanGrid g, Func<int, int, bool> trySeed)
    {
        var a = g.A;
        if (trySeed(a.baseX, a.baseY)) return;
        bool seeded = false;
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++) seeded |= trySeed(a.baseX + dx, a.baseY + dy);
        if (seeded || !g.ObjAt.TryGetValue((a.baseX, a.baseY), out var o)) return;
        foreach (var t in o.tiles)
            for (int k = 0; k < 4; k++)
            {
                int x = t.x + Dx[k], y = t.y + Dy[k];
                if (!o.tiles.Contains((x, y))) trySeed(x, y);
            }
    }

    // the 4-way walk of one map (the sym array given) inside the window shown, with the slots' footprints blocked
    public sealed class Filler
    {
        readonly BasePlanGrid _g; readonly char[] _s; readonly bool[] _blocked;
        readonly List<List<int>> _groups = new List<List<int>>();   // C7a: what the base point must keep reaching (the core, the doors, the window's edge)
        readonly int _n;
        bool[] _before;                                                // the reach before any slot (C7b · C7c · C7d warnings)
        readonly Dictionary<int, BasePlanSlot> _slotAt = new Dictionary<int, BasePlanSlot>();   // the footprint cells of the new slots
        readonly List<(RowIn row, List<BasePlanSlot> slots)> _rows = new List<(RowIn, List<BasePlanSlot>)>();
        readonly HashSet<int> _objectCells = new HashSet<int>();     // a turn-1 slot placed since (2.2-8): an object there now
        // ②단계 N3: the targets of the answer's moves (MovesBefore sets them; MoveTargets puts each on a row tile)
        public readonly List<(BasePlanMove move, string zone)> MoveWants = new List<(BasePlanMove, string)>();
        public readonly Dictionary<BasePlanMove, BasePlanSlot> MoveSlots = new Dictionary<BasePlanMove, BasePlanSlot>();
        public Filler(BasePlanGrid g, char[] s) { _g = g; _s = s; _n = g.A.n; _blocked = new bool[s.Length]; }

        int X(int i) => _g.A.loX + i % _n;
        int Y(int i) => _g.A.loY + i / _n;
        public bool Walkable(int i)
        {
            if (_blocked[i] || _objectCells.Contains(i)) return false;
            int x = X(i), y = Y(i);
            if (!_g.InPlan(x, y)) return false;
            return _g.WalkableChar(_s[i], x, y, allowOutsideOpen: true);
        }

        public bool[] Reach()
        {
            var seen = new bool[_s.Length];
            var q = new Queue<int>();
            var a = _g.A;
            SeedWalk(_g, (x, y) =>
            {
                if (!a.In(x, y)) return false;
                int i = _g.Idx(x, y);
                if (seen[i] || !Walkable(i)) return false;
                seen[i] = true;
                q.Enqueue(i);
                return true;
            });
            while (q.Count > 0)
            {
                int i = q.Dequeue(); int x = X(i), y = Y(i);
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if (!a.In(nx, ny)) continue;
                    int j = _g.Idx(nx, ny);
                    if (!seen[j] && Walkable(j)) { seen[j] = true; q.Enqueue(j); }
                }
            }
            return seen;
        }

        public string AccessText(List<int> candidates, bool[] reachable)
        {
            var access = new List<string>();
            foreach (int i in candidates)
                if (reachable[i] && access.Count < 8) access.Add($"({X(i)},{Y(i)})");
            return access.Count == 0 ? "관측된 길 없음" : string.Join(" ", access);
        }

        // the walkable 4-neighbours of a tile; a tile of an object (the core, a station): of that object's whole footprint (B6: the
        // 5×5 core's middle has no walkable neighbour, its side is the ring round it)
        public List<int> Side(int x, int y) => Side(x, y, false);

        List<int> Side(int x, int y, bool includeBefore)
        {
            var a = _g.A; var l = new List<int>();
            var foot = new HashSet<(int x, int y)>();
            if (_g.ObjAt.TryGetValue((x, y), out var o)) foreach (var t in o.tiles) foot.Add(t); else foot.Add((x, y));
            foreach (var t in foot)
                for (int k = 0; k < 4; k++)
                {
                    int nx = t.x + Dx[k], ny = t.y + Dy[k];
                    if (foot.Contains((nx, ny)) || !a.In(nx, ny)) continue;
                    int j = _g.Idx(nx, ny);
                    if ((Walkable(j) || includeBefore && _before != null && _before[j]) && !l.Contains(j)) l.Add(j);
                }
            return l;
        }

        // C9 · C7b: a full craft/store zone is served at its facilities' rims. Walls and unrelated objects have no stands.
        public List<int> ZoneGroup(HashSet<(int x, int y)> tiles, string kind)
        {
            var a = _g.A; var l = new List<int>(); var has = new HashSet<int>();
            foreach (var t in tiles)
            {
                if (!a.In(t.x, t.y)) continue;
                int i = _g.Idx(t.x, t.y);
                bool walk = Walkable(i) || _slotAt.ContainsKey(i);   // a tile a new slot took was walkable before it
                if (!walk)
                {
                    if ((kind == "craft" || kind == "store") && AIBasePlanMap.IsObject(_s[i]) &&
                        _g.ObjAt.TryGetValue(t, out var o) && AIBasePlanAccess.Facility(o))
                        foreach (int stand in Side(t.x, t.y, true)) if (has.Add(stand)) l.Add(stand);
                    continue;
                }
                if (has.Add(i)) l.Add(i);
                if (kind == "farm" || kind == "path") continue;
                for (int k = 0; k < 4; k++) { int nx = t.x + Dx[k], ny = t.y + Dy[k]; if (!a.In(nx, ny)) continue; int j = _g.Idx(nx, ny); if (Walkable(j) && has.Add(j)) l.Add(j); }
            }
            return l;
        }

        // the tile is reached, or a 4-neighbour of it is (a zone tile that is no floor itself)
        public bool Touches(bool[] r, int x, int y)
        {
            var a = _g.A;
            if (a.In(x, y) && r[_g.Idx(x, y)]) return true;
            for (int k = 0; k < 4; k++) { int nx = x + Dx[k], ny = y + Dy[k]; if (a.In(nx, ny) && r[_g.Idx(nx, ny)]) return true; }
            return false;
        }

        // C7a: the base point reaches the core's side, each door's side and the window's edge, if it reaches them now
        void Groups()
        {
            var a = _g.A; var r0 = Reach();
            _groups.Clear();
            void Add(List<int> grp) { if (grp.Count > 0 && grp.Exists(i => r0[i])) _groups.Add(grp); }
            if (a.hasCore && a.In(a.coreX, a.coreY)) Add(Side(a.coreX, a.coreY));
            foreach (var d in _g.Doors) if (_g.InPlan(d.x, d.y)) Add(Side(d.x, d.y));
            var edge = new List<int>();
            for (int i = 0; i < _s.Length; i++)
            {
                int x = X(i), y = Y(i);
                if (!_g.InPlan(x, y) || !Walkable(i)) continue;
                bool atEdge = false;
                for (int k = 0; k < 4 && !atEdge; k++) if (!_g.InPlan(x + Dx[k], y + Dy[k])) atEdge = true;
                if (atEdge) edge.Add(i);
            }
            Add(edge);
        }

        // C7a holds with the footprints blocked now
        bool Holds()
        {
            var r = Reach();
            foreach (var grp in _groups) if (!grp.Exists(i => r[i])) return false;
            return true;
        }

        /// <summary>
        /// Before the slots (2.2-8): the turn-1 slots placed since the turn-1 answer was taken — objects on their tiles now ('seen'
        /// slots) — then C7a's groups and the reach before any new slot.
        /// </summary>
        public void Begin(BasePlanVerdict v, BasePlanAsk ask)
        {
            var a = _g.A;
            var placed = ask.Placed?.Invoke();
            if (placed != null)
                foreach (var s in placed)
                {
                    if (s == null || s.State != BasePlanSlot.Placed) continue;
                    bool fresh = true;
                    for (int x = s.X; x < s.X + s.W; x++)
                        for (int y = s.Y; y < s.Y + s.H; y++)
                            if (a.In(x, y)) { int i = _g.Idx(x, y); if (AIBasePlanMap.IsObject(_s[i]) || !_objectCells.Add(i)) fresh = false; }
                    if (!fresh) continue;   // on the map already (its object read) or twice
                    string item = s.Seen != "" ? s.Seen : s.Item;
                    v.Slots.Add(new BasePlanSlot { Zone = s.Zone, Item = item, X = s.X, Y = s.Y, W = s.W, H = s.H, By = "seen", State = BasePlanSlot.Placed, Seen = item, PlacedBy = s.PlacedBy, Unix = s.Unix, Use = s.Use, Origin = s.Origin, Moved = s.Moved });
                }
            Groups();
            _before = Reach();
        }

        // C5: a tile a slot's footprint may cover — ground · floor (. , = g), not the base point and its 4 neighbours (G6), not taken
        bool SlotTile(int x, int y)
        {
            var a = _g.A;
            if (!a.In(x, y)) return false;
            int i = _g.Idx(x, y);
            if (_blocked[i] || _objectCells.Contains(i)) return false;
            char c = _s[i];
            if (c != '.' && c != ',' && c != '=' && c != 'g') return false;
            if (Math.Abs((long)x - a.baseX) + Math.Abs((long)y - a.baseY) <= 1) return false;
            return true;
        }

        List<int> Stands(int x0, int y0, int w, int h)
        {
            var l = new List<int>(); var a = _g.A;
            for (int x = x0; x < x0 + w; x++) { Try(x, y0 - 1); Try(x, y0 + h); }
            for (int y = y0; y < y0 + h; y++) { Try(x0 - 1, y); Try(x0 + w, y); }
            return l;
            void Try(int x, int y) { if (a.In(x, y)) { int i = _g.Idx(x, y); if (Walkable(i)) l.Add(i); } }
        }

        // place one footprint if C5 and C7a hold; null: not placed (why)
        public BasePlanSlot TryPlace(string item, int x0, int y0, int w, int h, out string why)
        {
            why = "";
            for (int dx = 0; dx < w; dx++)
                for (int dy = 0; dy < h; dy++)
                {
                    long lx = (long)x0 + dx, ly = (long)y0 + dy;
                    if (lx < int.MinValue || lx > int.MaxValue || ly < int.MinValue || ly > int.MaxValue || !SlotTile((int)lx, (int)ly))
                    { why = $"({lx},{ly})가 자리 칸이 아님(벽·물·레일·물체·기지 지점 곁·범위 밖·다른 자리)"; return null; }
                }
            var cells = new List<int>();
            for (int dx = 0; dx < w; dx++) for (int dy = 0; dy < h; dy++) { int i = _g.Idx(x0 + dx, y0 + dy); cells.Add(i); _blocked[i] = true; }
            if (!Holds()) { foreach (int i in cells) _blocked[i] = false; why = "길을 끊음(기지 지점에서 코어·문·창 끝으로 가는 길)"; return null; }
            var slot = new BasePlanSlot { Item = item, X = x0, Y = y0, W = w, H = h };
            foreach (int i in cells) _slotAt[i] = slot;
            return slot;
        }

        // the objects there: 'seen' slots in a craft · store zone (placed; their footprint is an object mark). Returns the objects'
        // stands reached before (C7c's warning)
        public List<(string what, List<int> stands)> Seen(BasePlanVerdict v)
        {
            var a = _g.A;
            var slotZones = v.Zones.FindAll(z => z.Kind == "craft" || z.Kind == "store");
            var olds = new List<(string what, List<int> stands)>();
            var r0 = _before ?? Reach();
            foreach (var o in a.objects)
            {
                if (o.kind != "station" && o.kind != "chest" && o.kind != "pot" || o.tiles.Count == 0) continue;
                var b = AIBasePlanMap.Box(o.tiles);
                var st = Stands(b.x0, b.y0, b.x1 - b.x0 + 1, b.y1 - b.y0 + 1).FindAll(i => r0[i]);
                if (st.Count > 0 && _g.InPlan(b.x0, b.y0) && _g.InRange(b.x0, b.y0)) olds.Add(($"{o.id} ({b.x0},{b.y0})", st));
                var z = slotZones.Find(q => v.ZoneTiles[q.Id].Contains((b.x0, b.y0)));
                if (z == null) continue;
                v.Slots.Add(new BasePlanSlot { Zone = z.Id, Item = o.id, X = b.x0, Y = b.y0, W = b.x1 - b.x0 + 1, H = b.y1 - b.y0 + 1, By = "seen", State = BasePlanSlot.Placed, Seen = o.id });
            }
            return olds;
        }

        // C6: the answer's slots — the size (A: not known → left out), the footprint (C5 · C7a: A), its own zone (B)
        public void AnswerSlots(BasePlanVerdict v, List<(string item, int x, int y)> answer, BasePlanAsk ask)
        {
            foreach (var s in answer)
            {
                (int w, int h)? size = s.item == "chest" ? ask.ChestSize : s.item == "station" ? ask.StationSize : ask.SizeOf?.Invoke(s.item);
                if (size == null) { Warn(v, $"slots {s.item} ({s.x},{s.y}) 버림: 크기를 모름"); continue; }
                var slot = TryPlace(s.item, s.x, s.y, size.Value.w, size.Value.h, out string why);
                if (slot == null)
                {
                    string issue = $"slots {s.item} ({s.x},{s.y}) 버림: {why}";
                    Warn(v, issue);
                    v.WorkIssues.Add(issue);
                    continue;
                }
                string kind = KindOf(s.item);
                var z = v.Zones.Find(q => q.Kind == kind && v.ZoneTiles[q.Id].Contains((s.x, s.y)));
                if (z == null) { Warn(v, $"slots {s.item} ({s.x},{s.y}): 제 구역({kind}) 밖"); z = v.Zones.Find(q => v.ZoneTiles[q.Id].Contains((s.x, s.y))); }
                slot.Zone = z?.Id ?? ""; slot.By = "llm";
                if (kind == "craft") slot.Use = RowKind(ask, s.item);
                v.Slots.Add(slot);
            }
        }

        // 4.0: each row laid from → to, a 1×1 slot a tile
        public void LayRows(BasePlanVerdict v, List<RowIn> rows, BasePlanAsk ask)
        {
            var a = _g.A;
            var prevRowTiles = new HashSet<(int x, int y, string kind)>();
            if (_g.In?.Previous?.Rows != null)
                foreach (var pr in _g.In.Previous.Rows)
                    if (pr != null) foreach (var pt in pr.Tiles()) prevRowTiles.Add((pt.x, pt.y, pr.Kind ?? ""));
            var aisleOf = new Dictionary<(int x, int y), int>();
            foreach (var r in rows) foreach (var t in r.Row.Tiles()) { var ft = (t.x + BasePlanRow.Dx(r.Row.Front), t.y + BasePlanRow.Dy(r.Row.Front)); if (!aisleOf.ContainsKey(ft)) aisleOf[ft] = r.N; }
            var path = new HashSet<(int x, int y)>();
            foreach (var z in v.Zones) if (z.Kind == "path") path.UnionWith(v.ZoneTiles[z.Id]);
            var rowOf = new Dictionary<int, int>();
            foreach (var r in rows)
            {
                var placed = new List<BasePlanSlot>();
                var cut = new Dictionary<string, int>(StringComparer.Ordinal); var warn = new Dictionary<string, int>(StringComparer.Ordinal);
                void Cut((int x, int y) t, string w) { v.Cuts.Add((t.x, t.y, w)); cut[w] = cut.TryGetValue(w, out int c) ? c + 1 : 1; }
                void Note(string w) { warn[w] = warn.TryGetValue(w, out int c) ? c + 1 : 1; }
                var zone = v.Zones.Find(q => q.Id == r.Row.Zone);
                var zoneTiles = zone != null ? v.ZoneTiles[zone.Id] : null;
                var tiles = r.Row.Tiles();
                foreach (var t in tiles)
                {
                    if (!_g.InPlan(t.x, t.y)) { Cut(t, "창 밖"); continue; }
                    int i = _g.Idx(t.x, t.y);
                    char c = _s[i];
                    if (AIBasePlanMap.IsObject(c) || _objectCells.Contains(i))
                    {
                        if (prevRowTiles.Contains((t.x, t.y, r.Row.Kind ?? ""))) continue;
                        Cut(t, "이미 물건이 있는 칸"); continue;
                    }
                    if (Math.Abs((long)t.x - a.baseX) + Math.Abs((long)t.y - a.baseY) <= 1) { Cut(t, "기지 지점·그 4방"); continue; }
                    if (c == 'x') { Cut(t, "기지 범위 밖"); continue; }
                    if (c != '.' && c != ',' && c != '=' && c != 'g') { Cut(t, "놓을 수 없는 칸(벽·물·용암·레일·일군 땅·스폰 받침)"); continue; }
                    if (_blocked[i]) { Note(rowOf.TryGetValue(i, out int other) ? $"줄 {other}과 같은 칸(앞 줄이 가짐)" : "다른 자리와 같은 칸"); continue; }
                    var slot = TryPlace(r.Row.Kind == "chest" ? "chest" : "station", t.x, t.y, 1, 1, out _);
                    if (slot == null) { Cut(t, "길을 끊음(코어·문·창 끝)"); continue; }
                    rowOf[i] = r.N;
                    slot.Zone = zone?.Id ?? ""; slot.By = "llm"; slot.Use = r.Row.Kind == "chest" ? "" : r.Row.Kind;
                    v.Slots.Add(slot); placed.Add(slot);
                    if (zoneTiles == null || !zoneTiles.Contains(t)) Note("구역 밖");
                    if (path.Contains(t)) Note("path 위");
                    if (aisleOf.TryGetValue(t, out int an) && an != r.N) Note($"줄 {an}의 앞 통로 위");
                }
                _rows.Add((r, placed));
                var parts = new List<string>();
                foreach (var kv in cut) parts.Add($"{kv.Key} {kv.Value}칸 잘림");
                foreach (var kv in warn) parts.Add($"{kv.Key} {kv.Value}칸");
                if (parts.Count > 0) Warn(v, $"{r.Tag} [{r.Row.X0},{r.Row.Y0}]→[{r.Row.X1},{r.Row.Y1}]: {tiles.Count}칸 중 {placed.Count}칸 놓임 · {string.Join(", ", parts)}");
            }
        }

        // V6: each kept move's target — the first free row tile (not taken by another move) of its kind in its zone; none: no target
        // (MovesKept leaves the move out with a warning)
        public void MoveTargets(BasePlanVerdict v, BasePlanAsk ask)
        {
            foreach (var (m, zoneId) in MoveWants)
            {
                string kind = RowKind(ask, m.Item);
                foreach (var s in v.Slots)
                {
                    if (s.By == "seen" || s.State != BasePlanSlot.Free || s.ForMove != "" || s.Zone != zoneId || MoveSlots.ContainsValue(s)) continue;
                    if (s.W < m.W || s.H < m.H || (kind == "chest" ? s.Item != "chest" : s.Item != "station" || s.Use != kind)) continue;
                    s.Item = m.Item; MoveSlots[m] = s; break;
                }
            }
        }

        // 2.5: use an explicit item slot first, then the first free row tile of its kind. A slot serves one request.
        public void NameToPlace(BasePlanVerdict v, BasePlanAsk ask)
        {
            if (_g.In.ToPlace.Count == 0) return;
            var rows = new HashSet<BasePlanSlot>();
            foreach (var (_, slots) in _rows) rows.UnionWith(slots);
            var free = v.Slots.FindAll(s => s.By != "seen" && s.State == BasePlanSlot.Free && s.ForMove == "" && !MoveSlots.ContainsValue(s));
            foreach (var p in _g.In.ToPlace)
            {
                string kind = RowKind(ask, p.item);
                var got = free.Find(s => !rows.Contains(s) && s.W >= p.w && s.H >= p.h && AIBasePlanSlots.Fits(s, p.item, p.w, p.h) == 1)
                    ?? free.Find(s => rows.Contains(s) && s.W >= p.w && s.H >= p.h &&
                        (kind == "chest" ? s.Item == "chest" : s.Item == "station" && s.Use == kind))
                    ?? (AIBasePlanSlots.IsPowerSlotUse(kind)
                        ? free.Find(s => rows.Contains(s) && s.W >= p.w && s.H >= p.h && s.Item == "station" && s.Use == "station")
                        : null);
                if (got != null) { got.Item = p.item; free.Remove(got); continue; }
                v.Unplaced.Add($"{p.item} {p.w}×{p.h}");
                Warn(v, $"앞으로 놓을 {p.item} {p.w}×{p.h}: 지정 자리나 kind '{kind}' 줄에 빈 칸이 없음");
            }
        }

        // C11: on the map of now (before the digs), the slots off the dig tiles keep C7a too (A: left out with a warning)
        public void PreDig(BasePlanVerdict v, HashSet<(int x, int y)> digTiles)
        {
            var pre = new Filler(_g, _g.Sym);
            foreach (int i in _objectCells) pre._objectCells.Add(i);
            pre.Groups();
            foreach (var s in v.Slots.ToArray())
            {
                if (s.By == "seen" || Covers(s, digTiles)) continue;
                var cells = new List<int>();
                for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++) { int i = _g.Idx(x, y); cells.Add(i); pre._blocked[i] = true; }
                if (pre.Holds()) continue;
                foreach (int i in cells) { pre._blocked[i] = false; _blocked[i] = false; _slotAt.Remove(i); }
                v.Slots.Remove(s);
                foreach (var (_, rs) in _rows) rs.Remove(s);
                foreach (var m in new List<BasePlanMove>(MoveSlots.Keys)) if (MoveSlots[m] == s) MoveSlots.Remove(m);
                v.Cuts.Add((s.X, s.Y, "캐기 전 지도에서 길을 끊음"));
                Warn(v, $"자리 {s.Item} ({s.X},{s.Y}) 뺌: 캐기 전 지도에서 길을 끊음(코어·문·창 끝)");
            }
        }
        static bool Covers(BasePlanSlot s, HashSet<(int x, int y)> tiles)
        {
            for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++) if (tiles.Contains((x, y))) return true;
            return false;
        }

        // ---- N7: what cut the way to a move's object (MovesKept)

        const int MaxNecks = 8;   // the tiles named a row or slot

        /// <summary>The tile was reached on the map after the digs, before any slot or row of this answer (Begin).</summary>
        public bool ReachedBefore(int x, int y) => _before != null && _g.A.In(x, y) && _before[_g.Idx(x, y)];

        /// <summary>
        /// N7: for each move's targets (its stand tiles reached before any slot or row), the rows and the slots of this answer that cut
        /// them off: freed in order (the rows, then the slots not in a row) until one target is reached, then each one that is not needed
        /// taken back — the fewest found, none of them less. Per row or slot, its tiles that alone open the way with the others freed
        /// (8 at most; none: no one tile does). Moves with the same rows or slots and the same tiles are one WayCut. The targets' places
        /// in the unreached map (a walkable part, or the tile itself when covered) say which moves share the work. Every block is put
        /// back to the value it had.
        /// </summary>
        public List<WayCut> CutWays(IList<List<int>> targets)
        {
            var units = new List<(WayUnit unit, List<int> cells)>();
            var inRow = new HashSet<BasePlanSlot>();
            foreach (var (row, slots) in _rows)
            {
                var cells = new List<int>();
                foreach (var s in slots) { inRow.Add(s); cells.AddRange(CellsOf(s)); }
                if (cells.Count == 0) continue;
                var w = row.Row;
                units.Add((new WayUnit { Row = true, N = row.N, Zone = w.Zone, Kind = w.Kind, X0 = w.X0, Y0 = w.Y0, X1 = w.X1, Y1 = w.Y1 }, cells));
            }
            var lone = new List<BasePlanSlot>();
            foreach (var s in _slotAt.Values) if (!inRow.Contains(s) && !lone.Contains(s)) lone.Add(s);
            foreach (var s in lone) units.Add((new WayUnit { Item = s.Item, X0 = s.X, Y0 = s.Y }, CellsOf(s)));
            var saved = new Dictionary<int, bool>();
            foreach (var u in units) foreach (int i in u.cells) saved[i] = _blocked[i];
            try
            {
                var now = Reach();
                var part = new int[_s.Length];
                for (int i = 0; i < part.Length; i++) part[i] = -1;
                int parts = 0;
                // a walkable part the base point does not reach now, numbered
                void Flood(int start, int id)
                {
                    var q = new Queue<int>(); part[start] = id; q.Enqueue(start);
                    while (q.Count > 0)
                    {
                        int i = q.Dequeue(); int x = X(i), y = Y(i);
                        for (int k = 0; k < 4; k++)
                        {
                            int nx = x + Dx[k], ny = y + Dy[k];
                            if (!_g.A.In(nx, ny)) continue;
                            int j = _g.Idx(nx, ny);
                            if (part[j] < 0 && !now[j] && Walkable(j)) { part[j] = id; q.Enqueue(j); }
                        }
                    }
                }
                // the targets' places: a walkable part as -(id + 1), a covered tile as its index
                string KeyOf(List<int> t)
                {
                    var k = new SortedSet<int>();
                    foreach (int i in t)
                    {
                        if (Walkable(i) && !now[i]) { if (part[i] < 0) Flood(i, parts++); k.Add(-(part[i] + 1)); }
                        else k.Add(i);
                    }
                    return string.Join(",", k);
                }
                // the targets reached with these units (and one more tile) freed; the blocks back to their values after each try
                bool Opens(List<int> t, List<int> free, int extra)
                {
                    try
                    {
                        foreach (int u in free) foreach (int i in units[u].cells) _blocked[i] = false;
                        if (extra >= 0) _blocked[extra] = false;
                        var r = Reach();
                        return t.Exists(i => r[i]);
                    }
                    finally { foreach (var kv in saved) _blocked[kv.Key] = kv.Value; }
                }
                (List<int> set, List<List<(int x, int y)>> necks) Cause(List<int> t)
                {
                    var free = new List<int>(); bool open = false;
                    for (int u = 0; u < units.Count && !open; u++) { free.Add(u); open = Opens(t, free, -1); }
                    if (!open) throw new InvalidOperationException("the targets are not reached with every row and slot of this answer freed");
                    for (int k = 0; k < free.Count;)
                    {
                        var less = new List<int>(free); less.RemoveAt(k);
                        if (Opens(t, less, -1)) free = less; else k++;
                    }
                    var necks = new List<List<(int x, int y)>>();
                    foreach (int u in free)
                    {
                        var others = free.FindAll(o => o != u); var l = new List<(int x, int y)>();
                        foreach (int c in units[u].cells) { if (l.Count >= MaxNecks) break; if (Opens(t, others, c)) l.Add((X(c), Y(c))); }
                        necks.Add(l);
                    }
                    return (free, necks);
                }
                var memo = new Dictionary<string, (List<int> set, List<List<(int x, int y)>> necks)>();
                var groups = new Dictionary<string, WayCut>();
                var result = new List<WayCut>();
                // every move's key read on the map as it is, before any cause is looked for
                var keys = new string[targets.Count];
                for (int mi = 0; mi < targets.Count; mi++) keys[mi] = KeyOf(targets[mi]);
                for (int mi = 0; mi < targets.Count; mi++)
                {
                    var t = targets[mi];
                    string key = keys[mi];
                    if (!memo.TryGetValue(key, out var cause)) { cause = Cause(t); memo[key] = cause; }
                    var gk = new System.Text.StringBuilder();
                    for (int k = 0; k < cause.set.Count; k++) gk.Append(cause.set[k]).Append(':').Append(string.Join(",", cause.necks[k])).Append('|');
                    if (!groups.TryGetValue(gk.ToString(), out var cutOf))
                    {
                        cutOf = new WayCut();
                        for (int k = 0; k < cause.set.Count; k++)
                        {
                            var u = units[cause.set[k]].unit;
                            var c = new WayUnit { Row = u.Row, N = u.N, Zone = u.Zone, Kind = u.Kind, Item = u.Item, X0 = u.X0, Y0 = u.Y0, X1 = u.X1, Y1 = u.Y1 };
                            c.Necks.AddRange(cause.necks[k]);
                            cutOf.Units.Add(c);
                        }
                        groups[gk.ToString()] = cutOf; result.Add(cutOf);
                    }
                    cutOf.Moves.Add(mi);
                }
                return result;
            }
            finally { foreach (var kv in saved) _blocked[kv.Key] = kv.Value; }
        }
        List<int> CellsOf(BasePlanSlot s)
        {
            var l = new List<int>();
            for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++) if (_g.A.In(x, y)) l.Add(_g.Idx(x, y));
            return l;
        }

        // C7b · C7c · C7d (B): what the placed slots cut off, warned — a zone reached before and not now, a path tile reached before and
        // not now (not under a slot), a new slot with no stand reached (a row tile: its front blocked), an object there before whose
        // stands are all cut ('있던 물건': no turn 2)
        public void AfterWarnings(BasePlanVerdict v, List<BasePlanZone> zones, List<(string what, List<int> stands)> olds)
        {
            var r = Reach();
            foreach (var z in zones)
            {
                if (!v.ZoneTiles.TryGetValue(z.Id, out var tiles) || tiles.Count == 0) continue;
                if (z.Kind == "path")
                {
                    int cutOff = 0;
                    foreach (var t in tiles) { int i = _g.Idx(t.x, t.y); if (_before[i] && !r[i] && !_blocked[i]) cutOff++; }
                    if (cutOff > 0) Warn(v, $"{z.Id}: 자리 때문에 기지 지점에서 닿지 않는 path {cutOff}칸");
                    continue;
                }
                var grp = ZoneGroup(tiles, z.Kind);
                bool was = grp.Exists(i => _before[i]), now = grp.Exists(i => r[i]);
                if (was && !now) Warn(v, $"{z.Id}: 놓인 자리 때문에 기지 지점에서 닿지 않음");
            }
            var rowSlots = new HashSet<BasePlanSlot>();
            foreach (var (row, slots) in _rows)
            {
                int blocked = 0;
                foreach (var s in slots)
                {
                    rowSlots.Add(s);
                    if (!v.Slots.Contains(s)) continue;
                    int fx = s.X + BasePlanRow.Dx(row.Row.Front), fy = s.Y + BasePlanRow.Dy(row.Row.Front);
                    bool open = _g.A.In(fx, fy) && Walkable(_g.Idx(fx, fy));
                    if (!open) blocked++;
                    else if (!r[_g.Idx(fx, fy)] && !Stands(s.X, s.Y, s.W, s.H).Exists(i => r[i])) Warn(v, $"{row.Tag}: ({s.X},{s.Y}) 앞 칸이 기지 지점에서 닿지 않음");
                }
                if (blocked > 0) Warn(v, $"{row.Tag}: 앞 칸이 막힌 자리 {blocked}칸");
            }
            foreach (var s in v.Slots)
            {
                if (s.By == "seen" || rowSlots.Contains(s)) continue;
                if (!Stands(s.X, s.Y, s.W, s.H).Exists(i => r[i])) Warn(v, $"자리 {s.Item} ({s.X},{s.Y}): 설 칸이 기지 지점에서 닿지 않음");
            }
            foreach (var (what, stands) in olds)
                if (!stands.Exists(i => r[i])) OldWarn(v, $"있던 물건 {what}: 줄·자리가 마지막 설 칸을 막음");
        }
    }

    /// <summary>N7: one row or one slot of an answer that cuts the way to a move's object (Filler.CutWays).</summary>
    public sealed class WayUnit
    {
        public bool Row;                          // a row of the answer's rows; else one of its slots
        public int N;                             // the row's place in the answer's rows (1…)
        public string Zone = "", Kind = "", Item = "";
        public int X0, Y0, X1, Y1;                // a row's from → to; a slot's tile (X0, Y0)
        public readonly List<(int x, int y)> Necks = new List<(int x, int y)>();   // its tiles that alone open the way, the others freed
    }

    /// <summary>N7: the rows and slots that together cut the way to some moves' objects, and those moves (their places in CutWays' list).</summary>
    public sealed class WayCut
    {
        public readonly List<WayUnit> Units = new List<WayUnit>();
        public readonly List<int> Moves = new List<int>();
    }
}
