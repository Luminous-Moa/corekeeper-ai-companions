// Bag inventory, explicit stash settings and confirmed special-item deposits.
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

public static partial class AIShare
{
    internal static void TidyPut(string item, string where)
    {
        if (!AITestSwitches.ChestSortActive || string.IsNullOrEmpty(item)) return;
        bool special = false;
        try { var m = M; if (m.Server != null && Enum.TryParse(item, out ObjectID id)) special = KindOn(m.Server, id) == ShareKind.Special; } catch { }
        AIPlanner.Cur.BagStash.Put(item, special, where, Time.realtimeSinceStartup);
    }
    // me.stored_special (2-8): the Special items a tidy put in, found by name in the main base's chests (the table's rows / the chest
    // memory: AIBase.KnownChests) — a move to another chest only changes the place; none left: the row goes with one event. The rows
    // found, for StoredSpecialJson; null off / none / failed
    internal static List<(string item, int n, string where)> StoredSpecialGather()
    {
        if (!AITestSwitches.ChestSortActive) return null;
        var led = AIPlanner.Cur.BagStash;
        if (led.Stored.Count == 0) return null;
        var found = new List<(string item, int n, string where)>(); var gone = new List<string>();
        try
        {
            var chests = AIBase.KnownChests().FindAll(c => InMainBase(c.tile.x, c.tile.y));
            foreach (var kv in led.Stored)
            {
                if (!Enum.TryParse(kv.Key, out ObjectID id)) { gone.Add(kv.Key); continue; }
                AIBase.ChestMem at = null; int n = 0;
                foreach (var c in chests) if (c.items.TryGetValue(id, out int k) && k > 0) { if (at == null || AIPlaces.ObjectId("chest", c.id.ToString(), c.tile.x, c.tile.y) == kv.Value) { at = c; n = k; } }
                if (at == null) { gone.Add(kv.Key); continue; }
                found.Add((kv.Key, n, AIPlaces.ObjectId("chest", at.id.ToString(), at.tile.x, at.tile.y)));
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("bag tidy: stored_special failed", e); return null; }
        foreach (var f in found) led.Stored[f.item] = f.where;
        foreach (var g in gone) { led.Stored.Remove(g); AIPlanner.AddEventRecord(EventRecord.StorageTidySpecialMissing(g), force: true); }
        return found;
    }
    // 안 쓰는 물건 정리 X1 (design 2-1, 검수 B8 · L4): the bag as the tidy reads it — the main inventory, variation 0 (as before); with
    // chest sorting includes food and Special items of any variation (a cooked dish, a pet), one count per item name
    private static Dictionary<ObjectID, int> TidyBag(World w, Entity p, bool on)
    {
        var bag = new Dictionary<ObjectID, int>();
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
        {
            if (!AIInventory.Read(w, p, i, out var x) || x.objectID == ObjectID.None) continue;
            if (x.variation != 0) { if (!on) continue; var k = KindOn(w, x.objectID, x.variation); if (k != ShareKind.Food && k != ShareKind.Special) continue; }
            bag[x.objectID] = (bag.TryGetValue(x.objectID, out int n) ? n : 0) + AIInventory.Quantity(x);
        }
        return bag;
    }
    private static void StashOn(List<TidyItem> items, string planSource)
    {
        var led = AIPlanner.Cur.BagStash; float now = Time.realtimeSinceStartup; var m = M;
        { var pl = AIPlanner.Cur.Plan; led.Carry(pl.KeepsSource, now); }   // 가방 남김 D5: an ended / stopped plan's names carried before they are read
        foreach (var t in items)
        {
            t.On = true;
            if (!AIShareRules.IsGearKind(t.Kind)) t.Stash = led.KeepFor(t.Item, planSource, now);
            if (t.Stash != AIBagStash.NoStash && t.Stash >= 0 && t.PlanNeed > 0 && t.Bag > t.Stash && m.Said.Add("stash-need:" + planSource + ":" + t.Item))
                AIPlanner.AddEventRecord(EventRecord.StorageStashPlanKept(t.Item, Math.Min(t.Bag, t.PlanNeed + t.Stash)), force: false);
        }
    }
    // 안 쓰는 물건 정리 X1 (design 2-1 갈래 가리기): the kind with chest sorting active — gear first (its own answer, never stash), the Special items
    // (grave item, unique parts, key items, pets: put by default, KeepAlways not read), then the old split, and the stations, chests and
    // explosives apart (they stay unless named, as Other did). variation: a cooked dish's heal info
    internal static ShareKind KindOn(World server, ObjectID id, int variation = 0)
    {
        string n = id.ToString();
        var info = PugDatabase.GetObjectInfo(id, variation) ?? PugDatabase.GetObjectInfo(id, 0);
        if (info != null && AIChestSort.IsGearType((int)info.objectType)) return ShareKind.Tool;
        if (AIShareRules.IsSpecial(n, info?.objectType.ToString())) return ShareKind.Special;
        if (AIBase.StorableKind(server, id, 0)) return info != null && info.objectType == ObjectType.PlaceablePrefab ? ShareKind.Block : ShareKind.Material;
        if (n.Contains("Torch")) return ShareKind.Torch;
        if (AIFarm.IsSeed(server, id)) return ShareKind.Seed;
        if (!string.IsNullOrEmpty(AIItems.HealInfo(server, id, variation))) return n.Contains("Potion") || n.Contains("Salve") || n.Contains("Bandage") ? ShareKind.Healing : ShareKind.Food;
        if (info != null && (int)info.objectType == AIChestSort.TypeEatable) return ShareKind.Food;   // a dish whose heal is not read
        if (AIBase.IsStationItem(server, id)) return ShareKind.Station;
        if (AIBase.IsChestItem(server, id)) return ShareKind.Chest;
        if (AIBase.IsExplosiveItem(server, id)) return ShareKind.Explosive;
        return ShareKind.Other;
    }
}
