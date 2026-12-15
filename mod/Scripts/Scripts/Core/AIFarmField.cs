// AIFarmField — where a hoe press may make a new plot. Unity-free (Unity.Mathematics only), checked offline
// (Tools/core-tests FarmRangeTests RG12-).
// farmflow C4 (2026-11-15, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-design-34.md 4.2 / 4.3 / 9.1; farmflow-c4-impl.md):
// - The judge (AIFarmRange.Judge, hoe) asks IFarmField for every tile a press may hoe; a NotField tile blocks that area
//   (the size is made smaller or the tile skipped).
// - FallbackField is the rule while there is no base map (user 2026-11-15 Q1: no growing of the field by the AI itself
//   before the map — the AI hoes only for a request, in the request's tiles near the old plots, AIFarmPlotOrder): only
//   harm is kept off — a door or a gate and its 8 neighbours, an object's tile. The design's "2 tiles from the old plots /
//   a first plot 3x3" growth rule is not used (9.1).
// - The place to put the map's rule (MapField: Yes / NotField / Unknown per tile, dev-c0 design-s4) is AIFarm.FieldRule;
//   an Unknown tile then falls back to this rule.
using System.Collections.Generic;
using Unity.Mathematics;

public enum FieldKind { Yes, NotField, Unknown }
public struct FieldTag
{
    public FieldKind Kind;
    public string Why;   // NotField: why ("door (3,4)", "object")
    public static FieldTag Yes => new FieldTag { Kind = FieldKind.Yes };
    public static FieldTag Not(string why) => new FieldTag { Kind = FieldKind.NotField, Why = why };
}
public interface IFarmField { FieldTag Of(int2 t); }

public sealed class FallbackField : IFarmField
{
    readonly HashSet<int2> _doors, _objects;
    public FallbackField(IEnumerable<int2> doors, IEnumerable<int2> objects)
    {
        _doors = doors != null ? new HashSet<int2>(doors) : new HashSet<int2>();
        _objects = objects != null ? new HashSet<int2>(objects) : new HashSet<int2>();
    }
    public FieldTag Of(int2 t)
    {
        if (_objects.Contains(t)) return FieldTag.Not("object");
        for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++)
        {
            var d = t + new int2(x, y);
            if (_doors.Contains(d)) return FieldTag.Not($"door ({d.x},{d.y})");
        }
        return FieldTag.Yes;
    }
}
