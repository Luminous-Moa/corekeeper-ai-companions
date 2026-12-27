// AIExpCore — the upper LLM's experience memory, step 1 (session 코어키퍼-AI-캐릭터, branch LLM-기억;
// work/2026-11/2026-11-04-LLM-기억/1-구현.md). Plain C# without Unity so Tools/exp-sim runs the same code offline.
//
// Files per character and world (AIPlayers/<world>/<member>/, next to memory.json):
//   events.jsonl   L1, append only, the source. One event per line (ExpRecorder.Event). Rotated to
//                  events-<yyyyMMddHHmmss>.jsonl past 8 MB; never read in normal play (only the tail at load).
//   goals.jsonl    L2, one line per goal run that ended (the goal_end event's payload). Derived: rebuilt from the
//                  events when missing or damaged. Read once at load, then kept in memory.
//   exp_state.json next event id, play seconds, the goal run still open, items/bosses/areas seen. Swapped in from a
//                  temporary file; the previous one stays as exp_state.json.bak.
// The files are written by ExpRecorder.Writer (Core/AIRecordWriter.cs, 2026-11-13 기록쓰기분리): in the mod the shared
// writer thread (one FIFO for every character: events -> goals -> state in the order posted, the rotation on that
// thread); Inline (at once, on the caller) for the tests and exp-sim. Load waits for this folder's writes first.
//
// A goal run is one goal adopted by AIBrain.SetGoal until it ends; its id ("<session>.<event id>") is not the goal
// revision (that also changes on self-defence start/end). The same goal set again keeps its run. Downs are events
// inside a run, not its end. Only completed and blocked are judged results; cancelled (host), replaced, system
// (Decisions call trouble), unknown (the end was not seen) and exhausted (nothing left to explore) are not failures.
// Whether a goal's latest block still stands is judged by its cause only (ExpResolve), from the conditions at the run's
// end; without a measured change it turns "too old to judge" after a time that grows with each repeat.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

