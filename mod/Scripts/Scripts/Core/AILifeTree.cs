// Life selection, selector and progress contracts. No game or Unity dependencies.
using System;
using System.Collections.Generic;
using System.Globalization;

public sealed class LifeSelection
{
    public string Branch = "", Mode = "", Item = "", Second = "", Where = "";
    public int Slot = -1, RequestedCount, OfferedCount, GoalRevision;
    public object Goal;
    public bool MatchesGoal;
    public string Identity => $"{Branch}|{Mode}|{Item}|{Second}|{Where}|{Slot}";
    public LifeSelection Copy() => (LifeSelection)MemberwiseClone();
}

// The selector rules shared by the life goal binding (AILife.Matches) and the goal's own fields.
public static class LifeGoalPath
{
    // A selector fits when either side is unspecified or the item names agree (a "#v<variation>" suffix aside).
    public static bool Selector(string selected, string specified)
    {
        string s = AILifeGoalForm.Text(selected) ?? "", p = AILifeGoalForm.Text(specified) ?? "";
        return p == "" || s == "" || Name(s) == Name(p);
    }
    private static string Name(string x) { int at = x.IndexOf("#v", StringComparison.Ordinal); return at < 0 ? x : x.Substring(0, at); }
    // The goal's own selectors: its life branch ("" none), mode (store/take for those goals), item, second and slot.
    public static bool Fits(LifeSelection q, string goalBranch, string goalMode, string goalItem, string goalSecond, int goalSlot)
        => q != null && !string.IsNullOrEmpty(goalBranch) && q.Branch == goalBranch
            && Selector(q.Mode, goalMode) && Selector(q.Item, goalItem) && Selector(q.Second, goalSecond)
            && !(goalSlot >= 0 && q.Slot >= 0 && goalSlot != q.Slot);
}

public interface ILifeResult
{
    int ConfirmedWork { get; }
    int ConfirmedReceived { get; }
    int RequestedWork { get; }
    string ResultStage { get; }
}

// Goal-owned counters, with run deduplication. The caller supplies the selection that actually ran.
public sealed class LifeProgress
{
    private object _goal;
    private int _revision;
    private readonly Dictionary<string, int> _work = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _received = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly HashSet<int> _runs = new HashSet<int>();
    public void Reset(object goal, int revision) { _goal = goal; _revision = revision; _work.Clear(); _received.Clear(); _runs.Clear(); }
    // Whether these counters belong to this goal object and revision.
    public bool IsFor(object goal, int revision) => ReferenceEquals(_goal, goal) && _revision == revision;
    public bool Record(int run, LifeSelection s, ILifeResult result)
    {
        if (s == null || result == null || !s.MatchesGoal || s.Goal == null || !ReferenceEquals(s.Goal, _goal) || s.GoalRevision != _revision || !_runs.Add(run)) return false;
        _work[s.Identity] = Work(s) + Math.Max(0, result.ConfirmedWork);
        _received[s.Identity] = Received(s) + Math.Max(0, result.ConfirmedReceived); return true;
    }
    public int Work(LifeSelection s) => s != null && _work.TryGetValue(s.Identity, out int n) ? n : 0;
    public int Received(LifeSelection s) => s != null && _received.TryGetValue(s.Identity, out int n) ? n : 0;
    public int Remaining(LifeSelection s, int count) => RemainingAfter(s, count, Work(s), Received(s));
    public static int RemainingAfter(LifeSelection s, int count, int work, int received)
    {
        int done = s.Branch == "cook" && s.Mode == "take" || s.Branch == "craft" ? received : work;
        return Math.Max(0, count - Math.Max(0, done));
    }
}

