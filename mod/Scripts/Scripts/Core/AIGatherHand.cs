// AIGatherHand — 채집 손 규칙 (handrule-design.md 개정 3, 2026-11-13; 사용자 결정 "손 규칙 넣자", "그냥 손 규칙으로 가자";
// 정답 기준 '사람다운 동선 우선'). Unity-free (core-tests GHR). Two questions the gather script answered with "always" before:
//   Q1  go on a trip to a remembered goal target now (R6b)?   — before: always, whatever it cost
//   Q2  take an ore outside the goal on the way (R6o)?         — before: never (the build did not even offer it)
// The rules are the values fitted on train in the yes / no test (W\2026-11-13-채집-celeris-시험: analyze.mjs, hybrid) plus
// the put-off line (3b) and the ore-count line. No decision model, no LLM: the script reads facts only.
//
// Q1 — while no trip is set (HeadKey none), the first line that holds decides:
//   1  pickDur ≥ 0 and pickDur < hits         → no for that target only; the next cheapest is looked at the same way
//      (pickDur: the pick the plan mines with + the spare picks a swap reaches — PickDurability, 채집결함고침 1)
//   bw baseWalls > 0                           → no for that target only, as line 1 (기지벽손 2026-11-15, 원정기지벽 방향 A:
//      the way breaks a base's own walls — GatherRow.BaseWalls / GatherWayFact.BaseWalls, AIBrain.BaseWalls.cs; -1 · 0: skipped);
//      every remembered target held by 1 · bw → no trip (bw: G-1 고침 3 — nothing said upward, no K3 end, unless line-1 targets are among them; trapped in a base: line bw is not read)
//   2  cost ≤ Q1NearCost (40)                  → yes
//   4  health < Q1Hp (35 %; back at Q1HpBack 50 %) → no (said upward after HandAskSeconds)
//   C  a step the upper side decided (K3)      → yes
//   3b put off ≥ Q1DeferYesSeconds (120 s) with no goal item since the put-off started or since the last one → yes
//   3  new ground on foot within Q1NewTiles (30) steps to its gate (no such ground: dug-to new ground + Q1DigExtra) → no
//   5  else                                    → yes
// while a trip is set: 1 → bw → 2 → 4 → else yes (3b and 3 are not looked at: a 'yes' holds until the trip ends).
// Q2 — bag (empty slots ≤ max(Q2Bag, goal items not in the bag yet)) → no; an enemy aiming at this character within
// Q2EnemyTiles → no; health < Q2Hp → no; extra tiles + Q2WallTiles × walls > Q2Limit (Q2LimitMany with Q2ManyOres or more
// of that ore in view) → no; else yes.
// The script's side (GatherScriptState, this file's partial part): the put-off clock, the trip's record, the request
// upward for lines 1 · 4, the records (SCRIPT-HAND / SCRIPT-HAND-OUT lines and scene events, written by the wiring), the
// R6o rule and the off-ore clocks. Always active during gather script decisions (Q2 is gated by GatherFacts.HandQ2).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

// What Q1 reads (a class: every default is 'not known / none', so a caller that sets only some facts gets no line by accident).
public sealed class GatherQ1Facts
{
    public int PickDur = -1;           // the durability of the pick the way is mined with (-1: bare hands or not known — line 1 is skipped)
    public int Hits = -1;              // the hits the way takes (plan.totalHits; -1 not known)
    public float Cost;                 // tiles walked + walls (GatherScriptState.CostOf)
    public float HpFrac = 1f;          // health / max health
    public bool HpLow;                 // the caller's state: below Q1Hp and not back at Q1HpBack yet (false: only HpFrac < Q1Hp counts)
    public bool Held;                  // a trip to this target is set (HeadKey): lines 1 · 2 · 4 only
    public float Idle = -1f;           // seconds put off with no goal item (3b); < 0: no put-off
    public float WalkNew = -1f;        // the nearest new ground on foot: steps to its gate (NewGroundNear.GateSteps); < 0 none
    public float DigNew = -1f;         // steps to new ground by digging; < 0 not known (this edition: always)
    public int BaseWalls = -1;         // 기지벽손: the way's base walls to break (GatherRow.BaseWalls; -1 not read · 0 none — line bw is skipped)
}

public sealed class GatherQ2Facts
{
    public int BagEmpty = -1;          // empty bag slots (0 .. MainEnd); -1 not known
    public int GoalMissing;            // goal items not in the bag yet
    public float AimedEnemy = -1f;     // the nearest enemy aiming at this character; -1 none
    public float HpFrac = 1f;
    public float Extra;                // tiles walked more through the ore (to it and on to where the body goes, less the straight way)
    public int Walls;                  // walls to break to it (standing mines: 0)
    public int OreSeen;                // walls of that ore in view
}

public struct HandAnswer
{
    public bool Yes; public string Line;
    public HandAnswer(bool yes, string line) { Yes = yes; Line = line; }
    public override string ToString() => (Yes ? "yes" : "no") + " line=" + Line;
}

// K6 (제작 쪽 K3 읽기 작업, H5): the nearest remembered way to an item, as the trip's own candidates make it. Durability: the pick's
// (GatherFacts.PickDur's reading) — K7 Q1Rule(fromAbove: true) reads it. Core so the craft side and the tests see one shape.
public sealed class GatherWayFact
{
    public bool Found;                 // a way was planned to one of the remembered ores
    public int TileX, TileY;           // the ore's tile
    public int Walk = -1, Walls, Hits = -1;
    public float Cost;                 // Walk + Walls × WallTiles
    public string SeenAgo = "";        // when the ore was seen ("4초 전")
    public int Tried;                  // plans made (at most RememberedWayJob.MaxTries)
    public string Why = "";            // nothing found: why (the plans' own reasons, joined)
    public int Durability = -1;        // the pick's durability (-1: bare hands / not known)
    // 기지벽 (basewall-20261114, Core/AIBaseWalls.cs): 이 길이 부수는 벽 가운데 어느 월드 기지든 StandRadius 안에 있는 '놓인 벽'의 수
    // (제작 쪽 K3Rule.Final이 > 0이면 거를 값), 그리고 기록용으로 기지 반경 안의 벽 전부(자연 벽 포함). 기지벽손(2026-11-15): Q1()이
    // BaseWalls를 실어 손 규칙 줄 bw가 읽음(K3Rule.Final은 그 앞에서 basewall로 거르므로 K3 결과는 같음). 나머지 셋은 기록만
    public int BaseWalls, BaseAnyWalls, BasePlanWalls;   // 개정 1: BasePlanWalls — 그 가운데 멤버 둘레 계획 경계를 뚫는 벽(근거 구분)
    public string BaseWallBy = "";     // 개정 1: BaseWalls의 근거별 내역 "plan1.made0.mine0" (BaseWallCount.By; 읽지 않았으면 "")
    // the Q1 facts of this way with the character's health (K7: AIGatherHand.Q1Rule(w.Q1(hp, max), P, fromAbove: true))
    public GatherWayFact Copy() => (GatherWayFact)MemberwiseClone();   // 검수: a cached result is handed out as a copy
    public GatherQ1Facts Q1(int hp, int maxHp) => new GatherQ1Facts { PickDur = Durability, Hits = Hits >= 0 ? Hits : Walls * 2, Cost = Cost, HpFrac = maxHp > 0 ? hp / (float)maxHp : 1f, BaseWalls = BaseWalls };
}

