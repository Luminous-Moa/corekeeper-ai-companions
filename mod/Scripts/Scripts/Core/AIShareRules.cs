// AIShareRules — 공용생활(shared base life) rules that are one definition each: the 'surplus' table (단 한 곳), the claim
// scope knob, the constants, the draw check before a recipe button (M4) and the tidy plan
// (2026-11-12 공용생활 설계 design.md 1-3-2 · 1-8 · 5, §11 N-2; session 코어키퍼-AI-캐릭터). Unity-free (core-tests SHARE · DRAW ·
// TIDY); the game reads are in AIShare.cs.
//
// 합의 (사용자 확정 2026-11-12): base chests and stations are shared, the bag and worn gear are personal; what another
// member's running plan needs (item and count) is left for it; surplus goes into a shared chest. This file holds the
// parts that decide a number from numbers; the claim registry is Core/AIShareClaims.cs, the team board Core/AIShareBoard.cs.
using System;
using System.Collections.Generic;
using System.Text;

// 1-3-2 (N2, 사용자 질문): how far ahead an unbacked claim reaches. Backed shares (what I put in, what was deposited for
// me) are kept whatever this is.
public enum ClaimScopeKind { WholePlan, NextSteps, UntilNextUse }

// Where a plan draws from (1-5, N9): Now = a chest / the chests beside a station (what is there now), Station = a smelt
// take (it may wait for what is still coming).
// Now: the chests a walk takes from; Station: a station's output and what is to come; Near: the chests beside a station a recipe button
// draws from without walking (a chest with no way counts)
public enum ShareSource { Now, Station, Near }

// 5-1: what kind of thing a bag item is, for the surplus table (the same split as AIBase.StorableKind).
// 안 쓰는 물건 정리 X1 (design.md 2-1): Special — the grave item, unique crafting parts, key items, pets (while chest sorting is active; off they
// are Other through KeepAlways, as before). At the end, so the other kinds keep their numbers.
public enum ShareKind { Material, Block, Food, Torch, Seed, Healing, Tool, Weapon, Armor, Accessory, Station, Chest, Explosive, Other, Special }

// One item's counts against the shared stock for one member (1-5, 1-7). UsableNow / UsableWithComing are the pool no
// claim or backed share holds (every backed share left out, also mine: mine is MyBacked, added by who uses it — see
// AIShareClaims.Count); what this member may use = Usable + MyBacked.
public struct ShareCount
{
    public int StockNow, Coming, InFlightOthers, OthersBacked, OthersClaim, UsableNow, UsableWithComing, MyBacked, MyBackedNow;
    public int MyBackedChestNow;   // 검수 impl-1 A3: the part of MyBackedNow that lies in a chest (what was deposited for me, chest-keyed backed shares)
    public string Detail;
    public int MineNow => UsableNow + MyBackedNow;          // what I may take from what is there now (station outputs included: a smelt take)
    public int MineChestNow => UsableNow + MyBackedChestNow; // what I may draw from chests / the chests beside a station now (A3: my backed output in a furnace is not in a chest)
    public int MineWithComing => UsableWithComing + MyBacked;
}

// 1-8 (M4): one material of one press, as the caller has it right before the button (its recipe pick, its bag and its
// copy of the chests beside the station). Bag is the bag minus what is owed to others (§11 N-2: the caller passes
// bag − AIShare.OwedCount(item)).
// impl-5-share-review S1 · K7 (커밋 7): NearOutside = the part of NearChests that is not in the shared base's board-known chests (a
// chest outside the base, one nobody opened, the chests beside a station outside the base) — outside the shares, always usable.
// 0 (the old form): every near unit is counted as shared.
public sealed class DrawNeed { public string Item = ""; public int Need, Bag, NearChests, NearOutside; }
public sealed class DrawShort { public string Item = ""; public int Need, Bag, NearChests, UsableNow, OthersHeld, Short; }

// 5-1 · 5-2: one bag item for the tidy plan.
public sealed class TidyItem
{
    public string Item = ""; public ShareKind Kind;
    public int Bag, PlanNeed, Owed;
    public bool NeedUnknown;     // a later step of unknown cost may use it (maintain upgrade, repair of unknown cost, cook): stays in the bag (I5)
    // 안 쓰는 물건 정리 X1 (design.md 2-1 · 2-2 · 2-9; while chest sorting is active — On false: the table of before, nothing below is read).
    // On: the keep comes from AIShareRules.KeepOf (the on table, the LLM's stash, where the tidy runs); Stash: the LLM's keep for this
    // item in this plan (AIBagStash.NoStash: none named, AIBagStash.AllStay: false — none put); Foretold: a deferred default (a torch,
    // a Special item) was shown in a report whose answer was taken (예고)
    public bool On; public int Stash = AIBagStash.NoStash; public bool Foretold;
    // crossfill X6 (2026-11-24 물건너기 설계 4-2 · 12절): the fill blocks' share of the 200 carried (0: none) — a keep the default
    // gives way to: the LLM's stash wins over it (12절 3), the plan's need and the widen keep come on top
    public int FillKeep;
    // Wall blocks reserved for pending dig-fill debt rows.
    public int DebtKeep;
}
// What this plan protects from a tidy. The caller supplies its remaining steps and the
// matching walk, or the names it can protect directly when no walk is available.
public readonly struct TidyBagNeeds
{
    private readonly IList<PlanStep> _rest;
    private readonly ShareWalk _walk;
    private readonly IDictionary<string, int> _taken;
    private readonly ISet<string> _namedWithoutWalk;

    public TidyBagNeeds(IList<PlanStep> rest, ShareWalk walk, IDictionary<string, int> taken, ISet<string> namedWithoutWalk = null)
    {
        _rest = rest; _walk = walk; _taken = taken; _namedWithoutWalk = namedWithoutWalk;
    }

    public static Dictionary<string, int> Taken(AIPlanQueue plan, bool includeCurrent)
    {
        var ended = plan.Done();
        ended.RemoveAll(s => plan.KindOf(s) == AIPlanCode.Refill);   // crossfill 검수: the code's block refill is no take the plan meant (no taken + 200 kept)
        if (includeCurrent && plan.Current != null && plan.KindOf(plan.Current) != AIPlanCode.Refill) ended.Add(plan.Current);
        return AIShareRules.PlanTaken(ended);
    }

    public TidyItem Row(string item, ShareKind kind, int bag, int owed, out int took)
    {
        int later = _walk != null && _walk.LaterBagUse.TryGetValue(item, out int n) ? n : 0;
        took = _taken != null && _taken.TryGetValue(item, out int k) ? k : 0;
        return new TidyItem {
            Item = item, Kind = kind, Bag = bag, Owed = owed,
            PlanNeed = AIShareRules.PlanNeed(item, later, _rest, took),
            NeedUnknown = _walk != null ? _walk.UnknownNeed.Contains(item) : _namedWithoutWalk?.Contains(item) == true
        };
    }
}

