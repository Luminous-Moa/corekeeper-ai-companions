// AIStepScript — the common frame of the step scripts (실행층 정비 ① 설계 6장, 커밋 1). Unity-free (core-tests GS).
//
// A step script picks one of the choices the brain built (only what the character saw) by code rules instead of sending
// them to the decision model. Two kinds of rules plug into the same frame:
//   1. the gather rules (Core/AIGatherScript.cs, the first; gather steps)
//   2. the craft / give rules (① 영역: craft, smelt, place, store, take, give, drop, equip, hold — Core/AICraftScript.cs)
// The frame holds what every area needs and nothing of one area's choosing:
//   - the state of what was picked (CommitKey / CommitRunKey / CommitCat / CommitTier / CommitAt) and its hold
//   - the deferral table: a choice left out for a while (Defer / Leave / Excluded)
//   - the progress clock — its time only: what counts as progress is the area's (design 2-0, "진척 시계(값은 영역이 줌)")
//   - the self-recovery steps and their limit (StallSteps, LastStepAt), the upward-ask gate (one per ReplanGapSeconds)
//   - the interrupts R1 danger → retreat, R3 lost health ≥ 85 % of a food's heal (or ≤ 30 % health) → eat, R4 hungry → eat (design 2-7: the craft rules use them too)
//   - the return after a fight (Away: the clocks start over), the counts per rule and the seconds without progress
// The brain side has four common hooks (AIBrain.StepScript.cs: the pick at the end of a build, its apply on the next tick,
// every frame, every skill end); each calls the rules in charge. What stays the gather script's own is listed there.
using System;
using System.Collections.Generic;
using System.Text;

// The numbers the frame itself uses (the interrupts, the holds, the leave-out, the clocks). An area's own numbers are in
// its subclass (GatherScriptParams, CraftScriptParams).
public class StepScriptParams
{
    // R1: retreat starts at this share of health (the low-health line 35 %), the careful state ends at FleeHpEnd
    public float FleeHpStart = 0.35f, FleeHpEnd = 0.50f;
    public float DangerTiles = 8f;                 // = the brain's combat range: an enemy this near counts for R1 / R3
    public float RetreatHoldSeconds = 3f;          // a started retreat is kept at least this long
    // 검수 1-3: once a retreat started the enemy counts as near until DangerEndTiles (start 8, stop 12), and while the danger
    // state lasts a choice within DangerTiles of an enemy is left out for AvoidSeconds (so the body does not walk back to it)
    public float DangerEndTiles = 12f, AvoidSeconds = 60f;
    public float HealEatGapSeconds = 8f;           // 검수 1-4: after a healing food the next one waits this long (the healing comes in over time)
    // R3 (체력 먹기 2026-11-25, the user — replaces w4's 'from 30 % until 60 %'): with no enemy within DangerTiles, a healing
    // food is eaten when the missing health (less the heal still coming from a heal over time running on me) is at least
    // EatFitShare of its full heal (the user: about 15 % wasted is fine); of those, the one that wastes least (StepHealRule.Pick).
    // At or below EatHpStart (the emergency) the best one is eaten whatever it wastes. Foods only: a medicine (a potion, salve,
    // bandage — StepHealRule.IsMedicine) and a food that lowers health are never R3's (검수 M1 · M3, the user). No upper bound:
    // by default the health does not fill by itself (a player has no natural regeneration — game rule R22; gear's regeneration
    // below half health, a held item's heal over time or a bed's sleep are not counted: then a little more may be wasted), and
    // when the missing health is under EatFitShare of the smallest heal nothing fits.
    public float EatHpStart = 0.35f;
    public float EatFitShare = 0.85f;
    // a food that heals over time only while no heal over time runs on me with more than this left — in the fit rule, the
    // emergency and the rest's eat alike (검수 M2). Game rule R18 (EntityUtility.AddOrRefreshCondition / ShouldOverrideCondition):
    // the same condition again replaces the running one only when the running one's duration is not longer than the new one's
    // — then with the new value and the time started over (the rest of the running one is lost; the rates do not add up) —
    // and is ignored otherwise (the whole new food is lost). So 0: out of a fight there is no hurry (the combat script's
    // EatBuffSeconds is 2 s, eating in a fight). A food that heals at once may be eaten meanwhile (the coming heal subtracted).
    public float HotWaitSeconds = 0f;
    // R4: below 25 the game lowers max health and damage (AIFood.Meaning); w4 used 15 — 25 keeps out of that band.
    // Eating goes on until HungerEatEnd so one bite at 24 is not followed by the next bite a moment later.
    // 실기 1 (D2: four mushrooms 1.6 s apart, then a healing eat): out of the band is enough (stop 30), any two eats are
    // EatGapSeconds apart, and a food that heals starts the healing gap whichever rule ate it
    public int HungerEatStart = 25, HungerEatEnd = 30;
    public float EatGapSeconds = 3f;
    public float EmergencyPotionGapSeconds = 1.5f;
    public float RecentEatSettleSeconds = 0.5f;
    public float MinHoldSeconds = 2f;              // any started action is kept this long (danger and eating aside)
    public float FailExcludeSeconds = WayMemoryParams.Default.FailSeconds;
    public float StallExcludeSeconds = WayMemoryParams.Default.StallSeconds;
    public float StallStepGapSeconds = 10f;        // at most one self-recovery step per this
    public int MaxSelfSteps = 3;                   // self-recovery steps before the upper LLM is asked
    public float ReplanGapSeconds = 120f;          // = AINoProgress.ReportGapSeconds (the upper LLM's own periodic look is every 120 s)
    public float AwaySeconds = 15f;                // no script decision for this long: the script was not in charge (a fight) — the clocks start over
    public float WasteFloorSeconds = 10f;          // a stretch without progress longer than this is counted as wasted time
    public int? PotionPct;
    public bool HitsFleeOff;
    internal StepScriptParams CloneStepBase() => (StepScriptParams)MemberwiseClone();
}