public static class AIGatherHand
{
    // Q1 (2-1). fromAbove: the K3 step — 1 · 2 · 4 · C (3b and 3 are not looked at). K7: the craft side calls this with
    // fromAbove true to see beforehand whether lines 1 · 4 would say no.
    public static HandAnswer Q1Rule(GatherQ1Facts f, GatherScriptParams P, bool fromAbove = false)
    {
        if (f.PickDur >= 0 && f.PickDur < f.Hits) return new HandAnswer(false, "1");
        if (f.Cost <= P.Q1NearCost) return new HandAnswer(true, "2");
        if (f.HpFrac < P.Q1Hp || f.HpLow && f.HpFrac < P.Q1HpBack) return new HandAnswer(false, "4");
        if (f.Held) return new HandAnswer(true, "5");
        if (fromAbove) return new HandAnswer(true, "C");
        if (f.Idle >= P.Q1DeferYesSeconds) return new HandAnswer(true, "3b");
        float near = f.WalkNew >= 0f ? f.WalkNew : f.DigNew >= 0f ? f.DigNew + P.Q1DigExtra : float.PositiveInfinity;
        if (near <= P.Q1NewTiles) return new HandAnswer(false, "3");
        return new HandAnswer(true, "5");
    }

    // Q2 (3-1)
    public static HandAnswer Q2Rule(GatherQ2Facts f, GatherScriptParams P)
    {
        if (f.BagEmpty >= 0 && f.BagEmpty <= Math.Max(P.Q2Bag, f.GoalMissing)) return new HandAnswer(false, "bag");
        if (f.AimedEnemy >= 0f && f.AimedEnemy <= P.Q2EnemyTiles) return new HandAnswer(false, "enemy");
        if (f.HpFrac < P.Q2Hp) return new HandAnswer(false, "hp");
        if (f.Extra + P.Q2WallTiles * f.Walls > Limit(f.OreSeen, P)) return new HandAnswer(false, "detour");
        return new HandAnswer(true, "-");
    }
    public static float Limit(int oreSeen, GatherScriptParams P) => oreSeen >= P.Q2ManyOres ? P.Q2LimitMany : P.Q2Limit;

