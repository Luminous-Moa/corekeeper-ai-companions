// AIBaseAreaGrowMarks — the tiles hit or mined near the base (a person's swing seen on the server: HumanTileHitObservationSystem; a
// member's mined wall: MineSkill.Done) waiting for the base range's grow round (AIBaseArea.GrowFrame, Core AIBaseAreaGrow.Count).
// System only (no other Core type): Tools/gather-tests/native compiles AIMineSkill.cs with this file.
//   Add      a tile once a batch (the same tile again: one mark), by "human" | "ai"; past Cap marks are dropped and counted (Over)
//   Due      WaitSec since the batch's first mark
//   Take     the batch (its tiles in the order marked, its bys, the marks dropped past Cap), the queue emptied
//   Requeue  a tile still closed at the round, put back once; closed again at the next round: dropped
using System.Collections.Generic;

public sealed class GrowMarkBatch
{
    public readonly List<(int x, int y)> Tiles = new List<(int x, int y)>();
    public readonly List<string> Bys = new List<string>();
    public int Over;
}

public static class AIBaseAreaGrowMarks
{
    public const int Cap = 4096;
    public const float WaitSec = 5f;

    static readonly List<(int x, int y)> _tiles = new List<(int x, int y)>();
    static readonly HashSet<(int x, int y)> _seen = new HashSet<(int x, int y)>();
    static readonly List<string> _bys = new List<string>();
    static readonly HashSet<(int x, int y)> _again = new HashSet<(int x, int y)>();       // put back in this batch
    static readonly HashSet<(int x, int y)> _takenAgain = new HashSet<(int x, int y)>();  // put back in the batch taken last
    static float _first = -1f;
    static int _over;

    public static int Count => _tiles.Count;

    /// <summary>A tile marked (now: Time.realtimeSinceStartup). False: the same tile already waits, or the queue is full (counted).</summary>
    public static bool Add(int x, int y, string by, float now)
    {
        if (_seen.Contains((x, y))) { AddBy(by); return false; }
        if (_tiles.Count >= Cap) { _over++; return false; }
        _seen.Add((x, y)); _tiles.Add((x, y)); AddBy(by);
        if (_first < 0f) _first = now;
        return true;
    }
    static void AddBy(string by) { if (!string.IsNullOrEmpty(by) && !_bys.Contains(by)) _bys.Add(by); }

    /// <summary>WaitSec passed since the batch's first mark (no mark: false).</summary>
    public static bool Due(float now) => _tiles.Count > 0 && _first >= 0f && now - _first >= WaitSec;

    /// <summary>The batch, the queue emptied.</summary>
    public static GrowMarkBatch Take()
    {
        var b = new GrowMarkBatch { Over = _over };
        b.Tiles.AddRange(_tiles); b.Bys.AddRange(_bys);
        _takenAgain.Clear(); _takenAgain.UnionWith(_again);
        _tiles.Clear(); _seen.Clear(); _bys.Clear(); _again.Clear(); _first = -1f; _over = 0;
        return b;
    }

    /// <summary>The marks still closed at the round put back once (by "again"); one put back already: dropped. Returns how many went back.</summary>
    public static int Requeue(IEnumerable<(int x, int y)> tiles, float now)
    {
        if (tiles == null) return 0;
        int n = 0;
        foreach (var t in tiles)
        {
            if (_takenAgain.Contains(t)) continue;
            if (Add(t.x, t.y, "again", now)) { _again.Add(t); n++; }
        }
        return n;
    }

    public static void Clear()
    {
        _tiles.Clear(); _seen.Clear(); _bys.Clear(); _again.Clear(); _takenAgain.Clear(); _first = -1f; _over = 0;
    }
}
