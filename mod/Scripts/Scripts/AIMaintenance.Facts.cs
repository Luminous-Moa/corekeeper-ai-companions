// AIMaintenance.Facts — report-time gear, repair station and maintenance snapshot gathering for Core/AIReportGear.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIMaintenance
{
    private static readonly Dictionary<string, string> _optSig = new Dictionary<string, string>(StringComparer.Ordinal);

    internal static bool PeekOptionsSigChanged(World world, Entity player, List<GearItem> items, out string nextSig)
    {
        string me = AIAgent.Cur?.Name ?? "";
        var worn = items == null ? new List<GearItem>() : items.FindAll(g => g.Max > 0 && !AIGearWear.Good(g));
        if (worn.Count == 0) { nextSig = ""; return false; }
        var place = PlaceKindBySlot(world, player);
        var cases = new List<GearCase>(worn.Count);
        foreach (var g in worn)
            cases.Add(new GearCase { Id = g.Id, Place = place.TryGetValue(g.Slot, out var at) ? at.words != "" ? at.words : AIReportGear.PlaceText(at.part, g.Slot) : AIReportGear.PlaceText("bag", g.Slot), Amount = g.Amount, Max = g.Max, Armor = g.Role == GearRole.Armor });
        nextSig = AIGearCompare.StateSig(cases);
        return !_optSig.TryGetValue(me, out string was) || was != nextSig;
    }

    internal static void CommitOptionsSig(string me, string sig)
    {
        if (sig == null) return;
        _optSig[me ?? ""] = sig;
    }

    internal static RepairStationSnapshot GatherRepairStation(World world, Entity player, Dictionary<ObjectID, int> invAll, out Entity liveStation, out int2 liveTile)
    {
        liveStation = Entity.Null;
        liveTile = default;
        var rs = new RepairStationSnapshot();
        try { liveStation = RepairStationKnown(world, player, out liveTile); } catch { }
        if (liveStation != Entity.Null) { rs.HasKnown = true; rs.KnownX = liveTile.x; rs.KnownY = liveTile.y; }
        else
        {
            try
            {
                var pos = AIBody.Pos(world, player);
                bool found = false;
                float bestSq = float.MaxValue;
                int bx = 0, by = 0;
                foreach (var st in KnownStationsFor(world, player, "repair"))
                {
                    float dSq = math.distancesq(pos.xz, new float2(st.tile.x, st.tile.y));
                    if (!found || dSq < bestSq) { found = true; bestSq = dSq; bx = st.tile.x; by = st.tile.y; }
                }
                if (found) { rs.HasKnown = true; rs.KnownX = bx; rs.KnownY = by; }
            }
            catch { }
        }
        try { rs.BoardStationInBase = AIFirstRepair.BoardStationInBase(); } catch { }
        try { rs.MemoryStationInBase = AIFirstRepair.MemoryStationInBase(); } catch { }
        try
        {
            var mainInv = AIBody.MainCounts(world, player);
            rs.StationInMyBag = mainInv.TryGetValue(ObjectID.SalvageAndRepairStation, out int mine) && mine > 0;
        }
        catch { }
        try
        {
            var h = ScrapHad(world, player);
            rs.ScrapBag = h.Bag;
            rs.ScrapShared = h.Shared;
            rs.ScrapGraves = h.Graves;
            rs.ScrapGraveAt = h.GraveAt ?? "";
        }
        catch { }
        try
        {
            var mats = AICraft.Materials(world, player, ObjectID.SalvageAndRepairStation, 1, invAll);
            if (mats != null && mats.Count > 0)
            {
                foreach (var m in mats)
                {
                    int shared = 0;
                    try { shared = Math.Max(0, AIShare.Usable(m.id.ToString()).MineChestNow); } catch { }
                    rs.BuildRecipe.Add(new BuildMatFact { ItemId = m.id.ToString(), Need = m.need, Bag = m.have, Shared = shared });
                }
            }
            else
            {
                foreach (var (name, need) in AIGearWords.StationRecipe)
                {
                    int bag = 0, shared = 0;
                    if (invAll != null && Enum.TryParse(name, out ObjectID oid)) invAll.TryGetValue(oid, out bag);
                    try { shared = Math.Max(0, AIShare.Usable(name).MineChestNow); } catch { }
                    rs.BuildRecipe.Add(new BuildMatFact { ItemId = name, Need = need, Bag = bag, Shared = shared });
                }
            }
        }
        catch { }
        return rs;
    }

    static partial void FillUnusedSalvageSummary(World world, Entity player, MaintainOptionsSnapshot snap);

    internal static MaintainOptionsSnapshot GatherMaintainOptionsData(World world, Entity player, ReportFacts f)
    {
        var snap = new MaintainOptionsSnapshot();
        try
        {
            var items = f.GearItems ?? new List<GearItem>();
            var worn = items.FindAll(g => g.Max > 0 && !AIGearWear.Good(g));
            if (worn.Count == 0) return snap;
            bool hasAlert = f.GearAlertEvents != null && f.GearAlertEvents.Count > 0;
            bool showFull = AIGearCompare.Full(f.Trigger, f.MaintChanged, hasAlert, MaintainGoalOrPlan(), HostSpeechText());
            snap.ShowFull = showFull;
            if (!showFull) return snap;
            var place = PlaceKindBySlot(world, player);
            var chain = AICraft.ChainInputFor(world, player, f.OTiles, f.InvAll);
            foreach (var g in worn)
            {
                var c = new GearCaseFact
                {
                    ItemId = g.Id ?? "",
                    PlaceKind = place.TryGetValue(g.Slot, out var at) ? at.part : (g.Held ? "hand" : "bag"),
                    PlaceWords = at.words ?? "",
                    OfSet = at.ofSet,
                    Slot = g.Slot,
                    Amount = g.Amount,
                    Max = g.Max,
                    Armor = g.Role == GearRole.Armor,
                };
                try { FillCaseFact(world, player, g, c, f.LiveRepairStation, f.LiveRepairTile, f.InvAll, chain); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: options read failed for " + c.ItemId, e); }
                snap.Cases.Add(c);
            }
            snap.SalvageCandidates = SalvageOptions(world, player);
            var rs = f.RepairStation;
            long totalScrapHave = (long)Math.Max(0, rs?.ScrapBag ?? 0) + Math.Max(0, rs?.ScrapShared ?? 0) + Math.Max(0, rs?.ScrapGraves ?? 0);
            bool anyScrapShort = false;
            for (int ci = 0; ci < snap.Cases.Count; ci++)
            {
                var cc = snap.Cases[ci];
                if (cc != null && cc.RepairScrap > 0 && cc.RepairScrap > totalScrapHave) { anyScrapShort = true; break; }
            }
            if (anyScrapShort) FillUnusedSalvageSummary(world, player, snap);
            var preview = new ReportGearFacts { RepairStation = f.RepairStation, MaintainOptions = snap };
            var lines = AIReportGear.MaintainOptionsLines(preview);
            if (lines.Count > 0)
                AIPlayerSpikeMod.Log("MAINT " + (AIAgent.Cur?.Name ?? "") + ": maintain_options full (" + (f.Trigger ?? "") + (f.MaintChanged ? ", state changed" : "") + "): " + string.Join(" | ", lines));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: maintain_options failed", e); }
        return snap;
    }

    // a gear slot: its part, the words when it is of a preset not worn (else ""), and whether its preset holds a gear set
    private static Dictionary<int, (string part, string words, bool ofSet)> PlaceKindBySlot(World world, Entity player)
    {
        var map = new Dictionary<int, (string part, string words, bool ofSet)>();
        try
        {
            foreach (var s in AIInventory.SlotsFor(world, player, SlotAct.OnBody))
                map[s.slot] = (s.name ?? "", s.kind == SlotKind.SetSlot ? AIInventory.SlotName(world, player, s.slot) : "", AIGearSets.HasSet(s.preset));
        }
        catch { }
        return map;
    }

    private static bool IsMaintainStep(string d, string item)
        => string.Equals(d, "maintain", StringComparison.Ordinal)
           || string.Equals(item, "SalvageAndRepairStation", StringComparison.Ordinal)
           || string.Equals(item, "ScrapPart", StringComparison.Ordinal);

    private static bool MaintainGoalOrPlan()
    {
        var g = AIBrain.Goal;
        if (g != null && g.IsReal)
        {
            string gd = AIGoalKinds.Of(g.kind)?.WireName ?? "";
            string gi = g.item == ObjectID.None ? "" : g.item.ToString();
            if (IsMaintainStep(gd, gi)) return true;
        }
        foreach (var st in AIPlanner.Cur.Plan.KeepsSteps())
            if (st != null && IsMaintainStep(st.Do, st.Item)) return true;
        return false;
    }

    private static string HostSpeechText()
    {
        var orders = AIPlanner.Cur.Orders;
        if (orders == null) return "";
        var parts = new List<string>();
        var seen = new HashSet<int>();
        var latest = orders.Latest;
        if (latest != null && !string.IsNullOrEmpty(latest.Text)) { parts.Add(latest.Text); seen.Add(latest.Id); }
        foreach (var o in orders.All)
            if (o != null && o.Open && !string.IsNullOrEmpty(o.Text) && seen.Add(o.Id))
                parts.Add(o.Text);
        return string.Join(" ", parts);
    }

    // The repair words of one broken piece in a bag slot, as me.gear says them (the station known, the scrap counted); "" when not read.
    internal static string RepairWords(World server, Entity player, int slot)
    {
        var inv = AIBody.InventoryCounts(server, player);
        var rs = GatherRepairStation(server, player, inv, out Entity liveSt, out int2 stTile);
        if (!AIInventory.Read(server, player, slot, out var item) || item.objectID == ObjectID.None) return "";
        int max = AIGearState.MaxDurability(item);
        int cost = RepairCostOf(server, player, item, slot, max, liveSt, stTile, out _);
        return AIRepairFacts.Words(AIRepairFacts.PickCost(cost, AIGearWords.Repair(item.objectID.ToString())), AIReportGear.ToRepairCtx(rs));
    }

    private static void FillCaseFact(World world, Entity player, GearItem g, GearCaseFact c, Entity station, int2 stTile, Dictionary<ObjectID, int> invAll, ChainInput chain)
    {
        if (!AIInventory.Read(world, player, g.Slot, out var item) || item.objectID == ObjectID.None) return;
        int rc = RepairCostOf(world, player, item, g.Slot, g.Max, station, stTile, out bool byGame);
        if (rc >= 0) { c.RepairScrap = rc; c.RepairByGame = byGame; }
        if (SalvageKind(world, item) == null)
        {
            var sreq = new MaintenanceRequest();
            if (SalvageExpect(world, item, sreq, out _))
            {
                c.SalvageScrap = sreq.ExpectedScrap;
                foreach (var x in sreq.Parts) c.SalvageBack.Add((x.item.ToString(), x.min, x.max));
            }
        }
        if (!AICraft.IsLockedByInactiveBossStatue(world, player, item.objectID))
        {
            var mats = AICraft.Materials(world, player, item.objectID, 1, invAll);
            if (mats != null && mats.Count > 0)
            {
                foreach (var m in mats)
                {
                    int shared = 0;
                    try { shared = Math.Max(0, AIShare.Usable(m.id.ToString()).MineChestNow); } catch { }
                    c.NewCost.Add(new BuildMatFact { ItemId = m.id.ToString(), Need = m.need, Bag = m.have, Shared = shared });
                }
                if (AICraft.KnownRecipe(world, player, item.objectID, out string at, recordWhy: false, input: chain)) c.NewAt = at;
            }
        }
    }

    // The items still to be got (ToGet), as judged now.
    private static MaintenanceShortageFact BuildShortageFact(MaintenanceRequest request, LifeSelection chosen, long unix, int goalRev)
    {
        if (request == null || request.Costs == null) return null;
        var items = new List<ShortageItemFact>(); var bag = AIBody.MainCounts(request.World, request.Player);
        foreach (var c in request.Costs)
        {
            if (!c.ToGet) continue;
            bag.TryGetValue(c.Item, out int inBag);
            items.Add(new ShortageItemFact { ItemId = c.Item.ToString(), Need = c.Needed, Have = c.Available, Lack = c.Needed - c.Available, Bag = inBag });
        }
        if (items.Count == 0) return null;
        return new MaintenanceShortageFact
        {
            Unix = unix,
            GoalRev = goalRev,
            Mode = chosen?.Mode ?? request.Mode ?? "",
            TargetItemId = chosen?.Item ?? request.BeforeItem.objectID.ToString(),
            Where = chosen?.Where ?? request.Where ?? "",
            TargetSlot = request.SourceSlot,
            Items = items,
        };
    }

    internal static ReportGearFacts GearFactsGather(World server, Entity player, ReportFacts f)
    {
        var gear = new ReportGearFacts
        {
            AlertEvents = f.GearAlertEvents ?? new List<GearAlertEvent>(),
            Hand = ReadHandSnapshot(server, player, f.O),
            Inventory = ReadInventorySnapshot(server, player, f.GearItems, f.LiveRepairStation, f.LiveRepairTile),
            RepairStation = f.RepairStation ?? new RepairStationSnapshot(),
            MaintainOptions = f.MaintainOptions ?? new MaintainOptionsSnapshot(),
            ReinforceOptions = f.ReinforceOptions,
            Maintenance = ReadMaintenanceState(f.MaintUse, f.Goal?.Steps, out var shortage),
            Shortage = shortage,
            FirstRepair = f.FirstRepair ?? new FirstRepairSnapshot(),
            UnusedGear = ReadUnusedGearSnapshot(server, player, f.BagTidyDraft?.UnusedGear, f.LiveRepairStation, f.LiveRepairTile),
            SlotHistory = f.GearSlotHistory,
            Deep = f.DeepGear,
            Calc = f.GearCalc,
        };
        return gear;
    }

    private static UnusedGearSnapshot ReadUnusedGearSnapshot(World server, Entity player, UnusedGearDraft draft, Entity liveStation, int2 stTile)
    {
        if (draft == null || draft.Facts == null || draft.KindOrder.Count == 0) return null;
        var snap = new UnusedGearSnapshot
        {
            Facts = draft.Facts,
            KindOrder = new List<string>(draft.KindOrder),
            KeptByKind = new List<List<GearPiece>>(draft.KeptByKind),
            CutByKind = new List<int>(draft.CutByKind),
            AskedKeys = new List<string>(draft.AskedKeys),
            Short = draft.Short,
        };
        string me = draft.Facts.Me ?? "";
        foreach (var list in draft.KeptByKind)
        {
            foreach (var p in list)
            {
                if (p == null || p.Max <= 0 || p.Amount > 0 || snap.BrokenRepairCosts.ContainsKey(p.Key)) continue;
                if (!Enum.TryParse(p.Item, out ObjectID id)) continue;
                int slot = p.At == GearAt.Bag && p.Owner == me ? p.Slot : -1;
                var item = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, variation = p.Variation, amount = p.Amount } };
                if (slot >= 0 && AIInventory.Read(server, player, slot, out var real) && real.objectID == id) item = real;
                try { snap.BrokenRepairCosts[p.Key] = RepairCostOf(server, player, item, slot, p.Max, liveStation, stTile, out _); } catch { }
            }
        }
        return snap;
    }

    private static HandSnapshot ReadHandSnapshot(World server, Entity player, AIObservation o)
    {
        var h = new HandSnapshot();
        if (o == null || o.equipped == ObjectID.None) return h;
        h.ItemId = o.equipped.ToString();
        h.Slot = o.equippedSlot;
        try
        {
            if (o.equippedSlot >= 0 && AIInventory.Read(server, player, o.equippedSlot, out var item))
            {
                h.Variation = item.variation;
                h.Max = AIGearState.MaxDurability(item);
                if (h.Max > 0)
                {
                    h.Amount = item.amount;
                    h.Role = AIGearState.RoleOf(item);
                }
                else if (item.objectID != ObjectID.None
                    && PugDatabase.TryGetComponent<FullnessCD>(new ObjectDataCD { objectID = item.objectID, variation = item.variation, amount = 1 }, out var full)
                    && full.maxFullness > 0)
                {
                    h.FillAmount = item.amount;
                    h.FillMax = full.maxFullness;
                }
            }
        }
        catch { }
        try
        {
            var info = PugDatabase.GetObjectInfo(o.equipped, 0);
            h.IsHandTool = info == null || AIHandCapabilities.IsHandTool(info.objectType.ToString(), o.equipped.ToString());
        }
        catch { h.IsHandTool = true; }
        return h;
    }

    private static GearInventorySnapshot ReadInventorySnapshot(World server, Entity player, List<GearItem> items, Entity liveStation, int2 stTile)
    {
        if (items == null || server == null || !server.IsCreated) return null;
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return null;
            var snap = new GearInventorySnapshot();
            foreach (var g in items)
            {
                if (g.Max > 0)
                {
                    var lv = AIGearWear.Level(g.Amount, g.Max);
                    if (lv == WearLevel.Worn || lv == WearLevel.Broken) snap.HasDamagedGear = true;
                }
                int cost = -1;
                if (g.Max > 0 && g.Amount <= 0 && g.Slot >= 0)
                {
                    if (!AIInventory.Read(server, player, g.Slot, out var raw)) return null;
                    if (raw.objectID != ObjectID.None)
                    {
                        try { cost = RepairCostOf(server, player, raw, g.Slot, g.Max, liveStation, stTile, out _); } catch { }
                    }
                }
                snap.Items.Add(new GearItemFact
                {
                    Slot = g.Slot,
                    ItemId = g.Id ?? "",
                    Variation = g.Variation,
                    Role = g.Role,
                    Amount = g.Amount,
                    Max = g.Max,
                    Held = g.Held,
                    MineDamage = g.MineDamage,
                    HitDamage = g.HitDamage,
                    RepairCost = cost,
                });
            }
            foreach (var gs in AIInventory.SlotsFor(server, player, SlotAct.Wear))
            {
                if (gs.slot < 0) continue;
                if (!AIInventory.Read(server, player, gs.slot, out var worn)) return null;
                if (worn.objectID != ObjectID.None) snap.WornItemIds.Add(worn.objectID.ToString());
            }
            AIInventory.GearSlotFacts(server, player, out _, out var empty);
            snap.EmptySlots = empty.FindAll(GearParts.Is);
            foreach (var gs in AIInventory.SlotsFor(server, player, SlotAct.OnBody))
            {
                if (gs.slot < 0) continue;
                if (!AIInventory.Read(server, player, gs.slot, out var worn)) return null;
                if (worn.objectID == ObjectID.None) continue;
                int max = AIGearState.MaxDurability(worn);
                if (max > 0)
                {
                    var lv = AIGearWear.Level(worn.amount, max);
                    if (lv == WearLevel.Worn || lv == WearLevel.Broken) snap.HasDamagedGear = true;
                }
            }
            int start = AIInventory.MainStart(server, player), end = AIInventory.MainEnd(server, player);
            if (start < 0 || end < start) return null;
            for (int slot = start; slot < end; slot++)
            {
                if (!AIInventory.Read(server, player, slot, out var item)) return null;
                if (item.objectID == ObjectID.None) continue;
                int max = AIGearState.MaxDurability(item);
                if (max <= 0) continue;
                if (item.amount <= 0) { snap.BrokenBagSlots.Add(slot); snap.HasDamagedGear = true; }
                else if (AIGearWear.Level(item.amount, max) == WearLevel.Worn) snap.HasDamagedGear = true;
            }
            return snap;
        }
        catch { return null; }
    }

    private static MaintenanceStateSnapshot ReadMaintenanceState(int use, IReadOnlyList<SideStep> planSteps, out MaintenanceShortageFact shortage)
    {
        shortage = null;
        var snap = new MaintenanceStateSnapshot();
        var owner = AIAgent.Cur;
        if (owner == null || !States.TryGetValue(owner, out var s) || s == null) return snap;
        snap.Pending = SnapshotOf(s.Pending, "upgrade");
        snap.Repair = SnapshotOf(s.Repair, "repair");
        snap.Salvage = SnapshotOf(s.Salvage, "salvage");
        if (use == AIMaintenanceRules.LastShow)
            snap.Result = AIMaintenanceFacts.CopyResult(s.LastResultFact);
        if (s.LastShortage != null && s.LastShortage.GoalRev == s.LastResultRev
            && AIReportGear.ShouldCarryShortage(use, s.LastShortage, s.LastResultRev, planSteps))
            shortage = s.LastShortage.Clone();
        return snap;
    }

    internal static void NoteGearMove(int slot, ContainedObjectsBuffer item, GearSlotChangeKind kind, int otherSlot = -1)
    {
        if (slot < 0 || item.objectID == ObjectID.None) return;
        try
        {
            bool hasDur = AIGearState.MaxDurability(item) > 0;
            AIPlanner.RecordGearSlotHistory((ring, unix) =>
                AIGearSlotHistory.RecordGearMove(ring, slot, item.objectID.ToString(), item.variation, hasDur, kind, otherSlot, item.amount, unix));
        }
        catch { }
    }

    internal static void NoteSwap(int slotA, ContainedObjectsBuffer beforeA, int slotB, ContainedObjectsBuffer beforeB)
    {
        try
        {
            string idA = beforeA.objectID == ObjectID.None ? "" : beforeA.objectID.ToString();
            string idB = beforeB.objectID == ObjectID.None ? "" : beforeB.objectID.ToString();
            bool durA = beforeA.objectID != ObjectID.None && AIGearState.MaxDurability(beforeA) > 0;
            bool durB = beforeB.objectID != ObjectID.None && AIGearState.MaxDurability(beforeB) > 0;
            AIPlanner.RecordGearSlotHistory((ring, unix) =>
                AIGearSlotHistory.RecordSwap(ring, slotA, idA, beforeA.variation, durA, beforeA.amount, slotB, idB, beforeB.variation, durB, beforeB.amount, unix));
        }
        catch { }
    }

    internal static void NoteInventoryMove(World world, Entity player, AIInventoryMove move)
    {
        if (move == null) return;
        try
        {
            bool durFrom = move.beforeFrom.objectID != ObjectID.None && AIGearState.MaxDurability(move.beforeFrom) > 0;
            bool durTo = move.beforeTo.objectID != ObjectID.None && AIGearState.MaxDurability(move.beforeTo) > 0;
            var info = move.ToSlotInfo(player, durFrom, durTo);
            AIPlanner.RecordGearSlotHistory((ring, unix) => AIGearSlotHistory.RecordInventoryMove(ring, info, unix));
        }
        catch { }
    }

    internal static MaintenanceItemFact ItemFactOf(ContainedObjectsBuffer cur)
    {
        if (cur.objectID == ObjectID.None) return MaintenanceItemFact.Empty;
        int max = AIGearState.MaxDurability(cur);
        int fillAmt = 0, fillMax = 0;
        if (max <= 0)
        {
            try
            {
                if (PugDatabase.TryGetComponent<FullnessCD>(new ObjectDataCD { objectID = cur.objectID, variation = cur.variation, amount = 1 }, out var full) && full.maxFullness > 0)
                {
                    fillAmt = cur.amount;
                    fillMax = full.maxFullness;
                }
            }
            catch { }
        }
        return new MaintenanceItemFact(
            cur.objectID.ToString(),
            cur.variation,
            cur.amount,
            max,
            AIInventory.Quantity(cur),
            max > 0 ? AIGearState.RoleOf(cur) : GearRole.None,
            fillAmt,
            fillMax);
    }

    private static MaintenanceSlotFact SnapshotOf(Pending p, string defaultKind)
    {
        if (p == null) return null;
        var req = p.Request;
        var cur = p.Current;
        int max = AIGearState.MaxDurability(cur);
        int fillAmt = 0, fillMax = 0;
        if (max <= 0 && cur.objectID != ObjectID.None)
        {
            try
            {
                if (PugDatabase.TryGetComponent<FullnessCD>(new ObjectDataCD { objectID = cur.objectID, variation = cur.variation, amount = 1 }, out var full) && full.maxFullness > 0)
                {
                    fillAmt = cur.amount;
                    fillMax = full.maxFullness;
                }
            }
            catch { }
        }
        return new MaintenanceSlotFact
        {
            Kind = string.IsNullOrEmpty(req?.Mode) ? defaultKind : req.Mode,
            Mode = req?.Mode ?? "",
            Where = req?.Where ?? "",
            SourceSlot = req != null ? req.SourceSlot : -1,
            InputSlot = req != null ? req.InputSlot : -1,
            ItemId = cur.objectID == ObjectID.None ? "" : cur.objectID.ToString(),
            ItemVariation = cur.variation,
            ItemAmount = cur.amount,
            ItemMax = max,
            ItemQuantity = AIInventory.Quantity(cur),
            ItemRole = max > 0 ? AIGearState.RoleOf(cur) : GearRole.None,
            ItemFillAmount = fillAmt,
            ItemFillMax = fillMax,
            PutConfirmed = p.PutConfirmed,
            Upgraded = p.Upgraded,
            TakeConfirmed = p.TakeConfirmed,
            Posted = p.Posted,
            Observation = p.Observation ?? "",
            Lost = p.Lost,
            AutoNote = p.AutoNote ?? "",
            RetainRunId = p.RetainRunId,
            Leftover = p.Leftover,
        };
    }
}
