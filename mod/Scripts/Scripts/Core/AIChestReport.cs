// 기지 공용 상자 분류 정리 K6 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 6장 · 7-2 K6 · 8-1 39 ~ 41, 검수 review-k6): what the LLM
// sees of the roles — Unity-free (core-tests SORT-K6). The game side (AIShare.ChestReport.cs) builds a ChestTeamView only while chestsort is
// active, the main base is Full, its table Live and its roles made (the same condition as K5's roled picks); off the view is null and
// team.base is byte for byte as before (AIShareBoard.BuildTeam takes the old path).
//   - one head line (AIChestSort.RuleLine): the rule, always '본 기지', then the main base's chest counts "빈 상자 8[ / 못 본 상자
//     n]", then the host words only when this report's events have a '호스트 요청' chest event line
//   - the chest tags: "[광물] chest:…" ahead of a role chest's part of the main base's table row ([광물2], a bundle [광물·블록·재료], [뺌]);
//     a spare has none
// The head line comes before every base line; its chars are taken off the base budget before FitTeam (검수 L2: measured, 8장 of impl-k6).
using System;
using System.Collections.Generic;
using System.Text;

public sealed class ChestTeamView
{
    public Dictionary<string, string> Tags = new Dictionary<string, string>(StringComparer.Ordinal);   // chest key → "[광물]"
    public bool Counted;            // the main base's chests were counted (View): Empty · Unseen below
    public int Empty, Unseen;       // opened and empty / not seen (not keep)
    public string Counts => Counted ? AIChestReport.CountsText(Empty, Unseen) : "";   // "빈 상자 8" / "빈 상자 8 / 못 본 상자 1"
    public bool HostEvent;          // this report's events have a host request's chest line (N5)
    public bool RouteOn = true;     // the build routes the stores (K5): '(지목 무시)' is true
    public bool Unused;             // 안 쓰는 물건 정리 X3 (결정 Q8): unused active and a [안 씀] chest here — the rule line tells what it is
}

// the team.base head row of the main base's chests: the counts when counted (empty, not seen) and whether this report has a host
// request's chest change
public sealed class TeamChestHeadFact
{
    public bool Counted;
    public int Empty, Unseen;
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

    // 검수 L1: the main base's chest counts — opened, empty, not keep; not seen (not keep)
    public static string Counts(IList<SortChest> rows, ChestRoleTable t)
    {
        if (rows == null) return "";
        CountOf(rows, t, out int empty, out int unseen);
        return CountsText(empty, unseen);
    }
    public static void CountOf(IList<SortChest> rows, ChestRoleTable t, out int empty, out int unseen)
    {
        empty = 0; unseen = 0;
        if (rows == null) return;
        foreach (var c in rows) { if (c == null || t != null && t.Keep(c.Key)) continue; if (c.Empty) empty++; if (!c.Opened) unseen++; }
    }
    public static string CountsText(int empty, int unseen)
    {
        var sb = new StringBuilder("빈 상자 ").Append(empty);
        if (unseen > 0) sb.Append(" / 못 본 상자 ").Append(unseen);
        return sb.ToString();
    }

    // the view of the main base's roles (null: nothing to say — the team field as before)
    public static ChestTeamView View(IList<SortChest> rows, ChestRoleTable t, bool hostEvent, bool routeOn = true)
    {
        if (rows == null || t == null || !t.Assigned || !t.Roled) return null;
        bool unused = false; foreach (var c in rows) if (c != null && t.IsUnused(c.Key)) { unused = true; break; }
        CountOf(rows, t, out int empty, out int unseen);
        return new ChestTeamView { Tags = Tags(rows, t), Counted = true, Empty = empty, Unseen = unseen, HostEvent = hostEvent, RouteOn = routeOn, Unused = unused };
    }

    // Head line of team.base: empty/unseen chest counts and host-request change signal only.
    public static string Head(ChestTeamView v) => v == null ? "" : HeadText(HeadOf(v));
    public static TeamChestHeadFact HeadOf(ChestTeamView v) => v == null ? null : new TeamChestHeadFact { Counted = v.Counted, Empty = v.Empty, Unseen = v.Unseen, HostEvent = v.HostEvent };
    public static string HeadText(TeamChestHeadFact h)
    {
        if (h == null) return "";
        if (!h.Counted && !h.HostEvent) return "";
        if (!h.Counted) return "본 기지 상자: 호스트 요청 변경 있음";
        string counts = CountsText(h.Empty, h.Unseen);
        return h.HostEvent ? $"본 기지 상자: {counts} · 호스트 요청 변경 있음" : $"본 기지 상자: {counts}";
    }

    // Applies main-base role tags and returns the team.base head rows (the main base chests' counts; none when it says nothing).
    public static List<TeamChestHeadFact> Apply(List<TeamBaseRow> rows, ChestTeamView v)
    {
        var head = new List<TeamChestHeadFact>();
        if (v == null || rows == null) return head;
        foreach (var r in rows)
        {
            if (r == null || !r.Chest || r.Outpost || !r.Table) continue;
            foreach (var it in r.Items) it.Tag = v.Tags.TryGetValue(it.Key, out var tag) ? tag : "";
        }
        var h = HeadOf(v);
        if (HeadText(h) != "") head.Add(h);
        return head;
    }
}