public static class ExpJson
{
    public static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int first = -1;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' || c == '"' || c < 0x20) { first = i; break; }
        }
        if (first < 0) return s;
        var sb = new StringBuilder(s.Length + 8);
        if (first > 0) sb.Append(s, 0, first);
        for (int i = first; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: if (c < 0x20) sb.Append(' '); else sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
    public static string S(string s) => "\"" + Esc(s) + "\"";
    public static string N(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);
    public static string Arr(IEnumerable<string> items) => "[" + string.Join(",", (items ?? Enumerable.Empty<string>()).Select(S)) + "]";

    public static object Parse(string t)
    {
        int i = 0;
        try { return Val(t, ref i); } catch { return null; }
    }
    private static void Ws(string t, ref int i) { while (i < t.Length && char.IsWhiteSpace(t[i])) i++; }
    private static object Val(string t, ref int i)
    {
        Ws(t, ref i);
        char c = t[i];
        if (c == '{')
        {
            var d = new Dictionary<string, object>(); i++;
            Ws(t, ref i);
            if (t[i] == '}') { i++; return d; }
            while (true)
            {
                Ws(t, ref i); string k = Str(t, ref i); Ws(t, ref i); i++; // ':'
                d[k] = Val(t, ref i); Ws(t, ref i);
                if (t[i] == ',') { i++; continue; }
                i++; return d;
            }
        }
        if (c == '[')
        {
            var l = new List<object>(); i++;
            Ws(t, ref i);
            if (t[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(Val(t, ref i)); Ws(t, ref i);
                if (t[i] == ',') { i++; continue; }
                i++; return l;
            }
        }
        if (c == '"') return Str(t, ref i);
        if (t.Length - i >= 4 && string.CompareOrdinal(t, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (t.Length - i >= 5 && string.CompareOrdinal(t, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (t.Length - i >= 4 && string.CompareOrdinal(t, i, "null", 0, 4) == 0) { i += 4; return null; }
        int s = i;
        while (i < t.Length && "+-0123456789.eE".IndexOf(t[i]) >= 0) i++;
        return double.Parse(t.Substring(s, i - s), CultureInfo.InvariantCulture);
    }
    private static string Str(string t, ref int i)
    {
        var sb = new StringBuilder(); i++;
        while (t[i] != '"')
        {
            char c = t[i++];
            if (c != '\\') { sb.Append(c); continue; }
            char e = t[i++];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u': sb.Append((char)int.Parse(t.Substring(i, 4), NumberStyles.HexNumber)); i += 4; break;
                default: sb.Append(e); break;
            }
        }
        i++;
        return sb.ToString();
    }

    public static string GetS(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out var v) && v is string s ? s : "";
    public static double GetD(Dictionary<string, object> d, string k, double def = 0) => d != null && d.TryGetValue(k, out var v) && v is double x ? x : def;
    public static int GetI(Dictionary<string, object> d, string k, int def = 0) => (int)GetD(d, k, def);
    public static bool TryInt32(object raw, out int value)
    {
        value = 0;
        if (!(raw is double n) || n < int.MinValue || n > int.MaxValue || n != Math.Truncate(n)) return false;
        value = (int)n;
        return true;
    }
    public static int ReadCount(Dictionary<string, object> d, string key, int missing = -1)
    {
        if (!d.TryGetValue(key, out var raw)) return missing;
        return TryInt32(raw, out var n) && n >= 0 ? n : -1;
    }
    public static long GetL(Dictionary<string, object> d, string k, long def = 0) => (long)GetD(d, k, def);
    public static Dictionary<string, object> GetO(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out var v) ? v as Dictionary<string, object> : null;
    public static List<string> GetSA(Dictionary<string, object> d, string k)
    {
        var r = new List<string>();
        if (d != null && d.TryGetValue(k, out var v) && v is List<object> l) foreach (var x in l) if (x is string s) r.Add(s);
        return r;
    }
}

// What can explain a result and what can undo a block: gear levels (the game's ObjectInfo.level of the best working
// pick / melee weapon / armor piece in the inventory), max health, where, and what has been found so far (explored
// cells, station kinds, remembered ores of the goal's item), all from the mod's existing records (AIMemory). Unknown
// stays empty or -1.
public sealed class ExpCond
{
    public int hpMax = -1;
    public string hand = "";
    public string tool = ""; public int toolLv = -1;
    public string weapon = ""; public int weaponLv = -1;
    public int armorLv = -1;
    public string area = "";      // biome where the character stands (Slime, Larva, Stone, Nature, Sea, Desert, ...)
    public string cell = "";      // 16-tile cell "cx,cy"
    public int coreDist = -1;
    public int mates;             // other players on screen
    public int hunger = -1;
    public int seen = -1;         // observed count (seenUnit 0 = legacy 4x4, 1 = 1x1 tiles)
    public int seenUnit;
    public int stations = -1;     // kinds of crafting stations remembered
    public int ore = -1;          // remembered ores of the goal's item (set at a goal's end)

    public string ToJson() =>
        $"{{\"hp\":{hpMax},\"hand\":{ExpJson.S(hand)},\"tool\":{ExpJson.S(tool)},\"tlv\":{toolLv},\"wpn\":{ExpJson.S(weapon)},\"wlv\":{weaponLv},\"alv\":{armorLv},\"area\":{ExpJson.S(area)},\"cell\":{ExpJson.S(cell)},\"core\":{coreDist},\"mates\":{mates},\"hunger\":{hunger},\"seen\":{seen}{(seen >= 0 && seenUnit > 0 ? ",\"su\":1" : "")},\"st\":{stations},\"ore\":{ore}}}";

    public static ExpCond From(Dictionary<string, object> d)
    {
        var c = new ExpCond();
        if (d == null) return c;
        c.hpMax = ExpJson.GetI(d, "hp", -1); c.hand = ExpJson.GetS(d, "hand");
        c.tool = ExpJson.GetS(d, "tool"); c.toolLv = ExpJson.GetI(d, "tlv", -1);
        c.weapon = ExpJson.GetS(d, "wpn"); c.weaponLv = ExpJson.GetI(d, "wlv", -1);
        c.armorLv = ExpJson.GetI(d, "alv", -1); c.area = ExpJson.GetS(d, "area"); c.cell = ExpJson.GetS(d, "cell");
        c.coreDist = ExpJson.GetI(d, "core", -1); c.mates = ExpJson.GetI(d, "mates"); c.hunger = ExpJson.GetI(d, "hunger", -1);
        c.seen = ExpJson.GetI(d, "seen", -1); c.seenUnit = ExpJson.GetI(d, "su", 0); c.stations = ExpJson.GetI(d, "st", -1); c.ore = ExpJson.GetI(d, "ore", -1);
        return c;
    }

    public string Short() => ShortOf(this);

    public static string ShortOf(ExpCond c)
    {
        c = c ?? new ExpCond();
        return $"캐는 도구 {(c.tool == "" ? "없음" : c.tool)}(레벨 {c.toolLv}), 무기 {(c.weapon == "" ? "없음" : c.weapon)}(레벨 {c.weaponLv}), 방어구 레벨 {c.armorLv}, 최대 체력 {c.hpMax}, 지역 {(c.area == "" ? "모름" : c.area)}";
    }

    public static ExpCond CopyOf(ExpCond src)
    {
        if (src == null) return null;
        return new ExpCond
        {
            hpMax = src.hpMax, hand = src.hand ?? "",
            tool = src.tool ?? "", toolLv = src.toolLv,
            weapon = src.weapon ?? "", weaponLv = src.weaponLv,
            armorLv = src.armorLv, area = src.area ?? "", cell = src.cell ?? "",
            coreDist = src.coreDist, mates = src.mates, hunger = src.hunger,
            seen = src.seen, seenUnit = src.seenUnit, stations = src.stations, ore = src.ore,
        };
    }
}

// 기억 정비 R2·R4 (2026-11-12): what the game side read at a run's end — the count (gather / craft), the outputs taken
// (smelt), the things moved (give / take / drop) and the tile. Given to every end: a goal's own end, a replaced goal
// (it ended with got -1: 9 of 9 on 11-11, ~90 copper ores not in the record) and a reset.
public sealed class ExpEndExtra
{
    public int got = -1, took = -1, moved = -1;
    public int doneN = -1, doneM = -1;   // a range farm step's done tiles of done + not done (the step result's n/m)
    public int[] tile;
    public EndBy by = EndBy.None;
    public long timelineSeq, endSeq;
    public int[] ordersSet { get; private set; }
    public int[] ordersEnd { get; private set; }

    public void SelectOrders(bool sameRun, int[] atSet, int[] stop, int[] beforeTransfer, int[] carried)
    {
        ordersSet = sameRun ? CopyOrderIds(atSet) : null;
        ordersEnd = sameRun ? CopyOrderIds(stop ?? beforeTransfer ?? carried) : null;
    }

    internal static int[] CopyOrderIds(int[] ids)
        => ids == null || Array.Exists(ids, id => id <= 0) ? null : AIStepResult.OrdersOf(ids);

    public static int[] TileOf(System.Collections.Generic.Dictionary<string, object> d)
    {
        if (d == null || !d.TryGetValue("tile", out var o) || !(o is System.Collections.Generic.List<object> l) || l.Count != 2) return null;
        try { return new[] { Convert.ToInt32(l[0]), Convert.ToInt32(l[1]) }; } catch { return null; }
    }
}

// One observed moment of a character: the real time, the play time, where it stood, its goal run open then and the people there. An
// event settled later than it was seen (a fight's end, a boss lost or fallen, an area settled) is written with this moment: d.at (the
// event's own t stays when it was written), d.tile, d.with and its run.
public sealed class ExpMoment
{
    public long T;
    public double Play;
    public int[] Tile;                  // null: not known
    public string Run;                  // null: no goal run open
    public IList<string> With;          // within 10 tiles, alive, nearest first ("Gemini(AI)", "Luminous(호스트)"); null: not looked
    public IList<string> OnScreen;      // everyone on its screen, the same names; null: not looked

    public string AtJson() => AtJson(T, Play);
    public static string AtJson(long t, double play) => TimeJson("at", t, play);
    public static string TimeJson(string key, long t, double play) => $",\"{key}\":{{\"t\":{t},\"play\":{ExpJson.N(Math.Round(play, 1))}}}";
    // the d parts of a tile and of the people near; "" when not known. An empty list says it was looked at and nobody was there
    public static string TileJson(string key, int[] tile) => tile == null ? "" : $",\"{key}\":[{tile[0]},{tile[1]}]";
    public static string WithJson(IList<string> with) => with == null ? "" : $",\"with\":{ExpJson.Arr(with)}";
}

// 기록 쪽 엮기 M2 (2026-11-15, design work/2026-11/2026-11-15-기억앞단-전호출 5-1 L7·L8·L9; user decision "시간도 무조건
// 남겨야 해"): every line of the new records carries both clocks — "t" (unix seconds, the clock of every event's t) and
// "clock" (the same moment as local ISO 8601 time with its offset and milliseconds, "2026-11-15T15:40:12.345+09:00") — and
// play seconds ("play", the clock of every event's play).
public static class ExpClock
{
    public static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
    public static string Now() => Iso(DateTimeOffset.Now);
}

// M2 L7: an exit the travel skill took during a goal run that did not lead on (AITravel.NoteExitResult: the same result
// travel-memory.json keeps as the exit's outcome). Kept on the open run and written with its goal_end (d.blocked) and its
// goals.jsonl line; one entry per time it happened, each with its own times. key: the exit's travel-memory key
// ("g:x,y:E"), tile: its gate tile, dir: the outward step (E W N S), why: the travel skill's outcome word for word, steps:
// tiles walked past the gate. At most Max entries a run; the rest are counted (blocked_more).
public sealed class ExpBlocked
{
    public const int Max = 20;
    public string key = "", dir = "", why = "", clock = "";
    public int x, y, steps;
    public long t;
    public double play;

    // The outcomes AITravel writes (Halt / CloseBranch) that say the chosen way did not go on. A way that went on
    // ("공간 N로 이어짐"), a pause (dark, lost, a fork to choose) and an exit left for another choice (aborted) are not.
    // The first four are AITravel's own words; the last two are AITravelRules.DeadEndHalt / LoopHalt (core-tests RL
    // checks the words are the same). move-goto 막힘 말 나누기 (사용자 결정 2026-11-15, 3ce85b54): '고른 쪽 끝이 막힘' was only
    // split into '고른 쪽 끝에 이어지는 통로 없음' and '고른 쪽 끝에서 통로가 여럿' (both blocked); '고른 출구가 막힘' became
    // AITravelRules.RelostHalt, its own kind of halt (the map changed, no wall was read) and not blocked.
    public static readonly string[] Outcomes = { WalkHaltWords.GoneOutcome, WalkHaltWords.SideNoneOutcome, WalkHaltWords.SideManyOutcome, WalkHaltWords.NavFailOutcome, WalkHaltWords.DeadEndOutcome, WalkHaltWords.LoopOutcome };
    // the words list for the bridge's readers and the tests that hold it to AITravel's words (core-tests RL7); the mod decides blocked by
    // the outcome's kind (ExitOutcomes.Blocked, held to these words by WE6's table) and never calls IsBlocked
    public static bool IsBlocked(string outcome) => !string.IsNullOrEmpty(outcome) && Array.IndexOf(Outcomes, outcome) >= 0;
    public static string Dir(int dir) => "EWNS"[dir & 3].ToString();
    public static string Key(int x, int y, string dir) => "g:" + x + "," + y + ":" + dir;

    public string ToJson() =>
        $"{{\"key\":{ExpJson.S(key)},\"tile\":[{x},{y}],\"dir\":{ExpJson.S(dir)},\"why\":{ExpJson.S(why)},\"steps\":{steps},\"t\":{t},\"play\":{ExpJson.N(play)},\"clock\":{ExpJson.S(clock)}}}";

    public static ExpBlocked From(Dictionary<string, object> d)
    {
        if (d == null) return null;
        var tile = ExpEndExtra.TileOf(d);
        return new ExpBlocked
        {
            key = ExpJson.GetS(d, "key"), dir = ExpJson.GetS(d, "dir"), why = ExpJson.GetS(d, "why"), clock = ExpJson.GetS(d, "clock"),
            x = tile != null ? tile[0] : 0, y = tile != null ? tile[1] : 0, steps = ExpJson.GetI(d, "steps"), t = ExpJson.GetL(d, "t"), play = ExpJson.GetD(d, "play"),
        };
    }
}

// One goal run (L2 line).
public sealed class ExpRun
{
    public string run = "", sess = "", key = "", kind = "", item = "", source = "", sourceRaw = "";
    public string to = "";        // whom the goal is with (호스트-기억): a give's recipient, the host a follow goes after
    public int count;
    public int start = -1;        // the item's inventory count when the run started (gather/craft)
    public int resets;            // the same goal set again while it ran (one run, not two)
    public string outcome = "";   // completed | blocked | exhausted | cancelled | replaced | system | unknown
    public EndBy by = EndBy.None; // who ended a cancelled run (written when set; read back directly without parsing cause)
    public string cls = "";       // blocked cause class: tool_weak | no_source | cannot_craft | only_wait
    public string cause = "";     // the game's own words (trimmed)
    public int got = -1;          // observed progress (gather/craft)
    public double secs;           // play seconds from start to end
    public int downs;
    public List<string> downBy = new List<string>();
    public string area = "";      // where the goal was worked (the biome seen most during the run)
    public ExpCond c0 = new ExpCond(), c1 = new ExpCond();
    public ExpCond cDown;         // conditions at the last down in the run (null: none)
    public int craftMissing = -1; // craft goals at the end: material units still missing for one (AICraft.Materials)
    public int craftStation = -1; // ... a station that makes it: 0 none known, 1 remembered, 2 at hand (in view or by hand)
    public int placeSlot = -1;    // main-base plan place goals at the end: 0 no usable free slot, 1 usable free slot, -1 not applicable / unknown
    public long t0, t1;           // unix seconds
    public double play0, play1;   // play seconds of this character in this world
    public long ev0, ev1;         // goal_start / goal_end event ids
    // 기억 정비 R2·R4 (2026-11-12): written only when known (-1 / null: not written, an old line reads the same)
    public int took = -1;         // smelt: the outputs taken out of the station during the run (AISmelt progress)
    public int moved = -1;        // give / take / drop: the things moved for the goal (AIInventory)
    public int doneN = -1, doneM = -1;   // a range farm step: done tiles n of m (done + not done); -1: not a range step
    public int[] tile;            // where the character stood at the end
    public int[] ordersSet, ordersEnd;   // last setting / immediately before ending. Empty is known, null is unknown.
    // M2 L7 (2026-11-15): the exits found blocked during the run (written only when there is one: other lines stay as they were)
    public List<ExpBlocked> blocked = new List<ExpBlocked>();
    public int blockedMore;       // blocked exits past ExpBlocked.Max (counted, not kept)
    // the interaction record (AIActLog; each written only when set: a run without them writes its line as before): the goal's mode and
    // where (the last where when the same goal was set again elsewhere), the ok tiles and failures per (act, item, where), and the
    // failure events past AIActFact.MaxActs (counted, not written)
    public string mode = "", where = "";
    public List<ExpActSum> acts = new List<ExpActSum>();
    public int actsFailMore;
    public long TimelineSeq, EndSeq;   // in-memory timeline sequence and logical end key (0 when loaded from disk)

    public bool Judged => outcome == "completed" || outcome == "blocked";
    // Conditions to judge a block by: the end of the run (gear made during the run counts), else the start.
    public ExpCond EndCond => c1 != null && (c1.toolLv >= 0 || c1.hpMax > 0) ? c1 : c0;

    public static string ByWire(EndBy by) => by == EndBy.Host ? "host" : by == EndBy.Hold ? "hold" : by == EndBy.Code ? "code" : by == EndBy.Upper ? "upper" : by == EndBy.Replace ? "replace" : "";
    public static EndBy ParseBy(string s) => s == "host" ? EndBy.Host : s == "hold" ? EndBy.Hold : s == "code" ? EndBy.Code : s == "upper" ? EndBy.Upper : s == "replace" ? EndBy.Replace : EndBy.None;
    // Disk load compatibility only (ExpRun.From); never called for live runs.
    public static EndBy LegacyCancelledBy(string cause)
    {
        string c = cause ?? "";
        if (c == "/ai stop" || c.StartsWith("/ai goal", StringComparison.Ordinal)) return EndBy.Host;
        if (c.StartsWith(UpperHoldWhy, StringComparison.Ordinal)) return EndBy.Hold;
        return EndBy.Code;
    }

    public string ToJson() =>
        $"{{\"run\":{ExpJson.S(run)},\"sess\":{ExpJson.S(sess)},\"key\":{ExpJson.S(key)},\"kind\":{ExpJson.S(kind)},\"item\":{ExpJson.S(item)},\"count\":{count},\"start\":{start},\"resets\":{resets},\"source\":{ExpJson.S(source)},\"source_raw\":{ExpJson.S(sourceRaw)}," +
        $"\"outcome\":{ExpJson.S(outcome)}{(by != EndBy.None ? ",\"by\":" + ExpJson.S(ByWire(by)) : "")},\"cls\":{ExpJson.S(cls)},\"cause\":{ExpJson.S(cause)},\"got\":{got},\"secs\":{ExpJson.N(secs)},\"downs\":{downs},\"down_by\":{ExpJson.Arr(downBy)},\"area\":{ExpJson.S(area)}," +
        $"\"c0\":{c0.ToJson()},\"c1\":{c1.ToJson()},\"cdown\":{(cDown == null ? "null" : cDown.ToJson())},\"cmiss\":{craftMissing},\"cst\":{craftStation}{(placeSlot >= 0 ? ",\"ps\":" + placeSlot : "")},\"t0\":{t0},\"t1\":{t1},\"play0\":{ExpJson.N(play0)},\"play1\":{ExpJson.N(play1)},\"ev0\":{ev0},\"ev1\":{ev1}{(to != "" ? ",\"to\":" + ExpJson.S(to) : "")}" +
        $"{(took >= 0 ? ",\"took\":" + took : "")}{(moved >= 0 ? ",\"moved\":" + moved : "")}{(doneM >= 0 ? $",\"done_n\":{doneN},\"done_m\":{doneM}" : "")}{(tile != null && tile.Length == 2 ? $",\"tile\":[{tile[0]},{tile[1]}]" : "")}{BlockedJson()}{ActsJson()}" +
        $"{OrdersJson("orders_set", ordersSet)}{OrdersJson("orders_end", ordersEnd)}}}";
    private static string OrdersJson(string key, int[] ids) =>
        ids == null ? "" : $",\"{key}\":[{string.Join(",", ids)}]";
    private static int[] ReadOrders(Dictionary<string, object> d, string key)
    {
        if (!d.TryGetValue(key, out var raw) || !(raw is List<object> values)) return null;
        var ids = new int[values.Count];
        for (int i = 0; i < ids.Length; i++)
            if (!ExpJson.TryInt32(values[i], out ids[i])) return null;
        return ExpEndExtra.CopyOrderIds(ids);
    }
    private string BlockedJson() =>
        (blocked != null && blocked.Count > 0 ? ",\"blocked\":[" + string.Join(",", blocked.Select(b => b.ToJson())) + "]" : "") + (blockedMore > 0 ? ",\"blocked_more\":" + blockedMore : "");
    private string ActsJson() =>
        (!string.IsNullOrEmpty(mode) ? ",\"mode\":" + ExpJson.S(mode) : "") + (!string.IsNullOrEmpty(where) ? ",\"where\":" + ExpJson.S(where) : "")
        + (acts != null && acts.Count > 0 ? ",\"acts\":" + ExpActSum.ListJson(acts) : "") + (actsFailMore > 0 ? ",\"acts_fail_more\":" + actsFailMore : "");
    // the d part of goal_start / goal_continue for the goal's mode and where ("" when neither)
    public static string ModeWhereJson(string mode, string where) =>
        (!string.IsNullOrEmpty(mode) ? ",\"mode\":" + ExpJson.S(mode) : "") + (!string.IsNullOrEmpty(where) ? ",\"where\":" + ExpJson.S(where) : "");

    public static ExpRun From(Dictionary<string, object> d)
    {
        if (d == null) return null;
        var cd = ExpJson.GetO(d, "cdown");
        var r = new ExpRun
        {
            run = ExpJson.GetS(d, "run"), sess = ExpJson.GetS(d, "sess"), key = ExpJson.GetS(d, "key"), kind = ExpJson.GetS(d, "kind"),
            item = ExpJson.GetS(d, "item"), count = ExpJson.GetI(d, "count"), start = ExpJson.GetI(d, "start", -1), resets = ExpJson.GetI(d, "resets"),
            source = ExpJson.GetS(d, "source"), sourceRaw = ExpJson.GetS(d, "source_raw"),
            outcome = ExpJson.GetS(d, "outcome"), cls = ExpJson.GetS(d, "cls"), cause = ExpJson.GetS(d, "cause"), got = ExpJson.GetI(d, "got", -1),
            secs = ExpJson.GetD(d, "secs"), downs = ExpJson.GetI(d, "downs"), downBy = ExpJson.GetSA(d, "down_by"), area = ExpJson.GetS(d, "area"),
            c0 = ExpCond.From(ExpJson.GetO(d, "c0")), c1 = ExpCond.From(ExpJson.GetO(d, "c1")), cDown = cd == null ? null : ExpCond.From(cd), craftMissing = ExpJson.GetI(d, "cmiss", -1), craftStation = ExpJson.GetI(d, "cst", -1), placeSlot = ExpJson.GetI(d, "ps", -1),
            t0 = ExpJson.GetL(d, "t0"), t1 = ExpJson.GetL(d, "t1"), play0 = ExpJson.GetD(d, "play0"), play1 = ExpJson.GetD(d, "play1"),
            ev0 = ExpJson.GetL(d, "ev0"), ev1 = ExpJson.GetL(d, "ev1"), to = ExpJson.GetS(d, "to"),
            took = ExpJson.GetI(d, "took", -1), moved = ExpJson.GetI(d, "moved", -1), tile = ExpEndExtra.TileOf(d),
            ordersSet = ReadOrders(d, "orders_set"), ordersEnd = ReadOrders(d, "orders_end"),
            doneN = ExpJson.GetI(d, "done_n", -1), doneM = ExpJson.GetI(d, "done_m", -1),
            blockedMore = ExpJson.GetI(d, "blocked_more"),
            mode = ExpJson.GetS(d, "mode"), where = ExpJson.GetS(d, "where"), acts = ExpActSum.ListFrom(d.TryGetValue("acts", out var al) ? al : null),
            actsFailMore = ExpJson.ReadCount(d, "acts_fail_more", missing: 0),
        };
        if (d.ContainsKey("by")) r.by = ParseBy(ExpJson.GetS(d, "by"));
        else if (r.outcome == "cancelled") r.by = LegacyCancelledBy(r.cause);
        if (d.TryGetValue("blocked", out var bl) && bl is List<object> bll)
            foreach (var o in bll) { var b = ExpBlocked.From(o as Dictionary<string, object>); if (b != null) r.blocked.Add(b); }
        return string.IsNullOrEmpty(r.run) || string.IsNullOrEmpty(r.key) ? null : r;
    }

    // The reason of a measured step the program completed when its condition was observed (AIGoals.CheckDone).
    public const string ProgramCompletedWhy = "program completed the step: condition observed";
    // Shared goal-end reason sentences used by the places that end goals.
    public const string UpperHoldWhy = "upper LLM hold: ";
    public const string UpperStopWhy = "upper LLM step.stop";
    public const string ChosenCompletedWhy = "AI chose step completion";

    public static string Trim(string s, int n) => s ?? "";
    // 기억 정비 (검수 1-4, 2026-11-12): one roomy ceiling for the upper LLM's own words kept in memory (chat me, plan_result
    // say / why / reason) — neither the bridge nor the mod bounds them, and recalled memory will be put into prompts.
    // Past CapMax: the head and "…(N자 생략)". Old lines are read as they are.
    public const int CapMax = 2000;
    public static string Cap(string s, int max = CapMax) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + $"…({s.Length - max}자 생략)";
    // 기억 정비 R2 (검수 1-3): the count a run's got is measured from — the run's own start when it has one (the goal may
    // have been set again with a later start count), else the goal's.
    public static int RunStart(int runStart, int goalStart) => runStart >= 0 ? Math.Min(runStart, goalStart) : goalStart;

    public static ExpRun CopyOf(ExpRun src)
    {
        if (src == null) return null;
        var db = new List<string>();
        if (src.downBy != null)
            for (int i = 0; i < src.downBy.Count; i++) db.Add(src.downBy[i]);
        return new ExpRun
        {
            run = src.run ?? "", sess = src.sess ?? "", key = src.key ?? "", kind = src.kind ?? "",
            item = src.item ?? "", source = src.source ?? "", sourceRaw = src.sourceRaw ?? "", to = src.to ?? "",
            count = src.count, start = src.start, resets = src.resets,
            outcome = src.outcome ?? "", by = src.by, cls = src.cls ?? "", cause = src.cause ?? "",
            got = src.got, secs = src.secs, downs = src.downs, downBy = db, area = src.area ?? "",
            c0 = ExpCond.CopyOf(src.c0) ?? new ExpCond(),
            c1 = ExpCond.CopyOf(src.c1) ?? new ExpCond(),
            cDown = ExpCond.CopyOf(src.cDown),
            craftMissing = src.craftMissing, craftStation = src.craftStation, placeSlot = src.placeSlot,
            t0 = src.t0, t1 = src.t1, play0 = src.play0, play1 = src.play1, ev0 = src.ev0, ev1 = src.ev1,
            took = src.took, moved = src.moved, doneN = src.doneN, doneM = src.doneM,
            tile = CopyInts(src.tile), ordersSet = CopyInts(src.ordersSet), ordersEnd = CopyInts(src.ordersEnd),
            blockedMore = src.blockedMore, mode = src.mode ?? "", where = src.where ?? "",
            actsFailMore = src.actsFailMore,
            TimelineSeq = src.TimelineSeq, EndSeq = src.EndSeq,
        };
    }

    private static int[] CopyInts(int[] src)
    {
        if (src == null) return null;
        var a = new int[src.Length];
        for (int i = 0; i < src.Length; i++) a[i] = src[i];
        return a;
    }
}

