// AIUnusedAsk — 안 쓰는 물건 정리 X6 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 4-2 · 4-3 · 2-7; 묶음 ②): what a report asked of gear and how its
// answer "gear" is taken — Unity-free (core-tests UNUSED-X6). The game side: AIPlanner.Unused.cs (tidy_ask.gear, the answer's end).
//   AIUnusedAsked   the member's u numbers of the report that carried gear lines (W: UnusedAsked, captured only while chest sorting is active), the
//                   lines' 30-minute signature (put back with a dropped answer), the answer's gear held until the answer's end
//   AIUnusedAsk     the answer's value form (bridge and mod alike: protocol.mjs gear), Take (this report's numbers only, the piece still the
//                   same — slot · item · variation and durability not above the shown one —, a guarded or plan piece keep only; the best piece
//                   is never refused, Q3 (a); a chest piece's share is read as keep), the event words
//   AIDeepGear      the member's deep thought: what a report shows it of the bag's gear (Facts) and, when they are nearly full or were never judged, of the
//                   base's chests (ChestsShort, Stock), its judgments put into the ledger (Apply, ApplyStock), their words
//   UnusedAskLease  결정 Q6 (a): one asking member per base for the chest pieces — the first member whose report may carry tidy_ask, 15
//                   minutes, renewed at each of its reports there, released when it leaves or after 15 minutes with no report
using System;
using System.Collections.Generic;


public sealed class AskedPiece
{
    public string Key = "", Item = "", Kind = "", Owner = "", Chest = "";
    public int Variation, Slot, Dur, Max;
    public bool AtChest;
    public GearPlanUse PlanUse = GearPlanUse.None;
    public static AskedPiece Of(GearPiece p) => new AskedPiece { Key = p.Key, Item = p.Item, Kind = p.Kind, Owner = p.Owner, Chest = p.Chest, Variation = p.Variation, Slot = p.Slot, Dur = p.Amount, Max = p.Max, AtChest = p.At == GearAt.Chest, PlanUse = p.PlanUse };
}

public sealed class AIUnusedAsked
{
    public int Report = -1;
    public readonly SortedDictionary<string, AskedPiece> Shown = new SortedDictionary<string, AskedPiece>(StringComparer.Ordinal);   // "u1" → the piece
    public bool Short;   // they were asked with no comparison (GearLines.Short)
    public string Sig = ""; public float SigAt = -1e9f;
    string _pSig = ""; float _pSigAt = -1e9f;
    // the answer's gear, held from Apply to the answer's end (taken there, or put back with the lines)
    public Dictionary<string, string> Pending; public List<string> PendingBad; public bool PendingTalkOnly; public int PendingReport = -1;

    // 4-2 조건 4: not the same lines within 30 minutes (the signature is made of the pieces and their durability words, AIUnusedGear)
    public bool Shows(string sig, float now) => sig != Sig || now - SigAt >= AIBagTidy.SigSeconds;
    public void Asked(int report, GearLines gl, float now)
    {
        _pSig = Sig; _pSigAt = SigAt;
        Report = report; Shown.Clear();
        if (gl == null) return;
        for (int i = 0; i < gl.Asked.Count; i++) Shown["u" + (i + 1)] = AskedPiece.Of(gl.Asked[i]);
        Sig = gl.Sig; SigAt = now; Short = gl.Short;
    }
    // the answer was taken: the numbers are this report's only (the next report numbers anew)
    public void Taken() { Report = -1; Shown.Clear(); }
    // 4-3 버린 답: the lines and their signature put back — the next (가)·(나) report or the very next retry carries them again
    public void Dropped() { Sig = _pSig; SigAt = _pSigAt; Report = -1; Shown.Clear(); }
    public void Clear() { Report = -1; Shown.Clear(); Sig = ""; SigAt = -1e9f; _pSig = ""; _pSigAt = -1e9f; Pending = null; PendingBad = null; PendingTalkOnly = false; PendingReport = -1; }
}

public static class AIUnusedAsk
{
    public const int GearMax = 20;
    public static readonly string[] Values = { "keep", "share", "unused" };
    public static bool KeyOk(string k) => AIPlanProtocol.GearKeyOk(k);
    // keep / share / unused (case and spaces at the ends ignored); false: not one of the three
    public static bool ValueOf(object v, out string w) => AIPlanProtocol.GearValueOf(v, out w);
    public static Judge JudgeOf(string w, bool atChest) => w == "unused" ? Judge.Unused : w == "share" && !atChest ? Judge.Share : Judge.Use;