public sealed class TidyPut { public string Item = ""; public int Keep, Put; }

// 공용 게시 틈 (2026-11-14, work/2026-11/2026-11-14-공용게시틈; 꺼내기 이른 끝 fix.md '공용 쪽에 넘길 것' 1): when one member publishes
// (AIShare.Tick). Before, only a plan change (source, step, count, goal revision, hold) or RepublishSeconds did — what the member saw of
// a station (the furnace's input and output, its own put / taken record) changed nothing until the 2 s were up, so its backed share
// (Count / Now) and the board's station row stayed the old ones (k1a t=1955.8: the 12th bar out, the board still 'input 1, output 0').
// Now the look is a part of the gate too: a look change publishes at the next tick, no oftener than LookRepublishSeconds; the same plan
// and look are not published again before RepublishSeconds. The look is a number the caller sums from its stations (LookPart, LoadPart:
// order-free, so the dictionary's order changes nothing). The board-side TakeStationState (the progress words) cannot be this: it is
// read from the board, which only a publish changes.
public sealed class SharePublishGate
{
    public string PlanSig; public long LookSig; public bool LookKnown; public float LastAt = -100f;   // PlanSig null: none published yet (or Force)
    public int Published, ByPlan, ByLook, ByPeriod, LookHeld;   // counts (the cost check; /ai share shows them)
    // a publish at the next tick whatever the look (the old 'M.Sig = ""')
    public void Force() => PlanSig = null;
    // "plan" / "look" / "period" when this tick publishes (the gate then holds these as published), else null
    public string Due(string planSig, long lookSig, float now)
    {
        planSig = planSig ?? "";
        bool plan = PlanSig == null || planSig != PlanSig, look = !LookKnown || lookSig != LookSig;
        float since = now - LastAt;
        string why = plan ? "plan" : look ? (since >= AIShareRules.LookRepublishSeconds ? "look" : null) : since >= AIShareRules.RepublishSeconds ? "period" : null;
        if (why == null) { if (look) LookHeld++; return null; }
        PlanSig = planSig; LookSig = lookSig; LookKnown = true; LastAt = now; Published++;
        if (why == "plan") ByPlan++; else if (why == "look") ByLook++; else ByPeriod++;
        return why;
    }
    // one station as seen (its key, the input and the output) / one put record (its key, results put and taken) — summed by the caller
    public static long LookPart(string key, string inItem, int inN, string outItem, int outN)
        => Mix(Mix(Mix(Mix(Mix(Fnv(key), Fnv(inItem)), inN), Fnv(outItem)), outN), 1);
    public static long LoadPart(string key, int expected, int taken) => Mix(Mix(Mix(Fnv(key), expected), taken), 2);
    private static long Mix(long h, long v) { unchecked { h ^= v + (long)0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2); return h * 1099511628211L; } }
    private static long Fnv(string s)
    {
        unchecked { long h = (long)14695981039346656037UL; if (s != null) foreach (char c in s) { h ^= c; h *= 1099511628211L; } return h; }
    }
}

public static class AIShareRules
{
    // ---- the claim scope knob (1-3-2): default UntilNextUse (the observed clashes were all between a take and the craft right after)
    public static ClaimScopeKind Scope = ClaimScopeKind.UntilNextUse;
    public static int ScopeSteps = 3;   // NextSteps' K
    // design.md 2-5 (R9): the switch file of the empty take (AIPlayers/share.empty.on; default off, dev-3a R5 turns it on)
    public const string EmptySwitch = "share.empty.on";

    // ---- constants (추정 values are marked)
    public const float TtlSeconds = 10f;            // 1-4: a member that stops publishing (not held) is dropped after this
    public const float NoProgressSeconds = 600f;    // 9절 #5: unbacked claims are released after 10 minutes without progress
    public const float InFlightSeconds = 10f;       // 2-4: a sent take not yet confirmed counts this long
    public const float ChestTakeSeenSeconds = 30f;  // 실기 1판 D1: a confirmed chest take of mine waits this long at most for the board to show it (추정; the board is uploaded every RepublishSeconds)
    public const float RepublishSeconds = 2f;       // 1-6: recomputed when the plan board changed or this passed
    public const float LookRepublishSeconds = 0.25f; // 공용 게시 틈 (2026-11-14): a change in what this member sees of its stations publishes at the next tick, no oftener than this (추정: a piece is ~7 s; a take moves the output, its confirm moves Taken a few frames later)
    public const float MoveTiles = 3f;              // 1-4 (I6): moving this far is progress
    public const float BaseChestRadius = 20f;       // 2-3 (I11): the shared base's radius for chests and stations (추정)
    // 5-2 (HEAD 결정 2026-11-13, dev-3a 짚음): "at the base" for the deposits (after a step, Set's front, the idle work) and the tidy
    // (T1 · T2) is the one shared base radius — the deposit chests' own (was 12: a member working 12–20 tiles out kept its owed long)
    public const float TidyRadius = BaseChestRadius;

