// AIBaseDigRules — 기지 설계 ①단계 B4 (설계 2026-11-15-기지설계-1단계 design.md 6A.2 · 6A.3 · 6A.4, 9장 B4 줄): which walls a widen
// dig may break. Unity-free: core-tests BASEDIG. Nothing in the mod calls this yet (B13 / B14 wire it; no behaviour changes in B4).
// The game has no 'placed' mark on a tile (Core/AIBaseWalls.cs), so the evidence is stacked and any one keeps the wall (6A.2:
// unsure → not dug, as the dig asks no one first).
//   Classify (6A.2)  a '#' wall of the area-input: natural, or kept by
//     1  a made wall 'B', a structure wall 'S', a fence 'f' (they are no '#': kept as such)
//     2  its wall item is made by a recipe and is no natural wall's (AIBaseWalls.WhyPlaced: ByMade; the caller's MadeTileset)
//     3  the placed-wall ledger (AIPlacedWalls, B2), or a member's edge memory (AIEdge walls: ByMine; the caller's Remembered)
//     4  open on the map before, a wall now (the previous judgement's map: PrevCode)
//     5  unsure: 8-next to laid floor / rail, a door, a person's placed object
//     6  unsure: a partition one tile thick (open on both sides, east-west or north-south)
//     7  on the rim: 8-next to an open tile out of the base (range ∪ dug), a tile not loaded, the window's edge
//   Check (6A.3)  a dig job's tiles: 1 a natural material wall that Classify lets go · 2 no rail on it or 8-next · 3 no water,
//                lava, pit 4-next · 4 not explosive · 5 breakable (the wall data), no immune layer (and its layers read:
//                ImmuneRead, review-b8b 좋음 5) · 6 the best pickaxe the members in the world have: damage > reduction · 10 within 128 of the base point (the tile read's MaxRadius) — then 7 one
//                layer (all the job dug: no tile 8-next to a non-base open tile, '?' or the window's edge) · 8 reached 4 ways from
//                the base's open tiles through the job · 9 80 tiles and about 10 minutes (AIMoveEstimate), nearest first.
//                Ore walls are dug (11) when 5 and 6 hold.
//   Recheck      1 · 2 · 3 · 7 on the tiles as they are now (right before a hit; the caller reads the live codes)
//   Next         the job's next tile: 4-next to the base (range ∪ dug), not claimed by another (30 s), the nearest to the member
//   KeepWall / UserWall / Filter   the hooks of B3 (BasePlanInput.KeepWall: 'H' on the map, UserWall: 'U'; BasePlanAsk.DigFilter: Check 10)
//   B7 (사용자 결정 2026-11-15): DigContext.UserWalls — the tiles of the answer's digs items with user_walls on (the default) — lifts
//   the evidence of a person's wall (1 for 'B', 2–6) in Check and Recheck; 7 and the 6A.3 rules stay
using System;
using System.Collections.Generic;

public sealed class BaseDigFacts
{
    public AIPlacedWalls Ledger;                                   // 3: the placed-wall ledger (B2)
    public HashSet<(int x, int y)> Remembered;                     // 3: the walls a member's edge plan remembers placing (AIEdge, ByMine)
    public Func<string, bool> MadeTileset;                         // 2: a wall tileset whose item a recipe makes and that is no natural wall's
    public Func<int, int, char> PrevCode;                          // 4: the area code on the map before ('\0': not known)
    public Func<string, bool> Explosive;                           // Check 4 (AIWallData.IsExplosive by the wall's tileset)
    public Func<string, (int health, int reduction)?> WallData;    // Check 5 (AIWallData.TryGet); null result: not breakable
    public int BestDamage;                                         // Check 6: the best mining item the members in the world have (20 + its own MiningIncrease; no buff: review-b8b 확인 2)
    public HashSet<(int x, int y)> Immune;                         // Check 5: tiles with an immune layer
    // review-b8b 좋음 5 (HEAD): the tiles whose layers were read (loaded) for Immune — a tile not in it: its immune layer is not
    // known, not dug (a digs item reaching past the read boxes, a tile not loaded). null: not given (Immune taken as all there is)
    public HashSet<(int x, int y)> ImmuneRead;
    public int MaxTiles = 80;                                      // Check 9 (Q-C)
    public float MaxSeconds = 600f;                                // Check 9: about 10 minutes
    public int MaxRadius = 128;                                    // Check 10 (S4 6.9 MaxRadius)

