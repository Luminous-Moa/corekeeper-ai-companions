// AIDoorPass — going through an own closed door as one action: open (E, the interact-with-object press) -> walk
// through -> close (user decision 2026-11-05). Unity-free so the steps are checked offline (core-tests EdgeTests).
// Game facts (6-문-여닫기.md): the door state is ObjectDataCD.variation (0/2 closed, 1/3 open); the press is the
// ClientInput bit InteractWithObject_Pressed (0x20), kept for one whole ServerTick (every frame of that tick, cleared on
// the next, so it is neither lost nor read twice); the game picks the door only when the player is within its
// interaction radius (default 0.7) and looks at it (targetingDirection within ~70 degrees); a press from less than
// about half a tile off the centre is not taken (재실측 N-a: the press window, below). The door is not opened by
// walking into it. A closed door blocks the game's path search; an open one lets enemies through, so it is closed
// again from the far side. No reaction branches: the steps run in order; a failed step ends the action with its fact.
// Door kinds: Manual (open/close by pressing) and Auto (an electrical door opens by itself: walk through only) — only
// the place for Auto is here (단계 2 decision), its timing is not measured.
using System;
using System.Collections.Generic;

public enum DoorKind { Manual, Auto, KeyLocked }

public enum DoorPhase { Approach, Open, Pass, Close, Done, Failed }

public enum DoorFailKind
{
    None,
    UnpoweredAuto,
    KeyLocked,
    UnopenedAfterPress,
    ApproachStalled,
    OpenWindowStalled,
    PassStalled,
    DoorGone,
    HardTimeout
}

public sealed class DoorPassState : SettleState
{
    public DoorPhase phase = DoorPhase.Approach;
    public int presses;          // presses made in the current Open / Close step
    public float stepAt = -1f;   // when the current step began
    public float pressAt = -1f;  // when the last press was asked
    public int pressReq;         // id of the last press asked (the body sends it for one server tick)
    public string fail = "";
    public string failShape = "";
    public string facts = "";
    public string factsShape = "";
    public DoorPhase? reportedPhase;  // the runtime relayed an execution observation for this phase
    // 2026-11-06 재실측 N-a: the press is made only from the press window, with the body standing still there (its
    // velocity, standing still and the correction pulses: SettleState, one place with the placing's stand, 합치기 전 수정 1)
    public float startAt = -1f;                       // 검수 S3: when the whole door step began (PassTimeout)
    public float pressDist = -1f;                     // distance from the door centre at the last press
    // 실측결함수정3 N3: what the step did, in order (phase changes, presses, correction pulses with the body's distance),
    // for the log of a slow or failed step (the clearing / mining walks took 4.2-4.3 s or failed where a walk took 1.5 s)
    public string trace = "";
    public override void Note(float now, string what) { if (trace.Length < 700) trace += $"{(startAt >= 0f ? now - startAt : 0f):F2}s {what}; "; }
    // C2 (합치기 전 수정): a press the body dropped unsent (its wait ran out) — said on the step's fail
    public string dropped = "";
    public string droppedShape = "";
    // 이동탐험 커밋 5 호스트 문: KeepOpen — a door that is found open is left open after passing (someone else's door: closed only when
    // it was shut); LeftOpen — it was (default false: every door as before)
    public bool KeepOpen, LeftOpen;
    // Combat guard breach options (default false — ordinary walks unchanged).
    public bool SkipClose;
    public bool FailOnUnopened;
    // Progress-based safety net and electrical/auto trigger state (pure values for Unity-free testing).
    public DoorFailKind failKind;
    public bool SafetyNet;
    public bool AutoPowered;
    public bool AutoActivating;
    public bool HasAutoTrigger;
    public float TriggerX, TriggerY;
    public float TriggerRadius;
    public float progressAt = -1f;
    public float bestDist = float.MaxValue;
    public float maxAlong = float.NegativeInfinity;
    public float autoWaitAt = -1f;
    public int lastPressCount;
}

// What the body should do this frame.
public struct DoorStepOut
{
    public float mx, my;   // move direction (0,0 = stand)
    public float fx, fy;   // face direction
    public bool press;     // ask a new press (pressReq was raised)
    public string observation;  // execution facts for the model, with the current phase and input preserved
    public int nudge;      // 검수 M1: the move is a correction: the body moves it one server tick (AISettle.NudgeOut, TickNudge)
}

