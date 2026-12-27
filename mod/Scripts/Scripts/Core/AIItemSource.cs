// AIItemSource — where an item a character got came from, as it was confirmed (AIBagLedger, AIDeathWatch): the item_from event's src, its
// keys and the pair it is told once for (a grave's is told each time). Unity-free (Tools/core-tests).
//   enemy · break   the thing it fell out of            once per item and kind
//   boss            the kill it fell from, or the chest of that kill (via "chest")   once per item and kill (foe: the boss entity's mark)
//   chest           the chest it was taken out of       once per item, chest kind and tile
//   make            the station it was made at; Hand: made with no station          once per item and station kind
//   grave           someone else's grave it fell out of: Name is its owner's       each time (EachTime)
// What could have dropped an item is never written: only a confirmed source is. Things of one item from sources that fit (Fits) are told of
// one source for all (With).
using System.Collections.Generic;
using System.Globalization;

public sealed class AIItemSource
{
    public const string Enemy = "enemy", Boss = "boss", Break = "break", Chest = "chest", Make = "make", Grave = "grave", Hand = "hand";

    public string K = "", Name = "", Via = "", Foe = "";
    public int[] Tile;   // where it died, stood or was made; null: not known

    /// <summary>An item_from is written each time an item comes from it.</summary>
    public bool EachTime => K == Grave;

    /// <summary>The pair of an item and its source: an item_from is written once for it, but for EachTime.</summary>
    public string Key(string item) => Key(item, K, Name, Foe, Tile);
    static string Key(string item, string k, string name, string foe, int[] tile)
        => item + "|" + k + "|" + (k == Boss ? foe : (k == Chest || k == Grave) && tile != null ? name + "|" + I(tile[0]) + "," + I(tile[1]) : name);

    /// <summary>The same pair read back from a saved item_from event's d; null: not one, or one of a source told each time.</summary>
    public static string KeyOf(Dictionary<string, object> d)
    {
        var src = ExpJson.GetO(d, "src");
        string item = Text(d, "item"), k = Text(src, "k");
        if (item == "" || k == "" || k == Grave) return null;
        int[] tile = d.TryGetValue("tile", out var t) && t is List<object> l && l.Count == 2 && l[0] is double x && l[1] is double y ? new[] { (int)x, (int)y } : null;
        return Key(item, k, Text(src, "name"), Text(d, "foe"), tile);
    }
    static string Text(Dictionary<string, object> d, string key) => d != null && d.TryGetValue(key, out var v) && v is string s ? s : "";

    /// <summary>Things from both can be told of one source: the same kind, name, via and foe; the tile may differ.</summary>
    public bool Fits(AIItemSource o) => K == o.K && Name == o.Name && Via == o.Via && Foe == o.Foe;
    /// <summary>The one source of both: this one, with the tile only when it is the same.</summary>
    public AIItemSource With(AIItemSource o) => new AIItemSource { K = K, Name = Name, Via = Via, Foe = Foe, Tile = TileWith(o) };
    /// <summary>The tile of both when it is the same; null: it is not, or one is not known.</summary>
    public int[] TileWith(AIItemSource o) => Tile != null && o.Tile != null && Tile[0] == o.Tile[0] && Tile[1] == o.Tile[1] ? Tile : null;

    public string Json() => $"{{\"k\":{ExpJson.S(K)},\"name\":{ExpJson.S(Name)}{(Via != "" ? $",\"via\":{ExpJson.S(Via)}" : "")}}}";

    /// <summary>The keys of the event: the item, and the source when it is a thing of the game (made by hand has none) or a grave's owner.</summary>
    public List<string> Ents(string item)
    {
        var l = new List<string> { "item:" + item };
        string of = K == Enemy || K == Boss ? "enemy:" + Name : K == Grave ? "player:" + Name : Name == Hand ? "" : "item:" + Name;
        if (Name != "" && of != "" && !l.Contains(of)) l.Add(of);
        if (K == Boss && Foe != "") l.Add("boss:" + Foe);
        return l;
    }

    public override string ToString() => K + (Name != "" ? " " + Name : "") + (Via != "" ? " (" + Via + ")" : "") + (Tile != null ? " (" + I(Tile[0]) + "," + I(Tile[1]) + ")" : "");
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}
