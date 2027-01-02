// The shared vocabulary of goals. Execution and world checks remain in their feature modules.
using System;
using System.Collections.Generic;

// Free is kept only to keep the stored numbers of the later kinds (experience keys); free time was removed 2026-11-08.
public enum GoalKind { None, Gather, Explore, Follow, Craft, Store, Home, Farm, Cook, Free, Goto, Place, Equip, Unequip, Hold, Take, Drop, Give, Maintenance, Smelt, Grave, Sleep, Use, Look, SortChest, Hunt, Pickup, ClearFloor }
public enum GoalItemMode { None, Required, Optional }
public enum GoalCompletion { None, Inventory, Feature, FollowTimeout }
public enum GoalFeature { None, Base, Farm, Cook, Place, Inventory, Maintenance, Smelt, Grave, Boss, ClearFloor }
public enum GoalExperienceItem { None, Always, WhenPresent }

public sealed class AIGoalKindInfo
{
    public GoalKind Kind { get; }
    public string WireName { get; }
    public IReadOnlyList<string> HostWords { get; }
    public GoalItemMode ItemMode { get; }
    public int PlannerMaxCount { get; }
    public GoalCompletion Completion { get; }
    public GoalFeature Feature { get; }
    public bool NeedsProgress { get; }
    public GoalExperienceItem ExperienceItem { get; }

    internal AIGoalKindInfo(GoalKind kind, string wire, GoalItemMode item, int max,
        GoalCompletion completion, GoalFeature feature, bool progress, GoalExperienceItem experience, params string[] words)
    {
        Kind = kind; WireName = wire; ItemMode = item; PlannerMaxCount = max;
        Completion = completion; Feature = feature; NeedsProgress = progress; ExperienceItem = experience;
        HostWords = Array.AsReadOnly(words);
    }
}