    internal static string F(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    // 채집결함고침 1 (실기 15 B1, 2026-11-14): the durability line 1 reads. Before, only the pick the plan mines with (the held
    // one): a WoodMiningPick 122 < 123 hits held every remembered target back though a CopperMiningPick 400 was in the bag.
    // The game wiring swaps a working pick in when the held one breaks (AIBody.HandSlot / ChooseSlot at each wall's
    // MineSkill: a working hotbar pick or mining weapon, else BagTool's from the bag; seen in 15 h2: pick=1 spare=116 →
    // pick=116 WoodMiningPick), so the spare picks a swap can reach count too: Pick / MiningWeapon items with durability
    // left in the main inventory (slot < mainEnd: hotbar and bag; pouch slots are never swapped in). gear: AIGearState.Read;
    // what: the id the plan mines with (AIBody.CanHold). held: that item's durability (the held one first, else the most
    // durable of that id; -1 none: bare hands — then the total is -1 too and line 1 is skipped, as before); spare: the
    // reachable others' sum; max: that item's max. Returns held + spare (the hits are the held pick's plan: a stronger spare
    // needs fewer hits, so the sum is on the safe side for it).
    // 검수 고치면 좋음 3 (개정 1): a weaker spare is counted down by its mining damage against the held one's (GearItem.MineDamage,
    // the planner's figure: the hits grow as the damage falls — 15 h2: the same target 20 hits with copper, 27 with wood):
    // Amount × min(1, spare damage / held damage); a stronger one, or one whose damage is not known, at its Amount.
    // swaps false: a chosen hand record holds the hand (AIInventory.TryChosenHand — HandSlot then never swaps): no spare.
    public static int PickDurability(IList<GearItem> gear, string what, int mainEnd, out int held, out int spare, out int max, bool swaps = true)
    {
        held = -1; spare = 0; max = 0;
        if (gear == null) return -1;
        int best = -1;
        for (int i = 0; i < gear.Count; i++)
        {
            var g = gear[i]; if (g.Role != GearRole.Pick && g.Role != GearRole.MiningWeapon || g.Id != what) continue;
            if (best < 0 || g.Held && !gear[best].Held || g.Held == gear[best].Held && g.Amount > gear[best].Amount) best = i;
        }
        if (best < 0) return -1;
        held = gear[best].Amount; max = gear[best].Max;
        if (!swaps) return held;
        int hd = gear[best].MineDamage;
        for (int i = 0; i < gear.Count; i++)
        {
            var g = gear[i];
            if (i == best || g.Role != GearRole.Pick && g.Role != GearRole.MiningWeapon || g.Amount <= 0 || g.Slot < 0 || g.Slot >= mainEnd) continue;
            spare += hd > 0 && g.MineDamage > 0 && g.MineDamage < hd ? (int)Math.Floor(g.Amount * (double)g.MineDamage / hd) : g.Amount;
        }
        return held + spare;
    }

    // K4 (H5): a step with max_s ends 'done' when that many seconds passed since it started (Goal.startTime: a fight's time
    // counts too) — the words of the observation say how much is short, so the next step knows at once
    public static string MaxSecondsText(int maxSeconds, long got, int count)
        => $"최대 {maxSeconds}초가 지나 이 단계를 끝냄(확보 {got}/{count}, 모자람 {Math.Max(0, count - got)})";
    // K1 (H5): the step's 'by' of a K3 step (제작 쪽이 끼우는 채집 단계)
    public const string ByCraftK3 = "craft-K3";
}

// K6 (H5, handrule-design 제작 쪽 K6): the read of the nearest remembered way to an item, one plan per tick. The wiring
// (AIBrain.GatherWays.cs: BeginRememberedWay / StepRememberedWay) gives the remembered ores nearest first with their vein;
// this hands out the next one to plan and takes the plan's result — as the trip's own candidates do (AIBrain.Candidates.
// Gather.cs RememberedOresSteps): nearest first, a vein closed only by a plan that found a way, at most MaxTries plans.
// Result: the found way that costs least (Walk + Walls × WallTiles; ties: fewer hits), or Found false with the plans' reasons.
// Begin picks the candidates (an ore behind an explosive wall with no way round, or with a way not found from about here or a far
// walk's stop in the member's failure memory, is passed over — the latter kept to be said); EndOf says what a plan's end notes.
public enum CraftWayEnd { NotePlanNone, Explosive, Found, Leg }
public sealed class RememberedWayJob
{
    public const int MaxTries = 3;
    public struct Cand { public int X, Y, Vein; public string Seen; }
    // an ore passed over for the failure memory: its place, what blocked it, how long ago
    public struct Skip { public int X, Y; public string Why, Ago; public bool Trip; }   // Trip: a far walk's stop, not a way not found
    readonly List<Cand> _cands; int _next; readonly HashSet<int> _veinDone = new HashSet<int>(); readonly List<string> _why = new List<string>();
    readonly float _wallTiles;
    public readonly GatherWayFact Result = new GatherWayFact();
    public bool Done { get; private set; }
    public string Key = "";            // the wiring's cache key (member, item, the body's 8×8 cell)
    public RememberedWayJob(List<Cand> nearestFirst, int durability, float wallTiles = 1f, List<Skip> skipped = null)
    {
        _cands = nearestFirst ?? new List<Cand>(); Result.Durability = durability; _wallTiles = wallTiles;
        if (_cands.Count == 0)
        {
            Done = true;
            if (skipped != null && skipped.Count > 0) Result.Why = SkippedWords(skipped);
            else Result.Why = "기억한 광석 없음";
        }
    }
    // the words of a read with every ore passed over for the failure memory: all ways not found — '모두 길 없음'; a far walk's stop
    // among them — '모두 갈 수 없음' with the two counts (a stop is no proof of no way). The ores in the explosive table are not counted
    // (their explosive wall is said in its own fact)
    public static string SkippedWords(List<Skip> skipped)
    {
        var s = skipped[0]; int trips = 0; foreach (var k in skipped) if (k.Trip) trips++;
        string near = $"가장 가까운 ({s.X},{s.Y}): {s.Why}, {s.Ago}";
        return trips == 0 ? $"기억한 광석 {skipped.Count}곳 모두 길 없음({near})"
            : $"기억한 광석 {skipped.Count}곳 모두 갈 수 없음(길 못 찾음 {skipped.Count - trips}곳, 먼 길 구간 이동 멈춤 {trips}곳; {near})";
    }
    // the read's candidates, nearest first: an ore in the explosive table (explosiveOut) passed over; one with a live record of the
    // member's failure memory (planNone: the record, null none) passed over and kept in skipped (nearest first)
    public static List<Cand> Begin(IList<Cand> nearestFirst, Func<int, int, bool> explosiveOut, Func<int, int, WayFail> planNone, long nowUnix, out List<Skip> skipped)
    {
        var l = new List<Cand>(); skipped = new List<Skip>();
        if (nearestFirst == null) return l;
        foreach (var c in nearestFirst)
        {
            if (explosiveOut != null && explosiveOut(c.X, c.Y)) continue;
            var rec = planNone?.Invoke(c.X, c.Y);
            if (rec != null) { skipped.Add(new Skip { X = c.X, Y = c.Y, Why = rec.Ev.Blocks != "" ? rec.Ev.Blocks : WayNotes.Say(rec.Reason), Ago = Ago(rec.LastUnix, nowUnix), Trip = rec.Reason == WayReason.TripStop }); continue; }
            l.Add(c);
        }
        return l;
    }
    // what a plan's end notes: no way (no plan, a pocket's first leg) — a way not found; a way only through an explosive wall with no way
    // round — the read's own explosive table; else a whole way found, or a first leg (neither)
    public static CraftWayEnd EndOf(WayPlanSays says, bool explosiveNoRound)
        => says == WayPlanSays.None ? CraftWayEnd.NotePlanNone : explosiveNoRound ? CraftWayEnd.Explosive : says == WayPlanSays.Found ? CraftWayEnd.Found : CraftWayEnd.Leg;
    static string Ago(long unix, long now) { long s = Math.Max(0, now - unix); return s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전"; }
    // a finished job (a cached result): Done at once
    public RememberedWayJob(GatherWayFact cached) { _cands = new List<Cand>(); Result = cached; Done = true; }
    // the next ore to plan (false: done — the tries are used up or no ore is left)
    public bool Next(out Cand c)
    {
        c = default;
        if (Done) return false;
        while (_next < _cands.Count && Result.Tried < MaxTries)
        {
            var x = _cands[_next++];
            if (x.Vein >= 0 && _veinDone.Contains(x.Vein)) continue;
            c = x; return true;
        }
        Finish(); return false;
    }
    // the plan of the ore Next gave: found (walk, walls, hits) or not (why)
    public void Feed(Cand c, bool found, int walk, int walls, int hits, string why, BaseWallCount baseWalls = default)
    {
        if (Done) return;
        Result.Tried++;
        if (found)
        {
            if (c.Vein >= 0) _veinDone.Add(c.Vein);
            float cost = walk + walls * _wallTiles;
            if (!Result.Found || cost < Result.Cost || cost == Result.Cost && hits < Result.Hits)
            {
                Result.Found = true; Result.TileX = c.X; Result.TileY = c.Y; Result.Walk = walk; Result.Walls = walls; Result.Hits = hits; Result.Cost = cost; Result.SeenAgo = c.Seen ?? "";
                Result.BaseWalls = baseWalls.Placed; Result.BaseAnyWalls = baseWalls.Any; Result.BasePlanWalls = baseWalls.Plan; Result.BaseWallBy = baseWalls.By;   // 기지벽: 고른 길의 값
            }
        }
        else if (!string.IsNullOrEmpty(why) && _why.Count < 3) _why.Add($"({c.X},{c.Y}) {why}");
        if (Result.Tried >= MaxTries) Finish();
    }
    void Finish() { Done = true; if (!Result.Found && Result.Why == "") Result.Why = _why.Count > 0 ? string.Join(" / ", _why) : "길을 찾은 기억한 광석 없음"; }
}

// One record of the hand rules (written by the wiring as a Player.log line and a scene event "hand" / "hand_out"):
// Q1 / Q1-hold / Q2 answers when an answer or a line of that key changed; Out: a trip's end.
public sealed class HandRecord
{
    public bool Out;                   // SCRIPT-HAND-OUT (a trip ended)
    public string Q = "", Key = "", Ans = "", Line = "", Was = "-";
    public readonly List<KeyValuePair<string, string>> Facts = new List<KeyValuePair<string, string>>();
    public void Add(string k, string v) => Facts.Add(new KeyValuePair<string, string>(k, string.IsNullOrEmpty(v) ? "-" : v.Replace(' ', '_')));
    public void Add(string k, float v) => Add(k, AIGatherHand.F(v));
    public void Add(string k, int v) => Add(k, v.ToString(CultureInfo.InvariantCulture));
    public string Get(string k) { foreach (var kv in Facts) if (kv.Key == k) return kv.Value; return null; }
    public string Text()
    {
        var sb = new StringBuilder();
        if (Out)
        {
            sb.Append("SCRIPT-HAND-OUT q=").Append(Q).Append(" key=").Append(Key);
            foreach (var kv in Facts) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
            return sb.ToString();
        }
        sb.Append("SCRIPT-HAND q=").Append(Q).Append(" key=").Append(Key).Append(" ans=").Append(Ans).Append(" line=").Append(Line).Append(" was=").Append(Was).Append(" facts{");
        for (int i = 0; i < Facts.Count; i++) { if (i > 0) sb.Append(' '); sb.Append(Facts[i].Key).Append('=').Append(Facts[i].Value); }
        return sb.Append('}').ToString();
    }
}

public sealed partial class GatherScriptState
{
    // the hand rules' own state — private, one field
    sealed class HandState
    {
        public bool HpLow;
        // the put-off clock (2-3): its start (moved on by the time the script was away and by off-ore time), the start as it was
        // (the record's 'defer'), the last goal item since, the most goal items since the start (have-fix: item by item), the items got, the line that started it
        public float DeferAt = -1f, DeferRaw = -1f, GainAt = -1f, RemAt = -1f; public GoalHave Max = new GoalHave(); public int Got; public string By = "";
        // the request upward of lines 1 · 4 (2-4): one per bundle
        public float AskAt = -1f; public bool AskSent; public string AskText = "";
        public string AskTail = AskTailOf();
        // the trip (a Q1 'yes' taken): its key, start, goal count then, walls, the line it was taken by; its end
        public string TripKey = "", TripLine = "-", TripEnd = ""; public float TripAt, TripEndAt; public int TripWalls; public GoalHave TripHave = new GoalHave();   // TripHave: the goal items at its commit, item by item (have-fix)
        public string YesKey = "", YesLine = "-"; public int YesWalls;
        public readonly Dictionary<string, string> Last = new Dictionary<string, string>(StringComparer.Ordinal);   // key → "ans line" last recorded
        public readonly List<HandRecord> Out = new List<HandRecord>();
        public readonly SortedDictionary<string, int> Q1Yes = new SortedDictionary<string, int>(StringComparer.Ordinal), Q1No = new SortedDictionary<string, int>(StringComparer.Ordinal);
        public int Q2Yes, Q2No, OffWalls;
        public string EndWhy;          // K5: a K3 step ends here (lines 1 · 4 · bw); the wiring takes it
        // H3 (Q2): an off-ore target running since OffSince (-1 none); the seconds of off-ore work so far (taken out of the clocks)
        public float OffSince = -1f, OffLast;
        public float YesAt = -1f;      // the look whose Q1 said yes (NextDest 3)
        public string LetGoRun = "";   // 검수 I2: the run key of a trip the hand rules let go while it ran — R5 does not keep it going (HandLetGo)
        public NewGround Ng;           // this look's nearest new ground on foot (A1; NextDest 4)
        public string NoLine = "";     // the line of the last Q1 'no' ("" after a 'yes'): HandPutOff reads line 3 only (검수 review-have 고치면 좋음 1)
    }
    HandState _hand = new HandState();

