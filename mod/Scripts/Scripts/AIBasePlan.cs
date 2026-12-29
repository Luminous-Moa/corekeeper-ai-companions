// AIBasePlan — 기지 설계 ①단계 B8a (설계 2026-11-15-기지설계-1단계 design.md 2.1 · 2.3 · 3.6 · 3.7 · 4.1, 9장 B8 줄; plan-b8.md 1.4):
// the world's base design state and its game wiring — one static state a world (as S4's AIBaseArea), the game type that
// drives the base design's Core flow (BasePlanBrain beside S4's world runner, AIBaseArea._flow: one runner, 6.8).
//   the switches   On · DigOn · GroundOn — the one place they are read (Core AIBasePlanFlow.SwitchOn on the file poll thread's
//                  snapshot, AIFileFlags): on unless AIPlayers\baseplan.off (baseplan-dig.off · baseplan-ground.off) is there.
//                  baseplan.off: base-plan.json is not read, no call, no kind registered, no log line — S4 and the members byte for
//                  byte as before (the placed-wall ledger is written anyway: AIPlace.cs, not here). On → off: the two kinds bumped
//                  (an answer on its way comes back late), the brain dropped. The test commands (/ai baseplan …, testcmds.on) work
//                  without the switch as S4's (HEAD 결정 6): their first use marks the world used.
//   Frame          (AIBaseArea.Frame / PlanOnly, before Drive) the brain made and registered on the world's runner, base-plan.json
//                  read (Bad: empty and .bad kept; Future: never written over, nothing judged; Unreadable: again in 5 s), the brain's
//                  look once a second (P1 · P2 · P4: BasePlanLook from LookNow), its notices said in chat, the record saved
//   Pump · Act     (AIBaseArea.Drive) the base design's own request slot (POST /v1/judge, 160 s) and its worker-thread map build;
//                  the JudgeDo of base_plan · farm_plan: Read (the reading member's scope, AIBaseAreaRead.Read — one read start a
//                  frame), Send (AIBasePlanFlow.Body), Accept · StandIn (brain.Done → the judged map file first, then the record)
//   the read       (B7 검수 꼭 1) the input and the look taken in the one frame the read ends (ReadDone): the area-input, S4's inside
//                  of that moment, the dug tiles of the design's dig jobs, the signal pending (brain.SignalOf), the plan before,
//                  NoDig (baseplan-dig.off, HEAD 결정 5). basearea off: the S1 map's base-point zone (HEAD 결정 4: taken as there,
//                  and a map with no base zone is not judged). B8b (Facts, AIBasePlanFacts): the overlay tiles (tilled, crop, not
//                  hoeable, the ground's tileset; frame section baseplan.tiles), CraftableCatalog, PlacedBy, DigFacts (the ledger —
//                  its gone walls dropped first, null while not read or broken —, the remembered walls, the wall tilesets' rows,
//                  the best pickaxe, the immune tiles, the last judged map: PrevCode). KeepWall · UserWall not given (B4's rule)
//   gear           (B8b) every 10 s the best mining item the members in the world carry (review-b8b 확인 2: 20 + the item's own
//                  MiningIncrease, no buff, no member who left): higher than a stuck key's value when it went stuck → released (brain.Gear)
//   BaseMoved      (AIBase.ChangeWorldBase, after S4's line) P2: brain.Moved — its kinds bumped, open dig jobs stopped (moved)
//   HostCommand    '/ai base 설계' (summary) · '/ai base 설계 다시' (P5; within the host gap: the seconds left are told)
//   Command        /ai baseplan judge [member] · show · clear · reload (test commands)
// Player.log lines start with "BASEPLAN".
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Entities;
using UnityEngine;

