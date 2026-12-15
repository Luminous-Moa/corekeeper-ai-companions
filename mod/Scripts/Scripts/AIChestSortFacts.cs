// 기지 공용 상자 분류 정리 K2 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 1-1 · 7-2 K2): what the game says of one
// item for the six groups (Core/AIChestSort.Group) — objectType, tileType, the prefab's ObjectCategoryTagsCD, chest / station / bomb
// components, seed (AIFarm.IsSeed), healing (AIItems.HealInfo), the ProcessResources stations' inputs and outputs (AISmelt's catalog),
// the stack size. Cached per ObjectID (game data does not change in a run).
// Called by the test command /ai sort facts (behind testcmds.on) and, K3, by the chest place check's 'what it would be for'
// (AIShare.ChestSort.cs, only behind chestsort.on — core-tests SORT-K2 / SORT-K3 read the callers).
using System;
using System.Collections.Generic;
using System.Text;
using PugTilemap;
using Unity.Entities;

public static class AIChestSortFacts
{
    static readonly Dictionary<ObjectID, ItemFacts> _cache = new Dictionary<ObjectID, ItemFacts>();
    static HashSet<ObjectID> _smeltIn, _smeltOut;

    public static ItemFacts Read(World server, ObjectID id)
    {
        if (_cache.TryGetValue(id, out var c)) return c;
        var f = new ItemFacts { Name = id.ToString(), Stack = AIShareClaims.RoomUnknown };
        bool failed = false;
        try
        {
            ObjectInfo info = id == ObjectID.None ? null : PugDatabase.GetObjectInfo(id, 0);
            if (info != null)
            {
                f.Known = true;
                f.ObjectType = (int)info.objectType; f.TileType = (int)info.tileType;
                f.Stack = info.isStackable ? AIShareClaims.RoomUnknown : 1;
                var em = server.EntityManager; Entity p = Prefab(server, id);
                if (p != Entity.Null)
                {
                    if (em.HasComponent<ObjectCategoryTagsCD>(p)) { f.Tags = em.GetComponentData<ObjectCategoryTagsCD>(p).tagsBitMask; f.TagsKnown = true; }
                    f.IsStation = em.HasBuffer<CanCraftObjectsBuffer>(p);
                    f.IsExplosive = em.HasComponent<IsExplosiveCD>(p);
                }
                f.IsChest = AIBase.IsChestItem(server, id);
                f.IsSeed = AIFarm.IsSeed(server, id);
                f.Heals = !string.IsNullOrEmpty(AIItems.HealInfo(server, id, 0));
                Smelt(server);
                var si = _smeltIn ?? _smeltNow.ins; var so = _smeltOut ?? _smeltNow.outs;
                f.SmeltIn = si != null && si.Contains(id); f.SmeltOut = so != null && so.Contains(id);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"chestsort: facts of {id} failed (no group)", e); f.Known = false; failed = true; }
        // review-k12 C6 (K3 reads these in play): a failed read, or one made while the smelt catalog was still empty, is not kept — asked again
        if (!failed && _smeltIn != null) _cache[id] = f;
        return f;
    }
    public static int Group(World server, ObjectID id) => AIChestSort.Group(Read(server, id));

