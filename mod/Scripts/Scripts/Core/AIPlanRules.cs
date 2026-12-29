// AIPlanRules — the upper-LLM planner's decision rules and the plan queue, Unity-free so Tools/core-tests can check them
// (자연어 명령 검수 F8; work/2026-11/2026-11-05-자연어-명령/3-독립검수.md, 4-검수반영·계획.md). AIPlanner (Unity side)
// asks these and does the I/O.
//
// - Watching: when the upper LLM is asked by the 2-minute look and the triggers — auto on, a goal running, a plan step
//   about to start, or after any hold answer (검수 B1). A hold keeps the member watched until the next set or /ai stop,
//   on purpose (재검수 R4, user decision 3d "늘 스스로 이어 간다"): standing after a hold it is still asked every 2 minutes
//   and may come back to a put-off instruction or pick the next thing by itself.
// - Stale answers: an answer to the host speaking (host_said, host_goal) is never lost (검수 B2): keep / ask are applied
//   anyway; set / hold are asked again once with the host's line still new, and a second stale answer keeps its say and
//   order. Other triggers drop a stale answer as before.
// - Order: an answer changes the host instruction only if its report carried that same instruction (검수 F1), and only
//   by its "order" / "orders" fields (재검수 R2: no order, no change). AIHostOrders holds the instructions.
// - Events: the planner's own events (plan steps, plan end or stop, instruction changes, /ai stop) reach the next report
//   whatever the mode (재검수 R5); other events only while watching (EventKept).
// - Retry: a failed report is sent again only while watching, or for the host speaking up to HostTries (검수 F2).
// - Down: one down is told once, by back_up or by fight_end, whichever comes first (검수 F4).
// - AIPlanQueue: the steps of one answer (합의 3e). The planner sets step 1 as the goal; when a step ends well the next
//   one starts without asking; a failed step holds the plan at it until the answer (AIPlanHold), which the next report shows.
using System;
using System.Collections.Generic;
using System.Text;

public enum StaleAction { Apply, Drop, AskAgain, TalkOnly }
public enum HoldMeaning { Stop, Refuse }   // 재실기 N6: AIPlanRules.Hold

public static class AIPlanRules
{
    public const int HostTries = 3;

    public static bool IsHostTrigger(string t) => t == "host_said" || t == "host_goal";
    public static bool OwnsStep(AIPlanQueue plan, string source) => plan != null && plan.Owns(source);

    // 사용자 플레이 3 A: idleWork — the ① idle work runs (a stopped plan's answer awaited); it now runs with auto off too, so the
    // periodic look keeps asking while it goes on (a keep answer to the stop does not leave it mining unasked)
    // planHeld: a plan held at its blocked step (AIPlanHold) — its report is sent again after a failure and the periodic look asks again
    public static bool Watching(bool auto, bool goalReal, bool planNext, bool heldWatch, bool idleWork = false, bool planHeld = false) => auto || goalReal || planNext || heldWatch || idleWork || planHeld;

    // stale: the goal revision changed, a down came, or the answer is too old while the report was on the way.
    public static StaleAction OnStale(bool stale, string trigger, string decision, bool askedAgainAlready)
    {
        if (!stale) return StaleAction.Apply;
        if (!IsHostTrigger(trigger)) return StaleAction.Drop;
        if (decision == "keep" || decision == "ask") return StaleAction.Apply;
        return askedAgainAlready ? StaleAction.TalkOnly : StaleAction.AskAgain;
    }

    public static bool OrderApplies(int reportOrderSeq, int currentOrderSeq) => currentOrderSeq > 0 && reportOrderSeq == currentOrderSeq;

    // The goal revision changed while the report was on the way. Steps of the plan that was running when it was sent,
    // still running now, are that same plan going on, not a new state (실게임2 N1); any other change (the plan stopped
    // or ended, a host goal, no plan) is.
    public static bool RevStale(int reqRev, int nowRev, string reqPlanSource, string nowPlanSource)
        => reqRev != nowRev && !(reqPlanSource != null && reqPlanSource == nowPlanSource);

    // The plan the answer is checked against now (실게임3 M1): the running plan, or — no plan and no goal now — the plan
    // that ended (all steps done) while the report was on the way. A plan that ended well is that same plan's last
    // state, not a new one; a goal set since (host, another source) is.
    public static string PlanNow(bool planActive, string planSource, string endedSource, bool goalReal)
        => planActive ? planSource : goalReal ? null : endedSource;

    // The plan as the stale-answer rule sees it (the report's plan source and PlanNow's): the running plan's source.
    // heldView: a plan held at its blocked step with no real goal running ("{source}|붙잡힘"); any other goal: no key.
    public static string PlanKey(bool planActive, string planSource, bool heldView = false, string heldSource = null)
        => !planActive ? (heldView && heldSource != null ? heldSource + HeldKeyTail : null) : planSource;
    public const string HeldKeyTail = "|붙잡힘";
    public static bool HeldView(bool held, bool goalReal)
        => held && !goalReal;

    // A plan ended while a report about it was on the way (실게임3 M1): its plan_done / goal_done call is owed instead
    // of sent. After the answer: set / hold replace it (no call); keep / ask / talk-only leave nothing to go on, so the
    // owed call goes once — unless a goal or plan runs by then.
    public static bool OwedCallGoes(string decision, bool talkOnly, bool goalReal, bool planActive)
        => !goalReal && !planActive && (talkOnly || decision == "keep" || decision == "ask");

    // What an answer's order value makes of a host instruction (합의 2). Only the field (재검수 R2): an answer to host_said
    // must carry order; without one (or with an unknown value) nothing changes — not 답함, not 따름 — and the planner logs it.
    public static string OrderState(string order)
    {
        string o = (order ?? "").Trim().ToLowerInvariant();
        if (o == "follow") return "따름";
        if (o == "defer") return "미룸";
        if (o == "drop") return "포기";
        if (o == "done") return "끝남";
        if (o == "answered") return "답함";
        return null;
    }

    // An "orders" entry for an earlier open instruction applies if that instruction existed when the report was sent.
    public static bool EarlierOrderApplies(int id, int reportOrderSeq) => id > 0 && id <= reportOrderSeq;

    // An event reaches the next report while watching, or always when it is the planner's own (재검수 R5).
    public static bool EventKept(bool watching, bool force) => watching || force;

    // Prefix for goal completion condition observations in lower-layer execution text and upper report rendering.
    public const string GoalObservedHead = "목표 조건 관측: ";

    // A plan is left running without its goal (the goal was cleared outside the plan: three failed decisions, the cost
    // cap, no API key — 재검수 작은 지적 3): stop it like a failed step.
    public static bool PlanOrphaned(bool planActive, bool planNext, bool goalReal, string goalSource, string planSource)
        => planActive && !planNext && !(goalReal && goalSource == planSource);

    // An answer's text field: JSON null (read as the string "null") is no text (재검수 작은 지적 5).
    public static string Text(string raw) => raw == "null" ? null : raw;

    // A hold puts the host's instruction off unless the answer says it follows it (the host asked to wait: 실게임2 N2).
    public static bool HoldPutsOff(string order) => (order ?? "").Trim().ToLowerInvariant() != "follow";

