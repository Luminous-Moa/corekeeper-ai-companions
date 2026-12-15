// Reusable per-world JSON book store backed by AIBasePlanStore.LoadFile/SaveText and AIBatchWriter.
// Handles atomic tmp replacement, .bad quarantine, future-version protection, unreadable 5s retry, and bounded flush.
using System;
using System.Collections.Generic;
using System.IO;

public sealed class AIWorldBookStore<T> where T : class
{
    public const float ReadAgainSeconds = 5f;
    readonly string _fileName, _tag;
    readonly int _saveDelayMs;
    readonly Func<string, (AIBasePlanSet.ReadResult res, T value)> _read;
    readonly Func<T, string> _write;
    readonly Func<T> _empty;
    readonly Action<T, T> _merge;
    readonly Func<string, string> _pathOf;
    readonly AIBaseAreaFiles _io;
    readonly Action<string, Exception> _onError;
    readonly Dictionary<string, AIBatchWriter> _writers = new Dictionary<string, AIBatchWriter>(StringComparer.Ordinal);

    string _world;
    T _book;
    bool _readOk, _broken;
    AIBasePlanStore.Load _lastLoad = AIBasePlanStore.Load.None;
    float _readAt = -999f;

    public Action<Action> QueueOverride;
    public Action<int> SleepOverride;
    public Action BeforeIoOverride;

    public string World => _world;
    public bool Broken => _broken;
    public AIBasePlanStore.Load LastLoad => _lastLoad;

    public AIWorldBookStore(
        string fileName,
        string tag,
        int saveDelayMs,
        Func<string, (AIBasePlanSet.ReadResult res, T value)> read,
        Func<T, string> write,
        Func<T> empty,
        Action<T, T> merge,
        Func<string, string> pathOf,
        AIBaseAreaFiles io = null,
        Action<string, Exception> onError = null)
    {
        _fileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
        _tag = string.IsNullOrEmpty(tag) ? "WORLDBOOK" : tag;
        _saveDelayMs = saveDelayMs;
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _empty = empty ?? throw new ArgumentNullException(nameof(empty));
        _merge = merge;
        _pathOf = pathOf ?? throw new ArgumentNullException(nameof(pathOf));
        _io = io ?? AIPlacedWalls.DiskFiles(null);
        _onError = onError;
        _book = _empty();
    }

    AIBatchWriter WriterFor(string path)
    {
        if (!_writers.TryGetValue(path, out var wr))
        {
            wr = new AIBatchWriter(_saveDelayMs, (p, text) =>
            {
                if (!AIBasePlanStore.SaveText(p, text, _io, _tag))
                    throw new IOException($"{_fileName} not saved to {p}");
            });
            if (QueueOverride != null) wr.Queue = QueueOverride;
            if (SleepOverride != null) wr.Sleep = SleepOverride;
            if (BeforeIoOverride != null) wr.BeforeIo = BeforeIoOverride;
            _writers[path] = wr;
        }
        return wr;
    }

    public bool IsWritable(string world) => !string.IsNullOrEmpty(world) && _world == world && _readOk;

    public bool HasPendingWrites(string world)
    {
        if (string.IsNullOrEmpty(world)) return false;
        string path = _pathOf(world);
        return _writers.TryGetValue(path, out var wr) && wr.Pending;
    }

    public bool HasAnyPendingWrites()
    {
        foreach (var wr in _writers.Values) if (wr.Pending) return true;
        return false;
    }

    // Resets loaded flags after leaving a world so re-entering the same world in the same process reloads from disk.
    public void ResetLoadedState()
    {
        _world = null;
        _book = _empty();
        _readOk = false;
        _broken = false;
        _lastLoad = AIBasePlanStore.Load.None;
        _readAt = -999f;
    }

    public bool EnsureLoaded(string world, float now, out T book, out bool justLoaded, bool flushPrevious = true)
    {
        justLoaded = false;
        if (string.IsNullOrEmpty(world)) { book = null; return false; }
        if (_world != world)
        {
            if (flushPrevious && !string.IsNullOrEmpty(_world)) FlushWorld(_world);
            _world = world;
            _book = _empty();
            _readOk = false;
            _broken = false;
            _lastLoad = AIBasePlanStore.Load.None;
            _readAt = -999f;
        }
        if (!_readOk && (_lastLoad == AIBasePlanStore.Load.None || (_lastLoad == AIBasePlanStore.Load.Unreadable && now - _readAt >= ReadAgainSeconds)))
        {
            _readAt = now;
            string path = _pathOf(world);
            var load = AIBasePlanStore.LoadFile(path, _io, _read, _empty, _tag, out var fromFile);
            _lastLoad = load;
            if (load == AIBasePlanStore.Load.Read || load == AIBasePlanStore.Load.None || load == AIBasePlanStore.Load.Bad)
            {
                _merge?.Invoke(fromFile, _book);
                _book = fromFile;
                _readOk = true;
                _broken = load == AIBasePlanStore.Load.Bad;
                justLoaded = true;
            }
        }
        book = _book;
        return _readOk;
    }

    // Serializes snapshot on the caller thread and queues a batched disk write if the world is writable.
    public bool SaveSnapshot(string world, T snapshot)
    {
        if (!IsWritable(world) || snapshot == null) return false;
        _book = snapshot;
        string path = _pathOf(world);
        string text = _write(snapshot);
        WriterFor(path).Post(path, text, e => _onError?.Invoke($"{_tag}: save failed", e));
        return true;
    }

    public bool IsWorldFlushed(string world)
    {
        if (string.IsNullOrEmpty(world)) return true;
        string path = _pathOf(world);
        return !_writers.TryGetValue(path, out var wr) || wr.IsFlushed;
    }

    public bool TryFlushWorldAsync(string world, Action<bool> onCompleted = null)
    {
        if (string.IsNullOrEmpty(world)) { onCompleted?.Invoke(true); return true; }
        string path = _pathOf(world);
        if (!_writers.TryGetValue(path, out var wr)) { onCompleted?.Invoke(true); return true; }
        return wr.TryFlushAsync(e => _onError?.Invoke($"{_tag}: flush failed", e), onCompleted);
    }

    // Adopts an authoritative in-memory snapshot for a world whose prior leave-flush has not yet succeeded,
    // preventing stale disk contents from resurrecting deleted rows on re-entry.
    public void AdoptPendingSnapshot(string world, T snapshot)
    {
        if (string.IsNullOrEmpty(world) || snapshot == null) return;
        _world = world;
        _book = snapshot;
        _readOk = true;
        _broken = false;
        _lastLoad = AIBasePlanStore.Load.Read;
    }

    public bool FlushWorld(string world, int waitMs = 3000)
    {
        if (string.IsNullOrEmpty(world)) return true;
        string path = _pathOf(world);
        if (!_writers.TryGetValue(path, out var wr)) return true;
        return wr.FlushComplete(e => _onError?.Invoke($"{_tag}: flush failed", e), waitMs);
    }

    public bool FlushAll(int waitMs = 3000)
    {
        bool ok = true;
        foreach (var wr in _writers.Values)
            if (!wr.FlushComplete(e => _onError?.Invoke($"{_tag}: flush failed", e), waitMs)) ok = false;
        return ok;
    }
}
