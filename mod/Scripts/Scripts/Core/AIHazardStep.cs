// AIHazardStep — shared hazard-floor detection, safe step selection, and no-threat-hurt stage machine. Unity-free.
using System;
using System.Collections.Generic;

public enum NoThreatStage
{
    Idle = 0,
    StepOff = 1,
    EatOnce = 2,
    Done = 3,
}

public struct NoThreatStepState
{
    public NoThreatStage Stage;
    public float StartedAt;
    public float StageAt;
    public float OriginX;
    public float OriginY;
    public float TargetX;
    public float TargetY;
    public bool HasTarget;
    public float Moved;
    public bool Ate;

    public bool Active => Stage == NoThreatStage.StepOff || Stage == NoThreatStage.EatOnce;

    public void Start(float now, float meX, float meY, bool hasTarget, float targetX, float targetY)
    {
        StartedAt = now;
        StageAt = now;
        OriginX = meX;
        OriginY = meY;
        HasTarget = hasTarget;
        TargetX = targetX;
        TargetY = targetY;
        Moved = 0f;
        Ate = false;
        Stage = hasTarget ? NoThreatStage.StepOff : NoThreatStage.EatOnce;
    }

    public NoThreatStage TickStepOff(float now, float meX, float meY, float maxSeconds = AIHazardStep.StepOffMaxSeconds, float movedTiles = AIHazardStep.StepOffMovedTiles)
    {
        if (Stage != NoThreatStage.StepOff) return Stage;
        float dx = meX - OriginX, dy = meY - OriginY;
        Moved = (float)Math.Sqrt(dx * dx + dy * dy);
        float tx = TargetX - meX, ty = TargetY - meY;
        bool reached = HasTarget && tx * tx + ty * ty <= 0.16f;
        if (Moved >= movedTiles || reached || now - StageAt >= maxSeconds)
        {
            Stage = NoThreatStage.EatOnce;
            StageAt = now;
        }
        return Stage;
    }

    public NoThreatStage TickEat(float now, bool eatActive, bool ateNow, float eatGiveUpSeconds = 3f)
    {
        if (Stage != NoThreatStage.EatOnce) return Stage;
        if (ateNow)
        {
            Ate = true;
            Stage = NoThreatStage.Done;
            StageAt = now;
            return Stage;
        }
        if (!eatActive || now - StageAt >= eatGiveUpSeconds)
        {
            Stage = NoThreatStage.Done;
            StageAt = now;
            return Stage;
        }
        return Stage;
    }

    public void Cancel() => Reset();

    public void Reset() => this = default;
}

public struct NonCombatHazardTracker
{
    public float Start0;
    public float Start1;
    public float Start2;
    public int WindowCount;
    public int Streak;
    public bool HasLastHurt;
    public float LastHurtAt;
    public bool Reported;

    public void Reset() => this = default;

    // Resets repeat tracking only after an uninterrupted no-damage interval longer than the repeat window.
    public void CheckQuietReset(float now)
    {
        if (HasLastHurt && now - LastHurtAt > AIHazardStep.NonCombatRepeatWindowSeconds)
            Reset();
    }

    // Updates the latest damage timestamp so continuous damage keeps Reported latched across cooldowns.
    public void NoteHurt(float now)
    {
        CheckQuietReset(now);
        if (!HasLastHurt || now > LastHurtAt) LastHurtAt = now;
        HasLastHurt = true;
    }

    // Records a successful HazardStepSkill start and returns the cooldown duration to apply.
    public float NoteSuccessStart(float now, float baseCooldownSeconds, out bool shouldReport)
    {
        CheckQuietReset(now);
        if (!HasLastHurt || now > LastHurtAt) LastHurtAt = now;
        HasLastHurt = true;

        PruneWindow(now);
        PushStart(now);
        Streak++;

        shouldReport = false;
        if (WindowCount >= AIHazardStep.NonCombatRepeatMaxStreak)
        {
            if (!Reported)
            {
                Reported = true;
                shouldReport = true;
            }
            return AIHazardStep.NonCombatRepeatLongCooldownSeconds;
        }
        return baseCooldownSeconds;
    }

    private void PruneWindow(float now)
    {
        float a0 = Start0, a1 = Start1, a2 = Start2;
        int n = WindowCount;
        WindowCount = 0;
        Start0 = Start1 = Start2 = 0f;
        if (n >= 1 && now - a0 <= AIHazardStep.NonCombatRepeatWindowSeconds + 1e-4f) PushStart(a0);
        if (n >= 2 && now - a1 <= AIHazardStep.NonCombatRepeatWindowSeconds + 1e-4f) PushStart(a1);
        if (n >= 3 && now - a2 <= AIHazardStep.NonCombatRepeatWindowSeconds + 1e-4f) PushStart(a2);
    }

    private void PushStart(float t)
    {
        if (WindowCount == 0) { Start0 = t; WindowCount = 1; }
        else if (WindowCount == 1) { Start1 = t; WindowCount = 2; }
        else if (WindowCount == 2) { Start2 = t; WindowCount = 3; }
        else { Start0 = Start1; Start1 = Start2; Start2 = t; }
    }
}

