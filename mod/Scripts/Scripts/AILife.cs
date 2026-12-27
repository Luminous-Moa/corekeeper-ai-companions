// Character-local life execution state: goal sync, progress, runs, the repeated-failure queue and result facts.
// Concrete observations and actions stay with their feature owners.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static class AILife
{
    private sealed class State
    {
        public World World; public Entity Player;
        public AIGoal Goal;
        public readonly LifeProgress Progress = new LifeProgress();
        public readonly Dictionary<AISkill, (LifeSelection binding, ObjectID item)> Runs = new Dictionary<AISkill, (LifeSelection, ObjectID)>();
        public LifeResultFact ResultFact;
        public int ResultRun;
        public long ResultUnix;
        public long ResultTimelineSeq;
        public int ResultGoalRev = -1;
        public string FailKey = "", FailWhy = ""; public int FailRepeats;   // 가방상자 실기3 결함 4: the same execution failing for the same reason in a row
        public PendingReports ExecutionFailures = new PendingReports();
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.LifeTree);
    // The member's own slot holds the state; its progress keeps the goal and revision it counts for.
    private static State Sync()
    {
        var s = S;
        if (!ReferenceEquals(s.Goal, AIGoals.Goal) || !s.Progress.IsFor(AIGoals.Goal, AIGoals.GoalRevision))
        {
            s.Goal = AIGoals.Goal;
            s.Progress.Reset(s.Goal, AIGoals.GoalRevision);
            s.ResultFact = null; s.ResultRun = 0; s.ResultUnix = 0; s.ResultTimelineSeq = 0; s.ResultGoalRev = -1; s.FailKey = s.FailWhy = ""; s.FailRepeats = 0;
            s.ExecutionFailures = new PendingReports();
        }
        return s;
    }
    public static void ObserveContext(World world, Entity player) { var s = Sync(); s.World = world; s.Player = player; }
    public static void Reset() { AIAgent.Cur.Slots[AISlot.LifeTree] = null; }
    public static void OnGoalChanged() { Sync(); }
    public static List<LifeRepeatFailureFact> TakeExecutionFailures() => Sync().ExecutionFailures.TakeAll();
    private static string Clean(string x) => AILifeGoalForm.Text(x) ?? "";
    private static string Branch(AIGoal g) => g.kind == GoalKind.Farm ? "farm" : g.kind == GoalKind.Cook ? "cook" : g.kind == GoalKind.Craft ? "craft" : g.kind == GoalKind.Maintenance ? "maintenance" : g.kind == GoalKind.Store || g.kind == GoalKind.Take ? "inventory" : "";
    private static bool Selected(string selected, string specified) => LifeGoalPath.Selector(selected, specified);   // N3: one rule with the goal-path fact
    private static bool Matches(LifeSelection q, AIGoal g)
    {
        if (g == null || Branch(g) == "" || q.Branch != Branch(g)) return false;
        string gm = g.kind == GoalKind.Store ? "store" : g.kind == GoalKind.Take ? "take" : g.mode;
        if (!Selected(q.Mode, gm) || !Selected(q.Item, g.item == ObjectID.None ? "" : g.item.ToString()) || !Selected(q.Second, g.second)) return false;
        if (g.slot >= 0 && q.Slot >= 0 && g.slot != q.Slot) return false;
        if (q.Branch == "farm")
        {
            // The farm producer intersects every current tile/region with the original goal bounds.
            if (AILifeGoalForm.TryFarmBounds(g.where, out _, out _, out _, out _) && q.Where.StartsWith("tile:", StringComparison.Ordinal))
            {
                if (!AILifeGoalForm.TryFarmBounds(q.Where, out int x, out int y, out _, out _) || !AILifeGoalForm.InFarmWhere(g.where, x, y)) return false;
            }
            return true;
        }
        if (q.Branch == "inventory" && (Clean(g.where) == "" || g.where == "base"))
        {
            if (Clean(q.Where) == "") return Clean(g.where) == "";
            // an area step on the way to a chest (review I3/N7): "area:" under no where, "base:area:" under base
            if (AIChestAreas.IsArea(q.Where)) return Clean(g.where) == "";
            if (q.Where.StartsWith("base:", StringComparison.Ordinal) && AIChestAreas.IsArea(q.Where.Substring(5))) return g.where == "base";
            if (!q.Where.StartsWith("chest:", StringComparison.Ordinal) || !AILifeGoalForm.TryFarmBounds("tile:" + q.Where.Substring(6), out int x, out int y, out _, out _)) return false;
            return Clean(g.where) == "" || (g.kind == GoalKind.Store || S.World != null) && AIInventory.BaseWhereChest(S.World, S.Player, g, new int2(x,y)); // explicit base uses its producer's one chest rule (보관base-통합 A13: a store — the main base's range; a take — in reach at the core)
        }
        // An area goal (chest_ids, review-2 N2), or a base area goal (review-4 F5): a chest or smaller area inside it
        // matches; under a base area the chest must also be in the base context, as its producer requires.
        string gw = Clean(g.where); bool baseArea = gw.StartsWith("base:", StringComparison.Ordinal) && AIChestAreas.IsArea(gw.Substring(5));
        if (q.Branch == "inventory" && AIChestAreas.Parse(baseArea ? gw.Substring(5) : gw, out var gmin, out int gsize) && Clean(q.Where) != "")
        {
            int2 t; bool chest = false;
            string qw = q.Where.StartsWith("base:", StringComparison.Ordinal) ? q.Where.Substring(5) : q.Where;
            if (AIChestAreas.Parse(qw, out var qmin, out _)) t = qmin;
            else if (qw.StartsWith("chest:", StringComparison.Ordinal) && AILifeGoalForm.TryFarmBounds("tile:" + qw.Substring(6), out int cx, out int cy, out _, out _)) { t = new int2(cx, cy); chest = true; }
            else return false;
            bool inside = t.x >= gmin.x && t.x < gmin.x + gsize && t.y >= gmin.y && t.y < gmin.y + gsize;
            return inside && (!baseArea || !chest || (g.kind == GoalKind.Store || S.World != null) && AIInventory.BaseWhereChest(S.World, S.Player, g, t));   // 보관base-통합 A14
        }
        // 가방상자 실기3 결함 1: a chest goal (chest:x,y): an area step that holds the chest is on its way (GoalFit speaks on it)
        if (q.Branch == "inventory" && AIChestAreas.GoalChest(gw, out var goalTile) && Clean(q.Where) != "")
        {
            string qw = q.Where.StartsWith("base:", StringComparison.Ordinal) ? q.Where.Substring(5) : q.Where;
            if (AIChestAreas.IsArea(qw)) return AIChestAreas.Holds(qw, goalTile);
        }
        if (q.Branch == "maintenance") return AIMaintenanceRules.WhereMatches(Clean(g.where), Clean(q.Where));   // 검수 1 M1: a kind-only station where
        return Clean(g.where) == "" || Clean(q.Where) == "" || g.where == q.Where;
    }
    private static LifeSelection Bind(LifeSelection q)
    {
        var s = Sync(); q.GoalRevision = AIGoals.GoalRevision;
        q.MatchesGoal = Matches(q, s.Goal); q.Goal = q.MatchesGoal ? s.Goal : null;
        q.RequestedCount = q.MatchesGoal ? Remaining(q) : 1;
        return q;
    }
    // Producers call this after an actual slot/item identity resolves a cursor's unspecified fields.
    public static LifeSelection Resolve(LifeSelection selection) => Bind(selection.Copy());
    public static LifeSelection ForGoal(AIGoal g)
    {
        var q = new LifeSelection { Branch = Branch(g), Mode = g.kind == GoalKind.Store ? "store" : g.kind == GoalKind.Take ? "take" : Clean(g.mode),
            Item = g.item == ObjectID.None ? "" : g.item.ToString(), Second = Clean(g.second), Where = Clean(g.where), Slot = g.slot,
            Goal = g, GoalRevision = AIGoals.GoalRevision, MatchesGoal = ReferenceEquals(g, AIGoals.Goal) };
        q.RequestedCount = q.MatchesGoal ? Remaining(q) : 1;
        return q;
    }
    // A narrowed choice still belongs to the original explicit quantity. Separate selections never share this key.
    private static LifeSelection ProgressKey(LifeSelection selection)
    {
        var q = selection.Copy(); var g = q.Goal as AIGoal;
        if (g == null) return q;
        q.Mode = Clean(g.mode);
        // Batch repair, batch reinforcement and bag-slots salvage goals track progress per pinned slot and item instead of collapsing all pins onto one quota.
        bool batchMaint = g.kind == GoalKind.Maintenance && (
            AIMaintenanceRules.BatchInPlace(q.Mode, g.slots, g.all)
            || (q.Mode == "salvage" && g.slots != null && g.slots.Length > 0));
        if (batchMaint)
        {
            if (g.item != ObjectID.None && string.IsNullOrEmpty(q.Item)) q.Item = g.item.ToString();
            q.Second = Clean(g.second);
            q.Where = Clean(g.where);
            return q;
        }
        // An unspecified goal selector is a wildcard over the requested work, not a fresh quota per local choice.
        q.Item = g.item == ObjectID.None ? "" : g.item.ToString();
        q.Second = Clean(g.second);
        q.Where = Clean(g.where);
        if (g.slot >= 0) q.Slot = g.slot; else q.Slot = -1;
        return q;
    }
    public static int Remaining(LifeSelection selection)
    {
        var s = Sync(); var g = selection?.Goal as AIGoal;
        if (g == null || !selection.MatchesGoal || !ReferenceEquals(g, s.Goal)) return 1;
        if (g.count <= 0) return 0;
        if (selection.Branch == "inventory") return Math.Max(0, g.count - AIInventory.MovedForGoal(g));
        return s.Progress.Remaining(ProgressKey(selection), g.count);
    }
    // farmdefect 7: the confirmed work of the current goal's step so far (the area end's words)
    public static int ConfirmedWork(AIGoal g)
    {
        var s = Sync(); if (g == null || !ReferenceEquals(g, s.Goal)) return 0;
        return s.Progress.Work(ProgressKey(ForGoal(g)));
    }
    public static bool RequestSatisfied(LifeSelection selection)
        => selection?.MatchesGoal == true && selection.Goal is AIGoal g && g.count > 0 && Remaining(selection) == 0;

    // review 고칠 것-2 (2026-11-08): a farm / cook step with a mode is done when the confirmed work meets its count
    // (the same judgement as the life fact "명시 요청량의 확인된 작업 충족" and AIMaintenance.GoalDone).
    public static bool TryExplicitDone(AIGoal g, out string mode, out int count)
    {
        mode = "";
        count = 0;
        if (g == null || !RequestSatisfied(ForGoal(g))) return false;
        mode = Clean(g.mode);
        count = g.count;
        return true;
    }

    public static bool ExplicitDone(AIGoal g, string what, out string text)
    {
        if (!TryExplicitDone(g, out string mode, out int count)) { text = ""; return false; }
        text = $"명시 요청량의 확인된 {what} 작업 충족(mode {mode}, 요청 {count})";
        return true;
    }
    public static string ExecuteStale(AICandidate c)
    {
        if (c.life == null) return null;
        var s = Sync();
        if (c.life.GoalRevision != AIGoals.GoalRevision) return "생활 실행을 고른 뒤 목표가 바뀜";
        if (c.life.MatchesGoal && !ReferenceEquals(c.life.Goal, s.Goal)) return "생활 실행의 목표 참조가 바뀜";
        if (RequestSatisfied(c.life)) return "생활 요청량이 이미 확인되어 새 실행이 필요하지 않음";
        if (c.life.MatchesGoal && s.Goal.count > 0 && c.life.Branch != "craft" && c.life.OfferedCount > Remaining(c.life)) return "생활 요청 잔량이 선택 뒤 줄어듦; 수량 다시 조회 필요";
        return null;
    }
    public static void Starting(AICandidate candidate, AISkill skill)
    {
        if (candidate.life != null)
        {
            var s = Sync();
            var binding = candidate.life.Copy();
            if (binding.GoalRevision == AIGoals.GoalRevision)
            {
                skill.BindObservationGoal();
                if (binding.MatchesGoal && ReferenceEquals(binding.Goal, s.Goal)) binding.RequestedCount = Remaining(binding);
            }
            s.Runs[skill] = (binding, candidate.itemId);
        }
    }
    public static void Ended(AISkill skill)
    {
        var s = Sync();
        if (!s.Runs.TryGetValue(skill, out var selected)) return;
        var binding = selected.binding;
        s.Runs.Remove(skill);
        if (!(skill is ILifeResult r)) return;
        bool current = binding.GoalRevision == AIGoals.GoalRevision && (!binding.MatchesGoal || ReferenceEquals(binding.Goal, s.Goal));
        int left = 0;
        if (current)
        {
            s.Progress.Record(skill.Run, ProgressKey(binding), r);
            if (binding.MatchesGoal)
            {
                left = Remaining(binding);
                if ((binding.Branch == "cook" && AIFacilityAct.CookConfirmed(binding.Mode, r))
                    || (binding.Branch == "craft" && skill.Status == SkillStatus.Done && r.ConfirmedReceived > 0)
                    || (binding.Branch == "maintenance" && binding.Mode == "upgrade" && skill.Status == SkillStatus.Done && r.ConfirmedWork > 0))
                    AIExperience.FacilityOk(s.Goal, binding.Mode, selected.item == ObjectID.None ? "" : selected.item.ToString(), binding.Where);
            }
        }
        else if (binding.MatchesGoal && binding.Goal is AIGoal g && g.count > 0)
        {
            left = binding.RequestedCount > 0
                ? LifeProgress.RemainingAfter(binding, binding.RequestedCount, r.ConfirmedWork, r.ConfirmedReceived)
                : -1;
        }
        // a skill that knows its failure as structure (IFailureFacts) says it without its own count head: the counts are said once, above
        var facts = skill as IFailureFacts;
        string failReason = facts?.FailDetail ?? skill.Reason ?? "";
        bool failed = skill.Status == SkillStatus.Failed;
        var outcome = AIReportObs.ClassifyLifeOutcome(failed, r.ConfirmedWork, r.RequestedWork, facts?.PartlyFailed == true, failReason);
        var result = new LifeResultFact(
            binding.Branch,
            binding.Mode,
            binding.MatchesGoal,
            (binding.Goal as AIGoal)?.count ?? 0,
            r.RequestedWork,
            r.ConfirmedWork,
            r.ConfirmedReceived,
            left,
            r.ResultStage,
            outcome,
            outcome == LifeResultOutcome.Success ? "" : failReason);
        if (!current)
        {
            if (skill.ObservationGoalRevision == binding.GoalRevision)
                AIBrain.ObserveExecution(AIReportObs.RenderLifeResult(result), skill, isLifeResult: true);
            return;
        }
        s.ResultFact = result;
        s.ResultRun = skill.Run;
        s.ResultUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.ResultTimelineSeq = AITimelineSeq.Next();
        s.ResultGoalRev = binding.GoalRevision;
        if (failed)
        {
            string key = AIFailureText.LifeRepeatKey(binding.Branch, binding.Mode, binding.Item, binding.Second, binding.Where, skill.Name);
            string why = facts?.FailShape ?? skill.ResolveFailure().Shape;
            s.FailRepeats = key == s.FailKey && why == s.FailWhy ? s.FailRepeats + 1 : 1; s.FailKey = key; s.FailWhy = why;
            if (s.FailRepeats == 2 && !(binding.Branch == "farm" && binding.MatchesGoal))
            {
                string same = facts?.FailSummary ?? AIFailureText.CleanReason(skill.FailHead);
                var fact = new LifeRepeatFailureFact(
                    skill.Name,
                    binding.Branch,
                    binding.Mode,
                    binding.Item,
                    binding.Where,
                    same,
                    s.FailRepeats,
                    binding.GoalRevision,
                    skill.Run);
                s.ExecutionFailures.Add(fact);
                AIPlayerSpikeMod.Log("LIFE: " + AILifeWords.RepeatFailureText(fact));
            }
        }
        else { s.FailKey = s.FailWhy = ""; s.FailRepeats = 0; }
        AIBrain.ObserveExecution(AIReportObs.RenderLifeResult(result), skill, isLifeResult: true);
    }
    // Reads life execution result facts for upper reporting without creating or mutating per-character state.
    internal static LifeObsFact PeekUpperObs()
    {
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.LifeTree < cur.Slots.Length ? cur.Slots[AISlot.LifeTree] as State : null;
        if (s == null || s.ResultFact == null) return LifeObsFact.Empty;
        return new LifeObsFact(s.ResultFact, s.ResultRun, s.ResultUnix, s.ResultGoalRev, s.ResultTimelineSeq);
    }
}
