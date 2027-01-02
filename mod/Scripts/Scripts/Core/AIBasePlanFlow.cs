// AIBasePlanFlow — 기지 설계 ①단계 B7 (설계 2026-11-15-기지설계-1단계 design.md 3.1 · 3.5 · 3.6 · 4.1 · 4.3 · 6A.6, 9장 B7 줄; S4
// design-s4.md 6.8): when the base design is judged and what its replies do — the rules only, no game in them. Unity-free:
// core-tests BASEPLANFLOW. B8a wires it: the game's AIBasePlan.cs (the one game file) registers these kinds on S4's world flow
// next to base_area, reads, sends, saves; the switch rule (SwitchOn: baseplan.off · baseplan-dig.off · baseplan-ground.off) is here.
//   the kinds        base_plan · farm_plan on S4's kind-free runner (JudgeFlow, Core/AIBaseAreaFlow.cs), registered by name with
//                    every value given (S4 C1 검수 L6): the world's members on in the members' table order (AIBaseAreaFlow.WorldMembers),
//                    passing on (429 · 503 login/auth/spawn · 400 unknown member → the next member; the last one's: a failed call,
//                    tried again — 3.5), the queue after base_area (base_area 0 <
//                    base_plan 1 < farm_plan 2), the auto gap (base_plan 20 min a base, farm_plan 15 min), the host gap 60 s, the
//                    reader (AIBasePlanRules.Check / AIFarmPlanRules.Check: Accept · AskAgain · None → the stand-in)
//   BasePlanBrain    one per world, beside the world's JudgeFlow:
//     P1 (4.1)       the switch on (사용자 결정 2026-11-15 '기지 설계도 기본으로': on unless AIPlayers/baseplan.off is there), no design of this base point, the range ready — the S4 record llm · host · fallback (고침 2 G4),
//                    or with basearea off the S1 map's base-point zone
//     P2             the base moved: base_plan · farm_plan's generation up (an answer on its way comes back late), their open dig
//                    jobs stopped (moved); P1 of the new point follows (host gap, not the 20 min auto gap)
//     P3 (4.3)       the widen signals counted each look: S-farm (plan total over the farm room by more than max(1, 10 %)) twice in
//                    a row and only with a waiting farm worker (고침 3 N3), S-slot at once; one widen judgement → its dig job done
//                    or stopped after trying → counted again → the same key still standing: tries + 1 (paused · stopped for no
//                    worker / the host / a move: not); tries 2 → stuck: no more auto calls for it, one host notice. An answer that
//                    does not solve it is one try at once (3.4 12); one whose digs are 0 tiles after the check (and solves it no
//                    other way) is stuck at once with the reasons (사용자 결정 4: the notice words for user_walls on by default)
//     P4             the S4 range changed (Rev): over 20 % of a zone out of the range, a slot not placed out of it, or the
//                    range's source fallback → llm / host. (재검수 꼭 1) 'out' only for the tiles inside when the design was read
//                    (BasePlanZone.Inside: the read's range ∪ its dig tiles ∪ the dug ones); an open dig job's tiles count as
//                    inside; an older record takes its inside from the range at the first ready look. (꼭 2) compared — and the
//                    record taking the Rev — only with S4's record of this point and its inside there (AreaReady, InRange)
//     P5             '/ai base 설계 다시' (60 s gap) and the test command (no gap)
//     stuck released (4.3) by the host's P5, a gear change, an S4 Rev change (every key), the farm plan changed, ground blocks
//                    came (the farm key). (재검수 꼭 4, G3 kept) the Rev changes are gathered while a dig job of the base is open
//                    and release once when none is; a key's stuck notice once until the host or a gear change. (HEAD 결정 5) a
//                    key stuck because digging was off (DigOff) is released when it is on again (BasePlanLook.DigOn)
//     no slot while widening cannot help (사용자 결정 1, 2026-11-15: only 'stop'; the setting file baseplan-noslot.txt is gone)
//                    — the key stuck, or the judge cannot be used now: that item's placing stops (Block words, can_do.place leaves it
//                    out, one host notice); when it clears (stuck released, the judge back) it is placed again
//     judge down     (B7 검수 꼭 3, HEAD) only a real failed call (429 · timeout · an error: the bridge's 85 % skip is gone, a 429 is a
//                    failed call like any other) makes it down, and only an answer that came (Accept · asked again · the stand-in
//                    after bad answers) makes it up — the runner giving up is no 'up'. While down with no judgement open the auto
//                    calls of the base (P1 · P3 · P4) wait DownRetryMs (3판 2.1: 1 min) after the last failure, then try again (the runner's
//                    1 · 5 · 15 · 60 min once more); the host's P5 does not wait. The notice once a key a down spell. (재검수 꼭 3)
//                    with a key stopped (not stuck) and no judgement open the brain itself starts its P3 then (no S-slot count
//                    comes: the item is out of can_do.place), in the 4 an hour
//     the Rev        (꼭 2) S4's Rev (AIBaseArea.Rev) counts from 0 at every start: the record's area_rev means nothing across a
//                    restart — the stuck release by Rev is a change the brain saw in this session (its first look only takes the
//                    Rev); P4 still compares the record's area_rev and area_source, which (꼭 1) are those of the read the design
//                    was made on (BasePlanJudgeMap), not of the look when the answer came
//     a moved base   (꼭 5) the signals, Hold and Stopped work only on the record of the base point now (and the signals only with its
//                    range ready, as P1): an old point's signals and stuck keys do nothing at the new point
//     an hourly cap of 4 judgements a kind (4.4; the runner's 8 an hour over all kinds stays the last shield); the test command not
//     counted. 3판 2.1: base_plan's 4 an hour are its sends (a retry, the ask again, turn 2 — JudgeKind.HourSends), a failed call tried
//     again every minute (RetryMs {1 min}, RetryForever), each failure's why said once by a member at once (Notice judgefail:…)
//   3판 2.2 (1턴 채택 · 경고 있을 때만 2턴): turn 1 read → Accept when it has no warning of its own and no cut row tile; else
//     AcceptThenAsk (its zones · rows · slots taken at once, the rest — the dig job and its notice, the moves and their questions, the
//     signal's try — when the judgement ends) and turn 2 (Turn2Text) → confirm · unreadable · failed: Close (turn 1 stays); a fixed answer:
//     Accept (the turn-1 slots placed meanwhile kept as seen, the members' holds moved: AIBasePlanPlace)
//   Apply            an accepted base_plan answer → the base's record (zones, slots, a planned dig job with its todo and
//                    keep_user_walls); an accepted farm_plan → the farm plan's crops (the grounds and patches: B10)
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>The base_plan judge's map handed through the runner (JudgeMap.Payload): the input, the grid, the ask (FarmTotal …).</summary>
public sealed class BasePlanJudgeMap
{
    public BasePlanInput Input; public BasePlanGrid Grid; public BasePlanAsk Ask;
    public string Signal => Input?.Signal ?? "";
    // B7 검수 꼭 1: the S4 range this map was read with (the look at the read) — the record's area_rev · area_source are these, not
    // the look's when the answer came (the range may change between: a retry sends the map read before, a host fix while it is sent)
    public int AreaRev; public string AreaSource = "";
}
// B10: Fit — the ground fit read with the facts (바닥 붙이기 at the accept); null: none (the crops as answered)
public sealed class FarmPlanJudgeMap
{
    public FarmPlanInput Input;
    public string Hash = "";
    public FarmFit Fit;
    public bool RootConfirmed;
    public int BadAnswers;
    public string SnapshotJson = "";
    public List<(string Member, long At)> DeepConsumed;
}

/// <summary>B10 (4.2): what the members have now for the farm plan's triggers (F2 the seed kinds, F6 the blocks of a seed's ground).</summary>
public sealed class FarmSeen
{
    public readonly List<string> Seeds = new List<string>();   // stock, plus planted crops for manual requests
    public void AddPlanSeeds(FarmPlanInput input, IEnumerable<FarmSeedFact> candidates)
    {
        foreach (var seed in candidates)
            if (input.CanPlan(seed) && !Seeds.Contains(seed.Seed)) Seeds.Add(seed.Seed);
    }

    public bool WantsField;                                    // a member's goal needs a main-base field
    public Func<string, int> BlocksFor;                         // seed → the usable blocks of its grounds to spare (AIFarmBeds.Spare; null: not known)
    public bool GroundOn = true;                                // review-b10 꼭 1: the ground fix on (no baseplan-ground.off) — F6 only then
}

/// <summary>What the game sees of the base when the brain looks (B8 fills it).</summary>
public sealed class BasePlanLook
{
    public bool On;                          // the base design's switch: on unless AIPlayers/baseplan.off is there (기본 켬, B8 reads it)
    public string BaseId = "base"; public int X, Y;
    public bool AreaOn;                      // the base range (S4) on: unless AIPlayers/basearea.off is there
    public string AreaSource;                // the S4 record of this base point: llm · host · fallback; null: none (or of another point)
    public int AreaRev;                      // S4's Rev of it (AIBaseArea.Rev)
    public bool S1Zone;                      // basearea off: the S1 map has the base point's zone
    public Func<int, int, bool> InRange;     // S4 inside now (P4); null: no range
    public bool? DigOn;                      // 재검수 HEAD 결정 5: digging on (no baseplan-dig.off: AIBasePlan.DigOn); null: not known (nothing released)
    public AIPlacedObjects Ledger;           // the placed-object ledger (P4: a placed slot out of the range is asked for only when an AI member's); null: not read
}

/// <summary>One widen signal as counted now (4.3): S-farm (Farm) or S-slot (Slot).</summary>
public sealed class SignalNow
{
    public string Key = ""; public bool Stands; public int Short; public bool Worker;
    public bool Urgent;
    public const string FarmKey = "farm";
    public const string FirstFarmKey = "farm:first";
    /// <summary>The mark the brain hands with the redesign a design made before any member joined gets (its input: MembersJoined, no widen signal).</summary>
    public const string MembersKey = "members0";
    /// <summary>S-farm: the plan's total over the farm room (확인된 칸만, 6A.8) by more than max(1, total × 10 %). worker: a member on a farm
    /// goal with no mode whose PlanView.Want &gt; 0 while the zones have no tile to till (고침 3 N3).</summary>
    public static SignalNow Farm(int total, int room, bool worker)
    {
        int shortBy = total - room;
        return new SignalNow { Key = FarmKey, Stands = total > 0 && shortBy > Math.Max(1, total / 10), Short = Math.Max(0, shortBy), Worker = worker };
    }
    /// <summary>S-slot: SlotFor found no slot of this size (key slot:station1x1, slot:chest1x1, slot:power_use1x1 …) — stands at once.</summary>
    public static SignalNow Slot(string item, int w, int h, bool stands, string use = null) =>
        new SignalNow { Key = SlotKey(item, w, h, use), Stands = stands, Worker = true };
    public static string SlotKey(string item, int w, int h) => SlotKey(item, w, h, null);
    public static string SlotKey(string item, int w, int h, string use)
    {
        string prefix;
        if (AIBasePlanRules.KindOf(item) == "store") prefix = "chest";
        else if (!string.IsNullOrEmpty(use) && AIBasePlanSlots.IsDedicatedUse(use)) prefix = use;
        else if (string.IsNullOrEmpty(use) && AIBasePlanSlots.IsPowerSlotUse(AIBasePlanRules.RowKindByName(item))) prefix = AIBasePlanRules.RowKindByName(item);
        else prefix = "station";
        return "slot:" + prefix + w.ToString(CultureInfo.InvariantCulture) + "x" + h.ToString(CultureInfo.InvariantCulture);
    }
}

// NoUpper: said instead when the speaking member's upper LLM cannot take words (read when said); "" — Text either way
public sealed class BasePlanNotice { public string Key = "", Text = "", NoUpper = ""; }

/// <summary>사용자 결정 1: what placing an item does while its slot cannot be made — Stop (Block with Why, can_do.place leaves it out) or wait.</summary>
public sealed class PlanPlaceHold
{
    public bool Stop; public string Why = "";
    public static readonly PlanPlaceHold Go = new PlanPlaceHold();
}

// Immutable result of a member-requested farm plan judgement: whether a plan came of it and the plan before and after it as
// the farm plan's line shows them (null: no plan). Changed: accepted and not the same line values as an existing plan before.
public sealed class BasePlanFarmAskDone : IEventPayload
{
    public bool Accepted { get; }
    public FarmPlanLine Before { get; }
    public FarmPlanLine After { get; }
    public bool Changed { get; }
    public int BeforeTotal => Before?.Total ?? 0;
    public int AfterTotal => After?.Total ?? 0;

    public BasePlanFarmAskDone(bool accepted, FarmPlanLine before, FarmPlanLine after)
    {
        Accepted = accepted;
        Before = before;
        After = after;
        Changed = accepted && !FarmPlanLine.Same(before, after);
    }

    public static BasePlanFarmAskDone Judged(bool accepted, BasePlanFarm before, BasePlanFarm after) =>
        new BasePlanFarmAskDone(accepted, FarmPlanLine.Of(before), FarmPlanLine.Of(after));
}

public static class AIBasePlanFlow
{
    public static string FormatFarmAskDone(BasePlanFarmAskDone done)
    {
        if (done == null || !done.Accepted) return "밭 계획 다시 끝: 판단이 계획을 내지 못해 계획 그대로";
        if (!done.Changed) return $"밭 계획 다시 끝: 계획 그대로({AIFarmPlanFacts.Report(done.After)})";
        return $"밭 계획 다시 끝: 합계 {done.BeforeTotal}칸 → {done.AfterTotal}칸, {AIFarmPlanFacts.Report(done.After)}";
    }
    public const long AutoGapMs = 20 * 60 * 1000L;        // 4.4: an auto base_plan once in 20 min a base
    public const long FarmAutoGapMs = 15 * 60 * 1000L;    // farm_plan's auto (F1 · F2 · F6): 4 an hour at most anyway
    public const long HostGapMs = 60 * 1000L;             // P5 '/ai base 설계 다시' once in 60 s
    public const int HourJudges = 50;                     // per-kind hourly limit for base_plan sends and farm_plan starts
    public static readonly long[] BasePlanRetryMs = { 60 * 1000L, 60 * 1000L, 2 * 60 * 1000L, 5 * 60 * 1000L };
    public const double ZoneOut = 0.2;                    // P4: a zone over 20 % out of the range
    public const int StuckTries = 2;                      // 4.3: tries 2 → stuck
    // B7 검수 꼭 3: the judge down, the runner gave up — the auto calls try again this after the last failure. 3판 2.1 (사용자 결정): 1 min
    public const long DownRetryMs = 60 * 1000L;
    public const long FirstRetryMs = 60 * 1000L;          // 3판 2.1: two unreadable turn-1 answers of a first design — asked again after 1 min (not the 20 min auto gap)
    public const long BasePlanBridgeSec = 240, BasePlanRequestSec = 260, BasePlanLostMs = 280 * 1000L;   // 3판 2.1: bridge < mod request < runner (others 150 < 160 < 180)
    public const long FarmDeepCooldownSec = 600;          // F9 world-wide cooldown between deep farm_plan runs (10 min)
    public const string HubFarmMember = "hub";
    public const string DigOffWhyKo = "기지 땅 파기 설정 꺼짐";

    // B8a (고침 4 결정 5 '기지 설계도 기본으로'): the three switches, as S4's AIBaseAreaFlow.SwitchOn — on unless the off file is
    // there (AIPlayers\baseplan.off; the dig · ground ones: the base design on and their own .off not there). An old baseplan.on
    // is not looked at. A look that throws is off (the game's look, AIFileFlags.Exists, does not throw: a failed look is on). The
    // game's one reader is AIBasePlan (On · DigOn · GroundOn).
    public const string OffFile = "baseplan.off", DigOffFile = "baseplan-dig.off", GroundOffFile = "baseplan-ground.off";
    public const string MoveOffFile = "baseplan-move.off";   // ②단계 N5 (5.1): the moves (on unless there). 3판 2.5: baseplan-near.off gone with the near fill
    sealed class PathCache { public readonly string Dir, Path; public PathCache(string d, string p) { Dir = d; Path = p; } }
    static PathCache _offCache, _digOffCache, _groundOffCache, _moveOffCache;
    static string CachedOffPath(ref PathCache slot, string aiPlayersDir, string file)
    {
        var c = System.Threading.Volatile.Read(ref slot);
        if (c != null && string.Equals(c.Dir, aiPlayersDir, StringComparison.Ordinal)) return c.Path;
        string p = System.IO.Path.Combine(aiPlayersDir, file);
        if (aiPlayersDir != null) System.Threading.Volatile.Write(ref slot, new PathCache(aiPlayersDir, p));
        return p;
    }
    public static string OffPath(string aiPlayersDir, string file = OffFile)
    {
        if (file == OffFile) return CachedOffPath(ref _offCache, aiPlayersDir, OffFile);
        if (file == DigOffFile) return CachedOffPath(ref _digOffCache, aiPlayersDir, DigOffFile);
        if (file == GroundOffFile) return CachedOffPath(ref _groundOffCache, aiPlayersDir, GroundOffFile);
        if (file == MoveOffFile) return CachedOffPath(ref _moveOffCache, aiPlayersDir, MoveOffFile);
        return System.IO.Path.Combine(aiPlayersDir, file);
    }
    public static bool SwitchOn(string aiPlayersDir, Func<string, bool> exists, string file = OffFile)
    {
        try
        {
            if (exists(OffPath(aiPlayersDir, OffFile))) return false;
            return file == OffFile || !exists(OffPath(aiPlayersDir, file));
        }
        catch { return false; }
    }

    public static readonly JudgeKind BasePlan = new JudgeKind
    {
        Name = "base_plan", LoadTag = "baseplan", Order = 1, Members = new[] { "claude", "gpt", "gemini", "grok" }, PassOn = true,
        PromptRev = AIBasePlanMap.PromptRev, AutoGapMs = AutoGapMs, HostGapMs = HostGapMs,
        Radius = AIBaseAreaMap.Radius, WideRadius = AIBaseAreaMap.WideRadius, Read = ReadBasePlan,
        LostMs = BasePlanLostMs, RetryMs = BasePlanRetryMs, RetryForever = true, HourSends = HourJudges,
    };
    public static readonly JudgeKind FarmPlan = new JudgeKind
    {
        Name = "farm_plan", LoadTag = "farmplan", Order = 2, Members = new[] { "claude", "gpt", "gemini", "grok" }, PassOn = true,
        PromptRev = AIFarmPlanRules.PromptRev, AutoGapMs = FarmAutoGapMs, HostGapMs = HostGapMs,
        Radius = AIBaseAreaMap.Radius, WideRadius = AIBaseAreaMap.WideRadius, Read = ReadFarmPlan,
        LostMs = BasePlanLostMs,
    };

    /// <summary>The two kinds registered on the world's runner (by name, every value given). false: one was refused (logged by the flow).</summary>
    public static bool Register(JudgeFlow f) => f != null && (f.Register(BasePlan) & f.Register(FarmPlan));

