// Game facts taken from the game's own data (정보추출 2026-11-10, 연결-설계.md 3.3): the lookup over the generated
// AIGameFactsData (Tools/game-facts/build.mjs packs the extraction bundles; the extraction JSON is the source of every
// value, nothing here is typed by hand). Unity-free (Tools/core-tests GameFactsTests).
//
// The promise of every lookup here: it is for what the character has in front of it. Do NOT use it to put facts about
// a thing the character has not seen into the model's input (사용자 결정 2026-11-04 / 2026-11-10: only what is open and
// visible now; a monster's facts open once it has been seen). That limit is the caller's to keep.
//
// No value is made up: a number the extraction does not have is null (never 0), a flag it does not cover is null, and
// an object whose (id, variation) has more than one source object in the game data gives no values at all
// (GameFactsHit.Ambiguous, "원본이 여러 개"). Distances are tiles, times are seconds, damage is the normal difficulty's.
// Whether hard ×2 / casual ×0.5 applies is per value (difficulty on each attack, pattern damage, mortar, explosion):
// it depends on the game's converter for that attack class, not on isEnemy alone. A value the extraction marked as
// possibly replaced while the game runs keeps its number and says so (runtimeMayDiffer); an attack the game data
// switches off says so (disabled).
//
// The tables unpack once, on the first lookup or Warm() (about 65 ms on Unity's Mono, measured off the game; safe from
// any thread). The records returned are the shared ones: read them, do not change them.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

public enum GameFactsHit
{
    None,        // the data has nothing for this (id, variation)
    Found,
    Ambiguous,   // the game data has several source objects under this (id, variation): no value is picked
}

/// <summary>How a condition's value is to be read (피해-계산 conditions[].unit).</summary>
public enum GameFactsUnit
{
    Unknown,       // its effect is read by condition id in code that was not followed: no unit established
    AsShown,       // the value is what the game text shows
    Permille,      // 1000 = +100 %
    Percent,       // 100 = +100 %
    TenthPerSec,   // value / 10 per second
    Flat,          // added as it is
    Flag,          // above 0 = on
    ShownDiv10,    // the game text shows value / 10
}

/// <summary>Does the difficulty multiplier (hard ×2, casual ×0.5) apply to a damage value? (read from the game's converter of each damage field: Tools/game-facts/README.md)</summary>
public enum GameFactsDifficulty
{
    Unknown,        // this field's converter was not read, or it is not known whether the object is an enemy
    Fixed,          // no difficulty multiplier (the converter has none, or the object is not an enemy)
    Scaled,         // hard ×2, casual ×0.5
    EnemyDoubled,   // an enemy's Explosive: the normal-difficulty value already holds an enemy ×2, and hard ×2 / casual ×0.5 apply on top of it
}

public sealed class GameFactsAttack
{
    public string kind;            // melee, jump, range, charge, touch, explode, mortar, bossJump, snake, ray, damageObject
    public int? damage;            // normal difficulty; null = not a static value (set while the game runs) or unknown
    public string damageRule;      // level / authored / other / unknown (how the extraction got it)
    public float? tell;            // wind-up before the attack
    public float? active;          // the attack's length
    public float? hitAt;           // seconds into the attack when the hit is dealt
    public float? end;             // after the attack
    public float? cooldownMin, cooldownMax;
    public float? rangeMin;        // range attack only
    public float? rangeMax;        // melee / jump / charge: the start range; range attack: the max distance; null with rangeUnlimited
    public bool? rangeUnlimited;   // true: no distance limit (sight and blocking only); null: this kind has no range in the data
    public float? hitRadius;
    public int? hits;              // hits per attack
    public int? projectileId, projectileVariation;
    public bool? disabled;         // true = switched off in the game data (a range attack never starts, a snake body deals no contact damage); null = this kind has no such switch
    public bool runtimeMayDiffer;  // the extraction says the game may replace this static value while it runs
    public GameFactsDifficulty difficulty;
    // charge only (null otherwise)
    public float? chargeSpeedMultiplier, chargeCollideSec, chargeVulnerableSec, chargeEndAttackSec;
    // range only, the projectile this attack shoots (hasProjectile false: no projectile record — none set, or the
    // extraction did not find it). Its hit deals this attack's damage (the projectile has none of its own).
    public bool hasProjectile;
    public float? projectileTilesPerSec;   // this attack's shot (speed × the attack's speedMultiplier); null when it changes in flight
    public bool projectileSpeedVaries;     // speed curve / ping-pong / zig-zag / speed set by the target's distance
    public float? projectileLifetimeSec;   // the shot disappears after this (speed × lifetime = how far it can fly, when the speed is fixed)
    public float? projectileHitRadius;     // the server's hit sphere around the shot
    public bool? projectileHoming;         // the shot follows its target
}

