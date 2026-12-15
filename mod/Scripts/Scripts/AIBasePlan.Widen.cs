using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;
using UnityEngine;

public static partial class AIBasePlan
{
    // ------------------------------------------------------------------ 기지 넓히기 W2 (plan 2.1 · 2.4 · 2.8 · 2.9): the widen dig run reads the design through these

    static readonly WidenState _widen = new WidenState();
    static readonly Dictionary<string, BasePlanInput> _digInput = new Dictionary<string, BasePlanInput>(StringComparer.Ordinal);   // job id → the input it is dug on (map + facts)
    static long _widenSince;                        // the session's first widen look (unix): the 30 min no_worker clock counts from it at most (D5)
    static bool _repinned;                          // the dug tiles handed to S4 again once a session (6A.7: PinTiles is idempotent)
    static readonly Dictionary<string, float> _farmWaiter = new Dictionary<string, float>(StringComparer.Ordinal);   // member → when its farm goal last had no tile left (FarmWidenLine)
    internal static WidenState Widen => _widen;

    static void AttachWidenHooks()
    {
        AIBaseArea.OpenDigs = OpenDigsHook; AIBaseArea.DugRuns = DugRunsHook;
    }

    static void LeaveWidenSession()
    {
        AIBaseArea.OpenDigs = null; AIBaseArea.DugRuns = null;
        _widen.Clear();
        _digInput.Clear();
        _widenSince = 0;
        _repinned = false;
        _farmWaiter.Clear();
        _widenDirty = false;
        _widenSaveAt = 0;
        AIBaseWidenStoreRun.Forget();
    }

    static void RememberJudgedDig(BasePlanRecord rec, BasePlanJudgeMap read)
    {
        foreach (var d in rec.Digs)
            if (!d.Open) _digInput.Remove(d.Id);
        var made = rec.Digs.Count > 0 ? rec.Digs[rec.Digs.Count - 1] : null;
        if (made != null && made.Open && read?.Input?.DigFacts != null && !_digInput.ContainsKey(made.Id)) _digInput[made.Id] = read.Input;
    }

