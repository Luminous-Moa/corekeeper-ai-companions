// One read window per preparation. Snapshot keys are pinned at the observation, other keys on first read.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Entities;

public sealed class AILiveWorld : IAIWorld
{
    public sealed class Ctx
    {
        public World Server; public Entity Player; public float TObs;
    }

    static readonly Dictionary<string, Func<Ctx, string>> _providers = new Dictionary<string, Func<Ctx, string>>(StringComparer.Ordinal);

    public static void Provide(string key, Func<Ctx, string> live) => _providers[key] = live;

    /// <summary>The window of the preparation being stepped (set around its steps); null outside one.</summary>
    public static AILiveWorld Active;

    public readonly Ctx Context;
    public readonly AIWorldRecord Record = new AIWorldRecord();
    readonly Dictionary<string, string> _first = new Dictionary<string, string>(StringComparer.Ordinal);
    // Preserve a failed read so the build fails if it requests that key.
    readonly Dictionary<string, Exception> _failed = new Dictionary<string, Exception>(StringComparer.Ordinal);
    long _snapTicks, _readTicks;
    long _liveTicks;

    AILiveWorld(Ctx ctx) { Context = ctx; }

    /// <summary>S0w: the wide observation snapshot of this preparation (null: a window outside a preparation's observation).</summary>
    public AIWCapture Capture;
    public AIAgent Agent;
    /// <summary>Tiles outside the view pinned at their first read.</summary>
    public readonly Dictionary<string, string> TileFirst = new Dictionary<string, string>(StringComparer.Ordinal);
    /// <summary>S0w: calculation records this preparation used (2.5 (나)).</summary>
    public void UseCalc(string id, float age, float moved, string kind = null)
    {
        if (string.IsNullOrEmpty(id)) { Record.Marks.Add("missing(calc:" + (kind ?? "?") + ")"); return; }
        foreach (var c in Record.Calc) if (c.Id == id) return;
        Record.Calc.Add(new AICalcRef { Id = id, Age = age, Moved = moved });
    }

    /// <summary>S0w: the wide keys (s:, w., tile:, mem:) — pinned at the observation; a tile outside the view at its first read.</summary>
    string Wide(string key, out bool wide)
    {
        wide = true;
        if (key.StartsWith(AIWorldKeys.Wide.State, StringComparison.Ordinal))
            return Capture == null ? null : Capture.StateText(key);   // from the frozen copy (S0 live run)
        if (key.StartsWith(AIWorldKeys.Wide.Obs, StringComparison.Ordinal)) return Capture?.Obs(key);
        if (key.StartsWith(AIWorldKeys.Wide.Mem, StringComparison.Ordinal))
            return Capture == null ? null : AIWState.MemAt(Capture, key.Substring(AIWorldKeys.Wide.Mem.Length));   // the writer's journal (S0 live run)
        if (AIWorldKeys.Wide.ParseTile(key, out int x, out int y))
        {
            if (Capture != null && x >= Capture.X0 && x <= Capture.X1 && y >= Capture.Y0 && y <= Capture.Y1 && Capture.TileRev >= 0)
                return AIWTiles.At(x, y, Capture.TileRev);   // the view's tiles are in the tile journal at the observation's revision
            string e = AIWorldKeys.Wide.TileEntry(x, y);
            if (TileFirst.TryGetValue(e, out var f)) return f;
            f = LiveTile(x, y);
            if (f == null) return null;
            TileFirst[e] = f;
            AIWTiles.Set(x, y, f);
            return f;
        }
        wide = false;
        return null;
    }

    AITileReader _tr;
    string LiveTile(int x, int y)
    {
        try
        {
            if (_tr == null) _tr = new AITileReader(Context.Server);
            var sb = new System.Text.StringBuilder(16);
            foreach (var l in _tr.Layers(new Unity.Mathematics.int2(x, y)))
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append(((int)l.tileType).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('.').Append(l.tileset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("window: tile read failed", e); return null; }
    }

    /// <summary>The window of a preparation, captured at its observation (o.time).</summary>
    public static AILiveWorld Observe(World server, Entity player, float tObs)
    {
        var w = new AILiveWorld(new Ctx { Server = server, Player = player, TObs = tObs });
        long t0 = Stopwatch.GetTimestamp();
        foreach (var k in AIWorldKeys.All(AIWorldKeyKind.Snapshot))
        {
            string v = w.Live(k);
            if (v != null) w.Record.Obs[k] = v;
        }
        w._snapTicks = Stopwatch.GetTimestamp() - t0;
        return w;
    }

    string Live(string key)
    {
        if (!_providers.TryGetValue(key, out var p)) return null;
        try { return p(Context) ?? ""; }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("window: live read of " + key + " failed", e);
            Record.Marks.Add("read-fail(" + key + ")");
            _failed[key] = e;
            return null;
        }
    }

    /// <summary>F1: a live read the build itself asked for; its provider's time is the game's own, not the recording's.</summary>
    string LiveTimed(string key)
    {
        long t0 = Stopwatch.GetTimestamp();
        try { return Live(key); }
        finally { _liveTicks += Stopwatch.GetTimestamp() - t0; }
    }

    void ThrowIfFailed(string key)
    {
        if (_failed.TryGetValue(key, out var e)) throw new InvalidOperationException("window: read of " + key + " failed", e);
    }

    public string Get(string key)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            string wv = Wide(key, out bool wide);
            if (wide) return wv;
            ThrowIfFailed(key);   // S-a: failed at the observation
            if (Record.Obs.TryGetValue(key, out var v)) return v;
            if (_first.TryGetValue(key, out v)) return v;
            v = LiveTimed(key);
            ThrowIfFailed(key);
            if (v == null) return null;
            _first[key] = v;
            Record.Reads.Add(new KeyValuePair<string, string>(key, v));
            return v;
        }
        finally { _readTicks += Stopwatch.GetTimestamp() - t0; }
    }

    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    public double SnapMs => Ms(_snapTicks);
    /// <summary>The window's own read cost (F1: without the providers' time at first reads, which is LiveCalcMs).</summary>
    public double ReadMs => Ms(Math.Max(0, _readTicks - _liveTicks));
    /// <summary>Time spent in the live providers on first reads.</summary>
    public double LiveCalcMs => Ms(_liveTicks);
}
