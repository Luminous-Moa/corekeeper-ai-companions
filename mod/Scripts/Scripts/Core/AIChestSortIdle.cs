// 기지 공용 상자 분류 정리 K7 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 5-1 ~ 5-7 · 7-2 K7): the pure rules of the sort
// the idle work does in the main base (사용자 결정 U3: while the idle work runs, and by the host's command). Unity-free (core-tests SORT-K7).
//   SortIdleRun     one member's sort: the caps of one idle work (10 trips or 3 min, then 5 min rest), two failures in a row (120 s rest),
//                   /ai sort off · now, the trip in flight (one chest's takes, AIChestSort.Plan) and what its carries are for
//   Gate            5-7: why the sort is not chosen now (null: it may be)
//   Skips           5-4: the chests and (chest, item) pairs the sort leaves alone — another member's plan where / goal where, a take of
//                   another's under way, a chest another member has open, the host's change (AIChestSort.HostTouching), a share tied there
//   PickOf          the trip's next take as the idle work's pick (its chest wheres)
// Nothing here runs while chestsort is off: the game side asks only when AITestSwitches.ChestSortActive.
using System;
using System.Collections.Generic;

// 5-7: what the gate reads (the game side fills it)
public sealed class SortGateFacts
{
    public bool On;            // chestsort active, the base the member stands in is the sorted main base (Full), its roles made
    public bool InBase;        // inside that base
    public bool Carrying;      // a sort carry is in the bag (it goes into its chest first)
    public int BagFree;        // empty main-inventory slots
    public bool TableLive;     // the base's table read, not stale, every row Live
    public long TableAgeMs = -1;   // since the base's last read (-1: never)
    public string LeaseHolder; // the member holding the base's sort lease now (null: none)
    public string Me = "";
}

public sealed class SortIdleRun
{
    // the counts of one idle work (IdleSeen starts them over when another idle work began)
    public float IdleAt = -999f;
    public int Trips; public float FirstAt = -1f, RestUntil = -1f;
    public int Fails; public float FailRestUntil = -1f;
    public bool Off, NowAsked;   // /ai sort off (until now / the world is left); /ai sort now (rest and caps once)
    // the trip: one chest's takes (Plan), the take in flight, what each carried item is for
    public SortMove Trip; public int Next; public string BaseId = "";
    public SortTake Taking; public string TakingFrom = "", TakingKey = "";   // review-k7 L2: TakingKey — the take errand's skill key (a confirmed take is the sort's only while that skill runs)
    public readonly Dictionary<string, string> CarryTo = new Dictionary<string, string>(StringComparer.Ordinal);   // item → its role chest (key)
    public string LastWhy = "";
    public int CarrySig = int.MinValue;   // review-k7 L1: the ledger's mark of my carry rows when they were last kept in the world's carry file

    public bool TripOn => Trip != null && Next < Trip.Takes.Count;
    // review-k7 L2: another idle work — the take that never started is forgotten too (a later take of an LLM plan is never a sort carry)
    public void IdleSeen(float idleStartedAt) { if (idleStartedAt != IdleAt) { IdleAt = idleStartedAt; Trips = 0; FirstAt = -1f; Trip = null; Next = 0; Taking = null; TakingFrom = TakingKey = ""; } }
    public void TakeForget() { Taking = null; TakingFrom = TakingKey = ""; }

    // 5-7 (null: the sort may be chosen). A trip in flight goes on past the caps and rests (they are counted when a trip begins)
    public string Gate(SortGateFacts f, float now)
    {
        if (f == null || !f.On) return "정리하는 기지가 아님";
        if (!f.InBase) return "기지 밖";
        if (Off) return "호스트가 끔(/ai sort off)";
        if (f.Carrying && !TripOn) return "운반 중 — 먼저 용도 상자에 넣음";
        if (f.BagFree < AIChestSort.MinBagFree) return $"가방 빈 칸 {f.BagFree} < {AIChestSort.MinBagFree}";
        if (!f.TableLive || f.TableAgeMs < 0 || f.TableAgeMs > AIChestSort.FreshMs) return f.TableAgeMs < 0 ? "상자 표 없음" : $"상자 표가 오래됨({f.TableAgeMs / 1000}초)";
        if (!string.IsNullOrEmpty(f.LeaseHolder) && f.LeaseHolder != f.Me) return $"다른 멤버가 정리 중({f.LeaseHolder})";
        if (TripOn) return null;
        if (FailRestUntil > now) return $"연속 실패 — {Math.Ceiling(FailRestUntil - now)}초 쉼";
        if (NowAsked) return null;
        if (Trips >= AIChestSort.TripsPerIdle || FirstAt >= 0f && (now - FirstAt) * 1000f >= AIChestSort.IdleCapMs)
        {
            RestUntil = now + AIChestSort.RestMs / 1000f; Trips = 0; FirstAt = -1f;
            return "한 대기 상한 — 5분 쉼";
        }
        if (RestUntil > now) return $"쉼 {Math.Ceiling(RestUntil - now)}초";
        return null;
    }
    // a trip begins (Plan gave takes out of one chest)
    public void TripBegin(SortMove m, string baseId, float now)
    {
        Trip = m; Next = 0; BaseId = baseId ?? "";
        Trips++; if (FirstAt < 0f) FirstAt = now;
        NowAsked = false;
    }
    public SortTake NextTake() => TripOn ? Trip.Takes[Next] : null;
    // the next take could not be made (none left there, none I may take, no way) — skipped, counted as a failure
    public void TakeSkipped(float now) { Next++; Fail(now); if (!TripOn) Trip = null; }
    public void TakeStarted(SortTake t, string from, string key = "") { Taking = t; TakingFrom = from ?? ""; TakingKey = key ?? ""; }
    // the take's errand ended (ok: done); the trip goes on to its next take
    public void TakeEnded(bool ok, float now)
    {
        var t = Taking; Taking = null; TakingKey = "";
        if (ok) Fails = 0; else Fail(now);
        if (t != null && Trip != null && Next < Trip.Takes.Count && ReferenceEquals(Trip.Takes[Next], t)) Next++;
        if (!TripOn) Trip = null;
    }
    void Fail(float now)
    {
        Fails++;
        if (Fails >= 2) { FailRestUntil = now + AIChestSort.FailRestMs / 1000f; Fails = 0; Trip = null; }
    }
    public void Now() { NowAsked = true; Off = false; RestUntil = -1f; FailRestUntil = -1f; }
}