    // 재실기 N6 (2026-11-09 t1406.9; user: "상위 llm이 거절해도 기존 하던 목표는 하게 해야지"): one hold value meant two
    // things — "stop what you do and stand" (검수 B1: the host asked to wait, low health, danger) and "I decline this new
    // request" (the model answered the host's smelt request with hold + order defer, and the follow it was doing went too:
    // 131 s with no goal). They are told apart by the answer's fields, not its words:
    //   Refuse — the answer declines (order defer / drop) the host's latest instruction its report carried while that
    //            instruction was still new (받음: not followed or put off yet), and a goal or plan was running before it.
    //            Only the request changes (미룸 / 포기); the goal or plan goes on.
    //   Stop   — every other hold: order follow (the host asked to wait), no order, an instruction the running work
    //            already follows (declining it is putting that work down), or nothing running. The goal / plan is put
    //            down and the member stands, still watched (B1).
    public static HoldMeaning Hold(string order, bool latestApplies, string latestStateBefore, bool workRunning)
    {
        string st = OrderState(order);
        return (st == "미룸" || st == "포기") && latestApplies && latestStateBefore == "받음" && workRunning ? HoldMeaning.Refuse : HoldMeaning.Stop;
    }

    public static bool MayRetry(bool watching, string trigger, int hostTries) => watching || (IsHostTrigger(trigger) && hostTries < HostTries);

    // downsNow: the member's downs so far; downsTold: the downs count when a back_up or fight_end about a down was sent
    public static bool DownTold(int downsNow, int downsTold) => downsNow <= downsTold;

    // 실기 D14 (2026-11-09): the '생각하는 중' status line, once per request after it has waited ThinkingAfter seconds. It was
    // a time window (10 s .. 10.05 s + one frame) that held on several frames with the same time: up to 7 lines a request.
    public const float ThinkingAfter = 10f;
    public static bool ThinkingNotice(float waited, bool toldAlready) => !toldAlready && waited > ThinkingAfter;

    // The goal ends that count as the step done; every other end is not (a plan step that ends so is held: AIStepResult).
    public static bool StepDone(string trigger) => trigger == "goal_done" || trigger == "completed" || trigger == "explore_ended";

    // 재실기 N7 (2026-11-09 t1283.8; user decision 가): a smelt step that ended well took results into the bag that no later
    // step of the plan uses (AISmeltRules.UnusedTaken). The plan does not go on to the next step by itself then: the upper
    // LLM is called once (PauseTrigger) and decides whether to keep, store or give them; keep starts the next step as it
    // was, set replaces the plan. The answer to that report (or its failure, or a dropped answer) ends the wait; so does
    // PauseMaxSeconds without one. Not when the upper LLM cannot be asked now (bridge down, limit, the test hold): the plan
    // goes on as before, so the member never stands waiting for a call that does not go.
    public const string PauseTrigger = "plan_step_unused";
    public const float PauseMaxSeconds = 180f;   // the stale limit of an answer
    public static bool PauseAfterStep(string unusedTaken, bool hasNext, bool upperAskable)
        => !string.IsNullOrEmpty(unusedTaken) && hasNext && upperAskable;
    // The wait ends: the report sent while waiting was answered or failed (answered == pauseReport), or it waited too long.
    public static bool PauseEnds(bool paused, int pauseReport, int answered, float waited)
        => paused && ((pauseReport != 0 && answered == pauseReport) || waited >= PauseMaxSeconds);

    // 실게임4 K1: a step of a set answer that cannot be taken (an unknown item, a recipe of a station not placed) no longer
    // throws the whole answer away. stepErrors[i]: why step i cannot be taken now, or null. The cut is the first such
    // step, or -1 when every step can be taken. The steps before the cut are set; the say and order are applied anyway.
    public static int PlanCut(IList<string> stepErrors)
    {
        if (stepErrors == null) return -1;
        for (int i = 0; i < stepErrors.Count; i++) if (stepErrors[i] != null) return i;
        return -1;
    }

    // True when steps[index] is a take immediately followed by a use of the same non-empty item.
    public static bool IsTakeFollowedBySameItemUse(IList<PlanStep> steps, int index)
    {
        if (steps == null || index < 0 || index + 1 >= steps.Count) return false;
        var cur = steps[index];
        var next = steps[index + 1];
        return cur != null && next != null
            && string.Equals(cur.Do, "take", StringComparison.Ordinal)
            && string.Equals(next.Do, "use", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(cur.Item)
            && string.Equals(cur.Item, next.Item, StringComparison.OrdinalIgnoreCase);
    }

    // No step could be taken (cut 0): ask again at once only when nothing runs (no goal, no plan, no step about to
    // start) and not asked again already since the last answer that was taken — once, so a model that keeps naming
    // the same impossible step does not loop. Otherwise the next report (the 2-minute look, a trigger) carries the why.
    // 실기 D3 (2026-11-09): a refused answer to the host's request (forHost: RefusedForHost) is asked again at once even
    // while a goal runs — a background follow or another plan would otherwise leave the request waiting (48 s in the run)
    // until the next look. The same once-only rule holds, so a model that keeps naming the impossible step does not loop.
    public static bool RefusedAskAgain(int cut, bool goalReal, bool planActive, bool planNext, bool askedAgainAlready, bool forHost = false)
        => cut == 0 && !askedAgainAlready && (forHost || (!goalReal && !planActive && !planNext));

    // The refused answer was for the host's request: its report was the host speaking (host_said, host_goal), or the answer
    // followed a currently open host instruction carried by that report.
    public static bool RefusedForHost(string trigger, string order, IDictionary<int, string> orders, bool hasOpenLatest, bool hasOpenEarlier)
    {
        if (IsHostTrigger(trigger)) return true;
        if (hasOpenLatest && OrderState(order) == "따름") return true;
        if (hasOpenEarlier && orders != null) foreach (var kv in orders) if (OrderState(kv.Value) == "따름") return true;
        return false;
    }

    // Autonomous set-refused answers that immediately queue a `retry` re-ask discard their premature first `say` so the
    // character speaks only the settled action after re-asking. Host replies/order updates, problem reports, and grave-help
    // situations keep immediate speech.
    public static bool DropRefusedRetrySay(bool refusedAll, string trigger, string order, IDictionary<int, string> orders,
        string problem, bool hasHelpGrave, bool helpGraveMarked,
        int cut, bool goalReal, bool planActive, bool planNext, bool askedAgainAlready, bool pendingFree, bool owedPending = false)
    {
        if (!refusedAll || !pendingFree || owedPending) return false;
        if (IsHostTrigger(trigger)) return false;
        if (!string.IsNullOrEmpty(order) || (orders != null && orders.Count > 0)) return false;
        if (!string.IsNullOrWhiteSpace(problem)) return false;
        if (hasHelpGrave || helpGraveMarked) return false;
        return RefusedAskAgain(cut, goalReal, planActive, planNext, askedAgainAlready, forHost: false);
    }

    // 문구 BC L20 (2026-11-25; 검수 사소 5: the order said here, tested in core-tests): the next report's last_answer_rejected as the
    // handling of an answer starts it. The bridge's shape_dropped (what its shape check took out of the answer, one line a part;
    // null or "null": nothing) becomes "브리지가 답의 꼴이 틀린 부분을 뺌: …". Taken (refusedWhy null): that note alone —
    // the answer's own notes (unknown extra items, a step out of reach, a cut plan …) are appended after it. Refused and asked
    // again: the refusal, then the note (joined as AIPlanner.AppendRejected joins: " / "). null when there is neither.
    public const string ShapeDroppedHead = "브리지가 답의 꼴이 틀린 부분을 뺌: ";
    public static string RejectedStart(string refusedWhy, string shapeDroppedRaw)
    {
        string note = string.IsNullOrEmpty(shapeDroppedRaw) || shapeDroppedRaw == "null" ? null : ShapeDroppedHead + shapeDroppedRaw;
        if (string.IsNullOrEmpty(refusedWhy)) return note;
        return note == null ? refusedWhy : refusedWhy + " / " + note;
    }

    // The next report's last_answer_rejected for a cut plan: which steps were not taken and why.
    public static string RefusedNote(IList<PlanStep> steps, int cut, string why, bool sayDropped = false)
    {
        if (steps == null || cut < 0 || cut >= steps.Count) return null;
        var left = new List<string>();
        for (int i = cut; i < steps.Count; i++) left.Add(steps[i].Text);
        string at = $"{cut + 1}단계 '{steps[cut].Text}'";
        string tail = sayDropped ? "즉시 다시 물으므로 직전 say는 채팅에 나가지 않음" : "say와 order는 적용됨";
        return cut == 0
            ? $"계획을 받지 않음(목표는 그대로): {at} — {why}. 받지 않은 단계: {string.Join(", ", left)}. {tail}"
            : $"계획을 {cut}단계까지만 받음: {at}부터 받지 않음 — {why}. 받지 않은 단계: {string.Join(", ", left)}";
    }
}

// Immutable-snapshot queue for one-shot report alerts: Pending waits for the next report, InFlight rides the active report.
// Answered clears InFlight; Lost restores InFlight ahead of Pending with optional key deduplication.
public sealed class AlertEventQueue<T> where T : class
{
    private readonly List<T> _pending = new List<T>();
    private readonly List<T> _inFlight = new List<T>();

