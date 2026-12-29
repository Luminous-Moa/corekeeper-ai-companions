// AIPlanner — 안 쓰는 물건 정리 X6 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 4-2 · 4-3 · 4-4; 묶음 ②): the planner's side of the gear judgment —
// tidy_ask.gear for the report being built (plan end, standing periodic report or retry, AIPlanner.BagTidy.cs BagTidyGather), the asking
// member of the main base (Q6 (a) UnusedAskLease), the answer's "gear" held from Apply to the answer's end and taken there (or put back with
// the lines: a dropped answer, a stale-twice one, an answer not taken), and the world's judged ledger (AIPlayers/<world>/unused-gear.json; a
// file of another form is left unread and never saved over). The rules are Core (AIUnusedGear, AIGearJudged, AIUnusedAsk); everything here
// runs only with AITestSwitches.ChestSortActive — off, nothing is read, kept or written. This build marks only (X7a · X7b move). The deep thought's
// side: what a report shows it (DeepGearGather, in the bridge's side value) and its judgments in the reply put into the ledger (DeepGearApply). While
// it is on, the surface is asked about its own new bag pieces only, in short, and the base's chests are the deep thought's of one member.
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;

public static partial class AIPlanner
{
    // the world's ledger and the asking member (one per world; a readonly holder: not a W state, 7-1-1 '저장') — Core GearJudgedSlot (고침 2: its Reset tested by value)
    private static readonly GearJudgedSlot _unusedWorld = new GearJudgedSlot();
    private static AIReadAhead<GearJudged> _unusedAhead;
    private const string UnusedLeaseBase = "main";   // one main base per world
    private static long UnusedNowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static long UnusedUnix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static string UnusedJudgedPath(string world) => Path.Combine(UnityEngine.Application.persistentDataPath, "AIPlayers", world, GearJudged.FileName);

