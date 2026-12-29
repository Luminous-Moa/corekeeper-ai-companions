// Maintenance step script wiring (StepArea("maintenance"), Core/AIMaintenanceScript.cs) and auto-exit flush.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    public const float MaintenanceScriptHeartbeatSeconds = 5f;

    private static readonly (string Area, string WatchError, string Retry) MaintPickWords =
        (" area=maintenance", "maintenance script: no-progress note failed", "정비 규칙 선택 버림(");

    internal sealed class MaintRowMeta
    {
        public MaintRole Role;
        public string StationWhere = "";
        public int TargetSlot = -1;
    }

    internal sealed class MaintBuildBox
    {
        public bool LoadFailed;
        public string LoadError = "";
        public int SuppliedActionCount;
        public readonly HashSet<string> SuppliedMaintKeys = new HashSet<string>(StringComparer.Ordinal);
        public readonly Dictionary<string, MaintRowMeta> MetaByKey = new Dictionary<string, MaintRowMeta>(StringComparer.Ordinal);
        public readonly List<AICandidate> LateDigs = new List<AICandidate>();
        public bool PostedWaiting;
        public bool UpgradePendingHold;
        public string UpgradePendingWhy = "";
        public string UpgradePendingItem = "";
        public bool AllSkippedFull;
        public bool ReadFailed;
        public int ReadFailCount;
        public bool BlockedNow;
        public bool UnconfirmedLimitBlocked;
        public string BlockedWhy = "";
        public StepWhy BlockedKind;
        public bool MoveBlocked;
        public ChestBlock ScrapFailure;
        public string ScrapFailureItem = AIRepairFacts.ScrapItemName;
        public List<string> RelatedItems;
    }

    private sealed class MaintenanceScriptRun : StepPickRun<MaintenanceScriptState>
    {
        public MaintenanceScriptRun() : base(MaintPickWords) { }
        public int GoalRev = -1;
        public AICandidate Pick;
        public MaintPick Decision;
        public MaintRow Row;
        public MaintRowMeta Meta;
        public MaintBuildBox Box;
        public bool Pending;
        public bool StatsLoggedEnd;
        public float Standing, LastFrame = -1f, LastStats = -1f;
        public float RetryUntil;
    }

    private static readonly Dictionary<string, MaintenanceScriptRun> _mtsRuns = new Dictionary<string, MaintenanceScriptRun>(StringComparer.Ordinal);
    private static readonly bool _mtsCombatInit = MaintenanceScriptListenCombat();
    private static bool MaintenanceScriptListenCombat()
    {
        AICombatEvents.Taken += t => MaintenanceScriptCombatAway(t.Member);
        AICombatEvents.Released += r => MaintenanceScriptCombatAway(r.Member);
        return true;
    }
    private static void MaintenanceScriptCombatAway(string member)
    {
        ClearMaintenanceRetry(member);
        if (_mtsRuns.TryGetValue(member ?? "", out var r) && r.St != null) r.St.Away();
    }

    private static MaintenanceScriptRun MtsRun
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_mtsRuns.TryGetValue(id, out var r)) _mtsRuns[id] = r = new MaintenanceScriptRun();
            return r;
        }
    }

    internal static bool MaintenanceScriptGoal => Goal.IsReal && MaintenanceStepRules.It.Owns(Goal.kind);
    internal static bool MaintenanceScriptOwnsCandidates => MaintenanceScriptGoal && !AITestControl.Held;
    internal static bool MaintenanceScriptInCharge => MaintenanceScriptOwnsCandidates && !DestApproachOn && !AICombatChoices.On && !S._inCombat;

    private static void ClearMaintenanceRetry(string memberId = null)
    {
        string id = memberId ?? AIAgent.Cur?.Id ?? "";
        if (_mtsRuns.TryGetValue(id, out var run)) ClearRetryUntil(id, ref run.RetryUntil);
    }

    internal static void MaintenanceScriptOnGoalEnded(float now)
    {
        if (AIAgent.Cur == null) return;
        ClearMaintenanceRetry();
        AIMaintenance.OnGoalEnded();
        if (!_mtsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return;
        if (run.St != null && !run.StatsLoggedEnd)
            MaintenanceScriptStats(run, now, "end");
    }

    private static MaintenanceScriptState MtsState(MaintenanceScriptRun run, float now)
    {
        int rev = AIGoals.GoalRevision;
        if (run.St != null && run.GoalRev == rev) return run.St;
        if (run.St != null && !run.StatsLoggedEnd) MaintenanceScriptStats(run, now, "end");
        uint seed = run.St != null ? run.St.Seed * 1664525u + 1013904223u : (uint)Environment.TickCount ^ (uint)(AIAgent.Cur.Id ?? "").GetHashCode() ^ 0x61C88647u;
        run.St = new MaintenanceScriptState(seed);
        run.GoalRev = rev;
        run.Standing = 0f;
        run.LastStats = now;
        run.StatsLoggedEnd = false;
        run.Pending = false;
        run.Pick = null;
        run.Row = null;
        run.Meta = null;
        run.Box = null;
        run.Decision = null;
        run.RetryUntil = 0f;
        AIPlayerSpikeMod.Log($"SCRIPT maintenance rules in charge of goal '{Goal.Text}' (rev {rev}); seed={run.St.Seed} area=maintenance");
        return run.St;
    }

    private static void MaintenanceScriptStats(MaintenanceScriptRun run, float now, string why)
    {
        if (run.St == null || run.St.Decisions == 0) return;
        if (why == "end") run.StatsLoggedEnd = true;
        run.LastStats = now;
        AIPlayerSpikeMod.Log($"SCRIPT-STATS ({why}) goal rev {run.GoalRev}: {run.St.StatsText(run.Standing, 0)}; excluded now {run.St.ExcludedCount(now)} area=maintenance");
    }

    private static bool IsMaintWorkSkill(AISkill cur)
        => cur is MaintenanceStationSkill
            || (cur is InventorySkill inv && ((inv.ErrandMode == "errand_take" && AIMaintenance.IsFetchItem(inv.ErrandItem)) || inv.IsSalvageTake));

    private static bool IsRunningMaintWorkSkill()
    {
        var cur = AIBody.Current;
        return cur != null && cur.Status == SkillStatus.Running && IsMaintWorkSkill(cur);
    }

    // A maintenance request or an errand for its materials runs now.
    internal static bool MaintWorkRunning => IsRunningMaintWorkSkill();

    // Registers the maintenance area into AIDestApproach via the partial hook without modifying AIBrain.DestApproach.cs.
    static partial void RegisterExtraDestApproachAreas()
    {
        RegisterMaintenanceDestApproachArea();
    }

    private static void RegisterMaintenanceDestApproachArea()
    {
        RegisterDestApproachArea(new DestApproachArea
        {
            Id = "maintenance",
            OwnsGoal = () => MaintenanceScriptGoal,
            Probe = MaintenanceDestApproachProbe,
            OnHandback = MaintenanceDestApproachOnHandback,
            OnBlocked = MaintenanceScriptBlockFromApproach,
        });
    }

    private static DestApproachProbe MaintenanceDestApproachProbe(World server, Entity player, AIObservation o, string stickyTargetKey)
    {
        if (!MaintenanceScriptGoal || Goal.byCode || Goal.mode == "recover" || IsRunningMaintWorkSkill())
            return default;
        return AIMaintenance.ProbeDestApproach(server, player, o, Goal, stickyTargetKey, IsDestApproachExhausted);
    }

    private static void MaintenanceDestApproachOnHandback(World server, Entity player, DestApproachProbe probe)
    {
        _needCall = true;
        _needReason = "정비 시설 접근 완료 — 정비 다시 살핌";
    }

    internal static void MaintenanceScriptBlockFromApproach(World server, Entity player, float now, DestApproachBlock block)
    {
        var run = MtsRun;
        string fullWhy = block.Why ?? "";
        try
        {
            string partial = AIMaintenance.PartialDoneSummary();
            if (!string.IsNullOrEmpty(partial)) fullWhy = partial + ", " + fullWhy;
            string alt = AIMaintenance.AlternativeStationNote(server, player, Goal?.mode ?? "", block.TargetKey ?? "");
            if (!string.IsNullOrEmpty(alt)) fullWhy += ". " + alt;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance script: approach block facts failed", e); }

        var relRaw = new List<string>();
        if (!string.IsNullOrEmpty(block.StationId)) relRaw.Add(block.StationId);
        var rel = AIStepResult.CleanRelatedItems(relRaw);

        string shortItem = rel != null && rel.Count > 0 ? rel[0] : "";
        int againN = AIPlanner.BlockedAgain(shortItem, now);
        string again = BlockRepeat.Phrase(againN);
        AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{fullWhy}{(again != null ? " · " + again : "")}' recheck=dest-approach area=maintenance");
        MaintenanceScriptStats(run, now, "end");
        bool facilityAccess = AIFacilityAct.Act(Goal.kind, Goal.mode) != "" && Goal.whereExplicit && !Goal.byCode && Goal.where == block.TargetKey
            && WayNotes.WhereTile(Goal.where, out int bx, out int by) && bx == block.X && by == block.Y
            && (block.WorkWay.id == 0 || (block.WorkWay.x == bx && block.WorkWay.y == by));
        long directActId = 0;
        FacilityNoPathRef liveNoPath = default;
        if (facilityAccess)
        {
            var effectiveWay = AIActLog.EffectiveFacilityWay(server, player, Goal, block.WorkWay);
            long recordedId = AIActLog.FacilityBlockedId(server, player, Goal, fullWhy, effectiveWay);
            if (effectiveWay.id > 0)
            {
                AIExperience.NoteFacilityNoPath(Goal, effectiveWay, recordedId);
                if (recordedId > 0) directActId = recordedId;
            }
            else if (!block.NoPathJudged && block.WorkWay.id == 0)
            {
                AIExperience.TryFindLiveFacilityNoPath(Goal, server, player, now, out liveNoPath);
            }
        }
        AIGoals.EndBlocked(server, player, now, fullWhy, StepWhy.Stalled, againN, again, moveBlocked: true, relatedItems: rel,
            hasFacilityAccessBlock: facilityAccess, directFailActId: directActId, liveNoPath: liveNoPath);
    }

    // that row of this maintenance goal rests now (it failed a moment ago)
    internal static bool MaintenanceRowRests(string key, float now)
        => _mtsRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) && run.St != null && run.GoalRev == AIGoals.GoalRevision && run.St.Excluded(key, now);

    // The chest errand of this maintenance goal that failed last (null: none); item: what it went for.
    internal static ChestBlock LastScrapFailure(out string item)
    {
        item = "";
        var run = MtsRun;
        if (run.GoalRev != AIGoals.GoalRevision || !AIBase.ErrandFailedFor(Goal)
            || AIBase.ErrandFailKey != run.St?.LastDiscardOrFailKey
            || AIBase.ErrandFailMode != "errand_take" || Goal.from != "unused" && !AIMaintenance.IsFetchItem(AIBase.ErrandFailItem)) return null;
        item = AIBase.ErrandFailItem.ToString();
        var t = AIBase.ErrandFailTile;
        return ChestBlock.FromErrand(AIBase.ErrandFailKind,
            AIStockWords.TriedChestWords(t.x, t.y, item, false, AIBase.ErrandFailWords, AIBase.ErrandFailKind));
    }

    // StepArea("maintenance").Load: runs after InventoryChoiceSurface; seals Load exceptions into MaintBuildBox.
    private static void MaintenanceScriptLoad(World server, Entity player, AIObservation o, CandBuild b, List<AICandidate> candidates)
    {
        if (b == null || !MaintenanceScriptInCharge) return;
        var box = new MaintBuildBox();
        if (_buildingJob != null) _buildingJob.MaintBox = box;
        try
        {
            var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
            AIMaintenance.ScriptLoadCandidates(server, player, o, cur?.Key ?? "", Goal, box, candidates);
        }
        catch (Exception e)
        {
            box.LoadFailed = true;
            box.LoadError = e.GetType().Name + ": " + e.Message;
            AIPlayerSpikeMod.LogError("maintenance script: load failed", e);
        }
    }

    // Clears the retry when not in charge and tracks standing stats while in charge.
    private static void MaintenanceScriptFrame(World server, Entity player, float now, bool running)
    {
        var run = MtsRun;
        float dt = run.LastFrame < 0f ? 0f : math.min(0.5f, now - run.LastFrame);
        run.LastFrame = now;

        if (!MaintenanceScriptInCharge)
        {
            ClearMaintenanceRetry();
            if (run.St != null) run.St.Away();
            return;
        }

        if (run.St == null) return;
        if (!running) run.Standing += dt;
        if (run.GoalRev == AIGoals.GoalRevision && now - run.LastStats >= 60f) MaintenanceScriptStats(run, now, "60s");
    }

    private static void MaintenanceScriptEnded(AISkill s, float now)
    {
        if (s == null || AIAgent.Cur == null) return;
        if (!_mtsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return;
        if (!MaintenanceScriptGoal || string.IsNullOrEmpty(s.Key) || run.St == null || run.GoalRev != AIGoals.GoalRevision) return;

        if (s is EatSkill mtEs)
        {
            if (!mtEs.Consumed) run.St.RollbackUnappliedEat(s.Key);
            else run.St.ClearEatCommit();
            if (mtEs.FailedByCooldown) { run.St.ClearCommit(); return; }
        }
        int endStatus = s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2;
        bool walkFailure = s.Walk?.Owns(s.Reason) == true;
        try { run.St.NoteEnd(s.Key, endStatus, s.Reason, now, MaintenanceScriptParams.For(AIAgent.Cur.Id), walkFailure); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance script: end note failed", e); }

        if (s is MaintenanceStationSkill && s.Status == SkillStatus.Done && s is ILifeResult lr && lr.ConfirmedWork > 0)
        {
            string pinned = AIMaintenance.ActivePinnedWhere();
            if (!string.IsNullOrEmpty(pinned)) NotifyDestApproachProgress(pinned);
        }
    }

    // Single decision point: never returns false — errors and empty builds resolve to StandRetry or Block.
    private static bool MaintenanceScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        try
        {
            MaintenanceScriptPick(server, player, now, prepared, o, cands);
            return true;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("SCRIPT maintenance pick failed", e);
            HandleMaintenanceScriptError(now, prepared, o, cands, e.GetType().Name + ": " + e.Message);
            return true;
        }
    }

    private static void HandleMaintenanceScriptError(float now, Preparation prepared, AIObservation o, List<AICandidate> cands, string err)
    {
        var run = MtsRun;
        var st = MtsState(run, now);
        var P = MaintenanceScriptParams.For(AIAgent.Cur.Id);
        st.ConsecutiveErrors++;
        MaintPick d;
        if (st.ConsecutiveErrors >= P.MaxConsecutiveErrors)
        {
            d = new MaintPick
            {
                Index = -1,
                Kind = MaintPickKind.Block,
                Rule = "M-내부오류막힘",
                Why = "정비 규칙 내부 오류 반복: " + err,
                BlockedWhy = "정비 규칙 내부 오류: " + err,
                BlockedKind = StepWhy.Stalled,
                Seed = st.Seed,
            };
        }
        else
        {
            d = new MaintPick
            {
                Index = -1,
                Kind = MaintPickKind.StandRetry,
                RetrySeconds = 2f,
                Rule = "M-오류재시도",
                Why = "정비 규칙 내부 오류 복구 대기(" + st.ConsecutiveErrors + "/" + P.MaxConsecutiveErrors + ")",
                Seed = st.Seed,
            };
        }
        RecordScriptDecision(now, prepared, o, cands);
        run.Pick = null;
        run.Row = null;
        run.Meta = null;
        run.Box = prepared?.MaintBox;
        run.Decision = d;
        run.Pending = true;
        run.Id = _reqId;
        run.Rev = Revision;
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} pick=[none] why='{d.Why}' area=maintenance");
    }

    private static void MaintenanceScriptPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = MtsRun;
        var st = MtsState(run, now);
        var P = MaintenanceScriptParams.For(AIAgent.Cur.Id);
        var box = prepared?.MaintBox;

        if (box != null && box.LoadFailed)
        {
            HandleMaintenanceScriptError(now, prepared, o, cands, box.LoadError);
            return;
        }

        var rows = new List<MaintRow>(cands != null ? cands.Count : 0);
        var metas = new List<MaintRowMeta>(cands != null ? cands.Count : 0);
        int survivingMaintRows = 0;
        if (cands != null)
        {
            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i];
                MaintRowMeta meta = null;
                if (box != null && !string.IsNullOrEmpty(c.key)) box.MetaByKey.TryGetValue(c.key, out meta);
                var r = new MaintRow
                {
                    Kind = c.kind ?? "",
                    Key = c.key ?? "",
                    ExKey = c.key ?? "",
                    Heal = c.kind == "eat" && c.combatHeal,
                    Dist = c.hasTile ? math.distance(o.pos.xz, (float2)c.tile) : 0f,
                    Role = meta != null ? meta.Role : MaintRole.None,
                    StationWhere = meta != null ? meta.StationWhere : "",
                    TargetSlot = meta != null ? meta.TargetSlot : -1,
                };
                if (box != null && box.SuppliedMaintKeys.Contains(r.Key)) survivingMaintRows++;
                if (c.kind != "eat" && c.kind != "continue" && c.kind != "wait" && c.kind != "retreat" && c.kind != "away")
                    AIApproachRules.RowEnemies(c.hasTile, c.tile, o, P.DangerTiles, out r.EnemyDist, out r.OneHitEnemy);
                rows.Add(r);
                metas.Add(meta);
            }
        }

        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        bool minimal = box == null;

        string slotsKey = Goal.slots != null && Goal.slots.Length > 0 ? string.Join(",", Goal.slots) : "";
        var f = new MaintScriptFacts
        {
            Now = now,
            X = o.pos.x,
            Y = o.pos.z,
            Hp = o.health,
            MaxHp = o.maxHealth,
            Hunger = o.hunger,
            RunningKey = cur?.Key ?? "",
            ReplanPending = AIPlanner.ReplanPending,
            StepKey = $"maintenance:{AIGoals.GoalRevision}:{Goal.mode}:{Goal.item}:{Goal.slot}:{slotsKey}:{(Goal.all ? "1" : "0")}:{Goal.from}:{Goal.where}",
            Mode = Goal.mode ?? "",
            NamedStationWhere = Goal.whereExplicit && !Goal.byCode ? (Goal.where ?? "") : "",
            Running = cur != null,
            RunningMaintWork = IsRunningMaintWorkSkill(),
            MinimalBuild = minimal,
            PostedWaiting = box != null && box.PostedWaiting,
            UpgradePendingHold = box != null && box.UpgradePendingHold,
            UpgradePendingWhy = box?.UpgradePendingWhy ?? "",
            UpgradePendingItem = box?.UpgradePendingItem ?? "",
            AllSkippedFull = box != null && box.AllSkippedFull,
            ReadFailed = box != null && box.ReadFailed,
            ReadFailCount = box?.ReadFailCount ?? 0,
            BlockedNow = box != null && box.BlockedNow,
            UnconfirmedLimitBlocked = box != null && box.UnconfirmedLimitBlocked,
            BlockedWhy = box?.BlockedWhy ?? "",
            BlockedKind = box != null ? box.BlockedKind : StepWhy.None,
            MoveBlocked = box != null && box.MoveBlocked,
            ScrapFailure = box?.ScrapFailure,
            ScrapFailureItem = box?.ScrapFailureItem ?? AIRepairFacts.ScrapItemName,
            RelatedItems = box?.RelatedItems,
            CheckDoneDeferred = IsCheckDoneDeferred(server, player, o.health),
            FilteredAllRows = box != null && box.SuppliedMaintKeys.Count > 0 && survivingMaintRows == 0,
            ConfirmedCount = AIMaintenance.ConfirmedRepairCount(),
        };

        StepFoodFill(server, player, o, cands, rows, f);
        AIApproachRules.FillStepEnemies(o, f, P);

        if (!minimal)
        {
            if (AIMaintenance.GoalDone(server, player, out var doneFact))
            {
                f.GoalDoneNow = true;
                f.GoalDoneFact = doneFact;
            }
            else if (AIMaintenance.SalvageUnconfirmed(server, player, Goal, out _))
            {
                f.SalvageUnconfirmed = true;
            }
        }

        var d = st.Decide(rows, f, P);
        st.ConsecutiveErrors = 0;

        float prepMs = RecordScriptDecision(now, prepared, o, cands, minimal ? "정비 규칙: 최소 빌드 후 다시 살핌" : null);
        run.Pick = d.Index >= 0 && cands != null && d.Index < cands.Count ? cands[d.Index] : null;
        run.Row = d.Index >= 0 && d.Index < rows.Count ? rows[d.Index] : null;
        run.Meta = d.Index >= 0 && d.Index < metas.Count ? metas[d.Index] : null;
        run.Box = box;
        run.Decision = d;
        run.Pending = true;
        run.Id = _reqId;
        run.Rev = Revision;

        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} kind={d.Kind} pick={(run.Pick != null ? $"[{run.Pick.kind} {run.Pick.key}]" : "[none]")} tier={(d.Tier == "" ? "-" : d.Tier)} why='{d.Why}' choices={(cands?.Count ?? 0)} hp={o.health}/{o.maxHealth} hunger={o.hunger} running={(cur != null ? cur.Key : "-")} prep={AIFmt.F(prepMs, 1)}ms area=maintenance");
    }

    private static void MaintenanceScriptApply(World server, Entity player, float now)
    {
        if (!_mtsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || !run.Pending) return;
        run.Pending = false;
        var c = run.Pick;
        var d = run.Decision;
        var row = run.Row;
        run.Pick = null; run.Row = null; run.Meta = null; run.Box = null;

        if (run.Rev != Revision || !MaintenanceScriptGoal)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (goal changed before apply) area=maintenance");
            _needCall = true; _needReason = "정비 규칙 선택 버림(목표가 바뀜)";
            return;
        }
        if (!MaintenanceScriptInCharge || StepScriptBlockedByCombat)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (no longer in charge before apply) area=maintenance");
            if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "정비 규칙 선택 버림(상태가 바뀜)"; }
            return;
        }

        if (d.Kind == MaintPickKind.StandRetry)
        {
            if (d.Rule == StepScriptState.RuleDangerWait) StopSkillForDangerWait(server, player, now);
            float retrySec = d.RetrySeconds > 0f ? d.RetrySeconds : MaintenanceScriptParams.Default.RetrySeconds;
            run.RetryUntil = now + retrySec;
            _retryAt = run.RetryUntil;
            _needCall = true;
            _needReason = "정비 규칙: " + (string.IsNullOrEmpty(d.Why) ? "잠시 뒤 다시 살핌" : d.Why);
            return;
        }

        if (d.Kind == MaintPickKind.TriggerCheckDone)
        {
            AIGoals.CheckSoon();
            if (AIGoals.CheckDone(server, player, now))
            {
                MaintenanceScriptStats(run, now, "end");
                return;
            }
            run.RetryUntil = now + 1f;
            _retryAt = run.RetryUntil;
            _needCall = true;
            _needReason = "정비 규칙: 완료 조건 재확인";
            return;
        }

        if (d.Kind == MaintPickKind.Complete)
        {
            AIPlayerSpikeMod.Log($"GOAL completed by maintenance script: {d.CompletedWhy} area=maintenance");
            MaintenanceScriptStats(run, now, "end");
            AIGoals.EndGoal(server, player, now, AIGoals.EndIn(StepPath.Finished, d.CompletedWhy, ExpRun.ProgramCompletedWhy), EndOrder.ClearStopReport, "정비 규칙: 단계 완료 조건 충족");
            return;
        }

        if (d.Kind == MaintPickKind.Block)
        {
            if (IsCheckDoneDeferred(server, player))
            {
                run.RetryUntil = now + 1f;
                _retryAt = run.RetryUntil;
                _needCall = true;
                _needReason = "정비 규칙: 완료 확인 보류(다운·전투)로 막힘 확정 유예";
                return;
            }
            AIGoals.CheckSoon();
            if (AIGoals.CheckDone(server, player, now))
            {
                MaintenanceScriptStats(run, now, "end");
                return;
            }
            // the request would spend others' share in the bag: its deposit goes in before this step when one can start
            if (AIPlanner.DepositFirstRecheck(server, player, now, "blocked"))
            {
                AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{d.BlockedWhy}' recheck=deposit-first area=maintenance");
                MaintenanceScriptStats(run, now, "end");
                return;
            }
            string blockedWhy = d.BlockedWhy ?? "";
            try
            {
                string partial = AIMaintenance.PartialDoneSummary();
                if (!string.IsNullOrEmpty(partial) && !blockedWhy.Contains(partial))
                    blockedWhy = string.IsNullOrEmpty(blockedWhy) ? partial : partial + ", " + blockedWhy;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance script: partial summary failed", e); }
            string shortItem = d.RelatedItems != null && d.RelatedItems.Count > 0 ? d.RelatedItems[0] : (Goal.item != ObjectID.None ? Goal.item.ToString() : "");
            int againN = AIPlanner.BlockedAgain(shortItem, now);
            string again = BlockRepeat.Phrase(againN);
            AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{blockedWhy}{(again != null ? " · " + again : "")}' recheck=none area=maintenance");
            MaintenanceScriptStats(run, now, "end");
            FacilityNoPathRef liveNoPath = default;
            if (d.FacilityAccess)
            {
                AIActLog.FacilityBlockedId(server, player, Goal, blockedWhy, default);
                AIExperience.TryFindLiveFacilityNoPath(Goal, server, player, now, out liveNoPath);
            }
            AIGoals.EndBlocked(server, player, now, blockedWhy, d.BlockedKind, againN, again, d.MoveBlocked, d.RelatedItems,
                hasFacilityAccessBlock: d.FacilityAccess, directFailActId: 0, liveNoPath: liveNoPath);
            return;
        }

        if (c == null)
        {
            run.RetryUntil = now + MaintenanceScriptParams.Default.RetrySeconds;
            _retryAt = run.RetryUntil;
            _needCall = true;
            _needReason = "정비 규칙: 고를 것이 없어 다시 살핌";
            return;
        }

        if (!run.Recheck(server, player, now, c, row))
        {
            run.St?.NoteDiscard(c.key, now, MaintenanceScriptParams.For(AIAgent.Cur.Id));
            return;
        }
        ApplyOrHold(server, player, now, c, run.ResultLine(c, d.Rule));
    }

    // Flushes unrecoverable upgrade pending and vanished salvage-station exits once per tick.
    private static void FlushMaintenanceAutoExits(World server, Entity player, float now)
    {
        try
        {
            if (AIMaintenance.AutoAbandonLost(server, player, out string lostFact, out bool lostBlocks, out string lostItem))
            {
                AIPlayerSpikeMod.Log($"MAINT-EXIT auto abandon pending: blocks={lostBlocks} fact={lostFact}");
                if (lostBlocks)
                {
                    var rel = string.IsNullOrEmpty(lostItem) ? null : new List<string> { lostItem };
                    AIGoals.EndBlocked(server, player, now, lostFact, StepWhy.Stalled, relatedItems: rel);
                    return;
                }
            }
            if (AIMaintenance.CheckSalvageStationGone(server, player, out string goneFact, out bool goneBlocks))
            {
                AIPlayerSpikeMod.Log($"MAINT-EXIT salvage station gone: blocks={goneBlocks} fact={goneFact}");
                if (goneBlocks)
                {
                    AIGoals.EndBlocked(server, player, now, goneFact, StepWhy.NoItem, relatedItems: new List<string> { "SalvageAndRepairStation" });
                    return;
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: maintenance auto exits failed", e); }
    }
}
