// Guard-breach approach executor for CombatScriptSkill (doors, natural walls, verified no-detour base walls).
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public sealed partial class CombatScriptSkill
{
    private enum GuardApproachPhase : byte { None = 0, Walk = 1, DigEquip = 2, DigSwing = 3, Done = 4 }

    private GuardApproachPhase _gPhase;
    private readonly AIWalkStep _gWalk = new AIWalkStep();
    private int _gWallIdx;
    private float _gApproachStartAt = -1f;
    private float _gDigWallStartAt = -1f;
    private float _gDigProgressAt = -1f;
    private int _gDigLastHp = -1;
    private int _gPickSlot = -1;
    private int _gRestoreSlot = -1;
    private bool _gTookHand;
    private bool _gRestoringWeapon;
    private float _gRestoreStartAt = -1f;
    private SwungBaseWallRecord _gSwungBaseWall;
    private float _gWalkReplanAt = -99f;

    private bool GuardApproachActive => _gPhase == GuardApproachPhase.Walk || _gPhase == GuardApproachPhase.DigEquip || _gPhase == GuardApproachPhase.DigSwing;

    // Runs at the top of Fight before FleeOrder / NoThreatHurt / ManyShiftSeen / GuardOnlyStep.
    // Confirms valid-tick Interact_HeldDown writes and settles swung base walls while preserving 1-frame lag markers.
    private void GuardApproachPreCheck(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        if (_gSwungBaseWall != null)
        {
            AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
            SettleSwungBaseWall(server, now, "precheck", forceFinalize: false);
        }
        if (GuardApproachActive && (!_st.GuardOnly || _st.FleeOrder || _st.BossFlee))
        {
            AbortGuardApproach(server, player, now, "전투 상태 전환", restoreWeapon: !_st.FleeOrder && !_st.BossFlee);
        }
    }

    // Runs inside Fight and ManyFight right after EnsureEngageClock and EatStep so boss/promotion/end/eat are never bypassed.
    private bool GuardApproachTick(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        var em = server.EntityManager;
        var GP = GuardBreachParams.Default;

        if (_gRestoringWeapon)
        {
            if (_gRestoreSlot < 0 || _gRestoreSlot >= 10
                || AIBody.HeldHotbarSlot(em, player) == _gRestoreSlot
                || !HasUsableSlotItem(em, player, _gRestoreSlot)
                || now - _gRestoreStartAt >= 0.3f)
            {
                _gRestoringWeapon = false;
                _gTookHand = false;
            }
            else
            {
                outIn.slot = eat.Active ? eat.Slot : _gRestoreSlot;
                outIn.primary = false;
                outIn.secondary = eat.Active && eat.Secondary;
                if (target != null) outIn.face = AIBody.DirTo(sense.Me, target.Pos.xz);
                return true;
            }
        }

        if (!_st.GuardOnly || _st.Ranged || _guardPlan == null || _guardPlan.Kind == GuardWayKind.None || _guardPlan.Kind == GuardWayKind.Open || _gPhase == GuardApproachPhase.Done)
            return false;

        if (_gPhase == GuardApproachPhase.None)
        {
            if (_gApproachStartAt < 0f) _gApproachStartAt = now;
            _gWallIdx = 0;
            _gWalkReplanAt = now;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach plan fight=#{_st.FightN} e={(target != null ? target.E.Index : -1)} kind={_guardPlan.Kind} est={AIFmt.F(_guardPlan.EstimatedSeconds, 1)}s walls={_guardPlan.Walls.Count} firstDoor={(_guardPlan.FirstDoor.HasValue ? $"({_guardPlan.FirstDoor.Value.x},{_guardPlan.FirstDoor.Value.y})" : "-")}");
            if (_guardPlan.Walls.Count > 0)
            {
                var w0 = _guardPlan.Walls[0];
                StartGuardWalk(server, player, new int2(w0.StandX, w0.StandY), 0.8f, now, w0.DoorBefore);
            }
            else
            {
                int2 goal = target != null ? AIEdge.EnemyTile(server, target.Pos) : new int2(_guardPlan.GoalStand.x, _guardPlan.GoalStand.y);
                StartGuardWalk(server, player, goal, 1.6f, now, _guardPlan.DoorAfterLastWall ?? _guardPlan.FirstDoor);
            }
            _gPhase = GuardApproachPhase.Walk;
            _st.Stance = "동료 돕기: 접근";
        }

        if (_gApproachStartAt >= 0f && now - _gApproachStartAt > GP.MaxApproachSeconds)
        {
            FailGuardApproach(server, player, target, now, "동료 돕기 접근 10초 초과", out outIn);
            return true;
        }

        if (_gPhase == GuardApproachPhase.Walk)
            return GuardApproachWalkStep(server, player, now, sense, target, eat, GP, out outIn);

        if (_gPhase == GuardApproachPhase.DigEquip)
            return GuardApproachDigEquip(server, player, now, sense, target, eat, out outIn);

        if (_gPhase == GuardApproachPhase.DigSwing)
            return GuardApproachDigSwing(server, player, now, sense, target, eat, GP, out outIn);

        return false;
    }

    private void CompleteGuardApproach(AICombatSense.Foe target)
    {
        _gPhase = GuardApproachPhase.Done;
        _gApproachStartAt = -1f;
        _guardPlan = null;
        AIBrain.CombatScriptClearGuardPlan();
        if (target != null) AIBrain.CombatScriptGuardBreachCooldowns.ClearFoe(AIBrain.EntityKey(target.E));
    }

    private void StartGuardWalk(World server, Entity player, int2 dest, float tol, float now, (int x, int y)? segmentDoor)
    {
        var blocked = AIBrain.CombatScriptGuardBreachCooldowns.ActiveDoors(now);
        var blockedInt2 = blocked.Count > 0 ? new List<int2>(blocked.Count) : null;
        if (blockedInt2 != null)
            for (int i = 0; i < blocked.Count; i++) blockedInt2.Add(new int2(blocked[i].x, blocked[i].y));

        int2? mustPass = segmentDoor.HasValue ? new int2(segmentDoor.Value.x, segmentDoor.Value.y) : (int2?)null;
        _gWalk.ConfigureDoorOptions(
            skipCloseForTile: t => AIGuardBreach.ShouldSkipDoorClose(AIEdge.IsBaseDoor(t)),
            failOnUnopenedDoor: true,
            blockedDoors: blockedInt2,
            mustPassDoor: mustPass);
        _gWalk.Start(server, player, dest, tol, now);
    }

    private bool GuardApproachWalkStep(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, GuardBreachParams GP, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        bool hasWallsLeft = _gWallIdx < _guardPlan.Walls.Count;
        bool waitingRequiredDoor = !hasWallsLeft && (_guardPlan.DoorAfterLastWall.HasValue || (_guardPlan.Walls.Count == 0 && _guardPlan.FirstDoor.HasValue));
        if (!hasWallsLeft && !waitingRequiredDoor && target != null && !target.Blocked && target.Dist <= 2.2f && !_gWalk.HoldsDoor)
        {
            _gWalk.Stop();
            CompleteGuardApproach(target);
            return false;
        }
        if (!hasWallsLeft && target != null && now - _gWalkReplanAt >= 0.5f && !_gWalk.HoldsDoor)
        {
            _gWalkReplanAt = now;
            int2 foeTile = AIEdge.EnemyTile(server, target.Pos);
            if (math.cmax(math.abs(foeTile - _gWalk.Target)) >= 2)
                _gWalk.Retarget(server, foeTile, now);
        }

        var ws = _gWalk.Step(server, player, now, out outIn);
        if (ws == WalkStatus.Moving)
        {
            if (eat.Active)
            {
                outIn.slot = eat.Slot;
                outIn.secondary = eat.Secondary;
                outIn.primary = false;
                outIn.usePress = 0;
            }
            else if (outIn.slot < 0 && _st.MeleeSlot >= 0 && _st.MeleeSlot < 10)
            {
                outIn.slot = _st.MeleeSlot;
            }
            return true;
        }

        if (ws == WalkStatus.Arrived)
        {
            if (hasWallsLeft)
            {
                _gPhase = GuardApproachPhase.DigEquip;
                _gDigWallStartAt = now;
                _gDigProgressAt = now;
                _gDigLastHp = -1;
                _st.Stance = "동료 돕기: 벽 파기";
                return GuardApproachDigEquip(server, player, now, sense, target, eat, out outIn);
            }
            CompleteGuardApproach(target);
            return false;
        }

        // Walk Failed or Timeout
        if (_gWalk.FailedDoorTile.HasValue)
        {
            var dt = _gWalk.FailedDoorTile.Value;
            AIBrain.CombatScriptGuardBreachCooldowns.MarkDoor((dt.x, dt.y), now, GP);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach door-failed fight=#{_st.FightN} door=({dt.x},{dt.y}) reason='{_gWalk.FailReason}'");
            if (TryReplanGuardApproach(server, player, target, now, "문 미개방/실패", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, target, now, "동료 돕기 문 미개방: " + _gWalk.FailReason, out outIn);
            return true;
        }

        FailGuardApproach(server, player, target, now, "동료 돕기 경로 실패: " + _gWalk.FailReason, out outIn);
        return true;
    }

    private const float EquipTimeout = 1.5f;

    private bool GuardApproachDigEquip(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (_gWallIdx >= _guardPlan.Walls.Count)
        {
            CompleteGuardApproach(target);
            return false;
        }
        var wall = _guardPlan.Walls[_gWallIdx];
        float2 axisFace = math.normalizesafe(new float2(wall.X - wall.StandX, wall.Y - wall.StandY));
        if (eat.Active)
        {
            _gDigWallStartAt = now;
            _gDigProgressAt = now;
            outIn.slot = eat.Slot;
            outIn.secondary = eat.Secondary;
            outIn.primary = false;
            outIn.usePress = 0;
            outIn.face = axisFace;
            return true;
        }

        var em = server.EntityManager;
        if (!AICombatArms.PeekPick(server, player, _st.MeleeSlot, _st.RangedSlot, out int pickSlot, out _))
        {
            FailGuardApproach(server, player, target, now, "단일 칸 채굴 도구 없음", out outIn);
            return true;
        }
        if (pickSlot >= 10)
        {
            int moved = AICombatArms.ToHotbar(server, player, pickSlot, _st.MeleeSlot, -1, out _, _st.RangedSlot);
            if (moved < 0)
            {
                FailGuardApproach(server, player, target, now, "곡괭이 핫바 빈칸 없음", out outIn);
                return true;
            }
            pickSlot = moved;
        }
        _gPickSlot = pickSlot;
        _gTookHand = true;

        if (!IsEquippedSingleTileBreachTool(em, player, _gPickSlot))
        {
            if (now - _gDigWallStartAt > EquipTimeout)
            {
                FailGuardApproach(server, player, target, now, "곡괭이 장착 시간 초과", out outIn);
                return true;
            }
            outIn.slot = _gPickSlot;
            outIn.primary = false;
            outIn.secondary = false;
            outIn.face = axisFace;
            outIn.aim = true;
            return true;
        }

        // Wait within EquipTimeout for the server Mining condition effect to reflect the newly equipped pickaxe.
        var tr = new AITileReader(server);
        tr.Read(new int2(wall.X, wall.Y), out var cell);
        if (cell.HasWall
            && cell.Wall.tileset == wall.Tileset
            && AIWallData.TryGet(server, cell.Wall.tileset, out _, out int red, out ObjectID curObj)
            && (int)curObj == wall.WallObjId
            && AIWallData.EstimateMiningDamage(server, player, out _) <= red)
        {
            if (now - _gDigWallStartAt > EquipTimeout)
            {
                AIBrain.CombatScriptGuardBreachCooldowns.MarkWall((wall.X, wall.Y), now, GuardBreachParams.Default);
                if (TryReplanGuardApproach(server, player, target, now, "채굴력 반영 시간 초과", out bool handedToOpen))
                    return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
                FailGuardApproach(server, player, target, now, "채굴력 반영 시간 초과", out outIn);
                return true;
            }
            outIn.slot = _gPickSlot;
            outIn.primary = false;
            outIn.secondary = false;
            outIn.face = axisFace;
            outIn.aim = true;
            return true;
        }

        _gPhase = GuardApproachPhase.DigSwing;
        _gDigWallStartAt = now;
        _gDigProgressAt = now;
        _gDigLastHp = -1;
        return GuardApproachDigSwing(server, player, now, sense, target, eat, GuardBreachParams.Default, out outIn);
    }

    private bool GuardApproachDigSwing(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, GuardBreachParams GP, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (_gWallIdx >= _guardPlan.Walls.Count)
        {
            CompleteGuardApproach(target);
            return false;
        }
        var em = server.EntityManager;
        var wall = _guardPlan.Walls[_gWallIdx];
        var wallTile = new int2(wall.X, wall.Y);
        float2 axisFace = math.normalizesafe(new float2(wall.X - wall.StandX, wall.Y - wall.StandY));

        // Preserve eating frames before checking held pickaxe or dig timeouts so eating never triggers wall failure.
        if (eat.Active)
        {
            _gDigProgressAt = now;
            _gDigWallStartAt = now;
            outIn.slot = eat.Slot;
            outIn.secondary = eat.Secondary;
            outIn.primary = false;
            outIn.usePress = 0;
            outIn.face = axisFace;
            return true;
        }

        var tr = new AITileReader(server);
        tr.Read(wallTile, out var cell);

        // Wall already broken -> settle attribution and advance.
        if (!cell.HasWall)
        {
            if (_gSwungBaseWall != null)
            {
                AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
                SettleSwungBaseWall(server, now, "wall-broken", forceFinalize: false);
            }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach dig done fight=#{_st.FightN} tile=({wall.X},{wall.Y}) base={(wall.IsBaseWall ? 1 : 0)} totalBase={_st.GuardBaseWallsDug}");
            _gWallIdx++;
            if (_gWallIdx < _guardPlan.Walls.Count)
            {
                var nextW = _guardPlan.Walls[_gWallIdx];
                StartGuardWalk(server, player, new int2(nextW.StandX, nextW.StandY), 0.8f, now, nextW.DoorBefore);
                _gPhase = GuardApproachPhase.Walk;
                outIn.slot = _gPickSlot;
                return true;
            }
            StartRestoreWeapon(server, player, now);
            int2 goal = target != null ? AIEdge.EnemyTile(server, target.Pos) : new int2(_guardPlan.GoalStand.x, _guardPlan.GoalStand.y);
            bool needAfterDoor = _guardPlan.DoorAfterLastWall.HasValue;
            if (!needAfterDoor && target != null && !target.Blocked && target.Dist <= 2.2f)
            {
                CompleteGuardApproach(target);
            }
            else
            {
                StartGuardWalk(server, player, goal, 1.6f, now, _guardPlan.DoorAfterLastWall);
                _gPhase = GuardApproachPhase.Walk;
            }
            outIn.slot = _gRestoreSlot >= 0 ? _gRestoreSlot : _st.MeleeSlot;
            outIn.primary = false;
            return true;
        }

        // If the server is not currently holding our verified pickaxe (e.g. right after eating), return to DigEquip.
        if (!IsEquippedSingleTileBreachTool(em, player, _gPickSlot))
        {
            _gPhase = GuardApproachPhase.DigEquip;
            _gDigWallStartAt = now;
            return GuardApproachDigEquip(server, player, now, sense, target, eat, out outIn);
        }

        // Per-wall progress and cap timeouts.
        int curHp = AIWallData.TileEntityHealth(server, wallTile);
        if (_gDigLastHp < 0 || (curHp >= 0 && curHp < _gDigLastHp))
        {
            _gDigLastHp = curHp;
            _gDigProgressAt = now;
        }
        if (now - _gDigWallStartAt > GP.MaxSingleWallSwingSeconds || now - _gDigProgressAt > GP.DigNoProgressSeconds)
        {
            AIBrain.CombatScriptGuardBreachCooldowns.MarkWall((wall.X, wall.Y), now, GP);
            if (TryReplanGuardApproach(server, player, target, now, "벽 채굴 진척 없음", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, target, now, "벽 채굴 진척 없음/초과", out outIn);
            return true;
        }

        // Distance check: return to stand tile if pushed back beyond 1.9 tiles.
        if (math.distance(sense.Me.xz, new float2(wall.X, wall.Y)) > 1.9f)
        {
            StartGuardWalk(server, player, new int2(wall.StandX, wall.StandY), 0.8f, now, null);
            _gPhase = GuardApproachPhase.Walk;
            return true;
        }

        // Verify both input and server orientations land strictly on the planned wall tile before swinging.
        float2 serverFace = axisFace;
        if (em.Exists(player) && em.HasComponent<AnimationOrientationCD>(player))
        {
            Vector3 sf = em.GetComponentData<AnimationOrientationCD>(player).facingDirection.vec3;
            serverFace = new float2(sf.x, sf.z);
        }
        if (!AIGuardBreach.SwingHitsTargetTile(sense.Me.x, sense.Me.z, axisFace.x, axisFace.y, serverFace.x, serverFace.y, wall.X, wall.Y))
        {
            bool posOk = AIGuardBreach.SwingHitsTargetTile(sense.Me.x, sense.Me.z, axisFace.x, axisFace.y, axisFace.x, axisFace.y, wall.X, wall.Y);
            outIn.move = posOk ? float2.zero : AIBody.DirTo(sense.Me, new float2(wall.StandX, wall.StandY));
            outIn.face = axisFace;
            outIn.slot = _gPickSlot;
            outIn.aim = true;
            outIn.primary = false;
            return true;
        }

        // 7-point pre-swing recheck right before emitting primary=true.
        if (!AIWallData.TryGet(server, cell.Wall.tileset, out _, out int red, out ObjectID curObj)
            || (int)curObj != wall.WallObjId
            || cell.Wall.tileset != wall.Tileset)
        {
            if (TryReplanGuardApproach(server, player, target, now, "벽 구성 변경", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, target, now, "벽 구성 변경으로 재계획 실패", out outIn);
            return true;
        }

        var ef = AIEdge.WallFact(wallTile);
        var pf = AIWayLayer.ClassifyWall(server, player)(wallTile, curObj);
        bool isBaseNow = ef.Protected || pf.IsPlaced;
        if (!wall.IsBaseWall && isBaseNow)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach grade-upgrade fight=#{_st.FightN} tile=({wall.X},{wall.Y}) -> re-authorizing as BaseWall");
            if (TryReplanGuardApproach(server, player, target, now, "기지 벽 등급 승격 재허가", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, target, now, "기지 벽 등급 승격 재허가 거부", out outIn);
            return true;
        }

        if (wall.IsBaseWall)
        {
            if (_st.GuardBaseWallsDug + _st.GuardBaseWallsReserved >= GP.MaxBaseWallsPerFight
                || !AIDigFillDebtBook.CanWriteFor(AIPlayerSpikeMod.WorldIdNow))
            {
                FailGuardApproach(server, player, target, now, "기지 벽 예산 초과 또는 영속 저장 불가", out outIn);
                return true;
            }
        }

        int liveMiningDmg = AIWallData.EstimateMiningDamage(server, player, out _);
        if (cell.HasImmune
            || AIWallData.IsExplosive(server, curObj)
            || ef.IsDoorSide
            || IsAnyLiveDoorSideAtTile(server, wallTile, sense.Me)
            || liveMiningDmg <= red)
        {
            AIBrain.CombatScriptGuardBreachCooldowns.MarkWall((wall.X, wall.Y), now, GP);
            if (TryReplanGuardApproach(server, player, target, now, "채굴 직전 안전 재검사 차단", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, target, now, "채굴 직전 안전 재검사 차단", out outIn);
            return true;
        }

        outIn.face = axisFace;
        outIn.aim = true;
        outIn.slot = _gPickSlot;
        outIn.primary = true;
        _gTookHand = true;
        if (wall.IsBaseWall)
        {
            string worldNow = AIPlayerSpikeMod.WorldIdNow;
            if (!string.IsNullOrEmpty(worldNow))
            {
                if (_gSwungBaseWall == null || _gSwungBaseWall.Settled || _gSwungBaseWall.X != wall.X || _gSwungBaseWall.Y != wall.Y)
                {
                    _gSwungBaseWall = new SwungBaseWallRecord
                    {
                        WorldId = worldNow,
                        Who = AIAgent.Cur?.Id ?? "",
                        FightN = _st.FightN,
                        X = wall.X,
                        Y = wall.Y,
                        WallObjId = wall.WallObjId,
                        Tileset = wall.Tileset,
                    };
                }
                AIGuardBreachAttribution.ArmSend(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIMotion.SwingSeq);
            }
        }
        return true;
    }

    private static bool HasUsableSlotItem(EntityManager em, Entity player, int slot)
    {
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot < 0 || slot >= buf.Length) return false;
        var it = buf[slot];
        return it.objectID != ObjectID.None && !PlayerController.ItemIsBroken(it.objectData);
    }

    // Matches slot item AND actual EquippedObjectCD identity/variation before allowing a single-tile mining swing.
    private static bool IsEquippedSingleTileBreachTool(EntityManager em, Entity player, int slot)
    {
        if (slot < 0 || slot >= 10 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        if (!em.HasComponent<EquippedObjectCD>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot >= buf.Length) return false;
        var it = buf[slot];
        if (it.objectID == ObjectID.None || PlayerController.ItemIsBroken(it.objectData)) return false;
        var eq = em.GetComponentData<EquippedObjectCD>(player);
        if (eq.equippedSlotIndex != slot) return false;
        if (eq.containedObject.objectID != it.objectID || eq.containedObject.variation != it.variation) return false;
        var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
        if (info == null) return false;
        return AIGuardBreach.CanUseToolForBreach(info.objectType.ToString(), it.objectID.ToString());
    }

    // Directly queries all 4 orthogonal neighbors for any live door whose support axis includes wallTile (covers beyond radius 12).
    private static bool IsAnyLiveDoorSideAtTile(World server, int2 wallTile, float3 me)
    {
        int2[] n4 =
        {
            wallTile + new int2(1, 0),
            wallTile + new int2(-1, 0),
            wallTile + new int2(0, 1),
            wallTile + new int2(0, -1),
        };
        for (int i = 0; i < 4; i++)
        {
            var dv = AIEdge.DoorAt(server, n4[i], me);
            if (dv == null) continue;
            bool ew = !AIDoorPass.PassageEastWest(dv.kind, dv.variation);
            if (AIBaseEdgeCore.IsDoorSide((wallTile.x, wallTile.y), (n4[i].x, n4[i].y), ew)) return true;
        }
        return false;
    }

    private bool ReplanOutput(AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, bool handedToOpen, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (!handedToOpen) return true;
        if (_gRestoringWeapon)
        {
            outIn.slot = eat.Active ? eat.Slot : _gRestoreSlot;
            outIn.primary = false;
            outIn.secondary = eat.Active && eat.Secondary;
            if (target != null) outIn.face = AIBody.DirTo(sense.Me, target.Pos.xz);
            return true;
        }
        return false;
    }

    private bool TryReplanGuardApproach(World server, Entity player, AICombatSense.Foe target, float now, string why, out bool handedToOpen)
    {
        handedToOpen = false;
        if (target == null || AIWayLayer.Memory.InRespawnGrace(now)) return false;
        var reach = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, target.Pos), target.Id, target.E);
        if (!AICombatRules.EvaluateGuardHelp(server, player, target.E, target.Id, target.Pos, target.Dist, reach, now, AIBrain.CombatScriptRecoveryWait, out var ev, recheckWhileGuarding: true))
            return false;
        if (ev.UseRanged) return false;
        if (ev.BreachPlan == null || ev.BreachPlan.Kind == GuardWayKind.Open)
        {
            _gWalk.Stop();
            AIBody.ReleaseSuppressOwnDoorTrack();
            if (_gTookHand) StartRestoreWeapon(server, player, now);
            CompleteGuardApproach(target);
            handedToOpen = true;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach replan fight=#{_st.FightN} why='{why}' next=Open -> handoff to Fight body");
            return true;
        }
        if (ev.BreachPlan.Kind == GuardWayKind.None)
            return false;
        _gWalk.Stop();
        _guardPlan = ev.BreachPlan;
        _gPhase = GuardApproachPhase.None;
        _gWallIdx = 0;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach replan fight=#{_st.FightN} why='{why}' next={_guardPlan.Kind} walls={_guardPlan.Walls.Count}");
        return true;
    }

    private void StartRestoreWeapon(World server, Entity player, float now)
    {
        if (!_gTookHand) return;
        int targetSlot = _st.WeaponSlot;
        if (targetSlot >= 0 && targetSlot < 10 && AIBody.HeldHotbarSlot(server.EntityManager, player) != targetSlot)
        {
            _gRestoreSlot = targetSlot;
            _gRestoringWeapon = true;
            _gRestoreStartAt = now;
        }
        else
        {
            _gTookHand = false;
        }
    }

    private void AbortGuardApproach(World server, Entity player, float now, string why, bool restoreWeapon)
    {
        if (_gSwungBaseWall != null)
        {
            AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
            SettleSwungBaseWall(server, now, "abort:" + why, forceFinalize: !restoreWeapon);
        }
        if (GuardApproachActive)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach abort fight=#{_st.FightN} phase={_gPhase} why='{why}'");
            _gWalk.Stop();
            AIBody.ReleaseSuppressOwnDoorTrack();
            _gPhase = GuardApproachPhase.Done;
        }
        _gApproachStartAt = -1f;
        _guardPlan = null;
        AIBrain.CombatScriptClearGuardPlan();
        if (restoreWeapon && _gTookHand) StartRestoreWeapon(server, player, now);
        else _gTookHand = false;
    }

    private void FailGuardApproach(World server, Entity player, AICombatSense.Foe target, float now, string why, out BodyInput endOut)
    {
        AbortGuardApproach(server, player, now, why, restoreWeapon: false);
        var foeKey = target != null ? AIBrain.EntityKey(target.E) : _st.GuardTarget;
        if (foeKey.Index >= 0)
        {
            AIBrain.CombatScriptGuardBreachCooldowns.RecordFoeFailure(foeKey, now, GuardBreachParams.Default, out bool shouldReport);
            if (shouldReport)
            {
                string foeName = target != null ? target.Name : "적";
                string text = $"동료 돕기 길 뚫기 2회 실패(대상 {foeName}, 사유: {why}) — 30초 쿨다운";
                AIBrain.ReportCombatUpper(server, player, text, immediate: false);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach foe-cooldown fight=#{_st.FightN} e={foeKey.Index} reported upward: '{text}'");
            }
        }
        endOut = EndGuardHelp(why, suppressDeciderCall: true, failedFoe: target != null ? (Entity?)target.E : null);
    }

    private void SettleSwungBaseWall(World server, float now, string exitWhy, bool forceFinalize)
    {
        var w = _gSwungBaseWall;
        if (w == null || w.Settled) { _gSwungBaseWall = null; return; }
        string worldNow = AIPlayerSpikeMod.WorldIdNow;
        bool loaded = false, hasWall = true;
        if (!string.IsNullOrEmpty(worldNow) && string.Equals(worldNow, w.WorldId, StringComparison.Ordinal) && server != null && server.IsCreated)
            AIWallData.TryReadLoadedWall(server, new int2(w.X, w.Y), out loaded, out hasWall, out _);

        int swingSeq = AIMotion.SwingSeq;
        var outcome = AIGuardBreachAttribution.Evaluate(w, worldNow, swingSeq, now, forceFinalize, loaded, hasWall);
        if (outcome == BaseWallSettleOutcome.KeepWaiting) return;

        if (outcome == BaseWallSettleOutcome.RecordDebt)
        {
            AIDigFillDebtBook.EnsureWorld(w.WorldId, now);
            DigFillDebt.Of(w.Who).Add(w.X, w.Y, w.WallObjId, 0, "guard-breach", DigFillWhyKind.Other, "동료 돕기 기지 벽 돌파", placed: true);
            AIEdge.NoteSharedEscape(new int2(w.X, w.Y), w.Who, refilled: false, detail: "guard-breach");
            AIBrain.InvalidateDebtReady();
            _st.GuardBaseWallsDug++;
            w.Settled = true;
            _gSwungBaseWall = null;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach base-debt settled ({exitWhy}) fight=#{_st.FightN} tile=({w.X},{w.Y}) wall={(ObjectID)w.WallObjId} totalBase={_st.GuardBaseWallsDug}");
            return;
        }

        if (outcome == BaseWallSettleOutcome.EnqueuePending || outcome == BaseWallSettleOutcome.EnqueuePendingAwaitSwing)
        {
            bool awaitSwing = outcome == BaseWallSettleOutcome.EnqueuePendingAwaitSwing;
            if (PendingBaseWallBook.Enqueue(w.WorldId, w.Who, w.FightN, w.X, w.Y, w.WallObjId, now, awaitSwing, w.SwingSeqBefore, w.ClaimWindowUntil))
                _st.GuardBaseWallsReserved++;
            _gSwungBaseWall = null;
            return;
        }

        // ClearNoDebt
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach base-debt skipped ({exitWhy}) fight=#{_st.FightN} tile=({w.X},{w.Y}) sent={w.PrimaryTicksSent} swingSeq={swingSeq}>{w.SwingSeqBefore} win={now <= w.ClaimWindowUntil}");
        _gSwungBaseWall = null;
    }

    private void GuardApproachCleanup(World server, float now)
    {
        if (_gSwungBaseWall != null)
        {
            AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
            SettleSwungBaseWall(server, now, "cleanup", forceFinalize: true);
        }
        _gWalk.Stop();
        AIBody.ReleaseSuppressOwnDoorTrack();
    }
}
