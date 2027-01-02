// AIAgents — several AI characters in one hosted world, one per chatroom member (claude, gpt, gemini, grok).
// Report: work/2026-11/2026-11-04-멤버넷-캐릭터.md (session 코어키퍼-AI-캐릭터).
//
// Each character is a real player of its own: its own thin-client world, PugNetworkInterface on 127.0.0.1:<Port> and
// connection, its own character file (AIPlayers/<world>/<Name>.json) and playerGuid (Hash("AIPlayerSpike:"+world+":"+Name)),
// its own brain/body/memory/vitals/planner state, Decisions calls and goal.
//
// How the per-character state works: the existing classes (AIBrain, AIBody, AIMemory, ...) stay static, but every
// per-character field is a static property that reads and writes AIAgent.Cur's State object (Slots[k]). The mod ticks
// each joined character inside AIAgent.Enter(agent), and chat commands run inside the addressed character's scope. Code
// that runs outside any character (Harmony patches, packet pump) looks the character up and enters it explicitly.
// Outside a scope AIAgent.Cur is Claude (the old single-AI behaviour).
using System;
using Unity.Networking.Transport;

// Slot map: every per-character State has one slot, and the number is the only link, so keep this list complete.
internal static class AISlot
{
    public const int Mod = 0;              // AIPlayerSpikeMod (stage, thin world, network)
    public const int CharacterStore = 1;   // AICharacterStore
    public const int Body = 2;             // AIBody
    public const int Brain = 3;            // AIBrain
    public const int Memory = 4;           // AIMemory
    public const int Drops = 5;            // AIDrops
    public const int Tunnel = 6;           // AITunnel
    public const int Vitals = 7;           // AIVitals
    public const int Planner = 8;          // AIPlanner
    public const int BreakSkill = 9;       // BreakSkill (AIBreakSkills.cs)
    public const int Motion = 10;          // AIMotion
    public const int Teammates = 11;       // AITeammates
    public const int Base = 12;            // AIBase
    public const int Farm = 13;            // AIFarm
    public const int Cook = 14;            // AICook
    public const int Goals = 15;           // AIGoals
    public const int BaseEdge = 16;        // AIEdge (코어-안전지대 단계 2)
    public const int PlaceGoal = 17;       // AIPlaceGoal (제작대-놓기)
    public const int LifeTree = 18;
    public const int Expedition = 19;
    public const int Travel = 20;
    public const int Smelt = 21;           // AISmelt (자동 가공)
    public const int Grave = 22;           // AIGrave (실기 D9: opening the own grave)
    public const int Detonate = 23;        // AIDetonate (폭발 벽 터뜨리기 1차, 2026-11-12)
    public const int HomePath = 24;        // AIHomePath (모드성능 S3: the home distance map)
    public const int BodyPlans = 25;       // AIBodyPlans (모드성능 S5: the body's route searches on the path worker)
    public const int BaseInside = 26;      // AIBaseInside (기지안-판정-기지범위: the last retreat point)
    public const int BossHunt = 27;        // AIBossHunt (boss hunting goal state)
    public const int FarExplore = 28;      // AIFarExplore (walking to a far edge of the seen map)
    public const int BossTactic = 29;      // AIBossTacticClient (boss combat boundary/stall arbiter)
    public const int MoveTactic = 30;      // AIMoveTacticClient (movement boundary/stall arbiter)
    public const int PrecisionTactic = 31;
    public const int Boat = 32;
    public const int Count = 33;
}

public sealed class AIAgent
{
    public readonly int Index;
    public readonly string Id;            // chatroom member id: claude | gpt | gemini | grok
    public readonly string Name;          // in-game name (also the character file name and playerGuid seed)
    public readonly string CharacterGuid; // CharacterData.characterGuid of a newly created character
    public readonly ushort Port;          // thin-client interface endpoint 127.0.0.1:Port
    public readonly NetworkEndpoint Endpoint;
    // Per-character State objects, one slot per owning class (the slot map is AISlot above; each StateOf reads its slot
    // through Get<State>(AISlot.X)).
    //   Not in a slot: AIExperience (Dictionary<AIAgent, State>), AIKnowledge (Dictionary<member id, State>).
    internal readonly object[] Slots = new object[AISlot.Count];
    // The slot's State, created on first use.
    internal T Get<T>(int slot) where T : class, new() => (T)(Slots[slot] ?? (Slots[slot] = new T()));
    // 팀 문 지나기 (2026-11-15): another member's slot read without making it (null: that member has none yet)
    internal T Peek<T>(int slot) where T : class => Slots[slot] as T;

    // per-character cost of the mod's own work (brain + body tick + input), measured in AIPlayerSpikeMod
    public double TickMsSum, TickMsMax; public long TickN;

    // TEST ONLY (치트명령-이식, AITestControl): /ai hold freezes this character's calls and automatic actions; /ai tp keeps
    // its decisions waiting until the teleport has arrived. On the member, not in a slot State, so a rejoin in the same
    // game session keeps it; a game restart clears it.
    public bool Hold;
    internal bool TpPending; internal int TpX, TpZ; internal float TpSince;
    // TEST ONLY (치트모드-전투보완 1, AITestControl): /ai nodeath (CheatDeath given again every second) and /ai invincible
    // (PlayerInvincibilityCD kept true). Off when testcmds.on is gone or the world is left.
    internal bool NoDeath, Invincible; internal float NoDeathAt = -10f;
    // TEST ONLY (치트모드-전투보완 6): the tile the last test teleport (tp, arena go, arena return) aimed at, for the
    // command script's "wait tp <member>".
    internal bool TestTpSet; internal int TestTpX, TestTpZ;
    // TEST ONLY (치트모드-전투보완 2, AITestControl): /ai arena return — after a down the bag (slots 10..) is put back, the
    // own grave removed and the character teleported back to the arena spot.
    internal bool ArenaReturn, RetHpDown, RetDown, RetPending;
    internal float RetSince, RetTryAt, RetDownX, RetDownZ; internal int RetAsks;
    internal ContainedObjectsBuffer[] RetBag;   // slots ReturnBagFrom.. of the main inventory at the last frame alive
    // 검수 반영 G1: the member's own graves seen while alive (entity index and version; null = not read yet), read every
    // 0.5 s — a grave not in it at the stand-up is the grave of that down, the others are left.
    internal System.Collections.Generic.HashSet<long> RetGraves; internal float RetGravesAt = -10f;
    internal System.Collections.Generic.HashSet<long> RetEarlier;   // 재검수 R3: the own graves from before the last down (AITestControl.EarlierGrave)
    // TEST ONLY (치트모드-전투보완, 2026-11-10): the slots /ai fill filled (slot, ObjectID, amount put in) for /ai fill clear.
    internal readonly System.Collections.Generic.List<(int slot, int item, int amount)> TestFill = new System.Collections.Generic.List<(int slot, int item, int amount)>();

    private AIAgent(int index, string id, string name, string guid, ushort port)
    {
        Index = index; Id = id; Name = name; CharacterGuid = guid; Port = port;
        Endpoint = NetworkEndpoint.LoopbackIpv4.WithPort(port);
    }

    // Member table (same ids as the chatroom, lib/members.mjs). Claude keeps its old guid, name and port 7778.
    public static readonly AIAgent[] All =
    {
        new AIAgent(0, "claude", "Claude", "c1a0de0000000000000000000000a001", 7778),
        new AIAgent(1, "gpt", "ChatGPT", "c1a0de0000000000000000000000a002", 7779),
        new AIAgent(2, "gemini", "Gemini", "c1a0de0000000000000000000000a003", 7780),
        new AIAgent(3, "grok", "Grok", "c1a0de0000000000000000000000a004", 7781),
    };

    static AIAgent()
    {
        AIBoat.Bind();
        AITeammates.AiMemberLookup = token =>
        {
            var a = Find(token);
            if (a == null) return (false, false, Unity.Entities.Entity.Null, "");
            bool joined = AIPlayerSpikeMod.IsJoined(a);
            return (true, joined, joined ? AIPlayerSpikeMod.ServerPlayerOf(a) : Unity.Entities.Entity.Null, a.Name);
        };
    }

    private static AIAgent _cur;
    public static AIAgent Cur => _cur ?? Outside();
    public static AIAgent InScope => _cur;   // null outside a character scope

