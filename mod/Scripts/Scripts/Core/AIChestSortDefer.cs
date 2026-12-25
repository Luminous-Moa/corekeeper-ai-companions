// 상자분류정리 D-S1 (사용자 결정 C, 2026-11-16, work/2026-11/2026-11-15-상자분류정리/impl-ds1.md): a store step with no where, received
// while the member stands in no base, is no 'go home' — its items are carried (the step ends at once, '미룸') and go into their role chests
// when the member is in the sorted main base (the deposit's own path: DepositSteps → DepositChestIn by the roles), or when the bag has no
// empty slot (then the A path: the same expansion into the main base's role chests). The rules here are pure; the game side is
// AIShare.ChestSortDefer.cs and AIPlanner.StoreRoute.cs. Only behind chestsort (ChestSortActive) and chestsort-defer.off absent.
//   Pick         the store step's turn: as before / carried / to the role chests now (the bag full)
//   Amounts      what a store would put now (Expand's 'A': count, keep, slot, every storable)
//   DeferBook    per member item → count, merged; cut to the bag (Recount), cut by a confirmed put into the main base (Stored); the file
//   ReturnDue    the bag full while carrying, outside every base: the role chests now (once per ReturnRestMs)
//   DoneText · BagText  the words the LLM reads (the step's end, me.bag_defer)
using System;
using System.Collections.Generic;
using System.Text;

public enum DeferPick { AsBefore, Defer, GoNow }

public sealed class DeferFacts
{
    public bool On;          // ChestSortActive
    public bool DeferOn;     // chestsort-defer.off absent
    public bool Store;       // a store step the plan marked for the role chests (StoreRoute), the LLM's own (no code kind)
    public string Where;     // the step's where as written
    public bool InAnyBase;   // the member stands in a base (the main base or an outpost)
    public bool MainFull;    // the main base is sorted (SortScope Full)
    public int BagEmpty;     // empty slots of the bag now
    public bool HostPlan;    // review-ds1 C6: the plan answers the host's own words — its store goes on as before (as /ai goal 보관)
}

