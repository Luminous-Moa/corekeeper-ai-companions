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
    public List<BasePlanPrefView> PlanPrefs;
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
    public ChestRoleFact Role = ChestRoleFact.None;
    public bool ShownInTeam;
    public bool InView;
    public bool JustLooked;
    public bool GoalTargeted;
    public bool BossReward;
    public bool OutsideActive => AIStockScope.IsOutsideReportChest(BaseId, InView, JustLooked, GoalTargeted);
    // True when the chest belongs to the active prompt surface (any base chest in team.base, or an active outside chest).
    // Remains true in >40 area-summary mode because area summary lines still represent those active chests.
    public bool PromptVisible => !string.IsNullOrEmpty(BaseId) || OutsideActive;
    public ChestWay Way;
    public Dictionary<string, int> Items = new Dictionary<string, int>(StringComparer.Ordinal);
}

public sealed class StockBaseBound
{
    public string Id = "";
    public int X, Y, R;
    public List<(int x1, int y1, int x2, int y2)> Boxes = new List<(int, int, int, int)>();
}

// one chest area (AIChestAreas): its id, its tile square, how many chests and the nearest one's distance from the member
public sealed class ChestAreaFact
{
    public string Id = "";
    public int MinX, MinY, Size, Count;
    public float Near;
}

public sealed class ChestPeerSealFact
{
    public int X, Y;
    public string By = "";
    public long Unix;
    public int NeedDamage;
    public int TestedDamage;
}

public sealed class StockChestAreaLine
{
    public ChestAreaFact Area = new ChestAreaFact();
    public int OpenedCount;
    public int FoodChests;
    public List<string> Foods = new List<string>();
    public int SealedCount;
    public List<string> SealedCoords = new List<string>();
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
    public bool BossReward;
    public int AreaCount;
    public bool Main;
    public int X, Y, Dist;
    public string SealTag = "";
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
    public List<string> EmptyGearSlots = new List<string>();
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
    public bool BossReward;
    public bool Opened;
    public string SealTag = "";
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
    public string StandingBaseId = "";
    public List<StockBaseBound> BaseBounds = new List<StockBaseBound>();
    public List<(int x, int y)> Targeted = new List<(int, int)>();
    public List<(string item, int x, int y)> TargetedTakes = new List<(string, int, int)>();
}

public readonly struct TeamRenderResult
{
    public static readonly TeamRenderResult None = default;

    public readonly string Json;
    public readonly ICollection<string> ShownIds;
    public readonly ICollection<string> MemberNames;
    public readonly ICollection<string> CoopShown;
    public readonly bool Succeeded;

    public bool IncludeTeamShownChests => !Succeeded;

    public TeamRenderResult(string json, ICollection<string> shownIds, ICollection<string> memberNames, bool succeeded)
        : this(json, shownIds, memberNames, succeeded, null) { }

    public TeamRenderResult(string json, ICollection<string> shownIds, ICollection<string> memberNames,
        bool succeeded, ICollection<string> coopShown)
    {
        Json = json;
        ShownIds = shownIds;
        MemberNames = memberNames;
        CoopShown = coopShown;
        Succeeded = succeeded;
    }
}

public static class AIReportStock
{
    public const int SideV = 2;

