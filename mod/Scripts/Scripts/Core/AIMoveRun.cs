// AIMoveRun — the move / exploration area's own rules (이동·탐험 스크립트 설계 2026-11-13, 2장; 커밋 4: the exploration step).
// Unity-free (core-tests MV, MVH). The third area of the step scripts' frame (Core/AIStepScript.cs: gather, craft, move).
//
// While an exploration step runs, the brain hands its built choices here as rows
// (AIBrain.MoveScript.cs) and one row is picked by code instead of by the decision model. The first rule that holds wins
// (설계 2-4):
//   R1 · R3 · R4      the frame's interrupts (danger → retreat, low health → eat, hungry → eat)
//   M-최소유지          what was started is kept MinHoldSeconds
//   M-탐험계속          the exploration the script started runs and no exit question waits for an answer
//   M-갈래유지 · M-걸어서새곳   walk to new ground: the held head's way, or the lowest score (MoveScriptState.ExploreStep —
//                       the rules the gather script uses, under the move area's names)
//   M-포기한땅뿐         … but not through an exit that only leads back into the room stood in before, to ground given up
//   M-파서새곳 · M-파서나감     dig to new ground / out to known ground (no walk to new ground; or digging first after a wander,
//                       the third self-recovery step, the watch's "moves without getting anywhere")
//   M-먼새땅계속 · M-먼새땅으로   walk over remembered ground to a far edge of the seen map (Core/AIFarExplore.cs; MoveRunFacts.Far): the one
//                       that runs or was cut goes on before anything near; one the goal's direction asks for comes before the near
//                       ground (a digging exploration: after its digs); otherwise once nothing near is left to pick
//   M-먼새땅찾는중 · M-먼방향묻는중   stands while the far destination is looked for / its direction is asked
//   M-가본출구          a known exit, KnownExitTries times (while a far destination may still come: not)
//   folding (2-4-1)    nothing left: said upward as facts once per ReplanGapSeconds; meanwhile M-기다리며걸음 (a known exit inside
//                       seen ground; not in danger, not back into the room before), M-하던일유지, M-탐색멈춤 (a run that only
//                       stands is stopped — 2-3 0-1), M-기다림
// A halt of the running exploration (TravelSkill stops without ending: 설계 2-3; the place that halted it tells its kind) is handed
// here the moment it halts (Take: AIWayLayer, in charge or away) and leaves its memory at the next look, before the next exit is
// picked (EndNote) — late after time away, dropped when old and the body moved off (MoveRunParams.HeldEndMaxSeconds).
// The failures are the member's failure memory's (Core/AIWayMemory.cs; MoveFacts.Way — the same memory whatever the goal):
// a halt, a failed walk, no progress, ground given up, a blind dig's failure are noted there from the look that handles them
// (a dead end and a loop the way layer noted when it halted: their time starts again here). The rows the rules choose by code
// (an exit, a dig) are asked (WayOk: Skip leaves the row out, kept in the pick's MemSkips with the seconds left); the
// destination walk is a named place — never left out, its past failures said (NamedFacts, and one line upward). The leave-out
// table (StepScriptState) keeps what is no failure of a place: the wander watches, enemies near, the map's dead-end corridor,
// the pick not started, the other commits' failures, a destination walk's rest within the step, the fight spot's deferral.
// Self-recovery (2-0): progress is newly seen cells or MoveTiles moved; StallSeconds without it notes the exploration's
// place as no progress (StallExcludeSeconds) and steps on; from the third step (or the watch's travel-like repeat) digging is looked
// at first; GlobalStallSeconds without a new cell counts as the limit (upward). Stops of a run that only stands in a row with nothing
// said upward for StopChainSeconds are said upward too (실기 2 점검표 44: new cells kept coming, so no count ran out).
// 커밋 5 — goto · home · the grave (설계 2-5; Step = Goto / Home / Grave): after the interrupts
//   M-목적지도착동작      the step's grave in view is opened
//   M-무덤뒤정리         (사용자 결정 바꿈 2) the grave recovered: the bag sorted once, the hotbar put back (the wiring's BagTidySkill;
//                       the step's end waits for it: AIBrain.MoveScriptGraveTidyHolds)
//   M-가던길계속          the destination walk the script started (or one it found running) goes on
//   M-목적지로           the destination walk (a way breaking more than BreakMaxWalls walls: new ground
//                       toward the destination first)
//   M-목적지쪽탐험 · M-목적지쪽파기   no known way: the exploration rules with the destination in the walk-new score (2-1의 5),
//                       then digging (the map verdict's digs, built for these steps too: MoveStepRules.DestDigs)
//   said upward: "{가기|귀환|무덤}: … 아는 길 없음 …" when nothing is left
//   (사용자 결정 2026-11-15) the fence: exploration rows past the nearest + DriftTiles are not picked; the body past it is
//                       said upward once per crossing ("… 에서 멀어짐 — 가장 가까웠던 N칸에서 지금 M칸")
//   the places run away from in a fight (the failure memory's Fled records, Core/AIWayMemory.Fled.cs, filled from the combat
//                       script's Released; AIWayMemory.Crossing): an explore row whose
//                       way crosses one is left out until its gate opens (or its deferral ends); going back with health under
//                       the gate's top a healing food is eaten first, once (M-돌아가기전먹기); a second flight there is said upward;
//                       a deferral leaves out the exploration the rules committed to, not the destination walk
// Not here: follow, the fight's Taken.
using System;
using System.Collections.Generic;
using Unity.Mathematics;

// Why the running exploration stands (AITravel's TravelSkill.Halt — the places of 설계 2-3's table)
public enum MoveHalt
{
    None,
    Gone,            // 1  the chosen exit is no longer an exit of the room (TakeReserved)
    NavFail,         // 2  the walk failed (the navigator)
    DarkEdge,        // 4  at the end of the chosen unseen side nothing more comes into view
    SideNone,        // 5  the chosen unseen side is seen to its end and no passage goes on
    SideMany,        // 5  … and several passages go on
    ArrivedNothing,  // 6  arrived at the chosen exit and nothing goes on from it
    Lost,            // 7  the cell stood on is neither a seen corridor nor a room
    DarkWay,         // 8  the corridor ahead is not seen (the edge of the seen cells)
    Fork,            // 9  the corridor forks
    Loop,            // 10 the corridor comes round to where it was
    DeadEnd,         // 11 the corridor ends
    // 막힘 말 나누기 (사용자 결정 2026-11-15, gpt막힘조사 ③): 2 again, told apart — the analysis changed while crossing and the
    // chosen exit is not found in it again (AITravelRules.RelostReason); no wall or collision was read. The exit is left out
    // FailExcludeSeconds, as for Gone
    Relost,
}

// The move area's own numbers. The exploration's numbers proper are MoveScriptParams (shared with the gather script: a
// public field added there is one of GatherScriptParams too); what only this area reads is here.
public sealed class MoveRunParams : MoveScriptParams
{
    public float LostAgainSeconds = 30f;           // 2-3 7: a second 'cell not confirmed' halt within this is handled like a failed walk
    public int NavFailDig = 2;                     // 2-3 2: the same exit's walk failed this many times in a row: digging is looked at first
    // A halt held for the next look (MoveRunState.Take) older than HeldEndMaxSeconds from when it halted is dropped
    // (a SideNone not, while the body is near where it halted); digging first only within HeldEndDigTiles of it (= MoveTiles) or in
    // the same space; at most HeldEndMax held (the oldest dropped)
    public float HeldEndMaxSeconds = 300f, HeldEndDigTiles = 12f; public int HeldEndMax = 8;
    // 실기 2 점검표 44 (B3 ex2-a t=445.3~580.2: M-탐색멈춤 five times in room 240 and the corridor beside it, 134.9 s with no
    // request upward — a few new cells on every walk, so no count ran out; 검수 review-risk12 (2) (c): ~140 s from a look gap
    // of 6 s): stops of a run that only stands (M-탐색멈춤 '서서 기다리기만 하는 탐색을 멈춤', 2-3 0-1 — not the stops of an exit a
    // self-recovery step let go: those count as steps) each within StopChainLinkSeconds of the one before are one chain; a chain of at least two
    // stops with no request upward since its first one is said upward once StopChainSeconds have passed from its first stop
    // (still at most once per ReplanGapSeconds). Rooms are not read: 5 of the live run's 9 stops stood on a corridor (room 0).
    // A fight between the stops does not break the chain (검수 review-stopgap 1: B3 ex2-a had COMBAT MODE 476.9~489.6 and
    // 554.5~558.4 inside it — Away() every frame of a fight): only StopChainLinkSeconds, a request upward and a new goal (a new state) do
    public float StopChainLinkSeconds = 60f, StopChainSeconds = 60f;
    // ---- goto · home · the grave
    public float ArriveGainTiles = 2f;             // 2-0: progress of these steps — the planned way (else the straight line) to the destination shorter by more than this than at the last progress, fewer walls left on it, or a newly seen cell
    public int BreakMaxWalls = 4;                  // 2-5-1: a way that breaks more walls than this (= the map verdict's DigMaxWalls): a walk to new ground toward the destination first
    public float DestTiles = 1f;                   // 2-1의 5: the walk-new score adds the straight line from an exit's new ground to the destination, times this
    // Grave recovery is followed by one bag sort; the step's end waits at most this long.
    public float GraveTidyHoldSeconds = 20f;
    // 재검수 3 고치면 좋음: the way planned with someone else's walls closed is taken only within AIDetonateRules.AvoidWayOk of the
    // plain way (the way round explosive walls' limit: + AvoidExtraTiles); longer — as if there were none (the break-through test)
    // Destination fence: prefers exploration rows within nearest + DriftTiles (or closer than the body now) and lets go
    // of ordinary explorations drifting past it; when no in-fence candidate exists, falls back to detour exits outside the
    // fence. Reports upward once per body crossing beyond nearest + DriftTiles until back within -ArriveGainTiles. <= 0: off.
    public float DriftTiles = 16f;
    // 사용자 결정 2026-11-15 "파고 들어가게 고치자" (gpt막힘조사 findings.md: the map verdict's digs reach only seen ground within 4
    // walls and 30 steps, the unlimited way out opened only with the no-progress watch — "그런 걸 뚫고 가는 게임이야 이건"): with no
    // new ground on foot and no verdict dig, an exploration (or a dest step's 'no known way' exploration) is offered digs into
    // ground not seen yet — the watch's way out (AIBrain.DigOutSteps, a remembered exploration end by a planned way through
    // walls) opened for it, at most DigBlindMaxWalls walls and DigBlindMaxWalkTiles walked tiles on the way (not the verdict's 30).
    // <= 0: 미탐 파기 비활성
    public const int DefaultDigBlindMaxWalls = 16;
    public const int DefaultDigBlindMaxFills = 16;
    public const int DefaultDigBlindMaxWalkTiles = 80;
    public int DigBlindMaxWalls = DefaultDigBlindMaxWalls;
    public int DigBlindMaxFills = DefaultDigBlindMaxFills;
    public int DigBlindMaxWalkTiles = DefaultDigBlindMaxWalkTiles;
    public bool DigBlindUnlimitedWalls;
    public float DigPendingWaitSeconds = 2f;
    public float BlindPendingMaxWaitSeconds = 15f;
    public float BlindSwitchMarginSeconds = 1.5f;
    public float FollowFailSeconds = 15f;
    public float FollowMoveReleaseTiles = 3f;
    public int FollowVisibleMaxFails = 2;
    public float PeerGraveWaitMaxSeconds = 18f;
    public float PeerGraveWaitCooldownSeconds = 60f;
    public float PeerGraveWaitMaxDist = 18f;
    public float MoveGraveMaxDist = 8f;
    public float GraveHazardCancelCooldownSeconds = 30f;
    public float FarSearchWaitSeconds = 10f;   // the search for a far destination is stood for this long before a known exit is walked to
    public float FarNearWaitSeconds = 15f;     // the near ground still looked at, or left out for a while, is waited for this long before a far walk
    public float FarGainTiles = 2f;            // progress of a far walk: its steps left fewer by more than this than ever before on it
    public MoveRunParams Clone() => (MoveRunParams)MemberwiseClone();
    public static readonly MoveRunParams Default = new MoveRunParams();
    public static MoveRunParams For(string memberId) => CombatRetreatStepHook.Apply(memberId, Default);
}

public sealed class MoveRunFacts : MoveFacts
{
    public GoalKind Step = GoalKind.Explore;
    public int Room;                   // the id of the room the body stands in (AITravel.AreaId; 0: a corridor, or not known)
    public bool Standing;              // the travel that runs stands (halted, or waiting for its exit answer): no "continue" is offered
    public bool DestJudged;            // the destination lies in the decision window and the build offers no walk there (its 'no known way' judged)
    // A goto / home / grave step (the wiring fills these for those steps only)
    public bool HasDest; public float DestX, DestY;   // the destination (goto: the place's centre, home: the base, the grave: its tile)
    public int2? DestinationTile => HasDest ? new int2((int)Math.Round(DestX), (int)Math.Round(DestY)) : (int2?)null;
    public string DestLabel = "", DestWhy = "";        // its name, and why the build offers no walk there ("" not known)
    public bool TidyOwed;              // the grave was recovered and the one bag sort waits
    // 검수 1 K1: a destination walk that runs (its rows are not in the build then) — the tiles left on the plan it follows
    // (from the plan tile nearest the body), the walls left on it, the walls it broke so far (TunnelSkill); -1 none / not known
    public int WalkLeft = -1, WalkWallsLeft = -1, WallsMined = -1;
    // 못 본 곳 파기: the build's search for the digs into ground not seen yet still runs (its rows come at a later build — nothing
    // is said upward meanwhile); why the build has none ("" none asked / some offered)
    public bool BlindPending; public string BlindNote = "";
    public float BlindRoundFor = -1f;           // 호스트문채집 검수 2 N2: the build is in a round of the blind ends with none offered yet (the ends in the fence not all seen): for how long (s); -1: no round open
    public bool DigMode;
    public int GoalRev;
    public bool FollowFledIgnore;
    public bool FollowBossSafety => !WorkApproach && Step == GoalKind.Follow && HostHuntBoss
        && (!HostHuntAssistAllowed || (HostHuntMobile && HostHuntWaiting));
    public bool ExemptNearDest => !WorkApproach && Step == GoalKind.Follow && HostKnown && !FollowFledIgnore;
    public bool AvoidFled => AIWayMemory.AvoidFledForGoal(Step, WorkApproach, FollowFledIgnore);
    internal MoveRunFacts PreviewCopy() => (MoveRunFacts)MemberwiseClone();
    public bool NeedsBoatDisembark, BoatTransitionActive;
    public bool HostKnown, HostVisible, HostAlive = true, HostNear, HostIsAi, RunningHostWatch;
    public string HostKey = "", HostLabel = "";
    public float HostX, HostY;
    public bool FollowTargetOneHitEnemy;
    public bool FollowOneHit(IList<MoveRow> rows)
    {
        if (FollowTargetOneHitEnemy) return true;
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is MoveRunRow r && r.FollowHost && (string.IsNullOrEmpty(HostKey) || r.Key == HostKey) && r.OneHitEnemy)
                return true;
        return false;
    }
    public bool AllowsWarp(IList<MoveRow> rows)
        => ActiveMoveTacticBlock != MoveTacticBlock.FledWait && !FollowBossSafety
            && (WorkApproach || Step != GoalKind.Follow || !FollowTargetRangedHazard && !FollowOneHit(rows));

    public bool FollowTargetRangedHazard;
    public string FollowTargetRangedWhy = "";
    public float HostStillSeconds;
    public float HostStillSince = -1f;
    public float NotifiedHostStillSince = -1f;
    public bool HostHuntBoss;
    public bool HostHuntMobile;
    public bool HostHuntWaiting;
    public bool HostHuntAssistAllowed;
    public bool HostHuntSafeStand;
    public string HostHuntStandKey = "";
    public bool WorkApproach;
    public bool DestWalkOnly;
    public bool PeerGraveBusy;
    public string PeerGraveLabel = "";
    public bool SelfOpeningOwnGrave;
    public FarMoveFacts Far;           // the far exploration (an exploration step only; null: none)
    public DestGlobalFacts DestFar;    // the global walk-only destination search snapshot (null: inactive)
    public FightSpotParams FightSpotParams;
    public int MoveTacticFledSpotId = -1;
    public MoveTacticBlock ActiveMoveTacticBlock;
    public float MoveTacticBlockStartedAt = -1f;
    public bool MoveTacticFuseReplan;
    public bool MoveTacticInFlight;
    public string MoveTacticBouncedKey = "";
    public bool RunningRouteHasDamageFloor;
}

// 검수 4 K1: a row of the move rules' own. Explosive: a dig (not the map verdict's) whose planned way breaks an explosive wall —
// the build's hazard fact on it (AIWallRisk.Note; no way round was offered). Never picked: the rules do not read the text
// the decision model read (the gather script's GatherRow.Explosive, without its lighting)
public sealed class MoveRunRow : MoveRow
{
    public bool Explosive;
    // A goto / home / grave step's rows (the wiring fills them; -1 / null: not known)
    public bool Dest;                  // a walk to the destination: a goal dig (progress, not the map verdict's, not a way out)
    public int DestSteps = -1, DestWalls = -1;
    public WayValue? Way;
    public int OthersWalls; public string OthersAt = "";
    public bool OthersRound;
    public string ViaDoor = "";                  // 호스트 문 (사용자 결정 2026-11-15): the first door someone else placed the way opens, passes and closes "(x,y)" ("" none)
    public bool FollowHost;
    public bool WayLost;
    public bool PathBlocker;
    public bool HostWatchWait;
    public bool OwnGrave;
    public bool BossStand;
    public bool FledDetour;
    public bool DestFar;
    public bool DestFarFrontier;
    public int DestFarGoalX, DestFarGoalY;
    public int DestDamageFloorTiles;
}

// One held halt as a look dealt with it — its kind, whose run, dealt with after time away (Late), digging first set
// or not for being far, the way back out kept (the failure memory's record is per way out), dropped for its age; the exit left
// out and how long, the head given up and how long (0 for either: past FloorSeconds until its ground changes). The wiring logs the dropped ones; the report's
// later rework reads these
public sealed class EndDone
{
    public MoveHalt Kind; public bool Mine, Late, DigFirst, DigFirstSkippedFar, WayBackOut, Dropped;
    public string HaltId = "", ExitOut = ""; public float Age, ExitOutSeconds, HeadSeconds; public (float x, float y)? HeadGivenUp;
}

public enum DestStateKind
{
    None = 0,
    Known = 1,
    Held = 2,
    Resting = 3,
    NoWay = 4,
    Unknown = 5,
}

public readonly struct DestFence
{
    public readonly bool Active;
    public readonly float Nearest;
    public readonly float Now;
    public readonly float Limit;
    public readonly int FencedExits;

    public DestFence(bool active, float nearest, float now, float limit, int fencedExits)
    {
        Active = active;
        Nearest = nearest;
        Now = now;
        Limit = limit;
        FencedExits = fencedExits < 0 ? 0 : fencedExits;
    }
}

public sealed class DestState
{
    public DestStateKind Kind;
    public WayValue? Way;
    public int MaxWalls;
    public string RestKey = "";
    public float RestUntil;
    public int Explores;
    public int Digs;
    public float DistNow;
    public string Why = "";
    public int GivenUpExits;
    public bool NewExitsAllFenced;
    public DestFence Fence;
}

public static class DestStateWords
{
    public static string HeldWay(DestState st)
    {
        if (st == null || !st.Way.HasValue) return "";
        var w = st.Way.Value;
        if (w.IsPartial) return WayWords.Describe(w);
        return $"아는 길 {w.KnownTiles}칸·부술 벽 {w.KnownWalls.Total}개";
    }

    public static string ReplanHead(string sw, string where, DestState st, string far, string restPlace = "", string restDetail = "")
    {
        if (st == null) return $"{sw}: {where}까지 아는 길 없음.{far}";
        switch (st.Kind)
        {
            case DestStateKind.Held:
                return $"{sw}: {where}까지 {HeldWay(st)} 길이 있으나 부술 벽이 한도 {st.MaxWalls}개를 넘어 미룸 — 먼저 보려던 목적지 쪽 새 곳 출구도 고를 수 없음. 목적지 쪽 탐험 {st.Explores}번, 파기 {st.Digs}번 해 봄.{far}";
            case DestStateKind.Unknown:
                return $"{sw}: {where}는 판단 창(반경 {AIWindowLeg.Radius}칸) 밖이라 지금 길을 알 수 없음{(st.Why != "" ? "(" + st.Why + ")" : "")}. 목적지 쪽 탐험 {st.Explores}번, 파기 {st.Digs}번 해 봄.{far}";
            case DestStateKind.Resting:
                return $"{sw}: {where}로 가는 길({restPlace})이 실패해 잠시 쉬는 중({restDetail}) — 다른 목적지·새 탐색 후보가 없어 쉼이 끝날 때까지 대기.{far}";
            default:
                return $"{sw}: {where}까지 아는 길 없음{(st.Why != "" ? "(" + st.Why + ")" : "")}. 목적지 쪽 탐험 {st.Explores}번, 파기 {st.Digs}번 해 봄.{far}";
        }
    }

    public static string WaitTail(DestState st, int resting)
    {
        if (resting != 0 || st == null) return "";
        switch (st.Kind)
        {
            case DestStateKind.Held: return $" 목적지까지 {HeldWay(st)} 길은 미뤘고";
            case DestStateKind.Unknown: return $" 목적지는 판단 창(반경 {AIWindowLeg.Radius}칸) 밖이라 지금 길을 알 수 없고";
            default: return " 목적지까지 아는 길이 없고";
        }
    }
}

public sealed class MoveRunPick : MovePick
{
    public bool Nothing;               // nothing the rules can do by themselves (said upward)
    public string Halt = "";           // the halt of the rules' own run whose memory this look left ("" none)
    public readonly List<EndDone> EndsDone = new List<EndDone>();   // the held halts this look dealt with (dropped ones too)
    public bool Tidy;                  // start the bag sort after the grave (the wiring's BagTidySkill; Index -1)
    public string DestRest = "";       // the known way to the destination left out for a while (its key, why, seconds left; "" none)
    public DestState DestState;
    public bool DestRowExcluded;
    public bool WallCapStalled;
    public bool OscillationOrHeadLostImminent;
    public bool StartMoveHoe;
    public int2? MoveHoeDest;
    public bool MoveTacticReplan;
    public bool MoveTacticFuseReplan;
    public bool DetourDrySucceeded;
    public bool DetourDryDirectStarted;
    public string DetourDryFailedWhy = "";
    public bool DestRestWait => DestState != null && DestState.Kind == DestStateKind.Resting;
    public string DestRestKey => DestState != null ? DestState.RestKey : "";
    public float DestRestUntil => DestState != null ? DestState.RestUntil : 0f;
    public string OthersAt = "";       // a way left out because it breaks a wall someone else made — the first such wall "(x,y)" ("" none)
    // the named destination's past failures (the walk is not left out for them)
    public readonly List<WayFact> NamedFacts = new List<WayFact>();
    public string FollowReportKey = "";
    public bool FollowDangerWait;
    public bool PeerGraveWait;
    public bool HostAfkNotify;
    public float HostAfkStillSince = -1f;
    public DestApproachCause WorkCause;
    public (int id, int x, int y) WorkWay;
    public bool NoPathJudged;
    public bool BlindPendingTimedOut;
    public bool FarWanted;             // a far destination is wanted: the wiring searches, asks and picks
    public bool FarWaiting;            // … and the body stands for it
    public bool DestFarWaiting;        // stands briefly while the global walk-only destination search finishes
    public string FarOff = "";         // why the held far destination is let go ("" it is not)
    public bool FarShut;               // the far destination picked is left out for a danger on the way there: another is picked
    public bool FarZero, FarZoneShut;  // nothing far either: none reached / only the danger zones in the way
    public List<(int x, int y)> FarExits;   // a far walk was picked: the new exits known now, those left out too
    public int SaySpotId = -1;         // fled spot id announced by Way.TakeSay in this decision (-1 none)
}

// 사용자 결정 2026-11-14 (바꿈 2): the one bag sort after a grave's recovery and putting back what it took out of the hotbar.
// The sort is the game's (AIInventoryBulk sort_bag: the same items merged first, then by kind; the hotbar 0~9 is skipped in the
// order, but merging may move a hotbar stack into a bag stack). Unity-free (core-tests MVG).
public struct BagSlot { public int Slot, Id, Variation, Amount; public BagSlot(int slot, int id, int variation, int amount) { Slot = slot; Id = id; Variation = variation; Amount = amount; } }
public struct TidyMove
{
    public int From, To, Count;
    public bool Swap;
    public override string ToString() => $"{From}->{To}x{Count}{(Swap ? " swap" : "")}";
    public string Shape() => $"#->#x#{(Swap ? " swap" : "")}";
}
public static class MoveTidyRules
{
    // the existing condition (AIInventoryBulk.Stale sort_bag: '정렬할 가방 물품(핫바 밖)이 2개 미만'): fewer items outside the hotbar — no sort
    public const int MinSortItems = 2;
    public static bool SortWanted(int itemsOutsideHotbar) => itemsOutsideHotbar >= MinSortItems;
    // What goes back: every hotbar slot [hotbarFrom, hotbarTo) of `before` whose item is gone from it (or fewer of it) after the
    // sort, from the slot outside the hotbar holding the most of that item (variation too). Into an empty slot or onto its own
    // stack: the missing count (at most what is there); a slot holding something else now: the whole slots are exchanged.
    // An item no longer carried is not brought back (nothing to move).
    public static List<TidyMove> Restore(IList<BagSlot> before, IList<BagSlot> now, int hotbarFrom, int hotbarTo)
    {
        var res = new List<TidyMove>();
        var at = new Dictionary<int, BagSlot>(); foreach (var s in now) at[s.Slot] = s;
        var taken = new Dictionary<int, int>();
        bool Hot(int slot) => slot >= hotbarFrom && slot < hotbarTo;
        foreach (var b in before)
        {
            if (!Hot(b.Slot) || b.Id == 0 || b.Amount <= 0) continue;
            at.TryGetValue(b.Slot, out var n);
            bool same = n.Id == b.Id && n.Variation == b.Variation;
            int need = same ? b.Amount - n.Amount : b.Amount;
            if (need <= 0) continue;
            int src = -1, left = 0;
            foreach (var s in now)
            {
                if (Hot(s.Slot) || s.Id != b.Id || s.Variation != b.Variation) continue;
                int l = s.Amount - (taken.TryGetValue(s.Slot, out int t) ? t : 0);
                if (l > left) { left = l; src = s.Slot; }
            }
            if (src < 0) continue;
            if (same || n.Id == 0) { int c = Math.Min(need, left); res.Add(new TidyMove { From = src, To = b.Slot, Count = c }); taken[src] = (taken.TryGetValue(src, out int t0) ? t0 : 0) + c; }
            else { res.Add(new TidyMove { From = src, To = b.Slot, Count = 1, Swap = true }); taken[src] = int.MaxValue / 2; }
        }
        return res;
    }
}

public struct DetourDryExitPreview
{
    public int OtherDryExits;
    public bool HasExitDetour;
    public int BestExitIndex, BestEstSteps;
}

public sealed class MoveRunState : MoveScriptState
{
    bool _has; float _newAt, _ax, _ay; int _seen = -1;
    string _navKey = ""; int _navN; float _lostAt = -999f;
    public int Halts;
    public readonly SortedDictionary<string, int> ByHalt = new SortedDictionary<string, int>(StringComparer.Ordinal);