public static class AIDoorPass
{
    // 2026-11-06 재실측 N-a (17-재실측 4절): a press from less than about half a tile off the door centre is not taken by
    // the game — open or close (failures at 0.35, 0.49, 0.50; successes from 0.54 (open) and 0.69 (close)). The body
    // slides on after the walk input stops (the tail stopped its input at 0.92 and stood at 0.50, t=2420), so the old
    // "press as soon as it is close enough" pressed from inside the door tile. Now the press is made only when the body
    // stands still in the press window on its side: PressMin..PressMax from the door centre (the lower end from the
    // failures, the upper end the default interaction radius 0.7, 6-문-여닫기 4.2), within SideMax of the passage axis
    // (looking at the centre is then well within the ~70 degrees). Too close: it steps back first; too far: it steps in.
    // After a press the door's variation tells whether it worked.
    public const float PressMin = 0.55f, PressMax = 0.70f, PressAim = 0.63f, SideMax = 0.30f;
    // After two corrections that jumped over the window (검수 S1: the body ended on the other side of the spot than the
    // correction before it — a step from standing moving the body more than the window is wide; a step that fell short
    // does not count) the far end is widened to this. Records: a press at 0.85 was taken while walking in from 1.10
    // (t=597.5); presses from a standing body at 0.72, 0.75, 0.77, 0.79, 0.81 were all taken (20-실측: 0.79 outside five
    // times on the first press); 0.81-0.85 standing is not recorded. None from 0.50 or closer was taken; the near end is
    // never widened.
    // 25-문단계멈춰서기: a correction that carries the body out past NearSpot (walked back) counts as a jump over too
    // (AISettle.Hold), and the corrections are aimed at a step that ends in the window (AISettle.Aim: the window is
    // narrower than a step along the axis, so off the axis), so the narrow window is usually reached before any widening.
    // 검수 L3: off the axis the distance alone let the along-axis part fall to 0.46; the presses not taken (0.35, 0.49,
    // 0.50) were all on the axis, so whether it is the distance or the along part is not known: both are kept, the along
    // part above AlongMin (the widened window too).
    public const float PressMaxWide = 0.85f;
    public const float AlongMin = 0.50f;
    public static bool Wide(DoorPassState s) => s.overs >= 2;
    public const float BrakeT = AISettle.BrakeT, SettleT = AISettle.SettleT, SettleMove = AISettle.SettleMove;   // (AISettle)
    public const float NearSpot = AISettle.NearSpot, PulseMin = AISettle.PulseMin, PulseMax = AISettle.PulseMax;
    public const float NearDoor = PressAim; // (old name) the press spot's distance from the door centre
    public const float PastDoor = PressMin; // past the door: the body is out of the door tile (pressed against a shut door it stood 0.35 off the centre)
    public const float WaitOpen = 1.0f;     // after a press, wait this long for the state to change, then press again
    public const int MaxPresses = 2;        // report after this many unanswered presses
    public const float StepTimeout = 6f;    // report a slow step without ending it
    // The walk stands still on purpose during interaction. Report the elapsed time for the model to reconsider.
    public const float PassTimeout = 12f;
    // Safety-net timing thresholds used when DoorPassState.SafetyNet is enabled.
    public const float AutoOpenWait = 2.5f;
    public const float ApproachStallSeconds = 3.0f;
    public const float OpenWindowStallSeconds = 4.0f;
    public const float PassStallSeconds = 3.0f;
    public const float CloseWindowStallSeconds = 4.0f;
    public const float PassHardTimeout = 18f;
    public const float ApproachProgressDelta = 0.25f;
    public const float PassProgressDelta = 0.15f;

    // in the press window on the side the axis (ax, ay) points to; along / side measured along that axis from the centre
    public static bool InPressWindow(float along, float side, bool wide = false)
    {
        float d = (float)Math.Sqrt(along * along + side * side);
        return along > AlongMin && Math.Abs(side) < SideMax && d >= PressMin && d <= (wide ? PressMaxWide : PressMax);
    }

