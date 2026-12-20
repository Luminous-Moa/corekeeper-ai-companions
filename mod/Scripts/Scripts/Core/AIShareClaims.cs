// AIShareClaims — 공용생활 claims (2026-11-12 공용생활 설계 design.md 1 · 2-2 · 2-3 · 2-4, §11 N-1 · N-4; session 코어키퍼-AI-캐릭터).
// Unity-free (core-tests SHARE); AIShare.cs publishes into the one registry from each member's own tick and reads it.
//
// - A claim is an item and a count a member's running plan draws from shared stock (chests, chests beside a station,
//   a station's output). Claims are not walked here: the plan walk (AIPlanMaterials.Walk, dev-3a) records per step what
//   it drew from a shared source (ShareWalk / ShareDraw, the types are here so that walk fills them) and Derive reads
//   that record within the claim scope (AIShareRules.Scope).
// - A backed share (M3) is ahead of every claim and is kept whatever the scope: the results of what a member put into a
//   station (while its plan still takes them), and what another member deposited for it (DepositFor).
// - Order between claims: the earlier SinceMs first, then the smaller member index. A member with no claim on an item
//   leaves every other member's claim on it.
// - Owed: what sits in a member's bag that is another's share or surplus, to be deposited; it shrinks only when a store
//   of that item into a chest of the shared base is confirmed, never with time.
// One main thread runs every member in turn (AIPlayerSpikeMod), so nothing here locks.
using System;
using System.Collections.Generic;

public sealed class ShareClaim
{
    public string Member = "", Item = "";
    public int Count;            // unbacked
    public string Source = "";   // "llm:grok#12" / "host"
    public int Step = -1; public string StepText = "";
    public long SinceMs;         // seniority
}
public sealed class ShareBacked   // M3: ahead of the order, the scope knob does not apply
{
    public string Member = "", Item = "", Where = "";   // station key or chest key
    public int Count;            // all of it (out now + still to come)
    public int Now;              // the part there now (in the output / the chest); the rest is still to come
    public string Why = "";      // "내가 넣은 CopperOre 10의 결과" / "Grok이 맡겨 줌"
}
public sealed class ShareOwed     // M1 · R3: in my bag, another's share or surplus
{
    public string Member = "", Item = "", ToChest = "", ForMember = "";   // ForMember "" = surplus
    public int Count; public long SinceMs; public string Why = "";
    public string From = "";   // 공용 다기지 검수 L1: the station it came out of (NoteOwed's where; "" none known) — its deposit goes back to that station's base
    public bool Test;   // TEST ONLY: marked by /ai <member> share owe (never merged with a real entry; ClearTestOwed drops it)
    // 상자분류정리 K7 (design 5-1 · 검수 A4): a sort carry — taken out of a base chest to go into its role chest, ForMember "" (the others see it
    // coming, their counts with it stay), counted as not mine to use (OwedForOthers), never merged with a plain surplus row, never let go
    // (DropSurplus), not in the words (OwedSummed: the sort's progress is not reported); only while chestsort is active (ClearSort)
    public bool Sort;
    // 공용 용광로 순서 (4-6): moved out of a station for its owner by the order book (its ForMember) — a reservation held while the owner's
    // plan holds that result (SharePublish.Keep), never merged with an entry that is not one (only with smeltorder on)
    public bool FromOrder;
}
public sealed class ShareDepositFor   // 1-3-3 ②: what a member deposited for another (backs the owner's share)
{
    public string Owner = "", Item = "", Chest = "", By = "";
    public int Count; public long SinceMs;
    public bool FromOrder;   // 공용 용광로 순서 (4-6): from an order book move — released by the owner's Keep, not by its draws
    public string From = "";  // 공용 용광로 순서 고침 1 (review-impl 하4): an order move's station (its owed From) — a pickup finds its own station's deposits
}
// 1-3-1 (R7 · R8): one draw of the plan walk. Source near | station | chest; Where the station / chest key. PlanAdded:
// a take of what this plan's own put added (outside the budget, no claim — M3 "put 전에도 남의 UsableNow를 깎지 않음").
public sealed class ShareDraw
{
    public int Step; public string Item = ""; public int N;
    public string Source = ""; public string Where = "";
    public bool PlanAdded;
    public const string Near = "near", Station = "station", Chest = "chest";
}
// The record a plan walk leaves for the shares (dev-3a's Walk fills it; AIShare.PublishWalk takes it).
public sealed class ShareWalk
{
    public string PlanSource = "";
    // 검수 impl-1 A4: what plan state this walk was made for — the steps' count, their words in order and the running step.
    // AIShare derives claims from it only while it fits the plan now (Fits); otherwise this member claims nothing until
    // the next PublishWalk. Stamp it when the walk is made (dev-3a: after Fill, after an InsertBefore, at every
    // StartNextStep and whenever the running step's progress changes).
    public int StepCount = -1, AtIndex = -1; public string StepSig = "";
    public void Stamp(string source, IList<PlanStep> steps, int index) { PlanSource = source ?? ""; StepCount = steps?.Count ?? 0; StepSig = Sig(steps); AtIndex = index; }
    public bool Fits(string source, IList<PlanStep> steps, int index) => PlanSource == (source ?? "") && StepCount == (steps?.Count ?? 0) && AtIndex == index && StepSig == Sig(steps);
    public static string Sig(IList<PlanStep> steps)
    {
        if (steps == null) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var s in steps) sb.Append(s?.Text ?? "").Append('');
        return sb.ToString();
    }
    public readonly List<ShareDraw> Draws = new List<ShareDraw>();
    public readonly HashSet<string> UnknownNeed = new HashSet<string>(StringComparer.Ordinal);   // items a step of unknown cost may use (I5)
    public readonly Dictionary<string, int> LaterBagUse = new Dictionary<string, int>(StringComparer.Ordinal);   // 5-1: what later steps take from the bag
    public void Add(int step, string item, int n, string source, string where = "", bool planAdded = false)
    { if (n > 0 && !string.IsNullOrEmpty(item)) Draws.Add(new ShareDraw { Step = step, Item = item, N = n, Source = source ?? "", Where = where ?? "", PlanAdded = planAdded }); }
    // §11 N-1: every take of item at step (shared draws and what the plan's own put added)
    public int StepTake(int step, string item) { int n = 0; foreach (var d in Draws) if (d.Step == step && d.Item == item) n += d.N; return n; }
    // 검수 impl-2 B-4: the step's take of item at one station (n) — true only when the walk took it at that station: every draw of
    // item at step is a station draw there (at least one), or there is none and the step names that station itself (the walk
    // then counted it there). A walk that took it at another station says nothing of this one (false, n 0).
    public bool StepTakeAt(int step, string item, string station, bool stepNamesStation, out int n)
    {
        n = 0; bool any = false;
        foreach (var d in Draws)
        {
            if (d.Step != step || d.Item != item) continue;
            if (d.Source != ShareDraw.Station || d.Where != (station ?? "")) { n = 0; return false; }
            any = true; n += d.N;
        }
        return any || stepNamesStation;
    }
    // R4: MyLaterDraw — the shared draws of item after fromStep up to toStep (inclusive; -1 = to the end)
    public int LaterDraw(string item, int fromStep, int toStep = -1) { int n = 0; foreach (var d in Draws) if (!d.PlanAdded && d.Item == item && d.Step > fromStep && (toStep < 0 || d.Step <= toStep)) n += d.N; return n; }
    // N-4: the shared draws of item from fromStep on (the owner's side of a DepositFor)
    public int RawDraw(string item, int fromStep) { int n = 0; foreach (var d in Draws) if (!d.PlanAdded && d.Item == item && d.Step >= fromStep) n += d.N; return n; }
}
// What the board says of one item's shared stock (the caller reads it: chests, station outputs, station inputs).
public sealed class ShareStock
{
    public int ChestNow, StationNow, StationComing; public string Detail = "";
    // 검수 impl-1 B3: the item per chest (board key chest:<ID>@x,y) — what was deposited for a member counts no higher than
    // its chest holds now. ChestsKnown false (a caller that does not know the chests): the deposits count whole.
    public readonly Dictionary<string, int> InChest = new Dictionary<string, int>(StringComparer.Ordinal);
    public bool ChestsKnown;
    // impl-5-share-review K1: the item per process station inside the shared base (its key) — out now + still to come; the
    // budget's station pocket caps a take there at this less the others' backed share there (ShareBudget.Take with a station)
    public readonly Dictionary<string, int> AtStation = new Dictionary<string, int>(StringComparer.Ordinal);
    // 공용생활 실기 1판 D3 (seg-k-sp-l13b t=2468.6): the item in each such station's output now — a member's backed share there
    // counts no higher than this now (and than AtStation in all): its own take of it may be in its bag before it publishes again
    public readonly Dictionary<string, int> StationOut = new Dictionary<string, int>(StringComparer.Ordinal);
    // the walking stock (StockOf with a no-way test): what the chests with no way hold of the item — left out of ChestNow and of
    // InChest (0 there, so a deposit in such a chest counts nothing now) — in all and per chest
    public int NoWayN;
    public readonly Dictionary<string, int> NoWayIn = new Dictionary<string, int>(StringComparer.Ordinal);
}
public sealed class ShareInFlight { public string Member = "", Item = "", Where = ""; public int N; public long UntilMs; }
// 공용생활 실기 1판 D1 (seg-k-sp-l3b 920·932): a confirmed take of mine out of a board-known chest — the pool part of it (what was
// deposited for me left out) and the board's count of item in that chest when it was taken. While the board still says that
// count, the take is not on the board yet (the board is uploaded on the member's tick, up to RepublishSeconds later).
public sealed class ShareChestTake { public string Member = "", Item = "", Chest = ""; public int N, BoardN; public long UntilMs; }

