// Game-side adapter persisting DigFillDebt per world via AIWorldBookStore<DigFillDebtBookData> (AIPlayers/<world>/dig-fill-debt.json).
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Mathematics;
using UnityEngine;

public static class AIDigFillDebtBook
{
    public const int SaveDelayMs = 5000;
    public const float FailedRetryIntervalSeconds = 1.0f;

    sealed class FailedWorldFlush
    {
        public DigFillDebtBookData Snapshot;
        public float LastRetryAt;
        public long Gen;
    }

    static AIWorldBookStore<DigFillDebtBookData> _store;
    static string _activeWorld;
    static readonly object _failedGate = new object();
    static readonly Dictionary<string, FailedWorldFlush> _failedWorlds = new Dictionary<string, FailedWorldFlush>(StringComparer.Ordinal);
    static long _failedGen;
    static Dictionary<string, object> _loadedExtra;
    static bool _dirty;
    static bool _hooked;

    public static string PathOf(string world) => Path.Combine(Application.persistentDataPath, DigFillDebtBookData.RelPath(world));
    public static bool HasPendingFlush
    {
        get
        {
            lock (_failedGate) if (_failedWorlds.Count > 0) return true;
            return _store != null && _store.HasAnyPendingWrites();
        }
    }

    static AIWorldBookStore<DigFillDebtBookData> Store()
    {
        if (_store == null)
        {
            _store = new AIWorldBookStore<DigFillDebtBookData>(
                DigFillDebtBookData.FileName,
                "DIGFILLDEBT",
                SaveDelayMs,
                text => (DigFillDebtBookData.TryRead(text, out var d), d),
                d => d.Write(),
                () => new DigFillDebtBookData(),
                (loaded, mem) => loaded.Merge(mem),
                PathOf,
                AIPlacedWalls.DiskFiles(null),
                (msg, ex) => AIPlayerSpikeMod.LogError(msg, ex));
        }
        if (!_hooked)
        {
            _hooked = true;
            DigFillDebt.OnChanged = SaveDirty;
            DigFillDebt.OnEnsureWorldFor = origin => EnsureWorldForOrigin(origin, Time.realtimeSinceStartup);
        }
        return _store;
    }

    static void RecordFailedWorld(string world, DigFillDebtBookData snap, float now)
    {
        if (string.IsNullOrEmpty(world)) return;
        lock (_failedGate)
        {
            _failedWorlds[world] = new FailedWorldFlush
            {
                Snapshot = snap ?? new DigFillDebtBookData(),
                LastRetryAt = now,
                Gen = ++_failedGen,
            };
        }
    }

    static void ClearFailedWorld(string world, long expectedGen = 0)
    {
        if (string.IsNullOrEmpty(world)) return;
        lock (_failedGate)
        {
            if (expectedGen <= 0 || (_failedWorlds.TryGetValue(world, out var cur) && cur.Gen == expectedGen))
                _failedWorlds.Remove(world);
        }
    }

    static bool HasFailedWorld(string world)
    {
        if (string.IsNullOrEmpty(world)) return false;
        lock (_failedGate) return _failedWorlds.ContainsKey(world);
    }

    static void RetryFailedWorldsAsync(AIWorldBookStore<DigFillDebtBookData> st, float now, string skipWorld)
    {
        List<(string world, long gen)> due = null;
        lock (_failedGate)
        {
            if (_failedWorlds.Count == 0) return;
            foreach (var kv in _failedWorlds)
            {
                if (!string.IsNullOrEmpty(skipWorld) && string.Equals(kv.Key, skipWorld, StringComparison.Ordinal)) continue;
                if (st.IsWorldFlushed(kv.Key))
                {
                    if (due == null) due = new List<(string, long)>();
                    due.Add((kv.Key, -kv.Value.Gen));
                    continue;
                }
                if (now - kv.Value.LastRetryAt < FailedRetryIntervalSeconds) continue;
                kv.Value.LastRetryAt = now;
                if (due == null) due = new List<(string, long)>();
                due.Add((kv.Key, kv.Value.Gen));
            }
            if (due != null)
            {
                for (int i = 0; i < due.Count; i++)
                    if (due[i].gen < 0) _failedWorlds.Remove(due[i].world);
            }
        }
        if (due == null) return;
        for (int i = 0; i < due.Count; i++)
        {
            if (due[i].gen < 0) continue;
            string fw = due[i].world;
            long gen = due[i].gen;
            st.TryFlushWorldAsync(fw, ok => { if (ok) ClearFailedWorld(fw, gen); });
        }
    }

