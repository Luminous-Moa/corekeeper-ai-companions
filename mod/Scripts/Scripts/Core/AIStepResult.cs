// AIStepResult — the result of a plan step or a goal that ended, decided in one place (Decide) from the facts the end path gives
// (StepEndIn), with the order the planner applies it in (SettleSteps) and the words report fields take from it (WhyEnded,
// EventLine, DroppedWhy, OrderNote). Unity-free (Tools/core-tests). The planner applies it (AIPlanner.StepResult.cs).
//  - A range farm step always carries "(된 칸 n/m)": n done this step, m = n + the tiles not done (ground that does not fit the
//    seed, tiles held out after a failure). One tile not done or more: blocked (goal_stalled), the plan held at that step.
//  - A blocked step holds the plan (Holds); a step the code put in (soft) or a code-made end (empty take, deferred take) goes on.
using System;
using System.Collections.Generic;
using System.Text;

// Cleared: a goal that ended outside Settle (AIStepResult.Cleared: a replace, a hold, /ai stop, a code restart, a new plan's first step)
public enum StepPath { Finished, UpperStop, ExecBlocked, Unconfirmed, CannotStart, Orphaned, AreaEnd, SoftFail, EmptyPass, Defer, Cleared }
public enum StepHandling { None = 0, SoftSkipped, EmptyPassed, K1PutBack, RetriedOtherChest }
public enum StepWhy { None, MaterialShort, NoChestRoom, NotInChest, NoRecipient, NotTaken, NoSpot, NoItem, Stalled,
                      NothingToDo, RuleGap, GroundMismatch, HeldTiles, GoalLost, Unconfirmed, WrongWhere, RootCovered, ToolWeak, BagNoRoom, ShareShort, ChestNoWay, ChestUnknown,
                      BossFirepower, BossDefeat, BossMissing, BossUnsupported }

// The facts an end path fills in (values only)
public struct StepEndIn
{
    public StepPath Path; public StepWhy Why;
    public string Step, Source, GoalDo, Where;     // the step's text (PlanStep.Text or the goal's text), the goal's source, its wire do and where
    public bool InPlan, ByCode, Soft; public int PlanAt, PlanOf;   // step k of n (a goal on its own: 0 of 0)
    public bool AreaStep;                          // a range farm step (n/m always)
    public string Detail;                          // the end's words: completion basis / block reason / the goal check's refusal
    public string EndWhy;                          // the goal end's sentence (logs, the experience record's cause); null: by the path
    public bool KeepCauseOnComplete;               // preserves EndWhy as ExpRun.cause even when Outcome is completed
    public string ClearedOutcome, ClearedCls;      // Orphaned: the values of the goal's end when it was cleared
    public EndBy ClearedBy;                        // Orphaned: who ended that goal (GoalEnd.By)
    public bool FromGoal; public string GoalStep;  // the end of the goal running now (AIGoals.EndIn): the plan step it ran (AIGoal.stepText, "" outside a plan)
    public int[] GoalOrders, Carried;              // the host orders the goal was set with (AIGoals.EndIn) and the ones its source follows at the end (DecideNow)
    public EndedGoal Ended;                     // the ended goal's or step's values (do, item, mode, slot: body goal_facts.last); null: not known
    public string Shown;                           // a plan step that ended without its goal (cannot start, already met): its words with the code's mark; null: Step
    public int DoneN, GroundCut, HeldCut, RootCut; // AreaEnd: done tiles, ground mismatch, held tiles, unremovable root tiles (-1 none)
    public List<(int x, int y, string ground)> CutTiles; public List<(int x, int y)> HeldTiles, RootTiles;
    public (string tiles, string layers) AreaGround;   // AreaEnd: observed coordinates and their ground in the same order
    public string Basis;                           // the basis words (StepBasis)
    public string BasisCore;                       // unmodified input basis preserved verbatim inside Basis (StepBasis.BaseWords)
    public string BasisReason;                     // the basis failure-memory reason code (StepBasis.Reason)
    public bool MoveBlocked;                       // structured movement/access block signal from execution or refusal
    public ErrandFailKind ErrandFail;              // structured chest-errand failure kind when ended from a chest errand
    public List<string> RelatedItems;              // structured English ObjectIDs related to this step end
    public int AgainN; public string AgainWords;   // the same step and shortage blocked again within 30 min (BlockRepeat): n and its words
    public long Done;                              // work already done on the ending goal before ClearGoal (take/store/smelt/gather more/craft more)
    public int GoalRev;                            // goal revision of the ending execution (0 for steps that never started a goal run: CannotStart, StepMet, SoftSkip)
    public int AnswerReport;                       // report id of the answer that caused this end (0: none)
    public long FailToken;
    public long DirectFailActId;
    public bool HasFacilityAccessBlock;
    public FacilityNoPathRef LiveNoPath;
    public float At; public long Unix;
    public long TimelineSeq, EndSeq, CauseSeq;
}

// The values of a goal or plan step that ended (StepResult.Ended), as body goal_facts.last says them: its kind's wire word, its item
// ("" for none), its mode, its target location and its slot (-1 none). Of a plan step: EndedGoal.Of (Core/AIReportGoal.cs)
public sealed partial class EndedGoal
{
    public string Do = "", Item = "", Mode = "", Where = "", From = "";
    public int Slot = -1;
    public int[] Slots;
    public bool All;
}

