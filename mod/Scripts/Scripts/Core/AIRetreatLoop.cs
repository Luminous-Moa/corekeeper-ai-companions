// AIRetreatLoop — the count of low-health retreats because of one enemy that does not target this character. Unity-free
// (Tools/core-tests RetreatLoopTests). The step rules' R1 (StepScriptState.Interrupts) notes each retreat it starts while
// Careful and not already fleeing (retreat, away:near, away:far); after LoopMax of them because of the same enemy, the next
// such R1 asks for a fight with it instead (FightAsk). S/AIApproachRules.cs Frame answers: the fight starts; not now (not asked
// again before the next counted retreat); or refused (boss, a kind the script does not take, after a mate — not asked again
// until the count goes). One per character and world (AIApproachRules.Run). An enemy is keyed by its entity index and version.
// The count of an enemy goes when it is dead (read directly; where that cannot be read: gone from a place well inside the view
// it was seen at on the step build just before), when the health is back at FleeHpEnd (on any frame), ClearSeconds after its last retreat,
// and when its fight starts. An enemy only out of view keeps its count.
using System;
using System.Collections.Generic;

public sealed class RetreatLoop
{
    public const int LoopMax = 3;               // retreats because of one enemy before the next R1 fights it instead
    public const float ClearSeconds = 120f;     // the count of an enemy goes this long after its last retreat
    public const float NoteGapSeconds = 3f;     // = StepScriptParams.RetreatHoldSeconds: a retreat picked again this soon is the same one
    public const float AskSeconds = 2f;         // an ask not judged this long is dropped (asked afresh by the next R1)
    public const float ViewMargin = 2f;         // tiles inside the view edge: an enemy gone from its last place there is dead, not walked off

    public static long Key(int index, int version) => ((long)index << 32) | (uint)version;
    public static int Idx(long key) => (int)(key >> 32);

    sealed class Entry { public int N; public float LastAt; public string Name = ""; public bool HasPos; public float X, Y; public int SeenTick = -1; }
    readonly Dictionary<long, Entry> _by = new Dictionary<long, Entry>();
    readonly HashSet<long> _refused = new HashSet<long>();
    readonly HashSet<long> _waitNote = new HashSet<long>();   // answered "not now": not asked again before its next counted retreat
    readonly List<(long e, string why)> _gone = new List<(long, string)>();
    int _tick;

    public long FightAsk { get; private set; } = -1;   // the enemy key a fight is asked with; -1 none
    public float AskAt { get; private set; } = -1f;
    public Action<string> Log;                          // the lines (the game: AIPlayerSpikeMod.Log; null: none)
    // the character runs from a danger now (set by the R1 that starts a retreat; cleared when that danger ends, or when a
    // decision takes no retreat — waits, eats or goes back to work — while no retreat or keep-away skill runs) — one per
    // character: an area that goes on picking retreat rows keeps it, one that judges the danger ended (8 tiles) ends it
    public bool Fleeing;

    // anything to clear when the health is back (the frame's check costs nothing without it)
    public bool Any => Fleeing || _by.Count > 0 || _refused.Count > 0 || _waitNote.Count > 0 || FightAsk >= 0;

    public int Count(long e) => _by.TryGetValue(e, out var x) ? x.N : 0;
    public bool Refused(long e) => _refused.Contains(e);
    public bool WaitsNote(long e) => _waitNote.Contains(e);
    public float SinceLast(long e, float now) => _by.TryGetValue(e, out var x) ? now - x.LastAt : -1f;

    // a retreat started by R1 because of enemy e; returns its count
    public int Note(long e, string name, string kind, float now)
    {
        if (e < 0) return 0;
        if (!_by.TryGetValue(e, out var x)) _by[e] = x = new Entry();
        else if (x.N > 0 && now - x.LastAt > ClearSeconds) x.N = 0;
        if (x.N > 0 && now - x.LastAt < NoteGapSeconds) return x.N;
        x.N++; x.LastAt = now; x.Name = name ?? ""; x.SeenTick = _tick;
        _waitNote.Remove(e);
        Log?.Invoke($"R1 loop e={Idx(e)} {x.Name} n={x.N}/{LoopMax} (물러남 {kind})");
        return x.N;
    }

    // a counted enemy seen on the step build now being ticked, and where
    public void See(long e, float x, float y)
    {
        if (_by.TryGetValue(e, out var en)) { en.HasPos = true; en.X = x; en.Y = y; en.SeenTick = _tick + 1; }
    }