    public sealed class Result
    {
        public readonly List<(string u, GearPiece p, Judge v, string w)> Taken = new List<(string, GearPiece, Judge, string)>();
        public readonly List<GearRefusal> Refused = new List<GearRefusal>();
        public readonly List<GearPiece> NoAnswer = new List<GearPiece>();   // shown, still there, no value taken: Q2 (a) once more after 30 minutes
        public string Event;
    }
    // where each shown piece is now (a sort between the report and its answer moves the slots): the same item, variation and durability in
    // the same bag or chest, its own slot first; else whatever of that item its own slot holds (Take refuses a higher durability). One
    // piece answers one number; a piece not found has no entry. Among pieces alike the ones the ledger j still asks about come first, so
    // the record of one judged before stays. The ledger only orders them: its records are by slot and a sort can leave one on the asked piece.
    // shortAsk: the question compared nothing — what it asks about is told as when it was made (AIPlanner.UnusedGearGather)
    public static Dictionary<AskedPiece, GearPiece> Locate(IEnumerable<AskedPiece> shown, IList<GearPiece> pieces, GearJudged j, long unix, bool shortAsk = false)
    {
        var found = new Dictionary<AskedPiece, GearPiece>(); var claimed = new HashSet<GearPiece>();
        if (shown == null || pieces == null) return found;
        var asked = new List<AskedPiece>(shown); var due = new HashSet<GearPiece>();
        foreach (var p in pieces) if (p != null && (j == null || j.Due(p, shortAsk ? -1 : AIUnusedGear.KindBest(pieces, p.Kind), unix, shortAsk))) due.Add(p);
        bool SamePlace(AskedPiece a, GearPiece p) => a.AtChest ? p.At == GearAt.Chest && p.Chest == a.Chest : p.At == GearAt.Bag && p.Owner == a.Owner;
        bool Alike(AskedPiece a, GearPiece p) => p.Item == a.Item && p.Variation == a.Variation && (p.Max <= 0 || p.Amount == a.Dur);
        void Pass(Func<AskedPiece, GearPiece, bool> fits)
        {
            foreach (var a in asked)
            {
                if (found.ContainsKey(a)) continue;
                foreach (var p in pieces)
                    if (p != null && !claimed.Contains(p) && SamePlace(a, p) && fits(a, p)) { found[a] = p; claimed.Add(p); break; }
            }
        }
        Pass((a, p) => p.Key == a.Key && Alike(a, p) && due.Contains(p));
        Pass((a, p) => Alike(a, p) && due.Contains(p));
        Pass((a, p) => p.Key == a.Key && Alike(a, p));
        Pass(Alike);
        Pass((a, p) => p.Key == a.Key && due.Contains(p));
        return found;
    }
    // the answer's gear for report (its asked table): now(p) is the piece in that place now (null: gone; its Guard and PlanUse as now).
    // judged: the piece's record now — one the deep thought judged since it was asked takes no answer (null: not looked at)
    public static Result Take(AIUnusedAsked asked, int report, IDictionary<string, string> gear, IList<string> bad, Func<AskedPiece, GearPiece> now, Func<GearPiece, JudgedEntry> judged = null)
    {
        var r = new Result(); var answered = new HashSet<string>(StringComparer.Ordinal);
        bool mine = asked != null && asked.Report == report;
        if (bad != null) foreach (var b in bad) r.Refused.Add(new GearRefusal(b, GearRefuseKind.BadForm));
        if (gear != null)
        {
            var keys = new List<string>(gear.Keys);
            keys.Sort((a, b) => { int x = a.Length.CompareTo(b.Length); return x != 0 ? x : string.CompareOrdinal(a, b); });
            int n = 0;
            foreach (var u in keys)
            {
                if (++n > GearMax) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.OverMax, limit: GearMax)); continue; }
                if (!mine || !asked.Shown.TryGetValue(u, out var ap)) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.NotThisReport)); continue; }
                answered.Add(u);
                var cur = now?.Invoke(ap);
                if (cur == null) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.NotThere)); continue; }
                if (cur.Max > 0 && cur.Amount > ap.Dur) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.OtherPiece)); continue; }
                var rec = judged?.Invoke(cur);
                if (GearJudged.IsDeep(rec)) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.DeepDecided, decided: rec.Value, decidedWhy: rec.Why)); continue; }
                string w = gear[u];
                if (w != "keep" && cur.Guard) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.Guarded)); r.NoAnswer.Add(cur); continue; }
                if (w != "keep" && cur.PlanUse.Any) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.PlanUse, planUse: cur.PlanUse)); r.NoAnswer.Add(cur); continue; }
                r.Taken.Add((u, cur, JudgeOf(w, ap.AtChest), w));
            }
        }
        if (mine) foreach (var kv in asked.Shown) if (!answered.Contains(kv.Key)) { var cur = now?.Invoke(kv.Value); if (cur != null && !(cur.Max > 0 && cur.Amount > kv.Value.Dur)) r.NoAnswer.Add(cur); }
        r.Event = Event(r);
        return r;
    }
    public static string Event(Result r)
    {
        if (r == null) return null;
        var taken = new (string u, Judge v, string w)[r.Taken.Count];
        for (int i = 0; i < r.Taken.Count; i++) taken[i] = (r.Taken[i].u, r.Taken[i].v, r.Taken[i].w);
        return FormatEvent(taken, r.Refused);
    }

    public static string FormatEvent(IReadOnlyList<(string u, Judge v, string w)> taken, IReadOnlyList<GearRefusal> refused)
    {
        var mark = new List<string>(); var use = new List<string>(); var refList = new List<string>();
        if (taken != null)
        {
            for (int i = 0; i < taken.Count; i++)
            {
                var t = taken[i];
                if (t.v == Judge.Unused) mark.Add($"{t.u} 안 씀");
                else if (t.v == Judge.Share) mark.Add($"{t.u} 나눔");
                else use.Add(t.w == "share" ? $"{t.u} 나눔 = 그대로 둠" : $"{t.u} 씀");
            }
        }
        if (refused != null)
        {
            for (int i = 0; i < refused.Count; i++) if (refused[i] != null) refList.Add($"{refused[i].U} 거절({refused[i].Why})");
        }
        var head = new List<string>();
        if (mark.Count > 0) head.Add(string.Join("·", mark) + " 받음(옮김 기다림)");
        if (use.Count > 0) head.Add(string.Join(", ", use));
        if (head.Count == 0 && refList.Count == 0) return null;
        return "gear: " + string.Join(", ", head) + (head.Count > 0 && refList.Count > 0 ? " / " : "") + string.Join(", ", refList);
    }
}