// Whether a goal key's block still stands now. Only the key's latest block after its last completion is judged (a later
// block means the earlier one was already tried again). It is judged by what can undo its cause, from the conditions
// at the end of its run:
//   tool_weak    -> a better pick (pick level up); with known levels nothing else, and no time limit
//   no_source    -> an ore (remembered ores known): that ore remembered in more places; new cells alone are only a
//                   weak hint (shown, no retry, the wait keeps growing). Other items: new cells explored
//   cannot_craft -> for that item: fewer missing materials (AICraft.Materials) or a station that makes it now known
//                   (remembered) or at hand (in view / hand recipe)
//   no_place     -> (store / home) new cells explored (a way to base or a chest spot may open), else time
//   only_wait    -> any new cell explored
//   exhausted    -> (explore) a better pick (digs further), or new cells explored by other goals
// Verdicts: Changed (a measured change: worth a retry), Standing, Stale (no measured change but long ago: not known now).
// The time to Stale doubles with each block since the last completion that came back without a measured change in
// between, whatever its cause (30 min, 1 h, 2 h, 4 h, 8 h; from 10 min when the latest is only_wait). Downs are
// compared by weapon, armor and max health.
public enum ExpVerdict { None, Stale, Changed, Standing }

public static class ExpResolve
{
    public const double WeakRetrySec = 30 * 60, WaitRetrySec = 10 * 60;
    public const int SeenStep = 64, WaitSeenStep = 16, LegacySeenStep = 4, LegacyWaitSeenStep = 1, MaxDoublings = 4;
    public static bool Backoff = true;   // test switch (exp-sim compares the repeats with it off)

    private static int SeenDelta(ExpCond then, ExpCond now)
        => then != null && now != null && then.seen >= 0 && now.seen >= 0 && then.seenUnit == now.seenUnit ? now.seen - then.seen : -1;
    private static int SeenThreshold(ExpCond then, bool onlyWait)
        => then != null && then.seenUnit > 0 ? (onlyWait ? WaitSeenStep : SeenStep) : (onlyWait ? LegacyWaitSeenStep : LegacySeenStep);
    public static string Cls(ExpRun r) => r.outcome == "exhausted" ? "exhausted" : r.cls;
    public static bool IsBlock(ExpRun r) => r.outcome == "blocked" || r.outcome == "exhausted";

    public static double Wait(string cls, int streak)
    {
        double b = cls == "only_wait" ? WaitRetrySec : WeakRetrySec;
        int k = Backoff ? Math.Min(MaxDoublings, Math.Max(0, streak - 1)) : 0;
        return b * (1 << k);
    }

    // A change that can undo this block, measured from the block's end to `later` (ore: remembered ores of the item
    // later; craft: missing material units and station 0 none / 1 remembered / 2 at hand, -1 unknown;
    // placeSlotLater: -1 not a base-plan item / unknown, 0 still no usable design slot, 1 usable design slot now).
    public static bool Measured(ExpRun r, ExpCond later, int oreLater, int craftMissLater, int craftStLater, out string why, int placeSlotLater = -1)
    {
        var e = r.EndCond;
        int ds = SeenDelta(e, later);
        int step = SeenThreshold(e, false), waitStep = SeenThreshold(e, true);
        switch (Cls(r))
        {
            case "tool_weak":
                if (e.toolLv >= 0 && later.toolLv > e.toolLv) { why = $"캐는 도구 레벨 {e.toolLv}→{later.toolLv}"; return true; }
                break;
            case "no_source":
                if (e.ore >= 0) { if (oreLater > e.ore) { why = $"그 뒤 {r.item}을(를) {oreLater - e.ore}곳 더 기억함"; return true; } break; }   // an ore: measured directly
                if (ds >= step) { why = $"그 뒤 새 땅 {ds}칸을 봄"; return true; }
                break;
            case "cannot_craft":
                if (r.craftStation >= 0 && craftStLater > r.craftStation) { why = craftStLater == 2 ? "그 뒤 이 품목을 만드는 제작대가 가까이 있음" : "그 뒤 이 품목을 만드는 제작대를 기억함"; return true; }
                if (r.craftMissing > 0 && craftMissLater >= 0 && craftMissLater < r.craftMissing) { why = $"그 뒤 모자란 재료 {r.craftMissing}→{craftMissLater}개"; return true; }
                break;
            case "no_spot":
                if (r.placeSlot == 0)
                {
                    if (placeSlotLater > 0) { why = "기지 설계에 놓을 자리가 생김"; return true; }
                    if (placeSlotLater == 0) break;
                }
                if (ds >= step) { why = $"그 뒤 새 땅 {ds}칸을 봄"; return true; }
                break;
            case "no_place":
                if (ds >= step) { why = $"그 뒤 새 땅 {ds}칸을 봄"; return true; }
                break;
            case "only_wait":
                if (ds >= waitStep) { why = $"그 뒤 새 땅 {ds}칸을 봄"; return true; }
                break;
            case "exhausted":
                if (e.toolLv >= 0 && later.toolLv > e.toolLv) { why = $"캐는 도구 레벨 {e.toolLv}→{later.toolLv}(더 파 들어갈 수 있음)"; return true; }
                if (ds >= step) { why = $"그 뒤 새 땅 {ds}칸을 봄"; return true; }
                break;
            case "boss_firepower":
            case "boss_defeat":
            {
                var up = FightUpgradeDiff(r.cDown ?? e, later);
                if (up.Count > 0) { why = string.Join(", ", up); return true; }
                break;
            }
            case "boss_missing":
                if (ds >= step) { why = $"그 뒤 새 땅 {ds}칸을 봄"; return true; }
                break;
            case "boss_unsupported":
                break;
        }
        why = ""; return false;
    }

    private static string Unchanged(ExpRun r, ExpCond now, int craftMiss, int craftSt, int placeSlot = -1)
    {
        switch (Cls(r))
        {
            case "tool_weak": return $"캐는 도구 레벨이 그대로 {now.toolLv}";
            case "no_source":
                {
                    int ds = SeenDelta(r.EndCond, now);
                    return r.EndCond.ore >= 0 && ds > 0 ? $"새 땅 {ds}칸을 봤지만 {r.item}은(는) 더 기억하지 못함" : "그 뒤 새로 찾은 땅·광석 없음";
                }
            case "cannot_craft": return $"모자란 재료 {(craftMiss >= 0 ? craftMiss + "개" : "모름")}·제작대 {(craftSt == 2 ? "가까이 있음" : craftSt == 1 ? "기억함" : craftSt == 0 ? "모름" : "?")} 그대로";
            case "no_spot": return r.placeSlot == 0 && placeSlot == 0 ? "기지 설계에 놓을 자리가 아직 없음" : "그 뒤 새로 본 땅 없음";
            case "no_place":
            case "exhausted": return "그 뒤 새로 본 땅 없음";
            case "only_wait": return "잠깐 할 행동이 없던 상태";
            case "boss_firepower":
            case "boss_defeat": return "무기·방어구·체력 그대로";
            case "boss_missing": return "그 뒤 새로 본 땅 없음";
            case "boss_unsupported": return "아직 지원하지 않는 보스";
            default: return "이전 상태 그대로";
        }
    }

    // The latest blocks (any cause), back to one that came after a measured change (judged by the earlier block's cause).
    public static int Streak(List<ExpRun> blocks)
    {
        int n = 1;
        for (int i = blocks.Count - 2; i >= 0; i--)
        {
            var b = blocks[i];
            var nx = blocks[i + 1];
            if (Measured(b, nx.EndCond, nx.EndCond.ore, nx.craftMissing, nx.craftStation, out _, nx.placeSlot)) break;
            n++;
        }
        return n;
    }

    private static bool StartsWithNewLand(string s) => s != null && s.Length >= 3 && s[0] == '새' && s[1] == ' ' && s[2] == '땅';

    // blocks: the key's blocks after its last completion, end order (the latest is judged).
    public static ExpVerdict Judge(List<ExpRun> blocks, ExpCond now, double playNow, Func<string, int> oreNow, Func<string, (int miss, int st)> craftNow, out string why, out int streak, Func<string, int> placeSlotNow = null)
    {
        var r = blocks[blocks.Count - 1];
        int oreL = r.item != "" && oreNow != null ? oreNow(r.item) : -1;
        var cr = r.item != "" && craftNow != null && Cls(r) == "cannot_craft" ? craftNow(r.item) : (-1, -1);
        int placeSlotL = r.item != "" && placeSlotNow != null && Cls(r) == "no_spot" ? placeSlotNow(r.item) : -1;
        return Judge(blocks, now, playNow, oreL, cr.Item1, cr.Item2, out why, out streak, placeSlotL);
    }

    public static ExpVerdict Judge(List<ExpRun> blocks, ExpCond now, double playNow, int oreLater, int craftMissLater, int craftStLater, out string why, out int streak, int placeSlotLater = -1)
    {
        var r = blocks[blocks.Count - 1];
        streak = Streak(blocks);
        if (Measured(r, now, oreLater, craftMissLater, craftStLater, out why, placeSlotLater)) return ExpVerdict.Changed;
        string cls = Cls(r);
        if (cls == "tool_weak" && r.EndCond.toolLv >= 0 && now.toolLv >= 0) { why = Unchanged(r, now, craftMissLater, craftStLater, placeSlotLater); return ExpVerdict.Standing; }
        bool hasSpecificBoss = !string.IsNullOrEmpty(r.item)
            || (!string.IsNullOrEmpty(r.key) && r.key.StartsWith("hunt:", StringComparison.Ordinal) && r.key.Length > 5);
        if (cls == "boss_unsupported" && hasSpecificBoss) { why = Unchanged(r, now, craftMissLater, craftStLater, placeSlotLater); return ExpVerdict.Standing; }
        double since = Math.Max(0, playNow - r.play1), wait = Wait(cls, streak);
        if (since >= wait) { string u = Unchanged(r, now, craftMissLater, craftStLater, placeSlotLater); why = $"{ExpReport.Dur(since)} 지남, {(StartsWithNewLand(u) ? u : "바뀐 것은 못 봄")}"; return ExpVerdict.Stale; }
        why = $"{Unchanged(r, now, craftMissLater, craftStLater, placeSlotLater)}, {ExpReport.Dur(wait - since)} 뒤 다시 볼 수 있음"; return ExpVerdict.Standing;
    }

    public static List<string> FightDiff(ExpCond then, ExpCond now) => FightDiff(then, now, upgradeOnly: false);