public sealed class StepResult
{
    public StepPath Path; public string Outcome;   // completed | blocked | unknown | system | cancelled | empty (the ExpRun words)
    public string Word;                            // the result word
    public string Trigger;                         // goal_done | goal_stalled | plan_step_failed | null (no call of its own)
    public bool GoesOn, Holds, PlanHeldApplied;    // the plan goes on to its next step / holds / was actually held by HoldNow
    public string Cls = ""; public bool PlaceBound;
    public string Step, Source, GoalDo; public bool InPlan; public int PlanAt, PlanOf;
    public string Shown = "";                     // the step as the reports show it (Step: the end path's words, which other modules compare):
                                                  // a plan step's goal: the step's words with the code's mark (as plan.now), else Step
    public EndBy By;                               // who ended a goal outside Settle (Cleared; an Orphaned result takes it from that end)
    public int[] Orders = new int[0];              // the host orders the ended goal followed: those it was set with and those its source followed just before the end (OrdersOf)
    public bool SameAgain;                         // Cleared: a replace by the same goal (its words' values the same: AIGoals.SameAim)
    public bool CountChanged;                      // Cleared: a replace whose count or count_is changed from the previous goal
    public EndedGoal Ended;                        // the ended goal's or step's values (body goal_facts.last); null: not known
    // an end an answer made (a hold, an answer's set over a running goal, a new plan whose first step cannot start): that answer's report
    // number and its why. The why's place is last_decision: why_ended points to it while last_decision is that answer (WhyEnded)
    public int Answer; public string AnswerWhy;
    public int StopAnswerReport;                   // report number of the step.stop answer that ended this step (0: none; populates EventRecord.AnswerReport without altering why_ended or host_order.note)
    public int GoalRev;                            // goal revision of the ending execution (0 when no goal run started)
    public int DoneN = -1, DoneM = -1;
    public string What = "", Where = "", Change = "", Basis = "", BasisCore = "";   // the reason: what, where, what change would undo it, the basis
    public string Facility = "";                   // the fact of a gone base facility the blocked step needs (AIFacilityLines.Fact): said in front of What (EffectiveWhat)
    public List<(int x, int y, string ground)> CutTiles;
    public (string tiles, string layers) AreaGround;
    public string EndWhy;
    public bool KeepCauseOnComplete;
    public int AgainN; public string AgainWords;
    public float At; public long Unix;
    public long TimelineSeq, EndSeq, CauseSeq;
    public long HeldTimelineSeq, HeldUnix;
    public int Nth = 1;                            // the n-th block of the held step's line (the planner fills it)
    public int AcceptedBy;                         // the report number of the answer that accepted it (0: none)
    public long AcceptedByTimelineSeq;             // timeline sequence when the held step was accepted by an answer
    public StepHandling Handling;
    public long Done;                              // work already done on the ending goal when it ended (carried into PlanHeld)
    public bool MoveBlocked;                       // whether this step ended due to a movement or route access block
    public bool ChestRoomShort;                    // whether this step ended due to chest room shortage (NoChestRoom / ChestFull)
    public ErrandFailKind ErrandFail;              // structured chest-errand failure kind when ended from a chest errand
    public List<string> RelatedItems = new List<string>();   // structured English ObjectIDs related to this end (never null)
    public long FailToken;
    public long DirectFailActId;
    public bool HasFacilityAccessBlock;
    public FacilityNoPathRef LiveNoPath;
    public bool LiveNoPathActive;
    public List<(int x, int y)> ShownTiles;
    public long[] FailRefIds;

    // The value ClearGoal takes: the sentence (logs, the experience record's cause), the outcome and class as values, this result
    public GoalEnd ToGoalEnd() => new GoalEnd(EndWhy ?? AIStepResult.DefaultEndWhy(this), Outcome, Cls) { Result = this, KeepCauseOnComplete = KeepCauseOnComplete };
    // Deep copy of this result and its mutable reference fields (Orders, Ended, CutTiles).
    public StepResult Copy() => CopyOf(this);

    public static StepResult CopyOf(StepResult src) => CopyWithFallback(src, null);

    public static StepResult MergeCopy(StepResult primary, StepResult secondary) => CopyWithFallback(primary, secondary);