    public bool HasPending => _pending.Count > 0;
    public bool HasInFlight => _inFlight.Count > 0;
    public IReadOnlyList<T> Pending => Array.AsReadOnly(_pending.ToArray());
    public IReadOnlyList<T> InFlight => Array.AsReadOnly(_inFlight.ToArray());

    private static string JoinText(List<T> items, Func<T, string> textOf)
    {
        if (items == null || items.Count == 0 || textOf == null) return "";
        string acc = null;
        for (int i = 0; i < items.Count; i++)
        {
            string seg = textOf(items[i]) ?? "";
            if (seg.Length == 0) continue;
            if (string.IsNullOrEmpty(acc)) acc = seg;
            else if (acc.IndexOf(seg, StringComparison.Ordinal) >= 0) continue;
            else if (seg.IndexOf(acc, StringComparison.Ordinal) >= 0) acc = seg;
            else acc = acc + " / " + seg;
        }
        return acc ?? "";
    }

    public void Add(T item, Func<T, string> keyOf = null)
    {
        if (item == null) return;
        if (keyOf != null)
        {
            string key = keyOf(item) ?? "";
            if (key.Length > 0)
            {
                string acc = JoinText(_pending, keyOf);
                if (acc.Length > 0)
                {
                    if (acc.IndexOf(key, StringComparison.Ordinal) >= 0) return;
                    if (key.IndexOf(acc, StringComparison.Ordinal) >= 0)
                    {
                        _pending.Clear();
                        _pending.Add(item);
                        return;
                    }
                }
            }
        }
        _pending.Add(item);
    }

    public void ReplacePending(IEnumerable<T> items)
    {
        _pending.Clear();
        if (items == null) return;
        foreach (var item in items)
            if (item != null) _pending.Add(item);
    }

    public List<T> Take(Func<T, T> clone = null, Func<T, string> keyOf = null)
    {
        Lost(keyOf);
        _inFlight.Clear();
        _inFlight.AddRange(_pending);
        _pending.Clear();
        var res = new List<T>(_inFlight.Count);
        for (int i = 0; i < _inFlight.Count; i++)
            res.Add(clone != null ? clone(_inFlight[i]) : _inFlight[i]);
        return res;
    }

    public void Answered() => _inFlight.Clear();

    public void Lost(Func<T, string> keyOf = null)
    {
        if (_inFlight.Count == 0) return;
        if (keyOf != null)
        {
            string inText = JoinText(_inFlight, keyOf);
            string pendText = JoinText(_pending, keyOf);
            if (pendText.Length == 0)
            {
                _pending.Clear();
                _pending.AddRange(_inFlight);
            }
            else if (inText.Length == 0)
            {
                // Pending already carries all non-empty segments.
            }
            else if (inText.IndexOf(pendText, StringComparison.Ordinal) >= 0)
            {
                _pending.Clear();
                _pending.AddRange(_inFlight);
            }
            else if (pendText.IndexOf(inText, StringComparison.Ordinal) >= 0)
            {
                // Pending already contains the full InFlight display in order.
            }
            else
            {
                var merged = new List<T>(_inFlight.Count + _pending.Count);
                merged.AddRange(_inFlight);
                merged.AddRange(_pending);
                _pending.Clear();
                _pending.AddRange(merged);
            }
        }
        else
        {
            var merged = new List<T>(_inFlight.Count + _pending.Count);
            merged.AddRange(_inFlight);
            merged.AddRange(_pending);
            _pending.Clear();
            _pending.AddRange(merged);
        }
        _inFlight.Clear();
    }

    public void Clear()
    {
        _pending.Clear();
        _inFlight.Clear();
    }
}

public enum ChestPlaceEventKind { Silent = 0, Skipped = 2, PlacingLost = 3 }
public enum ChestPlaceWho { Llm = 0, Host = 1, Test = 2 }

// Immutable structured fact for a chest craft / place passed over: another member is placing a chest at that base.
public sealed class ChestSkipNote : IEventPayload
{
    public static readonly ChestSkipNote Silent = new ChestSkipNote(ChestPlaceEventKind.Silent);

    public ChestPlaceEventKind Kind { get; }
    public ChestPlaceWho Who { get; }
    public ChestStepKind Step { get; }
    public string Item { get; }
    public int RepeatCount { get; }
    public int Placed { get; }              // the goal's chests already down, of Count
    public int Count { get; }
    public bool IsSilent => Kind == ChestPlaceEventKind.Silent;

    public ChestSkipNote(ChestPlaceEventKind kind, ChestPlaceWho who = ChestPlaceWho.Llm, ChestStepKind step = ChestStepKind.Place, string item = "", int repeatCount = 0, int placed = 0, int count = 0)
    {
        Kind = kind;
        Who = who;
        Step = step;
        Item = item ?? "";
        RepeatCount = repeatCount;
        Placed = placed;
        Count = count;
    }

