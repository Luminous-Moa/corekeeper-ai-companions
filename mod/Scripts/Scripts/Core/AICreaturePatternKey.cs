// AICreaturePatternKey — canonical creature experience pattern and variant key formatting and parsing.
// Unity-free Core utility shared with CoreTests; mirrors Tools/knowledge/pattern-keys.mjs.
using System;
using System.Globalization;

public enum CreaturePatternKind
{
    Melee = 1,
    Jump,
    BossJump,
    Charge,
    Range,
    Mortar,
    MortarFloor,
    Explode,
    ExplodeOnImpact,
    Touch,
    Continuous,
    Snake,
    DamageObject,
    Enrage,
    Phase,
    Vulnerable,
    Teleport,
    Shield,
    HealOther,
    Beam,
    Ray,
    Buried,
    ArmSlam,
    Summon,
}

public static class AICreaturePatternKey
{
    public const string Melee = "melee";
    public const string Jump = "jump";
    public const string BossJump = "bossJump";
    public const string Charge = "charge";
    public const string Range = "range";
    public const string Mortar = "mortar";
    public const string Explode = "explode";
    public const string ExplodeOnImpact = "explodeOnImpact";
    public const string Touch = "touch";
    public const string Continuous = "continuous";
    public const string Snake = "snake";
    public const string DamageObject = "damageObject";
    public const string Enrage = "enrage";
    public const string Phase = "phase";
    public const string Vulnerable = "vulnerable";
    public const string Teleport = "teleport";
    public const string Shield = "shield";
    public const string HealOther = "healOther";
    public const string Beam = "beam";
    public const string Ray = "ray";
    public const string Buried = "buried";
    public const string ArmSlam = "armSlam";

    public static string Format(CreaturePatternKind kind, int arg1 = 0, int arg2 = 0)
    {
        switch (kind)
        {
            case CreaturePatternKind.Melee: return Melee;
            case CreaturePatternKind.Jump: return Jump;
            case CreaturePatternKind.BossJump: return BossJump;
            case CreaturePatternKind.Charge: return Charge;
            case CreaturePatternKind.Range: return RangeKey(arg1);
            case CreaturePatternKind.Mortar: return MortarKey(arg1);
            case CreaturePatternKind.MortarFloor: return MortarFloorKey(arg1);
            case CreaturePatternKind.Explode: return Explode;
            case CreaturePatternKind.ExplodeOnImpact: return ExplodeOnImpact;
            case CreaturePatternKind.Touch: return Touch;
            case CreaturePatternKind.Continuous: return Continuous;
            case CreaturePatternKind.Snake: return Snake;
            case CreaturePatternKind.DamageObject: return DamageObject;
            case CreaturePatternKind.Enrage: return Enrage;
            case CreaturePatternKind.Phase: return Phase;
            case CreaturePatternKind.Vulnerable: return Vulnerable;
            case CreaturePatternKind.Teleport: return Teleport;
            case CreaturePatternKind.Shield: return Shield;
            case CreaturePatternKind.HealOther: return HealOther;
            case CreaturePatternKind.Beam: return Beam;
            case CreaturePatternKind.Ray: return Ray;
            case CreaturePatternKind.Buried: return Buried;
            case CreaturePatternKind.ArmSlam: return ArmSlam;
            case CreaturePatternKind.Summon: return SummonKey(arg1, arg2);
            default: return "";
        }
    }

