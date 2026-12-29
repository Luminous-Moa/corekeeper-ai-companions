// AIFarmPlanFacts — 기지 설계 ①단계 B10 (설계 2026-11-15-기지설계-1단계 design.md 4.2 · 5.2 · 5.4 사실 1·1′·4 · 설계 1·2, 9장 B10 줄):
// the farm_plan's facts and its ground fit — the rules only, the game reads the tables and tiles (AIBasePlan.cs FarmRead, the game
// thread). Unity-free: core-tests FARMPLAN.
//   Grows        a seed → the hoeable tilesets it grows on (5.4 사실 1′, HEAD 고침 3 H2): for each hoeable tileset its tilled ground
//                items (dugUpGround · wateredGround of that tileset) — the seed's refuse list (1757427560) has the item → no; the
//                seed's own list (-789473209) has the item → yes; else the item's own list (-789473209) has the seed → yes.
//                seedable tilesets are not looked at (사실 5). A table not known (no hoeable list or no item read): nothing.
//   the zone     the farm zones' tiles as the game read them: '.' untilled hoeable ground, ',' ground the hoe cannot till, 'd' tilled
//                and empty, 'p' a crop; the ground's tileset; next to water or lava (사실 14: a pit there fills with water)
//   Ok           per seed for the fact line: tiles of its ground (. d p)
//   blocks       each tileset's ground blocks by item and place (BlockParts: base chests, joined members' bags, the host's bag);
//                SumBlocks: the usable ones (chests + members' bags, Ground…Block and Wall…Block together) and the host's apart. The
//                crops' tiles and the fix tiles are AIFarmBeds'
//   MoreBlocks   F6: a crop cut for blocks whose blocks to spare now reach min(its short, MoreBlocksMin)
//   PlanLines    the farm plan as the base_plan's fact lines (BasePlanInput.FarmLines: the total and the grounds per crop)
//   Report       the farm plan in one line (the upper report's farm.plan, '/ai base 설계'), drawn from FarmPlanLine: the values
//                that line shows, copied when taken
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>The game's ground tables (5.4 사실 1′ · 4), read once a world on the game thread.</summary>
/// <summary>Why a crop's tiles were cut, as the farm plan's line tells it: its ground blocks short, no ground to till, or too few
/// tiles to plant. None when not cut.</summary>
public enum FarmCropCut { None = 0, NoBlocks = 1, NoGround = 2, NoRoom = 3 }

/// <summary>One crop as the farm plan's line shows it: the seed, its tiles, and when cut the tiles cut and the cause.</summary>
public sealed class FarmCropLine
{
    public string Seed { get; }
    public int Tiles { get; }
    public int Short { get; }        // 0: not cut
    public FarmCropCut Cut { get; }  // None when Short is 0

    public FarmCropLine(string seed, int tiles, int shortBy, FarmCropCut cut)
    {
        Seed = seed ?? "";
        Tiles = tiles;
        Short = Math.Max(0, shortBy);
        Cut = Short > 0 ? cut : FarmCropCut.None;
    }

    public static FarmCropLine Of(BasePlanCrop c) =>
        new FarmCropLine(c.Seed, c.Tiles, c.Short, c.Short <= 0 ? FarmCropCut.None : c.Blocks >= 0 ? FarmCropCut.NoBlocks : c.Ground.Count == 0 ? FarmCropCut.NoGround : FarmCropCut.NoRoom);

    public bool SameAs(FarmCropLine o) => o != null && Seed == o.Seed && Tiles == o.Tiles && Short == o.Short && Cut == o.Cut;
}

/// <summary>The values of the farm plan's one line, copied from the plan when taken: the total, the crops in order and the seeds
/// left in chests in order. Later changes to the plan do not reach it.</summary>
public sealed class FarmPlanLine
{
    public int Total { get; }
    public IReadOnlyList<FarmCropLine> Crops { get; }
    public IReadOnlyList<string> KeepSeeds { get; }