    // TEST ONLY (refactor S7, behind AIPlayers/testcmds.on): count Cur reads outside a character scope (they fall back to
    // Claude) to list where they come from. One count line per 60 s window, written at the first such read after the window;
    // a stack only for the first 3 reads of a window (reading a stack is costly, review R11). Off: only the flag check.
    private static AIAgent Outside()
    {
        if (AITestSwitches.Test) NoteOutside();
        return All[0];
    }
    private const int OutsideWindowMs = 60000;
    private static int _outsideN, _outsideStart;
    private static bool _outsideStarted, _outsideBusy;
    private static void NoteOutside()
    {
        if (_outsideBusy) return;
        _outsideBusy = true;
        try
        {
            int now = Environment.TickCount;
            if (!_outsideStarted) { _outsideStarted = true; _outsideStart = now; }
            else if (now - _outsideStart >= OutsideWindowMs)
            {
                AIPlayerSpikeMod.Log($"TEST-ONLY Cur outside scope: {_outsideN} reads in {(now - _outsideStart) / 1000}s");
                _outsideN = 0; _outsideStart = now;
            }
            _outsideN++;
            if (_outsideN <= 3)
            {
                var st = new System.Diagnostics.StackTrace(2, false);
                var frames = new System.Collections.Generic.List<string>();
                for (int i = 0; i < st.FrameCount && frames.Count < 8; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    if (m != null) frames.Add((m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name);
                }
                AIPlayerSpikeMod.Log($"TEST-ONLY Cur outside scope #{_outsideN}: {string.Join(" < ", frames)}");
            }
        }
        catch { }
        finally { _outsideBusy = false; }
    }

    public struct Scope : IDisposable
    {
        internal AIAgent prev;
        public void Dispose() { _cur = prev; }
    }

    public static Scope Enter(AIAgent a)
    {
        var s = new Scope { prev = _cur };
        _cur = a;
        return s;
    }

    // A chat token naming a member: id, in-game name, CLI name or Korean name. null if none.
    public static AIAgent Find(string token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        string t = token.Trim().ToLowerInvariant();
        foreach (var a in All) if (t == a.Id || t == a.Name.ToLowerInvariant()) return a;
        switch (t)
        {
            case "클로드": return All[0];
            case "codex": case "openai": case "gpt5": case "지피티": case "챗지피티": return All[1];
            case "agy": case "제미나이": case "제미니": return All[2];
            case "그록": return All[3];
        }
        return null;
    }

    public static AIAgent ById(string id)
    {
        foreach (var a in All) if (a.Id == id) return a;
        return null;
    }

    public override string ToString() => Name;
}

// Performance of several AI characters (test aid, always on, one log line per 30 s while hosted): host frame time
// (Time.unscaledDeltaTime: the whole process, server and every thin client included), server ticks per second
// (NetworkTime.ServerTick progress in the server world), and each joined character's mod work per frame (brain + body +
// input, AIPlayerSpikeMod.Update).
public static class AIPerf
{
    private const float Window = 30f;
    private static readonly System.Collections.Generic.List<float> _dt = new System.Collections.Generic.List<float>(4096);
    private static float _start = -1f;
    private static uint _tick0;
    private static bool _tickOk;
    public static string Last = "";
    // every frame of the last few minutes (time, ms): hitches during one fight (COMBAT end line)
    private static readonly System.Collections.Generic.List<(float t, float ms)> _ring = new System.Collections.Generic.List<(float, float)>(30000);
    public static string HitchNote(float t0, float t1)
    {
        int n = 0, h25 = 0, h33 = 0, h50 = 0; float worst = 0f; double sum = 0;
        foreach (var f in _ring)
        {
            if (f.t < t0 || f.t > t1) continue;
            n++; sum += f.ms; if (f.ms > worst) worst = f.ms;
            if (f.ms > 25f) h25++; if (f.ms > 33.4f) h33++; if (f.ms > 50f) h50++;
        }
        float secs = UnityEngine.Mathf.Max(t1 - t0, 0.001f);
        return $"frames {n} ({n / secs:F0} fps, avg {(n > 0 ? sum / n : 0):F1}ms), hitches >25ms {h25} ({h25 / secs:F2}/s) >33ms {h33} >50ms {h50}, worst {worst:F0}ms";
    }

