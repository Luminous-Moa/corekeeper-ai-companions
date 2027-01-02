using System;
using System.Collections.Generic;

public enum DestApproachCause
{
    None,
    Nothing,
    Rest,
    Stall,
    NoCloser,
    Reentry,
}

public struct DestApproachProbe
{
    public bool Eligible;
    public bool DirectNamed;
    public bool HasAlternative;
    public bool CanActNow;
    public bool WarpPreferred;
    public int RouteSteps;
    public (float Dist, float Seconds) WarpDirect;
    public bool RoutePartial;
    public int X;
    public int Y;
    public string Prefix;
    public string TargetLabel;
    public string TargetKey;
    public string RouteWhy;
    public string StationId;
    public bool WalkOnly;
}

public sealed class DestApproachKeyClock
{
    public float BestDist = -1f;
    public float NoCloserElapsed;
    public int NoProgressReentries;
    public bool HandedBackOnce;
}

public sealed class DestApproachState
{
    public int GoalRev = -1;
    public bool Active;
    public (float Dist, float Seconds) WarpDirect;
    public int X;
    public int Y;
    public string AreaId = "";
    public string Prefix = "";
    public string TargetLabel = "";
    public string TargetKey = "";
    public string RouteWhy = "";
    public string StationId = "";
    public bool WalkOnly;
    public readonly HashSet<string> ExhaustedKeys = new HashSet<string>(StringComparer.Ordinal);
    public readonly Dictionary<string, DestApproachKeyClock> KeyClocks = new Dictionary<string, DestApproachKeyClock>(StringComparer.Ordinal);
    public float LastTickAt = -1f;
    public bool WasAway;
    public bool HasPendingBlock;
    public int PendingBlockGoalRev = -1;
    public DestApproachBlock PendingBlock;

    private DestApproachKeyClock ActiveClock
        => !string.IsNullOrEmpty(TargetKey) && KeyClocks.TryGetValue(TargetKey, out var clock) ? clock : null;

    public float BestDist => ActiveClock != null ? ActiveClock.BestDist : -1f;
    public float NoCloserElapsed => ActiveClock != null ? ActiveClock.NoCloserElapsed : 0f;
    public int NoProgressReentries => ActiveClock != null ? ActiveClock.NoProgressReentries : 0;
    public bool HandedBackOnce => ActiveClock != null && ActiveClock.HandedBackOnce;

    public void Clear()
    {
        GoalRev = -1;
        Active = false;
        WarpDirect = default;
        X = 0;
        Y = 0;
        AreaId = "";
        Prefix = "";
        TargetLabel = "";
        TargetKey = "";
        RouteWhy = "";
        StationId = "";
        WalkOnly = false;
        ExhaustedKeys.Clear();
        KeyClocks.Clear();
        LastTickAt = -1f;
        WasAway = false;
        HasPendingBlock = false;
        PendingBlockGoalRev = -1;
        PendingBlock = default;
    }
}

public struct DestApproachBlock
{
    public (int id, int x, int y) WorkWay;
    public bool NoPathJudged;
    public string AreaId;
    public DestApproachCause Cause;
    public string Why;
    public int X;
    public int Y;
    public string TargetKey;
    public string TargetLabel;
    public string StationId;
    public float ElapsedSeconds;
    public float BestDist;
    public bool ToolShortConfirmed;
    public int ToolShortNeedDamage;
    public int TestedDamage;
    public (int x, int y)[] BlockTiles;
}

// Pure state-machine, exhaustion-clock, and reason-formatting rules for off-screen work destination approaches.
public static class AIDestApproachRules
{
    public const float DefaultNoCloserSeconds = 90f;
    public const float ProgressGainTiles = 2f;
    public const float MaxTickDt = 0.5f;
    public const int MaxNoProgressReentries = 3;

    static DestApproachKeyClock GetOrCreateClock(DestApproachState st, string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (!st.KeyClocks.TryGetValue(key, out var clock))
        {
            clock = new DestApproachKeyClock();
            st.KeyClocks[key] = clock;
        }
        return clock;
    }

    // Clears active steering latch and tick tracking while preserving goal revision, clocks, and exhausted keys.
    internal static void Deactivate(DestApproachState st)
    {
        if (st == null) return;
        st.Active = false;
        st.WarpDirect = default;
        st.LastTickAt = -1f;
        st.WasAway = false;
    }

