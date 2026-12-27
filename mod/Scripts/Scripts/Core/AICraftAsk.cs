// AICraftAsk — the craft side's yes/no unit K1 '제련 기다리는 동안 뒤 단계 먼저 하기' (제작 Celeris 설계 2026-11-13 design.md 2장 ·
// 3-3 · 3-9; 구현 A). Unity-free (core-tests K1A). The caller (AIPlanner.CraftAsk.cs) gathers the facts of the take step it waits
// at; this file picks the later step to do first, screens the clear cases in code (never asked: NoteCode), and makes the question
// words — the simulation's P7b (k1/yn-harness.mjs render · summaryLine · yesFact · noFact · CRITERION) byte for byte, so the
// threshold tried there holds here (core-tests compare with bodies made by the simulation's own code, fixtures/craftask).
//
//   K1Params  the numbers of the question in one place (the user tunes them later with the simulation)
//   K1Row     one later step of the plan as the simulation's scene row (뒤단계[]) + what the game alone knows
//   K1Facts   the scene (k1 scenes.json 장면 꼴): 계기, 대상, 상황.나 · 제련 · 계획 · 가방
//   K1Later   the rows, counted in order on one bag (the simulation's 2-k1-build.mjs laterFacts)
//   K1Rule    the candidate and the code's screen: wait / do (code) / ask
//   K1Text    the P7b words
//   K1Json    the record's facts (scene form + 특징 + 출처) and the outcome lines
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// 수치 한곳 (사용자: 시뮬로 나중에 최적화) — every number of K1
public static class K1Params
{
    public const string QuestionId = "K1";                // the record's q (the scenes' q)
    public const float MinLeftSeconds = 30f;              // less processing left → wait (the simulation never saw less)
    public const float MinHpFrac = 0.5f;                  // health below this → wait
    public const int MaxEnemies = 0;                      // more enemies in view than this → wait
    public const float Ratio = 2.0f;                      // do it when left ≥ Ratio × round trip (known or guessed), else wait (임시 2.0)
    public const string CriterionJoin = " ";              // (not used by the game since 2026-11-13 손 규칙: the P7b words are kept for the simulation's check)
    public const float WalkTilesPerSecond = 4f;           // the round trip guess 2 × tiles ÷ 4 + 1 (the simulation's)
    public const float ShortStepSeconds = 1f;
    // 손 규칙 (사용자 결정 2026-11-13: 제작 쪽은 Celeris를 쓰지 않음) — a later step whose time the count does not know gets a guess
    // from the straight distance to its place (K1Guess): a farm step to the nearest own plot, a gather step to the nearest known source
    public const float FarmSecondsPerCount = 0f;          // + this × its count (임시 0: the walk alone)
    public const float GatherSecondsPerItem = 0f;         // + this × its count (임시 0: the walk alone)
    // K1 채집 어림 (2026-11-13): a gather's walk is the gather side's way cost (GatherWayFact: tiles walked + walls × WallTiles) to the
    // nearest remembered ore, read one plan per K1 tick (K1Ways); an ore in view: its straight tiles. The read is used this long, then read again
    public const float WayFreshSeconds = 20f;
    public const float WayStaleSeconds = 40f;             // 검수 G2: a result older than this (or read at another 8×8 cell) is not used — 'reading', wait
    public const float ReturnGraceSeconds = 60f;          // a step done first still running max(left at start, 30) + 60 s on → put back
    public const int MaxInterleavesPerTake = 3;           // steps done first per take (station + result + put)
    public const float TickSeconds = 2f;                  // the planner looks every 2 s
    public const float CacheSeconds = 20f;                // 검수 G3: the later steps' count and the order checks are used again this long (same take, round, plan, bag, tile)
    // the kinds that may be done first (design 3-3); explore is never (both label sets of the simulation said no)
    public static readonly string[] Kinds = { "craft", "equip", "unequip", "hold", "place", "drop", "give", "store", "gather", "farm" };
}

public sealed class K1Row
{
    // the scene row (뒤단계[]): null = 모름 / 해당 없음, as the simulation
    public string Step, Kind, Item;
    public bool? NeedsOutput, CanNow;
    public string Why = "", Place;
    public double? Dist, RoundTrip;
    public string Mats;                     // craft only
    public bool? Pick;                      // gather of an ore only
    public bool? RecipientSeen;             // give only (null: not known)
    public bool HasPick, HasRecipientSeen;  // the key is in the row (the simulation writes these keys only when it counted them)
    // the game's own (not in the words)
    public bool MadeBefore;                 // its item comes from an earlier later step (not doable before that one)
    public bool NothingToDo;                // a gather total already held
    public PlanStep Ref;                    // the plan step (null in the tests that read scenes)
    public double? Guess;                   // 손 규칙: the guessed round trip when RoundTrip is not known (K1Guess), else null
    public string Way; public double? WayCost;   // K1 채집 어림: a gather's way (K1Way.Seen | Found | None | Reading; null: not read) and its cost in tiles
}

// K1 채집 어림: what the planner knows of the way to a gather item (K1LaterWorld.Way)
public sealed class K1Way
{
    public const string Seen = "seen", Found = "found", None = "none", Reading = "reading";
    public string State = ""; public double? Cost; public string Label;
}

public sealed class K1Facts
{
    public string Trigger = "";             // 계기
    public string TargetStep; public int TargetNo;   // 대상 (null / 0: none)
    // 상황.나
    public string Name = "";
    public int? Hp, HpMax, Hunger, HungerAgeS, Downs5m, Enemies, EnemiesAgeS;
    public double? X, Y;
    // 상황.제련
    public string Station = "", Output = "";
    public int Left;                        // 남은초
    public int? Coming;
    public double? PerItemS;
    public int? TakeWantN; public string TakeWantText;   // a number, or "나온 것 전부", or both null (모름)
    public int? BagOutput;
    public int OthersPut;
    // 상황.계획
    public string StepNow, TakeStep;
    public bool? Tracked, HostOrder;
    public List<K1Row> Later;               // null: not known (the plan could not be followed)
    // 상황.가방
    public List<KeyValuePair<string, int>> Bag;   // null: not known; the order is the words' order
    public int? BagAgeS;

    public K1Row Target => TargetStep == null || Later == null ? null : Later.Find(r => r.Step == TargetStep);
}

