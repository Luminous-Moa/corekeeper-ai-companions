// AIFieldChoices — the field model's choice surface for a goal-driven executor (2026-11-08 user direction: the upper LLM
// sets the main step and secondary goals, the field model reaches them; work note
// work/2026-11/2026-11-08-목표계층-선택지정리/design.md, session 코어키퍼-AI-캐릭터). Unity-free (core-tests FC).
//
// With a goal, a choice stays when it serves the goal, a secondary goal, survival or safety:
//  - gathering (mine, break, root, pickup, gather group, the walk to a remembered ore) stays only when what it gives is
//    the step's item or material (the build's "wanted" list), an unfilled secondary-goal item, or food while the bag has
//    no hunger food and hunger is low (AIFood.NeedsFood).
//  - "wait" goes when other body work is offered, except under a follow goal (standing near the host is following).
// Everything else stays as built: combat, eating, control, continues (no-effect continues are not built), doors and the
// base edge, following, crafting and life work.
using System;
using System.Collections.Generic;

public sealed class FieldChoice
{
    public string kind = "", key = "";
    public List<string> products = new List<string>();   // item ids the choice gives (gathering)
    public bool food;          // one of the products fills hunger
    public bool visible;       // a gathering choice on the screen now (not a remembered place)
    public bool progress;      // review 막음-2: the builder marked it as moving the goal forward (never left out)
    public bool goalTarget;    // review 고칠 것-1: a walk / dig to a goal target on the screen (not a remembered place)
    public bool blocker;       // D16: it mines / breaks a cell that blocks the current goal's way (never left out)
    // 채집결함고침 2 (실기 15 Q2): a standing ore-wall mine outside the goal the gather script's hand rules ask Q2 about — set
    // only by the brain (AIBrain.GatherHandOffMark); never left out as 'unrelated gathering'
    public bool handOffOre;
    public bool removed;
}

public sealed class FieldGoal
{
    public GoalKind kind;
    public string item = "";                                           // the step's item ("" none)
    public HashSet<string> wanted = new HashSet<string>(StringComparer.Ordinal);   // step item + missing materials
    public List<(string item, int have, int count)> extra = new List<(string, int, int)>();   // unfilled secondary goals
    public bool foodNeed;
    // items of visible targets this build observed but offers no direct row for (AIExpedition.HiddenVisibleItems)
    public HashSet<string> hiddenVisible = new HashSet<string>(StringComparer.Ordinal);
}

public static class AIFieldChoices
{
    public static readonly string[] GatherKinds = { "mine", "break", "root", "pickup", "gather_group", "hoe_tile" };
    public const string RememberedOreLabel = "기억한 광석 ";

    // D6 (2026-11-09): steps whose missing items are gathered directly (the nearest goal targets and remembered goal ores are
    // direct choices, the search note is added): gather, craft and a smelt put whose material is short (its wanted list is
    // empty otherwise, so nothing changes for a smelt step with enough material).
    public static bool StepGathers(GoalKind k) => k == GoalKind.Gather || k == GoalKind.Craft || k == GoalKind.Smelt;

    // 반복오류 2026-11-11 (B, 실기 07:19 t1267-1674: under "기지 상자에 WallDirtBlock 보관" every dirt-wall group read
    // "(주요 목표 WallDirtBlock 나옴)" and was mined for 6.8 minutes, bag 41 -> 110+, nothing stored; 사용자 판단: "주요 목표
    // 재료가 맞지만 캐는 게 목표가 아닌데 명백한 오류"): the step's item is something to gather only when having it is what
    // completes the step (gather, craft: GoalCompletion.Inventory). A store / take / drop / give / equip / hold / place /
    // smelt / cook / farm step is completed by what is done with the item, so gathering that gives it is neither kept for
    // it nor tagged "주요 목표". What such a step is really short of stays through the build's wanted list (a smelt put
    // short of ore, a preparation craft's material: "주요 목표 재료" / "준비 재료").
    public static bool GoalItemGathered(GoalKind k) => AIGoalKinds.Of(k)?.Completion == GoalCompletion.Inventory;
    public static string GoalItemFor(GoalKind k, string item) => GoalItemGathered(k) ? item ?? "" : "";
    // Selects the representative item for an unreachable wall tile, preserving the matched main/secondary goal item.
    public static T PickWallTarget<T>(T obj, T ore, bool hasOre, bool objMain, bool oreMain, bool objExtra, bool oreExtra, out bool isOre)
    {
        if (hasOre && oreMain) { isOre = true; return ore; }
        if (objMain) { isOre = false; return obj; }
        if (hasOre && oreExtra) { isOre = true; return ore; }
        if (objExtra) { isOre = false; return obj; }
        isOre = hasOre;
        return hasOre ? ore : obj;
    }