    public static List<string> FightUpgradeDiff(ExpCond then, ExpCond now) => FightDiff(then, now, upgradeOnly: true);

    private static List<string> FightDiff(ExpCond then, ExpCond now, bool upgradeOnly)
    {
        var r = new List<string>();
        if (then == null || now == null) return r;
        if (then.weaponLv >= 0 && now.weaponLv >= 0 && (upgradeOnly ? now.weaponLv > then.weaponLv : then.weaponLv != now.weaponLv))
            r.Add($"무기 레벨 {then.weaponLv}→{now.weaponLv}");
        if (then.armorLv >= 0 && now.armorLv >= 0 && (upgradeOnly ? now.armorLv > then.armorLv : then.armorLv != now.armorLv))
            r.Add($"방어구 레벨 {then.armorLv}→{now.armorLv}");
        if (then.hpMax > 0 && now.hpMax > 0)
        {
            int minDelta = Math.Max(10, then.hpMax / 10);
            int delta = now.hpMax - then.hpMax;
            if (upgradeOnly ? delta >= minDelta : Math.Abs(delta) >= minDelta)
                r.Add($"최대 체력 {then.hpMax}→{now.hpMax}");
        }
        return r;
    }
}

// All ended runs of one character in one world, in end order, no run twice.
public sealed class ExpBook
{
    public readonly List<ExpRun> Rows = new List<ExpRun>();
    public readonly Dictionary<string, List<ExpRun>> ByKey = new Dictionary<string, List<ExpRun>>();
    private readonly HashSet<string> _runs = new HashSet<string>();
    public bool Has(string run) => _runs.Contains(run);
    public bool Add(ExpRun r)
    {
        if (r == null || !_runs.Add(r.run)) return false;
        Rows.Add(r);
        if (!ByKey.TryGetValue(r.key, out var l)) ByKey[r.key] = l = new List<ExpRun>();
        l.Add(r);
        return true;
    }
    // end order (event ids only grow, across sessions too)
    public void Sort()
    {
        Rows.Sort((a, b) => a.ev1.CompareTo(b.ev1));
        foreach (var l in ByKey.Values) l.Sort((a, b) => a.ev1.CompareTo(b.ev1));
    }
}

// One finished goal run carried in report.experience.recent (index matches the report array before any bridge cap).
public sealed class ExpRecentFact
{
    public int Index;
    public string WireKind = "";
    public string Item = "";
    public int Count;
    public int AgoSeconds;
    public bool Done;
}

// One goal key's copied runs and latest-block live measurements for pure report rendering.
public sealed class ExpGoalFact
{
    public List<ExpRun> Runs = new List<ExpRun>();
    public int OreNow = -1;
    public int CraftMissingNow = -1;
    public int CraftStationNow = -1;
    public int PlaceSlotNow = -1;
}

// Structured snapshot of report.experience for pure rendering and side-fact serialization.
public sealed class ExpReportFacts
{
    public ExpCond Now = new ExpCond();
    public double PlayNow;
    public long UnixNow;
    public int GoalRuns;
    public ExpRun Open;
    public List<ExpRun> Recent = new List<ExpRun>();
    public int RecentMore;
    public List<ExpRecentFact> RecentFacts = new List<ExpRecentFact>();
    public List<ExpGoalFact> ByGoal = new List<ExpGoalFact>();
    public int ByGoalMore;
}

// The "experience" part of the upper LLM's report: the goal runs that matter now and whether their blocks still stand.
// All recorded runs and keys remain available to the planner; ordering expresses relevance without truncation.
public static class ExpReport
{
    public const double DangerPlaySec = 3 * 3600;

    // Result words of every report field (cancelled resolved by stored EndBy value); an unknown outcome: 결과 모름.
    public static string OutcomeKo(string o, EndBy by = EndBy.None) { string w = AIStepResult.OutcomeWord(o, by); return w == "" || w == o ? "결과 모름" : w; }
    public static string ClsKo(string c) => c == "bag_no_room" ? "가방·파우치 공간 부족" : c == "share_short" ? "내 몫 부족"
        : c == "chest_no_way" ? "상자에 가는 길 막힘" : c == "chest_unknown" ? "상자 조작 원인 미확인"
        : c == "tool_weak" ? "도구 부족" : c == "no_source" ? "모을 곳 못 찾음" : c == "cannot_craft" ? "만들 방법 없음" : c == "only_wait" ? "할 행동 없음" : c == "no_place" ? "기지·상자에 갈 곳/넣을 곳 없음" : c == "exhausted" ? "탐험할 곳 없음"
        : c == "no_target" ? "받는 사람 없음" : c == "no_spot" ? "놓을 칸 없음" : c == "no_item" ? "가방에 없음" : c == "stalled" ? "진척 없음"
        : c == "ground_mismatch" ? "땅이 씨앗과 안 맞음" : c == "held_tiles" ? "실패해 잠시 빼 둔 칸" : c == "wrong_where" ? "where 자리가 맞지 않음" : c == "root_covered" ? "큰 뿌리가 덮여 있음"
        : c == "boss_firepower" ? "보스전 화력 부족" : c == "boss_defeat" ? "보스전 패배" : c == "boss_missing" ? "보스 못 찾음" : c == "boss_unsupported" ? "미지원 보스" : "";
    // a run's time: by the real clock (AIClockWords, the memory block's form) when the report's real now and the run's end are known,
    // else the play time as before
    public static string When(ExpRun r, double playNow, long unixNow) => unixNow > 0 && r.t1 > 0 ? AIClockWords.Rel(r.t1, unixNow) : Ago(playNow, r.play1);
    public static string VerdictKo(ExpVerdict v) => v == ExpVerdict.Standing ? "풀리지 않음" : v == ExpVerdict.Changed ? "다시 해 볼 만함" : v == ExpVerdict.Stale ? "오래돼 모름" : "없음";

    public static string Ago(double playNow, double play)
    {
        double s = Math.Max(0, playNow - play);
        if (s < 90) return "방금";
        if (s < 5400) return $"{Math.Round(s / 60)}분 전";
        double h = s / 3600;
        return $"{h.ToString("0.#", CultureInfo.InvariantCulture)}시간 전";
    }
    public static string Dur(double s)
    {
        if (s < 90) return $"{Math.Round(s)}초";
        if (s < 5400) return $"{Math.Round(s / 60)}분";
        double h = s / 3600;
        return $"{h.ToString("0.#", CultureInfo.InvariantCulture)}시간";
    }

    private static string DistinctDownBy(List<string> xs)
    {
        if (xs == null || xs.Count == 0) return "";
        var seen = new List<string>();
        for (int i = 0; i < xs.Count; i++)
        {
            string v = xs[i];
            bool dup = false;
            for (int j = 0; j < seen.Count; j++) if (seen[j] == v) { dup = true; break; }
            if (!dup) seen.Add(v);
        }
        return string.Join("·", seen);
    }

    private static string RunningLine(ExpRun open, double playNow)
        => $"{open.key}{(open.count > 0 ? "×" + open.count : "")}({(open.source == "host" ? "호스트" : "LLM")}) {Dur(Math.Max(0, playNow - open.play0))}째{(open.downs > 0 ? $", 그동안 쓰러짐 {open.downs}({DistinctDownBy(open.downBy)})" : "")}";

    private static string Line(ExpRun r, double playNow, long unixNow = 0)
    {
        var sb = new StringBuilder();
        sb.Append($"{When(r, playNow, unixNow)} {r.key}{(r.count > 0 ? "×" + r.count : "")}({(r.source == "host" ? "호스트" : "LLM")}) → {OutcomeKo(r.outcome, r.by)}");
        string ck = ClsKo(r.cls); if (ck != "") sb.Append($"({ck})");
        if (r.doneM >= 0) sb.Append($" {r.doneN}/{r.doneM}");
        else if (r.got >= 0 && r.count > 0) sb.Append($" {r.got}/{r.count}");
        sb.Append($", {Dur(r.secs)}");
        if (r.area != "") sb.Append($", {r.area}에서");
        if (r.downs > 0) sb.Append($", 쓰러짐 {r.downs}({DistinctDownBy(r.downBy)})");
        return sb.ToString();
    }

    private static string CountsDownBy(List<ExpRun> all)
    {
        var keys = new List<string>();
        var counts = new List<int>();
        for (int i = 0; i < all.Count; i++)
        {
            var db = all[i].downBy;
            if (db == null) continue;
            for (int j = 0; j < db.Count; j++)
            {
                string x = db[j];
                if (string.IsNullOrEmpty(x)) continue;
                int at = -1;
                for (int k = 0; k < keys.Count; k++) if (keys[k] == x) { at = k; break; }
                if (at >= 0) counts[at]++;
                else { keys.Add(x); counts.Add(1); }
            }
        }
        // Stable descending sort by count to match LINQ GroupBy + OrderByDescending.
        for (int i = 1; i < keys.Count; i++)
        {
            string k = keys[i]; int c = counts[i]; int j = i - 1;
            while (j >= 0 && counts[j] < c) { keys[j + 1] = keys[j]; counts[j + 1] = counts[j]; j--; }
            keys[j + 1] = k; counts[j + 1] = c;
        }
        var parts = new string[keys.Count];
        for (int i = 0; i < keys.Count; i++) parts[i] = counts[i] > 1 ? $"{keys[i]} {counts[i]}" : keys[i];
        return string.Join(", ", parts);
    }

    private static int LastCompletedIndex(List<ExpRun> all)
    {
        for (int i = all.Count - 1; i >= 0; i--)
            if (all[i].outcome == "completed") return i;
        return -1;
    }

    // The key's blocks after its last completion, in end order. Place-bound and transient-state blocks are excluded from the goal verdict.
    public static List<ExpRun> BlocksSinceDone(List<ExpRun> all)
    {
        int lastDone = LastCompletedIndex(all);
        var l = new List<ExpRun>();
        for (int i = lastDone + 1; i < all.Count; i++)
            if (ExpResolve.IsBlock(all[i]) && !AIStepResult.PlaceBoundCls(all[i].cls) && !AIStepResult.TransientStateCls(all[i].cls))
                l.Add(all[i]);
        return l;
    }
    public static List<ExpRun> PlaceBound(List<ExpRun> all)
    {
        int lastDone = LastCompletedIndex(all);
        var l = new List<ExpRun>();
        for (int i = lastDone + 1; i < all.Count; i++) if (all[i].outcome == "blocked" && AIStepResult.PlaceBoundCls(all[i].cls)) l.Add(all[i]);
        return l;
    }
    public static List<ExpRun> TransientState(List<ExpRun> all)
    {
        int lastDone = LastCompletedIndex(all);
        var l = new List<ExpRun>();
        for (int i = lastDone + 1; i < all.Count; i++) if (all[i].outcome == "blocked" && AIStepResult.TransientStateCls(all[i].cls)) l.Add(all[i]);
        return l;
    }

    public static ExpVerdict BlockState(List<ExpRun> all, ExpCond now, double playNow, Func<string, int> oreNow, Func<string, (int, int)> craftNow, Func<string, int> placeSlotNow = null)
    {
        var bl = BlocksSinceDone(all);
        return bl.Count == 0 ? ExpVerdict.None : ExpResolve.Judge(bl, now, playNow, oreNow, craftNow, out _, out _, placeSlotNow);
    }

    public static string KeyPart(List<ExpRun> all, ExpCond now, double playNow, Func<string, int> oreNow, Func<string, (int, int)> craftNow, long unixNow = 0, Func<string, int> placeSlotNow = null)
    {
        var bl = BlocksSinceDone(all);
        int oreL = -1, craftMiss = -1, craftSt = -1, placeSlot = -1;
        if (bl.Count > 0)
        {
            var r = bl[bl.Count - 1];
            if (r.item != "" && oreNow != null) oreL = oreNow(r.item);
            if (r.item != "" && craftNow != null && ExpResolve.Cls(r) == "cannot_craft")
            {
                var cr = craftNow(r.item);
                craftMiss = cr.Item1;
                craftSt = cr.Item2;
            }
            if (r.item != "" && placeSlotNow != null && ExpResolve.Cls(r) == "no_spot")
                placeSlot = placeSlotNow(r.item);
        }
        return KeyPart(all, now, playNow, oreL, craftMiss, craftSt, unixNow, placeSlot);
    }

    public static string KeyPart(ExpGoalFact g, ExpCond now, double playNow, long unixNow = 0)
        => KeyPart(g.Runs, now, playNow, g.OreNow, g.CraftMissingNow, g.CraftStationNow, unixNow, g.PlaceSlotNow);

