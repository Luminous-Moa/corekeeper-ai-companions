// AIWayLayer — the one entrance of how a walk stopped or ended (Core/AIWalkEnd.cs WalkEnd). Two callers: a TravelSkill halt
// (TravelSkill.Halt, the moment it halts) and every skill end (AIBrain.OnSkillEnded, before the step scripts hear the end). The
// value gets the member, the body's tile, the goal, the fight and the time here and one log line:
//   WALK-END <member> run=… key=… choice=… status=… kind=… halt=… end=… nav=… stop=… at=(x,y) place=… room=… fight=0|1 id=…
// (no line for the short fight actions, the look and the bag skills — OnSkillEnded's own list). nav= and kind=NoPath come from
// the navigator's failure carried in the skill's walk words; a walk whose words are made again without them (a chest errand's
// end, the door pass, the pickup) carries none — so they count only the walks that carry it.
// An end's value is put on the skill (AISkill.EndValue) whatever happens here — the end's readers (the move rules, the gather
// script, the base wall stop's count) read it. A halt goes to the member's move rules at once (held for their next look, in
// charge or away). The combat script's Taken / Released are heard here too (InFight; the move rules told away). Mark: a walk
// refused for the closed base walls tells it as the skill's Stop. A dead end or loop halt and a walk skill's failure are noted in
// the member's failure memory (AIWayLayer.Memory.cs) here, the record's id put on the value (WalkEnd.WayId).
using System;
using Unity.Entities;
using UnityEngine;

internal static partial class AIWayLayer
{
    // the combat script's hold per member (Taken / Released): whether the member is in a fight now; each event tells the move rules
    // they are away (AIBrain.MoveScriptAway: the frame hook does not run while the combat script holds the fight)
    static readonly CraftCombatHold _fight = CraftCombatHold.Listening(m => AIBrain.MoveScriptAway(m, Time.realtimeSinceStartup));
    internal static bool Listen() => _fight != null;
    internal static bool InFight(string member) => _fight.Held(member);

    // a TravelSkill halt (Halted), made where it halted — handed to the member's move rules (AIBrain.MoveScriptTake)
    internal static void Ended(WalkEnd e)
    {
        try
        {
            var m = AIAgent.InScope;
            if (m == null) { AIPlayerSpikeMod.Log($"way layer: end outside a member scope ({e.RunKey} {e.Halt})"); return; }
            e.Member = m.Id ?? ""; e.Goal = AIGoals.Goal.kind; e.InFight = InFight(e.Member); e.Time = Time.realtimeSinceStartup;
            AIPlayerSpikeMod.Log(WalkEnds.Line(e));
        }
        catch (Exception x) { AIPlayerSpikeMod.LogError("way layer: end failed", x); return; }
        try { Memory.FromHalt(e); }
        catch (Exception x) { AIPlayerSpikeMod.LogError("way memory: halt note failed", x); }
        try { AIBrain.MoveScriptTake(e); }
        catch (Exception x) { AIPlayerSpikeMod.LogError("move rules: take end failed", x); }
    }

    // Records a skill end into WalkEnd (stored on AISkill.EndValue) and updates failure memory.
    internal static WalkEnd Ended(AISkill s, float now, (int x, int y)? offered = null, (int x, int y, string key)? dest = null)
    {
        var e = Value(s, now, offered);
        s.EndValue = e;
        try
        {
            var m = AIAgent.InScope;
            if (m == null) { AIPlayerSpikeMod.Log($"way layer: end outside a member scope ({s.Key} {s.Status})"); return e; }
            e.Member = m.Id ?? ""; e.Goal = AIGoals.Goal.kind; e.InFight = InFight(e.Member);
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null; var player = AIPlayerSpikeMod.ServerPlayerOf(m);
            if (server != null && server.IsCreated && player != Entity.Null && server.EntityManager.Exists(player)) { var t = AIBody.TileOf(AIBody.Pos(server, player)); e.At = (t.x, t.y); e.AtKnown = true; }
            bool observation = s is LookSkill || s is InvSkill;
            if (!observation) AIPlayerSpikeMod.Log(WalkEnds.Line(e));
            Memory.FromEnd(e, s, observation, now, dest);
        }
        catch (Exception x) { AIPlayerSpikeMod.LogError("way layer: end failed", x); }
        return e;
    }
    // the skill's end as a value, from the skill alone (no member, tile, fight or line)
    internal static WalkEnd Value(AISkill s, float now, (int x, int y)? offered = null)
    {
        var e = new WalkEnd
        {
            RunKey = s.Key ?? "", Skill = s.Name ?? "", Tag = s.Tag ?? "", Run = s.Run, ChoiceKey = s is TravelSkill ts ? ts.ChoiceKey : s.Key ?? "",
            Status = s.Status == SkillStatus.Done ? WalkEndStatus.Done : s.Status == SkillStatus.Failed ? WalkEndStatus.Failed : WalkEndStatus.Cancelled,
            End = s.End, Stop = s.Stop, StopFacts = s.StopFacts, Reason = s.Reason ?? "", FailKey = s.FailKey ?? "", FailHead = s.FailHead ?? "", Time = now,
            Place = offered.HasValue ? new WalkPlace { Kind = WalkPlaceKind.Tile, X = offered.Value.x, Y = offered.Value.y, Dir = -1 } : default,
        };
        if (s.Walk != null && s.Walk.Owns(s.Reason)) { e.NavFail = s.Walk.NavFail; e.NoWay = s.Walk.NoWay; }
        return e;
    }
    // what an end's reader reads: the value put on the skill at its end, else one made from the skill now
    internal static WalkEnd EndOf(AISkill s, float now) => s.EndValue ?? Value(s, now);
}