// The row fields every area has: kind, key, the leave-out key, distance, enemy (design 6장 '행 꼴의 공통 칸').
public class StepRow
{
    public string Kind = "", Key = "", ExKey = "";
    public bool Heal;                  // an eat choice whose food heals
    public int HealHp;                 // 체력 먹기: its food's full heal by the game's rules (AICombatArms.Foods, as the combat script counts it); 0 unknown
    public bool HealsOverTime;         // 체력 먹기: its food heals over time (HealOverTime / HealOverTimePercentage)
    // 배고픔 먹기 순서 (R4, StepFeedRule; 검수 고침: by the effects only): the hunger one eat fills (-1 unknown, 0 fills none: not
    // eaten for hunger — a potion), the size of its other effects (StepFeedRule.Effects: -1 unknown), whether eating it lowers
    // health (never eaten by R3 / R4) and whether it is a medicine (potion, salve, bandage: never R3's)
    public int HungerAdd = -1;
    public int EffectSeconds = -1, EffectSum;
    public bool Hurts, Medicine;
    public float Dist;
    public float EnemyDist = -1f;      // from the choice's place to the nearest enemy in view (-1 none)
    public bool OneHitEnemy;           // an enemy kind that downed the character in one hit is within DangerTiles of the choice's place
    public bool InBase;                // the choice's place is in the main base or touches it (filled with EnemyDist)
    public bool InHotZone;             // destination or path enters an active danger zone
    public string HotZoneWhy = "";     // human-readable reason for the active danger zone block
    public int HotZoneSpotId = -1;     // active danger spot id blocking this row (-1 none)
}

// The facts of one look every area has.
public class StepFacts
{
    public float Now, X, Y;
    public int Hp = 1, MaxHp = 1, Hunger = -1;
    public float EnemyDist = -1f;      // the nearest enemy in view (-1 none)
    public bool OneHitNear;            // an enemy kind that downed this character in one hit is within DangerTiles
    // the nearest enemy with a way here, targeting me or not, an enemy walked past left out (R1 while Careful); NaN: not
    // filled — EnemyDist is used
    public float EnemyDistWay = float.NaN;
    public bool EnemyWayUnaware;       // … and it does not target me (the R1 line says so)
    public long EnemyWayE = -1;        // … its key (RetreatLoop.Key: entity index and version; -1 none or not filled) and its name (the retreat loop's count)
    public string EnemyWayName = "";
    public RetreatLoop Loop;           // the character's retreat loop count (Core/AIRetreatLoop.cs); null: R1 retreats as it always did
    // the nearest enemy with a way here that targets me or is within PreStrikeTiles, an enemy walked past left out (R3's
    // "no enemy near"); NaN: not filled — EnemyDist is used
    public float EnemyDistAware = float.NaN;
    public string RunningKey = "";     // "" nothing runs
    public bool ReplanPending;         // a request upward is on its way (none is asked again)
    // 체력 먹기: the heal still coming from heal-over-time conditions running on me (StepHealRule.PendingHeal) and the most
    // seconds one of them has left (0: none runs). Read only when a build has a healing eat choice.
    public int HotPending; public float HotLeft;
    public int DotPending;             // active burning remaining damage (AIVitals.BurnDotNow updated by AICombatSense.BurnRead)
    public bool RecoveryWait;          // combat recovery-wait state mirrored via AIWayLayer.Memory
    public bool HasHealFood;           // whether the character holds any non-medicine healing food
    public float PotionCooldownLeft;   // remaining shared healing-potion cooldown seconds (0 ready)
    public bool HurtRecent;            // took damage recently (AIVitals or live combat sense)
    public float LastAteAgo = -1f;              // seconds since any food/potion was eaten globally (-1 none/unset)
    public float LastInstantPotionAteAgo = -1f; // seconds since an instant healing potion was eaten globally (-1 none/unset)
}

// What one look picked.
public class StepPick
{
    public int Index = -1;             // the row to take (-1: none — stand until the next look)
    public string Rule = "", Why = "", Tier = "";
    public bool Replan; public string ReplanReason = "";
    public int Similar; public uint Seed; public int Draw = -1;
}

public abstract class StepScriptState
{
    public const string CatEat = "eat", CatRetreat = "retreat";
    public const string RuleLoopFight = "R1-싸우기";   // R1 asks for a fight instead of a retreat (Core/AIRetreatLoop.cs)
    public const string RuleDangerWait = "H-위험구역대기";   // waits outside an active danger zone without triggering IsRetreatRule
    public static string DangerWhy(string why) => string.IsNullOrEmpty(why) ? "활성 위험 구역" : why;
    public int LastDangerSpotId = -1;
    public bool LastDangerWaitTransient;
    public string LastRule = "";
    // an R1 pick that retreats (R1-싸우기 does not: it stands while the fight is judged)
    // a running skill that is a retreat (RetreatSkill retreat:x,y) or a keep-away (KeepAwaySkill away:near / away:far)
    public static bool IsRetreatKey(string key) => key != null && (key.StartsWith("retreat:", StringComparison.Ordinal) || key.StartsWith("away:", StringComparison.Ordinal));
    public static bool IsRetreatRule(string rule) => rule != null && rule.StartsWith("R1", StringComparison.Ordinal) && rule != RuleLoopFight;
    public uint Seed { get; private set; }
    public int Draws { get; private set; }
    uint _rng;
    protected StepScriptState(uint seed) { Seed = seed == 0 ? 2463534242u : seed; _rng = Seed; }
    // core-tests only (ScriptPickTests: Leave): told before (after = false) and after the call, with its arguments and result.
    // Null in the game: nothing is made then (the arguments of a ?.Invoke are not evaluated).
    internal static Action<StepScriptState, string, object[], bool, object> TestWatch;

    protected float Next01()
    {
        _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5; Draws++;
        return (_rng & 0xFFFFFF) / (float)0x1000000;
    }

    // True when a candidate row sits near a one-hit enemy or within danger range while Careful is active.
    public static bool RowNearEnemy(StepRow r, bool careful, float dangerTiles)
        => r != null && r.EnemyDist >= 0f && (r.OneHitEnemy || careful && r.EnemyDist <= dangerTiles);
    protected bool RowNearEnemy(StepRow r, StepScriptParams p) => RowNearEnemy(r, Careful, p.DangerTiles);

    // ---- the interrupts' state (R1 · R3 · R4, with their start / stop values)
    public bool Careful, Feeding, Fleeing;
    public float LastHealEatAt = -999f, LastEatAt = -999f, LastEmergencyPotionAt = -999f;
    private float _prevHealEatAt = -999f, _prevEatAt = -999f, _prevEmergencyPotionAt = -999f;
    private bool _eatCommitted;
    private string _eatCommitKey = "";
    private Action _eatCommitUndo;

