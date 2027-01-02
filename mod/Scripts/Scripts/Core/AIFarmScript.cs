// Single-point farm step script rules on the common step script frame (Unity-free).
using System;
using System.Collections.Generic;

public sealed class FarmScriptParams : StepScriptParams
{
    public float StallSeconds = 60f;
    public int MaxStandRetries = 12;
    public int MaxConsecutiveErrors = 3;
    public float RetrySeconds = 1.5f;
    public float ExcludedRetryCapSeconds = 3f;
    public int WaterPerUse = 5;

    public static readonly FarmScriptParams Default = new FarmScriptParams();
    public static FarmScriptParams For(string memberId) => CombatRetreatStepHook.Apply(memberId, Default);
}

public enum FarmRole
{
    None,
    RootAuto,
    RootHoe,
    RootWaterOrPlant,
    RootHarvest,
    Harvest,
    Plant,
    SeedFetch,
    PlantOutWalk,
    Water,
    Fill,
    FillWalk,
    Hoe,
    PlanRoomOutWalk,
    GroundFix,
    GroundFixTake,
    GroundOutWalk,
    ZoneOnlyWalk,
    BaseHomeWalk,
    WildSeed,
    FieldWalk,
    UncheckedPlotWalk,
    DesignatedTileWalk,
    DesignatedHoeWalk,
}

public sealed class FarmRow : StepRow
{
    public FarmRole Role;
    public bool UseSeeder;
    public int SeedRank = int.MaxValue;
    public int ChestX, ChestY;
    public bool IsDesignated;
    public bool IsFarmWait;
}

public struct FarmProgressToken : IEquatable<FarmProgressToken>
{
    public int ConfirmedWork;
    public int BagSeedCount;
    public int BagBlockCount;
    public int BagToolCount;
    public int PlotsCount;
    public int HarvestedCount;

    public bool Equals(FarmProgressToken other)
        => ConfirmedWork == other.ConfirmedWork
        && BagSeedCount == other.BagSeedCount
        && BagBlockCount == other.BagBlockCount
        && BagToolCount == other.BagToolCount
        && PlotsCount == other.PlotsCount
        && HarvestedCount == other.HarvestedCount;

    public override bool Equals(object obj) => obj is FarmProgressToken other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + ConfirmedWork;
            h = h * 31 + BagSeedCount;
            h = h * 31 + BagBlockCount;
            h = h * 31 + BagToolCount;
            h = h * 31 + PlotsCount;
            h = h * 31 + HarvestedCount;
            return h;
        }
    }

    public static bool operator ==(FarmProgressToken a, FarmProgressToken b) => a.Equals(b);
    public static bool operator !=(FarmProgressToken a, FarmProgressToken b) => !a.Equals(b);
}

public sealed class FarmScriptFacts : StepFacts
{
    public string StepKey = "";
    public string Mode = "", Item = "";
    public int Count;
    public int Remaining, ConfirmedWork, AreaTileCount;
    public bool IsCountless, IsDesignated, RequestSatisfied;

    public bool PlanActive;
    public int Want;

    public bool HasHoe, HasCan, CanWantsWater;
    public int CanWater;

    public int DryCount, WaterBareCount, WaterTileCount, WaterKnownCount;
    public bool HasWaterWorkLeft;
    public bool SeedsAvail;
    public int HarvestWaitSec;

    public int HeldCount, GroundCutCount, RootLeftCount;
    public int NotDoneCount;

    public bool Running, RunningUnownedTravel, AnyWalking, BudgetExhausted, CheckDoneDeferred;
    public bool RunningWalkingForward, RunningFarmWait, MinimalBuild, FilteredAllFarmRows, PeerClaimedDeferred;
    public bool TransientBlockedDeferred;
    public string TransientBlockedWhy = "";

    public string EmptyCode = "", EmptyWhy = "";
    public bool GoalDoneNow;
    public string GoalDoneWhy = "", StallWhy = "";
    public FarmGoalDoneFact GoalDoneFact;

    public string SelectedPlantSeed = "";
    public bool AutoFillWater;
    public List<string> NeedToolItems = new List<string>();   // the tools a missing-tool block's facts name (the one chosen, a broken one)
    public string CanItem = "";   // the water can carried

    public int BagSeedCount, BagBlockCount, BagToolCount, PlotsCount, HarvestedCount;

    public bool HasApproachTarget;
    public bool ApproachDirectNamed;
    public FarmRole ApproachRole;
    public string ApproachTargetLabel = "";
    public string ApproachBlockedWhy = "";

    public FarmProgressToken ProgressToken
    {
        get => new FarmProgressToken
        {
            ConfirmedWork = ConfirmedWork,
            BagSeedCount = BagSeedCount,
            BagBlockCount = BagBlockCount,
            BagToolCount = BagToolCount,
            PlotsCount = PlotsCount,
            HarvestedCount = HarvestedCount,
        };
        set
        {
            ConfirmedWork = value.ConfirmedWork;
            BagSeedCount = value.BagSeedCount;
            BagBlockCount = value.BagBlockCount;
            BagToolCount = value.BagToolCount;
            PlotsCount = value.PlotsCount;
            HarvestedCount = value.HarvestedCount;
        }
    }

    // Effective remaining tile count, honoring pre-deduplicated NotDoneCount while ensuring non-zero breakdown counts are not lost.
    public int EffectiveNotDoneCount
    {
        get
        {
            int maxPart = GroundCutCount > HeldCount ? GroundCutCount : HeldCount;
            if (RootLeftCount > maxPart) maxPart = RootLeftCount;
            return NotDoneCount > maxPart ? NotDoneCount : maxPart;
        }
    }
}

public enum FarmPickKind
{
    Action,
    StandRetry,
    RequestApproach,
    TriggerCheckDone,
    CompleteWithAreaVerdict,
    Complete,
    Block,
}

public sealed class FarmPick : StepPick
{
    public FarmPickKind Kind;
    public float RetrySeconds;
    public string CompletedWhy = "";
    public string BlockedWhy = "";
    public StepWhy BlockedKind;
    public bool MoveBlocked;
    public List<string> RelatedItems;
    public bool WriteEmptyAct;
    public string EmptyActCode = "";
}

public struct FarmBagSeed
{
    public string Seed;
    public int Slot;
    public int Count;

    public FarmBagSeed(string seed, int slot, int count)
    {
        Seed = seed ?? "";
        Slot = slot;
        Count = count;
    }
}

public struct FarmChestSeed
{
    public string Seed;
    public int Count;
    public int ChestX;
    public int ChestY;

    public FarmChestSeed(string seed, int count, int chestX, int chestY)
    {
        Seed = seed ?? "";
        Count = count;
        ChestX = chestX;
        ChestY = chestY;
    }
}

public enum FarmSeedSource
{
    None,
    Bag,
    Chest,
}

public struct FarmSeedChoice
{
    public bool Found;
    public FarmSeedSource Source;
    public string Seed;
    public int EligibleTiles;
    public int Count;
    public int Slot;
    public int ChestX;
    public int ChestY;
    public int Rank;
    public int Need;   // chest choice: the seeds to take out (its tiles my bag has no seed for)

