// AIGearCalcFacts — the game reads of Core/AIGearCalc.cs GearCalcFacts, once for a report of a member whose deep thought is on
// (AIPlanner.Unused.cs GearCalcGather, PERF section rg.gearcalc). Reads only.
using System;
using System.Collections.Generic;
using Unity.Entities;

internal static class AIGearCalcFacts
{
    const int RecentMax = 5;

    // null: not readable
    internal static GearCalcFacts Read(World server, Entity player, ReportFacts f)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return null;
            var c = new GearCalcFacts { Base = AIShareBases.Main(AIShare.SharedBases()).Id };
            Mine(server, player, c);
            foreach (var m in f.StockSnap.Mems)
            {
                if (m.odd == null || m.odd.Count == 0) continue;
                string key = AIPlaces.ObjectId("chest", m.id.ToString(), m.tile.x, m.tile.y);
                foreach (var x in m.odd) c.Odd.Add((key, x.Item, x.Variation, x.State));
            }
            Conditions(em, player, c);
            Foes(c);
            for (int i = f.FightRecords.Count - 1; i >= 0 && c.Recent.Count < RecentMax; i--)
                foreach (string foe in f.FightRecords[i].Enemies.Keys)
                    if (c.Recent.Count < RecentMax && !c.Recent.Contains(foe)) c.Recent.Add(foe);
            foreach (var (name, worn, set) in AIGearSets.SetsNow(server, player))
            {
                var s = new GearCalcSet { Name = name, Worn = worn, Weapon = set.Weapon };
                foreach (string part in GearParts.All) { string want = set.Want(part); if (want != "") s.Want.Add((part, want)); }
                c.Sets.Add(s);
            }
            c.Others = AIGearSets.Awaited(server);
            return c;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear calc: the values were not read (none in this report)", e); return null; }
    }

    static (string Item, int Variation, int State) Thing(ContainedObjectsBuffer x) => (x.objectID.ToString(), x.variation, AIGearCalc.State(x.amount, AIGearState.MaxDurability(x)));

    // the gear on the body, in the presets and in the bag, the tool the body mines with, and the hand
    static void Mine(World server, Entity player, GearCalcFacts c)
    {
        var em = server.EntityManager;
        var slots = AIInventory.SlotsFor(server, player, SlotAct.Ledger);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        foreach (var s in slots)
        {
            if (s.slot < 0 || s.slot >= buf.Length || !Counts(buf[s.slot])) continue;
            var x = Thing(buf[s.slot]);
            string set = s.kind == SlotKind.SetSlot ? AIGearSets.NameOf(s.preset) : "";
            c.Mine.Add((x.Item, x.Variation, x.State, s.kind == SlotKind.Pack ? "pack" : s.kind == SlotKind.Worn ? "worn" : set != "" ? "set:" + set : "bag"));
        }
        AIBody.CanHoldAt(server, player, true, out _, out _, out int tool);
        if (AIInventory.Read(server, player, tool, out var t) && t.objectID != ObjectID.None) { var x = Thing(t); if (x.State >= 0) c.Tool = x; }
        if (em.HasComponent<EquippedObjectCD>(player))
        {
            var held = em.GetComponentData<EquippedObjectCD>(player).containedObject;
            if (held.objectID != ObjectID.None) c.Held = Thing(held);
        }
    }
    static bool Counts(ContainedObjectsBuffer x)
    {
        if (x.objectID == ObjectID.None) return false;
        var info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
        if (info == null) return false;
        switch (info.objectType)
        {
            case ObjectType.Helm: case ObjectType.BreastArmor: case ObjectType.PantsArmor: case ObjectType.Necklace: case ObjectType.Ring: case ObjectType.Offhand:
            case ObjectType.MeleeWeapon: case ObjectType.Bag: case ObjectType.Lantern: return true;
            default: return false;
        }
    }

    // the lists the game sums (SummarizeConditionsSystem), the gear's own apart: skills, talents, the souls that are on and the permanent conditions last,
    // the other conditions pass
    static void Conditions(EntityManager em, Entity player, GearCalcFacts c)
    {
        if (em.HasBuffer<SkillConditionsBuffer>(player))
        {
            var b = em.GetBuffer<SkillConditionsBuffer>(player, true);
            for (int i = 0; i < b.Length; i++) Add(c.Last, b[i].conditionData);
        }
        if (em.HasBuffer<SkillTalentConditionsBuffer>(player))
        {
            var b = em.GetBuffer<SkillTalentConditionsBuffer>(player, true);
            for (int i = 0; i < b.Length; i++) Add(c.Last, b[i].conditionData);
        }
        if (em.HasBuffer<SoulsConditionsBuffer>(player) && em.HasComponent<CollectedAndEnabledSoulsMask>(player))
        {
            var on = em.GetComponentData<CollectedAndEnabledSoulsMask>(player);
            var b = em.GetBuffer<SoulsConditionsBuffer>(player, true);
            for (int i = 0; i < b.Length; i++) if (on.HasSoulEnabled(b[i].soulID)) Add(c.Last, b[i].conditionData);
        }
        if (em.HasBuffer<ConditionsBuffer>(player))
        {
            var table = ConditionsTable.GetTable();
            var b = em.GetBuffer<ConditionsBuffer>(player, true);
            for (int i = 0; i < b.Length; i++)
            {
                var d = b[i].condition.conditionData;
                Add(table.GetConditionInfo(d.conditionID).isPermanent ? c.Last : c.Timed, d);
            }
        }
        if (em.HasBuffer<SummarizedConditionsBuffer>(player))
        {
            var b = em.GetBuffer<SummarizedConditionsBuffer>(player, true);
            for (int i = 0; i < b.Length; i++) if (b[i].value != 0) c.Sum[i] = b[i].value;
        }
    }
    static void Add(Dictionary<int, int> to, ConditionData d)
    {
        if (d.value == 0) return;
        to.TryGetValue((int)d.conditionID, out int was); to[(int)d.conditionID] = was + d.value;
    }

    // one hit of every kind seen, as the combat script reckons it from the game facts; a kind with no damage there is left out
    static void Foes(GearCalcFacts c)
    {
        foreach (int id in AIKnowledge.SeenKinds())
        {
            if (AIGameFacts.Monster(id, 0, out var gm) != GameFactsHit.Found) continue;
            string name = ((ObjectID)id).ToString();
            var hit = AICombatFacts.TakenInFromFacts(gm, name);
            if (hit.Data <= 0 && hit.KindData <= 0) continue;
            c.Foes.Add((name, AICombatFacts.BaseOf(hit, CombatScriptParams.Default, out _), hit.Boss));
        }
    }
}
