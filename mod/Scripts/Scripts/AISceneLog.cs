// The main thread queues frozen observations and tile changes in order. The background writer makes
// state and memory journal revisions, writes them alongside tile and calculation records, and keeps a
// bounded mirror for file rotation. Each play file starts with defaults and current journal contents.
// Recording is off by default. AIPlayers/scenes.on enables it unless AIPlayers/scenes.off exists.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using PugTilemap;
using UnityEngine;

public static class AISceneLog
{
    public const long DefaultCapBytes = 2L << 30;
    public const int MemberEvery = 32;

    sealed class Item
    {
        public AIJournal.Line JLine; // S0w: a journal revision
        public AICalcRecord Calc;    // S0w: a calculation record
        public string CalcAgent; public long CalcSeq;   // S0 live run: the agent's last capture when the calculation began (its memRev)
        public AIWCapture CapState;  // S0 live run: an observation's frozen S and M fields (the writer makes the journals' revisions)
        public string RefName, RefText;   // S0w: a reference file (scenes/ref/<name>), written once
        public string Dir, World;    // where the play file goes
        public bool Close; public string Why;
    }

    // ---- S0w: the settings revision and the data table (main thread, Refresh)
    public static string SettingsRev { get; private set; } = "";
    public static string DataTableHash { get; private set; } = "";
    static string _settingsText;
    static float _settingsAt = -10f;
    static List<KeyValuePair<string, string>> _sdef;
    static string _lastWorld;

    static readonly object _lock = new object();
    static readonly Queue<Item> _q = new Queue<Item>();
    static readonly Queue<string> _logs = new Queue<string>();
    static readonly AutoResetEvent _signal = new AutoResetEvent(false);
    static Thread _thread;
    static bool _off = true, _quitHooked, _probeDone;
    static float _lastRefresh = -10f;
    static long _cap = DefaultCapBytes;
    static string _root, _build, _worldId, _worldHash;
    static AISceneStats _stats = new AISceneStats();
    // background thread only
    static FileStream _fs; static AISceneFile.Writer _w; static string _file, _fileDir;
    // A new play file starts with the journals as last written.
    static AIJournals _mirror = new AIJournals();
    static string _mirrorWorld;
    static readonly HashSet<string> _refsWritten = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>F8: "<Application.version> <buildGUID>" (main thread, once).</summary>
    public static string GameVersion { get; private set; } = "";
    static string _membersWorld, _membersText = "";
    static DateTime _membersTime;
    // The background writer includes recent calculation records in a new play file.
    static readonly Queue<string> _calcOrder = new Queue<string>();
    const int HeaderCalcs = 64;

    public static bool On { get { if (!_switchRead) ReadSwitch(); return !_off; } }

    // Read both switches before the first observation, then every two seconds in Refresh.
    static bool _switchRead;
    static void ReadSwitch()
    {
        _switchRead = true;
        try
        {
            if (_root == null) _root = Path.Combine(Application.persistentDataPath, "AIPlayers");
            bool wantOn = File.Exists(Path.Combine(_root, "scenes.on")) && !File.Exists(Path.Combine(_root, "scenes.off"));
            _off = !wantOn;
            if (wantOn) AIPlayerSpikeMod.Log("SCENES: recording ON (scenes.on)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: switch read failed", e); }
    }

    // Count unexpected captures or writes while recording is off.
    static readonly AISceneOffStats _offStats = new AISceneOffStats();
    /// <summary>A capture of an agent's state while recording is off (must stay 0: AIWState.Freeze counts it).</summary>
    public static void OffFreeze() { if (_off) _offStats.Freezes++; }
    static void OffLine(string why) { if (_offStats.Decisions > 0 || _offStats.Freezes > 0 || _offStats.Queued > 0) { AIPlayerSpikeMod.Log(_offStats.Line(why)); _offStats.Clear(); } }
    public static AISceneStats Stats => _stats;