    public ChestSkipNote WithRepeat(int repeatCount) =>
        repeatCount < 2 || repeatCount == RepeatCount ? this : new ChestSkipNote(Kind, Who, Step, Item, repeatCount, Placed, Count);
}

// One piece named by the slot a report showed it in, followed as it changes slots. Shown: that slot, never changed. Slot: where it is now (once Out, the last
// slot it was in). Item "": the slot held nothing. Id 0: not followed (nothing, or only the slot counts).
public sealed class SlotPin
{
    public readonly int Shown, Id, Variation, Aux; public readonly string Item;
    public int Slot { get; private set; }
    public bool Out { get; private set; }   // it left the bag: whatever comes to its slot after that is another piece
    int _turn = -1, _outTurn = -1;
    public SlotPin(int slot, string item, int variation, int id = 0, int aux = 0) { Shown = Slot = slot; Item = item ?? ""; Variation = variation; Id = id; Aux = aux; }
    // Once a turn, however many hold this pin. A piece whose durability alone changed is the same piece
    public void Follow(SlotLook look)
    {
        if (look.Returned != null) { if (!ReferenceEquals(this, look.Returned) && Same(look.Returned)) Back(look.ReturnedTo); return; }
        if (_turn == look.Turn) return;
        _turn = look.Turn;
        if (Out || Id == 0) return;
        if (look.To.TryGetValue(Slot, out int s)) { Slot = s; return; }
        var at = Slot >= 0 && Slot < look.Now.Length ? look.Now[Slot] : default;
        Out = look.To.ContainsValue(Slot) || at.Id != Id || at.Variation != Variation || at.Aux != Aux;
        if (Out) _outTurn = _turn;
    }
    // Two pins of one piece: it left the bag for both from one slot in one turn. A piece that came to that slot later left it in another turn
    public bool Same(SlotPin o) => ReferenceEquals(this, o)
        || o != null && Out && o.Out && _outTurn == o._outTurn && Slot == o.Slot && Id == o.Id && Variation == o.Variation && Aux == o.Aux;
    // the same piece under another slot number
    public SlotPin As(int shown) => new SlotPin(shown, Item, Variation, Id, Aux) { Slot = Slot, Out = Out, _turn = _turn, _outTurn = _outTurn };
    // taken back into the bag from the salvage station
    public void Back(int slot) { Slot = slot; Out = false; }
}

// A maintain (but recover), a use or a drop names bag slots by what its report showed in them. What they held then goes with the step (PlanStep.SlotPins). A maintain
// or a use follows each piece to its slot now and starts only while all of them are in the bag; a drop starts only while the slots it named still hold what they held.
public static class AISlotPins
{
    static bool Salvage(PlanStep st) => st.Do == "maintain" && st.Mode == "salvage";
    static bool Follows(PlanStep st) => st.Do == "use" || st.Do == "maintain" && AIMaintainPlace.Works(st.Mode);
    static bool ByList(PlanStep st) => st.Slots != null && st.Slots.Length > 0;

    public static SlotPin Of(List<SlotPin> pins, int shown)
    {
        if (pins != null) for (int i = 0; i < pins.Count; i++) if (pins[i].Shown == shown) return pins[i];
        return null;
    }
    // the pin of a slot number a step that follows its pieces names (null: none; every other step)
    public static SlotPin Of(PlanStep st, int shown) => st?.SlotPins != null && Follows(st) ? Of(st.SlotPins, shown) : null;

    public static bool AnyOut(PlanStep st)
    {
        if (st?.SlotPins != null && Follows(st)) foreach (var p in st.SlotPins) if (p.Out) return true;
        return false;
    }
    // The pins a salvage step gives its goal (null: another step, its goal is set at the slots now). The goal adds the pieces it takes by a number that had none (Keep), so the step started again
    // means the same pieces.
    public static List<SlotPin> ForGoal(PlanStep st) => !Salvage(st) || st.From != null ? null : st.SlotPins ?? (st.SlotPins = new List<SlotPin>());
    public static void Keep(List<SlotPin> pins, SlotPin pin) { if (pins != null && pin != null && pin.Id != 0 && Of(pins, pin.Shown) == null) pins.Add(pin); }

    // whether the step means the piece in that slot now
    public static bool Names(PlanStep st, int slot)
    {
        if (!ByList(st)) return st.Slot >= 0 && Means(st, st.Slot, slot);
        for (int i = 0; i < st.Slots.Length; i++) if (Means(st, st.Slots[i], slot)) return true;
        return false;
    }
    static bool Means(PlanStep st, int shown, int slot) { var p = Of(st, shown); return p == null ? shown == slot : !p.Out && p.Slot == slot; }

    // the slots of the step's pieces now, in its order; a number with no pin as it is. A piece that left the bag: its last slot (SlotNow), left out (SlotsNow)
    public static int SlotNow(PlanStep st) => Of(st, st.Slot)?.Slot ?? st.Slot;
    // the slot a goal is set at. swap: the two slots the running use holds swapped, back when it ends (AIInventory's use; -1: none) — the piece of a use step
    // in one of them counts as in the other, so the same use taken again goes on with what runs
    public static int GoalSlot(PlanStep st, (int from, int to) swap)
    {
        int slot = SlotNow(st);
        if (st.Do != "use" || Of(st, st.Slot) == null) return slot;
        return slot == swap.to ? swap.from : slot == swap.from ? swap.to : slot;
    }
    public static int[] SlotsNow(PlanStep st)
    {
        if (st.Slots == null) return null;
        var now = new List<int>(st.Slots.Length);
        foreach (int shown in st.Slots) { var p = Of(st, shown); if (p == null) now.Add(shown); else if (!p.Out) now.Add(p.Slot); }
        return now.ToArray();
    }
    // a report's copy of a step: its numbers are the slots now, none for a piece that left the bag
    public static void Draw(PlanStep copy)
    {
        if (copy?.SlotPins == null) return;
        var p = Of(copy, copy.Slot); var slots = SlotsNow(copy);
        if (p != null) copy.Slot = p.Out ? -1 : p.Slot;
        copy.Slots = slots;
    }

    // shown: the report's bag by slot; itemOf: the item a step's word names (null: none). A step of one item and slot is pinned only when the slot held that
    // item: a slot an earlier step fills, or a piece already in the salvage station, is the start check's alone. An upgraded piece comes back from the forge as
    // another variation, in any slot: a later step that names its slot is the start check's too (a salvage and a drop are pinned all the same)
    public static void Pin(List<PlanStep> steps, IReadOnlyDictionary<int, SlotPin> shown, Func<string, string> itemOf)
    {
        if (shown == null) return;
        var upgraded = new HashSet<int>();
        foreach (var st in steps)
        {
            if (st == null || !Follows(st) && st.Do != "drop") continue;
            bool held = Salvage(st) || st.Do == "drop";
            var pins = new List<SlotPin>();
            if (Follows(st) && ByList(st)) { foreach (int slot in st.Slots) if (shown.TryGetValue(slot, out var at) && (Salvage(st) || at.Item != "")) pins.Add(at); }
            else if (st.Slot >= 0 && shown.TryGetValue(st.Slot, out var one) && one.Item != "" && (one.Item == itemOf(st.Item) || !held && AILifeGoalForm.Text(st.Item) == null)) pins.Add(one);
            if (!held) pins.RemoveAll(p => upgraded.Contains(p.Shown));
            st.SlotPins = pins.Count > 0 ? pins : null;
            if (st.Do == "maintain" && st.Mode == "upgrade") upgraded.Add(st.Slot);
        }
    }

