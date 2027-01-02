// AICraftScript — the ① area's rules (제작·가공·놓기·보관·꺼내기·건네기·내려놓기·착용·들기) on the common frame (실행층 정비 ① 설계 2장·6장,
// 커밋 2). Unity-free (core-tests CS). The second area of Core/AIStepScript.cs: the brain builds its choices as before (plus
// the rows it loads for the script, design 2-6), marks each row's role for the step, and this picks one — or says the step is
// blocked ('막힘' 후보), which the brain turns into a not-done end of the step (the plan's C5, then its hold, come after it).
//
// Order of one look (the first that holds wins):
//   frame  R1 danger → retreat, R3 / R4 eating (StepScriptState.Interrupts)
//   hold   what was picked still runs and its step has progress by the step's own meaning (2-0) → keep it
//   clock  no progress for the step's clock (2-0 table) → leave the pick out for a while, self-recovery step; after
//          MaxSelfSteps of them → blocked
//   step   the step kind's order (2-1 craft, 2-2 smelt, 2-3 place, 2-4 store / take, 2-5 give / drop, equip / hold, cook)
//   none   nothing to pick → blocked
using System;
using System.Collections.Generic;

// The area's numbers in one place (design 11장: 'give 한도 20초·6초, 제련 정체 60초 … 수치 한곳에'; the give skill's own limits
// are AIGiveLimits, Core/AIPlanSalvage.cs).
public sealed class CraftScriptParams : StepScriptParams
{
    // the progress clocks per step kind (design 2-0): no progress for this long → a self-recovery step
    public float CraftClockSeconds = 30f, SmeltPutClockSeconds = 30f, PlaceClockSeconds = 30f, ChestClockSeconds = 30f, EquipClockSeconds = 10f;
    public float DirectClockSeconds = 30f, GiveClockSeconds = 30f;
    // a smelt take step has no clock of its own: the stall alert (AIPlanner.TickSmelt) is told once; still stalled this much
    // longer → blocked (design 2-2, 검수 C1: a keep answer does not make it wait for ever)
    public float SmeltStallMoreSeconds = 60f;
    public int PlaceTileFails = 3;                 // place tiles that failed for the tile's sake in a row → blocked (2-3)
    // 사용자 플레이 3 H (t=560.7 Grok waited 7 s 11.3 tiles from the furnace, then lost the output on its 20-tile walk): a smelt
    // wait farther than this from the station walks beside it first (a stand tile next to its footprint is within ~2.9 tiles of
    // the station's tile, so arriving there never asks for the walk again)
    public float StationNearTiles = 3f;
    // 요리 스크립트 (2026-11-14, 2026-11-14-요리기다림판단.md 방안 2): a cook step's clock — no confirmed work, no walk nearer and
    // (take / wait / no mode) no pot output growth nor a dish's time left going down for this long → a self-recovery step
    public float CookClockSeconds = 30f;
    // 요리 스크립트 fix-1 (base14f 실기 cw-a t=3128.7): a take / wait / no-mode cook step whose pot facts (read at the pick) say a dish
    // cooks while the build (loaded a moment before) has no wait row — no pick, looked at again; this many builds in a row, then blocked
    public int CookLookAgainMax = 2;
    // unusedfix-8 결함 A (실기 90018423 t=1772.8): a give that failed because another player took the put-down item (AIGiveSpot.OtherTaken)
    // is given again this many times in one step while the bag still holds the item, instead of being left out at once ('건네기 줄 없음')
    public int GiveOtherTakenRetries = 2;
    public int GiveSightLostRetries = 5;
    public static readonly CraftScriptParams Default = new CraftScriptParams();
    public static CraftScriptParams For(string memberId) => CombatRetreatStepHook.Apply(memberId, Default);
}

// A row's role for the ① step (set by the brain when it builds the rows; "" = a row the rules never pick out of a fight:
// gathering, exploring, lists, menus — design 2-1 '채집 후보는 ① 단계에서 실행기가 고르지 않음').
public static class CraftRole
{
    public const string Exact = "exact";               // the exact craft (AICraft.ExactCandidate)
    public const string CheckWalk = "check_walk";      // '…로 가서 확인' to a remembered station off screen (AICraft.cs: offered also when short)
    public const string StationWalk = "station_walk";  // the remembered station walk when the materials are enough (AIBrain.Prep)
    public const string PlaceStation = "place_station";// place the station that is in the bag (a place row of the station item)
    public const string SmeltPut = "smelt_put", SmeltTake = "smelt_take", SmeltWait = "smelt_wait";
    // 공용 용광로 순서 5-1 (#19): the waits the order book adds — the owner beside its share in the output (herewait, before a clear) and my share
    // moved into another's bag (pickupwait); a build makes them only with smeltorder on (off: no such row, the rules as before)
    public const string SmeltHereWait = "smelt_herewait", SmeltPickWait = "smelt_pickupwait";
    public const string StationNear = "station_near";  // 사용자 플레이 3 H: the walk beside a station in view that is far (loaded by the brain, 2-6)
    public const string PlaceTile = "place_tile";      // a place row (score order: Score, higher first)
    public const string Chest = "chest";               // a chest errand for store / take (the targeted one, or the one the brain loaded, 2-4 · 2-6)
    public const string ChestPrep = "chest_prep";      // the chest preparation way when there is no chest (AIBase.ChestTarget → make a chest)
    public const string Give = "give", Drop = "drop";  // the give / drop rows (AIInventory.DropCandidates, loaded 2-6)
    public const string GiveApproach = "give_approach";
    public const string Direct = "direct";             // equip / hold direct leaf (AIInventoryMenu.GoalDirectLeaf, loaded 2-6)
    public const string TeamStation = "team_station";  // 공용생활 C4: the walk to a base station of the kind to place that another member saw (loaded)
    // 요리 스크립트 (2026-11-14): the cook rows (AICook ExactCandidate / Candidates / ScriptRows) — put / fill / clear into a known pot
    // it may use, take its output, wait beside it while it cooks, the walk to a known pot remembered out of view (a pot in the bag: PlaceStation)
    public const string CookPut = "cook_put", CookTake = "cook_take", CookWait = "cook_wait", CookWalk = "cook_walk";
    // 기지 설계 B9 (design 6.1 '스크립트 차례', M1): the walk to a base design slot that is far (AIBasePlanPlace, a base item in the main
    // base) — C4 · C9 · the chest (C6) · C5 take it; with no slot the step waits (CraftFacts.PlanWait) or ends blocked (PlanStop)
    public const string PlanSlotWalk = "plan_slot_walk";
    public const string ClearFloor = "clear_floor";
}

public sealed class CraftRow : StepRow
{
    public bool NamedFacility;
    public string Role = "";
    public string Target = "";        // the station / chest / recipient / tile key the row goes to (failure memory of a tile, a chest …)
    public bool Loaded;               // the brain loaded this row for the script (2-6), not part of the ordinary build
    public float Score;               // place: the tile's score (AIPlaceSpot)
}

public sealed class CraftFacts : StepFacts
{
    public GoalKind Step;             // the ① step's kind
    public string Mode = "";          // smelt: "put" | "take"
    public string StepKey = "";       // what identifies the step (a new step starts the clocks over)
    public int Done;                  // made / put / taken / placed / moved since the step began (the step's own count)
    public float TargetDist = -1f;    // to the station / chest / recipient of the step (-1 unknown)
    public bool Going;                // craft: on the way to the station (only then a smaller distance is progress, 2-0)
    // craft (2-1 2)
    public bool MaterialShort;        // short for sure: bag + the known chests beside the station
    public bool ChestUnknown;         // a chest beside the station whose contents are not known (never opened / never read again)
    public string ShortText = "";     // e.g. "CopperBar 2/5(가방 2, 제작대 10칸 안 상자 0; 본 기지 상자 합 0)"
    public string ShortItem = "";     // the first short material (the repeat words of 5-4)
    public List<string> ShortItems = new List<string>();
    public string StationId = "";
    public bool ChestNoWay, SmeltNoWay, PlaceNoWay, CookNoWay, CraftNoWay;
    // the station that makes the item as this character knows it, in words ("만들 제작대 station:CopperWorkbench@4,-7 4.1칸, 화면 안";
    // "" not read) and whether one is known (in view, remembered, or the hand makes it) — the blocked words say it as it is
    public string StationNote = "";
    public bool StationKnown, HandMade;   // HandMade: the hand makes it (no station needed)
    public bool BagStation;           // the bag had a station that makes it, not placed
    // smelt (2-2); SmeltLeft / SmeltOut are a cook step's too (요리 스크립트 2026-11-14: the output count in view of the pots it may take from and the
    // shortest time left of a dish cooking — the progress of a take / wait, Progressed)
    public bool SmeltOutput;          // something to take now
    public bool SmeltBusy;            // still processing
    public float SmeltLeft = -1f;     // seconds left (-1 unknown)
    public int SmeltOut;              // output count in the station
    public float SmeltAlertAt = -1f;  // when the take stall alert was told (AIPlanner.TickSmelt; -1 not told)
    public bool SmeltStalled;         // the station still stalls (the same ground as AISmelt's stall verdict)
    // smelttake (base14g 실기 결함 3, 2026-11-16): why the take build made no take / wait row (AISmelt.ScriptWhy: the bag has no room,
    // no way to the station …; "" none) — said in the take's blocked words so the upper LLM can store first or take another way
    public string SmeltWhy = "";
    public string PlaceWhy = "";
    public bool HoeMissing, ZeroTargets;
    public bool CookNamedWhere;
    public bool CookPuttingWait;
    public string CookShortWhy = "";
    // give / drop (2-5)
    public bool RecipientVisible = true;
    public bool RecipientTrackable;
    public bool HasRecipientPos;
    public float RecipientX, RecipientY;
    public bool RecipientOneHitEnemy;
    public string RecipientGoneWhy = "";
    public bool InBag = true;         // the step's item is in the bag
    public bool Delivered;            // already handed over (the step's end judgement is the existing one)
    public bool FloorLeft;            // 실기 6 K9b: this give step already left its item on the floor unreceived (the give skill's receipt limit)
    public int FloorPut, FloorBagAfter = -1, BagNow = -1;   // 검수 G1-a: units put down, the bag count right after, the bag count now (-1 unknown)
    // equip / hold / unequip
    public string HandState = "";     // what is equipped / held (a change is progress)
    public bool GearSetAsked;         // the step wears a gear set: its preset was asked for a moment ago and is not seen yet
    public UnequipBlockKind UnequipBlock;
    public string UnequipBlockWhy = "";
    public ChestBlock ChestFailure;
    public bool ErrandFailed;
    // base14 실기 L3b try1 (t=1627.9 → 1628.7): what this take step already moved into the bag (AIInventory.MovedForGoal) and its count —
    // a take that got some and then found no chest says so (the upper LLM read '꺼낼 상자 없음' as nothing taken: '상자에 주괴가 없어')
    public int TakeMoved, TakeCount;
    // 요리 스크립트 (2026-11-14): the step's pots as seen (or remembered) and the bag's ingredients — the blocked words of a cook step
    public string CookNote = "";
    // a take (or a step with no mode) whose dish (or ingredient) someone took out of its pot — the words saying who took it, and where
    // to look (take where=base) unless another member took it into its bag ("" none)
    public string CookMineGone = "";
    public bool CookGoneToBag;        // another member took it into its bag: not in a chest (no chest take)
    // 요리 스크립트 검수 M1: a cook step with a mode and no count (cook wait always) — it ends as a smelt take with no count does
    // (AISmeltRules.TakeOutcome): done when there is nothing more to do and the step did some of it (Done: its confirmed pairs /
    // dishes; a wait: it waited), not done (blocked) when it did none. TakeCount: the step's count (L1: a take's words)
    public bool Countless;
    // 기지 설계 B9 (design 6.1 '자리 기다림은 단계 안에서', M2 · H1): the base design's hook placing a base item in the main base this build —
    // PlanWait: no slot now (the first design on its way, or the widening waited for): the step waits without a pick, its clock stopped
    // (not blocked); PlanStop: the wait's limit, stuck or claude down — blocked with these words. "" none. BaseWaitTicks: the base
    // design's judgements come and slots made (its count; a rise is the step's progress in every kind)
    public string PlanWait = "", PlanStop = "";
    public int BaseWaitTicks;
    public bool DirectRunning, DirectEnded, DirectStopPending, OtherSkillRunning;
    public string DirectSupplyWhy = "";
    public bool WatchStalled;
}