// what the later steps are counted against (the caller fills it from the game; tests by hand)
public sealed class K1Recipe { public string Station = "";  public List<(string item, int need)> Mats = new List<(string, int)>(); public int? X, Y; }   // Station "손": by hand; X / Y: the nearest station that makes it (null: none known)
public sealed class K1LaterWorld
{
    public Dictionary<string, int> Bag;                       // null: not known
    public string Output = "", Station = "";
    public double? MeX, MeY;
    public Func<string, int, K1Recipe> Recipe = (item, n) => null;          // the recipe for n of the item (materials × n)
    public (int x, int y)? Base;
    public Func<string, (double dist, string label)?> NearestSource = item => null;   // a gather item's nearest known source (visible or remembered)
    public Func<PlanStep, (int x, int y)?> FarmAt = st => null;                       // a farm step's place (the nearest own plot)
    public Func<string, K1Way> Way = item => null;                                     // K1 채집 어림: a gather item's way (null: not read — the straight guess)
    public Func<string, (bool? seen, double? dist)> Recipient = who => (null, null);
    public Func<string, string> SmeltInput = output => null;
    public Func<PlanStep, bool> Total = st => st.CountIs == "total";       // count_is total (the game resolves the default)
    public Func<string, bool> Mines = _ => false;                          // the item is a mining tool (game data)
}

public static class K1Later
{
    static readonly Regex Xy = new Regex(@"(-?\d+),(-?\d+)", RegexOptions.CultureInvariant);
    static readonly Regex StationXy = new Regex(@"station:(\w+)@(-?\d+),(-?\d+)", RegexOptions.CultureInvariant);
    public static double R1(double x) => Math.Floor(x * 10 + 0.5) / 10;   // JavaScript Math.round(x * 10) / 10
    static (int x, int y)? XyOf(string s) { if (string.IsNullOrEmpty(s)) return null; var m = Xy.Match(s); if (!m.Success) return null; return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)); }

    // the simulation's laterFacts: the later steps (after the take) counted in order on one bag
    public static List<K1Row> Rows(IList<PlanStep> later, K1LaterWorld w)
    {
        if (later == null) return null;
        var rows = new List<K1Row>();
        var bag = w.Bag;
        Dictionary<string, int> left = bag == null ? null : new Dictionary<string, int>(bag, StringComparer.Ordinal);
        var made = new HashSet<string>(StringComparer.Ordinal);
        string O = w.Output ?? "";
        int Get(string it) => left != null && it != null && left.TryGetValue(it, out int n) ? n : 0;
        bool Has(string it, int n = 1) => left != null && Get(it) >= n;
        void Use(string it, int n) { if (left != null && it != null) left[it] = Get(it) - n; }
        void Gain(string it, int n) { if (left != null && it != null) left[it] = Get(it) + n; made.Add(it); }
        string InBag(string it) => made.Contains(it) && (bag == null || !bag.TryGetValue(it, out int b) || b < 1) ? "앞의 뒤 단계에서 만든 것이 가방에 있게 됨" : "가방에 있음";
        foreach (var s in later)
        {
            if (s == null) continue;
            var row = new K1Row { Step = s.Text, Kind = s.Do, Item = string.IsNullOrEmpty(s.Item) || s.Item == "null" ? null : s.Item, Ref = s };
            void Go((int x, int y)? pt, string label)
            {
                row.Place = label;
                if (pt.HasValue && w.MeX.HasValue && w.MeY.HasValue)
                {
                    double dx = pt.Value.x - w.MeX.Value, dy = pt.Value.y - w.MeY.Value;
                    row.Dist = R1(Math.Sqrt(dx * dx + dy * dy)); row.RoundTrip = R1(2 * row.Dist.Value / K1Params.WalkTilesPerSecond + K1Params.ShortStepSeconds);
                }
            }
            void Here(string label, double secs) { row.Place = label; row.Dist = 0; row.RoundTrip = secs; }
            if (left == null) { row.Why = "가방을 모름"; rows.Add(row); continue; }
            string item = row.Item;
            if (s.Do == "craft")
            {
                int n = Math.Max(1, s.Count);
                var rc = item == null ? null : w.Recipe(item, n);
                if (rc == null) row.Why = "레시피를 로그에서 못 찾음";
                else
                {
                    var mats = rc.Mats ?? new List<(string, int)>();
                    row.NeedsOutput = mats.Exists(m => m.item == O);
                    var shortL = mats.FindAll(m => !Has(m.item, m.need));
                    row.Mats = string.Join(", ", mats.ConvertAll(m => $"{m.item} {m.need}(가방 {Get(m.item)})"));
                    if (shortL.Count == 0) { row.CanNow = true; row.Why = "가방 재료로 됨"; foreach (var m in mats) Use(m.item, m.need); Gain(item, n); }
                    else { row.CanNow = false; row.Why = shortL.Exists(m => m.item == O) && shortL.Count == 1 ? $"결과물 {O}가 더 있어야 함" : "재료 부족: " + string.Join(", ", shortL.ConvertAll(m => $"{m.item} {Get(m.item)}/{m.need}")); }
                    if (rc.Station == "손") Here("손 제작", K1Params.ShortStepSeconds);
                    else
                    {
                        var ex = StationXy.Match(s.Text ?? "");
                        (int x, int y)? at = ex.Success ? (int.Parse(ex.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(ex.Groups[3].Value, CultureInfo.InvariantCulture))
                            : rc.X.HasValue && rc.Y.HasValue ? (rc.X.Value, rc.Y.Value) : ((int, int)?)null;
                        if (at.HasValue) Go(at, $"{rc.Station}@{at.Value.x},{at.Value.y}"); else row.Place = $"{rc.Station}(기억에 없음)";
                    }
                }
            }
            else if (s.Do == "equip" || s.Do == "hold" || s.Do == "unequip")
            {
                row.NeedsOutput = item == O;
                if (s.Do == "equip" && item == null) { row.CanNow = false; row.Why = "제 차례에 갈아입음"; }   // a whole gear set
                else if (Has(item)) { row.CanNow = true; row.Why = InBag(item); row.MadeBefore = row.Why != "가방에 있음"; Here("제자리", K1Params.ShortStepSeconds); }
                else { row.CanNow = false; row.Why = $"가방에 {item} 없음"; }
            }
            else if (s.Do == "give" || s.Do == "drop" || s.Do == "store")
            {
                int n = s.Do == "store" ? 1 : Math.Max(1, s.Count);
                row.NeedsOutput = item == O;
                // the result stored, or given with no count: the take's whole share — done now it would be a part (the simulation's)
                if (item == O && (s.Do == "store" || s.Count <= 0)) { row.CanNow = false; row.Why = $"결과물 {O}를 다 꺼낸 뒤의 단계(지금은 가방 {Get(item)}개뿐 — 하면 일부만)"; }
                else if (Has(item, n)) { row.CanNow = true; row.Why = InBag(item); row.MadeBefore = row.Why != "가방에 있음"; Use(item, s.Do == "store" ? Get(item) : n); }
                else { row.CanNow = false; row.Why = item == O ? $"결과물 {O}가 있어야 함" : $"가방에 {item} {Get(item)}/{n}"; }
                if (s.Do == "store") Go(XyOf(s.Where), s.Where ?? "상자");
                else if (s.Do == "drop") Here("제자리", K1Params.ShortStepSeconds);
                else
                {
                    string to = s.Where ?? "host";
                    var rp = w.Recipient(to);
                    row.Place = $"받는 사람 {to}";
                    if (rp.dist.HasValue) { row.Dist = rp.dist; row.RoundTrip = R1(2 * rp.dist.Value / K1Params.WalkTilesPerSecond + K1Params.ShortStepSeconds); }
                    row.HasRecipientSeen = true; row.RecipientSeen = rp.seen;
                }
            }
            else if (s.Do == "take") { row.NeedsOutput = false; row.CanNow = null; row.Why = "상자 안을 지금 아는지 로그로 확인 못 함"; Go(XyOf(s.Where), s.Where ?? "상자"); }
            else if (s.Do == "place")
            {
                row.NeedsOutput = item == O;
                if (Has(item)) { row.CanNow = true; row.Why = InBag(item); row.MadeBefore = row.Why != "가방에 있음"; Use(item, 1); }
                else { row.CanNow = false; row.Why = $"가방에 {item} 없음"; }
                if (s.Where == "base") Go(w.Base, "기지");
                else if (s.Where == "here" || Regex.IsMatch(s.Text ?? "", @"\bhere\b")) Here("제자리 곁", K1Params.ShortStepSeconds);
                else Go(XyOf(s.Where), s.Where ?? "?");
            }
            else if (s.Do == "gather")
            {
                int n = Math.Max(0, s.Count);
                row.NeedsOutput = item == O;
                if (w.Total(s) && n > 0 && Has(item, n)) { row.CanNow = true; row.Why = $"이미 {Get(item)}/{n} 있음(할 일 없음)"; row.NothingToDo = true; Here("제자리", 0); }
                else
                {
                    row.CanNow = true; row.Why = $"채집(가방 {Get(item)}/{(n > 0 ? n.ToString(CultureInfo.InvariantCulture) : "?")}) — 재료 조건 없음, 걸리는 시간 모름";
                    bool ore = item != null && item.EndsWith("Ore", StringComparison.Ordinal);
                    var near = item == null ? null : w.NearestSource(item);
                    if (near.HasValue && w.MeX.HasValue) { row.Place = near.Value.label; row.Dist = R1(near.Value.dist); }
                    var way = item == null ? null : w.Way(item);
                    if (way != null) { row.Way = way.State; row.WayCost = way.Cost; if (row.Place == null && !string.IsNullOrEmpty(way.Label)) row.Place = way.Label; }
                    if (ore) { row.HasPick = true; row.Pick = false; foreach (var kv in left) if (w.Mines(kv.Key) && kv.Value > 0) row.Pick = true; }
                }
            }
            else if (s.Do == "smelt")
            {
                row.NeedsOutput = false;
                if (s.Mode == "put")
                {
                    string raw = item == null ? null : w.SmeltInput(item); int n = Math.Max(1, s.Count);
                    if (raw != null && Has(raw, n)) { row.CanNow = true; row.Why = $"가방 {raw} {Get(raw)}개로 넣을 수 있음"; Use(raw, n); }
                    else { row.CanNow = false; row.Why = raw != null ? $"가방 {raw} {Get(raw)}/{n}" : "원료 모름"; }
                    Go(XyOf(s.Where), s.Where ?? "가공 시설");
                }
                else { row.CanNow = false; row.Why = s.Where == w.Station && item == O ? "같은 시설의 다른 꺼내기" : "다른 시설의 꺼내기(또 기다림)"; }
            }
            else if (s.Do == "home") { row.NeedsOutput = false; row.CanNow = true; row.Why = "기지로 감"; Go(w.Base, "기지"); }
            else if (s.Do == "farm")
            {
                row.NeedsOutput = false; row.CanNow = true; row.Why = "farm — 재료 조건 없음, 걸리는 시간 모름";
                var fp = w.FarmAt(s);
                if (fp.HasValue && w.MeX.HasValue && w.MeY.HasValue) { double dx = fp.Value.x - w.MeX.Value, dy = fp.Value.y - w.MeY.Value; row.Place = $"밭 {fp.Value.x},{fp.Value.y}"; row.Dist = R1(Math.Sqrt(dx * dx + dy * dy)); }
            }
            else { row.NeedsOutput = false; row.CanNow = true; row.Why = $"{s.Do} — 재료 조건 없음, 걸리는 시간 모름"; }
            if (!row.RoundTrip.HasValue) row.Guess = K1Guess.RoundTrip(row);
            rows.Add(row);
        }
        return rows;
    }
}