public sealed class DeferBook
{
    private readonly Dictionary<string, List<(string item, int n)>> _rows = new Dictionary<string, List<(string item, int n)>>(StringComparer.Ordinal);
    private readonly Dictionary<(string member, string item), int> _overLock = new Dictionary<(string member, string item), int>();   // how many of a row were carried while the item was locked (not in the file)
    public bool Has(string member) => _rows.TryGetValue(member ?? "", out var l) && l.Count > 0;
    public int Count(string member, string item) { if (_rows.TryGetValue(member ?? "", out var l)) foreach (var r in l) if (r.item == item) return r.n; return 0; }
    public List<(string item, int n)> Of(string member) => _rows.TryGetValue(member ?? "", out var l) ? new List<(string item, int n)>(l) : new List<(string item, int n)>();
    public List<string> Members() => new List<string>(_rows.Keys);
    // review-ds1 C4: a carried item let go — true when it was on the list
    public bool Remove(string member, string item)
    {
        if (!_rows.TryGetValue(member ?? "", out var l)) return false;
        int i = l.FindIndex(r => r.item == item); if (i < 0) return false;
        l.RemoveAt(i); if (l.Count == 0) _rows.Remove(member ?? "");
        return true;
    }
    public void Clear() { _rows.Clear(); _overLock.Clear(); }
    // how many of a carried item go in though it is locked: those carried while it was locked, no more than are carried now
    public int OverLock(string member, string item) => _overLock.TryGetValue((member ?? "", item), out int over) ? Math.Min(over, Count(member, item)) : 0;
    // the item's lock changed: what was carried before goes by the lock
    public void LockChanged(string member, string item) => _overLock.Remove((member ?? "", item));
    // the member left the world: all it carries goes by the lock
    public void MemberLeft(string member) { foreach (var key in new List<(string member, string item)>(_overLock.Keys)) if (key.member == (member ?? "")) _overLock.Remove(key); }
    // the same item carried again: its counts summed (the bag cuts it later). locked: the item is locked now
    public void Add(string member, IEnumerable<(string item, int n)> items, Func<string, bool> locked = null)
    {
        if (items == null) return;
        string m = member ?? "";
        if (!_rows.TryGetValue(m, out var l)) _rows[m] = l = new List<(string item, int n)>();
        foreach (var (item, n) in items)
        {
            if (string.IsNullOrEmpty(item) || n <= 0) continue;
            int i = l.FindIndex(r => r.item == item);
            if (i >= 0) l[i] = (item, l[i].n + n); else { l.Add((item, n)); _overLock.Remove((m, item)); }
            if (locked != null && locked(item)) { _overLock.TryGetValue((m, item), out int over); _overLock[(m, item)] = over + n; }
        }
        if (l.Count == 0) _rows.Remove(m);
    }
    // 규칙 4: no more than the bag holds (used, lost, put elsewhere: cut; 0: gone). true when changed
    public bool Recount(string member, Func<string, int> bag)
    {
        if (bag == null || !_rows.TryGetValue(member ?? "", out var l)) return false;
        bool changed = false;
        for (int i = l.Count - 1; i >= 0; i--)
        {
            int have = Math.Max(0, bag(l[i].item));
            if (have >= l[i].n) continue;
            changed = true;
            if (have <= 0) l.RemoveAt(i); else l[i] = (l[i].item, have);
        }
        if (l.Count == 0) _rows.Remove(member ?? "");
        return changed;
    }
    // a confirmed put of n into the main base (not counted against what another's share took): the list less it. Returns what was cut
    public int Stored(string member, string item, int n)
    {
        if (n <= 0 || !_rows.TryGetValue(member ?? "", out var l)) return 0;
        int i = l.FindIndex(r => r.item == item); if (i < 0) return 0;
        int cut = Math.Min(n, l[i].n);
        if (_overLock.TryGetValue((member ?? "", item), out int over)) _overLock[(member ?? "", item)] = Math.Max(0, over - cut);
        if (l[i].n - cut <= 0) l.RemoveAt(i); else l[i] = (item, l[i].n - cut);
        if (l.Count == 0) _rows.Remove(member ?? "");
        return cut;
    }
    // the world's file: one line a row, member \t item \t count
    public string Write()
    {
        var sb = new StringBuilder();
        var ms = new List<string>(_rows.Keys); ms.Sort(StringComparer.Ordinal);
        foreach (var m in ms) foreach (var (item, n) in _rows[m]) if (n > 0) sb.Append(m).Append('\t').Append(item).Append('\t').Append(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }
    // a line not of that form (an item not starting with a letter, a count not above 0) is left out
    public void Load(string text)
    {
        Clear();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var p = raw.TrimEnd('\r').Split('\t');
            if (p.Length != 3 || p[0] == "" || p[1] == "" || !char.IsLetter(p[1][0])) continue;
            if (!int.TryParse(p[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) || n <= 0) continue;
            Add(p[0], new[] { (p[1], n) });
        }
    }
}

// review-ds1 C4: a carried item's deposits that failed in a row (an idle deposit errand failed or found no row, a plan's deposit step passed
// with nothing stored); a confirmed put clears it. Fail is true at the FailMax-th failure in a row (the count starts again)
public sealed class DeferFails
{
    private readonly Dictionary<string, int> _n = new Dictionary<string, int>(StringComparer.Ordinal);
    static string K(string m, string it) => (m ?? "") + "|" + (it ?? "");
    public int Of(string member, string item) => _n.TryGetValue(K(member, item), out int n) ? n : 0;
    public bool Fail(string member, string item)
    {
        int n = Of(member, item) + 1;
        if (n >= AIChestSortDefer.FailMax) { _n.Remove(K(member, item)); return true; }
        _n[K(member, item)] = n; return false;
    }
    public void Ok(string member, string item) => _n.Remove(K(member, item));
    public void Clear() => _n.Clear();
}

public static class AIChestSortDefer
{
    public const string FileName = "chest-sort-defer.txt";
    public const string SwitchOffFile = "chestsort-defer.off";
    public const long ReturnRestMs = 600_000;   // 규칙 6 · review-ds1 C5: a return tried is not tried again within 10 min unless it put something into the main base
    public const int FailMax = 3;               // review-ds1 C4: a carried item whose deposit failed 3 times in a row is let go (it stays in the bag)
    public const long RecountMs = 1000;         // 규칙 4: the bag looked at again once a second at most (the tick)
    public const int TextMax = 5;

