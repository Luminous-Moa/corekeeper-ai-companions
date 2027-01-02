// AIFillCross — water, pits and lava filled with a block on the way (crossfill, 2026-11-24 사용자 결정; work/2026-11/
// 2026-11-24-물건너기-설계/design.md). Unity-free (core-tests FC).
//
// Game rule (design 1절, decomp PlaceObjectSlot.GetTileTypeToPlace): a wall block placed on a tile with no ground / bridge layer
// puts the ground of its tileset there and the ground removes the tile's water / pit; on a tile with ground it stands as a wall.
// The planner (AITunnel PlanBatch.ReadFact) prices such a tile at FillCost when the bag holds an item for its kind and the tile
// is outside every base's range (read once a batch); the walk (TunnelSkill) places the item from the route tile before it.
// A bridge goes on water only (design 9절 HEAD 값). No caps: every tile as before.
using System;
using System.Collections.Generic;

public enum FillKind : byte { None = 0, Water = 1, Pit = 2, Lava = 3 }

/// <summary>A bag item that may fill a tile: a bridge (water only), or a wall block that makes ground (MakesGround) with the game's
/// placement flags for water / pit / lava. Id: the ObjectID as an int; N: the bag count.</summary>
public struct FillItem
{
    public int Id, N;
    public bool Bridge, OnWater, OnPit, OnLava;
    public FillItem(int id, int n, bool bridge, bool onWater, bool onPit, bool onLava) { Id = id; N = n; Bridge = bridge; OnWater = onWater; OnPit = onPit; OnLava = onLava; }
}

/// <summary>What one plan batch may fill (captured once with the batch, design 3-1): the bag's fill items and the base range test
/// (InBase, null: nowhere a base). The planner's cache keys only the three "can" answers, never the counts (3-1).</summary>
public sealed class FillCaps
{
    public readonly List<FillItem> Items = new List<FillItem>();
    public bool HasBagBoat, RidingBoat, HasUnrecoveredInWindow;
    public int RemainingSeaFillBudget = 3;
    public Func<int, int, bool> IsSeaWideWater, IsNonSeaWideWater, IsSeaWater, HasOwnBoatAt, AlreadyBridged;
    public Func<int, int, bool> InBase;
    // 검수 I3 (c): the cells this member failed to fill, as its failure memory holds them (FillFailed; null: none) — no fill tile, as a base's water
    public Func<int, int, bool> Banned;
    // Disabled fill kinds for this member; tiles of these kinds are skipped.
    public Func<FillKind, bool> KindOff;
    public int BanHash;
    public int Count(FillKind k) { int n = 0; foreach (var it in Items) if (AIFillCross.Usable(it, k)) n += it.N; return n; }
    public bool Can(FillKind k) => !(KindOff != null && KindOff(k)) && Count(k) > 0;
    public bool Any => Can(FillKind.Water) || Can(FillKind.Pit) || Can(FillKind.Lava);
    /// <summary>Every fill item of the bag (a block counted once whatever kinds it fills).</summary>
    public int Total { get { int n = 0; foreach (var it in Items) if (it.Bridge || it.OnWater || it.OnPit || it.OnLava) n += it.N; return n; } }
}

public static class AIFillCross
{
    // design 3-2 · X8 (crossfill2, 2026-11-25): one fill = 1 (the step) + 3. The TPC live run measured the place child (TUNNEL-FILL secs, 173 fills:
    // K1 69 · B′ 104): mean 0.46 s, median 0.4, p75 0.5~0.6, p90 0.7~0.9, max 1.3 — at WalkSpeed 5.7 tiles/s 2.6 tiles mean, 3.4 at p75; +3 covers the
    // mean with the walk's stop before the tile. Was 1 + 4 (a dirt wall's dig; ratio median 0.49 said it was twice the time)
    public const int FillCost = 1 + 3;
    // Maximum placement presses and duration for watching a fill PlaceSkill child.
    public const int PressesMax = 4;
    public const float PlaceSeconds = 40f;
    public const int LavaTileset = 3;   // the game's lava: a water layer of tileset 3 (AIPlaceSpot.IsLava, AIFarm.IsWater)