public enum DirectEndKind { None, Succeeded, Unconfirmed, Blocked }

public enum UseEndOutcome { Succeeded, Continue, Unconfirmed, Blocked, Preserve }

public static class DirectStepRules
{
    public const int MaxHunger = 100;

    public static DirectEndKind ClassifySleep(bool sawSleep, bool failed)
        => sawSleep && !failed ? DirectEndKind.Succeeded : DirectEndKind.Blocked;

    // Multi-count hunger food stops early once hunger reaches 100 and the item has no remaining instant HP/mana benefit.
    public static bool ShouldStopUseOnFullHunger(
        int goalCount,
        int consumedSoFar,
        int hungerAdd,
        int currentHunger,
        bool instantHp,
        int hp,
        int maxHp,
        bool instantMana,
        int mana,
        int maxMana)
    {
        if (goalCount <= 1 || consumedSoFar < 1 || hungerAdd <= 0 || currentHunger < MaxHunger) return false;
        if (instantHp && maxHp > 0 && hp < maxHp) return false;
        if (instantMana && maxMana > 0 && mana < maxMana) return false;
        return true;
    }

    // Multi-count direct use outcome classification:
    // failed always blocks (even after partial consumption); scan items settle after 1 attempt;
    // done with earlyDone and confirmedWork > 0 succeeds; done with partial consumption and !inputSent continues to the next slot;
    // cancelled before input preserves (unless explicit upperStop), after input ends Unconfirmed.
    public static UseEndOutcome ClassifyUse(
        bool done,
        bool failed,
        bool cancelled,
        int confirmedWork,
        int totalConfirmed,
        int goalCount,
        bool inputSent,
        bool isScanItem,
        bool upperStop = false,
        bool earlyDone = false,
        RecallPhase? recallCut = null)
    {
        if (cancelled && recallCut.HasValue)
            return recallCut == RecallPhase.Arrived && confirmedWork > 0 && earlyDone ? UseEndOutcome.Succeeded : UseEndOutcome.Blocked;
        int target = Math.Max(1, goalCount);
        int total = Math.Max(totalConfirmed, Math.Max(0, confirmedWork));
        if (failed) return total >= target && confirmedWork > 0 ? UseEndOutcome.Succeeded : UseEndOutcome.Blocked;
        if (isScanItem && confirmedWork > 0)
            return target > 1 ? UseEndOutcome.Blocked : UseEndOutcome.Succeeded;
        if (done)
        {
            if ((total >= target || earlyDone) && confirmedWork > 0) return UseEndOutcome.Succeeded;
            if (confirmedWork > 0 && !inputSent && total < target) return UseEndOutcome.Continue;
            return UseEndOutcome.Unconfirmed;
        }
        if (cancelled)
        {
            if ((total >= target || earlyDone && confirmedWork > 0) && !inputSent) return UseEndOutcome.Succeeded;
            if (inputSent) return UseEndOutcome.Unconfirmed;
            return upperStop ? UseEndOutcome.Blocked : UseEndOutcome.Preserve;
        }
        return UseEndOutcome.Blocked;
    }

    // How a look / sort_chest errand's end is read. None: no end kind — the run is not over (the approach takes the unseen
    // walk, or a cut walk is supplied again).
    //   done                                    the chest was opened and read / the sort's slot change was seen
    //   failed, unseenWalk && approachTakes     the walk found unseen ground the destination approach can go toward
    //   failed                                  otherwise blocked
    //   cancelled, upperStop                    the upper stop
    //   cancelled, otherwise                    cut by a fight, a hazard step or a meal: again, until interrupts reaches the limit
    public static DirectEndKind ClassifyLook(bool done, bool failed, bool cancelled, bool unseenWalk, bool approachTakes, bool upperStop, int interrupts)
    {
        if (done) return DirectEndKind.Succeeded;
        if (failed) return unseenWalk && approachTakes ? DirectEndKind.None : DirectEndKind.Blocked;
        if (!cancelled) return DirectEndKind.Blocked;
        if (upperStop) return DirectEndKind.Blocked;
        return interrupts >= AIChestPointRules.MaxInterrupts ? DirectEndKind.Blocked : DirectEndKind.None;
    }

    // sort_chest also: sortTimedOut — the request went and no slot change was seen in its time (result unknown);
    // sortRequested — a cancel after the request went is result unknown too (the request is not sent again).
    public static DirectEndKind ClassifySort(bool done, bool failed, bool cancelled, bool unseenWalk, bool approachTakes, bool upperStop, int interrupts,
        bool sortRequested, bool sortTimedOut)
    {
        if (done) return DirectEndKind.Succeeded;
        if (failed)
        {
            if (sortTimedOut) return DirectEndKind.Unconfirmed;
            return unseenWalk && approachTakes ? DirectEndKind.None : DirectEndKind.Blocked;
        }
        if (!cancelled) return DirectEndKind.Blocked;
        if (sortRequested) return DirectEndKind.Unconfirmed;
        if (upperStop) return DirectEndKind.Blocked;
        return interrupts >= AIChestPointRules.MaxInterrupts ? DirectEndKind.Blocked : DirectEndKind.None;
    }

    // sleep / use skip the non-combat meals while they run; look / sort_chest walk far, so they eat on the way
    public static bool SkipsEat(GoalKind kind) => kind == GoalKind.Sleep || kind == GoalKind.Use;

    // Preserves non-verb direct goals (Sleep/Use) across a reflex cancellation only before the action already took effect.
    public static bool ShouldPreserveOnReflexYield(GoalKind kind, bool reflexYield, bool useInputSent, bool sawSleep)
        => reflexYield && !AIChestPointRules.IsVerb(kind) && !useInputSent && !sawSleep;
}

public sealed class CraftPick : StepPick
{
    public bool Blocked;              // '막힘' 후보: the brain ends the step not-done (C5, then the plan's hold, follow)
    public string BlockedWhy = "";
    public StepWhy BlockedKind;       // the reason as a value (the step result's class, AIStepResult.ClsOf)
    public bool MoveBlocked, FacilityAccess, NoPathJudged;
    public (int id, int x, int y) WorkWay;
    public List<string> RelatedItems = new List<string>();
    // 요리 스크립트 검수 M1: a cook step with no count found its end (nothing more to do, some of it done) — the brain completes
    // it (goal_done, as AIGoals.CheckDone completes a measured step)
    public bool Completed;
    public string CompletedWhy = "";
}

public sealed class CraftScriptState : StepScriptState
{
    public const string CatStep = "step";
    public CraftScriptState(uint seed) : base(seed) { }
    // 실기 6 K9b · 검수 G1: the give step put its item down once, no receipt, and the item is in the bag again (this block is
    // reached only with the item in the bag) — the report says so, not "바닥에 둠" (the wiring leaves the floor words out for it)
    public const string FloorAgainWhy = "내려놓았으나 수령 확인 안 됨, 지금 가방에 다시 있음";
    // a craft step blocked for short materials: what is short and what was counted (ShortText), then the station as this character
    // knew it — known, it is not what was missing (the materials were). Said as of the block: the words stay in why_ended after it
    public static string CraftShortWords(CraftFacts f)
        => "막힌 때 재료 부족: " + (string.IsNullOrEmpty(f.ShortText) ? $"가방과 {AIStockScope.NearCraftLabel}를 합해도 모자람" : f.ShortText)
           + (f.StationNote == "" ? "" : ". " + f.StationNote + (!f.StationKnown ? "" : f.HandMade ? " — 그때 재료가 모자라 만들 수 없었음" : " — 제작대는 있었으나 그때 재료가 모자라 만들 수 없었음"));
    // 검수 G1-a (반영 확인): what came back is read against the bag right after the put down (at most what was put down; -1 unknown).
    // All of it back → FloorAgainWhy (no floor words). Otherwise the counts are said and the wiring adds the floor words.
    public static int FloorBack(int put, int bagAfter, int bagNow) => put <= 0 || bagAfter < 0 || bagNow < 0 ? -1 : Math.Max(0, Math.Min(put, bagNow - bagAfter));
    public static string FloorWhy(int put, int bagAfter, int bagNow)
    {
        int back = FloorBack(put, bagAfter, bagNow);
        if (back > 0 && back >= put) return FloorAgainWhy;
        return $"내려놓았으나 수령 확인 안 됨 — 바닥에 둔 수 {Math.Max(1, put)}"
            + (back > 0 ? $"(그 가운데 가방에 돌아온 수 {back})" : back < 0 ? "(가방에 돌아왔는지 모름)" : "")
            + (bagNow >= 0 ? $", 지금 가방 수 {bagNow}" : "") + "; 같은 단계에서 다시 내려놓지 않음";
    }
    // the clock's why of a pick it left out (검수 L2: a cook row left out for it is a stall; left out for another why it comes back)
    public const string StallWhy = "진척 없음";
    public const string CookWaitRule = "C9-솥곁에서기다림";   // 검수 M1: a wait step that waited (ByRule) ends done when nothing cooks
    public const string CookLookAgainRule = "C9-요리중다시봄";   // fix-1: a dish cooks, this build has no wait row — looked at again (CookLookAgainMax)
    public const string CookPuttingWaitRule = "C9-합승전송대기";   // another member is sending into a shared cooking pot — recheck once the send settles
    public const string CookTakenRule = "C9-남이가져감";   // another member took what I put into its bag → blocked with who (no chest take)
    public const string CookChestRule = "C9-상자에서찾기";   // what I put went to a shared chest (or soon) or nobody known took it, nothing else to do → blocked, where to look
    // review-bu02fix 중요 1: 'no row toward the goal' counts the rows the rules may take now — a failed errand row is only left out
    // (FailExcludeSeconds) and stays in the build, and with it counted the named chest's why was never said
    public bool NoUsableProgress(IEnumerable<(string key, bool progress)> rows, float now)
    {
        foreach (var r in rows) if (r.progress && !Excluded(r.key, now)) return false;
        return true;
    }
    // a store step's chest preparation row (CraftRole.ChestPrep): a row toward the goal that is no bag row, continue or wait — a walk
    // to a remembered chest, a chest placed, a stored chest taken out (AIChestSort.StoredChestTakeLabel)
    public static bool StorePrepRow(string kind, bool progress) => progress && kind != "inventory" && kind != "continue" && kind != "wait";
    // 기지 설계 B9: the wait pick (a base item with no slot now) — no row, not blocked; the step's clock stops while it waits
    public const string PlanWaitRule = "C-기지자리기다림";
    // a direct step's one row: its rule name, its words, and the words when no row is offered
    static string DirectRule(GoalKind step) => step == GoalKind.Sleep ? "C8-잠자기" : step == GoalKind.Use ? "C8-사용" : step == GoalKind.Look ? "C8-상자보기" : "C8-상자정렬";
    static string DirectRowWords(GoalKind step) => step == GoalKind.Sleep ? "침대에서 자기 바로 줄" : step == GoalKind.Use ? "물품 사용 바로 줄" : step == GoalKind.Look ? "상자 열어 보기 바로 줄" : "상자 정렬 바로 줄";
    static string DirectNoRowWords(GoalKind step) => step == GoalKind.Sleep ? "잠자기 후보 없음" : step == GoalKind.Use ? "물품 사용 후보 없음" : step == GoalKind.Look ? "상자 열어 보기 후보 없음" : "상자 정렬 후보 없음";
    string _lastKey = "";            // 반영 확인 A: the last row picked (its end clears the commit; the clock still judges it)
    string _lastFailRole = "", _lastFailWhy = "";
    string _accessKey = "";
    bool _namedPick, _namedWalk;