    private static void UnusedReadAhead(string w)
    {
        if (string.IsNullOrEmpty(w)) return;
        if (_unusedWorld.World == w && _unusedWorld.J != null) return;
        string path = UnusedJudgedPath(w);
        if (_unusedAhead != null && _unusedAhead.Key == w && string.Equals(_unusedAhead.Path, path, StringComparison.Ordinal)) return;
        try { _unusedAhead = AIReadAhead<GearJudged>.StartWork(AIRecords.Writer, w, path, () => ReadUnusedOffMain(path)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the read could not be started", e); }
    }
    internal static GearJudged ReadUnusedOffMain(string path)
        => GearJudged.Parse(AIReadAheadFiles.ReadPrimaryOrTmp(path, AICharLoad.LooksWhole, ""));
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
        UnusedReadAhead(w);   // unless its read runs already
        bool taken = AIReadAheadFiles.TryTakeFor(ref _unusedAhead, AIRecords.Writer, w, path, out var g, out var failed);
        if (!taken && _unusedAhead != null) return null;   // still read
        if (!taken || failed != null) { u.RetryMs = UnusedNowMs + 5000; AIPlayerSpikeMod.LogError($"UNUSED: {path} not read (no gear lines, read again in 5 s)", failed); return null; }
        if (g == null) { u.J = new GearJudged(); u.MemoryOnly = true; AIPlayerSpikeMod.Log($"UNUSED: {path} is not a judged-gear file of this form — left as it is (never saved over); kept in memory only"); return u.J; }
        u.J = g; AIPlayerSpikeMod.Log($"UNUSED: read {path} ({g.Count} pieces)");
        return g;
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
            u.Dirty = false; target.TakeChanged();   // all of it is in the text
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

    // the ledger's records follow the pieces to where they are now; a mark cleared on the way is an event
    private static void UnusedLook(GearJudged j, GearFacts f, ICollection<string> unusedChests, long unix)
    {
        var ev = j.LookNotes(f.LedgerPieces(), f.Me, f.ChestsRead, unix, f.Unread, unusedChests);
        foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true);
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
    }
    // this member's records, and that chest's when one is given (chests: every chest of the main base), put where the pieces are now; what was read (null: not
    // looked at). Called right before a request whose confirmation names the
    // piece by its slot (a chest put or take, a drop, a give, a salvage put, a repair), so a swap since the last look does not matter; right before
    // a sort of the bag or that chest, so every piece is known by its record when the slots change; and after a stand-up (the records of what went
    // into the grave end). With every chest: at the start of a batch salvage of the 안 씀 gear, and before it says nothing is left
    internal static GearFacts UnusedMatch(World server, Entity player, Entity chest = default, bool chests = false)
    {
        if (!AITestSwitches.ChestSortActive || server == null) return null;
        try
        {
            var j = UnusedJudged(); if (j == null) return null;
            GearFacts f; List<string> unusedChests;
            if (chests) f = AIUnusedGearFacts.Read(server, player, true, out unusedChests);
            else f = AIUnusedGearFacts.ReadMine(server, player, chest, out unusedChests);
            UnusedLook(j, f, unusedChests, UnusedUnix);
            return f;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the records could not be matched (they stay where they were)", e); return null; }
    }
    // a batch salvage may take the piece in that chest slot (its ledger key)
    internal static bool SalvageOk(string chestKey, bool inUnused) => AITestSwitches.ChestSortActive && GearJudged.SalvageOk(UnusedJudged()?.Get(chestKey), inUnused);
    // the main base's roles changed to now (was: its [안 씀] chests before): the pieces in one that is [안 씀] no more stay in it — their 안씀 marks go, no
    // event; its next look takes them in as new pieces
    internal static void UnusedLifted(List<string> was, ChestRoleTable now)
    {
        if (!AITestSwitches.ChestSortActive || was == null || now == null) return;
        was = was.FindAll(k => !now.IsUnused(k)); if (was.Count == 0) return;
        var j = UnusedJudged(); if (j == null) return;
        foreach (var k in was) j.ForgetMarks(k);
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
    }
    // the record of the piece in this member's slot (null: none); it follows the piece from then on
    internal static JudgedEntry UnusedMark(ObjectID item, int variation, int slot)
        => AITestSwitches.ChestSortActive && slot >= 0 ? UnusedJudged()?.Get(GearJudged.BagKey(AIAgent.Cur.Name, slot, item.ToString(), variation)) : null;
    // a confirmed salvage of that record's piece: it ends, no event (already gone: nothing)
    internal static void UnusedEnded(JudgedEntry mark)
    {
        if (!AITestSwitches.ChestSortActive || mark == null) return;
        var j = UnusedJudged(); if (j == null) return;
        j.Forget(j.KeyFor(mark));
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
    }
    // a confirmed drop or give of the piece in this member's slot: its record ends, no event
    internal static void UnusedLeft(ObjectID item, int variation, int slot)
    {
        if (!AITestSwitches.ChestSortActive || slot < 0) return;
        var j = UnusedJudged(); if (j == null) return;
        j.Forget(GearJudged.BagKey(AIAgent.Cur.Name, slot, item.ToString(), variation));
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
    }
    // a confirmed repair or reinforcement of the piece in this member's slot: the same piece, its durability now
    internal static void UnusedRepaired(ObjectID item, int variation, int slot, int dur)
    {
        if (!AITestSwitches.ChestSortActive || slot < 0) return;
        var j = UnusedJudged(); if (j == null) return;
        j.RaiseDur(GearJudged.BagKey(AIAgent.Cur.Name, slot, item.ToString(), variation), dur);
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
    }

    // The steps whose gear stays in the bag: those left of the running plan (currentDone: without the step that ended), of the held one and of
    // the one that stopped last; not the tidy steps put in by code
    internal static List<PlanStep> GearStepsLeft(bool currentDone)
    {
        var plan = S.Plan; var left = new List<PlanStep>();
        if (plan.Active) { if (plan.Current != null && !currentDone) left.Add(plan.Current); left.AddRange(plan.Rest()); }
        if (plan.StoppedAt != null) left.Add(plan.StoppedAt);
        if (plan.HeldStep != null) left.Add(plan.HeldStep);   // a held plan keeps its steps' gear
        left.AddRange(plan.HeldRest());
        if (plan.StoppedRest != null) left.AddRange(plan.StoppedRest);
        return AIUnusedGear.FilterPlanStepsForUse(left, plan.KindOf);
    }
    // the plan's step now has ended: the next one starts, or waits for an answer
    internal static bool GearStepDone => S._planNext && S.Plan.RestartStep == null || S.Plan.Paused != null;

    // Selects due unused-gear pieces and fixes u1..uk ordering before report rendering.
    private static UnusedGearDraft UnusedGearGather(World server, Entity player, int reportId, string trigger, bool retry, bool asker, float now)
    {
        var j = UnusedJudged(); if (j == null) return null;
        long unix = UnusedUnix;
        GearFacts f; List<string> unusedChests;
        if (S.DeepOn) f = AIUnusedGearFacts.ReadMine(server, player, Entity.Null, out unusedChests);
        else f = AIUnusedGearFacts.Read(server, player, true, out unusedChests);
        UnusedLook(j, f, unusedChests, unix);
        // the deep thought on: no comparison and no asking again for a risen best (-1)
        var draft = S.DeepOn ? AIReportGear.SelectShortGear(f, p => !p.Guard && p.At == GearAt.Bag && p.Owner == f.Me && j.Due(p, -1, unix, true))
            : AIReportGear.SelectUnusedGear(f, p => !p.Guard && (p.At == GearAt.Bag && p.Owner == f.Me || asker && p.At == GearAt.Chest) && f.Judgeable(p) && j.Due(p, AIUnusedGear.KindBest(f.Pieces, p.Kind), unix));
        var asked = S.UnusedAsked;
        if (draft.Asked.Count == 0 || !retry && !asked.Shows(draft.Sig, now)) return null;
        asked.Asked(reportId, new GearLines { Asked = draft.Asked, Sig = draft.Sig, Short = draft.Short }, now);
        int chest = draft.Asked.FindAll(p => p.At == GearAt.Chest).Count;
        AIPlayerSpikeMod.Log($"UNUSED {f.Me}: report #{reportId} {trigger} carries tidy_ask.gear: {(draft.Short ? draft.Asked.Count : draft.KindOrder.Count)} lines, {draft.Asked.Count} pieces (bag {draft.Asked.Count - chest}, chest {chest}){(asker ? " — the asking member" : "")}, {draft.Chars} chars");
        return draft;
    }

    // the values the deep thought's gear calculator reckons with (null: the deep thought off, or not read)
    internal static GearCalcFacts GearCalcGather(World server, Entity player, ReportFacts f)
    {
        if (!S.DeepOn) return null;
        using (AIFrameProf.S("rg.gearcalc")) return AIGearCalcFacts.Read(server, player, f);
    }

    // ---- the deep thought's side of a report: the bag's gear with its ledger numbers (null: no ledger, or the bag not read), and the base's chests when they
    // are to be judged and are this member's to judge. Made for every report; the chests are read only then
    internal static DeepGearFacts DeepGearGather(World server, Entity player)
    {
        if (!AITestSwitches.ChestSortActive || server == null) return null;
        try
        {
            var j = UnusedJudged(); if (j == null) return null;
            var f = AIUnusedGearFacts.ReadMine(server, player, Entity.Null, out var unusedChests);
            if (f.Unread.Contains(f.Me)) return null;
            long unix = UnusedUnix;
            UnusedLook(j, f, unusedChests, unix);
            var (free, total) = AIBody.MainBagSlots(server, player);
            var roles = AIShare.UnusedMainRoles(server, out _);
            var facts = AIDeepGear.Facts(j, f, unix, free, total,
                (item, variation, dur) => Enum.TryParse(item, out ObjectID id) ? AIUnusedGearFacts.Piece(server, new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, variation = variation, amount = dur } }) : null,
                roles == null ? (Func<string, bool>)null : roles.IsUnused);
            facts.Stock = DeepStockGather(server, player, j, unix);
            facts.Sets = AIGearSets.DeepFacts(server, player);
            return facts;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the deep thought's gear list failed (none in this report)", e); return null; }
    }
    // until every item of them was judged once (the ledger's StockDone): what is left; from then on: all of it, when the chests are nearly full
    private static DeepStockFacts DeepStockGather(World server, Entity player, GearJudged j, long unix)
    {
        if (!S.DeepOn || HostHoldOpen) return null;
        var at = AIBody.Pos(server, player);
        if (!AIShare.InMainBase(at.x, at.z) || !AIShare.MainRoledRows(server, out _, out var rows, out var roles)) return null;
        bool full = AIDeepGear.ChestsShort(rows, roles, j, out int slots, out int free);
        if (!full && j.StockDone || !UnusedAsker(true, true)) return null;
        var f = AIUnusedGearFacts.Read(server, player, true, out var unusedChests);
        UnusedLook(j, f, unusedChests, unix);
        if (j.StockBy != "" && f.ChestsRead.Count > 0 && !AIDeepGear.StockLeft(j, f)) j.SetStockDone();
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
        if (!full && j.StockDone) return null;
        return AIDeepGear.Stock(j, f, slots, free);
    }
    // ---- … and of a reply, before its answer is looked at (an error beside it too): the list the deep thought saw, then its batches newer than the last
    // one taken, one after the other, a batch's gear sets with it (AIGearSets.Apply). My bag not read, or no chest of the base for a batch that judges them → that batch and the ones after it wait for the next reply
    internal static void DeepGearApply(World server, Entity player, DeepReply deep)
    {
        S.DeepOn = deep?.On ?? false;
        if (deep == null || !AITestSwitches.ChestSortActive || server == null) return;
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            string me = AIAgent.Cur.Name ?? "";
            if (deep.SeenAt > 0) j.SetSeen(me, deep.SeenAt, deep.SeenNext);
            var batches = new List<DeepBatch>(deep.Gear); batches.Sort((a, b) => a.At.CompareTo(b.At));
            foreach (var b in batches)
            {
                if (b.At <= (j.DeepOf(me)?.At ?? 0)) continue;
                bool chests = b.Stock.Count > 0;
                var f = AIUnusedGearFacts.Read(server, player, true, out var unusedChests);   // every bag and chest: the kinds' best values go with a judgment
                if (f.Unread.Contains(f.Me) || chests && f.ChestsRead.Count == 0) break;
                long unix = UnusedUnix;
                UnusedLook(j, f, unusedChests, unix);
                var taken = AIDeepGear.Apply(j, f, b, unix, out int passed);
                var stock = chests ? AIDeepGear.ApplyStock(j, f, b, unix) : null;
                var why = new List<string>(); bool setsTaken = b.Sets != null && AIGearSets.Apply(server, player, b.Sets, why);
                j.SetApplied(me, b.At);
                _unusedWorld.Dirty = true; UnusedSave();
                AIPlayerSpikeMod.Log($"UNUSED {me}: deep gear at={b.At} — {taken.Count} taken, {passed} passed over{(!chests ? "" : stock == null ? "; the base's chests: another member judged them since" : $"; the base's chests: {stock.Count} of {b.Stock.Count} items taken")}{(b.Sets == null ? "" : setsTaken ? "; gear sets taken" : "; gear sets refused: " + string.Join(" / ", why))}");
                if (taken.Count > 0) AddEventRecord(EventRecord.StorageDeepGearDecided(taken), force: true);
                if (stock != null && stock.Count > 0) AddEventRecord(EventRecord.StorageDeepStockDecided(stock), force: true);
            }
            if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the deep thought's gear judgments failed", e); }
    }
    // a set answer's first `taken` steps salvage or drop gear the member's deep thought keeps: the words asking for it once (null: nothing to ask, or the deep
    // thought is off). The slots as they are now; a drop that names no slot: the pieces it would put down (AIInventory.GiveSlots). More than the bag holds is
    // taken out of a chest first — by a take before it, or for such a drop by the plan's fill —: the ones kept in the base's chests are asked about too
    private static string DeepKeepConfirm(World server, Entity player, List<PlanStep> steps, int taken)
    {
        if (!S.DeepOn || !AITestSwitches.ChestSortActive || server == null) return null;
        try
        {
            var j = UnusedJudged(); if (j == null) return null;
            UnusedMatch(server, player);
            string me = AIAgent.Cur.Name ?? ""; var keys = new List<string>(); var slots = new HashSet<int>(); var fetched = new HashSet<string>(StringComparer.Ordinal);
            var rest = new Dictionary<int, int>();   // slot → what the drop steps so far leave of its stack
            bool Add(int slot, ObjectID item)   // item None: whatever is there. false: it is not there
            {
                if (!AIInventory.Read(server, player, slot, out var x) || x.objectID == ObjectID.None || item != ObjectID.None && item != x.objectID) return false;
                slots.Add(slot); keys.Add(GearJudged.BagKey(me, slot, x.objectID.ToString(), x.variation)); return true;
            }
            int Left(int slot) => rest.TryGetValue(slot, out int n) ? n : !slots.Contains(slot) && AIInventory.Read(server, player, slot, out var x) ? AIInventory.Quantity(x) : 0;
            for (int i = 0; i < steps.Count && i < taken; i++)
            {
                var st = steps[i]; bool drop = st.Do == "drop";
                if (!drop && (st.Do != "maintain" || st.Mode != "salvage" || st.From != null)) continue;
                if (!drop && st.Slots != null && st.Slots.Length > 0) { foreach (int slot in AISlotPins.SlotsNow(st)) Add(slot, ObjectID.None); continue; }
                if (!AIBrain.TryItemPublic(st.Item ?? "", out ObjectID id, out _) || id == ObjectID.None) continue;
                if (AISlotPins.Of(st, st.Slot)?.Out == true) continue;   // gone from the bag: the step does not take another piece
                int at = st.Slot >= 0 ? AISlotPins.SlotNow(st) : -1;
                if (drop)
                {
                    int left = Math.Max(1, st.Count), others = 0;   // others: in the slots a drop that names one leaves alone (the plan's fill counts them as had)
                    foreach (int slot in AIInventory.GiveSlots(server, player, id, drop: true))
                    {
                        int has = Left(slot);
                        if (at >= 0 && slot != at) { others += has; continue; }
                        if (left <= 0) break;
                        if (at < 0 && !slots.Contains(slot)) Add(slot, id);
                        int down = Math.Min(left, has); left -= down; rest[slot] = has - down;
                    }
                    if (left > others) fetched.Add(id.ToString());
                }
                if (at >= 0 && !Add(at, id) && steps.FindIndex(0, i, s => s.Do == "take" && AIBrain.TryItemPublic(s.Item ?? "", out ObjectID t, out _) && t == id) >= 0) fetched.Add(id.ToString());
            }
            if (fetched.Count > 0 && AIDeepGear.KeptInChests(j, fetched, null).Count > 0) keys.AddRange(AIDeepGear.KeptInChests(j, fetched, UnusedMatch(server, player, chests: true)?.ChestsRead));
            return AIDeepGear.KeepAsk(keys, j, S.DeepAsked);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: whether the plan takes kept gear could not be looked at (not asked)", e); return null; }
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
            GearFacts f = null; List<string> unusedChests = null;
            if (mine && AIGoalCountSources.Current(out var server, out var player)) f = AIUnusedGearFacts.Read(server, player, true, out unusedChests);
            if (mine && f == null) { UnusedAskLog(report, asked.Shown.Count, "dropped"); asked.Dropped(); return; }   // not readable now: put back
            var j = UnusedJudged(); long unix = UnusedUnix;
            if (j != null && f != null) UnusedLook(j, f, unusedChests, unix);
            var located = AIUnusedAsk.Locate(asked.Shown.Values, f?.Pieces.FindAll(f.Judgeable), j, unix, asked.Short);
            GearPiece Now(AskedPiece ap) => located.TryGetValue(ap, out var p) ? p : null;
            Func<GearPiece, JudgedEntry> judged = null;
            if (S.DeepOn) judged = p => j?.Get(p.Key);   // the deep thought judged it meanwhile (off: its judgments are asked about again, so answered too)
            var r = AIUnusedAsk.Take(asked, report, gear, bad, Now, judged);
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
