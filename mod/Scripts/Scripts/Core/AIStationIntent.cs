// AIStationIntent — 시설 계획 겹침: the base crafting stations each member's plan has taken, as a small board, and the filter an
// answer's station steps go through before it is set. Unity-free (core-tests SI); the game side is AIPlanner.StationIntent.cs.
//  - A target: a craft or place step of a crafting station (AIPlaceGoal.IsCraftStation: no pot, chest, repair table, statue) meant for
//    a shared base. A craft pairs with the nearest later place of the same kind; a pair whose place is outside every base or a shape,
//    and a craft whose result a later step gives, stores or drops, is not a target. A craft with no place is for the main base.
//  - The board (StationPlanBoard): one row per member — its plan's (or its host goal's) station items from the step now: making,
//    placing, made (crafted in this plan, in the bag, no place after it) and placed (put down by this plan; kept until the board shows
//    the station there, at most PlacedKeepMs). A row not put again for RowTtlMs is not read, unless its member is held.
//  - Filter: for each target kind and base, (a) the idle stations of that kind in that base the report did not show, and (b) the
//    other members' items of that kind in that base (whether the report showed them or not); one station counted once. The pair's
//    counts go down by that many; a step at 0 is taken out. Only answers of the upper LLM (source llm:) are filtered.
//  - The words go into last_answer_rejected once the answer's fate is known (Note: with the steps really set), the fact keys stay
//    until the fact is gone (Forget), and station_taken is queued at most CallsPerWindow times in CallWindowSec.
using System;
using System.Collections.Generic;
using System.Text;

public static class StationIntentParams
{
    public const long RowTtlMs = 10_000;        // a row older than this is not read (a held member's row is)
    public const long PlacedKeepMs = 10_000;    // a placed item stays until the board shows its station, at most this long
    public const long RefreshMs = 1_000;        // the row is built again at least this often (its PutMs moves on)
    public const double CallWindowSec = 300; public const int CallsPerWindow = 2;
    public const int TileNear = 2;              // a placed record and a board station this close are the same station
    public const string Trigger = "station_taken";
    public const string OffSwitch = "stationintent.off";   // AIPlayers/<this> turns it off
    public const string Making = "만들기", Placing = "놓기", Made = "만든 것", Placed = "놓았음", WaitingPlace = "배치 대기";
}

public sealed class StationPlanItem
{
    public string Kind = "", BaseId = "", BaseLabel = "";   // BaseLabel: "" the main base, else "전초기지 tile:x,y"
    public string State = "";
    public int StepIndex = -1, StepTotal;
    public int Count = 1;                                   // how many of the station the step makes or places (placed: 1)
    public bool Claim = true;                               // true: counts against other members' plans; false: shared for reference only
    public bool HasTile; public int X, Y;
}
public sealed class StationPlanRow
{
    public string Member = "", Source = "";
    public long PutMs;
    public readonly List<StationPlanItem> Items = new List<StationPlanItem>();
}
public sealed class StationPlanBoard
{
    readonly Dictionary<string, StationPlanRow> _rows = new Dictionary<string, StationPlanRow>(StringComparer.Ordinal);
    public IEnumerable<StationPlanRow> Rows => _rows.Values;
    public int Count => _rows.Count;
    public StationPlanRow Row(string member) => member != null && _rows.TryGetValue(member, out var r) ? r : null;
    public void Put(StationPlanRow r) { if (r != null && !string.IsNullOrEmpty(r.Member)) _rows[r.Member] = r; }
    public void Remove(string member) { if (member != null) _rows.Remove(member); }
    public void Clear() => _rows.Clear();
    public static bool Live(StationPlanRow r, long nowMs, Func<string, bool> held) => r != null && (nowMs - r.PutMs <= StationIntentParams.RowTtlMs || held != null && held(r.Member));
    // the other members' rows that are read now (ordered by name)
    public List<StationPlanRow> Others(string me, long nowMs, Func<string, bool> held)
    {
        var l = new List<StationPlanRow>();
        foreach (var r in _rows.Values) if (r.Member != me && r.Items.Count > 0 && Live(r, nowMs, held)) l.Add(r);
        l.Sort((a, b) => string.CompareOrdinal(a.Member, b.Member));
        return l;
    }
    // a claim key's fact (member#kind#base) is still on the board
    public bool HasClaim(string member, string kind, string baseId, long nowMs, Func<string, bool> held)
    {
        var r = Row(member);
        if (!Live(r, nowMs, held)) return false;
        foreach (var it in r.Items) if (it.Claim && it.Kind == kind && it.BaseId == baseId) return true;
        return false;
    }
}

