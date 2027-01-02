// AIMapWhy — observed tile block reasons, wall/root tileset encoding, and water-over-ground markers for AITravel.
using System.Collections.Generic;
using System.Text;

public static class AIMapWhy
{
    public const byte Unknown = 0, Object = 1, Critter = 2, Wall = 3, Root = 4, Lava = 5, Water = 6, Pit = 7, Other = 8, Walk = 9, ImmuneWall = 10, SeaWater = 11;
    public const byte MaxCode = SeaWater;
    public const int SeaTileset = 10;
    public const string ImmuneWallReason = "게임 보호(피해 면역) 벽이라 채굴 불가";
    public const int LavaTileset = 3;
    public const char WaterOverGroundChar = '~';
    public const byte UnknownTileset = 255;
    public const int MaxEncodedTileset = 90;
    public const char UnknownTilesetChar = '.';
    const string Letters = "?OCXRLWPG.IS";
    static readonly string TilesetAlphabet = BuildTilesetAlphabet();
    static readonly byte[] TilesetDecodeTable = BuildTilesetDecodeTable(TilesetAlphabet);

    static string BuildTilesetAlphabet()
    {
        var sb = new StringBuilder(MaxEncodedTileset + 1);
        for (int c = 33; c <= 126; c++)
        {
            if (c == '"' || c == '\\' || c == UnknownTilesetChar) continue;
            sb.Append((char)c);
        }
        return sb.ToString();
    }

    static byte[] BuildTilesetDecodeTable(string alphabet)
    {
        var table = new byte[128];
        for (int i = 0; i < table.Length; i++) table[i] = UnknownTileset;
        for (int i = 0; i < alphabet.Length; i++) table[alphabet[i]] = (byte)i;
        return table;
    }

    /// <summary>Classifies why a blocked tile is blocked from the object state and tile layers.</summary>
    public static byte Classify(bool objectThere, bool hasWall, bool hasRoot, bool topWater, int topTileset, bool topPit, bool hasImmune = false, bool isSeaBiome = false)
    {
        if (objectThere) return Object;
        if (hasWall) return hasImmune ? ImmuneWall : Wall;
        if (hasRoot) return Root;
        if (topWater) return topTileset == LavaTileset ? Lava : topTileset == SeaTileset || isSeaBiome ? SeaWater : Water;
        if (topPit) return Pit;
        return Other;
    }

    /// <summary>Returns the file letter for a reason code ('?' when unknown).</summary>
    public static char Letter(byte code) => code < Letters.Length ? Letters[code] : '?';
    /// <summary>Returns the reason code for a file letter (Unknown when unrecognized).</summary>
    public static byte Code(char c) { int i = Letters.IndexOf(c); return i < 0 ? Unknown : (byte)i; }
    /// <summary>Returns true for blocked tile reason codes (Object through Other, ImmuneWall and SeaWater).</summary>
    public static bool IsBlockedReason(byte code) => (code >= Object && code <= Other) || code == ImmuneWall || code == SeaWater;
    public static bool IsWater(byte code) => code == Water || code == SeaWater;
    public static bool IsSeaWater(byte code) => code == SeaWater;
    /// <summary>Returns true for reason codes that carry a remembered tileset (Wall, ImmuneWall, or Root).</summary>
    public static bool HasTileset(byte code) => code == Wall || code == Root || code == ImmuneWall;
    /// <summary>Converts a remembered reason code into its fillable terrain kind, or None.</summary>
    public static FillKind FillKindFromWhy(byte code)
        => IsWater(code) ? FillKind.Water : code == Pit ? FillKind.Pit : code == Lava ? FillKind.Lava : FillKind.None;

    /// <summary>Returns the serialized why character for a tile: '~' for water over ground, '.' for walkable, else the reason letter.</summary>
    public static char WriteChar(bool walk, byte code, bool waterOverGround = false)
        => waterOverGround ? WaterOverGroundChar : walk ? '.' : IsBlockedReason(code) ? Letter(code) : '?';

    /// <summary>Returns true when a per-tile string matches the walk array length and is non-empty.</summary>
    public static bool Usable(string why, int walkCount) => why != null && why.Length == walkCount && walkCount > 0;
    /// <summary>Returns the serialized blocked reason of the i-th tile, or Unknown.</summary>
    public static byte WhyAt(string why, bool[] walk, int i)
    {
        if (walk == null || i < 0 || i >= walk.Length || walk[i] || !Usable(why, walk.Length)) return Unknown;
        byte k = Code(why[i]);
        return IsBlockedReason(k) ? k : Unknown;
    }
    /// <summary>Returns true when the i-th serialized tile is walkable ground covered by unbridged water.</summary>
    public static bool IsWaterOverGroundAt(string why, bool[] walk, int i)
        => walk != null && i >= 0 && i < walk.Length && walk[i] && Usable(why, walk.Length) && why[i] == WaterOverGroundChar;

    /// <summary>Clamps an integer tileset into the encodable range 0..90, or returns UnknownTileset.</summary>
    public static byte ClampTileset(int tileset)
        => tileset >= 0 && tileset <= MaxEncodedTileset ? (byte)tileset : UnknownTileset;
    /// <summary>Encodes tileset 0..90 into one unescaped ASCII character, or '.' for UnknownTileset.</summary>
    public static char EncodeTileset(byte tileset)
        => tileset < TilesetAlphabet.Length ? TilesetAlphabet[tileset] : UnknownTilesetChar;
    /// <summary>Decodes one tileset character back to 0..90, or UnknownTileset.</summary>
    public static byte DecodeTileset(char c)
        => c < TilesetDecodeTable.Length ? TilesetDecodeTable[c] : UnknownTileset;
    /// <summary>Returns the serialized tileset character for a tile ('.' when walkable, non-Wall/Root, or unknown).</summary>
    public static char WriteTilesetChar(bool walk, byte why, byte tileset)
        => walk || !HasTileset(why) ? UnknownTilesetChar : EncodeTileset(tileset);
    /// <summary>Returns the serialized tileset of the i-th tile, or UnknownTileset when missing or inapplicable.</summary>
    public static byte TilesetAt(string mat, bool[] walk, byte why, int i)
    {
        if (walk == null || i < 0 || i >= walk.Length || walk[i] || !HasTileset(why) || !Usable(mat, walk.Length)) return UnknownTileset;
        return DecodeTileset(mat[i]);
    }

    /// <summary>Updates the blocked-reason dictionary for a tile and returns true if the stored reason changed.</summary>
    public static bool Note<T>(Dictionary<T, byte> why, T key, bool walk, byte code)
    {
        if (walk || !IsBlockedReason(code)) return why.Remove(key);
        if (why.TryGetValue(key, out byte old) && old == code) return false;
        why[key] = code;
        return true;
    }

    /// <summary>Updates the wall/root tileset dictionary for a tile and returns true if the stored tileset changed.</summary>
    public static bool NoteTileset<T>(Dictionary<T, byte> tilesets, T key, bool walk, byte why, byte tileset)
    {
        if (walk || !HasTileset(why) || tileset == UnknownTileset || tileset > MaxEncodedTileset) return tilesets.Remove(key);
        if (tilesets.TryGetValue(key, out byte old) && old == tileset) return false;
        tilesets[key] = tileset;
        return true;
    }
}
