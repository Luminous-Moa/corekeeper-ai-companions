// AIBasePlanMoveWatch — the rules of watching a base design move's object before it is struck (the game's AIBaseTidyWatch runs them
// from the world's one look a second). Unity-free: core-tests BASEPLANMOVE (BasePlanMoveTests.Gone.cs).
//   Watched    the moves whose object is watched on its tile: ok · ok_kept · doing check / walk (nothing struck yet)
//   WatchLook  one look at the tile: seen standing on a sure load, then empty on the next two sure looks with no gap → Gone (the watch
//              saw it go); empty after a look that was not sure (not loaded, or the looks further apart than LoadHold.GapMs) → Missed
//              (not seen: the bag counts decide later)
//   Confirm    gone: the counts of its first empty look are the base; no rise since and a near member holding it → its holder
//   GoneCount  the counts at the moment it went: each member's bag (less the same item other moves hold for that member), each main
//              base chest, the host's bag
//   Gain       which count rose since: a member that was in the main base or within NearTiles of the tile when it rose, then a chest,
//              then the host by the same nearness; a rise far away (or a fall) only moves the count it is compared with
using System;
using System.Collections.Generic;

/// <summary>One move's watch: what the looks at its tile saw.</summary>
public sealed class MoveWatch
{
    public bool Seen;          // seen standing on a sure look
    public bool Broken;        // a look after Seen that was not sure (or came later than GapMs after the one before)
    public long LastLookMs;    // the last sure look
    public int Empty;          // empty sure looks in a row while Seen and not Broken
    public bool Gone, Missed;  // Gone: the watch saw it go; Missed: empty after a gap (the watch did not see it go)
    public long GoneMs;
    public GoneCount Early;    // the counts at its first empty look (read by the game then; dropped when it stands again)
    public GoneCount Base;     // the counts it is compared with once gone (the first empty look's, else the ones when it went)
    public string Holder = ""; // a near member holding it when it was found gone with no rise since its first empty look
}

/// <summary>The counts of a move's item: member → bag less the other moves' share (never below 0), main base chest "x,y" → count,
/// the host's bag (-1: not read).</summary>
public sealed class GoneCount
{
    public Dictionary<string, int> Bags = new Dictionary<string, int>(StringComparer.Ordinal);
    public Dictionary<string, int> Chests = new Dictionary<string, int>(StringComparer.Ordinal);
    public int Host = -1;
}

public enum GainAct { None, Member, Chest, Host }

public static partial class AIBasePlanMove
{
    public const int GoneLooks = 2;              // empty sure looks in a row that make it gone
    public const long GapMs = 3000;              // sure looks further apart than this break the watch (the load hold's gap)
    public const int NearTiles = 8;              // a rise counts as a pick-up within this many tiles of the tile (or in the main base)

    /// <summary>The move's object is watched on its tile: nothing struck yet (ok · ok_kept · doing check / walk).</summary>
    public static bool Watched(BasePlanMove m) => m != null && (m.State == BasePlanMove.Ok || m.State == BasePlanMove.OkKept
        || m.State == BasePlanMove.Doing && (m.Phase == "check" || m.Phase == "walk"));

    /// <summary>One look at the tile: loaded (the tile surely loaded now), itemThere (the item standing there, "" none). True when this
    /// look made it Gone. Gone or Missed: the tile is not looked at any more.</summary>
    public static bool WatchLook(MoveWatch w, string item, bool loaded, string itemThere, long nowMs)
    {
        if (w == null || w.Gone || w.Missed) return false;
        if (!loaded) { if (w.Seen) w.Broken = true; return false; }
        if (w.Seen && nowMs - w.LastLookMs > GapMs) w.Broken = true;
        w.LastLookMs = nowMs;
        itemThere = itemThere ?? "";
        if (itemThere == item) { w.Seen = true; w.Broken = false; w.Empty = 0; w.Early = null; return false; }
        if (itemThere != "") { w.Empty = 0; w.Early = null; return false; }
        if (!w.Seen) return false;
        if (w.Broken) { w.Missed = true; return false; }
        if (++w.Empty < GoneLooks) return false;
        w.Gone = true; w.GoneMs = nowMs;
        return true;
    }