    private enum ReentryOutcome { Progress, Deferred, Counted, Exhausted }

    // Advances a previously handed-back target's reentry counter or resets it when the character moved closer.
    private static ReentryOutcome TryAdvanceReentry(DestApproachState st, DestApproachKeyClock clock, string key, float distNow, bool replanPending)
    {
        if (distNow >= 0f && (clock.BestDist < 0f || distNow <= clock.BestDist - ProgressGainTiles))
        {
            clock.BestDist = distNow;
            clock.NoCloserElapsed = 0f;
            clock.NoProgressReentries = 0;
            clock.HandedBackOnce = false;
            return ReentryOutcome.Progress;
        }
        if (replanPending && clock.NoProgressReentries >= MaxNoProgressReentries)
        {
            return ReentryOutcome.Deferred;
        }
        clock.NoProgressReentries++;
        clock.HandedBackOnce = false;
        if (clock.NoProgressReentries > MaxNoProgressReentries)
        {
            st.ExhaustedKeys.Add(key);
            return ReentryOutcome.Exhausted;
        }
        return ReentryOutcome.Counted;
    }

    // Evaluates whether a planned route is usable for destination approach handback:
    // full routes are always usable; partial routes are usable only when reaching the window edge cleanly without being shut, no-closer, or near-front.
    public static bool CanUseApproachRoute(bool hasPlan, bool partial, bool shutLeg, bool noCloser, bool frontAtEdge, bool nearFront)
        => hasPlan && (!partial || (!noCloser && !shutLeg && frontAtEdge && !nearFront));

    // Evaluates whether a planned route is usable for direct movement execution:
    // accepts partial routes ending at the window edge or at an unseen frontier inside the window unless shut or no-closer.
    public static bool CanUseDirectMoveRoute(bool hasPlan, bool partial, bool shutLeg, bool noCloser, bool frontAtEdge, bool nearFront, bool frontUnseen)
        => hasPlan && (!partial || (!noCloser && !shutLeg && (frontAtEdge || frontUnseen)));

    // Formats the rejection reason when an approach route is missing or rejected by CanUseApproachRoute.
    public static string FormatRouteRejectWhy(bool hasPlan, bool noCloser, bool shutLeg, string frontWords, string fallbackWhy)
    {
        if (!hasPlan) return fallbackWhy ?? "";
        if (noCloser || shutLeg) return AIWayMemory.EnclosedWords(frontWords);
        if (!string.IsNullOrEmpty(frontWords)) return frontWords;
        return !string.IsNullOrEmpty(fallbackWhy) ? fallbackWhy : "목표 쪽 아는 땅 끝에서 경로 끊김";
    }

    // Classifies why an active or probed approach turned off for diagnostic logs.
    public static string OffReason(in DestApproachProbe p, bool reentryExhausted, bool alreadyExhausted)
    {
        if (reentryExhausted || alreadyExhausted) return "exhausted";
        if (!p.Eligible || string.IsNullOrEmpty(p.TargetKey)) return "ineligible";
        if (p.CanActNow) return "handback-act";
        if (p.RouteSteps >= 0) return "handback-route";
        if (!p.DirectNamed && p.HasAlternative) return "handback-alt";
        return "ineligible";
    }