    // dir = unit vector from the near side through the door (the passage axis); door = door centre; me = AI position.
    // open = the door's variation is an open one; pressDone = the body finished sending the last asked press.
    public static DoorStepOut Step(DoorPassState s, DoorKind kind, float doorX, float doorY, float dirX, float dirY,
        float meX, float meY, bool open, bool pressDone, float now)
    {
        var o = new DoorStepOut();
        if (s.stepAt < 0f) s.stepAt = now;
        if (s.startAt < 0f) s.startAt = now;
        if (s.progressAt < 0f) s.progressAt = now;
        AISettle.Track(s, meX, meY, now);
        // signed distance of the AI along the passage axis, from the door centre (negative = near side)
        float along = (meX - doorX) * dirX + (meY - doorY) * dirY;
        float side = (meX - doorX) * -dirY + (meY - doorY) * dirX;
        if (s.SafetyNet && s.phase != DoorPhase.Done && s.phase != DoorPhase.Failed && now - s.startAt >= PassHardTimeout)
        {
            if (s.phase == DoorPhase.Close)
            {
                s.LeftOpen = true;
                s.facts += "문 닫기 제한 시간 초과로 열린 채 진행";
                s.factsShape += "문 닫기 제한 시간 초과로 열린 채 진행";
                Next(s, DoorPhase.Done, now);
                return o;
            }
            return Fail(s, DoorFailKind.HardTimeout, "문 지나가기 제한 시간 초과", "문 지나가기 제한 시간 초과");
        }
        if (s.phase != DoorPhase.Done && s.phase != DoorPhase.Failed && now - s.startAt > PassTimeout)
            o.observation = $"문 지나기 전체 {PassTimeout:F0}초 넘음({PhaseName(s.phase)} 단계, {(open ? "문 열림" : "문 닫힘")}{WhereNote(s, s.phase == DoorPhase.Close ? along : -along, s.phase == DoorPhase.Close ? side : -side)})";
        switch (s.phase)
        {
            case DoorPhase.Approach:
                if (kind == DoorKind.KeyLocked)
                {
                    if (open) { s.facts += "문이 이미 열려 있음; "; s.factsShape += "문이 이미 열려 있음; "; if (s.KeepOpen) s.LeftOpen = true; Next(s, DoorPhase.Pass, now); goto case DoorPhase.Pass; }
                    return Fail(s, DoorFailKind.KeyLocked, "잠긴 문이라 열 수 없음", "잠긴 문이라 열 수 없음");
                }
                if (kind == DoorKind.Auto)
                {
                    if (!s.SafetyNet || open) { Next(s, DoorPhase.Pass, now); goto case DoorPhase.Pass; }
                    if (s.AutoPowered || s.AutoActivating) { Next(s, DoorPhase.Pass, now); s.autoWaitAt = now; goto case DoorPhase.Pass; }
                    if (s.HasAutoTrigger)
                    {
                        float td = Dist(meX, meY, s.TriggerX, s.TriggerY);
                        float reachR = Math.Max(0.25f, s.TriggerRadius - 0.15f);
                        if (td <= reachR)
                        {
                            if (s.autoWaitAt < 0f) s.autoWaitAt = now;
                            if (now - s.autoWaitAt >= AutoOpenWait)
                                return Fail(s, DoorFailKind.UnpoweredAuto, "근접 감지기에 섰으나 전기 문이 열리지 않음", "근접 감지기에 섰으나 전기 문이 열리지 않음");
                            Face(ref o, meX, meY, doorX, doorY, dirX, dirY);
                            return o;
                        }
                        if (s.bestDist == float.MaxValue) { s.bestDist = td; s.progressAt = now; }
                        else if (td <= s.bestDist - ApproachProgressDelta) { s.bestDist = td; s.progressAt = now; }
                        else if (now - s.progressAt >= ApproachStallSeconds)
                            return Fail(s, DoorFailKind.ApproachStalled, "근접 감지기까지 다가가지 못함", "근접 감지기까지 다가가지 못함");
                        Go(s, ref o, meX, meY, s.TriggerX, s.TriggerY);
                        Face(ref o, meX, meY, doorX, doorY, dirX, dirY);
                        return o;
                    }
                    return Fail(s, DoorFailKind.UnpoweredAuto, "전원이 꺼진 전기 문이라 열 수 없음", "전원이 꺼진 전기 문이라 열 수 없음");
                }
                if (open) { s.facts += "문이 이미 열려 있음; "; s.factsShape += "문이 이미 열려 있음; "; if (s.KeepOpen) s.LeftOpen = true; Next(s, DoorPhase.Pass, now); goto case DoorPhase.Pass; }
                {
                    float sx = doorX - dirX * PressAim, sy = doorY - dirY * PressAim;
                    float dSpot = Dist(meX, meY, sx, sy);
                    if (InPressWindow(-along, -side) || dSpot <= NearSpot + 0.15f) { Next(s, DoorPhase.Open, now); goto case DoorPhase.Open; }
                    if (s.SafetyNet)
                    {
                        if (s.bestDist == float.MaxValue) { s.bestDist = dSpot; s.progressAt = now; }
                        else if (dSpot <= s.bestDist - ApproachProgressDelta) { s.bestDist = dSpot; s.progressAt = now; }
                        else if (now - s.progressAt >= ApproachStallSeconds)
                            return Fail(s, DoorFailKind.ApproachStalled, "문 앞까지 다가가지 못함", "문 앞까지 다가가지 못함");
                    }
                    if (now - s.stepAt > StepTimeout) o.observation = "문 앞까지 6초 동안 가지 못함";
                    Go(s, ref o, meX, meY, sx, sy);   // to the press spot on the near side (braking for the slide)
                    Face(ref o, meX, meY, doorX, doorY, dirX, dirY);
                    return o;
                }
            case DoorPhase.Open:
                Face(ref o, meX, meY, doorX, doorY, dirX, dirY);   // look at the door
                if (kind == DoorKind.KeyLocked && !open) return Fail(s, DoorFailKind.KeyLocked, "잠긴 문이라 열 수 없음", "잠긴 문이라 열 수 없음");
                if (open) { s.facts += $"열림(누름 {s.presses}번{PressNote(s)}); "; s.factsShape += $"열림(누름 #번{PressNoteShape(s)}); "; Next(s, DoorPhase.Pass, now); goto case DoorPhase.Pass; }
                if (now - s.stepAt > StepTimeout) o.observation = $"문 열기 {StepTimeout:F0}초 넘음(누름 {s.presses}번{(pressDone ? "" : ", 마지막 누름이 아직 안 보내짐")}{WhereNote(s, -along, -side)})";
                if (s.SafetyNet && s.presses != s.lastPressCount) { s.lastPressCount = s.presses; s.progressAt = now; s.bestDist = float.MaxValue; }
                if (Pressing(s, pressDone, now)) return o;   // a press in flight or just made: stand still and watch the door
                if (s.presses >= MaxPresses)
                {
                    o.observation = $"{MaxPresses}번 눌러도 문이 열리지 않음(누른 자리 문 중심에서 {s.pressDist:F2}칸)";
                    if ((s.FailOnUnopened || s.SafetyNet) && kind == DoorKind.Manual)
                        return Fail(s, DoorFailKind.UnopenedAfterPress, "수동문 2회 누름 후에도 열리지 않음", "수동문 #회 누름 후에도 열리지 않음");
                }
                if (s.SafetyNet && !InPressWindow(-along, -side, Wide(s)))
                {
                    float dSpot = Dist(meX, meY, doorX - dirX * PressAim, doorY - dirY * PressAim);
                    if (s.bestDist == float.MaxValue) { s.bestDist = dSpot; s.progressAt = now; }
                    else if (dSpot <= s.bestDist - 0.20f) { s.bestDist = dSpot; s.progressAt = now; }
                    if (now - s.progressAt >= OpenWindowStallSeconds)
                        return Fail(s, DoorFailKind.OpenWindowStalled, "문 열기 자리 진입 정체", "문 열기 자리 진입 정체");
                }
                if (!Hold(s, ref o, doorX, doorY, -dirX, -dirY, meX, meY, now)) return o;   // into the press window first (too close: back off)
                Press(s, ref o, pressDone, now, -along, -side);
                return o;
            case DoorPhase.Pass:
                if (along >= PastDoor && Math.Abs(side) < 0.45f)
                {
                    if (kind == DoorKind.Auto) { s.facts += "자동문: 지나감; "; s.factsShape += "자동문: 지나감; "; Next(s, DoorPhase.Done, now); return o; }
                    if (kind == DoorKind.KeyLocked) { s.facts += "잠금문: 지나감; "; s.factsShape += "잠금문: 지나감; "; Next(s, DoorPhase.Done, now); return o; }
                    if (s.LeftOpen) { s.facts += "열려 있던 남의 문이라 그대로 둠; "; s.factsShape += "열려 있던 남의 문이라 그대로 둠; "; Next(s, DoorPhase.Done, now); return o; }
                    if (s.SkipClose) { s.facts += "닫기 생략(기지 밖 전투 진입); "; s.factsShape += "닫기 생략(기지 밖 전투 진입); "; Next(s, DoorPhase.Done, now); return o; }
                    Next(s, DoorPhase.Close, now); goto case DoorPhase.Close;
                }
                if (!open)
                {
                    if (kind == DoorKind.Manual && along < 0f) return Fail(s, DoorFailKind.UnopenedAfterPress, "지나가기 전에 문이 닫힘");
                    if (kind == DoorKind.KeyLocked && along < 0f) return Fail(s, DoorFailKind.KeyLocked, "지나가기 전에 잠긴 문이 닫힘");
                    if (kind == DoorKind.Auto && s.SafetyNet)
                    {
                        if (!s.AutoPowered && !s.AutoActivating && !s.HasAutoTrigger)
                        {
                            if (along < 0f) return Fail(s, DoorFailKind.UnpoweredAuto, "전원이 꺼진 전기 문이라 열리지 않음", "전원이 꺼진 전기 문이라 열리지 않음");
                        }
                        else
                        {
                            if (s.autoWaitAt < 0f) s.autoWaitAt = now;
                            if (now - s.autoWaitAt >= AutoOpenWait)
                                return Fail(s, DoorFailKind.UnpoweredAuto, "전기 문이 열리길 기다렸으나 열리지 않음", "전기 문이 열리길 기다렸으나 열리지 않음");
                            if (along < 0f)
                            {
                                if (s.HasAutoTrigger && Dist(meX, meY, s.TriggerX, s.TriggerY) > Math.Max(0.25f, s.TriggerRadius - 0.15f))
                                    Go(s, ref o, meX, meY, s.TriggerX, s.TriggerY);
                                Face(ref o, meX, meY, doorX, doorY, dirX, dirY);
                                return o;
                            }
                        }
                    }
                }
                else
                {
                    s.autoWaitAt = -1f;
                    if (s.SafetyNet)
                    {
                        if (float.IsNegativeInfinity(s.maxAlong)) { s.maxAlong = along; s.progressAt = now; }
                        else if (along >= s.maxAlong + PassProgressDelta) { s.maxAlong = along; s.progressAt = now; }
                        else if (now - s.progressAt >= PassStallSeconds)
                            return Fail(s, DoorFailKind.PassStalled, "열린 문을 지나가지 못함(전진 없음)", "열린 문을 지나가지 못함(전진 없음)");
                    }
                }
                if (now - s.stepAt > StepTimeout) o.observation = "6초 동안 문을 지나가지 못함";
                // through to the press spot on the far side; the input stops when the slide carries the body there
                Go(s, ref o, meX, meY, doorX + dirX * PressAim, doorY + dirY * PressAim);
                return o;
            case DoorPhase.Close:
                Face(ref o, meX, meY, doorX, doorY, -dirX, -dirY);   // look back at the door
                if (!open) { s.facts += $"닫힘(누름 {s.presses}번{PressNote(s)})"; s.factsShape += $"닫힘(누름 #번{PressNoteShape(s)})"; Next(s, DoorPhase.Done, now); return o; }
                if (now - s.stepAt > StepTimeout) o.observation = $"문 닫기 {StepTimeout:F0}초 넘음(누름 {s.presses}번{WhereNote(s, along, side)})";
                if (s.SafetyNet && s.presses != s.lastPressCount) { s.lastPressCount = s.presses; s.progressAt = now; s.bestDist = float.MaxValue; }
                if (Pressing(s, pressDone, now)) return o;
                if (s.presses >= MaxPresses)
                {
                    o.observation = $"지나간 뒤 {MaxPresses}번 눌러도 문이 닫히지 않음(열린 채; 누른 자리 문 중심에서 {s.pressDist:F2}칸)";
                    if (s.SafetyNet)
                    {
                        s.LeftOpen = true;
                        s.facts += "지나간 뒤 2번 눌러도 닫히지 않아 열린 채 진행";
                        s.factsShape += "지나간 뒤 #번 눌러도 닫히지 않아 열린 채 진행";
                        Next(s, DoorPhase.Done, now);
                        return o;
                    }
                }
                if (s.SafetyNet && !InPressWindow(along, side, Wide(s)))
                {
                    float dSpot = Dist(meX, meY, doorX + dirX * PressAim, doorY + dirY * PressAim);
                    if (s.bestDist == float.MaxValue) { s.bestDist = dSpot; s.progressAt = now; }
                    else if (dSpot <= s.bestDist - 0.20f) { s.bestDist = dSpot; s.progressAt = now; }
                    if (now - s.progressAt >= CloseWindowStallSeconds)
                    {
                        s.LeftOpen = true;
                        s.facts += "닫기 자리 진입 정체로 열린 채 진행";
                        s.factsShape += "닫기 자리 진입 정체로 열린 채 진행";
                        Next(s, DoorPhase.Done, now);
                        return o;
                    }
                }
                // press only from the press window just past the door (out of the door tile, within the interaction radius)
                if (!Hold(s, ref o, doorX, doorY, dirX, dirY, meX, meY, now)) return o;
                Press(s, ref o, pressDone, now, along, side);
                return o;
            default:
                return o;
        }
    }