public enum K1Verdict { Wait, Do }

// 손 규칙의 어림 한 자리 (2026-11-13): the round trip of a later step whose time the count does not know — farm and gather only, from the
// straight distance to the place found (K1Later: the nearest own plot / the nearest known source). Nothing found → null (the screen
// waits). K1 채집 어림 (2026-11-13): a gather whose way was read (K1Row.Way) goes by the way's cost — the remembered way's tiles + walls
// (GatherWayFact) or an ore in view's straight tiles; still reading or no way → null (wait this tick); not read → the straight line.
public static class K1Guess
{
    public static double? RoundTrip(K1Row r)
    {
        if (r == null) return null;
        if (r.RoundTrip.HasValue) return r.RoundTrip;
        int n = Math.Max(0, r.Ref?.Count ?? 0);
        if (r.Kind == "gather" && r.Way != null)
        {
            if (r.CanNow != true || !r.WayCost.HasValue || r.Way != K1Way.Seen && r.Way != K1Way.Found) return null;
            return K1Later.R1(2 * r.WayCost.Value / K1Params.WalkTilesPerSecond + K1Params.ShortStepSeconds + K1Params.GatherSecondsPerItem * n);
        }
        if (!r.Dist.HasValue || r.CanNow != true) return null;
        double walk = 2 * r.Dist.Value / K1Params.WalkTilesPerSecond + K1Params.ShortStepSeconds;
        if (r.Kind == "gather") return K1Later.R1(walk + K1Params.GatherSecondsPerItem * n);
        if (r.Kind == "farm") return K1Later.R1(walk + K1Params.FarmSecondsPerCount * n);
        return null;   // a craft at a station not known, a store with no chest, a give whose recipient is not seen …
    }
}

