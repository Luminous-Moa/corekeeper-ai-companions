// Fast-walk stand selection, start-failure handling, and tool-short chest seal recording for InventorySkill errands.
using System.Collections.Generic;
using Inventory;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class InventorySkill
{
    public bool IsSalvageTake => _move != null && _move.salvageTake;

    private bool GoalTake => _move.mode == "errand_take" && !_move.silentFailure && _errandGoal?.kind == GoalKind.Take;

    // Re-verifies main-base ownership, [안 씀] role, exact chest slot, and exact item stamp right before taking for batch salvage.
    private string ErrandSalvageVerify(World world)
    {
        if (!AITestSwitches.ChestSortActive) return "상자 분류 정리가 꺼져 있어 [안 씀] 상자에서 꺼내지 않음";
        var roles = AIShare.UnusedMainRoles(world, out string mainId);
        if (mainId == null || roles == null) return "본 기지 상자 용도 표를 읽을 수 없음([안 씀] 확인 불가)";
        if (AIBaseStockReader.BaseOf(_move.errandTile.x, _move.errandTile.y) != mainId) return "[안 씀] 상자가 본 기지 소속이 아님";
        string chestKey = AIPlaces.ObjectId("chest", _move.errandChest.ToString(), _move.errandTile.x, _move.errandTile.y);
        if (!roles.IsUnused(chestKey)) return "상자의 [안 씀] 용도가 해제되어 꺼내지 않음";
        var em = world.EntityManager;
        if (_errandBox == Entity.Null || !em.Exists(_errandBox) || !em.HasBuffer<InventoryBuffer>(_errandBox)) return "열어 본 [안 씀] 상자를 읽을 수 없음";
        var inv = em.GetBuffer<InventoryBuffer>(_errandBox, true);
        if (inv.Length == 0 || _move.errandSlot < 0 || _move.errandSlot >= inv[0].size) return "지정한 [안 씀] 상자 칸이 유효하지 않음";
        int absSlot = inv[0].startIndex + _move.errandSlot;
        if (!AIInventory.Read(world, _errandBox, absSlot, out var cur) || cur.objectID == ObjectID.None)
            return $"지정한 [안 씀] 상자 {_move.errandSlot}번 칸이 비어 있음";
        if (!_move.salvageStamp.Exact(AIInventory.Stamp(cur)))
            return $"지정한 [안 씀] 상자 {_move.errandSlot}번 칸의 물건이 바뀌어 꺼내지 않음";
        return null;
    }

    // Avoids HeldSlot and ChosenSlots (read-only) and prefers non-hotbar main-bag slots when taking [안 씀] items to salvage.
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

    private static bool QueueObservedOrFallback(World world, Entity player, InventoryChangeData change, out Unity.NetCode.NetworkTick postedTick)
    {
        if (AICraft.QueueInventoryChange(world, player, change, out postedTick, out _)) return true;
        postedTick = Unity.NetCode.NetworkTick.Invalid;
        return AICraft.QueueInventoryChange(world, player, change);
    }

    private void MarkUseCompleted(World world, Entity player, string reason)
    {
        if (_useCompletedMarked || world == null || !world.IsCreated || _move == null) return;
        _useCompletedMarked = true;
        AIInventory.Completed(world, player, _move, reason);
    }

    private bool UseSwapDisplaced => DirectUse && _move.from != _move.to && _move.beforeTo.objectID != ObjectID.None;

    // The displaced item lies in the source slot, and the hotbar slot holds the used item or nothing.
    private bool UseSwapInPlace(ContainedObjectsBuffer from, ContainedObjectsBuffer to)
        => AIInventory.Identity(from, _move.beforeTo) && (to.objectID == ObjectID.None || AIInventory.Identity(to, _move.beforeFrom));

    // A use cut off or failed asks once for the swap back when its hotbar swap is in place or still waits to be processed
    // (the server processes one request a tick in order, so the swap back runs after it). The result is not awaited.
    private void RestoreOnCut(World world)
    {
        if (!UseSwapDisplaced || _useRestore || Status == SkillStatus.Done || !_sent || world == null || !world.IsCreated) return;
        Entity player = _usePlayer != Entity.Null ? _usePlayer : _move.toEntity;
        if (!AIInventory.Read(world, player, _move.from, out var from) || !AIInventory.Read(world, player, _move.to, out var to)) return;
        bool waiting = _postedTick.IsValid && !AICraft.UIActionSettled(world, player, _postedTick)
            && from.EqualsExact(_move.beforeFrom) && to.EqualsExact(_move.beforeTo);
        if (!waiting && !UseSwapInPlace(from, to)) return;
        _useRestore = QueueObservedOrFallback(world, player, Create.Swap(player, player, _move.from, _move.to), out _);
        string note = _useRestore ? " · 원래 핫바로 되돌리기 요청함" : " · 원래 핫바로 되돌리기 요청을 넣지 못함";
        if (Status == SkillStatus.Failed) SetFailure(ResolveFailure().WithSuffix(note));
        else Reason += note;
    }

    private void CleanupUseRestore(World world)
    {
        RestoreOnCut(world);
        if (!DirectUse || _useCompletedMarked || world == null || !world.IsCreated || _move == null) return;
        if (!_useMarkCompleted && ConfirmedWork <= 0) return;
        Entity player = _usePlayer != Entity.Null ? _usePlayer : _move.toEntity;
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
        if (UseSwapDisplaced
            && AIInventory.Read(world, player, _move.from, out var nowFrom)
            && AIInventory.Read(world, player, _move.to, out var nowToBefore)
            && UseSwapInPlace(nowFrom, nowToBefore))
        {
            var swapBack = Create.Swap(player, player, _move.from, _move.to);
            if (QueueObservedOrFallback(world, player, swapBack, out var restoreTick))
            {
                _useRestore = true;
                _useMarkCompleted = markCompleted;
                _useRestoreFromBefore = nowFrom;
                _useRestoreToBefore = nowToBefore;
                _useRestoreSameId = nowToBefore.objectID != ObjectID.None && AIInventory.Identity(nowToBefore, nowFrom);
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
                restored = AIInventory.Identity(nowTo, _move.beforeTo)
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
}