    protected static bool InRecentEatSettle(float ago, StepScriptParams P)
        => ago >= 0f && ago < P.RecentEatSettleSeconds;

    // Restores eat gap timestamps and any commit-side state when an unapplied or unconsumed eat commit matches.
    public void RollbackUnappliedEat(string key = null)
    {
        if (!_eatCommitted) return;
        if (!string.IsNullOrEmpty(key) && !string.Equals(_eatCommitKey, key, StringComparison.Ordinal)) return;
        LastHealEatAt = _prevHealEatAt;
        LastEatAt = _prevEatAt;
        LastEmergencyPotionAt = _prevEmergencyPotionAt;
        _eatCommitted = false;
        _eatCommitKey = "";
        var undo = _eatCommitUndo;
        _eatCommitUndo = null;
        undo?.Invoke();
    }

    // Clears eat rollback tracking once an eat actually consumed or a non-eat decision takes over.
    public void ClearEatCommit()
    {
        _eatCommitted = false;
        _eatCommitKey = "";
        _eatCommitUndo = null;
    }

    protected void RecordEatCommit(float now, bool healEat, string key, bool emergencyPotion = false, Action onRollback = null)
    {
        _prevHealEatAt = LastHealEatAt;
        _prevEatAt = LastEatAt;
        _prevEmergencyPotionAt = LastEmergencyPotionAt;
        _eatCommitted = true;
        _eatCommitKey = key ?? "";
        _eatCommitUndo = onRollback;
        LastEatAt = now;
        if (healEat) LastHealEatAt = now;
        if (emergencyPotion) LastEmergencyPotionAt = now;
    }

    // ---- what was picked
    public string CommitKey = "", CommitRunKey = "", CommitCat = "", CommitTier = "";
    public float CommitAt;
    public virtual void ClearCommit() { CommitKey = ""; CommitRunKey = ""; CommitCat = ""; CommitTier = ""; }

    // Per-goal deferral table: choices temporarily left out until a deadline.
    protected readonly StepDeferTable _defer = new StepDeferTable();
    public bool Excluded(string exKey, float now) => _defer.ContainsActive(exKey, now) || now == _outNowAt && exKey != null && _outNow.Contains(exKey);
    readonly HashSet<string> _outNow = new HashSet<string>(StringComparer.Ordinal); float _outNowAt = -1f;
    // a place near an enemy in view: left out for `seconds` — inside the main base at this look only, nothing is kept (AIWayMemory.Danger)
    // true: kept
    protected bool LeaveOutNearEnemy(StepRow r, float now, float seconds)
    {
        if (!r.InBase) { Defer(r.ExKey, now + seconds, DeferKind.EnemyNear, "적 근처"); return true; }
        if (now != _outNowAt) { _outNow.Clear(); _outNowAt = now; }
        if (!string.IsNullOrEmpty(r.ExKey)) _outNow.Add(r.ExKey);
        return false;
    }
    protected static string AvoidedInBaseSay(int n) => n > 0 ? $" 기지 안 적 근처 {n}곳은 적이 보이는 동안만 뺌." : "";
    public int ExcludedCount(float now) => _defer.ActiveCount(now);
    public string ExcludedText(float now, int max = 4) => _defer.FormatActive(now, k => WayNotes.PlaceSay(k), max);
    public bool TryGetDefer(string exKey, float now, out StepDeferEntry entry) => _defer.TryGet(exKey, now, out entry);
    protected void Defer(string exKey, float until, DeferKind kind, string why, string reason = null)
    {
        if (_defer.Set(exKey, until, kind, why, reason)) Excluding(exKey);
    }
    public bool ReleaseDefer(string exKey) => _defer.Release(exKey);
    public bool ReleaseFailRest(string exKey) => _defer.TryGetRaw(exKey, out var entry) && entry.Kind == DeferKind.FailRest && _defer.Release(exKey);
    // Area-specific bookkeeping when a choice is newly deferred or extended.
    protected virtual void Excluding(string exKey) { }
    // Defers a pick that could not be started when rechecked.
    public void Leave(string exKey, float seconds, string why, float now)
    {
        TestWatch?.Invoke(this, "Leave", new object[] { exKey, seconds, why, now }, false, null);
        Defer(exKey, now + seconds, DeferKind.Stale, why, why); if (exKey == CommitKey) ClearCommit();
        TestWatch?.Invoke(this, "Leave", new object[] { exKey, seconds, why, now }, true, null);
    }

    // ---- the return after a fight: the brain says the script is not in charge now (a fight, the switch off) — the clocks
    // start over at its next look
    protected bool _away;
    public void Away() { _away = true; }

    // ---- the clocks: self-recovery steps, the last step, the last request upward, the last look; the progress clock's
    // start (what moves it is the area's)
    public int StallSteps;
    public float LastStepAt = -999f, LastReplanAt = -999f, LastDecisionAt = -999f;
    protected float _progressAt;

    // ---- what a live comparison counts
    public int Decisions, Replans; public float WastedSeconds;
    public readonly SortedDictionary<string, int> ByRule = new SortedDictionary<string, int>(StringComparer.Ordinal);
    protected void Count(string rule)
    {
        Decisions++; LastRule = rule ?? ""; ByRule[rule] = ByRule.TryGetValue(rule, out int n) ? n + 1 : 1;
        if (rule != null && !rule.StartsWith("R3", StringComparison.Ordinal) && !rule.StartsWith("R4", StringComparison.Ordinal) && rule != "G-먹는중" && rule != "M-돌아가기전먹기")
            ClearEatCommit();
    }

    // the upward ask: at most once per ReplanGapSeconds and never while one is on its way
    protected bool MayAskUpward(StepFacts f, StepScriptParams P) => !f.ReplanPending && f.Now - LastReplanAt >= P.ReplanGapSeconds;

