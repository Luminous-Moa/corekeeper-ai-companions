// 기지 공용 상자 분류 정리 K6 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 6장 · 7-2 K6 · 8-1 39 ~ 41, 검수 review-k6): what the LLM
// sees of the roles — Unity-free (core-tests SORT-K6). The game side (AIShare.ChestReport.cs) builds a ChestTeamView only while chestsort is
// active, the main base is Full, its table Live and its roles made (the same condition as K5's roled picks); off the view is null and
// team.base is byte for byte as before (AIShareBoard.BuildTeam takes the old path).
//   - one head line: how full the main base's chests are — "본 기지 상자 16개: 288칸 중 247칸 참(86%) · 빈칸 41([안 씀] 30 포함) · 통째로 빈 상자 1개 ·
//     못 본 상자 1개" (a part that is 0 is left out), of the chests the main base's own chest line counts in its '남은 칸' (Apply: the no-way
//     chests of that report are in neither), then the host words only when this report's events have a '호스트 요청' chest event line
//   - the chest tags: "[광물] chest:…" ahead of a role chest's part of the main base's table row ([광물2], a bundle [광물·블록·재료], [뺌]);
//     a spare has none
// The head line comes before every base line; its chars are taken off the base budget before FitTeam (검수 L2: measured, 8장 of impl-k6).
using System;
using System.Collections.Generic;
using System.Text;

// How full the main base's chests are. A chest not seen is counted in Chests and Unseen only (its slots are not known).
public sealed class ChestFill
{
    public int Chests, Unseen;
    public int Slots, Free;         // of the chests seen
    public int UnusedFree;          // the part of Free in [안 씀] chests
    public int Empty;               // seen and holding nothing, [안 씀] · [뺌] left out
    public int UnusedGear, UnusedGearElsewhere;   // the pieces recorded 안씀: in [안 씀] chests, in the others ([뺌] left out)

    // unusedGear: chest key → its pieces recorded 안씀 (null: not counted)
    public static ChestFill Of(IEnumerable<BoardChest> chests, ChestRoleTable t, IReadOnlyDictionary<string, int> unusedGear = null)
    {
        var f = new ChestFill();
        if (chests != null) foreach (var c in chests)
            {
                if (c == null) continue;
                f.Chests++;
                int gear = unusedGear != null && unusedGear.TryGetValue(c.Key, out int g) ? g : 0;
                if (t != null && t.IsUnused(c.Key)) f.UnusedGear += gear; else if (t == null || !t.Keep(c.Key)) f.UnusedGearElsewhere += gear;
                if (!c.Opened) { f.Unseen++; continue; }
                int free = Math.Max(0, c.Free);
                f.Slots += c.Slots; f.Free += free;
                if (t != null && t.IsUnused(c.Key)) f.UnusedFree += free;
                bool empty = true; foreach (var kv in c.Items) if (kv.Value > 0) { empty = false; break; }
                if (empty && !(t != null && t.Keep(c.Key))) f.Empty++;
            }
        return f;
    }

    public string Text
    {
        get
        {
            var sb = new StringBuilder("본 기지 상자 ").Append(Chests).Append("개");
            if (Slots > 0)
            {
                int used = Slots - Free;
                sb.Append(": ").Append(Slots).Append("칸 중 ").Append(used).Append("칸 참(").Append((int)Math.Round(100.0 * used / Slots, MidpointRounding.AwayFromZero)).Append("%)");
            }
            if (Free > 0) sb.Append(" · 빈칸 ").Append(Free).Append(UnusedFree > 0 ? $"([안 씀] {UnusedFree} 포함)" : "");
            if (UnusedGear + UnusedGearElsewhere > 0)
                sb.Append(" · 안 씀 장비 ").Append(UnusedGear + UnusedGearElsewhere).Append("개(")
                    .Append(UnusedGearElsewhere == 0 ? "모두 [안 씀]" : UnusedGear == 0 ? "모두 다른 상자" : $"[안 씀] {UnusedGear} · 다른 상자 {UnusedGearElsewhere}").Append(")");
            if (Empty > 0) sb.Append(" · 통째로 빈 상자 ").Append(Empty).Append("개");
            if (Unseen > 0) sb.Append(" · 못 본 상자 ").Append(Unseen).Append("개");
            return sb.ToString();
        }
    }
}