    static bool FacilityWalk(string role) => role == CraftRole.CheckWalk || role == CraftRole.StationWalk || role == CraftRole.CookWalk;
    static bool FacilityUse(string role) => role == CraftRole.Exact || role == CraftRole.SmeltPut || role == CraftRole.SmeltTake
        || role == CraftRole.CookPut || role == CraftRole.CookTake;
    bool AccessRow(CraftRow row) => _accessKey != "" && row.NamedFacility && row.ExKey == _accessKey && row.Role == _lastFailRole;
    string _stepKey; int _done; float _dist = -1f; string _hand = ""; int _smeltOut; float _smeltLeft = -1f; int _baseWait;
    public AIWayMemory Way;
    public int PlaceFails;            // place tiles failed for the tile's sake in a row
    public int CookLookAgain;         // 요리 스크립트 fix-1: builds in a row a dish cooked with no wait row (CookLookAgainMax)
    public int GiveOtherTaken;        // unusedfix-8 결함 A: gives of this step given again after another player took the item (GiveOtherTakenRetries)
    public float GiveTrackElapsed;
    public int GiveSightLost;
    float _giveTrackLastAt = -1f;
    int _watchStallRecoveries;
    public string LastBlocked = "";

    public override void ClearCommit() { base.ClearCommit(); _giveTrackLastAt = -1f; }
    public bool GiveTrackBudgetOver(float now)
        => GiveTrackElapsed + (_giveTrackLastAt >= 0f && now > _giveTrackLastAt ? now - _giveTrackLastAt : 0f) >= AIGiveFacts.GiveTrackMaxSeconds;

    static float ClockOf(CraftFacts f, CraftScriptParams P)
    {
        switch (f.Step)
        {
            case GoalKind.Craft: return P.CraftClockSeconds;
            case GoalKind.Smelt: return f.Mode == "take" ? -1f : P.SmeltPutClockSeconds;   // take: the stall verdict decides
            case GoalKind.Place: case GoalKind.Pickup: case GoalKind.ClearFloor: return P.PlaceClockSeconds;
            case GoalKind.Store: case GoalKind.Take: return P.ChestClockSeconds;
            case GoalKind.Equip: case GoalKind.Hold: case GoalKind.Unequip: return P.EquipClockSeconds;
            case GoalKind.Cook: return P.CookClockSeconds;                                 // 요리 스크립트: the pot's own progress counts (Progressed)
            case GoalKind.Look: case GoalKind.SortChest: return P.DirectClockSeconds;
            case GoalKind.Drop: return P.GiveClockSeconds;
            default: return -1f;                                                           // Give uses its 45s tracking limit; Sleep / Use are intentional wait goals
        }
    }

    // the step's progress by its own meaning (design 2-0); a newly seen cell and items off the step never count
    public static bool Progressed(CraftFacts before, CraftFacts now)
    {
        if (before == null) return true;
        if (now.Done > before.Done) return true;
        if (now.BaseWaitTicks > before.BaseWaitTicks) return true;   // 기지 설계 B9 (H1): a base design judgement came / a slot was made
        // 검수 반영 2: a walk of the step's own (to the station, the place, the chest, the recipient) going nearer is progress
        bool nearer = before.TargetDist >= 0f && now.TargetDist >= 0f && now.TargetDist < before.TargetDist - 0.5f;
        switch (now.Step)
        {
            case GoalKind.Craft: case GoalKind.Place: case GoalKind.Pickup: case GoalKind.ClearFloor: return now.Going && nearer;
            case GoalKind.Smelt: return now.Mode == "take" ? now.SmeltOut > before.SmeltOut || now.SmeltLeft >= 0f && before.SmeltLeft >= 0f && now.SmeltLeft < before.SmeltLeft : now.Going && nearer;
            case GoalKind.Store: case GoalKind.Take: case GoalKind.Give: case GoalKind.Drop:
            case GoalKind.Look: case GoalKind.SortChest:
                return nearer;
            case GoalKind.Equip: case GoalKind.Hold: case GoalKind.Unequip: return (now.HandState ?? "") != (before.HandState ?? "");
            // 요리 스크립트 (2026-11-14): put / fill / clear — the confirmed pairs (Done) or the walk nearer; take / wait / no mode — also the
            // pot's output growing or a dish's time left going down (a wait beside a cooking pot is progress, a pot that stopped is not)
            case GoalKind.Cook:
                if (now.Going && nearer) return true;
                if (now.Mode == "put" || now.Mode == "fill" || now.Mode == "clear") return false;
                return now.SmeltOut > before.SmeltOut || now.SmeltLeft >= 0f && before.SmeltLeft >= 0f && now.SmeltLeft < before.SmeltLeft;
            default: return false;
        }
    }

    // A skill ended (the brain tells every end while a ① step runs). status: 0 done, 1 failed, 2 cancelled. tileFault: the
    // place skill's failure was the tile's (AIPlace TileFault) — that tile is left out and counted (2-3). head: the failure's
    // short words for the left-out table (AISkill.FailHead: a walk's head, else the reason); null: the reason
    public void NoteEnd(string runKey, int status, string reason, bool tileFault, float now, CraftScriptParams P, string head = null, bool walkFailure = false, bool preSendSightLost = false)
    {
        if (string.IsNullOrEmpty(runKey) || runKey != CommitRunKey) return;
        string key = CommitKey, tier = CommitTier;
        if (tier == CraftRole.GiveApproach && _giveTrackLastAt >= 0f && now > _giveTrackLastAt)
            GiveTrackElapsed += now - _giveTrackLastAt;
        ClearCommit();
        if (status == 1)
        {
            if (AIGiveSpot.OtherTaken(reason) && GiveOtherTaken < P.GiveOtherTakenRetries) { GiveOtherTaken++; return; }
            if (preSendSightLost && tier == CraftRole.Give && GiveSightLost < P.GiveSightLostRetries && GiveTrackElapsed < AIGiveFacts.GiveTrackMaxSeconds) { GiveSightLost++; return; }
            string failWhy = head ?? reason ?? "";
            Defer(key, now + P.FailExcludeSeconds, DeferKind.FailRest, "실패: " + failWhy, failWhy.Trim());
            _accessKey = _namedPick && (FacilityWalk(tier) || FacilityUse(tier) && walkFailure) ? key : "";
            _lastFailRole = tier;
            _lastFailWhy = failWhy.Trim();
            if (tileFault) PlaceFails++;
        }
        else
        {
            _namedWalk = false;
            if (status == 0) PlaceFails = 0;
        }
    }

