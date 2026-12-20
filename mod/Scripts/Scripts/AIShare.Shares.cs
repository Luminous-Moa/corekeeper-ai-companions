// What the current member may draw, given other members’ claims and already backed shares.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    // 1-3-3 ①: my put results at each station (AISmelt.PutBackedNow: min(Expected − Taken, out + still to come)) while a smelt take
    // of that result at that station (or with no station named) is still ahead in my plan (running or held); none otherwise (합의 2)
    // a smelt take of output at key (or with no item / station named) is still ahead in my plan, running or held (검수 1 R1: PutBacked's
    // test, also AIShare.BackedAt's for my own share now). steps: the plan's steps (KeepsSteps)
    private static bool PlanTakes(AIPlanQueue st, List<PlanStep> steps, string output, string key)
    {
        if (st == null || !st.Keeps || steps == null) return false;
        for (int i = Math.Max(0, st.KeepsIndex); i < steps.Count; i++)
        {
            var s = steps[i];
            if (s == null || s.Do != "smelt" || s.Mode != "take") continue;
            string item = string.IsNullOrEmpty(s.Item) || s.Item == "null" ? null : s.Item, where = string.IsNullOrEmpty(s.Where) || s.Where == "null" ? null : s.Where;
            if ((item == null || item == output) && (where == null || where == key)) return true;
        }
        return false;
    }
    private static List<ShareBacked> PutBacked(World server, AIPlanQueue st, List<PlanStep> steps)
    {
        var res = new List<ShareBacked>();
        if (!st.Keeps || steps.Count == 0) return res;
        if (SmeltOrderOn) { try { return OrderBacked(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("share: order backed failed (none published)", e); return res; } }   // 공용 용광로 순서 #1
        try
        {
            foreach (var b in AISmelt.PutBackedNow(server))
                if (b.left > 0 && PlanTakes(st, steps, b.output, b.key))
                    res.Add(new ShareBacked { Item = b.output, Where = b.key, Count = b.left, Now = Math.Min(b.left, b.outNow), Why = $"내가 넣은 {b.input}의 결과" });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: put-backed read failed (none published)", e); }
        return res;
    }

    internal static string ClaimsText(string member)
    {
        var e = Registry.Get(member); if (e == null) return "";
        var parts = new List<string>();
        foreach (var c in e.Claims) { int b = 0; foreach (var x in e.Backed) if (x.Item == c.Item) b += x.Count; parts.Add(b > 0 ? $"{c.Item} {c.Count + b}(내가 넣은 것 {b} 포함)" : $"{c.Item} {c.Count}"); }
        foreach (var x in e.Backed) if (!e.Claims.Exists(c => c.Item == x.Item)) parts.Add($"{x.Item} {x.Count}(내가 넣은 것)");
        return string.Join(", ", parts);
    }

    private static string BackedText(string member)
    {
        var e = Registry.Get(member); var parts = new List<string>();
        if (e != null) foreach (var x in e.Backed) parts.Add($"{x.Item} {x.Count}@{x.Where}");
        foreach (var d in Registry.DepositFor(member)) parts.Add($"{d.Item} {d.Count}@{d.Chest}(by {d.By})");
        return string.Join(", ", parts);
    }

    // what I may walk to and take: the walking stock (ReachStockOf — a chest with no way lately left out) less the others' shares
    public static ShareCount Usable(string item) => Usable(item, out _);
    private static ShareCount Usable(string item, out ShareStock stock)
    {
        stock = ReachStockOf(item);
        return Registry.Count(AIAgent.Cur.Name, item, stock, NowMs);
    }
    // Report-only item share evaluation over base chests and this report's frozen furnace reads without mutating execution state.
    internal static ReportItemShare EvaluateReportItemForReport(
        string me,
        string item,
        IList<ReportSmeltStation> stations,
        long nowMs,
        bool includeOutsideBase)
    {
        long ms = nowMs > 0 ? nowMs : NowMs;
        bool orderOn = SmeltOrderOn;
        var chestStock = Board.ChestStockOf(item, BoardBase, ChestNoWay);
        var st = AIPlanner.Cur.Plan;
        List<PlanStep> steps = !orderOn && st != null && st.Keeps ? st.KeepsSteps() : null;
        return AIShareClaims.EvaluateReportItemShare(
            Registry,
            chestStock,
            stations,
            me,
            item,
            ms,
            orderOn,
            orderOn ? Order : null,
            orderOn ? (Func<SmeltOrderEntry, SmeltLineState>)OrderStateOf : null,
            (key, output, pending, outN) => AISmelt.PeekTransitForReport(key, output, pending, outN, ms),
            !orderOn ? (Func<string, string, int, int, int, (bool mine, int left, int outNow)>)((key, output, outN, pending, inProc) =>
                AISmelt.PutBackedOffForReport(key, output, outN, pending, inProc, steps != null && PlanTakes(st, steps, output, key))) : null,
            includeOutsideBase: includeOutsideBase);
    }

    // Computes world_facts v4 smelt.usable and caches per-item share evaluations for team.shared using one fixed report clock.
    internal static Dictionary<string, SmeltUsablePair> CaptureSmeltUsable(
        IList<SmeltStationFact> stations,
        long nowMs,
        out Dictionary<string, ReportItemShare> evaluatedOut,
        IReadOnlyDictionary<string, BaseFurnaceReportState> baseFurnaces = null)
    {
        long ms = nowMs > 0 ? nowMs : NowMs;
        string me = AIAgent.Cur?.Name ?? "";
        bool orderOn = SmeltOrderOn;
        var reportStations = AIShareClaims.StationsFromFacts(stations);
        var baseFallback = Board.ReportBaseFurnaceStations(BoardBase, baseFurnaces);
        if (baseFallback.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < reportStations.Count; i++) seen.Add(reportStations[i].Key);
            for (int i = 0; i < baseFallback.Count; i++)
                if (seen.Add(baseFallback[i].Key)) reportStations.Add(baseFallback[i]);
        }
        var st = AIPlanner.Cur.Plan;
        List<PlanStep> steps = !orderOn && st != null && st.Keeps ? st.KeepsSteps() : null;
        evaluatedOut = new Dictionary<string, ReportItemShare>(StringComparer.Ordinal);
        return AIShareClaims.ComputeReportSmeltUsable(
            Registry,
            it => Board.ChestStockOf(it, BoardBase, ChestNoWay),
            reportStations,
            me,
            ms,
            orderOn,
            orderOn ? Order : null,
            orderOn ? (Func<SmeltOrderEntry, SmeltLineState>)OrderStateOf : null,
            (key, output, pending, outN) => AISmelt.PeekTransitForReport(key, output, pending, outN, ms),
            !orderOn ? (Func<string, string, int, int, int, (bool mine, int left, int outNow)>)((key, output, outN, pending, inProc) =>
                AISmelt.PutBackedOffForReport(key, output, outN, pending, inProc, steps != null && PlanTakes(st, steps, output, key))) : null,
            (item, err) => AIPlayerSpikeMod.LogError($"planner: smelt usable share error for {item}: {err}", null),
            evaluatedOut: evaluatedOut);
    }

    // what a recipe button may draw from the chests beside it (no walk): the stock as it is less the others' shares
    public static ShareCount UsableNear(string item) => Registry.Count(AIAgent.Cur.Name, item, StockOf(item), NowMs);
    // R7 (dev-3a 알림 3, impl-5-share-review 7): another member (in the registry now) holds some of item — any claim of it (earlier
    // or later than mine: the order is the counts' business, Usable), a backed share (its put results while its plan takes them),
    // what was deposited for it, or a take of it on its way (InFlight, 10 s). Not what someone carries for an owner (that is in
    // the counts as the owner's coming backed share, B2). The same test the plan walk and the craft button use (AIPlanShare.HeldByOthers).
    public static bool HeldByOthers(string item) => AIPlanShare.HeldByOthers(Registry, AIAgent.Cur.Name, item, NowMs);

    // 2-2: the backed shares of item at a station (mine / the others', there now / still to come)
    // 공용 게시 틈: my own share there is read from my put record and my look now (AIShareClaims.MineFresh) when I have a put record of it
    // there and my running plan still takes it (검수 1 R1: not 'my last publish held one') — the take checks before this tick's publish
    public static void BackedAt(string item, string where, out int myNow, out int myComing, out int othersNow, out int othersComing)
    {
        Registry.BackedAt(AIAgent.Cur.Name, item, where, out myNow, out myComing, out othersNow, out othersComing);
        // 공용 용광로 순서 #3: the book read now by my look (mine and the others' Here + Away)
        if (SmeltOrderOn && M.Server != null && M.Server.IsCreated && AISmelt.OrderLook(M.Server, where, item, out int oN, out int oP, out int oI))
        { var oa = OrderAlloc(where, item, oN, oP, oI); myNow = oa.MineNow; myComing = oa.MineComing; othersNow = oa.OthersNow; othersComing = oa.OthersComing; return; }
        var m = M; var st = AIPlanner.Cur.Plan;
        if (m.Server == null || !m.Server.IsCreated || !st.Active) return;
        bool mine = AISmelt.PutBackedAt(m.Server, where, item, out int left, out int outNow) && PlanTakes(st, st.Steps(), item, where);
        AIShareClaims.MineFresh(mine, left, outNow, ref myNow, ref myComing);
    }
    // 검수 1 G2: my Now there as my last publish has it (what the pool already left out — SmeltTakeFresh.Of's myNowPublished)
    public static int MyPublishedNow(string item, string where) { Registry.BackedAt(AIAgent.Cur.Name, item, where, out int n, out _, out _, out _); return n; }
    // 2-4: a take sent at a station (counted against the others until seen or 10 s) / seen
    public static void TakeSent(string item, string where, int n) => Registry.NoteSent(AIAgent.Cur.Name, item, where, n, NowMs);
    public static void TakeSeen(string where) => Registry.Confirmed(AIAgent.Cur.Name, where);

    // Walk마다 새로 복사 (design.md 1-7): a fresh budget per walk
    // 검수 impl-1 B6: planSource — the plan being walked (default the running one); my claims of another plan give no place in the order
    public static ShareBudget Budget(IEnumerable<string> items, string planSource = null) => Registry.Budget(AIAgent.Cur.Name, items, ReachStockOf, NowMs, planSource ?? AIPlanner.Cur.Plan.Source ?? "", StockOf);   // Near pocket: the stock as it is (a button draws beside a station without walking)

    private static HashSet<(int, int)> NoWaySet(IList<StockChest> chests)
    {
        var set = new HashSet<(int, int)>();
        if (chests != null) foreach (var c in chests) if (c != null && c.Way.NoWay) set.Add((c.X, c.Y));
        return set;
    }

    public static ShareBudget BudgetReadOnly(IEnumerable<string> items, IList<StockChest> chests, IList<ShareBase> bases, Func<ShareBase, float, float, bool?> area, string planSource = null) =>
        AIShareBoard.ReadBudget(Registry, Board, AIAgent.Cur.Name, items, bases, NoWaySet(chests), NowMs, planSource ?? AIPlanner.Cur.Plan.Source ?? "", area);

    // M4 (1-8, §11 N-2): the caller passes Bag = bag − OwedCount(item) and (impl-5-share-review S1) NearOutside = NearChests −
    // NearShared(item, station x, y, NearChests); an empty list = press
    public static List<DrawShort> ChestDrawCheck(IList<DrawNeed> needs) => AIShareRules.ChestDrawCheck(needs, UsableNear);
    // M4 (1-8, 커밋 7): a take out of a chest at (cx, cy) holding inChest of item — how many of want I may take (others' claims and
    // backed shares left out). A chest outside the shared base or one the board does not know is outside the shares (want);
    // nothing of it held by another: want. why: the words when cut (said in the log once).
    public static int ChestTakeAllowed(string item, int cx, int cy, int inChest, int want, out string why, bool record = true, bool ignoreNoWay = false)
    {
        why = null;
        if (want <= 0 || string.IsNullOrEmpty(item)) return want;
        string where = $"chest:{cx},{cy}";
        var bc = InSharedBase(cx, cy) && HeldByOthers(item) ? Board.OpenedAt(cx, cy) : null;
        if (bc == null) { if (record) M.TakeCut.Note(item, where, null, 0); return want; }
        // 검수 impl-2 B-3: what the chest holds beyond the board's count of it there is outside the shares (always mine)
        int boardN = bc.Items.TryGetValue(item, out int bn) ? bn : 0;
        // 실기 1판 D1: what I took out of it myself that the board does not show yet is no more mine to take (it was counted once)
        int unseen = record ? Registry.UnseenChestTake(AIAgent.Cur.Name, item, bc.Key, boardN, NowMs)
            : Registry.UnseenChestTakeReadOnly(AIAgent.Cur.Name, item, bc.Key, boardN, NowMs);
        int gone = AIShareRules.MineGone(inChest, boardN, unseen);
        var shareCount = ignoreNoWay ? Registry.Count(AIAgent.Cur.Name, item, StockOf(item), NowMs) : Usable(item);
        int allowed = AIShareRules.ChestTakeCap(item, want, inChest, boardN, shareCount, out var s, unseen);
        if (!record) return allowed;
        M.TakeCut.Note(item, where, s, s == null ? 0 : NowMs);
        if (s == null) return want;
        why = $"공용: 남의 계획 몫이라 꺼내지 않음 — chest:{cx},{cy}의 {item} {want}개 중 {s.Short}개(남의 계획 몫 {s.OthersHeld}), 꺼낼 수 있는 수 {allowed}{(gone > 0 ? $" — 방금 내가 꺼낸 {gone}개는 게시판에 아직 없어 내 몫에서 뺌" : "")}";
        if (M.Said.Add("take:" + why)) { if (M.Said.Count > 64) M.Said.Clear(); AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: {why}"); }
        return allowed;
    }
    // Read-only shared quota lookup for report capture; never mutates M.TakeCut, Registry._chestTakes, or M.Said.
    internal static void ChestShareInfoReadOnly(string item, int cx, int cy, out bool shared, out int boardN, out int mineUnseen, out int mineChestNow)
    {
        shared = false; boardN = 0; mineUnseen = 0; mineChestNow = 0;
        if (string.IsNullOrEmpty(item)) return;
        var bc = InSharedBase(cx, cy) && HeldByOthers(item) ? Board.OpenedAt(cx, cy) : null;
        if (bc == null) return;
        shared = true;
        boardN = bc.Items.TryGetValue(item, out int bn) ? bn : 0;
        mineUnseen = Registry.UnseenChestTakeReadOnly(AIAgent.Cur.Name, item, bc.Key, boardN, NowMs);
        mineChestNow = Usable(item).MineChestNow;
    }
    // a share cut of item was seen since sinceMs (unix ms): where and the others' share there then
    public static bool TakeCutSince(string item, long sinceMs, out string where, out int othersHeld)
        => M.TakeCut.Since(item, sinceMs, out where, out othersHeld);

    // M4 (1-8, 커밋 7): the material units a smelt press at the station (sx, sy) may use — the bag (less what is owed to others), the
    // near units outside the shares and what I may use of the shared ones; why: the short words when that is under needUnits.
    // Nothing of it held by another and nothing owed: bag + near as before.
    public static long PressAvailable(string input, int sx, int sy, int bag, int near, int needUnits, out string why)
    {
        why = null;
        long all = (long)Math.Max(0, bag) + Math.Max(0, near);
        if (string.IsNullOrEmpty(input)) return all;
        int owed = OwedCount(input);
        if (owed <= 0 && !HeldByOthers(input)) return all;
        var n = new DrawNeed { Item = input, Need = needUnits, Bag = Math.Max(0, bag - owed), NearChests = Math.Max(0, near), NearOutside = Math.Max(0, near - NearShared(input, sx, sy, near)) };
        var c = UsableNear(input);
        long avail = AIShareRules.DrawAvailable(n, c);
        if (avail < needUnits) { var s = AIShareRules.ChestDrawCheck(new List<DrawNeed> { n }, _ => c); if (s.Count > 0) why = "공용: 남의 계획 몫이라 쓰지 않음 — " + AIShareRules.DrawShortText(s) + (owed > 0 ? $"(가방의 {input} 중 맡길 남의 몫 {owed}개 뺌)" : ""); }
        return avail;
    }
}
