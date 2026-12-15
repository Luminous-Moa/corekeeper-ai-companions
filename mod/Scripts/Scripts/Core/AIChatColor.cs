// AIChatColor — each AI member's name label in the chat window gets its own colour (채팅-멤버색, 2026-11-12 합의:
// "멤버 이름만 멤버별 색, 내용은 기본 색"; colours user decision 2026-11-12).
// Unity-free (Tools/core-tests). The Unity side is AIChatWindow.cs (settings, colour tags on chat lines, fade).
// The game's bitmap text (PugFont) reads "[#RRGGBBAA]text[/]" as a colour run when the line's style has
// supportColorTags on; the tag letters are neither drawn nor counted for wrapping. The tag is put on only when the
// line is handed to the chat window (AIPlayerSpikeMod.FlushReplies), so the chat log, the shared talk and the mod log
// keep the plain line.
using System;
using System.Collections.Generic;

public static class AIChatColor
{
    // user decision 2026-11-12: Claude orange, ChatGPT purple, Gemini blue, Grok yellow, any other member pink
    public static readonly KeyValuePair<string, string>[] DefaultColors =
    {
        new KeyValuePair<string, string>("Claude", "#E8915A"),
        new KeyValuePair<string, string>("ChatGPT", "#C08AF0"),
        new KeyValuePair<string, string>("Gemini", "#6AA8F0"),
        new KeyValuePair<string, string>("Grok", "#F0D060"),
    };
    public const string DefaultOtherColor = "#F08AB0";

    // "#RRGGBB", "RRGGBB", "#RRGGBBAA" or "RRGGBBAA" (any case) -> "RRGGBBAA" upper case; anything else -> null.
    public static string Hex8(string s)
    {
        if (s == null) return null;
        s = s.Trim();
        if (s.StartsWith("#")) s = s.Substring(1);
        if (s.Length != 6 && s.Length != 8) return null;
        foreach (char c in s)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return null;
        s = s.ToUpperInvariant();
        return s.Length == 6 ? s + "FF" : s;
    }

    // A settings colour: "#RRGGBB" or "RRGGBB" only -> "RRGGBBFF" (every tag the mod writes is opaque, so the fade can
    // treat a coloured letter's full alpha as 1, 검수 반영 3); "#RRGGBBAA" and anything else -> null.
    public static string SettingHex(string s)
    {
        if (s == null) return null;
        string t = s.Trim();
        if (t.StartsWith("#")) t = t.Substring(1);
        return t.Length == 6 ? Hex8(t) : null;
    }

    public static string Tag(string text, string hex8) => "[#" + hex8 + "]" + text + "[/]";

    // The colour for a member name: the settings entry (exact name, then case-insensitive), else the default entry,
    // else the settings' other colour, else the default other colour. A broken colour string is skipped.
    public static string ColorFor(string name, IList<KeyValuePair<string, string>> settings, string otherColor)
    {
        string hit = Find(name, settings, StringComparison.Ordinal) ?? Find(name, settings, StringComparison.OrdinalIgnoreCase);
        if (hit != null) return hit;
        hit = Find(name, DefaultColors, StringComparison.Ordinal);
        if (hit != null && !HasName(name, settings)) return hit;
        return SettingHex(otherColor) ?? SettingHex(DefaultOtherColor);
    }

    private static string Find(string name, IList<KeyValuePair<string, string>> list, StringComparison cmp)
    {
        if (list == null || name == null) return null;
        foreach (var kv in list)
            if (kv.Key != null && string.Equals(kv.Key.Trim(), name, cmp))
            {
                string h = SettingHex(kv.Value);
                if (h != null) return h;
            }
        return null;
    }