    static Entity Prefab(World server, ObjectID id)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
        {
            if (q.CalculateEntityCount() != 1) return Entity.Null;
            return PugDatabase.GetPrimaryPrefabEntity(id, q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob, 0);
        }
    }
    // the inputs and outputs of the ProcessResources stations that smelt ore (Core AIChestSort.SmeltSets: a station counts when a recipe
    // takes an item of the ore tile type; review-k12 A1: TableSaw · EggIncubator · GlassSmelter are ProcessResources too, so not all of them)
    static void Smelt(World server)
    {
        if (_smeltIn != null) return;
        int nowT = Environment.TickCount;
        if (_smeltNow.ins != null && unchecked(nowT - _smeltTriedAt) < 10000) return;   // an empty catalog is read again at most every 10 s
        _smeltTriedAt = nowT;
        var stations = new List<IList<AIChestSort.ProcessRecipe>>(); var names = new Dictionary<string, ObjectID>();
        foreach (ObjectID st in Enum.GetValues(typeof(ObjectID)))
        {
            if (st == ObjectID.None || !AISmelt.IsProcessStation(server, st)) continue;
            var rs = new List<AIChestSort.ProcessRecipe>();
            foreach (var r in AISmelt.StationRecipes(server, st))
            {
                var pr = new AIChestSort.ProcessRecipe { Output = r.ToString() }; names[pr.Output] = r;
                var info = PugDatabase.GetObjectInfo(r, 0);
                if (info?.requiredObjectsToCraft != null)
                    foreach (var m in info.requiredObjectsToCraft) { var mi = PugDatabase.GetObjectInfo(m.objectID, 0); pr.Inputs.Add((m.objectID.ToString(), mi == null ? 0 : (int)mi.tileType)); names[m.objectID.ToString()] = m.objectID; }
                rs.Add(pr);
            }
            stations.Add(rs);
        }
        var ins = new HashSet<string>(StringComparer.Ordinal); var outs = new HashSet<string>(StringComparer.Ordinal);
        AIChestSort.SmeltSets(stations, ins, outs);
        var si = new HashSet<ObjectID>(); var so = new HashSet<ObjectID>();
        foreach (var n in ins) si.Add(names[n]);
        foreach (var n in outs) so.Add(names[n]);
        // review-k12 C6: an empty catalog (asked too early: no smelting station found yet) is not kept — read again on the next ask
        if (si.Count == 0 && so.Count == 0) { _smeltNow = (si, so); return; }
        _smeltIn = si; _smeltOut = so;
    }
    static (HashSet<ObjectID> ins, HashSet<ObjectID> outs) _smeltNow;
    static int _smeltTriedAt;

    static string Text(ObjectID id, ItemFacts f)
    {
        int g = AIChestSort.Group(f);
        var tags = new List<string>();
        if (f.TagsKnown) foreach (ObjectCategoryTag t in Enum.GetValues(typeof(ObjectCategoryTag))) if (t != ObjectCategoryTag.None && ObjectCategoryTagsCD.HasTag(f.Tags, t)) tags.Add(t.ToString());
        var flags = new List<string>();
        if (f.IsSeed) flags.Add("씨앗"); if (f.Heals) flags.Add("회복"); if (f.SmeltIn) flags.Add("제련 재료"); if (f.SmeltOut) flags.Add("제련 결과");
        if (f.IsChest) flags.Add("상자"); if (f.IsStation) flags.Add("시설"); if (f.IsExplosive) flags.Add("폭탄");
        return $"{id} → {ChestGroup.Name(g)} (type {(f.Known ? ((ObjectType)f.ObjectType).ToString() : "-")} {f.ObjectType}, tile {f.TileType}, 쌓기 {(f.Stack >= AIShareClaims.RoomUnknown ? "예" : "1")}, 태그 {(f.TagsKnown ? (tags.Count == 0 ? "없음" : string.Join(",", tags)) : "못 읽음")}{(flags.Count == 0 ? "" : ", " + string.Join("·", flags))})";
    }

    // TEST ONLY: /ai sort facts — the six-way split of every item of the game database and of this member's bag;
    // /ai sort facts <item> — one item's facts and group
    public static void Command(World server, Entity player, string[] parts)
    {
        string sub = parts.Length > 2 ? parts[2].ToLowerInvariant() : "";
        if (sub != "facts" && sub != "사실") { AIPlayerSpikeMod.Reply(AITestSwitches.ChestSortActive ? "[시험용] /ai sort facts [물건] — 상자 분류(6갈래)에 쓰는 게임 사실. 다시 정리: /ai <멤버> sort now|plan|off" : "[시험용] /ai sort facts [물건] — 상자 분류(6갈래)에 쓰는 게임 사실. 정리 동작(now·plan·off)은 아직 없음"); return; }   // K7: the sort words only while it runs (off: as before)
        string bad = (int)ObjectCategoryTag.Ore != ChestTags.Ore || (int)ObjectCategoryTag.Wood != ChestTags.Wood || (int)ObjectCategoryTag.Stone != ChestTags.Stone
            || (int)ObjectCategoryTag.Sand != ChestTags.Sand || (int)ObjectCategoryTag.Seed != ChestTags.Seed || (int)ObjectCategoryTag.PetEgg != ChestTags.PetEgg
            || (int)TileType.ore != AIChestSort.TileOre ? " · 경고: ChestTags 번호가 게임 ObjectCategoryTag와 다름" : "";
        string text;
        if (parts.Length > 3)
        {
            if (!AIGoals.TryItemPublic(parts[3], out var id, out _)) { AIPlayerSpikeMod.Reply($"[시험용] sort facts: 물건 '{parts[3]}'을(를) 모름"); return; }
            text = "[시험용] 상자 분류 사실: " + Text(id, Read(server, id)) + bad;
        }
        else
        {
            var all = new int[ChestGroup.Count + 1]; int n = 0;
            foreach (ObjectID id in Enum.GetValues(typeof(ObjectID)))
            {
                if (id == ObjectID.None) continue;
                var info = PugDatabase.GetObjectInfo(id, 0);
                if (info == null || info.objectType == ObjectType.NonObtainable || info.objectType == ObjectType.Creature || info.objectType == ObjectType.PlayerType) continue;
                all[AIChestSort.Group(Read(server, id))]++; n++;
            }
            var sb = new StringBuilder($"[시험용] 상자 분류 사실: 게임 물건 {n}개 —");
            for (int g = 1; g <= ChestGroup.Count; g++) sb.Append($" {ChestGroup.Short(g)} {all[g]}");
            sb.Append($" · 분류 안 됨 {all[0]}");
            var em = server.EntityManager; var bag = new List<string>();
            if (em.HasBuffer<ContainedObjectsBuffer>(player))
            {
                var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                int end = AIBody.MainEnd(em, player, buf.Length); var seen = new HashSet<ObjectID>();
                for (int i = 0; i < end; i++) { var id = buf[i].objectID; if (id != ObjectID.None && seen.Add(id)) bag.Add($"{id}:{ChestGroup.Short(Group(server, id))}"); }
            }
            sb.Append($" · 가방 {(bag.Count == 0 ? "없음" : string.Join(" ", bag))}{bad}");
            text = sb.ToString();
        }
        AIPlayerSpikeMod.Log("SORT TEST-ONLY " + text);
        AIPlayerSpikeMod.Reply(text);
    }
}
