// AIVitals.Report — pre-report state updates for lost_on_down and open_requests (PruneLosses, SettleAsks: AIReportGather).
using System;
using System.Collections.Generic;

public static partial class AIVitals
{
    // Drops expired death-loss entries before lost_on_down is captured.
    public static void PruneLosses(float now) => AIDownLossRules.Prune(S.Losses, now);
    // Closes expired or resolved grave-help requests and marks open replies carried before open_requests is captured.
    public static void SettleAsks(long u)
    {
        foreach (var c in AIGraveAsk.Settle(S.Asks, S.Losses, u)) AIPlayerSpikeMod.Log($"GRAVE: help request about grave ({c.X},{c.Z}) closed {c.State}");
        AIGraveAsk.MarkCarried(S.Asks);
    }
}
