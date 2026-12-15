// AICraftChain — what this character can make and where (one rule for the craft check, the place refusal and the tool facts),
// and the chain of stations to a thing it cannot make yet. Unity-free: core-tests CHAIN. The game side fills ChainInput once
// (AICraft.ChainInputFor) from what the character knows: hand recipes, the button stations it has seen (view · memory · base
// board · bag) and the places of those stations.
using System;
using System.Collections.Generic;

public sealed class ChainInput
{
    public HashSet<string> Open = new HashSet<string>(StringComparer.Ordinal);   // the hand recipes and the recipes of the open button station kinds
    public HashSet<string> Hand = new HashSet<string>(StringComparer.Ordinal);
    public Dictionary<string, List<string>> StationRecipes = new Dictionary<string, List<string>>(StringComparer.Ordinal);   // open button station kind → its recipes
    public Dictionary<string, (int Rank, string Words, int InBag)> Places = new Dictionary<string, (int Rank, string Words, int InBag)>(StringComparer.Ordinal);   // kind → its best place: 0 in view, 1 memory · base, 2 bag
    public Func<string, List<(string Item, int Need, int Have)>> Mats;   // one unit's materials, have = the bag's count
    public HashSet<string> Bag = new HashSet<string>(StringComparer.Ordinal);   // button station kinds in the bag, whatever better place the kind has
}

public sealed class ChainLink
{
    public string Item;
    public string Station;   // "" = by hand
    public string PlaceWords;   // null = no place known for Station
    public List<(string Item, int Need, int Have)> Mats;
}

public sealed class ChainPlace
{
    public string Station;
    public int Rank;   // -1 hand
    public string Words;
    public int InBag;
}

public static class AICraftChain
{
    // Every item with a place to make it now: the hand first, then the placed kinds by (Rank, name); an item keeps the first place found.
    public static Dictionary<string, ChainPlace> Craftable(ChainInput c)
    {
        var res = new Dictionary<string, ChainPlace>(StringComparer.Ordinal);
        foreach (var h in Sorted(c.Hand)) if (!res.ContainsKey(h)) res[h] = new ChainPlace { Station = "", Rank = -1, Words = "손", InBag = 0 };
        foreach (var s in PlacedKinds(c))
        {
            if (!c.StationRecipes.TryGetValue(s, out var recipes)) continue;
            var p = c.Places[s];
            foreach (var r in recipes) if (!res.ContainsKey(r)) res[r] = new ChainPlace { Station = s, Rank = p.Rank, Words = p.Words, InBag = p.InBag };
        }
        return res;
    }

    public static bool HasPlace(ChainInput c, string item) => Craftable(c).ContainsKey(item ?? "");

    // Where a place makes it, in words: the hand; a station in view or remembered (its words name it); a bag station by its name.
    public static string PlaceText(ChainPlace p) => p.Rank < 0 ? "손" : p.Rank == 2 ? $"{p.Station}({p.Words})" : p.Words;

    // The bag station (Rank 2) that makes item, the first by name; null if none.
    public static string BagStation(ChainInput c, string item)
    {
        foreach (var s in Sorted(c.Places.Keys))
            if (c.Places[s].Rank == 2 && c.StationRecipes.TryGetValue(s, out var r) && r.Contains(item)) return s;
        return null;
    }

    // A station in the bag makes item (Bag: also when the same kind is in view or remembered).
    public static bool BagHas(ChainInput c, string item)
    {
        foreach (var s in c.Bag)
            if (c.StationRecipes.TryGetValue(s, out var r) && r.Contains(item)) return true;
        return false;
    }

    // The open button station kind that makes item, the first by name; null if none.
    public static string MakerOf(ChainInput c, string item)
    {
        var m = Makers(c, item);
        return m.Count > 0 ? m[0] : null;
    }

