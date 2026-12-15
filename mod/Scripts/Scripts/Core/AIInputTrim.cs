// A running skill keeps its original goal and run number when a new goal is set.
public static class AIExecLabel
{
    public static string Head(int execGoalRev, string execGoalText, int run, int goalRevNow, string goalTextNow)
        => execGoalRev == goalRevNow ? $"[현재 목표 {execGoalText}, 목표 세대 {execGoalRev}, 실행 {run}]"
            : $"[현재 목표 {goalTextNow}, 목표 세대 {goalRevNow} — 실행 {run}은(는) 앞 목표 '{execGoalText}'(목표 세대 {execGoalRev}) 때 시작해 이어지는 중]";
}

public static class AIInputTrim
{
    // 검수 작은 것 8: a per-build log line is written only when what it says changes. The numbers aside (distances and
    // tiles that move with every step: AICandidateAssembler.FailShape), so the same blocked enemy walking about is one
    // line; "" (nothing to say) resets it, so the same note coming back is written again. Returns whether to write.
    public static bool LogChanged(ref string last, string now)
    {
        string shape = string.IsNullOrEmpty(now) ? "" : AICandidateAssembler.FailShape(now);
        if (shape == last) return false;
        last = shape;
        return shape != "";
    }
}
