// Shared world-wide perimeter blueprint lookup across live members and disk snapshots.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIEdge
{
    private static readonly SharedEdgeDiskCache<State> _sharedCache = new SharedEdgeDiskCache<State>();
    private static List<(string memberId, State state)> _cachedActive;
    private static string _cachedWorld = "";
    private static int _cachedVer = -1;
    private static int _cachedLiveSig;
    private static HashSet<int2> _diskDoorSet;
    private static List<int2> _diskDoorOrder;
    private static string _diskDoorWorld = "";
    private static int _diskDoorVer = -1;
    private static int _diskDoorLiveSig;

    private static string ConfirmedWorldId => AIPlayerSpikeMod.WorldIdNow ?? "";

    internal static int PlanMutationVer
    {
        get
        {
            string w = ConfirmedWorldId;
            if (_sharedCache.World != w) _sharedCache.SyncWorld(w);
            return _sharedCache.MutationVer;
        }
    }

    internal static void NotePlanMutation(bool dropSelfDisk = false)
    {
        if (dropSelfDisk)
        {
            string me = AIAgent.InScope?.Id ?? AIAgent.Cur?.Id;
            if (!string.IsNullOrEmpty(me)) _sharedCache.DropDiskMember(me);
        }
        _cachedActive = null;
        _diskDoorSet = null;
        _diskDoorOrder = null;
        _sharedCache.BumpVersion();
    }

    private static IEnumerable<KeyValuePair<string, State>> ScanWorldEdgeSnapshots(string worldId)
    {
        var list = new List<KeyValuePair<string, State>>();
        if (string.IsNullOrEmpty(worldId)) return list;
        string baseDir;
        try { baseDir = Application.persistentDataPath; }
        catch { return list; }
        if (string.IsNullOrEmpty(baseDir)) return list;
        string root = Path.Combine(baseDir, "AIPlayers", worldId);
        if (!Directory.Exists(root)) return list;
        string[] dirs;
        try { dirs = Directory.GetDirectories(root); }
        catch (Exception e)
        {
            AIPlayerSpikeMod.Log($"EDGE shared: failed scanning {root} ({e.GetType().Name}: {e.Message})");
            return list;
        }
        foreach (string dir in dirs)
        {
            string memberId = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(memberId)) continue;
            string path = Path.Combine(dir, "memory.json");
            if (!File.Exists(path)) continue;
            try
            {
                string text = File.ReadAllText(path, Encoding.UTF8);
                var d = JsonUtility.FromJson<AIMemory.Data>(text);
                if (d == null || d.edgeSet == 0) continue;
                var st = new State { isDiskSnapshot = true };
                LoadEdgeData(st, d);
                ApplyDiskWidenMigrate(st);
                if (st.planSet) list.Add(new KeyValuePair<string, State>(memberId, st));
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.Log($"EDGE shared: failed reading {path} ({e.GetType().Name}: {e.Message}); skipped");
            }
        }
        return list;
    }

    private static int LiveStatesSignature(string worldId)
    {
        unchecked
        {
            int h = 17;
            var me = AIAgent.InScope ?? AIAgent.Cur;
            void Mix(AIAgent a)
            {
                if (a == null) return;
                h = h * 31 + RuntimeHelpers.GetHashCode(a);
                bool match = string.Equals(AIMemory.WorldOfPeek(a), worldId, StringComparison.Ordinal);
                h = h * 31 + (match ? 1 : 0);
                if (!match) return;
                var st = a.Peek<State>(AISlot.BaseEdge);
                if (st == null) { h = h * 31 + 2; return; }
                h = h * 31 + (st.planSet ? 3 : 4);
                h = h * 31 + st.planVersion;
                h = h * 31 + st.doors.Count;
                h = h * 31 + st.myDoors.Count;
                h = h * 31 + st.walls.Count;
                h = h * 31 + st.widen.Count;
                h = h * 31 + (st.doorSidesEW.HasValue ? (st.doorSidesEW.Value ? 5 : 6) : 7);
            }
            Mix(me);
            var all = AIAgent.All;
            h = h * 31 + all.Length;
            for (int i = 0; i < all.Length; i++)
            {
                var a = all[i];
                if (a != null && a != me) Mix(a);
            }
            return h;
        }
    }

    private static List<(string memberId, string slotWorldId, State plan, bool planActive)> CollectMemoryStates()
    {
        var list = new List<(string memberId, string slotWorldId, State plan, bool planActive)>();
        var me = AIAgent.InScope ?? AIAgent.Cur;
        void Add(AIAgent a)
        {
            if (a == null) return;
            var st = a.Peek<State>(AISlot.BaseEdge);
            list.Add((a.Id ?? "", AIMemory.WorldOfPeek(a) ?? "", st, st != null && st.planSet));
        }
        Add(me);
        foreach (var a in AIAgent.All)
            if (a != null && a != me) Add(a);
        return list;
    }

    private static List<(string memberId, State state)> SharedActiveStates()
    {
        string w = ConfirmedWorldId;
        int ver = PlanMutationVer;
        int sig = LiveStatesSignature(w);
        if (_cachedActive != null && _cachedVer == ver && _cachedLiveSig == sig && string.Equals(_cachedWorld, w, StringComparison.Ordinal))
            return _cachedActive;
        var mem = CollectMemoryStates();
        var active = _sharedCache.ActivePlans(w, mem, ScanWorldEdgeSnapshots);
        _cachedActive = active;
        _cachedWorld = w;
        _cachedVer = _sharedCache.MutationVer;
        _cachedLiveSig = sig;
        return active;
    }

    public static bool AnyPlanActive => SharedActiveStates().Count > 0;

    public static bool AnyIsInside(int2 t)
    {
        foreach (var entry in SharedActiveStates())
            if (IsInside(entry.state, t)) return true;
        return false;
    }

    public static bool AnyIsEdgeTile(int2 t)
    {
        foreach (var entry in SharedActiveStates())
            if (IsEdgeTile(entry.state, t)) return true;
        return false;
    }

    public static bool AnyRememberedWall(int2 t)
    {
        foreach (var entry in SharedActiveStates())
            if (entry.state.walls.ContainsKey(t)) return true;
        return false;
    }

    internal static void SharedRememberedWallTiles(HashSet<(int x, int y)> into)
    {
        if (into == null) return;
        foreach (var entry in SharedActiveStates())
            foreach (var t in entry.state.walls.Keys) into.Add((t.x, t.y));
    }

    internal static bool OtherMemberDoorSpot(int2 t)
    {
        string curId = (AIAgent.InScope ?? AIAgent.Cur)?.Id ?? "";
        foreach (var entry in SharedActiveStates())
        {
            if (string.Equals(entry.memberId, curId, StringComparison.OrdinalIgnoreCase)) continue;
            var st = entry.state;
            if (st != null && st.planSet && (st.door.HasValue && st.door.Value.Equals(t) || st.doors.ContainsKey(t) || st.widen.Contains(t)))
                return true;
        }
        return false;
    }

    internal static string OtherMemberWidenRefusal(int2 t)
    {
        string curId = (AIAgent.InScope ?? AIAgent.Cur)?.Id ?? "";
        foreach (var entry in SharedActiveStates())
        {
            if (string.Equals(entry.memberId, curId, StringComparison.OrdinalIgnoreCase)) continue;
            var st = entry.state;
            if (st == null || !st.planSet) continue;
            var fact = AIBaseGuard.WallFact(ShapeCached(st), (t.x, t.y));
            if (fact.Protected) return fact.IsDoorSide ? "다른 멤버 기지 문 옆 벽 보호" : "다른 멤버 기지 둘레 벽 보호";
            if (st.door.HasValue && st.door.Value.Equals(t) || st.doors.ContainsKey(t) || st.widen.Contains(t))
                return "다른 멤버 기지 문 자리 보호";
        }
        return null;
    }

    private static EdgeWallFact SharedWallFact(int2 t)
    {
        var active = SharedActiveStates();
        if (active.Count == 0) return default;
        string curId = (AIAgent.InScope ?? AIAgent.Cur)?.Id ?? "";
        EdgeWallFact merged = default;
        foreach (var entry in active)
        {
            var shape = ShapeCached(entry.state);
            if (shape == null) continue;
            bool isSelf = string.Equals(entry.memberId, curId, StringComparison.OrdinalIgnoreCase);
            var owner = isSelf ? EdgeWallOwnerKind.CurrentMember : EdgeWallOwnerKind.OtherMember;
            int wallItemId = entry.state.walls.TryGetValue(t, out ObjectID wid) ? (int)wid : 0;
            var fact = AIBaseGuard.WallFact(shape, (t.x, t.y), owner, entry.memberId, wallItemId);
            merged = AIBaseGuard.MergeWallFact(merged, fact);
        }
        return merged;
    }

    // Updates online owners' breach sight state and emits a shared-escape log line when a member breaks, refills, or owes another member's perimeter wall.
    internal static void NoteSharedEscape(int2 tile, string actorId, bool refilled, string detail = "")
    {
        var fact = SharedWallFact(tile);
        var owners = AIBaseGuard.OtherOwnerIds(fact, actorId);
        if (owners.Count == 0) return;
        string w = ConfirmedWorldId;
        if (!string.IsNullOrEmpty(w))
        {
            foreach (var a in AIAgent.All)
            {
                if (a == null || string.IsNullOrEmpty(a.Id)) continue;
                if (!owners.Exists(id => string.Equals(id, a.Id, StringComparison.OrdinalIgnoreCase))) continue;
                if (!string.Equals(AIMemory.WorldOfPeek(a), w, StringComparison.Ordinal)) continue;
                var st = a.Peek<State>(AISlot.BaseEdge);
                if (st == null || !st.planSet) continue;
                st.edgeSeen.Note(tile.x, tile.y, !refilled);
            }
        }
        AIPlayerSpikeMod.Log(AIBaseGuard.SharedEscapeLogLine((tile.x, tile.y), actorId, owners, refilled, detail));
    }

    private static string SharedRootJoinRefusal(int2 t)
    {
        var active = SharedActiveStates();
        var plans = new List<(BaseShape shape, (int x, int y) seed)>(active.Count);
        foreach (var entry in active)
        {
            var shape = ShapeCached(entry.state);
            if (shape != null) plans.Add((shape, (entry.state.seed.x, entry.state.seed.y)));
        }
        return AIBaseGuard.SharedRootJoinRefusal((t.x, t.y), plans);
    }

    private static List<SharedEdgeDoorEntry> BuildSharedDoorEntries()
    {
        var active = SharedActiveStates();
        var entries = new List<SharedEdgeDoorEntry>(active.Count);
        foreach (var entry in active)
        {
            var st = entry.state;
            if (st == null || !st.planSet) continue;
            var doors = new List<(int x, int y)>(st.doors.Count);
            foreach (var d in OwnDoorTilesOf(st)) doors.Add((d.x, d.y));
            entries.Add(new SharedEdgeDoorEntry
            {
                IsInside = p => IsInside(st, new int2(p.x, p.y)),
                Doors = doors,
            });
        }
        return entries;
    }

    internal static bool SharedCrossDoorToward(int2 at, int2 target, Func<int2, bool> used, float maxDist, out int2 door)
    {
        door = default;
        var entries = BuildSharedDoorEntries();
        if (entries.Count == 0) return false;
        if (!AIBaseGuard.SelectPairedCrossDoor((at.x, at.y), (target.x, target.y), entries, p => used != null && used(new int2(p.x, p.y)), maxDist, out var picked))
            return false;
        door = new int2(picked.x, picked.y);
        return true;
    }

    internal static List<(int x, int y)> SharedJoiningEdgeDoors(int2 at, int2 target, Func<int2, bool> used)
        => SharedJoiningEdgeDoors(at, target, used, out _);

    internal static List<(int x, int y)> SharedJoiningEdgeDoors(int2 at, int2 target, Func<int2, bool> used, out HashSet<(int x, int y)> excludedPlanDoors)
    {
        var entries = BuildSharedDoorEntries();
        if (entries.Count == 0) { excludedPlanDoors = new HashSet<(int x, int y)>(); return new List<(int x, int y)>(); }
        return AIBaseGuard.CollectJoiningEdgeDoors((at.x, at.y), (target.x, target.y), entries, p => used != null && used(new int2(p.x, p.y)), out excludedPlanDoors);
    }

    // Caches offline disk snapshot door tiles keyed by (world, PlanMutationVer, LiveStatesSignature), preserving first-seen order.
    private static void EnsureDiskDoorCache(string worldId)
    {
        int ver = PlanMutationVer;
        int sig = LiveStatesSignature(worldId);
        if (_diskDoorSet != null && _diskDoorVer == ver && _diskDoorLiveSig == sig && string.Equals(_diskDoorWorld, worldId, StringComparison.Ordinal))
            return;
        var set = _diskDoorSet ?? (_diskDoorSet = new HashSet<int2>());
        var order = _diskDoorOrder ?? (_diskDoorOrder = new List<int2>());
        set.Clear();
        order.Clear();
        var mem = CollectMemoryStates();
        foreach (var entry in _sharedCache.OfflineDiskPlans(worldId, mem, ScanWorldEdgeSnapshots))
        {
            foreach (var d in entry.plan.doors.Keys)
                if (set.Add(d)) order.Add(d);
            foreach (var d in entry.plan.myDoors)
                if (set.Add(d)) order.Add(d);
        }
        _diskDoorWorld = worldId;
        _diskDoorVer = _sharedCache.MutationVer;
        _diskDoorLiveSig = sig;
    }

    private static bool DiskTeamDoorTile(int2 t)
    {
        string w = ConfirmedWorldId;
        if (string.IsNullOrEmpty(w)) return false;
        EnsureDiskDoorCache(w);
        if (_diskDoorSet.Count == 0) return false;
        return _diskDoorSet.Contains(t) && !IsWalkDoorTile(t);
    }

    private static IEnumerable<int2> DiskTeamDoorTiles()
    {
        string w = ConfirmedWorldId;
        if (string.IsNullOrEmpty(w)) yield break;
        EnsureDiskDoorCache(w);
        if (_diskDoorOrder.Count == 0) yield break;
        for (int i = 0; i < _diskDoorOrder.Count; i++)
        {
            var d = _diskDoorOrder[i];
            if (!IsWalkDoorTile(d)) yield return d;
        }
    }
}