    // `dt` seconds of a step that has not pressed yet went to something else (a dodge): its clocks do not count them, and how near the body came and
    // its corrections are looked at anew from where that left it.
    public static void Waited(DoorPassState s, float dt)
    {
        if (s.startAt < 0f) return;
        s.startAt += dt; s.stepAt += dt; s.progressAt += dt; s.bestDist = float.MaxValue;
        if (s.autoWaitAt >= 0f) s.autoWaitAt += dt;
        s.ResetPulses();
    }

    // where the body was when a step timed out (for the fact)
    private static string WhereNote(DoorPassState s, float along, float side)
    {
        float d = (float)Math.Sqrt(along * along + side * side);
        string at = InPressWindow(along, side, Wide(s)) ? "누를 자리에 섬" : along <= 0f || d < PressMin ? "누를 자리보다 문에 가까움(문 칸 안이거나 밀림)" : "누를 자리에 못 섬(무언가 막음)";
        return $", 문 중심에서 {d:F2}칸 — {at}";
    }
    private static string PressNote(DoorPassState s) => s.pressDist >= 0f ? $", 문 중심에서 {s.pressDist:F2}칸" : "";
    private static string PressNoteShape(DoorPassState s) => s.pressDist >= 0f ? ", 문 중심에서 #칸" : "";