    public static bool TryParsePatternFast(string pattern, out CreaturePatternKind kind, out int arg1, out int arg2)
    {
        kind = 0; arg1 = 0; arg2 = 0;
        if (string.IsNullOrEmpty(pattern)) return false;
        switch (pattern)
        {
            case Melee: kind = CreaturePatternKind.Melee; return true;
            case Jump: kind = CreaturePatternKind.Jump; return true;
            case BossJump: kind = CreaturePatternKind.BossJump; return true;
            case Charge: kind = CreaturePatternKind.Charge; return true;
            case Range: kind = CreaturePatternKind.Range; return true;
            case Mortar: kind = CreaturePatternKind.Mortar; return true;
            case Explode: kind = CreaturePatternKind.Explode; return true;
            case ExplodeOnImpact: kind = CreaturePatternKind.ExplodeOnImpact; return true;
            case Touch: kind = CreaturePatternKind.Touch; return true;
            case Continuous: kind = CreaturePatternKind.Continuous; return true;
            case Snake: kind = CreaturePatternKind.Snake; return true;
            case DamageObject: kind = CreaturePatternKind.DamageObject; return true;
            case Enrage: kind = CreaturePatternKind.Enrage; return true;
            case Phase: kind = CreaturePatternKind.Phase; return true;
            case Vulnerable: kind = CreaturePatternKind.Vulnerable; return true;
            case Teleport: kind = CreaturePatternKind.Teleport; return true;
            case Shield: kind = CreaturePatternKind.Shield; return true;
            case HealOther: kind = CreaturePatternKind.HealOther; return true;
            case Beam: kind = CreaturePatternKind.Beam; return true;
            case Ray: kind = CreaturePatternKind.Ray; return true;
            case Buried: kind = CreaturePatternKind.Buried; return true;
            case ArmSlam: kind = CreaturePatternKind.ArmSlam; return true;
        }
        if (pattern.StartsWith("range:", StringComparison.Ordinal)
            && int.TryParse(pattern.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rId) && rId > 0)
        { kind = CreaturePatternKind.Range; arg1 = rId; return true; }
        if (pattern.StartsWith("mortar:", StringComparison.Ordinal)
            && int.TryParse(pattern.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mId) && mId > 0)
        { kind = CreaturePatternKind.Mortar; arg1 = mId; return true; }
        if (pattern.StartsWith("mortarFloor:", StringComparison.Ordinal)
            && int.TryParse(pattern.Substring(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mfId) && mfId > 0)
        { kind = CreaturePatternKind.MortarFloor; arg1 = mfId; return true; }
        if (pattern.StartsWith("summon:", StringComparison.Ordinal))
        {
            var rest = pattern.Substring(7).Split(':');
            if (rest.Length == 2
                && int.TryParse(rest[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sId) && sId > 0
                && int.TryParse(rest[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sVar) && sVar >= 0)
            { kind = CreaturePatternKind.Summon; arg1 = sId; arg2 = sVar; return true; }
        }
        return false;
    }

    public static bool TryParseKeyFast(string fullKey, out int creatureId, out CreaturePatternKind kind, out int arg1, out int arg2)
    {
        kind = 0; arg1 = 0; arg2 = 0;
        return TryParsePattern(fullKey, out creatureId, out string pat)
            && TryParsePatternFast(pat, out kind, out arg1, out arg2);
    }

    public static string RangeKey(int projId)
        => projId > 0 ? "range:" + projId.ToString(CultureInfo.InvariantCulture) : Range;

    public static string MortarKey(int projId)
        => projId > 0 ? "mortar:" + projId.ToString(CultureInfo.InvariantCulture) : Mortar;

    public static string MortarFloorKey(int projId)
        => projId > 0 ? "mortarFloor:" + projId.ToString(CultureInfo.InvariantCulture) : "";

    public static string SummonKey(int targetId, int variation = 0)
        => targetId > 0
            ? "summon:" + targetId.ToString(CultureInfo.InvariantCulture) + ":" + (variation < 0 ? 0 : variation).ToString(CultureInfo.InvariantCulture)
            : "";

    public static string PatternKeyOf(int creatureId, string pattern)
        => creatureId > 0 && !string.IsNullOrEmpty(pattern)
            ? creatureId.ToString(CultureInfo.InvariantCulture) + ":" + pattern
            : "";

    public static string VariantKeyOf(int creatureId, int variation, int melee)
        => creatureId > 0
            ? creatureId.ToString(CultureInfo.InvariantCulture)
              + ":" + (variation < 0 ? 0 : variation).ToString(CultureInfo.InvariantCulture)
              + ":" + (melee < 0 ? 0 : melee).ToString(CultureInfo.InvariantCulture)
            : "";

    public static bool TryParsePattern(string key, out int creatureId, out string pattern)
    {
        creatureId = 0;
        pattern = "";
        if (string.IsNullOrEmpty(key)) return false;
        int colon = key.IndexOf(':');
        if (colon <= 0 || colon + 1 >= key.Length) return false;
        if (!int.TryParse(key.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id <= 0)
            return false;
        creatureId = id;
        pattern = key.Substring(colon + 1);
        return true;
    }

    public static bool TryParseVariant(string key, out int creatureId, out int variation, out int melee)
    {
        creatureId = 0;
        variation = 0;
        melee = 0;
        if (string.IsNullOrEmpty(key)) return false;
        var parts = key.Split(':');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id <= 0) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < 0) return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) || m < 0) return false;
        creatureId = id;
        variation = v;
        melee = m;
        return true;
    }
}
