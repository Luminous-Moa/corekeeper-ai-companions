using System;
using System.Collections.Generic;

public enum PowerRole
{
    Unknown = 0,
    None = 1,
    Source = 2,
    Consumer = 3,
}

public sealed class PowerNode
{
    public int X, Y;
    public string Id = "";
    public PowerRole Role = PowerRole.None;
    public int SourceEnergy = AIFacilityRules.DefaultSourceEnergy;
    public bool WalkablePower;
    public bool IsWire;
    public bool IsAncientWire;
}

public sealed class PowerNetReport
{
    public int GeneratorCount;
    public readonly Dictionary<(int x, int y), int> PowerAt = new Dictionary<(int x, int y), int>();
    public readonly Dictionary<(int x, int y), int> DistAt = new Dictionary<(int x, int y), int>();
    public readonly HashSet<(int x, int y)> PoweredTiles = new HashSet<(int x, int y)>();
    public readonly List<PowerNode> PoweredConsumers = new List<PowerNode>();
    public readonly List<PowerNode> UnpoweredConsumers = new List<PowerNode>();
    public readonly List<(int x, int y, string detail)> ElectronicOverlaps = new List<(int x, int y, string detail)>();
    public readonly List<(int x, int y, int usedNeighbors, int maxNeighbors, bool walkable)> GeneratorNeighbors = new List<(int x, int y, int usedNeighbors, int maxNeighbors, bool walkable)>();

    public bool IsPowered(int x, int y) => PoweredTiles.Contains((x, y));
    public int PowerOf(int x, int y) => PowerAt.TryGetValue((x, y), out int p) ? p : 0;
}

// Pure facility classification and base-plan placement rules derived from game component properties.
public static class AIFacilityRules
{
    // Matches CraftingType.Simple (enum value 0).
    public const int CraftingTypeSimple = 0;
    public const int DefaultSourceEnergy = 25;
    public const int MaxWireHops = 23; // generator (d=0) -> 23 ElectricalWires (d=1..23) -> consumer (d=24, P=2 > 1)
    static readonly int[] Dx = { 1, -1, 0, 0 };
    static readonly int[] Dy = { 0, 0, 1, -1 };

    public static bool IsPowerSource(bool isPlaceable, bool hasElectricity, int sourceEnergy, bool isLever)
        => isPlaceable && hasElectricity && sourceEnergy > 1 && !isLever;

    public static bool IsMaintenance(bool isPlaceable, bool hasCrafting, int craftingType, int recipeCount)
        => isPlaceable && hasCrafting && craftingType == CraftingTypeSimple && recipeCount == 0;

    public static bool IsSharedBaseFacility(bool isCraftStation, bool isMaintenance, bool isPowerSource)
        => isCraftStation || isMaintenance || isPowerSource;

    public static PowerRole PowerRoleOf(bool dbReady, bool isPowerSource, bool requiresElectricity)
    {
        if (!dbReady) return PowerRole.Unknown;
        if (isPowerSource) return PowerRole.Source;
        if (requiresElectricity) return PowerRole.Consumer;
        return PowerRole.None;
    }

