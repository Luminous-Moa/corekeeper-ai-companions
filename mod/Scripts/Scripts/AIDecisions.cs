// Shared API settings, usage and response types for AIYesNo.
// Goals, action candidates, waiting skills and runtime switches for the execution scripts.
using System;
using System.Collections.Generic;
using System.IO;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

[Serializable]
public class DecisionsSettings
{
    // Which decisions service answers (user decision 2026-11-08: Celeris celeris-1.1-decision; OpenAI gpt-6-luna kept for
    // switching back). Both speak the OpenAI Decisions request/answer format; each has its own address, key variable,
    // model id and input price. A settings file written before this field existed is moved over once
    // (AIDecisionsApi.Settings: its old model/price become the openai pair, provider becomes celeris).
    public string provider = ProviderCeleris;  // "celeris" | "openai"
    public string celerisModel = "celeris-1.1-decision";
    public float celerisUsdPerMillionInputTokens = 0.004f;   // input and cached input; output free (docs.celeris.ai/pricing)
    public string openaiModel = "gpt-6-luna";
    public float openaiUsdPerMillionInputTokens = 0.10f;
    public float monthlyCapUsd = 70f;          // ~100,000 KRW/month at ~1,430 KRW per USD (assumption)

    public const string ProviderCeleris = "celeris", ProviderOpenAI = "openai";
    public const string CelerisUrl = "https://inference.celeris.ai/celeris-1-decision/v1/decisions";
    public const string OpenAIUrl = "https://api.openai.com/v1/decisions";
    public bool IsOpenAI => string.Equals((provider ?? "").Trim(), ProviderOpenAI, StringComparison.OrdinalIgnoreCase);
    public string ProviderName => IsOpenAI ? ProviderOpenAI : ProviderCeleris;   // anything unknown falls back to celeris
    public bool ProviderKnown => IsOpenAI || string.Equals((provider ?? "").Trim(), ProviderCeleris, StringComparison.OrdinalIgnoreCase);
    public string model => IsOpenAI ? openaiModel : celerisModel;
    public float usdPerMillionInputTokens => IsOpenAI ? openaiUsdPerMillionInputTokens : celerisUsdPerMillionInputTokens;
    public string Url => IsOpenAI ? OpenAIUrl : CelerisUrl;
    public string KeyVariable => IsOpenAI ? "OPENAI_API_KEY" : "CELERIS_API_KEY";
    public float minGapSeconds = 2.5f;         // min gap between preparations while a skill is running
    public float idleGapSeconds = 0.3f;        // min gap between preparations when nothing is running
    public int hpDropTrigger = 15;
    public float waitSeconds = 2f;
    public float combatRange = 8f;
    // 자연어 명령 (user decisions 2026-11-05): the upper LLM looks at the situation every this many seconds while a goal runs
    // or auto is on (the clock restarts at every report), besides the host speaking, fight ends, downs and goal ends. 0 = off.
    public float upperPeriodSeconds = 120f;
    // 합의 3e: how many goal steps one upper-LLM answer may give (a plan); steps after this are not taken. 1 = no plans.
    public int upperPlanMaxSteps = 0; // legacy compatibility; plan lists are not truncated
}

[Serializable]
public class DecisionsUsage
{
    public string month = "";
    public int calls;
    public long inputTokens;
    public double usd;
    // per AI character (member id) this month, parallel arrays (JsonUtility keeps primitive arrays in mod code)
    public string[] who = new string[0];
    public int[] whoCalls = new int[0];
    public long[] whoTokens = new long[0];
    public double[] whoUsd = new double[0];
}

[Serializable] public class DProb { public string value; public float probability; }
[Serializable] public class DAnswer { public string type; public string name; public string choice; public float confidence; public DProb[] probabilities; }
[Serializable] public class DInDetails { public int cached_tokens; }
[Serializable] public class DUsage { public int input_tokens; public int total_tokens; public DInDetails input_tokens_details; }
[Serializable] public class DResp { public string model; public DAnswer[] answers; public DUsage usage; }
[Serializable] public class DErr { public string message; public string type; public string code; }
[Serializable] public class DErrWrap { public DErr error; }

