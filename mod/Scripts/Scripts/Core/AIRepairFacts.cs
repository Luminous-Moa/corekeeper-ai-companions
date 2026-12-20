// AIRepairFacts — unusedfix-8c (2026-11-20, sim-repair.md V1, 사용자 결정 '수리대는 늘 있다고 보고, 들고 다니는 경우도'): the repair facts of
// one broken piece, said beside 부서짐 in three places — the tidy_ask gear lines (AIUnusedGear, under the unused switch), the gear_broken alert
// (AIGearWear.AlertText) and me.gear (AIGearWear.RoleSummary) — facts only, no rule. Unity-free (core-tests UF8C-R).
//   cost   the ScrapPart a broken one takes, as maintain_options counts it (AIMaintenance.RepairCostOf: the game's cost at the known station,
//          else the formula at the piece's own level — an upgraded piece costs more; 중-2); the knowledge graph's base repairScrapPartsFull
//          (AIGearWords.Repair) only when neither reads (PickCost) — not known: no facts
//   have   the ScrapPart this member has, split as maintain_options says it (AIMaintenance.ScrapHad): the bag (what maintain repair spends),
//          its chest share (상자 몫: what it may walk to and take of the shared chests, AIShare.Usable's chest part), its graves —
//          "(가방 2·상자 몫 10·무덤 3)", the graves left out when none (Have: one form for me.gear, the station's build and maintain_options)
//   where  a repair station it saw that stands there (AIMaintenance.RepairStationKnown, the nearest): "수리대 station:SalvageAndRepairStation@x,y
//          앎"; else one in its bag: "수리대 가방에 있음(놓고 수리)" (maintain repair works at a placed station: AIMaintenance takes no carried
//          one — place it first); else the station's recipe with what it has: "수리대 짓기 Wood 5(가방 12·상자 몫 9)·CopperBar 5(가방 5·상자 몫 0)"
// The words: "수리: 폐품 조각 1(가방 2·상자 몫 4) · 수리대 station:SalvageAndRepairStation@-80,33 앎".
using System;
using System.Collections.Generic;

public sealed class RepairCtx
{
    public int ScrapBag, ScrapShared, ScrapGraves;   // the bag (maintain repair spends this), its chest share (상자 몫), its graves
    public string StationKey = "";              // a known standing station ("station:SalvageAndRepairStation@x,y"; "" none)
    public bool StationInBag;                   // a SalvageAndRepairStation item in the bag
    public List<(string Item, int Need, int Bag, int Share)> Build = new List<(string, int, int, int)>();   // the station's recipe with what it has (the bag, its chest share)
}

public static class AIRepairFacts
{
    public const string Head = "수리: ";
    public const string ScrapItemName = "ScrapPart";
    public static string StationKey(int x, int y) => $"station:SalvageAndRepairStation@{x},{y}";
    public const string InBagWords = "가방에 있음(놓고 수리)";   // unusedfix-8d: the same words in maintain_options (12-6)

    // "" when the cost is not known (or no context)
    public static string Words(int cost, RepairCtx c)
    {
        if (cost <= 0 || c == null) return "";
        string where = c.StationKey != "" ? $"수리대 {c.StationKey} 앎"
            : c.StationInBag ? "수리대 " + InBagWords
            : c.Build.Count > 0 ? "수리대 짓기 " + string.Join("·", c.Build.ConvertAll(b => $"{b.Item} {b.Need}({Have(b.Bag, b.Share, 0)})"))
            : "";
        return $"{Head}폐품 조각 {cost}({Have(c.ScrapBag, c.ScrapShared, c.ScrapGraves)})" + (where == "" ? "" : " · " + where);
    }