    // Evaluates the approach latch once per build. Clears state immediately when the goal revision changes,
    // prioritizes handback over timeout/reentry, and tracks per-key progress clocks across alternations.
    public static bool BeginBuild(DestApproachState st, int goalRev, string areaId, in DestApproachProbe p, float distNow,
        out bool entered, out bool handedBack, out bool reentryExhausted, bool replanPending = false)
    {
        entered = false;
        handedBack = false;
        reentryExhausted = false;
        if (st == null) return false;

        if (st.GoalRev != goalRev)
        {
            st.Clear();
            st.GoalRev = goalRev;
        }

        string key = p.TargetKey ?? "";
        if (!p.Eligible || key == "")
        {
            Deactivate(st);
            return false;
        }

        if (st.ExhaustedKeys.Contains(key))
        {
            Deactivate(st);
            return false;
        }

        bool canHandback = p.CanActNow || (!p.WarpPreferred && (p.RouteSteps >= 0 || (!p.DirectNamed && p.HasAlternative)));
        if (canHandback)
        {
            if (st.Active)
            {
                var activeClock = GetOrCreateClock(st, st.TargetKey);
                if (activeClock != null) activeClock.HandedBackOnce = true;
                Deactivate(st);
                handedBack = true;
            }
            return false;
        }

        bool wasActive = st.Active;
        bool sameTarget = string.Equals(st.TargetKey, key, StringComparison.Ordinal);

        var clock = GetOrCreateClock(st, key);
        if (!wasActive || !sameTarget)
        {
            if (clock.HandedBackOnce)
            {
                var outcome = TryAdvanceReentry(st, clock, key, distNow, replanPending);
                if (outcome == ReentryOutcome.Deferred)
                {
                    // Defer reentry exhaustion while an upper replan is pending so the target is re-evaluated once the wait clears.
                    Deactivate(st);
                    return false;
                }
                if (outcome == ReentryOutcome.Exhausted)
                {
                    Deactivate(st);
                    reentryExhausted = true;
                    return false;
                }
            }
            st.LastTickAt = -1f;
            st.WasAway = false;
        }

        st.Active = true;
        st.AreaId = areaId ?? "";
        st.WarpDirect = p.WarpDirect;
        st.X = p.X;
        st.Y = p.Y;
        st.Prefix = p.Prefix ?? "";
        st.TargetLabel = p.TargetLabel ?? "";
        st.TargetKey = key;
        st.RouteWhy = p.RouteWhy ?? "";
        st.StationId = p.StationId ?? "";
        st.WalkOnly = wasActive && sameTarget ? (st.WalkOnly || p.WalkOnly) : p.WalkOnly;
        if (clock.BestDist < 0f && distNow >= 0f) clock.BestDist = distNow;

        entered = !wasActive || !sameTarget;
        return true;
    }

    // Request-driven activation entry for areas that request approach during candidate generation.
    // A rejected request preserves any currently active target and its clock intact.
    public static bool ActivateRequest(DestApproachState st, int goalRev, string areaId, in DestApproachProbe req, float distNow,
        out bool entered, out bool reentryExhausted, bool replanPending = false)
    {
        entered = false;
        reentryExhausted = false;
        if (st == null) return false;

        if (st.GoalRev != goalRev)
        {
            st.Clear();
            st.GoalRev = goalRev;
        }

        string key = req.TargetKey ?? "";
        if (key == "" || st.ExhaustedKeys.Contains(key))
            return false;

        bool wasActive = st.Active;
        bool sameTarget = string.Equals(st.TargetKey, key, StringComparison.Ordinal);
        var clock = GetOrCreateClock(st, key);

        if (!wasActive || !sameTarget)
        {
            if (clock.HandedBackOnce)
            {
                var outcome = TryAdvanceReentry(st, clock, key, distNow, replanPending);
                if (outcome == ReentryOutcome.Deferred)
                    return false;
                if (outcome == ReentryOutcome.Exhausted)
                {
                    reentryExhausted = true;
                    return false;
                }
            }
            st.LastTickAt = -1f;
            st.WasAway = false;
        }

        st.Active = true;
        st.AreaId = areaId ?? "";
        st.WarpDirect = req.WarpDirect;
        st.X = req.X;
        st.Y = req.Y;
        st.Prefix = req.Prefix ?? "";
        st.TargetLabel = req.TargetLabel ?? "";
        st.TargetKey = key;
        st.RouteWhy = req.RouteWhy ?? "";
        st.StationId = req.StationId ?? "";
        st.WalkOnly = wasActive && sameTarget ? (st.WalkOnly || req.WalkOnly) : req.WalkOnly;
        if (clock.BestDist < 0f && distNow >= 0f) clock.BestDist = distNow;

        entered = !wasActive || !sameTarget;
        return true;
    }