    // ---- the failure memory (MoveScriptState: the member's, what is known, this look's answers)
    static readonly WayAskFor RowAsk = new WayAskFor { Reasons = AIWayMemory.NonFarmDigReasons };   // a zero-step start is barred where it is offered (AITravel.RestartOffered)
    // the failure memory's place of a key the rules left out ("exit:x,y" — the gate, its way out not known; a dig — its cell)
    static WayPlace PlaceOf(string key) => WayNotes.PlaceOfKey(key);
    // a record for the key's place is live at `now` by its time (a look at the memory only — nothing let go); the tests read it (core-tests
    // MV · MVG · MVL1: "left out" by the leave-out table or the memory)
    public bool WayLeftOut(string exKey, float now) => Way.Peek(PlaceOf(exKey), now) != null;
    // the destination of the step (rounded), for the destination walk's failures
    int _destTX, _destTY; bool _destT;
    // the evidence of a halt's side (SideNone · DarkEnd): the ring around the cell it stood on and the last cell of the chosen side
    // walked to (when known), its cells' states kept
    WayEvidence SideEv(float now, (int x, int y) at, (int x, int y)? sideEnd)
    {
        var me = NowAt(now); var ev = WayRing.Of(me, sideEnd.HasValue && !sideEnd.Value.Equals(at) ? new[] { at, sideEnd.Value } : new[] { at }, Way.P.SideRing, true);
        ev.From = me.Body; ev.FromKnown = WayNowAt.BodyKnown(me); ev.FromRoom = me.Room;
        return ev;
    }

    // 실기 2 점검표 44: the chain of stops not said upward (MoveRunParams.StopChainSeconds) — its first and last stop, how many
    float _chainFirst = -999f, _chainLast = -999f; int _chainN;

    public MoveRunState(uint seed) : base(seed) { }