public struct CombatFloorEscapeState
{
    public bool LastTickInFloor;
    public bool Extending;
    public bool ActiveThisTick;
    public float ExitSince;
    public float ExitCooldownUntil;
    public float LastDirX;
    public float LastDirY;
    public bool HasLastDir;
    public void Reset() => this = default;
}

public static class AIHazardStep
{
    public const float DamageFloorExitClearance = 0.28f;
    public const float DamageFloorExitClearanceMaxSeconds = 0.35f;
    public const float CombatFloorExitCooldownSeconds = 0.45f;
    private static readonly float[] FloorSamples = { 0.5f, 0.75f, 1f, 1.5f, 2f, 2.5f, 3f };
    private static readonly float[] Cos16 = FloorDirections(true);
    private static readonly float[] Sin16 = FloorDirections(false);

    private static float[] FloorDirections(bool cosine)
    {
        var values = new float[16];
        for (int i = 0; i < values.Length; i++)
        {
            double angle = i * Math.PI / 8;
            values[i] = (float)(cosine ? Math.Cos(angle) : Math.Sin(angle));
        }
        return values;
    }

    public static bool HasDamageFloorClearance(CombatGround g, float x, float y, float margin = DamageFloorExitClearance)
        => g == null || !g.Built || g.DamageFloorCount <= 0
            || (!g.IsDamageFloorAt(x, y) && !g.IsDamageFloorAt(x + margin, y) && !g.IsDamageFloorAt(x - margin, y)
                && !g.IsDamageFloorAt(x, y + margin) && !g.IsDamageFloorAt(x, y - margin));

    public static bool PickCombatFloorEscape(CombatGround g, float meX, float meY,
        float prefX, float prefY, bool hasPref, bool inFloorNow, bool hasLastDir,
        float lastDirX, float lastDirY, out float moveX, out float moveY,
        float tellX = 0f, float tellY = 0f, float tellZone = 0f)
    {
        moveX = moveY = 0f;
        if (g == null || !g.Built || g.DamageFloorCount <= 0) return false;
        float length = (float)Math.Sqrt(prefX * prefX + prefY * prefY);
        if (hasPref && length > 1e-6f) { prefX /= length; prefY /= length; }
        else hasPref = false;
        float best = float.NegativeInfinity;
        for (int i = 0; i < 16; i++)
        {
            float wx = Cos16[i], wy = Sin16[i];
            float run = g.FreeRun(meX, meY, wx, wy, 3f);
            if (run < 0.5f) continue;
            if (!inFloorNow && (g.IsDamageFloorAt(meX + wx * 0.25f, meY + wy * 0.25f)
                || g.IsDamageFloorAt(meX + wx * 0.5f, meY + wy * 0.5f))) continue;
            foreach (float dryDist in FloorSamples)
            {
                if (dryDist > run + 1e-4f) break;
                int tx = CombatGround.TileOf(meX + wx * dryDist), ty = CombatGround.TileOf(meY + wy * dryDist);
                if (!g.IsOpen(tx, ty) || g.IsDamageFloor(tx, ty)) continue;
                if (tellZone > 0f)
                {
                    float dx = tellX - meX, dy = tellY - meY;
                    float approach = Math.Min(dryDist, dx * wx + dy * wy);
                    if (approach > 0f)
                    {
                        float cx = dx - wx * approach, cy = dy - wy * approach;
                        float radius = tellZone + 0.35f;
                        if (cx * cx + cy * cy < radius * radius) break;
                    }
                }
                float score = -dryDist * 4f + Math.Min(run, 3f) * 0.25f;
                float beyond = dryDist + 0.5f;
                if (beyond <= run && !g.IsDamageFloorAt(meX + wx * beyond, meY + wy * beyond)) score += 1.5f;
                if (g.IsSlow(tx, ty)) score -= 0.5f;
                if (hasPref) score += (wx * prefX + wy * prefY) * 1.2f;
                if (hasLastDir) score += (wx * lastDirX + wy * lastDirY) * 0.35f;
                if (score > best) { best = score; moveX = wx; moveY = wy; }
                break;
            }
        }
        return best > float.NegativeInfinity;
    }

