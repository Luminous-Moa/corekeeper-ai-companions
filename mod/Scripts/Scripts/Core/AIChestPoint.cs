// The chest a look / sort_chest goal points at: the where's four forms, the goal's stored where, the step form, and which
// known chest a where names (one chest, or one picked out of an area). Unity-free.
using System;
using System.Collections.Generic;
using System.Globalization;

public enum ChestPointKind { None, Chest, Area, BaseArea }

// One known chest as the pick reads it. Used: the slots holding something (slots - free) as last known; Confirmed: that
// number is the chest now (the chest is in view, or its base table row was read fresh), not an older memory.
public struct ChestPointRow
{
    public int X, Y;
    public bool InMainBase;
    public long OpenedUnix;   // 0: never opened
    public float Dist;
    public int Used;
    public bool Confirmed;
}

public struct ChestPointPick
{
    public bool Found;
    public int X, Y;
    public string Why;   // why no chest is picked ("" when one is)
}

public static class AIChestPointRules
{
    public const string LookWire = "look", SortWire = "sort_chest";
    public const int SortMinUsed = 2;
    // a walk to the chest cut by a fight, a hazard step or a meal starts again; this many cuts in one goal end it blocked
    public const int MaxInterrupts = 5;
    public const string InterruptedWhy = "전투·위험으로 5번 끊김";
    // the report's line of the chest a look just opened stays this long
    public const long JustLookedSeconds = 600;
    public const string JustLookedHead = "방금 열어 본 상자: ";
    public const string LookFormError = "look은 where만 받음(chest:x,y · chest:<ID>@x,y · area:x,y,크기 · base:area:x,y,크기)";
    public const string SortFormError = "sort_chest는 where만 받음(chest:x,y · chest:<ID>@x,y · area:x,y,크기 · base:area:x,y,크기)";

    public static bool IsVerb(GoalKind kind) => kind == GoalKind.Look || kind == GoalKind.SortChest;
    public static bool IsVerbWire(string d) => d == LookWire || d == SortWire;

