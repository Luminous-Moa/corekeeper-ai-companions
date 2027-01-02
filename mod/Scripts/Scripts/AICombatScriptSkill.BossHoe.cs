using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    private enum BossHoePhase { None, Equip, AimVerify, Press }
    private bool _bossHoeActive, _bossHoeTempSwap;
    private bool _precisionHoeActive;
    private BossHoePhase _bossHoePhase;
    private int _bossHoeSlot = -1, _bossHoeBagSlot = -1, _bossHoeWeaponSlot = -1;
    private int2 _bossHoeTarget, _bossHoeStart;
    private int _bossHoeK, _bossHoeGain, _bossHoeItemVar;
    private uint _bossHoeStartTick0;
    private float _bossHoeStartAt, _bossHoePhaseAt, _bossHoeCooldownUntil;
    private InventoryStamp _bossHoeDisplaced;
    private ObjectID _bossHoeItemId;
    private World _bossHoeWorld;
    private Entity _bossHoePlayer;
    private readonly List<int2> _bossHoeBeforeTiles = new List<int2>();

    private void ResetBossHoeState()
    {
        _bossHoeActive = _bossHoeTempSwap = false;
        _precisionHoeActive = false;
        _bossHoePhase = BossHoePhase.None;
        _bossHoeSlot = _bossHoeBagSlot = _bossHoeWeaponSlot = -1;
        _bossHoeTarget = _bossHoeStart = default;
        _bossHoeK = _bossHoeGain = _bossHoeItemVar = 0;
        _bossHoeStartTick0 = 0;
        _bossHoeStartAt = _bossHoePhaseAt = 0f;
        _bossHoeDisplaced = default;
        _bossHoeItemId = ObjectID.None;
        _bossHoeWorld = null;
        _bossHoePlayer = Entity.Null;
        _bossHoeBeforeTiles.Clear();
    }

    private bool RestoreBossHoeTempSwap(World server, Entity player, string why)
    {
        if (!_bossHoeTempSwap) return true;
        var w = _bossHoeWorld ?? server;
        var p = _bossHoePlayer != Entity.Null ? _bossHoePlayer : player;
        string note;
        bool ok;
        try
        {
            ok = AICombatArms.RestoreTempToolSlot(w, p, _bossHoeSlot, _bossHoeBagSlot,
                _bossHoeDisplaced, _bossHoeItemId, _bossHoeItemVar, out note);
        }
        catch (Exception e) { ok = false; note = e.Message; }
        _bossHoeTempSwap = false;
        _bossRecoveryCheckAt = -99f;
        if (!ok)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss hoe restore failed fight=#{_st.FightN} why={why} note={note} hot={_bossHoeSlot} bag={_bossHoeBagSlot}");
        return ok;
    }

    private bool AbortBossHoe(World server, Entity player, string why)
    {
        if (!_bossHoeActive && !_bossHoeTempSwap) return true;
        _bossHoeActive = false;
        _bossHoePhase = BossHoePhase.None;
        bool ok = RestoreBossHoeTempSwap(server, player, why);
        ResetBossHoeState();
        return ok;
    }

    private bool TryStartBossHoe(World server, Entity player, AICombatSense.Reads sense, in BossStepOut bo,
        in BossFrameIn frame, float2 want, bool eatActive, float now, CombatScriptParams P)
    {
        float minHp = P.Retreat.HpPct > 0 ? P.Retreat.HpFracThreshold : AICombatBoss.PotionCooldownCriticalHpFrac;
        if (!AIHoeFloorRules.CanTriggerCombatHoe(sense.Ground, sense.Me.xz, want, bo.Action,
            bo.IsHardHazardEvade, eatActive, frame.PhaseInvulnerable, frame.ActiveBlock == BossTacticBlock.RangedLock,
            now, _bossHoeCooldownUntil, frame.HpFrac, minHp, out var targetTile)) return false;
        return EquipCombatHoe(server, player, targetTile, now);
    }

    internal bool TryStartPrecisionHoe(World server, Entity player, AICombatSense.Reads sense, int2 targetTile,
        bool hardDangerOrEat, float hpFrac, float minHpFrac, float now)
    {
        if (_bossHoeActive || hardDangerOrEat || hpFrac <= minHpFrac || now < _bossHoeCooldownUntil
            || !AIHoeFloorRules.IsStartInHoeBounds(sense.Me.xz, targetTile, 1)) return false;
        _precisionHoeActive = EquipCombatHoe(server, player, targetTile, now);
        return _precisionHoeActive;
    }

    private bool EquipCombatHoe(World server, Entity player, int2 targetTile, float now)
    {
        if (!AIHoeFloor.BestHoe(server, player, out var hoeId, out int rawSlot, out _, out _)
            || !AIInventory.Read(server, player, rawSlot, out var tool) || tool.objectID != hoeId)
        {
            _bossHoeCooldownUntil = now + AIHoeFloorRules.CombatHoeFailCooldownSeconds;
            return false;
        }
        AICombatArms.ReadHoeCooldown(server, player, out _, out float hoeCdLeft);
        if (hoeCdLeft > 0.05f) return false;

        int dst = rawSlot;
        if (rawSlot >= 10)
        {
            dst = AICombatArms.ToHotbarTempTool(server, player, rawSlot, _st.MeleeSlot, _st.RangedSlot,
                out var displaced, out _);
            if (dst < 0)
            {
                _bossHoeCooldownUntil = now + AIHoeFloorRules.CombatHoeFailCooldownSeconds;
                return false;
            }
            _bossHoeDisplaced = displaced;
            _bossHoeBagSlot = rawSlot;
            _bossHoeTempSwap = true;
            _bossRecoveryCheckAt = -99f;
        }
        _bossHoeWorld = server;
        _bossHoePlayer = player;
        _bossHoeSlot = dst;
        _bossHoeWeaponSlot = _st.WeaponSlot;
        _bossHoeItemId = hoeId;
        _bossHoeItemVar = tool.variation;
        _bossHoeActive = true;
        _bossHoePhase = BossHoePhase.Equip;
        _bossHoeStartAt = now;
        _bossHoeTarget = targetTile;
        return true;
    }

    private void FailBossHoe(World server, Entity player, float now, string why, ref BodyInput bi)
    {
        bi.slot = _bossHoeWeaponSlot;
        bi.primary = bi.secondary = bi.aim = bi.hasPoint = false;
        AbortBossHoe(server, player, why);
        _bossHoeCooldownUntil = now + AIHoeFloorRules.CombatHoeFailCooldownSeconds;
    }

    private void TickBossHoe(World server, Entity player, AICombatSense.Reads sense, float now, ref BodyInput bi)
    {
        bi.slot = _bossHoeSlot;
        bi.primary = bi.secondary = false;
        bool held = AIBody.HeldHotbarSlot(server.EntityManager, player) == _bossHoeSlot;
        if (_bossHoePhase != BossHoePhase.Equip)
        {
            bi.move = float2.zero;
            StopWalk();
            bi.aim = bi.hasPoint = true;
            bi.point = AIFarmRange.AimFor(_bossHoeStart, _bossHoeK);
            bi.face = math.normalizesafe(bi.point - sense.Me.xz, bi.face);
        }

        // Check completion before reading the post-swing tool or placement state.
        if (_bossHoePhase == BossHoePhase.Press)
        {
            AICombatArms.ReadHoeCooldown(server, player, out uint curStartTick, out _);
            if (curStartTick != 0 && curStartTick != _bossHoeStartTick0)
            {
                var tr = new AITileReader(server);
                int dug = 0;
                foreach (var t in _bossHoeBeforeTiles)
                    if (!AIHoeFloor.IsNaturalFloorTileType(tr.Top(t).tileType)) dug++;
                bool restored = RestoreBossHoeTempSwap(server, player, "done");
                sense.Ground.Invalidate();
                bi.slot = _bossHoeWeaponSlot;
                bi.aim = bi.hasPoint = false;
                _bossHoeCooldownUntil = now + (restored && dug > 0
                    ? AIHoeFloorRules.CombatHoeSuccessCooldownSeconds : AIHoeFloorRules.CombatHoeFailCooldownSeconds);
                if (restored)
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss hoe done fight=#{_st.FightN} target=({_bossHoeTarget.x},{_bossHoeTarget.y}) start=({_bossHoeStart.x},{_bossHoeStart.y}) k={_bossHoeK} dug={dug}/{_bossHoeBeforeTiles.Count} elapsed={now - _bossHoeStartAt:F3}s gain={_bossHoeGain}");
                ResetBossHoeState();
                return;
            }
            if (now - _bossHoePhaseAt >= AIHoeFloorRules.CombatHoePressTimeoutSeconds)
            {
                FailBossHoe(server, player, now, "press-timeout", ref bi);
                return;
            }
        }

        if (!AIInventory.Read(server, player, _bossHoeSlot, out var tool)
            || tool.objectID != _bossHoeItemId || tool.variation != _bossHoeItemVar || PlayerController.ItemIsBroken(tool.objectData))
        {
            FailBossHoe(server, player, now, "tool-changed", ref bi);
            return;
        }
        if (_bossHoePhase == BossHoePhase.Equip)
        {
            var range = held ? AIFarm.ReadToolRange(server, player, tool) : default;
            if (range.Read && range.K >= 1 && range.Var != 254)
            {
                int k = range.K;
                var region = AIHoeFloor.ReadRegion(server, player, _bossHoeTarget, _bossHoeTarget, pad: k - 1);
                var choice = AIHoeFloorRules.PickCombatStart(region.Cells, region.Start, region.Side, _bossHoeTarget, sense.Me.xz, k);
                if (!choice.Found)
                {
                    FailBossHoe(server, player, now, "no-safe-start:" + choice.BlockTag, ref bi);
                    return;
                }
                _bossHoeStart = choice.Start;
                _bossHoeK = k;
                _bossHoeGain = choice.Gain;
                _bossHoePhase = BossHoePhase.AimVerify;
                _bossHoePhaseAt = now;
            }
            else if (now - _bossHoeStartAt >= AIHoeFloorRules.CombatHoeEquipTimeoutSeconds)
                FailBossHoe(server, player, now, "equip-timeout", ref bi);
            return;
        }

        var trng = AIFarm.ReadToolRange(server, player, tool);
        if (!held || !trng.Read || trng.K != _bossHoeK || !trng.GameStartRead
            || !trng.GameStart.Equals(_bossHoeStart) || !trng.GameCanPlace
            || !AIHoeFloorRules.IsStartInHoeBounds(sense.Me.xz, _bossHoeStart, _bossHoeK))
        {
            if (_bossHoePhase == BossHoePhase.Press)
                FailBossHoe(server, player, now, "aim-shifted", ref bi);
            else if (now - _bossHoePhaseAt >= AIHoeFloorRules.CombatHoeAimVerifyTimeoutSeconds)
                FailBossHoe(server, player, now, "aim-verify-timeout", ref bi);
            return;
        }
        // The engine can consume another held press after the first verified frame.
        var preReg = AIHoeFloor.ReadRegion(server, player, _bossHoeStart,
            _bossHoeStart + new int2(_bossHoeK - 1, _bossHoeK - 1), pad: 0);
        var verdict = AIHoeFloorRules.JudgePress(preReg.Cells, _bossHoeStart, _bossHoeK, _bossHoeTarget,
            new HoeFloorPressCtx { FilterItemId = 0, MaxGain = -1, InArea = null });
        if (!verdict.Ok)
        {
            FailBossHoe(server, player, now, _bossHoePhase == BossHoePhase.Press
                ? "aim-shifted" : "pre-press-blocked:" + verdict.BlockTag, ref bi);
            return;
        }
        if (_bossHoePhase == BossHoePhase.AimVerify)
        {
            _bossHoeBeforeTiles.Clear();
            var tiles = AIFarmRange.Tiles(_bossHoeStart, _bossHoeK);
            for (int i = 0; i < preReg.Cells.Length; i++)
                if (AIHoeFloorRules.IsNaturalFloor(preReg.Cells[i])) _bossHoeBeforeTiles.Add(tiles[i]);
            AICombatArms.ReadHoeCooldown(server, player, out _bossHoeStartTick0, out _);
            _bossHoePhase = BossHoePhase.Press;
            _bossHoePhaseAt = now;
        }
        bi.secondary = true;
    }
}
