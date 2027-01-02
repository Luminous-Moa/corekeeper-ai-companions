// AIReportGoal — goal, result, plan and order facts snapshot (GoalFacts) and body.goal_facts BridgeJson v6 serializer.
// Unity-free (Tools/core-tests ReportGoalTests).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;

public sealed class ReportTacticFact
{
    public readonly string Intent, Anchor;
    public ReportTacticFact(SurfacePrecisionTactic tactic)
    {
        Intent = tactic.Intent;
        if (tactic.HasAnchor) Anchor = AIWorldKeys.Wide.TileKey(tactic.AnchorTile.x, tactic.AnchorTile.y);
    }
}

// One report's values of the goal, the last result, the plan and the orders (a local of one report, never kept)
public sealed class GoalFacts
{
    public GoalGroundFacts GoalGround;
    public float NowT; public long Unix;
    // the goal running now, its values when the report was gathered
    public bool Real; public string Source = "", Text = "", Mode = "", Second = "", Where = "", Note, CountIs = "", By = "none", From = "";
    public int Count, MaxCount = -1, MaxOrder = -1, Slot = -1; public float StartTime;
    public int[] Slots; public bool All; public int[] RepairSlots;
    // the last end (a step or a goal that ended, through Settle or outside it: AIPlanner.State.LastEnd), and the goal of a down
    // report whose goal ended before the report
    public StepResult LastEnd; public string DownGoal;
    public bool HeldIsLastEnd;
    // the running gather / craft step's count (AIGoals.StepProgress) and its keep-going word
    public bool StepOk; public AIGoalCount.HaveResult StepHave; public long StepGot; public int StepBag; public string GatherMoreWord;
    // the ended gather / craft steps and the completion total of each (do|item) shown
    public IReadOnlyList<AIGoalCount.EndedRow> Ended = new List<AIGoalCount.EndedRow>(); public IReadOnlyDictionary<string, int> HaveNow = new Dictionary<string, int>();
    public IReadOnlyList<ExtraGoalView> Extra = new List<ExtraGoalView>();
    // the plan and the steps an answer left out
    public AIPlanQueue Plan; public PlanDroppedNote Dropped;
    public AIHostOrders Orders;
    public DecisionFacts LastDecision;
    // body goal_facts: the running goal's kind (its wire word) and item ("" for none), the plan's steps still to do and the host
    // orders the member holds, as values taken with the rest (AIReportGoal.StepsOf / OrdersOf)
    public string Do = "", Item = "";
    public IReadOnlyList<SideStep> Steps = new List<SideStep>();
    public IReadOnlyList<SideOrder> SideOrders = new List<SideOrder>();
    public PlanShortFacts PlanShort;
    public RejectedAnswerFact FullRejected;
    public IReadOnlyList<StepResult> EndedInInterval = new List<StepResult>();
    public IReadOnlyList<long> SuppressedEndSeqs = new List<long>();
    public ReportTacticFact Tactic;
    public string RetreatSummary = "";
    public CombatRetreatDeepFacts RetreatDeep;

    public static string HaveKey(string d, string item) => (d ?? "") + "|" + (item ?? "");

