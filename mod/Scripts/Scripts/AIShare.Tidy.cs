// The tidy gate and the bag rows offered for a tidy or a chest placement.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    // 5-2 (커밋 9): the tidy store steps (kind tidy) — one per bag item with something over the plan's need ('남는 자원', the one
    // table AIShareRules.KeepInBag): "store <item> keep=<plan need + kept + owed> chest:x,y" into the deposit chest of that item.
    // trigger "T1" (the plan's last step ended well; rest empty: nothing later needs it) or "T2" (before a step that leaves the base;
    // rest = the steps from it). The plan need is what later steps take from the bag (the share walk record of this plan,
    // LaterBagUse — a record from an earlier step counts more, so more stays) and later total gather / craft counts; an item a step
    // of unknown cost may use stays (UnknownNeed, I5); an item whose tidy store failed in this plan is left out (M5, TidyFailed).
    // T2 with no walk record of this plan: none (what later steps need is not known). No chest for an item: none for it and an
    // event once (G4). The caller (dev-3a's queue) decides when and puts them in as kind tidy; it checks the base (TidyRadius).
    // §11 여러 기지 ("파밍 재료는 본 기지에서"): only at the main base — the caller checks InMainBase; the chests are the main base's.
    public static List<PlanStep> TidySteps(IList<PlanStep> rest, string trigger)
    {
        var res = new List<PlanStep>(); var m = M; string me = AIAgent.Cur.Name;
        if (!m.Placed || m.Server == null) return res;
        var st = AIPlanner.Cur.Plan; string source = st.Source ?? "";
        var walk = m.Walk != null && m.Walk.PlanSource == source ? m.Walk : null;
        if (trigger == "T2" && walk == null) { AIPlayerSpikeMod.Log($"SHARE {me}: T2 tidy not put in — no walk record of {source} (what later steps need is not known)"); return res; }
        var restL = rest ?? new List<PlanStep>();
        var w = m.Server; var p = m.Player;
        bool on = AITestSwitches.ChestSortActive;   // 안 쓰는 물건 정리 X1 (design 2-1 · 2-3): the on table, the LLM's stash (off: as before)
        // 사용자 결정 D-K5b (live-k5/cause.md 3-4 (나)): T1 keeps in the bag what this plan's take steps took out — the steps done
        // and the one that just ended (T1 runs right after it, AIPlanner.ShareAfterDone); more of the item than that, and what no
        // take of the plan brought, is tidied as before
        Dictionary<string, int> taken = null;
        if (trigger == "T1") taken = TidyBagNeeds.Taken(st, includeCurrent: true);
        if (on && trigger == "T2") taken = TidyBagNeeds.Taken(st, includeCurrent: false);   // 안 쓰는 물건 정리 고침 1 (검수 하-3, design 2-3 '지킴은 모든 때에 같음'): T2 keeps this plan's takes too
        var kept = new List<string>();
        var needs = new TidyBagNeeds(restL, trigger == "T1" ? null : walk, taken);
        var items = ReadTidyItems(w, p, needs, on, keepCarried: true, keepWiden: trigger == "T1", kept: kept);
        if (kept.Count > 0) AIPlayerSpikeMod.Log($"SHARE {me}: tidy T1 keeps what this plan took out: {string.Join(", ", kept)}");
        if (on && trigger == "T1") { Bag.T1Kept = taken != null && taken.Count > 0 ? new Dictionary<string, int>(taken, StringComparer.Ordinal) : null; Bag.T1KeptSource = source; }   // 가방 남김 실기 D3: the next T3 keeps them too (재검수 3: this plan's)
        // 안 쓰는 물건 정리 X2 (design 2-9, 검수 H1 · 재검수 R3-1): an LLM plan's T1 does not put the deferred defaults (torch, Special — foretold in
        // plan_done instead); a host plan's T1 does (its end report has no tidy_ask); T2 always
        var at = trigger != "T1" ? AIShareRules.TidyAt.T2 : AIPlanRules.IsHostTrigger(AIPlanner.Cur.PlanTrigger) ? AIShareRules.TidyAt.T1Host : AIShareRules.TidyAt.T1;
        if (on) StashOn(items, source, at, trigger);
        AppendTidySteps(res, w, p, items, source, at, trigger);
        if (res.Count > 0) AIPlayerSpikeMod.Log($"SHARE {me}: tidy {trigger}: {string.Join(" → ", res.ConvertAll(x => x.Text))}");
        return res;
    }
    // Judge calls this forecast only for active chest sorting.
    private static List<TidyItem> ChestTidyItems(World w, Entity p, IList<PlanStep> rest, Dictionary<string, int> taken)
    {
        var items = ReadTidyItems(w, p, new TidyBagNeeds(rest, null, taken), on: true, keepCarried: true);
        StashOn(items, AIPlanner.Cur.Plan.Source ?? "", AIShareRules.TidyAt.T2, null);
        return items;
    }

    private static List<(int id, int n)> AvailWallBagOf(Dictionary<ObjectID, int> rawBag, string me, bool keepCarried)
    {
        var res = new List<(int id, int n)>();
        foreach (var kv in rawBag)
        {
            if (kv.Value <= 0) continue;
            var info = PugDatabase.GetObjectInfo(kv.Key, 0);
            if (info == null || info.tileType != PugTilemap.TileType.wall) continue;
            int avail = kv.Value - (keepCarried ? AIBasePlan.Carried(me, kv.Key.ToString()) : 0);
            if (avail > 0) res.Add(((int)kv.Key, avail));
        }
        return res;
    }

    // Returns available wall blocks in the main bag (minus carried reserves) for DigFillDebt KeepCounts and Rows.
    internal static List<(int id, int n)> AvailWallBag(World w, Entity p, bool keepCarried = true)
        => AvailWallBagOf(TidyBag(w, p, false), AIAgent.Cur?.Name ?? "", keepCarried);

    private static List<TidyItem> ReadTidyItems(World w, Entity p, TidyBagNeeds needs, bool on, bool keepCarried,
        bool keepWiden = false, List<string> kept = null)
    {
        var items = new List<TidyItem>();
        string me = AIAgent.Cur.Name;
        var rawBag = TidyBag(w, p, on);
        var availWallBag = AvailWallBagOf(rawBag, me, keepCarried);
        string widNow = AIPlayerSpikeMod.WorldIdNow;
        bool debtReady = !string.IsNullOrEmpty(widNow) && AIDigFillDebtBook.EnsureWorld(widNow, UnityEngine.Time.realtimeSinceStartup);
        Dictionary<int, int> debtKeep;
        if (debtReady)
        {
            debtKeep = DigFillDebt.Of(AIAgent.Cur?.Id ?? "").KeepCounts(availWallBag);
        }
        else
        {
            // While the world's debt book is unconfirmed or unreadable, hold wall blocks from chest tidy so needed refill blocks are not stored away.
            debtKeep = new Dictionary<int, int>(availWallBag.Count);
            foreach (var wb in availWallBag)
                if (wb.n > 0) debtKeep[wb.id] = (debtKeep.TryGetValue(wb.id, out int cur) ? cur : 0) + wb.n;
        }
        int widenLeft = -1, fillLeft = -1;   // crossfill X6: the 200 fill blocks shared over the bag's fill blocks
        foreach (var kv in rawBag)
        {
            var row = TidyRowOf(w, kv, me, needs, on, keepCarried, keepWiden, kept, debtKeep, ref widenLeft, ref fillLeft);
            if (row != null) items.Add(row);
        }
        return items;
    }

    // One bag item's tidy row (null: all of it is carried for the plan — nothing of it is free to put).
    private static TidyItem TidyRowOf(World w, KeyValuePair<ObjectID, int> kv, string me, TidyBagNeeds needs, bool on, bool keepCarried, bool keepWiden,
        List<string> kept, Dictionary<int, int> debtKeep, ref int widenLeft, ref int fillLeft)
    {
        string it = kv.Key.ToString();
        int available = kv.Value - (keepCarried ? AIBasePlan.Carried(me, it) : 0);
        if (keepCarried && available <= 0) return null;
        var row = needs.Row(it, on ? KindOn(w, kv.Key) : KindOf(w, kv.Key), available, OwedAll(it), out int took);
        if (keepWiden) row.PlanNeed += AIBaseWiden.KeepShare(AIBasePlan.WidenKeep(me, kv.Key), available, ref widenLeft);
        if (AIFillCrossGame.IsFillBlock(kv.Key)) row.FillKeep = AIBlockCarry.KeepShare(available, ref fillLeft);   // crossfill X6 (4-2): every tidy; the stash wins (KeepOf)
        if (debtKeep.TryGetValue((int)kv.Key, out int dk) && dk > 0) row.DebtKeep = dk;
        if (took > 0 && kept != null) kept.Add($"{it} {Math.Min(took, available)}");
        return row;
    }

    // ReadTidyItems for a reader that may change nothing (the base quick stack's judgement): the same rows of the same bag, with
    // the refill debts read as they are loaded now — the debt book is not loaded, synced, retried or written, and no member's
    // book is made. Not loaded for this world: every wall block is held, as ReadTidyItems holds them while the book is unconfirmed.
    private static List<TidyItem> ReadTidyItemsReadOnly(World w, Entity p, TidyBagNeeds needs)
    {
        var items = new List<TidyItem>();
        string me = AIAgent.Cur.Name;
        var rawBag = TidyBag(w, p, true);
        var walls = AvailWallBagOf(rawBag, me, true);
        var held = new Dictionary<int, int>(walls.Count);
        if (AIDigFillDebtBook.LoadedNow(AIPlayerSpikeMod.WorldIdNow))
        {
            var debt = DigFillDebt.Peek(AIAgent.Cur?.Id ?? "");
            if (debt != null) held = debt.KeepCounts(walls);
        }
        else
            foreach (var wb in walls) if (wb.n > 0) held[wb.id] = (held.TryGetValue(wb.id, out int cur) ? cur : 0) + wb.n;
        int widen = -1, fill = -1;
        foreach (var kv in rawBag)
        {
            var row = TidyRowOf(w, kv, me, needs, true, true, false, null, held, ref widen, ref fill);
            if (row != null) items.Add(row);
        }
        return items;
    }

    private static void AppendTidySteps(List<PlanStep> res, World w, Entity p, List<TidyItem> items,
        string source, AIShareRules.TidyAt at, string label)
    {
        var main = AIShareBases.Main(SharedBases());
        foreach (var t in AIShareRules.TidyPlan(items, M.Tidy.FailedFor(source), at))
        {
            var spot = TidyChest(w, p, main, t);
            if (spot == null) continue;
            res.Add(new PlanStep("store", t.Item, 0, spot.Key, keep: t.Keep));
        }
        if (AITestSwitches.ChestSortActive) res.AddRange(AIPlanner.UnusedSteps(w, p, label, M.Tidy.FailedFor(source)));   // 안 쓰는 물건 정리 X7a (5-1): the marked gear, slot by slot
    }

    // 5-1: the surplus table's kind of a bag item — the same split as AIBase.StorableKind (a storable material / block), a torch, a
    // seed, food (heals, not a potion), a healing item; anything else stays in the bag (Other: -1)
    private static ShareKind KindOf(World server, ObjectID id)
    {
        string n = id.ToString();
        if (AIShareRules.KeepAlways(n, PugDatabase.GetObjectInfo(id, 0)?.objectType.ToString())) return ShareKind.Other;   // 실기 1판 D5
        if (AIBase.StorableKind(server, id, 0)) { var info = PugDatabase.GetObjectInfo(id, 0); return info != null && info.objectType == ObjectType.PlaceablePrefab ? ShareKind.Block : ShareKind.Material; }
        if (n.Contains("Torch")) return ShareKind.Torch;
        if (AIFarm.IsSeed(server, id)) return ShareKind.Seed;
        if (!string.IsNullOrEmpty(AIItems.HealInfo(server, id, 0))) return n.Contains("Potion") || n.Contains("Salve") || n.Contains("Bandage") ? ShareKind.Healing : ShareKind.Food;
        return ShareKind.Other;
    }
    // Every tidy path selects healthy chests (maxRank=0) and suppresses StorageTidyNoChest when chests exist but were rank-excluded.
    private static ShareChestSpot TidyChest(World w, Entity p, ShareBase main, TidyPut item)
    {
        if (!Enum.TryParse(item.Item, out ObjectID id)) return null;
        var m = M;
        bool skippedByRank = false;
        var spot = DepositChestIn(w, p, id, m.X, m.Y, main, maxRank: 0, onRankSkipped: v => skippedByRank = v);
        string key = "tidy-nochest:" + item.Item;
        if (spot != null) m.Said.Remove(key);
        else if (skippedByRank)
        {
            AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: tidy chest for {item.Item} {item.Put} skipped (only failed/blocked chests available)");
        }
        else if (m.Said.Add(key))
        {
            AIPlanner.AddEventRecord(EventRecord.StorageTidyNoChest(item.Item, item.Put, AIShareBases.WordOf(SharedBases(), main)), force: false);
            AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: no tidy chest for {item.Item} {item.Put}");
        }
        return spot;
    }

    // Records a failed tidy store; WalkBlocked retries up to ShareTidyGate.MaxWalkRetries before excluding the item from this plan.
    public static void TidyFailed(string planSource, string item, ErrandFailKind errandFail = ErrandFailKind.Other)
    {
        bool excluded = M.Tidy.Failed(planSource, item, errandFail);
        AIPlayerSpikeMod.Log(excluded
            ? $"SHARE {AIAgent.Cur.Name}: tidy failed for {item} ({planSource}); left out of this plan's tidy"
            : $"SHARE {AIAgent.Cur.Name}: tidy walk blocked for {item} ({planSource}); retry allowed ({M.Tidy.WalkRetriesOf(planSource, item)}/{ShareTidyGate.MaxWalkRetries})");
    }
}
