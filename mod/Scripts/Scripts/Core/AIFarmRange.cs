// AIFarmRange — one press of a farm tool over its whole area (k x k): the start tile the game takes for an aimed point,
// what the press will do (the game's one action per press), and what it did (before/after of the area). Unity-free
// (Unity.Mathematics only), checked offline (Tools/core-tests FarmRangeTests).
// farmrange 1-2 (2026-11-14, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-design.md 1-2단계, tool-range-investigate.md):
// - start: PlacementHandler.FindPlaceablePositionFromMouseOrJoystick (decompile 207-225): RoundToInt3(aim - (k-1)/2),
//   math.round = .NET Math.Round (to even at .5); the area is start .. start+k-1 on each axis.
// - hoe: HoeSlot.Dig 79-102: one action for the whole area: a ripe plant anywhere -> HARVEST; else a non-ground diggable
//   tile (floor, rug, rail, lit floor, loose flooring, chrysalis, ground slime) -> DIG_UP; else (mod) an unripe plant ->
//   UNRIPE_HARM; else ground -> HOE; else all dug -> FLATTEN. UNRIPE_HARM is the game's DIG_UP over the plant: the
//   kgdump of base14e (cropDig [Diggable 1, DestructibleObject 0, SurfacePriority none, RootPlant 0] for the 61 crop
//   prefabs) makes the plant itself the tile's target (PlacementHandlerDigging 149-158, no SurfacePriority so 182 keeps
//   it), its tile type is none (not ground/dug), so the press is DIG_UP_NON_GROUND_TILES and destroys it (HoeSlot
//   79-101); the three RootPlant prefabs are no target. Kept as its own name for the log.
// - water can: WaterCanSlot.PlaceItem: something water removes (CanBeRemovedByWaterCD) and water left -> REMOVE; else
//   dug ground and water left -> WATER; else water -> FILL.
// - seeder: dug or watered ground without a plant gets the first seed.
// The prediction is logged next to the result (stage 1: observe).
// farmfix B (2026-11-14, base-20261114e2 live run L8, evidence-live14e2/seg-l8.log t=2045-2047: a 2x2 CopperHoe aimed at
// a ripe RootPlant destroyed the two unripe plants beside it, the next run's press flattened 4 dug tiles):
// - a RootPlant (RootPlantCD: RootPlant, CoralRootPlant, GleamRootPlant) is no hoe target (PlacementHandlerDigging 151:
//   the hoe takes the dug ground under it), so it never makes HARVEST; its tile counts as its dug ground. It is
//   harvested by hitting it (its health, PlayerController.OnHarvest; AttackSystem / UpdateHealthFromBufferSystem drop
//   its loot): ByHit.
// - a hoe press whose predicted action harms (HoeHarm: DIG_UP over unripe plants or floor, FLATTEN) is not pressed; a
//   tile left out that way, or stopped by a harm, is not chosen again for a while (failure memory).
// farmflow C4 (2026-11-15, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-design-34.md 3.1-3.3 / 7절 C4; farmflow-c4-impl.md):
// - the cell kinds beyond NonGround: Rail (RL), a ground decoration (DC), a diggable object the hoe breaks (DO), an object
//   standing there (OB), an immune layer (IM), not seen (UK); a floor (FL) is NonGround that is no rail and no slime.
// - PredictHoe(c, wide): the two readings of an uncertain cell (a decoration on ground or dug ground, an object over it):
//   wide = it is a target, narrow = it is none. An immune start tile = no target at all; a DO = DIG_UP. PredictHoe(c) is
//   the wide reading, the old prediction (the same answer while the new kinds are not read).
// - Judge(purpose, area): may this press go — the act the purpose wants in both readings and none of the purpose's blocked
//   kinds (user 2026-11-15 Q2 (a): a harvest area with a rail, a floor, a diggable object or an unripe plant is made
//   smaller; a hoe area never holds a rail, a tile it may hoe is in the field and the selection's area, its new tiles are
//   no more than the request's left; water may go over the request, the seeder not: Q3), and the gain.
using System.Collections.Generic;
using Unity.Mathematics;