public class AIGoal
{
    public GoalKind kind = GoalKind.None;
    public ObjectID item = ObjectID.None;
    public string itemName = "";
    public int count;
    public int startCount;
    public int maxCount = -1;        // gather: explicit ceiling, independent from the desired count
    public int maxOrder = -1;        // originating HostOrder id, resolved explicitly or from a unique carried order
    public int keep = -1;            // store: leave this many in the main inventory; -1 = no reserve
    public int slot = -1;            // a selected main/gear slot, -1 = no slot specified
    public string gearSet = "";      // equip: the gear set it names (AIGearSets); with no item the set itself is worn
    public int[] slots;              // maintain repair/salvage: ordered explicit slot list; null when unspecified
    public bool all;                 // maintain repair: repair all items below auto-repair durability threshold
    public string from = "";         // maintain salvage: "unused" for main-base [안 씀] chest batch salvage; "" when unspecified
    public float startTime;
    public string source = "host";   // "host" or "llm:<member>#<report>"
    public string where = "";        // 제작대-놓기: goto / place — the place identifier (Core/AIPlaces)
    public bool whereExplicit;       // true when the caller explicitly provided a non-empty where argument
    public string mode = "", second = ""; // explicit life selectors; independent of the read-only cursor
    public string note = "";         // 검수 F3/F4: the facts a place goal was taken with (a short bag, tiles left out); in the report's goal_now
    public bool groundVisit;         // 여러 번 회수: a recover_grave step back at ground-left items (AIGrave.OnGoalSet; the goal text)
    public string countIs = "";      // 목표 수 규칙: gather / craft "total" or "more" (AIGoalCount.Resolve); "" for other goals
    public int[] hostOrders = new int[0];   // 목표 수 규칙 R2: the host orders the goal followed when it was set (recent_ended.orders)
    [System.NonSerialized] internal int[] ordersBeforeTransfer;
    public int maxSeconds = -1; public string by = ""; public bool fromAbove; public string endWhy = "";   // 채집 손 규칙 K1·K5: a K3 step's extras (PlanStep MaxSeconds / By / FromAbove; set by AIPlanner.ApplyStepExtras only) and why the hand rules ended it
    public string stepText = "";     // a plan step's goal: the step's words with the code's mark, as plan.now shows it (AIPlanner.SetStepText); "" outside a plan
    public bool byCode;              // true when this goal came from a code-inserted plan step
    // the values the goal's words are drawn from, now (Core/AIGoalText): an event keeps them, not the words
    public GoalRefFact Ref => RefAt(slot, slots);
    // the same with other slot numbers (where the goal's pieces are now)
    public GoalRefFact RefAt(int slot, int[] slots) => new GoalRefFact(kind, item.ToString(), item != ObjectID.None, itemName, count, maxCount, maxOrder, keep, slot, slots, all, where, mode, second, groundVisit, from, gearSet);
    public string Text => AIGoalText.Format(Ref);
    // a goal someone chose (host or upper LLM)
    public bool IsReal => kind != GoalKind.None && kind != GoalKind.Free;
}

