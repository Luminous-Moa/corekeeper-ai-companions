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

public enum BossAllowSource : byte
{
    None = 0,
    SelfHunt = 1,
    HostEngaged = 2,
    AllyHunt = 3,
}

public enum BossStallKind : byte
{
    None = 0,
    AllWaysBlocked = 1,
    OutsideApproach = 2,
    InsideNoProgress = 3,
}

public enum BossHuntBlockReason : byte
{
    None = 0,
    PatrolPassLimit = 1,
    ConsecutiveDowns = 2,
    RecoveryExhausted = 3,
    Retreat = 4,
    BossAbsent = 5,
    AmbushTimeout = 6,
    LocationUnknown = 7,
    UnsupportedBoss = 8,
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
    public bool HostInRecognitionRange;
    public bool HostEngagedLatched;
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
    public bool IsNonBossTell;

    public static BossHazard Circle(float x, float y, float radius, bool isNonBossTell = false)
        => new BossHazard { Kind = BossHazardKind.Circle, X = x, Y = y, HalfW = radius, HalfH = radius, IsNonBossTell = isNonBossTell };

    public static BossHazard Box(float x, float y, float halfW, float halfH, bool isNonBossTell = false)
        => new BossHazard { Kind = BossHazardKind.Box, X = x, Y = y, HalfW = halfW, HalfH = halfH, IsNonBossTell = isNonBossTell };

    public static BossHazard Line(float x, float y, float dirX, float dirY, float halfW, float length, bool isNonBossTell = false)
        => new BossHazard { Kind = BossHazardKind.Line, X = x, Y = y, DirX = dirX, DirY = dirY, HalfW = halfW, HalfH = length, IsNonBossTell = isNonBossTell };
}

public enum BossPriorityKind : byte
{
    None = 0,
    HealingOrb = 1,
    Exploder = 2,
    SummonEgg = 3,
    SummonCocoon = 4,
    Add = 5,
}

public struct BossPriorityTarget
{
    public float X;
    public float Y;
    public float Dist;
    public bool IsHealingOrb;
    public bool LineOpen;
    public BossPriorityKind Kind;
    public int Hp;
    public int MaxHp;
    public float RemainingHatchSec;
    public float DistToBoss;
    public int EntityIndex;
    public bool TargetsMeOrContact;
}

public enum BossPathGoal : byte
{
    None = 0,
    MeleeTarget = 1,
    RangedLos = 2,
    ArenaEntry = 3,
}

public struct BossPathSummary
{
    public bool Found;
    public int BestCost;
    public int BestSteps;
    public int MinDamageTiles;
    public float FirstMoveX;
    public float FirstMoveY;
    public bool NextStepDamage;
    public bool GoalInGrid;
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
    public bool HasStageableInstantPotionForCooldown;
    public float EstimatedOneHitFrac;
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
    public bool HasPotionCount;
    public int InstantPotionsLeft;
    public bool InPotionSettle;
    public float PotionCooldownLeft;
    public BossEmergencyBlockKind EmergencyBlock;
    public int DownedAllies;
    public float MeleeEffDps;
    public float RangedEffDps;
    public float FrameDamageFrac;
    public int FrameHitCount;
    public int ArenaAllyCount;
    public int ArenaAddCount;
    public int ArenaAttackableAddCount;
    public bool DownedAlliesObserved;
    public BossTacticBlock ActiveBlock;
}

public enum BossEmergencyBlockKind { None = 0, HotbarFull = 1, EatRetryCooling = 2 }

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
    public bool IsLocalDetour;
    public bool AllowDamageFloorStep;
    public bool IsHardHazardEvade;
    public bool IsPotionCooldownHold;
    public BossPathSummary PathSummary;
    public string Why;
}

public sealed class BossMemory
{
    public const int DjkSide = 15;
    public const int DjkCells = DjkSide * DjkSide;

    public readonly float[] WayRun = new float[16];
    public readonly int[] DjkStamp = new int[DjkCells];
    public readonly int[] DjkCost = new int[DjkCells];
    public readonly int[] DjkDmg = new int[DjkCells];
    public readonly int[] DjkSteps = new int[DjkCells];
    public readonly int[] DjkHeapCell = new int[DjkCells];
    public readonly int[] DjkHeapPos = new int[DjkCells];
    public readonly sbyte[] DjkFirstX = new sbyte[DjkCells];
    public readonly sbyte[] DjkFirstY = new sbyte[DjkCells];
    public int DjkStampGen;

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
    public float LastStallTickAt = -1f;
    public float OutsideElapsed;
    public float NoProgressElapsed;
    public float OwnNoAttackElapsed;
    public float OwnBestGoalDist = float.MaxValue;
    public float LastOwnAttackAt = -99f;
    public float FightStartedAt = -1f;
    public float StallPauseAttackAt = float.NegativeInfinity;
    public int StallPauseAskId;

    public float DamageFloorTraverseUntil = -99f;
    public float DamageFloorStaySince = -1f;
    public float DamageFloorExitCooldownUntil = -99f;
    public bool LastTickSoftDmgEvade;
    public float SoftDmgEvadeExitSince = -1f;
    public float PotionCdHoldSince = -1f;
    public bool LastTickInDamageFloor;

    public readonly float[] WeaponFlipTimes = new float[8];
    public int WeaponFlipHead;
    public readonly float[] DmgEvadeTimes = new float[12];
    public int DmgEvadeHead;

    public BossPathSummary LastPathSummary;
    public BossTacticOverride ActiveTactic;

    public readonly int[] BurstBucketTick = new int[AICombatBoss.BurstBucketCount];
    public readonly float[] BurstBucketFrac = new float[AICombatBoss.BurstBucketCount];
    public readonly int[] BurstBucketHits = new int[AICombatBoss.BurstBucketCount];
    public float MeleeFallbackUntil = -99f;
    public bool HasLastWeaponMode;
    public bool LastWeaponRanged;
    public float LastWeaponSwitchAt = -99f;
    public float LastMeleeDamageTrackUntil = -99f;
    public readonly int[] SkipPriorityIds = new int[AICombatBoss.PrioritySkipSlots];
    public readonly float[] SkipPriorityUntil = new float[AICombatBoss.PrioritySkipSlots];
    public int PrioStallEntityIndex = -1;
    public float PrioStallStartAt = -99f;
    public float PrioStallBestDist = float.MaxValue;

    public BossMemory()
    {
        for (int i = 0; i < BurstBucketTick.Length; i++)
            BurstBucketTick[i] = int.MinValue;
        for (int i = 0; i < SkipPriorityIds.Length; i++)
        {
            SkipPriorityIds[i] = -1;
            SkipPriorityUntil[i] = -99f;
        }
        for (int i = 0; i < WeaponFlipTimes.Length; i++)
            WeaponFlipTimes[i] = -99f;
        for (int i = 0; i < DmgEvadeTimes.Length; i++)
            DmgEvadeTimes[i] = -99f;
    }