// K1 채집 어림: the gather side's remembered-way read (RememberedWayJob, AIBrain.BeginRememberedWay / StepRememberedWay) for the later
// gather steps' ores, at most ONE plan per K1 tick (2 s): a read running goes on; else the first item with no result or an old one
// (WayFreshSeconds) begins (a cached or empty read is done at once, with no plan — the next item may begin in the same tick). The last
// finished result of an item is kept while it is read again; Version goes up with every finished read (the K1 cache signature).
// 검수 review-k3 G2: a result carries where (the body's 8×8 cell, the read's own cache key) and when it was read; read at another
// cell or more than WayStaleSeconds ago it is not handed out (Last → null: 'reading', K1 waits) — 600 s later at another furnace the
// old cost was used while the read ran again. Within the same cell and time the last result is kept while it is read again.
public sealed class K1Ways
{
    sealed class E { public RememberedWayJob Job; public string JobCell = ""; public GatherWayFact Last; public float At = -1f; public string Cell = ""; }
    readonly Dictionary<string, E> _e = new Dictionary<string, E>(StringComparer.Ordinal);
    public int Version { get; private set; }
    // cell / now: where the body is and the time now (null / < 0: not checked)
    public GatherWayFact Last(string item, string cell = null, float now = -1f)
    {
        if (item == null || !_e.TryGetValue(item, out var e) || e.Last == null) return null;
        if (cell != null && e.Cell != cell) return null;
        if (now >= 0f && now - e.At > K1Params.WayStaleSeconds) return null;
        return e.Last;
    }
    public bool Reading(string item) => item != null && _e.TryGetValue(item, out var e) && e.Job != null && !e.Job.Done;

    public void Tick(IList<string> items, float now, Func<string, RememberedWayJob> begin, Func<RememberedWayJob, bool> step, string cell = "")
    {
        cell = cell ?? "";
        foreach (var e in _e.Values) if (e.Job != null) { if (step(e.Job)) Finish(e, now); return; }
        if (items == null) return;
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it)) continue;
            if (_e.TryGetValue(it, out var e) && e.At >= 0f && now - e.At < K1Params.WayFreshSeconds && e.Cell == cell) continue;
            if (e == null) _e[it] = e = new E();
            e.Job = begin(it); e.JobCell = cell;
            if (e.Job == null) { e.Last = new GatherWayFact { Why = "읽지 못함" }; e.At = now; e.Cell = cell; Version++; continue; }
            if (e.Job.Done) { Finish(e, now); continue; }
            if (step(e.Job)) Finish(e, now);
            return;
        }
    }
    void Finish(E e, float now) { e.Last = e.Job.Result; e.Job = null; e.At = now; e.Cell = e.JobCell; Version++; }
    public void Clear() { _e.Clear(); }
    // the body's 8×8 cell as the read's cache key has it (AIBrain.BeginRememberedWay)
    public static string CellOf(double x, double z) => $"{(int)Math.Floor(x / 8.0)},{(int)Math.Floor(z / 8.0)}";
}

public sealed class K1Screen
{
    public K1Verdict Verdict;
    public string Why = "";
    public K1Row Cand;
    public string Screen => Verdict == K1Verdict.Do ? "code_yes" : "code_no";
}

public static class K1Rule
{
    public static bool IsOre(string item) => !string.IsNullOrEmpty(item) && item.EndsWith("Ore", StringComparison.Ordinal);

    // a step that may be done first: an allowed kind, doable now with the bag (not by an earlier later step's product), something to
    // do; a store not of the result, with a count and a chest named
    public static bool Allowed(K1Row r, string output)
    {
        if (r == null || r.CanNow != true || r.MadeBefore || r.NothingToDo || Array.IndexOf(K1Params.Kinds, r.Kind ?? "") < 0) return false;
        if (r.HasPick && r.Pick == false) return false;   // 검수 review-3 H1 (설계 3-3): an ore gather needs a pickaxe in the bag
        if (r.Kind == "store" && (r.Item == output || r.Ref != null && (r.Ref.Count <= 0 || string.IsNullOrEmpty(r.Ref.Where)))) return false;
        return true;
    }

    // the candidate: the first allowed later step that also passes ok (not put back before in this take, the order check)
    public static K1Row Pick(K1Facts f, Func<K1Row, bool> ok = null)
    {
        if (f?.Later == null) return null;
        foreach (var r in f.Later) if (Allowed(r, f.Output) && (ok == null || ok(r))) return r;
        return null;
    }

    // 검수 B2: the take's own facts — the station is the one the take works (the step may name none), never ""
    public static K1Facts Base(PlanStep take, string station, string output, float left, int round)
    {
        var f = new K1Facts
        {
            Station = !string.IsNullOrEmpty(station) ? station : take?.Where ?? "", Output = output ?? take?.Item ?? "", Left = (int)K1Fmt.JsRound(left),
            TakeWantN = take != null && take.Count > 0 ? take.Count : (int?)null, TakeWantText = take != null && take.Count > 0 ? null : "나온 것 전부",
            TakeStep = take?.Text, Tracked = true,
        };
        f.Trigger = K1Text.Trigger(round > 0, f.Left);
        return f;
    }

    // sets the facts' target (the words' X) to the candidate
    public static void Target(K1Facts f, K1Row cand)
    {
        if (cand == null) { f.TargetStep = null; f.TargetNo = 0; return; }
        f.TargetStep = cand.Step; f.TargetNo = f.Later.IndexOf(cand) + 1;
    }