public class AICandidate
{
    public string value;     // c1..cN
    public string kind;      // action kind
    public string key;       // target key, compared with the running skill's key
    public string[] resources;   // 검수 F4: the resources a gather group covers, as "<item>@x,y" (one report fact each)
    // the mode and item a short name is drawn from (AIChoiceHead.Short / Summary)
    internal string HeadMode => !string.IsNullOrEmpty(actionMode) ? actionMode : maintenance != null ? maintenance.Mode : life != null ? life.Mode : "";
    internal string HeadItem => itemId != ObjectID.None ? itemId.ToString()
        : inventory != null && inventory.errandItem != ObjectID.None ? inventory.errandItem.ToString() : "";
    // the option's place; hasTile: a place was given (an option with none — continue, wait, a bag errand — has no tile, not (0,0))
    int2 _tile;
    public int2 tile { get => _tile; set { _tile = value; hasTile = true; } }
    public bool hasTile { get; private set; }
    public Entity entity = Entity.Null;
    // dig (TunnelSkill) parameters
    public bool digWall, digOpenEnough;
    // 반복오류 2026-11-11: digArrive — a walk to a stand tile ends this near the tile (0 = TunnelSkill's own 1.2), the same
    // distance its option was offered by (C); digOut — the way out through walls to a remembered exploration end (A, the
    // no-progress watch brings it to the front)
    public float digArrive;
    public bool digOut;
    public bool digBlind;   // 못 본 곳 파기 (사용자 결정 2026-11-15): a way out offered as a dig into ground not seen yet for the move rules (AIBrain.DigOutSteps blind)
    public float exploreEstSeconds = -1f;
    public bool exploreHasFill;
    public int digMaxFills = -1;
    public bool digAvoidFled;
    public bool graveHasSafeStand;
    public int2 graveSafeStand;
    // 탐험 지도 판정 2026-11-11 (AIExploreJudge): exploreExit — a walking exit with its verdict (ExitNew: leads to new ground
    // on foot, ExitKnown: back to known ground; 0: not such a choice); exploreDig — a dig choice made from the map verdict
    // (DigNew: to new ground not reached on foot, DigOut: a way out to ground already stood on; 0: not such a choice)
    public int exploreExit, exploreDig;
    // 채집 출구 판정 2026-11-12 (gatherdir-review-1 고치면 좋을 것 1): exploreArea — the id (AITravel.AreaId) of the space a
    // walking exit was offered for (its start, its restart, a turn of the asked space); 0 for a corridor way. The gather
    // script's verdict of the exit forbids that whole space, as the exploration goal's own verdict (AITravel.ExitVerdict) does.
    public int exploreArea;
    // 이동탐험 커밋 4 (설계 4-2): a walking exit's facts as values (AITravel.FillExitValues) — exploreEntrance: the way the run
    // came in; exploreVisits: the exit's own record (times gone through); exploreTo: the ids of
    // the rooms it leads into (null: not known); exploreUnexplored: no record of it yet, an exit of a space that is no dead end nor a
    // corridor back into it and is not walked now (the text says "미탐색"). The texts say the same; the scripts read these
    public bool exploreEntrance, exploreUnexplored; public int exploreVisits; public int[] exploreTo;
    // exploreDeadEndShape: the map's shape alone says dead-end corridor (no record: ExitValues.ShapeDeadEnd — the move rules read it);
    // exploreMouth: the exit's mouth cells and the way out at each, x · y · dir in threes (null: not known)
    public bool exploreDeadEndShape; public int[] exploreMouth;
    public string targetLabel = "";   // target description
    public WalkTargetKind walkTarget;
    public string actionMode = "";    // farm / cook: execution mode
    public string exploreDirection = ""; // explore: skill Tag direction
    public bool progress;    // a candidate that can move a gather goal forward (used for the stall check)
    public bool comesByItself; // pickup of an item the game already pulls in (flying to this AI or another player, or inside the auto-pickup radius)
    public ObjectID itemId = ObjectID.None;
    // review 막음-2 (2026-11-08): what the builder knows this choice yields (learned drops, the wood of a woody object or a
    // root, the food of a food source); the goal refinement judges gathering by these, not by the object's own id
    public List<ObjectID> gives;
    public bool hungerFood;   // offered as food while hunger is low and the bag has none (never left out by the refinement)
    public bool pickHand;     // 첫채집 (2026-11-27): a break hit with a pick or bare hands (a rare grind material a melee weapon passes over)
    public bool pathBlocker;  // D16 (2026-11-09): it mines / breaks a cell blocking the current goal's failed way (kept direct, never left out)
    public bool offScreen;    // N2 (재실기 2026-11-09): follow toward the host off this AI's screen (FollowSkill keeps walking; lastKnown when not live)
    public float3? lastKnown; // N2: the host's last seen position when the game value could not be read
    public bool combatHeal;   // healing food offered when health is below maximum
    public bool goalChestDirect;   // the store / take goal's first chest errand (AIInventoryMenu.GoalChestFirst)
    public bool healOverTime; // eat: the food gives the game's HealOverTime condition
    public int itemVariation; // eat: item variant
    public int itemCount;     // craft / take / cook: amount
    public int tileType, tileset;
    public HoeFloorRequest clearFloor;
    public AIInventoryMove inventory; // exact observed inventory action, checked again before applying
    public AICandidate resume;
    public AIGatherSelection gather;
    public LifeSelection life;
    public AIFarm.Selection farm;
    public AICook.Selection cook;
    public AISmelt.Selection smelt;   // smelt / smeltwait (AISmelt, 자동 가공)
    public AICraftSelection craft;
    public MaintenanceRequest maintenance;
    public int edgeGap;       // edgefill / edgerepair: gap index
    public int waitSeconds;   // cookwait: duration
    public EdgeCandidateRole edgeRole;
    public List<int2> tiles;   // farm (FarmSkill): the tiles of one farm action, in visiting order
    public ObjectID secondItemId = ObjectID.None;   // cook (CookSkill): the second ingredient
    public int run;          // continue: the run number of the action it continues (AIRunGate)
    public float2 dest;      // edgepickup destination
    public bool placeAt;     // place (코어-안전지대 단계 1): the option places on `tile` (one option per spot, AIPlaceSpot.Candidates)
    public bool placePlanSlot, placeDebtFill;
    public int2 pickupStand; // edgepickup: required collection stand
    public bool pickupStandOnly, retreatInside; // separate from placing constraints
    internal (int2 from, IReadOnlyList<int2> path) retreatRoute;
    public int2 placeStand;  // place: the stand the option states (PlaceSkill walks there first, review F1)
    public bool digAvoidExplosive;   // 폭발 벽 2차 C4: offered on a way round the explosive walls (TunnelSkill.AvoidExplosive)
    public bool digExplosive;        // dig route crosses an explosive wall with no avoid route offered
    public bool explosiveWall;       // mine: its own wall is explosive; gather_group: a member's wall is
    public bool toolShort;           // mine: the estimated damage does not exceed the wall's reduction
    public string craftWalk = "";    // dig to a remembered station: CraftRole.CheckWalk (look again) or CraftRole.StationWalk (craft there)
    public string seenAgo = "";      // remembered ore: elapsed time since last observed
    public List<bool> farRouteOnBoat;
    public List<int2> farRoute;   // farwalk / destfarwalk: remembered-ground route
    public bool farIsFrontier;
    public bool farAvoidFled;
    public bool farExemptAvoid;
    public int2 farGoalTile;
    public bool digWalkOnly;   // 기지 설계 review-b9-fix 꼭 2: offered on a walk-only way (no wall to break) — every plan of the walk keeps to one (TunnelSkill.WalkOnly)
    public bool digFillOnly;   // crossfill2 (사용자 결정 2026-11-25 "물러나기 할때도 … 메우면서 가는게 빠르면"): a walk that fills but never mines a wall (TunnelSkill.CloseWall = WallsClosed)
    public List<int2> digEdgeOk;   // 제작대-놓기 실게임 D1: a goto / place / home walk: the edge walls its option stated (null: no edge check)
    public bool placeStandOnly;   // place (단계 2 review G3): only from placeStand (the base door goes in from inside)
    public bool bossStand;        // follow companion safe boss stand/escape candidate
    public List<int2> group;      // edgerepair (단계 3): every tile of the broken opening (the closing check)
}

