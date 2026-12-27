// Boss combat execution body for CombatScriptSkill (arena orbit, hazard evasion, recovery, stall exit, and retreat).
using System;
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
    private bool _bossHasEmergencyRecoveryCache = true;
    private bool _bossWantEatCache;
    private float _bossAllowCheckAt = -99f;

    private Entity _bossPrioLineEntity = Entity.Null;
    private float _bossPrioLineAt = -99f;
    private int _bossPrioMeX = int.MinValue, _bossPrioMeY, _bossPrioX, _bossPrioY;
    private bool _bossPrioLineOpen;

    private void ResetBossTargetState()
    {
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
        _bossAllowCheckAt = -99f;
        _bossAllowSource = BossAllowSource.None;
        _bossPrioLineEntity = Entity.Null;
        _st.BossBody.Reset();
    }

    private BodyInput BossFight(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var P = CombatScriptParams.Default;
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
            return Leave(server, player, sense, boss, "미지원 보스 — 물러남", now, bossRetreat: true);
        }

        if (!_bossStarted)
        {
            _bossStarted = true;
            _bossPrevHp = boss.Hp;
            _st.Stance = "보스전";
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
                ResetBossTargetState();
                _st.BossAllowed = false;
                _st.BossAllowNoGrace = false;
                _st.BossAllowGraceUntil = -1f;
                _st.BossAllowedId = -1;
                AIBrain.CombatScriptClearHeldIfBoss(boss.E);
                AICombatBossRead.ClearAllowGrace(boss.E);
                if (droppedSource == BossAllowSource.AllyHunt)
                    AIBrain.CombatScriptSuppressAssistEndFleeForBoss(boss.E.Index, now);
                if (!AICombatBossRead.IsAttemptGaveUp(boss.Id, _bossArenaTile, now, out _, boss.E))
                    AICombatBossRead.ClearAttempt(boss.Id, _bossArenaTile);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss assist end fight=#{_st.FightN} {boss.Name}: leader hunt/host engagement ended (src={droppedSource})");
                if (!boss.TargetsMe && !hurt)
                {
                    StopWalk();
                    AICombatChoices.End("보스 동행 교전 종료");
                    AIBrain.SyncCombatModeOff();
                    return EndSelf(CombatSelfEnd.ModeEnded, "보스 동행 교전 종료");
                }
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

        MaintainBossWeapons(server, player, sense, boss, now);

        bool hasRanged = _st.RangedSlot >= 0 && _st.RangedSlot < 10;
        bool hasMelee = _st.MeleeSlot >= 0 && _st.MeleeSlot < 10;
        if (!hasRanged && !hasMelee)
            return TriggerBossRetreat(server, player, sense, boss, "사용 가능한 무기 없음", now);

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

        if (now - _bossRecoveryCheckAt >= P.RuleSeconds)
        {
            _bossRecoveryCheckAt = now;
            try
            {
                var foods = AICombatArms.Foods(server, player, myMaxHp, AICombatArms.HealEffectiveness(server, player));
                _bossHasEmergencyRecoveryCache = AICombatBoss.HasEmergencyRecovery(foods, myMaxHp, P);
                var eatFacts = BuildEatFacts(server, player, sense, boss, now, out _, out _, out _, out _, checkAttached: true);
                var eatCall = AICombatDecide.EatRule(eatFacts, P);
                _bossWantEatCache = eatCall.Eat || eatCall.Wait;
            }
            catch
            {
                _bossHasEmergencyRecoveryCache = false;
                _bossWantEatCache = false;
            }
        }

        var eat = EatStep(server, player, sense, boss, now);

        var ground = GroundNow(server, player, sense, now);
        AICombatBossRead.FillBossFrame(
            server, player, sense, boss, spec, _st.BossBody, now, _bossHazards,
            out int hazCount, out bool hasPriority, out var priority, out Entity priorityEntity, out var frame,
            meleeOnly: !hasRanged && hasMelee);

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
        frame.HasEmergencyRecovery = _bossHasEmergencyRecoveryCache;
        frame.ConsecutiveDowns = AICombatBossRead.GetAttemptDowns(boss.Id, _bossArenaTile, boss.E);
        frame.HasRanged = hasRanged;
        frame.HasMelee = hasMelee;
        frame.ShootMax = spec.MinRangedShootMax > 0f
            ? math.max(_st.Fire.Max(P), spec.MinRangedShootMax)
            : _st.Fire.Max(P);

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
        if (hasPriority && hasRanged)
        {
            if (!priority.IsHealingOrb && sense.By.TryGetValue(priorityEntity, out var pf))
                priority.LineOpen = BossPriorityLineOpen(server, player, sense, pf, now);
            if (!priority.IsHealingOrb && !hasMelee && !priority.LineOpen)
            {
                hasPriority = false;
                frame.HasPriority = false;
            }
            else
            {
                frame.Priority = priority;
            }
        }

        var bo = AICombatBoss.Step(frame, ground, _st.BossBody, P);
        _st.Dodging = bo.Action == BossAction.EvadeHazard;

        bool hpProgress = _bossPrevHp >= 0 && boss.Hp < _bossPrevHp;
        if (hpProgress) _bossPrevHp = boss.Hp;
        else if (_bossPrevHp < 0) _bossPrevHp = boss.Hp;

        bool arenaBound = AICombatBoss.IsArenaBound(in frame);
        if (bo.Action != BossAction.Retreat)
        {
            float curArenaDist = arenaBound ? math.distance(sense.Me.xz, new float2(frame.ArenaX, frame.ArenaY)) : 0f;
            bool invulnOrHeal = frame.PhaseInvulnerable || frame.WantEatNow || eat.Active;
            bool lineBlocked = frame.HasAimPoint ? !frame.AimLineOpen : !frame.BossLineOpen;
            if (AICombatBoss.CheckStall(now, curArenaDist, frame.Spec.SafeRadius, bo.AllWaysBlocked, hpProgress, invulnOrHeal, lineBlocked, _st.BossBody, out BossStallKind stallKind, out string stallWhy))
            {
                AICombatBossRead.OnBossStallExit(em, boss.Id, boss.E, effBossDist, now);
                ResetBossTargetState();
                _st.BossAllowed = false;
                _st.BossAllowNoGrace = false;
                _st.BossAllowGraceUntil = -1f;
                _st.BossAllowedId = -1;
                AICombatBossRead.MarkApproachBlocked(boss.E, now);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss stall exit fight=#{_st.FightN} {boss.Name}: kind={stallKind} {stallWhy} arenaDist={curArenaDist:F1} safeR={frame.Spec.SafeRadius:F1}");
                if (stallKind == BossStallKind.OutsideApproach
                    && !boss.DirectTargetsMe
                    && !AICombatBossRead.BossHitMeRecently(boss.E, now))
                {
                    AIBrain.CombatScriptClearHeldIfBoss(boss.E);
                    StopWalk();
                    AICombatChoices.End("보스방 밖 접근 정체 — 이동 복귀");
                    AIBrain.SyncCombatModeOff();
                    return EndSelf(CombatSelfEnd.ModeEnded, "보스방 밖 접근 정체 — 이동 복귀");
                }
                return Leave(server, player, sense, boss, "보스 접근 정체 — " + stallWhy, now, bossRetreat: true);
            }
        }

        if (bo.Action != _bossSaid)
        {
            bool majorShift = bo.Action == BossAction.EvadeHazard || bo.Action == BossAction.Retreat || _bossSaid == BossAction.EvadeHazard;
            _bossSaid = bo.Action;
            if (majorShift) { _turn = 0; StopWalk(); ClearWalkFlags(); }
            _st.Stance = "보스전: " + bo.Action;
            float logGap = bo.Action == BossAction.Retreat ? 0f : bo.Action == BossAction.EvadeHazard ? 0.5f : 1.0f;
            if (now - _bossLogAt >= logGap)
            {
                _bossLogAt = now;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss fight=#{_st.FightN} action={bo.Action} why='{bo.Why}' boss={boss.Name} d={boss.Dist:F1} haz={hazCount} hp={myHp}/{myMaxHp} bossHp={boss.Hp} ranged={(bo.UseRanged ? 1 : 0)} prio={(bo.TargetPriority ? 1 : 0)}");
            }
        }

        if (bo.Action == BossAction.Retreat)
            return TriggerBossRetreat(server, player, sense, boss, bo.Why, now);

        float2 bossAimPos = frame.HasAimPoint ? new float2(frame.AimX, frame.AimY) : boss.Pos.xz;

        var bi = BodyInput.Idle;
        float2 face = new float2(bo.FaceX, bo.FaceY);
        if (math.lengthsq(face) < 1e-6f) face = AIBody.DirTo(sense.Me, bossAimPos);
        bi.face = face;

        if (eat.Active)
        {
            bi.slot = eat.Slot;
            bi.secondary = eat.Secondary;
            bi.primary = false;
        }
        else if (bo.UseRanged && hasRanged)
        {
            _st.Ranged = true;
            bi.slot = _st.RangedSlot;
            bool handReady = AIBody.HeldHotbarSlot(em, player) == _st.RangedSlot;
            float2 targetPos = bo.TargetPriority ? new float2(priority.X, priority.Y) : bossAimPos;
            float2 aimVec = targetPos - sense.Me.xz;
            bool recoilOk = AICombatFire.RecoilClear(ground, sense.Me.x, sense.Me.z, aimVec.x, aimVec.y, _st.RangedRecoil, P);
            bi.primary = bo.WantAttack && handReady && recoilOk;
            if (bi.primary)
            {
                bi.face = math.normalizesafe(aimVec, bi.face);
                bi.aim = true;
                bi.hasPoint = true;
                bi.point = targetPos;
            }
        }
        else if (hasMelee)
        {
            _st.Ranged = false;
            bi.slot = _st.MeleeSlot;
            bool handReady = AIBody.HeldHotbarSlot(em, player) == _st.MeleeSlot;
            bi.primary = bo.WantAttack && handReady;
            if (bi.primary && frame.HasAimPoint && !bo.TargetPriority)
                bi.face = math.normalizesafe(bossAimPos - sense.Me.xz, bi.face);
        }

        if (hasMelee) TrackMeleeSwing(server, player, eat.Active);
        if (hasRanged) TrackBossRangedShot(server, player, eat.Active);

        float arenaMax = math.max(frame.Spec.SafeRadius, frame.Spec.ResetRadius - 0.5f);
        float2 want = new float2(bo.MoveX, bo.MoveY);
        bool inHazard = AICombatBoss.CountHazardsAt(sense.Me.x, sense.Me.z, _bossHazards, hazCount) > 0;
        bool allowOutwardEscape = (bo.Action == BossAction.EvadeHazard && inHazard) || bo.IsLocalDetour;
        if (math.lengthsq(want) > 1e-6f) bi.move = WalkBoss(server, player, sense, want, now, arenaBound, new float2(frame.ArenaX, frame.ArenaY), arenaMax, allowOutwardEscape: allowOutwardEscape);
        else StopWalk();

        return bi;
    }

    private bool BossPriorityLineOpen(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe pf, float now)
    {
        var P = CombatScriptParams.Default;
        int mx = AICombatFire.CellOf(sense.Me.x), my = AICombatFire.CellOf(sense.Me.z);
        int px = AICombatFire.CellOf(pf.Pos.x), py = AICombatFire.CellOf(pf.Pos.z);
        if (pf.E == _bossPrioLineEntity && now - _bossPrioLineAt < P.FireLineSeconds
            && mx == _bossPrioMeX && my == _bossPrioMeY && px == _bossPrioX && py == _bossPrioY)
            return _bossPrioLineOpen;
        _bossPrioLineOpen = FireLineOf(server, player, sense, pf, _st.Fire, now).Open;
        _bossPrioLineEntity = pf.E;
        _bossPrioLineAt = now;
        _bossPrioMeX = mx; _bossPrioMeY = my; _bossPrioX = px; _bossPrioY = py;
        return _bossPrioLineOpen;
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

    // Reuses KeepWeapon (handling auto-replaced broken weapons) and KeepRanged for boss combat slots.
    private void MaintainBossWeapons(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe boss, float now)
    {
        var P = CombatScriptParams.Default;

        KeepWeapon(server, player, boss, now);
        if (_ceStage == 1) return;

        if (_st.RangedSlot >= 0)
        {
            bool wasRanged = _st.Ranged;
            _st.Ranged = true;
            string rangedErr = KeepRanged(server, player, sense, boss, now, out _);
            if (rangedErr != null || !_st.Ranged)
            {
                _st.RangedSlot = -1;
                _st.RangedRecoil = 0f;
            }
            if (!wasRanged && _st.RangedSlot < 0) _st.Ranged = false;
        }
        else if (now - _bossWeaponCheckAt >= P.RuleSeconds)
        {
            _bossWeaponCheckAt = now;
            int k = AICombatArms.PickRanged(server, player, _st, "boss-find", out var nextArm);
            if (k >= 10) k = AICombatArms.ToHotbar(server, player, k, _st.MeleeSlot, -1, out _);
            if (k >= 0 && k < 10)
            {
                _st.RangedSlot = k;
                _st.RangedRecoil = nextArm.Recoil;
                _st.Ranged = true;
            }
        }
    }

    private BodyInput TriggerBossRetreat(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe boss, string why, float now)
    {
        string reason = string.IsNullOrEmpty(why) ? "전투 지속 불가" : why;
        int2 arenaTile = _bossArenaTile;
        ResetBossTargetState();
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
        return Leave(server, player, sense, boss, "보스전 포기 — " + reason, now, health: true, bossRetreat: true);
    }

    private void HandleBossGone(World server, Entity player, EntityManager em, float now, bool preserveAllowedForSwitch = false)
    {
        if (!_bossSawAlive)
        {
            ResetBossTargetState();
            if (!preserveAllowedForSwitch) _st.BossAllowedId = -1;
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
            _st.BossAllowed = false;
            _st.BossAllowNoGrace = false;
            _st.BossAllowGraceUntil = -1f;
            _st.BossAllowedId = -1;
        }
    }

    private void BossCleanup(World server, float now)
    {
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