    private static StepResult CopyWithFallback(StepResult src, StepResult fallback)
    {
        if (src == null) return null;
        var copy = new StepResult();
        copy.Path = src.Path;
        copy.Outcome = src.Outcome;
        copy.Word = src.Word;
        copy.Trigger = src.Trigger;
        copy.GoesOn = src.GoesOn;
        copy.Holds = src.Holds;
        copy.PlanHeldApplied = src.PlanHeldApplied;
        copy.Cls = src.Cls;
        copy.PlaceBound = src.PlaceBound;
        copy.Step = src.Step;
        copy.Source = src.Source;
        copy.GoalDo = src.GoalDo;
        copy.InPlan = src.InPlan;
        copy.PlanAt = src.PlanAt;
        copy.PlanOf = src.PlanOf;
        copy.Shown = src.Shown;
        copy.By = src.By;
        if (src.Orders != null)
        {
            var orders = new int[src.Orders.Length];
            for (int i = 0; i < src.Orders.Length; i++) orders[i] = src.Orders[i];
            copy.Orders = orders;
        }
        else
        {
            copy.Orders = null;
        }
        copy.SameAgain = src.SameAgain;
        copy.CountChanged = src.CountChanged;
        if (src.Ended != null)
        {
            var ended = new EndedGoal();
            ended.Do = src.Ended.Do;
            ended.Item = src.Ended.Item;
            ended.Mode = src.Ended.Mode;
            ended.Where = src.Ended.Where ?? "";
            ended.Slot = src.Ended.Slot;
            ended.Slots = CopyInts(src.Ended.Slots);
            ended.All = src.Ended.All;
            ended.From = src.Ended.From ?? "";
            copy.Ended = ended;
        }
        copy.Answer = src.Answer;
        copy.AnswerWhy = src.AnswerWhy;
        copy.StopAnswerReport = src.StopAnswerReport;
        copy.GoalRev = src.GoalRev;
        copy.DoneN = src.DoneN;
        copy.DoneM = src.DoneM;
        copy.What = src.What;
        copy.Facility = src.Facility;
        copy.Where = src.Where;
        copy.Change = src.Change;
        copy.Basis = src.Basis;
        copy.BasisCore = src.BasisCore;
        if (src.CutTiles != null)
        {
            var tiles = new List<(int x, int y, string ground)>(src.CutTiles.Count);
            for (int i = 0; i < src.CutTiles.Count; i++) tiles.Add(src.CutTiles[i]);
            copy.CutTiles = tiles;
        }
        copy.AreaGround = src.AreaGround;
        copy.EndWhy = src.EndWhy;
        copy.KeepCauseOnComplete = src.KeepCauseOnComplete;
        copy.AgainN = src.AgainN;
        copy.AgainWords = src.AgainWords;
        copy.At = src.At;
        copy.Unix = src.Unix;
        copy.TimelineSeq = src.TimelineSeq;
        copy.EndSeq = src.EndSeq;
        copy.CauseSeq = src.CauseSeq;
        copy.HeldTimelineSeq = src.HeldTimelineSeq;
        copy.HeldUnix = src.HeldUnix;
        copy.Nth = src.Nth;
        copy.AcceptedBy = src.AcceptedBy;
        copy.AcceptedByTimelineSeq = src.AcceptedByTimelineSeq;
        copy.Handling = src.Handling;
        copy.Done = src.Done;
        copy.MoveBlocked = src.MoveBlocked;
        copy.ChestRoomShort = src.ChestRoomShort;
        copy.ErrandFail = src.ErrandFail;
        copy.RelatedItems = src.RelatedItems == null ? new List<string>() : new List<string>(src.RelatedItems);
        copy.FailToken = src.FailToken;
        copy.DirectFailActId = src.DirectFailActId;
        copy.HasFacilityAccessBlock = src.HasFacilityAccessBlock;
        copy.LiveNoPath = src.LiveNoPath;
        copy.LiveNoPathActive = src.LiveNoPathActive;
        if (src.ShownTiles != null) copy.ShownTiles = new List<(int x, int y)>(src.ShownTiles);
        copy.FailRefIds = CopyLongs(src.FailRefIds);
        if (fallback != null)
        {
            if ((copy.FailRefIds == null || copy.FailRefIds.Length == 0) && fallback.FailRefIds != null && fallback.FailRefIds.Length > 0)
                copy.FailRefIds = CopyLongs(fallback.FailRefIds);
            if (string.IsNullOrEmpty(copy.What) && !string.IsNullOrEmpty(fallback.What))
                copy.What = fallback.What;
            if (copy.CauseSeq == 0 && fallback.CauseSeq > 0)
                copy.CauseSeq = fallback.CauseSeq;
            if (!copy.PlanHeldApplied && fallback.PlanHeldApplied)
            {
                copy.PlanHeldApplied = true;
                if (copy.HeldTimelineSeq <= 0) copy.HeldTimelineSeq = fallback.HeldTimelineSeq;
                if (copy.HeldUnix <= 0) copy.HeldUnix = fallback.HeldUnix;
            }
            if (fallback.Nth > copy.Nth) copy.Nth = fallback.Nth;
            if (string.IsNullOrEmpty(copy.Change) && !string.IsNullOrEmpty(fallback.Change))
                copy.Change = fallback.Change;
            if (copy.Handling == StepHandling.None && fallback.Handling != StepHandling.None)
                copy.Handling = fallback.Handling;
            if (copy.AcceptedBy == 0 && fallback.AcceptedBy > 0)
            {
                copy.AcceptedBy = fallback.AcceptedBy;
                copy.AcceptedByTimelineSeq = fallback.AcceptedByTimelineSeq;
            }
        }
        return copy;
    }

