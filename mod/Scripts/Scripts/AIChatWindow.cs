// AIChatWindow — chat lines stay fully clear for fadeSeconds (default 7), then vanish over 1 s (채팅창 개선, 2026-11-05
// 합의 work/2026-11/2026-11-05-채팅창-개선/0-합의.md; user decision 2026-11-06 '7초 선명 → 짧게 사라짐'; letter size and
// line count are left for later, the chat-ui branch keeps that work).
// One Harmony postfix on ChatWindow.LateUpdate. Every frame, after the game's Update (which puts 4 s on every line when
// the chat box closes), each fade in the chat window's fadeEffects queue gets fadeOutTime = fadeSeconds + 1 and a curve
// that is 1 up to fadeSeconds/(fadeSeconds+1), then straight down to 0. The game reads both values every frame
// (PugTextEffectMaxFade.PugTextEffectLateUpdate), so at most one frame runs at the game's pace. Nothing else is touched:
// not the lines' positions, size, font, activation or the line limit, not when a fade starts or is reset (opening the
// box still shows every kept line again). Every chat line goes through that queue: the host's, other players', the
// game's notices and the AI characters' replies (AIPlayerSpikeMod.FlushReplies -> ChatWindow.RenderText).
// A failure turns it off and puts every fade's own time and curve back.
// Member colours (채팅-멤버색, 2026-11-12): see "member colours" below.
// Settings: <persistentDataPath>/AIPlayers/chat-settings.json {"fadeSeconds": 7, "memberColors": [{"name": "Claude",
// "color": "#E8915A"}, …], "otherColor": "#F08AB0"} (written with the defaults when absent or without the colour keys,
// re-read when the file changes).
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

[Serializable]
public class ChatMemberColor
{
    public string name;    // the member's in-game name (Claude, ChatGPT, Gemini, Grok)
    public string color;   // "#RRGGBB" (or "#RRGGBBAA")
}

[Serializable]
public class ChatUiSettings
{
    public float fadeSeconds = AIChatFade.DefaultFadeSeconds;   // how long a line stays fully clear (then 1 s to vanish)
    // 채팅-멤버색 (2026-11-12): the member label "[Name]" and "@mentions" of a member in that member's colour
    public ChatMemberColor[] memberColors = DefaultColors();
    public string otherColor = AIChatColor.DefaultOtherColor;  // a member not in memberColors

    private static ChatMemberColor[] DefaultColors()
    {
        var d = AIChatColor.DefaultColors;
        var r = new ChatMemberColor[d.Length];
        for (int i = 0; i < d.Length; i++) r[i] = new ChatMemberColor { name = d[i].Key, color = d[i].Value };
        return r;
    }
}

public static class AIChatWindow
{
    private static ChatUiSettings _s;
    private static float _fade = AIChatFade.DefaultFadeSeconds;
    private static DateTime _fileTime, _failedTime;
    private static float _nextFileCheck;
    private static bool _ready;          // the patch is in (InstallPatches -> Patched); until then nothing changes
    private static bool _off;            // a failure turned it off (the game's own fades keep working)

    private static FieldInfo _fadesF;
    private static ChatWindow _cw;
    private static Queue<PugTextEffectMaxFade> _fades;

    // one shared curve for the current fadeSeconds; each effect's own time and curve, to put back on Fail
    private struct FadeOrig { public float Time; public AnimationCurve Curve; }
    private static readonly Dictionary<PugTextEffectMaxFade, FadeOrig> _orig = new Dictionary<PugTextEffectMaxFade, FadeOrig>();
    private static AnimationCurve _curve;
    private static float _curveFor = -1f;

    private static string FilePath => Path.Combine(Application.persistentDataPath, "AIPlayers", "chat-settings.json");

    public static void Patched(bool lateUpdate)
    {
        _ready = lateUpdate;
        if (!lateUpdate) AIPlayerSpikeMod.Log("CHAT-UI: ChatWindow.LateUpdate not patched; chat lines fade as the game has it");
    }

    // ---------------------------------------------------------------- settings

