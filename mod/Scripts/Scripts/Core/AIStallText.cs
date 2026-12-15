using System;
using System.Collections.Generic;

public static class AIStallText
{
    public const string NoProgressHead = "목표 진척 후보 없음.", SkippedLabel = " 지난 실패로 뺀 후보: ";

    private static string TrimSpaces(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int start = 0, end = s.Length - 1;
        while (start <= end && char.IsWhiteSpace(s[start])) start++;
        while (end >= start && char.IsWhiteSpace(s[end])) end--;
        if (start > end) return "";
        return start == 0 && end == s.Length - 1 ? s : s.Substring(start, end - start + 1);
    }

    // a step script's re-plan request's " / "-joined targets ("갈 수 없는 대상" · "갈 수 없는 곳") within maxChars: whole targets from
    // the first, the rest counted (" 외 n곳"); the first is always said
    public const int TargetsChars = 300;
    public static List<string> SplitTargets(string joined)
    {
        var l = new List<string>();
        foreach (var p in (joined ?? "").Split(new[] { " / " }, StringSplitOptions.None)) { string t = p.Trim(); if (t != "") l.Add(t); }
        return l;
    }
    public static string Targets(string joined, int maxChars = TargetsChars) => Targets(SplitTargets(joined), maxChars);
    public static string Targets(IReadOnlyList<string> items, int maxChars = TargetsChars)
    {
        var l = new List<string>();
        if (items != null)
        {
            for (int i = 0; i < items.Count; i++)
            {
                string t = TrimSpaces(items[i]);
                if (t != "") l.Add(t);
            }
        }
        if (l.Count == 0) return "";
        string S(int n) => string.Join(" / ", l.GetRange(0, n)) + (n < l.Count ? $" 외 {l.Count - n}곳" : "");
        int shown = l.Count; while (shown > 1 && S(shown).Length > maxChars) shown--;
        return S(shown);
    }
}