// The deep thought's judgment of gear: rules only (the game side: AIPlanner.Unused.cs DeepGearGather · DeepGearApply).
// Judged: when the surface judged it (0: it did not)
public sealed class DeepGearLine { public int N; public string Item = "", Text = ""; public long Judged; }

// what one report shows the member's deep thought: Seen when the list it saw last was made, as this side knows (0: none), At (s) and Next (the ledger's next number) when it was made, Applied the last batch taken (ms),
// First nothing was shown to it before (New is the whole bag), New the pieces to judge, Bag every piece of its bag (its lookup), BagLine a line when the bag
// is nearly full ("" otherwise), Stock the base's chests (null: not this member's to judge, or not to be judged now)
public sealed class DeepGearFacts
{
    public DeepSetFacts Sets;   // the member's gear sets (null: not known)
    public long Seen, At, Applied; public int Next; public bool First; public DeepStockFacts Stock;
    public List<DeepGearLine> New = new List<DeepGearLine>(), Bag = new List<DeepGearLine>();
    public string BagLine = "";
}
// Lines the state of each set, Book the list as its file has it (GearSetBook.Write), Refused why the last list sent was not taken (empty: it was, or none came)
public sealed class DeepSetFacts { public List<string> Lines = new List<string>(); public string Book = ""; public List<string> Refused = new List<string>(); }

// the gear in the base's general chests: a line saying why it is to be judged, how many pieces, one line per item and variation (its lookup)
public sealed class DeepStockFacts { public string Line = ""; public int Pieces; public List<DeepGearLine> Items = new List<DeepGearLine>(); }

