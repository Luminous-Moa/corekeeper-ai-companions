// 목표 수 규칙 (2026-11-12, work/2026-11/2026-11-11-채집스크립트/goalcount-design.md 개정 5, 1단계).
// What a gather / craft step's count means and how much is "had":
//  - count_is "total": the step is done when the had amount (Have.Total) reaches count;
//    "more": when what was gained since the step started reaches count (as before).
//    Left out: total for an upper-LLM step, more for the host's /ai goal (the host adds the word 합계 for total).
//  - Have: one pure count the program's completion and the craft side's plan walk (P1) both use. Two values:
//    Total (completion: the bag without worn gear, broken things and the cursor slot — a made item sits in the cursor
//    until the craft moves it into the bag, 검수 1 M2; chests only with the switch goalcount-chests.on, 2단계) and
//    Material (what a craft button can take: the whole buffer as it is + the craft chests, = AICraft.MaterialCount).
//  - Ended / recent_ended: the facts of the latest ended gather / craft steps, shown to the upper LLM. The code never
//    carries an earlier step's progress into a new one (2026-11-12 user principle: the upper LLM decides, the code
//    shows facts).
using System;
using System.Collections.Generic;
using System.Text;

public static partial class AIGoalCount
{
    public const string Total = "total", More = "more";
    public const string ChestSwitch = "goalcount-chests.on";
    public const int EndedMax = 8, RecentMax = 4;
    public const float RecentSeconds = 1800f;

    // the steps whose count is a gathered / made amount
    public static bool Counted(string wireDo) => wireDo == "gather" || wireDo == "craft";
    // "total" / "more", any case and spaces; null for anything else (a left-out or unknown value)
    public static string Normalize(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        return s == Total || s == More ? s : null;
    }
    // the value a gather / craft goal runs with: the given one, or the default of who set it
    public static string Resolve(string raw, bool host) => Normalize(raw) ?? (host ? More : Total);
    // the host's word for total at the end of /ai goal
    public static bool IsHostTotalWord(string w)
    {
        w = (w ?? "").Trim().ToLowerInvariant();
        return w == "합계" || w == "total" || w == "총량";
    }

    // ---- Have

    // One slot of the player's buffer holding the item (any variation).
    public struct BagItem
    {
        public int Slot, Amount, Variation;
        public bool Broken, Gear, Cursor;
    }
    // One chest's share for the completion total (2단계). Tile is the key (one chest once).
    public struct ChestCount
    {
        public string Tile;
        public int Amount;        // usable amount (broken ones not in it)
        public bool Live;         // read from the world now (else: the memory of an opened chest)
        public bool Opened;       // the memory is of a chest this character opened
        public bool Durable;      // the item has durability (tools, gear): counted from live reads only
        public float ReadAgo;     // seconds since the memory was read (0 for live)
    }
    public sealed class HaveResult
    {
        public int Total;     // completion total: Bag + (Chests when the switch is on)
        public int Material;  // what a craft can consume: the whole buffer + the craft chests
        public int Bag;       // the bag share of Total (no worn gear, no broken things, not the cursor slot)
        public int Chests;    // the chests' share by the 2단계 rules (computed whether or not it is in Total)
        public int Broken;    // broken ones of the item in the bag, not worn (a fact for the report)
        public bool ChestsOn;
        public List<ChestCount> ByChest = new List<ChestCount>();

        public HaveResult Copy() => new HaveResult
        {
            Total = Total,
            Material = Material,
            Bag = Bag,
            Chests = Chests,
            Broken = Broken,
            ChestsOn = ChestsOn,
            ByChest = ByChest == null ? new List<ChestCount>() : new List<ChestCount>(ByChest),
        };
    }