    /// <summary>The kind of a tile that is not walkable and holds no wall or big root, by its top layer: water (tileset 3: lava) or a pit.</summary>
    public static FillKind KindOf(bool topWater, int tileset, bool topPit) => topWater ? (tileset == LavaTileset ? FillKind.Lava : FillKind.Water) : topPit ? FillKind.Pit : FillKind.None;

    /// <summary>Order-independent hash of banned fill cells and disabled fill kinds.</summary>
    public static int ComputeBanHash(ICollection<(int x, int y)> cells, ICollection<FillKind> kinds)
    {
        unchecked
        {
            int cellSum = 0, cellXor = 0, cellCount = 0;
            if (cells != null)
            {
                cellCount = cells.Count;
                foreach (var c in cells)
                {
                    int h = (c.x * 73856093) ^ (c.y * 19349663);
                    cellSum += h;
                    cellXor ^= h;
                }
            }
            int kindMask = 0;
            if (kinds != null)
                foreach (var k in kinds)
                {
                    if (k == FillKind.Water) kindMask |= 1;
                    else if (k == FillKind.Pit) kindMask |= 2;
                    else if (k == FillKind.Lava) kindMask |= 4;
                }
            uint res = 2166136261u;
            res = (res ^ (uint)cellCount) * 16777619u;
            res = (res ^ (uint)cellSum) * 16777619u;
            res = (res ^ (uint)cellXor) * 16777619u;
            res = (res ^ (uint)kindMask) * 16777619u;
            return (int)res;
        }
    }

    /// <summary>May this item fill a tile of this kind (a bridge: water only)?</summary>
    public static bool Usable(FillItem it, FillKind k)
    {
        if (it.N <= 0) return false;
        switch (k)
        {
            case FillKind.Water: return it.Bridge || it.OnWater;
            case FillKind.Pit: return !it.Bridge && it.OnPit;
            case FillKind.Lava: return !it.Bridge && it.OnLava;
            default: return false;
        }
    }

    /// <summary>The planner's question (ReadFact): a tile of this kind at (x, y) is a fill tile — the bag can fill its kind and no base
    /// covers it. caps null (a batch with nothing): never.</summary>
    public static bool Fillable(FillCaps caps, FillKind k, int x, int y)
    {
        if (caps == null || k == FillKind.None || !caps.Can(k) || caps.InBase?.Invoke(x, y) == true || caps.Banned?.Invoke(x, y) == true) return false;
        if (k != FillKind.Water) return true;
        bool boat = caps.HasBagBoat || caps.RidingBoat;
        return caps.IsSeaWideWater?.Invoke(x, y) != true && (!boat || caps.IsNonSeaWideWater?.Invoke(x, y) != true);
    }

