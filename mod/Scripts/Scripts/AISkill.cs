// AISkill — extracted from the existing implementation; behavior and state ownership are unchanged.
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

public struct BodyInput
{
    public float2 move;      // walking direction (zero = stand)
    public float2 face;      // facing direction (zero = keep the last facing)
    public bool primary;     // hold the primary use (left click)
    public bool secondary;   // hold the secondary use (right click; e.g. eat the held food)
    public int slot;         // hotbar slot to hold (-1 = keep)
    public bool aim;         // aim along `face` like a gamepad's right stick (ClientInput.wasAiming): a swing hits the object
                             // nearest pos + 0.95*face instead of pos + 0.6*facing (PlayerController.CalculateTargetHitPosition)
    public bool hasPoint;    // with aim: the aimed world point (mouseOrJoystickWorldPoint) is `point` instead of pos + face —
    public float2 point;     // a held tool / placeable acts on that tile (PlacementHandler.FindPlaceablePositionFromMouseOrJoystick; AIFarm)
    public int usePress;     // 코어-안전지대 단계 2: the id of an "interact with object" press (E: InteractWithObject_Pressed,
                             // a door). A new id makes the body send the bit for one whole ServerTick (AIBody.UseBitFor);
                             // the skill sees it sent when AIBody.UseDone reaches its id (6-문-여닫기.md 4.3)
    public int nudge;        // 검수 M1 (25-문단계멈춰서기): `move` is a settle correction with this id: the body sends it for exactly
                             // one server tick (AIBody.NudgeFor, TickNudge; 0 = an ordinary move)
    public int rotatePress;  // farmflow C3 (farmrange-design-34.md 2.1): the id of a rotate press (Rotate_Pressed: a farm tool's size
                             // one step on); a new id makes the body send the bit for one whole ServerTick, only on a frame the
                             // game turns rotateTool in (AIBody.RotateBitFor, Core AIRotateGate / AIToolSize.CanRotate); 0 = none
    public int rotateTool;   // the ObjectID of the tool to turn (the server must hold it in the input's hand slot)

    public static BodyInput Idle => new BodyInput { slot = -1 };
}

public enum SkillStatus { Running, Done, Failed, Cancelled }

public readonly struct SkillObsMeta
{
    public readonly string Key;
    public readonly string UpperText;
    public readonly bool LowerOnly;

    public SkillObsMeta(string key, string upperText, bool lowerOnly)
    {
        Key = key ?? "";
        UpperText = upperText ?? "";
        LowerOnly = lowerOnly;
    }
}

public abstract class AISkill
{
    public string Name;
    public string Key = "";   // target key used by scripts, e.g. "mine:3,-4" or "goto:5,2"
    public FailureWorkKeyFact WorkKey;
    public string Tag = "";   // candidate group set at skill start (e.g. "explore:동" for an explore walk)
    public virtual bool SuppressFailureReport => false;
    /// <summary>The body stands because its way is still being searched (AIWalkStep.Searching): no time of the limits on getting there.</summary>
    public virtual bool Searching => false;
    public virtual bool SuppressEndDeciderCall => false;
    public SkillStatus Status = SkillStatus.Running;
    internal bool ExternalMoveCancel;   // A stop can finish after the door-closing tail.
    public string Reason = "";
    public FailureReasonFact Failure;
    private string _preparedShape;
    private string _preparedTarget;
    public SkillEnd End;      // what the end means where the brain cares (AIOutcomes, refactor S2), next to the Reason sentence
    public int Run;           // run number (AIBody.StartSkill, per character): a "continue" answer applies to this run only (AIRunGate)
    public float StartTime;
    public float3 StartPos;
    public readonly List<string> Facts = new List<string>();

