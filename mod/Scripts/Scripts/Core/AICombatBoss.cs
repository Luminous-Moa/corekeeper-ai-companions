// Unity-free boss combat rules, supported specs, arena orbit, hazard evasion, and kill confirmation.
using System;
using System.Collections.Generic;

[Flags]
public enum BossCapabilities : ushort
{
    None = 0,
    MobileSingle = 1 << 0,
    MultiSegment = 1 << 1,
    PatrolToEnrage = 1 << 2,
    OrbitalIntercept = 1 << 3,
    JumpLandingBox = 1 << 4,
    EvadesMeleeWindup = 1 << 5,
    DetectPositionJumpTeleport = 1 << 6,
    MortarBlocksMelee = 1 << 7,
}

public enum BossAction : byte
{
    None = 0,
    OrbitAttack = 1,
    EvadeHazard = 2,
    EvadeAndHeal = 3,
    AttackPriority = 4,
    Retreat = 5,
}

public enum BossHazardKind : byte
{
    Circle = 0,
    Box = 1,
    Line = 2,
}

public enum BossSlimePhase : byte
{
    None = 0,
    Anticipation = 1,
    InAir = 2,
    Landing = 3,
    IdleAfterLanding = 4,
}

public struct BossSpec
{
    public int ObjectId;
    public string Name;
    public BossCapabilities Caps;
    public float ResetRadius;
    public float SafeRadius;
    public float RangedMin;
    public float RangedMax;
    public float MeleeMin;
    public float MeleeMax;
    public float BodyRadius;
    public float SenseRange;
    public float SegmentHeadSlack;
    public float MinRangedShootMax;
    public float MeleeEvadeDist;
    public float TeleportEvadeDist;
    public float TeleportJumpSq;
    public float PatrolMinionPriorityDist;
    public float AmbushWaitSeconds;
    public int PatrolPassLimit;
    public float PassOutDist;
    public float PassReengageDist;

    public readonly bool HasCap(BossCapabilities cap) => cap != BossCapabilities.None && (Caps & cap) == cap;
    public readonly bool IsMobileSingle => HasCap(BossCapabilities.MobileSingle);
    public readonly bool HasMultiSegments => HasCap(BossCapabilities.MultiSegment);
    public readonly bool HasPatrolToEnrage => HasCap(BossCapabilities.PatrolToEnrage);
    public readonly bool SupportsOrbitalIntercept => HasCap(BossCapabilities.OrbitalIntercept);
    public readonly bool HasJumpLandingBox => HasCap(BossCapabilities.JumpLandingBox);
    public readonly bool EvadesMeleeWindup => HasCap(BossCapabilities.EvadesMeleeWindup);
    public readonly bool DetectPositionJumpTeleport => HasCap(BossCapabilities.DetectPositionJumpTeleport);
    public readonly bool MortarBlocksMelee => HasCap(BossCapabilities.MortarBlocksMelee);
}

public struct BossHostSignal
{
    public bool HasHost;
    public bool HostWasLastAttacker;
    public bool HostHitRecently;
    public bool BossInCombat;
    public bool BossDamaged;
    public bool BossTargetsHost;
    public bool HostInArena;
    public bool BossIsReseting;
    public bool BossEnraged;
}

public struct BossHazard
{
    public BossHazardKind Kind;
    public float X;
    public float Y;
    public float HalfW;
    public float HalfH;
    public float DirX;
    public float DirY;

    public static BossHazard Circle(float x, float y, float radius)
        => new BossHazard { Kind = BossHazardKind.Circle, X = x, Y = y, HalfW = radius, HalfH = radius };

    public static BossHazard Box(float x, float y, float halfW, float halfH)
        => new BossHazard { Kind = BossHazardKind.Box, X = x, Y = y, HalfW = halfW, HalfH = halfH };

    public static BossHazard Line(float x, float y, float dirX, float dirY, float halfW, float length)
        => new BossHazard { Kind = BossHazardKind.Line, X = x, Y = y, DirX = dirX, DirY = dirY, HalfW = halfW, HalfH = length };
}

public struct BossPriorityTarget
{
    public float X;
    public float Y;
    public float Dist;
    public bool IsHealingOrb;
    public bool LineOpen;
}

public struct BossFrameIn
{
    public float Now;
    public BossSpec Spec;
    public float MeX;
    public float MeY;
    public float BossX;
    public float BossY;
    public float ArenaX;
    public float ArenaY;
    public float HpFrac;
    public bool WantEatNow;
    public bool HasEmergencyRecovery;
    public int ConsecutiveDowns;
    public bool HasRanged;
    public bool HasMelee;
    public bool BossLineOpen;
    public float ShootMax;
    public bool PhaseInvulnerable;
    public BossSlimePhase SlimePhase;
    public bool BossMeleeWinding;
    public float BossFaceX;
    public float BossFaceY;
    public bool BossJustTeleported;
    public bool BossMortarActive;
    public BossHazard[] Hazards;
    public int HazardCount;
    public bool HasPriority;
    public BossPriorityTarget Priority;
    public bool BossEnraged;
    public bool ArenaUnbound;
    public bool HasAimPoint;
    public float AimX;
    public float AimY;
    public bool AimLineOpen;
}

public struct BossStepOut
{
    public BossAction Action;
    public float MoveX;
    public float MoveY;
    public float FaceX;
    public float FaceY;
    public bool WantAttack;
    public bool UseRanged;
    public bool TargetPriority;
    public bool AllWaysBlocked;
    public string Why;
}

public sealed class BossMemory
{
    public readonly float[] WayRun = new float[16];

    public int OrbitSign = 1;
    public float OrbitSignAt = -99f;
    public float LastMoveX;
    public float LastMoveY;
    public bool HasLastMove;
    public float LastTeleportAt = -99f;
    public float LastBossX;
    public float LastBossY;
    public bool HasBossPos;
    public bool HasArenaFallback;
    public float FallbackArenaX;
    public float FallbackArenaY;

    public float BlockedSince = -1f;
    public float OutsideSince = -1f;
    public float BestOutsideDist = float.MaxValue;
    public float NoProgressSince = -1f;

    public void Reset()
    {
        OrbitSign = 1;
        OrbitSignAt = -99f;
        LastMoveX = 0f;
        LastMoveY = 0f;
        HasLastMove = false;
        LastTeleportAt = -99f;
        LastBossX = 0f;
        LastBossY = 0f;
        HasBossPos = false;
        HasArenaFallback = false;
        FallbackArenaX = 0f;
        FallbackArenaY = 0f;
        BlockedSince = -1f;
        OutsideSince = -1f;
        BestOutsideDist = float.MaxValue;
        NoProgressSince = -1f;
    }
}

public struct BossPatrolPassTracker
{
    public int FailCount;
    public bool SawPatrol;

    public void Reset()
    {
        FailCount = 0;
        SawPatrol = false;
    }

    public void NoteEnraged()
    {
        SawPatrol = false;
        FailCount = 0;
    }

    public void NoteEngage(bool enraged, float dist, float reengageDist)
    {
        if (enraged)
        {
            NoteEnraged();
            return;
        }
        if (!AICombatBoss.IsFinite(dist) || !AICombatBoss.IsFinite(reengageDist) || reengageDist <= 0f) return;
        if (dist <= reengageDist)
            SawPatrol = true;
    }

    public bool TryNotePassOut(bool isSameHuntTarget, bool enraged, float dist, float passOutDist, int passLimit, out int failCount)
    {
        if (!isSameHuntTarget || enraged || !SawPatrol
            || !AICombatBoss.IsFinite(dist) || !AICombatBoss.IsFinite(passOutDist) || passOutDist <= 0f || passLimit <= 0
            || dist <= passOutDist)
        {
            failCount = FailCount;
            return false;
        }
        FailCount++;
        SawPatrol = false;
        failCount = FailCount;
        return FailCount >= passLimit;
    }
}

public static class AICombatBoss
{
    public const int SlimeBossId = 3020;
    public const int PoisonSlimeBossId = 3023;
    public const int SlipperySlimeBossId = 3024;
    public const int KingSlimeId = 3025;
    public const int LavaSlimeBossId = 3028;
    public const int LarvaHiveBossId = 3005;
    public const int ShamanBossId = 3058;
    public const int BossLarvaId = 3003;

    public const float BossSenseRange = 22f;
    public const float SlimeLandingHalfW = 3.4f;
    public const float SlimeLandingHalfH = 2.4f;
    public const float MortarDangerRadius = 2.2f;
    public const float MinContinuousHazardRadius = 1.3f;
    public const float ContinuousHazardPad = 0.5f;
    public const float GhormSegmentHazardRadius = 3.9f;
    public const float GhormMeleeSegmentHazardRadius = 3.05f;
    public const float GhormPatrolLineLen = 17f;
    public const float GhormCombatLineLen = 22f;
    public const float GhormLineHalfW = 4.5f;
    public const float MinionPriorityDist = 5.0f;
    public const float HealPriorityHpFrac = 0.55f;
    public const float GiveUpHpFrac = 0.25f;
    public const int GiveUpDowns = 2;
    public const float StallBlockedSeconds = 3.0f;
    public const float StallOutsideSeconds = 4.0f;
    public const float StallNoProgressSeconds = 8.0f;

