// AIExtraGoals — the upper LLM's secondary goals and its adjustments of the current step (2026-11-08, session
// 코어키퍼-AI-캐릭터, work/2026-11/2026-11-08-목표계층-선택지정리/design.md). Unity-free (Tools/core-tests, group EG).
//
// User decisions: the upper LLM sets secondary goals and extra farming from the base resources it remembers and the next
// growth step; the field model never completes a step; at the periodic call the upper LLM says whether farming goes on
// (step.count) or stops (step.stop) and may change the secondary goals (extra). No cap on the number of secondary goals
// or on any quantity: only positive integers and known items are checked.
using System;
using System.Collections.Generic;
using System.Text;

public sealed class ExtraGoal
{
    public string Item;   // ObjectID name
    public int Count;     // wanted in the bag
    public string Why = "";
    public bool Filled;   // the bag reached Count once; stays until the upper LLM changes the list
}

public struct ExtraGoalView
{
    public string Item;
    public int Count, Have;
    public bool Filled;
    public string Why;
}

// One character's secondary goals. A secondary goal never completes the current step.
public sealed class AIExtraGoalList
{
    private readonly List<ExtraGoal> _items = new List<ExtraGoal>();
    public IReadOnlyList<ExtraGoal> Items => _items;
    public int Count => _items.Count;
    public void Clear() => _items.Clear();

    // Replace the whole list (the answer's "extra"; an empty list clears). A goal sent again with the same item and count
    // keeps its filled mark; a changed count starts unfilled. Returns a short change note ("" when nothing changed).
    public string Replace(List<ExtraGoal> next)
    {
        next = next ?? new List<ExtraGoal>();
        string before = Text(), after;
        var old = new List<ExtraGoal>(_items);
        _items.Clear();
        foreach (var g in next)
        {
            var same = old.Find(o => o.Item == g.Item && o.Count == g.Count);
            _items.Add(new ExtraGoal { Item = g.Item, Count = g.Count, Why = g.Why ?? "", Filled = same != null && same.Filled });
        }
        after = Text();
        return before == after ? "" : $"{(before == "" ? "없음" : before)} -> {(after == "" ? "없음" : after)}";
    }

    // The goals with what the bag holds now (have: item -> count in the bag). Reaching the count marks a goal filled.
    public List<ExtraGoalView> View(Func<string, int> have)
    {
        Fill(have);
        return Seen(have);
    }

    // Reaching the count marks a goal filled (have: item -> count in the bag).
    public void Fill(Func<string, int> have)
    {
        foreach (var g in _items)
            if ((have == null ? 0 : have(g.Item)) >= g.Count) g.Filled = true;
    }

    // The goals with what the bag holds now and their filled marks as they stand (reads only).
    public List<ExtraGoalView> Seen(Func<string, int> have)
    {
        var list = new List<ExtraGoalView>();
        foreach (var g in _items)
        {
            int n = have == null ? 0 : have(g.Item);
            list.Add(new ExtraGoalView { Item = g.Item, Count = g.Count, Have = n, Filled = g.Filled, Why = g.Why });
        }
        return list;
    }

    // The report's "extra": [{"item","count","have","filled","why"}] drawn from copied ExtraGoalView values.
    public static string RenderJson(IReadOnlyList<ExtraGoalView> views, Func<string, string> esc)
    {
        if (views == null || views.Count == 0) return "[]";
        var sb = new StringBuilder("[");
        for (int i = 0; i < views.Count; i++)
        {
            var v = views[i];
            if (i > 0) sb.Append(',');
            string item = v.Item ?? "", why = v.Why ?? "";
            string itemEsc = esc != null ? esc(item) : item;
            string whyEsc = esc != null ? esc(why) : why;
            sb.Append($"{{\"item\":\"{itemEsc}\",\"count\":{v.Count},\"have\":{v.Have},\"filled\":{(v.Filled ? "true" : "false")},\"why\":\"{whyEsc}\"}}");
        }
        return sb.Append(']').ToString();
    }

    // The report's "extra": [{"item","count","have","filled","why"}] (have: the bag now), read only — the report's Gather fills
    // the marks first (AIPlanner.ExtraFill).
    public string ReportJson(Func<string, int> have, Func<string, string> esc) => RenderJson(Seen(have), esc);

