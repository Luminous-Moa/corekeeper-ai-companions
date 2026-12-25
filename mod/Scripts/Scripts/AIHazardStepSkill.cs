// HazardStepSkill — non-combat damage-floor step-off and optional single recovery eat skill.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public sealed class HazardStepSkill : AISkill
{
    public const string SkillKey = "hazard_step";

    private NoThreatStepState _nth;
    private CombatWalkState _wk = CombatWalkState.Initial;
    private readonly List<TileCD> _layers = new List<TileCD>(8);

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
    private float _passByClearSince = -1f;
    private float _passByStartAt = -1f;
    private float3 _passByStartPos;
    private float _passByLogAt = -99f;
    private int _passBySaid = -1;

    private struct EatOut
    {
        public bool Active;
        public int Slot;
        public bool Secondary;
    }

    public override bool IsWalkSkill => false;
    public override bool SuppressFailureReport => true;
    public override bool SuppressEndDeciderCall => _passByMode || _tellStepMode;

    public HazardStepSkill()
    {
        Name = "위험 바닥 비킴";
        Key = SkillKey;
    }

    public HazardStepSkill(Entity passByBoss, string passByName)
    {
        _passByMode = true;
        _passByName = string.IsNullOrEmpty(passByName) ? "Boss" : passByName;
        Name = "보스 통과 횡회피";
        Key = SkillKey;
    }

    public HazardStepSkill(string tellName)
    {
        _tellStepMode = true;
        _tellName = string.IsNullOrEmpty(tellName) ? "Enemy" : tellName;
        Name = "근접 전조 비킴";
        Key = SkillKey;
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
            AIPlayerSpikeMod.Log($"HAZARD-STEP tell-step start foe={_tellName} goal={AIBrain.Goal.kind} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)})");
            return true;
        }
        var g = AICombatSense.Ground(server, player, sense, now);
        var meTile = AIBody.TileOf(sense.Me);
        AITileReader tr = null;
        try { tr = new AITileReader(server); } catch { tr = null; }
        Func<int, int, bool> open = (x, y) => g != null && g.Built && g.IsOpen(x, y);
        Func<int, int, bool> isDamage = (x, y) =>
        {
            if (tr == null || !tr.Ok) return false;
            _layers.Clear();
            tr.Read(new int2(x, y), out _, _layers);
            for (int k = 0; k < _layers.Count; k++)
                if (AIHazardStep.IsDamageFloor((int)_layers[k].tileType, _layers[k].tileset)) return true;
            return false;
        };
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

        if (_tellStepMode)
        {
            bool danger = AIBrain.TryReadNonCombatTellSidestep(server, player, sense, now, out float2 tellMove, out _, out _);
            if (danger)
            {
                _passByClearSince = -1f;
                var bi = BodyInput.Idle;
                var g = AICombatSense.Ground(server, player, sense, now);
                bi.move = CombatScriptSkill.WalkOnGround(ref _wk, server, g, sense.Me, tellMove, now, alts: 5);
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                bi.primary = false;
                if (now - _passByStartAt < 2.5f) return bi;
            }
            else
            {
                if (_passByClearSince < 0f) _passByClearSince = now;
                if (now - _passByClearSince < 0.20f) return BodyInput.Idle;
            }
            float movedTell = math.distance(sense.Me.xz, _passByStartPos.xz);
            AIPlayerSpikeMod.Log($"HAZARD-STEP tell-step done foe={_tellName} moved={AIFmt.F(movedTell, 1)} after={AIFmt.F(now - _passByStartAt, 1)}s");
            if (AIBrain.Goal.kind == GoalKind.None) AIBrain.NoteNoneReobserveAfterCombat();
            return Finish(SkillStatus.Done, $"비전투 공격 전조 비킴 완료(이동 {AIFmt.F(movedTell, 1)}칸)");
        }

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
                try { AIVitals.NoteAte(_eatId, now); AIExperience.Ate(server, player, _eatId, _eatVar); }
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