    public static void Frame(Unity.Entities.World server)
    {
        float now = UnityEngine.Time.realtimeSinceStartup;
        float dtMs = UnityEngine.Time.unscaledDeltaTime * 1000f;
        _ring.Add((now, dtMs)); if (_ring.Count > 30000) _ring.RemoveRange(0, 10000);
        // 모드성능 S0: the frame period (the preparation budget follows it from S1) and the BUDGET window's frame
        AIFrameProf.Period.Add(dtMs);
        double periodMs = AIFrameProf.Period.MedianMs;
        AIFrameProf.Budget.EndFrame(dtMs, periodMs, AIBrain.PreparationBudgetMs, AIPrepBudget.Path(periodMs));
        if (AIFrameProf.ScopeHeapCheck == null)
            AIFrameProf.ScopeHeapCheck = () =>
            {
                string dir = UnityEngine.Application.persistentDataPath;
                return !string.IsNullOrEmpty(dir) && System.IO.File.Exists(System.IO.Path.Combine(dir, "AIPlayers", "alloc-scope-heap.on"));
            };
        // 3-지연.md: a long previous frame is said with the mod work that ran in it (AIFrameProf)
        string hitch = AIFrameProf.FrameEnd(now, dtMs);
        if (hitch != null) using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(hitch);
        string hitchPf = AIFrameProf.TakeHitchFaults();   // 재검수 R-M1: a HITCH frame's covering proc hard fault window, once its sample is there (null: one compare)
        if (hitchPf != null) using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(hitchPf);
        if (_start < 0f) { Begin(server, now); return; }
        _dt.Add(dtMs);
        if (now - _start < Window) return;
        float secs = now - _start;
        var l = new System.Collections.Generic.List<float>(_dt); l.Sort();
        float P(float q) => l.Count == 0 ? 0f : l[UnityEngine.Mathf.Clamp(UnityEngine.Mathf.CeilToInt(q * l.Count) - 1, 0, l.Count - 1)];
        double sum = 0; foreach (var x in l) sum += x;
        uint t1 = ServerTick(server, out bool ok1);
        string tps = _tickOk && ok1 ? $"{(t1 - _tick0) / secs:F1}" : "?";
        var parts = new System.Collections.Generic.List<string>();
        int joined = 0;
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) { a.TickMsSum = 0; a.TickN = 0; a.TickMsMax = 0; continue; }
            joined++;
            parts.Add($"{a.Name} {(a.TickN > 0 ? a.TickMsSum / a.TickN : 0):F2}ms avg/{a.TickMsMax:F1}ms max");
            a.TickMsSum = 0; a.TickN = 0; a.TickMsMax = 0;
        }
        Last = $"PERF {secs:F0}s: AIs in world {joined}; frames {l.Count} ({l.Count / secs:F1} fps); frame ms avg {(l.Count > 0 ? sum / l.Count : 0):F2} p50 {P(0.5f):F2} p95 {P(0.95f):F2} p99 {P(0.99f):F2} max {P(1f):F1}; server ticks/s {tps}; {MemNote()}; mod per AI [{string.Join(", ", parts)}]; {AIFrameProf.WindowNote()}";
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(Last);
        // 모드성능 S0: the frame budget window (its own line: the PERF line's end is read as the watch list) and the sync searches
        try
        {
            using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(AIFrameProf.Budget.LineAndReset(secs) + AIFrameProf.Budget.PacingTailAndReset() + AIFrameProf.Steps.TailAndReset());   // 모드성능2 R0: + the frame pacing, + the step size bands (P7)
            // 모드성능2 R0 G0: the window's collections and allocation, and the sections' ms and bytes (the mod's Σ by section)
            using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(AIFrameProf.GcLineAndReset(secs));
            string alloc = AIFrameProf.AllocLine(secs);
            if (alloc != null) using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(alloc);
            using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(AIFrameProf.SectionsLineAndReset(secs));
            string sync = AIFrameProf.PlanSyncLineAndReset(secs);
            if (sync != null) using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(sync);
            // 모드성능 S3: the path worker's lanes and the home maps' asks (every window: the asks are counted with no work too)
            using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(AIPathWorker.Window.LineAndReset(secs, AIHomePath.TailAndReset() + " | " + AIBodyPlans.TailAndReset()));
        }
        catch (System.Exception e) { AIPlayerSpikeMod.LogError("perf: budget line failed", e); }
        // 기록쓰기분리 (answer-stall.md 7): the record writer's window — a stall that moved off the main thread shows here
        try { using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"EXPWRITER {secs:F0}s: {AIRecords.WindowLine()}"); } catch (System.Exception e) { AIPlayerSpikeMod.LogError("records: window line failed", e); }
        // logbg (log-stall.md 7.2-3): the log writer thread's window — a C: stall that moved off the main thread shows here
        // as "longest" / "slow", and the switch poll thread's longest round
        try { using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"LOGQ {secs:F0}s: {AIPlayerSpikeMod.LogQ.WindowLine()}; switch poll {AIFileFlags.Watch.Count} files, longest round {AIFileFlags.Watch.TakeMaxRoundMs():F1} ms"); } catch (System.Exception e) { AIPlayerSpikeMod.LogError("log queue: window line failed", e); }
        Begin(server, now);
    }

    // 기록쓰기분리 구현 3 (report-stall.md 권고 3): "mono heap 412 MB, used 300 MB, working set 3120 MB" on the PERF line (between
    // "server ticks/s" and "mod per AI": frame-hitch/hitch.mjs reads past it); a part that cannot be read is "?"
    private static string MemNote()
    {
        string heap = "?", used = "?", ws = "?";
        try { heap = (UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() >> 20).ToString(); } catch { }
        try { used = (System.GC.GetTotalMemory(false) >> 20).ToString(); } catch { }
        try { if (AISysProbe.Memory(out _, out long w)) ws = (w >> 20).ToString(); } catch { }
        return $"mono heap {heap} MB, used {used} MB, working set {ws} MB";
    }

    // 모드성능2 R0 G0 (design-2.md 3-②): once — the game's GC settings, the section allocation counter AIFrameProf picked, and
    // Unity's frame allocation recorder ("GC Allocated In Frame", a release-player counter) when it can be read: the GCSTAT
    // lines' allocation then comes from it (every managed allocation of the frame), else from AIFrameProf's counter
    private struct HitchRec
    {
        public string Tag;
        public Unity.Profiling.ProfilerRecorder Rec;
        public bool Valid;
        public bool IsNs;
        public bool IsBytes;
    }
    private static bool _gcSaid;
    private static Unity.Profiling.ProfilerRecorder _frameAlloc;
    private static HitchRec[] _hitchRecs;

    private static HitchRec TryStartRec(string tag, Unity.Profiling.ProfilerCategory cat, string name)
    {
        try
        {
            var r = Unity.Profiling.ProfilerRecorder.StartNew(cat, name, 1, Unity.Profiling.ProfilerRecorderOptions.Default);
            if (r.Valid)
                return new HitchRec
                {
                    Tag = tag, Rec = r, Valid = true,
                    IsNs = r.UnitType == Unity.Profiling.ProfilerMarkerDataUnit.TimeNanoseconds,
                    IsBytes = r.UnitType == Unity.Profiling.ProfilerMarkerDataUnit.Bytes
                };
            r.Dispose();
        }
        catch (System.Exception) { }
        return new HitchRec { Tag = tag };
    }

    private static void AppendHitchPair(System.Text.StringBuilder sb, long cur, long prev, bool isBytes)
    {
        double scale = isBytes ? 1048576.0 : 1000000.0;
        sb.Append((cur / scale).ToString("F1", System.Globalization.CultureInfo.InvariantCulture))
          .Append('/')
          .Append((prev / scale).ToString("F1", System.Globalization.CultureInfo.InvariantCulture))
          .Append(isBytes ? "MB" : "ms");
    }

    private static string FormatHitchRecorders()
    {
        var recs = _hitchRecs;
        if (recs == null) return "";
        var sb = new System.Text.StringBuilder(192).Append("; rec");
        for (int i = 0; i < recs.Length; i++)
        {
            if (!recs[i].Valid) continue;
            long cur = recs[i].Rec.CurrentValue;
            long prev = recs[i].Rec.LastValue;
            sb.Append(' ').Append(recs[i].Tag).Append('=');
            if (recs[i].IsNs || recs[i].IsBytes) AppendHitchPair(sb, cur, prev, recs[i].IsBytes);
            else
            {
                sb.Append(cur.ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append('/')
                  .Append(prev.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        if (_frameAlloc.Valid)
        {
            sb.Append(" gcAlloc=");
            AppendHitchPair(sb, _frameAlloc.CurrentValue, _frameAlloc.LastValue, isBytes: true);
        }
        return sb.ToString();
    }

    public static void Shutdown()
    {
        AIFrameProf.HitchRecorders = null;
        AIFrameProf.FrameAlloc = null;
        AIFrameProf.FrameAllocSource = null;
        try { if (_frameAlloc.Valid) _frameAlloc.Dispose(); } catch (System.Exception) { }
        _frameAlloc = default;
        var recs = _hitchRecs;
        _hitchRecs = null;
        if (recs != null)
        {
            for (int i = 0; i < recs.Length; i++)
            {
                if (!recs[i].Valid) continue;
                try { recs[i].Rec.Dispose(); } catch (System.Exception) { }
            }
        }
        _gcSaid = false;
        _start = -1f;
        _dt.Clear();
    }

    private static void GcStart()
    {
        if (_gcSaid) return;
        _gcSaid = true;
        string inc = "?", slice = "?", rec = "none";
        try { inc = UnityEngine.Scripting.GarbageCollector.isIncremental ? "1" : "0"; slice = UnityEngine.Scripting.GarbageCollector.incrementalTimeSliceNanoseconds.ToString(); } catch (System.Exception) { }
        try
        {
            _frameAlloc = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Memory, "GC Allocated In Frame");
            if (_frameAlloc.Valid) { AIFrameProf.FrameAlloc = () => _frameAlloc.LastValue; AIFrameProf.FrameAllocSource = "recorder"; rec = "recorder"; }
        }
        catch (System.Exception e) { rec = "none (" + e.GetType().Name + ")"; }
        _hitchRecs = new[]
        {
            TryStartRec("gc", Unity.Profiling.ProfilerCategory.Memory, "GC.Collect"),
            TryStartRec("gcinc", Unity.Profiling.ProfilerCategory.Memory, "GC.MarkIncremental"),
            TryStartRec("gcUsed", Unity.Profiling.ProfilerCategory.Memory, "GC Used Memory"),
            TryStartRec("gcRes", Unity.Profiling.ProfilerCategory.Memory, "GC Reserved Memory"),
            TryStartRec("job", Unity.Profiling.ProfilerCategory.Internal, "WaitForJobGroupID"),
            TryStartRec("sem", Unity.Profiling.ProfilerCategory.Internal, "Semaphore.WaitForSignal"),
            TryStartRec("gfx", Unity.Profiling.ProfilerCategory.Render, "Gfx.WaitForPresentOnGfxThread"),
        };
        var recDesc = new System.Collections.Generic.List<string>(_hitchRecs.Length);
        for (int i = 0; i < _hitchRecs.Length; i++)
        {
            if (!_hitchRecs[i].Valid) continue;
            string unit = _hitchRecs[i].IsNs ? "ns" : _hitchRecs[i].Rec.UnitType.ToString().ToLowerInvariant();
            recDesc.Add(_hitchRecs[i].Tag + "(" + unit + ")");
        }
        if (recDesc.Count > 0 || _frameAlloc.Valid) AIFrameProf.HitchRecorders = FormatHitchRecorders;
        string recSummary = recDesc.Count > 0 ? string.Join(",", recDesc) : "none";
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"GCSTAT start: incremental={inc} sliceNs={slice} {AIFrameProf.AllocNote} frameAlloc={rec} rec={recSummary} {MemNote()}");
    }

    private static void Begin(Unity.Entities.World server, float now)
    {
        GcStart();
        _start = now; _dt.Clear();
        _tick0 = ServerTick(server, out _tickOk);
    }

    private static uint ServerTick(Unity.Entities.World server, out bool ok)
    {
        ok = false;
        try
        {
            using (var q = server.EntityManager.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
            {
                if (q.CalculateEntityCount() != 1) return 0;
                var nt = q.GetSingleton<Unity.NetCode.NetworkTime>();
                if (!nt.ServerTick.IsValid) return 0;
                ok = true;
                return nt.ServerTick.TickIndexForValidTick;
            }
        }
        catch { return 0; }
    }
}

// Other players on this character's own screen (the host and the other AI characters), as a human player sees them
// (work/2026-11/2026-11-04-전투안정-동료인식.md §2): the name tag, where they are, their health bar, whether they walk
// or swing (visible animation), and an enemy right next to them. Only what is inside this character's human-sized view
// (AIVision); nothing is shared between characters (no memory, no goals, no messages).
public class SeenPlayer
{
    public Unity.Entities.Entity entity;
    public string name;
    public bool isAi;            // another AI character (one of AIAgent.All)
    public Unity.Mathematics.float3 pos;
    public float dist;
    public Compass heading;      // the side it is on from this character
    public string dir => CompassWords.Word(heading);
    public int health, maxHealth;
    public MateDoing seenDoing;  // observable: walking (direction) / swinging / standing / down (null: not read)
    public string doing => seenDoing == null ? "" : seenDoing.Text;
    public string role => isAi ? "AI 동료" : "호스트";
}

public static class AITeammates
{
    private sealed class State
    {
        public readonly System.Collections.Generic.Dictionary<Unity.Entities.Entity, (Unity.Mathematics.float3 pos, float t)> last = new System.Collections.Generic.Dictionary<Unity.Entities.Entity, (Unity.Mathematics.float3, float)>();
        public System.Collections.Generic.List<SeenPlayer> seen = new System.Collections.Generic.List<SeenPlayer>();
        public float at = -1f;
        // N2: where this AI last saw the host (a human player) on its screen, for when the game value cannot be read
        public Unity.Entities.Entity hostSeen = Unity.Entities.Entity.Null; public Unity.Mathematics.float3 hostSeenPos; public float hostSeenAt = -1f; public string hostSeenName = "";
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Teammates);
    private static State S => StateOf(AIAgent.Cur);

    private static string NameOf(Unity.Entities.EntityManager em, Unity.Entities.Entity e)
    {
        string name = "";
        try { if (em.HasComponent<PlayerCustomizationCD>(e)) name = em.GetComponentData<PlayerCustomizationCD>(e).customization.name.ToString(); } catch { }
        if (string.IsNullOrEmpty(name)) try { name = em.GetComponentData<PlayerGhost>(e).onlineName.ToString(); } catch { }
        return string.IsNullOrEmpty(name) ? "이름 모름" : name;
    }
    // unusedfix-8 결함 A (AIInventory.GiveSpot.cs): a player entity's name as the game shows it (the give's near player, the one who took a put-down item)
    internal static string PlayerName(Unity.Entities.EntityManager em, Unity.Entities.Entity e) => NameOf(em, e);

    // N2 (재실기 2026-11-09): the host (the human player, not this AI nor another AI character) wherever it is — its position
    // as the game holds it (live = true), the value the mod can read although it is off this AI's screen; when no host
    // entity can be read, the last position this AI saw it at (live = false, seenAt = when). False when neither exists.
    public static bool Host(Unity.Entities.World server, Unity.Entities.Entity player, out Unity.Entities.Entity host, out Unity.Mathematics.float3 pos, out string name, out bool live, out float seenAt)
    {
        var s = S; var em = server.EntityManager;
        host = Unity.Entities.Entity.Null; pos = default; name = ""; live = false; seenAt = -1f;
        // S5 (독립 검수 2026-11-09): a follow goal names no person; with several human players the one this AI saw last (the
        // one it was following on screen) is the host while it is still in the game, never whichever the query lists first
        if (s.hostSeenAt >= 0f && s.hostSeen != player && em.Exists(s.hostSeen) && em.HasComponent<PlayerGhost>(s.hostSeen) && em.HasComponent<Unity.Transforms.LocalTransform>(s.hostSeen))
        { host = s.hostSeen; pos = em.GetComponentData<Unity.Transforms.LocalTransform>(host).Position; name = NameOf(em, host); live = true; seenAt = UnityEngine.Time.realtimeSinceStartup; return true; }
        using (var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<PlayerGhost>(), Unity.Entities.ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player || AIPlayerSpikeMod.IsAiPlayer(e)) continue;
                host = e; pos = em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position; name = NameOf(em, e); live = true; seenAt = UnityEngine.Time.realtimeSinceStartup;
                return true;
            }
        if (s.hostSeenAt < 0f) return false;
        host = s.hostSeen; pos = s.hostSeenPos; name = s.hostSeenName; seenAt = s.hostSeenAt;
        return true;
    }

    // Adapter wired by AIAgent's static constructor for AI member alias and online entity lookup,
    // keeping AITeammates decoupled from AIAgent.Find / AIPlayerSpikeMod.IsJoined / ServerPlayerOf for SrcCut.
    internal static Func<string, (bool matched, bool joined, Unity.Entities.Entity entity, string name)> AiMemberLookup;

    private static readonly global::HostStillTracker _hostStill = new global::HostStillTracker();

    public static float HostStillSince => _hostStill.StillSince;
    public static float HostStillSeconds(float now) => _hostStill.StillSeconds(now);
    public static int HostStillReportSeconds(float now) => _hostStill.ReportStillSeconds(now);
    public static void NoteHostActivity(float now) => _hostStill.Reset(now);
    public static void ResetHostStill() => _hostStill.Clear();

    // Resolves a single canonical human host entity for _hostStill so other human players never overwrite its anchor.
    private static bool TryCanonicalHost(Unity.Entities.World server, Unity.Entities.Entity excludePlayer, out Unity.Entities.Entity host, out Unity.Mathematics.float3 pos)
    {
        host = Unity.Entities.Entity.Null;
        pos = default;
        if (server == null) return false;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<PlayerGhost>(), Unity.Entities.ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
        {
            bool foundFallback = false;
            Unity.Entities.Entity fallbackEntity = Unity.Entities.Entity.Null;
            Unity.Mathematics.float3 fallbackPos = default;
            foreach (var e in ents)
            {
                if (e == excludePlayer || AIPlayerSpikeMod.IsAiPlayer(e)) continue;
                if (_hostStill.HasSample && e.Index == _hostStill.HostKey)
                {
                    host = e;
                    pos = em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position;
                    return true;
                }
                if (!foundFallback)
                {
                    foundFallback = true;
                    fallbackEntity = e;
                    fallbackPos = em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position;
                }
            }
            if (foundFallback)
            {
                host = fallbackEntity;
                pos = fallbackPos;
                return true;
            }
        }
        return false;
    }

    private static void SampleCanonicalHostStill(Unity.Entities.World server, Unity.Entities.Entity host, Unity.Mathematics.float3 pos, float now)
    {
        bool swing = false;
        try { swing = AIMotion.Swing(server, host, out _, out _, out _); } catch { }
        _hostStill.Sample(host.Index, pos.x, pos.z, now);
        if (swing) _hostStill.Reset(now);
    }

    public static void SampleHostStill(Unity.Entities.World server, Unity.Entities.Entity host, Unity.Mathematics.float3 pos, float now)
    {
        if (server == null || host == Unity.Entities.Entity.Null) return;
        if (!TryCanonicalHost(server, Unity.Entities.Entity.Null, out var canonical, out _) || host != canonical) return;
        SampleCanonicalHostStill(server, canonical, pos, now);
    }

    public static void SampleWorldHost(Unity.Entities.World server, Unity.Entities.Entity player, float now)
    {
        if (server == null || player == Unity.Entities.Entity.Null || !_hostStill.SampleDue(now)) return;
        if (TryCanonicalHost(server, player, out var he, out var hp) && he != Unity.Entities.Entity.Null)
            SampleCanonicalHostStill(server, he, hp, now);
    }

    public static bool IsHostToken(string where)
    {
        if (string.IsNullOrEmpty(where)) return true;
        string w = where.Trim();
        return w.Length == 0 || string.Equals(w, "host", StringComparison.OrdinalIgnoreCase) || w == "호스트";
    }

    public static bool IsTargetAlive(Unity.Entities.World server, Unity.Entities.Entity target)
    {
        if (server == null || target == Unity.Entities.Entity.Null) return true;
        var em = server.EntityManager;
        if (!em.Exists(target) || !em.HasComponent<HealthCD>(target)) return true;
        var h = em.GetComponentData<HealthCD>(target);
        return !(h.maxHealth > 0 && h.health <= 0);
    }

    // Collects all other players (host and AI teammates, excluding self) with position and alive status.
    public static void CollectOtherPlayers(Unity.Entities.World server, Unity.Entities.Entity self, System.Collections.Generic.List<(int key, Unity.Mathematics.float3 pos, bool alive)> outList)
    {
        if (outList == null) return;
        outList.Clear();
        if (server == null) return;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<PlayerGhost>(), Unity.Entities.ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == self) continue;
                if (AIPlayerSpikeMod.IsAiPlayer(e) && !AIPlayerSpikeMod.IsKnownAiPlayer(e)) continue;
                var pos = em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position;
                bool alive = IsTargetAlive(server, e);
                outList.Add((e.Index, pos, alive));
            }
        }
    }

    public static bool IsSelf(Unity.Entities.Entity player, string where)
    {
        if (player == Unity.Entities.Entity.Null || IsHostToken(where)) return false;
        var lookup = AiMemberLookup;
        if (lookup == null) return false;
        var m = lookup(where.Trim());
        return m.matched && m.joined && m.entity == player;
    }

    public static bool MatchesSeenPlayer(string where, SeenPlayer p)
    {
        if (p == null) return false;
        if (IsHostToken(where)) return !p.isAi;
        string w = where.Trim();
        var lookup = AiMemberLookup;
        if (lookup != null)
        {
            var m = lookup(w);
            if (m.matched)
                return m.joined && m.entity != Unity.Entities.Entity.Null
                    ? p.entity == m.entity
                    : (p.isAi && string.Equals(p.name ?? "", m.name ?? "", StringComparison.OrdinalIgnoreCase));
        }
        return string.Equals(p.name ?? "", w, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeTargetWhere(string where)
    {
        if (IsHostToken(where)) return "";
        string w = where.Trim();
        var lookup = AiMemberLookup;
        if (lookup != null)
        {
            var m = lookup(w);
            if (m.matched && !string.IsNullOrEmpty(m.name)) return m.name;
        }
        return w;
    }

    public static string FollowTargetName(Unity.Entities.World server, Unity.Entities.Entity player, string where, string fallbackHostName)
    {
        if (IsHostToken(where)) return fallbackHostName ?? "";
        string w = where.Trim();
        var lookup = AiMemberLookup;
        if (lookup != null)
        {
            var m = lookup(w);
            if (m.matched && !string.IsNullOrEmpty(m.name)) return m.name;
        }
        if (server != null && player != Unity.Entities.Entity.Null
            && Target(server, player, w, out _, out _, out string name, out _, out _, out _)
            && !string.IsNullOrEmpty(name))
            return name;
        return w;
    }

    // Resolves a follow or give target: human host when where is empty/"host"/"호스트", else AI member alias or player name.
    public static bool Target(
        Unity.Entities.World server,
        Unity.Entities.Entity player,
        string where,
        out Unity.Entities.Entity target,
        out Unity.Mathematics.float3 pos,
        out string name,
        out bool isAi,
        out bool live,
        out float seenAt)
    {
        target = Unity.Entities.Entity.Null;
        pos = default;
        name = "";
        isAi = false;
        live = false;
        seenAt = -1f;
        if (server == null) return false;
        if (IsHostToken(where))
        {
            isAi = false;
            return Host(server, player, out target, out pos, out name, out live, out seenAt);
        }
        string w = where.Trim();
        var em = server.EntityManager;
        float now = UnityEngine.Time.realtimeSinceStartup;
        var lookup = AiMemberLookup;
        if (lookup != null)
        {
            var m = lookup(w);
            if (m.matched)
            {
                if (!m.joined || m.entity == Unity.Entities.Entity.Null || m.entity == player) return false;
                if (em.Exists(m.entity) && em.HasComponent<Unity.Transforms.LocalTransform>(m.entity))
                {
                    target = m.entity;
                    pos = em.GetComponentData<Unity.Transforms.LocalTransform>(m.entity).Position;
                    string n = NameOf(em, m.entity);
                    name = n == "이름 모름" && !string.IsNullOrEmpty(m.name) ? m.name : n;
                    isAi = true;
                    live = true;
                    seenAt = now;
                    return true;
                }
                if (S.last.TryGetValue(m.entity, out var lastSeen))
                {
                    target = m.entity;
                    pos = lastSeen.pos;
                    name = m.name ?? w;
                    isAi = true;
                    live = false;
                    seenAt = lastSeen.t;
                    return true;
                }
                return false;
            }
        }
        foreach (var (e, p) in OtherPlayers(server, player))
        {
            string en = NameOf(em, e);
            if (!string.Equals(en, w, StringComparison.OrdinalIgnoreCase)) continue;
            target = e;
            pos = p;
            name = en;
            isAi = AIPlayerSpikeMod.IsKnownAiPlayer(e);
            live = true;
            seenAt = now;
            return true;
        }
        var s = S;
        if (s.hostSeenAt >= 0f && !string.IsNullOrEmpty(s.hostSeenName)
            && string.Equals(s.hostSeenName, w, StringComparison.OrdinalIgnoreCase))
        {
            target = s.hostSeen;
            pos = s.hostSeenPos;
            name = s.hostSeenName;
            isAi = false;
            live = false;
            seenAt = s.hostSeenAt;
            return true;
        }
        return false;
    }

    // The last list made for this character (Visible), for notes made later in the same decision.
    public static System.Collections.Generic.List<SeenPlayer> Last => S.seen;

    // ECS order matters when several hosts share the screen. Looking them up does not create member state.
    private static System.Collections.Generic.IEnumerable<(Unity.Entities.Entity entity, Unity.Mathematics.float3 pos)>
        OtherPlayers(Unity.Entities.World server, Unity.Entities.Entity player)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<PlayerGhost>(), Unity.Entities.ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player) continue;
                yield return (e, em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
            }
        }
    }

    private static SeenPlayer PlayerAt(Unity.Entities.EntityManager em, Unity.Entities.Entity entity, Unity.Mathematics.float3 pos,
        Unity.Mathematics.float3 me, bool isAi) => new SeenPlayer
        {
            entity = entity, pos = pos, dist = Unity.Mathematics.math.distance(pos.xz, me.xz), isAi = isAi, name = NameOf(em, entity)
        };

    private static void ReadDetails(Unity.Entities.EntityManager em, SeenPlayer sp, Unity.Mathematics.float3 me)
    {
        var v = sp.pos.xz - me.xz;
        sp.heading = CompassWords.Of(v.x, v.y);
        if (em.HasComponent<HealthCD>(sp.entity))
        {
            var health = em.GetComponentData<HealthCD>(sp.entity);
            sp.health = health.health;
            sp.maxHealth = health.maxHealth;
        }
    }

    // SQLite B will use this query for AIMemFeed.NearbyNow when recording goal-end evidence. It must leave observation state untouched.
    public static System.Collections.Generic.List<string> NearbyNames(Unity.Entities.World server, Unity.Entities.Entity player, float maxDist) => NearbyNames(server, player, maxDist, out _);

    // onScreen: everyone on this character's screen in the same look, however far, those who are down too
    internal static System.Collections.Generic.List<string> NearbyNames(Unity.Entities.World server, Unity.Entities.Entity player, float maxDist, out System.Collections.Generic.List<string> onScreen)
    {
        var names = new System.Collections.Generic.List<string>();
        onScreen = new System.Collections.Generic.List<string>();
        var em = server.EntityManager;
        if (!em.Exists(player)) return names;
        var me = em.GetComponentData<Unity.Transforms.LocalTransform>(player).Position;
        var seen = new System.Collections.Generic.List<SeenPlayer>();
        var half = AIVision.PeekHalfExtents();
        foreach (var (e, p) in OtherPlayers(server, player))
        {
            if (!AIVision.CanSee(me, p.xz, half)) continue;
            var sp = PlayerAt(em, e, p, me, AIPlayerSpikeMod.IsKnownAiPlayer(e));
            ReadDetails(em, sp, me);
            seen.Add(sp);
        }
        seen.Sort((a, b) => a.dist.CompareTo(b.dist));
        foreach (var sp in seen)
        {
            string name = sp.name + (sp.isAi ? "(AI)" : "(호스트)");
            onScreen.Add(name);
            if (sp.dist <= maxDist && !(sp.maxHealth > 0 && sp.health <= 0)) names.Add(name);
        }
        return names;
    }

    public static System.Collections.Generic.List<SeenPlayer> Visible(Unity.Entities.World server, Unity.Entities.Entity player, System.Collections.Generic.List<SeenEnemy> enemies = null)
    {
        var s = S;
        float now = UnityEngine.Time.realtimeSinceStartup;
        var res = new System.Collections.Generic.List<SeenPlayer>();
        var em = server.EntityManager;
        if (!em.Exists(player)) return res;
        var me = em.GetComponentData<Unity.Transforms.LocalTransform>(player).Position;
        bool canonicalChecked = false;
        Unity.Entities.Entity canonicalHost = Unity.Entities.Entity.Null;
        foreach (var (e, p) in OtherPlayers(server, player))
        {
            if (!AIVision.CanSee(me, p.xz)) continue;
            var sp = PlayerAt(em, e, p, me, AIPlayerSpikeMod.IsAiPlayer(e));
            if (!sp.isAi) { s.hostSeen = e; s.hostSeenPos = p; s.hostSeenAt = now; s.hostSeenName = sp.name; }   // N2: the last place the host was seen
            ReadDetails(em, sp, me);
            // what can be seen: down, swinging (the swing animation), walking (moved since the last look)
            var doing = new MateDoing();
            if (sp.maxHealth > 0 && sp.health <= 0) doing.Down = true;
            else
            {
                bool swing = false;
                try { swing = AIMotion.Swing(server, e, out _, out _, out _); } catch { }
                doing.Swing = swing;
                if (s.last.TryGetValue(e, out var l) && now - l.t >= 0.2f && now - l.t < 3f)
                {
                    var d = p.xz - l.pos.xz;
                    float sp2 = Unity.Mathematics.math.length(d) / (now - l.t);
                    if (sp2 > 1f) { doing.Walking = true; doing.WalkTo = CompassWords.Of(d.x, d.y); }
                }
            }
            if (enemies != null)
            {
                SeenEnemy ne = null; float nd = float.MaxValue;
                foreach (var en in enemies) { float dd = Unity.Mathematics.math.distance(en.pos.xz, p.xz); if (dd < nd) { nd = dd; ne = en; } }
                if (ne != null && nd <= 3f) { doing.Enemy = ne.id.ToString(); doing.EnemyDist = nd; }
            }
            sp.seenDoing = doing;
            if (!sp.isAi)
            {
                if (!canonicalChecked)
                {
                    canonicalChecked = true;
                    TryCanonicalHost(server, player, out canonicalHost, out _);
                }
                if (canonicalHost != Unity.Entities.Entity.Null && e == canonicalHost)
                {
                    _hostStill.Sample(e.Index, p.x, p.z, now);
                    if (doing.Swing) _hostStill.Reset(now);
                }
            }
            if (!s.last.TryGetValue(e, out var old) || now - old.t >= 0.3f) s.last[e] = (p, now);
            res.Add(sp);
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        s.seen = res; s.at = now;
        return res;
    }

    // " 동료 Gemini 바로 옆(1.1칸) — 이 적을 치면 Gemini를 돕는 셈." for the nearest visible teammate within 3 tiles of the enemy.
    public static string NearEnemyNote(Unity.Mathematics.float3 enemyPos)
    {
        SeenPlayer best = null; float bd = float.MaxValue;
        foreach (var p in S.seen) { if (p.maxHealth > 0 && p.health <= 0) continue; float d = Unity.Mathematics.math.distance(p.pos.xz, enemyPos.xz); if (d < bd) { bd = d; best = p; } }
        return best != null && bd <= 3f ? $" {best.role} {best.name}와 {bd:F1}칸 — 이 적을 치면 {best.name}를 돕는 셈." : "";
    }

    // One line for the decision input / upper-LLM report.
    public static string Summary(System.Collections.Generic.List<SeenPlayer> l)
    {
        if (l.Count == 0) return "없음";
        var parts = new System.Collections.Generic.List<string>();
        foreach (var p in l) parts.Add($"{p.name}({p.role}) {p.dir}쪽 {p.dist:F1}칸, 체력 바 {p.health}/{p.maxHealth}, {p.doing}");
        return string.Join("; ", parts);
    }
}

