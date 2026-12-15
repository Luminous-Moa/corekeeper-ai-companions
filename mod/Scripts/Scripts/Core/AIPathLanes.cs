// AIPathLanes (Core) — 모드성능 S3 (설계 2026-11-23 4-2 3, 5-1): the shared path worker's frame budget. One worker for every
// member; its jobs (S3: the home distance maps' builds and repairs) stand in lanes:
//   Combat     — a member in a fight, or one whose flight / retreat asked its home map lately: runs first
//   Walk       — the next segment of a running walk (S5; no job here yet)
//   Background — everything else (a home map built or refreshed ahead of any fight)
// Per frame the worker has Path(T) = clamp(0.10·T, 0.5, 2.0) ms (AIPrepBudget). The combat lane may also take the preparations'
// share Prep(T) of that frame ("빌림": the preparations' normal pool is that much smaller that frame — AIPrepQueue.Borrow);
// the other lanes only get what the lanes before them left of Path(T). One step of a job is not cut (a slice ends at the first
// step that reaches its allowance), so a frame can go over by one step (PATH over=).
// AIPathWindow: the 30 s PATH line (per lane: frames that ran it, ms, the longest frame, waits — a lane that had work and got
// nothing — and the borrowed ms).
using System;
using System.Globalization;
using System.Text;

public enum AIPathLane { Combat = 0, Walk = 1, Background = 2 }

public sealed class AIPathLanes
{
    public const int LaneCount = 3;
    private int _frame = int.MinValue;
    private double _path, _prep, _usedPath, _borrowed;
    private readonly double[] _laneMs = new double[LaneCount];
    private readonly int[] _turn = new int[LaneCount];
    public int Frame => _frame;
    public double PathMs => _path;
    public double Borrowed => _borrowed;
    public double UsedPath => _usedPath;
    public double LaneMs(AIPathLane l) => _laneMs[(int)l];
    // the frame's budgets: pathMs the worker's own, prepMs what the combat lane may borrow from the preparations
    public void BeginFrame(int frame, double pathMs, double prepMs)
    {
        _frame = frame; _path = Math.Max(0, pathMs); _prep = Math.Max(0, prepMs); _usedPath = 0; _borrowed = 0;
        for (int i = 0; i < LaneCount; i++) _laneMs[i] = 0;
    }
    // what a job of this lane may still use now (0: it waits this frame)
    public double Allow(AIPathLane lane)
    {
        double left = Math.Max(0, _path - _usedPath);
        if (lane == AIPathLane.Combat) left += Math.Max(0, _prep - _borrowed);
        return left;
    }
    public void Used(AIPathLane lane, double ms)
    {
        if (ms <= 0) return;
        _laneMs[(int)lane] += ms;
        double fromPath = Math.Min(ms, Math.Max(0, _path - _usedPath));
        _usedPath += fromPath;
        if (lane == AIPathLane.Combat) _borrowed += ms - fromPath;
        else _usedPath += ms - fromPath;   // a step past the budget (not cut): counted against the path budget
    }
    // the first of n jobs of a lane to run this frame, rotating frame to frame (the same tick order cannot starve the later ones)
    public int FirstOf(AIPathLane lane, int n) => n <= 0 ? 0 : (_turn[(int)lane]++ & int.MaxValue) % n;
}

public sealed class AIPathWindow
{
    private readonly int[] _frames = new int[AIPathLanes.LaneCount], _waits = new int[AIPathLanes.LaneCount];
    private readonly double[] _ms = new double[AIPathLanes.LaneCount], _max = new double[AIPathLanes.LaneCount];
    private int _over, _borrowFrames; private double _borrowMs, _borrowMax;
    // the end of a frame of the worker: each lane's ms (0: did not run) and whether it waited (had work, got no budget)
    public void Frame(AIPathLanes l, bool[] waited, bool over)
    {
        for (int i = 0; i < AIPathLanes.LaneCount; i++)
        {
            double ms = l.LaneMs((AIPathLane)i);
            if (ms > 0) { _frames[i]++; _ms[i] += ms; if (ms > _max[i]) _max[i] = ms; }
            if (waited != null && waited[i]) _waits[i]++;
        }
        if (l.Borrowed > 0) { _borrowFrames++; _borrowMs += l.Borrowed; if (l.Borrowed > _borrowMax) _borrowMax = l.Borrowed; }
        if (over) _over++;
    }
    public bool Any { get { for (int i = 0; i < AIPathLanes.LaneCount; i++) if (_frames[i] > 0 || _waits[i] > 0) return true; return false; } }
    // "PATH 30s: combat frames=12 ms=20.1 max=2.08 waits=0 | walk frames=0 ms=0.0 max=0.00 waits=0 | bg frames=300 ms=240.0
    // max=0.90 waits=40 | borrow frames=10 ms=11.0 max=1.25 over=2" and a fresh window (tail: the caller's own counts)
    public string LineAndReset(double secs, string tail)
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("PATH ").Append(secs.ToString("F0", c)).Append("s: ");
        string[] names = { "combat", "walk", "bg" };
        for (int i = 0; i < AIPathLanes.LaneCount; i++)
        {
            if (i > 0) sb.Append(" | ");
            sb.Append(names[i]).Append(" frames=").Append(_frames[i]).Append(" ms=").Append(_ms[i].ToString("F1", c)).Append(" max=").Append(_max[i].ToString("F2", c)).Append(" waits=").Append(_waits[i]);
            _frames[i] = 0; _ms[i] = 0; _max[i] = 0; _waits[i] = 0;
        }
        sb.Append(" | borrow frames=").Append(_borrowFrames).Append(" ms=").Append(_borrowMs.ToString("F1", c)).Append(" max=").Append(_borrowMax.ToString("F2", c)).Append(" over=").Append(_over);
        if (!string.IsNullOrEmpty(tail)) sb.Append(" | ").Append(tail);
        _borrowFrames = 0; _borrowMs = 0; _borrowMax = 0; _over = 0;
        return sb.ToString();
    }
}
