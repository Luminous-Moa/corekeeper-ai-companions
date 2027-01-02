using Unity.Entities;

public static partial class AIPlanner
{
    internal static PrecisionTacticStore Precision => AIAgent.InScope?.Peek<State>(AISlot.Planner)?.PrecisionTactic;
    internal static int PrecisionDownSeq => S.Retreat.DownSeq;
    private static ReportTacticFact PrecisionTacticReportFact() => S.PrecisionTactic.CachedReportFact;

    private static void PrecisionChanged()
    {
        AIPrecisionTacticRuntime.AbortForAgent(AIAgent.Cur.Id, "tactic-changed");
        AIPlayerSpikeMod.Log($"PRECISION-TACTIC @{AIAgent.Cur.Id} seq={S.PrecisionTactic.TacticSeq} {S.PrecisionTactic.Active?.Intent ?? "off"}");
    }

    private static void ApplySurfaceTactic(World server, Entity player, PlanAnswer an, string source, bool replace)
    {
        if (an?.HasTactic != true && (!replace || S.PrecisionTactic.Active == null)) return;
        var d = S.Delivery;
        if (d != null && d.Downs != AIVitals.Downs) return;
        var store = S.PrecisionTactic;
        var pos = AIBody.Pos(server, player);
        store.Apply(an, replace, source ?? store.OwnerSource ?? $"llm:keep#{_reqReport}",
            AIWayLayer.Memory.InBase(pos.x, pos.z), S.Retreat.DownSeq, d?.RetreatDownSeqAtGather ?? S.Retreat.DownSeq);
    }

    private static void TickPrecisionTacticBaseLatch(float x, float z, float now)
    {
        var store = Precision;
        if (store?.Active == null || now - store.LastBaseLatchAt < 0.5f) return;
        store.LastBaseLatchAt = now;
        store.TickBaseLatch(AIWayLayer.Memory.InBase(x, z));
    }

    private static void PrecisionGoalChanged(string source, bool cleared)
    {
        if (Precision?.Active == null) return;
        bool owned = !string.IsNullOrEmpty(source) && (S.Plan.Owns(source) || source == S.Plan.KeepsSource);
        Precision.OnGoalChanged(source, cleared, owned, S.Plan.KeepsSource);
    }
    internal static void OnGoalClearedPrecisionTactic(string source) => PrecisionGoalChanged(source, true);
    internal static void OnGoalSetPrecisionTactic(string source) => PrecisionGoalChanged(source, false);
    private static void OnPlanEndedPrecisionTactic(string source = null) => Precision?.OnPlanEnded(source);
    private static void OnPlayerDownPrecisionTactic() => Precision?.Clear();
    internal static void ClearPrecisionTacticOnBridgeNotReady() => CompleteActivePrecisionTactic("not_ready");
    internal static void CompleteActivePrecisionTactic(string reason)
    {
        AIPlayerSpikeMod.Log($"PRECISION-TACTIC @{AIAgent.Cur.Id} {reason}");
        Precision?.Clear();
    }
}
