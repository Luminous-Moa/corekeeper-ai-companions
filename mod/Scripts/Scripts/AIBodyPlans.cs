// AIBodyPlans — 모드성능 S5 (설계 2026-11-23 5-1): the body side's route searches (AITunnel.PlanJob: the dig walk's next plan,
// its next leg measured ahead, the retreat's old leg, the flight's last way, the move rules' round and the base stop check) as
// jobs of the shared path worker (AIPathWorker) instead of a whole AITunnel.Plan in the frame that asks.
//   - a job is begun with a little work on the spot (SpotMs: a near target is answered at once, as before) and then stepped by
//     the worker each frame in its lane: the combat lane when the member is in a fight (or the job says so; first, it may borrow
//     the preparations' share), else the walk lane (after the combat lane, before the background home maps), in Path(T)
//   - the owner reads Done / Result; while it waits it keeps what it did (the walk on its leg, its previous verdict) or holds
//   - a job dropped (Cancel) is abandoned; one that threw is Failed (the owner falls back to its old way)
// The window bounds every job (AITunnel.PlanBatch: ≤ 81² tiles), so one job is a few frames at most.
// Lines: the PATH 30 s line's tail "body jobs= spot= waitF(p50/max)= ms= max= fails= cancelled=".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal static class AIBodyPlans
{
    public const int StepUnits = 32;
    internal sealed class Ticket
    {
        public AITunnel.PlanJob Job;
        public string Site;          // the call site's name (the PATH tail, TUNNEL-SEG)
        public int2 Start, Target;
        public bool Combat;          // the combat lane whatever the member's state
        public int BeganFrame, Frames;
        public int FightN = -1;
        public float BeganAt;        // 검수 3 M3: its age (a named job not taken goes after NamedMaxSeconds)
        public double Ms;
        public bool Failed, Cancelled;
        public string Error = "";
        public bool Done => Failed || Cancelled || Job == null || Job.IsCompleted;
        public TunnelPlan Result => Failed || Cancelled || Job == null ? null : Job.Result;
        public string Reason => Failed ? Error : Job?.Reason ?? "";
        public string ReasonShape => Failed ? Error : Job?.ReasonShape ?? "";
        public bool Changed => !Failed && Job != null && Job.IsCompleted && Job.Changed;
        public bool UnseenBlocked => !Failed && !Cancelled && Job != null && Job.UnseenBlocked;
        public int WaitFrames => Time.frameCount - BeganFrame;
    }
    internal sealed class State { public readonly List<Ticket> Jobs = new List<Ticket>(); public readonly Dictionary<string, Ticket> Named = new Dictionary<string, Ticket>(StringComparer.Ordinal); public float SweptAt = -999f; }
    private static State S => AIAgent.Cur.Get<State>(AISlot.BodyPlans);

    // the PATH tail (every member)
    private static int _jobs, _spot, _fails, _cancelled;
    private static double _ms, _max, _oneMax;   // 모드성능2 R0: _oneMax — the longest one frame's run of one job (max is a job's sum over its frames)
    private static readonly List<int> _waits = new List<int>();
    internal static string TailAndReset()
    {
        _waits.Sort();
        string w = _waits.Count == 0 ? "-" : $"{_waits[_waits.Count / 2]}/{_waits[_waits.Count - 1]}";
        string t = $"body jobs={_jobs} spot={_spot} waitF={w} ms={_ms:F1} max={_max:F2} fails={_fails} cancelled={_cancelled} oneMax={_oneMax:F2}";
        _jobs = _spot = _fails = _cancelled = 0; _ms = _max = _oneMax = 0; _waits.Clear();
        return t;
    }

    // SpotMs: the work a job may do in the frame that begins it (the walk lane's own budget: a near target at once, as before)
    internal static double SpotMs => AIPrepBudget.Path(AIFrameProf.Period.MedianMs);

    // a job for the current member (AIAgent.Cur); spotMs of work now, the rest on the worker
    internal static Ticket Begin(string site, AITunnel.PlanJob job, int2 start, int2 target, bool combat = false, double spotMs = -1)
    {
        var t = new Ticket { Job = job, Site = site, Start = start, Target = target, Combat = combat, BeganFrame = Time.frameCount, BeganAt = Time.realtimeSinceStartup };
        _jobs++;
        Run(t, spotMs < 0 ? SpotMs : spotMs);
        if (t.Done) { _spot++; Ended(t); }
        else S.Jobs.Add(t);
        return t;
    }
    // a member's job kept by name (the static call sites: the flight's last way, the move rules' round, the base stop check)
    // 검수 3 M3: the table stays small — a named job older than NamedMaxSeconds that no one took (its call site moved on: the tile is
    // no longer asked, the member walked off) is dropped (cancelled if it still runs) and at most NamedMax are kept (the oldest go);
    // a finished job leaves the table when taken, so its search (PlanBatch: the tile facts read) is not held on
    internal const float NamedMaxSeconds = 10f; internal const int NamedMax = 32;
    internal static Ticket Named(string name) { var s = S; Sweep(s, false); return s.Named.TryGetValue(name, out var t) ? t : null; }
    internal static void SetNamed(string name, Ticket t) { var s = S; if (t == null) s.Named.Remove(name); else { s.Named[name] = t; Sweep(s, s.Named.Count > NamedMax); } }
    // every member's named jobs whose name begins with prefix (the move rules' round verdicts cleared: their jobs go with them)
    internal static void DropNamedAll(string prefix)
    {
        foreach (var a in AIAgent.All)
        {
            var s = a.Get<State>(AISlot.BodyPlans);
            _drop.Clear();
            foreach (var kv in s.Named) if (kv.Key.StartsWith(prefix, StringComparison.Ordinal)) _drop.Add(kv.Key);
            foreach (var k in _drop) { CancelIn(s, s.Named[k]); s.Named.Remove(k); }
        }
        _drop.Clear();
    }
    private static readonly List<string> _drop = new List<string>();
    private static void Sweep(State s, bool force)
    {
        float now = Time.realtimeSinceStartup;
        if (!force && now - s.SweptAt < 1f) return;
        s.SweptAt = now;
        _drop.Clear();
        foreach (var kv in s.Named) if (kv.Value == null || now - kv.Value.BeganAt > NamedMaxSeconds) _drop.Add(kv.Key);
        foreach (var k in _drop) { CancelIn(s, s.Named[k]); s.Named.Remove(k); }
        _drop.Clear();
        while (s.Named.Count > NamedMax)
        {
            string old = null; float at = float.MaxValue;
            foreach (var kv in s.Named) if (kv.Value.BeganAt < at) { at = kv.Value.BeganAt; old = kv.Key; }
            CancelIn(s, s.Named[old]); s.Named.Remove(old);
        }
    }
    internal static void Reset()
    {
        var s = S;
        for (int i = 0; i < s.Jobs.Count; i++)
        {
            var t = s.Jobs[i];
            if (t == null || t.Done) continue;
            t.Cancelled = true;
            try { t.Job.Abandon(); } catch (Exception) { }
        }
        s.Jobs.Clear();
        foreach (var kv in s.Named)
        {
            var t = kv.Value;
            if (t == null || t.Done) continue;
            t.Cancelled = true;
            try { t.Job.Abandon(); } catch (Exception) { }
        }
        s.Named.Clear();
    }
    internal static void Cancel(Ticket t) => CancelIn(S, t);
    private static void CancelIn(State s, Ticket t)
    {
        if (t == null || t.Done) return;
        t.Cancelled = true; _cancelled++;
        try { t.Job.Abandon(); } catch (Exception) { }
        s.Jobs.Remove(t);
    }
    private static void Ended(Ticket t)
    {
        _waits.Add(t.Frames);
        if (t.Ms > _max) _max = t.Ms;
    }
    // steps the job until allowMs is used (one step of 32 units is not cut); the ms it took
    private static double Run(Ticket t, double allowMs)
    {
        if (t.Done || allowMs <= 0) return 0;
        var sw = Stopwatch.StartNew();
        t.Frames++;
        try
        {
            using (AIFrameProf.S("tunnel.job"))
            using (AIFrameProf.D("job", t.Site))
                while (!t.Job.Step(StepUnits) && sw.Elapsed.TotalMilliseconds < allowMs) { }
        }
        catch (Exception e)
        {
            t.Failed = true; t.Error = "경로 계산 실패: " + e.GetType().Name; _fails++;
            try { t.Job.Abandon(); } catch (Exception) { }
            AIPlayerSpikeMod.LogError($"body plan ({t.Site}) to ({t.Target.x},{t.Target.y}) failed", e);
        }
        double ms = sw.Elapsed.TotalMilliseconds;
        t.Ms += ms; _ms += ms; if (ms > _oneMax) _oneMax = ms;
        return ms;
    }

    // the worker: does the current member have body jobs, and in which lane
    internal static bool HasWork(out bool combat)
    {
        var s = S; combat = false;
        s.Jobs.RemoveAll(j => j.Done);
        if (s.Jobs.Count == 0) return false;
        combat = AIBrain.InCombatNow || AIBrain.CombatModeOn;
        foreach (var j in s.Jobs) combat |= j.Combat;
        return true;
    }
    // the worker's slice for the current member: its jobs, oldest first, until allowMs is used; the ms it took
    internal static double Work(double allowMs)
    {
        var s = S; double used = 0;
        for (int i = 0; i < s.Jobs.Count && used < allowMs; i++)
        {
            var t = s.Jobs[i];
            used += Run(t, allowMs - used);
            if (t.Done) { Ended(t); s.Jobs.RemoveAt(i); i--; }
        }
        return used;
    }
}