    public virtual bool IsWalkSkill => false;
    public virtual bool IsDigTunnel => false;
    public virtual bool IsWalkOnly => false;
    public virtual bool CanDigOrFill => false;
    public virtual bool HoldsDoor => false;
    internal virtual bool TryGetActiveDigFillMine(out int wallObj, out int2 tile) { wallObj = 0; tile = default; return false; }
    internal virtual bool TryGetActiveRootTile(out int2 tile) { tile = default; return false; }
    internal virtual bool HasDugCellFor(int obj, float2 pos, float radius = 2.5f) => false;
    internal virtual bool TryFledDetourTarget(out int2 target, out bool walkOnly, out bool avoidExplosive) { target = default; walkOnly = false; avoidExplosive = false; return false; }
    internal virtual bool TryGetDestFarLeft(out int left) { left = -1; return false; }
    internal virtual bool HasCompleteLocalDestPlan => false;
    // True when started directly by a host chat command.
    public bool UserCommand;
    // Returns false (and sets Status/Reason) when the start conditions are not met.
    public abstract bool Start(World server, Entity player, float now);
    public abstract BodyInput Tick(World server, Entity player, float now);
    public virtual void Cleanup(World server) { }
    // Short progress note for the "continue" candidate (what is left of this action), "" if nothing to say.
    public virtual string Progress(World server, Entity player) => "";

    private readonly HashSet<string> _observations = new HashSet<string>();
    public readonly List<string> ExecutionObservations = new List<string>();
    internal readonly List<SkillObsMeta> ExecutionObservationMeta = new List<SkillObsMeta>();
    public int ObservationGoalRevision { get; private set; } = -1;
    public GoalRefFact ObservationGoalRef { get; private set; }
    public string ObservationGoalText => ObservationGoalRef != null ? ObservationGoalRef.Text : "";
    private string _currentObservation = "";
    private string _lastObsKey = "";
    private bool _lastObsLowerOnly;
    private float _observationReportedAt = -999f;
    private bool _observedThisTick;

    public void BindObservationGoal()
    {
        if (ObservationGoalRevision >= 0) return;
        ObservationGoalRevision = AIGoals.GoalRevision;
        ObservationGoalRef = AIGoals.Goal.Ref;
    }

    internal bool RebindObservationGoal(int fromGoalRevision, int toGoalRevision, GoalRefFact toGoalRef)
    {
        if (fromGoalRevision < 0 || toGoalRevision < 0 || ObservationGoalRevision != fromGoalRevision) return false;
        ObservationGoalRevision = toGoalRevision;
        ObservationGoalRef = toGoalRef;
        return true;
    }

    // Remove the observation and its paired reporting metadata together.
    protected internal void RemoveExecutionObservationAt(int idx)
    {
        if (idx < 0) return;
        if (idx < ExecutionObservations.Count) ExecutionObservations.RemoveAt(idx);
        if (idx < ExecutionObservationMeta.Count) ExecutionObservationMeta.RemoveAt(idx);
    }

    protected void ObserveOnce(string key, string reason, bool lowerOnly = false)
    {
        BindObservationGoal();
        float now = Time.realtimeSinceStartup;
        string obsKey = key ?? "";
        _currentObservation = reason;
        _lastObsKey = obsKey;
        _lastObsLowerOnly = lowerOnly;
        _observedThisTick = true;
        if (!_observations.Add(obsKey)) return;
        Facts.Add(reason);
        ExecutionObservations.Add(reason);
        ExecutionObservationMeta.Add(new SkillObsMeta(obsKey, reason, lowerOnly));
        _observationReportedAt = now;
        AIBrain.ObserveExecution(Name + ": " + reason, this, lowerOnly: lowerOnly, obsKey: obsKey);
    }

    internal void ObserveNavigation(string key, string reason) => ObserveOnce("navigation:" + key, reason);
    internal void ObserveRail(string reason) => ObserveOnce("rail", reason);   // 레일 보호 (조각 R): a swing held back at a rail cell (AIRailRead.SwingOk)

    public void BeginObservationTick() => _observedThisTick = false;

    // Only a condition observed again by the running skill is refreshed. Historical
    // facts that stopped occurring do not turn into a periodic decision request.
    public void RefreshPendingObservation(float now)
    {
        if (Status != SkillStatus.Running || !_observedThisTick ||
            now - _observationReportedAt < AIBrain.ExecutionReviewSeconds) return;
        _observationReportedAt = now;
        string suffix = $" (대기 조건 재관측, 현재 실행 {now - StartTime:F1}초 경과)";
        AIBrain.ObserveExecution($"{Name}: {_currentObservation}{suffix}", this, lowerOnly: _lastObsLowerOnly, obsKey: _lastObsKey);
    }