    // 검수 G1 (review-b1-b4.md): the facts a dig cannot go without. One missing (the ledger not read yet — AIPlacedWallBook.Ledger
    // gives null then —, no wall data, no explosive rule, no recipe rule) → nothing is dug (closed: Check skips every tile, the map
    // draws every '#' as H). Remembered, PrevCode, Immune may be left out: none known.
    public List<string> Missing()
    {
        var l = new List<string>();
        if (Ledger == null) l.Add("놓은 벽 장부를 아직 읽지 못함");
        if (MadeTileset == null) l.Add("레시피 벽 판정 없음");
        if (WallData == null) l.Add("벽 자료 없음");
        if (Explosive == null) l.Add("폭발 벽 판정 없음");
        return l;
    }
    public bool Ready => Ledger != null && MadeTileset != null && WallData != null && Explosive != null;
    public string MissingText => "캐기 사실 없음: " + string.Join(", ", Missing());
}

public struct DigClass
{
    public bool Natural;     // a natural material wall nothing keeps
    public int Evidence;     // 0 natural (or not a '#'), else the 6A.2 row that keeps it
    public string Why;
}

// what one area (and its overlay, range, dug tiles) gives every rule: the base's tiles, the person's object tiles
public sealed class DigContext
{
    public BasePlanInput In;
    public BaseDigFacts F;
    public readonly HashSet<(int x, int y)> Base = new HashSet<(int x, int y)>();     // the range ∪ the dug tiles (no range: the base point's zone)
    public readonly HashSet<(int x, int y)> Person = new HashSet<(int x, int y)>();   // a placed object's tiles (evidence 5; 재검수 G9: see Context)
    public Func<int, int, char> Code;                                                 // the area code (Recheck: the live one)
    // B7 (사용자 결정 2026-11-15 '사용자 벽도 허물어도 돼', base_plan 답 digs 항목의 user_walls): a tile where a wall a person may have
    // placed is dug too — 6A.2 evidence 1 (a made wall 'B' only: a structure wall 'S' is no person's, a fence 'f' has no tileset)
    // and 2–6 do not keep it; 7 (the one layer to the outside), 6A.3 2–6 · 8–10 (rail next to it, water 4-next, the wall data …) and
    // doors / rail / laid floor / objects themselves (no walls) stay as they are. null: no tile (the B4 rule as it was)
    public Func<int, int, bool> UserWalls;
    public HashSet<(int x, int y)> UserDug;                                           // Check: the tiles kept only because UserWalls lifted their evidence
    // 기지 설계 3판 4.4 D7 (B): the base_plan check keeps the tiles past one job's size (MaxTiles 80 · MaxSeconds about 10 minutes) and
    // warns — NoCap on; Over: the tiles past it, Seconds: the job's estimate (both set by Check 9)
    public bool NoCap; public int Over; public float Seconds;
    public AreaInput A => In.Area;
    public bool Rail(int x, int y) => In.Rail(x, y);   // 검수 G4: the overlay's rail or the area-input's rails (one rule, BasePlanInput.Rail)
}

public static class AIBaseDigRules
{
    public const float ClaimSeconds = 30f;
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    public static DigContext Context(BasePlanInput input, BaseDigFacts facts)
    {
        var c = new DigContext { In = input, F = facts ?? new BaseDigFacts() };
        var a = input.Area;
        c.Code = (x, y) => a.At(x, y);
        if (input.Range != null) foreach (var t in input.Range) c.Base.Add(t);
        else { var bz = AIBaseAreaMap.Build(a)?.Base; if (bz != null) foreach (var t in bz.tiles) c.Base.Add(t); }
        foreach (var t in input.Dug) c.Base.Add(t);
        // 재검수 G9 (검수 G2 narrowed): the recipe catalogue read (S2's craftable_catalog > 0) → a person's kinds (HumanKinds) and the
        // core / statue only — mushrooms, stalagmites, bushes, wooden crates of the cave are no person's; not read (or not known) →
        // S2 wrote a person's objects as 'object', so every object not of a scene (doors, spawn pads, respawn points apart) is unsure
        bool known = input.CraftableCatalog > 0;
        foreach (var o in a.objects)
        {
            if (o.scene) continue;
            bool person = known ? AIBaseAreaMap.HumanKinds.Contains(o.kind) || o.kind == "core" || o.kind == "statue"
                                : o.kind != "door" && o.kind != "owndoor" && o.kind != "spawnpad" && o.kind != "respawn";
            if (person) foreach (var t in o.tiles) c.Person.Add(t);
        }
        return c;
    }