    public CraftPick Decide(IList<CraftRow> rows, CraftFacts f, CraftScriptParams P)
    {
        var pick = new CraftPick { Seed = Seed };
        float now = f.Now;
        // a new step (or the first look, or back after a fight): the clocks start over
        if (_stepKey != f.StepKey || _away || now - LastDecisionAt > P.AwaySeconds)
        {
            if (_stepKey != f.StepKey) { StallSteps = 0; _watchStallRecoveries = 0; PlaceFails = 0; CookLookAgain = 0; GiveOtherTaken = 0; GiveTrackElapsed = 0f; GiveSightLost = 0; _giveTrackLastAt = -1f; LastBlocked = ""; _lastKey = ""; _accessKey = ""; _namedPick = _namedWalk = false; _lastFailRole = ""; _lastFailWhy = ""; if (f.RunningKey != CommitRunKey) ClearCommit(); }
            _stepKey = f.StepKey; _progressAt = now; _done = f.Done; _dist = f.TargetDist; _hand = f.HandState ?? ""; _smeltOut = f.SmeltOut; _smeltLeft = f.SmeltLeft; _baseWait = f.BaseWaitTicks;
        }
        _away = false; LastDecisionAt = now;
        var before = new CraftFacts { Step = f.Step, Mode = f.Mode, Done = _done, TargetDist = _dist, HandState = _hand, SmeltOut = _smeltOut, SmeltLeft = _smeltLeft, BaseWaitTicks = _baseWait };
        bool progressed = Progressed(before, f);
        if (progressed)
        {
            _progressAt = now; if (f.Done > _done) StallSteps = 0; _watchStallRecoveries = 0;
            _done = f.Done; _dist = f.TargetDist; _hand = f.HandState ?? ""; _smeltOut = f.SmeltOut; _smeltLeft = f.SmeltLeft; _baseWait = f.BaseWaitTicks;
        }
        else if (f.TargetDist >= 0f && (_dist < 0f || f.TargetDist < _dist)) _dist = f.TargetDist;

        int cont = -1, wait = -1;
        for (int i = 0; i < rows.Count; i++) { if (rows[i].Kind == "continue" && cont < 0) cont = i; if (rows[i].Kind == "wait" && wait < 0) wait = i; }
        bool running = !string.IsNullOrEmpty(f.RunningKey);
        bool own = running && f.RunningKey == CommitRunKey && cont >= 0;
        if (running && f.RunningKey == CommitRunKey && CommitTier == CraftRole.GiveApproach)
        {
            if (_giveTrackLastAt >= 0f && now > _giveTrackLastAt) GiveTrackElapsed += now - _giveTrackLastAt;
            _giveTrackLastAt = now;
        }
        else
        {
            _giveTrackLastAt = -1f;
        }
        bool giveTrackTimedOut = GiveTrackElapsed >= AIGiveFacts.GiveTrackMaxSeconds;
        bool Usable(CraftRow r) => !Excluded(r.ExKey, now) && !(running && r.Key == f.RunningKey) && (!r.InHotZone || r.Kind == "retreat");
        bool contHot = cont >= 0 && rows[cont].InHotZone;
        if (contHot && own && CommitCat != CatRetreat && CommitCat != CatEat) { ClearCommit(); own = false; }
        LastDangerSpotId = -1;
        string FindHotZoneWhy(out int spotId)
        {
            spotId = -1;
            if (contHot) { spotId = rows[cont].HotZoneSpotId; return DangerWhy(rows[cont].HotZoneWhy); }
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.InHotZone && r.Kind != "retreat" && r.Kind != "away" && r.Kind != "eat" && r.Kind != "wait" && r.Kind != "stop_action")
                { spotId = r.HotZoneSpotId; return DangerWhy(r.HotZoneWhy); }
            }
            return "";
        }
        string note = "";
        CraftPick Take(int i, string rule, string why, string cat, string tier)
        {
            pick.Index = i; pick.Rule = rule; pick.Why = why + note; pick.Tier = tier; CookLookAgain = 0;
            if (cat != null)
            {
                var r = rows[i];
                bool same = r.ExKey == CommitKey;
                CommitKey = r.ExKey; CommitCat = cat; CommitTier = tier; if (!same) CommitAt = now; _lastKey = r.ExKey;
                CommitRunKey = r.Key;
                if (tier == CraftRole.GiveApproach) _giveTrackLastAt = now;
                else _giveTrackLastAt = -1f;
                _namedPick = r.NamedFacility;
                _namedWalk = _namedPick && FacilityWalk(tier);
                if (cat == CatStep) _accessKey = "";
            }
            Count(rule);
            return pick;
        }
        // 요리 스크립트 검수 M1: a cook step with no count found its end — the brain completes it (goal_done)
        CraftPick Complete(string why)
        {
            pick.Index = -1; pick.Completed = true; pick.CompletedWhy = why; pick.Rule = "C9-단계끝"; pick.Why = why + note;
            ClearCommit(); Count(pick.Rule);
            return pick;
        }
        CraftPick Block(string why, StepWhy kind, bool moveBlocked = false, bool access = false, bool allowDangerWait = true)
        {
            if (allowDangerWait)
            {
                string hotWhy = FindHotZoneWhy(out int hotSpotId);
                if (hotWhy != "") return DangerWait(hotWhy, hotSpotId);
            }
            if (f.ReplanPending)
            {
                pick.Index = -1;
                pick.Rule = "C-재계획대기";
                pick.Why = "상위 재계획 대기 중 차단 종료 보류" + note;
                _progressAt = now;
                ClearCommit();
                Count(pick.Rule);
                return pick;
            }
            pick.Index = -1; pick.Blocked = true; pick.BlockedWhy = why; pick.BlockedKind = kind; pick.MoveBlocked = moveBlocked;
            pick.FacilityAccess = access;
            pick.RelatedItems = CollectRelatedItems(f);
            pick.Rule = "C-막힘"; pick.Why = why + note; LastBlocked = why;
            ClearCommit(); Count(pick.Rule);
            return pick;
        }
        // 기지 설계 B9 (6.1 M2 · H1): no slot now — the step waits in itself (no pick, not blocked) and its clock stops while it waits
        CraftPick PlanWait()
        {
            pick.Index = -1; pick.Rule = PlanWaitRule; pick.Why = f.PlanWait + note;
            _progressAt = now; ClearCommit(); _lastKey = ""; Count(pick.Rule);
            return pick;
        }
        CraftPick DangerWait(string hotWhy, int spotId)
        {
            LastDangerSpotId = spotId;
            pick.Index = wait >= 0 && !rows[wait].InHotZone ? wait : -1;
            pick.Rule = RuleDangerWait; pick.Why = $"활성 위험 구역 대기({hotWhy})" + note;
            _progressAt = now; ClearCommit(); _lastKey = ""; Count(pick.Rule);
            return pick;
        }
        // the base design's say on a base item with no slot (C4 · C9 · C5 · C6): its stop (blocked), its wait, or null (as before)
        CraftPick PlanNoSlot() => !string.IsNullOrEmpty(f.PlanStop) ? Block(f.PlanStop, StepWhy.NoSpot) : !string.IsNullOrEmpty(f.PlanWait) ? PlanWait() : null;

        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        if (hpFrac <= P.FleeHpStart) Careful = true; else if (hpFrac >= P.FleeHpEnd) Careful = false;
        var interrupt = Interrupts(rows, f, P, hpFrac, own, cont, Usable, Take, out string noRetreat, out string noFood, skipEat: DirectStepRules.SkipsEat(f.Step));
        if (interrupt != null) return interrupt;
        note = noRetreat + noFood;

        // ---- the progress clock and no-progress watch stall guard
        float clock = ClockOf(f, P);
        bool watchAllowed = clock > 0f || f.Step == GoalKind.Give;
        string judged = CommitKey != "" ? CommitKey : (_lastKey != "" ? _lastKey : (f.DirectRunning ? f.RunningKey : ""));
        bool canJudgeBase = !string.IsNullOrEmpty(judged) && string.IsNullOrEmpty(f.PlanWait) && !f.ReplanPending
            && now - LastStepAt >= P.StallStepGapSeconds && (CommitKey == "" || now - CommitAt >= P.MinHoldSeconds);
        bool clockDue = canJudgeBase && clock > 0f && now - _progressAt >= clock;
        bool watchStallDue = canJudgeBase && watchAllowed && !progressed && f.WatchStalled;
        if (clockDue || watchStallDue)
        {
            StallSteps++; LastStepAt = now;
            if (watchStallDue) _watchStallRecoveries++;
            if (now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt;
            string stallTag = watchStallDue && !clockDue ? "무진척 감시 정체로" : $"{now - _progressAt:F0}초 진척 없어";
            note += $" [자체 복구 {StallSteps}단계: '{judged}'이(가) {stallTag} {P.StallExcludeSeconds:F0}초 뺌]";
            bool walkStall = _namedWalk && judged == _lastKey;
            _accessKey = "";
            Defer(judged, now + P.StallExcludeSeconds, DeferKind.Stall, StallWhy); _lastKey = "";
            ClearCommit(); _progressAt = now;
            own = false;
            bool directChest = f.Step == GoalKind.Look || f.Step == GoalKind.SortChest;
            if (watchStallDue && _watchStallRecoveries >= 2)
                return Block($"무진척 감시 정체 재발({_watchStallRecoveries}회): '{judged}' 진척 없음", StepWhy.Stalled, moveBlocked: directChest, access: walkStall);
            if (directChest && StallSteps >= 2)
                return Block($"상자 작업 정체({clock:F0}초씩 {StallSteps}회 진척 없음): '{judged}'", StepWhy.Stalled, moveBlocked: true);
            if (StallSteps > P.MaxSelfSteps) return Block($"단계 진척(만든·옮긴 수, 다가감)이 {clock:F0}초씩 {StallSteps}번 없음 — 자체 복구 한도", StepWhy.Stalled, access: walkStall);
        }
        // ---- the smelt take stall (2-2): the alert was told and it stalls on SmeltStallMoreSeconds more
        if (f.Step == GoalKind.Smelt && f.Mode == "take" && f.SmeltStalled && f.SmeltAlertAt >= 0f && now - f.SmeltAlertAt >= P.SmeltStallMoreSeconds)
            return Block($"꺼내기 정체: 정체 알림 뒤 {now - f.SmeltAlertAt:F0}초 더 출력도 남은 시간도 그대로", StepWhy.Stalled);

        bool GiveRecipientDanger(bool runningApproach, out string why)
        {
            why = "";
            if (f.Step != GoalKind.Give || (!runningApproach && (f.RecipientVisible || !f.RecipientTrackable))) return false;
            bool targetOneHit = f.RecipientOneHitEnemy;
            if (!targetOneHit)
            {
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Role == CraftRole.GiveApproach && rows[i].OneHitEnemy) { targetOneHit = true; break; }
            }
            return FollowSafetyRules.CheckTargetDanger(f.HasRecipientPos ? Way : null, f.RecipientX, f.RecipientY, f.X, f.Y, now, FightSpotParams.Default.Tiles, false, targetOneHit, out _, out why);
        }
        string GiveDangerWhy(string dangerWhy) => string.IsNullOrEmpty(dangerWhy) ? "수령자 근처에 치명 위협이 있어 접근 중단" : "수령자 근처에 치명 위협이 있어 접근 중단 — " + dangerWhy;
        string GiveGoneWhy() => string.IsNullOrEmpty(f.RecipientGoneWhy) ? "받는 사람이 안 보임(추적 불가)" : f.RecipientGoneWhy;

        if (own && CommitCat == CatStep && CommitTier == CraftRole.GiveApproach && f.Step == GoalKind.Give)
        {
            if (!f.InBag && !f.Delivered) return Block("가방에 그 물품이 없음", StepWhy.NoItem);
            if (f.FloorLeft && !f.Delivered) return Block(FloorWhy(f.FloorPut, f.FloorBagAfter, f.BagNow), StepWhy.NotTaken);
            if (GiveRecipientDanger(true, out string runDangerWhy)) return Block(GiveDangerWhy(runDangerWhy), StepWhy.NoRecipient);
            if (giveTrackTimedOut) return Block("받는 사람 추적 시간 초과(45초)", StepWhy.NoRecipient);
            if (!f.RecipientVisible && !f.RecipientTrackable) return Block(GiveGoneWhy(), StepWhy.NoRecipient);
        }

        // ---- hold: what runs is the step's work → it goes on
        if (own && CommitCat == CatStep) return Take(cont, "C-하던일계속", $"하던 일({CommitKey})을 이어 감", null, CommitTier);

        int Find(string role) { for (int i = 0; i < rows.Count; i++) if (rows[i].Role == role && Usable(rows[i])) return i; return -1; }
        CraftPick Step(int i, string rule, string why) => Take(i, rule, why, CatStep, rows[i].Role);

        switch (f.Step)
        {
            case GoalKind.Craft:
            {
                int i = Find(CraftRole.Exact);
                if (i >= 0) return Step(i, "C1-정확제작", "정확 제작 후보");
                if (f.MaterialShort && !f.ChestUnknown) return Block(CraftShortWords(f), StepWhy.MaterialShort);
                i = Find(CraftRole.CheckWalk); if (i < 0) i = Find(CraftRole.StationWalk);
                if (i >= 0) return Step(i, "C3-제작대로", f.MaterialShort ? $"{AIStockScope.NearCraftLabel} 가운데 {AIStockScope.UnseenMark}가 있어 가서 확인" : "기억한 제작대가 화면 밖이라 그쪽으로");
                // 공용생활 C4 (합의 4 '알고 놓기'): a base station of that kind another member saw — go and see it before placing one more
                i = Find(CraftRole.TeamStation);
                if (i >= 0) return Step(i, "C4-공용제작대로", "기지에 같은 종류 제작대가 있음(다른 멤버가 봄, 내 기억엔 없음) — 하나 더 놓지 않고 가서 봄");
                i = BestPlace(rows, Usable, CraftRole.PlaceStation);
                if (i >= 0) return Step(i, "C4-제작대놓기", "제작대가 가방에 있어 놓기 후보 1위 칸에 놓음");
                // 기지 설계 B9 (6.1 M1): the station's base design slot is far — walk to it (then the place row there); no slot: wait / stop
                i = Find(CraftRole.PlanSlotWalk);
                if (i >= 0) return Step(i, "C4-계획자리로", "기지 설계의 제작대 자리가 멀어 그 자리로 감(도착 뒤 놓기)");
                var ns = PlanNoSlot(); if (ns != null) return ns;
                // the main reason first: short materials (the station is not what is missing then), else no row to choose
                string craftFail = LeftOutReason(rows, now, out bool craftAccess, CraftRole.Exact, CraftRole.CheckWalk, CraftRole.StationWalk, CraftRole.TeamStation, CraftRole.PlaceStation, CraftRole.PlanSlotWalk);
                string craftFailNote = craftFail == "" ? "" : $" — {craftFail}";
                bool noBagStation = !f.StationKnown && f.StationNote != "" && !f.BagStation;
                bool craftMove = !f.MaterialShort && HasLeftOutWalk(rows, now, CraftRole.CheckWalk, CraftRole.StationWalk, CraftRole.TeamStation, CraftRole.PlanSlotWalk);
                return Block(f.MaterialShort ? CraftShortWords(f) + (noBagStation ? ". 가방에 놓을 제작대도 없었음" : "")
                    : "막힌 때 고를 제작 실행이 없었음(이 품목을 만드는 선택지·제작대로 가기·제작대 놓기 모두 없음)" + (f.StationNote == "" ? "" : ". " + f.StationNote) + (noBagStation ? ", 가방에 놓을 제작대도 없었음" : "") + craftFailNote, f.MaterialShort ? StepWhy.MaterialShort : StepWhy.NothingToDo, moveBlocked: craftMove,
                    access: !f.MaterialShort && (craftFail == "" ? f.CraftNoWay : craftAccess));
            }
            case GoalKind.Smelt:
            {
                if (f.Mode == "take")
                {
                    int t = Find(CraftRole.SmeltTake);
                    if (t >= 0 && f.SmeltOutput) return Step(t, "C2-꺼내기", "출력이 있어 꺼냄");
                    int hw = Find(CraftRole.SmeltHereWait);   // 공용 용광로 순서 #19: no clear row, only the wait for the owner beside its share
                    if (hw >= 0 && t < 0) return Step(hw, "C2-주인기다림", "출력의 다른 결과물이 곁에서 꺼내는 멤버의 먼저 넣은 몫 — 비우기 전에 기다림(최대 30초)");
                    int pw = Find(CraftRole.SmeltPickWait);
                    if (pw >= 0 && t < 0) return Step(pw, "C2-맡기기기다림", "내 몫을 옮긴 멤버가 공용 상자에 맡기기를 기다림(최대 30초)");
                    int w = Find(CraftRole.SmeltWait);
                    // 사용자 플레이 3 H: the wait stands where it is — far from the station it walks beside it first
                    int near = w >= 0 && rows[w].Dist > P.StationNearTiles ? Find(CraftRole.StationNear) : -1;
                    if (w >= 0 && f.SmeltBusy) return near >= 0 ? Step(near, "C2-시설곁으로", $"가공 중 — 시설에서 {rows[w].Dist:F1}칸이라 기다리기 전에 시설 곁으로 감")
                        : Step(w, "C2-곁에서기다림", f.SmeltLeft >= 0f ? $"가공 중(남은 약 {f.SmeltLeft:F0}초) — 시설 곁에서 기다림" : "가공 중 — 시설 곁에서 기다림");
                    if (t >= 0) return Step(t, "C2-꺼내기", "꺼내기 후보");
                    if (w >= 0) return near >= 0 ? Step(near, "C2-시설곁으로", $"시설에서 {rows[w].Dist:F1}칸이라 기다리기 전에 시설 곁으로 감") : Step(w, "C2-곁에서기다림", "시설 곁에서 기다림");
                    // smelttake (base14g 실기 K3 t=1458.2): the step set again (a new rev, a new state: not own) while the wait an earlier
                    // rev picked still runs — its row is the running key's (not usable) → the wait goes on, never blocked (검수 하-2: the
                    // words say only what is checked — a wait row of this build under the running key)
                    if (running && cont >= 0 && RunningWait(rows, f.RunningKey)) return Take(cont, "C-하던일계속", $"도는 기다림({f.RunningKey})을 이어 감", CatStep, CraftRole.SmeltWait);
                }
                else
                {
                    int p = Find(CraftRole.SmeltPut);
                    if (p >= 0) return Step(p, "C2-넣기", "넣기 후보");
                    // 검수 반영 6: the station's other material / result to take out first, or a sent press to confirm
                    p = Find(CraftRole.SmeltTake); if (p >= 0) return Step(p, "C2-먼저비우기", "넣기 전에 시설 칸을 먼저 비움");
                    p = Find(CraftRole.SmeltHereWait); if (p >= 0) return Step(p, "C2-주인기다림", "출력의 다른 결과물이 곁에서 꺼내는 멤버의 먼저 넣은 몫 — 비우기 전에 기다림(최대 30초)");   // 공용 용광로 순서 #19
                    p = Find(CraftRole.SmeltWait); if (p >= 0) return Step(p, "C2-확인기다림", "보낸 넣기가 확인되기를 기다림");
                }
                int s = Find(CraftRole.StationWalk); if (s < 0) s = Find(CraftRole.CheckWalk);
                if (s >= 0) return Step(s, "C2-시설로", "가공 시설이 화면 밖이라 그쪽으로");
                if (f.Mode != "take")
                {
                    bool putAccess = f.SmeltNoWay;
                    string putWhy = !string.IsNullOrEmpty(f.SmeltWhy) ? f.SmeltWhy : LeftOutReason(rows, now, out putAccess, CraftRole.SmeltPut, CraftRole.SmeltTake, CraftRole.StationWalk, CraftRole.CheckWalk);
                    bool putMove = f.SmeltNoWay || HasLeftOutWalk(rows, now, CraftRole.StationWalk, CraftRole.CheckWalk);
                    return Block(string.IsNullOrEmpty(putWhy) ? "넣기 후보 없음" : "넣기 후보 없음: " + putWhy, StepWhy.NothingToDo, moveBlocked: putMove, access: putAccess);
                }
                // smelttake (base14g 실기 결함 3 A · B): the real why the build had no row (the bag's room, no way) or the station walk left
                // out after it failed — the step still ends blocked, with that why (none: the words as before). 검수 하-3: joined by ':' (the
                // bag's why has its own '—')
                string leftOutWalk = LeftOutWalk(rows, now, out bool takeAccess);
                if (!string.IsNullOrEmpty(f.SmeltWhy)) takeAccess = f.SmeltNoWay;
                else if (leftOutWalk == "" && _lastFailRole == CraftRole.SmeltTake)
                {
                    foreach (var row in rows)
                        if (AccessRow(row) && TryGetDefer(row.ExKey, now, out var failure) && failure.IsFailure)
                        { takeAccess = true; break; }
                }
                string smeltWhy = string.IsNullOrEmpty(f.SmeltWhy) ? leftOutWalk : f.SmeltWhy;
                bool takeMove = f.SmeltNoWay || !string.IsNullOrEmpty(leftOutWalk);
                return Block("꺼낼 것도 기다릴 가공도 없음" + (string.IsNullOrEmpty(smeltWhy) ? "" : ": " + smeltWhy), StepWhy.NothingToDo, moveBlocked: takeMove, access: takeAccess);
            }
            case GoalKind.Place:
            {
                if (PlaceFails >= P.PlaceTileFails) return Block($"놓을 칸 {PlaceFails}곳이 잇달아 칸 탓으로 실패", StepWhy.NoSpot);
                int i = BestPlace(rows, Usable, CraftRole.PlaceTile);
                if (i >= 0) return Step(i, "C5-놓기", $"놓을 칸 점수 1위({rows[i].Score:F1})");
                i = Find(CraftRole.PlanSlotWalk);  // 기지 설계 B9 (6.1): a base item's design slot is far — walk to it
                if (i >= 0) return Step(i, "C5-계획자리로", "기지 설계의 계획 자리가 멀어 그 자리로 감(도착 뒤 놓기)");
                i = Find(CraftRole.StationWalk);   // 검수 반영 1: the place is far (or out of the area): walk to it first
                if (i >= 0) return Step(i, "C5-놓을곳으로", "놓을 칸 후보가 아직 없어 놓을 곳으로 감");
                var ns = PlanNoSlot(); if (ns != null) return ns;
                string placeWhy = !string.IsNullOrEmpty(f.PlaceWhy) ? f.PlaceWhy : LeftOutReason(rows, now, CraftRole.PlaceTile, CraftRole.PlanSlotWalk, CraftRole.StationWalk);
                bool placeMove = f.PlaceNoWay || HasLeftOutWalk(rows, now, CraftRole.PlanSlotWalk, CraftRole.StationWalk);
                return Block(string.IsNullOrEmpty(placeWhy) ? "놓을 칸 후보 없음" : "놓을 칸 후보 없음 — " + placeWhy, StepWhy.NoSpot, moveBlocked: placeMove);
            }
            case GoalKind.Pickup:
            {
                int i = Find(CraftRole.StationWalk);
                if (i >= 0) return Step(i, "C5-내용물줍기", "바닥에 남은 상자 내용물을 주우러 감");
                string pickupWhy = !string.IsNullOrEmpty(f.PlaceWhy) ? f.PlaceWhy : LeftOutReason(rows, now, CraftRole.StationWalk);
                bool pickupMove = f.PlaceNoWay || HasLeftOutWalk(rows, now, CraftRole.StationWalk);
                return Block(string.IsNullOrEmpty(pickupWhy) ? "바닥 내용물 줍기 후보 없음" : pickupWhy, StepWhy.NothingToDo, moveBlocked: pickupMove);
            }
            case GoalKind.ClearFloor:
            {
                int i = Find(CraftRole.ClearFloor);
                if (i >= 0) return Step(i, "C5-바닥청소", "구역 내 자연 바닥을 괭이로 청소");
                i = Find(CraftRole.StationWalk);
                if (i >= 0) return Step(i, "C5-청소구역으로", "구역의 남은 칸을 확인·청소하러 감");
                if (f.HoeMissing)
                    return Block(string.IsNullOrEmpty(f.PlaceWhy) ? "자연 바닥을 치울 괭이가 없음" : f.PlaceWhy, StepWhy.NoItem);
                if (f.ZeroTargets)
                    return Block(string.IsNullOrEmpty(f.PlaceWhy) ? "지정 구역에 치울 자연 바닥이 없음" : f.PlaceWhy, StepWhy.WrongWhere);
                string clearWhy = !string.IsNullOrEmpty(f.PlaceWhy) ? f.PlaceWhy : LeftOutReason(rows, now, CraftRole.ClearFloor, CraftRole.StationWalk);
                bool clearMove = f.PlaceNoWay || HasLeftOutWalk(rows, now, CraftRole.StationWalk);
                return Block(string.IsNullOrEmpty(clearWhy) ? "바닥 청소 후보 없음" : clearWhy, StepWhy.HeldTiles, moveBlocked: clearMove);
            }
            case GoalKind.Store: case GoalKind.Take:
            {
                // a chest errand of this goal failed: tried once — the step ends blocked, not on to another chest (the upper model decides)
                CraftPick ChestBlocked()
                {
                    var failure = f.ChestFailure ?? ChestBlock.Unknown();
                    string words = failure.Words;
                    if (f.Step == GoalKind.Take && f.TakeMoved > 0)
                    {
                        string rest = f.TakeCount > f.TakeMoved ? $"나머지 {f.TakeCount - f.TakeMoved}개" : "나머지";
                        words = $"이번 단계에 {f.TakeMoved}{(f.TakeCount > 0 ? "/" + f.TakeCount : "")}개는 꺼내 가방에 있음, {rest}: {words}";
                    }
                    return Block(words, failure.Kind, moveBlocked: failure.MoveBlocked, access: f.ChestNoWay && failure.MoveBlocked);
                }
                if (f.ErrandFailed) return ChestBlocked();
                int i = Find(CraftRole.Chest);
                if (i >= 0) return Step(i, "C6-상자심부름", rows[i].Loaded ? "상자를 지목하지 않아 코드가 고른 상자의 심부름 줄" : "지목한 상자의 바로 심부름 줄");
                if (f.Step == GoalKind.Store)
                {
                    i = Find(CraftRole.ChestPrep); if (i >= 0) return Step(i, "C6-상자준비", "넣을 상자가 없어 상자 준비 길");
                    // 기지 설계 B9 (6.1): the bag's chest goes to its design slot — far: walk there; no slot: wait / stop
                    i = Find(CraftRole.PlanSlotWalk); if (i >= 0) return Step(i, "C6-계획자리로", "넣을 상자가 없어 가방의 상자를 기지 설계의 상자 자리에 놓으러 감");
                    var ns = PlanNoSlot(); if (ns != null) return ns;
                }
                return ChestBlocked();
            }
            case GoalKind.Give: case GoalKind.Drop:
            {
                if (!f.InBag && !f.Delivered) return Block("가방에 그 물품이 없음", StepWhy.NoItem);
                // 실기 6 K9b (seg-k-k9b 389~441: one sword left on the floor four times — it came back into the bag between): one
                // give step puts its item on the floor once; after that the step ends blocked and the report says where it lies
                if (f.Step == GoalKind.Give && f.FloorLeft && !f.Delivered) return Block(FloorWhy(f.FloorPut, f.FloorBagAfter, f.BagNow), StepWhy.NotTaken);
                if (f.Step == GoalKind.Give && !f.RecipientVisible)
                {
                    if (!f.RecipientTrackable) return Block(GiveGoneWhy(), StepWhy.NoRecipient);
                    if (GiveRecipientDanger(false, out string dangerWhy)) return Block(GiveDangerWhy(dangerWhy), StepWhy.NoRecipient);
                    if (giveTrackTimedOut) return Block("받는 사람 추적 시간 초과(45초)", StepWhy.NoRecipient);
                    int app = Find(CraftRole.GiveApproach);
                    if (app >= 0)
                    {
                        var picked = Step(app, "C7-수령자추적", "받는 사람이 화면 밖이라 따라가기로 접근");
                        _giveTrackLastAt = now;
                        return picked;
                    }
                    string appWhy = LeftOutReason(rows, now, CraftRole.GiveApproach);
                    bool appMove = HasLeftOutWalk(rows, now, CraftRole.GiveApproach);
                    return Block(string.IsNullOrEmpty(appWhy) ? "받는 사람에게 접근할 수 없음(추적 후보 없음)" : $"받는 사람에게 접근할 수 없음 — {appWhy}", StepWhy.NoRecipient, moveBlocked: appMove);
                }
                int i = Find(f.Step == GoalKind.Give ? CraftRole.Give : CraftRole.Drop);
                if (i >= 0) return Step(i, f.Step == GoalKind.Give ? "C7-건네기" : "C7-내려놓기", f.Step == GoalKind.Give ? "받는 사람이 보여 건네기 줄" + (GiveOtherTaken > 0 ? $"(앞 건네기를 다른 플레이어가 주워 다시 건넴 {GiveOtherTaken}/{P.GiveOtherTakenRetries})" : "") : "내려놓기 줄");
                if (f.Step == GoalKind.Give)
                {
                    for (int k = 0; k < rows.Count; k++)
                        if (rows[k].Role == CraftRole.Give && rows[k].InHotZone)
                            return Block($"받는 사람이 위험 구역 안({DangerWhy(rows[k].HotZoneWhy)}) — 건네기 중단", StepWhy.NoRecipient, allowDangerWait: false);
                }
                string giveWhy = LeftOutReason(rows, now, f.Step == GoalKind.Give ? CraftRole.Give : CraftRole.Drop);
                string giveHead = f.Step == GoalKind.Give ? "건네기 줄 없음" : "내려놓기 줄 없음";
                return Block(string.IsNullOrEmpty(giveWhy) ? giveHead : $"{giveHead} — {giveWhy}", StepWhy.RuleGap);
            }
            case GoalKind.Equip: case GoalKind.Hold: case GoalKind.Unequip:
            {
                int i = Find(CraftRole.Direct);
                if (f.Step == GoalKind.Unequip)
                {
                    if (i >= 0) return Step(i, "C8-바로", "장비 해제 바로 줄");
                    if (f.UnequipBlock == UnequipBlockKind.NoRoom) return Block("장비 해제할 빈 가방 칸이 없음", StepWhy.RuleGap);
                    if (f.UnequipBlock == UnequipBlockKind.Rejected) return Block(string.IsNullOrEmpty(f.UnequipBlockWhy) ? "장비 해제할 빈 칸은 있으나 게임 규칙상 거절됨" : $"장비 해제 거절: {f.UnequipBlockWhy}", StepWhy.RuleGap);
                    if (f.UnequipBlock == UnequipBlockKind.Unreadable) return Block("가방·장비 슬롯을 읽지 못해 해제할 수 없음", StepWhy.RuleGap);
                    string unequipWhy = LeftOutReason(rows, now, CraftRole.Direct);
                    return Block(string.IsNullOrEmpty(unequipWhy) ? "장비 해제 바로 줄 없음" : $"장비 해제 바로 줄 없음 — {unequipWhy}", StepWhy.RuleGap);
                }
                if (f.GearSetAsked)
                {
                    pick.Index = -1; pick.Rule = "C8-세팅확인"; pick.Why = "세팅 전환이 확인되기를 기다림" + note;
                    Count(pick.Rule);
                    return pick;
                }
                if (i >= 0) return Step(i, "C8-바로", "착용·들기 바로 줄");
                string directWhy = LeftOutReason(rows, now, CraftRole.Direct);
                return Block(string.IsNullOrEmpty(directWhy) ? "착용·들기 바로 줄 없음" : $"착용·들기 바로 줄 없음 — {directWhy}", StepWhy.RuleGap);
            }
            case GoalKind.Sleep: case GoalKind.Use: case GoalKind.Look: case GoalKind.SortChest:
            {
                if (f.DirectRunning)
                {
                    if (cont >= 0 && !rows[cont].InHotZone) return Take(cont, "C-하던일계속", $"하던 일({f.RunningKey})을 이어 감", CatStep, CraftRole.Direct);
                    if (cont >= 0 && rows[cont].InHotZone) return DangerWait(DangerWhy(rows[cont].HotZoneWhy), rows[cont].HotZoneSpotId);
                    pick.Index = -1; pick.Rule = "C-직접실행대기"; pick.Why = "진행 중인 직접 회차를 계속 기다림" + note;
                    Count(pick.Rule);
                    return pick;
                }
                if (f.DirectEnded)
                {
                    pick.Index = -1; pick.Rule = "C-직접정산대기"; pick.Why = "종료한 직접 회차의 정산 대기" + note;
                    Count(pick.Rule);
                    return pick;
                }
                if (f.DirectStopPending)
                {
                    pick.Index = -1; pick.Rule = "C-직접중단대기"; pick.Why = "보류된 중단 요청 대기" + note;
                    Count(pick.Rule);
                    return pick;
                }
                int i = Find(CraftRole.Direct);
                if (i >= 0) return Step(i, DirectRule(f.Step), DirectRowWords(f.Step));
                if (f.OtherSkillRunning)
                {
                    pick.Index = -1; pick.Rule = "C-직접타기술대기"; pick.Why = "다른 기술이 실행 중이라 미시작 막힘 보류" + note;
                    Count(pick.Rule);
                    return pick;
                }
                string leftWhy = LeftOutReason(rows, now, CraftRole.Direct);
                string directWhy = !string.IsNullOrEmpty(f.DirectSupplyWhy) ? f.DirectSupplyWhy
                    : !string.IsNullOrEmpty(leftWhy) ? leftWhy
                    : DirectNoRowWords(f.Step);
                return Block(directWhy, StepWhy.None);
            }
            // 요리 스크립트 (2026-11-14, 2026-11-14-요리기다림판단.md 방안 2 · 실기 L8 t=3854~3878: a cook take with no where left the
            // decision model walking the life list, 60 calls in 24 s). The smelt take's shape (2-2). The rows are one per known pot in
            // view, nearest first (AICook.ScriptRows binds a step with no where to each pot by its state), so the first usable row of
            // a role is the nearest pot in that state.
            //   take     the output → take it; else cooking → wait beside the pot
            //   wait     cooking → wait beside the pot
            //   put / fill / clear  the exact row
            //   no mode  output → take, an empty pot and a pair → put, cooking → wait, a pot in the bag → place it
            //   then     a known pot remembered out of view → walk to it; else blocked with the pots' and the bag's words
            case GoalKind.Cook:
            {
                string mode = f.Mode ?? "";
                bool put = mode == "put" || mode == "fill" || mode == "clear";
                int t = Find(CraftRole.CookTake), w = Find(CraftRole.CookWait), i = Find(CraftRole.CookPut);
                if ((mode == "take" || mode == "") && t >= 0) return Step(t, "C9-요리꺼내기", "솥 출력이 있어 꺼냄");
                if ((put || mode == "") && i >= 0) return Step(i, "C9-요리넣기", mode == "" ? "빈 솥과 재료 짝이 있어 넣음" : "넣기 후보");
                if (!put && w >= 0) return Step(w, CookWaitRule, f.SmeltLeft >= 0f ? $"요리 중(이번 접시 약 {f.SmeltLeft:F0}초 남음) — 솥 곁에서 기다림" : "요리 중 — 솥 곁에서 기다림");
                if (mode == "" && !f.CookNamedWhere) { i = BestPlace(rows, Usable, CraftRole.PlaceStation); if (i >= 0) return Step(i, "C9-솥놓기", "기지에 아는 솥이 없어 가방의 솥을 놓기 후보 1위 칸에 놓음"); }
                if (mode == "" && !f.CookNamedWhere) { i = Find(CraftRole.PlanSlotWalk); if (i >= 0) return Step(i, "C9-계획자리로", "기지에 아는 솥이 없어 가방의 솥을 기지 설계의 자리에 놓으러 감(도착 뒤 놓기)"); }
                i = Find(CraftRole.CookWalk);
                if (i >= 0) return Step(i, "C9-솥으로", "아는 솥이 화면 밖이라 그쪽으로 감(도착 뒤 다시 고름)");
                if (mode == "" && !f.CookNamedWhere) { var ns = PlanNoSlot(); if (ns != null) return ns; }
                string cookNote = string.IsNullOrEmpty(f.CookNote) ? "" : " — " + f.CookNote;
                string stallKey = "", briefWhy = "", failWhy = "";
                bool failWalk = false, failAccess = false, stallAccess = false;
                foreach (var r in rows)
                {
                    bool mine = r.Role == CraftRole.CookTake && (mode == "take" || mode == "")
                        || r.Role == CraftRole.CookWait && !put
                        || r.Role == CraftRole.CookPut && (put || mode == "")
                        || r.Role == CraftRole.CookWalk;
                    if (!mine || !TryGetDefer(r.ExKey, now, out var ex)) continue;
                    if (ex.Kind == DeferKind.Stall)
                    {
                        if (stallKey == "" || r.Role == CraftRole.CookWait)
                        {
                            stallKey = r.Role;
                            stallAccess = r.NamedFacility && r.Role == CraftRole.CookWalk;
                        }
                    }
                    else if (ex.IsFailure)
                    {
                        if (failWhy == "" && !(running && r.Key == f.RunningKey)) { failWhy = ex.Reason; failWalk = r.Role == CraftRole.CookWalk; failAccess = AccessRow(r); }
                    }
                    else if (briefWhy == "" && !(running && r.Key == f.RunningKey)) briefWhy = $"{r.Key}({ex.Why}, {ex.Until - now:F0}초)";
                }
                if (stallKey == CraftRole.CookWait) return Block($"요리 정체: 솥이 요리 중으로 보이나 {P.CookClockSeconds:F0}초 동안 출력도 남은 시간도 그대로" + cookNote, StepWhy.Stalled);
                if (stallKey != "")
                {
                    string stallAct = stallKey == CraftRole.CookWalk ? "솥으로 걷기가" : stallKey == CraftRole.CookTake ? "꺼내기가" : "넣기가";
                    return Block($"{stallAct} {P.CookClockSeconds:F0}초 동안 진척 없음(확인된 수가 늘지 않음)" + cookNote, StepWhy.Stalled, moveBlocked: stallKey == CraftRole.CookWalk, access: stallAccess);
                }
                if (failWhy != "") return Block($"요리 실행 실패 — {failWhy}" + cookNote, StepWhy.NothingToDo, moveBlocked: failWalk, access: failAccess);
                if (briefWhy != "")
                {
                    pick.Rule = "C9-잠시뺀줄기다림"; pick.Why = $"고를 줄을 잠시 뺌 — {briefWhy}; 풀리면 다시 고름" + note; Count(pick.Rule);
                    return pick;
                }
                if (!put && f.CookPuttingWait)
                {
                    pick.Rule = CookPuttingWaitRule; pick.Why = "다른 멤버가 같은 솥에 재료를 넣는 중 — 전송 끝나면 다시 봄" + note; Count(pick.Rule);
                    return pick;
                }
                // fix-1 (base14f 실기 cw-a t=3128.7 · 3149.7, L8 t=3597.7 · 4052.4 · 4491.9): the pot facts are read at the pick, the rows
                // a moment before it (the build). A dish cooking (SmeltLeft) with no wait row in this build is that gap — not 'nothing
                // to wait for' nor '요리가 끝남' (M1's done) → no pick, looked at again (the next build has the pot's wait row);
                // CookLookAgainMax builds in a row → blocked saying so
                if (!put && f.SmeltLeft >= 0f)
                {
                    if (CookLookAgain < P.CookLookAgainMax)
                    {
                        CookLookAgain++;
                        pick.Rule = CookLookAgainRule; pick.Why = $"요리 중(이번 접시 약 {f.SmeltLeft:F0}초 남음)인데 이번 선택지에 솥 곁 기다림 줄이 없음 — 다시 봄({CookLookAgain}/{P.CookLookAgainMax})" + note; Count(pick.Rule);
                        return pick;
                    }
                    return Block($"요리 중(이번 접시 약 {f.SmeltLeft:F0}초 남음)인데 솥 곁 기다림 줄을 {P.CookLookAgainMax}번 다시 봐도 만들지 못함" + cookNote, StepWhy.Stalled);
                }
                // 검수 M1: a step with no count ends as a smelt take with no count — nothing more to do and some of it done → done
                if (f.Countless)
                {
                    if (mode == "take" && f.Done > 0) return Complete($"꺼내기: 꺼낼 요리·요리 중인 것이 더 없음(이번 단계 가방 확보 {f.Done}접시)" + cookNote);
                    if (put && f.Done > 0) return Complete($"넣기: 더 넣을 수 있는 솥·재료가 없음(이번 단계 확인된 {f.Done}짝)" + cookNote);
                    if (mode == "wait" && ByRule.ContainsKey(CookWaitRule)) return Complete("기다림 끝: 요리 중인 내 요리 없음(요리가 끝남)" + cookNote);
                }
                // what I put is no longer in its pot and nothing else is left to do here → blocked with who took it: into a shared chest (or
                // nobody known) → where to look (take where=base); into another member's bag → only who
                if ((mode == "take" || mode == "") && !string.IsNullOrEmpty(f.CookMineGone)) { var gone = Block(f.CookMineGone, StepWhy.NothingToDo); if (gone.Blocked) gone.Rule = f.CookGoneToBag ? CookTakenRule : CookChestRule; return gone; }
                // 검수 L1: what this step already took is said (base14 L3b: '꺼낼 상자 없음' read as nothing taken)
                string got = f.Done > 0 ? $" — 이번 단계에 {f.Done}{(f.TakeCount > 0 ? "/" + f.TakeCount : "")}접시는 꺼내 가방에 있음" : f.Countless ? " — 이번 단계 가방 확보 0접시(빈손 꺼내기)" : "";
                if (mode == "take") return Block("꺼낼 요리도 기다릴 요리도 없음" + got + cookNote, StepWhy.NothingToDo, moveBlocked: f.CookNoWay, access: f.CookNoWay);
                if (mode == "wait") return Block("기다릴 요리 없음(요리 중인 내 요리 없음)" + cookNote, StepWhy.NothingToDo, moveBlocked: f.CookNoWay);
                if (mode == "") return Block("솥에 할 일 없음(꺼낼 것·넣을 짝·요리 중인 것·놓을 솥 없음)" + cookNote, StepWhy.NothingToDo, moveBlocked: f.CookNoWay);
                if (!string.IsNullOrEmpty(f.CookShortWhy))
                    return Block(f.CookShortWhy + (f.Done > 0 ? $" — 이번 단계에 {f.Done}짝은 넣음" : "") + cookNote, StepWhy.MaterialShort, moveBlocked: false);
                return Block("넣기 후보 없음(빈 솥 또는 같은 재료 요리 중 솥·맞는 재료 짝·출력 종류를 지금 관측에서 충족하지 못함)" + (f.Done > 0 ? $" — 이번 단계에 {f.Done}짝은 넣음" : "") + cookNote, StepWhy.NothingToDo, moveBlocked: f.CookNoWay, access: f.CookNoWay);
            }
        }
        return Block("이 단계 종류는 ① 규칙 밖", StepWhy.RuleGap);
    }

    // smelttake: a smelt wait row under the running skill's key (the wait an earlier rev picked, still running)
    static bool RunningWait(IList<CraftRow> rows, string runningKey)
    {
        foreach (var r in rows) if (r.Role == CraftRole.SmeltWait && r.Key == runningKey) return true;
        return false;
    }
    string LeftOutReason(IList<CraftRow> rows, float now, params string[] roles)
        => LeftOutReason(rows, now, out _, roles);

    string LeftOutReason(IList<CraftRow> rows, float now, out bool access, params string[] roles)
    {
        access = false;
        if (roles == null || roles.Length == 0) return "";
        if (rows != null)
            foreach (var r in rows)
                if (Array.IndexOf(roles, r.Role) >= 0 && TryGetDefer(r.ExKey, now, out var ex))
                {
                    string text = ex.Reason.Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        access = ex.Kind == DeferKind.Stall ? r.NamedFacility && FacilityWalk(r.Role) : AccessRow(r);
                        return text;
                    }
                }
        if (_lastFailWhy != "" && Array.IndexOf(roles, _lastFailRole) >= 0)
        {
            access = _accessKey != "";
            return _lastFailWhy;
        }
        return "";
    }

    // smelttake (L8 t=4119.5, O 판 A t=7353.9): the station walk left out now (its failure, e.g. no way) — where it goes in game
    // words (its stand's cell, no inner key) and why; "" none
    string LeftOutWalk(IList<CraftRow> rows, float now, out bool access)
    {
        access = false;
        foreach (var r in rows)
            if ((r.Role == CraftRole.StationWalk || r.Role == CraftRole.CheckWalk) && TryGetDefer(r.ExKey, now, out var ex))
            {
                access = ex.Kind == DeferKind.Stall ? r.NamedFacility : AccessRow(r);
                return $"{WayNotes.PlaceSay(r.Key, "시설 곁 자리")}로 가기를 잠시 뺌({ex.Why} — {ex.Until - now:F0}초 뒤 다시 고름)";
            }
        return "";
    }

    bool HasLeftOutWalk(IList<CraftRow> rows, float now, params string[] walkRoles)
    {
        if (walkRoles == null || walkRoles.Length == 0) return false;
        if (rows != null)
            foreach (var r in rows)
                if (Array.IndexOf(walkRoles, r.Role) >= 0 && Excluded(r.ExKey, now))
                    return true;
        return _lastFailWhy != "" && Array.IndexOf(walkRoles, _lastFailRole) >= 0;
    }

    static List<string> CollectRelatedItems(CraftFacts f)
    {
        var raw = new List<string>();
        if (f != null)
        {
            if (f.ShortItems != null) raw.AddRange(f.ShortItems);
            if (!string.IsNullOrEmpty(f.ShortItem)) raw.Add(f.ShortItem);
            if (!string.IsNullOrEmpty(f.StationId)) raw.Add(f.StationId);
            else if (f.Step == GoalKind.Cook) raw.Add("CookingPot");
        }
        return AIStepResult.CleanRelatedItems(raw);
    }

    // the best-scored usable row of a role (place tiles: score order, design 2-3); ties: the first
    static int BestPlace(IList<CraftRow> rows, Func<CraftRow, bool> usable, string role)
    {
        int best = -1;
        for (int i = 0; i < rows.Count; i++) if (rows[i].Role == role && usable(rows[i]) && (best < 0 || rows[i].Score > rows[best].Score)) best = i;
        return best;
    }
}