// Stands still for a fixed time (the "wait" choice).
public class WaitSkill : AISkill
{
    private readonly float _seconds;
    public WaitSkill(float seconds) { Name = "기다리기"; _seconds = seconds; Key = "wait"; }
    public override bool Start(World server, Entity player, float now) => true;
    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (now - StartTime >= _seconds) return Finish(SkillStatus.Done, $"{_seconds:F0}초 기다림");
        return BodyInput.Idle;
    }
}

// D11: "wait" under a follow goal with the host near — stand by the host until it moves (AIRunGate.HostWatchEnd)
public class HostWatchSkill : AISkill
{
    private readonly Entity _host;
    private Unity.Mathematics.float3 _start;
    private bool _started;
    internal Entity Target => _host;
    public HostWatchSkill(Entity host, string label = null)
    {
        string who = string.IsNullOrEmpty(label) ? "호스트" : label;
        Name = $"기다리기({who} 곁)";
        _host = host;
        string rawKey = "wait:host:" + host.Index;
        SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "wait:host:#"));
    }
    private bool HostPos(World server, out Unity.Mathematics.float3 p)
    {
        p = default;
        var em = server.EntityManager;
        if (!em.Exists(_host) || !em.HasComponent<Unity.Transforms.LocalTransform>(_host)) return false;
        p = em.GetComponentData<Unity.Transforms.LocalTransform>(_host).Position; return true;
    }
    public override bool Start(World server, Entity player, float now) { _started = HostPos(server, out _start); return true; }
    public override BodyInput Tick(World server, Entity player, float now)
    {
        bool there = HostPos(server, out var p);
        string end = AIRunGate.HostWatchEnd(there && _started, p.x - _start.x, p.z - _start.z, now - StartTime);
        return end == null ? BodyInput.Idle : Finish(SkillStatus.Done, end);
    }
}