    // a press in flight, or made less than WaitOpen ago: the body stands and the door is watched
    // (실측결함수정3 N5: a press still waiting to be sent — the body holds it while the player's state takes no interact
    // press, e.g. Release after a swing — moves the wait's start along: the door gets WaitOpen after the press went out)
    private static bool Pressing(DoorPassState s, bool pressDone, float now)
    {
        if (s.pressReq != 0 && !pressDone) { s.pressAt = now; return true; }
        return s.presses > 0 && now - s.pressAt < WaitOpen;
    }

    // 합치기 전 수정 C2: the body dropped this step's last press unsent (PressQueue.Drop; why = its sentence, "" none):
    // it does not count as a press (the step may press again within its own time limits) and the fail says so
    public static void PressDropped(DoorPassState s, string why, float now, string whyShape = null)
    {
        if (string.IsNullOrEmpty(why) || s.dropped == why) return;
        s.dropped = why;
        s.droppedShape = whyShape ?? why;
        if (s.presses > 0) s.presses--;
        s.pressAt = now - WaitOpen;
        s.Note(now, "press dropped");
    }

    // ask a press when none is in flight and the last one had time to act; true when one was asked now
    private static bool Press(DoorPassState s, ref DoorStepOut o, bool pressDone, float now, float along, float side)
    {
        bool idle = s.pressReq == 0 || pressDone;
        if (!idle) return false;
        if (s.presses > 0 && now - s.pressAt < WaitOpen) return false;
        s.presses++; s.pressReq++; s.pressAt = now;
        s.pressDist = (float)Math.Sqrt(along * along + side * side);
        s.Note(now, $"press {s.presses} @{s.pressDist:F2}");
        o.press = true;
        return true;
    }

    // Into the press window on the side (ax, ay) points to and standing still there: true when a press may be made
    // (AISettle.Hold: the spot PressAim off the door centre on that side; the window as a place, so a correction can be
    // aimed at a step that ends in it — the window is narrower than a step along the axis, 25-문단계멈춰서기).
    private static bool Hold(DoorPassState s, ref DoorStepOut o, float doorX, float doorY, float ax, float ay, float meX, float meY, float now)
    {
        Func<float, float, bool> win = (x, y) => InPressWindow((x - doorX) * ax + (y - doorY) * ay, (x - doorX) * -ay + (y - doorY) * ax, Wide(s));
        bool held = AISettle.Hold(s, ref o.mx, ref o.my, win, doorX + ax * PressAim, doorY + ay * PressAim, ax, ay, doorX, doorY, meX, meY, now);
        o.nudge = AISettle.NudgeOut(s, now);   // 검수 M1: a correction moves one server tick
        return held;
    }

    // walk towards (tx, ty), braking for the slide (AISettle.Go)
    private static void Go(DoorPassState s, ref DoorStepOut o, float meX, float meY, float tx, float ty) => AISettle.Go(s, ref o.mx, ref o.my, meX, meY, tx, ty);

    private static void Face(ref DoorStepOut o, float meX, float meY, float doorX, float doorY, float fbX, float fbY)
    {
        float dx = doorX - meX, dy = doorY - meY, l = (float)Math.Sqrt(dx * dx + dy * dy);
        if (l > 0.05f) { o.fx = dx / l; o.fy = dy / l; } else { o.fx = fbX; o.fy = fbY; }
    }

