// Per-goal deferral table and retry pacing primitives shared by non-combat step scripts. Unity-free.
using System;
using System.Collections.Generic;

public enum DeferKind : byte
{
    None = 0,
    Stale,           // Choice was unavailable or rejected when rechecked before start.
    FailRest,        // General execution failure rest (including single-attempt no-hit).
    HardFail,        // Immediate rest for tool shortage or explosive wall refusal.
    FailObject,      // Gather failure propagated to the underlying object key.
    DoneNoGain,      // Action finished without measurable gain.
    Stall,           // Progress clock elapsed without gain.
    StallObject,     // Gather stall propagated to the underlying object key.
    StallCell,       // Gather stall propagated to the target cell key.
    OffOreStall,     // Off-goal ore stall (excluded from gather member-stall checks).
    Wander,          // Exit loop or repeated-exit deferral.
    ShapeDeadEnd,    // Map-shape dead-end exit deferral.
    EnemyNear,       // Deferral while near an enemy.
    FightNear,       // Deferral while near a recent fight site (restorable on recovery).
    FledDefer,       // Exploration commit deferred due to a fled fight spot.
    RepeatDoneLimit, // Idle reflex repeated-completion cap.
    FollowFail = 16, // Temporary rest after a host-follow attempt failed.
    TripZoneRest = 17, // Temporary rest for far remembered ores near a stopped trip zone while revealing fog.
    HazardExit = 18,   // Temporary deferral for an exploration exit bounced by damage-floor hazard step.
    WarpPairRest = 19,
    WarpUnlockRest = 20,
}

public readonly struct StepDeferEntry
{
    public readonly float Until;
    public readonly DeferKind Kind;
    public readonly string Why;
    public readonly string Reason;

    public StepDeferEntry(float until, DeferKind kind, string why, string reason = null)
    {
        Until = until;
        Kind = kind;
        Why = why ?? "";
        Reason = reason ?? Why;
    }

    public bool IsActive(float now) => Kind != DeferKind.None && now < Until;

    public bool IsFailure => Kind == DeferKind.FailRest || Kind == DeferKind.HardFail || Kind == DeferKind.FollowFail;

    public bool IsGatherStallOrFail =>
        Kind == DeferKind.Stall || Kind == DeferKind.StallObject
        || Kind == DeferKind.FailObject || Kind == DeferKind.FailRest || Kind == DeferKind.HardFail;
}

public sealed class StepDeferTable
{
    readonly Dictionary<string, StepDeferEntry> _entries = new Dictionary<string, StepDeferEntry>(StringComparer.Ordinal);

    public bool ContainsActive(string exKey, float now)
        => !string.IsNullOrEmpty(exKey) && _entries.TryGetValue(exKey, out var entry) && entry.IsActive(now);

    public bool TryGet(string exKey, float now, out StepDeferEntry entry)
    {
        if (!string.IsNullOrEmpty(exKey) && _entries.TryGetValue(exKey, out var cur) && cur.IsActive(now))
        {
            entry = cur;
            return true;
        }
        entry = default;
        return false;
    }

    public bool TryGetRaw(string exKey, out StepDeferEntry entry)
    {
        if (!string.IsNullOrEmpty(exKey) && _entries.TryGetValue(exKey, out var cur))
        {
            entry = cur;
            return true;
        }
        entry = default;
        return false;
    }

    public int ActiveCount(float now)
    {
        int count = 0;
        foreach (var kv in _entries)
            if (kv.Value.IsActive(now)) count++;
        return count;
    }

    public bool Set(string exKey, float until, DeferKind kind, string why, string reason = null)
    {
        if (string.IsNullOrEmpty(exKey)) return false;
        if (_entries.TryGetValue(exKey, out var cur) && cur.Until > until) return false;
        _entries[exKey] = new StepDeferEntry(until, kind, why, reason);
        if (_entries.Count > 256)
        {
            var gone = new List<string>();
            foreach (var kv in _entries)
                if (kv.Value.Until < until - 600f) gone.Add(kv.Key);
            foreach (var k in gone) _entries.Remove(k);
        }
        return true;
    }

    public bool Release(string exKey)
        => !string.IsNullOrEmpty(exKey) && _entries.Remove(exKey);

    public void RestoreEntry(string exKey, StepDeferEntry entry)
    {
        if (string.IsNullOrEmpty(exKey)) return;
        _entries[exKey] = entry;
    }

    public string FormatActive(float now, Func<string, string> placeSay, int max = 4)
    {
        var list = new List<string>();
        foreach (var kv in _entries)
        {
            if (kv.Value.IsActive(now) && list.Count < max)
            {
                string place = placeSay != null ? placeSay(kv.Key) : kv.Key;
                list.Add($"{place}: {kv.Value.Why} — {kv.Value.Until - now:F0}초 뒤 다시 고름");
            }
        }
        return string.Join(", ", list);
    }
}

// Suppresses duplicate rest-wait notifications for the same key and expiry window.
public sealed class RestNotifyGate
{
    string _saidKey = "";
    float _saidUntil = -1f;

    public bool ShouldNotify(string key, float until)
    {
        string k = key ?? "";
        return !(k == _saidKey && Math.Abs(until - _saidUntil) < 0.01f);
    }

    public void MarkNotified(string key, float until)
    {
        _saidKey = key ?? "";
        _saidUntil = until;
    }
}
