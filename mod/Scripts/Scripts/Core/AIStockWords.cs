// AIStockWords — the words and JSON made of the chest stock scopes (AIStockScope). Every item name goes through nameOf (default:
// the internal name as it is), so the item names change in one place. Unity-free (core-tests STK).
//   SumPartItems "본 기지 상자 합(상자 7개) AncientCoin 48·CopperOre 22" ("없음" when 0 accessible chests)
//   NoWayLine   "가는 길 없는 상자 [장비] chest:InventoryAncientChest@31,16 빈 칸 11/18: CopperBar 5 — 2분 전 (11,16)에서 길 못 찾음(…)"
//   SharedNoWay "(가는 길 없는 상자 몫 5는 뺌)"
//   Json        the bridge's "stock" object (no braces): "v":1,"scopes":{…},"outside_lines":[…]
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class ChestBlock
{
    public readonly StepWhy Kind;
    public readonly string Words;
    public readonly bool MoveBlocked;
    public ChestBlock(StepWhy why, string words, bool moveBlocked = false)
    {
        Kind = why; Words = words ?? ""; MoveBlocked = moveBlocked;
    }
    public ChestBlock WithWords(string words) => new ChestBlock(Kind, words, MoveBlocked);
    public static ChestBlock Unknown(string words = "상자 조작이 막힌 원인 미확인") => new ChestBlock(StepWhy.ChestUnknown, words);
    public static ChestBlock FromErrand(ErrandFailKind kind, string words)
    {
        switch (kind)
        {
            case ErrandFailKind.ChestFull: return new ChestBlock(StepWhy.NoChestRoom, words);
            case ErrandFailKind.MissingItem: return new ChestBlock(StepWhy.NotInChest, words);
            case ErrandFailKind.WalkBlocked: return new ChestBlock(StepWhy.ChestNoWay, words, true);
            case ErrandFailKind.BagNoRoom: return new ChestBlock(StepWhy.BagNoRoom, words);
            case ErrandFailKind.ShareShort: return new ChestBlock(StepWhy.ShareShort, words);
            case ErrandFailKind.NoItem: return new ChestBlock(StepWhy.NoItem, words);
            default: return Unknown(words);
        }
    }

    private static int Stage(StepWhy why) => why == StepWhy.ChestNoWay ? 4
        : why == StepWhy.BagNoRoom || why == StepWhy.NoChestRoom ? 3
        : why == StepWhy.ShareShort ? 2 : why == StepWhy.ChestUnknown ? 1 : 0;
    public static ChestBlock Prefer(ChestBlock current, ChestBlock next) =>
        current == null || next != null && Stage(next.Kind) > Stage(current.Kind) ? next : current;

    public static ChestBlock Combine(IList<ChestBlock> blocks)
    {
        if (blocks == null || blocks.Count == 0) return null;
        ChestBlock best = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if (b == null) continue;
            best = Prefer(best, b);
            if (!string.IsNullOrEmpty(b.Words) && seen.Add(b.Words)) parts.Add(b.Words);
        }
        if (best == null) return null;
        return parts.Count <= 1 ? best : best.WithWords(string.Join("; ", parts));
    }
}

public sealed class ChestBlocks
{
    private readonly List<(int x, int y, string item, int seen, int mine, long at, bool live, ChestBlock block, bool table)> facts =
        new List<(int, int, string, int, int, long, bool, ChestBlock, bool)>();
    public ChestBlock Scope;
    public bool RoleMiss;
    public void Note(int x, int y, string item, int seen, int mine, long at, bool live, ChestBlock block, bool table = false)
    {
        int i = facts.FindIndex(f => f.x == x && f.y == y && f.item == item);
        var fact = (x, y, item, seen, mine, at, live, block ?? ChestBlock.Unknown(), table);
        if (i < 0) facts.Add(fact);
        else if (live || !facts[i].live && at >= facts[i].at) facts[i] = fact;
    }
    public ChestBlock Summary(bool store, string label, long now)
    {
        if (facts.Count == 0) return Scope ?? ChestBlock.Unknown($"{label} — 확인 가능한 대상 상자 없음");
        ChestBlock best = null;
        var examples = new List<(StepWhy why, string words)>();
        int total = 0, unknown = 0;
        foreach (var f in facts)
        {
            best = ChestBlock.Prefer(best, f.block);
            if (f.seen >= 0) total += f.seen;
            else unknown++;
            if (examples.Exists(e => e.why == f.block.Kind) && (f.block.Kind != StepWhy.NotInChest || examples.Count >= AIStockWords.ListMax)) continue;
            string count = store ? "" : f.seen < 0 ? " 수량 미확인" : $" {f.seen}개" + (f.mine >= 0 ? $"(내 몫 {f.mine}개)" : "");
            string when = f.live ? "지금 확인" : f.at <= 0 ? "" : (f.table ? "기지 표 · " : "기억 · ") + AIStockWords.SeenAgo(f.at, now, "막힘");
            examples.Add((f.block.Kind, $"({f.x},{f.y}) {f.item}{count}{(when == "" ? "" : " " + when)} — {f.block.Words}"));
        }
        string stock = store ? "" : (unknown < facts.Count ? $" 확인한 재고 {total}개" : "") + (unknown > 0 ? $" · 수량 미확인 {unknown}곳" : "");
        var parts = new List<string> { examples.Find(e => e.why == best.Kind).words };
        foreach (var e in examples)
            if (e.why != best.Kind && parts.Count < AIStockWords.ListMax) parts.Add(e.words);
        if (best.Kind == StepWhy.NotInChest)
        {
            parts = examples.ConvertAll(e => e.words);
            if (facts.Count > parts.Count) parts.Add($"외 {facts.Count - parts.Count}곳");
        }
        return best.WithWords($"{label}{stock} — {string.Join(" · ", parts)}");
    }
}