public static class AIFarmRange
{
    public struct Cell
    {
        public bool Dug, Watered, Ground, NonGround, Water, HasCrop, Ripe, Removable;
        public bool Slime;              // the top tile is ground slime (NonGround too: the hoe digs it up); farmrange 5 L7
        public bool RootPlant;          // the crop has RootPlantCD: no hoe target, hit to harvest (farmfix B)
        public int CropIndex, CropVersion, CropId;
        public int RemovableId;         // the object id of what water removes there (0 = none), for the warning line
        // farmflow C4 (design 3.1)
        public bool Rail;               // RL: the top tile is a rail (NonGround too: a hoe press over it is DIG_UP and takes the rail up, N7)
        public bool Decor;              // DC: a ground decoration (N11: its ground is no hoe target — unless the hoe's cast misses it)
        public bool DigObject;          // DO: a diggable object the hoe breaks (N12: no ground tile type, DIG_UP)
        public bool Object;             // OB: an object stands there (the ground under it is no target — or it is: two readings)
        public bool Immune;             // IM: an immune layer (a press starting there has no target at all, N13)
        public bool Unknown;            // UK: not seen or not read
        public bool Chrysalis;          // top tile is chrysalis (natural floor dug up by a hoe)
        public int FloorItemId;         // natural floor ObjectID (0 = none / not read)
    }
    // FL: a floor-like tile the hoe digs up (floor, rug, lit floor, loose flooring, chrysalis): NonGround, no rail, no slime
    public static bool Floor(Cell x) => x.NonGround && !x.Rail && !x.Slime;
    static bool Plant(Cell x) => x.HasCrop && !x.RootPlant;
    // an uncertain hoe cell (design 3.2): a decoration on ground / dug ground, an object over it (not a plant)
    static bool Uncertain(Cell x) => !Plant(x) && (x.Decor || x.Object) && (x.Ground || x.Dug || x.Watered);

    public enum Hoe { None, Harvest, DigUp, UnripeHarm, HoeGround, Flatten }
    public enum Can { None, Remove, Water, Fill }

    // the start tile for an aimed point and a size (to even at .5, as the game's RoundToInt3)
    public static int2 Start(float2 aim, int k)
    {
        float h = (math.max(1, k) - 1) / 2f;
        return new int2(Even(aim.x - h), Even(aim.y - h));
    }
    static int Even(float v) => (int)System.Math.Round((double)v, System.MidpointRounding.ToEven);
    // the aimed point that gives start s exactly (no rounding at .5)
    public static float2 AimFor(int2 s, int k) => (float2)s + (math.max(1, k) - 1) / 2f;
    public static bool Inside(int2 s, int k, int2 t) => t.x >= s.x && t.x < s.x + k && t.y >= s.y && t.y < s.y + k;
    // the tiles of the area, x-major (the order of the cell arrays)
    public static List<int2> Tiles(int2 s, int k)
    {
        var res = new List<int2>();
        for (int x = 0; x < k; x++) for (int y = 0; y < k; y++) res.Add(s + new int2(x, y));
        return res;
    }

    public static Hoe PredictHoe(Cell[] c) => PredictHoe(c, true);
    // farmflow C4 (design 3.2): wide = an uncertain cell is a target (the old prediction), narrow = it is none
    // (PlacementHandlerDigging 96-99 / 188-210: a decoration leaves its ground tile out; an object stops the tile). A press
    // starting on an immune tile has no target (69-72 checks the start for every cell); a diggable object is DIG_UP (149-158).
    public static Hoe PredictHoe(Cell[] c, bool wide)
    {
        if (c == null) return Hoe.None;
        if (c.Length > 0 && c[0].Immune) return Hoe.None;
        bool ripe = false, nonGround = false, unripe = false, ground = false, dug = false;
        foreach (var x in c)
        {
            bool crop = x.HasCrop && !x.RootPlant;   // farmfix B: a RootPlant is no hoe target (its dug ground is)
            if (crop && x.Ripe) ripe = true;
            if (crop && !x.Ripe) unripe = true;
            if (x.DigObject) nonGround = true;
            if (!wide && Uncertain(x)) continue;
            if (x.NonGround) nonGround = true;
            if (x.Ground) ground = true;
            if (x.Dug || x.Watered) dug = true;
        }
        if (ripe) return Hoe.Harvest;
        if (nonGround) return Hoe.DigUp;
        if (unripe) return Hoe.UnripeHarm;
        if (ground) return Hoe.HoeGround;
        if (dug) return Hoe.Flatten;
        return Hoe.None;
    }

