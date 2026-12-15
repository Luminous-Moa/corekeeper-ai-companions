// Object ids in Core (scene replay 설계 3판 2.6): the game's ObjectID is an enum; Core and scenes keep the integer and
// write the enum's name ("{weapon}" -> "WoodSword") from this name table. The game fills it once from the enum
// (AISceneLog); the replay tool fills it from the table file the scene header names (S0w). The hash names the table.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

public static class AIIds
{
    private static Dictionary<int, string> _names = new Dictionary<int, string>();
    private static string _hash = "";

    /// <summary>Replaces the table. Equal content gives an equal hash whatever the input order.</summary>
    public static void Set(IEnumerable<KeyValuePair<int, string>> names)
    {
        var d = new Dictionary<int, string>();
        foreach (var kv in names) if (!d.ContainsKey(kv.Key)) d[kv.Key] = kv.Value;
        _names = d;
        _hash = Hash(TableText(d));
    }

    /// <summary>The enum name of an id; the number itself when the table does not have it.</summary>
    public static string Name(int id) => _names.TryGetValue(id, out var n) ? n : id.ToString(CultureInfo.InvariantCulture);
    public static bool TryId(string name, out int id)
    {
        foreach (var kv in _names) if (string.Equals(kv.Value, name, StringComparison.Ordinal)) { id = kv.Key; return true; }
        id = 0; return false;
    }
    /// <summary>The first 16 hex digits of the table text's SHA-256 ("" while empty).</summary>
    public static string TableHash => _hash;
    /// <summary>"id\tname" lines in id order.</summary>
    public static string TableText() => TableText(_names);

    private static string TableText(Dictionary<int, string> d)
    {
        var ids = new List<int>(d.Keys);
        ids.Sort();
        var sb = new StringBuilder();
        foreach (int id in ids) sb.Append(id.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(d[id]).Append('\n');
        return sb.ToString();
    }

    public static string Hash(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        using (var sha = SHA256.Create())
        {
            var b = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(16);
            for (int i = 0; i < 8; i++) sb.Append(b[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
