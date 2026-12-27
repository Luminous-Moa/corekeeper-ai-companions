// AIPlanner — the game side of Core/AIJoinStart.cs: a member that joined starts on its own.
//  - JoinStartOwed (AIPlayerSpikeMod, as the stage becomes Walking): this join's start is owed from now.
//  - JoinStartTick (AIPlanner.Tick, every tick): once the join has settled the rule decides — auto on and the "auto_on"
//    report with one event saying this join began on its own; auto on alone when the host's words or command already
//    made a report. Skip the start with AIPlayers/joinstart.off or when auto is already on.
//    No chat reply (Enable's reply answers the host's command); the Player.log lines say what was done.
//  - Disable ("/ai stop", "/ai goal 없음") and Reset drop an owed start.
using System.IO;
using Unity.Entities;
using UnityEngine;

public static partial class AIPlanner
{
    private static string JoinStartDir => Path.Combine(Application.persistentDataPath, "AIPlayers");

    /// <summary>The switch, read where it is used: on unless AIPlayers/joinstart.off is there (AIFileFlags: the poll thread's snapshot).</summary>
    public static bool JoinStartOn { get { try { return AIJoinStart.SwitchOn(JoinStartDir, AIFileFlags.Exists); } catch { return false; } } }

    public static void JoinStartOwed() => S.JoinStart.Set(Time.realtimeSinceStartup);

    private static void JoinStartTick(World server, Entity player, float now)
    {
        var mark = S.JoinStart;
        if (!mark.Owed || now - mark.At < AIJoinStart.SettleSeconds) return;
        var go = AIJoinStart.Decide(mark, now, JoinStartOn, Auto, _req != null || AIPlanRules.IsHostTrigger(_pendingTrigger), S._lastPlanAt >= 0f, out string why);
        if (go == AIJoinStart.Go.None || go == AIJoinStart.Go.Wait) return;
        mark.Clear();
        string name = AIAgent.Cur.Name;
        if (go == AIJoinStart.Go.Skip) { AIPlayerSpikeMod.Log($"PLANNER: {name} joined; no start on its own ({why})"); return; }
        TurnOn(AIJoinStart.Why);
        if (go == AIJoinStart.Go.On) { AIPlayerSpikeMod.Log($"PLANNER: {name} joined; auto on, no report of its own ({why})"); return; }
        AddEventRecord(EventRecord.SessionJoinStarted(UnixNow, AIBrain.GoalRevision), force: true);
        AIPlayerSpikeMod.Log($"PLANNER: {name} joined; starts on its own (auto on, report '{AIJoinStart.Trigger}')");
        Report(server, player, AIJoinStart.Trigger);
    }
}
