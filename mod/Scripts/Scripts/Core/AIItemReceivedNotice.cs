// Pure rules for coalescing and formatting give-item receipt and third-party intercept events.
// Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;

public sealed class ItemReceivedBatch
{
    public string SenderKey { get; }
    public string SenderName { get; }
    public bool Intercepted { get; }
    public string IntendedName { get; }
    public IReadOnlyDictionary<string, int> Items { get; }
    public float FirstAt { get; }
    public float FlushAt { get; }

    public ItemReceivedBatch(string senderKey, string senderName, bool intercepted, string intendedName,
        IReadOnlyDictionary<string, int> items, float firstAt, float flushAt)
    {
        SenderKey = senderKey ?? "";
        SenderName = senderName ?? "";
        Intercepted = intercepted;
        IntendedName = intendedName ?? "";
        Items = items ?? new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal));
        FirstAt = firstAt;
        FlushAt = flushAt;
    }
}

public sealed class ItemReceivedCoalescer
{
    private readonly TimedItemCoalescer<(string senderKey, bool intercepted, string intendedName), (string senderKey, string senderName, bool intercepted, string intendedName)> _inner =
        new TimedItemCoalescer<(string senderKey, bool intercepted, string intendedName), (string senderKey, string senderName, bool intercepted, string intendedName)>();

    public bool HasPending => _inner.HasPending;

    public void Add(string senderKey, string senderName, string itemId, int count, float now, bool intercepted = false, string intendedName = "")
    {
        if (string.IsNullOrEmpty(itemId) || count <= 0) return;
        string sk = senderKey ?? "";
        string sn = string.IsNullOrEmpty(senderName) ? "동료" : senderName;
        string intended = intercepted ? (intendedName ?? "") : "";
        bool hasExplicitName = !string.IsNullOrEmpty(senderName);
        var single = new Dictionary<string, int>(1, StringComparer.Ordinal) { [itemId] = count };
        _inner.Add(
            (sk, intercepted, intended),
            (sk, sn, intercepted, intended),
            single,
            now,
            (prev, next) => hasExplicitName ? next : prev);
    }

    public List<ItemReceivedBatch> DrainReady(float now)
    {
        var entries = _inner.DrainReady(now, (a, b) =>
        {
            int c = a.FirstAt.CompareTo(b.FirstAt);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Meta.senderKey, b.Meta.senderKey);
            if (c != 0) return c;
            c = a.Meta.intercepted.CompareTo(b.Meta.intercepted);
            return c != 0 ? c : string.CompareOrdinal(a.Meta.intendedName, b.Meta.intendedName);
        });
        var ready = new List<ItemReceivedBatch>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            ready.Add(new ItemReceivedBatch(e.Meta.senderKey, e.Meta.senderName, e.Meta.intercepted, e.Meta.intendedName, e.Items, e.FirstAt, e.FlushAt));
        }
        return ready;
    }

    public void Clear() => _inner.Clear();
}

public static class AIItemReceivedNotice
{
    public static string FormatEventText(string senderName, bool intercepted, string intendedName, IReadOnlyDictionary<string, int> items)
    {
        var entries = AIGravePickupNotice.SortedPositiveItems(items);
        if (entries.Count == 0) return "";
        string who = string.IsNullOrEmpty(senderName) ? "동료" : senderName;
        string intended = string.IsNullOrEmpty(intendedName) ? "동료" : intendedName;
        if (!intercepted)
        {
            if (entries.Count == 1)
            {
                int singleCount = entries[0].Value;
                return $"{who}에게서 {entries[0].Key} {singleCount}개 건네받음";
            }
            int kinds = entries.Count;
            return new StringBuilder()
                .Append(who).Append("에게서 물건 ").Append(kinds).Append("종 건네받음: ")
                .Append(AIGravePickupNotice.FormatItemList(entries))
                .ToString();
        }
        if (entries.Count == 1)
        {
            int singleCount = entries[0].Value;
            return $"{who}이(가) {intended}에게 건넨 {entries[0].Key} {singleCount}개를 내가 대신 주움";
        }
        int interceptKinds = entries.Count;
        return new StringBuilder()
            .Append(who).Append("이(가) ").Append(intended).Append("에게 건넨 물건 ")
            .Append(interceptKinds).Append("종을 내가 대신 주움: ")
            .Append(AIGravePickupNotice.FormatItemList(entries))
            .ToString();
    }
}