// 검수 impl-2 B-1: the deposit steps one member was handed (AIShare.DepositSteps) and what became of them in its running plan. A
// step the plan passed (its index below the running one) with no store of that item confirmed since it was handed out did not
// go (passed over softly, R1): Resolve names its item, and the member's surplus of it is let go (AIShare) — so a deposit into a
// chest that cannot take it is not put at every new plan's front again. A step the plan dropped before it ran (the plan
// replaced) says nothing; one never seen in the plan (the idle work's list, a list not put in) is forgotten after UnseenMs.
public sealed class ShareDepositWatch
{
    private sealed class E { public object Step; public string Item; public int Stored; public bool Seen; public long At; }
    private readonly List<E> _e = new List<E>();
    public const long UnseenMs = 60000; public const int Keep = 32;
    public int Count => _e.Count;
    public void Offered(object step, string item, long nowMs)
    {
        if (step == null || string.IsNullOrEmpty(item)) return;
        _e.Add(new E { Step = step, Item = item, At = nowMs });
        if (_e.Count > Keep) _e.RemoveAt(0);
    }
    public void Stored(string item, int n) { if (n > 0) foreach (var e in _e) if (e.Item == item) e.Stored += n; }
    // indexOf: a handed-out step's index in the running plan (-1: not in it); running: the running step's index
    public List<string> Resolve(Func<object, int> indexOf, int running, long nowMs)
    {
        var failed = new List<string>();
        for (int i = _e.Count - 1; i >= 0; i--)
        {
            var e = _e[i]; int idx = indexOf != null ? indexOf(e.Step) : -1;
            if (idx >= 0 && idx >= running) { e.Seen = true; continue; }   // still ahead (or running)
            if (idx >= 0) { if (e.Stored <= 0 && !failed.Contains(e.Item)) failed.Add(e.Item); _e.RemoveAt(i); continue; }   // passed
            if (e.Seen || nowMs - e.At > UnseenMs) _e.RemoveAt(i);   // dropped with its plan / never put in
        }
        return failed;
    }
}

// 1-4 (I6): the progress of one member's plan — a change of the words (ProgressSig) or MoveTiles of movement.
public sealed class ShareProgress
{
    public string Sig; public float X, Y; public long LastMs = -1;
    public bool Note(string sig, float x, float y, long nowMs)
    {
        float dx = x - X, dy = y - Y;
        if (LastMs < 0 || sig != Sig || dx * dx + dy * dy >= AIShareRules.MoveTiles * AIShareRules.MoveTiles) { Sig = sig; X = x; Y = y; LastMs = nowMs; return true; }
        return false;
    }
    public bool Stalled(long nowMs) => LastMs >= 0 && nowMs - LastMs >= (long)(AIShareRules.NoProgressSeconds * 1000f);
}

// One member's publish (AIShare.Tick builds it from that member's plan, smelt loads and position).
public sealed class SharePublish
{
    public string Member = ""; public int Index; public string Source = "";
    public bool Held;
    public List<ShareClaim> Claims = new List<ShareClaim>();
    public List<ShareBacked> Backed = new List<ShareBacked>();
    public Dictionary<string, int> RawDraw = new Dictionary<string, int>(StringComparer.Ordinal);   // N-4: the plan's shared draws per item (before backed shares cover them)
    // 공용 용광로 순서 (4-7): the items the owner's plan holds of the order book (a smelt take, a deferred hold, a pickup step); null: off
    // (the deposits for it go by the draws as before). Released: what this publish let go (Publish fills it: the owner's moved shares close)
    public HashSet<string> Keep; public readonly List<string> Released = new List<string>();
    public bool DrawsKnown = true;   // 검수 impl-2 B-5: false when the walk record does not fit the running plan (its draws are not known): no DepositFor goes
    public string ProgressSig = ""; public float X, Y;
}

public sealed class ShareMember
{
    public string Member = ""; public int Index; public string Source = "";
    public bool Held; public long LastMs;
    public readonly List<ShareClaim> Claims = new List<ShareClaim>();
    public readonly List<ShareBacked> Backed = new List<ShareBacked>();
    public readonly ShareProgress Progress = new ShareProgress();
    public bool Released;   // 10 minutes without progress: the unbacked claims were let go
}

// 2-2: one take split into what is mine (to the bag, this step and my later steps) and what is deposited.
public struct ShareSplit { public int Mine, Deposit, Total; public bool Finishes; }

// 2-3 (R2 · I11): a chest a deposit may go into.
public sealed class ShareChestSpot
{
    public string Key = ""; public int X, Y;
    public bool Known, Route, Opened;   // in my memory (AIBase.OwnChests; basestock.on: AIBase.KnownChests, a base chest is the table's), the executor knows a way, its contents were seen
    public bool Remembered = true;      // 기지 자원 동기화 #36 (G8, share-review-k2 K3 3): in this member's own memory (false: a base stock table chest only); first on an equal distance
    public int Free, Slots, HasItem;
}

public sealed class ShareRegistry
{
    private readonly Dictionary<string, ShareMember> _m = new Dictionary<string, ShareMember>(StringComparer.Ordinal);
    private readonly List<ShareOwed> _owed = new List<ShareOwed>();
    private readonly List<ShareDepositFor> _depFor = new List<ShareDepositFor>();
    private readonly List<ShareInFlight> _inFlight = new List<ShareInFlight>();
    private readonly List<ShareChestTake> _chestTakes = new List<ShareChestTake>();   // 실기 1판 D1

    public IEnumerable<ShareMember> Members => _m.Values;
    public ShareMember Get(string member) => member != null && _m.TryGetValue(member, out var m) ? m : null;

    // ---- publish / withdraw / expire (1-4)
    public string Publish(SharePublish p, long nowMs)
    {
        var note = PublishNote(p, nowMs);
        return note == null ? null : FormatClaimsReleased(note);
    }