    static readonly BossSpec[] SupportedSpecs = BuildSpecs();
    static readonly float[] Cos16 = BuildTrig(true);
    static readonly float[] Sin16 = BuildTrig(false);

    public static int SupportedCount => SupportedSpecs.Length;
    public static float MaxBossScanRange { get; } = ComputeMaxBossScanRange();

    static float ComputeMaxBossScanRange()
    {
        float max = 0f;
        for (int i = 0; i < SupportedSpecs.Length; i++)
        {
            float range = SupportedSpecs[i].SenseRange + SupportedSpecs[i].SegmentHeadSlack;
            if (range > max) max = range;
        }
        return max > 0f ? max : BossSenseRange;
    }

    static BossSpec[] BuildSpecs() => new[]
    {
        SlimeSpec(SlimeBossId, "SlimeBoss"),
        SlimeSpec(PoisonSlimeBossId, "PoisonSlimeBoss"),
        SlimeSpec(SlipperySlimeBossId, "SlipperySlimeBoss"),
        SlimeSpec(KingSlimeId, "KingSlime"),
        SlimeSpec(LavaSlimeBossId, "LavaSlimeBoss"),
        new BossSpec
        {
            ObjectId = LarvaHiveBossId,
            Name = "LarvaHiveBoss",
            Caps = BossCapabilities.MortarBlocksMelee,
            ResetRadius = 20f,
            SafeRadius = 16f,
            RangedMin = 7.5f,
            RangedMax = 11.5f,
            MeleeMin = 3.0f,
            MeleeMax = 5.0f,
            BodyRadius = 2.0f,
            SenseRange = BossSenseRange,
        },
        new BossSpec
        {
            ObjectId = ShamanBossId,
            Name = "ShamanBoss",
            Caps = BossCapabilities.EvadesMeleeWindup | BossCapabilities.DetectPositionJumpTeleport,
            ResetRadius = 9.2f,
            SafeRadius = 7.5f,
            RangedMin = 5.0f,
            RangedMax = 7.0f,
            MeleeMin = 2.5f,
            MeleeMax = 4.5f,
            BodyRadius = 0.9f,
            SenseRange = BossSenseRange,
            MeleeEvadeDist = 5.2f,
            TeleportEvadeDist = 3.0f,
            TeleportJumpSq = 6.25f,
        },
        new BossSpec
        {
            ObjectId = BossLarvaId,
            Name = "BossLarva",
            Caps = BossCapabilities.MobileSingle | BossCapabilities.MultiSegment | BossCapabilities.PatrolToEnrage | BossCapabilities.OrbitalIntercept,
            ResetRadius = 30f,
            SafeRadius = 26f,
            RangedMin = 6.5f,
            RangedMax = 11.5f,
            MeleeMin = 3.1f,
            MeleeMax = 3.6f,
            BodyRadius = 3.0f,
            SenseRange = 26f,
            SegmentHeadSlack = 18f,
            MinRangedShootMax = 16f,
            PatrolMinionPriorityDist = 2.5f,
            AmbushWaitSeconds = 260f,
            PatrolPassLimit = 2,
            PassOutDist = 26f,
            PassReengageDist = 22f,
        },
    };

    static BossSpec SlimeSpec(int id, string name) => new BossSpec
    {
        ObjectId = id,
        Name = name,
        Caps = BossCapabilities.JumpLandingBox,
        ResetRadius = 25f,
        SafeRadius = 20f,
        RangedMin = 7.0f,
        RangedMax = 12.0f,
        MeleeMin = 5.0f,
        MeleeMax = 7.0f,
        BodyRadius = 1.8f,
        SenseRange = BossSenseRange,
    };

    static float[] BuildTrig(bool cos)
    {
        var a = new float[16];
        for (int i = 0; i < 16; i++)
        {
            double rad = i * 22.5 * Math.PI / 180.0;
            a[i] = (float)(cos ? Math.Cos(rad) : Math.Sin(rad));
        }
        return a;
    }

    // Supported early bosses.
    public static string SupportedNamesJoined(string sep = "·")
    {
        if (SupportedSpecs.Length == 0) return "";
        if (sep == null) sep = "";
        var names = new string[SupportedSpecs.Length];
        for (int i = 0; i < SupportedSpecs.Length; i++)
            names[i] = SupportedSpecs[i].Name;
        return string.Join(sep, names);
    }

    public static bool IsMobileSingle(int objectId)
        => HasCap(objectId, BossCapabilities.MobileSingle);

    public static bool HasCap(int objectId, BossCapabilities cap)
        => TryGetSpec(objectId, out var spec) && spec.HasCap(cap);

    public static bool IsSupported(int objectId)
    {
        for (int i = 0; i < SupportedSpecs.Length; i++)
            if (SupportedSpecs[i].ObjectId == objectId) return true;
        return false;
    }

