// unusedfix-8 결함 A (합본 ⑧ 실기 90018423, cause-8.md 문제 2): the give skill's put-down spot and who took a put-down item.
//   A2 GiveSpotTick  after the approach (within a tile of the recipient, in view), before the put-down: every other player's spot and
//                    pickup reach (AutoPickUpItemCD) read → AIGiveSpot.Stepper. Another player in reach of the feet: a straight step to
//                    a stand point beside the recipient whose way is clear (StraightClear: walkable tiles, no object in view, no shut
//                    door), not a spot that failed before (the member's Memo); the put-down as soon as nobody else reaches the feet; a
//                    wait while crowded; MoveSeconds at most, then the put-down as before with its fact (code-review-8 중-1 · 중-2).
//                    GiveSpotSpent: those seconds are not the 20 s approach's (하-1).
//   A3 OtherTakenTail  the failure '지정 수령자 이외의 플레이어가 가져감' says who (the pickup's target entity, CaptureDelivery); the spot
//                    it was put down at is a failed spot for the retry
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static partial class AIInventory
{
    internal static string RecipientName(World world, Entity player, string name)
    {
        try { var p = Recipient(world, player, name); if (p != null && !string.IsNullOrEmpty(p.name) && p.name != "이름 모름") return p.name; } catch { }
        if (string.IsNullOrWhiteSpace(name)) return "";
        if (AITeammates.IsHostToken(name)) { string h = AIBody.HostName(); if (h != "") return h; }
        try { if (AITeammates.Target(world, player, name, out _, out _, out string tn, out _, out _, out _) && !string.IsNullOrEmpty(tn) && tn != "이름 모름") return tn; } catch { }
        return AITeammates.NormalizeTargetWhere(name);
    }

    private static SeenPlayer Recipient(World world, Entity player, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return AITeammates.Visible(world, player).Find(p => (p.maxHealth <= 0 || p.health > 0) && AITeammates.MatchesSeenPlayer(name, p));
    }

    internal static string CheckGiveRecipient(World world, Entity player, string where, out Entity target, out float3 pos, out string name, out bool live, out float dist)
    {
        target = Entity.Null; pos = default; name = ""; live = false; dist = -1f;
        if (string.IsNullOrWhiteSpace(where)) return "지정 수령자가 없음";
        if (AITeammates.IsSelf(player, where)) return "자기 자신에게는 건넬 수 없음";
        if (!AITeammates.Target(world, player, where, out target, out pos, out name, out _, out live, out _))
            return "받는 사람이 안 보임(월드에서 찾을 수 없음)";
        if (target == player) return "자기 자신에게는 건넬 수 없음";
        if (!AITeammates.IsTargetAlive(world, target)) return "지정 수령자가 쓰러져 있음";
        dist = math.distance(AIBody.Pos(world, player).xz, pos.xz);
        if (dist > AIGiveFacts.GiveMaxTrackTiles)
            return $"지정 수령자가 너무 멀리 있음({dist:F0}칸, 최대 {(int)AIGiveFacts.GiveMaxTrackTiles}칸)";
        return null;
    }

    private static void NotifyCoopGiveDelivered(World world, AIInventoryMove move, int moved)
    {
        if (move == null || move.mode != "give" || moved <= 0 || move.beforeFrom.objectID == ObjectID.None) return;
        var sender = AIAgent.Cur;
        if (sender == null) return;
        AIAgent recipient = move.recipient != Entity.Null ? AIPlayerSpikeMod.AiAgentOf(move.recipient) : null;
        if (recipient == null && !string.IsNullOrWhiteSpace(move.recipientName)) recipient = AIAgent.Find(move.recipientName);
        if (recipient == null && !string.IsNullOrWhiteSpace(move.goal?.where)) recipient = AIAgent.Find(move.goal.where);
        if (recipient == null) return;
        AIPlanner.OnCoopItemDelivered(sender.Id, recipient.Id, move.beforeFrom.objectID.ToString(), moved, UnityEngine.Time.realtimeSinceStartup);
    }

    internal static void NotifyGiveIntercepted(World world, Entity senderPlayer, AIInventoryMove move, Entity otherTaker, int count, float now)
    {
        if (move == null || move.mode != "give" || count <= 0 || move.beforeFrom.objectID == ObjectID.None
            || otherTaker == Entity.Null || otherTaker == senderPlayer) return;
        var sender = AIAgent.Cur;
        if (sender == null) return;
        var taker = AIPlayerSpikeMod.AiAgentOf(otherTaker);
        if (taker == null || ReferenceEquals(taker, sender)) return;
        string intended = !string.IsNullOrWhiteSpace(move.recipientName) ? move.recipientName : RecipientName(world, senderPlayer, move.goal?.where);
        AIPlanner.OnGiveInterceptedByOther(sender.Id, taker.Id, intended, move.beforeFrom.objectID.ToString(), count, now);
    }

    // Pure metadata check: returns a clear Korean explanation when the item's ObjectType is not usable via this mod's use action.
    internal static string InvalidUseWhy(ObjectID item, int variation = 0)
    {
        if (item == ObjectID.None) return null;
        var info = PugDatabase.GetObjectInfo(item, variation) ?? (variation != 0 ? PugDatabase.GetObjectInfo(item, 0) : null);
        if (info == null || UseKind(info)) return null;
        return AIInventoryRules.InvalidUseReason(item.ToString(), info.objectType.ToString());
    }
}

