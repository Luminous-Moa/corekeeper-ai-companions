// AIFarmHoeRule — what a hoe press of this run did to the tiles around it, and whether a chosen tile that changed after
// the choice is this run's work or someone else's: Unity-free (Unity.Mathematics only), checked offline
// (Tools/core-tests FarmHoeRuleTests).
// farmhoe (2026-11-14, work/2026-11/2026-11-14-밭일구기멈춤/farmhoe-impl-1.md, onetile-investigate.md): base-20261114c
// live run, L8 t=4149~4268: one hoe press dug the aimed tile and tiles next to it; the next chosen tile then read
// Dug false -> true, FarmSkill's per-tile check (AIFarm.TileStale) took it for someone else's change and ended the run
// after one tile, six times; the tiles dug on the side were never noted as own plots. The seeder has the same exception
// for its area (FarmSkill.Tick, "planted by the seeder's area").
using System.Collections.Generic;
using Unity.Mathematics;

public static class AIFarmHoeRule
{
    // The values of AIFarm.TileStamp the check compares (SameTile), without the game's Entity (CropEntity is passed as
    // its index and version).
    public struct Stamp
    {
        public bool Dug, Watered, HasCrop, Ripe;
        public int CropIndex, CropVersion, CropId;
        public bool SameAs(Stamp o) => Dug == o.Dug && Watered == o.Watered && HasCrop == o.HasCrop
            && CropIndex == o.CropIndex && CropVersion == o.CropVersion && CropId == o.CropId && Ripe == o.Ripe;
        // everything a hoe press does not change: the water and the crop
        public bool SameRest(Stamp o) => Watered == o.Watered && HasCrop == o.HasCrop && CropIndex == o.CropIndex
            && CropVersion == o.CropVersion && CropId == o.CropId && Ripe == o.Ripe;
        public override string ToString() => $"dug={B(Dug)} watered={B(Watered)} crop={(HasCrop ? $"{CropId}#{CropIndex}:{CropVersion}{(Ripe ? " ripe" : "")}" : "-")}";
        static string B(bool b) => b ? "1" : "0";
    }

    public enum Verdict { Unchanged, ThisRun, Changed }

    // A chosen tile at its turn, against its stamp at the choice.
    //   Unchanged: every value as at the choice.
    //   ThisRun: it was not dug at the choice and is dug now, a press of this run dug it (dugByPress: newly dug in the 3x3
    //     around a pressed tile between that press and its result), the water and the crop are as at the choice.
    //   Changed: anything else (a crop or water change, a dig no press of this run explains): someone else changed it.
    public static Verdict Judge(Stamp before, Stamp now, bool dugByPress) =>
        Judge(before, now, new ByRun { Dug = dugByPress });

    // farmrange 2 (2026-11-14): what a press of this run did to a tile (from the press's area before/after,
    // Core/AIFarmRange.Diff): dug, watered (a water can's area), harvested (a ripe plant gone: the hoe's harvest),
    // planted (a seeder's area).
    public struct ByRun { public bool Dug, Watered, Harvested, Planted; }

    // Harvest only depends on the dug plot and ripe crop remaining intact; ground moisture drying or being watered
    // underneath a ripe crop does not invalidate harvesting it.
    public static bool SameForMode(Stamp a, Stamp b, string mode)
    {
        bool ignoreWater = string.Equals(mode, "harvest", System.StringComparison.Ordinal);
        return a.Dug == b.Dug
            && (ignoreWater || a.Watered == b.Watered)
            && a.HasCrop == b.HasCrop
            && a.CropIndex == b.CropIndex
            && a.CropVersion == b.CropVersion
            && a.CropId == b.CropId
            && a.Ripe == b.Ripe;
    }

    // A chosen tile at its turn: this run's work when every value that differs from the choice is one a press of this
    // run made (dug 0->1, watered 0->1, a ripe plant gone, a plant come) and at least one
    // is work; anything else is someone else's change.
    public static Verdict Judge(Stamp before, Stamp now, ByRun by, string mode = null)
    {
        if (SameForMode(before, now, mode)) return Verdict.Unchanged;
        bool ignoreWater = string.Equals(mode, "harvest", System.StringComparison.Ordinal);
        bool dugCh = before.Dug != now.Dug, wetCh = !ignoreWater && before.Watered != now.Watered;
        bool cropCh = before.HasCrop != now.HasCrop || before.CropIndex != now.CropIndex || before.CropVersion != now.CropVersion || before.CropId != now.CropId || before.Ripe != now.Ripe;
        bool dugOk = !dugCh || !before.Dug && now.Dug && by.Dug;
        bool wetOk = !wetCh || !before.Watered && now.Watered && by.Watered;
        bool cropOk = !cropCh || before.HasCrop && before.Ripe && !now.HasCrop && by.Harvested || !before.HasCrop && now.HasCrop && by.Planted;
        return dugOk && wetOk && cropOk && (dugCh || wetCh || cropCh) ? Verdict.ThisRun : Verdict.Changed;
    }

    // farmhoe 3 (2026-11-14, farmhoe-review.md L1): the game digs a hoe press's whole footprint in one call with the aimed
    // tile in it (decompiled HoeSlot.Dig), so a press's side digs are taken only when that press dug its aimed tile
    // (the centre of the 3x3: not dug at the press, dug at its result). A press that did not dig its target takes nothing.
    public static bool TakesSideDigs(bool[] before, bool[] after)
    {
        if (before == null || after == null || before.Length < 9 || after.Length < 9) return false;
        int c = Cell(0, 0);
        return !before[c] && after[c];
    }

    // index of a 3x3 neighbourhood cell: dx, dy in -1..1
    public static int Cell(int dx, int dy) => (dx + 1) * 3 + (dy + 1);

    // The tiles of the 3x3 around `pressed` that were not dug before the press and are dug at its result (the pressed
    // tile included when it changed), in Cell order.
    public static List<int2> NewlyDug(int2 pressed, bool[] before, bool[] after)
    {
        var res = new List<int2>();
        if (before == null || after == null || before.Length < 9 || after.Length < 9) return res;
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                int c = Cell(dx, dy);
                if (!before[c] && after[c]) res.Add(pressed + new int2(dx, dy));
            }
        return res;
    }
}