    /// <summary>The item to fill a tile of this kind with (design 3-4b): on water a bridge first (the most), else the fill block with the
    /// most in the bag. -1: none.</summary>
    public static int Pick(IList<FillItem> items, FillKind k)
    {
        int best = -1;
        if (items == null) return -1;
        for (int pass = 0; pass < 2 && best < 0; pass++)
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (!Usable(it, k) || (pass == 0) != (k == FillKind.Water && it.Bridge)) continue;
                if (best < 0 || it.N > items[best].N) best = i;
            }
        return best;
    }

    /// <summary>Design 3-3: are there items enough for nw water, np pit and nl lava tiles? An item fills one tile; a block may serve
    /// several kinds, so every set of kinds must have as many items able to fill one of them as its tiles (Hall's rule over three
    /// kinds). have: the items able to fill any kind asked.</summary>
    public static bool Enough(IList<FillItem> items, int nw, int np, int nl, out int have)
    {
        have = 0;
        var kinds = new[] { FillKind.Water, FillKind.Pit, FillKind.Lava };
        var need = new[] { Math.Max(0, nw), Math.Max(0, np), Math.Max(0, nl) };
        bool ok = true;
        for (int mask = 1; mask < 8; mask++)
        {
            int demand = 0, supply = 0;
            for (int k = 0; k < 3; k++) if ((mask & (1 << k)) != 0) demand += need[k];
            if (demand == 0) continue;
            if (items != null)
                foreach (var it in items)
                {
                    bool any = false;
                    for (int k = 0; k < 3; k++) if ((mask & (1 << k)) != 0 && Usable(it, kinds[k])) any = true;
                    if (any) supply += it.N;
                }
            if (supply < demand) ok = false;
        }
        int askMask = (need[0] > 0 ? 1 : 0) | (need[1] > 0 ? 2 : 0) | (need[2] > 0 ? 4 : 0);
        if (items != null)
            foreach (var it in items)
            {
                bool any = false;
                for (int k = 0; k < 3; k++) if ((askMask & (1 << k)) != 0 && Usable(it, kinds[k])) any = true;
                if (any) have += it.N;
            }
        return ok;
    }

    // ---- the words (design 5절). "" when nothing is filled: every sentence is as it is without fills.
    public const string Label = "메울 칸";
    public static string Word(FillKind k) => k == FillKind.Water ? "물" : k == FillKind.Pit ? "구덩이" : k == FillKind.Lava ? "용암" : "칸";
    public static string WordObj(FillKind k) => Word(k) + (k == FillKind.Pit ? "를" : "을");
    /// <summary>Joins the active fill kind names ("물", "구덩이", "용암") with middle dots, or returns "" when none are set.</summary>
    public static string FillKindsWord(bool hasWater, bool hasPit, bool hasLava)
    {
        var parts = new List<string>(3);
        if (hasWater) parts.Add("물");
        if (hasPit) parts.Add("구덩이");
        if (hasLava) parts.Add("용암");
        return string.Join("·", parts);
    }
    /// <summary>Returns FillKindsWord with the matching Korean object particle ("을"/"를"), or "" when none are set.</summary>
    public static string FillKindsWordObj(bool hasWater, bool hasPit, bool hasLava)
    {
        string w = FillKindsWord(hasWater, hasPit, hasLava);
        if (w == "") return "";
        return w + (hasPit && !hasLava ? "를" : "을");
    }
    /// <summary>"물 2칸·구덩이 1칸" (the kinds with a count; "" none).</summary>
    public static string KindsText(int nw, int np, int nl)
    {
        var parts = new List<string>();
        if (nw > 0) parts.Add($"물 {nw}칸");
        if (np > 0) parts.Add($"구덩이 {np}칸");
        if (nl > 0) parts.Add($"용암 {nl}칸");
        return string.Join("·", parts);
    }
    /// <summary>The option / far-target sentence's part (3-4a, 5절): " · 물 2칸 메우고 지나감(블록 2개 씀, 가방 K개)"; "" no fill tile.</summary>
    public static string CrossNote(int nw, int np, int nl, int bag)
    {
        int n = Math.Max(0, nw) + Math.Max(0, np) + Math.Max(0, nl);
        return n == 0 ? "" : $" · {KindsText(nw, np, nl)} 메우고 지나감(블록 {n}개 씀, 가방 {bag}개)";
    }
    /// <summary>The option sentence's part (3-4a): " 물 2칸 메우고 지나감(블록 2개 씀, 가방 30개)."; "" no fill tile.</summary>
    public static string CrossSentence(int nw, int np, int nl, int bag)
    {
        int n = Math.Max(0, nw) + Math.Max(0, np) + Math.Max(0, nl);
        return n == 0 ? "" : $" {KindsText(nw, np, nl)} 메우고 지나감(블록 {n}개 씀, 가방 {bag}개).";
    }
    /// <summary>The walk's progress part (3-4a): ", 메울 칸 n개"; "" none.</summary>
    public static string LeftNote(int n) => n <= 0 ? "" : $", {Label} {n}개";
    /// <summary>3-3: the blocks short — the way that fills (n tiles) was not taken; m: the tiles the way round is longer (-1 none).</summary>
    public static string RoundWords(int nw, int np, int nl, int longer, int need, int bag)
        => $"{KindsText(nw, np, nl)}을 메우면 {(longer > 0 ? $"{longer}칸 짧지만" : "갈 수 있지만")} 블록이 모자라 돌아감(메우려면 {need}개, 가방 {bag}개)";
    /// <summary>3-3: no way without filling and the blocks short — the fact for the reason.</summary>
    public static string ShortWords(int nw, int np, int nl, int need, int bag)
        => $"목표 쪽 {KindsText(nw, np, nl)} — 메우려면 블록 {need}개 필요, 가방 {bag}개";
    public static string ShortWordsShape(int nw, int np, int nl)
        => $"목표 쪽 {KindsTextShape(nw, np, nl)} — 메우려면 블록 #개 필요, 가방 #개";
    public static string KindsTextShape(int nw, int np, int nl)
    {
        var p = new List<string>(3);
        if (nw > 0) p.Add("물 #칸");
        if (np > 0) p.Add("구덩이 #칸");
        if (nl > 0) p.Add("용암 #칸");
        return p.Count == 0 ? "빈 칸" : string.Join("·", p);
    }
    /// <summary>Formats non-zero unfilled water, pit, and lava counts with their individual reasons.</summary>
    public static List<string> UnfilledParts(int nw, string waterWhy, int np, string pitWhy, int nl, string lavaWhy, bool prefixGoalSide)
    {
        var parts = new List<string>(3);
        string pfx = prefixGoalSide ? "목표 쪽 " : "";
        if (nw > 0) parts.Add($"{pfx}메우지 않은 물 {nw}칸{(string.IsNullOrEmpty(waterWhy) ? "" : $"({waterWhy})")}");
        if (np > 0) parts.Add($"{pfx}메우지 않은 구덩이 {np}칸{(string.IsNullOrEmpty(pitWhy) ? "" : $"({pitWhy})")}");
        if (nl > 0) parts.Add($"{pfx}메우지 않은 용암 {nl}칸{(string.IsNullOrEmpty(lavaWhy) ? "" : $"({lavaWhy})")}");
        return parts;
    }
    public static List<string> UnfilledPartsShape(int nw, string waterWhy, int np, string pitWhy, int nl, string lavaWhy, bool prefixGoalSide)
    {
        var parts = new List<string>(3);
        string pfx = prefixGoalSide ? "목표 쪽 " : "";
        if (nw > 0) parts.Add($"{pfx}메우지 않은 물 #칸{(string.IsNullOrEmpty(waterWhy) ? "" : $"({waterWhy})")}");
        if (np > 0) parts.Add($"{pfx}메우지 않은 구덩이 #칸{(string.IsNullOrEmpty(pitWhy) ? "" : $"({pitWhy})")}");
        if (nl > 0) parts.Add($"{pfx}메우지 않은 용암 #칸{(string.IsNullOrEmpty(lavaWhy) ? "" : $"({lavaWhy})")}");
        return parts;
    }
    /// <summary>5절: why a water / pit tile on the target's side was not a fill tile ("" it was one or it is no such tile).</summary>
    public static string WhyNot(FillCaps caps, FillKind k, bool inBase, bool banned = false, bool seaWide = false)
    {
        if (k == FillKind.Water && seaWide) return "잠긴 바다 넓은 물(3칸 초과 — 보트 필요)";
        if (k == FillKind.None) return "";
        if (caps != null && caps.KindOff != null && caps.KindOff(k))
            return k == FillKind.Pit
                ? "전에 구덩이를 메우지 못해 10분 동안 구덩이 메우기 안 함(구덩이는 다리가 아닌 블록으로만 메움)"
                : $"전에 {WordObj(k)} 메우지 못해 10분 동안 {Word(k)} 메우기 안 함";
        if (caps == null || !caps.Any) return "블록 없음";
        if (inBase) return $"기지 안 {Word(k)}";
        if (banned) return "전에 메우지 못한 칸";
        if (!caps.Can(k))
            return k == FillKind.Lava ? "용암 — 용암에 놓이는 블록 없음(다리는 물 전용)"
                : k == FillKind.Pit ? "구덩이에 놓이는 블록 없음(다리는 물 전용)"
                : "물에 놓이는 블록 없음";
        return "";
    }

    // ---- the place child (design 3-4b, M2): read right before each press, and its end
    public enum Press { Press, AlreadyFilled, GroundUnder, NotFillable }
    /// <summary>What the tile is right before a press: walkable with no wall (someone filled it, or my first press shows late) → done
    /// without a press; a water / pit top over a ground or bridge layer (a press there stands a wall) → refused; a wall → not fillable.</summary>
    public static Press Before(bool walkable, bool wall, bool groundOrBridge, bool fillTop)
    {
        if (wall) return Press.NotFillable;
        if (walkable) return Press.AlreadyFilled;
        if (!fillTop) return Press.NotFillable;
        return groundOrBridge ? Press.GroundUnder : Press.Press;
    }
    public static string PressWords(Press p) => p == Press.AlreadyFilled ? "이미 메워짐" : p == Press.GroundUnder ? "바닥 위 물(누르면 벽이 섬)" : p == Press.NotFillable ? "메울 칸이 아님" : "";
    /// <summary>The fill's success (M2): the tile walkable with no wall layer — never "a new layer of the item" (a filled tile takes ground).</summary>
    public static bool Filled(bool walkable, bool wall) => walkable && !wall;
    /// <summary>The walk's watch (M1, the widen seal's rule): the child cut after PressesMax presses (not in the middle of one) or
    /// PlaceSeconds; null: go on.</summary>
    public static string WatchCut(int presses, bool pressing, float elapsed)
        => presses >= PressesMax && !pressing ? $"{presses}번 눌러도 놓이지 않음(게임 거절)" : elapsed > PlaceSeconds ? $"{PlaceSeconds:0}초 안에 놓지 못함" : null;
    public static string WatchCutShape(int presses, bool pressing, float elapsed)
        => presses >= PressesMax && !pressing ? "#번 눌러도 놓이지 않음(게임 거절)" : elapsed > PlaceSeconds ? "#초 안에 놓지 못함" : null;

    /// <summary>TUNNEL-FILL (3-2): one filled (or failed) tile — the item, the kind, the seconds, the time as walking tiles and against
    /// the estimate (ratio = walkTiles / FillCost), the layers after.</summary>
    public static string Line(string key, int x, int y, FillKind k, string item, float secs, float walkSpeed, string result, string layers)
    {
        double walk = secs * walkSpeed;
        return $"TUNNEL-FILL trip={key} at=({x},{y}) kind={k.ToString().ToLowerInvariant()} item={item} secs={secs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} walkTiles={walk.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} cost={FillCost} ratio={(walk / FillCost).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)} result={result} layers={layers}";
    }

    // ---- 검수 I3 (HEAD 결정, 2026-11-24 code-review.md)
    /// <summary>(가) after the bag shows the block gone, the tile has this long to become walkable — else the fill failed at once (lava left
    /// [추정 S1], the game took the block elsewhere). 2.5 s: the game puts the ground in the same server tick as it takes the block (decomp
    /// PlaceObjectSlot: AddTile and ConsumeEntityAt together), so both show within a frame or two; the bag change itself is seen up to a press
    /// cycle (0.8 s) late — 2.5 s is three press cycles of margin, well under the old 40 s watch that cost a block and 40 s a tile.</summary>
    public const float SettleSeconds = 2.5f;
    public static bool SettleFailed(float lessFor, bool filled) => !filled && lessFor > SettleSeconds;
    /// <summary>(나) the failures of one walk by kind: the second of a kind turns that kind off for the walk (planned again with it closed;
    /// no way then: the fact).</summary>
    public sealed class KindFails
    {
        readonly int[] _n = new int[4];
        public bool Off(FillKind k) => k != FillKind.None && _n[(int)k] >= 2;
        public bool AnyOff => _n[1] >= 2 || _n[2] >= 2 || _n[3] >= 2;
        /// <summary>Counts a failure of kind k; true when this one turns it off.</summary>
        public bool Fail(FillKind k) { if (k == FillKind.None) return false; _n[(int)k]++; return _n[(int)k] == 2; }
    }
    public static string KindOffWords(FillKind k, int x, int y, string why) => $"{WordObj(k)} 이 걸음에서 두 번 메우지 못해 {Word(k)} 메우기를 그만둠(마지막 ({x},{y}): {why})";
    public static string KindOffShape(FillKind k, string whyShape) => $"{WordObj(k)} 이 걸음에서 두 번 메우지 못해 {Word(k)} 메우기를 그만둠(마지막 (#,#): {whyShape})";

    /// <summary>3-4b: the cells this walk failed to fill (the walk's ban: planned again round them); a second failure of the same cell
    /// stops the walk.</summary>
    public sealed class Ban
    {
        readonly Dictionary<(int x, int y), int> _fails = new Dictionary<(int x, int y), int>();
        public int Count => _fails.Count;
        public bool Has(int x, int y) => _fails.ContainsKey((x, y));
        /// <summary>Counts a failure; true when this cell failed before (the walk stops).</summary>
        public bool Fail(int x, int y) { _fails.TryGetValue((x, y), out int n); _fails[(x, y)] = n + 1; return n >= 1; }
    }

    // Deduplicated per-tile target-side water/pit/lava/over-ground tally used by FrontClassify.
    public sealed class FrontFillTally
    {
        private readonly HashSet<(int x, int y)> _seen = new HashSet<(int x, int y)>();
        public readonly HashSet<(int x, int y)> OverGround = new HashSet<(int x, int y)>();
        public int WaterN, PitN, LavaN;
        public bool SeaWide { get; private set; }
        public Dictionary<string, int> WaterWhy, PitWhy, LavaWhy;

        public void Reset()
        {
            _seen.Clear();
            OverGround.Clear();
            WaterN = 0; PitN = 0; LavaN = 0;
            SeaWide = false;
            WaterWhy = null; PitWhy = null; LavaWhy = null;
        }

        public void Note(int x, int y, FillKind k, bool waterOverGround, bool toward, FillCaps caps)
        {
            if (!toward) return;
            if (waterOverGround) { OverGround.Add((x, y)); return; }
            if (caps == null || k == FillKind.None) return;
            if (!_seen.Add((x, y))) return;
            if (k == FillKind.Water) WaterN++;
            else if (k == FillKind.Pit) PitN++;
            else if (k == FillKind.Lava) LavaN++;
            bool inBase = caps.InBase?.Invoke(x, y) == true, banned = caps.Banned?.Invoke(x, y) == true;
            bool wide = k == FillKind.Water && !inBase && !banned && caps.IsSeaWideWater?.Invoke(x, y) == true;
            SeaWide |= wide;
            string why = WhyNot(caps, k, inBase, banned, seaWide: wide);
            if (why == "") return;
            var map = k == FillKind.Water ? (WaterWhy ?? (WaterWhy = new Dictionary<string, int>()))
                : k == FillKind.Pit ? (PitWhy ?? (PitWhy = new Dictionary<string, int>()))
                : (LavaWhy ?? (LavaWhy = new Dictionary<string, int>()));
            map.TryGetValue(why, out int n); map[why] = n + 1;
        }

        public static string TopWhy(Dictionary<string, int> map)
        {
            string top = ""; int tn = 0;
            if (map != null)
                foreach (var kv in map)
                    if (kv.Value > tn || (kv.Value == tn && string.CompareOrdinal(kv.Key, top) < 0)) { top = kv.Key; tn = kv.Value; }
            return top;
        }
    }
}