    // Publishes member claims once and returns a structured release note when stalled claims were released.
    public ShareClaimsReleasedNote PublishNote(SharePublish p, long nowMs)
    {
        if (p == null || string.IsNullOrEmpty(p.Member)) return null;
        if (!_m.TryGetValue(p.Member, out var m)) _m[p.Member] = m = new ShareMember { Member = p.Member };
        bool sameSource = m.Source == (p.Source ?? "");
        m.Index = p.Index; m.Held = p.Held; m.LastMs = nowMs;
        if (!sameSource) { m.Released = false; m.Progress.LastMs = -1; }
        m.Source = p.Source ?? "";
        bool moved = m.Progress.Note(p.ProgressSig, p.X, p.Y, nowMs);
        if (p.Held && m.Progress.LastMs >= 0) m.Progress.LastMs = nowMs;
        ShareClaimsReleasedNote ev = null;
        if (moved && m.Released) { m.Released = false; m.Claims.Clear(); }
        if (!m.Released && m.Progress.Stalled(nowMs) && p.Claims != null && p.Claims.Exists(c => c.Count > 0))
        {
            m.Released = true;
            var released = new List<(string Item, int Count)>();
            foreach (var c in p.Claims) if (c != null && c.Count > 0) released.Add((c.Item ?? "", c.Count));
            ev = new ShareClaimsReleasedNote(p.Member, p.Source ?? "", (int)(AIShareRules.NoProgressSeconds / 60f), released);
        }
        var old = new List<ShareClaim>(m.Claims);
        m.Claims.Clear();
        if (!m.Released && p.Claims != null)
            foreach (var c in p.Claims)
            {
                if (c == null || c.Count <= 0 || string.IsNullOrEmpty(c.Item)) continue;
                var was = old.Find(o => o.Item == c.Item && o.Source == (p.Source ?? ""));
                m.Claims.Add(new ShareClaim { Member = p.Member, Item = c.Item, Count = c.Count, Source = p.Source ?? "", Step = c.Step, StepText = c.StepText ?? "", SinceMs = was != null ? was.SinceMs : nowMs });
            }
        m.Backed.Clear();
        if (p.Backed != null) foreach (var b in p.Backed) if (b != null && b.Count > 0) m.Backed.Add(new ShareBacked { Member = p.Member, Item = b.Item, Where = b.Where, Count = b.Count, Now = Math.Max(0, Math.Min(b.Now, b.Count)), Why = b.Why ?? "" });
        if (p.DrawsKnown) _depFor.RemoveAll(d => d.Owner == p.Member && (p.Keep == null || !d.FromOrder) && (p.RawDraw == null || !p.RawDraw.TryGetValue(d.Item, out int rd) || rd <= 0) && !m.Backed.Exists(b => b.Item == d.Item));
        p.Released.Clear();
        if (p.Keep != null)
        {
            var items = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in _depFor) if (d.Owner == p.Member && d.FromOrder && !p.Keep.Contains(d.Item)) items.Add(d.Item);
            foreach (var o in _owed) if (o.ForMember == p.Member && o.FromOrder && !p.Keep.Contains(o.Item)) items.Add(o.Item);
            if (items.Count > 0) { ReleaseOrder(p.Member, items); p.Released.AddRange(items); }
        }
        return ev;
    }

    public static string FormatClaimsReleased(ShareClaimsReleasedNote n)
    {
        if (n == null) return "";
        var parts = new string[n.Claims.Count];
        for (int i = 0; i < n.Claims.Count; i++) parts[i] = $"{n.Claims[i].Item} {n.Claims[i].Count}";
        return $"{n.Member} 계획 몫 풀림: {n.StalledMin}분 진척 없음({string.Join(", ", parts)})";
    }
    // 4-7: owner's order book reservations of these items go public — its FromOrder DepositFor gone, what others carry for it surplus
    public void ReleaseOrder(string owner, ICollection<string> items)
    {
        _depFor.RemoveAll(d => d.Owner == owner && d.FromOrder && (items == null || items.Contains(d.Item)));
        bool any = false;
        foreach (var o in _owed) if (o.ForMember == owner && o.FromOrder && (items == null || items.Contains(o.Item))) { o.ForMember = ""; o.FromOrder = false; any = true; }
        if (any) MergeOwed();
    }
    // with smeltorder on (4-7 퇴장): what others carry for a member that left is surplus at once (its deposits go as before)
    public void Withdraw(string member, bool orderOn)
    {
        if (member != null && orderOn) { bool any = false; foreach (var o in _owed) if (o.ForMember == member) { o.ForMember = ""; o.FromOrder = false; any = true; } if (any) MergeOwed(); }
        Withdraw(member);
    }
    public void Withdraw(string member)
    {
        if (member == null) return;
        _m.Remove(member);
        _owed.RemoveAll(o => o.Member == member);
        _depFor.RemoveAll(d => d.Owner == member);
        _inFlight.RemoveAll(f => f.Member == member);
        _chestTakes.RemoveAll(t => t.Member == member);
    }
    public void Clear() { _m.Clear(); _owed.Clear(); _depFor.Clear(); _inFlight.Clear(); _chestTakes.Clear(); }
    // a member that has not published for TtlSeconds (not held, M6) is dropped; owed entries stay (never by time)
    public List<string> Expire(long nowMs)
    {
        var gone = new List<string>();
        foreach (var m in _m.Values) if (!m.Held && nowMs - m.LastMs > (long)(AIShareRules.TtlSeconds * 1000f)) gone.Add(m.Member);
        foreach (var g in gone)
        {
            _m.Remove(g);
            // 검수 impl-1 B3: a dropped owner's deposits go (they were kept till the world was left); what others owe it is surplus now
            _depFor.RemoveAll(d => d.Owner == g);
            foreach (var o in _owed) if (o.ForMember == g) { o.ForMember = ""; o.FromOrder = false; }   // 공용 용광로 순서: a surplus row is no order move any more
        }
        if (gone.Count > 0) MergeOwed();
        _inFlight.RemoveAll(f => f.UntilMs <= nowMs);
        return gone;
    }

    // ---- 1-5: the counts of one item for member me
    // a before b in the claim order: SinceMs, then the member index
    public static bool Earlier(ShareClaim a, int aIndex, ShareClaim b, int bIndex) => a.SinceMs != b.SinceMs ? a.SinceMs < b.SinceMs : aIndex < bIndex;
    // forSource (검수 impl-1 B6): the plan the caller counts for; my claims of another plan (the one being replaced) give no
    // place in the order. null: whatever plan I published.
    public ShareCount Count(string me, string item, ShareStock st, long nowMs, string forSource = null)
        => CountCore(me, item, st, nowMs, forSource, replaceStationBacked: false, 0, 0, 0, 0, out _, out _);

    // Report-only share count that replaces stale published station backed shares with this report's station shares.
    public ShareCount CountWithStationShares(
        string me,
        string item,
        ShareStock st,
        long nowMs,
        int stationMyNow,
        int stationMyComing,
        int stationOthersNow,
        int stationOthersComing,
        out int chestBackedNowAll,
        out int owedFree,
        string forSource = null)
        => CountCore(me, item, st, nowMs, forSource, replaceStationBacked: true, stationMyNow, stationMyComing, stationOthersNow, stationOthersComing, out chestBackedNowAll, out owedFree);

    private ShareCount CountCore(
        string me,
        string item,
        ShareStock st,
        long nowMs,
        string forSource,
        bool replaceStationBacked,
        int stationMyNow,
        int stationMyComing,
        int stationOthersNow,
        int stationOthersComing,
        out int chestBackedNowAll,
        out int owedFree)
    {
        var c = new ShareCount();
        st = st ?? new ShareStock();
        c.StockNow = Math.Max(0, st.ChestNow) + Math.Max(0, st.StationNow);
        int owedOthers = 0, owedForBacked = 0;
        foreach (var o in _owed)
        {
            if (o.Item != item || o.Member == me) continue;
            owedOthers += o.Count;
            // 검수 impl-1 B2: what another carries for its owner (ForMember) is that owner's backed share still to come, not a free one
            if (o.ForMember != "") { owedForBacked += o.Count; if (o.ForMember == me) c.MyBacked += o.Count; else c.OthersBacked += o.Count; }
        }
        owedFree = Math.Max(0, owedOthers - owedForBacked);
        c.Coming = Math.Max(0, st.StationComing) + owedOthers;   // I3: owed on its way to a chest is coming, not stock
        foreach (var f in _inFlight) if (f.Item == item && f.Member != me && f.UntilMs > nowMs) c.InFlightOthers += f.N;
        int backedNowAll = 0, backedAll = owedForBacked;
        chestBackedNowAll = 0;
        var mine = Get(me);
        ShareClaim myClaim = mine == null || forSource != null && mine.Source != forSource ? null : mine.Claims.Find(x => x.Item == item);
        foreach (var m in _m.Values)
        {
            foreach (var b in m.Backed)
            {
                if (b.Item != item) continue;
                bool isChest = (b.Where ?? "").StartsWith("chest:", StringComparison.Ordinal);
                if (replaceStationBacked && !isChest) continue;
                int bc, bn;
                if (replaceStationBacked)
                {
                    bc = Math.Max(0, b.Count);
                    bn = Math.Max(0, Math.Min(b.Now, bc));
                }
                else
                {
                    // 실기 1판 D3: no more than the station holds of it now / in all as the stock says
                    bc = b.Count; bn = b.Now;
                    if (!string.IsNullOrEmpty(b.Where) && st.AtStation.TryGetValue(b.Where, out int atS)) bc = Math.Min(bc, Math.Max(0, atS));
                    if (!string.IsNullOrEmpty(b.Where) && st.StationOut.TryGetValue(b.Where, out int outS)) bn = Math.Min(bn, Math.Max(0, outS));
                    bn = Math.Min(bn, bc);
                }
                backedAll += bc; backedNowAll += bn;
                if (isChest) chestBackedNowAll += bn;
                if (m.Member == me) { c.MyBacked += bc; c.MyBackedNow += bn; if (isChest) c.MyBackedChestNow += bn; } else c.OthersBacked += bc;
            }
            if (m.Member == me) continue;
            foreach (var cl in m.Claims)
                if (cl.Item == item && (myClaim == null || Earlier(cl, m.Index, myClaim, mine.Index))) c.OthersClaim += cl.Count;
        }
        foreach (var (d, now) in DepositNow(item, st))
        {
            backedAll += now; backedNowAll += now; chestBackedNowAll += now;
            if (d.Owner == me) { c.MyBacked += now; c.MyBackedNow += now; c.MyBackedChestNow += now; } else c.OthersBacked += now;
        }
        if (replaceStationBacked)
        {
            int smn = Math.Max(0, stationMyNow), smc = Math.Max(0, stationMyComing);
            int son = Math.Max(0, stationOthersNow), soc = Math.Max(0, stationOthersComing);
            backedNowAll += smn + son;
            backedAll += smn + smc + son + soc;
            c.MyBacked += smn + smc;
            c.MyBackedNow += smn;
            c.OthersBacked += son + soc;
        }
        // every backed share is out of the pool (mine too: the user adds MyBacked — 2-2 · N-4 'Usable + MyBacked')
        c.UsableNow = Math.Max(0, c.StockNow - c.InFlightOthers - backedNowAll - c.OthersClaim);
        c.UsableWithComing = Math.Max(0, c.StockNow + c.Coming - c.InFlightOthers - backedAll - c.OthersClaim);
        c.Detail = st.Detail ?? "";
        return c;
    }
    // N-4: the budget a plan walk spends — Now pocket (the chests a take walks to) = UsableNow + MyBackedChestNow (검수 impl-1 A3: not my
    // backed output in a furnace), Station pocket = UsableWithComing + MyBacked; Near pocket (the chests beside a station a recipe button
    // draws from) = MineChestNow of nearStockOf's stock (null: the Now pocket)
    public ShareBudget Budget(string me, IEnumerable<string> items, Func<string, ShareStock> stockOf, long nowMs, string forSource = null, Func<string, ShareStock> nearStockOf = null)
    {
        var now = new Dictionary<string, int>(StringComparer.Ordinal); var wc = new Dictionary<string, int>(StringComparer.Ordinal);
        var near = new Dictionary<string, int>(StringComparer.Ordinal);
        var station = new Dictionary<string, int>(StringComparer.Ordinal);
        if (items != null)
            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(it) || now.ContainsKey(it)) continue;
                var st = stockOf?.Invoke(it);
                var c = Count(me, it, st, nowMs, forSource);
                now[it] = c.MineChestNow; wc[it] = c.MineWithComing;
                near[it] = nearStockOf == null ? c.MineChestNow : Count(me, it, nearStockOf(it), nowMs, forSource).MineChestNow;
                // K1: a station whose output and coming are all others' backed share gives a take there nothing, whatever the chests hold
                if (st != null)
                    foreach (var kv in st.AtStation)
                    {
                        BackedAt(me, it, kv.Key, out _, out _, out int on, out int oc);
                        station[ShareBudget.StationKey(kv.Key, it)] = Math.Max(0, kv.Value - on - oc);
                    }
            }
        return new ShareBudget(now, wc, station, near);
    }

    // ---- 2-4: a take sent and not yet confirmed
    public void NoteSent(string member, string item, string where, int n, long nowMs)
    { if (n > 0) _inFlight.Add(new ShareInFlight { Member = member, Item = item, Where = where ?? "", N = n, UntilMs = nowMs + (long)(AIShareRules.InFlightSeconds * 1000f) }); }
    public void Confirmed(string member, string where) => _inFlight.RemoveAll(f => f.Member == member && f.Where == (where ?? ""));
    public int InFlightOthers(string me, string item, long nowMs) { int n = 0; foreach (var f in _inFlight) if (f.Item == item && f.Member != me && f.UntilMs > nowMs) n += f.N; return n; }
    // 공용 용광로 순서 4-2: the takes of item sent at one station and not confirmed yet, every member's (the order book's read counts them as taken)
    public List<(string member, int n)> InFlightAt(string item, string where, long nowMs)
    {
        var l = new List<(string, int)>();
        foreach (var f in _inFlight) if (f.Item == item && f.Where == (where ?? "") && f.UntilMs > nowMs) l.Add((f.Member, f.N));
        return l;
    }

    // ---- 실기 1판 D1: my chest takes the board does not show yet (one chest-take step takes again before my tick uploads the chest)
    public void NoteChestTake(string member, string item, string chest, int n, int boardN, long nowMs)
    { if (n > 0 && !string.IsNullOrEmpty(item) && !string.IsNullOrEmpty(chest)) _chestTakes.Add(new ShareChestTake { Member = member, Item = item, Chest = chest, N = n, BoardN = Math.Max(0, boardN), UntilMs = nowMs + (long)(AIShareRules.ChestTakeSeenSeconds * 1000f) }); }
    // what member took of item out of chest while the board said boardNow of it there (a record made under another board count is
    // seen by the board since: dropped; so is one older than ChestTakeSeenSeconds)
    // 기지 자원 동기화 K2b (review R1, design.md 개정 1 2-3 #29): the base stock table read this chest from the server (a full read of its
    // base or the chest alone) — the board shows it now, which is what every record of a take from it waited for: all of them go,
    // whoever took. Returns how many went.
    public int ChestRead(string chest) => string.IsNullOrEmpty(chest) ? 0 : _chestTakes.RemoveAll(t => t.Chest == chest);
    public int UnseenChestTake(string member, string item, string chest, int boardNow, long nowMs)
    {
        _chestTakes.RemoveAll(t => t.UntilMs <= nowMs || t.Member == member && t.Chest == chest && t.Item == item && t.BoardN != Math.Max(0, boardNow));
        int n = 0;
        foreach (var t in _chestTakes) if (t.Member == member && t.Item == item && t.Chest == chest) n += t.N;
        return n;
    }
    public int UnseenChestTakeReadOnly(string member, string item, string chest, int boardNow, long nowMs)
    {
        int b = Math.Max(0, boardNow);
        int n = 0;
        foreach (var t in _chestTakes)
            if (t.UntilMs > nowMs && t.Member == member && t.Item == item && t.Chest == chest && t.BoardN == b) n += t.N;
        return n;
    }

    // ---- owed (M1 · R3)
    // test: a TEST ONLY entry (/ai <member> share owe) — kept apart from the real ones so ClearTestOwed drops only it.
    // from (공용 다기지 검수 L1): the station it came out of — entries of different stations stay apart (each goes back to its own
    // station's base); the words show them summed (OwedSummed)
    // sort (상자분류정리 K7): a sort carry row (ShareOwed.Sort; never merged with a row that is not one — 재검수 B'11)
    public void AddOwed(string member, string item, int n, string forMember, string toChest, string why, long nowMs, bool test = false, string from = null, bool sort = false, bool fromOrder = false)
    {
        if (n <= 0 || string.IsNullOrEmpty(item)) return;
        forMember = forMember ?? ""; from = from ?? "";
        var o = _owed.Find(x => x.Member == member && x.Item == item && x.ForMember == forMember && x.Test == test && x.From == from && x.Sort == sort && x.FromOrder == fromOrder);
        if (o != null) { o.Count += n; if (!string.IsNullOrEmpty(toChest)) o.ToChest = toChest; if (!string.IsNullOrEmpty(why)) o.Why = why; return; }
        _owed.Add(new ShareOwed { Member = member, Item = item, Count = n, ForMember = forMember, ToChest = toChest ?? "", Why = why ?? "", SinceMs = nowMs, Test = test, From = from, Sort = sort, FromOrder = fromOrder });
    }
    // TEST ONLY (/ai <member> share owe clear): member's test-marked entries go (what is left of them); the real ones stay.
    // Returns how many units were dropped.
    public int ClearTestOwed(string member)
    {
        int n = 0;
        foreach (var o in _owed) if (o.Member == member && o.Test) n += o.Count;
        _owed.RemoveAll(o => o.Member == member && o.Test);
        return n;
    }
    // every owed entry of item in member's bag — another's share and surplus alike (what the deposit steps carry, CapOwed)
    public int OwedCount(string member, string item) { int n = 0; foreach (var o in _owed) if (o.Member == member && o.Item == item) n += o.Count; return n; }
    // impl-5-share-review K6: only what is another's share (ForMember set) — the part member must not use itself. Surplus (ForMember
    // "") is shared and member is a member too: it is only carried to a chest when it can be, never kept from member's own use.
    // 상자분류정리 K7 (5-1): a sort carry too — it goes to its role chest, my plan does not use it
    public int OwedForOthers(string member, string item) { int n = 0; foreach (var o in _owed) if (o.Member == member && o.Item == item && (o.ForMember != "" || o.Sort)) n += o.Count; return n; }
    public List<ShareOwed> Owed(string member) => _owed.FindAll(o => o.Member == member);
    // 공용 다기지 검수 L1: member's owed for the words (team.members.owed, mine_owed, the shared rows, logs) — one per item and owner,
    // summed over the stations they came out of, in the ledger's order (the words as before the entries were kept per station)
    public List<ShareOwed> OwedSummed(string member)
    {
        var l = new List<ShareOwed>();
        foreach (var o in _owed)
        {
            if (o.Member != member || o.Sort) continue;   // 상자분류정리 K7 (6장): a sort carry is not in the words (the sort's progress is not reported)
            var s = l.Find(x => x.Item == o.Item && x.ForMember == o.ForMember && x.FromOrder == o.FromOrder);   // 공용 용광로 순서 4-6: an order move stays its own row
            if (s != null) { s.Count += o.Count; continue; }
            l.Add(new ShareOwed { Member = o.Member, Item = o.Item, ForMember = o.ForMember, Count = o.Count, ToChest = o.ToChest, Why = o.Why, SinceMs = o.SinceMs, Test = o.Test, From = o.From, FromOrder = o.FromOrder });
        }
        return l;
    }
    public int BagLessOwed(string member, string item, int bag) => Math.Max(0, bag - OwedForOthers(member, item));   // K6
    // 공용 용광로 순서 6-2: what other members carry for owner of item moved by the order book (its reservation still in their bags)
    // from (고침 1, 하4): that station's order moves only (null: every station)
    public string OrderOwedChest(string owner, string item, string from = null) { foreach (var o in _owed) if (o.ForMember == owner && o.FromOrder && o.Item == item && (from == null || o.From == from) && !string.IsNullOrEmpty(o.ToChest)) return o.ToChest; return null; }
    public int OrderOwedFor(string owner, string item, string from = null) { int n = 0; foreach (var o in _owed) if (o.ForMember == owner && o.FromOrder && o.Item == item && (from == null || o.From == from) && o.Member != owner) n += o.Count; return n; }
    // 고침 1 (review-impl 꼭1): owner's order deposits of item (from that station; null: every one) per chest — whole (what was deposited and not
    // taken: whether some is there) and cut to the board's count of the chest (DepositNow: the board may still show the count before the deposit)
    public List<(string chest, int cut, int whole)> OrderDeposits(string owner, string item, ShareStock st, string from = null)
    {
        var res = new List<(string, int, int)>();
        foreach (var (d, now) in DepositNow(item, st))
        {
            if (d.Owner != owner || !d.FromOrder || d.Count <= 0 || from != null && d.From != from) continue;
            int i = res.FindIndex(c => c.Item1 == d.Chest);
            if (i < 0) res.Add((d.Chest, now, d.Count)); else res[i] = (d.Chest, res[i].Item2 + now, res[i].Item3 + d.Count);
        }
        return res;
    }
    // impl-5-share-review 8 (검수 impl-2 A1): member gave n of item to receiver, or dropped them (receiver null / "") — confirmed.
    // Only what was the receiver's own share is handed over by a give (its entries shrink by up to n); for the rest the bag just
    // shrank: the ledger no higher than the bag after (CapOwed, surplus first). A give to a third party never takes another's
    // share out of the ledger while the bag still holds it; a drop is CapOwed only. Returns the cut in all.
    public int GaveAway(string member, string item, int n, string receiver, int bagAfter)
    {
        if (n <= 0 || string.IsNullOrEmpty(item)) return 0;
        int done = 0;
        if (!string.IsNullOrEmpty(receiver))
        {
            int left = n;
            foreach (var o in _owed)
            {
                if (left <= 0) break;
                if (o.Member != member || o.Item != item || o.ForMember == "" || !string.Equals(o.ForMember, receiver, StringComparison.OrdinalIgnoreCase)) continue;
                int cut = Math.Min(left, o.Count); o.Count -= cut; left -= cut; done += cut;
            }
            _owed.RemoveAll(o => o.Count <= 0);
        }
        return done + CapOwed(member, item, bagAfter);
    }
    // 커밋 6: the owed entries of item no higher than the bag holds (surplus cut first, then the smaller entries); returns the cut
    public int CapOwed(string member, string item, int bag)
    {
        int over = OwedCount(member, item) - Math.Max(0, bag);
        if (over <= 0) return 0;
        var l = _owed.FindAll(o => o.Member == member && o.Item == item);
        l.Sort((a, b) => (a.ForMember == "" ? 0 : 1) != (b.ForMember == "" ? 0 : 1) ? (a.ForMember == "" ? 0 : 1) - (b.ForMember == "" ? 0 : 1) : a.Count - b.Count);
        int left = over;
        foreach (var o in l) { if (left <= 0) break; int cut = Math.Min(left, o.Count); o.Count -= cut; left -= cut; }
        _owed.RemoveAll(o => o.Count <= 0);
        return over - left;
    }
    // A store of n of item into chest was confirmed. Only a chest of the shared base counts (review-2 3절). Another's share
    // goes first (more backed first: the larger entry), then surplus; what was another's becomes its DepositFor.
    // rank (공용 다기지 검수 L1): the lower first, before all the rest — the entries that go back to the chest's base, then those of no
    // known base, then those of another base (null: all alike, as before)
    public int StoreConfirmed(string member, string item, int n, string chest, bool inBase, long nowMs, Func<ShareOwed, int> rank = null)
    {
        if (!inBase || n <= 0) return 0;
        var mine = _owed.FindAll(o => o.Member == member && o.Item == item);
        var rk = new Dictionary<ShareOwed, int>(); foreach (var o in mine) rk[o] = rank == null ? 0 : rank(o);
        // 공용 용광로 순서 4-6 (하1): an order move for its owner (FromOrder ForMember) first of all — its reservation; then as before
        int Fo(ShareOwed o) => o.FromOrder && o.ForMember != "" ? 0 : 1;   // 고침 1 (하6): after the base rank — an order move goes back to its own base's chest first
        mine.Sort((a, b) => rk[a] != rk[b] ? rk[a].CompareTo(rk[b]) : Fo(a) != Fo(b) ? Fo(a) - Fo(b) : (a.ForMember == "" ? 1 : 0) != (b.ForMember == "" ? 1 : 0) ? (a.ForMember == "" ? 1 : 0) - (b.ForMember == "" ? 1 : 0) : b.Count != a.Count ? b.Count - a.Count : a.SinceMs.CompareTo(b.SinceMs));
        int left = n, done = 0;
        foreach (var o in mine)
        {
            if (left <= 0) break;
            int cut = Math.Min(left, o.Count);
            o.Count -= cut; left -= cut; done += cut;
            if (o.ForMember != "")
            {
                string dFrom = o.FromOrder ? o.From ?? "" : "";
                var d = _depFor.Find(x => x.Owner == o.ForMember && x.Item == item && x.Chest == (chest ?? "") && x.FromOrder == o.FromOrder && x.From == dFrom);
                if (d != null) d.Count += cut;
                else _depFor.Add(new ShareDepositFor { Owner = o.ForMember, Item = item, Chest = chest ?? "", By = member, Count = cut, SinceMs = nowMs, FromOrder = o.FromOrder, From = dFrom });
            }
        }
        _owed.RemoveAll(o => o.Count <= 0);
        return done;
    }
    public List<ShareDepositFor> DepositFor(string owner) => _depFor.FindAll(d => d.Owner == owner);
    // 검수 impl-2 B-1: member's deposit of item did not go — its surplus of it (ForMember "") is let go (stays in the bag as anyone's,
    // the tidy may still store it); another's share stays owed. Returns how many were let go.
    public int DropSurplus(string member, string item)
    {
        int n = 0;
        foreach (var o in _owed) if (o.Member == member && o.Item == item && o.ForMember == "" && !o.Sort) n += o.Count;
        _owed.RemoveAll(o => o.Member == member && o.Item == item && o.ForMember == "" && !o.Sort);   // 상자분류정리 K7 (5-1): a sort carry is never let go (the next deposit puts it)
        return n;
    }
    // 검수 impl-1 B3: each deposit of item with what of it its chest holds now — per chest, the earlier deposits first, no more
    // than the chest holds (someone may have used it); whole when the stock does not know the chests
    public List<(ShareDepositFor d, int now)> DepositNow(string item, ShareStock st)
    {
        var res = new List<(ShareDepositFor, int)>();
        var left = new Dictionary<string, int>(StringComparer.Ordinal);
        var l = _depFor.FindAll(d => d.Item == item && d.Count > 0);
        l.Sort((a, b) => a.SinceMs.CompareTo(b.SinceMs));
        foreach (var d in l)
        {
            int now = d.Count;
            if (st != null && st.ChestsKnown)
            {
                if (!left.TryGetValue(d.Chest ?? "", out int n)) n = st.InChest.TryGetValue(d.Chest ?? "", out int c) ? Math.Max(0, c) : 0;
                now = Math.Min(d.Count, n); left[d.Chest ?? ""] = n - now;
            }
            res.Add((d, now));
        }
        return res;
    }
    // 검수 impl-1 B3: the owner took n of item out of a chest — its deposits of that item shrink (that chest first)
    // 공용 용광로 순서 4-6: a pickup step's take shrinks the order book deposits first; any other take the old ones first (neither takes the
    // other's reservation early). Off: no FromOrder deposit exists — the order as before
    public int TakeConfirmed(string owner, string item, int n, string chest, bool pickup = false) => TakeConfirmed(owner, item, n, chest, pickup, out _);
    // orderCut (고침 1, review-impl 하3): of it, what came off the order book deposits (the book's moved share goes back by that only)
    public int TakeConfirmed(string owner, string item, int n, string chest, bool pickup, out int orderCut)
    {
        orderCut = 0;
        if (n <= 0 || string.IsNullOrEmpty(item)) return 0;
        var l = _depFor.FindAll(d => d.Owner == owner && d.Item == item);
        int Kind(ShareDepositFor d) => d.FromOrder == pickup ? 0 : 1;
        l.Sort((a, b) => Kind(a) != Kind(b) ? Kind(a) - Kind(b) : (a.Chest == chest ? 0 : 1) != (b.Chest == chest ? 0 : 1) ? (a.Chest == chest ? 0 : 1) - (b.Chest == chest ? 0 : 1) : a.SinceMs.CompareTo(b.SinceMs));
        int left = n, done = 0;
        foreach (var d in l) { if (left <= 0) break; int cut = Math.Min(left, d.Count); d.Count -= cut; left -= cut; done += cut; if (d.FromOrder) orderCut += cut; }
        _depFor.RemoveAll(d => d.Count <= 0);
        return done;
    }
    // 검수 impl-1 B4: what was deposited for owner as backed shares keyed by their chest (Derive lets them cover its draws;
    // never published as Backed — Count reads the deposits themselves)
    public List<ShareBacked> DepositBacked(string owner)
    {
        var res = new List<ShareBacked>();
        foreach (var d in _depFor) if (d.Owner == owner && d.Count > 0) res.Add(new ShareBacked { Member = owner, Item = d.Item, Where = d.Chest ?? "", Count = d.Count, Now = d.Count, Why = (d.By ?? "") + "이 맡겨 줌" });
        return res;
    }
    // 2-2: the backed shares of item at one station (its key) — mine and the others', there now and still to come
    public void BackedAt(string me, string item, string where, out int myNow, out int myComing, out int othersNow, out int othersComing)
    {
        myNow = myComing = othersNow = othersComing = 0;
        foreach (var m in _m.Values)
            foreach (var b in m.Backed)
            {
                if (b.Item != item || b.Where != where) continue;
                int now = Math.Max(0, Math.Min(b.Now, b.Count)), coming = Math.Max(0, b.Count - now);
                if (m.Member == me) { myNow += now; myComing += coming; } else { othersNow += now; othersComing += coming; }
            }
    }
    // 2-2 · 2-4 (review-2 3절): whose the n of item a take moved out beyond my share are — with othersBackedHere (a clear: the
    // output had to go) the others' backed shares at that station first; then the others' claims on it, the one with more
    // backed first, then the claim order, each no more than its claim less what was already deposited or is owed for it;
    // the rest is surplus (Member "").
    public List<(string Member, int N)> DepositOwners(string me, string item, int n, string where, bool othersBackedHere)
    {
        var res = new List<(string, int)>(); int left = Math.Max(0, n);
        var given = new Dictionary<string, int>(StringComparer.Ordinal);
        void Give(string who, int k) { if (k <= 0) return; res.Add((who, k)); left -= k; given[who] = (given.TryGetValue(who, out int g) ? g : 0) + k; }
        if (othersBackedHere)
            foreach (var m in _m.Values)
            {
                if (m.Member == me) continue;
                foreach (var b in m.Backed) if (left > 0 && b.Item == item && b.Where == where) Give(m.Member, Math.Min(left, Math.Max(0, b.Now)));
            }
        int BackedOf(ShareMember m) { int t = 0; foreach (var b in m.Backed) if (b.Item == item) t += b.Count; return t; }
        var cl = new List<(ShareMember m, ShareClaim c)>();
        foreach (var m in _m.Values) if (m.Member != me) foreach (var c in m.Claims) if (c.Item == item && c.Count > 0) cl.Add((m, c));
        cl.Sort((a, b) => BackedOf(b.m) != BackedOf(a.m) ? BackedOf(b.m) - BackedOf(a.m) : Earlier(a.c, a.m.Index, b.c, b.m.Index) ? -1 : 1);
        foreach (var (m, c) in cl)
        {
            if (left <= 0) break;
            int had = 0; foreach (var d in _depFor) if (d.Owner == m.Member && d.Item == item) had += d.Count;
            foreach (var o in _owed) if (o.ForMember == m.Member && o.Item == item) had += o.Count;
            int room = c.Count - had - (given.TryGetValue(m.Member, out int g) ? g : 0);
            Give(m.Member, Math.Min(left, Math.Max(0, room)));
        }
        if (left > 0) res.Add(("", left));
        return res;
    }
    private void MergeOwed()
    {
        for (int i = 0; i < _owed.Count; i++)
            for (int j = _owed.Count - 1; j > i; j--)
                if (_owed[j].Member == _owed[i].Member && _owed[j].Item == _owed[i].Item && _owed[j].ForMember == _owed[i].ForMember && _owed[j].Test == _owed[i].Test && _owed[j].From == _owed[i].From && _owed[j].Sort == _owed[i].Sort && _owed[j].FromOrder == _owed[i].FromOrder) { _owed[i].Count += _owed[j].Count; _owed.RemoveAt(j); }
    }
    // ---- 상자분류정리 K7 (design 5-1 · 5-4): the sort's reads of the ledger (nothing here is used while chestsort is off: no Sort row is made)
    // member's sort carry of item ("" / null: every item)
    public int SortOwed(string member, string item = null) { int n = 0; foreach (var o in _owed) if (o.Sort && o.Member == member && (string.IsNullOrEmpty(item) || o.Item == item)) n += o.Count; return n; }
    public List<ShareOwed> SortRows(string member) => _owed.FindAll(o => o.Sort && o.Member == member);
    public bool HasSort { get { foreach (var o in _owed) if (o.Sort) return true; return false; } }
    // review-k7 L1: a cheap mark of member's sort carry rows (changes when one is added, grows, shrinks or goes) — no allocation, every tick
    public int SortSig(string member) { unchecked { int h = 17, n = 0; foreach (var o in _owed) if (o.Sort && o.Member == member) { n++; h = h * 31 + (o.Item ?? "").GetHashCode(); h = h * 31 + o.Count; } return h * 31 + n; } }
    // chestsort turned off (재검수 B'12): every sort carry becomes a plain surplus row (merged with one of the same key); returns how many rows
    // 안 쓰는 물건 정리 X7b (design 5-2 '맞지 않을 때 정리'): n of member's sort carry of item end (the carried piece changed: it is the member's
    // own now, never deposited as a carry); returns how many went
    public int DropSort(string member, string item, int n, long nowMs)
    {
        int done = 0;
        foreach (var o in _owed) if (o.Sort && o.Member == member && o.Item == item && done < n) { int k = Math.Min(o.Count, n - done); o.Count -= k; done += k; }
        _owed.RemoveAll(o => o.Sort && o.Count <= 0);
        return done;
    }
    public int ClearSort()
    {
        int n = 0; foreach (var o in _owed) if (o.Sort) { o.Sort = false; n++; }
        if (n > 0) MergeOwed();
        return n;
    }
    // 5-4: where another member's take is under way — a take sent and not seen (InFlight) or a chest take the board does not show yet
    // (ChestTake); the wheres / chest keys as they were noted
    public List<string> BusyWheres(string me, long nowMs)
    {
        var l = new List<string>();
        foreach (var f in _inFlight) if (f.Member != me && f.UntilMs > nowMs && !string.IsNullOrEmpty(f.Where)) l.Add(f.Where);
        foreach (var t in _chestTakes) if (t.Member != me && t.UntilMs > nowMs && !string.IsNullOrEmpty(t.Chest)) l.Add(t.Chest);
        return l;
    }
    // 5-4: the shares tied to a chest — what was deposited there for a member, and a member's backed share there (where, item)
    public List<(string where, string item)> ChestShares()
    {
        var l = new List<(string, string)>();
        foreach (var d in _depFor) if (d.Count > 0 && !string.IsNullOrEmpty(d.Chest)) l.Add((d.Chest, d.Item));
        foreach (var m in _m.Values) foreach (var b in m.Backed) if (b.Count > 0 && (b.Where ?? "").StartsWith("chest:", StringComparison.Ordinal)) l.Add((b.Where, b.Item));
        return l;
    }
    // N-4: the owner was seen using that item (craft · put · give confirmed): its DepositFor of it goes
    public void NoteUsed(string owner, string item) => _depFor.RemoveAll(d => d.Owner == owner && d.Item == item);
}

