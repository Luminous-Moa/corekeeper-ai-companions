// AIReportStock — value snapshot and pure renderers for chest, base, team, station and inventory report fields
// and the bridge side object body.stock (v2). Unity-free.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class StockOutpostFact
{
    public string Id = "", By = "";
    public int X, Y;
    public float Dist;
    public bool Standing;
}

public sealed class StockBaseFacts
{
    public bool HasWhere;
    public bool MainSet;
    public int MainX, MainY;
    public string MainBy = "";
    public int Distance;
    public List<StockOutpostFact> Outposts = new List<StockOutpostFact>();
    public BaseAreaFact Area;   // the main base's range record as read at Gather (null: no record or the switch off)
}

public sealed class StockBagStorable
{
    public string Item = "";
    public int Count;
}

public sealed class StockOutsideLine
{
    public int X, Y, Line;
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
}

public sealed class StockStationRow
{
    public string Key = "";
    public string Kind = "";   // "station" | "pot"
    public string Id = "";
    public int X, Y;
    public bool InView;
}

public sealed class StockChestRow
{
    public string Key = "";
    public string Id = "";
    public int X, Y;
    public string BaseId = "";
    public bool Opened, FromTable, TableLive, TableStale, Reread;
    public int Free, Slots;
    public long OpenedUnix, SeenUnix;
    public float Dist;
    public string RoleTag = "";
    public bool ShownInTeam;
    public bool JustLooked;   // the chest this member's last look goal opened, within AIChestPointRules.JustLookedSeconds
    public ChestWay Way;
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
}

// one chest area (AIChestAreas): its id, its tile square, how many chests and the nearest one's distance from the member
public sealed class ChestAreaFact
{
    public string Id = "";
    public int MinX, MinY, Size, Count;
    public float Near;
}

public sealed class StockChestAreaLine
{
    public ChestAreaFact Area = new ChestAreaFact();
    public int OpenedCount;
    public int FoodChests;
    public List<string> Foods = new List<string>();
}

public enum StockChestIdKind { Chest, Area, Base }

// one inventory_actions.chest_ids row: a chest (its object id, opened or not), an area (its chest count) or a base pick (main or outpost,
// its tile and the distance from the member)
public sealed class StockChestIdRow
{
    public string Id = "";
    public StockChestIdKind Kind;
    public string ObjectId = "";
    public bool Opened;
    public int AreaCount;
    public bool Main;
    public int X, Y, Dist;
}

// one bag slot: Amount is the item's amount (durability or fill when it has one), MaxDurability / MaxFullness 0 when it has none
public sealed class StockBagSlotFact
{
    public int Slot;
    public string Item = "";
    public int Variation;
    public int Amount, MaxDurability, MaxFullness;
    public int Count;
    public bool Usable;   // an item kind a use goal takes (AIInventory.UseKind)
}

// one worn equipment slot: the slot's name and index, the item and its state values (Role: what its wear means)
public sealed class StockWornSlotFact
{
    public string Name = "";
    public int Slot;
    public string Item = "";
    public int Variation;
    public int Amount, MaxDurability, MaxFullness;
    public GearRole Role;
    public int Count;
}

public sealed class StockInventoryFacts
{
    public List<StockBagSlotFact> BagSlots = new List<StockBagSlotFact>();
    public List<StockWornSlotFact> Worn = new List<StockWornSlotFact>();
    // the equipment line after the worn slots as AIInventory.EquipmentTail says it: presets, pouches, the bag gate, a give's receipt,
    // the inventory skill's last check
    public string EquipmentTail = "";
    public List<StockChestIdRow> ChestIds = new List<StockChestIdRow>();
}

// one places chest line: a chest (InMain, SeenUnix 0 when never seen) or the nearest chest of an area (AreaId, AreaCount)
public sealed class StockPlaceChestRow
{
    public string Key = "";
    public bool IsChestArea;
    public float Dist;
    public string AreaId = "";
    public int AreaCount;
    public bool InMain;
    public long SeenUnix;
}

