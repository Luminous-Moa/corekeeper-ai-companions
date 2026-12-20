// Host stop, stash expiry and gear reporting.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    internal static bool HostHoldOpen => AITestSwitches.ChestSortActive && S.HostHeld || AITestControl.Held;

    // ---- HostHeld (2-9, 개정 3.4: 이대로 구현)
    // released only where a movement really starts: set taken, /ai goal, a real goal (AIGoals.SetGoal), the idle work, /ai stop, a reset
    internal static void HostHeldRelease(string why)
    {
        if (!AITestSwitches.ChestSortActive || !S.HostHeld) return;
        S.HostHeld = false;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the host's stop released ({why})");
    }
    private static void HostHeldSet(string why)
    {
        if (S.HostHeld) return;
        S.HostHeld = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the host's stop set ({why}, report #{_reqReport} {_reqTrigger})");
    }
    private static readonly Dictionary<string, float> _bagLooks = new Dictionary<string, float>(StringComparer.Ordinal);

    private static void BagTidyAfterAnswer(string decision, bool holdStop)
    {
        if (!AITestSwitches.ChestSortActive) return;
        if (AIBagStash.ShouldHold(decision, AIPlanRules.IsHostTrigger(_reqTrigger), holdStop, S.Plan.Active, AIGoals.Goal.IsReal, S.Idle.Active))
            HostHeldSet(decision);
    }
    private static void BagTidyTick(float now)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            string name = AIAgent.Cur.Name ?? "";
            if (_bagLooks.TryGetValue(name, out float last) && now - last < 5f) return;
            _bagLooks[name] = now;
            S.BagStash.Carry(S.Plan.KeepsSource, now);
            S.BagStash.Expire(now);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the bag tidy tick failed", e); }
    }

    // End-of-plan gear question at the main base.
    private static void BagTidyT1Held()
    {
        if (!AITestSwitches.ChestSortActive) return;
        S.BagStash.T1Plan = S.Plan.Source ?? "";
    }
    private static void BagTidyPlanDone(string source)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash;
        led.EndAsk = AIBagStash.ShouldAskGear(led.T1Plan != "" && led.T1Plan == (source ?? ""), AIPlanRules.IsHostTrigger(S.PlanTrigger));
        led.T1Plan = "";
        led.PlanEnded(source, Time.realtimeSinceStartup);   // 가방 남김 D5: carried (unbound, 60 min), not dropped
    }

    // Only gear questions and currently carried stash settings are reportable.
    internal static BagTidyDraft BagTidyGather(World server, Entity player, string trigger, int reportId)
    {
        if (!AITestSwitches.ChestSortActive) return null;
        try
        {
            var led = S.BagStash; float now = Time.realtimeSinceStartup;
            string kind = led.TakeAsk(trigger, S.Idle.Active || S.HeldWatch && !S.Plan.Active && !AIGoals.Goal.IsReal);
            bool retry = kind == "retry";
            float3 p = AIBody.Pos(server, player); bool inMain = AIShare.InMainBase(p.x, p.z);
            bool asker = UnusedAsker(inMain, inMain && !HostHoldOpen && kind != null);
            List<AIBagTidy.KeptRow> keptRows = null;
            string ksig = "";
            if (inMain)
            {
                var have = new HashSet<string>(StringComparer.Ordinal);
                foreach (var kv in AIBody.InventoryCounts(server, player)) if (kv.Value > 0) have.Add(kv.Key.ToString());
                led.Carry(S.Plan.KeepsSource, now);
                keptRows = led.KeptRows(have.Contains, now, out ksig);
                if (keptRows.Count == 0) led.KeptEmpty();
            }
            IReadOnlyList<AIBagTidy.KeptRow> TakeKept()
            {
                if (keptRows == null || keptRows.Count == 0) return BagTidyDraft.CopyKept(null);
                led.KeptTold(reportId, ksig);
                return BagTidyDraft.CopyKept(keptRows);
            }
            if (inMain && !HostHoldOpen && kind != null)
            {
                var gear = UnusedGearGather(server, player, reportId, trigger, retry, asker, now);
                if (gear != null && gear.KindOrder.Count > 0)
                {
                    led.Asked(reportId, trigger);
                    return new BagTidyDraft { UnusedGear = gear, KeptRows = TakeKept() };
                }
            }
            if (keptRows == null || keptRows.Count == 0 || !led.KeptAlone(ksig, trigger == "host_said")) return null;
            AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{reportId} {trigger} carries stash_kept ({ksig})");
            return new BagTidyDraft { KeptRows = TakeKept() };
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: tidy_ask failed (none in this report)", e); return null; }
    }

    // Set binds stash only once the plan is taken. A stale or refused plan cannot change the settings.
    private static void BagTidyStash(World server, Entity player, PlanAnswer an, string decision, bool talkOnly, bool refusedAll)
    {
        if (!AITestSwitches.ChestSortActive) return;
        UnusedGearPending(an, talkOnly);
        try
        {
            var led = S.BagStash; float now = Time.realtimeSinceStartup; bool mine = led.AskReport == _reqReport;
            led.PendingSet = null;
            bool given = an != null && (an.Stash != null && an.Stash.Count > 0 || an.StashBad != null && an.StashBad.Count > 0);
            if (talkOnly)
            {
                if (given) AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{_reqReport} stash dropped (stale twice)");
                if (mine) led.AskDropped();
                if (led.KeptReport == _reqReport) led.KeptDropped();   // 재검수 5: the stash_kept line too
                return;
            }
            if (refusedAll)
            {
                if (given) AddEventRecord(EventRecord.StorageStashPlanRefused(_reqReport), force: true);
                if (mine) led.AskTaken();
                return;
            }
            var taken = new Dictionary<string, int>(StringComparer.Ordinal); var refused = new List<StashRefusal>();
            if (an?.StashBad != null) foreach (var b in an.StashBad) refused.Add(new StashRefusal(b, StashRefuseKind.BadForm));
            if (an?.Stash != null)
            {
                var keys = new List<string>(an.Stash.Keys); keys.Sort(string.CompareOrdinal);
                foreach (var k in keys)
                {
                    if (taken.Count >= AIPlanProtocol.StashMax) { refused.Add(new StashRefusal(k, StashRefuseKind.OverAnswerMax, AIPlanProtocol.StashMax)); continue; }
                    if (Enum.TryParse(k, out ObjectID id) && id != ObjectID.None && AIShare.KindOn(server, id) == ShareKind.Tool) { refused.Add(new StashRefusal(k, StashRefuseKind.Gear)); continue; }
                    taken[k] = an.Stash[k];
                }
            }
            if (decision == "set") led.PendingSet = taken;
            // 재검수 6 사소-B: carry by the plan really running first (a Refuse hold keeps it) — the unbound add itself carries nothing
            else if (taken.Count > 0) { led.Carry(S.Plan.KeepsSource, now); var over = led.Add(decision == "hold" || !S.Plan.Keeps ? "" : S.Plan.KeepsSource ?? "", taken, $"{decision} #{_reqReport}", now); foreach (var o in over) refused.Add(new StashRefusal(o, StashRefuseKind.OverLedgerMax, AIBagStash.MaxItems)); }
            var words = new List<(string item, int keep)>(); foreach (var kv in taken) words.Add((kv.Key, kv.Value));
            string ev = AIBagTidy.StashEvent(words, refused);
            if (ev != null) { AddEventRecord(EventRecord.StorageStashApplied(_reqReport, words, refused), force: true); AIPlayerSpikeMod.Log($"BAGTIDY {AIAgent.Cur.Name}: report #{_reqReport} {decision} {ev}"); }
            if (mine && decision != "set") led.AskTaken();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the answer's stash failed", e); }
    }
    private static void BagTidySetTaken(string src)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash; float now = Time.realtimeSinceStartup;
        var taken = led.PendingSet; led.PendingSet = null;
        led.Set(src, taken, $"set #{_reqReport}", now);
        if (led.AskReport == _reqReport) led.AskTaken();
    }
    // A set overlapping an already completed put is applied as keep.
    private static void BagTidyOverlapKeep()
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash; float now = Time.realtimeSinceStartup;
        var taken = led.PendingSet; led.PendingSet = null;
        if (taken != null && taken.Count > 0) led.Carry(S.Plan.KeepsSource, now);   // 재검수 6 사소-B
        if (taken != null && taken.Count > 0) led.Add(S.Plan.Keeps ? S.Plan.KeepsSource ?? "" : "", taken, $"keep(overlap) #{_reqReport}", now);
        if (led.AskReport == _reqReport) led.AskTaken();
    }
    private static void BagTidyAnswerEnd(int report) => BagTidyAnswerEnd(report, S._ansTaken);
    // 고침 1 (검수 하-1): also where a report on the way is cut (/ai stop, the test hold, /ai upper off): not taken
    private static void BagTidyAnswerEnd(int report, bool taken)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagStash;
        UnusedAnswerEnd(report, taken);
        // 고침 2 (하-6): the same trigger re-sent only when the answer's end queued that very trigger again (409, KeepForRetry, Down — the error
        // paths); a dropped answer queues retry (or nothing): its lines go only with a retry report
        if (led.AskReport == report) led.AskDropped(!taken && _pendingTrigger != null && _pendingTrigger == led.AskTrigger);
        if (led.KeptReport == report) { if (!taken) led.KeptDropped(); else led.KeptReport = -1; }   // 재검수 5: so is the stash_kept line
        led.PendingSet = null;
    }

    // M5 (7-3): a step that cannot start for want of an item the tidy put in within the hour — one line (the 실기 count)
    private static void BagTidyMissing(PlanStep st, string bad)
    {
        if (!AITestSwitches.ChestSortActive || st == null || string.IsNullOrEmpty(st.Item) || bad == null || bad.IndexOf("가방에 없", StringComparison.Ordinal) < 0) return;
        var led = S.BagStash; float now = Time.realtimeSinceStartup;
        if (led.Puts.TryGetValue(st.Item, out float at) && now - at <= AIBagStash.MissingSeconds)
            AIPlayerSpikeMod.Log($"BAGTIDY-MISSING {st.Item} tidy=#{(led.PutNo.TryGetValue(st.Item, out int no) ? no : 0)} ({(int)(now - at)}s ago; step '{st.Text}': {Trim(bad, 80)})");
    }
}
