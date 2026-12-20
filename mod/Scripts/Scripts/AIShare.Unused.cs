// AIShare — 안 쓰는 물건 정리 묶음 ② (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 2-7 · 6장): the share side of the gear facts — the main
// base's roles (the [안 씀] chests are left out of the chest pieces) and this member's guarded pieces and plan pieces (2-7, 검수 A5 · M4).
// Called only from AIUnusedGearFacts while AITestSwitches.ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    // the main base's id (null: none, or not sorted) and its roles as the roled picks read them (null: not made / not Live)
    internal static ChestRoleTable UnusedMainRoles(World server, out string mainId)
    {
        mainId = null; var bases = SharedBases(); int i = bases.FindIndex(b => b.Main);
        if (i < 0 || ScopeOfBase(bases[i]) != ChestSortScope.Full) return null;
        mainId = bases[i].Id;
        return RoledFacts(server, bases[i], fresh: true).roles;
    }
    // 안 쓰는 물건 정리 X7a (design 3-3, 검수 B4 · B11): an 안씀 piece and no [안 씀] chest with room — an empty spare of the main base becomes
    // [안 씀] (AIUnusedMove.PickSpare's order; by "code"), one per base at a time (UnusedSpareBoard). null: none, or another member holds the base
    internal static SortChest UnusedTakeSpare(string mainId, List<SortChest> rows, ChestRoleTable roles, ChestSlotReserve reserve = null)
    {
        if (!AITestSwitches.ChestSortActive || mainId == null) return null;
        try
        {
            var c = AIUnusedMove.PickSpare(rows, roles, reserve); if (c == null) return null;
            string me = AIAgent.Cur.Name ?? "";
            if (!UnusedSpareBoard.Shared.Try(mainId, me, NowMs)) { AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: another member took a spare as [안 씀] within {UnusedSpareBoard.HoldMs / 1000} s — waits"); return null; }
            var st = Roles(); var t = st?.Get(mainId); if (t == null) return null;
            t = AIChestRoles.SetUnused(t, rows, c.Key, true, Unix, "code"); st.Bases[mainId] = t;
            _rolesDirty = true; SaveRoles();
            AIPlayerSpikeMod.Log($"CHEST-ROLES {mainId}: {c.Key} → {t.Label(c.Key)} (an empty spare taken for the 안씀 pieces, 3-3)");
            AIPlanner.AddEventRecord(EventRecord.StorageUnusedChestAssigned(c.X, c.Y, t.RoleOf(c.Key)), force: true);
            return c;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the spare take failed", e); return null; }
    }

    // 안 쓰는 물건 정리 X7b (design 3-3 · Q5 (a)): the sort is about to plan with marked chest pieces (marks) — no [안 씀] room: a spare becomes
    // [안 씀] (the next look plans into it), else they wait (the place check's want, one event when the count changes). The count is the base's
    // "chest" share of UnusedWaitBoard (the bag pieces are each member's)
    private static int _unusedSortSaid = -1;
    internal static void UnusedSortRoom(string baseId, List<SortChest> rows, ChestRoleTable roles, int marks)
    {
        if (!AITestSwitches.ChestSortActive || baseId == null) return;
        try
        {
            int waiting = 0;
            if (marks > 0 && !AIUnusedMove.HasRoom(rows, roles) && UnusedTakeSpare(baseId, rows, roles) == null) waiting = marks;
            UnusedWaitBoard.Shared.Set(baseId, "chest", waiting, NowMs);
            bool hasUnusedChest = waiting > 0 && AIUnusedMove.HasAnyUnusedChest(rows, roles);
            int saidKey = waiting > 0 ? waiting * 2 + (hasUnusedChest ? 1 : 0) : 0;
            if (waiting > 0 && saidKey != _unusedSortSaid)
            {
                AIPlanner.AddEventRecord(EventRecord.StorageUnusedNoRoom(waiting, hasUnusedChest: hasUnusedChest), force: true);
                AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: {waiting} marked chest piece(s) wait — no [안 씀] room, no empty spare (Q5 (a))");
            }
            _unusedSortSaid = saidKey;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the sort's [안 씀] room failed", e); }
    }

    // 2-7: this member's bag pieces — Guard: the hand, the chosen hands, the only usable pick / melee (counted as AIGearState reads the tools),
    // a sort carry (the ledger's Sort rows); PlanUse: a step left of the running / stopped plan names it, or this plan's take took it out
    internal static void UnusedGuards(World server, Entity me, string name, List<GearPiece> pieces)
    {
        var em = server.EntityManager;
        int held = em.HasComponent<EquippedObjectCD>(me) ? em.GetComponentData<EquippedObjectCD>(me).equippedSlotIndex : -1;
        AIInventory.ChosenSlots(out int chosenMine, out int chosenWeapon);
        var tools = AIGearState.Read(server, me);
        int picks = 0, melees = 0;
        foreach (var g in tools) if (AIGearWear.Usable(g)) { if (g.Role == GearRole.Pick || g.Role == GearRole.MiningWeapon) picks++; else if (g.Role == GearRole.Melee) melees++; }
        var last = new HashSet<int>();
        foreach (var g in tools) if (AIGearWear.Usable(g) && ((g.Role == GearRole.Pick || g.Role == GearRole.MiningWeapon) && picks == 1 || g.Role == GearRole.Melee && melees == 1)) last.Add(g.Slot);
        var carry = new HashSet<string>(StringComparer.Ordinal); foreach (var r in Registry.SortRows(name)) if (r.Count > 0) carry.Add(r.Item);
        var plan = AIPlanner.Cur.Plan; var left = new List<PlanStep>();
        if (plan.Active) { if (plan.Current != null) left.Add(plan.Current); left.AddRange(plan.Rest()); }
        if (plan.StoppedAt != null) left.Add(plan.StoppedAt);
        if (plan.HeldStep != null) left.Add(plan.HeldStep);   // a held plan keeps its steps' gear
        left.AddRange(plan.HeldRest());
        if (plan.StoppedRest != null) left.AddRange(plan.StoppedRest);
        left = AIUnusedGear.FilterPlanStepsForUse(left, plan.KindOf);
        var taken = PlanTakenNow();
        foreach (var p in pieces)
        {
            if (p.At != GearAt.Bag || p.Owner != name) continue;
            p.Guard = p.Slot == held || p.Slot == chosenMine || p.Slot == chosenWeapon || last.Contains(p.Slot) || carry.Contains(p.Item);
            p.PlanUse = AIUnusedGear.PlanUseOf(p, left, taken, pieces.Exists(q => q != p && q.Owner == name && q.At != GearAt.Chest && q.Item == p.Item && q.Usable));
        }
    }
}
