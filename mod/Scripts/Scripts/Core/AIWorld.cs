// Live preparation window and the canonical values kept in calculation records.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public interface IAIWorld
{
    /// <summary>The canonical text of a key; null when this world has no value for it.</summary>
    string Get(string key);
}

/// <summary>How a key is pinned within one preparation (2.4).</summary>
public enum AIWorldKeyKind { Snapshot = 0, Mod = 1, Ecs = 2 }

/// <summary>Typed reads over the canonical text; the one place the text is parsed.</summary>
public static class AIW
{
    public static string S(this IAIWorld w, string key, string def = "") => w.Get(key) ?? def;
    public static bool B(this IAIWorld w, string key, bool def = false) { var s = w.Get(key); return s == null ? def : s == "1"; }
    public static int I(this IAIWorld w, string key, int def = 0) { var s = w.Get(key); return s == null ? def : int.Parse(s, CultureInfo.InvariantCulture); }
    public static long L(this IAIWorld w, string key, long def = 0) { var s = w.Get(key); return s == null ? def : long.Parse(s, CultureInfo.InvariantCulture); }
    public static float F(this IAIWorld w, string key, float def = 0f) { var s = w.Get(key); return s == null ? def : AIFmt.ParseRaw(s); }

    // canonical text of the value kinds (the live side writes with these)
    public static string Text(bool v) => v ? "1" : "0";
    public static string Text(int v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Text(long v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Text(float v) => AIFmt.Raw(v);
    public static string Text(string v) => v ?? "";
}

/// <summary>The registry of known keys and their pin kind; each area partial adds its own (AIWorld.Common.cs, …).</summary>
public static partial class AIWorldKeys
{
    static readonly Dictionary<string, AIWorldKeyKind> _kinds = new Dictionary<string, AIWorldKeyKind>(StringComparer.Ordinal);
    static readonly object _lock = new object();
    static bool _ready;

    static void Add(string key, AIWorldKeyKind kind) { _kinds[key] = kind; }

    static void Ensure()
    {
        if (_ready) return;
        lock (_lock)
        {
            if (_ready) return;
            RegisterCommon();
            _ready = true;
        }
    }

    /// <summary>The pin kind of a key; an unknown key is an ECS read (pinned at its first read).</summary>
    public static AIWorldKeyKind Kind(string key)
    {
        Ensure();
        if (_kinds.TryGetValue(key, out var k)) return k;
        // S0w wide keys by prefix (AIWorldKeys.Wide): the observation snapshot, the memory journal, the tiles (a tile in
        // the view rectangle is pinned at the observation, one outside it at its first read)
        if (key.StartsWith(Wide.State, StringComparison.Ordinal) || key.StartsWith(Wide.Obs, StringComparison.Ordinal)) return AIWorldKeyKind.Snapshot;
        if (key.StartsWith(Wide.Mem, StringComparison.Ordinal)) return AIWorldKeyKind.Mod;
        return AIWorldKeyKind.Ecs;
    }

    /// <summary>
    /// The wide W keys of S0w (설계 3판 2.3): "s:<AIWFields key>" an S field of the per-character state, "w." a fact of
    /// the observation (w.me.*, w.bag.*, w.ent.*, w.view.*, w.time.*, w.set.*), "mem:<AIWFields key>|<entry>" an entry of
    /// an M field at the observation's memRev, "tile:x,y" a tile's layers ("type.set,…"; in view: at the observation).
    /// </summary>
    public static class Wide
    {
        public const string State = "s:", Obs = "w.", Mem = "mem:", Tile = "tile:";
        public static string StateKey(string field) => State + field;
        public static string MemKey(string field, string entry) => Mem + field + "|" + (entry ?? "");
        public static string TileKey(int x, int y) => Tile + x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture);
        public static string TileEntry(int x, int y) => x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture);
        /// <summary>"tile:x,y" → (x, y); false for another key.</summary>
        public static bool ParseTile(string key, out int x, out int y)
        {
            x = y = 0;
            if (key == null || !key.StartsWith(Tile, StringComparison.Ordinal)) return false;
            int c = key.IndexOf(',', Tile.Length);
            return c > 0 && int.TryParse(key.Substring(Tile.Length, c - Tile.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
                && int.TryParse(key.Substring(c + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
        }
    }

    /// <summary>Every registered key of a kind, ordinal order (the live side captures the snapshot keys at the observation).</summary>
    public static List<string> All(AIWorldKeyKind kind)
    {
        Ensure();
        var l = new List<string>();
        foreach (var kv in _kinds) if (kv.Value == kind) l.Add(kv.Key);
        l.Sort(StringComparer.Ordinal);
        return l;
    }
}

/// <summary>The observation snapshot, first reads and calculation references of a preparation.</summary>
public sealed class AIWorldRecord
{
    // 1 (S0b): obs, reads, calc, memRev, pinOff. 2 (S0w): the tile view (rect, rev at the observation, rev at the
    // send, the out-of-view first reads that differ from the journal then), the previous-scene references, the marks.
    // 3 (S0 code review F9): the game's journal hashes at the scene's revisions (hash: mem, state, tile, tileEnd), so the
    // replay can tell a journal it built from the file that differs from the one the game had (wjournal(X)).
    // 4 (S0 실기 중단판 2차 수정): a state field in the state journal may be split into entries (AIWStateParts: marker
    // + "s:<field>|<entry>"), never cut at 32 KB; a field over the hard cap is marked truncated(field). A version-3 W
    // reads the same (its fields are whole texts; big(field) marks a cut one).
    public const int Version = 4;
    public readonly SortedDictionary<string, string> Obs = new SortedDictionary<string, string>(StringComparer.Ordinal);
    public readonly List<KeyValuePair<string, string>> Reads = new List<KeyValuePair<string, string>>();
    public readonly List<AICalcRef> Calc = new List<AICalcRef>();
    public long MemRev = -1;
    public bool PinOff;   // Legacy records can contain a sequence of unpinned reads.
    // S0w: the tiles. In the view rectangle [X0..X1]×[Y0..Y1] a tile answers the tile journal at TileRev (its value at
    // the observation); outside it at TileRevEnd (its first read, recorded in the journal by then) unless TileOverride
    // has it (a first read the journal had changed again by the send). TileRev < 0: no tiles recorded.
    public long TileRev = -1, TileRevEnd = -1;
    // S0w (2.11): the per-character state's S fields are in the play's state journal; the scene names its observation's revision
    public long StateRev = -1;
    public int X0, Y0, X1, Y1;
    public readonly SortedDictionary<string, string> TileOverride = new SortedDictionary<string, string>(StringComparer.Ordinal);
    // S0w (2.7): previous-scene references, name → "<scene id>|<choice key>" (held, queued, running skill's choice …)
    public readonly SortedDictionary<string, string> Prev = new SortedDictionary<string, string>(StringComparer.Ordinal);
    // S0w: what this W cannot replay exactly: cache(X) (2.5 (다)), prev-text(field), big(field), mem-unknown …
    public readonly SortedSet<string> Marks = new SortedSet<string>(StringComparer.Ordinal);
    // F9: journal → the game's content hash of it at this scene's revision (AIJournal.HashText)
    public readonly SortedDictionary<string, string> Hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);

    public bool InView(int x, int y) => TileRev >= 0 && x >= X0 && x <= X1 && y >= Y0 && y <= Y1;

    /// <summary>Copy the recorded snapshot and reads.</summary>
    public AIWorldRecord Copy()
    {
        var r = new AIWorldRecord { MemRev = MemRev, StateRev = StateRev, PinOff = PinOff, TileRev = TileRev, TileRevEnd = TileRevEnd, X0 = X0, Y0 = Y0, X1 = X1, Y1 = Y1 };
        foreach (var kv in Obs) r.Obs[kv.Key] = kv.Value;
        r.Reads.AddRange(Reads); r.Calc.AddRange(Calc);
        foreach (var kv in TileOverride) r.TileOverride[kv.Key] = kv.Value;
        foreach (var kv in Prev) r.Prev[kv.Key] = kv.Value;
        foreach (var m in Marks) r.Marks.Add(m);
        foreach (var kv in Hashes) r.Hashes[kv.Key] = kv.Value;
        return r;
    }

    static void Map(StringBuilder sb, string name, SortedDictionary<string, string> d)
    {
        sb.Append(",\"").Append(name).Append("\":{");
        bool first = true;
        foreach (var kv in d) { if (!first) sb.Append(','); first = false; AISceneJson.Str(sb, kv.Key); sb.Append(':'); AISceneJson.Str(sb, kv.Value); }
        sb.Append('}');
    }

    public void WriteJson(StringBuilder sb)
    {
        sb.Append("{\"memRev\":"); AISceneJson.Num(sb, MemRev);
        if (PinOff) sb.Append(",\"pinOff\":true");
        if (StateRev >= 0) { sb.Append(",\"stateRev\":"); AISceneJson.Num(sb, StateRev); }
        if (TileRev >= 0)
        {
            sb.Append(",\"tiles\":{\"rev\":"); AISceneJson.Num(sb, TileRev);
            sb.Append(",\"revEnd\":"); AISceneJson.Num(sb, TileRevEnd);
            sb.Append(",\"rect\":[").Append(X0.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Y0.ToString(CultureInfo.InvariantCulture))
              .Append(',').Append(X1.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Y1.ToString(CultureInfo.InvariantCulture)).Append(']');
            if (TileOverride.Count > 0) Map(sb, "override", TileOverride);
            sb.Append('}');
        }
        if (Prev.Count > 0) Map(sb, "prev", Prev);
        if (Hashes.Count > 0) Map(sb, "hash", Hashes);
        if (Marks.Count > 0)
        {
            sb.Append(",\"marks\":[");
            bool f = true;
            foreach (var m in Marks) { if (!f) sb.Append(','); f = false; AISceneJson.Str(sb, m); }
            sb.Append(']');
        }
        sb.Append(",\"obs\":{");
        bool first = true;
        foreach (var kv in Obs) { if (!first) sb.Append(','); first = false; AISceneJson.Str(sb, kv.Key); sb.Append(':'); AISceneJson.Str(sb, kv.Value); }
        sb.Append("},\"reads\":[");
        for (int i = 0; i < Reads.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('['); AISceneJson.Str(sb, Reads[i].Key); sb.Append(','); AISceneJson.Str(sb, Reads[i].Value); sb.Append(']');
        }
        sb.Append("],\"calc\":[");
        for (int i = 0; i < Calc.Count; i++) { if (i > 0) sb.Append(','); Calc[i].WriteJson(sb); }
        sb.Append("]}");
    }

    public static AIWorldRecord FromJson(Dictionary<string, object> o)
    {
        var r = new AIWorldRecord();
        if (o == null) return r;
        r.MemRev = AISceneJson.GetL(o, "memRev", -1);
        r.PinOff = AISceneJson.GetB(o, "pinOff");
        r.StateRev = AISceneJson.GetL(o, "stateRev", -1);
        var t = AISceneJson.GetO(o, "tiles");
        if (t != null)
        {
            r.TileRev = AISceneJson.GetL(t, "rev", -1); r.TileRevEnd = AISceneJson.GetL(t, "revEnd", r.TileRev);
            var rect = AISceneJson.GetA(t, "rect");
            if (rect != null && rect.Count == 4)
            {
                int I(object x) => x is AISceneJson.JNum n ? int.Parse(n.Text, CultureInfo.InvariantCulture) : 0;
                r.X0 = I(rect[0]); r.Y0 = I(rect[1]); r.X1 = I(rect[2]); r.Y1 = I(rect[3]);
            }
            var ov = AISceneJson.GetO(t, "override");
            if (ov != null) foreach (var kv in ov) r.TileOverride[kv.Key] = kv.Value as string ?? "";
        }
        var prev = AISceneJson.GetO(o, "prev");
        if (prev != null) foreach (var kv in prev) r.Prev[kv.Key] = kv.Value as string ?? "";
        var hs = AISceneJson.GetO(o, "hash");
        if (hs != null) foreach (var kv in hs) r.Hashes[kv.Key] = kv.Value as string ?? "";
        var marks = AISceneJson.GetA(o, "marks");
        if (marks != null) foreach (var x in marks) if (x is string m) r.Marks.Add(m);
        var obs = AISceneJson.GetO(o, "obs");
        if (obs != null) foreach (var kv in obs) r.Obs[kv.Key] = kv.Value as string ?? "";
        var reads = AISceneJson.GetA(o, "reads");
        if (reads != null)
            foreach (var x in reads)
                if (x is List<object> p && p.Count == 2) r.Reads.Add(new KeyValuePair<string, string>(p[0] as string ?? "", p[1] as string ?? ""));
        var calc = AISceneJson.GetA(o, "calc");
        if (calc != null) foreach (var x in calc) r.Calc.Add(AICalcRef.FromJson(x as Dictionary<string, object>));
        return r;
    }
}

/// <summary>A preparation's reference to a calculation record (2.5 (나)): which calculation, how old, how far the AI moved since.</summary>
public sealed class AICalcRef
{
    public string Id = "";
    public float Age, Moved;
    public void WriteJson(StringBuilder sb)
    {
        sb.Append("{\"id\":"); AISceneJson.Str(sb, Id);
        sb.Append(",\"age\":"); AISceneJson.Num(sb, Age);
        sb.Append(",\"moved\":"); AISceneJson.Num(sb, Moved);
        sb.Append('}');
    }
    public static AICalcRef FromJson(Dictionary<string, object> o) =>
        new AICalcRef { Id = AISceneJson.GetS(o, "id"), Age = AISceneJson.GetF(o, "age"), Moved = AISceneJson.GetF(o, "moved") };
}

/// <summary>
/// A calculation record keeps the original timestamp, memory revision, arguments and observations.
/// </summary>
public sealed class AICalcRecord
{
    public const int Version = 1;
    public string Id = "", Kind = "", Agent = "";
    public float TStart;
    public long MemRev = -1;
    public string SnapshotOf = "";   // the scene id whose W.obs this calculation used ("" = its own Obs below)
    public readonly AIWorldRecord World = new AIWorldRecord();
    public readonly SortedDictionary<string, string> Args = new SortedDictionary<string, string>(StringComparer.Ordinal);

    public string ToJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"calc\":"); AISceneJson.Str(sb, Id);
        sb.Append(",\"v\":").Append(Version.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"kind\":"); AISceneJson.Str(sb, Kind);
        sb.Append(",\"agent\":"); AISceneJson.Str(sb, Agent);
        sb.Append(",\"tStart\":"); AISceneJson.Num(sb, TStart);
        sb.Append(",\"memRev\":"); AISceneJson.Num(sb, MemRev);
        sb.Append(",\"snapshotOf\":"); AISceneJson.Str(sb, SnapshotOf);
        sb.Append(",\"args\":{");
        bool first = true;
        foreach (var kv in Args) { if (!first) sb.Append(','); first = false; AISceneJson.Str(sb, kv.Key); sb.Append(':'); AISceneJson.Str(sb, kv.Value); }
        sb.Append("},\"W\":"); World.WriteJson(sb);
        sb.Append('}');
        return sb.ToString();
    }

    public static AICalcRecord FromJson(string line)
    {
        var o = AISceneJson.Parse(line) as Dictionary<string, object>;
        if (o == null || !o.ContainsKey("calc")) throw new FormatException("calc: not a calculation record");
        int v = AISceneJson.GetI(o, "v", 0);
        if (v > Version) throw new FormatException("calc: version " + v + " is newer than this code (" + Version + ")");
        var r = new AICalcRecord
        {
            Id = AISceneJson.GetS(o, "calc"), Kind = AISceneJson.GetS(o, "kind"), Agent = AISceneJson.GetS(o, "agent"),
            TStart = AISceneJson.GetF(o, "tStart"), MemRev = AISceneJson.GetL(o, "memRev", -1), SnapshotOf = AISceneJson.GetS(o, "snapshotOf"),
        };
        var args = AISceneJson.GetO(o, "args");
        if (args != null) foreach (var kv in args) r.Args[kv.Key] = kv.Value as string ?? "";
        var w = AIWorldRecord.FromJson(AISceneJson.GetO(o, "W"));
        foreach (var kv in w.Obs) r.World.Obs[kv.Key] = kv.Value;
        r.World.Reads.AddRange(w.Reads); r.World.Calc.AddRange(w.Calc); r.World.MemRev = w.MemRev; r.World.PinOff = w.PinOff;
        return r;
    }
}