// AIPlayers switches are refreshed once a second.
// logbg (2026-11-14, log-stall.md 6절 1c): every switch file below is looked at by the poll thread of Core/AIFileWatch.cs
// (AIFileFlags); Refresh reads its snapshot (the nested File class below), so a file put in or taken away is seen at most
// one poll round (0.5 s + the round's own time) later than before.
//   logsync.on   - (logbg 구현 2) the mod's Player.log lines are written on the main thread at once, as before logbg —
//                    for hunting a crash (no line waits in the queue when the process dies); the frame waits for the disk
//                    again. Read with or without testcmds.on. Default (no file): the log writer thread.
//   log.on       - enables verbose AIPlayerSpikeMod.Log lines in Player.log. Default (no file): errors and core
//                    lifecycle/bridge LogInfo lines only. Read with or without testcmds.on.
public static class AITestSwitches
{
    // the interaction record (AIActLog): false while AIPlayers/actlog.off exists — no act event, no mode / where / acts on the goal lines,
    // no ground on the farm skill's failure words (the records and the words as before)
    public static bool ActLog = true;
    private static bool _alLogged;
    public static bool GoalCountChests;   // 목표 수 규칙 2단계: true while AIPlayers/goalcount-chests.on exists
    public static bool ChestSort;
    public static bool ChestSortActive => ChestSort;
    public const string ChestSortOffFile = "chestsort.off";
    private static string _chestSortSaid;
    // 상자분류정리 D-S1 (사용자 결정 C): true unless AIPlayers/chestsort-defer.off exists (기본 켬); read only with ChestSortActive
    // (AIShare.DeferActive) — a store with no where outside every base is carried until the main base (off: the K5 path, as before)
    public static bool ChestSortDefer = true;
    private static string _chestSortDeferSaid;
    // Summary string for the SWITCH-FILE chestsort log line.
    public const string ChestSortBuild = "K3~K7: 다른 멤버가 놓는 중이면 상자 놓기·제작 건너뜀 + 본 기지 상자 용도(chest-roles.json, 전초기지는 용도 없음) + 맡기기·store가 용도 상자로 + 보고 머리(기지 상자가 찬 정도)·상자 용도 말";
    // AIWState.Init can run before the first Refresh reads chestsort.off.
    public static bool ChestSortActiveFromFiles()
    {
        try { return !File.Exists(Path.Combine(Dir, ChestSortOffFile)); } catch { return true; }
    }
    public static bool ShareEmpty;   // 공용생활 (design.md 2-5, R9): true while AIPlayers/share.empty.on exists — a smelt take with nothing for me and nothing received is not done (default off; dev-3a R5 turns it on)
    private static bool _seLogged;
    // 제련 겹침 (2026-11-15 제련겹침계획 design.md 3-6, 사용자 결정: 처음엔 끔): smeltdefer.on — 안전망 A (a smelt take whose result no later
    // step uses, 60 s or more left, is deferred instead of stood beside; AIPlanner.SmeltOverlap.cs). Read with
    // or without testcmds.on; no file: nothing of it runs
    public static bool SmeltDefer;
    private static bool _sdLogged;
    // 제련 겹침 3-6: smeltoverlap.on — the plan board, the wait count when a plan is received and the upper LLM call (smelt_overlap);
    // smeltoverlap.dry with it — the board and the count, logged only (no call, no event).
    public static bool SmeltOverlap, SmeltOverlapDry;
    private static bool _soLogged;
    private static bool _gcLogged;
    // 분해대 되찾기 자동 (2026-11-25, 사용자 결정 "코드가 할 수 있는 간단한 일은 코드가 한다"; AIBrain.SalvTake.cs): an item put into
    // the salvage station and left there is taken back by the code at a step boundary (salvtake.on / salvtake.off, off wins); on by default
    public const bool SalvTakeDefaultOn = true;
    public static bool SalvTake = SalvTakeDefaultOn;
    private static bool _stLogged;
    // 시설 계획 겹침 (AIPlanner.StationIntent.cs): an answer's base station steps another member took first, or that came into the base
    // since its report, are taken out and told; on by default, stationintent.off turns it off
    public static bool StationIntent = true;
    private static bool _siLogged;
    // 폭발 벽 2차 C5 (detonate2-design 3절, 사용자 결정 11-13 "켜": 시험장 통과 뒤 기본 켬): the gather script may light an
    // explosive wall on a dig's way. DetonateDefaultOn is the one place that turns it on by default — on since 실기 12판
    // (2026-11-13: dodge 29/29, blast damage 0, no wrong hit; 사용자 결정 "켜"); detonate.off turns it off (off wins),
    // detonate.on turns it on. Read with or without testcmds.on.
    public const bool DetonateDefaultOn = true;
    public static bool DetonateAuto;
    private static bool _detLogged;
    // 보고 줄이기 M1 (2026-11-16, design 2026-11-15-기억앞단-전호출 4절): the upper LLM's report keeps the state now and a short
    // recent part of each piling record (Core/AIReportSlim; the field "report_slim":true tells the bridge, which then does not
    // cut the lists — the 2,500-char cut is off for it). 기본 켬 (2026-11-17 사용자 결정 "보고줄이기 자르기 해제 켜"):
    // ReportSlimDefaultOn; reportslim.off turns it off (off wins), reportslim.on turns it on. Read with or without testcmds.on;
    // reportslim.off: every report as before
    public const bool ReportSlimDefaultOn = true;
    public static bool ReportSlim;
    private static bool _rsLogged;
    public static bool DodgeOff;   // 폭발 벽 2차 (detonate2-design 2-8): true while AIPlayers/dodge.off exists — no watch of lit walls, no dodge, no watch move filter (TEST ONLY; the dodge is on by default)
    private static bool _dodgeLogged;
    public static bool Test;   // testcmds.on (refactor S2b: the OUTCOME-/EMERGENCY-/REJECT-/TOOLSHORT-MISMATCH comparisons log only then)
    private static float _last = -10f;
    private static string Dir => Path.Combine(Application.persistentDataPath, "AIPlayers");