    // the healing foods of a build (no medicine, none that lowers health), usable ones: R3's candidates — the move rules' fight-spot
    // gate and the eat before going back read the same list
    public static List<(int row, int heal, bool hot)> HealFoods<TRow>(IList<TRow> rows, Func<TRow, bool> usable) where TRow : StepRow
    {
        var foods = new List<(int row, int heal, bool hot)>();
        for (int i = 0; i < rows.Count; i++) if (rows[i].Kind == "eat" && rows[i].Heal && !rows[i].Hurts && !rows[i].Medicine && usable(rows[i])) foods.Add((i, rows[i].HealHp, rows[i].HealsOverTime));
        return foods;
    }
    protected static int FindKind<TRow>(IList<TRow> rows, string kind, Func<TRow, bool> ok) where TRow : StepRow
    {
        for (int i = 0; i < rows.Count; i++) if (rows[i].Kind == kind && ok(rows[i])) return i;
        return -1;
    }
    protected static string Cut(string s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length <= n ? s : s.Substring(0, n);

    // R1 danger → retreat, R3 lost health ≥ 85 % of a food's heal (or ≤ 30 % health) → eat, R4 hungry → eat — the interrupts every area shares (design 2-7). own: what the
    // script started still runs and "continue" (row cont) is offered. take: the area's pick of a row (it commits when cat is
    // not null). Returns the pick, or null when no interrupt took a row; noRetreat / noFood: the sentences of a danger
    // without a way back and of a hunger / low health without food (for the request upward).
    protected TPick Interrupts<TRow, TPick>(IList<TRow> rows, StepFacts f, StepScriptParams P, float hpFrac, bool own, int cont,
        Func<TRow, bool> usable, Func<int, string, string, string, string, TPick> take, out string noRetreat, out string noFood,
        bool skipEat = false)
        where TRow : StepRow where TPick : class
    {
        float now = f.Now;
        noRetreat = ""; noFood = "";
        if (P.FleeHpStart <= 0f) Careful = false;
        // ---- R1 danger (the enemy's distance has a start and a stop too: near from DangerTiles, until DangerEndTiles once fleeing)
        // while Careful the enemy counted is the nearest one with a way here (targeting me or not) — its start, its hold and its stop
        float ed = Careful && !float.IsNaN(f.EnemyDistWay) ? f.EnemyDistWay : f.EnemyDist;
        bool enemyNear = ed >= 0f && ed <= (Fleeing ? P.DangerEndTiles : P.DangerTiles);
        bool danger = enemyNear && (Careful || f.OneHitNear || Fleeing);
        if (!danger) Fleeing = false;
        // the character's flee (kept across the areas) ends when no enemy with a way is within DangerEndTiles while Careful
        if (f.Loop != null && f.Loop.Fleeing && !(Careful && ed >= 0f && ed <= P.DangerEndTiles)) f.Loop.Fleeing = false;
        bool unaware = Careful && !float.IsNaN(f.EnemyDistWay) && f.EnemyWayUnaware;
        string dangerWhy = f.OneHitNear ? $"한 번 맞으면 쓰러지는 적이 {f.EnemyDist:F1}칸" : $"체력 {f.Hp}/{f.MaxHp}(물러나기 시작 {P.FleeHpStart * 100:F0}%, 복귀 {P.FleeHpEnd * 100:F0}%)이고 적이 {ed:F1}칸{(unaware ? "(노리지 않는 적)" : "")}";
        // R3's "no enemy near": an enemy that targets me or is within the pre-strike tiles (a still one 4-8 tiles off does not stop
        // eating); not filled (NaN): the R1 distance as before
        bool awareNear = float.IsNaN(f.EnemyDistAware) ? enemyNear : f.EnemyDistAware >= 0f && f.EnemyDistAware <= P.DangerTiles;
        if (own && CommitCat == CatRetreat && !(cont >= 0 && rows[cont].InHotZone) && (danger || now - CommitAt < P.RetreatHoldSeconds))
            return take(cont, "R1-물러남유지", danger ? dangerWhy : $"물러나기 최소 유지 {P.RetreatHoldSeconds:F0}초", null, "");
        if (danger)
        {
            // the retreat loop: a retreat started (the character not already fleeing, in any area) because of one enemy that does not target me is counted
            // while Careful; after RetreatLoop.LoopMax of them the next such start within DangerTiles asks for a fight with it
            // instead (the wait row, else stand; the approach rules start the fight, say not now, or refuse it)
            bool loop = f.Loop != null && unaware && !f.OneHitNear && f.EnemyWayE >= 0 && !f.Loop.Fleeing;
            if (loop && ed <= P.DangerTiles && f.Loop.FightDue(f.EnemyWayE, now))
            {
                f.Loop.Ask(f.EnemyWayE, now);
                int w = FindKind(rows, "wait", usable);
                return take(w, RuleLoopFight, $"같은 적({f.EnemyWayName} {AIFmt.F(ed, 1)}칸, 노리지 않는 적) 때문에 물러나기 {RetreatLoop.LoopMax}번(체력 {AIFmt.F(P.FleeHpEnd * 100f, 0)}% 회복 전, 마지막 {AIFmt.F(f.Loop.SinceLast(f.EnemyWayE, now), 0)}초 전) — 이번엔 물러나지 않고 싸움", null, "");
            }
            int r = FindKind(rows, "retreat", usable);
            if (r >= 0 && rows[r].InHotZone) r = -1;
            if (r < 0) r = FindKind(rows, "away", usable);
            if (r >= 0 && loop) f.Loop.Note(f.EnemyWayE, f.EnemyWayName, rows[r].Kind == "retreat" ? "retreat" : rows[r].Key, now);
            if (r >= 0) { Fleeing = true; if (f.Loop != null) f.Loop.Fleeing = true; return take(r, "R1-위급물러남", dangerWhy, CatRetreat, ""); }
            noRetreat = " 위급(" + dangerWhy + ")인데 물러날 선택지가 없음.";
        }
        // no retreat taken now: the character waits, eats or goes back to what it was doing, so the retreat loop's flee ends — the
        // next R1 is a new retreat (retreat picks one after another with no other pick between stay one flee; a retreat or
        // keep-away skill still running keeps the flee)
        if (f.Loop != null && !IsRetreatKey(f.RunningKey)) f.Loop.Fleeing = false;
        if (skipEat) return null;

        // ---- R3 / R4 eating
        if (f.Hunger >= 0 && f.Hunger <= P.HungerEatStart) Feeding = true; else if (f.Hunger < 0 || f.Hunger >= P.HungerEatEnd) Feeding = false;
        if (own && CommitCat == CatEat) return take(cont, "G-먹는중", "먹기를 끝까지", null, "");
        // R3 (체력 먹기 2026-11-25): the fit rule at any health, or the emergency at EatHpStart (StepHealRule.Pick)
        if (!awareNear && !InRecentEatSettle(f.LastAteAgo, P) && now - LastHealEatAt >= P.HealEatGapSeconds && now - LastEatAt >= P.EatGapSeconds)
        {
            var foods = HealFoods(rows, usable);
            int k = StepHealRule.Pick(foods, f.Hp, f.MaxHp, hpFrac, f.HotPending, f.HotLeft, P.EatHpStart, P.EatFitShare, P.HotWaitSeconds, out string rule, out string why, f.DotPending);
            if (k >= 0) { RecordEatCommit(now, true, rows[foods[k].row].Key); return take(foods[k].row, rule, why + $", {P.DangerTiles:F0}칸 안 적 없음", CatEat, ""); }
            if (f.RecoveryWait && hpFrac < 0.95f && f.HotLeft <= P.HotWaitSeconds && foods.Count > 0)
            {
                int rk = AIWayMemory.EatPick(foods, Math.Max(0, f.MaxHp - f.Hp), f.HotPending, f.HotLeft, P.HotWaitSeconds);
                if (rk >= 0)
                {
                    RecordEatCommit(now, true, rows[foods[rk].row].Key);
                    return take(foods[rk].row, "R3-회복대기완충", $"회복 대기 완충({f.Hp}/{f.MaxHp}, {hpFrac * 100f:F0}% < 95%), {P.DangerTiles:F0}칸 안 적 없음", CatEat, "");
                }
            }
            if (foods.Count == 0 && hpFrac <= P.EatHpStart) noFood += " 체력이 낮은데 회복 음식이 없음.";
        }
        if (!awareNear && !InRecentEatSettle(f.LastInstantPotionAteAgo, P) && now - LastEmergencyPotionAt >= P.EmergencyPotionGapSeconds)
        {
            int pk = StepHealRule.PickEmergencyPotion(rows, usable, f.Hp, f.MaxHp, hpFrac, f.DotPending, f.HurtRecent, f.PotionCooldownLeft, P.EatHpStart, out string pRule, out string pWhy, P.PotionPct);
            if (pk >= 0)
            {
                RecordEatCommit(now, true, rows[pk].Key, emergencyPotion: true);
                return take(pk, pRule, pWhy + $", {P.DangerTiles:F0}칸 안 적 없음", CatEat, "");
            }
        }
        if (Feeding && !danger && !InRecentEatSettle(f.LastAteAgo, P) && now - LastEatAt >= P.EatGapSeconds)
        {
            // 배고픔 먹기 순서 (2026-11-25, the user; 검수 고침 · 2차): no effect but hunger first, then the smallest effect size — a heal counts in it (StepFeedRule)
            var foods = new List<(int row, bool heal, int healHp, int effSec, int effSum, int hunger)>();
            for (int i = 0; i < rows.Count; i++) if (rows[i].Kind == "eat" && rows[i].HungerAdd != 0 && !rows[i].Hurts && usable(rows[i])) foods.Add((i, rows[i].Heal, rows[i].HealHp, rows[i].EffectSeconds, rows[i].EffectSum, rows[i].HungerAdd));
            int k = StepFeedRule.Pick(foods), e = k >= 0 ? foods[k].row : -1;
            if (e >= 0 && rows[e].Heal && now - LastHealEatAt < P.HealEatGapSeconds) { }   // a food that heals was just eaten: its healing is waited for
            else if (e >= 0) { RecordEatCommit(now, rows[e].Heal, rows[e].Key); return take(e, "R4-배고파먹음", $"배고픔 {f.Hunger}/100(먹기 시작 {P.HungerEatStart} 이하, 그만 {P.HungerEatEnd} 이상), {StepFeedRule.Why(foods[k])}", CatEat, ""); }
            else noFood += " 배고픈데 먹을 것이 없음.";
        }
        return null;
    }

    public string StatsText(float standingSeconds, int upperCalls)
    {
        var sb = new StringBuilder();
        foreach (var kv in ByRule) { if (sb.Length > 0) sb.Append(", "); sb.Append(kv.Key).Append(' ').Append(kv.Value); }
        return $"decisions {Decisions}, upper replans {upperCalls}, standing {standingSeconds:F1}s, wasted(no progress) {WastedSeconds:F1}s, self-recovery steps now {StallSteps}, left out now — rules [{sb}]";
    }
}

// 체력 먹기 (2026-11-25, the user's decision): R3's choice of a healing food in the step scripts — Unity-free, one place for
// the frame (StepScriptState.Interrupts) and core-tests' old gather copy. The heal numbers are the combat script's
// (AICombatDecide.FoodHeal through AICombatArms.Foods: a food's FULL heal by the game's rules); the running heal over time
// is read from the conditions running on me (AIItems.RunningConditions).
public static class StepHealRule
{
    public const string FitRule = "R3-맞춰먹음", LowRule = "R3-체력낮아먹음", EmergencyPotionRule = "R3-비상물약";