    public static bool WalkablePowerByName(string item)
    {
        if (string.IsNullOrEmpty(item)) return false;
        return item.IndexOf("UndergroundElectricityGenerator", StringComparison.OrdinalIgnoreCase) >= 0
            || item.IndexOf("ElectricalWire", StringComparison.OrdinalIgnoreCase) >= 0
            || item.IndexOf("AncientWire", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool IsWireByName(string item)
        => !string.IsNullOrEmpty(item) && item.IndexOf("ElectricalWire", StringComparison.OrdinalIgnoreCase) >= 0;

    public static bool IsAncientWireByName(string item)
        => !string.IsNullOrEmpty(item) && item.IndexOf("AncientWire", StringComparison.OrdinalIgnoreCase) >= 0;

    public static PowerRole PowerRoleByName(string item)
    {
        if (string.IsNullOrEmpty(item)) return PowerRole.Unknown;
        bool Has(string w) => item.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0;
        if (Has("ElectricityGenerator") || Has("UndergroundElectricityGenerator")) return PowerRole.Source;
        if (Has("TableSaw") || Has("RobotArm") || Has("Drill") || Has("SeedExtractor")
            || Has("EggIncubator") || Has("ElectricalDoor") || Has("Turret"))
            return PowerRole.Consumer;
        return PowerRole.None;
    }

    public static string RowKindFor(bool isChest, bool isPot, bool isPowerSource, bool isProcess, bool requiresElectricity, bool isMakeByName)
    {
        if (isChest) return "chest";
        if (isPot) return "cook";
        if (isPowerSource) return "power_src";
        if (requiresElectricity) return "power_use";
        if (isProcess) return "smelt";
        if (isMakeByName) return "make";
        return "station";
    }

    public static bool NearElectricalAnchor(bool isPowerSource, bool requiresElectricity)
        => isPowerSource || requiresElectricity;

    // Exact Core Keeper electrical power BFS:
    // Source energy E (default 25) decays as P(d) = E - (d - 1) for d >= 1; consumer is active iff P(d) > 1.
    // Only ElectricalWire conducts across hops (consumers do not chain-conduct; AncientWire is kept separate;
    // electronic objects cannot share the same tile).
    public static PowerNetReport EvaluatePower(IEnumerable<PowerNode> nodes)
    {
        var report = new PowerNetReport();
        if (nodes == null) return report;

        var generators = new List<PowerNode>();
        var consumers = new List<PowerNode>();
        var wires = new HashSet<(int x, int y)>();
        var elecAt = new Dictionary<(int x, int y), List<string>>();

        foreach (var n in nodes)
        {
            if (n == null) continue;
            bool isElec = n.Role == PowerRole.Source || n.Role == PowerRole.Consumer || n.IsWire || n.IsAncientWire;
            if (!isElec) continue;
            var pos = (n.X, n.Y);
            if (!elecAt.TryGetValue(pos, out var list)) elecAt[pos] = list = new List<string>();
            list.Add(string.IsNullOrEmpty(n.Id) ? (n.IsAncientWire ? "AncientWire" : n.IsWire ? "ElectricalWire" : n.Role.ToString()) : n.Id);
            if (n.Role == PowerRole.Source) generators.Add(n);
            else if (n.Role == PowerRole.Consumer) consumers.Add(n);
            else if (n.IsWire && !n.IsAncientWire) wires.Add(pos);
        }

        foreach (var kv in elecAt)
            if (kv.Value.Count > 1)
                report.ElectronicOverlaps.Add((kv.Key.x, kv.Key.y, string.Join(" + ", kv.Value)));

        report.GeneratorCount = generators.Count;
        var bestWirePower = new Dictionary<(int x, int y), int>();
        var q = new Queue<(int x, int y, int d, int energy)>();

        for (int i = 0; i < generators.Count; i++)
        {
            var g = generators[i];
            int e = g.SourceEnergy > 0 ? g.SourceEnergy : DefaultSourceEnergy;
            var pos = (g.X, g.Y);
            if (!report.PowerAt.TryGetValue(pos, out int curP) || e > curP) report.PowerAt[pos] = e;
            report.DistAt[pos] = 0;
            q.Enqueue((g.X, g.Y, 0, e));
        }

        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            int nd = cur.d + 1;
            int np = cur.energy - (nd - 1);
            if (np <= 0) continue;
            for (int k = 0; k < 4; k++)
            {
                var next = (x: cur.x + Dx[k], y: cur.y + Dy[k]);
                if (!report.PowerAt.TryGetValue(next, out int oldP) || np > oldP)
                {
                    report.PowerAt[next] = np;
                    report.DistAt[next] = nd;
                }
                else if (np == oldP && (!report.DistAt.TryGetValue(next, out int oldD) || nd < oldD))
                {
                    report.DistAt[next] = nd;
                }
                if (np > 1) report.PoweredTiles.Add(next);
                if (wires.Contains(next) && np > 1)
                {
                    if (!bestWirePower.TryGetValue(next, out int prevW) || np > prevW)
                    {
                        bestWirePower[next] = np;
                        q.Enqueue((next.x, next.y, nd, cur.energy));
                    }
                }
            }
        }

        for (int i = 0; i < consumers.Count; i++)
        {
            var c = consumers[i];
            if (report.PowerAt.TryGetValue((c.X, c.Y), out int p) && p > 1)
                report.PoweredConsumers.Add(c);
            else
                report.UnpoweredConsumers.Add(c);
        }

        var consumerOrWire = new HashSet<(int x, int y)>(wires);
        for (int i = 0; i < consumers.Count; i++) consumerOrWire.Add((consumers[i].X, consumers[i].Y));
        for (int i = 0; i < generators.Count; i++)
        {
            var g = generators[i];
            int used = 0;
            for (int k = 0; k < 4; k++)
                if (consumerOrWire.Contains((g.X + Dx[k], g.Y + Dy[k]))) used++;
            report.GeneratorNeighbors.Add((g.X, g.Y, used, g.WalkablePower ? 4 : 3, g.WalkablePower));
        }

        return report;
    }

    // Coordinates of placed slots holding electrical sources or consumers for adjacent placement.
    public static List<(int x, int y)> ElectricalNearSlots(IList<BasePlanSlot> slots, Func<string, bool> isElectricalAnchor)
    {
        var anchors = new List<(int x, int y)>();
        if (slots == null || isElectricalAnchor == null) return anchors;
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (s == null || s.State != BasePlanSlot.Placed) continue;
            string name = !string.IsNullOrEmpty(s.Seen) ? s.Seen : s.Item;
            if (!string.IsNullOrEmpty(name) && isElectricalAnchor(name))
                anchors.Add((s.X, s.Y));
        }
        return anchors;
    }
}
