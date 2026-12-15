// AICombatSense.Read uses AIJumpRead each frame for enemies with JumpAttackStateCD.
//   - the phase (JumpAttackStateCD.internalState while StateInfoCD.currentState is JumpAttack: 0 · 1 wind-up, 2 air, 3 landed —
//     decompiled JumpAttackStateSystem:183-276), the wind-up timer's rest on the game's timer clock
//   - the target, resolved: the game aims at the per-player PlayerGhostExtrapolated (decompiled SlimeBossJumpStateRequest:40-58,
//     MeleeAttackStateSystem:260 reads it back the same way), a big body is hit on an EntityPartCD part (its mainEntity)
//   - the landing's centre: the target's place on the frame the air starts [측정: the jump lands there, 1.6~1.9 tiles a jump]
//   - the air's / the landing pause's rest, and the attack cooldown (AttackCooldownTimerCD: started as the state is left after the
//     pause, minCooldown~maxCooldown; JumpAttackStateRequest waits for it — decompiled JumpAttackStateSystem:270-276)
// Read only. AIEdge.Targets reads the jump target through Resolve too (P2: a slime in its jump targets this character).
using Pug.UnityExtensions;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIJumpRead
{
    public static Entity Resolve(EntityManager em, Entity e)
    {
        try
        {
            if (e == Entity.Null || !em.Exists(e)) return e;
            if (em.HasComponent<PlayerGhostExtrapolated>(e)) { var p = em.GetComponentData<PlayerGhostExtrapolated>(e).playerGhost; if (p != Entity.Null) return p; }
            if (em.HasComponent<EntityPartCD>(e)) { var m = em.GetComponentData<EntityPartCD>(e).mainEntity; if (m != Entity.Null) return m; }
        }
        catch { }
        return e;
    }

    // One frame of a jumper into its sense entry: the phase, the wind-up's rest (-1 not read), whether its jump aims at `player`,
    // the landing's centre (set on the air's first frame; kept until the next jump), the air's and the landing's times.
    public static void Read(EntityManager em, Entity e, Entity player, float3 me, double t, float now, AICombatSense.Foe f)
    {
        var was = f.JumpPhase;
        f.JumpPhase = CombatJumpPhase.Ready; f.JumpLeft = -1f; f.JumpAimMe = false;
        f.JumpStateLeft = -1f; f.JumpCdRead = false; f.JumpCdRunning = false; f.JumpCdLeft = -1f;
        if (!em.HasComponent<JumpAttackStateCD>(e) || !em.HasComponent<StateInfoCD>(e)) return;
        bool inJ = em.GetComponentData<StateInfoCD>(e).currentState == StateID.JumpAttack;
        var c = em.GetComponentData<JumpAttackStateCD>(e);
        f.JumpPhase = AICombatJump.PhaseOf(inJ, (int)c.internalState);
        var tgt = Resolve(em, c.target);
        f.JumpAimMe = inJ && tgt == player;
        if (f.JumpPhase == CombatJumpPhase.Windup && c.internalTimer.isRunning) { try { f.JumpLeft = math.max(0f, c.internalTimer.GetRemainingTime(t)); } catch { f.JumpLeft = -1f; } }
        // the air's and the landing pause's rest (internalState 2 / 3 run the same timer), and the cooldown started when the pause is over
        if ((f.JumpPhase == CombatJumpPhase.Air || f.JumpPhase == CombatJumpPhase.Landed) && c.internalTimer.isRunning) { try { f.JumpStateLeft = math.max(0f, c.internalTimer.GetRemainingTime(t)); } catch { f.JumpStateLeft = -1f; } }
        if (em.HasComponent<AttackCooldownTimerCD>(e))
        {
            var cd = em.GetComponentData<AttackCooldownTimerCD>(e).Value;
            float cdl = -1f;
            if (cd.isRunning) { try { cdl = math.max(0f, cd.GetRemainingTime(t)); } catch { cdl = -1f; } }
            f.JumpCdRunning = cd.isRunning; f.JumpCdRead = !cd.isRunning || cdl >= 0f; f.JumpCdLeft = cdl;
        }
        if (f.JumpPhase == CombatJumpPhase.Air && was != CombatJumpPhase.Air)
        {
            f.JumpAirAt = now; f.JumpN++;
            float3 land;
            if (tgt == player || tgt == Entity.Null) land = me;
            else if (em.Exists(tgt) && em.HasComponent<LocalTransform>(tgt)) land = em.GetComponentData<LocalTransform>(tgt).Position;
            else land = me;
            f.JumpLand = new float2(land.x, land.z); f.JumpHasLand = true;
        }
        if (was == CombatJumpPhase.Air && f.JumpPhase != CombatJumpPhase.Air) f.JumpLandAt = now;
    }
}
