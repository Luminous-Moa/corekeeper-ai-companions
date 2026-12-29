// Unity-free boss combat tactic arbiter types, cooldown/backoff book, JSON wire contract, and deterministic fallback.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum BossTacticBlock : byte
{
    None = 0,
    GlobalApproach = 1,
    BreachFloor = 2,
    MeleePath = 3,
    RangedLock = 4,
    PriorityClear = 5,
    Retreat = 6,
}

public enum BossTacticTrigger : byte
{
    None = 0,
    OuterStall = 1,
    CombatStall = 2,
    ModeFlap = 3,
}

public struct BossTacticOverride
{
    public BossTacticBlock Block;
    public float Until;
    public float StartedAt;
    public bool FromBridge;
    public int AskId;
    public bool HadOwnAttack;
    public float ZeroPrioSince;

    public bool IsActive(float now) => Block != BossTacticBlock.None && now < Until;
}

public struct BossTacticSnapshot
{
    public string Member;
    public string World;
    public int AskId;
    public int FightN;
    public int LimitMs;
    public BossTacticTrigger Trigger;

    public string BossName;
    public float BossDist;
    public float ArenaDist;
    public float SafeR;
    public int BossHpPct;
    public bool LineOpen;
    public bool TargetsMe;
    public bool HitMeRecent;
    public bool Enraged;

    public int MeHpPct;
    public int Potions;
    public bool HasMelee;
    public bool HasRanged;
    public bool UsingRanged;
    public int MeleeDps;
    public int RangedDps;
    public float ShootMax;
    public bool InDmgFloor;
    public bool MeleeFallback;

    public BossPathSummary Path;

    public int Allies;
    public bool DownedAlliesObserved;
    public int DownedAllies;
    public int Adds;
    public BossPriorityKind PrioKind;
    public float PrioDist;

    public float NoAttackSec;
    public int WeaponFlips3s;
    public int DmgEvades3s;

    public byte AllowedMask;
}

public sealed class BossTacticReply
{
    public bool Ok;
    public int AskId;
    public int FightN;
    public BossTacticBlock Block;
    public int HoldSec;
    public string Why = "";
    public string Error = "";
    public string Detail = "";
    public string Way = "";
    public string Model = "";
    public bool IsDecision;
    public int Ms;
    public long HttpStatus = 200;
}

public sealed class BossTacticBook
{
    public const float BridgeCooldownSeconds = 12.0f;
    public const float RequestTimeoutSeconds = 6.0f;
    public const int BackoffFailThreshold = 2;
    public const float BackoffSeconds = 60.0f;
    public const float FallbackHoldSeconds = 5.0f;
    public const float FallbackCooldownSeconds = 5.0f;
    public const int MinHoldSeconds = 4;
    public const int MaxHoldSeconds = 8;
    public const int DefaultHoldSeconds = 6;

    public enum ReplyOutcome : byte
    {
        IgnoredStale = 0,
        IgnoredBusy = 1,
        Accepted = 2,
        FailedFallback = 3,
    }

    public int LastAskId { get; private set; }
    public bool HasPending { get; private set; }
    public int PendingAskId { get; private set; }
    public int PendingFightN { get; private set; }
    public int PendingBossIndex { get; private set; }
    public float PendingSentAt { get; private set; }
    public BossTacticTrigger PendingTrigger { get; private set; }
    public byte PendingAllowedMask { get; private set; }

    public float NextAllowedAt { get; private set; } = -999f;
    public float BackoffUntil { get; private set; } = -999f;
    public float FallbackCooldownUntil { get; private set; } = -999f;
    public int ConsecutiveFails { get; private set; }

    public void Reset()
    {
        LastAskId = 0;
        DropPending();
        NextAllowedAt = -999f;
        BackoffUntil = -999f;
        FallbackCooldownUntil = -999f;
        ConsecutiveFails = 0;
    }

    public void DropPending()
    {
        HasPending = false;
        PendingAskId = 0;
        PendingFightN = 0;
        PendingBossIndex = -1;
        PendingSentAt = -999f;
        PendingTrigger = BossTacticTrigger.None;
        PendingAllowedMask = 0;
    }

    public bool InBackoff(float now) => now < BackoffUntil;
    public bool CanAskBridge(float now) => !HasPending && now >= NextAllowedAt && !InBackoff(now);
    public bool CanUseFallback(float now) => now >= FallbackCooldownUntil;
    public void NoteFallbackUsed(float now) { FallbackCooldownUntil = now + FallbackCooldownSeconds; }

    public int BeginRequest(float now, int fightN, int bossIndex, BossTacticTrigger trigger, byte allowedMask)
    {
        HasPending = true;
        PendingAskId = ++LastAskId;
        PendingFightN = fightN;
        PendingBossIndex = bossIndex;
        PendingSentAt = now;
        PendingTrigger = trigger;
        PendingAllowedMask = allowedMask;
        NextAllowedAt = now + BridgeCooldownSeconds;
        return PendingAskId;
    }

