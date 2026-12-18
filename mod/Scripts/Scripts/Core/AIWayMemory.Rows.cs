// The saved form of a memory (the member's way-memory.json): only the records that are let go by their evidence alone (live and
// tombstones), in plain arrays a record after another (an exit's mouth cells, the ring cells, the dead end's reasons spread out).
using System;
using System.Collections.Generic;

[Serializable]
public sealed class WayMemoryRows
{
    public int version = 1; public int nextId = 1;
    public int[] id = new int[0], kind = new int[0], x = new int[0], y = new int[0]; public float[] r = new float[0]; public bool[] blind = new bool[0]; public string[] key = new string[0];
    public int[] mouthN = new int[0], mouth = new int[0];   // per record its mouth count; x, y, dir each
    public int[] reason = new int[0]; public string[] sub = new string[0];
    public long[] ring = new long[0]; public bool[] ringKnown = new bool[0]; public int[] ringN = new int[0], ringAt = new int[0], ringTiles = new int[0];
    public int[] stateN = new int[0], state = new int[0]; public int[] seenAt = new int[0];
    public int[] whyN = new int[0], why = new int[0];
    public int[] fromX = new int[0], fromY = new int[0]; public bool[] fromKnown = new bool[0]; public int[] fromRoom = new int[0], fromRule = new int[0], placeRoom = new int[0];
    public bool[] inRange = new bool[0]; public int[] tool = new int[0]; public int[] needDamage = new int[0]; public long[] layer = new long[0]; public bool[] layerKnown = new bool[0];
    public int[] groundN = new int[0], ground = new int[0]; public int[] seed = new int[0], tileState = new int[0]; public string[] blocks = new string[0];
    public long[] firstUnix = new long[0], lastUnix = new long[0]; public int[] count = new int[0], acts = new int[0]; public string[] words = new string[0];
    public bool[] released = new bool[0]; public long[] releasedUnix = new long[0]; public string[] releasedBy = new string[0];
}

