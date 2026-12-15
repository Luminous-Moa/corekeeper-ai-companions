// AIPlanner — the replan a script or skill asks for (RequestReplan). Its reason goes in the events; with no report on the way it is
// reported now, else it waits in the slot as "action_replan" (over a waiting smelt_overlap only). A waiting replan is let go when the
// answer of the report on the way sets a new plan or puts the goal down (Core ReplanLetGo): the reason was about the goal of that time and
// rides on the next report. It is kept when a request behind it is free (aboutGoal false: a fact not about the goal — a maintenance tool
// lost, resources left unchecked on leaving a site, both told once); a let-go replan gives the slot back what it went over (a smelt_overlap).
using System.Runtime.CompilerServices;
using Unity.Entities;

public static partial class AIPlanner
{
    sealed class ReplanWaitBox { public ReplanWait W; }
    static readonly ConditionalWeakTable<State, ReplanWaitBox> _replanWait = new ConditionalWeakTable<State, ReplanWaitBox>();
    static ReplanWaitBox ReplanWaitOf => _replanWait.GetOrCreateValue(S);

    public static void RequestReplan(World server, Entity player, EventRecord ev, bool aboutGoal = true)
    {
        if (ev == null) return;
        bool preserveGoalRev = ev.Payload is LifeRepeatFailurePayload;
        AddEventRecord(ev.WithReplanContext(AIBrain.Goal.source, aboutGoal), force: true, preserveGoalRev: preserveGoalRev);
        if (_req != null)
        {
            if (!PendingFree) return;
            var box = ReplanWaitOf;
            box.W = ReplanWait.Put(box.W, _pendingTrigger, aboutGoal);
            _pendingTrigger = ReplanWait.Trigger;
            return;
        }
        if (!PendingFree) return;
        Report(server, player, ReplanWait.Trigger);
    }

    private static void LetGoReplanOfOldGoal(ReplanAnswer effect)
    {
        var box = ReplanWaitOf;
        if (!ReplanLetGo.LetGo(effect, _pendingTrigger, box.W))
        {
            if (effect != ReplanAnswer.Leaves && _pendingTrigger == ReplanWait.Trigger)
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the replan asked while report #{_reqReport} was on the way goes on — a request behind it is not about the old goal");
            return;
        }
        _pendingTrigger = box.W.Before;
        box.W = default;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the replan asked while report #{_reqReport} was on the way is let go — the answer {(effect == ReplanAnswer.Replaces ? "set new steps" : "put the goal down")} (its reason rides on the next report){(_pendingTrigger != null ? $"; '{_pendingTrigger}' waits again" : "")}");
    }
}
