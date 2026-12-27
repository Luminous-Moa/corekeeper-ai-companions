// AIBagMatch — what one inventory step of the game moved from which holder into a bag, told from the counts before and after it.
// Unity-free (Tools/core-tests). An item is an object id and its variation. A holder is recorded as the source of an item only when what
// all the read holders lost of it is exactly what the bag gained; any other count (some of it fell again, some came from elsewhere, a
// holder could not be read after) leaves that item without a source, but for PartIn.
//   PartIn    less came in than left, and all that gave some of it are of one source: what came in is of that source
//   Made      one thing crafted into the bag with nothing else moving
//   Remains   a chest whose contents were read when it appeared: which of its items are still those and no others
using System.Collections.Generic;

public static class AIBagMatch
{
    /// <summary>One holder (a bag, a grave, a chest, an item on the ground) before and after the step.</summary>
    public sealed class Side
    {
        public readonly Dictionary<(int id, int variation), int> Before = new Dictionary<(int, int), int>(), After = new Dictionary<(int, int), int>();
        public bool Lost;   // not there any more after the step: what it lost is not known
        public void Clear() { Before.Clear(); After.Clear(); Lost = false; }
        public int Down((int id, int variation) item) => Of(Before, item) - Of(After, item);
    }

    public sealed class Row
    {
        public (int id, int variation) Item;
        public int In;        // the bag gained
        public int Out;       // the holders lost, together
        public int[] Lost;    // each holder's loss, in their order; null: a holder could not be read after
        public int[] Gave;    // each holder's part of what is recorded; null: left out
        public string Why = "";   // why it was left out ("": recorded)
    }

    /// <summary>Every item the bag gained or a holder lost, by id and variation.</summary>
    public static List<Row> Settle(Side bag, IReadOnlyList<Side> from)
    {
        var items = new List<(int id, int variation)>();
        foreach (var kv in bag.After) if (bag.Down(kv.Key) < 0) items.Add(kv.Key);
        bool lost = false;
        for (int i = 0; i < from.Count; i++)
        {
            lost |= from[i].Lost;
            foreach (var kv in from[i].Before) if ((from[i].Lost || from[i].Down(kv.Key) > 0) && !items.Contains(kv.Key)) items.Add(kv.Key);
        }
        items.Sort((a, b) => a.id != b.id ? a.id.CompareTo(b.id) : a.variation.CompareTo(b.variation));
        var rows = new List<Row>(items.Count);
        foreach (var item in items)
        {
            var row = new Row { Item = item, In = -bag.Down(item) };
            var gave = new int[from.Count];
            for (int i = 0; i < from.Count; i++) if (!from[i].Lost) { int n = from[i].Down(item); if (n > 0) { gave[i] = n; row.Out += n; } }
            if (!lost) row.Lost = gave;
            if (lost) row.Why = "a holder was gone after the step";
            else if (row.In <= 0) row.Why = "the bag has no more of it";
            else if (row.Out > row.In) row.Why = "more left than came in";
            else if (row.Out < row.In) row.Why = "more came in than left";
            else row.Gave = gave;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>Records what came in of an item that left its holders in a greater number. same: two holders are of one known source.</summary>
    public static void PartIn(Row row, System.Func<int, int, bool> same)
    {
        if (row.Lost == null || row.In <= 0 || row.Out <= row.In) return;
        int first = System.Array.FindIndex(row.Lost, n => n > 0), left = row.In;
        for (int i = first; i < row.Lost.Length; i++) if (row.Lost[i] > 0 && !same(first, i)) return;
        row.Gave = new int[row.Lost.Length]; row.Why = "";
        for (int i = first; i < row.Lost.Length; i++) left -= row.Gave[i] = System.Math.Min(left, row.Lost[i]);
    }

    /// <summary>What a holder (its index in the settled list) gave of every recorded item.</summary>
    public static Dictionary<(int id, int variation), int> GaveOf(IReadOnlyList<Row> rows, int holder)
    {
        var d = new Dictionary<(int, int), int>();
        foreach (var r in rows) if (r.Gave != null && r.Gave[holder] > 0) d[r.Item] = r.Gave[holder];
        return d;
    }

    /// <summary>What one craft of `id` (asked for `count`) put into a bag nothing else was moved into; false: the counts do not say so.</summary>
    public static bool Made(Side bag, int id, int count, out (int id, int variation) item, out int n)
    {
        item = default; n = 0;
        foreach (var kv in bag.After)
        {
            int up = -bag.Down(kv.Key);
            if (up <= 0) continue;
            if (n > 0 || kv.Key.id != id) { n = 0; return false; }
            item = kv.Key; n = up;
        }
        return n > 0 && n >= count;
    }

    /// <summary>What is left of a holder's contents as they were read at one moment. An item whose count is not what is left of it
    /// (something was put in or taken out unseen) is not known to be of them any more, from then on.</summary>
    public sealed class Remains
    {
        readonly Dictionary<(int id, int variation), int> _left = new Dictionary<(int, int), int>();
        public int Kinds => _left.Count;
        public Remains(Dictionary<(int id, int variation), int> contents) { foreach (var kv in contents) if (kv.Value > 0) _left[kv.Key] = kv.Value; }
        public bool Has((int id, int variation) item) => _left.ContainsKey(item);
        /// <summary>Before a step: its counts against what should be left. into / outOf: the items the step may put into it and take out of
        /// it; one that is both is not known from the counts, so not known to be of them any more. The others are untouched by it.</summary>
        public void Check(Side holder, ICollection<(int id, int variation)> into, ICollection<(int id, int variation)> outOf)
        {
            foreach (var item in new List<(int id, int variation)>(_left.Keys)) if (Of(holder.Before, item) != _left[item] || into.Contains(item) && outOf.Contains(item)) _left.Remove(item);
        }
        /// <summary>After the step: what left it is taken off; more than before was put in.</summary>
        public void Settle(Side holder)
        {
            if (holder.Lost) { _left.Clear(); return; }
            foreach (var item in new List<(int id, int variation)>(_left.Keys))
            {
                int down = holder.Down(item), left = _left[item] - down;
                if (down < 0 || left <= 0) _left.Remove(item); else _left[item] = left;
            }
        }
    }

    // Tracks remaining original reward quantities in a boss chest without clearing entries when extra copies are stored.
    public sealed class RewardRemains
    {
        readonly Dictionary<(int id, int variation), int> _left = new Dictionary<(int, int), int>();
        public int Kinds => _left.Count;
        public RewardRemains(Dictionary<(int id, int variation), int> contents)
        {
            if (contents == null) return;
            foreach (var kv in contents) if (kv.Value > 0) _left[kv.Key] = kv.Value;
        }
        public int LeftOf((int id, int variation) item) => _left.TryGetValue(item, out int n) ? n : 0;
        public void Settle(Side holder)
        {
            if (holder == null || holder.Lost) { _left.Clear(); return; }
            foreach (var item in new List<(int id, int variation)>(_left.Keys))
            {
                int after = Of(holder.After, item);
                if (after <= 0) { _left.Remove(item); continue; }
                int down = holder.Down(item);
                if (down > 0)
                {
                    int left = _left[item] - down;
                    if (left <= 0) _left.Remove(item);
                    else _left[item] = left;
                }
            }
        }
    }

    static int Of(Dictionary<(int id, int variation), int> d, (int id, int variation) item) => d.TryGetValue(item, out int n) ? n : 0;
}