    public static FarmSeedChoice Empty => new FarmSeedChoice { Found = false, Source = FarmSeedSource.None, Seed = "", Slot = -1 };
}

// The tiles seeds are wanted for: what a chest fetch counts its amount by.
public sealed class FarmSeedDemand
{
    // seed -> the empty tiles it can be planted on now (a tile several seeds can take is under each of them)
    public readonly Dictionary<string, HashSet<(int x, int y)>> Tiles = new Dictionary<string, HashSet<(int x, int y)>>(StringComparer.Ordinal);
    // seed -> tiles this step tills and then plants it on
    public readonly Dictionary<string, int> Till = new Dictionary<string, int>(StringComparer.Ordinal);
    // the seeds that can each take the shared tiles to till, and how many of those there are: any of them in the bag covers one
    public readonly HashSet<string> TillShared = new HashSet<string>(StringComparer.Ordinal);
    public int TillSharedTiles;
    // the most tiles the goal still plants (its count); 0: no count
    public int Limit;

    public void AddTile(string seed, int x, int y)
    {
        string s = FarmSeedSelect.BaseSeedId(seed);
        if (s.Length == 0) return;
        if (!Tiles.TryGetValue(s, out var set)) Tiles[s] = set = new HashSet<(int x, int y)>();
        set.Add((x, y));
    }

    // Seeds each allowed seed is short of: a bag seed is given to every tile it can cover first, and a tile left without one counts
    // for each seed that could go on it. bag: base seed id -> count.
    public Dictionary<string, int> Lacking(IReadOnlyDictionary<string, int> bag, Func<string, bool> allowed)
    {
        var lack = new Dictionary<string, int>(StringComparer.Ordinal);
        var left = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in bag) if (kv.Value > 0) left[kv.Key] = kv.Value;

        var seedsOf = new Dictionary<(int x, int y), List<string>>();
        foreach (var kv in Tiles)
        {
            if (!allowed(kv.Key)) continue;
            foreach (var t in kv.Value)
            {
                if (!seedsOf.TryGetValue(t, out var l)) seedsOf[t] = l = new List<string>();
                l.Add(kv.Key);
            }
        }
        // the tiles with the fewest seeds first, and on each the seed with the fewest tiles: a seed only one tile takes is kept for it
        var order = new List<(int x, int y)>(seedsOf.Keys);
        order.Sort((a, b) =>
        {
            int c = seedsOf[a].Count.CompareTo(seedsOf[b].Count);
            if (c != 0) return c;
            return a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y);
        });
        int covered = 0;
        foreach (var t in order)
        {
            string use = null;
            foreach (var s in seedsOf[t])
            {
                if (!left.TryGetValue(s, out int n) || n <= 0) continue;
                if (use == null || Tiles[s].Count < Tiles[use].Count
                    || (Tiles[s].Count == Tiles[use].Count && string.CompareOrdinal(s, use) < 0))
                    use = s;
            }
            if (use != null) { left[use]--; covered++; continue; }
            foreach (var s in seedsOf[t]) lack[s] = (lack.TryGetValue(s, out int k) ? k : 0) + 1;
        }
        int sharedMore = TillSharedTiles;
        foreach (var s in TillShared)
            if (allowed(s) && left.TryGetValue(s, out int spare)) sharedMore -= spare;
        foreach (var kv in Till)
        {
            string s = kv.Key;
            if (!allowed(s)) continue;
            int more = kv.Value - (left.TryGetValue(s, out int n) ? n : 0);
            if (TillShared.Contains(s)) more = Math.Min(more, sharedMore);
            if (more > 0) lack[s] = (lack.TryGetValue(s, out int k) ? k : 0) + more;
        }
        if (Limit > 0)
        {
            int max = Math.Max(0, Limit - covered);
            foreach (var s in new List<string>(lack.Keys)) lack[s] = Math.Min(lack[s], max);
        }
        return lack;
    }
}

// Selects and ranks valid (seed, target) pairs from raw bag/chest/plan/eligibility inputs.
public static class FarmSeedSelect
{
    public static FarmSeedChoice Pick(
        string goalItem,
        bool farmPlanExists,
        bool planActive,
        IReadOnlyList<string> planOrder,
        IReadOnlyList<FarmBagSeed> bagSeeds,
        int totalConfirmedBagSeeds,
        IReadOnlyList<FarmChestSeed> chestSeeds,
        FarmSeedDemand demand)
    {
        var ranked = Rank(goalItem, farmPlanExists, planActive, planOrder, bagSeeds, totalConfirmedBagSeeds, chestSeeds, demand);
        return ranked.Count > 0 ? ranked[0] : FarmSeedChoice.Empty;
    }

    public static List<FarmSeedChoice> Rank(
        string goalItem,
        bool farmPlanExists,
        bool planActive,
        IReadOnlyList<string> planOrder,
        IReadOnlyList<FarmBagSeed> bagSeeds,
        int totalConfirmedBagSeeds,
        IReadOnlyList<FarmChestSeed> chestSeeds,
        FarmSeedDemand demand)
    {
        var result = new List<FarmSeedChoice>();
        if (demand == null) return result;

        string targetItem = goalItem ?? "";
        bool hasGoalItem = targetItem.Length > 0;
        bool targetHasVar = hasGoalItem && targetItem.IndexOf("#v", StringComparison.Ordinal) >= 0;
        string targetBase = BaseSeedId(targetItem);
        bool usePlan = !hasGoalItem && farmPlanExists;
        if (usePlan && !planActive) return result;

        var planIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        if (usePlan && planOrder != null)
        {
            for (int i = 0; i < planOrder.Count; i++)
            {
                string s = BaseSeedId(planOrder[i]);
                if (!string.IsNullOrEmpty(s) && !planIndex.ContainsKey(s)) planIndex[s] = i;
            }
            if (planIndex.Count == 0) return result;
        }

        bool IsAllowed(string seed)
        {
            if (string.IsNullOrEmpty(seed)) return false;
            string baseId = BaseSeedId(seed);
            if (hasGoalItem)
                return targetHasVar
                    ? string.Equals(seed, targetItem, StringComparison.Ordinal)
                    : string.Equals(baseId, targetBase, StringComparison.Ordinal);
            if (usePlan) return planIndex.ContainsKey(baseId);
            return true;
        }

        int EligibleOf(string seed) => demand.Tiles.TryGetValue(BaseSeedId(seed), out var on) ? on.Count : 0;

        int PlanOrderOf(string seed)
            => planIndex.TryGetValue(BaseSeedId(seed), out int idx) ? idx : int.MaxValue;

        // Aggregate bag stacks by seed while preserving the earliest main inventory slot index.
        int bagListSum = 0;
        var bagAgg = new Dictionary<string, (int count, int minSlot)>(StringComparer.Ordinal);
        if (bagSeeds != null)
        {
            for (int i = 0; i < bagSeeds.Count; i++)
            {
                var b = bagSeeds[i];
                if (string.IsNullOrEmpty(b.Seed) || b.Count <= 0) continue;
                bagListSum += b.Count;
                if (!IsAllowed(b.Seed)) continue;
                if (bagAgg.TryGetValue(b.Seed, out var cur))
                    bagAgg[b.Seed] = (cur.count + b.Count, b.Slot < cur.minSlot ? b.Slot : cur.minSlot);
                else
                    bagAgg[b.Seed] = (b.Count, b.Slot);
            }
        }

        var bagChoices = new List<FarmSeedChoice>();
        foreach (var kv in bagAgg)
        {
            int tiles = EligibleOf(kv.Key);
            if (tiles <= 0) continue;
            bagChoices.Add(new FarmSeedChoice
            {
                Found = true,
                Source = FarmSeedSource.Bag,
                Seed = kv.Key,
                EligibleTiles = tiles,
                Count = kv.Value.count,
                Slot = kv.Value.minSlot,
            });
        }

        bagChoices.Sort((a, b) =>
        {
            if (usePlan)
            {
                int pa = PlanOrderOf(a.Seed), pb = PlanOrderOf(b.Seed);
                if (pa != pb) return pa < pb ? -1 : 1;
            }
            if (a.Count != b.Count) return a.Count > b.Count ? -1 : 1;
            if (a.Slot != b.Slot) return a.Slot < b.Slot ? -1 : 1;
            return string.Compare(a.Seed, b.Seed, StringComparison.Ordinal);
        });

        int effectiveBagTotal = totalConfirmedBagSeeds > bagListSum ? totalConfirmedBagSeeds : bagListSum;
        bool allowChest = hasGoalItem || usePlan || effectiveBagTotal <= 0;

        var bagByBase = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in bagAgg)
        {
            string s = BaseSeedId(kv.Key);
            bagByBase[s] = (bagByBase.TryGetValue(s, out int n) ? n : 0) + kv.Value.count;
        }
        var lacking = demand.Lacking(bagByBase, IsAllowed);

