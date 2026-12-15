// Pure host /ai goal Korean item name parsing, homonym detection, and trailing count/mode validation.
using System;
using System.Collections.Generic;
using System.Text;

public readonly struct KoreanItemMatch
{
    public readonly string IdName;
    public readonly string DisplayName;
    public readonly IReadOnlyList<string> AmbiguousIds;

    public bool IsUnique => !string.IsNullOrEmpty(IdName) && (AmbiguousIds == null || AmbiguousIds.Count == 0);
    public bool IsAmbiguous => AmbiguousIds != null && AmbiguousIds.Count > 1;

    public KoreanItemMatch(string idName, string displayName, IReadOnlyList<string> ambiguousIds)
    {
        IdName = idName ?? "";
        DisplayName = displayName ?? "";
        AmbiguousIds = ambiguousIds;
    }

    public static KoreanItemMatch None => default;
    public static KoreanItemMatch Unique(string idName, string displayName) => new KoreanItemMatch(idName, displayName, null);
    public static KoreanItemMatch Ambiguous(string displayName, IReadOnlyList<string> ids) => new KoreanItemMatch("", displayName, ids);
}

public static class AIHostItemNames
{
    public static string NormalizeKoreanKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static bool HasHangul(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c >= '\uAC00' && c <= '\uD7A3') || (c >= '\u3131' && c <= '\u318E')) return true;
        }
        return false;
    }

    public static KoreanItemMatch LookupKoreanMap(
        string query,
        IReadOnlyDictionary<string, List<(string idName, string displayName)>> exactMap,
        IReadOnlyDictionary<string, List<(string idName, string displayName)>> compactMap)
    {
        if (string.IsNullOrWhiteSpace(query)) return KoreanItemMatch.None;
        string trimmed = query.Trim();
        if (exactMap != null && exactMap.TryGetValue(trimmed, out var exactList) && exactList != null && exactList.Count > 0)
            return MatchFromList(exactList);
        string compact = NormalizeKoreanKey(trimmed);
        if (compact.Length > 0 && compactMap != null && compactMap.TryGetValue(compact, out var compactList) && compactList != null && compactList.Count > 0)
            return MatchFromList(compactList);
        return KoreanItemMatch.None;
    }

    private static KoreanItemMatch MatchFromList(List<(string idName, string displayName)> entries)
    {
        var ids = new List<string>(entries.Count);
        string display = "";
        for (int i = 0; i < entries.Count; i++)
        {
            string id = entries[i].idName;
            if (string.IsNullOrEmpty(id)) continue;
            if (display.Length == 0) display = string.IsNullOrEmpty(entries[i].displayName) ? id : entries[i].displayName;
            if (!ids.Contains(id)) ids.Add(id);
        }
        if (ids.Count == 0) return KoreanItemMatch.None;
        if (ids.Count == 1) return KoreanItemMatch.Unique(ids[0], display);
        return KoreanItemMatch.Ambiguous(display, ids);
    }

    public static string AmbiguousMessage(string query, IReadOnlyList<string> ids)
    {
        const int maxShown = 6;
        var shown = new List<string>(Math.Min(maxShown, ids.Count));
        for (int i = 0; i < ids.Count && i < maxShown; i++) shown.Add(ids[i]);
        string tail = ids.Count > maxShown ? $" 외 {ids.Count - maxShown}개" : "";
        return $"품목 '{query}'에 해당하는 아이템이 여러 개입니다({string.Join(", ", shown)}{tail}). 영문 ObjectID로 지정하세요.";
    }

    // Resolves the longest matching item-name span starting at startIndex.
    // Multi-word Korean names are checked longest-first before falling back to a single-token alias or ObjectID.
    public static bool TryParseHostItem(
        string[] parts,
        int startIndex,
        Func<string, (bool ok, string idName, string displayName)> tryAliasOrDeclared,
        Func<string, KoreanItemMatch> tryKorean,
        out string idName,
        out string displayName,
        out int nextIndex,
        out string ambiguousError)
    {
        idName = "";
        displayName = "";
        nextIndex = startIndex;
        ambiguousError = null;
        if (parts == null || startIndex < 0 || startIndex >= parts.Length) return false;

        for (int end = parts.Length; end > startIndex; end--)
        {
            if (end > startIndex + 1)
            {
                if (tryKorean == null) continue;
                string span = string.Join(" ", parts, startIndex, end - startIndex);
                var match = tryKorean(span);
                if (match.IsUnique)
                {
                    idName = match.IdName;
                    displayName = string.IsNullOrEmpty(match.DisplayName) ? match.IdName : match.DisplayName;
                    nextIndex = end;
                    return true;
                }
                if (match.IsAmbiguous)
                {
                    ambiguousError = AmbiguousMessage(span, match.AmbiguousIds);
                    return false;
                }
            }
            else
            {
                string single = parts[startIndex];
                if (tryAliasOrDeclared != null)
                {
                    var basic = tryAliasOrDeclared(single);
                    if (basic.ok && !string.IsNullOrEmpty(basic.idName))
                    {
                        idName = basic.idName;
                        displayName = string.IsNullOrEmpty(basic.displayName) ? basic.idName : basic.displayName;
                        nextIndex = startIndex + 1;
                        return true;
                    }
                }
                if (tryKorean != null)
                {
                    var match = tryKorean(single);
                    if (match.IsUnique)
                    {
                        idName = match.IdName;
                        displayName = string.IsNullOrEmpty(match.DisplayName) ? match.IdName : match.DisplayName;
                        nextIndex = startIndex + 1;
                        return true;
                    }
                    if (match.IsAmbiguous)
                    {
                        ambiguousError = AmbiguousMessage(single, match.AmbiguousIds);
                        return false;
                    }
                }
            }
        }
        return false;
    }

    // Parses trailing gather/craft host arguments: [N|N개] [합계|total], rejecting unrecognized trailing tokens.
    public static bool TryParseCountAndMode(string[] parts, int argStart, out int count, out string countIs, out string error)
    {
        count = 1;
        countIs = AIGoalCount.More;
        error = null;
        if (parts == null || argStart >= parts.Length) return true;

        int i = argStart;
        if (AIGoalCount.IsHostTotalWord(parts[i]))
        {
            countIs = AIGoalCount.Total;
            i++;
        }
        else
        {
            if (!int.TryParse(parts[i].TrimEnd('개'), out int parsed) || parsed <= 0)
            {
                error = $"알 수 없는 품목 조각이거나 잘못된 수량 '{parts[i]}'입니다. 수량은 1 이상의 정수로 입력하세요.";
                return false;
            }
            count = parsed;
            i++;
            if (i < parts.Length && AIGoalCount.IsHostTotalWord(parts[i]))
            {
                countIs = AIGoalCount.Total;
                i++;
            }
        }
        if (i < parts.Length)
        {
            error = $"해석할 수 없는 추가 인자 '{parts[i]}'가 있습니다.";
            return false;
        }
        return true;
    }
}
