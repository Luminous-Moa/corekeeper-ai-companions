// Unity-free rules for script picks, idle work and motion boundaries.
using System;

public enum AnswerOutcome { StaleContinue, Continue, ApplyNow, Hold }

public static class AIRunGate
{
    public static bool IdleHold(bool running, bool noGoal, bool inCombat, bool emergency,
        bool issuePending, bool idleWork, bool debtReady)
        => !running && noGoal && !inCombat && !emergency && !issuePending && !idleWork && !debtReady;

    // The measured-step completion check (AIGoals.CheckDone) runs every GoalCheckSeconds; D12 (2026-11-09): a skill end
    // sets the last check to GoalCheckNow so the next brain tick checks before the next pick.
    public const float GoalCheckSeconds = 0.5f;
    public const float GoalCheckNow = float.NegativeInfinity;
    public static bool GoalCheckDue(float now, float lastCheck) => now - lastCheck >= GoalCheckSeconds;

    // Aligns normal-period goal completion checks to per-member phase slots while preserving immediate checks.
    public static float StaggeredCheckMark(float now, float prevLastCheck, int slotIndex, int slotCount)
    {
        if (slotCount <= 1 || slotIndex < 0 || float.IsInfinity(prevLastCheck)) return now;
        double period = GoalCheckSeconds;
        double phase = (slotIndex % slotCount) * period / slotCount;
        double nextDue = Math.Ceiling((now + period * 0.5 - phase) / period) * period + phase;
        return (float)(nextDue - period);
    }

    // D11 (2026-11-09 1st run t364.6-503.4: 70 calls, 51 of them a 2 s wait, 40 calls a minute, the host standing): under a
    // follow goal with the host near and standing, "wait" is a watch by the host. It ends when the host moves more than
    // HostWatchMoveTiles from where it stood (the follow is asked at once) or after HostWatchSeconds. Enemies, a health
    // drop, a new order or plan still ask while it runs (the running-skill triggers). 10 s: one call per ~10 s instead of
    // one per ~1.5 s while nothing happens, and a moving host is never waited out (its move ends the watch). The near
    // distance is the follow option's: a host within FollowNearTiles gets no follow option.
    public const float HostWatchSeconds = 10f, HostWatchMoveTiles = 1.5f, FollowNearTiles = 3f;
    public static bool HostWatch(bool followGoal, bool hostSeen, float hostDist) => followGoal && hostSeen && hostDist <= FollowNearTiles;
    // why the watch ends now, or null: the host moved from its start (dx, dy) / is gone / the time is up
    public static string HostWatchEnd(bool hostThere, float dx, float dy, float elapsed)
    {
        if (!hostThere) return "호스트가 보이지 않음";
        float d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d > HostWatchMoveTiles) return $"호스트가 움직임({d:F1}칸)";
        return elapsed >= HostWatchSeconds ? $"{HostWatchSeconds:F0}초 기다림(호스트 그대로)" : null;
    }

    public static bool IsShort(string kind) => kind == "stop_action" || kind == "finish_goal";
    public static bool IsMoveKind(string kind) => kind == "away" || kind == "retreat" || kind == "explore" || kind == "dig" || kind == "follow";

    // A "continue" pick built while run `answerRun` was going: null when it still applies, else why not.
    public static string ContinueStale(int answerRun, bool curRunning, int curRun, string answerKey, string curKey)
    {
        if (!curRunning) return answerRun > 0 ? $"계속하라던 실행 #{answerRun}이 이미 끝남" : "계속할 기술이 이미 끝남";
        if (answerRun > 0 && curRun != answerRun) return $"계속하라던 실행이 이미 바뀜(#{answerRun}→#{curRun}{(answerKey == curKey ? ", 같은 키의 새 실행" : "")})";
        return null;
    }

    public static AnswerOutcome Decide(string kind, string key, int answerRun, bool curRunning, int curRun, string curKey, bool atBoundary, bool emergency)
    {
        if (kind == "continue") return ContinueStale(answerRun, curRunning, curRun, key, curKey) == null ? AnswerOutcome.Continue : AnswerOutcome.StaleContinue;
        if (curRunning && !string.IsNullOrEmpty(key) && key == curKey) return AnswerOutcome.Continue;   // the same action: keep it, no restart
        if (!curRunning) return AnswerOutcome.ApplyNow;
        if (IsShort(kind)) return AnswerOutcome.ApplyNow;
        if (emergency || atBoundary) return AnswerOutcome.ApplyNow;
        return AnswerOutcome.Hold;
    }

    // Does an older waiting switch survive this pick? Only a stale continuation leaves it intact.
    public static bool HeldSurvives(AnswerOutcome o) => o == AnswerOutcome.StaleContinue;

    // When a waiting (held) switch starts by itself: nothing runs -> "idle", at the motion boundary -> "boundary", after
    // maxHold seconds -> "timeout", else it keeps waiting (null). AIBrain.TryApplyHeld.
    public static string HeldApplyNow(bool running, bool atBoundary, float heldFor, float maxHold)
        => !running ? "idle" : atBoundary ? "boundary" : heldFor > maxHold ? "timeout" : null;

    public static string SwitchClass(string how, bool atBoundary)
        => how == "emergency" ? "emergency" : how == "short" ? "short" : !atBoundary ? "mid" : "boundary";

    public static bool SimilarMove(bool fromMove, string toKind, string how) => fromMove && IsMoveKind(toKind) && how != "short";
    public static bool ShortMove(bool fromMove, string toKind, string how) => fromMove && IsMoveKind(toKind) && how == "short";

    // Review (memo AITargetEnd.How): a kill only when the death is seen — the health component is read and at or below 0.
    // A target that vanished, was disabled, is being destroyed without a readable health (hp -1 before), is not a kill.
    public static bool KilledSeen(bool exists, bool hasHealth, int hp) => exists && hasHealth && hp <= 0;
}
