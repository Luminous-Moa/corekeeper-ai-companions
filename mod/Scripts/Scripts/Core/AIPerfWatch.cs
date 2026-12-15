// AIPerfWatch — the watched sections of the 30 s PERF line (가방상자 실기결함 8, 2026-11-10). The HITCH line names the
// sections of a frame over 50 ms only, so a section that never made a frame that long left no value: the live run had no
// inventory.nearest figure at all ("측정 안 됨", analysis.md 4). Each frame end adds the watched sections' calls, time and
// longest call to the window; the PERF line says them (also 0 calls) and the window starts over. Unity-free (core-tests BF2).
using System;
using System.Collections.Generic;
using System.Text;

public sealed class AIPerfWatch
{
    // inventory.nearest first (the chest tree's nearest known way, N-F6); the others are the large ones of the live run
    // 기록쓰기분리 (2026-11-13, answer-stall.md 7): the record writes' main-thread part (exp.event, exp.state), the goal set of an
    // answer (pa.goal) and the waits for the writer (rec.wait) too
    // 기지 자원 동기화 (2026-11-14, K5 S5): the base stock table's reads (basestock.read: R1 · R2 · the 2 s tick; basestock.one: one chest),
    // KnownChests' merge (basestock.known) and the load circles' look (basestock.watch) — 0 calls while basestock.on is off
    // 제작K3-기지벽 검수 L1: planner.k3.seen — K3's base wall read of the ores in view (AIPlanner.CraftK3.cs)
    public static readonly string[] Watched = { "inventory.nearest", "planner.answer", "planner.report", "prep", "tunnel.plan", "log", "exp.event", "exp.state", "pa.goal", "rec.wait",
        "basestock.read", "basestock.one", "basestock.known", "basestock.watch", "planner.k3.seen",
        // the chest errand pick and its chest list (AIChestPair), the frame's work outside the members' ticks, and the planner tick's
        // parts outside planner.answer (pl.end.*: the answer's settling after Answer)
        "inv.errandpick", "inv.menumoves", "inv.menugoal", "chest.inview", "chest.pairscan",
        "scenes.pump", "records.pump", "basearea.frame", "replies.flush",
        "pl.join", "pl.sharewalk", "pl.pause", "pl.next", "pl.deposit", "pl.bagtidy", "pl.k3tick", "pl.salvwatch", "pl.orphan", "pl.gear", "pl.smelt", "pl.finds", "pl.craftscript", "pl.held",
        "pl.end.owed", "pl.end.alerts", "pl.end.settle",
        // the base design moves' watch of their objects (AIBaseTidyWatch, in the world's one look a second)
        "baseplan.movewatch" };
    private readonly int[] calls;
    private readonly double[] sum, max;
    public AIPerfWatch() { calls = new int[Watched.Length]; sum = new double[Watched.Length]; max = new double[Watched.Length]; }
    // one frame's figures of watched section k (calls this frame, their total and the longest call)
    public void Add(int k, int frameCalls, double frameMs, double frameMax)
    {
        if (k < 0 || k >= Watched.Length || frameCalls <= 0) return;
        calls[k] += frameCalls; sum[k] += frameMs; if (frameMax > max[k]) max[k] = frameMax;
    }
    // "watch inventory.nearest 5회 최대 12.3ms 합 30.1ms, planner.answer 0회, …" and a fresh window
    public string LineAndReset()
    {
        var sb = new StringBuilder("watch ");
        for (int k = 0; k < Watched.Length; k++)
        {
            if (k > 0) sb.Append(", ");
            sb.Append(Watched[k]).Append(' ');
            if (calls[k] == 0) sb.Append("0회");
            else sb.Append(calls[k]).Append("회 최대 ").Append(max[k].ToString("F1")).Append("ms 합 ").Append(sum[k].ToString("F1")).Append("ms");
        }
        Array.Clear(calls, 0, calls.Length); Array.Clear(sum, 0, sum.Length); Array.Clear(max, 0, max.Length);
        return sb.ToString();
    }
}
