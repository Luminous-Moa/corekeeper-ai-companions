// Per-character state and memory journals.
//  - S fields (AIWFields): captured at each preparation's observation into the agent's state journal ("s:<field>",
//    AIWText). A field whose text equals its default (a new State's) is left out; the play file has the defaults once
//    ({"j":"sdef"}).
//  - M fields: the memory journal of the character (AIJournal, kind "mem"): at the observation the changed fields are
//    compared entry by entry and the changes become one revision (memRev). Big sets that change
//    often are written by hooks where they change (Note: AIMemory seen / visited / ores, the travel map, known tiles);
//    for them only the entry count is compared at the observation (a load or a clear the hooks did not see). Every
//    observation also checks one M field in full against the journal, in turn (3.5 completeness): a difference is
//    counted (memjournal-mismatch), the journal is corrected and the event is written.
// S0 live run (중단판 분석: the wide capture took 7.4 ms of the main thread per observation, 4.2 ms of it the S fields'
// text, 2.6 ms the memory journal): the work is split by thread.
//  - Main thread (Freeze, Note): at the observation each S and M field is read and frozen (AIWText.Freeze: a copy that
//    cannot change any more, no text). A collection of plain values that is the same object at the same version as at
//    the last observation keeps its last frozen copy (S0 code review M1: object and version, AIWTextCache rule), so an
//    unchanged field costs one read. The hooks' entries and the frozen copies go to the scene writer with the capture.
//  - Scene writer thread (Process): the texts, the state journal and the memory journal (they live there now), the
//    revisions (W.stateRev, W.memRev), the hashes (F9), the completeness check and the cache check (S-d). A text is
//    made once per frozen copy (an unchanged field is not written again).
//  - The live window answers "s:" keys from the frozen copies (text on demand) and "mem:" keys from the journal once
//    the writer has processed that capture (MemAt waits for it).
// HashSet fields (seen / visited cells) are counted through ICollection<T> (AIWText.CountOf): the old count (ICollection
// only) said 1 for a HashSet, so every observation resynced the seen and visited cells in full (349 resyncs, 169 scenes).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Unity.Entities;

public static class AIWState
{
    // ---- where a field lives
    sealed class Acc
    {
        public string Key, Kind, Owner, Field, StateKey;
        public int Index;
        public FieldInfo F;               // instance field of the State (null: a static field)
        public FieldInfo Static;          // a static field of the owner (a 2.5 cache keyed by player)
        public int Slot = -1;             // AIAgent.Slots index; -1: a static dictionary of the owner (StatesField)
        public FieldInfo StatesField;     // Dictionary<AIAgent, State> / Dictionary<string, State> of the owner
        public AIWText.Getter G, SG, StG; // S0 formal run: compiled reads of F, Static, StatesField (checked against GetValue)
        public bool ById;                 // StatesField is keyed by the member id
        public bool Hooked;               // M field written by hooks (Note)
        public bool ValueOnly;            // its text changes only with its version
        public bool StaticValueOnly;      // a static dictionary whose own version tells a change
        public string DefaultText;        // S: the text of a new State's value (null: none)
        public bool Simple;               // a plain value (number, bool, enum, text)
        // main thread: the last frozen copy per agent (object and version, or the plain value)
        public readonly Dictionary<AIAgent, Snap> Last = new Dictionary<AIAgent, Snap>();
        public long Ticks;                // re-check N5: this S field's main-thread time in the play (fieldTop)
    }

    struct Snap { public object Ref; public int Ver; public object Frozen; public bool Simple; }