    // the code's screen (사용자 결정): wait / do in code, or ask Celeris (round trip not known)
    public static K1Screen Screen(K1Facts f, K1Row cand)
    {
        var s = new K1Screen { Cand = cand, Verdict = K1Verdict.Wait };
        if (f.Left < K1Params.MinLeftSeconds) { s.Why = $"남은 {f.Left}초 < {K1Params.MinLeftSeconds:F0}초"; return s; }
        if (cand == null) { s.Why = f.Later == null ? "뒤 단계를 모름" : f.Later.Count == 0 ? "꺼내기 뒤 단계 없음" : "결과물 없이 지금 할 수 있는 뒤 단계 없음"; return s; }
        if ((f.Enemies ?? 0) > K1Params.MaxEnemies) { s.Why = $"보이는 적 {f.Enemies}"; return s; }
        if (f.Hp.HasValue && f.HpMax.HasValue && f.HpMax.Value > 0 && f.Hp.Value < K1Params.MinHpFrac * f.HpMax.Value) { s.Why = $"체력 {f.Hp}/{f.HpMax} < {K1Params.MinHpFrac * 100:F0}%"; return s; }
        // 손 규칙 (2026-11-13): the round trip known, else guessed (K1Guess); neither → wait (Celeris is not asked any more)
        double? rt = cand.RoundTrip ?? cand.Guess;
        if (!rt.HasValue) { s.Why = cand.Way == K1Way.Reading ? "왕복 시간 모름(채집 길 읽는 중)" : cand.Way == K1Way.None ? "왕복 시간 모름(그 원료로 가는 길 없음)" : "왕복 시간 모름(어림할 자리 없음)"; return s; }
        bool go = f.Left >= K1Params.Ratio * rt.Value;
        s.Verdict = go ? K1Verdict.Do : K1Verdict.Wait;
        s.Why = $"남은 {f.Left}초 {(go ? "≥" : "<")} {K1Fmt.Num(K1Params.Ratio)}×왕복{(cand.RoundTrip.HasValue ? "" : " 어림")} {K1Fmt.Num(rt.Value)}초"
            + (!cand.RoundTrip.HasValue && cand.WayCost.HasValue && (cand.Way == K1Way.Found || cand.Way == K1Way.Seen) ? $"({(cand.Way == K1Way.Seen ? "보이는 광맥 직선" : "길 비용")} {K1Fmt.Num(K1Later.R1(cand.WayCost.Value))})" : "");
        return s;
    }

    // the question's key: take (station + result + put) # round | candidate # its number — a new round (back from a step done
    // first, or put back) asks again
    public static string Key(string takeKey, int round, K1Row cand, int candNo)
        => $"K1|{takeKey}#{round}|{(cand == null ? "-" : cand.Step + "#" + candNo)}";


    // 검수 G4: what a count_is=more step still has to do after got of count (at least 1: it goes back as a step, not as done)
    public static int MoreLeft(int count, long got) => (int)Math.Max(1L, count - Math.Max(0L, got));
    // 검수 R3: an open wait ends — the take step still the step (its processing ended or its station went out of view) or another step
    public static string WaitEnd(bool stillTakeStep) => stillTakeStep ? "가공 끝" : "단계 바뀜";

    // a step done first runs too long: max(left at start, 30) + 60 s
    public static bool TooLong(float at, float leftAtStart, float now) => now - at > Math.Max(leftAtStart, K1Params.MinLeftSeconds) + K1Params.ReturnGraceSeconds;
}

// numbers as JavaScript's template strings write them
public static class K1Fmt
{
    public static string Num(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e15) return ((long)d).ToString(CultureInfo.InvariantCulture);
        return d.ToString("R", CultureInfo.InvariantCulture);
    }
    public static string Num(int d) => d.ToString(CultureInfo.InvariantCulture);
    public static string Num(double? d) => d.HasValue ? Num(d.Value) : "null";
    public static string Num(int? d) => d.HasValue ? d.Value.ToString(CultureInfo.InvariantCulture) : "null";
    public static long JsRound(double x) => (long)Math.Floor(x + 0.5);
}

// the simulation's P7b words (k1/yn-harness.mjs). Not used by the game since 2026-11-13 (손 규칙: Celeris is not asked); kept — with
// the fixture check K1A — so the simulation's words and the scene record stay comparable.
public static class K1Text
{
    public const string Head = "너는 Core Keeper(2D 탑뷰 채굴·생존 게임) 속 AI 캐릭터다. 걷기·넣기·꺼내기·제작 같은 몸 동작은 프로그램이 알아서 한다. 너는 아래 물음에 '한다/안 한다'만 정한다.";
    public const string Criterion = "판단 기준: 기다릴 시간이 다녀올 시간보다 넉넉히 길고 지금 할 수 있는 뒤 단계가 가까이 있으면 먼저 하고, 아니면 곁에서 기다린다.";
    public const string NoBase = "시설 곁에서 기다렸다가 결과물을 꺼낸 뒤 계획 차례대로 한다.";
    public const string YesNone = "기다리는 동안 계획의 뒤 단계를 먼저 하고, 돌아와서 결과물을 꺼낸다.";   // questions.json K1 yes (no X)
    public const string FirstTrigger = "꺼내기 단계에서 가공이 덜 끝나 시설 곁에서 기다리기 시작했다(남은 약 {0}초).";
    public const string AgainTrigger = "꺼내기 단계에서 남은 가공 시간이 약 {0}초다(시설 곁에서 기다리는 중).";
    public static string Trigger(bool again, int left) => string.Format(CultureInfo.InvariantCulture, again ? AgainTrigger : FirstTrigger, left);

