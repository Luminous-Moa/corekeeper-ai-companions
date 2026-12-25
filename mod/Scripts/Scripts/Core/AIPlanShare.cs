// AIPlanShare — the plan queue's side of 공용생활 (shared base life): the kinds of the steps code puts in, the soft failure of
// a deposit / tidy step, where the deposit and tidy steps go in, the running step's remainder for the share walk, the idle
// work's words for the team board (실행층 정비 share-design-craft-review R1 · R3 · G1 · G2 · G5, 공용생활 design.md 5-2 · 5-3
// · 10절 · 11절; session 코어키퍼-AI-캐릭터). Unity-free (core-tests SPQ · SPI). AIPlanner carries these out; the claims, the
// owed ledger and the step lists themselves are the 공용 side's (AIShare, Core/AIShareClaims · AIShareRules).
//
// - A step code puts in has a kind: prep (P2 · C5, as before), deposit (the owed ledger to a chest), tidy (surplus to a chest).
// - deposit / tidy fail softly (R1): one event line, that step only is passed over, never C5; a tidy
//   that was the plan's last step ends the plan as done (plan_done). Whatever the switches (G8: the queue's own rule).
// - The deposit steps go right after a step that ended well (G1, OnGoalEnded before 'done && HasNext'), at the front of a
//   new plan, when leaving a base and in idle work. Only an explicit store generates tidy rows.
using System;
using System.Collections.Generic;
using System.Globalization;

public static class AIPlanShare
{
    public const string Prep = AIPlanCode.Prep, Deposit = AIPlanCode.Deposit, Tidy = AIPlanCode.Tidy, Pickup = AIPlanCode.Pickup;

    // deposit / tidy: a failure passes over that step only (R1)
    public static bool Soft(string kind) => AIPlanCode.Soft(kind);
    public static string Label(string kind) => AIPlanCode.Label(kind);
    // the report's plan.now / next / stopped.left: the upper LLM sees which steps it did not write (G2 · N6); prep as before
    public static string ReportMark(string kind) => AIPlanCode.ReportMark(kind);

    // what a soft failure does next: the next step, or (the last step) the plan ends as done
    public enum SoftNext { NextStep, PlanDone }
    public static SoftNext AfterSoft(bool hasNext) => hasNext ? SoftNext.NextStep : SoftNext.PlanDone;

    // G1: the deposit steps after a step that ended well — not after a deposit / tidy step itself (a deposit that could not
    // put everything in would be put in again and again; the ledger keeps the rest for the next place)
    public static bool DepositAfter(bool done, string kind) => done && !Soft(kind);
    // Gear review at the end of the plan.
    public static bool T1(bool done, bool hasNext, bool atBase, string lastKind) => done && !hasNext && atBase;
    // T2 · R3 2a (5-2, G5): before the step that starts now — not before a code deposit / tidy, a follow, nor in a plan that
    // answers the host's own words (the host waits for it); once per step object (seen)
    public static bool BeforeStep(PlanStep next, string nextKind, bool hostTrigger, ISet<PlanStep> seen)
        => next != null && !Soft(nextKind) && next.Do != "follow" && !hostTrigger && (seen == null || seen.Add(next));
    // once per step object: a K1 step done first is looked at once as such (seenFirst) and once more in its own later turn if it
    // is put back (seen).
    public static ISet<PlanStep> SeenFor(bool doneFirst, ISet<PlanStep> seen, ISet<PlanStep> seenFirst) => doneFirst ? seenFirst : seen;