    public bool IsTimedOut(float now) => HasPending && now - PendingSentAt >= RequestTimeoutSeconds;

    public static int ClampHold(int holdSec)
    {
        if (holdSec <= 0) return DefaultHoldSeconds;
        if (holdSec < MinHoldSeconds) return MinHoldSeconds;
        if (holdSec > MaxHoldSeconds) return MaxHoldSeconds;
        return holdSec;
    }

    public ReplyOutcome CompleteReply(
        BossTacticReply reply,
        int currentFightN,
        int currentBossIndex,
        byte currentAllowedMask,
        float now,
        out BossTacticBlock block,
        out int holdSec,
        out string reason)
    {
        block = BossTacticBlock.None;
        holdSec = 0;
        reason = "";
        if (!HasPending) return ReplyOutcome.IgnoredStale;

        if (currentFightN != PendingFightN || currentBossIndex != PendingBossIndex)
        {
            DropPending();
            reason = "stale-fight";
            return ReplyOutcome.IgnoredStale;
        }

        if (IsTimedOut(now))
        {
            CompleteTimeout(now);
            reason = "timeout";
            return ReplyOutcome.FailedFallback;
        }

        if (reply != null && reply.HttpStatus == 409)
        {
            DropPending();
            reason = "busy";
            return ReplyOutcome.IgnoredBusy;
        }

        if (reply != null && reply.Ok)
        {
            if (reply.AskId != PendingAskId || reply.FightN != PendingFightN)
            {
                reason = "stale-id";
                return ReplyOutcome.IgnoredStale;
            }
            if (reply.Block == BossTacticBlock.None || !AICombatBossTactic.HasBlock(PendingAllowedMask, reply.Block))
            {
                RecordFailure(now);
                DropPending();
                reason = "disallowed-block";
                return ReplyOutcome.FailedFallback;
            }
            if (!AICombatBossTactic.HasBlock(currentAllowedMask, reply.Block))
            {
                ConsecutiveFails = 0;
                DropPending();
                reason = "stale-mask";
                return ReplyOutcome.IgnoredStale;
            }
            ConsecutiveFails = 0;
            if (reply.IsDecision)
                NextAllowedAt = now;
            block = reply.Block;
            holdSec = ClampHold(reply.HoldSec);
            reason = reply.Why ?? "";
            DropPending();
            return ReplyOutcome.Accepted;
        }

        if (reply != null && reply.AskId != 0 && reply.AskId != PendingAskId)
        {
            reason = "stale-err";
            return ReplyOutcome.IgnoredStale;
        }

        RecordFailure(now);
        reason = reply != null && !string.IsNullOrEmpty(reply.Error) ? reply.Error : "parse";
        DropPending();
        return ReplyOutcome.FailedFallback;
    }

    public void CompleteTimeout(float now)
    {
        if (!HasPending) return;
        RecordFailure(now);
        DropPending();
    }

    private void RecordFailure(float now)
    {
        ConsecutiveFails++;
        if (ConsecutiveFails >= BackoffFailThreshold)
            BackoffUntil = now + BackoffSeconds;
    }
}

public static class BossTacticJson
{
    public static string BlockToWire(BossTacticBlock b)
    {
        switch (b)
        {
            case BossTacticBlock.GlobalApproach: return "global_approach";
            case BossTacticBlock.BreachFloor: return "breach_floor";
            case BossTacticBlock.MeleePath: return "melee_path";
            case BossTacticBlock.RangedLock: return "ranged_lock";
            case BossTacticBlock.PriorityClear: return "priority_clear";
            case BossTacticBlock.Retreat: return "retreat";
            default: return "";
        }
    }

    public static bool TryParseBlock(string wire, out BossTacticBlock block)
    {
        switch (wire)
        {
            case "global_approach": block = BossTacticBlock.GlobalApproach; return true;
            case "breach_floor": block = BossTacticBlock.BreachFloor; return true;
            case "melee_path": block = BossTacticBlock.MeleePath; return true;
            case "ranged_lock": block = BossTacticBlock.RangedLock; return true;
            case "priority_clear": block = BossTacticBlock.PriorityClear; return true;
            case "retreat": block = BossTacticBlock.Retreat; return true;
            default: block = BossTacticBlock.None; return false;
        }
    }

    public static string TriggerToWire(BossTacticTrigger t)
    {
        switch (t)
        {
            case BossTacticTrigger.OuterStall: return "outer_stall";
            case BossTacticTrigger.CombatStall: return "combat_stall";
            case BossTacticTrigger.ModeFlap: return "mode_flap";
            default: return "";
        }
    }

