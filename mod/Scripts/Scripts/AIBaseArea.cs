// AIBaseArea — 기지범위LLM S4 C5 (설계 2026-11-14-기지범위LLM design-s4.md 2 · 3 · 4 · 6.1 · 8 · 11.3장, 2026-11-15): the world's base area
// state and the judge's game wiring — base-areas.json read and saved (the text made on the game thread, only the writing on a
// worker thread, the judged map file first), the shared range every member reads (Rev, Range, Covers, IsInside, IsEdge, ZoneAt —
// the zones made again from the saved map file), the judge runner (Core JudgeFlow, one kind instance) driven each frame: the load
// wait on the KeepAreaLoadedCD circles, the read (AIBaseAreaRead.Read in a member's scope), the map built on a worker thread, POST
// /v1/judge, the reply, the result applied (Current(d) right before the record changes) — and the triggers T1 (entering the world:
// no record, another base point, a stand-in record) and T2 (the main base moved: AIBase.ChangeWorldBase).
// EVERYTHING behind the switch On — on unless AIPlayers\basearea.off is there (기본 켬, 사용자 결정 2026-11-15; Core
// AIBaseAreaFlow.SwitchOn; an old basearea.on is not looked at). Off, Frame does nothing but carry a started dump on (as before
// C5) — no file is read, no trigger, no call; members behave byte for byte as before. The test commands (/ai basearea judge · show · set · fallback
// · clear · reload, behind testcmds.on) work without the switch: their first use reads the file (design 8.3, 검수 L5).
// S4 C5b (design-s4.md 6.6 · 6.7 · 6.9): PinTiles — the base design's dug tiles into the range at once (Rev up, the generation
// not: an answer on its way stays; the file in a 5 s batch, at once when a dig job ends (DigEnded) or the world is left; a base
// with no record keeps them in memory until it has one; tiles outside the judged window too), the OpenDigs hook (the base
// design's AIBasePlan.OpenDigs: 'doing' jobs; null: none), FillExempt / DigTilesOut — the edge fill's lines leave out the open
// dig jobs' tiles with their 8 neighbours and the dug tiles themselves (AIEdge Candidates, AIEdge.Guard GuardCandidates).
// The hook part of FillExempt works with the switch off too (it is the base design's switch: null until it is wired); the dug
// tiles part, PinTiles and DigEnded only with the switch on. Hook null and no dug tiles: every edge line as before.
// S4 DugRuns (after the 3f7a6bf7 merge): the DugRuns hook (the base design's AIBasePlanSet.DugRuns: the dug runs of every job, any
// state; null: none) joins the dug tiles part — the tiles themselves, not their 8 neighbours — and, like the OpenDigs hook,
// with the switch off too (so a finished job's dug tiles stay out of the edge fill when basearea is off and PinTiles keeps nothing).
// Not here: asking the host (C6), the 10-minute watch and the wider window (C7). InBase (C8): ShareArea below.
// Player.log lines start with "BASEAREA" (design 11.2).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Networking;

public static class AIBaseArea
{
    static string _switchDir;
    static string SwitchDir
    {
        get
        {
            if (_switchDir != null) return _switchDir;
            string root = Application.persistentDataPath;
            if (string.IsNullOrEmpty(root)) return Path.Combine(root ?? "", "AIPlayers");
            _switchDir = Path.Combine(root, "AIPlayers");
            return _switchDir;
        }
    }
    /// <summary>The off file (AIPlayers\basearea.off): there = off. No file (or only an old basearea.on) = on.</summary>
    public static string SwitchPath => AIBaseAreaFlow.OffPath(SwitchDir);
    /// <summary>
    /// The switch — the one place it is read (기본 켬, 사용자 결정 2026-11-15): on unless basearea.off is there (Core
    /// AIBaseAreaFlow.SwitchOn on the file poll thread's snapshot, AIFileFlags — no file look on the main thread). AIFileFlags.Exists
    /// does not throw (AIFileWatch.Look catches every error and tells 'no file'), so a look that fails is on (검수 L1); the catch
    /// here keeps a failed path (persistentDataPath) from throwing out of the frame.
    /// </summary>
    public static bool On { get { try { return AIBaseAreaFlow.SwitchOn(SwitchDir, AIFileFlags.Exists); } catch { return false; } } }
    /// <summary>C8 (design-s4.md 12장): the shared side's base judgement on the range — on unless basearea-share.off (기본 켬); read like On.
    /// 기지범위-판정-통일 (2026-11-26, HEAD 결정): basearea-share.off there = the shared judgement and the base design's InMain both the radius 20
    /// (an emergency off); the design's slot placing and the widen's Breach keep the range.</summary>
    public static bool ShareOn { get { try { return AIBaseAreaFlow.ShareSwitchOn(SwitchDir, AIFileFlags.Exists); } catch { return false; } } }
    /// <summary>The range grown at once over tiles dug next to it (GrowFrame) — on unless basearea-grow.off is there (기본 켬; Core
    /// AIBaseAreaGrow.SwitchOn, read like On). Off: no grow round; the dug tiles still count out of the zones' size rules (OwnArea).</summary>
    public static bool GrowOn { get { try { return AIBaseAreaGrow.SwitchOn(SwitchDir, AIFileFlags.Exists); } catch { return false; } } }

    // C8: what AIShareBases.InBase asks — the main base's point, its range and its moat, handed over whole once a frame (ShareSnap) so a
    // call from any thread reads one reference (no dictionary, no file look); null: the radius rule (switch off, no world, no range).
    // 기지범위-판정-통일 (2026-11-26, 사용자 결정 "기지설계쪽에서 만든 클로드가 인식하는 기지범위로 봐야 해"): the range as the base design reads
    // it (Covers) — inside, edge and the moat (해자, 사용자 결정 2026-11-15), and a range with the 넓음 warning too (12장 7's ShareUses
    // no longer sends it to the radius). The moat (an AreaMoat counted once and never changed after) is held by reference.
    sealed class ShareRange { public int X, Y; public AreaRange R; public AreaMoat Moat; public bool Boxed; public (int x0, int y0, int x1, int y1)? Box; }
    static volatile ShareRange _share;
    static bool _shareRead;                            // C8: base-areas.json read for the shared side alone (basearea.off): Range() stays null for the rest
    /// <summary>C8: AIShareBases.Area — a base at the main base's point with a range: in it (inside, edge or moat: AIBaseAreaRules.Covers,
    /// the base design's test) or not; else null (the radius).</summary>
    public static bool? ShareArea(ShareBase b, float x, float y)
    {
        var s = _share;
        if (s == null || b.X != s.X || b.Y != s.Y) return null;
        return AIBaseAreaRules.Covers(s.R, s.Moat, (int)math.round(x), (int)math.round(y));   // the tile as AIBody.TileOf
    }
    /// <summary>Main base's shared range expanded by marginTiles (inside, edge, or moat within marginTiles); null when no range applies.</summary>
    public static bool? ShareAreaWithin(ShareBase b, float x, float y, int marginTiles)
    {
        var s = _share;
        if (s == null || b.X != s.X || b.Y != s.Y) return null;
        return AIBaseAreaRules.CoversWithin(s.R, s.Moat, (int)math.round(x), (int)math.round(y), marginTiles, s.Boxed ? s.Box : ((int, int, int, int)?)null);
    }
    /// <summary>C8 + basestock (12장 알릴 것 3): the bounding box of the range ShareArea answers for base b (the same snapshot); null: the
    /// radius (no range for b). Game thread (the base stock reader): the box is worked out once per snapshot.</summary>
    public static (int x0, int y0, int x1, int y1)? ShareBox(ShareBase b)
    {
        var s = _share;
        if (s == null || b.X != s.X || b.Y != s.Y) return null;
        if (!s.Boxed) { s.Box = AIBaseAreaRules.ShareBox(s.R, s.Moat); s.Boxed = true; }
        return s.Box;
    }
    /// <summary>C8 + basestock (12장 알릴 것 5): the snapshot ShareArea answers from — a new reference whenever its answers may change
    /// (another range, another moat, the switch, the world left). A cache of what InBase / BaseOf said keys on it (AIBase.KnownChests).</summary>
    public static object ShareNow => _share;
    /// <summary>The snapshot ShareArea answers from, read once: the key (= ShareNow), its range and base point; null: the radius (no shared range).</summary>
    internal static (object key, AreaRange r, int x, int y)? ShareRangeNow() { var s = _share; return s == null ? ((object, AreaRange, int, int)?)null : (s, s.R, s.X, s.Y); }
    static void ShareSnap(bool shareOn)
    {
        if (!shareOn || _set == null) { _share = null; return; }
        var rec = Live(Main); var r = RangeOf(Main);
        if (rec == null || r == null) { _share = null; return; }
        var moat = _shareRead ? null : MoatOf(rec, r);  // 기지범위-판정-통일: the base design's moat (counted once a change; none when read for this side alone: no judged map then)
        var s = _share;
        if (s != null && ReferenceEquals(s.R, r) && ReferenceEquals(s.Moat, moat) && s.X == rec.X && s.Y == rec.Y) return;
        r.IsEdge(int.MinValue, int.MinValue);          // the edge set made here, on the game thread, before other threads read it
        _share = new ShareRange { X = rec.X, Y = rec.Y, R = r, Moat = moat };
    }

    const string Main = AIWorldBaseSet.MainId;
    const long ReadRetrySec = 5;                      // 8.1: a file that did not read is read again after this
    const int ActsAFrame = 4;
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEAREA " + s);
    static long NowMs => (long)(Time.realtimeSinceStartup * 1000.0);   // JudgeFlow's clock (ms)
    static long UnixSec => DateTimeOffset.UtcNow.ToUnixTimeSeconds(); // the record's · the notes' unix (seconds, C2 검수 L1)
    static string Dir(string world) => Path.Combine(Application.persistentDataPath, "AIPlayers", world ?? "");

    // the one kind instance of this flow (C1 2차 N2: Registered compares the instance)
    static readonly JudgeKind Kind = AIBaseAreaFlow.BaseArea();

    // the world's state (null _world: none)
    static string _world;
    static JudgeFlow _flow;
    static AIBaseAreaSet _set;
    static AIBaseAreaStore.Load _load = AIBaseAreaStore.Load.Unreadable;
    static bool _loaded; static float _retryAt;
    /// <summary>기지 설계 3판 2.4-1: base-area.json read for this world (false: S4 still loading it — the first design counts as on its way).</summary>
    public static bool Loaded => _loaded;
    static bool _t1Done;
    static bool _used;                                 // a test command touched the state (it runs without the switch then)
    static readonly Dictionary<string, AreaRange> _ranges = new Dictionary<string, AreaRange>(StringComparer.Ordinal);
    static readonly Dictionary<string, AreaMap> _maps = new Dictionary<string, AreaMap>(StringComparer.Ordinal);   // the judged maps (zoneOf)
    static long _pqAt;                              // 검수 v2 사소 5: the last rejudge p · q asked (unix s; once an hour)
    static readonly Dictionary<string, (int r, int unl, int n)> _objects = new Dictionary<string, (int r, int unl, int n)>(StringComparer.Ordinal);   // their objects (the guard) — 검수 v2 중요 5: with the window r and the tiles not seen (masked) of that read
    // 해자 (사용자 결정 2026-11-15): a base's moat and what it was counted from (Rev, the range, the judged map) — counted again only
    // when one of them changed, not each frame; not saved (base-areas.json as before)
    static readonly Dictionary<string, (int rev, AreaRange r, AreaMap m, AreaMoat moat)> _moats = new Dictionary<string, (int rev, AreaRange r, AreaMap m, AreaMoat moat)>(StringComparer.Ordinal);
    static int _moatRev = -1, _moatMaps = -1;          // the Rev and the judged maps' count Frame counted the moats at
    // 검수 review-s4-moat L3: why a record's judged map was not made again (its file gone, unreadable, of another hash) — the moat log
    // then says so, not 'yet' (no map comes before the next judgement); log only, nothing else reads it
    static readonly Dictionary<string, string> _mapWhy = new Dictionary<string, string>(StringComparer.Ordinal);
    static Task<(string id, AreaInput a, AreaMap m, string why)> _mapLoad; static readonly Queue<AreaRecord> _mapLoadNext = new Queue<AreaRecord>();
    static Task<JudgeMap> _build; static JudgeJob _buildJob;
    static UnityWebRequest _req; static JudgeSend _reqSend; static long _reqAt;
    static Task<bool> _save; static (string mapPath, string mapText, string setPath, string setText, int gen)? _saveNext;
    static readonly Dictionary<AreaMap, string> _mapText = new Dictionary<AreaMap, string>();   // C5 검수 낮음 2: MapText made on the worker thread
    static int _saveGen;                               // C5 검수 낮음 3: a save asked before a reload is not written after it
    // S4 C5b (6.6 · 6.7)
    const float PinSaveSec = 5f;                       // the dug tiles' file writing: one batch every 5 s
    static World _server;                              // the hosted server of the last frame (PinTiles reads the live tiles)
    static float _pinSaveAt = -1;                      // a dug tiles' save waiting (Time.realtimeSinceStartup), -1: none
    static readonly Dictionary<string, AreaPins> _pending = new Dictionary<string, AreaPins>(StringComparer.Ordinal);   // a base with no record yet
    static string _pendingWorld;
    static int _exemptFrame = -1; static HashSet<(int x, int y)> _exempt;   // FillExempt's tiles, made once a frame
    static readonly HashSet<(int x, int y)> _exemptLogged = new HashSet<(int x, int y)>();
    /// <summary>
    /// 6.7: the base design's open dig jobs of a base — AIBasePlan.OpenDigs ('doing' only; Core AIBasePlanSet.OpenDigs). Set by the
    /// base design when it is wired (B13); null: no open job (nothing left out for it).
    /// </summary>
    public static Func<string, IList<OpenDig>> OpenDigs;
    /// <summary>
    /// S4 DugRuns (6.7 2): the base design's dug tiles of a base, every dig job whatever its state (planned · doing · paused · done ·
    /// stopped) as joined row runs — Core AIBasePlanSet.DugRuns. Set by the base design when it is wired (B13, next to OpenDigs);
    /// null: none. FillExempt leaves out the tiles themselves only (not through Exempt's openDigRuns, which adds the 8 neighbours).
    /// </summary>
    public static Func<string, IList<(int y, int x0, int x1)>> DugRuns;
    // S4 C6 (9장)
    static JudgeJob _readJob; static string _readBy;   // the job read last and its reading member (who asks)
    // the mod's range notice open (a quiet judgement's change, a redo's result): the base, when said and till when (realtime s, as
    // HostOrder.At), what was said — a host line within it opens the base field without a base word (NoticeOpen); one a world
    const float NoticeOpenSec = 600f;
    static (string baseId, float since, float until, string said)? _notice;
    // an area_redo (or '/ai base 범위 다시') waiting for its result: the base, who asked (a member's id or "host"), the judgement it
    // reached, after — that one was sent already, a later one reads the note (AIBaseAreaRecheck.SaysNow)
    static (string baseId, string by, int jobId, bool after)? _redo;

    /// <summary>Bumped whenever a range changes (the readers' cache key).</summary>
    public static int Rev { get; private set; }

    // ------------------------------------------------------------------ the frame

