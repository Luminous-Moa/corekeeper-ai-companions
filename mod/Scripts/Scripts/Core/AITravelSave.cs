// AITravelSave — one save of the observed map (travel-memory.json) as arrays, and its JSON.
// - The main thread takes a snapshot, fills the first Count cells and posts it; the writer thread writes it and gives it
//   back when its last use is over (AIRecordWriter.Replace, done). One given back is kept for the next save (Take).
// - Write: the text JsonUtility makes of AITravel.MemoryData. The cells' four fields come from the arrays; the version and
//   the rest are JsonUtility's own text of the same data without cells (small).
// Unity-free (Tools/core-tests TravelSaveTests).
using System;
using System.IO;
using System.Threading;

public sealed class AITravelSave
{
    // Longer than Count: only the first Count cells (twice that in Xy) belong to this save.
    public int Count;
    public int[] Xy = Array.Empty<int>();       // x, y per cell
    public bool[] Walk = Array.Empty<bool>();
    public char[] Why = Array.Empty<char>(), Mat = Array.Empty<char>();   // AIMapWhy's characters: never one JSON escapes

    private static AITravelSave _spare;

    // The spare one, or a new one while the last save is still being written. Nobody else holds it until Return.
    public static AITravelSave Take(int count)
    {
        var s = Interlocked.Exchange(ref _spare, null) ?? new AITravelSave();
        if (s.Walk.Length < count)
        {
            int cap = count + count / 8;   // the map grows between saves
            s.Xy = new int[cap * 2]; s.Walk = new bool[cap]; s.Why = new char[cap]; s.Mat = new char[cap];
        }
        s.Count = count;
        return s;
    }
    // Any thread, once per Take, after the last use. Dropped when a spare is there already.
    public static void Return(AITravelSave s) => Interlocked.CompareExchange(ref _spare, s, null);
    // Leaving the world: the spare goes; one still being written is not touched.
    public static void ClearSpare() => Interlocked.Exchange(ref _spare, null);

    private const string ToXy = "{\"version\":6,\"xy\":[", ToWalk = "],\"walk\":[", ToWhy = "],\"why\":\"", ToMat = "\",\"mat\":\"", ToRest = "\",";
    // how JsonUtility's text of a save without cells starts
    public const string Head = ToXy + ToWalk + ToWhy + ToMat + ToRest;

    // Reads the snapshot only, so a retried write gives the same text. noCells: JsonUtility's text of the save without
    // cells. Returns the number of characters written.
    public static long Write(TextWriter w, AITravelSave s, string noCells)
    {
        if (noCells == null || !noCells.StartsWith(Head, StringComparison.Ordinal)) throw new FormatException("travel save: the text without cells does not start as expected");
        var o = new Out { W = w, Buf = new char[4096] };
        o.Put(ToXy, 0);
        for (int i = 0; i < s.Count * 2; i++) { if (i > 0) o.Put(','); o.Put(s.Xy[i]); }
        o.Put(ToWalk, 0);
        for (int i = 0; i < s.Count; i++) { if (i > 0) o.Put(','); o.Put(s.Walk[i] ? "true" : "false", 0); }
        o.Put(ToWhy, 0);
        o.Put(s.Why, s.Count);
        o.Put(ToMat, 0);
        o.Put(s.Mat, s.Count);
        o.Put(ToRest, 0);
        o.Put(noCells, Head.Length);
        o.Flush();
        return o.Total;
    }

    // Characters gathered in one buffer: no string per number.
    private struct Out
    {
        public TextWriter W; public char[] Buf; public long Total;
        private int _n;
        public void Put(char c) { if (_n == Buf.Length) Flush(); Buf[_n++] = c; }
        public void Put(string t, int from) { for (int i = from; i < t.Length; i++) Put(t[i]); }
        public void Put(char[] a, int count) { Flush(); W.Write(a, 0, count); Total += count; }
        public void Put(int v)
        {
            long u = v;
            if (u < 0) { Put('-'); u = -u; }
            long unit = 1;
            while (u / unit >= 10) unit *= 10;
            for (; unit > 0; unit /= 10) Put((char)('0' + u / unit % 10));
        }
        public void Flush() { if (_n > 0) W.Write(Buf, 0, _n); Total += _n; _n = 0; }
    }
}
