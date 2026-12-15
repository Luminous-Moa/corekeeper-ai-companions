// AICharLoad — how AICharacterStore.Prepare gets the AI character at a join (charsave 구현 2, review F1/F2/F6,
// work/2026-11/2026-11-13-준비계산-나누기/charsave-review.md). The file AIPlayers/<world>/<name>.json is written by the
// record writer; at a join the mod has waited for its writes (waited) and knows whether its own newest save failed
// (dirty) and whether it holds this very file's data in memory (memory: the last save's snapshot of the same path).
// - A wait that ran out: the file is never read (the writer may still put a newer one in): the data in memory, or not
//   joining (F1).
// - The data in memory whose save failed: that, written again (the file on disk is older).
// - Otherwise the file; when it is gone, the data in memory of it (written again); when only <name>.json.old is left (a
//   replace cut half way, its put-back failed) that is read and written back (F2). 구현 3 (review G1): with .old AND a
//   whole .tmp left (ReplaceFile moved the original aside, the new file stayed .tmp), the .tmp is the newer save: that
//   one. A new character only when neither the file nor .old nor .tmp is there — never over what may be one, so only
//   .tmp left means not joining.
// Unity-free (Tools/core-tests CharSaveTests CS9).
public static class AICharLoad
{
    public enum Way { Memory, ReadFile, ReadOld, ReadTmp, CreateNew, GiveUp }

    // tmpWhole: the .tmp is there and LooksWhole (read only after a wait that finished, the file and the data in memory gone)
    public static Way Decide(bool waited, bool dirty, bool memory, bool file, bool old, bool tmp, bool tmpWhole = false)
    {
        if (memory && dirty) return Way.Memory;
        if (!waited) return memory ? Way.Memory : Way.GiveUp;
        if (file) return Way.ReadFile;
        if (memory) return Way.Memory;   // the file is gone but its last snapshot is here: that, written again
        if (old && tmp && tmpWhole) return Way.ReadTmp;   // G1: the writer writes the whole tmp before any swap: it is newer than .old
        if (old) return Way.ReadOld;
        if (tmp) return Way.GiveUp;
        return Way.CreateNew;
    }

    // AIRecords.WaitPath's put-back of a whole-file record that is missing after a finished wait (구현 3, G1): ".tmp" when
    // a whole .tmp is beside the .old (the newer save), ".old" when only the .old can go in, null: nothing to put back
    public static string PutBackFrom(bool old, bool tmp, string tmpText)
    {
        if (old && tmp && LooksWhole(tmpText)) return ".tmp";
        return old ? ".old" : null;
    }

    // A file read back from .old / .tmp is used only when it can be a character (JsonUtility leaves an empty or cut text as
    // defaults instead of failing): one JSON object whose braces close at its end (strings and escapes skipped), not empty.
    public static bool LooksWhole(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t.Length <= 2 || t[0] != '{' || t[t.Length - 1] != '}') return false;
        int depth = 0; bool str = false, esc = false;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (str) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') str = false; continue; }
            if (c == '"') str = true;
            else if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']') { if (--depth < 0) return false; if (depth == 0 && i != t.Length - 1) return false; }
        }
        return depth == 0 && !str;
    }
}