    // every pinned piece that is gone and every pinned slot that holds something else now, in words (null: none). now: what a slot holds (null: not read).
    // inStation: the piece was put into the salvage station and waits there; a salvage of one item and slot goes on with it. Of a step of one only another variation
    // of the item counts: whether the item is there was looked at before
    public static string Why(PlanStep st, Func<int, SlotPin> now, Func<SlotPin, bool> inStation = null)
    {
        if (st?.SlotPins == null) return null;
        var parts = new List<string>(); bool follows = Follows(st);
        foreach (var p in st.SlotPins)
        {
            if (follows && p.Out)
            {
                if (!Salvage(st) || ByList(st) || inStation == null || !inStation(p)) parts.Add($"칸 {p.Shown}: {p.Item}이(가) 가방에 없음");
                continue;
            }
            int at = follows ? p.Slot : p.Shown;
            var n = now(at);
            if (n == null || n.Item == p.Item && n.Variation == p.Variation || n.Item != p.Item && !ByList(st)) continue;
            parts.Add($"칸 {at}: 보고 때 {Name(p.Item)}, 지금 {(n.Item == p.Item ? "같은 품목의 다른 단계" : Name(n.Item))}");
        }
        return parts.Count == 0 ? null : string.Join(" · ", parts) + $" — 칸이 바뀌어 {(st.Do == "drop" ? "내려놓지" : st.Do == "use" ? "사용하지" : AIMaintenanceRules.ModeWord(st.Mode) + "하지")} 않음. 지금 가방 칸을 보고 새 계획을 낸다";
    }
    static string Name(string item) => item == "" ? "빈칸" : item;
}

public sealed class PlanStep
{
    public string Do, Item;
    public string Mode, Second;
    public int Count;
    public int MaxCount; // gather only: explicit user ceiling; -1 is absent (Count remains a target)
    public int MaxOrder; // originating HostOrder id of the explicit ceiling; -1 asks for unambiguous resolution
    public int Keep, Slot; // inventory reserve and exact source slot; -1 when unspecified
    public int KeepLock; // the part of Keep that is the item's lock (a code tidy step); not in Text
    public int[] Slots; // maintain repair/salvage: ordered explicit slots list; null when unspecified
    public List<SlotPin> SlotPins; // maintain / use / drop: what the named slots held in the report the answer was made from (null: none), and what a salvage's goal took by a slot empty then; shared with that report and the step's copies. Not in Text
    public bool All; // maintain repair: repair all items under auto-repair durability threshold
    public string GearSet; // equip: the gear set it names (Core/AIGearSetBook.cs); with no item the set itself is worn. null when unspecified
    public bool GearSetInvalid; // true when raw set input was no text or an empty one
    public string From; // maintain salvage: "unused" for main-base [안 씀] chest batch salvage; null when unspecified
    public bool FromInvalid; // true when raw from input failed string type validation
    public bool SlotsInvalid; // true when raw slots input failed shape validation
    public bool AllInvalid; // true when raw all input failed boolean validation
    public bool AllGiven; // true when raw all key was explicitly given as a boolean
    public bool CountGiven; // true when raw count key was explicitly present
    public bool OtherField; // look / sort_chest / pickup: the raw step carried a field these verbs do not take (AIPlanProtocol.WhereOnlyOtherField)
    public string Where;   // 제작대-놓기: goto / place (a place identifier, Core/AIPlaces); null when none
    public string CountIs; // 목표 수 규칙: gather / craft "total" / "more" as the answer gave it; null = the default (AIGoalCount.Resolve)
    // 채집 손 규칙 K1 (handrule-design 제작 쪽 K1, H5): a gather step the craft side puts in (K3) — MaxSeconds: it ends 'done' after
    // that many seconds (-1 none, K4); By: who put it in ("craft-K3"); FromAbove: the upper side decided the trip (Q1 lines
    // 1 · 2 · 4 · C, no Q2). The planner copies them onto the goal (AIPlanner.ApplyStepExtras); defaults: a step as before
    public int MaxSeconds = -1; public string By; public bool FromAbove;
    // Chest craft / place step skip mark: null = not marked; ChestSkipNote.Silent = a place whose chest craft was passed over; else judged fact.
    public ChestSkipNote ChestSkip;
    // 상자분류정리 K5 (design.md 4-3-2 1): an LLM store step into the main base (SortScope Full) marked when the plan comes — the where stays as
    // written (the report, the decision record and PlanResult show it); the step-start gate puts it into role chests. Not in Text
    public bool StoreRoute;
    // True when code filled Where on a step that originated from the upper side or host.
    public bool WhereByCode;
    // Confirmed count carried onto this step across keep-resume, or of a use across SameAim re-receive or front-inserted store steps.
    public int UseDone;
    // A step started again that goes on from what it has done (UseDone): a use, and a salvage of the [안 씀] gear with a count
    public bool CarriesDone => Do == "use" || Do == "maintain" && AIMaintenanceRules.IsUnusedSalvage(Mode, From) && Count > 0;
    // a take step with a count: how many of it the preparation steps code put in front of it bring into the bag (P2 · C5,
    // PlanFillResult.Cover). The step moves only the rest (GoalCount); with none left it is passed over. Not in Text
    public int Covered;
    public bool TakeCovered => Do == "take" && Count > 0 && Covered > 0;
    public int GoalCount => TakeCovered ? System.Math.Max(0, Count - Covered) : Count;
    // a copy a walk uses for a plan step (its rest, a deposit's own part: AIPlanShare.Copy) names the plan step it stands for; Origin:
    // that plan step (the step itself when it is no copy). Not in Text
    public PlanStep Of;
    public PlanStep Origin => Of ?? this;
    public PlanStep(string d, string item, int count, string where = null, int keep = -1, int slot = -1, string mode = null, string second = null, int maxCount = -1, int maxOrder = -1) { Mode = AILifeGoalForm.Text(mode); Second = AILifeGoalForm.Text(second); Do = d; Item = item; Count = count; Where = string.IsNullOrEmpty(where) || where == "null" ? null : where; Keep = keep; Slot = slot; MaxCount = maxCount; MaxOrder = maxOrder; }
    public PlanStep Copy() => CopyOf(this);