    // Explicit handback for request-only consumers without a probe, preserving same-generation exhaustion and clocks.
    public static bool Handback(DestApproachState st, int goalRev, string targetKey = null)
    {
        if (st == null || !st.Active || st.GoalRev != goalRev) return false;
        if (!string.IsNullOrEmpty(targetKey) && !string.Equals(st.TargetKey, targetKey, StringComparison.Ordinal))
            return false;
        var clock = GetOrCreateClock(st, st.TargetKey);
        if (clock != null) clock.HandedBackOnce = true;
        Deactivate(st);
        return true;
    }

    // Records an immediate handback for a target key whose errand failed on unseen terrain while a route is already available.
    // Returns false and exhausts targetKey when no-progress reentries exceed the limit (unless an upper replan is pending).
    public static bool RecordUnseenHandback(DestApproachState st, int goalRev, string targetKey, float distNow, bool replanPending = false)
    {
        if (st == null) return false;
        if (st.GoalRev != goalRev)
        {
            st.Clear();
            st.GoalRev = goalRev;
        }
        string key = targetKey ?? "";
        if (key == "" || st.ExhaustedKeys.Contains(key)) return false;

        var clock = GetOrCreateClock(st, key);
        if (distNow >= 0f && clock.BestDist >= 0f && distNow <= clock.BestDist - ProgressGainTiles)
        {
            clock.BestDist = distNow;
            clock.NoCloserElapsed = 0f;
            clock.NoProgressReentries = 0;
        }
        else if (replanPending && clock.NoProgressReentries >= MaxNoProgressReentries)
        {
            return false;
        }
        else
        {
            if (clock.BestDist < 0f && distNow >= 0f) clock.BestDist = distNow;
            clock.NoProgressReentries++;
        }
        clock.HandedBackOnce = true;

        if (clock.NoProgressReentries > MaxNoProgressReentries)
        {
            st.ExhaustedKeys.Add(key);
            clock.HandedBackOnce = false;
            if (string.Equals(st.TargetKey, key, StringComparison.Ordinal))
            {
                Deactivate(st);
            }
            return false;
        }
        return true;
    }

    // Advances the no-closer elapsed clock while approach is actively steering the character.
    public static void TickProgress(DestApproachState st, float distNow, float now, float gainTiles = ProgressGainTiles)
    {
        if (st == null || !st.Active)
        {
            if (st != null) st.LastTickAt = -1f;
            return;
        }
        var clock = GetOrCreateClock(st, st.TargetKey);
        if (clock == null)
        {
            st.LastTickAt = -1f;
            return;
        }
        float dt = st.LastTickAt < 0f ? 0f : Math.Min(MaxTickDt, Math.Max(0f, now - st.LastTickAt));
        st.LastTickAt = now;
        if (clock.BestDist < 0f || distNow <= clock.BestDist - gainTiles)
        {
            clock.BestDist = distNow;
            clock.NoCloserElapsed = 0f;
            clock.NoProgressReentries = 0;
        }
        else if (dt > 0f)
        {
            clock.NoCloserElapsed += dt;
        }
    }

    // Suspends the progress clock during combat, holds, or other non-approach intervals without clearing accumulated time.
    public static void Away(DestApproachState st)
    {
        if (st != null) st.LastTickAt = -1f;
    }

    // Resets the no-closer clock and reentry count after confirmed domain work progress.
    public static void NotifyProgress(DestApproachState st, string targetKey = null)
    {
        if (st == null) return;
        if (targetKey == null)
        {
            st.KeyClocks.Clear();
            return;
        }
        if (st.KeyClocks.TryGetValue(targetKey, out var clock))
        {
            clock.BestDist = -1f;
            clock.NoCloserElapsed = 0f;
            clock.NoProgressReentries = 0;
            clock.HandedBackOnce = false;
        }
    }

    public static bool IsNoCloserExhausted(DestApproachState st, float limitSeconds = DefaultNoCloserSeconds)
        => st != null && st.Active && st.BestDist >= 0f && st.NoCloserElapsed >= limitSeconds;

    // Marks the active target key exhausted for the remainder of the current goal revision.
    public static void MarkExhausted(DestApproachState st)
    {
        if (st == null) return;
        if (!string.IsNullOrEmpty(st.TargetKey))
        {
            st.ExhaustedKeys.Add(st.TargetKey);
            if (st.KeyClocks.TryGetValue(st.TargetKey, out var clock))
                clock.HandedBackOnce = false;
        }
        Deactivate(st);
    }