public sealed partial class InventorySkill
{
    public bool PreSendSightLost { get; private set; }
    internal bool IsGiveMode => _move != null && _move.mode == "give";
    internal bool IsGiveTo(Entity recipient) => _sent && _move != null && _move.mode == "give" && recipient != Entity.Null && _move.recipient == recipient;
    internal bool TryMatchActiveGiveFloor(Entity floor, out Entity recipient)
    {
        recipient = Entity.Null;
        if (!_sent || Status != SkillStatus.Running || _move == null || _move.mode != "give"
            || _floor == Entity.Null || _floor != floor || _move.recipient == Entity.Null) return false;
        recipient = _move.recipient;
        return true;
    }
    internal override bool TryGetActiveDigFillMine(out int wallObjId, out int2 tile)
    {
        if (_errandWalk != null) return _errandWalk.TryGetActiveDigFillMine(out wallObjId, out tile);
        wallObjId = 0;
        tile = default;
        return false;
    }
    internal override bool TryGetActiveRootTile(out int2 tile)
    {
        if (_errandWalk != null && _errandWalk.Status == SkillStatus.Running) return _errandWalk.TryGetActiveRootTile(out tile);
        tile = default;
        return false;
    }
    internal override bool HasDugCellFor(int wallObjId, float2 posXZ, float radius = 2.5f) =>
        _errandWalk != null && _errandWalk.HasDugCellFor(wallObjId, posXZ, radius);
    private float2 _walkTargetPos;
    private readonly AIGiveSpot.Stepper _spot = new AIGiveSpot.Stepper();

    private bool EnsureWalkTarget(World world, Entity player, float3 position, float reach, bool reached, float now)
    {
        if (!_walk.Active)
        {
            if (reached) return true;
            _walkTargetPos = position.xz;
            _walk.Start(world, player, AIBody.TileOf(position), math.max(0.2f, reach - 0.2f), now);
            return false;
        }
        if (!reached && math.distance(position.xz, _walkTargetPos) >= 1.5f)
        {
            _walkTargetPos = position.xz;
            _walk.Retarget(world, AIBody.TileOf(position), now);
        }
        return false;
    }

    private BodyInput FinishGiveStale(FailureReasonFact stale)
    {
        if (_move.mode == "give" && stale.Text == AIGiveSpot.RecipientStaleWords) PreSendSightLost = true;
        return Finish(SkillStatus.Failed, stale);
    }
    private Entity _otherTaker = Entity.Null;
    private int _otherTakerBefore = -1;
    private bool _otherPickupReceipt;
    private float _otherFirstSeenAt;
    private static readonly Dictionary<string, AIGiveSpot.Memo> _spotMemo = new Dictionary<string, AIGiveSpot.Memo>();
    // keyed by the member Id (code-review-8 재검수 신-하-3); no member: a memo of its own that nothing keeps
    private static AIGiveSpot.Memo SpotMemo
    {
        get { string k = AIAgent.Cur?.Id; if (string.IsNullOrEmpty(k)) return new AIGiveSpot.Memo(); if (!_spotMemo.TryGetValue(k, out var m)) _spotMemo[k] = m = new AIGiveSpot.Memo(); return m; }
    }
    // the member's character / world reset (AIInventory.Reset): its failed spots go with the world
    internal static void ClearSpotMemo() { string k = AIAgent.Cur?.Id; if (!string.IsNullOrEmpty(k)) _spotMemo.Remove(k); }
    private float GiveSpotSpent(float now) => _spot.Spent(now);

    // the giver can walk straight from (from) to (x, y): every tile on the line walkable, no object in view on it, no shut door
    // tiles · blocked · doors are read once per GiveSpotTick (code-review-8 재검수 신-하-1)
    private static bool StraightClear(AITileReader tiles, HashSet<int2> blocked, Dictionary<int2, DoorFact> doors, float3 from, float x, float y)
    {
        int2 own = AIBody.TileOf(from);
        float len = math.distance(from.xz, new float2(x, y)); int n = math.max(1, (int)math.ceil(len / 0.25f));
        for (int i = 1; i <= n; i++)
        {
            float t = i / (float)n; int2 c = AIBody.TileOf(new float3(math.lerp(from.x, x, t), from.y, math.lerp(from.z, y, t)));
            if (math.all(c == own)) continue;
            if (!tiles.Walkable(c) || blocked.Contains(c)) return false;
            if (doors.TryGetValue(c, out var dv) && !dv.IsOpen) return false;
        }
        return true;
    }