    // ---- 5-1: '남는 자원' — the one definition. Material / Block: none kept beyond the plan; Food 5, Torch 10 kept; -1 = all stay in the bag
    public static readonly Dictionary<ShareKind, int> KeepInBag = new Dictionary<ShareKind, int>
    {
        [ShareKind.Material] = 0, [ShareKind.Block] = 0, [ShareKind.Food] = 5, [ShareKind.Torch] = 10,
        [ShareKind.Seed] = -1, [ShareKind.Healing] = -1, [ShareKind.Tool] = -1, [ShareKind.Weapon] = -1, [ShareKind.Armor] = -1, [ShareKind.Accessory] = -1,
        [ShareKind.Station] = -1, [ShareKind.Chest] = -1, [ShareKind.Explosive] = -1, [ShareKind.Other] = -1,
    };
    public static int Keep(ShareKind k) => KeepInBag.TryGetValue(k, out int v) ? v : -1;
    // 안 쓰는 물건 정리 X1 (design.md 2-1, 결정 N1·음식·횃불·N4·N5): the table while chest sorting is active — the defaults only, for what the LLM
    // did not name: materials and blocks in (as before), torches in (0: "횃불도 들고다니게 하지 마"), the grave item, unique parts, key
    // items and pets in (Special 0: "상자에 정리"), food stays (-1: "코드로 강제하긴 좀 그렇네"). 가방 남김 기본값 (사용자 결정 2026-11-24
    // "씨앗 상자 폭탄 그 밖까지 전부 가방에 남기지 않도록 하자"): seeds, chests, explosives and Other in too (0, were -1). What stays
    // unless the LLM names it: food, healing items and stations (-1); gear by its own answer
    public static readonly Dictionary<ShareKind, int> KeepInBagOn = new Dictionary<ShareKind, int>
    {
        [ShareKind.Material] = 0, [ShareKind.Block] = 0, [ShareKind.Food] = -1, [ShareKind.Torch] = 0, [ShareKind.Special] = 0,
        [ShareKind.Seed] = 0, [ShareKind.Healing] = -1, [ShareKind.Tool] = -1, [ShareKind.Weapon] = -1, [ShareKind.Armor] = -1, [ShareKind.Accessory] = -1,
        [ShareKind.Station] = -1, [ShareKind.Chest] = 0, [ShareKind.Explosive] = 0, [ShareKind.Other] = 0,
    };
    public static int KeepOn(ShareKind k) => KeepInBagOn.TryGetValue(k, out int v) ? v : -1;
    // gear is judged by the gear answer (묶음 ②, N3), never by stash: it stays in the bag here whatever the stash says
    public static bool IsGearKind(ShareKind k) => k == ShareKind.Tool || k == ShareKind.Weapon || k == ShareKind.Armor || k == ShareKind.Accessory;
    // the defaults an LLM plan's T1 does not put but foretells in its plan_done report (2-9, 검수 H1): torches and Special
    public static bool Deferred(ShareKind k) => k == ShareKind.Torch || k == ShareKind.Special;
    // what the bag line of tidy_ask asks about (2-1 '물을 물건'): a kind that stays unless named; gear left out (its own line, 묶음 ②)
    public static bool AskKind(ShareKind k) => KeepOn(k) < 0 && !IsGearKind(k);
    // 가방 남김 실기 D1 (live-result.md): the four kinds the on table now puts by default that stayed before (seeds, chests, bombs, Other) —
    // told in the report (a "put" row) so the LLM can keep them with stash (materials and blocks are not listed: always put, many)
    public static bool PutTellKind(ShareKind k) => k == ShareKind.Seed || k == ShareKind.Chest || k == ShareKind.Explosive || k == ShareKind.Other;
    // N4 · N5: the grave item and unique crafting parts (the old KeepAlways), key items (ObjectType KeyItem) and pets (Pet)
    public static bool IsSpecial(string item, string objectType) => KeepAlways(item, objectType) || objectType == "KeyItem" || objectType == "Pet";

    // 2-3 · 2-9: where a tidy runs (chest sorting active) — which defaults it puts
    //   T1      the plan's end, an LLM plan: every default but the deferred ones (torch, Special: foretold in plan_done instead)
    //   T1Host  the end of a plan the host asked for (R3-1): every default (its end report has no tidy_ask to foretell them in)
    //   T2      before a long leave of the main base: every default, foretold or not
    //   Idle    the idle work's tidy T3 and the 정리 전용 대기 ⑥: every default, the deferred ones only once foretold
    //   Front   ① the new plan's front: the stash and the foretold deferred defaults only (no other default)
    //   StepEnd ② a step's end in the main base with a step after it: the stash only
    public enum TidyAt { T1, T1Host, T2, Idle, Front, StepEnd }
    // what of one item stays in the bag there, before the plan's need and what is owed (-1: all of it). Not On: the old table. The
    // LLM's stash wins over every default (n kept, true = 0, false = all stay) — never over the plan's need, what is owed or what is
    // carried (taken out before: SurplusOf, the bag count)
    public static int KeepOf(TidyItem t, TidyAt at)
    {
        if (t == null) return -1;
        if (!t.On) return WithFill(Keep(t.Kind), t);
        if (IsGearKind(t.Kind)) return -1;
        if (t.Stash != AIBagStash.NoStash) return t.Stash < 0 ? -1 : t.Stash;
        switch (at)
        {
            case TidyAt.StepEnd: return -1;
            case TidyAt.Front: return Deferred(t.Kind) && t.Foretold ? KeepOn(t.Kind) : -1;
            case TidyAt.T1: return Deferred(t.Kind) ? -1 : WithFill(KeepOn(t.Kind), t);
            case TidyAt.Idle: return Deferred(t.Kind) && !t.Foretold ? -1 : WithFill(KeepOn(t.Kind), t);
            default: return WithFill(KeepOn(t.Kind), t);
        }
    }
    // crossfill X6: a kept kind keeps at least the fill blocks' share (none: the keep as before; -1 all stay stays)
    static int WithFill(int keep, TidyItem t) => keep < 0 || t.FillKeep <= 0 ? keep : Math.Max(keep, t.FillKeep);
    public static int SurplusOf(TidyItem t, TidyAt at)
    {
        int keep = KeepOf(t, at);
        return t.NeedUnknown || keep < 0 ? 0 : Math.Max(0, t.Bag - Math.Max(0, t.Owed) - Math.Max(0, t.PlanNeed) - keep - Math.Max(0, t.DebtKeep));
    }
    // 실기 1판 D5 (seg-k-sp-l1-try2 t=1795.7: the T1 tidy put PlayerGrave 1 into the shared chest): what is never surplus whatever
    // its storable kind — the grave item (a player's grave got back as an item; the base's own tidy stores it, AIBase.StorableKind)
    // and the unique crafting pieces (quest / boss parts, ObjectType UniqueCraftingComponent): ShareKind.Other, all stay in the bag
    public static bool KeepAlways(string item, string objectType) => item == AIGraveRules.GraveItem || objectType == "UniqueCraftingComponent";
    // what of one bag item goes into a shared chest: none when a later step may use it at an unknown cost or the kind stays
    // in the bag; else the bag less what is owed (deposited apart), what the plan still needs and what the kind keeps
    public static int Surplus(ShareKind k, int bag, int planNeed, int owed, bool needUnknown)
    {
        int keep = Keep(k);
        return needUnknown || keep < 0 ? 0 : Math.Max(0, bag - Math.Max(0, owed) - Math.Max(0, planNeed) - keep);
    }