    static bool IsWallCode(char c) => c == '#' || c == 'B' || c == 'S' || c == 'f';
    internal static bool IsOpenCode(char c) => c != '\0' && c != '?' && !IsWallCode(c);

    // thick: the codes the partition rule (6) reads — the job's start map in Recheck (재검수 K3); null: c.Code
    public static DigClass Classify(DigContext c, int x, int y, Func<int, int, char> thick = null)
    {
        char code = c.Code(x, y);
        if (code == 'B' || code == 'S' || code == 'f') return new DigClass { Evidence = 1, Why = code == 'B' ? "만든 벽(B)" : code == 'S' ? "구조물 벽(S)" : "울타리(f)" };
        if (code != '#') return new DigClass { Why = "벽이 아님" };
        string ts = c.A.Tileset(x, y);
        if (c.F.MadeTileset != null && ts != "" && c.F.MadeTileset(ts)) return new DigClass { Evidence = 2, Why = $"레시피로 만드는 벽({ts})" };
        if (c.F.Ledger != null && c.F.Ledger.Contains(x, y)) { var w = c.F.Ledger.At(x, y); return new DigClass { Evidence = 3, Why = $"놓은 벽 장부({w.Item}, {(string.IsNullOrEmpty(w.By) ? AIPlacedWalls.UnknownBy : w.By)})" }; }
        if (c.F.Remembered != null && c.F.Remembered.Contains((x, y))) return new DigClass { Evidence = 3, Why = "멤버 둘레 기억의 놓은 벽" };
        if (c.F.PrevCode != null && IsOpenCode(c.F.PrevCode(x, y))) return new DigClass { Evidence = 4, Why = "앞 판 지도에서 열린 칸이었음" };
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                int nx = x + dx, ny = y + dy; char n = c.Code(nx, ny);
                if (n == '=' || n == 'D' || c.Rail(nx, ny) || c.Person.Contains((nx, ny))) return new DigClass { Evidence = 5, Why = n == '=' || c.Rail(nx, ny) ? "깐 바닥·레일 옆" : n == 'D' ? "문 옆" : "놓은 물체 옆" };
            }
        var t = thick ?? c.Code;
        if (IsOpenCode(t(x - 1, y)) && IsOpenCode(t(x + 1, y)) || IsOpenCode(t(x, y - 1)) && IsOpenCode(t(x, y + 1))) return new DigClass { Evidence = 6, Why = "두께 1 칸막이" };
        string rim = Rim(c, x, y, null);
        if (rim != null) return new DigClass { Evidence = 7, Why = rim };
        return new DigClass { Natural = true, Why = "자연 재료 벽" };
    }

    // 6A.2 7 / 6A.3 7: a reason when the tile touches (8 ways) what is out of the base (dug: the job's tiles, counted as base)
    static string Rim(DigContext c, int x, int y, HashSet<(int x, int y)> dug)
    {
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                int nx = x + dx, ny = y + dy;
                if (!c.A.In(nx, ny)) return "창 가장자리";
                char n = c.Code(nx, ny);
                if (n == '?') return "로드 안 된 칸 옆";
                if (!IsOpenCode(n) || c.Base.Contains((nx, ny)) || dug != null && dug.Contains((nx, ny))) continue;
                if (!AIBaseWiden.SealFlow) return "기지 밖 열린 칸 옆(뚫림)";
                // 기지 넓히기 1차 X6 (plan-6 3.2-2, P1): only a laid floor, a placed object or a crop out of the base 4-next keeps the layer — a cave or
                // an empty passage beside is dug (the seal closes the widened range after the dig)
                if ((dx == 0 || dy == 0) && (n == '=' || c.Person.Contains((nx, ny)))) return "기지 밖 바닥·물건·밭 옆";
            }
        return null;
    }

    // B7 (사용자 결정): the evidence a person's wall gives — 1 for a made wall 'B' only, 2–6 — that UserWalls lifts at (x, y)
    public static bool UserEvidence(DigClass k, char code) => k.Evidence >= 2 && k.Evidence <= 6 || k.Evidence == 1 && code == 'B';
    static bool Lifted(DigContext c, int x, int y, DigClass k) => c.UserWalls != null && !k.Natural && UserEvidence(k, c.Code(x, y)) && c.UserWalls(x, y);

    // the per-tile rules (1–6, 10); null: may be dug (user: only because UserWalls lifted a person's wall evidence)
    static string Tile(DigContext c, int x, int y, out bool user)
    {
        user = false;
        var a = c.A;
        if (Math.Sqrt((double)(x - a.baseX) * (x - a.baseX) + (double)(y - a.baseY) * (y - a.baseY)) > c.F.MaxRadius) return $"기지 지점 {c.F.MaxRadius}칸 밖";
        var k = Classify(c, x, y);
        if (k.Evidence == 7) k = new DigClass { Natural = true };   // the rim is judged with the job's tiles counted (7 below)
        user = Lifted(c, x, y, k);
        if (!k.Natural && !user) return k.Why;
        char code = c.Code(x, y);
        if (code != '#' && !(user && code == 'B')) return "벽이 아님";
        for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) if (c.Rail(x + dx, y + dy)) return "레일 옆";
        for (int k4 = 0; k4 < 4; k4++) { char n = c.Code(x + Dx[k4], y + Dy[k4]); if (n == '~' || n == '^') return "물·용암·구덩이 옆"; }
        string ts = a.Tileset(x, y);
        if (ts == "") return "재료를 모르는 벽";
        if (c.F.Explosive != null && c.F.Explosive(ts)) return "폭발 벽";
        if (c.F.Immune != null && c.F.Immune.Contains((x, y))) return "보호 칸(immune)";
        if (c.F.ImmuneRead != null && !c.F.ImmuneRead.Contains((x, y))) return "보호 칸인지 모름(읽지 않은 칸)";
        if (c.F.WallData != null)
        {
            var wd = c.F.WallData(ts);
            if (wd == null) return "부술 수 없는 벽";
            if (c.F.BestDamage <= wd.Value.reduction) return $"도구 부족: 추정 피해 {c.F.BestDamage} ≤ 감소 {wd.Value.reduction}";
        }
        return null;
    }

    // a dig job's tiles: the kept ones (nearest the base first); each one left out is in skipped with why
    public static List<(int x, int y)> Check(DigContext c, IEnumerable<(int x, int y)> tiles, List<BasePlanSkip> skipped)
    {
        var cand = new HashSet<(int x, int y)>();
        c.UserDug = new HashSet<(int x, int y)>();
        if (!c.F.Ready)
        {
            var once = new HashSet<(int x, int y)>();
            foreach (var t in tiles) if (once.Add(t)) skipped?.Add(new BasePlanSkip { X = t.x, Y = t.y, Why = c.F.MissingText });
            return new List<(int x, int y)>();
        }
        var user = new HashSet<(int x, int y)>();
        foreach (var t in tiles)
        {
            if (cand.Contains(t)) continue;
            string why = Tile(c, t.x, t.y, out bool u);
            if (why != null) { skipped?.Add(new BasePlanSkip { X = t.x, Y = t.y, Why = why }); continue; }
            cand.Add(t);
            if (u) user.Add(t);
        }
        // 7 one layer, with every tile of the job dug
        foreach (var t in new List<(int x, int y)>(cand))
        {
            string rim = Rim(c, t.x, t.y, cand);
            if (rim != null) { cand.Remove(t); skipped?.Add(new BasePlanSkip { X = t.x, Y = t.y, Why = "한 겹 남김: " + rim }); }
        }
        // 8 reached from the base's open tiles, 4 ways through the job (the order: by the walk's step)
        var order = new List<(int x, int y)>();
        var seen = new HashSet<(int x, int y)>();
        var q = new Queue<(int x, int y)>();
        var start = new List<(int x, int y)>(cand);
        start.Sort((p, r) => p.y != r.y ? p.y.CompareTo(r.y) : p.x.CompareTo(r.x));
        foreach (var t in start)
            for (int k = 0; k < 4; k++)
            {
                var n = (t.x + Dx[k], t.y + Dy[k]);
                if (c.Base.Contains(n) && IsOpenCode(c.Code(n.Item1, n.Item2))) { seen.Add(t); q.Enqueue(t); break; }
            }
        while (q.Count > 0)
        {
            var t = q.Dequeue(); order.Add(t);
            for (int k = 0; k < 4; k++)
            {
                var n = (t.x + Dx[k], t.y + Dy[k]);
                if (cand.Contains(n) && seen.Add(n)) q.Enqueue(n);
            }
        }
        foreach (var t in start) if (!seen.Contains(t)) skipped?.Add(new BasePlanSkip { X = t.x, Y = t.y, Why = "기지 안 열린 칸에서 이어 닿지 않음" });
        // 9 80 tiles and about 10 minutes
        var keep = new List<(int x, int y)>();
        float secs = 0f;
        c.Over = 0;
        foreach (var t in order)
        {
            int hits = 1;
            var wd = c.F.WallData?.Invoke(c.A.Tileset(t.x, t.y));
            if (wd != null && c.F.BestDamage > wd.Value.reduction) hits = AIPathBreak.Hits(true, wd.Value.health, wd.Value.reduction, c.F.BestDamage);
            float s = AIMoveEstimate.Seconds(1f, hits);
            // 3판 D7: past the size kept and counted (Check warns)
            if (c.NoCap) { if (keep.Count >= c.F.MaxTiles || secs + s > c.F.MaxSeconds) c.Over++; keep.Add(t); secs += s; continue; }
            if (keep.Count >= c.F.MaxTiles || secs + s > c.F.MaxSeconds) { skipped?.Add(new BasePlanSkip { X = t.x, Y = t.y, Why = keep.Count >= c.F.MaxTiles ? $"한 일감 {c.F.MaxTiles}칸 넘음" : $"한 일감 약 {c.F.MaxSeconds / 60f:0}분 넘음" }); continue; }
            keep.Add(t); secs += s;
        }
        c.Seconds = secs;
        c.UserDug = new HashSet<(int x, int y)>();
        foreach (var t in keep) if (user.Contains(t)) c.UserDug.Add(t);
        return keep;
    }

    // right before a hit. 검수 K1 (review-b1-b4.md): the evidence 1–6 on the codes the job was made on (c.Code: a tile of the job
    // dug since must not make its neighbour a 'partition one tile thick'); on the codes as they are now (liveCode) only: no wall
    // there any more, rail, water / lava / a pit 4-next, and 7 (a breach), the job's dug tiles counted as base
    // 재검수 K3: only the partition rule (6) is read on the start map; the rest of 6A.2 (a made wall seen now, the ledger, laid floor /
    // a door / rail / an object next to it now) on the live codes — a floor or a door the host put in after the job was made stops it.
    // The job's own dug tiles become '.', never '=' or 'D', so they trip none of it.
    public static string Recheck(DigContext c, Func<int, int, char> liveCode, int x, int y, HashSet<(int x, int y)> jobTiles)
    {
        if (!c.F.Ready) return c.F.MissingText;
        var keep = c.Code;
        try
        {
            c.Code = liveCode ?? keep;
            var k = Classify(c, x, y, keep);
            bool user = k.Evidence != 7 && Lifted(c, x, y, k);   // B7: the job's user_walls (UserWalls) lifts a person's wall evidence here too
            if (!k.Natural && k.Evidence != 7 && !user) return k.Why;
            char code = c.Code(x, y);
            if (code != '#' && !(user && code == 'B')) return "벽이 아님";
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) if (c.Rail(x + dx, y + dy)) return "레일 옆";
            for (int k4 = 0; k4 < 4; k4++) { char n = c.Code(x + Dx[k4], y + Dy[k4]); if (n == '~' || n == '^') return "물·용암·구덩이 옆"; }
            string rim = Rim(c, x, y, jobTiles);
            return rim != null ? "캐면 뚫림: " + rim : null;
        }
        finally { c.Code = keep; }
    }

    // ------------------------------------------------------------------ the claims and the next tile (6A.4)

    public sealed class Claims
    {
        readonly Dictionary<(int x, int y), (string member, float until)> _c = new Dictionary<(int x, int y), (string member, float until)>();
        public bool Claim((int x, int y) t, string member, float now)
        {
            if (_c.TryGetValue(t, out var h) && h.until > now && h.member != member) return false;
            _c[t] = (member, now + ClaimSeconds);
            return true;
        }
        public void Release((int x, int y) t, string member) { if (_c.TryGetValue(t, out var h) && h.member == member) _c.Remove(t); }
        public string By((int x, int y) t, float now) => _c.TryGetValue(t, out var h) && h.until > now ? h.member : null;
        public int Count => _c.Count;
    }

    // the job's next tile for member at (px, py): not dug, 4-next to the base (the range ∪ dug ∪ the job's dug tiles), not
    // claimed by another member, the nearest; null: none now
    public static (int x, int y)? Next(DigContext c, IEnumerable<(int x, int y)> todo, HashSet<(int x, int y)> dug, Claims claims, string member, float px, float py, float now)
    {
        (int x, int y)? best = null; double bd = double.MaxValue;
        foreach (var t in todo)
        {
            if (dug != null && dug.Contains(t)) continue;
            bool touches = false;
            for (int k = 0; k < 4 && !touches; k++)
            {
                var n = (t.x + Dx[k], t.y + Dy[k]);
                if (c.Base.Contains(n) && IsOpenCode(c.Code(n.Item1, n.Item2)) || dug != null && dug.Contains(n)) touches = true;
            }
            if (!touches) continue;
            string by = claims?.By(t, now);
            if (by != null && by != member) continue;
            double d = (t.x - px) * (t.x - px) + (t.y - py) * (t.y - py);
            if (d < bd || d == bd && best.HasValue && (t.y < best.Value.y || t.y == best.Value.y && t.x < best.Value.x)) { bd = d; best = t; }
        }
        return best;
    }

    // ------------------------------------------------------------------ the hooks of B3

    // BasePlanInput.KeepWall: a '#' this rule keeps (drawn 'H')
    public static Func<int, int, bool> KeepWall(DigContext c) => (x, y) => c.Code(x, y) == '#' && (!c.F.Ready || !Classify(c, x, y).Natural);
    // B7 BasePlanInput.UserWall: of those, a wall a person may have placed (6A.2 evidence 2–6) and not on the rim (7) — drawn 'U':
    // dug when the answer's digs item keeps user_walls on (the default)
    public static Func<int, int, bool> UserWall(DigContext c) => (x, y) =>
    {
        if (!c.F.Ready || c.Code(x, y) != '#') return false;
        var k = Classify(c, x, y);
        return k.Evidence >= 2 && k.Evidence <= 6 && Rim(c, x, y, null) == null;
    };
    // B7 (B14 sets DigContext.UserWalls with it before Recheck): a dig job's user_walls — on everywhere but its keep_user_walls tiles
    public static Func<int, int, bool> JobUserWalls(BasePlanDig d)
    {
        var off = new HashSet<(int x, int y)>();
        if (d != null) foreach (var r in d.KeepUserWalls) for (int x = r.x0; x <= r.x1; x++) off.Add((x, r.y));
        return (x, y) => !off.Contains((x, y));
    }
    // BasePlanAsk.DigFilter: Check on the answer's dig tiles (userWalls: the tiles of the digs items with user_walls on; B7)
    // and userDug gets the kept tiles that are dug only because of it
    public static PlanDigFilter Filter(DigContext c) => (g, tiles, skipped, userWalls, userDug) =>
    {
        var keep = c.UserWalls;
        try
        {
            c.UserWalls = userWalls;
            var kept = Check(c, tiles, skipped);
            if (userDug != null && c.UserDug != null) userDug.UnionWith(c.UserDug);
            return kept;
        }
        finally { c.UserWalls = keep; }
    };
}