    /// <summary>This look was its first empty one (the game reads the counts now into Early).</summary>
    public static bool FirstEmpty(MoveWatch w) => w != null && !w.Gone && !w.Missed && w.Empty == 1 && w.Early == null;

    /// <summary>
    /// Gone made now (now: the counts at this look): the counts of its first empty look are what it is compared with (none read: now's).
    /// No rise since then (a near member's, a chest's, the host's) and a near member holding it (Holds: PickedMin, the other moves'
    /// share left out) → that member is taken as the one that picked it up in the moment before the first empty look (Holder).
    /// </summary>
    public static void Confirm(BasePlanRecord r, BasePlanMove m, MoveWatch w, GoneCount now, IList<MoveHolder> holders, Func<string, bool> near, bool hostNear)
    {
        if (w == null) return;
        w.Base = w.Early ?? now; w.Early = null; w.Holder = "";
        if (w.Base == null || now == null || w.Base == now) { if (now != null) PickHolder(r, m, w, holders); return; }
        var probe = new GoneCount { Host = w.Base.Host };
        foreach (var kv in w.Base.Bags) probe.Bags[kv.Key] = kv.Value;
        foreach (var kv in w.Base.Chests) probe.Chests[kv.Key] = kv.Value;
        if (Gain(probe, now, near, hostNear).act == GainAct.None) PickHolder(r, m, w, holders);
    }
    static void PickHolder(BasePlanRecord r, BasePlanMove m, MoveWatch w, IList<MoveHolder> holders)
    {
        if (holders == null) return;
        foreach (var h in holders) if (h.Near && Holds(r, m, h)) { w.Holder = h.Member; return; }
    }

    /// <summary>The watch saw it go: a rise since (Gain), else its Holder while that member is near and still holds it.</summary>
    public static (GainAct act, string who) SeenGain(BasePlanRecord r, BasePlanMove m, MoveWatch w, GoneCount now, IList<MoveHolder> holders, Func<string, bool> near, bool hostNear)
    {
        var g = Gain(w.Base, now, near, hostNear);
        if (g.act != GainAct.None || string.IsNullOrEmpty(w.Holder) || holders == null) return g;
        foreach (var h in holders) if (h.Member == w.Holder && h.Near && Holds(r, m, h)) return (GainAct.Member, h.Member);
        return g;
    }

    /// <summary>A tile (x, y) within NearTiles of the move's own tile (each axis).</summary>
    public static bool NearTile(BasePlanMove m, float x, float y) => Math.Abs(x - m.EntX) <= NearTiles && Math.Abs(y - m.EntY) <= NearTiles;

    /// <summary>
    /// Which count rose since b (members first, then chests, then the host). near(member): that member is in the main base or within
    /// NearTiles of the tile now; hostNear: the host the same. A member or chest seen for the first time, and the host's first read,
    /// become b's count. A member's or the host's rise while not near, and any fall, become b's count (not a pick-up). A rise found is
    /// left in b (the caller hands the move over, or looks again).
    /// </summary>
    public static (GainAct act, string who) Gain(GoneCount b, GoneCount now, Func<string, bool> near, bool hostNear)
    {
        if (b == null || now == null) return (GainAct.None, "");
        string member = null;
        foreach (var kv in now.Bags)
        {
            if (!b.Bags.TryGetValue(kv.Key, out int was) || kv.Value < was) { b.Bags[kv.Key] = kv.Value; continue; }
            if (kv.Value == was) continue;
            if (near != null && near(kv.Key)) { if (member == null) member = kv.Key; }
            else b.Bags[kv.Key] = kv.Value;
        }
        string chest = null;
        foreach (var kv in now.Chests)
        {
            if (!b.Chests.TryGetValue(kv.Key, out int was) || kv.Value < was) { b.Chests[kv.Key] = kv.Value; continue; }
            if (kv.Value > was && chest == null) chest = kv.Key;
        }
        bool host = false;
        if (now.Host >= 0)
        {
            if (b.Host < 0 || now.Host < b.Host) b.Host = now.Host;
            else if (now.Host > b.Host) { if (hostNear) host = true; else b.Host = now.Host; }
        }
        if (member != null) return (GainAct.Member, member);
        if (chest != null) return (GainAct.Chest, chest);
        return host ? (GainAct.Host, "") : (GainAct.None, "");
    }
}
