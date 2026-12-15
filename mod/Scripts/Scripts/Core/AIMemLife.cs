// AIMemLife — the end of the memory database writer's life on the game side (기억 SQLite 단계 B0b, 2026-11-23; design
// work/2026-11/2026-11-16-기억조회이전/design.md 12.1, design-v3.md 4.1). AIMemSql (unless memsql.off) uses one; nothing here
// runs while no writer was made.
// Before: the game's exit (Application.quitting) only flushed the writer (AIRecords "quit" → AIMemSql.Flush); IMod.Shutdown,
// which stops it, does not run at the exit. The connection was closed by whatever ended the thread, and nothing said so.
// - Started: the writer's closings (AIMemWriter.OnClosedDirect: stop, the thread ending on a fault — an abort at the exit
//   is one) are said at once past the log queue; the exit handler (QuitStop: AIMemSql stops the writer) is registered once
//   while hooked, however many writers come (a world change stops one and makes the next).
// - Stop: what is queued is written (3 s at most), the thread ends, the connection is checkpointed (TRUNCATE) and closed;
//   the writer's notes and ACKs go to the log as before and the status line is written at once past the log queue.
// - Unhook: the mod's shutdown (a reload: the next assembly hooks its own handler).
// The hook / unhook / direct-line functions are given (the mod: Application.quitting += / -=, LogQ.WriteDirect), so the
// tests run the same code on a fake event. Unity-free (Tools/core-tests MemLifeTests).
using System;

public sealed class AIMemLife
{
    private readonly Action<Action> _hook, _unhook;
    private readonly Action _quit;
    private readonly Action<string> _direct;
    private bool _hooked;
    public int Hooks { get; private set; }   // registrations made (tests)
    public bool Hooked => _hooked;

    public AIMemLife(Action<Action> hook, Action<Action> unhook, Action quit, Action<string> direct)
    {
        _hook = hook; _unhook = unhook; _quit = quit; _direct = direct;
    }

    // a writer was made
    public void Started(AIMemWriter w)
    {
        if (w == null) return;
        string path = Short(w.Path);
        w.OnClosedDirect = why => Say($"MEMSQL: connection closed ({why}): {path}");
        if (_hooked) return;
        try { _hook?.Invoke(_quit); _hooked = true; Hooks++; } catch { }
    }

    // the writer's end (world change, the game's exit, the mod's shutdown); true when everything queued was written.
    // Review S3: when the thread outlived joinMs (a slow apply) the line says so — its closed line then comes after this one
    public bool Stop(AIMemWriter w, string why, Action<string> log, Action<AIMemAck> ack, int timeoutMs = 3000, int joinMs = 1000)
    {
        if (w == null) return true;
        bool ok = w.Stop(timeoutMs, joinMs);
        w.Pump(log, ack);
        Say($"MEMSQL: writer stopped ({why}): {w.StatusLine()}{(w.Running ? "; its thread is still writing (not closed yet: its closed line follows when it ends)" : "")}");
        return ok;
    }

    public void Unhook()
    {
        if (!_hooked) return;
        _hooked = false;
        try { _unhook?.Invoke(_quit); } catch { }
    }

    private void Say(string line) { try { _direct?.Invoke(line); } catch { } }

    private static string Short(string p) { try { return System.IO.Path.Combine(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(p)) ?? "", System.IO.Path.GetFileName(p)); } catch { return p; } }
}
