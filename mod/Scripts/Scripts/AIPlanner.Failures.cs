using System;
using System.Collections.Generic;

public static partial class AIPlanner
{
    public static void RecordFailure(string skill, string normalizedKey, string reasonShape, string reason, IReadOnlyList<string> targets, string goal, float now, int goalRev = -1)
        => S.Failures.AddStructured(skill, normalizedKey, reasonShape, reason, targets, goal, now, UnixNow, goalRev >= 0 ? goalRev : AIBrain.GoalRevision, AITimelineSeq.Next());

    internal static ReportFailuresFacts TakeRecentFailuresFacts(long nowUnix, float nowT)
        => S.Failures.TakeFacts(nowUnix, nowT);
}