// one item of the base's chests judged: how many there were and how many stay
public sealed class DeepStockTaken
{
    public string Item { get; }
    public int Count { get; }
    public int Kept { get; }
    public DeepStockTaken(string item, int count, int kept) { Item = item ?? ""; Count = count; Kept = kept; }
}

// one judgment taken: the piece's item, its value now, whether it lies in a chest, the deep thought's words
public sealed class DeepGearTaken
{
    public string Item { get; }
    public Judge Value { get; }
    public bool InChest { get; }
    public string Why { get; }
    public DeepGearTaken(string item, Judge value, bool inChest, string why) { Item = item ?? ""; Value = value; InChest = inChest; Why = why ?? ""; }
}

public static class AIDeepGear
{
    public const int FewFree = 3;   // bag slots free at most: BagLine

    static string Word(Judge v, string kept) => v == Judge.Unused ? "안 씀" : v == Judge.Share || v == Judge.UseShared ? "나눔" : kept;
    // "남김" / "나눔" / "안 씀": a deep judgment
    public static string DecidedWord(Judge v) => Word(v, "남김");
    static string State(JudgedEntry e) => e.Value == Judge.Asked ? "아직 안 정함" : (GearJudged.IsDeep(e) ? "심층: " : "현장: ") + Word(e.Value, "가짐");

    // f: this member's bag and worn slots, j matched with it. New — nothing shown yet (DeepOf null): the whole bag; else the pieces numbered since the last
    // list with their effects and what is in use of their kind, whoever judged them, and in short the ones shown before that the surface judged since.
    // One the surface judged and that already went into a chest is among them. A guarded piece is not (the hand, a chosen hand, the only tool), and a
    // worn one only in short. piece: a chest record's item, variation and durability as a piece (null: not known); inUnused: is that chest [안 씀] (null: the
    // roles are not known, no chest record is shown)
    public static DeepGearFacts Facts(GearJudged j, GearFacts f, long unix, int bagFree, int bagTotal, Func<string, int, int, GearPiece> piece, Func<string, bool> inUnused)
    {
        var d = j.DeepOf(f.Me);
        var res = new DeepGearFacts { Seen = d?.Seen ?? 0, At = unix, Next = j.Next, Applied = d?.At ?? 0, First = d == null };
        var mine = f.Pieces.FindAll(p => p.At != GearAt.Chest && p.Owner == f.Me);
        string InUse(string kind)
        {
            var on = mine.FindAll(p => p.Kind == kind && (p.At == GearAt.Worn || p.Guard));
            return "\n  지금 쓰는 것: " + (on.Count == 0 ? "없음" : string.Join(" / ", on.ConvertAll(p => AIUnusedGear.PieceText(p, 0, f.Me, false, -1, where: false))));
        }
        string Line(JudgedEntry e, GearPiece p, string place) => $"g{e.N} {AIUnusedGear.PieceText(p, 0, f.Me, false, -1, where: false)} · {place} · {State(e)}";
        void New(JudgedEntry e, string item, string text) => res.New.Add(new DeepGearLine { N = e.N, Item = item, Text = text, Judged = GearJudged.IsDeep(e) || e.Value == Judge.Asked ? 0 : e.Unix });
        void Short(JudgedEntry e, string item) => New(e, item, $"g{e.N} {item}: 현장 {Word(e.Value, "가짐")}");
        bool ToldSince(JudgedEntry e) => d != null && !GearJudged.IsDeep(e) && e.Value != Judge.Asked && e.Unix > d.Seen;
        foreach (var p in mine)
        {
            var e = j.Get(p.Key); if (e == null || p.Guard) continue;
            bool worn = p.At == GearAt.Worn, unseen = d == null || e.N >= d.Next;
            string line = worn ? "" : Line(e, p, "가방");
            if (!worn) res.Bag.Add(new DeepGearLine { N = e.N, Item = p.Item, Text = line });
            if (unseen) { if (!worn) New(e, p.Item, line + InUse(p.Kind)); }
            else if (ToldSince(e)) Short(e, p.Item);
        }
        if (inUnused != null) foreach (var kv in j.All)
        {
            var e = kv.Value; string chest = GearJudged.ChestOf(kv.Key);
            if (chest == "" || e.N <= 0 || e.By != f.Me || !ToldSince(e)) continue;
            GearJudged.KeyOf(kv.Key, out string item, out int variation, out _);
            var p = e.N >= d.Next ? piece?.Invoke(item, variation, e.Dur) : null;
            if (p == null) Short(e, item);
            else New(e, item, Line(e, p, inUnused(chest) ? "[안 씀] 상자" : "기지 상자") + InUse(p.Kind));
        }
        if (d != null && bagTotal > 0 && bagFree <= FewFree) res.BagLine = $"가방 {bagTotal}칸 중 빈칸 {bagFree} · 장비 {res.Bag.Count}개. 목록은 lookup \"gear:bag\"";
        return res;
    }