    private static void Refresh()
    {
        float now = Time.realtimeSinceStartup;
        if (_s != null && now < _nextFileCheck) return;
        _nextFileCheck = now + 2f;
        string p = FilePath;
        DateTime t = default(DateTime);
        try
        {
            // logbg (log-stall.md 6절 1c): whether the file is there and its time come from the switch poll thread
            // (Core/AIFileWatch.cs, at most ~0.5 s old); the file itself is read only when its time changed
            var st = AIFileFlags.Get(p);
            if (!st.Exists)
            {
                if (_s == null)
                {
                    Apply(new ChatUiSettings(), "defaults");
                    Directory.CreateDirectory(Path.GetDirectoryName(p));
                    File.WriteAllText(p, JsonUtility.ToJson(_s, true), new UTF8Encoding(false));
                    _fileTime = File.GetLastWriteTimeUtc(p);
                }
                return;
            }
            t = st.WriteUtc;
            if (_s != null && t == _fileTime) return;
            string raw = File.ReadAllText(p, Encoding.UTF8);
            var s = JsonUtility.FromJson<ChatUiSettings>(raw);
            _fileTime = t;   // only after a good read: a locked or half-written file is read again at the next check
            Apply(s ?? new ChatUiSettings(), p);
            // a file from before 채팅-멤버색 has fadeSeconds only: write the colour keys in (defaults) so they can be edited
            if (s != null && raw.IndexOf("\"memberColors\"", StringComparison.Ordinal) < 0)
            {
                File.WriteAllText(p, JsonUtility.ToJson(_s, true), new UTF8Encoding(false));
                _fileTime = File.GetLastWriteTimeUtc(p);
            }
        }
        catch (Exception e)
        {
            if (_s == null) Apply(new ChatUiSettings(), "defaults (settings file unreadable)");
            if (t != _failedTime)   // the error once per file version, not every 2 s while the file stays broken
            {
                _failedTime = t;
                AIPlayerSpikeMod.LogError($"CHAT-UI: reading {p} failed; keeping fadeSeconds {_fade} (read again every 2 s)", e);
            }
        }
    }

    private static void Apply(ChatUiSettings s, string from)
    {
        _s = s;
        _fade = AIChatFade.FadeSeconds(s.fadeSeconds);
        var list = new List<KeyValuePair<string, string>>();
        if (s.memberColors != null)
            foreach (var c in s.memberColors) if (c != null) list.Add(new KeyValuePair<string, string>(c.name, c.color));
        _colors = list;
        _colorCache.Clear();
        var shown = new StringBuilder();
        foreach (var a in AIAgent.All) shown.Append(' ').Append(a.Name).Append('=').Append(ColorOf(a.Name));
        AIPlayerSpikeMod.Log($"CHAT-UI: chat lines stay clear {_fade} s, then vanish over {AIChatFade.VanishSeconds} s (fadeOutTime {AIChatFade.FadeOutTime(_fade)}); member colours{shown} from {from}");
    }

    private static List<KeyValuePair<string, string>> _colors = new List<KeyValuePair<string, string>>();
    private static readonly Dictionary<string, string> _colorCache = new Dictionary<string, string>();
    private static string ColorOf(string name)
    {
        if (name == null) return null;
        if (!_colorCache.TryGetValue(name, out string hex))
            _colorCache[name] = hex = AIChatColor.ColorFor(name, _colors, _s != null ? _s.otherColor : null);
        return hex;
    }

    // ---------------------------------------------------------------- member colours (채팅-멤버색, 2026-11-12)
    // The game's bitmap text reads "[#RRGGBBAA]…[/]" as a colour run when the line's style has supportColorTags on
    // (PugFont.cs:245). Three hooks, all needed (ColorPatched), else no line gets a tag:
    // - RenderPrefix (PugText.Render(string, …)): a chat output line (a child of chatWindow.messageTextParent; not the
    //   input field, its prompt or the hint line) is drawn with AIChatColor.Decorate(text): the member label "[Name]" and
    //   "@mentions" coloured. Only the string handed to that one line changes: what is sent over the network
    //   (NetworkCommSystem.SendChatMessage gets the host's own text), the host words for the bridge (ChatSendPrefix),
    //   the mod log and the chat log never see a tag. The game's own notices go through AddInfoText -> Render(bool) with
    //   format fields and are not touched.
    // - SetPugFontPrefix (PugText.SetPugFont, called inside Render after the language style override and before the
    //   text is laid out): turns supportColorTags on only for a line RenderPrefix decorated (other lines keep or get back
    //   their own value; RestoreColorTags puts it back at shutdown). The game's dynamic-font path (TextMeshPro) does not
    //   read these tags, so RenderPrefix does not
    //   tag a line that was last drawn that way.
    // - FadePostfix (PugTextEffectMaxFade.PugTextEffectLateUpdate): SetTempColor skips coloured letters, so they would
    //   stay while the rest of the line fades; they get the same alpha share (AIChatColor.FadeAlpha).
    private static bool _colorOn, _colorOff;
    private static readonly Dictionary<PugText, bool> _tagsOrig = new Dictionary<PugText, bool>();
    private static readonly Dictionary<PugTextEffectMaxFade, PugText> _fadeText = new Dictionary<PugTextEffectMaxFade, PugText>();

