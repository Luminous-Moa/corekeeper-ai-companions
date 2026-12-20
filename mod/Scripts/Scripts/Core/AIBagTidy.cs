// Kept settings and confirmed storage results for the upper AI.
using System;
using System.Collections.Generic;

public static partial class AIBagTidy
{
    public const int StoredChars = 150;
    public const int KeptChars = 200;
    public sealed class KeptRow { public string Item = ""; public int Keep; public int LeftMinutes; }
    public static string KeptRowText(KeptRow r) => $"{r.Item} {AIBagStash.ShortWords(r.Keep)}({Math.Max(1, r.LeftMinutes)}분)";
    public static string KeptLine(IReadOnlyList<KeptRow> rows, int cap)
    {
        if (rows == null || rows.Count == 0) return "";
        var parts = new List<string>(); int len = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            string t = KeptRowText(rows[i]); int add = (parts.Count > 0 ? 3 : 0) + t.Length;
            if (parts.Count > 0 && len + add + (i < rows.Count - 1 ? 8 : 0) > cap) return string.Join(" · ", parts) + $" 외 {rows.Count - i}가지";
            parts.Add(t); len += add;
        }
        return string.Join(" · ", parts);
    }
    public static string KeptJson(string line, Func<string, string> esc) => string.IsNullOrEmpty(line) ? "" : $"\"stash_kept\":\"{(esc == null ? line : esc(line))}\",";
    public const float SigSeconds = 1800f;

    // stored_special: "상자에 넣은 귀한 물건: <item> <n> → chest:<ID>@x,y · … (꺼내려면 take)", 150 chars at most ("" none)
    public static string StoredLine(IList<(string item, int n, string where)> found)
    {
        if (found == null || found.Count == 0) return "";
        const string head = "상자에 넣은 귀한 물건: ", tail = " (꺼내려면 take)";
        var parts = new List<string>(); int len = head.Length + tail.Length;
        foreach (var f in found)
        {
            string t = $"{f.item} {f.n} → {f.where}";
            if (parts.Count > 0 && len + 3 + t.Length > StoredChars) break;
            parts.Add(t); len += (parts.Count > 1 ? 3 : 0) + t.Length;
        }
        return head + string.Join(" · ", parts) + tail;
    }
    // the event of a stash answer (4-3): "stash: A 전부·B 1개 남김 받음 / C 거절(장비는 gear로)"
    public static string StashEvent(IList<(string item, int keep)> taken, IReadOnlyList<StashRefusal> refused)
    {
        var a = new List<string>(); if (taken != null) foreach (var t in taken) a.Add(t.keep == 0 ? $"{t.item} 전부" : t.keep < 0 ? $"{t.item} {AIBagStash.Words(t.keep)}" : $"{t.item} {t.keep}개 남김");
        var r = new List<string>(); if (refused != null) foreach (var x in refused) if (x != null) r.Add($"{x.RawKey} 거절({x.Why})");
        if (a.Count == 0 && r.Count == 0) return null;
        return "stash: " + (a.Count > 0 ? string.Join("·", a) + " 받음" : "") + (a.Count > 0 && r.Count > 0 ? " / " : "") + string.Join(", ", r);
    }
}

public enum StashRefuseKind { BadForm = 1, OverAnswerMax = 2, Gear = 3, OverLedgerMax = 4 }

// One stash entry an answer had refused: the key as written, why, and the limit it went past (the two Over kinds).
public sealed class StashRefusal
{
    public string RawKey { get; }
    public StashRefuseKind Kind { get; }
    public int Limit { get; }

    public StashRefusal(string rawKey, StashRefuseKind kind, int limit = 0)
    {
        RawKey = rawKey ?? "";
        Kind = kind;
        Limit = limit;
    }

    public string Why
    {
        get
        {
            switch (Kind)
            {
                case StashRefuseKind.BadForm: return "이름·값 꼴이 아님";
                case StashRefuseKind.Gear: return "장비는 gear로";
                case StashRefuseKind.OverAnswerMax:
                case StashRefuseKind.OverLedgerMax: return $"{Limit}개 넘음";
                default: return "";
            }
        }
    }
}