public static class AIStockWords
{
    public static string Name(string item, Func<string, string> nameOf) => nameOf == null ? item : nameOf(item) ?? item;

    // "AncientCoin 48·CopperOre 22" by internal name; "비어 있음" when nothing. shown: the items said (default every one)
    public static string ItemList(IDictionary<string, int> items, Func<string, string> nameOf = null, Func<string, bool> shown = null)
    {
        var keys = new List<string>();
        if (items != null) foreach (var kv in items) if (kv.Value > 0 && (shown == null || shown(kv.Key))) keys.Add(kv.Key);
        keys.Sort(string.CompareOrdinal);
        if (keys.Count == 0) return "비어 있음";
        var parts = new List<string>(keys.Count);
        foreach (var k in keys) parts.Add($"{Name(k, nameOf)} {items[k]}");
        return string.Join("·", parts);
    }
    // Scope sum for team.base chest line; returns "없음" when no accessible chest is summed.
    public static string SumPartItems(StockPart p, Func<string, string> nameOf = null, Func<string, bool> shown = null) =>
        p == null || p.Summed == 0 ? "없음" : $"{p.Label}(상자 {p.Summed}개) {ItemList(p.Items, nameOf, shown)}";
    // Formats a no-way chest line with its identifier, free slots, items, and walk failure details.
    public static string NoWayLine(StockChest c, long nowUnix, Func<string, string> nameOf = null, string tag = null)
    {
        if (c == null) return "";
        var sb = new StringBuilder();
        sb.Append(AIStockScope.NoWayMark).Append(' ');
        tag = tag ?? c.Tag;
        if (!string.IsNullOrEmpty(tag)) sb.Append(tag).Append(' ');
        sb.Append(c.Key).Append($" 빈 칸 {c.Free}/{c.Slots}: {ItemList(c.Items, nameOf)}");
        sb.Append(" — ").Append(WayWords(c.Way, nowUnix, true));
        return sb.ToString();
    }
    // "2분 전 (11,16)에서 길 못 찾음(…)" — the time made from the record's unix time and now (at send); why: with the walk's words
    public static string WayWords(ChestWay w, long nowUnix, bool why)
    {
        string ago = w.AtUnix > 0 ? AIBaseStock.Ago(nowUnix * 1000L, w.AtUnix * 1000L) + " " : "";
        string from = w.HasFrom ? $"({w.FromX},{w.FromY})에서 " : "";
        string words = why && !string.IsNullOrEmpty(w.Why) ? $"({w.Why})" : "";
        return $"{ago}{from}길 못 찾음{words}";
    }
    // the chests field's tail of a chest with no way or a tool-short wall seal
    public static string ChestNoWayTail(ChestWay w, long nowUnix)
    {
        if (!w.NoWay) return "";
        if (w.ToolSeal && w.NeedDamage > 0)
        {
            string cur = w.TestedDamage >= 0 ? $", 현재 {w.TestedDamage}" : "";
            string by = !string.IsNullOrEmpty(w.SealedBy) ? $", {w.SealedBy} 확인" : "";
            return $" — 도구 부족 벽(필요 채굴력 >{w.NeedDamage}{cur}{by})";
        }
        string ago = w.AtUnix > 0 ? AIBaseStock.Ago(nowUnix * 1000L, w.AtUnix * 1000L) : "";
        string from = w.HasFrom ? $"({w.FromX},{w.FromY})에서" : "";
        string inner = ago != "" && from != "" ? ago + " " + from : ago + from;
        return $" — 가는 길 없음{(inner != "" ? $"({inner})" : "")}";
    }
    // Formats up to ListMax inactive far remembered chests holding item for default take block hints.
    public static string FarMemoryTakeHint(string item, IList<(int x, int y, int count, long openedUnix)> farChests, long nowUnix, bool anyInActive = false)
    {
        if (farChests == null || farChests.Count == 0) return "";
        var list = new List<string>();
        for (int i = 0; i < farChests.Count && i < ListMax; i++)
        {
            var c = farChests[i];
            string when = c.openedUnix > 0 && nowUnix > 0 ? $", {AgoWords(Math.Max(0, nowUnix - c.openedUnix))}" : "";
            list.Add($"chest:{c.x},{c.y}({c.count}개{when})");
        }
        string more = farChests.Count > ListMax ? $" 외 {farChests.Count - ListMax}곳" : "";
        string lead = anyInActive ? "지금 꺼낼 수 있는 기지·시야 내 상자 없음" : $"기지·시야 내 상자 가운데 {item} 없음";
        return $"{lead} (먼 기억 상자: {string.Join(" · ", list)}{more} — 꺼내려면 where:\"chest:x,y\" 지목)";
    }