    public static void ColorPatched(bool render, bool tags, bool fade)
    {
        _colorOn = render && tags && fade;
        if (!_colorOn) AIPlayerSpikeMod.Log($"CHAT-UI: member colours off (Render {render}, SetPugFont {tags}, fade {fade})");
    }

    private static bool IsOutputLine(PugText t)
    {
        var cw = Manager.ui != null ? Manager.ui.chatWindow : null;
        if (t == null || cw == null || cw.messageTextParent == null) return false;
        if (t == cw.inputField || t == cw.inputFieldPrompt || AIChatHint.OwnsText(t)) return false;
        return t.transform.IsChildOf(cw.messageTextParent);
    }

    // Lines whose current text the mod decorated (검수 반영 1): only these read colour tags. A pooled line that now
    // holds someone else's text, or a line whose text already had a tag ("[#FF000000]…" typed by a player), is not in
    // it, so that text is drawn letter for letter as the game has it.
    private static readonly HashSet<PugText> _decorated = new HashSet<PugText>();

    public static void RenderPrefix(PugText __instance, ref string text)
    {
        if (!_colorOn || _colorOff || __instance == null) return;
        try
        {
            // the same decorated text drawn again (Render(textString)): stays decorated
            if (_decorated.Contains(__instance) && text == __instance.GetText()) return;
            _decorated.Remove(__instance);
            if (string.IsNullOrEmpty(text) || (text.IndexOf('[') < 0 && text.IndexOf('@') < 0)) return;   // no label, no mention
            if (__instance.isUsingDynamicText || __instance.localize || (__instance.formatFields != null && __instance.formatFields.Length > 0)) return;
            if (!IsOutputLine(__instance)) return;
            Refresh();
            var names = new List<string>(AIAgent.All.Length);
            foreach (var a in AIAgent.All) names.Add(a.Name);
            string shown = AIChatColor.Decorate(text, names, AIPlayerSpikeMod.MentionNames, ColorOf);
            if (shown == text) return;
            text = shown;
            _decorated.Add(__instance);
            if (_decorated.Count > 256) _decorated.RemoveWhere(k => k == null);
        }
        catch (Exception e) { ColorFail("Render prefix failed", e); }
    }

    // Inside Render, after the language style override and before layout: tag support on for a line the mod decorated
    // (its text still holds the tags), back to the line's own value for any other chat output line.
    public static void SetPugFontPrefix(PugText __instance)
    {
        if (!_colorOn || _colorOff || __instance == null || __instance.style == null) return;
        try
        {
            bool want = _decorated.Contains(__instance) && AIChatColor.HasTag(__instance.GetText());
            if (want)
            {
                if (!_tagsOrig.ContainsKey(__instance)) _tagsOrig[__instance] = __instance.style.supportColorTags;
                __instance.style.supportColorTags = true;
                if (_tagsOrig.Count > 256) { var dead = new List<PugText>(); foreach (var k in _tagsOrig.Keys) if (k == null) dead.Add(k); foreach (var k in dead) _tagsOrig.Remove(k); }
            }
            else if (_tagsOrig.TryGetValue(__instance, out bool orig))
            {
                __instance.style.supportColorTags = orig;
                _tagsOrig.Remove(__instance);
            }
        }
        catch (Exception e) { ColorFail("SetPugFont prefix failed", e); }
    }

    public static void FadePostfix(PugTextEffectMaxFade __instance)
    {
        if (!_colorOn || _colorOff || __instance == null || _decorated.Count == 0) return;
        try
        {
            if (!_fadeText.TryGetValue(__instance, out PugText t) || t == null)
            {
                t = __instance.GetComponent<PugText>();
                if (_fadeText.Count > 256) { var dead = new List<PugTextEffectMaxFade>(); foreach (var k in _fadeText.Keys) if (k == null) dead.Add(k); foreach (var k in dead) _fadeText.Remove(k); }
                _fadeText[__instance] = t;
            }
            if (t == null || !_decorated.Contains(t) || !_tagsOrig.ContainsKey(t) || t.isUsingDynamicText || t.style == null || !t.style.supportColorTags) return;
            var over = t.glyphColorOverrides;
            float a = AIChatColor.FadeAlpha(t.tmpColor.a, t.style.color.a);   // the mod's tags are opaque (SettingHex)
            for (int i = 0; i < over.Count && i < t.glyphs.Count; i++)
            {
                if (!over[i]) continue;
                var g = t.glyphs[i];
                if (g == null) continue;
                Color c = g.color;
                if (c.a != a) { c.a = a; g.color = c; }
            }
        }
        catch (Exception e) { ColorFail("fade postfix failed", e); }
    }

