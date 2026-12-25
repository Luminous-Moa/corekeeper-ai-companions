// AIFacilityLines — what the base facility ledger's lines (Core/AIFacilityLedger.cs) are said and claimed with. Unity-free (core-tests
// FACILITYLEDGER).
//   Lines · Line   the report's state.world.base_gone: a sentence row for each line, its head f<number> the answer's key
//   Fact           the same line in front of a blocked step's reason
//   ChestBack      once, with the end of the placing that put a chest back: what it held and where those are now
//   Answer         the answer's "gone": {"f12": "forget"} — the line goes, or why it does not
//   PlaceOf        which base and item a plan's place step is for
//   Assign         the lines a plan's place steps are for, one a placing
//   Claim          those lines get the member and its plan's source
//   ForPlace       the drops a place step picks up when the bag has none of its item
//   ContentsOf     the drops that are the contents of a chest a member put back
//   FacilityPile   those drops: how long the placing's goal goes on to pick them up
using System;
using System.Collections.Generic;
using System.Globalization;

// a place step a plan has left
public sealed class FacilityPlace
{
    public const string AnyBase = "*";   // the base the member is in when it gets there (where base / here, read later than the plan was taken)
    public string Item = "", Base;       // Base null: in no base
    public int Count = 1, X, Y;
    public bool Exact;                   // that tile (X, Y) alone
}

// a member's plan, running or held: its source and the place steps from the one it is at
public sealed class FacilityPlan { public string Source = ""; public List<FacilityPlace> Places = new List<FacilityPlace>(); }

// the facility a blocked step needs: the one its where names, else every one that makes what it asks for
public sealed class FacilityNeed
{
    public bool Named; public int X, Y; public string Item = "";   // the where's tile and facility ("": a chest named by its tile alone)
    public Func<string, bool> Makes;                               // whether a facility does the step's work (null: the step needs none)
    public string Base;                                            // the base the member works in (Itself: it places in)
    public bool Itself; public int Have;                           // a place step: the item itself is needed, another one standing does not do — and how many the bag has
}

// The contents of the chests a place goal put back that lie on the ground: once its placing is done they are picked up before it ends, in one go.
// Over when none is left that the bag takes, when none went for StillSeconds with one of them within reach, or MostSeconds after the start.
// What becomes of them says nothing of the placing.
public sealed class FacilityPile
{
    public const float StillSeconds = 3f, MostSeconds = 15f;
    public readonly List<FacilityEvent> Chests = new List<FacilityEvent>();
    public readonly List<FacilityDrop> Drops = new List<FacilityDrop>();   // the reader's own objects
    float _start, _still; int _left; bool _near;
    public bool On { get; private set; }      // being picked up
    public bool Over { get; private set; }

    /// <summary>Another chest put back (a goal of more than one): what was over goes on with its contents.</summary>
    public void Add(FacilityEvent chest, List<FacilityDrop> drops) { Chests.Add(chest); Drops.AddRange(drops); On = Over = _near = false; }
    /// <summary>Null: goes on (the first call starts it), else why it is over — End is the caller's. left: the drops that lie there and the
    /// bag takes; near: one of them is within the pickup reach (the still time runs from then on, not on the way to them).</summary>
    public string Look(float now, int left, bool near)
    {
        if (!On) { On = true; _start = _still = now; _left = left; }
        if (left < _left || !near || !_near) _still = now;
        _left = left; _near = near;
        return left == 0 ? "none left to pick up" : now - _still >= StillSeconds ? $"{left} left, none picked up for {StillSeconds:0}s" : now - _start >= MostSeconds ? $"{left} left after {MostSeconds:0}s" : null;
    }
    public void End() { On = false; Over = true; }
}

public static class AIFacilityLines
{
    public const int GroundTiles = 4;   // the drops of a facility: this many tiles round its tile (each axis)
    public const int LineItems = 2, BackItems = 6, ChestsShown = 3;
    public const string Forget = "forget";

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static int N(Dictionary<string, int> d, string item) => d != null && d.TryGetValue(item, out int n) ? n : 0;
    public static string Key(int n) => "f" + I(n);

