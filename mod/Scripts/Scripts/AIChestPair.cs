// AIChestPair — a remembered chest's game entity, and one visible-chest list per pick.
// Visible(world, player, memory): the chest the member sees for that memory (same kind and tile; owned, when own: AIBase.Own),
// as VisibleKnownChest over AIBase.ChestsInView answered it. Inside a pick (Pick) it reads the pick's one list; outside, it
// reads the paired entity alone (ChestPairBook: paired once, checked at every ask, looked up again by one world scan at most
// once a frame). AIBase.ChestsInView itself hands out the pick's list while a pick of that world and member is open.
// A pick is read-only work over the chests (choosing moves or rows); nothing inside it moves items.
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIChestPair
{
    static readonly ChestPairBook<Entity> _book = new ChestPairBook<Entity>();
    static readonly ChestPickCache<AIBase.ChestView> _pick = new ChestPickCache<AIBase.ChestView>();
    static World _w; static float3 _me;   // the world the book's delegates read and the asking member's position (set before each Find)
    static readonly ChestPairBook<Entity>.Valid _valid = IsChest;
    static readonly ChestPairBook<Entity>.Scan _scan = ScanWorld;
    static readonly ChestPickCache<AIBase.ChestView>.KeyOf _keyOf = v => { var t = AIBody.TileOf(v.pos); return ((int)v.id, t.x, t.y); };
    static readonly ChestPickCache<AIBase.ChestView>.Owned _owned = v => AIBase.Own(v) != null;
    static World _bw; static Entity _bp;
    static readonly Func<List<AIBase.ChestView>> _build = () => AIBase.ScanChestsInView(_bw, _bp);
    static int _scanId = -1;

    static long Who(Entity player) => ((long)player.Index << 32) | (uint)player.Version;

    public struct PickScope : IDisposable
    {
        readonly bool _foreign, _on;
        internal PickScope(bool foreign) { _foreign = foreign; _on = true; }
        public void Dispose() { if (_on) _pick.Exit(_foreign); }
    }
    // opens a pick: every visible-chest ask of this world and member inside it reads one list
    public static PickScope Pick(World world, Entity player) => world == null ? default : new PickScope(_pick.Enter(world, Who(player)));

    // the open pick's list for this world and member (made at the first ask); null: no such pick
    internal static List<AIBase.ChestView> PickList(World world, Entity player)
    {
        if (!_pick.Serves(world, Who(player))) return null;
        _bw = world; _bp = player;
        return _pick.List(world, Who(player), _build);
    }

    public static AIBase.ChestView Visible(World world, Entity player, AIBase.ChestMem memory, bool own = true)
    {
        if (memory == null || world == null || !world.IsCreated) return null;
        _bw = world; _bp = player;
        if (_pick.TryVisible(world, Who(player), _build, _keyOf, _owned, (int)memory.id, memory.tile.x, memory.tile.y, own, out var inPick)) return inPick;
        _w = world; _me = AIBody.Pos(world, player);
        if (!_book.Find(world, UnityEngine.Time.frameCount, (int)memory.id, memory.tile.x, memory.tile.y, _valid, _scan, out var e)) return null;
        var me = _me;
        var v = AIBase.View(world, e, me);
        if (v == null || !AIVision.CanSee(me, v.pos.xz)) return null;
        if (own && AIBase.Own(v) == null) return null;
        return v;
    }

    // the entity is still a chest-type entity of that kind standing on that tile
    static bool IsChest(Entity e, int kind, int x, int y)
    {
        var em = _w.EntityManager;
        if (!em.Exists(e) || !em.HasComponent<InventoryAutoTransferEnabledCD>(e) || !em.HasComponent<ObjectDataCD>(e) || !em.HasComponent<LocalTransform>(e)) return false;
        if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) return false;
        if ((int)em.GetComponentData<ObjectDataCD>(e).objectID != kind) return false;
        var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
        return t.x == x && t.y == y;
    }
    // every usable chest-type entity of the world (the query of AIBase.ChestsInView; not destroyed), by kind and tile, with its
    // distance from the asking member (the book keeps the nearer of two on one kind and tile, as ChestsInView's nearest-first list)
    static void ScanWorld(ChestPairBook<Entity>.Put put)
    {
        if (_scanId < 0) _scanId = AIFrameProf.Id("chest.pairscan");
        using (new AIFrameProf.Scope(_scanId))
        {
            var em = _w.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                foreach (var e in ents)
                {
                    if (!em.HasComponent<ObjectDataCD>(e) || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasBuffer<CanCraftObjectsBuffer>(e)) continue;
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    float3 p = em.GetComponentData<LocalTransform>(e).Position; var t = AIBody.TileOf(p);
                    put((int)em.GetComponentData<ObjectDataCD>(e).objectID, t.x, t.y, e, math.distance(_me.xz, p.xz));
                }
            }
        }
    }
}
