// AIShare — 안 쓰는 물건 정리 묶음 ② (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 2-7 · 6장): the share side of the gear facts — the main
// base's roles (the [안 씀] chests are left out of the chest pieces) and this member's guarded pieces and plan pieces (2-7, 검수 A5 · M4).
// Called only from AIUnusedGearFacts while AITestSwitches.ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    // the main base's id (null: none, or not sorted), its roles as the roled picks read them (null: not made / not Live) and its table's rows (null: no base)
    internal static ChestRoleTable UnusedMainRoles(World server, out string mainId) => UnusedMainRoles(server, out mainId, out _);
    internal static ChestRoleTable UnusedMainRoles(World server, out string mainId, out List<SortChest> rows)
    {
        mainId = null; rows = null; var bases = SharedBases(); int i = bases.FindIndex(b => b.Main);
        if (i < 0 || ScopeOfBase(bases[i]) != ChestSortScope.Full) return null;
        mainId = bases[i].Id;
        var f = RoledFacts(server, bases[i], fresh: true); rows = f.rows;
        return f.roles;
    }
    // 안 쓰는 물건 정리 X7a (design 3-3, 검수 B4 · B11): an 안씀 piece and no [안 씀] chest with room — an empty spare of the main base becomes
    // [안 씀] (AIUnusedMove.PickSpare's order; by "code"), one per base at a time (UnusedSpareBoard); never one a member's plan or goal goes to, mine
    // too, nor one in another's hands (AIUnusedMove.UnusedSkips). null: none, or another member holds the base
    internal static SortChest UnusedTakeSpare(string mainId, List<SortChest> rows, ChestRoleTable roles, ChestSlotReserve reserve = null)
    {
        if (!AITestSwitches.ChestSortActive || mainId == null) return null;
        try
        {
            if (rows != null && roles != null)
            {
                var inUse = new HashSet<string>(StringComparer.Ordinal);
                AIUnusedMove.UnusedSkips(UnusedSkipFactsOf(M.Server, rows, mine: true), inUse, new HashSet<string>(StringComparer.Ordinal), null);
                rows = rows.FindAll(x => x != null && roles.Seen.Contains(x.Key) && !inUse.Contains(x.Key));   // a chest the ledger has not taken in gets no role yet
            }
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

    // marks: the marked gear about to go into [안 씀]. No [안 씀] room: a spare becomes [안 씀] (the next look moves into it), else they wait (one
    // event when the count changes). who: whose pieces these are — ChestMarks: the ones still in the base's chests; a member: the piece it carries there
    internal const string ChestMarks = "chest";
    private static readonly Dictionary<string, int> _unusedRoomSaid = new Dictionary<string, int>(StringComparer.Ordinal);   // by who
    internal static void UnusedChestRoom(string baseId, List<SortChest> rows, ChestRoleTable roles, int marks, string who)
    {
        if (!AITestSwitches.ChestSortActive || baseId == null) return;
        try
        {
            int waiting = 0;
            if (marks > 0 && !AIUnusedMove.HasRoom(rows, roles) && UnusedTakeSpare(baseId, rows, roles) == null) waiting = marks;
            bool hasUnusedChest = waiting > 0 && AIUnusedMove.HasAnyUnusedChest(rows, roles);
            int saidKey = waiting > 0 ? waiting * 2 + (hasUnusedChest ? 1 : 0) : 0;
            _unusedRoomSaid.TryGetValue(who, out int said);
            if (waiting > 0 && saidKey != said)
            {
                AIPlanner.AddEventRecord(EventRecord.StorageUnusedNoRoom(waiting, hasUnusedChest: hasUnusedChest, inBag: who != ChestMarks), force: true);
                AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: {waiting} marked piece(s) wait ({who}) — no [안 씀] room, no empty spare");
            }
            _unusedRoomSaid[who] = saidKey;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the [안 씀] room check failed", e); }
    }

    // the main base's rows and roles while its table is Live and its roles are made. false: not so now
    internal static bool MainRoledRows(World server, out string mainId, out List<SortChest> rows, out ChestRoleTable roles)
    {
        rows = null; roles = null;
        var main = AIShareBases.Main(SharedBases()); mainId = main.Id;
        return !string.IsNullOrEmpty(mainId) && RoledOn(server, main, out rows, out roles, fresh: true);
    }
    // what the takes of marked chest gear leave alone (AIUnusedMove.UnusedSkips). mine: the places this member's own plan and goal go to as well
    internal static UnusedSkipFacts UnusedSkipFactsOf(World server, List<SortChest> rows, bool mine = false)
    {
        string me = AIAgent.Cur.Name;
        var sf = new UnusedSkipFacts { Rows = rows };
        var wheres = new List<string>();
        foreach (var m in Board.Members.Values) { if (m == null || !mine && m.Name == me) continue; wheres.AddRange(m.Wheres); if (!string.IsNullOrEmpty(m.GoalWhere)) wheres.Add(m.GoalWhere); }
        sf.OtherWheres = wheres;
        sf.Busy = Registry.BusyWheres(me, NowMs);
        sf.Shares = Registry.ChestShares();
        try { sf.OpenByOthers = AIInventory.OpenChestTilesOfOthers(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("unused: open chests read failed", e); }
        return sf;
    }

    // 2-7: this member's bag pieces — Guard: the hand, the chosen hands, the only usable pick / melee (counted as AIGearState reads the tools);
    // PlanUse: a step left of the running / stopped plan names it, or this plan's take took it out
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
        var left = AIPlanner.GearStepsLeft(false);
        var taken = PlanTakenNow();
        foreach (var p in pieces)
        {
            if (p.At != GearAt.Bag || p.Owner != name) continue;
            p.Guard = p.Slot == held || p.Slot == chosenMine || p.Slot == chosenWeapon || last.Contains(p.Slot);
            p.PlanUse = AIUnusedGear.PlanUseOf(p, left, taken, pieces.Exists(q => q != p && q.Owner == name && q.At != GearAt.Chest && q.Item == p.Item && q.Usable));
        }
    }
}
