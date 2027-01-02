// Per-agent combat mode state machine (enter on threat, hold on hit, exit on all-killed or quiet window).
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

internal static class AICombatChoices
{
    private sealed class State
    {
        public bool On;
        public float Last = -99f;
        public string Why = "";
        public int N;
        public readonly HashSet<Entity> Foes = new HashSet<Entity>(), Killed = new HashSet<Entity>();
        public float AllKilledAt = -99f;
        public string BlockKinds = "";
        public float BlockSince = -1f;
    }

    private static readonly Dictionary<AIAgent, State> _states = new Dictionary<AIAgent, State>();
    private static State S => StateOf(AIAgent.Cur);
    private static State StateOf(AIAgent a) { if (!_states.TryGetValue(a, out var s)) _states[a] = s = new State(); return s; }

    internal static bool On => S.On;
    internal static int N => S.N;
    internal static float AllKilledAt => S.AllKilledAt;
    internal static float LastThreatAt => S.Last;
    internal static string Why => S.Why;
    internal static float BlockSince => S.BlockSince;

    internal static bool TryPeekForAgent(AIAgent agent, out bool on, out int fightN)
    {
        on = false;
        fightN = 0;
        if (agent == null || !_states.TryGetValue(agent, out var s)) return false;
        on = s.On;
        fightN = s.N;
        return true;
    }

    internal static void ResetBlock() { var s = S; s.BlockKinds = ""; s.BlockSince = -1f; }

    // Steps the combat mode state machine for one threat observation.
    internal static bool Observe(World server, bool threat, float now, string where)
    {
        var s = S;
        bool hurt = AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, now);
        if (!s.On) { s.Foes.Clear(); s.Killed.Clear(); }
        if (s.On || threat) AIEdge.ThreatEntitiesSince(now - 0.6f, s.Foes);
        try
        {
            var em = server.EntityManager;
            foreach (var f in s.Foes) if (!s.Killed.Contains(f) && AITargetEnd.How(em, f, 0, out _) == SkillEnd.Killed) s.Killed.Add(f);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat mode: foe death read failed", e); }
        bool allKilled = AICombatMode.AllKilled(s.Foes.Count, s.Killed.Count);
        bool wasOn = s.On;
        var ev = AICombatMode.Step(ref s.On, ref s.Last, threat, hurt, now, allKilled);
        if (wasOn != s.On) AIPrecisionTacticRuntime.CombatModeChanged?.Invoke(s.On);
        AIInventory.SetCombat(s.On);
        if (ev == CombatModeEvent.ExitedAllKilled)
        {
            s.AllKilledAt = now;
            AIPlayerSpikeMod.Log($"COMBAT MODE #{s.N} exit ({where}): 모두 처치 — every foe of this combat seen dead ({s.Killed.Count}), no other threat, no hit: ended at once");
        }
        if (ev == CombatModeEvent.Entered)
        {
            s.N++;
            string entry = AIEdge.ThreatWhyNow(2f);
            s.Why = threat ? (entry == "" ? "전투 위협" : entry) : "맞음";
            AIPlayerSpikeMod.Log($"COMBAT MODE #{s.N} enter ({where}): {s.Why}{(hurt ? " (hit just now)" : "")} — combat mode active until {AIFmt.F(AICombatMode.QuietSeconds, 0)} s without a threat or a hit");
        }
        else if (ev == CombatModeEvent.Exited)
            AIPlayerSpikeMod.Log($"COMBAT MODE #{s.N} exit ({where}): 3초 조용함 — no combat threat and no hit for {AIFmt.F(AICombatMode.QuietSeconds, 0)} s");
        return s.On;
    }

    // A threat seen between two observations: the quiet window counts from now.
    internal static void NoteThreat(float now)
    {
        var s = S;
        if (s.On && now > s.Last) s.Last = now;
    }

    // Ends the combat mode immediately when combat or self-defence closes.
    internal static void End(string why)
    {
        if (!S.On) return;
        S.On = false;
        AIPrecisionTacticRuntime.CombatModeChanged?.Invoke(false);
        AIInventory.SetCombat(false);
        AIPlayerSpikeMod.Log($"COMBAT MODE #{S.N} exit ({why})");
    }

    // Records the start and kind of a brain-tick block (hold, teleport, arena return, down, detonation lock).
    internal static void BrainBlocked(string kind, float now)
    {
        var s = S;
        if (s.BlockSince < 0f) s.BlockSince = now;
        s.BlockKinds = AICombatMode.BlockKinds(s.BlockKinds, kind);
    }

    // Closes a stale combat mode once the brain tick resumes after a block.
    internal static void AfterBlock(World server, Entity player, float now)
    {
        var s = S;
        var em = server.EntityManager;
        if (em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0) return;
        string kinds = s.BlockKinds; float blocked = now - s.BlockSince;
        s.BlockKinds = ""; s.BlockSince = -1f;
        float hurtAt = AIVitals.LastHurtAt, sdLast = AIBrain._sdLastThreat;
        var close = AICombatMode.AfterBlock(s.On, ref s.Last, AIBrain._sd, ref sdLast, kinds, hurtAt, now, out float last);
        AIBrain._sdLastThreat = sdLast;
        if (close == AICombatMode.BlockClose.None) return;
        if (close == AICombatMode.BlockClose.Kept)
        {
            if (s.On) AIPlayerSpikeMod.Log($"COMBAT MODE #{s.N} kept after the brain block — {kinds} {AIFmt.F(blocked, 1)}s: last threat or hit {AIFmt.F(now - last, 1)}s ago{(AICombatMode.BlockSeesHits(kinds) && hurtAt >= last ? " (a hit during the block)" : "")}, under {AIFmt.F(AICombatMode.QuietSeconds, 0)} s");
            return;
        }
        string why = $"두뇌 멈춤 뒤 — {kinds} {blocked:F1}초, 마지막 위협·피격 {now - last:F1}초 전";
        AIBrain.CombatTrack(now, false, "두뇌 멈춤 뒤");
        if (AIBrain._sd)
        {
            AIPlayerSpikeMod.Log($"SELF-DEFENCE #{AIBrain._sdEpisodes} end ({why}): the episode ends with the fight; a threat now starts a new one");
            AIBrain.SelfDefenceEnd(server, player, now, "두뇌 멈춤 뒤", why, "자기 방어 끝: 두뇌 멈춤 뒤 위협 없음(목표 없음)");
            return;
        }
        AIBrain._inCombat = false;
        End(why);
    }
}