    public static bool IsSupportedName(string objectIdName)
    {
        if (string.IsNullOrEmpty(objectIdName)) return false;
        for (int i = 0; i < SupportedSpecs.Length; i++)
            if (string.Equals(SupportedSpecs[i].Name, objectIdName, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool TryGetSpec(int objectId, out BossSpec spec)
    {
        for (int i = 0; i < SupportedSpecs.Length; i++)
        {
            if (SupportedSpecs[i].ObjectId == objectId)
            {
                spec = SupportedSpecs[i];
                return true;
            }
        }
        spec = default;
        return false;
    }

    public static bool TryGetSpecAt(int index, out BossSpec spec)
    {
        if (index < 0 || index >= SupportedSpecs.Length)
        {
            spec = default;
            return false;
        }
        spec = SupportedSpecs[index];
        return true;
    }

    // Host engagement check: requires direct host hit or active combat engagement; patrol-to-enrage bosses ignore passive patrol pass-bys.
    public static bool HostEngaged(in BossHostSignal s, BossCapabilities caps = BossCapabilities.None)
    {
        if ((caps & BossCapabilities.PatrolToEnrage) != 0)
        {
            if (!s.HasHost || s.BossIsReseting) return false;
            if (s.HostWasLastAttacker || s.HostHitRecently) return true;
            return s.BossEnraged && (s.BossTargetsHost || s.HostInArena);
        }
        if (!s.HasHost) return false;
        if (s.HostWasLastAttacker) return true;
        return s.BossInCombat && s.BossDamaged && !s.BossIsReseting
            && (s.BossTargetsHost || (s.HostInArena && s.HostHitRecently));
    }

    public static bool BossAllowed(int objectId, bool hostEngaged, bool isHuntTarget)
        => IsSupported(objectId) && (hostEngaged || isHuntTarget);

    // True when at least one boss is in mine and every boss in mine is explicitly allowed.
    public static bool AllBossesAllowed(IReadOnlyList<CombatThreatInfo> mine)
    {
        if (mine == null || mine.Count == 0) return false;
        bool anyBoss = false;
        for (int i = 0; i < mine.Count; i++)
        {
            if (!mine[i].Boss) continue;
            anyBoss = true;
            if (!mine[i].BossAllowed) return false;
        }
        return anyBoss;
    }

    public static bool IsBossMinion(int objectId)
        => objectId == 3001 || objectId == 3002 || objectId == 3004 || objectId == 3021;

    // Evaluates whether any carried food or potion is usable at the emergency HP threshold under EatRule.
    public static bool HasEmergencyRecovery(IReadOnlyList<CombatFood> foods, int maxHp, CombatScriptParams P)
    {
        if (foods == null || foods.Count == 0 || maxHp <= 0) return false;
        if (P == null) P = CombatScriptParams.Default;
        int emergencyHp = Math.Max(1, (int)Math.Floor(maxHp * GiveUpHpFrac));
        int emergencyMissing = Math.Max(0, maxHp - emergencyHp);
        return AICombatDecide.PickFoodOrPotion(foods, emergencyHp, maxHp, emergencyMissing, P, out _) >= 0;
    }

    public static bool ShouldGiveUp(bool hasEmergencyRecovery, float hpFrac, int consecutiveDowns)
        => (!hasEmergencyRecovery && hpFrac <= GiveUpHpFrac + 1e-4f) || consecutiveDowns >= GiveUpDowns;

    // Shared confirmation gate for boss kills; rejects non-loot despawns, chunk unloads, respawns, and unrelated bosses.
    public static bool IsConfirmedBossKill(
        bool sawAlive,
        bool entityDeadOrGone,
        bool despawnNoLoot,
        bool seenInCombatOrDamaged,
        float distAtLastSeen,
        float elapsedSinceSeen,
        bool downedSinceSeen,
        bool sameTarget,
        bool entityDestroyed = false,
        bool wasLowHpOrRecentCombat = true)
    {
        if (!sawAlive || !entityDeadOrGone || despawnNoLoot) return false;
        if (!seenInCombatOrDamaged || downedSinceSeen || !sameTarget) return false;
        if (distAtLastSeen > BossSenseRange || elapsedSinceSeen > 10f) return false;
        if (entityDestroyed)
        {
            if (elapsedSinceSeen > 3f || distAtLastSeen > 20f || !wasLowHpOrRecentCombat)
                return false;
        }
        return true;
    }

    // Detects wall-blocked or outside-arena approach stalls so combat can leave and let pathing/tunneling resume.
    public static bool CheckStall(
        float now,
        float curArenaDist,
        float safeRadius,
        bool allWaysBlocked,
        bool hpProgress,
        bool invulnOrHeal,
        bool lineBlocked,
        BossMemory m,
        out string why)
    {
        why = "";
        if (m == null) return false;

        if (allWaysBlocked)
        {
            if (m.BlockedSince < 0f) m.BlockedSince = now;
            else if (now - m.BlockedSince >= StallBlockedSeconds)
            {
                why = "전 방향 벽 막힘";
                return true;
            }
        }
        else
        {
            m.BlockedSince = -1f;
        }

        if (curArenaDist > safeRadius + 1f)
        {
            if (m.OutsideSince < 0f || curArenaDist < m.BestOutsideDist - 0.5f)
            {
                m.OutsideSince = now;
                m.BestOutsideDist = curArenaDist;
            }
            else if (now - m.OutsideSince >= StallOutsideSeconds)
            {
                why = "보스방 밖 접근 정체";
                return true;
            }
        }
        else
        {
            m.OutsideSince = -1f;
            m.BestOutsideDist = float.MaxValue;
        }

        if (!invulnOrHeal && !hpProgress && (lineBlocked || allWaysBlocked))
        {
            if (m.NoProgressSince < 0f) m.NoProgressSince = now;
            else if (now - m.NoProgressSince >= StallNoProgressSeconds)
            {
                why = "벽 막힘 무진척 정체";
                return true;
            }
        }
        else
        {
            m.NoProgressSince = -1f;
        }

        return false;
    }

    // Matches a boss attempt record; mobile single bosses match strictly by ID and are excluded from spatial fallback queries.
    public static bool AttemptMatches(
        int queryBossId, int queryX, int queryY,
        int recBossId, int recX, int recY,
        float matchRadius,
        out float dist)
    {
        dist = float.MaxValue;
        bool queryMobile = IsMobileSingle(queryBossId);
        bool recMobile = IsMobileSingle(recBossId);
        if (queryMobile || recMobile)
        {
            if (queryMobile && recMobile && queryBossId == recBossId)
            {
                dist = 0f;
                return true;
            }
            return false;
        }
        if (queryBossId != 0 && recBossId != 0 && queryBossId != recBossId)
            return false;
        float dx = recX - queryX;
        float dy = recY - queryY;
        float d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d <= matchRadius + 1e-3f)
        {
            dist = d;
            return true;
        }
        return false;
    }

    public static bool PointInHazard(float px, float py, in BossHazard h)
    {
        if (!IsFinite(px, py) || !IsFinite(h.X, h.Y) || !IsFinite(h.HalfW, h.HalfH))
            return false;
        if (h.Kind == BossHazardKind.Circle)
        {
            float dx = px - h.X, dy = py - h.Y;
            return dx * dx + dy * dy <= h.HalfW * h.HalfW;
        }
        if (h.Kind == BossHazardKind.Box)
        {
            return Math.Abs(px - h.X) <= h.HalfW && Math.Abs(py - h.Y) <= h.HalfH;
        }
        if (!IsFinite(h.DirX, h.DirY)) return false;
        float vx = px - h.X, vy = py - h.Y;
        float along = vx * h.DirX + vy * h.DirY;
        if (along < -0.5f || along > h.HalfH) return false;
        float perp = Math.Abs(vx * h.DirY - vy * h.DirX);
        return perp <= h.HalfW;
    }

    public static int CountHazardsAt(float px, float py, BossHazard[] hazards, int count)
    {
        if (hazards == null || count <= 0) return 0;
        int n = Math.Min(count, hazards.Length);
        int hits = 0;
        for (int i = 0; i < n; i++)
            if (PointInHazard(px, py, hazards[i])) hits++;
        return hits;
    }

    internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    internal static bool IsFinite(float x, float y) => IsFinite(x) && IsFinite(y);

    static double WrapAngle(double a)
    {
        while (a > Math.PI) a -= 2.0 * Math.PI;
        while (a <= -Math.PI) a += 2.0 * Math.PI;
        return a;
    }

    static float Dist(float ax, float ay, float bx, float by)
    {
        float dx = ax - bx, dy = ay - by;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    static bool Norm(ref float x, ref float y)
    {
        if (!IsFinite(x, y)) return false;
        float l = (float)Math.Sqrt(x * x + y * y);
        if (!IsFinite(l) || l < 1e-5f) return false;
        x /= l; y /= l;
        return IsFinite(x, y);
    }

    // Single source of truth for whether a boss combat frame is clamped to its arena center.
    public static bool IsArenaBound(in BossFrameIn f)
        => !f.ArenaUnbound && IsFinite(f.ArenaX, f.ArenaY);

    // Evaluates one frame of arena-bound boss combat with zero heap allocations.
    public static BossStepOut Step(in BossFrameIn f, CombatGround g, BossMemory m, CombatScriptParams P)
    {
        if (P == null) P = CombatScriptParams.Default;
        var o = new BossStepOut { Why = "" };

        if (!IsFinite(f.MeX, f.MeY) || !IsFinite(f.BossX, f.BossY))
            return o;

        float toBossX = f.BossX - f.MeX, toBossY = f.BossY - f.MeY;
        float bossDist = (float)Math.Sqrt(toBossX * toBossX + toBossY * toBossY);
        float faceBossX = toBossX, faceBossY = toBossY;
        if (!Norm(ref faceBossX, ref faceBossY)) { faceBossX = 1f; faceBossY = 0f; }

        bool arenaBound = IsArenaBound(in f);

        bool hasAim = f.HasAimPoint && IsFinite(f.AimX, f.AimY);
        float aimX = hasAim ? f.AimX : f.BossX;
        float aimY = hasAim ? f.AimY : f.BossY;
        float toAimX = aimX - f.MeX, toAimY = aimY - f.MeY;
        float aimDist = hasAim ? (float)Math.Sqrt(toAimX * toAimX + toAimY * toAimY) : bossDist;
        float faceAimX = toAimX, faceAimY = toAimY;
        if (!Norm(ref faceAimX, ref faceAimY)) { faceAimX = faceBossX; faceAimY = faceBossY; }
        bool aimLineOpen = hasAim ? f.AimLineOpen : f.BossLineOpen;

        if (ShouldGiveUp(f.HasEmergencyRecovery, f.HpFrac, f.ConsecutiveDowns))
        {
            float ax = f.MeX - f.BossX, ay = f.MeY - f.BossY;
            if (!Norm(ref ax, ref ay)) { ax = f.MeX - f.ArenaX; ay = f.MeY - f.ArenaY; if (!Norm(ref ax, ref ay)) { ax = 1f; ay = 0f; } }
            o.Action = BossAction.Retreat;
            o.MoveX = ax; o.MoveY = ay;
            o.FaceX = faceAimX; o.FaceY = faceAimY;
            o.Why = f.ConsecutiveDowns >= GiveUpDowns ? "연속 2회 쓰러짐" : "회복 수단 소진·체력 부족";
            return o;
        }

        int hazCount = f.Hazards != null ? Math.Min(f.HazardCount, f.Hazards.Length) : 0;
        bool inHazard = CountHazardsAt(f.MeX, f.MeY, f.Hazards, hazCount) > 0;
        bool meleeWindupEvade = f.Spec.EvadesMeleeWindup && f.Spec.MeleeEvadeDist > 0f && f.BossMeleeWinding && bossDist <= f.Spec.MeleeEvadeDist;
        bool teleportEvade = f.Spec.DetectPositionJumpTeleport && f.Spec.TeleportEvadeDist > 0f && f.BossJustTeleported && bossDist < f.Spec.TeleportEvadeDist;
        bool needHeal = f.WantEatNow;
        bool invuln = f.PhaseInvulnerable;

        bool groundBuilt = g != null && g.Built;
        bool anyWayOpen = !groundBuilt;
        if (m != null)
        {
            for (int i = 0; i < 16; i++)
            {
                float run = groundBuilt ? g.FreeRun(f.MeX, f.MeY, Cos16[i], Sin16[i], 4.0f) : 4.0f;
                m.WayRun[i] = run;
                if (run >= 0.75f) anyWayOpen = true;
            }
        }
        else if (groundBuilt)
        {
            for (int i = 0; i < 16; i++)
            {
                if (g.FreeRun(f.MeX, f.MeY, Cos16[i], Sin16[i], 4.0f) >= 0.75f) { anyWayOpen = true; break; }
            }
        }
        o.AllWaysBlocked = !anyWayOpen;

        if (inHazard || meleeWindupEvade || teleportEvade)
        {
            PickEvadeDir(f, g, m, hazCount, bossDist, meleeWindupEvade, teleportEvade, arenaBound, out float mx, out float my);
            o.Action = BossAction.EvadeHazard;
            o.MoveX = mx; o.MoveY = my;
            o.FaceX = faceAimX; o.FaceY = faceAimY;
            o.Why = inHazard ? "위험 구역 이탈" : meleeWindupEvade ? "보스 근접 측면 회피" : "텔레포트 직후 이탈";
            RememberMove(m, mx, my);
            return o;
        }

        if (needHeal || invuln)
        {
            float wantMin = arenaBound
                ? Math.Min(f.Spec.SafeRadius * 0.85f, Math.Max(f.Spec.RangedMax, f.Spec.MeleeMax + 2.0f))
                : f.Spec.RangedMax;
            float wantMax = arenaBound
                ? Math.Max(wantMin, f.Spec.SafeRadius * 0.95f)
                : f.Spec.RangedMax + 4.0f;
            PickOrbitDir(f, g, m, hazCount, aimDist, wantMin, wantMax, aimX, aimY, true, arenaBound, out float mx, out float my);
            o.Action = BossAction.EvadeAndHeal;
            o.MoveX = mx; o.MoveY = my;
            o.FaceX = faceAimX; o.FaceY = faceAimY;
            o.Why = invuln ? "페이즈 전환 무적 대기" : "보스방 안 회복 회피";
            RememberMove(m, mx, my);
            return o;
        }

        float shootMax = f.ShootMax > 0f ? f.ShootMax : P.ShootMaxTiles;

        if (f.HasPriority)
        {
            var pr = f.Priority;
            float toPrX = pr.X - f.MeX, toPrY = pr.Y - f.MeY;
            float facePrX = toPrX, facePrY = toPrY;
            if (!Norm(ref facePrX, ref facePrY)) { facePrX = faceAimX; facePrY = faceAimY; }

            bool rangedOk = f.HasRanged && pr.LineOpen && pr.Dist <= shootMax;
            o.Action = BossAction.AttackPriority;
            o.TargetPriority = true;
            o.FaceX = facePrX; o.FaceY = facePrY;
            o.Why = pr.IsHealingOrb ? "힐링 오브 요격" : "근접 소환 쫄 정리";

            if (rangedOk)
            {
                PickOrbitDir(f, g, m, hazCount, aimDist, f.Spec.RangedMin, Math.Min(f.Spec.RangedMax, shootMax), aimX, aimY, false, arenaBound, out float mx, out float my);
                o.MoveX = mx; o.MoveY = my;
                o.UseRanged = true;
                o.WantAttack = true;
                RememberMove(m, mx, my);
                return o;
            }

            if (f.HasMelee)
            {
                float meleeReach = P.SwingReach + (pr.IsHealingOrb ? 0.6f : 0.35f);
                PickTowardPoint(f, g, m, hazCount, pr.X, pr.Y, meleeReach * 0.8f, arenaBound, out float mx, out float my);
                o.MoveX = mx; o.MoveY = my;
                o.UseRanged = false;
                o.WantAttack = pr.Dist <= meleeReach;
                RememberMove(m, mx, my);
                return o;
            }

            if (f.HasRanged)
            {
                PickTowardPoint(f, g, m, hazCount, pr.X, pr.Y, Math.Min(shootMax - 1f, f.Spec.RangedMin), arenaBound, out float mx, out float my);
                o.MoveX = mx; o.MoveY = my;
                o.UseRanged = true;
                o.WantAttack = false;
                RememberMove(m, mx, my);
                return o;
            }
        }

        bool preferRanged = f.HasRanged;
        o.Action = BossAction.OrbitAttack;
        o.FaceX = faceAimX; o.FaceY = faceAimY;

        if (preferRanged)
        {
            float prefMax = Math.Min(f.Spec.RangedMax, shootMax);
            float prefMin = Math.Min(f.Spec.RangedMin, prefMax);
            PickOrbitDir(f, g, m, hazCount, aimDist, prefMin, prefMax, aimX, aimY, false, arenaBound, out float mx, out float my);
            o.MoveX = mx; o.MoveY = my;
            o.UseRanged = true;
            o.WantAttack = aimLineOpen && aimDist <= shootMax && aimDist >= 0.8f;
            o.Why = o.WantAttack ? "원거리 원 돌기 사격" : "원거리 위치 잡기";
            RememberMove(m, mx, my);
            return o;
        }

        if (f.HasMelee)
        {
            bool safeWindow = IsMeleeWindow(f, aimDist);
            bool multiSeg = f.Spec.HasMultiSegments;
            float strikeDist = multiSeg
                ? f.Spec.MeleeMax
                : f.Spec.BodyRadius + P.SwingReach + 0.35f;
            if (safeWindow)
            {
                float stopDist = multiSeg
                    ? Math.Max(f.Spec.MeleeMin, GhormMeleeSegmentHazardRadius + 0.1f)
                    : Math.Max(0.8f, strikeDist - 0.3f);
                PickTowardPoint(f, g, m, hazCount, aimX, aimY, stopDist, arenaBound, out float mx, out float my);
                o.MoveX = mx; o.MoveY = my;
                o.UseRanged = false;
                o.WantAttack = aimDist <= strikeDist;
                o.Why = o.WantAttack ? "근접 안전 구간 타격" : "근접 안전 구간 접근";
                RememberMove(m, mx, my);
                return o;
            }

            PickOrbitDir(f, g, m, hazCount, aimDist, f.Spec.MeleeMin, f.Spec.MeleeMax, aimX, aimY, false, arenaBound, out float omx, out float omy);
            o.MoveX = omx; o.MoveY = omy;
            o.UseRanged = false;
            o.WantAttack = false;
            o.Why = "근접 패턴 대기 원 돌기";
            RememberMove(m, omx, omy);
            return o;
        }

        PickOrbitDir(f, g, m, hazCount, aimDist, f.Spec.RangedMin, f.Spec.RangedMax, aimX, aimY, true, arenaBound, out float fmx, out float fmy);
        o.MoveX = fmx; o.MoveY = fmy;
        o.Why = "무기 없음 회피";
        RememberMove(m, fmx, fmy);
        return o;
    }

    public static bool IsMeleeWindow(in BossFrameIn f, float aimDist)
    {
        if (f.PhaseInvulnerable)
            return false;
        if (f.Spec.HasJumpLandingBox
            && f.SlimePhase != BossSlimePhase.IdleAfterLanding
            && f.SlimePhase != BossSlimePhase.None)
            return false;
        if (f.Spec.MortarBlocksMelee && f.BossMortarActive)
            return false;
        if (f.Spec.EvadesMeleeWindup && f.BossMeleeWinding)
            return false;
        if (f.Spec.DetectPositionJumpTeleport && f.BossJustTeleported)
            return false;
        if (f.Spec.HasMultiSegments
            && (!f.HasAimPoint || !f.AimLineOpen || aimDist > f.Spec.MeleeMax + 1.2f))
            return false;
        return true;
    }

    // Predicts a forward intercept point on a circular orbit; returns false and falls back to the nearest orbit point (or p1) when the boss just passed or inputs are invalid.
    public static bool PredictOrbitalIntercept(
        float meX, float meY,
        float p0X, float p0Y,
        float p1X, float p1Y,
        float dt,
        float playerSpeed,
        float leadMargin,
        float maxLookahead,
        out float outX,
        out float outY)
    {
        if (!IsFinite(meX, meY) || !IsFinite(p0X, p0Y) || !IsFinite(p1X, p1Y)
            || !IsFinite(dt) || !IsFinite(playerSpeed) || !IsFinite(leadMargin) || !IsFinite(maxLookahead))
        {
            if (IsFinite(p1X, p1Y)) { outX = p1X; outY = p1Y; }
            else if (IsFinite(meX, meY)) { outX = meX; outY = meY; }
            else { outX = 0f; outY = 0f; }
            return false;
        }

        float moveDist = Dist(p0X, p0Y, p1X, p1Y);
        float r0 = (float)Math.Sqrt(p0X * p0X + p0Y * p0Y);
        float radius = (float)Math.Sqrt(p1X * p1X + p1Y * p1Y);
        if (dt < 0.4f || dt > 10f || moveDist < 1.2f || r0 < 20f || radius < 20f || maxLookahead <= 0f)
        {
            outX = p1X;
            outY = p1Y;
            return false;
        }

        double theta0 = Math.Atan2(p0Y, p0X);
        double theta1 = Math.Atan2(p1Y, p1X);
        double dTheta = WrapAngle(theta1 - theta0);

        double omega = dTheta / dt;
        if (omega > 0.08) omega = 0.08;
        else if (omega < -0.08) omega = -0.08;

        if (Math.Abs(omega) < 0.002)
        {
            outX = p1X;
            outY = p1Y;
            return false;
        }

        double meR = Math.Sqrt((double)meX * meX + (double)meY * meY);
        double thetaMe = meR < 1.0 ? theta1 : Math.Atan2(meY, meX);
        float nearX = (float)(radius * Math.Cos(thetaMe));
        float nearY = (float)(radius * Math.Sin(thetaMe));
        float nearDist = Dist(meX, meY, nearX, nearY);

        double sign = omega > 0.0 ? 1.0 : -1.0;
        double fwdAngle = (thetaMe - theta1) * sign;
        fwdAngle %= 2.0 * Math.PI;
        if (fwdAngle < 0.0) fwdAngle += 2.0 * Math.PI;

        if (fwdAngle <= 1.75)
        {
            float effSpeed = Math.Max(0.1f, playerSpeed);
            float horizon = Math.Min(maxLookahead, 60f);
            int steps = (int)(horizon / 2f);
            float maxTravel = nearDist + 45f;
            for (int k = 0; k <= steps; k++)
            {
                float t = k * 2f;
                double ang = theta1 + omega * t;
                float px = (float)(radius * Math.Cos(ang));
                float py = (float)(radius * Math.Sin(ang));
                float d = Dist(meX, meY, px, py);
                if (d <= effSpeed * t + leadMargin && d <= maxTravel)
                {
                    outX = px;
                    outY = py;
                    return true;
                }
            }
        }

        outX = nearX;
        outY = nearY;
        return false;
    }

    // Hysteresis gate preventing noisy intercept retargeting unless the target shifted >= 15 tiles or the boss passed it locally within |dTheta| <= 1.5 rad.
    public static bool ShouldUpdateIntercept(
        float curTargetX, float curTargetY,
        float newTargetX, float newTargetY,
        float bossX, float bossY,
        float bossVelX, float bossVelY)
    {
        if (!IsFinite(curTargetX, curTargetY) || !IsFinite(newTargetX, newTargetY)
            || !IsFinite(bossX, bossY) || !IsFinite(bossVelX, bossVelY))
            return false;

        if (Dist(curTargetX, curTargetY, newTargetX, newTargetY) >= 15f)
            return true;

        float dx = curTargetX - bossX;
        float dy = curTargetY - bossY;
        if (dx * dx + dy * dy <= 12f * 12f)
            return false;

        float velSq = bossVelX * bossVelX + bossVelY * bossVelY;
        if (velSq < 1e-4f)
            return false;

        float velLen = (float)Math.Sqrt(velSq);
        float proj = (dx * bossVelX + dy * bossVelY) / velLen;

        float bossR = (float)Math.Sqrt(bossX * bossX + bossY * bossY);
        float curR = (float)Math.Sqrt(curTargetX * curTargetX + curTargetY * curTargetY);
        if (bossR >= 20f && curR >= 20f)
        {
            double dTheta = WrapAngle(Math.Atan2(curTargetY, curTargetX) - Math.Atan2(bossY, bossX));
            if (Math.Abs(dTheta) > 1.5)
                return false;
            double cross = (double)bossX * bossVelY - (double)bossY * bossVelX;
            if (Math.Abs(cross) > 1e-3 * bossR)
            {
                double signedBehind = dTheta * (cross > 0.0 ? 1.0 : -1.0);
                return signedBehind < 0.0 && proj < -12f;
            }
        }

        return proj < -12f;
    }

    static void RememberMove(BossMemory m, float mx, float my)
    {
        if (m == null) return;
        if (mx * mx + my * my > 1e-6f)
        {
            m.LastMoveX = mx;
            m.LastMoveY = my;
            m.HasLastMove = true;
        }
    }

    static void PickEvadeDir(in BossFrameIn f, CombatGround g, BossMemory m, int hazCount, float bossDist, bool meleeWindupEvade, bool teleportEvade, bool arenaBound, out float mx, out float my)
    {
        float safeR = f.Spec.SafeRadius;
        float resetLimit = Math.Max(safeR, f.Spec.ResetRadius - 0.5f);
        float curArenaDist = arenaBound ? Dist(f.MeX, f.MeY, f.ArenaX, f.ArenaY) : 0f;
        float toArenaX = f.ArenaX - f.MeX, toArenaY = f.ArenaY - f.MeY;
        bool hasToArena = arenaBound && Norm(ref toArenaX, ref toArenaY);

        float awayBossX = f.MeX - f.BossX, awayBossY = f.MeY - f.BossY;
        if (!Norm(ref awayBossX, ref awayBossY)) { awayBossX = 1f; awayBossY = 0f; }

        float bossFwdX = f.BossFaceX, bossFwdY = f.BossFaceY;
        if (!Norm(ref bossFwdX, ref bossFwdY)) { bossFwdX = -awayBossX; bossFwdY = -awayBossY; }

        bool multiSeg = f.Spec.HasMultiSegments;
        bool segLineEvade = false;
        float lineDirX = 0f, lineDirY = 0f;
        float lineSide = 0f;
        float lineHalfW = GhormLineHalfW;
        float curMinCircleDist = float.MaxValue;
        bool hasCircleHaz = false;
        if (multiSeg && f.Hazards != null && hazCount > 0)
        {
            for (int h = 0; h < hazCount; h++)
            {
                var hz = f.Hazards[h];
                if (hz.Kind == BossHazardKind.Line && !segLineEvade && PointInHazard(f.MeX, f.MeY, hz))
                {
                    float ldx = hz.DirX, ldy = hz.DirY;
                    if (Norm(ref ldx, ref ldy))
                    {
                        segLineEvade = true;
                        lineDirX = ldx;
                        lineDirY = ldy;
                        lineSide = (f.MeX - hz.X) * (-ldy) + (f.MeY - hz.Y) * ldx;
                        lineHalfW = hz.HalfW;
                    }
                }
                else if (hz.Kind == BossHazardKind.Circle)
                {
                    float cd = Dist(f.MeX, f.MeY, hz.X, hz.Y);
                    if (cd < curMinCircleDist)
                    {
                        curMinCircleDist = cd;
                        hasCircleHaz = true;
                    }
                }
            }
        }

        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;

        for (int pass = 0; pass < 3 && bestIdx < 0; pass++)
        {
            for (int i = 0; i < 16; i++)
            {
                float wx = Cos16[i];
                float wy = Sin16[i];
                float run = m != null ? m.WayRun[i] : (g != null && g.Built ? g.FreeRun(f.MeX, f.MeY, wx, wy, 4.0f) : 4.0f);
                if (pass == 0 && run < 1.0f) continue;
                if (pass == 1 && run < 0.25f) continue;

                float step = Math.Min(Math.Max(0.5f, run), 2.5f);
                float px = f.MeX + wx * step, py = f.MeY + wy * step;
                float nextArenaDist = arenaBound ? Dist(px, py, f.ArenaX, f.ArenaY) : 0f;
                float projArenaDist = arenaBound ? Math.Max(nextArenaDist, Dist(f.MeX + wx * 2.5f, f.MeY + wy * 2.5f, f.ArenaX, f.ArenaY)) : 0f;

                // Hard-exclude directions exceeding ResetRadius (or moving further outside when already past it) across all passes.
                if (arenaBound && projArenaDist > resetLimit && projArenaDist > curArenaDist - 0.05f) continue;
                if (pass == 0 && g != null && g.Built && g.IsSlowAt(px, py)) continue;

                float farStep = segLineEvade && run >= 3.95f
                    ? Math.Max(lineHalfW + 0.5f, 4.0f)
                    : (multiSeg ? Math.Min(4.0f, Math.Max(2.0f, run)) : Math.Min(3.5f, Math.Max(2.0f, run)));
                int hazNear = CountHazardsAt(f.MeX + wx * 1.0f, f.MeY + wy * 1.0f, f.Hazards, hazCount);
                int hazMid = CountHazardsAt(f.MeX + wx * 2.0f, f.MeY + wy * 2.0f, f.Hazards, hazCount);
                int hazFar = CountHazardsAt(f.MeX + wx * farStep, f.MeY + wy * farStep, f.Hazards, hazCount);

                float score = 0f;
                score -= hazNear * 8f + hazMid * 14f + hazFar * 24f;
                if (hazFar == 0 && hazMid == 0) score += 20f;
                else if (hazFar == 0) score += 12f;

                if (g != null && g.Built && g.IsSlowAt(px, py)) score -= 8f;

                if (arenaBound)
                {
                    if (nextArenaDist > resetLimit)
                    {
                        score -= 200f + (nextArenaDist - resetLimit) * 40f;
                        if (nextArenaDist > curArenaDist) score -= 80f;
                    }
                    else if (nextArenaDist > safeR)
                    {
                        float over = nextArenaDist - safeR;
                        score -= 30f + over * 10f;
                        if (nextArenaDist > curArenaDist) score -= 20f;
                    }
                    else if (curArenaDist > safeR * 0.85f && hasToArena)
                    {
                        score += 6f * (wx * toArenaX + wy * toArenaY);
                    }
                }

                if (meleeWindupEvade)
                {
                    float align = Math.Abs(wx * bossFwdX + wy * bossFwdY);
                    score += (1f - align) * 14f;
                    float nextBossDist = Dist(px, py, f.BossX, f.BossY);
                    if (nextBossDist > bossDist) score += 2f;
                }
                else if (teleportEvade)
                {
                    float awayDot = wx * awayBossX + wy * awayBossY;
                    float perp = Math.Abs(awayBossX * wy - awayBossY * wx);
                    score += awayDot * 8f + perp * 4f;
                }
                else if (segLineEvade)
                {
                    float nx = -lineDirY, ny = lineDirX;
                    float wDotN = wx * nx + wy * ny;
                    float perp = Math.Abs(wDotN);
                    float along = Math.Abs(wx * lineDirX + wy * lineDirY);
                    score += perp * 18f - along * 6f;
                    if (Math.Abs(lineSide) > 0.15f)
                        score += (lineSide > 0f ? 1f : -1f) * wDotN * 5f;
                }
                else
                {
                    float awayDot = wx * awayBossX + wy * awayBossY;
                    score += awayDot * 2.5f;
                }

                if (hasCircleHaz)
                {
                    float nextMinCircleDist = float.MaxValue;
                    for (int h = 0; h < hazCount; h++)
                    {
                        if (f.Hazards[h].Kind != BossHazardKind.Circle) continue;
                        float cd = Dist(px, py, f.Hazards[h].X, f.Hazards[h].Y);
                        if (cd < nextMinCircleDist) nextMinCircleDist = cd;
                    }
                    if (nextMinCircleDist < float.MaxValue)
                    {
                        float delta = nextMinCircleDist - curMinCircleDist;
                        if (delta > 3f) delta = 3f;
                        else if (delta < -3f) delta = -3f;
                        score += delta * 3.0f;
                    }
                }

                score += Math.Min(run, 4.0f) * 1.5f;
                if (m != null && m.HasLastMove) score += 0.5f * (wx * m.LastMoveX + wy * m.LastMoveY);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx >= 0)
        {
            mx = Cos16[bestIdx];
            my = Sin16[bestIdx];
        }
        else if (arenaBound && hasToArena)
        {
            mx = toArenaX;
            my = toArenaY;
        }
        else
        {
            mx = awayBossX;
            my = awayBossY;
        }
    }

    static void PickOrbitDir(in BossFrameIn f, CombatGround g, BossMemory m, int hazCount, float bossDist, float prefMin, float prefMax, float refX, float refY, bool keepMax, bool arenaBound, out float mx, out float my)
    {
        float safeR = f.Spec.SafeRadius;
        float resetLimit = Math.Max(safeR, f.Spec.ResetRadius - 0.5f);
        float curArenaDist = arenaBound ? Dist(f.MeX, f.MeY, f.ArenaX, f.ArenaY) : 0f;
        float toArenaX = f.ArenaX - f.MeX, toArenaY = f.ArenaY - f.MeY;
        bool hasToArena = arenaBound && Norm(ref toArenaX, ref toArenaY);

        float awayX = f.MeX - refX, awayY = f.MeY - refY;
        if (!Norm(ref awayX, ref awayY)) { awayX = 1f; awayY = 0f; }

        int sign = m != null && m.OrbitSign != 0 ? m.OrbitSign : 1;
        float tanX = -awayY * sign, tanY = awayX * sign;

        if (m != null && g != null && g.Built && f.Now - m.OrbitSignAt >= 1.0f)
        {
            float fwdRun = g.FreeRun(f.MeX, f.MeY, tanX, tanY, 3.0f);
            float revRun = g.FreeRun(f.MeX, f.MeY, -tanX, -tanY, 3.0f);
            if (fwdRun < 1.2f && revRun > fwdRun + 1.0f)
            {
                sign = -sign;
                m.OrbitSign = sign;
                m.OrbitSignAt = f.Now;
                tanX = -awayY * sign;
                tanY = awayX * sign;
            }
        }

        float paceX = 0f, paceY = 0f;
        bool patrolPace = f.Spec.HasPatrolToEnrage && !f.BossEnraged && !keepMax;
        if (patrolPace)
        {
            paceX = f.BossFaceX;
            paceY = f.BossFaceY;
            if (!Norm(ref paceX, ref paceY)) patrolPace = false;
        }

        float prefMid = keepMax ? prefMax : 0.5f * (prefMin + prefMax);
        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;

        for (int pass = 0; pass < 2 && bestIdx < 0; pass++)
        {
            for (int i = 0; i < 16; i++)
            {
                float wx = Cos16[i];
                float wy = Sin16[i];
                float run = m != null ? m.WayRun[i] : (g != null && g.Built ? g.FreeRun(f.MeX, f.MeY, wx, wy, 4.0f) : 4.0f);
                if (pass == 0 && run < 0.75f) continue;

                float step = Math.Min(Math.Max(0.5f, run), 2.0f);
                float px = f.MeX + wx * step, py = f.MeY + wy * step;
                if (pass == 0 && g != null && g.Built && g.IsSlowAt(px, py)) continue;

                float nextArenaDist = arenaBound ? Dist(px, py, f.ArenaX, f.ArenaY) : 0f;
                if (arenaBound && pass == 0 && nextArenaDist > safeR && nextArenaDist > curArenaDist - 0.05f) continue;
                if (arenaBound && nextArenaDist > resetLimit && nextArenaDist > curArenaDist - 0.05f) continue;

                float score = 0f;
                if (arenaBound)
                {
                    if (nextArenaDist > resetLimit)
                    {
                        score -= 200f + (nextArenaDist - resetLimit) * 35f;
                        if (nextArenaDist > curArenaDist) score -= 80f;
                    }
                    else if (nextArenaDist > safeR)
                    {
                        score -= 100f + (nextArenaDist - safeR) * 15f;
                        if (nextArenaDist > curArenaDist) score -= 40f;
                    }
                    else if (curArenaDist > safeR * 0.85f && hasToArena)
                    {
                        float inDot = wx * toArenaX + wy * toArenaY;
                        score += inDot >= 0f ? inDot * 3.5f : inDot * 5.0f;
                    }
                }

                int haz = CountHazardsAt(f.MeX + wx * 0.75f, f.MeY + wy * 0.75f, f.Hazards, hazCount)
                    + CountHazardsAt(f.MeX + wx * 1.5f, f.MeY + wy * 1.5f, f.Hazards, hazCount)
                    + CountHazardsAt(px, py, f.Hazards, hazCount);
                if (haz > 0) score -= 50f * haz;

                float nextBossDist = Dist(px, py, refX, refY);
                if (bossDist < prefMin)
                {
                    score += (nextBossDist - bossDist) * 2.2f;
                }
                else if (bossDist > prefMax)
                {
                    score += (bossDist - nextBossDist) * 2.2f;
                }
                else
                {
                    score -= Math.Abs(nextBossDist - prefMid) * 0.45f;
                }

                float minBodyClear = (f.Spec.HasMultiSegments && !f.HasRanged && f.HasMelee)
                    ? f.Spec.BodyRadius + 0.1f
                    : f.Spec.BodyRadius + 1.0f;
                if (nextBossDist < minBodyClear && nextBossDist < bossDist)
                    score -= 8f;

                if (patrolPace)
                    score += (wx * paceX + wy * paceY) * 3.2f;
                else
                    score += (wx * tanX + wy * tanY) * 1.4f;
                score += (Math.Min(run, 4.0f) / 4.0f) * 0.6f;
                if (m != null && m.HasLastMove) score += 0.25f * (wx * m.LastMoveX + wy * m.LastMoveY);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx >= 0)
        {
            mx = Cos16[bestIdx];
            my = Sin16[bestIdx];
        }
        else if (arenaBound && curArenaDist > safeR * 0.85f && hasToArena)
        {
            mx = toArenaX;
            my = toArenaY;
        }
        else
        {
            mx = patrolPace ? paceX : tanX;
            my = patrolPace ? paceY : tanY;
        }
    }

    static void PickTowardPoint(in BossFrameIn f, CombatGround g, BossMemory m, int hazCount, float targetX, float targetY, float stopDist, bool arenaBound, out float mx, out float my)
    {
        float toX = targetX - f.MeX, toY = targetY - f.MeY;
        float dist = (float)Math.Sqrt(toX * toX + toY * toY);
        if (dist <= stopDist)
        {
            mx = 0f;
            my = 0f;
            return;
        }
        float safeR = f.Spec.SafeRadius;
        float resetLimit = Math.Max(safeR, f.Spec.ResetRadius - 0.5f);
        float curArenaDist = arenaBound ? Dist(f.MeX, f.MeY, f.ArenaX, f.ArenaY) : 0f;
        float toArenaX = f.ArenaX - f.MeX, toArenaY = f.ArenaY - f.MeY;
        bool hasToArena = arenaBound && Norm(ref toArenaX, ref toArenaY);
        if (!Norm(ref toX, ref toY)) { mx = 0f; my = 0f; return; }

        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;
        float remain = Math.Max(0.25f, dist - stopDist);

        for (int pass = 0; pass < 2 && bestIdx < 0; pass++)
        {
            for (int i = 0; i < 16; i++)
            {
                float wx = Cos16[i];
                float wy = Sin16[i];
                float run = m != null ? m.WayRun[i] : (g != null && g.Built ? g.FreeRun(f.MeX, f.MeY, wx, wy, 4.0f) : 4.0f);
                if (pass == 0 && run < 0.75f) continue;

                float step = Math.Min(Math.Max(0.25f, run), Math.Min(2.0f, remain));
                float px = f.MeX + wx * step, py = f.MeY + wy * step;
                if (pass == 0 && g != null && g.Built && g.IsSlowAt(px, py)) continue;

                float nextArenaDist = arenaBound ? Dist(px, py, f.ArenaX, f.ArenaY) : 0f;
                if (arenaBound && pass == 0 && nextArenaDist > safeR && nextArenaDist > curArenaDist - 0.05f) continue;
                if (arenaBound && nextArenaDist > resetLimit && nextArenaDist > curArenaDist - 0.05f) continue;

                float score = (wx * toX + wy * toY) * 3.0f;
                if (arenaBound && nextArenaDist > safeR) score -= 100f + (nextArenaDist - safeR) * 15f;

                float midStep = Math.Min(0.75f, step);
                int haz = CountHazardsAt(f.MeX + wx * midStep, f.MeY + wy * midStep, f.Hazards, hazCount)
                    + CountHazardsAt(px, py, f.Hazards, hazCount);
                if (haz > 0) score -= 50f * haz;

                score += (Math.Min(run, 4.0f) / 4.0f) * 0.5f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx >= 0)
        {
            mx = Cos16[bestIdx];
            my = Sin16[bestIdx];
        }
        else if (arenaBound && hasToArena && curArenaDist >= resetLimit - 1.5f)
        {
            mx = toArenaX;
            my = toArenaY;
        }
        else
        {
            mx = toX;
            my = toY;
        }
    }

    public struct PassBySegment
    {
        public float X, Y, PrevX, PrevY, Radius;
    }

    static readonly float[] PassByLatWeights = { 1.0f, 0.92f, 0.78f, 0.72f, 0.65f, 0.60f };

    static float DistPointToSegmentSqClosest(float px, float py, float ax, float ay, float bx, float by, out float cx, out float cy)
    {
        float abx = bx - ax, aby = by - ay;
        float lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-6f) { cx = ax; cy = ay; float dx0 = px - ax, dy0 = py - ay; return dx0 * dx0 + dy0 * dy0; }
        float t = ((px - ax) * abx + (py - ay) * aby) / lenSq;
        if (t < 0f) t = 0f;
        else if (t > 1f) t = 1f;
        cx = ax + t * abx;
        cy = ay + t * aby;
        float dx = px - cx, dy = py - cy;
        return dx * dx + dy * dy;
    }

    // Shared pure lateral dodge for a non-target patrolling multi-segment boss (e.g., Ghorm).
    // Triggers only when the character intersects the head's travel corridor or a segment sweep circle / tail polyline.
    public static bool EvaluateNonTargetPassBy(
        float meX, float meY,
        float headX, float headY, float dirX, float dirY, bool hasDir,
        float lineLen, float lineHalfW,
        IReadOnlyList<PassBySegment> segs,
        CombatGround g,
        out float moveX, out float moveY,
        float backCorridorLen = 1.5f)
    {
        moveX = 0f;
        moveY = 0f;
        float backLen = Math.Max(1.5f, backCorridorLen);
        float perp = float.MaxValue;
        bool hitCorridor = false;
        if (hasDir && lineLen > 0f && lineHalfW > 0f)
        {
            float lx = meX - headX, ly = meY - headY;
            float proj = lx * dirX + ly * dirY;
            perp = Math.Abs(lx * (-dirY) + ly * dirX);
            if (proj >= -backLen && proj <= lineLen && perp <= lineHalfW)
                hitCorridor = true;
        }

        bool hitSeg = false;
        float nearestSegX = headX, nearestSegY = headY, nearestSegDistSq = float.MaxValue;
        float nearestSegRadius = 2.5f;
        float segTanX = 0f, segTanY = 0f;
        bool hasSegTan = false;
        if (segs != null)
        {
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                float r = Math.Max(0.5f, s.Radius);
                float dSq = DistPointToSegmentSqClosest(meX, meY, s.PrevX, s.PrevY, s.X, s.Y, out float cx, out float cy);
                if (dSq < nearestSegDistSq)
                {
                    nearestSegDistSq = dSq;
                    nearestSegX = cx;
                    nearestSegY = cy;
                    nearestSegRadius = r;
                    float tx = s.X - s.PrevX, ty = s.Y - s.PrevY;
                    float tl = (float)Math.Sqrt(tx * tx + ty * ty);
                    if (tl > 1e-4f) { segTanX = tx / tl; segTanY = ty / tl; hasSegTan = true; }
                    else hasSegTan = false;
                }
                if (dSq <= r * r) hitSeg = true;
                // Continuous tail polyline between adjacent segments closes gaps along the body.
                if (i > 0)
                {
                    var sp = segs[i - 1];
                    float linkSq = DistPointToSegmentSqClosest(meX, meY, sp.X, sp.Y, s.X, s.Y, out float lcx, out float lcy);
                    if (linkSq < nearestSegDistSq)
                    {
                        nearestSegDistSq = linkSq;
                        nearestSegX = lcx;
                        nearestSegY = lcy;
                        nearestSegRadius = r;
                        float tx = sp.X - s.X, ty = sp.Y - s.Y;
                        float tl = (float)Math.Sqrt(tx * tx + ty * ty);
                        if (tl > 1e-4f) { segTanX = tx / tl; segTanY = ty / tl; hasSegTan = true; }
                        else hasSegTan = false;
                    }
                    if (linkSq <= r * r) hitSeg = true;
                }
            }
        }

        if (!hitCorridor && !hitSeg) return false;

        // When only the curved tail overlaps me (!hitCorridor && hitSeg), dodge along the tail's local normal instead of the head's heading.
        bool useHeadAxis = hitCorridor && hasDir;
        float axisDirX = useHeadAxis ? dirX : (hasSegTan ? segTanX : 0f);
        float axisDirY = useHeadAxis ? dirY : (hasSegTan ? segTanY : 0f);
        bool hasAxisDir = useHeadAxis || hasSegTan;

        float p1x, p1y, p2x, p2y;
        if (useHeadAxis)
        {
            float lx = meX - headX, ly = meY - headY;
            float side = lx * (-dirY) + ly * dirX;
            float sign = side >= 0f ? 1f : -1f;
            p1x = -dirY * sign; p1y = dirX * sign;
            p2x = -p1x; p2y = -p1y;
        }
        else
        {
            float rx = meX - nearestSegX, ry = meY - nearestSegY;
            float rl = (float)Math.Sqrt(rx * rx + ry * ry);
            if (rl > 1e-4f) { p1x = rx / rl; p1y = ry / rl; }
            else if (hasSegTan) { p1x = -segTanY; p1y = segTanX; }
            else { p1x = 1f; p1y = 0f; }
            p2x = -p1x; p2y = -p1y;
        }

        float needClear = useHeadAxis && lineHalfW > 0f && perp < float.MaxValue
            ? Math.Max(1.8f, Math.Min(6.0f, lineHalfW - perp + 0.9f))
            : Math.Max(1.8f, Math.Min(6.0f, nearestSegRadius - (float)Math.Sqrt(Math.Max(0f, nearestSegDistSq)) + 1.2f));

        float bestScore = float.NegativeInfinity;
        int bestIdx = -1;
        for (int k = 0; k < 6; k++)
        {
            float cx, cy;
            if (k == 0) { cx = p1x; cy = p1y; }
            else if (k == 1) { cx = p2x; cy = p2y; }
            else if (k == 2) { cx = p1x - axisDirX; cy = p1y - axisDirY; }
            else if (k == 3) { cx = p2x - axisDirX; cy = p2y - axisDirY; }
            else if (k == 4) { cx = p1x + axisDirX; cy = p1y + axisDirY; }
            else { cx = p2x + axisDirX; cy = p2y + axisDirY; }
            float cl = (float)Math.Sqrt(cx * cx + cy * cy);
            if (cl <= 1e-4f) continue;
            cx /= cl; cy /= cl;
            float run = (g != null && g.Built) ? g.FreeRun(meX, meY, cx, cy, 6.0f) : 6.0f;
            float latGain = hasAxisDir ? Math.Abs(cx * (-axisDirY) + cy * axisDirX) * run : Math.Abs(cx * p1x + cy * p1y) * run;
            bool clears = latGain >= needClear;
            float score = (clears ? 100f : 0f) + Math.Min(latGain, 6.0f) * 8f + Math.Min(run, 6.0f) * 2f + PassByLatWeights[k] * 4f;
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = k;
                moveX = cx;
                moveY = cy;
            }
        }
        if (bestIdx >= 0) return true;
        moveX = p1x; moveY = p1y;
        return true;
    }

    static float DistPointToSegmentSq(float px, float py, float ax, float ay, float bx, float by)
    {
        float abx = bx - ax, aby = by - ay;
        float apx = px - ax, apy = py - ay;
        float lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-6f) return apx * apx + apy * apy;
        float t = Math.Max(0f, Math.Min(1f, (apx * abx + apy * aby) / lenSq));
        float cx = ax + abx * t - px, cy = ay + aby * t - py;
        return cx * cx + cy * cy;
    }
}

public struct BossMemRecord
{
    public int Id;
    public int X;
    public int Y;
    public long SeenUnix;
}

// Pure persistence and proximity rules for remembered boss locations.
public static class AIBossMemRules
{
    public const float SameRadius = 30f;
    public const int MaxRemembered = 32;
    public const int AbsentForgetRadius = 12;

    public static bool IsMobileSingleBoss(int id) => AICombatBoss.IsMobileSingle(id);

    // Filters loaded boss entries, collapses mobile single bosses to their newest entry by ID,
    // merges stationary same-id sightings within SameRadius (keeping the newest timestamp), and enforces MaxRemembered.
    public static List<BossMemRecord> SanitizeLoaded(int[] ids, int[] xy, long[] seen, Func<int, bool> isValidBoss)
    {
        var result = new List<BossMemRecord>();
        if (ids == null || xy == null || seen == null || isValidBoss == null) return result;
        int n = Math.Min(ids.Length, Math.Min(xy.Length / 2, seen.Length));
        float maxSq = SameRadius * SameRadius;
        for (int i = 0; i < n; i++)
        {
            int id = ids[i];
            if (id == 0 || !isValidBoss(id)) continue;
            int x = xy[2 * i];
            int y = xy[2 * i + 1];
            long ts = seen[i];
            int bestIdx = -1;
            float bestDistSq = float.MaxValue;
            bool mobileSingle = IsMobileSingleBoss(id);
            for (int j = 0; j < result.Count; j++)
            {
                if (result[j].Id != id) continue;
                if (mobileSingle)
                {
                    bestIdx = j;
                    break;
                }
                float dx = result[j].X - x;
                float dy = result[j].Y - y;
                float d2 = dx * dx + dy * dy;
                if (d2 <= maxSq && d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestIdx = j;
                }
            }
            if (bestIdx >= 0)
            {
                if (ts >= result[bestIdx].SeenUnix)
                    result[bestIdx] = new BossMemRecord { Id = id, X = x, Y = y, SeenUnix = ts };
            }
            else
            {
                result.Add(new BossMemRecord { Id = id, X = x, Y = y, SeenUnix = ts });
            }
        }
        TrimToCap(result);
        return result;
    }

    // Inserts or merges a boss sighting (by ID alone for mobile single bosses, within SameRadius for stationary bosses) and enforces MaxRemembered.
    public static bool Upsert(List<BossMemRecord> list, int id, int x, int y, long seenUnix, out bool added)
    {
        added = false;
        if (list == null || id == 0) return false;
        int bestIdx = -1;
        float bestDistSq = float.MaxValue;
        float maxSq = SameRadius * SameRadius;
        bool mobileSingle = IsMobileSingleBoss(id);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Id != id) continue;
            if (mobileSingle)
            {
                bestIdx = i;
                break;
            }
            float dx = list[i].X - x;
            float dy = list[i].Y - y;
            float d2 = dx * dx + dy * dy;
            if (d2 <= maxSq && d2 < bestDistSq)
            {
                bestDistSq = d2;
                bestIdx = i;
            }
        }
        if (bestIdx >= 0)
        {
            var old = list[bestIdx];
            if (seenUnix < old.SeenUnix) return false;
            bool changed = old.X != x || old.Y != y || seenUnix - old.SeenUnix >= 30;
            list[bestIdx] = new BossMemRecord { Id = id, X = x, Y = y, SeenUnix = seenUnix };
            return changed;
        }
        list.Add(new BossMemRecord { Id = id, X = x, Y = y, SeenUnix = seenUnix });
        added = true;
        TrimToCap(list);
        return true;
    }

