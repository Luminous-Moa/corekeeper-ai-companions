// AIChatHint — @mention completion in the game's chat box (자연어 명령, 2026-11-05 합의 0-합의.md 1).
// - While the chat input is open and its text ends in "@" + at least one letter, a hint line below the input box lists the
//   matching members ("@Claude  @ChatGPT   (Space)"; AIMention.Hint). Korean names match while the IME is still
//   composing ("@ㅋ", "@크" -> Claude), because the game puts the composition into the input text.
// - Space right after a partial mention fills in the first candidate ("@클" + Space -> "@Claude "; 채팅-멤버색,
//   2026-11-12; AIMention.SpaceComplete, see SpaceComplete below). Tab completion was removed (user decision
//   2026-11-12): Tab closes the chat box as the game has it.
// The hint is a copy of the input field's own text object (same font, Korean included), moved one line up and kept
// outside the input mask. Nothing here touches what is sent: the line goes out as the host typed it.
using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

public static class AIChatHint
{
    private static FieldInfo _active, _imeBuf, _imeCommitted, _imeAfter;
    private static PugText _hint;
    internal static bool OwnsText(PugText text) => text != null && text == _hint;
    private static string _shown;
    private static bool _failed;
    private static int _imeOffFrame = -1;
    private static IMECompositionMode _imeBefore = IMECompositionMode.Auto;   // put back after the one-frame off (검수 F6)

    private static bool InputActive(ChatWindow cw)
    {
        if (_active == null) _active = AccessTools.Field(typeof(ChatWindow), "textInputActive");
        return _active != null && (bool)_active.GetValue(cw);
    }

    // hosted: our own hosted world — hint and Space completion only there
    public static void Frame(bool hosted)
    {
        if (_imeOffFrame >= 0 && Time.frameCount > _imeOffFrame) { _imeOffFrame = -1; Input.imeCompositionMode = _imeBefore; }
        var cw = Manager.ui != null ? Manager.ui.chatWindow : null;
        if (cw == null || cw.inputField == null) { Show(null, null); return; }
        string hint = null;
        if (hosted && InputActive(cw))
        {
            string text = cw.inputField.GetText() ?? "";
            text = SpaceComplete(cw, text);
            hint = AIMention.Hint(text, AIPlayerSpikeMod.MentionNames);
        }
        else _before = null;
        Show(cw, hint);
    }

    // Space completion (채팅-멤버색, user request 2026-11-12): the space arrives as a letter (MenuManager.HandleTypingInput
    // appends Input.inputString; with the Korean IME the composition is committed together with the space), not as a
    // Deactivate. Every frame the input is compared with the last frame's: when it grew and ends in one space with the cursor at
    // the end and AIMention.SpaceComplete fills in a mention, the input is replaced (ClearIme first so
    // the composition does not come back). Returns the input as it is now.
    private static string _before;
    private static string SpaceComplete(ChatWindow cw, string text)
    {
        string before = _before;
        _before = text;
        if (before == null || text.Length <= before.Length || text[text.Length - 1] != ' ') return text;
        try
        {
            bool atEnd = cw.GetMarkerPosition() == text.Length;
            string done = AIMention.SpaceComplete(before, text, atEnd, AIPlayerSpikeMod.MentionNames);
            if (done == null) return text;
            string composing = Input.compositionString;
            ClearIme();
            cw.SetInputText(done);
            _before = done;
            AIPlayerSpikeMod.Log($"CHAT-HINT: Space completed '{before}' -> '{done}'{(!string.IsNullOrEmpty(composing) ? $" (IME composing '{composing}')" : "")}");
            return done;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("CHAT-HINT: Space completion failed (the space stays)", e);
            return text;
        }
    }

