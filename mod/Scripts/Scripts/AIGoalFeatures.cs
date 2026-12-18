// Feature entry points for a goal. Algorithms and persistent state stay with their owners.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static class AIGoalFeatures
{
    public static void AddCandidates(World server, Entity player, AIObservation o, string curKey, List<AICandidate> dest, Func<int2, bool> canReach)
    {
        // base and chests (생활-기지): go home, store into a base chest, place a chest, take missing materials out
        if (AIGoals.Goal.kind != GoalKind.None && (!AIInventory.OwnsGoal(AIGoals.Goal) || AIGoals.Goal.kind == GoalKind.Store))
        {
            try
            {
                var baseOptions = AIBase.Candidates(server, player, o, curKey);
                if (AIInventory.OwnsGoal(AIGoals.Goal)) baseOptions.RemoveAll(c => c.kind == "store"); // keep chest preparation/home routes; actual moves are exact quantity choices
                dest.AddRange(baseOptions);
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: base candidates failed", e); }
        }
        // Concrete inventory operations are selected through AIInventoryMenu at the public choice surface. Keep base
        // preparation routes here, but do not also publish the old per-item flat inventory list beside that entry.
        // The approved life consumer may execute a fully specified storage request directly. Other per-item
        // inventory operations are offered by the category/item menu, rather than restoring the old flat list.
        var inventoryGoal = AIGoals.Goal;
        if ((inventoryGoal.kind == GoalKind.Store || inventoryGoal.kind == GoalKind.Take) && inventoryGoal.slot >= 0 &&
            !string.IsNullOrEmpty(inventoryGoal.where) && inventoryGoal.where != "base")
        {
            try { dest.AddRange(AIInventory.Candidates(server, player, o, curKey)); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: exact life storage candidates failed", e); }
        }
        // the base's cooking pots (먹거리 자급 3; shared): place one when none is known, put a better pair in, wait, take the dishes out
        if (AIGoals.Goal.kind == GoalKind.Cook) { try { dest.AddRange(AICook.Candidates(server, player, o, curKey)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: cook candidates failed", e); } }
        // 2026-11-08 자동 가공: walk to the station, put the material in, take this character's results out, wait beside it
        if (AIGoals.Goal.kind == GoalKind.Smelt) { try { dest.AddRange(AISmelt.Candidates(server, player, o)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: smelt candidates failed", e); } }
        // goto / place goals (제작대-놓기): walk to the place, the place options there, a rect / line in order
        if (AIGoals.Goal.kind == GoalKind.Goto || AIGoals.Goal.kind == GoalKind.Place) { try { dest.AddRange(AIPlaceGoal.Candidates(server, player, o, curKey)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: place goal candidates failed", e); } }
        // Offers reachable own graves in view (any goal) and walks to an unseen or unreachable recover_grave target.
        try { dest.AddRange(AIGrave.Candidates(server, player, o, curKey, canReach)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: grave candidates failed", e); }
        if (AIGoals.Goal.kind == GoalKind.Hunt) { try { dest.AddRange(AIBossHunt.Candidates(server, player, o, curKey)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: boss hunt candidates failed", e); } }
    }

    // goals.check 대기 5.2 (2026-11-15, K5 t=3097.5: 722.8 ms in goals.check, inside a smelt take's GoalDone, no named part):
    // each goal kind's completion check is its own section "goals.done.<kind>" (measuring only; the check is TryDoneImpl as it was)
    private static readonly Dictionary<GoalKind, string> _doneSection = new Dictionary<GoalKind, string>();
    public static bool TryDone(World server, Entity player, GoalKind kind, out GoalCompletionFact fact, out string pendingNote)
    {
        if (!_doneSection.TryGetValue(kind, out string section)) _doneSection[kind] = section = "goals.done." + kind.ToString().ToLowerInvariant();
        using (AIFrameProf.S(section)) return TryDoneImpl(server, player, kind, out fact, out pendingNote);
    }

    private static bool DoneFromText(bool ok, string note, out GoalCompletionFact fact, out string pendingNote)
    {
        if (ok)
        {
            fact = string.IsNullOrEmpty(note) ? GoalCompletionFact.Empty : GoalCompletionFact.Domain(note);
            pendingNote = "";
            return true;
        }
        fact = GoalCompletionFact.Empty;
        pendingNote = note ?? "";
        return false;
    }

    private static bool TryDoneImpl(World server, Entity player, GoalKind kind, out GoalCompletionFact fact, out string pendingNote)
    {
        fact = GoalCompletionFact.Empty;
        pendingNote = "";
        // a use goal is not done by the bag goal's record (AIInventory.GoalDone)
        if (AIGoals.Goal?.kind == GoalKind.Use) return false;
        if (AIInventory.OwnsGoal(AIGoals.Goal)) return DoneFromText(AIInventory.GoalDone(server, player, out string owned), owned, out fact, out pendingNote);
        switch (AIGoalKinds.Of(kind)?.Feature)
        {
            case GoalFeature.Base: return DoneFromText(AIBase.GoalDone(server, player, out string bn), bn, out fact, out pendingNote);
            case GoalFeature.Farm:
            {
                if (AIFarm.GoalDone(server, player, out var farmDone))
                {
                    fact = GoalCompletionFact.Farm(farmDone);
                    return true;
                }
                return false;
            }
            case GoalFeature.Cook: return DoneFromText(AICook.GoalDone(server, player, out string cn), cn, out fact, out pendingNote);
            case GoalFeature.Place: return DoneFromText(AIPlaceGoal.GoalDone(server, player, out string pn), pn, out fact, out pendingNote);
            case GoalFeature.Inventory: return DoneFromText(AIInventory.GoalDone(server, player, out string invn), invn, out fact, out pendingNote);
            case GoalFeature.Maintenance:
            {
                if (AIMaintenance.GoalDone(server, player, out var maintDone))
                {
                    fact = GoalCompletionFact.Maintenance(maintDone);
                    return true;
                }
                pendingNote = maintDone?.ReportNote ?? "";
                return false;
            }
            case GoalFeature.Smelt: return DoneFromText(AISmelt.GoalDone(server, player, out string sn), sn, out fact, out pendingNote);
            case GoalFeature.Grave: return DoneFromText(AIGrave.GoalDone(server, player, out string gn), gn, out fact, out pendingNote);
            case GoalFeature.Boss: return DoneFromText(AIBossHunt.GoalDone(server, player, out string hn), hn, out fact, out pendingNote);
            default: return false;
        }
    }

    public static string StallNote(World server, Entity player, GoalKind kind)
    {
        if ((kind == GoalKind.Sleep || kind == GoalKind.Use) && AIBrain.CraftScriptDirectBusy()) return "";
        // look / sort_chest: no stall words of their own — the run ends with its own words (its errand's, the approach's, the supply's)
        if (kind == GoalKind.Look || kind == GoalKind.SortChest) return "";
        if (AIInventory.OwnsGoal(AIGoals.Goal)) return AIInventory.StallNote(server, player);
        if (kind == GoalKind.Maintenance) return AIMaintenance.StallNote(server, player);
        if (kind == GoalKind.Smelt) return AISmelt.StallNote(server, player);
        if (kind == GoalKind.Grave) return AIGrave.StallNote(server, player);   // 실기 D9
        if (kind == GoalKind.Hunt) return AIBossHunt.StallNote(server, player);
        // a sleep goal: why no bed is chosen (AIBed.SleepBed); nothing while its sleep skill runs
        if (kind == GoalKind.Sleep) { if (AIBody.Current is SleepSkill) return ""; AIBed.SleepBed(server, player, out string noBed); return noBed ?? ""; }
        return kind == GoalKind.Goto ? $"갈 방법이 없음 — {AIPlaceGoal.StallNote(server, player)}"
                : kind == GoalKind.Place ? $"놓을 방법이 없음 — {AIPlaceGoal.StallNote(server, player)}"
                : kind == GoalKind.Farm ? $"밭 일을 할 방법이 없음 — {AIFarm.StallNote(server, player)}"
                : kind == GoalKind.Cook ? $"요리할 방법이 없음 — {AICook.StallNote(server, player)}"
                : $"{(kind == GoalKind.Home ? "기지로 갈 방법이 없음" : "넣을 방법이 없음")} — {AIBase.StallNote(server, player)}";

    }
}