    public void ClearFlapHistory()
    {
        for (int i = 0; i < WeaponFlipTimes.Length; i++)
            WeaponFlipTimes[i] = -99f;
        WeaponFlipHead = 0;
        for (int i = 0; i < DmgEvadeTimes.Length; i++)
            DmgEvadeTimes[i] = -99f;
        DmgEvadeHead = 0;
    }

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
        LastStallTickAt = -1f;
        OutsideElapsed = 0f;
        NoProgressElapsed = 0f;
        OwnNoAttackElapsed = 0f;
        OwnBestGoalDist = float.MaxValue;
        LastOwnAttackAt = -99f;
        FightStartedAt = -1f;
        StallPauseAttackAt = float.NegativeInfinity;
        StallPauseAskId = 0;
        DamageFloorTraverseUntil = -99f;
        DamageFloorStaySince = -1f;
        DamageFloorExitCooldownUntil = -99f;
        LastTickSoftDmgEvade = false;
        SoftDmgEvadeExitSince = -1f;
        PotionCdHoldSince = -1f;
        LastTickInDamageFloor = false;
        ClearFlapHistory();
        LastPathSummary = default;
        ActiveTactic = default;
        for (int i = 0; i < BurstBucketTick.Length; i++)
        {
            BurstBucketTick[i] = int.MinValue;
            BurstBucketFrac[i] = 0f;
            BurstBucketHits[i] = 0;
        }
        MeleeFallbackUntil = -99f;
        HasLastWeaponMode = false;
        LastWeaponRanged = false;
        LastWeaponSwitchAt = -99f;
        LastMeleeDamageTrackUntil = -99f;
        for (int i = 0; i < SkipPriorityIds.Length; i++)
        {
            SkipPriorityIds[i] = -1;
            SkipPriorityUntil[i] = -99f;
        }
        PrioStallEntityIndex = -1;
        PrioStallStartAt = -99f;
        PrioStallBestDist = float.MaxValue;
    }

    public void ClearTacticOverride()
    {
        ActiveTactic = default;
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

public struct BossWalkSample
{
    public int X;
    public int Y;
    public float At;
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
    public const float AddContactDist = 1.6f;
    public const float HealPriorityHpFrac = 0.55f;
    public const float GiveUpHpFrac = 0.35f;
    public const float PotionCooldownBlockSeconds = 1.5f;
    public const float PotionCooldownCriticalHpFrac = 0.20f;
    public const float PotionCooldownBurstSafetyMult = 1.15f;
    public const float PotionCooldownHoldStuckMaxSeconds = 8.0f;
    public const float BossRetreatDisengageSeconds = 15.0f;
    public const float BossRetreatDisengageMinEarlyClearSeconds = 2.0f;
    public const float BossRetreatDisengageEscapeRadius = 16.0f;
    public const float BossRetreatDisengageArenaPad = 10.0f;
    public const float ExplicitRetreatMinHoldSeconds = 10f;
    public const float ExplicitRetreatExitMarginTiles = 10f;
    public const float BossEntryTrailMaxAgeSeconds = 60f;
    public const float BossEntryTrailMaxStepGapTiles = 8f;
    public const int GiveUpDowns = 2;
    public const float StallBlockedSeconds = 3.0f;
    public const float StallOutsideSeconds = 4.0f;
    public const float StallNoProgressSeconds = 8.0f;
    public const float CompanionHuntTooCloseTiles = 5.0f;
    public const float CompanionHuntLateralMinTiles = 5.0f;
    public const float CompanionHuntSafeMinTiles = 5.5f;
    public const float CompanionHuntSafeMaxTiles = 14.0f;
    public const float CompanionHuntLeaderMinTiles = 4.5f;
    public const float CompanionHuntLeaderMaxTiles = 16.0f;
    public const float CompanionHuntStandEngageDist = 12.0f;
    public const float CompanionHuntStandMinTiles = 6.0f;
    public const float CompanionHuntStandMaxTiles = 10.0f;
    public const float CompanionHuntStandIdealTiles = 7.5f;
    public const float CompanionNoAssistLateralMinTiles = 5.5f;
    public const float CompanionNoAssistMobileMinTiles = 10.0f;
    public const float CompanionNoAssistStationaryMinTiles = 12.0f;
    public const float CompanionNoAssistFarSafeTiles = 25.0f;
    public const float MeleeOverRangedDpsRatio = 1.25f;
    public const float WeaponModeHysteresisSeconds = 1.2f;
    public const int BurstBucketCount = 16;
    public const float BurstBucketSeconds = 0.25f;
    public const float MeleeBurstHpFracThreshold = 0.35f;
    public const int MeleeBurstRepeatHits = 3;
    public const float MeleeBurstRepeatHpFrac = 0.25f;
    public const float MeleeFallbackCooldownSeconds = 10.0f;
    public const float MeleeDamageTrackGraceSeconds = 0.6f;
    public const float PriorityStallSeconds = 2.5f;
    public const float PrioritySkipSeconds = 4.0f;
    public const int PrioritySkipSlots = 4;
    public const float PriorityStallProgressEps = 0.35f;
    public const float ExploderThreatDist = 12.0f;
    public const float ExploderAllyThreatDist = 6.0f;
    public const int ArenaAddSwarmThreshold = 3;
    public const float AddMateAssistDist = 6.5f;
    public const float PriorityMeleeEnterDist = 6.5f;
    public const float PriorityMeleeExitDist = 7.5f;
    public const int CostDry = 1;
    public const int CostSlow = 2;
    public const int CostDamageFloor = 6;
    public const int CostDamageFloorCooldown = 12;
    public const int CostAddHazard = 3;
    public const float DamageFloorMaxStaySeconds = 1.2f;
    public const float BreachFloorMaxStaySeconds = 2.0f;
    public const float DamageFloorWetTraverseSeconds = 0.65f;
    public const float DamageFloorTraverseGraceSeconds = 0.9f;
    public const float DamageFloorExitCooldownSeconds = 0.45f;
    public const float DamageFloorExitClearance = AIHazardStep.DamageFloorExitClearance;
    public const float DamageFloorExitClearanceMaxSeconds = AIHazardStep.DamageFloorExitClearanceMaxSeconds;
    public const float OuterStallTriggerSeconds = 2.5f;
    public const float CombatStallTriggerSeconds = 4.5f;
    public const float ModeFlapWindowSeconds = 3.0f;
    public const int ModeFlapWeaponFlipThreshold = 3;
    public const int ModeFlapDmgEvadeThreshold = 4;
    public const float SummonTeamAllyFactor = 0.50f;
    public const float SummonTeamDpsCapMult = 3.0f;
    public const float SummonHatchTimeSafetyFrac = 0.85f;
    public const float SummonWalkSpeedEstimate = 4.5f;
    public const float CocoonAllyWakeRadius = 6.0f;
    public const float CocoonQuickKillMaxSeconds = 2.55f;

    static readonly BossSpec[] SupportedSpecs = BuildSpecs();
    static readonly float[] Cos16 = BuildTrig(true);
    static readonly float[] Sin16 = BuildTrig(false);
    static readonly int[] DjkDx = { 1, -1, 0, 0, 1, 1, -1, -1 };
    static readonly int[] DjkDy = { 0, 0, 1, -1, 1, -1, 1, -1 };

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

    // Strips a diagnostic cause prefix (e.g. "projectile:", "explosion:") before ObjectID lookup.
    public static string StripDownByPrefix(string downBy)
    {
        if (string.IsNullOrEmpty(downBy)) return "";
        int colon = downBy.IndexOf(':');
        if (colon < 0 || colon + 1 >= downBy.Length) return downBy;
        string prefix = downBy.Substring(0, colon);
        if (string.Equals(prefix, "projectile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prefix, "explosion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prefix, "enemy", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prefix, "other", StringComparison.OrdinalIgnoreCase))
            return downBy.Substring(colon + 1);
        return downBy;
    }

    // Returns true for boss-exclusive projectiles, mortars, beams, body parts, and explosions (excludes player/pet and shared mob shots).
    public static bool IsBossAttackObjectId(int objectId)
    {
        switch (objectId)
        {
            case 2220: // RobotBossAttackPushback
            case 3111: // OctopusTentacle
            case 3148: // SnakeBossSegment
            case 3158: // CoreBossBeam
            case 3159: // CoreBossOrb
            case 3169: // WallBossBulb
            case 3170: // WallBossHead
            case 3185: // GiantCicadaBossShield
            case 3193: // RobotBossLeg
            case 3195: // RobotBossVoidChaser
            case 5637: // HydraBossStalactite
            case 5851: // HydraBossIceShard
            case 6613: // MovingVoidTrapMortarProjectile
            case 9235: // OctopusBossProjectile
            case 9239: // ScarabBossProjectile
            case 9240: // LavaSlimeBossProjectile
            case 9257: // CoreBossWhirlwindProjectile
            case 9259: // CoreBossScarabProjectile
            case 9260: // CoreBossElectricProjectile
            case 9284: // RobotBossLargeProjectile
            case 9300: // LarvaHiveBossMortarProjectile
            case 9301: // PoisonSlimeBossMortarProjectile
            case 9302: // ShamanBossMortarProjectile
            case 9303: // SandExplosion
            case 9304: // SandExplosionWithScarab
            case 9313: // HydraBossBeamMortarProjectile
            case 9314: // HydraBossStalactiteMortarProjectile
            case 9315: // HydraBossShockwaveMortarProjectile
            case 9316: // HydraBossIceShardMortarProjectile
            case 9317: // HydraBossLavaMortarProjectile
            case 9318: // HydraBossSpawnNilipedeMortarProjectile
            case 9332: // RobotBossVoidMortarProjectile
            case 9333: // RobotBossFireRocketMortarProjectile
                return true;
            default:
                return false;
        }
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

    // Host engagement check: rejects full-HP untouched walk-bys, sustains engagement while host stays in boss recognition range.
    public static bool HostEngaged(in BossHostSignal s, BossCapabilities caps = BossCapabilities.None)
    {
        if ((caps & BossCapabilities.PatrolToEnrage) != 0)
        {
            if (!s.HasHost || s.BossIsReseting) return false;
            if (s.HostWasLastAttacker || s.HostHitRecently) return true;
            return s.BossEnraged && (s.BossTargetsHost || s.HostInRecognitionRange || s.HostInArena);
        }
        if (!s.HasHost || s.BossIsReseting) return false;
        if (s.HostWasLastAttacker) return true;
        if (!s.BossInCombat) return false;
        if (s.HostEngagedLatched && s.HostInRecognitionRange) return true;
        return s.BossDamaged
            && (s.BossTargetsHost || s.HostInRecognitionRange || (s.HostInArena && s.HostHitRecently));
    }

    public static BossAllowSource EvaluateBossAllow(int objectId, bool hostEngaged, bool isHuntTarget, bool allyHunting = false)
    {
        if (!IsSupported(objectId)) return BossAllowSource.None;
        if (isHuntTarget) return BossAllowSource.SelfHunt;
        if (hostEngaged) return BossAllowSource.HostEngaged;
        if (allyHunting) return BossAllowSource.AllyHunt;
        return BossAllowSource.None;
    }

    public static bool BossAllowed(int objectId, bool hostEngaged, bool isHuntTarget, bool allyHunting = false)
        => EvaluateBossAllow(objectId, hostEngaged, isHuntTarget, allyHunting) != BossAllowSource.None;

    // Only human host engagement uses the 5s allow grace window; ally hunt assist and self hunt drop immediately.
    public static bool BossAllowUsesGrace(BossAllowSource source)
        => source == BossAllowSource.HostEngaged;

    // Checks whether a live boss matches a followed teammate's active hunt target.
    public static bool MatchesAllyHuntBoss(
        int bossId, float bossX, float bossY,
        bool allyActive, int allyBossId,
        bool allyHasTarget, int allyTargetX, int allyTargetY,
        float maxRadius)
    {
        if (!allyActive || !IsSupported(bossId)) return false;
        if (allyBossId != 0 && allyBossId != bossId) return false;
        if (IsMobileSingle(bossId))
            return allyBossId == bossId;
        if (allyHasTarget)
        {
            if (!IsFinite(bossX, bossY)) return false;
            float dx = bossX - allyTargetX, dy = bossY - allyTargetY;
            if (dx * dx + dy * dy > maxRadius * maxRadius) return false;
        }
        return allyBossId == bossId || allyHasTarget;
    }

    // Matches a boss against a hunt goal, enforcing any already-confirmed boss ID on coordinate-only hunts.
    public static bool MatchesHuntTarget(
        int goalBossId, int confirmedBossId,
        bool hasTarget, float targetX, float targetY,
        int bossId, float bossX, float bossY,
        float maxRadius)
    {
        if (goalBossId != 0 && goalBossId != bossId) return false;
        if (goalBossId == 0 && confirmedBossId != 0 && confirmedBossId != bossId) return false;
        int effBossId = goalBossId != 0 ? goalBossId : confirmedBossId;
        if (IsMobileSingle(bossId) && effBossId == bossId)
            return true;
        if (hasTarget)
        {
            if (!IsFinite(bossX, bossY) || !IsFinite(targetX, targetY)) return false;
            float dx = bossX - targetX, dy = bossY - targetY;
            if (dx * dx + dy * dy > maxRadius * maxRadius) return false;
        }
        return true;
    }

    // True when a hunt state is still active and eligible to receive a boss kill confirmation or propagation.
    public static bool CanPropagateHuntKill(bool killed, bool retreated, string stalledWhy)
        => !killed && !retreated && string.IsNullOrEmpty(stalledWhy);

    public static StepWhy StepWhyForBossHuntBlock(BossHuntBlockReason reason)
    {
        switch (reason)
        {
            case BossHuntBlockReason.PatrolPassLimit: return StepWhy.BossFirepower;
            case BossHuntBlockReason.ConsecutiveDowns:
            case BossHuntBlockReason.RecoveryExhausted:
            case BossHuntBlockReason.Retreat: return StepWhy.BossDefeat;
            case BossHuntBlockReason.BossAbsent:
            case BossHuntBlockReason.AmbushTimeout:
            case BossHuntBlockReason.LocationUnknown: return StepWhy.BossMissing;
            case BossHuntBlockReason.UnsupportedBoss: return StepWhy.BossUnsupported;
            default: return StepWhy.None;
        }
    }

    public static string NormalizeBossHuntEndOutcome(string outcome)
    {
        if (string.IsNullOrEmpty(outcome)) return "";
        if (outcome == "completed") return "completed";
        if (outcome == "blocked") return "blocked";
        return "cancelled";
    }

    // Computes radial offset from a mobile boss's orbital corridor centered at anchor (Core-centered orbit when radius >= 10).
    public static float CompanionOrbitalLateralOffset(float x, float y, float anchorX, float anchorY, out bool hasOrbitalAxis)
    {
        float radX = anchorX, radY = anchorY;
        hasOrbitalAxis = Norm(ref radX, ref radY);
        if (!hasOrbitalAxis) return Dist(x, y, anchorX, anchorY);
        float anchorR = Dist(anchorX, anchorY, 0f, 0f);
        if (anchorR >= 10f)
            return Math.Abs(Dist(x, y, 0f, 0f) - anchorR);
        return Math.Abs((x - anchorX) * radX + (y - anchorY) * radY);
    }

    private static float CompanionOrbitalSignedOffset(float x, float y, float anchorX, float anchorY, out bool hasOrbitalAxis)
    {
        float radX = anchorX, radY = anchorY;
        hasOrbitalAxis = Norm(ref radX, ref radY);
        if (!hasOrbitalAxis) return 0f;
        float anchorR = Dist(anchorX, anchorY, 0f, 0f);
        if (anchorR >= 10f)
            return Dist(x, y, 0f, 0f) - anchorR;
        return (x - anchorX) * radX + (y - anchorY) * radY;
    }

    // Active when the leader is waiting at ambush/intercept or close enough to the target spot to engage mobile-boss stand positioning.
    public static bool ShouldUseCompanionMobileHuntStand(
        bool leaderWaiting,
        bool hasTarget,
        float leaderX, float leaderY,
        float targetX, float targetY)
    {
        if (leaderWaiting) return true;
        return hasTarget && IsFinite(leaderX, leaderY) && IsFinite(targetX, targetY)
            && Dist(leaderX, leaderY, targetX, targetY) <= CompanionHuntStandEngageDist;
    }

    // True when a companion following a mobile-boss hunter stands at a safe flanking distance off the orbital corridor centerline.
    public static bool IsCompanionMobileHuntSafeStand(
        float meX, float meY,
        float leaderX, float leaderY,
        bool hasTarget, float targetX, float targetY)
    {
        if (!IsFinite(meX, meY) || !IsFinite(leaderX, leaderY)) return false;
        bool useTarget = hasTarget && IsFinite(targetX, targetY);
        float anchorX = useTarget ? targetX : leaderX;
        float anchorY = useTarget ? targetY : leaderY;
        float maxAnchor = Math.Min(CompanionHuntSafeMaxTiles, BossSenseRange - 2f);
        float dAnchor = Dist(meX, meY, anchorX, anchorY);
        if (dAnchor < CompanionHuntSafeMinTiles || dAnchor > maxAnchor) return false;
        float dLeader = Dist(meX, meY, leaderX, leaderY);
        if (dLeader < CompanionHuntLeaderMinTiles || dLeader > CompanionHuntLeaderMaxTiles) return false;
        float lateral = CompanionOrbitalLateralOffset(meX, meY, anchorX, anchorY, out bool hasOrbitalAxis);
        if (hasOrbitalAxis && lateral < CompanionHuntLateralMinTiles) return false;
        return true;
    }

    // True when a companion following a mobile-boss hunter stands too close to the leader or ambush tile.
    public static bool IsCompanionMobileHuntTooClose(
        float meX, float meY,
        float leaderX, float leaderY,
        bool hasTarget, float targetX, float targetY)
    {
        if (!IsFinite(meX, meY) || !IsFinite(leaderX, leaderY)) return false;
        if (Dist(meX, meY, leaderX, leaderY) <= CompanionHuntTooCloseTiles) return true;
        if (hasTarget && IsFinite(targetX, targetY) && Dist(meX, meY, targetX, targetY) <= CompanionHuntTooCloseTiles)
            return true;
        return false;
    }

    // True when a companion near the leader/target is not yet on a safe lateral stand and should step to a stand tile.
    public static bool NeedsCompanionMobileHuntStandMove(
        float meX, float meY,
        float leaderX, float leaderY,
        bool hasTarget, float targetX, float targetY)
    {
        if (!IsFinite(meX, meY) || !IsFinite(leaderX, leaderY)) return false;
        if (IsCompanionMobileHuntSafeStand(meX, meY, leaderX, leaderY, hasTarget, targetX, targetY)) return false;
        if (Dist(meX, meY, leaderX, leaderY) <= CompanionHuntSafeMaxTiles) return true;
        if (hasTarget && IsFinite(targetX, targetY) && Dist(meX, meY, targetX, targetY) <= CompanionHuntStandEngageDist)
            return true;
        return false;
    }

    private static void TrackSideTop2(
        int cx, int cy, float score,
        ref bool has1, ref int x1, ref int y1, ref float s1,
        ref bool has2, ref int x2, ref int y2, ref float s2)
    {
        if (!has1 || score > s1)
        {
            if (has1) { has2 = true; x2 = x1; y2 = y1; s2 = s1; }
            has1 = true; x1 = cx; y1 = cy; s1 = score;
        }
        else if (!has2 || score > s2)
        {
            has2 = true; x2 = cx; y2 = cy; s2 = score;
        }
    }

    private static int PackDiverseTopCandidates(
        bool hasPos1, int px1, int py1, float ps1,
        bool hasPos2, int px2, int py2, float ps2,
        bool hasNeg1, int nx1, int ny1, float ns1,
        bool hasNeg2, int nx2, int ny2, float ns2,
        (int x, int y)[] results,
        int maxCount)
    {
        int n = 0;
        void Add(bool ok, int x, int y)
        {
            if (!ok || n >= maxCount || n >= results.Length) return;
            for (int i = 0; i < n; i++)
                if (results[i].x == x && results[i].y == y) return;
            results[n++] = (x, y);
        }
        bool posFirst = hasPos1 && (!hasNeg1 || ps1 >= ns1);
        if (posFirst)
        {
            Add(hasPos1, px1, py1);
            Add(hasNeg1, nx1, ny1);
            Add(hasPos2, px2, py2);
            Add(hasNeg2, nx2, ny2);
        }
        else
        {
            Add(hasNeg1, nx1, ny1);
            Add(hasPos1, px1, py1);
            Add(hasNeg2, nx2, ny2);
            Add(hasPos2, px2, py2);
        }
        return n;
    }

    // Picks up to maxCount walkable lateral stand tiles passing IsCompanionMobileHuntSafeStand, prioritizing the top candidate and opposite-side fallback.
    public static int TryPickCompanionBossStandCandidates(
        float meX, float meY,
        float leaderX, float leaderY,
        bool hasTarget, float targetX, float targetY,
        Func<int, int, bool> isWalkable,
        (int x, int y)[] results,
        int maxCount = 4)
    {
        if (isWalkable == null || results == null || results.Length == 0 || maxCount <= 0
            || !IsFinite(meX, meY) || !IsFinite(leaderX, leaderY))
            return 0;
        bool useTarget = hasTarget && IsFinite(targetX, targetY);
        float anchorX = useTarget ? targetX : leaderX;
        float anchorY = useTarget ? targetY : leaderY;
        float[] radii = { 7f, 8f, 6f, 9f, 10f };
        var seen = new HashSet<long>();
        bool hasPos1 = false, hasPos2 = false, hasNeg1 = false, hasNeg2 = false;
        int px1 = 0, py1 = 0, px2 = 0, py2 = 0, nx1 = 0, ny1 = 0, nx2 = 0, ny2 = 0;
        float ps1 = float.NegativeInfinity, ps2 = float.NegativeInfinity, ns1 = float.NegativeInfinity, ns2 = float.NegativeInfinity;

        for (int ri = 0; ri < radii.Length; ri++)
        {
            float r = radii[ri];
            for (int ai = 0; ai < 16; ai++)
            {
                int cx = (int)Math.Round(anchorX + Cos16[ai] * r);
                int cy = (int)Math.Round(anchorY + Sin16[ai] * r);
                long key = ((long)cx << 32) ^ (uint)cy;
                if (!seen.Add(key)) continue;
                if (!IsCompanionMobileHuntSafeStand(cx, cy, leaderX, leaderY, hasTarget, targetX, targetY)) continue;
                if (!isWalkable(cx, cy)) continue;
                float dAnchor = Dist(cx, cy, anchorX, anchorY);
                float signed = CompanionOrbitalSignedOffset(cx, cy, anchorX, anchorY, out bool hasOrbitalAxis);
                float radialOffset = hasOrbitalAxis ? Math.Abs(signed) : dAnchor;
                float dMe = Dist(meX, meY, cx, cy);
                float score = radialOffset * 6f
                    - Math.Abs(dAnchor - CompanionHuntStandIdealTiles) * 2f
                    - dMe * 0.5f;
                bool posSide = hasOrbitalAxis ? signed >= 0f : (ai < 8);
                if (posSide)
                    TrackSideTop2(cx, cy, score, ref hasPos1, ref px1, ref py1, ref ps1, ref hasPos2, ref px2, ref py2, ref ps2);
                else
                    TrackSideTop2(cx, cy, score, ref hasNeg1, ref nx1, ref ny1, ref ns1, ref hasNeg2, ref nx2, ref ny2, ref ns2);
            }
        }
        return PackDiverseTopCandidates(hasPos1, px1, py1, ps1, hasPos2, px2, py2, ps2, hasNeg1, nx1, ny1, ns1, hasNeg2, nx2, ny2, ns2, results, maxCount);
    }

    // Picks the top walkable lateral stand tile passing IsCompanionMobileHuntSafeStand.
    public static bool TryPickCompanionBossStandTile(
        float meX, float meY,
        float anchorX, float anchorY,
        bool hasTarget, float targetX, float targetY,
        Func<int, int, bool> isWalkable,
        out int standX, out int standY)
        => TryPickCompanionBossStandTile(meX, meY, anchorX, anchorY, hasTarget, targetX, targetY, isWalkable, out standX, out standY, anchorX, anchorY);

    public static bool TryPickCompanionBossStandTile(
        float meX, float meY,
        float anchorX, float anchorY,
        bool hasTarget, float targetX, float targetY,
        Func<int, int, bool> isWalkable,
        out int standX, out int standY,
        float leaderX, float leaderY)
    {
        var buf = new (int x, int y)[1];
        if (TryPickCompanionBossStandCandidates(meX, meY, leaderX, leaderY, hasTarget, targetX, targetY, isWalkable, buf, 1) > 0)
        {
            standX = buf[0].x;
            standY = buf[0].y;
            return true;
        }
        standX = 0;
        standY = 0;
        return false;
    }

    public const float CompanionNoAssistTargetNearTiles = 22f;

    // True when a companion that cannot assist the leader's boss hunt is already outside the boss danger zone.
    public static bool IsCompanionNoAssistSafe(
        float meX, float meY,
        float leaderX, float leaderY,
        bool isMobile,
        bool hasTarget, float targetX, float targetY)
    {
        if (!IsFinite(meX, meY) || !IsFinite(leaderX, leaderY)) return true;
        bool useTarget = hasTarget && IsFinite(targetX, targetY);
        float dLeader = Dist(meX, meY, leaderX, leaderY);
        float dTarget = useTarget ? Dist(meX, meY, targetX, targetY) : dLeader;
        if (isMobile)
        {
            float anchorX = useTarget ? targetX : leaderX;
            float anchorY = useTarget ? targetY : leaderY;
            float lateral = CompanionOrbitalLateralOffset(meX, meY, anchorX, anchorY, out bool hasOrbitalAxis);
            if (hasOrbitalAxis && lateral < CompanionNoAssistLateralMinTiles)
                return false;
            if (dLeader >= CompanionNoAssistFarSafeTiles && dTarget >= CompanionNoAssistFarSafeTiles)
                return true;
            return dLeader >= CompanionNoAssistMobileMinTiles
                && (!useTarget || dTarget >= CompanionNoAssistMobileMinTiles);
        }
        if (dLeader >= CompanionNoAssistFarSafeTiles && dTarget >= CompanionNoAssistFarSafeTiles)
            return true;
        return dLeader >= CompanionNoAssistStationaryMinTiles
            && (!useTarget || dTarget >= CompanionNoAssistStationaryMinTiles);
    }

    // Determines whether a non-assisting companion should search for an escape tile and which local center to search around.
    public static bool ShouldSearchCompanionNoAssistEscape(
        float meX, float meY,
        float leaderX, float leaderY,
        bool isMobile,
        bool hasTarget, float targetX, float targetY,
        out bool useLocalAnchor, out float anchorX, out float anchorY)
    {
        useLocalAnchor = false;
        anchorX = leaderX;
        anchorY = leaderY;
        if (!IsFinite(meX, meY) || !IsFinite(leaderX, leaderY)) return false;
        if (IsCompanionNoAssistSafe(meX, meY, leaderX, leaderY, isMobile, hasTarget, targetX, targetY))
            return false;

        bool useTarget = hasTarget && IsFinite(targetX, targetY);
        if (!useTarget)
        {
            if (Dist(meX, meY, leaderX, leaderY) > CompanionNoAssistTargetNearTiles)
                return false;
            useLocalAnchor = true;
            anchorX = leaderX;
            anchorY = leaderY;
            return true;
        }

        float dLeaderTarget = Dist(leaderX, leaderY, targetX, targetY);
        float dMeTarget = Dist(meX, meY, targetX, targetY);
        float dMeLeader = Dist(meX, meY, leaderX, leaderY);
        bool nearTarget = dMeTarget <= CompanionNoAssistFarSafeTiles;
        bool leaderNearTarget = dLeaderTarget <= CompanionNoAssistFarSafeTiles;

        if (isMobile)
        {
            float lateral = CompanionOrbitalLateralOffset(meX, meY, targetX, targetY, out bool hasAxis);
            if (hasAxis && lateral < CompanionNoAssistLateralMinTiles)
            {
                bool useMe = !nearTarget || dMeTarget > 18f;
                useLocalAnchor = useMe;
                anchorX = useMe ? meX : targetX;
                anchorY = useMe ? meY : targetY;
                return true;
            }
        }

        if (nearTarget || (leaderNearTarget && dMeLeader <= CompanionNoAssistTargetNearTiles))
        {
            useLocalAnchor = !nearTarget;
            anchorX = nearTarget ? targetX : leaderX;
            anchorY = nearTarget ? targetY : leaderY;
            return true;
        }
        return false;
    }

    // Picks up to maxCount walkable outer tiles passing IsCompanionNoAssistSafe so a non-assisting companion can step out of danger before waiting.
    public static int TryPickCompanionNoAssistSafeCandidates(
        float meX, float meY,
        float leaderX, float leaderY,
        bool isMobile,
        bool hasTarget, float targetX, float targetY,
        Func<int, int, bool> isWalkable,
        (int x, int y)[] results,
        int maxCount = 4,
        float searchCenterX = float.NaN,
        float searchCenterY = float.NaN)
    {
        if (isWalkable == null || results == null || results.Length == 0 || maxCount <= 0
            || !IsFinite(meX, meY) || !IsFinite(leaderX, leaderY))
            return 0;
        bool useTarget = hasTarget && IsFinite(targetX, targetY);
        float anchorX = useTarget ? targetX : leaderX;
        float anchorY = useTarget ? targetY : leaderY;
        bool customCenter = IsFinite(searchCenterX, searchCenterY);
        float centerX = customCenter ? searchCenterX : anchorX;
        float centerY = customCenter ? searchCenterY : anchorY;
        float[] radii = customCenter
            ? (isMobile ? new[] { 8f, 10f, 12f, 15f } : new[] { 12f, 14f, 16f, 18f })
            : (isMobile ? new[] { 11f, 13f, 15f, 17f } : new[] { 13f, 15f, 17f, 19f });
        var seen = new HashSet<long>();
        bool hasPos1 = false, hasPos2 = false, hasNeg1 = false, hasNeg2 = false;
        int px1 = 0, py1 = 0, px2 = 0, py2 = 0, nx1 = 0, ny1 = 0, nx2 = 0, ny2 = 0;
        float ps1 = float.NegativeInfinity, ps2 = float.NegativeInfinity, ns1 = float.NegativeInfinity, ns2 = float.NegativeInfinity;

        for (int ri = 0; ri < radii.Length; ri++)
        {
            float r = radii[ri];
            for (int ai = 0; ai < 16; ai++)
            {
                int cx = (int)Math.Round(centerX + Cos16[ai] * r);
                int cy = (int)Math.Round(centerY + Sin16[ai] * r);
                long key = ((long)cx << 32) ^ (uint)cy;
                if (!seen.Add(key)) continue;
                if (!IsCompanionNoAssistSafe(cx, cy, leaderX, leaderY, isMobile, hasTarget, targetX, targetY)) continue;
                if (!isWalkable(cx, cy)) continue;
                float dMe = Dist(meX, meY, cx, cy);
                bool hasAxis = false;
                float signed = isMobile ? CompanionOrbitalSignedOffset(cx, cy, anchorX, anchorY, out hasAxis) : 0f;
                float lateralBonus = isMobile && hasAxis ? Math.Min(Math.Abs(signed), 12f) * 2f : 0f;
                float score = lateralBonus - dMe * 1.5f;
                bool posSide = hasAxis ? signed >= 0f : (ai < 8);
                if (posSide)
                    TrackSideTop2(cx, cy, score, ref hasPos1, ref px1, ref py1, ref ps1, ref hasPos2, ref px2, ref py2, ref ps2);
                else
                    TrackSideTop2(cx, cy, score, ref hasNeg1, ref nx1, ref ny1, ref ns1, ref hasNeg2, ref nx2, ref ny2, ref ns2);
            }
        }
        return PackDiverseTopCandidates(hasPos1, px1, py1, ps1, hasPos2, px2, py2, ps2, hasNeg1, nx1, ny1, ns1, hasNeg2, nx2, ny2, ns2, results, maxCount);
    }

    // Component-wise max of combat-relevant stats (weaponLv, armorLv, hpMax) so pre-death snapshots survive grave drops.
    public static ExpCond MaxCombatCond(ExpCond a, ExpCond b)
    {
        if (a == null && b == null) return null;
        if (a == null) return new ExpCond { weaponLv = b.weaponLv, armorLv = b.armorLv, hpMax = b.hpMax };
        if (b == null) return new ExpCond { weaponLv = a.weaponLv, armorLv = a.armorLv, hpMax = a.hpMax };
        return new ExpCond
        {
            weaponLv = Math.Max(a.weaponLv, b.weaponLv),
            armorLv = Math.Max(a.armorLv, b.armorLv),
            hpMax = Math.Max(a.hpMax, b.hpMax),
        };
    }

    // True when a character has upgraded combat gear or max HP relative to a give-up snapshot and is alive/recovered.
    public static bool ShouldReleaseAttemptGiveUpOnUpgrade(ExpCond gaveUpCond, ExpCond nowCond, bool aliveAndRecovered)
        => aliveAndRecovered && gaveUpCond != null && nowCond != null && ExpResolve.FightUpgradeDiff(gaveUpCond, nowCond).Count > 0;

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

    // Returns the first disallowed boss index in mine, falling back to the first boss index when none is disallowed.
    public static int FirstDisallowedBossIndex(IReadOnlyList<CombatThreatInfo> mine)
    {
        if (mine == null || mine.Count == 0) return -1;
        int firstBoss = -1;
        for (int i = 0; i < mine.Count; i++)
        {
            if (!mine[i].Boss) continue;
            if (firstBoss < 0) firstBoss = i;
            if (!mine[i].BossAllowed) return i;
        }
        return firstBoss;
    }

    // Returns the active host grace deadline among allowed bosses in mine (-1 when no host grace applies).
    public static float BossHostGraceUntil(IReadOnlyList<CombatThreatInfo> mine, out bool hasHostGrace)
    {
        hasHostGrace = false;
        float best = -1f;
        if (mine == null) return best;
        for (int i = 0; i < mine.Count; i++)
        {
            if (!mine[i].Boss || !mine[i].BossAllowed) continue;
            if (mine[i].BossAllowHostGrace && mine[i].BossAllowHostGraceUntil > best)
            {
                hasHostGrace = true;
                best = mine[i].BossAllowHostGraceUntil;
            }
        }
        return best;
    }

    // True when every allowed boss in mine disallows the 5s grace window.
    public static bool AllBossesNoGrace(IReadOnlyList<CombatThreatInfo> mine)
    {
        if (mine == null || mine.Count == 0) return false;
        bool anyBoss = false;
        for (int i = 0; i < mine.Count; i++)
        {
            if (!mine[i].Boss) continue;
            anyBoss = true;
            if (!mine[i].BossAllowed || !mine[i].BossAllowNoGrace) return false;
        }
        return anyBoss;
    }

    // Returns whether a food item is an instant-heal potion usable for emergency recovery.
    public static bool IsInstantHealPotion(in CombatFood f)
        => f.Medicine && !f.HealsOverTime && f.Heal > 0;

    // Counts total carried instant-heal potions across all food entries.
    public static int CountInstantHealPotions(IReadOnlyList<CombatFood> foods)
    {
        if (foods == null || foods.Count == 0) return 0;
        int total = 0;
        for (int i = 0; i < foods.Count; i++)
        {
            var f = foods[i];
            if (IsInstantHealPotion(in f) && f.Amount > 0)
                total += f.Amount;
        }
        return total;
    }

    // Evaluates whether an instant-heal potion can be consumed right now at curHp under the active policy.
    public static bool HasReadyInstantPotionAtHp(IReadOnlyList<CombatFood> foods, int curHp, int maxHp, CombatScriptParams P, float potionCooldownLeft)
        => HasReadyInstantPotionAtHp(foods, curHp, maxHp, P, potionCooldownLeft, out _);

    public static bool HasReadyInstantPotionAtHp(IReadOnlyList<CombatFood> foods, int curHp, int maxHp, CombatScriptParams P, float potionCooldownLeft, out int pickedIndex)
    {
        pickedIndex = -1;
        if (foods == null || foods.Count == 0 || maxHp <= 0 || curHp <= 0) return false;
        if (potionCooldownLeft > PotionCooldownBlockSeconds) return false;
        if (P == null) P = CombatScriptParams.Default;
        if (P.Retreat.PotionOff) return false;
        int missing = Math.Max(0, maxHp - curHp);
        if (missing <= 0) return false;
        bool explicitPct = P.Retreat.PotionPct.HasValue && P.Retreat.PotionPct.Value > 0;
        int pctLine = explicitPct ? AICombatRetreatPolicy.PotionLineFor(0, maxHp, P) : 0;
        for (int i = 0; i < foods.Count; i++)
        {
            var f = foods[i];
            if (!IsInstantHealPotion(in f)) continue;
            if (explicitPct)
            {
                if (curHp <= pctLine) { pickedIndex = i; return true; }
                continue;
            }
            if (f.Heal > missing + P.EatWasteAllowed) continue;
            if (curHp <= AICombatDecide.PotionLine(f.Heal, maxHp, P)) { pickedIndex = i; return true; }
        }
        return false;
    }

    // Updates arena-exit latch and evaluates whether an explicit boss retreat suppression can be released.
    public static bool UpdateAndCheckExplicitRetreatReleased(
        ref bool leftArena,
        float markedAt,
        float now,
        float distToBossOrArena,
        float resetRadius,
        bool isRetreatGoal,
        bool bossDeadOrGone,
        bool recoveredForRetry)
    {
        if (bossDeadOrGone) return true;
        float safeExitDist = Math.Max(1f, resetRadius) + ExplicitRetreatExitMarginTiles;
        if (IsFinite(distToBossOrArena) && distToBossOrArena >= safeExitDist)
            leftArena = true;
        return leftArena && (now - markedAt >= ExplicitRetreatMinHoldSeconds) && !isRetreatGoal && recoveredForRetry;
    }

    // Selects the safest recent pre-entry tile along the continuous walk trail before entering a boss arena.
    public static bool PickBossEntryTile(
        IReadOnlyList<BossWalkSample> recentChronological,
        float now,
        int arenaX,
        int arenaY,
        float safeRadius,
        float resetRadius,
        bool fallbackValid,
        int fallbackX,
        int fallbackY,
        out int entryX,
        out int entryY)
    {
        entryX = 0;
        entryY = 0;
        bool hasSafe = false;
        int safeX = 0, safeY = 0;
        bool hasFar = false;
        int farX = 0, farY = 0;
        float bestFarDist = -1f;

        if (recentChronological != null && recentChronological.Count > 0)
        {
            bool hasPrev = false;
            int prevX = 0, prevY = 0;
            for (int i = recentChronological.Count - 1; i >= 0; i--)
            {
                var s = recentChronological[i];
                if (now - s.At > BossEntryTrailMaxAgeSeconds || s.At > now + 1f) break;
                if (hasPrev && Dist(s.X, s.Y, prevX, prevY) > BossEntryTrailMaxStepGapTiles) break;
                hasPrev = true;
                prevX = s.X;
                prevY = s.Y;

                float d = Dist(s.X, s.Y, arenaX, arenaY);
                if (d >= resetRadius + 1.0f)
                {
                    entryX = s.X;
                    entryY = s.Y;
                    return true;
                }
                if (!hasSafe && d >= safeRadius)
                {
                    hasSafe = true;
                    safeX = s.X;
                    safeY = s.Y;
                }
                if (d > bestFarDist)
                {
                    hasFar = true;
                    bestFarDist = d;
                    farX = s.X;
                    farY = s.Y;
                }
            }
        }

        if (hasSafe) { entryX = safeX; entryY = safeY; return true; }
        if (hasFar) { entryX = farX; entryY = farY; return true; }
        if (fallbackValid) { entryX = fallbackX; entryY = fallbackY; return true; }
        return false;
    }

    public static bool ShouldGiveUp(bool hasEmergencyRecovery, float hpFrac, int consecutiveDowns)
        => (!hasEmergencyRecovery && hpFrac <= GiveUpHpFrac + 1e-4f) || consecutiveDowns >= GiveUpDowns;

    public static bool ShouldClearBossRetreatDisengageEarly(
        float meX, float meY, float now,
        float escapedAt, float disengageUntil,
        float escapeX, float escapeY,
        bool hasArena, float arenaX, float arenaY, float arenaResetRadius,
        bool anyChaserActive)
    {
        if (now >= disengageUntil || anyChaserActive) return false;
        if (escapedAt >= 0f && now - escapedAt < BossRetreatDisengageMinEarlyClearSeconds) return false;
        if (hasArena)
        {
            float ar = Math.Max(0f, arenaResetRadius) + BossRetreatDisengageArenaPad;
            float adx = meX - arenaX, ady = meY - arenaY;
            return adx * adx + ady * ady > ar * ar;
        }
        float edx = meX - escapeX, edy = meY - escapeY;
        return edx * edx + edy * edy > BossRetreatDisengageEscapeRadius * BossRetreatDisengageEscapeRadius;
    }

    public static bool IsInBossRetreatDisengageZone(float meX, float meY, float now,
        float disengageUntil, float escapeX, float escapeY, bool hasArena, float arenaX, float arenaY, float arenaResetR)
    {
        if (now >= disengageUntil) return false;
        return Dist(meX, meY, escapeX, escapeY) <= BossRetreatDisengageEscapeRadius
            || (hasArena && arenaResetR > 0f && Dist(meX, meY, arenaX, arenaY) <= arenaResetR + BossRetreatDisengageArenaPad);
    }

    public static float CriticalGiveUpHpFrac(in BossFrameIn f, CombatScriptParams P)
    {
        var cp = P ?? CombatScriptParams.Default;
        if (cp.Retreat.HpPct <= 0) return 0f;
        float threshold = cp.Retreat.HpFracThreshold;
        float baseFloor = Math.Min(threshold, PotionCooldownCriticalHpFrac);
        float hitFloor = f.EstimatedOneHitFrac > 0f && IsFinite(f.EstimatedOneHitFrac)
            ? Math.Min(threshold, f.EstimatedOneHitFrac * PotionCooldownBurstSafetyMult) : 0f;
        return Math.Max(baseFloor, hitFloor);
    }

    private static bool WaitingOnPotion(in BossFrameIn f, CombatScriptParams cp)
        => cp.Retreat.HpPct > 0 && !cp.Retreat.PotionOff && f.HpFrac <= cp.Retreat.HpFracThreshold + 1e-4f
            && f.PotionCooldownLeft > 0f && f.HasStageableInstantPotionForCooldown;

    public static bool ShouldEvadeForPotionCooldown(in BossFrameIn f, CombatScriptParams P, float holdElapsed, bool evadeImpossible)
    {
        var cp = P ?? CombatScriptParams.Default;
        return WaitingOnPotion(in f, cp) && f.HasPotionCount && f.InstantPotionsLeft > 0
            && f.HpFrac > CriticalGiveUpHpFrac(in f, cp) + 1e-4f
            && !evadeImpossible && holdElapsed < PotionCooldownHoldStuckMaxSeconds;
    }

    public static bool CanHoldForPotionCooldown(in BossFrameIn f, CombatScriptParams P, float holdElapsed, bool evadeImpossible)
        => !f.HasEmergencyRecovery && f.PotionCooldownLeft > PotionCooldownBlockSeconds
            && ShouldEvadeForPotionCooldown(in f, P, holdElapsed, evadeImpossible);

    public static bool ShouldGiveUp(in BossFrameIn f, CombatScriptParams P, out string why)
        => ShouldGiveUp(in f, P, 0f, false, out why);

    public static bool ShouldGiveUp(in BossFrameIn f, CombatScriptParams P, float holdElapsed, bool evadeImpossible, out string why)
    {
        why = "";
        var cp = P ?? CombatScriptParams.Default;
        if (f.ConsecutiveDowns >= GiveUpDowns)
        {
            why = "연속 2회 쓰러짐";
            return true;
        }
        if (cp.Retreat.AllyDown >= 1 && f.DownedAllies >= cp.Retreat.AllyDown)
        {
            why = "아군 쓰러짐 기준 도달 — 함께 철수";
            return true;
        }
        if (cp.Retreat.MinPotions >= 1 && f.HasPotionCount && !f.InPotionSettle && f.InstantPotionsLeft < cp.Retreat.MinPotions)
        {
            why = "즉시 치유 물약 부족 — 선제 철수";
            return true;
        }
        if (WaitingOnPotion(in f, cp))
        {
            if (evadeImpossible) why = "치유 물약 쿨다운 중·회피 불가";
            else if (holdElapsed >= PotionCooldownHoldStuckMaxSeconds) why = "치유 물약 쿨다운 대기 시간 초과";
            else if (f.HpFrac <= CriticalGiveUpHpFrac(in f, cp) + 1e-4f) why = "치유 물약 쿨다운 중·체력 부족";
            if (why.Length != 0) return true;
            if (CanHoldForPotionCooldown(in f, cp, holdElapsed, evadeImpossible)) return false;
        }
        if (cp.Retreat.HpPct > 0 && !f.HasEmergencyRecovery && f.HpFrac <= cp.Retreat.HpFracThreshold + 1e-4f)
        {
            if (f.HasPotionCount && f.InstantPotionsLeft <= 0)
                why = "즉시 치유 물약 소진·체력 부족";
            else if (cp.Retreat.PotionOff)
                why = "치유 물약 미사용 설정·체력 부족";
            else if (f.PotionCooldownLeft > PotionCooldownBlockSeconds)
                why = "치유 물약 쿨다운 중·체력 부족";
            else if (f.EmergencyBlock == BossEmergencyBlockKind.HotbarFull)
                why = "체력 후퇴 기준 도달(물약 사용 불가·핫바 공간 부족)";
            else if (f.EmergencyBlock == BossEmergencyBlockKind.EatRetryCooling)
                why = "체력 후퇴 기준 도달(물약 복용 재시도 대기)";
            else
                why = "체력 후퇴 기준 도달";
            return true;
        }
        return false;
    }

    // Returns true when a boss body circle intercepts the player-to-target segment strictly between them.
    public static bool IsBlockedByBossBody(float meX, float meY, float targetX, float targetY, float bossX, float bossY, float bodyRadius)
    {
        if (bodyRadius <= 0.1f) return false;
        float dx = targetX - meX, dy = targetY - meY;
        float lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-4f) return false;
        float len = (float)Math.Sqrt(lenSq);
        float ux = dx / len, uy = dy / len;
        float vx = bossX - meX, vy = bossY - meY;
        float along = vx * ux + vy * uy;
        if (along <= 0.1f || along >= len - 0.1f) return false;
        float perp = Math.Abs(vx * uy - vy * ux);
        return perp <= bodyRadius;
    }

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

    // Computes the proactive boss-engagement radius capped by actual ranged/melee reach and arena SafeRadius.
    public static float ComputeProactiveEnterRadius(in BossSpec spec, float actualShootMax)
    {
        float effRanged = actualShootMax > 0f ? Math.Min(spec.RangedMax, actualShootMax) : spec.RangedMax;
        float weaponEdge = Math.Max(effRanged, spec.MeleeMax) + 1.0f;
        float arenaCap = spec.SafeRadius + 0.5f;
        return Math.Min(arenaCap, Math.Max(weaponEdge, spec.BodyRadius + 4.0f));
    }

    // Detects wall-blocked or outside-arena approach stalls and classifies the stall cause for clean vs flee exit.
    public static bool CheckStall(
        float now,
        float curArenaDist,
        float safeRadius,
        bool allWaysBlocked,
        bool hpProgress,
        bool invulnOrHeal,
        bool lineBlocked,
        bool pauseTimers,
        BossMemory m,
        out BossStallKind kind,
        out string why)
    {
        kind = BossStallKind.None;
        why = "";
        if (m == null) return false;

        float dt = (m.LastStallTickAt >= 0f && now > m.LastStallTickAt) ? (now - m.LastStallTickAt) : 0f;
        m.LastStallTickAt = now;

        if (allWaysBlocked)
        {
            if (m.BlockedSince < 0f) m.BlockedSince = now;
            else if (now - m.BlockedSince >= StallBlockedSeconds)
            {
                kind = BossStallKind.AllWaysBlocked;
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
            if (m.OutsideSince < 0f || curArenaDist < m.BestOutsideDist - 1.5f)
            {
                m.OutsideSince = now;
                m.OutsideElapsed = 0f;
                m.BestOutsideDist = curArenaDist;
            }
            else
            {
                if (!pauseTimers) m.OutsideElapsed += dt;
                if (m.OutsideElapsed >= StallOutsideSeconds)
                {
                    kind = BossStallKind.OutsideApproach;
                    why = "보스방 밖 접근 정체";
                    return true;
                }
            }
        }
        else
        {
            m.OutsideSince = -1f;
            m.OutsideElapsed = 0f;
            m.BestOutsideDist = float.MaxValue;
        }

        if (!invulnOrHeal && !hpProgress && (lineBlocked || allWaysBlocked))
        {
            if (m.NoProgressSince < 0f)
            {
                m.NoProgressSince = now;
                m.NoProgressElapsed = 0f;
            }
            else
            {
                if (!pauseTimers) m.NoProgressElapsed += dt;
                if (m.NoProgressElapsed >= StallNoProgressSeconds)
                {
                    kind = BossStallKind.InsideNoProgress;
                    why = "벽 막힘 무진척 정체";
                    return true;
                }
            }
        }
        else
        {
            m.NoProgressSince = -1f;
            m.NoProgressElapsed = 0f;
        }

        return false;
    }

    public static void RecordWeaponFlip(BossMemory m, float now)
    {
        if (m == null) return;
        m.WeaponFlipTimes[m.WeaponFlipHead] = now;
        m.WeaponFlipHead = (m.WeaponFlipHead + 1) % m.WeaponFlipTimes.Length;
    }

    public static int CountRecentWeaponFlips(BossMemory m, float now, float windowSec = ModeFlapWindowSeconds)
    {
        if (m == null) return 0;
        int n = 0;
        for (int i = 0; i < m.WeaponFlipTimes.Length; i++)
        {
            float t = m.WeaponFlipTimes[i];
            if (t >= 0f && now - t >= 0f && now - t <= windowSec) n++;
        }
        return n;
    }

    public static void RecordDmgEvade(BossMemory m, float now)
    {
        if (m == null) return;
        m.DmgEvadeTimes[m.DmgEvadeHead] = now;
        m.DmgEvadeHead = (m.DmgEvadeHead + 1) % m.DmgEvadeTimes.Length;
    }

    public static int CountRecentDmgEvades(BossMemory m, float now, float windowSec = ModeFlapWindowSeconds)
    {
        if (m == null) return 0;
        int n = 0;
        for (int i = 0; i < m.DmgEvadeTimes.Length; i++)
        {
            float t = m.DmgEvadeTimes[i];
            if (t >= 0f && now - t >= 0f && now - t <= windowSec) n++;
        }
        return n;
    }

    // Allows at most one remote request/block stall-timer pause cycle per continuous no-attack streak; never pauses for fallbacks.
    public static bool ShouldPauseStallTimers(BossMemory m, bool hasPendingRemote, int pendingAskId, float now)
    {
        if (m == null) return false;
        bool hasRemoteBlock = m.ActiveTactic.IsActive(now) && m.ActiveTactic.FromBridge;
        int curAskId = hasPendingRemote ? pendingAskId : (hasRemoteBlock ? m.ActiveTactic.AskId : 0);
        if (curAskId <= 0) return false;
        if (m.StallPauseAttackAt != m.LastOwnAttackAt)
        {
            m.StallPauseAttackAt = m.LastOwnAttackAt;
            m.StallPauseAskId = curAskId;
            return true;
        }
        return m.StallPauseAskId == curAskId;
    }

    // True when outside both the proactive arena-entry radius and effective reach (eligible for outer_stall / GlobalApproach).
    public static bool IsOutsideProactiveRange(
        bool arenaBound,
        float curArenaDist,
        float safeRadius,
        float enterRadius,
        float goalDist,
        float weaponRange)
    {
        float refDist = arenaBound ? curArenaDist : goalDist;
        if (enterRadius > 0f && refDist <= enterRadius) return false;
        return (arenaBound && curArenaDist > safeRadius + 1f)
            || (weaponRange > 0f && goalDist > weaponRange + 1.5f);
    }

    // Updates personal no-attack / distance-closure tracking used solely for boss tactic boundary triggers.
    public static void UpdateOwnAttackProgress(BossMemory m, float now, float dt, float goalDist, bool ownAttackStarted, bool pauseNoAttack = false)
    {
        if (m == null) return;
        if (m.FightStartedAt < 0f) m.FightStartedAt = now;
        if (ownAttackStarted)
        {
            m.LastOwnAttackAt = now;
            m.OwnNoAttackElapsed = 0f;
            if (IsFinite(goalDist)) m.OwnBestGoalDist = goalDist;
            return;
        }
        if (pauseNoAttack)
        {
            if (IsFinite(goalDist)) m.OwnBestGoalDist = goalDist;
            return;
        }
        if (IsFinite(goalDist) && goalDist < m.OwnBestGoalDist - 1.0f)
        {
            m.OwnBestGoalDist = goalDist;
            m.OwnNoAttackElapsed = 0f;
            return;
        }
        if (dt > 0f) m.OwnNoAttackElapsed += dt;
    }

    // Evaluates boundary/stall trigger conditions for the boss tactic arbiter (0 triggers during normal combat).
    public static BossTacticTrigger EvaluateTacticTrigger(
        BossMemory m,
        float now,
        float curArenaDist,
        float safeRadius,
        float goalDist,
        float weaponRange,
        float enterRadius = 0f,
        bool arenaBound = true)
    {
        if (m == null) return BossTacticTrigger.None;
        bool outer = IsOutsideProactiveRange(arenaBound, curArenaDist, safeRadius, enterRadius, goalDist, weaponRange);
        if (outer && m.OwnNoAttackElapsed >= OuterStallTriggerSeconds)
            return BossTacticTrigger.OuterStall;
        if (!outer && m.OwnNoAttackElapsed >= CombatStallTriggerSeconds)
            return BossTacticTrigger.CombatStall;
        float noAttackRef = m.LastOwnAttackAt >= 0f ? m.LastOwnAttackAt : m.FightStartedAt;
        if (noAttackRef >= 0f && now - noAttackRef >= ModeFlapWindowSeconds)
        {
            if (CountRecentWeaponFlips(m, now) >= ModeFlapWeaponFlipThreshold
                || CountRecentDmgEvades(m, now) >= ModeFlapDmgEvadeThreshold)
                return BossTacticTrigger.ModeFlap;
        }
        return BossTacticTrigger.None;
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

    public static int CountBossHazardsAt(float px, float py, BossHazard[] hazards, int count)
    {
        if (hazards == null || count <= 0) return 0;
        int n = Math.Min(count, hazards.Length);
        int hits = 0;
        for (int i = 0; i < n; i++)
            if (!hazards[i].IsNonBossTell && PointInHazard(px, py, hazards[i])) hits++;
        return hits;
    }

    public static int CountAddHazardsAt(float px, float py, BossHazard[] hazards, int count)
    {
        if (hazards == null || count <= 0) return 0;
        int n = Math.Min(count, hazards.Length);
        int hits = 0;
        for (int i = 0; i < n; i++)
            if (hazards[i].IsNonBossTell && PointInHazard(px, py, hazards[i])) hits++;
        return hits;
    }

    private struct GroundLineReader : AICombatFire.IFireCellReader
    {
        public CombatGround Ground;
        public FireCell Read(int x, int y) => Ground.IsLineShut(x, y) ? FireCell.Wall : FireCell.Clear;
    }

    static bool GroundLineShut(CombatGround g, float ax, float ay, float bx, float by)
    {
        if (g == null || !g.Built) return false;
        var reader = new GroundLineReader { Ground = g };
        int sx = AICombatFire.CellOf(ax), sy = AICombatFire.CellOf(ay);
        int tx = AICombatFire.CellOf(bx), ty = AICombatFire.CellOf(by);
        return AICombatFire.LineShut(ax, ay, bx, by, sx, sy, tx, ty, ref reader, out _, out _, out _);
    }

    // Single-pass zero-allocation 15x15 weighted Dijkstra over integer tile coordinates (tx, ty).
    public static BossPathSummary ComputeWeightedBossPath(
        in BossFrameIn f, CombatGround g, BossMemory m, int hazCount,
        BossPathGoal goalKind, float targetX, float targetY, float goalDist,
        bool skipDamageFloor)
    {
        var summary = default(BossPathSummary);
        if (g == null || !g.Built || m == null || goalKind == BossPathGoal.None) return summary;
        if (!IsFinite(f.MeX, f.MeY) || !IsFinite(targetX, targetY)) return summary;

        const int side = BossMemory.DjkSide;
        const int mid = side / 2;
        int half = Math.Min(g.Half, mid);
        int sx = CombatGround.TileOf(f.MeX);
        int sy = CombatGround.TileOf(f.MeY);

        int targetTx = CombatGround.TileOf(targetX);
        int targetTy = CombatGround.TileOf(targetY);
        summary.GoalInGrid = Math.Abs(targetTx - g.Cx) <= g.Half && Math.Abs(targetTy - g.Cy) <= g.Half;

        int stamp = ++m.DjkStampGen;
        if (stamp <= 0 || stamp >= int.MaxValue - 2)
        {
            Array.Clear(m.DjkStamp, 0, BossMemory.DjkCells);
            stamp = m.DjkStampGen = 1;
        }

        bool arenaBound = IsArenaBound(in f);
        float safeR = f.Spec.SafeRadius;
        float resetLimit = Math.Max(safeR, f.Spec.ResetRadius - 0.5f);
        bool exitCooldown = f.ActiveBlock != BossTacticBlock.BreachFloor && f.Now < m.DamageFloorExitCooldownUntil;
        int dmgStepCost = exitCooldown ? CostDamageFloorCooldown : CostDamageFloor;
        int aimCellX = AICombatFire.CellOf(targetX), aimCellY = AICombatFire.CellOf(targetY);
        var lineReader = new GroundLineReader { Ground = g };
        float startTargetDist = Dist(sx, sy, targetX, targetY);
        float startArenaDist = arenaBound ? Dist(sx, sy, f.ArenaX, f.ArenaY) : 0f;
        bool outsideArena = arenaBound && startArenaDist > safeR + 0.05f;
        bool targetOutsideArena = arenaBound && Dist(targetX, targetY, f.ArenaX, f.ArenaY) > resetLimit;
        bool useArenaWp = goalKind == BossPathGoal.ArenaEntry && outsideArena;

        int sIdx = mid * side + mid;
        m.DjkStamp[sIdx] = stamp;
        m.DjkCost[sIdx] = 0;
        m.DjkDmg[sIdx] = 0;
        m.DjkSteps[sIdx] = 0;
        m.DjkFirstX[sIdx] = 0;
        m.DjkFirstY[sIdx] = 0;

        int heapSize = 1;
        m.DjkHeapCell[0] = sIdx;
        m.DjkHeapPos[sIdx] = 0;

        bool foundGoal = false;
        int bestCost = int.MaxValue;
        int bestDmg = int.MaxValue;
        int bestSteps = int.MaxValue;
        float bestTargetDistSq = float.MaxValue;
        sbyte bestFx = 0, bestFy = 0;

        bool foundWp = false;
        float bestWpScore = float.MaxValue;
        int wpCost = int.MaxValue;
        int wpDmg = int.MaxValue;
        int wpSteps = int.MaxValue;
        sbyte wpFx = 0, wpFy = 0;

        while (heapSize > 0)
        {
            int pIdx = m.DjkHeapCell[0];
            heapSize--;
            if (heapSize > 0)
            {
                int last = m.DjkHeapCell[heapSize];
                m.DjkHeapCell[0] = last;
                m.DjkHeapPos[last] = 0;
                DjkSiftDown(m, heapSize, 0);
            }
            m.DjkHeapPos[pIdx] = -1;

            int pCost = m.DjkCost[pIdx];
            if (foundGoal && pCost > bestCost) break;

            int ox = (pIdx % side) - mid;
            int oy = (pIdx / side) - mid;
            int px = sx + ox;
            int py = sy + oy;
            int pDmg = m.DjkDmg[pIdx];
            int pSteps = m.DjkSteps[pIdx];
            sbyte pFx = m.DjkFirstX[pIdx];
            sbyte pFy = m.DjkFirstY[pIdx];

            float dxT = px - targetX, dyT = py - targetY;
            float dTargetSq = dxT * dxT + dyT * dyT;
            float dTarget = (float)Math.Sqrt(dTargetSq);

            bool isGoal = false;
            if (goalKind == BossPathGoal.MeleeTarget)
            {
                if (dTarget <= goalDist + 0.05f
                    && (pSteps > 0 || CountBossHazardsAt(px, py, f.Hazards, hazCount) == 0))
                    isGoal = true;
            }
            else if (goalKind == BossPathGoal.RangedLos)
            {
                if (pSteps > 0 && dTarget <= goalDist + 0.05f && dTarget >= 0.8f
                    && (!arenaBound || Dist(px, py, f.ArenaX, f.ArenaY) <= safeR + 0.05f)
                    && !AICombatFire.LineShut(px, py, targetX, targetY, px, py, aimCellX, aimCellY, ref lineReader, out _, out _, out _))
                    isGoal = true;
            }
            else if (goalKind == BossPathGoal.ArenaEntry)
            {
                if (pSteps > 0
                    && (!arenaBound || Dist(px, py, f.ArenaX, f.ArenaY) <= safeR + 0.05f)
                    && (targetOutsideArena || goalDist <= 0f || dTarget <= goalDist + 0.05f))
                    isGoal = true;
            }

            if (isGoal)
            {
                bool betterGoal = !foundGoal
                    || pCost < bestCost
                    || (pCost == bestCost && (pDmg < bestDmg
                        || (pDmg == bestDmg && dTargetSq < bestTargetDistSq)));
                if (betterGoal)
                {
                    foundGoal = true;
                    bestCost = pCost;
                    bestDmg = pDmg;
                    bestSteps = pSteps;
                    bestTargetDistSq = dTargetSq;
                    bestFx = pFx;
                    bestFy = pFy;
                }
            }

            if (!foundGoal && pSteps > 0 && (goalKind == BossPathGoal.MeleeTarget || goalKind == BossPathGoal.ArenaEntry))
            {
                float wpDist = useArenaWp ? Dist(px, py, f.ArenaX, f.ArenaY) : dTarget;
                float wpStart = useArenaWp ? startArenaDist : startTargetDist;
                if (wpDist <= wpStart - 0.5f)
                {
                    float wpScore = pCost * 1.0f + wpDist * 1.4f;
                    bool betterWp = !foundWp
                        || wpScore < bestWpScore - 1e-4f
                        || (Math.Abs(wpScore - bestWpScore) <= 1e-4f && pDmg < wpDmg);
                    if (betterWp)
                    {
                        foundWp = true;
                        bestWpScore = wpScore;
                        wpCost = pCost;
                        wpDmg = pDmg;
                        wpSteps = pSteps;
                        wpFx = pFx;
                        wpFy = pFy;
                    }
                }
            }

            for (int d = 0; d < 8; d++)
            {
                int ddx = DjkDx[d];
                int ddy = DjkDy[d];
                int nx = px + ddx;
                int ny = py + ddy;
                int nox = nx - sx;
                int noy = ny - sy;
                if (nox < -half || nox > half || noy < -half || noy > half) continue;
                if (!DjkCellPassable(in f, g, hazCount, goalKind, arenaBound, resetLimit, skipDamageFloor, nx, ny)) continue;
                if (ddx != 0 && ddy != 0)
                {
                    if (!DjkCellPassable(in f, g, hazCount, goalKind, arenaBound, resetLimit, skipDamageFloor, px, ny)
                        || !DjkCellPassable(in f, g, hazCount, goalKind, arenaBound, resetLimit, skipDamageFloor, nx, py))
                        continue;
                }

                int stepCost;
                int stepDmg;
                if (g.IsDamageFloor(nx, ny))
                {
                    stepCost = dmgStepCost;
                    stepDmg = 1;
                }
                else if (g.IsSlow(nx, ny))
                {
                    stepCost = CostSlow;
                    stepDmg = 0;
                }
                else
                {
                    stepCost = CostDry;
                    stepDmg = 0;
                }
                if (CountAddHazardsAt(nx, ny, f.Hazards, hazCount) > 0)
                    stepCost += CostAddHazard;

                int nCost = pCost + stepCost;
                int nDmg = pDmg + stepDmg;
                int nSteps = pSteps + 1;
                int nIdx = (noy + mid) * side + (nox + mid);

                if (m.DjkStamp[nIdx] != stamp)
                {
                    m.DjkStamp[nIdx] = stamp;
                    m.DjkCost[nIdx] = nCost;
                    m.DjkDmg[nIdx] = nDmg;
                    m.DjkSteps[nIdx] = nSteps;
                    if (pSteps == 0)
                    {
                        m.DjkFirstX[nIdx] = (sbyte)ddx;
                        m.DjkFirstY[nIdx] = (sbyte)ddy;
                    }
                    else
                    {
                        m.DjkFirstX[nIdx] = pFx;
                        m.DjkFirstY[nIdx] = pFy;
                    }
                    m.DjkHeapCell[heapSize] = nIdx;
                    m.DjkHeapPos[nIdx] = heapSize;
                    DjkSiftUp(m, heapSize);
                    heapSize++;
                }
                else if (nCost < m.DjkCost[nIdx]
                    || (nCost == m.DjkCost[nIdx] && (nDmg < m.DjkDmg[nIdx]
                        || (nDmg == m.DjkDmg[nIdx] && nSteps < m.DjkSteps[nIdx]))))
                {
                    m.DjkCost[nIdx] = nCost;
                    m.DjkDmg[nIdx] = nDmg;
                    m.DjkSteps[nIdx] = nSteps;
                    if (pSteps == 0)
                    {
                        m.DjkFirstX[nIdx] = (sbyte)ddx;
                        m.DjkFirstY[nIdx] = (sbyte)ddy;
                    }
                    else
                    {
                        m.DjkFirstX[nIdx] = pFx;
                        m.DjkFirstY[nIdx] = pFy;
                    }
                    int pos = m.DjkHeapPos[nIdx];
                    if (pos >= 0 && pos < heapSize)
                        DjkSiftUp(m, pos);
                }
            }
        }

        if (foundGoal)
        {
            float fx = bestFx, fy = bestFy;
            if (bestFx != 0 || bestFy != 0) Norm(ref fx, ref fy);
            summary.Found = true;
            summary.BestCost = bestCost;
            summary.BestSteps = bestSteps;
            summary.MinDamageTiles = bestDmg;
            summary.FirstMoveX = fx;
            summary.FirstMoveY = fy;
            summary.NextStepDamage = (bestFx != 0 || bestFy != 0) && g.IsDamageFloor(sx + bestFx, sy + bestFy);
            return summary;
        }

        if (foundWp && (wpFx != 0 || wpFy != 0))
        {
            float fx = wpFx, fy = wpFy;
            Norm(ref fx, ref fy);
            summary.Found = true;
            summary.BestCost = wpCost;
            summary.BestSteps = wpSteps;
            summary.MinDamageTiles = wpDmg;
            summary.FirstMoveX = fx;
            summary.FirstMoveY = fy;
            summary.NextStepDamage = g.IsDamageFloor(sx + wpFx, sy + wpFy);
            return summary;
        }

        return summary;
    }

    static bool DjkCellPassable(
        in BossFrameIn f, CombatGround g, int hazCount, BossPathGoal goalKind,
        bool arenaBound, float resetLimit, bool skipDamageFloor, int tx, int ty)
    {
        if (Math.Abs(tx - g.Cx) > g.Half || Math.Abs(ty - g.Cy) > g.Half) return false;
        if (!g.IsOpen(tx, ty)) return false;
        if (skipDamageFloor && g.IsDamageFloor(tx, ty)) return false;
        if (arenaBound && goalKind != BossPathGoal.ArenaEntry && Dist(tx, ty, f.ArenaX, f.ArenaY) > resetLimit) return false;
        if (CountBossHazardsAt(tx, ty, f.Hazards, hazCount) > 0) return false;
        return true;
    }

    static bool DjkBetter(BossMemory m, int cellA, int cellB)
    {
        int ca = m.DjkCost[cellA], cb = m.DjkCost[cellB];
        if (ca != cb) return ca < cb;
        int da = m.DjkDmg[cellA], db = m.DjkDmg[cellB];
        if (da != db) return da < db;
        return m.DjkSteps[cellA] < m.DjkSteps[cellB];
    }

    static void DjkSiftUp(BossMemory m, int pos)
    {
        int cell = m.DjkHeapCell[pos];
        while (pos > 0)
        {
            int parent = (pos - 1) >> 1;
            int pCell = m.DjkHeapCell[parent];
            if (!DjkBetter(m, cell, pCell)) break;
            m.DjkHeapCell[pos] = pCell;
            m.DjkHeapPos[pCell] = pos;
            pos = parent;
        }
        m.DjkHeapCell[pos] = cell;
        m.DjkHeapPos[cell] = pos;
    }

    static void DjkSiftDown(BossMemory m, int heapSize, int pos)
    {
        int cell = m.DjkHeapCell[pos];
        int half = heapSize >> 1;
        while (pos < half)
        {
            int left = (pos << 1) + 1;
            int right = left + 1;
            int best = left;
            if (right < heapSize && DjkBetter(m, m.DjkHeapCell[right], m.DjkHeapCell[left]))
                best = right;
            int bCell = m.DjkHeapCell[best];
            if (!DjkBetter(m, bCell, cell)) break;
            m.DjkHeapCell[pos] = bCell;
            m.DjkHeapPos[bCell] = pos;
            pos = best;
        }
        m.DjkHeapCell[pos] = cell;
        m.DjkHeapPos[cell] = pos;
    }

    static int CountDamageFloorRay(CombatGround g, float meX, float meY, float wx, float wy, float s1, float s2, float s3, int w1, int w2, int w3)
    {
        if (g == null || !g.Built || g.DamageFloorCount == 0) return 0;
        int sum = 0;
        if (w1 > 0 && g.IsDamageFloorAt(meX + wx * s1, meY + wy * s1)) sum += w1;
        if (w2 > 0 && g.IsDamageFloorAt(meX + wx * s2, meY + wy * s2)) sum += w2;
        if (w3 > 0 && g.IsDamageFloorAt(meX + wx * s3, meY + wy * s3)) sum += w3;
        return sum;
    }

    // Evaluates near-step and exit-cooldown margin damage floor exposure shared by PickOrbitDir and PickTowardPoint.
    static void EvaluateStepDamageFloor(
        CombatGround g, float meX, float meY, float wx, float wy,
        float px, float py, float s1, float s2, bool inDmgExitCooldown,
        out int nearDirect, out int dmgFloorDirect, out int dmgFloor)
    {
        nearDirect = 0; dmgFloorDirect = 0; dmgFloor = 0;
        if (g == null || !g.Built || g.DamageFloorCount == 0) return;

        if (g.IsDamageFloorAt(meX + wx * 0.2f, meY + wy * 0.2f)) nearDirect++;
        if (g.IsDamageFloorAt(meX + wx * 0.35f, meY + wy * 0.35f)) nearDirect++;
        if (g.IsDamageFloorAt(meX + wx * 0.55f, meY + wy * 0.55f)) nearDirect++;
        if (s1 > 0f && g.IsDamageFloorAt(meX + wx * s1, meY + wy * s1)) nearDirect++;
        dmgFloorDirect = nearDirect;
        if (s2 > 0f && g.IsDamageFloorAt(meX + wx * s2, meY + wy * s2)) dmgFloorDirect++;
        if (g.IsDamageFloorAt(px, py)) dmgFloorDirect++;

        dmgFloor = dmgFloorDirect;
        if (inDmgExitCooldown)
        {
            if (g.IsDamageFloorAt(meX + wx * 1.0f, meY + wy * 1.0f)) dmgFloor++;
            if (g.IsDamageFloorAt(px + wx * 0.5f, py + wy * 0.5f)) dmgFloor++;
            if (g.IsDamageFloorAt(px - wy * 0.5f, py + wx * 0.5f)) dmgFloor++;
            if (g.IsDamageFloorAt(px + wy * 0.5f, py - wx * 0.5f)) dmgFloor++;
        }
    }

    public static bool HasDamageFloorClearance(CombatGround g, float x, float y, float margin)
        => AIHazardStep.HasDamageFloorClearance(g, x, y, margin);

    private static bool LeavesCurrentTile(in BossFrameIn f, float x, float y)
        => CombatGround.TileOf(x) != CombatGround.TileOf(f.MeX) || CombatGround.TileOf(y) != CombatGround.TileOf(f.MeY);

    // A sample still on our tile (e.g. next to a wall) is not an escape.
    private static bool IsDryExitDirection(in BossFrameIn f, CombatGround g, float wx, float wy, float run, float maxStep = 2f)
    {
        if (run < 0.75f) return false;
        float step = Math.Min(run, maxStep);
        float px = f.MeX + wx * step, py = f.MeY + wy * step;
        if (!LeavesCurrentTile(in f, px, py)) return false;
        EvaluateStepDamageFloor(g, f.MeX, f.MeY, wx, wy, px, py,
            Math.Min(0.75f, step), Math.Min(1.5f, step), false, out _, out int direct, out _);
        if (direct != 0) return false;
        for (float s = 0.25f; s < step; s += 0.25f)
            if (g.IsDamageFloorAt(f.MeX + wx * s, f.MeY + wy * s)) return false;
        return true;
    }

    private static bool HasDryExtendDirection(in BossFrameIn f, CombatGround g, BossMemory m)
    {
        for (int i = 0; i < 16; i++)
        {
            float wx = Cos16[i], wy = Sin16[i];
            float run = m != null ? m.WayRun[i] : g.FreeRun(f.MeX, f.MeY, wx, wy, 4f);
            if (IsDryExitDirection(in f, g, wx, wy, run, maxStep: 1.0f)) return true;
        }
        return false;
    }

    static bool HasCleanDamageFloorEscape(in BossFrameIn f, CombatGround g, BossMemory m, bool arenaBound)
    {
        if (g == null || !g.Built) return false;
        float safeR = f.Spec.SafeRadius;
        float resetLimit = Math.Max(safeR, f.Spec.ResetRadius - 0.5f);
        float curArenaDist = arenaBound ? Dist(f.MeX, f.MeY, f.ArenaX, f.ArenaY) : 0f;
        bool outside = arenaBound && curArenaDist > resetLimit;
        for (int i = 0; i < 16; i++)
        {
            float wx = Cos16[i];
            float wy = Sin16[i];
            float run = m != null ? m.WayRun[i] : g.FreeRun(f.MeX, f.MeY, wx, wy, 4.0f);
            if (run < 0.75f) continue;
            for (int k = 0; k < 5; k++)
            {
                float s = k == 0 ? 0.75f : k == 1 ? 1.5f : k == 2 ? 3.0f : k == 3 ? 4.0f : run;
                if (s > run + 1e-4f) continue;
                float sx = f.MeX + wx * s, sy = f.MeY + wy * s;
                if (!outside && arenaBound)
                {
                    float nd = Dist(sx, sy, f.ArenaX, f.ArenaY);
                    if (nd > resetLimit && nd > curArenaDist - 0.05f) continue;
                }
                int tx = CombatGround.TileOf(sx), ty = CombatGround.TileOf(sy);
                if (g.IsOpen(tx, ty) && !g.IsDamageFloor(tx, ty)) return true;
            }
        }
        return false;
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

    // Tracks melee-engagement burst damage in 16 x 0.25s buckets (4.0s window) and triggers a 10s ranged safety fallback.
    public static bool RecordMeleeDamageAndCheckFallback(BossMemory m, float now, float frameDamageFrac, int frameHitCount)
    {
        if (m == null || !IsFinite(now)) return false;
        int curTick = (int)Math.Floor(now / BurstBucketSeconds);
        bool meleeTracked = now <= m.LastMeleeDamageTrackUntil;
        if (meleeTracked && frameDamageFrac > 0f && IsFinite(frameDamageFrac))
        {
            int idx = ((curTick % BurstBucketCount) + BurstBucketCount) % BurstBucketCount;
            if (m.BurstBucketTick[idx] != curTick)
            {
                m.BurstBucketTick[idx] = curTick;
                m.BurstBucketFrac[idx] = 0f;
                m.BurstBucketHits[idx] = 0;
            }
            m.BurstBucketFrac[idx] += frameDamageFrac;
            m.BurstBucketHits[idx] += frameHitCount > 0 ? frameHitCount : 1;
        }
        float sumFrac = 0f;
        int sumHits = 0;
        for (int i = 0; i < BurstBucketCount; i++)
        {
            int t = m.BurstBucketTick[i];
            if (t != int.MinValue && curTick - t >= 0 && curTick - t < BurstBucketCount)
            {
                sumFrac += m.BurstBucketFrac[i];
                sumHits += m.BurstBucketHits[i];
            }
        }
        if (sumFrac >= MeleeBurstHpFracThreshold || (sumHits >= MeleeBurstRepeatHits && sumFrac >= MeleeBurstRepeatHpFrac))
        {
            m.MeleeFallbackUntil = Math.Max(m.MeleeFallbackUntil, now + MeleeFallbackCooldownSeconds);
            for (int i = 0; i < BurstBucketCount; i++)
            {
                m.BurstBucketTick[i] = int.MinValue;
                m.BurstBucketFrac[i] = 0f;
                m.BurstBucketHits[i] = 0;
            }
        }
        return now < m.MeleeFallbackUntil;
    }

    // Returns true when direct melee approach hits damage floors and no clean open strike spot exists around the target.
    public static bool IsMeleeApproachBlockedByDamageFloor(in BossFrameIn f, CombatGround g, float targetX, float targetY, float strikeDist)
    {
        if (g == null || !g.Built || g.DamageFloorCount == 0) return false;
        if (!IsFinite(f.MeX, f.MeY) || !IsFinite(targetX, targetY) || !IsFinite(strikeDist)) return false;

        float dx = targetX - f.MeX, dy = targetY - f.MeY;
        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
        float ringR = Math.Max(0.8f, strikeDist * 0.85f);
        float approachDist = Math.Max(0f, dist - ringR);

        float endX, endY;
        if (dist > 1e-4f && approachDist > 1e-4f)
        {
            float inv = 1f / dist;
            endX = f.MeX + dx * inv * approachDist;
            endY = f.MeY + dy * inv * approachDist;
        }
        else
        {
            endX = f.MeX;
            endY = f.MeY;
        }

        bool s1 = g.IsDamageFloorAt(f.MeX + (endX - f.MeX) * 0.33f, f.MeY + (endY - f.MeY) * 0.33f);
        bool s2 = g.IsDamageFloorAt(f.MeX + (endX - f.MeX) * 0.66f, f.MeY + (endY - f.MeY) * 0.66f);
        bool s3 = g.IsDamageFloorAt(endX, endY);
        int hits = (s1 ? 1 : 0) + (s2 ? 1 : 0) + (s3 ? 1 : 0);
        if (!s3 && hits < 2) return false;

        int inBoundsSamples = 0;
        for (int i = 0; i < 16; i += 2)
        {
            float sx = targetX + Cos16[i] * ringR;
            float sy = targetY + Sin16[i] * ringR;
            int tx = CombatGround.TileOf(sx), ty = CombatGround.TileOf(sy);
            if (Math.Abs(tx - g.Cx) <= g.Half && Math.Abs(ty - g.Cy) <= g.Half)
            {
                inBoundsSamples++;
                if (g.IsOpen(tx, ty) && !g.IsDamageFloor(tx, ty))
                    return false;
            }
        }
        if (inBoundsSamples == 0) return false;
        return true;
    }

    // Shared melee decision helper for priority targets (used by Step and summon-destroy checks).
    public static bool ShouldUseMeleeForPriority(
        in BossFrameIn f,
        CombatGround g,
        BossMemory m,
        int hazCount,
        float prioX,
        float prioY,
        float prioDist,
        float meleeReach,
        bool wantMeleePrimary,
        bool forceRangedPrio,
        bool meleeFallbackActive,
        float shootMax,
        out BossPathSummary prioPath,
        bool safeMeleeWindow = true,
        bool skipDamageFloor = false)
        => ShouldUseMeleeForPriorityCore(
            in f, g, m, hazCount, prioX, prioY, prioDist, meleeReach,
            wantMeleePrimary, forceRangedPrio, meleeFallbackActive, shootMax,
            safeMeleeWindow, skipDamageFloor, out prioPath, out _);

    static bool ShouldUseMeleeForPriorityCore(
        in BossFrameIn f,
        CombatGround g,
        BossMemory m,
        int hazCount,
        float prioX,
        float prioY,
        float prioDist,
        float meleeReach,
        bool wantMeleePrimary,
        bool forceRangedPrio,
        bool meleeFallbackActive,
        float shootMax,
        bool safeMeleeWindow,
        bool skipDamageFloor,
        out BossPathSummary prioPath,
        out bool pathComputed)
    {
        prioPath = default;
        pathComputed = false;
        if (!f.HasMelee || forceRangedPrio || meleeFallbackActive) return false;
        if (!f.HasRanged) return true;
        if (f.ActiveBlock == BossTacticBlock.RangedLock) return false;
        if (!safeMeleeWindow) return false;

        bool currentlyMelee = m != null && m.HasLastWeaponMode && !m.LastWeaponRanged;
        float closeLimit = currentlyMelee ? PriorityMeleeExitDist : PriorityMeleeEnterDist;
        bool breachFloor = f.ActiveBlock == BossTacticBlock.BreachFloor;
        bool wantClose = wantMeleePrimary || f.ActiveBlock == BossTacticBlock.MeleePath;
        if (!wantClose || prioDist > closeLimit) return false;

        if (prioDist <= shootMax && g != null && g.Built)
        {
            if (m != null)
            {
                prioPath = ComputeWeightedBossPath(in f, g, m, hazCount, BossPathGoal.MeleeTarget, prioX, prioY, meleeReach, skipDamageFloor: skipDamageFloor);
                pathComputed = true;
                if (!prioPath.Found || (!breachFloor && prioPath.MinDamageTiles >= 2))
                    return false;
            }
            else if (!breachFloor && IsMeleeApproachBlockedByDamageFloor(in f, g, prioX, prioY, meleeReach))
            {
                return false;
            }
        }
        return true;
    }

    private static bool DryExitCooldown(in BossFrameIn f, BossMemory m, bool inDamageFloor)
        => !inDamageFloor && m != null && f.ActiveBlock != BossTacticBlock.BreachFloor
            && (m.LastTickInDamageFloor || f.Now < m.DamageFloorExitCooldownUntil);

    private static bool HoldWeaponOnDryExit(in BossFrameIn f, BossMemory m, bool dryExitCooldown, bool meleeFallbackActive)
        => dryExitCooldown && f.ActiveBlock != BossTacticBlock.RangedLock && m != null
            && m.HasLastWeaponMode && !meleeFallbackActive && f.HasMelee && f.HasRanged;

    // Resolves actual priority-target weapon mode including melee fallback, melee window, and weapon hysteresis.
    public static bool ResolvePriorityWeaponRanged(
        in BossFrameIn f,
        CombatGround g,
        BossMemory m,
        int hazCount,
        float prioX,
        float prioY,
        float prioDist,
        float meleeReach,
        bool wantMeleePrimary,
        bool forceRangedPrio,
        bool meleeFallbackActive,
        bool safeMeleeWindow,
        float shootMax,
        out BossPathSummary prioPath,
        out bool urgentPrio,
        bool skipDamageFloor = false)
        => ResolvePriorityWeaponRanged(
            in f, g, m, hazCount, prioX, prioY, prioDist, meleeReach,
            wantMeleePrimary, forceRangedPrio, meleeFallbackActive, safeMeleeWindow, shootMax,
            skipDamageFloor, out prioPath, out _, out urgentPrio);

    static bool ResolvePriorityWeaponRanged(
        in BossFrameIn f,
        CombatGround g,
        BossMemory m,
        int hazCount,
        float prioX,
        float prioY,
        float prioDist,
        float meleeReach,
        bool wantMeleePrimary,
        bool forceRangedPrio,
        bool meleeFallbackActive,
        bool safeMeleeWindow,
        float shootMax,
        bool skipDamageFloor,
        out BossPathSummary prioPath,
        out bool prioPathComputed,
        out bool urgentPrio)
    {
        bool dryExitCooldown = DryExitCooldown(in f, m, g != null && g.IsDamageFloorAt(f.MeX, f.MeY));
        if (!forceRangedPrio && safeMeleeWindow && HoldWeaponOnDryExit(in f, m, dryExitCooldown, meleeFallbackActive))
        {
            prioPath = default;
            prioPathComputed = false;
            urgentPrio = false;
            return m.LastWeaponRanged;
        }
        skipDamageFloor |= dryExitCooldown || f.ActiveBlock == BossTacticBlock.RangedLock;
        bool preferMeleePrio = ShouldUseMeleeForPriorityCore(
            in f, g, m, hazCount, prioX, prioY, prioDist, meleeReach,
            wantMeleePrimary, forceRangedPrio, meleeFallbackActive, shootMax,
            safeMeleeWindow, skipDamageFloor, out prioPath, out prioPathComputed);
        bool desiredRangedPrio = f.HasRanged ? !preferMeleePrio : false;
        urgentPrio = !f.HasRanged || !f.HasMelee || forceRangedPrio || meleeFallbackActive || (!safeMeleeWindow && f.HasRanged);
        return ApplyWeaponHysteresis(m, f.Now, desiredRangedPrio, urgentPrio, meleeSafeNow: safeMeleeWindow && !forceRangedPrio && !meleeFallbackActive);
    }

    // Remaining destructible seconds for LarvaHiveEggHatchStateCD (states 0..6 only; state >= 7 switches collider layer 512).
    public static float ComputeLarvaEggRemainingSeconds(int internalState, float timerRemaining, float stateTransitionDuration)
    {
        if (internalState < 0 || internalState >= 7) return -1f;
        float t = IsFinite(timerRemaining) ? Math.Max(0f, timerRemaining) : 0f;
        float tr = IsFinite(stateTransitionDuration) ? Math.Max(0f, stateTransitionDuration) : 0f;
        switch (internalState)
        {
            case 0: return 3f * tr + 6f;
            case 1: return t + 2f * tr + 6f;
            case 2: return t + 2f * tr + 4f;
            case 3: return t + tr + 4f;
            case 4: return t + tr + 2f;
            case 5: return t + 2f;
            case 6: return t;
            default: return -1f;
        }
    }

    // True for unhatched active cocoons (excludes hatched/empty shells with state >= 2 or amount == 100).
    public static bool IsActiveCocoonSummon(int internalState, int objectDataAmount)
        => internalState >= 0 && internalState < 2 && objectDataAmount != 100;

    // True for enemies carrying active impact or state-based self-destruct components.
    public static bool IsActiveExploder(bool hasExplodeOnImpact, bool hasExplodeState, int explodeInternalState)
        => hasExplodeOnImpact || (hasExplodeState && explodeInternalState < 2);

    // Stage-2 personal DPS gate: checks whether this AI's actual weapon and conservative team factor can break the summon in time.
    public static bool CanDestroySummonBeforeHatch(
        BossPriorityKind kind,
        int hp,
        float remainingSec,
        float actualWeaponDps,
        int arenaAllyCount,
        float distToMe,
        bool willUseMelee,
        float shootMax,
        float meleeReach)
    {
        if (hp <= 0 || actualWeaponDps <= 0f || !IsFinite(actualWeaponDps) || !IsFinite(distToMe)) return false;
        float teamMult = Math.Min(SummonTeamDpsCapMult, 1f + SummonTeamAllyFactor * Math.Max(0, arenaAllyCount - 1));
        float ttk = hp / (actualWeaponDps * teamMult);
        float reach = willUseMelee ? meleeReach : Math.Max(1f, shootMax);
        float travel = Math.Max(0f, (distToMe - reach) / SummonWalkSpeedEstimate);
        if (kind == BossPriorityKind.SummonEgg)
            return IsFinite(remainingSec) && remainingSec > 0.3f && (ttk + travel) <= remainingSec * SummonHatchTimeSafetyFrac;
        if (kind == BossPriorityKind.SummonCocoon)
        {
            if (remainingSec >= 0f && IsFinite(remainingSec))
                return (ttk + travel) <= remainingSec * SummonHatchTimeSafetyFrac;
            return (ttk + travel) <= CocoonQuickKillMaxSeconds;
        }
        return false;
    }

    // Stage-1 party-deterministic summon ordering (position-free: damaged/low HP% -> remaining time -> boss dist -> EntityIndex).
    public static int CompareSummonFocusOrder(in BossPriorityTarget a, in BossPriorityTarget b)
    {
        bool aDmg = a.MaxHp > 0 && a.Hp < a.MaxHp;
        bool bDmg = b.MaxHp > 0 && b.Hp < b.MaxHp;
        if (aDmg != bDmg) return aDmg ? -1 : 1;
        if (aDmg)
        {
            float aFrac = (float)a.Hp / a.MaxHp;
            float bFrac = (float)b.Hp / b.MaxHp;
            if (Math.Abs(aFrac - bFrac) > 1e-4f) return aFrac < bFrac ? -1 : 1;
        }

        bool aTimed = a.RemainingHatchSec >= 0f;
        bool bTimed = b.RemainingHatchSec >= 0f;
        if (aTimed != bTimed) return aTimed ? -1 : 1;
        if (aTimed && Math.Abs(a.RemainingHatchSec - b.RemainingHatchSec) > 0.1f)
            return a.RemainingHatchSec < b.RemainingHatchSec ? -1 : 1;

        if (Math.Abs(a.DistToBoss - b.DistToBoss) > 0.5f)
            return a.DistToBoss < b.DistToBoss ? -1 : 1;

        return a.EntityIndex.CompareTo(b.EntityIndex);
    }

    static int PriorityTier(in BossPriorityTarget t)
    {
        BossPriorityKind kind = t.Kind != BossPriorityKind.None
            ? t.Kind
            : (t.IsHealingOrb ? BossPriorityKind.HealingOrb : BossPriorityKind.None);
        switch (kind)
        {
            case BossPriorityKind.HealingOrb: return 1;
            case BossPriorityKind.Exploder: return 2;
            case BossPriorityKind.SummonEgg:
            case BossPriorityKind.SummonCocoon: return 3;
            case BossPriorityKind.Add: return 4;
            default: return 99;
        }
    }

    // Compares two priority candidates across the 4-tier boss arena hierarchy.
    public static int ComparePriorityCandidate(in BossPriorityTarget a, in BossPriorityTarget b)
    {
        int ta = PriorityTier(in a);
        int tb = PriorityTier(in b);
        if (ta != tb) return ta < tb ? -1 : 1;
        if (ta == 3) return CompareSummonFocusOrder(in a, in b);
        if (ta == 4 && a.TargetsMeOrContact != b.TargetsMeOrContact)
            return a.TargetsMeOrContact ? -1 : 1;
        if (Math.Abs(a.Dist - b.Dist) > 1e-3f)
            return a.Dist < b.Dist ? -1 : 1;
        return a.EntityIndex.CompareTo(b.EntityIndex);
    }

    // True when entityIndex is currently inside one of the 4 temporary priority skip slots.
    public static bool IsPrioritySkipped(BossMemory m, int entityIndex, float now)
    {
        if (m == null || entityIndex < 0 || !IsFinite(now)) return false;
        for (int i = 0; i < PrioritySkipSlots; i++)
        {
            if (m.SkipPriorityIds[i] == entityIndex && now < m.SkipPriorityUntil[i])
                return true;
        }
        return false;
    }

    // Stores a temporary priority skip in an existing, empty, or earliest-expiring slot (0-byte allocation).
    public static void AddPrioritySkip(BossMemory m, int entityIndex, float until)
    {
        if (m == null || entityIndex < 0 || !IsFinite(until)) return;
        int pick = -1;
        float minUntil = float.MaxValue;
        for (int i = 0; i < PrioritySkipSlots; i++)
        {
            if (m.SkipPriorityIds[i] == entityIndex)
            {
                if (until > m.SkipPriorityUntil[i]) m.SkipPriorityUntil[i] = until;
                return;
            }
            if (m.SkipPriorityIds[i] < 0)
            {
                if (pick < 0 || m.SkipPriorityIds[pick] >= 0) pick = i;
            }
            else if (pick < 0 || (m.SkipPriorityIds[pick] >= 0 && m.SkipPriorityUntil[i] < minUntil))
            {
                minUntil = m.SkipPriorityUntil[i];
                pick = i;
            }
        }
        if (pick < 0) pick = 0;
        m.SkipPriorityIds[pick] = entityIndex;
        m.SkipPriorityUntil[pick] = until;
    }

    // Resets active priority stall tracking when not executing an AttackPriority action.
    public static void ClearPriorityStall(BossMemory m)
    {
        if (m == null) return;
        m.PrioStallEntityIndex = -1;
        m.PrioStallStartAt = -99f;
        m.PrioStallBestDist = float.MaxValue;
    }

    // Tracks unattackable priority target stalls using actual attack execution and adds a 4s skip after PriorityStallSeconds without progress.
    public static bool UpdatePriorityStall(BossMemory m, int prioEntityIndex, float prioDist, bool actualAttack, float now)
    {
        if (m == null || prioEntityIndex < 0 || !IsFinite(now) || !IsFinite(prioDist)) return false;
        if (actualAttack)
        {
            ClearPriorityStall(m);
            return false;
        }
        if (m.PrioStallEntityIndex != prioEntityIndex)
        {
            m.PrioStallEntityIndex = prioEntityIndex;
            m.PrioStallStartAt = now;
            m.PrioStallBestDist = prioDist;
            return false;
        }
        if (prioDist < m.PrioStallBestDist - PriorityStallProgressEps)
        {
            m.PrioStallBestDist = prioDist;
            m.PrioStallStartAt = now;
            return false;
        }
        if (now - m.PrioStallStartAt >= PriorityStallSeconds)
        {
            AddPrioritySkip(m, prioEntityIndex, now + PrioritySkipSeconds);
            ClearPriorityStall(m);
            return true;
        }
        return false;
    }

    static bool ApplyWeaponHysteresis(BossMemory m, float now, bool desiredRanged, bool urgent, bool meleeSafeNow)
    {
        if (m == null || !m.HasLastWeaponMode) return desiredRanged;
        if (desiredRanged == m.LastWeaponRanged) return desiredRanged;
        if (urgent) return desiredRanged;
        if (!meleeSafeNow) return true;
        float dt = now - m.LastWeaponSwitchAt;
        if (dt >= 0f && dt < WeaponModeHysteresisSeconds)
            return m.LastWeaponRanged;
        return desiredRanged;
    }

    static void NoteWeaponMode(BossMemory m, float now, bool useRanged, bool meleeEngaging, bool wasUrgent)
    {
        if (m == null) return;
        bool changed = m.HasLastWeaponMode && m.LastWeaponRanged != useRanged;
        if (!m.HasLastWeaponMode || changed)
        {
            m.HasLastWeaponMode = true;
            m.LastWeaponRanged = useRanged;
            m.LastWeaponSwitchAt = now;
            if (changed && !wasUrgent)
                RecordWeaponFlip(m, now);
        }
        if (meleeEngaging)
            m.LastMeleeDamageTrackUntil = now + MeleeDamageTrackGraceSeconds;
    }

    // Evaluates one frame of arena-bound boss combat with zero heap allocations.
    public static BossStepOut Step(in BossFrameIn f, CombatGround g, BossMemory m, CombatScriptParams P)
    {
        if (P == null) P = CombatScriptParams.Default;
        var o = new BossStepOut { Why = "" };

        if (!IsFinite(f.MeX, f.MeY) || !IsFinite(f.BossX, f.BossY))
            return o;

        if (m != null)
        {
            if (m.FightStartedAt < 0f) m.FightStartedAt = f.Now;
            m.LastPathSummary = default;
        }

        bool meleeFallbackActive = RecordMeleeDamageAndCheckFallback(m, f.Now, f.FrameDamageFrac, f.FrameHitCount);
        float shootMax = f.ShootMax > 0f ? f.ShootMax : P.ShootMaxTiles;

        bool wantMeleePrimary;
        if (!f.HasMelee) wantMeleePrimary = false;
        else if (!f.HasRanged) wantMeleePrimary = true;
        else if (f.Spec.HasMultiSegments) wantMeleePrimary = false;
        else if (f.MeleeEffDps <= 0f || f.RangedEffDps <= 0f) wantMeleePrimary = false;
        else wantMeleePrimary = !meleeFallbackActive && f.MeleeEffDps >= f.RangedEffDps * MeleeOverRangedDpsRatio;

        bool holdRangedMode = (m != null && m.HasLastWeaponMode) ? m.LastWeaponRanged : !wantMeleePrimary;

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

        bool groundBuilt = g != null && g.Built;
        bool inDamageFloor = groundBuilt && g.DamageFloorCount > 0 && g.IsDamageFloorAt(f.MeX, f.MeY);
        bool requireDry = f.ActiveBlock == BossTacticBlock.RangedLock && groundBuilt && g.DamageFloorCount > 0 && !inDamageFloor;
        bool anyWayOpen = !groundBuilt, dryWayOpen = !requireDry;
        for (int i = 0; i < 16; i++)
        {
            float wx = Cos16[i], wy = Sin16[i];
            float run = groundBuilt ? g.FreeRun(f.MeX, f.MeY, wx, wy, 4f) : 4f;
            if (m != null) m.WayRun[i] = run;
            if (run < 0.75f) continue;
            anyWayOpen = true;
            if (!dryWayOpen && IsDryExitDirection(in f, g, wx, wy, run)) dryWayOpen = true;
        }
        o.AllWaysBlocked = !anyWayOpen;
        bool evadeImpossible = !anyWayOpen || !dryWayOpen;
        float holdElapsed = m != null && m.PotionCdHoldSince >= 0f ? Math.Max(0f, f.Now - m.PotionCdHoldSince) : 0f;
        if (ShouldGiveUp(in f, P, holdElapsed, evadeImpossible, out string giveUpWhy))
        {
            if (m != null)
            {
                m.LastTickSoftDmgEvade = false;
                m.LastTickInDamageFloor = false;
                m.SoftDmgEvadeExitSince = -1f;
                m.PotionCdHoldSince = -1f;
            }
            float ax = f.MeX - f.BossX, ay = f.MeY - f.BossY;
            if (!Norm(ref ax, ref ay)) { ax = f.MeX - f.ArenaX; ay = f.MeY - f.ArenaY; if (!Norm(ref ax, ref ay)) { ax = 1f; ay = 0f; } }
            o.Action = BossAction.Retreat;
            o.MoveX = ax; o.MoveY = ay;
            o.FaceX = faceAimX; o.FaceY = faceAimY;
            o.Why = giveUpWhy;
            return o;
        }

        bool potionCdHold = ShouldEvadeForPotionCooldown(in f, P, holdElapsed, evadeImpossible);
        if (m != null)
        {
            if (!potionCdHold) m.PotionCdHoldSince = -1f;
            else if (m.PotionCdHoldSince < 0f) m.PotionCdHoldSince = f.Now;
        }
        o.IsPotionCooldownHold = potionCdHold;

        int hazCount = f.Hazards != null ? Math.Min(f.HazardCount, f.Hazards.Length) : 0;
        bool inBossHazard = CountBossHazardsAt(f.MeX, f.MeY, f.Hazards, hazCount) > 0;
        bool inAddHazard = !inBossHazard && CountAddHazardsAt(f.MeX, f.MeY, f.Hazards, hazCount) > 0;
        bool meleeWindupEvade = f.Spec.EvadesMeleeWindup && f.Spec.MeleeEvadeDist > 0f && f.BossMeleeWinding && bossDist <= f.Spec.MeleeEvadeDist;
        bool teleportEvade = f.Spec.DetectPositionJumpTeleport && f.Spec.TeleportEvadeDist > 0f && f.BossJustTeleported && bossDist < f.Spec.TeleportEvadeDist;
        bool hardHazard = inBossHazard || meleeWindupEvade || teleportEvade;
        bool needHeal = f.WantEatNow;
        bool invuln = f.PhaseInvulnerable;

        if (m != null)
        {
            if (m.LastTickInDamageFloor && !inDamageFloor)
            {
                m.DamageFloorExitCooldownUntil = Math.Max(m.DamageFloorExitCooldownUntil, f.Now + DamageFloorExitCooldownSeconds);
                m.DamageFloorTraverseUntil = -99f;
            }
            m.LastTickInDamageFloor = inDamageFloor;
            if (inDamageFloor)
            {
                if (m.DamageFloorStaySince < 0f) m.DamageFloorStaySince = f.Now;
            }
            else
            {
                m.DamageFloorStaySince = -1f;
            }
        }
        float stay = (inDamageFloor && m != null && m.DamageFloorStaySince >= 0f) ? (f.Now - m.DamageFloorStaySince) : 0f;
        bool breachFloorActive = f.ActiveBlock == BossTacticBlock.BreachFloor;
        float maxStay = breachFloorActive ? BreachFloorMaxStaySeconds : DamageFloorMaxStaySeconds;
        bool strictRangedLock = f.ActiveBlock == BossTacticBlock.RangedLock;
        bool traversingWet = m != null && f.Now <= m.DamageFloorTraverseUntil && !strictRangedLock && stay < maxStay;
        bool allowSoftStep = traversingWet || (breachFloorActive && stay < maxStay);
        bool extendExitGate = !requireDry ? anyWayOpen : HasDryExtendDirection(in f, g, m);
        bool extendExit = !inDamageFloor && extendExitGate && m != null && m.LastTickSoftDmgEvade && !allowSoftStep
            && !hardHazard && !inAddHazard && !HasDamageFloorClearance(g, f.MeX, f.MeY, DamageFloorExitClearance);
        if (m != null)
        {
            if (!extendExit) m.SoftDmgEvadeExitSince = -1f;
            else if (m.SoftDmgEvadeExitSince < 0f) m.SoftDmgEvadeExitSince = f.Now;
        }
        bool evadeDamageFloor = !allowSoftStep
            && (inDamageFloor || (extendExit && f.Now - m.SoftDmgEvadeExitSince < DamageFloorExitClearanceMaxSeconds))
            && HasCleanDamageFloorEscape(in f, g, m, arenaBound);

        if (hardHazard || inAddHazard || evadeDamageFloor)
        {
            bool softDamageFloorOnly = !hardHazard && !inAddHazard && evadeDamageFloor;
            if (m != null)
            {
                if (softDamageFloorOnly)
                {
                    m.DamageFloorExitCooldownUntil = Math.Max(m.DamageFloorExitCooldownUntil, f.Now + DamageFloorExitCooldownSeconds);
                    if (!m.LastTickSoftDmgEvade)
                        RecordDmgEvade(m, f.Now);
                }
                m.LastTickSoftDmgEvade = softDamageFloorOnly;
            }
            PickEvadeDir(f, g, m, hazCount, bossDist, inBossHazard || inAddHazard || evadeDamageFloor, meleeWindupEvade, teleportEvade, arenaBound, softDamageFloorOnly, out float mx, out float my);
            o.Action = BossAction.EvadeHazard;
            o.IsHardHazardEvade = hardHazard;
            o.MoveX = mx; o.MoveY = my;
            o.FaceX = faceAimX; o.FaceY = faceAimY;
            o.UseRanged = holdRangedMode;
            o.Why = (inBossHazard || inAddHazard) ? "위험 구역 이탈" : meleeWindupEvade ? "보스 근접 측면 회피" : teleportEvade ? "텔레포트 직후 이탈" : "피해 바닥 회피";
            RememberMove(m, mx, my);
            if (m != null && !m.HasLastWeaponMode)
                NoteWeaponMode(m, f.Now, holdRangedMode, meleeEngaging: false, wasUrgent: true);
            return o;
        }
        if (m != null) { m.LastTickSoftDmgEvade = false; m.SoftDmgEvadeExitSince = -1f; }

        o.AllowDamageFloorStep = traversingWet;
        bool steppedWet;
        if (needHeal || invuln || potionCdHold)
        {
            float wantMin = arenaBound
                ? Math.Min(f.Spec.SafeRadius * 0.85f, Math.Max(f.Spec.RangedMax, f.Spec.MeleeMax + 2.0f))
                : f.Spec.RangedMax;
            float wantMax = arenaBound
                ? Math.Max(wantMin, f.Spec.SafeRadius * 0.95f)
                : f.Spec.RangedMax + 4.0f;
            PickOrbitDir(f, g, m, hazCount, aimDist, wantMin, wantMax, aimX, aimY, true, arenaBound, traversingWet, out float mx, out float my, out steppedWet);
            ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
            o.Action = BossAction.EvadeAndHeal;
            o.MoveX = mx; o.MoveY = my;
            o.FaceX = faceAimX; o.FaceY = faceAimY;
            o.UseRanged = holdRangedMode;
            o.Why = invuln ? "페이즈 전환 무적 대기" : (needHeal ? "보스방 안 회복 회피" : "치유 물약 쿨다운 대기 회피");
            RememberMove(m, mx, my);
            if (m != null && !m.HasLastWeaponMode)
                NoteWeaponMode(m, f.Now, holdRangedMode, meleeEngaging: false, wasUrgent: true);
            return o;
        }

        bool safeMeleeWindow = f.HasMelee && IsMeleeWindow(in f, aimDist);
        bool dryExitCooldown = DryExitCooldown(in f, m, inDamageFloor);
        bool skipDmgStep = strictRangedLock || dryExitCooldown;

        if (f.HasPriority)
        {
            var pr = f.Priority;
            float toPrX = pr.X - f.MeX, toPrY = pr.Y - f.MeY;
            float facePrX = toPrX, facePrY = toPrY;
            if (!Norm(ref facePrX, ref facePrY)) { facePrX = faceAimX; facePrY = faceAimY; }

            BossPriorityKind effKind = pr.Kind != BossPriorityKind.None
                ? pr.Kind
                : (pr.IsHealingOrb ? BossPriorityKind.HealingOrb : BossPriorityKind.Add);
            bool forceRangedPrio = effKind == BossPriorityKind.HealingOrb || effKind == BossPriorityKind.Exploder;
            float meleeReach = P.SwingReach + (effKind == BossPriorityKind.HealingOrb ? 0.6f : 0.35f);
            bool safePrioMeleeWindow = f.HasMelee && IsMeleeWindowForPriority(in f, aimDist);
            bool useRangedPrio = ResolvePriorityWeaponRanged(
                in f, g, m, hazCount, pr.X, pr.Y, pr.Dist, meleeReach,
                wantMeleePrimary, forceRangedPrio, meleeFallbackActive, safePrioMeleeWindow, shootMax,
                skipDmgStep, out BossPathSummary prioPath, out bool prioPathComputed, out bool urgentPrio);

            o.Action = BossAction.AttackPriority;
            o.TargetPriority = true;
            o.FaceX = facePrX; o.FaceY = facePrY;
            o.Why = effKind == BossPriorityKind.HealingOrb ? "힐링 오브 요격"
                : effKind == BossPriorityKind.Exploder ? "자폭 쫄 원거리 요격"
                : effKind == BossPriorityKind.SummonEgg ? "소환 알 파괴"
                : effKind == BossPriorityKind.SummonCocoon ? "위험 고치 파괴"
                : "근접 소환 쫄 정리";

            if (useRangedPrio && f.HasRanged)
            {
                bool rangedOk = pr.LineOpen && pr.Dist <= shootMax;
                if (rangedOk)
                {
                    PickOrbitDir(f, g, m, hazCount, pr.Dist, f.Spec.RangedMin, Math.Min(f.Spec.RangedMax, shootMax), pr.X, pr.Y, false, arenaBound, traversingWet, out float mx, out float my, out steppedWet);
                    ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
                    o.MoveX = mx; o.MoveY = my;
                    o.UseRanged = true;
                    o.WantAttack = true;
                    o.PathSummary = prioPath;
                    RememberMove(m, mx, my);
                }
                else if (pr.Dist <= shootMax)
                {
                    float orbMax = Math.Min(f.Spec.RangedMax, shootMax);
                    float orbMin = Math.Min(f.Spec.RangedMin, Math.Max(0.8f, shootMax - 1f));
                    if (orbMin > orbMax) orbMin = orbMax;
                    PickOrbitDir(f, g, m, hazCount, pr.Dist, orbMin, orbMax, pr.X, pr.Y, false, arenaBound, traversingWet, out float mx, out float my, out steppedWet);
                    ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
                    o.MoveX = mx; o.MoveY = my;
                    o.UseRanged = true;
                    o.WantAttack = false;
                    o.PathSummary = prioPath;
                    RememberMove(m, mx, my);
                }
                else
                {
                    bool usedWeighted = false;
                    if (groundBuilt && m != null)
                    {
                        var prEntry = ComputeWeightedBossPath(in f, g, m, hazCount, BossPathGoal.ArenaEntry, pr.X, pr.Y, Math.Min(shootMax - 1f, f.Spec.RangedMax), skipDamageFloor: skipDmgStep);
                        o.PathSummary = prEntry;
                        if (prEntry.Found && (prEntry.FirstMoveX != 0f || prEntry.FirstMoveY != 0f))
                        {
                            o.MoveX = prEntry.FirstMoveX;
                            o.MoveY = prEntry.FirstMoveY;
                            o.IsLocalDetour = true;
                            if (!skipDmgStep && prEntry.NextStepDamage)
                            {
                                o.AllowDamageFloorStep = true;
                                m.DamageFloorTraverseUntil = f.Now + DamageFloorTraverseGraceSeconds;
                            }
                            usedWeighted = true;
                        }
                    }
                    if (!usedWeighted)
                    {
                        float mx, my;
                        if (strictRangedLock)
                            PickOrbitDir(f, g, m, hazCount, pr.Dist, f.Spec.RangedMin, Math.Min(f.Spec.RangedMax, shootMax), pr.X, pr.Y, false, arenaBound, traversingWet, out mx, out my, out steppedWet);
                        else
                            PickTowardPoint(f, g, m, hazCount, pr.X, pr.Y, Math.Min(shootMax - 1f, f.Spec.RangedMin), arenaBound, traversingWet, out mx, out my, out steppedWet);
                        ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
                        o.MoveX = mx; o.MoveY = my;
                    }
                    o.UseRanged = true;
                    o.WantAttack = false;
                    RememberMove(m, o.MoveX, o.MoveY);
                }
                if (breachFloorActive && (o.MoveX * o.MoveX + o.MoveY * o.MoveY > 1e-6f))
                    o.AllowDamageFloorStep = true;
                if (m != null) m.LastPathSummary = o.PathSummary;
                NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: false, wasUrgent: urgentPrio);
                return o;
            }

            if (f.HasMelee)
            {
                bool usedWeighted = false;
                if (groundBuilt && m != null)
                {
                    if (!prioPathComputed && pr.Dist > meleeReach * 0.8f)
                        prioPath = ComputeWeightedBossPath(in f, g, m, hazCount, BossPathGoal.MeleeTarget, pr.X, pr.Y, meleeReach, skipDamageFloor: skipDmgStep);
                    o.PathSummary = prioPath;
                    if (pr.Dist > meleeReach * 0.8f && prioPath.Found && (prioPath.FirstMoveX != 0f || prioPath.FirstMoveY != 0f))
                    {
                        o.MoveX = prioPath.FirstMoveX;
                        o.MoveY = prioPath.FirstMoveY;
                        if (!skipDmgStep && prioPath.NextStepDamage)
                        {
                            o.AllowDamageFloorStep = true;
                            m.DamageFloorTraverseUntil = f.Now + DamageFloorTraverseGraceSeconds;
                        }
                        usedWeighted = true;
                    }
                }
                if (!usedWeighted)
                {
                    float mx, my;
                    if (strictRangedLock)
                        PickOrbitDir(f, g, m, hazCount, pr.Dist, f.Spec.RangedMin, Math.Min(f.Spec.RangedMax, shootMax), pr.X, pr.Y, false, arenaBound, traversingWet, out mx, out my, out steppedWet);
                    else
                        PickTowardPoint(f, g, m, hazCount, pr.X, pr.Y, meleeReach * 0.8f, arenaBound, traversingWet, out mx, out my, out steppedWet);
                    ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
                    o.MoveX = mx; o.MoveY = my;
                }
                if (breachFloorActive && (o.MoveX * o.MoveX + o.MoveY * o.MoveY > 1e-6f))
                    o.AllowDamageFloorStep = true;
                o.UseRanged = false;
                o.WantAttack = pr.Dist <= meleeReach;
                RememberMove(m, o.MoveX, o.MoveY);
                if (m != null) m.LastPathSummary = o.PathSummary;
                NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: true, wasUrgent: urgentPrio);
                return o;
            }
        }

        bool multiSeg = f.Spec.HasMultiSegments;
        float strikeDist = multiSeg
            ? f.Spec.MeleeMax
            : f.Spec.BodyRadius + P.SwingReach + 0.35f;

        BossPathSummary meleePath = default;
        bool computedMeleePath = false;
        if (groundBuilt && m != null && f.HasMelee && safeMeleeWindow && (wantMeleePrimary || f.ActiveBlock == BossTacticBlock.MeleePath))
        {
            meleePath = ComputeWeightedBossPath(in f, g, m, hazCount, BossPathGoal.MeleeTarget, aimX, aimY, strikeDist, skipDamageFloor: skipDmgStep);
            computedMeleePath = true;
        }

        bool holdWeapon = HoldWeaponOnDryExit(in f, m, dryExitCooldown, meleeFallbackActive);
        bool meleeBlockedByFloor = false;
        if (!holdWeapon && aimDist <= shootMax && wantMeleePrimary && safeMeleeWindow
            && f.ActiveBlock != BossTacticBlock.MeleePath
            && f.ActiveBlock != BossTacticBlock.BreachFloor)
        {
            if (computedMeleePath)
                meleeBlockedByFloor = !meleePath.Found || meleePath.MinDamageTiles >= 2;
            else
                meleeBlockedByFloor = IsMeleeApproachBlockedByDamageFloor(in f, g, aimX, aimY, strikeDist);
        }

        bool desiredRanged;
        bool urgentSwitch;
        if (holdWeapon && safeMeleeWindow)
        {
            desiredRanged = m.LastWeaponRanged;
            urgentSwitch = false;
        }
        else if (!f.HasRanged)
        {
            desiredRanged = false;
            urgentSwitch = true;
        }
        else if (!f.HasMelee)
        {
            desiredRanged = true;
            urgentSwitch = true;
        }
        else if (f.ActiveBlock == BossTacticBlock.RangedLock)
        {
            desiredRanged = true;
            urgentSwitch = meleeFallbackActive || !safeMeleeWindow;
        }
        else if (f.ActiveBlock == BossTacticBlock.MeleePath && !multiSeg && !meleeFallbackActive)
        {
            if (safeMeleeWindow)
            {
                desiredRanged = false;
                urgentSwitch = false;
            }
            else
            {
                desiredRanged = true;
                urgentSwitch = true;
            }
        }
        else if (wantMeleePrimary)
        {
            if (!safeMeleeWindow)
            {
                desiredRanged = true;
                urgentSwitch = true;
            }
            else if (meleeBlockedByFloor)
            {
                desiredRanged = true;
                urgentSwitch = false;
            }
            else
            {
                desiredRanged = false;
                urgentSwitch = false;
            }
        }
        else
        {
            desiredRanged = true;
            urgentSwitch = meleeFallbackActive;
        }

        bool preferRanged = ApplyWeaponHysteresis(m, f.Now, desiredRanged, urgentSwitch, meleeSafeNow: safeMeleeWindow && !meleeFallbackActive);
        o.Action = BossAction.OrbitAttack;
        o.FaceX = faceAimX; o.FaceY = faceAimY;

        if (groundBuilt && m != null)
        {
            float prefMax = preferRanged ? Math.Min(f.Spec.RangedMax, shootMax) : f.Spec.MeleeMax;
            bool outsideBlocked = false;
            if (arenaBound && Dist(f.MeX, f.MeY, f.ArenaX, f.ArenaY) > f.Spec.SafeRadius)
            {
                float tax = f.ArenaX - f.MeX, tay = f.ArenaY - f.MeY;
                if (Norm(ref tax, ref tay) && g.FreeRun(f.MeX, f.MeY, tax, tay, 2.0f) < 1.25f)
                    outsideBlocked = true;
            }
            bool outOfShootRange = preferRanged && aimDist > shootMax;
            bool breachFloor = f.ActiveBlock == BossTacticBlock.BreachFloor;
            bool breachNeedsEntry = breachFloor && (outOfShootRange || (!preferRanged && safeMeleeWindow && aimDist > strikeDist));

            if (outsideBlocked || outOfShootRange || breachNeedsEntry)
            {
                BossPathGoal entryGoal = (!preferRanged && breachNeedsEntry) ? BossPathGoal.MeleeTarget : BossPathGoal.ArenaEntry;
                float entryDist = (!preferRanged && breachNeedsEntry) ? strikeDist : prefMax;
                BossPathSummary entryPath = (entryGoal == BossPathGoal.MeleeTarget && computedMeleePath)
                    ? meleePath
                    : ComputeWeightedBossPath(in f, g, m, hazCount, entryGoal, aimX, aimY, entryDist, skipDamageFloor: skipDmgStep);
                o.PathSummary = entryPath;
                m.LastPathSummary = entryPath;
                if (entryPath.Found && (entryPath.FirstMoveX != 0f || entryPath.FirstMoveY != 0f))
                {
                    o.MoveX = entryPath.FirstMoveX;
                    o.MoveY = entryPath.FirstMoveY;
                    o.IsLocalDetour = true;
                    if (!skipDmgStep && entryPath.NextStepDamage)
                    {
                        o.AllowDamageFloorStep = true;
                        m.DamageFloorTraverseUntil = f.Now + DamageFloorTraverseGraceSeconds;
                    }
                    o.UseRanged = preferRanged;
                    o.WantAttack = preferRanged
                        ? (aimLineOpen && aimDist <= shootMax && aimDist >= 0.8f)
                        : (safeMeleeWindow && aimDist <= strikeDist);
                    o.Why = breachNeedsEntry ? "피해 바닥 돌파 접근" : (outsideBlocked ? "아레나 입구 로컬 우회" : "사거리 안 가중치 접근");
                    RememberMove(m, o.MoveX, o.MoveY);
                    NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: !o.UseRanged && f.HasMelee, wasUrgent: urgentSwitch);
                    return o;
                }
            }

            bool needLosDetour = !aimLineOpen && (preferRanged || hasAim || GroundLineShut(g, f.MeX, f.MeY, aimX, aimY));
            if (needLosDetour)
            {
                var losPath = ComputeWeightedBossPath(in f, g, m, hazCount, BossPathGoal.RangedLos, aimX, aimY, shootMax, skipDamageFloor: skipDmgStep);
                o.PathSummary = losPath;
                m.LastPathSummary = losPath;
                if (losPath.Found && (losPath.FirstMoveX != 0f || losPath.FirstMoveY != 0f))
                {
                    o.MoveX = losPath.FirstMoveX;
                    o.MoveY = losPath.FirstMoveY;
                    o.IsLocalDetour = true;
                    if (!skipDmgStep && losPath.NextStepDamage)
                    {
                        o.AllowDamageFloorStep = true;
                        m.DamageFloorTraverseUntil = f.Now + DamageFloorTraverseGraceSeconds;
                    }
                    o.UseRanged = preferRanged;
                    o.WantAttack = false;
                    o.Why = "벽 우회 시선 확보";
                    RememberMove(m, o.MoveX, o.MoveY);
                    NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: !o.UseRanged && f.HasMelee, wasUrgent: urgentSwitch);
                    return o;
                }
            }
        }

        if (preferRanged && f.HasRanged)
        {
            float prefMax = Math.Min(f.Spec.RangedMax, shootMax);
            float prefMin = Math.Min(f.Spec.RangedMin, prefMax);
            PickOrbitDir(f, g, m, hazCount, aimDist, prefMin, prefMax, aimX, aimY, false, arenaBound, traversingWet, out float mx, out float my, out steppedWet);
            ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
            o.MoveX = mx; o.MoveY = my;
            o.UseRanged = true;
            o.WantAttack = aimLineOpen && aimDist <= shootMax && aimDist >= 0.8f;
            o.Why = o.WantAttack ? "원거리 원 돌기 사격" : "원거리 위치 잡기";
            if (computedMeleePath)
            {
                o.PathSummary = meleePath;
                if (m != null) m.LastPathSummary = meleePath;
            }
            RememberMove(m, mx, my);
            NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: false, wasUrgent: urgentSwitch);
            return o;
        }

        if (f.HasMelee)
        {
            if (safeMeleeWindow)
            {
                float stopDist = multiSeg
                    ? Math.Max(f.Spec.MeleeMin, GhormMeleeSegmentHazardRadius + 0.1f)
                    : Math.Max(0.8f, strikeDist - 0.3f);
                bool usedWeighted = false;
                bool useDirectMultiSeg = multiSeg
                    && !skipDmgStep
                    && (!groundBuilt || g.DamageFloorCount == 0 || !IsMeleeApproachBlockedByDamageFloor(in f, g, aimX, aimY, strikeDist));
                if (!useDirectMultiSeg && groundBuilt && m != null)
                {
                    if (!computedMeleePath && aimDist > stopDist)
                    {
                        meleePath = ComputeWeightedBossPath(in f, g, m, hazCount, BossPathGoal.MeleeTarget, aimX, aimY, strikeDist, skipDamageFloor: skipDmgStep);
                        computedMeleePath = true;
                    }
                    o.PathSummary = meleePath;
                    m.LastPathSummary = meleePath;
                    if (aimDist > stopDist && meleePath.Found && (meleePath.FirstMoveX != 0f || meleePath.FirstMoveY != 0f))
                    {
                        o.MoveX = meleePath.FirstMoveX;
                        o.MoveY = meleePath.FirstMoveY;
                        if (!skipDmgStep && meleePath.NextStepDamage)
                        {
                            o.AllowDamageFloorStep = true;
                            m.DamageFloorTraverseUntil = f.Now + DamageFloorTraverseGraceSeconds;
                        }
                        usedWeighted = true;
                    }
                }
                if (!usedWeighted)
                {
                    float mx, my;
                    if (strictRangedLock)
                        PickOrbitDir(f, g, m, hazCount, aimDist, f.Spec.RangedMin, Math.Min(f.Spec.RangedMax, shootMax), aimX, aimY, false, arenaBound, traversingWet, out mx, out my, out steppedWet);
                    else
                        PickTowardPoint(f, g, m, hazCount, aimX, aimY, stopDist, arenaBound, traversingWet, out mx, out my, out steppedWet);
                    ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
                    o.MoveX = mx; o.MoveY = my;
                }
                o.UseRanged = false;
                o.WantAttack = aimDist <= strikeDist;
                o.Why = o.WantAttack ? "근접 안전 구간 타격" : "근접 안전 구간 접근";
                RememberMove(m, o.MoveX, o.MoveY);
                NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: true, wasUrgent: urgentSwitch);
                return o;
            }

            PickOrbitDir(f, g, m, hazCount, aimDist, f.Spec.MeleeMin, f.Spec.MeleeMax, aimX, aimY, false, arenaBound, traversingWet, out float omx, out float omy, out steppedWet);
            ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
            o.MoveX = omx; o.MoveY = omy;
            o.UseRanged = false;
            o.WantAttack = false;
            o.Why = "근접 패턴 대기 원 돌기";
            RememberMove(m, omx, omy);
            NoteWeaponMode(m, f.Now, o.UseRanged, meleeEngaging: true, wasUrgent: urgentSwitch);
            return o;
        }

        PickOrbitDir(f, g, m, hazCount, aimDist, f.Spec.RangedMin, f.Spec.RangedMax, aimX, aimY, true, arenaBound, traversingWet, out float fmx, out float fmy, out steppedWet);
        ApplySteppedWetTraverse(ref o, m, f.Now, steppedWet, strictRangedLock, stay, maxStay);
        o.MoveX = fmx; o.MoveY = fmy;
        o.Why = "무기 없음 회피";
        RememberMove(m, fmx, fmy);
        return o;
    }

    public static bool IsMeleeWindow(in BossFrameIn f, float aimDist)
        => !(f.Spec.MortarBlocksMelee && f.BossMortarActive) && IsMeleeWindowForPriority(in f, aimDist);

    public static bool IsMeleeWindowForPriority(in BossFrameIn f, float aimDist)
    {
        if (f.PhaseInvulnerable)
            return false;
        if (f.Spec.HasJumpLandingBox
            && f.SlimePhase != BossSlimePhase.IdleAfterLanding
            && f.SlimePhase != BossSlimePhase.None)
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

    static void PickEvadeDir(in BossFrameIn f, CombatGround g, BossMemory m, int hazCount, float bossDist, bool inHazard, bool meleeWindupEvade, bool teleportEvade, bool arenaBound, bool softDamageFloorOnly, out float mx, out float my)
    {
        float safeR = f.Spec.SafeRadius;
        float resetLimit = Math.Max(safeR, f.Spec.ResetRadius - 0.5f);
        float curArenaDist = arenaBound ? Dist(f.MeX, f.MeY, f.ArenaX, f.ArenaY) : 0f;
        bool outsideInHazard = arenaBound && curArenaDist > resetLimit && inHazard;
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
                if (hz.IsNonBossTell) continue;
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

        bool dryExitOnly = softDamageFloorOnly && f.ActiveBlock == BossTacticBlock.RangedLock
            && g != null && g.Built && !g.IsDamageFloorAt(f.MeX, f.MeY);
        int bestIdx = -1;
        int bestArenaTier = int.MaxValue;
        int bestBossHaz = int.MaxValue;
        int bestDmgFloor = int.MaxValue;
        float bestScore = float.NegativeInfinity;

        for (int pass = 0; pass < 3 && bestIdx < 0; pass++)
        {
            for (int i = 0; i < 16; i++)
            {
                float wx = Cos16[i];
                float wy = Sin16[i];
                float run = m != null ? m.WayRun[i] : (g != null && g.Built ? g.FreeRun(f.MeX, f.MeY, wx, wy, 4.0f) : 4.0f);
                if (dryExitOnly && !IsDryExitDirection(in f, g, wx, wy, run, maxStep: 1.0f)) continue;
                if (pass == 0 && run < 1.0f) continue;
                if (pass == 1 && run < 0.25f) continue;

                float step = Math.Min(Math.Max(0.25f, run), 2.5f);
                float px = f.MeX + wx * step, py = f.MeY + wy * step;
                float nextArenaDist = arenaBound ? Dist(px, py, f.ArenaX, f.ArenaY) : 0f;
                float projArenaDist = arenaBound ? Math.Max(nextArenaDist, Dist(f.MeX + wx * 2.5f, f.MeY + wy * 2.5f, f.ArenaX, f.ArenaY)) : 0f;

                // Keep in-arena evasions strictly inside ResetRadius; only allow outward escape when already outside and standing in a hazard.
                if (!outsideInHazard && arenaBound && projArenaDist > resetLimit && projArenaDist > curArenaDist - 0.05f) continue;
                if (pass == 0 && !inHazard && g != null && g.Built && g.IsSlowAt(px, py) && !g.IsDamageFloorAt(px, py)) continue;

                float farStep = segLineEvade && run >= 3.95f
                    ? Math.Max(lineHalfW + 0.5f, 4.0f)
                    : (multiSeg ? Math.Min(4.0f, Math.Max(2.0f, run)) : Math.Min(3.5f, Math.Max(2.0f, run)));
                float clampedRun = Math.Max(0.25f, run);
                float sNear = Math.Min(1.0f, clampedRun);
                float sMid = Math.Min(2.0f, clampedRun);
                float sFar = Math.Min(farStep, clampedRun);
                int bNear = CountBossHazardsAt(f.MeX + wx * sNear, f.MeY + wy * sNear, f.Hazards, hazCount);
                int bMid = CountBossHazardsAt(f.MeX + wx * sMid, f.MeY + wy * sMid, f.Hazards, hazCount);
                int bFar = CountBossHazardsAt(f.MeX + wx * sFar, f.MeY + wy * sFar, f.Hazards, hazCount);
                int aNear = CountAddHazardsAt(f.MeX + wx * sNear, f.MeY + wy * sNear, f.Hazards, hazCount);
                int aMid = CountAddHazardsAt(f.MeX + wx * sMid, f.MeY + wy * sMid, f.Hazards, hazCount);
                int aFar = CountAddHazardsAt(f.MeX + wx * sFar, f.MeY + wy * sFar, f.Hazards, hazCount);

                int arenaTier = (!arenaBound || outsideInHazard || nextArenaDist <= safeR)
                    ? 0
                    : (nextArenaDist <= resetLimit ? 1 : 2);
                int bossHazWeighted = bNear * 8 + bMid * 14 + bFar * 24;
                int dmgFloorWeighted = CountDamageFloorRay(g, f.MeX, f.MeY, wx, wy, sNear, sMid, sFar, 4, 8, 14);

                float score = -bossHazWeighted;
                if (dmgFloorWeighted > 0) score -= dmgFloorWeighted;
                if (run >= 2.0f && bFar == 0 && bMid == 0) score += 20f;
                else if (run >= 1.0f && bFar == 0) score += 12f;

                score -= aNear * 8f + aMid * 14f + aFar * 24f;
                if (run >= 2.0f && aFar == 0 && aMid == 0) score += 20f;
                else if (run >= 1.0f && aFar == 0) score += 12f;

                if (g != null && g.Built && g.IsSlowAt(px, py)) score -= 8f;

                if (arenaBound)
                {
                    if (nextArenaDist > resetLimit)
                    {
                        if (outsideInHazard)
                        {
                            score -= 15f;
                        }
                        else
                        {
                            score -= 200f + (nextArenaDist - resetLimit) * 40f;
                            if (nextArenaDist > curArenaDist) score -= 80f;
                        }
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
                    if (softDamageFloorOnly && curArenaDist > safeR * 0.75f && hasToArena)
                    {
                        float inDot = wx * toArenaX + wy * toArenaY;
                        if (inDot < -0.1f) score -= 2.0f;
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
                        if (f.Hazards[h].IsNonBossTell || f.Hazards[h].Kind != BossHazardKind.Circle) continue;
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

                bool better = bestIdx < 0
                    || arenaTier < bestArenaTier
                    || (arenaTier == bestArenaTier && (bossHazWeighted < bestBossHaz
                        || (bossHazWeighted == bestBossHaz && (dmgFloorWeighted < bestDmgFloor
                            || (dmgFloorWeighted == bestDmgFloor && score > bestScore)))));
                if (better)
                {
                    bestArenaTier = arenaTier;
                    bestBossHaz = bossHazWeighted;
                    bestDmgFloor = dmgFloorWeighted;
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
        else if (dryExitOnly)
        {
            mx = 0f;
            my = 0f;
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

    static void ApplySteppedWetTraverse(ref BossStepOut o, BossMemory m, float now, bool steppedWet, bool strictRangedLock, float stay, float maxStay)
    {
        if (!steppedWet || strictRangedLock || stay >= maxStay) return;
        o.AllowDamageFloorStep = true;
        if (m != null)
            m.DamageFloorTraverseUntil = Math.Max(m.DamageFloorTraverseUntil, now + DamageFloorWetTraverseSeconds);
    }

    // Keep forward candidates ahead of a reversal to the departure tile, after arena and boss hazard checks.
    static void PreferTraverseDirection(BossMemory m, float wx, float wy, ref int nearDirect, ref float score)
    {
        if (!m.HasLastMove) return;
        float dot = wx * m.LastMoveX + wy * m.LastMoveY;
        if (dot < -1e-4f) nearDirect += 5;
        score += 8f * dot;
    }

    static void PickOrbitDir(in BossFrameIn f, CombatGround g, BossMemory m, int hazCount, float bossDist, float prefMin, float prefMax, float refX, float refY, bool keepMax, bool arenaBound, bool traversingWet, out float mx, out float my, out bool steppedWet)
    {
        steppedWet = false;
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
            bool flipWall = fwdRun < 1.2f && revRun > fwdRun + 1.0f;
            bool flipDmg = !flipWall && g.DamageFloorCount > 0
                && g.IsDamageFloorAt(f.MeX + tanX * 1.5f, f.MeY + tanY * 1.5f)
                && revRun >= 1.5f
                && !g.IsDamageFloorAt(f.MeX - tanX * 1.5f, f.MeY - tanY * 1.5f);
            if (flipWall || flipDmg)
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
        bool hasDmgFloor = g != null && g.Built && g.DamageFloorCount > 0;
        bool inDamageFloor = hasDmgFloor && g.IsDamageFloorAt(f.MeX, f.MeY);
        bool inDmgExitCooldown = m != null && f.ActiveBlock != BossTacticBlock.BreachFloor && f.Now < m.DamageFloorExitCooldownUntil;
        bool blockDryReentry = hasDmgFloor && !inDamageFloor && inDmgExitCooldown && !traversingWet;
        var wet = new DamageFloorFallback();

        int bestIdx = -1;
        int bestArenaTier = int.MaxValue;
        int bestBossHaz = int.MaxValue;
        int bestNearDirect = int.MaxValue;
        int bestDmgFloorDirect = int.MaxValue;
        int bestDmgFloor = int.MaxValue;
        float bestScore = float.NegativeInfinity;

        for (int pass = 0; pass < 2 && bestIdx < 0; pass++)
        {
            for (int i = 0; i < 16; i++)
            {
                float wx = Cos16[i];
                float wy = Sin16[i];
                float run = m != null ? m.WayRun[i] : (g != null && g.Built ? g.FreeRun(f.MeX, f.MeY, wx, wy, 4.0f) : 4.0f);
                if (pass == 0 && run < 0.75f) continue;
                if (pass == 1 && blockDryReentry && run < 0.25f) continue;

                float step = Math.Min(Math.Max(0.5f, run), 2.0f);
                float px = f.MeX + wx * step, py = f.MeY + wy * step;
                if (pass == 0 && g != null && g.Built && g.IsSlowAt(px, py) && !g.IsDamageFloorAt(px, py)) continue;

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

                int arenaTier = (!arenaBound || nextArenaDist <= safeR)
                    ? 0
                    : (nextArenaDist <= resetLimit ? 1 : 2);
                float s1 = Math.Min(0.75f, step);
                float s2 = Math.Min(1.5f, step);
                int bHaz = CountBossHazardsAt(f.MeX + wx * s1, f.MeY + wy * s1, f.Hazards, hazCount)
                    + CountBossHazardsAt(f.MeX + wx * s2, f.MeY + wy * s2, f.Hazards, hazCount)
                    + CountBossHazardsAt(px, py, f.Hazards, hazCount);
                if (bHaz > 0) score -= 50f * bHaz;
                int aHaz = CountAddHazardsAt(f.MeX + wx * s1, f.MeY + wy * s1, f.Hazards, hazCount)
                    + CountAddHazardsAt(f.MeX + wx * s2, f.MeY + wy * s2, f.Hazards, hazCount)
                    + CountAddHazardsAt(px, py, f.Hazards, hazCount);
                if (aHaz > 0) score -= 24f * aHaz;
                EvaluateStepDamageFloor(g, f.MeX, f.MeY, wx, wy, px, py, s1, s2, inDmgExitCooldown, out int nearDirect, out int dmgFloorDirect, out int dmgFloor);
                if (f.ActiveBlock == BossTacticBlock.RangedLock && (dmgFloorDirect > 0
                    || (hasDmgFloor && !inDamageFloor && !LeavesCurrentTile(in f, px, py)))) continue;
                float dmgMult = inDmgExitCooldown ? 2.0f : 1.0f;
                if (dmgFloor > 0) score -= 22f * dmgMult * dmgFloor;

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
                if (traversingWet) PreferTraverseDirection(m, wx, wy, ref nearDirect, ref score);
                else if (m != null && m.HasLastMove) score += 0.25f * (wx * m.LastMoveX + wy * m.LastMoveY);

                if (blockDryReentry && dmgFloorDirect > 0)
                {
                    if (bHaz == 0) wet.Consider(i, arenaTier, nearDirect, dmgFloorDirect, dmgFloor, score);
                    continue;
                }
                bool better = bestIdx < 0
                    || arenaTier < bestArenaTier
                    || (arenaTier == bestArenaTier && (bHaz < bestBossHaz
                        || (bHaz == bestBossHaz && (nearDirect < bestNearDirect
                            || (nearDirect == bestNearDirect && (dmgFloorDirect < bestDmgFloorDirect
                                || (dmgFloorDirect == bestDmgFloorDirect && (dmgFloor < bestDmgFloor
                                    || (dmgFloor == bestDmgFloor && score > bestScore)))))))));
                if (better)
                {
                    bestArenaTier = arenaTier;
                    bestBossHaz = bHaz;
                    bestNearDirect = nearDirect;
                    bestDmgFloorDirect = dmgFloorDirect;
                    bestDmgFloor = dmgFloor;
                    bestScore = score;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx < 0 && wet.Found)
        {
            bestIdx = wet.Index;
            steppedWet = wet.NearDirect > 0;
        }
        if (bestIdx >= 0)
        {
            mx = Cos16[bestIdx];
            my = Sin16[bestIdx];
        }
        else if (f.ActiveBlock == BossTacticBlock.RangedLock && hasDmgFloor)
        {
            mx = 0f;
            my = 0f;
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

    private struct DamageFloorFallback
    {
        public bool Found;
        public int Index;
        public int NearDirect;
        private int _tier, _direct, _total;
        private float _score;

        public void Consider(int index, int tier, int nearDirect, int direct, int total, float score)
        {
            if (Found && (tier > _tier || (tier == _tier && (nearDirect > NearDirect
                || (nearDirect == NearDirect && (direct > _direct
                    || (direct == _direct && (total > _total || (total == _total && score <= _score))))))))) return;
            NearDirect = nearDirect;
            Found = true;
            Index = index;
            _tier = tier;
            _direct = direct;
            _total = total;
            _score = score;
        }
    }

    static void PickTowardPoint(in BossFrameIn f, CombatGround g, BossMemory m, int hazCount, float targetX, float targetY, float stopDist, bool arenaBound, bool traversingWet, out float mx, out float my, out bool steppedWet)
    {
        steppedWet = false;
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

        bool hasDmgFloor = g != null && g.Built && g.DamageFloorCount > 0;
        bool inDamageFloor = hasDmgFloor && g.IsDamageFloorAt(f.MeX, f.MeY);
        bool inDmgExitCooldown = m != null && f.ActiveBlock != BossTacticBlock.BreachFloor && f.Now < m.DamageFloorExitCooldownUntil;
        bool blockDryReentry = hasDmgFloor && !inDamageFloor && inDmgExitCooldown && !traversingWet;
        var wet = new DamageFloorFallback();

        int bestIdx = -1;
        int bestArenaTier = int.MaxValue;
        int bestBossHaz = int.MaxValue;
        int bestNearDirect = int.MaxValue;
        int bestDmgFloorDirect = int.MaxValue;
        int bestDmgFloor = int.MaxValue;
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
                if (pass == 1 && blockDryReentry && run < 0.25f) continue;

                float step = Math.Min(Math.Max(0.25f, run), Math.Min(2.0f, remain));
                float px = f.MeX + wx * step, py = f.MeY + wy * step;
                if (pass == 0 && g != null && g.Built && g.IsSlowAt(px, py) && !g.IsDamageFloorAt(px, py)) continue;

                float nextArenaDist = arenaBound ? Dist(px, py, f.ArenaX, f.ArenaY) : 0f;
                if (arenaBound && pass == 0 && nextArenaDist > safeR && nextArenaDist > curArenaDist - 0.05f) continue;
                if (arenaBound && nextArenaDist > resetLimit && nextArenaDist > curArenaDist - 0.05f) continue;

                float score = (wx * toX + wy * toY) * 3.0f;
                if (arenaBound && nextArenaDist > safeR) score -= 100f + (nextArenaDist - safeR) * 15f;

                int arenaTier = (!arenaBound || nextArenaDist <= safeR)
                    ? 0
                    : (nextArenaDist <= resetLimit ? 1 : 2);
                float midStep = Math.Min(0.75f, step);
                int bHaz = CountBossHazardsAt(f.MeX + wx * midStep, f.MeY + wy * midStep, f.Hazards, hazCount)
                    + CountBossHazardsAt(px, py, f.Hazards, hazCount);
                if (bHaz > 0) score -= 50f * bHaz;
                int aHaz = CountAddHazardsAt(f.MeX + wx * midStep, f.MeY + wy * midStep, f.Hazards, hazCount)
                    + CountAddHazardsAt(px, py, f.Hazards, hazCount);
                if (aHaz > 0) score -= 24f * aHaz;
                float s2 = Math.Min(1.5f, step);
                EvaluateStepDamageFloor(g, f.MeX, f.MeY, wx, wy, px, py, midStep, s2, inDmgExitCooldown, out int nearDirect, out int dmgFloorDirect, out int dmgFloor);
                if (f.ActiveBlock == BossTacticBlock.RangedLock && (dmgFloorDirect > 0
                    || (hasDmgFloor && !inDamageFloor && !LeavesCurrentTile(in f, px, py)))) continue;
                float dmgMult = inDmgExitCooldown ? 2.0f : 1.0f;
                if (dmgFloor > 0) score -= 22f * dmgMult * dmgFloor;

                score += (Math.Min(run, 4.0f) / 4.0f) * 0.5f;
                if (traversingWet) PreferTraverseDirection(m, wx, wy, ref nearDirect, ref score);
                if (blockDryReentry && dmgFloorDirect > 0)
                {
                    if (bHaz == 0) wet.Consider(i, arenaTier, nearDirect, dmgFloorDirect, dmgFloor, score);
                    continue;
                }
                bool better = bestIdx < 0
                    || arenaTier < bestArenaTier
                    || (arenaTier == bestArenaTier && (bHaz < bestBossHaz
                        || (bHaz == bestBossHaz && (nearDirect < bestNearDirect
                            || (nearDirect == bestNearDirect && (dmgFloorDirect < bestDmgFloorDirect
                                || (dmgFloorDirect == bestDmgFloorDirect && (dmgFloor < bestDmgFloor
                                    || (dmgFloor == bestDmgFloor && score > bestScore)))))))));
                if (better)
                {
                    bestArenaTier = arenaTier;
                    bestBossHaz = bHaz;
                    bestNearDirect = nearDirect;
                    bestDmgFloorDirect = dmgFloorDirect;
                    bestDmgFloor = dmgFloor;
                    bestScore = score;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx < 0 && wet.Found)
        {
            bestIdx = wet.Index;
            steppedWet = wet.NearDirect > 0;
        }
        if (bestIdx >= 0)
        {
            mx = Cos16[bestIdx];
            my = Sin16[bestIdx];
        }
        else if (f.ActiveBlock == BossTacticBlock.RangedLock && hasDmgFloor)
        {
            mx = 0f;
            my = 0f;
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
    // the value of one pass-by way: clear of the body first, then the tiles gained aside, the free run, the way's own weight
    static float PassByScore(float run, float latGain, float needClear, float weight)
        => (latGain >= needClear ? 100f : 0f) + Math.Min(latGain, 6.0f) * 8f + Math.Min(run, 6.0f) * 2f + weight * 4f;
    const float PassByStepLook = 0.7f;      // the walk's own look ahead (CombatScriptParams.StepLook)
    const float PassByRoomLook = 7f;        // how far the other side's room is looked at (the walk map's half)
    const float PassBySwapGain = 1f;        // the other side is wider only by more than a tile
    const float PassByWayLook = 6.5f;       // how far aside a way is looked at: what the walk map shows from anywhere on my tile
    static bool PassByStepOk(CombatGround g, float x, float y, float dx, float dy)
        => g == null || !g.Built || g.StepOk(x, y, dx, dy, PassByStepLook, out _, out _, out _);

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
    // With a memory the side picked first is kept (PassByKeepSide); (0, 0) with true means stand. Without one every call picks anew.
    public static bool EvaluateNonTargetPassBy(
        float meX, float meY,
        float headX, float headY, float dirX, float dirY, bool hasDir,
        float lineLen, float lineHalfW,
        IReadOnlyList<PassBySegment> segs,
        CombatGround g,
        out float moveX, out float moveY,
        float backCorridorLen = 1.5f, PassByMemory mem = null)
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
        float frontX = 0f, frontY = 0f;   // the unit way from the nearest segment to the one before it
        bool hasFront = false, nearHead = false;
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
                    nearHead = i == 0;
                    frontX = i > 0 ? segs[i - 1].X - s.X : 0f; frontY = i > 0 ? segs[i - 1].Y - s.Y : 0f;
                    float fl = (float)Math.Sqrt(frontX * frontX + frontY * frontY);
                    hasFront = fl > 1e-4f;
                    if (hasFront) { frontX /= fl; frontY /= fl; }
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
                        nearHead = false; hasFront = hasSegTan; frontX = segTanX; frontY = segTanY;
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

        if (mem != null)
        {
            mem.InDanger();
            mem.HeadX = headX; mem.HeadY = headY; mem.DirX = hasDir ? dirX : 0f; mem.DirY = hasDir ? dirY : 0f;
            mem.Body = nearestSegDistSq < float.MaxValue ? (float)Math.Sqrt(nearestSegDistSq) : -1f;
            // the boss's way here: the head's in its corridor, else toward the segment before the nearest one, else the head's or the seen move
            bool byHead = useHeadAxis || !hasFront && nearHead && hasDir;
            if (byHead || hasFront || hasSegTan)
            {
                float ax = byHead ? dirX : hasFront ? frontX : segTanX, ay = byHead ? dirY : hasFront ? frontY : segTanY;
                float fromX = useHeadAxis ? headX : nearestSegX, fromY = useHeadAxis ? headY : nearestSegY;
                PassByKeepSide(meX, meY, ax, ay, ax * (meY - fromY) - ay * (meX - fromX), needClear, g, mem, out moveX, out moveY);
                PassByFillWays(meX, meY, ax, ay, ax * (meY - fromY) - ay * (meX - fromX), needClear, g, mem, moveX, moveY);
                return true;
            }
        }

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
            float score = PassByScore(run, latGain, needClear, PassByLatWeights[k]);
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

    // The pass-by way of a character with a memory. (ax, ay): the boss's way; lat: how far left of its line I stand (right: below 0).
    // No side yet: the best way of both sides, its side kept. Else only the kept side's ways; the side changes when all of them are shut and
    // the other side leaves me farther from the line even after crossing it, or when my walk does not move. Neither: against the boss's way,
    // and with that shut too (0, 0): stand.
    static void PassByKeepSide(float meX, float meY, float ax, float ay, float lat, float needClear, CombatGround g, PassByMemory mem, out float moveX, out float moveY)
    {
        if (mem.Side == 0)
        {
            if (PassByBest(meX, meY, ax, ay, lat, 0, needClear, g, out moveX, out moveY, out int side)) { mem.Pick(side, "first"); return; }
        }
        else
        {
            bool open = PassByBest(meX, meY, ax, ay, lat, mem.Side, needClear, g, out moveX, out moveY, out _);
            if (!open || mem.Still)
            {
                int other = -mem.Side;
                float off = lat * mem.Side;
                float room = (g != null && g.Built ? g.FreeRun(meX, meY, -ay * other, ax * other, PassByRoomLook) : PassByRoomLook) - off;
                if ((mem.Still || room > off + PassBySwapGain)
                    && PassByBest(meX, meY, ax, ay, lat, other, needClear, g, out float ox, out float oy, out _))
                {
                    mem.Pick(other, open ? "stuck" : "wall");
                    moveX = ox; moveY = oy;
                    return;
                }
            }
            if (open) return;
        }
        moveX = -ax; moveY = -ay;
        if (!PassByStepOk(g, meX, meY, moveX, moveY)) { moveX = 0f; moveY = 0f; }
    }

    // PassByMemory.Ways: the pick, then — when it is one of the kept side's — the other ways of that side that are open as far aside as it takes to
    // be past the body there: needClear, and from the other side of the line (lat) twice my distance from it more, as far as the map shows.
    static void PassByFillWays(float meX, float meY, float ax, float ay, float lat, float needClear, CombatGround g, PassByMemory mem, float moveX, float moveY)
    {
        mem.Ways.Add((moveX, moveY));
        int s = mem.Side; bool ofSide = false;
        float need = lat * s < 0f ? Math.Min(PassByWayLook, needClear + 2f * Math.Abs(lat)) : needClear;
        for (int k = 0; k < 6 && s != 0; k++)   // looked for among the three first, then the others
        {
            float along = k % 3 == 0 ? 0f : k % 3 == 1 ? -1f : 1f;
            float cx = -ay * s + ax * along, cy = ax * s + ay * along, cl = (float)Math.Sqrt(cx * cx + cy * cy);
            cx /= cl; cy /= cl;
            bool pick = Math.Abs(cx - moveX) + Math.Abs(cy - moveY) < 1e-3f;
            if (k < 3) ofSide |= pick;
            else if (ofSide && !pick && PassByStepOk(g, meX, meY, cx, cy) && PassByGoesClear(g, meX, meY, cx, cy, Math.Abs(cy * ax - cx * ay), need)) mem.Ways.Add((cx, cy));
        }
    }

    // aside: how much of a step on the way goes aside
    static bool PassByGoesClear(CombatGround g, float x, float y, float dx, float dy, float aside, float needClear)
        => g == null || !g.Built || g.FreeRun(x, y, dx, dy, needClear / aside + 0.25f) * aside >= needClear;   // FreeRun counts quarter tiles

    // The way of a frame that passes a boss while other enemies' attacks are foretold (tells). ways: the pass-by pick and what else its side has
    // (PassByMemory.Ways), all past the boss; can: whether a way may be walked now ((0, 0): stand). The way with the least damage in all: a way
    // of the side takes the hits of the tells left on it (others: the least of them, -1 not reckoned), any other way the boss's one hit too.
    // Even: the earlier of the side's ways, then the nearest to it. Both: none is left; Attack: a way not of the side; Boss: the rest. The side's ways alone when
    // the boss's hit, or one of those left on its best way, is not reckoned. No way of the side can be walked: the one straight against its
    // pick; that neither: own, without one false. shotCost: what the shots take on a way, part of what is left on it. own: the walk of the shots'
    // own dodge ((0, 0): the stand clear of them), a way not of the side that comes before the others even with it (Shot).
    public static bool PassByAmong(float meX, float meY, IReadOnlyList<(float x, float y)> ways, int bossHit, IReadOnlyList<AIHazardStep.NonCombatTellThreat> tells, float walk, float swingLeft, CombatGround g, Func<float, float, bool> can, CombatScriptParams P,
        out float dx, out float dy, out int others, out PassByPick pick, Func<float, float, int> shotCost = null, (float x, float y)? own = null)
    {
        dx = 0f; dy = 0f; others = 0; pick = PassByPick.None;
        bool any = false, reckoned = false;
        for (int k = 0; k <= ways.Count; k++)
        {
            if (k == ways.Count && (any || k == 0)) break;
            float x = k < ways.Count ? ways[k].x : -ways[0].x, y = k < ways.Count ? ways[k].y : -ways[0].y;
            if (!can(x, y)) continue;
            int left = AIHazardStep.Remains(meX, meY, x, y, walk, swingLeft, g, tells, P, out bool read) + (shotCost != null ? shotCost(x, y) : 0);
            if (any && left >= others) continue;
            any = true; dx = x; dy = y; others = left; reckoned = read;
        }
        if (!any)
        {
            if (own == null) return false;
            dx = own.Value.x; dy = own.Value.y; others = -1; pick = PassByPick.Shot;
            return true;
        }
        pick = others > 0 ? PassByPick.Boss : tells.Count > 0 ? PassByPick.Both : PassByPick.None;
        if (!reckoned) others = -1;
        if (bossHit <= 0 || others <= bossHit) return true;
        float bx = dx, by = dy; int least = others - bossHit;   // what may be left of the tells for the boss's hit to be worth it
        if (bx * bx + by * by < 1e-6f) bx = 1f;
        for (int k = own != null ? -1 : 0; k < AICombatMany.Ways; k++)
        {
            float x, y;
            if (k < 0) { x = own.Value.x; y = own.Value.y; }
            else { AICombatMany.Way(bx, by, k, out x, out y); if (!can(x, y)) continue; }
            int left = AIHazardStep.Remains(meX, meY, x, y, walk, swingLeft, g, tells, P) + (shotCost != null ? shotCost(x, y) : 0);
            if (left < least) { least = left; dx = x; dy = y; pick = k < 0 ? PassByPick.Shot : PassByPick.Attack; }
        }
        return true;
    }

    // The best way of one side (only: +1 left, -1 right, 0 both) whose first step is open: straight aside, back aside, forward aside.
    static bool PassByBest(float meX, float meY, float ax, float ay, float lat, int only, float needClear, CombatGround g, out float moveX, out float moveY, out int side)
    {
        moveX = 0f; moveY = 0f; side = 0;
        int here = lat >= 0f ? 1 : -1;
        float best = float.NegativeInfinity;
        for (int k = 0; k < 6; k++)
        {
            int s = (k & 1) == 0 ? here : -here;
            if (only != 0 && s != only) continue;
            float along = k < 2 ? 0f : k < 4 ? -1f : 1f;
            float cx = -ay * s + ax * along, cy = ax * s + ay * along;
            float cl = (float)Math.Sqrt(cx * cx + cy * cy);
            cx /= cl; cy /= cl;
            if (!PassByStepOk(g, meX, meY, cx, cy)) continue;
            float run = g != null && g.Built ? g.FreeRun(meX, meY, cx, cy, 6.0f) : 6.0f;
            float score = PassByScore(run, Math.Abs(cy * ax - cx * ay) * run, needClear, PassByLatWeights[k]);
            if (score <= best) continue;
            best = score; moveX = cx; moveY = cy; side = s;
        }
        return side != 0;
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

    // Returns true when the goal exits the boss arena (home or destination strictly outside resetRadius).
    public static bool IsBossRetreatGoal(
        bool isHome,
        bool hasDestTile,
        int destX,
        int destY,
        int arenaX,
        int arenaY,
        float resetRadius)
    {
        if (isHome) return true;
        if (!hasDestTile) return false;
        float r = IsFinite(resetRadius) && resetRadius > 0f ? resetRadius : 20f;
        float dx = destX - arenaX;
        float dy = destY - arenaY;
        return dx * dx + dy * dy > r * r;
    }
}

public static class BossCrisisRules
{
    public const float PeerCrisisCooldownSeconds = 15f;

    // Triggers once per boss attempt when instant healing potions are exhausted and HP is at or below 50%.
    public static bool ShouldTriggerPotionLowHpCrisis(
        bool bossAllowed,
        int hp,
        int maxHp,
        int potionsLeft,
        bool alreadyLatched)
    {
        if (!bossAllowed || alreadyLatched) return false;
        if (hp <= 0 || maxHp <= 0) return false;
        if (potionsLeft != 0) return false;
        return (long)hp * 2L <= maxHp;
    }

    // Enforces per-recipient cooldown on peer boss crisis wake triggers.
    public static bool ShouldAllowPeerCrisisWake(
        float now,
        float lastPeerWakeAt,
        float cooldownSec = PeerCrisisCooldownSeconds)
    {
        if (cooldownSec <= 0f) return true;
        return now - lastPeerWakeAt >= cooldownSec;
    }
}

// What the way of a frame that passes a boss gets out of: no other attack foretold, both, the other attacks, the boss, the shots by their own dodge.
public enum PassByPick { None, Both, Attack, Boss, Shot }

// The side one character's pass-by dodge has picked, kept over the frames and over every body that walks it. Frame() first in a frame, then
// Asked and the pick; the body that sent the dodge's walk says so with Walked().
public sealed class PassByMemory
{
    public const float ForgetSeconds = 1.0f;                     // no danger for longer: the next one picks anew
    public const float StillSeconds = 0.3f, StillTiles = 0.1f;   // a walk that moved less than this in this time does not move
    public int Side { get; private set; }     // of the boss's way: +1 left, -1 right, 0 none picked
    public bool Still { get; private set; }   // the dodge's walk does not move
    public long Asked;                        // the boss the next pick is about
    public readonly List<(float x, float y)> Ways = new List<(float x, float y)>(4);   // this pick's ways, the pick first
    // for the log: the changes of side since the first pick and why the side is this one, the boss at the last danger (Body: my distance
    // to its nearest segment, -1 none read)
    public int Swaps { get; private set; }
    public string Why { get; private set; } = "-";   // first | wall | stuck
    public float HeadX, HeadY, DirX, DirY, Body = -1f;
    public string Text() => $"head=({AIFmt.F(HeadX, 1)},{AIFmt.F(HeadY, 1)}) dir=({AIFmt.F(DirX, 2)},{AIFmt.F(DirY, 2)}) body={(Body >= 0f ? AIFmt.F(Body, 2) : "-")} side={(Side > 0 ? "L" : Side < 0 ? "R" : "-")} swaps={Swaps} why={Why}";
    // a line is due: the side changed since the caller's last one (said), `pick` changed (every 0.1 s at most), else once a second
    public bool SayDue(float now, ref float at, ref int said, int pick = 0)
    {
        int side = Swaps * 3 + Side + 1, key = side * 8 + pick;
        if (now - at < (key == said ? 1f : side == said / 8 ? 0.1f : 0f)) return false;
        at = now; said = key;
        return true;
    }
    long _boss;
    int _frame = -1, _walkFrame = -2;
    float _now, _dangerAt = -99f, _fromAt, _fromX, _fromY;

    // Once a frame (a second call in the same frame changes nothing). Only a walk of the frame before counts as not moving.
    public void Frame(int frame, float now, float x, float y)
    {
        if (frame == _frame) return;
        _frame = frame; _now = now;
        if (now - _dangerAt > ForgetSeconds) Forget();
        float dx = x - _fromX, dy = y - _fromY;
        if (_walkFrame != frame - 1 || dx * dx + dy * dy >= StillTiles * StillTiles) { _fromAt = now; _fromX = x; _fromY = y; }
        Still = now - _fromAt >= StillSeconds - 1e-4f;
    }
    public void Walked(int frame, bool moved) => _walkFrame = moved ? frame : -2;
    public void InDanger() { if (_boss != Asked) { Forget(); _boss = Asked; } _dangerAt = _now; Ways.Clear(); }
    public void Pick(int side, string why) { if (Side != 0 && Side != side) Swaps++; Side = side; Why = why; _fromAt = _now; Still = false; }
    public void Forget() { Side = 0; Swaps = 0; Why = "-"; }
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