// The goal kinds the ① rules run.
public sealed class CraftStepRules
{
    public static readonly CraftStepRules It = new CraftStepRules();
    CraftStepRules() { }
    public bool Owns(GoalKind kind) => kind == GoalKind.Craft || kind == GoalKind.Smelt || kind == GoalKind.Place || kind == GoalKind.Pickup || kind == GoalKind.ClearFloor || kind == GoalKind.Store || kind == GoalKind.Take
        || kind == GoalKind.Give || kind == GoalKind.Drop || kind == GoalKind.Equip || kind == GoalKind.Hold || kind == GoalKind.Unequip || kind == GoalKind.Cook
        || kind == GoalKind.Sleep || kind == GoalKind.Use || kind == GoalKind.Look || kind == GoalKind.SortChest;
}

// 반영 확인 N9: what the ① rules started, kept for the step's distance (the build offers a running skill only as 'continue', whose
// tile is none). Unity-free so the record is a value (core-tests CRF2); AIBrain.CraftScript only fills it from the row it applied.
public struct StepPickMemo
{
    public string Key; public int X, Y; public bool HasTile, Walk;
    public static StepPickMemo Of(string kind, string key, int x, int y, bool hasEntity, bool errand, int errandX, int errandY)
    {
        if (kind == "continue") return default;
        var m = new StepPickMemo { Key = key ?? "", X = x, Y = y, Walk = kind == "dig" };
        m.HasTile = kind == "dig" || kind == "place" || kind == "placetiles" || kind == "smelt" || kind == "smeltwait" || kind == "craft" || kind == "root" || kind == "clear_floor" || hasEntity;
        if (errand) { m.X = errandX; m.Y = errandY; m.HasTile = true; m.Walk = true; }
        return m;
    }
    // a 'continue' keeps the memo (the same skill goes on); any other row replaces it
    public static StepPickMemo After(StepPickMemo prev, string kind, StepPickMemo next) => kind == "continue" ? prev : next;
    // the running skill's target: true when the memo is its own (then the distance from px, py)
    public bool Target(string runningKey, float px, float py, out float dist)
    {
        dist = -1f;
        if (!HasTile || string.IsNullOrEmpty(runningKey) || runningKey != Key) return false;
        dist = (float)System.Math.Sqrt((px - X) * (double)(px - X) + (py - Y) * (double)(py - Y));
        return true;
    }
}

