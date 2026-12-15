// AINoWay — why a walk found no way, from this character's own walk map (AITravel's map and AIMapWhy), searched once more when
// the walk fails: how far the known ground reaches toward the goal, and what stands between it and the goal — the shell around
// the goal that faces the reached ground: the tiles next to the reached ground that the goal reaches through ground the walk did
// not reach, within the closest reached tile's distance of the goal (AINoWay.Facts). Anything else beside the reached ground (round
// the start, past the shell) is not between them and is not said. The game's own path search gives no such facts; when this map
// does connect, that is said as it is; when no such tile is found, that is said. Facts only, no advice. Unity-free (core-tests NW).
//
// What the model reads and what the keys read are made apart from the same facts: the words name the kinds actually met
// (VisibleHead, Text); the keys (the repeat check, the failure report's groups, the candidate failure memory) take KeyWords —
// the lead and one broad kind (water, lava or a pit right beside the closest reached tile, or anything else) that a passing
// critter, a wall seen or remembered, other tiles or a far water tile do not change (AIWalkStep.Words keeps them with the
// skill's reason, AISkill.FailKey).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum NoWayBlock { Unseen, Wall, BaseWall, Root, Water, Lava, Pit, Object, Critter, Door, Other }

public sealed class NoWayFacts
{
    public (int x, int y) Start, Goal, Closest;
    public double CloseDist, StartDist;
    public int Reached;
    public bool Capped, MapConnects;
    public bool Failed;   // the map could not be read (an error): nothing else is known
    public (NoWayBlock kind, string name, string note) GoalBlock;   // the goal tile itself when it is not walkable
    public bool GoalOpen = true;
    public bool WaterBeside;   // water, lava or a pit next to the closest reached tile (or the goal tile is one): the key's broad kind
    public readonly List<(NoWayBlock kind, string name, string note, List<(int x, int y)> tiles)> Blocks = new List<(NoWayBlock, string, string, List<(int, int)>)>();
    public const int TilesShown = 3, KindsShown = 3;

