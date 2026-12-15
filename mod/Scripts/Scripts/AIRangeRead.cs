// AICombatSense.Read uses AIRangeRead each frame for enemies with RangeAttackStateCD.
// From the decompiled RangeAttackStateSystem / RangeAttackStateRequest:
//   - the state: Anticipating (one tick: the wind-up timer starts) → PreparingToShoot (the wind-up, anticipationDuration; the aim
//     follows the target unless dontAllowReAimingDuringAntipation) → Shooting (the first tick shoots along shootDirection from the
//     shooter + relativePositionToShootFrom; attackDuration) → CeasingToShoot (endDuration) → the cooldown
//   - the aim: aimingAtEntity, a player's PlayerGhostExtrapolated (resolved as the jump target, AIJumpRead.Resolve)
//   - straight: one projectile a shot, no spread, not following the target, no speed by distance, no turret aim (AICombatRange.StraightState)
// Read only.
using Pug.UnityExtensions;
using Unity.Entities;
using Unity.Mathematics;

public static class AIRangeRead
{
    private static float Left(ThreadSafeTimerSimple t, double now)
    {
        if (!t.isRunning) return -1f;
        try { return math.max(0f, t.GetRemainingTime(now)); } catch { return -1f; }
    }

    public static bool Straight(in RangeAttackStateCD c)
        => AICombatRange.StraightState(c.projectilesPerShot, c.spreadAngle, c.spreadType == ProjectileSpreadType.None, c.projectileFollowsTarget, c.modifyBaseSpeedByTargetDistance, c.aimDegreesMax, c.projectileTargetsSelf, c.shootNewRandomTargetsPerProjectile,
            c.timeBetweenShots, c.attackDuration, c.allowReAimingWhileShooting);   // 검수 8 I2: one shot an attack, no re-aim while shooting

    // an entity's range state is straight (the safety valve's RangeKnown): false when it has none or it cannot be read
    public static bool StraightOf(EntityManager em, Entity e)
    {
        try { return em.HasComponent<RangeAttackStateCD>(e) && !em.GetComponentData<RangeAttackStateCD>(e).isDisabled && Straight(em.GetComponentData<RangeAttackStateCD>(e)); } catch { return false; }
    }

    // One frame of a shooter into its sense entry: the phase, the wind-up's rest, whether it aims at `player`, the line (the spawn
    // point and the direction of the shot — in the wind-up the aim's), and on the shot's first frame seen its number, time and age.
    // 검수 8 B1: the tick the wind-up ends the state is Shooting with shotsDone 0 and the shot leaves on the NEXT tick (UpdatePreparingToShoot
    // only starts the timer): that tick is read as the wind-up's end (left 0) with its line final (RangeFinal). tick: the server's tick length.
    public static void Read(EntityManager em, Entity e, Entity player, float3 pos, double t, float now, AICombatSense.Foe f, float tick = 0f)
    {
        var was = f.RangePhase; int wasShots = f.RangeShotsDone;
        f.RangePhase = RangePhase.Ready; f.RangeLeft = -1f; f.RangeAimMe = false; f.RangeHasLine = false; f.RangeFinal = false;
        f.RangeCdRead = false; f.RangeCdRunning = false; f.RangeCdLeft = -1f;
        if (!em.HasComponent<RangeAttackStateCD>(e) || !em.HasComponent<StateInfoCD>(e)) return;
        bool inR = em.GetComponentData<StateInfoCD>(e).currentState == StateID.RangeAttack;
        var c = em.GetComponentData<RangeAttackStateCD>(e);
        f.RangeStraight = !c.isDisabled && Straight(c); f.RangeLocked = c.dontAllowReAimingDuringAntipation; f.RangeRead = true;
        f.RangePhase = AICombatRange.PhaseOf(inR, (int)c.internalState);
        // the attack's cooldown (AttackCooldownTimerCD: started when the shot's end is over; the next wind-up waits for it)
        if (em.HasComponent<AttackCooldownTimerCD>(e))
        {
            var cd = em.GetComponentData<AttackCooldownTimerCD>(e).Value;
            float cdl = Left(cd, t);
            f.RangeCdRunning = cd.isRunning; f.RangeCdRead = !cd.isRunning || cdl >= 0f; f.RangeCdLeft = cdl;
        }
        if (!inR) { f.RangeShotsDone = 0; return; }
        f.RangeAimMe = AIJumpRead.Resolve(em, c.aimingAtEntity) == player;
        float timer = Left(c.internalTimer, t);
        if (f.RangePhase == RangePhase.Shot && c.shotsDone <= 0) { f.RangePhase = RangePhase.Windup; f.RangeFinal = true; f.RangeLeft = 0f; }
        else if (f.RangePhase == RangePhase.Windup) f.RangeLeft = c.internalState == RangeAttackInternalState.PreparingToShoot && timer >= 0f ? timer : c.anticipationDuration;
        var from = pos + c.relativePositionToShootFrom;
        var dir = new float2(c.shootDirection.x, c.shootDirection.z);
        if (math.lengthsq(dir) > 1e-6f) { f.RangeFrom = from.xz; f.RangeDir = math.normalize(dir); f.RangeHasLine = true; }
        if (f.RangePhase == RangePhase.Shot && c.shotsDone >= 1 && (was != RangePhase.Shot || c.shotsDone > wasShots))
        {
            f.ShotN++;
            f.ShotAge = c.shotsDone == 1 && timer >= 0f ? math.max(0f, c.attackDuration - timer - math.max(0f, tick)) : 0f;   // the first shot left one tick after the state's start (검수 8 S21)
            f.ShotAt = now - f.ShotAge; f.ShotFrom = f.RangeFrom; f.ShotDir = f.RangeDir; f.ShotHasLine = f.RangeHasLine; f.ShotAimMe = f.RangeAimMe;
        }
        f.RangeShotsDone = math.max(0, c.shotsDone);
    }
}