    static string Cnt(int? n) => n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) + "개" : "모름";
    static string EunNeun(string w)
    {
        if (string.IsNullOrEmpty(w)) return "는";
        char c = w[w.Length - 1];
        return c >= 0xac00 && c <= 0xd7a3 && (c - 0xac00) % 28 != 0 ? "은" : "는";
    }

    public static string LaterLine(K1Row r, int i)
    {
        string can = r.CanNow == true ? "지금 할 수 있음" : r.CanNow == false ? "지금 못 함" : "지금 할 수 있는지 모름";
        string need = r.NeedsOutput == true ? "제련 결과물이 필요한 단계" : r.NeedsOutput == false ? "제련 결과물이 필요 없는 단계" : null;
        string where = r.Dist.HasValue && r.Dist.Value == 0 ? $"이동 없음(어림 {(r.RoundTrip.HasValue ? K1Fmt.Num(r.RoundTrip.Value) : "?")}초)"
            : r.Dist.HasValue ? $"{(!string.IsNullOrEmpty(r.Place) ? r.Place + "까지 " : "")}{K1Fmt.Num(r.Dist.Value)}칸{(r.RoundTrip.HasValue ? $"(다녀오는 데 어림 {K1Fmt.Num(r.RoundTrip.Value)}초)" : "(걸리는 시간 모름)")}"
            : !string.IsNullOrEmpty(r.Place) ? $"{r.Place}(거리 모름)" : "자리·거리 모름";
        var parts = new List<string>();
        if (need != null) parts.Add(need);
        parts.Add($"{can}({r.Why})"); parts.Add(where);
        if (!string.IsNullOrEmpty(r.Mats)) parts.Add("재료 " + r.Mats);
        if (r.Pick.HasValue) parts.Add($"곡괭이 {(r.Pick.Value ? "있음" : "없음")}");
        if (r.RecipientSeen.HasValue) parts.Add($"받는 사람 {(r.RecipientSeen.Value ? "보임" : "안 보임")}");
        return $"{i + 1}. {r.Step} — {string.Join(" · ", parts)}";
    }

    public static string Render(K1Facts f)
    {
        var L = new List<string> { Head, $"방금 일어난 일: {f.Trigger}" };
        string want = f.TakeWantN.HasValue ? f.TakeWantN.Value.ToString(CultureInfo.InvariantCulture) + "개" : !string.IsNullOrEmpty(f.TakeWantText) ? f.TakeWantText : "모름";
        L.Add($"가공: {f.Station}에서 {f.Output}{(f.Coming.HasValue ? " " + f.Coming.Value.ToString(CultureInfo.InvariantCulture) + "개가" : "이(가)")} 더 나오는 중, 다 나오기까지 남은 약 {f.Left}초{(f.PerItemS.HasValue && f.PerItemS.Value != 0 ? $"(1개 약 {K1Fmt.Num(f.PerItemS.Value)}초)" : "")}. 지금 단계는 이 시설에서 {f.Output}를 {want} 꺼내는 단계다. 지금 가방의 {f.Output}: {Cnt(f.BagOutput)}."
            + (f.OthersPut != 0 ? $" 다른 멤버가 최근 5분 안에 이 시설에 원료 {f.OthersPut}개를 넣었다." : ""));
        if (f.Later == null) L.Add($"계획: 지금 {(string.IsNullOrEmpty(f.StepNow) ? "?" : f.StepNow)}단계. 꺼내기 뒤 단계는 기록이 어긋나 모름.");
        else if (f.Later.Count == 0) L.Add($"계획: 지금 {f.StepNow}단계(꺼내기). 계획에 꺼내기 뒤 단계가 없다.");
        else
        {
            L.Add($"계획: 지금 {f.StepNow}단계(꺼내기). 꺼내기 뒤 단계 {f.Later.Count}개(앞 단계부터 차례로 한 가방에서 셈):");
            for (int i = 0; i < f.Later.Count; i++) L.Add("- " + LaterLine(f.Later[i], i));
        }
        if (f.HostOrder == true) L.Add("이 계획은 호스트의 지시를 따르는 계획이다.");
        L.Add($"나: 체력 {Opt(f.Hp)}/{Opt(f.HpMax)}, 배고픔 {Opt(f.Hunger)}(0~100, 25 미만이면 불이익). 최근 5분 쓰러짐 {Opt(f.Downs5m)}번. 보이는 적 {(f.Enemies.HasValue ? f.Enemies.Value + "마리" : "모름")}{(f.EnemiesAgeS.HasValue ? $"({f.EnemiesAgeS.Value}초 전 보고 기준)" : "")}.");
        if (f.Bag != null)
        {
            var b = new List<string>();
            foreach (var kv in f.Bag) if (kv.Value > 0) b.Add($"{kv.Key} {kv.Value}");
            L.Add($"가방({K1Fmt.Num(f.BagAgeS)}초 전 기록에 그 뒤 넣기·꺼내기·끝난 단계를 더한 어림): {(b.Count == 0 ? "빔" : string.Join(", ", b))}.");
        }
        return string.Join("\n", L);
    }
    static string Opt(int? n) => n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) : "모름";

    // the question's X: the target, else the next later step, else none
    public static string X(K1Facts f) => f.TargetStep ?? (f.Later != null && f.Later.Count > 0 ? f.Later[0].Step : null);
    public static string Question(K1Facts f) { string x = X(f); return x != null ? $"지금 가공이 끝나길 기다리는 동안 계획의 뒤 단계 '{x}'를 먼저 하러 갈 것인가?" : "지금 가공이 끝나길 기다리는 동안 계획의 뒤 단계를 먼저 하러 갈 것인가?"; }
    public static string Yes(K1Facts f) { string x = X(f); return x != null ? $"뒤 단계 '{x}'를 먼저 하고, 돌아와서 결과물을 꺼낸다." : YesNone; }

    public static string YesFact(K1Facts f)
    {
        var c = f.Target;
        if (c != null)
        {
            string go = c.Dist.HasValue && c.Dist.Value == 0 ? $"이동 없이 어림 {K1Fmt.Num(c.RoundTrip)}초"
                : c.Dist.HasValue ? $"{(!string.IsNullOrEmpty(c.Place) ? c.Place : "그 자리")}까지 {K1Fmt.Num(c.Dist.Value)}칸, 다녀오는 데 어림 {(c.RoundTrip.HasValue ? K1Fmt.Num(c.RoundTrip.Value) + "초" : "모름")}"
                : "그 단계의 거리·걸리는 시간 모름";
            return $"그렇게 하면: {go}(남은 가공 약 {f.Left}초). {(c.NeedsOutput == true ? $"그 단계도 {f.Output}를 쓰지만 지금 가방의 것으로 된다." : $"그 단계에는 {f.Output}가 필요 없다.")} 그동안 다 나온 결과물은 시설 출력 칸에 남는다.";
        }
        var r0 = f.Later != null && f.Later.Count > 0 ? f.Later[0] : null;
        if (r0 != null) return $"그렇게 하면: 결과물 없이 지금 할 수 있는 뒤 단계가 없다(바로 다음 '{r0.Step}'{EunNeun(r0.Step)} {r0.Why}).";
        return "그렇게 하면: 계획에 꺼내기 뒤 단계가 없어 할 일이 없다.";
    }

    public static string NoFact(K1Facts f)
    {
        int k = f.Later == null ? 0 : f.Later.FindAll(r => r.CanNow == true).Count;
        return $"그렇게 하면: 시설 곁에서 약 {f.Left}초 기다린 뒤 바로 꺼낸다.{(f.Later != null && f.Later.Count > 0 ? (k > 0 ? $" 지금 할 수 있는 뒤 단계 {k}개는 꺼낸 뒤에 한다." : " 뒤 단계는 꺼낸 뒤 차례대로 한다.") : "")}";
    }

    public static string Summary(K1Facts f)
    {
        var c = f.Target; var r0 = f.Later != null && f.Later.Count > 0 ? f.Later[0] : null; var p = new List<string>();
        p.Add($"남은 가공 약 {f.Left}초");
        p.Add(f.Later == null ? "뒤 단계 모름" : $"꺼내기 뒤 단계 {f.Later.Count}개");
        if (c != null) p.Add($"결과물 없이 지금 할 수 있는 뒤 단계: '{c.Step}'({f.Later.IndexOf(c) + 1}번째{(c.Dist.HasValue ? $", {K1Fmt.Num(c.Dist.Value)}칸" : "")}{(c.RoundTrip.HasValue ? $", 다녀오기 어림 {K1Fmt.Num(c.RoundTrip.Value)}초 → 남는 시간 약 {K1Fmt.JsRound(f.Left - c.RoundTrip.Value)}초" : ", 걸리는 시간 모름")})");
        else if (f.Later != null && f.Later.Count > 0) p.Add("결과물 없이 지금 할 수 있는 뒤 단계 없음");
        if (r0 != null) p.Add($"바로 다음 단계는 결과물이 {(r0.NeedsOutput == true ? "필요함" : r0.NeedsOutput == false ? "필요 없음" : "필요한지 모름")}");
        p.Add($"체력 {(f.Hp.HasValue && f.HpMax.HasValue && f.HpMax.Value != 0 ? K1Fmt.JsRound(100.0 * f.Hp.Value / f.HpMax.Value) + "%" : "모름")}");
        p.Add($"보이는 적 {(f.Enemies.HasValue ? f.Enemies.Value.ToString(CultureInfo.InvariantCulture) : "모름")}");
        return "코드가 셈한 요약: " + string.Join("; ", p) + ".";
    }

    // the P7b text for the common caller (persona none: K1 was measured without one)
    public static AIYesNoText Text(K1Facts f) => new AIYesNoText
    {
        Situation = Render(f), Question = Question(f), Yes = Yes(f), No = NoBase, YesFact = YesFact(f), NoFact = NoFact(f),
        Summary = Summary(f), Criterion = Criterion, CriterionJoin = K1Params.CriterionJoin,
    };
}

