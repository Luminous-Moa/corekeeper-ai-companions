// The wide snapshot of a preparation. The live window reads w.* keys from copies taken at observation time.
// S0 live run (중단판 분석): the S and M fields are frozen here (AIWState.Freeze), their texts and the state / memory
// journals' revisions are made by the scene writer (AIWState.Process, queued at once: AISceneLog.CaptureState); a view
// tile whose layers are the ones the tile journal already has is not written again (AIWTiles.SetLayers).
//   w.me.pos [x,y,z]  w.me.hp  w.me.hpMax  w.me.hunger  w.me.eqSlot  w.me.eq (name)  w.me.pickup  w.me.conds [[id,value,left]…]
//   w.view.half [x,y]  w.view.counts [walls,walkable,ores]
//   w.ent.enemies [[e,id,[x,y,z],hp,max,dist]…]  w.ent.items [[id,amount,[x,y,z],dist,pull]…]  w.ent.objects [[id,[x,y,z],dist,breakable]…]
//   w.bag.n  w.bag [[slot,id,variation,amount]…] (non-empty slots of the whole buffer: hotbar, bag, equipment)
//   w.time.wallMs  w.time.tick  w.set.rev  w.data.hash
// Tiles (AIWTiles): the view rectangle's tiles are in the tile journal at the observation's revision (W.tiles.rev).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

public sealed class AIWCapture
{
    public float3 Pos; public int Hp, HpMax, Hunger, EqSlot; public ObjectID Eq; public float2 Half; public float Pickup;
    public int Walls, Walkable, Ores;
    public (Entity e, ObjectID id, float3 pos, int hp, int max, float dist)[] Enemies;
    public (ObjectID id, int amount, float3 pos, float dist, int pull)[] Items;
    public (ObjectID id, float3 pos, float dist, bool breakable)[] Objects;
    public (int slot, ObjectID id, int variation, int amount)[] Bag; public int BagSlots;
    public (ConditionID id, int value, float left)[] Conds;
    public long WallMs; public uint Tick;
    public string SettingsRev = "", DataHash = "";
    /// <summary>The S and M fields frozen at the observation (the writer makes their texts; the live window too, on demand).</summary>
    public AIWState.Frame Frame;
    /// <summary>What the writer made of them (revisions, hashes, marks); set once, then processed.</summary>
    public AIWState.Done Done;
    bool _processed;
    public string Agent => Frame?.Agent;
    /// <summary>Main-thread observation marks.</summary>
    public readonly SortedSet<string> Marks = new SortedSet<string>(StringComparer.Ordinal);
    public long TileRev = -1;
    public long MemRev => Done?.MemRev ?? -1;
    public int X0, Y0, X1, Y1;
    /// <summary>The view's tile count at the observation (its tiles are in the tile journal at TileRev).</summary>
    public int ViewCount;
    public AIJournal.Line TileLine;   // the tile revision this observation closed
    public double Ms, StateMs, MemMs, TileMs;
    /// <summary>M2: the memory hooks' time in this preparation's observation (AIBrain.StepPreparation sets it).</summary>
    public double HookMs;
    Dictionary<string, string> _obs;            // the live window's w.* texts (made on first use)

    public static long TileKey(int x, int y) => ((long)x << 32) ^ (uint)y;