    public static bool StepCombatFloorEscape(CombatGround g, float meX, float meY, float now,
        bool dodging, float prefX, float prefY, bool hasPref, ref CombatFloorEscapeState state,
        out float moveX, out float moveY, out bool inFloorNow,
        float tellX = 0f, float tellY = 0f, float tellZone = 0f)
    {
        state.ActiveThisTick = false;
        moveX = moveY = 0f;
        inFloorNow = false;
        if (g == null || !g.Built || g.DamageFloorCount <= 0) { state.Reset(); return false; }
        inFloorNow = g.IsDamageFloorAt(meX, meY);
        if (state.LastTickInFloor && !inFloorNow)
            state.ExitCooldownUntil = Math.Max(state.ExitCooldownUntil, now + CombatFloorExitCooldownSeconds);
        bool needExtend = !inFloorNow && (state.LastTickInFloor || state.Extending)
            && !HasDamageFloorClearance(g, meX, meY);
        state.LastTickInFloor = inFloorNow;
        if (dodging)
        {
            state.Extending = false;
            state.ExitSince = -1f;
            return false;
        }
        if (needExtend && !state.Extending) state.ExitSince = now;
        state.Extending = needExtend && now - state.ExitSince < DamageFloorExitClearanceMaxSeconds;
        if (!state.Extending) state.ExitSince = -1f;
        if (!inFloorNow && !state.Extending) { state.HasLastDir = false; return false; }
        if (!PickCombatFloorEscape(g, meX, meY, prefX, prefY, hasPref, inFloorNow,
            state.HasLastDir, state.LastDirX, state.LastDirY, out moveX, out moveY, tellX, tellY, tellZone)) return false;
        state.ActiveThisTick = true;
        state.LastDirX = moveX;
        state.LastDirY = moveY;
        state.HasLastDir = true;
        return true;
    }

    public const int AcidDamageConditionId = 17;
    public const int BurningConditionId = 29;
    public const float StepOffMaxSeconds = 0.6f;
    public const float StepOffMovedTiles = 1.2f;
    public const float MinStepDist = 1.2f;
    public const float MaxStepDist = 2.2f;
    public const float NonCombatRepeatWindowSeconds = 30f;
    public const int NonCombatRepeatMaxStreak = 3;
    public const float NonCombatRepeatLongCooldownSeconds = 30f;
    public const float RangedClearMaxSeconds = 6.0f;
    public const float RangedClearBlockedSeconds = 0.8f;
    public const float RangedClearBoxedRetrySeconds = 2.0f;
    public const float ProjDodgeMaxSeconds = 3.0f;
    public const float GuardEvalCacheSeconds = 2.0f;
    public const float ContHazardRetrySeconds = 0.6f;
    public const float ContHazardBoxedRetrySeconds = 1.5f;
    public const float ContHazardMaxSeconds = 2.0f;
    public const float ContHazardClearHoldSeconds = 0.15f;

    static readonly KeepAwayFoe[] NoFoes = new KeepAwayFoe[0];
    static readonly (int dx, int dy)[] Dirs4 = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    public static bool HasDamageFloorNear((int x, int y) tile, Func<int, int, bool> isDamageFloor)
    {
        if (isDamageFloor == null) return false;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (isDamageFloor(tile.x + dx, tile.y + dy)) return true;
        return false;
    }

    public static bool ShouldStartNonCombat(
        bool combatModeOn, bool inCombat, bool down, bool goalEligible, bool menuOrBlastWait,
        bool hurtRecent, bool onDamageFloor, bool hurtSuppressed, bool cooling, bool hasThreat)
        => !combatModeOn && !inCombat && !down && goalEligible && !menuOrBlastWait
           && hurtRecent && onDamageFloor && !hurtSuppressed && !cooling && !hasThreat;

    public static bool IsDamageFloor(int tileType, int tileset)
    {
        if (!AIGameFacts.StepEffects(tileType, tileset, out var eff) || eff == null) return false;
        for (int i = 0; i < eff.Count; i++)
        {
            int id = eff[i].conditionId;
            if (id == AcidDamageConditionId || id == BurningConditionId) return true;
        }
        return false;
    }

    public static bool PickSafeStep((int x, int y) start, Func<int, int, bool> open, Func<int, int, bool> isDamageFloor, out (int x, int y) dest, bool requireSafe = false)
    {
        dest = start;
        if (open == null) return false;
        var reach = AIKeepAwayPick.Reachable(start, open, NoFoes, maxSteps: AIKeepAwayPick.MaxSteps);
        if (reach.Count <= 1) return false;

        bool hasSafeBand = false, hasOpenBand = false, hasAnySafe = false, hasAny = false;
        (int x, int y) bestSafeBand = start, bestOpenBand = start, bestAnySafe = start, bestAny = start;
        int safeBandSteps = int.MaxValue, safeBandDistSq = int.MaxValue;
        int openBandScore = -1, openBandSteps = int.MaxValue;
        int anySafeSteps = int.MaxValue, anySafeDistSq = int.MaxValue;
        int anyOpenScore = -1, anySteps = int.MaxValue;

        foreach (var kv in reach)
        {
            var p = kv.Key;
            int steps = kv.Value;
            if (steps <= 0) continue;
            int dx = p.x - start.x, dy = p.y - start.y;
            int distSq = dx * dx + dy * dy;
            float d = (float)Math.Sqrt(distSq);
            bool inBand = d >= MinStepDist - 1e-4f && d <= MaxStepDist + 1e-4f;
            bool dmg = isDamageFloor != null && isDamageFloor(p.x, p.y);
            int openScore = OpenScore(p.x, p.y, open, isDamageFloor);

            if (inBand)
            {
                if (!dmg)
                {
                    if (!hasSafeBand || BetterSafe(steps, distSq, p, safeBandSteps, safeBandDistSq, bestSafeBand))
                    {
                        hasSafeBand = true;
                        bestSafeBand = p;
                        safeBandSteps = steps;
                        safeBandDistSq = distSq;
                    }
                }
                if (!hasOpenBand || BetterOpen(openScore, steps, p, openBandScore, openBandSteps, bestOpenBand))
                {
                    hasOpenBand = true;
                    bestOpenBand = p;
                    openBandScore = openScore;
                    openBandSteps = steps;
                }
            }

            if (!dmg)
            {
                if (!hasAnySafe || BetterSafe(steps, distSq, p, anySafeSteps, anySafeDistSq, bestAnySafe))
                {
                    hasAnySafe = true;
                    bestAnySafe = p;
                    anySafeSteps = steps;
                    anySafeDistSq = distSq;
                }
            }
            if (!hasAny || BetterOpen(openScore, steps, p, anyOpenScore, anySteps, bestAny))
            {
                hasAny = true;
                bestAny = p;
                anyOpenScore = openScore;
                anySteps = steps;
            }
        }

        if (hasSafeBand) { dest = bestSafeBand; return true; }
        if (requireSafe)
        {
            if (hasAnySafe) { dest = bestAnySafe; return true; }
            return false;
        }
        if (hasOpenBand) { dest = bestOpenBand; return true; }
        if (hasAnySafe) { dest = bestAnySafe; return true; }
        if (hasAny) { dest = bestAny; return true; }
        return false;
    }

