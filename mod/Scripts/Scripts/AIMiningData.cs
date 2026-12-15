// Reads mining item stats (MiningIncrease, CooldownCD, ConsumesManaCD) from game data.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static class AIMiningData
{
    // The game's base mining damage of one hit; the only place that reads it from the game.
    public const int Bare = Constants.playerBaseMiningDamage;

    private static World _miningDataWorld;
    private static readonly Dictionary<ObjectID, int> _oreToolTierLevels = new Dictionary<ObjectID, int>();
    private static bool _oreToolTierReady;
    private static readonly Dictionary<(ObjectID id, int variation), (int bonus, float cooldown, bool consumesMana)> _miningDataCache
        = new Dictionary<(ObjectID, int), (int, float, bool)>();

    private static void ResetMiningCacheIfWorldChanged(World server)
    {
        if (ReferenceEquals(_miningDataWorld, server)) return;
        _miningDataWorld = server;
        _miningDataCache.Clear();
        _oreToolTierLevels.Clear();
        _oreToolTierReady = false;
    }

    public static void EnsureOreToolTierCatalog(World server)
    {
        if (server == null || !server.IsCreated) return;
        ResetMiningCacheIfWorldChanged(server);
        if (_oreToolTierReady) return;
        var em = server.EntityManager;
        BlobAssetReference<PugDatabase.PugDatabaseBank> bank;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
        {
            if (q.CalculateEntityCount() != 1) return;
            bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
        }
        if (!bank.IsCreated) return;

        // Resolve tool materials after the scan because tools may precede their ingredients.
        var oreByMat = new Dictionary<ObjectID, ObjectID>();
        var tools = new List<(ObjectID Material, int Level)>();
        ref var infos = ref bank.Value.objectInfos;
        for (int i = 0; i < infos.Length; i++)
        {
            ref var info = ref infos[i];
            if (info.variation != 0) continue;
            ref var recipe = ref info.requiredObjectsToCraft;
            if (info.tileType == PugTilemap.TileType.ore) oreByMat[info.objectID] = info.objectID;
            else if (recipe.Length == 1)
            {
                var material = recipe[0].objectID;
                if (PugDatabase.GetObjectInfo(material)?.tileType == PugTilemap.TileType.ore)
                    oreByMat[info.objectID] = material;
            }
            if (recipe.Length == 0 || !AIHandCapabilities.IsMiningTool(info.objectType.ToString())) continue;
            var prefab = PugDatabase.GetPrimaryPrefabEntity(info.objectID, bank, 0);
            AIGameData.LevelEntity(em, prefab, 0, out int lv);
            if (lv <= 0) continue;
            for (int r = 0; r < recipe.Length; r++) tools.Add((recipe[r].objectID, lv));
        }
        foreach (var tool in tools)
            if (oreByMat.TryGetValue(tool.Material, out var ore)
                && (!_oreToolTierLevels.TryGetValue(ore, out int old) || tool.Level < old))
                _oreToolTierLevels[ore] = tool.Level;
        _oreToolTierReady = _oreToolTierLevels.Count > 0;
    }

    public static int TryGetCachedOreToolTierLevel(World server, ObjectID oreId)
    {
        if (server == null || !ReferenceEquals(_miningDataWorld, server) || !_oreToolTierReady) return 0;
        return _oreToolTierLevels.TryGetValue(oreId, out int lv) ? lv : 0;
    }

    public static int BestOwnedMiningToolLevel(World server, Entity player)
    {
        if (server == null || !server.IsCreated) return 0;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int best = 0;
        for (int i = 0; i < buf.Length; i++)
        {
            var it = buf[i];
            if (it.objectID == ObjectID.None || PlayerController.ItemIsBroken(it.objectData) || AIShare.SortCarried(buf, it.objectID)) continue;
            var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
            if (info == null || !AIHandCapabilities.Mines(info.objectType.ToString(), it.objectID.ToString())) continue;
            var prefab = AIInventory.Prefab(server, it);
            AIGameData.LevelEntity(em, prefab, it.variation, out int level);
            best = Math.Max(best, level);
        }
        return best;
    }

    // Reads game data for (id, variation). Returns true only when the prefab was actually resolved and read;
    // transient missing prefabs or exceptions are never cached.
    public static bool ItemMiningData(World server, ObjectID id, int variation, out int bonus, out float cooldown, out bool consumesMana)
    {
        bonus = 0;
        cooldown = AIHandCapabilities.DefaultPickCooldownSec;
        consumesMana = false;
        if (server == null || !server.IsCreated || id == ObjectID.None) return false;
        ResetMiningCacheIfWorldChanged(server);
        var key = (id, variation);
        if (_miningDataCache.TryGetValue(key, out var cached))
        {
            bonus = cached.bonus;
            cooldown = cached.cooldown;
            consumesMana = cached.consumesMana;
            return true;
        }
        try
        {
            var em = server.EntityManager;
            var prefab = AIInventory.Prefab(server, new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, variation = variation, amount = 1 } });
            if (prefab == Entity.Null || !em.Exists(prefab)) return false;
            var lv = AIGameData.LevelEntity(em, prefab, variation, out _);
            bool hasLv = lv != Entity.Null && em.Exists(lv);

            bool hasCd = false;
            if (hasLv && em.HasComponent<CooldownCD>(lv))
            {
                float cd = em.GetComponentData<CooldownCD>(lv).cooldown;
                if (!float.IsNaN(cd) && !float.IsInfinity(cd) && cd > 0.05f) { cooldown = cd; hasCd = true; }
            }
            if (!hasCd && em.HasComponent<CooldownCD>(prefab))
            {
                float cd = em.GetComponentData<CooldownCD>(prefab).cooldown;
                if (!float.IsNaN(cd) && !float.IsInfinity(cd) && cd > 0.05f) cooldown = cd;
            }

            if ((hasLv && em.HasComponent<ConsumesManaCD>(lv) && em.GetComponentData<ConsumesManaCD>(lv).manaCost > 0)
                || (em.HasComponent<ConsumesManaCD>(prefab) && em.GetComponentData<ConsumesManaCD>(prefab).manaCost > 0))
                consumesMana = true;

            if (hasLv && em.HasBuffer<GivesConditionsWhenEquippedBuffer>(lv))
                bonus = SumMiningIncrease(em.GetBuffer<GivesConditionsWhenEquippedBuffer>(lv, true));
            if (bonus <= 0 && em.HasBuffer<GivesConditionsWhenEquippedBuffer>(prefab))
                bonus = SumMiningIncrease(em.GetBuffer<GivesConditionsWhenEquippedBuffer>(prefab, true));

            _miningDataCache[key] = (bonus, cooldown, consumesMana);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int SumMiningIncrease(DynamicBuffer<GivesConditionsWhenEquippedBuffer> b)
    {
        int sum = 0;
        for (int i = 0; i < b.Length; i++)
            if (b[i].equipmentCondition.id == ConditionID.MiningIncrease) sum += b[i].equipmentCondition.value;
        return sum;
    }

    public static bool? TryCheckMiningWeapon(string objectId)
    {
        if (string.IsNullOrEmpty(objectId)) return false;
        World world = null;
        try { world = Manager.ecs != null ? Manager.ecs.ServerWorld : null; } catch { }
        if (world == null || !world.IsCreated) world = _miningDataWorld != null && _miningDataWorld.IsCreated ? _miningDataWorld : null;
        if (world == null || !world.IsCreated) return null;
        if (!Enum.TryParse(objectId, out ObjectID id) || id == ObjectID.None) return null;
        ObjectInfo info = null;
        try { info = PugDatabase.GetObjectInfo(id, 0); } catch { return null; }
        if (info == null) return null;
        string type = info.objectType.ToString();
        if (type != "BeamWeapon") return false;
        if (!ItemMiningData(world, id, 0, out int bonus, out _, out bool consumesMana)) return null;
        return AIHandCapabilities.IsMiningWeaponData(type, bonus, consumesMana);
    }

    // True when the game data types this item as a mining tool (pick, sledge, drill) or a mining beam weapon.
    public static bool IsMiningItem(ObjectID id)
    {
        if (id == ObjectID.None) return false;
        ObjectInfo info = null;
        try { info = PugDatabase.GetObjectInfo(id, 0); } catch { return false; }
        return info != null && AIHandCapabilities.Mines(info.objectType.ToString(), id.ToString());
    }

    public static int? DataMiningBonus(World server, ObjectID id, int variation)
    {
        if (server == null || !server.IsCreated || id == ObjectID.None) return null;
        ObjectInfo info = null;
        try { info = PugDatabase.GetObjectInfo(id, variation); } catch { return null; }
        if (info == null || !AIHandCapabilities.Mines(info.objectType.ToString(), id.ToString())) return null;
        return ItemMiningData(server, id, variation, out int bonus, out _, out _) && bonus > 0 ? bonus : (int?)null;
    }
}