    // a whole number as the report writes it: no plus sign, no leading zero, no "-0", at most nine digits
    static bool Number(string s, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s) || s.Length > 10) return false;
        return int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)
            && value.ToString(CultureInfo.InvariantCulture) == s && (value < 0 ? s.Length - 1 : s.Length) <= 9;
    }

    static bool Name(string s)
    {
        if (string.IsNullOrEmpty(s) || !(s[0] >= 'A' && s[0] <= 'Z' || s[0] >= 'a' && s[0] <= 'z')) return false;
        foreach (char c in s) if (!(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_')) return false;
        return true;
    }

    // chest:x,y · chest:<ID>@x,y (x, y: the chest's tile) · area:x,y,size · base:area:x,y,size (x, y: the square's least corner);
    // anything else: None
    public static ChestPointKind Parse(string where, out int x, out int y, out int size)
    {
        x = y = size = 0;
        if (where == null) return ChestPointKind.None;
        if (where.StartsWith("chest:", StringComparison.Ordinal))
        {
            string rest = where.Substring(6);
            int at = rest.IndexOf('@');
            if (at >= 0) { if (!Name(rest.Substring(0, at))) return ChestPointKind.None; rest = rest.Substring(at + 1); }
            var p = rest.Split(',');
            return p.Length == 2 && Number(p[0], out x) && Number(p[1], out y) ? ChestPointKind.Chest : ChestPointKind.None;
        }
        bool inBase = where.StartsWith("base:area:", StringComparison.Ordinal);
        if (!inBase && !where.StartsWith("area:", StringComparison.Ordinal)) return ChestPointKind.None;
        var a = where.Substring(inBase ? 10 : 5).Split(',');
        if (a.Length != 3 || !Number(a[0], out x) || !Number(a[1], out y) || !Number(a[2], out size) || size <= 0) { x = y = size = 0; return ChestPointKind.None; }
        return inBase ? ChestPointKind.BaseArea : ChestPointKind.Area;
    }

    // The where a look / sort_chest goal keeps: a chest in the one form chest:x,y (as a store / take keeps it), an area as written.
    public static string GoalWhere(string where)
    {
        string text = AILifeGoalForm.Text(where);
        if (text == null) return "";
        return text.StartsWith("chest:", StringComparison.Ordinal) ? AIInventoryRules.ChestWhere(text) ?? "" : text;
    }

    // The step's form: a where of one of the four forms and no other field (OtherField: the raw step's keys; the rest: the
    // fields as read, for a step made in code).
    public static string Form(PlanStep s)
    {
        string err = s.Do == SortWire ? SortFormError : LookFormError;
        if (s.OtherField) return err;
        string where = AILifeGoalForm.Text(s.Where);
        if (where == null || where == AILifeGoalForm.InvalidSelector || Parse(where, out _, out _, out _) == ChestPointKind.None) return err;
        if (AILifeGoalForm.Text(s.Item) != null || s.Count != -1 || s.Keep != -1 || s.Slot != -1) return err;
        if (AILifeGoalForm.Text(s.Mode) != null || AILifeGoalForm.Text(s.Second) != null) return err;
        if (s.Slots != null || s.AllGiven || s.SlotsInvalid || s.AllInvalid) return err;
        return null;
    }

    // The known chests a where names: the chest at its tile, or those inside the area's square — a base:area only those that
    // are also inside the main base. A where of no known form names none.
    public static List<ChestPointRow> Scope(string where, IList<ChestPointRow> known)
    {
        var l = new List<ChestPointRow>();
        var kind = Parse(where, out int x, out int y, out int size);
        if (kind == ChestPointKind.None || known == null) return l;
        foreach (var r in known)
        {
            if (kind == ChestPointKind.Chest) { if (r.X == x && r.Y == y) l.Add(r); }
            else if (r.X >= x && r.X < x + size && r.Y >= y && r.Y < y + size && (kind != ChestPointKind.BaseArea || r.InMainBase)) l.Add(r);
        }
        return l;
    }

    public static string NoChestWhy(string where)
    {
        switch (Parse(where, out _, out _, out _))
        {
            case ChestPointKind.Chest: return $"상자 {where}를 기억하지 못함";
            case ChestPointKind.Area: return $"구역 {where}에 아는 상자가 없음";
            case ChestPointKind.BaseArea: return $"구역 {where}에 본 기지 안의 아는 상자가 없음";
            default: return $"where '{where}'는 상자나 상자 구역이 아님";
        }
    }

    static ChestPointPick Of(ChestPointRow r) => new ChestPointPick { Found = true, X = r.X, Y = r.Y, Why = "" };
    static ChestPointPick None(string why) => new ChestPointPick { Found = false, Why = why ?? "" };

    static bool Nearest(List<ChestPointRow> rows, Func<ChestPointRow, bool> take, out ChestPointRow best)
    {
        best = default; bool any = false;
        foreach (var r in rows)
        {
            if (!take(r) || any && r.Dist >= best.Dist) continue;
            best = r; any = true;
        }
        return any;
    }

    // look: the named chest; of an area the nearest chest never opened, else the one opened longest ago (the nearer of equals).
    public static ChestPointPick PickLook(string where, IList<ChestPointRow> known)
    {
        var scope = Scope(where, known);
        if (scope.Count == 0) return None(NoChestWhy(where));
        if (Nearest(scope, r => r.OpenedUnix == 0, out var unopened)) return Of(unopened);
        var oldest = scope[0];
        foreach (var r in scope) if (r.OpenedUnix < oldest.OpenedUnix || r.OpenedUnix == oldest.OpenedUnix && r.Dist < oldest.Dist) oldest = r;
        return Of(oldest);
    }

    // sort_chest: the named chest unless it is confirmed to hold fewer than two used slots (nothing to sort: no walk). Of an
    // area: the nearest chest confirmed to hold two or more, else the nearest never opened, else the nearest whose count is only
    // an older memory, whatever that count (it is opened to see); with every chest confirmed under two, none.
    public static ChestPointPick PickSort(string where, IList<ChestPointRow> known)
    {
        var scope = Scope(where, known);
        if (scope.Count == 0) return None(NoChestWhy(where));
        if (Parse(where, out _, out _, out _) == ChestPointKind.Chest)
        {
            var only = scope[0];
            return only.Confirmed && only.Used < SortMinUsed
                ? None($"정렬할 것이 없음 — 상자 chest:{only.X},{only.Y}에 물건이 든 칸 {only.Used}칸(2칸 미만으로 확인됨)")
                : Of(only);
        }
        if (Nearest(scope, r => r.Confirmed && r.Used >= SortMinUsed, out var full)) return Of(full);
        if (Nearest(scope, r => !r.Confirmed && r.OpenedUnix == 0, out var unopened)) return Of(unopened);
        if (Nearest(scope, r => !r.Confirmed, out var unsure)) return Of(unsure);
        return None($"정렬할 것이 없음 — 구역 {where}의 아는 상자 {scope.Count}개 모두 물건이 든 칸 2칸 미만으로 확인됨");
    }

    public static ChestPointPick Pick(GoalKind kind, string where, IList<ChestPointRow> known)
        => kind == GoalKind.SortChest ? PickSort(where, known) : PickLook(where, known);

    // the goal's words; an area goal's picked chest is the goal's note (PickedNote)
    public static string GoalText(GoalKind kind, string where) => kind == GoalKind.SortChest ? $"상자 {where} 정렬" : $"상자 {where} 열어 보기";
    public static string PickedNote(int x, int y) => $"고른 상자 chest:{x},{y}";

    public static bool JustLookedLive(long lookedUnix, long nowUnix) => lookedUnix > 0 && nowUnix - lookedUnix <= JustLookedSeconds;
}