    // Removes entries matching id (0 = any stationary boss; mobile single bosses are not removed by wildcard proximity) within radius of (x, y).
    public static int ForgetNear(List<BossMemRecord> list, int id, int x, int y, int radius)
    {
        if (list == null || radius < 0) return 0;
        float maxSq = (float)radius * radius;
        int removed = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var b = list[i];
            if (id == 0 && IsMobileSingleBoss(b.Id)) continue;
            if (id != 0 && b.Id != id) continue;
            float dx = b.X - x;
            float dy = b.Y - y;
            if (dx * dx + dy * dy <= maxSq)
            {
                list.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    // Removes all entries matching the given boss ID regardless of distance.
    public static int ForgetById(List<BossMemRecord> list, int id)
    {
        if (list == null || id == 0) return 0;
        int removed = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Id == id)
            {
                list.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    // Merges active boss markers (SeenUnix = 0) and remembered sightings into one deduplicated list.
    // Mobile single bosses collapse by ID (active marker overrides memory); stationary bosses collapse only within SameRadius.
    public static List<BossMemRecord> MergeActiveAndRemembered(
        IList<BossMemRecord> activeMarkers,
        IList<BossMemRecord> remembered)
    {
        var merged = new List<BossMemRecord>();
        float maxSq = SameRadius * SameRadius;
        if (activeMarkers != null)
        {
            for (int i = 0; i < activeMarkers.Count; i++)
            {
                var m = activeMarkers[i];
                if (m.Id == 0) continue;
                bool dup = false;
                bool mobile = IsMobileSingleBoss(m.Id);
                for (int j = 0; j < merged.Count; j++)
                {
                    if (merged[j].Id != m.Id) continue;
                    if (mobile) { dup = true; break; }
                    float dx = merged[j].X - m.X;
                    float dy = merged[j].Y - m.Y;
                    if (dx * dx + dy * dy <= maxSq) { dup = true; break; }
                }
                if (!dup)
                    merged.Add(new BossMemRecord { Id = m.Id, X = m.X, Y = m.Y, SeenUnix = 0 });
            }
        }
        if (remembered != null)
        {
            for (int i = 0; i < remembered.Count; i++)
            {
                var b = remembered[i];
                if (b.Id == 0) continue;
                bool mobile = IsMobileSingleBoss(b.Id);
                int matchIdx = -1;
                for (int j = 0; j < merged.Count; j++)
                {
                    if (merged[j].Id != b.Id) continue;
                    if (mobile) { matchIdx = j; break; }
                    float dx = merged[j].X - b.X;
                    float dy = merged[j].Y - b.Y;
                    if (dx * dx + dy * dy <= maxSq) { matchIdx = j; break; }
                }
                if (matchIdx < 0)
                {
                    merged.Add(b);
                }
                else if (merged[matchIdx].SeenUnix > 0 && b.SeenUnix > merged[matchIdx].SeenUnix)
                {
                    merged[matchIdx] = b;
                }
            }
        }
        return merged;
    }

    public static void TrimToCap(List<BossMemRecord> list)
    {
        if (list == null || list.Count <= MaxRemembered) return;
        list.Sort((a, b) => b.SeenUnix.CompareTo(a.SeenUnix));
        list.RemoveRange(MaxRemembered, list.Count - MaxRemembered);
    }
}
