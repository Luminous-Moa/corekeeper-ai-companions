// AIGoals — the goal a character works on and its life: set (host /ai goal, upper LLM), clear, the done
// observations and the goal command. Observed completion does not end a selected action; the AI chooses completion.
// AIBrain keeps forwarders with the old names (AIBrain.Goal, SetGoal, ClearGoal, HandleGoalCommand, TryItemPublic), so
// The brain owns preparation, pending choices and defensive responses.
// CheckAfterBuild receives the completed build facts.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIGoals
{
    internal static Func<bool> BoatTransitionActive;
    internal static Func<World, Entity, string, EventRecord> BoatBlockEvent;
    internal static Action ClearBoatBlock;
    internal static Func<World, Entity, bool> RidingBoat;
    internal static Func<AITileReader, int2, bool> WaterStand;
    // "/ai goal 없음" words (also used by the chat command to stop every member, 검수 F3)
    public static bool IsNoGoalWord(string w) { w = (w ?? "").ToLowerInvariant(); return w == "없음" || w == "none" || w == "off" || w == "해제"; }

    // ---- per-character state (multi-AI): AIAgent.Cur's Slots[15]
    private sealed class State
    {
        public AIGoal Goal = new AIGoal();
        public int GoalRevision;
        public float _lastGoalCheck;
        public string Completion = "", Blocked = "";
        public long CompletionTimelineSeq, BlockedTimelineSeq;
        public long CompletionUnix, BlockedUnix;
        public GoalCompletionFact CompletionFact = GoalCompletionFact.Empty;
        public GoalBlockedFact BlockedFact = GoalBlockedFact.Empty;
        // 목표 수 규칙 4-2: the latest ended gather / craft steps (facts for the report's recent_ended; never carried into a new step)
        public List<AIGoalCount.EndedRow> Ended = new List<AIGoalCount.EndedRow>();
        public (string Source, string Outcome, string Cls, string Why, EndBy By, StepResult Result, int GoalRev) LastCleared;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Goals);
    private static State S => StateOf(AIAgent.Cur);

    public static AIGoal Goal { get => S.Goal; set => S.Goal = value; }
    // Changes only when the goal is set or cleared (see AIBrain.GoalRevision).
    public static int GoalRevision => S.GoalRevision;
    public static string Observation => AIReportObs.JoinGoalSources4(PeekObs());

    // Reads goal observation facts without creating or mutating per-character state.
    internal static GoalObsFact PeekObs()
    {
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.Goals < cur.Slots.Length ? cur.Slots[AISlot.Goals] as State : null;
        if (s == null) return GoalObsFact.Empty;
        var comp = s.CompletionFact ?? GoalCompletionFact.Empty;
        var blocked = s.BlockedFact ?? GoalBlockedFact.Empty;
        bool suppressGotoNoChoice = s.Goal != null && s.Goal.kind == GoalKind.Goto && AIBrain.PeekMoveScriptProgressing();
        var noChoice = blocked.IsEmpty && !suppressGotoNoChoice && s.Goal != null && (s.Goal.kind == GoalKind.Place || s.Goal.kind == GoalKind.Goto || s.Goal.kind == GoalKind.Pickup)
            ? AIPlaceGoal.PeekNoChoice(s.Goal.kind)
            : PlaceNoChoiceFact.Empty;
        return new GoalObsFact(comp, blocked, noChoice, s.CompletionTimelineSeq, s.BlockedTimelineSeq, s.CompletionUnix, s.BlockedUnix, blockedGoalRev: s.GoalRevision);
    }

    internal static AIGoal PeekGoal(AIAgent agent)
    {
        var s = agent != null && agent.Slots != null && AISlot.Goals < agent.Slots.Length ? agent.Slots[AISlot.Goals] as State : null;
        return s?.Goal;
    }

    internal static int PeekGoalRevision(AIAgent agent)
    {
        var s = agent != null && agent.Slots != null && AISlot.Goals < agent.Slots.Length ? agent.Slots[AISlot.Goals] as State : null;
        return s != null ? s.GoalRevision : 0;
    }

    internal static int PeekGoalRevision() => PeekGoalRevision(AIAgent.Cur);

    internal static bool PeekHasRealGoal()
    {
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.Goals < cur.Slots.Length ? cur.Slots[AISlot.Goals] as State : null;
        return s != null && s.Goal != null && s.Goal.IsReal;
    }
    public static bool CompletionObserved => !string.IsNullOrEmpty(S.Completion);
    private static float _lastGoalCheck { get => S._lastGoalCheck; set => S._lastGoalCheck = value; }

    // ---- the brain state a goal change touches (same names as in AIBrain, so the moved code reads as before)
    private static int Revision { get => AIBrain.Revision; set => AIBrain.Revision = value; }
    private static bool Verbose { get => AIBrain.Verbose; set => AIBrain.Verbose = value; }
    private static bool _sd { get => AIBrain._sd; set => AIBrain._sd = value; }
    private static bool _needCall { get => AIBrain._needCall; set => AIBrain._needCall = value; }
    private static string _needReason { get => AIBrain._needReason; set => AIBrain._needReason = value; }
    private static int _hpAtLastCall { get => AIBrain._hpAtLastCall; set => AIBrain._hpAtLastCall = value; }
    private static void SetBlockNote(string note) => AIBrain.SetBlockNote(note);
    private static string StatusText(World server, Entity player) => AIBrain.StatusText(server, player);
    private static string Trim(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";
    private static string PickerWords(GoalKind k)
    {
        if (k == GoalKind.Gather) return "채집 스크립트로";
        if (CraftStepRules.It.Owns(k)) return "제작 규칙으로";
        if (MoveStepRules.It.Owns(k)) return "이동 규칙으로";
        if (FarmStepRules.It.Owns(k)) return "농사 규칙으로";
        if (MaintenanceStepRules.It.Owns(k)) return "정비 규칙으로";
        return "실행 스크립트로";
    }

    // e.Why is the sentence logs and experience records keep; e.Outcome and e.Cls carry the result as explicit values.
    // By: who ended it; Result: its end as the report's last end (AIPlanner.NoteCleared; null for a result's end)
    public static (string Source, string Outcome, string Cls, string Why, EndBy By, StepResult Result, int GoalRev) LastCleared { get => S.LastCleared; set => S.LastCleared = value; }

    public static void ClearGoal(GoalEnd e)
    {
        string why = e.Why;
        AIBrain.CancelPendingChoices("goal cleared");
        AIBrain.StepScriptDropPicks("goal cleared");
        if (Goal.kind == GoalKind.None) { _sd = false; return; }
        string clearedSource = Goal.source;
        AIPlayerSpikeMod.Log($"GOAL cleared ({why}): was '{Goal.Text}' rev={Revision}");
        bool real = Goal.IsReal;
        int goalRev = S.GoalRevision;
        long endSeq = 0;
        long timelineSeq = 0;
        if (real)
        {
            if (e.Result != null)
            {
                endSeq = e.Result.EndSeq;
                timelineSeq = e.Result.TimelineSeq;
            }
            else
            {
                endSeq = e.EndSeq > 0 ? e.EndSeq : AITimelineSeq.Next();
                timelineSeq = e.TimelineSeq > 0 ? e.TimelineSeq : endSeq;
            }
            e.EndSeq = endSeq;
            e.TimelineSeq = timelineSeq;
        }
        if (real) LastCleared = (Goal.source, e.Outcome, e.Cls, e.Why, e.By, e.Result == null ? AIPlanner.NoteCleared(Goal, e.Outcome, e.By, e.Said ?? e.Why, Time.realtimeSinceStartup, ordersBefore: e.Orders, byAnswer: e.ByAnswer, goalRev: goalRev, endSeq: endSeq, timelineSeq: timelineSeq, causeSeq: e.CauseSeq) : null, goalRev);
        if (real) AIExperience.GoalEnding(Goal, e);   // experience memory: this goal run ends (AIExperience.cs)
        if (real && Goal.kind == GoalKind.Hunt) AIBossHunt.NoteGoalEnded(Goal, e.Outcome, e.Why, goalRev);
        if (real) AIFirstRepair.GoalEnding(Goal, e);   // 수리대 챙기기 (검수 중-A): a place SalvageAndRepairStation that ended blocked / exhausted counts — nothing with firstrepair.off
        // 목표 수 규칙 N1: every end but an overwrite is recorded here, once, with its outcome as it is (EndGoal comes here first)
        if (real && AIGoalCountSources.Current(out var cw, out var cp)) RecordEnded(cw, cp, Goal, e.Outcome, null, Time.realtimeSinceStartup, endSeq, timelineSeq);
        else if (real) RecordEnded(null, Entity.Null, Goal, e.Outcome, null, Time.realtimeSinceStartup, endSeq, timelineSeq);
        Goal = new AIGoal();
        AIBrain.DestApproachClear();
        AIBrain.CraftScriptOnGoalCleared();
        AIBrain.FarmScriptOnGoalEnded(Time.realtimeSinceStartup);
        AIBrain.MaintenanceScriptOnGoalEnded(Time.realtimeSinceStartup);
        AIPlanner.OnGoalClearedRetreat(clearedSource);
        AIPlanner.OnGoalClearedPrecisionTactic(clearedSource);
        S.Completion = S.Blocked = "";
        S.CompletionTimelineSeq = 0; S.BlockedTimelineSeq = 0;
        S.CompletionUnix = 0; S.BlockedUnix = 0;
        S.CompletionFact = GoalCompletionFact.Empty; S.BlockedFact = GoalBlockedFact.Empty;
        // free time is not a goal anyone set: ending it does not make an upper-LLM answer on the way stale
        Revision++; if (real) S.GoalRevision++;
        AIMoveTacticClient.AbortForCurrent();
        AIBrain.OnGoalObservationChanged();
        AILife.OnGoalChanged();
    }

    // ------------------------------------------------------------------ goal command

    public static void HandleGoalCommand(World server, Entity player, string[] parts)
    {
        float now = Time.realtimeSinceStartup;
        if (parts.Length < 3)
        {
            AIPlayerSpikeMod.Reply(StatusText(server, player));
            return;
        }
        string a = parts[2].ToLowerInvariant();
        if (AIGoals.IsNoGoalWord(a))
        {
            bool hadGoal = Goal.IsReal;
            long stopCauseSeq = AITimelineSeq.Next();
            ClearGoal(new GoalEnd("/ai goal 없음", "cancelled") { By = EndBy.Host, CauseSeq = stopCauseSeq });
            AIPlanner.Disable("/ai goal 없음", server, player, stopCauseSeq, hadCancelledGoal: hadGoal);
            AIBody.Stop(server, player, now, "목표 해제", true);
            AIBrain.DropOwedCall("/ai goal 없음");   // 3차 실기 #417
            AIPlayerSpikeMod.Reply("AI 목표 해제: 제자리에 섭니다.");
            return;
        }
        if (a == "자세히" || a == "verbose")
        {
            Verbose = !Verbose;
            AIPlayerSpikeMod.Reply($"AI 진행 알림(기술 끝·목표 받음/완료/멈춤·쓰러짐 등) 채팅 표시: {(Verbose ? "켬" : "끔")}");
            return;
        }
        if (a == "알아서" || a == "auto")
        {
            AIPlanner.Enable(server, player);
            return;
        }
        GoalKind kind;
        ObjectID item = ObjectID.None; string nm = ""; int n = 1;
        // TEST ONLY (치트모드-전투보완 9, behind testcmds.on): /ai goal 정비 <repair|reinforce|upgrade|recover|salvage> [ObjectID] [slot=N]
        // [where=station:<Facility>@x,y] — the upper LLM's "maintain" step as a host goal, checked by the same form and
        // world checks (AILifeGoalForm.Check, AIMaintenance.CheckGoal). Without the switch the word is not a goal word,
        // as before. No other goal word is touched.
        if (AITestRules.IsMaintainWord(a) && AIBody.TestCommandsOn)
        {
            const string usage = "[시험용] 사용법: /ai goal 정비 <repair|reinforce|upgrade|recover|salvage> [ObjectID] [slot=N] [where=station:<Facility>@x,y | station:<Facility>] (reinforce·upgrade·salvage는 ObjectID와 slot=N 둘 다 필수; repair는 생략 시 60% 미만 자동, 상위 계획은 slots·all:true 복수 수리 지원)";
            var mw = new System.Collections.Generic.List<string>(); for (int i = 3; i < parts.Length; i++) mw.Add(parts[i]);
            if (!AITestRules.ParseMaintain(mw, out string mode, out string itemWord, out int mslot, out string mwhere, out string merr)) { AIPlayerSpikeMod.Reply($"{usage} — {merr}"); return; }
            if (itemWord != null && !TryItem(itemWord, out item, out nm)) { AIPlayerSpikeMod.Reply($"{usage} — 모르는 품목 '{itemWord}'"); return; }
            string wire = AIGoalKinds.Of(GoalKind.Maintenance).WireName;
            string form = AILifeGoalForm.Check(new PlanStep(wire, item == ObjectID.None ? null : item.ToString(), 1, mwhere, -1, mslot, mode));
            if (form != null) { AIPlayerSpikeMod.Reply("[시험용] 정비: " + form); return; }
            string bad = AIMaintenance.CheckGoal(server, player, item, mslot, mode, mwhere);
            if (bad != null) { AIPlayerSpikeMod.Reply("[시험용] 정비: " + bad); return; }
            SetGoal(server, player, GoalKind.Maintenance, item, nm, AILifeGoalForm.CountFor(wire, 1), "host", mwhere, -1, mslot, mode);
            // where: what the goal keeps — SetGoal fills a kind-only where with the one known station's tile, and for
            // recover with the pending's forge (ai-character 4c9c6173, AIMaintenance.GoalWhere)
            AIPlayerSpikeMod.Log($"TEST-ONLY goal maintain mode={mode} item={(item == ObjectID.None ? "-" : item.ToString())} slot={mslot} where='{Goal.where ?? ""}'");
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind); return;
        }
        if (InventoryHostKind(a, out var inventoryKind))
        {
            int argStart = 4;
            if (parts.Length < 4)
            { AIPlayerSpikeMod.Reply("사용법: /ai goal equip|unequip|hold|take|drop|give <ObjectID|품목명|none> [count=N] [where=대상] [slot=N]"); return; }
            if (string.Equals(parts[3], "none", StringComparison.OrdinalIgnoreCase))
            {
                item = ObjectID.None;
                nm = "none";
                argStart = 4;
            }
            else if (inventoryKind == GoalKind.Use)
            {
                if (!TryDeclaredItemPublic(parts[3], out item, out nm))
                { AIPlayerSpikeMod.Reply("사용법: /ai goal use <ObjectID> [count=N] [where=대상] [slot=N]"); return; }
                argStart = 4;
            }
            else if (!TryHostItem(parts, 3, out item, out nm, out argStart, out string ambErr))
            {
                AIPlayerSpikeMod.Reply(ambErr ?? "사용법: /ai goal equip|unequip|hold|take|drop|give <ObjectID|품목명|none> [count=N] [where=대상] [slot=N]");
                return;
            }
            if (!InventoryArgs(parts, argStart, out n, out int keep, out int slot, out string destination, out string error)) { AIPlayerSpikeMod.Reply(error); return; }
            if (n < 0) n = 1;
            string form = AIInventoryGoalForm.Check(new PlanStep(AIGoalKinds.Of(inventoryKind).WireName, item == ObjectID.None ? null : item.ToString(), n, destination, keep, slot));
            if (form != null) { AIPlayerSpikeMod.Reply("가방·장비: " + form); return; }
            string bad = AIInventory.CheckGoal(server, player, inventoryKind, item, n, destination, keep, slot);
            if (bad != null) { AIPlayerSpikeMod.Reply("가방·장비: " + bad); return; }
            SetGoal(server, player, inventoryKind, item, nm, n, "host", destination, keep, slot);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind); return;
        }
        if ((AIGoalKinds.IsHostWord(GoalKind.Craft, a)) && parts.Length >= 4)
        {
            if (!TryHostItem(parts, 3, out item, out nm, out int argStart, out string ambErr))
            { AIPlayerSpikeMod.Reply(ambErr ?? "사용법: /ai goal 만들기 <ObjectID|품목명> [N] [합계]"); return; }
            if (!AIHostItemNames.TryParseCountAndMode(parts, argStart, out n, out string craftCountIs, out string argErr))
            { AIPlayerSpikeMod.Reply(argErr); return; }
            if (AITestSwitches.ChestSortActive && !HostChestOk(server, player, item, true, null)) return;
            SetGoal(server, player, GoalKind.Craft, item, nm, n, "host", null, -1, -1, countIs: craftCountIs);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}. {PickerWords(Goal.kind)} 행동을 고릅니다.", HostGoalKind);
            return;
        }
        else if ((AIGoalKinds.IsHostWord(GoalKind.Goto, a)) && parts.Length >= 4)
        {
            // 제작대-놓기 시험 명령: /ai goal goto <장소>
            string bad = AIPlaceGoal.CheckGoto(server, player, parts[3]);
            if (bad != null) { AIPlayerSpikeMod.Reply($"AI goto: {bad}"); return; }
            SetGoal(server, player, GoalKind.Goto, ObjectID.None, "", 1, "host", parts[3]);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind);
            return;
        }
        else if ((AIGoalKinds.IsHostWord(GoalKind.Place, a)) && parts.Length >= 4)
        {
            // /ai goal place <ObjectID|품목명> [장소] [N]
            if (!TryHostItem(parts, 3, out item, out nm, out int argStart, out string ambErr))
            { AIPlayerSpikeMod.Reply(ambErr ?? "사용법: /ai goal place <ObjectID|품목명> [장소] [N]"); return; }
            bool hasWhereArg = parts.Length > argStart;
            string wh = hasWhereArg ? parts[argStart] : "base";
            if (parts.Length > argStart + 1)
            {
                if (!int.TryParse(parts[argStart + 1].TrimEnd('개'), out n) || n <= 0)
                { AIPlayerSpikeMod.Reply($"AI place: 잘못된 수량 '{parts[argStart + 1]}'"); return; }
                if (parts.Length > argStart + 2)
                { AIPlayerSpikeMod.Reply($"AI place: 해석할 수 없는 추가 인자 '{parts[argStart + 2]}'"); return; }
            }
            string bad = AIPlaceGoal.CheckPlace(server, player, item.ToString(), n, wh);
            if (bad != null) { AIPlayerSpikeMod.Reply($"AI place: {bad}"); return; }
            if (AITestSwitches.ChestSortActive && !HostChestOk(server, player, item, false, wh)) return;
            SetGoal(server, player, GoalKind.Place, item, nm, n, "host", wh, -1, -1, explicitWhere: hasWhereArg ? (bool?)null : false);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind);
            return;
        }
        else if (AIGoalKinds.IsHostWord(GoalKind.Grave, a))
        {
            // 실기 D9 시험 명령: /ai goal 무덤 [tile:x,y] (no where: the latest grave of lost_on_down still there)
            string wh = parts.Length >= 4 ? parts[3] : null;
            // 무덤 회수 되풀이 (review-grave check; (라) review fix 2026-11-16): no where and a grave whose place has RecoverHelp (3)
            // recovery downs or more → that one (the latest such), not merely the latest grave, so the host's 무덤 goes to the
            // grave the member asked help for (and, from RecoverBlock, lifts its refusal)
            if (wh == null) wh = AIVitals.RecoverBlockedWhere();
            string bad = AIGrave.CheckGoal(server, player, wh, true);   // 무덤 회수 되풀이: the host's 무덤 sets the recovery downs back to 0
            if (bad != null) { AIPlayerSpikeMod.Reply($"AI 무덤: {bad}"); return; }
            SetGoal(server, player, GoalKind.Grave, ObjectID.None, "", 0, "host", wh);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind);
            return;
        }
        else if (AIGoalKinds.IsHostWord(GoalKind.Hunt, a))
        {
            if (!AIBossHunt.ParseHostArgs(parts, out string bossItem, out string wh, out string usageErr))
            { AIPlayerSpikeMod.Reply(usageErr); return; }
            string bad = AIBossHunt.CheckGoal(server, player, bossItem, wh);
            if (bad != null) { AIPlayerSpikeMod.Reply($"AI 사냥: {bad}"); return; }
            if (!string.IsNullOrEmpty(bossItem)) TryDeclaredItemPublic(bossItem, out item, out nm);
            SetGoal(server, player, GoalKind.Hunt, item, nm, 0, "host", wh);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind);
            return;
        }
        else if (AIGoalKinds.IsHostWord(GoalKind.Explore, a)) kind = GoalKind.Explore;
        else if (AIGoalKinds.IsHostWord(GoalKind.Follow, a))
        {
            string fWhere = parts.Length >= 4 ? parts[3] : null;
            string bad = AIPlanner.CheckFollowGoal(server, player, fWhere);
            if (bad != null) { AIPlayerSpikeMod.Reply($"AI 따라가기: {bad}"); return; }
            SetGoal(server, player, GoalKind.Follow, ObjectID.None, "", 1, "host", fWhere);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}. {PickerWords(Goal.kind)} 행동을 고릅니다. /ai goal 로 진행 보기, /ai stop 으로 해제.", HostGoalKind);
            return;
        }
        else if (AIGoalKinds.IsHostWord(GoalKind.Home, a)) kind = GoalKind.Home;
        else if (AIGoalKinds.IsHostWord(GoalKind.Farm, a)) { kind = GoalKind.Farm; n = 0; }
        else if (AIGoalKinds.IsHostWord(GoalKind.Cook, a)) { kind = GoalKind.Cook; n = 0; }
        else if (AIGoalKinds.IsHostWord(GoalKind.Store, a))
        {
            kind = GoalKind.Store;
            n = 0; // no count on the legacy store command means the existing generic bag tidy
            int storeArgStart = 4;
            if (parts.Length >= 4 && !TryHostItem(parts, 3, out item, out nm, out storeArgStart, out string ambErr))
            { AIPlayerSpikeMod.Reply(ambErr ?? "사용법: /ai goal 보관 [ObjectID|품목명]"); return; }
            if (parts.Length < 4) { string w0 = null; if (!AIShare.OwedHostStore(server, player, ObjectID.None, 0, -1, -1, ref w0, out string owedWhy0)) { AIPlayerSpikeMod.Reply("보관: " + owedWhy0); return; } }
            if (parts.Length >= 4)
            {
                if (!InventoryArgs(parts, storeArgStart, out n, out int keep, out int slot, out string destination, out string error)) { AIPlayerSpikeMod.Reply(error); return; }
                string named = destination;
                if (!AIShare.OwedHostStore(server, player, item, n, keep, slot, ref destination, out string owedWhy)) { AIPlayerSpikeMod.Reply("보관: " + owedWhy); return; }
                string form = AIInventoryGoalForm.Check(new PlanStep("store", item.ToString(), n, destination, keep, slot));
                if (form != null) { AIPlayerSpikeMod.Reply("가방·장비: " + form); return; }
                string bad = AIInventory.CheckGoal(server, player, kind, item, n, destination, keep, slot);
                if (bad != null) { AIPlayerSpikeMod.Reply("가방·장비: " + bad); return; }
                if (AITestSwitches.ChestSortActive && !AIShare.HostStoreRoute(server, player, item, ref n, ref keep, slot, ref destination, named != destination)) return;
                SetGoal(server, player, kind, item, nm, n, "host", destination, keep, slot);
                if (AITestSwitches.ChestSortActive) AIShare.HostStoreBound(Goal);
                if (!string.IsNullOrEmpty(destination) && !string.Equals(named, destination, StringComparison.Ordinal)) Goal.byCode = true;
                AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}.", HostGoalKind); return;
            }
        }
        else
        {
            if (!TryHostItem(parts, 2, out item, out nm, out int argStart, out string ambErr))
            {
                AIPlayerSpikeMod.Reply(ambErr ?? "사용법: /ai goal 흙 5 · 구리 3 · 주석 3 · 나무 2 · <ObjectID|품목명> N · (수 뒤에 합계: 가방 합계로 셈, 없으면 그만큼 더) · 탐험 · 따라와 · 보관 [ObjectID|품목명] · 기지로 · 농사 · 요리 · goto <장소> · place <ObjectID|품목명> [장소] [N] · 무덤 [tile:x,y] · 사냥 <보스ID> [x y] · 알아서 · 없음 · 자세히");
                return;
            }
            if (!AIHostItemNames.TryParseCountAndMode(parts, argStart, out n, out string gatherCountIs, out string argErr))
            { AIPlayerSpikeMod.Reply(argErr); return; }
            kind = GoalKind.Gather;
            SetGoal(server, player, kind, item, nm, n, "host", null, -1, -1, countIs: gatherCountIs);
            AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}. {PickerWords(Goal.kind)} 행동을 고릅니다. /ai goal 로 진행 보기, /ai stop 으로 해제.", HostGoalKind);
            return;
        }
        SetGoal(server, player, kind, item, nm, n, "host");
        AIPlayerSpikeMod.Reply($"AI 목표: {Goal.Text}. {PickerWords(Goal.kind)} 행동을 고릅니다. /ai goal 로 진행 보기, /ai stop 으로 해제.", HostGoalKind);
    }

    // 상자분류정리 K3 (3-2 · 3-6, 사용자 결정 N2: the host's own goal is checked too; chestsort.on only): /ai goal 만들기 / place of a chest —
    // skipped: no goal, the status words in the command's reply and the fact as a '호스트 요청' event for the next report (the LLM says why
    // in chat; code writes no chat words); allowed: as asked. The place goal is checked again by its own ShareSkip (held there)
    private static bool HostChestOk(World server, Entity player, ObjectID item, bool craft, string where)
    {
        try
        {
            if (!AIShare.IsChestItem(server, item)) return true;
            int x, y;
            if (craft || !AIPlanCode.TileOf(where, out x, out y)) { var p = AIBody.Pos(server, player); var b = AIShare.StandingBase(p.x, p.z); x = b.X; y = b.Y; }
            var d = AIShare.ChestPlaceCheckAt(server, x, y, craft, item, "host");
            if (!d.Checked) return true;
            AIPlayerSpikeMod.Log($"GOAL {AIAgent.Cur.Name}: host {(craft ? "craft" : "place")} {d.Log}");
            if (!d.Allow)
            {
                AIPlanner.AddEventRecord(EventRecord.StorageChestPlace(d.Fact, "host"), force: true);
                AIPlanner.NoteChestHostEvent();
                AIPlayerSpikeMod.Reply($"AI 목표 안 걸음: {d.Why}", ChatKind.Status);
                return false;
            }
            AIShare.ChestTaken(d);   // the host's command taken: the mark (a place goal renews it in its own check)
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("goal: host chest check failed (as before)", e); return true; }
    }

    // The one way a goal is set: the host's /ai goal and the upper LLM (AIPlanner) both come here.
    // source: "host" or "llm:<member>#<report>". A host goal also drops any upper-LLM answer still on the way
    // (Revision changes, AIPlanner checks it).
    public static void SetGoal(World server, Entity player, GoalKind kind, ObjectID item, string itemName, int count, string source) => SetGoal(server, player, kind, item, itemName, count, source, null);

    public static void SetGoal(World server, Entity player, GoalKind kind, ObjectID item, string itemName, int count, string source, string where)
        => SetGoal(server, player, kind, item, itemName, count, source, where, -1, -1);

    // countIs (목표 수 규칙): a gather / craft step's "total" / "more"; null or anything else = the default of who sets it
    // (AIGoalCount.Resolve: the host's goal more, the upper LLM's total). pins: the pieces a salvage step's slots mean (null: those in them now)
    public static void SetGoal(World server, Entity player, GoalKind kind, ObjectID item, string itemName, int count, string source, string where, int keep, int slot, string mode = null, string second = null, int maxCount = -1, int maxOrder = -1, string countIs = null, bool? explicitWhere = null, int[] slots = null, bool all = false, string from = null, List<SlotPin> pins = null, string gearSet = null)
    {
        float now = Time.realtimeSinceStartup;
        var g = new AIGoal { startTime = now, kind = kind, source = source, mode = AILifeGoalForm.Text(mode) ?? "", second = AILifeGoalForm.Text(second) ?? "" };
        g.whereExplicit = explicitWhere ?? !string.IsNullOrEmpty(AILifeGoalForm.Text(where));
        g.maxCount = kind == GoalKind.Gather ? maxCount : -1;
        g.maxOrder = maxOrder;
        if (kind == GoalKind.Gather) g.where = AILifeGoalForm.Text(where) ?? "";
        if (kind == GoalKind.Explore) g.where = FarExploreRules.GoalAngle(where) is int toward ? FarExploreRules.AngleHead + toward : "";
        if (kind == GoalKind.Follow) g.where = AITeammates.NormalizeTargetWhere(where);
        if (kind == GoalKind.Cook && g.second != "" && TryItemPublic(g.second, out ObjectID secondId, out _)) g.second = secondId.ToString();
        if (kind == GoalKind.Gather || kind == GoalKind.Craft || kind == GoalKind.Place)
        {
            g.item = item; g.itemName = itemName; g.count = math.max(1, count);
            AIBody.InventoryCounts(server, player).TryGetValue(item, out g.startCount);
        }
        if (kind == GoalKind.Gather || kind == GoalKind.Craft)
        {
            // 목표 수 규칙 3-1: a gather / craft step counts one bag range (the whole buffer, any variation, no worn gear, no
            // broken things; AIGoalCountSources), for total and for more's gain since the start alike
            g.countIs = AIGoalCount.Resolve(countIs, GoalSource.IsHost(source));
            g.startCount = AIGoalCountSources.Have(server, player, item, default, false).Bag;
        }
        if (kind == GoalKind.Farm || kind == GoalKind.Cook)
        { g.item = item; g.itemName = itemName; g.count = math.max(0, count); g.where = AILifeGoalForm.Text(where) ?? ""; }
        if (kind == GoalKind.Maintenance)
        {
            g.item = item; g.itemName = itemName; g.from = AILifeGoalForm.Text(from) ?? ""; g.count = AIMaintenanceRules.GoalCountFor(g.mode, g.from, count); g.where = AILifeGoalForm.Text(where) ?? ""; g.slot = slot;
            g.slots = slots != null ? (int[])slots.Clone() : null;
            g.all = all;
            // 검수 1 M1: "station:UpgradeForge" names the one known forge's tile (the goal line and the report say the place); with
            // several or none known it stays the kind and any station of that kind is the goal's (AIMaintenanceRules.WhereMatches)
            g.where = AIMaintenance.GoalWhere(server, player, g.mode, g.where);
            // 분해 검수 고칠 것 3: the exact piece the slot means now is the one this goal salvages (the same name there later is not)
            AIMaintenance.PinSalvage(server, player, g, pins);
            // 가방상자 실기결함 2: a slot-only goal names the item the slot holds now, so a later change of the slot (the AI wore
            // that helm and the old one came into the slot) never makes it maintain another piece (AIMaintenanceRules.SlotItemChanged)
            if (slot >= 0 && item == ObjectID.None && g.mode != "recover" && AIInventory.Read(server, player, slot, out var atSlot) && atSlot.objectID != ObjectID.None)
            { g.item = atSlot.objectID; g.itemName = atSlot.objectID.ToString(); }
        }
        if (kind == GoalKind.Craft) g.where = AILifeGoalForm.Text(where) ?? "";
        // 2026-11-08 자동 가공: put / take at a ProcessResources station; a left-out where becomes the station it resolves to
        if (kind == GoalKind.Smelt)
        { g.item = item; g.itemName = itemName; g.count = math.max(0, count); g.where = AILifeGoalForm.Text(where) ?? ""; AISmelt.OnGoalSet(server, player, g); }
        // 제작대-놓기: the place of a goto / place goal (no where = base for place); a shape's count is its tiles
        if (kind == GoalKind.Goto || kind == GoalKind.Place || kind == GoalKind.Pickup) { g.where = AIPlaces.Parse(where, out var pr, out _) ? pr.ToString() : (where ?? ""); AIPlaceGoal.OnGoalSet(server, player, g, pr); }
        if (kind == GoalKind.ClearFloor) { g.item = item; g.itemName = itemName; g.where = AIPlaces.Parse(where, out var pr, out _) ? pr.ToString() : (where ?? ""); AIClearFloor.OnGoalSet(server, player, g, pr); }
        // 실기 D9: open the own grave; a left-out where becomes the latest tracked grave's tile (AIGrave)
        if (kind == GoalKind.Grave) { g.where = AILifeGoalForm.Text(where) ?? ""; AIGrave.OnGoalSet(server, player, g); }
        ObjectID prevHuntBossId = Goal.kind == GoalKind.Hunt ? AIBossHunt.PeekCurrentBossId() : ObjectID.None;
        if (kind == GoalKind.Hunt) { g.item = item; g.itemName = itemName; g.where = AILifeGoalForm.Text(where) ?? ""; AIBossHunt.OnGoalSet(server, player, g); }
        if (kind == GoalKind.Store) { g.item = item; g.itemName = itemName; }   // optional: store only this kind
        if (AIGoalKinds.IsInventory(kind) || kind == GoalKind.Store)
        { g.item = item; g.itemName = itemName; g.count = math.max(0, count); g.where = (kind == GoalKind.Store || kind == GoalKind.Take ? AIInventoryRules.ChestWhere(where) : where) ?? ""; g.keep = keep; g.slot = slot; }   // 실기3 결함 5: a chest where in one form
        if (kind == GoalKind.Equip) g.gearSet = gearSet ?? "";
        if (kind == GoalKind.Store && g.item == ObjectID.None && slot >= 0)
        {
            g.item = AIBody.SlotItem(server, player, slot, out _);
            if (g.item != ObjectID.None) g.itemName = g.item.ToString(); // the same explicit source also drives chest preparation
        }
        // look / sort_chest: the chest in the one form chest:x,y, an area as written — the same where set again is the same goal (SameAim)
        if (AIChestPointRules.IsVerb(kind)) g.where = AIChestPointRules.GoalWhere(where);
        var prevGoal = Goal;
        int prevGoalRev = S.GoalRevision;
        bool prevDirect = prevGoal != null && prevGoal.IsReal && AIBrain.IsDirectGoal(prevGoal.kind);
        bool sameDirectAim = prevDirect && SameAim(prevGoal, g);
        int carriedUseDone = sameDirectAim && prevGoal.kind == GoalKind.Use ? Math.Max(0, AIInventory.MovedForGoal(prevGoal)) : 0;
        bool prevDirectRunning = false;
        DirectEndKind handoffEnd = DirectEndKind.None;
        string handoffEndReason = "";
        if (prevDirect)
            AIBrain.CaptureDirectBeforeReplace(prevGoal.kind, prevGoalRev, sameDirectAim, out prevDirectRunning, out handoffEnd, out handoffEndReason);
        long replaceEndSeq = Goal.IsReal ? AITimelineSeq.Next() : 0;
        bool sameAim = Goal.IsReal && SameAim(Goal, g);
        bool countChanged = Goal.IsReal && (Goal.count != g.count || !string.Equals(Goal.countIs ?? "", g.countIs ?? "", StringComparison.Ordinal));
        AIExperience.GoalStarting(server, player, Goal.IsReal ? Goal : new AIGoal(), g, replaceEndSeq, replaceEndSeq);
        AIExpedition.Observe(server, player); // flush the old work's last observed acquisition before replacing its identity
        if (Goal.IsReal) RecordEnded(server, player, Goal, "replaced", g.Text, now, replaceEndSeq, replaceEndSeq);
        if (Goal.IsReal) AIPlanner.NoteCleared(Goal, "replaced", EndBy.Replace, sameAim ? "같은 목표를 다시 받음" : $"새 목표: {g.Text}", now, sameAim, byAnswer: AIPlanner.IsAnswerSource(g.source), goalRev: S.GoalRevision, endSeq: replaceEndSeq, timelineSeq: replaceEndSeq, countChanged: countChanged);
        if (prevGoal != null && prevGoal.kind == GoalKind.Hunt) AIBossHunt.NoteGoalEnded(prevGoal, "replaced", sameAim ? "같은 목표를 다시 받음" : $"새 목표: {g.Text}", prevGoalRev, prevHuntBossId, hasExplicitBossId: true);
        string prev = AIGoalCount.PrevNote(S.Ended, AIGoalKinds.Of(kind)?.WireName, item.ToString(), now);   // 검수 1 S10: after that row
        g.stepText = AIPlanner.StepTextOf(source);   // a plan step's goal: the plan's step now (ApplyStepExtras sets the step it started)
        Goal = g;
        if (g.IsReal) AIPlanner.HostHeldRelease("goal");   // 안 쓰는 물건 정리 X2 (design 2-9): a real goal is a movement — the host's stop is released (while chest sorting is active)
        S.Completion = S.Blocked = "";
        S.CompletionTimelineSeq = 0; S.BlockedTimelineSeq = 0;
        S.CompletionUnix = 0; S.BlockedUnix = 0;
        S.CompletionFact = GoalCompletionFact.Empty; S.BlockedFact = GoalBlockedFact.Empty;
        SetBlockNote("");   // blocks seen for the previous goal are not this goal's (a stale "도구 부족" added a pick step)
        _sd = false; // a goal replaces a self-defence episode
        AIBrain.ResetIdleEngagement();   // 2026-11-08: a set goal follows the ordinary rules; idle state starts fresh
        Revision++; S.GoalRevision++;
        AIMoveTacticClient.AbortForCurrent();
        if (g.kind == GoalKind.Maintenance) AIMaintenance.OnGoalSet(server, player, g, pins);
        AIBrain.OnGoalObservationChanged();
        AILife.OnGoalChanged();
        AIPlanner.OnGoalSetRetreat(g.source);
        AIPlanner.OnGoalSetPrecisionTactic(g.source);
        if (AIInventory.OwnsGoal(g)) AIInventory.GoalSet(server, player, g);
        if (carriedUseDone > 0 && g.kind == GoalKind.Use) AIInventory.CarryUseProgress(g, carriedUseDone);
        AIBrain.CancelPendingChoices("new goal");
        AIBrain.StepScriptDropPicks("new goal");
        if (sameDirectAim && (prevDirectRunning || handoffEnd != DirectEndKind.None))
            AIBrain.ApplyDirectHandoff(prevGoalRev, S.GoalRevision, g, prevDirectRunning, handoffEnd, handoffEndReason, now);
        else if (prevDirectRunning)
            AIBrain.CancelReplacedDirectRun(server, player, prevGoal.kind, prevGoalRev, now);
        else if (prevDirect)
        {
            if (sameDirectAim) AIBrain.CarryDirectChestRun(prevGoalRev, S.GoalRevision, g);   // a look / sort_chest between its errands keeps its chest
            AIBrain.ClearDirectEndForReplaced(prevGoalRev);
        }
        if (DirectStepRules.SkipsEat(g.kind))
            AIBrain.CancelNonCombatEatForDirectGoal(server, player, now);
        _needCall = true;
        _needReason = "새 목표";
        CheckSoon();   // 실기 6 K4 (t=5178.9): a step already met at its start completes at the next tick, before the ① rules' first pick can end it blocked (the last check was the previous step's, 0.1 s before)
        _hpAtLastCall = -1;
        AIPlayerSpikeMod.Log($"GOAL set rev={Revision} source={source}: {g.Text} (start count {g.startCount})"
            + (g.countIs == "" ? "" : $" count_is={g.countIs} have={AIGoalCountSources.Total(server, player, g.item)}{prev}"));
        if (GoalSource.IsHost(source)) AIPlanner.OnHostGoal(server, player, g);
        // 목표 수 규칙 R2 (검수 1 S5): the orders the goal follows, taken after OnHostGoal made the host's new order and stopped
        // the one before (a plan's source carries its orders already); every goal keeps them (recent_ended rows, the end's orders)
        g.hostOrders = AIPlanner.Cur.Orders.Carried(source).ConvertAll(o => o.Id).ToArray();
        if (GoalSource.IsLlm(source) || GoalSource.IsHost(source))
            AIPlanner.TryApplyBossExplicitRetreatForGoal(server, player, g, source);
    }

    // the same goal set again: the values its words are made of (AIGoalText) are the same
    private static bool SameAim(AIGoal a, AIGoal b)
        => a.kind == b.kind && a.item == b.item && a.count == b.count && a.where == b.where && a.mode == b.mode && a.second == b.second
           && a.slot == b.slot && a.all == b.all && (a.from ?? "") == (b.from ?? "") && a.gearSet == b.gearSet && AIMaintenanceScript.SameRepairSlots(a.slots, b.slots)
           && a.keep == b.keep && a.maxCount == b.maxCount && a.maxOrder == b.maxOrder && a.groundVisit == b.groundVisit;

    // The /ai goal confirmation line (합의 4): the host goal is reported to the upper LLM (host_goal, whatever the mode) and
    // it answers with its own say, so the program line is a status line (shown with /ai verbose).
    private static ChatKind HostGoalKind => ChatKind.Status;   // a host goal is always reported to the upper LLM now (watching)

    private static bool InventoryHostKind(string word, out GoalKind kind)
    {
        foreach (var info in AIGoalKinds.All)
            if (AIGoalKinds.IsInventory(info.Kind) && AIGoalKinds.IsHostWord(info.Kind, word)) { kind = info.Kind; return true; }
        kind = GoalKind.None; return false;
    }

    private static bool InventoryArgs(string[] parts, int first, out int count, out int keep, out int slot, out string where, out string error)
    {
        count = -1; keep = slot = -1; where = null; error = null;
        for (int i = first; i < parts.Length; i++)
        {
            string arg = parts[i];
            if (arg.StartsWith("where=")) { where = arg.Substring(6); continue; }
            string key = arg.StartsWith("count=") ? "count" : arg.StartsWith("keep=") ? "keep" : arg.StartsWith("slot=") ? "slot" : null;
            string value = key == null ? arg.TrimEnd('개') : arg.Substring(key.Length + 1);
            if (!int.TryParse(value, out int n) || n < 0 || n > int.MaxValue) { error = "가방·장비: 수량과 슬롯은 0..2147483647 정수로 지정하세요(count=N, keep=N, slot=N)."; return false; }
            if (key == "keep") keep = n; else if (key == "slot") slot = n; else count = n;
        }
        return true;
    }

    // Declared ObjectID identifier name only (no numeric strings, undeclared values, comma flags, or aliases).
    public static bool TryDeclaredItemPublic(string s, out ObjectID id, out string name)
    {
        id = ObjectID.None;
        name = s ?? "";
        if (string.IsNullOrEmpty(s)) return false;
        if (s[0] >= '0' && s[0] <= '9') return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                return false;
        }
        if (!Enum.TryParse(s, true, out id) || id == ObjectID.None || !Enum.IsDefined(typeof(ObjectID), id))
        {
            id = ObjectID.None;
            return false;
        }
        name = id.ToString();
        return true;
    }

    // Host-only /ai goal Korean localization reverse lookup hook (wired at mod init, never used on LLM/report paths).
    internal static Func<string, KoreanItemMatch> HostKoreanItemLookup;

    // Resolves a host /ai goal item name across one or more space-separated tokens, supporting Korean display names.
    internal static bool TryHostItem(string[] parts, int startIndex, out ObjectID id, out string name, out int nextIndex, out string ambiguousError)
    {
        id = ObjectID.None;
        name = "";
        bool ok = AIHostItemNames.TryParseHostItem(
            parts,
            startIndex,
            s => TryItem(s, out ObjectID parsed, out string nm) ? (true, parsed.ToString(), nm) : (false, "", ""),
            HostKoreanItemLookup,
            out string idName,
            out string displayName,
            out nextIndex,
            out ambiguousError);
        if (!ok || !TryDeclaredItemPublic(idName, out id, out _))
        {
            id = ObjectID.None;
            name = "";
            return false;
        }
        name = string.IsNullOrEmpty(displayName) ? id.ToString() : displayName;
        return true;
    }

    // Item name (4 legacy aliases or declared ObjectID name) -> ObjectID, shared with LLM and report paths.
    public static bool TryItemPublic(string s, out ObjectID id, out string name) => TryItem(s, out id, out name);

    private static bool TryItem(string s, out ObjectID id, out string name)
    {
        id = ObjectID.None;
        name = s ?? "";
        if (string.IsNullOrEmpty(s)) return false;
        switch (s.ToLowerInvariant())
        {
            case "흙": case "dirt": id = ObjectID.WallDirtBlock; name = "흙벽 블록"; return true;
            case "구리": case "copper": id = ObjectID.CopperOre; name = "구리 광석"; return true;
            case "주석": case "tin": id = ObjectID.TinOre; name = "주석 광석"; return true;
            case "나무": case "wood": id = ObjectID.Wood; name = "나무"; return true;
        }
        if (TryDeclaredItemPublic(s, out id, out _))
        {
            name = s;
            return true;
        }
        return false;
    }

    // A measured step (Completion Inventory/Feature: count, arrival, facility result) is completed by the program as
    // soon as its condition is observed (2026-11-08 user decision "효과 없는 선택지 빼는걸로 해서 완료 여부는 코드가
    // 결정하게 해"; it replaces the 2026-11-07 common-execution contract line "코드가 현재 작업을 자동 완료하지 않는다").
    // The same EndGoal path as a chosen completion: the body run stops, the plan advances or the last step is reported.
    // During a fight the completion waits (the condition stays observed) so a swing or a retreat is not cut off.
    // Unmeasured goals (explore, follow, …) only report observations; the upper LLM ends them (step.stop or a new set).
    // D12 (2026-11-09 live run 1 #25/#27): a skill that just ended may have met the condition; the next CheckDone looks
    // at once (not up to 0.5 s later), so the step completes before the "기술 끝" call is sent with stale choices.
    public static void CheckSoon() => _lastGoalCheck = AIRunGate.GoalCheckNow;

    internal static bool EndUnconfirmedDrop(World server, Entity player, float now, int answerReport = 0)
    {
        var drop = AIInventory.DropFor(Goal);
        if (drop?.Unconfirmed != true || AIBrain.InCombatNow || AIVitals.DownLossPending) return false;
        string summary = drop.Summary();
        var end = EndIn(StepPath.Unconfirmed, summary, summary);
        end.AnswerReport = answerReport;
        EndGoal(server, player, now, end, EndOrder.ClearStopReport, summary);
        return true;
    }

    public static bool CheckDone(World server, Entity player, float now)
    {
        if (!Goal.IsReal || !AIRunGate.GoalCheckDue(now, _lastGoalCheck)) return false;
        // 잃은 광석 검수 1-2, 반영 확인 고치면 좋음 9: not on a count the down's loss is not taken from yet (the stand-up frame:
        // the goal check runs before AIVitals.LossAtStandUp) — nor its observation text ('요청 수량 확보 (8/8) … 완료함' then '0/8'
        // the next frame): the whole check waits that one frame
        if (AIVitals.DownLossPending) return false;
        if (AIBrain.IsDirectGoal(Goal.kind))
        {
            _lastGoalCheck = now;
            return AIBrain.CraftScriptCheckDirectDone(server, player, now);
        }
        // goals.check 대기 5.2 (2026-11-15, K5 t=3097.5: 722.8 ms inside goals.check with no named part): the parts are timed
        // (goals.refresh, goals.done.<feature> in AIGoalFeatures.TryDone, goals.end); measuring only
        var refreshProf = AIFrameProf.S("goals.refresh");
        RefreshCompletion(server, player, now);
        refreshProf.Dispose();
        if (EndUnconfirmedDrop(server, player, now)) return true;
        // 분해 검수 고칠 것 1 (2026-11-11): the goal's one salvage request was processed but the result was not fully seen
        // (the ScrapPart fell to the ground, or the change was not read). The item may be gone, so the goal does not stay
        // with its item and slot: it is closed as it is — not as completed — and the upper LLM is told the fact.
        if (Goal.kind == GoalKind.Maintenance && !CompletionObserved && !AIBrain.InCombatNow && AIMaintenance.SalvageUnconfirmed(server, player, Goal, out string unconfirmed))
        {
            AIPlayerSpikeMod.Log("GOAL closed, not completed (salvage result not fully confirmed): " + unconfirmed);
            var endProf1 = AIFrameProf.S("goals.end");
            EndGoal(server, player, now, EndIn(StepPath.Unconfirmed, unconfirmed, AIMaintenanceRules.SalvageUnconfirmedWhy), EndOrder.ClearStopReport, "분해 요청 뒤 결과 확인이 완전하지 않아 단계를 닫음(완료 아님)");
            endProf1.Dispose();
            return true;
        }
        if (Goal.kind == GoalKind.Hunt && !CompletionObserved && !AIBrain.InCombatNow && AIBossHunt.TryEndStalled(server, player, now, out string huntStall, out StepWhy huntKind))
        {
            EndBlocked(server, player, now, huntStall, kind: huntKind);
            return true;
        }
        if (!CompletionObserved && !AIBrain.InCombatNow
            && AIGoalFeatures.TryEndTargetLost(server, player, Goal.kind, now, out string lostWhy, out StepWhy lostKind, out var lostItems))
        {
            EndBlocked(server, player, now, lostWhy, kind: lostKind, moveBlocked: false, relatedItems: lostItems);
            return true;
        }
        if (!MeasuredStep(Goal) || !CompletionObserved || AIBrain.InCombatNow) return false;   // re-review A: count-less farm/cook mode is unmeasured
        // Hold completion while an explicit gather-PlayerGrave break is still settling own-grave recovery/bag-tidy/AIGrave.Opened.
        if (Goal.kind == GoalKind.Gather && AIBody.Current is BreakSkill graveBreak && graveBreak.GraveRecoveryPending) return false;
        if (BoatTransitionActive?.Invoke() == true) return false;
        string detail = S.Completion;
        if (AIBrain.GatherMoreHold(server, player, now, ref detail)) return false;   // gathermore: past the count the step goes on until a stop condition (Core/AIGatherMore.cs); detail = the stop's words
        AIPlayerSpikeMod.Log("GOAL completed by its observed condition: " + detail);
        var endProf = AIFrameProf.S("goals.end");
        bool dropObs = Goal.kind == GoalKind.Drop && !string.IsNullOrEmpty(detail);
        var doneIn = EndIn(StepPath.Finished, detail, dropObs ? detail : ExpRun.ProgramCompletedWhy);
        doneIn.KeepCauseOnComplete = dropObs;
        EndGoal(server, player, now, doneIn, EndOrder.ClearStopReport, "단계 완료 조건 충족(프로그램이 완료)");
        endProf.Dispose();
        return true;
    }

    // The acquired amount of a gather/craft step (Completion Inventory): gathered since the step started (expedition
    // ledger) or made since it started; bag = the item in the bag now. False for other steps.
    // 목표 수 규칙: bag = the counted bag (AIGoalCount.Have.Bag: no worn gear, no broken things).
    public static bool StepAcquired(World server, Entity player, out long acquired, out int bag)
        => StepProgress(server, player, out _, out acquired, out bag, out _);

    // A gather / craft step's count facts: have (AIGoalCount.Have), acquired = the gain since the step started (the larger
    // of the bag increase and, for gather, the expedition ledger), progress = what its completion is measured by
    // (total: have.Total, more: acquired).
    public static bool StepProgress(World server, Entity player, out AIGoalCount.HaveResult have, out long acquired, out int bag, out long progress)
        => StepProgressOf(server, player, Goal, out have, out acquired, out bag, out progress);

    private static bool StepProgressOf(World server, Entity player, AIGoal g, out AIGoalCount.HaveResult have, out long acquired, out int bag, out long progress)
    {
        have = null; acquired = 0; bag = 0; progress = 0;
        if (g == null || !g.IsReal || AIGoalKinds.Of(g.kind)?.Completion != GoalCompletion.Inventory) return false;
        have = AIGoalCountSources.Have(server, player, g.item, default, false);   // the completion count: no craft-chest query
        bag = have.Bag;
        acquired = g.kind == GoalKind.Gather ? AIExpedition.Gathered(g, bag - g.startCount) : Math.Max(0, bag - g.startCount);
        progress = AIGoalCount.Progress(g.countIs, have.Total, acquired);
        return true;
    }

    // 목표 수 규칙 4-2: the latest ended gather / craft steps (the report's recent_ended reads them)
    public static List<AIGoalCount.EndedRow> Ended => S.Ended;
    public static void ResetEnded() { S.Ended.Clear(); S.LastCleared = default; }
    /// <summary>Clears goal observation fields while preserving GoalRevision.</summary>
    public static void ResetObservation() { var s = S; s.Completion = s.Blocked = ""; s.CompletionTimelineSeq = 0; s.BlockedTimelineSeq = 0; s.CompletionUnix = 0; s.BlockedUnix = 0; s.CompletionFact = GoalCompletionFact.Empty; s.BlockedFact = GoalBlockedFact.Empty; }
    private static void RecordEnded(World server, Entity player, AIGoal g, string end, string by, float now, long endSeq = 0, long timelineSeq = 0)
    {
        if (g == null || (g.kind != GoalKind.Gather && g.kind != GoalKind.Craft)) return;
        long got = -1; int haveThen = -1;   // 검수 1 S4: not known (null in recent_ended) when the world is not found
        try
        {
            if (server != null && server.EntityManager.Exists(player) && StepProgressOf(server, player, g, out var have, out long acq, out _, out _))
            { got = acq; haveThen = have.Total; }
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("goal count: ended facts failed", ex); }
        AIGoalCount.Record(S.Ended, new AIGoalCount.EndedRow
        {
            Do = AIGoalKinds.Of(g.kind)?.WireName ?? g.kind.ToString(), Item = g.item.ToString(), Count = g.count, CountIs = g.countIs,
            End = string.IsNullOrEmpty(end) ? "unknown" : end, By = by, Got = got, HaveThen = haveThen,
            Orders = new List<int>(g.hostOrders ?? new int[0]), At = now, Unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            EndSeq = endSeq, TimelineSeq = timelineSeq > 0 ? timelineSeq : endSeq,
        });
        AIBrain.GatherMoreEnded(S.Ended, g, end);   // gathermore: recent_ended.over / more_stop of a step that went on past its count
    }

    // Steps with a measured completion condition: the program completes them. No step offers finish_goal to the field
    // model (2026-11-08 "모델이 직접 목표 완료를 하지 못하게 해"); unmeasured steps are ended by the upper LLM (step.stop / set).
    public static bool Measured(GoalKind kind)
    {
        var completion = AIGoalKinds.Of(kind)?.Completion;
        return completion == GoalCompletion.Inventory || completion == GoalCompletion.Feature;
    }

    // Re-review A (2026-11-08): a farm / cook step with a mode but no count (cook wait always) has no measured end: the
    // program never completes it; like explore / follow it is ended by the upper LLM (step.stop or a new set).
    // farmdefect 7 (2026-11-16): a count-less farm step over a set area (rect / region / tile; hoe, plant, water, harvest:
    // AILifeGoalForm.FarmAreaStep) is measured — the program ends it when the whole area is in view and nothing is left to
    // do there (AIFarm.GoalDone). where farm / none stays an upper-LLM-ended maintenance step.
    public static bool CountlessLifeMode(AIGoal g)
        => g != null && (g.kind == GoalKind.Farm || g.kind == GoalKind.Cook) && !string.IsNullOrEmpty(g.mode) && g.count <= 0
            && !(g.kind == GoalKind.Farm && AILifeGoalForm.FarmAreaStep(g.mode, g.where, g.count));
    public static bool MeasuredStep(AIGoal g) => g != null && Measured(g.kind) && !CountlessLifeMode(g);

    private static string RefreshCompletion(World server, Entity player, float now)
    {
        int slotIndex = -1, joinedCount = 0;
        var cur = AIAgent.Cur;
        var all = AIAgent.All;
        if (all != null)
        {
            for (int i = 0; i < all.Length; i++)
            {
                var a = all[i];
                if (a == null || !AIPlayerSpikeMod.IsJoined(a)) continue;
                if (ReferenceEquals(a, cur)) slotIndex = joinedCount;
                joinedCount++;
            }
        }
        _lastGoalCheck = AIRunGate.StaggeredCheckMark(now, _lastGoalCheck, slotIndex, joinedCount);
        var nextFact = GoalCompletionFact.Empty;
        string pending = "현재 완료 조건을 확인하지 못함";
        var completion = AIGoalKinds.Of(Goal.kind)?.Completion;
        if (completion == GoalCompletion.FollowTimeout && now - Goal.startTime >= 180f)
        {
            nextFact = GoalCompletionFact.FollowTimeout();
        }
        else if (completion == GoalCompletion.Feature)
        {
            if (AIGoalFeatures.TryDone(server, player, Goal.kind, out var doneFact, out string pendingNote))
                nextFact = doneFact != null && !doneFact.IsEmpty ? doneFact : GoalCompletionFact.Domain($"현재 목표 '{Goal.Text}'의 완료 조건을 확인함");
            else if (!string.IsNullOrEmpty(pendingNote)) pending += " (" + pendingNote + ")";
        }
        else if (completion == GoalCompletion.Inventory)
        {
            StepProgress(server, player, out var have, out long received, out int count, out long progress);
            bool total = Goal.countIs == AIGoalCount.Total;
            string what = total ? "가방 합계" : "요청 수량 확보";
            pending = $"{what} {progress}/{Goal.count}, 현재 가방 {Goal.itemName} {count}{(have != null && have.Broken > 0 ? $"(부서진 것 {have.Broken}개 따로)" : "")}. 필요한 수량이 아직 확인되지 않음";
            if (progress >= Goal.count)
            {
                string gatherMore = AIBrain.GatherMoreObserved(server, player, "", what);
                nextFact = GoalCompletionFact.InventoryCountMet(what, progress, Goal.count, gatherMore);
            }
            else if (Goal.maxSeconds > 0 && now - Goal.startTime >= Goal.maxSeconds)
                nextFact = GoalCompletionFact.MaxSecondsReached(Goal.maxSeconds, progress, Goal.count);
            else if (!string.IsNullOrEmpty(Goal.endWhy))
                nextFact = GoalCompletionFact.HandEnd(Goal.endWhy, progress, Goal.count);
        }
        string observed = AIReportObs.RenderGoalCompletion(nextFact);
        S.CompletionFact = nextFact;
        if (S.Completion != observed)
        {
            bool previouslyComplete = S.Completion != "";
            S.Completion = observed;
            long compSeq = observed != "" ? AITimelineSeq.Next() : 0;
            S.CompletionTimelineSeq = compSeq;
            S.CompletionUnix = compSeq > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0;
            if (observed != "") AIBrain.ObserveGoalCondition(observed, obsSeq: compSeq);
            else if (previouslyComplete) AIBrain.ObserveExecution($"목표 '{Goal.Text}'의 완료 조건을 다시 확인할 수 없음. {pending}", notifyUpper: true);
        }
        if (AIInventory.OwnsGoal(Goal) && observed != "") Goal.note = observed;
        return pending;
    }

    public static bool CheckAfterBuild(World server, Entity player, float now, GoalBuildFacts facts)
    {
        IReadOnlyList<string> blockedTargets = facts.BlockedTargets != null
            ? facts.BlockedTargets
            : (string.IsNullOrEmpty(facts.BlockNote) ? null : AIStallText.SplitTargets(facts.BlockNote));
        IReadOnlyList<string> skippedCandidates = facts.SkippedCandidates != null
            ? (IReadOnlyList<string>)facts.SkippedCandidates
            : (string.IsNullOrEmpty(facts.SkippedNote) ? null : new[] { facts.SkippedNote.Trim() });

        var nextBlocked = GoalBlockedFact.Empty;
        bool inventoryDone = AIInventory.OwnsGoal(Goal) && AIInventory.GoalDone(server, player, out _);
        bool placed = Goal.kind == GoalKind.Place && AIPlaceGoal.PlacingDone;   // only what its chest held is left to pick up
        bool tidyWait = (Goal.kind == GoalKind.Place || Goal.kind == GoalKind.Pickup) && AIPlaceGoal.WaitingForBagTidy;
        if (Goal.IsReal && !inventoryDone && !placed && !tidyWait && !facts.InventorySelectionPending && !facts.InCombat && !facts.FrontierPending && !facts.HasProgress && !facts.MoveScriptProgressing && !AIBrain.DestApproachOn)
        {
            var completion = AIGoalKinds.Of(Goal.kind)?.Completion;
            if (completion == GoalCompletion.Feature)
            {
                string stall = (AIGoalFeatures.StallNote(server, player, Goal.kind) ?? "").TrimEnd();
                if (stall.Length > 0)
                    nextBlocked = new GoalBlockedFact(GoalBlockedKind.FeatureStall, domainNote: stall, skippedCandidates: skippedCandidates);
                else if (skippedCandidates != null && skippedCandidates.Count > 0)
                    nextBlocked = new GoalBlockedFact(GoalBlockedKind.FeatureNoWay, skippedCandidates: skippedCandidates);
            }
            else if (completion == GoalCompletion.Inventory)
            {
                nextBlocked = new GoalBlockedFact(GoalBlockedKind.Inventory, gatherFacts: facts.GatherFacts, prepNote: facts.PrepNote, blockedTargets: blockedTargets, skippedCandidates: skippedCandidates);
            }
            else if (Goal.kind == GoalKind.Explore && facts.ExploreOptions == 0)
            {
                nextBlocked = new GoalBlockedFact(GoalBlockedKind.Explore, exploreFrontier: facts.ExploreFrontierNote, blockedTargets: blockedTargets, skippedCandidates: skippedCandidates);
            }
        }
        string blocked = AIReportObs.RenderGoalBlocked(nextBlocked);
        if (!GoalBlockedFact.ValueEquals(S.BlockedFact, nextBlocked))
        {
            S.BlockedFact = nextBlocked;
            S.Blocked = blocked;
            long blkSeq = blocked != "" ? AITimelineSeq.Next() : 0;
            S.BlockedTimelineSeq = blkSeq;
            S.BlockedUnix = blkSeq > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0;
            if (blocked != "") AIBrain.ObserveExecution(blocked, notifyUpper: true, obsSeq: blkSeq, blockedKind: nextBlocked.Kind);
        }
        if (AIInventory.OwnsGoal(Goal) && blocked != "" && !AIInventory.GoalDone(server, player, out _)) Goal.note = blocked;
        return false;
    }

    public static bool CompletionPending(World server, Entity player, float now, out string pending)
    {
        pending = "";
        var completion = AIGoalKinds.Of(Goal.kind)?.Completion;
        if (!Goal.IsReal || (completion != GoalCompletion.Inventory && completion != GoalCompletion.Feature)) return false;
        pending = RefreshCompletion(server, player, now);
        return !CompletionObserved;
    }

    // 실행층 정비 ① 커밋 3 (design 1장 · 2장): the ① rules found the step blocked ('막힘' 후보) — the step ends not done, through
    // the same path as a chosen completion: the body run stops, the plan is held at the step (AIPlanner
    // OnGoalEnded) and the upper LLM is told once (goal_stalled: 진행 불가). Called by the step scripts' blocked ends (craft · farm · maintenance · gather).
    public const string BlockedWhy = "실행기 막힘";
    // kind: the ① rules' reason as a value (the result's class); againN / againWords: the same step and shortage blocked again within
    // 30 minutes (BlockRepeat: its count and words)
    public static void EndBlocked(World server, Entity player, float now, string why, StepWhy kind = StepWhy.None, int againN = 0, string againWords = null, bool moveBlocked = false, IReadOnlyList<string> relatedItems = null, bool hasFacilityAccessBlock = false, long directFailActId = 0, FacilityNoPathRef liveNoPath = default)
    {
        var x = EndIn(StepPath.ExecBlocked, why, BlockedWhy + ": " + why);
        var drop = AIInventory.DropFor(Goal);
        if (drop?.Confirmed > 0)
        {
            string summary = drop.Summary() + " · " + why;
            x.Detail = summary;
            x.EndWhy = summary;
        }
        AIPlayerSpikeMod.Log("GOAL ended not done (the ① rules found the step blocked): " + x.Detail);
        x.Why = kind; x.AgainN = againN; x.AgainWords = againWords;
        x.MoveBlocked = moveBlocked;
        x.HasFacilityAccessBlock = hasFacilityAccessBlock;
        x.DirectFailActId = directFailActId;
        x.LiveNoPath = liveNoPath;
        if (relatedItems != null && relatedItems.Count > 0) x.RelatedItems = new List<string>(relatedItems);
        EndGoal(server, player, now, x, EndOrder.ClearStopReport, "① 실행기: 단계 막힘(" + why + ")");
    }

    // The facts of the goal now for its end (its text, source and wire do, the plan step it ran: the words the report shows, the host
    // orders it was set with, its values), read before it is cleared
    public static StepEndIn EndIn(StepPath path, string detail, string endWhy)
        => new StepEndIn { Path = path, Step = Goal.Text, Source = Goal.source, GoalDo = AIGoalKinds.Of(Goal.kind)?.WireName, Where = Goal.where, Detail = detail, EndWhy = endWhy, DoneN = -1, GroundCut = -1, HeldCut = -1, FromGoal = true, GoalStep = Goal.stepText, GoalOrders = Goal.hostOrders, Ended = AIPlanner.EndedOf(Goal), GoalRev = AIBrain.GoalRevision, FailToken = AIExperience.CurrentFailToken(), ErrandFail = AIBase.ErrandFailedFor(Goal) ? AIBase.ErrandFailKind : ErrandFailKind.None };

    // A step or goal ends: its result is decided in one place (AIStepResult.Decide), the goal is cleared with it, the chosen body run
    // stops and the planner applies the result (AIPlanner.Settle: the plan goes on, holds or reports).
    public static void EndGoal(World server, Entity player, float now, StepEndIn x, EndOrder order, string stopReason)
    {
        if (x.Path == StepPath.Finished) { if (!AIFarm.AreaVerdictFor(Goal, ref x)) AIClearFloor.AreaVerdictFor(Goal, ref x); }
        if (x.Path == StepPath.Finished) AIGearSets.NoteHand(server, player, Goal);
        if (x.FromGoal && x.Path != StepPath.CannotStart && x.Path != StepPath.Orphaned) x.Done = EndingDone(server, player, Goal);
        var r = AIPlanner.DecideNow(x);
        ClearGoal(r.ToGoalEnd());
        if (order == EndOrder.ClearStopReport)
        {
            AIBody.Stop(server, player, now, stopReason, true);
            AIPlanner.Settle(server, player, r);
        }
        else
        {
            AIPlanner.Settle(server, player, r);
            AIBody.Stop(server, player, now, stopReason, true);
        }
        AIBrain.WakePendingBreach(server, player);
    }

    private static long EndingDone(World server, Entity player, AIGoal g)
    {
        if (g == null || !g.IsReal) return 0;
        try
        {
            if (AIInventory.OwnsGoal(g)) return Math.Max(0, AIInventory.MovedForGoal(g));
            if (g.kind == GoalKind.Maintenance) return AIMaintenance.UnusedSalvageDone();
            if (g.kind == GoalKind.Smelt)
            {
                AISmelt.StepProgressReadOnly(out int put, out int got);
                return Math.Max(0, g.mode == "take" ? got : put);
            }
            if (g.kind == GoalKind.Gather || g.kind == GoalKind.Craft)
            {
                if (AIGoalCount.Resolve(g.countIs, false) == AIGoalCount.Total) return 0;
                if (server != null && server.EntityManager.Exists(player) && StepProgressOf(server, player, g, out _, out long acq, out _, out _))
                    return Math.Max(0, acq);
                return 0;
            }
            return 0;
        }
        catch { return 0; }
    }
}

public enum EndOrder { ClearStopReport, ClearReportStop }

// Who set a goal: the AIGoal.source string as written ("host", "llm:<member>#<report>"). The rules are the ones
// the C# checks used (refactor S3); the experience record (AIExpCore) keeps its own copy because exp-sim links it alone.
public static class GoalSource
{
    public static bool IsHost(string source) => source == "host";
    public static bool IsLlm(string source) => (source ?? "").StartsWith("llm");
}

public struct GoalBuildFacts
{
    public bool InventorySelectionPending; // navigating a choice is not an observed execution blockage or completion
    public bool HasProgress, MoveScriptProgressing, InCombat, FrontierPending;
    public int ExploreOptions;
    public string ExploreFrontierNote, SkippedNote, PrepNote, GatherFacts, BlockNote;
    public List<string> BlockedTargets, SkippedCandidates;
}
