using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;

public static partial class AIPlanner
{
    public static Func<string> HotbarPinPath = () => null;
    private static readonly AIHotbarPin EmptyHotbarPin = new AIHotbarPin();

    internal static AIHotbarPin HotbarPinReadOnly()
    {
        var s = S;
        return s.HotbarPinWorld == (AIPlayerSpikeMod.WorldId ?? "") ? s.HotbarPin : EmptyHotbarPin;
    }

    internal static AIHotbarPin HotbarPinSync()
    {
        var s = S;
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (s.HotbarPinWorld == world) return s.HotbarPin;
        s.HotbarPin.Clear();
        try
        {
            string path = HotbarPinPath();
            if (!string.IsNullOrEmpty(path))
            {
                if (!AIRecords.Writer.WaitPath(path, 5000)) return s.HotbarPin;
                if (File.Exists(path) && HotbarPinStore.TryRead(File.ReadAllText(path), out var items))
                    s.HotbarPin.Apply(items, null);
                else AIPlayerSpikeMod.Log("PLANNER: hotbar-pin file absent or unreadable, no pins: " + path);
            }
        }
        catch (Exception e)
        {
            s.HotbarPin.Clear();
            AIPlayerSpikeMod.Log("PLANNER: hotbar-pin file not read (" + e.GetType().Name + "), no pins");
        }
        s.HotbarPinWorld = world;
        return s.HotbarPin;
    }

    internal static bool IsHotbarPinned(string item) => HotbarPinReadOnly().IsPinned(item);
    internal static int HotbarPinCount => HotbarPinReadOnly().Count;
    internal static string HotbarPinText() => HotbarPinReadOnly().Text();
    internal static bool HasStoreProtection(string item) => IsHotbarPinned(item) || LockKeep(item) != 0;
    internal static int EffectiveStoreKeep(World server, Entity player, string item)
    {
        int pinned = HotbarPinKeep(server, player, item);
        return AIHotbarPin.EffectiveKeep(LockKeep(item), pinned);
    }

    internal static int HotbarPinKeep(World server, Entity player, string item)
    {
        var pins = HotbarPinReadOnly();
        if (!pins.IsPinned(item) || !AIBrain.TryItemPublic(item, out ObjectID id, out _)
            || server == null || !server.IsCreated || AIShareRules.IsGearKind(AIShare.KindOn(server, id))) return 0;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var slots = AIHotbarPinGame.ReadMainSnapshots(server, player, buf, out _);
        int mask = AIHotbarPin.ProtectedHotbarMask(slots, pins.IsPinned);
        for (int i = 0; i < Math.Min(10, slots.Length); i++)
            if ((mask & (1 << i)) != 0 && slots[i].ItemId == item) return AIInventory.Quantity(buf[i]);
        int bag = AIHotbarPin.BestBag(slots, item, false);
        return bag < 0 ? 0 : AIInventory.Quantity(buf[bag]);
    }

    private static bool ApplyHotbarPin(World server, Entity player, PlanAnswer an, HashSet<string> deferItems)
    {
        if (an?.Hotbar == null) return false;
        try
        {
            var refused = new List<HotbarPinRefusal>();
            foreach (var k in an.HotbarBad) refused.Add(new HotbarPinRefusal(k, HotbarPinRefuseKind.BadForm));
            var want = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (string k in new SortedSet<string>(an.Hotbar.Keys, StringComparer.Ordinal))
            {
                if (!AIBrain.TryItemPublic(k, out ObjectID id, out _) || id == ObjectID.None)
                    refused.Add(new HotbarPinRefusal(k, HotbarPinRefuseKind.UnknownItem));
                else want[id.ToString()] = an.Hotbar[k];
            }
            var pins = HotbarPinSync();
            var changed = pins.Apply(want, refused);
            if (changed.Count > 0)
            {
                SaveHotbarPin(pins);
                AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} hotbar changed ({string.Join(", ", changed)}) -> {pins.Text()}");
                S.HotbarPinDirty = true;
                foreach (var item in changed) deferItems.Add(item);
            }
            if (refused.Count > 0) AddEventRecord(EventRecord.StorageHotbarPinRefused(_reqReport, refused), force: true);
            return changed.Count > 0;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the answer's hotbar failed", e); return false; }
    }

    private static void SaveHotbarPin(AIHotbarPin pins)
    {
        try
        {
            string path = HotbarPinPath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.Replace(path, HotbarPinStore.Write(pins.Items), AIRecordWriter.Utf8);
        }
        catch (Exception e) { AIPlayerSpikeMod.Log("PLANNER: hotbar-pin file not saved (" + e.GetType().Name + ")"); }
    }

    internal static bool NeedHotbarPinCheck(float now, int lookTurn)
        => S.HotbarPinDirty || lookTurn != S.HotbarPinLastLookTurn || now - S.HotbarPinLastCheckAt >= 0.5f;

    internal static void MarkHotbarPinChecked(float now, int lookTurn)
    {
        S.HotbarPinDirty = false;
        S.HotbarPinLastCheckAt = now;
        S.HotbarPinLastLookTurn = lookTurn;
    }

    internal static bool RefreshRunningStoreKeep(World server, Entity player)
    {
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Store || g.slot >= 0 || g.item == ObjectID.None || !S.Plan.Active) return false;
        var st = S.Plan.Current;
        if (st == null || st.Do != "store") return false;
        int moved = AIInventory.MovedForGoal(g);
        string kind = S.Plan.KindOf(st);
        // Some goal names are display aliases. The ledgers use ObjectID names.
        string itemName = AIPlanProtocol.LockNameOk(g.itemName) ? g.itemName : g.item.ToString();
        if (kind == AIPlanShare.Tidy)
        {
            int eff = EffectiveStoreKeep(server, player, itemName);
            if (eff == AIBagLock.All)
            {
                g.keep = int.MaxValue / 2;
                st.KeepLock = AIBagLock.All;
                return true;
            }
            int prevLock = st.KeepLock == AIBagLock.All ? 0 : Math.Max(0, st.KeepLock);
            st.Keep = Math.Max(0, st.Keep + eff - prevLock);
            st.KeepLock = eff;
            g.keep = Math.Max(g.keep, st.Keep);
            if (g.count > 0)
            {
                int maxTotal = moved + Math.Max(0, AIInventory.Available(server, player, g.item) - g.keep);
                if (g.count > maxTotal) g.count = maxTotal;
            }
        }
        else if (kind == AIPlanCode.Route && S.Plan.OriginOf(st)?.Step is PlanStep o
            && AIInventoryGoalForm.NoItem(o.Item) && o.Slot < 0 && HasStoreProtection(itemName))
            g.keep = int.MaxValue / 2;
        else if (kind == AIPlanShare.Deposit && HasStoreProtection(itemName) && AIPlanCode.TileOf(g.where, out int x, out int y))
        {
            int bag = AIInventory.Available(server, player, g.item);
            int wantLeft = g.count > 0 ? Math.Max(0, g.count - moved) : bag;
            int cap = AIShare.LockCap(itemName, wantLeft, bag, AIShareBases.IndexAt(AIShare.SharedBases(), x, y));
            if (cap <= 0) g.keep = int.MaxValue / 2;
            else g.count = moved + cap;
        }
        else return false;
        return true;
    }
}
