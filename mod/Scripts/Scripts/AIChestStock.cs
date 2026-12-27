// AIChestStock — the chest stock of one report, one snapshot: the chests AIBase.KnownChests gives (with basestock.on a base chest
// is the base stock table's, outside the bases this member's memory), each with its base (AIShareBases.IndexAt over the shared
// bases: the nearest, team.base's rule) and its way record (AIChestWay.Of). Every field that says a chest count picks its chests
// from this snapshot by a named scope (Core/AIStockScope.cs):
//   Parts       base:<id> for every shared base (the main base first) and know — team.base's sum and the bridge's body.stock
//   Near        the chests a recipe button at a station (or my hand) draws from — can_do.smelt, the craft block, craft_needed, the plan check
//   TakeIn      the chests a take with that where takes from (AIInventory.ChestWhere) — the plan check's take, the take block words
// The snapshot is made again when the member, the table, this member's chest memory, the way record (or the first record's
// let-go time), the shared base range or the bases change; within one report every field reads the same one.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIChestStock
{
    sealed class Snap
    {
        public string Key = ""; public float Expiry;
        public readonly List<StockChest> Chests = new List<StockChest>();
        public readonly List<AIBase.ChestMem> Mems = new List<AIBase.ChestMem>();   // the same index as Chests
        public readonly List<StockPart> Parts = new List<StockPart>();
    }
    internal sealed class ReportSnap
    {
        public List<StockChest> Chests;
        public List<AIBase.ChestMem> Mems;
        public List<StockPart> Parts;
    }
    static readonly Dictionary<string, Snap> _snaps = new Dictionary<string, Snap>(StringComparer.Ordinal);
    static string Who => AIAgent.Cur?.Name ?? "";

    static Snap Now()
    {
        var bases = AIShare.SharedBases();
        var bk = new System.Text.StringBuilder();
        foreach (var b in bases) bk.Append(b.Id).Append('@').Append(b.X).Append(',').Append(b.Y).Append(';');
        string key = $"{AIBase.ChestVer}|{AIBaseStockReader.State.Ver}|{AIChestWay.Ver}|{AIShare.ChestRolesVer}|{bk}|{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(AIBaseArea.ShareNow ?? (object)"")}";
        string who = Who; float now = Time.realtimeSinceStartup;
        if (_snaps.TryGetValue(who, out var hit) && hit.Key == key && now < hit.Expiry) return hit;
        using (AIFrameProf.S("stock.snap"))
        {
            var s = new Snap { Key = key, Expiry = AIChestWay.EarliestExpiry };
            foreach (var m in AIBase.KnownChests())
            {
                int i = AIShareBases.IndexAt(bases, m.tile.x, m.tile.y);
                var role = AIShare.ChestRoleOf(m.id, m.tile.x, m.tile.y);
                var c = new StockChest { Key = AIPlaces.ObjectId("chest", m.id.ToString(), m.tile.x, m.tile.y), X = m.tile.x, Y = m.tile.y, BaseId = i >= 0 ? bases[i].Id : "",
                    FromTable = m.fromTable, Opened = m.openedUnix != 0, Stale = m.tableStale, Fresh = m.tableFresh, Free = m.free, Slots = m.slots, Role = role, Tag = role.Text, Way = AIChestWay.Of(m.tile) };
                foreach (var kv in m.items) if (kv.Value > 0) c.Items[kv.Key.ToString()] = kv.Value;
                s.Chests.Add(c); s.Mems.Add(m);
            }
            foreach (var b in bases)
            {
                var p = AIStockScope.Part(AIStockScope.BaseKey(b.Id), AIStockScope.BaseLabel(b.Id, b.Main), s.Chests.FindAll(c => c.BaseId == b.Id), true);
                var st = AIBaseStockReader.State.Get(b.Id);
                if (st != null) p.Stale = st.Stale;
                s.Parts.Add(p);
            }
            if (_snaps.Count > 16) _snaps.Clear();
            _snaps[who] = s;
            return s;
        }
    }

    // Collects chest tile coordinates currently in view once per call.
    public static HashSet<int2> VisibleChestTiles(World world, Entity player) => AIInventory.VisibleChestTiles(world, player);

    // Computes the active know scope (base chests, in-view chests, and just-looked chest) without caching.
    public static StockPart BuildKnow(IList<StockChest> chests, HashSet<int2> visibleTiles, bool hasLooked, int2 lookedTile) =>
        AIStockScope.BuildKnow(
            chests,
            visibleTiles == null ? null : (Func<int, int, bool>)((x, y) => visibleTiles.Contains(new int2(x, y))),
            hasLooked ? (Func<int, int, bool>)((x, y) => x == lookedTile.x && y == lookedTile.y) : null);

    // the snapshot's chests (a copy of the list; the chests themselves are shared — read only)
    public static List<StockChest> Chests() => new List<StockChest>(Now().Chests);
    // cached base:<id> scopes for each shared base
    public static List<StockPart> Parts() => new List<StockPart>(Now().Parts);
    public static StockPart Part(string scope) => Now().Parts.Find(p => p.Scope == scope);
    // the base a chest at (x, y) belongs to ("" outside every base) — team.base's rule
    public static string BaseIdAt(int x, int y) { var bases = AIShare.SharedBases(); int i = AIShareBases.IndexAt(bases, x, y); return i >= 0 ? bases[i].Id : ""; }
    // that base's sum part (null outside every base)
    public static StockPart BaseOfTile(int x, int y) { string id = BaseIdAt(x, y); return id == "" ? null : Part(AIStockScope.BaseKey(id)); }

    // The chests a recipe button at tile draws from (within 10 tiles, the 20 nearest): a chest with no way counts
    public static StockPart Near(int2 at, string atKey, AIStockScope.NearKind kind) =>
        AIStockScope.Part(AIStockScope.NearKey(atKey), AIStockScope.NearLabel(kind), AIStockScope.Near(Now().Chests, at.x, at.y), false);
    public static StockCount Near(int2 at, string atKey, AIStockScope.NearKind kind, ObjectID id) => AIStockScope.Count(Near(at, atKey, kind), id.ToString());

    // A near part with what the server shows now of its chests no one read inside, for a recipe button in view (station: the station's
    // entity, Entity.Null: my hand): such a chest beside it is read now (AIBase.View) and counted; one not there stays unseen. The
    // button draws from the chests it shows, so the count and the words of the field match what it will do.
    public static StockPart NearNow(World world, Entity player, Entity station, StockPart part)
    {
        if (part == null || part.Unseen.Count == 0) return part;
        var p = new StockPart { Scope = part.Scope, Label = part.Label, Summed = part.Summed, Items = new Dictionary<string, int>(part.Items, StringComparer.Ordinal),
            In = new List<StockChest>(part.In), Unseen = new List<StockChest>(part.Unseen), NoWay = new List<StockChest>(part.NoWay) };
        foreach (var e in AICraft.CraftChests(world, player, station))
        {
            var v = AIBase.View(world, e, float3.zero); if (v == null) continue;
            var t = AIBody.TileOf(v.pos); int i = p.Unseen.FindIndex(c => c.X == t.x && c.Y == t.y); if (i < 0) continue;
            var c0 = p.Unseen[i]; p.Unseen.RemoveAt(i);
            var c = new StockChest { Key = c0.Key, X = c0.X, Y = c0.Y, BaseId = c0.BaseId, FromTable = c0.FromTable, Opened = true, Fresh = true, Free = v.free, Slots = v.slots, Tag = c0.Tag, Way = c0.Way };
            foreach (var kv in v.items) if (kv.Value > 0) { c.Items[kv.Key.ToString()] = kv.Value; p.Items[kv.Key.ToString()] = (p.Items.TryGetValue(kv.Key.ToString(), out int n) ? n : 0) + kv.Value; }
            p.In.Add(c); p.Summed++;
        }
        return p;
    }

    // Chests a take with this where takes from; omitted where resolves to the active know scope.
    public static StockPart TakeIn(World world, Entity player, string where, ObjectID item, HashSet<int2> visibleTiles = null, long nowUnix = 0)
    {
        var s = Now();
        if (string.IsNullOrEmpty(where) || where == "null")
        {
            var vis = visibleTiles ?? VisibleChestTiles(world, player);
            long unix = nowUnix > 0 ? nowUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool hasLooked = AIBase.JustLooked(unix, out int2 lookedTile);
            return BuildKnow(s.Chests, vis, hasLooked, lookedTile);
        }
        var l = new List<StockChest>();
        for (int i = 0; i < s.Chests.Count; i++) if (AIInventory.ChestWhere(world, player, where, s.Mems[i], item)) l.Add(s.Chests[i]);
        return AIStockScope.Part(AIStockScope.TakeKey(where), AIStockScope.TakeLabel(where), l, true);
    }

    // the snapshot's chest memory of a chest of a part (null: not in the snapshot) — what AIChestWay.Check asks with
    public static AIBase.ChestMem MemAt(int x, int y) { var s = Now(); int i = s.Chests.FindIndex(c => c.X == x && c.Y == y); return i >= 0 ? s.Mems[i] : null; }
    // a chest the share count leaves out of the walking stock (AIShare.ReachStockOf)
    public static bool NoWayAt(int x, int y) => AIChestWay.Of(new int2(x, y)).NoWay;

    // Captures one report snapshot with precomputed visibility, goal-target, just-looked, cached role, boss reward flag, and active know scope.
    internal static ReportSnap SnapForReport(World server, HashSet<int2> visibleTiles, HashSet<int2> targetedTiles, bool hasLooked, int2 lookedTile)
    {
        var s = Now();
        var chests = new List<StockChest>(s.Chests.Count);
        for (int i = 0; i < s.Chests.Count; i++)
        {
            var c0 = s.Chests[i];
            var tile = new int2(c0.X, c0.Y);
            var copy = new StockChest
            {
                Key = c0.Key, X = c0.X, Y = c0.Y, BaseId = c0.BaseId,
                FromTable = c0.FromTable, Opened = c0.Opened, Stale = c0.Stale, Fresh = c0.Fresh,
                Free = c0.Free, Slots = c0.Slots,
                Role = c0.Role, Tag = c0.Tag, Way = c0.Way,
                InView = visibleTiles != null && visibleTiles.Contains(tile),
                JustLooked = hasLooked && c0.X == lookedTile.x && c0.Y == lookedTile.y,
                GoalTargeted = targetedTiles != null && targetedTiles.Contains(tile),
                BossReward = AIBagLedger.HasBossRewardAt(server, c0.X, c0.Y),
                Items = new Dictionary<string, int>(c0.Items, StringComparer.Ordinal),
            };
            chests.Add(copy);
        }
        var parts = new List<StockPart>(s.Parts.Count + 1);
        parts.AddRange(s.Parts);
        parts.Add(BuildKnow(chests, visibleTiles, hasLooked, lookedTile));
        return new ReportSnap
        {
            Chests = chests,
            Mems = new List<AIBase.ChestMem>(s.Mems),
            Parts = parts,
        };
    }
}
