// Fast-walk stand selection, start-failure handling, and tool-short chest seal recording for InventorySkill errands.
using System.Collections.Generic;
using Inventory;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class InventorySkill
{
    public bool IsSalvageTake => _move != null && _move.salvageTake;

    private bool GoalTake => _move.mode == "errand_take" && !_move.silentFailure && _errandGoal?.kind == GoalKind.Take;

    // Re-verifies main-base ownership, exact chest slot, and exact item stamp right before taking for batch salvage (whether the piece may be taken: KeptNow).
    // Another piece or none in the slot: the chest's records are matched, so the next pick names the slots as they are.
    private string ErrandSalvageVerify(World world, Entity player)
    {
        if (!AITestSwitches.ChestSortActive) return "상자 분류 정리가 꺼져 있어 안 씀 장비를 꺼내지 않음";
        var roles = AIShare.UnusedMainRoles(world, out string mainId);
        if (mainId == null || roles == null) return "본 기지 상자 용도 표를 읽을 수 없어 꺼내지 않음";
        if (AIBaseStockReader.BaseOf(_move.errandTile.x, _move.errandTile.y) != mainId) return "상자가 본 기지 소속이 아님";
        var em = world.EntityManager;
        if (_errandBox == Entity.Null || !em.Exists(_errandBox) || !em.HasBuffer<InventoryBuffer>(_errandBox)) return "열어 본 상자를 읽을 수 없음";
        var inv = em.GetBuffer<InventoryBuffer>(_errandBox, true);
        if (inv.Length == 0 || _move.errandSlot < 0 || _move.errandSlot >= inv[0].size) return "지정한 상자 칸이 유효하지 않음";
        int absSlot = inv[0].startIndex + _move.errandSlot;
        string why = !AIInventory.Read(world, _errandBox, absSlot, out var cur) || cur.objectID == ObjectID.None ? $"지정한 상자 {_move.errandSlot}번 칸이 비어 있음"
            : !_move.salvageStamp.Exact(AIInventory.Stamp(cur)) ? $"지정한 상자 {_move.errandSlot}번 칸의 물건이 바뀌어 꺼내지 않음" : null;
        if (why != null) AIPlanner.UnusedMatch(world, player, _errandBox);
        return why;
    }

    // Avoids HeldSlot and ChosenSlots (read-only) and prefers non-hotbar main-bag slots when taking 안 씀 gear to salvage.
    private static List<AIInventoryMove> FilterSalvageTakeTargets(World world, Entity player, List<AIInventoryMove> targets)
    {
        int held = AIInventory.HeldSlot(world, player);
        AIInventory.ChosenSlots(out int chosenMine, out int chosenWeapon);
        var mainBag = new List<AIInventoryMove>();
        var otherNonHotbar = new List<AIInventoryMove>();
        var hotbarSafe = new List<AIInventoryMove>();
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            if (t.to == held || t.to == chosenMine || t.to == chosenWeapon) continue;
            if (t.to >= 10 && AIInventory.IsMain(world, player, t.to)) mainBag.Add(t);
            else if (t.to >= 10) otherNonHotbar.Add(t);
            else hotbarSafe.Add(t);
        }
        mainBag.AddRange(otherNonHotbar);
        mainBag.AddRange(hotbarSafe);
        return mainBag;
    }

    private AIInventoryMove ApplySalvageTakeMove(AIInventoryMove exact)
    {
        if (exact == null || !_move.salvageTake) return exact;
        exact.salvageTake = true;
        exact.salvageGoalRev = _move.salvageGoalRev;
        exact.salvageStamp = _move.salvageStamp;
        return exact;
    }

    private bool TakeErrandReplaced()
    {
        if (_move.mode != "errand_take" || _move.silentFailure || _errandGoal == null) return false;
        if (!ReferenceEquals(_errandGoal, AIGoals.Goal)) return true;
        return GoalTake && (_errandGoal.item != _move.errandItem ||
            _errandGoal.slot >= 0 && (!_move.errandExactSlot || _errandGoal.slot != _move.errandSlot));
    }

    private BodyInput CancelTakeErrand(World world, Entity player, float now)
    {
        if (_errandSub?._sent == true && _errandSub.Status == SkillStatus.Running)
        {
            _errandSub.Tick(world, player, now);
            if (_errandSub.Status == SkillStatus.Done) _errandMoved += _errandSub.ConfirmedWork;
        }
        ConfirmedWork = ConfirmedReceived = _errandMoved;
        return ErrandEnd(world, SkillStatus.Cancelled, $"꺼내기 목표가 바뀌어 중단(이전 요청 수령 확인 {_errandMoved}개)", record: false);
    }

    // 안 쓰는 물건 정리 X7b (design 5-2): the opened chest's slot of the marked piece — that very slot when the three (item · variation ·
    // durability) are there, else another slot of this chest with the three (the take moves to it); false: none (the take fails, the mark goes)
    private bool ErrandGearSlot(World world)
    {
        var inv = world.EntityManager.GetBuffer<InventoryBuffer>(_errandBox, true); if (inv.Length == 0) return false;
        var slots = new List<(int slot, string item, int variation, int amount)>();
        for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++)
            if (AIInventory.Read(world, _errandBox, i, out var x) && x.objectID != ObjectID.None) slots.Add((i - inv[0].startIndex, x.objectID.ToString(), x.variation, x.amount));
        int at = AIUnusedMove.TakeSlot(slots, _move.errandSlot, _move.errandItem.ToString(), math.max(0, _move.errandVariation), _move.errandDur);
        if (at < 0) return false;
        if (at != _move.errandSlot) Facts.Add($"표시한 칸 {_move.errandSlot}이 바뀜 — 같은 상자 칸 {at}의 같은 조각을 꺼냄");
        _move.errandSlot = at; return true;
    }

    internal static bool TryPickFastStand(World world, Entity player, IList<int2> stands, float3 chestPos, out int2 chosen)
    {
        chosen = default;
        if (stands == null || stands.Count == 0) return false;
        var close = new List<int2>(stands.Count);
        for (int i = 0; i < stands.Count; i++)
        {
            if (math.distance((float2)stands[i], chestPos.xz) <= FastChestStandMaxDist)
                close.Add(stands[i]);
        }
        if (close.Count == 0) return false;
        var plan = AIApproach.FirstCached(world, player, close, out int2 stand, out _, walkOnly: true);
        if (plan == null || !plan.Open || !AIChestWay.Reaches(plan) || plan.breaks.Count != 0) return false;
        chosen = stand;
        return true;
    }

    private BodyInput ErrandFastStartFailed(World world, Entity player, string where, string whereShape, TunnelSkill fast)
    {
        bool unseen = AIDestApproachRules.IsErrandWalkUnseenFail(ErrandFailKind.WalkBlocked, false, fast.Walk?.NoWay, false);
        var ff = fast.ResolveFailure();
        var walkWords = fast.Walk != null
            ? WalkFailWords.Carry(fast.Walk, fast.Reason, $"기억한 상자 {where}로 가지 못함: 보이는 상자까지 걷지 못함: ", "", $"기억한 상자 {whereShape}로 가지 못함: 보이는 상자까지 걷지 못함: ", "", null, null, ff.Shape, ff.ReasonTarget)
            : WalkFailWords.Of("", $"기억한 상자 {where}로 가지 못함: 보이는 상자까지 걷지 못함: {fast.Reason}", null, null, "", NavFail.None, null, "", $"기억한 상자 {whereShape}로 가지 못함: 보이는 상자까지 걷지 못함: {fast.Reason}");
        return ErrandWalkFailed(world, player, where, walkWords, fast.End, fast.Stop, fast.StopFacts, unseen);
    }

    private BodyInput? FinishFastStart(World world, Entity player, string where, string whereShape, AIBase.ChestView view)
    {
        var no = _errandWalk;
        _errandWalk = null;
        if (no.Status != SkillStatus.Done) return ErrandFastStartFailed(world, player, where, whereShape, no);
        float dist = math.distance(AIBody.Pos(world, player).xz, view.pos.xz);
        if (dist > AIBase.ChestReach) return ErrandOutOfReach(world, player, where, whereShape, dist);
        _errandBox = view.entity;
        _errandPhase = "open";
        return null;
    }

    private static void TryNoteChestToolSeal(World world, Entity player, AIBase.ChestMem memory, IList<int2> stands, bool unseen, string why)
    {
        if (stands.Count == 0 || unseen || AIBase.InWorldBase(memory.tile)) return;
        var seal = AITunnel.CheckToolShortSeal(world, player, stands);
        if (seal.Confirmed)
            AIWayLayer.Memory.NoteChestToolSeal(memory.tile, seal.NeedDamage, seal.TestedDamage, seal.BlockTiles, why);
    }

    private Unity.NetCode.NetworkTick _postedTick = Unity.NetCode.NetworkTick.Invalid;
    private float _bulkSettledAt = -1f;
    private const float UseRestoreTimeoutSeconds = 3f;
    private bool _useRestore, _useMarkCompleted, _useCompletedMarked, _useRestoreSameId;
    private float _useRestoreAt;
    private Unity.NetCode.NetworkTick _useRestoreTick = Unity.NetCode.NetworkTick.Invalid;
    private Entity _usePlayer;
    private ContainedObjectsBuffer _useRestoreFromBefore, _useRestoreToBefore;
    private SkillStatus _useEndStatus;
    private string _useEndReason = "", _useEndReasonShape = "";

    // right before a chest put or take, a drop or a give of gear is sent: the ledger's records at the slots its confirmation will name (Completed);
    // right before a sort of the bag or a chest: the records of the pieces about to change slots. What was read (null: nothing matched)
    private GearFacts MatchGear(World world, Entity player)
    {
        bool sortBag = _move.mode == "sort_bag", sortChest = _move.mode == "sort_chest";
        if (!sortBag && !sortChest)
        {
            if (!_move.IsChestTransfer && !_move.IsFloorMove) return null;
            var info = AIInventory.Info(_move.beforeFrom);
            if (!_move.salvageTake && (info == null || !AIChestSort.IsGearType((int)info.objectType))) return null;
        }
        return AIPlanner.UnusedMatch(world, player, sortChest || _move.IsChestTransfer ? _move.chest : Entity.Null);
    }

    // right after MatchGear (matched: what it read, null: nothing matched): why the batch salvage's take leaves the piece (null: it is taken)
    private string KeptNow(World world, GearFacts matched)
        => _move.salvageTake ? AIShare.SalvageKeptAt(world, _move.chest, _move.from, _move.beforeFrom.objectID, _move.beforeFrom.variation, matched) : null;

    private static bool QueueObservedOrFallback(World world, Entity player, InventoryChangeData change, out Unity.NetCode.NetworkTick postedTick)
    {
        if (AICraft.QueueInventoryChange(world, player, change, out postedTick, out _)) return true;
        postedTick = Unity.NetCode.NetworkTick.Invalid;
        return AICraft.QueueInventoryChange(world, player, change);
    }

    internal void RebindDirectUseGoal(AIGoal g)
    {
        if (DirectUse && g != null && g.kind == GoalKind.Use) _move.goal = g;
    }

    private void MarkUseCompleted(World world, Entity player, string reason)
    {
        if (world == null || !world.IsCreated || _move == null) return;
        int delta = math.max(0, ConfirmedWork - _useCommittedWork);
        if (_useCompletedMarked && delta <= 0) return;
        _useCompletedMarked = true;
        _useCommittedWork += delta;
        AIInventory.Completed(world, player, _move, reason, delta, earlyDone: DirectUseEarlyDone);
    }

    // Restores after swap if hotbar originally held another item, or if an originally empty hotbar still holds remaining stack.
    private bool UseSwapNeedsRestore(ContainedObjectsBuffer nowTo)
        => DirectUse && _move.from != _move.to
            && (_move.beforeTo.objectID != ObjectID.None || nowTo.objectID != ObjectID.None);

    // The displaced item (or empty slot) lies in the source slot, and the hotbar slot holds the used item or nothing.
    private bool UseSwapInPlace(ContainedObjectsBuffer from, ContainedObjectsBuffer to)
        => (_move.beforeTo.objectID == ObjectID.None ? from.objectID == ObjectID.None : AIInventory.Identity(from, _move.beforeTo))
            && (to.objectID == ObjectID.None || AIInventory.Identity(to, _move.beforeFrom));

    // The slots this running use holds swapped (-1: none); two equal stacks change places unseen, no pin follows them.
    internal (int from, int to) UseSwap(World world, Entity player)
        => DirectUse && Status == SkillStatus.Running && _swapped && _move.from != _move.to && !_move.beforeFrom.EqualsExact(_move.beforeTo)
            && AIInventory.Read(world, player, _move.from, out var from) && AIInventory.Read(world, player, _move.to, out var to) && UseSwapInPlace(from, to)
            ? (_move.from, _move.to) : (-1, -1);

    // A use cut off or failed asks once for the swap back when its hotbar swap is in place or still waits to be processed
    // (the server processes one request a tick in order, so the swap back runs after it). The result is not awaited.
    private void RestoreOnCut(World world)
    {
        if (!DirectUse || _move.from == _move.to || _useRestore || Status == SkillStatus.Done || !_sent || world == null || !world.IsCreated) return;
        Entity player = _usePlayer != Entity.Null ? _usePlayer : _move.toEntity;
        if (!AIInventory.Read(world, player, _move.from, out var from) || !AIInventory.Read(world, player, _move.to, out var to)) return;
        bool waiting = _postedTick.IsValid && !AICraft.UIActionSettled(world, player, _postedTick)
            && from.EqualsExact(_move.beforeFrom) && to.EqualsExact(_move.beforeTo);
        if (!waiting && !(UseSwapNeedsRestore(to) && UseSwapInPlace(from, to))) return;
        _useRestore = QueueObservedOrFallback(world, player, Create.Swap(player, player, _move.from, _move.to), out _);
        string note = _useRestore ? " · 원래 핫바로 되돌리기 요청함" : " · 원래 핫바로 되돌리기 요청을 넣지 못함";
        if (Status == SkillStatus.Failed) SetFailure(ResolveFailure().WithSuffix(note));
        else Reason += note;
    }

    private void CleanupUseRestore(World world)
    {
        if (!DirectUse || world == null || !world.IsCreated || _move == null) return;
        Entity player = _usePlayer != Entity.Null ? _usePlayer : _move.toEntity;
        if (Status == SkillStatus.Cancelled && AIInventory.RecallIdolItem(_move.beforeFrom))
        {
            int count = UseInputSent && !_recallConsumed ? AIInventory.MatchingCount(world, player, _move.beforeFrom) : -1;
            RecallCut = AIInventoryRules.RecallCut(DirectUseEarlyDone, _recallConsumed, UseInputSent, _useBefore, count);
            if (RecallCut.HasValue) UseInputSent = false;
            if (RecallCut == RecallPhase.Cancelled) Reason = "시전 중단 · 소환 우상 미소모";
            if (RecallCut == RecallPhase.Incomplete)
            {
                _recallConsumed = true;
                Reason = "소환 우상 1개 소비 후 코어 귀환 미완료";
            }
            if (RecallCut == RecallPhase.Arrived) Reason = "소환 우상 1개 소비 후 코어 귀환 완료 · 핫바 복원 확인 전 중단";
        }
        RestoreOnCut(world);
        if (_recallTeleporting) AIWarpRuntime.EndExternalTeleport();
        if (_recallConsumed && !DirectUseEarlyDone) return;
        if (_useCompletedMarked && ConfirmedWork <= _useCommittedWork) return;
        if (!_useMarkCompleted && ConfirmedWork <= _useCommittedWork) return;
        string doneReason = !string.IsNullOrEmpty(_useEndReason) ? _useEndReason : Reason ?? "";
        if (!string.IsNullOrEmpty(_swapNote) && !doneReason.Contains(_swapNote)) doneReason += " · " + _swapNote;
        MarkUseCompleted(world, player, doneReason);
    }

    private static bool MatchesRestoreSlot(ContainedObjectsBuffer current, ContainedObjectsBuffer expected)
    {
        if (expected.objectID == ObjectID.None) return current.objectID == ObjectID.None;
        return AIInventory.Identity(current, expected) && current.amount == expected.amount;
    }

    private BodyInput FinishUse(World world, Entity player, SkillStatus status, string reason, string reasonShape, bool markCompleted, string restoreNote = null)
    {
        string r = _swapNote == "" ? reason : reason + " · " + _swapNote;
        string rs = _swapNote == "" ? (reasonShape ?? reason) : (reasonShape ?? reason) + " · " + _swapNoteShape;
        if (!string.IsNullOrEmpty(restoreNote))
        {
            r += " · " + restoreNote;
            rs += " · " + restoreNote;
        }
        if (markCompleted) MarkUseCompleted(world, player, r);
        return status == SkillStatus.Failed ? Finish(status, FailureReasonFact.Fixed(r, rs)) : Finish(status, r);
    }

    private BodyInput EndUse(World world, Entity player, float now, SkillStatus status, string reason, string reasonShape = null, bool markCompleted = false)
    {
        _usePlayer = player;
        if (DirectUse && _move.from != _move.to
            && AIInventory.Read(world, player, _move.from, out var nowFrom)
            && AIInventory.Read(world, player, _move.to, out var nowToBefore)
            && UseSwapNeedsRestore(nowToBefore)
            && UseSwapInPlace(nowFrom, nowToBefore))
        {
            var swapBack = Create.Swap(player, player, _move.from, _move.to);
            if (QueueObservedOrFallback(world, player, swapBack, out var restoreTick))
            {
                _useRestore = true;
                _useMarkCompleted = markCompleted;
                _useRestoreFromBefore = nowFrom;
                _useRestoreToBefore = nowToBefore;
                _useRestoreSameId = nowToBefore.objectID != ObjectID.None && nowFrom.objectID != ObjectID.None && AIInventory.Identity(nowToBefore, nowFrom);
                _useRestoreTick = restoreTick;
                _useRestoreAt = now;
                _useEndStatus = status;
                _useEndReason = reason;
                _useEndReasonShape = reasonShape ?? reason;
                Facts.Add($"원래 핫바 복원 교환 요청: {AIInventory.Text(_move.beforeTo)} 슬롯 {_move.from} → 핫바 {_move.to}");
                return BodyInput.Idle;
            }
            Facts.Add("원래 핫바 복원 미확인(교환 요청 큐에 넣지 못함)");
            return FinishUse(world, player, status, reason, reasonShape, markCompleted, "원래 핫바 복원 미확인");
        }
        return FinishUse(world, player, status, reason, reasonShape, markCompleted);
    }

    private BodyInput UseRestoreTick(World world, Entity player, float now)
    {
        bool restored = false;
        if (AIInventory.Read(world, player, _move.to, out var nowTo)
            && AIInventory.Read(world, player, _move.from, out var nowFrom))
        {
            if (_useRestoreSameId)
            {
                bool settled = _useRestoreTick.IsValid && AICraft.UIActionSettled(world, player, _useRestoreTick);
                bool swapped = (nowTo.EqualsExact(_useRestoreFromBefore) && nowFrom.EqualsExact(_useRestoreToBefore))
                    || (MatchesRestoreSlot(nowTo, _useRestoreFromBefore) && MatchesRestoreSlot(nowFrom, _useRestoreToBefore));
                restored = settled && swapped;
            }
            else
            {
                restored = MatchesRestoreSlot(nowTo, _move.beforeTo)
                    && MatchesRestoreSlot(nowFrom, _useRestoreToBefore);
            }
        }
        if (restored)
        {
            Facts.Add("원래 핫바 복원 확인");
            return FinishUse(world, player, _useEndStatus, _useEndReason, _useEndReasonShape, _useMarkCompleted, "원래 핫바 복원 확인");
        }
        if (now - _useRestoreAt > UseRestoreTimeoutSeconds)
        {
            Facts.Add("원래 핫바 복원 미확인");
            return FinishUse(world, player, _useEndStatus, _useEndReason, _useEndReasonShape, _useMarkCompleted, "원래 핫바 복원 미확인");
        }
        return BodyInput.Idle;
    }

    private BodyInput? TryAutoBagSortNoChange(World world, Entity player, float now)
    {
        if (!_autoBagSort || !_postedTick.IsValid || !AICraft.UIActionSettled(world, player, _postedTick)) return null;
        if (_bulkSettledAt < 0f) _bulkSettledAt = now;
        if (!AIInventoryRules.AutoBagSortSettledNoChange(_autoBagSort, true, now - _bulkSettledAt, IsBulkUnchanged(world, player))) return null;
        ResultStage = "이미 정렬된 상태 확인";
        string already = "자동 가방 정렬 확인: 이미 정렬된 상태(칸 변화 없음)";
        AIInventory.Completed(world, player, _move, already, 0);
        return Finish(SkillStatus.Done, already);
    }

    private bool IsBulkUnchanged(World world, Entity player)
    {
        if (_bulkBefore == null || _move == null || _move.mode != "sort_bag") return false;
        var em = world.EntityManager;
        if (!_bulkBefore.TryGetValue(player, out var was) || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var cur = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        foreach (int i in AIInventory.CarriedSlots(world, player))
        {
            var a = i < was.Length ? was[i] : default;
            var b = i < cur.Length ? cur[i] : default;
            if (!b.EqualsExact(a)) return false;
        }
        return true;
    }

    private int ObservedTransferWithSettle(World world, Entity player)
    {
        bool settled = _move.IsChestTransfer && _postedTick.IsValid && AICraft.UIActionSettled(world, player, _postedTick);
        return settled
            ? _move.ObservedAmount(world, settled: true, sharedSource: _move.fromEntity != player, sharedDestination: _move.toEntity != player)
            : _move.ObservedAmount(world);
    }

    private BodyInput FinishScanSettle(World world, Entity player, float now, bool direct)
    {
        if (now - _scanDoneAt < 0.2f) return new BodyInput { slot = _move.to };
        string u = $"{_move.beforeFrom.objectID} 사용 확인: {(direct ? "사용 입력 뒤 " : "")}같은 물품 수량 {_useBefore}→{_scanDoneCount}";
        if (!direct) ConfirmedWork = _useBefore - _scanDoneCount;
        ResultStage = "사용(소비) 확인";
        if (!direct) { AIInventory.Completed(world, player, _move, u); return Finish(SkillStatus.Done, u); }
        return EndUse(world, player, now, SkillStatus.Done, u, markCompleted: true);
    }

    private void NoteUseSwap(World world, Entity player)
    {
        if (_move.from == _move.to) return;
        string from = AIInventory.SlotName(world, player, _move.from);
        string fromShape = AIInventory.SlotNameShape(world, player, _move.from);
        _swapNote = $"핫바 교환 확인: {AIInventory.Text(_move.beforeFrom)} {from} → 핫바 {_move.to}"
            + (_move.beforeTo.objectID == ObjectID.None ? "(빈 칸)" : $", 밀려난 {AIInventory.Text(_move.beforeTo)} → {from}");
        _swapNoteShape = $"핫바 교환 확인: {AIInventory.TextShape(_move.beforeFrom)} {fromShape} → 핫바 #"
            + (_move.beforeTo.objectID == ObjectID.None ? "(빈 칸)" : $", 밀려난 {AIInventory.TextShape(_move.beforeTo)} → {fromShape}");
        Facts.Add(_swapNote);
    }

    private BodyInput? TryEarlyDoneOnFullHunger(World world, Entity player, float now, string item)
    {
        int goalTarget = math.max(1, _move.goal?.count ?? _useTarget);
        int totalDone = math.max(0, AIInventory.MovedForGoal(_move.goal) - _useCommittedWork) + ConfirmedWork;
        if (totalDone >= goalTarget) return null;
        if (!AIFood.ShouldStopUseOnFullHunger(world, player, _move.beforeFrom.objectID, _move.beforeFrom.variation, totalDone, goalTarget)) return null;
        DirectUseEarlyDone = true;
        string earlyUsed = $"{item} {totalDone}/{goalTarget}회 사용 후 중단(배고픔 100 도달)";
        string earlyShape = $"{item} #/#회 사용 후 중단(배고픔 100 도달)";
        ResultStage = "사용(소비) 확인";
        return EndUse(world, player, now, SkillStatus.Done, earlyUsed, earlyShape, markCompleted: true);
    }

    internal RecallPhase? RecallCut { get; private set; }
    private bool _recallConsumed, _recallTeleporting, _recallCastSeen;
    private float _recallTpStart;

    private BodyInput RecallTick(World world, Entity player, float now, int count, bool target)
    {
        var em = world.EntityManager;
        var state = em.GetComponentData<PlayerState.PlayerStateCD>(player);
        bool casting = state.HasAnyState(PlayerState.PlayerStateEnum.Casting) || state.IsNextState(PlayerState.PlayerStateEnum.Casting);
        _recallCastSeen |= UseInputSent && casting;
        bool consumed = _recallConsumed || UseInputSent && count >= 0 && count < _useBefore;
        var phase = AIInventoryRules.RecallStep(_recallTeleporting, consumed, casting, _recallCastSeen,
            AIWarpRuntime.IsTeleporting(world, player), em.GetComponentData<HealthCD>(player).health > 0,
            now - (_recallTeleporting ? _recallTpStart : _useStart), math.length(AIBody.Pos(world, player).xz));
        switch (phase)
        {
            case RecallPhase.Entered:
                UseInputSent = false;
                _recallConsumed = _recallTeleporting = true;
                _recallTpStart = now;
                AIWarpRuntime.BeginExternalTeleport(now, float2.zero);
                ResultStage = "소환 우상 소비 확인, 코어 귀환 중";
                return BodyInput.Idle;
            case RecallPhase.Waiting: return BodyInput.Idle;
            case RecallPhase.Arrived:
                UseInputSent = false;
                AIWarpRuntime.EndExternalTeleport();
                _recallTeleporting = false;
                ConfirmedWork = 1;
                DirectUseEarlyDone = true;
                AIBrain.ForgetPlace("소환 우상 코어 도착");
                return EndUse(world, player, now, SkillStatus.Done, "RecallIdol 사용 확인: 3초 시전·1개 소비 후 코어(0,0) 귀환 완료", markCompleted: true);
            case RecallPhase.Incomplete:
                AIWarpRuntime.EndExternalTeleport();
                _recallTeleporting = false;
                _recallConsumed = true;
                return EndUse(world, player, now, SkillStatus.Failed, "RecallIdol 1개 소비 후 코어 귀환 미완료(사망/타임아웃/코어 미도착)", markCompleted: false);
            case RecallPhase.Cancelled:
                return EndUse(world, player, now, SkillStatus.Failed, "RecallIdol 시전이 중단되어 소비되지 않고 코어 귀환에 실패함", markCompleted: false);
        }
        bool press = !consumed && target && now - _useStart > 0.4f && count > 0;
        if (press) { _pressSlot = _move.to; _pressPrimary = false; _pressCount = count; }
        return new BodyInput { slot = _move.to, secondary = press, move = float2.zero };
    }

    private BodyInput DirectUseTick(World world, Entity player, float now)
    {
        if (_useStart < 0f) { _useStart = now; _useTarget = math.max(1, _move.count); }
        if (_scanDoneAt >= 0f) return FinishScanSettle(world, player, now, true);
        var info = AIInventory.Info(_move.beforeFrom);
        bool instrument = info?.objectType == ObjectType.Instrument;
        bool cast = !instrument && AIInventory.CastWithoutConsuming(world, _move.beforeFrom);
        bool scan = !instrument && !cast && !AIInventory.RecallIdolItem(_move.beforeFrom) && AIInventory.ScanItem(world, _move.beforeFrom);
        if (scan) DirectUseScanItem = true;
        string item = _move.beforeFrom.objectID.ToString();
        int count = AIInventory.MatchingCount(world, player, _move.beforeFrom);
        bool held = AIInventory.Read(world, player, _move.to, out var there);
        bool target = held && AIInventory.Identity(there, _move.beforeFrom);

        if (AIInventory.RecallIdolItem(_move.beforeFrom)) return RecallTick(world, player, now, count, target);
        if (UseInputSent && !instrument && !cast && count >= 0 && count < _useBefore)
        {
            int delta = _useBefore - count;
            UseInputSent = false;
            _pressSlot = -1;
            ConfirmedWork += delta;
            if (scan)
            {
                _scanDoneAt = now;
                _scanDoneCount = count;
                ResultStage = "사용(소비) 확인; 지도 마커 반영 대기";
                return new BodyInput { slot = _move.to };
            }
            if (info?.objectType == ObjectType.Eatable)
                AIExperience.Ate(world, player, _move.beforeFrom.objectID, _move.beforeFrom.variation, delta);
            Facts.Add($"{item} 사용 확인({ConfirmedWork}/{_useTarget}): 수량 {_useBefore}→{count}");
            int prevBefore = _useBefore;
            _useBefore = count;
            if (TryEarlyDoneOnFullHunger(world, player, now, item) is BodyInput earlyAfterConsume) return earlyAfterConsume;
            if (ConfirmedWork >= _useTarget || !target)
            {
                string used = _useTarget > 1
                    ? $"{item} 사용 확인: 사용 입력 뒤 같은 물품 수량 감소 누적 {ConfirmedWork}/{_useTarget}회(남은 {count})"
                    : $"{item} 사용 확인: 사용 입력 뒤 같은 물품 수량 {prevBefore}→{count}";
                ResultStage = "사용(소비) 확인";
                return EndUse(world, player, now, SkillStatus.Done, used, markCompleted: true);
            }
            _useStart = now;
            _useReleaseUntil = now + UseRepeatReleaseSeconds;
            ResultStage = $"사용(소비) 진행 중({ConfirmedWork}/{_useTarget}회)";
            return new BodyInput { slot = _move.to };
        }

        if (_useReleaseUntil >= 0f)
        {
            if (!target)
            {
                if (!instrument && !cast && !scan && ConfirmedWork > 0 && TryEarlyDoneOnFullHunger(world, player, now, item) is BodyInput earlySlotEmpty) return earlySlotEmpty;
                string used = $"{item} 사용 확인: 사용 입력 뒤 같은 물품 수량 감소 누적 {ConfirmedWork}/{_useTarget}회(칸 소진)";
                ResultStage = "사용(소비) 확인";
                return EndUse(world, player, now, SkillStatus.Done, used, markCompleted: true);
            }
            if (now < _useReleaseUntil) return new BodyInput { slot = _move.to };
            _useReleaseUntil = -1f;
        }

        if (!instrument && !cast && !scan && ConfirmedWork > 0 && !UseInputSent
            && TryEarlyDoneOnFullHunger(world, player, now, item) is BodyInput earlyBeforeNext)
            return earlyBeforeNext;

        float t = now - _useStart;
        if (!UseInputSent && !target)
        {
            if (ConfirmedWork > 0)
            {
                string used = $"{item} 사용 확인: 사용 입력 뒤 같은 물품 수량 감소 누적 {ConfirmedWork}/{_useTarget}회(칸 소진)";
                ResultStage = "사용(소비) 확인";
                return EndUse(world, player, now, SkillStatus.Done, used, markCompleted: true);
            }
            return EndUse(world, player, now, SkillStatus.Failed, $"사용 입력 전에 핫바 {_move.to}의 {item}이 사라지거나 바뀜(지금 {(held ? AIInventory.Text(there) : "읽을 수 없음")}) — 사용 입력 없음", $"사용 입력 전에 핫바 #의 {item}이 사라지거나 바뀜(지금 {(held ? AIInventory.TextShape(there) : "읽을 수 없음")}) — 사용 입력 없음");
        }
        if (t > (instrument ? 0.9f : 8f))
        {
            int goalTarget = math.max(1, _move.goal?.count ?? _useTarget);
            int totalDone = math.max(0, AIInventory.MovedForGoal(_move.goal) - _useCommittedWork) + ConfirmedWork;
            string partial = totalDone > 0 ? $"({totalDone}/{goalTarget}회 사용 확인 뒤 실패)" : "";
            if (!UseInputSent)
                return EndUse(world, player, now, SkillStatus.Failed, $"{UseNotSent}{partial} — {item}의 {(instrument ? "연주 입력 시간(0.4~0.6초)" : "8초")} 안에 실제 사용 입력이 나가지 않음", $"{UseNotSent} — {item}의 {(instrument ? "연주 입력 시간(#~#초)" : "#초")} 안에 실제 사용 입력이 나가지 않음", markCompleted: ConfirmedWork > 0);
            string unknown = instrument ? $"{item} 연주 입력(주 사용)을 보냄 — 소리·연주 결과는 관측하지 못해 확인된 결과 없음"
                : cast ? $"{item} 사용 입력(보조 사용 유지)을 보냄 — 쓰고도 줄지 않는 물품이라 수량으로 결과를 볼 수 없어 확인된 결과 없음"
                : count < 0 ? $"{item} 사용 입력을 보냈으나 8초까지 같은 물품 수량을 읽지 못해 결과를 확인하지 못함" : null;
            if (unknown != null)
            {
                ResultStage = "사용 입력 전송; 결과 미확인";
                Facts.Add(unknown);
                return EndUse(world, player, now, ConfirmedWork > 0 ? SkillStatus.Failed : SkillStatus.Done, ConfirmedWork > 0 ? $"{unknown} {partial}" : unknown, markCompleted: ConfirmedWork > 0);
            }
            if (scan)
                return EndUse(world, player, now, SkillStatus.Failed, $"사용 입력 뒤 8초 동안 {item} 수량 감소 없음{partial} — 탐지기·소환 우상은 성공하면 1개 소모; 찾을 대상이 없거나, 맞는 바이옴이 아니거나, 시전되지 않았을 수 있음", $"사용 입력 뒤 #초 동안 {item} 수량 감소 없음 — 탐지기·소환 우상은 성공하면 #개 소모; 찾을 대상이 없거나, 맞는 바이옴이 아니거나, 시전되지 않았을 수 있음", markCompleted: ConfirmedWork > 0);
            return EndUse(world, player, now, SkillStatus.Failed, $"사용 입력 뒤 8초 동안 수량 감소를 관측하지 못함({item} {_useBefore}→{count}){partial} — 재사용 대기, 지금 쓸 수 없는 상태일 수 있음", $"사용 입력 뒤 #초 동안 수량 감소를 관측하지 못함({item} #→#) — 재사용 대기, 지금 쓸 수 없는 상태일 수 있음", markCompleted: ConfirmedWork > 0);
        }
        if (t > 4f)
        {
            if (!UseInputSent) ObserveOnce("inventory-use-unsent", "사용 입력을 아직 보내지 못함");
            else if (!cast) ObserveOnce("inventory-use-sent-pending", "사용 입력 후 수량 감소를 아직 확인하지 못함");
        }
        // First input waits 0.4s for hotbar slot settle; repeat inputs in the same hotbar slot press immediately after the release gap.
        float settleDelay = ConfirmedWork > 0 ? 0f : 0.4f;
        bool press = target && (instrument ? t > 0.4f && t < 0.6f : t > settleDelay) && (instrument || cast || UseInputSent || count > 0);
        if (press) { _pressSlot = _move.to; _pressPrimary = instrument; _pressCount = count; }
        return new BodyInput { slot = _move.to, primary = press && instrument, secondary = press && !instrument };
    }
}