public sealed class SiBase { public string Id = "", Label = ""; }
public sealed class SiDeferred { public string Kind = ""; public bool Claim; }
public sealed class SiTarget { public string Kind = "", BaseId = "", BaseLabel = ""; public int Craft = -1, Place = -1; }
public sealed class SiPlaced
{
    public string Kind = "", BaseId = "", BaseLabel = "", Source = ""; public int StepIndex = -1, X, Y; public long AtMs;
    public readonly HashSet<string> Before = new HashSet<string>(StringComparer.Ordinal);   // the board's stations of the kind near it when it was placed
}

// what Filter reads (the game side fills it)
public sealed class SiInput
{
    public string Me = "", Source = ""; public long NowMs;
    public Func<string, string> StationKind;            // a step's item → the station kind name, or null (not a crafting station)
    public Func<PlanStep, SiBase> PlaceBase;            // a place step's base, or null (outside every base, a shape)
    public SiBase Main = new SiBase();
    public Func<string, ICollection<string>> Shown;     // the report's station keys of a kind (null: no snapshot)
    public Func<string, IList<BoardStation>> NowOfKind; // the board's stations of a kind now
    public Func<int, int, string> BaseIdAt;             // the base a tile is in (null: none)
    public StationPlanBoard Board; public Func<string, bool> Held;
}

// one kind in one base that took steps out (or cut their counts)
public sealed class SiHit
{
    public string Kind = "", BaseId = "", BaseLabel = "";
    public int N;                                                     // counted: new idle stations + other members' items, one per station
    public readonly List<StepRefFact> Removed = new List<StepRefFact>();   // the steps taken out, as given
    public readonly List<SiReduced> Reduced = new List<SiReduced>();  // the steps cut, each with the count it was cut to
    public readonly List<string> NewAt = new List<string>();          // (a) "@1,-10, Grok이 놓음"
    public readonly List<string> Claims = new List<string>();         // (b) "만듦·Claude 가방"
    public readonly List<string> ClaimMembers = new List<string>();
    public readonly List<string> Keys = new List<string>();
    public int FirstIndex = int.MaxValue;                             // the first step index of the kind in the plan as given
    public bool Used;
}
/// <summary>A station step cut: the step as it was then and the count it was cut to.</summary>
public sealed class SiReduced
{
    public StepRefFact Step { get; }
    public int To { get; }

    public SiReduced(StepRefFact step, int to) { Step = step ?? StepRefFact.None; To = to; }

    // "'place Furnace 2'를 1개로"
    public string Text => $"'{Step.Text}'{StationIntentRules.Reul(Step.Text)} {To}개로";
}

public sealed class SiHitSnap
{
    public IReadOnlyList<StepRefFact> Removed { get; }
    public IReadOnlyList<SiReduced> Reduced { get; }
    public bool HasNewOnBoard { get; }
    public IReadOnlyList<string> ClaimMembers { get; }

    public SiHitSnap(
        IReadOnlyList<StepRefFact> removed,
        IReadOnlyList<SiReduced> reduced,
        bool hasNewOnBoard,
        IReadOnlyList<string> claimMembers)
    {
        Removed = StepRefFact.Copy(removed);
        Reduced = EventLists.Of(reduced, null);
        HasNewOnBoard = hasNewOnBoard;
        ClaimMembers = EventLists.Strings(claimMembers);
    }
}

public sealed class SiEventSnap : IEventPayload
{
    private static readonly IReadOnlyList<SiHitSnap> EmptyHits = Array.AsReadOnly(new SiHitSnap[0]);

    public bool AllDropped { get; }
    public IReadOnlyList<SiHitSnap> Hits { get; }

    public SiEventSnap(bool allDropped, IReadOnlyList<SiHitSnap> hits)
    {
        AllDropped = allDropped;
        if (hits == null || hits.Count == 0)
        {
            Hits = EmptyHits;
        }
        else
        {
            var arr = new SiHitSnap[hits.Count];
            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                arr[i] = h == null
                    ? new SiHitSnap(null, null, false, null)
                    : new SiHitSnap(h.Removed, h.Reduced, h.HasNewOnBoard, h.ClaimMembers);
            }
            Hits = Array.AsReadOnly(arr);
        }
    }

    public static SiEventSnap From(SiPending p)
    {
        if (p == null) return new SiEventSnap(false, null);
        var hits = new SiHitSnap[p.Hits.Count];
        for (int i = 0; i < p.Hits.Count; i++)
        {
            var h = p.Hits[i];
            hits[i] = h == null
                ? new SiHitSnap(null, null, false, null)
                : new SiHitSnap(h.Removed, h.Reduced, h.NewAt.Count > 0, h.ClaimMembers);
        }
        return new SiEventSnap(p.AllDropped, hits);
    }
}