    public string Text()
    {
        var parts = new List<string>();
        foreach (var g in _items) parts.Add($"{g.Item} {g.Count}{(g.Filled ? "(채움)" : "")}");
        return string.Join(", ", parts);
    }

    // Keep the entries whose item is known and count positive; the others are named in `dropped`.
    public static List<ExtraGoal> Valid(List<ExtraGoal> next, Func<string, bool> known, out List<ExtraDrop> dropped)
        => Valid(next, known == null ? (Func<string, string>)null : it => known(it) ? it : null, out dropped);

    // Review 작은 것 1 (2026-11-08): canonical(item) gives the ObjectID name of an alias ("copper", "구리", any case) or null
    // when unknown; the list stores the canonical name, so the field tags, the kept gathering and the remembered-ore
    // options (exact ObjectID-name comparisons) see an alias goal too. Duplicates are judged after the mapping.
    // dropped: the entries left out, in the answer's order.
    public static List<ExtraGoal> Valid(List<ExtraGoal> next, Func<string, string> canonical, out List<ExtraDrop> dropped)
    {
        var ok = new List<ExtraGoal>(); dropped = new List<ExtraDrop>();
        foreach (var g in next ?? new List<ExtraGoal>())
        {
            if (g == null || string.IsNullOrEmpty(g.Item)) { dropped.Add(new ExtraDrop(g?.Item, ExtraDropKind.NoItem, g?.Count ?? 0)); continue; }
            string name = canonical == null ? g.Item : canonical(g.Item);
            if (name == null) { dropped.Add(new ExtraDrop(g.Item, ExtraDropKind.UnknownItem, g.Count)); continue; }
            if (g.Count < 1) { dropped.Add(new ExtraDrop(g.Item, ExtraDropKind.BadCount, g.Count)); continue; }
            if (ok.Exists(o => o.Item == name)) { dropped.Add(new ExtraDrop(g.Item, ExtraDropKind.Duplicate, g.Count)); continue; }
            ok.Add(new ExtraGoal { Item = name, Count = g.Count, Why = g.Why ?? "", Filled = false });
        }
        return ok;
    }

    // The entries left out, as the model reads them: the item as written ("?" when there was none), "(중복)" after a duplicate.
    public static string DropText(IReadOnlyList<ExtraDrop> dropped)
    {
        if (dropped == null || dropped.Count == 0) return "";
        var parts = new string[dropped.Count];
        for (int i = 0; i < dropped.Count; i++) { var d = dropped[i]; parts[i] = d.Kind == ExtraDropKind.Duplicate ? d.Raw + "(중복)" : d.Raw ?? "?"; }
        return string.Join(", ", parts);
    }
}

public enum ExtraDropKind { NoItem, UnknownItem, BadCount, Duplicate }

// One entry of an answer's "extra" left out: the item as written (null: none), why, and its count.
public sealed class ExtraDrop
{
    public string Raw { get; }
    public ExtraDropKind Kind { get; }
    public int Count { get; }
    public ExtraDrop(string raw, ExtraDropKind kind, int count) { Raw = raw; Kind = kind; Count = count; }
}

// The answer's "step" on the current step (keep / ask only).
public static class AIStepRules
{
    // null when the new count can be taken. countable: a gather / craft step (its acquired amount is measured).
    // 목표 수 규칙 개정 3 (2026-11-12): a count at or below what is already had / acquired is taken — the program completes
    // the step then (as for total); it is not refused. The host's explicit ceiling max_count still refuses.
    public static string CountCheck(bool real, bool countable, long acquired, int newCount, int maxCount)
    {
        if (!real) return "지금 단계가 없음";
        if (!countable) return "수량으로 끝나는 단계(gather·craft)가 아님";
        if (newCount < 1) return "count는 양의 정수여야 함";
        if (maxCount >= 0 && newCount > maxCount) return $"호스트가 정한 상한 max_count {maxCount}를 넘음";
        return null;
    }

    // "close" in the report: 2 or fewer left, or a fifth of the count or less.
    public static bool Close(long acquired, int count)
    {
        long left = count - acquired;
        return left > 0 && (left <= 2 || left * 5 <= count);
    }
}