// Follow a player (host or teammate): try open FastWalk first, fall back to standard TunnelSkill when blocked, and
// report NoPath only after 4 cumulative seconds without self-approach progress.
public class FollowSkill : AISkill
{
    private readonly Unity.Entities.Entity _who;
    private readonly string _name;
    private TunnelSkill _child;
    private Unity.Mathematics.int2 _childTarget;
    private float _lastSeen;
    private readonly bool _offScreen;
    private readonly Unity.Mathematics.float3? _lastKnown;
    private Unity.Mathematics.int2 _aimFrom;
    private readonly FollowStateMachine _state = new FollowStateMachine();
    private int _obsFrame = -1;
    private int _lastTunnelWallsMined;
    private int _lastTunnelCrossFilled;
    private Unity.Mathematics.int2? _recheckBlockedAim;
    private int _recheckMapRev = -1;
    private float _tickAt, _searched;   // _searched: the seconds the body stood while its way was searched

    public override bool IsWalkSkill => false;
    public override bool CanDigOrFill => true;
    public override bool HoldsDoor => _child != null && _child.HoldsDoor;
    internal override bool TryGetActiveRootTile(out Unity.Mathematics.int2 tile)
    {
        if (_child != null && _child.Status == SkillStatus.Running) return _child.TryGetActiveRootTile(out tile);
        tile = default;
        return false;
    }
    internal static Func<Unity.Entities.World, Unity.Entities.Entity, bool> Riding = (w, p) => false, HasBoat = (w, p) => false;
    internal static Func<bool> Transition = () => false;
    internal static Func<Unity.Entities.World, Unity.Entities.Entity, Unity.Mathematics.int2, bool> WaterAt = (w, p, t) => false;
    internal static Func<Unity.Mathematics.int2, bool> WaterStand = t => false;
    private bool _needsLand;
    internal static bool NeedsLandDisembark(Unity.Entities.World server, Unity.Entities.Entity player, Unity.Mathematics.float3 hostPos)
        => Transition() || Riding(server, player) && !WaterAt(server, player, AIBody.TileOf(hostPos));
    private bool Holding => HoldsDoor || (_child != null && _child.FillPendingDug);
    private bool HoldingTravel => Holding || _needsLand;

