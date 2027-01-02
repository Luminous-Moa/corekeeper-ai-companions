// AIPlanner.BossCrisis — upper boss combat crisis wakes (boss_crisis), explicit retreat propagation, and retreat goal hook.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    public const string BossCrisisTrigger = "boss_crisis";

    internal sealed class BossCrisisState
    {
        public bool PotionLowHpFired;
        public ObjectID LatchBossId;
        public int2 LatchArenaTile;
        public ObjectID RetreatNotifiedBossId;
        public int2 RetreatNotifiedArenaTile;
        public float LastPeerBossCrisisAt = -999f;

        public void ClearAttemptLatch()
        {
            PotionLowHpFired = false;
            LatchBossId = ObjectID.None;
            LatchArenaTile = default;
            RetreatNotifiedBossId = ObjectID.None;
            RetreatNotifiedArenaTile = default;
        }

        public void MarkPotionLowHpLatched(ObjectID bossId, int2 arenaTile)
        {
            PotionLowHpFired = true;
            LatchBossId = bossId;
            LatchArenaTile = arenaTile;
        }

        public bool HasRetreatNotifiedFor(ObjectID bossId, int2 arenaTile)
        {
            return RetreatNotifiedBossId != ObjectID.None
                && AICombatBoss.AttemptMatches(
                    (int)bossId, arenaTile.x, arenaTile.y,
                    (int)RetreatNotifiedBossId, RetreatNotifiedArenaTile.x, RetreatNotifiedArenaTile.y,
                    AICombatBossRead.AttemptMatchRadius, out _);
        }

        public void MarkRetreatNotified(ObjectID bossId, int2 arenaTile)
        {
            RetreatNotifiedBossId = bossId;
            RetreatNotifiedArenaTile = arenaTile;
        }

        public void Reset()
        {
            ClearAttemptLatch();
            LastPeerBossCrisisAt = -999f;
        }
    }

    // Wakes a joined peer with boss_crisis inside its agent scope while respecting Watching, cooldown, and bridge-down backoff.
    private static void WakePeerBossCrisis(AIAgent peer, float now, string eventSummaryOrNull)
    {
        if (peer == null || !AIPlayerSpikeMod.IsJoined(peer)) return;
        using (AIAgent.Enter(peer))
        {
            if (AITestControl.UpperOff) return;
            if (!string.IsNullOrEmpty(eventSummaryOrNull))
                AddEventRecord(EventRecord.CombatBossCrisis(eventSummaryOrNull, UnixNow, AIBrain.GoalRevision), force: true);
            if (!Watching) return;
            if (!BossCrisisRules.ShouldAllowPeerCrisisWake(now, S.BossCrisis.LastPeerBossCrisisAt, BossCrisisRules.PeerCrisisCooldownSeconds))
                return;
            S.BossCrisis.LastPeerBossCrisisAt = now;
            _pendingTrigger = BossCrisisTrigger;
            if (S._down == null && S.Inbox.HasPending && S.Inbox.Pending.Kind == BossCrisisTrigger && S._retryAt > now)
                S._retryAt = now;
        }
    }

    // Wakes peers fighting the same allowed boss when a teammate goes down; skips duplicate event record for active coop peers.
    private static void NotifyPeersBossDown(string downId, string downName, float now, HashSet<string> activeCoopPeers)
    {
        if (string.IsNullOrEmpty(downId)) return;
        if (!AICombatBossRead.TryGetActiveBossStatusForAgent(downId, out var downBoss)) return;
        string who = string.IsNullOrEmpty(downName) ? downId : downName;
        var all = AIAgent.All;
        if (all == null) return;
        foreach (var peer in all)
        {
            if (peer == null || string.Equals(peer.Id, downId, StringComparison.Ordinal) || !AIPlayerSpikeMod.IsJoined(peer))
                continue;
            if (!AICombatBossRead.TryGetActiveBossStatusForAgent(peer.Id, out var peerBoss))
                continue;
            if (!AICombatBoss.AttemptMatches(
                (int)downBoss.BossId, downBoss.ArenaTile.x, downBoss.ArenaTile.y,
                (int)peerBoss.BossId, peerBoss.ArenaTile.x, peerBoss.ArenaTile.y,
                AICombatBossRead.AttemptMatchRadius, out _))
                continue;
            bool inActiveCoop = activeCoopPeers != null && activeCoopPeers.Contains(peer.Id);
            string summary = inActiveCoop ? null : $"{who}이(가) {peerBoss.BossName} 보스전에서 쓰러짐";
            WakePeerBossCrisis(peer, now, summary);
        }
    }

    // Triggers boss_crisis once per allowed boss attempt when instant healing potions reach 0 and HP drops to 50% or below.
    private static void TickBossCrisis(World server, Entity player, float now)
    {
        try
        {
            bool hasBoss = AICombatBossRead.TryGetActiveBossStatus(out var st);
            if (!hasBoss)
            {
                if (!AIBrain.CombatScriptBossAllowed && !AIBrain.InCombatNow)
                    S.BossCrisis.ClearAttemptLatch();
                return;
            }
            if (S.BossCrisis.LatchBossId != ObjectID.None
                && !AICombatBoss.AttemptMatches(
                    (int)st.BossId, st.ArenaTile.x, st.ArenaTile.y,
                    (int)S.BossCrisis.LatchBossId, S.BossCrisis.LatchArenaTile.x, S.BossCrisis.LatchArenaTile.y,
                    AICombatBossRead.AttemptMatchRadius, out _))
            {
                S.BossCrisis.ClearAttemptLatch();
            }
            if (!Watching || !UpperAskable(now) || S.BossCrisis.PotionLowHpFired) return;
            if (server == null || !server.IsCreated) return;
            var em = server.EntityManager;
            if (!em.Exists(player) || !em.HasComponent<HealthCD>(player)) return;
            var hc = em.GetComponentData<HealthCD>(player);
            int hp = hc.health;
            int maxHp = AIExperience.MaxHp(em, player, hc);
            if (hp <= 0 || maxHp <= 0) return;
            if (!BossCrisisRules.ShouldTriggerPotionLowHpCrisis(bossAllowed: true, hp, maxHp, st.InstantHealPotionsLeft, alreadyLatched: false))
                return;
            S.BossCrisis.MarkPotionLowHpLatched(st.BossId, st.ArenaTile);
            int hpPct = (int)Math.Round(math.clamp((float)hp / maxHp, 0f, 1f) * 100f);
            AddEventRecord(EventRecord.CombatBossCrisis($"보스전({st.BossName}) 중 즉시 치유 물약 0개 · 체력 {hp}/{maxHp}({hpPct}%)", UnixNow, AIBrain.GoalRevision), force: true);
            AIPlayerSpikeMod.Log($"PLANNER: boss_crisis trigger (boss={st.BossName} hp={hp}/{maxHp}({hpPct}%) potions=0)");
            Report(server, player, BossCrisisTrigger);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("planner: boss_crisis tick failed", e);
        }
    }

    // Applies per-agent explicit boss retreat when an upper or host goal targets home or a resolved tile outside resetRadius.
    internal static bool IsBossRetreatGoal(World server, Entity player, bool isHome, string where,
        out BossCombatStatus status, out Entity bossEntity)
    {
        if (!AICombatBossRead.TryGetActiveBossRetreatContext(server, out status, out bossEntity, out float resetRadius))
            return false;

        bool hasDest = false;
        int destX = 0, destY = 0;
        if (!isHome)
        {
            if (!AIPlaces.Parse(where, out PlaceRef pr, out _) || pr == null) return false;
            if (pr.Kind == "boss" || pr.Kind == "here") return false;
            if (AIPlaceGoal.Resolve(server, player, pr, out PlaceTarget target) == null && target != null)
            {
                hasDest = true;
                destX = target.Center.x;
                destY = target.Center.y;
            }
        }

        return AICombatBoss.IsBossRetreatGoal(isHome, hasDest, destX, destY, status.ArenaTile.x, status.ArenaTile.y, resetRadius);
    }

    internal static bool IsBossRetreatStep(World server, Entity player, PlanStep step)
        => step != null && (step.Do == "home" || step.Do == "goto")
            && IsBossRetreatGoal(server, player, step.Do == "home", step.Where, out _, out _);

    internal static void TryApplyBossExplicitRetreatForGoal(World server, Entity player, AIGoal goal, string source)
    {
        if (goal == null || !goal.IsReal || (goal.kind != GoalKind.Home && goal.kind != GoalKind.Goto)) return;
        if (!IsBossRetreatGoal(server, player, goal.kind == GoalKind.Home, goal.where, out var status, out var bossEntity))
            return;

        bool ok = AICombatBossRead.MarkExplicitRetreat(status.BossId, status.ArenaTile, bossEntity, $"상위 철수 결정({source}:{goal.Text})");
        if (ok)
            NotifyPeersBossExplicitRetreat(status, goal, Time.realtimeSinceStartup);
    }

    // Notifies peers in the same boss attempt once per attempt when this agent executes an explicit boss retreat.
    private static void NotifyPeersBossExplicitRetreat(BossCombatStatus status, AIGoal goal, float now)
    {
        if (S.BossCrisis.HasRetreatNotifiedFor(status.BossId, status.ArenaTile)) return;
        S.BossCrisis.MarkRetreatNotified(status.BossId, status.ArenaTile);
        string retreaterId = AIAgent.Cur?.Id ?? "";
        string retreaterName = AIAgent.Cur?.Name ?? retreaterId;
        string goalDesc = goal.kind == GoalKind.Home ? "기지 귀환" : "보스방 밖 이동";
        var all = AIAgent.All;
        if (all == null) return;
        foreach (var peer in all)
        {
            if (peer == null || string.Equals(peer.Id, retreaterId, StringComparison.Ordinal) || !AIPlayerSpikeMod.IsJoined(peer))
                continue;
            if (!AICombatBossRead.TryGetActiveBossStatusForAgent(peer.Id, out var peerBoss))
                continue;
            if (!AICombatBoss.AttemptMatches(
                (int)status.BossId, status.ArenaTile.x, status.ArenaTile.y,
                (int)peerBoss.BossId, peerBoss.ArenaTile.x, peerBoss.ArenaTile.y,
                AICombatBossRead.AttemptMatchRadius, out _))
                continue;
            var peerState = peer.Peek<State>(AISlot.Planner);
            if (peerState != null && peerState.BossCrisis.HasRetreatNotifiedFor(status.BossId, status.ArenaTile))
                continue;
            WakePeerBossCrisis(peer, now, $"{retreaterName}이(가) {peerBoss.BossName} 보스전에서 철수함({goalDesc})");
        }
    }
}
