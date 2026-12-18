// Resolves Korean item display names to ObjectID names for host /ai goal commands using game localization (I2.Loc).
using System;
using System.Collections.Generic;

public static class AIKoreanItems
{
    private const int MinKoreanLoadedEntries = 50;
    private static bool _built;
    private static Dictionary<string, List<(string idName, string displayName)>> _exact;
    private static Dictionary<string, List<(string idName, string displayName)>> _compact;

    public static KoreanItemMatch Lookup(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return KoreanItemMatch.None;
        EnsureBuilt();
        return AIHostItemNames.LookupKoreanMap(query, _exact, _compact);
    }

    public static string DisplayName(string idName)
    {
        if (string.IsNullOrWhiteSpace(idName)) return "";
        try
        {
            string ko = I2.Loc.LocalizationManager.GetTranslation("Items/" + idName, overrideLanguage: "Korean");
            return string.IsNullOrWhiteSpace(ko) ? "" : ko.Trim();
        }
        catch { return ""; }
    }

    private static void AddEntry(Dictionary<string, List<(string idName, string displayName)>> map, string key, string idName, string displayName)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<(string, string)>(1);
            map[key] = list;
        }
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].idName, idName, StringComparison.Ordinal)) return;
        list.Add((idName, displayName));
    }

    private static void EnsureBuilt()
    {
        if (_built) return;
        var exact = new Dictionary<string, List<(string idName, string displayName)>>(StringComparer.OrdinalIgnoreCase);
        var compact = new Dictionary<string, List<(string idName, string displayName)>>(StringComparer.OrdinalIgnoreCase);
        int hangulCount = 0;
        try
        {
            var ids = (ObjectID[])Enum.GetValues(typeof(ObjectID));
            Array.Sort(ids, (a, b) => ((int)a).CompareTo((int)b));
            for (int i = 0; i < ids.Length; i++)
            {
                ObjectID oid = ids[i];
                if (oid == ObjectID.None) continue;
                string idName = oid.ToString();
                string ko = null;
                try { ko = I2.Loc.LocalizationManager.GetTranslation("Items/" + idName, overrideLanguage: "Korean"); }
                catch { continue; }
                if (string.IsNullOrWhiteSpace(ko)) continue;
                string trimmed = ko.Trim();
                if (AIHostItemNames.HasHangul(trimmed)) hangulCount++;
                AddEntry(exact, trimmed, idName, trimmed);
                string key = AIHostItemNames.NormalizeKoreanKey(trimmed);
                if (key.Length > 0) AddEntry(compact, key, idName, trimmed);
            }
            if (hangulCount >= MinKoreanLoadedEntries && exact.Count >= MinKoreanLoadedEntries)
            {
                _exact = exact;
                _compact = compact;
                _built = true;
            }
        }
        catch { }
    }
}