    // ------------------------------------------------------------------ the words

    /// <summary>The report's rows, by number (null: none). A facility the host has is left out while another one that does its work stands
    /// in the same base.</summary>
    public static List<string> Lines(FacilityFacts f)
    {
        List<string> l = null;
        foreach (var g in f.Book.Gone)
        {
            string id = f.BaseAt(g.X, g.Y);
            if (id == null || g.State == FacilityGone.Host && Another(f, id, g.Item)) continue;
            (l ?? (l = new List<string>())).Add(Line(f, g));
        }
        return l;
    }
    // another facility that does the work of item stands in the base: the same one, one whose list has it (Includes), a chest for a chest
    static bool Another(FacilityFacts f, string baseId, string item)
    {
        bool chest = f.KindOf(item) == FacilityKind.Chest;
        foreach (var o in f.Book.Rows)
            if (f.BaseAt(o.X, o.Y) == baseId && (o.Item == item || f.Includes.TryGetValue(o.Item, out var low) && low.Contains(item) || chest && f.KindOf(o.Item) == FacilityKind.Chest)) return true;
        return false;
    }

    public static string Line(FacilityFacts f, FacilityGone g)
    {
        string when = AIClockWords.Rel(g.At, f.Unix);
        string t = $"{Key(g.N)} {g.Item} — {f.BaseLabel(f.BaseAt(g.X, g.Y) ?? "")} tile:{I(g.X)},{I(g.Y)}에서 "
            + (g.Who == AIFacilityLedger.Unseen ? "못 보는 사이 사라짐." : g.Who == AIFacilityLedger.ByHost ? $"{when} 호스트가 뗌." : $"{when} 사라짐. 마지막으로 친 이: {Breaker(g.Who)}.")
            + $" 지금: {Now(f, g)}.";
        if (g.State != FacilityGone.Wait) return t;
        string tile = f.TileWord(g.X, g.Y);
        t += $" 그 칸: {(tile == null ? "미확인" : tile == "" ? "비어 있음" : tile)}.";
        if (g.Items != null && g.Items.Count > 0) t += $" 안에 있던 것(마지막으로 읽은 것): {Contents(g.Items, LineItems)}.";
        return t + (g.ClaimBy != "" ? $" 놓기를 맡은 멤버: {g.ClaimBy}." : g.LastWhy == FacilityGone.Ended ? $" 앞서 맡은 {g.LastBy}의 계획이 끝났으나 서지 않음." : " 놓기를 맡은 멤버: 없음.");
    }

    /// <summary>"(16,-4)에 있던 IronAnvil을 호스트가 들고 있음(12분 전부터)." — while the host's bag has one, else where it is now.</summary>
    public static string Fact(FacilityFacts f, FacilityGone g)
    {
        string when = AIClockWords.Rel(g.At, f.Unix), head = $"({I(g.X)},{I(g.Y)})에 있던 {g.Item}";
        if (g.State == FacilityGone.Host && N(f.Host, g.Item) > 0) return $"{head}{StationIntentRules.Reul(g.Item)} 호스트가 들고 있음({when}부터).";
        string now = $"(지금 {Now(f, g)}).";
        if (g.Who == AIFacilityLedger.ByHost) return $"{head}{StationIntentRules.Reul(g.Item)} {when} 호스트가 뗌{now}";
        return $"{head}{StationIntentRules.I(g.Item)} {(g.Who == AIFacilityLedger.Unseen ? "못 보는 사이" : when)} 사라짐{now}";
    }

    // "enemy:CavelingBrute" → "적 CavelingBrute"
    static string Breaker(string who)
    {
        who = who ?? "";
        if (who == "host-blast") return "호스트(폭발)";
        if (who.StartsWith("ai:", StringComparison.Ordinal)) return who.Substring(3);
        return who.StartsWith("enemy:", StringComparison.Ordinal) ? "적 " + who.Substring(6) : "모름";
    }

