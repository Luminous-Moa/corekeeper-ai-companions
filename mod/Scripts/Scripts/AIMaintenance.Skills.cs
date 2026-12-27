// Maintenance skills: station approach, repair, upgrade, recovery, salvage, and salvage return.
using Unity.Entities;
using Unity.Mathematics;

public abstract class MaintenanceStationSkill : AISkill
{
    protected readonly MaintenanceRequest _request;
    protected string _phase = "created";
    private readonly string _arrivalPhase;
    private readonly AIWalkStep _walk = new AIWalkStep();
    internal long PendingRun => _request?.PendingRun ?? 0;
    protected virtual bool NeedsStation => true;

    protected MaintenanceStationSkill(MaintenanceRequest request, string name, string arrivalPhase)
    {
        _request = request; Name = name;
        string key = request?.Key ?? "maintain:missing";
        SetWorkKey(key, FailureWorkKeyFact.Named(key, request?.NormalizedKey ?? key));
        _arrivalPhase = arrivalPhase;
    }
    public sealed override bool Start(World world, Entity player, float now)
    {
        string stale = AIMaintenance.StaleRequest(world, player, _request);
        if (stale != null) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(stale, AIMaintenance.LastFailShape ?? stale)); return false; }
        if (NeedsStation && math.distance(AIBody.Pos(world, player).xz, (float2)_request.Tile) > AICraft.StationRange)
        {
            _walk.Start(world, player, _request.Tile, AICraft.StationRange - 0.2f, now);
            _phase = "approach";
        }
        else _phase = _arrivalPhase;
        return true;
    }
    public sealed override BodyInput Tick(World world, Entity player, float now)
    {
        if (_phase == "approach")
        {
            var status = _walk.Step(world, player, now, out var walkIn, holdSlot: -1);
            if (status == WalkStatus.Failed) return FinishWalkFail(_walk, "정비 시설 접근 실패: ");
            if (status != WalkStatus.Arrived) return walkIn;
            _walk.Stop(); _phase = _arrivalPhase;
        }
        return WorkTick(world, player, now);
    }
    protected abstract BodyInput WorkTick(World world, Entity player, float now);
    public override void Cleanup(World world) => _walk.Stop();
}