    // the wiring's reads (nothing without the hand rules: the lists stay empty)
    // dev-04 분석 6: Q1 put the remembered targets off by line 3 (new ground on foot within Q1NewTiles: the script explores) and
    // no trip is set or held (the put-off clock runs) — the build makes the exploration's dig choices then as with no
    // remembered target (AIBrain.GatherHandPutOff; never without the hand rules). 검수 review-have 고치면 좋음 1: not after line 1
    // (the pick lacks the hits — digging spends it) or line 4 (health low, waiting to heal — no digging into new ground)
    public bool HandPutOff => _hand.DeferAt >= 0f && _hand.TripKey == "" && HeadKey == "" && _hand.NoLine == "3";
    public List<HandRecord> TakeHandRecords() { var l = new List<HandRecord>(_hand.Out); _hand.Out.Clear(); return l; }
    public string TakeHandEnd() { string w = _hand.EndWhy; _hand.EndWhy = null; return w; }
    public string HandStatsText()
    {
        var h = _hand; var by = new List<string>();
        foreach (string l in new[] { "1", "2", "4", "C", "3b", "3", "5" }) { h.Q1Yes.TryGetValue(l, out int y); h.Q1No.TryGetValue(l, out int n); if (y + n > 0) by.Add($"{l}:{y}/{n}"); }
        int ys = 0, ns = 0; foreach (var v in h.Q1Yes.Values) ys += v; foreach (var v in h.Q1No.Values) ns += v;
        return $"hand q1 yes {ys} no {ns} by line({string.Join(" ", by)}), q2 yes {h.Q2Yes} no {h.Q2No}, offore walls {h.OffWalls}";
    }

    static int HitsOf(GatherRow r) => r.Hits >= 0 ? r.Hits : r.Walls * 2;
    internal static string AskTailOf() => "캐는 도구 교체·회복 같은 준비가 필요하면 계획을 바꿔 주기 바람";

    // At the head of a look (before LastDecisionAt moves): the time the script was away does not count on the put-off clock
    void HandAway(GatherFacts f, GatherScriptParams P)
    {
        var h = _hand; float now = f.Now;
        // H3 (F5): an off-ore target's seconds come out of the clocks; the no-progress watch that sees it leaves only that ore out
        // (no self-recovery step, no PreferDig); an off-ore commit that is gone ends its account
        if (h.OffSince >= 0f)
        {
            bool away = _has && (_away || now - LastDecisionAt > P.AwaySeconds);
            if (CommitCat != CatOffOre || away) OffStop(away ? LastDecisionAt : now);
            else
            {
                OffAccount(now);
                if (f.WatchStalled && now - LastStepAt >= P.StallSeconds && now - CommitAt >= P.MinHoldSeconds)
                { Defer(CommitKey, now + P.StallExcludeSeconds, DeferKind.OffOreStall, "진척 없음(목표 밖 광석)"); ClearCommit(); OffStop(now); }
            }
        }
        if (!_has || !(_away || now - LastDecisionAt > P.AwaySeconds)) return;
        float d = Math.Max(0f, now - LastDecisionAt);
        if (h.DeferAt >= 0f) { h.DeferAt += d; if (h.GainAt >= 0f) h.GainAt += d; }
        if (h.AskAt >= 0f) h.AskAt += d;
    }