    // ---- a store / take the upper model or the host asked for: the chest it tried and why, the chests not gone to yet, the facts known
    // before any walk. The times are counted to the block (why_ended carries the block's own time): '막힘 N분 전 봄'
    public const int ListMax = 4;
    public static string SeenAgo(long seenUnix, long nowUnix, string anchor, string verb = "봄")
        => seenUnix <= 0 ? "" : $"{anchor} {AgoWords(Math.Max(0, nowUnix - seenUnix))} {verb}";
    static string AgoWords(long s) => s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전";
    static string More(int n) => n > ListMax ? $" · 외 {n - ListMax}곳" : "";
    // "상자 (2,-12)에 Wood 꺼내러 갔으나 가는 길에서 막힘(…) — 길이 열리면(막은 것이 비키거나 파이면) 꺼낼 수 있음": the walk's failure, the chest
    // opened and found short of the item or of room, else the errand's own words
    public static string TriedChestWords(int x, int y, string item, bool store, string failWhy, ErrandFailKind kind = ErrandFailKind.Other)
    {
        string verb = store ? "넣을" : "꺼낼", why = failWhy ?? "";
        string head = $"상자 ({x},{y})에 {item} {(store ? "넣으러" : "꺼내러")} 갔으나 ";
        if (kind == ErrandFailKind.WalkBlocked)
            return head + $"가는 길에서 막힘({why}) — 길이 열리면(막은 것이 비키거나 파이면) {verb} 수 있음";
        if (kind == ErrandFailKind.MissingItem) return head + $"{why} — 그 상자에 {item}이(가) 들어오면 꺼낼 수 있음";
        if (kind == ErrandFailKind.ChestFull) return head + $"{why} — 그 상자에 빈 칸이 생기면 넣을 수 있음";
        if (kind == ErrandFailKind.BagNoRoom || kind == ErrandFailKind.ShareShort || kind == ErrandFailKind.NoItem) return head + why;
        return head + $"{why} — 그 상자 상태가 바뀌면 {verb} 수 있음";
    }
    // "아직 안 가 본 상자: (8,-4)(Wood 3 있다고 봄, 막힘 5분 전 봄) · (1,1)(안을 모름) · 외 2곳" ("" none)
    public static string OtherChestsWords(IList<(int x, int y, string seen)> others, string head = "아직 안 가 본 상자")
    {
        if (others == null || others.Count == 0) return "";
        var l = new List<string>();
        for (int i = 0; i < others.Count && i < ListMax; i++) l.Add($"({others[i].x},{others[i].y}){(string.IsNullOrEmpty(others[i].seen) ? "" : $"({others[i].seen})")}");
        return $"{head}: {string.Join(" · ", l)}{More(others.Count)}";
    }
    // a take's other chests: the chests seen holding the item under head ("where 없이 시키면 고를 상자: (8,-4)(Wood 3 있다고 봄, …) · …"),
    // none: "{head} 없음(Wood이(가) 있다고 본 다른 상자 없음)"; then the chests no one read inside, apart (UnknownChestsWords)
    public static string TakeOthersWords(IList<(int x, int y, string seen)> holding, IList<(int x, int y)> unknown, string head, string item)
    {
        string w = holding != null && holding.Count > 0 ? OtherChestsWords(holding, head) : $"{head} 없음({item}이(가) 있다고 본 다른 상자 없음)";
        string u = UnknownChestsWords(unknown);
        return u == "" ? w : w + ". " + u;
    }
    // Formats unread chests up to AIStockScope.UnseenShown places and counts the rest.
    public static string UnknownChestsWords(IList<(int x, int y)> unknown)
    {
        if (unknown == null || unknown.Count == 0) return "";
        var l = new List<string>(); for (int i = 0; i < unknown.Count && i < AIStockScope.UnseenShown; i++) l.Add($"({unknown[i].x},{unknown[i].y})");
        return $"{AIStockScope.UnseenMark} {unknown.Count}개({string.Join(" · ", l)}{(unknown.Count > AIStockScope.UnseenShown ? $" 외 {unknown.Count - AIStockScope.UnseenShown}개" : "")}) — {UnknownChestsHow}";
    }
    public const string UnknownChestsHow = "where로 그 상자를 집으면 가서 열어 봄";
    // what a chest was last seen holding for a store / take ("빈 칸 있다고 봄, 막힘 5분 전 봄" · "Wood 3 있다고 봄, …" · "안을 모름")
    public static string SeenWords(bool opened, long openedUnix, bool store, int free, string item, int has, long nowUnix, string anchor)
    {
        if (!opened) return "안을 모름";
        string what = store ? (free > 0 || has > 0 ? "빈 칸 있다고 봄" : "빈 칸 없다고 봄") : $"{item} {has} 있다고 봄";
        string when = SeenAgo(openedUnix, nowUnix, anchor);
        return when == "" ? what : what + ", " + when;
    }
    // team.shared's walking share: what the no-way chests hold of the item, left out
    public static string SharedNoWay(int noWayN) => noWayN > 0 ? $"({AIStockScope.NoWayMark} 몫 {noWayN}{Topic(noWayN)} 뺌)" : "";
    // the topic particle after a number read in Korean (5는, 8은)
    public static string Topic(long n) { long d = Math.Abs(n) % 10; return d == 2 || d == 4 || d == 5 || d == 9 ? "는" : "은"; }