    public void SetWorkKey(string rawKey, FailureWorkKeyFact workKey) { Key = rawKey ?? ""; WorkKey = workKey; }
    public void SetFailure(FailureReasonFact fact) { _preparedShape = null; _preparedTarget = null; Failure = fact; Reason = fact.Text; }
    protected void PrepareFailure(string shape, string reasonTarget = null) { _preparedShape = shape; _preparedTarget = reasonTarget; }
    public FailureReasonFact ResolveFailure()
    {
        string r = Reason ?? "";
        if (Failure.HasValue && string.Equals(Failure.Text, r, StringComparison.Ordinal)) return Failure;
        if (Walk != null && Walk.Owns(r)) return Walk.ToFailureFact(r);
        return string.IsNullOrEmpty(r) ? FailureReasonFact.Empty : FailureReasonFact.Fixed(r);
    }
    public FailureWorkKeyFact ResolveWorkKey() => WorkKey.HasValue ? WorkKey : FailureWorkKeyFact.Plain(Key);
    public IReadOnlyList<string> ResolveTargets()
    {
        if (this is IFailureFacts ff && ff.FailTargets != null && ff.FailTargets.Count > 0) return ff.FailTargets;
        string target = ResolveWorkKey().ResolveTarget(ResolveFailure().ReasonTarget);
        return string.IsNullOrEmpty(target) ? Array.Empty<string>() : new[] { target };
    }

    protected BodyInput Finish(SkillStatus s, string reason)
    {
        Status = s;
        Reason = reason;
        if (s == SkillStatus.Failed)
        {
            string r = reason ?? "";
            if (Walk != null && Walk.Owns(r)) Failure = Walk.ToFailureFact(r);
            else if (!Failure.HasValue || !string.Equals(Failure.Text, r, StringComparison.Ordinal))
                Failure = _preparedShape != null ? FailureReasonFact.Fixed(r, _preparedShape, _preparedTarget)
                    : string.IsNullOrEmpty(r) ? FailureReasonFact.Empty : FailureReasonFact.Fixed(r);
        }
        _preparedShape = null;
        _preparedTarget = null;
        return BodyInput.Idle;
    }

    protected BodyInput Finish(SkillStatus s, string reason, SkillEnd end)
    {
        End = end;
        return Finish(s, reason);
    }

    protected BodyInput Finish(SkillStatus s, FailureReasonFact failure)
    {
        Status = s;
        Failure = failure;
        Reason = failure.Text;
        return BodyInput.Idle;
    }

    protected BodyInput Finish(SkillStatus s, FailureReasonFact failure, SkillEnd end)
    {
        End = end;
        return Finish(s, failure);
    }

    protected BodyInput Finish(SkillStatus s, FailureReasonFact failure, WalkStopFacts stop)
    {
        StopFacts = stop; Stop = stop?.Kind ?? WalkStop.None;
        return Finish(s, failure);
    }

    // the walk's own stop (a far walk's trip stop, the closed base walls: AIWayLayer.Mark) beside the reason; its facts
    public WalkStop Stop;
    public WalkStopFacts StopFacts;
    // how this skill ended as one value (AIWayLayer.Ended at the brain's skill end: what the end's readers read)
    public WalkEnd EndValue;
    public virtual bool FailedUnseen => false;
    protected BodyInput Finish(SkillStatus s, string reason, WalkStopFacts stop)
    {
        StopFacts = stop; Stop = stop?.Kind ?? WalkStop.None;
        return Finish(s, reason);
    }
    // a step's (child's) stop carried up with its reason (Carry)
    protected void CarryStop(AISkill child) { Stop = child?.Stop ?? WalkStop.None; StopFacts = child?.StopFacts; }