    // B: under a store or inventory goal (store, take, drop, give, equip, unequip, hold) the goal's way — a direct store /
    // take / inventory row — comes before any gathering still offered (a secondary goal's, food). Order only; nothing is
    // removed. Returns how many gathering choices moved.
    public static bool ListGoal(GoalKind k) => k == GoalKind.Store || AIGoalKinds.IsInventory(k);
    public static int WayBeforeGather<T>(List<T> list, Func<T, bool> isWay, Func<T, bool> isGather)
    {
        int lastWay = list.FindLastIndex(c => isWay(c));
        if (lastWay < 0) return 0;
        var early = new List<T>();
        for (int i = 0; i < lastWay; i++) if (isGather(list[i])) early.Add(list[i]);
        if (early.Count == 0) return 0;
        foreach (var c in early) list.Remove(c);
        list.InsertRange(list.FindLastIndex(c => isWay(c)) + 1, early);
        return early.Count;
    }

    // D10 (2026-11-09 live run 1 #198): what a broken object / root "gives" for the goal rule is what it gave in at least
    // LikelyDropPercent of the observed breaks. The root source read "관찰 91번: Wood 88번, CopperOre 1번, GlowingTulipSeed 1번,
    // RootSeed 1번, WallDirtBlock 1번" — the 1-in-91 entries (about 1 %, some of them bag-diff noise) made a root "the main
    // goal CopperOre". At 20 % a source needs about five breaks per item on average: a goal is not served that way, and an
    // item seen once stays a product until about five breaks are observed (few observations keep what was seen). The
    // option text still lists every observed drop with its count.
    public const int LikelyDropPercent = 20;
    public static bool LikelyDrop(int times, int breaks) => times > 0 && (breaks <= 0 || (long)times * 100 >= (long)breaks * LikelyDropPercent);

    public static bool IsGather(FieldChoice c) => Array.IndexOf(GatherKinds, c.kind) >= 0 || c.kind == "dig" && c.products.Count > 0;

    static readonly string[] NotBodyWork = { "wait", "eat", "stop_action", "request_plan", "finish_goal" };
    static bool IsBodyWork(FieldChoice c) => Array.IndexOf(NotBodyWork, c.kind) < 0;

    // review 막음-2 (2026-11-08): one choice as the refinement sees it. A gathering choice is judged by what the builder knows
    // it yields (gives: learned drops, the wood of a woody object or a root, the food of a food source), then by the
    // resources of a group, then by its item / product; never by a broken object's own id when gives is known.
    public static FieldChoice Describe(string kind, string key, bool rememberedOre, bool visibleGoalWalk,
        IList<string> gives, IList<string> resourceItems, string itemOrProduct, bool progress, bool hungerFood, Func<string, bool> isFood)
    {
        var f = new FieldChoice { kind = kind ?? "", key = key ?? "", progress = progress, goalTarget = visibleGoalWalk && progress };
        bool gather = Array.IndexOf(GatherKinds, f.kind) >= 0 || f.kind == "dig" && rememberedOre;
        if (!gather) return f;
        void Add(string p) { if (!string.IsNullOrEmpty(p) && p != "None" && !f.products.Contains(p)) f.products.Add(p); }
        if (gives != null && gives.Count > 0) foreach (var p in gives) Add(p);
        else if (resourceItems != null && resourceItems.Count > 0) foreach (var p in resourceItems) Add(p);
        else Add(itemOrProduct);
        f.food = hungerFood;
        if (!f.food && isFood != null) foreach (var p in f.products) if (isFood(p)) { f.food = true; break; }
        f.visible = f.kind != "dig";
        // a remembered ore walk with an unknown product is not gathering for this rule (kept as built)
        if (f.kind == "dig" && f.products.Count == 0) f.kind = "dig-unknown";
        return f;
    }

    // The combat options' kinds.
    public static readonly string[] CombatKinds = { "attack", "attacknow", "retreat", "away", "step", "hit", "combo", "approach", "hold", "doorclose", "fight", "move", "wield" };   // fight/move/wield: 전투 선택지정비
    public static bool IsCombat(string kind, string key) => Array.IndexOf(CombatKinds, kind) >= 0
        || kind == "continue" && Array.IndexOf(CombatKinds, (key ?? "").Split(':')[0]) >= 0;

    // D15 (2026-11-09 2nd run #139-#212): while the corridor run stands waiting for an exit choice ("새 공간 출구 선택 필요")
    // its exit choices (travel_turn) and the restarts of a stopped run come right after the combat options and "continue"
    // (in #139 they stood behind eating and "stop", and the list's "open" was chosen 37 times instead). Order only.
    public static bool IsExitChoice(string kind, string key) => kind == "travel_turn" || (key ?? "").StartsWith("travel:restart:", StringComparison.Ordinal);
    public static void ExitsFirst<T>(List<T> list, Func<T, bool> isExit, Func<T, bool> staysAhead)
    {
        var exits = list.FindAll(c => isExit(c));
        if (exits.Count == 0) return;
        list.RemoveAll(c => isExit(c));
        int at = 0;
        while (at < list.Count && staysAhead(list[at])) at++;
        list.InsertRange(at, exits);
    }