    // Deep-clones a live GoalFacts draft into a detached, read-only snapshot for rendering and bridge serialization.
    public static GoalFacts CloneSnapshot(GoalFacts raw, ReportFailRefSnapshot failRefs = null)
    {
        if (raw == null) return null;
        var planClone = AIPlanQueue.CloneOf(raw.Plan, failRefs);
        var ordersClone = AIHostOrders.CloneOf(raw.Orders);
        AIGoalCount.EndedRow[] endedArr;
        if (raw.Ended == null || raw.Ended.Count == 0)
        {
            endedArr = new AIGoalCount.EndedRow[0];
        }
        else
        {
            endedArr = new AIGoalCount.EndedRow[raw.Ended.Count];
            for (int i = 0; i < raw.Ended.Count; i++) endedArr[i] = CopyEndedRow(raw.Ended[i]);
        }
        var haveNowCopy = new Dictionary<string, int>();
        if (raw.HaveNow != null)
            foreach (var kv in raw.HaveNow) haveNowCopy[kv.Key] = kv.Value;
        ExtraGoalView[] extraArr;
        if (raw.Extra == null || raw.Extra.Count == 0)
        {
            extraArr = new ExtraGoalView[0];
        }
        else
        {
            extraArr = new ExtraGoalView[raw.Extra.Count];
            for (int i = 0; i < raw.Extra.Count; i++) extraArr[i] = raw.Extra[i];
        }
        StepResult[] endedIntervalArr;
        if (raw.EndedInInterval == null || raw.EndedInInterval.Count == 0)
        {
            endedIntervalArr = new StepResult[0];
        }
        else
        {
            endedIntervalArr = new StepResult[raw.EndedInInterval.Count];
            for (int i = 0; i < raw.EndedInInterval.Count; i++)
                endedIntervalArr[i] = StepResult.ResolveForReport(raw.EndedInInterval[i], failRefs);
        }
        long[] suppressedArr;
        if (raw.SuppressedEndSeqs == null || raw.SuppressedEndSeqs.Count == 0)
        {
            suppressedArr = new long[0];
        }
        else
        {
            suppressedArr = new long[raw.SuppressedEndSeqs.Count];
            for (int i = 0; i < raw.SuppressedEndSeqs.Count; i++) suppressedArr[i] = raw.SuppressedEndSeqs[i];
        }
        var steps = AIReportGoal.StepsOf(planClone);
        var sideOrders = AIReportGoal.OrdersOf(ordersClone, raw.NowT);
        return new GoalFacts
        {
            GoalGround = GoalGroundFacts.CloneOf(raw.GoalGround),
            NowT = raw.NowT, Unix = raw.Unix,
            Real = raw.Real, Source = raw.Source, Text = raw.Text, Mode = raw.Mode, Second = raw.Second, Where = raw.Where, Note = raw.Note, CountIs = raw.CountIs, From = raw.From ?? "",
            Count = raw.Count, MaxCount = raw.MaxCount, MaxOrder = raw.MaxOrder, Slot = raw.Slot, StartTime = raw.StartTime, By = raw.By,
            Slots = AIMaintenanceScript.CopySlots(raw.Slots), All = raw.All,
            RepairSlots = AIMaintenanceScript.CopySlots(raw.RepairSlots),
            LastEnd = StepResult.ResolveForReport(raw.LastEnd, failRefs), DownGoal = raw.DownGoal,
            HeldIsLastEnd = raw.HeldIsLastEnd || (raw.Plan != null && raw.Plan.IsHeld && ReferenceEquals(raw.LastEnd, raw.Plan.Held.Result)),
            StepOk = raw.StepOk, StepHave = CopyHaveResult(raw.StepHave), StepGot = raw.StepGot, StepBag = raw.StepBag, GatherMoreWord = raw.GatherMoreWord,
            Ended = Array.AsReadOnly(endedArr),
            HaveNow = new ReadOnlyDictionary<string, int>(haveNowCopy),
            Extra = Array.AsReadOnly(extraArr),
            Plan = planClone,
            Dropped = PlanDroppedNote.CloneOf(raw.Dropped),
            Orders = ordersClone,
            LastDecision = DecisionFacts.CopyOf(raw.LastDecision),
            Do = raw.Do, Item = raw.Item,
            Steps = steps.AsReadOnly(),
            SideOrders = sideOrders.AsReadOnly(),
            PlanShort = PlanShortFacts.CopyOf(raw.PlanShort),
            FullRejected = RejectedAnswerFact.CopyOf(raw.FullRejected),
            EndedInInterval = Array.AsReadOnly(endedIntervalArr),
            SuppressedEndSeqs = Array.AsReadOnly(suppressedArr),
            Tactic = raw.Tactic,
            RetreatSummary = raw.RetreatSummary ?? "",
            RetreatDeep = CombatRetreatDeepFacts.CopyOf(raw.RetreatDeep),
        };
    }