    // where its item is now: the host's and the members' bags, the ground round its tile, the chests of its base
    static string Now(FacilityFacts f, FacilityGone g)
    {
        var l = new List<string>();
        int n = N(f.Host, g.Item);
        if (n > 0) l.Add($"호스트 가방 {I(n)}");
        var names = new List<string>(f.Members.Keys); names.Sort(StringComparer.Ordinal);
        foreach (var m in names) if ((n = N(f.Members[m], g.Item)) > 0) l.Add($"{m} 가방 {I(n)}");
        if ((n = GroundOf(f, g)) > 0) l.Add($"그 칸 둘레 바닥 {I(n)}");
        var chests = f.InChests(f.BaseAt(g.X, g.Y), g.Item);
        for (int i = 0; i < chests.Count && i < ChestsShown; i++) l.Add($"{(i == 0 ? "기지 상자 " : "")}chest:{I(chests[i].x)},{I(chests[i].y)} {I(chests[i].n)}");
        return (l.Count == 0 ? "보이는 곳에 없음" : string.Join("·", l)) + (chests.Count > ChestsShown ? $" 외 상자 {I(chests.Count - ChestsShown)}개" : "");
    }

    // how many of its item on the ground are the line's: a drop is of the nearest line that waits for its item, else of the nearest one the host
    // has. g: a line, or a row found empty before a look settled it
    static int GroundOf(FacilityFacts f, FacilityGone g)
    {
        var lines = f.Book.Gone.FindAll(o => o.Item == g.Item);
        if (!lines.Contains(g)) lines.Add(g);
        var waits = lines.FindAll(o => o.State == FacilityGone.Wait); var held = lines.FindAll(o => o.State != FacilityGone.Wait);
        var waitTiles = waits.ConvertAll(o => (o.X, o.Y)); var heldTiles = held.ConvertAll(o => (o.X, o.Y));
        int n = 0;
        foreach (var d in f.Ground)
        {
            if (d.Item != g.Item) continue;
            int w = Nearest(d, waitTiles), h = w < 0 ? Nearest(d, heldTiles) : -1;
            if (w >= 0 && ReferenceEquals(waits[w], g) || h >= 0 && ReferenceEquals(held[h], g)) n += d.Count;
        }
        return n;
    }

    // "IronHelm 1·IronSword 1 외 12종"
    static string Contents(Dictionary<string, int> items, int most)
    {
        var names = new List<string>(items.Keys); names.Sort(StringComparer.Ordinal);
        int shown = Math.Min(most, names.Count);
        return string.Join("·", names.GetRange(0, shown).ConvertAll(x => $"{x} {I(items[x])}")) + (names.Count > shown ? $" 외 {I(names.Count - shown)}종" : "");
    }

    /// <summary>What the chest a member's placing put back held, and where those are now ("": not a chest, empty, or not known). bag: the
    /// member's counts now.</summary>
    public static string ChestBack(FacilityEvent e, List<FacilityDrop> ground, Dictionary<string, int> bag)
    {
        if (!e.ByMember || !e.Chest || e.Items == null || e.Items.Count == 0) return "";
        int lying = 0, mine = 0;
        foreach (var item in e.Items.Keys)
        {
            if (GroundCount(ground, e.X, e.Y, item) > 0) lying++;
            if (N(bag, item) > N(e.BagThen, item)) mine++;
        }
        return $"이 상자에 있던 것: {Contents(e.Items, BackItems)}. 지금 tile:{I(e.X)},{I(e.Y)} 둘레 바닥에 {I(lying)}종, {(e.BagThen != null ? "내 가방에 늘어난 것" : "내 가방에 있는 것")} {I(mine)}종.";
    }

    /// <summary>The place step's reason when its drop is there and the bag cannot take it.</summary>
    public static string NoRoom(FacilityGone g) => $"tile:{I(g.X)},{I(g.Y)} 둘레 바닥에 {g.Item}{StationIntentRules.I(g.Item)} 있으나 가방에 빈 칸이 없어 주울 수 없음";

    // ------------------------------------------------------------------ the ground