    // what it has of one item, one form everywhere: "가방 2·상자 몫 10·무덤 3" — the bag and the chest share always (상자 몫: AIShare.Usable's
    // chest part, the shared chests it may walk to and take), the graves when there are some or graveAlways (maintain_options says 무덤 0 too)
    public static string Have(int bag, int share, int graves, bool graveAlways = false) =>
        $"가방 {Math.Max(0, bag)}·{AIStockScope.MineChestLabel} {Math.Max(0, share)}" + (graves > 0 || graveAlways ? $"·무덤 {Math.Max(0, graves)}" : "");
    // the cost: maintain_options' count (the game's or the formula at the piece's level) first, the knowledge graph's base only when that is not read
    public static int PickCost(int counted, int graphBase) => counted > 0 ? counted : graphBase;
    // unusedfix-8c (사용자 결정 나, 2026-11-20): a maintain repair short of ScrapPart in the bag takes the shortfall from the shared chests it may use
    // first (as smelt put pulls its material). The chests: (key, tile, ScrapPart seen there, what it may take — AIInventory.ShareTakeCap: another
    // member's share and a reserved one stay), nearest the station first, then nearest the member. Take: the first chest it may take from and how
    // many (no more than the shortfall); Total: what all those chests give; Still: what stays short after them (0: enough)
    public struct ScrapChest
    {
        public string Key;
        public int X, Y, Seen, May;
        public long OpenedUnix;
        public bool Live, NoWay;
        public void Note(ChestBlocks blocks, ChestBlock block) =>
            blocks.Note(X, Y, ScrapItemName, Seen, Seen > 0 ? May : -1, OpenedUnix, Live, block);
    }
    public struct ScrapPlan
    {
        public string TakeKey;
        public int TakeX, TakeY, Take, Total, Still, Seen;
        public bool Unknown;
        public List<ScrapChest> Order;
    }
    // usableCap (unusedfix-8d): what it may use of the shared stock (maintain_options' 공용; -1 no cap) — Total and each take no more than that
    public static ScrapPlan PlanScrap(IList<ScrapChest> chests, int shortBy, int stationX, int stationY, int meX, int meY, int usableCap = -1)
    {
        var plan = new ScrapPlan { TakeKey = "", Still = Math.Max(0, shortBy), Order = new List<ScrapChest>() };
        if (chests == null || shortBy <= 0) return plan;
        var l = plan.Order;
        foreach (var c in chests)
        {
            if (c.Seen < 0) { plan.Unknown = true; continue; }
            plan.Seen += c.Seen;
            if (c.May > 0 && c.Seen > 0) l.Add(c);
        }
        long D(int ax, int ay, int bx, int by) => (long)(ax - bx) * (ax - bx) + (long)(ay - by) * (ay - by);
        l.Sort((a, b) => { int d = D(a.X, a.Y, stationX, stationY).CompareTo(D(b.X, b.Y, stationX, stationY)); return d != 0 ? d : D(a.X, a.Y, meX, meY).CompareTo(D(b.X, b.Y, meX, meY)); });
        foreach (var c in l) plan.Total += Math.Min(c.May, c.Seen);
        if (usableCap >= 0) { plan.Total = Math.Min(plan.Total, usableCap); for (int i = 0; i < l.Count; i++) { var c = l[i]; c.May = Math.Min(c.May, usableCap); l[i] = c; } l.RemoveAll(c => c.May <= 0); }
        if (l.Count > 0) { plan.TakeKey = l[0].Key; plan.TakeX = l[0].X; plan.TakeY = l[0].Y; plan.Take = Math.Min(shortBy, Math.Min(l[0].May, l[0].Seen)); }
        plan.Still = Math.Max(0, shortBy - plan.Total);
        return plan;
    }
    public static ChestBlock ScrapBlock(ScrapPlan plan, IList<ScrapChest> chests, int firstShortBy, bool routeLimited, ChestBlocks refused, long now, bool? basesConfirmed = null)
    {
        bool shortStock = plan.Seen < firstShortBy;
        foreach (var c in chests)
        {
            if (plan.Total >= firstShortBy && c.May > 0) continue;
            var fact = c.Seen < 0 ? ChestBlock.Unknown("내용 미확인")
                : c.Seen == 0 ? new ChestBlock(StepWhy.NotInChest, $"{ScrapItemName} 없음")
                : routeLimited && c.NoWay ? new ChestBlock(StepWhy.ChestNoWay, "가는 길이 없어 사용 가능량에서 제외", true)
                : shortStock ? new ChestBlock(StepWhy.MaterialShort, "확인한 수량 부족")
                : new ChestBlock(StepWhy.ShareShort, c.May <= 0 ? "내 몫 없음" : "상자에서 쓸 수 있는 총량 부족");
            var sample = c;
            sample.May = Math.Min(c.May, plan.Total);
            sample.Note(refused, fact);
        }
        var summary = refused.Summary(false, "공용 상자", now);
        bool unknownBase = basesConfirmed == false;
        if (chests.Count == 0)
            return basesConfirmed == true ? new ChestBlock(StepWhy.MaterialShort, "공용 기지 상자 없음 · 폐품 조각 부족") : summary;
        if ((plan.Unknown || unknownBase) && plan.Seen == 0)
            return summary.Kind == StepWhy.ChestUnknown ? summary : ChestBlock.Unknown(summary.Words + " · 미확인 공용 기지 있음");
        string words = $"{summary.Words} · 쓸 수 있는 내 몫 합계 {plan.Total}개";
        if (!shortStock) return summary.WithWords(words);
        words += $" · 확인한 재고로는 {firstShortBy - plan.Seen}개 모자람";
        return (plan.Unknown || unknownBase)
            ? ChestBlock.Unknown(words + (unknownBase ? " · 미확인 공용 기지 있음" : ""))
            : new ChestBlock(StepWhy.MaterialShort, words);
    }
    public static bool NeedsMaterials(ChestBlock block) => block == null || block.Kind == StepWhy.MaterialShort;
    public static string FetchWords(int take, string chest, int shortBy) => $"수리에 쓸 폐품 조각 {take}개를 공용 상자 {chest}에서 꺼냄(가방에 {shortBy}개 더 필요)";
    // Computes first-item and combined-queue ScrapPart shortfalls against current bag stock.
    public static void BatchScrapNeed(IList<int> remainingCosts, int bagScrap, out int firstNeeded, out int totalNeeded, out int firstShortBy, out int totalShortBy)
    {
        firstNeeded = 0;
        totalNeeded = 0;
        if (remainingCosts != null && remainingCosts.Count > 0)
        {
            firstNeeded = Math.Max(0, remainingCosts[0]);
            for (int i = 0; i < remainingCosts.Count; i++) totalNeeded += Math.Max(0, remainingCosts[i]);
        }
        int have = Math.Max(0, bagScrap);
        firstShortBy = Math.Max(0, firstNeeded - have);
        totalShortBy = Math.Max(0, totalNeeded - have);
    }
    // 재검수 하-a3: what tidy keeps for the active repair goal — its ScrapPart cost while a real maintenance repair goal of that revision is open; 0 otherwise
    public static int KeepFor(bool maintenanceGoal, string mode, bool sameRevision, int need) => maintenanceGoal && mode == "repair" && sameRevision && need > 0 ? need : 0;

