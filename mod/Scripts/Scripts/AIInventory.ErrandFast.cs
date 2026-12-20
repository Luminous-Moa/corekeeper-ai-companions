// Fast-walk stand selection, start-failure handling, and tool-short chest seal recording for InventorySkill errands.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class InventorySkill
{
    private bool GoalTake => _move.mode == "errand_take" && !_move.silentFailure && _errandGoal?.kind == GoalKind.Take;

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
}