// One exact bag item -> the station's empty slot (normal MoveAmount) -> the game's salvage request on that one slot ->
// done when the item is seen gone and the bag's ScrapPart is seen up. Each request is posted once; next step comes from
// AIMaintenanceRules.SalvageNext via AIMaintenance.SalvageStep.
public sealed class SalvageSkill : MaintenanceStationSkill, ILifeResult
{
    private bool _putNoted;
    private AIMaintenance.PendingHandle _pending;
    public int RequestedWork => 1;
    public int ConfirmedWork { get; private set; }
    public int ConfirmedReceived { get; private set; }
    public string ResultStage { get; private set; } = "미실행";
    public SalvageSkill(MaintenanceRequest request) : base(request, "물건 분해", "revalidate") { }
    protected override BodyInput WorkTick(World world, Entity player, float now)
    {
        if (_phase == "revalidate")
        {
            string stale = AIMaintenance.StaleRequest(world, player, _request);
            if (stale != null) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(stale, AIMaintenance.LastFailShape ?? stale));
            if (math.distance(AIBody.Pos(world, player).xz, (float2)_request.Tile) > AICraft.StationRange) return Finish(SkillStatus.Failed, "분해 요청 직전 시설 거리 이탈");
            _pending = AIMaintenance.BeginSalvage(world, player, _request);
            if (_pending == null) return Finish(SkillStatus.Failed, "다른 자기 정비 intent/pending이 이미 있거나 이 목표의 분해 요청이 이미 나갔음");
            _phase = "run";
        }
        if (_pending == null) return BodyInput.Idle;
        string step = AIMaintenance.SalvageStep(world, player, _request, _pending, out string why);
        string whyShape = AIMaintenance.LastFailShape;
        _phase = step;
        // the posted salvage request is waited for and settled even when the station went out of reach meanwhile
        if (step != AIMaintenanceRules.StepWaitSalvage && step != AIMaintenanceRules.StepDone && step != AIMaintenanceRules.StepUnconfirmed)
        {
            string live = AIMaintenance.SalvageLive(world, player, _request);
            if (live != null) { AIMaintenance.Retain(world, player, _pending, live, Run); ResultStage = live; return Finish(SkillStatus.Failed, live); }
        }
        switch (step)
        {
            case AIMaintenanceRules.StepPut:
                if (!AIMaintenance.SalvagePut(world, player, _request, _pending, out why)) return Refuse(world, player, why, AIMaintenance.LastFailShape);
                ResultStage = "분해대 투입 요청1회 게시; 처리/양쪽 이동 확인 중";
                return BodyInput.Idle;
            case AIMaintenanceRules.StepWaitPut:
            case AIMaintenanceRules.StepWaitSalvage:
                ResultStage = why; ObserveOnce("salvage-" + step, why);
                return BodyInput.Idle;
            case AIMaintenanceRules.StepPutFailed:
                string putFail = AIMaintenance.SalvagePutFailed(world, player, _pending, Run);
                ResultStage = putFail;
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(putFail, AIMaintenance.LastFailShape ?? putFail));
            case AIMaintenanceRules.StepPost:
                if (!_request.Resume && !_putNoted) { _putNoted = true; Facts.Add("분해대 빈칸 투입1: 가방 칸 감소와 분해대 칸 증가 확인"); }
                if (!AIMaintenance.PostSalvage(world, player, _request, _pending, out why)) return Refuse(world, player, why);
                ResultStage = "분해 요청1회 게시; 처리/물건·가방 변화 확인 중";
                return BodyInput.Idle;
            case AIMaintenanceRules.StepDone:
            case AIMaintenanceRules.StepUnconfirmed:
                bool done = AIMaintenance.SettleSalvage(world, player, _pending, out string fact, Run);
                ConfirmedWork = done ? 1 : 0;
                ResultStage = done ? "분해 대상 사라짐과 가방의 폐품 조각 증가 확인" : "분해 요청 처리 확인, 결과(물건 사라짐·폐품 조각 증가) 확인이 완전하지 않음; 재요청 없음, 이 목표는 닫힘";
                Facts.Add(fact);
                return Finish(SkillStatus.Done, fact);
            default:
                return Refuse(world, player, why ?? "분해 조건이 바뀜", why != null ? whyShape : "분해 조건이 바뀜");
        }
    }
    private BodyInput Refuse(World world, Entity player, string why, string whyShape = null)
    {
        ResultStage = why; AIMaintenance.Retain(world, player, _pending, why, Run);
        return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(why, whyShape ?? why));
    }
    public override string Progress(World world, Entity player) => _phase + ": " + ResultStage;
    public override void Cleanup(World world) { base.Cleanup(world); if (_request != null) AIMaintenance.CleanupIntent(world, _request.Player, _pending, Run); }
}

// Moves an unsalvaged item this character placed into the station back to an empty main bag slot via MoveAmount,
// finishing once both inventories reflect the move.
public sealed class SalvageReturnSkill : MaintenanceStationSkill
{
    private string _stage = "미실행";
    public SalvageReturnSkill(MaintenanceRequest request) : base(request, "분해대에 넣어 둔 물건 되찾기", "take") { }
    protected override BodyInput WorkTick(World world, Entity player, float now)
    {
        if (_phase == "take")
        {
            if (!AIMaintenance.ReturnTake(world, player, _request, out string why)) { _stage = why; return Finish(SkillStatus.Failed, why); }
            _phase = "wait"; _stage = "되찾기 요청1회 게시; 처리/양쪽 이동 확인 중";
            return BodyInput.Idle;
        }
        if (_phase == "wait")
        {
            string text = AIMaintenance.ReturnSeen(world, player, _request, out bool settled, out bool got, Run);
            string textShape = AIMaintenance.LastFailShape;
            _stage = text;
            if (!settled) { ObserveOnce("salvage-return-pending", text); return BodyInput.Idle; }
            Facts.Add(text);
            return got ? Finish(SkillStatus.Done, text) : Finish(SkillStatus.Failed, FailureReasonFact.Fixed(text, textShape ?? text));
        }
        return BodyInput.Idle;
    }
    public override string Progress(World world, Entity player) => _phase + ": " + _stage;
}

