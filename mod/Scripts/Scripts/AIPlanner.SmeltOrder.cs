// AIPlanner — 공용 용광로 순서 (2026-11-19 design.md v5 4-7 · 6-1, session 코어키퍼-AI-캐릭터): the deferred hold (미룸 보유) of the order
// book — its smelt_deferred line while it is open (하4) and the answers that take it off (SmeltHoldAfterAnswer, 중4). On only
// (AIShare.SmeltOrderOn; off: no hold is ever opened, so nothing here runs). The book is Core/AISmeltOrder.cs.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // Collects open deferred-hold rows for smelt_deferred and marks every non-empty hold Told.
    private static List<SmeltDeferredRowFact> OrderHoldRows(HashSet<(string station, string output)> listedKeys)
    {
        var res = new List<SmeltDeferredRowFact>(); string me = AIAgent.Cur.Name;
        foreach (var h in AIShare.Order.HoldsOf(me))
        {
            int left = AIShare.Order.LeftOf(me, h.Station, h.Output), moved = AIShare.Order.MovedOpenOf(me, h.Station, h.Output);
            AIShare.OrderReserved(h.Output, h.Station, out var dep, out int bagN, out _); int there = AIShare.Whole(dep) + bagN;
            if (left + moved <= 0)
            {
                AIShare.Order.CloseHolds(me, x => ReferenceEquals(x, h)); AIShare.OrderForce();
                AIPlayerSpikeMod.Log($"SMELT-ORDER {me}: deferred hold {h.Station} {h.Output} closed — nothing of it left to hold");
                continue;
            }
            h.Told = true;
            if ((listedKeys != null && listedKeys.Contains((h.Station, h.Output))) || PlanTakesSmelt(h.Station, h.Output)) continue;
            res.Add(new SmeltDeferredRowFact
            {
                StationKey = h.Station ?? "",
                Output = h.Output ?? "",
                MineCount = left + moved,
                WaitKnown = false,
                WaitSec = -1f,
                WaitModel = SmeltOverlap.Unknown,
                SeenUnixMs = 0,
                NowUnixMs = 0,
                IsOrderHold = true,
                OrderLeft = left,
                OrderMoved = moved,
                OrderReserved = there,
            });
        }
        return res;
    }

    // 중4 (4-7): an answer taken to a report that said my deferred hold (Told) takes it off — keep / hold (a refuse too) / set (a set whose plan
    // takes it again: the plan's take holds it from now, 4-1 (a)); ask, talk-only, a set refused all and an answer not taken (a limit not
    // fixed: no PlanResult) keep it. Called from AIExperience.PlanResult (the one place every taken answer passes, outside AIPlanner.cs —
    // impl.md 편차 3); the publish at this tick (하2).
    internal static void SmeltHoldAfterAnswer(string decision)
    {
        if (!AIShare.SmeltOrderOn || !OrderHoldClosers.Contains(decision ?? "")) return;
        string me = AIAgent.Cur.Name;
        var told = AIShare.Order.HoldsOf(me).FindAll(h => h.Told);
        if (told.Count == 0) return;
        foreach (var h in told)
        {
            AIShare.Order.CloseHolds(me, x => ReferenceEquals(x, h));
            AIPlayerSpikeMod.Log($"SMELT-ORDER {me}: deferred hold {h.Station} {h.Output} closed by the {decision} answer — {(PlanTakesSmelt(h.Station, h.Output) ? "the plan takes it again (held by its take)" : PlanTakesFromChest(h.Output) ? "the plan takes it out of a chest (held by that take while it is ahead: 중2)" : "public now")}");
        }
        AIShare.OrderForce();
    }
    internal static readonly HashSet<string> OrderHoldClosers = new HashSet<string>(StringComparer.Ordinal) { "keep", "hold", "hold-refuse", "set" };
    // 중2: my plan (running or held) has a chest take of that result ahead (my answer to take it out of the chest)
    private static bool PlanTakesFromChest(string output)
    {
        if (!S.Plan.Keeps) return false;
        var steps = S.Plan.KeepsSteps(); var mine = AIShare.Order.LinesOf(AIAgent.Cur.Name);
        for (int i = Math.Max(0, S.Plan.KeepsIndex); i < steps.Count; i++) { var o = SmeltOrderChestTake.Of(steps[i], mine); if (o.HasValue && o.Value.output == output) return true; }
        return false;
    }

    // ---- 6-2 · 6-3 (commit 4): the pickup steps the take that ended Done(옮겨짐) gets at once (ShareAfterDone, the same tick: the hold goes on
    // as 옮김 보유 c). The chest part: one step per chest right after the deposit steps (before T1); my share still in another's bag: one step
    // before the first later step that uses the result (else the plan's end), its chest the one that member carries it to (its chests looked
    // at again when it starts). Not at a deferred take's end (하6). Each one checked as a deposit is (CheckGoal).
    private static void PickupAfterDone(World server, Entity player, string goalText, string source)
    {
        if (!AIShare.SmeltOrderOn || S.SmeltOv.DeferEnd != null) return;
        var pk = AISmelt.PickupAfterStep(source, goalText);
        if (pk == null) return;
        var chestSteps = new List<PlanStep>();
        foreach (var (chest, n) in pk.Chests) { var s = PickupStep(server, player, pk.Output, n, chest); if (s != null) chestSteps.Add(s); }
        int at = S.Plan.Index + 1; var all = S.Plan.Steps();
        while (at < all.Count && S.Plan.KindOf(all[at]) == AIPlanShare.Deposit) at++;
        if (chestSteps.Count > 0) S.Plan.InsertBefore(at, chestSteps, AIPlanShare.Pickup);
        PlanStep bag = pk.Bag > 0 ? PickupStep(server, player, pk.Output, pk.Bag, pk.BagChest, true) : null;
        if (bag != null)
        {
            all = S.Plan.Steps(); int b = all.Count;
            for (int i = at + chestSteps.Count; i < all.Count; i++)
                if (AISmeltRules.UsedBy(pk.Output, new List<(string, string, string, string, int)> { (all[i].Do, all[i].Item, all[i].Mode, all[i].Text, all[i].Slot) }, AISmelt.CraftMaterialsOf) != null) { b = i; break; }
            S.Plan.InsertBefore(b, new List<PlanStep> { bag }, AIPlanShare.Pickup);
        }
        var put = new List<PlanStep>(chestSteps); if (bag != null) put.Add(bag);
        foreach (var s in put) AIShare.LinkPickup(s, pk.Station, pk.Output);
        if (put.Count == 0) return;
        S._shareWalkDirty = true; AIShare.OrderForce();
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: inserted by=code:pickup after '{goalText}': {string.Join(" → ", put.ConvertAll(x => x.Text))}");
        AddEventRecord(EventRecord.CraftSharePickupInserted(pk.Station, pk.Output, StepRefFact.List(put), S.Plan.Source), force: true);
    }
    // a pickup step: take <item> <n> chest:x,y (the chest's board key turned into the step's where); null when the check refuses it
    private static PlanStep PickupStep(World server, Entity player, string item, int n, string chest, bool bagPart = false)
    {
        if (n <= 0) return null;
        string where = AIPlanCode.TileOf(chest ?? "", out int x, out int y) ? $"chest:{x},{y}" : null;
        if (where == null) return null;   // 고침 1 (하5): never a pickup with no chest (a take of anyone's stock); the bag part goes to the chest its carrier takes it to
        var s = new PlanStep("take", item, n, where);
        string bad = where == null ? null : CheckGoal(server, player, s, s.Count);
        if (bad != null) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: pickup step '{s.Text}' not put in — {Trim(bad, 100)}"); return null; }
        return s;
    }
    // 6-3: a pickup step that starts now — its chest looked at again (the deposit went into another chest, or into several): the step points
    // at a chest holding my reservation and one more step goes in for each other chest; none: it starts as it is (AIInventory ends it short)
    private static void PickupAtStart(PlanStep st)
    {
        if (!AIShare.SmeltOrderOn || st == null || S.Plan.KindOf(st) != AIPlanShare.Pickup || !AIShare.PickupNow(st.Item, out string station, out string output)) return;
        AIShare.OrderReserved(st.Item, station, out var all, out _, out _);
        var chests = all.FindAll(c => c.whole > 0).ConvertAll(c => (chest: c.chest, n: c.whole));   // 고침 1 (꼭1): whole — a deposit just made is not on the board yet
        if (chests.Count == 0) return;
        string Where(string c) => AIPlanCode.TileOf(c, out int x, out int y) ? $"chest:{x},{y}" : null;
        if (chests.Exists(c => Where(c.chest) == st.Where) && chests.Count == 1) return;
        var first = chests.Find(c => Where(c.chest) == st.Where); if (first.chest == null) first = chests[0];
        st.Where = Where(first.chest); st.Count = Math.Min(Math.Max(1, st.Count), first.n);
        var more = new List<PlanStep>();
        foreach (var c in chests) if (!ReferenceEquals(c.chest, first.chest) && Where(c.chest) != null) { var s = new PlanStep("take", st.Item, c.n, Where(c.chest)); AIShare.LinkPickup(s, station, output); more.Add(s); }
        if (more.Count > 0) S.Plan.InsertBefore(S.Plan.IndexOf(st) + 1, more, AIPlanShare.Pickup);
        S._shareWalkDirty = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: pickup step at start → '{st.Text}'{(more.Count > 0 ? " + " + string.Join(" → ", more.ConvertAll(x => x.Text)) : "")} (my reservation's chests now)");
    }
}