    private static float Dist(float ax, float ay, float bx, float by) => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    private static void Next(DoorPassState s, DoorPhase p, float now)
    {
        s.Note(now, PhaseName(p));
        s.phase = p; s.stepAt = now; s.presses = 0; s.pressAt = -1f; s.pressDist = -1f;
        s.progressAt = now; s.bestDist = float.MaxValue; s.maxAlong = float.NegativeInfinity; s.autoWaitAt = -1f; s.lastPressCount = 0;
        s.ResetPulses();
    }
    private static string PhaseName(DoorPhase p) => p == DoorPhase.Approach ? "문 앞으로 가기" : p == DoorPhase.Open ? "열기" : p == DoorPhase.Pass ? "지나가기" : p == DoorPhase.Close ? "닫기" : p.ToString();

    // 호스트문채집 검수 1 H1: someone else's door (KeepOpen: a host door, a team door) this step opened is owed a close — asked after
    // Step on the same frame (its first frame sets LeftOpen for a door found open: asked before it, a door open from the start was
    // owed and its 'left open' said at the skill's end). Not a door found open (LeftOpen), not an auto door (it shuts by itself),
    // not an own door (KeepOpen false: owed by AIEdge.TrackDoor), not while it is shut. openNow = the variation Step was given
    public static bool OwesClose(DoorPassState s, DoorKind kind, bool openNow)
        => s != null && !s.SkipClose && s.KeepOpen && !s.LeftOpen && kind == DoorKind.Manual && openNow;

    // 검수 S3: the door may be open because of this step (a press made, passing, closing): the walk does not end
    // "arrived" in the middle of it (open -> through -> close is one bundle)
    public static bool HoldsDoor(DoorPassState s)
        => s != null && (s.phase == DoorPhase.Pass || s.phase == DoorPhase.Close || s.phase == DoorPhase.Open && s.presses > 0);

    // 검수 F7: the fact of a door step that is running, for the "continue" option and the running action — what a new
    // choice costs ("" when there is no step)
    // waitsSwing (재검수 R2a): the running action is one whose swing waits for the close (attack, clearing)
    public static string StepNote(DoorPassState s, int doorX, int doorY, bool open, bool waitsSwing = false)
    {
        if (s == null || s.phase == DoorPhase.Done || s.phase == DoorPhase.Failed) return "";
        string wait = waitsSwing ? " " + NoSwingNote : "";
        if (!open) return $" 지금 문 ({doorX},{doorY}) 지나기 단계({PhaseName(s.phase)}, 문은 아직 닫힘: 열기 → 지나가기 → 닫기).{wait}";
        string rest = s.phase == DoorPhase.Close ? "닫기" : "지나가기 → 닫기";
        return $" 지금 문 ({doorX},{doorY}) 지나기 단계(문 열림, 남은 단계 {rest}): 다른 행동을 고르면 문이 열린 채 남음(열린 문은 적도 지나감).{wait}";
    }

    // Clearing a pickup waits until the door has closed.
    public static readonly string NoSwingNote = $"문을 연 뒤 닫기 전에는 치지 않음(닫기를 먼저 마치고 침; 보통 1초 안팎, 막히면 문 지나기 전체 최대 {PassTimeout:F0}초).";

    public const float BodyBlock = 0.6f;

    // Returns the walk's direction when non-zero, else the straight direct step toward the target when directOk allows it.
    // While a door step runs, AIWalkStep returns the door step's BodyInput directly without invoking SkillMove.
    public static (float x, float y) SkillMove(float navX, float navY, Func<bool> directOk, float faceX, float faceY)
    {
        if (navX * navX + navY * navY > 1e-4f) return (navX, navY);
        return directOk != null && directOk() ? (faceX, faceY) : (0f, 0f);
    }
    public static (float x, float y) BodyMove(bool doorStep, float doorX, float doorY, float skillX, float skillY)
        => doorStep ? (doorX, doorY) : (skillX, skillY);
    private static DoorStepOut Fail(DoorPassState s, string why, string whyShape = null)
        => Fail(s, DoorFailKind.None, why, whyShape);
    private static DoorStepOut Fail(DoorPassState s, DoorFailKind kind, string why, string whyShape = null)
    {
        s.phase = DoorPhase.Failed;
        s.failKind = kind;
        s.fail = why + (s.dropped != "" ? $" — {s.dropped}" : "");
        s.failShape = (whyShape ?? why) + (s.dropped != "" ? $" — {(string.IsNullOrEmpty(s.droppedShape) ? s.dropped : s.droppedShape)}" : "");
        s.trace += "failed";
        return new DoorStepOut();
    }

