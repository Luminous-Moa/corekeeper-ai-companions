// AIGatherScript — the gather step run by code rules instead of the decision model (채집 스크립트 2026-11-11; user decision
// "채집 판단모델 빼는 작업 해줘"; ground: work/2026-11/2026-11-11-판단위치시뮬 — rules only 52/0/5 against the model's 42/11/4 on
// 57 scenes, rule table w4 R1·R3~R6). Unity-free (core-tests GS).
//
// The brain builds its choices exactly as for the model (only what the character saw: the view, its memory, its observed
// map) and hands them here as rows; this picks one row, or none. The first rule that holds wins:
//   R1  danger → retreat           (low health or a one-hit enemy near, an enemy within DangerTiles, a retreat offered)
//   R3  low health → eat           (no enemy near, a healing food offered)
//   R4  hungry → eat               (a food offered)
//   G   keep what was started      (minimum hold; a gather run goes on, an exploration goes on until a target shows)
//   R6a a visible goal target      (weighted random among those about as near as the nearest)
//   R6b a remembered goal target
//   R6p a goal step of another kind the build offers
//   R5t only main-goal targets the tool cannot break are left → the step ends blocked (goal_stalled)
//   R6c walk to new ground → R6d dig to new ground → R6e dig out to known ground → R6f a known exit (a few times)
//   R5  nothing left / self-recovery used up → ask the upper LLM once per ReplanGapSeconds, and go on meanwhile
// 이동탐험 커밋 2 (2026-11-13): R6c~f, the head-keep, the two wander watches and their fields are the move side's now, one
// class above each gather class (Core/AIMoveScript.cs: MoveScriptState.ExploreStep / WanderWatch / KnownExitDraw /
// DeadEndExit, MoveRow, MoveFacts, MovePick, MoveScriptParams) — this script calls them with its own Usable, Take, words
// and pull cell, and picks as it did.
// The failure memory (Core/AIWayMemory.cs, the member's — MoveScriptState.Way): the exits and the digs with a place are asked
// (a live record leaves the row out, said in '잠시 뺀 것'); the script tracks its own failed WayIds for single-retry allowance.
// Self-recovery (so that a failure is not handed to the upper LLM each time): a failed choice is left out for
// FailExcludeSeconds and the next one tried; MaxTargetTries failed targets in a row rest the targets for a while (the
// exploration takes over); no progress for StallSeconds (or the no-progress watch) leaves the current choice out and
// steps on: another target → another exit → digging. Only after MaxSelfSteps such steps the upper LLM is asked.
using System;
using System.Collections.Generic;
using System.Text;

// Every threshold, hold time and try count in one place. For(memberId) is where a character gets its own later; now
// every character has Default.
public sealed class GatherScriptParams : MoveScriptParams
{
    // the interrupts (R1 · R3 · R4), the holds, the leave-out times, the clocks and the upward gap are the frame's (StepScriptParams);
    // the wander watches, the stall times, the known-exit tries, the head-keep and the exits' score are the move side's
    // (MoveScriptParams, Core/AIMoveScript.cs); what follows is the gather script's own
    // 실기 1 (C: at health 20/107 back to the wall beside the fight 0.8 s after it): in the danger state a place within
    // FightAvoidTiles of where the fight just was is left out like a place beside an enemy
    public float FightAvoidTiles = 10f;
    public float SimilarTiles = 3f;                // targets within this of the nearest are "about as good"
    public float GroupWeight = 2f;                 // a group of the same kind weighs this much against a single target
    public float DoneExcludeSeconds = 45f;         // a choice that ended "done" without a gain is not taken again at once
    public int MaxTargetTries = 3;                 // failed targets in a row before the targets rest
    public float TargetCoolSeconds = 20f;
    // 채집 동선 2026-11-11 (user play 1: "뻔히 보이는 광석 안캐고 다른데 가서 캔 다음 다시 와서 캐는 … 동선이 너무 비효율적"). RouteOrder
    // false is the choosing as it was (weighted random within SimilarTiles, a remembered run left for any visible target,
    // every failed / gainless target left out at once) — kept for the before / after comparison of core-tests GRO.
    public bool RouteOrder = true;
    public float TieTiles = 0.5f;                  // targets whose way costs within this of the cheapest are "the same": only those are drawn among
    public float WallTiles = 1f;                   // a wall (root, object) to break on the way counts as this many tiles of walking: cost = tiles walked + cells broken
    // a target that runs is left only for a visible one whose way costs at most DetourShare of what is left to the running
    // one; a near piece of work (visible tier) also only when it lies on the way (at most DetourExtraTiles longer through it).
    // A remembered run (a trip) takes any visible target that near: left behind it would be a walk back later.
    public float DetourShare = 0.5f, DetourExtraTiles = 3f;
    public float DetourMinLeftTiles = 4f;          // with the running target this near (it is being mined, or about to be) nothing is taken first
    // a target that failed or ended without a gain is taken again at once while the build still offers it (it is in view
    // and has a way); SameTargetTries such ends of one target in a row leave it out (FailExcludeSeconds / DoneExcludeSeconds).
    // A tool-short failure leaves it out at once.
    public int SameTargetTries = 2;
    // 채집 손 규칙 (Core/AIGatherHand.cs): Q1 (a trip to a remembered goal target) and Q2 (off-goal ore on the way).
    // Q1 (a trip to a remembered goal target): the values fitted on train in the yes / no test (analyze.mjs) + the put-off line
    public float Q1NearCost = 40f, Q1NewTiles = 30f, Q1DigExtra = 5f, Q1Hp = 0.35f, Q1HpBack = 0.50f, Q1DeferYesSeconds = 120f;
    public float HandAskSeconds = 60f;             // lines 1 · 4 'no' this long with no goal item: said upward once (2-4)
    public float Q1NoTargetSeconds = 10f;          // no remembered goal target this long: the put-off clock starts over (2-3)
    // Q2 (an ore outside the goal on the way): bag · aimed enemy · health · (extra tiles + Q2WallTiles × walls) against
    // Q2Limit, Q2LimitMany when Q2ManyOres or more of that ore are in view (the second test's ore-count line)
    public int Q2Bag = 1, Q2ManyOres = 5; public float Q2EnemyTiles = 6f, Q2Hp = 0.40f, Q2WallTiles = 2f, Q2Limit = 20f, Q2LimitMany = 30f;
    public float Q2StartSeconds = 2f, Q2LeftTiles = 4f;   // while a goal target runs: only after this long, and only with more than this left to it (3-2)

    public static readonly GatherScriptParams Default = new GatherScriptParams();
    public static GatherScriptParams For(string memberId) => CombatRetreatStepHook.Apply(memberId, Default);
}

// 폭발 벽 2차 C5 (F4), 반영 2: per cluster key the R6x picks of the last DetonateWindow seconds and the leave-out after a
// refused judge — one per character, over every gather goal (GatherScriptState.ShareLimits)
public sealed class DetonateLimits
{
    public readonly Dictionary<string, List<float>> Tries = new Dictionary<string, List<float>>(StringComparer.Ordinal);
    public readonly Dictionary<string, (float until, string why)> Out = new Dictionary<string, (float, string)>(StringComparer.Ordinal);
}

// A walking exit's and a verdict dig's fields (Progress, ExitMark, DigMark, DigOut, DeadEnd, Entrance, Path, X, Y, FX, FY,
// HasFrontier, GateSteps, ToHead, ToHeadOut, Visits) are MoveRow's.
public sealed class GatherRow : MoveRow
{
    public bool Remembered, ComesByItself;
    public int Group = 1;              // targets a gather group covers
    public float FightDist = -1f;      // from the choice's place to where a fight just ended (-1: no fight in the last seconds)
    // 채집 동선: where the target is (MoveRow.X, Y when HasPos) and what its planned way costs — Walk: tiles of the route the
    // build planned (-1: no plan, the straight distance is used), Walls: cells to break on it
    public bool HasPos;
    public int Walk = -1, Walls;
    // 사용자 플레이 2 (쓰러짐 2·3: a dig to a visible copper ore whose way broke a WallNaturalExplosiveBlock, walked into it, down
    // 0.4 s later): the build's way to this dig / the wall of this mine breaks an explosive wall (its hazard fact) — never
    // picked, as the map verdict never offers such a dig to the exploration
    public bool Explosive;
    // 폭발 벽 2차 C5 (detonate2-design 3절): an Explosive dig whose way's explosive wall may be lit and backed off from (the
    // cheap preconditions held: detonate switch, the wall kind measured, the copper pick, no fight, health, the cluster
    // known and not out) — DetonateKey the skill's key (detonate:x,y of the wall E nearest on the way), ClusterKey its
    // cluster (cluster:x,y, the first of its sorted cells); offered at its way's cost + DetonateCost tiles (rule R6x)
    public bool Detonate; public float DetonateCost; public string DetonateKey = "", ClusterKey = "";
    // 채집 손 규칙 (handrule-design.md 1-3): filled by the wiring with the hand rules on (every build in the game); the defaults are
    // the rows as before. Hits: the hits of a dig's planned way (plan.totalHits; -1: Walls × 2). OffOre: a standing mine of
    // an ore wall outside the goal (Side: of an unfilled secondary goal's item), Item that ore, OreSeen the walls of it in
    // view. Rec: a walking exit's own record ("미탐색" / "가봄") and Seen when a remembered ore was seen — for the record only
    public int Hits = -1;
    public bool OffOre, Side; public string Item = ""; public int OreSeen;
    public string Rec = "", Seen = "";
    // 기지벽 (basewall-20261114, Core/AIBaseWalls.cs): a dig's way — walls to break within StandRadius of any world base that are
    // placed walls / all of them (natural ones too); -1: not read (filled by the hand rules' wiring only). Record only (SCRIPT-HAND)
    public int BaseWalls = -1, BaseAnyWalls = -1, BasePlanWalls = -1;   // 개정 1: BasePlanWalls — walls on a member's base edge plan
    public string BaseWallBy = "";   // the breakdown by reason "plan1.made0.mine0" ("": not read)
    // Target cell base-wall marker (-1 not read).
    public int BaseCell = -1;
    // 채집 이어 캐기 (Core/AIGatherMore.cs): filled by the wiring only while the step goes on past its count (GatherFacts.More):
    // More — a target of the step's item or an extra item; MoreOut — why it is left out of the keep-going ("" taken)
    public bool More; public string MoreOut = "";   // gathermore
}

public sealed class GatherFacts : MoveFacts
{
    public int GoalCount;              // SeenCells, WatchStalled, WatchTravelLike, HeadWalk: MoveFacts
    public int ObservedCells = -1;     // 1-tile observed cell count (AITravel.ObservedCount); -1 falls back to SeenCells
    public bool BagFull;               // the bag takes no more of the goal item (no empty slot, no stack of it)
    // 채집 손 규칙 (Core/AIGatherHand.cs): HandQ2 enables Q2; FromAbove marks an upper-decided step (Q1 lines 1 · 2 · 4 · C only, no Q2).
    // PickDur is the durability of the pick the plan mines with (-1 bare hands), PickSpare the other picks' sum; BagEmpty empty slots
    // 0 .. MainEnd (-1 unknown), GoalMissing goal items not in the bag yet; AimedEnemy nearest enemy targeting this character (-1 none);
    // GoalLeft / Downs / HandMore for the record only.
    public bool HandQ2, FromAbove;
    public int PickDur = -1, PickSpare = -1, BagEmpty = -1, GoalMissing;
    public float AimedEnemy = -1f;
    public int GoalLeft = -1, Downs;
    public string HandMore = "";
    public FightSpotParams FightSpotParams;
    // 채집 얻음 셈 (have-fix, 2026-11-13; have-drop.md): GoalCount is the sum of the counted items (the step's item and the
    // materials the build wants now), so it fell when a material stopped being short and left the set. 'Gained' reads
    // the items one by one instead (GoalHave): GoalBag the bag's counts by item (the wiring: the whole bag), GoalItems the
    // items counted now. GoalBag null: GoalCount is the one item (the tests and every caller before)
    public Dictionary<int, int> GoalBag;
    public int[] GoalItems;
    public bool More;   // gathermore: the step reached its count and goes on (Core/AIGatherMore.cs; false: the script as before)
    // 버섯 부수기 무진척: StallObjects — a no-progress step leaves out the objects of the choice too (on in the game: AIBrain.GatherScript.cs;
    // false: the script as before); RunObject — the member key the running gather group works on now (AIGatherSkill.NowKey; "": unknown / not a group)
    public bool StallObjects; public string RunObject = "";
    public bool RunAt; public float RunX, RunY;   // rootfast 뿌리 남은 결함 ③: the running root group's root now (AIGatherSkill.RootNow; false: the running key's tile as before)
    // the goal targets the build left out of its choices for a record of the member's failure memory noted before it began (a way
    // not found, a far walk's stop): their key and cell — no row stands for them. null: none
    public List<(string key, int x, int y)> LeftTargets;
    // the main goal item's targets or their ways that the tool now cannot break were found (the build's tool-short reduction > 0)
    public bool ToolShort;
    // natural floor targets of the goal item were found but no working hoe is available
    public bool HoeShort;
    // non-explorable gather target (e.g. PlayerGrave): never wanders caves or known exits; ends blocked when absent in view.
    public bool NoExplore, NoExploreVisible;
}

