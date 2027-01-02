using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    internal static Func<World, Entity, TunnelPlan, bool> BoatPlanStale;
    static int _slowLogged;   // scene replay S0 formal run: SCENE-SLOW lines so far (at most 20 per process)
    // One scheduler budget is shared by all characters in this Unity frame. Each yielded
    // unit includes at most 32 search expansions; a route is never reported as absent
    // merely because its allotted work ended.
    // 모드성능 S1 (설계 3-①): the budget follows the screen's frame period T (AIFrameProf.Period, the median of the last 120
    // frames): clamp(0.15·T, 0.8, 3.0) ms — 120 Hz 1.25, 60 Hz 2.5, a window held at 30 fps 3.0; the old fixed 3.0 ms
    // until a frame period is known. The turns (combat first with 2·budget, the starve guard) are AIPrepQueue's.
    internal static double PreparationBudgetMs => AIPrepBudget.Prep(AIFrameProf.Period.MedianMs);
    private static readonly AIPrepQueue _prepQueue = new AIPrepQueue();
    // 모드성능 S3: the path worker's combat lane borrowed ms of this frame's preparation share (it ran before the members' ticks)
    internal static void PrepBorrow(int frame, double ms) => _prepQueue.Borrow(frame, ms);
    // 6-끊김수정.md (검수 F2): at most this many targets and this much search work are prewarmed per build, and a target
    // is prewarmed only when the last two finished builds of the character both searched it whole in one step (a route to
    // a moving enemy changes its tile every build and is never prewarmed). 모드성능 S1: prewarm steps take the same frame
    // budget as every other step (the separate 8 ms PrewarmFrameMs is gone: it alone missed the next vsync at 120 Hz).
    private const int MaxPrewarm = 4, MaxAsked = 16;
    private const double MaxPrewarmWorkMs = 60.0;
    // 모드성능2 R2 (impl-7-r2.md): a split point inside a step that was one synchronous block (yield return R2Split); the budget is checked there
    // 모드성능2 R2: like at any other step end; a combat preparation runs on through it in the same slice (its frames as before: 전투 준비 먼저)
    internal const int R2Split = 2;   // 모드성능2 R2
    // 모드성능2 R2 검수 M2: a preparation runs on through its split points while it is a combat one or the combat mode is on (a field
    // 모드성능2 R2 검수 M2: preparation kept through a fight's start is that fight's first decision: no more frames than before R2)
    private static bool R2Through(Preparation job) => job.Combat || AICombatChoices.On;   // 모드성능2 R2
    // 모드성능2 R2 (검수 성능 의견): a field preparation does not start the piece after a split point when that piece (its last size at the
    // 모드성능2 R2: same point of this member's builds) would take the slice past its allowance + R2FitSlackMs (the over1 line); it starts
    // 모드성능2 R2: it at the next frame's slice instead (a slice always runs its first step). Only when the pieces run, not what they do.
    internal const double R2FitSlackMs = 1.0;   // 모드성능2 R2
    private static readonly Dictionary<object, Dictionary<string, double>> _r2Est = new Dictionary<object, Dictionary<string, double>>();   // 모드성능2 R2: per member, the last ms of the piece after each split point
    private static double R2Estimate(string key) => key != null && _r2Est.TryGetValue(S, out var d) && d.TryGetValue(key, out double ms) ? ms : -1;   // 모드성능2 R2
    private static void R2Learn(string key, double ms) { if (key == null) return; if (!_r2Est.TryGetValue(S, out var d)) _r2Est[S] = d = new Dictionary<string, double>(StringComparer.Ordinal); if (d.Count < 256 || d.ContainsKey(key)) d[key] = ms; }   // 모드성능2 R2
    internal enum PlanPolicy : byte { Plain = 0, WalkOnly = 1, NoExplosive = 2, BlindNormal = 3, BlindTrapped = 4 }
    private const long NoExplosiveAheadBit = 0x1000000000000000L;
    private sealed class PrewarmMemory
    {
        public (int2 t, bool walkOnly)[] LastAsked = new (int2, bool)[0];
        public (int2 t, bool walkOnly)[] Stable = new (int2, bool)[0];
    }
    // each character's memory (keyed by its State), and the preparation whose context is being built (PlanC and
    // PreparePlan read its prewarmed plans)
    private static readonly Dictionary<object, PrewarmMemory> _prewarmMemory = new Dictionary<object, PrewarmMemory>();
    private static Preparation _buildingJob;
    // 검수 F1 / S6: a failed build or a reset forgets the character's prewarm targets (the next build plans as before)
    private static void ForgetPrewarm() { if (S != null) _prewarmMemory.Remove(S); }
    private static PrewarmMemory PrewarmFor(bool create)
    {
        if (!_prewarmMemory.TryGetValue(S, out var m) && create) _prewarmMemory[S] = m = new PrewarmMemory();
        return m;
    }
    private static void RememberPrewarm(Preparation job)
    {
        var m = PrewarmFor(true);
        var stable = new List<(int2 t, bool walkOnly)>();
        foreach (var x in job.SyncAsked)
        {
            if (stable.Count >= MaxPrewarm) break;
            if (Array.Exists(m.LastAsked, y => SameAsk(x, y))) stable.Add(x);
        }
        m.Stable = stable.ToArray();
        m.LastAsked = job.SyncAsked.ToArray();
    }
    private static bool SameAsk((int2 t, bool walkOnly) a, (int2 t, bool walkOnly) b)
        => a.t.x == b.t.x && a.t.y == b.t.y && a.walkOnly == b.walkOnly;
    private static long PrewarmKey(int2 t, bool walkOnly, bool noExplosive = false)
        => PrewarmKey(t, walkOnly ? PlanPolicy.WalkOnly : noExplosive ? PlanPolicy.NoExplosive : PlanPolicy.Plain);
    private static long PrewarmKey(int2 t, PlanPolicy policy, int maxFills = -1)
    {
        long k = ((long)t.x << 32) ^ (uint)t.y;
        switch (policy)
        {
            case PlanPolicy.WalkOnly: k = WalkOnlyKey(k); break;
            case PlanPolicy.NoExplosive: k ^= NoExplosiveAheadBit; break;
            case PlanPolicy.BlindNormal: k = BlindNormalKey(k); break;
            case PlanPolicy.BlindTrapped: k = BlindTrappedKey(k); break;
        }
        return MoveBlindRules.PlanKeyWithFills(k, maxFills);
    }

    private sealed class Preparation : IDisposable
    {
        public readonly World World;
        public readonly Entity Player;
        public string Trigger;   // D1: a change kept while preparing (AIPrepRestart) puts the latest emergency reason here
        public readonly bool Breach, Combat;
        public bool Emergency;
        public bool OwnerMissing;
        public readonly string NeedReason;
        public int KeptChanges;   // D1: one bit per PrepChange kept (each logged once); any bit asks the next decision at once
        public readonly int GoalRevision, ExecutionRevision, IssueSeq;
        public readonly AISkill Running;   // 사실 수정 2026-11-09: the running action the choices are built around ("계속하기", "지금 하는 …과 같음")
        public readonly float Started;
        public readonly BuildContext Context = new BuildContext();
        public readonly Stopwatch Work = new Stopwatch();
        public AIObservation Observation;   // 모드성능 S2: set at the 4th observe stage, with Threats (a reader of one sees both)
        // 모드성능 S2 (설계 3-② 2): start:observe in four frames — 0 memory, 1 the observation, 2 the read window, 3 guidance,
        // threats and the steps; what stage 1 took waits here until stage 3 publishes it
        public int ObserveStage;
        public AIObservation Observed;
        public double ObserveHookMs; public int ObserveGc0, ObserveGc2;
        public readonly HashSet<Entity> Threats = new HashSet<Entity>();
        public List<AICandidate> Candidates;
        internal FarmBuildBox FarmBox;
        internal MaintBuildBox MaintBox;
        internal ChestBlocks ChestBlocks;
        internal FollowHostState FollowHost;
        public IEnumerator<int> Steps;
        public int Frames;
        public double MaxSliceMs;
        public int SearchCount, CapturedTiles;
        public int WindowR, FarPlans;   // 모드성능 S4: the batch's decision window radius (0: off) and its first legs (PREP window= far=)
        public long Expanded;
        public string Merge = "0/0/0/0";   // mergesearch: AITunnel.PlanBatch.MergeSummary (PREP merge=)
        public float LastProgressLogAt;
        public bool Finished;
        internal bool Disposed;
        internal int LastTickFrame;
        public int BudgetWaits;         // frames this preparation waited for the shared frame budget (no step ran)
        public readonly Dictionary<string, double> PhaseMs = new Dictionary<string, double>(StringComparer.Ordinal);
        public int SlowSteps;           // single steps over SlowStepMs (each one is a frame-profiler note)
        public string Phase;   // 모드성능2 R2: the phase its last slice ended in (AIFrameProf.Phase is one for all members: another member's slice set it since)
        public long R2Sig = long.MinValue;   // 모드성능2 R2 검수 M1: R2Sig when its last slice ended at a split point (MinValue: it did not)
        public string R2Next; public int R2Index;   // 모드성능2 R2: the key of the piece after the split point it stands at (phase #n), n since the last plain step
        // 6-끊김수정.md: the single-search routes PlanC computed whole inside one step of the last finished build of this
        // character (one 15-25 ms search each, 3-4 per build in the retest2 run) are searched again here in sliced steps
        // before the candidates; PlanC then takes the finished plan instead of running the same search in one frame.
        public (int2 t, bool walkOnly)[] PrewarmTargets;
        public readonly List<(int2 t, bool walkOnly)> SyncAsked = new List<(int2, bool)>();
        public readonly Dictionary<long, (TunnelPlan plan, string why, int red, AITunnelSearch.PlanBlockKind block, bool unseen, bool shared, bool ahead)> Prewarmed = new Dictionary<long, (TunnelPlan, string, int, AITunnelSearch.PlanBlockKind, bool, bool, bool)>();
        public int AheadHits, AheadRuns, AheadFailed;
        public double AheadMs;
        public bool HasPrewarmed(int2 t, bool walkOnly, bool noExplosive, bool shared)
            => Prewarmed.TryGetValue(PrewarmKey(t, walkOnly, noExplosive), out var pw) && pw.shared == shared;
        public int PrewarmHits, PrewarmMisses, PrewarmRuns;
        public double PrewarmWorkMs;
        public readonly AISiteTally Misses = new AISiteTally();
        public double BudgetMs;
        public bool Prewarming;
        internal AIPrepQueue.Entry Turn;
        public void NoteSyncAsk(int2 t, bool walkOnly)
        {
            if (SyncAsked.Count >= MaxAsked) return;
            foreach (var x in SyncAsked) if (SameAsk(x, (t, walkOnly))) return;
            SyncAsked.Add((t, walkOnly));
        }
        public bool TakePrewarmed(int2 t, bool walkOnly, out (TunnelPlan plan, string why, int red, AITunnelSearch.PlanBlockKind block, bool unseen, bool shared, bool ahead) pw)
            => TakePrewarmed(t, walkOnly ? PlanPolicy.WalkOnly : PlanPolicy.Plain, false, out pw);
        public bool TakePrewarmed(int2 t, bool walkOnly, bool noExplosive, bool shared, out (TunnelPlan plan, string why, int red, AITunnelSearch.PlanBlockKind block, bool unseen, bool shared, bool ahead) pw)
            => TakePrewarmed(t, walkOnly ? PlanPolicy.WalkOnly : noExplosive ? PlanPolicy.NoExplosive : PlanPolicy.Plain, shared, out pw);
        public bool TakePrewarmed(int2 t, PlanPolicy policy, bool shared, out (TunnelPlan plan, string why, int red, AITunnelSearch.PlanBlockKind block, bool unseen, bool shared, bool ahead) pw, int maxFills = -1)
        {
            long pk = PrewarmKey(t, policy, maxFills);
            if (!Prewarmed.TryGetValue(pk, out pw) || pw.shared != shared) return false;
            Prewarmed.Remove(pk);
            if (pw.ahead) AheadHits++; else PrewarmHits++;
            return true;
        }
        public Preparation(World world, Entity player, float now, string trigger, bool emergency, bool breach)
        {
            World = world; Player = player; Started = now; LastProgressLogAt = now; Trigger = trigger;
            Emergency = emergency; Breach = breach;
            GoalRevision = Revision; ExecutionRevision = S.ExecutionRevision; IssueSeq = S._issueSeq; Combat = _inCombat; NeedReason = _needReason;
            Running = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
            Turn = _prepQueue.Add(Combat, Time.frameCount);
        }
        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            _prepQueue.Remove(Turn);
            Steps?.Dispose();
            Steps = null;
            FarmBox = null;
            MaintBox = null;
            Context.Plans.Clear();
            Context.PlanToolRed.Clear();
            Context.PlanBlock.Clear();
            Context.PlanUnseen.Clear();
            Prewarmed.Clear();
            if (Context.Batch != null)
            {
                SearchCount = Context.Batch.SearchCount;
                CapturedTiles = Context.Batch.CapturedTileCount;
                WindowR = Context.Batch.WindowRadius; FarPlans = Context.Batch.FarPlans;
                Expanded = Context.Batch.ExpandedTotal;
                Merge = Context.Batch.MergeSummary();
                Context.Batch.Release();   // 할당줄이기 alloc1 (impl-5.md A1·A2): its tile tables and expansions back to their pools
            }
            Context.Batch = null;
            Context.Query = null;
        }
    }

    // The danger check of a live preparation (AIBrain.Loop; AIPrepRestart.Danger: a fight starting or ending, a health drop).
    // 재검수 1b N1: a fight starting or ending (CombatFlip) drops it whatever it has observed so far — also one that got no slice yet,
    // created behind another member's combat preparation (it waits there StarveFrames frames before its first observe stage):
    // nothing done is lost, and before the split the observation ran in the frame the preparation was created. (검수 1 M1 read it
    // from the first observe stage on, which still missed that case for 30 frames.) A health drop needs an observation's health:
    // the one taken at stage 1 (published at stage 3) — healthDropped is false until then (DangerObservation null).
    private static PrepChange DangerChange(Preparation p, bool needBreach, bool inCombat, bool healthDropped, bool needEmergency, bool reasonChanged)
        => AIPrepRestart.Danger(needBreach, p.Breach, true, p.Combat, inCombat, healthDropped, needEmergency, reasonChanged);
    private static AIObservation DangerObservation(Preparation p) => p.Observation ?? p.Observed;

    private static void CancelPreparation(string why)
    {
        var job = S.Preparation;
        if (job == null) return;
        S.Preparation = null;
        job.Dispose();
        _needCall = true;
        AIPlayerSpikeMod.Log($"BRAIN: preparation cancelled ({why}), frames {job.Frames}, work {job.Work.Elapsed.TotalMilliseconds:F1}ms");
    }

    // A retained change updates the trigger and schedules another observation after this one.
    private static bool PrepChanged(PrepChange change, string why, float now)
    {
        var job = S.Preparation;
        if (job == null || change == PrepChange.None) return false;
        if (AIPrepRestart.Restart(change, job.Combat, S.PrepRestarts))
        {
            if (change != PrepChange.Breach) S.PrepRestarts++;
            CancelPreparation($"{why}: {change}, restarts since the last pick {S.PrepRestarts}");
            return true;
        }
        if (S._needEmergency) { job.Trigger = _needReason; job.Emergency = true; }
        _needCall = true;
        int bit = 1 << (int)change;
        if ((job.KeptChanges & bit) == 0)
            AIPlayerSpikeMod.Log($"BRAIN: preparation kept ({why}: {change}; {(job.Combat ? "same fight" : $"{S.PrepRestarts} restarts since the last pick")}), frames {job.Frames}, age {now - job.Started:F2}s, trigger '{job.Trigger}'; another observation follows");
        job.KeptChanges |= bit;
        return false;
    }

    private static void StepPreparation(World server, Entity player, float now)
    {
        var job = S.Preparation;
        if (job == null) return;
        job.LastTickFrame = Time.frameCount;
        if (job.World != server || job.Player != player || job.GoalRevision != Revision || job.ExecutionRevision != S.ExecutionRevision)
        { CancelPreparation("world, goal or execution changed"); return; }
        // A different running skill needs a new observation. The original skill may have finished.
        var running = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        if (running != null && !ReferenceEquals(running, job.Running))
        { CancelPreparation($"running action changed while preparing: {job.Running?.Key ?? "none"} -> {running.Key}"); return; }
        // A work skill that was running at build start suppressed destination-approach probing; if it failed mid-build, restart immediately.
        if (job.Running != null && job.Running.Status == SkillStatus.Failed && IsDestApproachWorkSkill(job.Running))
        { CancelPreparation($"work skill failed while preparing: {job.Running.Key}"); _retryAt = now; return; }
        // 모드성능2 R2 검수 M1: one step of the old code ran in one frame; split, its pieces must read the same combat mode, script in charge and
        // 모드성능2 R2 검수 M1: open lists (R2Sig) — changed between two of its pieces, the build would mix what no old build could: built again
        if (job.R2Sig != long.MinValue && R2Sig(job) != job.R2Sig) { CancelPreparation("combat mode, script in charge or open list changed between two pieces of one step (모드성능2 R2 M1)"); _retryAt = now; return; }   // 모드성능2 R2
        // An AI denied the previous frame gets the first turn this frame. Skip a
        // departed owner after a frame so a stopped/disconnected AI cannot hold the queue.
        // 모드성능 S1: AIPrepQueue — a combat preparation first (its own 2·budget), the others share the budget, the one denied
        // last frame first among them, and one that waited StarveFrames gets half the budget at once
        double budget = PreparationBudgetMs;
        if (!_prepQueue.Allow(job.Turn, Time.frameCount, budget, out double frameLeft, out double sliceCap, out var turnWhy))
        {
            job.BudgetWaits++; AIFrameProf.Budget.Wait(turnWhy == AIPrepQueue.Why.CombatFirst);
            return;
        }
        if (turnWhy == AIPrepQueue.Why.Starved) AIFrameProf.Budget.Starved();
        var slice = Stopwatch.StartNew();
        // scene replay S0 code review F1: the recording's own main-thread work at the observation (the wide capture and the
        // memory hooks) does not count against the preparation budget, so a decision takes the same frames as without it
        // (the frame is longer by that time instead; SCENE-STATS prepTotalMs / hookMs say how much)
        double recordingMs = 0;
        var previous = _building; var previousJob = _buildingJob;
        var previousWindow = AILiveWorld.Active;
        _building = job.Context; _buildingJob = job;
        AILiveWorld.Active = job.Context.World;
        job.Work.Start();
        job.Frames++;
        try
        {
            // 모드성능 S2 (설계 3-② 2): the observation before the build in four frames (each one stage, then the slice ends):
            // 0 AIMemory.Observe, 1 AIObservation.Take, 2 ObserveWindow, 3 threats and the steps.
            // The captured position is fixed by stage 1.
            bool resumed = job.Steps != null;   // 모드성능2 R2: this slice goes on with the build (not an observe stage)
            bool observeStage = job.Steps == null;
            if (observeStage)
            {
                long ts = Stopwatch.GetTimestamp();
                int g0 = GC.CollectionCount(0);
                var part = AIFrameProf.Step();
                try
                {
                switch (job.ObserveStage)
                {
                    case 0:
                    {
                        AIFrameProf.Phase = "start:memory";
                        double hook0 = AIWState.HookMs;
                        job.ObserveGc0 = GC.CollectionCount(0); job.ObserveGc2 = GC.CollectionCount(GC.MaxGeneration);
                        try { AITravel.ObserveView(server, player, true); }
                        catch (Exception e) { AIPlayerSpikeMod.LogError("travel: observe before decision failed", e); }
                        try { AIMemory.Observe(server, player, now, true); }
                        catch (Exception e) { AIPlayerSpikeMod.LogError("memory: observe before decision failed", e); }
                        job.ObserveHookMs = AIWState.HookMs - hook0;
                        recordingMs = job.ObserveHookMs;
                        StepTimed(job, "start:memory", ts, g0);
                        break;
                    }
                    case 1:
                        AIFrameProf.Phase = "start:take";
                        job.Observed = AIObservation.Take(server, player, true, AISceneLog.On);   // S0w: with the view grid while scenes are recorded
                        StepTimed(job, "start:take", ts, g0);
                        break;
                    case 2:
                    {
                        AIFrameProf.Phase = "start:window";
                        double hookMs = job.ObserveHookMs;
                        // scene replay S0b (설계 3판 2.4, 결정 5): the read window's snapshot keys are pinned at this observation
                        try { job.Context.World = ObserveWindow(server, player, job.Observed.time, job.Observed); }
                        catch (Exception e) { AIPlayerSpikeMod.LogError("window: observe failed", e); }
                        var wide = job.Context.World?.Capture;
                        if (wide != null) wide.HookMs = hookMs;
                        recordingMs = wide?.Ms ?? 0;   // (the hooks' time was left out of stage 0's slice)
                        // S0 formal run: an observation whose recording took more than 5 ms says where (the 62.8 ms max had no detail)
                        double obsMs = hookMs + recordingMs + (job.Context.World?.SnapMs ?? 0);
                        if (AISceneLog.On) AISceneLog.ObservationCost(obsMs);
                        if (AISceneLog.On && obsMs > 5 && ++_slowLogged <= 20)
                            AIPlayerSpikeMod.Log("SCENE-SLOW observation " + AIFmt.F(obsMs, 2) + " ms: snap " + AIFmt.F(job.Context.World?.SnapMs ?? 0, 2)
                                + " state " + AIFmt.F(wide?.StateMs ?? 0, 2) + " mem " + AIFmt.F(wide?.MemMs ?? 0, 2) + " tile " + AIFmt.F(wide?.TileMs ?? 0, 2)
                                + " hooks " + AIFmt.F(hookMs, 2) + " reset " + (wide?.Frame?.Reset == true ? "yes" : "no")
                                + " gc0 +" + (GC.CollectionCount(0) - job.ObserveGc0) + " gcMax +" + (GC.CollectionCount(GC.MaxGeneration) - job.ObserveGc2));
                        StepTimed(job, "start:window", ts, g0);
                        break;
                    }
                    default:
                    {
                        AIFrameProf.Phase = "start:observe";
                        AILiveWorld.Active = job.Context.World;
                        foreach (var enemy in job.Observed.enemies)
                            if (enemy.dist <= Settings().combatRange && !AIEdge.LastAssessedCannotCome(enemy.entity)) job.Threats.Add(enemy.entity);
                        job.Observation = job.Observed;
                        bool breach = job.Breach || AIEdge.PlanActive && AIEdge.BreachPending;
                        job.PrewarmTargets = PrewarmFor(false)?.Stable;
                        job.Steps = PreparationSteps(job, breach).GetEnumerator();
                        StepTimed(job, "start:observe", ts, g0);
                        break;
                    }
                }
                }
                finally { part.End("prep"); }
                job.ObserveStage++;
                // 검수 1 M4: the last stage only makes the steps (light): the same slice goes on into the build while the
                // allowance lasts (only stages 0-2 end their slice), so the first build step is in the 4th frame, not the 5th
                if (job.Steps != null) observeStage = false;
            }
            // scene replay S0 F1: the recording's own time at the observation is not counted against the budget
            // (모드성능 S1: prewarm steps under the same allowance as the others)
            if (resumed && job.Phase != null) AIFrameProf.Phase = job.Phase;   // 모드성능2 R2: a step is named by its own build's phase
            while (!observeStage && slice.Elapsed.TotalMilliseconds - recordingMs < frameLeft && slice.Elapsed.TotalMilliseconds - recordingMs < sliceCap)
            {
                // 3-지연.md: each step is timed under the phase it started in (a slow one is a frame-profiler note)
                string phase = AIFrameProf.Phase; long t0 = Stopwatch.GetTimestamp(); int g0 = GC.CollectionCount(0);
                bool more, through = false;   // 모드성능2 R2
                var part = AIFrameProf.Step();
                try
                {
                    more = job.Steps != null && job.Steps.MoveNext();
                    while (more && job.Steps != null && !job.Disposed && R2Through(job) && job.Steps.Current == R2Split) { through = true; more = job.Steps.MoveNext(); }   // 모드성능2 R2 검수 M3: the run through is the one step timed below
                }
                finally { part.End("prep", phase); }
                StepTimed(job, phase == AIFrameProf.Phase ? phase : phase + ">" + AIFrameProf.Phase, t0, g0);
                if (!through) R2Learn(job.R2Next, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);   // 모드성능2 R2
                if (job.Disposed || job.Steps == null || S.Preparation != job) break;
                bool atSplit = more && job.Steps.Current == R2Split;   // 모드성능2 R2
                job.R2Index = atSplit ? job.R2Index + 1 : 0; job.R2Next = atSplit ? AIFrameProf.Phase + "#" + job.R2Index : null;   // 모드성능2 R2
                if (atSplit) { double est = R2Estimate(job.R2Next), used = slice.Elapsed.TotalMilliseconds - recordingMs; if (est > 0 && used + est > Math.Min(frameLeft, sliceCap) + R2FitSlackMs) break; }   // 모드성능2 R2: the next piece in the next frame
                if (more) continue;
                // A script pick is checked against the live target, resources and route before it starts.
                job.Finished = true;
                RememberPrewarm(job);   // 6-끊김수정.md: targets searched whole in this build and the last one are prewarmed next
                S.Preparation = null;
                job.Dispose();
                if (!job.OwnerMissing) BuildFinished();
                break;
            }
        }
        catch (PreparationChanged e)
        {
            CancelPreparation(e.Message);
            _retryAt = now;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("brain: incremental preparation failed", e);
            if (S.Preparation != job) return;
            CancelPreparation("preparation failed");
            if (job.GoalRevision != Revision) return;
            ForgetPrewarm();
            _retryAt = Math.Max(now, Time.realtimeSinceStartup) + Settings().waitSeconds;
            BuildFailed(server, player, e);
        }
        finally
        {
            job.Work.Stop();
            job.Phase = AIFrameProf.Phase;   // 모드성능2 R2
            job.R2Sig = S.Preparation == job && !job.Finished && job.Steps != null && job.Steps.Current == R2Split ? R2Sig(job) : long.MinValue;   // 모드성능2 R2 검수 M1
            _building = previous; _buildingJob = previousJob;
            AILiveWorld.Active = previousWindow;
            double sliceMs = slice.Elapsed.TotalMilliseconds;
            _prepQueue.Used(job.Turn, Time.frameCount, Math.Max(0, sliceMs - recordingMs));
            job.MaxSliceMs = Math.Max(job.MaxSliceMs, sliceMs);
            double cap = job.Combat ? AIPrepBudget.Combat(budget) : budget;
            if (cap > job.BudgetMs) job.BudgetMs = cap;
            AIFrameProf.Budget.Slice(Math.Max(0, sliceMs - recordingMs), cap, job.Combat);
            if (job.Finished || (S.Preparation == job && now - job.LastProgressLogAt >= 2f))
            {
                job.LastProgressLogAt = now;
                if (job.Context.Batch != null)
                {
                    job.SearchCount = job.Context.Batch.SearchCount;
                    job.CapturedTiles = job.Context.Batch.CapturedTileCount;
                    job.WindowR = job.Context.Batch.WindowRadius; job.FarPlans = job.Context.Batch.FarPlans;
                    job.Expanded = job.Context.Batch.ExpandedTotal;
                    job.Merge = job.Context.Batch.MergeSummary();
                }
                AIPlayerSpikeMod.Log($"PREP {(job.Finished ? "finished" : "progress")}: rev={job.GoalRevision} frames={job.Frames} plans={job.Context._nPlans} cached={job.Context._nPlansCached} work={job.Work.Elapsed.TotalMilliseconds:F1}ms maxSlice={job.MaxSliceMs:F2}ms trees={job.SearchCount} expanded={job.Expanded} merge={job.Merge} tiles={job.CapturedTiles} budgetWaits={job.BudgetWaits} slowSteps={job.SlowSteps} prewarm={job.PrewarmHits}/{job.PrewarmRuns}/{job.PrewarmTargets?.Length ?? 0} prewarmWork={job.PrewarmWorkMs:F1}ms unsliced={job.PrewarmMisses} budget={job.BudgetMs:F2}ms window={job.WindowR} far={job.FarPlans} coarseMs=0.0 syncMs={job.Misses.Ms:F1} ahead={job.AheadHits}/{job.AheadRuns} aheadMs={job.AheadMs:F1} aheadFail={job.AheadFailed}{(job.Combat ? " combat" : "")}");   // 재검수 1b N4: ahead searches given up on an exception (PlanC then ran them whole)
                // 모드성능 S0 (설계 3-② 1): the call sites of the whole searches inside a step of this build, once at its end
                if (job.Finished && job.Misses.N > 0) AIPlayerSpikeMod.Log($"PREP-MISS rev={job.GoalRevision} {job.Misses.Line()}");
            }
        }
    }

    // 3-지연.md: one preparation step longer than this is said in the frame profiler (it alone can make a frame long)
    // 모드성능 S0 (설계 3-①): 8 -> 2 ms, so the big steps left inside a 1.25 ms budget (120 Hz) are found by their phase
    private const double SlowStepMs = 2.0;
    private static void StepTimed(Preparation job, string phase, long t0, int g0)
    {
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        bool gcHit = GC.CollectionCount(0) != g0;
        job.PhaseMs.TryGetValue(phase, out double sum); job.PhaseMs[phase] = sum + ms;
        string tag = gcHit ? phase + "(gc)" : phase;
        AIFrameProf.Steps.Add(tag, ms);   // 모드성능2 R0 P7: the step size bands of the BUDGET line
        if (ms < SlowStepMs) return;
        job.SlowSteps++;
        AIFrameProf.Note($"prep step {ms:F1}ms at {tag}");
    }

    private static IEnumerable<int> PreparationSteps(Preparation job, bool breach)
    {
        AIFrameProf.Phase = "capture";
        job.Context.Batch = AITunnel.BeginBatch(job.World, job.Player, job.Observation.pos);
        while (!job.Context.Batch.StepCapture(32)) yield return 1;
        if (job.Context.Batch.Changed) throw new PreparationChanged(job.Context.Batch.Reason);
        yield return R2Split;   // 모드성능2 R2: the capture | the build's head (cands:sync: CandBuild, Prep)
        if (job.PrewarmTargets != null && job.PrewarmTargets.Length > 0)
        {
            AIFrameProf.Phase = "prewarm";
            foreach (var step in PrewarmPlans(job)) yield return step;
        }
        AIFrameProf.Phase = "cands";
        foreach (var step in BuildCandidateSteps(job.World, job.Player, job.Observation, breach, value => job.Candidates = value)) yield return step;
        AIFrameProf.Phase = "complete";
        foreach (var step in CompletePreparationSteps(job.World, job.Player, Time.realtimeSinceStartup, job)) yield return step;
    }

    // 6-끊김수정.md: the same single search PlanC would run (BeginSinglePlan with the same detour / walk-only flags, on the
    // same captured batch), stepped 32 units at a time so no frame runs a whole search. Kept aside (not in Plans) until
    // PlanC asks for that target, so the build's plan count and cache reads go exactly as before; unused ones are dropped.
    // 검수 F1: an exception in a prewarm search drops the character's prewarm targets and this prewarm (one log line); the
    // build goes on to the candidates as if nothing was prewarmed. 검수 F2: MaxPrewarm targets, MaxPrewarmWorkMs of search.
    private static IEnumerable<int> PrewarmPlans(Preparation job)
    {
        var batch = job.Context.Batch;
        job.Prewarming = true;
        try
        {
            foreach (var (t, walkOnly) in job.PrewarmTargets)
            {
                if (batch.SearchesReady || job.PrewarmWorkMs >= MaxPrewarmWorkMs) yield break;
                long pk = PrewarmKey(t, walkOnly);
                if (job.Context.Plans.ContainsKey(pk) || job.Prewarmed.ContainsKey(pk)) continue;
                AITunnel.PlanJob pj = null; string failed = null; bool done = false;
                long t0 = Stopwatch.GetTimestamp();
                try { pj = walkOnly ? batch.BeginSinglePlan(t, walkOnly: true) : batch.BeginSinglePlan(t); }
                catch (Exception e) { failed = e.GetType().Name + ": " + e.Message; }
                job.PrewarmRuns++;
                while (failed == null)
                {
                    try { done = pj.Step(32); }
                    catch (Exception e) { failed = e.GetType().Name + ": " + e.Message; break; }
                    job.PrewarmWorkMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    if (done) break;
                    yield return 1;
                    t0 = Stopwatch.GetTimestamp();
                }
                if (failed != null)
                {
                    try { pj?.Abandon(); } catch (Exception) { }
                    job.Prewarmed.Clear();
                    ForgetPrewarm();
                    AIPlayerSpikeMod.Log($"BRAIN: prewarm of ({t.x},{t.y}) failed ({failed}); prewarm targets dropped, the build goes on without them");
                    yield break;
                }
                if (pj.Changed) throw new PreparationChanged(pj.Reason);
                job.Prewarmed[pk] = (pj.Result, pj.Reason, AITunnel.LastToolShortRed, pj.BlockKind, pj.Result == null && pj.UnseenBlocked, false, false);
                yield return 1;
            }
        }
        finally { job.Prewarming = false; }
    }

    private sealed class PreparationChanged : Exception
    {
        public PreparationChanged(string reason) : base(reason) { }
    }

    // The expensive candidate loops warm their route before consuming it. The second
    // call (description / filtering / risk facts) uses the exact same completed plan.
    private static IEnumerable<int> PreparePlan(World server, Entity player, int2 target)
    {
        if (_building == null) { PlanC(server, player, target, out _); yield break; }
        long key = ((long)target.x << 32) ^ (uint)target.y;
        var plans = _building.Plans;
        if (plans.ContainsKey(key)) { yield return 0; yield break; }
        var batch = _building.Batch;
        if (batch != null && !batch.SearchesReady && (_building.Plans.Count >= 8 || _building.RouteCountHint >= 8))
            while (!batch.StepSearches(32)) yield return 1;
        var owner = _buildingJob != null && ReferenceEquals(_buildingJob.Context, _building) ? _buildingJob : null;
        if (batch != null && !batch.SearchesReady && owner != null && owner.TakePrewarmed(target, false, out var pw))
        {
            plans[key] = (Time.realtimeSinceStartup, batch.Start, pw.plan, pw.why, AITravel.MapRev);
            AITunnel.LastToolShortRed = pw.red; _building.PlanToolRed[key] = pw.red;
            AITunnel.LastBlockKind = pw.block; _building.PlanBlock[key] = pw.block;
            bool pwUnseen = pw.plan == null && pw.unseen;
            AITunnel.LastUnseenBlocked = pwUnseen; _building.PlanUnseen[key] = pwUnseen;
            _nPlans++;
            yield return 1;
            yield break;
        }
        var job = batch == null ? AITunnel.BeginPlan(server, player, target)
            : batch.SearchesReady ? batch.BeginPlan(target)
            : batch.BeginSinglePlan(target);
        int2 from = batch != null ? batch.Start : AIEdge.StandTile(server, AIBody.Pos(server, player));
        while (!job.Step(32)) yield return 1;
        if (job.Changed) throw new PreparationChanged(job.Reason);
        plans[key] = (Time.realtimeSinceStartup, from, job.Result, job.Reason, AITravel.MapRev);
        _building.PlanToolRed[key] = AITunnel.LastToolShortRed;
        _building.PlanBlock[key] = job.BlockKind;
        bool jobUnseen = job.Result == null && job.UnseenBlocked;
        AITunnel.LastUnseenBlocked = jobUnseen;
        _building.PlanUnseen[key] = jobUnseen;
        _nPlans++;
        yield return 1;
    }

    internal static TunnelPlan OpenPlanC(World server, Entity player, int2 target, out string why, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        var dig = PlanC(server, player, target, out why, callerFile: callerFile, callerLine: callerLine);
        if (dig == null || dig.Open) return dig;
        return PlanC(server, player, target, out why, walkOnly: true, callerFile: callerFile, callerLine: callerLine);
    }
    // the dig plan breaks an obstacle while an open known route also reaches the target (검수 F1: the dig options that
    // stood for "no open way" — the old plan had no obstacle to break and so no wall on that route). 검수 작은 것 11
    // (review-smelting.md): not when that open route is much longer than the dig way (AIMoveEstimate.OpenWayFarLonger) —
    // the dig option then stays and says the detour (OpenWayNote).
    internal static bool BreaksBesideOpenWay(World server, Entity player, int2 target, TunnelPlan dig, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        if (dig == null || dig.breaks.Count == 0) return false;
        var open = OpenPlanC(server, player, target, out _, callerFile, callerLine);
        return open != null && !AIMoveEstimate.OpenWayFarLonger(open.path.Count, dig.path.Count, dig.totalHits);
    }
    // The words of a dig option kept beside a much longer open route (검수 작은 것 11); "" when there is no open route.
    internal static string OpenWayNote(World server, Entity player, int2 target, TunnelPlan dig, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        if (dig == null || dig.breaks.Count == 0) return "";
        var open = OpenPlanC(server, player, target, out _, callerFile, callerLine);
        if (open == null || ReferenceEquals(open, dig)) return "";
        return $" 열린 우회로도 있으나 {open.path.Count}칸·약 {AIMoveEstimate.Seconds(open.path.Count):F0}초로 이 길(약 {AIMoveEstimate.Seconds(dig.path.Count, dig.totalHits):F0}초)보다 훨씬 김.";
    }

    // ---- 모드성능 S2 (설계 3-② 1): routes measured ahead
    // A candidate site that asks PlanC (or OpenPlanC) inside a build step ran the search whole in that step when the build had
    // no plan for it (plan.unsliced, one 15-110 ms step). AheadPlan runs exactly the job PlanC would begin for that ask — on the
    // same batch, of the same kind (a single search: plain, detour, walk-only or no-explosive) — in steps of 32 units before
    // the site, and keeps it aside with the prewarmed ones; PlanC then takes it: the same
    // plan, reason and tool-short reduction, and the build's Plans, plan counts and cache reads go as without it (the result
    // enters Plans only through PlanC, at the same point as before). Single searches give the same plan whatever their order
    // and slices (merge-search-tests slice). A shared-tree query is not measured ahead: once the trees are ready it is a short
    // walk back through them, and its facts (tool-short walls / unknown cells seen) count the trees' cells read by the queries
    // before it, so it must run in the build's order. An ask whose kind changed in between (the shared trees started) or that
    // the build already answers is not taken / not measured. A failed or changed ahead search keeps nothing:
    // PlanC then runs it as before (its own failure handling at the site). Outside a build these do nothing.
    // 검수1 L1: an exception inside an ahead search leaves no half-done state for PlanC: the job is abandoned (its batch
    // registration released), a merged expansion it was continuing marks itself Broken and the group starts a new one
    // (AITunnelMerge.Expansion.Step, MergeGroup.Get), and a tile whose read threw was never recorded. So PlanC searches clean:
    // a read that keeps failing throws at PlanC's site exactly as before (the same plans before it, the same exception);
    // one that failed once gives the plan of a run with no failure (merge-search-tests slice, L1).
    private static Preparation AheadOwner() => _building?.Batch != null && _buildingJob != null && ReferenceEquals(_buildingJob.Context, _building) ? _buildingJob : null;
    internal static bool AheadPeek(int2 target, bool walkOnly, bool noExplosive, out TunnelPlan plan, bool allowEdge = false, bool strictEdge = false, bool hasCloseWall = false, int maxFills = -1)
    {
        plan = null;
        var owner = AheadOwner(); if (owner == null) return false;
        var policy = ResolvePlanPolicy(walkOnly, noExplosive, allowEdge, strictEdge, hasCloseWall);
        long ck = PlanKey(target, policy, maxFills);
        if (_building.Plans.TryGetValue(ck, out var c)) { plan = c.plan; return true; }
        bool shared = policy == PlanPolicy.Plain && maxFills < 0 && _building.Batch.SearchesReady;
        if (owner.Prewarmed.TryGetValue(PrewarmKey(target, policy, maxFills), out var pw) && pw.shared == shared) { plan = pw.plan; return true; }
        return false;
    }
    internal static IEnumerable<int> AheadPlan(int2 target, bool walkOnly = false, bool noExplosive = false, bool allowEdge = false, Func<int2, ObjectID, bool> closeWall = null, bool strictEdge = false, int maxFills = -1)
    {
        var owner = AheadOwner(); if (owner == null) yield break;
        var build = _building; var batch = build.Batch;
        var policy = ResolvePlanPolicy(walkOnly, noExplosive, allowEdge, strictEdge, closeWall != null);
        if (policy != PlanPolicy.Plain && policy != PlanPolicy.WalkOnly) walkOnly = false;
        if (AheadPeek(target, walkOnly, noExplosive, out _, allowEdge, strictEdge, closeWall != null, maxFills)) yield break;
        bool shared = policy == PlanPolicy.Plain && maxFills < 0 && batch.SearchesReady;
        if (shared) yield break;
        AITunnel.PlanJob job = null; bool failed = false, done = false;
        int red0 = AITunnel.LastToolShortRed;
        var block0 = AITunnel.LastBlockKind;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            job = policy == PlanPolicy.BlindNormal || policy == PlanPolicy.BlindTrapped
                ? batch.BeginSinglePlan(target, allowEdge: allowEdge, noExplosive: noExplosive, closeWall: closeWall, strictEdge: strictEdge, maxFills: maxFills)
                : policy == PlanPolicy.WalkOnly ? batch.BeginSinglePlan(target, walkOnly: true, maxFills: maxFills)
                : policy == PlanPolicy.NoExplosive ? batch.BeginSinglePlan(target, noExplosive: true, maxFills: maxFills)
                : batch.BeginSinglePlan(target, maxFills: maxFills);
        }
        catch (Exception) { failed = true; }
        owner.AheadRuns++;
        while (!failed)
        {
            try { done = job.Step(32); }
            catch (Exception) { failed = true; break; }
            owner.AheadMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (done) break;
            yield return 1;
            t0 = Stopwatch.GetTimestamp();
        }
        if (failed || job.Changed)
        {
            if (failed) { try { job?.Abandon(); } catch (Exception) { } }
            owner.AheadFailed++;
            AITunnel.LastToolShortRed = red0;
            AITunnel.LastBlockKind = block0;
            yield break;
        }
        if (ReferenceEquals(_building, build))
            owner.Prewarmed[PrewarmKey(target, policy, maxFills)] = (job.Result, job.Reason, AITunnel.LastToolShortRed, job.BlockKind, job.Result == null && job.UnseenBlocked, shared, true);
        AITunnel.LastToolShortRed = red0;
        AITunnel.LastBlockKind = block0;
        yield return 1;
    }
    internal static IEnumerable<int> AheadOpen(int2 target)
    {
        foreach (var step in AheadPlan(target)) yield return step;
        if (!AheadPeek(target, walkOnly: false, noExplosive: false, out var dig) || dig == null || dig.Open) yield break;
        foreach (var step in AheadPlan(target, walkOnly: true)) yield return step;
    }
    internal static IEnumerable<int> AheadRetreat(int2 target)
    {
        foreach (var step in AheadOpen(target)) yield return step;
        if (!AheadPeek(target, walkOnly: false, noExplosive: false, out var dig) || dig == null || !dig.Open || !TunnelPlan.RetreatWantsWalk(dig)) yield break;
        foreach (var step in AheadPlan(target, walkOnly: true)) yield return step;
    }
    // BreaksBesideOpenWay / OpenWayNote's search for this dig plan (none when it breaks nothing)
    internal static IEnumerable<int> AheadBesides(int2 target, TunnelPlan dig)
    {
        if (dig == null || dig.breaks.Count == 0) yield break;
        foreach (var step in AheadOpen(target)) yield return step;
    }
    // a step group under a frame-profiler section (each MoveNext timed, not the frames between)
    internal static IEnumerable<int> TimedSteps(IEnumerable<int> steps, string section)
    {
        using (var e = steps.GetEnumerator())
            while (true)
            {
                bool more;
                using (AIFrameProf.S(section)) more = e.MoveNext();
                if (!more) yield break;
                yield return e.Current;
            }
    }


    internal static long WalkOnlyKey(long k) => k ^ unchecked((long)0x4000000000000000L);
    internal static long NoExplosiveKey(long k) => k ^ unchecked((long)0x2000000000000000L);
    internal static long BlindNormalKey(long k) => k ^ unchecked((long)0x0800000000000000L);
    internal static long BlindTrappedKey(long k) => k ^ unchecked((long)0x0400000000000000L);

    internal static PlanPolicy ResolvePlanPolicy(bool walkOnly, bool noExplosive, bool allowEdge, bool strictEdge, bool hasCloseWall)
    {
        if (strictEdge || hasCloseWall) return PlanPolicy.BlindNormal;
        if (allowEdge && noExplosive) return PlanPolicy.BlindTrapped;
        if (walkOnly) return PlanPolicy.WalkOnly;
        if (noExplosive) return PlanPolicy.NoExplosive;
        return PlanPolicy.Plain;
    }

    internal static long PlanKey(int2 target, PlanPolicy policy)
    {
        long k = ((long)target.x << 32) ^ (uint)target.y;
        switch (policy)
        {
            case PlanPolicy.WalkOnly: return WalkOnlyKey(k);
            case PlanPolicy.NoExplosive: return NoExplosiveKey(k);
            case PlanPolicy.BlindNormal: return BlindNormalKey(k);
            case PlanPolicy.BlindTrapped: return BlindTrappedKey(k);
            default: return k;
        }
    }

    internal static long PlanKey(int2 target, PlanPolicy policy, int maxFills)
        => MoveBlindRules.PlanKeyWithFills(PlanKey(target, policy), maxFills);

    internal static bool TryBlindCachedPlan(Dictionary<long, (float at, int2 from, TunnelPlan plan, string why, int mapRev)> plans, int2 target, bool trapped, out TunnelPlan plan, int maxFills = -1)
    {
        plan = null;
        if (plans == null) return false;
        long k = PlanKey(target, trapped ? PlanPolicy.BlindTrapped : PlanPolicy.BlindNormal, maxFills);
        if (!plans.TryGetValue(k, out var c) || c.plan == null) return false;
        plan = c.plan;
        return true;
    }

    internal sealed class SyncBatchScope : IDisposable
    {
        internal AITunnel.PlanBatch Batch;
        public void Dispose() { Batch?.Release(); Batch = null; }
    }

    internal static TunnelPlan PlanC(World server, Entity player, int2 target, out string why, bool walkOnly = false, bool noExplosive = false,
        bool allowEdge = false, Func<int2, ObjectID, bool> closeWall = null, bool strictEdge = false, int maxFills = -1,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0, AITunnel.MaterialPlans materialPlans = null, SyncBatchScope syncBatch = null)
        => PlanCCore(server, player, target, out why, out _, walkOnly, noExplosive, allowEdge, closeWall, strictEdge, maxFills, callerFile, callerLine, materialPlans, syncBatch);

    internal static TunnelPlan PlanCWithUnseen(World server, Entity player, int2 target, out string why, out bool unseenBlocked,
        bool walkOnly = false, bool noExplosive = false, bool allowEdge = false, Func<int2, ObjectID, bool> closeWall = null,
        bool strictEdge = false, int maxFills = -1, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0,
        SyncBatchScope syncBatch = null)
        => PlanCCore(server, player, target, out why, out unseenBlocked, walkOnly, noExplosive, allowEdge, closeWall, strictEdge, maxFills, callerFile, callerLine, syncBatch: syncBatch);

    private static TunnelPlan PlanCCore(World server, Entity player, int2 target, out string why, out bool unseenBlocked, bool walkOnly, bool noExplosive,
        bool allowEdge, Func<int2, ObjectID, bool> closeWall, bool strictEdge, int maxFills, string callerFile, int callerLine, AITunnel.MaterialPlans materialPlans = null, SyncBatchScope syncBatch = null)
    {
        unseenBlocked = false;
        float now = Time.realtimeSinceStartup;
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        var policy = ResolvePlanPolicy(walkOnly, noExplosive, allowEdge, strictEdge, closeWall != null);
        if (policy != PlanPolicy.Plain && policy != PlanPolicy.WalkOnly) walkOnly = false;
        long k = PlanKey(target, policy);
        if (maxFills >= 0) k = MoveBlindRules.PlanKeyWithFills(k, maxFills);
        var plans = _building != null ? _building.Plans : S._plans;
        TunnelPlan plan;
        bool okC = plans.TryGetValue(k, out var c);
        if (okC && _building == null && BoatPlanStale?.Invoke(server, player, c.plan) == true) okC = false;
        if (_building != null && okC)
        {
            _nPlansCached++;
            AITunnel.LastToolShortRed = _building.PlanToolRed.TryGetValue(k, out int red) ? red : c.plan?.toolShortRed ?? 0;
            AITunnel.LastBlockKind = _building.PlanBlock.TryGetValue(k, out var bk) ? bk : AITunnelSearch.PlanBlockKind.None;
            unseenBlocked = c.plan == null && _building.PlanUnseen.TryGetValue(k, out bool ub) && ub;
            AITunnel.LastUnseenBlocked = unseenBlocked;
            why = c.why;
            return c.plan;
        }
        int curMapRev = AITravel.MapRev;
        if (okC && c.mapRev == curMapRev && c.plan == null && now - c.at < 10f && math.cmax(math.abs(c.from - me)) <= math.max(6, (int)(math.distance((float2)me, (float2)target) / 8f)))
        {
            plan = null; why = c.why; _nPlansCached++;
            unseenBlocked = S._planUnseen.TryGetValue(k, out bool ub) && ub;
            AITunnel.LastUnseenBlocked = unseenBlocked;
        }
        else if (okC && c.mapRev == curMapRev && now - c.at < (_inCombat ? 2f : 5f) && math.cmax(math.abs(c.from - me)) <= math.max(2, (c.plan != null ? c.plan.path.Count : 0) / 10))
        {
            plan = c.plan; why = c.why; _nPlansCached++;
            unseenBlocked = plan == null && S._planUnseen.TryGetValue(k, out bool ub) && ub;
            AITunnel.LastUnseenBlocked = unseenBlocked;
        }
        else
        {
            if (_building?.Batch != null)
            {
                bool single = policy != PlanPolicy.Plain || maxFills >= 0 || !_building.Batch.SearchesReady;
                var owner = _buildingJob != null && ReferenceEquals(_buildingJob.Context, _building) ? _buildingJob : null;
                (TunnelPlan plan, string why, int red, AITunnelSearch.PlanBlockKind block, bool unseen, bool shared, bool ahead) pw = default;
                bool took = owner != null && owner.TakePrewarmed(target, policy, !single, out pw, maxFills);
                if (single && owner != null && (policy == PlanPolicy.Plain || policy == PlanPolicy.WalkOnly) && maxFills < 0 && !(took && pw.ahead)) owner.NoteSyncAsk(target, walkOnly);
                if (took)
                {
                    plan = pw.plan; why = pw.why; AITunnel.LastToolShortRed = pw.red; AITunnel.LastBlockKind = pw.block;
                    unseenBlocked = plan == null && pw.unseen;
                    AITunnel.LastUnseenBlocked = unseenBlocked;
                }
                else
                {
                    if (single && owner != null) owner.PrewarmMisses++;
                    var batchJob = policy == PlanPolicy.BlindNormal || policy == PlanPolicy.BlindTrapped
                        ? _building.Batch.BeginSinglePlan(target, allowEdge: allowEdge, noExplosive: noExplosive, closeWall: closeWall, strictEdge: strictEdge, maxFills: maxFills)
                        : policy == PlanPolicy.WalkOnly ? _building.Batch.BeginSinglePlan(target, walkOnly: true, maxFills: maxFills)
                        : policy == PlanPolicy.NoExplosive ? _building.Batch.BeginSinglePlan(target, noExplosive: true, maxFills: maxFills)
                        : maxFills < 0 && _building.Batch.SearchesReady
                        ? _building.Batch.BeginPlan(target)
                        : _building.Batch.BeginSinglePlan(target, maxFills: maxFills);
                    long u0 = Stopwatch.GetTimestamp();
                    using (AIFrameProf.S("plan.unsliced")) batchJob.RunUntilDone();
                    owner?.Misses.Add(AISiteTally.SiteOf(callerFile, callerLine), (Stopwatch.GetTimestamp() - u0) * 1000.0 / Stopwatch.Frequency);
                    if (batchJob.Changed) throw new PreparationChanged(batchJob.Reason);
                    plan = batchJob.Result;
                    why = batchJob.Reason;
                    AITunnel.LastBlockKind = batchJob.BlockKind;
                    unseenBlocked = plan == null && batchJob.UnseenBlocked;
                    AITunnel.LastUnseenBlocked = unseenBlocked;
                }
            }
            else
            {
                if (materialPlans != null && !materialPlans.Closed && _building == null && policy == PlanPolicy.Plain &&
                    !allowEdge && maxFills == -1 && !AITunnel.PlanBatch.WindowOff && !AITunnel.PlanBatch.MergeOff)
                    plan = AITunnel.PlanMaterial(server, player, target, out why, materialPlans, callerFile, callerLine);
                else if (syncBatch != null && !allowEdge && !noExplosive && closeWall == null && !strictEdge && maxFills < 0)
                {
                    if (syncBatch.Batch == null) syncBatch.Batch = AITunnel.BeginSyncBatch(server, player);
                    plan = AITunnel.PlanInBatch(ref syncBatch.Batch, server, player, target, out why, walkOnly: policy == PlanPolicy.WalkOnly, callerFile: callerFile, callerLine: callerLine);
                }
                else
                    plan = AITunnel.Plan(server, player, target, out why, allowEdge: allowEdge, walkOnly: policy == PlanPolicy.WalkOnly, noExplosive: policy != PlanPolicy.WalkOnly && noExplosive, closeWall: closeWall, strictEdge: strictEdge, maxFills: maxFills, callerFile: callerFile, callerLine: callerLine);
                unseenBlocked = plan == null && AITunnel.LastUnseenBlocked;
            }
            if (_building == null) PrunePlans(plans);
            plans[k] = (now, me, plan, why, AITravel.MapRev);
            if (_building != null) { _building.PlanToolRed[k] = AITunnel.LastToolShortRed; _building.PlanBlock[k] = AITunnel.LastBlockKind; _building.PlanUnseen[k] = unseenBlocked; }
            else S._planUnseen[k] = unseenBlocked;
            _nPlans++;
        }
        return plan;
    }

    private static void PrunePlans(Dictionary<long, (float at, int2 from, TunnelPlan plan, string why, int mapRev)> plans)
    {
        if (plans.Count < 256) return;
        long oldest = 0; float at = float.MaxValue;
        foreach (var pair in plans) if (pair.Value.at < at) { at = pair.Value.at; oldest = pair.Key; }
        plans.Remove(oldest);
        S._planUnseen.Remove(oldest);
    }
}