    public static string Word(NoWayBlock k)
    {
        switch (k)
        {
            case NoWayBlock.Unseen: return "아직 못 본 땅"; case NoWayBlock.Wall: return "벽"; case NoWayBlock.BaseWall: return "기지 벽";
            case NoWayBlock.Root: return "큰 뿌리"; case NoWayBlock.Water: return "물"; case NoWayBlock.Lava: return "용암"; case NoWayBlock.Pit: return "구덩이";
            case NoWayBlock.Object: return "물체"; case NoWayBlock.Critter: return "작은 생물"; case NoWayBlock.Door: return "지나갈 수 없는 문";
            default: return "걸을 수 없는 칸";
        }
    }
    public static bool Watery(NoWayBlock k) => k == NoWayBlock.Water || k == NoWayBlock.Lava || k == NoWayBlock.Pit;
    // the kinds met on the goal's side, nearest first, each once ("벽·아직 못 본 땅"; a few, then "등")
    public string KindWords
    {
        get
        {
            var l = new List<string>();
            foreach (var b in Blocks) { string w = Word(b.kind); if (!l.Contains(w)) l.Add(w); }
            return l.Count <= KindsShown ? string.Join("·", l) : string.Join("·", l.GetRange(0, KindsShown)) + " 등";
        }
    }
    // what the words say in the bracket after the lead: what was met, as met
    public string What
    {
        get
        {
            if (Failed) return "걷기 지도로 까닭을 읽지 못함";
            if (MapConnects) return "내 지도로는 이어지지만 걸음은 막힘";
            if (Blocks.Count > 0) return "막는 것: " + KindWords;
            if (!GoalOpen) return "목적지 칸이 " + Word(GoalBlock.kind);
            return "막는 칸을 찾지 못함";
        }
    }
    // the key's broad kind (never shown): "물" or "막힘"
    public string KeyKind => !Failed && !MapConnects && (WaterBeside || !GoalOpen && Watery(GoalBlock.kind)) ? "물" : "막힘";
    public string Lead = "길 없음";   // the caller's own words ("길 없음", "목적지로 이어지는 길을 찾지 못함")
    public string VisibleHead => $"{Lead}({What})";
    public string KeyWords => $"{Lead}[{KeyKind}]";
    // the walk's FailReason: the head, then (after prefix, e.g. "문 2개를 지난 뒤에도 ") this failure's facts
    public string Reason(string lead, string prefix = "", int maxChars = 400)
    {
        Lead = lead ?? "";
        string head = VisibleHead + " — " + prefix;
        return head + Text(Math.Max(80, maxChars - head.Length));
    }
    // every tile of what blocks (the farm skill gathers them over the tiles of one cause)
    public IEnumerable<(int x, int y)> BlockTiles { get { foreach (var b in Blocks) foreach (var t in b.tiles) yield return t; } }
    static string T((int x, int y) t) => $"({t.x},{t.y})";
    static string D(double d) => Math.Round(d).ToString("F0", CultureInfo.InvariantCulture);
    // tiles false: the kinds with their names and notes only (no count, no tiles) — what several nearby goals behind the same block share.
    // shown: the nearest this many blocks, the rest counted ("외 n종"); -1 every one
    string BlockText(bool tiles = true, int shown = -1)
    {
        var parts = new List<string>();
        int n = shown < 0 ? Blocks.Count : Math.Min(shown, Blocks.Count);
        for (int k = 0; k < n; k++)
        {
            var b = Blocks[k];
            var s = new StringBuilder(Word(b.kind));
            if (!string.IsNullOrEmpty(b.name)) s.Append(' ').Append(b.name);
            if (tiles)
            {
                s.Append(' ').Append(b.tiles.Count).Append("칸");
                for (int i = 0; i < b.tiles.Count && i < TilesShown; i++) s.Append(' ').Append(T(b.tiles[i]));
                if (b.tiles.Count > TilesShown) s.Append(" 외 ").Append(b.tiles.Count - TilesShown).Append("칸");
            }
            if (!string.IsNullOrEmpty(b.note)) s.Append('(').Append(b.note).Append(')');
            parts.Add(s.ToString());
        }
        string text = string.Join("; ", parts);
        return n < Blocks.Count ? text + $" 외 {Blocks.Count - n}종" : text;
    }
    // lead, the blocks' kinds and tail within maxChars: every block, else the nearest ones and the rest counted ("외 n종"); one block
    // at least, never cut inside
    string FitKinds(string lead, string tail, int maxChars)
    {
        for (int n = Blocks.Count; n > 1; n--) { string s = lead + BlockText(false, n) + tail; if (s.Length <= maxChars) return s; }
        return lead + BlockText(false, 1) + tail;
    }
    string GoalText() => GoalOpen ? "" : $"목적지 칸 {T(Goal)} 자체가 {Word(GoalBlock.kind)}{(string.IsNullOrEmpty(GoalBlock.name) ? "" : " " + GoalBlock.name)}{(string.IsNullOrEmpty(GoalBlock.note) ? "" : "(" + GoalBlock.note + ")")}";
    string CapText() => Capped ? $"찾기를 {Reached}칸에서 멈춤(그 너머는 보지 않음)" : "";
    // this failure's facts. Over maxChars the less needed goes first: the block tiles, then the farthest blocks whole (counted
    // "외 n종"); nothing is cut inside — the reach, the goal tile and the search's limit stay
    public string Text(int maxChars = 360)
    {
        if (Failed) return "걷기 지도로 까닭을 읽지 못함(진단 중 오류)";
        if (MapConnects) return "목적지 " + T(Goal) + "까지 내가 보거나 지나간 칸이 이어져 있음(물체가 막았거나 지도가 지금과 다를 수 있음)" + (Capped ? ". " + CapText() : "");
        var head = new StringBuilder(Reached <= 1 ? $"내가 보거나 지나간 칸으로는 서 있는 {T(Start)}에서 더 나아갈 수 없고, 목적지 {T(Goal)}까지 직선 {D(StartDist)}칸"
            : $"내가 보거나 지나간 칸으로는 {T(Closest)}까지 갈 수 있고, 거기서 목적지 {T(Goal)}까지 직선 {D(CloseDist)}칸");
        if (Capped) head.Append(". ").Append(CapText());
        string g = GoalText(); if (g != "") head.Append(". ").Append(g);
        head.Append(". 목적지 쪽을 막는 것: ");
        if (Blocks.Count == 0) return head + $"찾지 못함(목적지에서 {D(CloseDist + 1)}칸 안에, 닿은 칸에 붙은 막힌 칸 없음)";
        string full = head + BlockText(true);
        return full.Length <= maxChars ? full : FitKinds(head.ToString(), "", maxChars);
    }
    // the words for one farm tile's walk: what blocks, without the tiles (the farm skill says the reached and the blocking tiles once
    // per cause, TileFailures) nor the distance to its own stand — several tiles behind the same block read the same. Over maxChars
    // the farthest blocks go whole (counted "외 n종"), nothing is cut inside
    public string ShortText(int maxChars = 200)
    {
        if (Failed) return "걷기 지도로 까닭을 읽지 못함(진단 중 오류)";
        if (MapConnects) return "내 지도로는 이어지지만 걸음은 막힘(물체가 막았거나 지도가 지금과 다를 수 있음)";
        var s = new StringBuilder();
        if (Reached <= 1) s.Append("서 있던 칸에서 더 나아갈 수 없음, ");   // the tile is the cause's place (TileFailures)
        string g = GoalText(); if (g != "") s.Append(g).Append(", ");
        s.Append("사이를 막는 것 ");
        string tail = Capped ? $", 찾기 {Reached}칸에서 멈춤" : "";
        return Blocks.Count == 0 ? s + "찾지 못함" + tail : FitKinds(s.ToString(), tail, maxChars);
    }
}