public static class AILifeGoalForm
{
    public const string InvalidSelector = "\u0001invalid-selector-type";
    // the farm where of a wrong form: the one error of Check whose cause is the where (the planner marks it place-bound)
    public const string FarmWhereForm = "농사 where는 farm, tile:x,y 또는 rect:x1,y1,x2,y2";
    public static string Text(string value) => string.IsNullOrEmpty(value) || value == "null" ? null : value;
    public static bool IsLife(string d) => d == "farm" || d == "cook" || d == "craft" || d == "store" || d == "take" || d == "maintain";
    public static int CountFor(string d, int count) => d == "maintain" ? AIMaintenanceRules.CountFor(count) : (d == "farm" || d == "cook" || d == "smelt") && count < 0 ? 0 : count;
    public static string Check(PlanStep s)
    {
        string mode = Text(s.Mode), second = Text(s.Second), item = Text(s.Item), where = Text(s.Where);
        if (mode == InvalidSelector || second == InvalidSelector) return "mode/second는 문자열이어야 함";
        if (s.Do == "maintain") return AIMaintenanceRules.Check(s);
        if (s.Do == "smelt") return AISmeltRules.Check(s);   // 2026-11-08 자동 가공: mode put / take, its own form
        if (s.Do == "explore")
        {
            if (second != null) return "탐험은 second를 받지 않음";
            if (mode != null && mode != "dig") return "알 수 없는 탐험 mode(dig만 지원)";
            return null;
        }
        if (!IsLife(s.Do)) return mode != null || second != null ? "mode/second는 생활 목표에서만 사용" : null;
        if (s.Do != "farm" && s.Do != "cook")
        {
            if (mode != null || second != null) return "이 생활 목표는 mode/second를 받지 않음";
            return s.Do == "craft" && where != null && where != "hand" && !Facility(where, "station") ? "제작 where는 hand 또는 station:<ID>@x,y" : null;
        }
        if (s.Count < -1 || s.Count == 0 || s.Count > int.MaxValue) return "생활 count는 지정하면 1..int.MaxValue 정수";
        if (s.Count > 0 && mode == null) return "생활 count에는 mode 지정 필요";
        if (s.Keep >= 0 || s.Slot >= 0) return "농사/요리는 keep/slot을 받지 않음";
        if (s.Do == "farm")
        {
            if (second != null) return "농사는 second를 받지 않음";
            if (mode != null && mode != "hoe" && mode != "plant" && mode != "water" && mode != "fill" && mode != "harvest") return "알 수 없는 농사 mode";
            if (mode == null && item != null) return "농사 item에는 구체 mode 지정 필요";
            if ((mode == "hoe" || mode == "fill") && item != null) return "hoe/fill은 item을 받지 않음";
            if (mode == "fill" && s.Count > 1) return "물 채우기 count는 1만 가능";
            if (where != null && where != "farm" && !TryFarmBounds(where, out _, out _, out _, out _)) return FarmWhereForm;
        }
        else
        {
            if (mode != null && mode != "put" && mode != "fill" && mode != "take" && mode != "wait") return "알 수 없는 요리 mode";
            if (second != null && mode != "put") return "요리 second는 put에서만 사용";
            if (mode == "wait" && (s.Count > 0 || item != null)) return "요리 wait은 count/item을 받지 않음";
            if (where != null && !Facility(where, "pot")) return "요리 where는 pot:<ID>@x,y";
        }
        return null;
    }
    public static bool Facility(string text, string prefix)
    {
        if (text == null || !text.StartsWith(prefix + ":", StringComparison.Ordinal)) return false;
        int at = text.IndexOf('@');
        return at > prefix.Length + 1 && Pair(text.Substring(at + 1), out _, out _);
    }
    private static bool Pair(string s, out int x, out int y) { x = y = 0; var p = s.Split(','); return p.Length == 2 && Integer(p[0], out x) && Integer(p[1], out y); }
    private static bool Integer(string s, out int value) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    public static bool TryFarmBounds(string where, out int x1, out int y1, out int x2, out int y2)
    {
        x1 = y1 = x2 = y2 = 0;
        if (where == null) return false;
        if (where.StartsWith("tile:", StringComparison.Ordinal)) { if (!Pair(where.Substring(5), out x1, out y1)) return false; x2 = x1; y2 = y1; return true; }
        if (!where.StartsWith("rect:", StringComparison.Ordinal)) return false;
        var p = where.Substring(5).Split(',');
        if (p.Length != 4 || !Integer(p[0], out int a) || !Integer(p[1], out int b) || !Integer(p[2], out int c) || !Integer(p[3], out int d)) return false;
        x1 = Math.Min(a, c); y1 = Math.Min(b, d); x2 = Math.Max(a, c); y2 = Math.Max(b, d); return true;
    }
    public static bool InFarmWhere(string where, int x, int y) => Text(where) == null || where == "farm" || TryFarmBounds(where, out int x1, out int y1, out int x2, out int y2) && x >= x1 && x <= x2 && y >= y1 && y <= y2;
    // farmdefect 7 (2026-11-16, base14g fhoe: 'farm rect:-78,33,-77,34 mode=hoe' stayed open after its 4 tiles, 15 SENDs
    // and an upper call per rect): a farm where that names a set of tiles (rect, region, tile) — not farm / none
    public static bool FarmArea(string where) => Text(where) != null && (where.StartsWith("rect:", StringComparison.Ordinal) || where.StartsWith("tile:", StringComparison.Ordinal) || where.StartsWith("region:", StringComparison.Ordinal));
    // a farm step with no count over such an area (hoe, plant, water, harvest): it ends when the area has nothing left to
    // do (AIFarm.GoalDone, Core AIFarmPlotOrder.AreaDone), so it is a measured step (AIGoals.CountlessLifeMode leaves it out).
    // fill (a water tile, not the field) and where farm / none stay the upper LLM's to end.
    public static bool FarmAreaStep(string mode, string where, int count)
        => count <= 0 && (mode == "hoe" || mode == "plant" || mode == "water" || mode == "harvest") && FarmArea(where);
    public static string TileHash(string text)
    {
        unchecked { uint hash = 2166136261; foreach (char c in text ?? "") { hash ^= c; hash *= 16777619; } return hash.ToString("x8", CultureInfo.InvariantCulture); }
    }
}