    // bag: the player's buffer slots with the item. doneChests: the completion chests (2단계 rules: one count per tile,
    // live beats memory, memory only of opened chests, durable items live only). craftChests: the amount in each chest a
    // craft button uses (AICraft.CraftChests, the same set as AICraft.MaterialCount). chests: the switch.
    public static HaveResult Have(IList<BagItem> bag, IList<ChestCount> doneChests, IList<int> craftChests, bool chests)
    {
        var r = new HaveResult { ChestsOn = chests };
        long bagUse = 0, broken = 0, material = 0;
        foreach (var b in bag ?? new List<BagItem>())
        {
            int n = Math.Max(0, b.Amount);
            material += n;
            if (b.Gear || b.Cursor) continue;   // 검수 1 M2: the cursor is not in the bag yet (a made item waits there)
            if (b.Broken) { broken += n; continue; }
            bagUse += n;
        }
        foreach (int n in craftChests ?? new List<int>()) material += Math.Max(0, n);
        var byTile = new Dictionary<string, ChestCount>();
        var order = new List<string>();
        foreach (var c in doneChests ?? new List<ChestCount>())
        {
            string key = c.Tile ?? "";
            if (!byTile.TryGetValue(key, out var had)) { order.Add(key); byTile[key] = c; continue; }
            if (c.Live && !had.Live) byTile[key] = c;   // live beats memory
        }
        long chestUse = 0;
        foreach (var key in order)
        {
            var c = byTile[key];
            bool counts = c.Live || (c.Opened && !c.Durable);
            if (!counts || c.Amount <= 0) continue;
            chestUse += c.Amount;
            r.ByChest.Add(c);
        }
        r.ByChest.Sort((a, b) => b.Amount.CompareTo(a.Amount));
        r.Bag = Clamp(bagUse); r.Broken = Clamp(broken); r.Material = Clamp(material); r.Chests = Clamp(chestUse);
        r.Total = Clamp(bagUse + (chests ? chestUse : 0));
        return r;
    }
    static int Clamp(long n) => (int)Math.Min(int.MaxValue, Math.Max(0, n));

    // How many more the step needs: total = up to the had total, more = up to the gain since the step started.
    public static int NeedToAdd(string countIs, int count, long haveTotal, long acquired)
        => (int)Math.Max(0L, count - (countIs == Total ? haveTotal : acquired));
    // What a goal run gained by the counted bag (the experience record's got): broken, worn and cursor ones are not in Bag.
    public static int RunGot(HaveResult have, int start) => have == null ? -1 : Math.Max(0, have.Bag - start);
    // The progress the step's completion is measured by.
    public static long Progress(string countIs, long haveTotal, long acquired) => countIs == Total ? haveTotal : acquired;

    // ---- the report's step (gather / craft)

    public static string StepJson(string countIs, int count, HaveResult have, long acquired, int bagNow) => StepJson(countIs, count, have, acquired, bagNow, null);
    // 채집 이어 캐기 (Core/AIGatherMore.cs): a gather step's keep-going state — more "on" / "ready" / "off:<why>" (null: no field,
    // the step as above), and over (progress − count) while it is on
    public static string StepJson(string countIs, int count, HaveResult have, long acquired, int bagNow, string more)   // gathermore
    {
        long progress = Progress(countIs, have.Total, acquired);
        long left = Math.Max(0L, count - progress);
        var sb = new StringBuilder("{");
        sb.Append($"\"count_is\":\"{countIs}\",\"count\":{count},");
        if (countIs == Total)
        {
            sb.Append($"\"have\":{have.Total},");
            if (have.ChestsOn) sb.Append($"\"bag\":{have.Bag},\"chests\":{have.Chests},");
        }
        else sb.Append($"\"acquired\":{acquired},\"bag\":{bagNow},");
        if (have.Broken > 0) sb.Append($"\"broken\":{have.Broken},");
        sb.Append($"\"left\":{left},\"close\":{(AIStepRules.Close(progress, count) ? "true" : "false")}");
        if (more != null) sb.Append(more == "on" ? $",\"over\":{Math.Max(0L, progress - count)}" : "").Append($",\"more\":\"{more}\"");
        sb.Append('}');
        return sb.ToString();
    }

    // The expedition work record uses the same shortfall as step.left.
    public static string WorkText(string countIs, int count, long haveTotal, long acquired)
    {
        long p = Progress(countIs, haveTotal, acquired);
        return (countIs == Total ? $"합계 {p}/{count}(가방)" : $"더 얻은 수 {p}/{count}") + "; 목표 부족 " + Math.Max(0L, count - p);
    }

    // ---- ended steps (facts for recent_ended)