// 채집 얻음 셈 (have-fix, 2026-11-13): the goal items' counts at one look, item by item. A gain is the rise of an item over
// its own count at the earlier look — an item that leaves the counted set (a material no longer short) is neither a gain
// nor a loss (its count is still read from the bag), one that comes in starts at its count. Facts without the table
// (GatherFacts.GoalBag null) are the one item One with GoalCount, so every comparison is the old 'GoalCount rose'.
public sealed class GoalHave
{
    public const int One = int.MinValue;   // the one item of facts without the table
    readonly Dictionary<int, int> _counted = new Dictionary<int, int>();   // the items counted at that look → their counts
    Dictionary<int, int> _bag;             // the bag's counts at that look (null: only the counted items are known)
    bool _one;                             // facts without the table (the one number)
    // RiseOverMost only (검수 review-have 고치면 좋음 2): the most of an item while it is out of the counted set, kept until the
    // put-off ends (a new GoalHave) — wood used outside the set and brought back to its most is no gain
    readonly Dictionary<int, int> _gone = new Dictionary<int, int>();
    int Sum { get { int s = 0; foreach (var v in _counted.Values) s += v; return s; } }
    // 검수 review-have 고치면 좋음 3: a look with the table and one without (the wiring's bag read failed) cannot be compared
    // item by item — the sums are compared then, as before the table
    bool Mixed(GoalHave o) => _counted.Count > 0 && o._counted.Count > 0 && _one != o._one;

    public static GoalHave Of(GatherFacts f)
    {
        var h = new GoalHave();
        if (f == null) return h;
        if (f.GoalBag == null) { h._counted[One] = f.GoalCount; h._one = true; return h; }
        h._bag = new Dictionary<int, int>(f.GoalBag);
        if (f.GoalItems != null) foreach (int i in f.GoalItems) h._counted[i] = h.Count(i);
        return h;
    }
    public static GoalHave OfCount(int n) { var h = new GoalHave(); h._counted[One] = n; h._one = true; return h; }

    public int Count(int item) => _bag != null ? (_bag.TryGetValue(item, out int n) ? n : 0) : _counted.TryGetValue(item, out int c) ? c : 0;
    public bool Counts(int item) => _counted.ContainsKey(item);

    // what was gained from this look to a later one: the rise of each item counted here (one counted only later: none)
    public int RiseTo(GoalHave later)
    {
        int s = 0; if (later == null) return 0;
        if (Mixed(later)) return Math.Max(0, later.Sum - Sum);
        foreach (var kv in _counted) s += Math.Max(0, later.Count(kv.Key) - kv.Value);
        return s;
    }
    public int RiseTo(GatherFacts f) => RiseTo(Of(f));

    // the most since a start (손 규칙 개정 3 확인 고치면 좋음 3: a count that fell — stored, used — and rose again is no
    // gain), item by item: each item's rise over its most here, which becomes its most; then the items no longer counted
    // leave (their most kept aside), and the newly counted come in at their count or the most they had before, the higher
    public int RiseOverMost(GatherFacts f)
    {
        var now = Of(f); int s = 0;
        if (Mixed(now))
        {
            // the table came or went (a failed bag read): no item to compare — the sum's rise over the most sum, then the new form
            s = Math.Max(0, now.Sum - Sum);
            _counted.Clear(); _gone.Clear(); _one = now._one;
            foreach (var kv in now._counted) _counted[kv.Key] = kv.Value;
            return s;
        }
        foreach (int k in new List<int>(_counted.Keys))
        {
            int c = now.Count(k), m = _counted[k];
            if (c > m) { s += c - m; _counted[k] = m = c; }
            if (!now.Counts(k)) { _counted.Remove(k); _gone[k] = m; }
        }
        foreach (var kv in now._counted)
            if (!_counted.ContainsKey(kv.Key)) { _counted[kv.Key] = _gone.TryGetValue(kv.Key, out int g) ? Math.Max(g, kv.Value) : kv.Value; _gone.Remove(kv.Key); }
        if (_counted.Count > 0) _one = now._one;
        return s;
    }

    public override string ToString()
    {
        var l = new List<string>(); foreach (var kv in _counted) l.Add((kv.Key == One ? "count" : kv.Key.ToString()) + "=" + kv.Value);
        l.Sort(StringComparer.Ordinal); return "{" + string.Join(",", l) + "}";
    }
}

public sealed class GatherPick : MovePick
{
    // what this look had (for the request upward and the tests; NKnown, WalkNew, DigNew, Notes: MovePick); NVisible -1: an
    // earlier rule decided before they were counted
    public int NVisible = -1, NRemembered; public bool Nothing;
    public StepWhy BlockWhy;
    public int NExplosive;             // 사용자 플레이 2: goal targets of this look not picked for an explosive wall on their way / as their wall
    public int NDetonate;              // 폭발 벽 2차: of those, the ones that may be lit open (Detonate)
    public bool Detonate; public string DetonateNote = "";   // 폭발 벽 2차 C5: the pick lights its way's explosive wall (R6x)
    // the goal targets left out for the failure memory (GatherFacts.LeftTargets) whose record still leaves them out, asked when the
    // script asks upward (their key, the record, the seconds left), the nearest first
    public readonly List<(string key, WayFail rec, float left)> TargetSkips = new List<(string, WayFail, float)>();
    // the keys of those targets '잠시 뺀 것' counts — in TargetSkips, or already by the leave-out table or a row's memory skip
    public readonly HashSet<string> TargetsSaid = new HashSet<string>(StringComparer.Ordinal);
    public bool HasPendingReplan;
    public float PrevReplanAt = -999f;
    public int PrevReplans;
    public bool HandAskChanged;
    public float HandAskAt = -1f;
    public string ReplanReasonHead = "", ReplanReasonTail = "";
    public bool Blocked;   // R5t: the step ends blocked
    public bool HoeMissing; // R5h: natural floor target exists but no working hoe is available
    public bool BagFull;   // R5: the bag takes no more of the goal item, nothing is picked
}

// The seed, the interrupts' state, what was picked, the failure memory, the clocks and the counts are the frame's
// (StepScriptState, Core/AIStepScript.cs); the head, the exit picks (_loop, _rep*), PreferDig and KnownExitPicks are the
// move side's (MoveScriptState, Core/AIMoveScript.cs + Core/AIGatherHead.cs); what follows is the gather script's own.
public sealed partial class GatherScriptState : MoveScriptState
{
    public const string CatTarget = "target";   // CatExplore: MoveScriptState
    public int DoneNoGain; bool _sawGuard;
    const string FightWhy = "방금 싸운 자리 근처";
    // 실기 3: the choices left out beside a fight just over (lifted when the danger state ends) and what left them out before
    readonly Dictionary<string, StepDeferEntry> _fightOut = new Dictionary<string, StepDeferEntry>(StringComparer.Ordinal);
    int _commitGoal; string _doneKey, _doneCat = "";
    // have-fix: the goal items at the commit, item by item (its end's 'gained'; _commitGoal stays for the trip's record)
    GoalHave _commitHave = new GoalHave();
    public int FailsInRow;
    // 채집 동선: HeadKey — the remembered target a trip set out for (kept over a stop at a visible target on the way, until
    // it is reached, fails or is no longer offered); _tryKey / _tryN — ends without a gain of one target in a row
    public string HeadKey = ""; string _tryKey = ""; int _tryN;
    public int Detours, Retries;   // counts of a live comparison: stops on the way, targets taken again after an end without a gain
    int TriedAgain(string key) { if (key == _tryKey) _tryN++; else { _tryKey = key ?? ""; _tryN = 1; } return _tryN; }
    // a tool-short wall, or a dig whose way broke an explosive wall and was refused: not tried again at once
    static bool HardFail(string reason) => !string.IsNullOrEmpty(reason) && (reason.Contains("도구 부족") || AIDetonateRules.IsExplosiveStop(reason));
    public static float CostOf(GatherRow r, GatherScriptParams P) => (r.Walk >= 0 ? r.Walk : r.Dist) + r.Walls * P.WallTiles + (r.Explosive && r.Detonate ? r.DetonateCost : 0f);
    // 폭발 벽 2차 C5 (F4): per cluster, the DetonateSkill starts of the last DetonateWindow seconds (at most DetonateTries) and
    // the clusters left out after a refused judge (all its walls: whichever wall is E, the same key)
    public const int DetonateTries = 2; public const float DetonateWindow = 300f, DetonateOutSeconds = 60f, DetonateCostTiles = 20f;
    // 반영 2 (앞 검수 5): the limits are the character's, kept over goal changes (the brain hands the same DetonateLimits to
    // every new state of the character: ShareLimits) — a new goal does not count a cluster's starts and leave-out again
    DetonateLimits _det = new DetonateLimits();
    public void ShareLimits(DetonateLimits d) { if (d != null) _det = d; }
    Dictionary<string, List<float>> _detTries => _det.Tries;
    Dictionary<string, (float until, string why)> _detOut => _det.Out;
    string _commitCluster = "";
    public string DetonateOutNote;   // the brain logs it once (SCRIPT detonate out …)
    public int DetonateTriesIn(string cluster, float now) { if (!_detTries.TryGetValue(cluster ?? "", out var l)) return 0; l.RemoveAll(t => now - t > DetonateWindow || t > now); return l.Count; }
    public bool DetonateOut(string cluster, float now) => _detOut.TryGetValue(cluster ?? "", out var o) && now < o.until;
    public bool DetonateUsable(GatherRow r, float now) => r.Detonate && !DetonateOut(r.ClusterKey, now) && DetonateTriesIn(r.ClusterKey, now) < DetonateTries && !DetonateHeld(now);
    // 실기 12판 E1b (2449.4 캐기 DONE → 2449.5 R6x, 2450.9 목표 완료): a target that just ended well drops its item a moment later
    // (not seen yet at the next look) — no wall is lit for DetonateAfterDoneSeconds after it; the script waits instead when
    // the lit-open way is all it would take (R6x-캔것기다림), so no warning goes out and no try of the cluster is spent
    public const float DetonateAfterDoneSeconds = 3f;
    float _targetDoneAt = -99f;
    public bool DetonateHeld(float now) => now >= _targetDoneAt && now - _targetDoneAt < DetonateAfterDoneSeconds;
    // R6: the judge's refusal before the hit (at the command, at the stand, after the warning) — no failure of the target
    public static bool DetonateRefused(string reason) => !string.IsNullOrEmpty(reason) && (reason.StartsWith("안 침:", StringComparison.Ordinal) || reason.StartsWith("취소: ", StringComparison.Ordinal) || reason.StartsWith("취소(알림 뒤): ", StringComparison.Ordinal));
    // the tile in a target key: "dig:-30,-7", "mine:3,4", "goto:1,2", a group's first member ("gather:mine:-37,7|mine:-37,8")
    public static bool KeyTile(string key, out float x, out float y)
    {
        x = 0f; y = 0f;
        if (string.IsNullOrEmpty(key)) return false;
        int bar = key.IndexOf('|'); string k = bar >= 0 ? key.Substring(0, bar) : key;
        int c = k.LastIndexOf(':'); if (c < 0) return false;
        var sp = k.Substring(c + 1).Split(',');
        if (sp.Length != 2 || !int.TryParse(sp[0], out int ix) || !int.TryParse(sp[1], out int iy)) return false;
        x = ix; y = iy;
        return true;
    }
    public const int TripZoneRadius = 8;
    public const float TripZoneMinDist = 14f;
    public const float TripZoneRestSeconds = 45f;
    public const float TripZoneMinRestSeconds = 6f;
    public const int TripZoneSeenGain = 8;
    public const float FogHintSeconds = 120f;
    public const int FogHintSeenGain = 24;
    public const string TripZoneRestWhy = "같은 구역 원정 멈춤 뒤 시야 밝히기 쉼";