    /// <summary>The main base's record of this base point while the switch is on (null otherwise) — the widen run takes its job from it.</summary>
    internal static BasePlanRecord WidenRecord() => MoveRecord();
    // a tile dug is saved in a 5 s batch (2.2 5; the look writes what waits); any other change at once
    static float _widenSaveAt; static bool _widenDirty;
    /// <summary>A job's step changed: logged and saved (progress: a tile dug — the ① rules' wait tick, the craft step's clock sees progress).</summary>
    internal static void WidenChanged(string what, bool progress = false)
    {
        Log(what);
        if (progress) _waitTicks++;
        AIBasePlanPlace.SlotFreed();   // 기지 설계 3판 검수 중요 1: a dug tile or a job's step may make a slot usable — the deferrals with a slot now end
        if (_set == null) return;
        if (progress && Time.realtimeSinceStartup < _widenSaveAt) { _widenDirty = true; return; }
        _widenSaveAt = Time.realtimeSinceStartup + 5f; _widenDirty = false;
        Save(null);
    }
    /// <summary>A job ended (done · stopped): S4's dug tiles written at once (DigEnded), the input let go.</summary>
    internal static void WidenEnded(BasePlanDig d)
    {
        if (d == null) return;
        Log($"dig {d.Id} ended {d.State}{(d.StopWhy != "" ? " " + d.StopWhy : "")} — {AIBaseWiden.Line(d)}, skipped {d.Skip.Count}");
        AIBaseArea.DigEnded(Main, "dig:" + d.Id);
        _widen.SealEnded(d.Id, UnixSec);   // 고침4: its seal walls stay dig-fill cells of the walks SealWallKeepSeconds more
        _digInput.Remove(d.Id);
        if (_set != null) Save(null);
    }
    internal static void DigInputDrop(string id) => _digInput.Remove(id ?? "");
    /// <summary>6.6: dug tiles of a job into S4's range at once (its pins, Rev + 1; the same tiles again change nothing).</summary>
    internal static void PinDug(BasePlanDig d, IList<(int y, int x0, int x1)> runs) { if (d != null && runs != null && runs.Count > 0) AIBaseArea.PinTiles(Main, runs, "dig:" + d.Id); }
    /// <summary>기지 넓히기 1차 X3 (plan-6 3.3): the base now for the seal — S4's inside (basearea on) ∪ every job's dug tiles.</summary>
    internal static HashSet<(int x, int y)> WidenBaseNow()
    {
        var s = new HashSet<(int x, int y)>();
        var r = AIBaseArea.On ? AIBaseArea.Range(Main) : null;
        if (r != null) s.UnionWith(r.Inside);
        if (_set != null) foreach (var t in AIBaseWiden.Tiles(_set.DugRuns(Main))) s.Add(t);
        return s;
    }
    /// <summary>기지 넓히기 1차 X5 (plan-6 3.9 결정 22, behind SealFlow): how many of a natural wall block T1 leaves in member's bag (0: not a wall block, the flag off, no job).</summary>
    internal static int WidenKeep(string member, ObjectID item)
    {
        if (!AIBaseWiden.SealFlow || !AIBaseWidenSteps.IsWallItem(item)) return 0;
        var ws = _widen;
        return AIBaseWiden.KeepFor(MoveRecord(), ws, member, d => ws.SealLeft.TryGetValue(d.Id, out int n) ? n : 0);
    }
    /// <summary>기지 넓히기 1차 X5 (plan-6 3.9): a design slot of the 블록 chest (Use 블록) on t / any design slot on t.</summary>
    internal static bool BlockSlotAt(Unity.Mathematics.int2 t) { var rec = MoveRecord(); return rec != null && rec.Slots.Exists(s => s.Use == AIBasePlanNear.Block && s.Covers(t.x, t.y)); }
    internal static bool SlotAt(Unity.Mathematics.int2 t) { var rec = MoveRecord(); return rec != null && rec.Slots.Exists(s => s.Covers(t.x, t.y)); }
    /// <summary>기지 넓히기 1차 X3 (plan-6 3.3 '막은 뒤 S4'): the walls a seal placed into S4's edge.</summary>
    internal static void WidenReedge(BasePlanDig d, IList<(int x, int y)> walls) { if (d != null) AIBaseArea.Reedge(Main, walls, "seal:" + d.Id); }
    /// <summary>2.4 (the placing hook): the tiles still reserved by widening (null: none).</summary>
    public static HashSet<(int x, int y)> DigTodo()
    {
        var rec = MoveRecord();
        if (rec == null) return null;
        HashSet<(int x, int y)> s = null;
        foreach (var d in rec.Digs)
        {
            if (!d.Open || d.Todo.Count == 0) continue;
            if (s == null) s = new HashSet<(int x, int y)>();
            s.UnionWith(AIBaseWiden.Tiles(d.Todo));
        }
        // 기지 넓히기 1차 X3 (plan-6 3.12 하8): the jobs after their dig — door spots, pull tiles, the last counted R — and the record's door_wait spots
        var after = AIBaseWiden.NoPlaceTiles(rec, _widen);
        if (after.Count > 0) { if (s == null) s = new HashSet<(int x, int y)>(); s.UnionWith(after); }
        return s;
    }
    internal static bool DiggingAccess(BasePlanSlot slot) => AIBaseWiden.DiggingAccess(MoveRecord(), slot);
    internal static (int dug, int all, int progress) SlotDigProgress(IList<BasePlanSlot> slots, ICollection<BasePlanSlot> accessBlocked) =>
        AIBaseWiden.SlotDigProgress(MoveRecord(), _widen, slots, accessBlocked);
    /// <summary>A member's mining damage now (20 bare hands + its best pickaxe, its lasting gear) — the widen pick's per member value.</summary>
    internal static int PickOf(World server, Entity player) => OwnedPick(server, player);
    internal static int BestPickNow(World server) => BestPick(server);
    /// <summary>A member's farm goal had no tile left to till in the last 15 s (the S-farm key's waiting worker, H1).</summary>
    internal static bool FarmWaiting(string member) => member != null && _farmWaiter.TryGetValue(member, out float t) && Time.realtimeSinceStartup - t <= 15f;

