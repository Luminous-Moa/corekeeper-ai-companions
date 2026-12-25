using System;
// Which facility a maintenance mode works at. Depends on nothing else, so the record code compiled alone (Tools/exp-sim) can use it.
public static class AIMaintainPlace
{
    public const string Head = "maintain.";
    // The modes that leave the item in its slot and post one RepairOrReinforce request.
    public static bool InPlace(string mode) => mode == "repair" || mode == "reinforce";
    // The modes that are an act at a facility (recover takes back from the player's own slot).
    public static bool Works(string mode) => InPlace(mode) || mode == "upgrade" || mode == "salvage";
    // The one table of a mode's facility kind.
    public static string Facility(string mode) => InPlace(mode) || mode == "salvage" ? "SalvageAndRepairStation" : "UpgradeForge";
    // An act word of a facility's maintenance ("maintain.repair" …); mode: the word after the dot.
    public static bool IsAct(string act, out string mode)
    {
        mode = act != null && act.StartsWith(Head, StringComparison.Ordinal) ? act.Substring(Head.Length) : "";
        return Works(mode);
    }
    public static bool IsAct(string act) => IsAct(act, out _);
}