    // A walk's no-way end kept as structure beside the reason it belongs to (AIWalkStep.Words; a step's carried up by Carry):
    // FailKey is the reason as the failure keys read it, FailHead as the short repeat words and the candidate failure memory show it
    // (WalkFailWords). A reason set since by anything else reads as itself.
    public WalkFailWords Walk;
    public string FailKey => Walk != null ? Walk.KeyFor(Reason) : Reason;
    public string FailHead => Walk != null ? Walk.HeadFor(Reason) : Reason;
    // Keeps w and returns its reason.
    public string NoteWalk(WalkFailWords w) { Walk = w; Failure = w.ToFailureFact(w.Reason); return w.Reason; }
    // Ends the skill with a walk step's failure reason, walk facts, and failure code.
    protected BodyInput FinishWalkFail(AIWalkStep walk, string lead, string tail = "", string leadShape = null, string tailShape = null, string leadTarget = null, string tailTarget = null)
    {
        var w = walk.Words(lead, tail, leadShape, tailShape, leadTarget, tailTarget);
        NoteWalk(w);
        return Finish(SkillStatus.Failed, w.Reason, walk.FailCode);
    }
    // Carries a child skill's stop, end code, and walk failure facts only when the failure is a walk failure.
    protected string Carry(AISkill child, string lead, string tail = "")
    {
        string cr = child?.Reason ?? "";
        bool childHasFact = child != null && child.Failure.HasValue && string.Equals(child.Failure.Text, cr, StringComparison.Ordinal);
        string childShape = childHasFact ? child.Failure.Shape : (child?.Walk != null && child.Walk.Owns(cr) ? child.Walk.ToFailureFact(cr).Shape : cr);
        string childTarget = childHasFact ? child.Failure.ReasonTarget : (child?.Walk != null && child.Walk.Owns(cr) ? child.Walk.ReasonTarget : null);
        bool walkCode = child != null && (child.End == SkillEnd.NoPath || child.End == SkillEnd.Stuck || child.End == SkillEnd.Timeout);
        bool hasWalk = child != null
            && ((child.Walk != null && child.Walk.Owns(cr))
                || (child.IsWalkSkill && child.Walk == null && (walkCode || child.Stop != WalkStop.None)));
        if (!hasWalk)
        {
            Walk = null;
            Stop = WalkStop.None;
            StopFacts = null;
            End = child != null && child.End == SkillEnd.Down ? SkillEnd.Down : SkillEnd.None;
            Failure = new FailureReasonFact((lead ?? "") + cr + (tail ?? ""), (lead ?? "") + childShape + (tail ?? ""), (lead ?? "") + (childHasFact ? child.Failure.Head : cr) + (tail ?? ""), childTarget, false);
            return Failure.Text;
        }
        CarryStop(child);
        End = child.End;
        return NoteWalk(WalkFailWords.Carry(child.Walk, cr, lead, tail, null, null, null, null, childShape, childTarget));
    }
    protected string Carry(AISkill child, string lead, string tail, string leadShape, string tailShape, string leadTarget = null, string tailTarget = null)
    {
        string cr = child?.Reason ?? "";
        var cf = child != null ? child.ResolveFailure() : FailureReasonFact.Empty;
        bool walkCode = child != null && (child.End == SkillEnd.NoPath || child.End == SkillEnd.Stuck || child.End == SkillEnd.Timeout);
        bool hasWalk = child != null
            && ((child.Walk != null && child.Walk.Owns(cr))
                || (child.IsWalkSkill && child.Walk == null && (walkCode || child.Stop != WalkStop.None)));
        if (!hasWalk)
        {
            Walk = null;
            Stop = WalkStop.None;
            StopFacts = null;
            End = child != null && child.End == SkillEnd.Down ? SkillEnd.Down : SkillEnd.None;
            Failure = cf.WithPrefix(lead, leadShape, leadTarget).WithSuffix(tail, tailShape, tailTarget);
            return Failure.Text;
        }
        CarryStop(child);
        End = child.End;
        return NoteWalk(WalkFailWords.Carry(child.Walk, cr, lead, tail, leadShape, tailShape, leadTarget, tailTarget, cf.Shape, cf.ReasonTarget));
    }
}