// Immutable snapshot of plan claims released after no progress.
public sealed class ShareClaimsReleasedNote : IEventPayload
{
    private static readonly IReadOnlyList<(string Item, int Count)> EmptyClaims = Array.AsReadOnly(new (string, int)[0]);

    public string Member { get; }
    public string Source { get; }
    public int StalledMin { get; }
    public IReadOnlyList<(string Item, int Count)> Claims { get; }

    public ShareClaimsReleasedNote(string member, string source, int stalledMin, IReadOnlyList<(string Item, int Count)> claims)
    {
        Member = member ?? "";
        Source = source ?? "";
        StalledMin = stalledMin;
        if (claims == null || claims.Count == 0)
        {
            Claims = EmptyClaims;
        }
        else
        {
            var copy = new (string, int)[claims.Count];
            for (int i = 0; i < claims.Count; i++) copy[i] = (claims[i].Item ?? "", claims[i].Count);
            Claims = Array.AsReadOnly(copy);
        }
    }
}

// N-4 · 1-7: what a plan walk may draw from shared stock, two pockets per item. Taking from Now lowers both (what is
// there now is part of what will be); taking from Station lowers the station pocket and Now no higher than it.
public sealed class ShareBudget
{
    private readonly Dictionary<string, int> _now, _wc, _st, _near;
    // near: the Near pocket (null: as the Now pocket — a stock with no chest left out of the walking one)
    public ShareBudget(IDictionary<string, int> now, IDictionary<string, int> withComing, IDictionary<string, int> station = null, IDictionary<string, int> near = null)
    {
        _now = now == null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(now, StringComparer.Ordinal);
        _wc = withComing == null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(withComing, StringComparer.Ordinal);
        _st = station == null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(station, StringComparer.Ordinal);
        foreach (var k in new List<string>(_now.Keys)) { if (!_wc.ContainsKey(k)) _wc[k] = _now[k]; else if (_wc[k] < _now[k]) _wc[k] = _now[k]; }
        _near = near == null ? new Dictionary<string, int>(_now, StringComparer.Ordinal) : new Dictionary<string, int>(near, StringComparer.Ordinal);
        foreach (var k in _now.Keys) if (!_near.ContainsKey(k) || _near[k] < _now[k]) _near[k] = _now[k];
    }
    public int Left(string item, ShareSource from) { var d = from == ShareSource.Now ? _now : from == ShareSource.Near ? _near : _wc; return item != null && d.TryGetValue(item, out int v) ? v : 0; }
    // a take from the walked chests spends the Near pocket too (those chests are beside some station as well); a draw beside a station
    // spends the walking pockets only for what it takes past the part of the Near pocket the walking one has not (the chests with no way)
    public int Take(string item, int want, ShareSource from)
    {
        if (string.IsNullOrEmpty(item) || want <= 0) return 0;
        int n = _now.TryGetValue(item, out int a) ? a : 0, w = _wc.TryGetValue(item, out int b) ? b : 0, nr = _near.TryGetValue(item, out int c) ? c : n;
        int got;
        if (from == ShareSource.Now) { got = Math.Min(want, n); n -= got; w -= got; nr -= got; }
        else if (from == ShareSource.Near) { got = Math.Min(want, nr); int past = Math.Max(0, got - Math.Max(0, nr - n)); nr -= got; n -= past; w -= past; }
        else { got = Math.Min(want, w); w -= got; n = Math.Min(n, w); }
        _now[item] = Math.Max(0, n); _wc[item] = Math.Max(0, w); _near[item] = Math.Max(Math.Max(0, nr), _now[item]);
        return got;
    }
    public ShareBudget Copy() => new ShareBudget(_now, _wc, _st, _near);
    // impl-5-share-review K1: the station pocket at one station — no more than that station's output and coming less the others'
    // backed share there (a station the board does not know: the item's pocket only). The walk passes the station of a smelt take.
    public static string StationKey(string station, string item) => (station ?? "") + "|" + (item ?? "");
    public int Left(string item, ShareSource from, string station)
    {
        int l = Left(item, from);
        return from == ShareSource.Station && station != null && _st.TryGetValue(StationKey(station, item), out int c) ? Math.Min(l, c) : l;
    }
    public int Take(string item, int want, ShareSource from, string station)
    {
        string k = StationKey(station, item);
        bool capped = from == ShareSource.Station && station != null && _st.ContainsKey(k);
        if (capped) want = Math.Min(want, _st[k]);
        int got = Take(item, want, from);
        if (capped) _st[k] = Math.Max(0, _st[k] - got);
        return got;
    }
}