    sealed class TripZoneRest
    {
        public int X, Y;
        public float At, Until;
        public int SeenAt;
        public readonly Dictionary<string, (int x, int y)> DeferredKeys = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
    }
    readonly List<TripZoneRest> _tripZones = new List<TripZoneRest>();
    bool _hasFogHint;
    int _fogHintX, _fogHintY;
    float _fogHintAt;
    int _fogHintSeen;

    static int ObservedOf(GatherFacts f) => f.ObservedCells >= 0 ? f.ObservedCells : f.SeenCells;

    public bool IsHardDeferred(string exKey, float now) => TryGetDefer(exKey, now, out var e) && e.Kind == DeferKind.HardFail;

    public bool IsTripZoneRested(int x, int y, float dist, float now)
    {
        if (dist <= TripZoneMinDist) return false;
        for (int i = 0; i < _tripZones.Count; i++)
        {
            var z = _tripZones[i];
            if (now >= z.Until) continue;
            if (Math.Max(Math.Abs(x - z.X), Math.Abs(y - z.Y)) <= TripZoneRadius) return true;
        }
        return false;
    }

    public bool IsRememberedResting(string exKey, int x, int y, float dist, float now)
    {
        if (TryGetDefer(exKey, now, out var de))
        {
            if (de.Kind != DeferKind.TripZoneRest) return true;
            return dist > TripZoneMinDist && IsTripZoneRested(x, y, dist, now);
        }
        return IsTripZoneRested(x, y, dist, now);
    }

    public (int x, int y)? FogHint(float now, float meX, float meY, int observedCells = -1)
    {
        if (!_hasFogHint) return null;
        int obs = observedCells >= 0 ? observedCells : _observed;
        if (_fogHintSeen < 0 && obs >= 0) _fogHintSeen = obs;
        bool expired = now - _fogHintAt >= FogHintSeconds;
        bool arrived = !float.IsNaN(meX) && !float.IsNaN(meY) && Tiles(meX, meY, _fogHintX, _fogHintY) <= TripZoneRadius;
        bool opened = obs >= 0 && _fogHintSeen >= 0 && obs - _fogHintSeen >= FogHintSeenGain;
        if (expired || arrived || opened)
        {
            _hasFogHint = false;
            return null;
        }
        return (_fogHintX, _fogHintY);
    }

    bool InAnyActiveZone(int rx, int ry, float now)
    {
        for (int i = 0; i < _tripZones.Count; i++)
        {
            var z = _tripZones[i];
            if (now >= z.Until) continue;
            if (Math.Max(Math.Abs(rx - z.X), Math.Abs(ry - z.Y)) <= TripZoneRadius) return true;
        }
        return false;
    }

    void ReleaseTripZoneDeferIfOnlyZone(string exKey, float now)
    {
        if (TryGetDefer(exKey, now, out var de) && de.Kind == DeferKind.TripZoneRest)
            ReleaseDefer(exKey);
    }

    void PruneZoneDefersOutside(TripZoneRest z, float now)
    {
        if (z.DeferredKeys.Count == 0) return;
        List<string> drop = null;
        foreach (var kv in z.DeferredKeys)
        {
            var p = kv.Value;
            if (Math.Max(Math.Abs(p.x - z.X), Math.Abs(p.y - z.Y)) > TripZoneRadius)
                (drop ?? (drop = new List<string>())).Add(kv.Key);
        }
        if (drop == null) return;
        for (int i = 0; i < drop.Count; i++)
        {
            string k = drop[i];
            var p = z.DeferredKeys[k];
            z.DeferredKeys.Remove(k);
            if (!InAnyActiveZone(p.x, p.y, now)) ReleaseTripZoneDeferIfOnlyZone(k, now);
        }
    }

    void NoteTripStopZone(int tx, int ty, float now, bool setFogHint, int observedCells)
    {
        float until = now + TripZoneRestSeconds;
        TripZoneRest existing = null;
        for (int i = 0; i < _tripZones.Count; i++)
        {
            var z = _tripZones[i];
            if (Math.Max(Math.Abs(tx - z.X), Math.Abs(ty - z.Y)) <= TripZoneRadius) { existing = z; break; }
        }
        if (existing != null)
        {
            existing.X = tx; existing.Y = ty; existing.At = now; existing.Until = Math.Max(existing.Until, until); existing.SeenAt = observedCells;
            PruneZoneDefersOutside(existing, now);
        }
        else
        {
            _tripZones.Add(new TripZoneRest { X = tx, Y = ty, At = now, Until = until, SeenAt = observedCells });
        }
        if (setFogHint)
        {
            _hasFogHint = true; _fogHintX = tx; _fogHintY = ty; _fogHintAt = now; _fogHintSeen = observedCells;
        }
    }

    void ClearTripZoneNear(int tx, int ty, float now)
    {
        if (_hasFogHint && Math.Max(Math.Abs(tx - _fogHintX), Math.Abs(ty - _fogHintY)) <= TripZoneRadius) _hasFogHint = false;
        List<TripZoneRest> removed = null;
        for (int i = _tripZones.Count - 1; i >= 0; i--)
        {
            var z = _tripZones[i];
            if (Math.Max(Math.Abs(tx - z.X), Math.Abs(ty - z.Y)) > TripZoneRadius) continue;
            (removed ?? (removed = new List<TripZoneRest>())).Add(z);
            _tripZones.RemoveAt(i);
        }
        if (removed != null)
            for (int i = 0; i < removed.Count; i++)
                ReleaseTripZoneDefers(removed[i], now);
    }

    void ReleaseTripZoneDefers(TripZoneRest z, float now)
    {
        foreach (var kv in z.DeferredKeys)
            if (!InAnyActiveZone(kv.Value.x, kv.Value.y, now))
                ReleaseTripZoneDeferIfOnlyZone(kv.Key, now);
        z.DeferredKeys.Clear();
    }

    void UpdateTripZones(IList<GatherRow> rows, GatherFacts f, float now)
    {
        int obsNow = ObservedOf(f);
        FogHint(now, f.X, f.Y, obsNow);
        List<TripZoneRest> removed = null;
        for (int i = _tripZones.Count - 1; i >= 0; i--)
        {
            var z = _tripZones[i];
            if (z.SeenAt < 0 && obsNow >= 0) z.SeenAt = obsNow;
            bool expired = now >= z.Until;
            bool opened = now - z.At >= TripZoneMinRestSeconds && obsNow >= 0 && z.SeenAt >= 0 && obsNow - z.SeenAt >= TripZoneSeenGain;
            if (expired || opened)
            {
                (removed ?? (removed = new List<TripZoneRest>())).Add(z);
                _tripZones.RemoveAt(i);
            }
        }
        if (removed != null)
            for (int i = 0; i < removed.Count; i++)
                ReleaseTripZoneDefers(removed[i], now);
        for (int zi = 0; zi < _tripZones.Count; zi++)
        {
            var z = _tripZones[zi];
            if (z.DeferredKeys.Count == 0) continue;
            List<string> drop = null;
            foreach (var kv in z.DeferredKeys)
            {
                var p = kv.Value;
                bool nearNow = Tiles(f.X, f.Y, p.x, p.y) <= TripZoneMinDist;
                bool outsideZone = Math.Max(Math.Abs(p.x - z.X), Math.Abs(p.y - z.Y)) > TripZoneRadius;
                if (nearNow || outsideZone) (drop ?? (drop = new List<string>())).Add(kv.Key);
            }
            if (drop == null) continue;
            for (int di = 0; di < drop.Count; di++)
            {
                string k = drop[di];
                var p = z.DeferredKeys[k];
                z.DeferredKeys.Remove(k);
                if (Tiles(f.X, f.Y, p.x, p.y) <= TripZoneMinDist || !InAnyActiveZone(p.x, p.y, now))
                    ReleaseTripZoneDeferIfOnlyZone(k, now);
            }
        }
        if (rows == null) return;
        for (int ri = 0; ri < rows.Count; ri++)
        {
            var r = rows[ri];
            if (!r.Progress || !r.Remembered || !r.HasPos || string.IsNullOrEmpty(r.ExKey)) continue;
            float dist = Tiles(f.X, f.Y, r.X, r.Y);
            int rx = (int)Math.Round(r.X), ry = (int)Math.Round(r.Y);
            if (dist <= TripZoneMinDist)
            {
                for (int zi = 0; zi < _tripZones.Count; zi++) _tripZones[zi].DeferredKeys.Remove(r.ExKey);
                ReleaseTripZoneDeferIfOnlyZone(r.ExKey, now);
                continue;
            }
            bool covered = false;
            for (int zi = 0; zi < _tripZones.Count; zi++)
            {
                var z = _tripZones[zi];
                if (Math.Max(Math.Abs(rx - z.X), Math.Abs(ry - z.Y)) > TripZoneRadius) continue;
                covered = true;
                if (TryGetDefer(r.ExKey, now, out var cur))
                {
                    if (cur.Kind != DeferKind.TripZoneRest) break;
                    z.DeferredKeys[r.ExKey] = (rx, ry);
                    if (cur.Until >= z.Until) break;
                }
                Defer(r.ExKey, z.Until, DeferKind.TripZoneRest, TripZoneRestWhy, TripZoneRestWhy);
                z.DeferredKeys[r.ExKey] = (rx, ry);
                break;
            }
            if (!covered) ReleaseTripZoneDeferIfOnlyZone(r.ExKey, now);
        }
    }

    public float SkipTargetsUntil;
    bool _has; float _gainAt, _ax, _ay; int _goal, _seen = -1, _observed = -1;
    GoalHave _goalHave = new GoalHave();   // have-fix: the goal items at the last look, item by item (its 'gain'; _goal stays as before)

    readonly Dictionary<int, int> _ownWayFails = new Dictionary<int, int>();
    string _ownRetryLog;
    public string TakeOwnRetryLog() { string s = _ownRetryLog; _ownRetryLog = null; return s; }
    bool IsOwnOnlyFailed(WayFail r) => r != null && r.Reason == WayReason.Failed && _ownWayFails.TryGetValue(r.Id, out int myN) && myN > 0 && r.Count == myN;

    public GatherScriptState(uint seed) : base(seed) { _actNow = WayNotes.ActOther; }
    // Queries failure memory for all non-farm dig/exit reasons.
    static readonly WayAskFor GatherAsk = new WayAskFor { Reasons = AIWayMemory.NonFarmDigReasons };

    public static string ExKeyOf(string kind, string key, string item, int tx, int ty)
    {
        if (kind == "gather_group") return "group:" + item + "@" + tx + "," + ty;                 // the member list in its key changes as it is mined
        if (kind == "explore" || kind == "travel_turn") return "exit:" + tx + "," + ty;            // start / restart / turn through one gate
        return key ?? "";
    }