    // T2: a step that takes the character out of the shared base — explore; a gather (its ore is not in the base) unless its
    // where names a tile inside; a goto / recover_grave whose where names a tile outside (recover_grave with none: the grave
    // is out there). r: AIShareRules.TidyRadius around the shared base (bx, by).
    public static bool LeavesBase(PlanStep s, float bx, float by, float r)
    {
        if (s == null) return false;
        bool known = TileOf(s.Where, out int x, out int y);
        bool outside = known && !AIShareBases.InBaseAt(bx, by, x, y, r);   // 기지범위 C8: the base's range when it has one
        switch (s.Do)
        {
            case "explore": return true;
            case "gather": return !known || outside;
            case "goto": return outside;
            case "recover_grave": return !known || outside;
            default: return false;
        }
    }
    // "station:Furnace@2,1" / "chest:-2,1" / "tile:3,4" / "3,4": the tile it names (AIPlanCode)
    public static bool TileOf(string where, out int x, out int y) => AIPlanCode.TileOf(where, out x, out y);

    // R8 (§11 N-1): the running step as the share walk counts it — what is left of it. done: what the step has done (a take /
    // put / give / drop / store / chest take: its moved or received count; a more gather / craft: what it acquired). A total
    // gather / craft is counted by the bag already (NeedToAdd); a step with no count (take all) stays. null: nothing left.
    public static PlanStep Remaining(PlanStep st, long done, bool total)
    {
        if (st == null || done <= 0 || st.Count <= 0) return st;
        if ((st.Do == "gather" || st.Do == "craft") && total) return st;
        long left = st.Count - done;
        if (left <= 0) return null;
        return Copy(st, (int)left);
    }
    // R5: an empty take's result, walked from the step after it — no later step uses it (the take was the point: blocked as it
    // is), the later steps have enough without it (bag, the chests beside their station, the budget), or they are short of it
    public enum EmptyNext { NoUse, Enough, Short }
    public static EmptyNext EmptyTake(string output, PlanWalkResult after)
    {
        if (after == null || string.IsNullOrEmpty(output)) return EmptyNext.NoUse;
        bool shortOf = after.Direct.Exists(d => d.Item == output) || after.Chained.Exists(c => c.Item == output);
        if (shortOf) return EmptyNext.Short;
        bool used = after.ShareWalk.LaterBagUse.ContainsKey(output) || after.ShareWalk.Draws.Exists(d => d.Item == output);
        return used ? EmptyNext.Enough : EmptyNext.NoUse;
    }
    // K1: the first later step short of the empty take's result (walked from the step after the take; rows count in steps' own order)
    public static PlanStep FirstShortStep(string output, PlanWalkResult after, IList<PlanStep> steps)
    {
        if (after == null || steps == null) return null;
        int best = int.MaxValue;
        foreach (var d in after.Direct) if (d.Item == output && d.Step < best) best = d.Step;
        foreach (var c in after.Chained) if (c.Item == output && c.Step < best) best = c.Step;
        return best >= 0 && best < steps.Count ? steps[best] : null;
    }
    // R5 ②: P2 put steps in and the later steps are no longer short of the result (else ③: blocked → P3)
    public static bool EmptyFilled(string output, PlanFillResult f)
        => f != null && f.Inserted && f.After != null && !f.After.Direct.Exists(d => d.Item == output) && !f.After.Chained.Exists(c => c.Item == output);