public static class AIShareClaims
{
    // 1-3-1: the claims of one member's plan from the walk record — ① the shared draws from step current to the scope's
    // end, ② less what my backed shares cover (a station draw by a backed share at that station; a chest / near draw by
    // what was deposited for me — chest-keyed backed shares; deviation: the design names station draws only, a chest draw
    // the owner's DepositFor already covers would count twice), ③ the rest = one claim per item at its first step.
    // inShared (impl-5-share-review S1 · K7): whether a draw comes from a shared base place the board knows (a base chest someone
    // opened, a base station, the chests beside a base station); a draw from elsewhere (a chest outside the base, one nobody
    // opened, a workbench outside the base) makes no claim. null: every draw counts.
    public static List<ShareClaim> Derive(string member, string source, ShareWalk walk, IList<PlanStep> steps, int current, ClaimScopeKind scope, int k, IList<ShareBacked> backedMine, Func<ShareDraw, bool> inShared = null)
    {
        var res = new List<ShareClaim>();
        if (walk == null || steps == null) return res;
        int end = AIShareRules.ScopeEnd(steps, current, scope, k);
        if (end < 0) return res;
        var cover = new List<(string item, string where, bool chest, int left)>();
        if (backedMine != null) foreach (var b in backedMine) if (b != null && b.Count > 0) cover.Add((b.Item, b.Where ?? "", (b.Where ?? "").StartsWith("chest:", StringComparison.Ordinal), b.Count));
        var by = new Dictionary<string, ShareClaim>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var d in walk.Draws)
        {
            if (d.PlanAdded || d.N <= 0 || d.Step < current || d.Step > end || inShared != null && !inShared(d)) continue;
            int n = d.N;
            // 검수 impl-1 B4: a station draw is covered by my backed share at that station first, then by what was deposited for me
            // (a chest-keyed backed share: the same results, moved to a chest); a chest / near draw by the deposits only
            for (int pass = 0; pass < 2 && n > 0; pass++)
                for (int i = 0; i < cover.Count && n > 0; i++)
                {
                    var c = cover[i];
                    if (c.item != d.Item || c.left <= 0) continue;
                    bool fits = d.Source == ShareDraw.Station ? (pass == 0 ? !c.chest && c.where == d.Where : c.chest) : pass == 1 && c.chest;
                    if (!fits) continue;
                    int cut = Math.Min(n, c.left); n -= cut; cover[i] = (c.item, c.where, c.chest, c.left - cut);
                }
            if (n <= 0) continue;
            if (!by.TryGetValue(d.Item, out var cl))
            {
                by[d.Item] = cl = new ShareClaim { Member = member, Item = d.Item, Source = source ?? "", Step = d.Step, StepText = d.Step >= 0 && d.Step < steps.Count ? steps[d.Step].Text : "" };
                order.Add(d.Item);
            }
            cl.Count += n;
            if (d.Step < cl.Step) { cl.Step = d.Step; cl.StepText = steps[d.Step].Text; }
        }
        foreach (var it in order) res.Add(by[it]);
        return res;
    }

    // 1-3-3 ①: what is left of my put at a station — min(Expected − Taken, out + still to come); none when my running
    // plan has no take of it (then it is free, 합의 2)
    public static int BackedLeft(int expected, int taken, int outNow, int coming, bool planTakes)
        => planTakes ? Math.Max(0, Math.Min(expected - taken, Math.Max(0, outNow) + Math.Max(0, coming))) : 0;
    // 공용 게시 틈 (2026-11-14): my own backed share at a station as my record and my look say it now — left = BackedLeft by my put record
    // and the station now (still to come with the piece in process), Now = min(left, out) — in place of my last publish's. A take checks
    // before that tick's publish (AIBody: the goal, then AIShare.Tick); both members publish Now = min(left, out), so one bar is often both
    // members' Now, and when the other took it my published Now fell out of the output and my share was gone at that check (TE2 4+4 /
    // 12+4 · SP sim: Done 3/4). Only my own share can be read so: the others' stays their publish (SmeltTakeFresh re-splits it by the look).
    // mine (검수 1 R1): I have a put record of that result there and my running plan still takes it (AIShare.PutBacked's own test) —
    // not 'my last publish held one': a publish in the D6 gap (out 0, input 0) held none, and at the bar's first frame the check (before
    // that tick's publish) left my share out → Done '11개, 1개 모자람' whenever another member held CopperBar at all. false: as published.
    public static void MineFresh(bool mine, int left, int outNow, ref int myNow, ref int myComing)
    {
        if (!mine) return;
        left = Math.Max(0, left);
        myNow = Math.Min(left, Math.Max(0, outNow)); myComing = left - myNow;
    }

    // 2-2 (M2 · R6 · N-1 · N-5): one take at station S of output O.
    // takeableMine = min(out − others' backed there now, UsableNow) + my backed share at S there now
    public static int TakeableMine(int outN, int othersBackedHereNow, int usableNow, int myBackedHereNow)
        => Math.Max(0, Math.Min(outN, Math.Min(Math.Max(0, outN - othersBackedHereNow), Math.Max(0, usableNow)) + Math.Max(0, myBackedHereNow)));
    // comingMine = min(still to come at S, UsableWithComing − UsableNow) + my backed share at S still to come (the design's
    // "+ 내 뒷받침 중 S에서 나올 것" counted it twice — review-2 3절: the pool already leaves every backed share out here, so
    // it is added once)
    // 검수 impl-1 B1: what is still to come here backed by others is not free either (all of a furnace's coming backed by
    // Claude: nothing comes for Grok — Empty, not a wait)
    public static int ComingMine(int comingHere, int usableNow, int usableWithComing, int myBackedHereComing, int othersBackedHereComing = 0)
        => Math.Max(0, Math.Min(Math.Max(0, comingHere - Math.Max(0, myBackedHereComing) - Math.Max(0, othersBackedHereComing)), Math.Max(0, usableWithComing - usableNow))) + Math.Max(0, Math.Min(comingHere, myBackedHereComing));
    // stepLeft: this step's count left (count) or its walk take left (no count, N-1); later: my later draws in scope (R4);
    // depositRoom: what the deposit chest can take (0: none, then only mine — 2-3). 검수 impl-1 B5 (N-5 '막음'): no take that only
    // deposits (mine 0), and the deposit never reaches others' backed share there now (othersBackedHereNow stays in the output)
    public static ShareSplit SplitTake(int outN, int room, int stepLeft, int later, bool counted, int takeableMine, int comingMine, bool inPlan, int depositRoom, int othersBackedHereNow = 0)
    {
        var s = new ShareSplit();
        outN = Math.Max(0, outN); room = Math.Max(0, room);
        int need = Math.Max(0, stepLeft) + Math.Max(0, later);
        s.Mine = Math.Max(0, Math.Min(need, Math.Min(takeableMine, Math.Min(room, outN))));
        s.Finishes = s.Mine >= Math.Max(0, stepLeft) || !counted && comingMine <= 0;
        int free = Math.Max(0, outN - Math.Max(0, othersBackedHereNow) - s.Mine);
        int dep = s.Finishes && inPlan && s.Mine > 0 ? Math.Min(Math.Max(0, depositRoom), free) : 0;
        s.Total = Math.Min(outN, Math.Min(room, s.Mine + dep));
        s.Deposit = s.Total - s.Mine;
        return s;
    }
    // 2-2 (I2): right before sending, with the slot's real count and the usable count now — the deposit shrinks first
    public static ShareSplit SplitAgain(ShareSplit prev, int outNow, int takeableNow, int room, int othersBackedHereNow = 0)
    {
        var s = new ShareSplit { Finishes = prev.Finishes };
        int cap = Math.Max(0, Math.Min(outNow, room));
        s.Mine = Math.Max(0, Math.Min(prev.Mine, Math.Min(takeableNow, cap)));
        s.Deposit = s.Mine <= 0 ? 0 : Math.Max(0, Math.Min(prev.Deposit, Math.Min(cap - s.Mine, outNow - Math.Max(0, othersBackedHereNow) - s.Mine)));   // B5
        s.Total = s.Mine + s.Deposit;
        return s;
    }

    // 2-3: the chest a deposit goes into — in my memory, a way known, inside the shared base; ① it holds the item ② opened
    // with a free slot ③ not opened ④ nearer the station ⑤ more free slots. Null when none (then only my share is taken).
    // 검수 impl-2 L12: a chest seen with no room for the item (Room 0: no free slot and its stacks of the item full) is never picked.
    // stack: the item's stack size (1 for an item that does not stack).
    // 기지 자원 동기화 K2a (R7): inBase — the base's own judgement (AIShareBases.InBase of that base; 기지범위-판정-통일 2026-11-26: the radius
    // overload, called by tests only, is gone)
    public static ShareChestSpot DepositChest(IList<ShareChestSpot> chests, Func<int, int, bool> inBase, float fromX, float fromY, int stack = RoomUnknown, Action<ShareChestSpot> onFull = null)
    {
        ShareChestSpot best = null; int bestRank = 0; float bestD = 0f;
        if (chests == null || inBase == null) return null;
        foreach (var c in chests)
        {
            if (c == null || !c.Known || !c.Route || !inBase(c.X, c.Y)) continue;
            if (Room(c, stack) <= 0) { onFull?.Invoke(c); continue; }
            int rank = c.HasItem > 0 ? 0 : c.Opened ? 1 : 2;
            float d = (c.X - fromX) * (c.X - fromX) + (c.Y - fromY) * (c.Y - fromY);
            if (best == null || rank < bestRank || rank == bestRank && (d < bestD || d == bestD && (c.Remembered && !best.Remembered || c.Remembered == best.Remembered && (c.Free > best.Free || c.Free == best.Free && string.CompareOrdinal(c.Key, best.Key) < 0))))
            { best = c; bestRank = rank; bestD = d; }
        }
        return best;
    }
    // 검수 impl-2 L12: how many of an item a chest takes as last seen — a chest not opened: not known (RoomUnknown, as many as one take
    // moves); opened: its free slots × stack + what its stacks of the item still take (count rounded up to whole stacks − count)
    public const int RoomUnknown = 9999;
    public static int Room(ShareChestSpot c, int stack = RoomUnknown)
    {
        if (c == null) return 0;
        if (!c.Opened) return RoomUnknown;
        stack = Math.Max(1, stack);
        long free = (long)Math.Max(0, c.Free) * stack;
        int has = Math.Max(0, c.HasItem);
        long onStacks = has > 0 && stack > 1 ? (stack - has % stack) % stack : 0;
        return (int)Math.Min(RoomUnknown, free + onStacks);
    }

    // Converts captured SmeltStationFact rows into deduplicated physical station reads for report share evaluation.
    public static List<ReportSmeltStation> StationsFromFacts(IList<SmeltStationFact> stations)
    {
        var list = new List<ReportSmeltStation>();
        if (stations == null) return list;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < stations.Count; i++)
        {
            var st = stations[i];
            if (st == null || st.FromLoadOnly || !st.HasView || string.IsNullOrEmpty(st.Key) || !seen.Add(st.Key)) continue;
            list.Add(new ReportSmeltStation(st.Key, st.InBase, st.OutItem, st.OutNow, st.PendingItem, st.Pending));
        }
        return list;
    }

    // Evaluates one item's report-only share count and usable furnace output/pending without mutating execution state.
    public static ReportItemShare EvaluateReportItemShare(
        ShareRegistry registry,
        ShareStock chestStock,
        IList<ReportSmeltStation> stations,
        string me,
        string item,
        long nowMs,
        bool smeltOrderOn,
        SmeltOrderBook order,
        Func<SmeltOrderEntry, SmeltLineState> orderStateOf,
        Func<string, string, int, int, int> peekTransit = null,
        Func<string, string, int, int, int, (bool mine, int left, int outNow)> putBackedOff = null,
        bool includeOutsideBase = true,
        string forSource = null)
    {
        var res = new ReportItemShare { Item = item ?? "" };
        if (string.IsNullOrEmpty(item)) return res;

        var st = new ShareStock();
        var det = new List<string>();
        if (chestStock != null)
        {
            st.ChestNow = Math.Max(0, chestStock.ChestNow);
            st.ChestsKnown = chestStock.ChestsKnown;
            st.NoWayN = Math.Max(0, chestStock.NoWayN);
            foreach (var kv in chestStock.InChest) st.InChest[kv.Key] = kv.Value;
            foreach (var kv in chestStock.NoWayIn) st.NoWayIn[kv.Key] = kv.Value;
            if (!string.IsNullOrEmpty(chestStock.Detail)) det.Add(chestStock.Detail);
        }

        var entries = new List<(string Key, int OutN, int Pending, int MyNow, int MyComing, int OthersNow, int OthersComing)>();
        var otherByMember = new Dictionary<string, int>(StringComparer.Ordinal);
        var otherMemberOrder = new List<string>();
        void AddOtherBacked(string member, int count)
        {
            if (count <= 0 || string.IsNullOrEmpty(member) || member == me) return;
            if (!otherByMember.ContainsKey(member)) { otherByMember[member] = 0; otherMemberOrder.Add(member); }
            otherByMember[member] += count;
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        if (stations != null)
        {
            for (int i = 0; i < stations.Count; i++)
            {
                var s = stations[i];
                if (string.IsNullOrEmpty(s.Key) || !seenKeys.Add(s.Key)) continue;
                if (!includeOutsideBase && !s.InBase) continue;
                int outN = s.OutItem == item ? s.OutNow : 0;
                int pending = s.PendingItem == item ? s.Pending : 0;
                if (outN <= 0 && pending <= 0) continue;

                res.TotalOut += outN;
                res.TotalPending += pending;

                // Outside-base stations require an active, readable order book entry; otherwise they appear only in totals.
                if (!s.InBase)
                {
                    if (!smeltOrderOn || order == null) continue;
                    List<SmeltOrderEntry> outLines;
                    try { outLines = order.Lines(s.Key, item); }
                    catch { continue; }
                    if (outLines == null || outLines.Count == 0) continue;
                }

                int inProc = 0;
                if (peekTransit != null)
                {
                    try { inProc = Math.Max(0, peekTransit(s.Key, item, pending, outN)); }
                    catch { inProc = 0; }
                }

                int myNow = 0, myComing = 0, othersNow = 0, othersComing = 0;
                if (smeltOrderOn)
                {
                    if (order == null)
                    {
                        st.Detail = string.Join("·", det);
                        res.Stock = st;
                        res.Valid = false;
                        res.Error = "smelt order book unavailable";
                        return res;
                    }
                    SmeltAlloc alloc;
                    try
                    {
                        var inFlight = registry != null ? registry.InFlightAt(item, s.Key, nowMs) : null;
                        alloc = order.Allocate(s.Key, item, outN, pending, me ?? "", inProc, inFlight, orderStateOf);
                    }
                    catch (Exception e)
                    {
                        if (!s.InBase) continue;
                        st.Detail = string.Join("·", det);
                        res.Stock = st;
                        res.Valid = false;
                        res.Error = $"smelt order read failed: {e.Message}";
                        return res;
                    }
                    int remOtherOut = outN, remOtherPend = pending;
                    for (int rIdx = 0; rIdx < alloc.Rows.Count; rIdx++)
                    {
                        var row = alloc.Rows[rIdx];
                        if (row == null || row.Mine || row.State == SmeltLineState.Public) continue;
                        int rn = Math.Min(Math.Max(0, row.Now), remOtherOut);
                        remOtherOut -= rn;
                        int rc = Math.Min(Math.Max(0, row.Coming), remOtherPend);
                        remOtherPend -= rc;
                        othersNow += rn;
                        othersComing += rc;
                        AddOtherBacked(row.E?.Member, rn + rc);
                    }
                    myNow = Math.Min(Math.Max(0, alloc.MineNow), Math.Max(0, outN - othersNow));
                    myComing = Math.Min(Math.Max(0, alloc.MineComing), Math.Max(0, pending - othersComing));
                }
                else
                {
                    if (registry != null)
                        registry.BackedAt(me ?? "", item, s.Key, out myNow, out myComing, out othersNow, out othersComing);
                    if (putBackedOff != null)
                    {
                        var fresh = putBackedOff(s.Key, item, outN, pending, inProc);
                        MineFresh(fresh.mine, fresh.left, fresh.outNow, ref myNow, ref myComing);
                    }
                    SmeltTakeFresh.Resplit(outN, pending + inProc, ref myNow, ref myComing, ref othersNow, ref othersComing);
                    othersNow = Math.Max(0, Math.Min(outN, othersNow));
                    myNow = Math.Max(0, Math.Min(outN - othersNow, myNow));
                    othersComing = Math.Max(0, Math.Min(pending, othersComing));
                    myComing = Math.Max(0, Math.Min(pending - othersComing, myComing));
                    if (registry != null && othersNow + othersComing > 0)
                    {
                        var peerRaw = new List<(string member, int rawNow, int rawCome)>();
                        foreach (var m in registry.Members)
                        {
                            if (m.Member == me) continue;
                            int mNow = 0, mCome = 0;
                            foreach (var b in m.Backed)
                            {
                                if (b.Item != item || b.Where != s.Key) continue;
                                int bn = Math.Max(0, Math.Min(b.Now, b.Count));
                                int bc = Math.Max(0, b.Count - bn);
                                mNow += bn; mCome += bc;
                            }
                            if (mNow + mCome > 0) peerRaw.Add((m.Member, mNow, mCome));
                        }
                        int remOn = othersNow, remOc = othersComing;
                        var peerAlloc = new int[peerRaw.Count];
                        for (int pi = 0; pi < peerRaw.Count && remOn > 0; pi++)
                        {
                            int cn = Math.Min(peerRaw[pi].rawNow, remOn);
                            remOn -= cn;
                            peerAlloc[pi] += cn;
                        }
                        for (int pi = 0; pi < peerRaw.Count && (remOc > 0 || remOn > 0); pi++)
                        {
                            int mCome = peerRaw[pi].rawCome;
                            int cc = Math.Min(mCome, remOc);
                            remOc -= cc;
                            int shifted = Math.Min(mCome - cc, remOn);
                            remOn -= shifted;
                            peerAlloc[pi] += cc + shifted;
                        }
                        for (int pi = 0; pi < peerRaw.Count; pi++)
                            if (peerAlloc[pi] > 0) AddOtherBacked(peerRaw[pi].member, peerAlloc[pi]);
                    }
                }

                if (outN > 0)
                {
                    st.StationNow += outN;
                    string lbl = s.Key.StartsWith("station:", StringComparison.Ordinal) ? s.Key.Substring("station:".Length) : s.Key;
                    det.Add($"{lbl} {outN}");
                }
                if (pending > 0) st.StationComing += pending;
                st.AtStation[s.Key] = outN + pending;
                st.StationOut[s.Key] = outN;
                entries.Add((s.Key, outN, pending, myNow, myComing, othersNow, othersComing));
            }
        }

        st.Detail = string.Join("·", det);
        res.Stock = st;
        for (int i = 0; i < otherMemberOrder.Count; i++)
        {
            string who = otherMemberOrder[i];
            if (otherByMember[who] > 0) res.OtherStationBacked.Add((who, otherByMember[who]));
        }

        int totalMyNow = 0, totalMyComing = 0, totalOthersNow = 0, totalOthersComing = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            totalMyNow += entries[i].MyNow;
            totalMyComing += entries[i].MyComing;
            totalOthersNow += entries[i].OthersNow;
            totalOthersComing += entries[i].OthersComing;
        }

        ShareCount count;
        int chestBackedNowAll = 0;
        int owedFree = 0;
        if (registry != null)
        {
            count = registry.CountWithStationShares(me ?? "", item, st, nowMs, totalMyNow, totalMyComing, totalOthersNow, totalOthersComing, out chestBackedNowAll, out owedFree, forSource);
        }
        else
        {
            count = new ShareCount
            {
                StockNow = Math.Max(0, st.ChestNow) + Math.Max(0, st.StationNow),
                Coming = Math.Max(0, st.StationComing),
                MyBacked = totalMyNow + totalMyComing,
                MyBackedNow = totalMyNow,
                OthersBacked = totalOthersNow + totalOthersComing,
                UsableNow = Math.Max(0, Math.Max(0, st.ChestNow) + Math.Max(0, st.StationNow) - totalMyNow - totalOthersNow),
                UsableWithComing = Math.Max(0, Math.Max(0, st.ChestNow) + Math.Max(0, st.StationNow) + Math.Max(0, st.StationComing) - totalMyNow - totalMyComing - totalOthersNow - totalOthersComing),
                Detail = st.Detail ?? "",
            };
        }
        res.Count = count;

        // Exclude free chest stock and unattributed chest-transit surplus (owedFree) from furnace public pools.
        int chestNowFree = Math.Max(0, Math.Max(0, st.ChestNow) - chestBackedNowAll);
        int poolNowInit = Math.Max(0, count.UsableNow - chestNowFree);
        int wcNoOwed = Math.Max(0, count.UsableWithComing - owedFree);
        int poolComingInit = Math.Max(0, wcNoOwed - Math.Max(count.UsableNow, chestNowFree));

        int remPoolNow = poolNowInit;
        int remPoolComing = poolComingInit;
        int usableOut = 0, usablePending = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            int pubOut = e.OutN - e.MyNow - e.OthersNow;
            int pubPend = e.Pending - e.MyComing - e.OthersComing;
            int takePubOut = Math.Min(pubOut, remPoolNow);
            remPoolNow -= takePubOut;
            int takePubPend = Math.Min(pubPend, remPoolComing);
            remPoolComing -= takePubPend;
            usableOut += e.MyNow + takePubOut;
            usablePending += e.MyComing + takePubPend;
        }

        if (usableOut < 0 || usablePending < 0 || usableOut > res.TotalOut || usablePending > res.TotalPending)
        {
            res.Valid = false;
            res.Error = $"usable [{usableOut},{usablePending}] out of bounds [0..{res.TotalOut}, 0..{res.TotalPending}]";
            return res;
        }

        res.UsableOut = usableOut;
        res.UsablePending = usablePending;
        return res;
    }

    // Computes body.world_facts v4 smelt.usable for every item with known output or pending quantity.
    public static Dictionary<string, SmeltUsablePair> ComputeReportSmeltUsable(
        ShareRegistry registry,
        Func<string, ShareStock> chestStockOf,
        IList<ReportSmeltStation> stations,
        string me,
        long nowMs,
        bool smeltOrderOn,
        SmeltOrderBook order,
        Func<SmeltOrderEntry, SmeltLineState> orderStateOf,
        Func<string, string, int, int, int> peekTransit = null,
        Func<string, string, int, int, int, (bool mine, int left, int outNow)> putBackedOff = null,
        Action<string, string> onError = null,
        string forSource = null,
        Dictionary<string, ReportItemShare> evaluatedOut = null)
    {
        var usable = new Dictionary<string, SmeltUsablePair>(StringComparer.Ordinal);
        if (stations == null || stations.Count == 0) return usable;

        var items = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < stations.Count; i++)
        {
            var s = stations[i];
            if (string.IsNullOrEmpty(s.Key) || !seen.Add(s.Key)) continue;
            if (s.OutNow > 0 && !string.IsNullOrEmpty(s.OutItem)) items.Add(s.OutItem);
            if (s.Pending > 0 && !string.IsNullOrEmpty(s.PendingItem)) items.Add(s.PendingItem);
        }

        foreach (var item in items)
        {
            var chestStock = chestStockOf != null ? chestStockOf(item) : null;
            var eval = EvaluateReportItemShare(
                registry, chestStock, stations, me, item, nowMs, smeltOrderOn, order, orderStateOf,
                peekTransit, putBackedOff, includeOutsideBase: true, forSource: forSource);
            if (evaluatedOut != null) evaluatedOut[item] = eval;
            if (!eval.Valid)
            {
                onError?.Invoke(item, eval.Error);
                continue;
            }
            usable[item] = new SmeltUsablePair(eval.UsableOut, eval.UsablePending);
        }
        return usable;
    }
}

