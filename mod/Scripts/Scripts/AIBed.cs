// AIBed — sleeping in a bed as a life choice (2026-11-08 선택지 공백 M2; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-08-선택지누락점검/agreement.md). Graph: game:bed-sleep (Bed 4760, acceptance:B-world-tools122).
//
// Game rules (decompiled game code):
// - ClaimBedSystem: a player standing within 0.4 tiles (lengthsq < 0.16) of a bed's sleeping point (bed position +
//   OccupiableCD offset for the bed's DirectionCD, Sleep.GetOffsetAndFacingDirectionFromOccupiable) claims the bed when it
//   is unclaimed (ClaimedByPlayerGuidCD.playerGuid = the player's PlayerGuidCD) and, with no enemy within 15 tiles
//   (HasAnyNearbyEnemy; cattle and befriended factions excepted), pushes PlayerStateEnum.Sleep (TrySleepInClaimedBed).
//   A bed claimed by another player is not slept in (an emote only). There is no button: standing on the spot is the input.
// - Sleep.EnterState adds HealOverTimePercentage 20 (more with ExtraHealFromSleepPercentage) while asleep; after 2 s the
//   quality-sleep timer may add buffs (BuffsFromQualitySleep). Sleep.UpdateState pops the state when the player moves
//   (targetMovementVelocity > 0.1 after 0.3 s) or leaves the spot, so the next action that walks wakes the character.
// A sleep goal goes to the nearest visible bed that is mine or free (SleepBed, the one row ScriptSleepRow gives); the skill
// only walks onto the spot, stands still and reports what the game state shows (asleep or not, health).
using System;
using System.Collections.Generic;
using PlayerState;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIBed
{
    public const float SleepPoint = 0.35f;      // inside the game's 0.4-tile claim/sleep radius
    public const float MaxSleepSeconds = 60f;   // one choice sleeps at most this long; the model can choose again
    public const float QualitySleepSeconds = 2f;   // Sleep: quality-sleep buffs may come only after 2 s asleep (review L10)
    public const float StepOffTimeoutSeconds = 3f;
    public const float StepOffArrive = 0.35f;

    // Returns an open adjacent floor tile to step off to when standing on a static solid object, or null if clear or boxed in.
    public static Func<World, Entity, float3, int2?> FindStepOffTile;

    public sealed class BedView
    {
        public Entity entity; public ObjectID id; public float3 pos, point; public int2 tile; public float dist;
        public bool claimed, mine;
    }

    private static bool Guid(World w, Entity e, out Unity.Entities.Hash128 guid)
    {
        guid = default;
        if (!w.EntityManager.HasComponent<PlayerGuidCD>(e)) return false;
        guid = w.EntityManager.GetComponentData<PlayerGuidCD>(e).Value; return true;
    }

    // The sleeping point (Sleep.GetOffsetAndFacingDirectionFromOccupiable): position + the OccupiableCD offset of the
    // bed's direction variation (0 forward, 1 right, 2 back, 3 left).
    public static float3 Point(World w, Entity bed)
    {
        var em = w.EntityManager;
        float3 pos = em.GetComponentData<LocalTransform>(bed).Position;
        if (!em.HasComponent<DirectionCD>(bed) || !em.HasComponent<OccupiableCD>(bed)) return pos;
        float3 d = em.GetComponentData<DirectionCD>(bed).direction;
        var o = em.GetComponentData<OccupiableCD>(bed);
        switch (DirectionBasedOnVariationCD.GetVariationFromDirection(new int2((int)math.round(d.x), (int)math.round(d.z))))
        {
            case 0: return pos + o.occupyOffsetForward;
            case 1: return pos + o.occupyOffsetRight;
            case 2: return pos + o.occupyOffsetBack;
            case 3: return pos + o.occupyOffsetLeft;
            default: return pos;
        }
    }

    public static List<BedView> BedsInView(World w, Entity player)
    {
        var res = new List<BedView>();
        var em = w.EntityManager;
        float3 me = AIBody.Pos(w, player);
        bool hasGuid = Guid(w, player, out var myGuid);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<BedCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var v = new BedView { entity = e, id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None, pos = p, tile = AIBody.TileOf(p), dist = math.distance(me.xz, p.xz), point = Point(w, e) };
                if (em.HasComponent<ClaimedByPlayerGuidCD>(e))
                {
                    var c = em.GetComponentData<ClaimedByPlayerGuidCD>(e);
                    v.claimed = c.isClaimed; v.mine = c.isClaimed && hasGuid && c.playerGuid.Equals(myGuid);
                }
                res.Add(v);
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    // The bed a sleep goal goes to: the first of BedsInView that is mine or free (AIBedChoice.First); null and why when none
    // is. The report's can_do.sleep reads the same choice.
    public static BedView SleepBed(World w, Entity player, out string why)
    {
        var beds = BedsInView(w, player);
        int i = AIBedChoice.First(beds.ConvertAll(b => (b.claimed, b.mine)), out why);
        return i < 0 ? null : beds[i];
    }

    // The sleep goal's one row: the bed SleepBed chooses (kind sleep, the skill's key, progress). None for another goal (why
    // null) or when no bed is chosen (why: AIBedChoice's absence reason).
    public static AICandidate ScriptSleepRow(World w, Entity player, out string why)
    {
        why = null;
        if (AIGoals.Goal?.kind != GoalKind.Sleep) return null;
        var bed = SleepBed(w, player, out why);
        if (bed == null) return null;
        return new AICandidate { kind = "sleep", key = $"sleep:{bed.entity.Index}:{bed.entity.Version}", entity = bed.entity, tile = bed.tile, progress = true };
    }

    public static string HealthText(World w, Entity player)
    {
        if (!w.EntityManager.HasComponent<HealthCD>(player)) return "체력 모름";
        var h = w.EntityManager.GetComponentData<HealthCD>(player); return $"체력 {h.health}/{h.maxHealth}";
    }

    public static string Stale(World w, Entity p, AICandidate c)
    {
        var bed = BedsInView(w, p).Find(b => b.entity == c.entity);
        return bed == null ? "선택한 침대가 지금 보이지 않음" : bed.claimed && !bed.mine ? "선택한 침대를 다른 플레이어가 차지함" : null;
    }

    public static AISkill Make(AICandidate c)
    {
        var s = new SleepSkill(c.entity);
        if (!string.IsNullOrEmpty(c.key)) s.SetWorkKey(c.key, FailureWorkKeyFact.Named(c.key, "sleep:#:#"));
        return s;
    }

    public static bool Asleep(World w, Entity player) =>
        w.EntityManager.HasComponent<PlayerStateCD>(player) && w.EntityManager.GetComponentData<PlayerStateCD>(player).HasAnyState(PlayerStateEnum.Sleep);
}

// Walk next to the bed, step onto its sleeping point and stand still; the game claims the bed and puts the character to
// sleep. Done when health is full or MaxSleepSeconds pass asleep; the result says whether the game state showed sleep.
// SawSleep stays true once the game state showed Sleep, whatever ends the skill after (a cancel too). Every end's reason,
// a cancel's or a start failure's too, is made at the body's cleanup: whether sleep was seen and the health at start and end
// ("모름" when not read).
public class SleepSkill : AISkill, ILifeResult
{
    private readonly Entity _bed;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private bool _wasAsleep, _ended, _steppingOff;
    private float _onPointAt = -1f, _asleepAt = -1f, _stepAt = -1f, _stepOffAt = -1f;
    private int _hp0 = -1;
    private Entity _player;
    private string _doneReason;
    private int2 _stepOffTile;
    private float2 _stepOffGoal;
    public bool SawSleep => _wasAsleep;
    public int ConfirmedWork { get; private set; }
    public int ConfirmedReceived => 0;
    public int RequestedWork => 1;
    public string ResultStage { get; private set; } = "not_asleep";
    public SleepSkill(Entity bed) { _bed = bed; Name = "침대에서 자기"; SetWorkKey($"sleep:{bed.Index}:{bed.Version}", FailureWorkKeyFact.Named($"sleep:{bed.Index}:{bed.Version}", "sleep:#:#")); }

    public override bool Start(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        _player = player;
        if (!em.Exists(_bed) || !em.HasComponent<LocalTransform>(_bed)) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed("침대가 없음")); return false; }
        _hp0 = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : -1;
        var point = AIBed.Point(server, _bed);
        Facts.Add($"침대 {_bed.Index}:{_bed.Version} 잠자리 ({point.x:F1},{point.z:F1}), {AIBed.HealthText(server, player)}");
        if (math.distance(AIBody.Pos(server, player).xz, point.xz) > 1.5f)
            _walk.Start(server, player, AIBody.TileOf(em.GetComponentData<LocalTransform>(_bed).Position), 1.2f, now);
        return true;
    }

    // the end's reason: why it ended, whether sleep was seen, the health at start and now
    private FailureReasonFact EndFact(World w, FailureReasonFact whyFact)
    {
        var em = w.EntityManager;
        bool hasHp = em.Exists(_player) && em.HasComponent<HealthCD>(_player);
        string now = hasHp ? $"{em.GetComponentData<HealthCD>(_player).health}/{em.GetComponentData<HealthCD>(_player).maxHealth}" : "모름";
        string hp0 = _hp0 >= 0 ? _hp0.ToString() : "모름";
        string tail = $"잠듦 확인 {(_wasAsleep ? "예" : "아니오")}, 체력 {hp0}→{now}";
        string tailShape = $"잠듦 확인 {(_wasAsleep ? "예" : "아니오")}, 체력 {(_hp0 >= 0 ? "#" : "모름")}→{(hasHp ? "#/#" : "모름")}";
        return whyFact.AppendBodyTail(" — ", FailureReasonFact.Fixed(tail, tailShape));
    }

    private BodyInput BeginStepOffOrDone(World w, Entity p, float now, string reason)
    {
        var finder = AIBed.FindStepOffTile;
        if (finder != null)
        {
            float3 me = AIBody.Pos(w, p);
            int2? dest = null;
            try { dest = finder(w, p, me); } catch { }
            if (dest.HasValue)
            {
                int2 cur = AIBody.TileOf(me);
                int2 t = dest.Value;
                int2 d = t - cur;
                _steppingOff = true;
                _doneReason = reason;
                _stepOffTile = t;
                _stepOffGoal = d.x != 0 && d.y == 0 ? new float2(t.x, me.z)
                    : d.y != 0 && d.x == 0 ? new float2(me.x, t.y)
                    : (float2)t;
                _stepOffAt = now;
                Facts.Add($"기상 후 빈 바닥 ({t.x},{t.y})으로 내려오기 시도");
                return new BodyInput { move = math.normalizesafe(_stepOffGoal - me.xz), slot = -1 };
            }
        }
        return Finish(SkillStatus.Done, reason);
    }

    public override BodyInput Tick(World w, Entity p, float now)
    {
        var em = w.EntityManager;
        if (!em.Exists(_bed) || !em.HasComponent<LocalTransform>(_bed)) return Finish(_wasAsleep ? SkillStatus.Done : SkillStatus.Failed, "침대가 사라짐");
        if (_steppingOff)
        {
            float3 meOff = AIBody.Pos(w, p);
            int2 curOff = AIBody.TileOf(meOff);
            bool arrived = (math.all(curOff == _stepOffTile) && math.distance(meOff.xz, _stepOffGoal) <= AIBed.StepOffArrive)
                || math.distance(meOff.xz, (float2)_stepOffTile) <= AIBed.StepOffArrive;
            if (arrived)
            {
                Facts.Add($"기상 후 빈 바닥 ({_stepOffTile.x},{_stepOffTile.y})으로 내려옴");
                return Finish(SkillStatus.Done, _doneReason);
            }
            if (now - _stepOffAt >= AIBed.StepOffTimeoutSeconds)
            {
                Facts.Add("기상 완료(빈 바닥 내려오기 미확인)");
                return Finish(SkillStatus.Done, _doneReason);
            }
            return new BodyInput { move = math.normalizesafe(_stepOffGoal - meOff.xz), slot = -1 };
        }
        bool asleep = AIBed.Asleep(w, p);
        if (asleep && !_wasAsleep) { _wasAsleep = true; _asleepAt = now; ConfirmedWork = 1; ResultStage = "asleep"; Facts.Add($"게임 상태 Sleep 확인 ({AIBed.HealthText(w, p)})"); }
        if (_wasAsleep)
        {
            var h = em.HasComponent<HealthCD>(p) ? em.GetComponentData<HealthCD>(p) : default;
            if (!asleep) return BeginStepOffOrDone(w, p, now, "잠에서 깸(게임 상태 Sleep 해제)");
            if (h.maxHealth > 0 && h.health >= h.maxHealth && now - _asleepAt >= AIBed.QualitySleepSeconds) return BeginStepOffOrDone(w, p, now, "체력 가득(잠든 뒤 " + AIBed.QualitySleepSeconds.ToString("F0") + "초 이상)");
            if (now - _asleepAt >= AIBed.MaxSleepSeconds) return BeginStepOffOrDone(w, p, now, $"{AIBed.MaxSleepSeconds:F0}초 잠");
            return new BodyInput { slot = -1 };   // stand still: any move would wake
        }
        float3 me = AIBody.Pos(w, p);
        float3 point = AIBed.Point(w, _bed);
        float d = math.distance(me.xz, point.xz);
        if (_walk.Active)
        {
            var st = _walk.Step(w, p, now, out var walkIn, arriveNow: d <= 1.5f, holdSlot: -1);
            if (st == WalkStatus.Failed) { NoteWalk(_walk.Words("침대로 가지 못함: ")); return Finish(SkillStatus.Failed, Failure, _walk.FailCode); }
            if (st == WalkStatus.Moving) return walkIn;
            _walk.Stop();
        }
        if (d > AIBed.SleepPoint)
        {
            if (_stepAt < 0f) _stepAt = now;
            if (now - _stepAt > 4f) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"잠자리에 올라서지 못함(남은 거리 {d:F2}칸)", "잠자리에 올라서지 못함(남은 거리 #칸)"));
            _onPointAt = -1f;
            return new BodyInput { move = math.normalize(point.xz - me.xz), slot = -1 };
        }
        if (_onPointAt < 0f) _onPointAt = now;
        if (now - _onPointAt > 5f)
        {
            bool claimedByOther = false;
            if (em.HasComponent<ClaimedByPlayerGuidCD>(_bed) && em.HasComponent<PlayerGuidCD>(p))
            { var c = em.GetComponentData<ClaimedByPlayerGuidCD>(_bed); claimedByOther = c.isClaimed && !c.playerGuid.Equals(em.GetComponentData<PlayerGuidCD>(p).Value); }
            return Finish(SkillStatus.Failed, claimedByOther
                ? FailureReasonFact.Fixed("다른 플레이어가 차지한 침대라 잠들지 않음")
                : FailureReasonFact.Fixed("잠자리에 5초 서 있었으나 잠들지 않음(근처 적 등 게임 조건 미충족 가능)", "잠자리에 #초 서 있었으나 잠들지 않음(근처 적 등 게임 조건 미충족 가능)"));
        }
        return new BodyInput { slot = -1 };
    }

    public override string Progress(World server, Entity player) => _steppingOff ? "침대에서 내려오는 중" : _wasAsleep ? $"자는 중, {AIBed.HealthText(server, player)}" : _walk.Active ? "침대로 가는 중" : "잠자리에 서는 중";
    public override void Cleanup(World server)
    {
        _walk.Stop();
        if (_ended) return;
        _ended = true;
        var merged = EndFact(server, ResolveFailure());
        SetFailure(merged);
        Facts.Add(merged.Text);
    }
}
