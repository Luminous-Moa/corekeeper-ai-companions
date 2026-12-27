// AIUnusedGearFacts — 안 쓰는 물건 정리 X5 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 6장 · 2-7; 묶음 ②): the game reads of the gear facts —
// every gear piece slot by slot (kept apart from the base stock table's reads, 검수 3-2: its ReadOne is not touched): this member's
// bag, every joined AI member's bag and worn slots (all on the one server World), and, for the asking member, the main base's chests
// (the [안 씀] ones apart: GearFacts.UnusedPieces, for the ledger only). Per piece: its kind (objectType), main value (weapon damage at its
// level · MiningIncrease · ArmorIncrease), level, durability and the other effects it gives when equipped. This member's guarded pieces (the hand, the
// chosen hands, the only usable pick / melee) and the plan's pieces are marked (AIShare.UnusedGuards). The rules are Core (AIUnusedGear,
// AIGearJudged); called only while AITestSwitches.ChestSortActive (off: nothing is read). /ai <member> unused facts shows what is read (PERF section unused.facts).
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIUnusedGearFacts
{
    const int EffectsMax = 3;

    // one item → a piece (null: none or not gear)
    internal static GearPiece Piece(World server, ContainedObjectsBuffer x)
    {
        if (x.objectID == ObjectID.None) return null;
        var info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
        if (info == null || !AIChestSort.IsGearType((int)info.objectType)) return null;
        var p = new GearPiece { Item = x.objectID.ToString(), Variation = x.variation, Kind = info.objectType.ToString(), Amount = x.amount, Max = AIGearState.MaxDurability(x) };
        p.Set = AIGearWords.SetTag(p.Item); p.Use = AIGearWords.Use(p.Item);   // unusedfix-8b: from the knowledge graph (Core/AIGearKgData.cs; "" when it has none)
        p.ValueWord = AIUnusedGear.ValueWordOf(p.Kind);
        try
        {
            var em = server.EntityManager;
            var prefab = AIInventory.Prefab(server, new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = x.objectID, variation = x.variation, amount = 1 } });
            var lv = AIGameData.LevelEntity(em, prefab, x.variation, out int level);
            p.Level = Math.Max(0, level);
            ConditionID main = p.ValueWord == "캐기" ? ConditionID.MiningIncrease : p.ValueWord == "방어" ? ConditionID.ArmorIncrease : ConditionID.None;
            int mainSum = 0; bool mainSeen = false; var conds = new List<(int Id, string Name, int Value)>();
            foreach (var e in new[] { lv, prefab })
            {
                if (e == Entity.Null || !em.Exists(e) || !em.HasBuffer<GivesConditionsWhenEquippedBuffer>(e)) continue;
                var b = em.GetBuffer<GivesConditionsWhenEquippedBuffer>(e, true);
                if (b.Length == 0) continue;
                for (int i = 0; i < b.Length; i++)
                {
                    var c = b[i].equipmentCondition;
                    if (main != ConditionID.None && c.id == main) { mainSum += c.value; mainSeen = true; }
                    else conds.Add(((int)c.id, c.id.ToString(), c.value));
                }
                break;   // the level entity's list, else the prefab's (AITunnel.DataMiningBonus's rule)
            }
            // unusedfix-8b (사용자 결정): the effects in the tooltip's words (the knowledge graph's conditions, AIGearWords; none known: the raw id+value),
            // hidden ones out, one description summed; the set tag and, with no effect, the use
            p.Effects = AIGearWords.Effects(conds, AIGearWords.Cond, EffectsMax);
            if (p.ValueWord == "피해") { if (AIGameData.WeaponDamage(em, prefab, x.variation, out int dmg, out _)) p.Value = AIGearWear.WeaponDamage(dmg, p.Amount, p.Max); }
            else if (main != ConditionID.None) p.Value = mainSeen ? mainSum : 0;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"unused: facts of {x.objectID} failed (no value)", e); }
        return p;
    }

    // what one look sees: this member's bag (guards and plan uses marked), every joined AI member's bag and worn slots, and (chests) the main
    // base's chests, the pieces in [안 씀] apart (GearFacts.UnusedPieces). unusedChests: the [안 씀] chests' keys
    internal static GearFacts Read(World server, Entity me, bool chests, out List<string> unusedChests)
    {
        unusedChests = new List<string>();
        var f = new GearFacts { Me = AIAgent.Cur.Name ?? "" };
        using (AIFrameProf.S("unused.facts"))
        {
            foreach (var a in AIPlayerSpikeMod.Joined())
            {
                f.Members.Add(a.Name);
                var pl = a == AIAgent.Cur ? me : AIPlayerSpikeMod.ServerPlayerOf(a);
                try { if (!Member(server, pl, a.Name, f.Pieces)) f.Unread.Add(a.Name); }
                catch (Exception e) { f.Unread.Add(a.Name); AIPlayerSpikeMod.LogError($"unused: {a.Name}'s gear not read (모름)", e); }
            }
            AIShare.UnusedGuards(server, me, f.Me, f.Pieces);
            if (chests) Chests(server, f, unusedChests);
        }
        return f;
    }
    // this member's bag and worn slots only (guards and plan uses marked), and that chest's slots when one is given
    internal static GearFacts ReadMine(World server, Entity me, Entity chest, out List<string> unusedChests)
    {
        unusedChests = new List<string>();
        var f = new GearFacts { Me = AIAgent.Cur.Name ?? "" };
        using (AIFrameProf.S("unused.facts.mine"))
        {
            if (Member(server, me, f.Me, f.Pieces)) AIShare.UnusedGuards(server, me, f.Me, f.Pieces); else f.Unread.Add(f.Me);
            if (chest != Entity.Null) Chest(server, chest, AIShare.UnusedMainRoles(server, out _), f, unusedChests);
        }
        return f;
    }
    // one member's bag (main slots) and worn slots; false: not readable
    static bool Member(World server, Entity pl, string name, List<GearPiece> into)
    {
        var em = server.EntityManager;
        if (pl == Entity.Null || !em.Exists(pl) || !em.HasBuffer<ContainedObjectsBuffer>(pl)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(pl, true);
        foreach (var s in AIInventory.SlotsFor(server, pl, SlotAct.Ledger))
        {
            if (s.slot < 0 || s.slot >= buf.Length) continue;
            var p = Piece(server, buf[s.slot]); if (p == null) continue;
            p.At = s.kind == SlotKind.Hotbar || s.kind == SlotKind.Bag ? GearAt.Bag : GearAt.Worn; p.Owner = name; p.Slot = s.slot; into.Add(p);
        }
        return true;
    }
    // the main base's chests (Disabled ones too, as the base stock reader)
    static void Chests(World server, GearFacts f, List<string> unusedChests)
    {
        var roles = AIShare.UnusedMainRoles(server, out string mainId);
        if (mainId == null) return;
        var em = server.EntityManager;
        var desc = new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>() }, Options = EntityQueryOptions.IncludeDisabledEntities };
        using (var q = em.CreateEntityQuery(desc))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (AIBaseStockReader.BaseOf(t.x, t.y) != mainId) continue;
                Chest(server, e, roles, f, unusedChests);
            }
    }
    // one chest, slot by slot, that of [안 씀] into UnusedPieces. ChestsRead gets it when read; not with the roles not known (whether it is [안 씀] is
    // not known then)
    static void Chest(World server, Entity e, ChestRoleTable roles, GearFacts f, List<string> unusedChests)
    {
        var v = AIBase.View(server, e, float3.zero);
        if (v == null) return;
        var t = AIBody.TileOf(v.pos);
        string key = AIPlaces.ObjectId("chest", v.id.ToString(), t.x, t.y);
        bool unused = roles != null && roles.IsUnused(key);
        if (unused) unusedChests.Add(key);
        if (roles != null) f.ChestsRead.Add(key);
        if (roles != null && roles.Keep(key) && !unused) f.LeftOut.Add(key);
        var into = unused ? f.UnusedPieces : f.Pieces;
        var buf = server.EntityManager.GetBuffer<ContainedObjectsBuffer>(e, true);
        for (int i = v.start; i < v.start + v.slots && i < buf.Length; i++)
        {
            var p = Piece(server, buf[i]); if (p == null) continue;
            p.At = GearAt.Chest; p.Chest = key; p.X = t.x; p.Y = t.y; p.Slot = i - v.start; p.InUnused = unused; into.Add(p);
        }
    }

    // /ai <member> unused facts [kind] — what the reader sees (실기 전 대조, design 6장), and the lines this member would be asked now
    internal static void Command(World server, Entity player, string[] parts)
    {
        string kind = parts.Length > 3 ? parts[3] : null;
        var f = Read(server, player, true, out var unusedChests);
        var sb = new StringBuilder($"unused facts {AIAgent.Cur.Name}: members {string.Join(",", f.Members)}{(f.Unread.Count > 0 ? " (모름 " + string.Join(",", f.Unread) + ")" : "")}, pieces {f.Pieces.Count}, [안 씀] {unusedChests.Count}");
        foreach (var p in f.Pieces)
        {
            if (kind != null && p.Kind != kind) continue;
            sb.Append($"\n  {p.Kind} {p.Item} v{p.Variation} Lv{p.Level} {(p.Value >= 0 ? p.ValueWord + " " + p.Value : "값 없음")} {(p.Max > 0 ? $"{p.Amount}/{p.Max}" : "내구 없음")} {(p.Effects.Count > 0 ? "{" + string.Join(",", p.Effects) + "}" : "")} {AIUnusedGear.Where(p, f.Me)}{(p.Guard ? " 지킴" : "")}{(p.PlanUse.Any ? " " + p.PlanUse.Text : "")}");
        }
        AIPlayerSpikeMod.Log("UNUSED-FACTS " + sb.ToString().Replace("\n", " |"));
        AIPlayerSpikeMod.Reply(sb.ToString());
    }
}