public sealed class ChestTeamView
{
    public Dictionary<string, string> Tags = new Dictionary<string, string>(StringComparer.Ordinal);   // chest key → "[광물]"
    public ChestRoleTable Roles;    // null: only the host words (the roles are not made or the table is not Live)
    public bool HostEvent;          // this report's events have a host request's chest line (N5)
    public bool RouteOn = true;     // the build routes the stores (K5): '(지목 무시)' is true
    public bool Unused;             // 안 쓰는 물건 정리 X3 (결정 Q8): unused active and a [안 씀] chest here
    public Dictionary<string, int> UnusedGear;   // chest key → its pieces recorded 안씀 (null: not counted)
}

// the team.base head row of the main base's chests: how full they are (null: not counted) and whether this report has a host request's
// chest change
public sealed class TeamChestHeadFact
{
    public ChestFill Fill;
    public bool HostEvent;
}

public static partial class AIChestReport
{
    // a chest's tag: its role label ([광물], [광물2], [광물·블록·재료], [뺌]); "" for a spare or a chest the roles do not know
    public static string Tag(ChestRoleTable t, string key) => TagRole(t, key).Text;
    // the same as a value: None for a spare or a chest the roles do not know
    public static ChestRoleFact TagRole(ChestRoleTable t, string key)
    {
        if (t == null || key == null || t.Get(key) == null) return ChestRoleFact.None;
        var r = t.RoleOf(key);
        return r.Kind == ChestRoleKind.Spare ? ChestRoleFact.None : r;
    }
    public static Dictionary<string, string> Tags(IList<SortChest> rows, ChestRoleTable t)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rows == null || t == null) return d;
        foreach (var c in rows) { if (c == null) continue; string g = Tag(t, c.Key); if (g != "") d[c.Key] = g; }
        return d;
    }

    // the view of the main base's roles (null: nothing to say — the team field as before)
    public static ChestTeamView View(IList<SortChest> rows, ChestRoleTable t, bool hostEvent, bool routeOn = true)
    {
        if (rows == null || t == null || !t.Assigned || !t.Roled) return null;
        bool unused = false; foreach (var c in rows) if (c != null && t.IsUnused(c.Key)) { unused = true; break; }
        return new ChestTeamView { Tags = Tags(rows, t), Roles = t, HostEvent = hostEvent, RouteOn = routeOn, Unused = unused };
    }

    // Head line of team.base: how full the main base's chests are, and the host-request change signal.
    public static string HeadText(TeamChestHeadFact h)
    {
        if (h == null) return "";
        if (h.Fill == null) return h.HostEvent ? "본 기지 상자: 호스트 요청 변경 있음" : "";
        return h.HostEvent ? h.Fill.Text + " · 호스트 요청 변경 있음" : h.Fill.Text;
    }

    // Applies main-base role tags to NoWay chest rows and returns the team.base head rows. The fill is of the chests the main base's chest row
    // counts (its Items: AIShareBoard.BaseRows leaves the no-way ones to rows of their own), read from the same board.
    public static List<TeamChestHeadFact> Apply(List<TeamBaseRow> rows, ChestTeamView v, IReadOnlyDictionary<string, BoardChest> board)
    {
        var head = new List<TeamChestHeadFact>();
        if (v == null || rows == null) return head;
        var counted = new List<BoardChest>();
        foreach (var r in rows)
        {
            if (r == null || !r.Chest || r.Outpost) continue;
            if (r.NoWay) foreach (var it in r.Items) it.Tag = v.Tags.TryGetValue(it.Key, out var tag) ? tag : "";
            else foreach (var it in r.Items) if (board.TryGetValue(it.Key, out var c)) counted.Add(c);
        }
        var h = new TeamChestHeadFact { Fill = v.Roles != null && counted.Count > 0 ? ChestFill.Of(counted, v.Roles, v.UnusedGear) : null, HostEvent = v.HostEvent };
        if (HeadText(h) != "") head.Add(h);
        return head;
    }
}
