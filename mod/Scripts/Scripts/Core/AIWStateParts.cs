// A per-character state field split into entries in the state journal (scene replay S0 실기 중단판 2차 수정). The live
// run cut every S field text at 32 KB (AIBrain.State._offerTiles, 121 of 169 scenes): the replay got the cut text and
// verify could not see it, as the game's window answered the same cut text. A field is now never cut: a dictionary
// or a set of SplitAt entries or more, and any value (a list, an object) whose whole text is longer than BigText, is
// written entry by entry — key "s:<field>" holds the marker of its shape, "s:<field>|<entry>" each entry — so only the changed
// entries go into the journal. The text of a split field is Compose(marker, entries), the same text AIWText.Of writes
// for the value (the game's window and the replay both answer it). Only an entry or a whole value over HardCap is
// still cut, and the scene is marked truncated(field) (not exact).
//   #d dictionary  entry: the key's text (a second key with the same text: text + U+0001 + n), value the value's text
//   #s set         entry: the element's text, value how many elements have that text
//   #l list        entry: "#" + index, value the item's text
//   #o object      entry: the field's name (a hidden base field of the same name: name + U+0001 + n), value its text
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class AIWStateParts
{
    public const string Dict = "#d", Set = "#s", List = "#l", Obj = "#o";
    /// <summary>A dictionary or a set with this many entries or more is split (a list only when its text is longer than BigText).</summary>
    public const int SplitAt = 32;
    /// <summary>A value whose whole text is longer than this is split (the old cut length).</summary>
    public const int BigText = 32768;
    /// <summary>An entry (or an unsplittable value) longer than this is cut and the scene marked truncated(field).</summary>
    public const int HardCap = 1 << 20;
    public const char Dup = '\u0001';

    public static bool IsMarker(string v) => v != null && v.Length == 2 && v[0] == '#' && (v[1] == 'd' || v[1] == 's' || v[1] == 'l' || v[1] == 'o');

    public static string EntryKey(string stateKey, string entry) => stateKey + "|" + entry;
    public static string ListEntry(int index) => "#" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>A dictionary key or field name that is the n-th (n ≥ 2) with the same text.</summary>
    public static string DupEntry(string text, int n) => n <= 1 ? text : text + Dup + n.ToString(CultureInfo.InvariantCulture);
    static string Plain(string entry) { int i = entry.IndexOf(Dup); return i < 0 ? entry : entry.Substring(0, i); }

    /// <summary>The value's text from its entries (keys without the "s:<field>|" prefix).</summary>
    public static string Compose(string marker, IList<KeyValuePair<string, string>> entries)
    {
        var sb = new StringBuilder();
        switch (marker)
        {
            case Dict:
            {
                var rows = new List<KeyValuePair<string, string>>(entries.Count);
                foreach (var e in entries) rows.Add(new KeyValuePair<string, string>(Plain(e.Key), e.Value));
                rows.Sort(ByKeyThenValue);
                sb.Append('[');
                for (int i = 0; i < rows.Count; i++) { if (i > 0) sb.Append(','); sb.Append('[').Append(rows[i].Key).Append(',').Append(rows[i].Value).Append(']'); }
                sb.Append(']');
                break;
            }
            case Set:
            {
                var items = new List<string>();
                foreach (var e in entries)
                {
                    int n = int.TryParse(e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) && c > 0 ? c : 1;
                    for (int k = 0; k < n; k++) items.Add(e.Key);
                }
                items.Sort(string.CompareOrdinal);
                sb.Append('[');
                for (int i = 0; i < items.Count; i++) { if (i > 0) sb.Append(','); sb.Append(items[i]); }
                sb.Append(']');
                break;
            }
            case List:
            {
                var rows = new List<KeyValuePair<int, string>>(entries.Count);
                foreach (var e in entries)
                    if (e.Key.Length > 1 && e.Key[0] == '#' && int.TryParse(e.Key.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ix))
                        rows.Add(new KeyValuePair<int, string>(ix, e.Value));
                rows.Sort((a, b) => a.Key.CompareTo(b.Key));
                sb.Append('[');
                for (int i = 0; i < rows.Count; i++) { if (i > 0) sb.Append(','); sb.Append(rows[i].Value); }
                sb.Append(']');
                break;
            }
            case Obj:
            {
                var rows = new List<KeyValuePair<string, string>>(entries.Count);
                foreach (var e in entries) rows.Add(new KeyValuePair<string, string>(e.Key, e.Value));
                rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                sb.Append('{');
                for (int i = 0; i < rows.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AISceneJson.Str(sb, Plain(rows[i].Key)); sb.Append(':').Append(rows[i].Value);
                }
                sb.Append('}');
                break;
            }
            default: return null;
        }
        return sb.ToString();
    }

    static int ByKeyThenValue(KeyValuePair<string, string> a, KeyValuePair<string, string> b)
    {
        int c = string.CompareOrdinal(a.Key, b.Key);
        return c != 0 ? c : string.CompareOrdinal(a.Value, b.Value);
    }
}