public sealed class MaintenanceSkill : MaintenanceStationSkill, ILifeResult
{
    private AIMaintenance.PendingHandle _pending;
    private InventorySkill _move;
    public int RequestedWork => 1;
    public int ConfirmedWork { get; private set; }
    public int ConfirmedReceived { get; private set; }
    public string ResultStage { get; private set; } = "미실행";
    public MaintenanceSkill(MaintenanceRequest request) : base(request, request?.Mode == "repair" ? "장비 일반 수리" : request?.Mode == "reinforce" ? "장비 강화" : request?.Mode == "recover" ? "자기 정비 물품 회수" : "장비 단일 레벨 업그레이드", "revalidate") { }
    protected override bool NeedsStation => _request.Mode != "recover";   // recovery uses the player’s upgrade slot
    protected override BodyInput WorkTick(World world, Entity player, float now)
    {
        if (_phase == "revalidate")
        {
            string stale = AIMaintenance.StaleRequest(world, player, _request);
            if (stale != null) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(stale, AIMaintenance.LastFailShape ?? stale));
            if (_request.Mode != "recover" && math.distance(AIBody.Pos(world, player).xz, (float2)_request.Tile) > AICraft.StationRange) return Finish(SkillStatus.Failed, "정비 요청 직전 시설 거리 이탈");
            _pending = AIMaintenance.Begin(world, player, _request);
            if (_pending == null) return Finish(SkillStatus.Failed, "다른 자기 정비 intent/pending이 이미 있음");
            if (_request.Mode == "recover") _phase = "take";
            else if (_request.Mode == "upgrade")
            {
                _move = new InventorySkill(AIMaintenance.Put(world, player, _request, _pending));
                if (!_move.Start(world, player, now)) return Finish(SkillStatus.Failed, Carry(_move, ""));
                _phase = "put";
            }
            else _phase = "queue";
        }
        if (_pending != null)
        {
            string live = AIMaintenance.LiveTarget(world, player, _request, _pending);
            if (live != null) { AIMaintenance.Retain(world, player, _pending, live, Run); ResultStage = live; return Finish(SkillStatus.Failed, live); }
        }
        if (_phase == "put")
        {
            var input = _move.Tick(world, player, now);
            if (_move.Status == SkillStatus.Failed) { AIMaintenance.Retain(world, player, _pending, _move.Reason, Run); return Finish(SkillStatus.Failed, Carry(_move, "")); }
            if (_move.Status != SkillStatus.Done) { ResultStage = "정상 투입 요청/양쪽 이동·게시 처리 미확인"; return input; }
            Facts.AddRange(_move.Facts); _move.Cleanup(world); _move = null; _phase = "queue";
        }
        if (_phase == "queue")
        {
            if (!AIMaintenance.Post(world, player, _request, _pending, out string why, out string whyShape))
            { ResultStage = why; AIMaintenance.Retain(world, player, _pending, why, Run); return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(why, whyShape)); }
            _phase = "observe"; ResultStage = "정상 정비 요청1회 게시; 처리/장비/재료 변화 확인 중";
            return BodyInput.Idle;
        }
        if (_phase == "observe")
        {
            bool upgrade = _request.Mode == "upgrade";
            bool changed = upgrade && AIMaintenance.Upgraded(world, player, _pending);
            string waiting = AIMaintenance.Processed(world, player, _pending, upgrade);
            if (waiting != null) { ResultStage = waiting; ObserveOnce("maintenance-consumer-pending", waiting); return BodyInput.Idle; }
            if (!upgrade)
            {
                bool repaired = AIMaintenance.ConfirmRepair(world, player, _request, _pending, out var outcome);
                ConfirmedWork = repaired ? 1 : 0; ResultStage = AIMaintenanceFacts.RenderRepairHead(repaired, lateObserver: false, reinforce: _request.Mode == "reinforce");
                Facts.Add(AIMaintenanceFacts.RenderRepairBody(outcome)); AIMaintenance.Complete(world, player, _pending, outcome, Run);
                return Finish(SkillStatus.Done, AIMaintenanceFacts.RenderResult(outcome));
            }
            if (!changed)
            {
                ResultStage = "업그레이드 요청 처리 확인, 예상 레벨 변화 없음; work0, 명시 recover 필요";
                string fact = AIMaintenance.Changes(world, player, _pending); Facts.Add(fact); AIMaintenance.Retain(world, player, _pending, ResultStage + ". " + fact, Run);
                return Finish(SkillStatus.Done, ResultStage);
            }
            ResultStage = "레벨 변화 확인, 가방 미회수"; _phase = "take";
        }
        if (_phase == "take")
        {
            if (AIMaintenance.Received(_pending)) return Received(world, player);
            var move = AIMaintenance.Take(world, player, _request, _pending, out bool noRoom, out string why);
            if (move == null)
            {
                ResultStage = why; AIMaintenance.Retain(world, player, _pending, why, Run);
                if (noRoom) return Finish(SkillStatus.Failed, why);
                ObserveOnce("maintenance-take-blocked", why); return BodyInput.Idle;
            }
            _move = new InventorySkill(move);
            if (!_move.Start(world, player, now)) { ResultStage = _move.Reason; AIMaintenance.Retain(world, player, _pending, ResultStage, Run); return Finish(SkillStatus.Failed, Carry(_move, "")); }
            _phase = "receive";
        }
        if (_phase == "receive")
        {
            var input = _move.Tick(world, player, now);
            if (_move.Status == SkillStatus.Failed) { AIMaintenance.Retain(world, player, _pending, _move.Reason, Run); return Finish(SkillStatus.Failed, Carry(_move, "")); }
            if (_move.Status != SkillStatus.Done) { ResultStage = "레벨/원본 상태와 별개로 main 가방 회수 미확인"; return input; }
            Facts.AddRange(_move.Facts); _move.Cleanup(world); _move = null; return Received(world, player);
        }
        return BodyInput.Idle;
    }
    private BodyInput Received(World world, Entity player)
    {
        bool upgraded = AIMaintenance.Upgraded(world, player, _pending);
        bool recoveringUpgrade = _request.Selection?.Mode == "upgrade";
        bool exactReceived = AIMaintenance.ReceivedIdentity(_pending, out int observedLevel);
        if (!exactReceived)
        {
            ResultStage = "회수된 main 물품의 정확 신원/variation/상태가 pending snapshot과 다름; 작업/확보 미확인";
            AIMaintenance.Retain(world, player, _pending, ResultStage, Run); return Finish(SkillStatus.Failed, ResultStage);
        }
        ConfirmedReceived = 1;
        ConfirmedWork = _request.Mode == "upgrade" || recoveringUpgrade ? AIMaintenanceRules.UpgradeConfirmed(upgraded && exactReceived, observedLevel, _request.ExpectedLevel, true) : 1;
        var outcome = AIMaintenance.UpgradeOutcome(world, player, _pending, upgraded);
        bool ofUpgrade = outcome.DetailKind == MaintenanceResultDetailKind.UpgradeOutcome;   // gear left in the slot has no level change or costs to tell
        ResultStage = ofUpgrade ? AIMaintenanceFacts.RenderUpgradeHead(upgraded) : outcome.Text;
        if (ofUpgrade) Facts.Add(AIMaintenanceFacts.RenderMaterialChanges(outcome.Materials, outcome.RepairBeforeLevel));
        AIMaintenance.Complete(world, player, _pending, outcome, Run);
        return Finish(SkillStatus.Done, AIMaintenanceFacts.RenderResult(outcome));
    }
    public override string Progress(World world, Entity player) => _phase + ": " + ResultStage;
    public override void Cleanup(World world) { base.Cleanup(world); _move?.Cleanup(world); if (_request != null) AIMaintenance.CleanupIntent(world, _request.Player, _pending, Run); }
}