// 사용자 플레이 3 B①·I: where a craft step's real recipe is read (AICraft.StepRecipe does the reading). The step's where: "hand",
// or that station when it is in view (out of view: null — estimated). No where (2부 t=571.2 craft CopperMiningPick, t=220.9 craft
// Torch): the hand when it makes the item, else the nearest station in view that makes it with its button (an auto process
// station never), as the brain's preparation reads it. null: nothing in view to read.
public static class CraftStepRecipe
{
    public const string Hand = "hand";
    public static string At(string where, bool handMakes, IList<(string key, bool makes, bool manual, float dist)> inView)
    {
        if (where == Hand) return Hand;
        if (!string.IsNullOrEmpty(where))
        {
            if (inView != null) foreach (var s in inView) if (s.key == where) return s.key;
            return null;
        }
        if (handMakes) return Hand;
        string best = null; float bd = float.MaxValue;
        if (inView != null) foreach (var s in inView) if (s.makes && s.manual && s.dist < bd) { best = s.key; bd = s.dist; }
        return best;
    }
}

// 사용자 플레이 3 F (2부 882.6 ChatGPT craft WaterCan: every workbench refused it with "대체 재료 또는 출력 규칙 미확인"): a recipe the
// executor cannot make anywhere — AICraft.ReadRecipe refuses it for the item itself, whatever the station. The plan check names it
// (the step is cut, last_answer_rejected), so the upper LLM fixes the plan in its next answer instead of the step ending blocked.
// 물뿌리개 제작 거절 (2026-11-15, Player.log 'craft WaterCan 1' refused 13 times "출력 수 규칙을 모름" with the copper bars and a
// workbench at hand): the output count rule reads initialAmount only for a stackable item (initialAmount x recipe amount per call).
// A non-stackable one comes out one per craft whatever its initialAmount — the game's InventoryUtility.Craft writes it to the cursor
// with amount = initialAmount, which for a water can / bucket is the water in it (made empty), not a count; ReadRecipe already
// counts it as 1 (baseOutput, ExpectedOutput) and AIInventory.Quantity counts it as 1. OutputUnknown is the one test both
// ReadRecipe and Why use.
public static class CraftSupport
{
    public const string Lead = "실행기가 만들 수 없는 레시피";
    public static bool OutputUnknown(bool stackable, int initialAmount) => stackable && initialAmount <= 0;
    public static string Why(bool anyMaterialWithTag, bool stackable, int initialAmount, int costCount)
    {
        if (anyMaterialWithTag) return Lead + ": 같은 종류 아무 재료나 쓰는(태그 재료) 레시피라 쓸 재료를 정하지 못함 — 다른 물건이나 다른 길로 계획을 고침";
        if (OutputUnknown(stackable, initialAmount)) return Lead + ": 출력 수 규칙을 모름 — 다른 물건이나 다른 길로 계획을 고침";
        if (costCount <= 0) return Lead + ": 소비 재료 정보 없음 — 다른 물건이나 다른 길로 계획을 고침";
        return null;
    }
}