    // Strips any waiting tail first, rewrites the move prefix to the approach prefix, and appends blocked targets.
    public static string FormatBlockReason(string prefix, string replanReason, string targetLabel, int x, int y, string blockedTargets = "")
    {
        string head = string.IsNullOrWhiteSpace(prefix) ? "목적지 접근" : prefix.Trim();
        string label = string.IsNullOrWhiteSpace(targetLabel) ? $"({x},{y})" : targetLabel.Trim();
        string text = (replanReason ?? "").Trim();
        int tail = text.IndexOf(" 스크립트는 답을 기다리는 동안 ", StringComparison.Ordinal);
        if (tail >= 0) text = text.Substring(0, tail).TrimEnd();

        if (text.StartsWith("가기:", StringComparison.Ordinal))
            text = head + ":" + text.Substring("가기:".Length);
        else if (text.Length == 0)
            text = $"{head}: {label}까지 갈 길을 찾지 못함";
        else if (!text.StartsWith(head + ":", StringComparison.Ordinal))
            text = head + ": " + text;

        if (!string.IsNullOrWhiteSpace(blockedTargets))
            text += " 갈 수 없는 곳: " + blockedTargets.Trim();
        return text;
    }

    // Formats the standalone no-closer timeout reason without falling back to exploration text.
    public static string FormatNoCloserReason(string prefix, string targetLabel, int x, int y, float limitSeconds,
        float bestDist, float distNow, string blockedTargets = "")
    {
        string head = string.IsNullOrWhiteSpace(prefix) ? "목적지 접근" : prefix.Trim();
        string label = string.IsNullOrWhiteSpace(targetLabel) ? $"({x},{y})" : targetLabel.Trim();
        float best = bestDist >= 0f ? bestDist : 0f;
        float nowDist = distNow >= 0f ? distNow : 0f;
        string text = $"{head}: {label} 쪽으로 {(int)limitSeconds}초 동안 더 다가가지 못함(가장 가까웠던 {best:F0}칸, 지금 {nowDist:F0}칸)";
        if (!string.IsNullOrWhiteSpace(blockedTargets))
            text += " 갈 수 없는 곳: " + blockedTargets.Trim();
        return text;
    }

    // Formats the no-progress reentry exhaustion reason for the exhausted probe target.
    public static string FormatReentryReason(string prefix, string targetLabel, int x, int y, int maxReentries,
        float bestDist, float distNow, string blockedTargets = "")
    {
        string head = string.IsNullOrWhiteSpace(prefix) ? "목적지 접근" : prefix.Trim();
        string label = string.IsNullOrWhiteSpace(targetLabel) ? $"({x},{y})" : targetLabel.Trim();
        float best = bestDist >= 0f ? bestDist : 0f;
        float nowDist = distNow >= 0f ? distNow : 0f;
        string text = $"{head}: {label} 쪽으로 진척 없이 재진입 {maxReentries + 1}회(상한 {maxReentries}회, 가장 가까웠던 {best:F0}칸, 지금 {nowDist:F0}칸)";
        if (!string.IsNullOrWhiteSpace(blockedTargets))
            text += " 갈 수 없는 곳: " + blockedTargets.Trim();
        return text;
    }

    // Returns true when structured no-way facts identify unseen ground on the target side or at the goal tile.
    public static bool HasUnseenNoWay(NoWayFacts noWay)
    {
        if (noWay == null || noWay.Failed || noWay.MapConnects) return false;
        if (!noWay.GoalOpen && noWay.GoalBlock.kind == NoWayBlock.Unseen) return true;
        for (int i = 0; i < noWay.Blocks.Count; i++)
            if (noWay.Blocks[i].kind == NoWayBlock.Unseen) return true;
        return false;
    }

    // Decides whether a failed chest errand walk has structured unseen-terrain evidence eligible for approach handoff.
    public static bool IsErrandWalkUnseenFail(ErrandFailKind kind, bool planUnseen, NoWayFacts noWay, bool noStandHasUnseenNeighbor)
    {
        if (kind != ErrandFailKind.WalkBlocked) return false;
        return planUnseen || HasUnseenNoWay(noWay) || noStandHasUnseenNeighbor;
    }
}