    // B② (G7): another AI member is in the share registry — only then does the team's station ranking change a pick (alone:
    // the nearest known station, as before)
    public static bool TeamOn(ShareRegistry reg, string me)
    {
        if (reg == null) return false;
        foreach (var m in reg.Members) if (m.Member != me) return true;
        return false;
    }
    // B② (G7): of the stations RankForSmelt put in order (best first), the first I know (my memory: the executor can go there);
    // null when the nearest known one (nearestKey, the old pick) comes first or none of the better ones is known
    // impl-5-share-review R-a (impl-6): the ranking (only shared base stations) applies when the nearest known station is in the
    // shared base; one outside it (working out there: a furnace at the outpost) is kept as it is — no round trip from there to a
    // base furnace. A key that names no tile: as before (the ranking may apply).
    public static bool RankFromNearest(string nearestKey, Func<int, int, bool> inBase)
        => inBase == null || !TileOf(nearestKey, out int x, out int y) || inBase(x, y);
    public static string PickSmeltStation(IList<string> ranked, string nearestKey, Func<string, bool> known)
    {
        if (ranked == null) return null;
        foreach (var k in ranked)
        {
            if (k == nearestKey) return null;
            if (known != null && known(k)) return k;
        }
        return null;
    }
    // C4: a team station of the kind to place that I do not know (another member saw it), inside the shared base — the craft
    // walks there to see it instead of placing one more (합의 4 '알고 놓기'); the nearest such, or null
    public static BoardStation TeamStationToSee(IList<BoardStation> ofKind, ICollection<string> mine, float bx, float by, float radius, float x, float y)
    {
        BoardStation best = null; float bd = 0f;
        if (ofKind == null) return null;
        foreach (var s in ofKind)
        {
            if (s == null || mine != null && mine.Contains(s.Key) || !AIShareBases.InBaseAt(bx, by, s.X, s.Y, radius)) continue;   // 기지범위 C8
            float d = (s.X - x) * (s.X - x) + (s.Y - y) * (s.Y - y);
            if (best == null || d < bd) { best = s; bd = d; }
        }
        return best;
    }

    // M4 (§11 N-2): one material of a press for AIShare.ChestDrawCheck — the bag less what I owe others
    // S1: nearOutside — the part of the near chests that is no shared place (always usable); 0 = all shared (as before)
    public static DrawNeed Need(string item, int need, long bag, int owed, long nearChests, long nearOutside = 0)
    {
        int near = (int)Math.Max(0L, Math.Min(int.MaxValue, nearChests));
        return new DrawNeed { Item = item ?? "", Need = need, Bag = (int)Math.Max(0L, Math.Min(int.MaxValue, bag - Math.Max(0, owed))), NearChests = near, NearOutside = (int)Math.Max(0L, Math.Min(near, nearOutside)) };
    }

    // 공용 검수 impl-2 B-2 (the craft button, dev-3a's press site): the button draws the bag first, so a press must not reach into
    // another's share I carry. costs: per material of the press of calls calls — need (all calls), the bag before the owed is taken
    // off, and owed (AIShare.OwedCount when AIShare.MustDepositBeforeUse says the press reaches it, else 0). Returns how many calls
    // may be pressed (AIShareRules.ResultsBeforeDeposit, the least over the materials; calls when none reaches a share) and the
    // material that cut it (null: none). 0 with an item: deposit first, no press.
    public static int CraftCallsBeforeDeposit(int calls, IList<(string item, int need, long bag, int owed)> costs, out string item)
    {
        item = null; int m = Math.Max(0, calls);
        if (costs == null || calls <= 0) return m;
        foreach (var c in costs)
        {
            if (c.owed <= 0 || c.need <= 0) continue;
            int bag = (int)Math.Max(0L, Math.Min(int.MaxValue, c.bag));
            if (!AIShareRules.MustDepositBeforeUse(c.need, bag, c.owed)) continue;
            int k = AIShareRules.ResultsBeforeDeposit(calls, Math.Max(1, c.need / calls), bag, c.owed);
            if (item == null || k < m) { m = Math.Min(m, k); item = c.item; }
        }
        return m;
    }
    public static string CraftDepositFirstText(string item, long bag, int owed)
        => $"공용: 가방의 {item} {bag}개 중 {owed}개는 남의 몫(맡길 것) — 제작 버튼이 가방부터 써서 남의 몫을 쓰게 되니 공용 상자에 먼저 맡긴 뒤 만듦";
    public static string CraftDepositFirstShape(string item)
        => $"공용: 가방의 {item} #개 중 #개는 남의 몫(맡길 것) — 제작 버튼이 가방부터 써서 남의 몫을 쓰게 되니 공용 상자에 먼저 맡긴 뒤 만듦";
    // The same for a maintenance request: the facility draws the bag first too.
    public static string MaintainDepositFirstText(string item, long bag, int owed, string mode)
        => $"공용: 가방의 {item} {bag}개 중 {owed}개는 남의 몫(맡길 것) — 시설이 가방부터 써서 남의 몫을 쓰게 되니 공용 상자에 먼저 맡긴 뒤 {AIMaintenanceRules.ModeWord(mode)}함";
    public static string MaintainDepositFirstShape(string item, string mode)
        => $"공용: 가방의 {item} #개 중 #개는 남의 몫(맡길 것) — 시설이 가방부터 써서 남의 몫을 쓰게 되니 공용 상자에 먼저 맡긴 뒤 {AIMaintenanceRules.ModeWord(mode)}함";
    // B-2 queue hook (impl-3 'dev-3a가 할 것' 2): while a press site wants the deposit first (AIShare.DepositFirstWanted, 10 s), the
    // running plan step gets the owed deposit (AIShare.DepositSteps(true), kind deposit) put in front of it — not before a code
    // deposit / tidy itself, not during a pause; once per step object (a deposit that did not help leaves
    // the step to its own block path, no loop)
    public static bool DepositFirstBefore(bool wanted, PlanStep running, string runningKind, bool paused, ICollection<PlanStep> used)
        => wanted && running != null && !Soft(runningKind) && !paused && (used == null || !used.Contains(running));
    // impl-5-share-review 7-5 (impl-6 반영): the planner tick's hook waits while the character fights (it would cut the running goal
    // and stop the body mid-swing) — looked at again on a later tick; the once-per-step and the 2 s look are not used up by it.
    // The ① blocked branch is not deferred (the step is put down there anyway).
    public const string FromTick = "tick", FromBlocked = "blocked";
    public static bool DepositFirstDefer(string from, bool inCombat) => inCombat && from == FromTick;

