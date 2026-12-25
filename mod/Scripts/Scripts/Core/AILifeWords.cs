// AILifeWords — the life list's codes (branch, mode, result stage, place selector) in the game's words, for the report
// texts the upper LLM reads (life_observation and the repeated-failure event).
// The codes themselves stay as they are in the cursor, the selections and the code that compares them; only the words
// change. A code this table does not know is said as it is (never blank). Unity-free (core-tests LW).
using System;
using System.Collections.Generic;
using System.Globalization;

public static class AILifeWords
{
    public static string Branch(string branch)
    {
        switch (branch ?? "")
        {
            case "craft": return "제작"; case "cook": return "요리"; case "farm": return "농사";
            case "inventory": return "보관/꺼내기"; case "maintenance": return "장비 정비"; case "rest": return "휴식";
            default: return branch ?? "";
        }
    }
    // the known modes of each branch (core-tests LW checks every one gives no English key)
    public static readonly (string branch, string mode, string words)[] Modes = {
        ("farm", "hoe", "일구기"), ("farm", "plant", "씨앗 심기"), ("farm", "water", "물 주기"), ("farm", "fill", "물뿌리개에 물 채우기"), ("farm", "harvest", "거두기"),
        ("cook", "put", "솥에 재료 넣기"), ("cook", "fill", "솥의 빈 입력 칸 채우기"), ("cook", "clear", "솥 입력 칸 비우기"), ("cook", "clearout", "솥 입력 칸 비우기"),
        ("cook", "take", "완성 접시 꺼내기"), ("cook", "wait", "요리 기다리기"),
        ("inventory", "store", "상자에 넣기"), ("inventory", "take", "상자에서 꺼내기"),
        ("maintenance", "repair", "수리"), ("maintenance", "reinforce", "강화"), ("maintenance", "upgrade", "업그레이드"), ("maintenance", "recover", "맡긴 장비 되찾기"),
        ("maintenance", "salvage", "분해"), ("maintenance", "salvage_return", "분해대에 넣은 것 되찾기"),
    };
    public static string Mode(string branch, string mode)
    {
        foreach (var m in Modes) if (m.branch == (branch ?? "") && m.mode == (mode ?? "")) return m.words;
        return mode ?? "";
    }
    // the result stage codes of the life executions (AIFarm, AIBed, AICook); the stages already in Korean pass as they are
    public static readonly (string code, string words)[] Stages = {
        ("changed_tiles", "칸 상태가 바뀐 것으로 셈"), ("harvested_tiles_and_main_inventory", "거둔 칸과 가방에 받은 것으로 셈"),
        ("not_asleep", "잠들지 않음"), ("asleep", "잠듦 확인"),
        ("unconfirmed", "확인 전"), ("inserted", "솥에 넣음 확인"), ("received", "꺼내 가방에 받음 확인"),
    };
    public static string Stage(string code)
    {
        foreach (var s in Stages) if (s.code == (code ?? "")) return s.words;
        return code ?? "";
    }
    // a place selector: rect:x1,y1,x2,y2 → "(x1,y1)~(x2,y2) 범위", tile:x,y → "(x,y) 칸", farm → "내 밭", base → "본 기지";
    // the others (station:…@x,y, chest:x,y, pot:…, area:…) are identifiers the answers use as they are
    public static string Where(string where)
    {
        string w = where ?? "";
        if (w == "farm") return "내 밭";
        if (w == "base") return "본 기지";
        if (w.StartsWith("rect:", StringComparison.Ordinal))
        {
            var n = Ints(w.Substring(5));
            if (n != null && n.Length == 4) return $"({Math.Min(n[0], n[2])},{Math.Min(n[1], n[3])})~({Math.Max(n[0], n[2])},{Math.Max(n[1], n[3])}) 범위";
        }
        if (w.StartsWith("tile:", StringComparison.Ordinal))
        {
            var n = Ints(w.Substring(5));
            if (n != null && n.Length == 2) return $"({n[0]},{n[1]}) 칸";
        }
        return w;
    }
    static int[] Ints(string s)
    {
        var parts = s.Split(',');
        var r = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out r[i])) return null;
        return r;
    }
    public static string ItemName(string item)
    {
        string x = item ?? ""; int at = x.IndexOf("#v", StringComparison.Ordinal);
        return at < 0 ? x : x.Substring(0, at);
    }
    static List<string> RunParts(string branch, string mode, string item, string where)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrEmpty(branch)) parts.Add(Branch(branch));
        if (!string.IsNullOrEmpty(mode)) parts.Add(Mode(branch, mode));
        if (!string.IsNullOrEmpty(item)) parts.Add(ItemName(item));
        if (!string.IsNullOrEmpty(where)) parts.Add(Where(where));
        return parts;
    }
    // the life list's place (an open cursor): "농사 > 일구기 > (19,7)~(22,9) 범위"; the root: "맨 위(갈래 고르기 전)"
    public static string Path(string branch, string mode, string item, string second, string where, int slot)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(branch)) parts.Add(Branch(branch));
        if (!string.IsNullOrEmpty(mode)) parts.Add(Mode(branch, mode));
        if (!string.IsNullOrEmpty(item)) parts.Add(ItemName(item));
        if (!string.IsNullOrEmpty(second)) parts.Add(ItemName(second));
        if (!string.IsNullOrEmpty(where)) parts.Add(Where(where));
        if (slot >= 0) parts.Add($"가방 칸 {slot}");
        return parts.Count == 0 ? "맨 위(갈래 고르기 전)" : string.Join(" > ", parts);
    }
    // a chosen life execution in words: "'밭 일구기'(농사 · 일구기 · (19,7)~(22,9) 범위)"
    public static string Run(string skillName, string branch, string mode, string item, string where)
    {
        var parts = RunParts(branch, mode, item, where);
        return $"'{skillName}'" + (parts.Count == 0 ? "" : "(" + string.Join(" · ", parts) + ")");
    }
    public static string RepeatFailureText(string skillName, string branch, string mode, string item, string where, string sameReason, int repeats)
        => $"{Run(skillName, branch, mode, item, where)} 실행이 같은 이유({sameReason ?? ""})로 {repeats}번 연달아 실패함";
    public static string RepeatFailureText(LifeRepeatFailureFact fact)
        => fact == null ? "" : RepeatFailureText(fact.SkillName, fact.Branch, fact.Mode, fact.Item, fact.Where, fact.SameReason, fact.Repeats);
    public static bool RepeatDisplayEquals(LifeRepeatFailureFact a, LifeRepeatFailureFact b)
    {
        if (a == null || b == null) return false;
        if (a.Repeats != b.Repeats
            || !StringComparer.Ordinal.Equals(a.SkillName, b.SkillName)
            || !StringComparer.Ordinal.Equals(a.SameReason, b.SameReason))
            return false;
        var pa = RunParts(a.Branch, a.Mode, a.Item, a.Where);
        var pb = RunParts(b.Branch, b.Mode, b.Item, b.Where);
        if (pa.Count != pb.Count) return false;
        for (int i = 0; i < pa.Count; i++)
            if (!StringComparer.Ordinal.Equals(pa[i], pb[i])) return false;
        return true;
    }
    // what one unit of work is called in a branch's result
    public static string Unit(string branch) => branch == "farm" ? "칸" : branch == "maintenance" || branch == "rest" ? "번" : "개";
    // the last life execution's result: whose request it counts for and what it did. matchesGoal false: a separate action
    // whose work does not count for the goal (no goal request nor remainder said)
    public static string Result(string branch, string mode, bool matchesGoal, int goalCount, int tried, int work, int received, int left, string stage)
    {
        string u = Unit(branch), st = Stage(stage);
        // the way the work was counted belongs to the whole result: said with its head
        string head = $"{Branch(branch)} · {Mode(branch, mode)} 결과{(string.IsNullOrEmpty(st) ? "" : $"({st})")}: ";
        string mid = $"이번 실행이 시도한 {tried}{u} / 일이 된 것으로 확인한 {work}{u} / 가방에 받은 것 {received}개";
        if (!matchesGoal) return head + "목표 밖의 따로 한 실행(목표 진척에 셈하지 않음) / " + mid;
        if (left < 0) return head + mid;
        if (goalCount <= 0) return head + "목표에 정한 수 없음 / " + mid;
        return head + $"목표 요청 {goalCount}{u} / " + mid + $" / 목표에 남은 {left}{u}";
    }
}
