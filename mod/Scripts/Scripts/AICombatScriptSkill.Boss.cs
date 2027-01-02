// Boss combat execution body for CombatScriptSkill (arena orbit, hazard evasion, recovery, stall exit, and retreat).
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public sealed partial class CombatScriptSkill
{
    private readonly BossHazard[] _bossHazards = new BossHazard[48];
    private BossAllowSource _bossAllowSource;
    private bool _bossStarted;
    private bool _bossFrameDiagLogged;
    private BossAction _bossSaid = BossAction.None;
    private float _bossLogAt = -99f;
    private Entity _bossEntity = Entity.Null;
    private Entity _bossPlayer = Entity.Null;
    private ObjectID _bossId = ObjectID.None;
    private float3 _bossLastPos;
    private int2 _bossArenaTile;
    private bool _bossSawAlive;
    private bool _bossDespawnNoLoot;
    private bool _bossSeenInCombatOrDamaged;
    private float _bossLastDist;
    private float _bossLastSeenAt = -99f;
    private int _bossLastHp = -1;
    private int _bossMaxHp;
    private int _bossPrevHp = -1;
    private int _bossDownsAtSeen;
    private float _bossWeaponCheckAt = -99f;
    private float _bossRecoveryCheckAt = -99f;
    private readonly List<CombatFood> _bossFoodsCache = new List<CombatFood>(8);
    private int _bossInstantPotionsCache;
    private float _bossLastInstantPotionAteAt = -99f;
    private bool _bossWantEatCache;
    private bool _bossStageablePotionForCdCache;
    private int _bossRecoveryCheckHp = -1, _bossStageablePotionIndex = -1;
    private int _bossEstimatedOneHit, _bossCachedMeleeSlot = -1, _bossCachedRangedSlot = -1;
    private int _bossMetricTicks, _bossMetricZeroMoveNoAtk, _bossMetricFloorEvadeEntries, _bossMetricFloorBounce05s;
    private int _bossMetricWeaponFlips, _bossMetricWeaponFlip1s;
    private float _bossMetricLastFloorEvadeAt = -99f, _bossMetricLastWeaponFlipAt = -99f;
    private bool _bossMetricLastRanged, _bossMetricWasFloorEvade;
    private float _bossAllowCheckAt = -99f;

    private Entity _bossPrioLineEntity = Entity.Null;
    private float _bossPrioLineAt = -99f;
    private int _bossPrioMeX = int.MinValue, _bossPrioMeY, _bossPrioX, _bossPrioY;
    private bool _bossPrioLineOpen;
    private bool _bossLastLoggedRanged;
    private int _bossLastLoggedPrioId = -1;
    private bool _bossLastLoggedFb;
    private bool _bossLastHardEvade;
    private bool _bossLastSoftEvade;
    private bool _bossMetricWasAnyEvade;
    private int _bossMetricFloorInternalSwitches;
    private float _bossLastTickAt = -1f;

    private void RecordBossMetrics(in BossStepOut bo, float now, bool moveZero, bool hoeOwned, BossTacticBlock activeBlock)
    {
        if (moveZero && !bo.WantAttack && !hoeOwned && activeBlock != BossTacticBlock.RangedLock && bo.Action != BossAction.EvadeAndHeal)
            _bossMetricZeroMoveNoAtk++;
        bool anyEvade = bo.Action == BossAction.EvadeHazard;
        bool floorEvade = anyEvade && bo.Why == "피해 바닥 회피";
        if (floorEvade && !_bossMetricWasFloorEvade)
        {
            _bossMetricFloorEvadeEntries++;
            if (_bossMetricWasAnyEvade) _bossMetricFloorInternalSwitches++;
            else if (now - _bossMetricLastFloorEvadeAt <= 0.5f) _bossMetricFloorBounce05s++;
            _bossMetricLastFloorEvadeAt = now;
        }
        if (_bossMetricTicks > 0 && bo.UseRanged != _bossMetricLastRanged)
        {
            _bossMetricWeaponFlips++;
            if (now - _bossMetricLastWeaponFlipAt <= 1f) _bossMetricWeaponFlip1s++;
            _bossMetricLastWeaponFlipAt = now;
        }
        _bossMetricTicks++;
        _bossMetricWasAnyEvade = anyEvade;
        _bossMetricWasFloorEvade = floorEvade;
        _bossMetricLastRanged = bo.UseRanged;
    }

    private void FlushBossMetrics()
    {
        _bossLastSoftEvade = false;
        _bossMetricWasAnyEvade = false;
        if (_bossMetricTicks <= 0) return;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss metrics fight=#{_st.FightN} ticks={_bossMetricTicks} floorEvadeEntries={_bossMetricFloorEvadeEntries} floorBounce05s={_bossMetricFloorBounce05s} weaponFlips={_bossMetricWeaponFlips} weaponFlip1s={_bossMetricWeaponFlip1s} zeroMoveNoAtkTicks={_bossMetricZeroMoveNoAtk} floorInternalSwitches={_bossMetricFloorInternalSwitches}");
        _bossMetricTicks = _bossMetricZeroMoveNoAtk = _bossMetricFloorEvadeEntries = _bossMetricFloorBounce05s = 0;
        _bossMetricFloorInternalSwitches = 0;
        _bossMetricWeaponFlips = _bossMetricWeaponFlip1s = 0;
        _bossMetricLastFloorEvadeAt = _bossMetricLastWeaponFlipAt = -99f;
        _bossMetricLastRanged = _bossMetricWasFloorEvade = false;
    }

    private void ResetBossTargetState()
    {
        AbortBossHoe(_bossHoeWorld, _bossHoePlayer, "reset-target");
        FlushBossMetrics();
        _bossStageablePotionForCdCache = false;
        _bossRecoveryCheckHp = _bossStageablePotionIndex = -1;
        _bossEstimatedOneHit = 0;
        _bossCachedMeleeSlot = _bossCachedRangedSlot = -1;
        AIBossTacticClient.AbortForCurrent();
        _bossEntity = Entity.Null;
        _bossId = ObjectID.None;
        _bossSawAlive = false;
        _bossDespawnNoLoot = false;
        _bossSeenInCombatOrDamaged = false;
        _bossLastDist = 0f;
        _bossLastSeenAt = -99f;
        _bossLastHp = -1;
        _bossMaxHp = 0;
        _bossPrevHp = -1;
        _bossStarted = false;
        _bossFrameDiagLogged = false;
        _bossSaid = BossAction.None;
        _bossLastHardEvade = false;
        _bossLastTickAt = -1f;
        _bossAllowCheckAt = -99f;
        _bossAllowSource = BossAllowSource.None;
        _bossRecoveryCheckAt = -99f;
        _bossFoodsCache.Clear();
        _bossInstantPotionsCache = 0;
        _bossLastInstantPotionAteAt = -99f;
        _bossPrioLineEntity = Entity.Null;
        _bossLastLoggedRanged = false;
        _bossLastLoggedPrioId = -1;
        _bossLastLoggedFb = false;
        _st.BossBody.Reset();
        _st.AllyDownTracker.Reset();
    }

    // Shared clean exit from boss combat back to global A* approach (used by OutsideApproach and global_approach).
    private BodyInput ExitBossToGlobalApproach(EntityManager em, AICombatSense.Foe boss, float effBossDist, float now, bool fromStall, string why)
    {
        AbortBossHoe(_bossHoeWorld, _bossHoePlayer, "global-approach");
        if (fromStall)
            AICombatBossRead.OnBossStallExit(em, boss.Id, boss.E, effBossDist, now);
        AIBossTacticClient.AbortForCurrent();
        ResetBossTargetState();
        _st.BossAllowed = false;
        _st.BossAllowNoGrace = false;
        _st.BossAllowGraceUntil = -1f;
        _st.BossAllowedId = -1;
        AICombatBossRead.MarkApproachBlocked(boss.E, now);
        AIBrain.CombatScriptClearHeldIfBoss(boss.E);
        StopWalk();
        AICombatChoices.End(why);
        AIBrain.SyncCombatModeOff();
        return EndSelf(CombatSelfEnd.ModeEnded, why);
    }

    private void ApplyBossTacticBlock(BossTacticBlock block, float holdSec, bool fromBridge, int askId, float now, float goalDistNow)
    {
        var m = _st.BossBody;
        m.ActiveTactic = new BossTacticOverride
        {
            Block = block,
            StartedAt = now,
            Until = now + holdSec,
            FromBridge = fromBridge,
            AskId = askId,
            HadOwnAttack = false,
            ZeroPrioSince = -1f,
        };
        bool firstRemoteForStreak = fromBridge
            && askId > 0
            && (m.StallPauseAttackAt != m.LastOwnAttackAt || m.StallPauseAskId == askId);
        if (firstRemoteForStreak)
        {
            m.StallPauseAttackAt = m.LastOwnAttackAt;
            m.StallPauseAskId = askId;
            m.OutsideSince = -1f;
            m.OutsideElapsed = 0f;
            m.NoProgressSince = -1f;
            m.NoProgressElapsed = 0f;
        }
        if (block == BossTacticBlock.BreachFloor)
        {
            m.DamageFloorStaySince = -1f;
            m.DamageFloorExitCooldownUntil = -99f;
            m.LastTickSoftDmgEvade = false;
            m.SoftDmgEvadeExitSince = -1f;
        }
        m.OwnNoAttackElapsed = 0f;
        m.ClearFlapHistory();
        if (AICombatBoss.IsFinite(goalDistNow)) m.OwnBestGoalDist = goalDistNow;
    }

    private bool CanStageBossPotion(World server, Entity player, int readyPotIdx)
    {
        if (_bossStageablePotionIndex != readyPotIdx)
        {
            int otherWeaponSlot = _st.Ranged ? _st.MeleeSlot : _st.RangedSlot;
            _bossStageablePotionForCdCache = AICombatArms.CanStageToHotbar(server, player, _bossFoodsCache[readyPotIdx].Slot, _st.WeaponSlot, otherWeaponSlot);
            _bossStageablePotionIndex = readyPotIdx;
        }
        return _bossStageablePotionForCdCache;
    }

    private BodyInput BossFight(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        _st.ActiveParams = P;
        var em = server.EntityManager;
        _bossPlayer = player;
        var boss = ResolveBossFoe(server, player, sense, target, now, out bool resolvedAllowChecked, out bool resolvedAllowed, out bool resolvedUsesGrace, out float resolvedHostGraceUntil, out BossAllowSource resolvedAllowSource);

        if (boss == null || boss.Hp <= 0)
        {
            if (_st.MeleeSlot >= 0 && _st.MeleeSlot < 10) TrackMeleeSwing(server, player, false);
            if (_st.RangedSlot >= 0 && _st.RangedSlot < 10) TrackBossRangedShot(server, player, false);
            HandleBossGone(server, player, em, now);
            StopWalk();
            return BodyInput.Idle;
        }

        float effBossDist = AICombatBossRead.EffectiveBossDist(em, boss.E, boss.Id, sense.Me, boss.Pos, boss.Dist);
        _bossEntity = boss.E;
        _bossId = boss.Id;
        _bossLastPos = boss.Pos;
        _bossLastDist = math.min(boss.Dist, effBossDist);
        _bossLastSeenAt = now;
        _bossLastHp = boss.Hp;
        _bossDownsAtSeen = AIVitals.Downs;
        _bossSawAlive = true;

        try
        {
            if (em.Exists(boss.E))
            {
                if (em.HasComponent<HealthCD>(boss.E))
                {
                    int mh = em.GetComponentData<HealthCD>(boss.E).maxHealth;
                    if (mh > _bossMaxHp) _bossMaxHp = mh;
                }
                if (_bossMaxHp > 0 && boss.Hp < _bossMaxHp)
                    _bossSeenInCombatOrDamaged = true;
                if (em.HasComponent<IsInCombatCD>(boss.E) && em.GetComponentData<IsInCombatCD>(boss.E).isInCombat)
                    _bossSeenInCombatOrDamaged = true;
            }
        }
        catch { }

        if (AICombatBossRead.IsDespawnNoLoot(em, boss.E))
            _bossDespawnNoLoot = true;

        _bossArenaTile = AICombatBossRead.ResolveBossArenaTile(server, boss.E, boss.Pos);
        AIBrain.CombatScriptSetBossAttempt(boss.Id, _bossArenaTile, boss.E);

        if (!AICombatBoss.TryGetSpec((int)boss.Id, out var spec))
        {
            ResetBossTargetState();
            _st.BossAllowed = false;
            _st.BossAllowNoGrace = false;
            _st.BossAllowGraceUntil = -1f;
            _st.BossAllowedId = -1;
            _st.BossFlee = true;
            if (_st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
            return Leave(server, player, sense, boss, "미지원 보스 — 물러남", now, bossRetreat: true);
        }

        if (!_bossStarted)
        {
            _bossStarted = true;
            _bossPrevHp = boss.Hp;
            _st.Stance = "보스전";
            AICombatBossRead.CaptureBossEntryTile(server, player, boss.Id, boss.E, _bossArenaTile, in spec, sense.Me, now);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=boss boss={boss.Name} safeR={spec.SafeRadius:F1} ranged=slot{_st.RangedSlot} melee=slot{_st.MeleeSlot}");
        }

        bool hurt = sense.HurtNow || sense.LastHurtAt == now;
        bool checkAllowNow = resolvedAllowChecked
            || _st.BossAllowNoGrace
            || (_st.BossAllowGraceUntil > 0f && now >= _st.BossAllowGraceUntil)
            || now - _bossAllowCheckAt >= 1.0f;
        if (checkAllowNow)
        {
            _bossAllowCheckAt = now;
            bool stillAllowed = resolvedAllowChecked
                ? resolvedAllowed
                : AICombatBossRead.IsBossAllowed(server, boss.E, boss.Id, boss.Pos, out resolvedUsesGrace, out resolvedHostGraceUntil, out resolvedAllowSource);
            if (!stillAllowed)
            {
                BossAllowSource droppedSource = _bossAllowSource;
                bool explicitRetreat = AICombatBossRead.IsExplicitlyRetreated(server, boss.Id, _bossArenaTile, boss.E, boss.Pos, now);
                AICombatBossRead.ClearActiveBossStatus();
                ResetBossTargetState();
                _st.BossAllowed = false;
                _st.BossAllowNoGrace = false;
                _st.BossAllowGraceUntil = -1f;
                _st.BossAllowedId = -1;
                AIBrain.CombatScriptClearHeldIfBoss(boss.E);
                AICombatBossRead.ClearAllowGrace(boss.E);
                if (explicitRetreat)
                    AIBrain.CombatScriptSuppressBossFleeReport(boss.E, now);
                else if (droppedSource == BossAllowSource.AllyHunt)
                    AIBrain.CombatScriptSuppressAssistEndFleeForBoss(boss.E.Index, now);
                if (!AICombatBossRead.IsAttemptGaveUp(boss.Id, _bossArenaTile, now, out _, boss.E))
                    AICombatBossRead.ClearAttempt(boss.Id, _bossArenaTile);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss assist end fight=#{_st.FightN} {boss.Name}: {(explicitRetreat ? "explicit retreat" : "leader hunt/host engagement ended")} (src={droppedSource})");
                bool inArenaNow = math.distance(sense.Me.xz, (float2)_bossArenaTile) <= spec.ResetRadius;
                if (explicitRetreat && (inArenaNow || boss.TargetsMe || hurt))
                {
                    _st.BossFlee = true;
                    if (_st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
                    return Leave(server, player, sense, boss, "상위 명시적 보스전 철수", now, bossRetreat: true);
                }
                if (!boss.TargetsMe && !hurt)
                {
                    StopWalk();
                    string endWhy = explicitRetreat ? "상위 명시적 보스전 철수" : "보스 동행 교전 종료";
                    AICombatChoices.End(endWhy);
                    AIBrain.SyncCombatModeOff();
                    return EndSelf(CombatSelfEnd.ModeEnded, endWhy);
                }
                _st.BossFlee = true;
                if (_st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
                return Leave(server, player, sense, boss, "보스 동행 교전 종료", now, bossRetreat: true);
            }
            _bossAllowSource = resolvedAllowSource;
            AIBrain.CombatScriptNoteBossAllowSource(boss.E.Index, resolvedAllowSource);
            if (resolvedUsesGrace && resolvedHostGraceUntil > now)
            {
                _st.BossAllowNoGrace = false;
                _st.BossAllowGraceUntil = resolvedHostGraceUntil;
            }
            else
            {
                _st.BossAllowNoGrace = true;
                _st.BossAllowGraceUntil = -1f;
            }
        }

        _st.Progress(boss.E.Index, boss.Hp, hurt, now);

        if (!_bossHoeActive) MaintainBossWeapons(server, player, sense, boss, in spec, now);

        var wCtx = AICombatArms.ReadBossWeaponContext(server, player, _st.MeleeSlot, _st.RangedSlot, now);
        if (!_bossHoeActive && !wCtx.MeleeWorking && (_st.MeleeSlot >= 0 || !wCtx.RangedWorking) && _ceStage != 1)
        {
            _armAt = -99f;
            KeepWeapon(server, player, boss, now);
            if (!wCtx.RangedWorking && _st.RangedSlot < 0)
            {
                _bossWeaponCheckAt = -99f;
                MaintainBossRangedSlot(server, player, boss, now);
            }
            wCtx = AICombatArms.ReadBossWeaponContext(server, player, _st.MeleeSlot, _st.RangedSlot, now);
        }
        bool hasRanged = _st.RangedSlot >= 0 && _st.RangedSlot < 10 && wCtx.RangedWorking;
        bool hasMelee = _st.MeleeSlot >= 0 && _st.MeleeSlot < 10 && wCtx.MeleeWorking;
        if (!hasRanged && !hasMelee)
            return TriggerBossRetreat(server, player, sense, boss, "사용 가능한 무기 없음", now);

        var bossRed = AICombatArms.ReductionOf(server, boss);
        float meleeEffDps = hasMelee
            ? AICombatFacts.EffectiveDps(wCtx.MeleeBaseDmg, wCtx.MeleeCooldown, ranged: false, wCtx.MeleeIsMiningTool, isBoss: true, in wCtx.Effects, bossRed.HasReduction, bossRed.Reduction, bossRed.MaxPerHit, bossRed.MinPerHit)
            : 0f;
        float rangedEffDps = hasRanged
            ? AICombatFacts.EffectiveDps(wCtx.RangedBaseDmg, wCtx.RangedCooldown, ranged: true, isMiningTool: false, isBoss: true, in wCtx.Effects, bossRed.HasReduction, bossRed.Reduction, bossRed.MaxPerHit, bossRed.MinPerHit)
            : 0f;
        float shootMax = spec.MinRangedShootMax > 0f
            ? math.max(_st.Fire.Max(P), spec.MinRangedShootMax)
            : _st.Fire.Max(P);
        bool wantMeleePrimaryNow = hasMelee
            && (!hasRanged || (!spec.HasMultiSegments && now >= _st.BossBody.MeleeFallbackUntil && meleeEffDps > 0f && rangedEffDps > 0f && meleeEffDps >= rangedEffDps * AICombatBoss.MeleeOverRangedDpsRatio));

        int myMaxHp = 0;
        int myHp = sense.Hp;
        try
        {
            if (em.HasComponent<HealthCD>(player))
            {
                var hc = em.GetComponentData<HealthCD>(player);
                myHp = hc.health;
                myMaxHp = AIExperience.MaxHp(em, player, hc);
            }
        }
        catch { }
        float hpFrac = myMaxHp > 0 ? math.clamp((float)myHp / myMaxHp, 0f, 1f) : 1f;

        bool wasPotionHold = _st.BossBody.PotionCdHoldSince >= 0f;
        bool checkPotCd = wasPotionHold || (P.Retreat.HpPct > 0 && hpFrac <= P.Retreat.HpFracThreshold + 1e-4f)
            || (_ceStage == 1 && _ceIsInstantPotion);
        float potCdNow = checkPotCd ? AICombatArms.HealingPotionCooldownLeft(server, player) : 0f;
        bool finishPotionHold = wasPotionHold && potCdNow <= BossPotionInputLeadSeconds;
        if (finishPotionHold) _ceRuleAt = -99f;
        if (finishPotionHold || myHp < _bossRecoveryCheckHp
            || _bossCachedMeleeSlot != _st.MeleeSlot || _bossCachedRangedSlot != _st.RangedSlot)
            _bossRecoveryCheckAt = -99f;
        if (_bossRecoveryCheckAt < 0f || now - _bossRecoveryCheckAt >= P.RuleSeconds)
        {
            _bossRecoveryCheckAt = now;
            _bossRecoveryCheckHp = myHp;
            _bossStageablePotionIndex = -1;
            _bossCachedMeleeSlot = _st.MeleeSlot;
            _bossCachedRangedSlot = _st.RangedSlot;
            _bossStageablePotionForCdCache = false;
            int obsBossHit = AIBrain.CombatScriptSeen(boss.E.Index);
            _bossEstimatedOneHit = obsBossHit;
            try
            {
                int takenHit = EstimateBossOneHit(server, player, boss, wCtx.Effects, myMaxHp, now);
                _bossEstimatedOneHit = math.max(obsBossHit, takenHit);
            }
            catch { }
            try
            {
                var foods = AICombatArms.Foods(server, player, myMaxHp, AICombatArms.HealEffectiveness(server, player));
                _bossFoodsCache.Clear();
                _bossFoodsCache.AddRange(foods);
                _bossInstantPotionsCache = AICombatBoss.CountInstantHealPotions(_bossFoodsCache);
                var eatFacts = BuildEatFacts(server, player, sense, boss, now, out _, out _, out _, out _, checkAttached: true, finishingPotionHold: finishPotionHold);
                var eatCall = AICombatDecide.EatRule(eatFacts, P);
                _bossWantEatCache = eatCall.Eat || eatCall.Wait;
            }
            catch
            {
                _bossFoodsCache.Clear();
                _bossInstantPotionsCache = 0;
                _bossWantEatCache = false;
                _bossStageablePotionForCdCache = false;
            }
        }

        // Eligibility follows current HP; only the chosen slot's staging check is cached.
        bool eligibleAtHp = AICombatBoss.HasReadyInstantPotionAtHp(_bossFoodsCache, myHp, myMaxHp, P, 0f, out int cdPotIdx);
        bool stageableAtHp = eligibleAtHp && CanStageBossPotion(server, player, cdPotIdx);

        var eat = EatStep(server, player, sense, boss, now);
        if (eat.JustAteInstantPotion)
        {
            _bossLastInstantPotionAteAt = now;
            _bossRecoveryCheckAt = -99f;
        }

        AIBossTacticClient.EnsureWorld(AIPlayerSpikeMod.WorldId);
        float tacticDt = (_bossLastTickAt >= 0f && now > _bossLastTickAt) ? math.min(now - _bossLastTickAt, 1.0f) : 0f;
        _bossLastTickAt = now;
        if (_st.BossBody.ActiveTactic.Block != BossTacticBlock.None && !_st.BossBody.ActiveTactic.IsActive(now))
            _st.BossBody.ActiveTactic = default;

        int swingsBefore = _st.Swings;
        int shotsBefore = _st.Shots;
        if (hasMelee) TrackMeleeSwing(server, player, eat.Active);
        if (hasRanged) TrackBossRangedShot(server, player, eat.Active);
        bool ownAttackStarted = _st.Swings != swingsBefore || _st.Shots != shotsBefore;
        if (ownAttackStarted)
        {
            _st.BossBody.LastOwnAttackAt = now;
            _st.BossBody.OwnNoAttackElapsed = 0f;
            if (_st.BossBody.ActiveTactic.Block == BossTacticBlock.BreachFloor && _st.BossBody.ActiveTactic.IsActive(now))
                _st.BossBody.ActiveTactic.HadOwnAttack = true;
        }

        var ground = GroundNow(server, player, sense, now);
        AICombatBossRead.FillBossFrame(
            server, player, sense, boss, spec, _st.BossBody, now, _bossHazards,
            out int hazCount, out bool hasPriority, out var priority, out Entity priorityEntity, out var frame,
            !hasRanged && hasMelee, in wCtx, shootMax, wantMeleePrimaryNow);

        if (!_bossFrameDiagLogged)
        {
            _bossFrameDiagLogged = true;
            string snakeDiag = "";
            try
            {
                if (em.Exists(boss.E) && em.HasComponent<SnakeMovementStateCD>(boss.E))
                {
                    float distSq = em.GetComponentData<SnakeMovementStateCD>(boss.E).distanceSqAllowedToMoveAwayFromCombatStartPosition;
                    snakeDiag = $" snakeDistSq={distSq:F1}";
                }
            }
            catch { }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss spec fight=#{_st.FightN} boss={boss.Name} specR={frame.Spec.ResetRadius:F1}/{frame.Spec.SafeRadius:F1}{snakeDiag}");
        }

        AICombatBossRead.OnBossFrame(boss.Id, boss.E, in frame, effBossDist);

        frame.HpFrac = hpFrac;
        frame.WantEatNow = eat.Active || (hpFrac <= AICombatBoss.HealPriorityHpFrac && _bossWantEatCache);
        bool drinkingInstant = eat.Active && _ceStage == 1 && _ceIsInstantPotion;
        bool bossEmergSettle = (drinkingInstant && potCdNow <= AICombatBoss.PotionCooldownBlockSeconds)
            || (now - _bossLastInstantPotionAteAt < P.BuffReadSeconds)
            || _st.IsInBossPotionSettle(now, P.BuffReadSeconds);
        bool readyAtHp = eligibleAtHp && potCdNow <= AICombatBoss.PotionCooldownBlockSeconds;
        var emergBlock = BossEmergencyBlockKind.None;
        bool hasEmerg = false;
        if (readyAtHp)
        {
            if (!stageableAtHp) emergBlock = BossEmergencyBlockKind.HotbarFull;
            else if (now < _ceRetryAt) emergBlock = BossEmergencyBlockKind.EatRetryCooling;
            else hasEmerg = true;
        }
        frame.HasEmergencyRecovery = bossEmergSettle || hasEmerg;
        frame.HasStageableInstantPotionForCooldown = stageableAtHp && now >= _ceRetryAt && _bossInstantPotionsCache > 0;
        frame.EstimatedOneHitFrac = myMaxHp > 0 ? math.clamp(_bossEstimatedOneHit / (float)myMaxHp, 0f, 1f) : 0f;
        frame.HasPotionCount = true;
        frame.InstantPotionsLeft = _bossInstantPotionsCache;
        frame.PotionCooldownLeft = potCdNow;
        frame.EmergencyBlock = emergBlock;
        frame.InPotionSettle = bossEmergSettle || _st.IsInPotionSettle(now);
        int bossDownedAllies = -1;
        bool downedAlliesObserved = false;
        if (P.Retreat.AllyDown >= 1)
        {
            float allyRadius = math.max(frame.Spec.ResetRadius + 12f, 32f);
            var arenaTile = new int2((int)math.round(frame.ArenaX), (int)math.round(frame.ArenaY));
            var bossTracker = AICombatBossRead.BossAllyDownTrackerFor(boss.Id, arenaTile, boss.E, out int attemptSeq);
            bossDownedAllies = SampleDownedAllies(server, player, boss.Pos, allyRadius, bossTracker, attemptSeq, now);
            downedAlliesObserved = true;
        }
        frame.DownedAllies = bossDownedAllies;
        frame.DownedAlliesObserved = downedAlliesObserved;
        frame.ConsecutiveDowns = AICombatBossRead.GetAttemptDowns(boss.Id, _bossArenaTile, boss.E);
        bool arenaBoundNow = AICombatBoss.IsArenaBound(in frame);
        bool inArena = arenaBoundNow
            ? math.distance(sense.Me.xz, new float2(frame.ArenaX, frame.ArenaY)) <= frame.Spec.ResetRadius
            : effBossDist <= frame.Spec.SenseRange;
        AICombatBossRead.UpdateActiveBossStatus(
            boss.Id, boss.Name ?? boss.Id.ToString(), boss.E, boss.Hp,
            _bossMaxHp > 0 ? _bossMaxHp : boss.Hp,
            _bossInstantPotionsCache, frame.ConsecutiveDowns, _bossAllowSource,
            inArena, _bossArenaTile, _st.FightN, now);
        frame.HasRanged = hasRanged;
        frame.HasMelee = hasMelee;
        frame.ShootMax = shootMax;
        frame.MeleeEffDps = meleeEffDps;
        frame.RangedEffDps = rangedEffDps;
        frame.FrameDamageFrac = (sense.Drop > 0 && myMaxHp > 0) ? (float)sense.Drop / myMaxHp : 0f;
        frame.FrameHitCount = sense.Drop > 0 ? 1 : 0;

        if (hasRanged && !frame.HasAimPoint)
        {
            var bossLine = FireNow(server, player, sense, boss, now);
            frame.BossLineOpen = bossLine.Open;
        }
        else if (!frame.HasAimPoint)
        {
            frame.BossLineOpen = !boss.Blocked;
        }
        else
        {
            frame.BossLineOpen = frame.AimLineOpen;
        }
        float2 bossAimPos = frame.HasAimPoint ? new float2(frame.AimX, frame.AimY) : boss.Pos.xz;
        float aimDistNow = math.distance(sense.Me.xz, bossAimPos);
        bool safeMeleeNow = hasMelee && AICombatBoss.IsMeleeWindow(in frame, aimDistNow);
        PrecisionChoice precision = default;
        if (AIPlanner.Precision?.Active != null && !eat.Active && !_bossHoeActive)
        {
            precision = AIPrecisionTacticClient.Tick(server, player, sense, now, "보스전", sense.Foes, false,
                now >= _bossHoeCooldownUntil, dir => ShotCost(server, player, sense, now, dir, false) == 0,
                boss, frame, !frame.Spec.HasMultiSegments && safeMeleeNow && now >= _st.BossBody.MeleeFallbackUntil);
        }
        if (precision.Code == PrecisionCode.FocusSummon || precision.Code == PrecisionCode.MarkApart)
        {
            foreach (var candidate in AICombatBossRead.PrecisionTargets)
            {
                if (precision.Target.Foe != candidate.key) continue;
                hasPriority = frame.HasPriority = true;
                priority = frame.Priority = candidate.target;
                priorityEntity = candidate.entity;
                break;
            }
        }
        else if (precision.Code == PrecisionCode.EngageMelee || precision.Code == PrecisionCode.EngageRanged)
            hasPriority = frame.HasPriority = false;
        if (hasPriority && hasRanged && priorityEntity != Entity.Null)
        {
            priority.LineOpen = BossPriorityLineOpen(server, player, sense, priorityEntity, priority.X, priority.Y, frame.BossX, frame.BossY, frame.Spec.BodyRadius, now);
            if (!hasMelee && !priority.LineOpen)
            {
                hasPriority = false;
                frame.HasPriority = false;
            }
            else
            {
                frame.Priority = priority;
            }
        }

        bool precisionSlot = false, pausePrecision = false;
        var precisionState = AIPrecisionTacticClient.Peek;
        if (precisionState != null)
        {
            var book = precisionState.Book;
            precisionSlot = book.HasPending || book.HasActiveLatch(now);
            if (precisionSlot && !precisionState.BossSlot)
            {
                AIBossTacticClient.AbortForCurrent();
                _st.BossBody.ActiveTactic = default;
            }
            precisionState.BossSlot = precisionSlot;
            bool deliberate = precision.Code == PrecisionCode.MoveSpot || precision.Code == PrecisionCode.HoldSpot
                || precision.Code == PrecisionCode.HoeHazard || _precisionHoeActive;
            if (!deliberate) precisionState.PauseSince = -1f;
            else if (precisionState.PauseSince < 0) precisionState.PauseSince = now;
            pausePrecision = book.HasPending || (deliberate && now - precisionState.PauseSince < 2.8f);
        }
        var precisionBlock = precision.Code == PrecisionCode.EngageMelee ? BossTacticBlock.MeleePath
            : precision.Code == PrecisionCode.EngageRanged ? BossTacticBlock.RangedLock
            : hasPriority && (precision.Code == PrecisionCode.FocusSummon || precision.Code == PrecisionCode.MarkApart)
                ? BossTacticBlock.PriorityClear : BossTacticBlock.None;
        if (precisionBlock != BossTacticBlock.None && precisionState.Book.HasActiveLatch(now))
        {
            if (_st.BossBody.ActiveTactic.Block != precisionBlock || !_st.BossBody.ActiveTactic.IsActive(now))
                ApplyBossTacticBlock(precisionBlock, precisionState.Book.Until - now, false, -1, now,
                    precisionBlock == BossTacticBlock.PriorityClear ? priority.Dist : aimDistNow);
        }
        else if (_st.BossBody.ActiveTactic.AskId == -1) _st.BossBody.ActiveTactic = default;
        frame.ActiveBlock = _st.BossBody.ActiveTactic.Block;

        var bo = AICombatBoss.Step(frame, ground, _st.BossBody, P);
        _st.Dodging = bo.Action == BossAction.EvadeHazard;
        bool healEvade = bo.Action == BossAction.EvadeAndHeal;
        if (bo.Action == BossAction.Retreat) AbortBossHoe(server, player, "retreat");
        else if (bo.IsPotionCooldownHold) AbortBossHoe(server, player, "potion-cd-hold");
        else if (bo.IsHardHazardEvade) AbortBossHoe(server, player, "hard-hazard");
        else if (eat.Active) AbortBossHoe(server, player, "eat");
        else if ((_st.Dodging || healEvade) && _precisionHoeActive) AbortBossHoe(server, player, "precision-evade");

        bool handReady = false;
        bool recoilOk = true;
        float2 rangedTargetPos = bossAimPos;
        float2 rangedAimVec = float2.zero;
        if (!eat.Active)
        {
            if (bo.UseRanged && hasRanged)
            {
                handReady = AIBody.HeldHotbarSlot(em, player) == _st.RangedSlot;
                rangedTargetPos = bo.TargetPriority ? new float2(priority.X, priority.Y) : bossAimPos;
                rangedAimVec = rangedTargetPos - sense.Me.xz;
                recoilOk = AICombatFire.RecoilClear(ground, sense.Me.x, sense.Me.z, rangedAimVec.x, rangedAimVec.y, _st.RangedRecoil, P);
            }
            else if (hasMelee)
            {
                handReady = AIBody.HeldHotbarSlot(em, player) == _st.MeleeSlot;
            }
        }
        bool actualAttack = !eat.Active && bo.WantAttack && handReady && (!bo.UseRanged || recoilOk);

        if (bo.Action == BossAction.AttackPriority && hasPriority && priorityEntity != Entity.Null)
            AICombatBoss.UpdatePriorityStall(_st.BossBody, priorityEntity.Index, priority.Dist, actualAttack, now);
        else
            AICombatBoss.ClearPriorityStall(_st.BossBody);

        bool hpProgress = _bossPrevHp >= 0 && boss.Hp < _bossPrevHp;
        if (hpProgress) _bossPrevHp = boss.Hp;
        else if (_bossPrevHp < 0) _bossPrevHp = boss.Hp;

        bool arenaBound = AICombatBoss.IsArenaBound(in frame);
        float curArenaDist = arenaBound ? math.distance(sense.Me.xz, new float2(frame.ArenaX, frame.ArenaY)) : 0f;
        float goalDistNow = bo.TargetPriority && hasPriority ? priority.Dist : aimDistNow;
        if (ownAttackStarted && AICombatBoss.IsFinite(goalDistNow))
            _st.BossBody.OwnBestGoalDist = goalDistNow;
        float strikeDistNow = frame.Spec.HasMultiSegments
            ? frame.Spec.MeleeMax
            : frame.Spec.BodyRadius + P.SwingReach + 0.35f;
        float weaponRangeNow = hasRanged ? shootMax : strikeDistNow;

        bool inDmgFloorNow = ground != null && ground.Built && ground.DamageFloorCount > 0 && ground.IsDamageFloorAt(sense.Me.x, sense.Me.z);
        if (bo.Action != BossAction.Retreat && !bo.IsHardHazardEvade)
        {
            bool aimLineOpenNow = frame.HasAimPoint ? frame.AimLineOpen : frame.BossLineOpen;
            if (_st.BossBody.ActiveTactic.IsActive(now))
            {
                if (_st.BossBody.ActiveTactic.Block == BossTacticBlock.PriorityClear)
                {
                    if (hasPriority || frame.ArenaAttackableAddCount > 0)
                    {
                        _st.BossBody.ActiveTactic.ZeroPrioSince = -1f;
                    }
                    else if (_st.BossBody.ActiveTactic.ZeroPrioSince < 0f)
                    {
                        _st.BossBody.ActiveTactic.ZeroPrioSince = now;
                    }
                    else if (now - _st.BossBody.ActiveTactic.ZeroPrioSince >= 1.5f)
                    {
                        _st.BossBody.ActiveTactic = default;
                    }
                }
                else if (_st.BossBody.ActiveTactic.Block == BossTacticBlock.BreachFloor)
                {
                    bool rangedReady = bo.UseRanged && !bo.TargetPriority && actualAttack && !inDmgFloorNow && hasRanged && aimDistNow <= shootMax && aimLineOpenNow;
                    if (rangedReady
                        || (_st.BossBody.ActiveTactic.HadOwnAttack
                            && now - _st.BossBody.ActiveTactic.StartedAt >= 2.0f
                            && goalDistNow <= weaponRangeNow + 0.25f))
                    {
                        _st.BossBody.ActiveTactic = default;
                    }
                }
            }

            bool invulnOrHeal = frame.PhaseInvulnerable || frame.WantEatNow || eat.Active || bo.IsPotionCooldownHold;
            bool lineBlocked = (bo.Action == BossAction.AttackPriority && actualAttack)
                ? false
                : !aimLineOpenNow;
            bool hitMeRecent = AICombatBossRead.BossHitMeRecently(boss.E, now);
            float enterR = AICombatBoss.ComputeProactiveEnterRadius(in frame.Spec, shootMax);
            bool outOfRangeNow = AICombatBoss.IsOutsideProactiveRange(arenaBound, curArenaDist, frame.Spec.SafeRadius, enterR, goalDistNow, weaponRangeNow);
            bool meleeFbNow = now < _st.BossBody.MeleeFallbackUntil;
            BossPathSummary curPath = bo.PathSummary.Found ? bo.PathSummary : _st.BossBody.LastPathSummary;
            byte allowedMask = AICombatBossTactic.ComputeAllowedMask(
                outOfRangeNow, boss.DirectTargetsMe, hitMeRecent, in curPath, inDmgFloorNow,
                hasMelee, frame.Spec.HasMultiSegments, safeMeleeNow, meleeFbNow,
                hasRanged, hasPriority, frame.ArenaAttackableAddCount);

            if (!precisionSlot && AIBossTacticClient.Poll(boss.E, _st.FightN, allowedMask, now,
                out var pollOutcome, out var pollBlock, out int pollHoldSec, out var pollTrigger,
                out int pollAskId, out _))
            {
                if (pollOutcome == BossTacticBook.ReplyOutcome.Accepted)
                {
                    if (AICombatBossTactic.RevalidateReplyBlock(
                        pollBlock, pollTrigger, allowedMask, now, _st.BossBody.LastOwnAttackAt))
                    {
                        if (pollBlock == BossTacticBlock.GlobalApproach)
                            return ExitBossToGlobalApproach(em, boss, effBossDist, now, fromStall: false, "전술 판정: 외곽 전역 접근 복귀");
                        if (pollBlock == BossTacticBlock.Retreat)
                            return TriggerBossRetreat(server, player, sense, boss, "전술 판정: 보스전 철수", now);
                        ApplyBossTacticBlock(pollBlock, pollHoldSec, fromBridge: true, pollAskId, now, goalDistNow);
                    }
                }
                else if (pollOutcome == BossTacticBook.ReplyOutcome.FailedFallback)
                {
                    bool recentlyAttacked = pollTrigger != BossTacticTrigger.ModeFlap
                        && now - _st.BossBody.LastOwnAttackAt < 1.5f;
                    if (!recentlyAttacked)
                    {
                        var fbBlock = AICombatBossTactic.PickFallbackBlock(
                            pollTrigger, allowedMask,
                            hasPriority ? priority.Kind : BossPriorityKind.None,
                            frame.ArenaAttackableAddCount,
                            aimLineOpenNow,
                            aimDistNow, shootMax, wantMeleePrimaryNow, in curPath, outOfRangeNow);
                        AIBossTacticClient.NoteFallbackUsed(now);
                        if (fbBlock == BossTacticBlock.GlobalApproach)
                            return ExitBossToGlobalApproach(em, boss, effBossDist, now, fromStall: false, "폴백 전술: 외곽 전역 접근 복귀");
                        if (fbBlock != BossTacticBlock.None)
                            ApplyBossTacticBlock(fbBlock, BossTacticBook.FallbackHoldSeconds, fromBridge: false, askId: 0, now, goalDistNow);
                    }
                }
            }

            bool pauseStallTimers = pausePrecision || AICombatBoss.ShouldPauseStallTimers(
                _st.BossBody,
                AIBossTacticClient.HasPendingForCurrent(),
                AIBossTacticClient.PendingAskIdForCurrent(),
                now);
            if (AICombatBoss.CheckStall(now, curArenaDist, frame.Spec.SafeRadius, bo.AllWaysBlocked, hpProgress, invulnOrHeal, lineBlocked, pauseStallTimers, _st.BossBody, out BossStallKind stallKind, out string stallWhy))
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss stall exit fight=#{_st.FightN} {boss.Name}: kind={stallKind} {stallWhy} arenaDist={curArenaDist:F1} safeR={frame.Spec.SafeRadius:F1}");
                if (stallKind == BossStallKind.OutsideApproach
                    && !boss.DirectTargetsMe
                    && !hitMeRecent)
                {
                    return ExitBossToGlobalApproach(em, boss, effBossDist, now, fromStall: true, "보스방 밖 접근 정체 — 이동 복귀");
                }
                AICombatBossRead.OnBossStallExit(em, boss.Id, boss.E, effBossDist, now);
                try
                {
                    if (AIBossHunt.IsHuntTarget(boss.Id, boss.Pos))
                        AIBossHunt.NotifyBossRetreat(boss.Id, boss.Pos, "보스 접근 정체 — " + stallWhy);
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("boss stall retreat notify failed", e); }
                ResetBossTargetState();
                _st.BossAllowed = false;
                _st.BossAllowNoGrace = false;
                _st.BossAllowGraceUntil = -1f;
                _st.BossAllowedId = -1;
                AICombatBossRead.MarkApproachBlocked(boss.E, now);
                return Leave(server, player, sense, boss, "보스 접근 정체 — " + stallWhy, now, bossRetreat: true);
            }

            if (invulnOrHeal)
            {
                if (AICombatBoss.IsFinite(goalDistNow)) _st.BossBody.OwnBestGoalDist = goalDistNow;
            }
            else
            {
                bool safeMeleeForCurrent = bo.TargetPriority
                    ? hasMelee && AICombatBoss.IsMeleeWindowForPriority(in frame, aimDistNow) : safeMeleeNow;
                bool waitingMeleeWindow = !safeMeleeForCurrent && !bo.UseRanged;
                AICombatBoss.UpdateOwnAttackProgress(_st.BossBody, now, tacticDt, goalDistNow, ownAttackStarted, pauseNoAttack: waitingMeleeWindow || _bossHoeActive || pausePrecision);
                if (!precisionSlot && !_st.BossBody.ActiveTactic.IsActive(now) && !AIBossTacticClient.HasPendingForCurrent())
                {
                    var trig = AICombatBoss.EvaluateTacticTrigger(_st.BossBody, now, curArenaDist, frame.Spec.SafeRadius, goalDistNow, weaponRangeNow, enterR, arenaBound);
                    if (trig != BossTacticTrigger.None)
                    {
                        if (AIBossTacticClient.CanAskBridge(now))
                        {
                            int bossHpPct = _bossMaxHp > 0 ? (int)math.clamp(math.round(boss.Hp * 100f / _bossMaxHp), 0f, 100f) : 100;
                            var snap = new BossTacticSnapshot
                            {
                                Member = AIAgent.Cur?.Id ?? "claude",
                                World = AIPlayerSpikeMod.WorldId ?? "",
                                FightN = _st.FightN,
                                Trigger = trig,
                                BossName = boss.Name ?? boss.Id.ToString(),
                                BossDist = effBossDist,
                                ArenaDist = curArenaDist,
                                SafeR = frame.Spec.SafeRadius,
                                BossHpPct = bossHpPct,
                                LineOpen = aimLineOpenNow,
                                TargetsMe = boss.DirectTargetsMe,
                                HitMeRecent = hitMeRecent,
                                Enraged = frame.BossEnraged,
                                MeHpPct = (int)math.clamp(math.round(hpFrac * 100f), 0f, 100f),
                                Potions = _bossInstantPotionsCache,
                                HasMelee = hasMelee,
                                HasRanged = hasRanged,
                                UsingRanged = bo.UseRanged,
                                MeleeDps = (int)math.round(meleeEffDps),
                                RangedDps = (int)math.round(rangedEffDps),
                                ShootMax = shootMax,
                                InDmgFloor = inDmgFloorNow,
                                MeleeFallback = meleeFbNow,
                                Path = curPath,
                                Allies = frame.ArenaAllyCount,
                                DownedAlliesObserved = frame.DownedAlliesObserved,
                                DownedAllies = frame.DownedAllies,
                                Adds = frame.ArenaAddCount,
                                PrioKind = hasPriority ? priority.Kind : BossPriorityKind.None,
                                PrioDist = hasPriority ? priority.Dist : 0f,
                                NoAttackSec = _st.BossBody.OwnNoAttackElapsed,
                                WeaponFlips3s = AICombatBoss.CountRecentWeaponFlips(_st.BossBody, now),
                                DmgEvades3s = AICombatBoss.CountRecentDmgEvades(_st.BossBody, now),
                                AllowedMask = allowedMask,
                            };
                            AIBossTacticClient.TryRequest(boss.E, _st.FightN, trig, allowedMask, in snap, now);
                        }
                        else if (AIBossTacticClient.CanUseFallback(now))
                        {
                            var fbBlock = AICombatBossTactic.PickFallbackBlock(
                                trig, allowedMask,
                                hasPriority ? priority.Kind : BossPriorityKind.None,
                                frame.ArenaAttackableAddCount,
                                aimLineOpenNow,
                                aimDistNow, shootMax, wantMeleePrimaryNow, in curPath, outOfRangeNow);
                            AIBossTacticClient.NoteFallbackUsed(now);
                            if (fbBlock == BossTacticBlock.GlobalApproach)
                                return ExitBossToGlobalApproach(em, boss, effBossDist, now, fromStall: false, "폴백 전술: 외곽 전역 접근 복귀");
                            if (fbBlock != BossTacticBlock.None)
                                ApplyBossTacticBlock(fbBlock, BossTacticBook.FallbackHoldSeconds, fromBridge: false, askId: 0, now, goalDistNow);
                        }
                    }
                }
            }
        }
        else if (bo.IsHardHazardEvade)
        {
            _st.BossBody.LastStallTickAt = now;
        }

        int prioId = bo.TargetPriority && priorityEntity != Entity.Null ? priorityEntity.Index : -1;
        bool fbNow = now < _st.BossBody.MeleeFallbackUntil;
        bool hardEvadeNow = bo.Action == BossAction.EvadeHazard && bo.IsHardHazardEvade;
        bool softEvadeNow = bo.Action == BossAction.EvadeHazard && !bo.IsHardHazardEvade;
        bool hardEvadeChanged = hardEvadeNow != _bossLastHardEvade;
        bool softEvadeChanged = softEvadeNow != _bossLastSoftEvade;
        bool actionChanged = bo.Action != _bossSaid;
        if (actionChanged || hardEvadeChanged || softEvadeChanged)
        {
            bool majorShift = hardEvadeNow || bo.Action == BossAction.Retreat || _bossLastHardEvade;
            _bossSaid = bo.Action;
            _bossLastHardEvade = hardEvadeNow;
            _bossLastSoftEvade = softEvadeNow;
            if (majorShift) { _turn = 0; StopWalk(); ClearWalkFlags(); }
            else if (softEvadeChanged) { _wk.Turn = 0; }
            if (actionChanged) _st.Stance = "보스전: " + bo.Action;
        }

        if (bo.Action == BossAction.Retreat)
        {
            _bossLogAt = now;
            _bossLastLoggedRanged = bo.UseRanged;
            _bossLastLoggedPrioId = prioId;
            _bossLastLoggedFb = fbNow;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss fight=#{_st.FightN} action={bo.Action} why='{bo.Why}' boss={boss.Name} d={boss.Dist:F1} haz={hazCount} hp={myHp}/{myMaxHp} bossHp={boss.Hp} ranged={(bo.UseRanged ? 1 : 0)} prio={(bo.TargetPriority ? 1 : 0)} pKind={priority.Kind} pId={prioId} wantAtk={(bo.WantAttack ? 1 : 0)} handReady=0 moveZero={(bo.MoveX == 0f && bo.MoveY == 0f ? 1 : 0)} mDps={frame.MeleeEffDps:F0} rDps={frame.RangedEffDps:F0} fb={(fbNow ? 1 : 0)}");
            return TriggerBossRetreat(server, player, sense, boss, bo.Why, now);
        }

        var bi = BodyInput.Idle;
        float2 face = new float2(bo.FaceX, bo.FaceY);
        if (math.lengthsq(face) < 1e-6f) face = AIBody.DirTo(sense.Me, bossAimPos);
        bi.face = face;

        float arenaMax = math.max(frame.Spec.SafeRadius, frame.Spec.ResetRadius - 0.5f);
        float2 want = new float2(bo.MoveX, bo.MoveY);
        bool inHazard = AICombatBoss.CountHazardsAt(sense.Me.x, sense.Me.z, _bossHazards, hazCount) > 0;
        bool allowOutwardEscape = (bo.Action == BossAction.EvadeHazard && (inHazard || inDmgFloorNow)) || bo.IsLocalDetour;
        BossTacticBlock activeBlock = _st.BossBody.ActiveTactic.Block;
        bool strictNoDmg = !inHazard && !inDmgFloorNow && !bo.IsHardHazardEvade
            && activeBlock == BossTacticBlock.RangedLock;
        bool avoidDmgFloor = ground != null && ground.Built && ground.DamageFloorCount > 0 && !inHazard && (strictNoDmg || !bo.AllowDamageFloorStep);
        if (math.lengthsq(want) > 1e-6f) bi.move = WalkBoss(server, player, sense, want, now, arenaBound, new float2(frame.ArenaX, frame.ArenaY), arenaMax, allowOutwardEscape: allowOutwardEscape, avoidDamageFloor: avoidDmgFloor, strictNoDamageFloor: strictNoDmg, hazards: _bossHazards, hazardCount: hazCount);
        else StopWalk();
        bool hoeOwned = false;
        if (eat.Active)
        {
            bi.slot = eat.Slot;
            bi.secondary = eat.Secondary;
            bi.primary = false;
        }
        else if (hardEvadeNow || bo.IsPotionCooldownHold || ((_st.Dodging || healEvade) && precisionState != null))
        {
            bi.slot = _st.WeaponSlot;
        }
        else if (_bossHoeActive
            || (precision.Code == PrecisionCode.HoeHazard && TryStartPrecisionHoe(server, player, sense, precision.Target.Tile,
                false, hpFrac, P.Retreat.HpFracThreshold, now))
            || (!PrecisionChoicePacker.IsMovementCode(precision.Code) && precision.Code != PrecisionCode.HoeHazard
                && TryStartBossHoe(server, player, sense, in bo, in frame, want, eat.Active, now, P)))
        {
            hoeOwned = true;
            TickBossHoe(server, player, sense, now, ref bi);
        }
        else if (bo.UseRanged && hasRanged)
        {
            _st.Ranged = true;
            bi.slot = _st.RangedSlot;
            bi.primary = actualAttack;
            if (bi.primary)
            {
                bi.face = math.normalizesafe(rangedAimVec, bi.face);
                bi.aim = true;
                bi.hasPoint = true;
                bi.point = rangedTargetPos;
            }
        }
        else if (hasMelee)
        {
            _st.Ranged = false;
            bi.slot = _st.MeleeSlot;
            bi.primary = actualAttack;
            if (bi.primary && frame.HasAimPoint && !bo.TargetPriority)
                bi.face = math.normalizesafe(bossAimPos - sense.Me.xz, bi.face);
        }

        if (!hoeOwned && !eat.Active && !_st.Dodging && !healEvade && !bo.IsHardHazardEvade && !bo.IsPotionCooldownHold)
            PrecisionMove(server, player, sense, now, precision, ref bi, true, frame);
        bool moveZero = math.lengthsq(bi.move) < 1e-6f;
        RecordBossMetrics(in bo, now, moveZero, hoeOwned, activeBlock);
        bool rangedChanged = bo.UseRanged != _bossLastLoggedRanged;
        bool prioChanged = prioId != _bossLastLoggedPrioId;
        bool fbChanged = fbNow != _bossLastLoggedFb;
        if (actionChanged || (now - _bossLogAt >= 0.5f && (rangedChanged || prioChanged || fbChanged)))
        {
            _bossLogAt = now;
            _bossLastLoggedRanged = bo.UseRanged;
            _bossLastLoggedPrioId = prioId;
            _bossLastLoggedFb = fbNow;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss fight=#{_st.FightN} action={bo.Action} why='{bo.Why}' boss={boss.Name} d={boss.Dist:F1} haz={hazCount} hp={myHp}/{myMaxHp} bossHp={boss.Hp} ranged={(bo.UseRanged ? 1 : 0)} prio={(bo.TargetPriority ? 1 : 0)} pKind={priority.Kind} pId={prioId} wantAtk={(bo.WantAttack ? 1 : 0)} handReady={(handReady ? 1 : 0)} moveZero={(moveZero ? 1 : 0)} mDps={frame.MeleeEffDps:F0} rDps={frame.RangedEffDps:F0} fb={(fbNow ? 1 : 0)}");
        }

        return bi;
    }

    private bool BossPriorityLineOpen(World server, Entity player, AICombatSense.Reads sense, Entity targetEntity, float targetX, float targetY, float bossX, float bossY, float bossBodyRadius, float now)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        int mx = AICombatFire.CellOf(sense.Me.x), my = AICombatFire.CellOf(sense.Me.z);
        int px = AICombatFire.CellOf(targetX), py = AICombatFire.CellOf(targetY);
        if (!(targetEntity == _bossPrioLineEntity && now - _bossPrioLineAt < P.FireLineSeconds
            && mx == _bossPrioMeX && my == _bossPrioMeY && px == _bossPrioX && py == _bossPrioY))
        {
            var line = FireLineToPoint(server, player, sense, targetEntity, targetX, targetY, _st.Fire, now, sense.Me.x, sense.Me.z);
            _bossPrioLineOpen = line.Open && !line.EnemyBetween;
            _bossPrioLineEntity = targetEntity;
            _bossPrioLineAt = now;
            _bossPrioMeX = mx; _bossPrioMeY = my; _bossPrioX = px; _bossPrioY = py;
        }
        if (!_bossPrioLineOpen) return false;
        return !AICombatBoss.IsBlockedByBossBody(sense.Me.x, sense.Me.z, targetX, targetY, bossX, bossY, bossBodyRadius);
    }

    private AICombatSense.Foe FindNextAllowedBoss(
        World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, Entity exclude, float now,
        out bool usesGrace, out float hostGraceUntil, out BossAllowSource allowSource)
    {
        usesGrace = false;
        hostGraceUntil = -1f;
        allowSource = BossAllowSource.None;
        bool CanSwitchTo(AICombatSense.Foe cand)
        {
            if (exclude == Entity.Null) return true;
            float d = AICombatBossRead.EffectiveBossDist(server.EntityManager, cand.E, cand.Id, sense.Me, cand.Pos, cand.Dist);
            return AICombatBossRead.CanEnterBossProactive(server, player, cand.E, cand.Id, cand.Pos, d, cand.DirectTargetsMe, AICombatBossRead.BossHitMeRecently(cand.E, now));
        }
        var held = AIBrain.CombatScriptHeld;
        if (held != Entity.Null && held != exclude && sense.By.TryGetValue(held, out var hf) && hf.Hp > 0
            && AICombatBoss.IsSupported((int)hf.Id) && AICombatBossRead.IsBossAllowed(server, hf.E, hf.Id, hf.Pos, out usesGrace, out hostGraceUntil, out allowSource)
            && CanSwitchTo(hf))
            return hf;
        if (target != null && target.E != exclude && target.Hp > 0 && AICombatBoss.IsSupported((int)target.Id)
            && AICombatBossRead.IsBossAllowed(server, target.E, target.Id, target.Pos, out usesGrace, out hostGraceUntil, out allowSource)
            && CanSwitchTo(target))
            return target;
        AICombatSense.Foe best = null;
        float bestDist = float.MaxValue;
        bool bestGrace = false;
        float bestGraceUntil = -1f;
        BossAllowSource bestSource = BossAllowSource.None;
        foreach (var kv in sense.By)
        {
            var f = kv.Value;
            if (f == null || f.E == exclude || f.Hp <= 0 || !AICombatBoss.IsSupported((int)f.Id)) continue;
            if (f.Dist >= bestDist) continue;
            if (!AICombatBossRead.IsBossAllowed(server, f.E, f.Id, f.Pos, out bool ug, out float gu, out BossAllowSource src)) continue;
            if (!CanSwitchTo(f)) continue;
            best = f;
            bestDist = f.Dist;
            bestGrace = ug;
            bestGraceUntil = gu;
            bestSource = src;
        }
        usesGrace = bestGrace;
        hostGraceUntil = bestGraceUntil;
        allowSource = bestSource;
        return best;
    }

    private void CommitBossSwitchTarget(AICombatSense.Foe next, BossAllowSource allowSource)
    {
        if (next == null) return;
        _st.BossAllowedId = next.E.Index;
        _bossAllowSource = allowSource;
        AIBrain.CombatScriptSetHeldBoss(next.E);
        AIBrain.CombatScriptNoteBossAllowSource(next.E.Index, allowSource);
    }

    private AICombatSense.Foe ResolveBossFoe(
        World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now,
        out bool allowChecked, out bool allowed, out bool usesGrace, out float hostGraceUntil, out BossAllowSource allowSource)
    {
        allowChecked = false;
        allowed = false;
        usesGrace = false;
        hostGraceUntil = -1f;
        allowSource = BossAllowSource.None;
        if (sense == null) return null;
        if (_bossEntity != Entity.Null)
        {
            bool targetMismatch = _st.BossAllowedId >= 0 && _bossEntity.Index != _st.BossAllowedId;
            if (sense.By.TryGetValue(_bossEntity, out var cur) && cur.Hp > 0 && AICombatBoss.IsSupported((int)cur.Id))
            {
                bool curAllowed = !targetMismatch && AICombatBossRead.IsBossAllowed(server, cur.E, cur.Id, cur.Pos, out usesGrace, out hostGraceUntil, out allowSource);
                if (curAllowed)
                {
                    allowChecked = true;
                    allowed = true;
                    return cur;
                }
                var alt = FindNextAllowedBoss(server, player, sense, target, exclude: _bossEntity, now, out usesGrace, out hostGraceUntil, out allowSource);
                if (alt != null)
                {
                    ResetBossTargetState();
                    CommitBossSwitchTarget(alt, allowSource);
                    allowChecked = true;
                    allowed = true;
                    return alt;
                }
                if (!targetMismatch)
                {
                    allowChecked = true;
                    allowed = false;
                    return cur;
                }
                ResetBossTargetState();
                return null;
            }
            var nextAllowed = FindNextAllowedBoss(server, player, sense, target, exclude: _bossEntity, now, out usesGrace, out hostGraceUntil, out allowSource);
            if (_bossSawAlive)
            {
                if (nextAllowed == null) return null;
                HandleBossGone(server, player, server.EntityManager, now, preserveAllowedForSwitch: true);
                CommitBossSwitchTarget(nextAllowed, allowSource);
                allowChecked = true;
                allowed = true;
                return nextAllowed;
            }
            ResetBossTargetState();
            if (nextAllowed != null)
            {
                CommitBossSwitchTarget(nextAllowed, allowSource);
                allowChecked = true;
                allowed = true;
            }
            return nextAllowed;
        }
        var picked = FindNextAllowedBoss(server, player, sense, target, exclude: Entity.Null, now, out usesGrace, out hostGraceUntil, out allowSource);
        if (picked != null)
        {
            CommitBossSwitchTarget(picked, allowSource);
            allowChecked = true;
            allowed = true;
        }
        return picked;
    }

    // Maintains boss combat hotbar slots, prioritizing the higher effective-DPS primary weapon when both sit in the bag.
    private void MaintainBossWeapons(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe boss, in BossSpec spec, float now)
    {
        if (_st.MeleeSlot >= 10 && _st.RangedSlot >= 10)
        {
            var bagCtx = AICombatArms.ReadBossWeaponContext(server, player, _st.MeleeSlot, _st.RangedSlot, now);
            var bagRed = AICombatArms.ReductionOf(server, boss);
            float mDps = bagCtx.MeleeWorking
                ? AICombatFacts.EffectiveDps(bagCtx.MeleeBaseDmg, bagCtx.MeleeCooldown, ranged: false, bagCtx.MeleeIsMiningTool, isBoss: true, in bagCtx.Effects, bagRed.HasReduction, bagRed.Reduction, bagRed.MaxPerHit, bagRed.MinPerHit)
                : 0f;
            float rDps = bagCtx.RangedWorking
                ? AICombatFacts.EffectiveDps(bagCtx.RangedBaseDmg, bagCtx.RangedCooldown, ranged: true, isMiningTool: false, isBoss: true, in bagCtx.Effects, bagRed.HasReduction, bagRed.Reduction, bagRed.MaxPerHit, bagRed.MinPerHit)
                : 0f;
            bool meleePrimaryBag = !spec.HasMultiSegments && mDps > 0f && (rDps <= 0f || mDps >= rDps * AICombatBoss.MeleeOverRangedDpsRatio);
            if (!meleePrimaryBag)
            {
                if (_ceStage == 1) return;
                MaintainBossRangedSlot(server, player, boss, now);
                KeepWeapon(server, player, boss, now);
                return;
            }
        }

        KeepWeapon(server, player, boss, now);
        if (_ceStage == 1) return;
        MaintainBossRangedSlot(server, player, boss, now);
    }

    // Moves and refreshes the boss ranged slot without overwriting _st.Ranged, replacing broken/worn weapons immediately.
    private void MaintainBossRangedSlot(World server, Entity player, AICombatSense.Foe boss, float now)
    {
        var P = CombatScriptParams.Default;

        if (_st.RangedSlot >= 10)
        {
            int s = _st.RangedSlot;
            int h = AICombatArms.ToHotbar(server, player, s, _st.MeleeSlot, -1, out string swap);
            if (h >= 0 && h < 10)
            {
                _st.RangedSlot = h;
                var movedArm = AICombatArms.RangedAt(server, player, h);
                _st.RangedRecoil = movedArm.Read ? movedArm.Recoil : 0f;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=boss-bag ranged slot{s}->slot{h} ({swap})");
            }
            else
            {
                _st.RangedSlot = -1;
                _st.RangedRecoil = 0f;
            }
            return;
        }

        int curSlot = _st.RangedSlot;
        string why = "boss-find";
        if (curSlot >= 0 && curSlot < 10)
        {
            var curArm = AICombatArms.RangedAt(server, player, curSlot);
            string bad = "";
            bool ok = AICombatFire.RangedOk(in curArm, out bad);
            bool worn = ok && AICombatFire.Worn(in curArm, P);
            if (ok && !worn)
            {
                _st.RangedRecoil = curArm.Recoil;
                return;
            }
            why = worn ? $"durability:{curArm.Durability}" : "gone:" + bad;
            _bossWeaponCheckAt = now;
        }
        else
        {
            if (now - _bossWeaponCheckAt < P.RuleSeconds) return;
            _bossWeaponCheckAt = now;
        }

        int replaceSlot = (curSlot >= 0 && curSlot < 10) ? curSlot : -1;
        int k = AICombatArms.PickRanged(server, player, _st, why, out var nextArm, curSlot);
        if (k >= 10)
            k = AICombatArms.ToHotbar(server, player, k, _st.MeleeSlot, replaceSlot, out _);
        if (k >= 0 && k < 10)
        {
            _st.RangedSlot = k;
            _st.RangedRecoil = nextArm.Recoil;
        }
        else
        {
            _st.RangedSlot = -1;
            _st.RangedRecoil = 0f;
        }
    }

    private BodyInput TriggerBossRetreat(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe boss, string why, float now)
    {
        AbortBossHoe(server, player, "retreat");
        string reason = string.IsNullOrEmpty(why) ? "전투 지속 불가" : why;
        int2 arenaTile = _bossArenaTile;
        AICombatBossRead.ClearActiveBossStatus();
        ResetBossTargetState();
        AIBrain.CombatScriptClearHeldIfBoss(boss.E);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss retreat fight=#{_st.FightN} {boss.Name}: {reason}");
        AICombatBossRead.MarkAttemptGaveUp(boss.Id, arenaTile, now, reason, boss.E);
        AICombatBossRead.ClearAllowGrace(boss.E);
        AIBrain.CombatScriptSuppressBossFleeReport(boss.E, now);
        bool isHuntTarget = false;
        try { isHuntTarget = AIBossHunt.IsHuntTarget(boss.Id, boss.Pos); } catch { }
        if (isHuntTarget)
        {
            try { AIBossHunt.NotifyBossRetreat(boss.Id, boss.Pos, reason); } catch (Exception e) { AIPlayerSpikeMod.LogError("boss retreat notify failed", e); }
        }
        else
        {
            AIBrain.ReportCombatUpper(server, player, $"보스전 포기({boss.Name}): {reason} — 보스방에서 물러남", immediate: false);
        }
        _st.BossAllowed = false;
        _st.BossAllowNoGrace = false;
        _st.BossAllowGraceUntil = -1f;
        _st.BossAllowedId = -1;
        _st.BossFlee = true;
        if (_st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
        return Leave(server, player, sense, boss, "보스전 포기 — " + reason, now, health: true, bossRetreat: true);
    }

    private void HandleBossGone(World server, Entity player, EntityManager em, float now, bool preserveAllowedForSwitch = false)
    {
        AbortBossHoe(server, player, "boss-gone");
        if (!_bossSawAlive)
        {
            ResetBossTargetState();
            if (!preserveAllowedForSwitch)
            {
                AICombatBossRead.ClearActiveBossStatus();
                _st.BossAllowedId = -1;
            }
            return;
        }
        _bossSawAlive = false;
        bool exists = _bossEntity != Entity.Null && em.Exists(_bossEntity);
        bool despawned = _bossDespawnNoLoot || (exists && AICombatBossRead.IsDespawnNoLoot(em, _bossEntity));
        bool deadOrGone = !exists || !em.HasComponent<HealthCD>(_bossEntity) || em.GetComponentData<HealthCD>(_bossEntity).health <= 0;
        bool downedSinceSeen = AIVitals.Downs > _bossDownsAtSeen;
        float elapsed = now - _bossLastSeenAt;
        bool wasLowOrRecentCombat = _bossSeenInCombatOrDamaged && ((_bossMaxHp > 0 && _bossLastHp <= Math.Max(1, _bossMaxHp / 4)) || elapsed <= 2.0f);

        bool confirmed = AICombatBoss.IsConfirmedBossKill(
            sawAlive: true,
            entityDeadOrGone: deadOrGone,
            despawnNoLoot: despawned,
            seenInCombatOrDamaged: _bossSeenInCombatOrDamaged,
            distAtLastSeen: _bossLastDist,
            elapsedSinceSeen: elapsed,
            downedSinceSeen: downedSinceSeen,
            sameTarget: true,
            entityDestroyed: !exists,
            wasLowHpOrRecentCombat: wasLowOrRecentCombat);

        if (confirmed)
        {
            if (_st.KilledAt < 0f) _st.KilledAt = now;
            if (_st.EngageKilledAt < 0f) _st.EngageKilledAt = now;
            AICombatBossRead.ClearAttempt(_bossId, _bossArenaTile);
            AICombatBossRead.ClearAllowGrace(_bossEntity);
            AICombatBossRead.ClearApproachBlocked(_bossEntity);
            AICombatBossRead.ClearHostEngagement(_bossEntity);
            AICombatBossRead.ClearBossEntryTilesForBoss(_bossId, _bossArenaTile, _bossEntity);
            AIWayLayer.Memory.ClearBossFledNear(_bossLastPos.x, _bossLastPos.z, 35f);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss killed fight=#{_st.FightN} {_bossId} at ({_bossLastPos.x:F1},{_bossLastPos.z:F1})");
            Entity expPlayer = player != Entity.Null ? player : _bossPlayer;
            try { AIExperience.RecordConfirmedBossKill(server, expPlayer, _bossId, _bossEntity, _bossLastPos, _bossLastHp, _bossMaxHp, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("boss killed exp record failed", e); }
            try { AIBossHunt.NotifyBossKilled(_bossId, _bossLastPos); } catch (Exception e) { AIPlayerSpikeMod.LogError("boss killed notify failed", e); }
        }
        else if (despawned)
        {
            AICombatBossRead.ClearHostEngagement(_bossEntity);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss despawned (DontDropLootCD) fight=#{_st.FightN} {_bossId} — not counted as kill");
        }
        else if (deadOrGone)
        {
            AICombatBossRead.ClearHostEngagement(_bossEntity);
            if (downedSinceSeen)
                AICombatBossRead.OnBossGone(server, em, _bossId, _bossEntity, playerDied: true, _bossLastDist, now);
        }
        else if (downedSinceSeen)
        {
            AICombatBossRead.OnBossGone(server, em, _bossId, _bossEntity, playerDied: true, _bossLastDist, now);
        }
        else if (!deadOrGone)
        {
            AICombatBossRead.OnBossGone(server, em, _bossId, _bossEntity, playerDied: false, _bossLastDist, now);
        }
        ResetBossTargetState();
        if (!preserveAllowedForSwitch)
        {
            AICombatBossRead.ClearActiveBossStatus();
            _st.BossAllowed = false;
            _st.BossAllowNoGrace = false;
            _st.BossAllowGraceUntil = -1f;
            _st.BossAllowedId = -1;
        }
    }

    private void BossCleanup(World server, float now)
    {
        AbortBossHoe(server, _bossPlayer, "boss-cleanup");
        FlushBossMetrics();
        _bossHoeCooldownUntil = 0f;
        _bossStageablePotionForCdCache = false;
        _bossRecoveryCheckHp = _bossStageablePotionIndex = -1;
        _bossEstimatedOneHit = 0;
        AIBossTacticClient.AbortForCurrent();
        _st.BossBody.ClearTacticOverride();
        if (server == null || !server.IsCreated) return;
        var em = server.EntityManager;
        if (_bossSawAlive)
        {
            bool dead = !em.Exists(_bossEntity) || !em.HasComponent<HealthCD>(_bossEntity) || em.GetComponentData<HealthCD>(_bossEntity).health <= 0;
            if (dead)
            {
                HandleBossGone(server, _bossPlayer, em, now);
                return;
            }
            if (!AICombatChoices.On && _bossId != ObjectID.None && _bossEntity != Entity.Null)
            {
                bool downed = AIVitals.Downs > _bossDownsAtSeen;
                if (downed)
                    AICombatBossRead.OnBossGone(server, em, _bossId, _bossEntity, playerDied: true, _bossLastDist, now);
                else if (_bossPlayer != Entity.Null && em.Exists(_bossPlayer))
                    AICombatBossRead.OnBossCleanup(em, _bossId, _bossEntity, AIBody.Pos(server, _bossPlayer), now);
                _bossSawAlive = false;
                if (!downed) { _st.BossAllowed = false; _st.BossAllowNoGrace = false; }
                _st.BossAllowGraceUntil = -1f;
            }
        }
        else if (_bossId != ObjectID.None && _bossEntity != Entity.Null && AIVitals.Downs <= _bossDownsAtSeen)
        {
            if (!em.Exists(_bossEntity) || !em.HasComponent<HealthCD>(_bossEntity) || em.GetComponentData<HealthCD>(_bossEntity).health <= 0)
                AICombatBossRead.ClearHostEngagement(_bossEntity);
            if (_bossPlayer != Entity.Null && em.Exists(_bossPlayer))
                AICombatBossRead.OnBossCleanup(em, _bossId, _bossEntity, AIBody.Pos(server, _bossPlayer), now);
        }
    }
}