// the record (yesno JSONL facts: k1 scenes.json 장면 꼴 + 특징 + 출처) and the outcome lines (Note)
public static class K1Json
{
    static void S(StringBuilder sb, string s) { if (s == null) sb.Append("null"); else AIYesNoBody.Q(sb, s); }
    static void B(StringBuilder sb, bool? b) => sb.Append(b.HasValue ? (b.Value ? "true" : "false") : "null");
    static void N(StringBuilder sb, double? d) => sb.Append(d.HasValue ? K1Fmt.Num(d.Value) : "null");
    static void K(StringBuilder sb, string k) { AIYesNoBody.Q(sb, k); sb.Append(':'); }

    public static void Row(StringBuilder sb, K1Row r)
    {
        sb.Append('{');
        K(sb, "단계"); S(sb, r.Step); sb.Append(','); K(sb, "종류"); S(sb, r.Kind); sb.Append(','); K(sb, "대상물"); S(sb, r.Item); sb.Append(',');
        K(sb, "결과물필요"); B(sb, r.NeedsOutput); sb.Append(','); K(sb, "지금가능"); B(sb, r.CanNow); sb.Append(','); K(sb, "까닭"); S(sb, r.Why ?? ""); sb.Append(',');
        K(sb, "자리"); S(sb, r.Place); sb.Append(','); K(sb, "거리칸"); N(sb, r.Dist); sb.Append(','); K(sb, "예상초"); N(sb, r.RoundTrip);
        if (r.Mats != null) { sb.Append(','); K(sb, "재료"); S(sb, r.Mats); }
        if (r.HasPick) { sb.Append(','); K(sb, "곡괭이"); B(sb, r.Pick); }
        if (r.HasRecipientSeen) { sb.Append(','); K(sb, "받는사람보임"); B(sb, r.RecipientSeen); }
        if (r.Guess.HasValue && !r.RoundTrip.HasValue) { sb.Append(','); K(sb, "어림초"); N(sb, r.Guess); }
        if (r.Way != null) { sb.Append(','); K(sb, "길"); S(sb, r.Way); sb.Append(','); K(sb, "길비용"); N(sb, r.WayCost.HasValue ? K1Later.R1(r.WayCost.Value) : (double?)null); }
        sb.Append('}');
    }

    // the scene (scenes.json form) with 특징 and 출처 (src: already-written JSON members, e.g. "\"판\":\"game\",…")
    public static string Facts(K1Facts f, K1Screen sc, string src)
    {
        var sb = new StringBuilder(2048);
        sb.Append('{'); K(sb, "q"); S(sb, K1Params.QuestionId); sb.Append(','); K(sb, "계기"); S(sb, f.Trigger); sb.Append(',');
        K(sb, "대상"); sb.Append('{'); K(sb, "단계"); S(sb, f.TargetStep); sb.Append(','); K(sb, "순번"); sb.Append(f.TargetStep == null ? "null" : f.TargetNo.ToString(CultureInfo.InvariantCulture)); sb.Append(',');
        K(sb, "글"); S(sb, f.TargetStep != null ? $"뒤 단계 '{f.TargetStep}'" : f.Later == null ? "뒤 단계를 모름(계획 추적 어긋남)" : f.Later.Count > 0 ? "결과물 없이 지금 할 수 있는 뒤 단계 없음" : "꺼내기 뒤 단계 없음"); sb.Append("},");
        K(sb, "상황"); sb.Append('{');
        K(sb, "나"); sb.Append('{'); K(sb, "이름"); S(sb, f.Name); sb.Append(','); K(sb, "체력"); N(sb, f.Hp); sb.Append(','); K(sb, "최대체력"); N(sb, f.HpMax); sb.Append(',');
        K(sb, "배고픔"); N(sb, f.Hunger); sb.Append(','); K(sb, "배고픔몇초전"); N(sb, f.HungerAgeS); sb.Append(','); K(sb, "최근5분쓰러짐"); N(sb, f.Downs5m); sb.Append(',');
        K(sb, "보이는적"); N(sb, f.Enemies); sb.Append(','); K(sb, "보이는적몇초전"); N(sb, f.EnemiesAgeS); sb.Append(',');
        K(sb, "자리"); if (f.X.HasValue && f.Y.HasValue) { sb.Append('{'); K(sb, "x"); N(sb, K1Later.R1(f.X.Value)); sb.Append(','); K(sb, "y"); N(sb, K1Later.R1(f.Y.Value)); sb.Append('}'); } else sb.Append("null");
        sb.Append("},");
        K(sb, "제련"); sb.Append('{'); K(sb, "시설"); S(sb, f.Station); sb.Append(','); K(sb, "결과물"); S(sb, f.Output); sb.Append(','); K(sb, "남은초"); N(sb, f.Left); sb.Append(',');
        K(sb, "더나올개수"); N(sb, f.Coming); sb.Append(','); K(sb, "개당초"); N(sb, f.PerItemS); sb.Append(',');
        K(sb, "꺼내기단계가원하는수"); if (f.TakeWantN.HasValue) N(sb, f.TakeWantN); else S(sb, f.TakeWantText); sb.Append(',');
        K(sb, "가방결과물"); N(sb, f.BagOutput); sb.Append(','); K(sb, "다른멤버가5분안에넣음"); N(sb, f.OthersPut); sb.Append("},");
        K(sb, "계획"); sb.Append('{'); K(sb, "지금단계"); S(sb, f.StepNow); sb.Append(','); K(sb, "꺼내기단계"); S(sb, f.TakeStep); sb.Append(',');
        K(sb, "추적맞음"); B(sb, f.Tracked); sb.Append(','); K(sb, "호스트지시따름"); B(sb, f.HostOrder); sb.Append(','); K(sb, "뒤단계");
        if (f.Later == null) sb.Append("null"); else { sb.Append('['); for (int i = 0; i < f.Later.Count; i++) { if (i > 0) sb.Append(','); Row(sb, f.Later[i]); } sb.Append(']'); }
        sb.Append("},");
        K(sb, "가방"); if (f.Bag == null) sb.Append("null"); else { sb.Append('{'); bool first = true; foreach (var kv in f.Bag) { if (!first) sb.Append(','); first = false; K(sb, kv.Key); sb.Append(kv.Value.ToString(CultureInfo.InvariantCulture)); } sb.Append('}'); }
        sb.Append(','); K(sb, "가방몇초전"); N(sb, f.BagAgeS); sb.Append("},");
        K(sb, "특징"); Features(sb, f); sb.Append(',');
        K(sb, "출처"); sb.Append('{'); K(sb, "판"); S(sb, "game"); if (sc != null) { sb.Append(','); K(sb, "거름"); S(sb, sc.Screen); sb.Append(','); K(sb, "왜"); S(sb, sc.Why); }
        if (!string.IsNullOrEmpty(src)) sb.Append(',').Append(src);
        sb.Append("}}");
        return sb.ToString();
    }

