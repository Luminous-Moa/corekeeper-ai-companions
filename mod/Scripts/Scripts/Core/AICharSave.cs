// AICharSave — the AI character file (AIPlayers/<world>/<name>.json: inventory, equipment, skills) written by the record
// writer (Core/AIRecordWriter.cs) instead of on the main thread (2026-11-14 charsave, work/2026-11/2026-11-13-준비계산-나누기/
// charsave-impl-1.md). AICharacterStore.Write did ToJson, WriteAllText(tmp), Delete(path), Move(tmp, path) on the main
// thread every 60 s per AI: 46–161 ms waits when the disk stalled (wait-frames.md), and a Move that failed after the
// Delete (antivirus holding the tmp) lost the character file.
// - The JSON is made by the caller on the main thread (JsonUtility); only the string comes here. The bytes on disk are
//   the old ones: UTF-8 without a BOM (AIRecordWriter.Utf8 = the old new UTF8Encoding(false)), the same text.
// - The writer's whole-file replace: tmp -> File.Replace (the original kept until the new file is in, retried on a
//   sharing violation; a write that still fails leaves the file as it was).
// - A write that failed for good marks the character dirty (Dirty; AgainDue after AgainSecs: the mod saves again
//   sooner than the 60 s period). Only the newest post counts: a failure of an older one whose newer post is already
//   queued says nothing (the newer one carries the newer data).
// - Check: before a read, the newest post's own result at once (its failure callback comes only at the next Pump).
// Unity-free (Tools/core-tests CharSaveTests).
using System;
using System.Diagnostics;

public sealed class AICharSave
{
    public double AgainSecs = 10;      // a failed write is tried again after this (not every frame while the file is locked)
    public Action<string> OnDirty;     // the mod's log line (main thread: Pump, or Check)

    private int _gen;
    private long _dirtyAt;

    public string Path { get; private set; }   // the file of the newest post
    public long Seq { get; private set; }      // the writer's number of the newest post (0: none)
    public bool Dirty { get; private set; }

    // the whole file through the writer; the dirty flag goes down with the snapshot
    public long Post(AIRecordWriter w, string path, string json)
    {
        int gen = ++_gen;
        Path = path; Dirty = false;
        Seq = w.Replace(path, json, AIRecordWriter.Utf8, null, p => Failed(gen, p));
        return Seq;
    }

    private void Failed(int gen, string p)
    {
        if (gen != _gen || !string.Equals(p, Path, StringComparison.OrdinalIgnoreCase) || Dirty) return;
        Dirty = true; _dirtyAt = Stopwatch.GetTimestamp();
        try { OnDirty?.Invoke(p); } catch { }
    }

    // After the writer reached the newest post (a wait before a read): its failure, now rather than at the next Pump.
    public void Check(AIRecordWriter w)
    {
        if (Seq <= 0 || !w.IsDone(Seq)) return;
        if (w.FailedBetween(Seq - 1, Seq) != null) Failed(_gen, Path);
    }

    // the mod's periodic save: a failed write is saved again this soon. True at most once per AgainSecs (a save that is
    // skipped does not make it true every frame); the next post takes the flag down.
    public bool AgainDue()
    {
        if (!Dirty) return false;
        long now = Stopwatch.GetTimestamp();
        if ((now - _dirtyAt) / (double)Stopwatch.Frequency < AgainSecs) return false;
        _dirtyAt = now;
        return true;
    }

    // another file from now on (a join of another world): what belonged to the old one is not this one's any more
    public void Forget() { _gen++; Path = null; Seq = 0; Dirty = false; }
}
