// HazardStepSkill — non-combat damage-floor step-off and optional single recovery eat skill.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public sealed class HazardStepSkill : AISkill
{
    public const string SkillKey = "hazard_step";
    public const string NameDamageFloor = "위험 바닥 비킴";
    public const string NameContHazard = "지속 피해 비킴";

    public static bool IsHazardCancelReason(string reason)
        => !string.IsNullOrEmpty(reason)
            && (reason.IndexOf(NameDamageFloor, StringComparison.Ordinal) >= 0
                || reason.IndexOf(NameContHazard, StringComparison.Ordinal) >= 0);

    private NoThreatStepState _nth;
    private CombatWalkState _wk = CombatWalkState.Initial;

    private int _eatStage;
    private int _eatSlot = -1;
    private int _eatBackSlot = -1;
    private int _eatVar;
    private int _eatCount0;
    private float _eatAt;
    private ObjectID _eatId;

    private readonly bool _passByMode;
    private readonly string _passByName;
    private readonly bool _tellStepMode;
    private readonly string _tellName;
    private readonly bool _tellBlocked;
    private readonly bool _projDodgeMode;
    private readonly bool _rangedClearMode;
    private readonly bool _contHazardMode;
    private readonly string _rangedFoeName;
    private float _passByClearSince = -1f;
    private float _passByStartAt = -1f;
    private float3 _passByStartPos;
    private float _passByLogAt = -99f;
    private int _passBySaid = -1;
    private float2 _rangedProgressPos;
    private float _rangedProgressAt = -1f;
    private int2 _rangedDest;
    private bool _rangedHasDest;
    private float _rangedPlanAt = -99f;
    private int2 _rangedPlanTile;
    private int2 _contDest;
    private float2 _contProgressPos;
    private float _contProgressAt = -1f;
    private readonly AIHazardStep.RangedCoverScratch _rangedScratch = new AIHazardStep.RangedCoverScratch();
    private readonly List<AIHazardStep.UnguardedRangedFoe> _rangedFoes = new List<AIHazardStep.UnguardedRangedFoe>(8);
    private readonly List<AIHazardStep.UnguardedRangedFoe> _rangedAllFoes = new List<AIHazardStep.UnguardedRangedFoe>(8);
    private readonly List<KeepAwayFoe> _rangedOthers = new List<KeepAwayFoe>(8);

    internal bool IsPassByMode => _passByMode;
    internal bool IsTellStepMode => _tellStepMode;
    internal bool IsRangedClearMode => _rangedClearMode;
    internal bool IsProjDodgeMode => _projDodgeMode;
    public bool IsContHazardMode => _contHazardMode;

    private struct EatOut
    {
        public bool Active;
        public int Slot;
        public bool Secondary;
    }

    public override bool IsWalkSkill => false;
    public override bool SuppressFailureReport => true;
    public override bool SuppressEndDeciderCall => _passByMode || _tellStepMode || _projDodgeMode || _rangedClearMode || _contHazardMode;

    public HazardStepSkill()
    {
        Name = NameDamageFloor;
        Key = SkillKey;
    }

    public HazardStepSkill(Entity passByBoss, string passByName)
    {
        _passByMode = true;
        _passByName = string.IsNullOrEmpty(passByName) ? "Boss" : passByName;
        Name = "보스 통과 횡회피";
        Key = SkillKey;
    }

    public HazardStepSkill(string tellName, bool tellBlocked = false)
    {
        _tellStepMode = true;
        _tellName = string.IsNullOrEmpty(tellName) ? "Enemy" : tellName;
        _tellBlocked = tellBlocked;
        Name = "근접 전조 비킴";
        Key = SkillKey;
    }

    private HazardStepSkill(bool projDodge, bool rangedClear, bool contHazard, string foeName, int2 contDest = default)
    {
        _projDodgeMode = projDodge;
        _rangedClearMode = rangedClear;
        _contHazardMode = contHazard;
        _contDest = contDest;
        _rangedFoeName = string.IsNullOrEmpty(foeName) ? "Enemy" : foeName;
        Name = projDodge ? "비전투 탄 비킴" : rangedClear ? "원거리 사선 이탈" : NameContHazard;
        Key = SkillKey;
    }

    public static HazardStepSkill ForProjectileDodge() => new HazardStepSkill(projDodge: true, rangedClear: false, contHazard: false, foeName: null);
    public static HazardStepSkill ForRangedClear(string foeName) => new HazardStepSkill(projDodge: false, rangedClear: true, contHazard: false, foeName: foeName);
    public static HazardStepSkill ForContinuousHazard(int2 dest) => new HazardStepSkill(projDodge: false, rangedClear: false, contHazard: true, foeName: null, contDest: dest);

    internal static bool TryPickContHazardDest(World server, Entity player, AICombatSense.Reads sense, AITileReader tr, float now, out int2 dest)
    {
        dest = default;
        var g = AICombatSense.Ground(server, player, sense, now);
        var meTile = AIBody.TileOf(sense.Me);
        Func<int, int, bool> open = (x, y) => g != null && g.Built && g.IsOpen(x, y);
        Func<int, int, bool> hazard = (x, y) => AIContinuousHazard.IsTileHazardous(server, tr, x, y);
        if (!AIHazardStep.PickSafeStep((meTile.x, meTile.y), open, hazard, out var d, requireSafe: true))
            return false;
        dest = new int2(d.x, d.y);
        return true;
    }

    public override bool Start(World server, Entity player, float now)
    {
        var sense = AICombatSense.Frame(server, player, now);
        _wk.Reset();
        ResetEat();
        if (_passByMode)
        {
            _passByStartAt = now;
            _passByStartPos = sense.Me;
            _passByClearSince = -1f;
            _passByLogAt = -99f;
            AICombatBossRead.PassByLineDue(now, ref _passByLogAt, ref _passBySaid, out string passBy);
            AIPlayerSpikeMod.Log($"HAZARD-STEP boss-passby start boss={_passByName} goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)}) {passBy}");
            return true;
        }
        if (_tellStepMode)
        {
            _passByStartAt = now;
            _passByStartPos = sense.Me;
            _passByClearSince = -1f;
            AIPlayerSpikeMod.Log($"HAZARD-STEP tell-step start foe={_tellName} blocked={(_tellBlocked ? 1 : 0)} goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)})");
            return true;
        }
        if (_projDodgeMode)
        {
            _passByStartAt = now;
            _passByStartPos = sense.Me;
            _passByClearSince = -1f;
            int cnt = AIBrain.EvaluateNonCombatImmediateDodge(server, player, sense, now, out var imm0, out _) ? Math.Max(1, imm0.ProjCount) : 0;
            AIPlayerSpikeMod.Log($"HAZARD-STEP proj-dodge start count={cnt} goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)})");
            return true;
        }
        if (_rangedClearMode)
        {
            _passByStartAt = now;
            _passByStartPos = sense.Me;
            _passByClearSince = -1f;
            _rangedProgressPos = sense.Me.xz;
            _rangedProgressAt = now;
            _rangedHasDest = false;
            _rangedPlanAt = -99f;
            float d0 = 0f, r0 = 0f;
            if (AIBrain.TryFindUnguardedRangedHazards(server, player, sense, now, _rangedFoes) > 0)
            {
                var nf = _rangedFoes[0];
                for (int i = 1; i < _rangedFoes.Count; i++) if (_rangedFoes[i].Dist < nf.Dist) nf = _rangedFoes[i];
                d0 = nf.Dist; r0 = nf.RangeMax;
            }
            AIPlayerSpikeMod.Log($"HAZARD-STEP ranged-clear start foe={_rangedFoeName} dist={AIFmt.F(d0, 1)} range={AIFmt.F(r0, 1)} goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)})");
            return true;
        }
        if (_contHazardMode)
        {
            _passByStartAt = now;
            _passByStartPos = sense.Me;
            _passByClearSince = -1f;
            _contProgressPos = sense.Me.xz;
            _contProgressAt = now;
            AIPlayerSpikeMod.Log($"HAZARD-STEP cont-hazard start goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)}) dest=({_contDest.x},{_contDest.y})");
            return true;
        }
        var g = AICombatSense.Ground(server, player, sense, now);
        var meTile = AIBody.TileOf(sense.Me);
        AITileReader tr = null;
        try { tr = new AITileReader(server); } catch { tr = null; }
        Func<int, int, bool> open = (x, y) => g != null && g.Built && g.IsOpen(x, y);
        Func<int, int, bool> isDamage = (x, y) => AIContinuousHazard.IsTileHazardous(server, tr, x, y);
        bool hasDest = AIHazardStep.PickSafeStep((meTile.x, meTile.y), open, isDamage, out var dest);
        // Tile centers are integer coordinates matching AIBody.TileOf (math.round).
        _nth.Start(now, sense.Me.x, sense.Me.z, hasDest, dest.x, dest.y);
        AIPlayerSpikeMod.Log($"HAZARD-STEP noncombat start goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)}) dest={(hasDest ? $"({dest.x},{dest.y})" : "none")}");
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var P = CombatScriptParams.Default;
        var sense = AICombatSense.Frame(server, player, now);

        if (_passByMode)
        {
            bool danger = AICombatBossRead.TryReadNonTargetPassByDodge(server, player, sense, now, out float2 dodgeMove, out _, out _, includeNonAllowedTargets: true);
            if (danger)
            {
                _passByClearSince = -1f;
                var bi = BodyInput.Idle;
                var g = AICombatSense.Ground(server, player, sense, now);
                bi.move = CombatScriptSkill.WalkOnGround(ref _wk, server, g, sense.Me, dodgeMove, now, alts: 1);
                AICombatBossRead.NotePassByWalk(bi.move);
                if (AICombatBossRead.PassByLineDue(now, ref _passByLogAt, ref _passBySaid, out string passBy))
                    AIPlayerSpikeMod.Log($"HAZARD-STEP boss-passby boss={_passByName} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)}) {passBy}");
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                bi.primary = false;
                if (now - _passByStartAt < 8f) return bi;
            }
            else
            {
                if (_passByClearSince < 0f) _passByClearSince = now;
                if (now - _passByClearSince < 0.55f) return BodyInput.Idle;
            }
            float movedPass = math.distance(sense.Me.xz, _passByStartPos.xz);
            AIPlayerSpikeMod.Log($"HAZARD-STEP boss-passby done boss={_passByName} moved={AIFmt.F(movedPass, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
            if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
            return Finish(SkillStatus.Done, $"비표적 보스 통과 횡회피 완료(이동 {AIFmt.F(movedPass, 1)}칸)");
        }

        // Shared immediate dodge (live projectiles + nearby attack tells) across all non-boss modes.
        bool immDodge = AIBrain.EvaluateNonCombatImmediateDodge(server, player, sense, now, out var immOut, out _);
        bool activeImmDodge = immDodge && !AIHazardStep.IsPassiveProjectileHold(in immOut);

        if (_projDodgeMode)
        {
            if (activeImmDodge)
            {
                _passByClearSince = -1f;
                if (now - _passByStartAt < AIHazardStep.ProjDodgeMaxSeconds)
                    return ImmediateDodgeInput(server, player, sense, now, immOut);
            }
            else if (!immDodge)
            {
                if (_passByClearSince < 0f) _passByClearSince = now;
                if (now - _passByClearSince < 0.20f) return BodyInput.Idle;
            }
            float movedProj = math.distance(sense.Me.xz, _passByStartPos.xz);
            AIPlayerSpikeMod.Log($"HAZARD-STEP proj-dodge done moved={AIFmt.F(movedProj, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
            if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
            return Finish(SkillStatus.Done, $"비전투 탄 비킴 완료(이동 {AIFmt.F(movedProj, 1)}칸)");
        }

        if (_tellStepMode)
        {
            if (activeImmDodge)
            {
                _passByClearSince = -1f;
                if (now - _passByStartAt < 2.5f)
                    return ImmediateDodgeInput(server, player, sense, now, immOut);
            }
            else if (!immDodge)
            {
                if (_passByClearSince < 0f) _passByClearSince = now;
                if (now - _passByClearSince < 0.20f) return BodyInput.Idle;
            }
            float movedTell = math.distance(sense.Me.xz, _passByStartPos.xz);
            AIPlayerSpikeMod.Log($"HAZARD-STEP tell-step done foe={_tellName} moved={AIFmt.F(movedTell, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
            if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
            return Finish(SkillStatus.Done, $"비전투 공격 전조 비킴 완료(이동 {AIFmt.F(movedTell, 1)}칸)");
        }

        if (_contHazardMode)
        {
            if (activeImmDodge)
            {
                _passByClearSince = -1f;
                _contProgressPos = sense.Me.xz;
                _contProgressAt = now;
                return ImmediateDodgeInput(server, player, sense, now, immOut);
            }
            if (now - _passByStartAt >= AIHazardStep.ContHazardMaxSeconds)
            {
                AIBrain.SetNonCombatContHazardRetry(now + AIHazardStep.ContHazardBoxedRetrySeconds);
                float movedCap = math.distance(sense.Me.xz, _passByStartPos.xz);
                AIPlayerSpikeMod.Log($"HAZARD-STEP cont-hazard done why=cap moved={AIFmt.F(movedCap, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                return Finish(SkillStatus.Done, $"지속 피해 비킴 종료(cap, 이동 {AIFmt.F(movedCap, 1)}칸)");
            }

            AITileReader ctr = null;
            try { ctr = new AITileReader(server); } catch { ctr = null; }
            var meTileNow = AIBody.TileOf(sense.Me);
            bool stillInHazard = AIContinuousHazard.IsPointInHazard(server, sense.Me.xz, ctr, useNonCombatRadius: true, checkWallOcclusion: true)
                || AIContinuousHazard.IsTileHazardous(server, ctr, meTileNow.x, meTileNow.y);
            float distToDest = math.distance(sense.Me.xz, new float2(_contDest.x, _contDest.y));
            if (!stillInHazard)
            {
                if (_passByClearSince < 0f) _passByClearSince = now;
                if (now - _passByClearSince >= AIHazardStep.ContHazardClearHoldSeconds || distToDest <= 0.35f)
                {
                    AIBrain.SetNonCombatContHazardRetry(now + AIHazardStep.ContHazardRetrySeconds);
                    float movedClr = math.distance(sense.Me.xz, _passByStartPos.xz);
                    AIPlayerSpikeMod.Log($"HAZARD-STEP cont-hazard done why=cleared moved={AIFmt.F(movedClr, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                    if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                    return Finish(SkillStatus.Done, $"지속 피해 비킴 완료(이동 {AIFmt.F(movedClr, 1)}칸)");
                }
            }
            else
            {
                _passByClearSince = -1f;
            }

            if (math.distance(sense.Me.xz, _contProgressPos) >= 0.15f)
            {
                _contProgressPos = sense.Me.xz;
                _contProgressAt = now;
            }
            if (now - _contProgressAt >= 0.8f)
            {
                AIBrain.SetNonCombatContHazardRetry(now + AIHazardStep.ContHazardBoxedRetrySeconds);
                float movedBlk = math.distance(sense.Me.xz, _passByStartPos.xz);
                AIPlayerSpikeMod.Log($"HAZARD-STEP cont-hazard done why=blocked moved={AIFmt.F(movedBlk, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                return Finish(SkillStatus.Done, $"지속 피해 비킴 종료(blocked, 이동 {AIFmt.F(movedBlk, 1)}칸)");
            }

            var cbi = BodyInput.Idle;
            var want = new float2(_contDest.x - sense.Me.x, _contDest.y - sense.Me.z);
            if (math.lengthsq(want) > 1e-6f)
            {
                var cg = AICombatSense.Ground(server, player, sense, now);
                if (!TryPickContHazardStepDir(server, player, now, ctr, cg, sense.Me, meTileNow, want, P.StepLook, out float2 safeDir))
                {
                    AIBrain.SetNonCombatContHazardRetry(now + AIHazardStep.ContHazardBoxedRetrySeconds);
                    float movedAllHaz = math.distance(sense.Me.xz, _passByStartPos.xz);
                    AIPlayerSpikeMod.Log($"HAZARD-STEP cont-hazard done why=blocked moved={AIFmt.F(movedAllHaz, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                    if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                    return Finish(SkillStatus.Done, $"지속 피해 비킴 종료(blocked, 이동 {AIFmt.F(movedAllHaz, 1)}칸)");
                }
                cbi.move = CombatScriptSkill.WalkOnGround(ref _wk, server, cg, sense.Me, safeDir, now, alts: 1);
            }
            else _wk.Stop();
            if (math.lengthsq(cbi.move) > 1e-6f) cbi.face = cbi.move;
            cbi.primary = false;
            return cbi;
        }

        if (_rangedClearMode)
        {
            if (now - _passByStartAt >= AIHazardStep.RangedClearMaxSeconds)
            {
                AIBrain.SetNonCombatRangedClearRetry(now + AIHazardStep.RangedClearBoxedRetrySeconds);
                float movedCap = math.distance(sense.Me.xz, _passByStartPos.xz);
                AIPlayerSpikeMod.Log($"HAZARD-STEP ranged-clear done why=cap moved={AIFmt.F(movedCap, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                return Finish(SkillStatus.Done, $"원거리 사선 이탈 종료(cap, 이동 {AIFmt.F(movedCap, 1)}칸)");
            }
            if (activeImmDodge)
            {
                _passByClearSince = -1f;
                _rangedProgressPos = sense.Me.xz;
                _rangedProgressAt = now;
                return ImmediateDodgeInput(server, player, sense, now, immOut);
            }

            int foeCount = AIBrain.TryFindUnguardedRangedHazards(server, player, sense, now, _rangedFoes);
            if (foeCount == 0)
            {
                if (_passByClearSince < 0f) _passByClearSince = now;
                if (now - _passByClearSince < 0.20f) return BodyInput.Idle;
                AIBrain.SetNonCombatRangedClearRetry(-99f);
                float movedClr = math.distance(sense.Me.xz, _passByStartPos.xz);
                AIPlayerSpikeMod.Log($"HAZARD-STEP ranged-clear done why=cleared moved={AIFmt.F(movedClr, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                return Finish(SkillStatus.Done, $"원거리 사선 이탈 완료(이동 {AIFmt.F(movedClr, 1)}칸)");
            }
            _passByClearSince = -1f;

            if (math.distance(sense.Me.xz, _rangedProgressPos) >= 0.1f)
            {
                _rangedProgressPos = sense.Me.xz;
                _rangedProgressAt = now;
            }
            if (now - _rangedProgressAt >= AIHazardStep.RangedClearBlockedSeconds)
            {
                AIBrain.SetNonCombatRangedClearRetry(now + AIHazardStep.RangedClearBoxedRetrySeconds);
                float movedStop = math.distance(sense.Me.xz, _passByStartPos.xz);
                AIPlayerSpikeMod.Log($"HAZARD-STEP ranged-clear done why=blocked moved={AIFmt.F(movedStop, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
                if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
                return Finish(SkillStatus.Done, $"원거리 사선 이탈 종료(blocked, 이동 {AIFmt.F(movedStop, 1)}칸)");
            }

            var g = AICombatSense.Ground(server, player, sense, now);
            var meTile = AIBody.TileOf(sense.Me);
            bool needPlan = _rangedPlanAt < 0f
                || (_rangedHasDest && math.distance(sense.Me.xz, new float2(_rangedDest.x, _rangedDest.y)) <= 0.45f)
                || ((meTile.x != _rangedPlanTile.x || meTile.y != _rangedPlanTile.y) && now - _rangedPlanAt >= P.GroundSeconds)
                || (now - _rangedPlanAt >= 0.5f);
            if (needPlan)
            {
                _rangedPlanAt = now;
                _rangedPlanTile = meTile;
                AIBrain.TryFindUnguardedRangedInRange(server, player, sense, now, _rangedAllFoes);
                var coverFoes = _rangedAllFoes.Count > 0 ? _rangedAllFoes : _rangedFoes;
                AITileReader tr = null;
                try { tr = new AITileReader(server); } catch { tr = null; }
                if (tr != null && tr.Ok)
                {
                    var reader = new AICombatSense.TileFireCellReader(tr);
                    _rangedHasDest = AIHazardStep.PickRangedCoverStep(meTile.x, meTile.y, g, coverFoes, ref reader, _rangedScratch, P, out int dx, out int dy);
                    if (_rangedHasDest) _rangedDest = new int2(dx, dy);
                }
                else _rangedHasDest = false;
            }

            float2 want;
            if (_rangedHasDest)
            {
                want = new float2(_rangedDest.x, _rangedDest.y) - sense.Me.xz;
            }
            else
            {
                var nf = _rangedFoes[0];
                for (int i = 1; i < _rangedFoes.Count; i++) if (_rangedFoes[i].Dist < nf.Dist) nf = _rangedFoes[i];
                _rangedOthers.Clear();
                for (int i = 0; i < sense.Foes.Count; i++)
                {
                    var sf = sense.Foes[i];
                    if (sf != null && sf.Hp > 0 && sf.E.Index != nf.EntityId && sf.Dist <= 20f)
                        _rangedOthers.Add(new KeepAwayFoe(sf.Pos.x, sf.Pos.z, sf.Zone + P.FleeZonePad));
                }
                var rw = AICombatFlee.RangedWalkDir(sense.Me.x, sense.Me.z, sense.Me.x - nf.X, sense.Me.z - nf.Y, _rangedOthers, P.RangedWalkLook, out _);
                want = new float2(rw.x, rw.y);
            }

            var rbi = BodyInput.Idle;
            if (math.lengthsq(want) > 1e-6f) rbi.move = CombatScriptSkill.WalkOnGround(ref _wk, server, g, sense.Me, want, now, alts: 5);
            else _wk.Stop();
            if (math.lengthsq(rbi.move) > 1e-6f) rbi.face = rbi.move;
            rbi.primary = false;
            return rbi;
        }

        if (activeImmDodge)
            return ImmediateDodgeInput(server, player, sense, now, immOut);

        if (_nth.Stage == NoThreatStage.StepOff)
        {
            var next = _nth.TickStepOff(now, sense.Me.x, sense.Me.z);
            if (next == NoThreatStage.StepOff)
            {
                var bi = BodyInput.Idle;
                var want = new float2(_nth.TargetX - sense.Me.x, _nth.TargetY - sense.Me.z);
                if (math.lengthsq(want) > 1e-6f)
                {
                    var g = AICombatSense.Ground(server, player, sense, now);
                    bi.move = CombatScriptSkill.WalkOnGround(ref _wk, server, g, sense.Me, want, now);
                }
                else _wk.Stop();
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                bi.primary = false;
                return bi;
            }
        }

        if (_nth.Stage == NoThreatStage.EatOnce)
        {
            var g = AIBrain.Goal.kind;
            if (g != GoalKind.Sleep && g != GoalKind.Use)
            {
                var eat = TickEatOnce(server, player, sense, now, P, out bool ateNow);
                var next = _nth.TickEat(now, eat.Active, ateNow, P.EatGiveUpSeconds);
                if (next == NoThreatStage.EatOnce)
                {
                    var bi = BodyInput.Idle;
                    if (eat.Active) { bi.slot = eat.Slot; bi.secondary = eat.Secondary; }
                    bi.primary = false;
                    return bi;
                }
            }
        }

        float moved = _nth.Moved;
        bool ate = _nth.Ate;
        AIPlayerSpikeMod.Log($"HAZARD-STEP noncombat done moved={AIFmt.F(moved, 1)} ate={(ate ? 1 : 0)}");
        _nth.Reset();
        var done = Finish(SkillStatus.Done, $"위험 바닥 비킴(이동 {AIFmt.F(moved, 1)}칸{(ate ? "·회복 완료" : "")})");
        if (_eatBackSlot >= 0) done.slot = _eatBackSlot;
        if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
        return done;
    }

    private BodyInput ImmediateDodgeInput(World server, Entity player, AICombatSense.Reads sense, float now, in AIHazardStep.NonCombatDodgeOut imm)
    {
        var bi = BodyInput.Idle;
        bi.primary = false;
        bi.secondary = false;
        if (!imm.Hold && (imm.MoveX * imm.MoveX + imm.MoveY * imm.MoveY > 1e-6f))
        {
            var g = AICombatSense.Ground(server, player, sense, now);
            bi.move = CombatScriptSkill.WalkOnGround(ref _wk, server, g, sense.Me, new float2(imm.MoveX, imm.MoveY), now, alts: 1);
            if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
        }
        else _wk.Stop();
        return bi;
    }

    private EatOut TickEatOnce(World server, Entity player, AICombatSense.Reads sense, float now, CombatScriptParams P, out bool ateNow)
    {
        ateNow = false;
        var eo = new EatOut { Slot = -1 };
        if (_eatStage == 0)
        {
            _eatBackSlot = AIBody.HeldHotbarSlot(server.EntityManager, player);
            if (!CombatScriptSkill.PrepareNonCombatEat(server, player, sense, now, P, _eatBackSlot, out ObjectID id, out int variation, out int eatSlot))
            {
                _eatStage = 2;
                return eo;
            }
            _eatSlot = eatSlot;
            _eatId = id;
            _eatVar = variation;
            _eatCount0 = CombatScriptSkill.CountOf(server, player, id);
            _eatAt = now;
            _eatStage = 1;
        }
        if (_eatStage == 1)
        {
            eo.Active = true;
            eo.Slot = _eatSlot;
            bool inHand = AIBody.HeldHotbarSlot(server.EntityManager, player) == _eatSlot;
            eo.Secondary = inHand;
            var stepNow = AICombatDecide.EatProgress(CombatScriptSkill.CountOf(server, player, _eatId) < _eatCount0, now - _eatAt, P);
            if (stepNow == CombatEatStep.Eaten)
            {
                _eatStage = 2;
                ateNow = true;
                bool isInstantPot = StepHealRule.IsMedicine(_eatId.ToString()) && !AIItems.HealOverTime(server, _eatId, _eatVar);
                try { AIVitals.NoteAte(_eatId, now, isInstantPot); AIExperience.Ate(server, player, _eatId, _eatVar); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("hazard step: eat record failed", e); }
                eo.Active = false;
                eo.Secondary = false;
            }
            else if (stepNow == CombatEatStep.GiveUp)
            {
                _eatStage = 2;
                eo.Active = false;
                eo.Secondary = false;
            }
        }
        return eo;
    }

    public override void Cleanup(World server)
    {
        _nth.Reset();
        _wk.Reset();
        ResetEat();
    }

    private static bool TryPickContHazardStepDir(World server, Entity player, float now, AITileReader tr, CombatGround g, float3 me, int2 meTile, float2 want, float stepLook, out float2 dir)
    {
        dir = float2.zero;
        int altCount = AICombatScript.AltTurnsDeg.Length;
        for (int alt = 0; alt < altCount; alt++)
        {
            AICombatScript.Turn(want.x, want.y, alt, out float rx, out float ry);
            if (g != null && g.Built && !g.StepOk(me.x, me.z, rx, ry, stepLook, out _, out _, out _))
                continue;
            int2 nxt = AIBody.TileOf(new float3(me.x + rx * stepLook, 0f, me.z + ry * stepLook));
            if (nxt.x == meTile.x && nxt.y == meTile.y)
                nxt = new int2(meTile.x + (int)math.round(rx), meTile.y + (int)math.round(ry));
            if (g != null && g.Built && !g.IsOpen(nxt.x, nxt.y)) continue;
            var candidate = new float2(rx, ry);
            if (!AIContinuousHazard.IsTileHazardous(server, tr, nxt.x, nxt.y)
                && math.lengthsq(AIBrain.FilterNonCombatProjectileMove(server, player, candidate, now)) > 1e-6f)
            {
                dir = candidate;
                return true;
            }
        }
        return false;
    }

    private void ResetEat()
    {
        _eatStage = 0;
        _eatSlot = -1;
        _eatBackSlot = -1;
        _eatVar = 0;
        _eatCount0 = 0;
        _eatAt = 0f;
        _eatId = ObjectID.None;
    }
}