/// <summary>A boss's or special attack's damage by pattern; name is the extraction's key path (hydra.damages.beam …).</summary>
public sealed class GameFactsPatternDamage
{
    public string pattern;
    public int? damage;            // null = set while the game runs
    public bool? disabled;         // true = this damage is switched off in the game data; null = no such switch
    public bool runtimeMayDiffer;  // the extraction says the game may replace this static value while it runs
    public GameFactsDifficulty difficulty;
}

public sealed class GameFactsMortar
{
    public int? damage;
    public float? impactAfterLaunchSec;    // launch to the hit on the ground
    public float? impactRadius;
    public float? cooldownMin, cooldownMax;
    public float? tell;                    // entering the state to the first shot
    public int? shotsMin, shotsMax;
    public float? targetDistanceMin, targetDistanceMax;
    public int? projectileId, projectileVariation;
    public float? onlyWhenHealthRatioAtMost;   // 1 = always
    public bool runtimeMayDiffer;          // a boss system rewrites the shot's projectile / damage / times while the game runs
    public GameFactsDifficulty difficulty;
}

public sealed class GameFactsExplosion
{
    public string source;          // explodeState (a creature's / wall's self-explosion), explosive (a bomb-like object), explosion (the explosion object itself)
    public int? damage;
    public float? radius;
    public float? delaySec;        // from the trigger to the damage
    public float? fuseSec;         // explodeState with a proximity fuse: state start to the explosion
    public float? triggerWithin;   // explodeState: a target this near starts it
    public bool? explodeOnDeath;
    public bool runtimeMayDiffer;  // the extraction says the game may replace this static value while it runs
    public GameFactsDifficulty difficulty;
}

public sealed class GameFactsEnrage
{
    public float? enterAtHealthRatio, leaveAtHealthRatio, stateSec;
}

public sealed class GameFactsPhase
{
    public float? phase1AtHealthRatio, transitionSec, invulnerableSec;
}

public sealed class GameFactsMonster
{
    public int objectId, variation;
    public string dumpType = "";   // the dump's object kind (Creature, Pet, PlaceablePrefab …); "" when the dump has none
    // null = the data does not cover this flag for the object
    public bool? isEnemy;          // the difficulty multipliers apply
    public bool? isFlying, isBoss;
    public bool? immuneToPushBack, immuneToRangedDamage, cantBeAttackedByNonPlayers, nonHittable;
    public string immuneToDamageDefault;   // the ImmuneToDamage component's start state name (Immune …); null = no such component
    public float? walkTilesPerSec;         // base speed (multiplier 1)
    public float? wanderTilesPerSec, chaseTilesPerSec;
    public float? chaseStartDistance;
    public bool? chaseNeverGivesUp, chaseDisabled;
    public float? chaseGiveUpMinSec, chaseGiveUpMaxSec;
    public bool? hasDamageCap;             // true: maxDamagePerHit holds; false: the component is there with no cap; null: no data
    public int? maxDamagePerHit;           // the usual cap; the game lifts a charging monster's cap while it is stunned or its charge has hit (몬스터-행동 class notes)
    public readonly List<GameFactsAttack> attacks = new List<GameFactsAttack>();
    public readonly List<GameFactsPatternDamage> patternDamages = new List<GameFactsPatternDamage>();
    public GameFactsMortar mortar;         // null = none
    public readonly List<GameFactsExplosion> explosions = new List<GameFactsExplosion>();
    public GameFactsEnrage enrage;         // null = none
    public GameFactsPhase phase;           // null = none
}

public sealed class GameFactsCondition
{
    public int id;
    public string name;            // ConditionID name
    public string ko;              // the game's Korean text with {0} for the value; null when the game has none
    public GameFactsUnit unit;
    public bool showsDecimal;      // the game text shows value / 10 with one decimal
}

public sealed class GameFactsStepEffect
{
    public int conditionId;
    public string conditionName;
    public float? value;
    public float? durationSec;     // null = not given; 0 = until it is removed
    public string[] unlessHas;     // conditions that stop it
    public string exclude;         // who it does not apply to ("" = no one named)
    public string note;            // the value's rule as the extraction words it ("" = none)
}