    // Picks an instant healing potion out of combat only on low-HP emergency or active DoT/recent hurt below PotionLine.
    public static int PickEmergencyPotion<TRow>(IList<TRow> rows, Func<TRow, bool> usable,
        int hp, int maxHp, float hpFrac, int dotPending, bool hurtRecent, float potionCooldownLeft,
        float eatHpStart, out string rule, out string why, int? potionPct = null) where TRow : StepRow
    {
        rule = ""; why = "";
        if (rows == null || rows.Count == 0 || maxHp <= 0 || potionCooldownLeft > 0f) return -1;
        if (potionPct.HasValue && potionPct.Value <= 0) return -1;
        int missing = Math.Max(0, maxHp - hp);
        if (missing <= 0) return -1;
        bool lowEmergency = hpFrac <= eatHpStart;
        bool threatEmergency = dotPending > 0 || hurtRecent;
        if (!lowEmergency && !threatEmergency) return -1;

        if (potionPct.HasValue && potionPct.Value > 0)
        {
            int pctLine = (int)Math.Floor(maxHp * (potionPct.Value / 100.0) + 1e-6);
            if (hp > pctLine) return -1;
            int pick = -1, bestWaste = int.MaxValue, bestUse = int.MinValue;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r == null || r.Kind != "eat" || !r.Medicine || r.HealsOverTime || !r.Heal || r.HealHp <= 0 || r.Hurts) continue;
                if (usable != null && !usable(r)) continue;
                int waste = Math.Max(0, r.HealHp - missing);
                int use = Math.Min(r.HealHp, missing);
                if (pick < 0 || waste < bestWaste || (waste == bestWaste && use > bestUse))
                {
                    pick = i; bestWaste = waste; bestUse = use;
                }
            }
            if (pick >= 0)
            {
                rule = EmergencyPotionRule;
                why = $"비상 물약({hp}/{maxHp} ≤ 지정 선 {pctLine}, {potionPct.Value}%): 즉시 치유 물약(회복 {rows[pick].HealHp}) 복용";
                return pick;
            }
            return -1;
        }