    // 버섯 부수기 무진척 (실플레이 2026-11-22): the no-progress step left out 'group:Mushroom@28,8' only, and the next look took
    // the same mushroom's single choice 'break:58970' (#220; #153 the same with 'group:Mushroom@10,0' / break:29032) and swung
    // at it from the same cell. A stall leaves out the objects themselves: ObjectKeys are the single-choice keys of what a
    // choice works on (a group's members "break:<index>:<version>" → "break:<index>", "mine:x,y" / "root:x,y" as they are;
    // a single target its own key), and a group with a member left out for no progress is left out too. runObject: the
    // member the running group works on now (GatherFacts.RunObject) — only that one of a group is left out; unknown ("" /
    // null, or not a member): every member (the group as a whole made no progress).
    public const string StallWhy = "진척 없음", StallObjectWhy = "진척 없음(같은 물체)";
    public static List<string> ObjectKeys(string runKey, string exKey, string runObject = null)
    {
        var res = new List<string>();
        if (!string.IsNullOrEmpty(runKey) && runKey.StartsWith("gather:", StringComparison.Ordinal))
        {
            var members = runKey.Substring(7).Split('|');
            if (!string.IsNullOrEmpty(runObject) && Array.IndexOf(members, runObject) >= 0) { res.Add(MemberObjectKey(runObject)); return res; }
            foreach (var m in members) { string k = MemberObjectKey(m); if (k != "" && !res.Contains(k)) res.Add(k); }
        }
        else if (!string.IsNullOrEmpty(exKey) && (exKey.StartsWith("break:", StringComparison.Ordinal) || exKey.StartsWith("mine:", StringComparison.Ordinal) || exKey.StartsWith("root:", StringComparison.Ordinal) || exKey.StartsWith("hoe_tile:", StringComparison.Ordinal)))
            res.Add(exKey);
        return res;
    }
    public static string MemberObjectKey(string member)
    {
        if (string.IsNullOrEmpty(member)) return "";
        if (member.StartsWith("break:", StringComparison.Ordinal)) { var p = member.Split(':'); return p.Length >= 2 ? p[0] + ":" + p[1] : member; }
        return member;
    }
    // 허공 곡괭이질 (실플레이 2026-11-23, Player.log t=243.8 #41): the no-progress step left out 'dig:12,-38' and the same look
    // took 'mine:12,-38' — the same wall cell under another prefix — and swung at it 17.6 s more. A stall leaves out the cells
    // of the choice too, whatever their key's prefix: "cell:x,y" (CellWhy) for each cell in the stalled key and in its object
    // keys (a group's members), and a target row (dig / mine / root / pickup / a group by its members) on such a cell is not
    // taken while it lasts (CellStalled). Exits (explore / travel_turn) are not target rows and are never left out by a cell.
    // Read only with GatherFacts.StallObjects (on in the game; off: the stall step as before).
    public const string CellWhy = "진척 없음(같은 칸)";
    public static string CellKey(int x, int y) => "cell:" + x + "," + y;
    // the cells a key names: "dig:x,y" / "mine:x,y" / "root:x,y" / "goto:x,y" one cell, a group run key "gather:a|b|…" each
    // member's; "group:Item@x,y" (the group's ex key), "break:<index>", an exit or a control none
    public static List<(int x, int y)> KeyCells(string key)
    {
        var res = new List<(int x, int y)>();
        if (string.IsNullOrEmpty(key) || key.StartsWith("group:", StringComparison.Ordinal) || key.StartsWith("exit:", StringComparison.Ordinal)) return res;
        if (key.StartsWith("gather:", StringComparison.Ordinal))
        {
            foreach (var m in key.Substring(7).Split('|')) foreach (var c in KeyCells(m)) if (!res.Contains(c)) res.Add(c);
            return res;
        }
        if (KeyTile(key, out float x, out float y)) res.Add(((int)x, (int)y));
        return res;
    }
    // the cells of a stalled choice: its key's, and those of the objects it worked on (ObjectKeys)
    public static List<(int x, int y)> StallCells(string runKey, string exKey, string runObject = null)
    {
        var res = KeyCells(exKey);
        foreach (var k in ObjectKeys(runKey, exKey, runObject)) foreach (var c in KeyCells(k)) if (!res.Contains(c)) res.Add(c);
        return res;
    }
    bool CellStalled(GatherRow r, float now)
    {
        if (r == null || !TargetKind(r.Kind)) return false;
        foreach (var c in KeyCells(r.Kind == "gather_group" ? r.Key : r.ExKey))
            if (Excluded(CellKey(c.x, c.y), now)) return true;
        return false;
    }

    // a group row one of whose objects is left out for no progress (by its own stall or a stall of a choice holding it)
    // 검수 1 중1: also one left out for a failure (its single choice failed out, or the group's failure named it)
    bool MemberStalled(GatherRow r, float now)
    {
        if (r == null || r.Kind != "gather_group" || string.IsNullOrEmpty(r.Key)) return false;
        foreach (var k in ObjectKeys(r.Key, r.ExKey))
            if (TryGetDefer(k, now, out var e) && e.IsGatherStallOrFail) return true;
        return false;
    }
    public const string FailObjectWhy = "실패(같은 물체)";
    // the object a failed target choice worked on: a group's member at the last look (GatherFacts.RunObject), a single
    // break / mine / root its own key; "" unknown
    string FailObject(string key, string runKey)
    {
        if (!string.IsNullOrEmpty(runKey) && runKey.StartsWith("gather:", StringComparison.Ordinal))
            return !string.IsNullOrEmpty(_runObject) && Array.IndexOf(runKey.Substring(7).Split('|'), _runObject) >= 0 ? MemberObjectKey(_runObject) : "";
        var k = ObjectKeys(null, key);
        return k.Count == 1 ? k[0] : "";
    }
    bool _stallObjects; string _runObject = "";   // GatherFacts.StallObjects / RunObject at the last look (NoteEnd has no facts)
    bool _commitBlind; float _commitX, _commitY;
    void ResetCommit() { _commitBlind = false; ClearCommit(); }

    // 채집 동선: a trip's target that is left out is no longer headed for
    protected override void Excluding(string exKey) { if (exKey == HeadKey) HeadKey = ""; }

    // A skill ended (the brain tells every end while the script's goal runs). status: 0 done, 1 failed, 2 cancelled.
    // head: the failure's short words for the left-out table (AISkill.FailHead: a walk's head, else the reason); null: the reason
    public void NoteEnd(string runKey, int status, string reason, float now, GatherScriptParams P, string head = null, SkillEnd end = SkillEnd.None, int wayId = -1, bool failedUnseen = false, int observedCells = -1)
    {
        if (string.IsNullOrEmpty(runKey) || runKey != CommitRunKey) return;
        string key = CommitKey, cat = CommitCat;
        bool blind = _commitBlind && cat == CatExplore;
        float bx = _commitX, by = _commitY;
        ResetCommit();
        HandEnd(key, cat, status, now);   // 채집 손 규칙: a trip's / an off-ore mine's end (nothing unless the hand rules took one: Core/AIGatherHand.cs)
        // 폭발 벽 2차 C5 (F4, R6): a DetonateSkill the script started — a refused judge leaves its cluster out 60 s (no failure
        // count, no target left out); its end otherwise is no gain to judge (the next look sees the opened way)
        if (runKey.StartsWith("detonate:", StringComparison.Ordinal))
        {
            string cl = _commitCluster; _commitCluster = "";
            if (status == 1 && DetonateRefused(reason))
            {
                _detOut[cl] = (now + DetonateOutSeconds, reason ?? "");
                DetonateOutNote = $"SCRIPT detonate out {cl} {DetonateOutSeconds:F0}s (판정 거절: {reason})";
                return;
            }
            if (status != 1) return;
        }
        if (status == 1 && end == SkillEnd.TargetGone)
        {
            if (key == HeadKey) HeadKey = "";
            return;
        }
        if (status == 1 && cat == CatExplore) DropHead("탐험이 실패함: " + (reason ?? ""), now, true, P);   // 갈래 유지: its new ground is given up for a while
        if (status == 1 && end != SkillEnd.Down && blind) BlindFailed(Round(bx), Round(by), now);
        if (status == 0 && key == HeadKey) HeadKey = "";   // 채집 동선: the trip arrived
        if (status == 0 && cat == CatTarget && (KeyTile(key, out float arrX, out float arrY) || KeyTile(runKey, out arrX, out arrY)))
            ClearTripZoneNear((int)Math.Round(arrX), (int)Math.Round(arrY), now);
        if (status == 1)
        {
            // 채집 동선 (user play 1 #42: a dig failed after 0.5 s on a walk re-planned round an object that came into view;
            // the ore was left out 45 s, its neighbour mined, then it was walked back to): a failed target is left out only
            // when the tool is short or it failed SameTargetTries times in a row — else the next look may take it again
            // 버섯 부수기 검수 1 중1 (StallObjects on): a target someone else took is no failure (it is gone); the tries are
            // counted per object (a group's member worked on, a single target its key), so group → single → group of one
            // mushroom is one object's tries; a break that took no health from any stand leaves its object out at once —
            // its single choice and every group holding it (MemberOut)
            if (_stallObjects && cat == CatTarget && AIBreakStand.IsGoneOther(reason)) return;
            if (end != SkillEnd.Down && wayId >= 0)
                _ownWayFails[wayId] = (_ownWayFails.TryGetValue(wayId, out var c) ? c : 0) + 1;
            string obj = _stallObjects && cat == CatTarget ? FailObject(key, runKey) : "";
            bool noHit = obj != "" && AIBreakStand.IsNoHit(reason);
            bool hard = HardFail(reason);
            bool tripStop = cat == CatTarget && AITrip.IsTripStopReason(reason);
            if (tripStop && (KeyTile(key, out float tx, out float ty) || KeyTile(runKey, out tx, out ty)))
            {
                bool fogHint = !hard && (failedUnseen || (reason != null && reason.Contains("아직 못 본 땅")));
                int obsAt = observedCells >= 0 ? observedCells : _observed;
                NoteTripStopZone((int)Math.Round(tx), (int)Math.Round(ty), now, fogHint, obsAt);
            }
            bool again = P.RouteOrder && cat == CatTarget && !hard && !noHit && !tripStop && TriedAgain(obj != "" ? obj : key) < P.SameTargetTries;
            if (again) Retries++;
            if (!again)
            {
                string raw = head ?? reason ?? "";
                Defer(key, now + P.FailExcludeSeconds, hard ? DeferKind.HardFail : DeferKind.FailRest, "실패: " + raw, raw.Trim());
                if (obj != "" && obj != key) Defer(obj, now + P.FailExcludeSeconds, DeferKind.FailObject, FailObjectWhy);
            }
            if (cat == CatTarget && ++FailsInRow >= P.MaxTargetTries)
            {
                FailsInRow = 0; SkipTargetsUntil = now + P.TargetCoolSeconds;
                StallSteps++; LastStepAt = now;
            }
        }
        else if (status == 0 && (cat == CatTarget || cat == CatExplore)) { _doneKey = key; _doneCat = cat; if (cat == CatTarget) _targetDoneAt = now; }   // judged at the next look: a gain or not (12판 E1b: the drop's moment)
    }
    static bool TargetKind(string k) => k == "gather_group" || k == "mine" || k == "break" || k == "root" || k == "pickup" || k == "dig" || k == "hoe_tile";
    // choices that are never a "goal step of another kind": controls, moves, fight, food
    static readonly HashSet<string> NotStep = new HashSet<string>(StringComparer.Ordinal) {
        "continue", "wait", "stop_action", "finish_goal", "request_plan", "travel_turn", "explore",
        "eat", "retreat", "away", "attack", "attacknow", "hit", "approach", "hold", "step", "combo", "follow", "doorclose" };