    private static string KeyPart(List<ExpRun> all, ExpCond now, double playNow, int oreLater, int craftMissLater, int craftStLater, long unixNow, int placeSlotLater = -1)
    {
        int done = 0, blocked = 0, lastDone = -1;
        for (int i = 0; i < all.Count; i++)
        {
            string o = all[i].outcome;
            if (o == "completed") { done++; lastDone = i; }
            else if (o == "blocked") blocked++;
        }
        int other = all.Count - done - blocked;
        int superseded = 0;
        for (int i = 0; i < lastDone; i++)
            if (all[i].outcome == "blocked") superseded++;
        var bl = BlocksSinceDone(all);
        var verdict = ExpVerdict.None;
        var parts = new List<string>();
        if (bl.Count > 0)
        {
            verdict = ExpResolve.Judge(bl, now, playNow, oreLater, craftMissLater, craftStLater, out string why, out int streak, placeSlotLater);
            string ck = ClsKo(ExpResolve.Cls(bl[bl.Count - 1]));
            if (string.IsNullOrEmpty(ck)) ck = "원인 미분류";
            string rep = streak > 1 ? $"; 바뀐 것 없이 연속 {streak}번" : "";
            if (verdict == ExpVerdict.Standing) parts.Add($"아직 풀리지 않은 막힘({ck}: {why}{rep})");
            else if (verdict == ExpVerdict.Changed) parts.Add($"막힘({ck}) 뒤 풀릴 만한 변화가 있음({why}) — 다시 해 볼 만함");
            else parts.Add($"막힘({ck})은 오래돼 지금은 모름({why}{rep})");
            if (bl.Count > 1) parts.Add($"마지막 완료 뒤 막힘 {bl.Count}번");
        }
        var pb = PlaceBound(all);
        if (pb.Count > 0) parts.Add($"자리에 묶인 막힘 {pb.Count}번({ClsKo(pb[pb.Count - 1].cls)}) — 그 자리만의 사실(판정 밖)");
        var ts = TransientState(all);
        if (ts.Count > 0) parts.Add($"당시 상태 막힘 {ts.Count}번({ClsKo(ts[ts.Count - 1].cls)}) — 현재 상태는 이번 보고 참조(판정 밖)");
        if (superseded > 0) parts.Add($"막힘 {superseded}번 뒤에 완료함");
        int downs = 0; ExpRun lastD = null;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].downs > 0) { downs += all[i].downs; lastD = all[i]; }
        }
        if (lastD != null)
        {
            var fd = ExpResolve.FightDiff(lastD.cDown ?? lastD.EndCond, now);
            parts.Add($"이 목표 중 쓰러짐 {downs}번({CountsDownBy(all)}{(lastD.area != "" ? ", " + lastD.area : "")}; 마지막 쓰러짐 때와 {(fd.Count == 0 ? "무기·방어구·체력 같음" : "달라짐: " + string.Join(", ", fd))})");
        }
        var dsecs = new List<double>();
        for (int i = 0; i < all.Count; i++)
            if (all[i].outcome == "completed") dsecs.Add(all[i].secs);
        if (dsecs.Count > 0)
        {
            dsecs.Sort();
            parts.Add($"완료 때 보통 {Dur(dsecs[dsecs.Count / 2])}");
        }
        var last = all[all.Count - 1];
        parts.Add($"마지막 {When(last, playNow, unixNow)} {OutcomeKo(last.outcome, last.by)}{(last.area != "" ? $"({last.area}에서)" : "")}");
        string note = ExpRun.Trim(string.Join("; ", parts), 320);
        return $"{{\"key\":{ExpJson.S(all[0].key)},\"runs\":{all.Count},\"done\":{done},\"blocked\":{blocked},\"other\":{other},\"block\":{ExpJson.S(VerdictKo(verdict))},\"note\":{ExpJson.S(note)}}}";
    }

    // 1. the goal just done or running, 2. goals that can be chosen now whose block still stands, 3. ... worth a retry,
    // 4. goals blocked or with downs in the last 3 play hours, 5. ... with a block too old to judge, 6. the rest, latest first
    public static List<string> PickKeys(ExpBook book, string lastKey, IList<string> candidates, double playNow, ExpCond now, Func<string, int> oreNow, Func<string, (int, int)> craftNow, Func<string, int> placeSlotNow = null)
        => PickKeys(book, lastKey, candidates, playNow, now, oreNow, craftNow, out _, placeSlotNow);
    // urgent: how many of the keys are of 1–4 (보고 줄이기 M1: the slim by_goal keeps those)
    public static List<string> PickKeys(ExpBook book, string lastKey, IList<string> candidates, double playNow, ExpCond now, Func<string, int> oreNow, Func<string, (int, int)> craftNow, out int urgent, Func<string, int> placeSlotNow = null)
    {
        var keys = new List<string>();
        void Add(string k) { if (!string.IsNullOrEmpty(k) && book.ByKey.ContainsKey(k) && !keys.Contains(k)) keys.Add(k); }
        Add(lastKey);
        var known = candidates == null ? new List<string>() : candidates.Where(k => book.ByKey.ContainsKey(k)).Distinct().OrderByDescending(k => book.ByKey[k][book.ByKey[k].Count - 1].play1).ToList();
        var state = known.ToDictionary(k => k, k => BlockState(book.ByKey[k], now, playNow, oreNow, craftNow, placeSlotNow));
        foreach (var k in known) if (state[k] == ExpVerdict.Standing) Add(k);
        foreach (var k in known) if (state[k] == ExpVerdict.Changed) Add(k);
        for (int i = book.Rows.Count - 1; i >= 0 && playNow - book.Rows[i].play1 <= DangerPlaySec; i--)
            if (book.Rows[i].outcome == "blocked" || book.Rows[i].downs > 0) Add(book.Rows[i].key);
        urgent = keys.Count;
        foreach (var k in known) if (state[k] == ExpVerdict.Stale) Add(k);
        foreach (var k in known) Add(k);
        foreach (var k in book.ByKey.Keys) Add(k);
        return keys;
    }

    // Wire goal kind matching report keys (e.g. "maintain:Pick" -> "maintain", falling back to run.kind).
    public static string WireKindOf(ExpRun r)
    {
        if (r == null) return "";
        if (!string.IsNullOrEmpty(r.key))
        {
            int colon = r.key.IndexOf(':');
            return colon > 0 ? r.key.Substring(0, colon) : r.key;
        }
        return r.kind ?? "";
    }

    // Non-negative elapsed seconds since a run ended (-1 when neither clock can compute it).
    public static int AgoSecondsOf(ExpRun r, double playNow, long unixNow)
    {
        if (r == null) return -1;
        if (unixNow > 0 && r.t1 > 0)
            return (int)Math.Min(int.MaxValue, Math.Max(0L, unixNow - r.t1));
        if (playNow >= r.play1)
            return (int)Math.Min(int.MaxValue, Math.Max(0L, (long)Math.Round(playNow - r.play1)));
        return -1;
    }

    // slim (보고 줄이기 M1, AITestSwitches.ReportSlim; Core/AIReportSlim): recent and by_goal keep the recent part only, each
    // with a count line; null: the part as before
    // unixNow: the real now of the report (the run times by the real clock); 0: the play time as before
    public static string Build(ExpBook book, ExpCond now, double playNow, string lastKey, IList<string> candidates, Func<string, int> oreNow = null, ExpRun open = null, Func<string, (int, int)> craftNow = null, ExpSlim slim = null, long unixNow = 0, Func<string, int> placeSlotNow = null)
        => RenderJson(BuildFacts(book, now, playNow, lastKey, candidates, oreNow, open, craftNow, slim, unixNow, placeSlotNow));

    // Closed Book rows are immutable after Book.Add; copy only the list wrapper here (Open and Now are copied separately).
    private static ExpGoalFact CaptureGoalFact(List<ExpRun> src, Func<string, int> oreNow, Func<string, (int, int)> craftNow, Func<string, int> placeSlotNow = null)
    {
        var runs = new List<ExpRun>(src);
        var bl = BlocksSinceDone(runs);
        int oreL = -1, craftMiss = -1, craftSt = -1, placeSlot = -1;
        if (bl.Count > 0)
        {
            var r = bl[bl.Count - 1];
            if (r.item != "" && oreNow != null) oreL = oreNow(r.item);
            if (r.item != "" && craftNow != null && ExpResolve.Cls(r) == "cannot_craft")
            {
                var cr = craftNow(r.item);
                craftMiss = cr.Item1;
                craftSt = cr.Item2;
            }
            if (r.item != "" && placeSlotNow != null && ExpResolve.Cls(r) == "no_spot")
                placeSlot = placeSlotNow(r.item);
        }
        return new ExpGoalFact { Runs = runs, OreNow = oreL, CraftMissingNow = craftMiss, CraftStationNow = craftSt, PlaceSlotNow = placeSlot };
    }

    public static ExpReportFacts BuildFacts(ExpBook book, ExpCond now, double playNow, string lastKey, IList<string> candidates, Func<string, int> oreNow = null, ExpRun open = null, Func<string, (int, int)> craftNow = null, ExpSlim slim = null, long unixNow = 0, Func<string, int> placeSlotNow = null)
    {
        var condNow = ExpCond.CopyOf(now) ?? new ExpCond();
        var f = new ExpReportFacts
        {
            Now = condNow,
            PlayNow = playNow,
            UnixNow = unixNow,
            GoalRuns = book.Rows.Count,
            Open = ExpRun.CopyOf(open),
        };

        void AddRecent(ExpRun r)
        {
            var copy = r;
            int idx = f.Recent.Count;
            f.Recent.Add(copy);
            f.RecentFacts.Add(new ExpRecentFact
            {
                Index = idx,
                WireKind = WireKindOf(copy),
                Item = copy.item ?? "",
                Count = Math.Max(0, copy.count),
                AgoSeconds = AgoSecondsOf(copy, playNow, unixNow),
                Done = copy.outcome == "completed",
            });
        }

        if (slim == null)
        {
            for (int i = book.Rows.Count - 1; i >= 0; i--) AddRecent(book.Rows[i]);
            var keys = PickKeys(book, lastKey, candidates, playNow, condNow, oreNow, craftNow, placeSlotNow);
            foreach (var k in keys) f.ByGoal.Add(CaptureGoalFact(book.ByKey[k], oreNow, craftNow, placeSlotNow));
            return f;
        }

        int keyN = 0, cut = 0;
        for (int i = book.Rows.Count - 1, j = 0; i >= 0; i--, j++)
        {
            var r = book.Rows[i];
            bool keep = j < ExpSlim.RecentLast || playNow - r.play1 <= ExpSlim.RecentPlaySec;
            if (!string.IsNullOrEmpty(r.key) && (r.key == lastKey || open != null && r.key == open.key) && keyN++ < ExpSlim.RecentKeyLast) keep = true;
            if (keep) AddRecent(r); else cut++;
        }
        f.RecentMore = cut;
        var all = PickKeys(book, lastKey, candidates, playNow, condNow, oreNow, craftNow, out int urgent, placeSlotNow);
        var slimKeys = new List<string>();
        for (int i = 0; i < urgent && slimKeys.Count < ExpSlim.ByGoalCap; i++) slimKeys.Add(all[i]);
        if (slim.PinKeys != null) foreach (var k in slim.PinKeys) if (book.ByKey.ContainsKey(k) && !slimKeys.Contains(k)) slimKeys.Add(k);
        foreach (var k in slimKeys) f.ByGoal.Add(CaptureGoalFact(book.ByKey[k], oreNow, craftNow, placeSlotNow));
        if (all.Count > slimKeys.Count) f.ByGoalMore = all.Count - slimKeys.Count;
        return f;
    }

    public static string RunningLineOf(ExpReportFacts f)
        => f?.Open == null ? "" : RunningLine(f.Open, f.PlayNow);

    private static bool ContainsLong(IReadOnlyList<long> list, long value)
    {
        if (list == null || value <= 0) return false;
        for (int i = 0; i < list.Count; i++)
            if (list[i] == value) return true;
        return false;
    }

    // Renders recent.experience for 4-zone reports without now/running, filtering recent runs to the previous interval
    // and emitting matching 0-based ExpRecentFact entries for world_facts v5.
    public static string RenderFourZoneJson(
        ExpReportFacts f,
        long lastAnsweredTimelineSeq,
        IReadOnlyList<long> excludedEndSeqs,
        out List<ExpRecentFact> filteredRecentFacts)
    {
        filteredRecentFacts = new List<ExpRecentFact>();
        if (f == null) return null;
        var now = f.Now ?? new ExpCond();
        double playHours = Math.Round(f.PlayNow / 360.0) / 10.0;
        var recent = new List<string>();
        if (f.Recent != null)
        {
            for (int i = 0; i < f.Recent.Count; i++)
            {
                var r = f.Recent[i];
                if (r == null) continue;
                if (r.TimelineSeq > lastAnsweredTimelineSeq) continue;
                if (r.EndSeq > 0 && ContainsLong(excludedEndSeqs, r.EndSeq)) continue;
                int idx = recent.Count;
                recent.Add(ExpJson.S(Line(r, f.PlayNow, f.UnixNow)));
                filteredRecentFacts.Add(new ExpRecentFact
                {
                    Index = idx,
                    WireKind = WireKindOf(r),
                    Item = r.item ?? "",
                    Count = Math.Max(0, r.count),
                    AgoSeconds = AgoSecondsOf(r, f.PlayNow, f.UnixNow),
                    Done = r.outcome == "completed",
                });
            }
        }
        if (f.RecentMore > 0) recent.Add(ExpJson.S(ExpSlim.More(f.RecentMore, "끝난 목표")));
        var byGoal = new List<string>();
        if (f.ByGoal != null)
        {
            for (int i = 0; i < f.ByGoal.Count; i++)
                if (f.ByGoal[i] != null && f.ByGoal[i].Runs != null && f.ByGoal[i].Runs.Count > 0)
                    byGoal.Add(KeyPart(f.ByGoal[i], now, f.PlayNow, f.UnixNow));
        }
        if (f.ByGoalMore > 0) byGoal.Add(ExpJson.S(ExpSlim.More(f.ByGoalMore, "목표 키")));
        bool hasPlay = f.PlayNow > 0 || f.GoalRuns > 0;
        if (!hasPlay && recent.Count == 0 && byGoal.Count == 0) return null;
        var parts = new List<string>(3);
        if (hasPlay) parts.Add($"\"play_hours\":{ExpJson.N(playHours)}");
        if (recent.Count > 0) parts.Add($"\"recent\":[{string.Join(",", recent)}]");
        if (byGoal.Count > 0) parts.Add($"\"by_goal\":[{string.Join(",", byGoal)}]");
        return "{" + string.Join(",", parts) + "}";
    }

    public static string RenderJson(ExpReportFacts f)
    {
        if (f == null) return "null";
        var now = f.Now ?? new ExpCond();
        double playHours = Math.Round(f.PlayNow / 360.0) / 10.0;
        string running = f.Open == null ? "null" : ExpJson.S(RunningLine(f.Open, f.PlayNow));
        var recent = new List<string>();
        if (f.Recent != null)
            for (int i = 0; i < f.Recent.Count; i++)
                if (f.Recent[i] != null) recent.Add(ExpJson.S(Line(f.Recent[i], f.PlayNow, f.UnixNow)));
        if (f.RecentMore > 0) recent.Add(ExpJson.S(ExpSlim.More(f.RecentMore, "끝난 목표")));
        var byGoal = new List<string>();
        if (f.ByGoal != null)
            for (int i = 0; i < f.ByGoal.Count; i++)
                if (f.ByGoal[i] != null && f.ByGoal[i].Runs != null && f.ByGoal[i].Runs.Count > 0)
                    byGoal.Add(KeyPart(f.ByGoal[i], now, f.PlayNow, f.UnixNow));
        if (f.ByGoalMore > 0) byGoal.Add(ExpJson.S(ExpSlim.More(f.ByGoalMore, "목표 키")));
        return $"{{\"now\":{ExpJson.S(ExpCond.ShortOf(now))},\"play_hours\":{ExpJson.N(playHours)},\"goal_runs\":{f.GoalRuns},\"running\":{running},\"recent\":[{string.Join(",", recent)}],\"by_goal\":[{string.Join(",", byGoal)}]}}";
    }
}