    public FarmPlanLine(int total, IReadOnlyList<FarmCropLine> crops, IReadOnlyList<string> keepSeeds)
    {
        Total = total;
        Crops = EventLists.Of(crops, null);
        KeepSeeds = EventLists.Strings(keepSeeds);
    }

    /// <summary>null with no plan.</summary>
    public static FarmPlanLine Of(BasePlanFarm f)
    {
        if (f == null) return null;
        var crops = new List<FarmCropLine>(f.Crops.Count);
        foreach (var c in f.Crops) crops.Add(FarmCropLine.Of(c));
        return new FarmPlanLine(f.Total, crops, f.KeepSeeds);
    }

    /// <summary>Both plans there and every value their lines show the same.</summary>
    public static bool Same(FarmPlanLine a, FarmPlanLine b)
    {
        if (a == null || b == null || a.Total != b.Total || a.Crops.Count != b.Crops.Count || a.KeepSeeds.Count != b.KeepSeeds.Count) return false;
        for (int i = 0; i < a.Crops.Count; i++) if (!a.Crops[i].SameAs(b.Crops[i])) return false;
        for (int i = 0; i < a.KeepSeeds.Count; i++) if (a.KeepSeeds[i] != b.KeepSeeds[i]) return false;
        return true;
    }
}

public sealed class FarmGroundTable
{
    public readonly List<string> Hoeable = new List<string>();                                                       // hoeable tilesets (the game's order)
    public readonly Dictionary<string, List<string>> Items = new Dictionary<string, List<string>>(StringComparer.Ordinal);       // tileset → its dugUpGround · wateredGround items
    public readonly Dictionary<string, List<string>> ItemAllows = new Dictionary<string, List<string>>(StringComparer.Ordinal);  // a ground item → its own -789473209 list
    public readonly Dictionary<string, string> Blocks = new Dictionary<string, string>(StringComparer.Ordinal);                  // tileset → its ground block item (TileType.ground)
    public readonly Dictionary<string, string> WallBlocks = new Dictionary<string, string>(StringComparer.Ordinal);              // tileset → its wall block item (TileType.wall)
    public bool Failed;        // review-b10 확인 3: a list of the table could not be read — the table is not known (not 'no list')
    public bool Known => !Failed && Hoeable.Count > 0 && Items.Count > 0;
}

/// <summary>One farm zone tile as the game read it.</summary>
public struct FarmZoneTile
{
    public int X, Y;
    public char Code;          // '.' untilled hoeable · ',' the hoe cannot till · 'd' tilled, empty · 'p' a crop
    public string Ground;      // the ground's tileset ("" not known)
    public string CropSeed;    // planted crop's seed name when Code == 'p' ("" not known)
    public bool NearWater;     // water or lava 4-next to it
    public bool NoDig;         // review-b10 좋음 5 (5.4 사실 7): ground the shovel cannot dig (Obsidian · ExcavationBorder · nonDiggableGroundTilesets)
    public bool NearRail;      // 기지 설계 3판 4.1 C4b: within 2 of rail or laid floor — the hoe would dig them out, the script does not till it (no room)
    public bool SprinklerCenter; // 5x5 sprinkler module center tile reserved for Sprinkler (not tilled/planted)
}

/// <summary>One block item of a tileset: how many in the main base's chests, the joined members' bags and the host's bag.</summary>
public struct FarmBlockPart
{
    public string Tileset, Item;
    public bool Ground;      // a Ground…Block (else a Wall…Block)
    public int Chest, Bag, Host;
}