    // open/closed from the door's variation (manual doors: 1/3 open, 0/2 closed)
    public static bool IsOpen(int variation) => variation == 1 || variation == 3;
    // open/closed unified across door kinds (manual uses variation; electrical/key-locked uses ECS stateOpen)
    public static bool IsOpen(DoorKind kind, int variation, bool stateOpen) => kind == DoorKind.Manual ? IsOpen(variation) : stateOpen;
    // Key-locked doors that replace themselves with another prefab on unlock are closed while this entity exists.
    public static bool IsContainingObjectDoorOpen(int variation, int variationToChangeTo, bool reinstantiatesToNewObject)
        => !reinstantiatesToNewObject && variation == variationToChangeTo;
    // Trigger-reach walkability: in view uses live walkability excluding live blocking objects; outside view uses only observed walkability.
    public static bool CanWalkTriggerReachTile(bool inView, bool liveWalkable, bool liveBlockedByObject, bool observedWalkable)
        => inView ? (liveWalkable && !liveBlockedByObject) : observedWalkable;
    // Formats factual circuit clues for an electrical door within observed view bounds.
    public static string FormatAutoCircuitNote(
        bool isPowered, bool isIndestructible,
        bool hasReachTrig, int trigX, int trigY,
        bool hasUnreachTrig, int unreachX, int unreachY, bool unreachUncertain,
        bool hasSwitch, int switchX, int switchY, bool switchOff,
        bool hasSource, int sourceX, int sourceY,
        bool circuitStoppedAtViewEdge)
    {
        var parts = new List<string>(5);
        parts.Add(isPowered ? "전원 켜짐" : "전원 꺼짐");
        if (hasReachTrig)
            parts.Add($"근접 감지기 ({trigX},{trigY})");
        else if (hasUnreachTrig)
            parts.Add(unreachUncertain
                ? $"근접 감지기 ({unreachX},{unreachY}) 접근 불가(막힘 또는 미관측)"
                : $"근접 감지기 ({unreachX},{unreachY}) 현재 쪽에서 도달 불가");
        if (hasSwitch)
        {
            parts.Add($"연결된 스위치 ({switchX},{switchY}) {(switchOff ? "꺼짐" : "켜짐")}");
            if (!isPowered && !switchOff && !hasSource && circuitStoppedAtViewEdge)
                parts.Add("회로 탐색이 시야 경계에서 중단됨");
        }
        else if (!isPowered)
        {
            if (hasSource) parts.Add($"전원 ({sourceX},{sourceY})");
            else if (circuitStoppedAtViewEdge) parts.Add("시야 안에서 확인된 전원 없음(회로 탐색이 시야 경계에서 중단됨)");
            else parts.Add("연결된 전원 없음");
        }
        if (isIndestructible) parts.Add("보호 구역");
        return string.Join(", ", parts);
    }
    // the passage axis of a door: manual variation 0/1 horizontal (passage N-S), 2/3 vertical (passage E-W);
    // electrical door variation 0 horizontal (passage N-S), 1 vertical (passage E-W)
    public static bool PassageEastWest(int variation) => variation == 2 || variation == 3;
    public static bool PassageEastWest(DoorKind kind, int variation) => kind == DoorKind.Auto ? variation == 1 : PassageEastWest(variation);

    // What a walk (AIWalkStep) does when path search finds no path. The own door comes
    // first: the short tile-A* hop treats every door tile as blocked, so with the target 1-3 tiles past an own door
    // ("go out of the door and hit", "back into the base" from just outside) it found no way and the walk failed before
    // the door branch was reached. One door per walk (N1): past a door, no second door branch.
    // Recheck R3: a known open way (tiles seen, doors in view counted as blocked) comes before the own door — the door
    // was a detour when a gap being filled or a broken part still led there. The same order picks the next try when one
    // try's tile A* finds no way (the caller marks it tried: shortHopTried, or the door as used: ownDoorToward false),
    // so a failed A* to the door still tries the short hop, and a failed known-way hop still tries the door.
    public enum NoPathStep { OwnDoor, ShortHop, PadHop, FailAfterDoor, Fail }
    // 호스트 문 모든 걸음 검수 1 중2 (a host base has doors in a row: the yard gate, then the house door): one walk passes up to
    // MaxDoorsPerWalk doors — the walk hands NoPathNext / WayDoorWanted passedDoor = !MoreDoors(passed) (the cap reached), each
    // door passed is used and adds DoorStepBudget seconds to the whole walk
    public const int MaxDoorsPerWalk = 3;
    public const float DoorStepBudget = 20f;
    public static bool MoreDoors(int passed) => passed < MaxDoorsPerWalk;
    // A re-targeted walk (AIWalkStep.Retarget) keeps the doors used / passed
    // and its tries only while a door step runs or a door is being walked to; otherwise the new target is a fresh way (the host
    // went out and back through the same gate: the gate is passable again)
    public static bool RetargetKeepsDoors(bool inDoorStep, bool doorsPassable) => inDoorStep || doorsPassable;
    // 검수 1 하1: a door that bears on a walk (the not-passable line): no detour over DoorLineDetour tiles past the straight way
    public const float DoorLineDetour = 12f;
    public static bool DoorOnTheWay(float meToDoor, float doorToTarget, float meToTarget) => meToDoor + doorToTarget <= meToTarget + DoorLineDetour;
    // Live-run fix 4 (14-단계3-측정 사실 4): doorAhead = the walk got stuck on the game's path with the own door it leads
    // to just ahead (the game gave a partial way and the AI stood pushing at the shut door): the door comes first. The
    // stuck walk takes this same order (it used to switch to the tile A* with no tries left and fail "no way").
    public static NoPathStep NoPathNext(bool ownDoorToward, bool doorsPassable, bool passedDoor, bool shortHopTried, bool shortNear, bool knownWay, bool padHopDone, bool onPadWithExit, bool doorAhead = false)
    {
        if (doorAhead && ownDoorToward && !doorsPassable && !passedDoor) return NoPathStep.OwnDoor;
        if (!shortHopTried && knownWay) return NoPathStep.ShortHop;
        if (ownDoorToward && !doorsPassable && !passedDoor) return NoPathStep.OwnDoor;
        if (!shortHopTried && shortNear) return NoPathStep.ShortHop;
        if (!padHopDone && onPadWithExit) return NoPathStep.PadHop;
        return passedDoor ? NoPathStep.FailAfterDoor : NoPathStep.Fail;
    }

