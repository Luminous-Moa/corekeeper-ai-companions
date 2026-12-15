// unusedfix-8 결함 A (합본 ⑧ 실기 90018423, cause-8.md 문제 2): the give skill's put-down spot and who took a put-down item.
//   A2 GiveSpotTick  after the approach (within a tile of the recipient, in view), before the put-down: every other player's spot and
//                    pickup reach (AutoPickUpItemCD) read → AIGiveSpot.Stepper. Another player in reach of the feet: a straight step to
//                    a stand point beside the recipient whose way is clear (StraightClear: walkable tiles, no object in view, no shut
//                    door), not a spot that failed before (the member's Memo); the put-down as soon as nobody else reaches the feet; a
//                    wait while crowded; MoveSeconds at most, then the put-down as before with its fact (code-review-8 중-1 · 중-2).
//                    GiveSpotSpent: those seconds are not the 20 s approach's (하-1).
//   A3 OtherTakenTail  the failure '지정 수령자 이외의 플레이어가 가져감' says who (the pickup's target entity, CaptureDelivery); the spot
//                    it was put down at is a failed spot for the retry
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public sealed partial class InventorySkill
{
    private readonly AIGiveSpot.Stepper _spot = new AIGiveSpot.Stepper();
    private Entity _otherTaker = Entity.Null;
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
    private static bool StraightClear(AITileReader tiles, HashSet<int2> blocked, Dictionary<int2, (Entity e, ObjectID id, int variation)> doors, float3 from, float x, float y)
    {
        int2 own = AIBody.TileOf(from);
        float len = math.distance(from.xz, new float2(x, y)); int n = math.max(1, (int)math.ceil(len / 0.25f));
        for (int i = 1; i <= n; i++)
        {
            float t = i / (float)n; int2 c = AIBody.TileOf(new float3(math.lerp(from.x, x, t), from.y, math.lerp(from.z, y, t)));
            if (math.all(c == own)) continue;
            if (!tiles.Walkable(c) || blocked.Contains(c)) return false;
            if (doors.TryGetValue(c, out var dv) && !AIDoorPass.IsOpen(dv.variation)) return false;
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
        var doors = AIDoorFacts.InWindowLastByTile(world, AIBody.TileOf(recipientPosition), 3);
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
