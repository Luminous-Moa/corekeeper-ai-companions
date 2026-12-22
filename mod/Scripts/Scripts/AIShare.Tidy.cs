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
        bool on = AITestSwitches.ChestSortActive;
        var items = ReadTidyItems(w, p, needs, on, keepCarried: true, keepWiden: true);
        if (on) StashOn(items, source);

        var failed = m.Tidy.FailedFor(source);
        var res = new List<PlanStep>();
        var missed = new List<EventRecord>();
        var missedBlocks = new List<ChestBlock>();
        Action emitWaiting = null;
        var main = AIShareBases.Main(SharedBases());
        var reserve = new ChestSlotReserve();
        using (var mp = new AITunnel.MaterialPlans())
        {
            foreach (var t in AIShareRules.TidyPlan(items, failed))
            {
                var spot = TidyChest(w, p, main, t, out var id, out var miss, mp, reserve);
                if (spot == null)
                {
                    missed.Add(EventRecord.StorageTidyNoChest(t.Item, t.Put, AIShareBases.WordOf(SharedBases(), main), reason: miss.Words));
                    missedBlocks.Add(miss);
                    continue;
                }
                reserve.Reserve(spot, t.Item, t.Put, StackOf(id));
                int keep = t.KeepFrom(AIInventory.Available(w, p, id));
                res.Add(new PlanStep("store", t.Item, 0, spot.Key, keep: keep));
            }
            if (on)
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
        bool keepWiden)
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
            var row = TidyRowOf(w, kv, me, needs, on, keepCarried, keepWiden, debtKeep, ref widenLeft, ref fillLeft);
            if (row != null) items.Add(row);
        }
        return items;
    }

    // One bag item's tidy row (null: all of it is carried for the plan — nothing of it is free to put).
    private static TidyItem TidyRowOf(World w, KeyValuePair<ObjectID, int> kv, string me, TidyBagNeeds needs, bool on, bool keepCarried, bool keepWiden,
        Dictionary<int, int> debtKeep, ref int widenLeft, ref int fillLeft)
    {
        string it = kv.Key.ToString();
        int available = kv.Value - (keepCarried ? AIBasePlan.Carried(me, it) : 0);
        if (keepCarried && available <= 0) return null;
        var row = needs.Row(it, on ? KindOn(w, kv.Key) : KindOf(w, kv.Key), available, OwedAll(it), out _);
        if (keepWiden) row.PlanNeed += AIBaseWiden.KeepShare(AIBasePlan.WidenKeep(me, kv.Key), available, ref widenLeft);
        if (AIFillCrossGame.IsFillBlock(kv.Key)) row.FillKeep = AIBlockCarry.KeepShare(available, ref fillLeft);   // crossfill X6 (4-2): every tidy; the stash wins (KeepOf)
        if (debtKeep.TryGetValue((int)kv.Key, out int dk) && dk > 0) row.DebtKeep = dk;
        return row;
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
    private static ShareChestSpot TidyChest(World w, Entity p, ShareBase main, TidyPut item, out ObjectID id, out ChestBlock block, AITunnel.MaterialPlans materialPlans, ChestSlotReserve reserve)
    {
        if (!Enum.TryParse(item.Item, out id))
        {
            block = ChestBlock.Unknown($"{item.Item} 정리 대상 확인 불가");
            return null;
        }
        var m = M;
        var blocks = new ChestBlocks();
        var spot = DepositChestInInternal(w, p, id, m.X, m.Y, main, materialPlans: materialPlans, maxRank: 2, blocks: blocks, reserve: reserve, mainOwnedOnly: true);
        block = spot != null ? null : blocks.Summary(true, $"{item.Item} {item.Put}개 정리", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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