    // farmfix B: what a hoe press would harm, by its one action (HoeSlot.Dig 103-160): DIG_UP (UnripeHarm too) destroys
    // every unripe plant of the area and digs up its floor tiles; FLATTEN undoes every dug tile of it (a RootPlant's tile
    // too). HARVEST and HOE harm nothing: the unripe plants and the dug tiles stay (user 2026-11-14: the hoe's harvest is
    // kept). Ground slime dug up only warns (farmrange 5 L7). null = safe; else the harm kinds as Result.BadKinds names
    // them; at (optional) gets the cells that would be harmed.
    // farmflow C4: either reading's harm (the wide one first: the old answer); a rail is "레일 떼어냄", a diggable object "물체 부숨"
    public static string HoeHarm(Cell[] c, List<int> at = null)
    {
        if (c == null) return null;
        var w = new List<int>();
        string h = HoeHarm(c, true, w);
        if (h == null) h = HoeHarm(c, false, w);
        if (h != null && at != null) at.AddRange(w);
        return h;
    }
    static string HoeHarm(Cell[] c, bool wide, List<int> at)
    {
        var a = PredictHoe(c, wide);
        bool flat = a == Hoe.Flatten, dig = a == Hoe.DigUp || a == Hoe.UnripeHarm;
        if (!flat && !dig) return null;
        at.Clear();
        bool floor = false, unripe = false, rail = false, obj = false;
        for (int i = 0; i < c.Length; i++)
        {
            var x = c[i]; bool hit = false;
            if (!wide && Uncertain(x)) continue;
            if (flat && (x.Dug || x.Watered)) hit = true;
            if (dig && x.NonGround && !x.Slime) { if (x.Rail) rail = true; else floor = true; hit = true; }
            if (dig && x.DigObject) { obj = true; hit = true; }
            if (dig && x.HasCrop && !x.RootPlant && !x.Ripe) { unripe = true; hit = true; }
            if (hit) at.Add(i);
        }
        if (flat) return "평평하게";
        var k = new List<string>();
        if (rail) k.Add("레일 떼어냄");
        if (floor) k.Add("바닥 캐냄");
        if (obj) k.Add("물체 부숨");
        if (unripe) k.Add("덜 자란 작물 사라짐");
        return k.Count == 0 ? null : string.Join("·", k);
    }

    // ---- farmflow C4: may a press of this purpose go over this area (design 3.3) ----
    public enum Purpose { None, Hoe, Harvest, Water, Fill, Seed }
    // the press's purpose by the act (a hit and planting by hand have no area: None)
    public static Purpose PurposeOf(string act, bool seeder) => act == "hoe" ? Purpose.Hoe : act == "harvest" ? Purpose.Harvest
        : act == "water" ? Purpose.Water : act == "fill" ? Purpose.Fill : act == "plant" && seeder ? Purpose.Seed : Purpose.None;
    public struct JudgeCtx
    {
        public int Left;                          // the request's tiles left (hoe, seeder: no more new than that); < 0 = no limit
        public bool HasWater;                     // water / fill: the can has water
        public System.Func<int2, bool> InArea;    // hoe, water, seeder: the selection's area (null = anywhere)
        public System.Func<int2, bool> PatchOk;   // seeder: the farm plan patch predicate for the target seed (null = anywhere)
        public IFarmField Field;                  // hoe: where a new plot may be (null = anywhere)
    }
    public struct Verdict
    {
        public bool Ok;
        public string Action;   // the act the press would do (a Hoe / Can name, "Seed"): the check before the press compares it
        public int Gain;        // the tiles it does (hoe: the narrow reading's new dug tiles)
        public string Why;      // why not (the log's words: "DigUp floor (-79,37)")
    }
    static string P(int2 t) => $"({t.x},{t.y})";
    static int First(Cell[] c, System.Func<Cell, bool> f) { for (int i = 0; i < c.Length; i++) if (f(c[i])) return i; return -1; }
    static Verdict No(string act, string why) => new Verdict { Action = act, Why = why };