public static class AIGameFacts
{
    sealed class Tables
    {
        public readonly Dictionary<long, GameFactsMonster> monsters = new Dictionary<long, GameFactsMonster>();
        public readonly Dictionary<long, int> duplicates = new Dictionary<long, int>();
        public readonly Dictionary<int, GameFactsCondition> conditions = new Dictionary<int, GameFactsCondition>();
        public readonly Dictionary<long, List<GameFactsStepEffect>> tiles = new Dictionary<long, List<GameFactsStepEffect>>();
        public readonly Dictionary<long, string> names = new Dictionary<long, string>();
        public string inputHash = "";
        public string error;
    }

    static readonly object Gate = new object();
    static volatile Tables _tables;
    static readonly List<GameFactsStepEffect> NoEffects = new List<GameFactsStepEffect>();

    static long Key(int a, int b) => ((long)a << 32) | (uint)b;

    static Tables T()
    {
        var t = _tables;
        if (t != null) return t;
        lock (Gate)
        {
            if (_tables == null) _tables = Load(AIGameFactsData.Packed);
            return _tables;
        }
    }

    /// <summary>Unpacks the tables now (once, about 95 KB of text) instead of on the first lookup.</summary>
    public static void Warm() => T();

    /// <summary>null when the generated data was read; else why it was not (every lookup then finds nothing).</summary>
    public static string LoadError => T().error;
    /// <summary>The input hash the generated data was built from.</summary>
    public static string InputHash => T().inputHash;
    public static int MonsterCount => T().monsters.Count;
    public static int ConditionCount => T().conditions.Count;
    public static int TileKeyCount => T().tiles.Count;
    public static int NameCount => T().names.Count;

    /// <summary>
    /// A monster's (or trap's / bomb's) facts by object number and variation. Ambiguous: the game data has several
    /// source objects under this key, so no value is given (m is null; sources = how many).
    /// Only for a thing the character sees (or has seen): see the file header.
    /// </summary>
    public static GameFactsHit Monster(int objectId, int variation, out GameFactsMonster m, out int sources)
    {
        var t = T();
        long k = Key(objectId, variation);
        m = null; sources = 0;
        if (t.duplicates.TryGetValue(k, out sources)) return GameFactsHit.Ambiguous;
        if (t.monsters.TryGetValue(k, out m)) { sources = 1; return GameFactsHit.Found; }
        return GameFactsHit.None;
    }
    public static GameFactsHit Monster(int objectId, int variation, out GameFactsMonster m) => Monster(objectId, variation, out m, out _);

    /// <summary>A condition by its number: name, Korean text frame, unit. false = no such number in the data.</summary>
    public static bool Condition(int conditionId, out GameFactsCondition c) => T().conditions.TryGetValue(conditionId, out c);

    /// <summary>
    /// What standing on a tile of this kind and set does (the game's TileType / Tileset numbers). true = the data knows
    /// this tile (effects may be empty: nothing happens); false = it does not (effects is empty, which then says nothing).
    /// </summary>
    public static bool StepEffects(int tileType, int tileset, out IReadOnlyList<GameFactsStepEffect> effects)
    {
        bool ok = T().tiles.TryGetValue(Key(tileType, tileset), out var l);
        effects = ok ? l : NoEffects;
        return ok;
    }

    /// <summary>An object's Korean name by number and variation (the dump's, exact match). false = the dump has no name for it.</summary>
    public static bool Name(int objectId, int variation, out string ko) => T().names.TryGetValue(Key(objectId, variation), out ko);

    // ---- the payload: lines of tab-separated fields, an empty field = no value (Tools/game-facts/model.mjs encode) ----

    /// <summary>For tests: unpacks a payload apart from the shared tables; returns the error (null = read) and the record count.</summary>
    internal static string TryLoad(string packed, out int monsters)
    {
        var t = Load(packed);
        monsters = t.monsters.Count;
        return t.error;
    }

    /// <summary>For tests: one record of a payload unpacked apart from the shared tables (null = not there or not read).</summary>
    internal static GameFactsMonster TryLoadMonster(string packed, int objectId, int variation)
    {
        return Load(packed).monsters.TryGetValue(Key(objectId, variation), out var m) ? m : null;
    }