    // one batch into the ledger (matched with f: every bag and the base's chests). Passed over, the judgment before kept: a number no more there, another
    // item, a piece in another member's bag, and share / unused of one worn, guarded or used by a plan. A chest piece's share is a keep
    public static List<DeepGearTaken> Apply(GearJudged j, GearFacts f, DeepBatch b, long unix, out int passed)
    {
        var taken = new List<DeepGearTaken>(); passed = 0;
        foreach (var a in b.Pieces)
        {
            bool chest = false, may = false; var e = j.ByNumber(a.N, out string key);
            if (e != null)
            {
                chest = GearJudged.ChestOf(key) != "";
                var p = chest ? null : f.Pieces.Find(x => x.At != GearAt.Chest && x.Owner == f.Me && x.Key == key);
                may = chest || p != null && (a.Do == "keep" || p.At == GearAt.Bag && !p.Guard && !p.PlanUse.Any);
            }
            var v = AIUnusedAsk.JudgeOf(a.Do, chest);
            if (may && j.DeepPiece(a.N, a.Item, v, a.Why, f.Me, unix, AIUnusedGear.KindBest(f.Pieces, e.Kind))) taken.Add(new DeepGearTaken(a.Item, v, chest, a.Why)); else passed++;
        }
        return taken;
    }