    public static bool NoWhere(string where) => string.IsNullOrEmpty(where) || where == "null";
    // 규칙 1 · 6: only a marked store with no where, the member in no base, the main base sorted; the bag with no empty slot → the role
    // chests now (the A path), else carried
    public static DeferPick Pick(DeferFacts f)
    {
        if (f == null || !f.On || !f.DeferOn || !f.Store || f.HostPlan || !NoWhere(f.Where) || f.InAnyBase || !f.MainFull) return DeferPick.AsBefore;
        return f.BagEmpty <= 0 ? DeferPick.GoNow : DeferPick.Defer;
    }
    // 규칙 3: what the store would put now — the rows as Expand takes them (a slot named: that slot; an item named: its slots summed; none:
    // every storable summed per item, in the first slot's order) and Expand's A (count: no more than it; keep: the bag less it; both: both)
    public static List<(string item, int n)> Amounts(StoreAsk ask, IList<StoreItem> items)
    {
        var res = new List<(string item, int n)>();
        if (ask == null || items == null) return res;
        var put = new List<StoreItem>();
        foreach (var it in items)
        {
            if (it == null || it.N <= 0 || string.IsNullOrEmpty(it.Item)) continue;
            if (ask.Slot >= 0) { if (it.Slot == ask.Slot) put.Add(new StoreItem { Item = it.Item, N = it.N }); continue; }
            if (!string.IsNullOrEmpty(ask.Item) && it.Item != ask.Item) continue;
            var same = put.Find(x => x.Item == it.Item);
            if (same != null) same.N += it.N; else put.Add(new StoreItem { Item = it.Item, N = it.N });
        }
        foreach (var it in put)
        {
            int a = it.N;
            if (ask.Count > 0) a = Math.Min(a, ask.Count);
            if (ask.Keep >= 0) a = Math.Min(a, it.N - ask.Keep);
            if (a > 0) res.Add((it.Item, a));
        }
        return res;
    }
    // review-ds1 F1: the carried count is what the store would have put — the ledger's share of the item inside it, as the A path's store
    // fills the ledger first (StoreConfirmed). So the deposit of an item puts max(the ledger's share, the carried count), never their sum, and a
    // confirmed put into the main base takes its whole count off the list (DeferBook.Stored)
    public static int DepositSum(int owed, int carried) => Math.Max(Math.Max(0, owed), Math.Max(0, carried));
    // 규칙 6: the plan's next LLM step (or a new plan) while carrying, outside every base, the bag with no empty slot — not in a plan answering
    // the host's own words (the host waits for it, as the deposit at a plan's front), not within ReturnRestMs of the last try
    public static bool ReturnDue(bool on, bool deferOn, bool carrying, bool inAnyBase, bool mainFull, int bagEmpty, bool hostPlan, string kind, long nowMs, long lastMs)
        => on && deferOn && carrying && !inAnyBase && mainFull && bagEmpty <= 0 && !hostPlan && kind == null && (lastMs <= 0 || nowMs - lastMs >= ReturnRestMs);
    // 규칙 5: the carried items join the deposit only in the sorted main base
    public static bool DepositHere(bool on, bool deferOn, bool atMain, bool mainFull) => on && deferOn && atMain && mainFull;

    public static string ListText(IList<(string item, int n)> l)
    {
        if (l == null || l.Count == 0) return "";
        var parts = new List<string>();
        for (int i = 0; i < l.Count && i < TextMax; i++) parts.Add($"{l[i].item} {l[i].n}");
        return string.Join(", ", parts) + (l.Count > TextMax ? $" 외 {l.Count - TextMax}종" : "");
    }
    // 규칙 2: the step's end (the event / goal_done words)
    // review-ds1 C1 · C2: it starts with 'not put yet' and ends saying no store is needed again
    public static string DoneText(IList<(string item, int n)> l) => "아직 안 넣음 — 기지에 들어가면 용도 상자에 넣음(들고 다님): " + ListText(l) + " — 이미 미뤄 둠, 다시 store를 부르지 않아도 됨";
    // review-ds1 C4: a carried item let go; C7: the no-chest words' owner part (a carried item only: mine, not another's share)
    public static string LetGoText(string item) => $"넣을 용도 상자에 자리가 없거나 길이 없어 {item}을 그냥 들고 있음";
    public static string NoChestWho(bool carriedOnly) => carriedOnly ? "내가 기지에 넣기로 미룬" : "가방의 남의 몫·남는 것";
    // 규칙 7: me.bag_defer — not 'do not use': used, it is only fewer to put
    public static string BagText(IList<(string item, int n)> l) => l == null || l.Count == 0 ? "" : $"기지에 들어가면 넣을 것: {ListText(l)} (써도 됨 — 쓰면 그만큼 덜 넣음)";
}
