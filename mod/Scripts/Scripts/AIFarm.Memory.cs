// AIFarm.Memory — game-side farm failure memory bridge over AIWayMemory and per-member current-revision retry tracking.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIFarm
{
    sealed class MemBox
    {
        public int TriedRev = int.MinValue;
        public int AttemptSeq;
        public readonly HashSet<(string act, int2 tile)> TriedFailed = new HashSet<(string act, int2 tile)>();
        public readonly Dictionary<(string act, int2 tile), HashSet<int2>> TriedAccessBlocks = new Dictionary<(string act, int2 tile), HashSet<int2>>();
        public readonly Dictionary<(string act, int2 tile), HashSet<int2>> FailBlockMap = new Dictionary<(string act, int2 tile), HashSet<int2>>();
        public readonly FarmGroundGate GroundGate = new FarmGroundGate();
        public readonly HashSet<int2> HoeWalked = new HashSet<int2>();
        public readonly HashSet<int2> HoeNoRoute = new HashSet<int2>();
        public string HoeActiveKey = "", HoeFailWhy = "", LastGoWhy = "";
        public int2 HoeActiveTile;
        public bool HoeWalking;
        public string ScriptPlantSeed = "";
        public void Sync(int rev)
        {
            if (TriedRev != rev)
            {
                TriedRev = rev;
                AttemptSeq = 0;
                TriedFailed.Clear();
                TriedAccessBlocks.Clear();
                FailBlockMap.Clear();
                GroundGate.Clear();
                HoeWalked.Clear();
                HoeNoRoute.Clear();
                HoeActiveKey = "";
                HoeActiveTile = default;
                HoeFailWhy = "";
                LastGoWhy = "";
                HoeWalking = false;
                ScriptPlantSeed = "";
            }
        }
    }
    static readonly ConditionalWeakTable<AIAgent, MemBox> _memBoxes = new ConditionalWeakTable<AIAgent, MemBox>();
    static MemBox MemBoxOf() => AIAgent.Cur == null ? null : _memBoxes.GetValue(AIAgent.Cur, _ => new MemBox());

    internal static void BumpFarmAttempt()
    {
        var box = MemBoxOf();
        if (box == null) return;
        box.Sync(AIGoals.GoalRevision);
        box.AttemptSeq++;
    }

    static void ClearFarmMemory()
    {
        if (AIAgent.Cur != null && _memBoxes.TryGetValue(AIAgent.Cur, out var box))
        {
            box.TriedRev = int.MinValue;
            box.AttemptSeq = 0;
            box.TriedFailed.Clear();
            box.TriedAccessBlocks.Clear();
            box.FailBlockMap.Clear();
            box.GroundGate.Clear();
            box.HoeWalked.Clear();
            box.HoeNoRoute.Clear();
            box.HoeActiveKey = "";
            box.HoeActiveTile = default;
            box.HoeFailWhy = "";
            box.HoeWalking = false;
            box.ScriptPlantSeed = "";
        }
    }

    internal static bool IsDesignatedFarm(LifeSelection request, string upperWhere)
        => AIWayMemory.HasFarmCoordWhere(request?.Where) || AIWayMemory.HasFarmCoordWhere(upperWhere);

    internal static int GroundAtNow((int x, int y) body, bool bodyKnown, int x, int y, float2? halfExtents = null)
    {
        if (!bodyKnown) return -1;
        try
        {
            var m = AIAgent.InScope;
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            var player = m != null ? AIPlayerSpikeMod.ServerPlayerOf(m) : Entity.Null;
            if (server == null || !server.IsCreated || player == Entity.Null || !server.EntityManager.Exists(player)) return -1;
            float3 me = AIBody.Pos(server, player);
            var t = new int2(x, y);
            if (halfExtents.HasValue ? !AIVision.CanSee(me, t, halfExtents.Value) : !AIVision.CanSee(me, t)) return -1;
            var tr = new AITileReader(server);
            if (!tr.Ok || !tr.Loaded(new int2(x, y), out bool bare) || bare) return -1;
            var layers = new List<TileCD>(8);
            tr.Read(t, out _, layers);
            int dug = -1, ground = -1;
            foreach (var l in layers)
            {
                if (dug < 0 && (l.tileType == TileType.dugUpGround || l.tileType == TileType.wateredGround)) dug = l.tileset;
                else if (ground < 0 && l.tileType == TileType.ground) ground = l.tileset;
            }
            return dug >= 0 ? dug : ground;
        }
        catch { return -1; }
    }

    internal static byte TileStateNow((int x, int y) body, bool bodyKnown, int x, int y)
    {
        if (!bodyKnown) return 255;
        try
        {
            var m = AIAgent.InScope;
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            var player = m != null ? AIPlayerSpikeMod.ServerPlayerOf(m) : Entity.Null;
            if (server == null || !server.IsCreated || player == Entity.Null || !server.EntityManager.Exists(player)) return 255;
            float3 me = AIBody.Pos(server, player);
            var t = new int2(x, y);
            if (!AIVision.CanSee(me, t)) return 255;
            var tr = new AITileReader(server);
            if (!tr.Ok || !tr.Loaded(new int2(x, y), out bool bare) || bare) return 255;
            tr.Read(t, out var c);
            var crops = CropsInView(server, me);
            bool hasCrop = crops.TryGetValue(t, out var crop);
            byte bits = 0;
            if (c.HasDug) bits |= 1;
            if (c.HasWatered) bits |= 2;
            if (hasCrop) bits |= 4;
            if (hasCrop && crop.ripe) bits |= 8;
            if (c.HasRoot) bits |= 16;
            return bits;
        }
        catch { return 255; }
    }

    public static void NoteFarmFail(string act, int2 t, WayReason reason, string words, string cause = null, bool accessFail = false, IEnumerable<(int x, int y)> blocking = null)
    {
        var box = MemBoxOf();
        if (box != null)
        {
            box.Sync(AIGoals.GoalRevision);
            var key = (act ?? "", t);
            box.TriedFailed.Add(key);
            if (accessFail || reason == WayReason.NoStand)
            {
                if (!box.TriedAccessBlocks.TryGetValue(key, out var accessSet))
                    box.TriedAccessBlocks[key] = accessSet = new HashSet<int2>();
                if (blocking != null)
                    foreach (var b in blocking) accessSet.Add(new int2(b.x, b.y));
            }
            if (blocking != null)
            {
                if (!box.FailBlockMap.TryGetValue(key, out var bset))
                {
                    if (box.FailBlockMap.Count >= 32) box.FailBlockMap.Clear();
                    box.FailBlockMap[key] = bset = new HashSet<int2>();
                }
                foreach (var b in blocking) bset.Add(new int2(b.x, b.y));
            }
        }
        var mem = AIWayLayer.Memory.Of();
        if (mem == null) return;
        var me = AIWayLayer.Memory.NowHere();
        string blocks = !string.IsNullOrEmpty(cause) ? cause : WayNotes.Say(reason);
        WayFail r;
        if (reason == WayReason.NoStand)
        {
            var ev = WayRing.Of(me, new[] { (t.x, t.y) }, 1, false);
            r = mem.NoteFarmTile(me, t.x, t.y, WayReason.NoStand, act, 255, blocks, words, ev, accessFail: true, blocking: blocking);
            AIWayLayer.Memory.SaveNow();
        }
        else
        {
            byte ts = me.TileState(t.x, t.y);
            r = mem.NoteFarmTile(me, t.x, t.y, reason, act, ts, blocks, words, accessFail: accessFail, blocking: blocking);
        }
        float secs = r != null ? mem.Cap(r) : 0f;
        AIPlayerSpikeMod.Log($"FARM: {act} ({t.x},{t.y}) noted {reason} ({(float.IsPositiveInfinity(secs) ? "evidence" : secs.ToString("F0") + "s")}, #{r?.Count ?? 1}): {words}");
    }

    // Selectively releases stand/navigation access holds and designated retry blocks linked to the cut root tile (keeps harm/no_hand/ground-mismatch and unrelated holds intact).
    internal static void ReleaseAccessHoldsAfterRootCut(int2 rootTile)
    {
        var box = MemBoxOf();
        if (box != null)
        {
            box.Sync(AIGoals.GoalRevision);
            if (box.FailBlockMap.Count > 0)
            {
                var emptyKeys = new List<(string act, int2 tile)>();
                foreach (var kv in box.FailBlockMap)
                {
                    kv.Value.Remove(rootTile);
                    if (kv.Value.Count == 0) emptyKeys.Add(kv.Key);
                }
                foreach (var k in emptyKeys) box.FailBlockMap.Remove(k);
            }
        }
        var mem = AIWayLayer.Memory.Of();
        int released = 0;
        if (mem != null)
        {
            var me = AIWayLayer.Memory.NowHere();
            released = mem.ReleaseFarmAccessHoldsForRoot(me, rootTile.x, rootTile.y, "root_cut");
            if (released > 0 && mem.Dirty) AIWayLayer.Memory.SaveNow();
        }
        int triedCleared = 0;
        if (box != null && box.TriedAccessBlocks.Count > 0)
        {
            var drop = new List<(string act, int2 tile)>();
            foreach (var kv in box.TriedAccessBlocks)
            {
                int dist = Math.Max(Math.Abs(kv.Key.tile.x - rootTile.x), Math.Abs(kv.Key.tile.y - rootTile.y));
                if (dist <= 1 || kv.Value.Contains(rootTile)) drop.Add(kv.Key);
            }
            foreach (var entry in drop)
            {
                box.TriedAccessBlocks.Remove(entry);
                if (box.TriedFailed.Remove(entry)) triedCleared++;
            }
        }
        if (released > 0 || triedCleared > 0)
            AIPlayerSpikeMod.Log($"FARM: root ({rootTile.x},{rootTile.y}) cut — released {released} access hold(s), cleared {triedCleared} designated retry block(s)");
    }

    // Collects visible, non-protected, non-crop big roots blocking stand tiles of in-view farm targets or recorded in FarmSkill WalkFail blocking tiles (zero path searches).
    internal static void CollectObstacleRoots(World server, Entity player, float3 me, string mode, string item, string where, string upper, Snap snap, HashSet<int2> outRoots, out string noHand)
    {
        noHand = null;
        if (outRoots == null) return;
        var tr = new AITileReader(server);
        if (!tr.Ok) return;
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        var shut = AIEdge.ShutDoorsNear(server, AIBody.TileOf(me), 30);
        var crops = snap?.crops;
        bool HasCrop(int2 p) => crops != null && crops.ContainsKey(p);
        bool HasDirectStand(int2 target, bool hit)
        {
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (!AIFarmApproach.StandOk(dx, dy, hit)) continue;
                    var n = target + new int2(dx, dy);
                    if (!AIEdge.StandOk(tr, n, blocked, shut) || !(AIVision.CanSee(me, n) || AITravel.Known(n))) continue;
                    if (IsPlot(n) && (dx != 0 && dy != 0)) continue;
                    return true;
                }
            return false;
        }
        void TryAddRoot(int2 rt)
        {
            if (!AIVision.CanSee(me, rt)) return;
            if (!RootSkill.IsRoot(tr, rt) || AIEdge.IsProtectedRoot(rt) || HasCrop(rt)) return;
            outRoots.Add(rt);
        }
        void CheckStandBlocked(int2 target, bool hit)
        {
            if (!AIVision.CanSee(me, target)) return;
            if (HasDirectStand(target, hit)) return;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (AIFarmApproach.StandOk(dx, dy, hit)) TryAddRoot(target + new int2(dx, dy));
        }
        bool MatchWhere(int2 p) => InWhere(p, where) && InWhere(p, upper);
        bool WaterAllowsGround = string.IsNullOrEmpty(item) || item == "all" || item == "ground";
        bool MatchHarvest(int2 p, out bool isRootCrop)
        {
            isRootCrop = false;
            if (!MatchWhere(p) || crops == null || !crops.TryGetValue(p, out var c) || !c.ripe) return false;
            if (!string.IsNullOrEmpty(mode) && !CropItem(server, item, c)) return false;
            isRootCrop = c.root;
            return true;
        }
        bool MatchWater(int2 p)
        {
            if (!MatchWhere(p)) return false;
            if (string.IsNullOrEmpty(mode)) return true;
            if (crops != null && crops.TryGetValue(p, out var wc))
                return item != "ground" && CropItem(server, item, wc);
            return WaterAllowsGround;
        }

        if (string.IsNullOrEmpty(mode) || mode == "harvest")
        {
            if (snap != null)
            {
                foreach (var t in snap.ripe)
                    if (MatchHarvest(t, out bool isRootCrop)) CheckStandBlocked(t, isRootCrop);
                if (snap.held.TryGetValue("harvest", out var hh))
                    foreach (var t in hh)
                        if (MatchHarvest(t, out bool isRootCrop)) CheckStandBlocked(t, isRootCrop);
            }
            if (mode == "harvest" && AIWayMemory.HasFarmCoordWhere(where))
                foreach (var t in AreaTiles(where))
                    if (MatchHarvest(t, out bool isRootCrop)) CheckStandBlocked(t, isRootCrop);
        }
        if (string.IsNullOrEmpty(mode) || mode == "plant")
        {
            if (snap != null)
            {
                var emptyList = mode == "plant" && !string.IsNullOrEmpty(item) && item != "all" && snap.emptyAll != null ? snap.emptyAll : snap.empty;
                foreach (var t in emptyList) if (MatchWhere(t)) CheckStandBlocked(t, false);
                if (snap.held.TryGetValue("plant", out var hp))
                    foreach (var t in hp) if (MatchWhere(t)) CheckStandBlocked(t, false);
            }
        }
        if (string.IsNullOrEmpty(mode) || mode == "water")
        {
            if (snap != null)
            {
                foreach (var t in snap.dry) if (MatchWater(t)) CheckStandBlocked(t, false);
                if (snap.held.TryGetValue("water", out var hw))
                    foreach (var t in hw) if (MatchWater(t)) CheckStandBlocked(t, false);
                if (WaterAllowsGround)
                    foreach (var t in snap.bare)
                        if (MatchWhere(t) && !IsWatered(tr, t)) CheckStandBlocked(t, false);
            }
        }
        if (mode == "hoe")
        {
            if (snap != null && snap.held.TryGetValue("hoe", out var hhoe))
                foreach (var t in hhoe) if (MatchWhere(t)) CheckStandBlocked(t, false);
            if (AIWayMemory.HasFarmCoordWhere(where))
                foreach (var t in AreaTiles(where)) if (MatchWhere(t) && !IsPlot(t)) CheckStandBlocked(t, false);
        }

        var box = MemBoxOf();
        if (box != null && box.FailBlockMap.Count > 0)
        {
            box.Sync(AIGoals.GoalRevision);
            var deadKeys = new List<(string act, int2 tile)>();
            foreach (var kv in box.FailBlockMap)
            {
                var gone = new List<int2>();
                foreach (var rt in kv.Value)
                {
                    if (!AIVision.CanSee(me, rt)) continue;
                    if (!RootSkill.IsRoot(tr, rt)) { gone.Add(rt); continue; }
                    bool actMatch = string.IsNullOrEmpty(mode) || kv.Key.act == mode;
                    if (!actMatch || !MatchWhere(kv.Key.tile)) continue;
                    if (mode == "harvest" && !MatchHarvest(kv.Key.tile, out _)) continue;
                    if (mode == "water" && !MatchWater(kv.Key.tile)) continue;
                    if (!AIEdge.IsProtectedRoot(rt) && !HasCrop(rt)) outRoots.Add(rt);
                }
                foreach (var g in gone) kv.Value.Remove(g);
                if (kv.Value.Count == 0) deadKeys.Add(kv.Key);
            }
            foreach (var dk in deadKeys) box.FailBlockMap.Remove(dk);
        }

        if (outRoots.Count > 0) noHand = snap != null && snap.roots.Count > 0 ? snap.rootNoHand : AIFarmRoots.NoHand(server, player);
    }

    internal static bool HasCuttableObstacleRoots(World server, Entity player, float3 me, string mode, string item, string where, string upper, Snap snap)
    {
        var roots = new HashSet<int2>();
        CollectObstacleRoots(server, player, me, mode, item, where, upper, snap, roots, out string noHand);
        if (roots.Count == 0 || noHand != null) return false;
        var cut = new List<int2>();
        AIFarmRoots.Sort(roots, noHand, cut, null);
        if (cut.Count == 0) return false;
        return AIFarmRoots.ResolveOuterCuttable(server, player, me, new AITileReader(server), snap?.crops, cut, noHand).Count > 0;
    }

    public static float FarmFailSeconds(string act, int2 t)
    {
        var mem = AIWayLayer.Memory.Of();
        return mem == null ? 0f : mem.FarmTileCap(act, t.x, t.y, AIWayLayer.Memory.NowHere());
    }

    static void NoteAreaGroundMismatch(World server, Entity player, string itemKey, List<int2> empty)
    {
        var seed = AIFarmSeedGround.SeedOf(itemKey);
        if (seed == ObjectID.None || empty == null || empty.Count == 0) return;
        var cut = AIFarmSeedGround.Cut(server, player, seed, empty, out var grounds);
        if (cut.Count == 0) return;
        NoteGroundMismatch(seed, cut, grounds);
    }

    static void NoteEmptyGroundMismatch(World server, Entity player, string itemKey, List<int2> empty, string key)
    {
        var seed = AIFarmSeedGround.SeedOf(itemKey);
        if (seed == ObjectID.None || empty == null || empty.Count == 0) return;
        var cut = AIFarmSeedGround.Cut(server, player, seed, empty, out var grounds);
        if (cut.Count == 0) return;
        NoteGroundMismatch(seed, cut, grounds);
    }

    static void NoteGroundMismatch(ObjectID seed, List<(int x, int y, string ground)> cut, List<string> seedGrounds)
    {
        var mem = AIWayLayer.Memory.Of();
        if (mem == null || seed == ObjectID.None || cut == null || cut.Count == 0) return;
        var box = MemBoxOf();
        int rev = AIGoals.GoalRevision;
        if (box != null) box.Sync(rev);
        var me = AIWayLayer.Memory.NowHere();
        string seedName = seed.ToString();
        string sg = seedGrounds != null ? string.Join(", ", seedGrounds) : "";
        bool any = false;
        foreach (var c in cut)
        {
            if (box != null && !box.GroundGate.TryMark(rev, box.AttemptSeq, $"{seedName}:{c.x},{c.y}")) continue;
            int groundId = Enum.TryParse(c.ground, out Tileset ts) ? (int)ts : me.GroundAt(c.x, c.y);
            mem.NoteFarmGroundMismatch(me, c.x, c.y, seedName, (int)seed, groundId, c.ground, sg);
            any = true;
        }
        if (any) AIWayLayer.Memory.SaveNow();
    }

    static void RefreshPersistentFarmInView()
    {
        var mem = AIWayLayer.Memory.Of();
        if (mem == null) return;
        int verBefore = mem.Ver;
        mem.LiveWhere(r => r.Reason == WayReason.GroundMismatch || r.Reason == WayReason.NoStand, AIWayLayer.Memory.NowHere());
        if (mem.Ver != verBefore || mem.Dirty) AIWayLayer.Memory.SaveNow();
    }

    static bool IsFarmHeld(string act, int2 t, bool designated = false)
    {
        var mem = AIWayLayer.Memory.Of();
        if (designated)
        {
            if (mem != null) mem.AskFarmTile(WayChooser.Named, t.x, t.y, act, AIWayLayer.Memory.NowHere());
            if (AIAgent.Cur == null || !_memBoxes.TryGetValue(AIAgent.Cur, out var box)) return false;
            box.Sync(AIGoals.GoalRevision);
            return box.TriedFailed.Contains((act ?? "", t));
        }
        return mem != null && mem.FarmTileHeld(act, t.x, t.y, AIWayLayer.Memory.NowHere());
    }

    static List<int2> FilterFarmTiles(List<int2> tiles, string act, bool designated)
    {
        var gone = new List<int2>();
        if (tiles == null) return gone;
        for (int i = tiles.Count - 1; i >= 0; i--)
            if (IsFarmHeld(act, tiles[i], designated)) { gone.Insert(0, tiles[i]); tiles.RemoveAt(i); }
        return gone;
    }

    static string FarmHeldText(string act, IEnumerable<int2> tiles)
    {
        var mem = AIWayLayer.Memory.Of();
        if (mem == null || tiles == null) return "";
        var list = new List<(int x, int y)>();
        foreach (var t in tiles) list.Add((t.x, t.y));
        return mem.FarmHeldText(act, list, AIWayLayer.Memory.NowHere());
    }

    static List<int2> RangeRoots(World w, Entity p, float3 me, string mode, string item, string where, string upper, Snap snap, out string noHand)
    {
        var res = new List<int2>();
        noHand = null;
        if (mode == "plant" || mode == "water")
        {
            if (snap == null || snap.roots.Count == 0) return res;
            var tr = mode == "water" ? new AITileReader(w) : null;
            foreach (var t in snap.roots)
            {
                if (!InWhere(t, where) || !InWhere(t, upper)) continue;
                bool watered = tr != null && IsWatered(tr, t);
                if (AIFarmRootRule.RangeCovers(mode, item, true, true, true, true, false, watered, false, false, true))
                    res.Add(t);
            }
        }
        else if (mode == "hoe")
        {
            var area = AreaTiles(where);
            if (area.Count == 0 && !string.IsNullOrEmpty(upper)) area = AreaTiles(upper);
            if (area.Count == 0) return res;
            var tr = new AITileReader(w);
            var blocked = AIObjects.BlockedInView(w, p, out _);
            var layers = new List<TileCD>(8);
            foreach (var t in area)
            {
                if (!InWhere(t, where) || !InWhere(t, upper) || !AIVision.CanSee(me, t)) continue;
                if (IsPlot(t) || blocked.Contains(t)) continue;
                layers.Clear();
                tr.Read(t, out var c, layers);
                if (c.HasDug || !c.HasRoot) continue;
                bool groundHoeable = false;
                foreach (var l in layers)
                    if (l.tileType == TileType.ground) { groundHoeable = Hoeable(w, p, l.tileset); break; }
                if (AIFarmRootRule.RangeCovers(mode, item, true, true, false, false, false, false, false, groundHoeable, HasStand(tr, t)))
                    res.Add(t);
            }
        }
        if (res.Count > 0) noHand = snap != null && snap.roots.Count > 0 ? snap.rootNoHand : AIFarmRoots.NoHand(w, p);
        return res;
    }

    static string RangeRootBlockedNote(World w, Entity p, float3 me, LifeSelection request, string upper, Snap snap)
    {
        var covered = RangeRoots(w, p, me, request.Mode, request.Item, request.Where, upper, snap, out string noHand);
        if (covered.Count == 0) return "";
        var toCut = new List<int2>(); var left = new List<(int2 t, string why)>();
        AIFarmRoots.SortReachable(w, p, me, snap?.crops, covered, noHand, toCut, left);
        return toCut.Count == 0 && left.Count > 0 ? FarmRootWords.RangeBlocked(left) : "";
    }

    static void NoteGoFail(string why)
    {
        var box = MemBoxOf();
        if (box != null) box.LastGoWhy = why ?? "";
    }

    static bool DesignatedHoeEmpty(LifeSelection request, out string failWhy)
    {
        failWhy = "";
        string upper = GoalWhere(request);
        if (request == null || request.Mode != "hoe" || !IsDesignatedFarm(request, upper)) return false;
        var box = MemBoxOf();
        if (box == null) return false;
        box.Sync(AIGoals.GoalRevision);
        if (box.HoeWalking || string.IsNullOrEmpty(box.HoeFailWhy)) return false;
        failWhy = box.HoeFailWhy;
        return true;
    }

    // Read-only unseen designated hoe tiles for the farm script (does not mutate HoeActiveKey/HoeWalked during Load).
    internal static List<int2> DesignatedHoeUnseenForScript(float3 me, string curKey, LifeSelection request, out bool alreadyWalking)
    {
        alreadyWalking = false;
        var res = new List<int2>();
        string upper = GoalWhere(request);
        if (request == null || request.Mode != "hoe" || !IsDesignatedFarm(request, upper)) return res;
        var box = MemBoxOf();
        if (box != null) box.Sync(AIGoals.GoalRevision);
        if (box != null && !string.IsNullOrEmpty(curKey) && box.HoeActiveKey == curKey)
        {
            alreadyWalking = true;
            return res;
        }
        var area = AreaTiles(request.Where);
        if (area.Count == 0 && !string.IsNullOrEmpty(upper)) area = AreaTiles(upper);
        foreach (var t in area)
        {
            if (!InWhere(t, request.Where) || !InWhere(t, upper) || AIVision.CanSee(me, t)) continue;
            if (box != null && (box.HoeWalked.Contains(t) || box.HoeNoRoute.Contains(t))) continue;
            res.Add(t);
        }
        res.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
        return res;
    }

    internal static void NoteHoeTileNoRoute(int2 tile, string why)
    {
        var box = MemBoxOf();
        if (box == null) return;
        box.Sync(AIGoals.GoalRevision);
        box.HoeNoRoute.Add(tile);
        if (!string.IsNullOrEmpty(why) && string.IsNullOrEmpty(box.HoeFailWhy))
            box.HoeFailWhy = $"({tile.x},{tile.y}) {why}";
    }

    internal static void SetScriptPlantSeed(string seed)
    {
        var box = MemBoxOf();
        if (box == null) return;
        box.Sync(AIGoals.GoalRevision);
        if (!string.IsNullOrEmpty(seed)) box.ScriptPlantSeed = seed;
    }

    internal static string ScriptPlantSeedFor(AIGoal g, Snap snap, IList<int2> area = null, string fallbackSeed = null)
    {
        if (!AIBrain.FarmScriptInCharge) return "";
        var box = MemBoxOf();
        if (box != null)
        {
            box.Sync(AIGoals.GoalRevision);
            if (!string.IsNullOrEmpty(box.ScriptPlantSeed)) return box.ScriptPlantSeed;
        }
        if (snap?.plan != null && area != null)
        {
            for (int i = 0; i < area.Count; i++)
            {
                var t = area[i];
                if (snap.plan.SeedOf.TryGetValue((t.x, t.y), out string tileSeed)
                    && !string.IsNullOrEmpty(tileSeed)
                    && tileSeed != FarmPlanView.NoPatch)
                    return tileSeed;
            }
        }
        return fallbackSeed ?? "";
    }

    // Records designated hoe walk attempt ONLY when the walk skill actually starts.
    internal static void NoteHoeWalkStarted(string key, int2 tile)
    {
        var box = MemBoxOf();
        if (box == null) return;
        box.Sync(AIGoals.GoalRevision);
        box.HoeActiveKey = key ?? "";
        box.HoeActiveTile = tile;
        box.HoeWalked.Add(tile);
        box.HoeWalking = true;
        box.HoeFailWhy = "";
    }

    internal static void NoteHoeWalkEnded(AISkill skill)
    {
        var box = MemBoxOf();
        if (box == null || skill == null) return;
        box.Sync(AIGoals.GoalRevision);
        if (string.IsNullOrEmpty(box.HoeActiveKey) || box.HoeActiveKey != skill.Key) return;
        box.HoeWalking = false;
        if (skill.Status == SkillStatus.Failed) box.HoeFailWhy = skill.Reason ?? "이동 실패";
    }

    internal static void NoteHoeWalkNoRoute(string why)
    {
        var box = MemBoxOf();
        if (box == null) return;
        box.Sync(AIGoals.GoalRevision);
        box.HoeFailWhy = why ?? "";
    }

    internal static string LastGoFailWhy()
    {
        var box = MemBoxOf();
        return box != null ? box.LastGoWhy : "";
    }
}
