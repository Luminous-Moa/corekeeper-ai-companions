using System;
using System.Collections.Generic;

// Immutable snapshot of a repeated life execution failure queued for upper handoff.
public sealed class LifeRepeatFailureFact
{
    public string SkillName { get; }
    public string Branch { get; }
    public string Mode { get; }
    public string Item { get; }
    public string Where { get; }
    public string SameReason { get; }
    public int Repeats { get; }
    public int GoalRev { get; }
    public int Run { get; }

    public LifeRepeatFailureFact(
        string skillName,
        string branch,
        string mode,
        string item,
        string where,
        string sameReason,
        int repeats,
        int goalRev,
        int run)
    {
        SkillName = skillName ?? "";
        Branch = branch ?? "";
        Mode = mode ?? "";
        Item = item ?? "";
        Where = where ?? "";
        SameReason = sameReason ?? "";
        Repeats = repeats;
        GoalRev = goalRev;
        Run = run;
    }

    public bool IsEmpty => Repeats <= 0 || (string.IsNullOrEmpty(SkillName) && string.IsNullOrEmpty(SameReason));

    public bool DisplayEquals(LifeRepeatFailureFact other)
        => AILifeWords.RepeatDisplayEquals(this, other);
}

// Repeated life execution failures awaiting the next handoff, oldest first.
public sealed class PendingReports
{
    public const int Max = 4;
    private readonly List<LifeRepeatFailureFact> items = new List<LifeRepeatFailureFact>();
    public int Count => items.Count;
    public void Add(LifeRepeatFailureFact fact)
    {
        if (fact == null || fact.IsEmpty || items.Exists(x => x.DisplayEquals(fact))) return;
        if (items.Count >= Max) items.RemoveAt(0);
        items.Add(fact);
    }
    public List<LifeRepeatFailureFact> TakeAll()
    {
        var all = new List<LifeRepeatFailureFact>(items);
        items.Clear();
        return all;
    }
}