        var cp = CombatScriptParams.Default;
        if (lowEmergency)
        {
            int pick = -1, bestUse = int.MinValue, bestWaste = int.MaxValue;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r == null || r.Kind != "eat" || !r.Medicine || r.HealsOverTime || !r.Heal || r.HealHp <= 0 || r.Hurts) continue;
                if (usable != null && !usable(r)) continue;
                int use = Math.Min(r.HealHp, missing);
                int waste = Math.Max(0, r.HealHp - missing);
                if (pick < 0 || use > bestUse || (use == bestUse && waste < bestWaste))
                {
                    pick = i; bestUse = use; bestWaste = waste;
                }
            }
            if (pick >= 0)
            {
                rule = EmergencyPotionRule;
                why = $"체력 비상({hp}/{maxHp}, {hpFrac * 100f:F0}% ≤ {eatHpStart * 100f:F0}%): 일반 회복 음식 불가, 즉시 치유 물약(회복 {rows[pick].HealHp}) 복용";
                return pick;
            }
        }
        if (threatEmergency)
        {
            int pick = -1, bestHeal = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r == null || r.Kind != "eat" || !r.Medicine || r.HealsOverTime || !r.Heal || r.HealHp <= 0 || r.Hurts) continue;
                if (usable != null && !usable(r)) continue;
                int line = AICombatDecide.PotionLine(r.HealHp, maxHp, cp);
                if (hp <= line && r.HealHp <= missing && r.HealHp > bestHeal)
                {
                    pick = i; bestHeal = r.HealHp;
                }
            }
            if (pick >= 0)
            {
                int line = AICombatDecide.PotionLine(rows[pick].HealHp, maxHp, cp);
                string cause = dotPending > 0 ? $"지속 피해 {dotPending}" : "최근 피격";
                rule = EmergencyPotionRule;
                why = $"{cause} 위기({hp}/{maxHp} ≤ 물약 기준 {line}): 즉시 치유 물약(회복 {rows[pick].HealHp}) 복용";
                return pick;
            }
        }
        return -1;
    }

    // the heal still coming from heal-over-time conditions running on me (game rule R20: every second value / 10 × (1 +
    // IncreasedHealthRegenEffectiveness / 100); HealOverTimePercentage max × value / 1000 × the same; fractions carried):
    // the rest of each counted at ceil(seconds left) ticks — rather too much than too little, so a food eaten meanwhile is not
    // counted onto health the running heal fills anyway. hotLeft: the most seconds left (0: none runs). Not counted (the real
    // heal is smaller then, so no waste either): poison's × 0.25.
    public static int PendingHeal(IEnumerable<(string id, int value, float left)> running, int maxHp, float effectivenessPct, out float hotLeft)
    {
        hotLeft = 0f; double mult = 1.0 + effectivenessPct / 100.0, total = 0;
        if (running != null)
            foreach (var c in running)
            {
                if (c.value <= 0 || c.left <= 0f) continue;
                double per;
                if (c.id == "HealOverTime") per = c.value / 10.0 * mult;
                else if (c.id == "HealOverTimePercentage") per = Math.Max(0, maxHp) * c.value / 1000.0 * mult;
                else continue;
                total += per * Math.Ceiling(c.left - 1e-4);
                if (c.left > hotLeft) hotLeft = c.left;
            }
        return (int)Math.Min(int.MaxValue, Math.Ceiling(total - 1e-9));
    }

    // a medicine, not a food (검수 M1, the user: the step scripts eat foods only; the fight's own rule is the combat script's):
    // the names the bag tidy's 회복약 kind uses (AIShare.Tidy: Potion / Salve / Bandage)
    public static bool IsMedicine(string id) => !string.IsNullOrEmpty(id) && (id.Contains("Potion") || id.Contains("Salve") || id.Contains("Bandage"));
    // 재검수 N2: … or a drink that heals and fills no hunger (HeartberrySoda, DistilledSlime: hunger 0 — a potion in use)
    public static bool IsMedicine(string id, bool heals, int hunger) => IsMedicine(id) || heals && hunger == 0;

    // 실기 결함 3 (2026-11-26: health rose 73 → 77 in 40 s with nothing eaten): the health the conditions on me give every second
    // apart from the timed heals over time of foods and potions — the game heals every second by the summed condition effects
    // HealOverTime (index 4, value / 10) and HealOverTimePercentage (index 78, max × value / 1000), × (1 + effect 105 / 100)
    // (HealFromConditionsSystem); those sums also hold untimed conditions (duration 0) that RunningConditions does not list:
    // a gear's 'below half health' regeneration (107), a near ally's healing aura (147), a held item's heal over time …
    // effHot / effHotPct: the two sums; running: the timed conditions on me — every timed one whose effect is a heal over time is
    // taken off (재검수 3 S1: the conditions table's effect HealOverTime: HealOverTime 5, HealthRegenFromBeingBelowHalfHealth 107,
    // HealOverTimeFromPotion 114, AuraHealingOverTime 147; HealOverTimePercentage 211). poisoned: Poisoned without
    // ImmuneToPoison — every heal × 0.25 (game rule R20; the minimum 1 a tick is left out). ≥ 0.
    static readonly HashSet<string> HotEffectIds = new HashSet<string>(StringComparer.Ordinal) { "HealOverTime", "HealthRegenFromBeingBelowHalfHealth", "HealOverTimeFromPotion", "AuraHealingOverTime" };
    public static float SteadyRegenPerSecond(int effHot, int effHotPct, IEnumerable<(string id, int value, float left)> running, int maxHp, float effectivenessPct, bool poisoned = false)
    {
        int hot = effHot, pct = effHotPct;
        if (running != null)
            foreach (var c in running)
            {
                if (c.value <= 0 || c.left <= 0f) continue;
                if (HotEffectIds.Contains(c.id)) hot -= c.value; else if (c.id == "HealOverTimePercentage") pct -= c.value;
            }
        double mult = (1.0 + effectivenessPct / 100.0) * (poisoned ? 0.25 : 1.0);
        double r = Math.Max(0, hot) / 10.0 * mult + Math.Max(0, maxHp) * Math.Max(0, pct) / 1000.0 * mult;
        return (float)r;
    }
    // 재검수 3 S3: under this a second the hp_note says nothing of it (it rounds to 0.0 — the plain 'no regeneration' stays)
    public const float SteadyRegenSayFrom = 0.05f;

    // R3's pick among the usable healing foods (row, full heal — 0 unknown —, heals over time; in the build's order; the caller
    // leaves out medicines and foods that lower health). The room = missing health − pending heal. Returns the index into foods
    // (-1: none), with the rule and the reason's words.
    //   low  (hpFrac ≤ eatHpStart, the emergency — first): the most useful heal whatever it wastes — useful = min(heal, room);
    //        equal → an instant heal, then the smaller heal (less waste), then the row order. A food that heals over time while
    //        one runs (more than hotWait left) is not eaten here either (검수 M2: it would only replace the running heal — the
    //        rate does not add up — or be ignored): with only such foods it waits for the running heal to end. A food of
    //        unknown heal only when no heal is known. (Least waste is not the emergency's measure: at 10 % a food of 20 that
    //        fits would be picked over one of 100.)
    //   fit  (above eatHpStart; no enemy near and the gaps are the caller's): a known heal with room ≥ fitShare × heal, and for a food
    //        that heals over time no running heal over time with more than hotWait left (eating it would replace the running
    //        one). Of those the one that wastes least (waste = heal − room, 0 when it fits wholly); equal waste → the larger heal
    //        (more health per bite; the smaller ones stay for a small gap later), then an instant heal (it lands now), then the
    //        row order.
    public static int Pick(IList<(int row, int heal, bool hot)> foods, int hp, int maxHp, float hpFrac, int pending, float hotLeft,
        float eatHpStart, float fitShare, float hotWait, out string rule, out string why, int dotPending = 0)
    {
        rule = ""; why = "";
        if (foods == null || foods.Count == 0) return -1;
        pending = Math.Max(0, pending);
        int dot = Math.Max(0, dotPending);
        int missing = Math.Max(0, maxHp - hp);
        bool burnEmergency = dot > 0 && maxHp > 0 && (hp <= dot || hp - dot <= maxHp * eatHpStart);
        int room = Math.Max(0, missing + (burnEmergency ? dot : 0) - pending);
        bool hotBusy = hotLeft > hotWait;
        string pend = pending > 0 ? $"(오는 지속 회복 {pending}, {hotLeft:F0}초 남음 — 빼면 {room})" : "";
        if (hpFrac <= eatHpStart || burnEmergency)
        {
            int pick = -1, use = int.MinValue;
            for (int k = 0; k < foods.Count; k++)
            {
                var x = foods[k];
                if (x.heal <= 0 || x.hot && hotBusy) continue;
                int u = Math.Min(x.heal, room);
                if (pick < 0 || u > use || u == use && (!x.hot && foods[pick].hot || x.hot == foods[pick].hot && x.heal < foods[pick].heal)) { pick = k; use = u; }
            }
            if (pick < 0 && !hotBusy) { for (int k = 0; k < foods.Count; k++) if (foods[k].heal <= 0) { pick = k; break; } }
            if (pick < 0) return -1;
            var p = foods[pick];
            rule = LowRule;
            string healTxt = p.heal > 0 ? $"음식 회복 {p.heal}{(p.heal > room ? $"(넘치는 {p.heal - room})" : "")}" : "음식 회복 모름";
            why = burnEmergency && hpFrac > eatHpStart
                ? $"활성 화상 예상 피해 {dot}(체력 {hp}/{maxHp} → {Math.Max(0, hp - dot)})로 위급 — 낭비와 상관없이 먹음: 잃은 체력 {missing}{pend}, {healTxt}"
                : $"체력 {hp}/{maxHp}이 {eatHpStart * 100:F0}% 이하라 위급 — 낭비와 상관없이 먹음(평소에는 잃은 체력이 음식 회복의 {fitShare * 100:F0}% 이상일 때만): 잃은 체력 {missing}{pend}, {healTxt}";
            return pick;
        }
        int best = -1;
        for (int k = 0; k < foods.Count; k++)
        {
            var x = foods[k];
            if (x.heal <= 0 || room < fitShare * x.heal - 1e-4 || x.hot && hotBusy) continue;
            if (best < 0) { best = k; continue; }
            var b = foods[best];
            int wx = Math.Max(0, x.heal - room), wb = Math.Max(0, b.heal - room);
            if (wx < wb || wx == wb && (x.heal > b.heal || x.heal == b.heal && !x.hot && b.hot)) best = k;
        }
        if (best >= 0)
        {
            var b = foods[best]; int waste = Math.Max(0, b.heal - room);
            rule = FitRule;
            why = $"체력 {hp}/{maxHp}: 잃은 체력 {missing}{pend} ≥ 음식 회복 {b.heal}의 {fitShare * 100:F0}%({(waste > 0 ? $"넘치는 {waste}" : "낭비 없음")}, 맞는 것 가운데 덜 낭비되는 것)";
            return best;
        }
        return -1;
    }
}