/// <summary>What the fit of the crops' grounds reads (made at the farm_plan read).</summary>
public sealed class FarmFit
{
    public bool Known;                                                                                                  // the ground table read (Grows answered)
    public readonly Dictionary<string, List<string>> SeedGrounds = new Dictionary<string, List<string>>(StringComparer.Ordinal); // seed → tilesets it grows on
    public readonly Dictionary<string, List<string>> SeedItems = new Dictionary<string, List<string>>(StringComparer.Ordinal);   // seed → those tilesets' tilled ground items (the record's ground)
    public readonly List<FarmZoneTile> Zone = new List<FarmZoneTile>();
    public readonly HashSet<string> Region = new HashSet<string>(StringComparer.Ordinal);                               // ground tilesets around the farm zones
    public readonly Dictionary<string, int> Blocks = new Dictionary<string, int>(StringComparer.Ordinal);               // tileset → its usable blocks (base chests + members' bags)
    public readonly Dictionary<string, int> HostBlocks = new Dictionary<string, int>(StringComparer.Ordinal);           // tileset → its blocks in the host's bag (words only)
    public readonly Dictionary<string, string> BlockItems = new Dictionary<string, string>(StringComparer.Ordinal);     // tileset → its block item for the words (the wall block, else the ground block)
    public readonly List<FarmBlockPart> BlockParts = new List<FarmBlockPart>();                                          // the blocks by item and place (the prompt's block line)
    public bool GroundOn = true, DigOn = true;
    // review-b10 확인 3 · 좋음 9: what could not be read is 'not known', not 'none' — a seed whose lists were not read (its crop as
    // answered, no fact numbers); the zone not read whole (a tile not loaded, no tile read: Known false too, the room '모름')
    public readonly HashSet<string> SeedUnknown = new HashSet<string>(StringComparer.Ordinal);
    public bool ZoneKnown = true;
    public List<string> Grounds(string seed) => seed != null && SeedGrounds.TryGetValue(seed, out var l) ? l : new List<string>();
    public bool Unknown(string seed) => SeedUnknown.Contains(seed ?? "");
}

/// <summary>One crop after the fit: its tiles (cut or not), its ground items, what was cut and the blocks counted then.</summary>
public sealed class FarmFitCrop
{
    public string Seed = "", Why = "";
    public int Tiles, Short, Blocks = -1;
    public readonly List<string> Ground = new List<string>();
    public string Warning = "";
    public string Need = "";   // cut for blocks: "WallStoneBlock 2개 더 있으면 CarrockSeed 2칸(호스트 가방에 5)" (AIFarmBeds.NeedText at the judgement)
    // the zone tiles this crop took in the fit (its bed tiles, the fix tiles among them, then the free tiles of its ground) — the
    // record's patch of the crop; none when the fit is not known
    public readonly List<(int x, int y)> Taken = new List<(int x, int y)>();
}

public static class AIFarmPlanFacts
{
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>The hoeable tilesets seed grows on (5.4 사실 1′: refuse list → the seed's list → the ground item's list).</summary>
    public static List<string> Grows(string seed, IList<string> refuse, IList<string> allow, FarmGroundTable t)
    {
        var l = new List<string>();
        if (string.IsNullOrEmpty(seed) || t == null || !t.Known) return l;
        foreach (var ts in t.Hoeable)
        {
            if (!t.Items.TryGetValue(ts, out var items)) continue;
            foreach (var item in items)
            {
                if (string.IsNullOrEmpty(item) || refuse != null && refuse.Contains(item)) continue;
                bool yes = allow != null && allow.Contains(item) || t.ItemAllows.TryGetValue(item, out var back) && back != null && back.Contains(seed);
                if (yes) { l.Add(ts); break; }
            }
        }
        return l;
    }

    /// <summary>The tilled ground items of these tilesets (the record's crop ground, 2.2).</summary>
    public static List<string> ItemsOf(IList<string> tilesets, FarmGroundTable t)
    {
        var l = new List<string>();
        if (tilesets == null || t == null) return l;
        foreach (var ts in tilesets) if (t.Items.TryGetValue(ts, out var items)) foreach (var i in items) if (!string.IsNullOrEmpty(i) && !l.Contains(i)) l.Add(i);
        return l;
    }