    // null: put down now; else the step aside / the wait of this tick
    private BodyInput? GiveSpotTick(World world, Entity player, float3 recipientPosition, float now)
    {
        var em = world.EntityManager; var self = AIBody.Pos(world, player);
        var others = new List<AIGiveSpot.Other>();
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<AutoPickUpItemCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
            foreach (var e in entities)
            {
                if (e == player || e == _move.recipient) continue;
                var at = em.GetComponentData<LocalTransform>(e).Position;
                others.Add(new AIGiveSpot.Other { Name = AITeammates.PlayerName(em, e), X = at.x, Y = at.z, Reach = em.GetComponentData<AutoPickUpItemCD>(e).pickupDistance });
            }
        var memo = SpotMemo;
        var tiles = new AITileReader(world); var blocked = AIObjects.BlockedInView(world, player, out _);
        var doors = AIDoorFacts.InWindowFactsLastByTile(world, AIBody.TileOf(recipientPosition), 3);
        var st = _spot.Tick(now, self.x, self.z, recipientPosition.x, recipientPosition.z, others, (x, y) => StraightClear(tiles, blocked, doors, self, x, y), memo.Avoid(now), memo);
        if (!string.IsNullOrEmpty(st.Fact)) Facts.Add(st.Fact);
        if (st.Do == AIGiveSpot.Do.Drop) return null;
        if (st.Do == AIGiveSpot.Do.Wait) return BodyInput.Idle;
        return new BodyInput { move = new float2(st.DirX, st.DirY), slot = -1 };
    }

    // A3: " — 가져간 쪽 <name>" when the pickup's target entity was seen (else ""); the put-down spot is kept as failed for the retry
    private string OtherTakenTail(World world, float now)
    {
        SpotMemo.Fail(_dropPosition.x, _dropPosition.z, now);
        if (_otherTaker == Entity.Null) { PrepareFailure(AIGiveSpot.OtherTakenWords + "(재전송 없음)"); return ""; }
        var em = world.EntityManager;
        if (em.Exists(_otherTaker))
        {
            PrepareFailure(AIGiveSpot.OtherTakenWords + $"(재전송 없음) — 가져간 쪽 {AITeammates.PlayerName(em, _otherTaker)}(Entity(#:#))");
            return $" — 가져간 쪽 {AITeammates.PlayerName(em, _otherTaker)}({_otherTaker})";
        }
        PrepareFailure(AIGiveSpot.OtherTakenWords + "(재전송 없음) — 가져간 쪽 Entity(#:#)");
        return $" — 가져간 쪽 {_otherTaker}";
    }
}

public abstract partial class InventoryDeliveryWatchSystem : SystemBase
{
    protected abstract bool SourcePhase { get; }
    private readonly List<InventorySkill> _watching = new List<InventorySkill>();
    internal void Watch(InventorySkill skill) { if (!_watching.Contains(skill)) _watching.Add(skill); }
    internal void Forget(InventorySkill skill) { _watching.Remove(skill); }
    internal bool TryGetActiveGiveRecipient(Entity floor, out Entity recipient)
    {
        recipient = Entity.Null;
        if (floor == Entity.Null || _watching.Count == 0) return false;
        for (int i = 0; i < _watching.Count; i++)
        {
            if (_watching[i].TryMatchActiveGiveFloor(floor, out recipient)) return true;
        }
        return false;
    }
    protected sealed override void OnUpdate()
    {
        if (_watching.Count == 0) return;
        EntityManager.CompleteAllTrackedJobs();
        for (int i = _watching.Count - 1; i >= 0; i--)
        {
            var skill = _watching[i];
            if (!skill.DeliveryWatchActive(World)) { _watching.RemoveAt(i); continue; }
            skill.CaptureDelivery(World, SourcePhase);
        }
    }
}

// The game queues pickup transfers in PickUpItemSystem, then consumes them inside this group.
[DisableAutoCreation]
[UpdateInGroup(typeof(InventorySystemGroup))]
[UpdateBefore(typeof(InventoryUpdateSystem))]
public sealed partial class InventoryDeliveryObservationSystem : InventoryDeliveryWatchSystem
{
    protected override bool SourcePhase => false;
}

// Capture the sender's block target before auto-pickup replaces it with the receiver.
[DisableAutoCreation]
[UpdateInGroup(typeof(Unity.NetCode.PredictedSimulationSystemGroup))]
[UpdateBefore(typeof(FacilityPickupSuppressPreSystem))]
[UpdateBefore(typeof(PickUpItemSystem))]
public sealed partial class InventoryDeliverySourceObservationSystem : InventoryDeliveryWatchSystem
{
    protected override bool SourcePhase => true;
}
