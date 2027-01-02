// AIMineSkill — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.Text;
using Pug.UnityExtensions;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

public class MineSkill : AISkill
{
    private int2? _requested;
    private readonly bool _oreOnly;
    private int2 _target;
    private int2 _stand;
    private int _slot = -1;
    private AIHandLease _hand;
    private string _tool = "";
    private int _wallTileset;
    private bool _wallOre;
    private int _hp, _reduction;
    private ObjectID _wallObj;
    internal ObjectID WallObj => _wallObj;
    private readonly AIWalkStep _walk = new AIWalkStep();
    public override bool CanDigOrFill => true;
    public override bool HoldsDoor => _walk.HoldsDoor;
    public override bool Searching => _walk.Searching;
    private enum Phase { Approach, Equip, Swing }
    private Phase _phase;
    private float _phaseStart;
    private Dictionary<ObjectID, int> _invBefore;
    private int _tileHpFirst = -2, _tileHpLast = -2;
    private float _lastLog;
    private float _lastHpChange;

    public bool FromBoat { get; private set; }
    public MineSkill(int2? target, bool oreOnly, bool fromBoat = false) { FromBoat = fromBoat; Name = "캐기"; _requested = target; _oreOnly = oreOnly; }

    public override bool Start(World server, Entity player, float now)
    {
        FromBoat |= AIBoat.IsRiding(server, player);
        var tr = new AITileReader(server);
        float3 pos = AIBody.Pos(server, player);
        var shut = AIEdge.ShutDoorsNear(server, AIBody.TileOf(pos), 30);   // 재실측 N-c: a shut door tile is no stand
        HashSet<int2> standBlocked; try { standBlocked = AIObjects.BlockedInView(server, player, out _); } catch { standBlocked = null; }   // 검수 S2: nor an object tile
        if (_requested.HasValue)
        {
            _target = _requested.Value;
            Key = $"mine:{_target.x},{_target.y}";
            WorkKey = FailureWorkKeyFact.AtTile("mine:#,#", _target.x, _target.y);
            if (!AIVision.CanSee(pos, _target))
            {
                Status = SkillStatus.Failed;
                if (AITravel.MapWhy(_target) == AIMapWhy.ImmuneWall)
                    SetFailure(FailureReasonFact.Fixed("마지막 관측에서 게임 보호(피해 면역) 벽으로 기록됨(시야 밖 현재 상태 미확인 — 인근 열린 칸으로 이동해 재확인 필요)", "마지막 관측에서 게임 보호(피해 면역) 벽으로 기록됨(시야 밖 현재 상태 미확인 — 인근 열린 칸으로 이동해 재확인 필요)"));
                else Reason = "대상 칸이 보이지 않음";
                return false;
            }
            tr.Read(_target, out var cell);
            if (!cell.HasWall) { Status = SkillStatus.Failed; End = SkillEnd.TargetGone; Reason = $"대상 칸에 벽이 없음({cell.Top.tileType})"; return false; }
            if (cell.HasImmune) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(AIMapWhy.ImmuneWallReason, AIMapWhy.ImmuneWallReason)); return false; }
            _wallTileset = cell.Wall.tileset;
            _wallOre = cell.HasOre;
            if (!TryStandFor(tr, _target, pos, shut, standBlocked, out _stand)) { Status = SkillStatus.Failed; Reason = "대상 옆에 설 수 있는 칸이 없음"; return false; }
        }
        else
        {
            var o = AIObservation.Take(server, player, true);
            float best = float.MaxValue;
            bool found = false;
            foreach (var w in o.wallTiles)
            {
                if (w.immune) continue;
                if (_oreOnly && !w.ore) continue;
                if (!TryStandFor(tr, w.p, pos, shut, standBlocked, out int2 stand)) continue;
                if (!AIWallData.TryGet(server, w.tileset, out _, out _, out _)) continue; // skip indestructible/unknown walls
                float d = math.distance(pos.xz, (float2)stand);
                if (d < best) { best = d; _target = w.p; _stand = stand; _wallTileset = w.tileset; _wallOre = w.ore; found = true; }
            }
            if (!found) { Status = SkillStatus.Failed; Reason = _oreOnly ? "보이는 광석 벽 중 다가갈 수 있는 것이 없음" : "보이는 벽 중 다가갈 수 있는 것이 없음"; return false; }
            Key = $"mine:{_target.x},{_target.y}";
            WorkKey = FailureWorkKeyFact.AtTile("mine:#,#", _target.x, _target.y);
        }
        if (!AIWallData.TryGet(server, _wallTileset, out _hp, out _reduction, out _wallObj))
        {
            Status = SkillStatus.Failed; Reason = $"이 벽(tileset {(Tileset)_wallTileset})의 데이터를 읽을 수 없음(부술 수 없는 벽일 수 있음)"; return false;
        }
        var limit = AIGathering.WallLimitFact(server, player, _target, "MineSkill.Start");
        if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); Status = SkillStatus.Failed; SetFailure(limit.Value); return false; }
        // 레일 보호 검수 H1: an explosive wall with a rail in its blast reach is not mined (it would blow up)
        string railBlast = AIDetonate.MineRail(server, _target, now);
        if (railBlast != null) Failure = FailureReasonFact.Fixed(railBlast, AIDetonateRules.MineRailShape, $"({_target.x},{_target.y})");
        if (railBlast != null) { AIPlayerSpikeMod.Log($"SKILL 캐기: {railBlast}"); Status = SkillStatus.Failed; Reason = railBlast; return false; }
        _slot = AIBody.HandSlot(server, player, true, out _tool, out string handSwap, wallReduction: _reduction);
        if (!string.IsNullOrEmpty(handSwap)) Facts.Add(handSwap);
        if (_slot < 0) { Status = SkillStatus.Failed; Reason = AIBody.CanHold(server, player, true, out _, out string noHold, wallReduction: _reduction) ? "손에 들 빈 칸이나 곡괭이가 없음" : noHold; return false; }
        _hand = new AIHandLease(server, player, _slot, true);
        _invBefore = AIBody.InventoryCounts(server, player);
        AIDeathWatch.Breaking(_target, TileType.wall);
        _slotSince = AIBody.HeldSlot == _slot ? now - 1f : now;
        Facts.Add($"target=({_target.x},{_target.y}) wall={(Tileset)_wallTileset} obj={_wallObj} hp={_hp} reduction={_reduction} ore={_wallOre} stand=({_stand.x},{_stand.y}) tool={_tool} slot={_slot}");
        if (FromBoat) _walk.Start(server, player, _stand, AIMineAim.Arrive, now, boatMode: true);
        else _walk.Start(server, player, _stand, AIMineAim.Arrive, now);
        _phase = Phase.Approach;
        _phaseStart = now;
        return true;
    }

    // A walkable 4-neighbour of the wall to stand on, nearest to the AI. 재실측 N-c: not a shut door tile (an own door
    // next to the wall was taken as the stand: the walk there could never arrive)
    private bool TryStandFor(AITileReader tr, int2 wall, float3 aiPos, HashSet<int2> shut, HashSet<int2> blocked, out int2 stand)
    {
        stand = default;
        float best = float.MaxValue;
        bool ok = false;
        int2[] dirs = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
        foreach (var d in dirs)
        {
            int2 n = wall + d;
            if (FromBoat ? !AIBoat.IsNavigableWaterTile(tr, n) || blocked?.Contains(n) == true : !AIEdge.StandOk(tr, n, blocked, shut)) continue;
            float dist = math.distance(aiPos.xz, (float2)n);
            if (dist < best) { best = dist; stand = n; ok = true; }
        }
        return ok;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var tr = new AITileReader(server);
        float2 face = math.normalize((float2)(_target - _stand));
        tr.Read(_target, out var curCell);
        if (_goneAt > 0f || !curCell.HasWall)
        {
            return Done(server, player, now, tr);
        }
        if (curCell.HasImmune)
        {
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(AIMapWhy.ImmuneWallReason, AIMapWhy.ImmuneWallReason));
        }
        var limit = AIGathering.WallLimitFact(server, player, _target, "MineSkill.Tick 파괴 입력 전");
        if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); return Finish(SkillStatus.Failed, limit.Value); }
        string handChanged = _hand.Check(server, player, out bool handReady);
        if (handChanged != null) return Finish(SkillStatus.Failed, handChanged);
        switch (_phase)
        {
            case Phase.Approach:
            {
                var st = _walk.Step(server, player, now, out var walkIn, holdSlot: _slot);
                if (st == WalkStatus.Failed) return FinishWalkFail(_walk, "다가가기 실패: ");
                if (st == WalkStatus.Arrived)
                {
                    _walk.Stop();
                    _phase = Phase.Equip;
                    _phaseStart = now;
                    return new BodyInput { face = face, slot = _slot };
                }
                return walkIn;
            }
            case Phase.Equip:
            {
                if (FromBoat && AIBoat.SpeedSq(server, player) > 9f) return new BodyInput { face = face, slot = _slot };
                // turn to the wall (2 server ticks); wait for the tool switch only if the slot was not already held
                // for 0.6 s (the approach walk sends the slot from the start, so after a walk there is no extra stop)
                if (!handReady || now - _phaseStart < 0.1f || now - _slotSince < 0.6f) return new BodyInput { face = face, slot = _slot };
                int est = AIWallData.EstimateMiningDamage(server, player, out int eff);
                var em = server.EntityManager;
                string held = em.HasComponent<EquippedObjectCD>(player) ? em.GetComponentData<EquippedObjectCD>(player).containedObject.objectID.ToString() : "?";
                Facts.Add($"precheck: est damage {est} (20 + Mining effect {eff}) vs reduction {_reduction}; holding {held}");
                if (est <= _reduction)
                {
                    return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"도구 부족: 추정 피해 {est} ≤ 벽 감소 {_reduction} ({_wallObj})", $"도구 부족: 추정 피해 # ≤ 벽 감소 # ({_wallObj})"));
                }
                _estHit = math.max(1, est - _reduction);
                _tileHpFirst = AIWallData.TileEntityHealth(server, _target);
                _tileHpLast = _tileHpFirst;
                _swingSeqAtStart = AIMotion.SwingSeq;
                _swingObserved = false;
                _damagedWall = false;
                _lastHpChange = now;
                _phase = Phase.Swing;
                _phaseStart = now;
                // 허공 곡괭이질 (2026-11-23, Core/AIMineAim.cs): every mining swing aims along the facing — the hit is 0.95
                // ahead, not 0.6, so a body a little behind the stand's centre hits the wall and not its own ground cell
                return new BodyInput { face = face, slot = _slot, primary = true, aim = true };
            }
            default:
            {
                float3 pos = AIBody.Pos(server, player);
                float2 move = float2.zero;
                if (AIMineAim.NeedStepBack(pos.x, pos.z, _stand.x, _stand.y)) move = AIBody.DirTo(pos, (float2)_stand); // pushed away: step back (0.35, was 0.45: the aimed hit keeps 0.1 of room)
                if (AIMotion.SwingSeq != _swingSeqAtStart) _swingObserved = true;
                int hp = AIWallData.TileEntityHealth(server, _target);
                if (hp != _tileHpLast)
                {
                    if (_swingObserved && ((_tileHpLast > 0 && hp >= 0 && hp < _tileHpLast) || (_tileHpLast < 0 && hp >= 0 && hp < _hp)))
                        _damagedWall = true;
                    _tileHpLast = hp;
                    _lastHpChange = now;
                }
                if (now - _lastLog >= 1f)
                {
                    _lastLog = now;
                    string probe = "";
                    try { probe = AIWallData.DamageProbe(server, player, _target); } catch (Exception e) { probe = "probe error " + e.GetType().Name; }
                    AIPlayerSpikeMod.Log($"SKILL 캐기: swinging at ({_target.x},{_target.y}) tileHp={hp} pos=({pos.x:F2},{pos.z:F2}) {probe}");
                }
                if (now - _lastHpChange > 6f)
                {
                    ObserveOnce("mine-no-progress", $"6초 동안 변화 없음(타일 체력 {_tileHpFirst}→{_tileHpLast})");
                }
                if (now - _phaseStart > 60f) ObserveOnce("mine-duration", "현재 벽 채굴 60초 경과");
                return new BodyInput { move = move, face = face, slot = _slot, primary = handReady, aim = true };
            }
        }
    }

    // The wall is gone: stand still up to 3 s so the server's auto-pickup can move the drop into the bag (not when none of the drops seen can come in), then
    // report the observed inventory difference and any drop left on the ground nearby.
    private BodyInput Done(World server, Entity player, float now, AITileReader tr)
    {
        if (_goneAt <= 0f)
        {
            _goneAt = now;
            if (_phase == Phase.Swing && AIMotion.SwingSeq != _swingSeqAtStart) _swingObserved = true;
            // 쓰러진 원인 (2026-11-11): an explosive wall this AI broke — its own swings only (검수 1-6: a wall that went while
            // the AI was still walking to it was not broken by this AI; AIVitals sees it vanish)
            if (_phase == Phase.Swing) AIVitals.NoteMined(server, _target, _wallObj, now);
            AIBaseAreaGrowMarks.Add(_target.x, _target.y, "ai", now);
            Facts.Add($"tile gone after {now - _phaseStart:F1}s of swinging: top now {tr.Top(_target).tileType}; tileHp {_tileHpFirst}->{_tileHpLast}");
        }
        var after = AIBody.InventoryCounts(server, player);
        string diff = AIBody.InventoryDiff(_invBefore, after);
        if (!FromBoat && diff == "변화 없음" && now - _goneAt < 3f && !NoPickupWait
            && !(now - _goneAt >= 0.25f && AIHubPolicyGame.AllVisibleDropsSkippedNear(server, player, (float2)_target, 2.5f, out _, out _)))
        {
            // step onto the cleared tile so the drop is within pickup range
            float3 pos = AIBody.Pos(server, player);
            float2 mv = math.distance(pos.xz, (float2)_target) > 0.3f ? AIBody.DirTo(pos, (float2)_target) : float2.zero;
            return new BodyInput { move = mv, slot = _slot };
        }
        var o = AIObservation.Take(server, player, false);
        var near = new List<string>();
        foreach (var i in o.items) if (i.dist < 3f) near.Add($"{i.id}x{i.amount} d={i.dist:F1}");
        Facts.Add($"inventory diff {now - _goneAt:F1}s after: {diff}; drops still on ground within 3: [{string.Join(", ", near)}]");
        return Finish(SkillStatus.Done, $"벽 ({_target.x},{_target.y}) 부숨 · 가방 {diff}{(near.Count > 0 ? " · 땅에 남은 것 " + string.Join(", ", near) : "")}");
    }

    private float _goneAt;
    private int _swingSeqAtStart;
    private bool _swingObserved;
    private bool _damagedWall;
    internal bool WallBroken => _goneAt > 0f;
    // True only when wall HP dropped during this swing phase or an observed swing could break the wall in one hit.
    internal bool DugByMe => _phase == Phase.Swing && (_damagedWall || (_swingObserved && _estHit >= (_tileHpFirst > 0 ? _tileHpFirst : _hp)));
    private float _slotSince;
    // A wall on the way (tunnel): go on to the next wall at once instead of standing until the drop is picked up
    // (measured 0.5 s standing per wall); the drop still flies in by auto-pickup, the tunnel reports the total.
    public bool NoPickupWait;
    private int _estHit = -1;

    public override void Cleanup(World server) { _walk.Stop(); }

    public override string Progress(World server, Entity player)
    {
        float d = math.distance(AIBody.Pos(server, player).xz, (float2)_target);
        if (_goneAt > 0f) return $"벽 ({_target.x},{_target.y}) 부숨, 떨어진 것 줍는 중";
        string risk = AIWallData.RiskText(server, _wallObj);
        if (_phase == Phase.Approach) return $"벽 {_wallObj} ({_target.x},{_target.y})로 다가가는 중 {d:F1}칸{risk}";
        int hp = AIWallData.TileEntityHealth(server, _target);
        return $"벽 {_wallObj} ({_target.x},{_target.y}) 캐는 중, 벽 체력 {(hp >= 0 ? hp : _hp)}/{_hp}{risk}";
    }
}