// 보고 줄이기 M1 (Core/AIReportSlim): what the slim experience part needs beyond the old one (null = not slim), its caps
// (design 4-1) and the count line every slim list ends with when something was left out (one wording for all of them)
public sealed class ExpSlim
{
    public const int RecentLast = 12, RecentKeyLast = 3, ByGoalCap = 24;
    public const double RecentPlaySec = 20 * 60;
    public IList<string> PinKeys;   // the plan's steps' and the extra goals' keys (AIReportSlim.PinKeys)
    public static string More(int n, string what) => $"({what} {n}개 더 있음 — 기억 검색으로)";
}

// What ExpRecorder.ReadFiles read of one character's folder, ready for the recorder. Filled by one thread, then handed over.
public sealed class ExpLoadRead
{
    public long Next = 1; public double Play;
    public ExpRun Open;                         // a run left open by a session that ended without its end
    public readonly HashSet<string> Items = new HashSet<string>(), Bosses = new HashSet<string>(), Areas = new HashSet<string>();
    public ExpBook Book = new ExpBook();        // in end order, its keys too
    public FacilityNoPathBook FacilityNoPaths = new FacilityNoPathBook();
    public bool Rebuild;                        // goals.jsonl must be written again
    public bool EventsCut;                      // events.jsonl ended in a cut line
    public readonly List<string> Notes = new List<string>();
}

// Writes the files and keeps the goal-run bookkeeping for one character in one world.
public sealed class ExpRecorder
{
    public readonly string Dir, World, Char;
    public string Sess { get; private set; } = "";
    public bool Loaded { get; private set; }    // false: Load did not finish; nothing may be written
    public double Play;                         // play seconds (only while this character is in this world)
    public ExpBook Book { get; private set; } = new ExpBook();   // replaced once, by the load
    public ExpRun Open;                         // the run going on now
    public object OpenToken;                    // the AIGoal object of that run (not saved)
    public readonly HashSet<string> Items = new HashSet<string>(), Bosses = new HashSet<string>(), Areas = new HashSet<string>();
    public Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public Func<string> ClockText = ExpClock.Now;   // M2: the local ISO time of the new records ("clock"; the tests give a fixed one)
    public Action<string> Log = _ => { };
    public long RotateBytes = 8L << 20;
    public long NextId => _next;
    public int Rotations;
    public string LoadNote = "";                // what Load had to repair
    // 기록쓰기분리 (2026-11-13): who writes the files (the mod gives AIRecordWriter.Shared) and where the main thread's part of
    // each write is timed (the mod: AIFrameProf.Add; sections exp.event / exp.goals / exp.state / rec.wait)
    public AIRecordWriter Writer = AIRecordWriter.Inline;
    public Action<string, double> Prof;
    // 기억 통합 SQLite 단계 B (2026-11-15; on by default since 2026-11-25, off: AIPlayers/memsql.off; AIMemSql): the same values also go to the world's
    // memory database. Attached after Load (Load's repairs of the old files never reach it: design 11.3). Null (the
    // default, the switch off): nothing below changes — the files get the same bytes.
    public IExpSink MemSink;
    // review 2026-11-15: the unknown end Load gave a run it found open, kept (values only) so that ReplayLoadClose can
    // give it to the database after the attach — it is this session's real end of that run, not a repair of old files.
    // Kept whether or not a sink comes (nothing else reads it; the files are written as before)
    public sealed class LoadClose { public long Id, T; public double Play; public string Sess, Run, D; public List<string> Ents; public ExpRun R; }
    public LoadClose LoadClosed { get; private set; }
    private bool _captureClose;
    // 기억 SQLite B1 (2026-11-23; design v1 4.1, D3): the session_start line Load wrote, kept (values only) for
    // ReplayLoadStart — the same id, sess, t and play as the line; d only {"play":…} (goal_runs and repaired are facts of
    // the old files). Kept whether or not a sink comes (nothing else reads it; the files are written as before)
    public sealed class LoadStart { public long Id, T; public double Play; public string Sess, D; }
    public LoadStart LoadStarted { get; private set; }
    public FacilityNoPathBook RestoredFacilityNoPaths { get; private set; } = new FacilityNoPathBook();
    private bool _captureStart;
    private long _next = 1;
    private int _appends;

    public ExpRecorder(string dir, string world, string character) { Dir = dir; World = world; Char = character; }
    private string P(string n) => Path.Combine(Dir, n);
    public string EventsPath => P("events.jsonl");
    public string GoalsPath => P("goals.jsonl");
    public string StatePath => P("exp_state.json");
    public string StateBak => P("exp_state.json.bak");

    private IEnumerable<string> EventFiles() =>
        Directory.Exists(Dir) ? Directory.GetFiles(Dir, "events*.jsonl").OrderBy(f => Path.GetFileName(f) == "events.jsonl" ? "~" : Path.GetFileName(f), StringComparer.Ordinal) : Enumerable.Empty<string>();

    private static string Tail(string path, int bytes)
    {
        if (!File.Exists(path)) return "";
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            long start = Math.Max(0, fs.Length - bytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[fs.Length - start];
            int n = 0; while (n < buf.Length) { int k = fs.Read(buf, n, buf.Length - n); if (k <= 0) break; n += k; }
            string s = Encoding.UTF8.GetString(buf, 0, n);
            if (start > 0) { int nl = s.IndexOf('\n'); s = nl >= 0 ? s.Substring(nl + 1) : ""; }
            return s;
        }
    }

    private static Dictionary<string, object> ReadState(string path)
    {
        if (!File.Exists(path)) return null;
        return ExpJson.Parse(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;   // IO errors go up
    }

    private static IEnumerable<Dictionary<string, object>> Lines(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (line.Length < 2) continue;
            if (ExpJson.Parse(line) is Dictionary<string, object> e) yield return e;
        }
    }

    // At join (or a world change). Reads everything first; any read error leaves the recorder not Loaded (the caller
    // turns the memory off for this join) so nothing half-read is ever written on top. Repairs:
    // - exp_state.json unreadable -> exp_state.json.bak; play seconds and the next id are never below what the newest
    //   events show; lost seen-lists and a lost open run are rebuilt from the events
    // - goals.jsonl missing or with bad lines -> rebuilt from every goal_end; goal_end events in the newest events that
    //   goals.jsonl lacks are added
    // - a run left open by a session that ended without its end -> closed once as "unknown"
    public void Load(ExpCond staleCond = null)
    {
        Directory.CreateDirectory(Dir);
        // 기록쓰기분리 condition 3: what was posted for this folder (a world left and joined again) is on disk before it is read
        long tw = Stopwatch.GetTimestamp();
        bool drained = Writer.WaitUnder(Dir, 10000);
        Prof?.Invoke("rec.wait", Ms(tw));
        // 구현 2 (review 6): a folder whose writes are still queued is not read (ids would be given twice); the caller turns
        // the memory off for this join
        if (!drained) throw new IOException("this folder's queued record writes did not finish in time; not read");
        Commit(ReadFiles(), staleCond);
    }

    // Load with the files read before (ReadFiles on a pool thread, after the queued writes of ReadPaths; none posted since).
    public void Load(ExpLoadRead read, ExpCond staleCond)
    {
        Directory.CreateDirectory(Dir);
        Commit(read, staleCond);
    }

    // The files ReadFiles reads that the writer is given by name (a rotated events file and the .bak are made inside their writes).
    public string[] ReadPaths => new[] { EventsPath, GoalsPath, StatePath };

    // Any thread: reads this folder's files and nothing else (no write, no log, none of the recorder's fields but Dir).
    public ExpLoadRead ReadFiles()
    {
        var read = new ExpLoadRead();
        var notes = read.Notes;
        ExpRun open = null;
        long next = 1; double play = 0;
        var items = read.Items; var bosses = read.Bosses; var areas = read.Areas;
        var st = ReadState(StatePath);
        if (st == null && File.Exists(StatePath)) { notes.Add("exp_state.json unreadable"); st = ReadState(StateBak); if (st != null) notes.Add("used exp_state.json.bak"); }
        else if (st == null && File.Exists(StateBak)) { st = ReadState(StateBak); if (st != null) notes.Add("exp_state.json missing, used .bak"); }
        bool stateOk = st != null;
        if (stateOk)
        {
            next = ExpJson.GetL(st, "next", 1); play = ExpJson.GetD(st, "play");
            open = ExpRun.From(ExpJson.GetO(st, "open"));
            foreach (var x in ExpJson.GetSA(st, "items")) items.Add(x);
            foreach (var x in ExpJson.GetSA(st, "bosses")) bosses.Add(x);
            foreach (var x in ExpJson.GetSA(st, "areas")) areas.Add(x);
        }
        var files = EventFiles().ToList();
        var tailEv = new List<Dictionary<string, object>>();
        foreach (var f in files.Skip(Math.Max(0, files.Count - 2))) tailEv.AddRange(Lines(Tail(f, 256 * 1024)));
        foreach (var e in tailEv) { next = Math.Max(next, ExpJson.GetL(e, "id") + 1); play = Math.Max(play, ExpJson.GetD(e, "play")); }
        var book = new ExpBook();
        int bad = 0;
        if (File.Exists(GoalsPath))
            foreach (var line in File.ReadLines(GoalsPath, Encoding.UTF8))
            {
                if (line.Length < 2) continue;
                var r = ExpRun.From(ExpJson.Parse(line) as Dictionary<string, object>);
                if (r == null) bad++; else book.Add(r);
            }
        bool rebuild = files.Count > 0 && (!File.Exists(GoalsPath) || bad > 0);
        if (rebuild) { int n = AddEnds(book, files.SelectMany(f => Lines(File.ReadAllText(f, Encoding.UTF8)))); notes.Add($"goals.jsonl {(bad > 0 ? bad + " bad line(s)" : "missing")}: rebuilt, {n} run(s) from {files.Count} event file(s)"); }
        int fromTail = AddEnds(book, tailEv);
        if (fromTail > 0) { rebuild = true; notes.Add($"{fromTail} ended run(s) found only in the events"); }
        if (!stateOk && files.Count > 0)
        {
            // seen-lists and the open run from the events
            Dictionary<string, object> lastStart = null;
            foreach (var e in files.SelectMany(f => Lines(File.ReadAllText(f, Encoding.UTF8))))
            {
                var d = ExpJson.GetO(e, "d"); string k = ExpJson.GetS(e, "kind");
                if (k == "item_first") items.Add(ExpJson.GetS(d, "item"));
                else if (k == "boss_seen") bosses.Add(ExpJson.GetS(d, "boss"));
                else if (k == "area_enter") areas.Add(ExpJson.GetS(d, "area"));
                else if (k == "goal_start") lastStart = e;
            }
            if (lastStart != null && !book.Has(ExpJson.GetS(lastStart, "run"))) open = FromStart(lastStart);
            notes.Add("state rebuilt from the events");
        }
        book.Sort();
        foreach (var r in book.Rows) read.Book.Add(r);   // the keys in end order too (a repaired run was added last)
        read.FacilityNoPaths = RestoreFacilityNoPaths(tailEv, read.Book);
        read.EventsCut = EndsCut(EventsPath);
        read.Next = next; read.Play = play; read.Open = open; read.Rebuild = rebuild;
        return read;
    }

    // Everything was read: the recorder takes it and writes the repairs (main thread).
    private void Commit(ExpLoadRead read, ExpCond staleCond)
    {
        var notes = read.Notes; var open = read.Open;
        _next = read.Next; Play = read.Play;
        Items.UnionWith(read.Items); Bosses.UnionWith(read.Bosses); Areas.UnionWith(read.Areas);
        Book = read.Book;
        RestoredFacilityNoPaths = read.FacilityNoPaths;
        Sess = Guid.NewGuid().ToString("N").Substring(0, 8);
        Loaded = true;
        // 구현 2 (review 8): a line cut by a crash would swallow the next session's first line: the next one starts on its own
        if (read.EventsCut) { Writer.Append(EventsPath, "\n", AIRecordWriter.Utf8); notes.Add("events.jsonl ended in a cut line"); }
        if (read.Rebuild) WriteGoals();
        if (open != null && !Book.Has(open.run))
        {
            Open = open; OpenToken = null;
            _captureClose = true;
            try { End("unknown", "", "세션이 끝나 목표의 끝을 보지 못함", -1, staleCond ?? open.c0); }
            finally { _captureClose = false; }
        }
        LoadNote = string.Join("; ", notes);
        if (LoadNote != "") Log("EXP: load repaired: " + LoadNote);
        _captureStart = true;
        try { Event("session_start", null, null, "game", $"{{\"goal_runs\":{Book.Rows.Count},\"play\":{ExpJson.N(Play)},\"repaired\":{ExpJson.S(LoadNote)}}}"); }
        finally { _captureStart = false; }
        SaveState();
    }