    // k1 features.json, the names the game can count (branchAsked left out; bagAgeS 0; reportAgeS null)
    public static void Features(StringBuilder sb, K1Facts f)
    {
        var c = f.Target; var r0 = f.Later != null && f.Later.Count > 0 ? f.Later[0] : null;
        var L = f.Later;
        var kv = new List<(string, string)>
        {
            ("remainS", K1Fmt.Num(f.Left)), ("comingN", K1Fmt.Num(f.Coming)), ("perItemS", K1Fmt.Num(f.PerItemS)), ("takeWantN", K1Fmt.Num(f.TakeWantN)),
            ("bagOutput", K1Fmt.Num(f.BagOutput)), ("planTracked", Bs(f.Tracked)),
            ("laterSteps", L == null ? "null" : K1Fmt.Num(L.Count)), ("laterNeedOutput", L == null ? "null" : K1Fmt.Num(L.FindAll(r => r.NeedsOutput == true).Count)),
            ("nextNeedsOutput", r0 == null ? "null" : Bs(r0.NeedsOutput)), ("nextDoableNow", r0 == null ? "null" : Bs(r0.CanNow)),
            ("doableLater", L == null ? "null" : K1Fmt.Num(L.FindAll(r => r.CanNow == true).Count)), ("doableUnknown", L == null ? "null" : K1Fmt.Num(L.FindAll(r => r.CanNow == null).Count)),
            ("candExists", L == null ? "null" : Bs(c != null)), ("candKind", c == null ? "null" : AIYesNoBody.Q(c.Kind)), ("candIndex", c == null ? "null" : K1Fmt.Num(L.IndexOf(c) + 1)),
            ("candDist", c == null ? "null" : K1Fmt.Num(c.Dist)), ("candRoundTripS", c == null ? "null" : K1Fmt.Num(c.RoundTrip)),
            ("candSlackS", c?.RoundTrip == null ? "null" : K1Fmt.Num(K1Later.R1(f.Left - c.RoundTrip.Value))), ("candNeedsOutput", c == null ? "null" : Bs(c.NeedsOutput)),
            ("hostOrder", Bs(f.HostOrder)), ("othersPutRecent", K1Fmt.Num(f.OthersPut)),
            ("hp", K1Fmt.Num(f.Hp)), ("hpMax", K1Fmt.Num(f.HpMax)), ("hpFrac", f.Hp.HasValue && f.HpMax.HasValue && f.HpMax.Value > 0 ? K1Fmt.Num(Math.Round((double)f.Hp.Value / f.HpMax.Value, 3)) : "null"),
            ("hunger", K1Fmt.Num(f.Hunger)), ("hungerLow", f.Hunger.HasValue ? Bs(f.Hunger.Value < 25) : "null"),
            ("enemiesInView", K1Fmt.Num(f.Enemies)), ("enemiesAgeS", K1Fmt.Num(f.EnemiesAgeS)), ("downs5m", K1Fmt.Num(f.Downs5m)), ("bagAgeS", K1Fmt.Num(f.BagAgeS)), ("reportAgeS", "null"),
        };
        sb.Append('{');
        for (int i = 0; i < kv.Count; i++) { if (i > 0) sb.Append(','); K(sb, kv[i].Item1); sb.Append(kv[i].Item2); }
        sb.Append('}');
    }
    static string Bs(bool? b) => b.HasValue ? (b.Value ? "true" : "false") : "null";

    // Note: a step done first ended. end: done | blocked | budget | set | hold | stop | stale; procEnd: 끼운 동안 | 돌아와서 | 모름
    public static string Outcome(string step, string end, float secs, string why, string procEnd, float? leftAtBack)
    {
        var sb = new StringBuilder("{");
        K(sb, "고른것"); S(sb, "예"); sb.Append(','); K(sb, "끼운단계"); S(sb, step); sb.Append(','); K(sb, "끝"); S(sb, end); sb.Append(',');
        K(sb, "끼운초"); N(sb, K1Later.R1(secs)); sb.Append(','); K(sb, "가공끝"); S(sb, procEnd); sb.Append(','); K(sb, "돌아와남은초"); N(sb, leftAtBack.HasValue ? K1Later.R1(leftAtBack.Value) : (double?)null);
        if (!string.IsNullOrEmpty(why)) { sb.Append(','); K(sb, "까닭"); S(sb, why); }
        sb.Append('}');
        return sb.ToString();
    }

    // Note: a wait decision's end (the take went on: 가공 끝 | 단계 바뀜 | 끼움)
    public static string WaitOutcome(float waited, string end)
    {
        var sb = new StringBuilder("{");
        K(sb, "고른것"); S(sb, "아니오"); sb.Append(','); K(sb, "끼운단계"); sb.Append("null,"); K(sb, "기다린초"); N(sb, K1Later.R1(waited)); sb.Append(','); K(sb, "끝"); S(sb, end);
        sb.Append('}');
        return sb.ToString();
    }
}