    // 5-1 (G3): what the rest of the plan needs of item in the bag — the most of what later steps take from the bag
    // (laterBagUse, from the plan walk) and the count of a later total gather / craft of it. taken (사용자 결정 D-K5b 2026-11-15,
    // live-k5/cause.md 3-4 (나)): what this plan's ended take steps took of it out of chests (PlanTaken; the T1 tidy) — kept on top:
    // a plan whose take is its last step means to have it in the bag, whether the host asked or the member chose it.
    public static int PlanNeed(string item, int laterBagUse, IList<PlanStep> rest, int taken = 0)
    {
        int n = Math.Max(0, laterBagUse);
        if (rest != null)
            foreach (var s in rest)
                if (s != null && s.Item == item && (s.Do == "gather" || s.Do == "craft") && s.Count > 0 && AIGoalCount.Resolve(s.CountIs, false) == AIGoalCount.Total)
                    n = Math.Max(n, s.Count);
        return n + Math.Max(0, taken);
    }
    // 가방 남김 실기 D3 (live-result.md P:1918 → 1928): T3 keeps what the plan's T1 just kept (its takes) too — the larger count per item
    // 재검수 3 사소-1: T1's takes count at the next T3 only when no other plan was set since that T1 (its source is still the last plan's)
    public static bool T1KeptFor(string keptSource, string lastPlanSource) => !string.IsNullOrEmpty(keptSource) && keptSource == lastPlanSource;
    public static Dictionary<string, int> MergeTaken(IDictionary<string, int> a, IDictionary<string, int> b)
    {
        var res = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in new[] { a, b }) if (d != null) foreach (var kv in d) if (kv.Value > 0) res[kv.Key] = Math.Max(res.TryGetValue(kv.Key, out int n) ? n : 0, kv.Value);
        return res;
    }
    // D-K5b: by item, what the ended steps' chest takes (do take) moved into the bag — each its count (a move count left out is 1,
    // brief.md 가방·장비 목표, as P1's want); a smelt / cook take is no chest take
    public static Dictionary<string, int> PlanTaken(IEnumerable<PlanStep> ended)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ended == null) return d;
        foreach (var s in ended)
            if (s != null && s.Do == "take" && !string.IsNullOrEmpty(s.Item)) d[s.Item] = (d.TryGetValue(s.Item, out int n) ? n : 0) + Math.Max(1, s.Count);
        return d;
    }

    // 5-2: the store steps of a tidy, one per item with something over (items whose store failed in this plan left out, M5)
    public static List<TidyPut> TidyPlan(IList<TidyItem> bag, ICollection<string> failed) => TidyPlan(bag, failed, TidyAt.T2);
    // 안 쓰는 물건 정리 X1: at — where the tidy runs (read for an item with On only; an item without it is the old table whatever at is)
    public static List<TidyPut> TidyPlan(IList<TidyItem> bag, ICollection<string> failed, TidyAt at)
    {
        var res = new List<TidyPut>();
        if (bag == null) return res;
        foreach (var t in bag)
        {
            if (t == null || string.IsNullOrEmpty(t.Item) || failed != null && failed.Contains(t.Item)) continue;
            bool useNew = t.On || t.FillKeep > 0 || t.DebtKeep > 0;
            int put = useNew ? SurplusOf(t, at) : Surplus(t.Kind, t.Bag, t.PlanNeed, t.Owed, t.NeedUnknown);
            if (put <= 0) continue;
            // keep = what stays in the bag: the plan's need, the kind's keep, owed, and wall debt keep
            res.Add(new TidyPut { Item = t.Item, Keep = Math.Max(0, t.PlanNeed) + Math.Max(0, useNew ? KeepOf(t, at) : Keep(t.Kind)) + Math.Max(0, t.Owed) + Math.Max(0, t.DebtKeep), Put = put });
        }
        res.Sort((a, b) => string.CompareOrdinal(a.Item, b.Item));
        return res;
    }

    // ---- 1-3-2: the steps a claim reaches
    // a consuming step: craft, smelt put, give, drop, place, maintain, cook
    public static bool IsUseStep(PlanStep s)
    {
        if (s == null) return false;
        switch (s.Do)
        {
            case "craft": case "give": case "drop": case "place": case "maintain": case "cook": return true;
            case "smelt": return s.Mode == "put";
            default: return false;
        }
    }
    // the last step index (inclusive) an unbacked claim from step current reaches; -1 when there is no step
    public static int ScopeEnd(IList<PlanStep> steps, int current, ClaimScopeKind scope, int k)
    {
        if (steps == null || steps.Count == 0 || current < 0 || current >= steps.Count) return -1;
        int last = steps.Count - 1;
        switch (scope)
        {
            case ClaimScopeKind.WholePlan: return last;
            case ClaimScopeKind.NextSteps: return Math.Min(last, current + Math.Max(1, k) - 1);
            default:
                for (int i = current; i <= last; i++) if (IsUseStep(steps[i])) return i;
                return last;
        }
    }

    // ---- 1-4 (I6): progress. The caller's words of what moves a plan on: the step number, its progress, the take
    // station's output / time left, the plan's source (position is compared apart, MoveTiles).
    public static string ProgressSig(string source, int stepIndex, long stepProgress, string smeltState)
        => $"{source ?? ""}|{stepIndex}|{stepProgress}|{smeltState ?? ""}";

    // ---- 1-8 (M4, §11 N-2): what a press may draw from the chests beside the station. Empty = press. draw = Need − Bag
    // (Bag already less what is owed to others); allowed = NearOutside + min(NearChests − NearOutside, what I may use now);
    // Short = draw − allowed; OthersHeld = min(shared near, draw left after the outside part) − its allowed part. usable(item)
    // gives this member's counts (AIShare.Usable). What I may use there now is UsableNow + MyBackedChestNow (검수 impl-1 A3: my
    // backed output in a furnace is not beside the button). impl-5-share-review S1: only the shared base's board-known chests
    // are counted against the shares; the rest (NearOutside) is always usable.
    public static List<DrawShort> ChestDrawCheck(IList<DrawNeed> needs, Func<string, ShareCount> usable)
    {
        var res = new List<DrawShort>();
        if (needs == null) return res;
        foreach (var n in needs)
        {
            if (n == null || string.IsNullOrEmpty(n.Item)) continue;
            int draw = n.Need - Math.Max(0, n.Bag);
            if (draw <= 0) continue;
            var c = usable != null ? usable(n.Item) : default;
            int near = Math.Max(0, n.NearChests), outside = Math.Min(near, Math.Max(0, n.NearOutside)), shared = near - outside;
            int rest = Math.Max(0, draw - outside);
            int allowedShared = Math.Min(shared, Math.Max(0, c.MineChestNow));
            int shortN = Math.Max(0, rest - allowedShared);
            if (shortN <= 0) continue;
            res.Add(new DrawShort { Item = n.Item, Need = n.Need, Bag = n.Bag, NearChests = near, UsableNow = c.MineChestNow, OthersHeld = Math.Max(0, Math.Min(shared, rest) - allowedShared), Short = shortN });
        }
        return res;
    }
    // the units a press may use of one material: the bag (less what is owed to others), the near units outside the shares and
    // what I may use of the shared near units — what ChestDrawCheck lets through
    public static long DrawAvailable(DrawNeed n, ShareCount c)
    {
        if (n == null) return 0;
        int near = Math.Max(0, n.NearChests), outside = Math.Min(near, Math.Max(0, n.NearOutside));
        return (long)Math.Max(0, n.Bag) + outside + Math.Min(near - outside, Math.Max(0, c.MineChestNow));
    }
    // 검수 impl-2 B-3: a take of want out of one board-known base chest holding inChest of item now, the board saying boardN of it
    // there — what the board does not know of (max(0, inChest − boardN), put in since someone looked) is outside the shares and
    // always mine to take; the rest as ChestDrawCheck says. short: the check's row when cut (else null).
    // 실기 1판 D1 (seg-k-sp-l3b 920·932): mineUnseen — what I took out of this chest myself that the board does not show yet
    // (ShareRegistry.UnseenChestTake). The board then still counts it in the stock, so what I may use would count it once more
    // (take 2 of my 2, then 2 more). What the chest lacks against the board (boardN − inChest), as far as my own unseen takes
    // explain it, comes out of the pool I may use; the rest of that gap was taken by others (their claims cover it).
    public static int ChestTakeCap(string item, int want, int inChest, int boardN, ShareCount c, out DrawShort shortRow, int mineUnseen = 0)
    {
        shortRow = null;
        if (want <= 0) return Math.Max(0, want);
        int near = Math.Max(0, inChest);
        int mineGone = MineGone(inChest, boardN, mineUnseen);
        if (mineGone > 0) c.UsableNow = Math.Max(0, c.UsableNow - mineGone);
        var s = ChestDrawCheck(new List<DrawNeed> { new DrawNeed { Item = item, Need = want, Bag = 0, NearChests = near, NearOutside = Math.Max(0, near - Math.Max(0, boardN)) } }, _ => c);
        if (s.Count == 0) return want;
        shortRow = s[0];
        return Math.Max(0, want - s[0].Short);
    }
    // 실기 1판 D2 (review-2 3절 '상자 take를 일부만 줄였을 때 옮긴 수 >0이면 Done(모자람)'; seg-k-sp-l3b t=5007.7–5008.4): a chest
    // take step the ① rules found nothing more to do for ends done-short — not blocked — when it moved something and a share cut
    // of its item was seen in this step (the rest of it is another's plan share). Moved 0 stays blocked (nothing was taken).
    public static bool TakeShortDone(int moved, int count, bool cutInStep) => cutInStep && moved > 0 && (count <= 0 || moved < count);
    // "꺼내기 2/6개 — 4개 모자람: chest:-80,37의 CopperBar 나머지는 남의 계획 몫(그 상자 남의 몫 4)이라 꺼내지 않음"
    public static string TakeShortText(int moved, int count, string item, string where, int othersHeld)
        => $"꺼내기 {moved}{(count > 0 ? "/" + count : "")}개{(count > moved ? $" — {count - moved}개 모자람" : "")}: {where}의 {item} 나머지는 남의 계획 몫{(othersHeld > 0 ? $"(그 상자 남의 몫 {othersHeld})" : "")}이라 꺼내지 않음";
    // 실기 1판 D1: of what the chest lacks against the board's count, the part my own unseen takes explain
    public static int MineGone(int inChest, int boardN, int mineUnseen) => Math.Min(Math.Max(0, Math.Max(0, boardN) - Math.Max(0, inChest)), Math.Max(0, mineUnseen));
    // 검수 impl-2 B-2: a recipe button (craft, smelt put) draws the bag first. With othersOwed of the item in my bag (another's share
    // I carry, AIShare.OwedCount), a use of need past the bag's free part (bag − othersOwed) would use that share (and the ledger
    // would then be cut to the bag with no owner, CapOwed): deposit first instead of pressing.
    public static bool MustDepositBeforeUse(int need, int bag, int othersOwed) => othersOwed > 0 && need > Math.Max(0, bag - othersOwed);
    // how many of n results (per units each) a press may make so that it never reaches into othersOwed: n when that is not
    // needed, else what the bag's free part makes (0: deposit first)
    public static int ResultsBeforeDeposit(int n, int per, int bag, int othersOwed)
    {
        per = Math.Max(1, per);
        if (n <= 0 || !MustDepositBeforeUse(n * per, bag, othersOwed)) return Math.Max(0, n);
        return Math.Min(n, Math.Max(0, bag - othersOwed) / per);
    }
    // "CopperBar 모자람 4(곁 상자 6 중 남의 계획 몫으로 잡힌 수 4)"
    public static string DrawShortText(IList<DrawShort> s)
    {
        if (s == null || s.Count == 0) return "";
        var parts = new List<string>();
        foreach (var x in s)
            parts.Add(x.OthersHeld > 0 ? $"{x.Item} 모자람 {x.Short}(곁 상자 {x.NearChests} 중 남의 계획 몫으로 잡힌 수 {x.OthersHeld})" : $"{x.Item} 모자람 {x.Short}(가방 {x.Bag}·곁 상자 {x.NearChests}, 필요 {x.Need})");
        return string.Join(", ", parts);
    }
    public static string DrawShortShape(IList<DrawShort> s)
    {
        if (s == null || s.Count == 0) return "";
        var parts = new List<string>();
        foreach (var x in s)
            parts.Add(x.OthersHeld > 0 ? $"{x.Item} 모자람 #(곁 상자 # 중 남의 계획 몫으로 잡힌 수 #)" : $"{x.Item} 모자람 #(가방 #·곁 상자 #, 필요 #)");
        return string.Join(", ", parts);
    }

    // ---- 2-3 (I11): the shared bases are the world's bases (§11 여러 기지, 2026-11-13: AIBase.WorldBases — the main base, the
    // host's or the core, and the outposts; AIShareBases). No member's own base record is read any more.
    public static bool InRadius(float x, float y, float cx, float cy, float r) => (x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r;

    // ---- TEST ONLY (/ai <member> share owe …, 2026-11-13; behind testcmds.on like /ai share): a live scene puts a member in the
    // state 'carrying another's share' (deposit before craft). args: the words after "owe" — "<item> <n> <owner>" or "clear".
    // me: the member's name; member: a chat word → a member's name (null: none); item: a word → the item's name (null: none);
    // bag: what the bag holds of an item; owed: what of it the ledger says is owed already (every entry — the ledger is capped
    // to the bag at each tick, so n may be no more than bag − owed). Returns null when fine, else the reply's error words.
    public const string TestOweUsage = "사용법: /ai <멤버> share owe <아이템> <개수> <주인 멤버> · /ai <멤버> share owe clear";
    public static string ParseTestOwe(IList<string> args, string me, Func<string, string> member, Func<string, string> item, Func<string, int> bag, Func<string, int> owed, out ShareTestOwe r)
    {
        r = new ShareTestOwe();
        if (args == null || args.Count == 0) return TestOweUsage;
        if (args.Count == 1 && string.Equals(args[0], "clear", StringComparison.OrdinalIgnoreCase)) { r.Clear = true; return null; }
        if (args.Count != 3) return TestOweUsage;
        string it = item?.Invoke(args[0]);
        if (string.IsNullOrEmpty(it)) return $"'{args[0]}'은(는) 아는 아이템 이름이 아님(ObjectID 이름, 예: CopperBar)";
        if (!int.TryParse(args[1], out int n) || n < 1) return $"개수 '{args[1]}'은(는) 1 이상의 정수여야 함";
        string who = member?.Invoke(args[2]);
        if (string.IsNullOrEmpty(who)) return $"주인 '{args[2]}'은(는) 아는 멤버가 아님";
        if (string.Equals(who, me, StringComparison.OrdinalIgnoreCase)) return $"주인 {who}은(는) {me} 자신 — 다른 멤버여야 함";
        int b = Math.Max(0, bag?.Invoke(it) ?? 0), o = Math.Max(0, owed?.Invoke(it) ?? 0), free = Math.Max(0, b - o);
        if (n > free) return o > 0 ? $"{me} 가방의 {it} {b}개 중 이미 맡길 몫 {o}개를 빼면 {free}개 — {n}개는 표시할 수 없음" : $"{me} 가방에 {it} {b}개뿐 — {n}개는 표시할 수 없음";
        r.Item = it; r.N = n; r.Owner = who; r.Bag = b;
        return null;
    }
}
// TEST ONLY: one parsed /ai <member> share owe (AIShareRules.ParseTestOwe)
public sealed class ShareTestOwe { public bool Clear; public string Item = "", Owner = ""; public int N, Bag; }