    // NoteEnd: the trip's end (its next look writes SCRIPT-HAND-OUT with what was gained)
    void HandEnd(string key, string cat, int status, float now)
    {
        var h = _hand;
        if (cat == CatOffOre) { if (status == 0) h.OffWalls++; OffStop(now); return; }   // H3: done — counted, nothing else (no _doneKey, no failure count); failed — NoteEnd leaves the ore out
        if (h.TripKey == "" || key != h.TripKey || h.TripEnd != "") return;
        h.TripEnd = status == 0 ? "done" : status == 1 ? "fail" : "left"; h.TripEndAt = now;
    }

    void TripOut(GatherFacts f)
    {
        var h = _hand;
        var rec = new HandRecord { Out = true, Q = "Q1", Key = h.TripKey };
        rec.Add("end", h.TripEnd); rec.Add("took", (h.TripEndAt - h.TripAt).ToString("0.0", CultureInfo.InvariantCulture) + "s");
        rec.Add("gained", h.TripHave.RiseTo(f)); rec.Add("walls", h.TripWalls); rec.Add("line", h.TripLine);   // gained (have-fix): item by item (a material that left the set is no loss)
        h.Out.Add(rec);
        h.TripKey = ""; h.TripEnd = "";
    }

    float HandIdle(float now) { var h = _hand; return h.DeferAt < 0f ? -1f : now - Math.Max(h.DeferAt, h.GainAt); }

    void StartDefer(string line, GatherFacts f)
    {
        var h = _hand; if (h.DeferAt >= 0f) return;
        h.DeferAt = h.DeferRaw = f.Now; h.GainAt = -1f; h.Max = GoalHave.Of(f); h.Got = 0; h.By = line;
    }

    // Q1 of one look (2-2): after the goal's choices of the look are sorted, before G. remembered loses the targets of line 1
    // (a 'yes') or all of them (a 'no'); pickOut: the targets of line 1 (the exploration is not pulled to them: A5). own is
    // false after a trip was let go. Returns the words for the pick's reason.
    // 기지벽손 (line bw, 2026-11-15): a target whose way breaks a base's own walls is left out as line 1's (remembered, the choice,
    // pickOut); a trip held or resumed is let go by it; every target left out by 1 · bw → no (HandNo: said upward, a K3 step ends)
    string HandQ1(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, List<int> remembered, int nVisible, ref int resume, bool targetsOk, bool asks,
        Func<GatherRow, bool> usable, ref bool own, out HashSet<string> pickOut)
    {
        pickOut = null;
        var h = _hand; float now = f.Now; string note = "";
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        h.HpLow = hpFrac < P.Q1Hp || h.HpLow && hpFrac < P.Q1HpBack;
        // a goal item: only a count above the most since the put-off started (개정 3 확인 고치면 좋음 3: a count that fell —
        // stored, used — and rose again is no gain), item by item (have-fix: a material that stopped being short and left the
        // set is no loss — the next goal item counts at once)
        if (h.DeferAt >= 0f) { int up = h.Max.RiseOverMost(f); if (up > 0) { h.Got += up; h.GainAt = now; h.AskAt = -1f; } }
        // A1: every look (the running exploration's 'its gate was passed' is caught only at a call)
        var ng = NewGroundNear(rows, f, P, new ExploreAsk { Asks = asks, Usable = mr => usable((GatherRow)mr) });
        h.Ng = ng;
        if (h.LetGoRun != "" && f.RunningKey != h.LetGoRun) h.LetGoRun = "";   // the let-go trip no longer runs

        // ---- the trip: its start (the look that sees it run), its end
        bool tripRuns = own && CommitCat == CatTarget && CommitTier == "remembered";
        if (tripRuns && h.TripKey != CommitKey)
        {
            if (h.TripKey != "") { if (h.TripEnd == "") { h.TripEnd = "left"; h.TripEndAt = now; } TripOut(f); }
            h.TripKey = CommitKey; h.TripAt = CommitAt; h.TripHave = _commitHave; h.TripEnd = "";
            h.TripLine = h.YesKey == CommitKey ? h.YesLine : "-"; h.TripWalls = h.YesKey == CommitKey ? h.YesWalls : 0;
        }
        if (h.TripKey != "" && h.TripEnd == "" && !tripRuns && HeadKey != h.TripKey) { h.TripEnd = "left"; h.TripEndAt = now; }
        if (h.TripKey != "" && h.TripEnd != "") TripOut(f);
        // a trip that went on MinHoldSeconds: the put-off clock and the request bundle start over (3b's own 'yes' only then)
        if (tripRuns && now - CommitAt >= P.MinHoldSeconds) { h.DeferAt = -1f; h.AskAt = -1f; }

        // ---- a trip held and running: 1 · 2 · 4 again on its own row (R6-하던채집계속)
        if (tripRuns)
        {
            int ci = -1; for (int i = 0; i < rows.Count; i++) if (rows[i].ExKey == CommitKey && TargetKind(rows[i].Kind)) { ci = i; break; }
            if (ci >= 0)
            {
                var a = HandAsk(rows, ci, f, P, true, remembered.Count + 1, ng, "Q1-hold", hpFrac);
                if (!a.Yes)
                {
                    string key = CommitKey;
                    h.LetGoRun = CommitRunKey;   // 검수 I2: R5 waits instead of 'continue' while this still runs
                    HeadKey = ""; ClearCommit(); own = false;
                    if (h.TripKey == key && h.TripEnd == "") { h.TripEnd = "left"; h.TripEndAt = now; TripOut(f); }
                    HandNo(a, rows[ci], f, P, remembered.Count + 1, hpFrac);
                    note = $" [손 규칙: 가던 원정({key})을 놓음 — 줄 {a.Line}]";
                }
            }
            if (own) return note;   // the trip goes on: the other targets are not asked about
        }

        // 검수 I1: a trip stopped by eating / a retreat comes back as its resume row (R6-하던채집재개) — a remembered target's is
        // looked at again like a trip held (1 · 2 · 4); a 'no' does not resume it, lets the trip go and starts the clock / the bundle
        if (resume >= 0 && targetsOk && nVisible == 0 && (rows[resume].Remembered || HeadKey != "" && rows[resume].ExKey == HeadKey))
        {
            var rr = rows[resume];
            var a = HandAsk(rows, resume, f, P, true, remembered.Count + 1, ng, "Q1-hold", hpFrac);
            if (!a.Yes)
            {
                string key = rr.ExKey ?? "";
                resume = -1; if (HeadKey == key) HeadKey = "";
                if (h.TripKey == key && h.TripEnd == "") { h.TripEnd = "left"; h.TripEndAt = now; TripOut(f); }
                HandNo(a, rr, f, P, remembered.Count + 1, hpFrac);
                note += $" [손 규칙: 멈췄던 원정({key})을 다시 잇지 않음 — 줄 {a.Line}]";
            }
        }
        if (remembered.Count > 0) h.RemAt = now;
        else if (h.DeferAt >= 0f && now - h.RemAt > P.Q1NoTargetSeconds) { h.DeferAt = -1f; h.AskAt = -1f; }
        if (!targetsOk || nVisible > 0 || resume >= 0 || remembered.Count == 0) return note;   // R6b is not reached this look
        int nAll = remembered.Count;

        // ---- the trip set out on (HeadKey) and not running now (a stop on the way): 1 · 2 · 4
        int head = -1; if (HeadKey != "") foreach (int i in remembered) if (rows[i].ExKey == HeadKey) head = i;
        var line1 = new HashSet<string>(StringComparer.Ordinal);
        foreach (int i in remembered) if (f.PickDur >= 0 && f.PickDur < HitsOf(rows[i]) && i != head) line1.Add(rows[i].ExKey ?? "");
        if (head >= 0)
        {
            var a = HandAsk(rows, head, f, P, true, nAll, ng, "Q1-hold", hpFrac);
            if (a.Yes)
            {
                remembered.RemoveAll(i => line1.Contains(rows[i].ExKey ?? ""));
                if (line1.Count > 0) pickOut = line1;
                return note + $" [손 규칙 Q1-hold 예: 줄 {a.Line}]";
            }
            HeadKey = "";
            if (f.PickDur >= 0 && f.PickDur < HitsOf(rows[head])) line1.Add(rows[head].ExKey ?? "");
            note += $" [손 규칙: 가던 원정({rows[head].ExKey})을 놓음 — 줄 {a.Line}]";
        }

        // ---- no trip: the cheapest target that line 1 does not hold (ties: fewer hits)
        var order = new List<int>(remembered);
        order.Sort((x, y) => { int c = CostOf(rows[x], P).CompareTo(CostOf(rows[y], P)); if (c != 0) return c; c = HitsOf(rows[x]).CompareTo(HitsOf(rows[y])); return c != 0 ? c : x.CompareTo(y); });
        int target = -1; foreach (int i in order) if (!line1.Contains(rows[i].ExKey ?? "")) { target = i; break; }
        if (target < 0) target = order[0];
        var ans = HandAsk(rows, target, f, P, false, nAll, ng, "Q1", hpFrac);
        if (ans.Yes)
        {
            remembered.RemoveAll(i => line1.Contains(rows[i].ExKey ?? ""));
            h.YesKey = rows[target].ExKey ?? ""; h.YesLine = ans.Line; h.YesAt = now; h.YesWalls = rows[target].Walls; h.AskAt = -1f; h.NoLine = "";
        }
        else
        {
            remembered.Clear();
            HandNo(ans, rows[target], f, P, nAll, hpFrac);
        }
        if (line1.Count > 0) pickOut = line1;
        return note + $" [손 규칙 Q1 {(ans.Yes ? "예" : "아니오")}: 줄 {ans.Line}{(line1.Count > 0 ? $", 캐는 도구 내구로 뺀 대상 {line1.Count}개" : "")}]";
    }