    public static StepResult ResolveForReport(StepResult src, ReportFailRefSnapshot resolver)
    {
        var copy = CopyOf(src);
        if (copy == null || resolver == null) return copy;
        if (copy.Outcome != "blocked")
        {
            copy.LiveNoPathActive = false;
            copy.FailRefIds = null;
            return copy;
        }
        copy.LiveNoPathActive = copy.LiveNoPath.HasValue && ReportFailRefSnapshot.IsLiveNoPathOf(resolver, copy.LiveNoPath);
        List<long> ids = null;
        void AddId(long id)
        {
            if (!FailRefEntry.IsSafeId(id)) return;
            if (ids == null) ids = new List<long>();
            if (!ids.Contains(id)) ids.Add(id);
        }
        if (copy.FailRefIds != null)
            for (int i = 0; i < copy.FailRefIds.Length; i++) AddId(copy.FailRefIds[i]);
        if (copy.DirectFailActId > 0) AddId(copy.DirectFailActId);
        if (copy.LiveNoPathActive && copy.LiveNoPath.ActId > 0) AddId(copy.LiveNoPath.ActId);
        if (!copy.HasFacilityAccessBlock && copy.FailToken > 0)
        {
            var entries = ReportFailRefSnapshot.BatchEntriesOf(resolver, copy.FailToken);
            if (entries != null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    var e = entries[i];
                    if (!FailRefEntry.IsSafeId(e.ActId)) continue;
                    if (e.IsTile)
                    {
                        if (!e.HasTile || !HasShownTile(copy.ShownTiles, e.X, e.Y)) continue;
                        AddId(e.ActId);
                    }
                    else if (MatchesRenderedReason(copy, e.Why))
                    {
                        AddId(e.ActId);
                    }
                }
            }
        }
        copy.FailRefIds = ids != null && ids.Count > 0 ? ids.ToArray() : null;
        return copy;
    }

    private static bool MatchesRenderedReason(StepResult copy, string actWhy)
    {
        if (copy == null || string.IsNullOrWhiteSpace(actWhy)) return false;
        if (TrimEquals(copy.What, actWhy)) return true;
        if (TrimEquals(copy.Basis, actWhy)) return true;
        if (StartsWithExact(copy.Basis, copy.BasisCore) && TrimEquals(copy.BasisCore, actWhy)) return true;
        return false;
    }

    private static bool StartsWithExact(string text, string prefix)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(prefix) || prefix.Length > text.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
            if (text[i] != prefix[i]) return false;
        return true;
    }

    private static bool TrimEquals(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        int a0 = 0, a1 = a.Length;
        while (a0 < a1 && char.IsWhiteSpace(a[a0])) a0++;
        while (a1 > a0 && char.IsWhiteSpace(a[a1 - 1])) a1--;
        int b0 = 0, b1 = b.Length;
        while (b0 < b1 && char.IsWhiteSpace(b[b0])) b0++;
        while (b1 > b0 && char.IsWhiteSpace(b[b1 - 1])) b1--;
        int len = a1 - a0;
        if (len <= 0 || len != b1 - b0) return false;
        for (int i = 0; i < len; i++)
            if (a[a0 + i] != b[b0 + i]) return false;
        return true;
    }

    private static bool HasShownTile(List<(int x, int y)> tiles, int x, int y)
    {
        if (tiles == null) return false;
        for (int i = 0; i < tiles.Count; i++)
            if (tiles[i].x == x && tiles[i].y == y) return true;
        return false;
    }

    private static long[] CopyLongs(long[] src)
    {
        if (src == null) return null;
        var dst = new long[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = src[i];
        return dst;
    }

    private static int[] CopyInts(int[] src)
    {
        if (src == null) return null;
        var dst = new int[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = src[i];
        return dst;
    }
}

// What a step check's refusal is, beside its words (the planner reads the mark, not the sentence; cleared before a plan step's check,
// and Take clears it as it reads it, so no later check reads a mark it did not set)
//  - Met: the step's aim already holds (a goto or home where it stands) — the step is done, not blocked.
//  - WhereBound: the step's where is the cause (a farm range outside the farm room, a where of a wrong form, a place not known) — a
//    place-bound block (the same item elsewhere is not blocked by it).
public static class AIStepRefusal
{
    public struct Mark
    {
        public bool Met, WhereBound;
        public StepWhy Kind;
        public List<string> RelatedItems;
    }
    public static bool Met { get; private set; }
    public static bool WhereBound { get; private set; }
    public static StepWhy Kind { get; private set; }
    private static List<string> _relatedItems;
    public static IReadOnlyList<string> RelatedItems => _relatedItems;
    public static void Clear() { Met = false; WhereBound = false; Kind = StepWhy.None; _relatedItems = null; }
    public static string MetWords(string words) { Met = true; return words; }
    public static string WhereWords(string words) { if (words != null) WhereBound = true; return words; }
    public static string WhyWords(string words, StepWhy kind) { if (words != null && kind != StepWhy.None) Kind = kind; return words; }
    public static string ItemWords(string words, params string[] items)
    {
        if (words != null) AddItems(items);
        return words;
    }
    public static void AddItem(string item)
    {
        if (string.IsNullOrEmpty(item)) return;
        if (_relatedItems == null) _relatedItems = new List<string>();
        _relatedItems.Add(item);
    }
    public static void AddItems(IEnumerable<string> items)
    {
        if (items == null) return;
        foreach (var item in items) AddItem(item);
    }
    // the reader's one read: the marks as they are, then cleared
    public static Mark Take()
    {
        var m = new Mark
        {
            Met = Met,
            WhereBound = WhereBound,
            Kind = Kind,
            RelatedItems = _relatedItems == null ? new List<string>() : new List<string>(_relatedItems),
        };
        Clear();
        return m;
    }
}

// The order the planner applies a result in (SettleSteps)
public enum SettleStep { RecordLast, CodeHandled, Hold, OrderNote, EventLine, Report, Advance, PlanEnd, IdleStart, None }

// Where a result's basis is read from (one place: AIPlanner.StepResult Basis)
public interface IStepBasis { StepBasis Of(in StepEndIn x); }
public struct StepBasis { public string Words; public string BaseWords; public string Blocks; public long SinceUnix; public int Count; public string Reason; }

public static partial class AIStepResult
{
    public const string HeldHead = "붙잡힘 — ";
    public const string DroppedHead = "버림(";
    public const int WhereTiles = 3;

    public static StepResult Decide(in StepEndIn x)
    {
        var r = new StepResult
        {
            Path = x.Path, Step = x.Step ?? "", Shown = x.FromGoal && !string.IsNullOrEmpty(x.GoalStep) ? x.GoalStep : x.Shown ?? x.Step ?? "", Source = x.Source ?? "", GoalDo = x.GoalDo ?? "", InPlan = x.InPlan, PlanAt = x.PlanAt, PlanOf = x.PlanOf,
            At = x.At, Unix = x.Unix, TimelineSeq = x.TimelineSeq, EndSeq = x.EndSeq, CauseSeq = x.CauseSeq, Basis = x.Basis ?? "", BasisCore = x.BasisCore ?? "", AreaGround = x.AreaGround, EndWhy = x.EndWhy, KeepCauseOnComplete = x.KeepCauseOnComplete, AgainN = x.AgainN, AgainWords = x.AgainWords, What = x.Detail ?? "",
            Orders = OrdersOf(x.GoalOrders, x.Carried), Ended = x.Ended, Done = x.Done > 0 ? x.Done : 0, GoalRev = x.GoalRev, StopAnswerReport = x.AnswerReport,
            RelatedItems = CleanRelatedItems(x.RelatedItems),
            FailToken = x.FailToken, DirectFailActId = x.DirectFailActId, HasFacilityAccessBlock = x.HasFacilityAccessBlock, LiveNoPath = x.LiveNoPath,
            ChestRoomShort = x.Why == StepWhy.NoChestRoom || x.ErrandFail == ErrandFailKind.ChestFull,
            ErrandFail = x.ErrandFail,
        };
        var path = x.Path;
        if (x.Soft && (path == StepPath.ExecBlocked || path == StepPath.CannotStart || path == StepPath.Orphaned || path == StepPath.Unconfirmed)) path = StepPath.SoftFail;
        switch (path)
        {
            case StepPath.Finished: Set(r, "completed", "완료", "goal_done", true); break;
            case StepPath.UpperStop: Set(r, "completed", "완료(위쪽이 끝냄)", "goal_done", true); break;
            case StepPath.AreaEnd:
            {
                int ground = Math.Max(0, x.GroundCut), held = Math.Max(0, x.HeldCut), root = Math.Max(0, x.RootCut), done = Math.Max(0, x.DoneN);
                r.DoneN = done; r.DoneM = done + ground + held + root; r.What = "";
                if (ground + held + root == 0) { Set(r, "completed", "완료", "goal_done", true); break; }
                Set(r, "blocked", "막힘", "goal_stalled", false);
                r.Cls = ground > 0 ? ClsOf(StepWhy.GroundMismatch) : held > 0 ? ClsOf(StepWhy.HeldTiles) : ClsOf(StepWhy.RootCovered);
                r.PlaceBound = true;
                r.CutTiles = x.CutTiles;
                r.ShownTiles = ShownTilesOf(x.CutTiles, x.HeldTiles, x.RootTiles);
                r.Where = TilesWords(x.CutTiles, x.HeldTiles, x.RootTiles, ground + held + root);
                break;
            }
            case StepPath.ExecBlocked: Set(r, "blocked", "막힘", "goal_stalled", false); r.Cls = ClsOf(x.Why); r.PlaceBound = PlaceBoundCls(r.Cls); break;
            case StepPath.Unconfirmed: Set(r, "unknown", "결과 모름", "goal_stalled", false); break;
            case StepPath.CannotStart:   // its where the cause: a place-bound block; else by its kind
                Set(r, "blocked", "막힘", "plan_step_failed", false); r.Cls = StartClass(x); r.PlaceBound = PlaceBoundCls(r.Cls); break;
            case StepPath.Orphaned:
            {
                string o = string.IsNullOrEmpty(x.ClearedOutcome) ? "blocked" : x.ClearedOutcome;
                Set(r, o, OutcomeWord(o, x.ClearedBy), "plan_step_failed", false);
                r.Cls = x.ClearedCls ?? "";
                break;
            }
            case StepPath.SoftFail: Set(r, "blocked", "막힘", null, true); r.Handling = StepHandling.SoftSkipped; r.Cls = x.Path == StepPath.CannotStart ? StartClass(x) : x.Path == StepPath.Orphaned ? x.ClearedCls ?? "" : ClsOf(x.Why); break;
            case StepPath.EmptyPass: Set(r, "empty", OutcomeWord("empty", EndBy.None), null, true); r.Handling = StepHandling.EmptyPassed; break;
            case StepPath.Defer: Set(r, "cancelled", OutcomeWord("cancelled", EndBy.None), null, true); break;
        }
        r.Path = path;
        if (r.Outcome == "blocked" && (x.Path == StepPath.ExecBlocked || x.Path == StepPath.CannotStart))
            r.MoveBlocked = x.MoveBlocked || IsMoveBasisReason(x.BasisReason, x.Path, x.Why) || IsMoveStepWhy(x.Path, x.Why, x.GoalDo);
        if (x.AreaStep && r.DoneM < 0 && path == StepPath.Finished) { r.DoneN = Math.Max(0, x.DoneN); r.DoneM = r.DoneN; }
        return r;
    }

    // Distinguishes current execution movement blocks from historical failure-memory records attached to non-movement blocks
    // (such as full chests, missing chest items, or pre-start refusals).
    private static bool IsMoveBasisReason(string basisReason, StepPath path, StepWhy why)
    {
        if (path != StepPath.ExecBlocked) return false;
        if (why != StepWhy.None && why != StepWhy.Stalled) return false;
        return basisReason == "PlanNone" || basisReason == "TripStop";
    }

    private static bool IsMoveStepWhy(StepPath path, StepWhy why, string goalDo)
        => path == StepPath.ExecBlocked && why == StepWhy.Stalled
           && (goalDo == "goto" || goalDo == "explore" || goalDo == "home" || goalDo == "recover_grave");

    public static List<string> CleanRelatedItems(IEnumerable<string> items)
    {
        var outList = new List<string>();
        if (items == null) return outList;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in items)
        {
            if (!IsEnglishObjectId(raw)) continue;
            if (seen.Add(raw)) outList.Add(raw);
        }
        return outList;
    }

    private static bool IsEnglishObjectId(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        char c0 = s[0];
        if (c0 < 'A' || c0 > 'Z') return false;
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    private static void Set(StepResult r, string outcome, string word, string trigger, bool goesOn)
    {
        r.Outcome = outcome; r.Word = word; r.Trigger = trigger; r.GoesOn = goesOn; r.Holds = !goesOn;
    }

    // "안 된 칸 (3,3) (3,4) (3,5) 외 6칸": the ground tiles first, then the held ones
    private static string TilesWords(List<(int x, int y, string ground)> cut, List<(int x, int y)> held, List<(int x, int y)> root, int total)
    {
        var all = new List<string>();
        if (cut != null) foreach (var t in cut) { string s = $"({t.x},{t.y})"; if (!all.Contains(s)) all.Add(s); }
        if (held != null) foreach (var t in held) { string s = $"({t.x},{t.y})"; if (!all.Contains(s)) all.Add(s); }
        if (root != null) foreach (var t in root) { string s = $"({t.x},{t.y})"; if (!all.Contains(s)) all.Add(s); }
        if (all.Count == 0) return "";
        int shown = Math.Min(WhereTiles, all.Count);
        int more = Math.Max(total, all.Count) - shown;
        return "안 된 칸 " + string.Join(" ", all.GetRange(0, shown)) + (more > 0 ? $" 외 {more}칸" : "");
    }

    private static List<(int x, int y)> ShownTilesOf(List<(int x, int y, string ground)> cut, List<(int x, int y)> held, List<(int x, int y)> root)
    {
        var all = new List<(int x, int y)>();
        void Add(int x, int y)
        {
            if (all.Count >= WhereTiles) return;
            for (int i = 0; i < all.Count; i++) if (all[i].x == x && all[i].y == y) return;
            all.Add((x, y));
        }
        if (cut != null) foreach (var t in cut) Add(t.x, t.y);
        if (held != null) foreach (var t in held) Add(t.x, t.y);
        if (root != null) foreach (var t in root) Add(t.x, t.y);
        return all;
    }

    // The experience class of a blocked step (by the ① rules' reason)
    public static string ClsOf(StepWhy w)
    {
        switch (w)
        {
            case StepWhy.MaterialShort: return "cannot_craft";
            case StepWhy.BagNoRoom: return "bag_no_room";
            case StepWhy.ShareShort: return "share_short";
            case StepWhy.ChestNoWay: return "chest_no_way";
            case StepWhy.ChestUnknown: return "chest_unknown";
            case StepWhy.NoChestRoom: return "no_place";
            case StepWhy.NotInChest: return "no_source";
            case StepWhy.NoRecipient: case StepWhy.NotTaken: return "no_target";
            case StepWhy.NoSpot: return "no_spot";
            case StepWhy.NoItem: return "no_item";
            case StepWhy.Stalled: return "stalled";
            case StepWhy.NothingToDo: return "only_wait";
            case StepWhy.GroundMismatch: return "ground_mismatch";
            case StepWhy.HeldTiles: return "held_tiles";
            case StepWhy.WrongWhere: return "wrong_where";
            case StepWhy.RootCovered: return "root_covered";
            case StepWhy.ToolWeak: return "tool_weak";
            case StepWhy.BossFirepower: return "boss_firepower";
            case StepWhy.BossDefeat: return "boss_defeat";
            case StepWhy.BossMissing: return "boss_missing";
            case StepWhy.BossUnsupported: return "boss_unsupported";
            default: return "";
        }
    }

    private static string StartClass(StepEndIn x) => x.Why == StepWhy.None ? ClsOfDo(x.GoalDo) : ClsOf(x.Why);

    // The class of a step that could not start, by its kind
    public static string ClsOfDo(string d)
    {
        switch (d ?? "")
        {
            case "store": case "home": return "no_place";
            case "take": return "no_source";
            case "craft": case "smelt": return "cannot_craft";
            case "give": return "no_target";
            case "place": return "no_spot";
            case "hunt": return "boss_missing";
            default: return "";
        }
    }

    public static bool PlaceBoundCls(string cls) => cls == "ground_mismatch" || cls == "held_tiles" || cls == "wrong_where" || cls == "root_covered";
    public static bool TransientStateCls(string cls) => cls == "bag_no_room" || cls == "share_short" || cls == "chest_no_way" || cls == "chest_unknown";

    // A goal that ended outside Settle (AIPlanner.NoteCleared): its end as a result of its own — no trigger, no plan going on or
    // held (Settle does not run for it), the end's sentence in full as the reason. shown: the plan step it ran (the step's words with
    // the code's mark) or the goal's words.
    public static StepResult Cleared(string outcome, EndBy by, string why, string shown, string source, float at, long unix, int[] orders, int goalRev = 0, long endSeq = 0, long timelineSeq = 0, long causeSeq = 0, bool countChanged = false)
    {
        string o = string.IsNullOrEmpty(outcome) ? "cancelled" : outcome;
        var r = new StepResult
        {
            Path = StepPath.Cleared, Step = shown ?? "", Shown = shown ?? "", Source = source ?? "", At = at, Unix = unix,
            TimelineSeq = timelineSeq, EndSeq = endSeq, CauseSeq = causeSeq, CountChanged = countChanged,
            What = why ?? "", EndWhy = why, By = by, Orders = OrdersOf(orders), GoalRev = goalRev,
        };
        Set(r, o, OutcomeWord(o, by), null, false);
        r.Holds = false;
        return r;
    }

    // The host orders an ended goal followed (StepResult.Orders): every id of the lists given (the ones the goal was set with, the
    // ones its source followed just before the end, the ones the ending place read before it closed them), once each, the oldest first
    public static int[] OrdersOf(params int[][] lists)
    {
        var all = new SortedSet<int>();
        if (lists != null) foreach (var l in lists) if (l != null) foreach (int id in l) all.Add(id);
        var r = new int[all.Count]; all.CopyTo(r);
        return r;
    }

    // An Orphaned result (a plan step's goal cleared outside the plan) of the end that was cleared (its Cleared result): it is made as
    // before (its path, reason, word, trigger, hold) and takes only what the report shows of that end — the step's words, who ended it,
    // the orders it carried — so one end is shown once.
    public static void TakeCleared(StepResult orphaned, StepResult cleared)
    {
        if (orphaned == null || cleared == null) return;
        orphaned.Shown = cleared.Shown; orphaned.By = cleared.By; orphaned.Orders = cleared.Orders; orphaned.Ended = cleared.Ended ?? orphaned.Ended;
        orphaned.GoalRev = cleared.GoalRev;
        if (cleared.EndSeq > 0) orphaned.EndSeq = cleared.EndSeq;
        if (orphaned.TimelineSeq <= 0 && cleared.TimelineSeq > 0) orphaned.TimelineSeq = cleared.TimelineSeq;
        if (orphaned.CauseSeq <= 0 && cleared.CauseSeq > 0) orphaned.CauseSeq = cleared.CauseSeq;
        orphaned.CountChanged = cleared.CountChanged;
        if (cleared.Outcome == "blocked")
        {
            orphaned.FailToken = cleared.FailToken;
            orphaned.DirectFailActId = cleared.DirectFailActId;
            orphaned.HasFacilityAccessBlock = cleared.HasFacilityAccessBlock;
            orphaned.LiveNoPath = cleared.LiveNoPath;
            orphaned.LiveNoPathActive = cleared.LiveNoPathActive;
            orphaned.ShownTiles = cleared.ShownTiles != null ? new List<(int x, int y)>(cleared.ShownTiles) : null;
            orphaned.FailRefIds = cleared.FailRefIds != null ? (long[])cleared.FailRefIds.Clone() : null;
        }
    }

    // The result words of every report field (the bridge's OUT_KO is the same table: memrender.mjs). cancelled by who ended it.
    public static string OutcomeWord(string outcome, EndBy by)
    {
        switch (outcome ?? "")
        {
            case "completed": return "완료";
            case "blocked": return "막힘";
            case "exhausted": return "탐험할 곳 없음";
            case "replaced": return "다른 목표로 바뀜";
            case "system": return "실행 장애";
            case "unknown": return "결과 모름";
            case "empty": return "빈손 꺼내기(완료 아님)";
            case "cancelled": return by == EndBy.Host ? "호스트가 취소" : by == EndBy.Hold ? "내려놓음(hold)" : "코드가 바꿈";
            default: return outcome ?? "";
        }
    }

    public static string DefaultEndWhy(StepResult r)
    {
        switch (r.Path)
        {
            case StepPath.Finished: return ExpRun.ProgramCompletedWhy;
            case StepPath.UpperStop: return ExpRun.UpperStopWhy;
            case StepPath.AreaEnd: return r.Outcome == "completed" ? ExpRun.ProgramCompletedWhy : (r.GoalDo == "clear_floor" ? $"바닥 청소 범위 막힘(된 칸 {r.DoneN}/{r.DoneM})" : $"밭 범위 막힘(된 칸 {r.DoneN}/{r.DoneM})");
            default: return r.What ?? "";
        }
    }

    public static string HandlingWord(StepHandling handling)
    {
        switch (handling)
        {
            case StepHandling.SoftSkipped: return "건너뜀";
            case StepHandling.EmptyPassed: return "빈손 넘김";
            case StepHandling.K1PutBack: return "제자리로 되돌림";
            case StepHandling.RetriedOtherChest: return "다른 상자로 다시";
            default: return "";
        }
    }

    // "막힘(된 칸 0/9)"
    public static string Head(StepResult r) => r == null ? "" : r.Word + (r.DoneM >= 0 ? $"(된 칸 {r.DoneN}/{r.DoneM})" : "");

    public const string RemainingStoreBlockedNote = "같은 기지의 남은 보관 단계도 상자 빈칸이 부족할 수 있음";

    // Appends a factual note to Basis when a store step fails for chest room shortage and a remaining plan step targets the same base.
    public static void NoteRemainingStoreBlocked(StepResult r, IList<(string Do, string Where)> rest, Func<string, string> baseIdOf, string currentWhere)
    {
        if (r == null || r.Outcome != "blocked" || r.Cls != "no_place" || r.GoalDo != "store" || !r.ChestRoomShort || rest == null || rest.Count == 0)
            return;
        string curBase = baseIdOf != null ? baseIdOf(currentWhere) : null;
        bool sameBaseNext = false;
        for (int i = 0; i < rest.Count; i++)
        {
            var st = rest[i];
            if (st.Do != "store") break;
            if (baseIdOf != null)
            {
                string nextBase = baseIdOf(st.Where);
                if (!string.IsNullOrEmpty(curBase) && !string.IsNullOrEmpty(nextBase))
                {
                    if (string.Equals(curBase, nextBase, StringComparison.Ordinal)) { sameBaseNext = true; break; }
                    continue;
                }
            }
            if (SameStoreBaseWhere(currentWhere, st.Where)) { sameBaseNext = true; break; }
        }
        if (!sameBaseNext || HasPhrase(r.Basis, RemainingStoreBlockedNote)) return;
        r.Basis = string.IsNullOrEmpty(r.Basis) ? RemainingStoreBlockedNote : r.Basis + " · " + RemainingStoreBlockedNote;
    }

    private static bool SameStoreBaseWhere(string a, string b)
    {
        string na = NormalizeStoreBaseWhere(a);
        string nb = NormalizeStoreBaseWhere(b);
        return !string.IsNullOrEmpty(na) && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeStoreBaseWhere(string w)
    {
        string t = string.IsNullOrWhiteSpace(w) ? null : w.Trim();
        if (t == null || t == "null" || t == "base" || t == "base:main") return "base:main";
        if (t.StartsWith("base:", StringComparison.OrdinalIgnoreCase)) return t;
        return "";
    }

    private static bool HasPhrase(string text, string phrase)
        => !string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(phrase) && text.IndexOf(phrase, StringComparison.Ordinal) >= 0;

    public static string EffectiveWhat(StepResult r)
    {
        if (r == null) return "";
        string what = r.What ?? "";
        if (r.LiveNoPathActive && !HasPhrase(what, AIFacilityNoPath.StillLiveLine))
            what = string.IsNullOrEmpty(what) ? AIFacilityNoPath.StillLiveLine : what + " · " + AIFacilityNoPath.StillLiveLine;
        return WithFacility(r.Facility, what);
    }
    // a blocked step's reason behind the fact of the gone facility it needs ("" none: the reason as it is)
    public static string WithFacility(string fact, string why)
    {
        if (string.IsNullOrEmpty(fact)) return why;
        return string.IsNullOrEmpty(why) ? fact : fact + " " + why;
    }

    public static bool HasCompleteFailureReason(StepResult r)
        => r != null && r.Outcome == "blocked"
            && (!string.IsNullOrEmpty(EffectiveWhat(r)) || !string.IsNullOrEmpty(r.Basis));

    // "{Word}{(된 칸 n/m)}{ · Handling}{ · 받아들임(보고 #k)} · {때} — {What}{ · Where}{ · Change}{ · 근거: Basis}" (empty parts left out)
    public static string WhyEnded(StepResult r, long unixNow)
    {
        if (r == null) return "";
        var head = new StringBuilder(Head(r));
        string handling = HandlingWord(r.Handling);
        if (!string.IsNullOrEmpty(handling)) head.Append(" · ").Append(handling);
        if (r.AcceptedBy > 0) head.Append($" · 받아들임(보고 #{r.AcceptedBy})");
        string when = AIClockWords.Rel(r.Unix, unixNow);
        if (when != "") head.Append(" · ").Append(when);

        string what = EffectiveWhat(r);
        string again = r.Nth < 2 && !string.IsNullOrEmpty(r.AgainWords) ? r.AgainWords : "";
        var parts = new List<string>();
        if (what != "") parts.Add(what);
        if (again != "") parts.Add(again);
        if (!string.IsNullOrEmpty(r.Where)) parts.Add(r.Where);
        if (!string.IsNullOrEmpty(r.Change)) parts.Add(r.Change);
        if (!string.IsNullOrEmpty(r.Basis)) parts.Add("근거: " + r.Basis);
        if (parts.Count > 0) head.Append(" — ").Append(string.Join(" · ", parts));
        return head.ToString();
    }

    // Fallback event text for a step result when rendered outside structured timeline entries.
    public static string EventLine(StepResult r, bool detailed)
    {
        if (r == null) return "";
        string handling = HandlingWord(r.Handling);
        string word = r.Word + (string.IsNullOrEmpty(handling) ? "" : " · " + handling);
        string head = r.InPlan && r.PlanOf > 0 ? $"계획 {r.PlanAt}/{r.PlanOf}단계 {word}: {r.Shown}" : $"목표 {word}: {r.Shown}";
        if (r.DoneM >= 0) head += $" (된 칸 {r.DoneN}/{r.DoneM})";
        if (!detailed) return head;
        string effWhat = EffectiveWhat(r);
        string more = !string.IsNullOrEmpty(effWhat) ? effWhat : !string.IsNullOrEmpty(r.Where) ? r.Where : r.Basis;
        return string.IsNullOrEmpty(more) ? head : head + " — " + more;
    }

    // plan.stopped.why of a plan the answer or the host let go while it was held: "버림(hold) — 막힘(된 칸 0/9)"
    public static string DroppedWhy(string by, StepResult r) => DroppedHead + by + ")" + (r == null ? "" : " — " + Head(r));

    // host_order.note: "{단계} 막힘(계획 4/7단계)"
    public static string OrderNote(StepResult r)
    {
        if (r == null) return "";
        return $"{r.Shown} {r.Word}" + (r.InPlan && r.PlanOf > 0 ? $"(계획 {r.PlanAt}/{r.PlanOf}단계)" : "");
    }

    // The order a result is applied in. inPlan: a step of the plan; lastStep: no step after it; codeHandled: a block the code
    // handles (a step done first put back, a route tried with another chest).
    public static List<SettleStep> SettleSteps(StepResult r, bool inPlan, bool lastStep, bool codeHandled)
    {
        var s = new List<SettleStep>();
        s.Add(SettleStep.RecordLast);
        if (r == null) return s;
        if (!inPlan) { s.Add(SettleStep.OrderNote); s.Add(SettleStep.EventLine); s.Add(SettleStep.IdleStart); s.Add(SettleStep.Report); return s; }
        if (r.Holds)
        {
            if (codeHandled) { s.Add(SettleStep.CodeHandled); return s; }
            s.Add(SettleStep.Hold); s.Add(SettleStep.OrderNote); s.Add(SettleStep.EventLine);
            s.Add(SettleStep.Report); s.Add(SettleStep.IdleStart);
            return s;
        }
        if (!lastStep) { s.Add(SettleStep.EventLine); s.Add(SettleStep.Advance); return s; }
        s.Add(SettleStep.PlanEnd); s.Add(SettleStep.OrderNote); s.Add(SettleStep.EventLine); s.Add(SettleStep.IdleStart); s.Add(SettleStep.Report);
        return s;
    }
}

// A count-less range farm step found done (AIFarm AreaJudge): its done tiles n and the range's tiles not done — empty plots whose
// ground does not fit the seed, then tiles held out after a failure (a tile in both counts once, as ground). Tiles outside the
// range are not counted. m = n + not done.
public sealed class AIAreaVerdict
{
    public int DoneN;
    public List<(int x, int y, string ground)> Ground = new List<(int x, int y, string ground)>();
    public List<(int x, int y)> Held = new List<(int x, int y)>();
    public List<(int x, int y)> Root = new List<(int x, int y)>();
    public int NotDone => Ground.Count + Held.Count + Root.Count;
    public int DoneM => DoneN + NotDone;

    public static AIAreaVerdict Of(int doneN, IEnumerable<(int x, int y, string ground)> ground, IEnumerable<(int x, int y)> held, Func<int, int, bool> inArea, IEnumerable<(int x, int y)> root = null)
    {
        var v = new AIAreaVerdict { DoneN = Math.Max(0, doneN) };
        var seen = new HashSet<(int, int)>();
        if (ground != null) foreach (var t in ground) if ((inArea == null || inArea(t.x, t.y)) && seen.Add((t.x, t.y))) v.Ground.Add(t);
        if (held != null) foreach (var t in held) if ((inArea == null || inArea(t.x, t.y)) && seen.Add((t.x, t.y))) v.Held.Add(t);
        if (root != null) foreach (var t in root) if ((inArea == null || inArea(t.x, t.y)) && seen.Add((t.x, t.y))) v.Root.Add(t);
        return v;
    }

    // Compare the observed coordinates first. Which tiles count as not done can change while their ground stays the same.
    public static (string tiles, string layers) GroundSign(IEnumerable<(int x, int y, string ground)> range)
    {
        if (range == null) return default;
        var ordered = new List<(int x, int y, string ground)>(range);
        if (ordered.Count == 0) return default;
        ordered.Sort((a, b) => a.x == b.x ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        var tiles = new StringBuilder();
        var layers = new StringBuilder();
        foreach (var t in ordered)
        {
            tiles.Append(t.x).Append(',').Append(t.y).Append(';');
            layers.Append(t.ground).Append(';');
        }
        return (tiles.ToString(), layers.ToString());
    }
    public static (string tiles, string layers) Sign(StepResult r) => r == null ? default : r.AreaGround;
}