    public static PlanStep CopyOf(PlanStep src)
    {
        if (src == null) return null;
        var c = new PlanStep(src.Do, src.Item, src.Count, src.Where, src.Keep, src.Slot, src.Mode, src.Second, src.MaxCount, src.MaxOrder);
        c.Slots = AIMaintenanceScript.CopySlots(src.Slots);
        c.SlotPins = src.SlotPins;
        c.All = src.All;
        c.GearSet = src.GearSet;
        c.GearSetInvalid = src.GearSetInvalid;
        c.From = src.From;
        c.FromInvalid = src.FromInvalid;
        c.SlotsInvalid = src.SlotsInvalid;
        c.AllInvalid = src.AllInvalid;
        c.AllGiven = src.AllGiven;
        c.CountGiven = src.CountGiven;
        c.OtherField = src.OtherField;
        c.CountIs = src.CountIs;
        c.MaxSeconds = src.MaxSeconds;
        c.By = src.By;
        c.FromAbove = src.FromAbove;
        c.ChestSkip = src.ChestSkip;
        c.StoreRoute = src.StoreRoute;
        c.WhereByCode = src.WhereByCode;
        c.Covered = src.Covered;
        c.KeepLock = src.KeepLock;
        c.UseDone = src.UseDone;
        c.Of = CopyOf(src.Of);
        return c;
    }
    public string Text => (string.IsNullOrEmpty(Item) || Item == "null" ? Do : Count > 0 ? $"{Do} {Item} {Count}" : $"{Do} {Item}") + (Where != null ? " " + Where : "") + (Keep >= 0 ? $" keep={Keep}" : "") + (Slot >= 0 ? $" slot={Slot}" : "") + (Slots != null && Slots.Length > 0 ? " slots=" + string.Join(",", Slots) : "") + (All ? " all=true" : "") + (!string.IsNullOrEmpty(From) ? " from=" + From : "") + (Mode != null ? " mode=" + Mode : "") + (Second != null ? " second=" + Second : "") + ((Do == "farm" || Do == "cook" || (Do == "maintain" && Mode == "salvage" && From == "unused")) && Count > 0 && AILifeGoalForm.Text(Item) == null ? $" count={Count}" : "") + (MaxCount >= 0 ? $" max_count={MaxCount}(명시 상한)" : "") + (MaxOrder >= 1 ? $" max_order={MaxOrder}" : "") + (CountIs != null ? " count_is=" + CountIs : "") + (MaxSeconds >= 0 ? $" max_s={MaxSeconds}" : "") + (!string.IsNullOrEmpty(By) ? " by=" + By : "") + (FromAbove ? " 위에서정함" : "") + (string.IsNullOrEmpty(GearSet) ? "" : " set=" + GearSet);
}

// A step named in an event: the plan step as it was then (a PlanStep.CopyOf copy) or the goal's values then (GoalRefFact). Text
// draws the words at render time from those values, so a later change of the plan or the goal does not change the event.
public enum StepRefKind { None, Plan, Goal }
public sealed class StepRefFact
{
    public static readonly StepRefFact None = new StepRefFact(StepRefKind.None, null, null);
    public static readonly IReadOnlyList<StepRefFact> NoneList = System.Array.AsReadOnly(new StepRefFact[0]);
    public StepRefKind Kind { get; }
    private readonly PlanStep _step;
    public GoalRefFact Goal { get; }
    // the plan step's values (a fresh copy each read; null for a goal or none)
    public PlanStep Step => PlanStep.CopyOf(_step);
    private StepRefFact(StepRefKind kind, PlanStep step, GoalRefFact goal) { Kind = kind; _step = step; Goal = goal; }
    public static StepRefFact Of(PlanStep step) => step == null ? None : new StepRefFact(StepRefKind.Plan, PlanStep.CopyOf(step), null);
    public static StepRefFact Of(GoalRefFact goal) => goal == null ? None : new StepRefFact(StepRefKind.Goal, null, goal);
    public string Text => Kind == StepRefKind.Plan ? _step.Text : Kind == StepRefKind.Goal ? Goal.Text : "";
    public bool IsNone => Kind == StepRefKind.None;
    public static IReadOnlyList<StepRefFact> List(IEnumerable<PlanStep> steps)
    {
        var l = new List<StepRefFact>();
        if (steps != null) foreach (var s in steps) l.Add(Of(s));
        return l.Count == 0 ? NoneList : l.AsReadOnly();
    }
    // a list kept by an event: the same entries (each is never changed) in a list of its own; null entries are None
    public static IReadOnlyList<StepRefFact> Copy(IReadOnlyList<StepRefFact> src)
    {
        if (src == null || src.Count == 0) return NoneList;
        var arr = new StepRefFact[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i] ?? None;
        return System.Array.AsReadOnly(arr);
    }
    public static List<string> Texts(IReadOnlyList<StepRefFact> refs)
    {
        var l = new List<string>();
        if (refs != null) for (int i = 0; i < refs.Count; i++) l.Add(refs[i]?.Text ?? "");
        return l;
    }
}

public sealed partial class AIPlanQueue
{
    private readonly List<PlanStep> _steps = new List<PlanStep>();
    public string Source { get; private set; }      // the goal source every step is set with ("llm:<id>#<report>")
    public int Index { get; private set; } = -1;     // the step running now (0-based); -1 none
    public int Count => _steps.Count;
    public bool Active => Source != null;
    public PlanStep Current => Active && Index >= 0 && Index < _steps.Count ? _steps[Index] : null;
    public bool HasNext => Active && Index + 1 < _steps.Count;
    // the plan that stopped last (failed step, hold, a new goal from outside): shown once in the next report
    public string StoppedWhy { get; private set; }
    public List<PlanStep> StoppedRest { get; private set; }
    public PlanStep StoppedAt { get; private set; }
    public string StoppedSource { get; private set; }   // 검수 G5: the source of the plan that stopped last (its goals carried it)
    public List<PlanStep> StoppedDone { get; private set; }   // 사용자 플레이 3 G: the steps of that plan done before it stopped (Produces)
    // 재실기 N7: the plan waits after a finished step (Index still on it) for the upper LLM's answer about what that step
    // took out (AIPlanRules.PauseAfterStep); the words for the report, or null. Set / Stop / Clear / Advance end it.
    public string Paused { get; private set; }
    // 실행층 정비 ① 설계 5-2 (개정 5 G3): the steps code put in (P2 · C5), by reference — Set and Clear empty it, ForgetStopped
    // takes out the stopped plan's; Stop keeps it (the stopped steps are the same objects). 5-6 leaves them out of O.
    public readonly HashSet<PlanStep> ByCode = new HashSet<PlanStep>();
    // 공용생활 큐 커밋 (share-design-craft-review G2): the kind of each step code put in — prep (P2 · C5), deposit, tidy
    // (AIPlanCode below); ByCode stays the set of all of them (plan_dropped, ForgetStopped, the reference checks as before)
    public readonly Dictionary<PlanStep, string> CodeKind = new Dictionary<PlanStep, string>();
    public string KindOf(PlanStep st) => st == null ? null : CodeKind.TryGetValue(st, out var k) ? k : ByCode.Contains(st) ? AIPlanCode.Prep : null;

    public void Set(string source, IList<PlanStep> steps)
    {
        InterleaveReset("set");   // 제작 Celeris K1 (Core/AIPlanInterleave): a step done first is forgotten with the plan
        ByCode.Clear(); CodeKind.Clear();
        _steps.Clear(); _steps.AddRange(steps);
        Source = steps.Count > 0 ? source : null; Index = steps.Count > 0 ? 0 : -1;
        Held = null; RestartStep = null;
        StoppedWhy = null; StoppedRest = null; StoppedAt = null; StoppedSource = null; StoppedDone = null; Paused = null;
    }