    static bool Usable(char c) => c == '.' || c == 'd' || c == 'p';
    /// <summary>
    /// review-b10 확인 3: every seed's ground came back empty — the lists were misread, not 'nothing grows': all are 'not known' (their
    /// crops as answered). Returns true when it marked them.
    /// </summary>
    public static bool Settle(FarmFit fit)
    {
        if (fit == null || !fit.Known || fit.SeedGrounds.Count == 0) return false;
        foreach (var kv in fit.SeedGrounds) if (kv.Value != null && kv.Value.Count > 0) return false;
        foreach (var s in fit.SeedGrounds.Keys) fit.SeedUnknown.Add(s);
        return true;
    }

    /// <summary>The farm zones' room for the fact line: tiles a crop can go on now ('.', 'd', 'p'). -1: no farm zone; -2: the zone not read (모름, 좋음 9).</summary>
    public static int Room(FarmFit fit, bool hasZone)
    {
        if (!hasZone || fit == null) return -1;
        if (!fit.ZoneKnown) return -2;
        int n = 0;
        foreach (var t in fit.Zone) if (Usable(t.Code) && !t.NearRail && !t.SprinklerCenter) n++;   // 3판 C4b: a tile the script does not till is no room
        return n;
    }

    /// <summary>The zone tiles of seed's ground ('.', 'd', 'p'). -1: not known.</summary>
    public static int Ok(FarmFit fit, string seed)
    {
        if (fit == null || !fit.Known || !fit.ZoneKnown || fit.Unknown(seed)) return -1;
        var g = fit.Grounds(seed);
        int n = 0;
        foreach (var t in fit.Zone) if (Usable(t.Code) && !t.NearRail && !t.SprinklerCenter && g.Contains(t.Ground)) n++;
        return n;
    }

    /// <summary>"일군 Dirt·일군 Turf" (5.2's ground part) — "" with none.</summary>
    public static string GroundsText(IList<string> tilesets) => tilesets == null || tilesets.Count == 0 ? "" : string.Join("·", ConvertAll(tilesets, ts => "일군 " + ts));

    static List<string> ConvertAll(IList<string> l, Func<string, string> f) { var r = new List<string>(); foreach (var s in l) r.Add(f(s)); return r; }

    /// <summary>The seed's fact-line ground parts filled from the fit (Grounds · GroundOk · Fixable); nothing when not known.</summary>
    public static void Fill(FarmSeedFact s, FarmFit fit)
    {
        if (s == null || fit == null || !fit.Known || fit.Unknown(s.Seed)) return;
        var g = fit.Grounds(s.Seed);
        s.Grounds = g.Count > 0 ? GroundsText(g) : "괭이로 일굴 수 있는 바닥 없음";
        s.GroundOk = Ok(fit, s.Seed);
        s.Fixable = FixableText(fit, s.Seed);
    }

    /// <summary>The seed line's ground fix words: with the ground fix on, each ground of the seed with usable blocks — "WallStoneBlock 6"
    /// (the item the words name and the count; several joined with ·) when the zone has a tile of another ground the fix could change
    /// ('.', 'd' or ',', not by rail, water or undiggable ground); "" none or off. Words only: the beds and the check are AIFarmBeds'.</summary>
    public static string FixableText(FarmFit fit, string seed)
    {
        if (fit == null || !fit.GroundOn) return "";
        var g = fit.Grounds(seed);
        if (!fit.Zone.Exists(z => (z.Code == '.' || z.Code == 'd' || z.Code == ',') && !z.NearRail && !z.NearWater && !z.NoDig
                                  && !string.IsNullOrEmpty(z.Ground) && !g.Contains(z.Ground))) return "";   // no tile of another ground to change
        var l = new List<string>();
        foreach (var ts in g)
            if (fit.Blocks.TryGetValue(ts, out int n) && n > 0) l.Add($"{(fit.BlockItems.TryGetValue(ts, out var item) && !string.IsNullOrEmpty(item) ? item : ts + " 블록")} {I(n)}");
        return string.Join("·", l);
    }