    public static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int first = -1;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch == '\\' || ch == '"' || ch < ' ') { first = i; break; }
        }
        if (first < 0) return s;
        var sb = new StringBuilder(s.Length + 8);
        if (first > 0) sb.Append(s, 0, first);
        for (int i = first; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch == '\\') sb.Append("\\\\");
            else if (ch == '"') sb.Append("\\\"");
            else if (ch < ' ') sb.Append(' ');
            else sb.Append(ch);
        }
        return sb.ToString();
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
        if (!c.Opened || c.OpenedUnix == 0) return head + (c.BossReward ? "처치 보상, 아직 안 열어 봄" : "안을 아직 못 봄");
        string ago = Ago(c.OpenedUnix, nowUnix);
        string when = c.FromTable
            ? AIBaseStock.ContentsWords(ago, c.TableLive, c.TableStale)
            : $"{ago}에 {(c.Reread ? "열지 않고 다시 읽었을 때(근처 레시피 버튼 사용 뒤)" : "열었을 때")}";
        string bossPrefix = c.BossReward ? "처치 보상, " : "";
        return head + $"{bossPrefix}{when} 빈 칸 {c.Free}/{c.Slots}, 든 것 {ItemsText(c.Items)}";
    }

    public static ChestPeerSealFact FindPeerSeal(IList<ChestPeerSealFact> seals, int x, int y)
    {
        if (seals == null) return null;
        for (int i = 0; i < seals.Count; i++)
        {
            var s = seals[i];
            if (s != null && s.X == x && s.Y == y) return s;
        }
        return null;
    }

    public static ChestWay MergeChestWay(ChestWay own, ChestPeerSealFact peer, int myPlannedDamage, bool inBase = false)
    {
        if (own.ToolSeal && own.NeedDamage > 0)
        {
            if (inBase || (myPlannedDamage >= 0 && myPlannedDamage > own.NeedDamage))
                return default;
            return new ChestWay(true, own.AtUnix, own.HasFrom, own.FromX, own.FromY, own.Why, true, own.NeedDamage, myPlannedDamage >= 0 ? myPlannedDamage : own.TestedDamage, own.SealedBy);
        }
        if (!inBase && peer != null && peer.NeedDamage > 0 && (myPlannedDamage < 0 || myPlannedDamage <= peer.NeedDamage))
            return new ChestWay(true, peer.Unix, false, 0, 0, "", true, peer.NeedDamage, myPlannedDamage >= 0 ? myPlannedDamage : peer.TestedDamage, peer.By);
        return own;
    }

    public static string SealTagOf(ChestWay w) => w.ToolSeal && w.NeedDamage > 0 ? $"도구 부족 벽(필요 >{w.NeedDamage})" : "";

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
                string sealedPart = "";
                if (a.SealedCount > 0)
                {
                    string coords = a.SealedCoords != null && a.SealedCoords.Count > 0
                        ? $"({string.Join(", ", a.SealedCoords)}{(a.SealedCount > a.SealedCoords.Count ? " 등" : "")})"
                        : "";
                    sealedPart = $", 도구 부족 막힘 {a.SealedCount}개{coords}";
                }
                lines.Add($"\"{esc($"{AreaText(a.Area, false)} — 열어 본 것 {a.OpenedCount}개{food}{sealedPart}; 상자별 내용은 그 구역에 가서 봄")}\"");
            }
            string jlArea = JustLookedLine(f, esc, includeTeamShown, areaMode: true);
            if (jlArea != null) lines.Add(jlArea);
            return lines;
        }
        foreach (var c in f.Chests)
        {
            if (!ShouldIncludeChestLine(c, includeTeamShown)) continue;
            string line = ChestText(c, f.AsOfUnix) + AIStockWords.ChestNoWayTail(c.Way, f.AsOfUnix);
            lines.Add($"\"{esc(line)}\"");
        }
        string jlChest = JustLookedLine(f, esc, includeTeamShown, areaMode: false);
        if (jlChest != null) lines.Add(jlChest);
        return lines;
    }

    // The chest a look just opened, one line after the others when its own chest line is not among them: at most one.
    static string JustLookedLine(ReportStockFacts f, Func<string, string> esc, bool includeTeamShown, bool areaMode)
    {
        foreach (var c in f.Chests)
        {
            if (c == null || !c.JustLooked) continue;
            if (!areaMode && ShouldIncludeChestLine(c, includeTeamShown)) return null;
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
        string prefPart = "";
        if (b.PlanPrefs != null && b.PlanPrefs.Count > 0)
        {
            var prefs = new List<string>(b.PlanPrefs.Count);
            foreach (var p in b.PlanPrefs)
                if (p != null && !string.IsNullOrEmpty(p.Id) && !string.IsNullOrEmpty(p.Text))
                    prefs.Add($"{{\"id\":\"{esc(p.Id)}\",\"text\":\"{esc(p.Text)}\"}}");
            if (prefs.Count > 0) prefPart = $",\"plan_prefs\":[{string.Join(",", prefs)}]";
        }
        return $"\"base\":{{\"where\":\"{esc(where)}\",\"distance\":{b.Distance.ToString(CultureInfo.InvariantCulture)}{outPart}{AIBaseAreaReport.FieldsOf(b.Area, esc)}{prefPart}}}";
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

    public const int CoopBudgetChars = 1000;

    // Renders state.world.team.coop array with a separate budget (up to 4 items, ~1000 chars). Returns null when empty.
    public static string RenderCoopArrayJson(
        IList<CoopView> coop,
        Func<string, string> esc,
        int maxItems = CoopParams.MaxSnapshotItems,
        int maxChars = CoopBudgetChars)
        => RenderCoopWithIds(coop, esc, maxItems, maxChars).Json;

    internal static (string Json, List<string> Ids) RenderCoopWithIds(
        IList<CoopView> coop, Func<string, string> esc,
        int maxItems = CoopParams.MaxSnapshotItems, int maxChars = CoopBudgetChars)
    {
        if (coop == null || coop.Count == 0 || maxItems <= 0) return default;
        var shown = new List<string>();
        string E(string s) => esc == null ? Esc(s) : esc(s ?? "");
        var entries = new List<string>(Math.Min(maxItems, coop.Count));
        int totalChars = 2; // "[]"
        for (int i = 0; i < coop.Count && entries.Count < maxItems; i++)
        {
            var v = coop[i];
            if (v == null) continue;
            string itemJson = RenderCoopItemJson(v, E);
            int addChars = itemJson.Length + (entries.Count > 0 ? 1 : 0);
            if (entries.Count > 0 && maxChars > 0 && totalChars + addChars > maxChars)
            {
                if (v.Progress?.Count > 0)
                {
                    // Only full rows settle notices. A second assignment can still be identified.
                    string summary = RenderCoopItemJson(v, E, summaryOnly: true);
                    if (totalChars + 1 + summary.Length <= maxChars)
                    {
                        entries.Add(summary);
                        totalChars += 1 + summary.Length;
                    }
                }
                continue;
            }
            entries.Add(itemJson);
            shown.Add(v.Id);
            totalChars += addChars;
        }
        return (entries.Count == 0 ? null : "[" + string.Join(",", entries) + "]", shown);
    }

    private static string RenderCoopItemJson(CoopView v, Func<string, string> E, bool summaryOnly = false)
    {
        var sb = new StringBuilder();
        void Names(string key, List<string> values)
        {
            sb.Append(",\"").Append(key).Append("\":[");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(E(values[i])).Append('"');
            }
            sb.Append(']');
        }
        sb.Append("{\"id\":\"").Append(E(v.Id)).Append('"');
        sb.Append(",\"kind\":\"").Append(E(v.Kind)).Append('"');
        sb.Append(",\"state\":\"").Append(E(v.State)).Append('"');
        sb.Append(",\"by\":\"").Append(E(v.ByName)).Append('"');
        sb.Append(",\"what\":\"").Append(E(v.What)).Append('"');
        if (summaryOnly)
            return sb.Append(",\"role\":\"").Append(E(v.Role)).Append("\",\"summary\":true}").ToString();
        if (!string.IsNullOrEmpty(v.Where)) sb.Append(",\"where\":\"").Append(E(v.Where)).Append('"');
        if (!string.IsNullOrEmpty(v.Item)) sb.Append(",\"item\":\"").Append(E(v.Item)).Append('"');
        if (v.Count > 0) sb.Append(",\"count\":").Append(v.Count);
        if (v.Kind == "help" && !string.IsNullOrEmpty(v.Item))
            sb.Append(",\"delivered\":").Append(v.DeliveredCount);
        if (v.Need > 0) sb.Append(",\"need\":").Append(v.Need);
        if (v.ToNames?.Count > 0) Names("to", v.ToNames);
        if (v.Partners?.Count > 0) Names("partners", v.Partners);
        if (!string.IsNullOrEmpty(v.Role)) sb.Append(",\"role\":\"").Append(E(v.Role)).Append('"');
        if (v.Progress?.Count > 0)
        {
            sb.Append(",\"progress\":[");
            for (int i = 0; i < v.Progress.Count; i++)
            {
                var p = v.Progress[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"who\":\"").Append(E(p.Who)).Append('"');
                if (!string.IsNullOrEmpty(p.At)) sb.Append(",\"at\":\"").Append(E(p.At)).Append('"');
                if (p.Dist.HasValue) sb.Append(",\"dist\":").Append(p.Dist.Value);
                if (!string.IsNullOrEmpty(p.Now)) sb.Append(",\"now\":\"").Append(E(p.Now)).Append('"');
                if (p.Next != null) Names("next", p.Next);
                if (!string.IsNullOrEmpty(p.Wait)) sb.Append(",\"wait\":\"").Append(E(p.Wait)).Append('"');
                if (p.Blocked) sb.Append(",\"blocked\":true");
                if (p.MoreSteps) sb.Append(",\"more\":true");
                sb.Append('}');
            }
            sb.Append(']');
        }
        if (v.Responses != null && v.Responses.Count > 0)
        {
            sb.Append(",\"responses\":[");
            for (int i = 0; i < v.Responses.Count; i++)
            {
                var r = v.Responses[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"who\":\"").Append(E(r.WhoName)).Append("\",\"state\":\"").Append(E(r.State)).Append('"');
                if (!string.IsNullOrEmpty(r.Note)) sb.Append(",\"note\":\"").Append(E(r.Note)).Append('"');
                if (r.Rounds > 0) sb.Append(",\"rounds\":").Append(r.Rounds);
                sb.Append('}');
            }
            sb.Append(']');
        }
        sb.Append(",\"ago_s\":").Append(Math.Max(0, v.AgeSeconds));
        if (!string.IsNullOrEmpty(v.CloseReason)) sb.Append(",\"close_reason\":\"").Append(E(v.CloseReason)).Append('"');
        sb.Append('}');
        return sb.ToString();
    }

    // Renders team JSON and derives local mutual-exclusion sets only when team rendering succeeds.
    // On failure or absent team, returns TeamRenderResult.None so outside-team paths recover without mutating Gather history or outside_lines.
    public static TeamRenderResult RenderTeam(ReportStockFacts f, Func<string, string> esc, out Exception error)
    {
        error = null;
        var t = f?.Team;
        if (t == null) return TeamRenderResult.None;
        try
        {
            var (json, coopShown) = AIShareBoard.RenderTeamWithIds(t, esc);
            if (string.IsNullOrEmpty(json)) return TeamRenderResult.None;
            return new TeamRenderResult(json, AIShareBoard.ShownIdsOf(t), AIShareBoard.ShownMemberNames(t),
                succeeded: true, coopShown: coopShown);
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

    // a chest_ids row's desc: "CopperChest[, 처치 보상][, 안 열어 봄]" / "구역 상자 n개" / "본 기지 (x,y) d칸"
    public static string ChestIdDesc(StockChestIdRow r)
    {
        if (r == null) return "";
        if (r.Kind == StockChestIdKind.Area) return $"구역 상자 {r.AreaCount}개";
        if (r.Kind == StockChestIdKind.Base) return AIBasePick.Desc(r.Main, r.X, r.Y, r.Dist);
        string desc = r.ObjectId + (r.BossReward ? ", 처치 보상" : "") + (!r.Opened ? ", 안 열어 봄" : "");
        if (!string.IsNullOrEmpty(r.SealTag)) desc += ", " + r.SealTag;
        return desc;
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
                parts.Add(WornPiece(s));
            }
        return "착용: " + (parts.Count > 0 ? string.Join(", ", parts) : "없음");
    }

    // "head[42]=CopperHelm(변형 0, …, 개수 1)"
    public static string WornPiece(StockWornSlotFact s)
    {
        string st = WornState(s);
        return $"{s.Name}[{s.Slot}]={s.Item}(변형 {s.Variation}, {(st == null ? "" : st + ", ")}개수 {s.Count})";
    }

    public static string EmptyGearText(IList<string> empty)
        => empty != null && empty.Count > 0 ? " · 빈 칸: " + string.Join(", ", empty) : "";

    public static string EquipmentText(StockInventoryFacts inv)
        => inv == null ? "" : WornText(inv.Worn) + EmptyGearText(inv.EmptyGearSlots) + (inv.EquipmentTail ?? "");

    // a places chest line: "chest:… 공용 상자|처치 보상 상자, 3칸[, 기지 안][, 아직 안 열어 봄][, 2분 전에 봄]"
    public static string PlaceChestText(StockPlaceChestRow r, long nowUnix)
    {
        if (r == null) return "";
        float dist = r.Dist;
        if (r.IsChestArea) return $"{r.Key} 공용 상자, {dist:F0}칸 — {r.AreaId} 구역의 상자 {r.AreaCount}개 중 가장 가까운 것{(r.InMain ? ", 기지 안" : "")}";
        string label = r.BossReward ? "처치 보상 상자" : "공용 상자";
        string unopened = r.BossReward && !r.Opened ? ", 아직 안 열어 봄" : "";
        string ago = r.SeenUnix > 0 ? $", {Ago(r.SeenUnix, nowUnix)}에 봄" : "";
        string seal = !string.IsNullOrEmpty(r.SealTag) ? ", " + r.SealTag : "";
        return $"{r.Key} {label}, {dist:F0}칸{(r.InMain ? ", 기지 안" : "")}{unopened}{ago}{seal}";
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

    // Single inclusion predicate shared by ChestLines and RenderedChestSideIndices.
    public static bool ShouldIncludeChestLine(StockChestRow c, bool includeTeamShown)
    {
        if (c == null) return false;
        if (!string.IsNullOrEmpty(c.BaseId)) return includeTeamShown || !c.ShownInTeam;
        return c.OutsideActive;
    }

    // Returns true when a chest row is eligible for state.world.places before area splitting.
    public static bool ShouldIncludePlaceChest(StockChestRow c)
        => c != null && !c.ShownInTeam && (string.IsNullOrEmpty(c.BaseId) ? c.OutsideActive : true);

    // Filters individual chest candidates for inventory_actions.chest_ids before area splitting.
    public static List<StockChestRow> FilterChestIdCandidates(IList<StockChestRow> chests, IList<StockPart> scopes)
    {
        var baseUnseenKeys = new HashSet<string>(StringComparer.Ordinal);
        if (scopes != null)
        {
            for (int i = 0; i < scopes.Count; i++)
            {
                var p = scopes[i];
                if (p == null || string.IsNullOrEmpty(p.Scope) || !p.Scope.StartsWith("base:", StringComparison.Ordinal)) continue;
                for (int j = 0; j < p.Unseen.Count && j < AIStockScope.UnseenShown; j++)
                    if (p.Unseen[j] != null && !string.IsNullOrEmpty(p.Unseen[j].Key)) baseUnseenKeys.Add(p.Unseen[j].Key);
            }
        }
        var res = new List<StockChestRow>();
        if (chests == null) return res;
        for (int i = 0; i < chests.Count; i++)
        {
            var c = chests[i];
            if (c == null) continue;
            bool keep = string.IsNullOrEmpty(c.BaseId)
                ? c.OutsideActive
                : (c.Way.NoWay || c.JustLooked || c.GoalTargeted || baseUnseenKeys.Contains(c.Key));
            if (keep) res.Add(c);
        }
        return res;
    }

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
        => BridgeJsonCore(f, includeTeamShown: false);

    public static string BridgeJson(ReportStockFacts f, bool includeTeamShown)
        => BridgeJsonCore(f, includeTeamShown: includeTeamShown);

    private static string BridgeJsonCore(ReportStockFacts f, bool includeTeamShown)
    {
        if (f == null) return "{\"v\":2,\"scopes\":{},\"outside_lines\":[],\"stations\":[],\"chests\":[]}";
        RenderedChestSideIndices(f, includeTeamShown, out var computedOutside, out var chestNoWay);
        IList<StockOutsideLine> outsideLines = !includeTeamShown && f.OutsideLines != null && f.OutsideLines.Count > 0
            ? (IList<StockOutsideLine>)f.OutsideLines
            : computedOutside;

        var sb = new StringBuilder(4096);
        sb.Append("{\"v\":").Append(SideV.ToString(CultureInfo.InvariantCulture)).Append(",\"scopes\":{");
        bool first = true;
        if (f.Scopes != null)
        {
            foreach (var p in f.Scopes)
            {
                if (p == null) continue;
                if (!first) sb.Append(',');
                first = false;
                AppendStr(sb, p.Scope);
                sb.Append(":{\"label\":");
                AppendStr(sb, p.Label);
                sb.Append(",\"summed\":").Append(p.Summed.ToString(CultureInfo.InvariantCulture));
                if (p.Scope.StartsWith("base:", StringComparison.Ordinal)) sb.Append(",\"stale\":").Append(p.Stale ? "true" : "false");
                sb.Append(",\"items\":");
                AppendItemsJson(sb, p.Items);
                sb.Append(",\"unseen\":[");
                for (int i = 0; i < p.Unseen.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"at\":[").Append(p.Unseen[i].X.ToString(CultureInfo.InvariantCulture))
                      .Append(',').Append(p.Unseen[i].Y.ToString(CultureInfo.InvariantCulture))
                      .Append("],\"base\":");
                    AppendStr(sb, p.Unseen[i].BaseId);
                    sb.Append('}');
                }
                sb.Append("],\"noway\":[");
                for (int i = 0; i < p.NoWay.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"at\":[").Append(p.NoWay[i].X.ToString(CultureInfo.InvariantCulture))
                      .Append(',').Append(p.NoWay[i].Y.ToString(CultureInfo.InvariantCulture))
                      .Append("],\"items\":");
                    AppendItemsJson(sb, p.NoWay[i].Items);
                    sb.Append('}');
                }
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
                sb.Append("{\"at\":[").Append(o.X.ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(o.Y.ToString(CultureInfo.InvariantCulture))
                  .Append("],\"line\":").Append(o.Line.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"items\":");
                AppendItemsJson(sb, o.Items);
                sb.Append('}');
            }
        }
        sb.Append("],\"stations\":[");
        if (f.Stations != null)
        {
            for (int i = 0; i < f.Stations.Count; i++)
            {
                var s = f.Stations[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"key\":");
                AppendStr(sb, s.Key);
                sb.Append(",\"kind\":");
                AppendStr(sb, s.Kind);
                sb.Append(",\"id\":");
                AppendStr(sb, s.Id);
                sb.Append(",\"x\":").Append(s.X.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"y\":").Append(s.Y.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"in_view\":").Append(s.InView ? "true" : "false").Append('}');
            }
        }
        sb.Append("],\"chests\":[");
        if (f.Chests != null)
        {
            for (int i = 0; i < f.Chests.Count; i++)
            {
                var c = f.Chests[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"key\":");
                AppendStr(sb, c.Key);
                sb.Append(",\"id\":");
                AppendStr(sb, c.Id);
                sb.Append(",\"x\":").Append(c.X.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"y\":").Append(c.Y.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"base\":");
                AppendStr(sb, c.BaseId);
                sb.Append(",\"opened\":").Append(c.Opened ? "true" : "false")
                  .Append(",\"free\":").Append(c.Free.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"slots\":").Append(c.Slots.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"opened_unix\":").Append(c.OpenedUnix.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"noway\":").Append(c.Way.NoWay ? "true" : "false")
                  .Append(",\"from_table\":").Append(c.FromTable ? "true" : "false")
                  .Append(",\"table_live\":").Append(c.TableLive ? "true" : "false")
                  .Append(",\"table_stale\":").Append(c.TableStale ? "true" : "false")
                  .Append(",\"prompt_visible\":").Append(c.PromptVisible ? "true" : "false")
                  .Append(",\"role\":");
                AppendRoleJson(sb, c.Role);
                if (c.BossReward) sb.Append(",\"boss_reward\":true");
                if ((!string.IsNullOrEmpty(c.BaseId) || c.GoalTargeted) && c.Opened)
                {
                    sb.Append(",\"items\":");
                    AppendItemsJson(sb, c.Items);
                }
                sb.Append('}');
            }
        }
        sb.Append(']');
        var baseNoWay = new List<(int x, int y)>();
        var baseNoWaySeen = new HashSet<(int, int)>();
        if (!includeTeamShown && f.Team?.KeptBaseRows != null)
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
        sb.Append(",\"standing\":");
        AppendStr(sb, f.StandingBaseId ?? "");
        if (!includeTeamShown && f.Team?.KeptBaseRows != null)
        {
            int headOffset = f.Team.HeadLines?.Count ?? 0;
            var baseLines = new List<(string baseId, int line, string head, string tail)>();
            for (int i = 0; i < f.Team.KeptBaseRows.Count; i++)
            {
                var row = f.Team.KeptBaseRows[i];
                if (row == null || !row.Chest || row.NoWay) continue;
                baseLines.Add((row.BaseId ?? "", headOffset + i, AIShareBoard.BaseChestHead(row), AIShareBoard.BaseChestTail(row)));
            }
            if (baseLines.Count > 0)
            {
                sb.Append(",\"base_lines\":[");
                for (int i = 0; i < baseLines.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var bl = baseLines[i];
                    sb.Append("{\"base\":");
                    AppendStr(sb, bl.baseId);
                    sb.Append(",\"line\":").Append(bl.line.ToString(CultureInfo.InvariantCulture))
                      .Append(",\"head\":");
                    AppendStr(sb, bl.head);
                    sb.Append(",\"tail\":");
                    AppendStr(sb, bl.tail);
                    sb.Append('}');
                }
                sb.Append(']');
            }
        }
        if (f.BaseBounds != null && f.BaseBounds.Count > 0)
        {
            sb.Append(",\"base_bounds\":[");
            for (int i = 0; i < f.BaseBounds.Count; i++)
            {
                var bb = f.BaseBounds[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":");
                AppendStr(sb, bb?.Id ?? "");
                sb.Append(",\"x\":").Append((bb?.X ?? 0).ToString(CultureInfo.InvariantCulture))
                  .Append(",\"y\":").Append((bb?.Y ?? 0).ToString(CultureInfo.InvariantCulture))
                  .Append(",\"r\":").Append((bb?.R ?? 0).ToString(CultureInfo.InvariantCulture))
                  .Append(",\"boxes\":[");
                if (bb?.Boxes != null)
                {
                    for (int j = 0; j < bb.Boxes.Count; j++)
                    {
                        if (j > 0) sb.Append(',');
                        var bx = bb.Boxes[j];
                        sb.Append('[').Append(bx.x1.ToString(CultureInfo.InvariantCulture))
                          .Append(',').Append(bx.y1.ToString(CultureInfo.InvariantCulture))
                          .Append(',').Append(bx.x2.ToString(CultureInfo.InvariantCulture))
                          .Append(',').Append(bx.y2.ToString(CultureInfo.InvariantCulture)).Append(']');
                    }
                }
                sb.Append("]}");
            }
            sb.Append(']');
        }
        if (f.Targeted != null && f.Targeted.Count > 0)
        {
            sb.Append(",\"targeted\":[");
            for (int i = 0; i < f.Targeted.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(f.Targeted[i].x.ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(f.Targeted[i].y.ToString(CultureInfo.InvariantCulture)).Append(']');
            }
            sb.Append(']');
        }
        if (f.TargetedTakes != null && f.TargetedTakes.Count > 0)
        {
            sb.Append(",\"targeted_takes\":[");
            for (int i = 0; i < f.TargetedTakes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var tt = f.TargetedTakes[i];
                sb.Append("{\"item\":");
                AppendStr(sb, tt.item);
                sb.Append(",\"x\":").Append(tt.x.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"y\":").Append(tt.y.ToString(CultureInfo.InvariantCulture))
                  .Append('}');
            }
            sb.Append(']');
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string GroupWireName(int g)
    {
        switch (g)
        {
            case ChestGroup.Mineral: return "mineral";
            case ChestGroup.Block: return "block";
            case ChestGroup.Material: return "material";
            case ChestGroup.Food: return "food";
            case ChestGroup.Gear: return "gear";
            case ChestGroup.Placeable: return "placeable";
            default: return "";
        }
    }

    private static void AppendRoleJson(StringBuilder sb, ChestRoleFact role)
    {
        if (role == null || role.Kind == ChestRoleKind.None || role.Kind == ChestRoleKind.Spare)
        {
            sb.Append("{\"kind\":\"none\",\"groups\":[],\"tag\":\"\"}");
            return;
        }
        if (role.Kind == ChestRoleKind.Keep)
        {
            sb.Append("{\"kind\":\"keep\",\"groups\":[],\"tag\":");
            AppendStr(sb, role.Text);
            sb.Append('}');
            return;
        }
        if (role.Kind == ChestRoleKind.Unused)
        {
            sb.Append("{\"kind\":\"unused\",\"groups\":[],\"tag\":");
            AppendStr(sb, role.Text);
            sb.Append('}');
            return;
        }
        sb.Append("{\"kind\":\"groups\",\"groups\":[");
        bool first = true;
        if (role.GroupList != null)
        {
            for (int i = 0; i < role.GroupList.Count; i++)
            {
                string name = GroupWireName(role.GroupList[i]);
                if (name.Length == 0) continue;
                if (!first) sb.Append(',');
                first = false;
                AppendStr(sb, name);
            }
        }
        sb.Append("],\"tag\":");
        AppendStr(sb, role.Text);
        sb.Append('}');
    }

    private static void AppendItemsJson(StringBuilder sb, IDictionary<string, int> items)
    {
        sb.Append('{');
        if (items != null && items.Count > 0)
        {
            var keys = new List<string>(items.Count);
            foreach (var kv in items) if (kv.Value > 0) keys.Add(kv.Key);
            if (keys.Count > 0)
            {
                keys.Sort(string.CompareOrdinal);
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendStr(sb, keys[i]);
                    sb.Append(':').Append(items[keys[i]].ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        sb.Append('}');
    }

    private static void AppendStr(StringBuilder sb, string s)
    {
        sb.Append('"');
        if (!string.IsNullOrEmpty(s))
        {
            int first = -1;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '"' || ch == '\\' || ch < 0x20) { first = i; break; }
            }
            if (first < 0)
            {
                sb.Append(s);
            }
            else
            {
                if (first > 0) sb.Append(s, 0, first);
                for (int i = first; i < s.Length; i++)
                {
                    char ch = s[i];
                    if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                    else if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                }
            }
        }
        sb.Append('"');
    }
}
