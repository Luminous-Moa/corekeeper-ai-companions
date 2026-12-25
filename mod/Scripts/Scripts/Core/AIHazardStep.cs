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

public static class AIHazardStep
{
    public const int AcidDamageConditionId = 17;
    public const int BurningConditionId = 29;
    public const float StepOffMaxSeconds = 0.6f;
    public const float StepOffMovedTiles = 1.2f;
    public const float MinStepDist = 1.2f;
    public const float MaxStepDist = 2.2f;
    public const float NonCombatRepeatWindowSeconds = 30f;
    public const int NonCombatRepeatMaxStreak = 3;
    public const float NonCombatRepeatLongCooldownSeconds = 30f;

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

    public static bool PickSafeStep((int x, int y) start, Func<int, int, bool> open, Func<int, int, bool> isDamageFloor, out (int x, int y) dest)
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
}