    // the first of items the words name (the short item of a blocked step, 5-4 repeat words); "" when none
    public static string FirstItem(string text, IList<string> items)
    {
        if (string.IsNullOrEmpty(text) || items == null) return "";
        int best = int.MaxValue; string r = "";
        foreach (var it in items) { if (string.IsNullOrEmpty(it)) continue; int i = text.IndexOf(it + " ", StringComparison.Ordinal); if (i >= 0 && i < best) { best = i; r = it; } }
        return r;
    }

    // R7: another member holds some of item — a claim, a backed share, what was deposited for it, a take on its way. Only such
    // an item is drawn no further than the walk's budget (no other member holding anything: every count as before).
    public static bool HeldByOthers(ShareRegistry reg, string me, string item, long nowMs)
    {
        if (reg == null || string.IsNullOrEmpty(item)) return false;
        foreach (var m in reg.Members)
        {
            if (m.Member == me) continue;
            foreach (var c in m.Claims) if (c.Item == item && c.Count > 0) return true;
            foreach (var b in m.Backed) if (b.Item == item && b.Count > 0) return true;
            foreach (var d in reg.DepositFor(m.Member)) if (d.Item == item && d.Count > 0) return true;
        }
        return reg.InFlightOthers(me, item, nowMs) > 0;
    }

    // A4 · R8: a step whose own progress changes what it draws of shared stock (a smelt put / take, a chest take, a craft) —
    // its progress republishes the share walk; others (a gather: bag up and remainder down by the same) do not
    public static bool DrawsShared(PlanStep st) => st != null && (st.Do == "smelt" || st.Do == "take" || st.Do == "craft");

    public static PlanStep Copy(PlanStep st, int count)
        => new PlanStep(st.Do, st.Item, count, st.Where, st.Keep, st.Slot, st.Mode, st.Second, st.MaxCount, st.MaxOrder) { CountIs = st.CountIs, Covered = st.Covered, WhereByCode = st.WhereByCode, KeepLock = st.KeepLock, Of = st.Origin };
}