    public static string SerializeRequest(in BossTacticSnapshot s)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\"v\":1,\"member\":").Append(ExpJson.S(s.Member ?? ""))
          .Append(",\"world\":").Append(ExpJson.S(s.World ?? ""))
          .Append(",\"ask_id\":").Append(I(s.AskId))
          .Append(",\"fight_n\":").Append(I(s.FightN))
          .Append(",\"limit_ms\":").Append(I(s.LimitMs))
          .Append(",\"trigger\":").Append(ExpJson.S(TriggerToWire(s.Trigger)))
          .Append(",\"boss\":{\"name\":").Append(ExpJson.S(s.BossName ?? ""))
          .Append(",\"dist\":").Append(F1(s.BossDist))
          .Append(",\"arena_dist\":").Append(F1(s.ArenaDist))
          .Append(",\"safe_r\":").Append(F1(s.SafeR))
          .Append(",\"hp_pct\":").Append(I(s.BossHpPct))
          .Append(",\"line_open\":").Append(B(s.LineOpen))
          .Append(",\"targets_me\":").Append(B(s.TargetsMe))
          .Append(",\"hit_me_recent\":").Append(B(s.HitMeRecent))
          .Append(",\"enraged\":").Append(B(s.Enraged))
          .Append("},\"me\":{\"hp_pct\":").Append(I(s.MeHpPct))
          .Append(",\"potions\":").Append(I(Math.Max(0, s.Potions)))
          .Append(",\"has_melee\":").Append(B(s.HasMelee))
          .Append(",\"has_ranged\":").Append(B(s.HasRanged))
          .Append(",\"using_ranged\":").Append(B(s.UsingRanged))
          .Append(",\"melee_dps\":").Append(I(Math.Max(0, s.MeleeDps)))
          .Append(",\"ranged_dps\":").Append(I(Math.Max(0, s.RangedDps)))
          .Append(",\"shoot_max\":").Append(F1(s.ShootMax))
          .Append(",\"in_dmg_floor\":").Append(B(s.InDmgFloor))
          .Append(",\"melee_fallback\":").Append(B(s.MeleeFallback))
          .Append("},\"path\":{\"found\":").Append(B(s.Path.Found))
          .Append(",\"best_steps\":").Append(I(Math.Max(0, s.Path.BestSteps)))
          .Append(",\"best_cost\":").Append(I(Math.Max(0, s.Path.BestCost)))
          .Append(",\"min_dmg_tiles\":").Append(I(Math.Max(0, s.Path.MinDamageTiles)))
          .Append(",\"goal_in_grid\":").Append(B(s.Path.GoalInGrid))
          .Append("},\"arena\":{\"allies\":").Append(I(Math.Max(0, s.Allies)))
          .Append(",\"downed_allies\":").Append(s.DownedAlliesObserved && s.DownedAllies >= 0 ? I(s.DownedAllies) : "null")
          .Append(",\"adds\":").Append(I(Math.Max(0, s.Adds)))
          .Append(",\"prio_kind\":").Append(ExpJson.S(s.PrioKind.ToString()))
          .Append(",\"prio_dist\":").Append(F1(s.PrioDist))
          .Append("},\"recent\":{\"no_attack_sec\":").Append(F1(Math.Max(0f, s.NoAttackSec)))
          .Append(",\"weapon_flips_3s\":").Append(I(Math.Max(0, s.WeaponFlips3s)))
          .Append(",\"dmg_evades_3s\":").Append(I(Math.Max(0, s.DmgEvades3s)))
          .Append("},\"allowed_blocks\":[");

        bool first = true;
        for (int i = (int)BossTacticBlock.GlobalApproach; i <= (int)BossTacticBlock.Retreat; i++)
        {
            var blk = (BossTacticBlock)i;
            if (!AICombatBossTactic.HasBlock(s.AllowedMask, blk)) continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append(ExpJson.S(BlockToWire(blk)));
        }
        return sb.Append("]}").ToString();
    }

    public static BossTacticReply ParseReply(string text, long httpStatus = 200)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (!(ExpJson.Parse(text) is Dictionary<string, object> d)) return null;
        if (!d.TryGetValue("ok", out var okObj) || !(okObj is bool ok)) return null;

        var r = new BossTacticReply
        {
            Ok = ok,
            AskId = ExpJson.GetI(d, "ask_id"),
            FightN = ExpJson.GetI(d, "fight_n"),
            Why = ExpJson.GetS(d, "why") ?? "",
            Error = ExpJson.GetS(d, "error") ?? "",
            Detail = ExpJson.GetS(d, "detail") ?? "",
            Way = ExpJson.GetS(d, "way") ?? "",
            Model = ExpJson.GetS(d, "model") ?? "",
            IsDecision = d.TryGetValue("decision", out var decObj) && decObj is bool dec && dec,
            Ms = ExpJson.GetI(d, "ms"),
            HttpStatus = httpStatus,
        };

        if (ok)
        {
            string blkStr = ExpJson.GetS(d, "block") ?? "";
            if (!TryParseBlock(blkStr, out var blk))
            {
                r.Ok = false;
                r.Error = "parse";
                r.Detail = "unknown block: " + blkStr;
                return r;
            }
            r.Block = blk;
            int rawHold = d.TryGetValue("hold_sec", out var hv) && ExpJson.TryInt32(hv, out int hs) ? hs : BossTacticBook.DefaultHoldSeconds;
            r.HoldSec = BossTacticBook.ClampHold(rawHold);
        }
        return r;
    }

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static string B(bool v) => v ? "true" : "false";
    private static string F1(float v)
        => (float.IsNaN(v) || float.IsInfinity(v) ? 0f : v).ToString("0.0", CultureInfo.InvariantCulture);
}