public static partial class AIBasePlan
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
    /// <summary>The base design's switch (기본 켬, 고침 4 결정 5): on unless AIPlayers\baseplan.off is there. The one reader.</summary>
    public static bool On { get { try { return AIBasePlanFlow.SwitchOn(SwitchDir, AIFileFlags.Exists); } catch { return false; } } }
    /// <summary>Digging to widen (B14's DigAreaSkill; B8a: the judge told it cannot dig): On and no baseplan-dig.off.</summary>
    public static bool DigOn { get { try { return AIBasePlanFlow.SwitchOn(SwitchDir, AIFileFlags.Exists, AIBasePlanFlow.DigOffFile); } catch { return false; } } }
    /// <summary>The ground fix digs new tiles (AIFarmGroundFixRun): On and no baseplan-ground.off. Off: no new tile dug, no beds asked, F6 not for blocks; the pits left are filled whatever it says.</summary>
    public static bool GroundOn { get { try { return AIBasePlanFlow.SwitchOn(SwitchDir, AIFileFlags.Exists, AIBasePlanFlow.GroundOffFile); } catch { return false; } } }
    // ②단계 N5 (5.1): the moves (baseplan-move.off), on unless there — read here only (3판 2.5: baseplan-near.off is gone with the near fill)
    public static bool MoveOn { get { try { return AIBasePlanFlow.SwitchOn(SwitchDir, AIFileFlags.Exists, AIBasePlanFlow.MoveOffFile); } catch { return false; } } }
    /// <summary>S4's runner is driven for the base design: the switch on, or a test command used in this world (HEAD 결정 6).</summary>
    public static bool Wanted => _used || On;
    /// <summary>
    /// review-b8a 확인 1: state left to end — the brain (baseplan.off put in: Off is to run) or the request still on its way (its reply
    /// handed to the runner, late). With basearea off S4 drives the runner for these frames too (PlanOnly).
    /// </summary>
    public static bool Live => _brain != null || _req != null;

    const string Main = AIWorldBaseSet.MainId;
    const float ReadRetrySec = 5f, LookSec = 1f, GearSec = 10f;
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEPLAN " + s);
    static long NowMs => (long)(Time.realtimeSinceStartup * 1000.0);
    // ②단계 N9: the test clock offset ('/ai baseplan clock +25h', testcmds.on only) — a day-old question or a 60 min yes seen without waiting
    static long _clockAdd;
    static long UnixSec => DateTimeOffset.UtcNow.ToUnixTimeSeconds() + _clockAdd;
    internal static long Unix => UnixSec;
    static string Dir(string world) => Path.Combine(Application.persistentDataPath, "AIPlayers", world ?? "");
    public static string InputFileOf(string baseId) => "base-plan-input-" + (baseId ?? Main) + ".json";

    // the world's state (null _brain: none)
    static string _world;
    static BasePlanBrain _brain;
    static AIBasePlanSet _set;
    static bool CurrentWorldLoaded => _brain != null && _set != null && _world == AIPlayerSpikeMod.WorldId;
    static AIBasePlanStore.Load _load = AIBasePlanStore.Load.Unreadable;
    static bool _loaded; static float _retryAt, _lookAt;
    static bool _used;                                  // a test command touched the state (it runs without the switch then)
    static string _pendingJudge;                        // a test judge asked before the runner was there ("" any member)
    static readonly AIBasePlanWrites Writes = new AIBasePlanWrites(Files, Log, AIPlayerSpikeMod.LogError);
    static float _gearAt;                               // B8b: the next gear look (review-b8b 확인 2: no high-water mark — BestPick is of now)

    // ------------------------------------------------------------------ the frame

    /// <summary>
    /// AIBaseArea.Frame (past its loads, before Drive) and AIBaseArea.PlanOnly (basearea off): the brain on the world's runner, the
    /// file, the look once a second, the notices. Nothing (no file, no log) with baseplan.off and no test command.
    /// </summary>
    public static void Frame(World server, JudgeFlow flow)
    {
        try
        {
            bool on = On;
            if (!on && !_used) { if (_brain != null && !OffRestoring()) Off(); return; }   // baseplan.off: nothing (on → off: the kinds bumped, the brain dropped — review-D 꼭3: once a struck object is put back)
            _offSince = -1f; _offHeld.Clear();
            // TPC R2 (8): a test command keeps the runner going with baseplan.off (HEAD 결정 6, testcmds.on only) — the moves still stop as with the switch
            // off (once: open ones dropped, a struck one put back), so a test with baseplan.off sees what play sees
            if (!on)
            {
                if (!_testOffMoves && _set != null)
                {
                    _testOffMoves = true;
                    EndMovesForPlanOff(_set.Find(Main), "test command, baseplan.off");
                }
            }
            else _testOffMoves = false;

            string w = AIPlayerSpikeMod.WorldIdNow;   // null till the hosted world's id is read (not the last world's)
            if (flow == null || string.IsNullOrEmpty(w)) return;
            if (_brain != null && (_world != w || _brain.Flow != flow)) Left(_world != w ? "다른 월드" : "새 실행기");
            if (_brain == null) Enter(w, flow);
            NoteLiveServer(server);
            Writes.Pump();
            float now = Time.realtimeSinceStartup;
            if (!EnsureLoaded(now)) return;
            if (_pendingJudge != null)
            {
                string m = _pendingJudge; _pendingJudge = null;
                if (_set != null) TestJudge(m == "" ? null : m); else AIPlayerSpikeMod.Reply("[시험용] 기지 설계 판단 안 함: base-plan.json이 새 버전이라 읽지 않음");
            }
            AIBaseTidyRun.TellUntold();
            if (on && _set != null && _farmExpandPending && AIBase.BasesLoaded(_world))
            {
                _farmExpandPending = false;
                var el = LookNow();
                SignalLook(server, _set.Find(el.BaseId), el, SignalNow.FarmKey);
            }
            if (on && _set != null && now >= _lookAt && AIBase.BasesLoaded(_world))
            {
                _lookAt = now + LookSec;
                var l = LookNow(); var rec = _set.Find(l.BaseId);
                AIBasePlanPrefs.SyncPrefBase(_set, l.X, l.Y, out int clearedPrefs, out bool prefStamped);
                if (clearedPrefs > 0)
                {
                    Log($"base moved to ({l.X},{l.Y}): cleared {clearedPrefs} host plan pref(s)");
                    AIBaseTidyRun.Tell($"[기지 설계] 본 기지가 옮겨져 이전 기지 배치·밭 선호 {clearedPrefs}건을 비웠어.");
                }
                int rev = rec?.AreaRev ?? 0;
                _brain.Look(rec, l, NowMs);
                if (rec != null && rec.AtPoint(l.X, l.Y)) MoveAskTick(server, rec);   // ②단계 N7: the switch off, the expiry, a question opened
                // the moves' objects watched on their tiles (before the members' ticks: a move handed over is seen by its member this frame)
                if (rec != null && rec.AtPoint(l.X, l.Y)) { try { AIBaseTidyWatch.Watch(server, rec); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move watch failed (the look goes on)", e); } }
                WidenLook(rec, l);   // 기지 넓히기 W2: the dig job's clock (2 min · 30 min), its end told to S4, the dug tiles pinned again once a session
                if (now >= _signalAt) { _signalAt = now + SignalSec; SignalLook(server, rec, l, null); }   // 기지 넓히기 W3 (B13, 4.3): the widen signals counted every 60 s
                if (now >= _gearAt)
                {
                    _gearAt = now + GearSec;
                    _brain.Gear(rec, l, BestPick(server));   // B8b: a better pickaxe → the stuck keys released
                    // B10 (4.2): the farm plan's triggers — F1 · F2 · F6 (the seeds and blocks the members have now)
                    try { _brain.FarmLook(rec, l, () => FarmSeenNow(server), NowMs, () => FirstFarmSoil(server, rec), UnixSec); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm look failed", e); }
                    try { _brain.FarmDeepLook(rec, l, NowMs, UnixSec, () => FirstFarmSoil(server, rec), AIHubPolicyGame.HubOn); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm deep look failed", e); }
                    try { FarmExpandDoneLook(server, rec, l); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm expand done look failed", e); }
                }
                bool changed = _brain.TakeChanged();                 // review-b8a 꼭 1: open dig jobs of another point stopped (B8b: or a gear release)
                if (clearedPrefs > 0 || prefStamped || (rec != null && (rec.AreaRev != rev || changed))) Save(null);   // the record's area_rev taken to this session's (P4 not needed)
            }
            SayNotices();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: frame failed", e); }
    }

    static void Enter(string w, JudgeFlow flow)
    {
        // 기지 넓히기 W3 (B13): the S-slot count is wired (SignalLook · NoteSlot) — its P3 on (review-b9-fix 확인 A kept it off before)
        _world = w; _brain = new BasePlanBrain(flow) { Log = AIPlayerSpikeMod.Log, SlotP3 = true };
        AIBaseArea.BeforeAreaAsk = YieldAsks;   // ②단계 N7 (꼭 N1): the base area question first — an open move question yields
        AttachWidenHooks();
        EnterPlacementSession();
        _set = null; _loaded = false; _retryAt = 0; _lookAt = 0;
        ResetFarmDeepSavedApplied();
        Writes.OnSaved = OnPlanSaved;
        EnterJudgeSession();
        if (!_brain.Registered) AIPlayerSpikeMod.LogError("baseplan: base_plan · farm_plan not registered on the world's runner", null);
        Log($"world {w}: base design on{(On ? "" : " (test command, baseplan.off)")}{(DigOn ? "" : " · digging off (baseplan-dig.off)")}");
    }

    // on → off (baseplan.off put in, no test command): the two kinds bumped (an answer on its way comes back late — the request
    // slot is kept so its reply reaches the runner), what waits saved at once, the brain dropped
    // review-D 꼭3 · review-C 확인8: baseplan.off put in — the moves ended at once as with baseplan-move.off (SwitchOff: open ones dropped, a
    // struck or carried one to be put back on its own tile); the state kept (no look, no judgement, no question) while that object is put
    // back, 10 min at most — then dropped as before (the file keeps the move in restore: put back when the switch is on again)
    static readonly List<(string member, string item)> _offHeld = new List<(string member, string item)>();
    const float OffRestoreSec = 1800f;   // review-CD2 확인5: 30 min — past the put-back's own tries (1 · 3 · 10 min)
    static float _offSince = -1f; static bool _testOffMoves;
    static bool OffRestoring()
    {
        try
        {
            var rec = _set?.Find(Main);
            float now = Time.realtimeSinceStartup;
            if (_offSince < 0f)
            {
                _offSince = now;
                EndMovesForPlanOff(rec, AIBasePlanFlow.OffFile);
            }
            Writes.Pump();
            if (rec != null && rec.Moves.Exists(AIBasePlanMove.Going) && now - _offSince < OffRestoreSec) return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: off restore failed (dropped)", e); }
        _offSince = -1f;
        return false;
    }

    static void Off()
    {
        var f = _brain.Flow;
        int ended = f.Bump(AIBasePlanFlow.BasePlan.Name, null, "baseplan off") + f.Bump(AIBasePlanFlow.FarmPlan.Name, null, "baseplan off");
        // review-C 확인8: baseplan.off is the move switch off too (5.1) — open moves dropped, questions closed, a struck one put back (written)
        var rec = _set?.Find(Main);
        // review-CD2 확인5: what is still carried when the state goes stays out of the deposits and placing (till the switch is on again)
        _offHeld.Clear();
        if (rec != null) foreach (var m in rec.Moves) if (AIBasePlanMove.Held(m)) _offHeld.Add((m.Carrier != "" ? m.Carrier : m.Worker, m.Item));
        EndMovesForPlanOff(rec, AIBasePlanFlow.OffFile);
        Log($"switched off (baseplan.off): {ended} judgement(s) ended, state dropped");
        Drop(false);
    }

    /// <summary>AIBaseArea.Leave (the world left, another world): the record written at once, the request let go, the state dropped.</summary>
    public static void Left(string why)
    {
        AIPlacedWallBook.FlushNow();   // B8b (plan-b8 1.1 (마)): the placed-wall ledger's waiting batch written at once (it is written with baseplan.off too)
        _clockAdd = 0;   // review-D 확인10: the test clock does not outlive the world it was moved in
        if (_brain == null && _req == null) return;
        Log($"world {_world}: state dropped ({why})");
        Drop(true);
    }

    static void Drop(bool letRequestGo)
    {
        Writes.FlushPending();
        if (letRequestGo) ReleaseJudgeRequest();
        _brain = null; _world = null; _set = null; _loaded = false; _used = false; _pendingJudge = null;
        ResetFarmDeepSavedApplied();
        LeaveJudgeSession();
        _gearAt = 0;
        LeaveWidenSession();
        LeavePlacementSession();
    }

    // ------------------------------------------------------------------ base-plan.json (2.1)

    static AIBaseAreaFiles Files() => new AIBaseAreaFiles
    {
        Exists = File.Exists, Read = p => File.ReadAllText(p, Encoding.UTF8),
        Write = (p, t) => { Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllText(p, t, new UTF8Encoding(false)); },
        Replace = (tmp, p) => File.Replace(tmp, p, null),
        Move = (a, b) => { if (File.Exists(b)) File.Delete(b); File.Move(a, b); },
        Log = s => AIPlayerSpikeMod.Log(s),
    };

    // read once a world: Read · None · Bad (an empty set, .bad kept) go on; Unreadable: read again in 5 s; Future: nothing judged,
    // never written over
    static bool EnsureLoaded(float now)
    {
        if (_loaded) return true;
        if (now < _retryAt) return false;
        string path = Path.Combine(Dir(_world), AIBasePlanSet.FileName);
        var warnings = new List<string>();
        _load = AIBasePlanStore.TryLoad(path, Files(), out _set, warnings);
        if (_load == AIBasePlanStore.Load.Unreadable) { _retryAt = now + ReadRetrySec; return false; }
        _loaded = true;
        SeedFarmDeepSavedApplied(_set);
        foreach (var w in warnings) Log(w);
        Log(_load == AIBasePlanStore.Load.Future ? $"read {path}: a newer version — not judged, never written over"
            : $"read {path}: {_set.Bases.Count} base(s){(_load == AIBasePlanStore.Load.None ? " (none yet)" : _load == AIBasePlanStore.Load.Bad ? " (broken: kept as .bad, starts empty)" : "")}");
        return true;
    }

    // the text made here (the game thread); one writing at a time on a worker thread, the judged map file first, then
    // base-plan.json; a writing asked for while one goes on: only the last one waits (as S4's Save)
    static void Save(BasePlanJudgeMap judged)
    {
        _mrFrame = -1;   // review-D 확인7: the frame's move record read again (a new record may be in)
        if (_set == null || _load == AIBasePlanStore.Load.Unreadable || _load == AIBasePlanStore.Load.Future) { Log("not saved: base-plan.json did not read (not written over)"); return; }
        string dir = Dir(_world);
        string mapPath = null, mapText = null;
        if (judged?.Input?.Area != null) { mapPath = Path.Combine(dir, InputFileOf(judged.Input.Area.baseId)); mapText = AreaInput.Write(judged.Input.Area); _before[judged.Input.Area.baseId ?? Main] = judged.Input.Area; }
        Writes.Save(mapPath, mapText, Path.Combine(dir, AIBasePlanSet.FileName), _set.Write());
    }

    // ------------------------------------------------------------------ the look (B7 BasePlanLook; B9 uses it too)

    /// <summary>
    /// What the base is now: the switch, the main base point, S4 on · its record's source · Rev · inside (a snapshot of this
    /// moment), S1Zone with basearea off (HEAD 결정 4: taken as there — the read's map decides). BaseId is never null (검수 G-a).
    /// </summary>
    public static BasePlanLook LookNow()
    {
        var mb = AIBase.WorldBase();
        bool areaOn = AIBaseArea.On;
        var r = areaOn ? AIBaseArea.Range(Main) : null;
        return new BasePlanLook
        {
            On = On, BaseId = Main ?? "base", X = mb.set ? mb.x : 0, Y = mb.set ? mb.y : 0,
            AreaOn = areaOn, AreaSource = r?.Source, AreaRev = AIBaseArea.Rev, S1Zone = !areaOn,
            DigOn = DigOn,                       // 기지 설계 B7 재검수 HEAD 결정 5: a key stuck by baseplan-dig.off is released when it is gone
            InRange = r != null ? (Func<int, int, bool>)r.IsInside : null,
            Ledger = PlacedLedger(),   // P4: a placed slot out of the range counts when an AI member's (AIBasePlan.Judge.cs; never throws)
        };
    }

    // ------------------------------------------------------------------ the base moved (P2, 2장 (나))

    /// <summary>
    /// AIBase.ChangeWorldBase on MoveMain, after S4's AIBaseArea.BaseMoved (whose T2 already ends every kind's job of the base):
    /// brain.Moved — base_plan · farm_plan bumped (with basearea off S4 ends nothing), the open dig jobs stopped (moved), the
    /// pending signal forgotten, the new point's P1 once on the host gap. review-b8a 꼭 1: whatever the switch — with a brain and
    /// its record read the jobs stop here; with none (baseplan.off, not entered, not read yet) the next look stops the open dig jobs
    /// of the old point's record (Core BasePlanBrain.Look) and Apply never carries them open to the new point's.
    /// </summary>
    public static void BaseMoved(int x, int y)
    {
        if (_brain == null || _set == null)
        {
            if (On || _used) Log($"base moved to ({x},{y}): not read yet — the old point's open dig jobs stop at the next look");
            return;
        }
        var rec = _set.Find(Main);
        // X11 (review-impl1 하10, plan-6 3.1 · 3.4): a job after its dig stopped by the move — its open tiles (R, door spots) told once
        var moveOpen = AIBaseWiden.OpenAtStop(rec, _widen);
        if (moveOpen.Count > 0) { Log($"base moved: {moveOpen.Count} tile(s) of the widen left open"); AIBaseTidyRun.Tell(AIBaseWiden.MovedText(moveOpen)); }
        int waits = AIBaseWiden.WaitMoved(rec);   // X7 (review 하12, plan-6 3.7): the old point's open exits forgotten, told once
        if (waits > 0) { Log($"base moved: {waits} door_wait spot(s) of the old point forgotten"); AIBaseTidyRun.Tell($"[기지 설계] 옛 기지의 열어 둔 출구 {waits}곳은 그대로야 — 직접 막아 줘."); }
        int ended = _brain.Moved(rec, Main, UnixSec);
        if (rec != null) foreach (var md in rec.Digs) if (!md.Open) _widen.SealEnded(md.Id, UnixSec);   // 고침4 검수 하1: the jobs the move stopped — their seal walls end as WidenEnded does
        AIBasePlanPrefs.SyncPrefBase(_set, x, y, out int clearedPrefs, out bool stamped);
        if (clearedPrefs > 0)
        {
            Log($"base moved to ({x},{y}): cleared {clearedPrefs} host plan pref(s)");
            AIBaseTidyRun.Tell($"[기지 설계] 본 기지가 옮겨져 이전 기지 배치·밭 선호 {clearedPrefs}건을 비웠어.");
        }
        Log($"base moved to ({x},{y}): {ended} judgement(s) ended");
        if (rec != null || clearedPrefs > 0 || stamped) Save(null);
    }

    static void SyncPrefsForPoint(int x, int y)
    {
        if (_set == null) return;
        AIBasePlanPrefs.SyncPrefBase(_set, x, y, out int cleared, out bool stamped);
        if (cleared > 0)
        {
            Log($"base moved to ({x},{y}): cleared {cleared} host plan pref(s)");
            AIBaseTidyRun.Tell($"[기지 설계] 본 기지가 옮겨져 이전 기지 배치·밭 선호 {cleared}건을 비웠어.");
        }
        if (cleared > 0 || stamped) Save(null);
    }

    public static List<BasePlanPrefView> ReportPrefs(bool basesLoaded, int baseX, int baseY)
    {
        if (!On || !CurrentWorldLoaded || !basesLoaded) return null;
        if (_set.Prefs.Count == 0 || (_set.HasPrefBase && (_set.PrefBaseX != baseX || _set.PrefBaseY != baseY))) return null;
        return _set.PrefViews();
    }

    public static bool ApplyMemberPlanPref(World server, PlanPrefInput input, out PlanPrefApplyResult result, out string redesignNote, out bool redesignTried, out string blockWhy)
    {
        result = new PlanPrefApplyResult();
        redesignNote = "";
        redesignTried = false;
        blockWhy = null;
        if (input == null) return false;
        if (!On) { blockWhy = "기지 설계가 꺼져 있어(baseplan.off) 선호를 저장하지 못함"; return false; }
        if (_load == AIBasePlanStore.Load.Future && _world == AIPlayerSpikeMod.WorldId) { blockWhy = "기지 설계: base-plan.json이 새 버전이라 읽거나 고치지 않음"; return false; }
        if (!CurrentWorldLoaded || !AIBase.BasesLoaded(_world)) { blockWhy = "기지 설계: 아직 읽지 못함(조금 뒤 다시)"; return false; }
        var l = LookNow();
        AIBasePlanPrefs.SyncPrefBase(_set, l.X, l.Y, out int clearedMoved, out bool stamped);
        if (clearedMoved > 0)
        {
            Log($"base moved to ({l.X},{l.Y}): cleared {clearedMoved} host plan pref(s)");
            AIBaseTidyRun.Tell($"[기지 설계] 본 기지가 옮겨져 이전 기지 배치·밭 선호 {clearedMoved}건을 비웠어.");
        }
        result = AIBasePlanPrefs.Apply(_set, input, l.X, l.Y);
        if (result.Changed || clearedMoved > 0 || stamped) Save(null);

        if (!string.IsNullOrWhiteSpace(input.Redesign))
        {
            string normRedesign = AIBasePlanPrefs.NormalizeRedesign(input.Redesign);
            string rawLow = input.Redesign.Trim().ToLowerInvariant();
            if (normRedesign == null)
            {
                if (rawLow != "none")
                    result.Errors.Add($"모르는 redesign 값 '{input.Redesign}'(base·farm·both)");
            }
            else
            {
                long now = NowMs;
                bool wantBase = normRedesign == "base" || normRedesign == "both";
                bool wantFarm = normRedesign == "farm" || normRedesign == "both";
                bool baseTried = false;
                string baseNote = null;
                if (wantBase)
                {
                    var tr = _brain.PlanPrefBase(l, now, reread: true);
                    Log($"plan_pref base redesign: {tr}");
                    baseTried = tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted || tr == JudgeTrig.Merged;
                    if (baseTried) redesignTried = true;
                    baseNote = PlanPrefBaseWords(tr, l, now);
                }
                bool farmTried = false;
                bool farmDeferredToBase = false;
                string farmNote = null;
                if (wantFarm)
                {
                    farmNote = RequestMemberFarmRedesign(server, l, now, reread: true, alsoBase: baseTried, out farmTried, out farmDeferredToBase);
                    if (farmTried) redesignTried = true;
                }
                redesignNote = AIBasePlanPrefs.ResolveRedesignResults(
                    wantBase, baseTried, baseNote,
                    wantFarm, farmTried, farmNote,
                    farmDeferredToBase, result.Changed || result.Tried,
                    result.Errors);
            }
        }
        return true;
    }

    static string PlanPrefBaseWords(JudgeTrig? tr, BasePlanLook l, long now)
    {
        long left = Math.Max(1, (_brain.Flow.NextAllowed(AIBasePlanFlow.BasePlan, l.BaseId, JudgeWhy.HostAgain, now) - now + 999) / 1000);
        switch (tr)
        {
            case JudgeTrig.Later: return $"기지 설계: 방금 판단했음({left}초 뒤 다시 설계함)";
            case JudgeTrig.Merged: return "기지 설계: 진행 중인 판단에 합쳐 다시 설계함";
            case JudgeTrig.Limited: return $"기지 설계: 이번 한 시간 판단 {AIBasePlanFlow.HourJudges}번을 다 써서 지금은 못 함";
            case JudgeTrig.Refused: case null: return "기지 설계: 판단을 받지 못함";
            default: return "기지 설계 다시 요청함";
        }
    }

}
