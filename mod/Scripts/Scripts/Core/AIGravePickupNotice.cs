// Pure rules for coalescing and reporting items picked up from another player's grave.
// Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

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
    public const float CoalesceSeconds = 1.8f;
    public const float MaxWindowSeconds = 3.0f;
    public const int MaxListedItems = 12;

    private sealed class Bucket
    {
        public string OwnerKey;
        public string OwnerName;
        public int GraveX;
        public int GraveY;
        public readonly Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
        public float FirstAt;
        public float FlushAt;
    }

    private readonly Dictionary<(string ownerKey, int gx, int gy), Bucket> _buckets =
        new Dictionary<(string ownerKey, int gx, int gy), Bucket>();

    public bool HasPending => _buckets.Count > 0;

    public void Add(string ownerKey, string ownerName, int graveX, int graveY, IDictionary<string, int> items, float now)
    {
        if (items == null || items.Count == 0) return;
        string ok = ownerKey ?? "";
        string on = string.IsNullOrEmpty(ownerName) ? "동료" : ownerName;
        var key = (ok, graveX, graveY);
        Bucket b = null;
        bool added = false;
        foreach (var kv in items)
        {
            if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
            if (b == null && !_buckets.TryGetValue(key, out b))
            {
                b = new Bucket
                {
                    OwnerKey = ok,
                    OwnerName = on,
                    GraveX = graveX,
                    GraveY = graveY,
                    FirstAt = now,
                    FlushAt = now + CoalesceSeconds,
                };
                _buckets[key] = b;
            }
            b.Items.TryGetValue(kv.Key, out int prev);
            b.Items[kv.Key] = prev + kv.Value;
            added = true;
        }
        if (added && b != null)
        {
            if (!string.IsNullOrEmpty(ownerName)) b.OwnerName = ownerName;
            b.FlushAt = Math.Min(b.FirstAt + MaxWindowSeconds, now + CoalesceSeconds);
        }
    }

    public List<GravePickupBatch> DrainReady(float now)
    {
        var ready = new List<GravePickupBatch>();
        if (_buckets.Count == 0) return ready;
        List<(string ownerKey, int gx, int gy)> keys = null;
        foreach (var kv in _buckets)
        {
            if (now >= kv.Value.FlushAt)
            {
                (keys ?? (keys = new List<(string, int, int)>())).Add(kv.Key);
            }
        }
        if (keys == null) return ready;
        var buckets = new List<Bucket>(keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            buckets.Add(_buckets[keys[i]]);
            _buckets.Remove(keys[i]);
        }
        buckets.Sort((a, b) =>
        {
            int c = a.FirstAt.CompareTo(b.FirstAt);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.OwnerKey, b.OwnerKey);
            if (c != 0) return c;
            c = a.GraveX.CompareTo(b.GraveX);
            return c != 0 ? c : a.GraveY.CompareTo(b.GraveY);
        });
        for (int i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            var copy = new Dictionary<string, int>(b.Items, StringComparer.Ordinal);
            ready.Add(new GravePickupBatch(b.OwnerKey, b.OwnerName, b.GraveX, b.GraveY,
                new ReadOnlyDictionary<string, int>(copy), b.FirstAt, b.FlushAt));
        }
        return ready;
    }

    public void Clear() => _buckets.Clear();
}

public static class AIGravePickupNotice
{
    public static string FormatEventText(string ownerName, int graveX, int graveY, IReadOnlyDictionary<string, int> items)
    {
        string who = string.IsNullOrEmpty(ownerName) ? "동료" : ownerName;
        var entries = new List<KeyValuePair<string, int>>();
        if (items != null)
        {
            foreach (var kv in items)
            {
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0)
                    entries.Add(kv);
            }
        }
        entries.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
        int totalKinds = entries.Count;
        int shown = Math.Min(totalKinds, GravePickupCoalescer.MaxListedItems);
        var sb = new StringBuilder();
        sb.Append(who).Append(" 무덤(")
          .Append(graveX.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append(graveY.ToString(CultureInfo.InvariantCulture))
          .Append(")에서 떨어진 물건 ")
          .Append(totalKinds.ToString(CultureInfo.InvariantCulture))
          .Append("종을 주움: ");
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(entries[i].Key).Append(' ').Append(entries[i].Value.ToString(CultureInfo.InvariantCulture));
        }
        if (totalKinds > shown)
            sb.Append(" 외 ").Append((totalKinds - shown).ToString(CultureInfo.InvariantCulture)).Append('종');
        return sb.ToString();
    }

    public static bool ShouldLightweightWake(bool joined, bool upperOff, bool testHeld, bool watching,
        bool inCombat, bool hasDelivery, bool inboxHasPending)
        => joined && !upperOff && !testHeld && watching && !inCombat && !hasDelivery && !inboxHasPending;
}
