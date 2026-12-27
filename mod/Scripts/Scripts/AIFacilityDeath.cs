// AIFacilityDeath — who broke a base facility and what it held, read from its dead entity on the server (it stays some 40 ticks). Reads
// the world only.
//   FacilityDeathWatchSystem   every server tick, after the destroyed flag is set and before the loot drops: the dead facilities, then
//                              the dead bosses and what fell out of what (AIDeathWatch.cs)
//   Lately                     the facilities that died in the last KeepSec (FacilityDeath: the breaker's word, the chest's contents, the bags)
// A chest's contents are whole on the first tick alone (the drop empties it), and the bags have nothing of it yet; the player's mark is
// there from the first tick, an enemy's name comes a tick or more later and can go before the entity does: the first name read is kept.
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

[DisableAutoCreation]
[UpdateInGroup(typeof(Unity.NetCode.PredictedSimulationSystemGroup))]
[UpdateAfter(typeof(SetEntitiesDestroyedSystem))]
[UpdateBefore(typeof(DropLootSystem))]
public sealed partial class FacilityDeathWatchSystem : SystemBase
{
    EntityQuery _dead, _ground, _holders;

    protected override void OnCreate()
    {
        // EntityDestroyedCD is enableable: the query holds only entities with it on
        _dead = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<EntityDestroyedCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
        });
        _ground = GetEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>());
        _holders = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<PlayerGhost>() },
        });
    }

    protected override void OnUpdate()
    {
        NativeArray<Entity> dead = default;   // the dead, listed once for both
        if (!_dead.IsEmpty) dead = _dead.ToEntityArray(Allocator.Temp);
        AIFacilityDeath.Tick(World, dead);
        AIDeathWatch.Tick(World, dead, _ground, _holders);
    }
}

public static class AIFacilityDeath
{
    const int NameTicks = 10;     // a name not read yet is looked for this many ticks apart
    const float KeepSec = 10f;

    sealed class Death : FacilityDeath { public int Round, NameAt; public float At; }   // Round: the tick last seen · NameAt: the tick its name was last looked for

    static World _world;
    static bool _broken;   // an exception seen in this world: off until the world changes
    static int _round;
    static readonly Dictionary<Entity, Death> Dying = new Dictionary<Entity, Death>();   // the dead entity still there
    static readonly List<Death> Recent = new List<Death>();                              // by time

    /// <summary>AIPlayerSpikeMod.Update, hosted: the watch system put into this server world once.</summary>
    public static void Frame(World server)
    {
        if (_world == server) return;
        _world = server; _broken = false; _round = 0; Dying.Clear(); Recent.Clear();
        try
        {
            if (server.GetExistingSystemManaged<FacilityDeathWatchSystem>() != null) return;
            var watch = server.GetOrCreateSystemManaged<FacilityDeathWatchSystem>();
            var simulation = server.GetOrCreateSystemManaged<Unity.NetCode.PredictedSimulationSystemGroup>();
            simulation.AddSystemToUpdateList(watch);
            simulation.SortSystems();
        }
        catch (Exception e) { Break(e); }
    }
    static void Break(Exception e)
    {
        _broken = true; Dying.Clear(); Recent.Clear();
        AIPlayerSpikeMod.LogError("facility death: watch off for this world", e);
    }

    internal static void Tick(World server, NativeArray<Entity> dead)
    {
        if (_broken || server != _world) return;
        try { using (AIFrameProf.S("facility.death")) ReadDead(server, dead); }
        catch (Exception e) { Break(e); }
    }

    static void ReadDead(World server, NativeArray<Entity> dead)
    {
        if (dead.Length == 0) { if (Dying.Count > 0) Dying.Clear(); return; }
        var em = server.EntityManager;
        _round++;
        foreach (var e in dead)
        {
            if (Dying.TryGetValue(e, out var d))
            {
                d.Round = _round;
                if (d.Who == "" && _round - d.NameAt >= NameTicks) { d.NameAt = _round; d.Who = WhoOf(server, em, e); }
                continue;
            }
            var id = em.GetComponentData<ObjectDataCD>(e).objectID;
            var kind = AIFacilityBook.KindOf(server, id);
            if (kind == FacilityKind.None || AIBaseStockReader.IsCattle(em, e)) continue;
            int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
            d = new Death { X = t.x, Y = t.y, AtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Item = id.ToString(), Round = _round, NameAt = _round, At = Time.realtimeSinceStartup, Who = WhoOf(server, em, e), Items = kind == FacilityKind.Chest ? Contents(server, e) : null };
            var counted = new HashSet<string>(StringComparer.Ordinal) { d.Item };
            if (d.Items != null) counted.UnionWith(d.Items.Keys);
            AIFacilityBook.Bags(server, counted, out d.Host, d.Members);
            Dying[e] = d;
            Recent.RemoveAll(x => d.At - x.At > KeepSec);
            Recent.Add(d);
        }
        if (Dying.Count == 0) return;
        List<Entity> gone = null;
        foreach (var kv in Dying) if (kv.Value.Round != _round) (gone ?? (gone = new List<Entity>())).Add(kv.Key);
        if (gone != null) foreach (var e in gone) Dying.Remove(e);
    }

    // the breaker now: "host" · "host-blast" · "ai:<name>" · "enemy:<object>"; "" no one named (yet)
    static string WhoOf(World server, EntityManager em, Entity e)
    {
        if (em.HasComponent<KilledByPlayerCD>(e) && em.IsComponentEnabled<KilledByPlayerCD>(e))
        {
            var k = em.GetComponentData<KilledByPlayerCD>(e);
            if (k.playerEntity != Entity.Null && k.playerEntity == AIBody.HostEntity(server)) return k.killedByPlayerExplosion ? "host-blast" : AIFacilityLedger.ByHost;
            var ai = AIPlayerSpikeMod.AiAgentOf(k.playerEntity);
            if (ai != null) return "ai:" + ai.Name;
        }
        if (!em.HasComponent<LastAttackerCD>(e)) return "";
        var a = em.GetComponentData<LastAttackerCD>(e).Value;
        if (a == Entity.Null || !em.Exists(a) || em.HasComponent<PlayerGhost>(a) || !em.HasComponent<ObjectDataCD>(a)) return "";
        var id = em.GetComponentData<ObjectDataCD>(a).objectID;
        return id == ObjectID.None ? "" : "enemy:" + id;
    }
    static Dictionary<string, int> Contents(World server, Entity chest)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in AIBody.InventoryCounts(server, chest)) if (kv.Value > 0) d[kv.Key.ToString()] = kv.Value;
        return d;
    }

    /// <summary>The facilities that died in the last KeepSec, by time, each as it is known now.</summary>
    internal static List<FacilityDeath> Lately()
    {
        float now = Time.realtimeSinceStartup;
        var l = new List<FacilityDeath>();
        foreach (var d in Recent) if (now - d.At <= KeepSec) l.Add(d);
        return l;
    }
}
