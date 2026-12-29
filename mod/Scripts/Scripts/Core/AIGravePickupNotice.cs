// Pure rules for coalescing and reporting items picked up from another player's grave,
// plus shared timed item coalescing and item-list formatting helpers.
// Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

public sealed class TimedItemCoalescer<TKey, TMeta>
{
    public const float CoalesceSeconds = 1.8f;
    public const float MaxWindowSeconds = 3.0f;

    public sealed class Entry
    {
        public TKey Key;
        public TMeta Meta;
        public IReadOnlyDictionary<string, int> Items;
        public float FirstAt;
        public float FlushAt;
    }

    private sealed class Bucket
    {
        public TKey Key;
        public TMeta Meta;
        public readonly Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
        public float FirstAt;
        public float FlushAt;
    }

    private readonly Dictionary<TKey, Bucket> _buckets = new Dictionary<TKey, Bucket>();

    public bool HasPending => _buckets.Count > 0;

    public void Add(TKey key, TMeta meta, IDictionary<string, int> items, float now, Func<TMeta, TMeta, TMeta> mergeMeta = null)
    {
        if (items == null || items.Count == 0) return;
        Bucket b = null;
        bool created = false;
        bool added = false;
        foreach (var kv in items)
        {
            if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
            if (b == null && !_buckets.TryGetValue(key, out b))
            {
                b = new Bucket
                {
                    Key = key,
                    Meta = meta,
                    FirstAt = now,
                    FlushAt = now + CoalesceSeconds,
                };
                _buckets[key] = b;
                created = true;
            }
            b.Items.TryGetValue(kv.Key, out int prev);
            b.Items[kv.Key] = prev + kv.Value;
            added = true;
        }
        if (added && b != null)
        {
            if (!created && mergeMeta != null) b.Meta = mergeMeta(b.Meta, meta);
            b.FlushAt = Math.Min(b.FirstAt + MaxWindowSeconds, now + CoalesceSeconds);
        }
    }

    public List<Entry> DrainReady(float now, Comparison<Entry> sort = null)
    {
        var ready = new List<Entry>();
        if (_buckets.Count == 0) return ready;
        List<TKey> keys = null;
        foreach (var kv in _buckets)
        {
            if (now >= kv.Value.FlushAt)
                (keys ?? (keys = new List<TKey>())).Add(kv.Key);
        }
        if (keys == null) return ready;
        for (int i = 0; i < keys.Count; i++)
        {
            var b = _buckets[keys[i]];
            _buckets.Remove(keys[i]);
            var copy = new Dictionary<string, int>(b.Items, StringComparer.Ordinal);
            ready.Add(new Entry
            {
                Key = b.Key,
                Meta = b.Meta,
                Items = new ReadOnlyDictionary<string, int>(copy),
                FirstAt = b.FirstAt,
                FlushAt = b.FlushAt,
            });
        }
        if (sort != null) ready.Sort(sort);
        return ready;
    }

    public void Clear() => _buckets.Clear();
}

public sealed class GravePickupBatch
{
    public string OwnerKey { get; }
    public string OwnerName { get; }
    public int GraveX { get; }
    public int GraveY { get; }
    public IReadOnlyDictionary<string, int> Items { get; }
    public float FirstAt { get; }
    public float FlushAt { get; }

    public GravePickupBatch(string ownerKey, string ownerName, int graveX, int graveY,
        IReadOnlyDictionary<string, int> items, float firstAt, float flushAt)
    {
        OwnerKey = ownerKey ?? "";
        OwnerName = ownerName ?? "";
        GraveX = graveX;
        GraveY = graveY;
        Items = items ?? new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal));
        FirstAt = firstAt;
        FlushAt = flushAt;
    }
}

public sealed class GravePickupCoalescer
{
    public const int MaxListedItems = 12;

    private readonly TimedItemCoalescer<(string ownerKey, int gx, int gy), (string ownerKey, string ownerName, int gx, int gy)> _inner =
        new TimedItemCoalescer<(string ownerKey, int gx, int gy), (string ownerKey, string ownerName, int gx, int gy)>();

    public bool HasPending => _inner.HasPending;

    public void Add(string ownerKey, string ownerName, int graveX, int graveY, IDictionary<string, int> items, float now)
    {
        string ok = ownerKey ?? "";
        string on = string.IsNullOrEmpty(ownerName) ? "동료" : ownerName;
        bool hasExplicitName = !string.IsNullOrEmpty(ownerName);
        _inner.Add(
            (ok, graveX, graveY),
            (ok, on, graveX, graveY),
            items,
            now,
            (prev, next) => hasExplicitName ? next : prev);
    }

    public List<GravePickupBatch> DrainReady(float now)
    {
        var entries = _inner.DrainReady(now, (a, b) =>
        {
            int c = a.FirstAt.CompareTo(b.FirstAt);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Meta.ownerKey, b.Meta.ownerKey);
            if (c != 0) return c;
            c = a.Meta.gx.CompareTo(b.Meta.gx);
            return c != 0 ? c : a.Meta.gy.CompareTo(b.Meta.gy);
        });
        var ready = new List<GravePickupBatch>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            ready.Add(new GravePickupBatch(e.Meta.ownerKey, e.Meta.ownerName, e.Meta.gx, e.Meta.gy, e.Items, e.FirstAt, e.FlushAt));
        }
        return ready;
    }

    public void Clear() => _inner.Clear();
}

public static class AIGravePickupNotice
{
    public static List<KeyValuePair<string, int>> SortedPositiveItems(IReadOnlyDictionary<string, int> items)
    {
        var entries = new List<KeyValuePair<string, int>>();
        if (items != null)
        {
            foreach (var kv in items)
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0) entries.Add(kv);
        }
        entries.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
        return entries;
    }

    public static string FormatItemList(IList<KeyValuePair<string, int>> entries, int maxListed = GravePickupCoalescer.MaxListedItems)
    {
        if (entries == null || entries.Count == 0) return "";
        int totalKinds = entries.Count;
        int shown = Math.Min(totalKinds, maxListed);
        var sb = new StringBuilder();
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) sb.Append(", ");
            int count = entries[i].Value;
            sb.Append(entries[i].Key).Append(' ').Append(count);
        }
        if (totalKinds > shown)
        {
            int rest = totalKinds - shown;
            sb.Append(" 외 ").Append(rest).Append('종');
        }
        return sb.ToString();
    }

    public static string FormatEventText(string ownerName, int graveX, int graveY, IReadOnlyDictionary<string, int> items)
    {
        string who = string.IsNullOrEmpty(ownerName) ? "동료" : ownerName;
        var entries = SortedPositiveItems(items);
        int kinds = entries.Count;
        var sb = new StringBuilder();
        sb.Append(who).Append(" 무덤(")
          .Append(graveX.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append(graveY.ToString(CultureInfo.InvariantCulture))
          .Append(")에서 떨어진 물건 ")
          .Append(kinds)
          .Append("종을 주움: ")
          .Append(FormatItemList(entries));
        return sb.ToString();
    }

    public static bool ShouldLightweightWake(bool joined, bool upperOff, bool testHeld, bool watching,
        bool inCombat, bool hasDelivery, bool inboxHasPending)
        => joined && !upperOff && !testHeld && watching && !inCombat && !hasDelivery && !inboxHasPending;
}