    // The chain from item to the first thing made by hand or at a station with a place, the shortest (breadth first, makers by name,
    // an item visited once). With no such end: the chain along each item's first maker not in the chain yet, to the one with none —
    // stuck is that item; stuckLoop when it has makers but all of them are in the chain already.
    public static List<ChainLink> Find(ChainInput c, string item, out bool unknown, out string stuck, out bool stuckLoop)
    {
        unknown = false; stuck = null; stuckLoop = false;
        var links = new List<ChainLink>();
        if (item == null || !c.Open.Contains(item)) { unknown = true; return links; }
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { item };
        var level = new List<string> { item };
        string end = null; ChainPlace endAt = null;
        while (level.Count > 0 && end == null)
        {
            foreach (var x in level)
            {
                var at = EndOf(c, x);
                if (at != null && (endAt == null || Better(at, x, endAt, end))) { end = x; endAt = at; }
            }
            if (end != null) break;
            var next = new List<string>();
            foreach (var x in level)
                foreach (var s in Makers(c, x))
                    if (visited.Add(s)) { parent[s] = x; next.Add(s); }
            level = next;
        }
        if (end != null)
        {
            var path = new List<string> { end };
            while (parent.TryGetValue(path[0], out string before)) path.Insert(0, before);
            for (int i = 0; i < path.Count - 1; i++) links.Add(Link(c, path[i], path[i + 1], null));
            links.Add(Link(c, end, endAt.Station, endAt.Rank < 0 ? null : endAt.Words));
            return links;
        }
        var inChain = new HashSet<string>(StringComparer.Ordinal) { item };
        string cur = item;
        while (true)
        {
            var makers = Makers(c, cur);
            string nx = makers.Find(s => !inChain.Contains(s));
            if (nx == null) { stuck = cur; stuckLoop = makers.Count > 0; break; }
            links.Add(Link(c, cur, nx, null));
            inChain.Add(nx);
            cur = nx;
        }
        return links;
    }

    public static string UnknownWords(string item) => $"아는 제작법이 아님 '{item}' — 손 제작·보이는·기억한 제작대·가방 속 제작대 가운데 {item}을(를) 만드는 곳이 없음(game how로 만드는 곳을 찾아볼 수 있음)";

    public static string Words(string item, List<ChainLink> links, bool unknown, string stuck, bool stuckLoop)
    {
        if (unknown) return UnknownWords(item);
        var parts = new List<string>();
        foreach (var l in links)
        {
            string mats = MatsWords(l.Mats);
            if (string.IsNullOrEmpty(l.Station)) parts.Add($"{l.Item}은(는) 손으로 만듦({mats})");
            else if (l.PlaceWords != null) parts.Add($"{l.Item}은(는) {l.Station}({l.PlaceWords})에서 만듦({mats})");
            else parts.Add($"{l.Item}은(는) {l.Station}에서 만듦({mats})");
        }
        string s = string.Join(" — ", parts);
        if (stuck != null)
            s += stuckLoop ? $" — {stuck}을(를) 만드는 제작대도 놓인 곳을 모름(만드는 곳이 이 사슬 안의 제작대뿐)" : $" — {stuck}을(를) 만드는 곳을 모름(본 제작대 레시피에 없음)";
        return s;
    }

    public static string MatsWords(List<(string Item, int Need, int Have)> mats)
    {
        if (mats == null || mats.Count == 0) return "재료 정보 없음";
        var parts = new List<string>();
        foreach (var m in mats) parts.Add($"{m.Item} {m.Have}/{m.Need}" + (m.Have < m.Need ? $" 모자람 {m.Need - m.Have}" : ""));
        return "재료 " + string.Join("·", parts);
    }

    static List<string> Sorted(IEnumerable<string> keys)
    {
        var l = new List<string>(keys);
        l.Sort(StringComparer.Ordinal);
        return l;
    }

    static List<string> PlacedKinds(ChainInput c)
    {
        var l = new List<string>(c.Places.Keys);
        l.Sort((a, b) => c.Places[a].Rank != c.Places[b].Rank ? c.Places[a].Rank.CompareTo(c.Places[b].Rank) : string.CompareOrdinal(a, b));
        return l;
    }

    static List<string> Makers(ChainInput c, string item)
    {
        var l = new List<string>();
        foreach (var kv in c.StationRecipes) if (kv.Value.Contains(item)) l.Add(kv.Key);
        l.Sort(StringComparer.Ordinal);
        return l;
    }

    // Where x is made now: the hand, else its placed maker with the smallest Rank, then by name; null if none.
    static ChainPlace EndOf(ChainInput c, string x)
    {
        if (c.Hand.Contains(x)) return new ChainPlace { Station = "", Rank = -1, Words = "손" };
        foreach (var s in PlacedKinds(c))
            if (c.StationRecipes.TryGetValue(s, out var r) && r.Contains(x)) { var p = c.Places[s]; return new ChainPlace { Station = s, Rank = p.Rank, Words = p.Words, InBag = p.InBag }; }
        return null;
    }

    static bool Better(ChainPlace a, string aItem, ChainPlace b, string bItem)
    {
        if (a.Rank != b.Rank) return a.Rank < b.Rank;
        int s = string.CompareOrdinal(a.Station, b.Station);
        return s != 0 ? s < 0 : string.CompareOrdinal(aItem, bItem) < 0;
    }

    static ChainLink Link(ChainInput c, string item, string station, string placeWords)
        => new ChainLink { Item = item, Station = station, PlaceWords = placeWords, Mats = c.Mats != null ? c.Mats(item) : new List<(string Item, int Need, int Have)>() };
}