    private static AIGoalCount.EndedRow CopyEndedRow(AIGoalCount.EndedRow src)
    {
        if (src == null) return null;
        return new AIGoalCount.EndedRow
        {
            Do = src.Do, Item = src.Item, CountIs = src.CountIs, End = src.End, By = src.By,
            Count = src.Count, HaveThen = src.HaveThen, Got = src.Got,
            Orders = src.Orders == null ? null : new List<int>(src.Orders),
            At = src.At, Unix = src.Unix, TimelineSeq = src.TimelineSeq, EndSeq = src.EndSeq, Over = src.Over, MoreStop = src.MoreStop,
        };
    }

    private static AIGoalCount.HaveResult CopyHaveResult(AIGoalCount.HaveResult src)
    {
        if (src == null) return null;
        return new AIGoalCount.HaveResult
        {
            Total = src.Total, Material = src.Material, Bag = src.Bag,
            Chests = src.Chests, Broken = src.Broken, ChestsOn = src.ChestsOn,
            ByChest = src.ByChest == null ? new List<AIGoalCount.ChestCount>() : new List<AIGoalCount.ChestCount>(src.ByChest),
        };
    }
}

// A plan step still to do, as body goal_facts.plan says it: At "next" (the running plan's steps after the one running, plan.next),
// "held" (the held plan's stopped step, plan.stopped.at) or "left" (the steps left of the plan that stopped or is held, plan.stopped.left)
public sealed class SideStep
{
    public string Do = "", Item = "", Second = "", CountIs = "", Mode = "", At = "", From = "";
    public int Count, Slot = -1;
    public int[] Slots;
    public bool All;

    public SideStep Copy() => CopyOf(this);

    public static SideStep CopyOf(SideStep src)
    {
        if (src == null) return null;
        var copy = new SideStep();
        copy.Do = src.Do;
        copy.Item = src.Item;
        copy.Second = src.Second;
        copy.CountIs = src.CountIs;
        copy.Mode = src.Mode;
        copy.At = src.At;
        copy.From = src.From ?? "";
        copy.Count = src.Count;
        copy.Slot = src.Slot;
        copy.Slots = src.Slots != null ? (int[])src.Slots.Clone() : null;
        copy.All = src.All;
        return copy;
    }
}

// EndedGoal (Core/AIStepResult.cs) of a plan step
public sealed partial class EndedGoal
{
    // a plan step that ended without a goal of its own (it could not start, its aim already held)
    public static EndedGoal Of(PlanStep st) => st == null ? null : new EndedGoal
    {
        Do = st.Do ?? "", Item = string.IsNullOrEmpty(st.Item) || st.Item == "null" ? "" : st.Item, Mode = st.Mode ?? "",
        Where = string.IsNullOrEmpty(st.Where) || st.Where == "null" ? "" : st.Where,
        Slot = st.Slot, Slots = AIMaintenanceScript.CopySlots(st.Slots), All = st.All, From = st.From ?? "",
    };
}

// A host order the member holds, as body goal_facts.orders says it: its id, state, text, command flag, elapsed seconds, unix time, and /ai goal values (null: a chat line)
public sealed class SideOrder
{
    public int Id; public string State = ""; public string Text = ""; public bool IsCmd; public int AgoS; public long Unix; public OrderGoal Goal; public string Line = "";

    public SideOrder Copy() => CopyOf(this);

    public static SideOrder CopyOf(SideOrder src)
    {
        if (src == null) return null;
        var copy = new SideOrder();
        copy.Id = src.Id;
        copy.State = src.State;
        copy.Text = src.Text;
        copy.IsCmd = src.IsCmd;
        copy.AgoS = src.AgoS;
        copy.Unix = src.Unix;
        copy.Goal = OrderGoal.CopyOf(src.Goal);
        copy.Line = src.Line ?? "";
        return copy;
    }
}