    // logbg (log-stall.md 6절 1c): inside this class "File.Exists(p)" is the switch snapshot of Core/AIFileWatch.cs — the
    // poll thread looks at the file, the main thread reads what it saw (the first look at a path is made at once, so the
    // first answer is what File.Exists(p) itself says). This class uses no other File member; the switch lines below (and the ones other
    // branches add in the same form) read the snapshot without being rewritten.
    private static class File
    {
        public static bool Exists(string path) => AIFileFlags.Exists(path);
    }

    public static void Refresh(float now)
    {
        if (now - _last < 1f) return;
        _last = now;
        bool test = false;
        try { test = File.Exists(AIBody.TestSwitchPath); } catch { }
        Test = test;
        // crossfill: once a session, the game's wall blocks and bridges with their water / pit / lava flags (CROSSFILL-ITEMS); a plan batch
        // captures the bag's fill items and the bases' range (AITunnel.PlanBatch.FillCapsFor) and a dig walk fills the route's water / pit / lava tiles
        AIFillCrossGame.LogItemsOnce();
        if (AITunnel.PlanBatch.FillCapsFor == null) AITunnel.PlanBatch.FillCapsFor = AIFillCrossGame.Capture;
        if (AITunnel.PlanBatch.AvoidZonesFor == null || AIWalkStep.AvoidZonesFor == null)
        {
            Func<(int x, int y, int r)[]> avoidSnapshot = () =>
            {
                var zones = AIPlanner.AvoidZonesNow();
                if (zones == null || zones.Count == 0) return null;
                var snap = new (int x, int y, int r)[zones.Count];
                for (int i = 0; i < zones.Count; i++) snap[i] = (zones[i].X, zones[i].Y, zones[i].R);
                return snap;
            };
            if (AITunnel.PlanBatch.AvoidZonesFor == null) AITunnel.PlanBatch.AvoidZonesFor = avoidSnapshot;
            if (AIWalkStep.AvoidZonesFor == null) AIWalkStep.AvoidZonesFor = avoidSnapshot;
        }
        // 분해대 되찾기 자동: salvtake.off / salvtake.on — off wins, then on, else SalvTakeDefaultOn. A line at the first state and every change
        bool stOnFile = false, stOffFile = false;
        try { stOnFile = File.Exists(Path.Combine(Dir, "salvtake.on")); stOffFile = File.Exists(Path.Combine(Dir, "salvtake.off")); } catch { }
        bool stOn = MoveStepRules.SwitchOn(SalvTakeDefaultOn, stOnFile, stOffFile);
        if (stOn != SalvTake || !_stLogged) { SalvTake = stOn; _stLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE salvage take: {(stOn ? $"ON (an item put into the salvage station and left there is taken back to the bag by the code at a step boundary, the station within {AIMaintenanceRules.AutoTakeNearTiles:F0} tiles and in view; AIPlayers/salvtake.off turns it off)" : $"OFF ({(stOffFile ? "salvtake.off" : "default; AIPlayers/salvtake.on turns it on")})")}"); }
        // 목표 수 규칙 2단계: goalcount-chests.on adds the chests to a total step's count (AIGoalCount.Have). Read with or
        // without testcmds.on. Default (no file): 1단계, the bag only.
        bool gcChests = false;
        try { gcChests = File.Exists(Path.Combine(Dir, AIGoalCount.ChestSwitch)); } catch { }
        if (gcChests != GoalCountChests || !_gcLogged) { GoalCountChests = gcChests; _gcLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE goal count chests: {(gcChests ? "ON (goalcount-chests.on: a total step counts the bag and the chests)" : "OFF (a total step counts the bag only)")}"); }
        bool shareEmpty = false;
        try { shareEmpty = File.Exists(Path.Combine(Dir, AIShareRules.EmptySwitch)); } catch { }
        if (shareEmpty != ShareEmpty || !_seLogged) { ShareEmpty = shareEmpty; _seLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE share empty: {(shareEmpty ? "ON (share.empty.on: a smelt take with nothing for me and nothing received is Empty, not done)" : "OFF (a smelt take ends as before when nothing is left)")}"); }
        // 제련 겹침 3-6: smeltdefer.on (default off)
        // 시설 계획 겹침: stationintent.off; a line at the first state and every change
        bool siOff = false;
        try { siOff = File.Exists(Path.Combine(Dir, StationIntentParams.OffSwitch)); } catch { }
        if (!siOff != StationIntent || !_siLogged) { StationIntent = !siOff; _siLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE station intent: {(!siOff ? "ON (an answer's base station steps another member took first, or that came into the base since its report, are taken out and told — station_taken; AIPlayers/stationintent.off turns it off)" : "OFF (stationintent.off: the answers' station steps as given, as before)")}"); }
        bool sdOn = false;
        try { sdOn = File.Exists(Path.Combine(Dir, "smeltdefer.on")); } catch { }
        bool soOn = false, soDry = false;
        try { soOn = File.Exists(Path.Combine(Dir, "smeltoverlap.on")); soDry = File.Exists(Path.Combine(Dir, "smeltoverlap.dry")); } catch { }
        if (soOn != SmeltOverlap || soDry != SmeltOverlapDry || !_soLogged) { SmeltOverlap = soOn; SmeltOverlapDry = soDry; _soLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE smelt overlap: {(soOn ? (soDry ? "DRY (smeltoverlap.on + smeltoverlap.dry: the plans' smelt steps on a board and the take's wait counted when a plan comes, logged only)" : "ON (smeltoverlap.on: a take's wait of 90 s or more calls the upper LLM once — smelt_overlap)") : "OFF (default; AIPlayers/smeltoverlap.on turns it on, smeltoverlap.dry with it counts only)")}"); }
        if (sdOn != SmeltDefer || !_sdLogged) { SmeltDefer = sdOn; _sdLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE smelt defer: {(sdOn ? "ON (smeltdefer.on: a smelt take whose result no later step uses, 60 s or more left, is deferred — not stood beside)" : "OFF (default; AIPlayers/smeltdefer.on turns it on)")}"); }
        bool chsOff = false;
        try { chsOff = File.Exists(Path.Combine(Dir, ChestSortOffFile)); } catch { }
        bool chsOn = !chsOff;
        ChestSort = chsOn;
        string chsSay = !chsOn ? (_chestSortSaid == null ? null : "OFF (chestsort.off: chests placed / crafted as before)")
            : $"ON (default; {ChestSortBuild}; AIPlayers/chestsort.off turns it off)";
        if (chsSay != null && chsSay != _chestSortSaid) { _chestSortSaid = chsSay; AIPlayerSpikeMod.Log($"SWITCH-FILE chestsort: {chsSay}"); }
        ChestRoleTable.UnusedOn = ChestSortActive;
        // 상자분류정리 D-S1: chestsort-defer.off (기본 켬) — a line only while chestsort is active (off: no line, as before)
        bool cdOff = false;
        try { cdOff = File.Exists(Path.Combine(Dir, AIChestSortDefer.SwitchOffFile)); } catch { }
        ChestSortDefer = !cdOff;
        string cdSay = !ChestSortActive ? null : cdOff ? "OFF (chestsort-defer.off: a store with no where outside every base goes to the main base's role chests at once, as before)"
            : "ON (a store with no where outside every base is carried and put into the role chests in the main base, or at once when the bag is full; AIPlayers/chestsort-defer.off turns it off)";
        if (cdSay != null && cdSay != _chestSortDeferSaid) { _chestSortDeferSaid = cdSay; AIPlayerSpikeMod.Log($"SWITCH-FILE chestsort defer: {cdSay}"); }
        // 폭발 벽 2차 2-8: dodge.off (TEST ONLY: D0 probe, X9) turns the lit-wall watch and the dodge off; read with or without testcmds.on
        bool dodgeOff = false;
        try { dodgeOff = File.Exists(Path.Combine(Dir, "dodge.off")); } catch { }
        if (dodgeOff != DodgeOff || !_dodgeLogged) { DodgeOff = dodgeOff; _dodgeLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE blast dodge: {(dodgeOff ? "OFF (dodge.off: no lit-wall watch, no dodge)" : "ON (every AI backs off a lit explosive wall; AIPlayers/dodge.off turns it off)")}"); }
        bool detOn = DetonateDefaultOn, detOnFile = false, detOffFile = false;
        try { detOnFile = File.Exists(Path.Combine(Dir, "detonate.on")); detOffFile = File.Exists(Path.Combine(Dir, "detonate.off")); } catch { }
        detOn = AIDetonateRules.AutoOn(DetonateDefaultOn, detOnFile, detOffFile);
        if (detOn != DetonateAuto || !_detLogged) { DetonateAuto = detOn; _detLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE detonate auto: {(detOn ? "ON (the gather script may light an explosive wall on a dig's way; AIPlayers/detonate.off turns it off)" : $"OFF ({(detOffFile ? "detonate.off" : "default; AIPlayers/detonate.on turns it on")})")}"); }
        AICombatSwitch.Refresh(Dir, test);
        // logbg 구현 2 (review 6): logsync.on — the mod's Player.log lines written on the main thread at once again (for crash
        // hunting: nothing waits in the log queue when the process dies). Read with or without testcmds.on;
        // no line without the file. Read here, so a file put in before the start counts only from the first
        // Refresh (a brain tick in a world): the lines before it (EarlyInit, the join) still go through the writer thread
        bool logSync = false;
        try { logSync = File.Exists(Path.Combine(Dir, "logsync.on")); } catch { }
        if (logSync != _logSync) { _logSync = logSync; AIPlayerSpikeMod.SetLogSync(logSync); AIPlayerSpikeMod.Log($"SWITCH-FILE log sync: {(logSync ? "ON (logsync.on: every mod line goes to Player.log on the main thread at once, as before logbg; the frame waits for the disk again)" : "OFF (the mod's lines go to Player.log from the log writer thread)")}"); }
        bool logVerbose = false;
        try { logVerbose = File.Exists(Path.Combine(Dir, "log.on")); } catch { }
        if (logVerbose != AIPlayerSpikeMod.VerboseLog) { AIPlayerSpikeMod.SetVerboseLog(logVerbose); AIPlayerSpikeMod.LogInfo($"SWITCH-FILE verbose log: {(logVerbose ? "ON (log.on: full mod logs written to Player.log)" : "OFF (Player.log keeps errors and core lifecycle/bridge lines only)")}"); }
        // 보고 줄이기 M1: reportslim.off / reportslim.on (off wins, then on, else ReportSlimDefaultOn = on);
        // a line for the first state and at every change
        bool rsOn = ReportSlimDefaultOn, rsOnFile = false, rsOffFile = false;
        try { rsOnFile = File.Exists(Path.Combine(Dir, "reportslim.on")); rsOffFile = File.Exists(Path.Combine(Dir, "reportslim.off")); } catch { }
        rsOn = AIReportSlim.SwitchOn(ReportSlimDefaultOn, rsOnFile, rsOffFile);
        if (rsOn != ReportSlim || !_rsLogged) { ReportSlim = rsOn; _rsLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE report slim: {(rsOn ? "ON (the upper LLM's report keeps the state now and the recent part of each record, the rest as count lines; the bridge does not cut it; AIPlayers/reportslim.off turns it off)" : $"OFF ({(rsOffFile ? "reportslim.off" : "default; AIPlayers/reportslim.on turns it on")}: the report as before)")}"); }
        bool alOn = true;
        try { alOn = !File.Exists(Path.Combine(Dir, "actlog.off")); } catch { }
        if (alOn != ActLog || !_alLogged) { ActLog = alOn; _alLogged = true; AIPlayerSpikeMod.Log($"SWITCH-FILE act log: {(alOn ? "ON (an act event per failed farm tile / range and per ground fix; mode, where and acts on the goal lines; AIPlayers/actlog.off turns it off)" : "OFF (actlog.off: no act event, the goal lines and the farm failure words as before)")}"); }
    }
    private static bool _logSync;
}