public sealed class ReportStockFacts
{
    public long AsOfUnix;
    public StockBaseFacts Base = new StockBaseFacts();
    public List<StockChestRow> Chests = new List<StockChestRow>();
    public List<StockChestAreaLine> ChestAreaLines;
    public List<StockChestAreaLine> ChestAreaLinesAll;
    public List<StockOutsideLine> OutsideLines = new List<StockOutsideLine>();
    public List<StockStationRow> Stations = new List<StockStationRow>();
    public List<StockPart> Scopes = new List<StockPart>();
    public List<StockBagStorable> BagStorable = new List<StockBagStorable>();
    public List<StockChestIdRow> ChestIds = new List<StockChestIdRow>();
    public StockInventoryFacts Inventory;
    public int FarmSeedsInChests;
    public List<StockPlaceChestRow> PlaceChests = new List<StockPlaceChestRow>();
    public TeamFacts Team;
}

public readonly struct TeamRenderResult
{
    public static readonly TeamRenderResult None = default;

    public readonly string Json;
    public readonly ICollection<string> ShownIds;
    public readonly ICollection<string> MemberNames;
    public readonly bool Succeeded;

    public bool IncludeTeamShownChests => !Succeeded;

    public TeamRenderResult(string json, ICollection<string> shownIds, ICollection<string> memberNames, bool succeeded)
    {
        Json = json;
        ShownIds = shownIds;
        MemberNames = memberNames;
        Succeeded = succeeded;
    }
}

public static class AIReportStock
{
    public const int SideV = 2;