    // 3판 2.2: turn 1 — Accept (no warning of its own, no cut row tile), AcceptThenAsk (turn 2's words in Retry), AskAgain (C0 only),
    // Fallback (unreadable twice); turn 2 (job.Review) — {"confirm":true} before Check → Close, a readable answer → Accept (its warnings
    // only into the record), unreadable → Close (no ask again)
    static JudgeRead ReadBasePlan(JudgeAnswer a)
    {
        var m = a.Map as BasePlanJudgeMap;
        bool review = a.Job != null && a.Job.Review;
        if (m?.Grid == null) return new JudgeRead { Next = review ? JudgeNext.Close : JudgeNext.Fallback, Why = "지도 없음" };
        var ask = m.Ask ?? (m.Ask = new BasePlanAsk());
        if (review)
        {
            if (!a.Failed && AIBasePlanRules.Confirm(a.Raw)) return new JudgeRead { Next = JudgeNext.Close, Why = "2턴: confirm (1턴 그대로)" };
            ask.Asked = AIBasePlanRules.AskMax;
            var v2 = AIBasePlanRules.Check(m.Grid, a.Failed ? "" : a.Raw, ask);
            if (v2.Result != BasePlanVerdict.Kind.Accept) return new JudgeRead { Next = JudgeNext.Close, Why = "2턴 답을 읽지 못함(1턴 그대로): " + (a.Failed ? "답이 너무 김" : v2.Error) };
            return new JudgeRead { Next = JudgeNext.Accept, Verdict = v2, Why = v2.Why ?? "" };
        }
        ask.Asked = a.Asked; ask.Placed = null;
        var v = AIBasePlanRules.Check(m.Grid, a.Failed ? "" : a.Raw, ask);
        if (a.Failed) v.Error = "답이 너무 김: " + v.Error;
        if (v.Result == BasePlanVerdict.Kind.Accept && v.NeedsTurn2)
            return new JudgeRead { Next = JudgeNext.AcceptThenAsk, Verdict = v, Retry = AIBasePlanMap.Turn2Text(m.Grid, v, a.Raw), Why = v.Why ?? "" };
        return new JudgeRead
        {
            Next = v.Result == BasePlanVerdict.Kind.Accept ? JudgeNext.Accept : v.Result == BasePlanVerdict.Kind.AskAgain ? JudgeNext.AskAgain : JudgeNext.Fallback,
            Verdict = v, Retry = v.Result == BasePlanVerdict.Kind.AskAgain ? v.RetryNote : "",
            Why = v.Result == BasePlanVerdict.Kind.None ? $"나쁜 답 {a.Asked}번: {v.Error}" : v.Why ?? "",
        };
    }

    static JudgeRead ReadFarmPlan(JudgeAnswer a)
    {
        var m = a.Map as FarmPlanJudgeMap;
        if (m?.Input == null) return new JudgeRead { Next = JudgeNext.Fallback, Why = "사실 없음" };
        int badTry = m.BadAnswers + 1;
        var v = AIFarmPlanRules.Check(m.Input, a.Failed ? "" : a.Raw, badTry, m.RootConfirmed);
        if (a.Failed) v.Error = "답이 너무 김: " + v.Error;
        if (v.Result == FarmPlanVerdict.Kind.AskAgain && v.RootConfirmAsked)
        {
            m.RootConfirmed = true;
            return new JudgeRead { Next = JudgeNext.AskAgain, Verdict = v, Retry = v.RetryNote, Why = v.Error };
        }
        if (v.Result != FarmPlanVerdict.Kind.Accept) m.BadAnswers = badTry;
        return new JudgeRead
        {
            Next = v.Result == FarmPlanVerdict.Kind.Accept ? JudgeNext.Accept : v.Result == FarmPlanVerdict.Kind.AskAgain ? JudgeNext.AskAgain : JudgeNext.Fallback,
            Verdict = v, Retry = v.Result == FarmPlanVerdict.Kind.AskAgain ? v.RetryNote : "",
            Why = v.Result == FarmPlanVerdict.Kind.None ? $"나쁜 답 {badTry}번: {v.Error}" : v.Why ?? "",
        };
    }

    /// <summary>
    /// A base_plan read as the runner takes it (JudgeFlow.MapRead): the grid built, its input hash, the objects; the prompt text.
    /// at: the look the input's range was read with (꼭 1: its S4 Rev and source go into the record); null: cannot be judged.
    /// </summary>
    public static JudgeMap MapOf(BasePlanInput input, BasePlanLook at, BasePlanAsk ask = null, int prevObjects = -1)
    {
        var j = new JudgeMap { PrevObjects = prevObjects };
        if (input?.Area == null) { j.CanJudge = false; j.Why = "지도 없음"; return j; }
        if (at == null) { j.CanJudge = false; j.Why = "읽은 때의 기지 범위 모름"; return j; }
        var g = AIBasePlanMap.Build(input);
        j.Payload = new BasePlanJudgeMap { Input = input, Grid = g, Ask = ask ?? new BasePlanAsk(), AreaRev = at.AreaRev, AreaSource = AreaOf(at) };
        j.Hash = AIBasePlanMap.InputHash(g); j.Objects = input.Area.objects.Count;
        j.Text = AIBasePlanMap.Prompt(g);   // 3판: the judge's text always (no code-made first layout, 2.3)
        return j;
    }
    // B10: fit — the ground fit read with the facts (null: none); a read with no seed is not judged (F1 needs one)
    public static JudgeMap MapOf(FarmPlanInput input, FarmFit fit = null)
    {
        if (input == null) return new JudgeMap { CanJudge = false, Why = "사실 없음" };
        if (input.Seeds.Count == 0) return new JudgeMap { CanJudge = false, Why = "씨앗 없음" };
        string h = AIFarmPlanRules.InputHash(input, fit);
        return new JudgeMap { Payload = new FarmPlanJudgeMap { Input = input, Hash = h, Fit = fit }, Hash = h, Objects = 0, Text = AIFarmPlanRules.Prompt(input, fit) };
    }
    /// <summary>The prompt of a send: the map's text with the runner's retry note (AIBaseAreaFlow.Body appends it).</summary>
    public static string Body(JudgeSend s, string world, string mapText) => AIBaseAreaFlow.Body(s, world, mapText, new List<string>());

    // ------------------------------------------------------------------ P1 · P4

    /// <summary>The range's source as the record keeps it: the S4 record's (llm · host · fallback, "" none), or s1 with basearea off.</summary>
    public static string AreaOf(BasePlanLook l) => l == null ? "" : l.AreaOn ? l.AreaSource ?? "" : "s1";

    /// <summary>The range the first design stands on (P1): "" ready; else why not.</summary>
    public static string AreaReady(BasePlanLook l)
    {
        if (l.AreaOn) return l.AreaSource == "llm" || l.AreaSource == "host" || l.AreaSource == "fallback" ? "" : "기지 범위 기록 없음(S4 판단 전)";
        return l.S1Zone ? "" : "기지 지점 구역 없음(S1 지도)";
    }

    /// <summary>P1 (4.1): why this base point is to be designed now; null: not (a design of this point, off, or the range not ready).</summary>
    public static string FirstWhy(BasePlanRecord rec, BasePlanLook l)
    {
        if (l == null || !l.On || AreaReady(l) != "") return null;
        if (rec == null) return "설계 없음";
        if (!rec.AtPoint(l.X, l.Y)) return $"설계의 기지 지점 ({rec.BaseX},{rec.BaseY})이 지금 ({l.X},{l.Y})와 다름";
        return null;
    }