    void HandNo(HandAnswer a, GatherRow r, GatherFacts f, GatherScriptParams P, int n, float hpFrac)
    {
        var h = _hand; float now = f.Now;
        StartDefer(a.Line, f); h.NoLine = a.Line;
        if (a.Line != "1" && a.Line != "4") return;
        string fact = a.Line == "1"
            ? $"기억한 목표 대상 {n}곳: 캐는 도구 내구 {f.PickDur} < 칠 횟수 {HitsOf(r)}이라 원정 안 감(가장 싼 원정 비용 {CostOf(r, P):F0}칸)"
            : $"기억한 목표 대상 {n}곳: 체력 {f.Hp}/{f.MaxHp}({P.Q1Hp * 100:F0}% 아래, {P.Q1HpBack * 100:F0}%까지 회복을 기다림)이고 가장 싼 원정 비용 {CostOf(r, P):F0}칸(>{P.Q1NearCost:F0})이라 원정 안 감";
        if (h.AskAt < 0f) { h.AskAt = now; h.AskSent = false; }
        h.AskText = fact;
        h.AskTail = AskTailOf();
        if (f.FromAbove && h.EndWhy == null) h.EndWhy = "채집 손 규칙(위에서 정한 단계): " + fact + " — 이 단계를 여기서 끝냄";
    }