    // ---- 커밋 5: goto · home · the grave · follow
    public const string CatDest = "dest", TidyKeyHead = "bagtidy:";
    public const string CatFollow = "follow", CatFollowBlock = "follow_block", CatFollowGrave = "follow_grave";
    public const string CatFar = "far", FarKeyHead = "far:";
    public const string DestFarKeyHead = "destfar:";
    public static bool IsFarKey(string key) => !string.IsNullOrEmpty(key) && key.StartsWith(FarKeyHead, StringComparison.Ordinal);
    public static bool IsDestFarKey(string key) => !string.IsNullOrEmpty(key) && key.StartsWith(DestFarKeyHead, StringComparison.Ordinal);
    public static bool TryParseDestFarTile(string key, out int x, out int y)
    {
        x = 0; y = 0;
        if (!IsDestFarKey(key)) return false;
        string tail = key.Substring(DestFarKeyHead.Length);
        int colon = tail.IndexOf(':');
        if (colon >= 0) tail = tail.Substring(0, colon);
        int comma = tail.IndexOf(',');
        if (comma <= 0 || comma >= tail.Length - 1) return false;
        return int.TryParse(tail.Substring(0, comma), out x) && int.TryParse(tail.Substring(comma + 1), out y);
    }
    public static bool IsDest(GoalKind k) => k == GoalKind.Goto || k == GoalKind.Home || k == GoalKind.Grave || k == GoalKind.Hunt;
    public static string StepWord(GoalKind k) => k == GoalKind.Goto ? "가기" : k == GoalKind.Home ? "귀환" : k == GoalKind.Grave ? "무덤" : k == GoalKind.Hunt ? "사냥" : k == GoalKind.Follow ? "따라가기" : "탐험";
    // A running walk the build makes for a destination (AIPlaces Go / AIBase home walk / grave WalkTo).
    public static bool DestWalkKey(string key) => !string.IsNullOrEmpty(key) && key.StartsWith("dig:", StringComparison.Ordinal);
    // Returns the index of the tile in path with minimal Manhattan distance to me (preferring later indices on ties), or -1 if empty.
    public static int NearestRouteIndex(IReadOnlyList<int2> path, int2 me, out int dist)
    {
        dist = int.MaxValue;
        if (path == null || path.Count == 0) return -1;
        int near = -1;
        for (int i = 0; i < path.Count; i++)
        {
            int dd = Math.Abs(path[i].x - me.x) + Math.Abs(path[i].y - me.y);
            if (dd <= dist) { dist = dd; near = i; }
        }
        return near;
    }
    // Returns the remaining planned route from the nearest tile within 2 Manhattan steps of me, or null if off-route or at the end.
    public static List<int2> RemainingRoute(IReadOnlyList<int2> path, int2 me)
    {
        if (path == null || path.Count < 2) return null;
        int near = NearestRouteIndex(path, me, out int nd);
        if (near < 0 || nd > 2 || near >= path.Count - 1) return null;
        var rem = new List<int2>(path.Count - near);
        for (int i = near; i < path.Count; i++) rem.Add(path[i]);
        return rem;
    }
    public static bool IsDangerWaitRule(string rule) => rule == RuleDangerWait || rule == "M-따라가기위험대기";
    public static bool IsStallOrWaitRule(string rule)
        => string.IsNullOrEmpty(rule)
            || rule == "M-기다림"
            || rule == "M-할일없음"
            || rule == "M-탐색멈춤"
            || rule == "M-위험바닥무덤중단"
            || IsDangerWaitRule(rule);
    public const float DestTakeoverMatchTiles = 6f;
    static bool DestFarMatches(MoveRunFacts f, IList<MoveRow> rows, bool allowSearching = false)
    {
        if (!IsDestFarKey(f.RunningKey)) return false;
        if (allowSearching && f.DestFar != null && f.DestFar.Kind == DestGlobalKind.Searching) return true;
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is MoveRunRow d && d.DestFar && d.Key == f.RunningKey) return true;
        if (f.DestFar != null
            && (f.DestFar.Kind == DestGlobalKind.Direct || f.DestFar.Kind == DestGlobalKind.Frontier)
            && DestGlobalRules.KeyOf(f.DestFar.EndX, f.DestFar.EndY) == f.RunningKey)
            return true;
        if (f.HasDest && (f.DestFar == null || !f.DestFar.IsFrontier)
            && TryParseDestFarTile(f.RunningKey, out int rx, out int ry))
        {
            float tol = (f.Step == GoalKind.Follow || f.Step == GoalKind.Hunt) && !f.WorkApproach
                ? HuntDestSwitchTiles : DestTakeoverMatchTiles;
            return Tiles(rx, ry, f.DestX, f.DestY) < tol;
        }
        return false;
    }
    static bool DestWalkMatches(MoveRunFacts f, IList<MoveRow> rows)
    {
        if (!DestWalkKey(f.RunningKey)) return false;
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is MoveRunRow d && d.Dest && d.Key == f.RunningKey) return true;
        return f.HasDest && DestWalkMatchesTarget(f.RunningKey, f.Step, f.WorkApproach, f.DestX, f.DestY);
    }
    public static bool DestWalkMatchesTarget(string key, GoalKind step, bool workApproach, float destX, float destY)
    {
        if (!DestWalkKey(key) || !TryParseDigTile(key, out int rx, out int ry)) return false;
        return !workApproach && (step == GoalKind.Follow || step == GoalKind.Hunt)
            ? Tiles(rx, ry, destX, destY) < HuntDestSwitchTiles
            : Tiles(rx, ry, destX, destY) <= DestTakeoverMatchTiles;
    }
    public const float HuntDestSwitchTiles = 8f;
    public static bool IsHuntWaitKey(string key) => !string.IsNullOrEmpty(key) && key.StartsWith("hunt:", StringComparison.Ordinal);
    public static bool TryParseDigTile(string key, out int x, out int y)
    {
        x = 0; y = 0;
        if (string.IsNullOrEmpty(key) || !key.StartsWith("dig:", StringComparison.Ordinal)) return false;
        string tail = key.Substring(4);
        int colon = tail.IndexOf(':');
        if (colon >= 0) tail = tail.Substring(0, colon);
        int comma = tail.IndexOf(',');
        if (comma <= 0 || comma >= tail.Length - 1) return false;
        return int.TryParse(tail.Substring(0, comma), out x) && int.TryParse(tail.Substring(comma + 1), out y);
    }
    static bool HasHuntIntentionalWait(MoveRunFacts f, IList<MoveRow> rows)
    {
        if (f.Step != GoalKind.Hunt || f.WorkApproach) return false;
        bool hasDestWalk = false;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Kind == "wait" && (r.Progress || IsHuntWaitKey(r.Key))) return true;
            if (r is MoveRunRow d && d.Dest) hasDestWalk = true;
        }
        return !hasDestWalk && IsHuntWaitKey(f.RunningKey);
    }
    bool MovingDestShifted(MoveRunFacts f, IList<MoveRow> rows, Func<MoveRow, bool> usable)
    {
        if ((f.Step != GoalKind.Hunt && f.Step != GoalKind.Follow) || f.WorkApproach) return false;
        if (f.Step == GoalKind.Hunt && IsHuntWaitKey(f.RunningKey))
        {
            for (int i = 0; i < rows.Count; i++)
                if (rows[i] is MoveRunRow d && d.Dest && usable(d)) return true;
            return false;
        }
        int rx, ry;
        if (IsDestFarKey(f.RunningKey))
        {
            if (_commitDestFarFrontier || (f.DestFar != null && (f.DestFar.IsFrontier || f.DestFar.Kind == DestGlobalKind.Searching)))
            {
                if (!f.HasDest) return false;
                if (_commitHasDestFarGoal)
                    return Tiles(_commitDestFarGoalX, _commitDestFarGoalY, f.DestX, f.DestY) >= HuntDestSwitchTiles;
                return false;
            }
            if (!TryParseDestFarTile(f.RunningKey, out rx, out ry)) return false;
        }
        else if (!TryParseDigTile(f.RunningKey, out rx, out ry)) return false;
        if (f.HasDest && Tiles(rx, ry, f.DestX, f.DestY) >= HuntDestSwitchTiles) return true;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!(rows[i] is MoveRunRow d) || !d.Dest || !usable(d)) continue;
            float tx = d.X, ty = d.Y;
            if (TryParseDigTile(d.Key, out int dx, out int dy)) { tx = dx; ty = dy; }
            if (Tiles(rx, ry, tx, ty) >= HuntDestSwitchTiles) return true;
        }
        return false;
    }
    // 2-0: the anchors of the destination's progress (the value at the last progress: a slow approach adds up)
    float _destLine = -1f; int _destPlan = -1, _destWalls = -1;
    public int DestExplores, DestDigs;
    bool _lastHostKnown, _lastHostVisible;
    string _lastHostKey = "";
    float _lastHostX, _lastHostY;
    string _followFailKey = "";
    string _followWayLostReleasedKey = "";
    float _followFailHX, _followFailHY;
    int _followVisibleFails;
    float _followNearLine = -1f, _followAnchorLine = -1f;
    string _followReportedKey = "";
    float _peerGraveWaitChainSince = -1f;
    float _peerGraveWaitChainCooldownUntil = -999f;
    float _replanPrevAt = -999f;
    bool _replanPendingApply;
    bool _fuseReplanSent;
    bool _fuseReplanPrevSent;
    bool _fuseReplanPendingApply;
    public float NewProgressAt => _newAt;

    public void MarkFollowReported(string key)
    {
        if (!string.IsNullOrEmpty(key)) _followReportedKey = key;
        _replanPendingApply = false;
        _fuseReplanPendingApply = false;
    }

    public void CancelPendingReplan()
    {
        if (_replanPendingApply)
        {
            LastReplanAt = _replanPrevAt;
            _replanPendingApply = false;
        }
        if (_fuseReplanPendingApply)
        {
            _fuseReplanSent = _fuseReplanPrevSent;
            _fuseReplanPendingApply = false;
        }
    }

    public bool ReleaseFollowDefer(string exKey, float now)
    {
        if (TryGetDefer(exKey, now, out var ex) && ex.Kind == DeferKind.FollowFail)
            return ReleaseDefer(exKey);
        return false;
    }

    public bool IsFollowWayLostReleased(string key) => !string.IsNullOrEmpty(key) && _followWayLostReleasedKey == key;

    internal bool FollowVisibleCapped(MoveRunParams P) => _followVisibleFails >= P.FollowVisibleMaxFails;

    // True when visible follow cannot proceed via FollowSkill/PathBlocker and is not resting on its first failure.
    bool FollowVisibleNeedsDest(IList<MoveRow> rows, MoveRunFacts f, float now, MoveRunParams P)
        => FollowVisibleNeedsDest(rows, f.HostVisible, f.HostKey, f.RunningKey, f.DestWalkOnly, now, P);

    public bool FollowVisibleNeedsDest(IList<MoveRow> rows, bool hostVisible, string hostKey, string runningKey, bool destWalkOnly, float now, MoveRunParams P)
    {
        if (!hostVisible) return true;
        bool running = !string.IsNullOrEmpty(runningKey);
        if (running && !string.IsNullOrEmpty(hostKey) && runningKey == hostKey) return false;
        if (running && runningKey == CommitRunKey && CommitCat == CatFollowBlock) return false;
        if (running && runningKey == CommitRunKey && (CommitCat == CatDest || CommitCat == CatExplore)) return true;
        bool hasUsableDest = false;
        bool hasRestingDirect = false;
        bool capped = _followVisibleFails >= P.FollowVisibleMaxFails;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!(rows[i] is MoveRunRow r)) continue;
            if (r.FollowHost && r.Key == hostKey)
            {
                bool wayLost = r.WayLost && r.Key != _followWayLostReleasedKey;
                bool excl = Excluded(r.ExKey, now);
                if (!capped && !wayLost && !excl && !(running && r.Key == runningKey)) return false;
                if (!capped && TryGetDefer(r.ExKey, now, out var fex) && (fex.Kind == DeferKind.FollowFail || fex.Kind == DeferKind.FailRest))
                    hasRestingDirect = true;
            }
            else if (r.PathBlocker)
            {
                bool excl = Excluded(r.ExKey, now);
                if (!r.Explosive && !excl && !(running && r.Key == runningKey)) return false;
                if (!capped && TryGetDefer(r.ExKey, now, out var bex) && (bex.Kind == DeferKind.FollowFail || bex.Kind == DeferKind.FailRest))
                    hasRestingDirect = true;
            }
            else if (r.Dest && !r.Explosive && !(destWalkOnly && !r.WalkOnly) && !Excluded(r.ExKey, now) && !(running && r.Key == runningKey))
            {
                hasUsableDest = true;
            }
        }
        if (hasUsableDest) return true;
        return !hasRestingDirect;
    }

    // Resets distance baselines together when a moving follow target shifts by at least HuntDestSwitchTiles.
    void ResetFollowTargetBaselines(MoveRunFacts f, MoveRunParams P)
    {
        if (!f.HasDest || _nearLine < 0f) return;
        float dx = f.DestX, dy = f.DestY;
        if (Tiles(dx, dy, _nearDX, _nearDY) < HuntDestSwitchTiles) return;
        float curLine = Tiles(f.X, f.Y, dx, dy);
        _nearLine = curLine; _nearDX = dx; _nearDY = dy; _driftOn = false; _driftSay = false;
        _destLine = -1f; _destPlan = -1; _destWalls = -1;
        _followNearLine = -1f; _followAnchorLine = -1f;
    }

    // Releases both the local follow-fail defer and live NoPath failure memory for a host key.
    void ReleaseFollowBlock(string key, float now)
    {
        if (string.IsNullOrEmpty(key)) return;
        ReleaseFollowDefer(key, now);
        _followWayLostReleasedKey = key;
        Way?.Release(WayPlace.Choice(WayNotes.ChoiceKey(key), null),
            r => r.Ev.NoWayEnd && (r.Reason == WayReason.Failed || r.Reason == WayReason.ActFailed),
            "follow", now, Unix(now));
    }

    // Evaluates follow progress against an anchor position and distance bounds (near-wait, closer distance, or cumulative projection without drift).
    internal static bool FollowProgress(float ax, float ay, float anchorLine, float nearLine,
        float x, float y, float hx, float hy, bool hostKnown, bool hostNear, MoveRunParams P,
        out bool gotCloser, out float line)
    {
        gotCloser = false;
        line = -1f;
        if (hostNear) return true;
        if (!hostKnown) return false;
        line = Tiles(x, y, hx, hy);
        if (nearLine >= 0f && line < nearLine - P.ArriveGainTiles)
        {
            gotCloser = true;
            return true;
        }
        if (anchorLine >= 0f && line <= anchorLine + P.ArriveGainTiles)
        {
            float vx = hx - x, vy = hy - y;
            float hLen = (float)Math.Sqrt(vx * vx + vy * vy);
            if (hLen > 1e-4f)
            {
                float proj = (x - ax) * (vx / hLen) + (y - ay) * (vy / hLen);
                if (proj >= P.MoveTiles * 0.5f) return true;
            }
        }
        return false;
    }

    public readonly struct CommitSnapshot
    {
        public readonly string Key, RunKey, Cat, Tier;
        public readonly float At, TX, TY, EstSec;
        public readonly bool HasT, Blind, DigWallMass, FenceOk;
        public CommitSnapshot(string key, string runKey, string cat, string tier, float at,
            bool hasT, float tx, float ty, bool blind, bool digWallMass, float estSec, bool fenceOk = false)
        {
            Key = key; RunKey = runKey; Cat = cat; Tier = tier; At = at;
            HasT = hasT; TX = tx; TY = ty; Blind = blind; DigWallMass = digWallMass; EstSec = estSec; FenceOk = fenceOk;
        }
    }

    public CommitSnapshot SaveCommit()
        => new CommitSnapshot(CommitKey, CommitRunKey, CommitCat, CommitTier, CommitAt,
            _commitHasT, _commitTX, _commitTY, _commitBlind, _commitDigWallMass, _commitEstSec, _commitFenceOk);

    public void RestoreCommit(in CommitSnapshot s)
    {
        CommitKey = s.Key ?? ""; CommitRunKey = s.RunKey ?? ""; CommitCat = s.Cat ?? ""; CommitTier = s.Tier ?? "";
        CommitAt = s.At; _commitHasT = s.HasT; _commitTX = s.TX; _commitTY = s.TY;
        _commitBlind = s.Blind; _commitDigWallMass = s.DigWallMass; _commitEstSec = s.EstSec;
        _commitFenceOk = s.FenceOk;
    }

    // a fled place newly left out for a while (a second flight, a boss's first): the exploration the rules were committed to is left
    // out until the deferral ends (the record's time left); a destination walk or follow action goes on
    void DeferCommit(float now, WayFail spot)
    {
        if (CommitCat == CatDest || CommitCat == CatFollow || CommitCat == CatFollowBlock || CommitCat == CatFollowGrave) return;
        if (CommitKey != "" && CommitCat == CatExplore) Defer(CommitKey, now + Math.Max(0f, spot.Ev.Fled.DeferUntil - now), DeferKind.FledDefer, "싸운 자리 미룸");
        ClearCommit();
    }
    float PeerGraveWaitLeft(bool follow, bool careful, MoveRunFacts f, float now, MoveRunParams P)
    {
        if (follow || careful || f.OneHitNear || f.SelfOpeningOwnGrave || !f.PeerGraveBusy) return -1f;
        if (now < _peerGraveWaitChainCooldownUntil) return -1f;
        if (_peerGraveWaitChainSince < 0f) return P.PeerGraveWaitMaxSeconds;
        return P.PeerGraveWaitMaxSeconds - (now - _peerGraveWaitChainSince);
    }

    bool HotForGoal(MoveRow r, MoveRunFacts f)
    {
        if (!r.InHotZone) return false;
        if (r.HotZoneSpotId < 0 || f.WorkApproach || f.Step != GoalKind.Follow) return true;
        if (f.FollowFledIgnore) return false;
        var mem = f.Way ?? Way;
        foreach (var spot in mem.FledSpots)
            if (spot.Id == r.HotZoneSpotId)
                return mem.SpotAvoidedForGoal(spot, f.Step, false, f.HostKnown, f.HostX, f.HostY, f.FightSpotParams);
        return true;
    }

    string SpotOut(MoveRow r, MoveRunFacts f, bool gate, bool dest, float now, bool readOnly = false)
        => SpotOut(r, f, gate, dest, now, out _, readOnly);
    string SpotOut(MoveRow r, MoveRunFacts f, bool gate, bool dest, float now, out int spotId, bool readOnly = false)
    {
        spotId = -1;
        int skipSpotId = f.ActiveMoveTacticBlock == MoveTacticBlock.FledPush ? f.MoveTacticFledSpotId : -1;
        if (HotForGoal(r, f) && r.Kind != "retreat" && (skipSpotId < 0 || r.HotZoneSpotId != skipSpotId))
        {
            spotId = r.HotZoneSpotId;
            return DangerWhy(r.HotZoneWhy);
        }
        var mem = f.Way ?? Way;
        if (!f.AvoidFled || mem.FledSpots.Count == 0) return "";
        bool nearAlly = f.ExemptNearDest;
        var fp = f.FightSpotParams ?? FightSpotParams.Default;
        bool isExploreDig = r.Kind == "dig" && !(r is MoveRunRow mr0 && mr0.Dest);
        if (r.Kind == "explore" || r.Kind == "travel_turn" || r.Kind == "farwalk" || isExploreDig)
        {
            bool destStep = dest && (f.WorkApproach || f.Step != GoalKind.Follow);
            var v = readOnly
                ? mem.PeekFled(WayChooser.Code, destStep, f.X, f.Y, r.X, r.Y, gate, now, fp, out string why, r.Route, skipSpotId: skipSpotId,
                    hasExemptDest: nearAlly, exemptDestX: f.HostX, exemptDestY: f.HostY, exemptNearDest: nearAlly)
                : mem.AskFled(WayChooser.Code, destStep, f.X, f.Y, r.X, r.Y, gate, now, fp, out why, r.Route, skipSpotId: skipSpotId,
                    hasExemptDest: nearAlly, exemptDestX: f.HostX, exemptDestY: f.HostY, exemptNearDest: nearAlly);
            if (v.Skip && v.Rec != null) spotId = v.Rec.Id;
            return v.Skip ? why : "";
        }
        if (r is MoveRunRow mr && (mr.Dest || mr.DestFar || mr.OwnGrave || mr.PathBlocker || r.Kind == "grave"))
        {
            if (mem.PeekDanger(f.X, f.Y, r.X, r.Y, gate, now, fp, out string dwhy, out var dspot, r.Route,
                skipSpotId: skipSpotId, hasExemptDest: nearAlly || mr.DestFar, exemptDestX: nearAlly ? f.HostX : mr.DestFarGoalX,
                exemptDestY: nearAlly ? f.HostY : mr.DestFarGoalY, exemptNearDest: nearAlly))
            {
                if (dspot != null) spotId = dspot.Id;
                return dwhy;
            }
            return "";
        }
        return "";
    }
    bool DestCloser(MoveRunFacts f, IList<MoveRow> rows, MoveRunParams P)
    {
        bool better = false;
        if (f.HasDest)
        {
            float line = Tiles(f.X, f.Y, f.DestX, f.DestY);
            if (_destLine < 0f) _destLine = line; else if (line < _destLine - P.ArriveGainTiles) { better = true; _destLine = line; }
        }
        int plan = -1, walls = -1;
        foreach (var r in rows)
        {
            if (!(r is MoveRunRow d) || !d.Dest) continue;
            if (d.Way.HasValue)
            {
                var rw = d.Way.Value;
                if (rw.Reaches && rw.Cut == WayCut.None)
                {
                    plan = rw.KnownTiles;
                    walls = rw.KnownWalls.Total;
                }
            }
            else { plan = d.DestSteps; walls = d.DestWalls; }
            break;
        }
        // 검수 1 K1: while the walk runs its rows are not built — the plan the running walk follows says it (TunnelSkill)
        if (plan < 0 && f.WalkLeft >= 0)
        {
            if (IsDestFarKey(f.RunningKey))
            {
                if (_destFarLeftKey != f.RunningKey) { _destFarLeftKey = f.RunningKey ?? ""; _destFarLeft = f.WalkLeft; }
                else if (f.WalkLeft < _destFarLeft - P.ArriveGainTiles) { _destFarLeft = f.WalkLeft; better = true; }
            }
            else
            {
                _destFarLeftKey = "";
                plan = f.WalkLeft;
            }
        }
        else if (!IsDestFarKey(f.RunningKey))
        {
            _destFarLeftKey = "";
        }
        if (walls < 0 && f.WalkWallsLeft >= 0) walls = f.WalkWallsLeft;
        if (plan >= 0) { if (_destPlan < 0) _destPlan = plan; else if (plan < _destPlan - P.ArriveGainTiles) { better = true; _destPlan = plan; } }
        if (walls >= 0) { if (_destWalls < 0) _destWalls = walls; else if (walls < _destWalls) { better = true; _destWalls = walls; } }
        if (f.WallsMined >= 0)
        {
            if (f.RunningKey != _destMinedKey) { _destMinedKey = f.RunningKey ?? ""; _destMined = f.WallsMined; }   // another walk: its own count
            else if (f.WallsMined > _destMined) { better = true; _destMined = f.WallsMined; }
        }
        return better;
    }
    int _destMined = -1; string _destMinedKey = "";
    int _destFarLeft = -1; string _destFarLeftKey = "";
    readonly RestNotifyGate _destRestGate = new RestNotifyGate();
    // 사용자 결정 2026-11-15 (MoveRunParams.DriftTiles): the nearest the body came to this destination, the line now, the crossing
    // and its fact not said yet; the target of the exploration the script took (its new ground, else its gate)
    float _nearLine = -1f, _nearDX, _nearDY, _lineNow = -1f; bool _driftOn, _driftSay;
    float _commitTX, _commitTY; bool _commitHasT;
    public float NearLine => _nearLine;
    public bool DriftOn => _driftOn;
    public int DriftSays;
    // 막힘 말 나누기 (사용자 결정 2026-11-15, gpt막힘조사 ④-2): the upward fact says the map verdict's range for 'dig to new ground'
    // (AIExploreJudge: seen ground within DigMaxWalls walls and DigMaxSteps steps, walking included) — not 'nothing to dig anywhere'
    public static readonly string DigRange = $"지도 판정(본 땅까지 벽 {AIExploreJudge.DigMaxWalls}개·걸음 포함 {AIExploreJudge.DigMaxSteps}칸 안)으로 ";
    // the far walk: since when nothing near was to be picked / the search was stood for / a danger on the way was waited for (-1: not); the walk's fewest steps left so far
    float _farWaitSince = -1f, _farSearchSince = -1f, _farHotSince = -1f; int _farLeft; string _farLeftKey = "";
    public int BlindDigs; bool _commitBlind, _commitDigWallMass, _commitFenceOk, _commitDestFarFrontier, _commitHasDestFarGoal; float _commitDestFarGoalX, _commitDestFarGoalY; float _commitEstSec = -1f, _digWaitSince = -1f, _blindWaitSince = -1f;
    public override void ClearCommit() { base.ClearCommit(); _commitHasT = false; _commitBlind = false; _commitDigWallMass = false; _commitEstSec = -1f; _commitFenceOk = false; _commitDestFarFrontier = false; _commitHasDestFarGoal = false; }
    static (float x, float y) RowTarget(MoveRow r) => r.HasFrontier ? (r.FX, r.FY) : (r.X, r.Y);
    bool Fenced(float tx, float ty, MoveRunFacts f, MoveRunParams P)
    {
        if (P.DriftTiles <= 0f || _nearLine < 0f || !f.HasDest) return false;
        float d = Tiles(tx, ty, f.DestX, f.DestY);
        return d > _nearLine + P.DriftTiles && d > _lineNow;
    }
    public float BuildFence(float dx, float dy, float bodyLine, MoveRunParams P, bool isFollow = false)
    {
        bool shifted = isFollow ? Tiles(dx, dy, _nearDX, _nearDY) >= HuntDestSwitchTiles : Tiles(dx, dy, _nearDX, _nearDY) > 0.5f;
        float near = _nearLine < 0f || shifted ? bodyLine : Math.Min(_nearLine, bodyLine);
        return MoveBlindRules.FenceLine(near, bodyLine, P);
    }
    bool DriftAway(MoveRow r, MoveRunFacts f, MoveRunParams P, float? previewFence = null)
    {
        if (!(r.Kind == "explore" || r.Kind == "travel_turn" || r.Kind == "dig" && !(r is MoveRunRow d && d.Dest))) return false;
        var t = RowTarget(r);
        if (previewFence.HasValue) return previewFence.Value >= 0f && Tiles(t.x, t.y, f.DestX, f.DestY) > previewFence.Value;
        return Fenced(t.x, t.y, f, P);
    }
    bool ExploreUsable(MoveRow r, Func<MoveRow, bool> usable, bool dest, MoveRunFacts f, MoveRunParams P, float? previewFence = null)
        => usable(r) && !(dest && DriftAway(r, f, P, previewFence));
    bool NewExitPickable(MoveRow r, Func<MoveRow, bool> usable, bool dest, MoveRunFacts f, MoveRunParams P)
        => (r.Kind == "explore" || r.Kind == "travel_turn") && !r.Entrance && r.ExitMark == AIExploreJudge.ExitNew && ExploreUsable(r, usable, dest, f, P)
           && !BackToGivenUp(r, f, P, out _);
    string DriftLook(MoveRunFacts f, MoveRunParams P, bool isFollow = false)
    {
        if (P.DriftTiles <= 0f || !f.HasDest) return "";
        float dx = f.DestX, dy = f.DestY;
        float line = Tiles(f.X, f.Y, dx, dy);
        if (f.RunningKey != null && (f.RunningKey.StartsWith("warp_src:", StringComparison.Ordinal)
            || f.RunningKey.StartsWith("warp_unlock:", StringComparison.Ordinal)))
        {
            _nearLine = _lineNow = line;
            _nearDX = dx; _nearDY = dy;
            _driftOn = _driftSay = false;
            return "";
        }
        bool shifted = _nearLine >= 0f && (isFollow ? Tiles(dx, dy, _nearDX, _nearDY) >= HuntDestSwitchTiles : Tiles(dx, dy, _nearDX, _nearDY) > 0.5f);
        if (_nearLine < 0f || shifted)
        {
            _nearLine = line; _nearDX = dx; _nearDY = dy; _driftOn = false; _driftSay = false;
            if (shifted) { _destLine = -1f; _destPlan = -1; _destWalls = -1; }
        }
        else if (line < _nearLine) _nearLine = line;
        _lineNow = line;
        bool walking = !string.IsNullOrEmpty(f.RunningKey) && f.RunningKey == CommitRunKey && CommitCat != "" && CommitCat != CatExplore;
        if (_driftOn && line <= _nearLine + P.DriftTiles - P.ArriveGainTiles) { _driftOn = false; _driftSay = false; }
        else if (walking) { _driftSay = false; if (line > _nearLine + P.DriftTiles) _driftOn = true; }
        else if (!_driftOn && line > _nearLine + P.DriftTiles) { _driftOn = true; _driftSay = true; }
        return "";
    }
    // Releases a running non-fallback exploration whose target lies past the fence (after halt memory).
    string DriftLetGo(MoveRunFacts f, MoveRunParams P, bool ranMine)
    {
        if (P.DriftTiles <= 0f || !f.HasDest || !ranMine || CommitCat != CatExplore || _commitFenceOk || !_commitHasT || !Fenced(_commitTX, _commitTY, f, P)) return "";
        string key = CommitKey;
        ClearCommit();
        return $" [목적지에서 멀어짐: 가던 탐험 '{key}'의 목표({_commitTX:F0},{_commitTY:F0})가 목적지에서 {Tiles(_commitTX, _commitTY, f.DestX, f.DestY):F0}칸(가장 가까웠던 {_nearLine:F0}칸 + 상한 {P.DriftTiles:F0}) — 놓고 다시 고름]";
    }
    // a stop of a run that only stands (M-탐색멈춤, 2-3 0-1) at this look: it starts a chain, or continues the one whose last stop is within StopChainLinkSeconds
    // and that nothing was said upward since
    void NoteStop(float now, MoveRunParams P)
    {
        if (_chainN == 0 || now - _chainLast > P.StopChainLinkSeconds || LastReplanAt >= _chainFirst) { _chainFirst = now; _chainN = 1; }
        else _chainN++;
        _chainLast = now;
    }
    // the chain is to be said upward: two stops or more, its last within StopChainLinkSeconds, StopChainSeconds from its first
    bool StopChainDue(float now, MoveRunParams P) => _chainN >= 2 && LastReplanAt < _chainFirst && now - _chainLast <= P.StopChainLinkSeconds && now - _chainFirst >= P.StopChainSeconds;

    // the leave-out key of a row: a walking exit by its gate (start / restart / turn through one gate are one exit, as the gather script's)
    public static string ExKeyOf(string kind, string key, int tx, int ty) => kind == "explore" || kind == "travel_turn" ? "exit:" + tx + "," + ty : key ?? "";

    // 검수 4b: the leave-out key of the exit a travel's own key names — "travel:area:12:-45,50", "travel:restart:7:3,4",
    // "travel:explore:-69,50:-69,51" end with the gate cell "x,y" (AITravel.Compose / AddChoices). null: no cell at its end
    public static string RunExitKey(string runKey)
    {
        if (string.IsNullOrEmpty(runKey) || !runKey.StartsWith("travel:", StringComparison.Ordinal)) return null;
        var sp = runKey.Substring(runKey.LastIndexOf(':') + 1).Split(',');
        return sp.Length == 2 && int.TryParse(sp[0], out int x) && int.TryParse(sp[1], out int y) ? ExKeyOf("explore", runKey, x, y) : null;
    }

    // Returns destination tile and commit key when this state holds a valid non-frontier destination commit for runKey.
    public bool TryGetDestInfo(string runKey, out int x, out int y, out string commitKey)
    {
        if (!string.IsNullOrEmpty(runKey) && CommitRunKey == runKey && CommitCat == CatDest && _destT && !_commitDestFarFrontier)
        {
            x = _destTX; y = _destTY; commitKey = CommitKey ?? "";
            return true;
        }
        x = 0; y = 0; commitKey = "";
        return false;
    }

    public Dictionary<string, float> GraveHazardCooldowns;

    public bool IsGraveHazardCooling(string exKey, float now)
        => MoveScriptState.IsGraveHazardCooling(GraveHazardCooldowns, exKey, now);

    public const float ExitHazardCooldownSeconds = 12f;
    public const float HazardBounceWindowSeconds = 20f;
    public const float HazardBounceClearDistTiles = 4f;
    public const float HazardBounceClearQuietSeconds = 4f;
    private const int HazardHitCap = 16;

    private struct HazardHit
    {
        public float Time;
        public string ExKey;
        public float GateX, GateY;
    }

    private readonly List<HazardHit> _hazardExitHits = new List<HazardHit>(HazardHitCap);
    private readonly List<float> _hazardPathHits = new List<float>(HazardHitCap);
    private string _lastBouncedExitKey = "";
    private float _lastBouncedExitAt = -999f;
    private float _lastBouncedGateX, _lastBouncedGateY;
    private bool _hasLastBouncedGate;
    private float _lastPathBounceAt = -999f;
    private float _lastPathBounceX, _lastPathBounceY;
    private bool _hasLastPathBounce;
    private string _skipExitAppliedKey = "";
    private float _skipExitAppliedStart = -1f;
    private bool _wasDetourDry;
    private float _detourDryAppliedStart = -1f;
    bool SameDryActivation(MoveRunFacts f) => _wasDetourDry
        && (f.MoveTacticBlockStartedAt < 0f || Math.Abs(_detourDryAppliedStart - f.MoveTacticBlockStartedAt) < 0.01f);

    public const string MoveHoeKeyHead = "movehoe:";

    public void ClearHazardBouncesAndDefer(string exKey)
    {
        if (!string.IsNullOrEmpty(exKey))
        {
            if (_defer.TryGetRaw(exKey, out var entry) && entry.Kind == DeferKind.HazardExit)
                ReleaseDefer(exKey);
            _hazardExitHits.RemoveAll(h => h.ExKey == exKey);
            if (_lastBouncedExitKey == exKey)
            {
                _lastBouncedExitKey = "";
                _lastBouncedExitAt = -999f;
                _hasLastBouncedGate = false;
            }
        }
        _hazardPathHits.Clear();
        _hasLastPathBounce = false;
        _lastPathBounceAt = -999f;
    }

    public int HazardExitBounceCount(float now, out float windowSec, out string latestKey)
    {
        latestKey = "";
        windowSec = 0f;
        float minT = float.MaxValue;
        int count = 0;
        for (int i = _hazardExitHits.Count - 1; i >= 0; i--)
        {
            var h = _hazardExitHits[i];
            if (now - h.Time > HazardBounceWindowSeconds) break;
            if (latestKey == "") latestKey = h.ExKey ?? "";
            if (h.ExKey == latestKey)
            {
                count++;
                if (h.Time < minT) minT = h.Time;
            }
        }
        if (count > 0 && minT < float.MaxValue) windowSec = Math.Max(0f, now - minT);
        return count;
    }

    public int HazardPathBounceCount(float now, out float windowSec)
    {
        windowSec = 0f;
        float minT = float.MaxValue;
        int count = 0;
        for (int i = _hazardPathHits.Count - 1; i >= 0; i--)
        {
            float t = _hazardPathHits[i];
            if (now - t > HazardBounceWindowSeconds) break;
            count++;
            if (t < minT) minT = t;
        }
        if (count > 0 && minT < float.MaxValue) windowSec = Math.Max(0f, now - minT);
        return count;
    }

    public string LatestBouncedExitKey(float now)
        => now - _lastBouncedExitAt <= HazardBounceWindowSeconds ? _lastBouncedExitKey : "";

    private void RecordHazardExitHit(string exKey, float gx, float gy, float now)
    {
        for (int i = _hazardExitHits.Count - 1; i >= 0; i--)
            if (now - _hazardExitHits[i].Time > HazardBounceWindowSeconds) _hazardExitHits.RemoveAt(i);
        if (_hazardExitHits.Count >= HazardHitCap) _hazardExitHits.RemoveAt(0);
        _hazardExitHits.Add(new HazardHit { Time = now, ExKey = exKey, GateX = gx, GateY = gy });
        _lastBouncedExitKey = exKey;
        _lastBouncedExitAt = now;
        _lastBouncedGateX = gx;
        _lastBouncedGateY = gy;
        _hasLastBouncedGate = true;
    }

    private void RecordHazardPathHit(float bx, float by, float now)
    {
        for (int i = _hazardPathHits.Count - 1; i >= 0; i--)
            if (now - _hazardPathHits[i] > HazardBounceWindowSeconds) _hazardPathHits.RemoveAt(i);
        if (_hazardPathHits.Count >= HazardHitCap) _hazardPathHits.RemoveAt(0);
        _hazardPathHits.Add(now);
        _lastPathBounceAt = now;
        _lastPathBounceX = bx;
        _lastPathBounceY = by;
        _hasLastPathBounce = true;
    }

    public void PruneHazardHits(float now, float bodyX, float bodyY)
    {
        for (int i = _hazardExitHits.Count - 1; i >= 0; i--)
            if (now - _hazardExitHits[i].Time > HazardBounceWindowSeconds) _hazardExitHits.RemoveAt(i);
        for (int i = _hazardPathHits.Count - 1; i >= 0; i--)
            if (now - _hazardPathHits[i] > HazardBounceWindowSeconds) _hazardPathHits.RemoveAt(i);
        if (_hasLastBouncedGate && now - _lastBouncedExitAt >= HazardBounceClearQuietSeconds
            && Tiles(bodyX, bodyY, _lastBouncedGateX, _lastBouncedGateY) >= HazardBounceClearDistTiles)
        {
            _hazardExitHits.Clear();
            _lastBouncedExitKey = "";
            _lastBouncedExitAt = -999f;
            _hasLastBouncedGate = false;
        }
        if (_hasLastPathBounce && now - _lastPathBounceAt >= HazardBounceClearQuietSeconds
            && Tiles(bodyX, bodyY, _lastPathBounceX, _lastPathBounceY) >= HazardBounceClearDistTiles)
        {
            _hazardPathHits.Clear();
            _lastPathBounceAt = -999f;
            _hasLastPathBounce = false;
        }
    }

    // Handles a finished skill commit: records hazard cancellations before CommitRunKey filtering, then updates commit state.
    public void NoteEnd(WalkEnd e, int status, float now, MoveRunParams P, bool hazardCancelled = false,
        bool isTravel = false, bool isTunnel = false, bool inBase = false, bool externalCancelled = false)
    {
        string runKey = e?.RunKey, reason = e?.Reason ?? "";
        if (status == 2 && hazardCancelled)
        {
            if (isTravel)
            {
                string exKey = !string.IsNullOrEmpty(e?.ChoiceKey) ? e.ChoiceKey : RunExitKey(runKey);
                if (!string.IsNullOrEmpty(exKey) && !inBase)
                {
                    Defer(exKey, now + ExitHazardCooldownSeconds, DeferKind.HazardExit, "위험 바닥 비킴 출구");
                    var keyPlace = WayNotes.PlaceOfKey(exKey);
                    float gx = keyPlace.Some ? keyPlace.X : (e != null && e.Place.Kind != WalkPlaceKind.None ? e.Place.X : (e != null ? e.At.x : 0f));
                    float gy = keyPlace.Some ? keyPlace.Y : (e != null && e.Place.Kind != WalkPlaceKind.None ? e.Place.Y : (e != null ? e.At.y : 0f));
                    RecordHazardExitHit(exKey, gx, gy, now);
                }
            }
            else if (isTunnel)
            {
                float hx = e != null ? e.At.x : _lastX;
                float hy = e != null ? e.At.y : _lastY;
                RecordHazardPathHit(hx, hy, now);
            }
        }
        if (status == 2 && externalCancelled) RollbackAppliedExplorePick(runKey);
        else if (MatchesAppliedExploreUndo(runKey)) ClearAppliedExplorePickUndo();
        if (string.IsNullOrEmpty(runKey) || runKey != CommitRunKey) return;
        string key = CommitKey, cat = CommitCat; bool blind = _commitBlind && cat == CatExplore; float bx = _commitTX, by = _commitTY;
        bool wasDestFarFrontier = _commitDestFarFrontier;
        ClearCommit();
        if (cat == CatFollow && status == 0)
        {
            _followFailKey = "";
            _followWayLostReleasedKey = "";
            _followVisibleFails = 0;
            _followReportedKey = "";
            return;
        }
        if (cat == CatFollowBlock && status == 0)
        {
            string releaseKey = _followFailKey != "" ? _followFailKey : _lastHostKey;
            if (releaseKey != "") ReleaseFollowBlock(releaseKey, now);
            _followFailKey = "";
            _followVisibleFails = 0;
            _followReportedKey = "";
            return;
        }
        if (status == 2 && hazardCancelled && cat == CatFollowGrave)
        {
            if (!string.IsNullOrEmpty(key))
            {
                if (GraveHazardCooldowns == null) GraveHazardCooldowns = new Dictionary<string, float>(StringComparer.Ordinal);
                GraveHazardCooldowns[key] = now + P.GraveHazardCancelCooldownSeconds;
            }
            return;
        }
        if (status != 1 || e.End == SkillEnd.Down || e.End == SkillEnd.TargetGone) return;
        if (cat == CatFollow)
        {
            Defer(key, now + P.FollowFailSeconds, DeferKind.FollowFail, "따라가기 실패: " + reason, reason.Trim());
            _followFailKey = key;
            _followWayLostReleasedKey = "";
            _followFailHX = _lastHostX;
            _followFailHY = _lastHostY;
            if (_lastHostVisible) _followVisibleFails++;
            return;
        }
        if (cat == CatFollowBlock || cat == CatFollowGrave)
        {
            Defer(key, now + P.FailExcludeSeconds, DeferKind.FailRest, "실패: " + reason, reason.Trim());
            return;
        }
        if (cat == CatFar) return;
        if (IsDestFarKey(e.RunKey))
        {
            if (!wasDestFarFrontier)
                Defer(key, now + DestGlobalRules.DirectFailCooldownSeconds, DeferKind.FailRest, "실패: " + reason, reason.Trim());
            return;
        }
        if (cat == CatExplore)
        {
            DropHead("탐험이 실패함: " + reason, now, true, P);
            if (blind) BlindFailed(Round(bx), Round(by), now);
            return;
        }
        Defer(key, now + P.FailExcludeSeconds, DeferKind.FailRest, "실패: " + reason, reason.Trim());
    }

    // ---- halts held for the next look (AIWayLayer hands each TravelSkill halt here the moment it halts, in charge or away)
    // Mine: the run was the rules' own exploration then (CommitRunKey, CatExplore) — the exit picked for it is kept with it, so a
    // commit let go before the look does not change whose halt it was. Another's halt is held
    // only when it is SideNone (the rest leave nothing), and only the latest one
    sealed class HeldEnd { public WalkEnd E; public bool Mine; public string Picked = ""; }
    readonly List<HeldEnd> _ends = new List<HeldEnd>();
    public int HeldEnds => _ends.Count;
    // returns the oldest halts dropped for more than HeldEndMax held (the wiring logs them; empty: none)
    public List<WalkEnd> Take(WalkEnd e, float now, MoveRunParams P)
    {
        var over = new List<WalkEnd>();
        if (e == null || e.Status != WalkEndStatus.Halted || string.IsNullOrEmpty(e.HaltId) || _ends.Exists(h => h.E.HaltId == e.HaltId)) return over;
        bool mine = !string.IsNullOrEmpty(e.RunKey) && e.RunKey == CommitRunKey && CommitCat == CatExplore;
        if (!mine)
        {
            if (e.Halt != MoveHalt.SideNone) return over;
            _ends.RemoveAll(h => !h.Mine);
        }
        _ends.Add(new HeldEnd { E = e, Mine = mine, Picked = mine ? CommitKey : "" });
        while (_ends.Count > P.HeldEndMax) { over.Add(_ends[0].E); _ends.RemoveAt(0); }
        return over;
    }
    // A new goal's state takes over one SideNone of a run that still stands halted — the one its run stood at (the old standSide's
    // rule): the latest of the old state's held SideNone (oldLast) and the member's hand-over (hand), not older than
    // HeldEndMaxSeconds, whose run is the run now (its key and its run number) and that run stands halted at a SideNone now.
    // null: nothing to take over
    public static WalkEnd HandoverPick(WalkEnd oldLast, WalkEnd hand, string curKey, int curRun, bool curHaltedSideNone, float now, MoveRunParams P)
    {
        WalkEnd best = null;
        foreach (var w in new[] { oldLast, hand })
        {
            if (w == null || w.Halt != MoveHalt.SideNone || now - w.Time > P.HeldEndMaxSeconds) continue;
            if (!curHaltedSideNone || string.IsNullOrEmpty(curKey) || w.RunKey != curKey || w.Run != curRun) continue;
            if (best == null || w.Time > best.Time) best = w;
        }
        return best;
    }
    // the latest SideNone held (a new goal's state takes it over while its run still stands; null: none)
    public WalkEnd LastSideNone()
    {
        for (int i = _ends.Count - 1; i >= 0; i--) if (_ends[i].E.Halt == MoveHalt.SideNone) return _ends[i].E;
        return null;
    }
    // the rules are not in charge from now (a fight, the bag menu, a life list, a test hold, the minimal set): when the time away began
    float _awaySince = -1f;
    public void AwayAt(float now) { if (!_away) _awaySince = now; _digWaitSince = -1f; _blindWaitSince = -1f; _farWaitSince = -1f; _farSearchSince = -1f; _farHotSince = -1f; Away(); }
    // where the body stood at the last look (a head held through time away is kept only near it)
    float _lastX, _lastY; int _lastRoom; bool _hasLast;
    // the body is near a place: within HeldEndDigTiles, or in the same space (not a corridor)
    bool Near(MoveRunFacts f, float x, float y, int room, MoveRunParams P) => Math.Max(Math.Abs(f.X - x), Math.Abs(f.Y - y)) <= P.HeldEndDigTiles || room != 0 && f.Room == room;
    bool ReturnNear(MoveRunFacts f, MoveRunParams P) => _hasLast && Near(f, _lastX, _lastY, _lastRoom, P);
    float HeadHoldSeconds(float now)
    {
        float since = _awaySince >= 0f && _awaySince < now ? _awaySince : LastDecisionAt;
        return Math.Max(0f, now - since);
    }
    MoveRunFacts PreviewReturn(MoveRunFacts f, MoveRunParams P)
    {
        var pf = f.PreviewCopy();
        if (_away)
        {
            pf.PreviewClearLoop = true;
            pf.PreviewDropHead = !ReturnNear(f, P);
            if (!pf.PreviewDropHead) pf.PreviewHeadHold = HeadHoldSeconds(f.Now);
        }
        return pf;
    }
    static string SideNoneExit(string runKey, bool mine, string picked, bool headOn)
    {
        string gate = RunExitKey(runKey);
        if (!mine) return gate;
        return !string.IsNullOrEmpty(picked) && (picked != (gate ?? "run:" + runKey) || !headOn) ? picked : null;
    }

    static bool DropOldEnd(WalkEnd e, float now, bool near, MoveRunParams P)
        => now - e.Time > P.HeldEndMaxSeconds && !(e.Halt == MoveHalt.SideNone && near);

    // Replay pending exclusions in arrival order without consuming halts or writing failure records.
    HashSet<string> PeekHeldExitFailures(MoveRunFacts f, MoveRunParams P, out bool giveUpHead)
    {
        giveUpHead = false;
        if (_ends.Count == 0) return null;
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        float lostAt = _lostAt;
        bool headOn = HeadOn && !f.PreviewDropHead;
        foreach (var h in _ends)
        {
            var e = h.E;
            if (DropOldEnd(e, f.Now, Near(f, e.At.x, e.At.y, e.Room, P), P)) continue;
            string key = h.Picked;
            switch (e.Halt)
            {
                case MoveHalt.Lost:
                    bool again = e.Time - lostAt <= P.LostAgainSeconds;
                    lostAt = e.Time;
                    if (!again) continue;
                    goto case MoveHalt.NavFail;
                case MoveHalt.NavFail:
                    headOn = false;
                    break;
                case MoveHalt.SideNone:
                    key = SideNoneExit(e.RunKey, h.Mine, key, headOn);
                    if (h.Mine) headOn = false;
                    break;
                case MoveHalt.DarkEdge: case MoveHalt.DarkWay:
                    if (headOn) key = null;
                    headOn = false;
                    break;
                case MoveHalt.Gone: case MoveHalt.ArrivedNothing: case MoveHalt.Relost:
                case MoveHalt.Loop: case MoveHalt.DeadEnd:
                    break;
                default: continue;
            }
            if (!string.IsNullOrEmpty(key)) excluded.Add(key);
        }
        giveUpHead = HeadOn && !f.PreviewDropHead && !headOn;
        return excluded;
    }

    // What a SideNone halt leaves in the failure memory (SideNone: FloorSeconds, then until the ring around the cell the run stood on and
    // the chosen side's last cell changes). Another's run: the exit it went through (the gate cell at the end of the run's key). The rules' own exploration
    // (mine): the side picked is what ended — the exit picked last for it (picked: the commit's key, or the one a self-recovery step
    // let go earlier in the same look; an exit question answered on the way) noted and the head held given up; the run's own gate
    // is not noted, it may be the way out of the space that side is in. When nothing was answered on the way (picked is the run's
    // gate) the head given up remembers the side, and the gate is noted only when no head is held. Returns what was done for the
    // pick's reason ("" nothing)
    string SideNoneOut(string runKey, bool mine, string picked, (int x, int y) at, (int x, int y)? sideEnd, float now, MoveRunParams P)
    {
        string key = SideNoneExit(runKey, mine, picked, HeadOn);
        if (key != null) NoteWay(PlaceOf(key), WayReason.SideNone, "", SideEv(now, at, sideEnd), HaltWords(MoveHalt.SideNone), now);
        string did = key != null ? $"출구 '{key}'을(를) 뺌(둘레가 바뀌면 다시 봄)" : "";
        if (mine && HeadOn)
        {
            did += (did != "" ? ", " : "") + $"그쪽 갈래 끝({HeadX:F0},{HeadY:F0})을 포기(둘레가 바뀌면 다시 봄)";
            DropHead(HaltWords(MoveHalt.SideNone), now, true, P, WayReason.SideNone);
        }
        return did;
    }

    public static string HaltWords(MoveHalt h) => ExitOutcomes.ShortWord(h);

    // What a held halt leaves in the memory, at the look after it (the place the halt note always had: before
    // the next exit is picked). The leave-outs and give-ups count from this look. An old halt (HeldEndMaxSeconds from when it
    // halted) is dropped — except a SideNone while the body is still near where it halted (Near: HeldEndDigTiles or the same
    // space); digging first is set only near it. late: this look comes back from time away (or a gap between looks): a note says so
    string EndNote(HeldEnd h, float now, bool dest, bool follow, bool blockFollowPreferDig, bool late, MoveRunFacts f, MoveRunParams P, MoveRunPick pick)
    {
        var e = h.E; var h0 = e.Halt;
        bool near = Near(f, e.At.x, e.At.y, e.Room, P);
        bool noSidePreferDig = dest || blockFollowPreferDig;
        var done = new EndDone { Kind = h0, Mine = h.Mine, Late = late, HaltId = e.HaltId, Age = now - e.Time };
        pick.EndsDone.Add(done);
        if (DropOldEnd(e, now, near, P)) { done.Dropped = true; return ""; }
        string tail = late ? " (멈춘 뒤 자리 비움을 지나 늦게 처리)" : "";
        if (!h.Mine)
        {
            // another's run (only SideNone is held): the exit it went through left out; digging first in the exploration step, near it
            string sd = SideNoneOut(e.RunKey, false, "", e.At, e.SideEnd, now, P);
            done.ExitOut = RunExitKey(e.RunKey) ?? "";
            if (!noSidePreferDig && near) { PreferDig = true; done.DigFirst = true; }
            if (!noSidePreferDig && !near) done.DigFirstSkippedFar = true;
            if (sd == "" && noSidePreferDig) return "";
            return $" [고른 쪽이 막다른 곳에서 멈춘 걸음({e.HaltId}){(sd != "" ? ": " + sd : "")}{(!noSidePreferDig ? near ? " — 파기를 먼저 봄" : " — 멀어져 파기 먼저는 안 봄" : "")}]{tail}";
        }
        string key = h.Picked, did;
        Halts++; string hn = h0.ToString(); ByHalt[hn] = ByHalt.TryGetValue(hn, out int n) ? n + 1 : 1;
        pick.Halt = hn;
        switch (h0)
        {
            case MoveHalt.Gone: case MoveHalt.ArrivedNothing: case MoveHalt.Relost:
            {
                var rec = NoteWay(PlaceOf(key), h0 == MoveHalt.Gone ? WayReason.ExitGone : h0 == MoveHalt.ArrivedNothing ? WayReason.ArrivedNothing : WayReason.Relost, "", null, HaltWords(h0), now);
                float sec = rec != null ? Way.Cap(rec) : 0f;
                did = $"출구 '{key}'을(를) {sec:F0}초 뺌"; done.ExitOut = key; done.ExitOutSeconds = sec;
                break;
            }
            case MoveHalt.NavFail:
                did = FailedWalk(key, now, P, near && !blockFollowPreferDig, done);
                break;
            case MoveHalt.Lost:
                // the first: looked at again from the cell stood on (the wiring makes the analysis anew for a run that stands; a
                // late one: from the cell stood on now); again within LostAgainSeconds of the halt before: like a failed walk
                if (e.Time - _lostAt <= P.LostAgainSeconds) did = "또 자리를 확인 못 함 — " + FailedWalk(key, now, P, near && !blockFollowPreferDig, done);
                else did = late ? "지금 선 칸에서 고름" : "선 자리에서 다시 살펴 고름";
                _lostAt = e.Time;
                break;
            case MoveHalt.DarkEdge: case MoveHalt.DarkWay:
                if (HeadOn) { did = $"그쪽 갈래 끝({HeadX:F0},{HeadY:F0})을 포기(둘레가 바뀌면 다시 봄)"; done.HeadGivenUp = (HeadX, HeadY); done.HeadSeconds = 0f; DropHead(HaltWords(h0), now, true, P, WayReason.DarkEnd); }
                else { NoteWay(PlaceOf(key), WayReason.DarkEnd, "", SideEv(now, e.At, e.SideEnd), HaltWords(h0), now); did = $"출구 '{key}'을(를) 뺌(둘레가 바뀌면 다시 봄)"; done.ExitOut = key; }
                break;
            case MoveHalt.SideNone:
                if (HeadOn) { done.HeadGivenUp = (HeadX, HeadY); done.HeadSeconds = 0f; }
                did = SideNoneOut(e.RunKey, true, key, e.At, e.SideEnd, now, P);
                // the side picked ended with no way on: in the exploration step digging is looked at first — near where it ended
                if (!noSidePreferDig && near) { PreferDig = true; done.DigFirst = true; did += ", 고른 쪽이 막다른 곳이라 파기를 먼저 봄"; }
                else if (!noSidePreferDig) { done.DigFirstSkippedFar = true; did += ", 멀어져 파기 먼저는 안 봄"; }
                break;
            case MoveHalt.Loop: case MoveHalt.DeadEnd:
            {
                // the way layer noted it when it halted (its time starts here); not noted there: noted now
                var rec = e.WayId >= 0 ? Way.ById(e.WayId) : null;
                if (rec != null) Way.Touch(rec.Id, now); else rec = WayNotes.NoteHalt(Way, e, NowAt(now), _actNow, key);
                float sec = rec != null && !float.IsPositiveInfinity(Way.Cap(rec)) ? Way.Cap(rec) : 0f;
                done.ExitOut = key; done.ExitOutSeconds = sec;
                done.WayBackOut = rec != null && AIWayMemory.Directional(rec.Reason) && rec.Place.Mouth != null && Array.Exists(rec.Place.Mouth, m => m.dir >= 0);
                did = sec > 0f ? $"출구 '{key}'을(를) {sec:F0}초 빼고 온 쪽으로 되돌아 나감" : $"출구 '{key}'을(를) 빼고(둘레가 바뀌면 다시 봄) 온 쪽으로 되돌아 나감";
                break;
            }
            default:   // SideMany, Fork: nothing is remembered — the ways on are picked among
                did = "갈래 가운데 다시 고름";
                break;
        }
        if (CommitRunKey == e.RunKey) ClearCommit();
        return $" [멈춤({HaltWords(h0)}): {did}]{tail}";
    }
    // digOk: digging first may be set (the body near where the walk failed)
    string FailedWalk(string key, float now, MoveRunParams P, bool digOk, EndDone done)
    {
        var rec = NoteWay(PlaceOf(key), WayReason.NavFailed, "", null, WalkHaltWords.NavFailShort, now);
        float sec = rec != null ? Way.Cap(rec) : 0f;
        done.ExitOut = key; done.ExitOutSeconds = sec;
        if (HeadOn) { done.HeadGivenUp = (HeadX, HeadY); done.HeadSeconds = P.HeadDropSeconds; }
        DropHead("탐험 이동이 실패함", now, true, P);
        if (key == _navKey) _navN++; else { _navKey = key; _navN = 1; }
        bool dig = _navN >= P.NavFailDig;
        if (dig && digOk) { PreferDig = true; done.DigFirst = true; }
        if (dig && !digOk) done.DigFirstSkippedFar = true;
        return $"출구 '{key}'을(를) {sec:F0}초 빼고 갈래는 {P.HeadDropSeconds:F0}초 포기{(dig ? digOk ? $", 같은 출구에서 {_navN}번째라 파기를 먼저 봄" : $", 같은 출구에서 {_navN}번째지만 멀어져 파기 먼저는 안 봄" : "")}";
    }

    public MoveRunPick Decide(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P)
        => Decide(rows, f, P, mutate: true);

    public MoveRunPick Decide(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P, bool mutate)
    {
        if (!mutate) return PreviewBoundary(rows, f, P);
        var pick = Pick1(rows, f, P, new MoveRunPick { Seed = Seed });
        if (f.MoveTacticInFlight || pick.Tier == "warp") return pick;
        float now = f.Now;
        bool tacticReplan = f.ActiveMoveTacticBlock == MoveTacticBlock.ReplanUpper;
        bool tacticFuseReplan = tacticReplan && f.MoveTacticFuseReplan;
        // upward only when the rules cannot go on by themselves — nothing to pick, or the self-recovery is used up (also: no
        // new cell for GlobalStallSeconds) — as facts, at most once per ReplanGapSeconds (설계 2-0, 2-4-1)
        bool usedUp = StallSteps > P.MaxSelfSteps;
        // 실기 2 점검표 44: stops in a row that nothing was said upward for (MoveRunParams.StopChainSeconds) — the rules do not get out by themselves
        bool chain = StopChainDue(now, P);
        bool follow = !f.WorkApproach && f.Step == GoalKind.Follow;
        bool dest = IsDest(f.Step) || f.WorkApproach || (follow && pick.DestState != null);
        bool hasDest = f.HasDest;
        float destX = f.DestX, destY = f.DestY;
        string destLabel = f.DestLabel;
        string sw = IsDest(f.Step) ? StepWord(f.Step) : f.WorkApproach ? "가기" : StepWord(f.Step);
        if (dest && pick.DestState != null)
        {
            pick.DestState.Explores = DestExplores;
            pick.DestState.Digs = DestDigs;
            pick.DestState.DistNow = hasDest ? Tiles(f.X, f.Y, destX, destY) : -1f;
            if (!pick.DestState.Fence.Active && P.DriftTiles > 0f && _nearLine >= 0f)
                pick.DestState.Fence = new DestFence(true, _nearLine, _lineNow, P.DriftTiles, 0);
        }
        // Work destination approach consumes intermediate notices locally and reports exhaustion without replan cooldown.
        if (f.WorkApproach)
        {
            if (_driftSay) _driftSay = false;
            if (Way != null && Way.HasSay) Way.TakeSay();
            _chainN = 0;
            if (f.Partial || f.ReplanPending)
            {
                pick.Replan = false;
                return pick;
            }
            DestApproachCause cause = (pick.Nothing && !pick.BlindPendingTimedOut) ? DestApproachCause.Nothing
                : pick.DestRestWait ? DestApproachCause.Rest
                : (usedUp || tacticReplan) ? DestApproachCause.Stall
                : DestApproachCause.None;
            if (cause != DestApproachCause.None)
            {
                pick.Replan = true;
                pick.WorkCause = cause;
                if (tacticReplan) pick.MoveTacticReplan = true;
                if (tacticFuseReplan) pick.MoveTacticFuseReplan = true;
                string where = f.DestLabel != "" ? f.DestLabel : f.HasDest ? $"({f.DestX:F0},{f.DestY:F0})" : "목적지";
                string far = f.HasDest ? $" 지금 목적지에서 {Tiles(f.X, f.Y, f.DestX, f.DestY):F0}칸." : "";
                string rest = pick.DestRest != "" ? $" 아는 길 {pick.DestRest}은(는) 잠시 뺀 것." : "";
                string restPlace = cause == DestApproachCause.Rest ? WayNotes.PlaceSay(pick.DestRestKey, null) : "";
                string restDetail = cause == DestApproachCause.Rest && TryGetDefer(pick.DestRestKey, now, out var rex)
                    ? $"{rex.Why}, {Math.Max(0f, rex.Until - now):F0}초 남음"
                    : pick.DestRest;
                string head;
                if (cause == DestApproachCause.Nothing)
                {
                    head = DestStateWords.ReplanHead(sw, where, pick.DestState, far, restPlace, restDetail)
                        .Replace("쉼이 끝날 때까지 대기", "접근을 중단");
                }
                else if (cause == DestApproachCause.Rest)
                {
                    head = $"{sw}: {where}로 가는 길이 실패해 잠시 쉬는 중({restDetail}) — 다른 접근 후보가 없어 중단.{far}";
                }
                else
                {
                    string heldWay = pick.DestState != null && pick.DestState.Kind == DestStateKind.Held
                        ? $" {DestStateWords.HeldWay(pick.DestState)} 길은 한도 {P.BreakMaxWalls}개를 넘어 미루는 중."
                        : "";
                    head = $"{sw}: {where} 쪽으로 진척 없이 {now - _newAt:F0}초.{rest}{heldWay} 목적지 쪽 탐험 {DestExplores}번, 파기 {DestDigs}번 해 봄.{far}";
                }
                if ((P.DigBlindMaxWalls > 0 || P.DigBlindMaxFills > 0) && (pick.Nothing || usedUp))
                    head += $" 못 본 곳 파기 {BlindDigs}번 해 봄{(f.BlindNote != "" ? "(" + f.BlindNote + ")" : "")}."
                        + (MoveBlindRules.RoundOver(f.BlindRoundFor) ? $" 못 본 곳 끝을 다 보기 전에 상한 기다림 넘김({(int)MoveBlindRules.RoundWaitSeconds}초)." : "");
                if (_destT)
                {
                    string past = WayNotes.FactLine(Way.Facts(WayPlace.Tile(_destTX, _destTY), NowAt(now)), Unix(now));
                    bool judgedNoPath = pick.Nothing && !pick.BlindPendingTimedOut && !pick.DestRowExcluded && pick.DestState != null && pick.DestState.Kind == DestStateKind.NoWay && f.DestJudged;
                    if (judgedNoPath)
                    {
                        var me = NowAt(now); var ev = WayRing.Of(me, new[] { (_destTX, _destTY) }, Way.P.DestRing, false);
                        ev.From = me.Body; ev.FromKnown = WayNowAt.BodyKnown(me); ev.FromRoom = me.Room; ev.InRange = true; ev.Tool = Way.SeeTool(me.Tool);
                        var path = NoteWay(WayPlace.Tile(_destTX, _destTY), WayReason.NoPath, "", ev, "아는 길 없음", now);
                        pick.NoPathJudged = true;
                        if (path != null && path.Id > 0) pick.WorkWay = (path.Id, path.Place.X, path.Place.Y);
                    }
                    if (past != "") head += $" 이 목적지 지난 실패: {past}.";
                    if (judgedNoPath) head += " " + AIFacilityNoPath.JudgedLine;
                }
                int leftN = ExcludedCount(now) + pick.MemSkips.Count;
                pick.ReplanReason = head + $" 스스로 바꿔 본 횟수 {StallSteps}(한도 {P.MaxSelfSteps}), 잠시 뺀 것 {leftN}개{(leftN > 0 ? ": " + LeftOutText(now, pick) : "")}.{pick.Notes}";
            }
            return pick;
        }
        // 2-8: a second deferral is said upward at once (the leave-out alone would only wait)
        bool deferSay = Way.HasSay;
        bool driftSay = _driftSay && dest;
        bool destRestSay = dest && pick.DestRestWait && _destRestGate.ShouldNotify(pick.DestRestKey, pick.DestRestUntil);
        bool hostAfkAlready = f.NotifiedHostStillSince >= 0f && Math.Abs(f.NotifiedHostStillSince - f.HostStillSince) <= 0.01f;
        bool hostAfkSay = follow && f.HostKnown && !f.HostIsAi && f.HostNear && !pick.FollowDangerWait
            && f.HostStillSince >= 0f && f.HostStillSeconds >= HostStillTracker.FollowNotifySeconds
            && !hostAfkAlready;
        string followReasonKind = "";
        string followHead = "";
        if (follow)
        {
            string hWhere = (f.HostLabel != "" ? f.HostLabel + " " : "") + $"({f.HostX:F0},{f.HostY:F0})";
            string whoWord = f.HostIsAi ? "동료" : "호스트";
            if (!f.HostKnown && !f.HostAlive && f.HostLabel != "")
            {
                followReasonKind = "down";
                followHead = $"따라가기: {whoWord} {f.HostLabel}이(가) 쓰러져 따라갈 수 없음.";
            }
            else if (!f.HostKnown)
            {
                followReasonKind = "unknown";
                followHead = $"따라가기: {whoWord} 위치를 알 수 없음(화면에 없고 마지막 위치 없음).";
            }
            else if (pick.Nothing && pick.BlindPendingTimedOut)
            {
                followReasonKind = "blind_timeout";
                followHead = $"따라가기: {whoWord} {hWhere} 쪽으로 못 본 곳 파기 탐색 대기가 상한({P.BlindPendingMaxWaitSeconds:F0}초)을 넘어 보고함.";
            }
            else if (pick.Nothing)
            {
                followReasonKind = f.HostVisible ? "visible_blocked" : "no_way";
                followHead = f.HostVisible
                    ? $"따라가기: 화면의 {whoWord} {hWhere} 쪽으로 갈 길·막힘 제거 후보 없음."
                    : $"따라가기: {whoWord} {hWhere} 쪽으로 갈 길·막힘 제거·탐색 후보 없음.";
            }
            else if (usedUp)
            {
                followReasonKind = "stall";
                followHead = $"따라가기: {whoWord} {hWhere} 쪽으로 진척 없이 {now - _newAt:F0}초.";
            }
            else if (chain)
            {
                followReasonKind = "chain";
                followHead = $"따라가기: 서서 기다리기만 하는 탐색을 {_chainN}번 멈춤(첫 멈춤 뒤 {now - _chainFirst:F0}초).";
            }
            else if (driftSay)
            {
                followReasonKind = "drift";
                followHead = $"따라가기: {whoWord} {hWhere}에서 멀어짐 — 가장 가까웠던 {_nearLine:F0}칸에서 지금 {_lineNow:F0}칸(상한 +{P.DriftTiles:F0}). 목적지 쪽 탐험 {DestExplores}번, 파기 {DestDigs}번 해 봄.";
            }
            else if (destRestSay)
            {
                followReasonKind = "dest_rest";
            }
        }
        string followReportKey = follow && followReasonKind != "" ? $"{f.HostKey}|{followReasonKind}" : "";
        bool followSuppressed = follow && !deferSay && !hostAfkSay && followReportKey != "" && _followReportedKey == followReportKey;
        bool mayAskUpward = tacticFuseReplan
            ? (!f.ReplanPending && (!_fuseReplanSent || now - LastReplanAt >= P.ReplanGapSeconds))
            : MayAskUpward(f, P);
        if (!pick.FollowDangerWait && !followSuppressed && (tacticReplan || hostAfkSay || pick.Nothing || usedUp || chain || deferSay || driftSay || destRestSay) && mayAskUpward)
        {
            int chainN = _chainN; float chainFor = now - _chainFirst;
            _replanPrevAt = LastReplanAt; _replanPendingApply = true;
            pick.Replan = true; LastReplanAt = now; Replans++; _chainN = 0;
            if (tacticReplan) pick.MoveTacticReplan = true;
            if (tacticFuseReplan)
            {
                pick.MoveTacticFuseReplan = true;
                _fuseReplanPrevSent = _fuseReplanSent;
                _fuseReplanPendingApply = true;
                _fuseReplanSent = true;
            }
            if (follow && !deferSay && !hostAfkSay && followReportKey != "") pick.FollowReportKey = followReportKey;
            if (hostAfkSay && !deferSay) { pick.HostAfkNotify = true; pick.HostAfkStillSince = f.HostStillSince; }
            if (_driftSay) { _driftSay = false; DriftSays++; }
            string where = destLabel != "" ? destLabel : hasDest ? $"({destX:F0},{destY:F0})" : "목적지";
            string far = hasDest ? $" 지금 목적지에서 {Tiles(f.X, f.Y, destX, destY):F0}칸." : "";
            string rest = pick.DestRest != "" ? $" 아는 길 {pick.DestRest}은(는) 잠시 뺀 것." : "";
            bool destRestHead = dest && destRestSay && !deferSay && !driftSay && !pick.Nothing && !usedUp && !chain;
            string restPlace = destRestHead ? WayNotes.PlaceSay(pick.DestRestKey, null) : "";
            string restDetail = destRestHead && TryGetDefer(pick.DestRestKey, now, out var rex) ? $"{rex.Why}, {Math.Max(0f, rex.Until - now):F0}초 남음" : pick.DestRest;
            bool destRestInBody = destRestHead || (dest && usedUp && !deferSay && !driftSay && !pick.Nothing && rest != "");
            if (destRestSay && destRestInBody) _destRestGate.MarkNotified(pick.DestRestKey, pick.DestRestUntil);
            string deferSayText = "";
            if (deferSay)
            {
                var fp = f.FightSpotParams ?? FightSpotParams.Default;
                deferSayText = Way.TakeSayForGoal(f.Step, f.WorkApproach, follow ? f.HostKnown : f.HasDest,
                    follow ? f.HostX : f.DestX, follow ? f.HostY : f.DestY,
                    Way.LastGate, now, fp, out int saySpotId, out bool sayAvoided, f.FollowFledIgnore);
                pick.SaySpotId = sayAvoided ? saySpotId : -1;
            }
            string head = deferSay ? $"{sw}: {deferSayText}.{far}"
                : hostAfkSay ? $"따라가기: 호스트{(f.HostLabel != "" ? " " + f.HostLabel : "")}이(가) 약 {(int)Math.Floor(f.HostStillSeconds)}초째 움직이지 않고 멈춰 있음(자리 비움 가능성) — 따라가기를 이어 갈지 다른 일로 전환할지 스스로 판단 가능."
                : follow && followHead != "" ? followHead
                : driftSay && !pick.Nothing && !usedUp && !chain ? $"{sw}: {where}에서 멀어짐 — 가장 가까웠던 {_nearLine:F0}칸에서 지금 {_lineNow:F0}칸(상한 +{P.DriftTiles:F0}). 목적지 쪽 탐험 {DestExplores}번, 파기 {DestDigs}번 해 봄."
                : dest && pick.Nothing ? DestStateWords.ReplanHead(sw, where, pick.DestState, far, restPlace, restDetail)
                : dest && usedUp ? $"{sw}: {where} 쪽으로 진척 없이 {now - _newAt:F0}초.{rest}{(pick.DestState != null && pick.DestState.Kind == DestStateKind.Held ? $" {DestStateWords.HeldWay(pick.DestState)} 길은 한도 {P.BreakMaxWalls}개를 넘어 미루는 중." : "")} 목적지 쪽 탐험 {DestExplores}번, 파기 {DestDigs}번 해 봄.{far}"
                : destRestHead ? DestStateWords.ReplanHead(sw, where, pick.DestState, far, restPlace, restDetail)
                : tacticReplan && !pick.Nothing && !usedUp && !chain
                ? (dest
                    ? $"{sw}: 이동 경계 판정으로 상위 재판단 인계({where}{far}).{(pick.DestState != null && pick.DestState.Way.HasValue ? $" 현재 경로 {DestStateWords.HeldWay(pick.DestState)}." : "")}"
                    : $"탐험: 이동 경계 판정으로 상위 재판단 인계(걸어서 갈 새 곳 {(pick.WalkNew ? "있음" : "없음")}, {DigRange}파서 갈 새 곳 {(pick.DigNew ? "있음" : "없음")}, 가 본 출구 {pick.NKnown}개).")
                : pick.Nothing
                ? $"탐험: 본 땅 둘레에 걸어서 갈 새 곳 {(pick.WalkNew ? "있음" : "없음")}, {DigRange}파서 갈 새 곳 {(pick.DigNew ? "있음" : "없음")}, 가 본 출구 {pick.NKnown}개를 {KnownExitPicks}번 다녀옴(한도 {P.KnownExitTries}).{(pick.FarZoneShut ? " 걸어서 닿는 먼 새 땅은 위험 구역에 막힘." : pick.FarZero ? " 걸어서 닿는 먼 새 땅도 없음." : "")}"
                : usedUp ? $"탐험: 새로 본 칸 없이 {now - _newAt:F0}초. 걸어서 갈 새 곳 {(pick.WalkNew ? "있음" : "없음")}, {DigRange}파서 갈 새 곳 {(pick.DigNew ? "있음" : "없음")}, 가 본 출구 {pick.NKnown}개."
                : $"탐험: 서서 기다리기만 하는 탐색을 {chainN}번 멈춤(첫 멈춤 뒤 {chainFor:F0}초, 그동안 위쪽 알림 없이 다시 고르기만 함). 새로 본 칸 없이 {now - _newAt:F0}초, 걸어서 갈 새 곳 {(pick.WalkNew ? "있음" : "없음")}, 파서 갈 새 곳 {(pick.DigNew ? "있음" : "없음")}, 가 본 출구 {pick.NKnown}개.";
            // Blind dig summary when nothing can be picked or no progress was made.
            if ((P.DigBlindMaxWalls > 0 || P.DigBlindMaxFills > 0) && (pick.Nothing || usedUp) && (dest || (follow && f.HostKnown) || f.Step == GoalKind.Explore)) head += $" 못 본 곳 파기 {BlindDigs}번 해 봄{(f.BlindNote != "" ? "(" + f.BlindNote + ")" : "")}."
                + (MoveBlindRules.RoundOver(f.BlindRoundFor) ? $" 못 본 곳 끝을 다 보기 전에 상한 기다림 넘김({(int)MoveBlindRules.RoundWaitSeconds}초)." : "");
            if (driftSay && (deferSay || pick.Nothing || usedUp || chain)) head += $" 목적지에서 가장 가까웠던 {_nearLine:F0}칸에서 지금 {_lineNow:F0}칸으로 멀어짐(상한 +{P.DriftTiles:F0}).";
            if (dest && !follow && _destT)
            {
                string past = WayNotes.FactLine(Way.Facts(WayPlace.Tile(_destTX, _destTY), NowAt(now)), Unix(now));
                bool judgedNoPath = pick.Nothing && !pick.BlindPendingTimedOut && !pick.DestRowExcluded && pick.DestState != null && pick.DestState.Kind == DestStateKind.NoWay && f.DestJudged;
                if (judgedNoPath)
                {
                    var me = NowAt(now); var ev = WayRing.Of(me, new[] { (_destTX, _destTY) }, Way.P.DestRing, false);
                    ev.From = me.Body; ev.FromKnown = WayNowAt.BodyKnown(me); ev.FromRoom = me.Room; ev.InRange = true; ev.Tool = Way.SeeTool(me.Tool);
                    NoteWay(WayPlace.Tile(_destTX, _destTY), WayReason.NoPath, "", ev, "아는 길 없음", now);
                    pick.NoPathJudged = true;
                }
                if (past != "") head += $" 이 목적지 지난 실패: {past}.";
                if (judgedNoPath) head += " " + AIFacilityNoPath.JudgedLine;
            }
            int leftN = ExcludedCount(now) + pick.MemSkips.Count;
            pick.ReplanReason = head + $" 스스로 바꿔 본 횟수 {StallSteps}(한도 {P.MaxSelfSteps}), 잠시 뺀 것 {leftN}개{(leftN > 0 ? ": " + LeftOutText(now, pick) : "")}.{pick.Notes}"
                + $" 스크립트는 답을 기다리는 동안 {(pick.Index >= 0 ? "'" + pick.Rule + "'(으)로 움직임" : "서 있음")}.";
        }
        return pick;
    }

    static bool FollowBossHold(MoveRunFacts f) => f.HostHuntBoss
        && ((!f.HostHuntAssistAllowed && (f.HostHuntSafeStand || string.IsNullOrEmpty(f.HostHuntStandKey)))
            || (f.HostHuntMobile && f.HostHuntWaiting && f.HostHuntSafeStand));

    bool HostChanged(MoveRunFacts f) => f.HostKnown && !string.IsNullOrEmpty(f.HostKey)
        && _lastHostKey != "" && _lastHostKey != f.HostKey;

    // Only scalar progress baselines are updated here, so a preview can use a shallow copy.
    (bool progressed, bool saw, bool followCloser, bool followGotCloser, float followLineNow) ObserveProgress(
        IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P, bool dest, bool follow, bool huntWait, FarMoveFacts far)
    {
        float now = f.Now;
        bool saw = _has && f.SeenCells >= 0 && _seen >= 0 && f.SeenCells > _seen;
        bool closer = dest && DestCloser(f, rows, P) && _has;
        bool followCloser = false;
        bool followGotCloser = false;
        float followLineNow = -1f;
        if (follow)
        {
            if (f.HostNear && !f.NeedsBoatDisembark)
            {
                followCloser = true;
                _progressAt = now; _newAt = now; StallSteps = 0; PreferDig = false; KnownExitPicks = 0;
                _followNearLine = -1f; _followAnchorLine = -1f;
            }
            else if (f.HostKnown)
            {
                followLineNow = Tiles(f.X, f.Y, f.HostX, f.HostY);
                if (_followNearLine < 0f) _followNearLine = followLineNow;
                if (_followAnchorLine < 0f) _followAnchorLine = followLineNow;
                if (_has)
                {
                    followCloser = FollowProgress(_ax, _ay, _followAnchorLine, _followNearLine,
                        f.X, f.Y, f.HostX, f.HostY, true, false, P, out followGotCloser, out _);
                }
            }
            else
            {
                _followNearLine = -1f; _followAnchorLine = -1f;
            }
        }
        bool farCloser = false;
        if (far == null || far.WalkLeft < 0 || !IsFarKey(f.RunningKey)) _farLeftKey = "";
        else if (_farLeftKey != f.RunningKey) { _farLeftKey = f.RunningKey; _farLeft = far.WalkLeft; }
        else if (far.WalkLeft < _farLeft - P.FarGainTiles) { _farLeft = far.WalkLeft; farCloser = _has; }
        return (saw || closer || followCloser || huntWait || farCloser, saw, followCloser, followGotCloser, followLineNow);
    }

    int PreviewKnownExitPicks(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P, bool dest, bool follow)
    {
        if (KnownExitPicks < P.KnownExitTries) return KnownExitPicks;
        var view = (MoveRunState)MemberwiseClone();
        if ((_away || f.Now - LastDecisionAt > P.AwaySeconds) && f.RunningKey != CommitRunKey) view._has = false;
        if (_away) { view._ax = f.X; view._ay = f.Y; }
        if (follow)
        {
            if (_away || HostChanged(f)) view._followNearLine = view._followAnchorLine = -1f;
            view.ResetFollowTargetBaselines(f, P);
        }
        bool huntWait = HasHuntIntentionalWait(f, rows) || (follow && FollowBossHold(f));
        var far = f.Step == GoalKind.Explore && !f.WorkApproach ? f.Far : null;
        return view.ObserveProgress(rows, f, P, dest, follow, huntWait, far).progressed ? 0 : KnownExitPicks;
    }

    MoveRunPick Pick1(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P, MoveRunPick pick)
    {
        float now = f.Now;
        float prevBlindWait = _away ? -1f : _blindWaitSince;
        _blindWaitSince = -1f;
        // the failure memory of this look: the member's (kept for the ends between looks), what is known, the destination
        WayLook(f);
        bool follow = !f.WorkApproach && f.Step == GoalKind.Follow;
        f.FollowFledIgnore = follow && Way.UpdateFollowCloseIgnore(f.GoalRev, f.HostKey, f.HostKnown, f.X, f.Y, f.HostX, f.HostY);
        PruneHazardHits(now, f.X, f.Y);
        if (f.ActiveMoveTacticBlock == MoveTacticBlock.BreachFloor && !string.IsNullOrEmpty(f.MoveTacticBouncedKey)
            && TryGetDefer(f.MoveTacticBouncedKey, now, out var breachDef) && breachDef.Kind == DeferKind.HazardExit)
        {
            ReleaseDefer(f.MoveTacticBouncedKey);
        }
        if (f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry)
        {
            f.RelaxDetourDry = true;
            if (!SameDryActivation(f))
            {
                _wasDetourDry = true;
                _detourDryAppliedStart = f.MoveTacticBlockStartedAt;
                ClearWanderHistory();
            }
        }
        else
        {
            _wasDetourDry = false;
            _detourDryAppliedStart = -1f;
        }
        if (f.ActiveMoveTacticBlock == MoveTacticBlock.SkipExit && !string.IsNullOrEmpty(f.MoveTacticBouncedKey))
        {
            bool sameActivation = _skipExitAppliedKey == f.MoveTacticBouncedKey
                && (f.MoveTacticBlockStartedAt < 0f || Math.Abs(_skipExitAppliedStart - f.MoveTacticBlockStartedAt) < 0.01f);
            if (!sameActivation)
            {
                float baseAt = f.MoveTacticBlockStartedAt >= 0f ? f.MoveTacticBlockStartedAt : now;
                _skipExitAppliedKey = f.MoveTacticBouncedKey;
                _skipExitAppliedStart = baseAt;
                Defer(f.MoveTacticBouncedKey, baseAt + AIMoveTactic.SkipExitDeferSeconds, DeferKind.HazardExit, "위험 바닥 비킴 출구 건너뜀");
            }
        }
        else
        {
            _skipExitAppliedKey = "";
            _skipExitAppliedStart = -1f;
        }
        bool followDest = follow && f.HostKnown && !f.HostNear && (!f.HostVisible || FollowVisibleNeedsDest(rows, f, now, P));
        bool dest = IsDest(f.Step) || f.WorkApproach || followDest;
        bool hasDest = f.HasDest;
        float destX = f.DestX, destY = f.DestY;
        string destLabel = f.DestLabel;
        string sw = IsDest(f.Step) ? StepWord(f.Step) : f.WorkApproach ? "가기" : StepWord(f.Step);
        _actNow = dest || follow ? WayNotes.ActDest : WayNotes.ActExplore;
        _destT = hasDest; if (_destT) { _destTX = Round(destX); _destTY = Round(destY); }
        bool back = _away || now - LastDecisionAt > P.AwaySeconds;
        if (_has && back && f.RunningKey != CommitRunKey) { ClearCommit(); _has = false; }
        if (_away)
        {
            _progressAt = now; _newAt = now; _ax = f.X; _ay = f.Y; ClearWanderHistory();
            _followNearLine = -1f; _followAnchorLine = -1f;
            bool sameDest = follow
                ? Tiles(destX, destY, _nearDX, _nearDY) < HuntDestSwitchTiles
                : Tiles(destX, destY, _nearDX, _nearDY) <= 0.5f;
            if (dest && hasDest && P.DriftTiles > 0f && _nearLine >= 0f && _lineNow >= 0f && sameDest)
            {
                float curLine = Tiles(f.X, f.Y, destX, destY);
                if (curLine > _lineNow + P.ArriveGainTiles && curLine > _nearLine + P.DriftTiles)
                {
                    _nearLine = curLine;
                    _driftOn = false;
                    _driftSay = false;
                }
            }
            if (ReturnNear(f, P)) HoldHeadClock(HeadHoldSeconds(now));
            else DropHead("스크립트가 자리를 비움(싸움·스위치)", now, false, P);
        }
        _away = false; _awaySince = -1f;
        LastDecisionAt = now;
        _lastX = f.X; _lastY = f.Y; _lastRoom = f.Room; _hasLast = true;
        NoteRoom(f.Room);

        if (follow)
        {
            if (HostChanged(f))
            {
                _followNearLine = -1f; _followAnchorLine = -1f;
                _followFailKey = ""; _followWayLostReleasedKey = ""; _followVisibleFails = 0;
            }
            if (f.HostKnown && !string.IsNullOrEmpty(f.HostKey)) _lastHostKey = f.HostKey;
            _lastHostKnown = f.HostKnown; _lastHostVisible = f.HostVisible; _lastHostX = f.HostX; _lastHostY = f.HostY;
            if (_followFailKey != "" && f.HostKnown && f.HostVisible && Tiles(f.HostX, f.HostY, _followFailHX, _followFailHY) >= P.FollowMoveReleaseTiles)
            {
                ReleaseFollowBlock(_followFailKey, now);
                _followFailKey = "";
                _followVisibleFails = 0;
                if (_followReportedKey.EndsWith("|visible_blocked", StringComparison.Ordinal)) _followReportedKey = "";
            }
            if (f.HostKnown && f.HostAlive
                && (_followReportedKey.EndsWith("|unknown", StringComparison.Ordinal) || _followReportedKey.EndsWith("|down", StringComparison.Ordinal)))
                _followReportedKey = "";
            ResetFollowTargetBaselines(f, P);
        }

        bool followBossStandMove = f.FollowBossSafety && !f.HostHuntSafeStand && !string.IsNullOrEmpty(f.HostHuntStandKey);
        bool followBossHold = follow && FollowBossHold(f);
        bool blockFollowPreferDig = follow && (f.HostVisible || f.HostNear || !f.HostKnown || followBossHold || followBossStandMove);

        // ---- progress: explore uses newly seen cells or movement; dest uses distance/plan/walls; follow uses near-wait, distance gain, or anchor-bounded projection
        DestState dst = null;
        if (dest)
        {
            dst = new DestState { Kind = DestStateKind.None, MaxWalls = P.BreakMaxWalls, Why = f.DestWhy ?? "" };
            pick.DestState = dst;
        }
        bool moved = ((!dest && !follow) || followBossStandMove) && _has && Math.Max(Math.Abs(f.X - _ax), Math.Abs(f.Y - _ay)) >= P.MoveTiles;
        var far = f.Step == GoalKind.Explore && !f.WorkApproach ? f.Far : null;
        bool huntWait = HasHuntIntentionalWait(f, rows) || followBossHold;
        var (progressed, saw, followCloser, followGotCloser, followLineNow) = ObserveProgress(rows, f, P, dest, follow, huntWait, far);
        float hpFracPre = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        bool carefulNow = hpFracPre <= P.FleeHpStart ? true : hpFracPre >= P.FleeHpEnd ? false : Careful;
        bool peerGraveWaitActive = PeerGraveWaitLeft(follow, carefulNow, f, now, P) > 0f;
        if (huntWait)
        {
            _progressAt = now; _newAt = now; _ax = f.X; _ay = f.Y; StallSteps = 0; PreferDig = false; KnownExitPicks = 0;
        }
        else if (peerGraveWaitActive)
        {
            _progressAt = now; _newAt = now; _ax = f.X; _ay = f.Y;
        }
        bool watchActive = !peerGraveWaitActive && f.WatchStalled && !blockFollowPreferDig
            && (f.WatchTravelLike || f.Step == GoalKind.Explore || dest || follow);
        if (!_has || moved || progressed)
        {
            if (_has && now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt;
            _progressAt = now; _ax = f.X; _ay = f.Y;
            if (!_has || progressed) _newAt = now;
            if (progressed)
            {
                StallSteps = 0; if (!back) PreferDig = false; KnownExitPicks = 0;
                if (_hasLastPathBounce && now - _lastPathBounceAt >= HazardBounceClearQuietSeconds)
                {
                    _hazardPathHits.Clear();
                    _lastPathBounceAt = -999f;
                    _hasLastPathBounce = false;
                }
                if (follow && (_followReportedKey.EndsWith("|no_way", StringComparison.Ordinal)
                    || _followReportedKey.EndsWith("|blind_timeout", StringComparison.Ordinal)
                    || _followReportedKey.EndsWith("|stall", StringComparison.Ordinal)
                    || _followReportedKey.EndsWith("|chain", StringComparison.Ordinal)
                    || _followReportedKey.EndsWith("|drift", StringComparison.Ordinal)
                    || _followReportedKey.EndsWith("|dest_rest", StringComparison.Ordinal)))
                    _followReportedKey = "";
            }
            if (follow && f.HostKnown && !f.HostNear && followLineNow >= 0f)
            {
                if (!_has)
                {
                    _followAnchorLine = followLineNow;
                    _followNearLine = followLineNow;
                }
                else if (followGotCloser)
                {
                    _followNearLine = followLineNow;
                    _followAnchorLine = Math.Min(_followAnchorLine, followLineNow);
                }
                else if (followCloser || saw)
                {
                    _followAnchorLine = Math.Min(_followAnchorLine, followLineNow);
                    _followNearLine = _followNearLine < 0f ? followLineNow : Math.Min(_followNearLine, followLineNow);
                }
            }
        }
        if (!progressed && watchActive) PreferDig = true;
        _has = true; if (f.SeenCells >= 0) _seen = f.SeenCells;

        // 검수 4 K2: the exploration that runs is the script's own at the start of this look (a step, a watch or a leave-out below may let it go)
        bool ranMine = !string.IsNullOrEmpty(f.RunningKey) && f.RunningKey == CommitRunKey && CommitCat == CatExplore;
        // ---- self-recovery step: the exploration that was picked brought nothing for StallSeconds (or the watch says so)
        string stepNote = dest ? DriftLook(f, P, follow) : "";
        if (!f.MoveTacticInFlight && CommitKey != "" && !peerGraveWaitActive && (CommitCat == CatExplore || CommitCat == CatFar || (CommitCat == CatDest && !huntWait) || (CommitCat == CatFollow && !f.HostNear))
            && (now - _progressAt >= P.StallSeconds || !progressed && f.WatchStalled && now - LastStepAt >= P.StallSeconds)
            && now - LastStepAt >= P.StallStepGapSeconds && now - CommitAt >= P.MinHoldSeconds && now - _newAt < P.GlobalStallSeconds)
        {
            StallSteps++; LastStepAt = now;
            if (now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt;
            stepNote = $" [자체 복구 {StallSteps}단계: '{CommitKey}'을(를) {now - _progressAt:F0}초 진척 없어 {P.StallExcludeSeconds:F0}초 뺌{(f.WatchStalled ? ", 무진척 감시" : "")}]";
            _progressAt = now; _ax = f.X; _ay = f.Y;
            // no progress: noted at its place (the destination walk: at the destination, and rested within the step)
            if (CommitCat == CatDest) { Defer(CommitKey, now + P.StallExcludeSeconds, DeferKind.Stall, "진척 없음"); if (_destT) NoteWay(WayPlace.Tile(_destTX, _destTY, 0f, false, CommitKey), WayReason.Stall, "", null, "진척 없음", now); }
            else if (CommitCat == CatFollow) Defer(CommitKey, now + P.FollowFailSeconds, DeferKind.FollowFail, "따라가기 진척 없음");
            else NoteWay(PlaceOf(CommitKey), WayReason.Stall, "", null, "진척 없음", now);
            if (!blockFollowPreferDig && (StallSteps >= 3 || watchActive)) PreferDig = true;
            if (CommitCat == CatFar) pick.FarOff = "stall";
            ClearCommit();
        }
        if (!f.MoveTacticInFlight && !(follow && f.HostNear) && !huntWait && !peerGraveWaitActive && now - _newAt >= P.GlobalStallSeconds && StallSteps <= P.MaxSelfSteps) { StallSteps = P.MaxSelfSteps + 1; stepNote += $" [새로 본 칸 없이 {now - _newAt:F0}초: 자체 복구 한도로 봄]"; }

        int cont = -1, wait = -1, stop = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == "continue" && cont < 0) cont = i;
            if (rows[i].Kind == "wait" && wait < 0) wait = i;
            if (rows[i].Kind == "stop_action" && stop < 0) stop = i;
        }
        bool running = !string.IsNullOrEmpty(f.RunningKey);
        // ---- The halts held since the last look leave their memory here, once each, in the order they came
        // (EndNote: the rules' own run's halt by its kind, another's SideNone, an old one dropped)
        if (_ends.Count > 0)
        {
            var held = new List<HeldEnd>(_ends); _ends.Clear();
            foreach (var h in held) stepNote += EndNote(h, now, dest, follow, blockFollowPreferDig, back, f, P, pick);
        }
        if (dest) stepNote += DriftLetGo(f, P, ranMine);   // 사용자 결정 2026-11-15 (MoveRunParams.DriftTiles), after the halt memory
        bool detourDryWanderDetected = false;
        if (!f.MoveTacticInFlight && (f.ActiveMoveTacticBlock == MoveTacticBlock.None || f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry))
        {
            string wanderNote = WanderWatch(now, P, suppressPreferDig: (progressed && !back) || blockFollowPreferDig || f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry);
            if (wanderNote != "")
            {
                stepNote += wanderNote;
                if (f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry)
                    detourDryWanderDetected = true;
            }
        }
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        if (hpFrac <= P.FleeHpStart) Careful = true; else if (hpFrac >= P.FleeHpEnd) Careful = false;
        // a dead-end exit is left out LoopExcludeSeconds; in the danger state a place within DangerTiles of an enemy for
        // AvoidSeconds, a place beside a one-hit enemy at any health (the gather script's handling, kept apart: 설계 3-1)
        int avoided = 0, avoidedHome = 0;
        foreach (var r in rows)
        {
            if (r.Kind == "retreat" || r.Kind == "away" || r.Kind == "eat" || r.Kind == "continue" || r.Kind == "wait" || r.Kind == "stop_action") continue;
            if (r is MoveRunRow fhr && fhr.FollowHost) continue;
            if (DeadEndExit(r)) { Defer(r.ExKey, now + P.LoopExcludeSeconds, DeferKind.ShapeDeadEnd, WalkHaltWords.DeadEndShort); if (r.ExKey == CommitKey) ClearCommit(); continue; }
            bool nearEnemy = RowNearEnemy(r, P);
            if (nearEnemy) { if (LeaveOutNearEnemy(r, now, P.AvoidSeconds)) avoided++; else avoidedHome++; if (r.ExKey == CommitKey) ClearCommit(); }
        }
        bool own = running && f.RunningKey == CommitRunKey && cont >= 0;
        // the fled places' gate (AIWayMemory.Gate: R3's usable foods, the heal still coming; a partial build keeps the last value)
        var moveFp = f.FightSpotParams ?? FightSpotParams.Default;
        bool gate = false;
        if (Way.FledSpots.Count > 0)
        {
            var FP = moveFp;
            Way.ExpireFled(now, FP, Unix(now));
            if (!follow || f.AvoidFled)
            {
                gate = Way.Gate(rows, Usable, f.Hp, f.MaxHp, f.HotPending, f.HotLeft, P, f.Partial, FP, recoveryWait: f.RecoveryWait, hasHealFood: f.HasHealFood ? true : (bool?)null);
                foreach (var fsp in new List<WayFail>(Way.FledSpots))
                    if (now < fsp.Ev.Fled.DeferUntil && !fsp.Ev.Fled.CommitCut
                        && Way.SpotAvoidedForGoal(fsp, f.Step, f.WorkApproach, follow ? f.HostKnown : f.HasDest,
                            follow ? f.HostX : f.DestX, follow ? f.HostY : f.DestY, FP, f.FollowFledIgnore))
                    {
                        fsp.Ev.Fled.CommitCut = true;
                        DeferCommit(now, fsp);
                    }
                int outN = 0; string outWhy = "";
                foreach (var srow in rows) { string sw1 = SpotOut(srow, f, gate, dest, now); if (sw1 != "") { outN++; if (outWhy == "") outWhy = sw1; } }
                if (outN > 0) stepNote += $" [싸운 자리 근처라 뺀 선택지 {outN}개: {outWhy}{(outWhy == "문 닫힘" ? $"(체력 {(int)Math.Round(hpFrac * 100)}%)" : "")}]";
            }
        }
        // 검수 4 K1: a dig whose way breaks an explosive wall is never usable
        int boom = 0; foreach (var r in rows) if (r is MoveRunRow xr && xr.Explosive) boom++;
        if (boom > 0) stepNote += $" [폭발성 벽을 부수는 길이라 뺀 선택지 {boom}개]";
        int others = 0, othersBoom = 0; string othersBoomAt = "";
        foreach (var r in rows)
            if (r is MoveRunRow orr && orr.OthersWalls > 0)
            {
                if (orr.Explosive) { othersBoom++; if (othersBoomAt == "") othersBoomAt = orr.OthersAt; }
                else { others++; if (pick.OthersAt == "") pick.OthersAt = orr.OthersAt; }
            }
        if (pick.OthersAt == "" && othersBoomAt != "") pick.OthersAt = othersBoomAt;
        if (others > 0) stepNote += $" [놓인 벽을 파고 지나간 뒤 메우는 선택지 {others}개: {pick.OthersAt} 등]";
        bool RowWayLost(MoveRow r) => r is MoveRunRow fwr && fwr.WayLost && !(fwr.FollowHost && fwr.Key == _followWayLostReleasedKey);
        bool WalkOnlyBlocked(MoveRow r) => f.DestWalkOnly && r.Kind == "dig" && !r.WalkOnly;
        bool runningNonWalkOnlyDig = f.DestWalkOnly && running && (DestWalkKey(f.RunningKey) || f.RunningKey.StartsWith("follow:", StringComparison.Ordinal)) && !(cont >= 0 && rows[cont].WalkOnly);
        if (runningNonWalkOnlyDig && own) { ClearCommit(); own = false; }
        bool Usable(MoveRow r) => !WalkOnlyBlocked(r) && !(r is MoveRunRow er && er.Explosive) && !RowWayLost(r) && !Excluded(r.ExKey, now) && !(running && r.Key == f.RunningKey) && WayOk(r) && SpotOut(r, f, gate, dest || follow, now) == "";
        bool UsablePeek(MoveRow r) => !WalkOnlyBlocked(r) && !(r is MoveRunRow er && er.Explosive) && !RowWayLost(r) && !Excluded(r.ExKey, now) && !(running && r.Key == f.RunningKey) && !WayAskPeek(r).Skip && SpotOut(r, f, gate, dest || follow, now, readOnly: true) == "";
        // the failure memory, asked once a row (its key and way out) at a look: an exit (its mouth cells and way out) and a dig the code
        // chooses — a live record leaves the row out (kept in MemSkips once a key); the destination walk is a named place (never left
        // out). No other row is asked
        bool WayOk(MoveRow r) => !WayAsk(r).Skip;
        WayVerdict WayAskCore(MoveRow r, bool readOnly)
        {
            bool exit = r.Kind == "explore" || r.Kind == "travel_turn";
            if (!exit && r.Kind != "dig") return default;
            bool named = !exit && r is MoveRunRow nr && nr.Dest;
            if (named && !_destT) return default;
            string k = (named ? "named|" : "") + r.ExKey + (r.Mouth != null && r.Mouth.Length > 0 ? "|" + r.Mouth[0].dir : "");
            if (!_wayAsked.TryGetValue(k, out var v))
            {
                var at = exit ? WayPlace.Exit(r.Mouth ?? new[] { (Round(r.X), Round(r.Y), -1) }, r.ExKey)
                    : named ? WayPlace.Tile(_destTX, _destTY, 0f, false, r.ExKey) : WayPlace.Tile(Round(r.X), Round(r.Y), 0f, r.Blind, r.ExKey);
                v = readOnly ? Way.PeekAsk(named ? WayChooser.Named : WayChooser.Code, at, NowAt(now), RowAsk)
                    : Way.Ask(named ? WayChooser.Named : WayChooser.Code, at, NowAt(now), RowAsk);
                if (!readOnly)
                {
                    _wayAsked[k] = v;
                    if (v.Skip && !pick.MemSkips.Exists(s => s.key == r.ExKey)) pick.MemSkips.Add((r.ExKey, v.Rec, v.ReleaseIn));
                }
            }
            return v;
        }
        WayVerdict WayAsk(MoveRow r) => WayAskCore(r, false);
        WayVerdict WayAskPeek(MoveRow r) => WayAskCore(r, true);
        // 검수 4 K2: while a travel runs the build offers no start rows (AITravel.Compose: only the run's own choices) — 'no
        // walking exit among the rows' then says nothing about the ground. travelRuns: a moving travel (it offers "continue");
        // dropped: it was the script's and this look let its exit go (a self-recovery step, a wander watch, a dead end, an enemy)
        bool travelRuns = cont >= 0 && running && f.RunningKey.StartsWith("travel:", StringComparison.Ordinal);
        bool dropped = travelRuns && ranMine && CommitKey == "";
        bool fenceFallbackActive = false;
        MoveRunPick Take(int i, string rule, string why, string cat, string tier)
        {
            // going back through a fight spot under the gate's top: one usable healing food first (least waste, R3's waste rule not used)
            if ((!follow || (f.AvoidFled && gate)) && (cat == CatExplore || cat == CatFar) && Way.FledSpots.Count > 0 && f.MaxHp > 0 && f.Hp < moveFp.GateHp * f.MaxHp
                && !InRecentEatSettle(f.LastAteAgo, P) && now - LastHealEatAt >= P.HealEatGapSeconds && now - LastEatAt >= P.EatGapSeconds)
            {
                var spot = Way.CrossedFled(f.X, f.Y, rows[i].X, rows[i].Y, now, moveFp, rows[i].Route,
                    f.ExemptNearDest, f.HostX, f.HostY, f.ActiveMoveTacticBlock == MoveTacticBlock.FledPush ? f.MoveTacticFledSpotId : -1)?.Ev.Fled;
                if (spot != null && !spot.AteOnReturn && now >= spot.DeferUntil)
                {
                    var heals = HealFoods(rows, Usable);
                    int eatK = AIWayMemory.EatPick(heals, f.MaxHp - f.Hp, f.HotPending, f.HotLeft, P.HotWaitSeconds);
                    if (eatK >= 0) { spot.AteOnReturn = true; RecordEatCommit(now, true, rows[heals[eatK].row].Key, onRollback: () => spot.AteOnReturn = false); return Take(heals[eatK].row, "M-돌아가기전먹기", $"싸운 자리 ({spot.X:F0},{spot.Y:F0}) 쪽으로 돌아가기 전에 하나 먹음(체력 {f.Hp}/{f.MaxHp})", CatEat, ""); }
                }
            }
            // 커밋 5 (2-5의 5·6): in a goto / home / grave step the exploration rules walk toward the destination
            // 못 본 곳 파기: a dig into ground not seen yet (the build marks it) has its own name and count, in either step
            bool blind = cat == CatExplore && rows[i].Blind;
            if (blind) { rule = "M-못본곳파기"; why += rows[i].HasFill ? " — 못 본 곳으로 파고·메우며 나아감" : " — 못 본 곳으로 벽을 파 들어감"; BlindDigs++; }
            else if (dest && cat == CatExplore)
            {
                if (rule == "M-걸어서새곳" || rule == "M-갈래유지") rule = "M-목적지쪽탐험";
                else if (rule == "M-파서새곳" || rule == "M-파서나감")
                {
                    rule = "M-목적지쪽파기";
                    why += fenceFallbackActive
                        ? " (울타리 밖 우회 파기: 목적지 직선거리 가까운 것 먼저)"
                        : rows[i].HasFill ? " (목적지 방향·파기·메우기 비용 균형 우선)"
                        : " (목적지 방향·파기 비용 균형 우선)";
                }
                if (tier == "dig-new" || tier == "dig-out") DestDigs++; else DestExplores++;
            }
            pick.Index = i; pick.Rule = rule; pick.Why = why + stepNote; pick.Tier = tier;
            if (cat != null)
            {
                var r = rows[i];
                // a dig or a known exit takes over from the head
                if (cat == CatExplore && tier != "walk-new") DropHead("파기·가 본 출구로 바꿈", now, false, P);
                if (cat == CatDest) DropHead("목적지 직접 이동으로 바꿈", now, false, P);
                if (cat == CatFar)
                {
                    DropHead("먼 새 땅으로 떠남", now, false, P);
                    pick.FarExits = new List<(int x, int y)>();
                    foreach (var x in rows) if ((x.Kind == "explore" || x.Kind == "travel_turn") && x.ExitMark == AIExploreJudge.ExitNew) { var ground = RowTarget(x); pick.FarExits.Add((Round(ground.x), Round(ground.y))); }
                }
                // another choice gets its own StallSeconds
                bool same = r.ExKey == CommitKey;
                if (!same && !(cat == CatExplore && _loop.Exists(e => e.k == r.ExKey))) { if (now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt; _progressAt = now; _ax = f.X; _ay = f.Y; }
                NoteExitPick(r.ExKey, now, f.X, f.Y, cat == CatExplore, P);   // the wander watches and the score read this record
                CommitKey = r.ExKey; CommitCat = cat; CommitTier = tier;
                if (!same) { CommitAt = now; _commitEstSec = cat == CatExplore ? r.EstSeconds : -1f; }
                else if (cat == CatExplore && _commitEstSec <= 0f && r.EstSeconds > 0f) _commitEstSec = r.EstSeconds;
                _commitHasT = cat == CatExplore; if (_commitHasT) (_commitTX, _commitTY) = RowTarget(r);
                _commitBlind = blind;
                _commitDigWallMass = r.IsPureWallMass;
                _commitFenceOk = false;
                bool isDestFarRow = cat == CatDest && r is MoveRunRow dfr && dfr.DestFar;
                _commitDestFarFrontier = isDestFarRow && ((MoveRunRow)r).DestFarFrontier;
                if (isDestFarRow)
                {
                    var dfRow = (MoveRunRow)r;
                    _commitHasDestFarGoal = true;
                    _commitDestFarGoalX = f.HasDest ? f.DestX : dfRow.DestFarGoalX;
                    _commitDestFarGoalY = f.HasDest ? f.DestY : dfRow.DestFarGoalY;
                }
                else
                {
                    _commitHasDestFarGoal = false;
                }
                _digWaitSince = -1f;
                CommitRunKey = r.Kind == "travel_turn" ? f.RunningKey : r.Key;
            }
            Count(rule);
            return pick;
        }

        // ---- R1 danger → retreat, R3 / R4 eating: the frame's interrupts
        LastDangerSpotId = -1;
        LastDangerWaitTransient = false;
        var interrupt = Interrupts<MoveRow, MoveRunPick>(rows, f, P, hpFrac, own, cont, Usable, Take, out string noRetreat, out string noFood);
        if (interrupt != null) { if (IsRetreatRule(interrupt.Rule)) DropHead("위급해 물러남", now, false, P); return interrupt; }
        if (!Fleeing && !f.OneHitNear && f.AllowsWarp(rows))
        {
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].WarpUnlock) return Take(i, "M-워프해금", "안전한 미해금 워프 지점에 접근", null, "warp");
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].WarpApproach) return Take(i, "M-워프경유", "워프 경유로 이동 단축", null, "warp");
        }
        if (avoided > 0) noFood += $" 위급 상태라 적 근처 {avoided}곳은 {P.AvoidSeconds:F0}초 뺌.";
        noFood += AvoidedInBaseSay(avoidedHome);

        MoveRunPick DetourDryEnd(string failWhy, string detail)
        {
            ClearCommit();
            pick.DetourDryFailedWhy = failWhy;
            pick.Nothing = false;
            const string endRule = "M-마른우회종료";
            if (running && stop >= 0 && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                return Take(stop, endRule, detail, null, "");
            if (wait >= 0) return Take(wait, endRule, detail, null, "");
            pick.Rule = endRule; pick.Why = detail + stepNote; Count(endRule);
            return pick;
        }

        if (f.ActiveMoveTacticBlock == MoveTacticBlock.HoeFloor)
        {
            if (running && cont >= 0 && f.RunningKey.StartsWith(MoveHoeKeyHead, StringComparison.Ordinal))
                return Take(cont, "M-이동바닥괭이질계속", "앞길의 자연 바닥을 계속 제거", null, "");
            ClearCommit();
            pick.StartMoveHoe = true;
            pick.MoveHoeDest = f.DestinationTile;
            pick.Rule = "M-이동바닥괭이질";
            pick.Why = "안전한 칸에서 앞길의 자연 바닥 제거";
            Count(pick.Rule);
            return pick;
        }
        bool targetOneHit = follow && f.HostKnown && f.HostAlive && f.FollowOneHit(rows);
        bool liveFollowDanger = targetOneHit || (follow && f.HostKnown && f.HostAlive && f.FollowTargetRangedHazard);
        if (!liveFollowDanger && !f.FollowBossSafety && f.ActiveMoveTacticBlock == MoveTacticBlock.FledWait)
        {
            ClearCommit();
            _progressAt = _newAt = now;
            const string rule = "M-도주구역대기", detail = "도주 구역 해제 또는 회복 대기";
            LastDangerWaitTransient = true;
            LastDangerSpotId = f.MoveTacticFledSpotId;
            pick.Nothing = false;
            if (running && stop >= 0 && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                return Take(stop, rule, detail, null, "");
            if (wait >= 0) return Take(wait, rule, detail, null, "");
            pick.Rule = rule; pick.Why = detail; Count(rule);
            return pick;
        }
        if (detourDryWanderDetected)
            return DetourDryEnd("마른 우회 중 맴돌기 감지", $"{sw}: 마른 우회 중 맴돌기가 감지되어 우회를 종료하고 재판단");

        if (!liveFollowDanger && !f.FollowBossSafety && f.MoveTacticInFlight)
        {
            const string waitRule = "M-이동경계판정중";
            const string waitText = "이동 경계 판정 응답을 기다리는 중";
            pick.Nothing = false;
            if (running && stop >= 0 && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                return Take(stop, waitRule, waitText, null, "");
            if (wait >= 0) return Take(wait, waitRule, waitText, null, "");
            pick.Rule = waitRule; pick.Why = waitText + stepNote; Count(waitRule);
            return pick;
        }

        if (!follow)
        {
            if (!f.PeerGraveBusy)
            {
                if (_peerGraveWaitChainSince >= 0f)
                {
                    if (now - _peerGraveWaitChainSince >= 1f)
                        _peerGraveWaitChainCooldownUntil = Math.Max(_peerGraveWaitChainCooldownUntil, now + 10f);
                    _peerGraveWaitChainSince = -1f;
                }
            }
            else if (Careful || f.OneHitNear || f.SelfOpeningOwnGrave)
            {
                _peerGraveWaitChainSince = -1f;
            }
            else
            {
                float waitLeft = PeerGraveWaitLeft(false, Careful, f, now, P);
                if (waitLeft > 0f)
                {
                    if (_peerGraveWaitChainSince < 0f) _peerGraveWaitChainSince = now;
                    pick.PeerGraveWait = true;
                    _progressAt = now;
                    _newAt = now;
                    string who = string.IsNullOrEmpty(f.PeerGraveLabel) ? "동행 동료" : f.PeerGraveLabel;
                    if (running && cont >= 0 && stop >= 0 && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                        return Take(stop, "M-동행무덤대기", $"{who}이(가) 자기 무덤을 여는 동안 잠시 멈춰 기다림", null, "");
                    if (wait >= 0)
                        return Take(wait, "M-동행무덤대기", $"{who}이(가) 자기 무덤을 여는 동안 잠시 멈춰 기다림", null, "");
                    pick.Rule = "M-동행무덤대기";
                    pick.Why = $"{who}이(가) 자기 무덤을 여는 동안 잠시 기다림" + stepNote;
                    Count(pick.Rule);
                    return pick;
                }
                if (_peerGraveWaitChainSince >= 0f)
                {
                    _peerGraveWaitChainCooldownUntil = now + P.PeerGraveWaitCooldownSeconds;
                    _peerGraveWaitChainSince = -1f;
                }
            }
        }

        MoveRunPick DangerWait(string rule, string why, int spotId, bool transientWait = false)
        {
            LastDangerSpotId = spotId;
            LastDangerWaitTransient = transientWait;
            ClearCommit();
            _progressAt = now; _newAt = now;
            pick.Nothing = false;
            if (wait >= 0 && !rows[wait].InHotZone) return (MoveRunPick)Take(wait, rule, why, null, "");
            pick.Index = -1; pick.Rule = rule; pick.Why = why + stepNote; Count(pick.Rule);
            return pick;
        }

        bool contGraveHazard = cont >= 0 && rows[cont].GraveHazard;

        if (follow)
        {
            string followHotWhy = "";
            int followSpotId = -1;
            bool followHot = cont >= 0 && HotForGoal(rows[cont], f);
            if (followHot) { followHotWhy = DangerWhy(rows[cont].HotZoneWhy); followSpotId = rows[cont].HotZoneSpotId; }
            var followGrave = TryPickOwnGrave(rows, f, P, running, cont, contGraveHazard, gate, now, sw, float.PositiveInfinity, checkHuntFled: false, Usable, Take);
            if (followGrave != null) return followGrave;
            MoveRunPick TryBossStandMove(string contWhy, string pickWhy)
            {
                if (running && !string.IsNullOrEmpty(f.HostHuntStandKey) && f.RunningKey == f.HostHuntStandKey && cont >= 0 && !rows[cont].InHotZone)
                    return Take(cont, "M-보스동행자리이동계속", contWhy, null, "bossstand");
                if (!string.IsNullOrEmpty(f.HostHuntStandKey))
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (rows[i].Key == f.HostHuntStandKey && Usable(rows[i]))
                            return Take(i, "M-보스동행자리이동", pickWhy, CatFollow, "bossstand");
                    }
                }
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i] is MoveRunRow bsr && bsr.BossStand && Usable(bsr))
                        return Take(i, "M-보스동행자리이동", pickWhy, CatFollow, "bossstand");
                }
                return null;
            }
            if (f.HostHuntBoss && !f.HostHuntSafeStand)
            {
                if (!f.HostHuntAssistAllowed)
                {
                    var escPick = TryBossStandMove(
                        "따라가기: 가세 불가 보스 사냥 위험 구역 밖으로 이동 중",
                        "따라가기: 가세 불가 보스 사냥 위험 구역 밖 안전 자리로 비켜섬");
                    if (escPick != null) return escPick;
                }
                else if (f.HostHuntMobile && f.HostHuntWaiting)
                {
                    var standPick = TryBossStandMove(
                        "따라가기: 이동 보스 길목 밖 안전 대기 자리로 이동 중",
                        "따라가기: 이동 보스 길목 밖 안전 대기 자리로 비켜섬");
                    if (standPick != null) return standPick;
                }
            }
            if (f.HostKnown && f.HostAlive)
            {
                if (f.FollowTargetRangedHazard)
                {
                    ClearCommit();
                    if (targetOneHit) pick.FollowDangerWait = true;
                    string rwhy = string.IsNullOrEmpty(f.FollowTargetRangedWhy) ? "돕지 않는 원거리 적 사선 안" : f.FollowTargetRangedWhy;
                    if (running && cont >= 0 && stop >= 0 && !f.RunningHostWatch && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                        return Take(stop, "M-따라가기위험대기", $"따라가기: {rwhy} — 진행 중인 이동을 멈추고 안전 거리 대기", null, "");
                    return DangerWait("M-따라가기위험대기", $"따라가기: {rwhy} — 안전 거리 대기", -1);
                }
                if (FollowSafetyRules.CheckTargetDanger(null, f.HostX, f.HostY, f.X, f.Y, now,
                    FightSpotParams.Default.Tiles, waiting: false, targetOneHit,
                    out _, out string dangerWhy))
                {
                    _progressAt = now; _newAt = now; StallSteps = 0;
                    pick.FollowDangerWait = true;
                    ClearCommit();
                    if (running && cont >= 0 && stop >= 0 && !f.RunningHostWatch && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                        return Take(stop, "M-따라가기위험대기", $"따라가기: {dangerWhy} — 진행 중인 이동을 멈추고 안전 거리 대기", null, "");
                    if (wait >= 0)
                        return Take(wait, "M-따라가기위험대기", $"따라가기: {dangerWhy} — 안전 거리 대기", null, "");
                    pick.Rule = "M-따라가기위험대기"; pick.Why = $"따라가기: {dangerWhy} — 안전 거리 대기" + stepNote; Count(pick.Rule);
                    return pick;
                }
            }
            bool followDetour = followHot && followDest && followSpotId >= 0;
            if (followHot && !followDetour)
            {
                ClearCommit();
                LastDangerSpotId = followSpotId;
                if (running && cont >= 0 && stop >= 0 && !f.RunningHostWatch && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                    return Take(stop, "M-따라가기위험대기", $"따라가기: 호스트 쪽 활성 위험 구역({followHotWhy}) — 진행 중인 이동을 멈추고 안전 거리 대기", null, "");
                return DangerWait("M-따라가기위험대기", $"따라가기: 호스트 쪽 활성 위험 구역({followHotWhy}) — 안전거리 대기", followSpotId);
            }
            if (f.HostHuntBoss)
            {
                if (!f.HostHuntAssistAllowed)
                {
                    if (running && cont >= 0 && stop >= 0 && !f.RunningHostWatch && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                        return Take(stop, "M-따라가기위험대기", "따라가기: 리더 보스 사냥 중 — 가세 불가로 안전 거리 대기", null, "");
                    return DangerWait("M-따라가기위험대기", "따라가기: 리더 보스 사냥 중 — 가세 불가로 안전 거리 대기", -1);
                }
                if (f.HostHuntMobile && f.HostHuntWaiting)
                {
                    if (f.HostHuntSafeStand)
                    {
                        ClearCommit();
                        _progressAt = now; _newAt = now; StallSteps = 0;
                        if (running && cont >= 0 && stop >= 0 && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal))
                            return Take(stop, "M-보스동행안전대기", "따라가기: 리더 이동 보스 사냥 중 — 안전 대기 자리에서 대기하려고 이동 멈춤", null, "");
                        if (wait >= 0)
                            return Take(wait, "M-보스동행안전대기", "따라가기: 리더 이동 보스 사냥 중 — 길목 밖 안전 거리에서 대기", null, "");
                        pick.Rule = "M-보스동행안전대기"; pick.Why = "따라가기: 리더 이동 보스 사냥 중 — 길목 밖 안전 거리에서 대기" + stepNote; Count(pick.Rule);
                        return pick;
                    }
                    if (f.HostNear && !f.NeedsBoatDisembark)
                    {
                        ClearCommit();
                        _progressAt = now; _newAt = now; StallSteps = 0;
                        if (wait >= 0)
                            return Take(wait, "M-보스동행안전대기", "따라가기: 리더 이동 보스 사냥 중 — 안전 대기 자리 후보 없어 현 위치 대기", null, "");
                        pick.Rule = "M-보스동행안전대기"; pick.Why = "따라가기: 리더 이동 보스 사냥 중 — 안전 대기 자리 후보 없어 현 위치 대기" + stepNote; Count(pick.Rule);
                        return pick;
                    }
                }
            }
            if ((f.HostVisible || f.BoatTransitionActive) && running && f.HostKnown && !string.IsNullOrEmpty(f.HostKey) && f.RunningKey == f.HostKey && cont >= 0)
            {
                if (CommitCat == CatFollow && CommitRunKey == f.RunningKey && now - CommitAt < P.MinHoldSeconds)
                    return Take(cont, "M-최소유지", $"시작한 지 {now - CommitAt:F1}초(최소 유지 {P.MinHoldSeconds:F0}초)", null, CommitTier);
                var kept = Take(cont, "M-따라가기계속", "따라가기: 호스트 따라가기가 돌고 있어 이어 감", null, "follow");
                if (CommitCat != CatFollow || CommitRunKey != f.RunningKey)
                { CommitKey = f.HostKey; CommitRunKey = f.RunningKey; CommitCat = CatFollow; CommitTier = "follow"; CommitAt = now; }
                return kept;
            }
            if (running && f.RunningKey == CommitRunKey && CommitCat == CatFollowBlock && cont >= 0)
                return Take(cont, "M-따라가기막힘뚫기계속", "따라가기: 길 막힘 제거가 돌고 있어 이어 감", null, CommitTier);
            if (f.HostNear && !f.NeedsBoatDisembark && f.RunningHostWatch && cont >= 0)
                return Take(cont, "M-호스트곁대기계속", "따라가기: 호스트 곁 대기가 돌고 있어 이어 감", null, "");
            if (f.HostNear && !f.NeedsBoatDisembark)
            {
                int hwIdx = -1;
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i] is MoveRunRow hr && hr.HostWatchWait) { hwIdx = i; break; }
                if (hwIdx >= 0) return Take(hwIdx, "M-호스트곁대기", "따라가기: 호스트 곁(3칸 안)에서 대기", null, "");
                if (wait >= 0) return Take(wait, "M-호스트곁대기", "따라가기: 호스트 곁(3칸 안)에서 대기", null, "");
                pick.Rule = "M-호스트곁대기"; pick.Why = "따라가기: 호스트 곁(3칸 안)에서 대기" + stepNote; Count(pick.Rule);
                return pick;
            }
            if (!f.HostKnown)
            {
                pick.Nothing = true;
                string missWhy = !f.HostAlive && f.HostLabel != ""
                    ? $"따라가기: 호스트 {f.HostLabel}이(가) 쓰러져 따라갈 수 없음"
                    : "따라가기: 호스트 위치를 알 수 없음";
                if (wait >= 0) return Take(wait, "M-기다림", missWhy, null, "");
                pick.Rule = "M-할일없음"; pick.Why = missWhy + stepNote; Count(pick.Rule);
                return pick;
            }
            if (!followDetour && f.HostVisible && _followVisibleFails < P.FollowVisibleMaxFails)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i] is MoveRunRow fr && fr.FollowHost && fr.Key == f.HostKey)
                    {
                        if (Usable(fr))
                            return Take(i, "M-호스트따라가기", "따라가기: 호스트 쪽으로 이동", CatFollow, "follow");
                        string frSpot = SpotOut(fr, f, gate, true, now, out int frSpotId, readOnly: true);
                        if (frSpot != "")
                            return DangerWait("M-따라가기위험대기", $"따라가기: 호스트 쪽 활성 위험 구역({frSpot}) — 안전거리 대기", frSpotId);
                        if (RowWayLost(fr) && _followFailKey == "")
                        {
                            _followFailKey = f.HostKey;
                            _followFailHX = f.HostX;
                            _followFailHY = f.HostY;
                        }
                    }
                }
            }
            if (!followDetour)
            {
                int blockIdx = -1; float blockDist = float.MaxValue;
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i] is MoveRunRow br && br.PathBlocker && Usable(br) && br.Dist < blockDist)
                    { blockIdx = i; blockDist = br.Dist; }
                }
                if (blockIdx >= 0)
                    return Take(blockIdx, "M-따라가기막힘뚫기", "따라가기: 막힌 길의 장애물 제거", CatFollowBlock, "block");
            }
            if (f.HostVisible && !followDest)
            {
                pick.Nothing = false;
                string visWhy = "따라가기: 화면의 호스트 쪽 경로 재시도 대기";
                if (wait >= 0) return Take(wait, "M-기다림", visWhy, null, "");
                pick.Rule = "M-할일없음"; pick.Why = visWhy + stepNote; Count(pick.Rule);
                return pick;
            }
        }

        if (!follow && f.Step != GoalKind.Grave)
        {
            var nearGrave = TryPickOwnGrave(rows, f, P, running, cont, contGraveHazard, gate, now, sw, P.MoveGraveMaxDist, checkHuntFled: f.Step == GoalKind.Hunt, Usable, Take);
            if (nearGrave != null) return nearGrave;
        }

        // Exit question state of a running travel, evaluated before destination handling so detour_dry keeps active travel runs.
        bool turns = false, answered = false;
        foreach (var r in rows) if (r.Kind == "travel_turn" && Usable(r)) { turns = true; if (r.ExKey == CommitKey) answered = true; }
        bool asks = turns;
        bool detourTravelRunning = travelRuns && own && CommitCat == CatExplore && !(turns && !answered);

        // ==== 커밋 5: goto · home · the grave (설계 2-5, 2-5-1; 사용자 결정 2026-11-14 바꿈 1 · 2) ====
        string destNote = "";
        bool huntDestSwitch = false;
        int followWaitSpotId = followDest && f.AvoidFled && f.DestFar?.Kind == DestGlobalKind.ZoneShut
            ? f.DestFar.ZoneShutSpotId : -1;
        if (dest)
        {
            // 2 M-목적지도착동작: the step's own grave in view is opened (the grave choice the build marks as the step's: progress)
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Kind == "grave" && rows[i].Progress && !rows[i].GraveHazard && Usable(rows[i])) return Take(i, "M-목적지도착동작", $"{sw}: 이 단계의 내 무덤이 보여 엶", CatDest, "arrive");
            if (f.Step == GoalKind.Hunt)
            {
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Kind == "wait" && rows[i].Progress && Usable(rows[i])) return Take(i, "M-목적지도착동작", $"{sw}: 목표 자리에서 보스를 확인하는 중", CatDest, "arrive");
            }
            // 바꿈 2: the grave was recovered — the bag is sorted once and the hotbar put back before the step ends
            if (f.TidyOwed)
            {
                if (running && f.RunningKey.StartsWith(TidyKeyHead, StringComparison.Ordinal) && cont >= 0) return Take(cont, "M-무덤뒤정리", $"{sw}: 무덤 회수 뒤 가방 정렬·핫바 되돌리기를 이어 감", null, "");
                ClearCommit();
                pick.Tidy = true; pick.Rule = "M-무덤뒤정리"; pick.Why = $"{sw}: 무덤이 사라지고 가방이 늘어 회수가 끝남 — 가방 정렬을 한 번 하고 핫바에서 빠진 것을 되돌림" + stepNote; Count(pick.Rule);
                return pick;
            }
            string contDangerWhy = "";
            int contSpotId = -1;
            int skipSpotId = f.ActiveMoveTacticBlock == MoveTacticBlock.FledPush ? f.MoveTacticFledSpotId : -1;
            bool farEnd = TryParseDestFarTile(f.RunningKey, out int endX, out int endY);
            bool contDanger = f.AvoidFled && cont >= 0 && HotForGoal(rows[cont], f)
                && (skipSpotId < 0 || rows[cont].HotZoneSpotId != skipSpotId);
            if (contDanger) { contDangerWhy = DangerWhy(rows[cont].HotZoneWhy); contSpotId = rows[cont].HotZoneSpotId; }
            else if (f.AvoidFled && cont >= 0 && hasDest && Way.FledSpots.Count > 0
                && Way.PeekDanger(f.X, f.Y, travelRuns ? rows[cont].X : farEnd ? endX : destX,
                    travelRuns ? rows[cont].Y : farEnd ? endY : destY, gate, now, moveFp,
                    out contDangerWhy, out var cspot, rows[cont].Route, goesOn: travelRuns, skipSpotId: skipSpotId,
                    hasExemptDest: farEnd || f.ExemptNearDest, exemptDestX: follow ? f.HostX : destX,
                    exemptDestY: follow ? f.HostY : destY, exemptNearDest: f.ExemptNearDest))
            {
                contDanger = true;
                if (cspot != null) contSpotId = cspot.Id;
            }
            int walk = -1;
            int destFarDirect = -1, destFarFrontier = -1;
            string destHotWhy = "";
            int destSpotId = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!(rows[i] is MoveRunRow d)) continue;
                if (d.Dest)
                {
                    if (walk < 0)
                    {
                        if (Usable(d)) walk = i;
                        else if (destHotWhy == "" && f.Step != GoalKind.Hunt) destHotWhy = SpotOut(d, f, gate, true, now, out destSpotId, readOnly: true);
                    }
                }
                else if (d.DestFar)
                {
                    if (Usable(d))
                    {
                        if (!d.DestFarFrontier && destFarDirect < 0) destFarDirect = i;
                        else if (d.DestFarFrontier && destFarFrontier < 0) destFarFrontier = i;
                    }
                    else if (destHotWhy == "" && f.Step != GoalKind.Hunt)
                    {
                        destHotWhy = SpotOut(d, f, gate, true, now, out destSpotId, readOnly: true);
                    }
                }
            }
            bool hasFullInWindow = walk >= 0 && rows[walk] is MoveRunRow wFull
                && (!wFull.Way.HasValue || (wFull.Way.Value.Reaches && !wFull.Way.Value.IsPartial));
            if (contDanger)
            {
                bool safeLocal = hasFullInWindow && ((MoveRunRow)rows[walk]).DestWalls <= P.BreakMaxWalls;
                if (contSpotId < 0 || (destFarDirect < 0 && !safeLocal))
                    return DangerWait(RuleDangerWait, $"{sw}: 목적지 쪽 활성 위험 구역({contDangerWhy}) — 안전거리 대기", contSpotId);
                cont = -1;
            }
            float windowLegDist = float.MaxValue;
            if (walk >= 0 && !hasFullInWindow && hasDest && rows[walk] is MoveRunRow wPart)
            {
                if (wPart.Route != null && wPart.Route.Count > 0)
                {
                    var end = wPart.Route[wPart.Route.Count - 1];
                    windowLegDist = Tiles(end.x, end.y, destX, destY);
                }
                else
                {
                    windowLegDist = Tiles(wPart.X, wPart.Y, destX, destY);
                }
            }
            huntDestSwitch = MovingDestShifted(f, rows, Usable);
            bool runningDestFar = running && IsDestFarKey(f.RunningKey);
            bool runningDestFarFrontier = runningDestFar && (_commitDestFarFrontier || (f.DestFar != null && f.DestFar.IsFrontier));
            bool frontierUpgraded = runningDestFarFrontier && (destFarDirect >= 0 || hasFullInWindow);
            bool keepFrontierOnNoWay = _commitDestFarFrontier && f.DestFar != null && f.DestFar.Kind == DestGlobalKind.NoWay;
            bool dryDestFarDirect = destFarDirect >= 0
                && rows[destFarDirect] is MoveRunRow dfdRow
                && dfdRow.DestDamageFloorTiles == 0;
            bool hasDryDetourExit = f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry
                && PreviewDetourDryExits(rows, f, P, gate, f.MoveTacticBouncedKey).HasExitDetour;
            bool detourDryDropsRunning = f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry && (dryDestFarDirect || hasDryDetourExit) && f.RunningRouteHasDamageFloor;
            bool ownDest = !huntDestSwitch && !frontierUpgraded && !runningNonWalkOnlyDig && !contGraveHazard && !detourDryDropsRunning
                && running && f.RunningKey == CommitRunKey && cont >= 0 && CommitCat == CatDest
                && (!runningDestFar || DestFarMatches(f, rows, allowSearching: true) || keepFrontierOnNoWay);
            if (ownDest)
            {
                if (now - CommitAt < P.MinHoldSeconds) return Take(cont, "M-최소유지", $"시작한 지 {now - CommitAt:F1}초(최소 유지 {P.MinHoldSeconds:F0}초)", null, CommitTier);
                return Take(cont, "M-가던길계속", $"{sw}: 시작한 목적지 걷기가 돌고 있어 이어 감", null, CommitTier);
            }
            bool takeoverHuntWait = f.Step == GoalKind.Hunt && !f.WorkApproach && IsHuntWaitKey(f.RunningKey);
            if (!huntDestSwitch && !frontierUpgraded && !runningNonWalkOnlyDig && !contGraveHazard && !detourDryDropsRunning && running && cont >= 0
                && ((rows[cont].Progress && (DestWalkMatches(f, rows) || DestFarMatches(f, rows))) || takeoverHuntWait)
                && !Excluded(f.RunningKey, now))
            {
                string tier = takeoverHuntWait ? "arrive" : runningDestFar ? "destfar" : "dest";
                var kept = Take(cont, "M-가던길계속", $"{sw}: 스크립트가 시작하지 않은 목적지 걷기가 돌고 있어 이어 감", null, tier);
                DropHead("목적지 직접 이동으로 바꿈", now, false, P);
                CommitKey = f.RunningKey; CommitRunKey = f.RunningKey; CommitCat = CatDest; CommitTier = tier; CommitAt = now;
                _commitDestFarFrontier = runningDestFar && f.DestFar != null && f.DestFar.IsFrontier;
                _commitHasDestFarGoal = runningDestFar && f.HasDest;
                if (_commitHasDestFarGoal) { _commitDestFarGoalX = f.DestX; _commitDestFarGoalY = f.DestY; }
                return kept;
            }
            string destPast = "";
            if (_destT && !follow) { var past = Way.Facts(WayPlace.Tile(_destTX, _destTY), NowAt(now)); foreach (var x in past) pick.NamedFacts.Add(WayFact.Of(x)); destPast = WayNotes.FactLine(past, Unix(now)); }
            if (walk < 0 && destFarDirect < 0 && destFarFrontier < 0 && destHotWhy == "" && f.Step != GoalKind.Hunt)
            {
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Kind == "grave" && rows[i].Progress)
                    { destHotWhy = SpotOut(rows[i], f, gate, true, now, out destSpotId, readOnly: true); if (destHotWhy != "") break; }
            }
            if (walk < 0 && destFarDirect < 0 && destFarFrontier < 0 && destHotWhy != "")
            {
                if (!followDest || destSpotId < 0 || (!travelRuns && f.DestFar?.Kind != DestGlobalKind.ZoneShut))
                    return DangerWait(RuleDangerWait, $"{sw}: 목적지 쪽 활성 위험 구역({destHotWhy}) — 안전거리 대기", destSpotId);
                followWaitSpotId = destSpotId;
            }
            bool walkHasHazard = walk >= 0 && rows[walk] is MoveRunRow wChk && wChk.DestDamageFloorTiles > 0;
            bool detourDryDirect = f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry && dryDestFarDirect && (walk < 0 || walkHasHazard);
            bool allowDestFarDirect = f.ActiveMoveTacticBlock != MoveTacticBlock.DetourDry || dryDestFarDirect;
            if (destFarDirect >= 0 && allowDestFarDirect && (contDanger || detourDryDirect || OutsideUnjudged(f) || !hasFullInWindow))
            {
                var dfw = (MoveRunRow)rows[destFarDirect];
                dst.Kind = DestStateKind.Known;
                if (f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry && dryDestFarDirect)
                    pick.DetourDryDirectStarted = true;
                return Take(destFarDirect, "M-먼목적지로",
                    $"{sw}: 이동 기억 전역 보행 경로로 {(destLabel != "" ? destLabel : $"({destX:F0},{destY:F0})")}(으)로 이동({dfw.DestSteps}걸음)" + (pick.NamedFacts.Count > 0 ? $" [지난 실패: {destPast}]" : ""),
                    CatDest, "destfar");
            }
            if (f.DestFar != null && f.DestFar.Kind == DestGlobalKind.Searching && !hasFullInWindow
                && f.DestFar.SearchElapsed < DestGlobalRules.MaxWaitSeconds
                && (!running || cont < 0 || f.RunningKey.StartsWith("wait", StringComparison.Ordinal)))
            {
                pick.DestFarWaiting = true;
                pick.Nothing = false;
                string dfWaitWhy = $"{sw}: 이동 기억 전역 보행 경로 탐색 중({f.DestFar.SearchElapsed:F1}s/{DestGlobalRules.MaxWaitSeconds:F0}s)";
                if (wait >= 0) return Take(wait, "M-먼목적지탐색중", dfWaitWhy, null, "");
                pick.Rule = "M-먼목적지탐색중"; pick.Why = dfWaitWhy + stepNote; Count(pick.Rule);
                return pick;
            }
            bool preferFrontier = destFarFrontier >= 0 && !hasFullInWindow
                && !(f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry && ((MoveRunRow)rows[destFarFrontier]).DestDamageFloorTiles > 0)
                && (f.DestFar == null || DestGlobalRules.PreferFrontierOverWindowLeg(f.DestFar.FrontierDist, windowLegDist));
            if (walk >= 0 && !preferFrontier)
            {
                var w = (MoveRunRow)rows[walk];
                bool newExit = false; int newFenced = 0, newBack = 0;
                bool askRows = false; foreach (var r in rows) if (r.Kind == "travel_turn" && Usable(r)) askRows = true;
                foreach (var r in rows)
                {
                    if (!((r.Kind == "explore" || r.Kind == "travel_turn") && (!askRows || r.Kind == "travel_turn") && !r.Entrance && r.ExitMark == AIExploreJudge.ExitNew && Usable(r))) continue;
                    if (NewExitPickable(r, Usable, dest, f, P)) newExit = true;
                    else if (DriftAway(r, f, P)) newFenced++;
                    else if (BackToGivenUp(r, f, P, out _)) newBack++;
                }
                bool exploring = running && f.RunningKey == CommitRunKey && cont >= 0 && CommitCat == CatExplore && !_commitFenceOk;
                var rowWay = RowWay(w, now);
                int rowWalls = rowWay.KnownWalls.Total;
                int rowSteps = w.Way.HasValue ? rowWay.KnownTiles : w.DestSteps;
                int maxWalls = (f.ActiveMoveTacticBlock == MoveTacticBlock.DigThrough && !f.DestWalkOnly)
                    ? AIMoveTactic.DigThroughMaxWalls
                    : P.BreakMaxWalls;
                if (f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry && w.DestDamageFloorTiles > 0)
                {
                    if (!detourTravelRunning && !hasDryDetourExit)
                        return DetourDryEnd("마른 우회 출구 없음", $"{sw}: 목적지 경로에 피해 바닥 {w.DestDamageFloorTiles}칸이 있으나 마른 우회 출구가 없어 우회를 종료하고 재판단");
                    destNote += $" [마른 우회 우선: 목적지 경로에 피해 바닥 {w.DestDamageFloorTiles}칸이 있어 마른 우회 출구 먼저]";
                    dst.Kind = DestStateKind.Held;
                    dst.Way = rowWay;
                    dst.MaxWalls = maxWalls;
                    dst.GivenUpExits = newBack;
                    dst.NewExitsAllFenced = !newExit && newFenced > 0;
                }
                else if (rowWalls > maxWalls && (newExit || exploring))
                {
                    destNote += $" [목적지 길이 벽 {rowWalls}개를 부숨(한도 {maxWalls}) — 목적지 쪽 새 곳 출구 먼저]";
                    dst.Kind = DestStateKind.Held;
                    dst.Way = rowWay;
                    dst.MaxWalls = maxWalls;
                    dst.GivenUpExits = newBack;
                    dst.NewExitsAllFenced = !newExit && newFenced > 0;
                }
                else
                {
                    dst.Kind = DestStateKind.Known;
                    dst.Way = rowWay;
                    dst.GivenUpExits = newBack;
                    dst.NewExitsAllFenced = !newExit && newFenced > 0;
                    if (f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry && hasFullInWindow && w.DestDamageFloorTiles == 0 && rowWalls <= maxWalls)
                        pick.DetourDrySucceeded = true;
                    if (rowWalls > maxWalls && newFenced + newBack > 0)
                        destNote += $" [목적지 쪽 새 곳 출구 {newFenced + newBack}개는 {(newFenced > 0 ? $"가장 가까웠던 {_nearLine:F0}칸 + 상한 {P.DriftTiles:F0}칸 밖" : "")}{(newFenced > 0 && newBack > 0 ? "·" : "")}{(newBack > 0 ? "포기한 땅 쪽" : "")}이라 벽 {rowWalls}개 길로 감]";
                    return Take(walk, "M-목적지로", $"{sw}: 목적지 {(destLabel != "" ? destLabel : "")}(으)로 아는 길{(rowSteps >= 0 ? $" {rowSteps}칸" : "")}{(rowWalls > 0 ? $", 부술 벽 {rowWalls}개" : "")}{(w.ViaDoor != "" ? $", 남의 문 {w.ViaDoor}으로(열고 지나가 원래 닫혀 있었으면 닫음)" : "")}{(w.OthersRound ? " — 놓인 벽을 피하는 길" : "")}" + destNote + (pick.NamedFacts.Count > 0 ? $" [지난 실패: {destPast}]" : ""), CatDest, "dest");
                }
            }
            if (preferFrontier)
            {
                var dfw = (MoveRunRow)rows[destFarFrontier];
                return Take(destFarFrontier, "M-먼목적지경계로",
                    $"{sw}: 이동 기억으로 닿는 목표 최단 미탐험 경계 ({dfw.X:F0},{dfw.Y:F0})(으)로 이동({dfw.DestSteps}걸음)",
                    CatDest, "destfar");
            }
            // 5 · 6: no known way (or new ground first) — the exploration rules toward the destination, below
        }

        // ---- the far walk: the one that runs or was cut goes on before anything near; the goal's own direction comes before the near ground
        bool detourDryMode = f.ActiveMoveTacticBlock == MoveTacticBlock.DetourDry;
        bool farRuns = far != null && running && cont >= 0 && IsFarKey(f.RunningKey);
        bool farFirst = !detourDryMode && far != null && far.GoalAngle && !far.GoalArrived && !(pick.FarOff == "" && far.Off == "arrived");
        int farRow = -1;
        // the row to a far destination, else the body stands until there is one; null: none now (looked for too long, or nothing to be found)
        MoveRunPick FarGo(string why)
        {
            if (farRow >= 0) { _farWaitSince = -1f; _farSearchSince = -1f; return Take(farRow, "M-먼새땅으로", why, CatFar, "far"); }
            if (far.Found == FarFound.Zero || far.Found == FarFound.ZoneShut || far.Found == FarFound.Resting || far.Found == FarFound.Error) return null;
            pick.FarWanted = true;
            if (travelRuns && own && CommitTier == "known-exit") return null;   // the known exit walked to as the search took long: to its end, or until there is a row
            bool asking = far.Found == FarFound.Asking;
            if (asking) _farSearchSince = -1f;
            else if (_farSearchSince < 0f) _farSearchSince = now;
            else if (FarLate(far, P, now)) return null;
            pick.FarWaiting = true; pick.Nothing = false;
            string rule = asking ? "M-먼방향묻는중" : "M-먼새땅찾는중", text = asking ? "먼 새 땅으로 떠날 방향을 묻는 중이라 기다림" : "걸어서 닿는 먼 새 땅을 찾는 중이라 기다림";
            if (running && stop >= 0 && !f.RunningKey.StartsWith("wait", StringComparison.Ordinal)) return Take(stop, rule, text, null, "");
            if (wait >= 0) return Take(wait, rule, text, null, "");
            pick.Rule = rule; pick.Why = text + stepNote; Count(rule);
            return pick;
        }
        string FarDanger(MoveRow r)
        {
            string why = SpotOut(r, f, gate, false, now, readOnly: true);
            return why != "" ? why : TryGetDefer(r.ExKey, now, out var rest) && rest.Kind == DeferKind.EnemyNear ? "적 근처" : "";
        }
        void FarLeaveOut(string key, string why) => NoteWay(PlaceOf(key), WayReason.Stall, "", null, $"가는 길이 위험함({why})", now);
        if (far != null && !detourDryMode)
        {
            int farHot = -1; string danger = "";
            for (int i = 0; i < rows.Count && farRow < 0; i++)
                if (rows[i].Kind == "farwalk")
                {
                    if (Usable(rows[i])) farRow = i;
                    else if (farHot < 0 && (danger = FarDanger(rows[i])) != "") farHot = i;
                }
            // the one picked, not the one held (offered again only while it is kept): left out for a while, another is picked
            if (farRow < 0 && farHot >= 0 && (!far.Held || far.Off == "angle")) { FarLeaveOut(rows[farHot].Key, danger); pick.FarShut = true; farHot = -1; }
            if (farRuns) { farHot = rows[cont].InHotZone ? cont : -1; if (farHot >= 0) danger = DangerWhy(rows[cont].HotZoneWhy); }
            if (farHot < 0 || farRow >= 0) _farHotSince = -1f;
            if (far.Held || farRuns)
            {
                string off = pick.FarOff != "" ? pick.FarOff : pick.FarShut && far.Off == "angle" && !far.GoalAngle ? "" : far.Off;
                if (off == "" && !farFirst && !far.Stay)
                    foreach (var r in rows)
                        if (NewExitPickable(r, Usable, dest, f, P) && !Known(far.Exits, RowTarget(r))) { off = "new-exit"; break; }
                if (off == "" && farHot >= 0 && farRow < 0)
                {
                    if (_farHotSince < 0f) _farHotSince = now;
                    if (now - _farHotSince < P.FarNearWaitSeconds)
                        return DangerWait(RuleDangerWait, $"탐험: 먼 새 땅으로 가는 길이 활성 위험 구역({danger}) — 안전거리 대기 {now - _farHotSince:F0}/{P.FarNearWaitSeconds:F0}초", rows[farHot].HotZoneSpotId, transientWait: true);
                    FarLeaveOut(farRuns ? f.RunningKey : rows[farHot].Key, danger);
                    _farHotSince = -1f; off = "danger";
                }
                if (off == "")
                {
                    if (!farRuns) { var again = FarGo("붙들고 있던 먼 목적지로 다시 감"); if (again != null) return again; }
                    else
                    {
                        if (CommitRunKey != f.RunningKey || CommitCat != CatFar)
                        { ClearCommit(); CommitKey = f.RunningKey; CommitRunKey = f.RunningKey; CommitCat = CatFar; CommitTier = "far"; CommitAt = now; }
                        return Take(cont, "M-먼새땅계속", $"먼 새 땅으로 걷는 중이라 이어 감(남은 길 {far.WalkLeft}걸음)", null, CommitTier);
                    }
                }
                else
                {
                    pick.FarOff = off;
                    if (CommitCat == CatFar) ClearCommit();
                    stepNote += $" [먼 목적지를 놓음: {off}]";
                    if (off != "angle") farRow = -1;   // (the row offered is the one let go; after a new direction it is the new one)
                    else if (farRow >= 0) return FarGo("방향이 새로 정해져 그쪽 먼 새 땅으로 바꿈");
                }
            }
            if (farFirst && !f.DigMode) { var first = FarGo("목표가 말한 방향의 먼 새 땅으로"); if (first != null) return first; }
        }

        // Destination and follow steps release a blind dig immediately without time comparison when a pickable open exit appears.
        if (own && CommitCat == CatExplore && _commitBlind && (dest || follow))
        {
            bool walkNew = false;
            foreach (var r in rows) if (NewExitPickable(r, Usable, dest, f, P)) walkNew = true;
            if (walkNew) { string bk = CommitKey; ClearCommit(); own = false; stepNote += $" [못 본 곳 파기 '{bk}'로 걸어서 갈 새 곳이 보여 보통 탐험으로]"; }
        }
        if (own && CommitCat == CatExplore && !(turns && !answered))
        {
            if (now - CommitAt < P.MinHoldSeconds) return Take(cont, "M-최소유지", $"시작한 지 {now - CommitAt:F1}초(최소 유지 {P.MinHoldSeconds:F0}초)", null, CommitTier);
            if (_commitBlind && !dest && !follow)
            {
                float remSec = _commitEstSec > 0f ? Math.Max(0f, _commitEstSec - Math.Max(0f, now - CommitAt)) : -1f;
                if (remSec > 0f)
                {
                    var askPeek = new ExploreAsk
                    {
                        Hint = null, Asks = asks, Usable = r => ExploreUsable(r, UsablePeek, dest, f, P),
                        MoveNames = true, GivenUpOnly = true, IsDest = dest,
                        Dest = dest && f.HasDest ? (f.DestX, f.DestY) : ((float x, float y)?)null
                    };
                    int walkPath = PeekWalkNewPath(rows, f, P, askPeek);
                    float walkSec = walkPath > 0 ? AIMoveEstimate.Seconds(walkPath) : -1f;
                    if (walkSec > 0f && walkSec + P.BlindSwitchMarginSeconds < remSec)
                    {
                        if (f.DigMode && _commitDigWallMass)
                        {
                            stepNote += " [채굴 모드: 벽 덩어리 굴착 유지(열린 길 조기 전환 차단)]";
                        }
                        else
                        {
                            string bk = CommitKey;
                            ClearCommit();
                            own = false;
                            stepNote += $" [못 본 곳 파기 '{bk}' 중 더 가까운 열린 길({walkSec:F1}초 < 남은 {remSec:F1}초)이 보여 보통 탐험으로]";
                        }
                    }
                }
            }
            if (own)
                return Take(cont, "M-탐험계속", answered ? "고른 출구로 가는 중이라 이어 감" : "시작한 탐색이 돌고 답할 출구 질문이 없어 이어 감", null, CommitTier);
        }

        // 검수 4 K2: a travel that runs and is not (or no longer) the script's, with no exit question to answer. Its exit was
        // just let go: the run is stopped, and the next look picks among the start rows from where the body stands. A run the
        // script did not start (the goal changed while it ran): it goes on as the script's own from here — the self-recovery
        // counts for it too. (With PreferDig the digs are looked at first, below.)
        if (travelRuns && !own && !turns && !PreferDig)
        {
            if (dropped && stop >= 0) return Take(stop, "M-탐색멈춤", "가던 출구를 뺐으니 도는 탐색을 멈추고 선 자리에서 다시 고름", null, "");
            if (!dropped)
            {
                var kept = Take(cont, "M-하던일유지", "스크립트가 시작하지 않은 탐색이 돌고 있어 이어 감(도는 동안에는 출발 줄이 없음)", null, "");
                // 검수 4b: taken over under the exit's own leave-out key (the gate cell at the end of the run's key), so that a
                // self-recovery stop leaves that gate's start rows out and the dead-end memory meets it; a key with no cell: as it was
                CommitKey = RunExitKey(f.RunningKey) ?? "run:" + f.RunningKey; CommitRunKey = f.RunningKey; CommitCat = CatExplore; CommitTier = ""; CommitAt = now;
                _commitHasT = false; _commitBlind = false; _commitDigWallMass = false; _commitEstSec = -1f; _commitFenceOk = false;
                return kept;
            }
        }
        // ---- 2-1 · 2-2 · M-가본출구: the exploration rules shared with the gather script, under the move area's names, with
        // M-포기한땅뿐 on. No cell pulls an exploration step (its goal carries no place: 설계 8-4 4)
        pick.Notes = noRetreat + noFood;
        if (others > 0)
            pick.Notes += $" 놓인 벽 {pick.OthersAt}을(를) 파고 지나간 뒤 메우는 선택지 {others}개.";
        if (othersBoom > 0)
            pick.Notes += $" 놓인 벽 {othersBoomAt}을(를) 지나는 선택지 {othersBoom}개는 폭발성 벽이 있어 뺌.";
        if (dest)
            foreach (var r in rows)
                if (r is MoveRunRow dr && dr.Dest && (dr.Explosive || Excluded(dr.ExKey, now) || SpotOut(dr, f, gate, dest, now) != ""))
                { pick.DestRowExcluded = true; break; }
        // Destination steps prefer exploration rows inside the fence and fall back outside only when none are usable.
        Func<MoveRow, bool> exUsable = r => ExploreUsable(r, Usable, dest, f, P);
        int fenced = 0;
        string fencedPickNote = "";
        string destNoteBase = destNote;
        if (dest && P.DriftTiles > 0f && hasDest)
        {
            foreach (var r in rows) if (Usable(r) && DriftAway(r, f, P)) fenced++;
            dst.Fence = new DestFence(_nearLine >= 0f, _nearLine, _lineNow, P.DriftTiles, fenced);
            if (fenced > 0)
            {
                destNote += $" [목적지에서 멀어지는 선택지 {fenced}개 뺌: 가장 가까웠던 {_nearLine:F0}칸 + 상한 {P.DriftTiles:F0}칸 밖]";
                fencedPickNote = $" 목적지에서 멀어지는 탐험 선택지 {fenced}개는 고르지 않음(목적지에서 가장 가까웠던 {_nearLine:F0}칸 + 상한 {P.DriftTiles:F0}칸 밖).";
            }
        }
        if (contGraveHazard && stop >= 0)
        {
            ClearCommit();
            return Take(stop, "M-위험바닥무덤중단", $"{sw}: 진행 중인 내 무덤 열기가 피해 바닥에 걸려 중단", null, "");
        }
        if (!dest && !follow && f.DigMode && f.BlindPending)
        {
            if (_digWaitSince < 0f) _digWaitSince = now;
            if (far != null && _farWaitSince < 0f) _farWaitSince = now;
            if (now - _digWaitSince < P.DigPendingWaitSeconds)
            {
                string waitWhy = $"채굴 모드: 벽 덩어리 탐색 결과 대기 중({now - _digWaitSince:F1}s/{P.DigPendingWaitSeconds:F0}s)";
                if (cont >= 0 && !farRuns && !contGraveHazard) return Take(cont, "M-채굴후보대기", waitWhy, null, "");
                if (wait >= 0) return Take(wait, "M-채굴후보대기", waitWhy, null, "");
                pick.Rule = "M-채굴후보대기"; pick.Why = waitWhy + stepNote; Count(pick.Rule);
                return pick;
            }
            stepNote += $" [채굴 모드: 벽 덩어리 탐색 대기 상한({P.DigPendingWaitSeconds:F0}s) 초과로 평소 규칙 폴백]";
        }
        else _digWaitSince = -1f;
        // a digging exploration with a direction: its digs into new ground first, the far destination once there is none
        if (farFirst && f.DigMode)
        {
            var digAsk = new ExploreAsk
            {
                Usable = r => r.Kind == "dig" && (r.DigMark == AIExploreJudge.DigNew || r.Blind) && Usable(r), Take = Take, Words = "탐험:", MoveNames = true, DigMode = true, NoKnownExit = true,
            };
            var dug = ExploreStep(rows, f, P, digAsk, pick, out _);
            if (dug != null) { _farWaitSince = -1f; _farSearchSince = -1f; return (MoveRunPick)dug; }
            bool looking = f.BlindPending || MoveBlindRules.RoundWait(f.BlindRoundFor);
            if (_farWaitSince < 0f) _farWaitSince = now;
            if (looking && now - _farWaitSince < P.FarNearWaitSeconds)
            {
                const string digWait = "채굴 모드: 파서 갈 새 곳을 다 본 뒤 목표가 말한 방향으로 떠남";
                if (wait >= 0) return Take(wait, "M-채굴후보대기", digWait, null, "");
                pick.Rule = "M-채굴후보대기"; pick.Why = digWait + stepNote; Count(pick.Rule);
                return pick;
            }
            var first = FarGo("팔 새 곳이 없어 목표가 말한 방향의 먼 새 땅으로");
            if (first != null) return first;
        }
        Func<MoveRow, bool> askUsable = detourDryMode
            ? (Func<MoveRow, bool>)(r => (r.Kind == "explore" || r.Kind == "travel_turn") && !r.Entrance
                && (string.IsNullOrEmpty(f.MoveTacticBouncedKey) || r.ExKey != f.MoveTacticBouncedKey)
                && exUsable(r))
            : exUsable;
        var ask = new ExploreAsk
        {
            Hint = null, Asks = asks, Usable = askUsable, Take = Take,
            Words = dest ? sw + ":" + destNote : follow ? "따라가기:" : "탐험:",
            MoveNames = true, GivenUpOnly = true, IsDest = dest || follow,
            Dest = (dest || follow) && hasDest ? (destX, destY) : ((float x, float y)?)null,
            DigMode = !dest && !follow && f.DigMode,
            DestDigOrder = dest || follow,
            NearestKnownExit = dest,
            NoKnownExit = IsExploreNoKnownExit(f, P, now),
        };
        var explored = ExploreStep(rows, f, P, ask, pick, out List<int> known);
        if (explored != null)
        {
            if (fencedPickNote != "") pick.Notes += fencedPickNote;
            _farSearchSince = -1f;   // (after a known exit too: the search is stood for again when it was walked to)
            if (explored.Tier != "known-exit") _farWaitSince = -1f;
            return (MoveRunPick)explored;
        }
        bool HasWalkableKnown(List<int> list) => list.Count > 0 && !BackOnly && !list.TrueForAll(i => LeadsBack(rows[i]));
        bool knownFromFenceFallback = false;
        if (dest && P.DriftTiles > 0f && hasDest && fenced > 0 && (detourDryMode || !HasWalkableKnown(known)))
        {
            int savedNKnown = pick.NKnown;
            bool savedWalkNew = pick.WalkNew;
            bool savedDigNew = pick.DigNew;
            bool savedBackOnly = BackOnly;
            string savedNotes = pick.Notes;
            Func<MoveRow, bool> fallbackUsable = detourDryMode
                ? (Func<MoveRow, bool>)(r => (r.Kind == "explore" || r.Kind == "travel_turn") && !r.Entrance
                    && (string.IsNullOrEmpty(f.MoveTacticBouncedKey) || r.ExKey != f.MoveTacticBouncedKey)
                    && Usable(r))
                : Usable;
            var askFallback = new ExploreAsk
            {
                Hint = null, Asks = asks, Usable = fallbackUsable, Take = Take,
                Words = sw + ":" + destNoteBase + " [울타리 안 후보가 없어 울타리 밖 우회 출구 허용]",
                MoveNames = true, GivenUpOnly = true, IsDest = true,
                Dest = (destX, destY),
                DigMode = false,
                DestDigOrder = true,
                NearestKnownExit = true,
            };
            fenceFallbackActive = true;
            var exploredFallback = ExploreStep(rows, f, P, askFallback, pick, out List<int> knownFallback);
            fenceFallbackActive = false;
            if (exploredFallback != null)
            {
                if (CommitCat == CatExplore) _commitFenceOk = true;
                return (MoveRunPick)exploredFallback;
            }
            if (noRetreat == "" && HasWalkableKnown(knownFallback))
            {
                known = knownFallback;
                knownFromFenceFallback = true;
            }
            else
            {
                pick.NKnown = savedNKnown;
                pick.WalkNew = savedWalkNew;
                pick.DigNew = savedDigNew;
                _backOnly = savedBackOnly;
                pick.Notes = savedNotes;
            }
        }
        if (detourDryMode)
            return DetourDryEnd("마른 우회 출구 없음", $"{sw}: 마른 우회로 걸을 출구가 없어 우회를 종료하고 재판단");
        if (!knownFromFenceFallback && fencedPickNote != "") pick.Notes += fencedPickNote;

        int resting = 0;
        foreach (var r in rows)
        {
            if (!(r.ExitMark == AIExploreJudge.ExitNew || r.DigMark != 0)) continue;
            if (TryGetDefer(r.ExKey, now, out var deferEx)) { if (deferEx.Until - now <= P.FailExcludeSeconds) resting++; continue; }
            if (WalkOnlyBlocked(r) || r is MoveRunRow xr && xr.Explosive || running && r.Key == f.RunningKey) continue;
            var wv = WayAsk(r); if (wv.Skip && !float.IsPositiveInfinity(Way.Cap(wv.Rec)) && wv.ReleaseIn <= P.FailExcludeSeconds) resting++;
        }
        if (follow)
        {
            foreach (var r in rows)
            {
                if (r is MoveRunRow fr && fr.FollowHost && fr.Key == f.HostKey
                    && TryGetDefer(r.ExKey, now, out var fex) && fex.Kind == DeferKind.FollowFail)
                    resting++;
                else if (r is MoveRunRow br && br.PathBlocker
                    && TryGetDefer(r.ExKey, now, out var bex) && bex.Kind == DeferKind.FailRest && bex.Until - now <= P.FailExcludeSeconds)
                    resting++;
            }
        }
        string destRest = "", restKey = ""; float restUntil = 0f;
        if (dest)
            foreach (var r in rows)
                if (r is MoveRunRow dr && dr.Dest && !WalkOnlyBlocked(r) && TryGetDefer(r.ExKey, now, out var ex))
                {
                    resting++;
                    if (destRest == "")
                    {
                        destRest = $"'{r.ExKey}'({ex.Why}, {ex.Until - now:F0}초 남음)";
                        restKey = r.ExKey; restUntil = ex.Until;
                    }
                }
        pick.DestRest = destRest;
        bool rawNothing = resting == 0 && !travelRuns && !MoveBlindRules.RoundWait(f.BlindRoundFor);
        bool blindHold = rawNothing && f.BlindPending;
        float nextBlindWait = blindHold ? (prevBlindWait >= 0f ? prevBlindWait : now) : -1f;
        bool blindWaitOver = blindHold && P.BlindPendingMaxWaitSeconds > 0f && now - nextBlindWait >= P.BlindPendingMaxWaitSeconds;
        bool destRestWait = dest && destRest != "" && !travelRuns && !f.BlindPending && !MoveBlindRules.RoundWait(f.BlindRoundFor);
        if (dest)
        {
            dst.RestKey = restKey;
            dst.RestUntil = restUntil;
            if (destRestWait) dst.Kind = DestStateKind.Resting;
            else if (dst.Kind == DestStateKind.None) dst.Kind = OutsideUnjudged(f) ? DestStateKind.Unknown : DestStateKind.NoWay;
        }
        string tailHead = follow ? "따라가기:" : "탐험:";
        // nothing near: the far destination, once what is still looked at or left out for a while near was waited for
        bool nearLooking = far != null && (f.BlindPending || MoveBlindRules.RoundWait(f.BlindRoundFor));
        // a known exit is being walked to as the search took long, and the next room's exits are asked ahead: a far row is taken, else the walk goes on to its
        // end with none of them picked while there is a search to come — there the body stands for it as before the known exit
        if (far != null && travelRuns && own && CommitTier == "known-exit" && noRetreat == "")
        {
            var gone = FarGo("가 본 출구로 걷는 동안 먼 새 땅이 나와 그쪽으로");
            if (gone != null) return gone;
            if (pick.FarWanted) return Take(cont, "M-탐험계속", "가 본 출구까지만 걸음(먼 새 땅을 찾는 동안 다음 방의 가 본 출구는 고르지 않음)", null, CommitTier);
        }
        if (far != null && !travelRuns && noRetreat == "")
        {
            if (_farWaitSince < 0f) _farWaitSince = now;
            if ((nearLooking || resting > 0) && now - _farWaitSince < P.FarNearWaitSeconds) stepNote += $" [먼 새 땅으로 떠나기 전 가까운 곳을 기다림 {now - _farWaitSince:F0}/{P.FarNearWaitSeconds:F0}초]";
            else
            {
                nearLooking = false;
                var gone = FarGo("가까이에 고를 새 곳이 없어 먼 새 땅으로");
                if (gone != null) return gone;
            }
        }
        pick.FarZero = far != null && far.Found == FarFound.Zero; pick.FarZoneShut = far != null && far.Found == FarFound.ZoneShut;
        bool farOpen = far != null && !pick.FarZero && !pick.FarZoneShut;
        bool destFarSearching = dest && f.DestFar != null && f.DestFar.Kind == DestGlobalKind.Searching;
        pick.Nothing = rawNothing && (!f.BlindPending || blindWaitOver) && !farOpen && !destFarSearching;
        pick.BlindPendingTimedOut = blindWaitOver;
        string tailDestNote = knownFromFenceFallback ? destNoteBase + " [울타리 안 후보가 없어 울타리 밖 우회 출구 허용]" : destNote;
        string wwhy = (dest ? sw + ":" + tailDestNote + DestStateWords.WaitTail(dst, resting) : "") + (resting == 0 ? (dest ? "" : tailHead) + " 걸어서도 파서도 갈 새 곳이 없고 가 본 출구도 다 다녀옴(위쪽에 사실로 알림)"
            : destRest != "" ? $" 아는 길 {destRest}을(를) 잠시 뺐고 다른 고를 것이 없어 풀리기를 기다림" : $"{tailHead} 지금 고를 것은 없고 잠시 뺀 것 {resting}개가 풀리기를 기다림") + noRetreat + noFood;
        if (farOpen) wwhy = wwhy.Replace("(위쪽에 사실로 알림)", "") + (far.Found == FarFound.Resting ? " — 먼 새 땅은 모두 잠시 뺀 것이라 풀리기를 기다림" : far.Found == FarFound.Error ? " — 먼 새 땅 찾기가 실패해 잠시 쉼" : " — 먼 새 땅은 아직 찾는 중");
        else if (destFarSearching) wwhy = wwhy.Replace("(위쪽에 사실로 알림)", "") + " — 먼 목적지 전역 보행 경로를 아직 찾는 중";
        bool canWalkKnown = HasWalkableKnown(known) && !nearLooking;
        if (canWalkKnown && noRetreat == "")
        {
            if (blindWaitOver && resting == 0)
                pick.Notes += $" 못 본 곳 파기 탐색 대기가 상한({P.BlindPendingMaxWaitSeconds:F0}초)을 넘어 사실로 보고함.";
            if (follow) pick.Nothing = false;
            int k = dest && hasDest
                ? KnownExitNearest(rows, known, destX, destY)
                : KnownExitDraw(known, pick);
            string walkWhy = follow && resting == 0
                ? $"{tailHead} 가 본 출구로 걸으며 살핌" + noRetreat + noFood
                : wwhy + " — 그동안 가 본 출구로 걸으며 살핌";
            _farSearchSince = -1f;
            var walkPick = Take(k, "M-기다리며걸음", walkWhy, CatExplore, "known-exit");
            if (knownFromFenceFallback && CommitCat == CatExplore) _commitFenceOk = true;
            return walkPick;
        }
        if (!travelRuns && followWaitSpotId >= 0
            && !(f.ActiveMoveTacticBlock == MoveTacticBlock.FledPush && f.MoveTacticFledSpotId == followWaitSpotId))
            return DangerWait(RuleDangerWait, $"{sw}: 도주 구역을 피해 갈 길이 없어 안전거리 대기", followWaitSpotId);
        if (BackOnly || (known.Count > 0 && !canWalkKnown)) wwhy += " — 남은 출구는 직전에 머문 방으로 돌아가는 것뿐이라 서 있음";
        if (travelRuns) wwhy = $"{tailHead} 탐색이 도는 동안에는 새로 고를 출발 줄이 없음" + noRetreat + noFood;
        else if (f.BlindPending && !blindWaitOver && resting == 0) wwhy = wwhy.Replace("(위쪽에 사실로 알림)", "") + " — 못 본 곳으로 파 들어갈 길을 찾는 중이라 기다림";
        else if (blindWaitOver && resting == 0)
        {
            wwhy += " — 못 본 곳 파기 탐색 대기 상한 초과";
            pick.Notes += $" 못 본 곳 파기 탐색 대기가 상한({P.BlindPendingMaxWaitSeconds:F0}초)을 넘어 사실로 보고함.";
        }
        else if (MoveBlindRules.RoundWait(f.BlindRoundFor) && resting == 0) wwhy = wwhy.Replace("(위쪽에 사실로 알림)", "") + $" — 못 본 곳 끝을 차례로 보는 중이라 기다림(한 바퀴 {(int)f.BlindRoundFor}초째, 상한 {(int)MoveBlindRules.RoundWaitSeconds}초)";
        if (farRuns && stop >= 0) return Take(stop, "M-탐색멈춤", wwhy + " — 놓은 먼 목적지로 걷던 것을 멈춤", null, "");   // (a far walk kept is gone on with above)
        if (dropped && stop >= 0) { ClearDestRest(pick, f); return Take(stop, "M-탐색멈춤", wwhy + " — 가던 출구를 뺐으니 도는 탐색을 멈추고 선 자리에서 다시 고름", null, ""); }
        bool wrongFollowRunning = follow && running && f.RunningKey.StartsWith("follow:", StringComparison.Ordinal) && (f.RunningKey != f.HostKey || !f.HostVisible);
        bool takeoverHuntWaitTail = dest && f.Step == GoalKind.Hunt && !f.WorkApproach && IsHuntWaitKey(f.RunningKey);
        bool wrongDestRunning = dest && running && DestWalkKey(f.RunningKey) && !DestWalkMatches(f, rows) && !takeoverHuntWaitTail
            || running && IsDestFarKey(f.RunningKey) && (!dest || huntDestSwitch || !DestFarMatches(f, rows))
            || running && IsFarKey(f.RunningKey) && (f.Step != GoalKind.Explore || f.WorkApproach);   // a far walk is an exploration's alone
        if (wrongFollowRunning && !f.HostVisible && stop >= 0)
        {
            ClearCommit();
            pick.Nothing = false;
            pick.BlindPendingTimedOut = false;
            ClearDestRest(pick, f);
            return Take(stop, "M-탐색멈춤", "따라가기: 대상이 화면 밖으로 나가 근접 따라가기를 멈추고 목적지 이동으로 전환", null, "");
        }
        else if (wrongDestRunning && stop >= 0)
        {
            ClearCommit();
            pick.Nothing = false;
            pick.BlindPendingTimedOut = false;
            ClearDestRest(pick, f);
            return Take(stop, "M-탐색멈춤", wwhy.Replace("(위쪽에 사실로 알림)", "(멈춘 뒤 선 자리에서 다시 봄)") + " — 현재 목적지와 맞지 않는 이전 이동을 멈춤", null, "");
        }
        else if (contGraveHazard && stop >= 0)
        {
            ClearCommit();
            pick.Nothing = false;
            pick.BlindPendingTimedOut = false;
            ClearDestRest(pick, f);
            return Take(stop, "M-위험바닥무덤중단", $"{sw}: 진행 중인 내 무덤 열기가 피해 바닥에 걸려 중단", null, "");
        }
        else if (cont >= 0 && !wrongFollowRunning && !runningNonWalkOnlyDig && !wrongDestRunning && !contGraveHazard) { ClearDestRest(pick, f); return Take(cont, "M-하던일유지", wwhy + " — 하던 일은 이어 감", null, ""); }
        if (stop >= 0 && f.Standing) { ClearCommit(); pick.Nothing = false; pick.BlindPendingTimedOut = false; ClearDestRest(pick, f); NoteStop(now, P); return Take(stop, "M-탐색멈춤", wwhy.Replace("(위쪽에 사실로 알림)", "(멈춘 뒤 선 자리에서 다시 봄)") + " — 서서 기다리기만 하는 탐색을 멈춤", null, ""); }
        if (blindHold) _blindWaitSince = nextBlindWait;
        if (wait >= 0) return Take(wait, "M-기다림", wwhy, null, "");
        pick.Rule = "M-할일없음"; pick.Why = wwhy + stepNote; Count(pick.Rule);
        return pick;
    }

    // A ready destination waits twice as long for its row.
    bool FarLate(FarMoveFacts far, MoveRunParams P, float now)
        => _farSearchSince >= 0f && now - _farSearchSince >= P.FarSearchWaitSeconds * (far.Found == FarFound.Ready ? 2f : 1f);

    bool IsExploreNoKnownExit(MoveRunFacts f, MoveRunParams P, float now)
    {
        var far = f.Step == GoalKind.Explore && !f.WorkApproach ? f.Far : null;
        return far != null && far.Found != FarFound.Zero && far.Found != FarFound.ZoneShut && far.Found != FarFound.Error
            && (far.Found == FarFound.Ready || far.Found == FarFound.Asking || !FarLate(far, P, now));
    }

    static int EstimateDetourExitSteps(MoveRow r, MoveRunFacts f)
    {
        int steps = r.Path > 0 ? r.Path : r.GateSteps >= 0
            ? r.GateSteps + Math.Max(0, r.ToHeadOut >= 0 ? r.ToHeadOut : r.ToHead) : (int)Math.Round(r.Dist);
        var target = RowTarget(r);
        return f.HasDest ? steps + Round(Tiles(target.x, target.y, f.DestX, f.DestY)) : steps;
    }

    public DetourDryExitPreview PreviewDetourDryExits(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P,
        bool gate, string bouncedKey, Func<MoveRow, bool> extraBlocked = null)
    {
        var result = new DetourDryExitPreview { BestExitIndex = -1, BestEstSteps = int.MaxValue };
        var pf = PreviewReturn(f, P);
        pf.RelaxDetourDry = true;
        pf.PreviewClearLoop |= f.ActiveMoveTacticBlock != MoveTacticBlock.DetourDry || !SameDryActivation(f);
        float now = pf.Now;
        bool follow = !pf.WorkApproach && pf.Step == GoalKind.Follow;
        if (follow)
            pf.FollowFledIgnore = (pf.Way ?? Way).PeekFollowCloseIgnore(pf.GoalRev, pf.HostKey, pf.HostKnown, pf.X, pf.Y, pf.HostX, pf.HostY);
        bool followDest = follow && pf.HostKnown && !pf.HostNear && (!pf.HostVisible || FollowVisibleNeedsDest(rows, pf, now, P));
        bool dest = IsDest(pf.Step) || pf.WorkApproach || followDest;
        bool running = !string.IsNullOrEmpty(pf.RunningKey);
        float hpFrac = pf.MaxHp > 0 ? pf.Hp / (float)pf.MaxHp : 1f;
        bool carefulNow = hpFrac <= P.FleeHpStart ? true : hpFrac >= P.FleeHpEnd ? false : Careful;
        var heldFailures = PeekHeldExitFailures(pf, P, out pf.PreviewGiveUpHead);
        bool PeekExitBase(MoveRow r) => !DeadEndExit(r) && !RowNearEnemy(r, carefulNow, P.DangerTiles)
            && (heldFailures == null || !heldFailures.Contains(r.ExKey))
            && (extraBlocked == null || !extraBlocked(r)) && IsRowUsablePeek(r, pf, now, gate, dest || follow, running);

        // A usable turn limits the choice even if that turn itself cannot be used for a dry detour.
        var exits = new HashSet<MoveRow>();
        bool asks = false;
        foreach (var r in rows)
        {
            if ((r.Kind != "explore" && r.Kind != "travel_turn") || !PeekExitBase(r)) continue;
            if (r.Kind == "travel_turn") asks = true;
            if (!r.Entrance && (string.IsNullOrEmpty(bouncedKey) || r.ExKey != bouncedKey)) exits.Add(r);
        }
        Func<MoveRow, bool> candidate = r => (!asks || r.Kind == "travel_turn") && exits.Contains(r);
        // The boundary can run before DriftLook updates the nearest and current distances.
        float fence = dest && pf.HasDest ? BuildFence(pf.DestX, pf.DestY, Tiles(pf.X, pf.Y, pf.DestX, pf.DestY), P, follow) : -1f;
        bool fenced = false;
        foreach (var r in rows)
        {
            if (!candidate(r) || r.EntryDamageFloor) continue;
            result.OtherDryExits++;
            if (dest && DriftAway(r, pf, P, fence)) fenced = true;
        }
        if (result.OtherDryExits == 0) return result;
        int knownPicks = PreviewKnownExitPicks(rows, pf, P, dest, follow);

        int PickExit(Func<MoveRow, bool> usable)
        {
            var ask = new ExploreAsk
            {
                Asks = asks, Usable = usable, GivenUpOnly = true, IsDest = dest || follow,
                Dest = (dest || follow) && pf.HasDest ? (pf.DestX, pf.DestY) : ((float x, float y)?)null,
                NearestKnownExit = dest, NoKnownExit = IsExploreNoKnownExit(pf, P, now),
            };
            int walkNew = ResolveWalkNew(rows, pf, P, ask, mutate: false, out var known, out _, out _, out _, out _, out _, out _);
            if (walkNew >= 0) return walkNew;
            if (!CanPickKnownExit(ask, P, knownPicks)) return -1;
            FilterKnownExits(rows, known, pf, ask, readOnly: true);
            if (known.Count == 0) return -1;
            if (ask.NearestKnownExit && ask.Dest.HasValue) return KnownExitNearest(rows, known, pf.DestX, pf.DestY);
            // Estimate the cheapest known exit without consuming the executor's random draw.
            int best = -1, steps = int.MaxValue;
            foreach (int i in known)
            {
                int estimate = EstimateDetourExitSteps(rows[i], pf);
                if (best < 0 || estimate < steps) { best = i; steps = estimate; }
            }
            return best;
        }

        int index = PickExit(r => ExploreUsable(r, candidate, dest, pf, P, fence));
        if (index < 0 && dest && P.DriftTiles > 0f && pf.HasDest && fenced) index = PickExit(candidate);
        if (index >= 0)
        {
            result.HasExitDetour = true;
            result.BestExitIndex = index;
            result.BestEstSteps = EstimateDetourExitSteps(rows[index], pf);
        }
        return result;
    }

    // Read-only row usability check shared with PreviewBoundaryFlags without mutating failure-memory or spot caches.
    private bool IsRowUsablePeek(MoveRow r, MoveRunFacts f, float now, bool gate, bool destOrFollow, bool running)
    {
        if (r == null) return false;
        if (f.DestWalkOnly && r.Kind == "dig" && !r.WalkOnly) return false;
        if (r is MoveRunRow er && er.Explosive) return false;
        if (r is MoveRunRow fwr && fwr.WayLost && !(fwr.FollowHost && fwr.Key == _followWayLostReleasedKey)) return false;
        if (Excluded(r.ExKey, now)) return false;
        if (running && r.Key == f.RunningKey) return false;
        if (WayAskPeekReadOnly(r, f, now).Skip) return false;
        if (SpotOut(r, f, gate, destOrFollow, now, readOnly: true) != "") return false;
        return true;
    }

    private WayVerdict WayAskPeekReadOnly(MoveRow r, MoveRunFacts f, float now)
    {
        bool exit = r.Kind == "explore" || r.Kind == "travel_turn";
        if (!exit && r.Kind != "dig") return default;
        bool named = !exit && r is MoveRunRow nr && nr.Dest;
        if (named && !f.HasDest) return default;
        var mem = f.Way ?? Way;
        var wayNow = new WayNowAt(f.WayNow ?? _wayNow, now);
        var at = exit ? WayPlace.Exit(r.Mouth ?? new[] { (Round(r.X), Round(r.Y), -1) }, r.ExKey)
            : named ? WayPlace.Tile(Round(f.DestX), Round(f.DestY), 0f, false, r.ExKey) : WayPlace.Tile(Round(r.X), Round(r.Y), 0f, r.Blind, r.ExKey);
        return mem.PeekAsk(named ? WayChooser.Named : WayChooser.Code, at, wayNow, RowAsk);
    }

    // Non-destructive boundary preview used before mutating state to detect wall-cap stall and imminent oscillation/head-loss.
    public void PreviewBoundaryFlags(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P, out bool wallCapStalled, out bool oscOrHeadLost)
    {
        wallCapStalled = false;
        oscOrHeadLost = false;
        if (rows == null || f == null || P == null) return;
        float now = f.Now;
        bool follow = !f.WorkApproach && f.Step == GoalKind.Follow;
        if (_away || follow) f = PreviewReturn(f, P);
        if (follow)
            f.FollowFledIgnore = (f.Way ?? Way).PeekFollowCloseIgnore(f.GoalRev, f.HostKey, f.HostKnown, f.X, f.Y, f.HostX, f.HostY);
        bool running = !string.IsNullOrEmpty(f.RunningKey);
        bool exploring = running && f.RunningKey == CommitRunKey && CommitCat == CatExplore && !_commitFenceOk;
        bool followDest = follow && f.HostKnown && !f.HostNear && (!f.HostVisible || FollowVisibleNeedsDest(rows, f, now, P));
        bool dest = IsDest(f.Step) || f.WorkApproach || followDest;

        bool canWallCap = dest && !f.DestWalkOnly && !exploring;
        int wallWalkIdx = -1;
        if (canWallCap)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i] is MoveRunRow d && d.Dest)
                {
                    int wCnt = d.Way.HasValue ? d.Way.Value.KnownWalls.Total : (d.DestWalls >= 0 ? d.DestWalls : 0);
                    if (wCnt > P.BreakMaxWalls && wCnt <= AIMoveTactic.DigThroughMaxWalls)
                    {
                        wallWalkIdx = i;
                        break;
                    }
                }
            }
        }
        bool repeated = !_away && _repN >= P.RepeatPicks && _repKey != "";
        bool looped = !_away && _loop.Count >= P.LoopPicks;
        bool runningDest = running && f.RunningKey == CommitRunKey && CommitCat == CatDest;
        bool checkHead = !follow && !runningDest && HeadOn && !f.PreviewDropHead
            && Tiles(f.X, f.Y, HeadX, HeadY) > P.HeadArriveTiles;
        if (wallWalkIdx < 0 && !repeated && !looped && !checkHead) return;

        bool gate = f.MaxHp > 0 && f.Hp >= (f.FightSpotParams ?? FightSpotParams.Default).GateHp * f.MaxHp;
        bool PeekUsable(MoveRow r) => IsRowUsablePeek(r, f, now, gate, dest || follow, running);

        bool osc = repeated;
        if (!osc && looped)
        {
            var keys = new List<string>();
            float x0 = float.MaxValue, x1 = float.MinValue, y0 = float.MaxValue, y1 = float.MinValue;
            int valid = 0, back = 0;
            string prev = null;
            for (int i = 0; i < _loop.Count; i++)
            {
                var e = _loop[i];
                if (now - e.t > P.LoopWindowSeconds) continue;
                valid++;
                if (!keys.Contains(e.k)) keys.Add(e.k);
                else if (e.k != prev) back++;
                prev = e.k;
                if (e.x < x0) x0 = e.x; if (e.x > x1) x1 = e.x;
                if (e.y < y0) y0 = e.y; if (e.y > y1) y1 = e.y;
            }
            if (valid >= P.LoopPicks && (keys.Count <= P.LoopExits || back >= keys.Count) && Math.Max(x1 - x0, y1 - y0) <= P.MoveTiles)
                osc = true;
        }

        if (!osc && checkHead)
        {
            bool asks = false;
            for (int i = 0; i < rows.Count; i++) if (rows[i].Kind == "travel_turn" && PeekUsable(rows[i])) { asks = true; break; }
            var ask = new ExploreAsk
            {
                Asks = asks,
                Usable = r => ExploreUsable(r, PeekUsable, dest, f, P),
                GivenUpOnly = true,
                IsDest = dest,
                Dest = dest && f.HasDest ? (f.DestX, f.DestY) : ((float x, float y)?)null,
            };
            int walkNew = ResolveWalkNew(rows, f, P, ask, mutate: false, out _, out _, out int backIdx, out _, out _, out _, out _, out bool headGiveUpImminent);
            if ((backIdx >= 0 && walkNew < 0) || headGiveUpImminent)
                osc = true;
        }

        oscOrHeadLost = osc;

        if (wallWalkIdx >= 0 && PeekUsable(rows[wallWalkIdx]))
        {
            bool askRows = false;
            for (int i = 0; i < rows.Count; i++) if (rows[i].Kind == "travel_turn" && PeekUsable(rows[i])) { askRows = true; break; }
            bool anyNewExit = false;
            bool hasDryNewExit = false;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (!((r.Kind == "explore" || r.Kind == "travel_turn") && (!askRows || r.Kind == "travel_turn") && !r.Entrance && r.ExitMark == AIExploreJudge.ExitNew && PeekUsable(r))) continue;
                if (ExploreUsable(r, PeekUsable, dest, f, P) && !BackToGivenUpCore(r, f, P, out _, readOnly: true))
                {
                    anyNewExit = true;
                    if (!r.EntryDamageFloor) { hasDryNewExit = true; break; }
                }
            }
            bool hasHazardBounce = HazardExitBounceCount(now, out _, out _) > 0 || HazardPathBounceCount(now, out _) > 0;
            if (anyNewExit && (!hasDryNewExit || osc || hasHazardBounce))
                wallCapStalled = true;
        }
    }

    private MoveRunPick PreviewBoundary(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P)
    {
        var pick = new MoveRunPick { Seed = Seed };
        PreviewBoundaryFlags(rows, f, P, out bool wallCapStalled, out bool oscOrHeadLost);
        pick.WallCapStalled = wallCapStalled;
        pick.OscillationOrHeadLostImminent = oscOrHeadLost;
        return pick;
    }

    // Picks or continues opening a safe own grave within maxDist when healthy and clear of threats.
    private MoveRunPick TryPickOwnGrave(IList<MoveRow> rows, MoveRunFacts f, MoveRunParams P,
        bool running, int cont, bool contGraveHazard, bool gate, float now, string sw,
        float maxDist, bool checkHuntFled, Func<MoveRow, bool> usable,
        Func<int, string, string, string, string, MoveRunPick> take)
    {
        if (Careful || f.OneHitNear) return null;
        if (running && f.RunningKey == CommitRunKey && CommitCat == CatFollowGrave && cont >= 0
            && !rows[cont].InHotZone && !contGraveHazard
            && (!checkHuntFled || !Way.PeekDanger(f.X, f.Y, rows[cont].X, rows[cont].Y, gate, now, FightSpotParams.Default, out _, out _, rows[cont].Route)))
            return take(cont, "M-내무덤열기계속", $"{sw}: 내 무덤 열기가 돌고 있어 이어 감", null, CommitTier);
        int graveIdx = -1;
        float graveDist = float.MaxValue;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!(rows[i] is MoveRunRow gr) || !gr.OwnGrave || gr.GraveHazard) continue;
            if (gr.Dist > maxDist || gr.Dist >= graveDist) continue;
            if (IsGraveHazardCooling(gr.ExKey, now) || !usable(gr)) continue;
            if (checkHuntFled && Way.PeekDanger(f.X, f.Y, gr.X, gr.Y, gate, now, FightSpotParams.Default, out _, out _, gr.Route)) continue;
            graveIdx = i;
            graveDist = gr.Dist;
        }
        if (graveIdx >= 0)
        {
            string why = float.IsPositiveInfinity(maxDist)
                ? $"{sw}: 보이는 내 무덤이 있어 먼저 엶"
                : $"{sw}: 가까운({graveDist:F1}칸) 내 무덤이 있어 먼저 엶";
            return take(graveIdx, "M-내무덤열기", why, CatFollowGrave, "grave");
        }
        return null;
    }

    // new ground known already: seen from another door its nearest tile differs a little
    static bool Known(IReadOnlyList<(int x, int y)> places, (float x, float y) t)
    {
        if (places != null) foreach (var p in places) if (Math.Max(Math.Abs(p.x - t.x), Math.Abs(p.y - t.y)) <= MoveBlindRules.ClusterTiles) return true;
        return false;
    }

    static WayValue RowWay(MoveRunRow r, float now)
        => r.Way ?? AIWayRules.FromKnown(r.DestSteps >= 0 ? r.DestSteps : 0, new WayWalls(r.DestWalls >= 0 ? r.DestWalls : 0), 0f, 0, 0f, now);

    static bool OutsideUnjudged(MoveRunFacts f)
        => f.HasDest && !f.DestJudged && Math.Max(Math.Abs(f.DestX - f.X), Math.Abs(f.DestY - f.Y)) > AIWindowLeg.Radius;

    static void ClearDestRest(MoveRunPick pick, MoveRunFacts f)
    {
        if (pick.DestState == null || pick.DestState.Kind != DestStateKind.Resting) return;
        pick.DestState.Kind = OutsideUnjudged(f) ? DestStateKind.Unknown : DestStateKind.NoWay;
    }
}

