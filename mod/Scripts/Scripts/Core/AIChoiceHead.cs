// Structural short name for a choice whose key carries no cell coordinate (left-out lines and held-switch lines).
// Builds names solely from structured fields (kind, key, mode, item, targetLabel, tile) without re-parsing description text.
using System;
using System.Globalization;

public static class AIChoiceHead
{
    static bool Cell(string s, out int x, out int y)
    {
        x = y = 0;
        if (string.IsNullOrEmpty(s)) return false;
        var sp = s.Trim('(', ')').Split(',');
        return sp.Length == 2 && int.TryParse(sp[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            && int.TryParse(sp[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
    }

    // Whether the key itself embeds a tile coordinate (matches WayNotes.PlaceOfKey: exit:x,y or trailing :x,y).
    public static bool HasCellKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (key.StartsWith("exit:", StringComparison.Ordinal) && Cell(key.Substring(5), out _, out _)) return true;
        int c = key.LastIndexOf(':');
        return c >= 0 && Cell(key.Substring(c + 1), out _, out _);
    }

    static string ModeFromKey(string k, string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        var sp = key.Split(':');
        string p1 = sp.Length > 1 ? sp[1] : "";
        switch (k)
        {
            case "smelt":
                return p1 == "put" || p1 == "take" || p1 == "clear" ? p1 : "";
            case "cook":
                return p1 == "fill" || p1 == "put" || p1 == "take" || p1 == "clear" || p1 == "clearout" ? p1 : "";
            case "farm":
                return p1 == "hoe" || p1 == "water" || p1 == "plant" || p1 == "harvest" || p1 == "fill" ? p1 : "";
            case "maintain":
                return p1 == "repair" || p1 == "reinforce" || p1 == "salvage" || p1 == "upgrade" || p1 == "recover" || p1 == "salvage_return" ? p1 : "";
            case "inventory":
                switch (p1)
                {
                    case "equip": case "unequip": case "hold": case "use": case "move": case "store": case "take":
                    case "drop": case "give": case "inspect":
                    case "sort_bag": case "quickstack_nearby": case "sort_chest": case "quickstack_chest": case "preset":
                    case "errand_take": case "errand_store": case "errand_equip": case "errand_hold":
                    case "errand_sort": case "errand_stack": case "errand_look":
                        return p1;
                    default: return "";
                }
            case "attack":
                if (sp.Length > 2)
                {
                    string last = sp[sp.Length - 1];
                    if (last == "summon" || last == "secondary") return last;
                }
                return "";
            case "away":
                return p1 == "near" || p1 == "far" ? p1 : "";
            default:
                return "";
        }
    }

    public static string Verb(string kind, string mode)
    {
        kind = kind ?? ""; mode = mode ?? "";
        switch (kind)
        {
            case "craft": return "제작";
            case "place": return "놓기";
            case "placetiles": return "여러 칸 놓기";
            case "take": return "꺼내기";
            case "store": return "넣기";
            case "eat": return "먹기";
            case "break": return "부수기";
            case "smelt": return mode == "put" ? "가공 넣기" : mode == "take" ? "가공 꺼내기" : mode == "clear" ? "가공 비우기" : "가공";
            case "smeltwait": return "가공 대기";
            case "cook": return mode == "fill" || mode == "put" ? "요리 넣기" : mode == "take" ? "요리 꺼내기" : mode == "clear" || mode == "clearout" ? "요리 비우기" : "요리";
            case "cookwait": return "요리 대기";
            case "farm": return mode == "hoe" ? "밭 갈기" : mode == "water" ? "물 주기" : mode == "plant" ? "심기" : mode == "harvest" ? "수확" : mode == "fill" ? "물 채우기" : "농사";
            case "farmwait": return "농사 대기";
            case "dropwait": return "줍기 대기";
            case "maintain":
                return mode == "repair" ? "수리" : mode == "reinforce" ? "강화" : mode == "salvage" ? "분해" : mode == "upgrade" ? "업그레이드"
                    : mode == "recover" ? "정비 회수" : mode == "salvage_return" ? "분해대 회수" : "정비";
            case "inventory":
                switch (mode)
                {
                    case "equip": return "장착";
                    case "unequip": return "해제";
                    case "hold": return "손에 들기";
                    case "use": return "사용";
                    case "move": return "칸 옮기기";
                    case "store": return "보관";
                    case "take": return "꺼내기";
                    case "drop": return "버리기";
                    case "give": return "건네기";
                    case "inspect": return "상자 살펴보기";
                    case "sort_bag": return "가방 정렬";
                    case "quickstack_nearby": return "근처 상자 빠른 쌓기";
                    case "sort_chest": return "열린 상자 정렬";
                    case "quickstack_chest": return "열린 상자 빠른 쌓기";
                    case "preset": return "프리셋 전환";
                    case "errand_take": return "상자 꺼내기";
                    case "errand_store": return "상자 보관";
                    case "errand_equip": return "상자 장착";
                    case "errand_hold": return "상자 들기";
                    case "errand_sort": return "상자 정렬";
                    case "errand_stack": return "상자 빠른 쌓기";
                    case "errand_look": return "상자 살펴보기";
                    default: return "가방 조작";
                }
            case "attack": return mode == "summon" ? "소환 공격" : mode == "secondary" ? "보조 공격" : "공격";
            case "attacknow": return "지금 치기";
            case "wield": return "무기 들기";
            case "follow": return "따라가기";
            case "sleep": return "잠자기";
            case "grave": return "회수";
            case "pickup": case "edgepickup": return "줍기";
            case "edgefill": return "둘레 메우기";
            case "edgerepair": return "둘레 수리";
            case "edgemat": return "둘레 재료";
            case "doorclose": return "문 닫기";
            case "fight": case "move": case "step": case "combo": return "";
            case "dig": return "파기 칸";
            case "mine": return "캐기 칸";
            case "cell": return "칸";
            case "root": return "뿌리 캐기";
            case "explore": case "travel": case "travel_turn": return "탐험 출구";
            case "station": return "시설";
            case "hit": return "한 번 치기";
            case "approach": return "접근";
            case "retreat": return "물러나기";
            case "away": return mode == "near" ? "거리 벌리기" : mode == "far" ? "멀리 벗어나기" : "물러나기";
            case "wait": return "기다리기";
            case "hold": return "제자리 대기";
            case "expedition_resume": return "원작업 재개";
            case "gather_group": return "묶음 채집";
            case "detonate": return "폭파";
            case "basedig": return "기지 파기";
            case "basemove": return "기지 옮기기";
            case "groundfix": return "바닥 정비";
            default: return "대상";
        }
    }

    static bool MobileTarget(string kind) =>
        kind == "attack" || kind == "attacknow" || kind == "fight" || kind == "move" || kind == "step" || kind == "combo"
        || kind == "follow" || kind == "hit" || kind == "approach" || kind == "retreat" || kind == "away";

    static bool NoSubjectInventoryMode(string mode) =>
        mode == "inspect" || mode == "sort_bag" || mode == "quickstack_nearby" || mode == "sort_chest" || mode == "quickstack_chest"
        || mode == "preset" || mode == "errand_sort" || mode == "errand_stack" || mode == "errand_look";

    // Only game-level display identifiers (PascalCase item/enemy/object IDs or non-ASCII names) may be extracted from a key;
    // lowercase mode words, numbers, entity index.version tokens, and slot/amount prefixes are never exposed.
    static bool IsDisplayToken(string part)
    {
        if (string.IsNullOrEmpty(part)) return false;
        char c0 = part[0];
        if (!(char.IsUpper(c0) || c0 > 127)) return false;
        for (int i = 0; i < part.Length; i++)
        {
            char ch = part[i];
            if (ch == '=' || ch == '>' || ch == '#' || ch == ';' || ch == '|' || ch == ',' || ch == '.') return false;
        }
        return true;
    }

    static string KeyToken(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        var sp = key.Split(':');
        for (int i = 1; i < sp.Length; i++)
        {
            string part = sp[i];
            if (part == "") continue;
            int a = part.IndexOf('@');
            if (a > 0 && Cell(part.Substring(a + 1), out int px, out int py))
            {
                string id = part.Substring(0, a);
                if (IsDisplayToken(id)) return $"{id} ({px},{py})";
                continue;
            }
            if (a < 0 && IsDisplayToken(part)) return part;
        }
        return "";
    }

    static bool KeyCell(string key, out int x, out int y)
    {
        x = y = 0;
        if (string.IsNullOrEmpty(key)) return false;
        var sp = key.Split(':');
        for (int i = 1; i < sp.Length; i++)
        {
            string part = sp[i];
            int a = part.IndexOf('@');
            if (a > 0 && Cell(part.Substring(a + 1), out x, out y)) return true;
            if (Cell(part, out x, out y)) return true;
        }
        return false;
    }

    static bool HasCoordInText(string text)
    {
        int open = text.LastIndexOf('(');
        int close = open >= 0 ? text.IndexOf(')', open + 1) : -1;
        return open >= 0 && close > open + 1 && Cell(text.Substring(open + 1, close - open - 1), out _, out _);
    }

    static string FirstNonEmpty(string a, string b, string c) =>
        !string.IsNullOrEmpty(a) ? a : !string.IsNullOrEmpty(b) ? b : (c ?? "");

    static string PresetHead(string key)
    {
        var sp = key.Split(':');
        if (sp.Length >= 4 && int.TryParse(sp[sp.Length - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) && k >= 0)
            return $"프리셋 {k + 1} 전환";
        return "프리셋 전환";
    }

    // Short structural display name for a choice whose key has no trailing cell coordinate.
    public static string Short(string kind, string key, string mode, string item, string targetLabel, bool hasTile, int tx, int ty)
    {
        key = key ?? ""; mode = mode ?? ""; item = item ?? ""; targetLabel = targetLabel ?? "";
        string k = !string.IsNullOrEmpty(kind) ? kind : (key.Contains(":") ? key.Split(':')[0] : key);
        string m = !string.IsNullOrEmpty(mode) ? mode : ModeFromKey(k, key);
        string verb = Verb(k, m);
        string name;
        switch (k)
        {
            case "craft":
            case "place":
            case "placetiles":
            case "take":
                name = !string.IsNullOrEmpty(item) ? item : KeyToken(key);
                break;
            case "farm":
                name = m == "plant" ? FirstNonEmpty(item, targetLabel, KeyToken(key)) : "";
                break;
            case "inventory":
                name = NoSubjectInventoryMode(m) ? "" : FirstNonEmpty(item, targetLabel, KeyToken(key));
                break;
            case "smeltwait":
            case "cookwait":
            case "farmwait":
            case "dropwait":
            case "sleep":
            case "doorclose":
            case "edgefill":
            case "edgerepair":
            case "away":
            case "retreat":
            case "wait":
            case "hold":
            case "expedition_resume":
                name = "";
                break;
            case "eat":
            case "wield":
            case "smelt":
            case "cook":
            case "maintain":
            case "store":
            case "pickup":
            case "edgepickup":
            case "gather_group":
                name = FirstNonEmpty(item, targetLabel, KeyToken(key));
                break;
            case "break":
            case "follow":
            case "attack":
            case "attacknow":
            case "grave":
            case "fight":
            case "move":
            case "step":
            case "combo":
            case "hit":
            case "approach":
                name = FirstNonEmpty(targetLabel, item, KeyToken(key));
                break;
            default:
                name = FirstNonEmpty(item, targetLabel, KeyToken(key));
                break;
        }
        string head;
        if (k == "inventory" && m == "preset") head = PresetHead(key);
        else if (verb == "")
        {
            head = !string.IsNullOrEmpty(name) ? name
                : k == "fight" ? "전투" : k == "move" ? "이동" : k == "step" ? "짧은 이동" : k == "combo" ? "연계 행동" : "대상";
        }
        else if (string.IsNullOrEmpty(name)) head = verb;
        else if (name.StartsWith(verb, StringComparison.Ordinal)) head = name;
        else head = verb + " " + name;

        if (!MobileTarget(k) && !HasCoordInText(head))
        {
            if (hasTile) head += $" ({tx},{ty})";
            else if ((k == "edgefill" || k == "edgerepair" || k == "placetiles" || (k == "inventory" && m.StartsWith("errand_", StringComparison.Ordinal)))
                && KeyCell(key, out int kx, out int ky)) head += $" ({kx},{ky})";
        }
        if (key.EndsWith(":out", StringComparison.Ordinal)) head += " 바깥";
        return head;
    }

    // One short line for a picked choice (execution logs, the last-choice note, the scene snapshot): Short's name, with
    // the continued action named after "계속하기", written so it can sit inside a log line and a bracketed note.
    public static string Summary(string kind, string key, string mode, string item, string targetLabel, bool hasTile, int tx, int ty)
    {
        kind = kind ?? ""; key = key ?? "";
        if (kind == "stop_action") return "멈추기";
        if (kind == "continue")
        {
            bool cell = KeyCell(key, out int kx, out int ky);
            return LineSafe(key == "" ? "계속하기" : "계속하기 " + Short("", key, "", "", "", cell, kx, ky));
        }
        return LineSafe(Short(kind, key, mode, item, targetLabel, hasTile, tx, ty));
    }

    static bool WordChar(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';

    // No "name=" pair, no all-capitals status word, no bracket and no line break: a log line's shape is read from its
    // key names and capital words (Tools/core-tests/logshape.mjs), and the last-choice note is kept inside [ ].
    static string LineSafe(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s)
            sb.Append(ch == ']' ? ')' : ch == '[' ? '(' : ch == '\r' || ch == '\n' ? ' ' : ch == '=' ? ':' : ch);
        for (int i = 0; i < sb.Length; i++)
        {
            if (sb[i] < 'A' || sb[i] > 'Z' || (i > 0 && WordChar(sb[i - 1]))) continue;
            int j = i;
            while (j < sb.Length && ((sb[j] >= 'A' && sb[j] <= 'Z') || sb[j] == '-')) j++;
            while (j > i && WordChar(sb[j - 1]) == (j < sb.Length && WordChar(sb[j]))) j--;   // the word must end at a word boundary
            if (j - i >= 3) for (int k = i; k < j; k++) sb[k] = char.ToLowerInvariant(sb[k]);
        }
        return sb.ToString();
    }
}
