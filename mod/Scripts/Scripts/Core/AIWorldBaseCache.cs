using System;

// One shared set for the current world. A query is where a failed read or a dirty save is retried.
// hitchport (2026-11-23, mainfile A5 on this cache — work/2026-11/2026-11-16-주스레드-파일작업/impl.md 4): AIBase reads the
// bases off the main thread and only posts its saves to the record writer thread.
// - The load may give Pending: a retry's read is still running (taken once it ended) — the fallback meanwhile, no failure
//   counted, the load asked again at the next query.
// - With retried given, a save retry the save delegate took (only posted) is not said here: the caller says it once it is on
//   disk (retried(world) at the post). A posted save that failed comes back by SaveFailed (dirty again, retried RetrySeconds later).
// Without them (Pending never given, no retried, SaveFailed never called) it is the cache as before.
internal sealed class AIWorldBaseCache
{
    internal static readonly AIWorldBaseSet Pending = new AIWorldBaseSet();
    internal const float RetrySeconds = 5f;
    internal const int StrictTries = 6;
    readonly Func<string, bool, AIWorldBaseSet> _load;
    readonly Func<string, AIWorldBaseSet, bool> _save;
    readonly Func<float> _now;
    readonly Action<string> _log;
    readonly Action<string> _retried;
    string _world;
    AIWorldBaseSet _set, _fallback;
    int _readFailures;
    float _readRetryAt, _saveRetryAt;
    bool _dirty;

    internal AIWorldBaseCache(Func<string, bool, AIWorldBaseSet> load, Func<string, AIWorldBaseSet, bool> save,
        Func<float> now, Action<string> log, Action<string> retried = null)
    {
        _load = load;
        _save = save;
        _now = now;
        _log = log;
        _retried = retried;
    }

    AIWorldBaseSet Fallback => _fallback ?? (_fallback = new AIWorldBaseSet());
    internal bool IsLoaded(string world) => _set != null && _world == world;
    internal AIWorldBaseSet LoadedSet => _set;
    // hitchport: the failed reads of this world so far (0 for another world), and whether its next read is still waited for
    internal int ReadFailures(string world) => _world == world ? _readFailures : 0;
    internal bool ReadWaiting(string world) => _world == world && _set == null && _now() < _readRetryAt;

    internal AIWorldBaseSet Ensure(string world)
    {
        if (string.IsNullOrEmpty(world)) return Fallback;
        if (IsLoaded(world))
        {
            if (_dirty && _now() >= _saveRetryAt)
            {
                if (_save(world, _set))
                {
                    _dirty = false;
                    if (_retried != null) _retried(world);   // hitchport: only posted — the caller says it once it is on disk
                    else _log($"BASE: world bases saved on a retry: {_set.Text()}");
                }
                else _saveRetryAt = _now() + RetrySeconds;
            }
            return _set;
        }
        if (_world != world)
        {
            _readFailures = 0;
            _dirty = false;
        }
        else if (_now() < _readRetryAt) return Fallback;

        var set = _load(world, _readFailures < StrictTries);
        if (ReferenceEquals(set, Pending)) return Fallback;   // hitchport: a retry's read still running — no failure counted, asked again next query
        _world = world;
        _set = set;
        if (_set == null)
        {
            _readFailures++;
            _readRetryAt = _now() + RetrySeconds;
            return Fallback;
        }
        _readFailures = 0;
        return _set;
    }

    internal void SaveChange(string world, AIWorldBaseSet set)
    {
        _dirty = !_save(world, set);
        if (!_dirty) return;
        _saveRetryAt = _now() + RetrySeconds;
        _log($"BASE: world bases changed in memory but not saved — saved again in {RetrySeconds:F0} s");
    }

    // hitchport: a posted save of this world that failed for good (handed back on the main thread): dirty again, saved again
    // RetrySeconds later from Ensure; said once (quiet: the failure of a retry, whose first failure was said)
    internal void SaveFailed(string world, bool quiet)
    {
        if (!IsLoaded(world)) return;   // another world's by now
        _dirty = true;
        _saveRetryAt = _now() + RetrySeconds;
        if (!quiet) _log($"BASE: world bases changed in memory but not saved — saved again in {RetrySeconds:F0} s");
    }
}