    // the base's opened chests are 90 % full: the slots of [안 씀] in use and the 안씀 pieces still in the others count as free (they go); a chest the host left
    // out of the sorting is not counted
    public static bool ChestsShort(IList<SortChest> rows, ChestRoleTable roles, GearJudged j, out int slots, out int free)
    {
        slots = 0; free = 0; int going = 0; var general = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in rows)
        {
            bool unused = c != null && roles.IsUnused(c.Key);
            if (c == null || !c.Opened || roles.Keep(c.Key) && !unused) continue;
            slots += c.Slots; free += c.Free;
            if (unused) going += c.Slots - c.Free; else general.Add(c.Key);
        }
        foreach (var m in AIUnusedMove.ChestMarks(j)) if (general.Contains(m.Chest)) going++;
        return slots > 0 && (slots - free - going) * 10 >= slots * 9;
    }

    static bool Undecided(JudgedEntry e) => !GearJudged.IsDeep(e) && e.Value != Judge.Unused;
    // is there gear in the base's sorted chests no deep thought judged (nor is 안씀)
    public static bool StockLeft(GearJudged j, GearFacts f) => f.Pieces.Exists(p => f.Sorted(p) && j.Get(p.Key) is JudgedEntry e && Undecided(e));

    // the gear in the base's sorted chests (f read with them, j matched with it), one line per item and variation: the lowest ledger number stands for it, the
    // most durable piece is shown. Until the base was judged through once (StockDone) only the items with a piece not judged yet; then every item. After them
    // the ones whose every piece is 안씀 already. null: nothing to judge
    public static DeepStockFacts Stock(GearJudged j, GearFacts f, int slots, int free)
    {
        var kinds = new Dictionary<string, List<GearPiece>>(StringComparer.Ordinal);
        foreach (var p in f.Pieces)
        {
            if (!f.Sorted(p) || j.Get(p.Key) == null) continue;
            string k = p.Item + "|" + p.Variation;
            if (!kinds.TryGetValue(k, out var l)) kinds[k] = l = new List<GearPiece>();
            l.Add(p);
        }
        var judge = new List<(GearPiece best, DeepGearLine line)>(); var gone = new List<(GearPiece best, DeepGearLine line)>(); int pieces = 0, all = 0;
        foreach (var l in kinds.Values)
        {
            int n = int.MaxValue, kept = 0, unused = 0; bool open = false; JudgedEntry last = null; GearPiece best = null;
            foreach (var p in l)
            {
                var e = j.Get(p.Key); n = Math.Min(n, e.N); open |= Undecided(e);
                if (GearJudged.DeepKept(e)) { kept++; if (last == null || e.Unix > last.Unix) last = e; } else if (e.Value == Judge.Unused) unused++;
                if (best == null || MoreDurable(p, best) < 0) best = p;
            }
            bool none = unused == l.Count;
            if (!none && !open && !j.StockDone) continue;
            string text = $"g{n} {best.Item} ×{l.Count}" + AIUnusedGear.PieceText(best, 0, f.Me, false, -1, where: false).Substring(best.Item.Length);
            if (kept > 0) text += $" · 심층이 남김 {kept}({last.By}" + (last.Why == "" ? "" : " \"" + last.Why + "\"") + ")";
            if (unused > 0 && !none) text += $" · 안 씀으로 정함 {unused}";
            all += l.Count; if (!none) pieces += l.Count;
            (none ? gone : judge).Add((best, new DeepGearLine { N = n, Item = best.Item, Text = text }));
        }
        if (judge.Count == 0) return null;
        foreach (var rows in new[] { judge, gone }) rows.Sort((a, b) => { int d = string.CompareOrdinal(a.best.Kind, b.best.Kind); return d != 0 ? d : AIReportGear.UnusedOrder(a.best, b.best); });
        if (gone.Count > 0) gone[0].line.Text = "이미 안 씀으로 정한 것(남길 수를 적으면 되돌림):\n" + gone[0].line.Text;
        var res = new DeepStockFacts { Pieces = all, Items = judge.ConvertAll(x => x.line) }; res.Items.AddRange(gone.ConvertAll(x => x.line));
        res.Line = (j.StockDone ? $"기지 상자 자리 부족: {slots}칸 중 빈칸 {free} · 장비 {pieces}개(품목 {judge.Count}가지)" : $"기지 상자 장비 가운데 아직 정하지 않은 품목 {judge.Count}가지(장비 {pieces}개) · 빈칸 {free}/{slots}")
            + ". 목록은 lookup \"gear:chest\". 품목마다 남길 수를 답의 \"gear_stock\"에 적으면 나머지는 [안 씀]으로 옮겨진다.";
        return res;
    }
    static int MoreDurable(GearPiece a, GearPiece b) { int d = b.Amount.CompareTo(a.Amount); return d != 0 ? d : string.CompareOrdinal(a.Key, b.Key); }

    // a batch's numbers for the base's chests into the ledger (f read with them, j matched with it): of every item named, all of it that lies in the general
    // chests now — the ones the deep thought keeps already first, then the most durable; that many stay, the rest is 안씀. An item not named is not
    // touched. null: another member judged the chests since the list this one was made from
    public static List<DeepStockTaken> ApplyStock(GearJudged j, GearFacts f, DeepBatch b, long unix)
    {
        if (j.StockBy != "" && j.StockBy != f.Me && j.StockUnix > b.StockAt) return null;
        var taken = new List<DeepStockTaken>();
        foreach (var a in b.Stock)
        {
            if (j.ByNumber(a.N, out string key) == null) continue;
            GearJudged.KeyOf(key, out string item, out int variation, out _); if (item != a.Item) continue;
            var all = f.Pieces.FindAll(p => f.Sorted(p) && p.Item == item && p.Variation == variation && j.Get(p.Key) != null);
            if (all.Count == 0) continue;
            all.Sort((x, y) => { bool kx = GearJudged.DeepKept(j.Get(x.Key)), ky = GearJudged.DeepKept(j.Get(y.Key)); return kx != ky ? (kx ? -1 : 1) : MoreDurable(x, y); });
            int best = AIUnusedGear.KindBest(f.Pieces, all[0].Kind);
            for (int i = 0; i < all.Count; i++)
            {
                var e = j.Get(all[i].Key);
                if (i >= a.Keep) j.DeepPiece(e.N, item, Judge.Unused, "", f.Me, unix, best);
                else if (!GearJudged.DeepKept(e)) j.DeepPiece(e.N, item, Judge.Use, "", f.Me, unix, best);
            }
            taken.Add(new DeepStockTaken(item, all.Count, Math.Min(a.Keep, all.Count)));
        }
        if (taken.Count > 0) j.SetStock(f.Me, unix);
        return taken;
    }

    // the ledger keys of the pieces of those items the deep thought keeps in a chest (chests: the ones there now; null or none: not known, every record)
    public static List<string> KeptInChests(GearJudged j, ICollection<string> items, ICollection<string> chests)
    {
        var res = new List<string>();
        foreach (var kv in j.All)
        {
            string chest = GearJudged.ChestOf(kv.Key); if (chest == "" || !GearJudged.DeepKept(kv.Value)) continue;
            GearJudged.KeyOf(kv.Key, out string item, out _, out _);
            if (items.Contains(item) && (chests == null || chests.Count == 0 || chests.Contains(chest))) res.Add(kv.Key);
        }
        return res;
    }
    // a plan salvages or drops these pieces (their ledger keys, in the bag or in a chest it takes them from): the words asking for it once, with every one the
    // deep thought keeps; null: none, or each asked about since it was judged (asked: ledger number → that judgment's Unix)
    public static string KeepAsk(IEnumerable<string> keys, GearJudged j, IDictionary<int, long> asked)
    {
        var kept = new List<string>(); var told = new HashSet<int>(); bool anew = false;
        foreach (var key in keys)
        {
            var e = j.Get(key); if (!GearJudged.DeepKept(e) || !told.Add(e.N)) continue;
            GearJudged.KeyOf(key, out string item, out _, out int slot); string chest = GearJudged.ChestOf(key);
            string at = chest == "" ? $"칸 {slot}" : AIPlanCode.TileOf(chest, out int x, out int y) ? $"상자 {x},{y}" : "상자";
            kept.Add($"{at} {item}(g{e.N})" + (e.Why == "" ? "" : " — \"" + e.Why + "\""));
            if (!asked.TryGetValue(e.N, out long was) || was != e.Unix) anew = true;
            asked[e.N] = e.Unix;
        }
        return anew ? "심층이 남기기로 한 장비가 들어 있음: " + string.Join(" · ", kept) + ". 그래도 하려면 같은 계획을 다시 낸다." : null;
    }

    // "gear: 심층 결정 — SoaringPantsArmor 남김(…) · SnowmanHelm 안 씀(본 기지 store 때 [안 씀]으로 옮김)"
    public static string FormatDecided(IReadOnlyList<DeepGearTaken> taken)
    {
        if (taken == null || taken.Count == 0) return "";
        var parts = new List<string>(taken.Count);
        foreach (var t in taken)
        {
            string tail = t.Value == Judge.Unused ? (t.InChest ? "[안 씀]으로 옮겨짐" : "본 기지 store 때 [안 씀]으로 옮김") : t.Value == Judge.Share ? "본 기지 store 때 장비 상자로 옮김" : t.Why;
            parts.Add($"{t.Item} {DecidedWord(t.Value)}{(tail == "" ? "" : $"({tail})")}");
        }
        return "gear: 심층 결정 — " + string.Join(" · ", parts);
    }
    // "gear: 심층 결정(기지 상자) — SnowmanHelm 13개 중 2개 남김 · …"
    public static string FormatStock(IReadOnlyList<DeepStockTaken> taken)
    {
        if (taken == null || taken.Count == 0) return "";
        var parts = new List<string>(taken.Count);
        foreach (var t in taken) parts.Add($"{t.Item} {t.Count}개 중 {t.Kept}개 남김");
        return "gear: 심층 결정(기지 상자) — " + string.Join(" · ", parts);
    }
}

