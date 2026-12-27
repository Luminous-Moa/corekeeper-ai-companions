// 상자분류정리 K6 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 6장 · 7-2 K6): the game side of 'what the LLM sees' — the facts
// (the main base's table rows and roles, as K5's roled picks read them: RoledOn) put to Core AIChestReport. Off (AITestSwitches.ChestSortActive
// false) nothing is read and nothing changes: Board.Sort stays null (team.base as before) and the chest line's role word is "".
//   ChestSortTeamPrep  before each report's team field (AIPlanReport): the view of the main base (the head line of how full its chests are, the
//                      chest tags; 검수 review-k6 L1: no roles line) — only
//                      when it is Full, its table Live and its roles made; the host words from this report's events (N5)
//   ChestRoleWord      재검수 C'6: the on-site chest line's role word (AIBase.ChestText), "[광물] " — the same condition, from the copy K5 keeps
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    public static void ChestSortTeamPrep(World server, bool hostEvent)
    {
        if (!AITestSwitches.ChestSortActive) { if (Board.Sort != null) Board.Sort = null; return; }
        Board.Sort = null;
        try
        {
            bool any = false; ShareBase main = default; foreach (var b in SharedBases()) if (b.Main) { main = b; any = true; break; }
            if (!any || !RoledOn(server, main, out var rows, out var roles, fresh: true))
            {
                if (hostEvent) Board.Sort = new ChestTeamView { HostEvent = true };
                return;
            }
            Board.Sort = AIChestReport.View(rows, roles, hostEvent);
            if (Board.Sort != null) Board.Sort.UnusedGear = AIPlanner.UnusedGearByChest();
            if (Board.Sort == null && hostEvent) Board.Sort = new ChestTeamView { HostEvent = true };
        }
        catch (Exception e) { Board.Sort = null; AIPlayerSpikeMod.LogError("chestsort: the report's roles failed (team.base as before)", e); }
    }

    // the role word ahead of an on-site chest line: "[광물] ", "" off / outside the main base / a spare / the roles not made or not Live
    public static string ChestRoleWord(ObjectID kind, int x, int y)
    {
        string tag = ChestRoleOf(kind, x, y).Text;
        return tag == "" ? "" : tag + " ";
    }
    // the same role as a value (None in every case the word is "")
    public static ChestRoleFact ChestRoleOf(ObjectID kind, int x, int y)
    {
        if (!AITestSwitches.ChestSortActive) return ChestRoleFact.None;
        try
        {
            if (!AIChestSortBase.BaseAt(x, y, out var b) || ScopeOfBase(b) != ChestSortScope.Full) return ChestRoleFact.None;
            if (!_roledAt.TryGetValue(b.Id ?? "", out var e) || !e.live || e.roles == null || !e.roles.Assigned) return ChestRoleFact.None;
            string key = AIPlaces.ObjectId("chest", kind.ToString(), x, y);
            if (!e.roles.Roled) return e.roles.IsUnused(key) ? e.roles.RoleOf(key) : ChestRoleFact.None;
            return AIChestReport.TagRole(e.roles, key);
        }
        catch { return ChestRoleFact.None; }
    }
}