    /// <summary>P4: why the range's change asks for a new design; null: not (also when the Rev is the record's).</summary>
    public static string AreaWhy(BasePlanRecord rec, BasePlanLook l) => AreaWhy(rec, l, out _);
    /// <summary>
    /// P4 as above; outside: the why is design tiles or an AI member's placed station gone out of the range (the brain starts that
    /// redesign on the host gap, not the 20 min auto gap) — false for the stand-in range turning llm · host.
    /// </summary>
    public static string AreaWhy(BasePlanRecord rec, BasePlanLook l, out bool outside)
    {
        outside = false;
        if (rec == null || l == null || !l.On || !l.AreaOn || !rec.AtPoint(l.X, l.Y)) return null;
        if (rec.AreaSource == "fallback" && (l.AreaSource == "llm" || l.AreaSource == "host")) return $"기지 범위가 임시(fallback)에서 {l.AreaSource}로 바뀜";
        if (rec.AreaRev == l.AreaRev || l.InRange == null) return null;
        string why = AreaOutWhy(rec, l);
        outside = why != null;
        return why;
    }
    static string AreaOutWhy(BasePlanRecord rec, BasePlanLook l)
    {
        // 재검수 꼭 1: only the tiles that were inside when the design was read (BasePlanZone.Inside) can 'go out'; a tile of an open
        // dig job (todo · dug) counts as inside (it is being dug into the range). A zone with no inside known: all its rect tiles
        var open = OpenDigTiles(rec);
        bool Out(int x, int y) => !l.InRange(x, y) && !open.Contains((x, y));
        foreach (var z in rec.Zones)
        {
            int n = 0, outN = 0;
            if (z.Inside != null) { foreach (var t in Tiles(z.Inside)) { n++; if (Out(t.x, t.y)) outN++; } }
            else foreach (var r in z.Rects) for (int x = r.x1; x <= r.x2; x++) for (int y = r.y1; y <= r.y2; y++) { n++; if (Out(x, y)) outN++; }
            if (n > 0 && outN > n * ZoneOut) return $"구역 {z.Id}의 {(int)Math.Round(100.0 * outN / n)}%가 기지 범위 밖";
        }
        // a free slot out of the range; a placed one only when what stands there is an AI member's (the ledger's or the slot's
        // placed_by — the redesign's move facts list it to move inside) and its tile was inside its zone at the read (a station left
        // outside by the design before asks nothing again); a person's object out of the range asks for nothing
        foreach (var s in rec.Slots)
        {
            bool placed = s.State == BasePlanSlot.Placed;
            if (placed && !AiStation(rec, s, l.Ledger)) continue;
            var inside = rec.Zone(s.Zone)?.Inside; var was = inside == null ? null : new HashSet<(int x, int y)>(Tiles(inside));
            if (placed && was == null) continue;
            for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++)
                if ((was == null || was.Contains((x, y))) && Out(x, y))
                    return placed ? $"자리 {s.Id}에 AI가 놓은 {(string.IsNullOrEmpty(s.Seen) ? s.Item : s.Seen)}가 기지 범위 밖" : $"자리 {s.Id}({s.Item})가 기지 범위 밖";
        }
        return null;
    }
    static bool AiStation(BasePlanRecord rec, BasePlanSlot s, AIPlacedObjects ledger) =>
        AIBasePlanMove.Owner(string.IsNullOrEmpty(s.Seen) ? s.Item : s.Seen, s.X, s.Y, ledger, rec.Slots, null).owner == BasePlanMove.OwnerAi;

    /// <summary>The tiles of the record's open dig jobs (planned · doing · paused): todo and dug — inside for P4 (재검수 꼭 1).</summary>
    public static HashSet<(int x, int y)> OpenDigTiles(BasePlanRecord rec)
    {
        var s = new HashSet<(int x, int y)>();
        if (rec == null) return s;
        foreach (var d in rec.Digs) if (d.Open) { foreach (var t in Tiles(d.Todo)) s.Add(t); foreach (var t in Tiles(d.Dug)) s.Add(t); }
        return s;
    }
    /// <summary>
    /// review-b8a 꼭 1: the open dig jobs (planned · doing · paused) of a record that is not of the base point now → stopped (moved: no
    /// try) — whatever saw the move (brain.Moved, the look, Apply). Returns the job ids stopped.
    /// </summary>
    public static List<string> StopMovedDigs(BasePlanRecord rec)
    {
        var ids = new List<string>();
        if (rec == null) return ids;
        foreach (var d in rec.Digs) if (d.Open) { d.State = BasePlanDig.Stopped; d.StopWhy = BasePlanDig.Moved; ids.Add(d.Id); }
        return ids;
    }
    static IEnumerable<(int x, int y)> Tiles(List<(int y, int x0, int x1)> runs)
    {
        foreach (var r in runs) for (int x = Math.Min(r.x0, r.x1); x <= Math.Max(r.x0, r.x1); x++) yield return (x, r.y);
    }

    /// <summary>
    /// 재검수 꼭 1, an older record (a zone with no inside): its inside taken from the range now (the look's S4 inside ∪ the open dig
    /// jobs' tiles ∪ every dug tile) — a change made while the game was off is not seen for it, once. Returns the zone ids taken.
    /// </summary>
    public static List<string> TakeInside(BasePlanRecord rec, BasePlanLook l)
    {
        var ids = new List<string>();
        if (rec == null || l?.InRange == null) return ids;
        var open = OpenDigTiles(rec);
        foreach (var d in rec.Digs) foreach (var t in Tiles(d.Dug)) open.Add(t);
        foreach (var z in rec.Zones)
        {
            if (z.Inside != null) continue;
            var tiles = new List<(int x, int y)>();
            foreach (var r in z.Rects) for (int x = r.x1; x <= r.x2; x++) for (int y = r.y1; y <= r.y2; y++) if (l.InRange(x, y) || open.Contains((x, y))) tiles.Add((x, y));
            z.Inside = AIBasePlanRules.ToRuns(tiles);
            ids.Add(z.Id);
        }
        return ids;
    }

    // ------------------------------------------------------------------ apply

    /// <summary>
    /// An accepted base_plan answer → the base's record (the previous one of this base point keeps its farm plan, signals and
    /// grounds; every record keeps the dig jobs and grounds: S4 FillExempt reads the dug tiles of all of them). A dig job (planned)
    /// when the answer has dig tiles: its todo, keep_user_walls (the tiles of the items that said user_walls false). digId: its id or "".
    /// read: the map the answer was made on — its S4 Rev and source are the record's area_rev · area_source (꼭 1).
    /// </summary>
    /// <summary>review-b9-fix 확인 A · C: an S-slot key the B9 hook only recorded (NoteSlot) — no try, no judgement, no dig waited for, not stuck.</summary>
    public static bool RecordedOnly(BasePlanSignal s) => s != null && s.Recorded && s.Key.StartsWith("slot:", StringComparison.Ordinal) && !s.Stuck && s.Tries == 0 && s.Wait == "" && !s.Judged;

    // Returns Stands=false signals for slot:* entries not in skipKeys, not waiting on an open dig job,
    // and now satisfied by a usable non-digging free slot in r.Slots.
    public static List<SignalNow> ResolvedSlotSignals(BasePlanRecord r, ICollection<string> skipKeys = null, SlotMatchOptions match = null)
    {
        var list = new List<SignalNow>();
        if (r == null || r.Signals.Count == 0) return list;
        HashSet<(int x, int y)> openDig = null;
        foreach (var s in r.Signals)
        {
            if (s == null || !s.Key.StartsWith("slot:", StringComparison.Ordinal)) continue;
            if (skipKeys != null && skipKeys.Contains(s.Key)) continue;
            var slot = AIBasePlanRules.SlotSignal(s.Key);
            string sigUse = slot.ok && AIBasePlanSlots.IsDedicatedUse(slot.item) ? slot.item : null;
            var opts = match ?? (slot.ok && AIBasePlanSlots.RuntimeMatchProvider != null
                ? AIBasePlanSlots.RuntimeMatchProvider(null, r.Slots, slot.item, slot.w, slot.h, sigUse, true)
                : AIBasePlanSlots.OptionsForRecord(r, s.Key, forSignalCheck: true));
            if (!string.IsNullOrEmpty(s.Wait))
            {
                var wd = r.Dig(s.Wait);
                if (wd != null && wd.Open && DigMatchesSignal(r, wd, s.Key, opts)) continue;
            }
            if (openDig == null) openDig = OpenDigTiles(r);
            if (PlanDefers.Stands(r.Slots, s.Key, openDig, opts) == false)
                list.Add(new SignalNow { Key = s.Key, Stands = false, Worker = true });
        }
        return list;
    }

    internal static bool DigMatchesSignal(BasePlanRecord rec, BasePlanDig dig, string key, SlotMatchOptions match = null)
    {
        var slot = AIBasePlanRules.SlotSignal(key);
        if (!slot.ok) return true;
        var tiles = new HashSet<(int x, int y)>(AIBaseWiden.Tiles(dig.Todo));
        tiles.UnionWith(AIBaseWiden.Tiles(dig.Dug));
        bool digHasSlots = false;
        if (rec?.Slots != null)
            foreach (var s in rec.Slots)
                if (s != null && s.State == BasePlanSlot.Free && s.ForMove == "" && AIBasePlanSlots.Digging(s, tiles))
                { digHasSlots = true; break; }
        if (digHasSlots) return DigSuppliesSlot(rec, dig, slot, match, tiles);
        if (AIBasePlanSlots.IsPowerSlotUse(slot.item) && rec != null && rec.Slots.Count > 0) return false;
        return dig.For == slot.kind || dig.For == "";
    }

    internal static bool DigSuppliesSlot(BasePlanRecord rec, BasePlanDig dig, (bool ok, string item, int w, int h, string kind) slot, SlotMatchOptions match = null, HashSet<(int x, int y)> digTiles = null)
    {
        var tiles = digTiles ?? new HashSet<(int x, int y)>(AIBaseWiden.Tiles(dig.Todo));
        if (digTiles == null) tiles.UnionWith(AIBaseWiden.Tiles(dig.Dug));
        string use = AIBasePlanSlots.IsDedicatedUse(slot.item) ? slot.item : null;
        var opts = match ?? (AIBasePlanSlots.RuntimeMatchProvider != null
            ? AIBasePlanSlots.RuntimeMatchProvider(null, rec?.Slots, slot.item, slot.w, slot.h, use, true)
            : AIBasePlanSlots.OptionsForRecord(rec, forSignalCheck: true));
        foreach (var s in rec.Slots)
            if (s.State == BasePlanSlot.Free && s.ForMove == "" &&
                s.W >= slot.w && s.H >= slot.h && AIBasePlanSlots.KindOf(s.Item) == slot.kind
                && AIBasePlanSlots.CanUseSlot(s, slot.item, slot.w, slot.h, use, opts, out _, out _)
                && AIBasePlanSlots.Digging(s, tiles)) return true;
        return false;
    }

    static bool SlotsOverlap(BasePlanSlot a, BasePlanSlot b)
    {
        if (a == null || b == null) return false;
        int aw = Math.Max(1, a.W), ah = Math.Max(1, a.H);
        int bw = Math.Max(1, b.W), bh = Math.Max(1, b.H);
        return a.X < b.X + bw && b.X < a.X + aw && a.Y < b.Y + bh && b.Y < a.Y + ah;
    }

    public static BasePlanRecord Apply(BasePlanRecord prev, JudgeJob job, BasePlanVerdict v, BasePlanJudgeMap read, long unix, string inputFile, out string digId)
    {
        var r = ApplyDesign(prev, job, v, read, unix, inputFile);
        ApplyFinish(prev, prev, r, v, read, unix, out digId);
        return r;
    }

    /// <summary>
    /// 3판 2.2-4: the design part of an accepted answer — the record with its zones (each zone's inside: its tiles the check kept), slots
    /// and rows; the record before's dig jobs, grounds, farm plan, signals and walls_seen carried as Apply always did. partial (turn 1
    /// with turn 2 to come): the record before's moves and questions stay as they are (ApplyFinish decides them at the judgement's end).
    /// keepPlaced (turn 2 taken): a turn-1 slot placed meanwhile that the new slots do not cover stays as a seen slot (2.2-8).
    /// </summary>
    public static BasePlanRecord ApplyDesign(BasePlanRecord prev, JudgeJob job, BasePlanVerdict v, BasePlanJudgeMap read, long unix, string inputFile, bool partial = false, bool keepPlaced = false)
    {
        bool same = prev != null && prev.AtPoint(job.X, job.Y);
        var r = new BasePlanRecord
        {
            BaseId = job.BaseId, BaseX = job.X, BaseY = job.Y, Source = "llm", By = MemberOf(job), Unix = unix, PromptRev = job.Kind.PromptRev, InputFile = inputFile ?? "", MapHash = job.MapHash ?? "",
            AreaRev = read?.AreaRev ?? 0, AreaSource = read?.AreaSource ?? "",
            Gen = prev == null ? 1 : same ? prev.Gen : prev.Gen + 1, JudgeId = job.Id,
        };
        // a main base design made with no member in the world (its input's Members 0): one redesign for a later member's item; a turn 2
        // of the same judgement keeps the mark of its turn 1
        r.Members0 = read?.Input != null ? read.Input.ForMainBase && read.Input.Members == 0 && read.Input.MembersComing > 0 : partial && prev != null && prev.Members0;
        if (prev != null) { r.Extra = prev.Extra; r.BaseExtra = prev.BaseExtra; r.InputExtra = prev.InputExtra; }
        r.Zones.AddRange(v.Zones);
        // 재검수 꼭 1 · 3판 2.3: each zone's inside — the tiles the check kept of it (cut to the read's range ∪ the dig tiles ∪ the dug ones);
        // a zone the check gave no tiles of (none so far): its rect tiles inside the read
        if (read?.Grid != null)
        {
            var dig = new HashSet<(int x, int y)>();
            foreach (var d in v.Digs) foreach (var t in d.tiles) dig.Add(t);
            foreach (var z in r.Zones)
            {
                if (v.ZoneTiles.TryGetValue(z.Id, out var usable)) { z.Inside = AIBasePlanRules.ToRuns(usable); continue; }
                var tiles = new List<(int x, int y)>();
                foreach (var q in z.Rects) for (int x = q.x1; x <= q.x2; x++) for (int y = q.y1; y <= q.y2; y++) if (read.Grid.InRange(x, y) || dig.Contains((x, y)) || read.Input.Dug.Contains((x, y))) tiles.Add((x, y));
                z.Inside = AIBasePlanRules.ToRuns(tiles);
            }
        }
        foreach (var s in v.Slots) { if (s.Unix == 0) s.Unix = unix; r.Slots.Add(s); }
        r.Rows.AddRange(v.Rows);
        // Preserve out-of-window (64x64+) zones, rows, and slots across redesigns at the same base point
        if (same && !v.Keep)
        {
            var renamedZones = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var oz in v.OutOfWindowZones)
            {
                var existing = r.Zone(oz.Id);
                if (existing == null || existing.Kind != oz.Kind)
                {
                    string zoneId = oz.Id;
                    if (existing != null)
                    {
                        zoneId = oz.Id + "_" + oz.Kind;
                        int suffix = 2;
                        while (r.Zone(zoneId) != null) zoneId = oz.Id + "_" + oz.Kind + (suffix++).ToString(CultureInfo.InvariantCulture);
                        renamedZones[oz.Id] = zoneId;
                    }
                    var cz = new BasePlanZone { Id = zoneId, Kind = oz.Kind, Note = oz.Note, Extra = oz.Extra };
                    cz.Rects.AddRange(oz.Rects);
                    if (oz.Inside != null) cz.Inside = new List<(int y, int x0, int x1)>(oz.Inside);
                    r.Zones.Add(cz);
                }
                else
                {
                    if (existing.Inside != null || oz.Inside != null)
                    {
                        var merged = new HashSet<(int x, int y)>();
                        if (existing.Inside != null) merged.UnionWith(Tiles(existing.Inside));
                        else foreach (var rect in existing.Rects) for (int x = rect.x1; x <= rect.x2; x++) for (int y = rect.y1; y <= rect.y2; y++) merged.Add((x, y));
                        if (oz.Inside != null) merged.UnionWith(Tiles(oz.Inside));
                        else foreach (var rect in oz.Rects) for (int x = rect.x1; x <= rect.x2; x++) for (int y = rect.y1; y <= rect.y2; y++) merged.Add((x, y));
                        existing.Inside = AIBasePlanRules.ToRuns(merged);
                    }
                    foreach (var rect in oz.Rects) if (!existing.Rects.Contains(rect)) existing.Rects.Add(rect);
                }
            }
            foreach (var orow in v.OutOfWindowRows)
            {
                string rZone = renamedZones.TryGetValue(orow.Zone, out var mappedZone) ? mappedZone : orow.Zone;
                if (!r.Rows.Exists(x => x.Zone == rZone && x.Kind == orow.Kind && x.X0 == orow.X0 && x.Y0 == orow.Y0 && x.X1 == orow.X1 && x.Y1 == orow.Y1 && x.Front == orow.Front))
                    r.Rows.Add(new BasePlanRow { Zone = rZone, Kind = orow.Kind, X0 = orow.X0, Y0 = orow.Y0, X1 = orow.X1, Y1 = orow.Y1, Front = orow.Front, Extra = orow.Extra });
            }
            int nextSlotNum = r.Slots.Count;
            foreach (var s in r.Slots)
                if (s != null && s.Id != null && s.Id.StartsWith("s", StringComparison.Ordinal) && int.TryParse(s.Id.Substring(1), out int sn) && sn > nextSlotNum)
                    nextSlotNum = sn;
            foreach (var os in v.OutOfWindowSlots)
            {
                if (r.Slots.Exists(x => SlotsOverlap(x, os))) continue;
                string sZone = renamedZones.TryGetValue(os.Zone, out var mappedZone) ? mappedZone : os.Zone;
                r.Slots.Add(new BasePlanSlot
                {
                    Id = "s" + (++nextSlotNum).ToString(CultureInfo.InvariantCulture),
                    Zone = sZone, Item = os.Item, By = os.By, State = os.State, Seen = os.Seen, PlacedBy = os.PlacedBy,
                    X = os.X, Y = os.Y, W = os.W, H = os.H, Unix = os.Unix, Use = os.Use, Pair = os.Pair,
                    Origin = os.Origin, ForMove = "", Moved = os.Moved, Extra = os.Extra,
                });
            }
        }
        if (keepPlaced && same)
        {
            int n = r.Slots.Count;
            foreach (var s in prev.Slots)
            {
                if (s.State != BasePlanSlot.Placed || s.By == "seen" || r.Slots.Exists(o => o.Covers(s.X, s.Y))) continue;
                string item = s.Seen != "" ? s.Seen : s.Item;
                r.Slots.Add(new BasePlanSlot { Id = "s" + (++n).ToString(CultureInfo.InvariantCulture), Zone = s.Zone, Item = item, X = s.X, Y = s.Y, W = s.W, H = s.H, By = "seen", State = BasePlanSlot.Placed, Seen = item, PlacedBy = s.PlacedBy, Unix = s.Unix, Use = s.Use, Origin = s.Origin, Moved = s.Moved });
            }
        }
        if (prev != null)
        {
            r.Digs.AddRange(prev.Digs); r.Grounds.AddRange(prev.Grounds);
            // review-b8a 꼭 1: another base point's jobs come over for their dug tiles (S4 FillExempt) but never open — stopped (moved)
            if (!same) StopMovedDigs(r);
            // review-b9-fix 확인 C (HEAD): a new design drops the S-slot keys only recorded (no try, judgement, wait or stuck) — its slots
            // are asked again; a key with a try or a judgement goes on
            // review-b11 확인 5 (HEAD): the farm zones moved — the patches dropped (the zone for every crop) until the fit is made again
            if (same && prev.Farm != null && prev.Farm.Patches.Count > 0 && FarmPlanView.ZonesDiffer(prev, r)) { prev.Farm.Patches.Clear(); prev.Farm.Refit = true; }
            if (same)
            {
                r.Farm = prev.Farm;
                r.FarmDeep = prev.FarmDeep;
                r.FarmExpandBlock = prev.FarmExpandBlock;
                foreach (var s in prev.Signals) if (!AIBasePlanFlow.RecordedOnly(s)) r.Signals.Add(s);
                r.HasWallsSeen = prev.HasWallsSeen; r.WallsSeenUnix = prev.WallsSeenUnix; r.WallsSeenHash = prev.WallsSeenHash; r.WallsSeenExtra = prev.WallsSeenExtra;
                r.DoorWait.AddRange(prev.DoorWait);
                foreach (var ds in prev.DoorStore)
                    if (ds != null && ds.N > 0)
                        r.DoorStore.Add(new WidenDoorStore { Member = ds.Member, Item = ds.Item, Dig = ds.Dig, N = ds.N, Unix = ds.Unix, Extra = ds.Extra });
            }
            if (partial || v.Keep && same) { r.Moves.AddRange(prev.Moves); r.Asks.AddRange(prev.Asks); r.AskedObjects.AddRange(prev.AskedObjects); r.MovesLeft = prev.MovesLeft; r.P7 = prev.P7; }
        }
        foreach (var w in v.Warnings) if (r.Warnings.Count < 20 && !r.Warnings.Contains(w)) r.Warnings.Add(w);
        return r;
    }

    /// <summary>
    /// 3판 2.2-7: the end of a judgement, once, on the design last taken — the moves going on and the new ones with their questions
    /// (movesPrev: the record the moves come from), the unstarted dig jobs fitted to the new design (designPrev: the design before the
    /// judgement), and the answer's dig job (digId: its id or ""). keep: the moves as they were.
    /// </summary>
    public static void ApplyFinish(BasePlanRecord movesPrev, BasePlanRecord designPrev, BasePlanRecord r, BasePlanVerdict v, BasePlanJudgeMap read, long unix, out string digId)
    {
        digId = "";
        r.DoorStore.RemoveAll(ds => ds == null || ds.N <= 0);
        bool same = movesPrev != null && movesPrev.AtPoint(r.BaseX, r.BaseY);
        bool kept = v.Keep && same;
        if (!kept && !ReferenceEquals(movesPrev, r)) AIBasePlanMove.ApplyMoves(movesPrev, r, v, unix, v.MovesLeft, same);   // ②단계 N6 (4.7): the moves going on, the new ones by owner, the questions (review-C 꼭3: another point — the struck or carried put back)
        if (designPrev != null && designPrev.AtPoint(r.BaseX, r.BaseY)) ReconcileUnstartedDigs(designPrev, r, v);
        if (v.DigTiles > 0)
        {
            var pending = new HashSet<(int x, int y)>();
            foreach (var d in r.Digs)
                if (d.Open)
                {
                    pending.UnionWith(Tiles(d.Todo));
                    // A seal can put a wall back on a dug tile. A newer design may need that wall removed.
                    if (d.Phase == AIBaseWiden.PhDig) pending.UnionWith(Tiles(d.Dug));
                }
            var all = new List<(int x, int y)>(); string forZone = "";
            foreach (var d in v.Digs)
                foreach (var tile in d.tiles)
                    if (pending.Add(tile)) { all.Add(tile); if (forZone == "") forZone = d.forZone; }
            if (all.Count == 0) return;
            var job2 = AIBaseWiden.NewJob(r, forZone, unix);
            AIBaseWiden.SetTodo(job2, all);
            if (v.KeepUserWalls.Count > 0) job2.KeepUserWalls.AddRange(AIBasePlanRules.ToRuns(v.KeepUserWalls));
            // 기지 넓히기 1차 X1 (plan-6 3.1 새 필드): area · base0 · rim0 · exits0 · parts0 kept with the job (the map it was judged on; the base = the
            // read's range ∪ the dug tiles, as the dig rules take it). Nothing acts on them before X6 (SealFlow)
            if (read?.Input?.Area != null) AIBaseWiden.Snapshot(job2, read.Input.Area, AIBaseDigRules.Context(read.Input, null).Base);
            r.Digs.Add(job2);
            digId = job2.Id;
        }
    }

    static void ReconcileUnstartedDigs(BasePlanRecord previous, BasePlanRecord next, BasePlanVerdict verdict)
    {
        if (!next.Digs.Exists(Unstarted)) return;
        var keep = new HashSet<(int x, int y)>();
        foreach (var dig in verdict.Digs) keep.UnionWith(dig.tiles);
        foreach (var zone in next.Zones)
        {
            if (verdict.ZoneTiles.TryGetValue(zone.Id, out var tiles)) keep.UnionWith(tiles);
            else if (zone.Inside != null) keep.UnionWith(Tiles(zone.Inside));
        }

        foreach (var dig in next.Digs)
        {
            if (!Unstarted(dig)) continue;
            var todo = new List<(int x, int y)>();
            bool changed = false;
            foreach (var tile in Tiles(dig.Todo))
            {
                // The excavation may include access tiles outside the old design. Keep them unless the old design itself changed there.
                if (keep.Contains(tile) || InDesign(next, tile) || !InDesign(previous, tile)) todo.Add(tile);
                else changed = true;
            }
            if (!changed) continue;
            AIBaseWiden.SetTodo(dig, todo);
            if (dig.KeepUserWalls.Count > 0)
            {
                var preserve = new HashSet<(int x, int y)>(Tiles(dig.KeepUserWalls));
                dig.KeepUserWalls.Clear();
                dig.KeepUserWalls.AddRange(AIBasePlanRules.ToRuns(todo.FindAll(preserve.Contains)));
            }
            if (todo.Count == 0) { dig.State = BasePlanDig.Stopped; dig.StopWhy = BasePlanDig.Redesigned; }
        }

        bool Unstarted(BasePlanDig d) => (d.State == BasePlanDig.Planned || d.State == BasePlanDig.Paused) &&
            d.Phase == AIBaseWiden.PhDig && d.Dug.Count == 0 && d.LastDugUnix == 0 && d.Skip.Count == 0 &&
            d.PutBack.Count == 0 && d.Opened.Count == 0;

        bool InDesign(BasePlanRecord rec, (int x, int y) tile)
        {
            foreach (var s in rec.Slots) if (s.Covers(tile.x, tile.y)) return true;
            foreach (var zone in rec.Zones)
            {
                if (zone.Inside != null)
                {
                    foreach (var row in zone.Inside)
                        if (row.y == tile.y && tile.x >= row.x0 && tile.x <= row.x1) return true;
                    continue;
                }
                foreach (var rect in zone.Rects)
                    if (tile.x >= rect.x1 && tile.x <= rect.x2 && tile.y >= rect.y1 && tile.y <= rect.y2) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// An accepted farm_plan answer → the record's farm plan (crops, keep_seeds, total, beds, fix tiles). Each crop's tiles and its cut
    /// are AIFarmBeds' (the answer's beds checked, the blocks simulated; fit null or not known: as answered); seen: the seed kinds of the
    /// facts (F2). The total is the tiles after the cut. Returns the warnings.
    /// </summary>
    /// <summary>TPC R1 (결함 후보 2): the member who judged a job (the test command's member, else the one asked now) — the record's by.</summary>
    public static string MemberOf(JudgeJob j) => j?.Kind == null || j.Members == null || j.Members.Count == 0 ? "" : j.Members[Math.Min(Math.Max(0, j.Member), j.Members.Count - 1)];

    public static List<string> ApplyFarm(BasePlanRecord rec, FarmPlanVerdict v, string inputHash, long unix, FarmFit fit = null, IEnumerable<string> seen = null, string by = null)
        => ApplyFarm(rec, v, null, inputHash, unix, fit, seen, by);

    // beds: the beds to cut (Valid's); null — the answer's beds made valid on this fit
    static List<string> ApplyFarm(BasePlanRecord rec, FarmPlanVerdict v, List<FarmBed> beds, string inputHash, long unix, FarmFit fit, IEnumerable<string> seen, string by)
    {
        var f = new BasePlanFarm { Unix = unix, By = string.IsNullOrEmpty(by) ? "" : by, PromptRev = AIFarmPlanRules.PromptRev, InputHash = inputHash ?? "", Why = v.Why ?? "", LastF10Hash = rec?.Farm?.LastF10Hash ?? "" };
        var warnings = new List<string>();
        if (v.Warnings != null) foreach (var vw in v.Warnings) if (!string.IsNullOrEmpty(vw)) warnings.Add(vw);
        if (beds == null) beds = AIFarmBeds.Valid(v.Beds, v, fit, warnings);
        var res = AIFarmBeds.Check(v, beds, fit, AIFarmBeds.StockOf(fit));
        warnings.AddRange(res.Warnings);
        foreach (var c in res.Crops)
        {
            var crop = new BasePlanCrop { Seed = c.Seed, Tiles = c.Tiles, Why = c.Why, Short = c.Short, Blocks = c.Short > 0 ? c.Blocks : -1, Need = c.Short > 0 && c.Blocks >= 0 ? c.Need : "" };
            crop.Ground.AddRange(c.Ground);
            f.Crops.Add(crop);
            f.Total += Math.Max(0, c.Tiles);
            if (c.Warning != "") warnings.Add(c.Warning);
            // the tiles the fit gave the crop are its patch (a fit not known: no patch — the zone for every crop)
            if (c.Taken.Count > 0) { var patch = new BasePlanPatch { Seed = c.Seed }; patch.Runs.AddRange(AIFarmPlanFacts.Runs(c.Taken)); f.Patches.Add(patch); }
        }
        f.Beds.AddRange(beds);
        f.Fixes.AddRange(res.Fixes);
        f.KeepSeeds.AddRange(v.KeepSeeds);
        if (v.Expand != null)
        {
            var ex = new BasePlanFarmExpand { NeedTiles = v.Expand.NeedTiles, Why = v.Expand.Why ?? "", Asked = v.Expand.Asked };
            ex.PreferGrounds.AddRange(v.Expand.PreferGrounds);
            f.Expand = ex;
        }
        if (fit != null && fit.ZoneKnown && fit.Zone.Count > 0)
        {
            f.ZoneCoordHash = AIFarmBeds.ComputeZoneCoordHash(fit, out int tileCount);
            f.ZoneTileCount = tileCount;
        }
        foreach (var w in warnings)
            if (!string.IsNullOrEmpty(w) && f.LastWarnings.Count < 20 && !f.LastWarnings.Contains(w))
                f.LastWarnings.Add(w);
        if (seen != null) foreach (var s in seen) if (!string.IsNullOrEmpty(s) && !f.Seen.Contains(s)) f.Seen.Add(s);
        rec.Farm = f;
        return warnings;
    }

    /// <summary>
    /// review-b11 확인 5 (HEAD): the ground fit made again for the farm plan after the zones moved — the crops as answered (their tiles
    /// with the cut put back) and the saved beds cut again on the new fit, the patches, the fix tiles and the cut remade; the judgement's
    /// words, keep_seeds, seen and time stay. A fit not known: the patches stay dropped (the zone for every crop). Returns the warnings.
    /// </summary>
    public static List<string> RefitFarm(BasePlanFarm f, FarmFit fit)
    {
        var warnings = new List<string>();
        if (f == null) return warnings;
        f.Refit = false;
        if (fit == null || !fit.Known || !fit.ZoneKnown) return warnings;
        var v = new FarmPlanVerdict { Result = FarmPlanVerdict.Kind.Accept, Why = f.Why };
        foreach (var c in f.Crops) v.Crops.Add((c.Seed, Math.Max(0, c.Tiles) + Math.Max(0, c.Short), c.Why));
        v.KeepSeeds.AddRange(f.KeepSeeds);
        var tmp = new BasePlanRecord();
        warnings = ApplyFarm(tmp, v, new List<FarmBed>(f.Beds), f.InputHash, f.Unix, fit, f.Seen, f.By);
        f.Crops.Clear(); f.Crops.AddRange(tmp.Farm.Crops);
        f.Patches.Clear(); f.Patches.AddRange(tmp.Farm.Patches);
        f.Fixes.Clear(); f.Fixes.AddRange(tmp.Farm.Fixes);
        f.Total = tmp.Farm.Total;
        return warnings;
    }

    // ------------------------------------------------------------------ the signals' tries, stuck and the words (4.3)

    /// <summary>
    /// 4.3 stuck released: host (the host's P5), gear (a better pickaxe / shovel), area (S4 Rev) — every key; farm_plan (the farm
    /// plan changed), ground (ground blocks came) — the farm key. Tries go back to 0. Returns the keys released.
    /// </summary>
    // 재검수 HEAD 결정 5: dig_on (digging on again, baseplan-dig.off gone) — only the keys stuck because digging was off
    public static bool HasFarmZone(BasePlanRecord rec) => rec != null && rec.Zones.Exists(z => z.Kind == "farm" && (z.Inside == null ? z.Rects.Count > 0 : z.Inside.Count > 0));

    /// <summary>Whether the first field is ready for a crop plan. Null while its excavation is open or its soil is unreadable.</summary>
    public static bool? FirstFarmReady(BasePlanRecord rec, Func<bool?> openSoil)
    {
        if (!HasFarmZone(rec)) return false;
        var first = rec.Signal(SignalNow.FirstFarmKey);
        if (first?.Wait != null && first.Wait != "" && rec.Dig(first.Wait)?.Open == true) return null;
        if (first == null && rec.Farm?.Total > 0) return true;
        bool? soil = openSoil?.Invoke();
        if (soil == true) return true;
        foreach (var dig in rec.Digs)
            if (dig.Open)
                foreach (var t in Tiles(dig.Todo))
                    if (rec.Zones.Exists(z => z.Kind == "farm" && z.ContainsUsable(t.x, t.y))) return null;
        return openSoil == null ? true : soil;
    }

    /// <summary>True when a base record already has a farm plan (even if Total is 0 after refit), its first field is not ready, or a farm plan judgement is pending.</summary>
    public static bool HasFarmPlanOrPending(BasePlanRecord rec, bool pending)
        => rec != null && (rec.Farm != null || FirstFarmReady(rec, null) != true || pending);

    /// <summary>Returns true when any open dig job targets a farm zone or is awaited by a farm signal.</summary>
    public static bool HasOpenFarmDig(BasePlanRecord rec)
    {
        if (rec == null) return false;
        string farmWait = rec.Signal(SignalNow.FarmKey)?.Wait ?? "";
        string firstWait = rec.Signal(SignalNow.FirstFarmKey)?.Wait ?? "";
        foreach (var d in rec.Digs)
        {
            if (d == null || !d.Open) continue;
            if (!string.IsNullOrEmpty(d.Id) && (d.Id == farmWait || d.Id == firstWait)) return true;
            if (!string.IsNullOrEmpty(d.For) && rec.Zone(d.For)?.Kind == "farm") return true;
            foreach (var t in Tiles(d.Todo))
                if (rec.Zones.Exists(z => z.Kind == "farm" && z.ContainsUsable(t.x, t.y))) return true;
        }
        return false;
    }

    /// <summary>Computes the current farm expansion status ("none" | "digging" | "waiting" | "stuck") and reason.</summary>
    public static void ExpandStatusOf(BasePlanRecord rec, BasePlanBrain brain, string baseId, out string status, out string why)
    {
        status = "none";
        why = "";
        if (rec == null) return;
        if (rec.FarmExpandBlock != null && rec.FarmExpandBlock.Blocked)
        {
            status = "stuck";
            why = rec.FarmExpandBlock.Why == BasePlanSignal.DigOff ? DigOffWhyKo : (rec.FarmExpandBlock.Why ?? "");
            return;
        }
        var sig = rec.Signal(SignalNow.FarmKey);
        if (sig != null && sig.Stuck)
        {
            status = "stuck";
            why = sig.StuckWhy == BasePlanSignal.DigOff ? DigOffWhyKo : (sig.StuckWhy ?? "");
            return;
        }
        if (HasOpenFarmDig(rec))
        {
            status = "digging";
            why = rec.Farm?.Expand?.Why ?? "";
            return;
        }
        string bid = baseId ?? rec.BaseId ?? "base";
        bool basePending = brain != null && brain.Pending(BasePlan, bid)
            && (brain.SignalOf(bid) == SignalNow.FarmKey || brain.SignalOf(bid) == SignalNow.FirstFarmKey);
        if (basePending || (rec.Farm?.Expand != null && !rec.Farm.Expand.Asked))
        {
            status = "waiting";
            why = rec.Farm?.Expand?.Why ?? "";
        }
    }

    /// <summary>Releases FarmExpandBlock only on allowed causes (never on ByFarmPlan).</summary>
    public static bool ReleaseFarmExpandBlock(BasePlanRecord rec, string why, int bestDamage = 0)
    {
        var eb = rec?.FarmExpandBlock;
        if (eb == null || !eb.Blocked) return false;
        if (why == ByFarmPlan) return false;
        if (why == ByDigOn)
        {
            if (!eb.DigOff) return false;
            rec.FarmExpandBlock = null;
            return true;
        }
        if (eb.DigOff && why != ByHostAgain) return false;
        if (why == ByGear)
        {
            if (bestDamage <= 0 || eb.Pick <= 0 || bestDamage <= eb.Pick) return false;
            rec.FarmExpandBlock = null;
            return true;
        }
        if (why == ByHostAgain || why == ByArea || why == ByGround)
        {
            rec.FarmExpandBlock = null;
            return true;
        }
        return false;
    }

    public const string ByHostAgain = "host", ByGear = "gear", ByArea = "area", ByFarmPlan = "farm_plan", ByGround = "ground", ByDigOn = "dig_on";
    // only (review-b8b 확인 2): a key released only when it holds too (ByGear: the pickaxe now is better than the key's Pick)
    public static List<string> Unstick(BasePlanRecord rec, string why, Func<BasePlanSignal, bool> only = null)
    {
        var l = new List<string>();
        if (rec == null) return l;
        bool all = why == ByHostAgain || why == ByGear || why == ByArea;
        foreach (var s in rec.Signals)
        {
            if (!s.Stuck) continue;
            if (only != null && !only(s)) continue;
            if (why == ByDigOn ? s.StuckWhy != BasePlanSignal.DigOff : !all && s.Key != SignalNow.FarmKey) continue;
            // review-b8a G3: a key stuck because digging is off is released by digging on again (or the host) only — the S4 Rev, a
            // gear change, the farm plan or ground blocks would call P3 again while it still cannot dig (a call for nothing)
            if (s.StuckWhy == BasePlanSignal.DigOff && why != ByDigOn && why != ByHostAgain) continue;
            s.Stuck = false; s.Tries = 0; s.Judged = false; s.Wait = ""; s.StuckWhy = ""; s.Pick = 0;
            // 재검수 꼭 4: the stuck notice is said again only after the host or a gear change (or digging back on: its cause gone)
            if (why == ByHostAgain || why == ByGear || why == ByDigOn) s.Said = false;
            l.Add(s.Key);
        }
        return l;
    }

    /// <summary>What the key is in words: 밭 / "시설 2x2 자리" (the item of a slot key).</summary>
    public static string What(string key)
    {
        if (key == SignalNow.FarmKey) return "밭";
        if (key == SignalNow.FirstFarmKey) return "첫 밭";
        var s = AIBasePlanRules.SlotSignal(key);
        if (!s.ok) return key;
        string label = s.item == "chest" ? "상자"
            : s.item == "power_src" ? "발전기"
            : s.item == "power_use" ? "전기 시설"
            : s.item == "make" ? "제작 시설"
            : s.item == "smelt" ? "제련 시설"
            : s.item == "cook" ? "요리 시설"
            : "시설";
        return label + " " + s.w.ToString(CultureInfo.InvariantCulture) + "x" + s.h.ToString(CultureInfo.InvariantCulture) + " 자리";
    }

    /// <summary>What a widening notice says it cannot take in words: no LLM takes words now, and what the host can do without one.</summary>
    public const string NoUpperWiden = "대신 기지 둘레 벽을 직접 열어 준 뒤 `/ai base 설계 다시`를 쓰면 다시 설계해 볼 수 있어(이 명령은 LLM 없이도 돼)";
    // a widening notice's tail: upper (the speaking member's upper LLM usable) — the notice's own words asking where to widen; else
    // no LLM takes words now and the walls and the command left to the host
    static string WidenTail(bool upper, string asked) => upper ? asked : AIBaseAreaRecheck.TailNoUpper + " " + NoUpperWiden;

    /// <summary>The host notice of a key stuck after its tries (4.3); upper false: the words said when no upper LLM takes words.</summary>
    public static string StuckText(string key, bool upper = true) =>
        key == SignalNow.FirstFarmKey
            ? "[기지 설계] 첫 밭을 만들 자리를 찾지 못했어. 일굴 수 있는 땅을 열어 준 뒤 `/ai base 밭 다시`로 다시 해 볼 수 있어"
            : key == SignalNow.FarmKey
            ? "[기지 설계] 밭을 더 넓힐 수 없어: 두 번 넓혀 봐도 밭 자리가 계획보다 모자라. 캐낼 수 있는 벽이 없거나 곡괭이·바닥 블록이 모자랄 수 있어. " + WidenTail(upper, "넓힐 쪽을 알려 주거나 `/ai base 설계 다시`로 다시 해 볼 수 있어")
            : $"[기지 설계] {What(key)}를 더 낼 수 없어: 두 번 넓혀 봐도 자리가 생기지 않아. 그때까지 그 크기 물건은 놓지 않을게. " + WidenTail(upper, "넓힐 쪽을 알려 주거나 `/ai base 설계 다시`로 다시 해 볼 수 있어");

    // the skip reasons of the check in a few words (사용자 결정 4: with user_walls on by default a person's wall is no reason any more)
    static string Reason(string why)
    {
        if (why.StartsWith("한 겹 남김", StringComparison.Ordinal)) return "바깥과 맞닿은 한 겹";
        if (why.StartsWith("도구 부족", StringComparison.Ordinal)) return "캐는 도구가 모자람";
        if (why == "레일 옆") return "레일 옆";
        if (why == "물·용암·구덩이 옆") return "물·용암 옆";
        if (why == "구조물 벽(S)") return "구조물 벽";
        if (why == "울타리(f)") return "울타리";
        if (why == "부술 수 없는 벽" || why == "폭발 벽" || why == "보호 칸(immune)") return "부술 수 없는 벽";
        if (why == "재료를 모르는 벽") return "재료를 모르는 벽";
        if (why.StartsWith("캐기 사실 없음", StringComparison.Ordinal)) return "캐기에 필요한 사실을 아직 못 읽음";
        if (why.StartsWith("기지 지점", StringComparison.Ordinal)) return "기지에서 너무 멂";
        if (why.StartsWith("한 일감", StringComparison.Ordinal)) return null;   // the cap: other tiles were kept
        if (why == "기지 안 열린 칸에서 이어 닿지 않음") return "기지 안에서 이어 닿지 않음";
        return "사람이 놓았을 수 있는 벽(남기기로 함)";   // 6A.2 evidence 1–6 with user_walls off
    }

    /// <summary>사용자 결정 2026-11-22 "초반에는 확장 없이 설계하게 하자": the main base's own judgement with no design before at its point and no
    /// widening signal — the first design, asked and taken with the open tiles only (BasePlanInput.FirstDesign).</summary>
    public static bool FirstDesign(BasePlanInput input) => input != null && input.ForMainBase && input.Previous == null && string.IsNullOrEmpty(input.Signal);

    /// <summary>
    /// 4.3 '캘 자연 벽 0칸' (HEAD 확정, words of 사용자 결정 4): the answer's digs left no tile after the check and it solves its
    /// signal no other way — stuck at once and this notice, with the check's reasons (most first, at most three). upper false: the
    /// words said when no upper LLM takes words (the first farm and digging off say the same either way).
    /// </summary>
    public static string NoDigText(string key, BasePlanVerdict v, bool upper = true)
    {
        if (key == SignalNow.FirstFarmKey)
            return v?.DigOff == true
                ? "[기지 설계] 첫 밭을 만들 자리를 찾지 못했어. 열린 곳에 일굴 땅이 없고 벽 캐기가 꺼져 있어(baseplan-dig.off). 땅을 열어 주거나 캐기를 켠 뒤 `/ai base 밭 다시`로 다시 해 볼 수 있어"
                : StuckText(key, upper);
        // B8a (HEAD 결정 5): baseplan-dig.off — the judge was told it cannot dig and its digs were not taken; no slot left: stop
        if (v != null && v.DigOff)
            return $"[기지 설계] {(key == SignalNow.FarmKey ? "밭을 넓힐 곳이 없어" : What(key) + "를 더 낼 곳이 없어")}: 벽 캐기가 꺼져 있어(baseplan-dig.off) 지금 열린 곳 안에서는 자리가 안 나와. 그때까지 그 크기 물건은 놓지 않을게. 캐기를 켜면(baseplan-dig.off를 지우면) 다시 넓혀 볼게. 그쪽을 열어 줬다면 `/ai base 설계 다시`로 다시 해 볼 수 있어";
        var count = new Dictionary<string, int>(StringComparer.Ordinal); var order = new List<string>();
        foreach (var s in v?.DigSkips ?? new List<BasePlanSkip>())
        {
            string r = Reason(s.Why ?? "");
            if (r == null) continue;
            if (!count.ContainsKey(r)) { count[r] = 0; order.Add(r); }
            count[r]++;
        }
        order.Sort((p, q) => count[p] != count[q] ? count[q].CompareTo(count[p]) : order.IndexOf(p).CompareTo(order.IndexOf(q)));
        var parts = new List<string>();
        foreach (var r in order) { if (parts.Count >= 3) break; parts.Add($"{r} {count[r].ToString(CultureInfo.InvariantCulture)}칸"); }
        string why = parts.Count > 0 ? string.Join(", ", parts) : "답이 캐낼 곳을 고르지 않음";
        if (v != null && v.UserWallsOff) why += "; 사람 벽은 남기기로 함(user_walls 끔)";
        string head = key == SignalNow.FarmKey ? "밭을 넓힐 곳이 없어" : What(key) + "를 더 낼 곳이 없어";
        return $"[기지 설계] {head}: 기지 둘레에 캐낼 수 있는 벽이 없어({why}). " + WidenTail(upper, "넓힐 쪽을 알려 주거나 그쪽을 열어 줘. `/ai base 설계 다시`로 다시 해 볼 수 있어");
    }

    // member: the shown name of the base_plan job's member now ("멤버" with no job)
    public static string StopWords(string item, bool stuck, string member) => stuck ? $"호스트가 풀기 전엔 {item} 놓기 불가" : $"기지 설계 판단({member}) 기다림 — {item} 놓기 멈춤";
    public static string DownText(string item, string member) => $"[기지 설계] {member} 판단을 기다리는 중이라 {item} 놓기를 멈췄어. 판단이 돌아오면 다시 놓을게";

    // 3판 2.4-6 (사용자 결정 "호출 실패나 한도 초과 등등의 이유는 바로 알 수 있잖아? 바로 알리게 해"): the member's words for a failed
    // base_plan call by the runner's code, the reply's HTTP status, error code and retry_after_s, and the member asked then
    public const string UnreadableText = "기지 설계 답을 읽지 못해 다시 요청할게요.";
    public const string AreaNeverText = "기지 범위가 정해지지 않아 기지 설계를 할 수 없어요. '/ai base 설계 다시'로 다시 시도할 수 있어요.";
    public const string TimeoutText = "기지 설계 응답이 늦어 다시 요청할게요.", BridgeText = "기지 설계 브리지 오류로 다시 요청할게요.";
    public static (string code, string text) FailReason(JudgeDo d)
    {
        if (d?.Code == "nomember") return ("nomember", "이 월드에 켜진 판단 멤버가 없어 기지 설계를 기다리고 있어요.");
        var r = d?.Reply;
        string member = d?.MemberName ?? "멤버";
        if (r == null || r.TimedOut || r.Http == 0) return ("timeout", TimeoutText);
        string e = r.Error ?? "";
        if (r.Http == 503 && e == "spawn") return ("spawn", $"{member} 실행 파일을 찾지 못해 기지 설계를 못 하고 있어요.");
        if (r.Http == 200 && e == "spawn") return ("spawn", $"{member} 호출이 실패해 기지 설계를 못 하고 있어요.");
        if (e == "login") return ("login", $"{member} 로그인이 필요해서 기지 설계를 못 하고 있어요.");
        if (e == "auth") return ("auth", $"{member}가 구독 인증이 아니라 기지 설계를 못 하고 있어요.");
        if (e == "limit") return ("limit", $"{member} 사용 한도에 걸려 기지 설계가 늦어져요{(r.RetryAfterS > 0 ? $"(약 {Math.Max(1, r.RetryAfterS / 60).ToString(CultureInfo.InvariantCulture)}분)" : "")}.");
        if (e == "timeout") return ("timeout", TimeoutText);
        return ("bridge", BridgeText);
    }
}

/// <summary>What a member's farm plan ask came to besides a trigger: no design here, no field yet (no farm zone) or the field
/// waited on (digging, the soil not read), the same seeds on the plan already judged for them, a judgement started.</summary>
public enum FarmAskEnd { NoDesign, NoField, FieldWait, Same, Started }

/// <summary>One per world, beside the world's JudgeFlow (설계 3.6: the only caller of base_plan · farm_plan).</summary>
public sealed class BasePlanBrain
{
    public readonly JudgeFlow Flow;
    public Action<string> Log;
    // review-b9-fix 확인 A (HEAD): the S-slot's P3 is B13 — off (the game leaves it off before B13): an S-slot key the B9 hook recorded
    // starts no judgement, the judge-down retry (DownRetry) included. B13: on when the S-slot count (Signals) is wired
    public bool SlotP3;
    public readonly List<BasePlanNotice> Notices = new List<BasePlanNotice>();   // the host chat lines to say (the game drains it)
    readonly List<(string kind, long at)> _starts = new List<(string kind, long at)>();
    readonly Dictionary<string, (JudgeJob job, string key)> _signalOf = new Dictionary<string, (JudgeJob job, string key)>(StringComparer.Ordinal);
    readonly HashSet<(string id, int x, int y)> _firstFarmHost = new HashSet<(string id, int x, int y)>();   // host requests waiting for another base judgement
    readonly HashSet<string> _downSaid = new HashSet<string>(StringComparer.Ordinal), _capSaid = new HashSet<string>(StringComparer.Ordinal);
    readonly HashSet<string> _moved = new HashSet<string>(StringComparer.Ordinal);   // P2: the next P1 of the base takes the host gap once
    // 꼭 3: base id → when its base_plan call was last seen failed (-1: not known yet); there while the judge is down for it — only an
    // answer that came takes it out (never the runner giving up)
    readonly Dictionary<string, long> _downAt = new Dictionary<string, long>(StringComparer.Ordinal);
    readonly HashSet<string> _downWaitSaid = new HashSet<string>(StringComparer.Ordinal);
    // 3판 2.2: base id → the judgement whose turn 1 was taken in part, its verdict and the record before it (turn 2 on its way)
    readonly Dictionary<string, (JudgeJob job, BasePlanVerdict v, BasePlanRecord prev)> _partial = new Dictionary<string, (JudgeJob, BasePlanVerdict, BasePlanRecord)>(StringComparer.Ordinal);
    // 3판 2.4-6: "base|reason" said (a reason once until an answer comes); base id → when its first design is asked again (-1: at the next look + 1 min)
    readonly HashSet<string> _failSaid = new HashSet<string>(StringComparer.Ordinal);
    readonly Dictionary<string, long> _firstAgain = new Dictionary<string, long>(StringComparer.Ordinal);
    // 꼭 2: base id → the S4 Rev the brain last looked at in this session (S4's Rev counts from 0 at every start)
    readonly Dictionary<string, int> _revSeen = new Dictionary<string, int>(StringComparer.Ordinal);
    // 재검수 꼭 4: base id → the Rev before the first change not released yet (a dig job was open); the release once none is open
    readonly Dictionary<string, int> _revDirty = new Dictionary<string, int>(StringComparer.Ordinal);
    readonly HashSet<string> _revWaitSaid = new HashSet<string>(StringComparer.Ordinal);
    // review-b8a 확인 2: "base|key" — the key's last widen answer was judged with digging off (NoDig); its try → a dig_off stuck
    readonly HashSet<string> _noDigJudged = new HashSet<string>(StringComparer.Ordinal);
    // review-b10 확인 2: base id → a farm_plan that ended with no plan (a stand-in: two bad answers, a failed call, given up) — the seed
    // kinds of its facts and when it was last seen open (-1: not seen yet). F1 · F2 do not call again for those kinds until a new kind,
    // the host (F5) or FarmFailRestMs after it closed; an accepted plan takes it out
    // review-b10-fix 꼭 1: Blocks — the cut crops' ground blocks the failed judgement saw (seed → n; null: taken at the first look after
    // it closed); F6 calls during the rest only when a crop's blocks rise above them
    sealed class FarmFail { public HashSet<string> Seeds; public long At; public Dictionary<string, int> Blocks; public HashSet<(string member, long at)> DeepFailed; }
    readonly Dictionary<string, FarmFail> _farmFail = new Dictionary<string, FarmFail>(StringComparer.Ordinal);
    // review-b10-fix 꼭 1: base id → the cut crops' blocks when FarmLook last started a farm_plan (its failure keeps them)
    readonly Dictionary<string, Dictionary<string, int>> _farmAskBlocks = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
    public const long FarmFailRestMs = 60 * 60 * 1000L;
    // base id → the last member ask of the farm plan (FarmMemberAsk): who asked (the members whose asks joined it too), the seed kinds it was asked with; once its
    // judgement ended, when and the plan it left (its unix; -1 none). The same seeds on that same plan start no judgement again
    sealed class MemberAsk { public readonly List<string> Members = new List<string>(); public HashSet<string> Seeds; public bool Judged; public long JudgedAt, PlanUnix = -1; }
    readonly Dictionary<string, MemberAsk> _memberAsk = new Dictionary<string, MemberAsk>(StringComparer.Ordinal);
    /// <summary>The ends of member-asked farm judgements to tell the member who asked (its id, the structured result; the game drains it).</summary>
    public readonly List<(string Member, BasePlanFarmAskDone Done)> MemberAskDone = new List<(string Member, BasePlanFarmAskDone Done)>();
    // review-b10 좋음 6: "base|seed" → (the crop's recorded blocks, the blocks the last look saw) — the farm key's stuck is released when
    // they rise; review-b10-fix 좋음 3: kept every look (also while not more than recorded), used for the same recorded value only
    readonly Dictionary<string, (int rec, int n)> _blocksLast = new Dictionary<string, (int rec, int n)>(StringComparer.Ordinal);
    readonly Dictionary<string, string> _farmTrigger = new Dictionary<string, string>(StringComparer.Ordinal);
    readonly Dictionary<string, (long runUnix, long maxAt)> _farmDeepPrevCooldown = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
    public const string FarmDeepTrigger = "F9 deep";
    bool _changed;                                    // review-b8a 꼭 1: the look changed the record (open dig jobs of another point stopped)
    public bool Registered { get; }
    /// <summary>review-b8a 꼭 1: the look changed the record since the last call (the game saves it then).</summary>
    public bool TakeChanged() { bool c = _changed; _changed = false; return c; }

    public BasePlanBrain(JudgeFlow flow) { Flow = flow; Registered = AIBasePlanFlow.Register(flow); }
    void Say(string s) => Log?.Invoke("BASEPLAN " + s);
    void Notice(string key, string text, string noUpper = "") { if (!Notices.Exists(n => n.Key == key && n.Text == text)) Notices.Add(new BasePlanNotice { Key = key, Text = text, NoUpper = noUpper != text ? noUpper ?? "" : "" }); Say("notice " + key + ": " + text); }

    /// <summary>Judgements of this kind started in the last hour (4.4 cap; the test command not counted).</summary>
    public int StartsInHour(string kind, long now) { _starts.RemoveAll(s => now - s.at >= JudgeFlow.HourMs || s.at > now); int n = 0; foreach (var s in _starts) if (s.kind == kind) n++; return n; }

    JudgeJob Job(JudgeKind k, string baseId) { foreach (var j in Flow.Jobs) if (j.Kind == k && j.BaseId == baseId) return j; return null; }
    /// <summary>A judgement of this kind for the base queued, waiting, being read or sent, or resting (4.1 first-design wait: kind base_plan).</summary>
    public bool Pending(JudgeKind k, string baseId) => Job(k, baseId) != null;
    public bool IsPartial(string baseId) => _partial.ContainsKey(baseId ?? "base");
    public string FarmTriggerOf(string baseId) => _farmTrigger.TryGetValue(baseId ?? "base", out var t) ? t : "";
    /// <summary>The key of the widen judgement pending for the base ("" none) — the game sets BasePlanInput.Signal from it at the read.</summary>
    public string SignalOf(string baseId) => _signalOf.TryGetValue(baseId ?? "base", out var s) && s.job == Job(AIBasePlanFlow.BasePlan, baseId ?? "base") ? s.key : "";

    void SetSignal(string baseId, string key) => _signalOf[baseId ?? "base"] = (Job(AIBasePlanFlow.BasePlan, baseId ?? "base"), key);

    // 꼭 3: what the base_plan job of the base says of its last call — failed (Fails > 0: down, and when) or answered (an answer was
    // read: Fails 0 after Asked — up). No job (given up, ended): nothing changes. now -1: the time is not known here.
    void Watch(string baseId, long now)
    {
        var j = Job(AIBasePlanFlow.BasePlan, baseId);
        if (j == null) return;
        if (j.Fails > 0)
        {
            if (!_downAt.ContainsKey(baseId)) Say($"judge down for {baseId}: base_plan #{j.Id} call failed ({j.Fails})");
            if (now >= 0 || !_downAt.ContainsKey(baseId)) _downAt[baseId] = now;
        }
        else if (j.Asked > 0) Up(baseId, $"base_plan #{j.Id} answered");
    }
    void Up(string baseId, string why)
    {
        if (!_downAt.Remove(baseId)) return;
        _downSaid.RemoveWhere(k => k.StartsWith(baseId + "|", StringComparison.Ordinal));
        _downWaitSaid.Remove(baseId);
        Say($"judge back for {baseId} ({why})");
    }

    // host: manual host command — bypasses judge-down cooldown and hourly cap
    JudgeTrig? Start(JudgeKind k, string baseId, int x, int y, JudgeWhy why, long now, string what, string member = null, bool host = false, bool reread = false)
    {
        bool bypassCap = host || why == JudgeWhy.Test;
        if (why != JudgeWhy.Test)
        {
            // quiet while the runner's auto gap holds (the look comes every second: no log line a look)
            if (JudgeFlow.Auto(why) && Flow.NextAllowed(k, baseId, why, now) > now && Job(k, baseId) == null) return JudgeTrig.Limited;
            // 꼭 3: the judge down and the runner gave up — the base's own calls try again DownRetryMs after the last failure (one line)
            if (!host && k == AIBasePlanFlow.BasePlan && Job(k, baseId) == null && _downAt.TryGetValue(baseId, out long at))
            {
                if (at < 0) _downAt[baseId] = at = now;
                if (now - at < AIBasePlanFlow.DownRetryMs)
                {
                    if (_downWaitSaid.Add(baseId)) Say($"{what}: judge down — base_plan {baseId} tried again in {(at + AIBasePlanFlow.DownRetryMs - now) / 60_000} min");
                    return JudgeTrig.Limited;
                }
            }
            if (!bypassCap)
            {
                int used = k == AIBasePlanFlow.BasePlan ? Flow.SendsInHour(k.Name, now) : StartsInHour(k.Name, now);
                if (used >= AIBasePlanFlow.HourJudges)
                {
                    if (_capSaid.Add(k.Name)) Say($"{what}: {k.Name} {AIBasePlanFlow.HourJudges} {(k == AIBasePlanFlow.BasePlan ? "sends" : "judgements")} this hour — not now");
                    return JudgeTrig.Limited;
                }
                _capSaid.Remove(k.Name);
            }
        }
        bool had = Job(k, baseId) != null;
        var tr = Flow.Trigger(k, baseId, x, y, why, now, 0, member, bypassCap: bypassCap, reread: reread);
        if (k == AIBasePlanFlow.FarmPlan && (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted || tr == JudgeTrig.Merged))
        {
            string trigKey = baseId ?? "base";
            _farmTrigger[trigKey] = what ?? "";
            if (!string.Equals(what ?? "", FarmDeepTrigger, StringComparison.Ordinal))
                _farmDeepPrevCooldown.Remove(trigKey);
        }
        if (!had && (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted) && why != JudgeWhy.Test) _starts.Add((k.Name, now));
        if (!had && tr != JudgeTrig.Limited && tr != JudgeTrig.Refused) _downWaitSaid.Remove(baseId);
        Say($"{what}: {k.Name} {baseId} ({x},{y}) {why} → {tr}");
        return tr;
    }

    /// <summary>Each look (B8: once a second at most): P1 and P4 of the base, and the S4 Rev's stuck release. null: nothing started.</summary>
    public JudgeTrig? Look(BasePlanRecord rec, BasePlanLook l, long now)
    {
        if (l == null || !l.On) return null;
        Watch(l.BaseId, now);
        // review-b8a 꼭 1: a record of another base point keeps no open dig job — a move brain.Moved did not see (baseplan.off, the
        // file not read yet, the brain made after it): its open jobs stopped (moved) here, the record to be saved (TakeChanged)
        if (rec != null && !Here(rec, l))
        {
            var st = AIBasePlanFlow.StopMovedDigs(rec);
            if (st.Count > 0) { _changed = true; Say($"dig {string.Join(", ", st)} stopped (the record's point ({rec.BaseX},{rec.BaseY}) is not the base point ({l.X},{l.Y}))"); }
        }
        // 꼭 2: a Rev change the brain saw in this session — the first look of a session only takes the Rev (the saved area_rev is of
        // another session's count: comparing it would release every stuck key at each start)
        bool revMoved = false; int seen = 0;
        if (l.AreaOn) { revMoved = _revSeen.TryGetValue(l.BaseId, out seen) && seen != l.AreaRev; _revSeen[l.BaseId] = l.AreaRev; }
        bool here = rec != null && l.AreaOn && rec.AtPoint(l.X, l.Y);
        // 재검수 꼭 4 (G3 kept: a widened range may make room for another key): the Rev changes are gathered while a dig job of the
        // base is open (S4 pins each dug tile with Rev + 1) and release the stuck keys once, when none is open
        if (here && revMoved && !_revDirty.ContainsKey(l.BaseId)) _revDirty[l.BaseId] = seen;
        if (here && _revDirty.TryGetValue(l.BaseId, out int from))
        {
            if (rec.Digs.Exists(d => d.Open)) { if (_revWaitSaid.Add(l.BaseId)) Say($"S4 Rev {from}→{l.AreaRev} while a dig job is open — the stuck release waits for the dig jobs"); }
            else
            {
                _revDirty.Remove(l.BaseId); _revWaitSaid.Remove(l.BaseId);
                var freed = AIBasePlanFlow.Unstick(rec, AIBasePlanFlow.ByArea);
                if (freed.Count > 0) Say($"stuck released (S4 Rev {from}→{l.AreaRev}): {string.Join(", ", freed)}");
                if (AIBasePlanFlow.ReleaseFarmExpandBlock(rec, AIBasePlanFlow.ByArea)) { _changed = true; Say($"farm expand block released (S4 Rev {from}→{l.AreaRev})"); }
            }
        }
        // 재검수 HEAD 결정 5: digging on again (baseplan-dig.off gone) — the keys stuck because it was off are released
        if (Here(rec, l) && l.DigOn == true)
        {
            var freed = AIBasePlanFlow.Unstick(rec, AIBasePlanFlow.ByDigOn);
            if (freed.Count > 0) Say("stuck released (digging on): " + string.Join(", ", freed));
            if (AIBasePlanFlow.ReleaseFarmExpandBlock(rec, AIBasePlanFlow.ByDigOn)) { _changed = true; Say("farm expand block released (digging on)"); }
        }
        // 재검수 꼭 2: P4 and the record taking the Rev only with S4's record of this point and its inside there — before that (S4
        // still loading its file after a start) the record's area_rev is kept, so a range changed while the game was off is still seen
        bool ready = here && AIBasePlanFlow.AreaReady(l) == "" && l.InRange != null;
        if (ready)
        {
            var taken = AIBasePlanFlow.TakeInside(rec, l);
            if (taken.Count > 0) Say($"zones {string.Join(", ", taken)}: inside tiles taken from the range now (a record written before 재검수 꼭 1)");
            if (rec.AreaRev != l.AreaRev)
            {
                // P4 on the record's own area_rev (the read's: 꼭 1) — across a restart the shapes are compared, a range unchanged only takes the Rev
                string p4 = AIBasePlanFlow.AreaWhy(rec, l, out bool p4Out);
                if (p4 == null) rec.AreaRev = l.AreaRev;
                else if (Pending(AIBasePlanFlow.BasePlan, l.BaseId)) return null;
                else return StartP4(l, now, p4, p4Out);
            }
            else if (rec.AreaSource == "fallback")
            {
                string p4 = AIBasePlanFlow.AreaWhy(rec, l);
                if (p4 != null && !Pending(AIBasePlanFlow.BasePlan, l.BaseId)) return Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.Changed, now, "P4 " + p4);
            }
        }
        AreaNotice(l);
        string p1 = AIBasePlanFlow.FirstWhy(rec, l);
        // 3판 2.1: two unreadable turn-1 answers of a first design — asked again 1 min after (not the 20 min auto gap)
        if (p1 != null && !Pending(AIBasePlanFlow.BasePlan, l.BaseId) && _firstAgain.TryGetValue(l.BaseId, out long again))
        {
            if (again < 0) _firstAgain[l.BaseId] = again = now + AIBasePlanFlow.FirstRetryMs;
            if (now < again) return null;
            _firstAgain.Remove(l.BaseId);
            Flow.ClearGap(AIBasePlanFlow.BasePlan, l.BaseId);
        }
        if (p1 == null)
        {
            // ②단계 N6 P7 (3.1 확인4): this design's moves all ended and objects not fitting it were left out — once more, once
            if (Here(rec, l) && AIBasePlanMove.P7Due(rec) && !Pending(AIBasePlanFlow.BasePlan, l.BaseId))
            {
                var t7 = Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.Changed, now, $"P7 moves ended, {rec.MovesLeft} object(s) not fitting left");
                if (t7 == JudgeTrig.Queued || t7 == JudgeTrig.Later || t7 == JudgeTrig.Restarted) { rec.P7 = true; _changed = true; }
                return t7;
            }
            return DownRetry(rec, l, now);
        }
        if (Pending(AIBasePlanFlow.BasePlan, l.BaseId)) return null;
        // P2 (the base just moved): once the host gap, not the 20 min auto gap of the old point's judgement; after that P1's auto gap
        bool moved = _moved.Contains(l.BaseId);
        var tr = Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, moved ? JudgeWhy.HostAgain : JudgeWhy.First, now, (moved ? "P2 " : "P1 ") + p1);
        if (tr != JudgeTrig.Limited) _moved.Remove(l.BaseId);
        return tr;
    }

    /// <summary>
    /// P4. outside (design tiles or an AI member's station gone out of the range): not held by the 20 min auto gap of the base's last
    /// base_plan start, only by the host gap (60 s) after it — quiet while it holds, as the auto gap; the hourly cap holds it as any.
    /// </summary>
    JudgeTrig? StartP4(BasePlanLook l, long now, string why, bool outside)
    {
        if (outside)
        {
            long next = Flow.NextAllowed(AIBasePlanFlow.BasePlan, l.BaseId, JudgeWhy.Changed, now);
            if (next > now && now >= next - AIBasePlanFlow.AutoGapMs + AIBasePlanFlow.HostGapMs) Flow.ClearGap(AIBasePlanFlow.BasePlan, l.BaseId);
        }
        return Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.Changed, now, "P4 " + why);
    }

    /// <summary>
    /// 재검수 꼭 3 (HEAD): the judge down, DownRetryMs (3판 2.1: 1 min) after the last failure, no judgement of the base open, a key in Stopped —
    /// the brain itself starts P3 of that key (its item is out of can_do.place, so no S-slot count would come to try again). Not a
    /// stuck key (stuck: no auto call). No 20 min auto gap (as S-slot); in the 4 an hour. An answer that comes → up, the next placing
    /// asks SlotFor again.
    /// </summary>
    JudgeTrig? DownRetry(BasePlanRecord rec, BasePlanLook l, long now)
    {
        if (!Here(rec, l) || AIBasePlanFlow.AreaReady(l) != "" || !_downAt.TryGetValue(l.BaseId, out long at)) return null;
        if (at < 0) { _downAt[l.BaseId] = now; return null; }
        if (now - at < AIBasePlanFlow.DownRetryMs || Job(AIBasePlanFlow.BasePlan, l.BaseId) != null) return null;
        string key = null;
        // review-b9-fix 확인 A (HEAD): before B13 (SlotP3 off) an S-slot key is recorded only — no P3 for it, not even this retry
        foreach (var k in Stopped(rec, l)) { var s = rec.Signal(k); if (s != null && !s.Stuck && (SlotP3 || !k.StartsWith("slot:", StringComparison.Ordinal))) { key = k; break; } }
        if (key == null) return null;
        var tr = Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, now, $"P3 {key} (judge down {(now - at) / 60_000} min after the last failure: tried again)");
        if (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted) { SetSignal(l.BaseId, key); var rs = rec.Signal(key); if (rs != null) rs.Recorded = false; }   // review-b9-fix2 좋음 6: P3 has it now
        return tr;
    }

    /// <summary>
    /// P2 (ChangeWorldBase): base_plan · farm_plan's generation up for the base (only theirs — S4's own Moved trigger bumps base_area),
    /// the open dig jobs stopped (moved: no try), the pending signal forgotten. P1 of the new point follows at the next look.
    /// </summary>
    public int Moved(BasePlanRecord rec, string baseId, long unix)
    {
        baseId = baseId ?? "base";
        int ended = Flow.Bump(AIBasePlanFlow.BasePlan.Name, baseId, "base moved") + Flow.Bump(AIBasePlanFlow.FarmPlan.Name, baseId, "base moved");
        _signalOf.Remove(baseId); _moved.Add(baseId); _partial.Remove(baseId); _firstAgain.Remove(baseId);
        _firstFarmHost.RemoveWhere(p => p.id == baseId);
        _farmFail.Remove(baseId); _farmAskBlocks.Remove(baseId);   // review-b10 확인 2: the new point's farm plan is not held by the old one's failure
        _farmTrigger.Remove(baseId); _farmDeepPrevCooldown.Remove(baseId);
        if (rec != null)
            foreach (var d in rec.Digs) if (d.Open) { d.State = BasePlanDig.Stopped; d.StopWhy = BasePlanDig.Moved; Say($"dig {d.Id} stopped (base moved)"); }
        if (rec != null) foreach (var id in AIBasePlanMove.BaseMoved(rec, unix)) Say($"move {id} ended or put back (base moved)");   // ②단계 N6 (P2)
        return ended;
    }

    // review-b8b 확인 2 (HEAD): the best mining item the members in the world have now (Gear's last value; 0: not known yet) — what a
    // key that goes stuck keeps as its Pick
    int _pickNow;

    /// <summary>
    /// B8b · review-b8b 확인 2 (HEAD): the best mining item the members in the world have now (20 + the item's own MiningIncrease — what
    /// they carry, not what is in the hand: a sword ↔ pickaxe swap does not move it; no food or ring buff; a member who left counts no
    /// more). A stuck key of this point's record is released (ByGear) only when this is higher than its Pick (the value when it went
    /// stuck — kept in the record, so a new session does not release it for nothing nor miss a pickaxe made in between); a stuck key
    /// with no Pick (an older record) takes this one. A dig_off key stays (review-b8a G3). The record to be saved when one changed.
    /// Returns the keys released.
    /// </summary>
    public List<string> Gear(BasePlanRecord rec, BasePlanLook l, int bestDamage)
    {
        var freed = new List<string>();
        if (l == null || !l.On || bestDamage <= 0) return freed;
        _pickNow = bestDamage;
        if (!Here(rec, l)) return freed;
        var was = new List<string>();
        foreach (var s in rec.Signals)
        {
            if (!s.Stuck || s.StuckWhy == BasePlanSignal.DigOff) continue;
            if (s.Pick <= 0) { s.Pick = bestDamage; _changed = true; continue; }   // not known when it went stuck: this is its value
            if (bestDamage > s.Pick) was.Add(s.Key + " " + s.Pick.ToString(CultureInfo.InvariantCulture));
        }
        if (rec.FarmExpandBlock != null && rec.FarmExpandBlock.Blocked && !rec.FarmExpandBlock.DigOff)
        {
            if (rec.FarmExpandBlock.Pick <= 0) { rec.FarmExpandBlock.Pick = bestDamage; _changed = true; }
            else if (bestDamage > rec.FarmExpandBlock.Pick && AIBasePlanFlow.ReleaseFarmExpandBlock(rec, AIBasePlanFlow.ByGear, bestDamage))
            {
                _changed = true;
                Say($"farm expand block released (a better pickaxe: mining damage now {bestDamage})");
            }
        }
        if (was.Count == 0) return freed;
        freed = AIBasePlanFlow.Unstick(rec, AIBasePlanFlow.ByGear, k => k.Pick > 0 && bestDamage > k.Pick);
        if (freed.Count > 0) { _changed = true; Say($"stuck released (a better pickaxe: mining damage now {bestDamage}; was {string.Join(", ", was)})"); }
        return freed;
    }

    /// <summary>P5: '/ai base 설계 다시' (test: the test command, no gap, its member) — releases every stuck key first.</summary>
    public JudgeTrig? Host(BasePlanRecord rec, BasePlanLook l, long now, bool test = false, string member = null)
    {
        if (l == null) return null;
        var freed = AIBasePlanFlow.Unstick(rec, AIBasePlanFlow.ByHostAgain);
        if (freed.Count > 0) Say("stuck released (host): " + string.Join(", ", freed));
        if (AIBasePlanFlow.ReleaseFarmExpandBlock(rec, AIBasePlanFlow.ByHostAgain)) { _changed = true; Say("farm expand block released (host)"); }
        return Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, test ? JudgeWhy.Test : JudgeWhy.HostAgain, now, test ? "P5 test" : "P5 host", member, host: true);
    }

    public JudgeTrig? PlanPrefBase(BasePlanLook l, long now, bool reread)
    {
        if (l == null || !l.On) return null;
        return Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, now, "plan_pref base", host: false, reread: reread);
    }

    public JudgeTrig? PlanPrefFarm(BasePlanLook l, long now, bool reread)
    {
        if (l == null || !l.On) return null;
        return Start(AIBasePlanFlow.FarmPlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, now, "plan_pref farm", host: false, reread: reread);
    }

    /// <summary>A farm_plan trigger (F1 · F2 · F5 · F6): auto First / Changed, host HostAgain.</summary>
    public JudgeTrig? Farm(BasePlanLook l, JudgeWhy why, long now, string what, bool host = false)
    {
        if (l == null || !l.On) return null;
        var tr = Start(AIBasePlanFlow.FarmPlan, l.BaseId, l.X, l.Y, why, now, what, host: host);
        if (why == JudgeWhy.HostAgain && (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted) && _farmFail.Remove(l.BaseId ?? "base"))
            Say("farm plan: the host asks again — the failed judgement's seeds are open again");
        return tr;
    }

    /// <summary>F8: a member's answer asks for the farm plan made again ("farm_plan": "again", AIPlanner.ApplyFarmPlanAsk) — the base's
    /// farm_plan judged for the seeds now. It starts as the first farm request does (HostAgain: the host gap, the 4 an hour kept), and
    /// through Start, not Farm: the failed judgement's held seeds stay held. seeds: the seed kinds now (keep_seeds left out). When the
    /// last member ask's judgement ended on this same plan and these seeds were all in that ask, nothing starts (Same). null: no
    /// design here; first: the base's field state when it has no field yet (false: no farm zone, null: digging or the soil not read —
    /// the first farm request is the program's).</summary>
    public JudgeTrig? FarmMemberAsk(BasePlanRecord rec, BasePlanLook l, long now, long unix, string member, IEnumerable<string> seeds, out FarmAskEnd end, Func<bool?> openSoil = null)
    {
        end = FarmAskEnd.NoDesign;
        if (l == null || !l.On || !Here(rec, l)) return null;
        var first = AIBasePlanFlow.FirstFarmReady(rec, openSoil);
        if (first != true) { end = first == false ? FarmAskEnd.NoField : FarmAskEnd.FieldWait; return null; }
        string id = l.BaseId ?? "base";
        var kinds = new HashSet<string>(seeds ?? new string[0], StringComparer.Ordinal);
        if (MemberAskedAgo(id, rec.Farm?.Unix ?? -1, kinds, unix) >= 0) { end = FarmAskEnd.Same; return null; }
        end = FarmAskEnd.Started;
        var tr = Start(AIBasePlanFlow.FarmPlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, now, $"F8 member {member ?? "-"} asks the farm plan again");
        if (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted || tr == JudgeTrig.Merged)
        {
            // an ask joining one not judged yet adds its member and seeds; else a new ask
            if (!_memberAsk.TryGetValue(id, out var a) || a.Judged) _memberAsk[id] = a = new MemberAsk { Seeds = kinds };
            else a.Seeds.UnionWith(kinds);
            if (!a.Members.Contains(member ?? "")) a.Members.Add(member ?? "");
        }
        return tr;
    }

    /// <summary>Minutes since the last member ask's judgement of this base ended on the plan planUnix (-1 none) with every one of
    /// these seed kinds in that ask; -1 when not so (no ask, not ended, another plan since, a kind it did not have).</summary>
    public long MemberAskedAgo(string baseId, long planUnix, IEnumerable<string> seeds, long unix)
    {
        if (!_memberAsk.TryGetValue(baseId ?? "base", out var a) || !a.Judged || a.PlanUnix != planUnix) return -1;
        foreach (var s in seeds ?? new string[0]) if (!a.Seeds.Contains(s)) return -1;
        return Math.Max(0, (unix - a.JudgedAt) / 60);
    }

    // a farm_plan judgement ended (an accepted plan, or a final stand-in: no plan): the member ask waiting on it is judged — the plan
    // it left, and the words for the member who asked
    void MemberAskEnded(string baseId, long unix, BasePlanFarm before, BasePlanFarm after, bool accepted)
    {
        if (!_memberAsk.TryGetValue(baseId, out var a) || a.Judged) return;
        a.Judged = true; a.JudgedAt = unix; a.PlanUnix = after?.Unix ?? -1;
        var done = BasePlanFarmAskDone.Judged(accepted, before, after);
        foreach (var m in a.Members) MemberAskDone.Add((m, done));
    }

    public JudgeTrig? FirstFarmHost(BasePlanRecord rec, BasePlanLook l, long now, long unix) => RequestFirstFarm(rec, l, now, unix, true);

    JudgeTrig? RequestFirstFarm(BasePlanRecord rec, BasePlanLook l, long now, long unix, bool host)
    {
        if (l == null || !l.On || !Here(rec, l) || AIBasePlanFlow.AreaReady(l) != "") return null;
        var point = (l.BaseId, l.X, l.Y);
        var key = SignalNow.FirstFarmKey;
        if (Pending(AIBasePlanFlow.BasePlan, l.BaseId))
        {
            if (host)
            {
                if (SignalOf(l.BaseId) != key) _firstFarmHost.Add(point);
                else if (Job(AIBasePlanFlow.BasePlan, l.BaseId)?.State != JudgeState.Sent)
                    Flow.Trigger(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, now, bypassCap: true);
            }
            return host ? JudgeTrig.Merged : (JudgeTrig?)null;
        }
        var s = rec.Signal(key);
        if (s != null && !AdvanceSignal(rec, l, s)) return host ? JudgeTrig.Merged : (JudgeTrig?)null;
        if (!host && s?.Stuck == true) return null;

        // A starter plan has just been made. Use the same short gap as slot requests, with the base-plan hourly cap.
        var tr = Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, now, "first farm", host: host);
        if (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted)
        {
            if (s == null) rec.Signals.Add(new BasePlanSignal { Key = key, Unix = unix });
            else if (host) AIBasePlanFlow.Unstick(rec, AIBasePlanFlow.ByHostAgain, n => n == s);
            _changed = true;
            SetSignal(l.BaseId, key);
            _firstFarmHost.Remove(point);
        }
        return tr;
    }

    /// <summary>
    /// The first field is a base_plan triggered by seeds or a farming goal. With a field the farm_plan triggers run on the current
    /// base record, none while a farm_plan of the base is open. F1 no farm plan and a seed kind; F2 a seed
    /// kind the plan does not know (crops, keep_seeds, the kinds its judge saw); F6 a crop cut for blocks and more blocks of its
    /// ground now — the farm key's stuck released (4.3 '바닥 블록이 생김'). F1 is First, F2 · F6 Changed (the runner's 15 min auto
    /// gap). F5 is the host's (Farm, HostAgain), F8 a member's answer (FarmMemberAsk, HostAgain). null: nothing started.
    /// </summary>
    public JudgeTrig? FarmLook(BasePlanRecord rec, BasePlanLook l, FarmSeen seen, long now) => FarmLook(rec, l, () => seen, now);

    /// <summary>review-b10 좋음 7: seenNow (the members' bags and chests read) is called only after the cheap checks pass.</summary>
    public JudgeTrig? FarmLook(BasePlanRecord rec, BasePlanLook l, Func<FarmSeen> seenNow, long now, Func<bool?> openSoil = null, long unix = 0)
    {
        if (l == null || !l.On || seenNow == null || !Here(rec, l)) return null;
        var point = (l.BaseId, l.X, l.Y);
        var ready = AIBasePlanFlow.FirstFarmReady(rec, openSoil);
        var first = rec.Signal(SignalNow.FirstFarmKey);
        if (ready != true)
        {
            if (ready == null || AIBasePlanFlow.AreaReady(l) != "" || Pending(AIBasePlanFlow.BasePlan, l.BaseId)) return null;
            if (_firstFarmHost.Contains(point)) return RequestFirstFarm(rec, l, now, unix, true);
            if (first?.Stuck == true) return null;
            var needs = seenNow();
            return needs != null && (needs.WantsField || needs.Seeds.Count > 0) ? RequestFirstFarm(rec, l, now, unix, false) : null;
        }
        if (first != null) { rec.Signals.Remove(first); _changed = true; }
        _firstFarmHost.Remove(point);
        string baseId = l.BaseId ?? "base";
        bool failed = _farmFail.TryGetValue(baseId, out var fail);
        if (Pending(AIBasePlanFlow.FarmPlan, l.BaseId))
        {
            if (failed) fail.At = now;   // 확인 2: the rest counts from when it closes (a failed call is tried again meanwhile)
            return null;
        }
        if (failed && fail.At >= 0 && now - fail.At >= FarmFailRestMs) { _farmFail.Remove(baseId); failed = false; fail = null; Say("farm plan: the failed judgement's rest is over"); }
        else if (failed && fail.At < 0) fail.At = now;
        var seen = seenNow();
        if (seen == null) return null;
        var cut = CutBlocks(rec.Farm, seen);
        if (failed && fail.Blocks == null) fail.Blocks = cut;   // review-b10-fix 꼭 1: not known when it was asked (the host's) — the blocks now
        // 확인 2: after a judgement with no plan, only a seed kind it did not see calls F1 · F2 (until the rest is over or the host asks)
        List<string> NotFailed(List<string> l0) { if (!failed) return l0; var r = new List<string>(); foreach (var s in l0) if (!fail.Seeds.Contains(s)) r.Add(s); return r; }
        JudgeTrig? Ask(JudgeWhy why, string what)
        {
            var t = Farm(l, why, now, what);
            if (t == JudgeTrig.Queued || t == JudgeTrig.Later || t == JudgeTrig.Restarted) _farmAskBlocks[baseId] = cut;
            return t;
        }
        if (rec.Farm == null)
        {
            var seeds = NotFailed(seen.Seeds);
            return seeds.Count > 0 ? Ask(JudgeWhy.First, failed ? $"F1 seeds {seeds.Count} new kind(s) since the failed judgement: {string.Join(", ", seeds)}" : $"F1 seeds {seen.Seeds.Count} kind(s)") : null;
        }
        var fresh = NotFailed(AIFarmPlanFacts.NewSeeds(rec.Farm, seen.Seeds));
        if (fresh.Count > 0) return Ask(JudgeWhy.Changed, "F2 new seed " + string.Join(", ", fresh));
        if (!seen.GroundOn) return null;   // 꼭 1: blocks change nothing with the ground fix off
        // 좋음 6 · review-b10-fix 좋음 3: the farm key's stuck released only when the blocks rose since the last look (not every look while
        // they are more); the last look is kept every look, of the same recorded value only
        bool rose = false;
        foreach (var c in rec.Farm.Crops)
        {
            if (c.Short <= 0 || c.Blocks < 0) continue;
            int n = seen.BlocksFor(c.Seed);
            string k = baseId + "|" + c.Seed;
            int was = _blocksLast.TryGetValue(k, out var b) && b.rec == c.Blocks ? b.n : c.Blocks;
            if (n > was && n >= AIFarmPlanFacts.BlocksWanted(c)) rose = true;   // the blocks to spare rose since the last look and reach the crop's want
            _blocksLast[k] = (c.Blocks, n);
        }
        var more = AIFarmPlanFacts.MoreBlocks(rec.Farm, seen.BlocksFor);
        if (more.Count == 0) return null;
        if (rose)
        {
            var freed = AIBasePlanFlow.Unstick(rec, AIBasePlanFlow.ByGround);
            if (freed.Count > 0) { _changed = true; Say("stuck released (ground blocks): " + string.Join(", ", freed)); }
            if (AIBasePlanFlow.ReleaseFarmExpandBlock(rec, AIBasePlanFlow.ByGround)) { _changed = true; Say("farm expand block released (ground blocks)"); }
        }
        if (failed)
        {
            // review-b10-fix 꼭 1: during the rest F6 calls only when a cut crop's blocks rose above the ones the failed judgement saw
            var up = new List<string>();
            foreach (var kv in cut)
                if (fail.Blocks.TryGetValue(kv.Key, out int f0) && kv.Value > f0) up.Add($"{kv.Key} {f0}→{kv.Value}");
            if (up.Count == 0) return null;
            return Ask(JudgeWhy.Changed, "F6 ground blocks since the failed judgement " + string.Join(", ", up));
        }
        return Ask(JudgeWhy.Changed, "F6 ground blocks " + string.Join(", ", more));
    }

    /// <summary>F9: accepts a member's deep farm_request, updates the member watermark, merges pending reasons, and starts farm_plan when allowed.</summary>
    public JudgeTrig? FarmDeepAccept(BasePlanRecord rec, BasePlanLook l, string member, long at, string why, long nowMs, long unix, out bool recordChanged, Func<bool?> openSoil = null)
    {
        recordChanged = false;
        if (l == null || !l.On || string.IsNullOrEmpty(member) || at <= 0) return null;
        string trimmedWhy = (why ?? "").Trim();
        if (trimmedWhy.Length == 0) return null;
        if (trimmedWhy.Length > 300) trimmedWhy = trimmedWhy.Substring(0, 300);
        if (!Here(rec, l) || !AIBasePlanFlow.HasFarmZone(rec)) return null;
        var fd = rec.FarmDeep ?? (rec.FarmDeep = new BasePlanFarmDeep());
        if (fd.Applied.TryGetValue(member, out long prevAt) && at <= prevAt) return null;
        fd.Applied[member] = at;
        fd.Pending.RemoveAll(p => string.Equals(p.Member, member, StringComparison.Ordinal));
        fd.Pending.Add(new BasePlanFarmDeepReq { Member = member, At = at, Why = trimmedWhy });
        PruneExpiredFarmDeep(fd, unix);
        recordChanged = true;
        _changed = true;
        var tr = FarmDeepLook(rec, l, nowMs, unix, openSoil);
        return tr;
    }

    static bool HasNonHubPending(BasePlanRecord rec)
    {
        if (rec?.FarmDeep == null) return false;
        for (int i = 0; i < rec.FarmDeep.Pending.Count; i++)
        {
            var p = rec.FarmDeep.Pending[i];
            if (p != null && !string.IsNullOrEmpty(p.Member) && !string.Equals(p.Member, AIBasePlanFlow.HubFarmMember, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static bool HasHubConsumed(FarmPlanJudgeMap fm)
    {
        if (fm?.DeepConsumed == null) return false;
        for (int i = 0; i < fm.DeepConsumed.Count; i++)
        {
            if (string.Equals(fm.DeepConsumed[i].Member, AIBasePlanFlow.HubFarmMember, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    void RestoreCancelledF9Cooldown(BasePlanRecord rec, string baseId)
    {
        if (_farmDeepPrevCooldown.TryGetValue(baseId, out var prev))
        {
            _farmDeepPrevCooldown.Remove(baseId);
            if (rec?.FarmDeep != null)
            {
                rec.FarmDeep.LastRunUnix = prev.runUnix;
                rec.FarmDeep.LastAttemptMaxAt = prev.maxAt;
                _changed = true;
            }
        }
        for (int i = _starts.Count - 1; i >= 0; i--)
        {
            if (_starts[i].kind == AIBasePlanFlow.FarmPlan.Name)
            {
                _starts.RemoveAt(i);
                break;
            }
        }
    }

    bool CancelOrRefreshUnsentHubFarmJob(BasePlanRecord rec, string baseId)
    {
        baseId = baseId ?? "base";
        var j = Job(AIBasePlanFlow.FarmPlan, baseId);
        if (j == null || j.State == JudgeState.Sent) return false;

        bool isHubOnlyF9 = string.Equals(FarmTriggerOf(baseId), FarmDeepTrigger, StringComparison.Ordinal) && !HasNonHubPending(rec);
        if (isHubOnlyF9)
        {
            Flow.Bump(AIBasePlanFlow.FarmPlan.Name, baseId, "hub.off");
            _farmTrigger.Remove(baseId);
            RestoreCancelledF9Cooldown(rec, baseId);
            Say($"F9 hub farm_plan #{j.Id} {baseId} cancelled before send (hub.off)");
            return true;
        }

        if (j.Map is FarmPlanJudgeMap fm && HasHubConsumed(fm) && !j.Review && j.Asked == 0)
        {
            Flow.Trigger(AIBasePlanFlow.FarmPlan, baseId, j.X, j.Y, j.Why, j.NotBefore, 0, j.Only, bypassCap: j.BypassCap, reread: true);
            Say($"farm_plan #{j.Id} {baseId} scheduled reread without hub deep_request (hub.off)");
            return true;
        }
        return false;
    }

    /// <summary>Removes queued hub farm_request items and cancels or refreshes any unsent hub-triggered farm_plan job when the base hub is turned off.</summary>
    public bool ClearPendingHubFarmRequests(BasePlanRecord rec)
    {
        string baseId = rec?.BaseId ?? "base";
        int removed = 0;
        if (rec?.FarmDeep != null && rec.FarmDeep.Pending.Count > 0)
        {
            removed = rec.FarmDeep.Pending.RemoveAll(p => p != null && string.Equals(p.Member, AIBasePlanFlow.HubFarmMember, StringComparison.Ordinal));
            if (removed > 0) _changed = true;
        }
        bool flowChanged = CancelOrRefreshUnsentHubFarmJob(rec, baseId);
        return removed > 0 || flowChanged;
    }

    /// <summary>Aborts a farm_plan JudgeAct.Send right before HTTP dispatch if hub.off turned off a hub-only F9 run (or refreshes a mixed snapshot containing hub).</summary>
    public bool AbortHubFarmSendIfOff(BasePlanRecord rec, JudgeSend send, long now)
    {
        if (send == null || send.Kind != AIBasePlanFlow.FarmPlan.Name) return false;
        string baseId = send.BaseId ?? rec?.BaseId ?? "base";
        if (rec?.FarmDeep != null && rec.FarmDeep.Pending.Count > 0)
        {
            int removed = rec.FarmDeep.Pending.RemoveAll(p => p != null && string.Equals(p.Member, AIBasePlanFlow.HubFarmMember, StringComparison.Ordinal));
            if (removed > 0) _changed = true;
        }

        bool isHubOnlyF9 = string.Equals(FarmTriggerOf(baseId), FarmDeepTrigger, StringComparison.Ordinal) && !HasNonHubPending(rec);
        if (isHubOnlyF9)
        {
            Flow.Bump(AIBasePlanFlow.FarmPlan.Name, baseId, "hub.off");
            Flow.Replied(send, new JudgeReply { Http = 0, Detail = "hub.off" }, now);
            _farmTrigger.Remove(baseId);
            RestoreCancelledF9Cooldown(rec, baseId);
            Say($"F9 hub farm_plan send #{send.Seq} {baseId} aborted (hub.off)");
            return true;
        }

        if (send.Map is FarmPlanJudgeMap fm && HasHubConsumed(fm) && send.Job != null && !send.Job.Review && send.Job.Asked == 0)
        {
            string prevTrig = FarmTriggerOf(baseId);
            var j = send.Job;
            Flow.Bump(AIBasePlanFlow.FarmPlan.Name, baseId, "hub.off reread");
            Flow.Replied(send, new JudgeReply { Http = 0, Detail = "hub.off reread" }, now);
            Start(AIBasePlanFlow.FarmPlan, baseId, j.X, j.Y, j.Why, now, prevTrig, j.Only, host: j.BypassCap);
            return true;
        }
        return false;
    }

    /// <summary>F9: checks queued deep farm requests against the 10-minute shared cooldown and starts a combined farm_plan run.</summary>
    public JudgeTrig? FarmDeepLook(BasePlanRecord rec, BasePlanLook l, long nowMs, long unix, Func<bool?> openSoil = null, bool hubOn = true)
    {
        if (!hubOn) ClearPendingHubFarmRequests(rec);
        if (l == null || !l.On || !Here(rec, l) || rec.FarmDeep == null) return null;
        var fd = rec.FarmDeep;
        if (PruneExpiredFarmDeep(fd, unix)) _changed = true;
        if (fd.Pending.Count == 0) return null;
        if (AIBasePlanFlow.FirstFarmReady(rec, openSoil) != true) return null;
        string baseId = l.BaseId ?? "base";
        if (Pending(AIBasePlanFlow.FarmPlan, baseId)) return null;
        if (fd.LastRunUnix > 0 && unix - fd.LastRunUnix < AIBasePlanFlow.FarmDeepCooldownSec) return null;
        bool failed = _farmFail.TryGetValue(baseId, out var fail);
        if (failed && fail.At >= 0 && nowMs - fail.At >= FarmFailRestMs) { _farmFail.Remove(baseId); failed = false; fail = null; }
        else if (failed && fail.At < 0) fail.At = nowMs;
        if (failed)
        {
            long cutoffAt = fd.LastAttemptMaxAt > 0 ? fd.LastAttemptMaxAt : (fd.LastRunUnix > 0 ? fd.LastRunUnix * 1000L : 0);
            bool hasNewer = false;
            foreach (var p in fd.Pending)
            {
                if (p == null) continue;
                if (fail.DeepFailed != null && fail.DeepFailed.Contains((p.Member, p.At))) continue;
                if (cutoffAt > 0 && p.At <= cutoffAt) continue;
                hasNewer = true;
                break;
            }
            if (!hasNewer) return null;
        }
        long prevRunUnix = fd.LastRunUnix;
        long prevMaxAt = fd.LastAttemptMaxAt;
        var tr = Start(AIBasePlanFlow.FarmPlan, baseId, l.X, l.Y, JudgeWhy.HostAgain, nowMs, FarmDeepTrigger);
        if (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted)
        {
            _farmDeepPrevCooldown[baseId] = (prevRunUnix, prevMaxAt);
            fd.LastRunUnix = unix;
            long maxAt = unix * 1000L;
            foreach (var p in fd.Pending) if (p != null && p.At > maxAt) maxAt = p.At;
            if (maxAt > fd.LastAttemptMaxAt) fd.LastAttemptMaxAt = maxAt;
            _changed = true;
        }
        return tr;
    }

    static bool PruneExpiredFarmDeep(BasePlanFarmDeep fd, long unix)
    {
        if (fd == null || fd.Pending.Count == 0 || unix <= 0) return false;
        long nowUnixMs = unix * 1000L;
        int removed = fd.Pending.RemoveAll(p => p == null || (p.At > 0 && nowUnixMs - p.At >= FarmFailRestMs));
        return removed > 0;
    }

    /// <summary>F10: triggers a single farm_plan recomputation when the farm zone's land-coordinate hash changes with increased tile count after excavation finishes.</summary>
    public JudgeTrig? FarmExpandDone(BasePlanRecord rec, BasePlanLook l, string zoneCoordHash, int zoneTileCount, bool hasOpenFarmDig, long nowMs)
    {
        if (l == null || !l.On || !Here(rec, l)) return null;
        string baseId = l.BaseId ?? "base";
        if (_partial.ContainsKey(baseId) || Pending(AIBasePlanFlow.BasePlan, baseId) || Pending(AIBasePlanFlow.FarmPlan, baseId)) return null;
        if (hasOpenFarmDig) return null;
        if (rec.Farm == null || string.IsNullOrEmpty(zoneCoordHash)) return null;
        if (string.IsNullOrEmpty(rec.Farm.ZoneCoordHash))
        {
            rec.Farm.ZoneCoordHash = zoneCoordHash;
            rec.Farm.ZoneTileCount = zoneTileCount;
            _changed = true;
            Say($"F10 init zone hash {zoneCoordHash} ({zoneTileCount} tiles)");
            return null;
        }
        if (zoneCoordHash == rec.Farm.ZoneCoordHash || zoneCoordHash == rec.Farm.LastF10Hash || zoneTileCount <= rec.Farm.ZoneTileCount)
            return null;
        var tr = Start(AIBasePlanFlow.FarmPlan, baseId, l.X, l.Y, JudgeWhy.HostAgain, nowMs, $"F10 expand_done ({rec.Farm.ZoneTileCount}→{zoneTileCount})");
        if (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted)
        {
            rec.Farm.LastF10Hash = zoneCoordHash;
            _changed = true;
        }
        return tr;
    }

    // review-b10-fix 꼭 1: the blocks of each crop cut for blocks (seed → n) as the look sees them
    static Dictionary<string, int> CutBlocks(BasePlanFarm farm, FarmSeen seen)
    {
        var r = new Dictionary<string, int>(StringComparer.Ordinal);
        if (farm == null || seen?.BlocksFor == null) return r;
        foreach (var c in farm.Crops) if (c.Short > 0 && c.Blocks >= 0) r[c.Seed] = seen.BlocksFor(c.Seed);
        return r;
    }

    // 꼭 5: the record is of the base point now
    static bool Here(BasePlanRecord rec, BasePlanLook l) => rec != null && l != null && rec.AtPoint(l.X, l.Y);

    /// <summary>
    /// 4.3, every count (60 s; S-slot at once): the signals of the base as they stand now. Returns the keys a widen judgement (P3)
    /// was started for. A key that no longer stands is dropped (its tries with it); one waiting on its dig job (planned · doing ·
    /// paused) is not called again; a job done / stopped after trying, or a judgement with no dig job, counts one try when the key
    /// still stands; tries 2 → stuck and a notice. 꼭 5: nothing on a record of another base point, nor before the range of this one
    /// is ready (as P1). 꼭 4 (HEAD (가)): an S-slot P3 takes no 20 min auto gap (the host gap: it is started as HostAgain) — tries ·
    /// stuck and the 4 an hour stop its repeating; S-farm keeps the auto gap.
    /// </summary>
    public List<string> Signals(BasePlanRecord rec, BasePlanLook l, IList<SignalNow> now, long nowMs, long unix)
    {
        var called = new List<string>();
        if (rec == null || l == null || !l.On || now == null) return called;
        if (!Here(rec, l) || AIBasePlanFlow.AreaReady(l) != "") return called;
        Watch(l.BaseId, nowMs);
        foreach (var n in now)
        {
            if (string.IsNullOrEmpty(n?.Key)) continue;
            var s = rec.Signal(n.Key);
            if (!n.Stands)
            {
                if (s != null) { rec.Signals.Remove(s); Say($"signal {n.Key} cleared (tries {s.Tries}{(s.Stuck ? ", was stuck" : "")})"); }
                continue;
            }
            bool farm = n.Key == SignalNow.FarmKey;
            if (farm && rec.FarmExpandBlock?.Blocked == true) continue;
            if (s == null) { s = new BasePlanSignal { Key = n.Key, Unix = unix }; rec.Signals.Add(s); }
            if (s.Recorded) { s.Recorded = false; s.N = 0; }   // review-b9-fix: the S-slot count (B13) takes a key the hook only recorded over
            s.N++;
            if (!AdvanceSignal(rec, l, s)) continue;
            if (s.Stuck) continue;
            bool farmUrgent = farm && n.Urgent;
            if (farmUrgent && rec.Farm?.Expand?.Asked == true) continue;
            if (farm && !farmUrgent && (s.N < 2 || !n.Worker)) { if (s.N >= 2) Say($"signal farm stands (short {n.Short}) — no waiting farm worker, not called"); continue; }
            if (Pending(AIBasePlanFlow.BasePlan, l.BaseId)) continue;   // one judgement at a time: not again while one is open
            if (!farm && rec.Members0)
            {
                // the design was made before any member joined: a member's item with no slot of its size designs it again once (the members'
                // mark, no widen signal; the placed slots kept as the design before), the record's mark cleared — the next S-slot is P3
                var tm = Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, JudgeWhy.HostAgain, nowMs, $"members0 {n.Key} (the design before any member: designed again once, not widened)");
                if (tm == JudgeTrig.Queued || tm == JudgeTrig.Later || tm == JudgeTrig.Restarted) { SetSignal(l.BaseId, SignalNow.MembersKey); rec.Members0 = false; rec.Signals.Remove(s); _changed = true; called.Add(n.Key); }
                continue;
            }
            var tr = Start(AIBasePlanFlow.BasePlan, l.BaseId, l.X, l.Y, farm && !farmUrgent ? JudgeWhy.Changed : JudgeWhy.HostAgain, nowMs,
                farmUrgent ? "P3 farm (expand)" : farm ? "P3 farm" : $"P3 {n.Key} (S-slot: no auto gap)");
            if (tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted)
            {
                SetSignal(l.BaseId, n.Key);
                if (farmUrgent && rec.Farm?.Expand != null) { rec.Farm.Expand.Asked = true; _changed = true; }
                called.Add(n.Key);
            }
        }
        return called;
    }

    bool AdvanceSignal(BasePlanRecord rec, BasePlanLook l, BasePlanSignal s)
    {
        if (s.Wait != "")
        {
            var d = rec.Dig(s.Wait);
            bool related = d != null && DigMatchesSignal(rec, d, s.Key);
            if (related && d.Open) return false;
            s.Wait = ""; _changed = true;
            if (s.Judged)
            {
                s.Judged = false;
                if (d == null || related && d.Tried) Try(rec, s, d == null ? "그 캐기 일감이 없음" : $"캐기 일감 {d.Id} {d.State}", NoDigFor(rec, l, s.Key));
                else Say(related ? $"signal {s.Key}: dig {d.Id} stopped ({d.StopWhy}) — no try" : $"signal {s.Key}: dig {d.Id} no longer supplies this slot");
            }
        }
        else if (s.Judged)
        { s.Judged = false; _changed = true; Try(rec, s, "넓힌 뒤에도 그대로", NoDigFor(rec, l, s.Key)); }
        return true;
    }

    static bool DigMatchesSignal(BasePlanRecord rec, BasePlanDig dig, string key)
        => AIBasePlanFlow.DigMatchesSignal(rec, dig, key);
    static bool DigSuppliesSlot(BasePlanRecord rec, BasePlanDig dig, (bool ok, string item, int w, int h, string kind) slot)
        => AIBasePlanFlow.DigSuppliesSlot(rec, dig, slot);

    // review-b8a 확인 2 (HEAD): digOff — the try is of a widening that could not dig (the answer judged with NoDig, or digging off
    // now); stuck by it is a dig_off stuck, released when digging is on again (HEAD 결정 5)
    void Try(BasePlanRecord rec, BasePlanSignal s, string why, bool digOff = false)
    {
        s.Recorded = false;   // review-b9-fix2 좋음 6: a key P3 tried is no longer recorded only (a new design keeps it)
        s.Tries++;
        Say($"signal {s.Key} still stands ({why}) — tries {s.Tries}{(digOff ? " (digging off)" : "")}");
        if (s.Tries >= AIBasePlanFlow.StuckTries && !s.Stuck)
        {
            s.Stuck = true; s.StuckWhy = digOff ? BasePlanSignal.DigOff : ""; s.Pick = _pickNow;
            if (s.Key == SignalNow.FarmKey)
            {
                rec.FarmExpandBlock = new BasePlanFarmExpandBlock { Blocked = true, Why = digOff ? AIBasePlanFlow.DigOffWhyKo : (why ?? ""), DigOff = digOff, Pick = _pickNow };
                _changed = true;
            }
            StuckNotice(s, AIBasePlanFlow.StuckText(s.Key), AIBasePlanFlow.StuckText(s.Key, false));
        }
    }
    static string NoDigKey(BasePlanRecord rec, string key) => (rec?.BaseId ?? "base") + "|" + key;
    bool NoDigFor(BasePlanRecord rec, BasePlanLook l, string key) => l?.DigOn == false || _noDigJudged.Contains(NoDigKey(rec, key));

    // 재검수 꼭 4: a key's stuck notice once — stuck again after a release by the S4 Rev (or the farm plan, ground blocks) is a log
    // line only; the host's P5 or a gear change lets it be said again (Unstick clears Said)
    void StuckNotice(BasePlanSignal s, string text, string noUpper = "")
    {
        if (s.Said) { Say($"signal {s.Key} stuck again — its notice was said before (not again until the host or a gear change)"); return; }
        s.Said = true;
        Notice(s.Key, text, noUpper);
    }

    /// <summary>
    /// A result the runner handed out for base_plan · farm_plan (JudgeDo: Accept or a stand-in). Stale (its generation went up):
    /// nothing. Accept base_plan → the record put in the set (Apply: the range's Rev and source of the map it was read on, 꼭 1) and
    /// its signal's try bookkeeping; a final stand-in (two bad answers) of a widen judgement → one try; a stand-in while the call is
    /// tried again → nothing (the previous design is used; the judge counts as down, Hold). An answer that came (Accept, the stand-in
    /// after bad answers) → the judge up (꼭 3). l: not read for the range (the read's map carries it). Returns the record changed (to
    /// save), or null.
    /// </summary>
    public BasePlanRecord Done(AIBasePlanSet set, JudgeDo d, BasePlanLook l, long unix, string inputFile = "")
    {
        if (d?.Job == null || set == null) return null;
        if (!Flow.Current(d)) { Say($"result #{d.Job.Id} {d.Act} dropped: its generation went up"); return null; }
        string baseId = d.Job.BaseId;
        if (d.Job.Kind == AIBasePlanFlow.FarmPlan)
        {
            _farmDeepPrevCooldown.Remove(baseId);
            if (d.Act == JudgeAct.StandIn)
            {
                // review-b10 확인 2: no plan from it (two bad answers, a failed call — the runner may still try it again and give up):
                // its facts' seed kinds held from F1 · F2 until a new kind, the host or the rest after it closes
                var seeds = new HashSet<string>(StringComparer.Ordinal);
                HashSet<(string member, long at)> deepFailed = null;
                if (d.Map is FarmPlanJudgeMap sm)
                {
                    if (sm.Input != null) foreach (var s in sm.Input.Seeds) seeds.Add(s.Seed);
                    if (sm.DeepConsumed != null && sm.DeepConsumed.Count > 0)
                    {
                        deepFailed = new HashSet<(string member, long at)>();
                        foreach (var c in sm.DeepConsumed) deepFailed.Add((c.Member, c.At));
                    }
                }
                if (_farmFail.TryGetValue(baseId, out var had))
                {
                    foreach (var s in had.Seeds) seeds.Add(s);
                    if (had.DeepFailed != null)
                    {
                        if (deepFailed == null) deepFailed = new HashSet<(string member, long at)>();
                        deepFailed.UnionWith(had.DeepFailed);
                    }
                }
                // review-b10-fix 꼭 1: the cut crops' blocks it was asked with (F6 during the rest only above them; the host's: the next look)
                _farmFail[baseId] = new FarmFail { Seeds = seeds, At = -1, Blocks = _farmAskBlocks.TryGetValue(baseId, out var ab) ? ab : null, DeepFailed = deepFailed };
                _farmAskBlocks.Remove(baseId);
                Say($"farm_plan #{d.Job.Id} {baseId}: no plan ({(d.Final ? "final" : "the call failed")}: {d.Why}) — seeds {string.Join(", ", seeds)} call F1 · F2 no more for {FarmFailRestMs / 60000} min after it closes (a new kind or the host does), F6 only when blocks rise");
                if (d.Final) { var had0 = set.Find(baseId)?.Farm; MemberAskEnded(baseId, unix, had0, had0, false); }
                return null;
            }
            if (d.Act != JudgeAct.Accept || !(d.Verdict is FarmPlanVerdict fv)) return null;
            _farmFail.Remove(baseId); _farmAskBlocks.Remove(baseId);
            var rec0 = set.Find(baseId);
            if (rec0 == null) { Say("farm_plan accepted with no base design — dropped"); return null; }
            var fm = d.Map as FarmPlanJudgeMap;
            var seen = new List<string>();
            if (fm?.Input != null) foreach (var s in fm.Input.Seeds) seen.Add(s.Seed);
            var before = rec0.Farm;
            var warn = AIBasePlanFlow.ApplyFarm(rec0, fv, fm?.Hash, unix, fm?.Fit, seen, AIBasePlanFlow.MemberOf(d.Job));
            var farmSig = rec0.Signal(SignalNow.FarmKey);
            if (farmSig != null && !farmSig.Stuck && before?.Expand != null && before.Expand.Asked
                && fm?.Input != null && fm.Input.FarmRoom >= before.Expand.NeedTiles)
            {
                farmSig.Judged = false; farmSig.Wait = ""; farmSig.Tries = 0;
            }
            if (rec0.FarmDeep != null && fm?.DeepConsumed != null && fm.DeepConsumed.Count > 0)
            {
                rec0.FarmDeep.Pending.RemoveAll(p => fm.DeepConsumed.Exists(c => string.Equals(c.Member, p.Member, StringComparison.Ordinal) && c.At == p.At));
            }
            MemberAskEnded(baseId, unix, before, rec0.Farm, true);
            Say($"farm plan #{d.Job.Id} {baseId}: {AIFarmPlanFacts.Report(rec0.Farm)}{(fm?.Fit == null || !fm.Fit.Known ? " (grounds not known: as answered)" : "")}{(warn.Count > 0 ? " — " + string.Join(" | ", warn) : "")}");
            var freed = AIBasePlanFlow.Unstick(rec0, AIBasePlanFlow.ByFarmPlan);
            if (freed.Count > 0) Say("stuck released (farm plan): " + string.Join(", ", freed));
            return rec0;
        }
        if (d.Job.Kind != AIBasePlanFlow.BasePlan) return null;
        var read = d.Map as BasePlanJudgeMap;
        string key = read?.Signal ?? "";
        if (d.Final) _signalOf.Remove(baseId);
        if (d.Act == JudgeAct.Accept || d.Act == JudgeAct.Close || d.Act == JudgeAct.StandIn && d.Final && d.Verdict != null) Up(baseId, d.Act == JudgeAct.Accept ? "accepted" : d.Act == JudgeAct.Close ? "closed" : "answered (bad answers)");
        else if (d.Act == JudgeAct.StandIn && !d.Final) Watch(baseId, -1);
        var prev = set.Find(baseId);
        if (d.Act == JudgeAct.Accept && d.Verdict is BasePlanVerdict v)
        {
            _failSaid.RemoveWhere(k => k.StartsWith(baseId + "|", StringComparison.Ordinal)); _firstAgain.Remove(baseId);
            if (d.Partial)
            {
                // 3판 2.2-4 (N2): turn 1 with turn 2 to come — its zones · rows · slots only (members start placing); the rest at the end
                var part = AIBasePlanFlow.ApplyDesign(prev, d.Job, v, read, unix, inputFile, partial: true);
                set.Put(part);
                _partial[baseId] = (d.Job, v, prev);
                if (read?.Ask != null) read.Ask.Placed = () => set.Find(baseId)?.Slots.FindAll(x => x.State == BasePlanSlot.Placed && x.By != "seen");
                Say($"accept #{d.Job.Id} {baseId} turn 1 (zones · rows · slots now: zones {v.Zones.Count} slots {v.Slots.Count} rows {v.Rows.Count}) — turn 2 asked (cut {v.Cuts.Count}, own warnings {v.Warnings.FindAll(v.Mine).Count})");
                return part;
            }
            bool two = _partial.TryGetValue(baseId, out var pt) && pt.job == d.Job;
            _partial.Remove(baseId);
            if (read?.Ask != null) read.Ask.Placed = null;
            var r = AIBasePlanFlow.ApplyDesign(prev, d.Job, v, read, unix, inputFile, keepPlaced: two);
            AIBasePlanFlow.ApplyFinish(prev, two ? pt.prev : prev, r, v, read, unix, out string digId);
            set.Put(r);
            Ended(r, key, v, digId, d.Job, two ? "turn 2 fixed" : "turn 1");
            return r;
        }
        if (d.Act == JudgeAct.Close)
        {
            // 3판 2.2-6 · 7: the judgement ends with turn 1 (confirm, turn 2 unreadable or failed, the cap) — the end's work on it once
            _failSaid.RemoveWhere(k => k.StartsWith(baseId + "|", StringComparison.Ordinal)); _firstAgain.Remove(baseId);
            bool had = _partial.TryGetValue(baseId, out var pt) && pt.job == d.Job;
            _partial.Remove(baseId);
            if (read?.Ask != null) read.Ask.Placed = null;
            if (!had || prev == null) { Say($"close #{d.Job.Id} {baseId}: {d.Why} (no turn 1 taken)"); return null; }
            var r = AIBasePlanFlow.ApplyDesign(prev, d.Job, pt.v, read, unix, inputFile);
            AIBasePlanFlow.ApplyFinish(prev, pt.prev, r, pt.v, read, unix, out string digId);
            set.Put(r);
            Ended(r, key, pt.v, digId, d.Job, "turn 1 kept: " + d.Why);
            return r;
        }
        if (d.Act == JudgeAct.StandIn)
        {
            // 3판 2.4-6 (N4 · 사용자 결정): a failed call or two unreadable answers — said by a member at once (one reason once till an answer)
            (string code, string text) reason = d.Final && d.Verdict != null ? ("unreadable", AIBasePlanFlow.UnreadableText) : AIBasePlanFlow.FailReason(d);
            if (_failSaid.Add(baseId + "|" + reason.code)) Notice("judgefail:" + reason.code, reason.text);
            else Say($"judgement failed again ({reason.code}) — said before, not again");
            if (d.Final && d.Verdict != null && (prev == null || !prev.AtPoint(d.Job.X, d.Job.Y))) { _firstAgain[baseId] = -1; Say($"first design of {baseId}: asked again in {AIBasePlanFlow.FirstRetryMs / 1000} s"); }
        }
        if (d.Act == JudgeAct.StandIn && d.Final && key != "" && prev != null && prev.AtPoint(d.Job.X, d.Job.Y))
        {
            var s = prev.Signal(key);
            if (s != null) { s.Judged = false; s.Wait = ""; Try(prev, s, "판단이 쓸 답을 못 냄: " + d.Why, read?.Input?.NoDig == true); return prev; }
        }
        return null;
    }

    // 3판 2.2-7: the end of a base_plan judgement, once — the signal's try (Judged), the dig job's host line
    void Ended(BasePlanRecord r, string key, BasePlanVerdict v, string digId, JudgeJob job, string how)
    {
        if (key != "") Judged(r, key, v, digId);
        // 기지 넓히기 W1 (plan 2.7): a dig job made — one host line (what for, the direction, the tiles, the stop command); no consent waited for (Q-B)
        var made = digId != "" ? r.Dig(digId) : null;
        if (made != null) Notice("dig:" + digId, AIBaseWiden.StartText(key, AIBaseWiden.Dir(r.BaseX, r.BaseY, AIBaseWiden.Tiles(made.Todo)), AIBaseWiden.Progress(made).all, AIBaseWiden.StartMore(made)));   // 고침1: the added words before the stop command
        Say($"accept #{job.Id} {r.BaseId} ({how}) zones {v.Zones.Count} slots {v.Slots.Count} rows {v.Rows.Count} dig {v.DigTiles}{(digId != "" ? " " + digId : "")}{(key != "" ? " for " + key : "")} (range rev {r.AreaRev} {r.AreaSource})");
    }

    // 3판 2.4-6: the base range never ready for a design (basearea off and no base-point zone on the S1 map) — said once
    void AreaNotice(BasePlanLook l)
    {
        var j = Job(AIBasePlanFlow.BasePlan, l.BaseId);
        if (j == null || j.NoJudge < 1 || !j.NoJudgeWhy.StartsWith("기지 지점 구역 없음", StringComparison.Ordinal)) return;
        if (_failSaid.Add(l.BaseId + "|area")) Notice("judgefail:area", AIBasePlanFlow.AreaNeverText);
    }

    /// <summary>
    /// The widen answer applied for key (3.4 12 · 4.3): not solving it — one try at once (its dig job still waited for before
    /// another call), with no dig tile left either — stuck at once and the '캘 벽 없음' notice; solving it — the try is counted
    /// when the key is counted again after its dig job (or at once with no job).
    /// </summary>
    public void Judged(BasePlanRecord rec, string key, BasePlanVerdict v, string digId)
    {
        var s = rec.Signal(key);
        if (s == null) { s = new BasePlanSignal { Key = key }; rec.Signals.Add(s); }
        s.Recorded = false;   // review-b9-fix2 좋음 6: judged by P3 — not recorded only (released stuck later, a new design still keeps it)
        if (v.DigOff) _noDigJudged.Add(NoDigKey(rec, key)); else _noDigJudged.Remove(NoDigKey(rec, key));   // review-b8a 확인 2
        var dig = string.IsNullOrEmpty(digId) ? null : rec.Dig(digId);
        if (dig != null && !DigMatchesSignal(rec, dig, key)) dig = null;
        var slot = AIBasePlanRules.SlotSignal(key);
        if (dig == null && slot.ok && v.SignalSolved) dig = rec.Digs.Find(d => d.Open && DigSuppliesSlot(rec, d, slot));
        s.Wait = dig?.Id ?? "";
        if (v.SignalSolved) { s.Judged = true; return; }
        s.Judged = false;
        if (v.DigTiles == 0)
        {
            s.Tries++; s.Wait = "";
            if (key == SignalNow.FarmKey)
            {
                string blockWhy = v.DigOff ? AIBasePlanFlow.DigOffWhyKo : (string.IsNullOrEmpty(v.SignalWhy) ? "캘 벽 없음" : v.SignalWhy);
                rec.FarmExpandBlock = new BasePlanFarmExpandBlock { Blocked = true, Why = blockWhy, DigOff = v.DigOff, Pick = _pickNow };
                _changed = true;
            }
            // HEAD 결정 5: stuck because digging is off (B8a's DigOff) — released when digging is on again (Look, DigOn)
            if (!s.Stuck) { s.Stuck = true; s.StuckWhy = v.DigOff ? BasePlanSignal.DigOff : ""; s.Pick = _pickNow; StuckNotice(s, AIBasePlanFlow.NoDigText(key, v), AIBasePlanFlow.NoDigText(key, v, false)); }
            Say($"signal {key}: the answer has no dig tile and does not solve it — stuck");
            return;
        }
        Try(rec, s, "답이 신호를 풀지 못함: " + v.SignalWhy, v.DigOff);
    }

    /// <summary>
    /// 꼭 3: the judge cannot be used now for the base — its last base_plan call failed (429 · timeout · an error) and no answer has come
    /// since; the runner giving up does not end it (only an answer that came does).
    /// </summary>
    public bool JudgeDown(string baseId)
    {
        baseId = baseId ?? "base";
        Watch(baseId, -1);
        return _downAt.ContainsKey(baseId);
    }

    // the shown name of the member the base's base_plan job asks now ("멤버" with no job)
    string JudgeMemberName(string baseId)
    {
        var j = Job(AIBasePlanFlow.BasePlan, baseId ?? "base");
        return j != null ? j.MemberName(AIBasePlanFlow.MemberOf(j)) : "멤버";
    }

    /// <summary>
    /// 사용자 결정 1 (only 'stop'): placing item whose slot key found no slot. Stop when the key is stuck ("호스트가 풀기 전엔 …") or
    /// the judge cannot be used now ("기지 설계 판단(멤버) 기다림 — …", one host notice a key a down spell: said again only after the judge was back);
    /// else go on waiting for the widening. 꼭 5: a record of another base point (or none) stops nothing.
    /// </summary>
    public PlanPlaceHold Hold(BasePlanRecord rec, BasePlanLook l, string key, string item)
    {
        if (!Here(rec, l)) return PlanPlaceHold.Go;
        var s = rec.Signal(key);
        string member = JudgeMemberName(l.BaseId);
        if (s != null && s.Stuck) return new PlanPlaceHold { Stop = true, Why = AIBasePlanFlow.StopWords(item, true, member) };
        if (JudgeDown(l.BaseId))
        {
            if (_downSaid.Add(l.BaseId + "|" + key)) Notice(key, AIBasePlanFlow.DownText(item, member));
            return new PlanPlaceHold { Stop = true, Why = AIBasePlanFlow.StopWords(item, false, member) };
        }
        return PlanPlaceHold.Go;
    }

    /// <summary>H6: the slot keys whose placing stops now — the upper LLM's can_do.place leaves their items out (B9). 꼭 5: of the record of the base point now only.</summary>
    public List<string> Stopped(BasePlanRecord rec, BasePlanLook l)
    {
        var list = new List<string>();
        if (!Here(rec, l)) return list;
        bool down = JudgeDown(l.BaseId);
        foreach (var s in rec.Signals) if (s.Key.StartsWith("slot:", StringComparison.Ordinal) && (s.Stuck || down)) list.Add(s.Key);
        return list;
    }

    /// <summary>
    /// review-b9 꼭 1 (HEAD, H6): S-slot recorded only before B13 (no P3). stands — no free slot of the key's size in the design now: the
    /// key in the record's signals (n 1, unix), so Stopped leaves its items out of can_do.place while the judge is down (or it is stuck);
    /// a slot of that size again: a recorded-only key (no try, not stuck, no judgement waited for) dropped. Of the record of the base
    /// point now only (꼭 5). Returns true when the record changed (the game saves it).
    /// </summary>
    public bool NoteSlot(BasePlanRecord rec, BasePlanLook l, string key, bool stands, long unix)
    {
        if (!Here(rec, l) || string.IsNullOrEmpty(key) || !key.StartsWith("slot:", StringComparison.Ordinal)) return false;
        var s = rec.Signal(key);
        if (stands)
        {
            if (s != null) return false;
            rec.Signals.Add(new BasePlanSignal { Key = key, N = 1, Unix = unix, Recorded = true });
            Say($"signal {key} stands (no slot of that size) — recorded only (P3 is B13)");
            return true;
        }
        if (s == null || s.Stuck || s.Tries > 0 || s.Wait != "" || s.Judged) return false;
        rec.Signals.Remove(s);
        Say($"signal {key} cleared (a slot of that size again)");
        return true;
    }

    /// <summary>Returns the current base_plan request status when no slot is available.</summary>
    public PlanNoSlotState NoSlotStatus(string baseId, long now, out int waitMin)
    {
        waitMin = 0;
        baseId = baseId ?? "base";
        if (Flow.InFlight != null && Flow.InFlight.Kind == AIBasePlanFlow.BasePlan.Name && Flow.InFlight.BaseId == baseId)
            return PlanNoSlotState.Requested;
        var j = Job(AIBasePlanFlow.BasePlan, baseId);
        if (j != null && (j.BypassCap || j.Why == JudgeWhy.Test))
            return PlanNoSlotState.Requested;
        long w = Math.Max(Math.Max(0, Flow.SendAllowed(AIBasePlanFlow.BasePlan, now) - now), Flow.HourWaitMs(now));
        if (w > 0)
        {
            waitMin = (int)Math.Max(1, (w + 59_999) / 60_000);
            return PlanNoSlotState.Capped;
        }
        return j != null ? PlanNoSlotState.Requested : PlanNoSlotState.NotRequested;
    }

    /// <summary>
    /// review-b9 꼭 4 (HEAD, 4.1 · L25): the first design is really on its way — a base_plan judgement of the base queued, read or sent,
    /// and the judge not down for it. A failed job resting before its next try (the judge down) is not waited for: base items go as before.
    /// </summary>
    public bool FirstComing(string baseId) => Pending(AIBasePlanFlow.BasePlan, baseId) && !JudgeDown(baseId);

    /// <summary>
    /// 3판 2.4-1 (N3): the first design is on its way — no design of this base point, the switch on, the judge not down, and a base_plan of
    /// the base queued, read, sent or before its turn 1 is taken; or, the range not ready yet, its base_area judgement queued or going
    /// (areaLoading: S4 still reading its file); or the range ready and P1 due at the next look. Not after a failure (two unreadable
    /// answers: asked again in a minute) — the base items are deferred then.
    /// </summary>
    bool AreaJob(string baseId) { foreach (var j in Flow.Jobs) if (j.Kind.Name == "base_area" && j.BaseId == baseId) return true; return false; }
    public bool FirstComing(BasePlanRecord rec, BasePlanLook l, bool areaLoading = false)
    {
        if (l == null || !l.On || Here(rec, l) || JudgeDown(l.BaseId)) return false;
        if (_failSaid.Contains(l.BaseId + "|area")) return false;   // the range never ready: nothing is coming
        if (Pending(AIBasePlanFlow.BasePlan, l.BaseId)) return true;
        if (_firstAgain.ContainsKey(l.BaseId)) return false;
        if (AIBasePlanFlow.AreaReady(l) != "") return l.AreaOn && (areaLoading || AreaJob(l.BaseId));
        return AIBasePlanFlow.FirstWhy(rec, l) != null;
    }
}