public enum GearRefuseKind { BadForm = 1, OverMax = 2, NotThisReport = 3, NotThere = 4, OtherPiece = 5, Guarded = 6, PlanUse = 7, DeepDecided = 8 }

// One gear answer entry refused: its u number as written, why, the limit it went past (OverMax), what of a plan uses the piece (PlanUse) and the deep
// thought's judgment of it with its words (DeepDecided).
public sealed class GearRefusal
{
    public string U { get; }
    public GearRefuseKind Kind { get; }
    public int Limit { get; }
    public GearPlanUse PlanUse { get; }
    public Judge Decided { get; }
    public string DecidedWhy { get; }

    public GearRefusal(string u, GearRefuseKind kind, int limit = 0, GearPlanUse planUse = null, Judge decided = Judge.Use, string decidedWhy = "")
    {
        U = u ?? "";
        Kind = kind;
        Limit = limit;
        PlanUse = planUse ?? GearPlanUse.None;
        Decided = decided;
        DecidedWhy = decidedWhy ?? "";
    }

    public string Why
    {
        get
        {
            switch (Kind)
            {
                case GearRefuseKind.BadForm: return "꼴이 아님(u번호: keep|share|unused)";
                case GearRefuseKind.OverMax: return $"{Limit}개 넘음";
                case GearRefuseKind.NotThisReport: return "이 보고 번호 아님";
                case GearRefuseKind.NotThere: return "그 칸에 없음";
                case GearRefuseKind.OtherPiece: return "다른 조각(내구도가 실을 때보다 높음)";
                case GearRefuseKind.Guarded: return "손·고른 손·하나뿐인 도구 — keep만";
                case GearRefuseKind.PlanUse: return PlanUse.Text + "가 씀 — keep만";
                case GearRefuseKind.DeepDecided: return "심층이 이미 정함(" + AIDeepGear.DecidedWord(Decided) + (DecidedWhy == "" ? "" : " — \"" + DecidedWhy + "\"") + ")";
                default: return "";
            }
        }
    }
}

