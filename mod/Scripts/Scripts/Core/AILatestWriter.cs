// 7-실기2분석 A1 (2026-11-10): a file the mod rewrites often (decisions-usage.json per decision) is written off the main
// thread. Post hands the newest text over and returns at once; one background worker writes the newest pending text (older
// pending ones are dropped — only the latest matters); writes are ordered by version, so an older one never lands after a
// newer one. Flush writes what is pending on the calling thread and waits for a write in progress (mod shutdown).
// 재확인 5 R11: the worker never calls the error callback (the mod's log is main-thread only): a failure is kept and handed
// to the callback on the next Post / Flush, on the caller's thread; the worker always releases "running" (try / finally),
// so one failure does not stop later writes. Unity-free (Tools/core-tests CombatModeTests LW).
using System;
using System.IO;
using System.Threading;

public sealed class AILatestWriter
{
    private readonly object _gate = new object(), _io = new object();
    private readonly Action<Exception> _onError;
    private string _path, _text;
    private long _ver, _written;
    private bool _running;
    private Exception _error;   // the last write failure, reported on the caller's thread
    public int Writes { get; private set; }
    public int Failures { get; private set; }

    public AILatestWriter(Action<Exception> onError = null) { _onError = onError; }

    private void ReportPending()
    {
        Exception e;
        lock (_gate) { e = _error; _error = null; }
        if (e != null) _onError?.Invoke(e);
    }

    public void Post(string path, string text)
    {
        ReportPending();
        lock (_gate)
        {
            _path = path; _text = text; _ver++;
            if (_running) return;
            _running = true;
        }
        ThreadPool.QueueUserWorkItem(_ => Run());
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                string p, t; long v;
                lock (_gate)
                {
                    if (_text == null) { _running = false; return; }
                    p = _path; t = _text; v = _ver; _text = null;
                }
                Write(p, t, v);
            }
        }
        catch (Exception e)
        {
            lock (_gate) { _error = e; _running = false; }
        }
    }

    private void Write(string path, string text, long ver)
    {
        lock (_io)
        {
            if (ver <= _written) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, text);
                _written = ver; Writes++;
            }
            catch (Exception e) { Failures++; lock (_gate) _error = e; }
        }
    }

    public void Flush()
    {
        string p, t; long v;
        lock (_gate) { p = _path; t = _text; v = _ver; _text = null; }
        if (t != null) Write(p, t, v);
        else lock (_io) { }   // wait for a write in progress
        ReportPending();
    }

    // tests: whether the worker is running now
    public bool Running { get { lock (_gate) return _running; } }
}