    public static Verdict Judge(Purpose p, Cell[] c, int2 s, int k, JudgeCtx x)
    {
        if (c == null || k < 1 || c.Length != k * k) return No("", "the area not read");
        var tiles = Tiles(s, k);
        int u = First(c, y => y.Unknown);
        if (u >= 0) return No("", $"unknown {P(tiles[u])}");
        switch (p)
        {
            case Purpose.Hoe:
            {
                Hoe a = PredictHoe(c, false), b = PredictHoe(c, true);
                if (a != Hoe.HoeGround || b != Hoe.HoeGround) return No((a != Hoe.HoeGround ? a : b).ToString(), HoeWhy(a, b, Hoe.HoeGround, c, tiles));
                int gain = 0, most = 0;
                for (int i = 0; i < c.Length; i++)
                {
                    var y = c[i];
                    if (!y.Ground || Plant(y)) continue;   // a tile the press may hoe (the wide reading: an uncertain one too)
                    most++;
                    if (y.Immune) return No("HoeGround", $"immune {P(tiles[i])}");
                    if (y.Object) return No("HoeGround", $"object over ground {P(tiles[i])}");
                    if (x.InArea != null && !x.InArea(tiles[i])) return No("HoeGround", $"outside the area {P(tiles[i])}");
                    if (x.Field != null) { var f = x.Field.Of(tiles[i]); if (f.Kind == FieldKind.NotField) return No("HoeGround", $"not field {P(tiles[i])}: {f.Why}"); }
                    if (!y.Decor) gain++;
                }
                // the gain is the narrow reading's (sure) new tiles; the request's left is held against the wide one's (at most)
                if (gain < 1) return No("HoeGround", "no new tile for sure");
                if (x.Left >= 0 && most > x.Left) return No("HoeGround", $"{most} new > {x.Left} left");
                return new Verdict { Ok = true, Action = "HoeGround", Gain = gain };
            }
            case Purpose.Harvest:
            {
                Hoe a = PredictHoe(c, false), b = PredictHoe(c, true);
                if (a != Hoe.Harvest || b != Hoe.Harvest) return No((a != Hoe.Harvest ? a : b).ToString(), HoeWhy(a, b, Hoe.Harvest, c, tiles));
                int i;
                if ((i = First(c, y => y.Rail)) >= 0) return No("Harvest", $"rail {P(tiles[i])}");
                if ((i = First(c, Floor)) >= 0) return No("Harvest", $"floor {P(tiles[i])}");
                if ((i = First(c, y => y.DigObject)) >= 0) return No("Harvest", $"object {P(tiles[i])}");
                if ((i = First(c, y => Plant(y) && !y.Ripe)) >= 0) return No("Harvest", $"unripe {P(tiles[i])}");
                int gain = 0; foreach (var y in c) if (Plant(y) && y.Ripe) gain++;
                return new Verdict { Ok = true, Action = "Harvest", Gain = gain };
            }
            case Purpose.Water: case Purpose.Fill:
            {
                var w = PredictCan(c, x.HasWater);
                var want = p == Purpose.Water ? Can.Water : Can.Fill;
                if (w != want)
                {
                    int i = -1;
                    string why = w == Can.Remove && (i = First(c, y => y.Removable)) >= 0 ? $"Remove {P(tiles[i])}"
                        : w == Can.Water && (i = First(c, y => y.Dug && !y.Watered)) >= 0 ? $"Water dug ground {P(tiles[i])}"
                        : $"{w} (nothing to {(p == Purpose.Water ? "water" : "fill")})";
                    return No(w.ToString(), why);
                }
                // farmdefect 2 (base14g F4: an unbound life choice watered own plots outside the goal's rect; a can of size 2+
                // would do it even for a bound one): a water press over a dry dug tile outside the selection's area is refused,
                // so the size comes down to one that stays inside
                if (p == Purpose.Water && x.InArea != null)
                    for (int i = 0; i < c.Length; i++) if (c[i].Dug && !c[i].Watered && !x.InArea(tiles[i])) return No(w.ToString(), $"outside the area {P(tiles[i])}");
                int gain = 1;
                if (p == Purpose.Water) { gain = 0; foreach (var y in c) if (y.Dug && !y.Watered) gain++; }
                return new Verdict { Ok = true, Action = w.ToString(), Gain = gain };
            }
            case Purpose.Seed:
            {
                int gain = 0;
                for (int i = 0; i < c.Length; i++)
                {
                    var y = c[i];
                    if (!((y.Dug || y.Watered) && !y.HasCrop && !y.Decor)) continue;
                    if (x.InArea != null && !x.InArea(tiles[i])) return No("Seed", $"outside the area {P(tiles[i])}");
                    if (x.PatchOk != null && !x.PatchOk(tiles[i])) return No("Seed", $"outside the patch {P(tiles[i])}");
                    gain++;
                }
                if (gain < 1) return No("Seed", "no empty dug ground");
                if (x.Left >= 0 && gain > x.Left) return No("Seed", $"{gain} to sow > {x.Left} left");
                return new Verdict { Ok = true, Action = "Seed", Gain = gain };
            }
        }
        return No("", "no area for this act");
    }