// A fully rejected (Lost) upper-LLM answer waiting for the next report.
public sealed class RejectedAnswerFact
{
    public long Unix;
    public int ReportId;
    public long TimelineSeq;
    public string Reason = "";

    public RejectedAnswerFact Copy() => CopyOf(this);

    public static RejectedAnswerFact CopyOf(RejectedAnswerFact src)
    {
        if (src == null) return null;
        return new RejectedAnswerFact
        {
            Unix = src.Unix,
            ReportId = src.ReportId,
            TimelineSeq = src.TimelineSeq,
            Reason = src.Reason ?? "",
        };
    }
}

// The last answer taken (AIPlanner.State.LastDecision): its values, drawn when a report is built
public sealed class DecisionFacts
{
    public string Decision = "", Order, Why = "";
    public IReadOnlyList<PlanStep> Steps;   // null when the answer had no plan
    public int Report;                      // report number this answer responded to
    public float At; public long Unix;
    public long AppliedSeq;                 // process-wide timeline sequence when this answer was applied
    public List<string> PartialRejects = new List<string>();

    public string Head => $"{Decision}{(Steps != null ? " " + JoinStepText(Steps) : "")}{(string.IsNullOrEmpty(Order) ? "" : $", 호스트 지시 {Order}")}";
    public string Text => $"{Head} — {Why}";

    public static IReadOnlyList<PlanStep> CopySteps(IReadOnlyList<PlanStep> src)
    {
        if (src == null) return null;
        var arr = new PlanStep[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = PlanStep.CopyOf(src[i]);
        return Array.AsReadOnly(arr);
    }

    private static string JoinStepText(IReadOnlyList<PlanStep> steps)
    {
        if (steps == null || steps.Count == 0) return "";
        var parts = new string[steps.Count];
        for (int i = 0; i < steps.Count; i++) parts[i] = steps[i]?.Text ?? "";
        return string.Join(" → ", parts);
    }

    public DecisionFacts Copy() => CopyOf(this);

    public static DecisionFacts CopyOf(DecisionFacts src)
    {
        if (src == null) return null;
        var copy = new DecisionFacts();
        copy.Decision = src.Decision;
        copy.Order = src.Order;
        copy.Why = src.Why;
        copy.Steps = CopySteps(src.Steps);
        copy.Report = src.Report;
        copy.At = src.At;
        copy.Unix = src.Unix;
        copy.AppliedSeq = src.AppliedSeq;
        if (src.PartialRejects != null && src.PartialRejects.Count > 0)
            copy.PartialRejects = new List<string>(src.PartialRejects);
        return copy;
    }
}

public static partial class AIReportGoal
{
    // body.goal_facts side value beside the report (v6); {"v":0} when GoalFacts is null.
    public const int SideV = 6;

    // the plan's steps still to do as plan.next / plan.stopped.at / plan.stopped.left list them (active current step is plan_now)
    public static List<SideStep> StepsOf(AIPlanQueue plan)
    {
        var r = new List<SideStep>();
        if (plan == null) return r;
        void Add(List<PlanStep> steps, string at) { foreach (var st in steps) if (st != null) r.Add(Side(st, at)); }
        if (plan.IsHeld)
        {
            if (plan.HeldStep != null) r.Add(Side(plan.HeldStep, "held"));
            Add(plan.HeldRest(), "left");
            return r;
        }
        if (plan.Active) Add(plan.Rest(), "next");
        if (plan.StoppedWhy != null && plan.StoppedRest != null) Add(plan.StoppedRest, "left");
        return r;
    }

    public static List<PlanStep> ActiveStepsOf(AIPlanQueue plan) =>
        plan != null && plan.Active ? plan.Steps() : new List<PlanStep>();

    public static List<PlanStep> HeldStepsOf(AIPlanQueue plan) =>
        plan != null && plan.IsHeld && plan.Held?.Steps != null ? new List<PlanStep>(plan.Held.Steps) : new List<PlanStep>();

