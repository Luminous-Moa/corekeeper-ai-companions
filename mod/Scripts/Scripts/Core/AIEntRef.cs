// The Core value of a game entity (scene replay 설계 3판 2.6): Unity.Entities.Entity is (Index, Version); Core keeps
// those two numbers so facts, scenes and the replay tool never need the ECS assembly. The game side turns it back into
// an Entity in one place (AIChoiceFactory).
using System;
using System.Globalization;

public readonly struct EntRef : IEquatable<EntRef>
{
    public readonly int Index, Version;
    public EntRef(int index, int version) { Index = index; Version = version; }
    public static readonly EntRef Null = default;
    public bool IsNull => Index == 0 && Version == 0;
    public bool Equals(EntRef o) => Index == o.Index && Version == o.Version;
    public override bool Equals(object o) => o is EntRef r && Equals(r);
    public override int GetHashCode() => unchecked(Index * 397 ^ Version);
    public static bool operator ==(EntRef a, EntRef b) => a.Equals(b);
    public static bool operator !=(EntRef a, EntRef b) => !a.Equals(b);
    /// <summary>"index:version" ("" for the null entity), the text scenes keep.</summary>
    public override string ToString() => IsNull ? "" : Index.ToString(CultureInfo.InvariantCulture) + ":" + Version.ToString(CultureInfo.InvariantCulture);
    public static EntRef Parse(string s)
    {
        if (string.IsNullOrEmpty(s)) return Null;
        int c = s.IndexOf(':');
        if (c <= 0) throw new FormatException("EntRef: " + s);
        return new EntRef(int.Parse(s.Substring(0, c), CultureInfo.InvariantCulture), int.Parse(s.Substring(c + 1), CultureInfo.InvariantCulture));
    }
}