    private static void Show(ChatWindow cw, string text)
    {
        if (text == null)
        {
            if (_hint != null && _hint.gameObject.activeSelf) _hint.gameObject.SetActive(false);
            _shown = null;
            return;
        }
        if (_failed) return;
        try
        {
            if (_hint == null)
            {
                var src = cw.inputField;
                Transform parent = cw.inputFieldPromptBackground != null && cw.inputFieldPromptBackground.parent != null ? cw.inputFieldPromptBackground.parent : cw.transform;
                var go = UnityEngine.Object.Instantiate(src.gameObject, parent);
                go.name = "AIMentionHint";
                _hint = go.GetComponent<PugText>();
                AIPlayerSpikeMod.Log($"CHAT-HINT: hint text made (parent {parent.name})");
            }
            if (!_hint.gameObject.activeSelf) _hint.gameObject.SetActive(true);
            // one line below the input box, at its left edge: above it the chat's newest line sits (실게임2 N5, shots/01);
            // below the box the screen is free
            var t = cw.inputField.transform;
            float y = t.position.y - 0.85f;   // the same line height that put it just above before (shots/01: ~42 px)
            _hint.transform.position = new Vector3(cw.inputFieldPrompt != null ? cw.inputFieldPrompt.transform.position.x : t.position.x, y, t.position.z);
            if (_shown != text)
            {
                _hint.Render(ChatPolicy.FontSafe(text));
                _hint.SetTempColor(new Color(1f, 0.85f, 0.4f));
                _shown = text;
                AIPlayerSpikeMod.Log($"CHAT-HINT: '{text}'");
            }
            foreach (var g in _hint.glyphs) if (g != null) g.maskInteraction = SpriteMaskInteraction.None;
        }
        catch (Exception e)
        {
            _failed = true;
            AIPlayerSpikeMod.LogError("CHAT-HINT: hint line could not be shown (completion with Space still works)", e);
        }
    }

    // A Korean IME composition ("ㅋ", "크") is part of the input text the game rebuilds every frame from its own buffers
    // (MenuManager.imeCompositionStringBuffer / fullyCommittedText / textAfterMarker). After completing, those buffers are
    // emptied and the IME is switched off for one frame so the composition does not come back after "@Claude ".
    private static void ClearIme()
    {
        if (!ClearImeBuffers()) return;
        if (!string.IsNullOrEmpty(Input.compositionString)) { if (_imeOffFrame < 0) _imeBefore = Input.imeCompositionMode; Input.imeCompositionMode = IMECompositionMode.Off; _imeOffFrame = Time.frameCount; }
    }

    // The three IME buffers emptied (no IME switch). false: no MenuManager.
    private static bool ClearImeBuffers()
    {
        var mm = Manager.menu;
        if (mm == null) return false;
        BindIme();
        _imeBuf?.SetValue(mm, ""); _imeCommitted?.SetValue(mm, ""); _imeAfter?.SetValue(mm, "");
        return true;
    }

    private static void BindIme()
    {
        if (_imeBuf != null) return;
        _imeBuf = AccessTools.Field(typeof(MenuManager), "imeCompositionStringBuffer");
        _imeCommitted = AccessTools.Field(typeof(MenuManager), "fullyCommittedText");
        _imeAfter = AccessTools.Field(typeof(MenuManager), "textAfterMarker");
    }

    private static bool Filled(FieldInfo f, MenuManager mm) => f != null && !string.IsNullOrEmpty(f.GetValue(mm) as string);

    // Harmony postfix on ChatWindow.Deactivate(bool commit) — the game's chat box closing (Enter, Esc, Tab), every world.
    // 채팅 '이전 말 남음' (2026-11-12 조사 work/2026-11/2026-11-12-채팅-이전말-조사/report.md): Enter while the Korean IME
    // is composing goes MenuManager.HandleTypingInput :588-599 Deactivate(commit: true) then return false, which skips the
    // buffer reset at :643-650; the next time the box opens, :645 fills it from the stale buffers ("…오자" sent, "…오"
    // back in the box). Emptying the three buffers whenever the box closes ends that, and also keeps :645 from running on
    // a closed box after a Tab close (:613 has no return). The IME itself is left on.
    public static void DeactivatePostfix()
    {
        try
        {
            var mm = Manager.menu;
            if (mm == null) return;
            BindIme();
            bool stale = Filled(_imeBuf, mm) || Filled(_imeCommitted, mm) || Filled(_imeAfter, mm);
            ClearImeBuffers();
            if (stale) AIPlayerSpikeMod.Log("CHAT-HINT: chat box closed with IME buffers left; emptied (이전 말 남음)");
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("CHAT-HINT: emptying the IME buffers on close failed", e);
        }
    }
}
