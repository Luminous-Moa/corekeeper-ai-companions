// AIFarm — the world's shared field: dig plots with a hoe, plant seeds, water them, harvest ripe crops (먹거리 자급
// 조각 2; report work/2026-11/2026-11-04-먹거리-자급/2-농사.md, session 코어키퍼-AI-캐릭터).
//
// Game rules (decompiled game code):
// - Aim: with ClientInput.wasAiming the placement spot of a held tool/placeable is the aimed point
//   (PlacementHandler.FindPlaceablePositionFromMouseOrJoystick: mouseOrJoystickWorldPoint clamped to a box of
//   (size + 1.5) around the player, rounded to a tile), else a tile in the facing direction. The mod aims at the tile.
// - Hoe (HoeSlot.UpdateEquipment / Dig, second interact held, cooldown 0.4 s): ground of a hoeable tileset
//   (EquipmentSlotConstantCD.hoeableGroundTilesets) becomes dugUpGround (HOE_GROUND); a ripe plant (PlantCD + GrowingCD
//   at the last stage, or a wild Mushroom) is harvested: destroyed with its drop + PlayerController.OnHarvest
//   (HARVEST_PLANTS); dug-up / watered ground with nothing ripe on it is FLATTENED (undone). So the hoe is only used on
//   ground or a ripe crop, with one short press per target (FarmSkill), never held.
// - Seed: a placeable item (PlaceObjectSlot); where it may be placed comes from the seed prefab's data (dug-up ground;
//   checked in play, test plan F4).
// - Water can (WaterCanSlot.PlaceItem, cooldown 0.35 s): aimed at water (not lava, tileset 3) it refills to the prefab's
//   FullnessCD.maxFullness; aimed at dug-up ground while it holds water, the tile becomes wateredGround and the can loses 5.
// - Growth (PlantsGrowingSystem): a crop's stage timer runs only while its tile is wateredGround (re-checked by a timer
//   entity); each stage takes the prefab's stage time (ObjectPropertiesCD); at the last stage it is ripe
//   (HasFinishedGrowingCD) and the watered layer is removed — water again after replanting.
// The field is the world's: every member tends every plot, whoever dug it (AIFarmPlotBook, one ledger per
// world). The field a member tends is the base it stands in (or the nearest base; no field outside the bases):
// new plots come from that base's farm room (the plan's tiles, the farm zone's tiles, the ground inside the base); when the room runs
// short the base design is asked for it (a first field, a wider zone, a plan made again for the seeds at hand). A crop still growing is
// left to grow, whoever planted it (AIFarmPlotBook.FieldUnripe).
using System;
using System.Collections.Generic;
using System.Text;
using Pug.Properties;
using PlayerEquipment;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIFarm
{
    public const int WaterPerUse = 5;         // WaterCanSlot.WATER_CONSUMPTION_PER_USE
    public const string Rule = "씨앗은 괭이로 일군 땅(판 땅)에 심고, 물 준 땅에서만 자람(다 자라면 물기가 사라져 다시 심으면 다시 물을 줘야 함). 괭이는 빈 땅을 일구고 다 자란 작물을 거둠(판 땅을 다시 괭이질하면 평평해져서 쓰지 않음). 물뿌리개는 물(용암 아님) 옆에서 채우고 한 번에 5씩 씀(작물 없는 판 땅에 미리 줘도 됨). 괭이가 없으면 다 자란 작물을 쳐서도 거둠. 씨앗 뿌리개는 가방 앞쪽 첫 씨앗을 도구 범위에 한꺼번에 심음";

    // ---- per-character state (multi-AI): AIAgent.Cur's Slots[13]; the field itself is the world's (AIFarmPlotBook)
    private sealed class State
    {
        public readonly Dictionary<int2, long> water = new Dictionary<int2, long>();   // known water tiles (not lava), last seen
        public readonly HashSet<int2> growthLogged = new HashSet<int2>();
        public readonly FarmChecked checkedPlots = new FarmChecked();
        public float lastWaterScan = -999f;
        public bool waterNeedsImportCompact;
        public int harvested;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Farm);
    private static State S => StateOf(AIAgent.Cur);

    public static bool IsPlot(int2 t) => AIFarmPlotBook.Has(t);   // a tile of the world's field, whoever dug it
    public static List<int2> FieldTiles(float3 me) => AIFarmPlotBook.Field(AIBody.TileOf(me));   // the field a member at me tends (AIFarmScope)
    public static IEnumerable<int2> KnownWaterTiles => S.water.Keys;
    internal static int KnownWaterCount => S.water.Count;
    internal static int HarvestedCount => S.harvested;

    // ------------------------------------------------------------------ memory (memory.json via AIMemory)

    // Live per-member active FarmSkill registry so multiple AIs avoid targeting the same farm tiles simultaneously.
    private static readonly Dictionary<string, FarmSkill> _activeFarmSkills = new Dictionary<string, FarmSkill>(StringComparer.Ordinal);
    internal static void RegisterActiveSkill(string memberId, FarmSkill skill)
    {
        if (string.IsNullOrEmpty(memberId) || skill == null) return;
        _activeFarmSkills[memberId] = skill;
    }
    internal static void UnregisterActiveSkill(FarmSkill skill)
    {
        if (skill == null || _activeFarmSkills.Count == 0) return;
        string removeKey = null;
        foreach (var kv in _activeFarmSkills)
            if (ReferenceEquals(kv.Value, skill)) { removeKey = kv.Key; break; }
        if (removeKey != null) _activeFarmSkills.Remove(removeKey);
    }
    private static List<int2> ExcludePeerClaimedForMe(string act, List<int2> targets, bool allowAllExcluded)
    {
        if (targets == null || targets.Count == 0 || string.IsNullOrEmpty(act) || act == "fill" || _activeFarmSkills.Count == 0)
            return targets;
        string me = AIAgent.Cur?.Id ?? "";
        HashSet<int2> claimed = null;
        List<string> stale = null;
        foreach (var kv in _activeFarmSkills)
        {
            var sk = kv.Value;
            if (sk == null || sk.Status != SkillStatus.Running)
            {
                if (stale == null) stale = new List<string>();
                stale.Add(kv.Key);
                continue;
            }
            if (string.Equals(kv.Key, me, StringComparison.Ordinal) || !string.Equals(sk.ActMode, act, StringComparison.Ordinal))
                continue;
            if (claimed == null) claimed = new HashSet<int2>();
            sk.CollectRemainingTiles(claimed);
        }
        if (stale != null)
            for (int i = 0; i < stale.Count; i++) _activeFarmSkills.Remove(stale[i]);
        return AIFarmPlotOrder.ExcludePeerClaimed(targets, claimed, allowAllExcluded);
    }

    public static void ClearMemory()
    {
        var s = S; s.water.Clear(); s.waterNeedsImportCompact = false; s.growthLogged.Clear(); ClearFarmMemory();
        string me = AIAgent.Cur?.Id;
        if (!string.IsNullOrEmpty(me)) _activeFarmSkills.Remove(me);
    }
    // 기억 SQLite B6 W12: what this memory holds now (copies; reads only) for the memory database's attach snapshot
    internal static List<(int2 tile, long seen)> WaterNow() { var l = new List<(int2, long)>(); foreach (var kv in S.water) l.Add((kv.Key, kv.Value)); return l; }

    public static void Import(AIMemory.Data d)
    {
        var s = S;
        for (int i = 0; d.waterXY != null && 2 * i + 1 < d.waterXY.Length; i++)
            s.water[new int2(d.waterXY[2 * i], d.waterXY[2 * i + 1])] = d.waterSeen != null && i < d.waterSeen.Length ? d.waterSeen[i] : 0;
        if (s.water.Count > 1)
        {
            string wid = AIPlayerSpikeMod.WorldId;
            if (!string.IsNullOrEmpty(wid) && AIBase.BasesLoaded(wid))
            {
                s.waterNeedsImportCompact = false;
                if (AIFarmPlotOrder.DedupeAndTrimWater(s.water, AIBase.BaseTile).Count > 0) AIMemory.MarkDirty();
            }
            else
            {
                s.waterNeedsImportCompact = true;
            }
        }
    }

    public static void Export(AIMemory.Data d)
    {
        var s = S;
        var wxy = new List<int>(); var wsn = new List<long>();
        foreach (var kv in s.water) { wxy.Add(kv.Key.x); wxy.Add(kv.Key.y); wsn.Add(kv.Value); }
        d.waterXY = wxy.ToArray(); d.waterSeen = wsn.ToArray();
    }

    // a plot a member dug: into the world's field
    public static void NotePlot(int2 t) => AIFarmPlotBook.Note(t, $"dug by {AIAgent.Cur?.Name}, {math.distance((float2)t, (float2)AIBase.BaseTile):F0} tiles from base");

    public static void NoteHarvest(int n) { S.harvested += n; }

    // Called from AIMemory.Observe (about once per second): a plot whose tile is in view without dug-up / watered
    // ground on two observations in a row is forgotten (flattened or built over). Water tiles in view are remembered
    // (every 5 s), and a remembered one seen without water is forgotten.
    public static void Observe(World server, Entity player, float3 pos, long unix) => Observe(server, player, pos, unix, null);

    internal static void Observe(World server, Entity player, float3 pos, long unix, AIMemoryChanges changes)
    {
        var s = S;
        var tr = new AITileReader(server);
        foreach (var t in new List<int2>(AIFarmPlotBook.Tiles))
            if (AIVision.CanSee(pos, t)) AIFarmPlotBook.ObserveGone(t, IsDug(tr, t));
        float now = Time.realtimeSinceStartup;
        if (now - s.lastWaterScan < 5f) return;
        s.lastWaterScan = now;
        var view = AIVision.ViewRect(pos);
        bool changed = false;
        string wid = AIPlayerSpikeMod.WorldId;
        bool basesReady = !string.IsNullOrEmpty(wid) && AIBase.BasesLoaded(wid);
        if (s.waterNeedsImportCompact && basesReady)
        {
            s.waterNeedsImportCompact = false;
            var impEvicted = AIFarmPlotOrder.DedupeAndTrimWater(s.water, AIBase.BaseTile);
            if (impEvicted.Count > 0)
            {
                changed = true;
                for (int i = 0; i < impEvicted.Count; i++) changes?.Water.Add((impEvicted[i], false));
            }
        }
        var seenWater = new List<int2>();
        for (int x = view.X0; x <= view.X1; x++)
            for (int z = view.Y0; z <= view.Y1; z++)
            {
                var t = new int2(x, z);
                bool w = IsWater(tr, t) && HasStand(tr, t);
                if (w) seenWater.Add(t);
                else if (s.water.Remove(t)) { changed = true; changes?.Water.Add((t, false)); }
            }
        for (int i = 0; i < seenWater.Count; i++)
        {
            var t = seenWater[i];
            if (s.water.ContainsKey(t))
            {
                s.water[t] = unix;
                changes?.WaterSeen.Add(t);
            }
            else if (!AIFarmPlotOrder.HasNearbyWater(s.water, t))
            {
                s.water[t] = unix;
                changed = true;
                changes?.Water.Add((t, true));
                changes?.WaterSeen.Add(t);
            }
        }
        if (basesReady || string.IsNullOrEmpty(wid))
        {
            var capEvicted = AIFarmPlotOrder.TrimWaterMemory(s.water, AIBase.BaseTile);
            if (capEvicted.Count > 0)
            {
                changed = true;
                for (int i = 0; i < capEvicted.Count; i++) changes?.Water.Add((capEvicted[i], false));
            }
        }
        AIFarmPlotBook.Adopt(server, player, tr, pos, view);
        RefreshPersistentFarmInView();
        if (changed) AIMemory.MarkDirty();
    }

    // ------------------------------------------------------------------ tiles

    // 칸 읽기 빠른 길 2: a dugUpGround or wateredGround layer (IsDug) / a wateredGround layer (IsWatered) anywhere in the
    // cell's layers, from one pass without a List
    public static bool IsDug(AITileReader tr, int2 t) { tr.Read(t, out var c); return c.HasDug; }
    public static bool IsWatered(AITileReader tr, int2 t) { tr.Read(t, out var c); return c.HasWatered; }
    public static bool IsWater(AITileReader tr, int2 t)
    {
        var top = tr.Top(t);
        return top.tileType == TileType.water && top.tileset != 3;
    }
    private static bool HasStand(AITileReader tr, int2 t)
    {
        for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) if ((x != 0 || y != 0) && tr.Walkable(t + new int2(x, y))) return true;
        return false;
    }

    // A walkable tile next to t (8 neighbours, not t), known to the AI, nearest to `me`; false if none. hit (farmfix A
    // P2): the 4 side neighbours only (Core AIFarmApproach.StandOk: a swing from a diagonal one has the crop 1.0 to its side),
    // a crop on it or not (a crop tile is walkable; InHit keeps the target the nearest to the swing's point).
    public static bool StandFor(World server, Entity player, AITileReader tr, float3 me, int2 t, out int2 stand, bool hit = false)
    {
        stand = t; float best = float.MaxValue; bool found = false;
        // not a tile covered by an object (a pot or chest next to the field: harvest walked at the pot's tile for 40 s,
        // ai2 2026-11-04 F6)
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        var shut = AIEdge.ShutDoorsNear(server, t, 1);   // 검수 S2: the one stand rule (no shut door either)
        for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            {
                var n = t + new int2(x, y);
                if (!AIFarmApproach.StandOk(x, y, hit)) continue;
                if (!AIEdge.StandOk(tr, n, blocked, shut) || !(AIVision.CanSee(me, n) || AITravel.Known(n))) continue;
                if (IsPlot(n) && (x != 0 && y != 0)) continue;   // prefer not to stand on a diagonal plot (crops)
                float d = math.distance(me.xz, (float2)n) + (x != 0 && y != 0 ? 0.3f : 0f);
                if (d < best) { best = d; stand = n; found = true; }
            }
        return found;
    }

    private static readonly List<int> _hoeable = new List<int>();
    private static bool _hoeableRead;
    private static bool Hoeable(World server, Entity player, int tileset)
    {
        if (!_hoeableRead)
        {
            try
            {
                var em = server.EntityManager;
                if (em.HasComponent<EquipmentSlotConstantCD>(player))
                {
                    var c = em.GetComponentData<EquipmentSlotConstantCD>(player);
                    if (c.hoeableGroundTilesets.IsCreated)
                    {
                        ref var arr = ref c.hoeableGroundTilesets.Value;
                        for (int i = 0; i < arr.Length; i++) _hoeable.Add((int)arr[i]);
                        _hoeableRead = true;
                        AIPlayerSpikeMod.Log($"FARM: hoeable ground tilesets (game data) [{string.Join(", ", _hoeable.ConvertAll(x => ((Tileset)x).ToString()))}]");
                    }
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("farm: hoeable tilesets read failed", e); _hoeableRead = true; }
        }
        return _hoeable.Count == 0 || _hoeable.Contains(tileset);   // unknown list: let the hoe try (a failed tile is noted)
    }
    // 기지 설계 B8b (AIBasePlan.cs, the map's ',' ground the hoe cannot till): the same list, null while it is not known
    internal static bool? HoeableKnown(World server, Entity player, int tileset)
    {
        bool h = Hoeable(server, player, tileset);
        return _hoeable.Count == 0 ? (bool?)null : h;
    }
    // 기지 설계 B10 (AIBasePlan.cs, the farm plan's grounds 5.4 사실 4): the hoeable tilesets (the game's order), empty while not known
    internal static List<int> HoeableTilesets(World server, Entity player)
    {
        Hoeable(server, player, 0);
        return new List<int>(_hoeable);
    }
    // 기지 설계 B10 (the farm_plan's fact line 5.2 '자람 약 n초'): a seed's whole growing time (its stages and what it turns into); 0: not known
    internal static int GrowSeconds(World server, ObjectID seed)
    {
        var d = GrowData(server, seed);
        return (int)math.round(d.secs + LaterSeconds(server, d.next));
    }

    // True when the seed prefab or any object along its growth chain (-1534320058, up to 4 steps) carries RootPlantCD.
    internal static bool IsRootPlantSeed(World server, ObjectID seed)
    {
        ObjectID cur = seed;
        for (int i = 0; i <= 4 && cur != ObjectID.None; i++)
        {
            var d = GrowData(server, cur);
            if (d.isRoot) return true;
            cur = d.next;
        }
        return false;
    }

    // ------------------------------------------------------------------ crops

    // later: seconds of the objects it turns into after its last stage (a seed becomes a plant: PlantsGrowingSystem,
    // property -1534320058 = the object to grow into; that object starts at stage 0 on the same watered tile), so
    // "ripe in" counts the whole chain (a seed's own 120 s plus the plant's 2 x 240 s, ai2 2026-11-04 F5).
    // root: RootPlantCD (RootPlant, CoralRootPlant, GleamRootPlant) — no hoe target, harvested by hitting it (farmfix B)
    public struct Crop { public Entity e; public ObjectID id; public int variation; public bool ripe, root; public int stage, stages; public float stageTime, timer, later; public ObjectID harvest, next; public int n; }

    private static readonly Dictionary<ObjectID, (float secs, ObjectID next, bool isRoot)> _growData = new Dictionary<ObjectID, (float, ObjectID, bool)>();

    // Whole growing time of an object kind from its prefab (stages x stage time), next object, and RootPlantCD flag; cached only on successful prefab lookup.
    private static (float secs, ObjectID next, bool isRoot) GrowData(World server, ObjectID id)
    {
        if (id == ObjectID.None) return (0f, ObjectID.None, false);
        if (_growData.TryGetValue(id, out var d)) return d;
        d = (0f, ObjectID.None, false);
        if (server == null || !server.IsCreated) return d;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                    Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                    if (prefab != Entity.Null)
                    {
                        bool isRoot = em.HasComponent<RootPlantCD>(prefab);
                        int st = 0; float t = 0f; ObjectID nx = ObjectID.None;
                        if (em.HasComponent<ObjectPropertiesCD>(prefab))
                        {
                            var pr = em.GetComponentData<ObjectPropertiesCD>(prefab);
                            try { st = pr.Get<int>(1963487001); } catch { }
                            try { t = pr.Get<float>(-965595447); } catch { }
                            try { if (!pr.TryGet<ObjectID>(-1534320058, out nx)) nx = ObjectID.None; } catch { nx = ObjectID.None; }
                        }
                        d = (math.max(0, st) * math.max(0f, t), nx, isRoot);
                        _growData[id] = d;
                    }
                }
            }
        }
        catch { }
        return d;
    }

    private static float LaterSeconds(World server, ObjectID next)
    {
        float s = 0f;
        for (int i = 0; i < 4 && next != ObjectID.None; i++)
        {
            var d = GrowData(server, next);
            s += d.secs;
            next = d.next;
        }
        return s;
    }

    // Plants (GrowingCD or PlantCD) in view by tile.
    public static Dictionary<int2, Crop> CropsInView(World server, float3 me)
    {
        var res = new Dictionary<int2, Crop>();
        var em = server.EntityManager;
        foreach (var ct in new[] { ComponentType.ReadOnly<GrowingCD>(), ComponentType.ReadOnly<PlantCD>() })
            using (var q = em.CreateEntityQuery(ct, ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<ObjectDataCD>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    float3 p = em.GetComponentData<LocalTransform>(e).Position;
                    if (!AIVision.CanSee(me, p.xz)) continue;
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    if (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) continue;
                    int2 t = AIBody.TileOf(p);
                    if (res.ContainsKey(t)) continue;
                    res[t] = Read(server, e);
                }
        return res;
    }

    public static Crop Read(World server, Entity e)
    {
        var em = server.EntityManager;
        var obj = em.GetComponentData<ObjectDataCD>(e);
        var c = new Crop { e = e, id = obj.objectID, variation = obj.variation, root = em.HasComponent<RootPlantCD>(e) };
        bool props = em.HasComponent<ObjectPropertiesCD>(e);
        ObjectPropertiesCD pr = props ? em.GetComponentData<ObjectPropertiesCD>(e) : default;
        if (em.HasComponent<GrowingCD>(e))
        {
            var g = em.GetComponentData<GrowingCD>(e);
            c.stage = g.currentStage;
            if (props)
            {
                try { c.stages = pr.Get<int>(1963487001); } catch { }
                try { c.stageTime = pr.Get<float>(-965595447); } catch { }
                try { c.ripe = g.HasFinishedGrowing(pr); } catch { }
                try { if (pr.TryGet<ObjectID>(-1534320058, out var nx)) c.next = nx; } catch { }
            }
        }
        if (c.next != ObjectID.None) c.later = LaterSeconds(server, c.next);   // a seed: add the plant it turns into
        if (em.HasComponent<HasFinishedGrowingCD>(e)) c.ripe = true;
        if (em.HasComponent<PlantCD>(e)) { var pc = em.GetComponentData<PlantCD>(e); c.harvest = pc.objectToDropWhenHarvested; c.n = math.max(1, pc.numberOfPlantsToDrop); }
        if (em.HasComponent<GrowTimerRefCD>(e))
        {
            var r = em.GetComponentData<GrowTimerRefCD>(e);
            if (r.GrowTimerEntity != Entity.Null && em.Exists(r.GrowTimerEntity) && em.HasComponent<GrowTimerCD>(r.GrowTimerEntity))
            {
                var gt = em.GetComponentData<GrowTimerCD>(r.GrowTimerEntity);
                c.timer = gt.Value;
                if (c.stageTime <= 0f) c.stageTime = gt.StageTime;
            }
        }
        return c;
    }

    // Seconds until ripe while watered; -1 = unknown (not watered, no stage data).
    public static float SecondsLeft(Crop c, bool watered)
    {
        if (c.ripe) return 0f;
        if (!watered || c.stages <= 0 || c.stageTime <= 0f) return -1f;
        return math.max(0, c.stages - c.stage - 1) * c.stageTime + math.max(0f, c.stageTime - c.timer) + c.later;
    }

    // ------------------------------------------------------------------ items

    // A seed: a placeable item whose prefab grows (GrowingCD); harvest = the prefab's PlantCD drop (None = not known).
    public static bool IsSeed(World server, ObjectID id, out ObjectID harvest) => SeedConfirmed(server, id, 0, out harvest);
    public static bool IsSeed(World server, ObjectID id) => IsSeed(server, id, out _);

    // A seed worth planting for food: its harvest fills hunger, or its harvest is not in the data (try it).
    public static bool IsFoodSeed(World server, ObjectID id) => IsSeed(server, id, out var h) && (h == ObjectID.None || AIFood.HungerAdd(server, h, 0) > 0);

    // Confirmed seeds in the bag (hotbar included, cursor slot not): one entry per kind, most first.
    public static List<(ObjectID id, int count, ObjectID harvest)> SeedsInBag(World server, Entity player)
    {
        var d = new Dictionary<ObjectID, int>();
        var em = server.EntityManager;
        if (em.HasBuffer<ContainedObjectsBuffer>(player))
        {
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            int end = em.HasComponent<CraftingCD>(player) ? math.min(buf.Length, em.GetComponentData<CraftingCD>(player).outputSlotIndex) : buf.Length;
            if (end <= 0) end = buf.Length;
            for (int i = 0; i < end; i++)
            {
                var id = buf[i].objectID;
                if (id == ObjectID.None || !IsSeed(server, id)) continue;
                d.TryGetValue(id, out int c); d[id] = c + math.max(1, buf[i].amount);
            }
        }
        var res = new List<(ObjectID, int, ObjectID)>();
        foreach (var kv in d) { IsSeed(server, kv.Key, out var h); res.Add((kv.Key, kv.Value, h)); }
        res.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        return res;
    }

    // Confirmed seeds in own chests (contents as of when last opened).
    public static int SeedsInChests(World server)
    {
        int n = 0;
        foreach (var c in AIBase.KnownChests()) if (c.openedUnix != 0) foreach (var kv in c.items) if (kv.Value > 0 && IsSeed(server, kv.Key)) n += kv.Value;   // 기지 자원 동기화 #19
        return n;
    }

    // A working hoe in the execution slots (main inventory, ObjectType.Hoe, not broken, not sort-carried); None if there is none.
    public static ObjectID Hoe(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return ObjectID.None;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int start = AIInventory.MainStart(server, player), end = math.min(buf.Length, AIInventory.MainEnd(server, player));
        for (int i = start; i < end; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || info.objectType != ObjectType.Hoe) continue;
            if (AIShare.SortCarried(buf, buf[i].objectID)) continue;   // 상자분류정리 K7 review-k7b N2: a sort carry is no tool of mine (off: never)
            if (!PlayerController.ItemIsBroken(buf[i].objectData)) return buf[i].objectID;
        }
        return ObjectID.None;
    }

    // A working water can in the execution slots (main inventory, not broken, not sort-carried): id, water and capacity.
    public static bool WaterCan(World server, Entity player, out ObjectID id, out int water, out int max, out int slot)
    {
        id = ObjectID.None; water = 0; max = 0; slot = -1;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int start = AIInventory.MainStart(server, player), end = math.min(buf.Length, AIInventory.MainEnd(server, player));
        for (int i = start; i < end; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || info.objectType != ObjectType.WaterCan) continue;
            if (AIShare.SortCarried(buf, buf[i].objectID)) continue;   // 상자분류정리 K7 review-k7b N2: a sort carry is no tool of mine (off: never)
            if (PlayerController.ItemIsBroken(buf[i].objectData)) continue;
            id = buf[i].objectID; water = buf[i].amount; slot = i;
            max = CanCapacity(server, id);
            return true;
        }
        return false;
    }

    private static readonly Dictionary<ObjectID, int> _cap = new Dictionary<ObjectID, int>();
    internal static int CanCapacity(World server, ObjectID id)
    {
        if (_cap.TryGetValue(id, out int c)) return c;
        c = 0;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                if (prefab != Entity.Null && em.HasComponent<FullnessCD>(prefab)) c = em.GetComponentData<FullnessCD>(prefab).maxFullness;
            }
        }
        catch { }
        _cap[id] = c;
        AIPlayerSpikeMod.Log($"FARM: {id} holds {c} water (FullnessCD), {WaterPerUse} per use");
        return c;
    }

    // ------------------------------------------------------------------ snapshot

    public class Snap
    {
        public int plots, inView;
        public List<int2> field = new List<int2>();   // the field this member tends now (AIFarmPlotBook.Field: its base's plots)
        public AIFarmScope.Pick pick;
        public readonly List<int2> empty = new List<int2>(), dry = new List<int2>(), ripe = new List<int2>(), growing = new List<int2>();
        // farmflow C2 (farmfix-14e2-review.md N1): every empty plot in view, whatever planting leaves out for a while
        // (empty: the ones planting may take) — the watering beforehand and Want go by these, the hold is planting's only
        public readonly List<int2> bare = new List<int2>();
        public readonly List<int2> roots = new List<int2>();   // plots in view a big root lies on, no crop (AIFarmRoots): to cut, not watered or planted
        public readonly List<int2> rootCrops = new List<int2>();   // crop plots in view a big root lies on: tended as crop plots, not cut
        public List<int2> rootsCuttable, rootsIsolated;   // unified outer-reachability resolution for roots on plots
        public string rootNoHand;   // with roots: why the body cannot hold what cuts a root now (null: it can)
        public Dictionary<int2, Crop> crops;
        // plots in view an act leaves out for a while: not in empty (plant), dry (water) or ripe (harvest)
        public readonly Dictionary<string, List<int2>> held = new Dictionary<string, List<int2>>();
        public int HeldCount { get { int n = 0; foreach (var l in held.Values) n += l.Count; return n; } }
        public bool Held(string act, int2 t, float now)
        {
            if (!IsFarmHeld(act, t)) return false;
            if (!held.TryGetValue(act, out var l)) held[act] = l = new List<int2>();
            l.Add(t); return true;
        }
        public List<(ObjectID id, int count, ObjectID harvest)> seeds;
        public int seedsBag, seedsChest;
        public ObjectID hoe = ObjectID.None, can = ObjectID.None;
        public int water, waterMax;
        public float nextRipe = -1f;          // seconds, of the watered growing crops in view (-1 = none / unknown)
        // 기지 설계 B11 (design 6.2 PlanView, M5 · N4): with the base design's farm plan (switch on, a member in the main base) the counts
        // are the plan's — plots · inView · empty of the farm zones' plan tiles, Want · SeedsAvail by the plan's seeds; null: as before
        public FarmPlanView plan;
        public AIBasePlan.FarmPlanNow planNow;
        public List<int2> emptyAll;           // with a plan: every empty plot in view (an explicit item plants there, Q6 '명시 item이 이김')
        // review-b11 확인 4 (6.2 '설계 있음'): a design with a farm zone and no farm plan — the hoe's tiles inside the zones only; null: as before
        public Func<int, int, bool> zoneOnly;
        public int Want => plan != null ? plan.Want : AIFarmPlotOrder.Want(seedsBag + seedsChest, bare.Count);   // new plots worth digging (N1: every empty plot)
        public bool SeedsAvail => plan != null ? plan.SeedsAvail : seedsBag + seedsChest > 0;
        public float3 me;   // farmflow C3 (review D1): where it was taken (GoalDone's look at the new plots)
    }

    public static Snap Take(World server, Entity player, float3 me)
    {
        var s = new Snap { me = me };
        var tr = new AITileReader(server);
        s.crops = CropsInView(server, me);
        float now = Time.realtimeSinceStartup;
        Func<string, int2, bool> held = (act, t) => s.Held(act, t, now);
        s.field = AIFarmPlotBook.Field(AIBody.TileOf(me), out s.pick);
        foreach (var t in s.field)
        {
            s.plots++;
            if (!AIVision.CanSee(me, t)) continue;
            s.inView++;
            bool watered = IsWatered(tr, t);
            // farmflow C2-1: the lists by Core AIFarmPlotOrder.SortPlot (FF29·FF30 run it), the held tiles noted by Snap.Held
            bool hasCrop = s.crops.TryGetValue(t, out var c);
            if (AIFarmRoots.Read(tr, t, hasCrop, s)) continue;   // a big root over a plot with no crop: to cut (Snap.roots), not watered or planted
            AIFarmPlotOrder.SortPlot(t, hasCrop, hasCrop && c.ripe, watered, held, s.empty, s.bare, s.ripe, s.growing, s.dry);
            if (!hasCrop || c.ripe) continue;
            float left = SecondsLeft(c, watered);
            if (left >= 0f && (s.nextRipe < 0f || left < s.nextRipe)) s.nextRipe = left;
            if (S.growthLogged.Add(t)) AIPlayerSpikeMod.Log($"FARM: crop {c.id} on plot ({t.x},{t.y}): stage {c.stage}/{c.stages}, stage time {c.stageTime:F0}s, timer {c.timer:F0}s, watered {watered}, harvest {c.harvest} x{c.n}{(c.next != ObjectID.None ? $", then {c.next} (+{c.later:F0}s)" : "")}; ripe in {(left < 0 ? "?" : left.ToString("F0") + "s")}");
        }
        if (s.roots.Count > 0) s.rootNoHand = AIFarmRoots.NoHand(server, player);   // the cut options' hand rule, read by the count the end uses
        if (s.roots.Count > 0) AIFarmRoots.ResolveSnap(server, player, me, tr, s);
        s.seeds = SeedsInBag(server, player);
        foreach (var x in s.seeds) s.seedsBag += x.count;
        s.seedsChest = SeedsInChests(server);
        s.hoe = Hoe(server, player);
        if (WaterCan(server, player, out var cid, out int w, out int mx, out _)) { s.can = cid; s.water = w; s.waterMax = mx; }
        PlanTake(server, player, me, s, tr);   // 기지 설계 B11: nothing with baseplan.off or no farm plan (the snapshot as before)
        if (s.plan == null) s.zoneOnly = AIBasePlan.FarmZoneOnly(AIBody.TileOf(me));   // review-b11 확인 4: null with baseplan.off or no design
        return s;
    }

    // 기지 설계 B11 (design 6.2 PlanView): the farm plan laid over the snapshot — its tiles read (tilled · a crop in view · mine · the
    // hoe's room by the one rule AIFarmPlotOrder.PlanRoom, H9), the counts made in Core (FarmPlanView). Kept one frame per character.
    static int _planFrame = -1; static AIAgent _planWho; static FarmPlanView _planView; static AIBasePlan.FarmPlanNow _planViewNow; static string _planViewKey = "";
    static void PlanTake(World server, Entity player, float3 me, Snap s, AITileReader tr)
    {
        var now = AIBasePlan.FarmPlanAt(server, player, AIBody.TileOf(me));
        if (now == null) return;
        FarmPlanView v;
        string nowKey = FarmPlanView.StructuralKey(now.Farm, now.Zones, now.BaseId, now.RecUnix);
        // the plan seeds I would plant — my bag and the main base's chests the fetch takes from (AIFarmSeedFetch.Counted);
        // keep_seeds and seeds out of the plan not
        var plan = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in now.Farm.Crops) if (c.Tiles > 0 && !string.IsNullOrEmpty(c.Seed)) plan.Add(c.Seed);
        var bag = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var x in s.seeds) { string k = x.id.ToString(); if (plan.Contains(k)) { bag[k] = (bag.TryGetValue(k, out int b) ? b : 0) + x.count; } }
        if (_planFrame == Time.frameCount && _planWho == AIAgent.Cur && _planViewKey == nowKey) v = _planView;
        else
        {
            var input = new FarmPlanViewInput { Farm = now.Farm };
            var chest = AIFarmSeedFetch.CountedSeeds(plan);   // the chests the fetch takes from (AIFarmSeedFetch.Counted)
            AIFarmSeedFetch.Failures(input);   // the fetches and walks that failed in this goal step leave the count
            foreach (var k in plan) { int b = bag.TryGetValue(k, out int bn) ? bn : 0; input.Bag[k] = b; input.Seeds[k] = b + (chest.TryGetValue(k, out int h) ? h : 0); }
            HashSet<int2> blocked;
            try { blocked = new HashSet<int2>(AIObjects.BlockedInView(server, player, out _)); } catch { blocked = new HashSet<int2>(); }
            foreach (var rs in AIMemory.RememberedStations(me)) blocked.Add(rs.tile);
            foreach (var (x, y, seed) in now.Tiles)
            {
                var t = new int2(x, y);
                bool inView = AIVision.CanSee(me, t), mine = IsPlot(t);
                var ft = new FarmPlanTile { X = x, Y = y, Seed = seed, InView = inView, Mine = mine };
                tr.Read(t, out var cell);
                ft.Tilled = cell.HasDug;
                ft.Crop = ft.Tilled && inView && s.crops.ContainsKey(t);
                ft.Root = ft.Tilled && AIFarmRoots.Covered(tr, t, inView, ft.Crop);
                ft.Seen = AIFarmSeedFetch.SeenEmpty(t, inView, ft.Tilled && !ft.Crop && !ft.Root);
                AIFarmGroundFixRun.Mark(server, player, now.Farm, t, tr, ref ft);   // the ground fix: a fix tile not of its target yet (Fix) and whether I can do it now (FixDo)
                if (!ft.Tilled && !mine)
                {
                    var top = tr.Top(t);
                    bool ground = top.tileType == TileType.ground, hoeable = ground && Hoeable(server, player, top.tileset);
                    bool fits = ground && now.Fits(seed, ((Tileset)top.tileset).ToString());
                    ft.Room = AIFarmPlotOrder.PlanRoom(mine, blocked.Contains(t), ground, hoeable, ground && hoeable && fits && HasStand(tr, t), fits);
                }
                input.Tiles.Add(ft);
            }
            foreach (var p in AIFarmPlotBook.Tiles) if (now.InZone(p.x, p.y)) { input.ZonePlots++; if (AIVision.CanSee(me, p)) input.ZoneInView++; }
            v = FarmPlanView.Make(input);
            _planFrame = Time.frameCount; _planWho = AIAgent.Cur; _planView = v; _planViewNow = now; _planViewKey = nowKey;
        }
        s.plan = v; s.planNow = now;
        s.emptyAll = new List<int2>(s.empty);
        s.empty.Clear();
        foreach (var e in v.Empty) s.empty.Add(new int2(e.x, e.y));
        s.plots = v.Plots; s.inView = v.InView;
    }

    // the field is seen: every tile of it in view now or checked in this farm step (S.checkedPlots by its step key, Core AIFarmScope.FieldSeen); with the
    // plan, its zones' tiles only (AIFarmScope.Within: an old plot outside the zones does not keep the plan's end open)
    static bool FieldSeen(Snap s) { float now = Time.realtimeSinceStartup; string step = CheckedStep; var f = s.plan != null && s.planNow != null ? AIFarmScope.Within(s.field, t => s.planNow.InZone(t.x, t.y)) : s.field; return AIFarmScope.FieldSeen(f, t => AIVision.CanSee(s.me, t), t => S.checkedPlots.Has(step, t, now)); }

    // B11: a plant item the goal named (the upper LLM's or the host's) wins over the plan (Q6 '명시 item이 이김')
    static bool ExplicitItem(LifeSelection request) => request != null && request.MatchesGoal && request.Goal is AIGoal g && g.item != ObjectID.None;
    static string SeedName(string itemKey) { if (string.IsNullOrEmpty(itemKey)) return itemKey; int i = itemKey.IndexOf("#v", StringComparison.Ordinal); return i < 0 ? itemKey : itemKey.Substring(0, i); }

    /// <summary>B11 (6.2 H9, for the widen signal S-farm): the plan's farm room by the hoe's rule (-1: no plan for this member).</summary>
    public static int PlanRoom(World server, Entity player) { var s = Take(server, player, AIBody.Pos(server, player)); return s.plan != null ? s.plan.Room : -1; }

    public static string SnapText(Snap s) =>
        $"공용 밭 {s.plots}칸(지금 화면에 {s.inView}칸): 빈 칸 {s.empty.Count} · 자라는 중 {s.growing.Count}(그중 물 안 준 칸 {s.dry.Count}) · 다 자람 {s.ripe.Count}{(s.roots.Count > 0 ? $" · 큰 뿌리 덮인 칸 {s.roots.Count}(캐면 다시 밭 칸)" : "")}" +
        $"{(s.HeldCount > 0 ? $", 최근 실패해 잠시 빼 둔 칸 {s.HeldCount}칸({string.Join(", ", new List<string>(s.held.Keys).ConvertAll(k => $"{AILifeWords.Mode("farm", k)} {s.held[k].Count}칸"))})" : "")}" +
        $"{(s.nextRipe >= 0f ? $", 다음 다 자람 약 {s.nextRipe:F0}초 뒤" : "")}. 씨앗: 가방 {(s.seeds.Count == 0 ? "0개" : string.Join(", ", s.seeds.ConvertAll(x => $"{x.id} {x.count}개")))}, 내 상자에 {s.seedsChest}개. " +
        $"괭이 {(s.hoe == ObjectID.None ? "없음" : s.hoe.ToString())}, 물뿌리개 {(s.can == ObjectID.None ? "없음" : $"{s.can} 물 {s.water}/{s.waterMax}")}, 기억한 물 칸 {S.water.Count}곳. 이번 접속에서 거둔 수 {S.harvested}";

    // ------------------------------------------------------------------ goal

    // Farm: done when nothing can be done on the field now (all plots in view; nothing ripe; no empty plot while
    // seeds are at hand; no dry crop; no new plot worth digging) and something is growing or was harvested.
    public static bool GoalDone(World server, Entity player, out FarmGoalDoneFact fact)
    {
        fact = FarmGoalDoneFact.Empty;
        if (!string.IsNullOrEmpty(AIBrain.Goal.mode))
        {
            if (!AILifeGoalForm.FarmAreaStep(AIBrain.Goal.mode, AIBrain.Goal.where, AIBrain.Goal.count))
            {
                if (AILife.TryExplicitDone(AIBrain.Goal, out string mode, out int count))
                {
                    fact = FarmGoalDoneFact.ExplicitCount(mode, count);
                    return true;
                }
                fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.ExplicitNotMet);
                return false;
            }
            AIFarmPlotOrder.AreaEnd end;
            using (AIFrameProf.S("farm.area")) end = AreaJudge(server, player, null, out fact);
            return end == AIFarmPlotOrder.AreaEnd.Done || end == AIFarmPlotOrder.AreaEnd.DoneHeld;
        }
        if ((AIBody.Current is FarmSkill || AIBody.Current is GroundFixSkill) && AIBody.Current.Status == SkillStatus.Running)
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.Running);
            return false;
        }
        var s = Take(server, player, AIBody.Pos(server, player));
        if (HasCuttableObstacleRoots(server, player, s.me, "", "", null, null, s))
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.RootsToCut);
            return false;
        }
        if (AIFarmPlotBook.PlanEnds(s, FieldSeen(s)))
        {
            string unfit = AIFarmPlotBook.PlanWait(s);
            AIFarmRoots.LeftAndCrops(s, out var planRootLeft, out var planRootCrops);
            fact = FarmGoalDoneFact.PlanEnded(
                s.planNow.Farm.Total,
                s.plan.Tilled,
                s.growing.Count,
                S.harvested,
                planRootLeft,
                planRootCrops,
                AIFarmSeedFetch.NoSeedFact(s),
                unfit);
            return true;
        }
        if (AIFarmPlotBook.PlanKeeps(s)) { fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.PlanKeeps); return false; }
        if (s.plots == 0 || !FieldSeen(s)) { fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.FieldUnseen); return false; }
        if (AIFarmRoots.ToCut(s).Count > 0) { fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.RootsToCut); return false; }
        var hoeHeld = new List<int2>(); int hoeFree = -1;
        if (s.Want > 0 && AIFarmPlotOrder.FieldIdle(s.ripe.Count, s.dry.Count, s.empty.Count, s.SeedsAvail, 0)) hoeFree = NewPlotTiles(server, player, s.me, 1, out hoeHeld).Count;
        if (!AIFarmPlotOrder.FieldIdle(s.ripe.Count, s.dry.Count, s.empty.Count, s.SeedsAvail, s.Want, hoeFree, hoeHeld.Count))
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.WorkLeft);
            return false;
        }
        if (s.growing.Count == 0 && S.harvested == 0)
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.NothingGrownOrHarvested);
            return false;
        }
        int heldN = s.HeldCount + hoeHeld.Count;
        if (hoeHeld.Count > 0) s.held["hoe"] = hoeHeld;
        var heldByMode = new List<(string Mode, string Detail)>();
        if (heldN > 0)
        {
            foreach (var k in s.held.Keys)
                heldByMode.Add((k, FarmHeldText(k, s.held[k])));
        }
        AIFarmRoots.LeftAndCrops(s, out var rootLeft, out var rootCrops);
        fact = FarmGoalDoneFact.GeneralEnded(
            s.growing.Count,
            s.nextRipe,
            s.empty.Count,
            S.harvested,
            heldN,
            hoeHeld.Count,
            heldByMode,
            rootLeft,
            rootCrops);
        return true;
    }

    private static AIFarmPlotOrder.AreaEnd AreaJudge(World server, Entity player, Snap snapIn, out FarmGoalDoneFact fact)
    {
        fact = FarmGoalDoneFact.Empty;
        var g = AIBrain.Goal;
        if (AIBody.Current is FarmSkill && AIBody.Current.Status == SkillStatus.Running)
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.Running);
            return AIFarmPlotOrder.AreaEnd.No;
        }
        float3 me = AIBody.Pos(server, player);
        bool hoe = g.mode == "hoe";
        var area = hoe ? AreaTiles(g.where) : new List<int2>();
        if (!hoe) foreach (var t in FieldTiles(me)) if (InWhere(t, g.where)) area.Add(t);
        int seen = 0; foreach (var t in area) if (AIVision.CanSee(me, t)) seen++;
        if (seen < area.Count)
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.AreaUnseen);
            return AIFarmPlotOrder.AreaEnd.No;
        }
        var request = AILife.ForGoal(g);
        var held = new List<int2>(); int left, worked = 0, waitSec = 0, growing = 0; float next = -1f; Snap snap = snapIn;
        if (!hoe) snap = snap ?? Take(server, player, me);
        if (g.mode == "plant" && string.IsNullOrEmpty(request.Item))
        {
            var bareInArea = snap != null && snap.bare.Count > 0 ? snap.bare.FindAll(t => area.Contains(t)) : null;
            string scriptSeed = ScriptPlantSeedFor(g, snap, bareInArea != null && bareInArea.Count > 0 ? bareInArea : area);
            if (!string.IsNullOrEmpty(scriptSeed)) request.Item = scriptSeed;
        }
        bool designated = AIWayMemory.HasFarmCoordWhere(g.where);
        if (hoe)
        {
            var tr = new AITileReader(server); var blocked = AIObjects.BlockedInView(server, player, out _);
            AIFarmPlotOrder.AreaHoe(area, t => NewPlotOk(server, player, tr, blocked, me, t), t => { bool a = IsFarmHeld("hoe", t, designated); if (a) held.Add(t); return a; }, out left, out _);
            foreach (var t in area) if (IsPlot(t)) worked++;
        }
        else
        {
            left = Eligible(server, player, me, request, snap, out held).Count;
            worked = area.Count;
            if (g.mode == "harvest") { next = HarvestNext(server, snap, request, out growing, out _, out _); waitSec = AIFarmPlotOrder.FarmWait(next); }
        }
        var rangeRoots = RangeRoots(server, player, me, g.mode, request.Item, g.where, null, snap, out string rootNoHand);
        var rootToCut = new List<int2>(); var rootLeft = new List<(int2 t, string why)>();
        AIFarmRoots.SortReachable(server, player, me, snap?.crops, rangeRoots, rootNoHand, rootToCut, rootLeft);
        if (rootToCut.Count > 0 || HasCuttableObstacleRoots(server, player, me, g.mode, request.Item, g.where, null, snap))
        {
            fact = FarmGoalDoneFact.NotDone(FarmNotDoneReason.RootsToCut);
            return AIFarmPlotOrder.AreaEnd.No;
        }
        var end = AIFarmPlotOrder.AreaDone(false, area.Count, seen, left, held.Count, worked, waitSec, rootLeft.Count);
        if (end != AIFarmPlotOrder.AreaEnd.Done && end != AIFarmPlotOrder.AreaEnd.DoneHeld)
        {
            fact = FarmGoalDoneFact.NotDone(end == AIFarmPlotOrder.AreaEnd.Empty ? FarmNotDoneReason.AreaEmpty : FarmNotDoneReason.AreaWorkLeft);
            return end;
        }
        int outside = 0;
        if (!hoe) { var all = request.Copy(); all.Where = "farm"; foreach (var t in Eligible(server, player, me, all, snap, out _, false)) if (!InWhere(t, g.where)) outside++; }
        string heldDetail = held.Count > 0 ? FarmHeldText(g.mode, held) : "";
        string seedGroundNote = g.mode == "plant" ? AIFarmSeedGround.Note(server, player, request.Item, snap.bare.FindAll(t => area.Contains(t)), snap) : "";
        if (g.mode == "plant") NoteAreaGroundMismatch(server, player, request.Item, snap.bare.FindAll(t => area.Contains(t)));
        fact = FarmGoalDoneFact.Area(
            end == AIFarmPlotOrder.AreaEnd.DoneHeld,
            g.mode,
            g.where,
            hoe,
            area.Count,
            growing,
            next,
            outside,
            held,
            heldDetail,
            rootLeft,
            seedGroundNote);
        string text = AIReportObs.RenderFarmGoalDone(fact);
        AreaAct(server, player, g, request, snap, area, text);
        AreaVerdictNote(server, player, g, request, snap, area, held, rootLeft.ConvertAll(x => x.t), text);
        return end;
    }
    // the tiles of a farm where that names them (rect corners in either order, region:x,y;x,y…, tile:x,y); none otherwise
    internal static List<int2> AreaTiles(string where)
    {
        var res = new List<int2>();
        if (Coordinates(where, "tile:", 2, out var xy)) res.Add(new int2(xy[0], xy[1]));
        else if (Coordinates(where, "rect:", 4, out var r))
        {
            for (int x = math.min(r[0], r[2]); x <= math.max(r[0], r[2]); x++)
                for (int y = math.min(r[1], r[3]); y <= math.max(r[1], r[3]); y++) res.Add(new int2(x, y));
        }
        else if (where != null && where.StartsWith("region:", StringComparison.Ordinal))
            foreach (var part in where.Substring(7).Split(';'))
                if (Coordinates("tile:" + part, "tile:", 2, out var t) && !res.Contains(new int2(t[0], t[1]))) res.Add(new int2(t[0], t[1]));
        return res;
    }

    public static string StallNote(World server, Entity player)
    {
        var s = Take(server, player, AIBody.Pos(server, player));
        string why = !s.SeedsAvail && s.growing.Count == 0 && s.ripe.Count == 0 ? "씨앗이 없음(가방·내 상자 모두), 거둘 것·자라는 것도 없음"
            : s.dry.Count > 0 && s.can != ObjectID.None && s.water < WaterPerUse && S.water.Count == 0 ? "물뿌리개에 물이 없고 기억한 물 칸이 없음"
            : "할 수 있는 밭 일이 없음";
        string widen = s.plan != null && s.plan.Room == 0 && s.plan.Left > 0 ? AIBasePlan.FarmWidenLine(AIBody.TileOf(AIBody.Pos(server, player))) : "";   // 기지 설계 B11 (6.2 G9): "기지 넓히기 판단 중"
        return $"{why}{(widen != "" ? " — " + widen : "")} — {SnapText(s)}, 기지 {AIBase.BaseText}, 준비: {AIBrain.PrepNote}";
    }

    // ------------------------------------------------------------------ candidates (added with the base options)

    public sealed class Selection
    {
        public string Mode, Key, NormalizedKey;
        public FailureWorkKeyFact WorkKey;
        public string Where, UpperWhere;   // farmrange N1: the request's and the goal's area (Eligible's filters), for counting a press's side changes
        public int SourceSlot, Offered, Requested;
        public ContainedObjectsBuffer Item;
        public readonly List<int> SourceSlots = new List<int>();
        public readonly List<ContainedObjectsBuffer> SourceItems = new List<ContainedObjectsBuffer>();
        public readonly List<int2> Tiles = new List<int2>();
        public readonly List<TileStamp> Before = new List<TileStamp>();
        // 2026-11-08 gaps: harvest by hitting the ripe crop when no hoe is in the bag (the game's attack path also calls
        // PlayerController.OnHarvest, PlayerController.cs:5922); planting with a seeder tool, which plants the first
        // plantable seed of the player's inventory over its area (SeederSlot.PlaceItem), so the seed stacks are only
        // checked, the tool slot is the held source.
        public bool Attack, Seeder, PlanRequired;
        public readonly List<int> SeedSlots = new List<int>();
        public readonly List<ContainedObjectsBuffer> SeedItems = new List<ContainedObjectsBuffer>();
    }
    public struct TileStamp
    {
        public int2 Tile;
        public bool Dug, Watered, HasCrop, Ripe;
        public Entity CropEntity;
        public ObjectID CropId, HarvestId;
    }
    private struct SeedSlot { public int slot; public ContainedObjectsBuffer item; }
    private static string ItemKey(ContainedObjectsBuffer x) => x.objectID + (x.variation == 0 ? "" : "#v" + x.variation);
    private static bool ItemFilter(string value, ObjectID id, int variation = 0) => string.IsNullOrEmpty(value) || value == "all" || value == id.ToString() || value == id + "#v" + variation;
    // Matches water/harvest crop filters against crop id, growth chain, direct harvest drop, and prefab harvest drops along the growth chain.
    private static bool CropItem(World w, string item, Crop crop)
    {
        if (ItemFilter(item, crop.id, crop.variation)) return true;
        int hash = item.IndexOf('#');
        if (!Enum.TryParse(hash >= 0 ? item.Substring(0, hash) : item, out ObjectID id) || id == ObjectID.None) return false;
        if (crop.harvest == id) return true;
        try
        {
            var em = w.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity PrefabOf(int n)
                {
                    Entity e = crop.variation != 0 ? PugDatabase.GetPrimaryPrefabEntity((ObjectID)n, bank, crop.variation) : Entity.Null;
                    return e != Entity.Null ? e : PugDatabase.GetPrimaryPrefabEntity((ObjectID)n, bank, 0);
                }
                return AIFarmPlotOrder.MatchesCrop(
                    (int)id,
                    (int)crop.id,
                    (int)crop.harvest,
                    n =>
                    {
                        Entity e = PrefabOf(n);
                        if (e == Entity.Null || !em.HasComponent<ObjectPropertiesCD>(e)) return 0;
                        var pr = em.GetComponentData<ObjectPropertiesCD>(e);
                        return pr.TryGet<ObjectID>(-1534320058, out var next) ? (int)next : 0;
                    },
                    n =>
                    {
                        Entity e = PrefabOf(n);
                        return e != Entity.Null && em.HasComponent<PlantCD>(e)
                            ? (int)em.GetComponentData<PlantCD>(e).objectToDropWhenHarvested
                            : 0;
                    });
            }
        }
        catch { return false; }
    }
    private static List<SeedSlot> SeedSlots(World w, Entity p)
    {
        var result = new List<SeedSlot>();
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
            if (AIInventory.Read(w, p, i, out var x) && x.amount > 0 && SeedConfirmed(w, x.objectID, x.variation, out _)) result.Add(new SeedSlot { slot = i, item = x });
        return result;
    }
    // Require an actual growable placeable and crop/drop chain; food value is not seed classification.
    // What the chosen seed grows into (None when the game data does not say).
    internal static ObjectID SeedHarvest(World w, ContainedObjectsBuffer seed) => SeedConfirmed(w, seed.objectID, seed.variation, out var harvest) ? harvest : ObjectID.None;
    private static bool SeedConfirmed(World w, ObjectID id, int variation, out ObjectID harvest)
    {
        harvest = ObjectID.None;
        var info = PugDatabase.GetObjectInfo(id, variation);
        if (info == null || info.objectType != ObjectType.PlaceablePrefab) return false;
        var em = w.EntityManager;
        try
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity current = PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
                if (current == Entity.Null || !em.HasComponent<GrowingCD>(current)) return false;
                for (int depth = 0; depth < 5 && current != Entity.Null; depth++)
                {
                    if (em.HasComponent<PlantCD>(current)) { harvest = em.GetComponentData<PlantCD>(current).objectToDropWhenHarvested; return harvest != ObjectID.None; }
                    if (!em.HasComponent<ObjectPropertiesCD>(current)) return false;
                    var properties = em.GetComponentData<ObjectPropertiesCD>(current);
                    if (!properties.TryGet<ObjectID>(-1534320058, out var next) || next == ObjectID.None) return false;
                    current = PugDatabase.GetPrimaryPrefabEntity(next, bank, 0);
                }
            }
        }
        catch { }
        return false;
    }
    private static TileStamp ReadTile(World w, int2 tile, Dictionary<int2, Crop> crops)
    {
        var tr = new AITileReader(w); var stamp = new TileStamp { Tile = tile, Dug = IsDug(tr, tile), Watered = IsWatered(tr, tile) };
        if (crops.TryGetValue(tile, out var crop)) { stamp.HasCrop = true; stamp.CropEntity = crop.e; stamp.CropId = crop.id; stamp.HarvestId = crop.harvest; stamp.Ripe = crop.ripe; }
        return stamp;
    }
    private static bool SameTile(TileStamp a, TileStamp b, string mode = null) => AIFarmHoeRule.SameForMode(RuleStamp(a), RuleStamp(b), mode);
    private static bool Coordinates(string text, string prefix, int n, out int[] values)
    {
        values = null; if (text == null || !text.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var parts = text.Substring(prefix.Length).Split(','); if (parts.Length != n) return false;
        values = new int[n]; for (int i = 0; i < n; i++) if (!int.TryParse(parts[i], out values[i])) return false;
        return true;
    }
    private static bool InWhere(int2 tile, string where)
    {
        if (string.IsNullOrEmpty(where) || where == "farm" || where == "tiles") return true;
        if (Coordinates(where, "tile:", 2, out var xy)) return tile.x == xy[0] && tile.y == xy[1];
        if (Coordinates(where, "rect:", 4, out var r)) return tile.x >= math.min(r[0], r[2]) && tile.x <= math.max(r[0], r[2]) && tile.y >= math.min(r[1], r[3]) && tile.y <= math.max(r[1], r[3]);
        return where.StartsWith("region:", StringComparison.Ordinal) && (";" + where.Substring(7) + ";").Contains(";" + tile.x + "," + tile.y + ";");
    }
    private static List<int2> Eligible(World w, Entity p, float3 me, LifeSelection request, Snap snap) => Eligible(w, p, me, request, snap, out _);
    // avoided: this act's tiles left out for a while; by the body's position (me), so GoalDone's area end reads the same tiles without an observation
    private static List<int2> Eligible(World w, Entity p, float3 me, LifeSelection request, Snap snap, out List<int2> avoided, bool bound = true)
    {
        var tiles = new List<int2>(); var held = new List<int2>();
        var wet = new AITileReader(w);
        string upperWhere = bound ? GoalWhere(request) : null;
        if (request.Mode == "fill" && request.Goal is AIGoal fg && fg.mode != "fill")
            upperWhere = null;
        bool designated = IsDesignatedFarm(request, upperWhere);
        switch (request.Mode)
        {
            case "plant":
                if (snap.plan != null && !ExplicitItem(request)) { string seed = SeedName(request.Item); foreach (var t in snap.empty) if (snap.plan.PlantOn((t.x, t.y), string.IsNullOrEmpty(seed) || seed == "all" ? null : seed)) tiles.Add(t); }
                else tiles.AddRange(snap.emptyAll ?? snap.empty);
                if (designated && snap.held.TryGetValue("plant", out var plantHeld)) foreach (var t in plantHeld) if (!tiles.Contains(t)) tiles.Add(t);
                AIFarmSeedGround.LeaveOut(w, p, AIFarmSeedGround.SeedOf(request.Item), tiles, wet, out _);
                break;
            case "water":
                tiles.AddRange(snap.dry);
                if (designated && snap.held.TryGetValue("water", out var waterHeld)) foreach (var t in waterHeld) if (!tiles.Contains(t)) tiles.Add(t);
                if (string.IsNullOrEmpty(request.Item) || request.Item == "all" || request.Item == "ground") foreach (var t in snap.bare) if (!IsWatered(wet, t)) tiles.Add(t);
                break;
            case "harvest":
                tiles.AddRange(snap.ripe);
                if (designated && snap.held.TryGetValue("harvest", out var harvestHeld)) foreach (var t in harvestHeld) if (!tiles.Contains(t)) tiles.Add(t);
                break;
            case "hoe":
                bool explicitRange = request.MatchesGoal && request.Goal is AIGoal explicitGoal && !string.IsNullOrEmpty(explicitGoal.where);
                int count = request.RequestedCount > 0 || explicitRange || !string.IsNullOrEmpty(request.Where) && request.Where != "farm" ? int.MaxValue : snap.Want;
                tiles.AddRange(NewPlotTiles(w, p, me, count, out var hoeHeld, snap, designated));
                held.AddRange(hoeHeld);
                break;
            case "fill":
            {
                var v = AIVision.ViewRect(me);
                for (int x = v.X0; x <= v.X1; x++)
                    for (int z = v.Y0; z <= v.Y1; z++)
                    {
                        var t = new int2(x, z);
                        if (AIVision.CanSee(me, t) && IsWater(wet, t) && HasStand(wet, t)) tiles.Add(t);
                    }
                break;
            }
        }
        if (!designated && snap.held.TryGetValue(request.Mode ?? "", out var snapHeld)) held.AddRange(snapHeld);
        held.RemoveAll(t => !InWhere(t, request.Where) || !InWhere(t, upperWhere));
        var ground = new AITileReader(w);
        tiles.RemoveAll(t => !InWhere(t, request.Where) || !InWhere(t, upperWhere) || (request.Mode == "plant" || request.Mode == "water" || request.Mode == "harvest") && !IsDug(ground, t)
            || request.Mode == "harvest" && (!snap.crops.TryGetValue(t, out var crop) || !CropItem(w, request.Item, crop))
            || request.Mode == "water" && (snap.crops.TryGetValue(t, out var wetCrop) ? request.Item == "ground" || !CropItem(w, request.Item, wetCrop) : !(string.IsNullOrEmpty(request.Item) || request.Item == "all" || request.Item == "ground")));
        avoided = request.Mode == "hoe" ? new List<int2>() : FilterFarmTiles(tiles, request.Mode, designated);
        foreach (var t in held) if (!avoided.Contains(t)) avoided.Add(t);
        return tiles;
    }
    // farmdefect 1 (b, L8-1 #85-#91): the harvest step with nothing ripe in its area / item: when a watered crop of it is
    // ripe within a minute, wait beside the field (Core AIFarmPlotOrder.FarmWait: up to 5 s) — the goal's own step only.
    // Review M2: a count-less area step waits too (its end, AreaJudge, waits for the same minute)
    private static AICandidate HarvestWait(World w, float3 me, Snap snap, LifeSelection request)
    {
        if (!request.MatchesGoal || !(request.Goal is AIGoal)) return null;
        float next = HarvestNext(w, snap, request, out _, out int2 at, out ObjectID id);
        int sec = AIFarmPlotOrder.FarmWait(next);
        if (sec <= 0) return null;
        return new AICandidate { kind = "farmwait", key = $"farmwait:{at.x},{at.y}", tile = at, waitSeconds = sec, progress = true, life = request.Copy() };
    }
    // the harvest request's growing crops (its where, the goal's bound, its item) and the soonest one ripe (-1: none known —
    // not watered); one rule for the wait, the area end and the empty facts (review L4)
    private static float HarvestNext(World w, Snap snap, LifeSelection request, out int growing, out int2 at, out ObjectID id)
    {
        growing = 0; at = default; id = ObjectID.None; float next = -1f;
        string upper = GoalWhere(request);
        var tr = new AITileReader(w); float now = Time.realtimeSinceStartup;
        foreach (var t in snap.growing)
        {
            if (!snap.crops.TryGetValue(t, out var crop) || !StepCropGrowing(w, request, upper, t, crop, now)) continue;
            growing++;
            float left = SecondsLeft(crop, IsWatered(tr, t));
            if (left >= 0f && (next < 0f || left < next)) { next = left; at = t; id = crop.id; }
        }
        return next;
    }
    // re-review 3 R2-1: the harvest request's growing crop at t by Core AIFarmPlotOrder.HarvestGrowing (its where, the goal's
    // bound, its item, not ripe, not held back) — the one filter of HarvestNext; the check's end reads the same inputs
    private static bool StepCropGrowing(World w, LifeSelection request, string upper, int2 t, Crop crop, float now)
        => AIFarmPlotOrder.HarvestGrowing(InWhere(t, request.Where) && InWhere(t, upper), CropItem(w, request.Item, crop), crop.ripe, IsFarmHeld("harvest", t, IsDesignatedFarm(request, upper)));
    public static string WaitStale(World w, Entity p, AICandidate c)
        => AIBrain.Goal.kind != GoalKind.Farm || AIBrain.Goal.mode != "harvest" ? "농사 수확 단계가 아님" : null;
    // what the farm script's build read (the snapshot, the eligible count and held tiles) for EmptyFacts instead of reading again
    private sealed class ExactRead { public Snap snap; public int eligible = -1; public List<int2> held; }
    // farmdefect 1 (c): the facts of a farm step with a mode that has nothing to do now and no direct choice — key without the
    // counts that tick (seconds; review L7: held tiles only as 'some'), text for the upper LLM, hold (review M1: Core
    // AIFarmPlotOrder.EmptyHolds — 'nothing to do' and fill's no water / full / no can, no plot of the area out of view);
    // false when nothing is asked (a plant step without an item: EmptyStepAsked) or something else ends or moves it (the
    // count met, an area step's end). An area with no plot in it (AreaJudge Empty) is told as a block ("noplot").
    private static bool EmptyFacts(World w, Entity p, float3 me, LifeSelection request, ExactRead read, out string key, out string text, out bool hold, bool recordAct = true)
    {
        key = text = null; hold = false;
        var g = AIBrain.Goal;
        if (AILife.RequestSatisfied(request)) return false;
        var snap = read?.snap ?? Take(w, p, me);
        List<int2> held; int n;
        if (read != null && read.eligible >= 0) { n = read.eligible; held = read.held ?? new List<int2>(); }
        else n = Eligible(w, p, me, request, snap, out held).Count;
        if (!AIFarmPlotOrder.EmptyStepAsked(request.Mode, request.Item, n)) return false;
        var end = AIFarmPlotOrder.AreaEnd.No;
        if (AILifeGoalForm.FarmAreaStep(g.mode, g.where, g.count)) { end = AreaJudge(w, p, snap, out _); if (end == AIFarmPlotOrder.AreaEnd.Done || end == AIFarmPlotOrder.AreaEnd.DoneHeld) return false; }
        // re-review R1: the area's plots out of view not yet checked in this step (the farm script notes the ones in view)
        int unseen = 0; string upper = GoalWhere(request);
        // re-review 2 R1-3: hoe targets new ground, not the plots — no unseen (as fill); checks end in time (R1-1 a)
        float nowT = Time.realtimeSinceStartup; string step = CheckedStep;
        if (request.Mode != "fill" && request.Mode != "hoe") foreach (var t in snap.field) if (InWhere(t, request.Where) && InWhere(t, upper) && !AIVision.CanSee(me, t) && !S.checkedPlots.Has(step, t, nowT)) unseen++;
        int2 field = default;
        float next = -1f; int growing = 0;
        if (request.Mode == "harvest") next = HarvestNext(w, snap, request, out growing, out _, out _);
        bool hoeAway = DesignatedHoeEmpty(request, out string hoeAwayWhy);
        var x = new AIFarmPlotOrder.EmptyIn
        {
            Mode = request.Mode, Item = request.Item, Eligible = n, Unseen = unseen, NoPlot = end == AIFarmPlotOrder.AreaEnd.Empty,
            Away = hoeAway || (request.Mode != "fill" && snap.plots > 0 && FieldOutOfViewForScript(request, me, out field, out _)),
            CanNone = snap.can == ObjectID.None, CanFull = snap.can != ObjectID.None && !AIFarmPlotOrder.CanWantsWater(true, snap.water, snap.waterMax), WaterKnown = S.water.Count > 0, NextRipe = next,
        };
        if (!AIFarmPlotOrder.EmptyVerdict(x, out string code, out hold)) return false;
        string why;
        switch (code)
        {
            case "noplot": why = request.Mode == "hoe" ? $"범위 {AILifeWords.Where(g.where)} 안에 일굴 수 있는 칸이 없음(일군 칸 0) — 이 단계는 할 수 없음" : $"범위 {AILifeWords.Where(g.where)} 안 밭 0칸 — 이 단계는 할 수 없음"; break;
            case "nocan": why = "물뿌리개 없음"; break;
            case "full": why = $"물뿌리개가 가득 참({snap.water}/{snap.waterMax})"; break;
            case "nowater": why = "기억한 물 칸 없음"; break;
            case "noway": why = "화면에 물이 없고 기억한 물 칸으로 가는 길을 찾지 못함"; break;
            case "away": why = hoeAway ? $"지정한 일굴 칸이 화면 밖이고 이동할 수 없음 — {hoeAwayWhy}" : $"범위의 밭이 모두 화면 밖이고 ({field.x},{field.y})로 가는 길을 찾지 못함"; break;
            case "tool": why = request.Mode == "fill" ? $"보이는 물 {n}칸이 있으나 채울 수 없음" : $"대상 {n}칸이 있으나 실행할 도구·씨앗·물이 맞지 않음(괭이 {(snap.hoe == ObjectID.None ? "없음" : snap.hoe.ToString())}, 물뿌리개 {(snap.can == ObjectID.None ? "없음" : $"{snap.water}/{snap.waterMax}")}, 씨앗 가방 {snap.seedsBag})"; break;
            case "0:unknown": case "0:late": why = $"범위 안 다 자란 칸 0, 자라는 중 {growing}칸, 다음 다 자람 {(next < 0f ? "모름(물 준 자라는 작물 없음)" : $"약 {next:F0}초 뒤({AIFarmPlotOrder.WaitMaxSeconds:F0}초 넘으면 기다리지 않음)")}"; break;
            default:
                if (request.Mode == "plant")
                    why = $"범위 안 심을 빈 칸 0({AIFarmSeedGround.EmptyWords(w, p, request.Item, snap, t => InWhere(t, request.Where) && InWhere(t, upper))})";
                else why = request.Mode == "water" ? "범위 안 물 안 준 칸 0" : request.Mode == "hoe" ? "범위 안 새로 일굴 칸 0" : "할 칸 0";
                break;
        }
        int checkedN = S.checkedPlots.Count(step, nowT), noWay = S.checkedPlots.NoWay(step, nowT);
        if (unseen > 0) why += $", 범위의 화면 밖 밭 {unseen}칸 이 단계에서 아직 확인 안 함";
        else if (checkedN > 0 && request.Mode != "fill" && request.Mode != "hoe") why += $", 이 단계에서 확인한 밭 {checkedN}칸 모두 할 칸 없음{(noWay > 0 ? $"(그중 화면 밖 {noWay}칸은 길 없음)" : "")}(익을 시각이나 {FarmChecked.CheckSeconds:F0}초 뒤 다시 봄)";
        if (request.Mode == "hoe" && code != "tool") why += AIFarmPlotBook.RoomFact(snap);   // where the base's farm room is, the request waited on
        if (held.Count > 0) { string heldWhy = FarmHeldText(request.Mode, held); why += $", 최근 실패해 잠시 빼 둔 칸 {held.Count}칸{(heldWhy == "" ? "" : $"({heldWhy})")}"; }
        if (g.count > 0 && IsDesignatedFarm(request, upper)) why += RangeRootBlockedNote(w, p, me, request, upper, snap);
        int remaining = g.count > 0 ? AILife.Remaining(request) : -1;
        key = $"{request.Mode}|{request.Item}|{request.Where}|{remaining}|{code}|{(held.Count > 0 ? "h" : "")}|{(unseen > 0 ? "u" : "")}";
        if (recordAct && code == "0" && request.Mode == "plant") NoteEmptyGroundMismatch(w, p, request.Item, snap.bare.FindAll(t => InWhere(t, request.Where) && InWhere(t, upper)), key);
        text = $"{AILifeWords.Mode("farm", request.Mode)}{(string.IsNullOrEmpty(request.Item) ? "" : " " + request.Item)} · {(string.IsNullOrEmpty(request.Where) ? "범위 정하지 않음" : AILifeWords.Where(request.Where))}: {why}. {(g.count > 0 ? $"요청 {g.count}칸 중 남은 {remaining}칸" : $"정한 칸 수 없음(확인한 작업 {AILife.ConfirmedWork(g)}칸)")}. 밭: {SnapText(snap)}";
        if (recordAct) NoteEmptyAct(request, snap, me, code, why, key);   // the interaction record: these facts as a range failure when told (AIFarm.Acts.cs)
        return true;
    }
    private static List<SeedSlot> SeederSlots(World w, Entity p)
    {
        var result = new List<SeedSlot>();
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
        {
            if (!AIInventory.Read(w, p, i, out var x) || x.objectID == ObjectID.None) continue;
            var info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
            if (AIShare.SortCarried(w, p, x.objectID)) continue;   // 상자분류정리 K7 review-k7b N2: a sort carry is no tool of mine (off: never)
            if (info != null && info.objectType == ObjectType.Seeder && !PlayerController.ItemIsBroken(x.objectData)) result.Add(new SeedSlot { slot = i, item = x });
        }
        return result;
    }
    // The seed a seeder will use: SeederSlot.PlaceItem walks the player's inventory buffer from slot 0 and takes the first
    // seed that can be planted (game rule); the mod reads the main inventory in the same order (추정: equipment slots hold no seeds).
    private static SeedSlot FirstSeederSeed(World w, Entity p)
    {
        foreach (int i in AIInventory.CarriedSlots(w, p))   // main then worn pouches, the buffer order the game walks (review L13)
            if (AIInventory.Read(w, p, i, out var x) && x.amount > 0 && SeedConfirmed(w, x.objectID, x.variation, out _)) return new SeedSlot { slot = i, item = x };
        return new SeedSlot { slot = -1 };
    }
    private static AICandidate SeederCandidate(World w, Entity p, AIObservation o, LifeSelection request, Snap snap, List<int2> targets)
    {
        string toolKey = request.Second.Substring("seeder:".Length);
        var tool = SeederSlots(w, p).Find(x => ItemKey(x.item) == toolKey || x.item.objectID.ToString() == toolKey);
        if (tool.item.objectID == ObjectID.None) return null;
        var seed = FirstSeederSeed(w, p);
        if (seed.slot < 0 || !ItemFilter(request.Item, seed.item.objectID, seed.item.variation)) return null;   // the game would plant another seed
        var g = AIBrain.Goal;
        bool planRequired = FarmPlanView.SeederPlanRequired(
            g != null && g.kind == GoalKind.Farm,
            g != null && g.item != ObjectID.None,
            snap?.plan != null,
            AIBrain.FarmScriptInCharge,
            AIBrain.FarmScriptHasPlan);
        var payload = new Selection { Mode = "plant", Seeder = true, PlanRequired = planRequired, SourceSlot = tool.slot, Item = tool.item, Where = request.Where, UpperWhere = GoalWhere(request) };
        payload.SourceSlots.Add(tool.slot); payload.SourceItems.Add(tool.item);
        int seedCount = 0;
        foreach (int i in AIInventory.CarriedSlots(w, p))
            if (AIInventory.Read(w, p, i, out var x) && x.objectID == seed.item.objectID && x.variation == seed.item.variation && x.amount > 0) { payload.SeedSlots.Add(i); payload.SeedItems.Add(x); seedCount += x.amount; }
        int available = math.min(targets.Count, seedCount);
        int requested = request.RequestedCount > 0 ? request.RequestedCount : math.min(6, available);
        int offered = math.min(6, math.min(requested, available)); if (offered <= 0) return null;
        payload.Offered = offered; payload.Requested = requested;
        payload.Tiles.AddRange(Nearest(targets, o.pos, offered));
        foreach (var tile in payload.Tiles) payload.Before.Add(ReadTile(w, tile, snap.crops));
        payload.Key = $"farm:plant:seeder:{tool.item.objectID}#v{tool.item.variation}:s{tool.slot}:a{tool.item.auxDataIndex}:v{tool.item.variationUpdateCount}:seed{seed.item.objectID}#v{seed.item.variation}:n{offered}:" + string.Join(";", payload.Tiles.ConvertAll(t => $"{t.x},{t.y}"));
        string seedBaseNorm = $"farm:plant:seeder:{tool.item.objectID}#v#:s#:a#:v#:seed{seed.item.objectID}#v#:n#:#,#";
        string seedSlotNorm = "";
        for (int i = 0; i < payload.SeedSlots.Count; i++)
        {
            payload.Key += $":seed{payload.SeedSlots[i]}={payload.SeedItems[i].amount}";
            seedSlotNorm += ":seed#=#";
        }
        payload.NormalizedKey = payload.Tiles.Count > 1 ? seedBaseNorm : seedBaseNorm + seedSlotNorm;
        payload.WorkKey = payload.SeedSlots.Count == 0 && payload.Tiles.Count > 0
            ? FailureWorkKeyFact.AtTile(payload.NormalizedKey, payload.Tiles[payload.Tiles.Count - 1].x, payload.Tiles[payload.Tiles.Count - 1].y)
            : FailureWorkKeyFact.Named(payload.Key, payload.NormalizedKey);
        var binding = request.Copy(); binding.OfferedCount = offered;
        return new AICandidate { kind = "farm", key = payload.Key, actionMode = "plant", tiles = new List<int2>(payload.Tiles), tile = payload.Tiles[0], itemId = seed.item.objectID, itemVariation = seed.item.variation, itemCount = offered, progress = binding.MatchesGoal, farm = payload, life = binding };
    }
    private static AICandidate AttackHarvestCandidate(World w, Entity p, AIObservation o, LifeSelection request, Snap snap, List<int2> targets)
    {
        if (!AIBody.CanHitObject(w, p, out _, out _)) return null;   // 검수 1 F2: the hand FarmSkill hits the crop with
        int available = targets.Count;
        int requested = request.RequestedCount > 0 ? request.RequestedCount : math.min(6, available);
        int offered = math.min(6, math.min(requested, available)); if (offered <= 0) return null;
        var payload = new Selection { Mode = "harvest", Attack = true, SourceSlot = -1, Offered = offered, Requested = requested, Where = request.Where, UpperWhere = GoalWhere(request) };
        payload.Tiles.AddRange(Nearest(targets, o.pos, offered));
        foreach (var tile in payload.Tiles) payload.Before.Add(ReadTile(w, tile, snap.crops));
        payload.Key = $"farm:harvest:attack:n{offered}:" + string.Join(";", payload.Tiles.ConvertAll(t => $"{t.x},{t.y}"));
        payload.NormalizedKey = "farm:harvest:attack:n#:#,#";
        payload.WorkKey = payload.Tiles.Count > 0
            ? FailureWorkKeyFact.AtTile(payload.NormalizedKey, payload.Tiles[payload.Tiles.Count - 1].x, payload.Tiles[payload.Tiles.Count - 1].y)
            : FailureWorkKeyFact.Named(payload.Key, payload.NormalizedKey);
        var binding = request.Copy(); binding.OfferedCount = offered;
        return new AICandidate { kind = "farm", key = payload.Key, actionMode = "harvest", tiles = new List<int2>(payload.Tiles), tile = payload.Tiles[0], itemCount = offered, progress = binding.MatchesGoal, farm = payload, life = binding };
    }
    public static string Stale(World w, Entity p, AICandidate candidate) => SelectionStale(w, p, candidate?.farm);
    public static string SelectionStale(World w, Entity p, Selection selected) => SelectionStaleFact(w, p, selected)?.Text;
    public static FailureReasonFact? SelectionStaleFact(World w, Entity p, Selection selected)
    {
        if (selected == null) return FailureReasonFact.Fixed("농사 명시 선택 payload 없음");
        ContainedObjectsBuffer item = default;
        if (!selected.Attack && (!AIInventory.Read(w, p, selected.SourceSlot, out item) || !AIInventory.Stamp(item).Exact(AIInventory.Stamp(selected.Item)))) return FailureReasonFact.Fixed("선택한 종자/도구 슬롯 상태가 바뀜");
        for (int i = 0; i < selected.SourceSlots.Count; i++)
            if (!AIInventory.Read(w, p, selected.SourceSlots[i], out var sourceItem) || !AIInventory.Stamp(sourceItem).Exact(AIInventory.Stamp(selected.SourceItems[i]))) return FailureReasonFact.Fixed("선택한 종자 묶음의 슬롯 상태가 바뀜");
        for (int i = 0; i < selected.SeedSlots.Count; i++)
            if (!AIInventory.Read(w, p, selected.SeedSlots[i], out var seedItem) || !AIInventory.Stamp(seedItem).Exact(AIInventory.Stamp(selected.SeedItems[i]))) return FailureReasonFact.Fixed("씨앗 뿌리개가 쓸 종자 슬롯 상태가 바뀜");
        if (!selected.Attack && (selected.Mode != "plant" || selected.Seeder) && PlayerController.ItemIsBroken(item.objectData)) return FailureReasonFact.Fixed("선택한 농사 도구가 부서짐");
        float3 me = AIBody.Pos(w, p); var crops = CropsInView(w, me);
        // farmstale (2026-11-14): one reader and one blocked set for the whole check; a hoe tile is checked by the scan's own
        // rule (NewPlotOk) instead of the whole ordered list per tile (6 tiles x 3 checks per answer x ~1.8 s = the 32 s
        // frames of the base-20261114c live run)
        var tr = new AITileReader(w);
        HashSet<int2> plotBlocked = selected.Mode == "hoe" ? AIObjects.BlockedInView(w, p, out _) : null;
        int changed = 0;   // tiles someone else changed since the choice: the run skips them
        foreach (var before in selected.Before)
        {
            if (!AIVision.CanSee(me, before.Tile)) return FailureReasonFact.Fixed($"선택한 칸 ({before.Tile.x},{before.Tile.y})이 현재 안 보임", "선택한 칸 (#,#)이 현재 안 보임", reasonTarget: $"({before.Tile.x},{before.Tile.y})");
            var nowStamp = ReadTile(w, before.Tile, crops);
            if (!SameTile(before, nowStamp, selected.Mode))
            {
                // farmhoe 3 (review L5): the check at the start logs the two stamps as TileStale does
                AIPlayerSpikeMod.Log($"FARM: chosen tile ({before.Tile.x},{before.Tile.y}) changed before the start [{selected.Mode} {selected.Before.IndexOf(before) + 1}/{selected.Before.Count}]: at the choice {RuleStamp(before)} / now {RuleStamp(nowStamp)}; the run skips it");
                changed++;
                continue;
            }
            if (selected.Mode == "fill" && !IsWater(tr, before.Tile)) return FailureReasonFact.Fixed("선택한 물이 사라짐");
            if (selected.Mode == "hoe" && !NewPlotOk(w, p, tr, plotBlocked, me, before.Tile))
            {
                var top = tr.Top(before.Tile);
                AIPlayerSpikeMod.Log($"FARM: chosen tile ({before.Tile.x},{before.Tile.y}) no longer a new plot tile at the start: in view {(AIVision.CanSee(me, before.Tile) ? 1 : 0)}, plot {(IsPlot(before.Tile) ? 1 : 0)}, blocked {(plotBlocked.Contains(before.Tile) ? 1 : 0)}, top {top.tileType}/{top.tileset}");
                return FailureReasonFact.Fixed("선택한 땅 현재 조건이 바뀜");
            }
        }
        if (changed > 0 && changed == selected.Before.Count) return FailureReasonFact.Fixed($"선택한 칸 {changed}곳의 작물/땅 상태가 모두 바뀜", "선택한 칸 #곳의 작물/땅 상태가 모두 바뀜");
        return null;
    }
    public const string StaleUnseenWhy = "선택한 작업 칸이 화면 밖으로 바뀜";
    public static string TileStale(World w, Entity p, Selection selection, int index) => TileStale(w, p, selection, index, null, out _);
    // farmhoe (2026-11-14) / farmrange 2: with what this run's presses did (RunSets, from each press's whole area), a
    // chosen tile a press of this run changed (dug, watered, harvested, planted; noted as a plot) is this run's work
    // (thisRun, Core/AIFarmHoeRule.Judge), not a changed tile. Any other change ends the run as before, and is logged with
    // the two stamps (diagnosis).
    public sealed class RunSets
    {
        public readonly HashSet<int2> Dug = new HashSet<int2>(), Watered = new HashSet<int2>(), Harvested = new HashSet<int2>(), Planted = new HashSet<int2>();
        public AIFarmHoeRule.ByRun Of(int2 t) => new AIFarmHoeRule.ByRun { Dug = Dug.Contains(t), Watered = Watered.Contains(t), Harvested = Harvested.Contains(t), Planted = Planted.Contains(t) };
    }
    public static string TileStale(World w, Entity p, Selection selection, int index, RunSets run, out bool thisRun)
    {
        thisRun = false;
        if (selection == null || index < 0 || index >= selection.Before.Count) return null;
        var before = selection.Before[index]; var me = AIBody.Pos(w, p);
        if (!AIVision.CanSee(me, before.Tile)) return StaleUnseenWhy;
        var now = ReadTile(w, before.Tile, CropsInView(w, me));
        if (SameTile(before, now, selection.Mode)) return null;
        var by = run != null ? run.Of(before.Tile) : default;
        var verdict = AIFarmHoeRule.Judge(RuleStamp(before), RuleStamp(now), by, selection.Mode);
        if (verdict == AIFarmHoeRule.Verdict.ThisRun) { thisRun = true; return null; }
        AIPlayerSpikeMod.Log($"FARM: chosen tile ({before.Tile.x},{before.Tile.y}) changed before its turn [{selection.Mode} {index + 1}/{selection.Before.Count}]: "
            + $"at the choice {RuleStamp(before)} / now {RuleStamp(now)}; by a press of this run: dug {(by.Dug ? "yes" : "no")}, watered {(by.Watered ? "yes" : "no")}, harvested {(by.Harvested ? "yes" : "no")}, planted {(by.Planted ? "yes" : "no")}");
        return "선택한 칸의 작물/땅이 작업 전에 바뀜";
    }
    // farmrange N1 (farmhoe-review-2.md): a tile inside the selection's area (the request's where and the goal's where,
    // the filters of Eligible); outside it a side change of a press is noted (plot) but not counted as work
    public static bool InSelectionArea(Selection s, int2 t) => s == null || InWhere(t, s.Where) && InWhere(t, s.UpperWhere);
    // Eligible's upperWhere. farmdefect 2: under a farm goal over a rect / region / tile every farm selection but fill is
    // held inside it, bound to the goal or not (Core AIFarmPlotOrder.UpperWhere); so are FieldOutOfViewForScript, the selection's
    // UpperWhere (InSelectionArea: the press's side changes counted, the size's InArea) and the remembered plots offered
    private static string GoalWhere(LifeSelection request)
    {
        if (request == null) return null;
        var g = AIBrain.Goal;
        return AIFarmPlotOrder.UpperWhere(g != null && g.kind == GoalKind.Farm, g?.mode, g?.where, request.Branch, request.Mode, request.MatchesGoal && request.Goal is AIGoal goal ? goal.where : null);
    }
    private static AIFarmHoeRule.Stamp RuleStamp(TileStamp s) => new AIFarmHoeRule.Stamp
    {
        Dug = s.Dug, Watered = s.Watered, HasCrop = s.HasCrop, Ripe = s.Ripe,
        CropIndex = s.CropEntity.Index, CropVersion = s.CropEntity.Version, CropId = (int)s.CropId
    };
    // farmrange 1 (2026-11-14, farmrange-design.md 1.1): the held farm tool's area. max = the item's prefabTileSize.x;
    // resizable = the equipment prefab has ResizableTileSizeCD; var = the player's PlacementSizeByEquipmentTypeBuffer for
    // the tool's slot type (254 = not set yet); k = Core AIToolSize.Size (farmflow C3: moved there). gameStart = PlacementCD.bestPositionToPlaceAt
    // (the start the game took last tick for the aimed point). Any part not read stays at its "unknown" value.
    public struct ToolRange
    {
        public bool Read, GameStartRead;
        public string Slot;
        public int Max, Var, K;
        public bool Resizable;
        public int2 GameStart;
        public bool GameCanPlace;
        public override string ToString() => Read ? $"{Slot} max {Max} resizable {(Resizable ? 1 : 0)} var {Var} k {K}" : "tool range not read";
    }
    private static bool _rangeErrLogged;
    public static ToolRange ReadToolRange(World w, Entity p, ContainedObjectsBuffer held)
    {
        var r = new ToolRange { Max = -1, Var = -1, K = -1 };
        try
        {
            var em = w.EntityManager;
            var info = PugDatabase.GetObjectInfo(held.objectID, held.variation);
            if (info != null)
            {
                EquipmentSlotType slot; string name;
                if (info.objectType == ObjectType.Hoe) { slot = EquipmentSlotType.HoeSlot; name = "hoe"; }
                else if (info.objectType == ObjectType.WaterCan) { slot = EquipmentSlotType.WaterCanSlot; name = "watercan"; }
                else if (info.objectType == ObjectType.Seeder) { slot = EquipmentSlotType.SeederSlot; name = "seeder"; }
                else if (info.objectType == ObjectType.Shovel) { slot = EquipmentSlotType.ShovelSlot; name = "shovel"; }
                else { slot = EquipmentSlotType.NonUsableSlot; name = null; }
                if (name != null)
                {
                    r.Slot = name; r.Max = math.max(1, info.prefabTileSize.x);
                    bool prefabRead = false;
                    using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
                        if (q.CalculateEntityCount() == 1)
                        {
                            var prefab = PugDatabase.GetPrimaryPrefabEntity(held.objectID, q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob, held.variation);
                            if (prefab != Entity.Null)
                            {
                                r.Resizable = em.HasComponent<ResizableTileSizeCD>(prefab);
                                prefabRead = true;
                            }
                        }
                    if (em.HasBuffer<PlacementSizeByEquipmentTypeBuffer>(p))
                    {
                        var buf = em.GetBuffer<PlacementSizeByEquipmentTypeBuffer>(p, true);
                        // review L1: GetElementForEquipment is ElementAt (no length check in a release build); its slots
                        // are Shovel 0, WaterCan 1, Hoe 2, Roofing 3, Seeder 4 (PlacementSizeByEquipmentTypeBufferExtensions)
                        int index = slot == EquipmentSlotType.ShovelSlot ? 0 : slot == EquipmentSlotType.WaterCanSlot ? 1 : slot == EquipmentSlotType.HoeSlot ? 2 : 4;
                        if (buf.Length > index) r.Var = buf.GetElementForEquipment(slot).sizeVariationToPlace;
                    }
                    r.Read = AIToolSize.ResolveRange(r.Max, prefabRead, r.Resizable, r.Var >= 0, r.Var, out r.K);
                }
            }
            if (em.HasComponent<PlacementCD>(p))
            {
                var pc = em.GetComponentData<PlacementCD>(p);
                r.GameStart = new int2(pc.bestPositionToPlaceAt.x, pc.bestPositionToPlaceAt.z); r.GameCanPlace = pc.canPlaceObject; r.GameStartRead = true;
            }
        }
        catch (Exception e)
        {
            if (!_rangeErrLogged) { _rangeErrLogged = true; AIPlayerSpikeMod.LogError("farm: tool range read failed (logged once)", e); }
        }
        return r;
    }
    // the cells of an area (AIFarmRange.Tiles order) as the press rules see them. farmflow C4 (farmrange-design-34.md 3.1):
    // Rail (RL) and Immune (IM) from the tile read; extras = the reads that plan or check a press's size also get the ground
    // decorations, the diggable objects, the objects and the unseen tiles (AIFarmCellRead, AITileReader.cs)
    public static AIFarmRange.Cell[] ReadRange(World w, Entity p, int2 s, int k, bool removable, bool extras = false)
    {
        var tiles = AIFarmRange.Tiles(s, k);
        var res = new AIFarmRange.Cell[tiles.Count];
        var tr = new AITileReader(w);
        var me = AIBody.Pos(w, p);
        var crops = CropsInView(w, me);
        Dictionary<int2, int> gone = removable ? RemovableByWater(w, s, k) : null;
        var ex = extras ? AIFarmCellRead.Read(w, p, s, k) : null;
        for (int i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            tr.Read(t, out var c);
            var top = tr.Top(t);
            var cell = new AIFarmRange.Cell { Dug = c.HasDug, Watered = c.HasWatered };
            cell.Ground = top.tileType == TileType.ground && Hoeable(w, p, top.tileset);
            cell.NonGround = top.tileType == TileType.floor || top.tileType == TileType.rug || top.tileType == TileType.rail || top.tileType == TileType.litFloor
                || top.tileType == TileType.looseFlooring || top.tileType == TileType.chrysalis || top.tileType == TileType.groundSlime;
            cell.Slime = top.tileType == TileType.groundSlime;
            // farmflow C4: RL = a rail on top (the same read that makes it NonGround -> DIG_UP). The one place to read rails
            // through AIRail.AnyRail / AIRailRead.At (rail-14f 55f5af5a, a rail under the top too) once that is in the base
            cell.Rail = top.tileType == TileType.rail;
            // IM only on the size's reads (review L-3: on the other reads a 1x1 press on an immune tile with a floor beside
            // stays predicted DigUp and held back before it, as in C3, instead of None and six presses the game ignores)
            if (ex != null) { cell.Immune = c.HasImmune; cell.Decor = ex.Decor.Contains(t); cell.DigObject = ex.DigObject.Contains(t); cell.Object = ex.Object.Contains(t); cell.Unknown = ex.Unseen.Contains(t); }
            cell.Water = top.tileType == TileType.water && top.tileset != 3;
            if (crops.TryGetValue(t, out var crop))
            {
                cell.HasCrop = true; cell.CropIndex = crop.e.Index; cell.CropVersion = crop.e.Version; cell.CropId = (int)crop.id; cell.RootPlant = crop.root;
                // HoeSlot.EntityIsPlantReadyForHarvest: PlantCD and finished growing (a seed with GrowingCD only is not
                // ready: review L6), or a wild mushroom always
                cell.Ripe = crop.ripe && w.EntityManager.HasComponent<PlantCD>(crop.e) || crop.id == ObjectID.Mushroom || crop.id == ObjectID.MossMushroom || crop.id == ObjectID.GlowingMushroom;
            }
            if (gone != null && gone.TryGetValue(t, out int rid)) { cell.Removable = true; cell.RemovableId = rid; }
            res[i] = cell;
        }
        return res;
    }
    // tiles of the area with something water removes (CanBeRemovedByWaterCD; WaterCanSlot.PlaceItem removes it instead of watering)
    private static Dictionary<int2, int> RemovableByWater(World w, int2 s, int k)
    {
        var res = new Dictionary<int2, int>();
        var em = w.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CanBeRemovedByWaterCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (AIFarmRange.Inside(s, k, t) && !res.ContainsKey(t)) res[t] = em.HasComponent<ObjectDataCD>(e) ? (int)em.GetComponentData<ObjectDataCD>(e).objectID : 0;
            }
        return res;
    }
    // farmflow C4 (farmrange-design-34.md 4.3, user 2026-11-15 Q1): where a hoe press may make a new plot, for the square
    // (s, k): inside the field's spots (the base's farm room: AIFarmPlotBook.Spots), FallbackField there (doors and
    // their neighbours, objects: not field)
    public static IFarmField FieldRule(World w, Entity p, int2 s, int k)
    {
        return new AIFarmSpotField(new FallbackField(AIFarmCellRead.Doors(w, s, k), AIFarmCellRead.Objects(w, p, s, k)), AIFarmPlotBook.Spots(w, p, AIBody.TileOf(AIBody.Pos(w, p))));
    }
    public static AISkill Make(AICandidate candidate)
    {
        var s = new FarmSkill(candidate.farm);
        if (!string.IsNullOrEmpty(candidate.key) && candidate.farm == null) s.SetWorkKey(candidate.key, FailureWorkKeyFact.Plain(candidate.key));
        return s;
    }
    private static List<int2> Nearest(List<int2> l, float3 me, int n)
    {
        var c = new List<int2>(l);
        c.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
        if (c.Count > n) c.RemoveRange(n, c.Count - n);
        // visit in a short chain: nearest first, then each next nearest to the last
        var res = new List<int2>();
        float2 at = me.xz;
        while (c.Count > 0)
        {
            int bi = 0; float bd = float.MaxValue;
            for (int i = 0; i < c.Count; i++) { float d = math.distance(at, (float2)c[i]); if (d < bd) { bd = d; bi = i; } }
            res.Add(c[bi]); at = (float2)c[bi]; c.RemoveAt(bi);
        }
        return res;
    }

    private static int2 FieldCentre(float3 me)
    {
        float2 sum = float2.zero; int n = 0; var field = FieldTiles(me);
        foreach (var t in field) { sum += (float2)t; n++; }
        if (n == 0) return AIBase.BaseTile;
        float2 c = sum / n; int2 best = default; float bd = float.MaxValue;
        foreach (var t in field) { float d = math.distance(c, (float2)t); if (d < bd) { bd = d; best = t; } }
        return best;
    }

    private static bool _lastGoBudgetExhausted;
    internal static bool LastGoBudgetExhausted => _lastGoBudgetExhausted;

    internal static bool WalkOption(World w, Entity p, float3 me, int2 at, string what, string why, string curKey, out AICandidate c, out bool running) => GoOption(w, p, me, at, what, why, curKey, out c, out running);
    // 4-way GoOption wrapper: checks running before search, respects the outer search budget, and records failure only on confirmed NoRoute.
    internal static bool GoOptionEx(World server, Entity player, float3 me, int2 at, string what, string why, string curKey, ref int searchBudgetLeft, out AICandidate c, out bool running, out bool budgetExhausted, bool designated = false, bool bypassPlanNone = false)
    {
        c = null; running = false; budgetExhausted = false; _lastGoBudgetExhausted = false; NoteGoFail("");
        if (!designated && !bypassPlanNone && AIWayLayer.Memory.PlanNoneOut(at, false)) return false;
        var stands = CollectGoStands(server, player, me, at);
        if (IsWalkingToGoTarget(curKey, at, stands)) { running = true; return false; }
        if (searchBudgetLeft <= 0) { budgetExhausted = true; _lastGoBudgetExhausted = true; return false; }
        searchBudgetLeft--;
        bool ok = GoOption(server, player, me, at, what, why, curKey, out c, out running, designated || bypassPlanNone);
        budgetExhausted = _lastGoBudgetExhausted;
        return ok;
    }
    private static bool GoOption(World server, Entity player, float3 me, int2 at, string what, string why, string curKey, out AICandidate c, bool designated = false) => GoOption(server, player, me, at, what, why, curKey, out c, out _, designated);
    private static bool GoOption(World server, Entity player, float3 me, int2 at, string what, string why, string curKey, out AICandidate c, out bool running, bool designated = false)
    {
        c = null; running = false; _lastGoBudgetExhausted = false; NoteGoFail("");
        if (!designated && AIWayLayer.Memory.PlanNoneOut(at, false)) return false;
        var stands = CollectGoStands(server, player, me, at);
        if (IsWalkingToGoTarget(curKey, at, stands)) { running = true; return false; }
        int2 st = default; string w = "";
        var plan = stands.Count > 0 ? AIApproach.FirstCached(server, player, stands, out st, out w) : null;
        bool planUsable = AIBrain.CanUseApproachPlan(plan);
        if (!planUsable) w = AIBrain.ApproachRouteRejectWhy(plan, w);
        var outcome = FarmGoRules.Classify(alreadyRunning: false, outerBudgetExhausted: false, planFound: planUsable, innerCapped: false);
        if (outcome == FarmGoOutcome.BudgetExhausted)
        {
            _lastGoBudgetExhausted = true;
            return false;
        }
        if (outcome != FarmGoOutcome.Found)
        {
            if (stands.Count > 0) AIWayLayer.Memory.Planned(at, WayPlanSays.None, w, $"farm:go:{at.x},{at.y}");
            NoteGoFail(stands.Count == 0 ? "주변 설 칸을 아직 모름" : string.IsNullOrEmpty(w) ? "갈 길을 찾지 못함" : $"갈 길 없음({w})");
            AIPlayerSpikeMod.Log($"FARM: no route to {what} ({at.x},{at.y}): {w}");
            return false;
        }
        if (!plan.partial) AIWayLayer.Memory.Planned(at, WayPlanSays.Found, "", $"farm:go:{at.x},{at.y}");
        string k = $"dig:{st.x},{st.y}";
        if (k == curKey) { running = true; return false; }
        c = AIApproach.WalkCandidate(st, what, true);
        return true;
    }
    internal static List<int2> CollectGoStandsForScript(World server, Entity player, float3 me, int2 at) => CollectGoStands(server, player, me, at);

    // Checks whether the single stand tile the execution skill picks is occupied by the player or reachable via a walk-only route.
    internal static bool CanWalkReachStandForScript(World server, Entity player, float3 me, int2 target, FarmRole role)
    {
        var tr = new AITileReader(server);
        int2 stand;
        bool hit = false;
        if (role != FarmRole.GroundOutWalk && AIVision.CanSee(me, target))
        {
            var crops = CropsInView(server, me);
            if (crops.TryGetValue(target, out var crop) && crop.root && crop.ripe) hit = true;
        }
        bool hasStand = role == FarmRole.GroundOutWalk
            ? GroundFixSkill.TryNearestStand(server, player, tr, me, target, out stand)
            : StandFor(server, player, tr, me, target, out stand, hit: hit);
        if (!hasStand) return false;
        if (stand.Equals(AIBody.TileOf(me))) return true;
        return AIBrain.CanUseApproachPlan(AIBrain.PlanC(server, player, stand, out _, walkOnly: true));
    }

    private static List<int2> CollectGoStands(World server, Entity player, float3 me, int2 at)
    {
        var tr = new AITileReader(server);
        var stands = new List<int2>();
        HashSet<int2> blocked;
        try { blocked = new HashSet<int2>(AIObjects.BlockedInView(server, player, out _)); } catch { blocked = new HashSet<int2>(); }
        foreach (var rs in AIMemory.RememberedStations(me)) blocked.Add(rs.tile);
        for (int r = 1; r <= 3 && stands.Count == 0; r++)
            for (int x = -r; x <= r; x++)
                for (int y = -r; y <= r; y++)
                {
                    if (math.max(math.abs(x), math.abs(y)) != r) continue;
                    var t = at + new int2(x, y);
                    if ((AIVision.CanSee(me, t) || AITravel.Known(t)) && tr.Walkable(t) && !blocked.Contains(t)) stands.Add(t);
                }
        stands.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
        return stands;
    }
    private static bool IsWalkingToGoTarget(string curKey, int2 at, List<int2> stands)
    {
        if (string.IsNullOrEmpty(curKey)) return false;
        if (curKey == $"dig:{at.x},{at.y}") return true;
        for (int i = 0; i < stands.Count; i++)
            if (curKey == $"dig:{stands[i].x},{stands[i].y}") return true;
        return false;
    }

    // Ground tiles to dig: in view, 3-9 tiles from base, top tile ground of a hoeable tileset, walkable, no object on it,
    // not a recently failed tile; next to the existing plots first (one compact field), else about 4 tiles from base.
    private static List<int2> NewPlotTiles(World server, Entity player, float3 me, int n) => NewPlotTiles(server, player, me, n, out _);
    internal static List<int2> HoeTiles(World server, Entity player, Snap snap) => NewPlotTiles(server, player, snap.me, int.MaxValue, out _, snap);   // every tile a hoe step would till now
    // farmfix R5 (review: with count = Want the first n tiles were picked and the avoided ones removed after, so 0 tiles
    // could be left while safe tiles were next): the hoe's avoided tiles are left out of the candidates before the pick
    // (base14g merge: the farm plan's candidates too)
    private static List<int2> NewPlotTiles(World server, Entity player, float3 me, int n, out List<int2> avoided, Snap snap = null, bool designated = false)
    {
        if (snap?.plan != null)
        {
            var pc = new List<int2>();
            foreach (var h in snap.plan.Hoe) pc.Add(new int2(h.x, h.y));
            var zonePlots = new List<int2>();
            foreach (var k in snap.field) if (snap.planNow.InZone(k.x, k.y)) zonePlots.Add(k);
            avoided = FilterFarmTiles(pc, "hoe", designated);
            return AIFarmPlotOrder.Order(pc, zonePlots, AIBody.TileOf(me), me.xz, n);
        }
        var tr = new AITileReader(server);
        var blocked = AIObjects.BlockedInView(server, player, out _);
        int2 b = AIBody.TileOf(me);
        var view = AIVision.ViewRect(me);
        var cand = new List<int2>();
        var zoneOnly = snap?.zoneOnly;
        var spots = AIFarmPlotBook.Spots(server, player, b);
        for (int x = view.X0; x <= view.X1; x++)
            for (int y = view.Y0; y <= view.Y1; y++)
            {
                var t = new int2(x, y);
                if (zoneOnly != null && !zoneOnly(t.x, t.y) || !spots(t)) continue;
                if (NewPlotOk(server, player, tr, blocked, me, t)) cand.Add(t);
            }
        avoided = FilterFarmTiles(cand, "hoe", designated);
        return AIFarmPlotOrder.Order(cand, FieldTiles(me), b, me.xz, n);
    }

    // One tile as a new plot tile (NewPlotTiles' scan of the tiles in view, the hoe area's end, SelectionStale): in view, not already a plot, no object on it, top tile
    // ground of a hoeable tileset, a walkable tile next to it. Prior failed presses are observations, not a tile ban.
    // The rule is Core's AIFarmPlotOrder.NewPlot (tested); the game reads stay lazy as before (no tile read for a tile
    // out of view, a plot or blocked; Hoeable only for ground, HasStand last).
    private static bool NewPlotOk(World server, Entity player, AITileReader tr, HashSet<int2> blocked, float3 me, int2 t)
    {
        bool inView = AIVision.CanSee(me, t), isPlot = IsPlot(t), isBlocked = blocked.Contains(t);
        if (!AIFarmPlotOrder.NewPlot(inView, isPlot, isBlocked, true, true, true)) return false;
        var top = tr.Top(t);
        bool ground = top.tileType == TileType.ground, hoeable = ground && Hoeable(server, player, top.tileset);
        if (!AIFarmPlotOrder.NewPlot(inView, isPlot, isBlocked, ground, hoeable, true)) return false;
        return AIFarmPlotOrder.NewPlot(inView, isPlot, isBlocked, ground, hoeable, HasStand(tr, t));
    }

    // With no seed anywhere: break ripe wild plants in view (on natural ground; crops on dug-up ground are harvested by the farm work); they give their fruit
    // and may give seeds (learned drops tell after the first one).
    private static void WildSeedOptions(World server, Entity player, float3 me, string curKey, List<AICandidate> res)
    {
        var em = server.EntityManager;
        var l = new List<(float d, Crop c, float3 p)>();
        foreach (var kv in CropsInView(server, me))
        {
            var c = kv.Value;
            if (!c.ripe || AIFarmPlotBook.FieldCrop(server, c.e)) continue;   // a field crop is harvested by the farm work
            // The model can retry a previously undamaged target.
            float3 p = em.GetComponentData<LocalTransform>(c.e).Position;
            l.Add((math.distance(me.xz, p.xz), c, p));
        }
        l.Sort((a, b) => a.d.CompareTo(b.d));
        for (int i = 0; i < l.Count; i++)
        {
            var x = l[i];
            string k = "break:" + x.c.e.Index;
            if (k == curKey) continue;
            res.Add(new AICandidate { kind = "break", key = k, entity = x.c.e, tile = AIBody.TileOf(x.p), targetLabel = x.c.id.ToString(), progress = true });
        }
    }

    // ------------------------------------------------------------------ script helpers

    internal static bool FirstSeederSeedPublic(World w, Entity p, out ObjectID id, out int variation, out int totalCount)
    {
        id = ObjectID.None; variation = 0; totalCount = 0;
        var first = FirstSeederSeed(w, p);
        if (first.slot < 0) return false;
        id = first.item.objectID;
        variation = first.item.variation;
        foreach (int i in AIInventory.CarriedSlots(w, p))
            if (AIInventory.Read(w, p, i, out var x) && x.objectID == id && x.variation == variation && x.amount > 0)
                totalCount += x.amount;
        return totalCount > 0;
    }

    // Farm plan patch predicate for Seeder Judge(Purpose.Seed).
    // Controlled by the execution attribute sel.PlanRequired; returns null when no plan applies, and refuses all tiles if a plan is required but patch data cannot be confirmed.
    internal static Func<int2, bool> SeederPatchPredicate(World w, Entity p, Selection sel)
    {
        if (sel == null || !sel.Seeder || sel.SeedItems.Count == 0) return null;
        if (!sel.PlanRequired) return null;
        var planNow = AIBasePlan.FarmPlanAt(w, p, AIBody.TileOf(AIBody.Pos(w, p)));
        if (planNow == null || planNow.Farm == null || planNow.Farm.Total <= 0)
            return _ => false;
        string seedName = sel.SeedItems[0].objectID.ToString();
        var corePred = FarmPlanView.SeedPatchPredicate(planNow.Farm, planNow.Tiles, seedName);
        return t => corePred((t.x, t.y));
    }

    // Total tile count of a count-less designated farm area step (hoe: all area tiles; others: field plots inside the area).
    internal static int AreaTileCountForScript(float3 me, AIGoal g)
    {
        if (g == null || !AILifeGoalForm.FarmAreaStep(g.mode, g.where, g.count)) return 0;
        if (g.mode == "hoe") return AreaTiles(g.where).Count;
        int n = 0;
        foreach (var t in FieldTiles(me))
            if (InWhere(t, g.where)) n++;
        return n;
    }

    internal static List<int2> BareInWhereForScript(Snap snap, LifeSelection request)
    {
        if (snap == null || snap.bare.Count == 0) return null;
        string upper = GoalWhere(request);
        return snap.bare.FindAll(t => InWhere(t, request?.Where) && InWhere(t, upper));
    }

    internal static List<FarmBagSeed> BagSeedsRaw(World w, Entity p, out int totalConfirmedBagSeeds)
    {
        var list = new List<FarmBagSeed>();
        totalConfirmedBagSeeds = 0;
        foreach (var s in SeedSlots(w, p))
        {
            int amt = math.max(1, s.item.amount);
            totalConfirmedBagSeeds += amt;
            list.Add(new FarmBagSeed(ItemKey(s.item), s.slot, amt));
        }
        return list;
    }

    internal static int PlanEmptyOutCountForSeed(LifeSelection baseReq, Snap snap, string seedName)
    {
        if (snap?.plan == null || snap.plan.EmptyOut.Count == 0 || string.IsNullOrEmpty(seedName)) return 0;
        string upper = GoalWhere(baseReq);
        return snap.plan.EmptyOutCountForSeed(SeedName(seedName), (x, y) => InWhere(new int2(x, y), baseReq?.Where) && InWhere(new int2(x, y), upper));
    }

    internal static int EligibleCountForSeed(World w, Entity p, float3 me, LifeSelection baseReq, Snap snap, string seedName)
        => EligibleCountForSeed(w, p, me, baseReq, snap, seedName, excludePeerAll: false, out _);

    internal static int EligibleCountForSeed(World w, Entity p, float3 me, LifeSelection baseReq, Snap snap, string seedName, bool excludePeerAll, out bool peerClaimedAll)
    {
        peerClaimedAll = false;
        var q = baseReq.Copy();
        q.Mode = "plant";
        q.Item = seedName ?? "";
        var targets = Eligible(w, p, me, q, snap);
        if (targets.Count == 0) return 0;
        var filtered = ExcludePeerClaimedForMe("plant", targets, excludePeerAll);
        peerClaimedAll = filtered.Count == 0;
        return filtered.Count;
    }

    internal static List<int2> EligibleForScript(World w, Entity p, float3 me, LifeSelection request, Snap snap, out List<int2> avoided)
        => Eligible(w, p, me, request, snap, out avoided);

    internal static List<int2> RangeRootsForScript(World w, Entity p, float3 me, string mode, string item, string where, Snap snap, out string noHand)
        => RangeRoots(w, p, me, mode, item, where, GoalWhere(AILife.ForGoal(AIBrain.Goal)), snap, out noHand);

    internal static int DryBareCount(World w, Snap snap, LifeSelection request)
    {
        if (snap == null || snap.bare.Count == 0) return 0;
        var tr = new AITileReader(w);
        string upper = GoalWhere(request);
        int n = 0;
        foreach (var t in snap.bare)
            if (InWhere(t, request?.Where) && InWhere(t, upper) && !IsWatered(tr, t)) n++;
        return n;
    }

    internal static int WildSeedCount(World server, float3 me, Snap snap)
    {
        if (snap?.crops == null) return 0;
        int n = 0;
        foreach (var kv in snap.crops)
            if (kv.Value.ripe && !AIFarmPlotBook.FieldCrop(server, kv.Value.e)) n++;
        return n;
    }

    internal static bool FieldOutOfViewForScript(LifeSelection request, float3 me, out int2 centre, out List<int2> allOut)
    {
        centre = default;
        allOut = new List<int2>();
        string upper = GoalWhere(request);
        var area = new List<int2>();
        var seen = new List<bool>();
        foreach (var t in FieldTiles(me))
        {
            if (!InWhere(t, request.Where) || !InWhere(t, upper)) continue;
            bool v = AIVision.CanSee(me, t);
            area.Add(t); seen.Add(v);
            if (!v) allOut.Add(t);
        }
        allOut.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
        return AIFarmPlotOrder.FieldToWalk(area, seen, out centre);
    }

    internal static bool TryTileWalkTarget(World w, Entity p, float3 me, LifeSelection request, out int2 tile, out bool isFill)
    {
        tile = default; isFill = false;
        if (request == null || !Coordinates(request.Where, "tile:", 2, out var xy)) return false;
        var t = new int2(xy[0], xy[1]);
        if (AIVision.CanSee(me, t)) return false;
        if (request.Mode == "fill")
        {
            if ((S.water.ContainsKey(t) || AIFarmPlotOrder.HasNearbyWater(S.water, t)) && AIFarmPlotOrder.CanWantsWater(WaterCan(w, p, out _, out int cw, out int cm, out _), cw, cm))
            { tile = t; isFill = true; return true; }
            return false;
        }
        if (FieldTiles(me).Contains(t) && InWhere(t, GoalWhere(request)))
        { tile = t; return true; }
        return false;
    }

    internal static List<int2> FillWaterWalkOrder(float3 me, Snap snap)
    {
        var far = new List<int2>();
        foreach (var t in S.water.Keys) if (!AIVision.CanSee(me, t)) far.Add(t);
        if (far.Count == 0) return far;
        return AIFarmPlotOrder.WaterOrder(far, snap.plots > 0 ? FieldCentre(me) : AIBase.BaseTile, me.xz, far.Count);
    }

    internal static string WaterAgo(int2 t) => S.water.TryGetValue(t, out long unix) ? AIMemory.Ago(unix) : "";

    // Read-only unchecked plots lookup (does not call S.checkedPlots.Note during Load).
    internal static void UncheckedPlotsReadOnly(World w, float3 me, LifeSelection request, Snap snap, out List<int2> inViewToNote, out List<int2> farUnchecked)
    {
        inViewToNote = new List<int2>();
        farUnchecked = new List<int2>();
        if (request == null || snap == null || request.Mode == "hoe" || request.Mode == "fill") return;
        string upper = GoalWhere(request);
        float now = Time.realtimeSinceStartup;
        string step = CheckedStep;
        foreach (var t in snap.field)
        {
            if (!InWhere(t, request.Where) || !InWhere(t, upper)) continue;
            if (AIVision.CanSee(me, t)) inViewToNote.Add(t);
            else if (!S.checkedPlots.Has(step, t, now)) farUnchecked.Add(t);
        }
        farUnchecked.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
    }

    // The one place the farm script notes plots as checked (S.checkedPlots) and logs it. why: "start" (a farm row started:
    // its build's range plots in view with nothing to do), "start-walk" (the unchecked plot walk started: every range plot in
    // view), "end" (a farm skill ended: the tiles it did with nothing left to do). inView / work: the build's range plots in
    // view and those with work (-1: not a start).
    internal static void NotePlotsChecked(World w, float3 me, LifeSelection request, Snap snap, List<int2> inViewPlots, string why, int inView = -1, int work = -1)
    {
        if (inViewPlots == null || inViewPlots.Count == 0 || request == null || snap == null) return;
        const int shown = 8;
        var head = new List<string>();
        for (int i = 0; i < inViewPlots.Count && i < shown; i++) head.Add($"({inViewPlots[i].x},{inViewPlots[i].y})");
        AIPlayerSpikeMod.Log($"SCRIPT farm checked ({why}): mode={request.Mode} +{inViewPlots.Count} plots [{string.Join(" ", head)}{(inViewPlots.Count > shown ? $" +{inViewPlots.Count - shown}" : "")}]"
            + (inView >= 0 ? $" range plots in view {inView}, with work {work}" : "") + " area=farm");
        var tr = new AITileReader(w);
        float now = Time.realtimeSinceStartup;
        string step = CheckedStep;
        string upper = GoalWhere(request);
        bool designated = IsDesignatedFarm(request, upper);
        S.checkedPlots.Note(step, inViewPlots, now, t =>
            snap.crops.TryGetValue(t, out var c)
                ? AIFarmPlotOrder.CheckRipeIn(request.Mode, InWhere(t, request.Where) && InWhere(t, upper), CropItem(w, request.Item, c), c.ripe, IsFarmHeld("harvest", t, designated), SecondsLeft(c, IsWatered(tr, t)))
                : -1f);
    }

    internal static void NoteUncheckedNoWay(int2 t)
        => S.checkedPlots.NoteNoWay(CheckedStep, t, Time.realtimeSinceStartup);

    // the checked plots' step (FarmChecked.StepKey): the current farm goal's mode, item and where; null with no farm goal
    static string CheckedStep { get { var g = AIBrain.Goal; return g != null && g.kind == GoalKind.Farm ? FarmChecked.StepKey(g.mode, g.item == ObjectID.None ? "" : g.item.ToString(), g.where) : null; } }

    // a farm step starts (the farm script takes a new goal revision): another step's checks are cleared; the live checks kept
    internal static int CheckedStepBegin() => S.checkedPlots.Begin(CheckedStep, Time.realtimeSinceStartup);

    internal static AICandidate HarvestWaitForScript(World w, float3 me, Snap snap, LifeSelection request, out int waitSec)
    {
        waitSec = 0;
        var c = HarvestWait(w, me, snap, request);
        if (c != null) waitSec = c.waitSeconds;
        return c;
    }

    internal static void AddWildSeedOptionsForScript(World w, Entity p, float3 me, string curKey, List<AICandidate> res)
        => WildSeedOptions(w, p, me, curKey, res);

    // Materializes in-view plant candidates: always supplies hand plant, and also supplies Seeder when conditions hold so Pick can fall back in the same build.
    internal static void MakePlantCandidatesForScript(World w, Entity p, AIObservation o, LifeSelection baseReq, Snap snap, string seedName, bool seederBlocked, out AICandidate seederCand, out AICandidate handCand, out bool peerClaimedAll, out bool transientBlockedAll, out string transientBlockedWhy)
    {
        seederCand = null;
        handCand = null;
        peerClaimedAll = false;
        transientBlockedAll = false;
        transientBlockedWhy = "";
        var q = baseReq.Copy();
        q.Mode = "plant";
        q.Item = seedName ?? "";
        var targets = Eligible(w, p, o.pos, q, snap, out _);
        if (targets.Count == 0) return;
        bool designated = IsDesignatedFarm(q, GoalWhere(q));
        targets = ExcludePeerClaimedForMe("plant", targets, allowAllExcluded: !designated && string.IsNullOrEmpty(AIBrain.Goal?.mode));
        if (targets.Count == 0) { peerClaimedAll = true; return; }

        var seederTargets = AITileBlocker.FilterTransientBlocked(w, p, targets, "plant", useSeeder: true, out var seederBlockedTiles, out var seederWhy);
        var handTargets = AITileBlocker.FilterTransientBlocked(w, p, targets, "plant", useSeeder: false, out var handBlockedTiles, out var handWhy);

        if (!seederBlocked && seederTargets.Count > 0)
        {
            var seeders = SeederSlots(w, p);
            if (seeders.Count > 0 && FirstSeederSeedPublic(w, p, out ObjectID fid, out int fvar, out int fcnt)
                && ItemFilter(q.Item, fid, fvar))
            {
                int batchCap = q.RequestedCount > 0 ? math.min(6, q.RequestedCount) : 6;
                if (math.min(math.min(seederTargets.Count, fcnt), batchCap) >= 2)
                {
                    var sq = q.Copy();
                    sq.Second = "seeder:" + ItemKey(seeders[0].item);
                    seederCand = SeederCandidate(w, p, o, sq, snap, seederTargets);
                }
            }
        }
        if (handTargets.Count > 0)
            handCand = MaterializeInViewFarmCandidate(w, p, o, q, snap, handTargets);
        if (seederCand == null && handCand == null && (handBlockedTiles.Count > 0 || seederBlockedTiles.Count > 0))
        {
            transientBlockedAll = true;
            transientBlockedWhy = !string.IsNullOrEmpty(handWhy) ? handWhy : seederWhy;
        }
    }

    // Materializes an in-view hoe/water/fill/harvest candidate without walk/wait fallbacks.
    internal static AICandidate MakeActCandidateForScript(World w, Entity p, AIObservation o, LifeSelection request, Snap snap, out int eligibleCount, out List<int2> held, out bool peerClaimedAll, out bool transientBlockedAll, out string transientBlockedWhy)
    {
        peerClaimedAll = false;
        transientBlockedAll = false;
        transientBlockedWhy = "";
        var targets = Eligible(w, p, o.pos, request, snap, out held);
        eligibleCount = targets.Count;
        if (targets.Count == 0) return null;
        bool designated = IsDesignatedFarm(request, GoalWhere(request));
        targets = ExcludePeerClaimedForMe(request?.Mode, targets, allowAllExcluded: !designated && string.IsNullOrEmpty(AIBrain.Goal?.mode));
        if (targets.Count == 0) { peerClaimedAll = true; return null; }
        targets = AITileBlocker.FilterTransientBlocked(w, p, targets, request?.Mode, useSeeder: false, out var transientBlocked, out var transientWhy);
        if (targets.Count == 0 && transientBlocked.Count > 0)
        {
            transientBlockedAll = true;
            transientBlockedWhy = transientWhy;
            return null;
        }
        return MaterializeInViewFarmCandidate(w, p, o, request, snap, targets);
    }

    // Materializes an in-view farm candidate from the build's snapshot and eligible targets: the seeder's plant, else the exact
    // tool / seed slot with its key and Selection over the nearest targets, or the hand harvest with no hoe in the bag.
    private static AICandidate MaterializeInViewFarmCandidate(World w, Entity p, AIObservation o, LifeSelection request, Snap snap, List<int2> targets)
    {
        if (targets == null || targets.Count == 0 || AILife.RequestSatisfied(request)) return null;
        if (request == null || string.IsNullOrEmpty(request.Mode) || request.Mode == "plant" && string.IsNullOrEmpty(request.Item)) return null;
        if (request.Mode == "plant" && request.Second != null && request.Second.StartsWith("seeder:", StringComparison.Ordinal)) return SeederCandidate(w, p, o, request, snap, targets);
        int source = -1; ContainedObjectsBuffer selected = default;
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
        {
            if (!AIInventory.Read(w, p, i, out var x) || x.objectID == ObjectID.None) continue;
            var info = PugDatabase.GetObjectInfo(x.objectID, x.variation); if (info == null) continue;
            bool usable = request.Mode == "plant" ? ItemFilter(request.Item, x.objectID, x.variation) && x.amount > 0 && SeedConfirmed(w, x.objectID, x.variation, out _) : request.Mode == "hoe" || request.Mode == "harvest" ? info.objectType == ObjectType.Hoe && !PlayerController.ItemIsBroken(x.objectData) : info.objectType == ObjectType.WaterCan && !PlayerController.ItemIsBroken(x.objectData);
            if (usable && (source < 0 || request.Mode == "plant" && x.amount > selected.amount)) { source = i; selected = x; }
        }
        if (source < 0 && request.Mode == "harvest") return AttackHarvestCandidate(w, p, o, request, snap, targets);
        if (source < 0) return null;
        var sources = new List<int>(); var sourceItems = new List<ContainedObjectsBuffer>();
        sources.Add(source); sourceItems.Add(selected);
        int seedCount = selected.amount;
        if (request.Mode == "plant")
            for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
                if (i != source && AIInventory.Read(w, p, i, out var x) && x.objectID == selected.objectID && x.variation == selected.variation && x.amount > 0)
                { sources.Add(i); sourceItems.Add(x); seedCount += x.amount; }
        int available = targets.Count;
        if (request.Mode == "plant") available = math.min(available, seedCount);
        if (request.Mode == "water") available = math.min(available, selected.amount / WaterPerUse);
        if (request.Mode == "fill") available = CanCapacity(w, selected.objectID) > selected.amount ? math.min(1, available) : 0;
        int requested = request.RequestedCount > 0 ? request.RequestedCount : math.min(6, available);
        int offered = math.min(6, math.min(requested, available)); if (offered <= 0) return null;
        var payload = new Selection { Mode = request.Mode, SourceSlot = source, Item = selected, Offered = offered, Requested = requested, Where = request.Where, UpperWhere = GoalWhere(request) };
        payload.SourceSlots.AddRange(sources); payload.SourceItems.AddRange(sourceItems);
        payload.Tiles.AddRange(Nearest(targets, o.pos, offered));
        foreach (var tile in payload.Tiles) payload.Before.Add(ReadTile(w, tile, snap.crops));
        payload.Key = $"farm:{request.Mode}:{selected.objectID}#v{selected.variation}:s{source}:a{selected.auxDataIndex}:v{selected.variationUpdateCount}:n{offered}:" + string.Join(";", payload.Tiles.ConvertAll(t => $"{t.x},{t.y}"));
        string baseNorm = $"farm:{request.Mode}:{selected.objectID}#v#:s#:a#:v#:n#:#,#";
        string srcNorm = "";
        for (int i = 0; i < sources.Count; i++)
        {
            payload.Key += $":src{sources[i]}={sourceItems[i].auxDataIndex},{sourceItems[i].amount},{sourceItems[i].variationUpdateCount}";
            srcNorm += ":src#=#,#,#";
        }
        payload.NormalizedKey = payload.Tiles.Count > 1 ? baseNorm : baseNorm + srcNorm;
        if (sources.Count > 0)
        {
            var lastSrc = sourceItems[sources.Count - 1];
            payload.WorkKey = FailureWorkKeyFact.AtTile(payload.NormalizedKey, lastSrc.amount, lastSrc.variationUpdateCount);
        }
        else if (payload.Tiles.Count > 0)
        {
            var lastTile = payload.Tiles[payload.Tiles.Count - 1];
            payload.WorkKey = FailureWorkKeyFact.AtTile(payload.NormalizedKey, lastTile.x, lastTile.y);
        }
        else
        {
            payload.WorkKey = FailureWorkKeyFact.Named(payload.Key, payload.NormalizedKey);
        }
        var binding = request.Copy(); binding.OfferedCount = offered;
        return new AICandidate { kind = "farm", key = payload.Key, actionMode = request.Mode, tiles = new List<int2>(payload.Tiles), tile = payload.Tiles[0], itemId = selected.objectID, itemVariation = selected.variation, itemCount = offered, progress = binding.MatchesGoal, farm = payload, life = binding };
    }

    // Structured empty-facts evaluator for FarmEndRule (read-only: does not mutate act-log state during Pick).
    internal static void ReadEmptyFactsForScript(
        World w, Entity p, float3 me, LifeSelection request, Snap snap,
        int eligibleCount, List<int2> held, string selectedPlantSeed,
        out string code, out string why, out string actKey, out int groundCutCount, out int rootLeftCount, out int notDoneCount, out List<int2> rootLeftTiles)
    {
        code = ""; why = ""; actKey = ""; groundCutCount = 0; rootLeftCount = 0; notDoneCount = 0;
        rootLeftTiles = new List<int2>();
        if (request == null || snap == null) return;
        var g = AIBrain.Goal;
        string upper = GoalWhere(request);

        var effReq = request.Copy();
        var bareInWhere = snap.bare.FindAll(t => InWhere(t, effReq.Where) && InWhere(t, upper));
        if (effReq.Mode == "plant" && string.IsNullOrEmpty(effReq.Item))
        {
            string resolved = ScriptPlantSeedFor(g, snap, bareInWhere, selectedPlantSeed);
            if (!string.IsNullOrEmpty(resolved)) effReq.Item = resolved;
        }

        var cutTiles = new List<(int x, int y, string ground)>();
        if (effReq.Mode == "plant")
        {
            var seed = AIFarmSeedGround.SeedOf(effReq.Item);
            if (seed != ObjectID.None)
                cutTiles = AIFarmSeedGround.Cut(w, p, seed, bareInWhere, out _);
        }
        groundCutCount = cutTiles.Count;

        if (effReq.Mode == "plant" || effReq.Mode == "water" || effReq.Mode == "hoe")
        {
            var covered = RangeRoots(w, p, me, effReq.Mode, effReq.Item, effReq.Where, upper, snap, out string noHand);
            var toCut = new List<int2>(); var rLeft = new List<(int2 t, string why)>();
            AIFarmRoots.SortReachable(w, p, me, snap?.crops, covered, noHand, toCut, rLeft);
            foreach (var x in rLeft) rootLeftTiles.Add(x.t);
            rootLeftCount = rootLeftTiles.Count;
        }

        // Deduplicated NotDoneCount via AIAreaVerdict.Of.
        var heldTuples = (held ?? new List<int2>()).ConvertAll(t => (t.x, t.y));
        var rootTuples = rootLeftTiles.ConvertAll(t => (t.x, t.y));
        var verdict = AIAreaVerdict.Of(AILife.ConfirmedWork(g), cutTiles, heldTuples, (x, y) => InWhere(new int2(x, y), effReq.Where) && InWhere(new int2(x, y), upper), rootTuples);
        notDoneCount = verdict.NotDone;

        // Itemless plant with empty plots available but no usable seed in bag or chest.
        if (effReq.Mode == "plant" && string.IsNullOrEmpty(effReq.Item) && eligibleCount > 0)
        {
            code = "noseed";
            why = "가방·상자에서 현재 빈 칸 바닥에 심을 수 있는 확인된 종자 없음";
            actKey = $"{effReq.Mode}||{effReq.Where}|noseed";
            return;
        }

        var read = new ExactRead { snap = snap, eligible = eligibleCount, held = held ?? new List<int2>() };
        if (EmptyFacts(w, p, me, effReq, read, out string eKey, out string eText, out _, recordAct: false))
        {
            actKey = eKey ?? "";
            why = eText ?? "";
            // Extract structured code from eKey: mode|item|where|remaining|code|h|u
            var parts = actKey.Split('|');
            if (parts.Length >= 5) code = parts[4];
            if (groundCutCount > 0 && string.IsNullOrEmpty(code)) code = "0";
            return;
        }

        // Fallback when EmptyStepAsked returned false (e.g. AreaJudge already Done/DoneHeld or mode == "").
        if (g.mode == "plant" && string.IsNullOrEmpty(effReq.Item))
        {
            code = "0";
            why = "가방·상자에서 심을 수 있는 확인된 종자 또는 빈 칸 없음";
            actKey = $"{effReq.Mode}||{effReq.Where}|0";
        }
    }

    // ------------------------------------------------------------------ reports

    // One line for the action-selection input (farm goal only).
    public static string PromptLine(World server, Entity player, AIObservation o)
    {
        if (AIBrain.Goal.kind != GoalKind.Farm) return "";
        return $"밭: {SnapText(Take(server, player, o.pos))}. 기지 {AIBase.BaseText}. 규칙: {Rule}.";
    }

    // Whether a default shared-field harvest step has anything ripe or ripening within WaitMaxSeconds when the whole field is visible.
    public static string CanHarvestNow(World server, Entity player, string mode, string where)
    {
        if (mode != "harvest") return null;
        string w = AILifeGoalForm.Text(where);
        if (w != null && w != "farm") return null;
        var s = Take(server, player, AIBody.Pos(server, player));
        int ripe = s.ripe.Count + (s.held.TryGetValue("harvest", out var hh) ? hh.Count : 0);
        int totalPlots = s.field.Count;
        int fieldInView = 0;
        for (int i = 0; i < totalPlots; i++)
            if (AIVision.CanSee(s.me, s.field[i])) fieldInView++;
        int plots = totalPlots > 0 ? totalPlots : s.plots;
        int inView = totalPlots > 0 ? fieldInView : s.inView;
        return AIFarmPlotOrder.HarvestAcceptRefusal(mode, where, plots, inView, ripe, s.nextRipe, s.growing.Count, s.dry.Count);
    }

    // Whether a farm goal with no selector makes sense now (the upper LLM's answer check, the report's can_do). The where rule of an
    // answer is AIFarmPlotBook.OutsideFarmRoom, checked by AIPlanner.CheckGoal before any selector passes.
    public static string CanFarm(World server, Entity player) => CanFarm(Take(server, player, AIBody.Pos(server, player)));
    public static string CanFarm(Snap s)
    {
        // 기지 설계 review-b11 꼭 2: with the farm plan, the goal is taken only when GoalDone would not end it at once — the same count
        // (a plan tile for me to till with its seed or to plant, or something ripe or dry in view, or the field out of view and not seen
        // yet: AIFarmPlotBook.PlanEnds)
        if (s.plan != null) return !AIFarmPlotBook.PlanEnds(s, FieldSeen(s)) ? null : $"밭 계획에서 지금 내가 할 칸이 없음(일굴 칸·심을 칸 없음, 계획 {s.planNow.Farm.Total}칸 중 일군 칸 {s.plan.Tilled})(farm 참고){(AIFarmPlotBook.PlanWait(s) is string unfit ? " — " + unfit : "")}";
        if (s.ripe.Count > 0 || s.dry.Count > 0 || s.SeedsAvail) return null;
        if (AIFarmRoots.ToCut(s).Count > 0) return null;   // a big root over a plot in view: the goal cuts it
        if (s.plots > 0 && !FieldSeen(s)) return null;   // part of the field is out of view and not checked: its state is not known
        return "씨앗이 없고(가방·내 상자) 거둘 것·물 줄 것도 없음(farm 참고)";
    }

    // ------------------------------------------------------------------ /ai farm (test)

    public static void Command(World server, Entity player, string[] parts)
    {
        string a = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        float3 me = AIBody.Pos(server, player);
        if (a == "잊기" || a == "forget")
        {
            if (!AIBody.TestCommandsOn)
            {
                AIPlayerSpikeMod.Log("chat command '/ai farm 잊기' refused: test-only commands are off");
                AIPlayerSpikeMod.Reply("'/ai farm 잊기'은(는) 시험용 명령이라 꺼져 있습니다.");
                return;
            }
            int n = AIFarmPlotBook.Clear(AIAgent.Cur.Name); S.growthLogged.Clear();
            AIPlayerSpikeMod.Reply($"밭 기억(공용) {n}칸을 지웠습니다");
            return;
        }
        var s = Take(server, player, me);
        var tr = new AITileReader(server);
        var lines = new List<string>();
        foreach (var t in s.field)
        {
            if (!AIVision.CanSee(me, t)) { lines.Add($"({t.x},{t.y}) 화면 밖"); continue; }
            bool wtr = IsWatered(tr, t);
            if (!s.crops.TryGetValue(t, out var c)) { lines.Add($"({t.x},{t.y}) 빈 칸{(wtr ? "(물 줌)" : "")}"); continue; }
            float left = SecondsLeft(c, wtr);
            lines.Add($"({t.x},{t.y}) {c.id} {(c.ripe ? "다 자람" : $"단계 {c.stage}/{c.stages} 단계시간 {c.stageTime:F0}s 타이머 {c.timer:F0}s {(wtr ? "물 줌" : "마름")}{(c.next != ObjectID.None ? $", 다음 {c.next} {c.later:F0}s" : "")}{(left >= 0 ? $" 다 자랄 때까지 약 {left:F0}s 남음" : "")}")}");
        }
        string txt = $"{AIAgent.Cur.Name} {SnapText(s)} · 기억한 물 칸 [{string.Join(" ", new List<int2>(S.water.Keys).ConvertAll(w => $"({w.x},{w.y})"))}] · {string.Join(" / ", lines)}";
        AIPlayerSpikeMod.Log("FARM: " + txt);
        AIPlayerSpikeMod.Reply(txt);
    }
}
