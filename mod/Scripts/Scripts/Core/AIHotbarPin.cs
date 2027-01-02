using System;
using System.Collections.Generic;

public enum HotbarPinRefuseKind { BadForm = 1, UnknownItem = 2, OverMax = 3 }

public sealed class HotbarPinRefusal
{
    public string RawKey { get; }
    public HotbarPinRefuseKind Kind { get; }

    public HotbarPinRefusal(string rawKey, HotbarPinRefuseKind kind)
    {
        RawKey = rawKey ?? "";
        Kind = kind;
    }

    public string Why
    {
        get
        {
            switch (Kind)
            {
                case HotbarPinRefuseKind.BadForm: return "값은 true·false";
                case HotbarPinRefuseKind.UnknownItem: return "모르는 품목";
                case HotbarPinRefuseKind.OverMax: return $"핫바 고정은 {AIHotbarPin.MaxItems}종까지";
                default: return "";
            }
        }
    }

    public static string Line(IReadOnlyList<HotbarPinRefusal> refused)
    {
        var parts = new List<string>();
        if (refused != null) foreach (var r in refused) if (r != null) parts.Add($"{r.RawKey} 적용 안 됨({r.Why})");
        return parts.Count == 0 ? "" : "hotbar: " + string.Join(", ", parts);
    }
}

public struct HotbarSlotSnapshot
{
    public int Slot, Amount;
    public string ItemId;
    public bool Broken, IsGear, IsHandTool, IsWeapon, SlotPinned;
    public bool Empty => string.IsNullOrEmpty(ItemId);
}

public sealed class AIHotbarPin
{
    public const int MaxItems = 8;
    public const string NoneText = "고정 품목 없음";
    private readonly SortedSet<string> _items = new SortedSet<string>(StringComparer.Ordinal);
    public int Count => _items.Count;
    public IEnumerable<string> Items => _items;
    public bool IsPinned(string item) => item != null && _items.Contains(item);
    public void Clear() => _items.Clear();
    public string Text() => Count == 0 ? NoneText : $"{string.Join(" · ", _items)} ({Count}/{MaxItems})";

    public List<string> Apply(IDictionary<string, bool> want, List<HotbarPinRefusal> refused)
    {
        var changed = new List<string>();
        if (want == null) return changed;
        var keys = new List<string>(want.Keys);
        keys.Sort(StringComparer.Ordinal);
        foreach (string k in keys)
            if (!want[k] && _items.Remove(k)) changed.Add(k);
        foreach (string k in keys)
        {
            if (!want[k] || IsPinned(k)) continue;
            if (Count == MaxItems) { refused?.Add(new HotbarPinRefusal(k, HotbarPinRefuseKind.OverMax)); continue; }
            _items.Add(k);
            changed.Add(k);
        }
        return changed;
    }

    // Amount is durability for equipment and stack size for consumables.
    public static bool IsBetterRep(HotbarSlotSnapshot a, HotbarSlotSnapshot b)
        => a.Broken != b.Broken ? !a.Broken : a.Amount != b.Amount ? a.Amount > b.Amount : a.Slot < b.Slot;

    public static int ProtectedHotbarMask(IReadOnlyList<HotbarSlotSnapshot> hotbar, Func<string, bool> isPinned)
    {
        int mask = 0;
        for (int i = 0; i < Math.Min(10, hotbar.Count); i++)
        {
            var a = hotbar[i];
            if (a.Empty || !isPinned(a.ItemId)) continue;
            int best = i;
            for (int j = 0; j < i; j++)
                if ((mask & (1 << j)) != 0 && hotbar[j].ItemId == a.ItemId)
                {
                    if (IsBetterRep(a, hotbar[j])) mask &= ~(1 << j);
                    else best = j;
                    break;
                }
            mask |= 1 << best;
        }
        return mask;
    }

    public static int BestBag(IReadOnlyList<HotbarSlotSnapshot> slots, string item, bool skipPinned)
    {
        int best = -1;
        for (int i = 10; i < slots.Count; i++)
            if (slots[i].ItemId == item && !(skipPinned && slots[i].SlotPinned)
                && (best < 0 || IsBetterRep(slots[i], slots[best]))) best = i;
        return best;
    }