    // ---- the bridge's "stock" (body.stock, beside report): every scope given, whole; no braces
    public static string Json(IList<StockPart> parts, IList<(int x, int y, int line, Dictionary<string, int> items)> outsideLines)
    {
        var sb = new StringBuilder();
        sb.Append("\"v\":1,\"scopes\":{");
        bool first = true;
        if (parts != null)
            foreach (var p in parts)
            {
                if (p == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Str(p.Scope)).Append(":{\"label\":").Append(Str(p.Label)).Append(",\"summed\":").Append(p.Summed.ToString(CultureInfo.InvariantCulture));
                if (p.Scope.StartsWith("base:", StringComparison.Ordinal)) sb.Append(",\"stale\":").Append(p.Stale ? "true" : "false");
                sb.Append(",\"items\":").Append(ItemsJson(p.Items));
                sb.Append(",\"unseen\":[");
                for (int i = 0; i < p.Unseen.Count; i++) { if (i > 0) sb.Append(','); sb.Append($"{{\"at\":[{p.Unseen[i].X},{p.Unseen[i].Y}],\"base\":{Str(p.Unseen[i].BaseId)}}}"); }
                sb.Append("],\"noway\":[");
                for (int i = 0; i < p.NoWay.Count; i++) { if (i > 0) sb.Append(','); sb.Append($"{{\"at\":[{p.NoWay[i].X},{p.NoWay[i].Y}],\"items\":{ItemsJson(p.NoWay[i].Items)}}}"); }
                sb.Append("]}");
            }
        sb.Append("},\"outside_lines\":[");
        if (outsideLines != null)
            for (int i = 0; i < outsideLines.Count; i++) { if (i > 0) sb.Append(','); sb.Append($"{{\"at\":[{outsideLines[i].x},{outsideLines[i].y}],\"line\":{outsideLines[i].line},\"items\":{ItemsJson(outsideLines[i].items)}}}"); }
        sb.Append(']');
        return sb.ToString();
    }
    static string ItemsJson(IDictionary<string, int> items)
    {
        var keys = new List<string>();
        if (items != null) foreach (var kv in items) if (kv.Value > 0) keys.Add(kv.Key);
        keys.Sort(string.CompareOrdinal);
        var sb = new StringBuilder("{");
        for (int i = 0; i < keys.Count; i++) { if (i > 0) sb.Append(','); sb.Append(Str(keys[i])).Append(':').Append(items[keys[i]].ToString(CultureInfo.InvariantCulture)); }
        return sb.Append('}').ToString();
    }
    static string Str(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char ch in s ?? "")
        {
            if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
            else if (ch < 0x20) sb.Append($"\\u{(int)ch:x4}");
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }
}