    // 가방상자 실기5 고칠 것 4 / 검수 B-1: the goal chest's direct errand (a store / take goal naming its chest) leads the
    // choices — after the combat options when there are any (they stay first), before "continue", the waiting corridor
    // run's exits (ExitsFirst counts it among those that stay ahead) and everything else. Put at index 0 it stopped
    // ExitsFirst's walk over the combat options at once, so the exits went before the combat options and "continue".
    public static void LeadAfterCombat<T>(List<T> list, Func<T, bool> isLead, Func<T, bool> isCombat)
    {
        int from = list.FindIndex(c => isLead(c));
        if (from < 0) return;
        var lead = list[from]; list.RemoveAt(from);
        int at = 0;
        while (at < list.Count && isCombat(list[at])) at++;
        list.Insert(at, lead);
    }

    static bool Serves(FieldChoice c, FieldGoal g)
    {
        foreach (var p in c.products)
        {
            if (g.wanted.Contains(p) || p == g.item && g.item != "") return true;
            foreach (var e in g.extra) if (e.item == p) return true;
        }
        return false;
    }

    // D16 (2026-11-09 2nd run #269-#276; HEAD decision: following stays a walk, it is not turned into the tunnel planner):
    // when the current goal's walk failed for want of a way, the cells the dig planner's route to the same target would
    // mine or break (its walls and breaks, in route order) are "the cells blocking the way". A single mine / root / break
    // choice on such a cell is kept by Refine. 검수 작은 것 4 (2026-11-09): a gather group is not — it mines every
    // same-kind cell on screen (the dirt-wall fixation risk), so it follows the usual Refine rule. blockers: the route's
    // blocked cells in order; returns the 1-based position of this choice's tile among them, 0 when none.
    public static bool BlockerKind(string kind) => kind == "mine" || kind == "break" || kind == "root";
    public static int BlockerIndex(IList<(int x, int y)> blockers, int x, int y)
    {
        if (blockers == null) return 0;
        for (int i = 0; i < blockers.Count; i++) if (blockers[i].x == x && blockers[i].y == y) return i + 1;
        return 0;
    }

    // review 고칠 것-1: the items of visible goal targets (the step's item, its missing materials, an unfilled secondary goal)
    // this build observed without a direct row, sorted
    public static List<string> HiddenGoal(FieldGoal g)
    {
        var hiddenGoal = new List<string>();
        foreach (var h in g.hiddenVisible) if (h == g.item && g.item != "" || g.wanted.Contains(h) || g.extra.Exists(e => e.item == h)) hiddenGoal.Add(h);
        hiddenGoal.Sort(StringComparer.Ordinal);
        return hiddenGoal;
    }

    // Marks removed choices. Returns one line per removed kind for the log.
    public static string Refine(List<FieldChoice> list, FieldGoal g)
    {
        if (g.kind == GoalKind.None) return "";
        g.item = GoalItemFor(g.kind, g.item);   // 반복오류 B: a store / place / … step's item is not something to gather
        var removed = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Drop(FieldChoice c, string why) { c.removed = true; removed[why] = removed.TryGetValue(why, out int n) ? n + 1 : 1; }
        foreach (var c in list)
        {
            if (IsGather(c))
            {
                if (Serves(c, g)) continue;
                if (c.progress) continue;   // review 막음-2: the builder said it moves the goal (farm seeds, cook ingredients)
                if (c.blocker && BlockerKind(c.kind)) continue;    // D16: one cell that clears the blocked way of the goal; never a group
                if (g.foodNeed && c.food) continue;
                if (c.handOffOre) continue;   // 채집결함고침 2: Q2's row — before, dropped here so Q2 was never asked
                Drop(c, "목표와 무관한 채집 " + c.kind);
            }
        }
        // "wait" goes only when other body work is offered; follow keeps it, and hunt keeps progress waits (ambush/intercept/engage/check).
        if (g.kind != GoalKind.Follow && list.Exists(c => !c.removed && IsBodyWork(c)))
            foreach (var c in list)
                if (!c.removed && c.kind == "wait" && !(g.kind == GoalKind.Hunt && c.progress))
                    Drop(c, "wait");
        var lines = new List<string>();
        foreach (var kv in removed) lines.Add($"{kv.Key} {kv.Value}");
        return string.Join(", ", lines);
    }
}