    // After the attach (AIExperience.Rec): the unknown end of the run Load found open, to the database — applied there only
    // when the database has that run open (its start recorded by an earlier play with the switch on: AIMemFeed.LoadClose);
    // a run the database never saw stays out (design 11.3). Nothing else of Load's repairs is given; its session_start
    // follows (ReplayLoadStart, B1).
    public void ReplayLoadClose()
    {
        var c = LoadClosed; LoadClosed = null;
        var sink = MemSink;
        if (c == null || c.R == null || sink == null) return;
        var r = c.R;
        try { sink.LoadClose(c.Id, c.Sess, c.T, c.Play, c.Run, c.Ents, c.D, r.key, r.kind, r.item, r.to, r.source, r.sourceRaw, r.count, r.outcome, r.cls, r.cause, r.got, r.took, r.moved, r.ToJson()); }
        catch (Exception e) { Log($"MEMSQL: the load's end of run {c.Run} not posted ({e.GetType().Name}: {e.Message})"); }
    }

    // 기억 SQLite B1 (2026-11-23; design v1 4.1, D3): after ReplayLoadClose, the session_start line Load wrote before the
    // attach, to the database (AIExperience.Rec). Nothing without a sink; given once.
    public void ReplayLoadStart()
    {
        var c = LoadStarted; LoadStarted = null;
        var sink = MemSink;
        if (c == null || sink == null) return;
        try { sink.LoadStart(c.Id, c.Sess, c.T, c.Play, c.D); }
        catch (Exception e) { Log($"MEMSQL: the load's session_start {c.Id} not posted ({e.GetType().Name}: {e.Message})"); }
    }

    private static ExpRun FromStart(Dictionary<string, object> e)
    {
        var d = ExpJson.GetO(e, "d");
        string key = ExpJson.GetS(d, "key"), item = "";
        foreach (var x in ExpJson.GetSA(e, "ents")) if (x.StartsWith("item:")) item = x.Substring(5);
        string raw = ExpJson.GetS(d, "source");
        return new ExpRun
        {
            run = ExpJson.GetS(e, "run"), sess = ExpJson.GetS(e, "sess"), key = key, kind = key.Split(':')[0], item = item,
            count = ExpJson.GetI(d, "count"), start = ExpJson.GetI(d, "start", -1), source = raw.StartsWith("llm") ? "llm" : "host", sourceRaw = raw,
            c0 = ExpCond.From(ExpJson.GetO(d, "c")), t0 = ExpJson.GetL(e, "t"), play0 = ExpJson.GetD(e, "play"), ev0 = ExpJson.GetL(e, "id"),
        };
    }

    private static int AddEnds(ExpBook book, IEnumerable<Dictionary<string, object>> events)
    {
        int n = 0;
        foreach (var e in events)
            if (ExpJson.GetS(e, "kind") == "goal_end" && book.Add(ExpRun.From(ExpJson.GetO(e, "d")))) n++;
        return n;
    }

    private static FacilityNoPathBook RestoreFacilityNoPaths(IReadOnlyList<Dictionary<string, object>> events, ExpBook book)
    {
        var restored = new FacilityNoPathBook();
        if (events == null || events.Count == 0 || book == null || book.Rows.Count == 0) return restored;
        var runInfo = new Dictionary<string, (int order, long ev1)>(StringComparer.Ordinal);
        var reachedOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var reachedEv1 = new Dictionary<string, long>(StringComparer.Ordinal);
        for (int i = 0; i < book.Rows.Count; i++)
        {
            var r = book.Rows[i];
            if (r == null || string.IsNullOrEmpty(r.run)) continue;
            runInfo[r.run] = (i, r.ev1);
            if (r.acts == null) continue;
            for (int j = 0; j < r.acts.Count; j++)
            {
                var a = r.acts[j];
                if (a == null || !AIFacilityNoPath.IsFacilityAct(a.act) || string.IsNullOrEmpty(a.where) || a.ok <= 0) continue;
                string okWhere = AIFacilityNoPath.TryParseWhere(a.act, a.where, out string nw, out _, out _) ? nw : a.where;
                if (!reachedOrder.TryGetValue(okWhere, out int prevOrd) || i > prevOrd) reachedOrder[okWhere] = i;
                if (r.ev1 > 0 && (!reachedEv1.TryGetValue(okWhere, out long prevEv) || r.ev1 > prevEv)) reachedEv1[okWhere] = r.ev1;
            }
        }
        for (int ei = 0; ei < events.Count; ei++)
        {
            var e = events[ei];
            if (e == null || ExpJson.GetS(e, "kind") != "act") continue;
            long id = ExpJson.GetL(e, "id");
            string run = ExpJson.GetS(e, "run");
            if (id <= 0 || string.IsNullOrEmpty(run) || !runInfo.TryGetValue(run, out var endInfo)) continue;
            if (endInfo.ev1 > 0 && endInfo.ev1 <= id) continue;
            var d = ExpJson.GetO(e, "d");
            if (d == null || ExpJson.GetS(d, "res") != "fail" || ExpJson.GetS(d, "why_code") != "approach_no_path") continue;
            if (string.IsNullOrWhiteSpace(ExpJson.GetS(d, "why"))) continue;
            string act = ExpJson.GetS(d, "act");
            string item = ExpJson.GetS(d, "item");
            string second = ExpJson.GetS(d, "second");
            string where = ExpJson.GetS(ExpJson.GetO(d, "target"), "where");
            string workKey = AIFacilityNoPath.WorkKey(act, item, second, where);
            if (workKey == "" || !AIFacilityNoPath.TryParseWhere(act, where, out string normWhere, out int tx, out int ty)) continue;
            var state = ExpJson.GetO(d, "state");
            if (state == null || !state.TryGetValue("way_id", out var widObj) || !ExpJson.TryInt32(widObj, out int wid) || wid <= 0) continue;
            if (!state.TryGetValue("way_at", out var watObj) || !(watObj is List<object> wat) || wat.Count != 2) continue;
            if (!ExpJson.TryInt32(wat[0], out int wx) || !ExpJson.TryInt32(wat[1], out int wy) || wx != tx || wy != ty) continue;
            if (reachedOrder.TryGetValue(normWhere, out int rOrd) && rOrd > endInfo.order) continue;
            if (endInfo.ev1 > 0 && reachedEv1.TryGetValue(normWhere, out long rEv) && rEv > endInfo.ev1) continue;
            restored.Note(workKey, normWhere, (wid, wx, wy), id);
        }
        return restored;
    }