    public static string Esc(string s)
    {
        var t = (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ");
        for (int i = 0; i < t.Length; i++)
            if (t[i] < ' ')
            {
                var c = t.ToCharArray();
                for (int j = i; j < c.Length; j++) if (c[j] < ' ') c[j] = ' ';
                return new string(c);
            }
        return t;
    }

    public static string Ago(long unix, long nowUnix)
    {
        long s = nowUnix - unix;
        return s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전";
    }

    public static string ItemsText(IDictionary<string, int> items, int max = 8)
    {
        if (items == null || items.Count == 0) return "비어 있음";
        var parts = new List<string>(items.Count);
        foreach (var kv in items) parts.Add($"{kv.Key} {kv.Value}");
        return string.Join(", ", parts) + (items.Count > max ? " 외" : "");
    }

    public static string ChestText(StockChestRow c, long nowUnix)
    {
        if (c == null) return "";
        string rolePrefix = string.IsNullOrEmpty(c.RoleTag) ? "" : c.RoleTag + " ";
        string head = $"{rolePrefix}{c.Id} ({c.X},{c.Y}) {c.Dist.ToString("F0", CultureInfo.InvariantCulture)}칸: ";
        if (!c.Opened || c.OpenedUnix == 0) return head + "안을 아직 못 봄";
        string ago = Ago(c.OpenedUnix, nowUnix);
        string when = c.FromTable
            ? AIBaseStock.ContentsWords(ago, c.TableLive, c.TableStale)
            : $"{ago}에 {(c.Reread ? "열지 않고 다시 읽었을 때(근처 레시피 버튼 사용 뒤)" : "열었을 때")}";
        return head + $"{when} 빈 칸 {c.Free}/{c.Slots}, 든 것 {ItemsText(c.Items)}";
    }

    public static List<string> ChestLines(ReportStockFacts f, Func<string, string> esc, bool includeTeamShown = false)
    {
        var lines = new List<string>();
        if (f == null) return lines;
        var areaLines = includeTeamShown ? f.ChestAreaLinesAll : f.ChestAreaLines;
        if (areaLines != null)
        {
            foreach (var a in areaLines)
            {
                if (a == null) continue;
                string food = a.FoodChests > 0 ? $", 마지막으로 열었을 때 음식이 든 상자 {a.FoodChests}개({string.Join(", ", a.Foods)})" : "";
                lines.Add($"\"{esc($"{AreaText(a.Area, false)} — 열어 본 것 {a.OpenedCount}개{food}; 상자별 내용은 그 구역에 가서 봄")}\"");
            }
            string jlArea = JustLookedLine(f, esc, includeTeamShown, areaMode: true);
            if (jlArea != null) lines.Add(jlArea);
            return lines;
        }
        foreach (var c in f.Chests)
        {
            if (c == null || (!includeTeamShown && c.ShownInTeam)) continue;
            string line = ChestText(c, f.AsOfUnix) + AIStockWords.ChestNoWayTail(c.Way, f.AsOfUnix);
            lines.Add($"\"{esc(line)}\"");
        }
        string jlChest = JustLookedLine(f, esc, includeTeamShown, areaMode: false);
        if (jlChest != null) lines.Add(jlChest);
        return lines;
    }

    // The chest a look just opened, one line after the others when its own chest line is not among them (the area lines, or a
    // chest the team table shows): at most one.
    static string JustLookedLine(ReportStockFacts f, Func<string, string> esc, bool includeTeamShown, bool areaMode)
    {
        foreach (var c in f.Chests)
        {
            if (c == null || !c.JustLooked) continue;
            if (!areaMode && (includeTeamShown || !c.ShownInTeam)) return null;
            return $"\"{esc(AIChestPointRules.JustLookedHead + ChestText(c, f.AsOfUnix))}\"";
        }
        return null;
    }

    public static string ChestsJson(ReportStockFacts f, Func<string, string> esc, bool includeTeamShown = false) =>
        "\"chests\":[" + string.Join(",", ChestLines(f, esc, includeTeamShown)) + "]";

    public static string BaseJson(ReportStockFacts f, Func<string, string> esc)
    {
        var b = f?.Base ?? new StockBaseFacts();
        var outposts = new List<string>();
        if (b.Outposts != null)
        {
            foreach (var ob in b.Outposts)
            {
                if (ob == null) continue;
                string who = string.IsNullOrEmpty(ob.By) ? "호스트" : ob.By;
                string standing = ob.Standing ? ", 지금 이 안" : "";
                outposts.Add($"\"{esc($"{ob.Id} 전초기지({who}가 정함), {ob.Dist.ToString("F0", CultureInfo.InvariantCulture)}칸{standing}")}\"");
            }
        }
        string outPart = outposts.Count > 0 ? $",\"outposts\":[{string.Join(",", outposts)}]" : "";
        string where = b.HasWhere || b.MainSet ? AIWorldBaseSet.MainText(b.MainSet, b.MainX, b.MainY, b.MainBy) : "";
        return $"\"base\":{{\"where\":\"{esc(where)}\",\"distance\":{b.Distance.ToString(CultureInfo.InvariantCulture)}{outPart}{AIBaseAreaReport.FieldsOf(b.Area, esc)}}}";
    }

    public static string BagStorableText(IList<StockBagStorable> list)
    {
        if (list == null || list.Count == 0) return "없음";
        var parts = new List<string>(list.Count);
        foreach (var x in list) if (x != null && x.Count > 0) parts.Add($"{x.Item} {x.Count}");
        return parts.Count == 0 ? "없음" : string.Join(", ", parts);
    }

    public static string BagStorableJson(ReportStockFacts f, Func<string, string> esc) =>
        $"\"bag_storable\":\"{esc(BagStorableText(f?.BagStorable))}\"";

    public static string BaseAndChestsFields(ReportStockFacts f, Func<string, string> esc, bool includeTeamShown = false) =>
        $"{BaseJson(f, esc)},{ChestsJson(f, esc, includeTeamShown)},{BagStorableJson(f, esc)}";

    public static string BaseAndChestsFields(ReportStockFacts f, Func<string, string> esc, TeamRenderResult team) =>
        BaseAndChestsFields(f, esc, includeTeamShown: team.IncludeTeamShownChests);

    public static string TeamJson(ReportStockFacts f, Func<string, string> esc) =>
        f?.Team == null ? null : AIShareBoard.RenderTeamJson(f.Team, esc);

    // Renders team JSON and derives local mutual-exclusion sets only when team rendering succeeds.
    // On failure or absent team, returns TeamRenderResult.None so outside-team paths recover without mutating Gather history or outside_lines.
    public static TeamRenderResult RenderTeam(ReportStockFacts f, Func<string, string> esc, out Exception error)
    {
        error = null;
        var t = f?.Team;
        if (t == null) return TeamRenderResult.None;
        try
        {
            string json = AIShareBoard.RenderTeamJson(t, esc);
            if (string.IsNullOrEmpty(json)) return TeamRenderResult.None;
            return new TeamRenderResult(json, AIShareBoard.ShownIdsOf(t), AIShareBoard.ShownMemberNames(t), succeeded: true);
        }
        catch (Exception e)
        {
            error = e;
            return TeamRenderResult.None;
        }
    }

    public static string ChestIdsJson(IList<StockChestIdRow> rows, Func<string, string> esc)
    {
        if (rows == null || rows.Count == 0) return "[]";
        var parts = new List<string>(rows.Count);
        foreach (var r in rows) if (r != null) parts.Add($"{{\"id\":\"{esc(r.Id)}\",\"desc\":\"{esc(ChestIdDesc(r))}\"}}");
        return "[" + string.Join(",", parts) + "]";
    }

    public static string InventoryActionsJson(ReportStockFacts f, Func<string, string> esc)
    {
        var inv = f?.Inventory;
        var slots = new List<string>();
        if (inv?.BagSlots != null)
        {
            foreach (var s in inv.BagSlots)
            {
                if (s == null) continue;
                string state = SlotState(s);
                string st = state == null ? "" : $"\"state\":\"{esc(state)}\",";
                slots.Add($"{{\"slot\":{s.Slot.ToString(CultureInfo.InvariantCulture)},\"item\":\"{esc(s.Item)}\",\"variation\":{s.Variation.ToString(CultureInfo.InvariantCulture)},{st}\"count\":{s.Count.ToString(CultureInfo.InvariantCulture)}{(s.Usable ? ",\"usable\":true" : "")}}}");
            }
        }
        var chestRows = inv?.ChestIds ?? f?.ChestIds;
        return "{\"bag_slots\":[" + string.Join(",", slots) + "],\"equipment\":\"" + esc(inv == null ? "" : EquipmentText(inv)) + "\",\"chest_ids\":" + ChestIdsJson(chestRows, esc) + ",\"operations\":[\"equip\",\"unequip\",\"hold\",\"store\",\"take\",\"drop\",\"give\",\"use\",\"look\",\"sort_chest\"]}";
    }

    // "상자 묶음 area:… — 타일 (x,y)~(x,y)의 상자 n개, 가장 가까운 것 d칸" (choice: ". 고르면 그 안의 상자를 봄" after)
    public static string AreaText(ChestAreaFact a, bool choice)
    {
        if (a == null) return "";
        float near = a.Near;
        return $"상자 묶음 {a.Id} — 타일 ({a.MinX},{a.MinY})~({a.MinX + a.Size - 1},{a.MinY + a.Size - 1})의 상자 {a.Count}개, 가장 가까운 것 {near:F0}칸{(choice ? ". 고르면 그 안의 상자를 봄" : "")}";
    }

    // a chest_ids row's desc: "CopperChest[, 안 열어 봄]" / "구역 상자 n개" / "본 기지 (x,y) d칸"
    public static string ChestIdDesc(StockChestIdRow r)
    {
        if (r == null) return "";
        if (r.Kind == StockChestIdKind.Area) return $"구역 상자 {r.AreaCount}개";
        if (r.Kind == StockChestIdKind.Base) return AIBasePick.Desc(r.Main, r.X, r.Y, r.Dist);
        return r.ObjectId + (!r.Opened ? ", 안 열어 봄" : "");
    }

    // a bag slot's state: the wear (AIGearWear.StateFacts) of a durability item, the fill of a fillable one, else null
    public static string SlotState(StockBagSlotFact s)
    {
        if (s == null) return null;
        if (s.MaxDurability > 0) return AIGearWear.StateFacts(s.Amount, s.MaxDurability);
        return s.MaxFullness > 0 ? $"채움 {s.Amount}/{s.MaxFullness}" : null;
    }

    // a worn slot's state words: the wear with what it means (AIGearWear.StateText), the fill, else null
    public static string WornState(StockWornSlotFact s)
    {
        if (s == null) return null;
        if (s.MaxDurability > 0) return AIGearWear.StateText(s.Amount, s.MaxDurability, s.Role);
        return s.MaxFullness > 0 ? $"채움 {s.Amount}/{s.MaxFullness}" : null;
    }

    // "착용: head[42]=CopperHelm(변형 0, …, 개수 1), …" / "착용: 없음"
    public static string WornText(IList<StockWornSlotFact> worn)
    {
        var parts = new List<string>();
        if (worn != null)
            foreach (var s in worn)
            {
                if (s == null) continue;
                string st = WornState(s);
                parts.Add($"{s.Name}[{s.Slot}]={s.Item}(변형 {s.Variation}, {(st == null ? "" : st + ", ")}개수 {s.Count})");
            }
        return "착용: " + (parts.Count > 0 ? string.Join(", ", parts) : "없음");
    }

    public static string EquipmentText(StockInventoryFacts inv) => inv == null ? "" : WornText(inv.Worn) + (inv.EquipmentTail ?? "");

    // a places chest line: "chest:… 공용 상자, 3칸[, 기지 안][, 2분 전에 봄]" / "chest:… 공용 상자, 32칸 — area:… 구역의 상자 45개 중 가장 가까운 것[, 기지 안]"
    public static string PlaceChestText(StockPlaceChestRow r, long nowUnix)
    {
        if (r == null) return "";
        float dist = r.Dist;
        if (r.IsChestArea) return $"{r.Key} 공용 상자, {dist:F0}칸 — {r.AreaId} 구역의 상자 {r.AreaCount}개 중 가장 가까운 것{(r.InMain ? ", 기지 안" : "")}";
        string ago = r.SeenUnix > 0 ? $", {Ago(r.SeenUnix, nowUnix)}에 봄" : "";
        return $"{r.Key} 공용 상자, {dist:F0}칸{(r.InMain ? ", 기지 안" : "")}{ago}";
    }

    public static int FarmSeedsCount(ReportStockFacts f) => f?.FarmSeedsInChests ?? 0;

    public static List<PlaceLine> PlacesChestLines(ReportStockFacts f)
    {
        var res = new List<PlaceLine>();
        if (f?.PlaceChests == null) return res;
        foreach (var r in f.PlaceChests)
        {
            if (r == null) continue;
            res.Add(new PlaceLine { Group = "other", Sub = "chest", Key = r.Key, IsChestArea = r.IsChestArea, Dist = r.Dist, Text = PlaceChestText(r, f.AsOfUnix) });
        }
        return res;
    }

    private static bool ShouldIncludeChestLine(StockChestRow c, bool includeTeamShown)
        => c != null && (includeTeamShown || !c.ShownInTeam);

    public static void RenderedChestSideIndices(
        ReportStockFacts f,
        bool includeTeamShown,
        out List<StockOutsideLine> outsideLines,
        out List<(int x, int y, int line)> chestNoWay)
    {
        outsideLines = new List<StockOutsideLine>();
        chestNoWay = new List<(int x, int y, int line)>();
        if (f == null) return;
        var areaLines = includeTeamShown ? f.ChestAreaLinesAll : f.ChestAreaLines;
        if (areaLines != null || f.Chests == null) return;
        int lineIdx = 0;
        for (int i = 0; i < f.Chests.Count; i++)
        {
            var c = f.Chests[i];
            if (!ShouldIncludeChestLine(c, includeTeamShown)) continue;
            if (string.IsNullOrEmpty(c.BaseId))
            {
                var items = new Dictionary<string, int>(StringComparer.Ordinal);
                if (c.Opened && c.Items != null)
                {
                    foreach (var kv in c.Items)
                        if (kv.Value > 0) items[kv.Key] = kv.Value;
                }
                outsideLines.Add(new StockOutsideLine { X = c.X, Y = c.Y, Line = lineIdx, Items = items });
            }
            if (c.Way.NoWay) chestNoWay.Add((c.X, c.Y, lineIdx));
            lineIdx++;
        }
    }

    public static string BridgeJson(ReportStockFacts f)
        => BridgeJsonCore(f, includeTeamShown: f?.Team == null, recomputeFromRendered: false);

    public static string BridgeJson(ReportStockFacts f, bool includeTeamShown)
        => BridgeJsonCore(f, includeTeamShown: includeTeamShown, recomputeFromRendered: true);

    private static string BridgeJsonCore(ReportStockFacts f, bool includeTeamShown, bool recomputeFromRendered)
    {
        if (f == null) return "{\"v\":2,\"scopes\":{},\"outside_lines\":[],\"stations\":[],\"chests\":[]}";
        IList<StockOutsideLine> outsideLines;
        List<(int x, int y, int line)> chestNoWay;
        if (recomputeFromRendered)
        {
            RenderedChestSideIndices(f, includeTeamShown, out var computedOutside, out chestNoWay);
            outsideLines = computedOutside;
        }
        else
        {
            outsideLines = f.OutsideLines;
            chestNoWay = new List<(int x, int y, int line)>();
            var areaLines = includeTeamShown ? f.ChestAreaLinesAll : f.ChestAreaLines;
            if (areaLines == null && f.Chests != null)
            {
                int lineIdx = 0;
                for (int i = 0; i < f.Chests.Count; i++)
                {
                    var c = f.Chests[i];
                    if (!ShouldIncludeChestLine(c, includeTeamShown)) continue;
                    if (c.Way.NoWay) chestNoWay.Add((c.X, c.Y, lineIdx));
                    lineIdx++;
                }
            }
        }

        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(SideV.ToString(CultureInfo.InvariantCulture)).Append(",\"scopes\":{");
        bool first = true;
        if (f.Scopes != null)
        {
            foreach (var p in f.Scopes)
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
        }
        sb.Append("},\"outside_lines\":[");
        if (outsideLines != null)
        {
            for (int i = 0; i < outsideLines.Count; i++)
            {
                var o = outsideLines[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"at\":[{o.X},{o.Y}],\"line\":{o.Line.ToString(CultureInfo.InvariantCulture)},\"items\":{ItemsJson(o.Items)}}}");
            }
        }
        sb.Append("],\"stations\":[");
        if (f.Stations != null)
        {
            for (int i = 0; i < f.Stations.Count; i++)
            {
                var s = f.Stations[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"key\":{Str(s.Key)},\"kind\":{Str(s.Kind)},\"id\":{Str(s.Id)},\"x\":{s.X.ToString(CultureInfo.InvariantCulture)},\"y\":{s.Y.ToString(CultureInfo.InvariantCulture)},\"in_view\":{(s.InView ? "true" : "false")}}}");
            }
        }
        sb.Append("],\"chests\":[");
        if (f.Chests != null)
        {
            for (int i = 0; i < f.Chests.Count; i++)
            {
                var c = f.Chests[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"key\":{Str(c.Key)},\"id\":{Str(c.Id)},\"x\":{c.X.ToString(CultureInfo.InvariantCulture)},\"y\":{c.Y.ToString(CultureInfo.InvariantCulture)},\"base\":{Str(c.BaseId)}}}");
            }
        }
        sb.Append(']');
        var baseNoWay = new List<(int x, int y)>();
        var baseNoWaySeen = new HashSet<(int, int)>();
        if ((!recomputeFromRendered || !includeTeamShown) && f.Team?.KeptBaseRows != null)
        {
            for (int i = 0; i < f.Team.KeptBaseRows.Count; i++)
            {
                var row = f.Team.KeptBaseRows[i];
                if (row == null || !row.NoWay) continue;
                int x, y;
                if (row.WayChest != null) { x = row.WayChest.X; y = row.WayChest.Y; }
                else if (row.Items != null && row.Items.Count > 0) { x = row.Items[0].X; y = row.Items[0].Y; }
                else continue;
                if (baseNoWaySeen.Add((x, y))) baseNoWay.Add((x, y));
            }
        }
        if (baseNoWay.Count > 0 || chestNoWay.Count > 0)
        {
            sb.Append(",\"noway_shown\":{\"base\":[");
            for (int i = 0; i < baseNoWay.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(baseNoWay[i].x.ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(baseNoWay[i].y.ToString(CultureInfo.InvariantCulture)).Append(']');
            }
            sb.Append("],\"chests\":[");
            for (int i = 0; i < chestNoWay.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(chestNoWay[i].x.ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(chestNoWay[i].y.ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(chestNoWay[i].line.ToString(CultureInfo.InvariantCulture)).Append(']');
            }
            sb.Append("]}");
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string ItemsJson(IDictionary<string, int> items)
    {
        var keys = new List<string>();
        if (items != null) foreach (var kv in items) if (kv.Value > 0) keys.Add(kv.Key);
        keys.Sort(string.CompareOrdinal);
        var sb = new StringBuilder("{");
        for (int i = 0; i < keys.Count; i++) { if (i > 0) sb.Append(','); sb.Append(Str(keys[i])).Append(':').Append(items[keys[i]].ToString(CultureInfo.InvariantCulture)); }
        return sb.Append('}').ToString();
    }

    private static string Str(string s)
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