    /// <summary>The fit's block counts from its BlockParts: Blocks the usable ones (chests + members' bags), HostBlocks the host's bag,
    /// BlockItems the item the words name (the wall block, else the ground block).</summary>
    public static void SumBlocks(FarmFit fit)
    {
        if (fit == null) return;
        fit.Blocks.Clear(); fit.HostBlocks.Clear(); fit.BlockItems.Clear();
        foreach (var p in fit.BlockParts)
        {
            if (string.IsNullOrEmpty(p.Tileset)) continue;
            fit.Blocks[p.Tileset] = (fit.Blocks.TryGetValue(p.Tileset, out int n) ? n : 0) + Math.Max(0, p.Chest) + Math.Max(0, p.Bag);
            fit.HostBlocks[p.Tileset] = (fit.HostBlocks.TryGetValue(p.Tileset, out int h) ? h : 0) + Math.Max(0, p.Host);
            if (!string.IsNullOrEmpty(p.Item) && (!p.Ground || !fit.BlockItems.ContainsKey(p.Tileset))) fit.BlockItems[p.Tileset] = p.Item;
        }
    }

    /// <summary>B11: tiles as the record's runs (y, x0, x1) — rows by y (high first, the zone's order), x runs joined.</summary>
    public static List<(int y, int x0, int x1)> Runs(IEnumerable<(int x, int y)> tiles)
    {
        var l = new List<(int x, int y)>();
        if (tiles != null) l.AddRange(tiles);
        l.Sort((a, b) => a.y != b.y ? b.y.CompareTo(a.y) : a.x.CompareTo(b.x));
        var res = new List<(int y, int x0, int x1)>();
        foreach (var t in l)
        {
            if (res.Count > 0 && res[res.Count - 1].y == t.y && t.x <= res[res.Count - 1].x1) continue;   // the same tile twice
            if (res.Count > 0 && res[res.Count - 1].y == t.y && res[res.Count - 1].x1 + 1 == t.x) { var r = res[res.Count - 1]; res[res.Count - 1] = (r.y, r.x0, t.x); continue; }
            res.Add((t.y, t.x, t.x));
        }
        return res;
    }

    /// <summary>The farm plan as the base_plan's fact lines (FarmLines): the total and each crop's tiles and ground.</summary>
    public static List<string> PlanLines(BasePlanFarm f)
    {
        var l = new List<string>();
        if (f == null || f.Crops.Count == 0) return l;
        var parts = new List<string>();
        foreach (var c in f.Crops)
        {
            if (c.Tiles <= 0) continue;
            parts.Add($"{c.Seed} {I(c.Tiles)}칸" + (c.Ground.Count > 0 ? $"(심는 바닥 {string.Join("·", c.Ground)})" : ""));
        }
        l.Add($"밭 계획 합계 {I(f.Total)}칸: " + (parts.Count > 0 ? string.Join(", ", parts) : "없음"));
        if (f.Expand != null && f.Expand.NeedTiles > 0)
        {
            var ep = new List<string> { $"총 {I(f.Expand.NeedTiles)}칸 필요" };
            if (f.Expand.PreferGrounds.Count > 0) ep.Add($"선호 바닥: [{string.Join(", ", f.Expand.PreferGrounds)}]");
            if (!string.IsNullOrEmpty(f.Expand.Why)) ep.Add($"이유: {f.Expand.Why}");
            l.Add("확장 요청: " + string.Join(", ", ep));
        }
        return l;
    }

    /// <summary>The farm plan in one line (the report, the host summary) — "" with none.</summary>
    public static string Report(BasePlanFarm f) => Report(FarmPlanLine.Of(f), null);

    public static string Report(BasePlanFarm f, Func<string, bool> isRootSpread) => Report(FarmPlanLine.Of(f), isRootSpread);

    public static string Report(FarmPlanLine f) => Report(f, null);