    public FollowSkill(Unity.Entities.Entity who, string name, bool offScreen = false, Unity.Mathematics.float3? lastKnown = null)
    { Name = "따라가기"; _who = who; _name = name; string rawKey = "follow:" + who.Index; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "follow:#")); _offScreen = offScreen; _lastKnown = offScreen ? lastKnown : null; }

    private bool Where(Unity.Entities.World server, out Unity.Mathematics.float3 p)
    {
        p = default;
        var em = server.EntityManager;
        if (!em.Exists(_who) || !em.HasComponent<Unity.Transforms.LocalTransform>(_who))
        {
            if (!_lastKnown.HasValue) return false;
            p = _lastKnown.Value; return true;
        }
        p = em.GetComponentData<Unity.Transforms.LocalTransform>(_who).Position;
        return true;
    }

    private void ObserveOncePerFrame(Unity.Entities.World server, Unity.Entities.Entity player)
    {
        int frame = UnityEngine.Time.frameCount;
        if (_obsFrame == frame) return;
        AITravel.ObserveView(server, player, true);
        _obsFrame = frame;
    }

    // Resolves a standable aim tile near the host (or nearest known walkable tile when off-screen or surrounded).
    private bool ResolveFollowAim(Unity.Entities.World server, Unity.Entities.Entity player, Unity.Mathematics.float3 hostPos, Unity.Mathematics.float3 mePos, out Unity.Mathematics.int2 hostTile, out Unity.Mathematics.int2 aim, bool excludeMe = true)
    {
        ObserveOncePerFrame(server, player);
        var actual = AIBody.TileOf(hostPos);
        bool sea = WaterAt(server, player, actual) && (HasBoat(server, player) || Riding(server, player));
        hostTile = sea ? actual : AIEdge.StandTile(server, hostPos);
        var mt = Riding(server, player) ? AIBody.TileOf(mePos) : AIEdge.StandTile(server, mePos);
        var inView = AIObjects.BlockedInView(server, player, out _);
        Func<int, int, bool> standable = (x, y) =>
        {
            var q = new Unity.Mathematics.int2(x, y);
            return (sea ? !q.Equals(actual) && WaterStand(q) : AITravel.KnownWalkable(q)) && (inView == null || !inView.Contains(q));
        };
        var near = AIFollowFar.NearStandable((hostTile.x, hostTile.y), (mt.x, mt.y), standable, excludeMe: excludeMe);
        if (near.HasValue)
        {
            aim = new Unity.Mathematics.int2(near.Value.x, near.Value.y);
            return true;
        }
        var far = AIFollowFar.AimTile((hostTile.x, hostTile.y), (mt.x, mt.y), standable);
        if (far.HasValue && (!excludeMe || far.Value.x != mt.x || far.Value.y != mt.y))
        {
            aim = new Unity.Mathematics.int2(far.Value.x, far.Value.y);
            return true;
        }
        aim = mt;
        return false;
    }

    // Resolves a tunnel target near the host, falling back to known walkable tiles (such as floor behind a wall).
    private bool ResolveTunnelTarget(Unity.Entities.World server, Unity.Entities.Entity player, Unity.Mathematics.float3 hostPos, Unity.Mathematics.float3 mePos, out Unity.Mathematics.int2 target)
    {
        if (ResolveFollowAim(server, player, hostPos, mePos, out var hostTile, out var aim, excludeMe: true))
        {
            target = aim;
            return true;
        }
        var mt = AIEdge.StandTile(server, mePos);
        var nearKnown = AIFollowFar.NearStandable((hostTile.x, hostTile.y), (mt.x, mt.y),
            (x, y) => AITravel.KnownWalkable(new Unity.Mathematics.int2(x, y)), excludeMe: true);
        if (nearKnown.HasValue)
        {
            target = new Unity.Mathematics.int2(nearKnown.Value.x, nearKnown.Value.y);
            return true;
        }
        target = default;
        return false;
    }

    // Finalizes all NoPath grace-expired and 30s no-progress endings in one place with a non-null WalkFailWords.
    private BodyInput FinishNoWay(float d, bool is30sLimit)
    {
        string fallback = $"{_name} 쪽으로 다가가지 못함({d:F1}칸)";
        string fallbackShape = $"{_name} 쪽으로 다가가지 못함(#칸)";
        WalkFailWords baseWalk;
        if (_state.SavedWalk != null && !string.IsNullOrEmpty(_state.SavedWalk.Reason))
        {
            Stop = _state.SavedStop;
            StopFacts = _state.SavedStopFacts;
            baseWalk = _state.SavedWalk;
        }
        else
        {
            Stop = WalkStop.None;
            StopFacts = null;
            baseWalk = WalkFailWords.Of("", fallback, null, null, "", NavFail.None, null, "", fallbackShape);
        }
        string tail = _state.FormatNoWaySuffix(is30sLimit);
        string tailShape = _state.FormatNoWaySuffixShape(is30sLimit);
        NoteWalk(baseWalk);
        var fact = baseWalk.ToFailureFact(baseWalk.Reason).AppendBodyTail("", FailureReasonFact.Fixed(tail, tailShape));
        string reason = fact.Text;
        SetFailure(fact);
        return Finish(SkillStatus.Failed, reason, SkillEnd.NoPath);
    }

    private BodyInput HandleChildFailed(Unity.Entities.World server, Unity.Entities.Entity player, float now, Unity.Mathematics.float3 me, TunnelSkill c)
    {
        var end = c.End;
        bool wasFast = c.IsFastWalk;
        var failedTarget = _childTarget;
        try { c.Cleanup(server); } catch { }
        _child = null;

        if (end == SkillEnd.Down)
        {
            string downReason = Carry(c, "걷기 실패: ");
            Walk = null;
            Stop = WalkStop.None;
            StopFacts = null;
            return Finish(SkillStatus.Failed, downReason, end);
        }

        if (wasFast)
        {
            _recheckBlockedAim = failedTarget;
            _recheckMapRev = AITravel.MapRev;
            if (end == SkillEnd.NoPath || end == SkillEnd.Timeout || end == SkillEnd.Stuck)
            {
                _state.Mode = FollowMode.TryTunnel;
                return BodyInput.Idle;
            }
            if (c.End == SkillEnd.None && c.Walk == null && c.Stop == WalkStop.None && c.StopFacts == null)
                return Finish(SkillStatus.Failed, Carry(c, "걷기 실패: "), SkillEnd.None);
            _state.Mode = FollowMode.TryTunnel;
            return BodyInput.Idle;
        }

        _state.MarkTunnelTried((failedTarget.x, failedTarget.y));

        if (c.End == SkillEnd.None && c.Walk == null && c.Stop == WalkStop.None && c.StopFacts == null)
            return Finish(SkillStatus.Failed, Carry(c, "걷기 실패: "), SkillEnd.None);

        string reason = $"걷기 실패: {c.Reason}";
        var cf = c.ResolveFailure();
        var walkWords = c.Walk != null
            ? WalkFailWords.Carry(c.Walk, c.Reason, "걷기 실패: ", "", null, null, null, null, cf.Shape, cf.ReasonTarget)
            : WalkFailWords.Of("", reason, null, null, "", NavFail.None, null, "", "걷기 실패: " + cf.Shape, null, null, cf.ReasonTarget);
        _state.EnterNoWay(now, (me.x, me.z), reason, walkWords, c.Stop, c.StopFacts);
        return BodyInput.Idle;
    }

    private BodyInput HandleChildEnded(Unity.Entities.World server, Unity.Entities.Entity player, float now, Unity.Mathematics.float3 me, Unity.Mathematics.float3 hostPos, float d, out bool finished)
    {
        finished = false;
        var c = _child;
        var endedTarget = _childTarget;
        bool wasFast = c.IsFastWalk;
        if (c.Status == SkillStatus.Failed)
        {
            var r = HandleChildFailed(server, player, now, me, c);
            finished = Status != SkillStatus.Running;
            return r;
        }
        try { c.Cleanup(server); } catch { }
        _child = null;

        if (!wasFast)
        {
            _state.MarkTunnelTried((endedTarget.x, endedTarget.y));
            _state.Mode = FollowMode.Fast;
            return BodyInput.Idle;
        }

        bool aimFound = ResolveFollowAim(server, player, hostPos, me, out var ht, out var aim, excludeMe: false);
        if (_offScreen && aimFound && aim.Equals(endedTarget) && !AIFollowFar.Stood(Unity.Mathematics.math.distance(me.xz, StartPos.xz)))
        {
            finished = true;
            return Finish(SkillStatus.Done, AIFollowFar.ArrivedText(_name, aim.x, aim.y, d));
        }

        var mt = AIEdge.StandTile(server, me);
        if (aimFound && !aim.Equals(endedTarget) && !aim.Equals(mt))
        {
            _recheckBlockedAim = null;
            _state.Mode = FollowMode.Fast;
            return BodyInput.Idle;
        }

        _recheckBlockedAim = endedTarget;
        _recheckMapRev = AITravel.MapRev;
        var checkTarget = aimFound ? (aim.x, aim.y) : (ht.x, ht.y);
        if (_state.CanTryTunnel(checkTarget))
            _state.Mode = FollowMode.TryTunnel;
        else if (_state.InNoWay)
            _state.ResumeWaitingNoWay(now);
        else
        {
            string stood = AIFollowFar.StoodText(_name, endedTarget.x, endedTarget.y, d);
            string stoodShape = AIFollowFar.StoodShape(_name);
            _state.EnterNoWay(now, (me.x, me.z), stood, WalkFailWords.Of("", stood, null, null, "", NavFail.None, null, "", stoodShape, null, null, $"({endedTarget.x},{endedTarget.y})"));
        }
        return BodyInput.Idle;
    }

    private BodyInput StartTunnelStep(Unity.Entities.World server, Unity.Entities.Entity player, float now, Unity.Mathematics.float3 me, Unity.Mathematics.float3 hostPos, float d, out bool finished)
    {
        finished = false;
        if (!ResolveTunnelTarget(server, player, hostPos, me, out var target))
        {
            if (_state.InNoWay)
            {
                _state.ResumeWaitingNoWay(now);
            }
            else
            {
                var mt = AIEdge.StandTile(server, me);
                var ht = AIEdge.StandTile(server, hostPos);
                string reason = _offScreen
                    ? $"{_name} 쪽에 걸어 본 칸이 없음(({ht.x},{ht.y}) 둘레 {AIFollowFar.AimRadius}칸과 가는 줄 위)"
                    : AIFollowFar.StoodText(_name, mt.x, mt.y, d);
                string shape = _offScreen
                    ? $"{_name} 쪽에 걸어 본 칸이 없음((#,#) 둘레 #칸과 가는 줄 위)"
                    : AIFollowFar.StoodShape(_name);
                string rt = _offScreen ? $"({ht.x},{ht.y})" : $"({mt.x},{mt.y})";
                _state.EnterNoWay(now, (me.x, me.z), reason, WalkFailWords.Of("", reason, null, null, "", NavFail.None, null, "", shape, null, null, rt));
            }
            return BodyInput.Idle;
        }

        if (!_state.CanTryTunnel((target.x, target.y)))
        {
            if (_state.InNoWay)
            {
                _state.ResumeWaitingNoWay(now);
            }
            else
            {
                string stood = AIFollowFar.StoodText(_name, target.x, target.y, d);
                string stoodShape = AIFollowFar.StoodShape(_name);
                _state.EnterNoWay(now, (me.x, me.z), stood, WalkFailWords.Of("", stood, null, null, "", NavFail.None, null, "", stoodShape, null, null, $"({target.x},{target.y})"));
            }
            return BodyInput.Idle;
        }

        var dig = new TunnelSkill(target, targetIsWall: false, openIsEnough: false, _name)
        {
            AvoidFled = AIBrain.Goal.kind == GoalKind.Follow,
            NoExplosive = AIBrain.GatherScriptGoal || AIBrain.Goal.kind == GoalKind.Follow,
            WalkOnly = AIBrain.DestApproachWalkOnlyForBody
        };
        dig.StartTime = now;
        dig.StartPos = me;
        _childTarget = target;
        _aimFrom = AIEdge.StandTile(server, hostPos);

        if (dig.Start(server, player, now))
        {
            _state.MarkTriedTunnel();
            _child = dig;
            _lastTunnelWallsMined = dig.WallsMined;
            _lastTunnelCrossFilled = dig.CrossFilled;
            return BodyInput.Idle;
        }

        if (dig.Status == SkillStatus.Done)
        {
            try { dig.Cleanup(server); } catch { }
            _state.MarkTunnelTried((target.x, target.y));
            if (d <= 2.5f && !HoldingTravel)
            {
                finished = true;
                return Finish(SkillStatus.Done, $"{_name} 곁에 옴({d:F1}칸)");
            }
            if (_state.InNoWay)
            {
                _state.ResumeWaitingNoWay(now);
            }
            else
            {
                string stood = AIFollowFar.StoodText(_name, target.x, target.y, d);
                string stoodShape = AIFollowFar.StoodShape(_name);
                _state.EnterNoWay(now, (me.x, me.z), stood, WalkFailWords.Of("", stood, null, null, "", NavFail.None, null, "", stoodShape, null, null, $"({target.x},{target.y})"));
            }
            return BodyInput.Idle;
        }

        var failResult = HandleChildFailed(server, player, now, me, dig);
        finished = Status != SkillStatus.Running;
        return failResult;
    }

    public override bool Start(Unity.Entities.World server, Unity.Entities.Entity player, float now)
    {
        if (!Where(server, out var p)) { Status = SkillStatus.Failed; Reason = $"{_name}이(가) 없음"; return false; }
        var me = AIBody.Pos(server, player);
        _lastSeen = now;
        _obsFrame = -1;
        _lastTunnelWallsMined = 0;
        _lastTunnelCrossFilled = 0;
        _recheckBlockedAim = null;
        _recheckMapRev = -1;
        _state.Reset(now, (me.x, me.z));
        _tickAt = now; _searched = 0f;
        Facts.Add($"follow {_name} at ({p.x:F1},{p.z:F1})");
        return true;
    }

    public override BodyInput Tick(Unity.Entities.World server, Unity.Entities.Entity player, float now)
    {
        if (_child != null && _child.Searching) { _state.Paused(now - _tickAt); _searched += now - _tickAt; }
        _tickAt = now;
        if (!Where(server, out var p))
        {
            Cleanup(server);
            return Finish(SkillStatus.Failed, $"{_name}이(가) 없어짐");
        }
        var me = AIBody.Pos(server, player);
        float d = Unity.Mathematics.math.distance(me.xz, p.xz);
        _needsLand = NeedsLandDisembark(server, player, p);
        if (AIVision.CanSee(me, p.xz)) _lastSeen = now;
        else if (!_offScreen && now - _lastSeen > 3f && !Holding)
        {
            if (!Transition())
            {
                Cleanup(server);
                return Finish(SkillStatus.Failed, $"{_name}이(가) 화면 밖으로 감");
            }
        }

        if (_state.NoteProgress(now, (me.x, me.z), (p.x, p.z)))
            _recheckBlockedAim = null;
        if (_child != null && !_child.IsFastWalk
            && (_child.WallsMined > _lastTunnelWallsMined || _child.CrossFilled > _lastTunnelCrossFilled))
        {
            _lastTunnelWallsMined = _child.WallsMined;
            _lastTunnelCrossFilled = _child.CrossFilled;
            _recheckBlockedAim = null;
            _state.NoteWorkProgress(now, (me.x, me.z));
        }

        if (d <= 2.5f && !HoldingTravel)
        {
            Cleanup(server);
            return Finish(SkillStatus.Done, $"{_name} 곁에 옴({d:F1}칸)");
        }
        if (!Holding && !Transition() && _state.IsNoWayExpired(now))
        {
            Cleanup(server);
            return FinishNoWay(d, is30sLimit: false);
        }
        var lim30 = Transition() ? Limit30Result.Continue : _state.Check30s(now, StartTime + _searched, Holding);
        if (lim30 == Limit30Result.FailNoPath)
        {
            Cleanup(server);
            return FinishNoWay(d, is30sLimit: true);
        }
        if (lim30 == Limit30Result.Done)
        {
            Cleanup(server);
            return Finish(SkillStatus.Done, $"30초 따라감, {_name}와 {d:F1}칸");
        }

        bool running = _child != null && _child.Status == SkillStatus.Running;
        if (!running && _child != null)
        {
            var endedResult = HandleChildEnded(server, player, now, me, p, d, out bool finished);
            if (finished) return endedResult;
        }

        if (_state.Mode == FollowMode.WaitingNoWay && !running && _state.ShouldRecheck(now))
        {
            if (ResolveFollowAim(server, player, p, me, out _, out var recheckAim))
            {
                bool sameBlocked = _recheckBlockedAim.HasValue
                    && _recheckBlockedAim.Value.Equals(recheckAim)
                    && AITravel.MapRev == _recheckMapRev;
                if (!sameBlocked)
                {
                    _recheckBlockedAim = null;
                    _state.Mode = FollowMode.Fast;
                }
            }
        }

        if (!running && _state.Mode == FollowMode.Fast && (_needsLand || WaterAt(server, player, AIBody.TileOf(p))))
            _state.Mode = FollowMode.TryTunnel;
        bool needFastStart = !running && _state.Mode == FollowMode.Fast;
        var curHostTile = AIEdge.StandTile(server, p);
        bool needRetarget = running && _child.IsFastWalk && Unity.Mathematics.math.cmax(Unity.Mathematics.math.abs(curHostTile - _aimFrom)) >= 2;
        if (needRetarget || needFastStart)
        {
            bool aimFound = ResolveFollowAim(server, player, p, me, out var ht, out var aim);
            if (running && aimFound && _child.Retarget(server, aim, now))
            {
                _childTarget = aim;
                _aimFrom = ht;
            }
            else if (running)
            {
                // Keep the running walk when the new aim cannot be retargeted (e.g. host stands in a door tile).
            }
            else
            {
                if (aimFound)
                {
                    _state.MarkTriedFast();
                    var fast = TunnelSkill.FastWalk(aim, _name);
                    fast.AvoidFled = AIBrain.Goal.kind == GoalKind.Follow;
                    fast.StartTime = now;
                    fast.StartPos = me;
                    if (fast.Start(server, player, now))
                    {
                        _child = fast;
                        _childTarget = aim;
                        _aimFrom = ht;
                        running = true;
                    }
                    else
                    {
                        _recheckBlockedAim = aim;
                        _recheckMapRev = AITravel.MapRev;
                        _state.Mode = FollowMode.TryTunnel;
                    }
                }
                else
                {
                    _state.Mode = FollowMode.TryTunnel;
                }
            }
        }

        if (!running && _state.Mode == FollowMode.TryTunnel)
        {
            var tunnelResult = StartTunnelStep(server, player, now, me, p, d, out bool finished);
            if (finished) return tunnelResult;
            running = _child != null && _child.Status == SkillStatus.Running;
        }

        if (!running) return BodyInput.Idle;

        if (AIBrain.DestApproachWalkOnlyForBody && _child != null && !_child.IsFastWalk && !_child.WalkOnly)
        {
            Cleanup(server);
            return Finish(SkillStatus.Failed, "기지 안 벽 보호(WalkOnly) 접근 중이라 따라가기 파기 중단");
        }

        var bi = _child.Tick(server, player, now);
        if (_child.Status == SkillStatus.Failed)
            return HandleChildFailed(server, player, now, me, _child);
        return bi;
    }

    public override void Cleanup(Unity.Entities.World server) { if (_child != null) { try { _child.Cleanup(server); } catch { } _child = null; } }

    public override string Progress(Unity.Entities.World server, Unity.Entities.Entity player)
    {
        return Where(server, out var p) ? $"{_name}까지 {Unity.Mathematics.math.distance(AIBody.Pos(server, player).xz, p.xz):F1}칸" : $"{_name} 안 보임";
    }
}
