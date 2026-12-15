using System;
using System.Globalization;

public static class AIFacilityAct
{
    public static string Act(GoalKind kind, string mode)
    {
        if (kind == GoalKind.Craft) return "craft";
        if (kind == GoalKind.Smelt && (mode == "put" || mode == "take")) return "smelt." + mode;
        if (kind == GoalKind.Cook && (mode == "put" || mode == "fill" || mode == "take")) return "cook." + mode;
        if (kind == GoalKind.Store) return "store";
        if (kind == GoalKind.Take) return "take";
        if (kind == GoalKind.Maintenance && (mode == "repair" || mode == "upgrade" || mode == "salvage")) return "maintain." + mode;
        return "";
    }

    public static bool TryChestTile(string where, out int x, out int y)
    {
        x = y = 0;
        if (where == null || !where.StartsWith("chest:", StringComparison.Ordinal)) return false;
        string rest = where.Substring(6);
        int at = rest.IndexOf('@');
        if (at >= 0)
        {
            if (at == 0 || !IsIdent(rest, 0, at)) return false;
            rest = rest.Substring(at + 1);
        }
        int comma = rest.IndexOf(',');
        if (comma <= 0 || comma == rest.Length - 1 || rest.IndexOf(',', comma + 1) >= 0) return false;
        return int.TryParse(rest.Substring(0, comma), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out x)
            && int.TryParse(rest.Substring(comma + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out y);
    }

    static bool IsIdent(string s, int start, int length)
    {
        if (length <= 0) return false;
        char c0 = s[start];
        if (!((c0 >= 'A' && c0 <= 'Z') || (c0 >= 'a' && c0 <= 'z'))) return false;
        for (int i = 1; i < length; i++)
        {
            char c = s[start + i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
        }
        return true;
    }

    public static string MaintenanceStation(string mode)
        => mode == "repair" || mode == "salvage" ? "SalvageAndRepairStation"
            : mode == "upgrade" ? "UpgradeForge" : "";

    public static bool ValidWhere(GoalKind kind, string mode, string where, out string normalized, out string targetType, out string targetName, out int x, out int y)
    {
        normalized = ""; targetType = ""; targetName = ""; x = y = 0;
        if (kind == GoalKind.Store || kind == GoalKind.Take)
        {
            if (!TryChestTile(where, out x, out y)) return false;
            normalized = $"chest:{x},{y}";
            targetType = "chest";
            targetName = "chest";
            return true;
        }
        string type = kind == GoalKind.Cook ? "pot" : "station";
        if (!AILifeGoalForm.Facility(where, type) || !WayNotes.WhereTile(where, out x, out y)) return false;
        int start = type.Length + 1;
        string name = where.Substring(start, where.IndexOf('@') - start);
        if (kind == GoalKind.Maintenance)
        {
            string expected = MaintenanceStation(mode);
            if (expected == "" || name != expected) return false;
        }
        normalized = where;
        targetType = type;
        targetName = name;
        return true;
    }
    public static string WorkKey(GoalKind kind, string mode, string item, string second, string where)
        => AIFacilityNoPath.WorkKey(Act(kind, mode), item, second, where);

    public static AIActFact Failure(GoalKind kind, string mode, string item, string second, string where,
        string why, (int id, int x, int y) way)
    {
        string act = Act(kind, mode);
        if (act == "" || !ValidWhere(kind, mode, where, out string normWhere, out string type, out string name, out int x, out int y)) return null;
        return new AIActFact {
            Act = act, Item = AIActFact.ItemName(item), StepItem = AIActFact.ItemName(item), Second = act == "cook.put" ? AIActFact.ItemName(second) : "",
            TargetType = type, TargetName = name, Where = normWhere,
            HasTile = true, X = x, Y = y, Why = why, Way = way, WhyCode = way.id > 0 ? "approach_no_path" : "approach"
        };
    }

    public static bool CookConfirmed(string mode, ILifeResult r)
        => mode == "take" ? r.ResultStage == "received" && r.ConfirmedReceived > 0
            : (mode == "put" || mode == "fill") && r.ResultStage == "inserted" && r.ConfirmedWork > 0;
}