    static bool Round(FacilityDrop d, int x, int y) => Math.Abs(d.X - x) <= GroundTiles && Math.Abs(d.Y - y) <= GroundTiles;
    /// <summary>Which of the tiles a drop is of: the nearest that has it round it, the first of equally near ones (-1: none).</summary>
    public static int Nearest(FacilityDrop d, List<(int x, int y)> tiles)
    {
        int best = -1; float least = 0f;
        for (int i = 0; i < tiles.Count; i++)
        {
            float dx = d.X - tiles[i].x, dy = d.Y - tiles[i].y, far = dx * dx + dy * dy;
            if (Round(d, tiles[i].x, tiles[i].y) && (best < 0 || far < least)) { best = i; least = far; }
        }
        return best;
    }
    public static int GroundCount(List<FacilityDrop> ground, int x, int y, string item)
    {
        int n = 0;
        if (ground != null) foreach (var d in ground) if (d.Item == item && Round(d, x, y)) n += d.Count;
        return n;
    }
    /// <summary>The drops a place step of item in a base picks up when member's bag has none, each with its line: a drop is of the nearest line
    /// that waits for its item and has it round its tile — left out when that line is another base's or another member's plan has it.</summary>
    public static List<(FacilityDrop drop, FacilityGone line)> ForPlace(AIPlacedObjects book, List<FacilityDrop> ground, string item, string baseId, string member, Func<int, int, string> baseOf)
    {
        var l = new List<(FacilityDrop drop, FacilityGone line)>();
        if (book == null || ground == null || baseId == null) return l;
        var waits = book.Gone.FindAll(g => g.State == FacilityGone.Wait && g.Item == item); var tiles = waits.ConvertAll(g => (g.X, g.Y));
        foreach (var d in ground)
        {
            int i = d.Item == item ? Nearest(d, tiles) : -1; var line = i < 0 ? null : waits[i];
            if (line != null && (line.ClaimBy == "" || line.ClaimBy == member) && baseOf(line.X, line.Y) == baseId) l.Add((d, line));
        }
        return l;
    }

    /// <summary>The drops that are the contents of the chest e put back: what it held, round the tile it stood on, a drop of the nearest
    /// chest alone among the lines that wait — a line whose contents have its item, or whose facility the drop is. taken: a drop is another
    /// chest's put back before (none: it is not).</summary>
    public static List<FacilityDrop> ContentsOf(AIPlacedObjects book, List<FacilityDrop> ground, FacilityEvent e, Func<FacilityDrop, bool> taken)
    {
        var l = new List<FacilityDrop>();
        if (!e.ByMember || !e.Chest || e.Items == null || ground == null) return l;
        foreach (var d in ground)
        {
            if (!e.Items.ContainsKey(d.Item) || taken(d)) continue;
            var tiles = new List<(int x, int y)> { (e.X, e.Y) };
            foreach (var g in book.Gone) if (g.State == FacilityGone.Wait && (g.Item == d.Item || g.Items != null && g.Items.ContainsKey(d.Item))) tiles.Add((g.X, g.Y));
            if (Nearest(d, tiles) == 0) l.Add(d);
        }
        return l;
    }

    /// <summary>Which drops member goes for first when it places at (x, y): the one of that tile's own line, then those of the lines its plan has,
    /// then the others.</summary>
    public static int DropRank(FacilityGone line, string member, int x, int y) => line.X == x && line.Y == y ? 0 : line.ClaimBy != "" && line.ClaimBy == member ? 1 : 2;

    // ------------------------------------------------------------------ the answer