// 사용자 플레이 3 E (2부 1042.6 ChatGPT hold CopperSword: the sword it had just made went into the empty hand slot; 2982.4 hold WoodBow:
// the fight had put the bow in hand): a hold / equip step already met is done, not blocked ("착용·들기 바로 줄 없음"). The words of
// the completion, or null. hold: the hand holds the item (a where "hotbar:N" also wants that slot); equip: a worn slot the step
// wants (the caller says which: AIInventory.WantsSlot) holds it.
// 검수 반영 1 (impl-4-review: 2부 2262.3 Claude 'equip CopperHelm' put on the new helm 90/90 over the worn one 12/90 — 'already met' would
// have kept the 13% one): a step naming a slot is met only when that slot's thing is what is worn / held (a bag slot never is); with
// no slot, only when the bag has none of the item, or none with more durability left than the worn / held one (AIGearWear's
// measure, as the give order). HandItem: a slot (index, gear slot name), its item and durability (max 0: none); Wanted — a gear slot
// the step wants.
public struct HandItem
{
    public int Slot; public string Name, Item; public int Amount, Max; public bool Wanted;
    public HandItem(int slot, string item, int amount, int max, string name = "", bool wanted = true) { Slot = slot; Item = item; Amount = amount; Max = max; Name = name; Wanted = wanted; }
}
public static class HandStepDone
{
    // a has more durability left than b (both of the same item; no durability: equal)
    static bool Better(HandItem a, HandItem b) => a.Max > 0 && b.Max > 0 ? (long)a.Amount * b.Max > (long)b.Amount * a.Max : false;
    static bool BagBetter(HandItem on, IEnumerable<HandItem> bag, string item)
    {
        if (bag != null) foreach (var x in bag) if (x.Item == item && x.Slot != on.Slot && Better(x, on)) return true;
        return false;
    }
    public static string Met(bool hold, string item, string where, int stepSlot, HandItem held, IEnumerable<HandItem> worn, IEnumerable<HandItem> bag)
    {
        if (string.IsNullOrEmpty(item)) return null;
        if (hold)
        {
            if (held.Item != item) return null;
            if (!string.IsNullOrEmpty(where) && where != "hand" && where != "null" && where != "hotbar:" + held.Slot) return null;
            if (stepSlot >= 0) return stepSlot == held.Slot ? $"이미 손에 듦: {item}(핫바 {held.Slot}, 지정한 칸)" : null;
            if (BagBetter(held, bag, item)) return null;
            return $"이미 손에 듦: {item}(핫바 {held.Slot})";
        }
        HandItem? best = null;
        if (worn != null)
            foreach (var w in worn)
            {
                if (!w.Wanted || w.Item != item) continue;
                if (stepSlot >= 0) { if (w.Slot == stepSlot) return $"이미 착용함: {item}({w.Name}, 지정한 칸)"; continue; }
                if (best == null || Better(w, best.Value)) best = w;
            }
        if (stepSlot >= 0 || best == null || BagBetter(best.Value, bag, item)) return null;
        return $"이미 착용함: {item}({best.Value.Name})";
    }
    public static string UnequipMet(bool gearReadable, string item, string where, int stepSlot, IEnumerable<HandItem> worn)
    {
        if (!gearReadable || worn == null) return null;
        bool hasItem = !string.IsNullOrEmpty(item);
        bool hasWhere = !string.IsNullOrEmpty(where) && where != "null";
        bool hasSlot = stepSlot >= 0;
        if (!hasItem && !hasWhere && !hasSlot) return null;
        foreach (var w in worn)
        {
            if (!w.Wanted) continue;
            if (hasSlot && w.Slot != stepSlot) continue;
            if (hasItem && w.Item != item) continue;
            return null;
        }
        if (hasItem && hasWhere && hasSlot) return $"이미 착용 해제함: {item}({where}, 슬롯 {stepSlot})";
        if (hasItem && hasWhere) return $"이미 착용 해제함: {item}({where})";
        if (hasItem && hasSlot) return $"이미 착용 해제함: {item}(슬롯 {stepSlot})";
        if (hasItem) return $"이미 착용 해제함: {item}";
        if (hasWhere && hasSlot) return $"이미 착용 해제함: {where}(슬롯 {stepSlot})";
        if (hasWhere) return $"이미 착용 해제함: {where}";
        return $"이미 착용 해제함: 슬롯 {stepSlot}";
    }
}

