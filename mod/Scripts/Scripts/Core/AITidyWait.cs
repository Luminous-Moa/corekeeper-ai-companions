// AITidyWait — 안 쓰는 물건 정리 X2 (design.md 2-9 ⑥, 재검수 R3-H · R3-2 · R4-1 ~ R4-3 · R5-1): the 정리 전용 대기 — in the main base,
// with no plan, no goal and no idle work, after a hold (Stop) or a keep / ask answer that did not come from the host's words, only the bag
// tidy runs (no deposit, give, chest sort, ore, wait walk: those would be a change nobody asked for). Its state is apart from the idle
// work (AIPlanner.Idle.Active keeps its meaning) and exists only while chest sorting is active. And the rules of when it opens and closes, when
// the host's stop (HostHeld) is set and released, and when the end report of a plan carries tidy_ask ('(가) 참'). Unity-free (core-tests
// BAGTIDY). The game side: AIPlanner (open, close, HostHeld), AIBrain.CraftScript.cs (TidyWaitInCharge, its pick and apply).
using System;
using System.Collections.Generic;

public sealed class TidyWaitState
{
    public const float OpenSeconds = 600f;   // 2-9: closed after 10 minutes [추정 값]
    public bool Active;
    public string Why = "", Opened = "";     // Opened: hold | keep | ask
    public float StartedAt = -1f;
    public int Downs;                        // AIVitals.Downs at the open (a down closes it, 재검수 R4-3)
    public bool Running;                     // a tidy errand in flight
    public readonly SortedSet<string> Failed = new SortedSet<string>(StringComparer.Ordinal);   // items whose store failed in this wait
    public readonly Dictionary<string, int> WalkRetries = new Dictionary<string, int>(StringComparer.Ordinal);
    public void Open(string opened, string why, float now, int downs)
    {
        Active = true; Opened = opened ?? ""; Why = why ?? ""; StartedAt = now; Downs = downs; Running = false; Failed.Clear(); WalkRetries.Clear();
    }
    // closes it; false when it was not open
    public bool Close(string why)
    {
        if (!Active) return false;
        Active = false; Why = why ?? ""; Running = false; Failed.Clear(); WalkRetries.Clear();
        return true;
    }
}

public static class AITidyWaitRules
{
    // 2-9 여는 때 1~5: in the main base, no fight; no plan, no goal, no idle work; not an answer to the host's words; a hold that
    // stops (Stop: not Refuse — what ran goes on then) or a keep / ask with no plan; something to put; the host's stop not open
    public static bool OpenNow(bool inMainBase, bool fight, bool planActive, bool goalReal, bool idleActive, bool hostTrigger, string decision, bool holdStop, bool hostHoldOpen, bool hasPut)
    {
        if (!inMainBase || fight || planActive || goalReal || idleActive || hostTrigger || hostHoldOpen || !hasPut) return false;
        return decision == "hold" ? holdStop : decision == "keep" || decision == "ask";
    }
    // 2-9 닫는 때 (null: stays open): nothing to put; a plan, a goal or the idle work came; out of the main base; a fight; the host's stop;
    // a down since it opened; open 10 minutes. (/ai stop, a reset and a host hold answer close it where they happen.)
    public static string CloseWhy(TidyWaitState st, float now, bool hasPut, bool planActive, bool goalReal, bool idleActive, bool inMainBase, bool fight, bool hostHoldOpen, int downs)
    {
        if (st == null || !st.Active) return null;
        if (hostHoldOpen) return "호스트가 멈춤";
        if (planActive || goalReal) return "계획·목표가 생김";
        if (idleActive) return "대기 작업이 열림";
        if (downs > st.Downs) return "쓰러짐";
        if (!inMainBase) return "본 기지를 벗어남";
        if (fight) return "싸움";
        if (now - st.StartedAt >= TidyWaitState.OpenSeconds) return "10분 지남";
        if (!hasPut && !st.Running) return "넣을 것 없음";
        return null;
    }

    // ---- HostHeld (2-9, 개정 3.4: 이대로 구현)
    // set 1: a hold that stops, answering the host's words (host_said / host_goal), whatever its order (follow, none, defer, answered)
    public static bool HeldByHold(bool hostTrigger, bool holdStop) => hostTrigger && holdStop;
    // set 2: a keep / ask answering the host's words while nothing runs (no plan, no goal, no idle work) — it stands where it is
    public static bool HeldByKeep(bool hostTrigger, bool planActive, bool goalReal, bool idleActive) => hostTrigger && !planActive && !goalReal && !idleActive;
    // the six places a movement really starts release it (set taken, /ai goal, a real goal, the idle work, /ai stop, a reset) — nothing else
    public static readonly string[] ReleasedBy = { "set", "host_goal", "goal", "idle", "stop", "reset" };

    // 고침 1 (검수 상-1, HEAD 'the AI the user told to stop does not move'): what an applied hold / keep / ask answer does to the host's stop and
    // ⑥, in this order — SetHeld (set 1 · 2); then, the host's stop set while ⑥ is open: StopBody when a store walk runs, before Close; else a
    // host hold closes ⑥ (Refuse: what ran goes on); an open ⑥ stays for other answers; TryOpen when none of that (OpenNow then decides)
    public sealed class AfterAnswer { public bool SetHeld, StopBody, TryOpen; public string Close; }
    public static AfterAnswer After(string decision, bool host, bool holdStop, bool planActive, bool goalReal, bool idleActive, TidyWaitState st)
    {
        var a = new AfterAnswer();
        bool hold = decision == "hold", keepAsk = decision == "keep" || decision == "ask";
        a.SetHeld = hold && HeldByHold(host, holdStop) || keepAsk && HeldByKeep(host, planActive, goalReal, idleActive);
        bool open = st != null && st.Active;
        if (a.SetHeld) { if (open) { a.StopBody = st.Running; a.Close = "호스트가 멈춤"; } return a; }
        if (hold && host) { if (open) a.Close = "호스트가 시킨 hold"; return a; }
        a.TryOpen = !open;
        return a;
    }

    // 2-5 · 2-9: no tidy starts while a report is on the way or a trigger waits (the answer would read a bag that changed under it)
    public static bool Busy(bool reportOnWay, bool triggerWaiting) => reportOnWay || triggerWaiting;

    // 2-9 계기 (가) (검수 M1, 재검수 R3-1): the plan's end in the main base where T1's condition held (whether or not something was put),
    // and the plan was the LLM's own (not the host's) — the plan_done / goal_done end report carries tidy_ask
    public static bool EndAsk(bool t1, bool hostPlan) => t1 && !hostPlan;
}