    // Final pre-press gate for seeder runs: requires an exact tool range, unchanged first seed/variation, valid area/patch verdict, and enough seed stock for the full effective gain.
    public static bool SeederPrePressAllowed(
        bool rangeExact,
        bool hasFirstSeed,
        string expectedSeedKey,
        string actualSeedKey,
        int seedCount,
        Verdict verdict,
        out string why)
    {
        why = "";
        if (!rangeExact)
        {
            why = "씨앗 뿌리개 효과 범위를 정확히 읽지 못함";
            return false;
        }
        if (!hasFirstSeed)
        {
            why = "가방에 씨앗 뿌리개가 쓸 종자 없음";
            return false;
        }
        if (!string.Equals(expectedSeedKey, actualSeedKey, System.StringComparison.Ordinal))
        {
            why = $"핫바 교환 후 앞쪽 첫 종자 바뀜({expectedSeedKey}→{actualSeedKey})";
            return false;
        }
        if (!verdict.Ok)
        {
            why = "범위·패치 판정 불일치(" + verdict.Why + ")";
            return false;
        }
        int need = verdict.Gain > 1 ? verdict.Gain : 1;
        if (seedCount < need)
        {
            why = $"종자 수량 부족({seedCount} < 효과 {verdict.Gain}칸)";
            return false;
        }
        return true;
    }
    // the words of a hoe area whose act is not the wanted one: the act and its first cause, the reading when the two differ
    static string HoeWhy(Hoe narrow, Hoe wide, Hoe want, Cell[] c, List<int2> tiles)
    {
        bool inNarrow = narrow != want;
        Hoe a = inNarrow ? narrow : wide;
        string why = a.ToString();
        int i;
        switch (a)
        {
            case Hoe.DigUp:
                if ((i = First(c, y => y.Rail)) >= 0) why += $" rail {P(tiles[i])}";
                else if ((i = First(c, Floor)) >= 0) why += $" floor {P(tiles[i])}";
                else if ((i = First(c, y => y.DigObject)) >= 0) why += $" object {P(tiles[i])}";
                else if ((i = First(c, y => y.Slime)) >= 0) why += $" slime {P(tiles[i])}";
                break;
            case Hoe.UnripeHarm: if ((i = First(c, y => Plant(y) && !y.Ripe)) >= 0) why += $" unripe {P(tiles[i])}"; break;
            case Hoe.Harvest: if ((i = First(c, y => Plant(y) && y.Ripe)) >= 0) why += $" ripe {P(tiles[i])}"; break;
            case Hoe.Flatten: why += " (no ground to hoe)"; break;
            case Hoe.HoeGround: why += " (no ripe crop)"; break;
            case Hoe.None: why += c.Length > 0 && c[0].Immune ? $" (immune start {P(tiles[0])})" : " (no target)"; break;
        }
        if (narrow != wide && (i = First(c, Uncertain)) >= 0)
            why += $" if the {(c[i].Decor ? "decoration" : "object")} at {P(tiles[i])} is {(inNarrow ? "no target" : "a target")}";
        return why;
    }
    // farmflow C4 review M-1: an entity with DiggableCD the hoe takes as its tile's target and breaks (PlacementHandlerDigging
    // 149-158 for the hoe: no tile, not destructible, surface priority none or >= ground's, no RootPlantCD); plants and
    // seeds (PlantCD, GrowingCD) are the crop read's. The mod's query leaves out the first five in the query itself
    // (AIFarmCellRead.DigQueryNone): each of them alone makes this false (FF44)
    public static bool HoeTakesObject(bool tile, bool plant, bool growing, bool destructible, bool rootPlant, bool hasSurface, int surface, int groundSurface) =>
        !tile && !plant && !growing && !destructible && !rootPlant && (!hasSurface || surface >= groundSurface);
    // the cells of the area (s, k) inside a read square (s0, side), x-major as Tiles (null when it does not fit)
    public static Cell[] Slice(Cell[] box, int2 s0, int side, int2 s, int k)
    {
        if (box == null || box.Length != side * side) return null;
        var res = new Cell[k * k];
        for (int x = 0; x < k; x++) for (int y = 0; y < k; y++)
        {
            int bx = s.x + x - s0.x, by = s.y + y - s0.y;
            if (bx < 0 || by < 0 || bx >= side || by >= side) return null;
            res[x * k + y] = box[bx * side + by];
        }
        return res;
    }