    // unusedfix-8d (합본 ⑩ 실기 900c55a4 live-result.md 0절 · R1: the repair goal closed on the scrap take, 4/4): the life selection a scrap
    // take row carries — not the repair's (its work is no repair work: with the repair's selection on it, AILife.Ended recorded the take's confirmed
    // work, 1 ScrapPart, as the repair's 1 of 1 and AIMaintenance.GoalDone closed the goal). code-review-8d 중-1 · 하-1: a selection of its own —
    // inventory / take ScrapPart, not the goal's (MatchesGoal false: LifeProgress.Record takes nothing, RequestSatisfied never true) — so the row is
    // still a life row for the tree-only rule (an open life list keeps it) and a failed take reaches the life list's failure handling (close the
    // list, tell the upper LLM after repeats); only the repair's own result (its durability seen changed) completes the goal
    public static LifeSelection FetchLife(LifeSelection repair, int take)
        => repair == null ? null : new LifeSelection { Branch = "inventory", Mode = "take", Item = "ScrapPart", RequestedCount = Math.Max(1, take), OfferedCount = Math.Max(1, take), GoalRevision = repair.GoalRevision, Goal = null, MatchesGoal = false };
    // a note in brackets with the repair facts after it: ("", r) → "(r)"; (n, r) → "(n; r)"; (n, "") → "(n)"; ("", "") → ""
    public static string Bracket(string note, string repair)
    {
        string inner = string.IsNullOrEmpty(note) ? repair ?? "" : string.IsNullOrEmpty(repair) ? note : note + "; " + repair;
        return inner == "" ? "" : "(" + inner + ")";
    }
}