    // Q1 of one target, recorded when its answer or line changed
    HandAnswer HandAsk(IList<GatherRow> rows, int i, GatherFacts f, GatherScriptParams P, bool held, int n, NewGround ng, string q, float hpFrac)
    {
        var h = _hand; var r = rows[i]; float now = f.Now;
        float idle = HandIdle(now);
        var facts = new GatherQ1Facts { PickDur = f.PickDur, Hits = HitsOf(r), Cost = CostOf(r, P), HpFrac = hpFrac, HpLow = h.HpLow, Held = held, Idle = idle,
            WalkNew = ng.Found ? ng.GateSteps : -1f, DigNew = -1f, BaseWalls = r.BaseWalls };   // 기지벽손: line bw reads it
        var a = AIGatherHand.Q1Rule(facts, P, f.FromAbove);
        string key = r.ExKey ?? "", was = h.Last.TryGetValue(q + "|" + key, out var w) ? w : null, now2 = (a.Yes ? "yes" : "no") + " " + a.Line;
        if (was != now2)
        {
            h.Last[q + "|" + key] = now2;
            (a.Yes ? h.Q1Yes : h.Q1No)[a.Line] = ((a.Yes ? h.Q1Yes : h.Q1No).TryGetValue(a.Line, out int c) ? c : 0) + 1;
            var rec = new HandRecord { Q = q, Key = key, Ans = a.Yes ? "yes" : "no", Line = a.Line, Was = was == null ? "-" : was.Substring(0, was.IndexOf(' ')) };
            rec.Add("n", n); rec.Add("cost", CostOf(r, P)); rec.Add("walk", r.Walk >= 0 ? r.Walk.ToString(CultureInfo.InvariantCulture) : "-"); rec.Add("walls", r.Walls); rec.Add("hits", HitsOf(r));
            rec.Add("seen", r.Seen);
            rec.Add(AIBaseWalls.FactKey, AIBaseWalls.Text(r.BaseWalls)); rec.Add(AIBaseWalls.AnyKey, AIBaseWalls.Text(r.BaseAnyWalls)); rec.Add(AIBaseWalls.PlanKey, AIBaseWalls.Text(r.BasePlanWalls)); rec.Add(AIBaseWalls.ByKey, r.BaseWallBy);   // 기지벽 (basewall-20261114): 기록. 기지벽손(2026-11-15): Q1 줄 bw가 bwall(BaseWalls)을 읽음
            rec.Add("pick", f.PickDur); rec.Add("spare", f.PickSpare);
            string rec2 = ng.Found ? (ng.Running ? "돌고있음" : ng.Row >= 0 && ng.Row < rows.Count ? rows[ng.Row].Rec : "") : "";
            rec.Add("new", ng.Found ? "gate" + AIGatherHand.F(ng.GateSteps) : "-"); rec.Add("path", ng.Found ? ng.Path.ToString(CultureInfo.InvariantCulture) : "-");
            rec.Add("cell", ng.Found && ng.HasCell ? AIGatherHand.F(ng.CellLine) : "-"); rec.Add("gateMan", ng.Found ? ng.GateMan.ToString(CultureInfo.InvariantCulture) : "-"); rec.Add("rec", rec2);
            rec.Add("dig", "-");
            rec.Add("hp", f.Hp + "/" + f.MaxHp); rec.Add("careful", Careful ? 1 : 0); rec.Add("hunger", f.Hunger); rec.Add("bag", f.BagEmpty);
            rec.Add("defer", h.DeferRaw >= 0f && h.DeferAt >= 0f ? now - h.DeferRaw : 0f); rec.Add("idle", Math.Max(0f, idle)); rec.Add("got", h.DeferAt >= 0f ? h.Got : 0); rec.Add("by", h.DeferAt >= 0f ? h.By : "-");
            rec.Add("have", f.GoalCount); rec.Add("left", f.GoalLeft); rec.Add("aimed", f.AimedEnemy >= 0f ? AIGatherHand.F(f.AimedEnemy) : "-"); rec.Add("downs", f.Downs);
            rec.Add("held", held ? 1 : 0); rec.Add("above", f.FromAbove ? 1 : 0);
            if (!string.IsNullOrEmpty(f.HandMore)) rec.Facts.Add(new KeyValuePair<string, string>("more", f.HandMore.Replace(' ', '_')));
            h.Out.Add(rec);
        }
        return a;
    }

    // Decide: the request upward of lines 1 · 4 (2-4) — once per bundle, HandAskSeconds after it started with no goal item,
    // through the same gate as R5 (MayAskUpward). With nothing to pick (R5 asks anyway) the fact goes with that request.
    void HandDecide(GatherPick pick, GatherFacts f, GatherScriptParams P, bool askedNow)
    {
        var h = _hand; float now = f.Now;
        bool due = h.AskAt >= 0f && !h.AskSent && now - h.AskAt >= P.HandAskSeconds;
        if (askedNow)
        {
            if (h.AskAt >= 0f && !h.AskSent) { h.AskSent = true; pick.HandAskChanged = true; pick.HandAskAt = h.AskAt; }
            return;
        }
        if (!due || !MayAskUpward(f, P)) return;
        pick.HasPendingReplan = true; pick.PrevReplanAt = LastReplanAt; pick.PrevReplans = Replans;
        h.AskSent = true; pick.HandAskChanged = true; pick.HandAskAt = h.AskAt;
        pick.Replan = true; LastReplanAt = now; Replans++;
        pick.ReplanReason = $"채집 스크립트 손 규칙: {h.AskText}. {now - h.AskAt:F0}초 동안 목표 물건을 얻지 못함 — {h.AskTail}. 스크립트는 그동안 '{pick.Rule}'(으)로 계속 움직임.";
    }
    // ================= Q2 (H3, handrule-design 3장): an ore outside the goal on the way — rule R6o =================
    public const string CatOffOre = "offore";

    // The seconds an off-ore target ran since the last account come out of the clocks (F5): the progress clock, the clock of
    // 'no goal item nor new cell' (_gainAt), the put-off clock and its request bundle, the head's clock (A4 HoldHeadClock).
    // WastedSeconds never sees them (the progress clock moved with them).
    void OffAccount(float upTo)
    {
        var h = _hand; if (h.OffSince < 0f) return;
        float d = upTo - h.OffLast; if (d <= 0f) return;
        h.OffLast = upTo;
        _gainAt += d; _progressAt += d;
        if (h.DeferAt >= 0f) { h.DeferAt += d; if (h.GainAt >= 0f) h.GainAt += d; }
        if (h.AskAt >= 0f) h.AskAt += d;
        HoldHeadClock(d);
    }
    void OffStop(float upTo) { OffAccount(upTo); _hand.OffSince = -1f; }

    // where the body goes next (3-2 NextDest): the target that runs, the trip's target, the trip Q1 said yes to this look,
    // the held head's end or the nearest new ground on foot, the cheapest visible goal target — or none (a walk there and back)
    bool NextDest(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, List<int> visible, bool targetRuns, out float dx, out float dy, out string kind)
    {
        var h = _hand; dx = 0f; dy = 0f; kind = "-";
        if (targetRuns && KeyTile(f.RunningKey, out dx, out dy)) { if (f.RunAt) { dx = f.RunX; dy = f.RunY; } kind = "target"; return true; }   // rootfast 뿌리 남은 결함 하2 (rootfix3): a root group goes on from its root now (GatherFacts.RunAt, as R6a's Detour)
        if (HeadKey != "" && KeyTile(HeadKey, out dx, out dy)) { kind = "head"; return true; }
        if (h.YesAt == f.Now && h.YesKey != "" && KeyTile(h.YesKey, out dx, out dy)) { kind = "trip"; return true; }
        if (HeadOn) { dx = HeadX; dy = HeadY; kind = "way"; return true; }
        if (h.Ng.Found) { dx = h.Ng.HasCell ? h.Ng.FX : h.Ng.GateX; dy = h.Ng.HasCell ? h.Ng.FY : h.Ng.GateY; kind = "new"; return true; }
        int v = -1; foreach (int i in visible) if (rows[i].HasPos && (v < 0 || CostOf(rows[i], P) < CostOf(rows[v], P))) v = i;
        if (v >= 0) { dx = rows[v].X; dy = rows[v].Y; kind = "visible"; return true; }
        return false;
    }