    public static string PlanKindOf(AIPlanQueue plan, PlanStep st) =>
        plan == null ? null : plan.KindOf(st);
    static SideStep Side(PlanStep st, string at) => new SideStep
    {
        Do = st.Do ?? "", Item = string.IsNullOrEmpty(st.Item) || st.Item == "null" ? "" : st.Item,
        Second = string.IsNullOrEmpty(st.Second) || st.Second == "null" ? "" : st.Second,
        Count = st.Count,
        CountIs = st.CountIs ?? "", Mode = st.Mode ?? "", Slot = st.Slot, At = at,
        Slots = AIMaintenanceScript.CopySlots(st.Slots), All = st.All, From = st.From ?? "",
    };

    // the host orders the member holds (the latest and the open earlier ones), oldest first
    public static List<SideOrder> OrdersOf(AIHostOrders orders, float nowT)
    {
        var r = new List<SideOrder>();
        if (orders == null) return r;
        foreach (var o in orders.All)
            r.Add(new SideOrder
            {
                Id = o.Id,
                State = o.State ?? "",
                Text = o.Text ?? "",
                IsCmd = o.IsCmd || o.Goal != null,
                AgoS = (int)(nowT - o.At),
                Unix = o.Unix,
                Goal = OrderGoal.CopyOf(o.Goal),
                Line = o.Line ?? "",
            });
        return r;
    }

    public static string BridgeJson(GoalFacts g, Func<string, string> esc, FourZoneExposure exposure)
    {
        if (g == null) return "{\"v\":0}";
        if (exposure == null) throw new ArgumentNullException(nameof(exposure));
        string N(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string L(long n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string B(bool b) => b ? "true" : "false";
        string S(string s) => "\"" + (esc != null ? esc(s ?? "") : (s ?? "")) + "\"";
        var sb = new StringBuilder();
        void AppendItems(IReadOnlyList<string> items)
        {
            sb.Append('[');
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(S(items[i]));
                }
            }
            sb.Append(']');
        }
        void AppendInts(int[] arr)
        {
            sb.Append('[');
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(N(arr[i]));
                }
            }
            sb.Append(']');
        }
        void AppendFailRefs(long[] ids)
        {
            if (ids == null || ids.Length == 0) return;
            bool any = false;
            for (int i = 0; i < ids.Length; i++)
            {
                if (!FailRefEntry.IsSafeId(ids[i])) continue;
                if (!any) { sb.Append(",\"fail_refs\":["); any = true; }
                else sb.Append(',');
                sb.Append("{\"id\":").Append(L(ids[i])).Append('}');
            }
            if (any) sb.Append(']');
        }

        sb.Append("{\"v\":").Append(N(SideV)).Append(",\"now\":");
        if (g.Real)
        {
            sb.Append($"{{\"do\":{S(g.Do)},\"item\":{S(g.Item)},\"count\":{N(g.Count)},\"mode\":{S(g.Mode)},\"slot\":{N(g.Slot)}");
            if (!string.IsNullOrEmpty(g.Second) && g.Second != "null") sb.Append(",\"second\":").Append(S(g.Second));
            if (g.Slots != null && g.Slots.Length > 0) { sb.Append(",\"slots\":"); AppendInts(g.Slots); }
            if (g.All) sb.Append(",\"all\":true");
            if (!string.IsNullOrEmpty(g.From)) sb.Append($",\"from\":{S(g.From)}");
            if (g.RepairSlots != null && g.RepairSlots.Length > 0) { sb.Append(",\"repair_slots\":"); AppendInts(g.RepairSlots); }
            sb.Append('}');
        }
        else sb.Append("null");