    /// <summary>
    /// The input a dig job is dug on: the one its answer was checked on (memory); else the last judged map (memory or its file) read
    /// again with the facts of now (FactsRead: the ledger, the wall rows, the overlay — a restart, the test command). null: none.
    /// </summary>
    internal static BasePlanInput DigInput(World server, Entity player, BasePlanDig d)
    {
        if (d == null || _set == null || _world == null) return null;
        if (_digInput.TryGetValue(d.Id, out var had) && had?.DigFacts != null) return had;
        _before.TryGetValue(Main, out var a);
        if (a == null) a = Before(Path.Combine(Dir(_world), InputFileOf(Main)));
        if (a == null) { Log($"dig {d.Id}: no judged map to dig on"); return null; }
        var input = new BasePlanInput { Area = a };
        var r = AIBaseArea.On ? AIBaseArea.Range(Main) : null;
        if (r != null) input.Range = new HashSet<(int x, int y)>(r.Inside);
        foreach (var run in _set.DugRuns(Main)) for (int x = Math.Min(run.x0, run.x1); x <= Math.Max(run.x0, run.x1); x++) input.Dug.Add((x, run.y));
        try { using (AIFrameProf.S("baseplan.tiles")) FactsRead(input, a, new JudgeJob { BaseId = Main }, server, player); }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"baseplan: dig {d.Id} facts failed (not dug now)", e); return null; }
        if (input.DigFacts == null) return null;
        _digInput[d.Id] = input;
        // 기지 넓히기 1차 X1 (plan-6 3.1 exits0 · parts0 '옛 파일일 때'): an old job still digging takes the doors standing now (base0 · area: its stand-ins)
        if (_set.Find(Main)?.Digs.Contains(d) == true && AIBaseWiden.OldDoors(d, input))   // the test command's new job (not in the record yet): its own Snapshot
            WidenChanged($"BASEWIDEN dig {d.Id}: exits0 {d.Exits0.Count} · parts0 {d.Parts0.Count} (an old job's doors read now)");
        return input;
    }

    // S4 6.7's hooks while the base design is on: the doing jobs and every dug run of the base (the record as read; none: empty)
    static IList<OpenDig> OpenDigsHook(string baseId) => _set != null && _world == AIPlayerSpikeMod.WorldId ? _set.OpenDigs(baseId ?? Main) : new List<OpenDig>();
    // Seal walls of active or recently ended widen jobs for the current world (null outside an active session).
    internal static HashSet<(int x, int y)> SealWallsHook() => _set != null && _world == AIPlayerSpikeMod.WorldId ? _widen.SealWallsNow(UnixSec, id => _set.Find(Main)?.Dig(id)?.Open == true) : null;
    static IList<(int y, int x0, int x1)> DugRunsHook(string baseId) => _set != null && _world == AIPlayerSpikeMod.WorldId ? _set.DugRuns(baseId ?? Main) : new List<(int y, int x0, int x1)>();

    // each look: the open job's clock (Core AIBaseWiden.Clock: paused 2 min, stopped no_worker 30 min — digging off: open), its end told to
    // S4; once a session the dug tiles of every job handed to S4 again (6A.7: a session cut before S4 saved them)
    static void WidenLook(BasePlanRecord rec, BasePlanLook l)
    {
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return;
        long unix = UnixSec;
        if (_widenSince == 0) _widenSince = unix;
        if (_widenDirty && Time.realtimeSinceStartup >= _widenSaveAt) { _widenDirty = false; _widenSaveAt = Time.realtimeSinceStartup + 5f; Save(null); }
        if (!_repinned && AIBaseArea.On)
        {
            _repinned = true;
            foreach (var d in rec.Digs) PinDug(d, d.Dug);
        }
        var job = AIBaseWiden.Job(rec);
        if (job == null) return;
        string ch = AIBaseWiden.Clock(job, _widen, unix, DigOn, _widenSince, rec);   // X7 (review 꼭1): the record — door / store time-outs write door_wait · door_store
        if (ch == "") return;
        Log($"dig {job.Id} {ch} ({AIBaseWiden.Line(job)})");
        string tell = AIBaseWiden.ClockText(job, ch);   // X7 (review 하11, plan-6 3.11): the time-outs told
        if (tell != "") AIBaseTidyRun.Tell(tell);
        if (ch == AIBaseWiden.PhSeal && AIBaseWiden.DigEndWhy(job) is string why && why != "") AIBaseWidenRun.DigEnded(job, why);   // 1차 X6 (3.11): the dig ended midway, the seal goes on
        if (!job.Open) WidenEnded(job); else Save(null);
    }

    public const string DigHelp = "/ai base 캐기 · /ai base 캐기 멈춤";

    /// <summary>2.8 '/ai base 캐기 [멈춤]' (AIBase.Command, only with the switch on): the open job's state, or every open job stopped (host: no try; the dug tiles stay in the base).</summary>
    public static void DigHostCommand(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 4 ? parts[3] : "";
        if (!CurrentWorldLoaded) { AIPlayerSpikeMod.Reply("기지 넓히기: 아직 읽지 못함(조금 뒤 다시)"); return; }
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (sub == "멈춤" || sub == "멈춰" || sub == "그만")
        {
            // 1차 X6 (plan-6 3.1 P3): a job still digging with dug tiles ends its dig and seals (a second stop stops that) — WidenEnded only for those stopped
            var sealedNow = new List<string>();
            var openLeft = AIBaseWiden.OpenAtStop(rec, _widen);
            var ids = AIBaseWiden.HostStop(rec, _widen, UnixSec, sealedNow);
            foreach (var id in ids) { Log($"dig {id} stopped by the host"); WidenEnded(rec.Dig(id)); }
            foreach (var id in sealedNow) Log($"dig {id}: its dig stopped by the host — sealed now");
            if (ids.Count + sealedNow.Count > 0) Save(null);
            AIPlayerSpikeMod.Reply(AIBaseWiden.StopText(AIBaseWiden.DugOf(rec, sealedNow) + AIBaseWiden.DugOf(rec, ids), sealedNow, ids, openLeft.Count, openLeft));
            return;
        }
        var job = AIBaseWiden.Job(rec);
        AIPlayerSpikeMod.Reply((job == null ? "기지 넓히기: 캐는 일감 없음" : $"기지 넓히기: {job.State} " + AIBaseWiden.ShowLine(job, rec, _widen.SealLeft.TryGetValue(job.Id, out int sl) ? sl : -1, _widen.Worker(job.Id), UnixSec)) + (DigOn ? "" : " · 캐기 꺼짐(baseplan-dig.off)") + " · " + DigHelp);
    }

    // 기지 넓히기 W4: the open dig job in show and the host's summary — its state, progress, worker ("" none)
    static string WidenShow(BasePlanRecord rec) { var j = AIBaseWiden.Job(rec); if (j == null) return ""; string w = _widen.Worker(j.Id); return $"({j.Id} {j.State} {AIBaseWiden.Line(j)}{(w != null ? " · 일꾼 " + w : "")}{(j.Skip.Count > 0 ? $" · 건너뜀 {j.Skip.Count}" : "")})"; }
}
