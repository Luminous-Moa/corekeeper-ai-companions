// Item locks of the upper LLM (Core/AIBagLock): the answer's "lock", the world's file and what the stores read.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // Where this character's locks are kept for the world now (installed by the runtime; null: not kept on disk).
    public static Func<string> LockPath = () => null;

    // The locks for the world now (loaded from disk when the world changed): the planner's tick calls it first, the readers below read memory.
    internal static AIBagLock LockSync()
    {
        var s = S;
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (s.BagLockWorld == world) return s.BagLock;
        s.BagLockWorld = world; s.BagLock.Clear();
        try
        {
            string path = LockPath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.WaitPath(path, 5000);   // a save of this file still queued is on disk first
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
            {
                if (BagLockStore.TryRead(System.IO.File.ReadAllText(path), out var items)) s.BagLock.Apply(items, null);
                else AIPlayerSpikeMod.Log("PLANNER: bag-lock file unreadable, no locks: " + path);
            }
        }
        catch (Exception e) { s.BagLock.Clear(); AIPlayerSpikeMod.Log("PLANNER: bag-lock file not read (" + e.GetType().Name + "), no locks"); }
        return s.BagLock;
    }

    // How many of item a store that names no item leaves in the bag: 0 not locked, AIBagLock.All every one, else that many.
    internal static int LockKeep(string item) => S.BagLock.KeepOf(item);
    // The report's state.body.lock.
    internal static string BagLockText() => S.BagLock.Text();

    private static void ApplyLock(World server, Entity player, PlanAnswer an)
    {
        if (an?.Lock == null && an?.Hotbar == null) return;
        var deferItems = new HashSet<string>(StringComparer.Ordinal);
        ApplyLock(server, player, an, deferItems);
        bool hotbarChanged = ApplyHotbarPin(server, player, an, deferItems);
        if (deferItems.Count == 0) return;
        try
        {
            foreach (var item in deferItems)
                if (EffectiveStoreKeep(server, player, item) != 0) AIShare.DeferLock(server, player, item);
            if (hotbarChanged) RefreshRunningStoreKeep(server, player);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: store protection update failed", e); }
    }

    // The answer's "lock": each named item's value (an item not named stays as it is). An entry that cannot be applied is left out and
    // told in one event.
    private static void ApplyLock(World server, Entity player, PlanAnswer an, HashSet<string> deferItems)
    {
        if (an?.Lock == null) return;
        try
        {
            var refused = new List<LockRefusal>();
            foreach (var k in an.LockBad) refused.Add(new LockRefusal(k, LockRefuseKind.BadForm));
            var want = new Dictionary<string, int>(StringComparer.Ordinal);
            var keys = new List<string>(an.Lock.Keys);
            keys.Sort(string.CompareOrdinal);
            foreach (var k in keys)
            {
                if (!AIBrain.TryItemPublic(k, out ObjectID id, out _) || id == ObjectID.None) refused.Add(new LockRefusal(k, LockRefuseKind.UnknownItem));
                else if (AIShareRules.IsGearKind(AIShare.KindOn(server, id))) refused.Add(new LockRefusal(k, LockRefuseKind.Gear));
                else want[id.ToString()] = an.Lock[k];
            }
            var locks = LockSync();
            var changed = locks.Apply(want, refused);
            if (changed.Count > 0)
            {
                SaveLock(locks);
                AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} lock changed ({string.Join(", ", changed)}) -> {locks.Text()}");
                foreach (var item in changed) deferItems.Add(item);
            }
            if (refused.Count > 0) AddEventRecord(EventRecord.StorageLockRefused(_reqReport, refused), force: true);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the answer's lock failed", e); }
    }

    // Written on the record writer thread; a write that fails after its retries is the writer's RECWRITE line and the locks in memory stay.
    private static void SaveLock(AIBagLock locks)
    {
        try
        {
            string path = LockPath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.Replace(path, BagLockStore.Write(locks.Items), AIRecordWriter.Utf8);
        }
        catch (Exception e) { AIPlayerSpikeMod.Log("PLANNER: bag-lock file not saved (" + e.GetType().Name + ")"); }
    }
}
