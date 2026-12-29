using System;
using System.IO;
using System.Threading.Tasks;

// The game thread supplies complete paths and serialized text. A write can outlive its world.
internal sealed class AIBasePlanWrites
{
    readonly Func<AIBaseAreaFiles> _files;
    readonly Action<string> _log;
    readonly Action<string, Exception> _error;
    Task<bool> _active;
    (string mapPath, string mapText, string setPath, string setText, int generation)? _activeWrite;
    (string mapPath, string mapText, string setPath, string setText, int generation)? _pending;
    int _generation;
    internal Action<string, string> OnSaved;

    internal AIBasePlanWrites(Func<AIBaseAreaFiles> files, Action<string> log, Action<string, Exception> error)
    {
        _files = files;
        _log = log;
        _error = error;
    }

    internal bool Settled => (_active == null || _active.IsCompleted) && !_pending.HasValue;
    internal bool ActiveCompleted => _active != null && _active.IsCompleted;

    internal void Save(string mapPath, string mapText, string setPath, string setText)
    {
        if (_active != null && _active.IsCompleted) Pump();
        var next = (mapPath, mapText, setPath, setText, generation: _generation);
        if (_active != null)
        {
            if (_pending.HasValue && next.mapPath == null && _pending.Value.mapPath != null
                && _pending.Value.generation == next.generation && _pending.Value.setPath == next.setPath)
                next = (_pending.Value.mapPath, _pending.Value.mapText, next.setPath, next.setText, next.generation);
            _pending = next;
            return;
        }
        Start(next);
    }

    void Start((string mapPath, string mapText, string setPath, string setText, int generation) write, Task<bool> after = null)
    {
        if (write.generation != _generation) { _log("save dropped: asked before a reload"); return; }
        var io = _files();
        _activeWrite = write;
        _active = Task.Run(() =>
        {
            if (after != null) { try { after.Wait(); } catch { } }
            bool ok = write.mapPath == null || AIBasePlanStore.SaveText(write.mapPath, write.mapText, io);
            return ok && AIBasePlanStore.SaveText(write.setPath, write.setText, io);
        });
        _log($"saving {write.setPath}{(write.mapPath != null ? " (the map file " + Path.GetFileName(write.mapPath) + " first)" : "")}");
    }

    internal void Pump()
    {
        if (_active == null || !_active.IsCompleted) return;
        var done = _activeWrite;
        bool ok = !_active.IsFaulted && _active.Result;
        if (!ok) _error("baseplan: base-plan.json not saved", _active.Exception);
        _active = null;
        _activeWrite = null;
        if (ok && done.HasValue && done.Value.generation == _generation)
            OnSaved?.Invoke(done.Value.setPath, done.Value.setText);
        FlushPending();
    }

    // At a world exit the next frame may belong to another world. Chain the pending write now.
    internal void FlushPending()
    {
        if (!_pending.HasValue) return;
        var next = _pending.Value;
        _pending = null;
        Start(next, _active);
    }

    internal void BeforeReload()
    {
        _generation++;
        _pending = null;
        try { _active?.Wait(5000); } catch { }
    }
}