        var chestChoices = new List<FarmSeedChoice>();
        if (allowChest && chestSeeds != null)
        {
            // Merge duplicate stacks of the same seed inside the same chest tile only.
            var chestAgg = new Dictionary<(string seed, int cx, int cy), int>();
            for (int i = 0; i < chestSeeds.Count; i++)
            {
                var c = chestSeeds[i];
                if (string.IsNullOrEmpty(c.Seed) || c.Count <= 0 || !IsAllowed(c.Seed)) continue;
                var key = (c.Seed, c.ChestX, c.ChestY);
                chestAgg[key] = chestAgg.TryGetValue(key, out int prev) ? prev + c.Count : c.Count;
            }

            foreach (var kv in chestAgg)
            {
                if (!lacking.TryGetValue(BaseSeedId(kv.Key.seed), out int need) || need <= 0) continue;   // my bag already has a seed for every tile
                chestChoices.Add(new FarmSeedChoice
                {
                    Found = true,
                    Source = FarmSeedSource.Chest,
                    Seed = kv.Key.seed,
                    EligibleTiles = EligibleOf(kv.Key.seed),
                    Count = kv.Value,
                    Slot = -1,
                    ChestX = kv.Key.cx,
                    ChestY = kv.Key.cy,
                    Need = need,
                });
            }

            chestChoices.Sort((a, b) =>
            {
                if (usePlan)
                {
                    int pa = PlanOrderOf(a.Seed), pb = PlanOrderOf(b.Seed);
                    if (pa != pb) return pa < pb ? -1 : 1;
                }
                if (a.Count != b.Count) return a.Count > b.Count ? -1 : 1;
                if (a.ChestX != b.ChestX) return a.ChestX < b.ChestX ? -1 : 1;
                if (a.ChestY != b.ChestY) return a.ChestY < b.ChestY ? -1 : 1;
                return string.Compare(a.Seed, b.Seed, StringComparison.Ordinal);
            });
        }

        // Bag seeds always precede chest seeds.
        int rank = 0;
        for (int i = 0; i < bagChoices.Count; i++)
        {
            var c = bagChoices[i];
            c.Rank = rank++;
            result.Add(c);
        }
        for (int i = 0; i < chestChoices.Count; i++)
        {
            var c = chestChoices[i];
            c.Rank = rank++;
            result.Add(c);
        }
        return result;
    }

    public static string BaseSeedId(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        int i = raw.IndexOf("#v", StringComparison.Ordinal);
        return i < 0 ? raw : raw.Substring(0, i);
    }
}

// Terminal decision for a farm build when no executable action row remains.
public static class FarmEndRule
{
    public static FarmPick Resolve(FarmScriptFacts f)
    {
        if (f == null)
        {
            return new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.Block,
                Rule = "F-막힘",
                Why = "농사 상태 없음",
                BlockedWhy = "농사 상태 없음",
                BlockedKind = StepWhy.Stalled,
            };
        }

        string mode = f.Mode ?? "";
        string code = f.EmptyCode ?? "";
        int notDone = f.EffectiveNotDoneCount;

