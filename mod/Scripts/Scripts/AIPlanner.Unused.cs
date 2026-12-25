// AIPlanner — 안 쓰는 물건 정리 X6 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 4-2 · 4-3 · 4-4; 묶음 ②): the planner's side of the gear judgment —
// tidy_ask.gear for the report being built (plan end, standing periodic report or retry, AIPlanner.BagTidy.cs BagTidyGather), the asking
// member of the main base (Q6 (a) UnusedAskLease), the answer's "gear" held from Apply to the answer's end and taken there (or put back with
// the lines: a dropped answer, a stale-twice one, an answer not taken), and the world's judged ledger (AIPlayers/<world>/unused-gear.json; a
// file of another form is left unread and never saved over). The rules are Core (AIUnusedGear, AIGearJudged, AIUnusedAsk); everything here
// runs only with AITestSwitches.ChestSortActive — off, nothing is read, kept or written. This build marks only (X7a · X7b move).
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;

public static partial class AIPlanner
{
    // the world's ledger and the asking member (one per world; a readonly holder: not a W state, 7-1-1 '저장') — Core GearJudgedSlot (고침 2: its Reset tested by value)
    private static readonly GearJudgedSlot _unusedWorld = new GearJudgedSlot();
    private static AIReadAhead<GearJudged> _unusedAhead;
    private sealed class SettleUnusedSlot { public World Server; public Entity Player; public string Me; public GearFacts Facts; public List<string> UnusedChests; }
    private static SettleUnusedSlot _settleUnused;
    private static int _settleUnusedDepth;
    private const string UnusedLeaseBase = "main";   // one main base per world
    private static long UnusedNowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static long UnusedUnix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static string UnusedJudgedPath(string world) => Path.Combine(UnityEngine.Application.persistentDataPath, "AIPlayers", world, GearJudged.FileName);

    private readonly struct SettleUnusedScope : IDisposable { public void Dispose() => EndSettleUnusedScope(); }
    private static SettleUnusedScope BeginSettleUnusedScope() { _settleUnusedDepth++; return default; }
    private static void EndSettleUnusedScope() { if (_settleUnusedDepth > 0 && --_settleUnusedDepth == 0) _settleUnused = null; }
    private static void StoreSettleUnused(World server, Entity player, GearFacts facts, List<string> unusedChests)
    {
        if (_settleUnusedDepth <= 0 || facts == null) return;
        _settleUnused = new SettleUnusedSlot { Server = server, Player = player, Me = AIAgent.Cur?.Name ?? "", Facts = facts, UnusedChests = unusedChests };
    }
    private static bool TryTakeSettleUnused(World server, Entity player, out GearFacts facts, out List<string> unusedChests)
    {
        var slot = _settleUnused;
        _settleUnused = null;
        if (_settleUnusedDepth <= 0 || slot == null || !ReferenceEquals(slot.Server, server) || slot.Player != player || slot.Me != (AIAgent.Cur?.Name ?? ""))
        {
            facts = null; unusedChests = null;
            return false;
        }
        using (AIFrameProf.S("unused.facts.reuse"))
        {
            for (int i = 0; i < slot.Facts.Pieces.Count; i++) { slot.Facts.Pieces[i].Guard = false; slot.Facts.Pieces[i].PlanUse = GearPlanUse.None; }
            AIShare.UnusedGuards(server, player, slot.Facts.Me, slot.Facts.Pieces);
        }
        facts = slot.Facts;
        unusedChests = slot.UnusedChests;
        return true;
    }

