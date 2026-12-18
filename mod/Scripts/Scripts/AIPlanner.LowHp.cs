// AIPlanner — the low_hp report (the rule is Core/AILowHpTell.cs) and the waiting report's replace / drop lines.
// low_hp: health at or below 35 % with no healing food the step rules eat (a potion or a drink that fills no hunger does not
// count) calls the upper LLM once, out of a fight (a fight's end is fight_end's), armed again over 50 %. What to do next (go
// home, take food from a chest, cook, drink a potion, go on) is the upper LLM's; the report's hp_note says the health does not
// fill by itself and what is in the bag.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // per character, with the world it belongs to (another world starts a new one)
    sealed class LowHpRun { public string World; public readonly AILowHpTell Tell = new AILowHpTell(); public float BagAt = -99f; public int Foods, Potions; }
    static readonly Dictionary<string, LowHpRun> _lowHp = new Dictionary<string, LowHpRun>(StringComparer.Ordinal);
    static LowHpRun LowHpCur
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            string world = AIPlayerSpikeMod.WorldId ?? "";
            if (!_lowHp.TryGetValue(id, out var r) || r.World != world) _lowHp[id] = r = new LowHpRun { World = world };
            return r;
        }
    }
    static AILowHpTell LowHp => LowHpCur.Tell;

    // the healing foods R3 eats (not a medicine) and the medicines in the bag, read at most once a second
    static void LowHpBag(World server, Entity player, int maxHp, float now, out int foods, out int potions)
    {
        var r = LowHpCur;
        if (now - r.BagAt < 1f) { foods = r.Foods; potions = r.Potions; return; }
        foods = 0; potions = 0;
        try { foods = LowHpFoods.Count(AICombatArms.Foods(server, player, maxHp, AICombatArms.HealEffectiveness(server, player)), out potions); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: low_hp bag read failed (counted as food: no low_hp)", e); foods = 1; }
        r.BagAt = now; r.Foods = foods; r.Potions = potions;
    }

    static bool LowHpNow(World server, Entity player, float now, out int hp, out int max, out int foods, out int potions)
    {
        hp = 0; max = 0; foods = 0; potions = 0;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<HealthCD>(player)) return false;
        var hc = em.GetComponentData<HealthCD>(player);
        hp = hc.health; max = AIExperience.MaxHp(em, player, hc);
        var t = LowHp;
        if (max <= 0 || (float)hp / max > t.HpLine) return false;
        LowHpBag(server, player, max, now, out foods, out potions);
        return foods == 0;
    }

    // every tick (after the other tells)
    static void TickLowHp(World server, Entity player, float now)
    {
        try
        {
            LowHpNow(server, player, now, out int hp, out int max, out int foods, out int potions);
            if (max <= 0) return;
            var t = LowHp;
            var step = t.Step(now, hp, max, (float)hp / max > t.HpLine ? 1 : foods, AIBrain.CombatModeOn, hp <= 0, Watching);
            if (t.ReArmed) AIPlayerSpikeMod.Log($"PLANNER: low_hp re-armed (health {hp}/{max} >{t.ReArmLine * 100f:F0}%)");
            if (t.LeftToFight) AIPlayerSpikeMod.Log($"PLANNER: low_hp left to fight_end (fight open; health {hp}/{max})");
            if (step != LowHpStep.Tell) return;
            AIPlayerSpikeMod.Log($"PLANNER: low_hp trigger (health {hp}/{max} ≤{t.HpLine * 100f:F0}%, no healing food in the bag{(potions > 0 ? $", potions {potions}" : "")}){(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
            Report(server, player, "low_hp");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: low_hp tick failed", e); }
    }

    // OnFightEnded: whether fight_end goes for this fight (then it did low_hp's part)
    static void LowHpFightEnded(World server, Entity player, bool reported)
    {
        try { LowHp.FightEnded(reported, LowHpNow(server, player, UnityEngine.Time.realtimeSinceStartup, out _, out _, out _, out _)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: low_hp fight end failed", e); }
    }

    // per character and world state for low_hunger
    sealed class LowHungerRun { public string World; public readonly AILowHungerTell Tell = new AILowHungerTell(); public float BagAt = -99f; public int Foods; }
    static readonly Dictionary<string, LowHungerRun> _lowHunger = new Dictionary<string, LowHungerRun>(StringComparer.Ordinal);
    static LowHungerRun LowHungerCur
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            string world = AIPlayerSpikeMod.WorldId ?? "";
            if (!_lowHunger.TryGetValue(id, out var r) || r.World != world) _lowHunger[id] = r = new LowHungerRun { World = world };
            return r;
        }
    }
    static AILowHungerTell LowHunger => LowHungerCur.Tell;

    // Counts edible hunger foods in the bag (HungerAdd > 0 and not health-reducing), cached for 1 second.
    static void LowHungerBag(World server, Entity player, float now, out int foods)
    {
        var r = LowHungerCur;
        if (now - r.BagAt < 1f) { foods = r.Foods; return; }
        foods = 0;
        try
        {
            foreach (var f in AIFood.InBag(server, player))
            {
                if (f.count <= 0) continue;
                var conds = AICombatArms.GameConds(server, player, f.id, f.variation, out _);
                StepFeedRule.Effects(conds, out _, out _, out _, out bool hurts);
                if (!hurts) foods++;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: low_hunger bag read failed (counted as food: no low_hunger)", e); foods = 1; }
        r.BagAt = now; r.Foods = foods;
    }

    // Returns true while the current goal is already returning home, cooking, or taking/gathering food.
    static bool IsFoodSeekingGoal(World server)
    {
        var g = AIBrain.Goal;
        if (g == null || !g.IsReal) return false;
        if (g.kind == GoalKind.Home || g.kind == GoalKind.Cook) return true;
        if ((g.kind == GoalKind.Take || g.kind == GoalKind.Gather) && g.item != ObjectID.None && server != null)
        {
            try { return AIFood.HungerAdd(server, g.item, 0) > 0 || AICook.IsCookedFood(server, g.item, 0); }
            catch { return false; }
        }
        return false;
    }

    static bool LowHungerNow(World server, Entity player, float now, out int hunger, out int foods, out bool down)
    {
        hunger = -1; foods = 0; down = false;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<HungerCD>(player)) return false;
        if (em.HasComponent<HealthCD>(player)) down = em.GetComponentData<HealthCD>(player).health <= 0;
        hunger = em.GetComponentData<HungerCD>(player).hunger;
        var t = LowHunger;
        if (down || hunger < 0 || hunger > t.HungerLine) { foods = 1; return false; }
        LowHungerBag(server, player, now, out foods);
        return foods == 0;
    }

    // Runs each tick after TickLowHp; disarms when low_hp is already in flight or pending.
    static void TickLowHunger(World server, Entity player, float now)
    {
        try
        {
            LowHungerNow(server, player, now, out int hunger, out int foods, out bool down);
            if (hunger < 0) return;
            var t = LowHunger;
            bool lowHpActive = (HasWaitingRequest && S.Delivery.Trigger == "low_hp") || _pendingTrigger == "low_hp";
            if (lowHpActive && !down && hunger <= t.HungerLine && foods == 0 && t.Armed)
            {
                t.CoverByOther(true);
                AIPlayerSpikeMod.Log($"PLANNER: low_hunger covered by low_hp (hunger {hunger} ≤{t.HungerLine}, no edible food in the bag)");
            }
            var step = t.Step(now, hunger, hunger > t.HungerLine ? 1 : foods, AIBrain.CombatModeOn, down, Watching, IsFoodSeekingGoal(server));
            if (t.ReArmed) AIPlayerSpikeMod.Log($"PLANNER: low_hunger re-armed (hunger {hunger} >{t.ReArmLine})");
            if (t.LeftToFight) AIPlayerSpikeMod.Log($"PLANNER: low_hunger left to fight_end (fight open; hunger {hunger})");
            if (step != LowHpStep.Tell) return;
            AIPlayerSpikeMod.Log($"PLANNER: low_hunger trigger (hunger {hunger} ≤{t.HungerLine}, no edible food in the bag){(_req != null ? $" (report #{_reqReport} on the way; this one waits)" : "")}");
            Report(server, player, "low_hunger");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: low_hunger tick failed", e); }
    }

    static void LowHungerFightEnded(World server, Entity player, bool reported)
    {
        try { LowHunger.FightEnded(reported, LowHungerNow(server, player, UnityEngine.Time.realtimeSinceStartup, out _, out _, out _)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: low_hunger fight end failed", e); }
    }

    // the waiting report: a more or equally urgent one replaces it, a less urgent one is dropped — both said in one line
    static void PendingPut(string kind)
    {
        var ib = S.Inbox;
        string old = ib.HasPending ? ib.Pending.Kind : null;
        ib.Put(new PlanTrigger(kind));
        if (ib.HasPending && ib.Pending.Kind == kind) { S._pendingIsReask = false; S._pendingIsBackoff = false; }
        if (old == null || old == kind) return;
        if (ib.HasPending && ib.Pending.Kind == kind) AIPlayerSpikeMod.Log($"PLANNER: waiting '{old}' replaced by '{kind}'");
        else AIPlayerSpikeMod.Log($"PLANNER: '{kind}' dropped, '{old}' waits (more urgent)");
    }
}