    /// <summary>
    /// Once a mod frame (AIPlayerSpikeMod.Update, right after AITestControl.Frame), outside every character scope. A started area read
    /// (the dump; a judgement's) goes on first — the place it had since C4. Then nothing at all while the switch is off (basearea.off; or a
    /// test command was used in this world).
    /// </summary>
    public static void Frame(bool hosted, World server)
    {
        float now = Time.realtimeSinceStartup;
        using (AIFrameProf.S("basearea.hostwall"))
            AIPlacedWallBook.HostedFrame(hosted && server != null && server.IsCreated, server);
        if (hosted && server != null && server.IsCreated)
        {
            using (AIFrameProf.S("basearea.read"))
                try { AIBaseAreaRead.Frame(server, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea read frame failed", e); }
        }
        if (!hosted || server == null || !server.IsCreated) { if (_world != null) Leave("월드를 나감"); return; }
        string w = AIPlayerSpikeMod.WorldIdNow;   // null till the hosted world's id is read this frame (not the last world's)
        if (string.IsNullOrEmpty(w)) return;
        if (_world != null && _world != w) Leave("다른 월드");
        if (AIShareBases.Area == null) AIShareBases.Area = ShareArea;   // C8: InBase asks the range (null answers: the radius)
        if (AIShareBases.AreaWithin == null) AIShareBases.AreaWithin = ShareAreaWithin;
        bool on = On;
        bool share = ShareOn;                          // C8 (basearea-share.off)
        if (!on && !_used) { if (share) ShareRead(w, now); else _share = null; }   // C8: basearea.off, the shared side on — base-areas.json read for InBase alone (no trigger, no call)
        if (!on && !_used && (AIBasePlan.Wanted || AIBasePlan.Live)) { PlanOnly(server, w); return; }   // 기지 설계 B8a: basearea.off, the base design on — the runner for base_plan · farm_plan alone (review-b8a 확인 1: and while its state ends — Off, the late reply)
        if (!on && !_used) return;                     // 스위치 꺼짐: no trigger, no call (the file read only for C8 above)
        _server = server;
        if (_world == null) Enter(w);
        _shareRead = false;
        if (!EnsureLoaded(now)) { _share = null; return; }
        ShareSnap(share);
        PumpSave(); PumpMapLoad();
        if (_moatRev != Rev || _moatMaps != _maps.Count) { _moatRev = Rev; _moatMaps = _maps.Count; Moats(); }   // 해자: once a range change (or a map made again)
        if (_pending.Count > 0) AttachPending();       // C5b: dug tiles kept for a base that has a record now
        using (AIFrameProf.S("basearea.grow.frame"))
            if (on) { try { GrowFrame(server, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: grow failed", e); } }               // tiles dug next to the range put in at once (basearea-grow.off: not)
        if (_pinSaveAt >= 0 && now >= _pinSaveAt) { _pinSaveAt = -1; Save(null, null); }   // C5b: the 5 s batch
        if (on) LookAsks(now);                         // C6: a question closes when its member left the world or a day went
        if (on && !_t1Done) First();
        using (AIFrameProf.S("basearea.stock"))
            try { AIBaseStockReader.Watch(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: base stock watch failed", e); }   // keeps the shared chest table's load hold updated even when no member is in the world
        using (AIFrameProf.S("basearea.plan"))
            AIBasePlan.Frame(server, _flow);               // 기지 설계 B8a: the brain's look (P1 · P4), its file, its notices — nothing with baseplan.off
        using (AIFrameProf.S("basearea.drive"))
            try { Drive(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: judge frame failed", e); }
        using (AIFrameProf.S("basearea.watch"))
            if (on) { try { Watch(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: watch failed", e); WatchNext(null); } }   // C7 (10장)
        ShareSnap(share);                              // C8 검수 L8: a range a judgement put in this frame is handed over this frame (same reference: nothing done)
    }

    // 기지 설계 B8a: basearea.off (no test command used) and the base design wanted (AIBasePlan.Wanted: baseplan on, or its test
    // command used) — the world entered and the runner driven for base_plan · farm_plan only: base-areas.json is not read (Range()
    // stays null: the base design takes the S1 zone, 4.1 P1), no T1 · T2 · T3, no question, no watch. A base_area job left from
    // before the switch went off ends here (no base_area call).
    static void PlanOnly(World server, string w)
    {
        if (_world == null) Enter(w);
        if (_flow.Jobs.Count > 0 && FlowHasArea()) _flow.Bump(Kind.Name, null, "basearea off");
        _t1Done = false;                               // review-b8a 확인 3: T1 again once basearea is on — a base moved while it was off is judged then (the record standing: "T1 not needed")
        AIBasePlan.Frame(server, _flow);
        try { Drive(server); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: judge frame failed", e); }
    }
    static bool FlowHasArea() { foreach (var j in _flow.Jobs) if (j.Kind == Kind) return true; return false; }

    // C8 (8.3 '읽기는 둘 중 하나라도 켜져 있을 때'): basearea.off and basearea-share.on — base-areas.json read (once, as on entering) for
    // the shared side's InBase alone: no trigger, no question, no watch, no map load; Range() and CoversAny stay as with the switch off
    // (null / false) when the file was read for this alone (_shareRead).
    static void ShareRead(string w, float now)
    {
        if (_world == null) Enter(w);
        if (!_loaded) { if (!EnsureLoaded(now)) { _share = null; return; } _shareRead = true; Log("read for the shared side's InBase alone (C8; basearea.off: no judgement, Range() stays null)"); }
        ShareSnap(true);
    }

    static void Enter(string w)
    {
        _world = w; _flow = new JudgeFlow { Log = s => AIPlayerSpikeMod.Log(s), PreHeld = PreHeld }; _flow.Register(Kind);
        _preHold.Clear(); _preAt = -1;
        _set = null; _loaded = false; _retryAt = 0; _t1Done = false;
        _ranges.Clear(); _maps.Clear(); _objects.Clear(); _pqAt = 0; _mapLoadNext.Clear(); _mapLoad = null; _build = null; _buildJob = null; _mapText.Clear();
        _moats.Clear(); _moatRev = -1; _moatMaps = -1; _mapWhy.Clear();
        _pinSaveAt = -1; _exemptFrame = -1; _exempt = null; _exemptLogged.Clear();
        _notice = null; _redo = null;
        GrowReset();
        WatchReset();                                  // C7
        if (_pendingWorld != w) _pending.Clear();      // C5b: dug tiles PinTiles kept before this frame entered the same world stay
        Log($"world {w}: base areas on{(On ? "" : _used ? " (test command, basearea.off)" : " (basearea.off: the runner for the base design only)")}");
    }

    // the world left: the request on its way is let go (not cut — it ends at the bridge), the state forgotten
    static void Leave(string why)
    {
        // C5b (6.6): the dug tiles written at once on leaving; a writing that waited for the one going is chained after it (it is
        // not left for a next world's frame, which may not come)
        // C6 (9.3 · 9.4): the open questions close with the session (session_end) and are written with it
        int ended = 0; if (_set != null) foreach (var rec in _set.Bases) ended += AIBaseAreaAsk.Close(rec, AIBaseAreaAsk.StSessionEnd);
        if (ended > 0) Log($"ask closed session end: the world left ({ended})");
        if (_pinSaveAt >= 0 || ended > 0) { _pinSaveAt = -1; Save(null, null); }
        if (_saveNext.HasValue) { var n = _saveNext.Value; _saveNext = null; StartSave(n, _save); }
        int kept = 0; foreach (var p in _pending.Values) kept += p.DugTiles().Count;
        if (kept > 0) Log($"dug tiles dropped with the world: {kept} (no record to put them in; the base design hands them again)");
        _readJob = null; _readBy = null; _askLookAt = 0; WatchReset(); _heldSay.Clear(); _heldAsk = null; _notice = null; _redo = null;
        GrowReset();
        _pending.Clear(); _pendingWorld = null; _server = null; _exemptFrame = -1; _exempt = null; _exemptLogged.Clear();
        Log($"world {_world}: state dropped ({why})");
        try { _req?.Dispose(); } catch { }
        AIBasePlan.Left(why);                          // 기지 설계 B8a: base-plan.json written at once, its request let go, its state dropped
        _req = null; _reqSend = null; _world = null; _flow = null; _set = null; _loaded = false; _used = false; _shareRead = false; _share = null;
        _ranges.Clear(); _maps.Clear(); _objects.Clear(); _pqAt = 0; _mapLoadNext.Clear(); _mapLoad = null; _build = null; _buildJob = null; _mapText.Clear();
        _moats.Clear(); _moatRev = -1; _moatMaps = -1; _mapWhy.Clear();
    }

    // ------------------------------------------------------------------ base-areas.json (8.1 · 8.3)

    static AIBaseAreaFiles Files() => new AIBaseAreaFiles
    {
        Exists = File.Exists, Read = p => File.ReadAllText(p, Encoding.UTF8),
        Write = (p, t) => { Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllText(p, t, new UTF8Encoding(false)); },
        Replace = (tmp, p) => File.Replace(tmp, p, null),
        Move = (a, b) => { if (File.Exists(b)) File.Delete(b); File.Move(a, b); },
        Log = s => AIPlayerSpikeMod.Log(s),
    };

    // read once a world (Unreadable: not written over, read again after ReadRetrySec); then the judged maps made again (zoneOf)
    static bool EnsureLoaded(float now)
    {
        if (_loaded) return true;
        if (now < _retryAt) return false;
        string path = Path.Combine(Dir(_world), AIBaseAreaSet.FileName);
        _load = AIBaseAreaStore.TryLoad(path, Files(), out _set);
        if (_load == AIBaseAreaStore.Load.Unreadable) { _retryAt = now + ReadRetrySec; return false; }
        _loaded = true;
        foreach (var r in _set.Bases) _mapLoadNext.Enqueue(r);
        foreach (var w in _set.ReadWarnings) Log(w);
        // C6 (9.4): a question left open in the file (the game was stopped) belongs to a session that ended
        int ended = 0; foreach (var r in _set.Bases) ended += AIBaseAreaAsk.Close(r, AIBaseAreaAsk.StSessionEnd);
        if (ended > 0) Log($"ask closed session end: open in the file ({ended})");
        Log($"read {path}: {_set.Bases.Count} base(s){(_load == AIBaseAreaStore.Load.None ? " (none yet)" : "")}");
        return true;
    }

    // 8.3 (검수 M7): the judged map file of a record built again on a worker thread — its zones (ZoneAt) when its map_hash is the record's
    static void PumpMapLoad()
    {
        if (_mapLoad != null)
        {
            if (!_mapLoad.IsCompleted) return;
            var t = _mapLoad; _mapLoad = null;
            if (t.IsFaulted) AIPlayerSpikeMod.LogError("basearea: judged map not built again", t.Exception);
            else if (t.Result.m != null) { _maps[t.Result.id] = t.Result.m; _mapWhy.Remove(t.Result.id); _objects[t.Result.id] = (t.Result.a.Radius, t.Result.a.unloaded, t.Result.a.objects.Count); Log($"zones of {t.Result.id} made again from the map file ({t.Result.m.Zones.Count} zones)"); }
            else
            {
                _mapWhy[t.Result.id] = t.Result.why; Log($"zones of {t.Result.id} not made again: {t.Result.why}");
                // review-t1low M1: the moat's line now (once a load: the moat was counted before the worker ended, with no reason yet)
                if (Range(t.Result.id) != null && !_maps.ContainsKey(t.Result.id)) Log($"moat {t.Result.id}: 0 tile(s){MoatNoMap(t.Result.id)} rev={Rev}");
            }
        }
        if (_mapLoadNext.Count == 0 || _world == null) return;
        var rec = _mapLoadNext.Dequeue();
        string id = rec.Id, hash = rec.InputHash, path = Path.Combine(Dir(_world), string.IsNullOrEmpty(rec.InputFile) ? AreaRecord.InputFileOf(rec.Id) : rec.InputFile);
        int ver = AIBaseAreaMap.VerOf(rec);   // 가상 벽 검수 중요 4: the record's map_ver (taken here, on the game thread)
        _mapLoad = Task.Run(() =>
        {
            if (!File.Exists(path)) return (id, (AreaInput)null, (AreaMap)null, "지도 파일 없음");
            if (!AreaInput.TryRead(File.ReadAllText(path, Encoding.UTF8), out var a, out string why)) return (id, (AreaInput)null, (AreaMap)null, "지도 파일을 읽지 못함: " + why);
            if (hash != "" && AIBaseAreaMap.MapHash(a) != hash) return (id, a, (AreaMap)null, "지도 해시가 기록과 다름");
            return (id, a, AIBaseAreaMap.Build(a, ver), "");   // 가상 벽: as the record was judged (검수 중요 4: by its map_ver, not its rev)
        });
    }

    // 8.1 (검수 L2): the texts are made here (the game thread); one writing at a time on a worker thread, the map file first, then
    // base-areas.json; a writing asked for while one goes on: only the last one waits
    static void Save(AreaRecord rec, AreaInput judged)
    {
        if (_load == AIBaseAreaStore.Load.Unreadable || _set == null) { Log("not saved: base-areas.json did not read (not written over)"); return; }
        string dir = Dir(_world);
        string mapPath = judged != null ? Path.Combine(dir, rec.InputFile) : null, mapText = judged != null ? AreaInput.Write(judged) : null;
        var next = (mapPath, mapText, Path.Combine(dir, AIBaseAreaSet.FileName), _set.Write(), _saveGen);
        if (_save != null && !_save.IsCompleted) { _saveNext = next; return; }
        StartSave(next);
    }
    // after (C5b, leaving the world): a writing still going — this one waits for it on the worker thread
    static void StartSave((string mapPath, string mapText, string setPath, string setText, int gen) s, Task<bool> after = null)
    {
        if (s.gen != _saveGen) { Log("save dropped: asked before a reload"); return; }
        var io = Files(); long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _save = Task.Run(() =>
        {
            if (after != null) { try { after.Wait(); } catch { } }
            bool ok = s.mapPath == null || AIBaseAreaStore.SaveText(s.mapPath, s.mapText, io);
            return ok && AIBaseAreaStore.SaveText(s.setPath, s.setText, io);
        });
        Log($"saving {s.setPath}{(s.mapPath != null ? " (the map file " + Path.GetFileName(s.mapPath) + " first)" : "")}");
    }
    static void PumpSave()
    {
        if (_save == null || !_save.IsCompleted) return;
        if (_save.IsFaulted || !_save.Result) AIPlayerSpikeMod.LogError("basearea: base-areas.json not saved", _save.Exception);
        _save = null;
        if (_saveNext.HasValue) { var n = _saveNext.Value; _saveNext = null; StartSave(n); }
    }

    // ------------------------------------------------------------------ the shared range (8.3; every member reads it)

    static (int x, int y) BasePoint() { var mb = AIBase.WorldBase(); return mb.set ? (mb.x, mb.y) : (0, 0); }
    /// <summary>The base's range, or null (no record, the record of another base point: stale — the radius rule then).</summary>
    public static AreaRange Range(string baseId) => _shareRead ? null : RangeOf(baseId);   // C8: not from a file read for the shared side alone
    /// <summary>The main base's range in use, its tiles (every word of the range's size counts this one).</summary>
    static int TilesNow() => RangeOf(Main)?.Inside.Count ?? 0;
    static AreaRange RangeOf(string baseId)
    {
        if (_set == null) return null;
        var rec = _set.Find(baseId ?? Main);
        if (rec == null) return null;
        var p = BasePoint();
        if (rec.Id == Main && (rec.X != p.x || rec.Y != p.y)) return null;
        if (!_ranges.TryGetValue(rec.Id, out var r)) _ranges[rec.Id] = r = rec.ToRange();
        return r;
    }
    /// <summary>null: no range (the radius rule); true: inside, edge or moat (해자, 사용자 결정 2026-11-15); false: outside them (the window's outside too).</summary>
    public static bool? Covers(string baseId, int x, int y) { var r = Range(baseId); return r == null ? (bool?)null : AIBaseAreaRules.Covers(r, MoatOf(Live(baseId), r), x, y); }
    // 기지범위-판정-통일 (2026-11-26): CoverTest · CoversAny · Known (the range read for 'a tile in a base' outside the shared judgement) are
    // gone — the crossfill's base test asks AIShareBases.IndexAt (the same range with its moat, AIBaseArea.ShareArea); no other caller
    /// <summary>The moat tiles of a base's range now (해자; 0: none, no range, no judged map).</summary>
    public static int MoatTiles(string baseId) { var r = Range(baseId); return r == null ? 0 : MoatOf(Live(baseId), r)?.Tiles.Count ?? 0; }
    // 해자 (사용자 결정 2026-11-15): Core AIBaseAreaRules.Moat on the range and its judged map (the host's drop kept out), counted again
    // only when Rev, the range or the map changed; no judged map (not made again yet, its file gone or of another hash): no moat
    static AreaMoat MoatOf(AreaRecord rec, AreaRange r)
    {
        if (rec == null || r == null || r.IsDisk) return null;   // 기지범위 v2 (5장): the disk has no moat
        _maps.TryGetValue(rec.Id, out var m);
        if (_moats.TryGetValue(rec.Id, out var c) && c.rev == Rev && c.r == r && c.m == m) return c.moat;
        var moat = AIBaseAreaRules.Moat(r, m?.Input, AIBaseAreaRules.Dropped(m, rec.Pins));
        if (c.moat == null || c.moat.Tiles.Count != moat.Tiles.Count || c.moat.Pieces != moat.Pieces || (c.m == null) != (m == null))
            Log($"moat {rec.Id}: {moat.Tiles.Count} tile(s) in {moat.Pieces} piece(s) (band water {moat.Band}, small pieces {moat.Small}){(m == null ? MoatNoMap(rec.Id) : "")} rev={Rev}");
        _moats[rec.Id] = (Rev, r, m, moat);
        return moat;
    }
    // 검수 L3: the moat log's words for no judged map — not made again yet (the worker thread building it), or none until the next
    // judgement (its file gone or of another hash: T1 does not judge again for that alone)
    static string MoatNoMap(string id) => _mapWhy.TryGetValue(id, out var why) ? $" — no judged map ({why}): no moat until the next judgement" : " — the judged map not made again yet";
    // Frame: every base's moat counted once a change (the log line tells it; the readers then find it counted)
    static void Moats()
    {
        if (_set == null) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var rec in _set.Bases) { var r = Range(rec.Id); if (r != null) MoatOf(rec, r); }
        AIFrameProf.Add("basearea.moat", MsSince(t0));
    }
    static double MsSince(long t0) => (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    public static bool IsInside(string baseId, int x, int y) => Range(baseId)?.IsInside(x, y) ?? false;
    public static bool IsEdge(string baseId, int x, int y) => Range(baseId)?.IsEdge(x, y) ?? false;
    /// <summary>True when tile lies inside or on the outer wall of any non-disk judged base range.</summary>
    public static bool IsProtectedGatherWall(int2 tile)
    {
        if (_set != null)
            foreach (var rec in _set.Bases)
                if (AIBaseAreaRules.IsProtectedGatherWall(Range(rec.Id), tile.x, tile.y)) return true;
        var share = ShareRangeNow();
        return share.HasValue && AIBaseAreaRules.IsProtectedGatherWall(share.Value.r, tile.x, tile.y);
    }
    /// <summary>The zone id at (x, y) of the judged map made again (null: no map, its hash not the record's, no zone there).</summary>
    public static string ZoneAt(string baseId, int x, int y) => Range(baseId) != null && _maps.TryGetValue(baseId ?? Main, out var m) ? m.ZoneAt(x, y)?.id : null;
    // 기지 설계 ②단계 N7 (확인2 · 꼭 N1): called right before this base's questions open (Ask only; the test command's OpenAsks does
    // not pass here) — the base design closes its open move question (yielded); and whether a question of the base is open now
    public static Action<string> BeforeAreaAsk;
    public static bool AskOpen(string baseId) { try { return Live(baseId)?.Asks.Exists(q => q.Open) == true; } catch { return false; } }
    // the record Range reads (null: none, or the main base's of another base point)
    static AreaRecord Live(string baseId)
    {
        var rec = _set?.Find(baseId ?? Main);
        if (rec == null) return null;
        var p = BasePoint();
        return rec.Id == Main && (rec.X != p.x || rec.Y != p.y) ? null : rec;
    }

    // ------------------------------------------------------------------ the dug tiles (6.6) and the edge fill's exception (6.7) — C5b

    /// <summary>
    /// 6.6 (the base design calls it as soon as a tile is dug, by "dig:&lt;job id&gt;"): the dug tiles joined into the base's pins
    /// (add_tiles, one group a by; the same tiles again change nothing) and into the shared range at once — the edge counted again
    /// round them by the live tiles, Rev up; the generation not (an answer on its way is not dropped: ApplyPins lays the tiles over
    /// it again). The file in a 5 s batch (at once: DigEnded, leaving the world). A base with no record (or the record of another
    /// base point) keeps them in memory until it has one. Tiles outside the judged window are kept and put in too (6.9).
    /// Returns whether a tile was new. Nothing with the switch off (the base design hands the dug tiles again at the next visit).
    /// </summary>
    public static bool PinTiles(string baseId, IList<(int y, int x0, int x1)> runs, string by)
    {
        if (!On) return false;                        // 스위치 꺼짐: nothing
        if (runs == null || runs.Count == 0 || string.IsNullOrEmpty(by)) return false;
        string w = AIPlayerSpikeMod.WorldId, id = baseId ?? Main;
        if (string.IsNullOrEmpty(w)) return false;
        var rec = _world == w ? Live(id) : null;
        if (rec != null) return Pin(rec, runs, by, "");
        if (_pendingWorld != w) { _pending.Clear(); _pendingWorld = w; }
        if (!_pending.TryGetValue(id, out var p)) _pending[id] = p = new AreaPins();
        bool n = p.PinTiles(runs, by, UnixSec);
        if (n) Log($"pin tiles {by}: kept for {id} until it has a record ({p.DugTiles().Count} tiles)");
        return n;
    }

    /// <summary>
    /// 기지 넓히기 1차 X3 (plan-6 3.3 '막은 뒤 S4'): the walls a widen seal placed (the pulls too) counted into the range's edge by the live tiles
    /// (Core AIBaseAreaRules.Reedge on a copy put in its place, Rev up, the file in the 5 s batch). Nothing with the switch off.
    /// </summary>
    public static void Reedge(string baseId, IList<(int x, int y)> tiles, string by)
    {
        if (!On || _world == null || tiles == null || tiles.Count == 0) return;
        var rec = Live(baseId ?? Main);
        var r = rec != null ? Range(rec.Id) : null;
        var tr = _server != null && _server.IsCreated ? new AITileReader(_server) : null;
        if (r == null || tr == null || !tr.Ok) return;
        r = r.Copy(); _ranges[rec.Id] = r;
        int n = AIBaseAreaRules.Reedge(r, tiles, (x, y) => AIBaseAreaRead.LiveCode(tr, x, y));
        rec.Edge.Clear(); rec.Edge.AddRange(r.Edge); rec.Doors.Clear(); rec.Doors.AddRange(r.Doors);
        Rev++;
        if (_pinSaveAt < 0) _pinSaveAt = Time.realtimeSinceStartup + PinSaveSec;
        Log($"reedge {by}: {tiles.Count} tile(s) walled, edge={n} rev={Rev}");
    }

    /// <summary>6.6: a dig job ended (done · stopped) — the dug tiles' file written at once. (C7: the wider rejudgement looks here too, digEnded.)</summary>
    public static void DigEnded(string baseId, string by)
    {
        if (!On || _world == null) return;
        if (_pinSaveAt >= 0) { _pinSaveAt = -1; Save(null, null); }
        Log($"dig ended {by} ({baseId ?? Main})");
        WiderLook(Live(baseId ?? Main), true);         // C7 (6.9): once a dig job ends
    }

    // the kept dug tiles of a base that has a record now (entered, read, judged, the test command's set / fallback)
    static void AttachPending()
    {
        if (_world == null || _set == null || _pendingWorld != _world) return;
        List<string> done = null;
        foreach (var kv in _pending)
        {
            var rec = Live(kv.Key);
            if (rec == null) continue;
            foreach (var g in kv.Value.AddTiles) Pin(rec, g.Runs, g.By, " (kept)");
            (done ?? (done = new List<string>())).Add(kv.Key);
        }
        if (done != null) foreach (var id in done) _pending.Remove(id);
    }

    static bool Pin(AreaRecord rec, IList<(int y, int x0, int x1)> runs, string by, string how)
    {
        var had = rec.Pins.DugTiles();
        if (!rec.Pins.PinTiles(runs, by, UnixSec)) return false;
        // the host's drop wins (6.6 4): a dug tile on a drop tile or in a dropped zone (검수 L2: of the judged map, when made again)
        // is kept in add_tiles, not put in the range
        var dropped = AIBaseAreaRules.Dropped(_maps.TryGetValue(rec.Id, out var jm) ? jm : null, rec.Pins);
        var add = new List<(int x, int y)>();
        foreach (var t in AreaTileRuns.Tiles(runs)) if (!had.Contains(t) && !dropped(t.x, t.y)) add.Add(t);
        var r = Range(rec.Id);
        int n = 0;
        if (r != null && add.Count > 0 && rec.IsEmpty)
        {
            // 기지범위 v2 (M3): an empty record keeps no inside — the range made again: the disk with the dug tiles on it
            _ranges[rec.Id] = r = rec.ToRange(); n = add.Count;
        }
        else if (r != null && add.Count > 0)
        {
            var tr = _server != null && _server.IsCreated ? new AITileReader(_server) : null;
            r = r.Copy(); _ranges[rec.Id] = r;         // C8 검수 M2: widened on a copy, put in its place — the range another thread holds (ShareSnap) is not changed under it
            // a grow round's doors (_growDoors) read as doors: the live tile read does not see a door object
            n = AIBaseAreaRules.AddLive(r, AreaTileRuns.Of(add), tr != null && tr.Ok ? (x, y) => (_growDoors != null && _growDoors.Contains((x, y)) ? 'D' : AIBaseAreaRead.LiveCode(tr, x, y)) : (Func<int, int, char>)((x, y) => '#'));
            rec.SetInside(r.Inside); rec.Edge.Clear(); rec.Edge.AddRange(r.Edge); rec.Doors.Clear(); rec.Doors.AddRange(r.Doors);
        }
        Rev++;
        if (_pinSaveAt < 0) _pinSaveAt = Time.realtimeSinceStartup + PinSaveSec;
        WiderLook(rec, false);                         // C7 (6.9): the reach of the window counted from now (ReachSince)
        Log($"pin tiles {by}{how}: +{n} inside={r?.Inside.Count ?? 0} edge={r?.Edge.Count ?? 0} dug={rec.Pins.DugTiles().Count} rev={Rev}");
        return true;
    }

    // C5b (6.6, a judgement applied): the codes ApplyPins counts the edge with when there are dug tiles — the judged map's, but the
    // dug tiles and their 4 neighbours live (one outside the judged window has no map code); a door of the map stays a door.
    // null (no dug tile, no server): the map's, as before.
    static Func<int, int, char> DugCodes(AreaPins pins, AreaMap m)
    {
        if (pins == null || pins.AddTiles.Count == 0 || m == null || _server == null || !_server.IsCreated) return null;
        var tr = new AITileReader(_server);
        if (!tr.Ok) return null;
        var near = new HashSet<(int x, int y)>();
        foreach (var t in pins.DugTiles()) { near.Add(t); near.Add((t.x + 1, t.y)); near.Add((t.x - 1, t.y)); near.Add((t.x, t.y + 1)); near.Add((t.x, t.y - 1)); }
        var a = m.Input;
        return (x, y) => { char c = a.At(x, y); return near.Contains((x, y)) && c != 'D' ? AIBaseAreaRead.LiveCode(tr, x, y) : c; };
    }

    // ------------------------------------------------------------------ the range grown at once over dug tiles (Core AIBaseAreaGrow)

    // the people near the base listed once a second for the tile hit watch (HumanTileHitObservationSystem): in the enclosure's box or
    // GrowHumansPad tiles round it
    const float GrowHumansSec = 1f; const int GrowHumansPad = 2;
    static World _growWorld;                           // the server world the tile hit watch was looked for in
    static float _growHumansAt = -1f;
    static string _growWhy = "";                       // why the last frame could not run a round (null: it could) — logged when it changes
    static HashSet<(int x, int y)> _growDoors;         // a round's door tiles (Pin reads them as 'D'); null outside a round

    // the marks waiting (AIBaseAreaGrowMarks: a person's hit seen on the server, a member's mined wall) counted on the judged map once
    // WaitSec after the first one: the pieces that touch the range and nothing else open put in (Pin, by "grow"), the marks still
    // closed put back once. Cannot run (AIBaseAreaGrow.Unusable): the marks dropped, the people's list emptied.
    static void GrowFrame(World server, float now)
    {
        var rec = Live(Main);
        AreaMap m = rec != null && _maps.TryGetValue(rec.Id, out var jm) ? jm : null;
        string why = AIBaseAreaGrow.Unusable(GrowOn, _set?.Stopped != null, rec, m);
        if (why != _growWhy) { Log(why == null ? "grow on" : $"grow off: {why} (marks dropped meanwhile)"); _growWhy = why; }
        if (why != null)
        {
            if (AIBaseAreaGrowMarks.Count > 0) AIBaseAreaGrowMarks.Clear();
            HumanTileHitObservationSystem.Humans.Clear();
            return;
        }
        GrowWatch(server, m, now);
        if (AIBaseAreaGrowMarks.Due(now)) GrowRound(server, rec, m, now);
    }

    // the tile hit watch added to this server world once (the world changed: looked for again), and the people near the base listed
    static void GrowWatch(World server, AreaMap m, float now)
    {
        if (_growWorld != server)
        {
            _growWorld = server; HumanTileHitObservationSystem.Broken = false; HumanTileHitObservationSystem.HitLogged = 0;
            try
            {
                if (server.GetExistingSystemManaged<HumanTileHitObservationSystem>() == null)
                {
                    var watch = server.GetOrCreateSystemManaged<HumanTileHitObservationSystem>();
                    var simulation = server.GetOrCreateSystemManaged<Unity.NetCode.PredictedSimulationSystemGroup>();
                    simulation.AddSystemToUpdateList(watch);
                    simulation.SortSystems();
                    Log("grow: the tile hit watch added to the server world");
                }
            }
            catch (Exception e) { HumanTileHitObservationSystem.Broken = true; AIPlayerSpikeMod.LogError("basearea grow: tile hit watch not added", e); }
        }
        if (_growHumansAt >= 0f && now - _growHumansAt < GrowHumansSec) return;
        _growHumansAt = now;
        var humans = HumanTileHitObservationSystem.Humans; humans.Clear();
        var e0 = m.Encl; var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var players = q.ToEntityArray(Allocator.Temp))
            foreach (var p in players)
            {
                if (AIPlayerSpikeMod.IsAiPlayer(p)) continue;
                int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(p).Position);
                if (t.x < e0.X0 - GrowHumansPad || t.x > e0.X1 + GrowHumansPad || t.y < e0.Y0 - GrowHumansPad || t.y > e0.Y1 + GrowHumansPad) continue;
                humans.Add(p);
            }
        HumanTileHitObservationSystem.HumansAt = now;
    }

    // one round: the doors of the enclosure's box laid as big as the judged read lays them, the pieces counted (the live tiles, the
    // doors 'D'; a drop and an open dig job's tile never taken), put in with Pin, the closed marks put back once, one log line
    static void GrowRound(World server, AreaRecord rec, AreaMap m, float now)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var batch = AIBaseAreaGrowMarks.Take();
        if (batch.Over > 0) Log($"grow: {batch.Over} mark(s) past {AIBaseAreaGrowMarks.Cap} dropped");
        if (!batch.Tiles.Exists(t => m.Input.In(t.x, t.y))) return;   // marks far from the base (a member mining away): nothing to count
        var r = Range(rec.Id);
        var tr = new AITileReader(server);
        if (r == null || !tr.Ok) { Log($"grow: {batch.Tiles.Count} mark(s) dropped — {(r == null ? "no range" : "no tile reader")}"); return; }
        var doors = new HashSet<(int x, int y)>();
        var dw = AIBaseAreaGrow.DoorWindow(m.Encl);
        if (dw.r >= 0)
            foreach (var kv in AIDoorFacts.InWindowLastByTile(server, new int2(dw.x, dw.y), dw.r))
            {
                var info = PugDatabase.GetObjectInfo(kv.Value.id, kv.Value.variation) ?? PugDatabase.GetObjectInfo(kv.Value.id, 0);
                if (info == null) { doors.Add((kv.Key.x, kv.Key.y)); continue; }
                AIBaseAreaGrow.DoorTiles(doors, kv.Key.x, kv.Key.y, info.prefabTileSize.x, info.prefabTileSize.y, info.prefabCornerOffset.x, info.prefabCornerOffset.y);
            }
        double msDoors = MsSince(t0); long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        var dropped = AIBaseAreaRules.Dropped(m, rec.Pins);
        var digs = AreaTileRuns.Tiles(OpenDigRuns(Main));
        var res = AIBaseAreaGrow.Count(r, m, batch.Tiles, (x, y) => doors.Contains((x, y)) ? 'D' : AIBaseAreaRead.LiveCode(tr, x, y), (x, y) => dropped(x, y) || digs.Contains((x, y)));
        double msCount = MsSince(t1); long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        int before = r.Inside.Count;
        if (res.Add.Count > 0)
        {
            _growDoors = doors;
            try { Pin(rec, AreaTileRuns.Of(res.Add), "grow", " (grow)"); }
            finally { _growDoors = null; }
        }
        var now2 = Range(rec.Id);
        double msPin = MsSince(t2);
        int requeued = AIBaseAreaGrowMarks.Requeue(res.Closed, now);
        double ms = MsSince(t0);
        Log($"grow {string.Join(",", batch.Bys)}: +{(now2?.Inside.Count ?? before) - before} seeds={res.Seeds} requeued={requeued} comps={res.Pieces} rejected={res.Rejected.Count} ring={res.Ring} doors={doors.Count} inside={now2?.Inside.Count ?? 0} edge={now2?.Edge.Count ?? 0} rev={Rev} ms={AIFmt.F(ms, 2)} doors={AIFmt.F(msDoors, 2)} bfs={AIFmt.F(msCount, 2)} pin={AIFmt.F(msPin, 2)}");
        foreach (var rj in res.Rejected) Log($"grow rejected {rj} — not put in (the watch may judge it)");
        AIFrameProf.Add("basearea.grow", ms);
    }

    // the record's dug tiles (its pins: grow · dig) in the read's window put on the input before its map is built — game thread (the
    // worker that builds the map, and the map file read again later, never read rec.Pins)
    static void PinnedInto(AreaInput a, AreaRecord rec)
    {
        if (a == null || rec?.Pins == null || rec.Pins.AddTiles.Count == 0) return;
        foreach (var t in rec.Pins.DugTiles()) if (a.In(t.x, t.y)) a.pinned.Add(t);
    }

    // entering or leaving a world: the marks, the people's list, the watch's state
    static void GrowReset()
    {
        AIBaseAreaGrowMarks.Clear();
        HumanTileHitObservationSystem.Humans.Clear(); HumanTileHitObservationSystem.HumansAt = -1f; HumanTileHitObservationSystem.Broken = false;
        _growWorld = null; _growHumansAt = -1f; _growWhy = ""; _growDoors = null;
    }

    /// <summary>6.7 · 10장 a (C7's watch): the open dig jobs' tiles (todo · dug of the 'doing' ones) of a base as row runs — the OpenDigs hook; none when it is null.</summary>
    public static List<(int y, int x0, int x1)> OpenDigRuns(string baseId)
    {
        var f = OpenDigs;
        if (f == null) return new List<(int y, int x0, int x1)>();
        try { return AIBaseAreaWatch.OpenRuns(f(baseId ?? Main)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: OpenDigs failed", e); return new List<(int y, int x0, int x1)>(); }
    }

    /// <summary>S4 DugRuns (6.7 2): the base design's dug runs of a base (every job, any state) — the DugRuns hook; none when it is null.</summary>
    public static List<(int y, int x0, int x1)> PlanDugRuns(string baseId)
    {
        var f = DugRuns;
        if (f == null) return new List<(int y, int x0, int x1)>();
        try { var l = f(baseId ?? Main); return l != null ? new List<(int y, int x0, int x1)>(l) : new List<(int y, int x0, int x1)>(); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: DugRuns failed", e); return new List<(int y, int x0, int x1)>(); }
    }

    // FillExempt's tiles of the main base, made once a frame — null: nothing to leave out (the hooks null or no open job and no dug
    // run, and no dug tile: the edge lines as before). The add_tiles only with the switch on (the record of the base point now); the
    // hooks' parts (OpenDigs: the tiles and 8 neighbours; DugRuns: the dug tiles themselves only, 6.7 2) without it.
    static HashSet<(int x, int y)> ExemptNow()
    {
        int f = Time.frameCount;
        if (f == _exemptFrame) return _exempt;
        _exemptFrame = f; _exempt = null;
        var runs = OpenDigRuns(Main);
        var dug = PlanDugRuns(Main);
        var rec = On && _world != null && _world == AIPlayerSpikeMod.WorldId ? Live(Main) : null;
        if (rec != null && rec.Pins.AddTiles.Count == 0) rec = null;
        if (runs.Count > 0 || dug.Count > 0 || rec != null) _exempt = AIBaseAreaWatch.Exempt(rec, runs, dug);
        return _exempt;
    }

    /// <summary>
    /// 6.7: a tile the edge fill leaves alone — (1) an open ('doing') dig job's tile (todo · dug) or one of its 8 neighbours; (2) a dug
    /// tile itself (add_tiles; the base design's DugRuns, any job state, with the switch off too), also after its job ended (the
    /// member's own edge plan may run through it; its neighbours are walls to keep as before).
    /// </summary>
    public static bool FillExempt(int2 t) { var s = ExemptNow(); return s != null && s.Contains((t.x, t.y)); }

    /// <summary>
    /// 6.7, the edge fill's lines (AIEdge.Candidates, AIEdge.Guard GuardCandidates): the FillExempt tiles taken out of a batch. True:
    /// none is left — the line is not made (EDGE gap … is a dig tile — not filled, once a tile a world).
    /// </summary>
    public static bool DigTilesOut(EdgeBatch b)
    {
        var s = ExemptNow();
        if (s == null || b == null || b.tiles.Count == 0) return false;
        var first = b.tiles[0]; int n = b.tiles.Count;
        bool none = AIBaseAreaWatch.FillOut(b, s);
        if (none) { if (_exemptLogged.Add(first)) AIPlayerSpikeMod.Log($"EDGE gap ({first.x},{first.y}) is a dig tile — not filled"); }
        else if (b.tiles.Count != n && _exemptLogged.Add(first)) AIPlayerSpikeMod.Log($"EDGE gap ({first.x},{first.y}): {n - b.tiles.Count} dig tile(s) left out, {b.tiles.Count} to fill");
        return none;
    }

    // ------------------------------------------------------------------ triggers (3장)

    // T1: entering the world — no record, another base point, a stand-in record (검수 M4). 기지설계 review-b8a-fix 꼭 1: the record of
    // another point (the base moved while the switch was off, or before this world was entered) is judged as T2 (AIBaseAreaFlow.FirstAs:
    // the host gap of 60 s, not the auto gap of 30 min; the old point's questions closed) — the same path as a move with the switch on
    static void First()
    {
        if (!AIBase.BasesLoaded(_world)) return;   // C5 검수 낮음 1: bases.json not read yet — WorldBase() would be the core; looked at again next frame
        _t1Done = true;
        var p = BasePoint(); var rec = _set.Find(Main);
        string why = AIBaseAreaFlow.FirstWhy(rec, p.x, p.y);
        if (why == null) { Log($"T1 not needed: the {rec.Source} record of ({p.x},{p.y}) stands"); return; }
        // the host stopped the recognition: only a record of an older prompt rev, or one whose drop pins hold the base point, is judged
        // once (quietly); another point, no record, a stand-in stay as they are (the host's '/ai base 범위 다시' judges once)
        bool oldRev = rec != null && rec.Source == "llm" && rec.X == p.x && rec.Y == p.y && (rec.PromptRev < AIBaseAreaMap.PromptRev || AIBaseAreaFlow.CoreDropped(rec));
        if (!AIBaseAreaStop.Judges(_set.Stopped, JudgeWhy.First, oldRev)) { Log($"T1 not judged: the recognition is stopped ({why})"); return; }
        if (AIBaseAreaFlow.FirstAs(rec, p.x, p.y) == JudgeWhy.Moved) { Log($"T1 why: {why} → T2"); JudgeMoved(rec, p.x, p.y, true); return; }
        // judged once for its drop over the base point: marked now (a failed or stand-in judgement does not start it again)
        if (AIBaseAreaFlow.CoreDropped(rec)) { rec.CoreRedone = true; Save(rec, null); }
        _flow.Trigger(Kind, Main, p.x, p.y, JudgeWhy.First, NowMs);   // 기지범위 v2 (M8): every judgement starts from 20
        Log($"T1 why: {why}");
    }

    /// <summary>
    /// T2 (AIBase.ChangeWorldBase, the main base moved — back to the core too): the generation up and the questions of the old
    /// base closed (base_moved), then judged anew at the new point. Nothing with the switch off.
    /// </summary>
    public static void BaseMoved(int x, int y)
    {
        // 기지설계 review-b8a-fix: T1 looked at again once the switch is on (First: another point → T2); the old base's kept dug tiles
        // dropped as with the switch on (impl-s4-low: else AttachPending would put them in the new point's record once judged)
        // review-t1low M2: a base_area job left from a move with the switch on (A → B) ended too — else, back at the record's point A,
        // First finds nothing to judge and that job's answer puts B's record over A's (TestOnlyMoved bumps every kind instead)
        if (!On) { _t1Done = false; _pending.Clear(); if (!_used && _flow != null) _flow.Bump(Kind.Name, Main, "base moved (switch off)"); TestOnlyMoved(x, y); return; }
        _pending.Clear();                            // C5b: the old base's dug tiles that had no record (its dig jobs stop, 기지 설계 6A.6)
        if (_flow == null || _set == null) return;   // the world not entered yet: T1 judges it on entering
        if (AIBaseAreaStop.Judges(_set.Stopped, JudgeWhy.Moved)) JudgeMoved(_set.Find(Main), x, y);
        else MovedStopped(x, y);
        _t1Done = true;                              // the T2 stands for a T1 not looked at yet (First would judge the old record's point again)
    }

    // T2's judgement (BaseMoved; First when the record is of another point): the old point's questions closed (base_moved), judged anew
    // at (x,y) (the generation up), the readers' cache key up
    // first (review-t1low L1): First's T2 bumps base_area only — the base design may already be at the new point (it ran while this was off)
    static void JudgeMoved(AreaRecord rec, int x, int y, bool first = false)
    {
        if (rec != null && AIBaseAreaAsk.Close(rec, AIBaseAreaAsk.StMoved) > 0) Save(rec, null);
        _notice = null; _redo = null;                // the old point's notice and redo go with it
        _flow.Trigger(Kind, Main, x, y, JudgeWhy.Moved, NowMs, ownKind: first);
        Rev++;
    }

    // the recognition stopped: the old point's questions closed, the generation up, no judgement — the new point keeps the record of that
    // point if there is one (back to it), else has no range until the host's '/ai base 범위 다시'
    static void MovedStopped(int x, int y)
    {
        var old = _set.Find(Main);
        if (old != null && AIBaseAreaAsk.Close(old, AIBaseAreaAsk.StMoved) > 0) Save(old, null);
        _flow.Bump(Kind.Name, Main, "base moved (recognition stopped)"); Rev++;
        _notice = null; _redo = null;
        Log(AIBaseAreaStop.MovedLine(x, y, old != null && old.X == x && old.Y == y ? RangeOf(Main)?.Inside.Count ?? -1 : -1));
    }

    // C5 검수 낮음 4 (HEAD 결정): a world where only the test commands ran (the switch off: basearea.off) — the move is recorded (the generation up,
    // so an answer of the old point is dropped late), no new judgement, no questions closed
    static void TestOnlyMoved(int x, int y)
    {
        if (!_used || _flow == null) return;
        _flow.Bump(null, Main, "base moved (test only)");
        Log($"base moved to ({x},{y}) in a test-only world: generation up, not judged (basearea.off)");
    }

    // ------------------------------------------------------------------ driving the runner

    static void Drive(World server)
    {
        long now = NowMs;
        if (_req != null && _req.isDone) Replied(now);
        if (_build != null && _build.IsCompleted)
        {
            var job = _buildJob; var t = _build; _build = null; _buildJob = null;
            // C5 검수 2차 낮음 1: a map that did not build is a lasting why — looked at again 30 s later (Unread), not read again at once
            if (t.IsFaulted) { AIPlayerSpikeMod.LogError("basearea: map not built", t.Exception); _flow.Unread(job, now, "map not built", JudgeFlow.UnreadLongMs); }
            else
            {
                if (t.Result.Payload is AreaMap bm && !string.IsNullOrEmpty(t.Result.Text)) { if (_mapText.Count > 8) _mapText.Clear(); _mapText[bm] = t.Result.Text; }
                _flow.MapRead(job, t.Result, now);
            }
        }
        AIBasePlan.Pump(_flow, now);                   // 기지 설계 B8a: base_plan · farm_plan — its reply (Replied), its map built (MapRead); nothing when none goes
        PreLook(server, now);
        for (int i = 0; i < ActsAFrame; i++)
        {
            var d = _flow.Tick(now, () => AIBaseStockReader.Circles(server));
            if (d.Act == JudgeAct.None) break;
            if (d.Job.Kind != Kind) { if (AIBasePlan.Act(server, _flow, d, now)) break; continue; }   // 기지 설계 B8a (6.8): the base design's kinds (true: a read started — one read start a frame, any kind)
            if (d.Act == JudgeAct.Read) { StartRead(server, d.Job, now); break; }   // C5 검수 H1: one read start a frame
            else if (d.Act == JudgeAct.Send) Send(d);
            else Apply(d);
        }
    }

    // the KeepAreaLoadedCD circles: AIBaseStockReader.Circles, the one function (C8 + basestock, 2026-11-16: this file's copy gone)

    // the main base's windows kept loaded, looked at once a second in a hold of their own (JudgeFlow.PreHeld): r 20 · 40 · 64 (the
    // rectangle in one circle, else tile by tile), 96 · 128 only when the record's r is 64 or more (the rectangle in one circle only —
    // the tile by tile look is too dear there); the Start ring (the base range's staged read) and the Immediate ring (the base design,
    // the farm). A window that widens or a base_plan read after a base_area one then reads at once when it was held for 3 s already
    static readonly LoadHold _preHold = new LoadHold();
    static long _preAt = -1;
    static readonly int[] PreSteps = { 20, 40, AIBaseAreaMap.Radius, AIBaseAreaMap.WideRadius, AIBaseAreaMap.AreaMaxR };
    static string PreKey(bool start, int x, int y, int r) => (start ? "win:start:" : "win:imm:") + x + "," + y + ":r" + r;
    static void PreLook(World server, long now)
    {
        if (_preAt >= 0 && now - _preAt < JudgeFlow.LookMs && now >= _preAt) return;
        _preAt = now;
        var p = BasePoint(); var rec = Live(Main);
        var cs = AIBaseStockReader.Circles(server);
        foreach (int r in PreSteps)
        {
            bool big = r > AIBaseAreaMap.Radius;
            if (big && (rec == null || rec.R < AIBaseAreaMap.Radius)) continue;
            int x0 = p.x - r, y0 = p.y - r, x1 = p.x + r, y1 = p.y + r;
            bool start = AILoadArea.RectInOne(cs, x0, y0, x1, y1, LoadRing.Start) || !big && AILoadArea.RectIn(cs, x0, y0, x1, y1, LoadRing.Start);
            bool imm = AILoadArea.RectInOne(cs, x0, y0, x1, y1, LoadRing.Immediate) || !big && AILoadArea.RectIn(cs, x0, y0, x1, y1, LoadRing.Immediate);
            _preHold.Note(PreKey(true, p.x, p.y, r), start, now);
            _preHold.Note(PreKey(false, p.x, p.y, r), imm, now);
        }
    }
    static bool PreHeld(bool start, string baseId, int x, int y, int r, long now)
    {
        if ((baseId ?? Main) != Main) return false;
        var p = BasePoint();
        return x == p.x && y == p.y && _preHold.Held(PreKey(start, x, y, r), now);
    }

    /// <summary>
    /// The entity a read takes its recipe catalogue (and the base design its hoe table) from, outside every character scope: the
    /// host's player (alive, placed, with its hand recipes), else the first joined member's server player; readerId "host" or the member's id. Entity.Null
    /// (readerId ""): neither — the read waits UnreadMs and looks again.
    /// </summary>
    internal static Entity ReadPlayer(World server, out string readerId)
    {
        readerId = "";
        if (server == null || !server.IsCreated) return Entity.Null;
        var em = server.EntityManager;
        Entity h = AIBody.HostEntity(server);
        if (h != Entity.Null && em.Exists(h) && em.HasComponent<LocalTransform>(h) && em.HasBuffer<CanCraftObjectsBuffer>(h)) { readerId = "host"; return h; }
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p != Entity.Null && em.Exists(p)) { readerId = a.Id; return p; }
        }
        return Entity.Null;
    }
    public const string NoReader = "읽을 플레이어 엔티티 없음";
    /// <summary>The door tiles the joined members hung (each one's own door memory put together) — the read tells them as owndoor.</summary>
    internal static HashSet<int2> JoinedDoors()
    {
        var s = new HashSet<int2>();
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            using (AIAgent.Enter(a)) foreach (var t in AIEdge.OwnDoorTiles) s.Add(t);
        }
        return s;
    }

    // 5장: the read starts at once, with the host's entity (ReadPlayer) — no member needs to be in the world; the read stops or cannot
    // start (a dump going on, no player entity) → back to waiting (MapRead null, C4 검수 M1 · 낮음 3)
    static void StartRead(World server, JudgeJob job, long now)
    {
        var player = ReadPlayer(server, out string reader);
        if (player == Entity.Null) { _flow.Unread(job, now, NoReader, JudgeFlow.UnreadMs); return; }
        string why;
        _readJob = job; _readBy = reader;              // C6: the reading member asks the host (9.2) — "host": the speaker is chosen when it speaks
        bool ok = AIBaseAreaRead.Read(server, player, reader, JoinedDoors(), job.BaseId, job.X, job.Y, job.R, (a, rj) => ReadDone(job, a), out why, mask: true);   // 기지범위 v2 (B2): past the Start circles '?'
        if (!ok) _flow.Unread(job, NowMs, why, why.Contains("칸 종류 표") ? JudgeFlow.UnreadLongMs : JudgeFlow.UnreadMs);   // C5 검수 H1: looked at again later, not at once
    }

    // the window read (game thread): the map built on a worker thread (Core only, the input does not change), handed on next frames
    static void ReadDone(JudgeJob job, AreaInput a)
    {
        if (_flow == null) return;
        if (a == null) { _flow.Unread(job, NowMs, "the read stopped"); return; }
        var rec = _set?.Find(job.BaseId);
        int prev = rec != null && rec.X == job.X && rec.Y == job.Y && _objects.TryGetValue(job.BaseId, out var o) && o.r == a.Radius && o.unl == a.unloaded ? o.n : -1;   // C4 검수 L1: the same point only; 검수 v2 중요 5: the same r and the same tiles not seen only (every judgement starts at 20; a masked read is not the whole window)
        // an automatic judgement (T1 · T2 · T3, not a test, no host note) lets the code decide when no trace is linked
        bool local = AIBaseAreaFlow.LocalWhyOk(job.Why) && job.Only == null && AIBaseAreaAsk.NotesFor(rec).Count == 0;
        if (rec != null && rec.X == job.X && rec.Y == job.Y) PinnedInto(a, rec);   // here, on the game thread, before the worker builds the map
        _buildJob = job;
        _build = Task.Run(() =>
        {
            var m = AIBaseAreaMap.Build(a, AIBaseAreaMap.MapVer);   // 가상 벽 + 가둠 벽 (지도 판 3)
            var jm = AIBaseAreaFlow.MapOf(a, m, prev, local);
            jm.Text = m != null ? AIBaseAreaMap.MapText(m) : "";   // C5 검수 낮음 2: the map text (3만~6만 자) made here once, not at each send
            return jm;
        });
    }

    // 6.1: POST /v1/judge — the prompt with the notes of NotesFor (the newest 6 · 120 · 600, 검수 H1) and the same notes as host_notes
    static void Send(JudgeDo d)
    {
        var m = d.Send.Map as AreaMap;
        var notes = AIBaseAreaAsk.NotesFor(_set?.Find(d.Send.BaseId));
        // the prompt = Brief (the notes) + "\n" + the map text built on the worker thread — the bytes of AIBaseAreaMap.Prompt(m, notes)
        string prompt = _mapText.TryGetValue(m, out var mt) ? AIBaseAreaMap.Brief(m.Input.n, notes) + "\n" + mt : AIBaseAreaMap.Prompt(m, notes);
        string body = AIBaseAreaFlow.Body(d.Send, _world, prompt, notes);
        _req = new UnityWebRequest(AIPlanner.BridgeUrl + "/v1/judge", "POST");
        _req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
        _req.downloadHandler = new DownloadHandlerBuffer();
        _req.SetRequestHeader("Content-Type", "application/json");
        _req.timeout = 160;                            // the bridge's 150 s and more (impl-s3 2장)
        _req.SendWebRequest();
        _reqSend = d.Send; _reqAt = NowMs;
        Log($"send #{d.Send.Seq} chars={body.Length} notes={notes.Count}");
    }

    static void Replied(long now)
    {
        var req = _req; var s = _reqSend; _req = null; _reqSend = null;
        string text = req.downloadHandler != null ? req.downloadHandler.text : "";
        var result = req.result; long code = req.responseCode; string err = req.error;
        req.Dispose();
        bool noConnection = result == UnityWebRequest.Result.ConnectionError && code == 0;
        bool timedOut = noConnection && (err ?? "").IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0;
        var reply = noConnection ? new JudgeReply { Http = 0, TimedOut = timedOut, Detail = err ?? "" } : JudgeReply.Of((int)code, text, false);
        Log($"reply #{s?.Seq} ms={now - _reqAt} http={(noConnection ? 0 : code)}{(noConnection ? " (" + err + ")" : "")}");
        _flow.Replied(s, reply, now);
    }

    // Accept · StandIn (6.3 · 6.4): checked to be of the generation now right before the record changes (C1 검수 M2)
    static void Apply(JudgeDo d)
    {
        bool redo = RedoSays(d.Job);                   // this judgement says an area_redo's result
        if (!_flow.Current(d)) { if (redo) RedoDropped("the generation went up"); Log($"{d.Act} #{d.Job?.Id} dropped: the generation went up since"); return; }
        var m = d.Map as AreaMap;
        if (m == null || _set == null) return;
        string id = d.Job.BaseId;
        var prev = _set.Find(id);
        var pins = prev != null && prev.X == m.Input.baseX && prev.Y == m.Input.baseY ? prev.Pins : null;
        // read before the pins change below: a quiet judgement again, and the range before it
        bool quiet = d.Act == JudgeAct.Accept && AIBaseAreaRecheck.Quiet(prev, d.Job.Why, m.Input.baseX, m.Input.baseY);
        bool coreRoom = quiet && AIBaseAreaRecheck.BaseDropped(prev) && AIBaseAreaMap.AlwaysBase(m) != null;   // read before the core room leaves the drop pins below; a map with no such room keeps the quiet head
        var before = quiet || redo ? prev?.ToRange() : null;
        var warnings = new List<string>();
        AreaRange range; AreaVerdict v = null; string source; bool emptyCore = false;
        if (d.Act == JudgeAct.Accept)
        {
            v = d.Verdict as AreaVerdict;
            if (v == null) return;
            // no zone chosen: the core room (the base point's zone of the enclosure, map version 3), else the disk of 20 round the base point
            // (its edge by the judged map); the pins laid over it, a range they leave with no tile: the disk of 20
            range = AIBaseAreaRules.Accepted(m, v, pins, warnings, DugCodes(pins, m), out emptyCore);
            source = "llm";
        }
        else
        {
            // a stand-in says no redo result: the last failure drops it; a first failure keeps it for the try again (the same number)
            if (redo && d.Final) RedoDropped("the last failure");
            redo = false;
            var use = AIBaseAreaFlow.StandIn(prev, m, out range, out string why);
            Log($"fallback #{d.Job.Id} {(d.Final ? "final" : "meanwhile")} {use}: {why} ({d.Why})");
            if (use != AIBaseAreaFlow.StandInUse.Save) return;
            source = "fallback";
            range = AIBaseAreaRules.ApplyPins(m, range, pins, warnings, DugCodes(pins, m));
        }
        int mi = Math.Max(0, Math.Min(d.Job.Member, d.Job.Members.Count - 1));
        var rec = AIBaseAreaRules.Record(m, range, v, source == "llm" ? (v != null && v.Local ? "code" : d.Job.Members.Count > 0 ? d.Job.Members[mi] : "") : "", "", UnixSec);
        rec.Local = v != null && v.Local; rec.EmptyCore = emptyCore; rec.CoreRedone = prev?.CoreRedone ?? false;
        rec.Warnings.AddRange(d.Job.Warnings); rec.Warnings.AddRange(warnings);
        if (pins != null)
        {
            rec.Pins = pins;
            // the core room is always the base: its tiles out of the drop pins (the range above left them out already)
            var core = AIBaseAreaMap.AlwaysBase(m);
            if (core != null && pins.Unpin(core.tiles)) Log($"pins: the core room {core.id} ({core.Area} tiles) out of the drop pins");
        }
        _set.Put(rec);
        _ranges[id] = rec.ToRange(); _maps[id] = m; _objects[id] = (m.Input.Radius, m.Input.unloaded, m.Input.objects.Count);
        int tiles = _ranges[id].Inside.Count;          // the range in use (TilesNow): what every word of its size says
        Rev++;
        Log($"{(source == "llm" ? rec.Local ? "accept local (no trace: the core room, no call)" : "accept" : "fallback saved")} zones={(range.Zones.Count > 0 ? string.Join(",", range.Zones) : "(none)")} inside={(range.IsDisk ? $"disk({tiles})" : tiles.ToString())} judged={range.Inside.Count} edge={range.Edge.Count} doors={range.Doors.Count} unsure={(v != null ? string.Join(",", v.Unsure) : "")} warnings={rec.Warnings.Count} r={m.Input.Radius}{(rec.Partial ? " partial" : "")} rev={Rev}"
            + (range.IsDisk ? $" — 아직 기지로 고른 곳 없음, 기준점 반경 {AIBaseAreaMap.DiskR}" : ""));
        if (v != null && v.Endless.Count > 0) Log($"endless zones={string.Join(",", v.Endless.ConvertAll(e => e.id))} r={m.Input.Radius} kind={string.Join(",", v.Endless.ConvertAll(e => e.kind))}");
        bool told = Recheck(d.Job, m, before, _ranges[id], quiet, redo, tiles, coreRoom);
        // 기지범위 v2 (5장): the empty answer said once (the watch's case q keeps the promise) — 검수 v2 사소 6: not again while the record
        // before was the disk already (q · T1 · a host's '다시' giving the same empty answer); not with a recheck's notice
        if (v != null && v.Local) { int st = AIBaseAreaAsk.Close(rec, AIBaseAreaAsk.StStale); if (st > 0) Log($"ask closed stale: the code decided the range ({st})"); }
        if (!told && v != null && v.Empty && !v.Local && On && AIBaseAreaStop.Asks(_set.Stopped) && (prev == null || !prev.Disk && !prev.EmptyCore))
            SayOrHold(Speaker(d.Job), $"기지점 둘레를 봤는데 기지로 고른 곳이 없어 둘레 {AIBaseAreaMap.DiskR}칸으로 볼게. 둘레에 물건·바닥이 늘면 다시 볼게.");
        if (v != null && !v.Local && On) Ask(rec, m, v, range, prev, d.Job, quiet);   // C6 (9.1 · 9.2 · 9.3): the questions settled, new ones asked (the code's core room asks nothing; a quiet judgement none)
        Save(rec, m.Input);
    }

    // ------------------------------------------------------------------ a range judged again: told (AIBaseAreaRecheck)

    // the redo waits for this judgement's result (the same number, or a later one when the one it reached was sent already)
    static bool RedoSays(JudgeJob job) => job != null && _redo.HasValue && _redo.Value.baseId == job.BaseId && AIBaseAreaRecheck.SaysNow(_redo.Value.jobId, _redo.Value.after, job.Id);
    static void RedoDropped(string why) { Log($"redo #{_redo?.jobId}: no result said ({why})"); _redo = null; }

    // a quiet judgement (said only when the range changed) or a redo's result (said either way): the change by the new map's zones,
    // logged, said by the speaking member (its tail by that member's upper LLM, when it speaks), the notice opened. True: said or held.
    // coreRoom: the quiet head says the record before dropped the base point's room (log: 'quiet core')
    static bool Recheck(JudgeJob job, AreaMap m, AreaRange before, AreaRange now, bool quiet, bool redo, int tiles, bool coreRoom)
    {
        redo = redo && _redo.HasValue;               // the redo is still waiting (nothing dropped it on the way)
        if (!quiet && !redo) return false;
        var diff = AIBaseAreaRecheck.Diff(m, before, now);
        Log($"recheck {(redo ? "redo" : coreRoom ? "quiet core" : "quiet")} #{job.Id}: lost={string.Join(",", diff.Lost.ConvertAll(z => z.id))} gained={string.Join(",", diff.Gained.ConvertAll(z => z.id))} far={diff.FarLost} changed={(diff.Changed ? "t" : "f")}");
        AIAgent who = Speaker(job);
        if (redo) { string by = _redo.Value.by; if (by != "host") who = Speaker(job, by); _redo = null; }
        if (!On || !diff.Changed && !redo) return false;
        Notify(who, upper => AIBaseAreaRecheck.Lines(diff, m, redo, upper, tiles, coreRoom));
        return true;
    }

    // ------------------------------------------------------------------ asking the host (9장) — C6

    // a judgement made with no member in the world (the read needs none): its notices (8 at most) and its questions wait for the first
    // member to join (LookAsks); a new accept replaces the held questions (Ask), leaving the world drops them
    // a held notice: its lines made when said (upper: the speaking member's upper LLM usable — a range notice's tail), and whether it
    // is a range notice (said: the notice opens)
    static readonly List<(Func<bool, List<string>> lines, bool notice)> _heldSay = new List<(Func<bool, List<string>> lines, bool notice)>();
    static (AreaRecord rec, AreaMap m, List<AskPick> picks)? _heldAsk;
    static void SayOrHold(AIAgent who, string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        SayOrHold(who, _ => new List<string> { line }, false);
    }
    // a range notice (a recheck's change, a redo's result): said now or when a member joins, the notice open from then
    static void Notify(AIAgent who, Func<bool, List<string>> lines) => SayOrHold(who, lines, true);
    static void SayOrHold(AIAgent who, Func<bool, List<string>> lines, bool notice)
    {
        if (who != null) { SayNow(who, lines, notice); return; }
        if (_heldSay.Count >= 8) { Log("notice dropped: 8 held already (no member in the world)"); return; }
        _heldSay.Add((lines, notice)); Log("notice held: no member in the world");
    }
    static void SayNow(AIAgent who, Func<bool, List<string>> lines, bool notice)
    {
        bool upper; using (AIAgent.Enter(who)) upper = AIPlanner.UpperUsable();
        var l = lines(upper);
        foreach (var line in l) AIPlanner.SayFor(who, line);
        if (!notice || l.Count == 0) return;
        float now = Time.realtimeSinceStartup;
        _notice = (Main, now, now + NoticeOpenSec, string.Join(" ", l));
        Log($"notice open {(int)NoticeOpenSec} s by {who.Id} upper={(upper ? "t" : "f")}: {_notice.Value.said}");
    }
    /// <summary>
    /// The mod's range notice of this base was open when the host's instruction came (at: HostOrder.At) — said before it, within
    /// NoticeOpenSec. The answer's area_redo to it passes the base field's gate without a base word (AIWorldBaseRules.Gate).
    /// </summary>
    public static bool NoticeOpen(string baseId, float at) => _notice.HasValue && _notice.Value.baseId == (baseId ?? Main) && _notice.Value.since <= at && at <= _notice.Value.until;
    static void SayHeld()
    {
        if (_heldSay.Count == 0 && _heldAsk == null) return;
        var who = Speaker(null);
        if (who == null) return;
        foreach (var h0 in _heldSay) SayNow(who, h0.lines, h0.notice);
        if (_heldSay.Count > 0) Log($"held notices said by {who.Id} ({_heldSay.Count})");
        _heldSay.Clear();
        var h = _heldAsk; _heldAsk = null;
        if (h.HasValue && Live(Main) == h.Value.rec && h.Value.rec.Asks.TrueForAll(q => !q.Open)) { BeforeAreaAsk?.Invoke(h.Value.rec.Id); OpenAsks(h.Value.rec, h.Value.m, h.Value.picks, who); Save(null, null); }
    }

    // the member who speaks: the one who read this job (still in the world), else the first in the world (claude → gpt → …)
    static AIAgent Speaker(JudgeJob job, string asked = null)
    {
        var a = !string.IsNullOrEmpty(asked) ? AIAgent.ById(asked) : null;
        if (a != null && AIPlayerSpikeMod.IsJoined(a)) return a;
        a = job != null && job == _readJob ? AIAgent.ById(_readBy) : null;
        if (a != null && AIPlayerSpikeMod.IsJoined(a)) return a;
        foreach (var x in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(x)) return x;
        return null;
    }

    // a judge's answer applied (Accept): a day-old question closed, the open ones settled by it (resolved · answered · stale), the
    // result said once, then what is strange now asked (two at most, one set at a time) in the reading member's name
    // quiet: a quiet judgement again (AIBaseAreaRecheck.Quiet) — the open questions settled, none opened
    static void Ask(AreaRecord rec, AreaMap m, AreaVerdict v, AreaRange range, AreaRecord prev, JudgeJob job, bool quiet = false)
    {
        _heldAsk = null;                               // the questions held for a member: this judgement asks anew
        if (AIBaseAreaAsk.Expire(rec, UnixSec) > 0) Log("ask closed stale (a day open)");
        bool hostAnswered = AIBaseAreaAsk.HostAnswered(rec);   // bu02 결함 2: read before Settle clears Heard
        var closed = AIBaseAreaAsk.Settle(rec, m, v, range, prev);
        foreach (var a in closed) Log($"ask closed {a.State} {a.No} {a.Key}");
        var fixedLines = AIBaseAreaAsk.Fixed(closed, m, v);   // D1 하2: a notice a line (never cut)
        if (fixedLines != null) { var who = Speaker(job, closed.Find(a => a.State == AIBaseAreaAsk.StResolved)?.By); foreach (var line in fixedLines) SayOrHold(who, line); }
        if (quiet) { Log("ask: none opened — quiet rejudge"); return; }
        if (!AIBaseAreaStop.Asks(_set?.Stopped)) { Log("ask: none opened — the recognition is stopped"); return; }
        var picks = AIBaseAreaAsk.Pick(m, v, range, prev, rec.Asks, rec.Pins, UnixSec, hostAnswered);   // 검수 v2 사소 3: an unseen endless once an hour; bu02 결함 2: no 'changed' after a host's answer
        if (picks.Count == 0) return;
        BeforeAreaAsk?.Invoke(rec.Id);   // 기지 설계 ②단계 N7 (꼭 N1): an open move question of the base yields first (null or none open: as before)
        OpenAsks(rec, m, picks, Speaker(job));
    }

    static void OpenAsks(AreaRecord rec, AreaMap m, List<AskPick> picks, AIAgent who)
    {
        if (who == null) { _heldAsk = (rec, m, picks); Log($"ask held: no member in the world ({picks.Count} place(s)) — asked when one joins"); return; }
        var opened = AIBaseAreaAsk.Open(rec, m, picks, who.Id, UnixSec);
        Log($"ask n={opened.Count} by {who.Id} keys={string.Join(" ", opened.ConvertAll(a => a.Why + ":" + a.Key))}");
        foreach (var line in AIBaseAreaAsk.Lines(opened, who.Name, rec.Member)) AIPlanner.SayFor(who, line);   // 검수 v2 사소 2: the judging member's name
    }

    /// <summary>
    /// 9.3 (AIPlayerSpikeMod.TryHandleMention, right before a member's OnHostSaid; in that member's scope): a host's @line to a member
    /// with a question of its own open — an answer goes into the notes (judged again; 'received' said by the mod), an ask-back is
    /// told (by the upper LLM, or by the mod when it cannot), anything else goes on as it is. Returns the text to hand on to the upper
    /// LLM: the same string when there is nothing to do (the switch off, no open question of this member, 'other'), the marked line, or
    /// null (handled by the mod: not handed on).
    /// </summary>
    public static string HostSaid(World server, Entity player, AIAgent a, string text, bool all = false)
    {
        if (!On || all || _set == null || _world == null || a == null) return text;   // 9.3: @모두 lines are not answers
        var rec = Live(Main);
        if (rec == null || !rec.Asks.Exists(q => q.Open && q.By == a.Id)) return text;
        int hx = 0, hy = 0;
        try { if (server != null && AIBody.HostEntity(server) != Entity.Null) { var t = AIBody.TileOf(AIBody.HostPosition(server, player)); hx = t.x; hy = t.y; } }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: host tile failed", e); }
        var h = AIBaseAreaAsk.Heard(rec, a.Id, text, hx, hy, UnixSec);
        if (h.Kind == AskHeardKind.Other)
        {
            // open questions and a line about the base range that is no answer to them: marked, so the upper LLM does not say it was applied
            string mark = AIBaseAreaAsk.OtherMark(rec.Asks.FindAll(q => q.Open && q.By == a.Id), text);
            Log($"heard other '{text}'{(mark != null ? " — marked: not read as an answer" : "")}");
            return mark != null ? mark + " " + text : text;
        }
        bool upper = AIPlanner.UpperUsable();
        string nos = AIBaseAreaAsk.NosText(h.Refs);
        if (h.Kind == AskHeardKind.Unsure)
        {
            // a bare answer that fits more than one question: the mod asks which (nothing changed); words past it go on marked
            Log($"heard unsure {nos} '{text}' — asked for the number, the range not changed");
            foreach (var line in AIBaseAreaAsk.WhichOne(h.Refs, a.Name)) AIPlanner.SayFor(a, line);
            return AIBaseAreaAsk.Leftover(text, h.Refs) ? AIBaseAreaAsk.UnsureMark + " " + text : null;
        }
        if (h.Kind == AskHeardKind.Answer)
        {
            Log($"heard answer {nos} '{text}' — note: {h.Note?.Text}");
            bool again = h.Refs.Exists(AIBaseAreaAsk.CanRejudge);
            AIPlanner.SayFor(a, AIBaseAreaAsk.Received(h, text, again));   // C6 검수 낮음 1: no rejudge left → not "다시 정할게"
            if (again)
            {
                var p = BasePoint();
                var tr = _flow.Trigger(Kind, Main, p.x, p.y, JudgeWhy.HostAnswer, NowMs);   // 기지범위 v2: from 20
                Log($"trigger T4 host answer {nos}: {tr}");
            }
            else Log($"heard answer {nos}: no rejudge left (two a question)");
            Save(null, null);
        }
        else
        {
            Log($"heard askback {nos} '{text}' — {(upper ? "handed on to the upper LLM" : "the mod tells the place (the upper LLM cannot)")}");
            if (!upper) foreach (var q in h.Refs) foreach (var line in AIBaseAreaAsk.Explain(q)) AIPlanner.SayFor(a, line);
        }
        return AIBaseAreaAsk.Pass(h, text, upper);
    }

    // 9.3 닫는 조건, looked at once a second: the member who asked left the world (session_end) · a day open (stale)
    static float _askLookAt;
    static void LookAsks(float now)
    {
        if (now < _askLookAt || _set == null) return;
        _askLookAt = now + 1f;
        SayHeld();
        int n = 0;
        foreach (var rec in _set.Bases)
        {
            foreach (var a in rec.Asks.FindAll(q => q.Open))
            {
                var who = AIAgent.ById(a.By);
                if (who == null || !AIPlayerSpikeMod.IsJoined(who)) { int k = AIBaseAreaAsk.MemberGone(rec, a.By); if (k > 0) { n += k; Log($"ask closed session end: {a.By} left the world ({k})"); } }
            }
            int e = AIBaseAreaAsk.Expire(rec, UnixSec);
            if (e > 0) { n += e; Log($"ask closed stale: a day open ({e})"); }
        }
        if (n > 0) Save(null, null);
    }

    // ------------------------------------------------------------------ the big-change watch (10장) and the wider window (6.9) — C7

    // every WatchEverySec (10 min) past the switch, with a record of the base point now and no judgement going on (else the next
    // round): Wider looked at, the window ReadR(rec) waited for (LoadHold, Immediate rings, as the judgement's 4장), read by the
    // judgement's read (AIBaseAreaRead.Read: one at a time — busy: the next round), the map built on a worker thread, then
    // AIBaseAreaWatch.Changed against the record with the open dig jobs' tiles; Rejudge → T3 (the 30-minute auto gap is the flow's).
    // a · d′ (a hole in the edge, the base zone wide) are told (log, the report's area line), not judged again.
    // 비용 (설계 22장): the read's object pass is ~11 ms in one frame (S2), once a round — not split now (10 min apart); AIFrameProf
    // basearea.objects shows it in the live run.
    const long WatchLoadWaitMs = 60 * 1000L;            // the window not held this long: the round is passed
    static long _watchAt = -1, _watchSince, _watchLook = -1;
    static int _watchState, _watchGen;                   // 0 idle · 1 waiting for the load · 2 reading · 3 building
    static readonly LoadHold _watchHold = new LoadHold();
    static Task<AreaMap> _watchBuild;
    static readonly Dictionary<string, WiderState> _wider = new Dictionary<string, WiderState>(StringComparer.Ordinal);
    static readonly Dictionary<string, string> _wallNote = new Dictionary<string, string>(StringComparer.Ordinal);   // a · d′ for the report

    static void WatchNext(string why)
    {
        if (why != null) Log("watch passed: " + why + " — next round in 10 min");
        _watchState = 0; _watchBuild = null; _watchLook = -1; _watchGen++;
        _watchAt = NowMs + AIBaseAreaWatch.WatchEverySec * 1000L;
    }
    static void WatchReset() { _watchAt = -1; _watchState = 0; _watchBuild = null; _watchLook = -1; _watchGen++; _watchHold.Clear(); _wider.Clear(); _wallNote.Clear(); }

    static void Watch(World server)
    {
        long now = NowMs;
        if (!AIBaseAreaStop.Watches(_set?.Stopped)) { if (_watchState != 0 || _watchAt >= 0) WatchReset(); return; }   // stopped: no round
        if (_watchState == 3)
        {
            if (_watchBuild == null || !_watchBuild.IsCompleted) return;
            var t = _watchBuild; _watchBuild = null;
            if (t.IsFaulted) { AIPlayerSpikeMod.LogError("basearea: watch map not built", t.Exception); WatchNext(null); return; }
            WatchCompare(t.Result);
            WatchNext(null);
            return;
        }
        if (_watchState == 2) return;                    // the read hands its map to WatchRead
        if (_watchAt < 0) { _watchAt = now + AIBaseAreaWatch.WatchEverySec * 1000L; return; }
        if (now < _watchAt) return;
        var rec = Live(Main);
        if (rec == null) { WatchNext(null); return; }
        if (_watchState == 0)
        {
            WiderLook(rec, false);                        // 6.9 (C3 2차 낮음 1): every round, so a step a limit held back is asked again
            _watchState = 1; _watchSince = now; _watchLook = -1;
        }
        if (_flow.Active != null || _flow.InFlight != null || _build != null || AIBaseAreaRead.Busy) { WatchNext("a judgement or a read going on"); return; }
        if (_watchLook >= 0 && now - _watchLook < JudgeFlow.LookMs) return;
        _watchLook = now;
        int r = AIBaseAreaWatch.WatchR(rec);
        var cs = AIBaseStockReader.Circles(server);
        // 기지범위 v2 (9장 M4): as the judgement — the whole window in the Start circles, or after LoadFullWaitMs the disk of 20 in the
        // Immediate ones (the read masks the rest '?'; the watch counts no '?' tile as a change)
        bool inside = AILoadArea.RectInOne(cs, rec.X - r, rec.Y - r, rec.X + r, rec.Y + r, LoadRing.Start) || AILoadArea.RectIn(cs, rec.X - r, rec.Y - r, rec.X + r, rec.Y + r, LoadRing.Start);
        if (!inside && now - _watchSince >= JudgeFlow.LoadFullWaitMs) inside = AILoadArea.DiskAllIn(cs, rec.X, rec.Y, AIBaseAreaMap.DiskR, LoadRing.Immediate);
        if (!_watchHold.Note(AIBaseAreaFlow.LoadKey(Kind.LoadTag + "-watch", Main, rec.X, rec.Y, r), inside, now))
        {
            if (now - _watchSince >= JudgeFlow.LoadFullWaitMs + WatchLoadWaitMs) WatchNext($"window r={r} not held (nor the disk) for {(JudgeFlow.LoadFullWaitMs + WatchLoadWaitMs) / 1000} s");
            return;
        }
        var player = ReadPlayer(server, out string reader);
        if (player == Entity.Null) { WatchNext(NoReader); return; }
        string why; int gen = _watchGen;
        bool ok = AIBaseAreaRead.Read(server, player, reader, JoinedDoors(), Main, rec.X, rec.Y, r, (a, rj) => WatchRead(gen, a), out why, mask: true);   // 기지범위 v2 (M4)
        if (!ok) { WatchNext("read not started: " + why); return; }
        _watchState = 2;
        Log($"watch read r={r} by {reader}");
    }

    static void WatchRead(int gen, AreaInput a)
    {
        if (gen != _watchGen || _watchState != 2) return;   // the world left or the round dropped meanwhile
        if (a == null) { WatchNext("the read stopped"); return; }
        _watchState = 3;
        // 가상 벽 검수 중요 4 · 사소 6: the record's map (a no-gap record is compared on a no-gap map; no record: the judge's map)
        var wrec = Live(Main); int ver = wrec == null ? AIBaseAreaMap.MapVer : AIBaseAreaMap.VerOf(wrec);
        if (wrec != null) PinnedInto(a, wrec);         // here, on the game thread, before the worker builds the map
        _watchBuild = Task.Run(() => AIBaseAreaMap.Build(a, ver));
    }

    static void WatchCompare(AreaMap m)
    {
        var rec = Live(Main);
        if (rec == null || m == null) return;
        int prev = rec.X == m.Input.baseX && rec.Y == m.Input.baseY && _objects.TryGetValue(Main, out var o) && o.r == m.Input.Radius && o.unl == m.Input.unloaded ? o.n : -1;   // 검수 v2 중요 5: the same r and mask only
        var w = AIBaseAreaWatch.Changed(rec, m, prev, OpenDigRuns(Main));
        Log($"watch changed={(w.Cases.Count > 0 ? string.Join(",", w.Cases) : "none")}{(w.Passed ? " passed" : "")} rejudge={w.Rejudge} why={string.Join(" / ", w.Why)}");
        if (w.Passed) return;
        // a · d′: told, not judged again (this round's look; gone once a round sees none)
        var told = new List<string>();
        if (w.Cases.Contains("a")) told.Add($"기지 벽 {w.Opened}칸 열려 있음");
        if (w.Cases.Contains("d'")) told.Add("범위 구역이 벽 구멍으로 넓은 곳과 붙음");
        if (told.Count > 0) _wallNote[Main] = string.Join(", ", told); else _wallNote.Remove(Main);
        if (w.Rejudge && AIBaseAreaWatch.PqLimited(w, _pqAt, UnixSec))
        {
            Log($"trigger T3 watch {string.Join(",", w.Cases)}: not now — p · q judged again {(UnixSec - _pqAt) / 60} min ago (once an hour)");   // 검수 v2 사소 5
        }
        else if (w.Rejudge)
        {
            var tr = _flow.Trigger(Kind, Main, rec.X, rec.Y, JudgeWhy.Changed, NowMs);   // 기지범위 v2: from 20
            Log($"trigger T3 watch {string.Join(",", w.Cases)}: {tr}");
            if (tr != JudgeTrig.Limited && tr != JudgeTrig.Refused) _pqAt = UnixSec;
        }
    }

    // 6.9: the wider window looked at — each watch round, after dug tiles are pinned, when a dig job ends (digEnded)
    static void WiderLook(AreaRecord rec, bool digEnded)
    {
        if (rec == null || _flow == null || !AIBaseAreaStop.Watches(_set?.Stopped)) return;
        if (!_wider.TryGetValue(rec.Id, out var st)) _wider[rec.Id] = st = new WiderState();
        int r = AIBaseAreaWatch.Wider(rec, st, digEnded, UnixSec, out string why);
        if (r > 0)
        {
            var tr = _flow.Trigger(Kind, rec.Id, rec.X, rec.Y, JudgeWhy.Changed, NowMs, r);
            Log($"wider r={r}: {why} → {tr}");
            if (tr != JudgeTrig.Limited && tr != JudgeTrig.Refused) AIBaseAreaWatch.Done(st, r);
        }
        else if (why != "")
        {
            Log("wider: " + why);
            if (!rec.Warnings.Contains(why)) { rec.Warnings.Add(why); Save(null, null); }
        }
    }

    // ------------------------------------------------------------------ the report's area fields (11.1) — C7

    /// <summary>
    /// 11.1 (the report's "base":{…} area fields, AIBaseAreaReport.FieldsOf): the main base's range record read now — null with the
    /// switch off (basearea.off) or without a record of the base point now (no area fields).
    /// </summary>
    public static BaseAreaFact ReportFact()
    {
        if (!On || _set == null || _world == null || _world != AIPlayerSpikeMod.WorldId) return null;
        var rec = Live(Main);
        return rec == null ? null : BaseAreaFact.Of(rec, UnixSec, WallAndStop(), _maps.TryGetValue(Main, out var m) ? m : null, NoticeNow());   // D1 하4: the map tells a wide base zone
    }
    // the report's area_notice: the open notice of the main base (what was said, seconds ago); null when none or past its time
    static (string said, long agoS)? NoticeNow()
    {
        float now = Time.realtimeSinceStartup;
        if (!_notice.HasValue || _notice.Value.baseId != Main || now > _notice.Value.until) return null;
        return (_notice.Value.said, (long)(now - _notice.Value.since));
    }

    // ------------------------------------------------------------------ /ai base 범위 (11.3) — C7

    /// <summary>The host stopped the base range recognition in this world (base-areas.json "stopped").</summary>
    public static bool RecognitionStopped => _set?.Stopped != null;
    /// <summary>The recognition runs in this world (its file read, not stopped).</summary>
    public static bool RecognitionOn => _set != null && _set.Stopped == null;
    public const string HostHelp = "/ai base 범위 · /ai base 범위 다시 · /ai base 범위 여기 넣기|빼기 · /ai base 범위 멈춤|켜기";
    // the report's area line's tail: the a · d′ notes and the stop (AIBaseAreaStop.Note)
    static string WallAndStop()
    {
        string w = _wallNote.TryGetValue(Main, out var n) ? n : null, st = AIBaseAreaStop.Note(_set?.Stopped, UnixSec);
        if (st == "") return w;
        st = st.Substring(3);   // without its " · "
        return string.IsNullOrEmpty(w) ? st : w + " · " + st;
    }

    /// <summary>
    /// The host stops the base range recognition (the host's '/ai base 범위 멈춤', the answer's base area_stop — AIBaseAreaStopApply):
    /// the open questions closed ("stopped"), a judgement on its way ended (its late answer dropped), the watch reset, the state saved
    /// in base-areas.json. The range stays in use. Returns what came of it (its lines; Changed: it was on).
    /// </summary>
    public static BaseAreaReply StopArea(string by)
    {
        if (!On || _set == null || _flow == null || _world != AIPlayerSpikeMod.WorldId) return new BaseAreaReply(AIBaseAreaStop.Stop, BaseAreaReplyKind.NotRead, false);
        var rec = Live(Main);
        int zones = rec?.ZonesChosen.Count ?? 0, tiles = TilesNow();
        if (_set.Stopped != null) return new BaseAreaReply(AIBaseAreaStop.Stop, BaseAreaReplyKind.AlreadyStopped, false, zones, tiles);
        _set.Stopped = new AreaStopped { Unix = UnixSec, By = by ?? "host" };
        int closed = 0; foreach (var r in _set.Bases) closed += AIBaseAreaStop.CloseAsks(r);
        _flow.Bump(Kind.Name, Main, "area stopped");
        WatchReset(); _heldAsk = null;
        Save(null, null);
        Log($"recognition stopped by {by}: questions closed {closed}, the range kept (zones {zones}, {tiles} tiles)");
        return new BaseAreaReply(AIBaseAreaStop.Stop, BaseAreaReplyKind.Stopped, true, zones, tiles);
    }
    /// <summary>The recognition on again ('/ai base 범위 켜기', the answer's base area_start): the state cleared, the watch from its start, one judgement.</summary>
    public static BaseAreaReply StartArea(string by)
    {
        if (!On || _set == null || _flow == null || _world != AIPlayerSpikeMod.WorldId) return new BaseAreaReply(AIBaseAreaStop.Start, BaseAreaReplyKind.NotRead, false);
        if (_set.Stopped == null) return new BaseAreaReply(AIBaseAreaStop.Start, BaseAreaReplyKind.AlreadyOn, false);
        _set.Stopped = null;
        WatchReset();
        Save(null, null);
        var p = BasePoint();
        var tr = _flow.Trigger(Kind, Main, p.x, p.y, JudgeWhy.HostAgain, NowMs, bypassCap: by == "host");
        Log($"recognition started by {by}: the watch from its start, trigger T4 {tr}");
        return new BaseAreaReply(AIBaseAreaStop.Start, BaseAreaReplyKind.Started, true);
    }

    /// <summary>
    /// The range judged again for the host (the host's '/ai base 범위 다시': by "host", no order; the answer's base area_redo: by the
    /// member, from its host instruction, note the gist): the host's words kept as a note of the record (none without a record), one
    /// judgement (T4, the host gap; stopped: once, no question, still stopped), its result said by the mod when it comes. Returns the
    /// line to say now (Changed: a judgement was started or joined; false: not read yet, the switch off, the trigger refused).
    /// </summary>
    public static BaseAreaReply Redo(string by, HostOrder from, string note)
    {
        if (!On || _set == null || _flow == null || _world != AIPlayerSpikeMod.WorldIdNow) return new BaseAreaReply(AIBaseAreaStop.Redo, BaseAreaReplyKind.NotRead, false);
        by = string.IsNullOrEmpty(by) ? "host" : by;
        var p = BasePoint(); var rec = Live(Main);
        if (from != null && (!string.IsNullOrWhiteSpace(note) || !string.IsNullOrWhiteSpace(from.Text)))
        {
            if (rec != null)
            {
                AIBaseAreaAsk.AddNote(rec, new AreaNote { Unix = UnixSec, By = "호스트", Text = AIBaseAreaAsk.RedoNote(AIAgent.ById(by)?.Name ?? by, from, note) });
                Save(null, null);
            }
            else Log("redo note dropped: no record of the base point");
        }
        bool waiting = _flow.Waiting(Kind, Main, JudgeWhy.HostAgain, NowMs);   // a second redo joins the one already waiting
        var tr = _flow.Trigger(Kind, Main, p.x, p.y, JudgeWhy.HostAgain, NowMs, bypassCap: by == "host");   // read from r 20
        bool applied = tr != JudgeTrig.Refused;
        if (applied)
        {
            var j = _flow.JobOf(Kind, Main);
            _redo = j.id >= 0 ? (Main, by, j.id, j.after) : ((string, string, int, bool)?)null;
        }
        Log($"trigger T4 host again ({by}): {tr}{(waiting ? " (already waiting)" : "")}{(_redo.HasValue ? $" — result said at #{_redo.Value.jobId}{(_redo.Value.after ? " +" : "")}" : "")}");
        return new BaseAreaReply(AIBaseAreaStop.Redo, BaseAreaReplyKind.Judged, applied, trig: tr, waiting: waiting, waitSec: (_flow.NextAllowed(Kind, Main, JudgeWhy.HostAgain, NowMs) - NowMs) / 1000);
    }

    /// <summary>
    /// 11.3 (AIBase.Command, only with the switch on — off, '/ai base 범위' is the list as before): the summary · 다시 (T4 b,
    /// no note; 60 s; Redo) · 여기 넣기 | 빼기 (the zone the host stands in, of the saved map: pins, the generation up, the range now;
    /// the core room's drop refused).
    /// </summary>
    public static void HostCommand(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 4 ? parts[3].ToLowerInvariant() : "", sub2 = parts.Length >= 5 ? parts[4].ToLowerInvariant() : "";
        if (_flow == null || _set == null || _world != AIPlayerSpikeMod.WorldId) { AIPlayerSpikeMod.Reply("기지 범위: 아직 읽지 못함(조금 뒤 다시)"); return; }
        var p = BasePoint(); var rec = Live(Main);
        if (sub == "" || sub == "보기")
        {
            AIPlayerSpikeMod.Reply(rec == null ? $"기지 범위: 판단한 범위가 없음(반경 {AIBaseAreaRules.RadiusRule:F0} 규칙){AIBaseAreaStop.Note(_set.Stopped, UnixSec)} · 판단: /ai base 범위 다시"
                : AIBaseAreaReport.Area(rec, UnixSec, WallAndStop(), _maps.TryGetValue(Main, out var bm) ? bm : null) + " · " + HostHelp);
            return;
        }
        if (sub == "멈춤" || sub == "멈춰" || sub == "그만" || sub == "끄기")
        {
            foreach (var line in StopArea("host").Lines()) AIPlayerSpikeMod.Reply(line);
            return;
        }
        if (sub == "켜기" || sub == "다시켜기" || sub == "다시" && sub2 == "켜기")
        {
            AIPlayerSpikeMod.Reply(StartArea("host").FirstLine);
            return;
        }
        if (sub == "다시")
        {
            AIPlayerSpikeMod.Reply(Redo("host", null, null).FirstLine);
            return;
        }
        if (sub == "여기" && (sub2 == "넣기" || sub2 == "빼기"))
        {
            if (rec == null || !_maps.TryGetValue(Main, out var m)) { AIPlayerSpikeMod.Reply("기지 범위: 저장된 판단 지도가 없어 고칠 수 없음 — /ai base 범위 다시 뒤에"); return; }
            int2 h = AIBody.TileOf(AIBody.HostPosition(server, player));
            var z = m.ZoneAt(h.x, h.y);
            if (z == null && m.IsRing(h.x, h.y)) { AIPlayerSpikeMod.Reply($"기지 범위: 선 칸 ({h.x},{h.y})은 가둠 벽 밖(사람 흔적에서 먼 곳) — 넣으려면 거기에 기지점을 새로 만든 뒤 /ai base 범위 다시"); return; }
            if (z == null && m.IsGap(h.x, h.y)) { AIPlayerSpikeMod.Reply($"기지 범위: 선 칸 ({h.x},{h.y})은 가상 벽(벽·울타리 사이 틈) 칸 — 방 안에 서서 다시"); return; }   // 가상 벽 검수 사소 3
            if (z == null) { AIPlayerSpikeMod.Reply($"기지 범위: 선 칸 ({h.x},{h.y})이 판단 지도의 구역 안이 아님(벽·문 위, 창 밖) — 방 안에 서서 다시"); return; }
            bool add = sub2 == "넣기";
            string place = AIBaseAreaAsk.Words(m, z).Short;
            // C7 검수 L2: what ApplyPins would refuse is refused before it (no pin kept, the generation not up: a judgement going on stays)
            if (add && z.Wide) { AIPlayerSpikeMod.Reply($"기지 범위: 선 곳은 넓은 구역({z.Area}칸, 큰 동굴과 이어짐)이라 넣지 않음 — 벽을 막은 뒤 다시"); Log($"pins add refused: zone {z.id} is wide ({z.Area})"); return; }
            // the core room is always the base: its drop refused (no pin, the generation not up, nothing saved)
            if (!add && z == AIBaseAreaMap.AlwaysBase(m)) { foreach (var line in AIBaseAreaRecheck.CoreRefused(place, z.Area)) AIPlayerSpikeMod.Reply(line); Log($"pins drop refused: zone {z.id} is the core room"); return; }
            if (!rec.Pins.PinZone(z.tiles, add, "호스트", UnixSec)) { AIPlayerSpikeMod.Reply($"기지 범위: 이미 {(add ? "넣은" : "뺀")} 곳"); return; }
            _flow.Bump(Kind.Name, Main, add ? "host pin add" : "host pin drop");   // an answer on its way no longer covers it (6.5)
            var warnings = new List<string>();
            // 기지범위 v2 (M3): a record with no zone chosen lays the pins over the disk (an add makes it a zone range)
            // 검수 중요 2: the disk flag decides (a disk record's zones are the host's added ones — ApplyPins puts them back from the pins)
            // a zone range the pins leave with no tile: the disk of 20 with the pins (WithPins, as an accepted answer)
            var baseRange = rec.Disk ? AIBaseAreaRules.Disk(rec.X, rec.Y, AIBaseAreaMap.DiskR, rec.Source, m.Input.At) : AIBaseAreaRules.Range(m, rec.ZonesChosen, rec.Source);
            var range = AIBaseAreaRules.WithPins(m, baseRange, rec.Pins, warnings, DugCodes(rec.Pins, m));
            bool toDisk = range.IsDisk && !baseRange.IsDisk;
            rec.SetRange(range);
            foreach (var wn in warnings) if (!rec.Warnings.Contains(wn)) rec.Warnings.Add(wn);
            AIBaseAreaAsk.AddNote(rec, new AreaNote { Unix = UnixSec, By = "호스트", Text = $"호스트(자리 {h.x},{h.y})가 /ai base 범위 여기 {sub2}: {place}({z.Area}칸)" });
            _ranges[Main] = rec.ToRange(); Rev++;
            int tiles = TilesNow();
            Log($"pins {(add ? "add" : "drop")} zone {z.id} ({z.Area} tiles) by 호스트 at ({h.x},{h.y}): zones={string.Join(",", range.Zones)} inside={tiles} judged={range.Inside.Count}{(toDisk ? " (no zone left: the disk)" : "")} warnings={warnings.Count}");
            Save(null, null);
            AIPlayerSpikeMod.Reply(toDisk ? AIBaseAreaRecheck.DiskPinned(place, z.Area, tiles)
                : $"기지 범위: 선 곳({place}, {z.Area}칸)을 {(add ? "넣었어" : "범위에서 빼 두었어")} — 구역 {range.Zones.Count}개 {tiles}칸{(warnings.Count > 0 ? " · " + string.Join(" / ", warnings) : "")}");
            return;
        }
        AIPlayerSpikeMod.Reply("기지 범위: " + HostHelp);
    }

    // ------------------------------------------------------------------ test commands (11.3; behind testcmds.on, AIBody.TestCommands)

    public const string Usage = "[시험용] 사용법: /ai basearea dump [r] | judge [멤버] [r] | show | set A,C | fallback | ask [A,C] | clear | reload";

    /// <summary>/ai basearea judge · show · set · fallback · clear · reload (AIBaseAreaRead.Command hands them here). The first use reads the file.</summary>
    public static void Command(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        if (Array.IndexOf(new[] { "judge", "show", "set", "fallback", "ask", "clear", "reload" }, sub) < 0) { AIPlayerSpikeMod.Reply(Usage); return; }
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) { AIPlayerSpikeMod.Reply("[시험용] 월드 정보를 아직 읽지 못함"); return; }
        _used = true; _shareRead = false;              // C8 검수 L4: the test command sees the range from its first use (as the on path's next frame does)
        if (_world != w) { if (_world != null) Leave("다른 월드"); Enter(w); }
        if (!EnsureLoaded(Time.realtimeSinceStartup)) { AIPlayerSpikeMod.Reply("[시험용] base-areas.json을 지금 읽지 못함(조금 뒤 다시)"); return; }
        var p = BasePoint(); var rec = _set.Find(Main);
        switch (sub)
        {
            case "judge":
            {
                string member = null; int r = 0;
                for (int i = 3; i < parts.Length; i++)
                {
                    if (int.TryParse(parts[i], out int ri)) { r = ri; continue; }
                    var a = Array.Find(AIAgent.All, x => string.Equals(x.Id, parts[i], StringComparison.OrdinalIgnoreCase));
                    if (a == null) { AIPlayerSpikeMod.Reply($"[시험용] 모르는 멤버 '{parts[i]}' — 보내지 않음(claude, gpt, gemini, grok)"); return; }   // 6.3: checked before sending
                    member = a.Id;
                }
                if (r != 0 && (r < AIBaseAreaRead.MinRadius || r > AIBaseAreaRead.MaxRadius)) { AIPlayerSpikeMod.Reply($"[시험용] r는 {AIBaseAreaRead.MinRadius}~{AIBaseAreaRead.MaxRadius}"); return; }
                int minR = r;   // 기지범위 v2: from 20 unless the test asks a window
                var t = _flow.Trigger(Kind, Main, p.x, p.y, JudgeWhy.Test, NowMs, minR, member);
                AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 판단 {t}: 기지 ({p.x},{p.y}){(member != null ? " 멤버 " + member : "")}{(minR > 0 ? " r≥" + minR : "")}");
                return;
            }
            case "show": Show(rec, p); return;
            case "set":
            {
                if (!_maps.TryGetValue(Main, out var m) || rec == null || rec.X != p.x || rec.Y != p.y) { AIPlayerSpikeMod.Reply("[시험용] 저장된 판단 지도가 없음(먼저 judge)"); return; }
                var ids = parts.Length >= 4 ? parts[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries) : new string[0];
                var range = AIBaseAreaRules.ApplyPins(m, AIBaseAreaRules.Range(m, ids, "host"), rec.Pins, null);
                if (range.Zones.Count == 0) { AIPlayerSpikeMod.Reply("[시험용] 아는 구역이 없음: " + string.Join(",", ids)); return; }
                Host(AIBaseAreaRules.Record(m, range, null, "호스트", "", UnixSec), rec, m, "set");
                return;
            }
            case "fallback":
            {
                if (!_maps.TryGetValue(Main, out var m) || rec == null || rec.X != p.x || rec.Y != p.y) { AIPlayerSpikeMod.Reply("[시험용] 저장된 판단 지도가 없음(먼저 judge)"); return; }
                // 기지범위 v2: the stand-in is the empty record (the disk of 20), as StandIn saves it when there is no record
                var range = AIBaseAreaRules.Disk(p.x, p.y, AIBaseAreaMap.DiskR, "fallback", m.Input.At);
                range = AIBaseAreaRules.ApplyPins(m, range, rec.Pins, null);
                Host(AIBaseAreaRules.Record(m, range, null, "", "", UnixSec), rec, m, "fallback");
                return;
            }
            case "ask":
            {
                // C6 (11.3): the asking rules run now, the limits left out — the open set closed first, the place asked twice or
                // settled asked again; with zone ids those zones are asked (to set up 실기 L3 when the judgement asked nothing)
                if (!_maps.TryGetValue(Main, out var m) || rec == null || rec.X != p.x || rec.Y != p.y) { AIPlayerSpikeMod.Reply("[시험용] 저장된 판단 지도가 없음(먼저 judge)"); return; }
                if (!On) { AIPlayerSpikeMod.Reply("[시험용] 묻기는 스위치가 켜져 있을 때만(basearea.off가 있으면 꺼짐)"); return; }
                var v = new AreaVerdict { Ok = true }; v.Base.AddRange(rec.ZonesChosen); v.Unsure.AddRange(rec.Unsure);
                foreach (var zid in v.Base) if (m.ById.TryGetValue(zid, out var wz) && wz.Wide) v.Wide.Add(zid);
                int was = AIBaseAreaAsk.Close(rec, AIBaseAreaAsk.StStale);
                var picks = new List<AskPick>();
                var ids = parts.Length >= 4 ? parts[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries) : new string[0];
                foreach (var zid in ids) if (m.ById.TryGetValue(zid, out var z) && picks.Count < AIBaseAreaAsk.AtOnce) picks.Add(new AskPick { Order = 3, Why = "unsure", Zone = z, X0 = z.x0, Y0 = z.y0, X1 = z.x1, Y1 = z.y1, N = z.Area });
                if (ids.Length == 0) foreach (var sp in AIBaseAreaAsk.Strange(m, v, Range(Main), null, rec.Pins)) if (picks.Count < AIBaseAreaAsk.AtOnce) picks.Add(sp);
                if (picks.Count == 0) { AIPlayerSpikeMod.Reply($"[시험용] 물을 곳 없음{(was > 0 ? $"(열린 질문 {was}개는 닫음)" : "")} — 구역을 주면 그곳을 물음: /ai basearea ask C,D"); if (was > 0) Save(null, null); return; }
                OpenAsks(rec, m, picks, Speaker(null));
                Save(null, null);
                return;
            }
            case "clear":
                _set.Bases.RemoveAll(b => b.Id == Main); _ranges.Remove(Main); _maps.Remove(Main); _objects.Remove(Main); _moats.Remove(Main);
                _flow.Bump(null, Main, "clear"); Rev++;
                Save(null, null);
                AIPlayerSpikeMod.Reply("[시험용] 본 기지 범위 기록을 지움");
                return;
            case "reload":
                _saveGen++; _saveNext = null;   // C5 검수 낮음 3: a save asked before is not written over the file read now
                try { _save?.Wait(5000); } catch { }
                _loaded = false; _ranges.Clear(); _maps.Clear(); _objects.Clear(); _moats.Clear();
                _flow.Bump(null, null, "reload"); Rev++;
                if (EnsureLoaded(Time.realtimeSinceStartup)) AIPlayerSpikeMod.Reply($"[시험용] base-areas.json 다시 읽음: 기지 {_set.Bases.Count}개");
                return;
        }
        AIPlayerSpikeMod.Reply(Usage);
    }

    // a range the test command made (set / fallback): the generation up (an answer on its way does not cover it, 6.2), saved
    static void Host(AreaRecord rec, AreaRecord prev, AreaMap m, string how)
    {
        if (prev != null) { rec.Pins = prev.Pins; rec.Asks.AddRange(prev.Asks); rec.Notes.AddRange(prev.Notes); }
        _flow.Bump(null, rec.Id, how);
        _set.Put(rec, false);
        _ranges[rec.Id] = rec.ToRange(); _maps[rec.Id] = m; Rev++;
        Log($"{how}: zones={string.Join(",", rec.ZonesChosen)} inside={rec.InsideTiles().Count}{(rec.IsEmpty ? " (disk)" : "")} source={rec.Source}");
        Save(rec, m.Input);
        AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 {how}: 구역 {string.Join(",", rec.ZonesChosen)} · {rec.InsideTiles().Count}칸 · {rec.Source}");
    }

    static void Show(AreaRecord rec, (int x, int y) p)
    {
        var l = new List<string>();
        l.Add($"기지 ({p.x},{p.y}) · 스위치 {(On ? "켜짐" : "꺼짐(basearea.off)")} · rev {Rev}");
        if (rec == null) l.Add("기록 없음");
        else
        {
            long age = UnixSec - rec.Unix;
            l.Add($"기록 {rec.Source}{(rec.X != p.x || rec.Y != p.y ? $" (다른 지점 {rec.X},{rec.Y}: 낡음)" : "")} · 구역 {string.Join(",", rec.ZonesChosen)} · {rec.InsideTiles().Count}칸 · {age / 60}분 전 {rec.Member} · prompt_rev {rec.PromptRev}{(rec.PromptRev != AIBaseAreaMap.PromptRev ? "(옛 rev 판단)" : "")} · r {rec.R}");
            if (rec.Warnings.Count > 0) l.Add("경고: " + string.Join(" / ", rec.Warnings));
            l.Add($"호스트 고정 {rec.Pins.Places}곳 · 캔 칸 {rec.Pins.DugTiles().Count} · 질문 {rec.Asks.Count}(열림 {rec.Asks.FindAll(a => a.Open).Count}) · 노트 {rec.Notes.Count} · 지도 {(_maps.ContainsKey(Main) ? "다시 지음" : "없음")} · 해자 {MoatTiles(Main)}칸");
        }
        var j = _flow.Active;
        long now = NowMs;
        l.Add(j != null ? $"판단 #{j.Id} {j.State} r={j.R} {j.What}{(j.WaitSince >= 0 && j.State == JudgeState.Waiting ? $" 로드 기다림 {(now - j.WaitSince) / 60000}분" : "")}{(j.NoJudge > 0 ? $" 판단 불가 {j.NoJudge}번" : "")}" : $"판단 없음 · 줄 {_flow.Jobs.Count}");
        l.Add($"가는 요청 {(_flow.InFlight != null ? "#" + _flow.InFlight.Seq + " " + _flow.InFlight.Member : "없음")} · 한 시간 호출 {_flow.CallsInHour(now)}/{JudgeFlow.HourCalls} · 다음 자동 판단 {Math.Max(0, (_flow.NextAllowed(Kind, Main, JudgeWhy.Changed, now) - now) / 60000)}분 뒤");
        foreach (var s in l) AIPlayerSpikeMod.Reply("[시험용] " + s);
    }
}