    // R6o: the off-ore mine that costs the fewest extra tiles (ties: an unfilled secondary goal's ore first, then the nearer), and
    // Q2 on it. where: "target" (a goal target runs: only MinStart after it began and with more than Q2LeftTiles left to it),
    // "explore" (an exploration runs, after its minimum hold), "new" (choosing anew: a visible goal target nearer than the ore
    // goes first). Returns the pick (R6o-목표밖광석) or null.
    GatherPick HandOffOre(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, List<int> visible, Func<GatherRow, bool> usable,
        Func<int, string, string, string, string, GatherPick> take, string where, string doing)
    {
        if (!f.HandQ2 || f.FromAbove || f.NoExplore) return null;   // K3: no Q2 at a step the upper side decided; no off-goal ore for non-explorable targets
        float now = f.Now;
        bool targetRuns = where == "target";
        if (targetRuns)
        {
            if (now - CommitAt < P.Q2StartSeconds || !KeyTile(f.RunningKey, out float tx, out float ty)) return null;
            if (f.RunAt) { tx = f.RunX; ty = f.RunY; }   // rootfast 뿌리 남은 결함 하2 (rootfix3): what is left to a root group is to its root now, not to its first member (the key), as R6a's Detour
            if (Tiles(f.X, f.Y, tx, ty) <= P.Q2LeftTiles) return null;
        }
        bool hasDest = NextDest(rows, f, P, visible, targetRuns, out float dx, out float dy, out string dkind);
        int best = -1; float be = float.MaxValue, bd = float.MaxValue;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!r.OffOre || r.Kind != "mine" || r.Explosive || !r.HasPos || !usable(r)) continue;
            float d1 = Tiles(f.X, f.Y, r.X, r.Y);
            float extra = hasDest ? d1 + Tiles(r.X, r.Y, dx, dy) - Tiles(f.X, f.Y, dx, dy) : 2f * d1;
            bool better = best < 0 || extra < be - 0.01f || Math.Abs(extra - be) <= 0.01f && (r.Side && !rows[best].Side || r.Side == rows[best].Side && d1 < bd);
            if (better) { best = i; be = extra; bd = d1; }
        }
        if (best < 0) return null;
        if (where == "new") foreach (int i in visible) if (rows[i].Dist < bd) return null;   // the goal first
        var o = rows[best];
        var q = new GatherQ2Facts { BagEmpty = f.BagEmpty, GoalMissing = f.GoalMissing, AimedEnemy = f.AimedEnemy, HpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f, Extra = be, Walls = 0, OreSeen = o.OreSeen };
        var a = AIGatherHand.Q2Rule(q, P);
        Q2Record(o, a, f, P, be, bd, dkind, doing);
        if (!a.Yes) return null;
        var h = _hand; h.OffSince = now; h.OffLast = now;
        return take(best, "R6o-목표밖광석", $"목표 밖 광석 {(o.Item == "" ? "?" : o.Item)}{(o.Side ? "(보조 목표)" : "")} — 가는 길에 {be:F1}칸 더 걸음(한도 {AIGatherHand.Limit(o.OreSeen, P):F0}칸, 보이는 같은 광석 {o.OreSeen}개, 갈 곳 {dkind}), 가방 빈 칸 {f.BagEmpty}", CatOffOre, o.Side ? "offore-side" : "offore");
    }

    // R6o-챙기기계속: the off-ore mine that runs, while its bag / enemy / health lines still hold; else it is let go (no failure)
    GatherPick HandOffKeep(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, int cont, Func<int, string, string, string, string, GatherPick> take)
    {
        float now = f.Now;
        int i = -1; for (int k = 0; k < rows.Count; k++) if (rows[k].ExKey == CommitKey) { i = k; break; }
        var q = new GatherQ2Facts { BagEmpty = f.BagEmpty, GoalMissing = f.GoalMissing, AimedEnemy = f.AimedEnemy, HpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f, OreSeen = i >= 0 ? rows[i].OreSeen : 0 };
        var a = AIGatherHand.Q2Rule(q, P);
        if (a.Yes) return take(cont, "R6o-챙기기계속", $"목표 밖 광석({CommitKey})을 마저 캠", null, CommitTier);
        if (i >= 0) Q2Record(rows[i], a, f, P, 0f, 0f, "-", "R6o-챙기기계속");
        ClearCommit(); OffStop(now);
        return null;
    }

    void Q2Record(GatherRow o, HandAnswer a, GatherFacts f, GatherScriptParams P, float extra, float walk, string dest, string doing)
    {
        var h = _hand; string key = o.ExKey ?? "", now2 = (a.Yes ? "yes" : "no") + " " + a.Line;
        string was = h.Last.TryGetValue("Q2|" + key, out var w) ? w : null;
        if (was == now2) return;
        h.Last["Q2|" + key] = now2;
        if (a.Yes) h.Q2Yes++; else h.Q2No++;
        var rec = new HandRecord { Q = "Q2", Key = key, Ans = a.Yes ? "yes" : "no", Line = a.Line, Was = was == null ? "-" : was.Substring(0, was.IndexOf(' ')) };
        rec.Add("item", o.Item); rec.Add("side", o.Side ? 1 : 0); rec.Add("seen", o.OreSeen); rec.Add("walk", walk); rec.Add("extra", extra); rec.Add("limit", AIGatherHand.Limit(o.OreSeen, P));
        rec.Add("walls", 0); rec.Add("dest", dest); rec.Add("bag", f.BagEmpty); rec.Add("keep", Math.Max(P.Q2Bag, f.GoalMissing));
        rec.Add("aimed", f.AimedEnemy >= 0f ? AIGatherHand.F(f.AimedEnemy) : "-"); rec.Add("hp", f.Hp + "/" + f.MaxHp); rec.Add("pick", f.PickDur); rec.Add("doing", doing); rec.Add("have", f.GoalCount); rec.Add("left", f.GoalLeft);
        h.Out.Add(rec);
    }

    // 검수 I2: R5's "keep what runs" is not the trip the hand rules let go
    bool HandLetGo(string runningKey) => _hand.LetGoRun != "" && runningKey == _hand.LetGoRun;

    string HandNote() => _hand.AskAt >= 0f && _hand.AskText != "" ? " " + _hand.AskText + "." : "";
}
