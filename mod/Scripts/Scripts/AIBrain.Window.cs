// Common controls read the active preparation's window, pinned at the observation.
using Unity.Entities;
using UnityEngine;
using K = AIWorldKeys.Common;

public static partial class AIBrain
{
    static bool _windowReady;

    static AISkill RunningSkill() => AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;

    static void WindowProviders()
    {
        if (_windowReady) return;
        _windowReady = true;
        AILiveWorld.Provide(K.TimeObs, c => AIW.Text(Time.realtimeSinceStartup));   // captured as o.time (Observe)
        AILiveWorld.Provide(K.SkillOn, c => AIW.Text(RunningSkill() != null));
        AILiveWorld.Provide(K.SkillRun, c => AIW.Text(RunningSkill()?.Run ?? 0));
        AILiveWorld.Provide(K.SkillKey, c => RunningSkill()?.Key ?? "");
        AILiveWorld.Provide(K.SkillName, c => RunningSkill()?.Name ?? "");
        AILiveWorld.Provide(K.SkillTag, c => RunningSkill()?.Tag ?? "");
        AILiveWorld.Provide(K.SkillStart, c => AIW.Text(RunningSkill()?.StartTime ?? 0f));
        AILiveWorld.Provide(K.SkillProgress, c =>
        {
            var cur = RunningSkill();
            if (cur == null) return "";
            try { return cur.Progress(c.Server, c.Player) ?? ""; } catch { return ""; }
        });
        AILiveWorld.Provide(K.SkillTravelWaitExit, c => AIW.Text(RunningSkill() is TravelSkill t && t.WaitingForExit));
        AILiveWorld.Provide(K.SkillTravelHalted, c => AIW.Text(RunningSkill() is TravelSkill t && t.Halted));
        AILiveWorld.Provide(K.MotionAtBoundary, c => AIW.Text(AIMotion.AtBoundary));
        AILiveWorld.Provide(K.MotionMid, c => AIMotion.Mid ?? "");
        AILiveWorld.Provide(K.DoorStepNote, c => AIBody.DoorStepNote ?? "");
        AILiveWorld.Provide(K.RunKey, c => S._runKey ?? "");
        AILiveWorld.Provide(K.RunProgress, c => AIW.Text(S._runProgress));
        AILiveWorld.Provide(K.GoalReal, c => AIW.Text(Goal.IsReal));
    }

    /// <summary>Pin the observation time and, when recording, freeze the state, memory and view.</summary>
    static AILiveWorld ObserveWindow(World server, Entity player, float tObs, AIObservation o = null)
    {
        WindowProviders();
        var w = AILiveWorld.Observe(server, player, tObs);
        if (w.Record.Obs.ContainsKey(K.TimeObs)) w.Record.Obs[K.TimeObs] = AIW.Text(tObs);
        w.Agent = AIAgent.Cur;
        if (o != null && AISceneLog.On) w.Capture = AIWCapture.Take(server, player, o);
        return w;
    }

    /// <summary>The window of the build being made (the preparation's; a build outside one observes now).</summary>
    static AILiveWorld Window(World server, Entity player)
    {
        if (_building != null)
        {
            if (_building.World == null) _building.World = ObserveWindow(server, player, Time.realtimeSinceStartup);
            return _building.World;
        }
        return ObserveWindow(server, player, Time.realtimeSinceStartup);
    }
}