    /// <summary>re-check N5: the n S fields whose capture took the longest in the play ("key=ms ..."); starts them again at 0.</summary>
    public static string TopFields(int n)
    {
        if (_s == null) return "";
        var l = new List<Acc>(_s);
        l.AddRange(_m);
        l.Sort((x, y) => y.Ticks.CompareTo(x.Ticks));
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < l.Count && i < n && l[i].Ticks > 0; i++)
            sb.Append(sb.Length > 0 ? " " : "").Append(l[i].Key).Append('=').Append(AIFmt.F(l[i].Ticks * 1000.0 / Stopwatch.Frequency, 2));
        // S0 formal run: the rest of the fields together (the top 10 were 124 of ~314 ms: most of the cost is the long tail)
        long rest = 0; int restN = 0;
        for (int i = n; i < l.Count; i++) if (l[i].Ticks > 0) { rest += l[i].Ticks; restN++; }
        if (restN > 0) sb.Append(" rest(").Append(restN).Append(")=").Append(AIFmt.F(rest * 1000.0 / Stopwatch.Frequency, 2));
        foreach (var a in l) a.Ticks = 0;
        return sb.ToString();
    }

    /// <summary>re-check S-e: an agent that left the world lets go of its frozen copies (they held its old State's
    /// collections); when it comes back its first observation sends its whole state (a reset line), so a new State's
    /// collections the hooks never saw are not a gap.</summary>
    public static void Forget(AIAgent agent)
    {
        if (agent == null || _s == null) return;
        foreach (var a in _s) a.Last.Remove(agent);
        foreach (var a in _m) a.Last.Remove(agent);
        if (_main.TryGetValue(agent, out var m)) { m.Synced = false; m.Notes.Clear(); m.Warm = null; }
    }

    static readonly Dictionary<string, int> SlotOf = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["AIPlayerSpikeMod"] = AISlot.Mod, ["AICharacterStore"] = AISlot.CharacterStore, ["AIBody"] = AISlot.Body, ["AIBrain"] = AISlot.Brain,
        ["AIMemory"] = AISlot.Memory, ["AIDrops"] = AISlot.Drops, ["AITunnel"] = AISlot.Tunnel, ["AIVitals"] = AISlot.Vitals,
        ["AIPlanner"] = AISlot.Planner, ["BreakSkill"] = AISlot.BreakSkill, ["AIMotion"] = AISlot.Motion, ["AITeammates"] = AISlot.Teammates,
        ["AIBase"] = AISlot.Base, ["AIFarm"] = AISlot.Farm, ["AICook"] = AISlot.Cook, ["AIGoals"] = AISlot.Goals, ["AIEdge"] = AISlot.BaseEdge,
        ["AIPlaceGoal"] = AISlot.PlaceGoal, ["AILife"] = AISlot.LifeTree, ["AIExpedition"] = AISlot.Expedition, ["AITravel"] = AISlot.Travel,
        ["AISmelt"] = AISlot.Smelt, ["AIGrave"] = AISlot.Grave,
    };
    /// <summary>The M fields written by hooks (Note) where they change: big and changing every second.</summary>
    public static readonly string[] HookedFields =
    {
        "AIMemory.State._ores", "AITravel.State.Map", "AITravel.State.Why", "AITravel.State.Tileset", "AITravel.State.OverGround", "AIKnowledge.State.tiles",
    };
    public const int LargeMCheckThreshold = 4096;
    public const int LargeMCheckStride = 16;

    internal static bool ShouldRunMCheck(bool isLarge, long checkPass, bool fullOn)
        => !isLarge || fullOn || (checkPass % LargeMCheckStride) == 0;

    static bool IsMCheckFullOn()
    {
        try
        {
            string dir = UnityEngine.Application.persistentDataPath;
            return !string.IsNullOrEmpty(dir) && AIFileFlags.Exists(System.IO.Path.Combine(dir, "AIPlayers", "mcheck-full.on"));
        }
        catch { return false; }
    }

    static List<Acc> _s, _m;
    static Dictionary<string, Acc> _sByKey;
    static string _initError;
    public static readonly List<string> Unresolved = new List<string>();

    static void Init()
    {
        if (_s != null) return;
        var s = new List<Acc>(); var mm = new List<Acc>();
        var defaults = new Dictionary<Type, object>();   // S0 code review S8: one new State per type, not one per field
        var asm = typeof(AIBrain).Assembly;
        // The scene field set is fixed at startup. Prewarm can run before the first switch refresh.
        bool chestSortActive = AITestSwitches.ChestSortActiveFromFiles();
        foreach (var line in AIWFields.Parse().Values)
        {
            if (line.Kind != AIWFields.S && line.Kind != AIWFields.M) continue;
            if (!AIWFields.Captured(line, chestSortActive)) continue;
            try
            {
                var p = line.Key.Split('.');
                var owner = asm.GetType(p[0]);
                if (owner == null) { Unresolved.Add(line.Key); continue; }
                var a = new Acc { Key = line.Key, Kind = line.Kind, Owner = p[0], Field = p[p.Length - 1], Hooked = Array.IndexOf(HookedFields, line.Key) >= 0, StateKey = AIWorldKeys.Wide.StateKey(line.Key) };
                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic;
                if (p.Length == 3)
                {
                    var st = owner.GetNestedType(p[1], all);
                    a.F = st?.GetField(p[2], all | BindingFlags.Instance);
                    if (a.F == null) { Unresolved.Add(line.Key); continue; }
                    if (SlotOf.TryGetValue(p[0], out int slot)) a.Slot = slot;
                    else
                    {
                        foreach (var sf in owner.GetFields(all | BindingFlags.Static))
                        {
                            var ft = sf.FieldType;
                            if (!ft.IsGenericType || ft.GetGenericTypeDefinition() != typeof(Dictionary<,>)) continue;
                            var ga = ft.GetGenericArguments();
                            if (ga[1] != st || ga[0] != typeof(AIAgent) && ga[0] != typeof(string)) continue;
                            a.StatesField = sf; a.ById = ga[0] == typeof(string); break;
                        }
                        if (a.StatesField == null) { Unresolved.Add(line.Key); continue; }
                    }
                    a.ValueOnly = AIWText.ValueOnly(a.F.FieldType);
                    var fieldType = a.F.FieldType;
                    a.Simple = fieldType.IsPrimitive || fieldType == typeof(string) || fieldType.IsEnum;
                    if (a.Kind == AIWFields.S)
                    {
                        try
                        {
                            if (!defaults.TryGetValue(st, out var inst)) defaults[st] = inst = Activator.CreateInstance(st, true);
                            a.DefaultText = AIWText.StateParts(AIWText.Freeze(a.F.GetValue(inst)), new List<KeyValuePair<string, string>>(), out _, out _);
                        }
                        catch { a.DefaultText = null; }
                    }
                }
                else
                {
                    a.Static = owner.GetField(p[1], all | BindingFlags.Static);
                    if (a.Static == null) { Unresolved.Add(line.Key); continue; }
                    a.StaticValueOnly = typeof(IDictionary).IsAssignableFrom(a.Static.FieldType) && AIWText.ValueOnly(a.Static.FieldType);
                }
                var into = a.Kind == AIWFields.S ? s : mm;
                if (a.F != null) a.G = AIWText.GetterOf(a.F);
                if (a.Static != null) a.SG = AIWText.GetterOf(a.Static);
                if (a.StatesField != null) a.StG = AIWText.GetterOf(a.StatesField);
                a.Index = into.Count;
                into.Add(a);
            }
            catch (Exception e) { Unresolved.Add(line.Key); _initError = e.Message; }
        }
        _sByKey = new Dictionary<string, Acc>(StringComparer.Ordinal);
        foreach (var a in s) _sByKey[a.StateKey] = a;
        _hookIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var a in mm) if (a.Hooked) _hookIdx[a.Key] = a.Index;
        _m = mm; _s = s;
        if (Unresolved.Count > 0) AIPlayerSpikeMod.Log($"SCENES: W fields not found in this build ({Unresolved.Count}): {string.Join(", ", Unresolved)}{(_initError != null ? " (" + _initError + ")" : "")}");
    }

    static object StateOf(Acc a, AIAgent agent)
    {
        if (a.Slot >= 0) return agent.Slots[a.Slot];
        // S0 formal run: an owner's State once per observation (many fields share it), not once per field
        if (_inFreeze && _owners.TryGetValue(a.StatesField, out var known)) return known;
        var d = a.StG.Get(null) as IDictionary;
        object st = null;
        if (d != null) { object k = a.ById ? (object)agent.Id : agent; st = d.Contains(k) ? d[k] : null; }
        if (_inFreeze) _owners[a.StatesField] = st;
        return st;
    }
    static bool _inFreeze;   // main thread: inside Freeze (one agent, one moment)
    static readonly Dictionary<FieldInfo, object> _owners = new Dictionary<FieldInfo, object>();

    static readonly Dictionary<Type, FieldInfo[]> _tupleFields = new Dictionary<Type, FieldInfo[]>();

    /// <summary>
    /// The frozen value of a field for an agent (main thread). A static 2.5 cache keyed by player entity: the player's
    /// entry; keyed by (player, Y): the player's {text of Y: X} (the same text as before: a dictionary keyed by text).
    /// reused: the last frozen copy served (the same object at the same version, or the same plain value).
    /// </summary>
    // Unwraps world-shared wrappers into their plain data before freezing.
    static bool UnwrapWorldField(object v, out object unwrapped)
    {
        if (v is AIWorldBaseCache bc) { unwrapped = bc.LoadedSet; return true; }
        if (v is AIFarmPlots fp) { unwrapped = fp.RawEntries; return true; }
        unwrapped = null;
        return false;
    }

    static Type WarmTypeOf(Acc a)
    {
        var t = a.F?.FieldType ?? a.Static?.FieldType;
        if (t == typeof(AIWorldBaseCache)) return typeof(AIWorldBaseSet);
        if (t == typeof(AIFarmPlots)) return typeof(Dictionary<Unity.Mathematics.int2, AIFarmPlots.Plot>);
        return t;
    }

    // S fields are written whole (Of), M fields entry by entry (Entries): each has its own freeze
    static object Fz(Acc a, object v) => a.Kind == AIWFields.M ? AIWText.FreezeEntries(v) : AIWText.Freeze(v);

    static bool Frozen(Acc a, AIAgent agent, Entity player, out object frozen, out object live, out bool reused)
    {
        frozen = null; live = null; reused = false;
        if (a.Static != null)
        {
            var d = a.SG.Get(null);
            live = d;
            if (UnwrapWorldField(d, out var unwrapped))
            {
                frozen = Fz(a, unwrapped);
                return true;
            }
            if (d is IDictionary dict)
            {
                int? ver = a.StaticValueOnly ? AIWText.VersionOf(d) : null;
                if (ver.HasValue && a.Last.TryGetValue(agent, out var sn) && ReferenceEquals(sn.Ref, d) && sn.Ver == ver.Value) { frozen = sn.Frozen; reused = true; return true; }
                var mine = new SortedDictionary<string, object>(StringComparer.Ordinal);
                object only = null; bool single = false;
                foreach (DictionaryEntry de in dict)
                {
                    if (de.Key is Entity e) { if (e == player) { only = de.Value; single = true; break; } continue; }
                    var kt = de.Key.GetType();
                    if (!_tupleFields.TryGetValue(kt, out var tf)) _tupleFields[kt] = tf = new[] { kt.GetField("Item1"), kt.GetField("Item2") };
                    if (tf[0] != null && tf[0].GetValue(de.Key) is Entity e1 && e1 == player) mine[AIWText.Of(tf[1]?.GetValue(de.Key))] = de.Value;
                }
                frozen = single ? Fz(a, only) : Fz(a, mine);
                if (ver.HasValue) a.Last[agent] = new Snap { Ref = d, Ver = ver.Value, Frozen = frozen };
                return true;
            }
            frozen = Fz(a, d);
            return true;
        }
        var st = StateOf(a, agent);
        if (st == null) return false;
        var v = a.G.Get(st);
        live = v;
        if (a.Simple)
        {
            if (a.Last.TryGetValue(agent, out var last) && last.Simple && SameValue(last.Ref, v)) { frozen = last.Frozen; reused = true; return true; }
            frozen = v;
            a.Last[agent] = new Snap { Ref = v, Frozen = v, Simple = true };
            return true;
        }
        int? vv = a.ValueOnly ? AIWText.VersionOf(v) : null;
        if (vv.HasValue && a.Last.TryGetValue(agent, out var sn2) && !sn2.Simple && ReferenceEquals(sn2.Ref, v) && sn2.Ver == vv.Value) { frozen = sn2.Frozen; reused = true; return true; }
        frozen = Fz(a, v);
        if (vv.HasValue) a.Last[agent] = new Snap { Ref = v, Ver = vv.Value, Frozen = frozen };
        return true;
    }

    /// <summary>F1: the same plain value, bit for bit for floats (0 and -0, NaN payloads write different texts).</summary>
    static bool SameValue(object a, object b)
    {
        if (a is float fa && b is float fb) return BitConverter.ToInt32(BitConverter.GetBytes(fa), 0) == BitConverter.ToInt32(BitConverter.GetBytes(fb), 0);
        if (a is double da && b is double db) return BitConverter.DoubleToInt64Bits(da) == BitConverter.DoubleToInt64Bits(db);
        return Equals(a, b);
    }

    // ---- main thread: per agent

    sealed class MainAgent
    {
        public bool Synced;                 // the writer has (or will have) this agent's whole state: hooks are noted
        public long Seq;                    // captures so far
        public long CheckS, CheckM;         // the cache check's and the completeness check's turn
        public List<NoteEntry> Notes = new List<NoteEntry>();
        public WarmState Warm;              // S0 final review F2: the warm-up before its next whole capture (null: none begun)
    }
    public struct NoteEntry { public string Field, Key, Value; }

    /// <summary>
    /// S0 final review F2: the warm-up of an agent's whole capture (a reset: after it joined, a new play, recording on
    /// again, a writer error or a drop). A whole capture done at once took ~25 ms of one frame (state 8.6, memory 7.8,
    /// tiles 4.5). Over the frames before it, at most WarmFrameMs a frame (Warm, from the brain tick):
    ///  - the S and the plain M fields are frozen into the last-copy cache; the whole capture then reuses every copy whose
    ///    object (and version) did not change since (the M1 rule), so it costs what an ordinary capture does;
    ///  - each hooked M field is frozen whole, one per step; from that moment its hooks are noted (PostNotes), and the
    ///    whole capture sends that copy followed by those notes (absolute values in order: the field as it is at the
    ///    capture). A field whose collection object changed since is frozen whole again at the capture instead;
    ///  - the view's tiles go into the tile journal (the capture then finds them unchanged).
    /// Until the warm-up is done, the observation is marked noCapture(warm) and closes no revision.
    /// </summary>
    sealed class WarmState
    {
        public int S, M; public bool Tiles, Done;
        public object[] PreWhole, PreRef; public bool[] PreSynced;
        public readonly List<NoteEntry> PostNotes = new List<NoteEntry>();
        // the view's tiles: the rectangle at the warm-up's first tile step, walked one column at a time
        public bool TileRect; public int TX, TX1, TZ0, TZ1; public Unity.Mathematics.float3 TPos; public AITileReader TR;
        public int Frames; public double Ms;
    }
    static Dictionary<string, int> _hookIdx;
    /// <summary>F2: the recording's warm-up time on the main thread per frame (all agents together).</summary>
    public const double WarmFrameMs = 1.5;
    static int _warmFrame = -1;
    static double _warmUsed;

    // the writer asked for a whole capture (RequestReset): taken here, before the warm-up and the capture look at Synced
    static void TakeNeedReset(AIAgent agent, MainAgent ma)
    {
        lock (_needLock) if (_needReset.Count > 0 && _needReset.Remove(agent.Id)) { ma.Synced = false; ma.Notes.Clear(); ma.Warm = null; }
    }

    /// <summary>F2: whether the agent's capture can be made now (its whole state is with the writer, or the warm-up for it is done).</summary>
    public static bool Ready(AIAgent agent)
    {
        if (agent == null) return true;
        Init();
        var ma = MainOf(agent);
        TakeNeedReset(agent, ma);
        if (ma.Synced) return true;
        if (ma.Warm == null) ma.Warm = NewWarm();   // (the brain tick goes on with it from the next frame)
        return ma.Warm.Done;
    }

    static WarmState NewWarm() => new WarmState { PreWhole = new object[_m.Count], PreRef = new object[_m.Count], PreSynced = new bool[_m.Count] };

    /// <summary>
    /// F2 (main thread, once a frame from the agent's brain tick): one slice of the warm-up while the agent's next capture
    /// is a whole one; nothing otherwise. All agents together use at most WarmFrameMs a frame (one step at least).
    /// </summary>
    public static void Warm(AIAgent agent, World server, Entity player)
    {
        if (agent == null || !AISceneLog.On) return;
        Init();
        var ma = MainOf(agent);
        TakeNeedReset(agent, ma);
        if (ma.Synced) return;
        var w = ma.Warm ?? (ma.Warm = NewWarm());
        if (w.Done) return;
        int fc = UnityEngine.Time.frameCount;
        if (_warmFrame != fc) { _warmFrame = fc; _warmUsed = 0; }
        if (_warmUsed >= WarmFrameMs) return;
        long t0 = Stopwatch.GetTimestamp();
        double El() => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        string slow = null;
        _owners.Clear(); _inFreeze = true;   // the owners' States once per slice (one moment)
        try
        {
            do
            {
                long st = Stopwatch.GetTimestamp();
                string what;
                if (w.S < _s.Count)
                {
                    var a = _s[w.S++]; what = a.Key;
                    try { Frozen(a, agent, player, out _, out _, out _); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: warm-up of " + a.Key + " failed", e); }
                }
                else if (w.M < _m.Count)
                {
                    int i = w.M++; var a = _m[i]; what = a.Key;
                    try
                    {
                        if (a.Hooked)
                        {
                            object v = ValueOfLive(a, agent);
                            if (v != null) { w.PreRef[i] = v; w.PreWhole[i] = AIWText.FreezeEntries(v); w.PreSynced[i] = true; }
                        }
                        else Frozen(a, agent, player, out _, out _, out _);
                    }
                    catch (Exception e) { w.PreSynced[i] = false; AIPlayerSpikeMod.LogError("scenes: warm-up of " + a.Key + " failed", e); }
                }
                else if (!w.Tiles)
                {
                    what = "tiles";
                    try { w.Tiles = WarmTiles(w, server, player, () => _warmUsed + El() >= WarmFrameMs); }
                    catch (Exception e) { w.Tiles = true; AIPlayerSpikeMod.LogError("scenes: warm-up of the view tiles failed", e); }
                }
                else { w.Done = true; break; }
                double stepMs = (Stopwatch.GetTimestamp() - st) * 1000.0 / Stopwatch.Frequency;
                if (stepMs > 5) slow = (slow == null ? "" : slow + " ") + what + " " + AIFmt.F(stepMs, 2);
            }
            while (_warmUsed + El() < WarmFrameMs);
        }
        finally { _inFreeze = false; _owners.Clear(); }
        double ms = El();
        _warmUsed += ms; w.Ms += ms; w.Frames++;
        AISceneLog.WarmSlice(ms);
        if (ms > 5) AISceneLog.SlowLine("SCENE-SLOW warm-up slice " + AIFmt.F(ms, 2) + " ms (" + agent.Id + "): " + (slow ?? "several steps"));
        if (w.Done)
        {
            AISceneLog.WarmFinished();
            AIPlayerSpikeMod.Log("SCENES: warm-up for " + agent.Id + " done in " + w.Frames + " frames, " + AIFmt.F(w.Ms, 2) + " ms; its next capture is whole");
        }
    }

    // the view's tiles into the tile journal, one column a step; true when the rectangle is done
    static bool WarmTiles(WarmState w, World server, Entity player, Func<bool> over)
    {
        var em = server.EntityManager;
        if (!w.TileRect)
        {
            if (!em.Exists(player) || !em.HasComponent<Unity.Transforms.LocalTransform>(player)) return true;
            w.TPos = em.GetComponentData<Unity.Transforms.LocalTransform>(player).Position;
            var view = AIVision.ViewRect(w.TPos);   // the tiles in view from where the warm-up starts, with the half of now
            w.TX = view.X0; w.TX1 = view.X1; w.TZ0 = view.Y0; w.TZ1 = view.Y1;
            w.TR = new AITileReader(server);
            w.TileRect = true;
        }
        var layers = _warmLayers;
        while (w.TX <= w.TX1)
        {
            int x = w.TX++;
            for (int z = w.TZ0; z <= w.TZ1; z++)
            {
                var p = new Unity.Mathematics.int2(x, z);
                layers.Clear();
                var tiles = _warmTiles; tiles.Clear();
                w.TR.Read(p, out _, tiles);   // 칸 읽기 빠른 길 2: Layers' list without a new List per cell
                foreach (var l in tiles) layers.Add(((int)l.tileType, l.tileset));
                AIWTiles.SetLayers(x, z, layers, 0, layers.Count);
            }
            if (over()) break;
        }
        if (w.TX <= w.TX1) return false;
        w.TR = null;
        return true;
    }
    static readonly List<(int type, int set)> _warmLayers = new List<(int, int)>(8);
    static readonly List<TileCD> _warmTiles = new List<TileCD>(8);
    static readonly Dictionary<AIAgent, MainAgent> _main = new Dictionary<AIAgent, MainAgent>();
    static MainAgent MainOf(AIAgent a) { if (!_main.TryGetValue(a, out var m)) _main[a] = m = new MainAgent(); return m; }

    // M fields the writer asks to be sent in full at the agent's next observation (a count the hooks did not explain)
    static readonly object _needLock = new object();
    static readonly HashSet<string> _needFull = new HashSet<string>(StringComparer.Ordinal);   // "<agent>\u0001<index>"

    /// <summary>The capture's frozen parts (main thread fills them, the writer reads them).</summary>
    public sealed class Frame
    {
        public string Agent; public long Seq; public bool Reset;
        public object[] S; public bool[] SHave;
        public int SCheck = -1; public object SCheckFresh;
        public object[] M; public byte[] MKind; public int[] MCount;   // MKind: 0 none, 1 unchanged, 2 frozen, 3 hooked count, 4 hooked full
        public int MCheck = -1; public object MCheckFull;
        public List<NoteEntry> Notes;
        /// <summary>F2: a whole capture after a warm-up: the hooks' entries since each warmed field was frozen whole (after
        /// the fields, in order).</summary>
        public List<NoteEntry> PostNotes;
        public long Ticks0;
    }

    /// <summary>
    /// At a preparation's observation (main thread): the S and M fields frozen, the hooks' entries since the agent's
    /// last observation. The writer makes the texts and the journals' revisions (Process).
    /// </summary>
    public static Frame Freeze(AIAgent agent, Entity player, ISet<string> marks, out double stateMs, out double memMs)
    {
        Init();
        AISceneLog.OffFreeze();   // 기록 끄기: a freeze while recording is off is counted (the scenes-off line says 0)
        long t0 = Stopwatch.GetTimestamp();
        var ma = MainOf(agent);
        _owners.Clear(); _inFreeze = true;
        TakeNeedReset(agent, ma);
        var f = new Frame { Agent = agent.Id, Seq = ++ma.Seq, Reset = !ma.Synced };
        f.Notes = ma.Notes; ma.Notes = new List<NoteEntry>();
        if (f.Reset) f.Notes.Clear();
        // F2: a whole capture uses its warm-up (the copies are in the caches; the hooked fields' whole copies and notes here)
        var warm = f.Reset && ma.Warm != null && ma.Warm.Done ? ma.Warm : null;
        ma.Warm = null;
        HashSet<string> warmUsed = null;
        ma.Synced = true;
        AIWText.Marks.Clear();
        f.S = new object[_s.Count]; f.SHave = new bool[_s.Count];
        int check = _s.Count > 0 ? (int)(ma.CheckS++ % _s.Count) : -1;
        for (int i = 0; i < _s.Count; i++)
        {
            var a = _s[i];
            long ft = Stopwatch.GetTimestamp();
            try
            {
                if (!Frozen(a, agent, player, out var fz, out var live, out bool reused)) continue;
                f.S[i] = fz; f.SHave[i] = true;
                // re-check S-d: one field per observation, in turn, is frozen again without its cache; the writer compares the texts
                if (i == check && reused) { f.SCheck = i; f.SCheckFresh = a.Simple ? live : a.Static != null ? FreshStatic(a, player, live) : AIWText.Freeze(live); }
            }
            catch (Exception e) { marks.Add("fail(" + a.Key + ")"); AIPlayerSpikeMod.LogError("scenes: W field " + a.Key + " failed", e); }
            finally { a.Ticks += Stopwatch.GetTimestamp() - ft; }
        }
        foreach (var m in AIWText.Marks) marks.Add(m);   // (the S fields' marks, as before: prev-text)
        long tm = Stopwatch.GetTimestamp();
        f.M = new object[_m.Count]; f.MKind = new byte[_m.Count]; f.MCount = new int[_m.Count];
        long checkTurn = !f.Reset && _m.Count > 0 ? ma.CheckM++ : -1;
        f.MCheck = checkTurn >= 0 ? (int)(checkTurn % _m.Count) : -1;
        long checkPass = checkTurn >= 0 ? checkTurn / _m.Count : -1;
        string me = agent.Id + "\u0001";
        List<int> full = null;
        lock (_needLock)
            if (_needFull.Count > 0)
                for (int i = 0; i < _m.Count; i++) if (_needFull.Remove(me + i)) (full ?? (full = new List<int>())).Add(i);
        for (int i = 0; i < _m.Count; i++)
        {
            var a = _m[i];
            long ft = Stopwatch.GetTimestamp();
            try
            {
                if (a.Hooked)
                {
                    object v = ValueOfLive(a, agent);
                    if (v == null && StateOf(a, agent) == null) continue;
                    f.MCount[i] = AIWText.CountOf(v);
                    bool whole = f.Reset || full != null && full.Contains(i);
                    if (whole && f.Reset && warm != null && warm.PreSynced[i] && v != null && ReferenceEquals(warm.PreRef[i], v))
                    {
                        // F2: frozen whole during the warm-up (its later changes follow as PostNotes)
                        f.M[i] = warm.PreWhole[i]; f.MKind[i] = 4;
                        (warmUsed ?? (warmUsed = new HashSet<string>(StringComparer.Ordinal))).Add(a.Key);
                    }
                    else if (whole) { f.M[i] = AIWText.FreezeEntries(v); f.MKind[i] = 4; }
                    else f.MKind[i] = 3;
                    if (i == f.MCheck)
                    {
                        if (whole) f.MCheckFull = f.M[i];
                        else if (ShouldRunMCheck(f.MCount[i] > LargeMCheckThreshold, checkPass, IsMCheckFullOn()))
                            f.MCheckFull = AIWText.FreezeEntries(v);
                    }
                    continue;
                }
                if (!Frozen(a, agent, player, out var fz, out var live, out bool reused)) continue;
                if (reused && !f.Reset) f.MKind[i] = 1;
                else { f.M[i] = fz; f.MKind[i] = 2; }
                if (i == f.MCheck)
                {
                    if (f.MKind[i] == 2) f.MCheckFull = fz;
                    else if (ShouldRunMCheck(AIWText.CountOf(live) > LargeMCheckThreshold, checkPass, IsMCheckFullOn()))
                        f.MCheckFull = a.Static != null ? FreshStatic(a, player, live) : Fz(a, live);
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: memory field " + a.Key + " failed", e); }
            finally { a.Ticks += Stopwatch.GetTimestamp() - ft; }
        }
        _inFreeze = false; _owners.Clear();
        // F2: the notes of the fields sent from their warm-up copies (a field frozen again now has them in its copy)
        if (warmUsed != null)
        {
            f.PostNotes = new List<NoteEntry>();
            foreach (var n in warm.PostNotes) if (warmUsed.Contains(n.Field)) f.PostNotes.Add(n);
        }
        long t1 = Stopwatch.GetTimestamp();
        stateMs = (tm - t0) * 1000.0 / Stopwatch.Frequency;
        memMs = (t1 - tm) * 1000.0 / Stopwatch.Frequency;
        return f;
    }

    static object ValueOfLive(Acc a, AIAgent agent)
    {
        if (a.Static != null) return a.SG.Get(null);
        var st = StateOf(a, agent);
        return st == null ? null : a.G.Get(st);
    }

    // a static cache frozen again without its cache (the check's fresh copy)
    static object FreshStatic(Acc a, Entity player, object d)
    {
        if (UnwrapWorldField(d, out var unwrapped)) return Fz(a, unwrapped);
        if (!(d is IDictionary dict)) return Fz(a, d);
        var mine = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (DictionaryEntry de in dict)
        {
            if (de.Key is Entity e) { if (e == player) return Fz(a, de.Value); continue; }
            var kt = de.Key.GetType();
            if (!_tupleFields.TryGetValue(kt, out var tf)) _tupleFields[kt] = tf = new[] { kt.GetField("Item1"), kt.GetField("Item2") };
            if (tf[0] != null && tf[0].GetValue(de.Key) is Entity e1 && e1 == player) mine[AIWText.Of(tf[1]?.GetValue(de.Key))] = de.Value;
        }
        return Fz(a, mine);
    }

    /// <summary>Invalidates any warmed snapshot and schedules a full resync for a hooked M field whose collection was cleared or bulk-loaded in place.</summary>
    public static void RequestFull(AIAgent agent, string field)
    {
        if (agent == null || string.IsNullOrEmpty(field) || _hookIdx == null) return;
        if (!_hookIdx.TryGetValue(field, out int hi)) return;
        if (!_main.TryGetValue(agent, out var ma)) return;
        var w = ma.Warm;
        if (w != null && hi < w.PreSynced.Length)
        {
            w.PreSynced[hi] = false;
            w.PreRef[hi] = null;
            w.PreWhole[hi] = null;
            if (w.PostNotes.Count > 0) w.PostNotes.RemoveAll(n => string.Equals(n.Field, field, StringComparison.Ordinal));
        }
        if (ma.Synced)
        {
            if (ma.Notes.Count > 0) ma.Notes.RemoveAll(n => string.Equals(n.Field, field, StringComparison.Ordinal));
            lock (_needLock) _needFull.Add(agent.Id + "\u0001" + hi);
        }
    }

    /// <summary>A hook (main thread): an entry of an M field changed (value null = removed; isSet: a set element, value "1").</summary>
    public static void Note(string field, object entryKey, object value, bool isSet = false)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (!AISceneLog.On) return;
            var a = AIAgent.Cur;
            if (a == null) return;
            var m = MainOf(a);
            if (!m.Synced)
            {
                // the next observation sends the whole state; F2: a field the warm-up already froze whole notes its
                // changes from that moment (they follow its copy in that capture)
                var w = m.Warm;
                if (w != null && _hookIdx != null && _hookIdx.TryGetValue(field, out int hi) && w.PreSynced[hi])
                    w.PostNotes.Add(new NoteEntry { Field = field, Key = field + "|" + AIWText.Of(entryKey), Value = value == null ? null : isSet ? "1" : AIWText.Of(value) });
                return;
            }
            m.Notes.Add(new NoteEntry { Field = field, Key = field + "|" + AIWText.Of(entryKey), Value = value == null ? null : isSet ? "1" : AIWText.Of(value) });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: memory note " + field + " failed", e); }
        finally { _hookTicks += Stopwatch.GetTimestamp() - t0; }
    }

    /// <summary>M2: the memory hooks' main-thread time (ms, since the mod started).</summary>
    public static double HookMs => _hookTicks * 1000.0 / Stopwatch.Frequency;
    static long _hookTicks;

    /// <summary>The defaults of the S fields (the play file's sdef line).</summary>
    public static List<KeyValuePair<string, string>> Defaults()
    {
        Init();
        var l = new List<KeyValuePair<string, string>>();
        foreach (var a in _s) if (a.DefaultText != null) l.Add(new KeyValuePair<string, string>(a.StateKey, a.DefaultText));
        return l;
    }

    /// <summary>The default text of an S field ("s:<field>"; null when it has none).</summary>
    public static string DefaultOf(string key)
    {
        Init();
        return _sByKey.TryGetValue(key, out var a) ? a.DefaultText : null;
    }

    /// <summary>The live window's text of an S key from a capture's frozen copies (main thread, on demand; null: not captured).</summary>
    public static string StateText(Frame f, string key)
    {
        Init();
        if (f == null || !_sByKey.TryGetValue(key, out var a) || !f.SHave[a.Index]) return DefaultOf(key);
        // 2차 수정: the whole text (a split field composed from its entries, as the replay does), never cut at 32 KB
        return AIWText.StateParts(f.S[a.Index], new List<KeyValuePair<string, string>>(), out _, out _);
    }

    /// <summary>
    /// S0 formal run: the field table and the default texts before the first observation (main thread, when an AI is
    /// about to join — the first observation of the play made them; the likely cause of its 62.8 ms), and the type answers and compiled
    /// getters of every field's type on a pool thread (they are the same whoever makes them).
    /// </summary>
    public static void Prewarm()
    {
        Init();
        if (_warmed) return;
        _warmed = true;
        var types = new List<Type>();
        foreach (var a in _s) types.Add(WarmTypeOf(a));
        foreach (var a in _m) types.Add(WarmTypeOf(a));
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { var seen = new HashSet<Type>(); foreach (var t in types) AIWText.Warm(t, 0, seen); }
            catch (Exception e) { AISceneLog.BgLog("SCENES: type warm-up failed " + e.GetType().Name + ": " + e.Message); }
        });
    }
    static bool _warmed;

    /// <summary>A new world (or recording turned on again): every agent's journals start again at its next observation.</summary>
    public static void ResetAll()
    {
        foreach (var kv in _main) { kv.Value.Synced = false; kv.Value.Notes.Clear(); kv.Value.Warm = null; }
    }

    /// <summary>The writer could not process a capture of this agent: its next observation sends the whole state again.</summary>
    public static void RequestReset(string agentId) { lock (_needLock) _needReset.Add(agentId ?? ""); }
    static readonly HashSet<string> _needReset = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>F3: the capture of this agent did not reach the writer: its next observation sends the whole state again.</summary>
    public static void Unsync(string agentId)
    {
        foreach (var kv in _main) if (kv.Key.Id == agentId) { kv.Value.Synced = false; kv.Value.Notes.Clear(); kv.Value.Warm = null; }
    }

    // ==== the scene writer thread: the journals

    /// <summary>F6: the revisions of history the live journals keep (a preparation's window asks for its own observation's).</summary>
    public const long KeepRevs = 256;
    static readonly object _bg = new object();   // the writer's journals (the live window reads them under it)

    sealed class BgAgent
    {
        public readonly AIJournal State = new AIJournal { KeepRevs = KeepRevs };
        public long StatePending = 1; public bool StateSynced;
        public readonly AIJournal Mem = new AIJournal { KeepRevs = KeepRevs };
        public long MemPending = 1; public bool MemSynced;
        public readonly List<KeyValuePair<string, string>> MemChanges = new List<KeyValuePair<string, string>>();
        public readonly Dictionary<string, HashSet<string>> Keys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // field → its entry keys now
        public object[] SRef; public string[] SText;   // the text of the last frozen copy per S field (made once per copy)
        public string[] SMarker; public List<KeyValuePair<string, string>>[] SEntries; public bool[] STrunc;   // 2차 수정: its split entries
        public readonly Dictionary<long, long> MemRevOfSeq = new Dictionary<long, long>();
        public long LastSeq;

        public HashSet<string> KeysOf(string field) { if (!Keys.TryGetValue(field, out var k)) Keys[field] = k = new HashSet<string>(StringComparer.Ordinal); return k; }

        public bool Set(string field, string key, string value)
        {
            if (!Mem.Apply(MemPending, key, value)) return false;
            if (value == null) KeysOf(field).Remove(key); else KeysOf(field).Add(key);
            MemChanges.Add(new KeyValuePair<string, string>(key, value));
            Interlocked.Increment(ref MemChangesN);
            return true;
        }
    }
    static readonly Dictionary<string, BgAgent> _bgAgents = new Dictionary<string, BgAgent>(StringComparer.Ordinal);
    static BgAgent BgOf(string id) { if (!_bgAgents.TryGetValue(id ?? "", out var b)) _bgAgents[id ?? ""] = b = new BgAgent(); return b; }

    public static long MemChangesN, MemChecks, MemCheckMismatch, MemResyncs, StateChanges, CacheChecks, CacheMismatch;
    /// <summary>2차 수정: split S field captures and fields cut at the hard cap (truncated(field)), all agents.</summary>
    public static long SplitFields, Truncated;
    static readonly List<KeyValuePair<string, string>> _check = new List<KeyValuePair<string, string>>();
    public static long MemChanges => Interlocked.Read(ref MemChangesN);
    static readonly List<KeyValuePair<string, string>> _tmp = new List<KeyValuePair<string, string>>();
    static readonly List<string> _gone = new List<string>();

    /// <summary>What the writer made of a capture: the journal lines (state, mem; null: no change), the revisions, the hashes, marks and events.</summary>
    public sealed class Done
    {
        public AIJournal.Line StateLine, MemLine;
        public long StateRev = -1, MemRev = -1;
        public readonly SortedDictionary<string, string> Hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        public readonly SortedSet<string> Marks = new SortedSet<string>(StringComparer.Ordinal);
        public readonly List<string> Events = new List<string>();
        public double Ms;
    }

    /// <summary>The scene writer: a capture's texts into the agent's journals (in capture order).</summary>
    public static Done Process(Frame f)
    {
        long t0 = Stopwatch.GetTimestamp();
        var d = new Done();
        lock (_bg)
        {
            var b = BgOf(f.Agent);
            // memory: the hooks' entries since the last observation, then the fields
            if (f.Reset) { b.Mem.Reset(b.MemPending); b.MemChanges.Clear(); b.Keys.Clear(); b.MemSynced = false; }
            if (b.MemSynced && f.Notes != null) foreach (var n in f.Notes) b.Set(n.Field, n.Key, n.Value);
            // S: the texts (one per frozen copy), defaults left out
            if (b.SRef == null || b.SRef.Length != f.S.Length)
            {
                b.SRef = new object[f.S.Length]; b.SText = new string[f.S.Length];
                b.SMarker = new string[f.S.Length]; b.SEntries = new List<KeyValuePair<string, string>>[f.S.Length]; b.STrunc = new bool[f.S.Length];
            }
            var now = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < f.S.Length; i++)
            {
                if (!f.SHave[i]) continue;
                var a = _s[i];
                try
                {
                    string text;
                    if (ReferenceEquals(b.SRef[i], f.S[i]) && b.SText[i] != null) text = b.SText[i];
                    else
                    {
                        // 2차 수정: whole, or split into entries (a big collection or a value longer than 32 KB); never cut there
                        var entries = b.SEntries[i] ?? (b.SEntries[i] = new List<KeyValuePair<string, string>>());
                        text = AIWText.StateParts(f.S[i], entries, out b.SMarker[i], out b.STrunc[i]);
                        b.SRef[i] = f.S[i]; b.SText[i] = text;
                    }
                    if (i == f.SCheck)
                    {
                        Interlocked.Increment(ref CacheChecks);
                        if (AIWText.StateParts(f.SCheckFresh, _check, out _, out _) != text) { Interlocked.Increment(ref CacheMismatch); d.Marks.Add("cache-mismatch(" + a.Key + ")"); }
                    }
                    if (text == a.DefaultText) continue;
                    if (b.STrunc[i]) { d.Marks.Add("truncated(" + a.Key + ")"); Interlocked.Increment(ref Truncated); }
                    if (b.SMarker[i] == null) now[a.StateKey] = text;
                    else
                    {
                        now[a.StateKey] = b.SMarker[i];
                        foreach (var e in b.SEntries[i]) now[AIWStateParts.EntryKey(a.StateKey, e.Key)] = e.Value;
                        Interlocked.Increment(ref SplitFields);
                    }
                }
                catch (Exception e) { d.Marks.Add("fail(" + a.Key + ")"); AISceneLog.BgLog("SCENES: W field " + a.Key + " text failed: " + e.Message); }
            }
            d.StateRev = StateTick(b, f.Reset, now, f.Agent, out d.StateLine);
            d.Hashes["state"] = b.State.HashAt(d.StateRev, out var sh) ? AIJournal.HashText(sh) : "";
            // M: frozen fields against the journal; hooked fields by their count
            bool reset = !b.MemSynced;
            for (int i = 0; i < f.M.Length; i++)
            {
                var a = _m[i];
                try
                {
                    switch (f.MKind[i])
                    {
                        case 2: case 4:
                            AIWText.Entries(f.M[i], _tmp);
                            Diff(b, a.Key, _tmp);
                            break;
                        case 3:
                            if (reset) break;   // (a reset capture sends hooked fields whole: kind 4)
                            if (f.MCount[i] != b.KeysOf(a.Key).Count)
                            {
                                // a load or a clear the hooks did not see: sent whole at the next observation; until then this
                                // field's journal is not the game's
                                Interlocked.Increment(ref MemResyncs);
                                lock (_needLock) _needFull.Add(f.Agent + "\u0001" + i);
                                d.Marks.Add("journal-gap(resync:" + a.Key + ")");
                            }
                            break;
                    }
                }
                catch (Exception e) { AISceneLog.BgLog("SCENES: memory field " + a.Key + " failed: " + e.Message); }
            }
            // F2: a whole capture after a warm-up: the hooked fields' changes since their warm-up copies, in order (absolute
            // values: the field as it is at the capture; core-tests SCENE-FINAL checks this rule on a journal)
            if (f.Reset && f.PostNotes != null) foreach (var n in f.PostNotes) b.Set(n.Field, n.Key, n.Value);
            b.MemSynced = true;
            // 3.5: one field in full against the journal, in turn (after this observation's own changes)
            if (f.MCheck >= 0 && f.MCheckFull != null && !f.Reset)
            {
                var a = _m[f.MCheck];
                try
                {
                    AIWText.Entries(f.MCheckFull, _tmp);
                    int fixedN = Diff(b, a.Key, _tmp);
                    Interlocked.Increment(ref MemChecks);
                    if (fixedN > 0)
                    {
                        Interlocked.Increment(ref MemCheckMismatch);
                        d.Events.Add(AIScene.EventJson("memcheck", "", AIScene.F("field", a.Key), AIScene.F("fixed", fixedN), AIScene.F("rev", b.MemPending)));
                    }
                }
                catch (Exception e) { AISceneLog.BgLog("SCENES: memory check " + a.Key + " failed: " + e.Message); }
            }
            long rev = b.MemPending;
            if (f.Reset || b.MemChanges.Count > 0)
            {
                d.MemLine = new AIJournal.Line { Kind = "mem", Agent = f.Agent, Rev = rev, Reset = f.Reset };
                if (f.Reset) d.MemLine.Changes.AddRange(b.Mem.Entries());
                else d.MemLine.Changes.AddRange(b.MemChanges);
                b.MemChanges.Clear();
                b.MemPending = rev + 1;
                d.MemRev = rev;
            }
            else d.MemRev = rev - 1;
            d.Hashes["mem"] = d.MemRev >= 0 && b.Mem.HashAt(d.MemRev, out var mh) ? AIJournal.HashText(mh) : "";
            b.MemRevOfSeq[f.Seq] = d.MemRev; b.LastSeq = f.Seq;
            if (b.MemRevOfSeq.Count > 512) { var old = new List<long>(); foreach (var k in b.MemRevOfSeq.Keys) if (k < f.Seq - 256) old.Add(k); foreach (var k in old) b.MemRevOfSeq.Remove(k); }
            CountSizes();
        }
        d.Ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        return d;
    }

    // The state journal carries only fields that changed since the agent's last observation.

    static long StateTick(BgAgent b, bool reset, Dictionary<string, string> now, string agent, out AIJournal.Line line)
    {
        line = null;
        if (reset) b.StateSynced = false;
        bool whole = !b.StateSynced;
        long rev = b.StatePending;
        if (whole) b.State.Reset(rev);
        var ch = new List<KeyValuePair<string, string>>();
        foreach (var kv in now) if (b.State.Apply(rev, kv.Key, kv.Value)) ch.Add(kv);
        // back at its default: removed (F1: the keys walked without sorting; only the few gone ones are sorted)
        _gone.Clear();
        foreach (var k in b.State.Keys) if (!now.ContainsKey(k)) _gone.Add(k);
        _gone.Sort(StringComparer.Ordinal);
        foreach (var k in _gone) if (b.State.Apply(rev, k, null)) ch.Add(new KeyValuePair<string, string>(k, null));
        b.StateSynced = true;
        Interlocked.Add(ref StateChanges, ch.Count);
        if (!whole && ch.Count == 0) return rev - 1;
        line = new AIJournal.Line { Kind = "state", Agent = agent, Rev = rev, Reset = whole };
        line.Changes.AddRange(whole ? b.State.Entries() : ch);
        b.StatePending = rev + 1;
        return rev;
    }

    /// <summary>The field's entries now against the journal: changed and new entries set, gone entries removed.</summary>
    static int Diff(BgAgent b, string field, List<KeyValuePair<string, string>> now)
    {
        string prefix = field + "|";
        int n = 0;
        var have = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in now)
        {
            string key = prefix + kv.Key;
            have.Add(key);
            if (b.Set(field, key, kv.Value)) n++;
        }
        var gone = new List<string>();
        foreach (var k in b.KeysOf(field)) if (!have.Contains(k)) gone.Add(k);
        foreach (var k in gone) if (b.Set(field, k, null)) n++;
        return n;
    }

    /// <summary>
    /// The value of a memory key at the revision a capture closed (the live window's "mem:" view, main thread): waits
    /// up to waitMs for the writer to process that capture; null when it did not in time or the journal does not cover it.
    /// </summary>
    public static string MemAt(AIWCapture c, string key, int waitMs = 200)
    {
        if (c == null || !c.WaitProcessed(waitMs) || c.MemRev < 0) return null;
        lock (_bg)
        {
            var b = BgOf(c.Agent);
            return b.Mem.KnownAt(c.MemRev) ? b.Mem.At(key, c.MemRev) ?? "" : null;
        }
    }

    /// <summary>The writer (in capture order): the memory revision an agent's capture closed (-1: none or too old).</summary>
    public static long MemRevOfSeq(string agentId, long seq)
    {
        lock (_bg)
        {
            var b = BgOf(agentId);
            return seq > 0 && b.MemRevOfSeq.TryGetValue(seq, out long r) ? r : -1;
        }
    }

    /// <summary>The agent's captures so far (main thread; a calculation record names the last one).</summary>
    public static long SeqNow(AIAgent agent) => agent != null && _main.TryGetValue(agent, out var m) ? m.Seq : 0;

    /// <summary>M2: the live journals' sizes — current entries and kept history entries (memory, state; all agents), as
    /// the writer last counted them (the main thread reads them without waiting on the writer).</summary>
    public static void Sizes(out long entries, out long history)
    {
        entries = Interlocked.Read(ref _sizeEntries); history = Interlocked.Read(ref _sizeHistory);
    }
    static long _sizeEntries, _sizeHistory;

    static void CountSizes()
    {
        long e = 0, h = 0;
        foreach (var kv in _bgAgents) { e += kv.Value.Mem.Count + kv.Value.State.Count; h += kv.Value.Mem.HistoryEntries + kv.Value.State.HistoryEntries; }
        Interlocked.Exchange(ref _sizeEntries, e); Interlocked.Exchange(ref _sizeHistory, h);
    }
}