public sealed partial class AIWayMemory
{
    static bool Saved(WayFail r) => Reloads(r.Reason);
    public WayMemoryRows ToRows()
    {
        var all = new List<WayFail>(); foreach (var r in _live) if (Saved(r)) all.Add(r); foreach (var r in _released) if (Saved(r)) all.Add(r);
        int n = all.Count;
        var d = new WayMemoryRows { nextId = NextId, id = new int[n], kind = new int[n], x = new int[n], y = new int[n], r = new float[n], blind = new bool[n], key = new string[n],
            mouthN = new int[n], reason = new int[n], sub = new string[n], ring = new long[n], ringKnown = new bool[n], ringN = new int[n], ringTiles = new int[n], stateN = new int[n], seenAt = new int[n], whyN = new int[n],
            fromX = new int[n], fromY = new int[n], fromKnown = new bool[n], fromRoom = new int[n], fromRule = new int[n], placeRoom = new int[n], inRange = new bool[n], tool = new int[n], needDamage = new int[n], layer = new long[n], layerKnown = new bool[n],
            groundN = new int[n], seed = new int[n], tileState = new int[n], blocks = new string[n], firstUnix = new long[n], lastUnix = new long[n], count = new int[n], acts = new int[n], words = new string[n],
            released = new bool[n], releasedUnix = new long[n], releasedBy = new string[n] };
        var mouth = new List<int>(); var ringAt = new List<int>(); var state = new List<int>(); var why = new List<int>(); var ground = new List<int>();
        for (int i = 0; i < n; i++)
        {
            var w = all[i]; var p = w.Place; var e = w.Ev;
            d.id[i] = w.Id; d.kind[i] = (int)p.Kind; d.x[i] = p.X; d.y[i] = p.Y; d.r[i] = p.R; d.blind[i] = p.Blind; d.key[i] = p.Key ?? "";
            d.mouthN[i] = p.Mouth?.Length ?? 0; if (p.Mouth != null) foreach (var m in p.Mouth) { mouth.Add(m.x); mouth.Add(m.y); mouth.Add(m.dir); }
            d.reason[i] = (int)w.Reason; d.sub[i] = w.Sub ?? "";
            d.ring[i] = e.MapRing; d.ringKnown[i] = e.MapRingKnown; d.ringN[i] = e.RingAt?.Length ?? 0; if (e.RingAt != null) foreach (var c in e.RingAt) { ringAt.Add(c.x); ringAt.Add(c.y); } d.ringTiles[i] = e.RingTiles;
            d.stateN[i] = e.RingState?.Length ?? 0; if (e.RingState != null) foreach (var s in e.RingState) state.Add(s); d.seenAt[i] = e.SeenAt;
            d.whyN[i] = e.EndWhy?.Length ?? 0; if (e.EndWhy != null) foreach (var s in e.EndWhy) why.Add(s);
            d.fromX[i] = e.From.x; d.fromY[i] = e.From.y; d.fromKnown[i] = e.FromKnown; d.fromRoom[i] = e.FromRoom; d.fromRule[i] = (int)e.FromRule; d.placeRoom[i] = e.PlaceRoom; d.inRange[i] = e.InRange; d.tool[i] = e.Tool; d.needDamage[i] = e.NeedDamage;
            d.layer[i] = e.Layer; d.layerKnown[i] = e.LayerKnown; d.groundN[i] = e.Grounds?.Length ?? 0; if (e.Grounds != null) foreach (var g in e.Grounds) { ground.Add(g.x); ground.Add(g.y); ground.Add(g.ground); }
            d.seed[i] = e.Seed; d.tileState[i] = e.TileState; d.blocks[i] = e.Blocks ?? "";
            d.firstUnix[i] = w.FirstUnix; d.lastUnix[i] = w.LastUnix; d.count[i] = w.Count; d.acts[i] = w.Acts; d.words[i] = w.Words ?? "";
            d.released[i] = !w.Live; d.releasedUnix[i] = w.ReleasedUnix; d.releasedBy[i] = w.ReleasedBy ?? "";
        }
        d.mouth = mouth.ToArray(); d.ringAt = ringAt.ToArray(); d.state = state.ToArray(); d.why = why.ToArray(); d.ground = ground.ToArray();
        return d;
    }
    // a saved memory read back (its records' time begins now: none of them has a time cap); an array cut short gives its missing values their defaults
    public int FromRows(WayMemoryRows d, float now)
    {
        if (d == null || d.id == null) return 0;
        int n = 0, mi = 0, ri = 0, si = 0, wi = 0, gi = 0;
        T At<T>(T[] a, int i, T def) => a != null && i < a.Length ? a[i] : def;
        for (int i = 0; i < d.id.Length; i++)
        {
            var w = new WayFail { Id = d.id[i], Reason = (WayReason)At(d.reason, i, 0), Sub = At(d.sub, i, "") ?? "", At = now, CheckedAt = now,
                FirstUnix = At(d.firstUnix, i, 0L), LastUnix = At(d.lastUnix, i, 0L), Count = At(d.count, i, 1), Acts = At(d.acts, i, 0), Words = At(d.words, i, "") ?? "" };
            var p = new WayPlace { Kind = (WayPlaceKind)At(d.kind, i, 0), X = At(d.x, i, 0), Y = At(d.y, i, 0), R = At(d.r, i, 0f), Blind = At(d.blind, i, false), Key = At(d.key, i, "") ?? "" };
            int mn = At(d.mouthN, i, 0); var mouth = new (int, int, int)[mn];
            for (int k = 0; k < mn; k++, mi += 3) mouth[k] = (At(d.mouth, mi, 0), At(d.mouth, mi + 1, 0), At(d.mouth, mi + 2, -1));
            if (p.Kind == WayPlaceKind.Exit) p.Mouth = mouth;
            w.Place = p;
            var e = new WayEvidence { MapRing = At(d.ring, i, 0L), MapRingKnown = At(d.ringKnown, i, false), RingTiles = At(d.ringTiles, i, 0), SeenAt = At(d.seenAt, i, -1),
                From = (At(d.fromX, i, 0), At(d.fromY, i, 0)), FromKnown = At(d.fromKnown, i, false), FromRoom = At(d.fromRoom, i, 0), FromRule = (FromRule)At(d.fromRule, i, 0), PlaceRoom = At(d.placeRoom, i, 0),
                InRange = At(d.inRange, i, false), Tool = At(d.tool, i, -1), NeedDamage = At(d.needDamage, i, 0), Layer = At(d.layer, i, 0L), LayerKnown = At(d.layerKnown, i, false), Seed = At(d.seed, i, -1), TileState = (byte)At(d.tileState, i, 255), Blocks = At(d.blocks, i, "") ?? "" };
            int rn = At(d.ringN, i, 0); if (rn > 0) { e.RingAt = new (int, int)[rn]; for (int k = 0; k < rn; k++, ri += 2) e.RingAt[k] = (At(d.ringAt, ri, 0), At(d.ringAt, ri + 1, 0)); }
            int sn = At(d.stateN, i, 0); if (sn > 0) { e.RingState = new byte[sn]; for (int k = 0; k < sn; k++, si++) e.RingState[k] = (byte)At(d.state, si, 0); }
            int wn = At(d.whyN, i, 0); if (wn > 0) { e.EndWhy = new byte[wn]; for (int k = 0; k < wn; k++, wi++) e.EndWhy[k] = (byte)At(d.why, wi, 0); }
            int gn = At(d.groundN, i, 0); if (gn > 0) { e.Grounds = new (int, int, int)[gn]; for (int k = 0; k < gn; k++, gi += 3) e.Grounds[k] = (At(d.ground, gi, 0), At(d.ground, gi + 1, 0), At(d.ground, gi + 2, -1)); }
            w.Ev = e;
            if (!Reloads(w.Reason) || (int)p.Kind == 4 || _byId.ContainsKey(w.Id)) continue;
            _byId[w.Id] = w;
            if (At(d.released, i, false)) { w.ReleasedUnix = At(d.releasedUnix, i, 0L); w.ReleasedBy = At(d.releasedBy, i, "clear") ?? "clear"; w.ReleasedAt = now; if (w.ReleasedBy == "") w.ReleasedBy = "clear"; _released.Add(w); }
            else { _live.Add(w); Index(w, true); }
            n++;
        }
        NextId = Math.Max(NextId, Math.Max(d.nextId, 1));
        foreach (var w in _byId.Values) NextId = Math.Max(NextId, w.Id + 1);
        _released.Sort((a, b) => a.ReleasedUnix.CompareTo(b.ReleasedUnix));
        Dirty = false;
        return n;
    }
}