    public sealed class EndedRow
    {
        public string Do, Item, CountIs, End, By;
        public int Count, HaveThen;   // HaveThen / Got -1: not known (the world was not found when the step ended) — JSON null
        public long Got;
        public List<int> Orders = new List<int>();
        public float At; public long Unix;   // when it ended: realtime (the 30-minute window) and wall clock (its ago_s)
        public long TimelineSeq, EndSeq;   // process-wide sequence and logical end identifier
        public long Over = -1; public string MoreStop;   // gathermore: a step that went on past its count — how many more, why it stopped (null: not shown)

        public EndedRow Copy() => CopyOf(this);

        public static EndedRow CopyOf(EndedRow src)
        {
            if (src == null) return null;
            var orders = new List<int>();
            if (src.Orders != null)
                for (int i = 0; i < src.Orders.Count; i++) orders.Add(src.Orders[i]);
            return new EndedRow
            {
                Do = src.Do,
                Item = src.Item,
                CountIs = src.CountIs,
                End = src.End,
                By = src.By,
                Count = src.Count,
                HaveThen = src.HaveThen,
                Got = src.Got,
                Orders = orders,
                At = src.At,
                Unix = src.Unix,
                TimelineSeq = src.TimelineSeq,
                EndSeq = src.EndSeq,
                Over = src.Over,
                MoreStop = src.MoreStop,
            };
        }
    }

    // keeps the last EndedMax rows (oldest dropped first)
    public static void Record(List<EndedRow> list, EndedRow row)
    {
        if (list == null || row == null) return;
        list.Add(row);
        while (list.Count > EndedMax) list.RemoveAt(0);
    }
    // gather / craft rows only, newest first, one per (do, item) — the newest of that pair; that one is left out when it
    // ended more than RecentSeconds ago (an older row of the same pair is never shown instead), at most RecentMax rows
    public static List<EndedRow> Recent(IReadOnlyList<EndedRow> ended, float now)
    {
        var res = new List<EndedRow>();
        var seen = new HashSet<string>();
        if (ended == null) return res;
        for (int i = ended.Count - 1; i >= 0 && res.Count < RecentMax; i--)
        {
            var e = ended[i];
            if (e == null || !Counted(e.Do)) continue;
            if (!seen.Add(e.Do + "|" + e.Item)) continue;
            if (now - e.At > RecentSeconds) continue;
            res.Add(e);
        }
        return res;
    }
    // haveNow(do, item): the completion total now; unixNow: the report's wall clock (a row's ago_s is read from it, as every ended field's)
    public static string RecentJson(IReadOnlyList<EndedRow> ended, float now, long unixNow, Func<string, string, int> haveNow, Func<string, string> esc)
    {
        var rows = Recent(ended, now);
        var parts = new List<string>();
        foreach (var e in rows)
        {
            int hn = haveNow == null ? 0 : haveNow(e.Do, e.Item);
            parts.Add("{" + $"\"do\":\"{esc(e.Do)}\",\"item\":\"{esc(e.Item)}\",\"count\":{e.Count},\"count_is\":\"{esc(e.CountIs)}\","
                + $"\"end\":\"{esc(e.End)}\",\"by\":{(e.By == null ? "null" : "\"" + esc(e.By) + "\"")},"
                + $"\"got\":{(e.Got < 0 ? "null" : e.Got.ToString())},\"have_then\":{(e.HaveThen < 0 ? "null" : e.HaveThen.ToString())},\"have_now\":{hn},\"ago_s\":{Math.Max(0L, unixNow - e.Unix)},"
                + $"\"orders\":[{string.Join(",", e.Orders ?? new List<int>())}]"
                + (e.MoreStop != null ? $",\"over\":{(e.Over < 0 ? "null" : e.Over.ToString())},\"more_stop\":\"{esc(e.MoreStop)}\"" : "")   // gathermore: set by AIBrain.GatherMoreEnded when the step continued past its count
                + "}");
        }
        return "[" + string.Join(",", parts) + "]";
    }
    // the GOAL set log's summary of the newest row of the same (do, item), "" when none
    public static string PrevNote(IList<EndedRow> ended, string d, string item, float now)
    {
        if (ended == null) return "";
        for (int i = ended.Count - 1; i >= 0; i--)
        {
            var e = ended[i];
            if (e != null && e.Do == d && e.Item == item) return $" prev=({e.End}, got {(e.Got < 0 ? "?" : e.Got.ToString())}, {(int)Math.Max(0f, now - e.At)}s)";
        }
        return "";
    }
}