// 5-2 (M5): the tidy steps are put in once — T1 never after a tidy step, T2 once per step object — and an item whose
// store failed is left out for the rest of that plan.
public sealed class ShareTidyGate
{
    private readonly HashSet<PlanStep> _t2 = new HashSet<PlanStep>();
    private readonly HashSet<string> _failed = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _walkRetries = new Dictionary<string, int>(StringComparer.Ordinal);
    private string _source;
    public const string TidyKind = "tidy", DepositKind = "deposit";
    public const int MaxWalkRetries = 2;
    // T1: the last step was done, the member is at the shared base and the last step was not itself a tidy
    public bool T1(bool lastDone, bool atBase, string lastKind) => lastDone && atBase && lastKind != TidyKind;
    // T2: before the step that leaves the base, once for that step object
    public bool T2(PlanStep next, bool leaves, bool atBase) => next != null && leaves && atBase && _t2.Add(next);
    public void Failed(string source, string item) => Failed(source, item, ErrandFailKind.Other);
    // WalkBlocked allows up to MaxWalkRetries retries into healthy chests before excluding the item from this plan's tidy.
    public bool Failed(string source, string item, ErrandFailKind errandFail)
    {
        Source(source);
        if (string.IsNullOrEmpty(item)) return false;
        if (errandFail == ErrandFailKind.WalkBlocked)
        {
            int tries = (_walkRetries.TryGetValue(item, out int cur) ? cur : 0) + 1;
            _walkRetries[item] = tries;
            if (tries <= MaxWalkRetries) return false;
        }
        _failed.Add(item);
        return true;
    }
    public int WalkRetriesOf(string source, string item)
    {
        Source(source);
        return !string.IsNullOrEmpty(item) && _walkRetries.TryGetValue(item, out int n) ? n : 0;
    }
    public ICollection<string> FailedFor(string source) { Source(source); return _failed; }
    private void Source(string s) { if (s != _source) { _source = s; _failed.Clear(); _walkRetries.Clear(); _t2.Clear(); } }
}