    public static string Report(FarmPlanLine f, Func<string, bool> isRootSpread)
    {
        if (f == null) return "";
        var sb = new StringBuilder();
        sb.Append("밭 계획 ").Append(I(f.Total)).Append("칸: ");
        var parts = new List<string>();
        foreach (var c in f.Crops)
            parts.Add(c.Short <= 0 ? $"{c.Seed} {I(c.Tiles)}칸"
                : $"{c.Seed} {I(c.Tiles)}칸({CutWords(c.Cut)} {I(c.Short)}칸 줄임)");   // 꼭 1: the words by why it was cut
        sb.Append(parts.Count > 0 ? string.Join(", ", parts) : "없음");
        if (f.KeepSeeds.Count > 0)
        {
            var keeps = new List<string>(f.KeepSeeds.Count);
            for (int i = 0; i < f.KeepSeeds.Count; i++)
            {
                string ks = f.KeepSeeds[i];
                keeps.Add(isRootSpread != null && isRootSpread(ks) ? ks + "(큰 뿌리 번식)" : ks);
            }
            sb.Append(" · 상자에 남길 씨앗 ").Append(string.Join(", ", keeps));
        }
        return sb.ToString();
    }

    static string CutWords(FarmCropCut cut) => cut == FarmCropCut.NoBlocks ? "바닥 블록이 없어" : cut == FarmCropCut.NoGround ? "일굴 바닥이 없어" : "심을 칸이 모자라";

    /// <summary>
    /// 4.2 F2: the seed kinds the members have now that the plan does not know — not in crops, keep_seeds, nor the kinds the plan's
    /// judge saw (Seen: an answer that leaves a seed out of both lists does not call again for it).
    /// </summary>
    public static List<string> NewSeeds(BasePlanFarm f, IEnumerable<string> seeds)
    {
        var l = new List<string>();
        if (f == null || seeds == null) return l;
        foreach (var s in seeds)
        {
            if (string.IsNullOrEmpty(s) || l.Contains(s) || f.KeepSeeds.Contains(s) || f.Seen.Contains(s)) continue;
            if (f.Crops.Exists(c => c.Seed == s)) continue;
            l.Add(s);
        }
        return l;
    }

    public const int MoreBlocksMin = 5;
    /// <summary>The blocks a crop cut for blocks waits for before F6 calls: min(its short, MoreBlocksMin).</summary>
    public static int BlocksWanted(BasePlanCrop c) => c == null ? int.MaxValue : Math.Max(1, Math.Min(c.Short, MoreBlocksMin));

    /// <summary>4.2 F6: the crops cut for blocks whose blocks to spare now (blocksNow: AIFarmBeds.Spare of their grounds) reach BlocksWanted.</summary>
    public static List<string> MoreBlocks(BasePlanFarm f, Func<string, int> blocksNow)
    {
        var l = new List<string>();
        if (f == null || blocksNow == null) return l;
        foreach (var c in f.Crops)
        {
            if (c.Short <= 0 || c.Blocks < 0) continue;
            int now = blocksNow(c.Seed);
            if (now >= BlocksWanted(c)) l.Add($"{c.Seed} {I(c.Blocks)}→{I(now)}");
        }
        return l;
    }
}

public sealed class FarmSnapshotSeed
{
    public string Seed = "", Crop = "";
    public int Bag, Chest, Planted;
    public readonly List<string> Grounds = new List<string>();
}

public sealed class FarmSnapshotCooked
{
    public string Food = "", Primary = "", Secondary = "";
    public int Rarity;
    public bool GoldenPair;
    public int Count;
}