// The ground this character's walk map reaches from one tile (the search without a goal, up to maxCells), kept for the failures that
// follow from the same tile under the same walk rule in a short time (a farm run's tiles fail one after another from where the body
// stands). What holds a border tile is read once and kept with it.
public sealed class NoWayReach
{
    public (int x, int y) From, FirstGoal;
    public int Rule;   // which walk rule made it (the caller's number): another rule searches again
    public readonly HashSet<(int x, int y)> Seen = new HashSet<(int, int)>();
    public readonly List<(int x, int y)> Border = new List<(int, int)>();
    public readonly HashSet<(int x, int y)> BorderSet = new HashSet<(int, int)>();
    public int Reached;
    public bool Capped;
    public float At;
    public readonly Dictionary<(int x, int y), (NoWayBlock kind, string name, string note)> Held = new Dictionary<(int, int), (NoWayBlock, string, string)>();
}

public static class AINoWay
{
    public const int MaxCells = 4000;
    public const float ReuseSeconds = 1f;   // a reach is used again from the same tile within this time
    public const int ShellCells = 2000;     // the goal's shell search (Facts) takes at most this many tiles
    static readonly (int x, int y)[] Dirs = { (1, 0), (-1, 0), (0, 1), (0, -1) };
    static double Dist((int x, int y) a, (int x, int y) b) { double dx = a.x - b.x, dy = a.y - b.y; return Math.Sqrt(dx * dx + dy * dy); }