    public void CancelPendingReplan(GatherPick pick)
    {
        if (pick == null || !pick.Replan || !pick.HasPendingReplan) return;
        LastReplanAt = pick.PrevReplanAt;
        Replans = pick.PrevReplans;
        if (pick.HandAskChanged && _hand.AskAt == pick.HandAskAt) _hand.AskSent = false;
        pick.HasPendingReplan = false;
        pick.HandAskChanged = false;
    }

    public string FinalizeReplanReason(GatherPick pick)
    {
        if (pick == null) return "";
        if (string.IsNullOrEmpty(pick.ReplanReasonHead)) return pick.ReplanReason;
        string fled = Way.HasSay ? " " + Way.TakeSay() + "." : "";
        pick.ReplanReason = pick.ReplanReasonHead + fled + pick.ReplanReasonTail;
        pick.ReplanReasonHead = "";
        pick.ReplanReasonTail = "";
        return pick.ReplanReason;
    }

    public GatherPick Decide(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P)
    {
        var pick = Pick1(rows, f, P, new GatherPick { Seed = Seed });
        if (pick.Blocked) return pick;
        if (pick.Tier == "warp") return pick;
        float now = f.Now;
        if (pick.Nothing) pick.Notes += HandNote();   // lines 1 · 4: the fact goes with the request of R5
        // R5: upward only when the script cannot go on by itself — nothing to pick, or its self-recovery steps are used up
        // (also: nothing gained and nothing new seen for GlobalStallSeconds) — and at most once per ReplanGapSeconds
        bool usedUp = StallSteps > P.MaxSelfSteps;
        if (f.More && usedUp) usedUp = MoreUsedUp();   // gathermore: no request upward while going on past the count (the verdict slow)
        bool askedNow = (pick.Nothing || usedUp) && MayAskUpward(f, P);
        if (askedNow)
        {
            pick.HasPendingReplan = true; pick.PrevReplanAt = LastReplanAt; pick.PrevReplans = Replans;
            pick.Replan = true; LastReplanAt = now; Replans++;
            string had = pick.NVisible < 0 ? ""
                : f.NoExplore
                    ? (f.NoExploreVisible && pick.NVisible == 0
                        ? " 시야 안에 목표 대상은 보이나 지금 접근할 수 있는 후보가 0개(비탐험 대상이라 탐험 생략)."
                        : $" 지금 접근 가능한 보이는 목표 대상 {pick.NVisible}개(비탐험 대상이라 탐험 생략).")
                    : $" 지금 보이는 목표 대상 {pick.NVisible}개, 기억한 대상 {pick.NRemembered}개, 걸어서 갈 새 곳 {(pick.WalkNew ? "있음" : "없음")}, 파서 갈 새 곳 {(pick.DigNew ? "있음" : "없음")}, 가 본 출구 {pick.NKnown}개(이미 {KnownExitPicks}번 다녀옴).";
            TargetsLeftOut(f, pick, now);
            int leftN = ExcludedCount(now) + pick.MemSkips.Count + pick.TargetSkips.Count;
            string whyNothing = f.NoExplore && f.NoExploreVisible ? "시야 안에 대상은 보이나 지금 접근할 수 있는 후보가 없음" : "지금 할 수 있는 채집·탐험이 없음";
            pick.ReplanReasonHead = $"채집 스크립트가 스스로 풀지 못함: {(f.BagFull ? "가방이 가득 차 더 캘 수 없음" : pick.Nothing ? whyNothing : $"목표 물건도 새로 본 칸도 없이 {now - _gainAt:F0}초")}.{had}";
            pick.ReplanReasonTail = $" 스스로 바꿔 본 횟수 {StallSteps}(한도 {P.MaxSelfSteps}), 잠시 뺀 것 {leftN}개{(leftN > 0 ? ": " + LeftOutWords(now, pick, leftN) : "")}.{(now >= SkipTargetsUntil ? "" : " 대상은 잇달아 실패해 쉬는 중.")}{(pick.NExplosive > 0 ? $" 목표 대상 {pick.NExplosive}개는 가는 길이나 그 벽에 폭발성 벽이 있어 고르지 않음{(pick.NDetonate > 0 ? $"(그중 {pick.NDetonate}개는 터뜨려 열 수 있음)" : "")}." : "")}{pick.Notes} 스크립트는 답을 기다리는 동안 {(pick.Index >= 0 ? "'" + pick.Rule + "'(으)로 계속 움직임" : "서 있음")}.";
            pick.ReplanReason = pick.ReplanReasonHead + pick.ReplanReasonTail;
        }
        HandDecide(pick, f, P, askedNow);   // the request upward of lines 1 · 4, once per bundle (2-4)
        return pick;
    }

    // the goal targets the build left out for the failure memory (f.LeftTargets): those whose record (a way not found, a far walk's
    // stop) still leaves them out from here go in TargetSkips, the nearest first — not one the leave-out table or a row's memory
    // skip says already; '잠시 뺀 것' says the table's and the rows' (at most four), then SaidTargets of these, then how many it
    // did not say ("외 n개")
    public const int SaidTargets = 3;
    void TargetsLeftOut(GatherFacts f, GatherPick pick, float now)
    {
        if (f.LeftTargets == null || f.LeftTargets.Count == 0) return;
        var me = NowAt(now); var ask = new WayAskFor { Reasons = w => w == WayReason.PlanNone || w == WayReason.TripStop };
        var near = new List<(float d, string key, WayFail rec, float left)>();
        foreach (var t in f.LeftTargets)
        {
            if (string.IsNullOrEmpty(t.key) || near.Exists(s => s.key == t.key)) continue;
            if (Excluded(t.key, now) || pick.MemSkips.Exists(s => s.key == t.key)) { pick.TargetsSaid.Add(t.key); continue; }
            var v = Way.Ask(WayChooser.Code, WayPlace.Tile(t.x, t.y, 0f, false, t.key), me, ask);
            if (v.Skip) near.Add((Tiles(f.X, f.Y, t.x, t.y), t.key, v.Rec, v.ReleaseIn));
        }
        near.Sort((a, b) => a.d.CompareTo(b.d));
        foreach (var n in near) { pick.TargetSkips.Add((n.key, n.rec, n.left)); pick.TargetsSaid.Add(n.key); }
    }
    string LeftOutWords(float now, GatherPick pick, int count)
    {
        var l = new List<string>(); string rows = LeftOutText(now, pick, out int shown); if (rows != "") l.Add(rows);
        for (int i = 0; i < pick.TargetSkips.Count && i < SaidTargets; i++) { l.Add(WayNotes.LeftOut(pick.TargetSkips[i].key, pick.TargetSkips[i].rec, pick.TargetSkips[i].left)); shown++; }
        return string.Join(", ", l) + (count > shown ? $" 외 {count - shown}개" : "");
    }