    private static bool EndsCut(string path)
    {
        if (!File.Exists(path)) return false;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Length == 0) return false;
            fs.Seek(-1, SeekOrigin.End);
            return fs.ReadByte() != '\n';
        }
    }

    // 구현 2 (review 1-2): a write that failed for good. exp_state.json: StateFailed (AIExperience.Tick saves it again soon);
    // a goal_end line: said once (that goal's end is then missing from what the bridge reads)
    public bool StateFailed;
    private bool _goalEndLostSaid;
    private void StateLost(string path) { StateFailed = true; }
    private void GoalEndLost(string run)
    {
        if (_goalEndLostSaid) return;
        _goalEndLostSaid = true;
        Log($"EXP: the goal_end line of run {run} could not be written to events.jsonl (said once; RECWRITE has the error)");
    }

    private static double Ms(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

    // the whole goals.jsonl (a rebuild at load), swapped in by the writer (tmp, then the one-step replace)
    private void WriteGoals()
    {
        long t0 = Stopwatch.GetTimestamp();
        var sb = new StringBuilder();
        foreach (var r in Book.Rows) sb.Append(r.ToJson()).Append('\n');
        Writer.Replace(GoalsPath, sb.ToString(), AIRecordWriter.Utf8);
        Prof?.Invoke("exp.goals", Ms(t0));
    }

    /// <summary>What another record names an event of this session by: "<session>.<event id>".</summary>
    public string KeyOf(long id) => $"{Sess}.{id}";

    public long Event(string kind, string run, IEnumerable<string> ents, string src, string dJson)
    {
        if (!Loaded) throw new InvalidOperationException("experience memory not loaded");
        long t0 = Stopwatch.GetTimestamp();
        long id = _next++;
        var sink = MemSink;
        long t = Clock(); double play = Math.Round(Play, 1);
        IList<string> entList = null;
        if (sink != null) { entList = ents as IList<string> ?? (ents == null ? null : ents.ToList()); ents = entList; }   // read once: the line and the database get the same list
        string line = $"{{\"id\":{id},\"sess\":{ExpJson.S(Sess)},\"t\":{t},\"play\":{ExpJson.N(play)},\"world\":{ExpJson.S(World)},\"char\":{ExpJson.S(Char)},\"kind\":{ExpJson.S(kind)},\"run\":{(run == null ? "null" : ExpJson.S(run))},\"ents\":{ExpJson.Arr(ents)},\"src\":{ExpJson.S(src ?? "game")},\"d\":{(string.IsNullOrEmpty(dJson) ? "{}" : dJson)}}}";
        // every 200th append the writer checks the size after the append and rotates there (its thread, in order); the
        // rotation's line and count come back through the writer (Pump on the main thread; at once when Inline)
        bool check = ++_appends % 200 == 0;
        Writer.Append(EventsPath, line + "\n", AIRecordWriter.Utf8, check ? RotateBytes : 0, check ? P($"events-{DateTime.UtcNow:yyyyMMddHHmmss}-{id}.jsonl") : null,
            check ? (Action<string>)(m => { Rotations++; Log(m); }) : null, kind == "goal_end" ? (Action<string>)(_ => GoalEndLost(run)) : null);
        if (sink != null) { try { sink.ExpEvent(id, Sess, t, play, kind, run, entList, src ?? "game", string.IsNullOrEmpty(dJson) ? "{}" : dJson); } catch (Exception e) { Log($"MEMSQL: event {id} not posted ({e.GetType().Name}: {e.Message})"); } }
        if (_captureClose && kind == "goal_end" && ents is IList<string> el) LoadClosed = new LoadClose { Id = id, T = t, Play = play, Sess = Sess, Run = run, D = string.IsNullOrEmpty(dJson) ? "{}" : dJson, Ents = new List<string>(el) };
        if (_captureStart && kind == "session_start") LoadStarted = new LoadStart { Id = id, T = t, Play = play, Sess = Sess, D = $"{{\"play\":{ExpJson.N(Play)}}}" };
        Prof?.Invoke("exp.event", Ms(t0));
        return id;
    }

    // M2 L7: an exit the travel skill found blocked (blocked: ExitOutcomes.Blocked of its kind) goes onto the open run with its times; it is
    // written with the run's goal_end (and with exp_state.json's open run at its next save). False: not kept (no run open,
    // not a blocked outcome, not loaded).
    public bool NoteBlocked(int x, int y, int dir, string outcome, bool blocked, int steps)
    {
        var r = Open;
        if (!Loaded || r == null || !blocked) return false;
        if (r.blocked.Count >= ExpBlocked.Max) { r.blockedMore++; return true; }
        string d = ExpBlocked.Dir(dir);
        r.blocked.Add(new ExpBlocked { key = ExpBlocked.Key(x, y, d), x = x, y = y, dir = d, why = outcome, steps = Math.Max(0, steps), t = Clock(), play = Math.Round(Play, 1), clock = ClockText() ?? "" });
        return true;
    }

    // The interaction record (AIActLog): an "act" event, written to run — the run open when the act happened (null: none). A failure
    // is counted on that run's acts when it is still the open one; past AIActFact.MaxActs failures of the open run it is counted
    // (acts_fail_more) and not written. A failure of a run no longer open (or of none) has the same cap, counted nowhere. -1: not written.
    public long Act(string run, IEnumerable<string> ents, AIActFact f)
    {
        if (!Loaded || f == null) return -1;
        var open = Open != null && run != null && Open.run == run ? Open : null;
        if (f.Res == "fail" && open != null)
        {
            if (ExpActSum.Fails(open.acts) >= AIActFact.MaxActs) { open.actsFailMore++; return -1; }
            ExpActSum.AddFail(open.acts, f.Act, f.Item, f.Where);
        }
        else if (f.Res == "fail")
        {
            string k = run ?? "";
            int n = _lateActs.TryGetValue(k, out int c) ? c : 0;
            if (n >= AIActFact.MaxActs) return -1;
            if (_lateActs.Count >= 64 && n == 0) _lateActs.Clear();
            _lateActs[k] = n + 1;
        }
        return Event("act", run, ents, "game", f.ToJson());
    }

    private readonly Dictionary<string, int> _lateActs = new Dictionary<string, int>(StringComparer.Ordinal);   // failures written per run not open

    // An ok tile of the open run (nothing when no run is open): summed per (act, item, where), written with its goal_end.
    public bool ActOk(string act, string item, string where, int x, int y, string tileset, string ground = null)
    {
        if (!Loaded || Open == null) return false;
        ExpActSum.AddOk(Open.acts, act, item, where, x, y, tileset, ground);
        return true;
    }

    public static List<string> Ents(ExpRun r, ExpCond c)
    {
        var l = new List<string>();
        if (!string.IsNullOrEmpty(r?.item)) l.Add("item:" + r.item);
        if (c != null && c.cell != "") l.Add("cell:" + c.cell);
        if (c != null && c.area != "") l.Add("area:" + c.area);
        if (!string.IsNullOrEmpty(r?.to)) l.Add("player:" + r.to);
        return l;
    }

    // A goal was adopted. prevToken is the goal object that was running. The same goal set again (same key) keeps the
    // run going; another goal ends the open run as replaced; when the open run is not prevToken's (e.g. after a reset)
    // it ends as unknown.
    // prevEnd (기억 정비 R2·R4): the values the game side read for the run this one ends (replaced / unknown).
    // MemSink: the replaced run's end and the new run's start (their events and runs) are one database batch
    // whereSplits: the where is part of what the run is — the same key set again with another where ends the open run and starts one
    // spot: the d parts of where the character stands and who is near (,"tile":[x,y],"with":[…]), on the goal_start / goal_continue
    public ExpRun GoalStart(object token, object prevToken, string key, string kind, string item, int count, string sourceRaw, ExpCond c, int startCount = -1, string to = null, ExpEndExtra prevEnd = null, string mode = null, string where = null, bool whereSplits = false, long prevEndSeq = 0, long prevTimelineSeq = 0, string spot = "")
    {
        var sink = MemSink;
        if (sink == null) return GoalStartRun(token, prevToken, key, kind, item, count, sourceRaw, c, startCount, to, prevEnd, mode, where, whereSplits, prevEndSeq, prevTimelineSeq, spot);
        sink.Begin("goal");
        try { return GoalStartRun(token, prevToken, key, kind, item, count, sourceRaw, c, startCount, to, prevEnd, mode, where, whereSplits, prevEndSeq, prevTimelineSeq, spot); }
        finally { sink.End(); }
    }

    private ExpRun GoalStartRun(object token, object prevToken, string key, string kind, string item, int count, string sourceRaw, ExpCond c, int startCount, string to, ExpEndExtra prevEnd, string mode, string where, bool whereSplits, long prevEndSeq, long prevTimelineSeq, string spot)
    {
        string src = (sourceRaw ?? "").StartsWith("llm") ? "llm" : "host";
        if (Open != null)
        {
            bool fromOpen = prevToken != null && ReferenceEquals(prevToken, OpenToken);
            if (fromOpen && Open.key == key && !(whereSplits && (where ?? "") != (Open.where ?? "")))
            {
                Open.resets++; Open.count = count; OpenToken = token;
                if (src != Open.source) { Open.source = src; Open.sourceRaw = sourceRaw ?? ""; }   // the latest setter (a host goal stays a host goal)
                if (mode != null) Open.mode = mode;
                if (where != null) Open.where = where;   // the same goal set again elsewhere: the run goes on with its new where
                Event("goal_continue", Open.run, Ents(Open, c), src, $"{{\"key\":{ExpJson.S(key)},\"count\":{count},\"source\":{ExpJson.S(sourceRaw)}{ExpRun.ModeWhereJson(mode, where)}{spot}}}");
                MemSink?.GoalRun("continue", Open.run, key, Open.kind, Open.item, Open.to, Open.source, Open.sourceRaw, count);
                SaveState();
                return Open;
            }
            if (fromOpen)
            {
                if (prevEnd != null && prevEnd.endSeq <= 0 && prevEndSeq > 0)
                {
                    prevEnd.endSeq = prevEndSeq;
                    prevEnd.timelineSeq = prevTimelineSeq > 0 ? prevTimelineSeq : prevEndSeq;
                }
                End("replaced", "", $"새 목표({src}: {key})", -1, c, null, prevEnd);
            }
            else End("unknown", "", "목표 추적이 끊김(초기화 뒤 새 목표)", -1, c);   // not the open run's goal: its values are not the open run's
        }
        var r = new ExpRun { sess = Sess, key = key, kind = kind, item = item ?? "", to = to ?? "", count = count, start = startCount, source = src, sourceRaw = sourceRaw ?? "", c0 = c ?? new ExpCond(), t0 = Clock(), play0 = Play, mode = mode ?? "", where = where ?? "" };
        long id = _next;   // the goal_start event's id names the run
        r.run = $"{Sess}.{id}";
        r.ev0 = Event("goal_start", r.run, Ents(r, c), src == "llm" ? "llm" : "host",
            $"{{\"key\":{ExpJson.S(key)},\"count\":{count},\"start\":{startCount},\"source\":{ExpJson.S(sourceRaw)}{ExpRun.ModeWhereJson(mode, where)}{spot},{(r.to != "" ? "\"to\":" + ExpJson.S(r.to) + "," : "")}\"c\":{(c ?? new ExpCond()).ToJson()}}}");
        MemSink?.GoalRun("start", r.run, key, kind, r.item, r.to, r.source, r.sourceRaw, count);
        Open = r; OpenToken = token;
        SaveState();
        return r;
    }

    // Ends the open goal run for token using explicit outcome and class values.
    public bool GoalEnd(object token, string why, string outcome, string cls, int got, ExpCond c, string workArea = null, ExpEndExtra extra = null, bool keepCauseOnComplete = false)
    {
        if (Open == null || (token != null && OpenToken != null && !ReferenceEquals(token, OpenToken))) return false;
        string o = string.IsNullOrEmpty(outcome) ? "unknown" : outcome;
        string cause = (o == "completed" && !keepCauseOnComplete || o == "exhausted") ? "" : (why ?? "");
        End(o, cls ?? "", cause, got, c, workArea, extra);
        return true;
    }

    // extra (기억 정비 R2·R4): got when the caller gave -1, took, moved and the end tile.
    // MemSink: the goal_end event and the run's end are one database batch (the open run released with them)
    public void End(string outcome, string cls, string cause, int got, ExpCond c, string workArea = null, ExpEndExtra extra = null)
    {
        var sink = MemSink;
        if (sink == null) { EndRun(outcome, cls, cause, got, c, workArea, extra); return; }
        sink.Begin("goal");
        try { EndRun(outcome, cls, cause, got, c, workArea, extra); }
        finally { sink.End(); }
    }

    private void EndRun(string outcome, string cls, string cause, int got, ExpCond c, string workArea, ExpEndExtra extra)
    {
        var r = Open;
        if (r == null) return;
        Open = null; OpenToken = null;
        if (got < 0 && extra != null) got = extra.got;
        if (extra != null) { r.took = extra.took; r.moved = extra.moved; r.tile = extra.tile; r.doneN = extra.doneN; r.doneM = extra.doneM; r.by = extra.by; r.TimelineSeq = extra.timelineSeq; r.EndSeq = extra.endSeq; }
        r.ordersSet = extra?.ordersSet;
        r.ordersEnd = extra?.ordersEnd;
        if (outcome == "cancelled" && r.by == EndBy.None) r.by = EndBy.Code;
        r.outcome = outcome; r.cls = cls ?? ""; r.cause = cause ?? ""; r.got = got; r.c1 = c ?? new ExpCond();
        r.area = !string.IsNullOrEmpty(workArea) ? workArea : r.area != "" ? r.area : r.c1.area != "" ? r.c1.area : r.c0.area;
        r.t1 = Clock(); r.play1 = Play; r.secs = Math.Max(0, Play - r.play0);
        r.ev1 = _next;
        Event("goal_end", r.run, Ents(r, c), "game", r.ToJson());
        if (_captureClose && LoadClosed != null && LoadClosed.Run == r.run) LoadClosed.R = r;
        MemSink?.GoalRun("end", r.run, r.key, r.kind, r.item, r.to, r.source, r.sourceRaw, r.count, r.outcome, r.cls, r.cause, r.got, r.took, r.moved, r.ToJson());
        if (Book.Add(r)) { long t0 = Stopwatch.GetTimestamp(); Writer.Append(GoalsPath, r.ToJson() + "\n", AIRecordWriter.Utf8); Prof?.Invoke("exp.goals", Ms(t0)); }
        SaveState();
    }

    // A down: an event inside the open run (the run keeps going).
    // 쓰러진 원인 (2026-11-11): by = what took the health (AIDownCause.By: the last hit's cause first), tile = where.
    // enemies and the enemy: ents keep their meaning (the enemies seen at the down, nearest first). With by, the run's
    // down_by is its first cause (it was the nearest enemy seen, whatever did it); a thing that exploded is an item: ent
    // so the down is found by it. by null (a caller that does not know): as before.
    // near (검수 1-2, AIDownCause.NearFoe): the one enemy kind within reach at a down nothing explains — d.near; not a
    // cause (down_by stays "원인 모름"), but the down is counted for it.
    // 기억 정비 R1 (2026-11-12): goal / doing / last — what it was doing at the down (d.goal: the goal's text or "없음";
    // d.doing: the running skill, else the last choice; d.last: the last choice). null: not known (written as before).
    // Preserves the highest pre-down combat stats (weapon/armor/max HP) across consecutive downs in the same open run.
    private static ExpCond MergeDownCond(ExpCond prev, ExpCond cur)
    {
        if (cur == null) return prev;
        if (prev == null) return cur;
        return new ExpCond
        {
            tool = cur.tool,
            toolLv = cur.toolLv,
            weapon = cur.weaponLv >= prev.weaponLv ? cur.weapon : prev.weapon,
            weaponLv = Math.Max(prev.weaponLv, cur.weaponLv),
            armorLv = Math.Max(prev.armorLv, cur.armorLv),
            hpMax = Math.Max(prev.hpMax, cur.hpMax),
            hunger = cur.hunger,
            hand = cur.hand,
            cell = cur.cell,
            area = cur.area,
            coreDist = cur.coreDist,
            mates = cur.mates,
            seen = cur.seen,
            seenUnit = cur.seenUnit,
            stations = cur.stations,
            ore = cur.ore,
        };
    }

    public void MergeOpenDownCond(ExpCond c)
    {
        if (Open == null || c == null) return;
        Open.cDown = MergeDownCond(Open.cDown, c);
    }

    public long Down(IList<string> enemies, string cause, ExpCond c, IList<DownBy> by = null, int[] tile = null, string near = "",
        string goal = null, string doing = null, string last = null, IList<string> with = null)
    {
        string first = enemies != null && enemies.Count > 0 ? enemies[0] : "";
        if (Open != null) { Open.downs++; Open.downBy.Add(by != null ? AIDownCause.FirstName(by) : first != "" ? first : "원인 모름"); Open.cDown = MergeDownCond(Open.cDown, c); }
        var ents = new List<string>();
        foreach (var e in enemies ?? new List<string>()) ents.Add("enemy:" + e);
        if (by != null)
            foreach (var b in by)
            {
                string ent = b.Kind == "enemy" ? "enemy:" + b.Name : b.Kind == "explosion" && b.Name != "" ? "item:" + b.Name : "";
                if (ent != "" && !ents.Contains(ent)) ents.Add(ent);
            }
        if (c != null && c.cell != "") ents.Add("cell:" + c.cell);
        if (c != null && c.area != "") ents.Add("area:" + c.area);
        ents.Add("down:" + KeyOf(_next));
        string more = (by != null ? $",\"by\":{AIDownCause.ByJson(by, ExpJson.S)}" : "") + (tile != null && tile.Length == 2 ? $",\"tile\":[{tile[0]},{tile[1]}]" : "")
            + (!string.IsNullOrEmpty(near) ? $",\"near\":{ExpJson.S(near)}" : "")
            + (goal != null ? $",\"goal\":{ExpJson.S(goal)}" : "") + (doing != null ? $",\"doing\":{ExpJson.S(doing)}" : "")
            + (!string.IsNullOrEmpty(last) ? $",\"last\":{ExpJson.S(last)}" : "") + ExpMoment.WithJson(with);
        long id = Event("down", Open?.run, ents, "game", $"{{\"cause\":{ExpJson.S(cause)},\"enemies\":{ExpJson.Arr(enemies)}{more},\"c\":{(c ?? new ExpCond()).ToJson()}}}");
        SaveState();
        return id;
    }

    // Written to a temporary file and swapped in (by the writer); the previous state stays as exp_state.json.bak.
    public void SaveState()
    {
        if (!Loaded) return;
        long t0 = Stopwatch.GetTimestamp();
        string s = $"{{\"v\":1,\"next\":{_next},\"play\":{ExpJson.N(Math.Round(Play, 1))},\"open\":{(Open == null ? "null" : Open.ToJson())},\"items\":{ExpJson.Arr(Items)},\"bosses\":{ExpJson.Arr(Bosses)},\"areas\":{ExpJson.Arr(Areas)}}}";
        StateFailed = false;
        Writer.Replace(StatePath, s, AIRecordWriter.Utf8, StateBak, StateLost);
        Prof?.Invoke("exp.state", Ms(t0));
    }

    public ExpReportFacts CaptureReport(ExpCond now, string lastKey, IList<string> candidates, Func<string, int> oreNow = null, Func<string, (int, int)> craftNow = null, ExpSlim slim = null, long unixNow = 0, Func<string, int> placeSlotNow = null)
    {
        now = now ?? new ExpCond();
        return ExpReport.BuildFacts(Book, now, Play, lastKey, candidates, oreNow, Open, craftNow, slim, unixNow, placeSlotNow);
    }

    public string Report(ExpCond now, string lastKey, IList<string> candidates, Func<string, int> oreNow = null, Func<string, (int, int)> craftNow = null, ExpSlim slim = null, long unixNow = 0, Func<string, int> placeSlotNow = null)
        => ExpReport.RenderJson(CaptureReport(now, lastKey, candidates, oreNow, craftNow, slim, unixNow, placeSlotNow));
}