// §11 여러 기지 (2026-11-13 사용자: "기지는 무조건 공용", "파밍 재료는 본 기지에서"; HEAD: 맡기기는 그 시설이 있는 기지): the world's
// bases as the shared side reads them — AIBase.WorldBases(): the main base first (the host's, else the core), then the
// outposts. Every base is shared: a shared place (shares, usable counts, the board, team.base, the place check) is inside
// the radius of any of them. The tidy (T1 · T2) is the main base's only (its chests too); the deposit of what came out of a
// station goes to a chest of the base that station is in; the owed drained at a plan's front / the idle work: the base the
// member is in, else it waits — 검수 L1: an owed entry whose station's (or chest's) base is known only in that base (DepositsHere).
public struct ShareBase
{
    public string Id; public bool Main; public int X, Y;
    public ShareBase(string id, bool main, int x, int y) { Id = id ?? ""; Main = main; X = x; Y = y; }
    // team.base's line head and the event words: "본 기지" / "전초기지 tile:x,y"
    public string Label => Main ? "본 기지" : "전초기지 " + Id;
}
// A base as an event names it: the base (its id, whether it is the main base, its tile) and whether an outpost was listed at that time
// (only then do the words name 본 기지 / 전초기지; else "기지").
public sealed class ShareBaseWord
{
    public bool Outposts { get; }
    public string Id { get; }
    public bool Main { get; }
    public int X { get; }
    public int Y { get; }