    // 재실기 N7: wait after the finished step (only when a next step exists); Resume lets the next step start.
    public void Pause(string why) { if (HasNext) Paused = why; }
    public void Resume() => Paused = null;

    public bool Owns(string goalSource) => Active && goalSource == Source;

    // The next step (Index moves on), or null when the plan is over (then it is cleared).
    public PlanStep Advance()
    {
        if (!HasNext) { Clear(); return null; }
        Paused = null;
        InterleaveAdvance();   // 제작 Celeris K1: the step done first ended well — the take is next
        Index++;
        return _steps[Index];
    }

    // 사용자 플레이 3 G: the steps before the running one (done: a plan goes on only after a step ended well)
    public List<PlanStep> Done()
    {
        var r = new List<PlanStep>();
        for (int i = 0; i < Index && i < _steps.Count; i++) r.Add(_steps[i]);
        return r;
    }

    public List<PlanStep> Rest()
    {
        var r = new List<PlanStep>();
        for (int i = Index + 1; i < _steps.Count; i++) r.Add(_steps[i]);
        return r;
    }

    // The plan stops at the step running now: what is left is kept for the next report.
    public void Stop(string why)
    {
        if (!Active) return;
        InterleaveStop();   // 제작 Celeris K1 (3-6): a step done first goes back to its place first — stopped.at / left read in the upper LLM's order
        StoppedAt = Current; StoppedRest = Rest(); StoppedWhy = why; StoppedSource = Source; StoppedDone = Done();
        _steps.Clear(); Source = null; Index = -1; Paused = null; RestartStep = null;
    }
    // A stop made by an upper-LLM answer (e.g., hold): remembers its report number and head.
    public void Stop(string why, int answerReport, string head)
    {
        Stop(why);
        if (ReferenceEquals(StoppedWhy, why)) _stopAnswer = (answerReport, head, why);
    }
    (int Report, string Head, string Why) _stopAnswer;

    public int StopAnswerReport => !IsHeld && StoppedWhy != null && _stopAnswer.Report > 0 && ReferenceEquals(_stopAnswer.Why, StoppedWhy) ? _stopAnswer.Report : 0;
    public string StopAnswerHead => StopAnswerReport > 0 ? (_stopAnswer.Head ?? "") : "";

    private static string StepKindPure(AIPlanQueue plan, PlanStep st)
    {
        if (plan == null || st == null) return null;
        foreach (var kv in plan.CodeKind)
            if (ReferenceEquals(kv.Key, st)) return kv.Value;
        foreach (var b in plan.ByCode)
            if (ReferenceEquals(b, st)) return AIPlanCode.Prep;
        return null;
    }

    private static string FirstMarkPure(AIPlanQueue plan, PlanStep st)
        => st != null && plan != null && plan.Interleave != null && ReferenceEquals(st, plan.Interleave.Step) ? FirstMark : "";

