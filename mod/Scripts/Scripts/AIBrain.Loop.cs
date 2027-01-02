// Script execution tick, observation watches, combat episodes and frontier job completion.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public int ExecutionRevision, AskedExecutionRevision;
        public string ExecutionReason = "";
        public string ExecutionSkillName = "";
        public int ExecutionGoalRevision = -1, ExecutionRun;
        public long ExecutionUnix;
        public long ExecutionTimelineSeq;
        public GoalRefFact ExecutionGoalRef;
        public string UpperExecutionReason = "";
        public string UpperExecutionSkillName = "";
        public string UpperExecutionKey = "";
        public bool UpperExecutionIsLife;
        public int UpperExecutionGoalRev = -1;
        public GoalRefFact UpperExecutionGoalRef;
        public int UpperExecutionRun;
        public long UpperExecutionUnix;
        public long UpperExecutionTimelineSeq;
        public long UpperExecutionObsSeq;
        public bool _needBreach;
        public float _lastWatch;
        public Entity _aliveBody;
        public float _lastTravelWatch = -999f;
        public bool _cOn; public float _cStart; public int _cN;
        public int _cSw0, _cSwB0, _cSwE0, _cSwM0, _cSwS0, _cSwI0, _cHeld0, _cHeldDrop0, _cCont0, _cDowns0, _cHp0, _cPrep0;
        public int _cRev0;
    }

    // ------------------------------------------------------------------ per-tick

    public const float ExecutionReviewSeconds = 2f;
    public static string ExecutionObservation => string.IsNullOrEmpty(S.ExecutionReason) ? "없음" :
        // 반복오류 F: the head names the goal that holds now (a run kept from an earlier goal is said as that, AIExecLabel)
        AIExecLabel.Head(S.ExecutionGoalRevision, S.ExecutionGoalRef != null ? S.ExecutionGoalRef.Text : "", S.ExecutionRun, AIGoals.GoalRevision, AIGoals.Goal.Text) + " " + S.ExecutionReason;

    private static void ClearUpperExecutionMirror()
    {
        S.UpperExecutionReason = "";
        S.UpperExecutionSkillName = "";
        S.UpperExecutionKey = "";
        S.UpperExecutionIsLife = false;
        S.UpperExecutionGoalRev = AIGoals.GoalRevision;
        S.UpperExecutionGoalRef = null;
        S.UpperExecutionRun = 0;
        S.UpperExecutionUnix = 0;
        S.UpperExecutionTimelineSeq = 0;
        S.UpperExecutionObsSeq = 0;
    }

    public static void ObserveExecution(
        string reason,
        AISkill source = null,
        bool notifyUpper = false,
        bool lowerOnly = false,
        bool isLifeResult = false,
        string obsKey = null,
        long obsSeq = 0,
        GoalBlockedKind blockedKind = GoalBlockedKind.None)
    {
        source?.BindObservationGoal();
        long seq = obsSeq > 0 ? obsSeq : AITimelineSeq.Next();
        S.ExecutionRevision++;
        S.ExecutionReason = reason;
        S.ExecutionSkillName = source?.Name ?? "";
        S.ExecutionGoalRevision = source?.ObservationGoalRevision ?? AIGoals.GoalRevision;
        S.ExecutionGoalRef = source?.ObservationGoalRef ?? AIGoals.Goal.Ref;
        S.ExecutionRun = source?.Run ?? 0;
        S.ExecutionUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        S.ExecutionTimelineSeq = seq;
        if (lowerOnly)
        {
            ClearUpperExecutionMirror();
        }
        else
        {
            S.UpperExecutionReason = reason ?? "";
            S.UpperExecutionSkillName = S.ExecutionSkillName;
            S.UpperExecutionKey = obsKey ?? "";
            S.UpperExecutionIsLife = isLifeResult;
            S.UpperExecutionGoalRev = S.ExecutionGoalRevision;
            S.UpperExecutionGoalRef = S.ExecutionGoalRef;
            S.UpperExecutionRun = S.ExecutionRun;
            S.UpperExecutionUnix = S.ExecutionUnix;
            S.UpperExecutionTimelineSeq = seq;
            S.UpperExecutionObsSeq = seq;
        }
        _needCall = true;
        _needReason = ExecutionObservation;
        S._needSkillName = S.ExecutionSkillName;
        if (notifyUpper && blockedKind != GoalBlockedKind.None) AIPlanner.AddGoalBlockedObservation(reason, blockedKind, S.ExecutionGoalRevision, S.ExecutionRun, obsSeq: seq);
        else if (notifyUpper) AIPlanner.AddExecutionObservation(reason, S.ExecutionGoalRevision, S.ExecutionRun, isGoalCondition: false, obsSeq: seq);
    }

    public static void ObserveGoalCondition(string observed, long obsSeq = 0)
    {
        ObserveExecution(AIPlanRules.GoalObservedHead + observed, null, notifyUpper: false, obsSeq: obsSeq);
        AIPlanner.AddExecutionObservation(observed, S.ExecutionGoalRevision, 0, isGoalCondition: true, obsSeq: S.UpperExecutionObsSeq);
    }

    public static void OnGoalObservationChanged()
    {
        ResetBuildFailures();
        S.ExecutionReason = "";
        S.ExecutionSkillName = "";
        S.ExecutionGoalRef = null;
        S.ExecutionGoalRevision = AIGoals.GoalRevision;
        S.ExecutionRun = 0;
        S.ExecutionUnix = 0;
        S.ExecutionTimelineSeq = 0;
        ClearUpperExecutionMirror();
        S._prepNote = "";
        S._prepEntries = new List<CraftPrepEntry>();
        S._prepNoteGoalRev = AIGoals.GoalRevision;
        S.AskedExecutionRevision = ++S.ExecutionRevision;
    }

    // Reads upper execution observation facts without creating or mutating per-character state.
    internal static ExecutionObsFact PeekExecutionObs(DigExploreFact digExplore = null)
    {
        var cur = AIAgent.Cur;
        var bs = cur != null && cur.Slots != null && AISlot.Brain < cur.Slots.Length ? cur.Slots[AISlot.Brain] as State : null;
        int currentGoalRev = AIGoals.PeekGoalRevision();
        var running = AIBody.PeekCurrent();
        int activeGoalRev = -1;
        StepRefFact activeGoalRef = StepRefFact.None;
        int activeRun = 0;
        string activeSkillName = "";
        List<ActiveObsEntry> activeObs = null;
        if (running != null && running.ExecutionObservations != null && running.ExecutionObservations.Count > 0)
        {
            activeGoalRev = running.ObservationGoalRevision;
            activeGoalRef = StepRefFact.Of(running.ObservationGoalRef);
            activeRun = running.Run;
            activeSkillName = running.Name ?? "";
            var meta = running.ExecutionObservationMeta;
            int count = running.ExecutionObservations.Count;
            activeObs = new List<ActiveObsEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if (meta != null && i < meta.Count)
                {
                    var m = meta[i];
                    if (m.LowerOnly) continue;
                    activeObs.Add(new ActiveObsEntry(m.Key, m.UpperText));
                }
                else
                {
                    activeObs.Add(new ActiveObsEntry("", running.ExecutionObservations[i] ?? ""));
                }
            }
        }
        if (bs == null)
            return new ExecutionObsFact("", "", "", false, -1, StepRefFact.None, 0, 0, currentGoalRev, activeGoalRev, activeGoalRef, activeRun, activeSkillName, activeObs, digExplore);
        return new ExecutionObsFact(
            bs.UpperExecutionReason ?? "",
            bs.UpperExecutionSkillName ?? "",
            bs.UpperExecutionKey ?? "",
            bs.UpperExecutionIsLife,
            bs.UpperExecutionGoalRev,
            StepRefFact.Of(bs.UpperExecutionGoalRef),
            bs.UpperExecutionRun,
            bs.UpperExecutionUnix,
            currentGoalRev,
            activeGoalRev,
            activeGoalRef,
            activeRun,
            activeSkillName,
            activeObs,
            digExplore,
            bs.UpperExecutionTimelineSeq,
            bs.UpperExecutionObsSeq);
    }

    // Reads craft preparation facts without creating or mutating per-character state.
    internal static CraftPrepFacts PeekPrepFacts(bool activePlanOwnsGoal, IReadOnlyDictionary<string, int> planShortCurrentMissing)
    {
        bool hasRealGoal = AIGoals.PeekHasRealGoal();
        int currentGoalRev = AIGoals.PeekGoalRevision();
        var cur = AIAgent.Cur;
        var bs = cur != null && cur.Slots != null && AISlot.Brain < cur.Slots.Length ? cur.Slots[AISlot.Brain] as State : null;
        if (bs == null) return new CraftPrepFacts(hasRealGoal, -1, currentGoalRev, Array.Empty<CraftPrepEntry>(), activePlanOwnsGoal, null);

        var src = bs._prepEntries;
        var entries = new List<CraftPrepEntry>(src != null ? src.Count : 0);
        if (src != null)
        {
            for (int i = 0; i < src.Count; i++)
            {
                var e = src[i];
                if (e != null) entries.Add(CraftPrepEntry.CopyOf(e));
            }
        }

        Dictionary<string, int> planMissingCopy = null;
        if (planShortCurrentMissing != null && planShortCurrentMissing.Count > 0)
        {
            planMissingCopy = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in planShortCurrentMissing) planMissingCopy[kv.Key] = kv.Value;
        }

        return new CraftPrepFacts(hasRealGoal, bs._prepNoteGoalRev, currentGoalRev, entries, activePlanOwnsGoal, planMissingCopy);
    }

    // Appends to an already-pending call reason while keeping its skill marker; overwrites clear the skill marker.
    internal static void AppendNeedReason(string reason, bool useGuardJoin = false)
    {
        if (!_needCall)
        {
            _needReason = reason;
            return;
        }
        string skill = S._needSkillName;
        _needReason = useGuardJoin ? AIBaseGuard.AddReason(_needReason, reason) : _needReason + "; " + reason;
        S._needSkillName = skill;
    }

    private static void RefreshPendingExecution(float now)
    {
        using var prof = AIFrameProf.D("brain", "execution");
        // Fresh events still call ObserveExecution immediately. Repeating an unchanged
        // pending condition waits until its previous decision has been consumed.
        if (S.Preparation != null || _needCall ||
            S.ExecutionRevision != S.AskedExecutionRevision) return;
        AIBody.Current?.RefreshPendingObservation(now);
    }

    private static bool? ReadCarriedBagFull(World server, Entity player)
    {
        try { return AIInventory.CarriedBagFull(server, player); }
        catch { return null; }
    }

    internal static void NoteBagTidyStart(World server, Entity player, bool? knownFull = null)
    {
        S._bagTidyRunning = true;
        if ((knownFull ?? ReadCarriedBagFull(server, player)) == true) S._autoTidyTried = true;
    }

    internal static void NoteBagTidyEnd()
    {
        S._bagTidyRunning = false;
    }

    internal static bool AutoBagTidyPending(World server, Entity player)
        => !S._autoTidyTried && !S._bagTidyRunning && ReadCarriedBagFull(server, player) == true;

    private static bool IsAutoBagTidyRunning()
        => AIBody.Current is BagTidySkill bt && bt.IsAuto && bt.Status == SkillStatus.Running;

    internal static bool AutoBagTidyRunningNow() => IsAutoBagTidyRunning();

    internal static bool GoalHasPinnedSlot(AIGoal g)
    {
        if (g == null || g.kind == GoalKind.Maintenance && g.mode == "salvage") return false;   // a salvage follows its pieces
        if ((AIInventory.OwnsGoal(g) || g.kind == GoalKind.Maintenance) && g.slot >= 0) return true;
        if (g.kind == GoalKind.Maintenance && g.slots != null)
            for (int i = 0; i < g.slots.Length; i++) if (g.slots[i] >= 0) return true;
        return false;
    }

    internal static bool GoalPinsSlot(AIGoal g, int slot)
    {
        if (g == null || slot < 0 || g.kind == GoalKind.Maintenance && g.mode == "salvage") return false;
        if ((AIInventory.OwnsGoal(g) || g.kind == GoalKind.Maintenance) && g.slot == slot) return true;
        if (g.kind == GoalKind.Maintenance && g.slots != null)
            for (int i = 0; i < g.slots.Length; i++) if (g.slots[i] == slot) return true;
        return false;
    }

    private static bool SafeForBagChanges(World server, Entity player, float now, bool allowActiveSkill = false)
    {
        if ((!allowActiveSkill && AIBody.Current != null) || StepScriptBlockedByCombat || _sd || S._needEmergency
            || AIDetonate.Waiting || AIDetonate.Locked || AITestControl.Held || SalvTakeHostStopped
            || IsSafetyPick(_held) || StepScriptHasSafetyPick() || GoalHasPinnedSlot(Goal)) return false;
        if (AIMaintenance.Waiting(server, player)) return false;
        float3 mePos = AIBody.Pos(server, player);
        if (HasUnguardedRangedHazardAt(server, player, mePos.xz, now, out _))
            return false;
        if (AICombatBossRead.HasActiveCombatBossNear(server, mePos))
            return false;
        AITileReader tidyTr = null;
        try { tidyTr = new AITileReader(server); } catch { tidyTr = null; }
        var meTile = AIBody.TileOf(mePos);
        if (AIContinuousHazard.IsPointInHazard(server, mePos.xz, tidyTr, useNonCombatRadius: true, checkWallOcclusion: true)
            || AIContinuousHazard.IsTileDamageFloor(tidyTr, meTile.x, meTile.y))
            return false;
        return true;
    }

    private static void CheckHotbarPins(World server, Entity player, float now)
    {
        if (AIPlanner.HotbarPinCount == 0 || !AIPlanner.NeedHotbarPinCheck(now, AIInventory.SlotLookTurn)
            || !SafeForBagChanges(server, player, now)) return;
        AIHotbarPinGame.TryEnsurePins(server, player, "safe-boundary");
        AIPlanner.MarkHotbarPinChecked(now, AIInventory.SlotLookTurn);
    }

    private static bool? ObserveBagFullTick(World server, Entity player)
    {
        using var prof = AIFrameProf.D("brain", "bag");
        if (S._bagTidyRunning) return null;
        bool? full = ReadCarriedBagFull(server, player);
        if (full == false) S._autoTidyTried = false;
        return full;
    }

    private static bool IsSafetyPick(AICandidate c)
        => c != null && (c.kind == "retreat" || c.kind == "away" || StepScriptState.IsRetreatKey(c.key));

    internal static bool CanStartAutoBagTidyNow(World server, Entity player, float now, bool allowActiveSkill = false)
        => TryStartAutoBagTidy(server, player, now, allowActiveSkill: allowActiveSkill, checkOnly: true);

    private static bool TryStartAutoBagTidy(World server, Entity player, float now, bool? carriedFull = null,
        bool allowActiveSkill = false, bool checkOnly = false, bool recovery = false)
    {
        if (S._bagTidyRunning || (!recovery && S._autoTidyTried)) return false;
        if (Goal?.kind == GoalKind.Grave || CraftScriptDirectBusy()) return false;
        if (!recovery && (carriedFull ?? ReadCarriedBagFull(server, player)) != true) return false;
        if (!SafeForBagChanges(server, player, now, allowActiveSkill)) return false;
        if (checkOnly || recovery) return true;
        const string why = "가방 가득 참 자동 정렬";
        CancelPendingChoices(why);
        StepScriptDropPicks(why);
        var skill = BagTidySkill.Auto(knownFull: true);
        AIBody.StartSkill(server, player, skill, now);
        return skill.EnteredStart;
    }

    private static bool TryStartBoatAutoRecover(World server, Entity player, float now)
    {
        if (AIBody.Current != null || !AIBoat.TryFindRecoverableUnrecovered(server, player, 12f, out var rec)
            || !TryStartAutoBagTidy(server, player, now, checkOnly: true, recovery: true)) return false;
        CancelPendingChoices("자기 보트 재회수");
        StepScriptDropPicks("자기 보트 재회수");
        AIBody.StartSkill(server, player, BoatTransitionSkill.RecoverExisting(rec), now);
        return AIBody.Current is BoatTransitionSkill;
    }

    public static void Tick(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!em.Exists(player))
        {
            CancelPendingChoices("player entity gone");
            StepScriptDropPicks("player entity gone");
            return;
        }
        AIPlanner.HotbarPinSync();
        // TEST ONLY: /ai hold (no decisions, self-defence, reflex, goal checks or reports) and a /ai tp on its way
        if (AIWarpRuntime.TickAndBlocksBrain(server, player, now)) return;
        if (AITestControl.BlocksBrain(server, player, now)) return;
        // 폭발 벽 터뜨리기 1차 (2-3): no script pick while the body backs off from a lit wall
        if (AIDetonate.Locked) return;
        // 결함 4 (2026-11-16): the first frame the brain runs after a block (the two above note themselves: BlocksBrain and the
        // lock's start; down below) — before any reading of the combat mode — closes the fight whose 3 s quiet the block hid;
        // the next threat opens a new one, classified again
        if (AICombatChoices.BlockSince >= 0f) AICombatChoices.AfterBlock(server, player, now);
        AIExpedition.Observe(server, player);
        AIExpedition.EnforceExplicitLimit(server, player, now);
        AITestSwitches.Refresh(now);
        AISceneLog.Refresh(now);   // scene replay S0: recording switches and the background writer's messages
        // scene replay S0 final review F2: a slice of the recording's warm-up while this agent's next capture is a whole
        // one (nothing otherwise, and nothing while recording is off; it does not touch what the brain decides)
        try { using (AIFrameProf.S("scene.warm")) AIWState.Warm(AIAgent.Cur, server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: warm-up failed", e); }
        try { AIChargeWatch.Frame(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("charge watch failed", e); }   // once per frame (combat stage 2)
        try { using (AIFrameProf.S("baseprobe")) AIBaseProbe.Frame(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("base probe failed", e); }
        try { using (AIFrameProf.S("edge.frame")) AIEdge.Frame(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge frame failed", e); }   // 단계 2 G9: finished options   // test only, off unless /ai baseprobe (코어-안전지대 단계 1)
        if (PendingBaseWallBook.Count > 0) { try { PendingBaseWallBook.Drain(server, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("pending base wall drain failed", e); } }
        try { using (AIFrameProf.S("motion")) AIMotion.Frame(server, player, AIBody.Current, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("motion: frame failed", e); }
        // remembered-frontier search running as a background job: a few hundred tiles per frame (~3-5 ms)
        if (S._fJob != null)
        {
            try
            {
                int fc = Time.frameCount;
                if (fc != _frontierFrameNo) { _frontierFrameNo = fc; _frontierFrameBudgetUsed = 0; _frontierFrameMsUsed = 0.0; }
                int budget = MoveBlindRules.FrontierStepBudget(_frontierFrameBudgetUsed, S._fPending, FrontierTilesPerFrame);
                double msBudget = MoveBlindRules.FrontierStepTimeBudgetMs(_frontierFrameMsUsed, S._fPending);
                if (budget > 0 && msBudget > 0.0)
                {
                    S._fJobFrames++;
                    _frontierFrameBudgetUsed += budget;
                    bool fDone;
                    long ft0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        using (AIFrameProf.S("frontier.job")) fDone = S._fJob.Step(budget, maxMs: msBudget);
                    }
                    finally
                    {
                        _frontierFrameMsUsed += (System.Diagnostics.Stopwatch.GetTimestamp() - ft0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    }
                    if (fDone)
                    {
                        FrontierJobDone(S, now, $"in the background over {S._fJobFrames} frames");
                        if (S._fPending)
                        {
                            S._fPending = false;
                            if (Goal.kind != GoalKind.None)
                            {
                                _needCall = true; _needReason = "탐색 끝 찾기 끝남(미탐험 끝 파기 후보 갱신)";
                            }
                        }
                    }
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: frontier job failed", e); S._fJob?.Dispose(); S._fJob = null; S._fPending = false; }
        }
        if (Goal.kind == GoalKind.None)
        {
            SelfDefence(server, player, now);
        }

        // Down (health 0, respawning at the core): no skill can act, so resume when the AI is back up.
        int hpNow = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 1;
        // 가방상자 실기4 결함 8 (t143.6 'AI is down (health 0)' → t143.7 'back up (health 102)' at the connect: the stand-up line
        // stayed in the recent results for 73 decisions): a health of 0 read before this body was ever read alive is the
        // connect's unset health, no down — nothing is decided on it and no down / stand-up is recorded
        if (hpNow > 0) _aliveBody = player;
        else if (!AIDownWatch.Down(hpNow, _aliveBody == player)) return;
        if (hpNow <= 0)
        {
            if (!_wasDown)
            {
                _wasDown = true;
                AIPlanner.OnCoopDown(AIAgent.Cur?.Id, now);
                S._seenGraves.Clear();
                S._reflexStart = false;
                S._externalMoveCancel = false;
                AIPlayerSpikeMod.Log("BRAIN: AI is down (health 0); waiting for recovery");
                CancelPendingChoices("AI down");
                StepScriptDropPicks("AI down");
                AIMoveTacticClient.AbortForCurrent();
                AIPrecisionTacticRuntime.AbortForAgent(AIAgent.Cur.Id, "down");
                CombatScriptOnDown(server, player, now);
                AIHotbarPinGame.RestoreAllBorrows(server, player, "down");
                CombatTrack(now, false, "쓰러짐");
                BrainBlocked("down", now);   // 결함 4: no reading of the combat mode until the stand-up (CombatAfterBlock there)
                if (Verbose) AIPlayerSpikeMod.Reply("AI: 쓰러졌습니다. 다시 일어날 때까지 판단을 쉽니다.", ChatKind.Status);
            }
            return;
        }
        if (_wasDown)
        {
            _wasDown = false;
            AIPlanner.OnCoopRevived(AIAgent.Cur?.Id, now);
            _seenEnemies.Clear();
            S._seenGraves.Clear();
            S._reflexStart = false;
            S._externalMoveCancel = false;
            _hpAtLastCall = -1;
            _needCall = true;
            _needReason = "쓰러졌다가 코어에서 다시 일어남";
            WakeNoneIssue();
            AIPlayerSpikeMod.Log($"BRAIN: AI is back up (health {hpNow}); deciding again");
        }

        bool? carriedFull = ObserveBagFullTick(server, player);
        // goal done (LLM follow 3 min, store/home/farm/cook, gather/craft count): AIGoals.CheckDone (refactor S3)
        bool goalDone; using (AIFrameProf.S("goals.check")) goalDone = AIGoals.CheckDone(server, player, now);
        if (goalDone) return;
        if (AIPlanner.TickPendingStop(server, player, now)) return;   // review 고칠 것-4: an upper LLM stop held through a fight
        if (CombatScriptTick(server, player, now)) return;
        if (NonCombatHazardTick(server, player, now)) return;
        if (AIPlaceGoal.WaitingForWarpUnlock)
        {
            if (AIBody.Current?.IsWalkSkill == true) AIBody.Stop(server, player, now, "워프 해금 확인 대기");
            AIGoals.CheckSoon();
            return;
        }
        if (TickNonCombatPrecisionTactic(server, player, now)) return;
        if (_held != null && !StepScriptBlockedByCombat)
            using (AIFrameProf.S("decision.held")) TryApplyHeld(server, player, now);
        // 기지 설계 ②단계 N9 (Q1 (가)) · review-D 꼭1: a move of the base design taken at the step boundary, or one going on — here, after the
        // self-defence, the down, the emergency, the goal end and the combat script (a fight or a down comes first: the move skill lets go
        // with its state kept and is taken up after). Not right after the detonation lock: the combat branch (combat-grave) puts its own
        // CombatAfterBlock line there — this line stays apart from it, and the brain's combat lines run before it as that branch expects
        if (AIBaseTidyRun.Owns(server, player, now)) return;
        if (AIBaseWidenRun.Owns(server, player, now)) return;   // 기지 넓히기 W2 (plan 2.1): the widen dig job taken at the step boundary, right after the move (same place, same rules: a fight or a down first)
        if (AIFarmGroundFixRun.Owns(server, player, now)) return;   // the ground fix: a pit it left filled first by a member at its step boundary (same rules as the widen line above)
        FlushMaintenanceAutoExits(server, player, now);
        if (SalvTakeOwns(server, player, now)) return;   // 분해대 되찾기 자동 (2026-11-25, AIBrain.SalvTake.cs): an item left in the salvage station taken back at a step boundary (under any goal that does not salvage it; near and in view)

        if (AIBody.Current == null && hpNow > 0 && !_wasDown && AIHotbarPinGame.HasActiveTempBorrows)
            AIHotbarPinGame.RestoreAllBorrows(server, player, "safe-boundary");
        if (hpNow > 0 && !_wasDown) CheckHotbarPins(server, player, now);

        if (AIBody.Current is TravelSkill moving && moving.Moving && now - S._lastTravelWatch >= 0.5f)
        {
            S._lastTravelWatch = now;
            using (AIFrameProf.S("travelwatch")) TravelWatch(server, player, AIObservation.Take(server, player, true), now);
        }
        RefreshPendingExecution(now);
        if (S.ExecutionRevision != S.AskedExecutionRevision)
        {
            _needCall = true; _needReason = ExecutionObservation; S._needSkillName = S.ExecutionSkillName;
        }
        // 폭발 벽 2차 2-5 (F3): after a dodge (or its own blast zone) the brain waits out of combat — no script pick applied
        // (StepScriptApply reads AIDetonate.Waiting) and no new call below; self-defence, the down, the goal end and the
        // combat watch above and below still run
        bool blastWait = AIDetonate.BrainWait(_inCombat || CombatModeOn, _sd, hpNow <= 0);
        if (blastWait) DestApproachAway(AIAgent.Cur?.Id);
        FlushPendingDestApproachBlock(server, player, now);
        bool autoTidyStarted = TryStartAutoBagTidy(server, player, now, carriedFull);
        bool autoTidyActive = autoTidyStarted || IsAutoBagTidyRunning() || AIBoat.IsTransitionActive || TryStartBoatAutoRecover(server, player, now);
        if (!autoTidyActive) StepScriptApply(server, player, now);   // 실행 스크립트(채집·①, AIBrain.StepScript.cs): the pick of the build that just finished

        if (AIWarpRuntime.IsTeleportLocked) return;
        bool running = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running;
        var ssBeat = StepScriptHeartbeat();
        StepScriptFrame(server, player, now, running);   // 실행 스크립트: every frame (the gather script: its seconds standing, a fight's place)
        if (ssBeat != null && running && !_needCall && S.Preparation == null && now - _lastCallStart >= ssBeat.HeartbeatSeconds) { _needCall = true; _needReason = ssBeat.HeartbeatWhy; }

        if (!running && !_needCall) { _needCall = true; _needReason = "할 일 없음"; }

        // premise watch while a skill runs
        if (running && now - S._lastWatch >= 0.5f)
        {
            S._lastWatch = now;
            var gathering = AIBody.Current as AIGatherSkill;
            var o = AIObservation.Take(server, player, gathering != null);
            gathering?.ObserveDiscoveries(o);
            // 단계 3: enemies that cannot come do not make a fight; 전투 선택지정비: the reading goes through the combat mode (3 s end)
            if (!AIPrecisionTacticRuntime.SuppressThreat)
                _inCombat = AICombatChoices.Observe(server, AIEdge.ObserveAnyThreat(server, player, o.enemies, Settings().combatRange) || CombatScriptRangedOpenAny(now), now, "watch");
            bool suppressHurt = CombatScriptSuppressesHurt(now);
            foreach (var e in o.enemies)
            {
                if (!_seenEnemies.Add(e.entity) || suppressHurt) continue;
                PrepChanged(PrepChange.NewEnemy, "new enemy observed", now);
                _needCall = true;
                _needReason = $"새 적 보임({e.id} {e.dist:F1}칸{(e.dist > Settings().combatRange ? $", 아직 {Settings().combatRange:F0}칸 밖" : "")})";
                WakeThreatIssue();
            }
            // an enemy that was in view at the last call is gone (dead or out of view)
            foreach (var kv in new List<KeyValuePair<Entity, ObjectID>>(_callEnemies))
            {
                if (o.enemies.Exists(x => x.entity == kv.Key && x.dist <= Settings().combatRange + 4f)) continue;
                _callEnemies.Remove(kv.Key);
                PrepChanged(PrepChange.EnemyGone, "enemy observation changed", now);
                _needCall = true; _needReason = $"적 사라짐({kv.Value})";
            }
            if (suppressHurt) _hpAtLastCall = o.health;
            else if (_hpAtLastCall > 0 && AIVitals.LostSince(_hpAtLastCall, o.health) >= Settings().hpDropTrigger)
            {
                _needCall = true;
                _needReason = $"체력 감소({_hpAtLastCall}→{o.health})";
                S._needEmergency = true;
                WakeThreatIssue();
                _hpAtLastCall = o.health;
            }
            CheckNearbyOwnGraveWhileMoving(server, player, o, now);
            CheckNearbyLockedWarpWhileMoving(server, player, o, now);
        }

        // nothing running: the watch above does not run, so look for enemies within combatRange here (light query) —
        // otherwise an idle AI keeps the combat state of its last call while enemies walk up to it
        if (!running && now - S._lastWatch >= 0.25f)
        {
            S._lastWatch = now;
            var threats = new HashSet<Entity>();
            // 전투-동료보호: out to the view's corner, so an enemy after the host / a mate in view starts the mode while idle too
            // (beyond the combat range ObserveThreat checks only that guard rule)
            float2 vh = AIVision.HalfExtents();
            foreach (var enemy in EnemiesWithin(server, player, math.max(Settings().combatRange, math.length(vh))))
                if (AIEdge.ObserveThreat(server, player, enemy.e, enemy.id, server.EntityManager.GetComponentData<LocalTransform>(enemy.e).Position, enemy.d, Settings().combatRange)) threats.Add(enemy.e);
            if (!AIPrecisionTacticRuntime.SuppressThreat)
                _inCombat = AICombatChoices.Observe(server, threats.Count > 0 || CombatScriptRangedOpenAny(now), now, "idle watch");
            if (S.Preparation != null && S.Preparation.Observation != null && !S.Preparation.Threats.SetEquals(threats))
                PrepChanged(PrepChange.ThreatSet, "idle threat set changed", now);
            if (Goal.kind == GoalKind.None) NoGoalWatch(server, player, hpNow, now);
        }

        if (AIEdge.PlanActive)
        {
            try { NoteBreach(AIEdge.NewBreach(server, player, now)); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: breach check failed", e); }
        }

        CombatTrack(now, _inCombat, "적이 범위 밖");
        if (StepScriptBlockedByCombat)
        {
            AIMoveTacticClient.AbortForCurrent(clearBlockFailures: false);
            if (S.Preparation != null || _held != null || StepScriptHasPendingPick())
            {
                CancelPendingChoices("전투 모드 진입");
                StepScriptDropPicks("전투 모드 진입");
                if (!_issuePending) _needCall = false;
            }
            return;
        }

        if (autoTidyActive) return;

        if (S.Preparation != null)
        {
            var preparing = S.Preparation;
            var dangerObs = DangerObservation(preparing);
            var change = DangerChange(preparing, S._needBreach, _inCombat,
                dangerObs != null && AIVitals.LostSince(dangerObs.health, hpNow) >= Settings().hpDropTrigger,
                S._needEmergency, preparing.NeedReason != _needReason);
            if (!PrepChanged(change, "danger changed while preparing", now))
            {
                using (AIFrameProf.S("prep")) StepPreparation(server, player, now);
                FlushPendingDestApproachBlock(server, player, now);
                return;
            }
        }

        TryBeginPreparation(server, player, now, running, blastWait);
    }

    private static bool IdleHold(bool running)
        => AIRunGate.IdleHold(running, Goal.kind == GoalKind.None, _inCombat,
            S._needEmergency || S.Preparation?.Emergency == true, _issuePending,
            IdleInCharge, !running && Goal.kind == GoalKind.None && DebtWorkReady());

    private static void TryBeginPreparation(World server, Entity player, float now, bool running, bool blastWait)
    {
        if (!_needCall || blastWait || now < _retryAt) return;
        if (IdleHold(running))
        { _needCall = false; S.AskedExecutionRevision = S.ExecutionRevision; return; }
        if (!S._needEmergency && IdleRetryHold(now)) return;
        // 검수 S3: a run standing at a block, an end or a branch is a resting body (idle floor), not a moving one.
        bool standing = AIBody.Current is TravelSkill run && !run.Moving;
        float gap = _inCombat || _treeStepNext ? 0f : running && !standing ? Settings().minGapSeconds : Settings().idleGapSeconds;
        if (now - _lastCallStart < gap) return;
        BeginPreparation(server, player, now, _needReason, S._needEmergency, S._needBreach);
    }

    private static void NoteBreach(string reason)
    {
        if (reason == null) return;
        AppendNeedReason(reason, useGuardJoin: true);
        S._needBreach = true;
        _needCall = true;
        WakeNoneIssue();
    }

    internal static void WakePendingBreach(World server, Entity player)
    {
        if (Goal.kind != GoalKind.None || (_issuePending && S._needBreach)) return;
        try { NoteBreach(AIEdge.RecheckPendingBreach(server, player)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: pending breach check failed", e); }
    }

    // 재검수 R1: idle with no goal — a new enemy anywhere in view and a health drop are issue triggers (in-range
    // threats and hits already start self-defence).
    private static void NoGoalWatch(World server, Entity player, int hpNow, float now)
    {
        if (AITestControl.Held) return;   // TEST ONLY /ai hold: no issue marks (the brain tick is also blocked)
        bool suppress = CombatScriptSuppressesHurt(now);
        var me = AIBody.Pos(server, player);
        foreach (var enemy in EnemiesWithin(server, player, 40f))
        {
            var p = server.EntityManager.GetComponentData<LocalTransform>(enemy.e).Position;
            if (!AIVision.CanSee(me, p.xz) || !_seenEnemies.Add(enemy.e)) continue;
            if (suppress) continue;
            _needReason = $"새 적 보임({enemy.id} {enemy.d:F1}칸, 목표 없음)";
            WakeThreatIssue();
        }
        if (suppress || _hpAtLastCall <= 0) _hpAtLastCall = hpNow;
        else if (AIVitals.LostSince(_hpAtLastCall, hpNow) >= Settings().hpDropTrigger)
        {
            _needReason = $"체력 감소({_hpAtLastCall}→{hpNow}, 목표 없음)";
            WakeThreatIssue();
            _hpAtLastCall = hpNow;
        }
        if (StepScriptBlockedByCombat) return;
        if (AIVitals.TrackedGraves().Count > 0)
        {
            var lost = AIGrave.VisibleLostGraves(server, player, me);
            S._seenGraves.RemoveWhere(e => !lost.Exists(x => x.e == e));
            foreach (var g in lost)
            {
                if (!S._seenGraves.Add(g.e)) continue;
                _needReason = $"내 무덤 보임(({g.tile.x},{g.tile.y}) {g.dist:F1}칸, 목표 없음)";
                WakeNoneIssue();
            }
        }
        else if (S._seenGraves.Count > 0) S._seenGraves.Clear();
    }

    private static void TravelWatch(World server, Entity player, AIObservation o, float now)
    {
        if (AITestControl.Held) return;   // TEST ONLY /ai hold: no resource-sighting call (the brain tick is also blocked)
        var visible = new List<(string item, int x, int y)>();
        foreach (var w in o.wallTiles)
        {
            if (w.immune) continue;
            ObjectID id = ObjectID.None;
            if (w.ore) TryOreObject(server, w.oreTileset, out id);
            if (id == ObjectID.None && AIWallData.TryGet(server, w.tileset, out _, out _, out ObjectID wallItem)) id = wallItem;
            if (id != ObjectID.None) visible.Add((id.ToString(), w.p.x, w.p.y));
        }
        foreach (var root in o.rootTiles) visible.Add((ObjectID.Wood.ToString(), root.p.x, root.p.y));
        if (o.naturalFloorTiles != null && o.naturalFloorTiles.Count > 0)
        {
            var nfMap = AIHoeFloor.ReadTileMap(server);
            foreach (var nf in o.naturalFloorTiles)
                if (!nf.immune && AIHoeFloor.TryNaturalFloorObject(server, nf.type, nf.tileset, out ObjectID nfId, nfMap))
                    visible.Add((nfId.ToString(), nf.p.x, nf.p.y));
        }
        foreach (var item in o.items) { var t = AIBody.TileOf(item.pos); visible.Add((item.id.ToString(), t.x, t.y)); }
        // 사실 수정 2026-11-09 (재실기 #486 LarvaHiveBossStatue): an object no choice can break (a boss statue, a station) is no resource sighting
        foreach (var obj in o.objects) { if (!obj.breakable) continue; var t = AIBody.TileOf(obj.pos); visible.Add((obj.id.ToString(), t.x, t.y)); }
        AIMiningData.EnsureOreToolTierCatalog(server);
        int ownedMiningLevel = AIMiningData.BestOwnedMiningToolLevel(server, player);
        var unfilledExtra = AIPlanner.Cur.Extra.Count == 0 ? null : new HashSet<string>(StringComparer.Ordinal);
        if (unfilledExtra != null)
            foreach (var x in AIPlanner.ExtraGoalsNow(server, player))
                if (!x.Filled) unfilledExtra.Add(x.Item);
        var reasons = AIExpedition.TravelSightings(now, visible, ownedMiningLevel, unfilledExtra);
        if (reasons.Count > 0)
        {
            string why = "이동 중 " + string.Join("; ", reasons);
            AppendNeedReason(why); _needCall = true;
        }
    }

    // One fight = from an enemy within combatRange until there is none (or the AI is down / self-defence is over).
    internal static void CombatTrack(float now, bool inCombat, string why)
    {
        var s = S;
        if (inCombat == s._cOn) return;
        if (inCombat)
        {
            s._cOn = true; s._cStart = now; s._cN++;
            s._cSw0 = s.Switches; s._cSwB0 = s.SwitchBoundary; s._cSwE0 = s.SwitchEmergency; s._cSwM0 = s.SwitchMid; s._cSwS0 = s.SwitchShort; s._cSwI0 = s.SwitchIdle;
            s._cHeld0 = s.Held; s._cHeldDrop0 = s.HeldDropped; s._cCont0 = s.ContinueChosen; s._cDowns0 = AIVitals.Downs; s._cPrep0 = s.PrepMs.Count;
            s._cHp0 = AIVitals.LastHp; s._cRev0 = s.Reversals;
            string entry = AIEdge.ThreatWhyNow(2f);
            AIPlayerSpikeMod.Log($"COMBAT #{s._cN} start: {(entry == "" ? $"a combat threat within {AIFmt.F(Settings().combatRange, 0)} tiles (reason not recorded)" : $"combat threat within {AIFmt.F(Settings().combatRange, 0)} tiles — {entry}")} (combat script owned)");
            return;
        }
        s._cOn = false;
        float dur = now - s._cStart;
        AIPlayerSpikeMod.Log($"COMBAT #{s._cN} end ({why}): {dur:F1}s");
        var prep = new List<float>();
        for (int i = s._cPrep0; i < s.PrepMs.Count; i++) prep.Add(s.PrepMs[i]);
        prep.Sort();
        string Pp(float q) => prep.Count == 0 ? "-" : prep[Mathf.Clamp(Mathf.CeilToInt(q * prep.Count) - 1, 0, prep.Count - 1)].ToString("F1");
        int similar = 0, shortMoves = 0;
        foreach (var w in s._switches) if (w.t >= s._cStart) { if (AIRunGate.SimilarMove(IsMove(w.from), w.toKind, w.how)) similar++; else if (AIRunGate.ShortMove(IsMove(w.from), w.toKind, w.how)) shortMoves++; }
        AIPlayerSpikeMod.Log($"COMBAT #{s._cN} result: switches {s.Switches - s._cSw0} (at boundary {s.SwitchBoundary - s._cSwB0}, emergency {s.SwitchEmergency - s._cSwE0}, MID-MOTION {s.SwitchMid - s._cSwM0}, short actions at once {s.SwitchShort - s._cSwS0}; reversals {s.Reversals - s._cRev0}; between movement options {similar}, between short moves {shortMoves}), started from idle {s.SwitchIdle - s._cSwI0}, held for boundary {s.Held - s._cHeld0} (dropped {s.HeldDropped - s._cHeldDrop0}), chose 'continue' {s.ContinueChosen - s._cCont0}; hp {s._cHp0}->{AIVitals.LastHp}, downs {AIVitals.Downs - s._cDowns0}; prep ms p50 {Pp(0.5f)} p95 {Pp(0.95f)} max {Pp(1f)} (n {prep.Count}); {AIPerf.HitchNote(s._cStart, now)}");
    }

    private static bool IsMove(string skillName) => skillName == "거리 벌리기" || skillName == "물러나기" || skillName == "걷기" || skillName == "파들어가기";

    private const int FrontierTilesPerFrame = 400;
    private static int _frontierFrameNo = -1, _frontierFrameBudgetUsed;
    private static double _frontierFrameMsUsed;
    private static void FrontierJobDone(State st, float now, string how)
    {
        var j = st._fJob; st._fJob = null;
        j?.Dispose();
        if (st._fJobNoNewGen != AITravel.NoNewGen) { st._fJobCalc = null; return; }
        st._frontier = j.Result; st._frontierBlocked = j.Blocked; st._frontierAt = now; st._frontierTile = j.Start; st._frontierExpanded = j.Expanded; st._frontierNoNewGen = st._fJobNoNewGen; st._frontierTrapped = st._fJobTrapped; st._frontierFillSig = j.FillSig; st._frontierWalkComplete = j.WalkComplete; st._frontierUnlimitedWalls = j.UnlimitedWalls;
        int directCount = 0, deepCount = 0;
        for (int fi = 0; fi < j.Result.Count; fi++) if (j.Result[fi].deep) deepCount++; else directCount++;
        if (st._fJobCalc != null)
        {
            try
            {
                var fres = new System.Text.StringBuilder("[");
                for (int fi = 0; fi < j.Result.Count; fi++) { var fr = j.Result[fi]; if (fi > 0) fres.Append(','); fres.Append('[').Append(fr.t.x).Append(',').Append(fr.t.y).Append(','); AISceneJson.Str(fres, fr.dir); fres.Append(',').Append(fr.novelty).Append(',').Append(fr.cost).Append(',').Append(fr.deep ? "true" : "false").Append(']'); }
                fres.Append(']');
                AIWCalc.End(st._fJobCalc, now, new[]
                {
                    new KeyValuePair<string, string>("result", fres.ToString()),
                    new KeyValuePair<string, string>("expanded", j.Expanded.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("trapped", st._fJobTrapped ? "1" : "0"),
                });
                st._frontierCalc = st._fJobCalc;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: frontier calc record failed", e); }
        }
        else st._frontierCalc = null;
        st._fJobCalc = null;
        AIPlayerSpikeMod.Log($"BRAIN: frontier search done {how}: expanded {j.Expanded} tiles, {j.Time.ElapsedMilliseconds} ms of work, found {j.Result.Count} (direct={directCount} deep={deepCount} trapped={st._fJobTrapped} unlimitedWalls={j.UnlimitedWalls})");
    }
}