    public static NoWayReach Explore((int x, int y) from, (int x, int y) goal, int rule, Func<(int x, int y), bool> open, float now = 0f, int maxCells = MaxCells)
    {
        var r = new NoWayReach { From = from, FirstGoal = goal, Rule = rule, At = now };
        r.Seen.Add(from);
        var queue = new Queue<(int x, int y)>(); queue.Enqueue(from);
        while (queue.Count > 0)
        {
            if (r.Reached >= maxCells) { r.Capped = true; break; }
            var at = queue.Dequeue(); r.Reached++;
            foreach (var dir in Dirs)
            {
                var n = (at.x + dir.x, at.y + dir.y);
                if (r.Seen.Contains(n)) continue;
                if (open(n)) { r.Seen.Add(n); queue.Enqueue(n); }
                else if (r.BorderSet.Add(n)) r.Border.Add(n);
            }
        }
        return r;
    }
    // whether a kept reach stands for a failure now: the same tile and walk rule, soon after, and the first goal's own tile (a walk
    // rule may open its goal tile) not part of the ground it reached — unless it is this goal too
    public static bool Reusable(NoWayReach r, (int x, int y) from, (int x, int y) goal, int rule, float now)
        => r != null && r.From == from && r.Rule == rule && now >= r.At && now - r.At <= ReuseSeconds && (r.FirstGoal == goal || !r.Seen.Contains(r.FirstGoal));

    /// <summary>The facts for one goal from a reach: the closest reached tile, whether the reach comes within tolerance of the goal,
    /// the goal tile itself, and what holds the border tiles on the goal's side (classify, read once per tile and kept).</summary>
    public static NoWayFacts Facts(NoWayReach r, (int x, int y) goal, float tolerance, Func<(int x, int y), bool> open, Func<(int x, int y), (NoWayBlock kind, string name, string note)> classify)
    {
        var f = new NoWayFacts { Start = r.From, Goal = goal, Closest = r.From, StartDist = Dist(r.From, goal), Reached = r.Reached, Capped = r.Capped };
        f.CloseDist = f.StartDist;
        double reach = Math.Max(0.0, tolerance) + 1e-6;
        foreach (var t in r.Seen) { double d = Dist(t, goal); if (d < f.CloseDist || d == f.CloseDist && (t.x < f.Closest.x || t.x == f.Closest.x && t.y < f.Closest.y)) { f.CloseDist = d; f.Closest = t; } }
        if (f.CloseDist <= reach) { f.MapConnects = true; return f; }
        (NoWayBlock, string, string) Held((int x, int y) t) { if (!r.Held.TryGetValue(t, out var c)) r.Held[t] = c = classify(t); return c; }
        if (!open(goal)) { f.GoalOpen = false; f.GoalBlock = Held(goal); }
        // the shell around the goal facing the reach: from the goal through the ground the walk did not reach, within the closest
        // reached tile's distance (+1) of the goal, each border tile met is kept and not gone through
        var picked = new List<(int x, int y)>();
        double radius = f.CloseDist + 1.0;
        var met = new HashSet<(int, int)> { goal };
        var shell = new Queue<(int x, int y)>(); shell.Enqueue(goal);
        int cells = 0;
        while (shell.Count > 0 && cells++ < ShellCells)
        {
            var at = shell.Dequeue();
            foreach (var dir in Dirs)
            {
                var n = (at.x + dir.x, at.y + dir.y);
                if (!met.Add(n) || Dist(n, goal) > radius || r.Seen.Contains(n)) continue;
                if (r.BorderSet.Contains(n)) picked.Add(n); else shell.Enqueue(n);
            }
        }
        picked.Sort((a, b) => { int c = Dist(a, goal).CompareTo(Dist(b, goal)); return c != 0 ? c : a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y); });
        foreach (var n in picked)
        {
            var c = Held(n);
            if (NoWayFacts.Watery(c.Item1) && Math.Abs(n.x - f.Closest.x) + Math.Abs(n.y - f.Closest.y) == 1) f.WaterBeside = true;
            int i = f.Blocks.FindIndex(b => b.kind == c.Item1 && b.name == (c.Item2 ?? "") && b.note == (c.Item3 ?? ""));
            if (i < 0) f.Blocks.Add((c.Item1, c.Item2 ?? "", c.Item3 ?? "", new List<(int x, int y)> { n }));
            else f.Blocks[i].tiles.Add(n);
        }
        return f;
    }
    public static NoWayFacts Unread((int x, int y) from, (int x, int y) goal) => new NoWayFacts { Start = from, Goal = goal, Closest = from, Failed = true };
}