/// <summary>Pure DTO serialized as the farm_snapshot payload on /v1/judge (kind: farm_plan).</summary>
public sealed class FarmSnapshotData
{
    public int V = 1;
    public string Trigger = "";
    public readonly List<string> Members = new List<string>();
    public int MemberCount;
    public readonly List<string> Prefs = new List<string>();
    public readonly List<BasePlanFarmDeepReq> DeepRequests = new List<BasePlanFarmDeepReq>();
    public string ExpandStatus = "none";
    public string ExpandWhy = "";
    public int FarmRoom;
    public bool DigOn = true;
    public bool GroundOn = true;
    public int MaxFixes = AIFarmBeds.MaxFixes;
    public readonly List<string> Stations = new List<string>();
    public readonly List<FarmSnapshotSeed> Seeds = new List<FarmSnapshotSeed>();
    public readonly SortedDictionary<string, int> ChestItems = new SortedDictionary<string, int>(StringComparer.Ordinal);
    public readonly List<FarmSnapshotCooked> Cooked = new List<FarmSnapshotCooked>();
    public int UnloadedChests;
    public readonly SortedDictionary<string, (int chest, int bag, int host)> Blocks = new SortedDictionary<string, (int chest, int bag, int host)>(StringComparer.Ordinal);
    public readonly List<string> RegionGrounds = new List<string>();
    public string BedMapText = "";
    public readonly List<string> PrevWarnings = new List<string>();
    public bool HasPrevBeds;
    public readonly List<(FarmBed bed, int done)> PrevBeds = new List<(FarmBed bed, int done)>();
    public BasePlanFarm PrevPlan;

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
    static string B(bool v) => v ? "true" : "false";