public enum UnequipBlockKind { None = 0, NoRoom = 1, Rejected = 2, Unreadable = 3 }

// 전투 사건 등록 (2026-11-14, 전투 impl-2a2 6절 · 설계 5.3): the ① rules' time away while the combat script holds a member's fight,
// by the combat script's events instead of CombatScriptAway's call on every held frame. Taken → that member is held and its rules
// are told Away (the clocks start over at the next look: CraftScriptState.Decide); Released → the hold ends and Away once more (the
// last held frame, where CombatScriptAway's last call left the flag — a look in between cannot keep the fight's time). A Released
// with no Taken is ignored; a second Taken of a held member changes nothing (the combat side sends one Released per Taken; if a
// stale Taken came twice, the one Released still ends the hold). The handlers only note state (they run inside the combat hook or
// its skill's Cleanup): no skill is started. Away is a flag, so while CombatScriptAway's craft part still ran as well on every
// held frame nothing changed; that call is removed whole since gatherreg 2026-11-14 (the events alone). Unity-free (core-tests CCH).
public sealed class CraftCombatHold
{
    readonly HashSet<string> _held = new HashSet<string>(StringComparer.Ordinal);
    readonly Action<string> _away;          // the member's CraftScriptState.Away() when the state exists
    public int Takes, Releases, Ignored;    // Taken received, Released that ended a hold, Released ignored (no hold)
    public CraftCombatHold(Action<string> away) { _away = away; }
    public static CraftCombatHold Listening(Action<string> away) { var h = new CraftCombatHold(away); h.Listen(); return h; }
    public bool Held(string member) => _held.Contains(member ?? "");
    // once however often it is called: -= then +=
    public void Listen()
    {
        AICombatEvents.Taken -= OnTaken; AICombatEvents.Taken += OnTaken;
        AICombatEvents.Released -= OnReleased; AICombatEvents.Released += OnReleased;
    }
    public void OnTaken(CombatTaken t)
    {
        Takes++;
        if (_held.Add(t.Member ?? "")) _away?.Invoke(t.Member ?? "");
    }
    public void OnReleased(CombatReleased r)
    {
        if (!_held.Remove(r.Member ?? "")) { Ignored++; return; }
        Releases++;
        _away?.Invoke(r.Member ?? "");
    }
}

// Per-call recipe requirement and counted stock for craft material shortage evaluation.
public readonly struct CraftMaterialRow
{
    public readonly string Item;
    public readonly int NeedPerCall;
    public readonly int Bag;
    public readonly int Chest;

    public CraftMaterialRow(string item, int needPerCall, int bag, int chest)
    {
        Item = item ?? "";
        NeedPerCall = needPerCall;
        Bag = bag;
        Chest = chest;
    }
}

// Evaluated craft material shortage state for one craft step look.
public sealed class CraftShortageResult
{
    public bool MaterialShort;
    public string ShortItem = "";
    public string ShortText = "";
    public List<string> ShortItems = new List<string>();
}

// Pure craft material shortage evaluation: decides feasibility on one call, expands reported counts to all remaining calls when blocked.
public static class AICraftShortage
{
    public static int RemainingCalls(int remaining, int baseOutput)
    {
        if (remaining <= 0) return 1;
        int per = Math.Max(1, baseOutput);
        return (int)Math.Min(int.MaxValue, ((long)remaining + per - 1) / per);
    }

    public static CraftShortageResult Evaluate(
        IList<CraftMaterialRow> rows,
        int remaining,
        int baseOutput,
        bool chestsCounted,
        string nearLabel,
        Func<string, string> baseNote = null)
    {
        var res = new CraftShortageResult();
        if (rows == null || rows.Count == 0) return res;
        bool shortOne = false;
        string firstOneShort = "";
        for (int i = 0; i < rows.Count; i++)
        {
            var x = rows[i];
            if (AIStockJudge.Short(x.NeedPerCall, x.Bag, x.Chest))
            {
                shortOne = true;
                if (firstOneShort == "") firstOneShort = x.Item;
            }
        }
        if (!shortOne) return res;
        int calls = RemainingCalls(remaining, baseOutput);
        var parts = new List<string>();
        string firstTotalShort = "";
        string label = nearLabel ?? "";
        for (int i = 0; i < rows.Count; i++)
        {
            var x = rows[i];
            long totalNeed = (long)calls * x.NeedPerCall;
            bool lacksOne = AIStockJudge.Short(x.NeedPerCall, x.Bag, x.Chest);
            bool lacksTotal = calls > 1 ? AIStockJudge.Short(totalNeed, x.Bag, x.Chest) : lacksOne;
            if (!lacksOne && !lacksTotal) continue;
            if (firstTotalShort == "") firstTotalShort = x.Item;
            res.ShortItems.Add(x.Item);
            string note = chestsCounted && baseNote != null ? (baseNote(x.Item) ?? "") : "";
            string scope = chestsCounted
                ? $"가방 {x.Bag}, {label} {x.Chest}{note}"
                : $"가방 {x.Bag}개; 목표가 만들 곳 where를 정하지 않아 상자는 셈에 넣지 않음";
            parts.Add($"{x.Item} {(long)x.Bag + x.Chest}/{totalNeed}({scope})");
        }
        res.MaterialShort = true;
        res.ShortItem = firstOneShort != "" ? firstOneShort : firstTotalShort;
        res.ShortText = string.Join(", ", parts);
        return res;
    }

    // Applies a non-count share constraint reason while preserving first-item repeat key and item list.
    public static void ApplyShareShort(CraftFacts f, string text, IList<string> items, bool clearChestUnknown)
    {
        if (f == null || string.IsNullOrEmpty(text)) return;
        f.MaterialShort = true;
        if (clearChestUnknown) f.ChestUnknown = false;
        f.ShortText = text;
        string first = AIPlanShare.FirstItem(text, items);
        if (f.ShortItem == "") f.ShortItem = first;
        if (!string.IsNullOrEmpty(first)) f.ShortItems.Add(first);
    }
}