    GatherPick Pick1(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, GatherPick pick)
    {
        float now = f.Now;
        _ownRetryLog = null;
        WayLook(f);   // the failure memory of this look: the member's, what is known now, the space of a cell
        _stallObjects = f.StallObjects; if (f.StallObjects && !string.IsNullOrEmpty(f.RunningKey) && f.RunningKey == CommitRunKey) _runObject = f.RunObject ?? "";   // 버섯 부수기 검수 1 중1
        HandAway(f, P);   // 채집 손 규칙: the time away does not count on the put-off clock
        // the script was away (a fight or another activity): what it had started is not held, the clocks start over
        if (_has && (_away || now - LastDecisionAt > P.AwaySeconds) && f.RunningKey != CommitRunKey) { ResetCommit(); _has = false; }
        // 실기 2: the time outside the script is never its wasted time, also when what it started still runs
        if (_away) { _progressAt = now; _gainAt = now; _ax = f.X; _ay = f.Y; _loop.Clear(); DropHead("스크립트가 자리를 비움(싸움·스위치)", now, false, P); }
        _away = false;
        LastDecisionAt = now;

        // ---- progress: a goal item, a newly seen cell, or MoveTiles away from where progress was last seen
        // have-fix: a goal item is a rise of an item counted at the last look (one leaving or coming into the set is none)
        bool gain = _has && _goalHave.RiseTo(f) > 0, saw = _has && f.SeenCells >= 0 && _seen >= 0 && f.SeenCells > _seen;
        bool progressed = gain || (saw && !_sawGuard);
        bool moved = _has && Math.Max(Math.Abs(f.X - _ax), Math.Abs(f.Y - _ay)) >= P.MoveTiles;
        if (!_has || gain || saw || moved)
        {
            if (_has && now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt;
            _progressAt = now; _ax = f.X; _ay = f.Y;
            if (gain) _sawGuard = false;
            if (!_has || progressed) _gainAt = now;
            if (gain) { DoneNoGain = 0; FailsInRow = 0; StallSteps = 0; PreferDig = false; KnownExitPicks = 0; SkipTargetsUntil = 0f; }
            if (gain) { _tryKey = ""; _tryN = 0; }
            else if (saw && !_sawGuard) { StallSteps = 0; PreferDig = false; KnownExitPicks = 0; }
        }
        if (!progressed && f.WatchStalled && f.WatchTravelLike) PreferDig = true;
        if (_doneKey != null)
        {
            if (_commitHave.RiseTo(f) <= 0)   // have-fix: nothing gained since the commit, item by item (a material that left the set is no loss)
            {
                // 채집 동선: a target (not an exit) that ended without a gain once stays a choice while the build offers it —
                // the drop may still be flying in, or the run ended a step short; the second such end in a row leaves it out
                bool again = P.RouteOrder && _doneCat == CatTarget && TriedAgain(_doneKey) < P.SameTargetTries;
                if (again) Retries++;
                if (!again)
                    Defer(_doneKey, now + P.DoneExcludeSeconds, DeferKind.DoneNoGain, "끝났지만 얻은 것 없음");
                // 검수 1-5: targets that end "done" without a gain MaxTargetTries times in a row are a step of their own —
                // newly seen cells (a mined wall shows some) no longer count as progress until something is gained
                if (_doneCat == CatTarget && ++DoneNoGain >= P.MaxTargetTries) { DoneNoGain = 0; _sawGuard = true; StallSteps++; LastStepAt = now; SkipTargetsUntil = now + P.TargetCoolSeconds; }
            }
            else { FailsInRow = 0; DoneNoGain = 0; }
            _doneKey = null;
        }
        _has = true; _goal = f.GoalCount; _goalHave = GoalHave.Of(f); if (f.SeenCells >= 0) _seen = f.SeenCells;
        int obsNow = ObservedOf(f); if (obsNow >= 0) _observed = obsNow;
        UpdateTripZones(rows, f, now);

        // ---- self-recovery step: the current choice brought nothing for StallSeconds (or the watch says so)
        string stepNote = "";
        // 검수 1-6: the watch judges the shape of a choice, so it stays on after a step to another target of the same shape —
        // after any step the next one waits StallSeconds whether the watch is on or not (each step gets its full time)
        if (CommitKey != "" && (now - _progressAt >= P.StallSeconds || !progressed && f.WatchStalled && now - LastStepAt >= P.StallSeconds) && now - LastStepAt >= P.StallStepGapSeconds && now - CommitAt >= P.MinHoldSeconds && now - _gainAt < P.GlobalStallSeconds)
        {
            StallSteps++; LastStepAt = now;
            if (now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt;
            stepNote = $" [자체 복구 {StallSteps}단계: '{CommitKey}'을(를) {now - _progressAt:F0}초 진척 없어 {P.StallExcludeSeconds:F0}초 뺌{(f.WatchStalled ? ", 무진척 감시" : "")}]";
            _progressAt = now; _ax = f.X; _ay = f.Y;
            Defer(CommitKey, now + P.StallExcludeSeconds, DeferKind.Stall, StallWhy);
            // 버섯 부수기 무진척 (실플레이 2026-11-22 #153 / #220): the objects of the stalled choice are left out with it — a
            // group's members as their single choices, a single target in every group holding it (MemberStalled)
            if (f.StallObjects) foreach (var ok in ObjectKeys(CommitRunKey, CommitKey, f.RunningKey == CommitRunKey ? f.RunObject : null)) if (ok != CommitKey) Defer(ok, now + P.StallExcludeSeconds, DeferKind.StallObject, StallObjectWhy);
            // 허공 곡괭이질 (2026-11-23): a target's cells too, so the same cell is not taken again under another prefix (dig → mine)
            if (f.StallObjects && CommitCat == CatTarget) foreach (var c in StallCells(CommitRunKey, CommitKey, f.RunningKey == CommitRunKey ? f.RunObject : null)) Defer(CellKey(c.x, c.y), now + P.StallExcludeSeconds, DeferKind.StallCell, CellWhy);
            if (StallSteps == 2) SkipTargetsUntil = Math.Max(SkipTargetsUntil, now + P.TargetCoolSeconds);
            if (StallSteps >= 3 || f.WatchTravelLike && CommitCat == CatExplore) PreferDig = true;
            ResetCommit();
        }
        if (now - _gainAt >= P.GlobalStallSeconds && StallSteps <= P.MaxSelfSteps) { StallSteps = P.MaxSelfSteps + 1; stepNote += $" [목표 물건도 새로 본 칸도 없이 {now - _gainAt:F0}초: 자체 복구 한도로 봄]"; }

        int cont = -1, wait = -1;
        for (int i = 0; i < rows.Count; i++) { if (rows[i].Kind == "continue" && cont < 0) cont = i; if (rows[i].Kind == "wait" && wait < 0) wait = i; }
        bool running = !string.IsNullOrEmpty(f.RunningKey);
        bool own = running && f.RunningKey == CommitRunKey && cont >= 0;
        stepNote += WanderWatch(now, P, suppressPreferDig: progressed);
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        if (hpFrac <= P.FleeHpStart) Careful = true; else if (hpFrac >= P.FleeHpEnd) Careful = false;
        // 실기 3 고칠 것 4 (C2 t=2564: the copper 3-8 tiles from the fight left out 60 s, a remembered ore 90 tiles away taken):
        // the fight place is left out only for the danger state — its leave-outs end when the danger state ends
        if (!Careful && _fightOut.Count > 0)
        {
            foreach (var kv in _fightOut)
            {
                if (_defer.TryGetRaw(kv.Key, out var fe) && fe.Kind == DeferKind.FightNear)
                {
                    bool restore = kv.Value.IsActive(now);
                    if (restore && kv.Value.Kind == DeferKind.TripZoneRest && KeyTile(kv.Key, out float kx, out float ky))
                        restore = IsTripZoneRested((int)Math.Round(kx), (int)Math.Round(ky), Tiles(f.X, f.Y, kx, ky), now);
                    if (restore) _defer.RestoreEntry(kv.Key, kv.Value);
                    else _defer.Release(kv.Key);
                }
            }
            _fightOut.Clear();
        }
        // 검수 1-3: in the danger state a place within DangerTiles of an enemy is left out for AvoidSeconds (also after the
        // enemy is out of view), a place beside a one-hit enemy at any health
        int avoided = 0, avoidedHome = 0;
        foreach (var r in rows)
        {
            if (r.Kind == "retreat" || r.Kind == "away" || r.Kind == "eat" || r.Kind == "continue" || r.Kind == "wait") continue;
            if (DeadEndExit(r)) { Defer(r.ExKey, now + P.LoopExcludeSeconds, DeferKind.ShapeDeadEnd, WalkHaltWords.DeadEndShort); if (r.ExKey == CommitKey) ResetCommit(); continue; }
            bool nearEnemy = RowNearEnemy(r, P);
            bool nearFight = Careful && r.FightDist >= 0f && r.FightDist <= P.FightAvoidTiles;
            bool enemyKept = nearEnemy && !r.InBase;
            if (nearFight && !enemyKept && !string.IsNullOrEmpty(r.ExKey) && !_fightOut.ContainsKey(r.ExKey))
                _fightOut[r.ExKey] = _defer.TryGetRaw(r.ExKey, out var pe) ? pe : default;
            if (nearEnemy || nearFight)
            {
                if (nearFight && !enemyKept) { Defer(r.ExKey, now + P.AvoidSeconds, DeferKind.FightNear, FightWhy); avoided++; }
                else if (LeaveOutNearEnemy(r, now, P.AvoidSeconds)) avoided++; else avoidedHome++;
                if (r.ExKey == CommitKey) ResetCommit();
            }
        }
        own = running && f.RunningKey == CommitRunKey && cont >= 0;
        int boom = 0; foreach (var r in rows) if (r.Explosive) { bool det = DetonateUsable(r, now); if (!det) boom++; if (r.Progress) { pick.NExplosive++; if (det) pick.NDetonate++; } }
        if (boom > 0) stepNote += $" [폭발성 벽을 부수는 길·벽이라 뺀 선택지 {boom}개]";
        LastDangerSpotId = -1;
        // 폭발 벽 2차 C5: an Explosive dig is usable only when it may be lit open (its cost + DetonateCost, rule R6x)
        bool UsableNoSpot(GatherRow r) => (!r.Explosive || DetonateUsable(r, now)) && !Excluded(r.ExKey, now) && !(f.StallObjects && (MemberStalled(r, now) || CellStalled(r, now))) && !(running && r.Key == f.RunningKey) && WayOk(r) && (!r.InHotZone || r.Kind == "retreat");
        // the places fled (the member's Fled records): a row with a place whose way from here passes one is left out while its gate
        // is shut or its deferral runs (AIWayMemory.AskFled, the move rules' one judgement); the gate of this look reads R3's foods
        var FP = f.FightSpotParams ?? FightSpotParams.Default; bool gate = false;
        bool Placed(GatherRow r) => r.Kind == "explore" || r.Kind == "travel_turn" || r.HasPos;

        string SpotOut(GatherRow r)
        {
            if (Way.FledSpots.Count == 0 || !Placed(r)) return "";
            bool checkHome = r.Kind != "explore" && r.Kind != "travel_turn";
            return Way.AskFled(WayChooser.Code, false, f.X, f.Y, r.X, r.Y, gate, now, FP, out string sw,
                r.Route, checkHomeExempt: checkHome).Skip ? sw : "";
        }
        if (Way.FledSpots.Count > 0)
        {
            Way.ExpireFled(now, FP, Unix(now));
            gate = Way.Gate(rows, UsableNoSpot, f.Hp, f.MaxHp, f.HotPending, f.HotLeft, P, f.Partial, FP, recoveryWait: f.RecoveryWait, hasHealFood: f.HasHealFood ? true : (bool?)null);
            int outN = 0; string outWhy = "";
            foreach (var srow in rows) { string sw1 = SpotOut(srow); if (sw1 != "") { outN++; if (outWhy == "") outWhy = sw1; } }
            if (outN > 0) stepNote += $" [싸운 자리 근처라 뺀 선택지 {outN}개: {outWhy}{(outWhy == "문 닫힘" ? $"(체력 {(int)Math.Round(hpFrac * 100)}%)" : "")}]";
        }
        bool Usable(GatherRow r) => UsableNoSpot(r) && SpotOut(r) == "";
        bool contInHot = cont >= 0 && (rows[cont].InHotZone || (Way.FledSpots.Count > 0 && rows[cont].HasPos && Way.PeekDanger(f.X, f.Y, rows[cont].X, rows[cont].Y, gate, now, FP, out _, out _, rows[cont].Route)));
        if (contInHot && own && CommitCat != CatRetreat && CommitCat != CatEat) { ClearCommit(); own = false; }
        // the failure memory, asked once a row (its key and way out) at a look: an exit (its mouth cells and way out, else its gate)
        // and a dig with a place — a live record leaves the row out (kept in MemSkips once a key). No other row is asked
        bool WayOk(GatherRow r) => !WayAsk(r).Skip;
        WayVerdict WayAsk(GatherRow r)
        {
            bool exit = r.Kind == "explore" || r.Kind == "travel_turn";
            if (!exit && !(r.Kind == "dig" && r.HasPos)) return default;
            string k = r.ExKey + (r.Mouth != null && r.Mouth.Length > 0 ? "|" + r.Mouth[0].dir : "");
            if (!_wayAsked.TryGetValue(k, out var v))
            {
                int x = (int)Math.Round(r.X), y = (int)Math.Round(r.Y);
                var at = exit ? WayPlace.Exit(r.Mouth ?? new[] { (x, y, -1) }, r.ExKey) : WayPlace.Tile(x, y, 0f, r.Blind, r.ExKey);
                var ask = GatherAsk;
                int ignoredId = -1, ignoredCount = 0;
                if (_ownWayFails.Count > 0)
                {
                    ask.Ignore = rec =>
                    {
                        if (!IsOwnOnlyFailed(rec)) return false;
                        if (AIWayMemory.PlaceMeets(rec, at) && now - rec.At < Way.Cap(rec))
                        {
                            ignoredId = rec.Id;
                            ignoredCount = rec.Count;
                        }
                        return true;
                    };
                }
                v = Way.Ask(WayChooser.Code, at, NowAt(now), ask);
                if (ignoredId >= 0 && !v.Skip)
                    _ownRetryLog = $"SCRIPT gather own-way retry id={ignoredId} count={ignoredCount} key={r.ExKey}";
                _wayAsked[k] = v;
                if (v.Skip && !pick.MemSkips.Exists(s => s.key == r.ExKey)) pick.MemSkips.Add((r.ExKey, v.Rec, v.ReleaseIn));
            }
            return v;
        }
        GatherPick Take(int i, string rule, string why, string cat, string tier)
        {
            if (cat != null && rows[i].Explosive && rows[i].Detonate)
            {
                var dr = rows[i];
                rule = "R6x-터뜨려엶"; why = $"가는 길의 폭발 벽 무리({dr.ClusterKey})를 한 번 쳐서 터뜨려 엶(비용 +{dr.DetonateCost:F0}칸) — " + why;
                if (!_detTries.TryGetValue(dr.ClusterKey, out var tl)) _detTries[dr.ClusterKey] = tl = new List<float>();
                tl.Add(now);
                pick.Detonate = true; pick.DetonateNote = $"SCRIPT detonate tries {dr.ClusterKey} {DetonateTriesIn(dr.ClusterKey, now)}/{DetonateTries} in {DetonateWindow / 60f:F0}min";
            }
            pick.Index = i; pick.Rule = rule; pick.Why = why + stepNote; pick.Tier = tier;
            if (cat != null)
            {
                var r = rows[i];
                // 갈래 유지: a goal target, a dig or a known exit takes over from the head
                if (cat == CatTarget || cat == CatExplore && tier != "walk-new") DropHead(cat == CatTarget ? "목표 대상으로 감" : "파기·가 본 출구로 바꿈", now, false, P);
                // another choice gets its own StallSeconds (the time without a gain goes on in _gainAt)
                bool same = r.ExKey == CommitKey;
                if (!same && !(cat == CatExplore && _loop.Exists(e => e.k == r.ExKey))) { if (now - _progressAt > P.WasteFloorSeconds) WastedSeconds += now - _progressAt; _progressAt = now; _ax = f.X; _ay = f.Y; }
                NoteExitPick(r.ExKey, now, f.X, f.Y, cat == CatExplore, P);   // 이동탐험 커밋 4: the exit picks' record, in one place (MoveScriptState)
                // the same choice picked again keeps its start time (실기 1: picked every 0.5 s, the stall step never came of age)
                CommitKey = r.ExKey; CommitCat = cat; CommitTier = tier; if (!same) CommitAt = now; _commitGoal = f.GoalCount; _commitHave = GoalHave.Of(f);
                _commitBlind = cat == CatExplore && r.Blind; _commitX = r.X; _commitY = r.Y;
                CommitRunKey = r.Kind == "travel_turn" ? f.RunningKey : r.Key;
                _commitCluster = "";
                if (r.Explosive && r.Detonate) { CommitRunKey = r.DetonateKey; _commitCluster = r.ClusterKey; }   // F4: NoteEnd sees the DetonateSkill's end
            }
            Count(rule);
            return pick;
        }

        // ---- R1 danger → retreat, R3 / R4 eating: the frame's interrupts (StepScriptState.Interrupts)
        var interrupt = Interrupts(rows, f, P, hpFrac, own, cont, Usable, Take, out string noRetreat, out string noFood);
        if (interrupt != null) { if (IsRetreatRule(interrupt.Rule)) DropHead("위급해 물러남", now, false, P); return interrupt; }

        if (!Fleeing && !f.OneHitNear)
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].WarpUnlock) return Take(i, "G-워프해금", "안전한 미해금 워프 지점에 접근", null, "warp");
        if (avoided > 0) noFood += $" 위급 상태라 적 근처 {avoided}곳은 {P.AvoidSeconds:F0}초 뺌(방금 싸운 자리 근처 포함).";
        noFood += AvoidedInBaseSay(avoidedHome);
        // ---- 검수 1-5: the bag takes no more of the goal item — mining on gains nothing: said upward as a fact, the body stops
        // (For non-explorable targets absent in view, prefer reporting absence over bag-full.)
        if (f.BagFull && !(f.NoExplore && !f.NoExploreVisible && !f.More))
        {
            if (f.More) return MoreBagFull(wait, pick, Take, stepNote);   // gathermore
            pick.Nothing = true; pick.BagFull = true; pick.Notes = " 가방이 가득 차 목표 물건이 더 들어오지 않음." + noRetreat + noFood;
            string bwhy = "가방이 가득 차 목표 물건이 더 들어오지 않음 — 캐기를 멈추고 위쪽 재계획을 기다림";
            ResetCommit();
            if (wait >= 0) return Take(wait, "R5-가방가득", bwhy, null, "");
            pick.Rule = "R5-가방가득"; pick.Why = bwhy + stepNote; Count(pick.Rule);
            return pick;
        }
        // ---- the goal's choices of this look
        bool targetsOk = now >= SkipTargetsUntil;
        var visible = new List<int>(); var remembered = new List<int>(); var byItself = new List<int>(); int step = -1, resume = -1;
        int progressTargets = 0;   // the goal targets of this look before the leave-outs (enemy near, a failure rest, Q1)
        foreach (var r in rows) if (r.Progress && r.DigMark == 0 && r.ExitMark == 0 && (TargetKind(r.Kind) || r.Kind == "expedition_resume")) progressTargets++;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!r.Progress || !Usable(r) || r.DigMark != 0 || r.ExitMark != 0) continue;
            if (r.Kind == "expedition_resume") { if (resume < 0) resume = i; continue; }
            if (TargetKind(r.Kind))
            {
                if (r.Kind == "pickup" && r.ComesByItself) byItself.Add(i);
                else if (r.Remembered) remembered.Add(i);
                else visible.Add(i);
            }
            else if (step < 0 && !NotStep.Contains(r.Kind)) step = i;
        }
        if (f.More) MoreLists(rows, f, P, Usable, visible, remembered, byItself, ref step, ref resume);   // gathermore: the keep-going targets
        if (targetsOk && !Fleeing && !f.OneHitNear && visible.Count == 0 && byItself.Count == 0 && resume < 0)
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].WarpApproach) return Take(i, "G-워프경유", "기억한 광석까지 워프 경유", null, "warp");
        bool anyTarget = targetsOk && (visible.Count > 0 || remembered.Count > 0 || resume >= 0);
        // 검수 1-2: a corridor run that asks for an exit (travel_turn choices in the build) is answered now — "continue" would
        // only walk the body to the middle of the space and stand; the exits are then the run's own turns, not a restart
        // (채집 손 규칙 2-2: counted here, before Q1 reads it — the same value: nothing between here and its old place changes a state)
        bool asks = false;
        foreach (var r in rows) if (r.Kind == "travel_turn" && Usable(r) && r.ExKey != CommitKey) { asks = true; break; }
        // ---- 채집 손 규칙 Q1 (Core/AIGatherHand.cs, handrule-design 2-2): with the hand rules on.
        // remembered keeps the targets of a 'yes' that line 1 does not hold, or none after a 'no' (R6b, the trip's row h and
        // Nearest see only that list); a trip held and running is looked at again (1 · 2 · 4) and may be let go
        HashSet<string> pullOut = null; int nRemembered = remembered.Count;   // the count before Q1 (the request upward says it)
        stepNote += HandQ1(rows, f, P, remembered, visible.Count, ref resume, targetsOk, asks, Usable, ref own, out pullOut);
        anyTarget = targetsOk && (visible.Count > 0 || remembered.Count > 0 || resume >= 0);

        // ---- G: what was started is kept
        // 채집 손 규칙 Q2: an ore outside the goal that runs goes on while its bag / enemy / health lines hold (R6o-챙기기계속),
        // else it is let go (no failure) and this look chooses anew
        if (own && CommitCat == CatOffOre) { var kept = HandOffKeep(rows, f, P, cont, Take); if (kept != null) return kept; own = false; }
        if (own && CommitCat == CatTarget)
        {
            bool better = CommitTier == "remembered" && targetsOk && visible.Count > 0 && now - CommitAt >= P.MinHoldSeconds;
            // 채집 동선: what runs is finished — a look that shows another target does not take it, unless that one is
            // clearly nearer than what is left to this one (and, for a near piece of work, on the way)
            if (P.RouteOrder)
            {
                better = false;
                string viaWhy = ""; int via = -1;
                if (targetsOk && now - CommitAt >= P.MinHoldSeconds && (CommitTier == "remembered" || CommitTier == "visible")) via = Detour(rows, visible, f, P, out viaWhy);
                if (via >= 0) { Detours++; return Take(via, "R6a-가는길에들름", viaWhy, CatTarget, "visible"); }
            }
            if (!better) { var off = HandOffOre(rows, f, P, visible, Usable, Take, "target", "R6-하던채집계속"); if (off != null) return off; }   // 채집 손 규칙 Q2: an ore beside the way first
            if (!better) return Take(cont, "R6-하던채집계속", $"하던 채집({CommitKey})을 이어 감", null, CommitTier);
        }
        if (f.More) return MorePick(rows, f, P, visible, remembered, byItself, resume, targetsOk, cont, wait, pick, Take, stepNote);   // gathermore: no exploration, no preparation, no request upward
        if (own && CommitCat == CatExplore && !asks)
        {
            if (now - CommitAt < P.MinHoldSeconds) return Take(cont, "G-최소유지", $"시작한 지 {now - CommitAt:F1}초(최소 유지 {P.MinHoldSeconds:F0}초)", null, CommitTier);
            { var off = HandOffOre(rows, f, P, visible, Usable, Take, "explore", "R6-탐험계속"); if (off != null) return off; }   // 채집 손 규칙 Q2
            if (!anyTarget) return Take(cont, "R6-탐험계속", "캘 대상이 아직 없어 찾던 길을 이어 감", null, CommitTier);
        }

        // 12판 E1b: nothing to take but a way to light open, right after a target ended well — wait for its drop (no warning, no try)
        if (targetsOk && visible.Count == 0 && remembered.Count == 0 && resume < 0 && wait >= 0 && DetonateHeld(now))
        {
            bool heldOnly = false;
            foreach (var r in rows) if (r.Progress && r.Explosive && r.Detonate && !DetonateOut(r.ClusterKey, now) && DetonateTriesIn(r.ClusterKey, now) < DetonateTries && !Excluded(r.ExKey, now)) { heldOnly = true; break; }
            if (heldOnly) return Take(wait, "R6x-캔것기다림", $"방금 캔 대상의 떨어진 것을 기다림({DetonateAfterDoneSeconds - (now - _targetDoneAt):F1}초 더) — 폭발 벽을 터뜨려 여는 것은 그 뒤에 다시 봄", null, "");
        }
        // ---- 채집 손 규칙 Q2: choosing anew — an ore outside the goal on the way (a visible goal target nearer goes first)
        { var off = HandOffOre(rows, f, P, visible, Usable, Take, "new", "고르는 중"); if (off != null) return off; }
        // ---- R6a / R6b targets
        if (targetsOk)
        {
            if (resume >= 0 && visible.Count == 0) return Take(resume, "R6-하던채집재개", "먹기·물러나기로 멈췄던 채집을 다시 이음", CatTarget, "visible");
            if (P.RouteOrder && visible.Count > 0)
            {
                int n = Nearest(rows, visible, P, pick, out string how);
                return Take(n, "R6a-보이는대상", $"목표 물건이 나오는 보이는 대상 {visible.Count}개 가운데 {how}", CatTarget, "visible");
            }
            if (P.RouteOrder && remembered.Count > 0)
            {
                // a trip that was set out on is finished first (no walking to and fro between remembered targets), unless
                // another remembered target is now clearly nearer (its way at most DetourShare of the headed one's)
                int n = Nearest(rows, remembered, P, pick, out string how), h = -1;
                foreach (int i in remembered) if (HeadKey != "" && rows[i].ExKey == HeadKey) h = i;
                if (h >= 0 && h != n && CostOf(rows[n], P) > P.DetourShare * CostOf(rows[h], P))
                {
                    pick.Similar = 1; pick.Draw = -1;
                    return Take(h, "R6b-기억한대상", $"보이는 대상은 없고, 가던 기억한 대상({HeadKey}, 가는 비용 {CostOf(rows[h], P):F1}칸)으로 마저 감 — 기억한 대상 {remembered.Count}개, 가장 가까운 것 {CostOf(rows[n], P):F1}칸은 그 절반보다 멂", CatTarget, "remembered");
                }
                HeadKey = rows[n].ExKey;
                return Take(n, "R6b-기억한대상", $"보이는 대상은 없고 기억한 대상 {remembered.Count}개 가운데 {how}", CatTarget, "remembered");
            }
            if (visible.Count > 0) return Take(Weighted(rows, visible, P, pick), "R6a-보이는대상", $"목표 물건이 나오는 보이는 대상 {visible.Count}개 가운데 가까운 {pick.Similar}개에서 고름", CatTarget, "visible");
            if (remembered.Count > 0) return Take(Weighted(rows, remembered, P, pick), "R6b-기억한대상", $"보이는 대상은 없고 기억한 대상 {remembered.Count}개 가운데 가까운 {pick.Similar}개에서 고름", CatTarget, "remembered");
            if (step >= 0) return Take(step, "R6p-목표준비", $"캘 수 있는 대상은 없고 목표를 위한 준비 행동({rows[step].Kind})이 있음", CatTarget, "prep");
            if (byItself.Count > 0) return Take(byItself[0], "R6a-저절로들어올것", "저절로 들어올 거리의 목표 물건뿐이라 그쪽으로 감", CatTarget, "visible");
        }
        // ---- R5t: no goal target to take nor a goal step to prepare, and the main goal's targets left are ones the tool now cannot break
        if (f.ToolShort && !f.More && progressTargets == 0 && step < 0)
        {
            pick.Blocked = true; pick.BlockWhy = StepWhy.ToolWeak; pick.Rule = "R5t-도구부족막힘"; pick.Why = "캘 수 있는 목표 대상이 없고 남은 목표 대상은 지금 가진 캐는 도구로 못 캠" + stepNote; Count(pick.Rule);
            return pick;
        }
        // ---- R5h: natural floor targets exist but no working hoe is available
        if (f.HoeShort && !f.More && progressTargets == 0 && step < 0)
        {
            pick.Blocked = true; pick.HoeMissing = true; pick.BlockWhy = StepWhy.NoItem; pick.Rule = "R5h-괭이부족막힘"; pick.Why = "자연 바닥을 캘 수 있는 괭이가 없음" + stepNote; Count(pick.Rule);
            return pick;
        }
        // ---- R5g: non-explorable target (e.g. PlayerGrave) is absent in view — end blocked instead of exploring caves
        if (f.NoExplore && !f.More && !f.NoExploreVisible && progressTargets == 0 && step < 0)
        {
            pick.Blocked = true; pick.BlockWhy = StepWhy.NothingToDo; pick.Rule = "R5g-시야내대상없음"; pick.Why = "시야 안에 치울 무덤이나 떨어진 묘비석이 없음 — 탐험으로 찾을 수 없는 대상이라 중단" + stepNote; Count(pick.Rule);
            return pick;
        }

        // ---- R6c~f looking for new ground: the move side's rules (MoveScriptState.ExploreStep) with this script's own
        // Usable (the explosive-wall condition), Take, words, and the nearest remembered goal target as the pull
        pick.NVisible = visible.Count; pick.NRemembered = nRemembered; pick.Notes = noRetreat + noFood;
        List<int> knownExits = null;
        if (!f.NoExplore)
        {
            var ask = new ExploreAsk
            {
                Hint = PullCell(rows, f, pullOut), Asks = asks, Usable = mr => Usable((GatherRow)mr), Take = Take,
                Words = targetsOk ? "캘 대상이 없어" : $"대상이 잇달아 실패해 {SkipTargetsUntil - now:F0}초 쉬는 동안",
            };
            var explored = ExploreStep(rows, f, P, ask, pick, out List<int> known);
            if (explored != null) return (GatherPick)explored;
            knownExits = known;
        }

        // ---- R5 nothing the script can do by itself (Decide asks upward, once per gap). Meanwhile the body does not stand
        // when something safe is left: a known exit (the view may change on the way), the running action, a wait.
        // (a choice only left out for a while comes back by itself: that is waited for, not asked about)
        int resting = 0;
        foreach (var r in rows) if (TryGetDefer(r.ExKey, now, out var de) && de.Until - now <= P.FailExcludeSeconds /* a long leave-out (a wander, a dead end, no progress) is not waited for */ && (r.Progress || r.ExitMark == AIExploreJudge.ExitNew || r.DigMark != 0)) resting++;
        if (!targetsOk) foreach (var r in rows) if (r.Progress && TargetKind(r.Kind) && !Excluded(r.ExKey, now)) resting++;
        pick.Nothing = resting == 0;
        string wwhy = (resting == 0 ? "스스로 할 수 있는 채집·새 곳 탐험이 없음(위쪽 재계획 대상)" : $"지금 고를 것은 없고 잠시 뺀 것 {resting}개가 풀리기를 기다림") + noRetreat + noFood;
        if (!f.NoExplore && knownExits != null && knownExits.Count > 0 && noRetreat == "")
        {
            int k = KnownExitDraw(knownExits, pick);
            return Take(k, "R5-기다리며탐험", wwhy + " — 그동안 가 본 출구로 걸으며 살핌", CatExplore, "known-exit");
        }
        int hotGatherSpotId = contInHot ? rows[cont].HotZoneSpotId : -1;
        string hotGatherWhy = contInHot ? DangerWhy(rows[cont].HotZoneWhy) : "";
        if (hotGatherWhy == "")
            foreach (var r in rows)
                if (r.InHotZone && r.Kind != "retreat" && r.Kind != "away" && r.Kind != "eat" && r.Kind != "wait" && r.Kind != "stop_action")
                { hotGatherWhy = DangerWhy(r.HotZoneWhy); hotGatherSpotId = r.HotZoneSpotId; break; }
        if (hotGatherWhy != "")
        {
            LastDangerSpotId = hotGatherSpotId;
            _progressAt = now;
            pick.Nothing = false;
            string dwhy = $"활성 위험 구역 대기({hotGatherWhy})" + noRetreat + noFood;
            if (wait >= 0 && !rows[wait].InHotZone) return Take(wait, RuleDangerWait, dwhy, null, "");
            pick.Rule = RuleDangerWait; pick.Why = dwhy + stepNote; Count(pick.Rule);
            return pick;
        }
        if (cont >= 0 && !contInHot && !HandLetGo(f.RunningKey)) return Take(cont, "R5-하던일유지", wwhy + " — 하던 일은 이어 감", null, "");   // 채집 손 규칙: not the trip it let go
        if (wait >= 0) return Take(wait, "R5-기다림", wwhy, null, "");
        pick.Rule = "R5-할일없음"; pick.Why = wwhy + stepNote; Count(pick.Rule);
        return pick;
    }

    // 갈래 유지: the cell that pulls the exploration's score (ExploreAsk.Hint) — the nearest remembered goal target, or none
    // 채집 손 규칙 A5: nor a target that Q1's line 1 holds (out1: their keys; null none)
    (float x, float y)? PullCell(IList<GatherRow> rows, GatherFacts f, HashSet<string> out1 = null)
    {
        float now = f.Now;
        float rx = 0f, ry = 0f; bool res = false; float rd = float.MaxValue;
        foreach (var r in rows)
        {
            if (!r.Progress || !r.Remembered || !r.HasPos) continue;
            // 검수 1-5: a target behind / on an explosive wall, or left out for a tool-short wall, does not pull the exploration
            if (r.Explosive || TryGetDefer(r.ExKey, now, out var ex) && ex.Kind == DeferKind.HardFail) continue;
            if (out1 != null && out1.Contains(r.ExKey ?? "")) continue;
            float d = Tiles(f.X, f.Y, r.X, r.Y); if (d < rd) { rd = d; rx = r.X; ry = r.Y; res = true; }
        }
        if (!res)
        {
            var hint = FogHint(now, f.X, f.Y, ObservedOf(f));
            return hint.HasValue ? ((float)hint.Value.x, (float)hint.Value.y) : ((float, float)?)null;
        }
        return (rx, ry);
    }

    // 채집 동선: the target whose way costs least (tiles walked + cells broken). Only targets within TieTiles of it are "the
    // same": among those a group goes before a single target, and what is still the same is drawn evenly.
    int Nearest(IList<GatherRow> rows, List<int> idx, GatherScriptParams P, GatherPick pick, out string how)
    {
        float best = float.MaxValue;
        foreach (int i in idx) best = Math.Min(best, CostOf(rows[i], P));
        var near = new List<int>(); int group = 1;
        foreach (int i in idx) if (CostOf(rows[i], P) <= best + P.TieTiles) { near.Add(i); group = Math.Max(group, rows[i].Group); }
        if (near.Count > 1 && group > 1) near.RemoveAll(i => rows[i].Group < group);
        pick.Similar = near.Count;
        int take = near[0];
        if (near.Count > 1) { take = near[Math.Min(near.Count - 1, (int)(Next01() * near.Count))]; pick.Draw = Draws; }
        var r = rows[take];
        how = $"가는 비용이 가장 작은 것({CostOf(r, P):F1}칸{(r.Walk >= 0 ? $" = 길 {r.Walk}칸 + 부술 칸 {r.Walls}" : " 직선 거리")}{(near.Count > 1 ? $"; {P.TieTiles}칸 안 동률 {near.Count}개에서 뽑음" : "")})";
        return take;
    }

    // 채집 동선: while a target runs — the visible target to take first, or -1. It must cost at most DetourShare of the
    // straight distance left to the running target; while a visible target runs it must also lie on the way.
    int Detour(IList<GatherRow> rows, List<int> visible, GatherFacts f, GatherScriptParams P, out string why)
    {
        why = "";
        if (visible.Count == 0 || !KeyTile(f.RunningKey, out float tx, out float ty)) return -1;
        if (f.RunAt) { tx = f.RunX; ty = f.RunY; }   // rootfast 뿌리 남은 결함 ③: what is left to a root group is to its root now, not to its first member (the key)
        float left = Tiles(f.X, f.Y, tx, ty);
        if (left <= P.DetourMinLeftTiles) return -1;
        int best = -1; float bc = float.MaxValue;
        foreach (int i in visible) { var r = rows[i]; if (!r.HasPos || r.ComesByItself) continue; float c = CostOf(r, P); if (c < bc) { bc = c; best = i; } }
        if (best < 0 || bc > P.DetourShare * left) return -1;
        var b = rows[best];
        float extra = Tiles(f.X, f.Y, b.X, b.Y) + Tiles(b.X, b.Y, tx, ty) - left;
        if (CommitTier != "remembered" && extra > P.DetourExtraTiles) return -1;
        why = $"하던 채집({CommitKey})까지 {left:F1}칸 남았는데 보이는 대상이 {bc:F1}칸(절반 {P.DetourShare * left:F1}칸 이하{(CommitTier == "remembered" ? ", 기억한 대상으로 가던 길 — 두고 가면 되돌아와야 함" : $", 들러도 {extra:F1}칸 더 걸음")})이라 먼저 들름";
        return best;
    }

    // Among the targets within SimilarTiles of the nearest: weight 1 / (1 + how much farther), a group GroupWeight times.
    int Weighted(IList<GatherRow> rows, List<int> idx, GatherScriptParams P, GatherPick pick)
    {
        float best = float.MaxValue;
        foreach (int i in idx) best = Math.Min(best, rows[i].Dist);
        var near = new List<int>(); var w = new List<float>(); float sum = 0f;
        foreach (int i in idx)
        {
            if (rows[i].Dist > best + P.SimilarTiles) continue;
            float wi = (rows[i].Group > 1 ? P.GroupWeight : 1f) / (1f + (rows[i].Dist - best));
            near.Add(i); w.Add(wi); sum += wi;
        }
        pick.Similar = near.Count;
        if (near.Count == 1) return near[0];
        float x = Next01() * sum; pick.Draw = Draws;
        for (int k = 0; k < near.Count; k++) { x -= w[k]; if (x < 0f) return near[k]; }
        return near[near.Count - 1];
    }
}

