// AIBrain — the farm step script's wiring (StepArea("farm"), Core/AIFarmScript.cs).
// FarmScriptLoad supplies all executable alternatives with structured FarmRowMeta, FarmScriptPickSafe
// delegates selection to FarmStepRules.Pick (single decision point, never returns false), and
// FarmScriptApply executes actions or ends the step.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    public const float FarmScriptHeartbeatSeconds = 5f;
    private const int MaxFarmApproachExhaustedPerGoal = 3;

    private static readonly (string Area, string WatchError, string Retry) FarmPickWords =
        (" area=farm", "farm script: no-progress note failed", "농사 규칙 선택 버림(");

    internal sealed class FarmRowMeta
    {
        public FarmRole Role;
        public string SeedId = "";
        public ObjectID ItemId = ObjectID.None;
        public bool UseSeeder;
        public int SeedRank = int.MaxValue;
        public int TileX, TileY;
        public int ChestX, ChestY;
        public bool IsDesignated;
        public bool IsFarmWait;
        // Start-time attempt attribution flags (written only when StartSkill actually runs).
        public FarmFetchLedger? FetchLedger;
        public bool IsRootCut;
        public bool IsDesignatedHoeWalk;
        public bool IsPlanPlantOutWalk;
        public bool IsUncheckedPlotWalk;
    }

    internal sealed class FarmBuildBox
    {
        public bool LoadFailed;
        public string LoadError = "";
        public int SuppliedActionCount;
        public readonly HashSet<string> SuppliedFarmKeys = new HashSet<string>(StringComparer.Ordinal);
        public AIFarm.Snap Snap;
        public LifeSelection Request;
        public float3 ObsPos;
        public readonly Dictionary<string, FarmRowMeta> MetaByKey = new Dictionary<string, FarmRowMeta>(StringComparer.Ordinal);
        public readonly List<AICandidate> LateDigs = new List<AICandidate>();
        public bool AnyWalking;
        public bool BudgetExhausted;
        public bool PeerClaimedDeferred;
        public bool TransientBlockedDeferred;
        public string TransientBlockedWhy = "";
        public string SelectedPlantSeed = "";
        public int EligibleCount;
        public List<int2> PlantCandidates;
        public List<int2> HeldTiles = new List<int2>();
        public List<int2> RootLeftTiles = new List<int2>();
        public AIFarm.PlantGroundCuts GroundCuts;
        public List<int2> InViewPlotsToNote = new List<int2>();
        // InViewPlotsToNote without the plots that have work in this build (FarmWorkTiles)
        public List<int2> InViewIdlePlots = new List<int2>();
        public int DryBareCount;
        public bool HasWaterWorkLeft;
        public int HarvestWaitSec;
        public bool FarmPlanExists;
        public int BagSeedCount, BagBlockCount, BagToolCount;
        public bool HasHoe, HasCan;
        public int CanWater, CanMax;
        public DestApproachProbe ApproachProbe;
        public FarmRole ApproachRole;
    }

    private sealed class FarmScriptRun : StepPickRun<FarmScriptState>
    {
        public FarmScriptRun() : base(FarmPickWords) { }
        public int GoalRev = -1;
        public AICandidate Pick;
        public FarmPick Decision;
        public FarmRow Row;
        public FarmRowMeta Meta;
        public FarmBuildBox Box;
        public FarmScriptFacts Facts;
        public bool Pending;
        public bool StatsLoggedEnd;
        public float Standing, LastFrame = -1f, LastStats = -1f;
        public int SeederBlockedRev = -1;
        public int AdoptedPlantSeedRev = -1;
        public string AdoptedPlantSeed = "";
        public float RetryUntil;
        // Forward-walking stall exemption tracking.
        public float2 LastWalkPos;
        public float LastWalkMoveAt = -999f;
        public string LastWalkKey = "";
        // Wild-seed break no-gain tracking.
        public int WildSeedBagBefore = -1;
        public string WildSeedKey = "";
        // Start-time attribution payload bound to GoalRev and exact candidate reference.
        public int PendingStartRev = -1;
        public AICandidate PendingStartCandidate;
        public string PendingStartKey = "";
        public FarmRowMeta PendingStartMeta;
        public FarmBuildBox PendingStartBox;
        // Destination approach state bound to GoalRevision.
        public int ApproachGoalRev = -1;
        public FarmRole ApproachRole;
        public string ApproachTargetKey = "";
        public string ApproachHandbackPartialKey = "";
        public int ApproachWorkMarkRev = -1;
        public int ApproachWorkConfirmed, ApproachWorkHarvested;
        public int LastApproachBlockRev = -1;
        public DestApproachBlock LastApproachBlock;
        public readonly Dictionary<string, string> ApproachDeferredKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        public int ApproachDeferredMapRev = -1;
        public readonly HashSet<string> ApproachExhaustedKeys = new HashSet<string>(StringComparer.Ordinal);
    }

    private static readonly Dictionary<string, FarmScriptRun> _fsRuns = new Dictionary<string, FarmScriptRun>(StringComparer.Ordinal);
    private static readonly bool _fsCombatInit = FarmScriptListenCombat();
    private static bool FarmScriptListenCombat()
    {
        AICombatEvents.Taken += t => FarmScriptCombatAway(t.Member);
        AICombatEvents.Released += r => FarmScriptCombatAway(r.Member);
        return true;
    }
    private static void FarmScriptCombatAway(string member)
    {
        ClearFarmRetry(member);
        if (_fsRuns.TryGetValue(member ?? "", out var r) && r.St != null) r.St.Away();
    }

    private static FarmScriptRun FsRun
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_fsRuns.TryGetValue(id, out var r)) _fsRuns[id] = r = new FarmScriptRun();
            return r;
        }
    }

    internal static bool FarmScriptGoal => Goal.IsReal && FarmStepRules.It.Owns(Goal.kind);
    internal static bool FarmScriptInCharge => FarmScriptGoal && !DestApproachOn && !AICombatChoices.On && !S._inCombat && !AITestControl.Held;
    internal static bool FarmScriptHasPlan => FarmScriptInCharge && AIBasePlan.FarmPlanExistsOrPending();

    private static void ClearFarmRetry(string memberId = null)
    {
        string id = memberId ?? AIAgent.Cur?.Id ?? "";
        if (_fsRuns.TryGetValue(id, out var run)) ClearRetryUntil(id, ref run.RetryUntil);
    }

    private static void ClearPendingStart(FarmScriptRun run)
    {
        if (run == null) return;
        run.PendingStartRev = -1;
        run.PendingStartCandidate = null;
        run.PendingStartKey = "";
        run.PendingStartMeta = null;
        run.PendingStartBox = null;
    }

    private static void FarmScriptClearPendingStartIf(AICandidate dropped)
    {
        if (dropped == null || AIAgent.Cur == null) return;
        if (_fsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) && ReferenceEquals(run.PendingStartCandidate, dropped))
            ClearPendingStart(run);
    }

    internal static void FarmScriptOnGoalEnded(float now)
    {
        if (AIAgent.Cur == null) return;
        if (!_fsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return;
        ClearPendingStart(run);
        ClearFarmRetry();
        if (run.St != null && !run.StatsLoggedEnd)
            FarmScriptStats(run, now, "end");
    }

    private static bool IsCheckDoneDeferred(World server, Entity player, int obsHp = 1)
    {
        if (_inCombat || AICombatChoices.On || AIVitals.DownLossPending || obsHp <= 0) return true;
        try
        {
            if (server != null && server.IsCreated && player != Entity.Null)
            {
                var em = server.EntityManager;
                if (em.Exists(player) && em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static void ResetFarmApproachState(FarmScriptRun run, int rev)
    {
        run.ApproachGoalRev = rev;
        run.ApproachRole = FarmRole.None;
        run.ApproachTargetKey = "";
        run.ApproachHandbackPartialKey = "";
        run.ApproachWorkMarkRev = -1;
        run.ApproachWorkConfirmed = 0;
        run.ApproachWorkHarvested = 0;
        run.LastApproachBlockRev = -1;
        run.LastApproachBlock = default;
        run.ApproachDeferredKeys.Clear();
        run.ApproachDeferredMapRev = -1;
        run.ApproachExhaustedKeys.Clear();
    }

    private static FarmScriptState FsState(FarmScriptRun run, float now)
    {
        int rev = AIGoals.GoalRevision;
        if (run.St != null && run.GoalRev == rev) return run.St;
        if (run.St != null && !run.StatsLoggedEnd) FarmScriptStats(run, now, "end");
        uint seed = run.St != null ? run.St.Seed * 1664525u + 1013904223u : (uint)Environment.TickCount ^ (uint)(AIAgent.Cur.Id ?? "").GetHashCode() ^ 0x517CC1B7u;
        run.St = new FarmScriptState(seed);
        run.GoalRev = rev;
        run.Standing = 0f;
        run.LastStats = now;
        run.StatsLoggedEnd = false;
        run.Pending = false;
        run.Pick = null;
        run.Meta = null;
        run.Box = null;
        run.Facts = null;
        run.RetryUntil = 0f;
        if (run.ApproachGoalRev != rev)
            ResetFarmApproachState(run, rev);
        ClearPendingStart(run);
        int kept = AIFarm.CheckedStepBegin();   // the checked plots of an earlier revision with the same mode, item and where stay
        AIPlayerSpikeMod.Log($"SCRIPT farm rules in charge of goal '{Goal.Text}' (rev {rev}); seed={run.St.Seed}; checked plots kept {kept} area=farm");
        return run.St;
    }

    private static void FarmScriptStats(FarmScriptRun run, float now, string why)
    {
        if (run.St == null || run.St.Decisions == 0) return;
        if (why == "end") run.StatsLoggedEnd = true;
        run.LastStats = now;
        AIPlayerSpikeMod.Log($"SCRIPT-STATS ({why}) goal rev {run.GoalRev}: {run.St.StatsText(run.Standing, 0)}; excluded now {run.St.ExcludedCount(now)} area=farm");
    }

    static partial void RegisterFarmDestApproachArea()
    {
        RegisterDestApproachArea(new DestApproachArea
        {
            Id = "farm",
            OwnsGoal = () => FarmScriptGoal,
            Probe = FarmDestApproachProbe,
            OnEnter = FarmDestApproachOnEnter,
            OnHandback = FarmDestApproachOnHandback,
            OnBlocked = FarmScriptBlockFromApproach,
        });
    }

    private static void RegisterFarmApproachCandidate(
        FarmBuildBox box, FarmRole role, int2 at, string what, bool designated, string targetKey, string routeWhy)
    {
        if (box == null) return;
        if (box.ApproachProbe.Eligible && !(designated && !box.ApproachProbe.DirectNamed))
            return;
        box.ApproachProbe = new DestApproachProbe
        {
            Eligible = true,
            DirectNamed = designated,
            HasAlternative = false,
            CanActNow = false,
            RouteSteps = -1,
            X = at.x,
            Y = at.y,
            Prefix = "농사 자리 접근",
            TargetLabel = $"{what} ({at.x},{at.y})",
            TargetKey = targetKey,
            RouteWhy = routeWhy ?? "",
            WalkOnly = false,
        };
        box.ApproachRole = role;
    }

    // Known-route GoOptionEx with destination approach candidate collection and per-map-revision deferral.
    private static bool TryFarmApproach(
        World server, Entity player, float3 me, int2 at, string what, string why, string curKey,
        FarmRole role, bool designated, ref int searchBudget, FarmBuildBox box,
        out AICandidate walk, out bool running, out bool budgetExhausted, out bool approachDeferred)
    {
        walk = null;
        running = false;
        budgetExhausted = false;
        approachDeferred = false;

        var run = FsRun;
        int rev = AIGoals.GoalRevision;
        if (run.ApproachGoalRev != rev)
            ResetFarmApproachState(run, rev);
        int mapRev = AITravel.MapRev;
        if (run.ApproachDeferredMapRev != mapRev)
        {
            run.ApproachDeferredKeys.Clear();
            run.ApproachDeferredMapRev = mapRev;
        }

        bool canApproach = Goal != null && Goal.IsReal && !Goal.byCode
            && run.ApproachExhaustedKeys.Count < MaxFarmApproachExhaustedPerGoal;
        string targetKey = $"farm:tile@{at.x},{at.y}";
        bool exhausted = IsDestApproachExhausted(targetKey);

        if (canApproach && !exhausted && run.ApproachDeferredKeys.TryGetValue(targetKey, out string deferredWhy))
        {
            RegisterFarmApproachCandidate(box, role, at, what, designated, targetKey, deferredWhy);
            approachDeferred = true;
            return false;
        }

        bool handbackPartial = run.ApproachGoalRev == rev
            && !string.IsNullOrEmpty(run.ApproachHandbackPartialKey)
            && string.Equals(run.ApproachHandbackPartialKey, targetKey, StringComparison.Ordinal);

        bool ok = AIFarm.GoOptionEx(server, player, me, at, what, why, curKey, ref searchBudget, out walk, out running, out budgetExhausted, designated, bypassPlanNone: handbackPartial);
        if (ok && !running && canApproach && !exhausted && AIWarpRuntime.HasAdvantageousWarp(server, player, at, blocked: false))
        {
            walk = null;
            RegisterFarmApproachCandidate(box, role, at, what, designated, targetKey, "워프 경유");
            approachDeferred = true;
            return false;
        }
        if (running && handbackPartial)
            run.ApproachHandbackPartialKey = "";
        if (running && box != null) box.AnyWalking = true;
        if (budgetExhausted && box != null) box.BudgetExhausted = true;
        if (ok && run.LastApproachBlockRev == rev
            && string.Equals(run.LastApproachBlock.TargetKey, targetKey, StringComparison.Ordinal))
        {
            run.LastApproachBlockRev = -1;
            run.LastApproachBlock = default;
        }
        if (!ok && !running && !budgetExhausted)
        {
            if (handbackPartial) run.ApproachHandbackPartialKey = "";
            if (canApproach && !exhausted)
            {
                string failWhy = AIFarm.LastGoFailWhy();
                run.ApproachDeferredKeys[targetKey] = failWhy ?? "";
                RegisterFarmApproachCandidate(box, role, at, what, designated, targetKey, failWhy);
                approachDeferred = true;
            }
        }
        return ok;
    }

    internal static bool IsFarmWorkSkill(AISkill cur)
        => cur is FarmSkill || cur is GroundFixSkill || cur is TakeSkill;

    private static DestApproachProbe FarmDestApproachProbe(World server, Entity player, AIObservation o, string stickyTargetKey)
    {
        if (string.IsNullOrEmpty(stickyTargetKey) || Goal == null || !Goal.IsReal || Goal.byCode)
            return default;
        if (!TryGetActiveDestApproach(out var st) || !string.Equals(st.AreaId, "farm", StringComparison.Ordinal))
            return default;

        var obs = o ?? AIObservation.Take(server, player, false);
        var target = new int2(st.X, st.Y);
        var run = FsRun;
        int rev = AIGoals.GoalRevision;
        FarmRole role = run.ApproachGoalRev == rev ? run.ApproachRole : FarmRole.None;

        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        bool canActNow;
        bool searchRoute = false;
        int routeSteps = -1;
        bool routePartial = false;

        if (IsFarmWorkSkill(cur))
        {
            canActNow = true;
        }
        else if (role == FarmRole.BaseHomeWalk)
        {
            canActNow = AIBasePlanPlace.InMain(AIBody.TileOf(obs.pos));
            searchRoute = !canActNow;
        }
        else if (AIVision.CanSee(obs.pos, target))
        {
            canActNow = AIFarm.CanWalkReachStandForScript(server, player, obs.pos, target, role);
        }
        else
        {
            canActNow = false;
            searchRoute = true;
        }

        if (searchRoute)
        {
            var stands = AIFarm.CollectGoStandsForScript(server, player, obs.pos, target);
            var plan = stands.Count > 0 ? AIApproach.FirstCached(server, player, stands, out _, out _) : null;
            bool usable = CanUseApproachPlan(plan);
            routeSteps = usable ? plan.path.Count : -1;
            routePartial = usable && plan.partial;
        }

        return new DestApproachProbe
        {
            Eligible = true,
            DirectNamed = false,
            HasAlternative = false,
            CanActNow = canActNow,
            RouteSteps = routeSteps,
            RoutePartial = routePartial,
            X = st.X,
            Y = st.Y,
            Prefix = st.Prefix,
            TargetLabel = st.TargetLabel,
            TargetKey = st.TargetKey,
            RouteWhy = st.RouteWhy,
            StationId = st.StationId,
            WalkOnly = st.WalkOnly,
        };
    }

    private static void FarmDestApproachOnEnter(World server, Entity player, DestApproachProbe probe)
    {
        var run = FsRun;
        int rev = AIGoals.GoalRevision;
        if (run.ApproachGoalRev != rev)
            ResetFarmApproachState(run, rev);
        run.ApproachHandbackPartialKey = "";
        if (!string.IsNullOrEmpty(probe.TargetKey))
            run.ApproachTargetKey = probe.TargetKey;
        run.LastApproachBlockRev = -1;
        run.LastApproachBlock = default;
    }

    private static void FarmDestApproachOnHandback(World server, Entity player, DestApproachProbe probe)
    {
        var run = FsRun;
        int rev = AIGoals.GoalRevision;
        if (run.ApproachGoalRev != rev)
            ResetFarmApproachState(run, rev);
        run.ApproachDeferredKeys.Clear();
        run.ApproachDeferredMapRev = AITravel.MapRev;
        if (probe.RouteSteps >= 0 && !probe.RoutePartial)
        {
            run.ApproachHandbackPartialKey = "";
            AIWayLayer.Memory.Planned(new int2(probe.X, probe.Y), WayPlanSays.Found, "", $"farm:go:{probe.X},{probe.Y}");
        }
        else if (probe.RouteSteps >= 0 && probe.RoutePartial && !string.IsNullOrEmpty(probe.TargetKey))
        {
            run.ApproachHandbackPartialKey = probe.TargetKey;
        }
        else
        {
            run.ApproachHandbackPartialKey = "";
        }
    }

    private static void FarmScriptBlockFromApproach(World server, Entity player, float now, DestApproachBlock block)
    {
        var run = FsRun;
        int rev = AIGoals.GoalRevision;
        if (run.ApproachGoalRev != rev)
            ResetFarmApproachState(run, rev);
        run.ApproachHandbackPartialKey = "";

        string key = block.TargetKey ?? "";
        if (!string.IsNullOrEmpty(key) && !run.ApproachExhaustedKeys.Add(key))
            return;
        if (!string.IsNullOrEmpty(key))
            run.ApproachDeferredKeys.Remove(key);

        var tile = new int2(block.X, block.Y);
        string why = block.Why ?? "";
        AIWayLayer.Memory.Planned(tile, WayPlanSays.None, why, $"farm:approach:{block.X},{block.Y}");

        if (run.ApproachRole == FarmRole.DesignatedHoeWalk)
            AIFarm.NoteHoeTileNoRoute(tile, why);
        else if (run.ApproachRole == FarmRole.PlantOutWalk)
            AIFarmSeedFetch.NoteNoWalk(rev, tile, string.IsNullOrEmpty(why) ? "가는 길 없음" : why);
        else if (run.ApproachRole == FarmRole.UncheckedPlotWalk)
            AIFarm.NoteUncheckedNoWay(tile);

        run.LastApproachBlockRev = rev;
        run.LastApproachBlock = block;
        _needCall = true;
        _needReason = "농사 목적지 접근 소진 — 다음 대안 확인";
    }

    private static void RecordFarmApproachExhausted(World server, Entity player, float now, in DestApproachProbe probe, FarmRole role)
    {
        var run = FsRun;
        int rev = AIGoals.GoalRevision;
        if (run.ApproachGoalRev != rev)
            ResetFarmApproachState(run, rev);
        run.ApproachRole = role;
        string key = probe.TargetKey ?? "";
        float elapsed = 0f, bestDist = -1f;
        var st = GetDestApproachState();
        if (st != null && st.GoalRev == rev && !string.IsNullOrEmpty(key) && st.KeyClocks.TryGetValue(key, out var clock))
        {
            elapsed = clock.NoCloserElapsed;
            bestDist = clock.BestDist;
        }
        float distNow = TryDestApproachDist(server, player, probe.X, probe.Y);
        string blocked = AIStallText.Targets(AIStallText.SplitTargets(_blockNote));
        string blockWhy = AIDestApproachRules.FormatReentryReason(
            probe.Prefix, probe.TargetLabel, probe.X, probe.Y,
            AIDestApproachRules.MaxNoProgressReentries, bestDist, distNow, blocked);
        var block = new DestApproachBlock
        {
            AreaId = "farm",
            Cause = DestApproachCause.Reentry,
            Why = blockWhy,
            X = probe.X,
            Y = probe.Y,
            TargetKey = key,
            TargetLabel = probe.TargetLabel ?? "",
            StationId = probe.StationId ?? "",
            ElapsedSeconds = elapsed,
            BestDist = bestDist,
        };
        FarmScriptBlockFromApproach(server, player, now, block);
    }

    // Seeds taken at once for tiles still to till when no farm plan says how many there will be.
    private const int FarmSeedBatchNoPlan = 10;

    // StepArea("farm").Load: runs after InventoryChoiceSurface.
    // Supplies all executable farm alternatives with structured FarmRowMeta; propagates PreparationChanged and captures other Load exceptions.
    private static void FarmScriptLoad(World server, Entity player, AIObservation o, CandBuild b, List<AICandidate> candidates)
    {
        if (b == null || !FarmScriptInCharge) return;
        var box = new FarmBuildBox { ObsPos = o != null ? o.pos : float3.zero };
        if (_buildingJob != null) _buildingJob.FarmBox = box;

        try
        {
            var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
            string curKey = cur?.Key ?? "";
            var request = AILife.ForGoal(Goal);
            box.Request = request;

            var snap = AIFarm.Take(server, player, o.pos);
            box.Snap = snap;
            box.FarmPlanExists = AIBasePlan.FarmPlanExistsOrPending();
            box.HasHoe = AIFarm.Hoe(server, player) != ObjectID.None;
            box.HasCan = AIFarm.WaterCan(server, player, out _, out box.CanWater, out box.CanMax, out _);

            var rawBagSeeds = AIFarm.BagSeedsRaw(server, player, out int totalBagSeeds);
            box.BagSeedCount = totalBagSeeds;
            box.BagToolCount = (box.HasHoe ? 1 : 0) + (box.HasCan ? 1 : 0);
            var bagBlocks = AIFarmGroundFixRun.BlocksOf(server, player, false);
            for (int i = 0; i < bagBlocks.Count; i++) box.BagBlockCount += bagBlocks[i].N;

            string mode = Goal.mode ?? "";
            string goalItem = Goal.item != ObjectID.None ? Goal.item.ToString() : "";
            bool designated = AIFarm.IsDesignatedFarm(request, Goal.where);
            int rev = AIGoals.GoalRevision;
            _fsRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var curRun);
            bool seederBlocked = curRun != null && curRun.SeederBlockedRev == rev;
            float nowLoad = Time.realtimeSinceStartup;
            bool IsExcl(string key) => curRun?.St != null && !string.IsNullOrEmpty(key) && curRun.St.Excluded(key, nowLoad);
            int searchBudget = 8;

            var existingByKey = new Dictionary<string, AICandidate>(StringComparer.Ordinal);
            for (int i = 0; i < candidates.Count; i++)
            {
                string key = candidates[i]?.key;
                if (!string.IsNullOrEmpty(key) && !existingByKey.ContainsKey(key)) existingByKey[key] = candidates[i];
            }

            void AddCand(AICandidate c, FarmRowMeta meta)
            {
                if (c == null || string.IsNullOrEmpty(c.key) || c.key == curKey) return;
                if (box.MetaByKey.ContainsKey(c.key)) return;
                box.MetaByKey[c.key] = meta;
                if (meta != null && meta.Role != FarmRole.None)
                {
                    box.SuppliedActionCount++;
                    box.SuppliedFarmKeys.Add(c.key);
                }
                if (existingByKey.TryGetValue(c.key, out var existing))
                {
                    if (c.progress) existing.progress = true;
                }
                else
                {
                    existingByKey[c.key] = c;
                    candidates.Add(c);
                    if (c.kind == "dig" && c.exploreDig == 0 && !c.digBlind)
                        box.LateDigs.Add(c);
                }
            }

            // 1. Designated tile out-of-view walk (where == tile:x,y).
            if (AIFarm.TryTileWalkTarget(server, player, o.pos, request, out int2 tileTarget, out bool tileFill))
            {
                if (TryFarmApproach(server, player, o.pos, tileTarget, tileFill ? "기억한 물" : "기억한 밭",
                    "화면 밖·현재 상태 모름, 도착 후 재관측", curKey, FarmRole.DesignatedTileWalk, designated: true, ref searchBudget, box, out var tileGo, out _, out _, out _))
                {
                    AddCand(tileGo, new FarmRowMeta
                    {
                        Role = FarmRole.DesignatedTileWalk,
                        TileX = tileTarget.x,
                        TileY = tileTarget.y,
                        IsDesignated = true,
                    });
                }
            }

            // 2. Roots (plot-covered roots plus in-view stand/path obstacle roots, preferring immediately reachable outer roots).
            {
                var allRoots = new HashSet<int2>();
                string rootNoHand = null;
                FarmRole rootRole = FarmRole.None;
                if (string.IsNullOrEmpty(mode))
                {
                    rootRole = FarmRole.RootAuto;
                    if (snap != null)
                    {
                        foreach (var rt in snap.roots) allRoots.Add(rt);
                        if (allRoots.Count > 0) rootNoHand = snap.rootNoHand;
                    }
                }
                else if (mode == "harvest")
                {
                    rootRole = FarmRole.RootHarvest;
                }
                else if (mode == "hoe" || mode == "plant" || mode == "water")
                {
                    rootRole = mode == "hoe" ? FarmRole.RootHoe : FarmRole.RootWaterOrPlant;
                    if (designated)
                    {
                        var covered = AIFarm.RangeRootsForScript(server, player, o.pos, mode, request.Item, request.Where, snap, out string rNoHand);
                        foreach (var rt in covered) allRoots.Add(rt);
                        if (allRoots.Count > 0) rootNoHand = rNoHand;
                    }
                }
                if (rootRole != FarmRole.None)
                {
                    AIFarm.CollectObstacleRoots(server, player, o.pos, mode, request.Item, request.Where, Goal.where, snap, allRoots, out string obsNoHand);
                    if (rootNoHand == null && allRoots.Count > 0) rootNoHand = obsNoHand ?? AIFarmRoots.NoHand(server, player);
                    if (allRoots.Count > 0)
                    {
                        var rTr = new AITileReader(server);
                        var resolvedRoots = AIFarmRoots.ResolveOuterCuttable(server, player, o.pos, rTr, snap?.crops, allRoots, rootNoHand, st => b.Reachable(st) || b.DoorReachTile(st));
                        var rootCands = new List<AICandidate>();
                        AIFarmRoots.ScriptCandidatesFor(server, player, o, curKey, resolvedRoots, rootNoHand, rootCands);
                        for (int i = 0; i < rootCands.Count; i++)
                        {
                            var rc = rootCands[i];
                            AddCand(rc, new FarmRowMeta
                            {
                                Role = rootRole,
                                TileX = rc.tile.x,
                                TileY = rc.tile.y,
                                IsDesignated = designated,
                                IsRootCut = true,
                            });
                        }
                    }
                }
            }

            // 3. Harvest (+ harvest farmwait).
            if (string.IsNullOrEmpty(mode) || mode == "harvest")
            {
                var hReq = string.IsNullOrEmpty(mode) ? SubReq(request, "harvest") : request;
                var hc = AIFarm.MakeActCandidateForScript(server, player, o, hReq, snap, out int hElig, out var hHeld, out bool hPeerAll, out bool hTransAll, out string hTransWhy);
                if (hPeerAll) box.PeerClaimedDeferred = true;
                if (hTransAll) { box.TransientBlockedDeferred = true; if (string.IsNullOrEmpty(box.TransientBlockedWhy)) box.TransientBlockedWhy = hTransWhy; }
                if (mode == "harvest") { box.EligibleCount = hElig; box.HeldTiles = hHeld; }
                if (hc != null)
                {
                    AddCand(hc, new FarmRowMeta
                    {
                        Role = FarmRole.Harvest,
                        TileX = hc.tile.x,
                        TileY = hc.tile.y,
                        IsDesignated = designated,
                    });
                }
                if (mode == "harvest")
                {
                    var fw = AIFarm.HarvestWaitForScript(server, o.pos, snap, request, out int wSec);
                    box.HarvestWaitSec = wSec;
                    if (fw != null)
                    {
                        AddCand(fw, new FarmRowMeta
                        {
                            Role = FarmRole.Harvest,
                            TileX = fw.tile.x,
                            TileY = fw.tile.y,
                            IsFarmWait = true,
                            IsDesignated = designated,
                        });
                    }
                }
            }

            // 4. Plant + SeedFetch + PlantOutWalk.
            if (string.IsNullOrEmpty(mode) || mode == "plant")
            {
                var pReq = string.IsNullOrEmpty(mode) ? SubReq(request, "plant") : request;
                if (mode == "plant")
                {
                    box.PlantCandidates = AIFarm.EligibleTilesForSeed(server, player, o.pos, pReq, snap, goalItem, false, out _, out box.HeldTiles);
                    box.EligibleCount = box.PlantCandidates.Count;
                }

                var rawChestSeeds = AIFarmSeedFetch.CountedChestSeeds(server, planOnly: box.FarmPlanExists);
                var demand = new FarmSeedDemand { Limit = mode == "plant" && Goal.count > 0 ? AILife.Remaining(pReq) : 0 };
                if (snap.plan != null)
                {
                    demand.TillShared.UnionWith(snap.plan.TillShared);
                    demand.TillSharedTiles = AIFarm.PlanTillSharedTiles(pReq, snap);
                }
                var asked = new HashSet<string>(StringComparer.Ordinal);
                void AskSeed(string seedKey)
                {
                    string seed = FarmSeedSelect.BaseSeedId(seedKey);
                    if (string.IsNullOrEmpty(seed) || !asked.Add(seed)) return;
                    bool excludePeerAll = !designated && string.IsNullOrEmpty(mode);
                    var tiles = AIFarm.EligibleTilesForSeed(server, player, o.pos, pReq, snap, seed, excludePeerAll, out bool peerAll, out _);
                    foreach (var t in tiles) demand.AddTile(seed, t.x, t.y);
                    if (peerAll) box.PeerClaimedDeferred = true;
                    foreach (var t in AIFarm.PlanEmptyOutForSeed(pReq, snap, seed)) demand.AddTile(seed, t.x, t.y);
                    // No mode: the step tills and plants in turn, so the seeds of the tiles it is going to till are taken along
                    // (not while other members are planting all that is empty). No farm plan: Want is every seed there is, so a batch.
                    if (string.IsNullOrEmpty(mode) && box.HasHoe && !peerAll && snap.Want > 0)
                        demand.Till[seed] = snap.plan != null ? AIFarm.PlanTillForSeed(pReq, snap, seed) : math.min(snap.Want, FarmSeedBatchNoPlan);
                }
                if (!string.IsNullOrEmpty(goalItem)) AskSeed(goalItem);
                if (snap.plan != null)
                    for (int i = 0; i < snap.plan.Order.Count; i++) AskSeed(snap.plan.Order[i]);
                for (int i = 0; i < rawBagSeeds.Count; i++) AskSeed(rawBagSeeds[i].Seed);
                for (int i = 0; i < rawChestSeeds.Count; i++) AskSeed(rawChestSeeds[i].Seed);

                var ranked = FarmSeedSelect.Rank(
                    goalItem, box.FarmPlanExists, snap.plan != null, snap.plan?.Order,
                    rawBagSeeds, totalBagSeeds, rawChestSeeds, demand);
                if (ranked.Count > 0) box.SelectedPlantSeed = ranked[0].Seed;
                else if (!string.IsNullOrEmpty(goalItem)) box.SelectedPlantSeed = goalItem;
                else if (curRun != null && curRun.AdoptedPlantSeedRev == rev && !string.IsNullOrEmpty(curRun.AdoptedPlantSeed))
                    box.SelectedPlantSeed = curRun.AdoptedPlantSeed;
                else if (snap.plan != null && snap.plan.Order.Count > 0) box.SelectedPlantSeed = snap.plan.Order[0];
                else if (!box.FarmPlanExists && rawBagSeeds.Count > 0) box.SelectedPlantSeed = rawBagSeeds[0].Seed;

                // Supply ALL ranked bag plant options (both Seeder and hand plant when Seeder applies) so Pick falls back in the same build.
                var seenPlantSeeds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < ranked.Count; i++)
                {
                    var ch = ranked[i];
                    if (ch.Source != FarmSeedSource.Bag || !seenPlantSeeds.Add(ch.Seed)) continue;
                    AIFarm.MakePlantCandidatesForScript(server, player, o, pReq, snap, ch.Seed, seederBlocked, out var seederCand, out var handCand, out bool pPeerAll, out bool pTransAll, out string pTransWhy);
                    if (pPeerAll) box.PeerClaimedDeferred = true;
                    if (pTransAll) { box.TransientBlockedDeferred = true; if (string.IsNullOrEmpty(box.TransientBlockedWhy)) box.TransientBlockedWhy = pTransWhy; }
                    if (seederCand != null)
                    {
                        AddCand(seederCand, new FarmRowMeta
                        {
                            Role = FarmRole.Plant,
                            SeedId = ch.Seed,
                            UseSeeder = true,
                            SeedRank = ch.Rank,
                            TileX = seederCand.tile.x,
                            TileY = seederCand.tile.y,
                            IsDesignated = designated,
                        });
                    }
                    if (handCand != null)
                    {
                        AddCand(handCand, new FarmRowMeta
                        {
                            Role = FarmRole.Plant,
                            SeedId = ch.Seed,
                            UseSeeder = false,
                            SeedRank = ch.Rank,
                            TileX = handCand.tile.x,
                            TileY = handCand.tile.y,
                            IsDesignated = designated,
                        });
                    }
                }

                // Supply ALL ranked chest seed fetch options via AIFarmFetch (single seed + chest binding).
                var seedOffers = new List<FarmFetchOffer>();
                AIFarmFetch.SeedFetchCandidates(server, player, o, curKey, ranked, box.FarmPlanExists, seedOffers, out bool sRun, out bool sBud, out _);
                if (sRun) box.AnyWalking = true;
                if (sBud) box.BudgetExhausted = true;
                for (int i = 0; i < seedOffers.Count; i++)
                {
                    var off = seedOffers[i];
                    AddCand(off.Candidate, new FarmRowMeta
                    {
                        Role = FarmRole.SeedFetch,
                        SeedId = off.ItemName,
                        ItemId = off.ItemId,
                        SeedRank = off.SeedRank,
                        ChestX = off.ChestX,
                        ChestY = off.ChestY,
                        FetchLedger = FarmFetchLedger.Seed,
                    });
                }

                // Plan PlantOutWalk (seen empty plan tiles out of view with seed in bag; skips excluded keys to expose next walk alternative).
                if (!designated && snap.plan != null && snap.plan.PlantOut.Count > 0)
                {
                    var outs = new List<(int x, int y)>(snap.plan.PlantOut);
                    outs.Sort((a, c2) => math.distance(o.pos.xz, new float2(a.x, a.y)).CompareTo(math.distance(o.pos.xz, new float2(c2.x, c2.y))));
                    for (int i = 0; i < outs.Count; i++)
                    {
                        var pt = new int2(outs[i].x, outs[i].y);
                        string seedWord = snap.plan.SeedOf.TryGetValue(outs[i], out var gSeed)
                            ? (gSeed == FarmPlanView.Any ? "계획 작물" : gSeed == FarmPlanView.NoPatch ? "패치 없는 계획 작물" : gSeed) : "?";
                        if (TryFarmApproach(server, player, o.pos, pt, "기억한 빈 계획 칸",
                            $"이 단계에서 본 빈 계획 칸 {snap.plan.PlantOut.Count}칸({seedWord} 칸)이 지금 화면 밖, 심을 씨앗이 가방에 있음 — 가서 심음, 도착 후 재관측",
                            curKey, FarmRole.PlantOutWalk, designated: false, ref searchBudget, box, out var poGo, out bool poRun, out bool poBud, out bool poDeferred))
                        {
                            AddCand(poGo, new FarmRowMeta
                            {
                                Role = FarmRole.PlantOutWalk,
                                TileX = pt.x,
                                TileY = pt.y,
                                IsPlanPlantOutWalk = true,
                            });
                            if (!IsExcl(poGo.key)) break;
                            continue;
                        }
                        if (poRun || poBud) break;
                        if (!poDeferred)
                            AIFarmSeedFetch.NoteNoWalk(rev, pt, "가는 길 없음");
                    }
                }
            }

            // 5. Water (including dry bare plots).
            box.DryBareCount = AIFarm.DryBareCount(server, snap, string.IsNullOrEmpty(mode) ? SubReq(request, "water") : request);
            if (string.IsNullOrEmpty(mode) || mode == "water")
            {
                var wReq = string.IsNullOrEmpty(mode) ? SubReq(request, "water") : request;
                var wc = AIFarm.MakeActCandidateForScript(server, player, o, wReq, snap, out int wElig, out var wHeld, out bool wPeerAll, out bool wTransAll, out string wTransWhy);
                if (wPeerAll) box.PeerClaimedDeferred = true;
                if (wTransAll) { box.TransientBlockedDeferred = true; if (string.IsNullOrEmpty(box.TransientBlockedWhy)) box.TransientBlockedWhy = wTransWhy; }
                if (mode == "water") { box.EligibleCount = wElig; box.HeldTiles = wHeld; }
                if (wc != null)
                {
                    AddCand(wc, new FarmRowMeta
                    {
                        Role = FarmRole.Water,
                        TileX = wc.tile.x,
                        TileY = wc.tile.y,
                        IsDesignated = designated,
                    });
                }
            }

            // 6. Fill + FillWalk (for mode == "water", only when the can is below one use AND watering work remains).
            if (mode == "water")
            {
                bool hasWork = box.EligibleCount > 0
                    || AIFarm.TryTileWalkTarget(server, player, o.pos, request, out _, out _)
                    || (snap.plots > 0 && AIFarm.FieldOutOfViewForScript(request, o.pos, out _, out _));
                if (!hasWork)
                {
                    AIFarm.UncheckedPlotsReadOnly(server, o.pos, request, snap, out _, out var farUncheckedWater);
                    if (farUncheckedWater.Count > 0) hasWork = true;
                }
                box.HasWaterWorkLeft = hasWork;
            }
            bool supplyFill = string.IsNullOrEmpty(mode)
                || mode == "fill"
                || (mode == "water" && box.HasCan && box.CanWater < AIFarm.WaterPerUse && box.HasWaterWorkLeft);
            if (supplyFill)
            {
                var fReq = mode == "fill" ? request : FillSubReq(request, detachGoal: mode == "water");
                var fc = AIFarm.MakeActCandidateForScript(server, player, o, fReq, snap, out int fElig, out var fHeld, out _, out _, out _);
                if (mode == "fill") { box.EligibleCount = fElig; box.HeldTiles = fHeld; }
                if (fc != null)
                {
                    if (mode == "water") fc.progress = true;
                    AddCand(fc, new FarmRowMeta
                    {
                        Role = FarmRole.Fill,
                        TileX = fc.tile.x,
                        TileY = fc.tile.y,
                        IsDesignated = mode == "fill" && designated,
                    });
                }
                if (AIFarmPlotOrder.CanWantsWater(box.HasCan, box.CanWater, box.CanMax)
                    && !(mode == "fill" && request.Where != null && request.Where.StartsWith("tile:", StringComparison.Ordinal)))
                {
                    var waters = AIFarm.FillWaterWalkOrder(o.pos, snap);
                    for (int i = 0; i < waters.Count; i++)
                    {
                        var wt = waters[i];
                        if (TryFarmApproach(server, player, o.pos, wt, "기억한 물",
                            $"물뿌리개 물 {box.CanWater}/{box.CanMax}, 화면에 물 없음 — 도착해 보이면 채우기 후보가 뜸(마지막 관측 {AIFarm.WaterAgo(wt)})",
                            curKey, FarmRole.FillWalk, designated: false, ref searchBudget, box, out var fGo, out bool fRun, out bool fBud, out _))
                        {
                            AddCand(fGo, new FarmRowMeta
                            {
                                Role = FarmRole.FillWalk,
                                TileX = wt.x,
                                TileY = wt.y,
                            });
                            if (!IsExcl(fGo.key)) break;
                            continue;
                        }
                        if (fRun || fBud) break;
                    }
                }
            }

            // 7. Hoe + DesignatedHoeWalk + PlanRoomOutWalk + GroundFix (always supplied alongside RoomOut) + ZoneOnlyWalk + BaseHomeWalk.
            if (string.IsNullOrEmpty(mode) || mode == "hoe")
            {
                var hoeReq = string.IsNullOrEmpty(mode) ? SubReq(request, "hoe") : request;
                var hoec = AIFarm.MakeActCandidateForScript(server, player, o, hoeReq, snap, out int hoeElig, out var hoeHeld, out bool hoePeerAll, out bool hoeTransAll, out string hoeTransWhy);
                if (hoePeerAll) box.PeerClaimedDeferred = true;
                if (hoeTransAll) { box.TransientBlockedDeferred = true; if (string.IsNullOrEmpty(box.TransientBlockedWhy)) box.TransientBlockedWhy = hoeTransWhy; }
                if (mode == "hoe") { box.EligibleCount = hoeElig; box.HeldTiles = hoeHeld; }
                if (hoec != null)
                {
                    AddCand(hoec, new FarmRowMeta
                    {
                        Role = FarmRole.Hoe,
                        TileX = hoec.tile.x,
                        TileY = hoec.tile.y,
                        IsDesignated = designated,
                    });
                }

                if (mode == "hoe" && designated && box.HasHoe)
                {
                    var unseenHoe = AIFarm.DesignatedHoeUnseenForScript(o.pos, curKey, request, out bool alreadyWalk);
                    if (alreadyWalk) box.AnyWalking = true;
                    else if (unseenHoe.Count > 0)
                        LoadDesignatedHoeWalks(server, player, o.pos, unseenHoe, curKey, ref searchBudget, box, IsExcl, AddCand);
                }

                if (!designated && box.HasHoe && snap.plan != null && snap.plan.Want > 0 && snap.plan.RoomOut.Count > 0)
                    LoadPlanRoomOutWalks(server, player, o.pos, snap.plan.RoomOut, curKey, ref searchBudget, box, IsExcl, AddCand);

                // Supply GroundFix / GroundFixTake / GroundOutWalk independently of PlanRoomOutWalk and HasHoe so Pick decides.
                if (!designated && snap.plan != null && snap.plan.GroundTodo > 0)
                {
                    var gfOffers = new List<AIFarmGroundFixRun.ScriptOffer>();
                    AIFarmGroundFixRun.OfferForScript(server, player, o, snap.plan, curKey, gfOffers, out bool gfRun, out bool gfBud);
                    if (gfRun) box.AnyWalking = true;
                    if (gfBud) box.BudgetExhausted = true;
                    for (int i = 0; i < gfOffers.Count; i++)
                    {
                        var gfo = gfOffers[i];
                        if (gfo.IsWalkOut)
                        {
                            if (TryFarmApproach(server, player, o.pos, gfo.WalkTile, "밭 바닥 고르기 칸",
                                "바닥을 고를 칸이 모두 화면 밖, 도착 후 재관측", curKey, FarmRole.GroundOutWalk, designated: false, ref searchBudget, box, out var gfWalk, out _, out _, out _))
                            {
                                AddCand(gfWalk, new FarmRowMeta
                                {
                                    Role = FarmRole.GroundOutWalk,
                                    TileX = gfo.WalkTile.x,
                                    TileY = gfo.WalkTile.y,
                                });
                            }
                        }
                        else if (gfo.FetchOffer != null)
                        {
                            AddCand(gfo.FetchOffer.Candidate, new FarmRowMeta
                            {
                                Role = FarmRole.GroundFixTake,
                                SeedId = gfo.FetchOffer.ItemName,
                                ItemId = gfo.FetchOffer.ItemId,
                                ChestX = gfo.FetchOffer.ChestX,
                                ChestY = gfo.FetchOffer.ChestY,
                                FetchLedger = FarmFetchLedger.Block,
                            });
                        }
                        else if (gfo.Candidate != null)
                        {
                            AddCand(gfo.Candidate, new FarmRowMeta
                            {
                                Role = FarmRole.GroundFix,
                                TileX = gfo.Candidate.tile.x,
                                TileY = gfo.Candidate.tile.y,
                            });
                        }
                    }
                }

                if (!designated && snap.plan == null && snap.zoneOnly != null && snap.Want > 0)
                {
                    var meTile = AIBody.TileOf(o.pos);
                    if (FarmPlanView.NearestZoneTile(AIBasePlan.FarmZoneRects(meTile), meTile.x, meTile.y, (x, y) => AIVision.CanSee(o.pos, new int2(x, y)), out var zt)
                        && TryFarmApproach(server, player, o.pos, new int2(zt.x, zt.y), "밭 구역",
                            "기지 설계의 밭 구역에 일굴 칸이 화면에 없음(밭 계획 전), 도착 후 재관측", curKey, FarmRole.ZoneOnlyWalk, designated: false, ref searchBudget, box, out var zGo, out _, out _, out _))
                    {
                        AddCand(zGo, new FarmRowMeta
                        {
                            Role = FarmRole.ZoneOnlyWalk,
                            TileX = zt.x,
                            TileY = zt.y,
                        });
                    }
                }

                if (!designated && snap.Want > 0 && AIFarmPlotBook.BaseToWalk(snap, out int2 home)
                    && TryFarmApproach(server, player, o.pos, home, "기지 밭 자리",
                        "돌볼 기지 밖에 서 있음 — 기지에 들어가 그 기지의 밭 자리를 봄", curKey, FarmRole.BaseHomeWalk, designated: false, ref searchBudget, box, out var hGo, out _, out _, out _))
                {
                    AddCand(hGo, new FarmRowMeta
                    {
                        Role = FarmRole.BaseHomeWalk,
                        TileX = home.x,
                        TileY = home.y,
                    });
                }
            }

            // 8. Wild seeds (mode == "" && !SeedsAvail).
            if (string.IsNullOrEmpty(mode) && !snap.SeedsAvail && AIFarm.WildSeedCount(server, o.pos, snap) > 0)
            {
                var wilds = new List<AICandidate>();
                AIFarm.AddWildSeedOptionsForScript(server, player, o.pos, curKey, wilds);
                for (int i = 0; i < wilds.Count; i++)
                {
                    var wc = wilds[i];
                    AddCand(wc, new FarmRowMeta
                    {
                        Role = FarmRole.WildSeed,
                        TileX = wc.tile.x,
                        TileY = wc.tile.y,
                    });
                }
            }

            // 9. FieldWalk (out-of-view field with otherKnownRoute fallback and excluded-key skip).
            if (mode != "fill" && snap.plots > 0 && AIFarm.FieldOutOfViewForScript(request, o.pos, out int2 fieldCentre, out var fieldOut))
            {
                var fieldTargets = new List<int2> { fieldCentre };
                for (int i = 0; i < fieldOut.Count; i++)
                    if (!fieldOut[i].Equals(fieldCentre)) fieldTargets.Add(fieldOut[i]);
                int deferredInLoop = 0;
                for (int i = 0; i < fieldTargets.Count; i++)
                {
                    var ft = fieldTargets[i];
                    if (TryFarmApproach(server, player, o.pos, ft, "밭",
                        "화면 밖·현재 상태 모름, 도착 후 재관측", curKey, FarmRole.FieldWalk, designated, ref searchBudget, box, out var fGo, out bool fRun, out bool fBud, out bool fDeferred))
                    {
                        AddCand(fGo, new FarmRowMeta
                        {
                            Role = FarmRole.FieldWalk,
                            TileX = ft.x,
                            TileY = ft.y,
                            IsDesignated = designated,
                        });
                        if (!IsExcl(fGo.key)) break;
                        continue;
                    }
                    if (fRun || fBud) break;
                    if (designated && fDeferred && ++deferredInLoop >= 3) break;
                }
            }

            // 10. UncheckedPlotWalk and the build's idle plots in view (Load notes no plot checked: NotePlotsChecked runs when a row starts and when a farm skill ends).
            if (mode != "fill" && mode != "hoe")
            {
                AIFarm.UncheckedPlotsReadOnly(server, o.pos, request, snap, out var inViewToNote, out var farUnchecked);
                box.InViewPlotsToNote = inViewToNote;
                var work = FarmWorkTiles(server, player, o.pos, request, snap);
                box.InViewIdlePlots = inViewToNote.FindAll(t => !work.Contains(t));
                int deferredInLoop = 0;
                for (int i = 0; i < farUnchecked.Count; i++)
                {
                    var ut = farUnchecked[i];
                    if (TryFarmApproach(server, player, o.pos, ut, "기억한 밭(이 단계에서 아직 확인 안 함)",
                        "보이는 범위에 할 칸이 없음 — 화면 밖 밭의 지금 상태를 보러 감, 도착 후 재관측", curKey, FarmRole.UncheckedPlotWalk, designated, ref searchBudget, box, out var uGo, out bool uRun, out bool uBud, out bool uDeferred))
                    {
                        AddCand(uGo, new FarmRowMeta
                        {
                            Role = FarmRole.UncheckedPlotWalk,
                            TileX = ut.x,
                            TileY = ut.y,
                            IsDesignated = designated,
                            IsUncheckedPlotWalk = true,
                        });
                        if (!IsExcl(uGo.key)) break;
                        continue;
                    }
                    if (uRun || uBud) break;
                    if (uDeferred)
                    {
                        if (designated && ++deferredInLoop >= 3) break;
                        continue;
                    }
                    AIFarm.NoteUncheckedNoWay(ut);
                }
            }
        }
        catch (PreparationChanged)
        {
            throw;
        }
        catch (Exception e)
        {
            box.LoadFailed = true;
            box.LoadError = e.GetType().Name + ": " + e.Message;
            AIPlayerSpikeMod.LogError("farm script: load failed", e);
        }
    }

    // Evaluates unseen designated-hoe walk targets with per-build deferral capping before recording permanent no-route notes.
    private static void LoadDesignatedHoeWalks(
        World server, Entity player, float3 me, IReadOnlyList<int2> unseenHoe, string curKey,
        ref int searchBudget, FarmBuildBox box, Func<string, bool> isExcl, Action<AICandidate, FarmRowMeta> addCand)
    {
        if (unseenHoe == null || unseenHoe.Count == 0) return;
        bool anyFound = false;
        int deferredInLoop = 0;
        var failReasons = new List<string>();
        for (int i = 0; i < unseenHoe.Count; i++)
        {
            var ut = unseenHoe[i];
            if (TryFarmApproach(server, player, me, ut, "지정 일굴 칸",
                "지정한 범위의 화면 밖 칸으로 이동 후 재관측", curKey, FarmRole.DesignatedHoeWalk, designated: true, ref searchBudget, box, out var dhGo, out bool dhRun, out bool dhBud, out bool dhDeferred))
            {
                addCand(dhGo, new FarmRowMeta
                {
                    Role = FarmRole.DesignatedHoeWalk,
                    TileX = ut.x,
                    TileY = ut.y,
                    IsDesignated = true,
                    IsDesignatedHoeWalk = true,
                });
                anyFound = true;
                if (!isExcl(dhGo.key)) break;
                continue;
            }
            if (dhRun || dhBud) { anyFound = true; break; }
            if (dhDeferred)
            {
                anyFound = true;
                if (++deferredInLoop >= 3) break;
                continue;
            }
            string goWhy = AIFarm.LastGoFailWhy();
            AIFarm.NoteHoeTileNoRoute(ut, goWhy);
            if (!string.IsNullOrEmpty(goWhy) && failReasons.Count < 3) failReasons.Add($"({ut.x},{ut.y}) {goWhy}");
        }
        if (!anyFound && failReasons.Count > 0)
            AIFarm.NoteHoeWalkNoRoute(string.Join("; ", failReasons));
    }

    // Evaluates all non-designated out-of-view plan hoe tiles sorted by distance across builds without truncating the candidate list.
    private static void LoadPlanRoomOutWalks(
        World server, Entity player, float3 me, IReadOnlyList<(int x, int y)> roomOut, string curKey,
        ref int searchBudget, FarmBuildBox box, Func<string, bool> isExcl, Action<AICandidate, FarmRowMeta> addCand)
    {
        if (roomOut == null || roomOut.Count == 0) return;
        var rooms = new List<(int x, int y)>(roomOut);
        rooms.Sort((a, c2) => math.distance(me.xz, new float2(a.x, a.y)).CompareTo(math.distance(me.xz, new float2(c2.x, c2.y))));
        for (int i = 0; i < rooms.Count; i++)
        {
            var rt = new int2(rooms[i].x, rooms[i].y);
            if (TryFarmApproach(server, player, me, rt, "밭 구역",
                $"밭 계획의 남은 일굴 칸 {roomOut.Count}칸이 모두 화면 밖, 도착 후 재관측",
                curKey, FarmRole.PlanRoomOutWalk, designated: false, ref searchBudget, box, out var rGo, out bool rRun, out bool rBud, out _))
            {
                addCand(rGo, new FarmRowMeta
                {
                    Role = FarmRole.PlanRoomOutWalk,
                    TileX = rt.x,
                    TileY = rt.y,
                });
                if (!isExcl(rGo.key)) break;
                continue;
            }
            if (rRun || rBud) break;
        }
    }

    private static LifeSelection SubReq(LifeSelection baseReq, string subMode)
    {
        var q = baseReq.Copy();
        q.Mode = subMode;
        if (string.IsNullOrEmpty(q.Where)) q.Where = "farm";
        return q;
    }

    private static LifeSelection FillSubReq(LifeSelection baseReq, bool detachGoal)
    {
        var q = baseReq.Copy();
        q.Mode = "fill";
        q.Where = "";
        q.Item = "";
        if (detachGoal)
        {
            q.MatchesGoal = false;
            q.Goal = null;
            q.RequestedCount = 1;
        }
        return q;
    }

    // The plots with work for this farm step now: the act's tiles by AIFarm.Eligible (no mode: harvest, plant and water
    // together, as Load builds their rows) and the plots a big root covers. A plot outside this set is seen with nothing to do.
    private static HashSet<int2> FarmWorkTiles(World server, Entity player, float3 me, LifeSelection request, AIFarm.Snap snap)
    {
        var work = new HashSet<int2>();
        if (request == null || snap == null) return work;
        if (string.IsNullOrEmpty(request.Mode))
        {
            foreach (string sub in new[] { "harvest", "plant", "water" })
                work.UnionWith(AIFarm.EligibleForScript(server, player, me, SubReq(request, sub), snap, out _));
        }
        else work.UnionWith(AIFarm.EligibleForScript(server, player, me, request, snap, out _));
        work.UnionWith(snap.roots);
        return work;
    }

    // Sliced route/edge/explosive inspection for newly added late dig candidates ONLY.
    private static IEnumerable<int> InspectLateDigSteps(World server, Entity player, List<AICandidate> lateDigs)
    {
        if (lateDigs == null || lateDigs.Count == 0) yield break;
        foreach (var c in lateDigs)
            if (c.kind == "dig" && c.exploreDig == 0 && !c.digBlind)
                foreach (var step in PreparePlan(server, player, c.tile)) yield return step;

        // The cached plan is asked again here: PlanC sets AITunnel.LastToolShortRed / LastBlockKind / LastUnseenBlocked on a cache hit too.
        if (AIEdge.AnyPlanActive)
        {
            foreach (var c in lateDigs)
            {
                try
                {
                    if (c.kind == "dig" && c.digEdgeOk == null && c.exploreDig == 0)
                        PlanC(server, player, c.tile, out _);
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("farm script: late dig edge fact failed", e); }
                yield return 0;
            }
        }

        foreach (var c in lateDigs)
        {
            if (c.kind != "dig" || c.exploreDig != 0 || c.digBlind) continue;
            if (AheadPeek(c.tile, walkOnly: false, noExplosive: false, out var p0) && p0 != null && AIWallRisk.RouteText(p0, q => q.RiskText(server)) != "")
                foreach (var step in AheadPlan(c.tile, noExplosive: true)) yield return step;
            try
            {
                var plan = PlanC(server, player, c.tile, out _);
                string risk = AIWallRisk.RouteText(plan, p => p.RiskText(server));
                if (risk != "")
                {
                    var round = PlanC(server, player, c.tile, out _, noExplosive: true);
                    if (round != null && AIDetonateRules.AvoidWayOk(round.path.Count, plan.path.Count))
                    {
                        c.digAvoidExplosive = true;
                        risk = "";
                    }
                }
                c.digExplosive = risk != "";
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("farm script: late dig wall risk failed", e); }
            yield return 0;
        }
    }

    // Every frame: clear retry if combat takes over, track walk movement and standing stats.
    private static void FarmScriptFrame(World server, Entity player, float now, bool running)
    {
        var run = FsRun;
        float dt = run.LastFrame < 0f ? 0f : math.min(0.5f, now - run.LastFrame);
        run.LastFrame = now;

        if (!FarmScriptInCharge)
        {
            ClearFarmRetry();
            if (run.St != null) run.St.Away();
            return;
        }

        // Track genuine forward progress while any farm-step skill is running so long walks (e.g. TunnelSkill, TakeSkill, FarmSkill, GroundFixSkill) are exempt from stall timeout.
        var cur = running ? AIBody.Current : null;
        if (cur != null)
        {
            try { TrackFarmWalkForward(run, cur, AIBody.Pos(server, player).xz, now); }
            catch { }
        }
        else
        {
            TrackFarmWalkForward(run, null, float2.zero, now);
        }

        if (run.St == null) return;
        if (!running) run.Standing += dt;
        if (run.GoalRev == AIGoals.GoalRevision && now - run.LastStats >= 60f) FarmScriptStats(run, now, "60s");
    }

    private static void TrackFarmWalkForward(FarmScriptRun run, AISkill cur, float2 pos, float now)
    {
        if (run == null) return;
        if (cur != null)
        {
            string key = cur.Key ?? "";
            if (run.LastWalkKey != key)
            {
                run.LastWalkKey = key;
                run.LastWalkPos = pos;
                run.LastWalkMoveAt = -999f;
            }
            else if (math.distance(pos, run.LastWalkPos) >= 0.4f)
            {
                run.LastWalkPos = pos;
                run.LastWalkMoveAt = now;
            }
        }
        else
        {
            run.LastWalkKey = "";
            run.LastWalkMoveAt = -999f;
        }
    }

    private static bool IsFarmWalkingForward(FarmScriptRun run, AISkill cur, float now)
        => cur != null && run != null && (now - run.LastWalkMoveAt < 5f);

    // Called ONLY from AIBrain.Apply right when StartSkill actually starts a skill.
    internal static void FarmScriptOnStarting(World server, Entity player, AICandidate c, AISkill s)
    {
        if (c == null || s == null || AIAgent.Cur == null) return;
        if (!_fsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return;
        if (run.PendingStartMeta == null
            || run.PendingStartRev != AIGoals.GoalRevision
            || !ReferenceEquals(run.PendingStartCandidate, c)
            || run.PendingStartKey != c.key)
            return;

        var meta = run.PendingStartMeta;
        var box = run.PendingStartBox;
        ClearPendingStart(run);
        if (run.ApproachGoalRev == AIGoals.GoalRevision)
            run.ApproachHandbackPartialKey = "";

        try
        {
            if (meta.IsRootCut) AIFarmRoots.NoteOffered(new int2(meta.TileX, meta.TileY));
            if (meta.FetchLedger.HasValue)
                AIFarmFetch.NoteStarted(server, player, s, meta.FetchLedger.Value, s.Key ?? c.key, meta.SeedId, meta.ItemId, meta.ChestX, meta.ChestY);
            if (meta.IsPlanPlantOutWalk)
                AIFarmFetch.NotePlantOutWalkStarted(s, new int2(meta.TileX, meta.TileY));
            if (meta.IsDesignatedHoeWalk)
                AIFarm.NoteHoeWalkStarted(s.Key ?? c.key, new int2(meta.TileX, meta.TileY));
            if (box != null && box.Snap != null)
            {
                // the unchecked plot walk notes every range plot in view; any other farm row the ones with nothing to do
                int inView = box.InViewPlotsToNote.Count, work = inView - box.InViewIdlePlots.Count;
                if (meta.IsUncheckedPlotWalk)
                    AIFarm.NotePlotsChecked(server, box.ObsPos, box.Request, box.Snap, box.InViewPlotsToNote, "start-walk", inView, work);
                else
                    AIFarm.NotePlotsChecked(server, box.ObsPos, box.Request, box.Snap, box.InViewIdlePlots, "start", inView, work);
            }
            if (meta.Role == FarmRole.Plant && !string.IsNullOrEmpty(meta.SeedId))
            {
                run.AdoptedPlantSeedRev = AIGoals.GoalRevision;
                run.AdoptedPlantSeed = meta.SeedId;
                AIFarm.SetScriptPlantSeed(meta.SeedId);
            }
            if (meta.Role == FarmRole.WildSeed)
            {
                run.WildSeedKey = s.Key ?? c.key ?? "";
                AIFarm.BagSeedsRaw(server, player, out run.WildSeedBagBefore);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("farm script: start attribution failed", e); }
    }

    // From OnSkillEnded (StepScriptEnded): settles fetch receipts, hoe walks, Seeder fallback, and FarmScriptState.
    private static void FarmScriptEnded(AISkill s, float now)
    {
        AIFarmFetch.Ended(s);
        AIFarm.NoteHoeWalkEnded(s);
        if (s == null || AIAgent.Cur == null) return;
        if (!_fsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return;

        if (s is FarmSkill fs && fs.SeederBlocked && FarmScriptGoal)
        {
            run.SeederBlockedRev = AIGoals.GoalRevision;
            AIPlayerSpikeMod.Log($"SCRIPT farm seeder disabled for goal rev {run.SeederBlockedRev}; next tick falls back to hand plant area=farm");
        }

        if (!FarmScriptGoal || string.IsNullOrEmpty(s.Key) || run.St == null || run.GoalRev != AIGoals.GoalRevision) return;

        int endStatus = s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2;
        bool noGain = false;
        if (endStatus == 0 && !string.IsNullOrEmpty(run.WildSeedKey) && run.WildSeedKey == s.Key)
        {
            run.WildSeedKey = "";
            if (AIGoalCountSources.Current(out var cw, out var cp))
            {
                AIFarm.BagSeedsRaw(cw, cp, out int afterBag);
                if (afterBag <= run.WildSeedBagBefore) noGain = true;
            }
            run.WildSeedBagBefore = -1;
        }

        if (s is EatSkill fmEs)
        {
            if (!fmEs.Consumed) run.St.RollbackUnappliedEat(s.Key);
            else run.St.ClearEatCommit();
            if (fmEs.FailedByCooldown) { run.St.ClearCommit(); return; }
        }
        try { run.St.NoteEnd(s.Key, endStatus, s.Reason, noGain, now, FarmScriptParams.For(AIAgent.Cur.Id), s.End); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("farm script: end note failed", e); }

        if (s is FarmSkill done)
        {
            try { FarmScriptNoteDoneTiles(done); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("farm script: done tiles check note failed", e); }
        }
    }

    // A farm skill of the step's own act (water / harvest / plant) ended: the tiles it did are checked, but those with work
    // for the step at its end (FarmWorkTiles on a new snapshot). A step with no mode notes none here: an act there leaves
    // other acts' work (a planted tile to water, a harvested one to plant) that a tile out of view cannot show.
    private static void FarmScriptNoteDoneTiles(FarmSkill fs)
    {
        string mode = Goal.mode ?? "";
        if (fs.ActMode != mode || !(mode == "water" || mode == "harvest" || mode == "plant") || fs.CountedTiles.Count == 0) return;
        if (!AIGoalCountSources.Current(out var server, out var player)) return;
        var me = AIBody.Pos(server, player);
        var request = AILife.ForGoal(Goal);
        var snap = AIFarm.Take(server, player, me);
        var work = FarmWorkTiles(server, player, me, request, snap);
        var tiles = new List<int2>();
        foreach (var t in fs.CountedTiles) if (!work.Contains(t)) tiles.Add(t);
        AIFarm.NotePlotsChecked(server, me, request, snap, tiles, "end");
    }

    // Single decision point: NEVER returns false — every error/minimal/empty path resolves to StandRetry or Block(Stalled).
    private static bool FarmScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        try
        {
            FarmScriptPick(server, player, now, prepared, o, cands);
            return true;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("SCRIPT farm pick failed", e);
            HandleFarmScriptError(now, prepared, o, cands, e.GetType().Name + ": " + e.Message);
            return true;
        }
    }

    private static void HandleFarmScriptError(float now, Preparation prepared, AIObservation o, List<AICandidate> cands, string err)
    {
        var run = FsRun;
        var st = FsState(run, now);
        var P = FarmScriptParams.For(AIAgent.Cur.Id);
        st.ConsecutiveErrors++;
        FarmPick d;
        if (st.ConsecutiveErrors >= P.MaxConsecutiveErrors)
        {
            d = new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.Block,
                Rule = "F-내부오류막힘",
                Why = "농사 규칙 내부 오류 반복: " + err,
                BlockedWhy = "농사 규칙 내부 오류: " + err,
                BlockedKind = StepWhy.Stalled,
                Seed = st.Seed,
            };
        }
        else
        {
            d = new FarmPick
            {
                Index = -1,
                Kind = FarmPickKind.StandRetry,
                RetrySeconds = 2f,
                Rule = "F-오류재시도",
                Why = "농사 규칙 내부 오류 복구 대기(" + st.ConsecutiveErrors + "/" + P.MaxConsecutiveErrors + ")",
                Seed = st.Seed,
            };
        }
        RecordScriptDecision(now, prepared, o, cands);
        run.Pick = null;
        run.Row = null;
        run.Meta = null;
        run.Box = prepared?.FarmBox;
        run.Facts = null;
        run.Decision = d;
        run.Pending = true;
        run.Id = _reqId;
        run.Rev = Revision;
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} pick=[none] why='{d.Why}' area=farm");
    }

    // A farm block for a missing hoe or water can: its words and related items name the tool to make now (and a broken one carried),
    // one read a tool. Explicit modes: the empty verdict's nocan / tool (hoe for hoe, a can for water / fill); auto mode: the stall
    // block when the field still has that tool's work (a plot worth digging; a dry crop, bare ground or seeds to plant).
    private static void FarmMissingToolFacts(World server, Entity player, FarmScriptFacts f, FarmBuildBox box, AIFarm.Snap snap, string mode)
    {
        bool hoe, can; bool auto = mode == "";
        if (f.EmptyCode == "nocan") { hoe = false; can = !box.HasCan; }
        else if (f.EmptyCode == "tool") { hoe = !box.HasHoe && mode == "hoe" && box.EligibleCount > 0; can = !box.HasCan && mode == "water"; }
        else if (auto && !string.IsNullOrEmpty(f.StallWhy)) { hoe = !box.HasHoe && snap.Want > 0; can = !box.HasCan && (snap.dry.Count > 0 || snap.bare.Count > 0 || snap.SeedsAvail); }
        else return;
        string words = "";
        if (hoe) { words += " — " + AIToolFacts.Missing(server, player, ToolKind.Hoe, out var rh, head: auto); f.NeedToolItems.AddRange(rh); }
        if (can) { words += " — " + AIToolFacts.Missing(server, player, ToolKind.WaterCan, out var rc, head: auto); f.NeedToolItems.AddRange(rc); }
        if (words == "") return;
        if (auto) f.StallWhy += words; else f.EmptyWhy += words;
    }

    private static void FarmScriptPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = FsRun;
        var st = FsState(run, now);
        var P = FarmScriptParams.For(AIAgent.Cur.Id);
        var box = prepared?.FarmBox;

        if (box != null && box.LoadFailed)
        {
            HandleFarmScriptError(now, prepared, o, cands, box.LoadError);
            return;
        }

        var rows = new List<FarmRow>(cands != null ? cands.Count : 0);
        var metas = new List<FarmRowMeta>(cands != null ? cands.Count : 0);
        int survivingFarmRows = 0;
        if (cands != null)
        {
            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i];
                FarmRowMeta meta = null;
                if (box != null && !string.IsNullOrEmpty(c.key)) box.MetaByKey.TryGetValue(c.key, out meta);
                var r = new FarmRow
                {
                    Kind = c.kind ?? "",
                    Key = c.key ?? "",
                    ExKey = c.key ?? "",
                    Heal = c.kind == "eat" && c.combatHeal,
                    Dist = c.hasTile ? math.distance(o.pos.xz, (float2)c.tile) : 0f,
                    Role = meta != null ? meta.Role : FarmRole.None,
                    UseSeeder = meta != null && meta.UseSeeder,
                    SeedRank = meta != null ? meta.SeedRank : int.MaxValue,
                    ChestX = meta != null ? meta.ChestX : 0,
                    ChestY = meta != null ? meta.ChestY : 0,
                    IsDesignated = meta != null && meta.IsDesignated,
                    IsFarmWait = meta != null && meta.IsFarmWait,
                };
                if (box != null && box.SuppliedFarmKeys.Contains(r.Key)) survivingFarmRows++;
                if (c.kind != "eat" && c.kind != "continue" && c.kind != "wait" && c.kind != "retreat" && c.kind != "away")
                    AIApproachRules.RowEnemies(c.hasTile, c.tile, o, P.DangerTiles, out r.EnemyDist, out r.OneHitEnemy);
                rows.Add(r);
                metas.Add(meta);
            }
        }

        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        string mode = Goal.mode ?? "";
        var request = box?.Request ?? AILife.ForGoal(Goal);
        var snap = box?.Snap;
        bool minimal = box == null;

        string settledPlantSeed = "";
        if (string.IsNullOrEmpty(mode) || mode == "plant")
        {
            var pReq = string.IsNullOrEmpty(mode) ? SubReq(request, "plant") : request;
            var bareArea = snap != null ? AIFarm.BareInWhereForScript(snap, pReq) : null;
            settledPlantSeed = AIFarm.ScriptPlantSeedFor(Goal, snap, bareArea, box?.SelectedPlantSeed);
        }

        int rev = AIGoals.GoalRevision;
        bool hasApproach = box != null && box.ApproachProbe.Eligible;
        string approachBlockedWhy = run.LastApproachBlockRev == rev ? (run.LastApproachBlock.Why ?? "") : "";
        bool runningUnownedTravel = cur is TravelSkill && !cur.UserCommand;

        var f = new FarmScriptFacts
        {
            Now = now,
            X = o.pos.x,
            Y = o.pos.z,
            Hp = o.health,
            MaxHp = o.maxHealth,
            Hunger = o.hunger,
            RunningKey = cur?.Key ?? "",
            ReplanPending = AIPlanner.ReplanPending,
            StepKey = $"farm:{rev}:{mode}:{Goal.item}:{Goal.where}:{Goal.count}",
            Mode = mode,
            Item = Goal.item != ObjectID.None ? Goal.item.ToString() : "",
            Count = Goal.count,
            Remaining = Goal.count > 0 ? AILife.Remaining(request) : 0,
            ConfirmedWork = AILife.ConfirmedWork(Goal),
            AreaTileCount = !minimal ? AIFarm.AreaTileCountForScript(o.pos, Goal) : 0,
            IsCountless = AIGoals.CountlessLifeMode(Goal),
            IsDesignated = AIFarm.IsDesignatedFarm(request, Goal.where),
            RequestSatisfied = AILife.RequestSatisfied(request),
            PlanActive = snap?.plan != null,
            Want = snap?.Want ?? 0,
            HasHoe = box?.HasHoe ?? false,
            HasCan = box?.HasCan ?? false,
            CanWater = box?.CanWater ?? 0,
            CanWantsWater = box != null && AIFarmPlotOrder.CanWantsWater(box.HasCan, box.CanWater, box.CanMax),
            DryCount = snap?.dry.Count ?? 0,
            WaterBareCount = box?.DryBareCount ?? 0,
            HasWaterWorkLeft = box?.HasWaterWorkLeft ?? false,
            WaterTileCount = 0,
            WaterKnownCount = AIFarm.KnownWaterCount,
            SeedsAvail = snap?.SeedsAvail ?? false,
            HarvestWaitSec = box?.HarvestWaitSec ?? 0,
            HeldCount = box?.HeldTiles.Count ?? 0,
            Running = cur != null,
            RunningUnownedTravel = runningUnownedTravel,
            AnyWalking = box?.AnyWalking ?? false,
            BudgetExhausted = box?.BudgetExhausted ?? false,
            CheckDoneDeferred = IsCheckDoneDeferred(server, player, o.health),
            RunningFarmWait = cur != null && !string.IsNullOrEmpty(cur.Key) && cur.Key.StartsWith("farmwait:", StringComparison.Ordinal),
            RunningWalkingForward = !runningUnownedTravel && IsFarmWalkingForward(run, cur, now),
            MinimalBuild = minimal,
            FilteredAllFarmRows = box != null && box.SuppliedFarmKeys.Count > 0 && survivingFarmRows == 0,
            PeerClaimedDeferred = box?.PeerClaimedDeferred ?? false,
            TransientBlockedDeferred = box?.TransientBlockedDeferred ?? false,
            TransientBlockedWhy = box?.TransientBlockedWhy ?? "",
            SelectedPlantSeed = settledPlantSeed,
            AutoFillWater = box != null && AIFarmPlotOrder.CanWantsWater(box.HasCan, box.CanWater, box.CanMax),
            BagSeedCount = box?.BagSeedCount ?? 0,
            BagBlockCount = box?.BagBlockCount ?? 0,
            BagToolCount = box?.BagToolCount ?? 0,
            PlotsCount = snap?.plots ?? 0,
            HarvestedCount = AIFarm.HarvestedCount,
            HasApproachTarget = hasApproach,
            ApproachDirectNamed = hasApproach && box.ApproachProbe.DirectNamed,
            ApproachRole = hasApproach ? box.ApproachRole : FarmRole.None,
            ApproachTargetLabel = hasApproach ? (box.ApproachProbe.TargetLabel ?? "") : "",
            ApproachBlockedWhy = approachBlockedWhy,
            CanItem = snap != null && snap.can != ObjectID.None ? snap.can.ToString() : "",
        };
        if (rows.Exists(r => r.Role == FarmRole.Fill)) f.WaterTileCount = 1;

        // Notify destination approach progress only when confirmed farm work or harvests increase.
        if (!minimal)
        {
            if (run.ApproachWorkMarkRev != rev)
            {
                run.ApproachWorkMarkRev = rev;
                run.ApproachWorkConfirmed = f.ConfirmedWork;
                run.ApproachWorkHarvested = f.HarvestedCount;
            }
            else if (f.ConfirmedWork > run.ApproachWorkConfirmed
                || f.HarvestedCount > run.ApproachWorkHarvested)
            {
                run.ApproachWorkConfirmed = Math.Max(run.ApproachWorkConfirmed, f.ConfirmedWork);
                run.ApproachWorkHarvested = Math.Max(run.ApproachWorkHarvested, f.HarvestedCount);
                if (run.ApproachGoalRev == rev && !string.IsNullOrEmpty(run.ApproachTargetKey))
                    NotifyDestApproachProgress(run.ApproachTargetKey);
            }
        }

        StepFoodFill(server, player, o, cands, rows, f);
        AIApproachRules.FillStepEnemies(o, f, P);

        if (!minimal && snap != null)
        {
            if (AIFarm.GoalDone(server, player, out var doneFact))
            {
                f.GoalDoneNow = true;
                f.GoalDoneFact = doneFact;
            }
            if (!string.IsNullOrEmpty(mode))
            {
                AIFarm.ReadEmptyFactsForScript(server, player, o.pos, request, snap, box.EligibleCount, box.PlantCandidates, box.HeldTiles, settledPlantSeed, f.NeedToolItems,
                    out string eCode, out string eWhy, out box.GroundCuts, out int rLeft, out int notDone, out var rootLeftTiles);
                f.EmptyCode = eCode;
                f.EmptyWhy = eWhy;
                f.GroundCutCount = box.GroundCuts?.Tiles.Count ?? 0;
                if (f.GroundCutCount > 0) f.SelectedPlantSeed = box.GroundCuts.Groups[0].seed.ToString();
                f.RootLeftCount = rLeft;
                f.NotDoneCount = notDone;
                box.RootLeftTiles = rootLeftTiles;
            }
            else if (!f.GoalDoneNow)
            {
                f.StallWhy = AIFarm.StallNote(server, player);
            }
            FarmMissingToolFacts(server, player, f, box, snap, mode);
        }

        // Single decision point in Core/AIFarmScript.cs!
        var d = st.Decide(rows, f, P);
        st.ConsecutiveErrors = 0;

        float prepMs = RecordScriptDecision(now, prepared, o, cands, minimal ? "농사 규칙: 최소 빌드 후 다시 살핌" : null);
        run.Pick = d.Index >= 0 && cands != null && d.Index < cands.Count ? cands[d.Index] : null;
        run.Row = d.Index >= 0 && d.Index < rows.Count ? rows[d.Index] : null;
        run.Meta = d.Index >= 0 && d.Index < metas.Count ? metas[d.Index] : null;
        run.Box = box;
        run.Facts = f;
        run.Decision = d;
        run.Pending = true;
        run.Id = _reqId;
        run.Rev = Revision;

        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} kind={d.Kind} pick={(run.Pick != null ? $"[{run.Pick.kind} {run.Pick.key}]" : "[none]")} tier={(d.Tier == "" ? "-" : d.Tier)} why='{d.Why}' choices={(cands?.Count ?? 0)} hp={o.health}/{o.maxHealth} hunger={o.hunger} running={(cur != null ? cur.Key : "-")} prep={AIFmt.F(prepMs, 1)}ms area=farm");
    }

    private static void FarmScriptApply(World server, Entity player, float now)
    {
        if (!_fsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || !run.Pending) return;
        run.Pending = false;
        var c = run.Pick;
        var d = run.Decision;
        var row = run.Row;
        var meta = run.Meta;
        var box = run.Box;
        var f = run.Facts;
        run.Pick = null; run.Row = null; run.Meta = null; run.Box = null; run.Facts = null;

        if (run.Rev != Revision || !FarmScriptGoal)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (goal changed before apply) area=farm");
            _needCall = true; _needReason = "농사 규칙 선택 버림(목표가 바뀜)";
            return;
        }
        if (!FarmScriptInCharge || StepScriptBlockedByCombat)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (no longer in charge before apply) area=farm");
            if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "농사 규칙 선택 버림(상태가 바뀜)"; }
            return;
        }

        if (d.Kind == FarmPickKind.StandRetry)
        {
            if (d.Rule == StepScriptState.RuleDangerWait) StopSkillForDangerWait(server, player, now);
            float retrySec = d.RetrySeconds > 0f ? d.RetrySeconds : FarmScriptParams.Default.RetrySeconds;
            run.RetryUntil = now + retrySec;
            _retryAt = run.RetryUntil;
            _needCall = true;
            _needReason = "농사 규칙: " + (string.IsNullOrEmpty(d.Why) ? "잠시 뒤 다시 살핌" : d.Why);
            return;
        }

        if (d.Kind == FarmPickKind.RequestApproach)
        {
            if (box == null || !box.ApproachProbe.Eligible)
            {
                float retrySec = FarmScriptParams.Default.RetrySeconds;
                run.RetryUntil = now + retrySec;
                _retryAt = run.RetryUntil;
                _needCall = true;
                _needReason = "농사 규칙: 목적지 접근 후보가 없어 다시 살핌";
                return;
            }
            var probe = box.ApproachProbe;
            int rev = AIGoals.GoalRevision;
            if (run.ApproachGoalRev != rev)
                ResetFarmApproachState(run, rev);
            run.ApproachRole = box.ApproachRole;
            run.ApproachTargetKey = probe.TargetKey ?? "";
            if (!RequestDestApproach(server, player, "farm", in probe, triggerRebuild: true))
            {
                if (IsDestApproachExhausted(probe.TargetKey))
                {
                    RecordFarmApproachExhausted(server, player, now, in probe, box.ApproachRole);
                }
                else
                {
                    float retrySec = FarmScriptParams.Default.RetrySeconds;
                    run.RetryUntil = now + retrySec;
                    _retryAt = run.RetryUntil;
                    _needCall = true;
                    _needReason = "농사 규칙: 상위 재계획 대기 중 목적지 접근 재진입 유예";
                }
            }
            return;
        }

        if (d.Kind == FarmPickKind.TriggerCheckDone)
        {
            AIGoals.CheckSoon();
            if (AIGoals.CheckDone(server, player, now))
            {
                FarmScriptStats(run, now, "end");
                return;
            }
            run.RetryUntil = now + 1f;
            _retryAt = run.RetryUntil;
            _needCall = true;
            _needReason = "농사 규칙: 완료 조건 재확인";
            return;
        }

        // Non-range countless step with remaining not-done tiles finishes through AreaVerdictFor -> StepPath.AreaEnd (blocked n/m).
        if (d.Kind == FarmPickKind.CompleteWithAreaVerdict)
        {
            var effReq = box?.Request != null ? box.Request.Copy() : AILife.ForGoal(Goal);
            if (effReq.Mode == "plant" && string.IsNullOrEmpty(effReq.Item) && f != null && !string.IsNullOrEmpty(f.SelectedPlantSeed))
                effReq.Item = f.SelectedPlantSeed;
            if (d.WriteEmptyAct && box?.Snap != null)
                AIFarm.RecordEmptyActNow(server, player, effReq, box.Snap, box.ObsPos, d.EmptyActCode, d.BlockedWhy, box.GroundCuts);
            AIFarm.RecordAreaVerdictForScript(server, player, Goal, effReq, box?.Snap, box?.HeldTiles, box?.RootLeftTiles, d.BlockedWhy, box?.GroundCuts);
            FarmScriptStats(run, now, "end");
            AIGoals.EndGoal(server, player, now, AIGoals.EndIn(StepPath.Finished, d.BlockedWhy, ExpRun.ProgramCompletedWhy), EndOrder.ClearStopReport, "농사 규칙: 안 된 칸 남음(" + d.BlockedWhy + ")");
            return;
        }

        if (d.Kind == FarmPickKind.Complete)
        {
            AIPlayerSpikeMod.Log($"GOAL completed by farm script: {d.CompletedWhy} area=farm");
            FarmScriptStats(run, now, "end");
            AIGoals.EndGoal(server, player, now, AIGoals.EndIn(StepPath.Finished, d.CompletedWhy, ExpRun.ProgramCompletedWhy), EndOrder.ClearStopReport, "농사 규칙: 단계 완료 조건 충족");
            return;
        }

        if (d.Kind == FarmPickKind.Block)
        {
            if (IsCheckDoneDeferred(server, player))
            {
                run.RetryUntil = now + 1f;
                _retryAt = run.RetryUntil;
                _needCall = true;
                _needReason = "농사 규칙: 완료 확인 보류(다운·전투)로 막힘 확정 유예";
                return;
            }
            AIGoals.CheckSoon();
            if (AIGoals.CheckDone(server, player, now))
            {
                FarmScriptStats(run, now, "end");
                return;
            }
            if (d.WriteEmptyAct && box?.Snap != null)
            {
                var effReq = box.Request != null ? box.Request.Copy() : AILife.ForGoal(Goal);
                if (effReq.Mode == "plant" && string.IsNullOrEmpty(effReq.Item) && f != null && !string.IsNullOrEmpty(f.SelectedPlantSeed))
                    effReq.Item = f.SelectedPlantSeed;
                AIFarm.RecordEmptyActNow(server, player, effReq, box.Snap, box.ObsPos, d.EmptyActCode, d.BlockedWhy, box.GroundCuts);
            }
            string shortItem = d.RelatedItems != null && d.RelatedItems.Count > 0 ? d.RelatedItems[0] : (Goal.item != ObjectID.None ? Goal.item.ToString() : "");
            int againN = AIPlanner.BlockedAgain(shortItem, now);
            string again = BlockRepeat.Phrase(againN);
            AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{d.BlockedWhy}{(again != null ? " · " + again : "")}' recheck=none area=farm");
            FarmScriptStats(run, now, "end");
            AIGoals.EndBlocked(server, player, now, d.BlockedWhy, d.BlockedKind, againN, again, d.MoveBlocked, d.RelatedItems);
            return;
        }

        if (c == null)
        {
            run.RetryUntil = now + FarmScriptParams.Default.RetrySeconds;
            _retryAt = run.RetryUntil;
            _needCall = true;
            _needReason = "농사 규칙: 고를 것이 없어 다시 살핌";
            return;
        }

        if (!run.Recheck(server, player, now, c, row)) return;

        // Arm start-time attribution bound to GoalRevision and exact candidate reference; cleared immediately if not held.
        run.PendingStartRev = AIGoals.GoalRevision;
        run.PendingStartCandidate = c;
        run.PendingStartKey = c.key ?? "";
        run.PendingStartMeta = meta;
        run.PendingStartBox = box;
        try { ApplyOrHold(server, player, now, c, run.ResultLine(c, d.Rule)); }
        finally
        {
            if (!ReferenceEquals(_held, c)) ClearPendingStart(run);
        }
    }
}
