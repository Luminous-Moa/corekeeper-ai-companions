// AIBrain — non-combat reflex handling for GoalKind.None and shared idle/tidy waiting.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIBrain
{
    private static readonly (string Area, string WatchError, string Retry) NonePickWords =
        (" area=none", "none script: no-progress note failed", "무목표 스크립트 선택 버림(");

    private sealed class NoneScriptRun : StepPickRun<NoneIssueState>
    {
        public NoneScriptRun() : base(NonePickWords) { }
        public AICandidate Pick;
        public NoneRow Row;
        public NonePick Decision;
        public bool Pending;
        public int ObsIssueSeq;
        public int ActiveRun;
        public bool ReplacingSelf;
        public bool ReobserveAfterCombat;
        public float DeferReobserveAt = -1f;
        public int ConsecutiveErrors;
    }

    private static readonly Dictionary<string, NoneScriptRun> _nsRuns =
        new Dictionary<string, NoneScriptRun>(StringComparer.Ordinal);

    private static NoneScriptRun NsRun
    {
        get
        {
            string id = AIAgent.Cur?.Id ?? "";
            if (!_nsRuns.TryGetValue(id, out var r)) _nsRuns[id] = r = new NoneScriptRun();
            return r;
        }
    }

    private static NoneIssueState NsState(NoneScriptRun run)
    {
        if (run.St != null) return run.St;
        uint seed = (uint)Environment.TickCount ^ (uint)(AIAgent.Cur?.Id ?? "").GetHashCode() ^ 0x517CC1B7u;
        run.St = new NoneIssueState(seed);
        return run.St;
    }

    private static void ResetNoneScript()
    {
        string id = AIAgent.Cur?.Id ?? "";
        if (_csRuns.TryGetValue(id, out var wait))
        {
            wait.IdleRetryAt = -1f;
            wait.IdleReflexRun = 0;
            wait.ReflexSt?.ClearCommit();
        }
        if (!_nsRuns.TryGetValue(id, out var run)) return;
        run.Pending = false;
        run.Pick = null;
        run.Row = null;
        run.Decision = null;
        run.ActiveRun = 0;
        run.ReplacingSelf = false;
        run.ReobserveAfterCombat = false;
        run.DeferReobserveAt = -1f;
        run.ConsecutiveErrors = 0;
        run.St?.ClearCommit();
    }

    internal static void NoteNoneReobserveAfterCombat()
    {
        if (Goal.kind == GoalKind.None) NsRun.ReobserveAfterCombat = true;
    }

    internal static bool NoneIssueInCharge => Goal.kind == GoalKind.None && !IdleInCharge
        && !AICombatChoices.On && !S._inCombat
        && !AITestControl.Held;

    private static void NoneRowPos(AICandidate c, out bool has, out int2 pt)
    {
        if (c.kind == "edgerepair")
        {
            if (c.tiles != null && c.tiles.Count > 0) { has = true; pt = c.tiles[0]; return; }
            has = c.hasTile; pt = c.tile; return;
        }
        if ((c.kind == "place" && c.edgeRole == EdgeCandidateRole.DoorRepair) || c.kind == "grave")
        {
            has = true; pt = c.tile; return;
        }
        has = c.hasTile; pt = c.tile;
    }

    private static void BuildNoneRowsAndFacts(World server, Entity player, float now, AIObservation o, List<AICandidate> cands,
        out List<NoneRow> rows, out NoneFacts facts)
    {
        var P = NoneScriptParams.For(AIPlanner.StepParamsFor(AIAgent.Cur?.Id));
        rows = new List<NoneRow>(cands.Count);
        foreach (var c in cands)
        {
            NoneRowPos(c, out bool hasPos, out int2 pos);
            bool edgeRepair = c.kind == "edgerepair" || (c.kind == "place" && c.edgeRole == EdgeCandidateRole.DoorRepair);
            bool edgeOutside = c.key != null && c.key.EndsWith(":out", StringComparison.Ordinal);
            bool ownGrave = c.kind == "grave";
            var r = new NoneRow
            {
                Kind = c.kind ?? "",
                Key = c.key ?? "",
                ExKey = c.key ?? "",
                Heal = c.kind == "eat" && c.combatHeal,
                Dist = hasPos ? math.distance(o.pos.xz, (float2)pos) : 0f,
                EdgeRepair = edgeRepair,
                EdgeOutside = edgeOutside,
                OwnGrave = ownGrave,
            };
            if (c.kind != "eat" && c.kind != "continue" && c.kind != "wait" && c.kind != "retreat" && c.kind != "away")
                AIApproachRules.RowEnemies(hasPos, pos, o, P.DangerTiles, out r.EnemyDist, out r.OneHitEnemy);
            if (r.EnemyDist >= 0f) r.InBase = AIWayLayer.Memory.Home(pos.x, pos.y);
            rows.Add(r);
        }
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        facts = new NoneFacts
        {
            Now = now,
            X = o.pos.x,
            Y = o.pos.z,
            Hp = o.health,
            MaxHp = o.maxHealth,
            Hunger = o.hunger,
            RunningKey = cur?.Key ?? "",
            ReplanPending = AIPlanner.ReplanPending,
        };
        StepFoodFill(server, player, o, cands, rows, facts);
        AIApproachRules.FillStepEnemies(o, facts, P);
    }

    private static bool NoneScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = NsRun;
        int obsSeq = prepared.IssueSeq;
        int pickRev = prepared.GoalRevision;
        return NoneReflexFlow.RunNonePickSealed(
            ref run.ConsecutiveErrors,
            now,
            () => NoneScriptPick(server, player, now, prepared, o, cands),
            () =>
            {
                ClearUnappliedCommit(run.St, run.Pick, run.Pending);
                run.Pending = false;
                run.Pick = null;
                run.Row = null;
                run.Decision = null;
            },
            retryAt =>
            {
                _retryAt = retryAt;
                _needCall = true;
                _needReason = "무목표 스크립트 예외 뒤 재관측";
            },
            () =>
            {
                ConsumeNoneIssue(obsSeq, pickRev);
                if (pickRev == Revision && S._issueSeq == obsSeq)
                {
                    run.ReobserveAfterCombat = false;
                    run.DeferReobserveAt = -1f;
                    _needCall = false;
                    S.AskedExecutionRevision = S.ExecutionRevision;
                }
            },
            (n, e) => AIPlayerSpikeMod.LogError($"SCRIPT none pick failed ({n})", e));
    }

    private static void NoneScriptPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = NsRun;
        run.DeferReobserveAt = -1f;
        var st = NsState(run);
        BuildNoneRowsAndFacts(server, player, now, o, cands, out var rows, out var f);
        var d = st.Decide(rows, f, NoneScriptParams.For(AIPlanner.StepParamsFor(AIAgent.Cur?.Id)));
        float prepMs = RecordScriptDecision(now, prepared, o, cands);
        run.Pick = d.Index >= 0 && d.Index < cands.Count ? cands[d.Index] : null;
        run.Row = d.Index >= 0 && d.Index < rows.Count ? rows[d.Index] : null;
        run.Decision = d;
        run.Pending = true;
        run.Id = _reqId;
        run.Rev = prepared.GoalRevision;
        run.ObsIssueSeq = prepared.IssueSeq;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} pick={(run.Pick != null ? $"[{run.Pick.kind} {run.Pick.key}]" : "[none]")} tier={(d.Tier == "" ? "-" : d.Tier)} why='{d.Why}' excluded={st.ExcludedCount(now)} trigger='{Trim(prepared?.Trigger ?? "", 80)}' choices={cands.Count} hp={o.health}/{o.maxHealth} hunger={o.hunger} running={(cur != null ? cur.Key : "-")} prep={prepMs:F1}ms area=none");
    }

    private static void ConsumeNoneIssue(int obsIssueSeq, int pickRev)
    {
        if (Goal.kind != GoalKind.None) return;
        if (pickRev == Revision && S._issueSeq == obsIssueSeq)
        {
            if (_issuePending && AIEdge.PlanActive) AIEdge.WithPendingBreach("");
            _issuePending = false;
            S._needBreach = false;
            S._needEmergency = false;
        }
        else
        {
            _needCall = true;
        }
    }

    private static void ConfirmNoneSkillStarted(NoneScriptRun run, AICandidate c, string exKey, int prevRun, int obsSeq, int pickRev, float now)
    {
        var after = AIBody.Current;
        if (after != null && after.Status == SkillStatus.Running && (after.Run != prevRun || after.Key == c.key))
        {
            run.ActiveRun = after.Run;
            ConsumeNoneIssue(obsSeq, pickRev);
            return;
        }
        if (run.St != null)
        {
            if (c != null && c.kind == "eat") run.St.RollbackUnappliedEat(c.key);
            if (c != null && c.kind == "eat" && after is EatSkill cdEs && cdEs.FailedByCooldown)
                run.St.ClearCommit();
            else
                run.St.Leave(exKey, 5f, "시작 거절", now);
        }
        _needCall = true;
        _needReason = "무목표 스크립트 시작 거절 재관측";
    }

    private static void OnNoneSkillApplied(AICandidate c, int prevRun, int obsSeq, int pickRev, float now)
    {
        ConfirmNoneSkillStarted(NsRun, c, c?.key ?? "", prevRun, obsSeq, pickRev, now);
    }

    private static void NoneScriptApply(World server, Entity player, float now)
    {
        if (!_nsRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) || !run.Pending) return;
        run.Pending = false;
        var c = run.Pick;
        var d = run.Decision;
        var row = run.Row;
        run.Pick = null;
        run.Row = null;
        run.Decision = null;
        if (d == null || run.Rev != Revision || !NoneIssueInCharge || StepScriptBlockedByCombat)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (no longer in charge before apply) area=none");
            if (!StepScriptBlockedByCombat && !S._inCombat && Goal.kind == GoalKind.None && _issuePending)
            {
                _needCall = true;
                _needReason = "무목표 스크립트 선택 버림(상태가 바뀜)";
            }
            return;
        }
        if (d.DeferSeconds > 0f && !d.ClearIssue)
        {
            if (d.Rule == StepScriptState.RuleDangerWait) StopSkillForDangerWait(server, player, now);
            NoneReflexFlow.ApplyNoneDefer(now, d.DeferSeconds, run.ObsIssueSeq, run.Rev, S._issueSeq, Revision,
                ref run.DeferReobserveAt,
                () => ConsumeNoneIssue(run.ObsIssueSeq, run.Rev),
                () =>
                {
                    _needCall = false;
                    S.AskedExecutionRevision = S.ExecutionRevision;
                },
                () => _needCall = true);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT rule={d.Rule} defer={d.DeferSeconds:F1}s ({d.Why}) area=none");
            return;
        }
        if (d.ClearIssue || c == null)
        {
            ConsumeNoneIssue(run.ObsIssueSeq, run.Rev);
            if (run.Rev == Revision && S._issueSeq == run.ObsIssueSeq)
            {
                run.ReobserveAfterCombat = false;
                run.DeferReobserveAt = -1f;
                _needCall = false;
                S.AskedExecutionRevision = S.ExecutionRevision;
            }
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT rule={d.Rule} (no-goal issue settled) area=none");
            return;
        }
        if (!run.Recheck(server, player, now, c, row)) return;
        var before = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        int prevRun = before?.Run ?? 0;
        bool replacing = before != null && c.kind != "continue" && c.key != before.Key;
        if (replacing) run.ReplacingSelf = true;
        AnswerOutcome outc;
        try { outc = ApplyOrHold(server, player, now, c, run.ResultLine(c, d.Rule)); }
        finally { run.ReplacingSelf = false; }
        if (outc == AnswerOutcome.StaleContinue) return;
        if (outc == AnswerOutcome.Hold)
        {
            S._heldFromNone = true;
            S._heldNoneObsSeq = run.ObsIssueSeq;
            S._heldNoneRev = run.Rev;
            return;
        }
        if (outc == AnswerOutcome.Continue)
        {
            if (before != null) run.ActiveRun = before.Run;
            ConsumeNoneIssue(run.ObsIssueSeq, run.Rev);
            return;
        }
        if (outc == AnswerOutcome.ApplyNow)
        {
            ConfirmNoneSkillStarted(run, c, row?.ExKey ?? c.key ?? "", prevRun, run.ObsIssueSeq, run.Rev, now);
        }
    }

    private static void NoneScriptFrame(World server, Entity player, float now, bool running)
    {
        if (!_nsRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)) return;
        if (Goal.kind != GoalKind.None)
        {
            run.ReobserveAfterCombat = false;
            run.DeferReobserveAt = -1f;
            run.ActiveRun = 0;
            return;
        }
        if (run.ReobserveAfterCombat && NoneIssueInCharge && !running)
        {
            run.ReobserveAfterCombat = false;
            run.DeferReobserveAt = -1f;
            if (!_issuePending) _needReason = "무목표: 전투 뒤 남은 할 일 확인";
            WakeNoneIssue();
            return;
        }
        NoneReflexFlow.TickNoneDeferFrame(now, NoneIssueInCharge, running, ref run.DeferReobserveAt, () =>
        {
            if (!_issuePending) _needReason = "무목표: 간격·회복 뒤 남은 반응 재관측";
            WakeNoneIssue();
        });
    }

    private static void NoneScriptEnded(AISkill s, float now)
    {
        if (s == null || !_nsRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)) return;
        if (run.ActiveRun <= 0 || s.Run != run.ActiveRun) return;
        run.ActiveRun = 0;
        int endStatus = s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2;
        if (s is EatSkill es)
        {
            if (!es.Consumed) run.St?.RollbackUnappliedEat(s.Key);
            else run.St?.ClearEatCommit();
        }
        try { if (run.St != null) run.St.NoteEnd(s.Key, endStatus, s.End == SkillEnd.Down, now, NoneScriptParams.For(AIPlanner.StepParamsFor(AIAgent.Cur?.Id))); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("none script: end note failed", e); }
        if (run.ReplacingSelf) return;
        if (Goal.kind != GoalKind.None || s.End == SkillEnd.Down)
        {
            run.ReobserveAfterCombat = false;
            return;
        }
        if (run.ReobserveAfterCombat || AICombatChoices.On || S._inCombat)
        {
            run.ReobserveAfterCombat = true;
            return;
        }
        if (!IdleInCharge && !AITestControl.Held)
        {
            if (!_issuePending) _needReason = "무목표: 반응 뒤 남은 할 일 확인";
            WakeNoneIssue();
        }
    }

    private static bool NoneScriptDropPick(string why)
    {
        if (!_nsRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var n) || !(n.Pending || n.Pick != null)) return false;
        var pick = n.Pick;
        n.Pending = false;
        n.Pick = null;
        n.Row = null;
        n.Decision = null;
        ClearUnappliedCommit(n.St, pick);
        AIPlayerSpikeMod.Log($"SCRIPT pick dropped ({why}) area=none");
        return true;
    }

    private static bool TryBuildIdleReflex(World server, Entity player, float now, Preparation prepared, AIObservation o,
        List<AICandidate> cands)
    {
        try
        {
            var run = CsRun;
            if (run.ReflexSt == null)
            {
                uint seed = (uint)Environment.TickCount ^ (uint)(AIAgent.Cur?.Id ?? "").GetHashCode() ^ 0x6C8E9CF5u;
                run.ReflexSt = new NoneIssueState(seed);
            }
            BuildNoneRowsAndFacts(server, player, now, o, cands, out var rows, out var f);
            var pick = run.ReflexSt.DecideReflex(rows, f, NoneScriptParams.For(AIPlanner.StepParamsFor(AIAgent.Cur?.Id)));
            if (pick == null || pick.Index < 0 || pick.Index >= cands.Count) return false;
            var d = new IdleDecision { Action = "reflex", Row = pick.Index, Item = pick.Rule };
            RecordScriptDecision(now, prepared, o, cands);
            run.Pick = cands[pick.Index];
            run.Row = null;
            run.Decision = null;
            run.IdleD = d;
            run.Pending = true;
            run.Id = _reqId;
            run.Rev = prepared.GoalRevision;
            AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={pick.Rule} pick=[{run.Pick.kind} {run.Pick.key}] why='{pick.Why}' area=idle-reflex");
            return true;
        }
        catch (Exception e)
        {
            var run = CsRun;
            if (run.Pending || run.Pick != null) ClearCraftPick(run);
            else ClearUnappliedCommit(run.ReflexSt, null, pending: false);
            AIPlayerSpikeMod.LogError("SCRIPT idle reflex failed; continuing idle work", e);
            return false;
        }
    }
}