    /// <summary>The capture at a preparation's observation (main thread).</summary>
    public static AIWCapture Take(World server, Entity player, AIObservation o)
    {
        long t0 = Stopwatch.GetTimestamp();
        AISceneLog.BeforeCapture();
        var c = new AIWCapture();
        var agent = AIAgent.Cur;
        try
        {
            c.Pos = o.pos; c.Hp = o.health; c.HpMax = o.maxHealth; c.Hunger = o.hunger; c.EqSlot = o.equippedSlot; c.Eq = o.equipped; c.Half = o.half; c.Pickup = o.pickupDistance;
            c.Walls = o.walls; c.Walkable = o.walkable; c.Ores = o.ores;
            c.Enemies = new (Entity, ObjectID, float3, int, int, float)[o.enemies.Count];
            for (int i = 0; i < o.enemies.Count; i++) { var e = o.enemies[i]; c.Enemies[i] = (e.entity, e.id, e.pos, e.health, e.maxHealth, e.dist); }
            c.Items = o.items.ToArray();
            c.Objects = o.objects.ToArray();
            var em = server.EntityManager;
            if (em.HasBuffer<ContainedObjectsBuffer>(player))
            {
                var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                c.BagSlots = buf.Length;
                var l = new List<(int, ObjectID, int, int)>();
                for (int i = 0; i < buf.Length; i++) if (buf[i].objectID != ObjectID.None) l.Add((i, buf[i].objectID, buf[i].variation, buf[i].amount));
                c.Bag = l.ToArray();
            }
            else c.Bag = new (int, ObjectID, int, int)[0];
            var conds = AIItems.RunningConditions(server, player);
            c.Conds = conds.ToArray();
            c.WallMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                    if (q.CalculateEntityCount() == 1) { var tk = q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick; if (tk.IsValid) c.Tick = tk.TickIndexForValidTick; }
            }
            catch { }
            c.SettingsRev = AISceneLog.SettingsRev; c.DataHash = AISceneLog.DataTableHash;
            // Wait for the warm-up before capturing state, memory and tiles.
            bool warming = agent != null && !AIWState.Ready(agent);
            if (warming) c.Marks.Add("noCapture(warm)");
            // Queue the frozen fields immediately so revisions follow observation order.
            if (agent != null && !warming)
            {
                c.Frame = AIWState.Freeze(agent, player, c.Marks, out c.StateMs, out c.MemMs);
                AISceneLog.CaptureState(c);
            }
            long tt = Stopwatch.GetTimestamp();
            // the view's tiles (a tile with the layers the journal already has from a view costs one comparison)
            if (warming) { }
            else if (o.grid != null)
            {
                var view = AIVision.ViewRect(o.pos, o.half);   // the rectangle AIObservation scanned
                c.X0 = view.X0; c.X1 = view.X1; c.Y0 = view.Y0; c.Y1 = view.Y1;
                foreach (var g in o.grid) AIWTiles.SetLayers(g.p.x, g.p.y, o.gridLayers, g.start, g.count);
                c.ViewCount = o.grid.Count;
                c.TileRev = AIWTiles.Close(out c.TileLine);
                AISceneLog.Journal(c.TileLine);
            }
            else c.Marks.Add("noTiles");
            long t1 = Stopwatch.GetTimestamp();
            c.TileMs = ToMs(t1 - tt);
        }
        catch (Exception e) { c.Marks.Add("captureFailed"); AIPlayerSpikeMod.LogError("scenes: W capture failed", e); }
        AIObservation.ReleaseGrid(o);   // S0 final review S3: the view grid's lists are used again by the next observation
        c.Ms = ToMs(Stopwatch.GetTimestamp() - t0);
        return c;
    }

    static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>The live window's answer for a w.* key (made once from the copies).</summary>
    public string Obs(string key)
    {
        if (_obs == null) { var d = new SortedDictionary<string, string>(StringComparer.Ordinal); FillObs(d); _obs = new Dictionary<string, string>(d, StringComparer.Ordinal); }
        return _obs.TryGetValue(key, out var v) ? v : null;
    }

    // ---- text (thread-safe: reads the copies only)

    static void V3(StringBuilder sb, float3 p) { sb.Append('['); AISceneJson.Num(sb, p.x); sb.Append(','); AISceneJson.Num(sb, p.y); sb.Append(','); AISceneJson.Num(sb, p.z); sb.Append(']'); }
    static string I(long v) => v.ToString(CultureInfo.InvariantCulture);
    static string F(float v) { var sb = new StringBuilder(); AISceneJson.Num(sb, v); return sb.ToString(); }
    static string N(object e) => AISceneJson.Str(e.ToString());

    /// <summary>The live window's w.* keys, filled on first use.</summary>
    public void FillObs(IDictionary<string, string> obs)
    {
        var sb = new StringBuilder(256);
        string Take() { string s = sb.ToString(); sb.Clear(); return s; }
        V3(sb, Pos); obs["w.me.pos"] = Take();
        obs["w.me.hp"] = I(Hp); obs["w.me.hpMax"] = I(HpMax); obs["w.me.hunger"] = I(Hunger); obs["w.me.eqSlot"] = I(EqSlot);
        obs["w.me.eq"] = Eq.ToString(); obs["w.me.pickup"] = F(Pickup);
        sb.Append('['); AISceneJson.Num(sb, Half.x); sb.Append(','); AISceneJson.Num(sb, Half.y); sb.Append(']'); obs["w.view.half"] = Take();
        obs["w.view.counts"] = "[" + I(Walls) + "," + I(Walkable) + "," + I(Ores) + "]";
        sb.Append('[');
        for (int i = 0; Conds != null && i < Conds.Length; i++) { if (i > 0) sb.Append(','); sb.Append('[').Append(N(Conds[i].id)).Append(',').Append(I(Conds[i].value)).Append(','); AISceneJson.Num(sb, Conds[i].left); sb.Append(']'); }
        sb.Append(']'); obs["w.me.conds"] = Take();
        sb.Append('[');
        for (int i = 0; Enemies != null && i < Enemies.Length; i++)
        {
            var e = Enemies[i];
            if (i > 0) sb.Append(',');
            sb.Append("[\"e:").Append(I(e.e.Index)).Append('.').Append(I(e.e.Version)).Append("\",").Append(N(e.id)).Append(',');
            V3(sb, e.pos); sb.Append(',').Append(I(e.hp)).Append(',').Append(I(e.max)).Append(','); AISceneJson.Num(sb, e.dist); sb.Append(']');
        }
        sb.Append(']'); obs["w.ent.enemies"] = Take();
        sb.Append('[');
        for (int i = 0; Items != null && i < Items.Length; i++)
        {
            var x = Items[i];
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(N(x.id)).Append(',').Append(I(x.amount)).Append(','); V3(sb, x.pos); sb.Append(','); AISceneJson.Num(sb, x.dist); sb.Append(',').Append(I(x.pull)).Append(']');
        }
        sb.Append(']'); obs["w.ent.items"] = Take();
        sb.Append('[');
        for (int i = 0; Objects != null && i < Objects.Length; i++)
        {
            var x = Objects[i];
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(N(x.id)).Append(','); V3(sb, x.pos); sb.Append(','); AISceneJson.Num(sb, x.dist); sb.Append(',').Append(x.breakable ? "true" : "false").Append(']');
        }
        sb.Append(']'); obs["w.ent.objects"] = Take();
        obs["w.bag.n"] = I(BagSlots);
        sb.Append('[');
        for (int i = 0; Bag != null && i < Bag.Length; i++)
        {
            var b = Bag[i];
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(I(b.slot)).Append(',').Append(N(b.id)).Append(',').Append(I(b.variation)).Append(',').Append(I(b.amount)).Append(']');
        }
        sb.Append(']'); obs["w.bag"] = Take();
        obs["w.time.wallMs"] = I(WallMs); obs["w.time.tick"] = I(Tick);
        obs["w.set.rev"] = SettingsRev ?? ""; obs["w.data.hash"] = DataHash ?? "";

    }

    /// <summary>The writer processed the frozen parts (AISceneLog's thread): the revisions are known from now on.</summary>
    public void SetProcessed(AIWState.Done d)
    {
        lock (this) { Done = d; _processed = true; System.Threading.Monitor.PulseAll(this); }
    }

    /// <summary>Waits up to ms for the writer to process this capture (the live window's "mem:" reads).</summary>
    public bool WaitProcessed(int ms)
    {
        lock (this) { if (!_processed && ms > 0) System.Threading.Monitor.Wait(this, ms); return _processed; }
    }

    /// <summary>The live window's text of an "s:" key (main thread, from the frozen copy).</summary>
    public string StateText(string key) => AIWState.StateText(Frame, key);
}