        bool lastFailComplete = false;
        sb.Append(",\"last\":");
        if (g.LastEnd == null) sb.Append("null");
        else
        {
            var e = g.LastEnd.Ended ?? new EndedGoal { Do = g.LastEnd.GoalDo ?? "" };
            bool inTimeline = exposure.LastEndInTimeline;
            lastFailComplete = inTimeline && AIStepResult.HasCompleteFailureReason(g.LastEnd);
            int lastAnsRep = g.LastEnd.Answer > 0 ? g.LastEnd.Answer : 0;
            sb.Append($"{{\"do\":{S(e.Do)},\"item\":{S(e.Item)},\"mode\":{S(e.Mode)},\"where\":{S(e.Where)},\"slot\":{N(e.Slot)},\"outcome\":{S(g.LastEnd.Outcome ?? "")},\"in_timeline\":{B(inTimeline)},\"answer_report\":{N(lastAnsRep)},\"move_blocked\":{B(g.LastEnd.MoveBlocked)},\"items\":");
            AppendItems(g.LastEnd.RelatedItems);
            if (e.Slots != null && e.Slots.Length > 0) { sb.Append(",\"slots\":"); AppendInts(e.Slots); }
            if (e.All) sb.Append(",\"all\":true");
            if (!string.IsNullOrEmpty(e.From)) sb.Append($",\"from\":{S(e.From)}");
            if (lastFailComplete) AppendFailRefs(g.LastEnd.FailRefIds);
            sb.Append('}');
        }

        bool stoppedFailComplete = false;
        sb.Append(",\"stopped\":");
        if (g.Plan != null && (g.Plan.IsHeld || g.Plan.StoppedWhy != null))
        {
            var atStep = g.Plan.IsHeld ? g.Plan.HeldStep : g.Plan.StoppedAt;
            string atDo = atStep?.Do ?? "";
            string atItem = atStep == null || string.IsNullOrEmpty(atStep.Item) || atStep.Item == "null" ? "" : atStep.Item;
            int stopAnsRep = g.Plan.StopAnswerReport;
            var heldRes = g.Plan.IsHeld ? g.Plan.Held?.Result : null;
            bool pointsToLastEnd = g.Plan.IsHeld && (g.HeldIsLastEnd || ReferenceEquals(g.LastEnd, heldRes));
            string heldDo = heldRes != null ? (!string.IsNullOrEmpty(heldRes.Ended?.Do) ? heldRes.Ended.Do : (heldRes.GoalDo ?? "")) : "";
            string heldItem = heldRes?.Ended?.Item ?? "";
            bool stepMatches = (string.IsNullOrEmpty(atDo) || string.IsNullOrEmpty(heldDo) || atDo == heldDo)
                && (string.IsNullOrEmpty(atItem) || string.IsNullOrEmpty(heldItem) || atItem == heldItem);
            if (g.Plan.IsHeld && heldRes != null && !string.IsNullOrEmpty(atStep?.Text) && stepMatches)
            {
                bool shown = exposure.HeldStoppedWhyInFull
                    || exposure.HasTimelineEndSeq(heldRes.EndSeq)
                    || (pointsToLastEnd && exposure.LastEndInTimeline);
                stoppedFailComplete = shown && AIStepResult.HasCompleteFailureReason(heldRes);
            }
            sb.Append($"{{\"at_do\":{S(atDo)},\"at_item\":{S(atItem)},\"answer_report\":{N(stopAnsRep)},\"move_blocked\":{B(heldRes != null && heldRes.MoveBlocked)},\"items\":");
            AppendItems(heldRes?.RelatedItems);
            if (stoppedFailComplete) AppendFailRefs(pointsToLastEnd && g.LastEnd != null ? g.LastEnd.FailRefIds : heldRes.FailRefIds);
            sb.Append('}');
        }
        else sb.Append("null");

        // shown_fail_refs: single-source list matching all timeline step_end entries + full plan.stopped.why.
        var shownRefs = new List<long>();
        for (int i = 0; i < exposure.ShownFailRefs.Count; i++)
        {
            long id = exposure.ShownFailRefs[i];
            if (FailRefEntry.IsSafeId(id) && !FourZoneExposure.ContainsLong(shownRefs, id))
                shownRefs.Add(id);
        }
        sb.Append(",\"shown_fail_refs\":[");
        for (int i = 0; i < shownRefs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(L(shownRefs[i])).Append('}');
        }
        sb.Append(']');