    static Tables Load(string packed)
    {
        var t = new Tables();
        try
        {
            string text;
            using (var bytes = new MemoryStream(Convert.FromBase64String(packed)))
            using (var zip = new GZipStream(bytes, CompressionMode.Decompress))
            using (var reader = new StreamReader(zip, Encoding.UTF8))
                text = reader.ReadToEnd();
            Parse(text, t);
        }
        catch (Exception ex)
        {
            var empty = new Tables();
            empty.error = ex.GetType().Name + ": " + ex.Message;
            return empty;
        }
        return t;
    }

    static string S(string[] f, int i) => i < f.Length ? f[i] : "";
    static string SN(string[] f, int i) { string s = S(f, i); return s.Length == 0 ? null : s; }
    static int I(string[] f, int i) => int.Parse(S(f, i), NumberStyles.Integer, CultureInfo.InvariantCulture);
    static int? IN(string[] f, int i) { string s = S(f, i); return s.Length == 0 ? (int?)null : (int)Math.Round(double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture)); }
    static float? FN(string[] f, int i) { string s = S(f, i); return s.Length == 0 ? (float?)null : float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture); }
    static bool? BN(string[] f, int i) { string s = S(f, i); return s.Length == 0 ? (bool?)null : s == "1"; }

    static GameFactsDifficulty Difficulty(string code)
    {
        switch (code)
        {
            case "S": return GameFactsDifficulty.Scaled;
            case "F": return GameFactsDifficulty.Fixed;
            case "E": return GameFactsDifficulty.EnemyDoubled;
            default: return GameFactsDifficulty.Unknown;
        }
    }

    static GameFactsUnit Unit(string code)
    {
        switch (code)
        {
            case "S": return GameFactsUnit.AsShown;
            case "M": return GameFactsUnit.Permille;
            case "P": return GameFactsUnit.Percent;
            case "T": return GameFactsUnit.TenthPerSec;
            case "F": return GameFactsUnit.Flat;
            case "B": return GameFactsUnit.Flag;
            case "D": return GameFactsUnit.ShownDiv10;
            default: return GameFactsUnit.Unknown;
        }
    }

    static void Parse(string text, Tables t)
    {
        GameFactsMonster m = null;
        GameFactsAttack lastAttack = null;
        List<GameFactsStepEffect> tile = null;
        int start = 0, lines = 0;
        bool ended = false;
        while (start < text.Length)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            string line = text.Substring(start, end - start);
            start = end + 1;
            if (line.Length == 0) continue;
            if (ended) throw new FormatException("game facts payload: lines after the end line");
            string[] f = line.Split('\t');
            if (lines == 0 && f[0] != "#") throw new FormatException("game facts payload: no header line");
            switch (f[0])
            {
                case "#":
                    if (S(f, 1) != "3") throw new FormatException("game facts payload version " + S(f, 1));
                    t.inputHash = S(f, 2);
                    break;
                case "$":
                    if (I(f, 1) != lines) throw new FormatException("game facts payload: " + lines + " lines, the end line says " + S(f, 1));
                    ended = true;
                    break;
                case "N":
                    t.names[Key(I(f, 1), I(f, 2))] = S(f, 3);
                    break;
                case "C":
                    {
                        var c = new GameFactsCondition { id = I(f, 1), unit = Unit(S(f, 2)), showsDecimal = S(f, 3) == "1", name = S(f, 4), ko = SN(f, 5) };
                        t.conditions[c.id] = c;
                        break;
                    }
                case "T":
                    tile = new List<GameFactsStepEffect>();
                    t.tiles[Key(I(f, 1), I(f, 2))] = tile;
                    break;
                case "E":
                    {
                        string unless = S(f, 5);
                        tile.Add(new GameFactsStepEffect
                        {
                            conditionId = I(f, 1), conditionName = S(f, 2), value = FN(f, 3), durationSec = FN(f, 4),
                            unlessHas = unless.Length == 0 ? new string[0] : unless.Split('|'), exclude = S(f, 6), note = S(f, 7),
                        });
                        break;
                    }
                case "D":
                    t.duplicates[Key(I(f, 1), I(f, 2))] = I(f, 3);
                    break;
                case "M":
                    m = new GameFactsMonster
                    {
                        objectId = I(f, 1), variation = I(f, 2), dumpType = S(f, 3),
                        isEnemy = BN(f, 4), isFlying = BN(f, 5), isBoss = BN(f, 6),
                        immuneToPushBack = BN(f, 7), immuneToRangedDamage = BN(f, 8), cantBeAttackedByNonPlayers = BN(f, 9), nonHittable = BN(f, 10),
                        immuneToDamageDefault = SN(f, 11),
                        walkTilesPerSec = FN(f, 12), wanderTilesPerSec = FN(f, 13), chaseTilesPerSec = FN(f, 14), chaseStartDistance = FN(f, 15),
                        chaseNeverGivesUp = BN(f, 16), chaseGiveUpMinSec = FN(f, 17), chaseGiveUpMaxSec = FN(f, 18), chaseDisabled = BN(f, 19),
                        maxDamagePerHit = IN(f, 21),
                    };
                    {
                        bool? capKnown = BN(f, 20);
                        m.hasDamageCap = capKnown == true ? m.maxDamagePerHit.HasValue : (bool?)null;
                    }
                    lastAttack = null;
                    t.monsters[Key(m.objectId, m.variation)] = m;
                    break;
                case "A":
                    lastAttack = new GameFactsAttack
                    {
                        kind = S(f, 1), damage = IN(f, 2), damageRule = S(f, 3), tell = FN(f, 4), active = FN(f, 5), hitAt = FN(f, 6), end = FN(f, 7),
                        cooldownMin = FN(f, 8), cooldownMax = FN(f, 9), rangeMin = FN(f, 10), rangeMax = FN(f, 11), rangeUnlimited = BN(f, 12),
                        hitRadius = FN(f, 13), hits = IN(f, 14), projectileId = IN(f, 15), projectileVariation = IN(f, 16), disabled = BN(f, 17),
                        runtimeMayDiffer = S(f, 18) == "1", difficulty = Difficulty(S(f, 19)),
                    };
                    m.attacks.Add(lastAttack);
                    break;
                case "H":
                    lastAttack.chargeSpeedMultiplier = FN(f, 1); lastAttack.chargeCollideSec = FN(f, 2);
                    lastAttack.chargeVulnerableSec = FN(f, 3); lastAttack.chargeEndAttackSec = FN(f, 4);
                    break;
                case "J":
                    lastAttack.hasProjectile = true;
                    lastAttack.projectileTilesPerSec = FN(f, 1); lastAttack.projectileSpeedVaries = S(f, 2) == "1";
                    lastAttack.projectileLifetimeSec = FN(f, 3); lastAttack.projectileHitRadius = FN(f, 4); lastAttack.projectileHoming = BN(f, 5);
                    break;
                case "P":
                    m.patternDamages.Add(new GameFactsPatternDamage { pattern = S(f, 1), damage = IN(f, 2), disabled = BN(f, 3), runtimeMayDiffer = S(f, 4) == "1", difficulty = Difficulty(S(f, 5)) });
                    break;
                case "O":
                    m.mortar = new GameFactsMortar
                    {
                        damage = IN(f, 1), impactAfterLaunchSec = FN(f, 2), impactRadius = FN(f, 3), cooldownMin = FN(f, 4), cooldownMax = FN(f, 5), tell = FN(f, 6),
                        shotsMin = IN(f, 7), shotsMax = IN(f, 8), targetDistanceMin = FN(f, 9), targetDistanceMax = FN(f, 10),
                        projectileId = IN(f, 11), projectileVariation = IN(f, 12), onlyWhenHealthRatioAtMost = FN(f, 13),
                        runtimeMayDiffer = S(f, 14) == "1", difficulty = Difficulty(S(f, 15)),
                    };
                    break;
                case "X":
                    m.explosions.Add(new GameFactsExplosion
                    {
                        source = S(f, 1), damage = IN(f, 2), radius = FN(f, 3), delaySec = FN(f, 4), fuseSec = FN(f, 5), triggerWithin = FN(f, 6), explodeOnDeath = BN(f, 7),
                        runtimeMayDiffer = S(f, 8) == "1", difficulty = Difficulty(S(f, 9)),
                    });
                    break;
                case "G":
                    m.enrage = new GameFactsEnrage { enterAtHealthRatio = FN(f, 1), leaveAtHealthRatio = FN(f, 2), stateSec = FN(f, 3) };
                    break;
                case "F":
                    m.phase = new GameFactsPhase { phase1AtHealthRatio = FN(f, 1), transitionSec = FN(f, 2), invulnerableSec = FN(f, 3) };
                    break;
                default:
                    throw new FormatException("game facts payload line " + f[0]);
            }
            lines++;
        }
        if (!ended) throw new FormatException("game facts payload: no end line (cut or empty)");
    }
}