    // the next R1 because of e fights it instead of retreating
    public bool FightDue(long e, float now)
    {
        if (e < 0 || _refused.Contains(e) || _waitNote.Contains(e) || !_by.TryGetValue(e, out var x)) return false;
        if (now - x.LastAt > ClearSeconds) { Clear(e, "2분 지남"); return false; }
        return x.N >= LoopMax;
    }

    // a fight with e asked (an ask of it already waiting is kept with its time)
    public void Ask(long e, float now)
    {
        if (FightAsk != e) { FightAsk = e; AskAt = now; }
    }

    // an ask not judged within AskSeconds (the combat mode came on meanwhile, …) goes; the next R1 asks afresh
    public void DropStale(float now)
    {
        if (FightAsk < 0 || now - AskAt <= AskSeconds) return;
        Log?.Invoke($"R1 loop e={Idx(FightAsk)} ask dropped — not judged within {AIFmt.F(AskSeconds, 0)}s");
        FightAsk = -1; AskAt = -1f;
    }

    // the answer to the ask: took — the fight started (the count goes); refuse — not fought, not asked again until the count
    // goes; neither (not now) — not asked again before its next counted retreat (no standing on every decision while it lasts)
    public void Answer(long e, bool took, bool refuse)
    {
        if (FightAsk == e) { FightAsk = -1; AskAt = -1f; }
        if (took) Clear(e, "싸움 시작");
        else if (refuse) _refused.Add(e);
        else _waitNote.Add(e);
    }

    // every step build: recovered (health ≥ FleeHpEnd) — every count goes and the flee ends; a counted enemy not in seen: dead
    // when alive says so (1 alive, 0 dead, -1 cannot read); where it cannot be read, dead only when it was seen on the step
    // build just before at a place ViewMargin inside the view (centre cx, cy; half extents hx, hy); else kept (walked off or
    // out of view); a count older than ClearSeconds goes. An ask of an enemy not in seen goes.
    public void Tick(bool recovered, ICollection<long> seen, float now, float cx, float cy, float hx, float hy, Func<long, int> alive = null)
    {
        _tick++;
        if (recovered) { Recovered(); return; }
        if (_by.Count == 0 && _refused.Count == 0 && _waitNote.Count == 0 && FightAsk < 0) return;
        _gone.Clear();
        foreach (var kv in _by)
        {
            var x = kv.Value;
            bool inSeen = seen != null && seen.Contains(kv.Key);
            if (now - x.LastAt > ClearSeconds) { _gone.Add((kv.Key, "2분 지남")); continue; }
            if (inSeen) continue;
            int a = -1;
            if (alive != null) { try { a = alive(kv.Key); } catch { a = -1; } }
            if (a == 0) _gone.Add((kv.Key, "처치(죽음 확인)"));
            else if (a < 0 && x.HasPos && x.SeenTick == _tick - 1 && Math.Abs(x.X - cx) <= hx - ViewMargin && Math.Abs(x.Y - cy) <= hy - ViewMargin)
                _gone.Add((kv.Key, "처치(시야 안에서 사라짐)"));
        }
        foreach (var (e, why) in _gone) Clear(e, why);
        _refused.RemoveWhere(e => !_by.ContainsKey(e));
        _waitNote.RemoveWhere(e => !_by.ContainsKey(e));
        if (FightAsk >= 0 && (!_by.ContainsKey(FightAsk) || seen == null || !seen.Contains(FightAsk))) { FightAsk = -1; AskAt = -1f; }
    }

    // the health is back at FleeHpEnd, read on any frame (between step builds too): every count goes and the flee ends
    public void Recovered()
    {
        Fleeing = false;
        if (_by.Count == 0 && _refused.Count == 0 && _waitNote.Count == 0 && FightAsk < 0) return;
        _gone.Clear();
        foreach (var kv in _by) _gone.Add((kv.Key, "체력 50% 넘음"));
        foreach (var (e, why) in _gone) Clear(e, why);
        _refused.Clear(); _waitNote.Clear();
        FightAsk = -1; AskAt = -1f;
    }

    void Clear(long e, string why)
    {
        if (_by.TryGetValue(e, out var x))
        {
            _by.Remove(e);
            if (x.N > 0) Log?.Invoke($"R1 loop clear e={Idx(e)} {x.Name} n={x.N} why={why}");
        }
        _refused.Remove(e); _waitNote.Remove(e);
        if (FightAsk == e) { FightAsk = -1; AskAt = -1f; }
    }
}
