// 상자분류정리 K3 (2026-11-15): the one place the chest sort reads the base stock table (basestock 06c5bd30) — which base a tile is of
// (AIShareBases.InBase through AIShare.BaseAt: the single base judgement) and that base's chest rows as Core SortChest rows with the
// table's Live / Stale facts. Kept thin on purpose: basestock is still being changed (KnownChests' errand chests, disabled entities, the
// Missed count — cause.md), so a later rebase conflicts here only. Read only while AITestSwitches.ChestSortActive (callers check).
//   - BaseAt(x, y, out b): the base the tile is in (nearest, main on a tie — AIShareBases.IndexAt over InBase); false outside every base
//   - Rows(baseId, out tableLive): the table's rows of that base (AIShare.BaseChestRows → AIBaseStock.Rows: BaseOf by the same rule);
//     tableLive = the base was read, its last ask found it loaded (not Stale). A row still counted Missed (once, not yet gone) stays a
//     row as it is (basestock's own rule: gone after MissedToRemove reads)
//   - NoteGone / chests are not touched here: K3 reads only.
using System;
using System.Collections.Generic;

public static class AIChestSortBase
{
    public static bool BaseAt(float x, float y, out ShareBase b) => AIShare.BaseAt(x, y, out b);

    public static List<SortChest> Rows(string baseId, out bool tableLive)
    {
        var l = new List<SortChest>();
        var st = AIBaseStockReader.State.Get(baseId);
        tableLive = st != null && st.Read && !st.Stale;
        foreach (var v in AIShare.BaseChestRows())
        {
            if (v == null || v.Row == null || v.Base != baseId) continue;
            var r = v.Row;
            var c = new SortChest { Key = r.Key, X = r.X, Y = r.Y, Opened = r.Opened, Live = v.Live, Slots = r.Slots, Free = r.Free };
            foreach (var kv in r.Items) if (kv.Value > 0) c.Items[kv.Key] = kv.Value;
            if (v.Live) c.ChangedMs = _changes.Note(c, v.ReadMs);   // K4 (5-4): ChangedMs from the read times, no basestock field
            l.Add(c);
        }
        return l;
    }

    // K5 (4-1): the base's own judgement of a tile (AIShareBases.InBase of that base — DepositChestIn's), and how old its table is (ChestTableAge:
    // its read time and now; None when never read) for the 'no chest' line (4-3-5)
    public static bool InBase(ShareBase b, int x, int y) => AIShareBases.InBase(b, x, y);
    // K5 (review-k5 L5): the table's version (+1 at every read / one-chest read / stale change — KnownChests' own cache key)
    public static int TableVer() => AIBaseStockReader.State.Ver;
    public static ChestTableAge TableAge(string baseId, long nowMs)
    {
        var st = AIBaseStockReader.State.Get(baseId);
        return st == null || !st.Read ? ChestTableAge.None : new ChestTableAge(true, st.ReadMs, nowMs);
    }

    // K7 (5-7): ms since the base's last read (-1: never read)
    public static long TableAgeMs(string baseId, long nowMs)
    {
        var st = AIBaseStockReader.State.Get(baseId);
        return st == null || !st.Read ? -1 : Math.Max(0, nowMs - st.ReadMs);
    }

    // K4 (5-4): the contents seen per row key (Core ChestChangeMark) — the world's, cleared with it (AIShare.ChestSortClear)
    private static readonly ChestChangeMark _changes = new ChestChangeMark();
    public static void Clear() => _changes.Clear();
}