    // The colour a line's own (not tag-coloured) letters have now: AICompactFont keeps it over a redraw. GetGlyphsColor
    // reads glyph 0, which is the coloured "[" of a member label.
    internal static Color BaseGlyphColor(PugText t)
    {
        var over = t.glyphColorOverrides;
        for (int i = 0; i < t.glyphs.Count; i++)
            if (t.glyphs[i] != null && (!t.style.supportColorTags || i >= over.Count || !over[i])) return t.glyphs[i].color;
        return t.tmpColor.a > 0f || t.glyphs.Count > 0 ? t.tmpColor : t.color;
    }

    // Mod shutdown / world exit (before AICompactFont puts the game font back and draws the lines again).
    // The lines' text loses its tags first, so a line drawn again without tag support does not show "[#E8915AFF]".
    public static void RestoreColorTags(bool redraw = true)
    {
        foreach (var kv in _tagsOrig)
        {
            var t = kv.Key;
            if (t == null || t.style == null) continue;
            try
            {
                string s = t.GetText();
                bool had = AIChatColor.HasTag(s);
                if (had) t.SetText(AIChatColor.StripTags(s));
                t.style.supportColorTags = kv.Value;
                if (had && redraw && t.gameObject.activeInHierarchy)
                {
                    // keep the line's fade where it is (검수 반영 2, as AICompactFont.RefreshScreenMetrics): a faded line
                    // must not come back clear
                    Color c = BaseGlyphColor(t);
                    bool keep = t.dontResetEffectsOnRender;
                    try { t.dontResetEffectsOnRender = true; t.Render(false, t.gameObject.activeSelf); t.SetTempColor(c); }
                    finally { t.dontResetEffectsOnRender = keep; }
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("CHAT-UI: a chat line kept its colour tags", e); }
        }
        _tagsOrig.Clear();
        _decorated.Clear();
        _fadeText.Clear();
    }

    private static void ColorFail(string what, Exception e)
    {
        _colorOff = true;
        try { RestoreColorTags(redraw: false); } catch (Exception e2) { AIPlayerSpikeMod.LogError("CHAT-UI: putting colour tags back failed", e2); }
        AIPlayerSpikeMod.LogError("CHAT-UI: " + what + "; member colours off", e);
    }

    // ---------------------------------------------------------------- patch

    // Harmony postfix on ChatWindow.LateUpdate.
    public static void LateUpdatePostfix(ChatWindow __instance)
    {
        if (!_ready || _off || __instance == null) return;
        try
        {
            if (!Bind(__instance)) return;
            Refresh();
            Shape();
        }
        catch (Exception e)
        {
            Fail("LateUpdate postfix failed", e);
        }
    }

    private static bool Bind(ChatWindow cw)
    {
        if (cw == _cw && _fades != null) return true;
        if (_fadesF == null) _fadesF = AccessTools.Field(typeof(ChatWindow), "fadeEffects");
        _fades = _fadesF != null ? _fadesF.GetValue(cw) as Queue<PugTextEffectMaxFade> : null;
        if (_fades == null) { Fail($"ChatWindow.fadeEffects {(_fadesF == null ? "not found" : "has an unexpected type")}", null); return false; }
        if (_cw != cw) _orig.Clear();   // a new chat window (scene change): the old lines went with the old one
        _cw = cw;
        return true;
    }

    private static void Shape()
    {
        if (_curve == null || _curveFor != _fade)
        {
            float h = AIChatFade.HoldFraction(_fade);
            float slope = -1f / (1f - h);   // straight line from (h, 1) to (1, 0)
            _curve = new AnimationCurve(new Keyframe(0f, 1f, 0f, 0f), new Keyframe(h, 1f, 0f, slope), new Keyframe(1f, 0f, slope, 0f));
            _curveFor = _fade;
        }
        float total = AIChatFade.FadeOutTime(_fade);
        foreach (var fe in _fades)
        {
            if (fe == null) continue;
            if (!_orig.ContainsKey(fe)) _orig[fe] = new FadeOrig { Time = fe.fadeOutTime, Curve = fe.fadeOutCurve };
            if (fe.fadeOutTime != total) fe.fadeOutTime = total;
            if (fe.fadeOutCurve != _curve) fe.fadeOutCurve = _curve;
        }
    }

    private static void Fail(string what, Exception e)
    {
        _off = true;
        try
        {
            foreach (var kv in _orig)
            {
                if (kv.Key == null) continue;   // destroyed with its chat window
                kv.Key.fadeOutTime = kv.Value.Time;
                kv.Key.fadeOutCurve = kv.Value.Curve;
            }
            _orig.Clear();
        }
        catch (Exception e2) { AIPlayerSpikeMod.LogError("CHAT-UI: putting the fades back failed", e2); }
        AIPlayerSpikeMod.LogError("CHAT-UI: " + what + "; chat lines fade as the game has it", e);
    }
}