    static string Build
    {
        get
        {
            if (_build == null)
            {
                try { _build = typeof(AISceneLog).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 12); }
                catch { _build = "unknown"; }
            }
            return _build;
        }
    }

    // ---- main thread

    /// <summary>Switches (once every 2 s) and the background messages; called from the per-tick loop.</summary>
    public static void Refresh(float now)
    {
        Pump();
        if (now - _lastRefresh < 2f) return;
        _lastRefresh = now;
        try
        {
            if (GameVersion == "") { try { GameVersion = Application.version + " " + Application.buildGUID; } catch { GameVersion = "unknown"; } }
            if (_root == null) _root = Path.Combine(Application.persistentDataPath, "AIPlayers");
            // logbg (log-stall.md 6절 1c): the switch files from the poll thread (Core/AIFileWatch.cs, ≤~0.5 s old), no file look here
            bool hasOff = AIFileFlags.Exists(Path.Combine(_root, "scenes.off"));
            bool off = hasOff || !AIFileFlags.Exists(Path.Combine(_root, "scenes.on"));
            _switchRead = true;
            if (off != _off)
            {
                _off = off; AIPlayerSpikeMod.Log($"SCENES: recording {(off ? (hasOff ? "OFF (scenes.off)" : "OFF") : "ON (scenes.on)")}");
                if (off) Close(hasOff ? "scenes.off" : "scenes.on removed");
                else { OffLine("recording on again"); AIWState.ResetAll(); AIWTiles.Reset(); }   // S0w: the journals missed what changed while off: they start again
            }
            if (!_off) RefreshRefs(now);
            long cap = DefaultCapBytes;
            if (AITestSwitches.Test)
            {
                string capFile = Path.Combine(_root, "scenes-cap-mb.txt");
                if (AIFileFlags.Exists(capFile) && long.TryParse(File.ReadAllText(capFile).Trim(), out long mb) && mb > 0) cap = mb << 20;   // TEST ONLY: read while it is there
                if (!_probeDone && AIFileFlags.Exists(Path.Combine(_root, "fmtprobe.on"))) { _probeDone = true; StartFmtProbe(); }
            }
            if (cap != _cap) { _cap = cap; AIPlayerSpikeMod.Log($"SCENES: cap {cap >> 20} MB{(cap != DefaultCapBytes ? " (TEST ONLY scenes-cap-mb.txt)" : "")}"); }
            if (!_quitHooked) { _quitHooked = true; Application.quitting += () => Close("quit", 1000); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: switch check failed", e); }
    }

    /// <summary>
    /// S0w (2.3 설정·게임 데이터): the settings revision (decisions-settings.json as read, the test switches, the world's
    /// AI members; a new text → scenes/ref/settings-<rev>.json) and, once, the data table (enum names: objects,
    /// conditions, tile types, tilesets → scenes/ref/data-<hash>.json).
    /// </summary>
    static void RefreshRefs(float now)
    {
        if (now - _settingsAt < 10f && _settingsText != null) return;   // every 10 s (it reads the world settings file)
        _settingsAt = now;
        try
        {
            var sb = new StringBuilder();
            sb.Append("{\"decisions\":").Append(JsonUtility.ToJson(AIDecisionsApi.Settings()));
            sb.Append(",\"switches\":{");
            bool first = true;
            foreach (var f in typeof(AITestSwitches).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            {
                if (f.FieldType != typeof(bool)) continue;
                if (!first) sb.Append(','); first = false;
                AISceneJson.Str(sb, f.Name); sb.Append(':').Append((bool)f.GetValue(null) ? "true" : "false");
            }
            sb.Append("},\"members\":[");
            string wid = AIPlayerSpikeMod.WorldId;
            if (!string.IsNullOrEmpty(wid))
            {
                // S5: the world settings file is read again only when it changed (its time) or the world did
                string mp = AIWorldSettings.PathFor(wid);
                var mst = AIFileFlags.Get(mp);   // logbg: the time from the poll thread
                DateTime mt = mst.Exists ? mst.WriteUtc : DateTime.MinValue;
                if (wid != _membersWorld || mt != _membersTime)
                {
                    _membersWorld = wid; _membersTime = mt;
                    var ms = new List<string>(AIWorldSettings.Members(wid)); ms.Sort(StringComparer.Ordinal);
                    var mb = new StringBuilder();
                    for (int i = 0; i < ms.Count; i++) { if (i > 0) mb.Append(','); AISceneJson.Str(mb, ms[i]); }
                    _membersText = mb.ToString();
                }
                sb.Append(_membersText);
            }
            sb.Append("]}");
            string text = sb.ToString();
            if (text != _settingsText)
            {
                _settingsText = text;
                SettingsRev = AIIds.Hash(text);
                EnqueueRef("settings-" + SettingsRev + ".json", text);
            }
            if (DataTableHash == "")
            {
                var t = new AIDataTable { Game = GameVersion };   // F8: the hash changes with the game
                t.Add("ObjectID", typeof(ObjectID)); t.Add("ConditionID", typeof(ConditionID));
                t.Add("TileType", typeof(TileType)); t.Add("Tileset", typeof(Tileset));
                string dt = t.ToJson();
                DataTableHash = AIIds.Hash(dt);
                EnqueueRef("data-" + DataTableHash + ".json", dt);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: settings / data table failed", e); }
    }

    static void EnqueueRef(string name, string text)
    {
        if (_root == null) return;
        lock (_lock) _q.Enqueue(new Item { RefName = name, RefText = text });
        EnsureThread(); _signal.Set();
    }

    /// <summary>S0w: before a capture — a new world starts the journals again; the state defaults once.</summary>
    public static void BeforeCapture()
    {
        string wid = AIPlayerSpikeMod.WorldId ?? "no-world";
        if (_lastWorld != wid)
        {
            if (_lastWorld != null) { AIWState.ResetAll(); AIWTiles.Reset(); }
            _lastWorld = wid;
        }
        if (_sdef == null) { try { _sdef = AIWState.Defaults(); } catch (Exception e) { _sdef = new List<KeyValuePair<string, string>>(); AIPlayerSpikeMod.LogError("scenes: state defaults failed", e); } }
    }

    /// <summary>S0w: a journal revision (queued in the order the revisions close).</summary>
    public static void Journal(AIJournal.Line line)
    {
        if (_off || line == null) return;
        try
        {
            if (_root == null) _root = Path.Combine(Application.persistentDataPath, "AIPlayers");
            string wid = AIPlayerSpikeMod.WorldId ?? "no-world";
            if (wid != _worldId) { _worldId = wid; _worldHash = AIIds.Hash(wid); }
            lock (_lock)
            {
                if (_q.Count < 4000) { _q.Enqueue(new Item { JLine = line, Dir = Path.Combine(_root, "scenes", _worldHash), World = _worldHash }); line = null; }
                else { _stats.Dropped++; _stats.JournalDropped++; }
            }
            if (line != null)
            {
                // After a dropped revision, write the full journal again at the next observation.
                if (line.Kind == "tile") AIWTiles.Reset(); else AIWState.Unsync(line.Agent);
                return;
            }
            EnsureThread();
            _signal.Set();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: journal failed", e); }
    }

    /// <summary>
    /// S0 live run: an observation's frozen S and M fields (main thread, at the capture): the writer makes their texts
    /// and the journals' revisions in capture order. A capture the queue cannot take resyncs the agent (its next
    /// observation sends the whole state).
    /// </summary>
    public static void CaptureState(AIWCapture c)
    {
        if (_off || c?.Frame == null) return;
        try
        {
            if (_root == null) _root = Path.Combine(Application.persistentDataPath, "AIPlayers");
            string wid = AIPlayerSpikeMod.WorldId ?? "no-world";
            if (wid != _worldId) { _worldId = wid; _worldHash = AIIds.Hash(wid); }
            bool queued = false;
            lock (_lock)
            {
                if (_q.Count < 4000) { _q.Enqueue(new Item { CapState = c, Dir = Path.Combine(_root, "scenes", _worldHash), World = _worldHash }); queued = true; }
                else { _stats.Dropped++; _stats.JournalDropped++; }
            }
            if (!queued) { AIWState.Unsync(c.Frame.Agent); return; }
            EnsureThread();
            _signal.Set();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: capture state failed", e); }
    }

    /// <summary>A message from the writer thread into the Player.log (Pump writes it on the main thread).</summary>
    public static void BgLog(string m) => Log(m);

    /// <summary>Queue a calculation with the capture sequence used to find its memory revision.</summary>
    public static void Calc(AICalcRecord rec, string agentId = null, long capSeq = 0)
    {
        if (_off || rec == null) return;
        try
        {
            if (_root == null) _root = Path.Combine(Application.persistentDataPath, "AIPlayers");
            string wid = AIPlayerSpikeMod.WorldId ?? "no-world";
            if (wid != _worldId) { _worldId = wid; _worldHash = AIIds.Hash(wid); }
            lock (_lock) _q.Enqueue(new Item { Calc = rec, CalcAgent = agentId, CalcSeq = capSeq, Dir = Path.Combine(_root, "scenes", _worldHash), World = _worldHash });
            EnsureThread();
            _signal.Set();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: calc record failed", e); }
    }

    /// <summary>The background messages into the Player.log (main thread).</summary>
    public static void Pump()
    {
        while (true)
        {
            string m;
            lock (_lock) { if (_logs.Count == 0) return; m = _logs.Dequeue(); }
            AIPlayerSpikeMod.Log(m);
        }
    }

    /// <summary>
    /// Ends the play file (leaving the world, mod shutdown, quit): stats, flush, close. Waits up to waitMs (S0 code review
    /// S3: leaving the world does not wait on the main thread; the shutdown and the quit wait a little so the file ends).
    /// </summary>
    public static void Close(string why, int waitMs = 0)
    {
        if (_off) OffLine(why);
        // re-check N4/N5 (main thread): every memory hook of the play and the costliest S fields, into the play's stats
        try
        {
            double hooks = AIWState.HookMs;
            _stats.HooksAllMs = hooks - _hooksAtPlayStart;
            _hooksAtPlayStart = hooks;
            _stats.FieldTop = AIWState.TopFields(10);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("scenes: play cost numbers failed", e); }
        if (_thread == null) return;
        var done = new ManualResetEvent(false);
        _closeDone = done;
        lock (_lock) _q.Enqueue(new Item { Close = true, Why = why });
        _signal.Set();
        try { done.WaitOne(waitMs); } catch { }
        Pump();
    }
    static volatile ManualResetEvent _closeDone;
    static double _hooksAtPlayStart;

    /// <summary>One preparation's observation: the recording's main-thread cost there (snapshot, wide capture, hooks).</summary>
    public static void ObservationCost(double ms)
    {
        if (_off || AIAgent.Cur?.Id == null) return;
        _stats.Observation(ms);
    }

    /// <summary>S0 final review F2: one frame's slice of the recording's warm-up (AIWState.Warm; main thread).</summary>
    public static void WarmSlice(double ms) { if (!_off) _stats.WarmSlice(ms); }
    public static void WarmFinished() { if (!_off) _stats.WarmFinished(); }
    /// <summary>A SCENE-SLOW line of the recording outside an observation (the warm-up), at most 20 per process.</summary>
    public static void SlowLine(string line) { if (!_off && ++_slowLines <= 20) AIPlayerSpikeMod.Log(line); }
    static int _slowLines;

    static void EnsureThread()
    {
        if (_off) _offStats.Queued++;   // (every queueing calls this; while off nothing may be queued)
        if (_thread != null && _thread.IsAlive) return;
        _thread = new Thread(Work) { IsBackground = true, Name = "AIScenes", Priority = System.Threading.ThreadPriority.BelowNormal };
        _thread.Start();
    }

    static void Log(string m) { lock (_lock) { if (_logs.Count < 200) _logs.Enqueue(m); } }

    // ---- background thread

    static void Work()
    {
        var batch = new List<Item>();
        while (true)
        {
            _signal.WaitOne(1000);
            batch.Clear();
            lock (_lock) while (_q.Count > 0) batch.Add(_q.Dequeue());
            long busy0 = Stopwatch.GetTimestamp();
            foreach (var it in batch)
            {
                try
                {
                    if (it.Close) { CloseFile(it.Why); _closeDone?.Set(); continue; }
                    if (it.RefName != null) { WriteRef(it.RefName, it.RefText); continue; }
                    if (it.CapState != null)
                    {
                        // S0 live run: the observation's S and M fields into texts and journal revisions (state, then mem)
                        AIWState.Done d = null;
                        try { d = AIWState.Process(it.CapState.Frame); }
                        catch (Exception e)
                        {
                            // the journals may be half written: the agent sends its whole state again at its next observation
                            _stats.Errors++; Log("SCENES: capture state failed " + e.GetType().Name + ": " + e.Message);
                            AIWState.RequestReset(it.CapState.Frame.Agent);
                            var bad = new AIWState.Done(); bad.Marks.Add("journal-gap(error)");
                            it.CapState.SetProcessed(bad);
                            continue;
                        }
                        it.CapState.SetProcessed(d);
                        _stats.CapBg(d.Ms);
                        if (d.StateLine != null) WriteJournal(d.StateLine, it.Dir, it.World);
                        if (d.MemLine != null) WriteJournal(d.MemLine, it.Dir, it.World);
                        foreach (var ev in d.Events) { WriteLine(ev); _stats.Events++; }
                        continue;
                    }
                    if (it.JLine != null) { WriteJournal(it.JLine, it.Dir, it.World); continue; }
                    if (it.Calc != null)
                    {
                        // S0w: a calculation record: into the mirror, then the file (opened for its world)
                        if (_file == null || _fileDir != it.Dir) OpenFile(it.Dir, it.World);
                        if (it.CalcAgent != null) { long mr = AIWState.MemRevOfSeq(it.CalcAgent, it.CalcSeq); it.Calc.MemRev = mr; it.Calc.World.MemRev = mr; }
                        _mirror.Calcs[it.Calc.Id] = it.Calc; string jl = it.Calc.ToJson(); _stats.CalcLines++;
                        _calcOrder.Enqueue(it.Calc.Id);
                        while (_calcOrder.Count > HeaderCalcs) _mirror.Calcs.Remove(_calcOrder.Dequeue());   // F6: the mirror keeps the recent ones
                        long b0 = _w.Bytes;
                        WriteLine(jl);
                        _stats.JournalBytes += _w.Bytes - b0;
                        continue;
                    }
                }
                catch (Exception e)
                {
                    _stats.Errors++;
                    Log("SCENES: writer error " + e.GetType().Name + ": " + e.Message);
                    try { _w?.Dispose(); _fs?.Dispose(); } catch { }
                    _w = null; _fs = null; _file = null;   // The next journal or calculation opens a new file.
                }
            }
            if (batch.Count > 0) _stats.Busy((Stopwatch.GetTimestamp() - busy0) * 1000.0 / Stopwatch.Frequency);   // M2: the writer's busy time
        }
    }

    // S0w: a journal revision: into the mirror, then the file (opened for its world)
    static void WriteJournal(AIJournal.Line l, string dir, string world)
    {
        if (_file == null || _fileDir != dir) OpenFile(dir, world);
        _mirror.Apply(l);
        string jl = l.ToJson();
        if (l.Kind == "tile") _stats.TileLines++; else if (l.Kind == "mem") _stats.MemLines++; else _stats.StateLines++;
        long b0 = _w.Bytes;
        WriteLine(jl);
        _stats.JournalBytes += _w.Bytes - b0;
    }

    static void WriteLine(string line)
    {
        long before = _w.Bytes;
        _w.Line(line);   // a new gzip member every MemberEvery lines (AISceneFile)
        _stats.Bytes += _w.Bytes - before;
    }

    static void OpenFile(string dir, string world)
    {
        if (_file != null) CloseFile("world changed");
        Directory.CreateDirectory(dir);
        string name = "scenes-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Build;
        string path = Path.Combine(dir, name + ".jsonl.gz");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, name + "-" + n + ".jsonl.gz");
        _fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        _w = new AISceneFile.Writer(_fs, MemberEvery);
        _file = path; _fileDir = dir;
        _stats.GcStart = GC.GetTotalMemory(false);
        _stats.StartPlay();   // re-check N4: writerBusy and hooks per second over the play's own length, not since the mod loaded
        Log("SCENES: writing " + path);
        // Include defaults and current journal values so each file can be read on its own.
        if (_mirrorWorld != world) { _mirror = new AIJournals { KeepRevs = AIWState.KeepRevs }; _mirrorWorld = world; _calcOrder.Clear(); }
        if (_sdef != null)
        {
            var d = new AIJournal.Line { Kind = "sdef", Rev = 0 };
            d.Changes.AddRange(_sdef);
            WriteLine(d.ToJson());
        }
        if (_mirror.Tiles.Base >= 0)
        {
            var t = new AIJournal.Line { Kind = "tile", Rev = _mirror.Tiles.Rev, Reset = true };
            t.Changes.AddRange(_mirror.Tiles.Entries());
            WriteLine(t.ToJson());
        }
        foreach (var kv in _mirror.Mem)
        {
            if (kv.Value.Base < 0) continue;
            var m = new AIJournal.Line { Kind = "mem", Agent = kv.Key, Rev = kv.Value.Rev, Reset = true };
            m.Changes.AddRange(kv.Value.Entries());
            WriteLine(m.ToJson());
        }
        foreach (var kv in _mirror.State)
        {
            if (kv.Value.Base < 0) continue;
            var m = new AIJournal.Line { Kind = "state", Agent = kv.Key, Rev = kv.Value.Rev, Reset = true };
            m.Changes.AddRange(kv.Value.Entries());
            WriteLine(m.ToJson());
        }
        foreach (var id in _calcOrder) if (_mirror.Calcs.TryGetValue(id, out var rec)) WriteLine(rec.ToJson());   // S6: the recent calculation records
        Retain();
    }

    // S0w: a reference file (scenes/ref/<name>; settings and data table), written once
    static void WriteRef(string name, string text)
    {
        if (_refsWritten.Contains(name)) return;
        string dir = Path.Combine(_root, "scenes", "ref");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        if (!File.Exists(path))
        {
            // S4: written whole or not at all (a temporary file renamed), so a killed game leaves no half file that is never rewritten
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(tmp); else File.Move(tmp, path);
        }
        _refsWritten.Add(name);
    }

    static void CloseFile(string why)
    {
        if (_file == null) return;
        _stats.GcEnd = GC.GetTotalMemory(false);
        string stats = _stats.Line();
        try
        {
            WriteLine(AIScene.EventJson("stats", "", AIScene.F("why", why), AIScene.F("line", stats)));
            _w.Dispose(); _fs.Dispose();
        }
        finally
        {
            _w = null; _fs = null;
            Log(stats + " file=" + Path.GetFileName(_file) + " (" + why + ")");
            _file = null; _fileDir = null;
            _stats = new AISceneStats();
        }
    }

    // keeps scenes/ under the cap: the oldest play files of every world first; never the open file, never scenes/ref/
    static void Retain()
    {
        string scenes = Path.Combine(_root, "scenes");
        if (!Directory.Exists(scenes)) return;
        var files = new List<FileInfo>();
        long total = 0;
        foreach (var d in new DirectoryInfo(scenes).GetDirectories())
        {
            if (string.Equals(d.Name, "ref", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var f in d.GetFiles("*.jsonl.gz")) { files.Add(f); total += f.Length; }
        }
        if (total <= _cap) return;
        files.Sort((a, b) => { int c = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc); return c != 0 ? c : string.CompareOrdinal(a.FullName, b.FullName); });
        int deleted = 0; long freed = 0;
        foreach (var f in files)
        {
            if (total <= _cap) break;
            if (_file != null && string.Equals(f.FullName, Path.GetFullPath(_file), StringComparison.OrdinalIgnoreCase)) continue;
            try { long len = f.Length; f.Delete(); total -= len; freed += len; deleted++; } catch (Exception e) { Log("SCENES: could not delete " + f.Name + ": " + e.Message); }
        }
        if (deleted > 0) Log($"SCENES: cap {_cap >> 20} MB: deleted {deleted} oldest play file(s), {freed >> 10} KB; now {total >> 10} KB");
    }

    // TEST ONLY: this game's Mono number text against AIFmt (AIFmtProbe), once per play, on a worker
    static void StartFmtProbe()
    {
        string dir = Path.Combine(_root, "scenes", "ref");
        string build = Build;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                int n = 0, bad = 0; string first = null;
                var sb = new StringBuilder();
                foreach (float v in AIFmtProbe.Values())
                {
                    string rt = AIFmtProbe.Runtime(v), mine = AIFmtProbe.Mine(v);
                    sb.Append(rt).Append('\n'); n++;
                    if (rt != mine) { bad++; if (first == null) first = "runtime=" + rt + " aifmt=" + mine; }
                }
                string path = Path.Combine(dir, "fmt-game-" + build + ".txt");
                File.WriteAllText(path, sb.ToString());
                Log($"TEST-ONLY FMT-PROBE values={n} mismatches={bad}{(first != null ? " first: " + first : "")} -> {path}");
            }
            catch (Exception e) { Log("TEST-ONLY FMT-PROBE failed: " + e.Message); }
        });
    }
}