// The goal kinds the move rules run, and the move area's rules that need no state. The brain's wiring (AIBrain.MoveScript.cs)
// calls MoveRunState.Decide.
public sealed class MoveStepRules
{
    public static readonly MoveStepRules It = new MoveStepRules();
    MoveStepRules() { }
    // an on/off switch file pair: the off file wins, then the on file, else the default (AITestSwitches: salvtake)
    public static bool SwitchOn(bool defaultOn, bool onFile, bool offFile) => !offFile && (onFile || defaultOn);
    public static int JudgeKeyTrapped(int key) { unchecked { return key * 31 + 0x6A09E667; } }
    // Keeps a cached closed-way verdict while fresh and within movement tolerance.
    public static bool RoundKept(bool found, float ageSeconds, int moved, int wayTiles, float dist, bool planCKeep)
        => found ? ageSeconds <= 5f && moved <= (planCKeep ? Math.Max(2, wayTiles / 10) : 2)
            : ageSeconds <= 10f && moved <= Math.Max(6, (int)(dist / 8f));
    // Exploration, goto, home, grave, and follow steps.
    public bool Owns(GoalKind kind) => kind == GoalKind.Explore || MoveRunState.IsDest(kind) || kind == GoalKind.Follow;
    // When the build makes map-verdict dig choices for a goto / home / grave step: the
    // move rules are in charge of when it has no walk to the destination (AIBrain.Candidates.Explore.cs; the walk is in the craft
    // list lCraft, a goal dig), or the rules want a way out (MoveScriptWayOut). While a walk runs the verdict is not asked
    // (JudgeDigs: not while a TunnelSkill runs). The exploration step has its own branch (AIExploreJudge.DigsOffered).
    public static bool DestDigs(bool inCharge, GoalKind kind, bool destWalkRow, bool wayOut) => inCharge && MoveRunState.IsDest(kind) && (wayOut || !destWalkRow);
    // Opens observed-map dig choices for follow when no direct follow, blocker, or destination walk is usable.
    public static bool FollowDigs(bool inCharge, GoalKind kind, bool hostKnown, bool hostNear,
        bool runningFollow, bool hasUsableFollowHost, bool hasUsablePathBlocker, bool hasUsableDestWalk, bool wayOut)
        => inCharge && kind == GoalKind.Follow
           && hostKnown && !hostNear
           && !runningFollow
           && (wayOut || (!hasUsableFollowHost && !hasUsablePathBlocker && !hasUsableDestWalk));
}

// 이동 갇힘 파나감 2 (HEAD 2026-11-16): the dig keys a trapped build offered, per character — a walk of such a key keeps no wall
// closed (AIBrain.MoveScriptCloseWall). Every judging build starts afresh (Judged); a key counts for Seconds after its mark (the
// pick and the walk's start come within it; a key left over from an old build does not open a later walk)
public sealed class TrappedDigs
{
    public const float Seconds = 30f;
    private readonly Dictionary<string, (HashSet<string> keys, float at)> _by = new Dictionary<string, (HashSet<string>, float)>(StringComparer.Ordinal);
    public void Judged(string who, float now) => _by[who ?? ""] = (new HashSet<string>(StringComparer.Ordinal), now);
    public void Mark(string who, string key, float now)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (!_by.TryGetValue(who ?? "", out var e)) e = (new HashSet<string>(StringComparer.Ordinal), now);
        e.keys.Add(key); _by[who ?? ""] = (e.keys, now);
    }
    public bool Open(string who, string key, float now) => key != null && _by.TryGetValue(who ?? "", out var e) && now - e.at <= Seconds && e.keys.Contains(key);
}