    /// <summary>"f12" of an answer's gone (what: forget) from member, whose plan has these places from now on. Null: the line is gone (forgot:
    /// its event), else why nothing changed — a line its own plan puts back stays, too.</summary>
    public static string Answer(AIPlacedObjects book, int n, string member, List<FacilityPlace> places, Func<int, int, string> baseOf, out FacilityEvent forgot)
    {
        forgot = null;
        var g = book.Gone.Find(l => l.N == n);
        if (g == null) return $"gone {Key(n)}: 이미 정리됨";
        if (g.ClaimBy != "" && g.ClaimBy != member) return $"gone {Key(n)}: {g.ClaimBy}의 계획에 놓기가 있음";
        if (Assign(book.Gone, places, baseOf, l => l.ClaimBy == "" || l.ClaimBy == member).Contains(g)) return $"gone {Key(n)}: 네 계획에 이 시설의 놓기가 있어 지우지 않음";
        book.Close(g);
        forgot = new FacilityEvent { Kind = FacilityChange.Forgot, N = g.N, Item = g.Item, X = g.X, Y = g.Y, ToX = g.X, ToY = g.Y, Who = member };
        return null;
    }

    // ------------------------------------------------------------------ whose plan has the placing

    /// <summary>A plan's place step (null: another step). name: an item as the answer wrote it → its own name. standing: the base the member
    /// works in (the outpost it stands in, else the main one); later: the plan was taken before now, so base and here are any base.</summary>
    public static FacilityPlace PlaceOf(PlanStep s, Func<string, string> name, Func<int, int, SiBase> baseAt, SiBase main, SiBase here, SiBase standing, bool later)
    {
        if (s == null || s.Do != "place" || string.IsNullOrEmpty(s.Item)) return null;
        var p = new FacilityPlace { Item = name(s.Item) ?? "", Count = Math.Max(1, s.Count) };
        string kind = AIPlaces.Parse(s.Where, out var r, out _) && r != null ? r.Kind : "base";
        if (kind == "base") p.Base = later ? FacilityPlace.AnyBase : standing?.Id;
        else if (kind == "here" && later) p.Base = FacilityPlace.AnyBase;
        else p.Base = StationIntentRules.BaseOfWhere(s.Where, baseAt, main, here)?.Id;
        if (AIPlaces.IsExactTile(kind, p.Count)) { p.Exact = true; p.X = r.X; p.Y = r.Y; }
        return p;
    }

    /// <summary>The lines that wait the places are for, one line a placing, of its base and item: an exact tile's own line first, the rest by
    /// number. may: the lines it can have (an exact place on the tile of one it cannot have is for that one all the same).</summary>
    public static List<FacilityGone> Assign(List<FacilityGone> lines, List<FacilityPlace> places, Func<int, int, string> baseOf, Func<FacilityGone, bool> may)
    {
        var got = new List<FacilityGone>();
        var left = places.ConvertAll(p => p.Count);
        for (int i = 0; i < places.Count; i++)
        {
            var p = places[i];
            var own = p.Exact ? lines.Find(g => g.State == FacilityGone.Wait && g.X == p.X && g.Y == p.Y && g.Item == p.Item) : null;
            if (own == null) continue;
            left[i]--;
            if (may(own) && !got.Contains(own)) got.Add(own);
        }
        foreach (var g in lines)
        {
            if (g.State != FacilityGone.Wait || got.Contains(g) || !may(g)) continue;
            string id = baseOf(g.X, g.Y);
            int i = id == null ? -1 : places.FindIndex(p => left[places.IndexOf(p)] > 0 && p.Item == g.Item && (p.Base == FacilityPlace.AnyBase || p.Base == id));
            if (i < 0) continue;
            left[i]--; got.Add(g);
        }
        return got;
    }

    /// <summary>member's plan src was taken with these place steps: the lines they are for that no other member has are its. The events (none:
    /// nothing changed).</summary>
    public static List<FacilityEvent> Claim(AIPlacedObjects book, string member, string src, List<FacilityPlace> places, Func<int, int, string> baseOf)
    {
        var ev = new List<FacilityEvent>();
        foreach (var g in Assign(book.Gone, places, baseOf, g => g.ClaimBy == "" || g.ClaimBy == member))
        {
            if (g.ClaimBy == member && g.ClaimSrc == src) continue;
            g.ClaimBy = member; g.ClaimSrc = src;
            ev.Add(new FacilityEvent { Kind = FacilityChange.Claim, N = g.N, Item = g.Item, X = g.X, Y = g.Y, ToX = g.X, ToY = g.Y, Who = member });
        }
        return ev;
    }
}
