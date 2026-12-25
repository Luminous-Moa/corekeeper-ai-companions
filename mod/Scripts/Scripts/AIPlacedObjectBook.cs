// AIPlacedObjectBook — 기지 설계 ②단계 N0 (설계 2026-11-16-기지설계-2단계 design.md 3.2 '장부', 4.5, 6장 N0): the game side of the
// world's placed-object ledger (Core/AIPlacedObjects.cs, AIPlayers/<world>/placed-objects.json). Always on (no switch: the ledger is
// written with the base design and its ②단계 switches off, so the objects placed before they run are known). The one writer of the
// file: the ledger in memory, one file written 5 s later off the game thread (AIBatchWriter, as the wall ledger), never an exception out.
//   Note        a station / chest / pot seen placed at the tile of its entity position (PlaceSkill's three confirms, AIPlace.cs) → a row
//               (by this member, origin ai); the other facility the ledger had there and the line this one closes: AIFacilityBook.Placed
//   ForgetRead  the base design's map read (AIBasePlan.ReadDone): the rows inside the read with no object of their item now dropped —
//               the ones the facility looks judge (AIFacilityBook) are left to them
//   Ledger      the world's ledger (null while its file is not read or is broken) — the base design reads it only with a ②단계 switch on
//   Changed     the ledger changed by a facility look (AIFacilityBook): written with the next batch
//   FlushNow    as the wall ledger's (called from AIPlacedWallBook.FlushNow, so the world left writes both batches)
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIPlacedObjectBook
{
    public const float ReadAgainSeconds = 5f;
    public const int SaveDelayMs = 5000;
    static string _world;
    static AIPlacedObjects _book = new AIPlacedObjects();
    static bool _read, _broken;
    static AIBasePlanStore.Load _lastLoad = AIBasePlanStore.Load.None;
    static float _readAt = -999f;
    static readonly Dictionary<string, AIBatchWriter> Writers = new Dictionary<string, AIBatchWriter>(StringComparer.Ordinal);
    static AIBatchWriter WriterFor(string path)
    {
        if (!Writers.TryGetValue(path, out var wr))
            Writers[path] = wr = new AIBatchWriter(SaveDelayMs, (p, text) =>
            {
                if (!AIBasePlanStore.SaveText(p, text, AIPlacedWalls.DiskFiles(null))) throw new System.IO.IOException($"{AIPlacedObjects.FileName} not saved to {p}");
            });
        return wr;
    }

    public static string PathOf(string world) => System.IO.Path.Combine(Application.persistentDataPath, AIPlacedObjects.RelPath(world));

    // PlaceSkill's confirm: item (a station, a chest or a pot) seen placed by the current member, its entity at pos
    // ②단계 N8 (4.5): movedPerson — a person's object moved here with the host's yes: origin unknown, moved now (it stays a person's)
    public static void Note(ObjectID item, float3 pos, bool movedPerson = false)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w) || item == ObjectID.None) return;
            var bases = new List<(int x, int y)>();
            foreach (var b in AIBase.WorldBases()) bases.Add((b.x, b.y));
            var book = Book(w);
            var t = AIBody.TileOf(pos);
            string by = AIAgent.Cur?.Name ?? "";
            long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); string origin = movedPerson ? AIPlacedObjects.Unknown : AIPlacedObjects.Ai;
            bool Put() => book.Note(t.x, t.y, item.ToString(), by, origin, unix, movedPerson ? unix : 0, bases);
            List<FacilityEvent> changes = null;
            if (!(_read && !_broken ? AIFacilityBook.Placed(book, t.x, t.y, item, Put, out changes) : Put())) return;
            origin = book.At(t.x, t.y)?.Origin ?? origin;   // unknown when it stands for one no member had placed
            AIPlayerSpikeMod.Log($"PLACEDOBJ note {item} ({t.x},{t.y}) by={by} origin={origin}{(movedPerson ? " moved" : "")} — {book.Count} object(s){(_read ? "" : " (file not read yet: not saved)")}");
            Save(w, book);
            AIFacilityBook.Follow(changes);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: note failed", e); }
    }

    /// <summary>TPC R1 (결함 후보 5): an object of item taken off (x, y) by a base move (AIBaseTidyRun.Off) — that tile's row of item dropped at
    /// once, or the line that waits opened for it closed.</summary>
    public static void Moved(int x, int y, string item)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w)) return;
            var book = Book(w);
            if (!AIFacilityLedger.Leave(book, x, y, item, out var line)) return;
            AIPlayerSpikeMod.Log($"PLACEDOBJ forget ({x},{y}) moved away");
            Save(w, book);
            if (line != null) AIFacilityBook.Follow(new List<FacilityEvent> { line });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: moved forget failed", e); }
    }

    /// <summary>A facility look changed the ledger given by Ledger: written with the next batch.</summary>
    public static void Changed(AIPlacedObjects book)
    {
        if (_world != null && ReferenceEquals(book, _book)) Save(_world, book);
    }

    // the base design's map read (AIBasePlan.ReadDone, game thread): the rows inside the read with no object of their item dropped, but
    // those the facility looks judge (a broken file: all of them)
    public static void ForgetRead(AreaInput a)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w) || a == null) return;
            var book = Book(w);
            var gone = book.ForgetRead(a, _read && !_broken ? o => !AIFacilityBook.Judges(o) : (Func<PlacedObject, bool>)null);
            if (gone.Count == 0) return;
            foreach (var g in gone) AIPlayerSpikeMod.Log($"PLACEDOBJ forget ({g.x},{g.y}) gone");
            Save(w, book);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: forget failed", e); }
    }

    // the world's ledger — null while its file is not read (an IO failure now: read again 5 s later; a newer version: never) or broken
    public static AIPlacedObjects Ledger(string world)
    {
        if (string.IsNullOrEmpty(world)) return null;
        try { var b = Book(world); return _read && !_broken ? b : null; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: ledger read failed", e); return null; }
    }
    // 수리대 챙기기 (설계 2.4, called only with firstrepair on): known — the ledger read and not broken (하-3: a broken session neither reads
    // nor puts a first, so a new file without firsts is written only as before); the first of item there, filled once from the rows when
    // there is none (하-4: a station row kept in a base's reach)
    public static bool EverPlaced(string item, out bool known, bool fill = true)
    {
        known = false;
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            var b = Ledger(w);
            if (b == null) return false;
            known = true;
            if (b.First(item) > 0) return true;
            if (!fill || !b.FirstFromRows(item)) return false;
            AIPlayerSpikeMod.Log($"PLACEDOBJ first {item} from the ledger's rows (no notice)");
            Save(w, b);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: first read failed", e); known = false; return false; }
    }
    /// <summary>The first of item put into the read ledger (now); true only when it is new. Not read / broken: false (nothing put).</summary>
    public static bool NoteFirst(string item, string why)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            var b = Ledger(w);
            if (b == null || !b.NoteFirst(item, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return false;
            AIPlayerSpikeMod.Log($"PLACEDOBJ first {item}: {why}");
            Save(w, b);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: first note failed", e); return false; }
    }
    public static string State => _broken ? "broken file kept as .bad (no ledger until the next world read)" : _read ? "read" : _lastLoad == AIBasePlanStore.Load.Future ? "newer version (not read)" : _lastLoad == AIBasePlanStore.Load.Unreadable ? "unreadable now" : "not read yet";

    static void Save(string w, AIPlacedObjects book)
    {
        if (_read) WriterFor(PathOf(w)).Post(PathOf(w), book.Write(), e => AIPlayerSpikeMod.LogError("PLACEDOBJ: save failed", e));
    }

    // the world left (AIPlacedWallBook.FlushNow — from AIBasePlan.Left and the hosted frame's leave): the waiting 5 s batch written at once
    public static void FlushNow()
    {
        try { if (_world != null && Writers.TryGetValue(PathOf(_world), out var wr)) wr.Flush(e => AIPlayerSpikeMod.LogError("PLACEDOBJ: save on leaving the world failed", e)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDOBJ: flush failed", e); }
    }

    // the world's ledger: read once per world (the notes made while it could not be read are kept and put in)
    static AIPlacedObjects Book(string w)
    {
        if (_world != w && _world != null && Writers.TryGetValue(PathOf(_world), out var left)) left.Flush(e => AIPlayerSpikeMod.LogError("PLACEDOBJ: save on leaving the world failed", e));
        if (_world != w) { _world = w; _book = new AIPlacedObjects(); _read = false; _broken = false; _lastLoad = AIBasePlanStore.Load.None; _readAt = -999f; }
        float now = Time.realtimeSinceStartup;
        if (!_read && now - _readAt >= ReadAgainSeconds)
        {
            _readAt = now;
            var load = AIPlacedObjects.TryLoad(PathOf(w), AIPlacedWalls.DiskFiles(AIPlayerSpikeMod.Log), out var fromFile);
            _lastLoad = load;
            if (load == AIBasePlanStore.Load.Read || load == AIBasePlanStore.Load.None || load == AIBasePlanStore.Load.Bad)
            {
                fromFile.Merge(_book);
                _book = fromFile; _read = true; _broken = load == AIBasePlanStore.Load.Bad;
                AIPlayerSpikeMod.Log($"PLACEDOBJ: {PathOf(w)} {(load == AIBasePlanStore.Load.Read ? "read" : load == AIBasePlanStore.Load.Bad ? "broken (kept as .bad): the objects noted from now on are kept, but no ledger is given" : "not there yet")} — {_book.Count} object(s)");
            }
        }
        return _book;
    }
}