public sealed class SiPending
{
    public string Source = ""; public bool AllDropped;
    public string Original = "";                                      // the plan as given
    public readonly List<SiHit> Hits = new List<SiHit>();
    public readonly Dictionary<string, int> Credit = new Dictionary<string, int>(StringComparer.Ordinal);   // kind|base → counted for a place kept
    public List<string> Keys { get { var l = new List<string>(); foreach (var h in Hits) foreach (var k in h.Keys) if (!l.Contains(k)) l.Add(k); return l; } }
    public string LogText()
    {
        var parts = new List<string>();
        foreach (var h in Hits) parts.Add($"{h.Kind}@{h.BaseId} n={h.N} out[{string.Join(", ", StepRefFact.Texts(h.Removed))}]{(h.Reduced.Count > 0 ? $" cut[{string.Join(", ", h.Reduced.ConvertAll(r => r.Text))}]" : "")}{(h.NewAt.Count > 0 ? $" new[{string.Join(" ", h.NewAt)}]" : "")}{(h.ClaimMembers.Count > 0 ? $" taken[{string.Join(",", h.ClaimMembers)}]" : "")}");
        return string.Join("; ", parts);
    }
}

// one member's state (AIPlanner.State.SI)
public sealed class StationIntentState
{
    public SiPending Pending;                                         // the answer being handled now (Filter → StationIntentTaken)
    public readonly HashSet<string> Keys = new HashSet<string>(StringComparer.Ordinal);   // the facts told already (until they are gone)
    public string CreditSource; public readonly Dictionary<string, int> Credit = new Dictionary<string, int>(StringComparer.Ordinal);
    public readonly List<double> Calls = new List<double>();          // station_taken queued (unix seconds)
    public readonly List<SiPlaced> Placed = new List<SiPlaced>();
    public readonly HashSet<string> PlacedNoted = new HashSet<string>(StringComparer.Ordinal);   // the place records noted (once each)
    public string RowSig; public long RowAtMs;
    public bool RowKeyValid;
    public string RowPlanSource, RowGoalSource, RowDefSig;
    public int RowPlanIndex = -1, RowPlanCount = -1, RowGoalKind = -1, RowPlacedCount;
    public bool RowGoalReal, RowBasePlanOn;
    public bool CallQueued;                                          // station_taken waits in the inbox (counted once it is sent)
    public static string CreditKey(string kind, string baseId) => (kind ?? "") + "|" + (baseId ?? "");
    public int CreditFor(string source, string kind, string baseId) => source != null && source == CreditSource && kind != null && Credit.TryGetValue(CreditKey(kind, baseId), out int d) ? d : 0;
    public void SetCredit(string source, IDictionary<string, int> credit) { CreditSource = source; Credit.Clear(); if (credit != null) foreach (var kv in credit) Credit[kv.Key] = kv.Value; }
    // the credit is for the plan running now only
    public void KeepCredit(string planSource) { if (CreditSource != null && CreditSource != planSource) { CreditSource = null; Credit.Clear(); } }
    public bool MatchesRowKey(string planSrc, int planIdx, int planCnt, bool goalReal, int goalKind, string goalSrc, bool basePlanOn, string defSig, int placedCnt)
        => RowKeyValid && RowPlanIndex == planIdx && RowPlanCount == planCnt && RowGoalReal == goalReal && RowGoalKind == goalKind
            && RowBasePlanOn == basePlanOn && RowPlacedCount == placedCnt
            && string.Equals(RowPlanSource, planSrc, StringComparison.Ordinal)
            && string.Equals(RowGoalSource, goalSrc, StringComparison.Ordinal)
            && string.Equals(RowDefSig, defSig, StringComparison.Ordinal);
    public void SetRowKey(string planSrc, int planIdx, int planCnt, bool goalReal, int goalKind, string goalSrc, bool basePlanOn, string defSig, int placedCnt)
    {
        RowKeyValid = true;
        RowPlanSource = planSrc; RowPlanIndex = planIdx; RowPlanCount = planCnt;
        RowGoalReal = goalReal; RowGoalKind = goalKind; RowGoalSource = goalSrc;
        RowBasePlanOn = basePlanOn; RowDefSig = defSig; RowPlacedCount = placedCnt;
    }
    public void Clear()
    {
        Pending = null; Keys.Clear(); CreditSource = null; Credit.Clear(); Calls.Clear(); Placed.Clear(); PlacedNoted.Clear();
        RowSig = null; RowAtMs = 0; CallQueued = false;
        RowKeyValid = false; RowPlanSource = null; RowGoalSource = null; RowDefSig = null;
        RowPlanIndex = -1; RowPlanCount = -1; RowGoalKind = -1; RowPlacedCount = 0; RowGoalReal = false; RowBasePlanOn = false;
    }
}