    public static List<(int hot, int bag)> PlanEnsureSwaps(IReadOnlyList<HotbarSlotSnapshot> mainSlots,
        IEnumerable<string> pinnedItems, int heldSlot)
    {
        var cur = new List<HotbarSlotSnapshot>(mainSlots);
        var pins = new SortedSet<string>(pinnedItems, StringComparer.Ordinal);
        var swaps = new List<(int hot, int bag)>();
        int n = Math.Min(10, cur.Count);
        foreach (string item in pins)
        {
            int mask = ProtectedHotbarMask(cur, pins.Contains);
            int hot = -1;
            for (int i = 0; i < n; i++)
                if ((mask & (1 << i)) != 0 && cur[i].ItemId == item) { hot = i; break; }
            if (hot >= 0 && (!cur[hot].Broken || hot == heldSlot || cur[hot].SlotPinned)) continue;
            int bag = BestBag(cur, item, true);
            if (bag < 0 || hot >= 0 && cur[bag].Broken) continue;
            if (hot < 0)
            {
                int rank = int.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    var s = cur[i];
                    if (i == heldSlot || s.SlotPinned || (mask & (1 << i)) != 0) continue;
                    if (s.Empty) { hot = i; break; }
                    int r = !s.IsGear && !s.IsHandTool ? 1 : s.IsHandTool && s.Broken && !s.IsGear ? 2 : 3;
                    if (r <= rank) { hot = i; rank = r; }
                }
            }
            if (hot < 0) continue;
            swaps.Add((hot, bag));
            var a = cur[hot]; var b = cur[bag];
            a.Slot = bag; b.Slot = hot;
            cur[hot] = b; cur[bag] = a;
        }
        return swaps;
    }

    public static int PickBorrowSlot(IReadOnlyList<HotbarSlotSnapshot> slots, int mask, int keep, int keep2,
        int held, bool allowArmAndGear, int chosenMask = 0, int hardMask = 0, int borrowedPin = -1)
    {
        int best = -1, rank = int.MaxValue;
        for (int i = Math.Min(10, slots.Count) - 1; i >= 0; i--)
        {
            var s = slots[i];
            int bit = 1 << i;
            bool chosen = (chosenMask & bit) != 0;
            bool pinned = (mask & bit) != 0;
            if ((hardMask & bit) != 0 || s.Empty || i == keep || i == keep2 || i == held
                || s.SlotPinned && !chosen || pinned && borrowedPin >= 0 && i != borrowedPin) continue;
            int r = s.IsGear ? 1 : s.IsWeapon ? 3 : s.IsHandTool ? 2 : 0;
            if (!pinned && r == 0 || !allowArmAndGear && r != 0) continue;
            if (pinned) r += 4;
            if (chosen) r += 8;
            if (r < rank) { rank = r; best = i; }
        }
        return best;
    }

    public static bool CanRestoreBorrow(InventoryStamp expectedDisplaced, InventoryStamp curBag,
        InventoryStamp curHot, bool otherPin)
        => expectedDisplaced.SameObject(curBag) && (curHot.Id == 0 || !otherPin);

    public static int EffectiveKeep(int lockKeep, int hotbarPinKeep)
        => lockKeep == AIBagLock.All ? lockKeep : Math.Max(lockKeep, hotbarPinKeep);

    public static int HoldHotbarRank(bool empty, bool pinned) => empty ? 0 : pinned ? 2 : 1;

    public static IEnumerable<int> StoreSlotOrder(int end, int protectedMask, IEnumerable<int> pouches = null, int start = 0)
    {
        for (int i = Math.Max(10, start); i < end; i++) yield return i;
        if (pouches != null) foreach (int i in pouches) yield return i;
        for (int pass = 0; pass < 2; pass++)
            for (int i = start; i < Math.Min(10, end); i++)
                if (((protectedMask >> i) & 1) == pass) yield return i;
    }
}

public static class HotbarPinStore
{
    public const string FileName = "hotbar-pin.json";
    public const int Version = 1;

    public static string Write(IEnumerable<string> items)
    {
        var parts = new List<string>();
        foreach (string item in items) parts.Add(ExpJson.S(item));
        return "{\"version\":" + Version + ",\"hotbar\":[" + string.Join(",", parts) + "]}";
    }

    public static bool TryRead(string text, out Dictionary<string, bool> items)
    {
        items = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return false;
        Dictionary<string, object> d;
        try { d = ExpJson.Parse(text) as Dictionary<string, object>; } catch { return false; }
        if (d == null || !d.TryGetValue("version", out var v) || !(v is double ver) || ver != Version
            || !d.TryGetValue("hotbar", out var h) || !(h is List<object> list) || list.Count > AIHotbarPin.MaxItems) return false;
        foreach (var value in list)
        {
            if (!(value is string name) || !AIPlanProtocol.LockNameOk(name) || items.ContainsKey(name))
            { items.Clear(); return false; }
            items.Add(name, true);
        }
        return true;
    }
}