// 배고픔 먹기 순서 (2026-11-25, the user's decision; 검수 고침 — by the effects only; 2차 결정 — the heal is an effect too, one
// line): R4's choice of a food for hunger in the step scripts — Unity-free, one place for the frame and core-tests' old gather
// copy. The order:
//   ① a food with no effect but hunger — the one that fills the least hunger first (the bigger fill stays for later)
//   ② every other food by its effect size, the smallest first (StepFeedRule.Size: Σ seconds of its buffs + HealSecondsPerHp ×
//      its full heal), then the smaller summed value, then the least hunger
// Not offered here (the caller leaves them out): a food that fills no hunger (a potion: 0) and a food that lowers health.
// Unknown values (-1: a row without the facts) come after known ones in the inner order; without facts a plain food still
// comes before a healing one (the old order). Ties keep the build's order.
public static class StepFeedRule
{
    // a permanent condition (IncreasedMaxHealthPermanent of the giant mushroom, golden foods …) counts as this many seconds:
    // ten hours — more than any timed buff (cooked dishes give 600 s, longer with LongerCookedFoodBuffs)
    public const int PermanentSeconds = 36000;

    // the size of a food's effects other than hunger and healing, from the conditions eating it gives (raw: conditionData,
    // cooked: the cooked conditions — AICombatArms.GameConds): seconds = Σ per effect its duration (a permanent one
    // PermanentSeconds, an instant one 1); sum = Σ |value| (the tie-break). The duration is the measure because the values have
    // different units (%, points, tiles, 1/10 per second) and cannot be added: how long and how many buffs a food gives is
    // what is lost when it is eaten for hunger (a raw crop's 60 s light against a dish's 600 s buffs). heals: a healing effect
    // (HealthAddition / HealthAdditionPercentage / HealOverTime / HealOverTimePercentage above 0); hurts: eating it lowers health
    // (HealthReduction, or a health effect below 0).
    // permanent(id): the conditions table's isPermanent (재검수 N3: GiantMushroomBuff, AmberLarvaBuff … are permanent with a name
    // that does not end in Permanent); null → the name's ending only
    public static void Effects(IEnumerable<(string id, int value, float duration)> conds, out int seconds, out int sum, out bool heals, out bool hurts, Func<string, bool> permanent = null)
    {
        seconds = 0; sum = 0; heals = false; hurts = false;
        if (conds == null) return;
        foreach (var c in conds)
        {
            if (string.IsNullOrEmpty(c.id) || c.id == "None" || c.id == "HungerAddition" || c.value == 0) continue;
            bool health = c.id == "HealthAddition" || c.id == "HealthAdditionPercentage" || c.id == "HealOverTime" || c.id == "HealOverTimePercentage";
            if (c.id == "HealthReduction" || health && c.value < 0) { hurts = true; continue; }
            if (health) { heals = true; continue; }
            bool perm = c.id.EndsWith("Permanent", StringComparison.Ordinal) || permanent != null && permanent(c.id);
            int sec = perm ? PermanentSeconds : c.duration > 0f ? (int)Math.Ceiling(c.duration) : 1;
            seconds = (int)Math.Min(int.MaxValue, (long)seconds + sec);
            sum = (int)Math.Min(int.MaxValue, (long)sum + Math.Abs((long)c.value));
        }
    }