// The goal kinds the gather rules run. The brain's gather wiring (AIBrain.GatherScript.cs) calls GatherScriptState.Decide.
public sealed class GatherStepRules
{
    public static readonly GatherStepRules It = new GatherStepRules();
    GatherStepRules() { }
    public bool Owns(GoalKind kind) => kind == GoalKind.Gather;
}

// 채집 전투 사건 등록 (gatherreg 2026-11-14, 전투 impl-2a2 6절 · 설계 5.3; 제작 쪽 CraftCombatHold와 같은 꼴): the gather script's time
// away and the place of a fight while the combat script holds a member's fight, by the combat script's events instead of the
// combat side's call on every held frame (removed from it in this change). Taken → that member is held and its state is told
// Away (the clocks start over at the next look: GatherScriptState.Decide); Released → the hold ends, Away once more (a look in
// between cannot keep the fight's time) and the fight's place is handed on: the event's At / X / Y are the last held frame and
// where the character stood (CombatEpisode.Note — the values the per-frame call wrote last). The brain keeps the later of that
// and its own frame's note (FightAt only ever moves forward, as with the per-frame call). Why is not read here: "a fight that
// ended on 모두 처치 is not a place to avoid" stays the pick's comparison with the combat mode's all-killed time, which reads
// the same At as before and also covers the fights the decision model fought (core-tests GCH: a rule on Why alone differs from
// it when the held enemy died but another foe got away, or the body ran off while the others were killed). A Released with no
// Taken is ignored; a second Taken of a held member changes nothing. The handlers only note state (they run inside the combat
// hook or its skill's Cleanup): no skill is started. Unity-free (core-tests GCH).
public sealed class GatherCombatHold
{
    readonly HashSet<string> _held = new HashSet<string>(StringComparer.Ordinal);
    readonly Action<string> _away;                        // the brain: that member's GatherScriptState.Away() (when that member has state)
    readonly Action<string, float, float, float> _place;  // the brain: that member's fight place (member, At, X, Y) — only during a gather step
    public int Takes, Releases, Ignored;                  // Taken received, Released that ended a hold, Released ignored (no hold)
    public GatherCombatHold(Action<string> away, Action<string, float, float, float> place) { _away = away; _place = place; }
    public static GatherCombatHold Listening(Action<string> away, Action<string, float, float, float> place) { var h = new GatherCombatHold(away, place); h.Listen(); return h; }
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
        string m = r.Member ?? "";
        if (!_held.Remove(m)) { Ignored++; return; }
        Releases++;
        _away?.Invoke(m);
        _place?.Invoke(m, r.At, r.X, r.Y);
    }
}