    private static bool HasName(string name, IList<KeyValuePair<string, string>> list)
    {
        if (list == null) return false;
        foreach (var kv in list) if (kv.Key != null && string.Equals(kv.Key.Trim(), name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // A line that starts with "[Name]" for one of the members gets that label coloured; the rest of the line keeps the
    // chat's own colour. Any other line (host, game notice, "[시험용] …", "AI Claude가 …") is returned unchanged.
    public static string ColorLabel(string line, IEnumerable<string> memberNames, Func<string, string> colorFor)
    {
        if (string.IsNullOrEmpty(line) || line[0] != '[' || memberNames == null) return line;
        foreach (string name in memberNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            string label = "[" + name + "]";
            if (!line.StartsWith(label, StringComparison.Ordinal)) continue;
            string hex = colorFor != null ? colorFor(name) : null;
            if (hex == null) return line;
            return Tag(label, hex) + line.Substring(label.Length);
        }
        return line;
    }

    // Mentions in a chat line (user request 2026-11-12): "@" + the alias by AIMention's own rule (Spans, the same one
    // Parse uses) in the mentioned member's colour; a particle after it ("@클로드야" -> '야') and "@모두" keep the chat's
    // colour. colorFor gets the member's in-game name (MentionName.Display).
    public static string ColorMentions(string line, IList<MentionName> mentionNames, Func<string, string> colorFor)
    {
        if (string.IsNullOrEmpty(line) || mentionNames == null || colorFor == null || line.IndexOf('@') < 0) return line;
        var spans = AIMention.Spans(line, mentionNames);
        if (spans.Count == 0) return line;
        var sb = new System.Text.StringBuilder(line.Length + spans.Count * 14);
        int at = 0;
        foreach (var s in spans)
        {
            if (s.Name == null || s.Name.Id == AIMention.AllId) continue;
            string hex = colorFor(s.Name.Display);
            if (hex == null) continue;
            sb.Append(line, at, s.Start - at);
            sb.Append(Tag(line.Substring(s.Start, s.Length), hex));
            at = s.Start + s.Length;
        }
        if (at == 0) return line;
        sb.Append(line, at, line.Length - at);
        return sb.ToString();
    }

    // What a chat line looks like on screen: the member label and the mentions coloured. A line that already holds a
    // colour tag is left as it is (the game's tags do not nest, and a line drawn again must not get a second tag).
    public static string Decorate(string line, IEnumerable<string> memberNames, IList<MentionName> mentionNames, Func<string, string> colorFor)
    {
        if (string.IsNullOrEmpty(line) || HasTag(line)) return line;
        string label = ColorLabel(line, memberNames, colorFor);
        if (ReferenceEquals(label, line) || label == line) return ColorMentions(line, mentionNames, colorFor);
        // the label run is "[#RRGGBBAA][Name][/]"; the mentions are coloured in the rest only
        int cut = label.IndexOf("[/]", StringComparison.Ordinal) + 3;
        return label.Substring(0, cut) + ColorMentions(label.Substring(cut), mentionNames, colorFor);
    }

    // A "[#RRGGBBAA]" anywhere in the line (what PugFont reads as the start of a colour run).
    public static bool HasTag(string line)
    {
        if (line == null) return false;
        for (int i = line.IndexOf("[#", StringComparison.Ordinal); i >= 0 && i + 11 <= line.Length; i = line.IndexOf("[#", i + 1, StringComparison.Ordinal))
            if (line[i + 10] == ']' && Hex8(line.Substring(i + 2, 8)) != null) return true;
        return false;
    }

    // The line without colour tags ("[#RRGGBBAA]" and "[/]"): what it reads as plain text.
    public static string StripTags(string line)
    {
        if (!HasTag(line)) return line;
        var sb = new System.Text.StringBuilder(line.Length);
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '[' && i + 11 <= line.Length && line[i + 1] == '#' && line[i + 10] == ']' && Hex8(line.Substring(i + 2, 8)) != null) { i += 10; continue; }
            if (line[i] == '[' && i + 3 <= line.Length && line[i + 1] == '/' && line[i + 2] == ']') { i += 2; continue; }
            sb.Append(line[i]);
        }
        return sb.ToString();
    }

    // The game's fade sets every glyph but the coloured ones to the line colour with alpha style.a * curve
    // (PugTextEffectMaxFade -> PugText.SetTempColor skips glyphs a colour tag painted). A coloured glyph gets the same
    // share of full alpha (the mod's tags are opaque, SettingHex): tempAlpha / styleAlpha, kept in 0..1.
    public static float FadeAlpha(float tempAlpha, float styleAlpha)
    {
        float a = styleAlpha > 1e-4f ? tempAlpha / styleAlpha : tempAlpha;
        if (float.IsNaN(a) || a < 0f) return 0f;
        return a > 1f ? 1f : a;
    }
}