public static class StationIntentRules
{
    public static string ClaimKey(string member, string kind, string baseId) => $"{member}#{kind}#{baseId}";
    public static string NewKey(string kind, int x, int y) => $"{kind}@{x},{y}";
    static bool Near(int x, int y, int x2, int y2) => Math.Abs(x - x2) <= StationIntentParams.TileNear && Math.Abs(y - y2) <= StationIntentParams.TileNear;

    // a place step's base: base / no where / farm / plan: the main base; here: where the member stands; core: (0,0); a tile or an
    // object: the base it is in; a shape or a where outside every base: null
    public static SiBase BaseOfWhere(string where, Func<int, int, SiBase> baseAt, SiBase main, SiBase here)
    {
        if (!AIPlaces.Parse(where, out var r, out _) || r == null) return main;
        if (r.IsShape) return null;
        switch (r.Kind)
        {
            case "base": case "farm": case "plan": return main;
            case "here": return here;
            case "core": return baseAt?.Invoke(0, 0);
            default: return baseAt?.Invoke(r.X, r.Y);
        }
    }

    public static List<SiTarget> Targets(IList<PlanStep> steps, Func<string, string> stationKind, Func<PlanStep, SiBase> placeBase, SiBase main)
    {
        var res = new List<SiTarget>();
        if (steps == null || stationKind == null) return res;
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        string K(PlanStep s)
        {
            if (s == null || string.IsNullOrEmpty(s.Item)) return null;
            if (!kinds.TryGetValue(s.Item, out var k)) kinds[s.Item] = k = stationKind(s.Item);
            return k;
        }
        var used = new bool[steps.Count];
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (s == null || used[i] || s.Do != "craft" && s.Do != "place") continue;
            string k = K(s);
            if (k == null) continue;
            if (s.Do == "craft")
            {
                int j = -1;
                for (int q = i + 1; q < steps.Count; q++) if (!used[q] && steps[q] != null && steps[q].Do == "place" && K(steps[q]) == k) { j = q; break; }
                if (j >= 0)
                {
                    used[j] = true;
                    var b = placeBase?.Invoke(steps[j]);
                    if (b == null) continue;
                    res.Add(new SiTarget { Kind = k, BaseId = b.Id ?? "", BaseLabel = b.Label ?? "", Craft = i, Place = j });
                    continue;
                }
                bool handed = false;
                for (int q = i + 1; q < steps.Count && !handed; q++) { var t = steps[q]; if (t != null && (t.Do == "give" || t.Do == "store" || t.Do == "drop") && K(t) == k) handed = true; }
                if (handed) continue;
                res.Add(new SiTarget { Kind = k, BaseId = main?.Id ?? "", BaseLabel = main?.Label ?? "", Craft = i });
            }
            else
            {
                var b = placeBase?.Invoke(s);
                if (b == null) continue;
                res.Add(new SiTarget { Kind = k, BaseId = b.Id ?? "", BaseLabel = b.Label ?? "", Place = i });
            }
        }
        return res;
    }

    // (a) and (b) for one kind in one base
    static SiHit Count(SiTarget t, SiInput x, List<StationPlanRow> others)
    {
        var h = new SiHit { Kind = t.Kind, BaseId = t.BaseId, BaseLabel = t.BaseLabel };
        var fresh = new List<BoardStation>();
        var shown = x.Shown?.Invoke(t.Kind);
        if (shown != null)
        {
            var now = x.NowOfKind?.Invoke(t.Kind);
            if (now != null) foreach (var s in now)
            {
                string sb = s == null ? null : x.BaseIdAt?.Invoke(s.X, s.Y);
                if (sb != null && sb == t.BaseId && !shown.Contains(s.Key) && !AIShareBoard.Busy(s)) fresh.Add(s);
            }
        }
        foreach (var s in fresh) { h.NewAt.Add($"@{s.X},{s.Y}{(string.IsNullOrEmpty(s.PlacedBy) ? "" : $", {s.PlacedBy}{Ga(s.PlacedBy)} 놓음")}"); h.Keys.Add(NewKey(t.Kind, s.X, s.Y)); }
        int n = fresh.Count;
        foreach (var r in others)
        {
            int cnt = 0; var words = new List<string>();
            foreach (var it in r.Items)
            {
                if (!it.Claim || it.Kind != t.Kind || it.BaseId != t.BaseId) continue;
                words.Add(StateWords(it, r.Member));
                if (it.HasTile && fresh.Exists(s => Near(s.X, s.Y, it.X, it.Y))) continue;   // the same station as (a)
                cnt += Math.Max(1, it.Count);
            }
            if (words.Count == 0) continue;
            n += cnt;
            h.Claims.Add(string.Join("·", words)); h.ClaimMembers.Add(r.Member);
            h.Keys.Add(ClaimKey(r.Member, t.Kind, t.BaseId));
        }
        h.N = n;
        return h;
    }
    static string StateWords(StationPlanItem it, string member)
    {
        switch (it.State)
        {
            case StationIntentParams.Making: return $"만들기 단계 {it.StepIndex + 1}/{it.StepTotal}";
            case StationIntentParams.Placing: return $"놓기 단계 {it.StepIndex + 1}/{it.StepTotal}";
            case StationIntentParams.Made: return $"만듦·{member} 가방";
            case StationIntentParams.Placed: return $"놓았음 @{it.X},{it.Y}";
            case StationIntentParams.WaitingPlace: return $"배치 대기·{member} 가방";
            default: return it.State;
        }
    }

    // The answer's steps through (a) and (b). Some taken out or cut: the list is changed in place (counts too) and the result says what;
    // every step would go: AllDropped, the list as given (nothing changed). Nothing to take out: null.
    public static SiPending Filter(List<PlanStep> steps, SiInput x)
    {
        if (steps == null || steps.Count == 0 || x == null || !(x.Source ?? "").StartsWith("llm:", StringComparison.Ordinal)) return null;
        var targets = Targets(steps, x.StationKind, x.PlaceBase, x.Main);
        if (targets.Count == 0) return null;
        var others = x.Board?.Others(x.Me, x.NowMs, x.Held) ?? new List<StationPlanRow>();
        var p = new SiPending { Source = x.Source, Original = Join(steps) };
        var hits = new Dictionary<string, SiHit>(StringComparer.Ordinal); var budget = new Dictionary<string, int>(StringComparer.Ordinal);
        var drop = new HashSet<int>(); var cutTo = new Dictionary<int, int>();
        foreach (var t in targets)
        {
            string hk = t.Kind + "|" + t.BaseId;
            if (!hits.TryGetValue(hk, out var h)) { h = Count(t, x, others); hits[hk] = h; budget[hk] = h.N; }
            int n = budget[hk];
            if (n <= 0) continue;
            int c = Math.Max(t.Craft >= 0 ? Math.Max(1, steps[t.Craft].Count) : 0, t.Place >= 0 ? Math.Max(1, steps[t.Place].Count) : 0);
            int use = Math.Min(n, c);
            budget[hk] = n - use;
            h.Used = true;
            foreach (int i in new[] { t.Craft, t.Place })
            {
                if (i < 0) continue;
                h.FirstIndex = Math.Min(h.FirstIndex, i);
                int left = Math.Max(1, steps[i].Count) - use;
                if (left <= 0) { drop.Add(i); h.Removed.Add(StepRefFact.Of(steps[i])); }
                else { cutTo[i] = left; h.Reduced.Add(new SiReduced(StepRefFact.Of(steps[i]), left)); }
            }
            if (t.Place >= 0 && !drop.Contains(t.Place)) { string ck = StationIntentState.CreditKey(t.Kind, t.BaseId); p.Credit[ck] = (p.Credit.TryGetValue(ck, out int d0) ? d0 : 0) + use; }
        }
        foreach (var h in hits.Values) if (h.Used) p.Hits.Add(h);
        if (p.Hits.Count == 0) return null;
        p.Hits.Sort((a, b) => a.FirstIndex.CompareTo(b.FirstIndex));
        if (drop.Count >= steps.Count) { p.AllDropped = true; p.Credit.Clear(); return p; }
        foreach (var kv in cutTo) steps[kv.Key].Count = kv.Value;
        for (int i = steps.Count - 1; i >= 0; i--) if (drop.Contains(i)) steps.RemoveAt(i);
        return p;
    }
    static string Join(IList<PlanStep> steps) { var l = new List<string>(); if (steps != null) foreach (var s in steps) if (s != null) l.Add(s.Text); return string.Join(" → ", l); }

    // ---- the words
    static string HitText(SiHit h)
    {
        string where = h.BaseLabel == "" ? "기지" : h.BaseLabel;
        var sb = new StringBuilder();
        if (h.Removed.Count > 0)
        {
            string list = string.Join("·", h.Removed.ConvertAll(s => $"'{s.Text}'"));
            sb.Append($"계획에서 {list}{Reul(h.Removed[h.Removed.Count - 1].Text)} 뺐음");
        }
        if (h.Reduced.Count > 0) sb.Append(h.Removed.Count > 0 ? ", " : "계획의 ").Append(string.Join("·", h.Reduced.ConvertAll(r => r.Text))).Append(" 줄였음");
        var why = new List<string>();
        if (h.NewAt.Count > 0) why.Add($"답을 기다리는 동안 {where}에 {h.Kind}{I(h.Kind)} 생김({string.Join(" · ", h.NewAt)})");
        if (h.ClaimMembers.Count > 0)
        {
            string who = string.Join("·", h.ClaimMembers);
            why.Add($"{who}{Ga(h.ClaimMembers[h.ClaimMembers.Count - 1])} 먼저 {(h.BaseLabel == "" ? "" : h.BaseLabel + "의 ")}{h.Kind}{Reul(h.Kind)} 맡음({string.Join(", ", h.Claims)}, team.members의 builds)");
        }
        sb.Append(" — ").Append(string.Join("; ", why));
        return sb.ToString();
    }
    static string Advice(SiPending p)
    {
        var who = new List<string>();
        foreach (var h in p.Hits) foreach (var m in h.ClaimMembers) if (!who.Contains(m)) who.Add(m);
        if (who.Count > 0) { string w = string.Join("·", who); return $"같은 시설을 또 만들려면 {w}{Wa(who[who.Count - 1])} 나눠 정함"; }
        return "더 필요하면 이번 team.base를 보고 다시 정함";
    }
    public const string SayMayDiffer = "(네 say와 다를 수 있음)";
    static string Hits(SiPending p) => string.Join(" / ", p.Hits.ConvertAll(HitText));

    // every step went: the why of the refusal (AIPlanRules.RefusedNote wraps it)
    public static string AllDroppedWhy(SiPending p)
        => $"남은 단계가 없음(모든 단계가 시설 단계라 빠짐) — {Hits(p)}. 하던 일은 그대로 이어짐. {Advice(p)} {SayMayDiffer}";

    // Some steps went: the words once the answer's fate is known. setSteps: the plan as set (null: the answer was not set — tail says
    // what happened instead). madeAt(item, kind): a later craft is made at that kind only (not by hand); hasNow(kind, base): the base
    // has that station now.
    public static string Note(SiPending p, IList<PlanStep> setSteps, string tail, Func<string, string, bool> madeAt, Func<string, string, bool> hasNow)
    {
        if (p == null || p.Hits.Count == 0) return null;
        var sb = new StringBuilder(Hits(p)).Append(". ");
        if (setSteps != null) sb.Append($"나머지 단계({Join(setSteps)})는 받음. ");
        else if (!string.IsNullOrEmpty(tail)) sb.Append(tail).Append(' ');
        sb.Append(Advice(p));
        if (setSteps != null && madeAt != null)
            foreach (var h in p.Hits)
            {
                if (hasNow != null && hasNow(h.Kind, h.BaseId)) continue;
                foreach (var s in setSteps)
                    if (s != null && s.Do == "craft" && !string.IsNullOrEmpty(s.Item) && s.Item != h.Kind && madeAt(s.Item, h.Kind))
                        sb.Append($". 뒤 단계 '{s.Text}'{Eun(s.Text)} {h.Kind}에서 만드는 것인데 {(h.BaseLabel == "" ? "기지" : h.BaseLabel)}에 아직 {h.Kind}{I(h.Kind)} 없음 — 그대로 두면 게임 쪽이 그 자리에서 제작대를 새로 만들 수 있으니, 기다릴지 바꿀지 정함");
            }
        sb.Append(' ').Append(SayMayDiffer);
        return sb.ToString();
    }
    public static string EventText(SiPending p) => EventText(SiEventSnap.From(p));

    public static string EventText(SiEventSnap snap)
    {
        if (snap == null) return "";
        var parts = new List<string>();
        foreach (var h in snap.Hits)
        {
            var why = new List<string>();
            if (h.HasNewOnBoard) why.Add("보고 뒤 기지에 생김");
            if (h.ClaimMembers.Count > 0) why.Add(string.Join("·", h.ClaimMembers) + " 먼저 맡음");
            var what = new List<string>(h.Removed.Count + h.Reduced.Count);
            for (int i = 0; i < h.Removed.Count; i++) what.Add(h.Removed[i].Text);
            for (int i = 0; i < h.Reduced.Count; i++) what.Add(h.Reduced[i]?.Text ?? "");
            parts.Add($"{string.Join("·", what)}({string.Join(", ", why)})");
        }
        return "시설 단계 뺌: " + string.Join(" / ", parts) + (snap.AllDropped ? " — 계획 받지 않음" : "");
    }

    // ---- the call
    public static bool AgainSame(SiPending p, ICollection<string> known)
    {
        var keys = p?.Keys;
        if (keys == null || keys.Count == 0 || known == null) return false;
        foreach (var k in keys) if (!known.Contains(k)) return false;
        return true;
    }
    public static bool CallAllowed(IList<double> calls, double nowSec)
    {
        int n = 0;
        if (calls != null) foreach (var t in calls) if (nowSec - t < StationIntentParams.CallWindowSec) n++;
        return n < StationIntentParams.CallsPerWindow;
    }
    public static void NoteCall(List<double> calls, double nowSec)
    {
        if (calls == null) return;
        calls.Add(nowSec);
        for (int i = calls.Count - 1; i >= 0; i--) if (nowSec - calls[i] >= StationIntentParams.CallWindowSec) calls.RemoveAt(i);
    }
    // the fact keys whose fact is gone: a new station no longer on the board (stationAt(kind, x, y)), a member's claim no longer on its row
    public static int Forget(HashSet<string> keys, StationPlanBoard board, long nowMs, Func<string, bool> held, Func<string, int, int, bool> stationAt)
    {
        if (keys == null || keys.Count == 0) return 0;
        var gone = new List<string>();
        foreach (var k in keys)
        {
            string[] c = k.Split('#');
            if (c.Length == 3) { if (board == null || !board.HasClaim(c[0], c[1], c[2], nowMs, held)) gone.Add(k); continue; }
            int at = k.LastIndexOf('@'), comma = k.LastIndexOf(',');
            if (at > 0 && comma > at && int.TryParse(k.Substring(at + 1, comma - at - 1), out int x) && int.TryParse(k.Substring(comma + 1), out int y))
            { if (stationAt == null || !stationAt(k.Substring(0, at), x, y)) gone.Add(k); }
            else gone.Add(k);
        }
        foreach (var k in gone) keys.Remove(k);
        return gone.Count;
    }

    // ---- my row
    // the place records kept: until the board shows the station there (seen(record): SeenOnBoard), at most PlacedKeepMs
    public static void KeepPlaced(List<SiPlaced> placed, long nowMs, Func<SiPlaced, bool> seen)
    {
        if (placed == null) return;
        placed.RemoveAll(p => nowMs - p.AtMs > StationIntentParams.PlacedKeepMs || seen != null && seen(p));
    }
    // the board shows a station of the record's kind near it that was not there when it was placed
    public static bool SeenOnBoard(SiPlaced p, IEnumerable<BoardStation> nowOfKind)
    {
        if (p == null || nowOfKind == null) return false;
        foreach (var s in nowOfKind) if (s != null && Near(s.X, s.Y, p.X, p.Y) && !p.Before.Contains(s.Key)) return true;
        return false;
    }
    // A place goal just put kind down at (x, y): the record of it, when my row has that step placing (mine: my row as last put; source /
    // index: the plan's or the host goal's step now); null otherwise. nowOfKind: the board's stations of the kind now.
    public static SiPlaced OnPlaced(StationPlanRow mine, string source, int index, string kind, int x, int y, long nowMs, IEnumerable<BoardStation> nowOfKind)
    {
        if (mine == null || mine.Source != (source ?? "") || string.IsNullOrEmpty(kind)) return null;
        foreach (var it in mine.Items)
        {
            if (it.State != StationIntentParams.Placing || it.StepIndex != index || it.Kind != kind) continue;
            var p = new SiPlaced { Kind = kind, BaseId = it.BaseId, BaseLabel = it.BaseLabel, Source = mine.Source, StepIndex = index, X = x, Y = y, AtMs = nowMs };
            if (nowOfKind != null) foreach (var s in nowOfKind) if (s != null && Near(s.X, s.Y, x, y)) p.Before.Add(s.Key);
            return p;
        }
        return null;
    }
    // steps / index: the plan (or the host goal as one step) and its step now — null: none; bag(kind): that kind in my bag
    public static StationPlanRow PlanRow(string member, string source, IList<PlanStep> steps, int index, IList<SiTarget> targets, Func<string, int> bag, IList<SiPlaced> placed, long nowMs, SiBase main = null, IList<SiDeferred> deferred = null)
    {
        var r = new StationPlanRow { Member = member ?? "", Source = source ?? "", PutMs = nowMs };
        int total = steps?.Count ?? 0;
        if (steps != null && targets != null)
            foreach (var t in targets)
            {
                int placedNow = 0;
                if (placed != null && t.Place >= 0) foreach (var q in placed) if (q.Source == source && q.Kind == t.Kind && q.StepIndex == t.Place) placedNow++;
                int craftN = t.Craft >= 0 ? Math.Max(1, steps[t.Craft].Count) : 0, placeN = t.Place >= 0 ? Math.Max(1, steps[t.Place].Count) : 0;
                var it = new StationPlanItem { Kind = t.Kind, BaseId = t.BaseId, BaseLabel = t.BaseLabel, StepTotal = total };
                if (t.Craft >= index) { it.State = StationIntentParams.Making; it.StepIndex = t.Craft; it.Count = Math.Max(craftN, placeN); }
                else if (t.Place >= index && placeN - placedNow > 0) { it.State = StationIntentParams.Placing; it.StepIndex = t.Place; it.Count = placeN - placedNow; }
                else if (t.Craft >= 0 && t.Place < 0 && bag != null && bag(t.Kind) > 0) { it.State = StationIntentParams.Made; it.StepIndex = t.Craft; it.Count = Math.Min(craftN, bag(t.Kind)); }
                else continue;
                r.Items.Add(it);
            }
        if (placed != null)
            foreach (var q in placed)
                r.Items.Add(new StationPlanItem { Kind = q.Kind, BaseId = q.BaseId, BaseLabel = q.BaseLabel, State = StationIntentParams.Placed, StepIndex = q.StepIndex, StepTotal = total, HasTile = true, X = q.X, Y = q.Y });
        if (deferred != null && main != null)
        {
            string mainId = main.Id ?? "", mainLabel = main.Label ?? "";
            foreach (var d in deferred)
            {
                if (d == null || string.IsNullOrEmpty(d.Kind)) continue;
                int inBag = bag?.Invoke(d.Kind) ?? 0;
                if (inBag <= 0) continue;
                if (r.Items.Exists(x => x.Kind == d.Kind && x.BaseId == mainId && x.State != StationIntentParams.Placed)) continue;
                r.Items.Add(new StationPlanItem { Kind = d.Kind, BaseId = mainId, BaseLabel = mainLabel, State = StationIntentParams.WaitingPlace, Count = inBag, Claim = d.Claim });
            }
        }
        return r;
    }
    // team.members[].builds: the row's items in words
    public static List<string> Builds(StationPlanRow r)
    {
        var l = new List<string>();
        if (r == null) return l;
        bool host = !string.IsNullOrEmpty(r.Source) && !r.Source.StartsWith("llm:", StringComparison.Ordinal);
        foreach (var it in r.Items)
        {
            string s;
            switch (it.State)
            {
                case StationIntentParams.Making: s = $"{it.Kind} 만들기({it.StepIndex + 1}/{it.StepTotal}단계)"; break;
                case StationIntentParams.Placing: s = $"{it.Kind} 놓기({it.StepIndex + 1}/{it.StepTotal}단계)"; break;
                case StationIntentParams.Made: s = $"{it.Kind} 만듦·가방(놓는 단계 없음)"; break;
                case StationIntentParams.Placed: s = $"{it.Kind} 놓았음 @{it.X},{it.Y}"; break;
                case StationIntentParams.WaitingPlace:
                {
                    string qty = it.Count > 1 ? $"×{it.Count}" : "";
                    s = it.Claim ? $"{it.Kind}{qty} 배치 대기·가방" : $"{it.Kind}{qty} 배치 대기·가방(참고·자동 제외 안 함)";
                    break;
                }
                default: continue;
            }
            if (it.BaseLabel != "") s += $" [{it.BaseLabel}]";
            if (host && it.State != StationIntentParams.Placed && it.State != StationIntentParams.WaitingPlace) s += "(호스트 지시)";
            l.Add(s);
        }
        return l;
    }

    // ---- particles after a name (Hangul: by the last syllable; Latin: a lowercase consonant end takes the batchim form; an uppercase
    // end is read as a letter name — L, M, N, R take it)
    static bool Batchim(string w)
    {
        if (string.IsNullOrEmpty(w)) return false;
        char c = w[w.Length - 1];
        if (c >= 0xAC00 && c <= 0xD7A3) return (c - 0xAC00) % 28 != 0;
        if (char.IsDigit(c)) return "013678".IndexOf(c) >= 0;
        if (c >= 'a' && c <= 'z') return "bcdfgjklmnpqstvxz".IndexOf(c) >= 0;
        if (c >= 'A' && c <= 'Z') return "LMNR".IndexOf(c) >= 0;
        return false;
    }
    static string LastWord(string s) { s = (s ?? "").TrimEnd('\'', ' '); int sp = s.LastIndexOf(' '); return sp < 0 ? s : s.Substring(sp + 1); }
    public static string Ga(string w) => Batchim(LastWord(w)) ? "이" : "가";
    public static string I(string w) => Ga(w);
    public static string Reul(string w) => Batchim(LastWord(w)) ? "을" : "를";
    public static string Eun(string w) => Batchim(LastWord(w)) ? "은" : "는";
    public static string Wa(string w) => Batchim(LastWord(w)) ? "과" : "와";
}