    static int OpenScore(int x, int y, Func<int, int, bool> open, Func<int, int, bool> isDamageFloor)
    {
        int openN = 0, safeN = 0;
        for (int i = 0; i < Dirs4.Length; i++)
        {
            int nx = x + Dirs4[i].dx, ny = y + Dirs4[i].dy;
            if (!open(nx, ny)) continue;
            openN++;
            if (isDamageFloor == null || !isDamageFloor(nx, ny)) safeN++;
        }
        return openN * 8 + safeN;
    }

    static bool BetterSafe(int steps, int distSq, (int x, int y) p, int curSteps, int curDistSq, (int x, int y) cur)
    {
        if (steps != curSteps) return steps < curSteps;
        if (distSq != curDistSq) return distSq < curDistSq;
        if (p.x != cur.x) return p.x < cur.x;
        return p.y < cur.y;
    }

    static bool BetterOpen(int score, int steps, (int x, int y) p, int curScore, int curSteps, (int x, int y) cur)
    {
        if (score != curScore) return score > curScore;
        if (steps != curSteps) return steps < curSteps;
        if (p.x != cur.x) return p.x < cur.x;
        return p.y < cur.y;
    }

    // One attack foretold near me: a circle (a melee attack, a jump's landing) or a lane (a charge). Pad: the spare that Radius / LaneHalfW have
    // over what the attack reaches. Left: seconds until its preparation ends (a jump in the air: until it lands), -1 not read. Hit: its one hit
    // on me as the fight reckons it, 0 not reckoned.
    public struct NonCombatTellThreat
    {
        public int EntityId;
        public float X, Y;
        public float Radius;
        public bool IsLane;
        public float DirX, DirY;
        public float LaneLen, LaneHalfW;
        public float Pad, Left;
        public int Hit;
        public bool Blocked;
    }

    // how far a sidestep walks that is `pen` tiles deep in a tell
    static float TellStep(float pen) => Math.Max(1.0f, pen + 0.9f);

    // What still hits me when I walk the unit way (wx, wy) ((0, 0): stand): the hits of the tells in whose reach I am then, added up. Then: when
    // the tell's preparation ends, at `walk` tiles/s; that not read: a sidestep's length on (no step when I cannot walk). Only what is shut
    // shortens the walk. A hit not reckoned counts as the largest one that is, with none reckoned as 1 (the sum is their number).
    public static int Remains(float meX, float meY, float wx, float wy, float walk, float swingLeft, CombatGround g, IReadOnlyList<NonCombatTellThreat> tells, CombatScriptParams P)
        => Remains(meX, meY, wx, wy, walk, swingLeft, g, tells, P, out _);
    // read: every hit in the sum was reckoned
    public static int Remains(float meX, float meY, float wx, float wy, float walk, float swingLeft, CombatGround g, IReadOnlyList<NonCombatTellThreat> tells, CombatScriptParams P, out bool read)
    {
        int largest = 1, sum = 0;
        read = true;
        for (int i = 0; i < tells.Count; i++) largest = Math.Max(largest, tells[i].Hit);
        for (int i = 0; i < tells.Count; i++)
        {
            var t = tells[i];
            float d = t.Left >= 0f ? walk * AICombatMany.WalkSeconds(t.Left, swingLeft, P) : walk > 0f ? TellStep(ThreatPenetration(meX, meY, t)) : 0f;
            d = AICombatMany.OpenWalk(meX, meY, wx, wy, d, g);
            if (ThreatPenetration(meX + wx * d, meY + wy * d, t) > t.Pad) { sum += t.Hit > 0 ? t.Hit : largest; read &= t.Hit > 0; }
        }
        return sum;
    }