    public ShareBaseWord(bool outposts, ShareBase b)
    {
        Outposts = outposts;
        Id = b.Id ?? "";
        Main = b.Main;
        X = b.X;
        Y = b.Y;
    }

    public string Text => !Outposts ? "기지" : Main ? "본 기지" : "전초기지 " + Id;
}
public static class AIShareBases
{
    public const float R = AIShareRules.BaseChestRadius;
    public static readonly ShareBase Core = new ShareBase("base", true, 0, 0);

    // the main base (the first marked main; none: the core)
    public static ShareBase Main(IList<ShareBase> bases)
    {
        if (bases != null) foreach (var b in bases) if (b.Main) return b;
        return Core;
    }
    // 기지 자원 동기화 K2a (design.md 개정 1 R7 · 4-4, 2026-11-14): '(x, y) is inside base b' — the one judgement every base test
    // calls (IndexAt and so InAny · At · SameBase · Standing · DepositBase · OwedBaseIndex, InMain, the deposit chest's base
    // (AIShare.DepositChestIn), the memory side's AIWorldBaseSet.InAnyBase, the members row's words). Now the radius r round it (the
    // results as before); the base area (기지범위 10-1: its inside zone or edge tiles when the base has an area, else the radius)
    // goes in here.
    // 기지범위 C8 (design-s4.md 12장, 2026-11-16): the base area goes in here. Area (set by the game: AIBaseArea.ShareArea; null in
    // Core and when basearea-share.off is there) answers a base that has a judged range — true inside it, false outside it — and null
    // when the base has none (an outpost, no record, a stale record) — then the radius r as before. With a range r is not used. Called
    // from any thread: Area reads one reference the game frame hands over whole (AIBaseArea.ShareSnap).
    // basearea-share.off (기지범위-판정-통일, HEAD 결정): the shared judgement and the base design's InMain both the radius 20 (an emergency
    // off); the design's slot placing and the widen's Breach keep the range.
    // 기지범위-판정-통일 (2026-11-26, 사용자 결정 "기지설계쪽에서 만든 클로드가 인식하는 기지범위로 봐야 해"): 'inside' is the base design's
    // range (AIBaseArea.Covers, the base area rules' one Covers): inside, edge and moat tiles, and a range with the 넓음 warning too. Every base
    // test goes through here — the base design's InMain (MainAt), the base walls (AIBaseWalls.InAny → InBaseAt), the idle work's inside,
    // the places' '기지 안' words too.
    public static Func<ShareBase, float, float, bool?> Area;
    public static bool InBase(ShareBase b, float x, float y, float r = R) => Area?.Invoke(b, x, y) ?? AIShareRules.InRadius(x, y, b.X, b.Y, r);
    /// <summary>C8: InBase for the callers that hold a base point only (bx, by) — LeavesBase · InBaseStep · TeamStationToSee · the
    /// memory side's StandingBase. A whole-tile point asks Area (it answers by the point: the main base's range); else the radius.</summary>
    public static bool InBaseAt(float bx, float by, float x, float y, float r)
    {
        var a = Area;
        if (a != null && bx == (int)bx && by == (int)by) { var v = a(new ShareBase("", false, (int)bx, (int)by), x, y); if (v.HasValue) return v.Value; }
        return AIShareRules.InRadius(x, y, bx, by, r);
    }
    public static bool InBase(IList<ShareBase> bases, int i, float x, float y, float r = R) => bases != null && i >= 0 && i < bases.Count && InBase(bases[i], x, y, r);
    // the members row's "기지 N칸" (AIShare.MemberRow): N is the distance rounded (Math.Round, to even), and the words said 기지 while
    // N <= BaseChestRadius — i.e. a distance up to R + 0.5 — so the row asks InBase with this radius (the words as before)
    public const float WordsRadius = R + 0.5f;
    /// <summary>C8 검수 L7 (HEAD 결정): (x, y) is in the main base by its shared range (inside, edge, moat) — the range answered yes, not the
    /// radius. Such a tile is the main base's even when an outpost is nearer. False: no hook, no range, or the tile out of it.</summary>
    public static bool InByArea(ShareBase b, float x, float y) => b.Main && Area?.Invoke(b, x, y) == true;
    // the base (x, y) lies in: a tile of the main base's range is the main base (C8 검수 L7); else the nearest one within r (the main
    // base on a tie, then the list order); -1 none
    public static int IndexAt(IList<ShareBase> bases, float x, float y, float r = R) => IndexAt(bases, x, y, r, Area);
    /// <summary>기지범위-판정-통일: IndexAt with the range hook given (null: none, the radius alone) — AIBaseStock.BaseOf's area argument
    /// (the base stock's tests) reads the same rule here instead of a copy of it.</summary>
    public static int IndexAt(IList<ShareBase> bases, float x, float y, float r, Func<ShareBase, float, float, bool?> area)
    {
        int best = -1; float bd = 0f;
        if (bases == null) return -1;
        for (int i = 0; i < bases.Count; i++) if (bases[i].Main && area?.Invoke(bases[i], x, y) == true) return i;
        for (int i = 0; i < bases.Count; i++)
        {
            var b = bases[i];
            if (!(area?.Invoke(b, x, y) ?? AIShareRules.InRadius(x, y, b.X, b.Y, r))) continue;
            float d = (x - b.X) * (x - b.X) + (y - b.Y) * (y - b.Y);
            if (best < 0 || d < bd || d == bd && b.Main && !bases[best].Main) { best = i; bd = d; }
        }
        return best;
    }
    public static bool At(IList<ShareBase> bases, float x, float y, out ShareBase b, float r = R)
    {
        int i = IndexAt(bases, x, y, r);
        b = i >= 0 ? bases[i] : default;
        return i >= 0;
    }
    // 검수 L2: an outpost is listed (only then do the words name 본 기지 / 전초기지; else the words before the outposts, byte for byte)
    public static bool HasOutposts(IList<ShareBase> bases)
    {
        if (bases != null) foreach (var b in bases) if (!b.Main) return true;
        return false;
    }
    // 검수 L2: the words of base b in an event ("… {Word} 상자 없음"): "기지" as before when there is no outpost, else its label
    public static string Word(IList<ShareBase> bases, ShareBase b) => WordOf(bases, b).Text;
    // the same as a value: base b and whether an outpost was listed then
    public static ShareBaseWord WordOf(IList<ShareBase> bases, ShareBase b) => new ShareBaseWord(HasOutposts(bases), b);
    // 검수 L2: /ai share's main base words: "공용 기지" as before when there is no outpost, else "본 기지"
    public static string MainWord(IList<ShareBase> bases) => HasOutposts(bases) ? "본 기지" : "공용 기지";
    // a shared place: inside any base
    public static bool InAny(IList<ShareBase> bases, float x, float y, float r = R) => IndexAt(bases, x, y, r) >= 0;
    // the tidy's place (T1 · T2): inside the main base's radius (an outpost overlapping it does not take it away)
    public static bool InMain(IList<ShareBase> bases, float x, float y, float r = R) => InBase(Main(bases), x, y, r);
    /// <summary>기지범위-판정-통일 (2026-11-26): (x, y) is the main base's — IndexAt names the main base: in its range (inside, edge, moat)
    /// even with an outpost nearer, else within r of it and no outpost nearer. The base design's InMain (AIBasePlanPlace.InMain: before
    /// it, StandingBase.main and AIBasePlan.Covers or 20 tiles, a test of its own).</summary>
    public static bool MainAt(IList<ShareBase> bases, float x, float y, float r = R) { int i = IndexAt(bases, x, y, r); return i >= 0 && bases[i].Main; }
    // (x, y) and (x2, y2) lie in the same base (both inside one, nearest-base rule)
    public static bool SameBase(IList<ShareBase> bases, float x, float y, float x2, float y2, float r = R)
    {
        int i = IndexAt(bases, x, y, r);
        return i >= 0 && i == IndexAt(bases, x2, y2, r);
    }
    // the base a member at (x, y) works in for a place without where / a team station to see: the one it stands in, else the main
    // base (AIWorldBaseSet.StandingBase's rule)
    public static ShareBase Standing(IList<ShareBase> bases, float x, float y, float r = R) => At(bases, x, y, out var b, r) ? b : Main(bases);
    // the base a deposit goes to: the station's base when a station tile is given and lies in a base (what came out of that
    // station), else the base the member is in; false: none (the owed stays in the bag until the member is at a base)
    public static bool DepositBase(IList<ShareBase> bases, bool hasStation, int sx, int sy, float mx, float my, out ShareBase b, float r = R)
    {
        if (hasStation && At(bases, sx, sy, out b, r)) return true;
        return At(bases, mx, my, out b, r);
    }
    // 공용 다기지 검수 L1 (HEAD 결정: 맡기기는 꺼낸 시설의 기지): the base an owed entry goes back to — the base of the station it came out
    // of (From), else of the chest it was meant for (ToChest); -1: none known (a test mark, a station outside every base, a base
    // since removed) — then the base the member stands in, as before
    public static int OwedBaseIndex(IList<ShareBase> bases, ShareOwed o, float r = R)
    {
        if (o == null) return -1;
        if (AIPlanCode.TileOf(o.From, out int x, out int y)) { int i = IndexAt(bases, x, y, r); if (i >= 0) return i; }
        return AIPlanCode.TileOf(o.ToChest, out x, out y) ? IndexAt(bases, x, y, r) : -1;
    }
    // 공용 다기지 검수 L1: the deferred deposit (DepositSteps(true): a plan's front, before leaving, the idle work) of entry o by a member
    // standing in base `here` (IndexAt; -1 none): only into that base, so only an entry of no known base or of this very base; one
    // of another known base waits in the bag until the member is in that base
    public static bool DepositsHere(IList<ShareBase> bases, ShareOwed o, int here, float r = R)
    {
        if (here < 0 || o == null) return false;
        int i = OwedBaseIndex(bases, o, r);
        return i < 0 || i == here;
    }
    // 공용 다기지 검수 L1: StoreConfirmed's rank for a store into a chest of base `chestBase`: its own base's entries 0, no known base 1,
    // another base 2
    public static int StoreRank(IList<ShareBase> bases, ShareOwed o, int chestBase, float r = R)
    {
        int i = OwedBaseIndex(bases, o, r);
        return i < 0 ? 1 : i == chestBase ? 0 : 2;
    }
    // team.base's order: the main base first, then the outposts by distance from (fromX, fromY) (ties: the id)
    public static List<int> ReportOrder(IList<ShareBase> bases, float fromX, float fromY)
    {
        var l = new List<int>();
        if (bases == null) return l;
        for (int i = 0; i < bases.Count; i++) l.Add(i);
        float D(ShareBase b) => (b.X - fromX) * (b.X - fromX) + (b.Y - fromY) * (b.Y - fromY);
        l.Sort((p, q) =>
        {
            var a = bases[p]; var c = bases[q];
            if (a.Main != c.Main) return a.Main ? -1 : 1;
            int k = D(a).CompareTo(D(c)); if (k != 0) return k;
            k = string.CompareOrdinal(a.Id, c.Id); if (k != 0) return k;
            return p.CompareTo(q);
        });
        return l;
    }
}