public readonly struct ReportSmeltStation
{
    public string Key { get; }
    public bool InBase { get; }
    public string OutItem { get; }
    public int OutNow { get; }
    public string PendingItem { get; }
    public int Pending { get; }

    public ReportSmeltStation(string key, bool inBase, string outItem, int outNow, string pendingItem, int pending)
    {
        Key = key ?? "";
        InBase = inBase;
        OutItem = outItem ?? "";
        OutNow = Math.Max(0, outNow);
        PendingItem = pendingItem ?? "";
        Pending = Math.Max(0, pending);
    }
}

public sealed class ReportItemShare
{
    public string Item = "";
    public ShareStock Stock = new ShareStock();
    public ShareCount Count = new ShareCount();
    public int UsableOut;
    public int UsablePending;
    public int TotalOut;
    public int TotalPending;
    public bool Valid = true;
    public string Error = "";
    public readonly List<(string Member, int Count)> OtherStationBacked = new List<(string, int)>();
}

// Most recent share-limited chest take for one member. Completing the inventory step reads this cut.
public sealed class ShareTakeCut
{
    private string _item, _where;
    private int _others;
    private long _at;
    public void Note(string item, string where, DrawShort cut, long now)
    {
        if (cut == null) { if (_item == item && _where == where) _item = null; return; }
        _item = item; _where = where; _others = cut.OthersHeld; _at = now;
    }

    public bool Since(string item, long since, out string where, out int others)
    {
        where = null; others = 0;
        if (string.IsNullOrEmpty(item) || _item != item || _at < since) return false;
        where = _where; others = _others;
        return true;
    }
}
