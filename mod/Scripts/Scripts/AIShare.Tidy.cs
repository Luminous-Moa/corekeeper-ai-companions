// The tidy gate and the bag rows offered for a tidy or a chest placement.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    internal static List<PlanStep> TidySteps(World w, Entity p, IList<PlanStep> rest, ShareWalk walk, out ChestBlock block)
    {
        var m = M;
        if (!m.Placed || w == null || m.Server != w || m.Player != p || walk == null)
        {
            block = ChestBlock.Unknown("본 기지 가방 정리 준비 상태를 확인하지 못함");
            return null;
        }
        var plan = AIPlanner.Cur.Plan;
        string source = plan.Source ?? "";
        var needs = new TidyBagNeeds(rest, walk, TidyBagNeeds.Taken(plan, includeCurrent: false));
        var items = ReadTidyItems(w, p, needs, keepCarried: true, keepWiden: true);

        var failed = m.Tidy.FailedFor(source);
        var res = new List<PlanStep>();
        var missed = new List<EventRecord>();
        var missedBlocks = new List<ChestBlock>();
        Action emitWaiting = null;
        var main = AIShareBases.Main(SharedBases());
        var reserve = new ChestSlotReserve();
        using (var mp = new AITunnel.MaterialPlans())
        {
            foreach (var t in AIShareRules.TidyPlan(items, failed)) TidyItemSteps(w, p, main, t, mp, reserve, res, missed, missedBlocks);
            res.AddRange(AIPlanner.UnusedSteps(w, p, "store", failed, missedBlocks, missed, out emitWaiting, mp, reserve));
        }
        block = ChestBlock.Combine(missedBlocks);
        if (res.Count > 0)
        {
            foreach (var ev in missed)
                AIPlanner.AddEventRecord(ev, force: true);
            emitWaiting?.Invoke();
        }
        return res;
    }

    // One item's steps, one per chest (ChestsPerItem at most): each takes what its chest has room for, the last one with no count (down to
    // keep). What no chest takes is a missed event; its reason goes into missedBlocks only when no step was made.
    private static void TidyItemSteps(World w, Entity p, ShareBase main, TidyPut t, AITunnel.MaterialPlans materialPlans, ChestSlotReserve reserve,
        List<PlanStep> res, List<EventRecord> missed, List<ChestBlock> missedBlocks)
    {
        int left = t.Put, chests = 0;
        ChestBlock miss = null;
        while (left > 0 && chests < AIChestSort.ChestsPerItem)
        {
            var spot = TidyChest(w, p, main, t, t.Put - left, out var id, out miss, materialPlans, reserve);
            if (spot == null) break;
            int n = Math.Min(left, DepositRoom(spot, id));
            reserve.Reserve(spot, n, StackOf(id));
            left -= n;
            chests++;
            res.Add(new PlanStep("store", t.Item, left == 0 ? 0 : n, spot.Key, keep: t.KeepFrom(AIInventory.Available(w, p, id))) { KeepLock = t.Lock });
        }
        if (left <= 0) return;
        string why = chests < AIChestSort.ChestsPerItem ? miss?.Words : $"{t.Item} {left}개는 상자 {AIChestSort.ChestsPerItem}곳에 나눠 넣고 남음";
        missed.Add(EventRecord.StorageTidyNoChest(t.Item, left, AIShareBases.WordOf(SharedBases(), main), reason: why));
        if (chests == 0) missedBlocks.Add(miss);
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
        => AvailWallBagOf(TidyBag(w, p, plainOnly: true), AIAgent.Cur?.Name ?? "", keepCarried);

    private static List<TidyItem> ReadTidyItems(World w, Entity p, TidyBagNeeds needs, bool keepCarried, bool keepWiden)
    {
        var items = new List<TidyItem>();
        string me = AIAgent.Cur.Name;
        var plain = TidyBag(w, p, plainOnly: true);
        var availWallBag = AvailWallBagOf(plain, me, keepCarried);
        string widNow = AIPlayerSpikeMod.WorldIdNow;
        bool debtReady = !string.IsNullOrEmpty(widNow) && AIDigFillDebtBook.EnsureWorld(widNow, UnityEngine.Time.realtimeSinceStartup);
        var debtKeep = debtReady ? DigFillDebt.Of(AIAgent.Cur?.Id ?? "").KeepCounts(availWallBag) : new Dictionary<int, int>();
        int widenLeft = -1;
        foreach (var kv in TidyBag(w, p, plainOnly: false))
        {
            debtKeep.TryGetValue((int)kv.Key, out int debt);
            // a wall kind with dug-out spots to refill is counted by its plain blocks (the refill places those): its variations stay with it
            var row = TidyRowOf(w, p, kv.Key, debt > 0 ? plain[kv.Key] : kv.Value, me, needs, keepCarried, keepWiden, debt, ref widenLeft);
            if (row != null) items.Add(row);
        }
        return items;
    }

    // One bag item's tidy row (null: all of it is carried for the plan — nothing of it is free to put).
    private static TidyItem TidyRowOf(World w, Entity p, ObjectID id, int count, string me, TidyBagNeeds needs, bool keepCarried, bool keepWiden, int debt, ref int widenLeft)
    {
        string it = id.ToString();
        int available = count - (keepCarried ? AIBasePlan.Carried(me, it) : 0);
        if (keepCarried && available <= 0) return null;
        var row = needs.Row(it, KindOn(w, id), available, OwedCount(it), out _);
        if (keepWiden) row.PlanNeed += AIBaseWiden.KeepShare(AIBasePlan.WidenKeep(me, id), available, ref widenLeft);
        row.Lock = AIPlanner.EffectiveStoreKeep(w, p, it);
        row.DebtKeep = Math.Max(0, debt);
        return row;
    }

    // skip: how many of the item go into the chests picked before this one
    private static ShareChestSpot TidyChest(World w, Entity p, ShareBase main, TidyPut item, int skip, out ObjectID id, out ChestBlock block, AITunnel.MaterialPlans materialPlans, ChestSlotReserve reserve)
    {
        if (!Enum.TryParse(item.Item, out id))
        {
            block = ChestBlock.Unknown($"{item.Item} 정리 대상 확인 불가");
            return null;
        }
        var m = M;
        var blocks = new ChestBlocks();
        var spot = DepositChestInInternal(w, p, id, m.X, m.Y, main, materialPlans: materialPlans, maxRank: 2, blocks: blocks, reserve: reserve, mainOwnedOnly: true, skip: skip);
        block = spot != null ? null : blocks.Summary(true, $"{item.Item} {item.Put - skip}개 정리", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (block != null) AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: {block.Words}");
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