// 5-4: the facts of what the sort leaves alone (the game side reads them; the tile is the chest's)
public sealed class SortSkipFacts
{
    public IList<SortChest> Rows = new List<SortChest>();
    public IList<string> OtherWheres = new List<string>();     // another member's plan step wheres left and its goal's where
    public IList<string> Busy = new List<string>();            // another member's take under way (ShareRegistry.BusyWheres)
    public IList<(int x, int y)> OpenByOthers = new List<(int, int)>();   // a chest another member has open
    public IList<(string where, string item)> Shares = new List<(string, string)>();   // ShareRegistry.ChestShares
    public Func<int, int, long> MemberTouch;                    // the last confirmed put / take of any member into the chest at (x, y), 0 none
    public long NowMs;
}

public static class AIChestSortIdle
{
    static string Tile(int x, int y) => x + "," + y;
    // the chest keys and "key|item" pairs Plan leaves out, and why (for the log: "-2,0 남의 계획 · 2,-2 호스트")
    public static void Skips(SortSkipFacts f, HashSet<string> chests, HashSet<string> pairs, List<string> why)
    {
        if (f == null || f.Rows == null) return;
        var byTile = new Dictionary<string, SortChest>(StringComparer.Ordinal);
        foreach (var c in f.Rows) if (c != null) byTile[Tile(c.X, c.Y)] = c;
        void Skip(string where, string what)
        {
            if (!AIPlanCode.TileOf(where, out int x, out int y) || !byTile.TryGetValue(Tile(x, y), out var c)) return;
            if (chests.Add(c.Key)) why?.Add($"{x},{y} {what}");
        }
        foreach (var w in f.OtherWheres ?? new List<string>()) Skip(w, "남의 계획");
        foreach (var w in f.Busy ?? new List<string>()) Skip(w, "남이 꺼내는 중");
        foreach (var (x, y) in f.OpenByOthers ?? new List<(int, int)>()) Skip(Tile(x, y), "남이 열어 둠");
        foreach (var c in f.Rows)
        {
            if (c == null) continue;
            long touch = f.MemberTouch?.Invoke(c.X, c.Y) ?? 0;
            if (AIChestSort.HostTouching(c.ChangedMs, touch, f.NowMs) && chests.Add(c.Key)) why?.Add($"{c.X},{c.Y} 호스트가 만지는 중");
        }
        foreach (var (where, item) in f.Shares ?? new List<(string, string)>())
            if (AIPlanCode.TileOf(where, out int x, out int y) && byTile.TryGetValue(Tile(x, y), out var c) && pairs.Add(c.Key + "|" + item)) why?.Add($"{x},{y} {item} 맡긴 몫");
    }
    // the trip's take as the idle work's pick: its chests as wheres (chest:x,y), gear marked (it goes into its chest at the next look)
    public static IdleSortPick PickOf(SortTake t, IList<SortChest> rows, string fromKey)
    {
        if (t == null || rows == null) return null;
        SortChest from = null, to = null;
        foreach (var c in rows) { if (c == null) continue; if (c.Key == fromKey) from = c; if (c.Key == t.To) to = c; }
        if (from == null || to == null) return null;
        return new IdleSortPick { Item = t.Item, Count = t.N, From = $"chest:{from.X},{from.Y}", To = $"chest:{to.X},{to.Y}", Gear = t.Group == ChestGroup.Gear, Slot = t.Slot, Variation = t.Variation, Dur = t.Dur, GearKey = t.GearKey };   // X7b: a marked piece's slot (-1 none)
    }
    // review-k7 F1: a slot's item is passed over as a sort carry only while the bag holds no more of its kind than the carry — any more is the
    // sorter's own, and then nothing of that kind is passed over
    public static bool OnlyCarry(long bag, int carry) => carry > 0 && bag <= carry;
    // review-k7b N1: a gear kind held in a hand (weapon, tool, can, seeder, instrument — objectType outside armor / accessory / bag 100..108)
    public static bool HandGear(int objectType) => AIChestSort.IsGearType(objectType) && !(objectType >= 100 && objectType <= 108);
    // review-k7b N1 (the game side's SortMineGear): one gear slot makes its kind mine — a hand gear only in my hand / chosen hand, other gear
    // anywhere in my main inventory (worn slots are not passed in)
    public static bool MineSlot(int objectType, bool inHand) => !HandGear(objectType) || inHand;