// 결정 Q6 (a): the asking member of a base (the chest pieces go to that member's reports only)
public sealed class UnusedAskLease
{
    public const long LeaseMs = 15L * 60 * 1000;
    sealed class E { public string Member = ""; public long UntilMs; }
    readonly Dictionary<string, E> _m = new Dictionary<string, E>(StringComparer.Ordinal);
    // a report of member at base whose conditions 1 · 2 hold: the asking member when it holds the lease (renewed) or none holds it (taken)
    public bool Try(string baseId, string member, long nowMs)
    {
        string b = baseId ?? "";
        if (_m.TryGetValue(b, out var e) && e.UntilMs > nowMs && e.Member != member) return false;
        _m[b] = new E { Member = member ?? "", UntilMs = nowMs + LeaseMs }; return true;
    }
    // 고침 1 (검수 중-1, HEAD 결정): one report of member — outside the base it releases the lease; only a report that may carry the gear
    // lines (conditions 1 · 2 held, not the host's stop) takes or renews it. A member that cannot judge (the host's stop, a plan running,
    // host_said …) renews nothing: after 15 minutes another member takes it
    public bool Look(string baseId, string member, bool inMain, bool mayAsk, long nowMs)
    {
        if (!inMain) { Release(baseId, member); return false; }
        return mayAsk && Try(baseId, member, nowMs);
    }
    // 고침 1 (검수 하-1): the world the lease is of — another world (the first look of a session too) clears it before any Look of that world
    string _world;
    public void World(string world) { if (_world != (world ?? "")) { _m.Clear(); _world = world ?? ""; } }
    // the holder left the base
    public void Release(string baseId, string member) { if (_m.TryGetValue(baseId ?? "", out var e) && e.Member == member) _m.Remove(baseId ?? ""); }
    public string Holder(string baseId, long nowMs) => _m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs ? e.Member : null;
    public void Clear() => _m.Clear();
}

// A gear answer belongs to the report that showed the pieces or received their numbers.
public enum AskEndAct { None, Take, Drop }
public static class AITidyAskEnd
{
    public static AskEndAct Decide(AIUnusedAsked asked, int report, bool taken)
    {
        if (asked == null) return AskEndAct.None;
        bool pending = asked.PendingReport == report;
        bool given = pending && (asked.Pending?.Count > 0 || asked.PendingBad?.Count > 0);
        if (asked.Report != report && !given) return AskEndAct.None;
        return !taken || (pending && asked.PendingTalkOnly) ? AskEndAct.Drop : AskEndAct.Take;
    }
    // the asked table's pending answer is this answer's only (cleared at every end)
    public static void ClearPending(AIUnusedAsked asked) { if (asked == null) return; asked.Pending = null; asked.PendingBad = null; asked.PendingTalkOnly = false; asked.PendingReport = -1; }
}