    // farmfix B: a target the hoe cannot harvest (a RootPlant): harvested by hitting it instead
    public static bool ByHit(Cell target) => target.HasCrop && target.RootPlant;
    // farmflow C2 (farmfix-14e2-review.md N3): the harm of a hit, from the 3x3 around its target before / after: an unripe
    // plant gone on a neighbour. The target itself is the one the swing was for — its crop gone is its harvest, even when
    // the cell read did not see it ripe (no PlantCD for a moment, a seed just grown), so it never stops the run.
    public static List<int> HitHarm(Result r, List<int2> tiles, int2 target)
    {
        var res = new List<int>();
        if (r == null || tiles == null) return res;
        foreach (int i in r.UnripeGone) if (i < tiles.Count && !tiles[i].Equals(target)) res.Add(i);
        return res;
    }

    public static Can PredictCan(Cell[] c, bool hasWater)
    {
        bool removable = false, dryDug = false, water = false;
        foreach (var x in c)
        {
            if (x.Removable) removable = true;
            if (x.Dug && !x.Watered) dryDug = true;
            if (x.Water) water = true;
        }
        if (hasWater && removable) return Can.Remove;
        if (hasWater && dryDug) return Can.Water;
        if (water) return Can.Fill;
        return Can.None;
    }

    // dug or watered ground without a plant: a seeder's place
    public static int PredictSeed(Cell[] c)
    {
        int n = 0;
        foreach (var x in c) if ((x.Dug || x.Watered) && !x.HasCrop) n++;
        return n;
    }

    public sealed class Result
    {
        public readonly List<int> Dug = new List<int>(), Watered = new List<int>(), Planted = new List<int>(), Harvested = new List<int>();
        public readonly List<int> FloorRemoved = new List<int>(), Flattened = new List<int>(), UnripeGone = new List<int>(), WaterRemoved = new List<int>(), SlimeGone = new List<int>();
        public readonly List<int> WaterRemovedIds = new List<int>();   // the object ids, with WaterRemoved
        // farmrange 5 (HEAD, review L3·L7): something removed by water and ground slime gone only warn (watched in play)
        public bool Bad => FloorRemoved.Count + Flattened.Count + UnripeGone.Count > 0;
        public bool Warn => WaterRemoved.Count + SlimeGone.Count > 0;
        public bool Any => Dug.Count + Watered.Count + Planted.Count + Harvested.Count > 0 || Bad || Warn;
        // the kinds of harm, without tiles (the stop reason stays the same for the same harm: review L5)
        public string BadKinds() => string.Join("·", new List<string> { FloorRemoved.Count > 0 ? "바닥 캐냄" : null, Flattened.Count > 0 ? "평평하게" : null, UnripeGone.Count > 0 ? "덜 자란 작물 사라짐" : null }.FindAll(x => x != null));
    }