    public static string RenderFourZoneJson(AIPlanQueue plan, System.Func<string, string> esc, string heldWhy, int myDecisionReport, string planShort, string droppedJson)
    {
        if (plan == null) return null;
        if (plan.IsHeld)
        {
            var sbH = new StringBuilder("{\"stopped\":{");
            sbH.Append($"\"at\":\"{esc(plan.HeldStep?.Text ?? "")}\",\"why\":\"{esc(heldWhy ?? "붙잡힘")}\",\"left\":[");
            if (plan.Held != null && plan.Held.Steps != null)
            {
                bool first = true;
                for (int i = plan.Held.Index + 1; i < plan.Held.Steps.Count; i++)
                {
                    var st = plan.Held.Steps[i];
                    if (st == null) continue;
                    if (!first) sbH.Append(',');
                    first = false;
                    sbH.Append('"').Append(esc(st.Text + AIPlanCode.ReportMark(StepKindPure(plan, st)))).Append('"');
                }
            }
            sbH.Append("]}");
            if (!string.IsNullOrEmpty(planShort)) sbH.Append($",\"short\":\"{esc(planShort)}\"");
            if (!string.IsNullOrEmpty(droppedJson)) sbH.Append($",\"dropped\":{droppedJson}");
            sbH.Append('}');
            return sbH.ToString();
        }
        if (!plan.Active && plan.StoppedWhy == null) return null;
        var sb = new StringBuilder("{");
        if (plan.Active)
        {
            var cur = plan.Current;
            sb.Append($"\"step\":{plan.Index + 1},\"of\":{plan._steps.Count},\"now\":\"{esc((cur?.Text ?? "") + AIPlanCode.ReportMark(StepKindPure(plan, cur)) + FirstMarkPure(plan, cur))}\",\"next\":[");
            bool first = true;
            for (int i = plan.Index + 1; i < plan._steps.Count; i++)
            {
                var st = plan._steps[i];
                if (st == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(esc(st.Text + AIPlanCode.ReportMark(StepKindPure(plan, st)) + FirstMarkPure(plan, st))).Append('"');
            }
            sb.Append(']');
            if (plan.Paused != null) sb.Append($",\"paused\":\"{esc(plan.Paused)}\"");
            if (!string.IsNullOrEmpty(planShort)) sb.Append($",\"short\":\"{esc(planShort)}\"");
            if (!string.IsNullOrEmpty(droppedJson)) sb.Append($",\"dropped\":{droppedJson}");
        }
        if (plan.StoppedWhy != null)
        {
            if (plan.Active) sb.Append(',');
            string whyText = plan.StopAnswerReport > 0 && myDecisionReport > 0 && plan.StopAnswerReport == myDecisionReport
                ? (!string.IsNullOrEmpty(plan.StopAnswerHead) ? plan.StopAnswerHead : plan.StoppedWhy)
                : plan.StoppedWhy;
            sb.Append($"\"stopped\":{{\"at\":\"{esc(plan.StoppedAt?.Text ?? "")}\",\"why\":\"{esc(whyText)}\",\"left\":[");
            if (plan.StoppedRest != null)
            {
                bool first = true;
                for (int i = 0; i < plan.StoppedRest.Count; i++)
                {
                    var st = plan.StoppedRest[i];
                    if (st == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(esc(st.Text + AIPlanCode.ReportMark(StepKindPure(plan, st)))).Append('"');
                }
            }
            sb.Append("]}");
        }
        sb.Append('}');
        return sb.ToString();
    }

    public void Clear() { InterleaveReset("clear"); Held = null; RestartStep = null; _steps.Clear(); ByCode.Clear(); CodeKind.Clear(); Source = null; Index = -1; Paused = null; }

    // 실행층 정비 ① P2 · C5 (설계 5-2, 커밋 5): the code's preparation steps before step index — marked by=code (ByCode). Put in at
    // the running step (index = Index) the first of them is the step now; before it, Index moves on with its step.
    public void InsertBefore(int index, IList<PlanStep> steps) => InsertBefore(index, steps, AIPlanCode.Prep);
    public bool ReplaceTidy(PlanStep original, IList<PlanStep> rows)
    {
        if (!ReferenceEquals(Current, original) || !AIInventoryGoalForm.IsTidy(original) || KindOf(original) != null
            || rows == null || rows.Count == 0) return false;
        _steps.RemoveAt(Index);
        InsertBefore(Index, rows, AIPlanCode.Tidy);
        return true;
    }
    // 공용생활 큐 커밋 (G2): kind prep | deposit | tidy (AIPlanCode); deposit / tidy fail softly (R1)
    public void InsertBefore(int index, IList<PlanStep> steps, string kind)
    {
        if (!Active || steps == null || steps.Count == 0) return;
        index = System.Math.Max(0, System.Math.Min(index, _steps.Count));
        _steps.InsertRange(index, steps);
        foreach (var st in steps) { ByCode.Add(st); CodeKind[st] = string.IsNullOrEmpty(kind) ? AIPlanCode.Prep : kind; }
        if (index < Index) Index += steps.Count;
    }
    // Takes out the code store steps right after the running one that are of its kind, item, bag slot and chest. How many.
    public int DropSameStores()
    {
        var cur = Current; string kind = KindOf(cur);
        if (kind == null || cur.Do != "store") return 0;
        int n = 0;
        while (HasNext)
        {
            var st = _steps[Index + 1];
            if (KindOf(st) != kind || st.Do != cur.Do || st.Item != cur.Item || st.Slot != cur.Slot || st.Where != cur.Where) break;
            _steps.RemoveAt(Index + 1); ByCode.Remove(st); CodeKind.Remove(st);
            n++;
        }
        return n;
    }
    // P2's steps for one step of a Fill (f.Inserts) put in front of that step, and what they bring of a take's count marked on it
    // (PlanFillResult.Cover). false: the step is not in the plan (nothing put in)
    public bool InsertFill(PlanFillResult f, PlanStep before, IList<PlanStep> steps, string kind = AIPlanCode.Prep)
    {
        int at = before == null ? -1 : _steps.IndexOf(before.Origin);
        if (f == null || at < 0 || steps == null || steps.Count == 0) return false;
        InsertBefore(at, steps, kind);
        f.Cover(before);
        return true;
    }
    public List<PlanStep> Steps() => new List<PlanStep>(_steps);
    public int IndexOf(PlanStep st) => _steps.IndexOf(st);

    // 실기 D13: the host repeated an open request; steps bound to its explicit limit (max_order) follow the repeat's id.
    public void RenameOrder(int oldId, int newId)
    {
        foreach (var st in _steps) if (st.MaxOrder == oldId) st.MaxOrder = newId;
        if (StoppedRest != null) foreach (var st in StoppedRest) if (st.MaxOrder == oldId) st.MaxOrder = newId;
        if (StoppedAt != null && StoppedAt.MaxOrder == oldId) StoppedAt.MaxOrder = newId;
        if (Held != null) foreach (var st in Held.Steps) if (st.MaxOrder == oldId) st.MaxOrder = newId;
    }

    public void ForgetStopped()
    {
        if (StoppedAt != null) { ByCode.Remove(StoppedAt); CodeKind.Remove(StoppedAt); }
        if (StoppedRest != null) foreach (var st in StoppedRest) { ByCode.Remove(st); CodeKind.Remove(st); }
        StoppedWhy = null; StoppedRest = null; StoppedAt = null; StoppedSource = null; StoppedDone = null;
    }

    // The report's "plan": the running plan (step k of n, the steps after it) and the one that stopped last, or null. A held plan:
    // its stopped part, why = heldWhy (the planner's words; null: the held result's). lastDecisionReport: the report of the answer last_decision
    // shows (0: none) — a stop that answer made points to it (Stop with an answer).
    public string ReportJson(System.Func<string, string> esc, string heldWhy = null, int lastDecisionReport = 0, string planShort = null)
    {
        if (IsHeld) return HeldReportJson(esc, heldWhy, planShort);
        if (!Active && StoppedWhy == null) return "null";
        var sb = new StringBuilder("{");
        if (Active)
        {
            // 공용생활 큐 커밋 (G2 · N6): a deposit / tidy step code put in is marked "(코드: 맡기기|정리)"; prep and the answer's own as before
            sb.Append($"\"step\":{Index + 1},\"of\":{_steps.Count},\"now\":\"{esc((Current?.Text ?? "") + AIPlanCode.ReportMark(KindOf(Current)) + FirstMarkOf(Current))}\",\"next\":[");
            var rest = Rest();
            for (int i = 0; i < rest.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(esc(rest[i].Text + AIPlanCode.ReportMark(KindOf(rest[i])) + FirstMarkOf(rest[i]))).Append('"'); }
            sb.Append(']');
            if (Paused != null) sb.Append($",\"paused\":\"{esc(Paused)}\"");   // 재실기 N7: step 'now' is finished; 'next' waits for this answer
            if (!string.IsNullOrEmpty(planShort)) sb.Append($",\"short\":\"{esc(planShort)}\"");
        }
        if (StoppedWhy != null)
        {
            if (Active) sb.Append(',');
            string whyText = StopAnswerReport > 0 && lastDecisionReport > 0 && StopAnswerReport == lastDecisionReport
                ? (!string.IsNullOrEmpty(StopAnswerHead) ? StopAnswerHead : StoppedWhy)
                : StoppedWhy;
            sb.Append($"\"stopped\":{{\"at\":\"{esc(StoppedAt?.Text ?? "")}\",\"why\":\"{esc(whyText)}\",\"left\":[");
            for (int i = 0; i < StoppedRest.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(esc(StoppedRest[i].Text + AIPlanCode.ReportMark(KindOf(StoppedRest[i])))).Append('"'); }
            sb.Append("]}");
        }
        sb.Append('}');
        return sb.ToString();
    }
}

// Code-generated plan step kinds and their report labels.
public static class AIPlanCode
{
    public const string Prep = "prep", Deposit = "deposit", Tidy = "tidy";
    public const string Route = "route";   // 상자분류정리 K5 (4-3-2 2): a store step put into role chests (code, never soft: it ends as the step it came from)
    public const string Pickup = "pickup";   // 공용 용광로 순서 6-3: a chest take of my share another moved out of a station for me (code, soft: passed over when it cannot go)
    public static bool Soft(string kind) => kind == Deposit || kind == Tidy || kind == Pickup;
    public static string Label(string kind) => kind == Deposit ? "맡기기" : kind == Tidy ? "정리" : kind == Pickup ? "상자에서 내 몫" : "준비";
    public static string ReportMark(string kind) => Soft(kind) ? $" (코드: {Label(kind)})" : kind == Route ? " (코드: 용도 상자로 나눔)" : "";
    // "station:Furnace@2,1" / "chest:-2,1" / "tile:3,4" / "3,4": the tile it names
    public static bool TileOf(string where, out int x, out int y)
    {
        x = y = 0;
        if (string.IsNullOrEmpty(where)) return false;
        int at = where.LastIndexOf('@'); int c = where.LastIndexOf(':');
        string t = at >= 0 ? where.Substring(at + 1) : c >= 0 ? where.Substring(c + 1) : where;
        var p = t.Split(',');
        return p.Length == 2 && int.TryParse(p[0].Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out x)
            && int.TryParse(p[1].Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out y);
    }
}