public static class AIGoalKinds
{
    public static IReadOnlyList<AIGoalKindInfo> All { get; } = Array.AsReadOnly(new[]
    {
        new AIGoalKindInfo(GoalKind.None, null, GoalItemMode.None, 0, GoalCompletion.None, GoalFeature.None, false, GoalExperienceItem.None),
        new AIGoalKindInfo(GoalKind.Gather, "gather", GoalItemMode.Required, int.MaxValue, GoalCompletion.Inventory, GoalFeature.None, true, GoalExperienceItem.Always),
        new AIGoalKindInfo(GoalKind.Explore, "explore", GoalItemMode.None, 0, GoalCompletion.None, GoalFeature.None, false, GoalExperienceItem.None, "탐험", "explore"),
        new AIGoalKindInfo(GoalKind.Follow, "follow", GoalItemMode.None, 0, GoalCompletion.FollowTimeout, GoalFeature.None, false, GoalExperienceItem.None, "따라와", "follow"),
        new AIGoalKindInfo(GoalKind.Craft, "craft", GoalItemMode.Required, int.MaxValue, GoalCompletion.Inventory, GoalFeature.None, true, GoalExperienceItem.Always, "만들기", "craft"),
        new AIGoalKindInfo(GoalKind.Store, "store", GoalItemMode.Optional, 0, GoalCompletion.Feature, GoalFeature.Base, true, GoalExperienceItem.WhenPresent, "보관", "store"),
        new AIGoalKindInfo(GoalKind.Home, "home", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.Base, true, GoalExperienceItem.WhenPresent, "기지로", "home"),
        new AIGoalKindInfo(GoalKind.Farm, "farm", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.Farm, true, GoalExperienceItem.WhenPresent, "농사", "밭", "farm"),
        new AIGoalKindInfo(GoalKind.Cook, "cook", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.Cook, true, GoalExperienceItem.WhenPresent, "요리", "cook"),
        new AIGoalKindInfo(GoalKind.Free, null, GoalItemMode.None, 0, GoalCompletion.None, GoalFeature.None, false, GoalExperienceItem.None),
        new AIGoalKindInfo(GoalKind.Goto, "goto", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.Place, true, GoalExperienceItem.WhenPresent, "가기", "goto"),
        new AIGoalKindInfo(GoalKind.Place, "place", GoalItemMode.Required, AIPlaces.MaxShapeTiles, GoalCompletion.Feature, GoalFeature.Place, true, GoalExperienceItem.WhenPresent, "놓기", "place"),
        new AIGoalKindInfo(GoalKind.Equip, "equip", GoalItemMode.Optional, 1, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.WhenPresent, "장착", "equip"),
        new AIGoalKindInfo(GoalKind.Unequip, "unequip", GoalItemMode.Optional, 1, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.WhenPresent, "벗기", "unequip"),
        new AIGoalKindInfo(GoalKind.Hold, "hold", GoalItemMode.Required, 1, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.Always, "들기", "hold"),
        new AIGoalKindInfo(GoalKind.Take, "take", GoalItemMode.Required, int.MaxValue, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.Always, "꺼내기", "take"),
        new AIGoalKindInfo(GoalKind.Drop, "drop", GoalItemMode.Required, int.MaxValue, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.Always, "내려놓기", "drop"),
        new AIGoalKindInfo(GoalKind.Give, "give", GoalItemMode.Required, int.MaxValue, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.Always, "건네기", "give"),
        new AIGoalKindInfo(GoalKind.Maintenance, "maintain", GoalItemMode.Optional, 1, GoalCompletion.Feature, GoalFeature.Maintenance, true, GoalExperienceItem.WhenPresent),
        // 2026-11-08 자동 가공: put the material of N results into a ProcessResources station / take this character's results out (AISmelt)
        new AIGoalKindInfo(GoalKind.Smelt, "smelt", GoalItemMode.Optional, int.MaxValue, GoalCompletion.Feature, GoalFeature.Smelt, true, GoalExperienceItem.WhenPresent),
        // 실기 D9 (2026-11-09): open this member's own grave (walk there, swing at it); done when it is gone and the bag gained (AIGrave)
        new AIGoalKindInfo(GoalKind.Grave, "recover_grave", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.Grave, true, GoalExperienceItem.None, "무덤", "recover_grave"),
        // sleep: in the nearest visible bed that is mine or free (AIBed.SleepBed); use: count uses (default 1) of a bag item (an exact slot optional)
        new AIGoalKindInfo(GoalKind.Sleep, "sleep", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.None, true, GoalExperienceItem.None),
        new AIGoalKindInfo(GoalKind.Use, "use", GoalItemMode.Required, int.MaxValue, GoalCompletion.Feature, GoalFeature.Inventory, true, GoalExperienceItem.Always),
        // look: walk to one chest and open it, nothing moved; sort_chest: open one chest and ask the game's sort (where: a chest or a
        // chest area, Core/AIChestPoint.cs)
        new AIGoalKindInfo(GoalKind.Look, "look", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.None, true, GoalExperienceItem.None),
        new AIGoalKindInfo(GoalKind.SortChest, "sort_chest", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.None, true, GoalExperienceItem.None),
        new AIGoalKindInfo(GoalKind.Hunt, "hunt", GoalItemMode.Optional, 0, GoalCompletion.Feature, GoalFeature.Boss, true, GoalExperienceItem.WhenPresent, "사냥", "보스", "hunt"),
        new AIGoalKindInfo(GoalKind.Pickup, "pickup", GoalItemMode.None, 0, GoalCompletion.Feature, GoalFeature.Place, true, GoalExperienceItem.None),
        new AIGoalKindInfo(GoalKind.ClearFloor, "clear_floor", GoalItemMode.Optional, 0, GoalCompletion.Feature, GoalFeature.ClearFloor, true, GoalExperienceItem.WhenPresent),
    });

    public static AIGoalKindInfo Of(GoalKind kind)
    {
        foreach (var info in All) if (info.Kind == kind) return info;
        return null;
    }

    public static bool TryWire(string word, out GoalKind kind)
    {
        foreach (var info in All) if (info.WireName != null && info.WireName == word) { kind = info.Kind; return true; }
        kind = GoalKind.None; return false;
    }

    public static bool IsHostWord(GoalKind kind, string word)
    {
        var info = Of(kind);
        if (info != null) foreach (var alias in info.HostWords) if (alias == word) return true;
        return false;
    }

    public static bool IsInventory(GoalKind kind) => kind == GoalKind.Equip || kind == GoalKind.Unequip || kind == GoalKind.Hold
        || kind == GoalKind.Take || kind == GoalKind.Drop || kind == GoalKind.Give || kind == GoalKind.Use;

    public static string ExperienceKey(GoalKind kind, string item, bool hasItem, string mode = null)
    {
        if (kind == GoalKind.None || kind == GoalKind.Free) return "";
        if (kind == GoalKind.Explore && mode == "dig") return "explore:dig";
        var info = Of(kind);
        if (info == null) return kind.ToString().ToLowerInvariant() + (hasItem ? ":" + item : "");
        return info.WireName + (info.ExperienceItem == GoalExperienceItem.Always
            || info.ExperienceItem == GoalExperienceItem.WhenPresent && hasItem ? ":" + item : "");
    }
}