    private static void UnusedReadAhead(string w)
    {
        if (string.IsNullOrEmpty(w) || !AITestSwitches.ChestSortActiveFromFiles()) return;
        if (_unusedWorld.World == w && _unusedWorld.J != null) return;
        string path = UnusedJudgedPath(w);
        if (_unusedAhead != null && _unusedAhead.Key == w && string.Equals(_unusedAhead.Path, path, StringComparison.Ordinal)) return;
        try { _unusedAhead = AIReadAhead<GearJudged>.StartWork(AIRecords.Writer, w, path, () => ReadUnusedOffMain(path)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: read ahead could not be started (first use reads the file)", e); }
    }
    internal static GearJudged ReadUnusedOffMain(string path)
        => GearJudged.Parse(AIReadAheadFiles.ReadPrimaryOrTmp(path, GearJudged.FileName, AICharLoad.LooksWhole, ""));
    private static GearJudged UnusedJudged()
    {
        var u = _unusedWorld; string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return null;
        if (u.World == w)
        {
            if (u.J != null) { if (u.Dirty && UnusedNowMs >= u.RetryMs) UnusedSave(); return u.J; }
            if (UnusedNowMs < u.RetryMs) return null;
        }
        // 고침 1 (검수 하-1): the lease clears itself on another world (UnusedAskLease.World, looked at before the lease is taken)
        u.Reset(w);
        string path = UnusedJudgedPath(w);
        if (AIReadAheadFiles.TryTakeFor(ref _unusedAhead, AIRecords.Writer, w, path, 0, out var aheadG))
        {
            if (aheadG == null) { u.J = new GearJudged(); u.MemoryOnly = true; AIPlayerSpikeMod.Log($"UNUSED: {path} is not a judged-gear file of this form — left as it is (never saved over); kept in memory only"); return u.J; }
            u.J = aheadG; AIPlayerSpikeMod.Log($"UNUSED: read {path} ({aheadG.Count} pieces)");
            return aheadG;
        }
        try
        {
            bool waited = AIRecords.WaitPath(path, "unused-gear.json load");
            if (!waited)
            {
                u.RetryMs = UnusedNowMs + 5000;
                AIPlayerSpikeMod.Log($"UNUSED: {path} writer busy (no gear lines, read again in 5 s)");
                return null;
            }
            string text = "";
            if (File.Exists(path)) text = File.ReadAllText(path, System.Text.Encoding.UTF8);
            else if (File.Exists(path + ".tmp"))
            {
                string tmpText = File.ReadAllText(path + ".tmp", System.Text.Encoding.UTF8);
                if (AICharLoad.LooksWhole(tmpText)) text = tmpText;
            }
            var g = GearJudged.Parse(text);
            if (g == null) { u.J = new GearJudged(); u.MemoryOnly = true; AIPlayerSpikeMod.Log($"UNUSED: {path} is not a judged-gear file of this form — left as it is (never saved over); kept in memory only"); return u.J; }
            u.J = g; AIPlayerSpikeMod.Log($"UNUSED: read {path} ({g.Count} pieces)");
            return g;
        }
        catch (Exception e) { u.RetryMs = UnusedNowMs + 5000; AIPlayerSpikeMod.LogError($"UNUSED: {path} not read (no gear lines, read again in 5 s)", e); return null; }
    }
    private static void UnusedSave()
    {
        var u = _unusedWorld;
        if (u.J == null || string.IsNullOrEmpty(u.World)) return;
        if (u.MemoryOnly) { u.Dirty = false; return; }
        string world = u.World;
        string path = UnusedJudgedPath(world);
        var target = u.J;
        try
        {
            string text = target.Write();
            u.Dirty = false;
            AIRecords.Writer.Replace(path, text, AIRecordWriter.Utf8, null, failedPath =>
            {
                if (ReferenceEquals(u.J, target) && u.World == world && string.Equals(path, failedPath, StringComparison.Ordinal))
                {
                    u.Dirty = true;
                    u.RetryMs = UnusedNowMs + 5000;
                }
            });
        }
        catch (Exception e) { u.Dirty = true; u.RetryMs = UnusedNowMs + 5000; AIPlayerSpikeMod.LogError($"UNUSED: {path} not saved (kept in memory, tried again)", e); }
    }

    // ---- the asking member (Q6 (a)): a report that may carry tidy_ask takes the lease when free and renews it when held (고침 1 중-1, HEAD: only
    // such a report — a member under the host's stop or otherwise unable to judge lets it lapse after 15 minutes); a report outside the main
    // base releases it. The world is looked at first (고침 1 하-1: a new session's first lease is never cleared after it is taken)
    private static bool UnusedAsker(bool inMain, bool mayAsk)
    {
        var lease = _unusedWorld.Lease; string me = AIAgent.Cur.Name ?? ""; long ms = UnusedNowMs;
        lease.World(AIPlayerSpikeMod.WorldId ?? "");
        bool was = lease.Holder(UnusedLeaseBase, ms) == me;
        bool got = lease.Look(UnusedLeaseBase, me, inMain, mayAsk, ms);
        if (got && !was) AIPlayerSpikeMod.Log($"UNUSED {me}: the asking member of the main base (15 min, renewed at each report that may carry the gear lines)");
        return got;
    }

    // Selects due unused-gear pieces and fixes u1..uk ordering before report rendering.
    private static UnusedGearDraft UnusedGearGather(World server, Entity player, int reportId, string trigger, bool retry, bool asker, float now)
    {
        var j = UnusedJudged(); if (j == null) return null;
        long unix = UnusedUnix;
        if (!TryTakeSettleUnused(server, player, out var f, out var unusedChests))
            f = AIUnusedGearFacts.Read(server, player, true, out unusedChests);
        var ev = j.LookNotes(f.Pieces, f.Me, true, unusedChests, unix, f.NotRead);
        if (ev.Count > 0) { foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true); _unusedWorld.Dirty = true; UnusedSave(); }
        var draft = AIReportGear.SelectUnusedGear(f, p => !p.Guard && (p.At == GearAt.Bag && p.Owner == f.Me || asker && p.At == GearAt.Chest) && j.Due(p, AIUnusedGear.KindBest(f.Pieces, p.Kind), unix));
        var asked = S.UnusedAsked;
        if (draft.Asked.Count == 0 || !retry && !asked.Shows(draft.Sig, now)) return null;
        asked.Asked(reportId, new GearLines { Asked = draft.Asked, Sig = draft.Sig }, now);
        int chest = draft.Asked.FindAll(p => p.At == GearAt.Chest).Count;
        AIPlayerSpikeMod.Log($"UNUSED {f.Me}: report #{reportId} {trigger} carries tidy_ask.gear: {draft.KindOrder.Count} lines, {draft.Asked.Count} pieces (bag {draft.Asked.Count - chest}, chest {chest}){(asker ? " — the asking member" : "")}, {draft.Chars} chars");
        return draft;
    }

    // ---- the answer's "gear" (Apply, beside the lock): held until the answer's end (a set may yet not be taken: the plan-limit re-ask)
    private static void UnusedGearPending(PlanAnswer an, bool talkOnly)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var asked = S.UnusedAsked;
        asked.Pending = an?.Gear; asked.PendingBad = an?.GearBad; asked.PendingTalkOnly = talkOnly; asked.PendingReport = _reqReport;
    }
    // ---- the answer's end (BagTidyAnswerEnd): taken → the gear judged (this report's numbers, the pieces still the same, 2-7's guards; the
    // shown pieces with no value: no answer); not taken or stale twice → the lines and their signature back (4-3, one retry)
    // 고침 1 (검수 중-2): what to do is Core's decision (AITidyAskEnd.Decide); here only its doing
    private static void UnusedAnswerEnd(int report, bool taken)
    {
        var asked = S.UnusedAsked;
        bool pend = asked.PendingReport == report;
        var gear = pend ? asked.Pending : null; var bad = pend ? asked.PendingBad : null; bool talk = pend && asked.PendingTalkOnly;
        var action = AITidyAskEnd.Decide(asked, report, taken);
        AITidyAskEnd.ClearPending(asked);
        bool mine = asked.Report == report, given = gear != null && gear.Count > 0 || bad != null && bad.Count > 0;
        if (action == AskEndAct.None) return;
        if (action == AskEndAct.Drop)
        {
            if (given) AIPlayerSpikeMod.Log($"UNUSED {AIAgent.Cur.Name}: report #{report} gear dropped ({(talk ? "stale twice" : "the answer not taken")})");
            if (mine) { UnusedAskLog(report, asked.Shown.Count, "dropped"); asked.Dropped(); }
            return;
        }
        try
        {
            GearFacts f = null;
            if (mine && AIGoalCountSources.Current(out var server, out var player)) f = AIUnusedGearFacts.Read(server, player, true, out _);
            if (mine && f == null) { UnusedAskLog(report, asked.Shown.Count, "dropped"); asked.Dropped(); return; }   // not readable now: put back
            GearPiece Now(AskedPiece ap) => f?.Pieces.Find(p => p.Key == ap.Key && (ap.AtChest ? p.At == GearAt.Chest : p.At == GearAt.Bag));
            var r = AIUnusedAsk.Take(asked, report, gear, bad, Now);
            var j = UnusedJudged(); long unix = UnusedUnix;
            if (j != null && f != null)
            {
                foreach (var t in r.Taken) j.Answer(t.p, t.v, AIUnusedGear.KindBest(f.Pieces, t.p.Kind), AIAgent.Cur.Name, unix);
                foreach (var p in r.NoAnswer) j.NoAnswer(p, AIUnusedGear.KindBest(f.Pieces, p.Kind), unix);
                if (r.Taken.Count > 0 || r.NoAnswer.Count > 0) { _unusedWorld.Dirty = true; UnusedSave(); }
            }
            if (r.Event != null)
            {
                var takenEntries = new (string U, Judge Judge, string RawWord)[r.Taken.Count];
                for (int i = 0; i < r.Taken.Count; i++) takenEntries[i] = (r.Taken[i].u, r.Taken[i].v, r.Taken[i].w);
                AddEventRecord(EventRecord.StorageGearAnswerApplied(report, takenEntries, r.Refused), force: true);
                AIPlayerSpikeMod.Log($"UNUSED {AIAgent.Cur.Name}: report #{report} {r.Event}");
            }
            if (mine) { UnusedAskLog(report, asked.Shown.Count, r.Taken.Count > 0 || r.Refused.Count > 0 ? "yes" : "no"); asked.Taken(); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the answer's gear failed (its lines put back)", e); if (mine) asked.Dropped(); }
    }
    // X6 9 (Q4 판정, 7-3): one line per report that carried gear lines — whether a gear answer came
    private static void UnusedAskLog(int report, int pieces, string answered) => AIPlayerSpikeMod.Log($"UNUSED-ASK #{report} gear={pieces} answered={answered}");

}