    // one health point of a food's full heal counts as this many seconds of a buff in the effect size (2차 결정: the heal is an
    // effect too). 10: a common raw healing crop (HeartBerry / LarvaMeat 58 → 580) weighs about one cooked buff (600 s), so a
    // dish with two 600 s buffs and its own heal comes after those crops; a dish with two buffs and no heal (1200) comes before
    // a raw food with a big heal (Pewpaya 132 → 1320) — one line, as the user decided; among raw foods a big heal after a small
    // one; a raw fish with a 600 s buff and 100 heal (1600) after a plain heal of 100 (1000). (Knowledge data, 아이템-사용: the
    // raw heals are 44 – 207 (StarlightNautilus 371), a raw buff 60 – 300 s (RainbowKelp 1500 in all), a dish's buffs 600 s each.)
    public const int HealSecondsPerHp = 10;

    // the effect size: -1 unknown (no effect facts, or a healing food whose heal is not known)
    public static int Size(bool heal, int healHp, int effSec)
    {
        if (effSec < 0 || heal && healHp <= 0) return -1;
        return (int)Math.Min(int.MaxValue, (long)effSec + (heal ? (long)HealSecondsPerHp * healHp : 0));
    }
    // 0: no effect but hunger; 1: any effect (a healing food with unknown facts is 1, a plain one with unknown facts 0 — the old order)
    public static int Tier(bool heal, int healHp, int effSec) { int z = Size(heal, healHp, effSec); return z < 0 ? (heal ? 1 : 0) : z == 0 ? 0 : 1; }
    static int Known(int v) => v < 0 ? int.MaxValue : v;

    public static int Pick(IList<(int row, bool heal, int healHp, int effSec, int effSum, int hunger)> foods)
    {
        int best = -1;
        if (foods == null) return -1;
        for (int k = 0; k < foods.Count; k++)
        {
            var x = foods[k];
            if (best < 0) { best = k; continue; }
            var b = foods[best];
            int c = Tier(x.heal, x.healHp, x.effSec).CompareTo(Tier(b.heal, b.healHp, b.effSec));
            if (c == 0) c = Known(Size(x.heal, x.healHp, x.effSec)).CompareTo(Known(Size(b.heal, b.healHp, b.effSec)));
            if (c == 0) c = x.effSum.CompareTo(b.effSum);
            if (c == 0) c = Known(x.hunger).CompareTo(Known(b.hunger));
            if (c < 0) best = k;
        }
        return best;
    }

    // the reason's words for the record: what kind was picked and the order
    public static string Why((int row, bool heal, int healHp, int effSec, int effSum, int hunger) x)
    {
        string hun = x.hunger > 0 ? $"배고픔 +{x.hunger}" : "배고픔 모름";
        int z = Size(x.heal, x.healHp, x.effSec);
        string parts = (x.effSec > 0 ? $"버프 {x.effSec}초" : "") + (x.heal && x.healHp > 0 ? $"{(x.effSec > 0 ? " + " : "")}회복 {x.healHp}×{HealSecondsPerHp}" : "");
        string kind = z == 0 ? $"배고픔 외 효과 없는 음식({hun})" : z > 0 ? $"효과 {z}초어치 음식({parts}, {hun})" : $"효과 모름({(x.heal ? "회복 음식, " : "")}{hun})";
        return $"고른 것 {kind} — 순서: 배고픔 외 효과 없는 것(배고픔 적게 차는 것부터) → 효과가 작은 것부터(버프 지속 초 + 회복 1당 {HealSecondsPerHp}초; 체력 깎는 음식·물약은 먹지 않음)";
    }
}