    static void ApplyDeferredForWorld(string worldIdNow)
    {
        var deferred = DigFillDebt.TakeDeferredFor(worldIdNow);
        if (deferred.Count == 0) return;
        for (int i = 0; i < deferred.Count; i++)
        {
            var d = deferred[i];
            DigFillDebt.Of(d.Who).Add(d.X, d.Y, d.Obj, d.Depth, d.Source, d.WhyKind, d.WhyDetail, d.Placed, d.CreatedUnix);
            d.OnApplied?.Invoke();
            AIEdge.NoteSharedEscape(new int2(d.X, d.Y), d.Who, refilled: false, $"owed={DigFillDebt.FormatWhy(d.WhyKind, d.WhyDetail)}");
        }
        AIBrain.InvalidateDebtReady();
    }

    // Verifies the debt's origin world matches the confirmed active world and that the world's book is loaded and writable.
    public static bool EnsureWorldForOrigin(string originWorld, float now)
    {
        string widNow = AIPlayerSpikeMod.WorldIdNow;
        if (string.IsNullOrEmpty(originWorld) || string.IsNullOrEmpty(widNow)) return false;
        if (!string.Equals(originWorld, widNow, StringComparison.Ordinal)) return false;
        return EnsureWorld(widNow, now) && Store().IsWritable(widNow);
    }

    // Loads dig-fill-debt.json once per confirmed world, merges live notes, normalizes missing timestamps, prunes expired items.
    public static bool EnsureWorld(string worldIdNow, float now)
    {
        if (string.IsNullOrEmpty(worldIdNow)) return false;
        try
        {
            var st = Store();
            string justFailedLeave = null;
            if (!string.IsNullOrEmpty(_activeWorld) && _activeWorld != worldIdNow)
            {
                string prevWorld = _activeWorld;
                if (!FlushForLeaving("world switched", clearAfter: false, now: now))
                    justFailedLeave = prevWorld;
            }
            RetryFailedWorldsAsync(st, now, skipWorld: justFailedLeave);

            bool switching = _activeWorld != worldIdNow;
            FailedWorldFlush pendingForTarget = null;
            lock (_failedGate)
            {
                if (_failedWorlds.TryGetValue(worldIdNow, out var pf))
                {
                    if (st.IsWorldFlushed(worldIdNow)) _failedWorlds.Remove(worldIdNow);
                    else pendingForTarget = pf;
                }
            }

            _activeWorld = worldIdNow;
            DigFillDebt.SyncWorld(worldIdNow);

            bool ok;
            if (pendingForTarget != null)
            {
                // Adopt the authoritative in-memory snapshot rather than reloading stale disk contents so deleted rows never resurrect.
                if (switching || !st.IsWritable(worldIdNow))
                {
                    st.AdoptPendingSnapshot(worldIdNow, pendingForTarget.Snapshot);
                    _loadedExtra = pendingForTarget.Snapshot?.Extra;
                    DigFillDebt.ClearAll();
                    DigFillDebt.SyncWorld(worldIdNow);
                    if (pendingForTarget.Snapshot != null)
                        DigFillDebt.MergeLoaded(pendingForTarget.Snapshot.ToLiveItems());
                    _dirty = true;
                }
                long targetGen;
                bool triggerRetry = false;
                lock (_failedGate)
                {
                    targetGen = pendingForTarget.Gen;
                    if (now - pendingForTarget.LastRetryAt >= FailedRetryIntervalSeconds)
                    {
                        pendingForTarget.LastRetryAt = now;
                        triggerRetry = true;
                    }
                }
                if (triggerRetry)
                    st.TryFlushWorldAsync(worldIdNow, doneOk => { if (doneOk) ClearFailedWorld(worldIdNow, targetGen); });
                ok = true;
            }
            else
            {
                ok = st.EnsureLoaded(worldIdNow, now, out var book, out bool justLoaded, flushPrevious: justFailedLeave == null);
                if (justLoaded && book != null)
                {
                    _loadedExtra = book.Extra;
                    long nowUnix = DigFillDebt.UnixNow();
                    bool memChanged = DigFillDebt.MergeLoaded(book.ToLiveItems());
                    bool migrated = DigFillDebt.NormalizeMissingCreatedUnix(nowUnix) > 0;
                    var expired = DigFillDebt.PruneExpiredAll(nowUnix, suppressNotify: true);
                    foreach (var ex in expired)
                        AIBrain.ReportExpiredDebt(ex.who, ex.item);
                    if (memChanged || migrated || expired.Count > 0) SaveDirty();
                    AIPlayerSpikeMod.Log($"DIGFILLDEBT: {PathOf(worldIdNow)} loaded ({st.LastLoad}) — {DigFillDebt.CaptureAll().Count} owed, {expired.Count} expired pruned");
                }
            }

            if (ok && st.IsWritable(worldIdNow))
                ApplyDeferredForWorld(worldIdNow);
            return ok;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("DIGFILLDEBT: ensure world failed", e);
            return false;
        }
    }