    public string ToJson()
    {
        var sb = new StringBuilder(2048);
        sb.Append("{\"v\":").Append(I(V))
          .Append(",\"trigger\":").Append(ExpJson.S(Trigger))
          .Append(",\"members\":").Append(ExpJson.Arr(Members))
          .Append(",\"member_count\":").Append(I(MemberCount))
          .Append(",\"prefs\":").Append(ExpJson.Arr(Prefs))
          .Append(",\"deep_requests\":[");
        for (int i = 0; i < DeepRequests.Count; i++)
        {
            var r = DeepRequests[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"member\":").Append(ExpJson.S(r.Member))
              .Append(",\"at\":").Append(L(r.At))
              .Append(",\"why\":").Append(ExpJson.S(r.Why)).Append('}');
        }
        sb.Append("],\"expand_status\":").Append(ExpJson.S(string.IsNullOrEmpty(ExpandStatus) ? "none" : ExpandStatus))
          .Append(",\"expand_why\":").Append(ExpJson.S(ExpandWhy))
          .Append(",\"farm_room\":").Append(I(FarmRoom))
          .Append(",\"dig_on\":").Append(B(DigOn))
          .Append(",\"ground_on\":").Append(B(GroundOn))
          .Append(",\"max_fixes\":").Append(I(MaxFixes))
          .Append(",\"stations\":").Append(ExpJson.Arr(Stations))
          .Append(",\"seeds\":[");
        for (int i = 0; i < Seeds.Count; i++)
        {
            var s = Seeds[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"seed\":").Append(ExpJson.S(s.Seed))
              .Append(",\"crop\":").Append(ExpJson.S(s.Crop))
              .Append(",\"bag\":").Append(I(s.Bag))
              .Append(",\"chest\":").Append(I(s.Chest))
              .Append(",\"planted\":").Append(I(s.Planted))
              .Append(",\"grounds\":").Append(ExpJson.Arr(s.Grounds)).Append('}');
        }
        sb.Append("],\"chest_items\":{");
        bool first = true;
        foreach (var kv in ChestItems)
        {
            if (kv.Value <= 0 || string.IsNullOrEmpty(kv.Key)) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(ExpJson.S(kv.Key)).Append(':').Append(I(kv.Value));
        }
        sb.Append("},\"cooked\":[");
        for (int i = 0; i < Cooked.Count; i++)
        {
            var c = Cooked[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"food\":").Append(ExpJson.S(c.Food))
              .Append(",\"primary\":").Append(ExpJson.S(c.Primary))
              .Append(",\"secondary\":").Append(ExpJson.S(c.Secondary))
              .Append(",\"rarity\":").Append(I(c.Rarity))
              .Append(",\"golden_pair\":").Append(B(c.GoldenPair))
              .Append(",\"count\":").Append(I(c.Count)).Append('}');
        }
        sb.Append("],\"unloaded_chests\":").Append(I(Math.Max(0, UnloadedChests)))
          .Append(",\"blocks\":{");
        first = true;
        foreach (var kv in Blocks)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(ExpJson.S(kv.Key)).Append(":{\"chest\":").Append(I(kv.Value.chest))
              .Append(",\"bag\":").Append(I(kv.Value.bag))
              .Append(",\"host\":").Append(I(kv.Value.host)).Append('}');
        }
        sb.Append("},\"region_grounds\":").Append(ExpJson.Arr(RegionGrounds))
          .Append(",\"bed_map_text\":").Append(ExpJson.S(BedMapText))
          .Append(",\"prev_warnings\":").Append(ExpJson.Arr(PrevWarnings))
          .Append(",\"prev_plan\":");
        if (PrevPlan == null)
        {
            sb.Append("null");
        }
        else
        {
            sb.Append("{\"crops\":[");
            for (int i = 0; i < PrevPlan.Crops.Count; i++)
            {
                var c = PrevPlan.Crops[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"seed\":").Append(ExpJson.S(c.Seed)).Append(",\"tiles\":").Append(I(c.Tiles)).Append('}');
            }
            sb.Append("],\"keep_seeds\":").Append(ExpJson.Arr(PrevPlan.KeepSeeds))
              .Append(",\"beds\":[");
            if (HasPrevBeds || PrevBeds.Count > 0)
            {
                bool firstBed = true;
                for (int i = 0; i < PrevBeds.Count; i++)
                {
                    var (bd, done) = PrevBeds[i];
                    if (bd == null) continue;
                    if (!firstBed) sb.Append(',');
                    firstBed = false;
                    sb.Append("{\"seed\":").Append(ExpJson.S(bd.Seed))
                      .Append(",\"ground\":").Append(ExpJson.S(bd.Ground))
                      .Append(",\"rects\":[");
                    for (int j = 0; j < bd.Rects.Count; j++)
                    {
                        var q = bd.Rects[j];
                        if (j > 0) sb.Append(',');
                        sb.Append('[').Append(I(q.x1)).Append(',').Append(I(q.y1)).Append(',').Append(I(q.x2)).Append(',').Append(I(q.y2)).Append(']');
                    }
                    sb.Append("],\"done\":").Append(I(Math.Max(0, done))).Append('}');
                }
            }
            else
            {
                for (int i = 0; i < PrevPlan.Beds.Count; i++)
                {
                    var bd = PrevPlan.Beds[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"seed\":").Append(ExpJson.S(bd.Seed))
                      .Append(",\"ground\":").Append(ExpJson.S(bd.Ground))
                      .Append(",\"rects\":[");
                    for (int j = 0; j < bd.Rects.Count; j++)
                    {
                        var q = bd.Rects[j];
                        if (j > 0) sb.Append(',');
                        sb.Append('[').Append(I(q.x1)).Append(',').Append(I(q.y1)).Append(',').Append(I(q.x2)).Append(',').Append(I(q.y2)).Append(']');
                    }
                    sb.Append("]}");
                }
            }
            sb.Append("],\"expand\":");
            if (PrevPlan.Expand == null) sb.Append("null");
            else
            {
                sb.Append("{\"need_tiles\":").Append(I(PrevPlan.Expand.NeedTiles))
                  .Append(",\"prefer_grounds\":").Append(ExpJson.Arr(PrevPlan.Expand.PreferGrounds))
                  .Append(",\"why\":").Append(ExpJson.S(PrevPlan.Expand.Why)).Append('}');
            }
            sb.Append(",\"why\":").Append(ExpJson.S(PrevPlan.Why)).Append('}');
        }
        sb.Append('}');
        return sb.ToString();
    }
}