    static readonly float[] TellAngles = { 0f, 45f, -45f, 90f, -90f, 135f, -135f, 180f };

    // Evaluates active nearby enemy attack tells (melee AoE, jump landing, charge lane) for non-combat sidestepping.
    public static bool EvaluateNonCombatTellSidestep(
        float meX, float meY,
        IReadOnlyList<NonCombatTellThreat> threats,
        CombatGround g,
        out float moveX, out float moveY, out int threatId)
    {
        moveX = 0f; moveY = 0f; threatId = -1;
        if (threats == null || threats.Count == 0) return false;

        int primaryIdx = -1;
        float worstPen = float.NegativeInfinity;
        for (int i = 0; i < threats.Count; i++)
        {
            var t = threats[i];
            float pen = ThreatPenetration(meX, meY, t);
            if (pen >= 0f && pen > worstPen)
            {
                worstPen = pen;
                primaryIdx = i;
            }
        }
        if (primaryIdx < 0) return false;

        var primary = threats[primaryIdx];
        threatId = primary.EntityId;
        float baseX, baseY;
        if (primary.IsLane)
        {
            float lx = meX - primary.X, ly = meY - primary.Y;
            float side = lx * (-primary.DirY) + ly * primary.DirX;
            float sign = side >= 0f ? 1f : -1f;
            baseX = -primary.DirY * sign;
            baseY = primary.DirX * sign;
        }
        else
        {
            float dx = meX - primary.X, dy = meY - primary.Y;
            float l = (float)Math.Sqrt(dx * dx + dy * dy);
            baseX = l > 1e-4f ? dx / l : 1f;
            baseY = l > 1e-4f ? dy / l : 0f;
        }

        float bestScore = float.NegativeInfinity;
        int bestIdx = -1;
        for (int k = 0; k < TellAngles.Length; k++)
        {
            double rad = TellAngles[k] * Math.PI / 180.0;
            float cs = (float)Math.Cos(rad), sn = (float)Math.Sin(rad);
            float cx = baseX * cs - baseY * sn;
            float cy = baseX * sn + baseY * cs;
            float run = (g != null && g.Built) ? g.FreeRun(meX, meY, cx, cy, 4.0f) : 4.0f;
            float step = Math.Min(run, TellStep(worstPen));
            float ex = meX + cx * step, ey = meY + cy * step;

            float maxEndPen = float.NegativeInfinity;
            for (int j = 0; j < threats.Count; j++)
            {
                float pEnd = ThreatPenetration(ex, ey, threats[j]);
                if (pEnd > maxEndPen) maxEndPen = pEnd;
            }
            bool clearsAll = maxEndPen < -0.25f && run >= 0.7f;
            float score = (clearsAll ? 100f : 0f) - maxEndPen * 12f + Math.Min(run, 3.0f) * 2f - k * 0.25f;
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = k;
                moveX = cx;
                moveY = cy;
            }
        }
        if (bestIdx >= 0) return true;
        moveX = baseX; moveY = baseY;
        return true;
    }

    static float ThreatPenetration(float px, float py, in NonCombatTellThreat t)
    {
        if (t.IsLane)
        {
            float lx = px - t.X, ly = py - t.Y;
            float proj = lx * t.DirX + ly * t.DirY;
            if (proj < -0.5f || proj > t.LaneLen) return -10f;
            float perp = Math.Abs(lx * (-t.DirY) + ly * t.DirX);
            return t.LaneHalfW - perp;
        }
        float dx = px - t.X, dy = py - t.Y;
        float d = (float)Math.Sqrt(dx * dx + dy * dy);
        return t.Radius - d;
    }

    public enum NonCombatDodgeKind { None = 0, Projectile = 1, Tell = 2 }

    public struct NonCombatDodgeOut
    {
        public NonCombatDodgeKind Kind;
        public float MoveX, MoveY;
        public bool Hold;
        public bool InTail;
        public int ProjCount;
        public int TellId;
        public bool TellBlocked;
    }

    public static bool IsPassiveProjectileHold(in NonCombatDodgeOut d)
        => d.Kind == NonCombatDodgeKind.Projectile && d.Hold && d.TellId < 0;

    public struct UnguardedRangedFoe
    {
        public int EntityId;
        public string Name;
        public float X, Y;
        public float Dist;
        public float RangeMax;
        public float Zone;
    }

    public sealed class RangedCoverScratch
    {
        public const int Half = 7;
        public const int Side = Half * 2 + 1;
        public const int MaxCells = Side * Side;
        internal readonly int[] Dist = new int[MaxCells];
        internal readonly int[] QueueX = new int[MaxCells];
        internal readonly int[] QueueY = new int[MaxCells];
        internal readonly int[] VisitedStamp = new int[MaxCells];
        internal int Stamp;
    }

    // True when a living non-boss ranged foe is targeting a teammate in view, not guarded/helpable, and threatens checkPos.
    public static bool IsUnguardedRangedHazard(
        bool alive, bool isRanged, bool isBoss, bool targetsMe, bool recentlyHitMe,
        bool targetsMateInView, bool isGuarding, bool canGuardHelp,
        float distAtCheck, bool blockedAtCheck, float effRange, CombatScriptParams P)
        => alive && isRanged && !isBoss && !targetsMe && !recentlyHitMe
           && targetsMateInView && !isGuarding && !canGuardHelp
           && AICombatFlee.RangedThreat(distAtCheck, blockedAtCheck, effRange, P);

    public const int UnknownHitWeight = 9999;

    [ThreadStatic]
    private static List<int> _dodgeMet;

    private static int NonCombatShotCost(
        V2 me, V2 mv, float body, float walk, CombatGround g,
        IReadOnlyList<LiveProjectile> projs, in RangeLiveOut liveOut,
        Func<int, int> shotHitOf, List<int> met, float hitLagSec = 0f, float stepLook = 0.7f)
    {
        if (projs == null || projs.Count == 0) return 0;
        met.Clear();
        bool isStand = mv.x == 0f && mv.y == 0f;
        bool safe = liveOut.Hold
            ? (isStand || AICombatRange.LiveKeepsClear(me, mv, walk, body, projs, AICombatRange.HoldLook, met, hitLagSec))
            : AICombatRange.LiveWalksOut(me, mv, body, walk, g, projs, liveOut, met, hitLagSec, stepLook);
        if (safe) return 0;
        if (met.Count == 0) return UnknownHitWeight;
        long sum = 0;
        for (int i = 0; i < met.Count; i++)
        {
            int h = shotHitOf != null ? shotHitOf(met[i]) : 0;
            sum += h > 0 ? h : UnknownHitWeight;
        }
        return sum > int.MaxValue ? int.MaxValue : (int)sum;
    }

    // Combines live enemy projectiles and nearby attack tells in non-combat; avoids both when possible,
    // else picks the candidate direction (including standing clear) minimizing remaining tell + projectile damage.
    public static NonCombatDodgeOut PickNonCombatDodge(
        float meX, float meY, float body, float walk, CombatGround g,
        IReadOnlyList<LiveProjectile> projs, in RangeLiveOut liveOut, bool hasProj,
        Func<int, int> shotHitOf,
        IReadOnlyList<NonCombatTellThreat> tells, CombatScriptParams P, float hitLagSec = 0f)
    {
        var res = new NonCombatDodgeOut { TellId = -1 };
        float tmx = 0f, tmy = 0f;
        int tid = -1;
        bool hasTell = tells != null && tells.Count > 0
            && EvaluateNonCombatTellSidestep(meX, meY, tells, g, out tmx, out tmy, out tid);
        bool tellBlocked = false;
        float worstPen = 0f;
        if (hasTell)
        {
            for (int i = 0; i < tells.Count; i++)
            {
                var t = tells[i];
                if (t.EntityId == tid && t.Blocked) tellBlocked = true;
                float pen = ThreatPenetration(meX, meY, t);
                if (pen > worstPen) worstPen = pen;
            }
        }
        if (!hasProj && !hasTell) return res;
        if (hasProj && !hasTell)
        {
            res.Kind = NonCombatDodgeKind.Projectile;
            res.MoveX = liveOut.Hold ? 0f : liveOut.MoveX;
            res.MoveY = liveOut.Hold ? 0f : liveOut.MoveY;
            res.Hold = liveOut.Hold;
            res.InTail = liveOut.Hold && liveOut.InTail;
            res.ProjCount = liveOut.Count;
            return res;
        }
        if (!hasProj)
        {
            res.Kind = NonCombatDodgeKind.Tell;
            res.MoveX = tmx;
            res.MoveY = tmy;
            res.TellId = tid;
            res.TellBlocked = tellBlocked;
            return res;
        }

        // Both projectile and attack tell are active: evaluate each candidate direction (including standing)
        // by remaining tell damage + hitting projectile damage (unknown-damage projectile weighted highest).
        var me = new V2(meX, meY);
        var met = _dodgeMet ?? (_dodgeMet = new List<int>(8));
        float baseL = (float)Math.Sqrt(tmx * tmx + tmy * tmy);
        float baseX = baseL > 1e-4f ? tmx / baseL : 1f;
        float baseY = baseL > 1e-4f ? tmy / baseL : 0f;
        bool hasLiveMove = !liveOut.Hold && (liveOut.MoveX * liveOut.MoveX + liveOut.MoveY * liveOut.MoveY > 1e-6f);
        int moveCands = TellAngles.Length + (hasLiveMove ? 1 : 0);
        int totalCands = moveCands + 1;   // final candidate is (0, 0) stand

        bool hasBest = false;
        long bestDmg = long.MaxValue;
        float bestTie = float.NegativeInfinity;
        float bestX = 0f, bestY = 0f;
        bool bestStand = true;
        int bestTellCost = int.MaxValue, bestProjCost = int.MaxValue;
        bool built = g != null && g.Built;

        for (int k = 0; k < totalCands; k++)
        {
            bool isStand = k == moveCands;
            float cx = 0f, cy = 0f;
            float run = 0f;
            if (!isStand)
            {
                if (k < TellAngles.Length)
                {
                    double rad = TellAngles[k] * Math.PI / 180.0;
                    float cs = (float)Math.Cos(rad), sn = (float)Math.Sin(rad);
                    cx = baseX * cs - baseY * sn;
                    cy = baseX * sn + baseY * cs;
                }
                else
                {
                    cx = liveOut.MoveX;
                    cy = liveOut.MoveY;
                }
                float cl = (float)Math.Sqrt(cx * cx + cy * cy);
                if (cl < 1e-4f) continue;
                cx /= cl; cy /= cl;
                if (built && !g.StepOk(meX, meY, cx, cy, P.StepLook, out _, out _, out _)) continue;
                run = built ? g.FreeRun(meX, meY, cx, cy, 4.0f) : 4.0f;
            }

            int tellCost = Remains(meX, meY, cx, cy, walk, 0f, g, tells, P);
            int projCost = NonCombatShotCost(me, new V2(cx, cy), body, walk, g, projs, liveOut, shotHitOf, met, hitLagSec, P.StepLook);
            long totalDmg = (long)tellCost + projCost;

            float step = isStand ? 0f : Math.Min(run, TellStep(worstPen));
            float ex = meX + cx * step, ey = meY + cy * step;
            float maxEndPen = float.NegativeInfinity;
            for (int j = 0; j < tells.Count; j++)
            {
                float pEnd = ThreatPenetration(ex, ey, tells[j]);
                if (pEnd > maxEndPen) maxEndPen = pEnd;
            }
            bool clearsBothPad = !isStand && totalDmg == 0 && run >= 0.7f && maxEndPen < -0.25f;
            float tie = (clearsBothPad ? 100f : 0f) - maxEndPen * 12f + Math.Min(run, 3.0f) * 2f - k * 0.25f;

            if (!hasBest || totalDmg < bestDmg || (totalDmg == bestDmg && tie > bestTie))
            {
                hasBest = true;
                bestDmg = totalDmg;
                bestTie = tie;
                bestX = cx;
                bestY = cy;
                bestStand = isStand;
                bestTellCost = tellCost;
                bestProjCost = projCost;
            }
        }

        res.ProjCount = liveOut.Count;
        res.TellId = tid;
        res.TellBlocked = tellBlocked;
        if (bestStand)
        {
            res.Kind = NonCombatDodgeKind.Projectile;
            res.MoveX = 0f;
            res.MoveY = 0f;
            res.Hold = true;
            return res;
        }
        res.MoveX = bestX;
        res.MoveY = bestY;
        res.Hold = false;
        if (bestProjCost == 0 && bestTellCost == 0)
            res.Kind = liveOut.Hold ? NonCombatDodgeKind.Tell : NonCombatDodgeKind.Projectile;
        else if (bestProjCost == 0)
            res.Kind = NonCombatDodgeKind.Projectile;
        else if (bestTellCost == 0)
            res.Kind = NonCombatDodgeKind.Tell;
        else
            res.Kind = bestProjCost <= bestTellCost ? NonCombatDodgeKind.Projectile : NonCombatDodgeKind.Tell;
        return res;
    }

    // Evaluates 16 candidate directions plus standing (0, 0) against all nearby tells and live projectile cost.
    public static bool PickSideTellDodge(
        float meX, float meY, float awayX, float awayY,
        float walk, float swingLeft, CombatGround g,
        IReadOnlyList<NonCombatTellThreat> tells, Func<float, float, int> shotCost,
        CombatScriptParams P, out float moveX, out float moveY)
    {
        moveX = 0f; moveY = 0f;
        if (tells == null || tells.Count == 0) return false;
        float al = (float)Math.Sqrt(awayX * awayX + awayY * awayY);
        float bx = al > 1e-4f ? awayX / al : 1f;
        float by = al > 1e-4f ? awayY / al : 0f;
        bool built = g != null && g.Built;
        float probeBase = Math.Max(1.0f, walk * 0.35f);

        bool hasBest = false;
        bool bestStepOk = false;
        int bestLeft = int.MaxValue;
        float bestPen = float.PositiveInfinity;
        float bestRun = -1f;
        int bestK = int.MaxValue;
        float bestX = 0f, bestY = 0f;

        for (int k = 0; k < AICombatMany.Ways; k++)
        {
            AICombatMany.Way(bx, by, k, out float wx, out float wy);
            bool stepOk = !built || g.StepOk(meX, meY, wx, wy, P.StepLook, out _, out _, out _);
            int left = Remains(meX, meY, wx, wy, walk, swingLeft, g, tells, P) + (shotCost != null ? shotCost(wx, wy) : 0);
            float run = built ? g.FreeRun(meX, meY, wx, wy, 3.0f) : 3.0f;
            float probe = Math.Min(run, probeBase);
            float ex = meX + wx * probe, ey = meY + wy * probe;
            float maxEndPen = float.NegativeInfinity;
            for (int j = 0; j < tells.Count; j++)
            {
                float pEnd = ThreatPenetration(ex, ey, tells[j]);
                if (pEnd > maxEndPen) maxEndPen = pEnd;
            }

            bool better = !hasBest
                || (stepOk != bestStepOk ? stepOk
                    : left != bestLeft ? left < bestLeft
                    : Math.Abs(maxEndPen - bestPen) > 1e-3f ? maxEndPen < bestPen
                    : Math.Abs(run - bestRun) > 1e-3f ? run > bestRun
                    : k < bestK);
            if (better)
            {
                hasBest = true;
                bestStepOk = stepOk;
                bestLeft = left;
                bestPen = maxEndPen;
                bestRun = run;
                bestK = k;
                bestX = wx;
                bestY = wy;
            }
        }

        int standLeft = Remains(meX, meY, 0f, 0f, walk, swingLeft, g, tells, P) + (shotCost != null ? shotCost(0f, 0f) : 0);
        if (!hasBest || standLeft < bestLeft)
        {
            moveX = 0f; moveY = 0f;
            return true;
        }
        if (bestStepOk || bestRun > 0.1f)
        {
            moveX = bestX; moveY = bestY;
            return true;
        }
        return false;
    }

    // Zero-allocation 15x15 BFS finding the nearest open tile that breaks line-of-sight or exits range of all unguarded ranged foes.
    public static bool PickRangedCoverStep<TReader>(
        int startX, int startY, CombatGround g,
        IReadOnlyList<UnguardedRangedFoe> foes, ref TReader fireReader,
        RangedCoverScratch scratch, CombatScriptParams P,
        out int destX, out int destY)
        where TReader : struct, AICombatFire.IFireCellReader
    {
        destX = startX; destY = startY;
        if (foes == null || foes.Count == 0 || scratch == null) return false;
        const int half = RangedCoverScratch.Half;
        const int side = RangedCoverScratch.Side;

        int stamp = ++scratch.Stamp;
        if (stamp <= 0)
        {
            Array.Clear(scratch.VisitedStamp, 0, scratch.VisitedStamp.Length);
            stamp = scratch.Stamp = 1;
        }

        int startIdx = half * side + half;
        scratch.VisitedStamp[startIdx] = stamp;
        scratch.Dist[startIdx] = 0;
        scratch.QueueX[0] = startX;
        scratch.QueueY[0] = startY;
        int head = 0, tail = 1;

        bool found = false;
        int bestSteps = int.MaxValue;
        float bestMinDist = -1f;

        while (head < tail)
        {
            int px = scratch.QueueX[head];
            int py = scratch.QueueY[head];
            head++;
            int pIdx = (py - startY + half) * side + (px - startX + half);
            int pSteps = scratch.Dist[pIdx];

            if (pSteps > 0)
            {
                if (found && pSteps > bestSteps) break;
                bool safeAll = true;
                float minFoeDist = float.MaxValue;
                for (int fIdx = 0; fIdx < foes.Count; fIdx++)
                {
                    var f = foes[fIdx];
                    float dx = px - f.X, dy = py - f.Y;
                    float d = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (d < minFoeDist) minFoeDist = d;
                    if (d <= f.Zone + 0.5f) { safeAll = false; break; }
                    float effRange = f.RangeMax > 0f ? f.RangeMax : P.ShootMaxTiles;
                    if (d <= effRange + P.RangedClearPad)
                    {
                        int ex = AICombatFire.CellOf(f.X), ey = AICombatFire.CellOf(f.Y);
                        if (!AICombatFire.LineShut(px, py, f.X, f.Y, px, py, ex, ey, ref fireReader, out _, out _, out _))
                        {
                            safeAll = false;
                            break;
                        }
                    }
                }
                if (safeAll)
                {
                    if (!found || pSteps < bestSteps || (pSteps == bestSteps && minFoeDist > bestMinDist + 1e-3f))
                    {
                        found = true;
                        bestSteps = pSteps;
                        bestMinDist = minFoeDist;
                        destX = px;
                        destY = py;
                    }
                }
            }

            if (pSteps >= half) continue;
            for (int d = 0; d < Dirs4.Length; d++)
            {
                int nx = px + Dirs4[d].dx;
                int ny = py + Dirs4[d].dy;
                int rx = nx - startX + half;
                int ry = ny - startY + half;
                if (rx < 0 || rx >= side || ry < 0 || ry >= side) continue;
                int nIdx = ry * side + rx;
                if (scratch.VisitedStamp[nIdx] == stamp) continue;
                if (g != null && g.Built && !g.IsOpen(nx, ny)) continue;
                scratch.VisitedStamp[nIdx] = stamp;
                scratch.Dist[nIdx] = pSteps + 1;
                scratch.QueueX[tail] = nx;
                scratch.QueueY[tail] = ny;
                tail++;
            }
        }
        return found;
    }
}