public static class AICombatBossTactic
{
    public static byte Bit(BossTacticBlock b)
        => b == BossTacticBlock.None ? (byte)0 : (byte)(1 << ((int)b - 1));

    public static bool HasBlock(byte mask, BossTacticBlock b)
        => b != BossTacticBlock.None && (mask & Bit(b)) != 0;

    public static byte ComputeAllowedMask(
        bool outOfRange,
        bool directTargetsMe,
        bool hitMeRecent,
        in BossPathSummary path,
        bool inDamageFloor,
        bool hasMelee,
        bool hasMultiSegments,
        bool safeMeleeWindow,
        bool meleeFallbackActive,
        bool hasRanged,
        bool hasPriority,
        int arenaAttackableAddCount)
    {
        byte mask = 0;
        if (outOfRange && !directTargetsMe && !hitMeRecent)
            mask |= Bit(BossTacticBlock.GlobalApproach);
        if (path.MinDamageTiles > 0 || inDamageFloor || outOfRange)
            mask |= Bit(BossTacticBlock.BreachFloor);
        if (hasMelee && !hasMultiSegments && safeMeleeWindow && !meleeFallbackActive)
            mask |= Bit(BossTacticBlock.MeleePath);
        if (hasRanged)
            mask |= Bit(BossTacticBlock.RangedLock);
        if (hasPriority || arenaAttackableAddCount > 0)
            mask |= Bit(BossTacticBlock.PriorityClear);
        mask |= Bit(BossTacticBlock.Retreat);
        return mask;
    }

    // Revalidates a bridge-selected block against live current-frame allowedMask and recent attack state before activation.
    public static bool RevalidateReplyBlock(
        BossTacticBlock block,
        BossTacticTrigger trigger,
        byte currentAllowedMask,
        float now,
        float lastOwnAttackAt)
    {
        if (block == BossTacticBlock.None) return false;
        if (!HasBlock(currentAllowedMask, block)) return false;
        if (trigger != BossTacticTrigger.ModeFlap && now - lastOwnAttackAt < 1.5f) return false;
        return true;
    }

    // Deterministic offline/backoff fallback. Never returns Retreat (survival retreat stays solely in ShouldGiveUp).
    public static BossTacticBlock PickFallbackBlock(
        BossTacticTrigger trigger,
        byte allowedMask,
        BossPriorityKind priorityKind,
        int arenaAttackableAddCount,
        bool rangedLineOpen,
        float bossDist,
        float shootMax,
        bool wantMeleePrimary,
        in BossPathSummary path,
        bool outOfRange)
    {
        if (trigger == BossTacticTrigger.OuterStall && HasBlock(allowedMask, BossTacticBlock.GlobalApproach))
            return BossTacticBlock.GlobalApproach;
        if (HasBlock(allowedMask, BossTacticBlock.PriorityClear)
            && (priorityKind == BossPriorityKind.Exploder || priorityKind == BossPriorityKind.HealingOrb || arenaAttackableAddCount >= 3))
            return BossTacticBlock.PriorityClear;
        if (HasBlock(allowedMask, BossTacticBlock.RangedLock)
            && rangedLineOpen && bossDist <= shootMax
            && (!wantMeleePrimary || !path.Found || path.MinDamageTiles >= 2))
            return BossTacticBlock.RangedLock;
        if (HasBlock(allowedMask, BossTacticBlock.MeleePath)
            && wantMeleePrimary && path.Found && path.MinDamageTiles <= 1)
            return BossTacticBlock.MeleePath;
        if (HasBlock(allowedMask, BossTacticBlock.BreachFloor)
            && (outOfRange || path.MinDamageTiles > 0))
            return BossTacticBlock.BreachFloor;
        if (HasBlock(allowedMask, BossTacticBlock.RangedLock))
            return BossTacticBlock.RangedLock;
        if (HasBlock(allowedMask, BossTacticBlock.MeleePath))
            return BossTacticBlock.MeleePath;
        return BossTacticBlock.None;
    }
}