/// <summary>
/// The world's tile journal (main thread; kind "tile"): what the AI saw in view and read through the window outside it.
/// An observation closes the revision. A new world starts the journal again.
/// </summary>
public static class AIWTiles
{
    static AIJournal _j = new AIJournal { KeepRevs = AIWState.KeepRevs };
    static long _pending = 1;
    static bool _needReset = true, _lineReset;
    static readonly List<KeyValuePair<string, string>> _changes = new List<KeyValuePair<string, string>>();
    public static long Changes, Lines;
    // S0 live run: the layers each view tile had when it was last written from a view (type, set, …): a tile whose
    // layers are the same has the same text in the journal and is not written again; a tile read through the window
    // outside the view (Set) or a new journal forgets it
    static readonly Dictionary<long, int[]> _raw = new Dictionary<long, int[]>();

    public static AIJournal Journal => _j;
    public static long Pending => _pending;

    static void EnsureReset()
    {
        if (!_needReset) return;
        _j.Reset(_pending); _needReset = false; _lineReset = true; _changes.Clear(); _raw.Clear();
    }

    /// <summary>A view tile's layers at the observation (layers[start .. start + count)): written when they changed.</summary>
    public static void SetLayers(int x, int y, List<(int type, int set)> layers, int start, int count)
    {
        EnsureReset();
        long k = AIWCapture.TileKey(x, y);
        if (_raw.TryGetValue(k, out var r) && r.Length == 2 * count)
        {
            bool same = true;
            for (int i = 0; i < count && same; i++) { var ly = layers[start + i]; same = r[2 * i] == ly.type && r[2 * i + 1] == ly.set; }
            if (same) return;
        }
        var raw = new int[2 * count];
        var sb = new StringBuilder(16);
        for (int i = 0; i < count; i++)
        {
            var ly = layers[start + i];
            raw[2 * i] = ly.type; raw[2 * i + 1] = ly.set;
            if (i > 0) sb.Append(',');
            sb.Append(ly.type.ToString(CultureInfo.InvariantCulture)).Append('.').Append(ly.set.ToString(CultureInfo.InvariantCulture));
        }
        SetText(x, y, sb.ToString());
        _raw[k] = raw;
    }