    // what changed between two reads of the same area (index-aligned cells)
    public static Result Diff(Cell[] before, Cell[] after)
    {
        var r = new Result();
        if (before == null || after == null) return r;
        int n = math.min(before.Length, after.Length);
        for (int i = 0; i < n; i++)
        {
            var b = before[i]; var a = after[i];
            bool sameCrop = a.HasCrop && a.CropIndex == b.CropIndex && a.CropVersion == b.CropVersion;
            if (!b.Dug && a.Dug) r.Dug.Add(i);
            if (b.Dug && !a.Dug) r.Flattened.Add(i);
            if (!b.Watered && a.Watered) r.Watered.Add(i);
            if (!b.HasCrop && a.HasCrop) r.Planted.Add(i);
            if (b.HasCrop && b.Ripe && !sameCrop) r.Harvested.Add(i);
            if (b.HasCrop && !b.Ripe && !a.HasCrop) r.UnripeGone.Add(i);   // a crop that grew into the next object keeps a crop on the tile
            if (b.NonGround && !a.NonGround) { if (b.Slime) r.SlimeGone.Add(i); else r.FloorRemoved.Add(i); }
            if (b.Removable && !a.Removable) { r.WaterRemoved.Add(i); r.WaterRemovedIds.Add(b.RemovableId); }
        }
        return r;
    }

    // Whether the press did its work (then every change of that kind in its area is its own: the game handles the whole
    // area in one call). hoe (also the hoe's harvest): dug or harvested; water: watered; seeder: planted; else nothing.
    public static bool DidWork(Result r, string act, bool seeder)
    {
        if (r == null) return false;
        switch (act)
        {
            case "hoe": case "harvest": return r.Dug.Count + r.Harvested.Count > 0;
            case "water": return r.Watered.Count > 0;
            case "plant": return seeder && r.Planted.Count > 0;
        }
        return false;
    }

    // farmrange 5 (review L2): the changes a press of this act made, by the game's one action per press: a hoe press
    // either harvests (a ripe plant in the area: HARVEST, nothing dug) or digs (HOE); both are the hoe's work (HEAD). A
    // water can press waters, a seeder press plants. Other kinds in the area in the same window are not this press's.
    public static Result Taken(Result r, string act, bool seeder)
    {
        var t = new Result();
        if (r == null || !DidWork(r, act, seeder)) return t;
        switch (act)
        {
            case "hoe": case "harvest":
                if (r.Harvested.Count > 0) t.Harvested.AddRange(r.Harvested); else t.Dug.AddRange(r.Dug);
                break;
            case "water": t.Watered.AddRange(r.Watered); break;
            case "plant": t.Planted.AddRange(r.Planted); break;
        }
        return t;
    }

    public static string Text(Result r, List<int2> tiles)
    {
        string L(List<int> l) => l.Count == 0 ? "0" : l.Count + " [" + string.Join(" ", l.ConvertAll(i => i < tiles.Count ? $"({tiles[i].x},{tiles[i].y})" : "?")) + "]";
        string bad = !r.Bad ? "-" : string.Join(", ", new List<string> {
            r.FloorRemoved.Count > 0 ? "floor removed " + L(r.FloorRemoved) : null, r.Flattened.Count > 0 ? "flattened " + L(r.Flattened) : null,
            r.UnripeGone.Count > 0 ? "unripe plant gone " + L(r.UnripeGone) : null }.FindAll(x => x != null));
        string warn = !r.Warn ? "-" : string.Join(", ", new List<string> {
            r.WaterRemoved.Count > 0 ? "removed by water " + L(r.WaterRemoved) + " ids [" + string.Join(" ", r.WaterRemovedIds) + "]" : null,
            r.SlimeGone.Count > 0 ? "ground slime gone " + L(r.SlimeGone) : null }.FindAll(x => x != null));
        return $"dug {L(r.Dug)} harvested {L(r.Harvested)} watered {L(r.Watered)} planted {L(r.Planted)} | bad {bad} | warn {warn}";
    }

    // the tool's size: moved to Core AIToolSize.Size (farmflow C3)
}
