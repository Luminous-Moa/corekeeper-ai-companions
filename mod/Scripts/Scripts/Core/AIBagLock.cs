// Item locks: how many of an item a store that names no item leaves in the bag. The game side is AIPlanner.BagLock.cs.
using System;
using System.Collections.Generic;

public enum LockRefuseKind { BadForm = 1, UnknownItem = 2, Gear = 3, OverMax = 4 }

// One lock entry an answer had refused: the key as written and why.
public sealed class LockRefusal
{
    public string RawKey { get; }
    public LockRefuseKind Kind { get; }

    public LockRefusal(string rawKey, LockRefuseKind kind)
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
                case LockRefuseKind.BadForm: return "값은 남길 수·true·false";
                case LockRefuseKind.UnknownItem: return "모르는 품목";
                case LockRefuseKind.Gear: return "장비는 gear로 정함";
                case LockRefuseKind.OverMax: return $"잠금은 {AIBagLock.MaxItems}개까지";
                default: return "";
            }
        }
    }

    // "lock: CopperPickaxe 적용 안 됨(장비는 gear로 정함), …" ("" with none)
    public static string Line(IReadOnlyList<LockRefusal> refused)
    {
        var parts = new List<string>();
        if (refused != null) foreach (var r in refused) if (r != null) parts.Add($"{r.RawKey} 적용 안 됨({r.Why})");
        return parts.Count == 0 ? "" : "lock: " + string.Join(", ", parts);
    }
}

public sealed class AIBagLock
{
    public const int All = -1, MaxItems = 30, MaxKeep = 9999;

    // item → how many stay (All: every one). An item not here is not locked. Sorted, so the text and the file keep one order.
    readonly SortedDictionary<string, int> _items = new SortedDictionary<string, int>(StringComparer.Ordinal);

    public int Count => _items.Count;
    public IEnumerable<KeyValuePair<string, int>> Items => _items;

    // 0: not locked, All: every one stays, n: n stay
    public int KeepOf(string item) => item != null && _items.TryGetValue(item, out int n) ? n : 0;

    // want: item → 0 (unlock), All or n. Unlocks first, then the items already locked, then the new ones by name up to MaxItems (the
    // rest refused). Returns the items whose value changed.
    public List<string> Apply(IDictionary<string, int> want, List<LockRefusal> refused)
    {
        var changed = new List<string>();
        if (want == null) return changed;
        var keys = new List<string>(want.Keys);
        keys.Sort(string.CompareOrdinal);
        foreach (var k in keys)
            if (want[k] == 0 && _items.Remove(k)) changed.Add(k);
        var fresh = new List<string>();
        foreach (var k in keys)
        {
            if (want[k] == 0) continue;
            if (!_items.TryGetValue(k, out int now)) { fresh.Add(k); continue; }
            if (now == want[k]) continue;
            _items[k] = want[k];
            changed.Add(k);
        }
        foreach (var k in fresh)
        {
            if (_items.Count >= MaxItems) { refused?.Add(new LockRefusal(k, LockRefuseKind.OverMax)); continue; }
            _items[k] = want[k];
            changed.Add(k);
        }
        return changed;
    }

    // "CookedSoup 전부 남김 · WallDirtBlock 100개 남김"
    public string Text()
    {
        if (_items.Count == 0) return NoneText;
        var parts = new List<string>(_items.Count);
        foreach (var kv in _items) parts.Add(kv.Value == All ? $"{kv.Key} 전부 남김" : $"{kv.Key} {kv.Value}개 남김");
        return string.Join(" · ", parts);
    }
    public const string NoneText = "잠근 품목 없음";

    public void Clear() => _items.Clear();
}

// bag-lock.json: {"version":1,"lock":{"CookedSoup":true,"WallDirtBlock":100}} — the values as an answer writes them. A missing,
// unreadable or other-version file means no locks.
public static class BagLockStore
{
    public const int Version = 1;
    public const string FileName = "bag-lock.json";

    public static string Write(IEnumerable<KeyValuePair<string, int>> items)
    {
        var parts = new List<string>();
        if (items != null)
            foreach (var kv in items)
                parts.Add($"{ExpJson.S(kv.Key)}:{(kv.Value == AIBagLock.All ? "true" : kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
        return "{\"version\":" + Version + ",\"lock\":{" + string.Join(",", parts) + "}}";
    }

    public static bool TryRead(string text, out Dictionary<string, int> items)
    {
        items = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return false;
        Dictionary<string, object> d;
        try { d = ExpJson.Parse(text) as Dictionary<string, object>; } catch { return false; }
        if (d == null || !(d.TryGetValue("version", out var v) && v is double ver && ver == Version)) return false;
        if (!(d.TryGetValue("lock", out var lv) && lv is Dictionary<string, object> map) || map.Count > AIBagLock.MaxItems) return false;
        foreach (var kv in map)
        {
            if (!AIPlanProtocol.LockNameOk(kv.Key) || !AIPlanProtocol.LockValueOf(kv.Value, out int keep) || keep == 0) { items.Clear(); return false; }
            items[kv.Key] = keep;
        }
        return true;
    }
}