    /// <summary>A tile's layers now (in the open revision; a read through the window outside the view).</summary>
    public static void Set(int x, int y, string layers)
    {
        EnsureReset();
        _raw.Remove(AIWCapture.TileKey(x, y));
        SetText(x, y, layers);
    }

    static void SetText(int x, int y, string layers)
    {
        string e = AIWorldKeys.Wide.TileEntry(x, y);
        if (_j.Apply(_pending, e, layers)) { _changes.Add(new KeyValuePair<string, string>(e, layers)); Changes++; }
    }

    /// <summary>The current layers of a tile in the journal (null: never seen or read).</summary>
    public static string Current(int x, int y) => _needReset ? null : _j.Current(AIWorldKeys.Wide.TileEntry(x, y));

    /// <summary>F9: the tile journal's hash at a revision ("" when it does not know it).</summary>
    public static string HashAt(long rev) => rev >= 0 && !_needReset && _j.HashAt(rev, out var h) ? AIJournal.HashText(h) : "";

    /// <summary>The layers of a tile at the end of a revision (null: absent then).</summary>
    public static string At(int x, int y, long rev) => _j.At(AIWorldKeys.Wide.TileEntry(x, y), rev);

    /// <summary>Closes the open revision; returns it (the last closed one when nothing changed) and the line to write.</summary>
    public static long Close(out AIJournal.Line line)
    {
        line = null;
        EnsureReset();
        if (_changes.Count == 0 && !_lineReset) return _pending - 1;
        line = new AIJournal.Line { Kind = "tile", Rev = _pending, Reset = _lineReset };
        line.Changes.AddRange(_changes);
        _changes.Clear(); _lineReset = false;
        Lines++;
        return _pending++;
    }

    /// <summary>A new world (or recording on again): the journal starts again (the next line is a reset).</summary>
    public static void Reset() { _j = new AIJournal { KeepRevs = AIWState.KeepRevs }; _changes.Clear(); _raw.Clear(); _needReset = true; }
}

/// <summary>
/// The explore frontier search records its starting facts, result and work independently of the preparation.
/// </summary>
public static class AIWCalc
{
    sealed class SeqBox { public string Agent; public long Seq; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AICalcRecord, SeqBox> _capSeq = new System.Runtime.CompilerServices.ConditionalWeakTable<AICalcRecord, SeqBox>();
    static int _seq;
    static readonly string _session = DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);

    public static AICalcRecord BeginExploreFrontier(float now, int2 start, int2 me, bool trapped)
    {
        if (!AISceneLog.On) return null;
        return Begin("explore.frontier", now, new[]
        {
            new KeyValuePair<string, string>("start", start.x + "," + start.y),
            new KeyValuePair<string, string>("me", me.x + "," + me.y),
            new KeyValuePair<string, string>("trapped", trapped ? "1" : "0"),
        });
    }

    public static AICalcRecord Begin(string kind, float now, IEnumerable<KeyValuePair<string, string>> args)
    {
        if (!AISceneLog.On) return null;   // recording off (scenes.off): no record (End(null) does nothing)
        try
        {
            var a = AIAgent.Cur;
            var r = new AICalcRecord { Id = a.Id + "-" + kind + "-" + (++_seq).ToString(CultureInfo.InvariantCulture) + "-" + _session, Kind = kind, Agent = a.Id, TStart = now };
            r.MemRev = -1;   // S0 live run: the writer sets it (the memory revision of the agent's last capture)
            r.World.MemRev = -1;
            _capSeq.Remove(r); _capSeq.Add(r, new SeqBox { Agent = a.Id, Seq = AIWState.SeqNow(a) });
            r.World.TileRev = r.World.TileRevEnd = AIWTiles.Pending - 1;
            r.Args["exact"] = "0";
            if (args != null) foreach (var kv in args) r.Args[kv.Key] = kv.Value;
            return r;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: calc record failed", e); return null; }
    }

    /// <summary>The calculation is done: its result and work into the record, the record to the play file.</summary>
    public static void End(AICalcRecord r, float now, IEnumerable<KeyValuePair<string, string>> result)
    {
        if (r == null) return;
        try
        {
            r.Args["tEnd"] = AIFmt.Raw(now);
            if (result != null) foreach (var kv in result) r.Args[kv.Key] = kv.Value;
            _capSeq.TryGetValue(r, out var sq);
            AISceneLog.Calc(r, sq?.Agent, sq?.Seq ?? 0);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: calc record end failed", e); }
    }
}