        sb.Append(",\"plan_now\":");
        if (g.Plan != null && !g.Plan.IsHeld && g.Plan.Active && g.Plan.Current != null)
        {
            var cur = g.Plan.Current;
            string curItem = string.IsNullOrEmpty(cur.Item) || cur.Item == "null" ? "" : cur.Item;
            string curSecond = string.IsNullOrEmpty(cur.Second) || cur.Second == "null" ? "" : cur.Second;
            sb.Append($"{{\"do\":{S(cur.Do)},\"item\":{S(curItem)}");
            if (!string.IsNullOrEmpty(curSecond)) sb.Append(",\"second\":").Append(S(curSecond));
            sb.Append('}');
        }
        else sb.Append("null");
        var recentFirst = exposure.RecentFirstEnded;
        sb.Append(",\"recent_first\":");
        if (recentFirst == null) sb.Append("null");
        else sb.Append($"{{\"do\":{S(recentFirst.Do)},\"item\":{S(recentFirst.Item)}}}");
        sb.Append(",\"last_decision\":");
        if (g.LastDecision == null) sb.Append("null");
        else
        {
            var ld = g.LastDecision;
            sb.Append($"{{\"report\":{N(ld.Report)},\"head\":{S(ld.Head)},\"why\":{S(ld.Why)}}}");
        }
        sb.Append(",\"plan\":[");
        if (g.Steps != null)
        {
            for (int i = 0; i < g.Steps.Count; i++)
            {
                var s = g.Steps[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"do\":{S(s.Do)},\"item\":{S(s.Item)},\"count\":{N(s.Count)},\"count_is\":{S(s.CountIs)},\"mode\":{S(s.Mode)},\"slot\":{N(s.Slot)},\"at\":{S(s.At)}");
                if (!string.IsNullOrEmpty(s.Second) && s.Second != "null") sb.Append(",\"second\":").Append(S(s.Second));
                if (s.Slots != null && s.Slots.Length > 0) { sb.Append(",\"slots\":"); AppendInts(s.Slots); }
                if (s.All) sb.Append(",\"all\":true");
                if (!string.IsNullOrEmpty(s.From)) sb.Append($",\"from\":{S(s.From)}");
                sb.Append('}');
            }
        }
        int latestOrderId = g.Orders?.Latest != null
            ? g.Orders.Latest.Id
            : (g.SideOrders != null && g.SideOrders.Count > 0 ? g.SideOrders[g.SideOrders.Count - 1].Id : 0);
        sb.Append("],\"latest_order_id\":").Append(N(latestOrderId)).Append(",\"orders\":[");
        if (g.SideOrders != null)
        {
            for (int i = 0; i < g.SideOrders.Count; i++)
            {
                var o = g.SideOrders[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"id\":{N(o.Id)},\"state\":{S(o.State)},\"text\":{S(o.Text)},\"is_cmd\":{B(o.IsCmd)},\"ago_s\":{N(o.AgoS)},\"unix\":{L(o.Unix)},\"goal\":");
                if (o.Goal == null) sb.Append("null");
                else sb.Append($"{{\"do\":{S(o.Goal.Do)},\"item\":{S(o.Goal.Item)},\"count\":{N(o.Goal.Count)}}}");
                if (!string.IsNullOrEmpty(o.Line)) sb.Append(",\"line\":").Append(S(o.Line));
                sb.Append('}');
            }
        }
        sb.Append(']');
        if (g.RetreatDeep != null && g.RetreatDeep.HasAny)
        {
            sb.Append(",\"retreat_deep\":{\"applied\":").Append(L(g.RetreatDeep.Applied))
              .Append(",\"zero_cleared_at\":").Append(L(g.RetreatDeep.ZeroClearedAt));
            if (g.RetreatDeep.ClearedKeys != null && g.RetreatDeep.ClearedKeys.Length > 0)
            {
                sb.Append(",\"cleared_keys\":");
                AppendItems(g.RetreatDeep.ClearedKeys);
            }
            sb.Append('}');
        }
        sb.Append('}');
        return sb.ToString();
    }
}