    // ---- review-k7 L1 (HEAD 결정: 물건 보존): the sort carries kept across a world leave — AIPlayers/<world>/chest-sort-carry.txt, one line a row
    // "member TAB item TAB count TAB toChest [TAB durabilities]". A member's rows come back at its first active tick (no more than its bag holds)
    // and stay a sort carry (deposited into its role chest, never the member's own). review-k7b N3: a row of a stack-1 item (gear) carries the
    // state (ObjectDataCD.amount: durability, a can's water) of each carried slot ("120,87"); it comes back only for a slot of the same id in
    // the same state — a gear of the same kind got since is not taken for the carry. A row with none (a stacking item) counts as before.
    public const string CarryFileName = "chest-sort-carry.txt";
    public static string CarryWrite(IDictionary<string, List<(string item, int n, string to, string dur)>> rows)
    {
        var sb = new System.Text.StringBuilder();
        if (rows == null) return "";
        var members = new List<string>(rows.Keys); members.Sort(StringComparer.Ordinal);
        foreach (var m in members)
            foreach (var r in rows[m])
                if (r.n > 0 && !string.IsNullOrEmpty(r.item) && !string.IsNullOrEmpty(m))
                {
                    sb.Append(Clean(m)).Append('\t').Append(Clean(r.item)).Append('\t').Append(r.n.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\t').Append(Clean(r.to));
                    if (!string.IsNullOrEmpty(r.dur)) sb.Append('\t').Append(Clean(r.dur));
                    sb.Append('\n');
                }
        return sb.ToString();
    }
    static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    public static Dictionary<string, List<(string item, int n, string to, string dur)>> CarryParse(string text)
    {
        var d = new Dictionary<string, List<(string item, int n, string to, string dur)>>(StringComparer.Ordinal);
        foreach (var line in (text ?? "").Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\t');
            if (p.Length < 3 || string.IsNullOrEmpty(p[0]) || string.IsNullOrEmpty(p[1]) || !int.TryParse(p[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) || n <= 0) continue;
            if (!char.IsLetter(p[1][0])) continue;   // review-k7b M2: an item is a name (a number would parse as an ObjectID)
            if (!d.TryGetValue(p[0], out var l)) d[p[0]] = l = new List<(string, int, string, string)>();
            l.Add((p[1], n, p.Length > 3 ? p[3] : "", p.Length > 4 ? p[4] : ""));
        }
        return d;
    }
    // what comes back of a saved carry: no more than the bag holds of it now (used / dropped since: less)
    public static int CarryBack(int saved, int bag) => Math.Max(0, Math.Min(saved, bag));
    // review-k7b N3: the states of the carried slots ("120,87"), and how many of the slots now (their states) match them one for one
    public static string DurText(IList<int> states) { if (states == null || states.Count == 0) return ""; var l = new List<int>(states); l.Sort(); return string.Join(",", l); }
    public static int DurMatch(string dur, IList<int> slots)
    {
        if (string.IsNullOrEmpty(dur) || slots == null) return 0;
        var left = new List<int>(slots); int n = 0;
        foreach (var s in dur.Split(','))
            if (int.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int v)) { int i = left.IndexOf(v); if (i >= 0) { left.RemoveAt(i); n++; } }
        return n;
    }
    public static bool CarrySame(List<(string item, int n, string to, string dur)> a, List<(string item, int n, string to, string dur)> b)
    {
        int ca = a?.Count ?? 0, cb = b?.Count ?? 0; if (ca != cb) return false;
        for (int i = 0; i < ca; i++) if (a[i].item != b[i].item || a[i].n != b[i].n || a[i].to != b[i].to || (a[i].dur ?? "") != (b[i].dur ?? "")) return false;
        return true;
    }

    // the log's words of one trip
    public static string TripText(SortMove m)
    {
        if (m == null) return "";
        var l = new List<string>(); foreach (var t in m.Takes) l.Add($"{t.Item} {t.N}→{t.To}");
        return $"{m.From}: {string.Join(", ", l)} (misplaced {m.Misplaced})";
    }
}