    // Whether the confirmed world's book is the one loaded now. A read only: nothing is loaded, flushed, retried, synced or
    // applied here (EnsureWorld does those) — a reader that may change nothing takes 'false' as 'not confirmed yet'.
    public static bool LoadedNow(string worldIdNow)
        => !string.IsNullOrEmpty(worldIdNow) && _store != null && _activeWorld == worldIdNow && _store.IsWritable(worldIdNow);

    public static bool CanWriteFor(string worldIdNow)
        => !string.IsNullOrEmpty(worldIdNow) && EnsureWorld(worldIdNow, Time.realtimeSinceStartup) && Store().IsWritable(worldIdNow);

    public static void SaveDirty()
    {
        try
        {
            if (string.IsNullOrEmpty(_activeWorld)) return;
            var st = Store();
            if (!st.IsWritable(_activeWorld)) return;
            _dirty = true;
            var snap = DigFillDebtBookData.FromLive(_loadedExtra);
            st.SaveSnapshot(_activeWorld, snap);
            lock (_failedGate)
            {
                if (_failedWorlds.TryGetValue(_activeWorld, out var fw))
                {
                    fw.Snapshot = snap;
                    fw.Gen = ++_failedGen;
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("DIGFILLDEBT: save dirty failed", e); }
    }

    // Flushes pending changes for the departing world and waits for bounded completion.
    // On failure, retains per-world authoritative snapshot for non-blocking retry and safe re-entry.
    public static bool FlushForLeaving(string reason, bool clearAfter)
        => FlushForLeaving(reason, clearAfter, Time.realtimeSinceStartup);

    static bool FlushForLeaving(string reason, bool clearAfter, float now)
    {
        try
        {
            if (_store == null) return !HasPendingFlush;
            bool ok = true;
            string active = _activeWorld;
            string justFailedActive = null;

            if (!string.IsNullOrEmpty(active))
            {
                int pendingCount = 0;
                string coords = "";
                DigFillDebtBookData snap = null;
                if (_store.IsWritable(active) && (_dirty || _store.HasPendingWrites(active) || HasFailedWorld(active)))
                {
                    snap = DigFillDebtBookData.FromLive(_loadedExtra);
                    pendingCount = snap.Count;
                    if (pendingCount > 0)
                    {
                        var rows = snap.All();
                        var parts = new List<string>(rows.Count);
                        foreach (var r in rows) parts.Add($"{r.Who}:({r.X},{r.Y})");
                        coords = ": " + string.Join(" ", parts);
                    }
                    _store.SaveSnapshot(active, snap);
                }
                bool activeOk = _store.FlushWorld(active);
                if (activeOk)
                {
                    _dirty = false;
                    ClearFailedWorld(active);
                    if (pendingCount > 0)
                        AIPlayerSpikeMod.Log($"DIGFILLDEBT: flushed {pendingCount} pending debt(s) on {reason}{coords}");
                }
                else
                {
                    ok = false;
                    justFailedActive = active;
                    RecordFailedWorld(active, snap ?? DigFillDebtBookData.FromLive(_loadedExtra), now);
                }
                if (clearAfter)
                {
                    _store.ResetLoadedState();
                    _activeWorld = null;
                    _loadedExtra = null;
                    _dirty = false;
                }
            }

            if (clearAfter)
            {
                List<(string world, long gen)> others = null;
                lock (_failedGate)
                {
                    if (_failedWorlds.Count > 0)
                    {
                        others = new List<(string, long)>(_failedWorlds.Count);
                        foreach (var kv in _failedWorlds)
                        {
                            if (!string.IsNullOrEmpty(justFailedActive) && string.Equals(kv.Key, justFailedActive, StringComparison.Ordinal))
                                continue;
                            others.Add((kv.Key, kv.Value.Gen));
                        }
                    }
                }
                if (others != null)
                {
                    for (int i = 0; i < others.Count; i++)
                    {
                        if (_store.FlushWorld(others[i].world))
                            ClearFailedWorld(others[i].world, others[i].gen);
                        else
                            ok = false;
                    }
                }
                else if (string.IsNullOrEmpty(active) && _store.HasAnyPendingWrites())
                {
                    if (!_store.FlushAll()) ok = false;
                }
            }

            return ok;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("DIGFILLDEBT: flush failed", e);
            return false;
        }
    }
}