        // 1. Measured step or auto-farm completion goes through the standard completion check.
        if (f.RequestSatisfied || (!f.IsCountless && f.GoalDoneNow))
        {
            string renderedDone = f.GoalDoneFact != null && f.GoalDoneFact.IsDone
                ? AIReportObs.RenderFarmGoalDone(f.GoalDoneFact)
                : f.GoalDoneWhy;
            string doneWhy = !string.IsNullOrEmpty(renderedDone) ? renderedDone : "목표 완료 조건 충족";
            return new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.TriggerCheckDone,
                Rule = "F-완료확인",
                Why = doneWhy,
                CompletedWhy = doneWhy,
            };
        }

        // 1.5. Exhausted destination approach blocks with MoveBlocked unless a more specific non-move cause applies.
        bool specificNonMoveCause = code == "noplot" || code == "nocan" || code == "tool"
            || code == "nowater" || code == "noseed" || code == "full" || f.GroundCutCount > 0;
        if (!string.IsNullOrEmpty(f.ApproachBlockedWhy) && !specificNonMoveCause)
        {
            string whyText;
            if (f.Count <= 0 && f.AreaTileCount > 0)
            {
                int left = Math.Max(0, f.AreaTileCount - f.ConfirmedWork);
                whyText = $"{f.ApproachBlockedWhy} — 범위 진행 {f.ConfirmedWork}/{f.AreaTileCount}(남은 {left}칸)";
            }
            else if (f.IsCountless && notDone > 0)
            {
                whyText = $"{f.ApproachBlockedWhy} — 확인한 작업 {f.ConfirmedWork}칸(안 된 칸 {notDone}칸 남음)";
            }
            else
            {
                whyText = f.ApproachBlockedWhy;
            }
            return new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.Block,
                Rule = "F-접근막힘",
                Why = whyText,
                BlockedWhy = whyText,
                BlockedKind = StepWhy.Stalled,
                MoveBlocked = true,
                WriteEmptyAct = false,
            };
        }

        // 2. Countless step with remaining not-done tiles finishes through the area verdict path (blocked n/m).
        if (f.IsCountless && notDone > 0)
        {
            StepWhy whyKind = f.GroundCutCount > 0 ? StepWhy.GroundMismatch
                : f.RootLeftCount > 0 ? StepWhy.RootCovered
                : StepWhy.HeldTiles;
            List<string> related = null;
            if (f.GroundCutCount > 0) related = RelatedItemList(f.SelectedPlantSeed, f.Item);
            else if (f.HeldCount > 0) related = RelatedItemList(f.Item, f.SelectedPlantSeed);

            bool writeAct = f.GroundCutCount > 0;
            string detail = !string.IsNullOrEmpty(f.EmptyWhy)
                ? f.EmptyWhy
                : $"안 된 칸 {notDone}칸 남음(확인한 작업 {f.ConfirmedWork}칸)";
            return new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.CompleteWithAreaVerdict,
                Rule = "F-범위잔여막힘",
                Why = detail,
                BlockedWhy = detail,
                BlockedKind = whyKind,
                MoveBlocked = false,
                RelatedItems = related,
                WriteEmptyAct = writeAct,
                EmptyActCode = writeAct ? "0" : code,
            };
        }

        // 3. Countless step with zero remaining tiles completes when work was confirmed or a fill can is full.
        bool cleanZeroCode = code == "0" || code == "0:late" || code == "0:unknown";
        if (f.IsCountless && notDone == 0
            && ((mode == "fill" && code == "full") || (cleanZeroCode && f.ConfirmedWork > 0)))
        {
            string workSummary = $"정한 칸 수 없음(확인한 작업 {f.ConfirmedWork}칸)";
            string why = !string.IsNullOrEmpty(f.EmptyWhy)
                ? (f.EmptyWhy.IndexOf("확인한 작업", StringComparison.Ordinal) >= 0 ? f.EmptyWhy : $"{f.EmptyWhy} — {workSummary}")
                : mode == "fill" && code == "full"
                    ? $"물뿌리개 채우기 완료 — {workSummary}"
                    : $"남은 작업 없음 — {workSummary}";
            return new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.Complete,
                Rule = "F-단계끝",
                Why = why,
                CompletedWhy = why,
            };
        }

        // 4. Unmet count, impossible step, zero work, or auto-farm without completion blocks with structured cause.
        StepWhy blockWhy;
        bool moveBlocked = false;
        List<string> relatedItems = null;
        bool writeEmptyAct;
        string actCode = code;

        if (code == "noplot")
        {
            blockWhy = StepWhy.WrongWhere;
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (code == "away" || code == "noway")
        {
            blockWhy = StepWhy.Stalled;
            moveBlocked = true;
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (code == "nocan")
        {
            blockWhy = StepWhy.NoItem;
            relatedItems = RelatedItemList(f.NeedToolItems.ToArray());
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (code == "tool")
        {
            blockWhy = StepWhy.NoItem;
            relatedItems = ToolRelatedItems(f);
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (code == "nowater")
        {
            blockWhy = StepWhy.NoSpot;
            relatedItems = RelatedItemList(f.CanItem);
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (code == "full")
        {
            blockWhy = StepWhy.NothingToDo;
            relatedItems = RelatedItemList(f.CanItem);
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (f.GroundCutCount > 0)
        {
            blockWhy = StepWhy.GroundMismatch;
            relatedItems = RelatedItemList(f.SelectedPlantSeed, f.Item);
            actCode = string.IsNullOrEmpty(code) ? "0" : code;
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(actCode, f.GroundCutCount);
        }
        else if (f.RootLeftCount > 0)
        {
            blockWhy = StepWhy.RootCovered;
            writeEmptyAct = false;
        }
        else if (f.HeldCount > 0)
        {
            blockWhy = StepWhy.HeldTiles;
            relatedItems = RelatedItemList(f.Item, f.SelectedPlantSeed);
            writeEmptyAct = false;
        }
        else if (cleanZeroCode)
        {
            blockWhy = StepWhy.NothingToDo;
            relatedItems = RelatedItemList(f.Item, f.SelectedPlantSeed);
            writeEmptyAct = AIFarmPlotOrder.EmptyIsFail(code, f.GroundCutCount);
        }
        else if (code == "noseed")
        {
            blockWhy = StepWhy.NoItem;
            relatedItems = RelatedItemList(f.Item, f.SelectedPlantSeed);
            writeEmptyAct = false;
        }
        else if (!string.IsNullOrEmpty(f.StallWhy))
        {
            blockWhy = f.NeedToolItems.Count > 0 ? StepWhy.NoItem : StepWhy.Stalled;   // auto mode: the field's work waits for a missing tool
            if (f.NeedToolItems.Count > 0) relatedItems = new List<string>(f.NeedToolItems);
            writeEmptyAct = false;
        }
        else
        {
            blockWhy = StepWhy.NothingToDo;
            relatedItems = RelatedItemList(f.Item, f.SelectedPlantSeed);
            writeEmptyAct = false;
        }

        string text = BuildBlockText(f, mode, code);
        return new FarmPick
        {
            Index = -1,
            Kind = FarmPickKind.Block,
            Rule = "F-막힘",
            Why = text,
            BlockedWhy = text,
            BlockedKind = blockWhy,
            MoveBlocked = moveBlocked,
            RelatedItems = relatedItems,
            WriteEmptyAct = writeEmptyAct,
            EmptyActCode = actCode,
        };
    }

    static string BuildBlockText(FarmScriptFacts f, string mode, string code)
    {
        if (!string.IsNullOrEmpty(f.EmptyWhy)) return f.EmptyWhy;
        if (!string.IsNullOrEmpty(f.StallWhy)) return f.StallWhy;
        if (f.Count > 0 && f.Remaining > 0)
            return code == "full"
                ? $"물뿌리개가 가득 참 — 요청 {f.Count}칸 중 남은 {f.Remaining}칸"
                : $"더 할 칸이 없음 — 요청 {f.Count}칸 중 남은 {f.Remaining}칸";
        if (mode == "") return "할 수 있는 농사 일이 없음";
        return $"농사 진행 불가(확인한 작업 {f.ConfirmedWork}칸)";
    }

    static List<string> ToolRelatedItems(FarmScriptFacts f)
    {
        if (f.NeedToolItems.Count > 0) return new List<string>(f.NeedToolItems);
        return RelatedItemList(f.Item, f.SelectedPlantSeed);
    }

    // Filters to valid ASCII ObjectID tokens only, stripping variation suffixes.
    public static string CleanObjectId(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string id = AIActFact.ItemName(raw).Trim();
        if (id.Length == 0) return "";
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
            if (!ok) return "";
        }
        return id;
    }

    static List<string> RelatedItemList(params string[] candidates)
    {
        if (candidates == null) return null;
        for (int i = 0; i < candidates.Length; i++)
        {
            string clean = CleanObjectId(candidates[i]);
            if (clean.Length > 0) return new List<string> { clean };
        }
        return null;
    }
}

public sealed class FarmScriptState : StepScriptState
{
    public const string CatFarm = "farm";
    public const string FarmWaitTier = "farmwait";

    public int ConsecutiveStandRetries;
    public int ConsecutiveErrors;
    public float NoProgressSince;
    public string SameRunningKey = "";
    public float SameRunningSince;
    public FarmProgressToken LastProgressToken;

    string _stepKey = "";
    bool _initialized;

    public FarmScriptState(uint seed) : base(seed) { }

    public static bool HasProgress(FarmProgressToken before, FarmProgressToken now)
        => now.ConfirmedWork > before.ConfirmedWork
        || now.BagSeedCount != before.BagSeedCount
        || now.BagBlockCount != before.BagBlockCount
        || now.BagToolCount != before.BagToolCount
        || now.PlotsCount != before.PlotsCount
        || now.HarvestedCount != before.HarvestedCount;

    public static bool Progressed(FarmScriptFacts before, FarmScriptFacts now)
        => before == null || (now != null && HasProgress(before.ProgressToken, now.ProgressToken));

    public void RecordProgress(FarmProgressToken token, float now)
    {
        LastProgressToken = token;
        NoProgressSince = now;
        SameRunningSince = now;
        _progressAt = now;
        ConsecutiveStandRetries = 0;
        StallSteps = 0;
    }

    public new void Away()
    {
        base.Away();
        ResetStallWatch();
    }

    void ResetStallWatch()
    {
        ConsecutiveStandRetries = 0;
        ConsecutiveErrors = 0;
        StallSteps = 0;
        SameRunningKey = "";
        _initialized = false;
    }

    public void NoteEnd(string runKey, int status, string reason, bool noGain, float now, FarmScriptParams P, SkillEnd end = SkillEnd.None)
    {
        if (string.IsNullOrEmpty(runKey) || runKey != CommitRunKey) return;
        string key = CommitKey;
        ClearCommit();
        SameRunningKey = "";
        SameRunningSince = now;
        if (status == 0 && !noGain)
        {
            NoProgressSince = now;
            _progressAt = now;
            ConsecutiveStandRetries = 0;
            StallSteps = 0;
        }
        else if (status == 1)
        {
            if (end == SkillEnd.TargetGone) return;
            string raw = reason ?? "";
            Defer(key, now + P.FailExcludeSeconds, DeferKind.FailRest, "실패: " + raw, raw.Trim());
        }
        else if (status == 0 && noGain)
            Defer(key, now + P.StallSeconds, DeferKind.DoneNoGain, "변화 없음");
    }

    static bool IsFarmWaitKey(string key)
        => !string.IsNullOrEmpty(key) && key.StartsWith("farmwait:", StringComparison.Ordinal);

    static bool IsDirectNamedAction(FarmRow r, FarmScriptFacts f)
        => r.IsDesignated
        || (r.Role == FarmRole.SeedFetch && (r.Kind == "take" || f.BagSeedCount == 0))
        || (f.Mode == "water" && f.HasCan && f.CanWantsWater && f.CanWater < FarmScriptParams.Default.WaterPerUse && f.HasWaterWorkLeft
            && (r.Role == FarmRole.Fill || r.Role == FarmRole.FillWalk));

    public FarmPick Decide(IList<FarmRow> rows, FarmScriptFacts f, FarmScriptParams P)
    {
        if (rows == null) rows = new List<FarmRow>(0);
        if (P == null) P = FarmScriptParams.Default;

        var pick = new FarmPick { Seed = Seed };
        float now = f.Now;
        string stepKey = f.StepKey ?? "";

        bool stepChanged = !_initialized || _stepKey != stepKey;
        bool returnedFromAway = _away || (LastDecisionAt > -900f && now - LastDecisionAt > P.AwaySeconds);
        if (stepChanged || returnedFromAway)
        {
            if (stepChanged)
            {
                ConsecutiveErrors = 0;
                if (f.RunningKey != CommitRunKey) ClearCommit();
            }
            _stepKey = stepKey;
            _initialized = true;
            RecordProgress(f.ProgressToken, now);
        }
        _away = false;
        LastDecisionAt = now;

        if (HasProgress(LastProgressToken, f.ProgressToken))
            RecordProgress(f.ProgressToken, now);

        bool stallExempt = f.RunningWalkingForward || f.RunningFarmWait;
        if (stallExempt)
        {
            NoProgressSince = now;
            SameRunningSince = now;
            _progressAt = now;
        }

        if (string.IsNullOrEmpty(f.RunningKey))
        {
            SameRunningKey = "";
            SameRunningSince = now;
        }
        else if (f.RunningKey != SameRunningKey)
        {
            SameRunningKey = f.RunningKey;
            SameRunningSince = now;
        }

        int cont = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == "continue") { cont = i; break; }
        }

        bool running = !string.IsNullOrEmpty(f.RunningKey);
        bool own = running && f.RunningKey == CommitRunKey && cont >= 0;
        bool Usable(FarmRow r) => !Excluded(r.ExKey, now) && !(running && r.Key == f.RunningKey) && (!r.InHotZone || r.Kind == "retreat");
        LastDangerSpotId = -1;
        bool contHot = cont >= 0 && rows[cont].InHotZone;
        if (contHot && own && CommitCat != CatRetreat && CommitCat != CatEat) { ClearCommit(); own = false; }

        string note = "";
        FarmPick Take(int i, string rule, string why, string cat, string tier)
        {
            if (i < 0)
            {
                pick.Index = -1;
                pick.Kind = FarmPickKind.StandRetry;
                pick.RetrySeconds = P.RetrySeconds;
                pick.Rule = rule;
                pick.Why = why + note;
                pick.Tier = tier;
                Count(rule);
                return pick;
            }
            pick.Index = i;
            pick.Kind = FarmPickKind.Action;
            pick.Rule = rule;
            pick.Why = why + note;
            pick.Tier = tier;
            ConsecutiveStandRetries = 0;
            if (cat != null)
            {
                var r = rows[i];
                bool same = r.ExKey == CommitKey;
                CommitKey = r.ExKey;
                CommitCat = cat;
                CommitTier = tier;
                if (!same)
                {
                    CommitAt = now;
                    if (r.Kind != "continue")
                    {
                        SameRunningKey = r.Key;
                        SameRunningSince = now;
                    }
                }
                CommitRunKey = r.Key;
            }
            Count(rule);
            return pick;
        }

        FarmPick StandRetryPick(string rule, string why, float retrySec, bool exemptFromLimit, string stallDetail = null)
        {
            if (!exemptFromLimit)
            {
                string suffix = !string.IsNullOrEmpty(stallDetail) ? " — " + stallDetail : "";
                float elapsed = now - NoProgressSince;
                if (elapsed >= P.StallSeconds)
                    return StallBlock($"농사 무진척 {AIFmt.F(elapsed, 0)}초(한도 {AIFmt.F(P.StallSeconds, 0)}초){suffix}");
                ConsecutiveStandRetries++;
                if (ConsecutiveStandRetries > P.MaxStandRetries)
                    return StallBlock($"농사 연속 재시도 {ConsecutiveStandRetries}회(한도 {P.MaxStandRetries}회){suffix}");
            }
            pick.Index = -1;
            pick.Kind = FarmPickKind.StandRetry;
            pick.RetrySeconds = retrySec;
            pick.Rule = rule;
            pick.Why = why + note;
            Count(rule);
            return pick;
        }

        FarmPick StallBlock(string why)
        {
            pick.Index = -1;
            pick.Kind = FarmPickKind.Block;
            pick.Rule = "F-무진척막힘";
            pick.Why = why + note;
            pick.BlockedWhy = why;
            pick.BlockedKind = StepWhy.Stalled;
            pick.MoveBlocked = false;
            pick.WriteEmptyAct = false;
            ClearCommit();
            Count(pick.Rule);
            return pick;
        }

        FarmPick RequestApproachPick(string rule)
        {
            string label = !string.IsNullOrEmpty(f.ApproachTargetLabel) ? f.ApproachTargetLabel : "농사 자리";
            pick.Index = -1;
            pick.Kind = FarmPickKind.RequestApproach;
            pick.Rule = rule;
            pick.Tier = "dest-approach";
            pick.Why = $"{label}에 아는 길 없음 — 목적지 접근(탐험·파기) 시작" + note;
            ClearCommit();
            ConsecutiveStandRetries = 0;
            Count(pick.Rule);
            return pick;
        }

        // Pre-block check prevents entering destination approach when required tools/seeds or area preconditions are missing.
        bool waterRefillApproach = f.Mode == "water" && f.HasCan && f.CanWater < P.WaterPerUse && f.HasWaterWorkLeft && f.ApproachRole == FarmRole.FillWalk;
        bool preBlocked = (f.Mode == "hoe" && !f.HasHoe && f.ApproachRole != FarmRole.GroundOutWalk)
            || ((f.Mode == "water" || f.Mode == "fill") && !f.HasCan)
            || (f.Mode == "plant" && !f.SeedsAvail)
            || f.EmptyCode == "noplot" || f.EmptyCode == "nocan"
            || (f.EmptyCode == "tool" && !waterRefillApproach)
            || f.EmptyCode == "nowater" || f.EmptyCode == "noseed" || f.EmptyCode == "full";

        // 1. Common interrupts: R1 danger retreat -> R3 heal eat -> R4 hunger eat.
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        if (hpFrac <= P.FleeHpStart) Careful = true;
        else if (hpFrac >= P.FleeHpEnd) Careful = false;

        var interrupt = Interrupts(rows, f, P, hpFrac, own, cont, Usable, Take, out string noRetreat, out string noFood);
        if (interrupt != null) return interrupt;
        note = noRetreat + noFood;

        // 2. Keep running farm skill via continue, except when farmwait coexists with ready harvest, designated-tile, or field-walk work.
        bool runningWait = f.RunningFarmWait || CommitTier == FarmWaitTier || IsFarmWaitKey(f.RunningKey);
        if (own && CommitCat == CatFarm)
        {
            if (!runningWait && !f.RunningWalkingForward && now - SameRunningSince >= P.StallSeconds)
                return StallBlock($"실행 중 농사 진척 없음 {AIFmt.F(now - SameRunningSince, 0)}초(한도 {AIFmt.F(P.StallSeconds, 0)}초)");

            bool WaitBreakRow(FarmRow r) => Usable(r)
                && ((r.Role == FarmRole.Harvest && !r.IsFarmWait)
                    || r.Role == FarmRole.RootHarvest
                    || r.Role == FarmRole.RootAuto
                    || r.Role == FarmRole.DesignatedTileWalk
                    || r.Role == FarmRole.FieldWalk);
            bool switchFromWait = runningWait && PickFarmAction(rows, f, P, WaitBreakRow, allowFarmWait: false, out _, out _, out _, out _);
            if (!switchFromWait)
                return Take(cont, runningWait ? "F-대기유지" : "F-하던일계속",
                    runningWait ? "작물 익기를 기다리는 중" : $"하던 농사 일({CommitKey})을 이어 감",
                    null, CommitTier);
        }

        // 3. Direct-named target enters destination approach immediately unless a direct action or required tool/seed prep is ready.
        if (f.HasApproachTarget && f.ApproachDirectNamed && !f.GoalDoneNow && !f.RequestSatisfied
            && (!f.Running || f.RunningUnownedTravel) && !f.CheckDoneDeferred && !f.MinimalBuild)
        {
            if (PickFarmAction(rows, f, P, r => Usable(r) && IsDirectNamedAction(r, f), allowFarmWait: false,
                out int directIdx, out string directRule, out string directWhy, out string directTier))
                return Take(directIdx, directRule, directWhy, CatFarm, directTier);
            if (!preBlocked)
                return RequestApproachPick("F-지정목적지접근");
        }

        // 4. Non-direct priority chain: execute all in-view / known-route actions before approaching.
        if (PickFarmAction(rows, f, P, Usable, allowFarmWait: true, out int chosenIdx, out string chosenRule, out string chosenWhy, out string chosenTier))
            return Take(chosenIdx, chosenRule, chosenWhy, CatFarm, chosenTier);

        // Zero usable rows: distinguish transient absence and deferred rows from destination approach and terminal resolution.
        bool runningOwnedOrExternal = f.Running && !f.RunningUnownedTravel;
        bool transient = runningOwnedOrExternal || f.AnyWalking || f.BudgetExhausted || f.CheckDoneDeferred || f.MinimalBuild || f.FilteredAllFarmRows || f.PeerClaimedDeferred || f.TransientBlockedDeferred;
        if (transient)
        {
            string retryRule = "F-잠시대기";
            string stallDetail = null;
            string why = f.RunningFarmWait ? "작물 익기 대기 실행 중"
                : f.RunningWalkingForward ? "전진 이동 실행 중"
                : f.CheckDoneDeferred ? "완료 확인 보류 중(전투·다운)"
                : f.MinimalBuild ? "최소 빌드 — 다음 빌드에 다시 살핌"
                : f.FilteredAllFarmRows ? "후보가 필터에서 모두 빠져 다음 빌드에 다시 살핌"
                : f.PeerClaimedDeferred ? "다른 동료가 남은 밭 칸을 처리 중 — 잠시 후 다시 살핌"
                : f.TransientBlockedDeferred ? (!string.IsNullOrEmpty(f.TransientBlockedWhy) ? f.TransientBlockedWhy + " — 비켜나길 잠시 대기" : "이동 개체가 남은 밭 칸 점유 중 — 비켜나길 잠시 대기")
                : f.BudgetExhausted ? "경로 탐색 예산 소진 — 다음 빌드에 다시 살핌"
                : f.AnyWalking ? "이동 탐색 중 — 다음 빌드에 다시 살핌"
                : "현재 행동 실행 중 — 다음 빌드에 다시 살핌";
            if (!runningOwnedOrExternal && !f.CheckDoneDeferred && !f.MinimalBuild && !f.FilteredAllFarmRows && !f.PeerClaimedDeferred && f.TransientBlockedDeferred)
            {
                retryRule = "F-점유대기";
                stallDetail = !string.IsNullOrEmpty(f.TransientBlockedWhy) ? f.TransientBlockedWhy : "이동 개체 칸 점유 지속";
            }
            return StandRetryPick(retryRule, why, P.RetrySeconds, stallExempt, stallDetail);
        }

        if (HasExcludedEligibleRow(rows, f, P, now, out float minExclRem))
        {
            float retrySec = minExclRem < P.ExcludedRetryCapSeconds ? minExclRem : P.ExcludedRetryCapSeconds;
            if (retrySec < 0.1f) retrySec = 0.1f;
            return StandRetryPick("F-제외만료대기", $"가능한 농사 행이 잠시 제외됨({AIFmt.F(minExclRem, 0)}초 남음)", retrySec, stallExempt);
        }

        int hotFarmSpotId = contHot ? rows[cont].HotZoneSpotId : -1;
        string hotFarmWhy = contHot ? DangerWhy(rows[cont].HotZoneWhy) : "";
        if (hotFarmWhy == "")
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].InHotZone && rows[i].Role != FarmRole.None)
                { hotFarmWhy = DangerWhy(rows[i].HotZoneWhy); hotFarmSpotId = rows[i].HotZoneSpotId; break; }
        if (hotFarmWhy != "")
        {
            LastDangerSpotId = hotFarmSpotId;
            NoProgressSince = now;
            _progressAt = now;
            ClearCommit();
            return StandRetryPick(RuleDangerWait, $"농사 작업 위험 구역 대기({hotFarmWhy})", P.RetrySeconds, exemptFromLimit: true);
        }

        if (f.HasApproachTarget && !f.ApproachDirectNamed && !f.GoalDoneNow && !f.RequestSatisfied && !preBlocked)
            return RequestApproachPick("F-목적지접근");

        var endPick = FarmEndRule.Resolve(f);
        endPick.Seed = Seed;
        if (!string.IsNullOrEmpty(note)) endPick.Why = (endPick.Why ?? "") + note;
        ClearCommit();
        Count(endPick.Rule);
        return endPick;
    }

    static bool PickFarmAction(IList<FarmRow> rows, FarmScriptFacts f, FarmScriptParams P, Func<FarmRow, bool> usable, bool allowFarmWait,
        out int index, out string rule, out string why, out string tier)
    {
        int foundIdx = -1;
        string foundRule = "", foundWhy = "", foundTier = "";
        string mode = f.Mode ?? "";

        bool PickRole(FarmRole role, string rRule, string rWhy, Func<FarmRow, bool> extra = null)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Role == role && usable(r) && (extra == null || extra(r)))
                {
                    foundIdx = i; foundRule = rRule; foundWhy = rWhy; foundTier = role.ToString();
                    return true;
                }
            }
            return false;
        }

        bool PickPlant()
        {
            int best = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Role != FarmRole.Plant || !usable(r)) continue;
                if (best < 0
                    || r.SeedRank < rows[best].SeedRank
                    || (r.SeedRank == rows[best].SeedRank && r.UseSeeder && !rows[best].UseSeeder))
                {
                    best = i;
                }
            }
            if (best < 0) return false;
            foundIdx = best;
            foundRule = rows[best].UseSeeder ? "F-씨앗뿌리개심기" : "F-심기";
            foundWhy = rows[best].UseSeeder ? "씨앗 뿌리개로 심기" : "가방 씨앗 심기";
            foundTier = FarmRole.Plant.ToString();
            return true;
        }

        bool PickSeedFetch(Func<FarmRow, bool> extra = null)
        {
            int best = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Role != FarmRole.SeedFetch || !usable(r) || (extra != null && !extra(r))) continue;
                if (best < 0
                    || r.SeedRank < rows[best].SeedRank
                    || (r.SeedRank == rows[best].SeedRank
                        && (r.ChestX < rows[best].ChestX
                            || (r.ChestX == rows[best].ChestX && r.ChestY < rows[best].ChestY))))
                {
                    best = i;
                }
            }
            if (best < 0) return false;
            foundIdx = best;
            foundRule = "F-씨앗꺼내기";
            foundWhy = "상자에서 씨앗 직접 꺼내기";
            foundTier = FarmRole.SeedFetch.ToString();
            return true;
        }

        bool PickFarmWait()
        {
            if (!allowFarmWait || f.HarvestWaitSec <= 0) return false;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.IsFarmWait && usable(r))
                {
                    foundIdx = i;
                    foundRule = "F-수확대기";
                    foundWhy = $"곧 익는 작물 대기({f.HarvestWaitSec}초)";
                    foundTier = FarmWaitTier;
                    return true;
                }
            }
            return false;
        }

        bool matched = false;
        if (mode == "hoe")
        {
            matched = PickRole(FarmRole.DesignatedTileWalk, "F-지정칸이동", "지정 일굴 칸이 화면 밖이라 이동")
                || PickRole(FarmRole.RootHoe, "F-큰뿌리제거", "지정 일구기 범위의 큰 뿌리 제거")
                || PickRole(FarmRole.Hoe, "F-일구기", "시야 내 새 밭 일구기")
                || (f.HasHoe && PickRole(FarmRole.DesignatedHoeWalk, "F-지정일구기이동", "미방문 지정 일굴 칸으로 이동"))
                || (f.HasHoe && PickRole(FarmRole.PlanRoomOutWalk, "F-계획일굴칸이동", "화면 밖 계획 일굴 칸으로 이동"))
                || PickRole(FarmRole.GroundFix, "F-바닥고르기", "가방 블록으로 밭 바닥 고르기")
                || PickRole(FarmRole.GroundFixTake, "F-바닥블록꺼내기", "상자에서 바닥 고르기 블록 꺼내기", r => r.Kind == "take")
                || PickRole(FarmRole.GroundFixTake, "F-바닥블록꺼내기", "상자에서 바닥 고르기 블록 꺼내기")
                || PickRole(FarmRole.GroundOutWalk, "F-바닥고르기이동", "화면 밖 바닥 고르기 칸으로 이동")
                || (!f.PlanActive && f.Want > 0 && PickRole(FarmRole.ZoneOnlyWalk, "F-농사구역이동", "지정 농사 구역으로 이동"))
                || PickRole(FarmRole.FieldWalk, "F-밭으로이동", "화면 밖 밭으로 이동")
                || (f.Want > 0 && PickRole(FarmRole.BaseHomeWalk, "F-기지복귀", "새 밭을 일구기 위해 기지로 이동"));
        }
        else if (mode == "plant")
        {
            matched = PickSeedFetch(r => r.Kind == "take")
                || PickRole(FarmRole.DesignatedTileWalk, "F-지정칸이동", "지정 심기 칸이 화면 밖이라 이동")
                || PickRole(FarmRole.RootWaterOrPlant, "F-큰뿌리제거", "지정 심기 범위의 큰 뿌리 제거")
                || PickPlant()
                || PickSeedFetch()
                || PickRole(FarmRole.PlantOutWalk, "F-심을빈칸이동", "화면 밖 심을 빈 칸으로 이동")
                || PickRole(FarmRole.FieldWalk, "F-밭으로이동", "화면 밖 밭으로 이동")
                || PickRole(FarmRole.UncheckedPlotWalk, "F-미확인밭이동", "화면 밖 미확인 밭 확인 이동");
        }
        else if (mode == "water")
        {
            bool wantWaterFill = f.HasCan && f.CanWantsWater && f.CanWater < P.WaterPerUse && !f.GoalDoneNow && !f.RequestSatisfied && f.HasWaterWorkLeft;
            matched = (wantWaterFill && PickRole(FarmRole.Fill, "F-물채우기", "보이는 물에서 물뿌리개 채우기"))
                || (wantWaterFill && PickRole(FarmRole.FillWalk, "F-물칸이동", "기억한 물 칸으로 이동"))
                || PickRole(FarmRole.DesignatedTileWalk, "F-지정칸이동", "지정 물주기 칸이 화면 밖이라 이동")
                || PickRole(FarmRole.RootWaterOrPlant, "F-큰뿌리제거", "지정 물주기 범위의 큰 뿌리 제거")
                || PickRole(FarmRole.Water, "F-물주기", "마른 작물·빈 판 땅 물주기")
                || PickRole(FarmRole.FieldWalk, "F-밭으로이동", "화면 밖 밭으로 이동")
                || PickRole(FarmRole.UncheckedPlotWalk, "F-미확인밭이동", "화면 밖 미확인 밭 확인 이동");
        }
        else if (mode == "fill")
        {
            matched = PickRole(FarmRole.DesignatedTileWalk, "F-지정물칸이동", "지정 물 칸이 화면 밖이라 이동")
                || (f.CanWantsWater && PickRole(FarmRole.Fill, "F-물채우기", "보이는 물에서 물뿌리개 채우기"))
                || (f.CanWantsWater && PickRole(FarmRole.FillWalk, "F-물칸이동", "기억한 물 칸으로 이동"));
        }
        else if (mode == "harvest")
        {
            matched = PickRole(FarmRole.DesignatedTileWalk, "F-지정칸이동", "지정 수확 칸이 화면 밖이라 이동")
                || PickRole(FarmRole.RootHarvest, "F-큰뿌리제거", "수확 접근을 막는 큰 뿌리 제거")
                || PickRole(FarmRole.Harvest, "F-수확", "다 자란 작물 수확", r => !r.IsFarmWait)
                || PickRole(FarmRole.FieldWalk, "F-밭으로이동", "화면 밖 밭으로 이동")
                || PickFarmWait()
                || PickRole(FarmRole.UncheckedPlotWalk, "F-미확인밭이동", "화면 밖 미확인 밭 확인 이동");
        }
        else
        {
            bool wantAutoFill = f.CanWantsWater
                && (f.DryCount > 0 || f.WaterBareCount > 0 || f.CanWater < P.WaterPerUse || f.AutoFillWater || f.WaterTileCount > 0 || f.WaterKnownCount > 0);
            matched = PickRole(FarmRole.DesignatedTileWalk, "F-지정칸이동", "지정 농사 칸이 화면 밖이라 이동", r => f.IsDesignated || r.IsDesignated)
                || PickRole(FarmRole.RootAuto, "F-큰뿌리제거", "밭 위 큰 뿌리 제거")
                || PickRole(FarmRole.Harvest, "F-수확", "다 자란 작물 수확", r => !r.IsFarmWait)
                || PickPlant()
                || PickSeedFetch()
                || PickRole(FarmRole.PlantOutWalk, "F-심을빈칸이동", "화면 밖 심을 빈 칸으로 이동")
                || PickRole(FarmRole.Water, "F-물주기", "마른 작물·빈 판 땅 물주기")
                || (wantAutoFill && PickRole(FarmRole.Fill, "F-물채우기", "보이는 물에서 물뿌리개 채우기"))
                || (wantAutoFill && PickRole(FarmRole.FillWalk, "F-물칸이동", "기억한 물 칸으로 이동"))
                || PickRole(FarmRole.Hoe, "F-일구기", "시야 내 새 밭 일구기")
                || (f.HasHoe && PickRole(FarmRole.PlanRoomOutWalk, "F-계획일굴칸이동", "화면 밖 계획 일굴 칸으로 이동"))
                || PickRole(FarmRole.GroundFix, "F-바닥고르기", "가방 블록으로 밭 바닥 고르기")
                || PickRole(FarmRole.GroundFixTake, "F-바닥블록꺼내기", "상자에서 바닥 고르기 블록 꺼내기", r => r.Kind == "take")
                || PickRole(FarmRole.GroundFixTake, "F-바닥블록꺼내기", "상자에서 바닥 고르기 블록 꺼내기")
                || PickRole(FarmRole.GroundOutWalk, "F-바닥고르기이동", "화면 밖 바닥 고르기 칸으로 이동")
                || (!f.PlanActive && f.Want > 0 && PickRole(FarmRole.ZoneOnlyWalk, "F-농사구역이동", "지정 농사 구역으로 이동"))
                || (f.Want > 0 && PickRole(FarmRole.BaseHomeWalk, "F-기지복귀", "새 밭을 일구기 위해 기지로 이동"))
                || (!f.SeedsAvail && PickRole(FarmRole.WildSeed, "F-야생씨앗확보", "야생 작물 부수어 씨앗 확보"))
                || PickRole(FarmRole.FieldWalk, "F-밭으로이동", "화면 밖 밭으로 이동")
                || PickRole(FarmRole.UncheckedPlotWalk, "F-미확인밭이동", "화면 밖 미확인 밭 확인 이동");
        }

        index = foundIdx;
        rule = foundRule;
        why = foundWhy;
        tier = foundTier;
        return matched;
    }

    bool HasExcludedEligibleRow(IList<FarmRow> rows, FarmScriptFacts f, FarmScriptParams P, float now, out float minRemaining)
    {
        minRemaining = float.MaxValue;
        bool found = false;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!TryGetDefer(r.ExKey, now, out var ex))
                continue;
            if (!PickFarmAction(rows, f, P, x => ReferenceEquals(x, r), allowFarmWait: true, out _, out _, out _, out _))
                continue;
            float rem = ex.Until - now;
            if (rem < minRemaining) minRemaining = rem;
            found = true;
        }
        return found;
    }
}

public enum FarmGoOutcome
{
    Found,
    Running,
    BudgetExhausted,
    NoRoute,
}

public static class FarmGoRules
{
    public static FarmGoOutcome Classify(bool alreadyRunning, bool outerBudgetExhausted, bool planFound, bool innerCapped)
    {
        if (alreadyRunning) return FarmGoOutcome.Running;
        if (outerBudgetExhausted) return FarmGoOutcome.BudgetExhausted;
        if (planFound) return FarmGoOutcome.Found;
        if (innerCapped) return FarmGoOutcome.BudgetExhausted;
        return FarmGoOutcome.NoRoute;
    }

    public static bool ShouldRecordFail(FarmGoOutcome outcome) => outcome == FarmGoOutcome.NoRoute;
}

// The goal kinds the farm rules run.
public sealed class FarmStepRules
{
    public static readonly FarmStepRules It = new FarmStepRules();
    FarmStepRules() { }

    public bool Owns(GoalKind kind) => kind == GoalKind.Farm;
}
