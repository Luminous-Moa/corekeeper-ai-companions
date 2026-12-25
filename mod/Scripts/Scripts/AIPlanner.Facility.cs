// AIPlanner — the base facility ledger's lines (state.world.base_gone; the rules: Core/AIFacilityLedger.cs · AIFacilityLines.cs, the game
// side: AIFacilityBook.cs) as the planner meets them.
//   FacilityClaim    a set answer's plan was taken: the lines its place steps put back are this member's
//   FacilityPlanOf   a member's plan, running or held, with the place steps from the one it is at (the looks let a claim go by it)
//   ApplyGone        the answer's "gone": {"f12": "forget"}
//   FacilityFact     the fact of a gone facility a blocked step needs, said in front of its reason (DecideNow, CheckReason)
//   FacilityGround   what a place step picks up from the ground (the plan's material walk: PlanWorld.Ground)
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    private static string FacilityItem(string item) => AIBrain.TryItemPublic(item ?? "", out ObjectID id, out _) && id != ObjectID.None ? id.ToString() : "";
    // the current member's step as a placing (null: another step); later: the plan was taken before now
    private static FacilityPlace FacilityPlaceOf(PlanStep s, bool later)
    {
        var here = SiHere(); var main = SiMain();
        return AIFacilityLines.PlaceOf(s, FacilityItem, SiBaseAt, main, here, here ?? main, later);
    }
    private static List<FacilityPlace> FacilityPlaces(List<PlanStep> steps, int from, bool later)
    {
        var l = new List<FacilityPlace>();
        for (int i = Math.Max(0, from); i < steps.Count; i++) { var p = FacilityPlaceOf(steps[i], later); if (p != null) l.Add(p); }
        return l;
    }

    /// <summary>g is a step of the running plan, and its next one puts back a facility that is gone.</summary>
    internal static bool NextPutsBack(AIGoal g)
    {
        if (g == null || !S.Plan.Active || !S.Plan.Owns(g.source) || !S.Plan.HasNext) return false;
        var p = FacilityPlaceOf(S.Plan.Steps()[S.Plan.Index + 1], false);
        return p != null && AIFacilityBook.HasLine(p.Item);
    }

    private static void FacilityClaim(string src)
    {
        try { AIFacilityBook.Claim(src, FacilityPlaces(S.Plan.Steps(), S.Plan.Index, false)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: facility claim failed", e); }
    }

    // null: no plan kept, or the member is not in the world
    internal static FacilityPlan FacilityPlanOf(string member)
    {
        var a = AIAgent.Find(member);
        if (a == null || !AIPlayerSpikeMod.IsJoined(a)) return null;
        using (AIAgent.Enter(a))
            return S.Plan.Keeps ? new FacilityPlan { Source = S.Plan.KeepsSource ?? "", Places = FacilityPlaces(S.Plan.KeepsSteps(), S.Plan.KeepsIndex, true) } : null;
    }

    // set: the steps this answer sets (null: the plan kept goes on)
    private static void ApplyGone(PlanAnswer an, List<PlanStep> set)
    {
        if (an?.Gone == null) return;
        try
        {
            foreach (var k in an.GoneBad) NoteRejected($"gone '{k}': 번호는 state.world.base_gone의 f12 꼴, 값은 {AIFacilityLines.Forget}");
            var places = set != null ? FacilityPlaces(set, 0, false) : S.Plan.Keeps ? FacilityPlaces(S.Plan.KeepsSteps(), S.Plan.KeepsIndex, true) : new List<FacilityPlace>();
            foreach (var n in an.Gone)
            {
                string why = AIFacilityBook.Answer(n, places);
                if (why != null) NoteRejected(why);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: the answer's gone failed", e); }
    }

    internal static string FacilityFact(string d, string item, string where, string mode)
    {
        try
        {
            var need = new FacilityNeed();
            if (d == "place")
            {
                var p = FacilityPlaceOf(new PlanStep("place", item, 1, where), false); var w = AIMemory.TryServerWorld();
                if (p == null || p.Item == "" || w == null || AIAgent.Cur == null) return "";
                need.Itself = true; need.Item = p.Item; need.Base = p.Base; need.Makes = name => name == p.Item;
                if (p.Exact) { need.Named = true; need.X = p.X; need.Y = p.Y; }
                AIBody.InventoryCounts(w, AIPlayerSpikeMod.ServerPlayerOf(AIAgent.Cur)).TryGetValue(AIFacilityBook.IdOf(p.Item), out need.Have);
                return AIFacilityBook.Blocked(w, need);
            }
            if (AIPlaces.Parse(where, out var r, out _) && r != null && r.IsObject) { need.Named = true; need.X = r.X; need.Y = r.Y; need.Item = r.Item; }
            else if (AIFacilityAct.TryChestTile(where, out int cx, out int cy)) { need.Named = true; need.X = cx; need.Y = cy; }
            var server = AIMemory.TryServerWorld();
            if (server == null || AIAgent.Cur == null) return "";
            if (!need.Named) need.Makes = FacilityMakes(server, d, item, mode);
            if (!need.Named && need.Makes == null) return "";
            need.Base = (SiHere() ?? SiMain()).Id;
            return AIFacilityBook.Blocked(server, need);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: facility fact failed (none)", e); return ""; }
    }
    // whether a facility does the step's work (null: the step needs no facility, or none can be told)
    private static Func<string, bool> FacilityMakes(World server, string d, string item, string mode)
    {
        bool Is(string name, Func<ObjectID, bool> what) => Enum.TryParse(name, out ObjectID id) && what(id);
        ObjectID made = ObjectID.None;
        if ((d == "craft" || d == "smelt") && (!AIBrain.TryItemPublic(item ?? "", out made, out _) || made == ObjectID.None)) return null;
        switch (d)
        {
            case "craft":
                if (AICraft.HandRecipes(server, AIPlayerSpikeMod.ServerPlayerOf(AIAgent.Cur)).Contains(made)) return null;
                return name => Is(name, id => AICraft.PrefabRecipes(server, id).Contains(made)) || AIFacilityBook.LowerOf(name).Exists(low => Is(low, id => AICraft.PrefabRecipes(server, id).Contains(made)));
            case "smelt": { var kinds = AISmelt.StationKindsFor(server, made); return name => Is(name, kinds.Contains); }
            case "cook": return name => Is(name, id => AICook.IsPotItem(server, id));
            case "maintain": { string station = AIMaintenance.Facility(mode ?? "").ToString(); return name => name == station; }
        }
        return null;
    }

    private static (string place, int count) FacilityGround(string where, string item)
    {
        var p = FacilityPlaceOf(new PlanStep("place", item, 1, where), false);
        if (p == null || p.Item == "" || p.Base == null) return ("", 0);
        int n = 0;
        foreach (var d in AIFacilityBook.DropsFor(AIMemory.TryServerWorld(), (ObjectID)Enum.Parse(typeof(ObjectID), p.Item), p.Base)) n += d.drop.Count;
        return (p.Base, n);
    }
}