    // 이동 문 고침 M1 (2026-11-16, m1-investigation.md): the planner (AITunnel) passes every door PassDoorTile accepts at any
    // distance, the walk's retry only a door AIPlaces.NearDoor accepts (12 tiles of the AI, a detour of at most the straight way
    // + 12) — a door 13-14 tiles off on the planned way was never tried and the walk failed "길 없음". After NoPathNext says Fail
    // (the NearDoor guess found none, nothing else is left) the walk runs ONE more tile search to the target with those doors
    // counted as passable (WalkTile with doors, KnownPath openToo) and hands the first closed one on that way to the door step,
    // as the near own door is. Once per walk; never when a door is already being walked to or was passed
    public static bool WayDoorWanted(NoPathStep next, bool doorsPassable, bool passedDoor, bool tried)
        => next == NoPathStep.Fail && !doorsPassable && !passedDoor && !tried;
    // a tile the walk's tile search may step on (AIWalkStep's `allowed`): known walkable, or — with doors passable — a door it may
    // pass that the stored map does not hold walkable (not its own: an own door is written walkable, K6); a tile known at the
    // start when the search walks known tiles only; not an object's footprint now unless it is the target or a door it may pass
    public static bool WalkTile(bool knownWalkable, bool passDoor, bool ownDoor, bool doors, bool knownOk, bool isTarget, bool objBlocked)
        => (knownWalkable || doors && passDoor && !ownDoor) && knownOk && (isTarget || doors && passDoor || !objBlocked);
    // the cells of the stored map held blocked that the search may walk (AITravelRules.KnownPath openToo): a door it may pass, not its own
    public static bool DoorOpenToo(bool doors, bool passDoor, bool ownDoor) => doors && passDoor && !ownDoor;
    // 이동 문 고침 review-1 R2 · R3: the way door search's bounds and its doors. It runs only when a closed door it may pass is there
    // now (WaySearchWanted); its doors are a set taken once (DoorsNow: the doors present now — a door object at the tile — within
    // WayDoorRange of the AI that PassDoorTile accepts; a door only remembered, gone since, is none)
    public const int WayDoorRange = 80;
    public static HashSet<(int x, int y)> DoorsNow(IEnumerable<(int x, int y)> present, Func<(int x, int y), bool> pass)
    {
        var s = new HashSet<(int x, int y)>();
        if (present != null) foreach (var t in present) if (pass(t)) s.Add(t);
        return s;
    }
    public static bool WaySearchWanted(IEnumerable<(int x, int y)> doorsNow, Func<(int x, int y), bool> blocked, ICollection<(int x, int y)> used)
    {
        if (doorsNow == null) return false;
        foreach (var d in doorsNow) if (blocked(d) && (used == null || !used.Contains(d))) return true;
        return false;
    }
    // review-1 R3: the walk went to a door (_segGoal with doors passable, no door step running) and stands by its tile, but no door is
    // there now (removed, broken): that door is marked used and the walk takes its next try — not stuck → plan → the same way again
    public const float DoorBeside = 1.6f;   // AIWalkStep.TryStartDoorStep's reach to a door of the path
    public static bool StaleSegDoor(bool doorsPassable, bool hasSegGoal, bool inDoorStep, float dist, bool doorThere)
        => doorsPassable && hasSegGoal && !inDoorStep && dist <= DoorBeside && !doorThere;
    // the first door on the way that the walk may pass and that blocks now (closed: an object's footprint, or held blocked in the
    // stored map), not one this walk already used
    public static bool WayDoor(IList<(int x, int y)> way, Func<(int x, int y), bool> passDoor, Func<(int x, int y), bool> blocked, ICollection<(int x, int y)> used, out (int x, int y) door)
    {
        door = default;
        if (way == null) return false;
        foreach (var t in way)
            if (passDoor(t) && blocked(t) && (used == null || !used.Contains(t))) { door = t; return true; }
        return false;
    }

    // 이동 문 고침 M1b (2026-11-16, R1-3b): the in-view reach (AIBrain.ReachableInView) lets no door through, so a target behind a
    // closed door the walk may pass was never offered. This flood is the same (4-neighbour from the AI's tile, tiles in view and
    // walkable, not an object's footprint, at most `guard` dequeues) except that a door the walk may pass (door: in view, a
    // walkable tile, PassDoorTile) is entered and passed. Read only where a caller asks it (the root choices); the shared reach is as it was
    public static HashSet<(int x, int y)> ReachThroughDoors((int x, int y) me, Func<(int x, int y), bool> open, Func<(int x, int y), bool> door, int guard = 3000)
        => AIWayRules.Reach(me, (x, y) => open((x, y)) || door((x, y)) ? WayReachStep.Pass : WayReachStep.Block, guard).Reached;
    // reached, or a tile next to one reached (StandReachable's form)
    public static bool ReachedOrBeside(ISet<(int x, int y)> reach, int x, int y)
        => reach != null && (reach.Contains((x, y)) || reach.Contains((x + 1, y)) || reach.Contains((x - 1, y)) || reach.Contains((x, y + 1)) || reach.Contains((x, y - 1)));
}
