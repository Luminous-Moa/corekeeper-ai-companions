// Pure walk-step rules: walk status, hard timeout policy, door-aware arrival, and BaseDig end classification.
using System;

public enum WalkStatus { Moving, Arrived, Failed }

public readonly struct StallPolicy
{
    public readonly float HardTimeoutSeconds;
    public readonly string TimeoutReason;
    public readonly string TimeoutReasonShape;

    public StallPolicy(float hardTimeoutSeconds, string timeoutReason = null, string timeoutReasonShape = null)
    {
        HardTimeoutSeconds = hardTimeoutSeconds > 0f ? hardTimeoutSeconds : 0f;
        TimeoutReason = !string.IsNullOrEmpty(timeoutReason)
            ? timeoutReason
            : HardTimeoutSeconds > 0f ? $"{(int)Math.Round(HardTimeoutSeconds)}초 안에 못 감" : "시간 초과";
        TimeoutReasonShape = !string.IsNullOrEmpty(timeoutReasonShape)
            ? timeoutReasonShape
            : !string.IsNullOrEmpty(timeoutReason)
                ? timeoutReason
                : HardTimeoutSeconds > 0f ? "#초 안에 못 감" : "시간 초과";
    }

    public bool HasHardTimeout => HardTimeoutSeconds > 0f;
    public static readonly StallPolicy Default = default;
    public static StallPolicy HardSeconds(float seconds, string reason = null, string reasonShape = null) => new StallPolicy(seconds, reason, reasonShape);
}

public enum BaseDigJobEnd { StillOpen, DoneOrSeal, StoppedSkipped, StoppedOther }

public readonly struct BaseDigResult
{
    public readonly bool Failed;
    public readonly bool CarryWalk;
    public readonly string Reason;

    public BaseDigResult(bool failed, bool carryWalk, string reason)
    {
        Failed = failed;
        CarryWalk = carryWalk;
        Reason = reason ?? "";
    }
}

public static class AIWalkStepRules
{
    // Arrival is allowed once reached, unless an active door step holds the door open without bypass.
    public static bool CanArrive(bool reached, bool holdsDoor, bool bypassDoorWait = false)
        => reached && (!holdsDoor || bypassDoorWait);

    // Strictly greater than the configured limit triggers the hard timeout.
    public static bool HardTimeoutReached(in StallPolicy policy, float elapsedSeconds)
        => policy.HasHardTimeout && elapsedSeconds > policy.HardTimeoutSeconds;

    // Drops a skill's frame input when that skill was stopped, replaced, or transitioned into/out of a closing tail before Emit.
    public static bool ShouldDropFrameInput(bool hadSkill, bool sameSkill, bool running, bool tailBefore, bool tailAfter)
        => hadSkill && (!sameSkill || !running || tailBefore != tailAfter);

    // Classifies whether a child walk failure belongs to walk/route failure (including Tunnel plan failures) vs non-walk execution failure.
    public static bool IsErrandWalkFailure(bool walkOwnsReason, SkillEnd end, WalkStop stop)
        => walkOwnsReason || AIOutcomes.NoPath(end) || stop != WalkStop.None;

    // Maps a BasePlanDig job's current state into BaseDigJobEnd for outcome classification.
    public static BaseDigJobEnd JobEndOf(bool open, string phase, string state, string stopWhy)
    {
        if (open && phase == "dig") return BaseDigJobEnd.StillOpen;
        if (state == "stopped")
            return stopWhy == "skipped" ? BaseDigJobEnd.StoppedSkipped : BaseDigJobEnd.StoppedOther;
        if (state == "done" || (open && phase != "dig")) return BaseDigJobEnd.DoneOrSeal;
        return BaseDigJobEnd.StoppedOther;
    }

    // Formats the 6-tile turn limit summary separating direct digs from already-open tiles.
    public static string TurnLimitText(int dugByMe, int done)
        => dugByMe == done ? $"한 차례 {dugByMe}칸 캠"
            : dugByMe > 0 ? $"한 차례 {dugByMe}칸 캠 · 이미 열린 {done - dugByMe}칸 정리"
            : $"이미 열린 {done}칸 정리";

    // Classifies BaseDig completion from direct digs, walk failures, and job end state.
    public static BaseDigResult BaseDigOutcome(int dugByMe, bool hadWalkFail, BaseDigJobEnd jobEnd,
        string nextWhy, string lastWalkReason, bool waitingOnly = true)
    {
        string why = nextWhy ?? "";
        string walkWhy = lastWalkReason ?? "";

        if (dugByMe <= 0)
        {
            if (hadWalkFail)
                return new BaseDigResult(true, true, walkWhy);
            if (jobEnd == BaseDigJobEnd.StoppedSkipped)
                return new BaseDigResult(true, false, "캐지 못하고 일감 중단(전부 보호·건너뜀)");
            if (jobEnd == BaseDigJobEnd.DoneOrSeal)
                return new BaseDigResult(false, false, "일감 끝(이미 열려 완료)");
            if (jobEnd == BaseDigJobEnd.StillOpen)
                return new BaseDigResult(false, false, waitingOnly && why == "지금 캘 칸 없음" ? "지금 캘 칸 없음(보류·대기 중)" : why);
            return new BaseDigResult(false, false, why);
        }

        if (hadWalkFail)
            return new BaseDigResult(false, false, $"{dugByMe}칸 캠 · 나머지 막힘({walkWhy})");

        if (jobEnd == BaseDigJobEnd.StillOpen && waitingOnly && why == "지금 캘 칸 없음")
            return new BaseDigResult(false, false, "지금 캘 칸 없음(보류·대기 중)");

        return new BaseDigResult(false, false, why);
    }
}
