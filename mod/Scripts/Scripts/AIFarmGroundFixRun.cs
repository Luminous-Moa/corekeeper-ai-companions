// AIFarmGroundFixRun — the game side of the ground fix: a farm plan fix tile dug with a 1×1 shovel and filled with a block of its target
// ground (the hoe tills it after), and the pits it left filled first by any member in the base. The rules are Core's (AIFarmGroundFix,
// the fix tiles AIFarmBeds'); this reads the tiles, the bags and the chests, presses and keeps the grounds record.
//   Mark       AIFarm.PlanTake: a plan tile in the fix tiles whose ground is not its target yet — FarmPlanTile.Fix, and FixDo when this member
//              can do it now (the switch, in the main base, a 1×1 shovel, a block of the target in its bag or a counted base chest, no open
//              pit in the base, not left out by the book)
//   OfferForScript  the farm script's hoe step: every doable fix tile in view with its block in the bag (the skill), the fetch of a
//              block out of a counted chest (AIFarmFetch), and the walk to the nearest fix tile out of view
//   Owns       Holds a running skill once it has a pit row. When idle, checks the base's open row with Core Turn once a second.
//   GroundFixSkill  new tile: walk to a stand, write the row just before the first shovel press (0.12 s held every 0.55 s;
//              the press limit and 12 s, Core GroundFixDig), the fill (PlaceSkill FillMode + GroundFix), the put back on a failure, a wall
//              that stood mined at once (no pickaxe: the row set to wall); fill only: the first look, then the fill or the wall
//   HostStop   '/ai stop': this member's hold on its row let go
//   ReportPart the farm report's ground fix line
using System;
using System.Collections.Generic;
using Inventory;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIFarmGroundFixRun
{
    const float LookSeconds = 1f, SelfFresh = 3f;
    static GroundFixBook _book = new GroundFixBook();
    static string _bookWorld = ""; static long _judgedUnix = -1;
    static readonly GroundFixWatch _watch = new GroundFixWatch();
    static readonly Dictionary<string, (float at, GroundFixMember m)> _self = new Dictionary<string, (float at, GroundFixMember m)>(StringComparer.Ordinal);
    static readonly Dictionary<string, float> _nextLook = new Dictionary<string, float>(StringComparer.Ordinal);
    static readonly Dictionary<string, (int frame, string why, bool noShovel, List<GroundFixBlock> blocks)> _me = new Dictionary<string, (int frame, string why, bool noShovel, List<GroundFixBlock> blocks)>(StringComparer.Ordinal);
    static int _cropsFrame = -1; static Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)> _crops; static bool _cropsSaid;
    static int _occFrame = -1; static Entity _occWho; static HashSet<int2> _occ;
    static readonly List<string> _notes = new List<string>();   // the report's lines not said yet (water, a block not taken, a pit not filled)
    static readonly Dictionary<string, List<string>> _inFlightByMember = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    static string Me => AIAgent.Cur?.Name ?? "";
    internal static void Log(string s) => AIPlayerSpikeMod.Log("GROUNDFIX " + s);

    /// <summary>The world's book (a new world: a new one); a new farm_plan judgement brings back the tiles left out until it.</summary>
    internal static GroundFixBook Book(BasePlanRecord rec)
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        if (w != _bookWorld) { _bookWorld = w; _book = new GroundFixBook(); _judgedUnix = -1; _notes.Clear(); _inFlightByMember.Clear(); }
        if (rec?.Farm != null && rec.Farm.Unix != _judgedUnix) { if (_judgedUnix >= 0) _book.Judged(); _judgedUnix = rec.Farm.Unix; }
        return _book;
    }

    // ---- reads

    /// <summary>A tile as Core reads it: its ground, walkable, wall, the top (water, lava, pit), ground or bridge under, what is on it.</summary>
    internal static GroundFixTile Read(World server, Entity player, AITileReader tr, int2 t)
    {
        var layers = new List<TileCD>(8); tr.Read(t, out var c, layers);
        var top = c.Top;
        bool ground = top.tileType == TileType.ground || top.tileType == TileType.dugUpGround || top.tileType == TileType.wateredGround;
        bool lava = LavaIn(layers);
        var r = new GroundFixTile
        {
            Ground = ground ? ((Tileset)top.tileset).ToString() : top.tileType == TileType.pit ? GroundUnder(layers) : "",   // a pit top: the ground a fill put under it ("" none)
            Walkable = c.Walkable, Wall = c.HasWall,
            // water or lava in any layer (a pit with lava reads pit on top, the lava a water layer of tileset 3 under it)
            Water = top.tileType == TileType.water || c.HasWater, Lava = lava, Pit = top.tileType == TileType.pit,
            GroundOrBridge = AIPlaceSpot.GroundOrBridge(layers),
            Floor = top.tileType == TileType.floor || top.tileType == TileType.rug || top.tileType == TileType.litFloor, Rail = top.tileType == TileType.rail,
        };
        r.NoDig = ground && AIBasePlan.NoDigTilesets(server, player).Contains(r.Ground);
        foreach (var d in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) }) if (tr.Top(t + d).tileType == TileType.water) { r.NearWater = true; break; }
        try { r.Thing = c.HasRoot || OccupiedNow(server, player).Contains(t); } catch { r.Thing = c.HasRoot; }   // a placed object, a big root
        var crops = CropsNow(server); r.Crop = crops == null || crops.ContainsKey((t.x, t.y));   // a crop entity (the farm zone read's source); not read: taken as one
        r.Player = PlayerOn(server, t);
        return r;
    }

    // the tileset of a ground layer under a pit top ("" none: a dug tile is the pit layer alone)
    static string GroundUnder(List<TileCD> layers) { foreach (var l in layers) if (l.tileType == TileType.ground || l.tileType == TileType.dugUpGround || l.tileType == TileType.wateredGround) return ((Tileset)l.tileset).ToString(); return ""; }
    // a water layer of the lava tileset among the tile's layers (the top may be the pit)
    static bool LavaIn(List<TileCD> layers) { foreach (var l in layers) if (l.tileType == TileType.water && l.tileset == AIFillCross.LavaTileset) return true; return false; }
    /// <summary>Lava on the tile in any layer.</summary>
    internal static bool LavaAt(AITileReader tr, int2 t) { var layers = new List<TileCD>(8); tr.Read(t, out _, layers); return LavaIn(layers); }

    // the crop entities by tile (AIBasePlan.AllCrops) and the placed objects in view (AIObjects.OccupiedInView), read once a frame
    static Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)> CropsNow(World server)
    {
        if (_cropsFrame == Time.frameCount) return _crops;   // null: this frame's read failed
        _cropsFrame = Time.frameCount;
        try { _crops = AIBasePlan.AllCrops(server); }
        catch (Exception e) { _crops = null; if (!_cropsSaid) { _cropsSaid = true; AIPlayerSpikeMod.LogError("groundfix: the crops unread (every tile taken as a crop)", e); } }
        return _crops;
    }
    static HashSet<int2> OccupiedNow(World server, Entity player)
    {
        if (_occ == null || _occFrame != Time.frameCount || _occWho != player) { _occ = AIObjects.OccupiedInView(server, player); _occFrame = Time.frameCount; _occWho = player; }
        return _occ;
    }

    static bool PlayerOn(World server, int2 t)
    {
        var host = AIBody.HostEntity(server);
        if (host != Entity.Null && server.EntityManager.Exists(host) && AIBody.TileOf(AIBody.Pos(server, host)).Equals(t)) return true;
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            var e = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (e != Entity.Null && server.EntityManager.Exists(e) && AIBody.TileOf(AIBody.Pos(server, e)).Equals(t)) return true;
        }
        return false;
    }

    static bool IsGroundItem(ObjectID id) { try { var info = PugDatabase.GetObjectInfo(id, 0); return info != null && info.tileType == TileType.ground; } catch { return false; } }

    /// <summary>The blocks that make ground on a pit (the game's pit flag too) in this member's bag, and (chests) in the counted main base
    /// chests (the take path's: those it can fetch from).</summary>
    internal static List<GroundFixBlock> BlocksOf(World server, Entity player, bool chests)
    {
        var l = new List<GroundFixBlock>();
        foreach (var kv in AIBody.InventoryCounts(server, player))
            if (kv.Value > 0 && AIFillCrossGame.GroundFillOf(kv.Key, out string ts) && AIFillCrossGame.CanGoOnPit(kv.Key)) l.Add(new GroundFixBlock(kv.Key.ToString(), ts, IsGroundItem(kv.Key), false, kv.Value));
        if (!chests) return l;
        foreach (var c in AIBase.KnownChests())
        {
            if (!AIFarmSeedFetch.CountedReachable(c)) continue;
            foreach (var kv in c.items)
                if (kv.Value > 0 && AIFillCrossGame.GroundFillOf(kv.Key, out string ts) && AIFillCrossGame.CanGoOnPit(kv.Key)) l.Add(new GroundFixBlock(kv.Key.ToString(), ts, IsGroundItem(kv.Key), true, kv.Value));
        }
        return l;
    }

    // Reads digging damage from a shovel's equipped conditions, falling back to the shovel name table.
    internal static int ShovelDamage(World server, ObjectID id, int variation)
    {
        try
        {
            if (server != null && server.IsCreated && id != ObjectID.None)
            {
                var em = server.EntityManager;
                var prefab = AIInventory.Prefab(server, new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, variation = variation, amount = 1 } });
                if (prefab != Entity.Null && em.Exists(prefab))
                {
                    int sum = 0;
                    var lv = AIGameData.LevelEntity(em, prefab, variation, out _);
                    if (lv != Entity.Null && em.Exists(lv) && em.HasBuffer<GivesConditionsWhenEquippedBuffer>(lv))
                        sum = SumDiggingIncrease(em.GetBuffer<GivesConditionsWhenEquippedBuffer>(lv, true));
                    if (sum <= 0 && em.HasBuffer<GivesConditionsWhenEquippedBuffer>(prefab))
                        sum = SumDiggingIncrease(em.GetBuffer<GivesConditionsWhenEquippedBuffer>(prefab, true));
                    if (sum > 0) return sum;
                }
            }
        }
        catch { }
        return AIFarmGroundFix.ShovelDamageByName(id.ToString());
    }

    static int SumDiggingIncrease(DynamicBuffer<GivesConditionsWhenEquippedBuffer> b)
    {
        int sum = 0;
        for (int i = 0; i < b.Length; i++)
            if (b[i].equipmentCondition.id == ConditionID.DiggingIncrease) sum += b[i].equipmentCondition.value;
        return sum;
    }

    /// <summary>Best non-broken shovel in the main bag: prefers highest digging damage, then hotbar slot (all sizes allowed; GroundFixSkill scales to 1×1).</summary>
    internal static bool Shovel(World server, Entity player, out ObjectID id, out int damage, out int slot)
    {
        id = ObjectID.None; damage = 0; slot = -1;
        bool found = false;
        for (int i = AIInventory.MainStart(server, player); i < AIInventory.MainEnd(server, player); i++)
        {
            if (!AIInventory.Read(server, player, i, out var x) || x.objectID == ObjectID.None) continue;
            if (!AIToolFacts.OfKind(x.objectID, x.variation, ToolKind.Shovel) || PlayerController.ItemIsBroken(x.objectData)) continue;
            int dmg = ShovelDamage(server, x.objectID, x.variation);
            if (!found || dmg > damage || (dmg == damage && i < 10 && slot >= 10))
            {
                found = true;
                id = x.objectID;
                damage = dmg;
                slot = i;
            }
        }
        return found;
    }

    // Only a blocked step needs recipes and related items. Chest memories have no durability.
    internal static string ShovelFact(World server, Entity player, bool details, out List<string> related)
    {
        related = null;
        if (server == null || !server.IsCreated || player == Entity.Null || !server.EntityManager.Exists(player)) return "";
        try
        {
            if (Shovel(server, player, out _, out _, out _)) return "";

            var chest = new GroundFixChestShovel();
            foreach (var c in AIBase.KnownChests())
            {
                if (!AIFarmSeedFetch.Counted(c)) continue;
                bool noPath = !AIFarmSeedFetch.CountedReachable(c);
                foreach (var kv in c.items)
                {
                    if (kv.Value <= 0 || !AIToolFacts.OfKind(kv.Key, 0, ToolKind.Shovel)) continue;
                    chest.Consider(kv.Key.ToString(), ShovelDamage(server, kv.Key, 0), noPath);
                }
            }
            var peers = new List<string>();
            var items = details ? new List<string>() : null;
            if (chest.Id == null || chest.NoPath)
            {
                foreach (var a in AIAgent.All)
                {
                    if (!AIPlayerSpikeMod.IsJoined(a)) continue;
                    var peer = AIPlayerSpikeMod.ServerPlayerOf(a);
                    if (peer == player || peer == Entity.Null || !server.EntityManager.Exists(peer)) continue;
                    if (!Shovel(server, peer, out var id, out _, out _)) continue;
                    peers.Add(a.Name);
                    items?.Add(id.ToString());
                }
            }

            if (details && chest.Id == null && peers.Count == 0)
            {
                // Missing includes the broken shovel and its repair facts.
                string extra = AIToolFacts.Missing(server, player, ToolKind.Shovel, out related, head: false);
                if (extra != "") return AIFarmGroundFix.ShovelFact(chest, peers, null) + " — " + extra;
            }
            string broken = AIToolFacts.Broken(server, player, ToolKind.Shovel, out _);
            if (items != null)
            {
                if (chest.Id != null) items.Add(chest.Id);
                items.Add(broken);
                related = AIStepResult.CleanRelatedItems(items);
            }
            return AIFarmGroundFix.ShovelFact(chest, peers, broken);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("groundfix: shovel facts unavailable", e);
            related = null;
            return "";
        }
    }

    // this member's conditions for a new tile and its blocks, read once a frame
    static (string why, bool noShovel, List<GroundFixBlock> blocks) MeNow(World server, Entity player, BasePlanRecord rec)
    {
        if (_me.TryGetValue(Me, out var v) && v.frame == Time.frameCount) return (v.why, v.noShovel, v.blocks);
        bool inBase = AIBasePlanPlace.InMain(AIBody.TileOf(AIBody.Pos(server, player)));
        string why = AIFarmGroundFix.MemberWhy(AIBasePlan.GroundOn, inBase, Shovel(server, player, out _, out _, out _), rec?.Grounds, out bool noShovel);
        var blocks = why == "" ? BlocksOf(server, player, true) : new List<GroundFixBlock>();
        _me[Me] = (Time.frameCount, why, noShovel, blocks);
        return (why, noShovel, blocks);
    }

    // ---- the plan view, the hoe step

    /// <summary>AIFarm.PlanTake: ft.Fix — a fix tile whose ground is not its target yet (no crop seen on it); ft.FixDo — this member can do it now.</summary>
    internal static void Mark(World server, Entity player, BasePlanFarm farm, int2 t, AITileReader tr, ref FarmPlanTile ft)
    {
        ft.Fix = false; ft.FixDo = false; ft.FixNoShovel = false;
        try
        {
            if (farm == null || farm.Fixes.Count == 0 || ft.Crop) return;
            int i = farm.Fixes.FindIndex(f => f.X == t.x && f.Y == t.y);
            if (i < 0) return;
            if (!ft.InView) { var crops = CropsNow(server); if (crops == null || crops.ContainsKey((t.x, t.y))) return; }
            var top = tr.Top(t);
            bool ground = top.tileType == TileType.ground || top.tileType == TileType.dugUpGround || top.tileType == TileType.wateredGround;
            if (ground && ((Tileset)top.tileset).ToString() == farm.Fixes[i].To) return;
            ft.Fix = true;
            var rec = AIBasePlan.WidenRecord();
            var me = MeNow(server, player, rec);
            var book = Book(rec);
            long unix = AIBasePlan.Unix;
            ft.FixDo = AIFarmGroundFix.Doable(new GroundFixCell(t.x, t.y, farm.Fixes[i].To), me.why, me.blocks, book, unix);
            // in view: the tile itself too (crop, near water, something on it …) — the one place 'can I do it now' is decided; Offer reads it
            string tileWhy = "";
            if (ft.FixDo && ft.InView)
            {
                tileWhy = AIFarmGroundFix.TileWhy(Read(server, player, tr, t), farm.Fixes[i].To);
                if (tileWhy != "") ft.FixDo = false;
            }
            bool hostStopped = ft.FixDo && book.StoppedBy(Me, t.x, t.y, unix);   // the host stopped me at this tile lately (HostStopSeconds)
            if (hostStopped) ft.FixDo = false;
            if (!ft.FixDo)
            {
                if (me.why != "") { ft.FixWhy = me.why; ft.FixNoShovel = me.noShovel; }
                else if (!AIFarmGroundFix.HasBlock(me.blocks, farm.Fixes[i].To)) ft.FixWhy = $"바닥 블록 없음({farm.Fixes[i].To})";
                else if (book.Out(t.x, t.y, unix)) ft.FixWhy = book.Skipped(t.x, t.y) ? "바닥 고르기 건너뜀(단단함·반복 실패)" : "바닥 고르기 일시 보류";
                else if (tileWhy != "") ft.FixWhy = tileWhy;
                else if (hostStopped) ft.FixWhy = "호스트 중단으로 일시 보류";
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("groundfix: the fix tile read failed (not a fix tile now)", e); ft.Fix = false; ft.FixDo = false; }
    }

    static AICandidate MakeFixCandidate(FarmBedFix f)
        => new AICandidate { kind = "groundfix", key = $"groundfix:{f.X},{f.Y}", tile = new int2(f.X, f.Y) };

    internal sealed class ScriptOffer
    {
        public AICandidate Candidate;
        public FarmFetchOffer FetchOffer;
        public bool IsWalkOut;
        public int2 WalkTile;
    }

    // Script-path ground-fix offer: does not pre-block on Hoe or exhausted RoomOut,
    // supplies all doable bag fixes, chest block fetches (via AIFarmFetch), and out-of-view walk target.
    // Propagates exceptions to FarmScriptLoad so box.LoadFailed is recorded cleanly.
    internal static void OfferForScript(World server, Entity player, AIObservation o, FarmPlanView plan, string curKey, List<ScriptOffer> offers, out bool anyRunning, out bool budgetExhausted)
    {
        anyRunning = false;
        budgetExhausted = false;
        if (plan == null || plan.GroundTodo == 0) return;
        var rec = AIBasePlan.WidenRecord();
        var farm = rec?.Farm;
        if (farm == null) return;
        var book = Book(rec); long unix = AIBasePlan.Unix;
        var blocks = MeNow(server, player, rec).blocks;
        var needByTileset = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenNeed = new HashSet<(int, int)>();
        foreach (var f in farm.Fixes)
        {
            if (!plan.GroundHere.Contains((f.X, f.Y)) && !plan.GroundOut.Contains((f.X, f.Y))) continue;
            if (!seenNeed.Add((f.X, f.Y))) continue;
            string ts = f.To ?? "";
            needByTileset.TryGetValue(ts, out int curNeed);
            needByTileset[ts] = curNeed + 1;
        }
        var bagByTileset = new Dictionary<string, int>(StringComparer.Ordinal);
        if (blocks != null)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                if (b.InChest || b.N <= 0 || string.IsNullOrEmpty(b.Tileset)) continue;
                bagByTileset.TryGetValue(b.Tileset, out int curBag);
                bagByTileset[b.Tileset] = curBag + b.N;
            }
        }
        var handledFix = new HashSet<(int, int)>();
        var fetchByTileset = new Dictionary<string, (bool ok, bool run, bool bud, bool bagFull)>(StringComparer.Ordinal);
        foreach (var f in farm.Fixes)
        {
            bool here = plan.GroundHere.Contains((f.X, f.Y));
            bool outTile = !here && plan.GroundOut.Contains((f.X, f.Y));
            if (!here && !outTile) continue;
            if (!handledFix.Add((f.X, f.Y))) continue;
            string ts = f.To ?? "";
            if (bagByTileset.TryGetValue(ts, out int bagCount) && bagCount > 0)
            {
                if (here) offers.Add(new ScriptOffer { Candidate = MakeFixCandidate(f) });
                continue;
            }
            bool ok, run, bud, bagFull;
            if (fetchByTileset.TryGetValue(ts, out var cached))
            {
                ok = cached.ok;
                run = cached.run;
                bud = cached.bud;
                bagFull = cached.bagFull;
            }
            else
            {
                var t = new int2(f.X, f.Y);
                int wantCount = needByTileset.TryGetValue(ts, out int needN) && needN > 0 ? needN : 1;
                ok = AIFarmFetch.GroundFixBlockCandidate(server, player, o, curKey, t, ts, blocks, out var fetchOffer, out run, out bud, out bagFull, needCount: wantCount);
                fetchByTileset[ts] = (ok, run, bud, bagFull);
                if (run) anyRunning = true;
                if (bud) budgetExhausted = true;
                if (ok) offers.Add(new ScriptOffer { Candidate = fetchOffer.Candidate, FetchOffer = fetchOffer });
            }
            if (ok) continue;
            if (run || bud) continue;
            if (bagFull)
            {
                book.Ban(f.X, f.Y, unix);
                if (book.SayOnce($"bagfull|{ts}")) Note($"바닥 고르기: 가방이 꽉 차 {ts} 바닥 블록을 꺼내지 못함(칸 ({f.X},{f.Y}) 등)");
            }
            else
            {
                book.Ban(f.X, f.Y, unix);
            }
        }
        if (plan.GroundOut.Count > 0)
        {
            int2 walkTo = default; float nd = float.MaxValue;
            foreach (var g in plan.GroundOut)
            {
                float d = math.distance(o.pos.xz, new float2(g.x, g.y));
                if (d < nd) { nd = d; walkTo = new int2(g.x, g.y); }
            }
            offers.Add(new ScriptOffer { IsWalkOut = true, WalkTile = walkTo });
        }
    }

    /// <summary>AIActions' "groundfix": the skill of the candidate's tile.</summary>
    internal static AISkill Make(AICandidate c) => new GroundFixSkill(c.tile, false);

    // ---- the pits left (4A)

    /// <summary>Holds a pit through goal changes. The farm script controls a new tile until the first shovel press.</summary>
    public static bool Owns(World server, Entity player, float now)
    {
        try
        {
            var cur = AIBody.Current;
            var curGf = cur as GroundFixSkill;
            bool running = cur != null && cur.Status == SkillStatus.Running;
            bool fixing = running && curGf != null;
            bool mine = fixing && curGf.HoldsPit;
            var rec = AIBasePlan.MoveRecordAny();
            var em = server.EntityManager;
            int hp = em.Exists(player) && em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 1;
            float3 pos = AIBody.Pos(server, player);
            var m = new GroundFixMember
            {
                Name = Me, InBase = AIBasePlanPlace.InMain(AIBody.TileOf(pos)), Down = hp <= 0, Combat = AIBrain.InCombatNow || AIBrain.CombatModeOn,
                Danger = AIBaseTidyRun.Danger(server, player, now), Host = AIBaseWidenRun.HostWork(), HostFarm = AIBrain.Goal != null && AIBrain.Goal.kind == GoalKind.Farm,
                Busy = running && !mine, Running = mine, NewTile = mine && !curGf.IsFillOnly,
                X = pos.x, Y = pos.z,
            };
            // The body can write the pit row before the next member sees this snapshot.
            m.OffFor = _watch.Seen(Me, fixing, now);
            long unix = AIBasePlan.Unix;
            var book = rec == null ? null : Book(rec);
            // the rows a member may take now: open, not left out on the tile (a new tile's 3 min) — every member's look and Turn read the same
            var rows = rec == null ? new List<BasePlanGround>() : rec.Grounds.FindAll(g => !book.Out(g.X, g.Y, unix));
            var open = AIFarmGroundFix.OpenRow(rows);
            bool lava = false;
            if (open != null || mine)
            {
                m.Pick = AIBaseWidenRun.PickNow(server, player, now) > AIMiningData.Bare;
                lava = open != null && LavaAt(new AITileReader(server), new int2(open.X, open.Y));
                m.BagBlock = BlocksOf(server, player, false).Exists(b => !lava || Enum.TryParse(b.Name, out ObjectID bid) && AIFillCrossGame.CanGoOnLava(bid));   // a block for that pit's kind
                m.Off = open != null && (book.StoppedBy(Me, open.X, open.Y, unix) || book.MemberOut(Me, open.X, open.Y, unix));   // the host stopped me there lately, or my fill of it failed lately
            }
            _self[Me] = (now, m);
            if (mine)
            {
                if (!AIFarmGroundFix.LetGo(m)) return true;
                Log($"{Me} let go ({(m.Down ? "down" : m.Combat ? "combat" : (!m.NewTile && m.Danger) ? "danger" : "host work")}) — the row kept");
                AIBody.Stop(server, player, now, "밭 바닥 고르기 잠시 멈춤 — 끝나면 이어 감");
                return false;
            }
            if (open == null || running) return false;
            if (_nextLook.TryGetValue(Me, out float at) && now < at) return false;
            _nextLook[Me] = now + LookSeconds;
            var members = Members(now);
            var row = AIFarmGroundFix.Turn(rows, Me, members, 0, unix);
            if (row == null)
            {
                bool anyBlock = members.Exists(x => x.BagBlock && x.InWorld && x.InBase);
                if (!anyBlock && open.State == AIFarmGroundFix.Pit && !book.NoBlockWaits(unix) && book.NoBlock(unix)) AIBaseTidyRun.Tell(lava ? AIFarmGroundFix.LavaNoBlockText(open.X, open.Y) : AIFarmGroundFix.NoBlockText());
                else if (anyBlock) book.BlocksSeen();
                return false;
            }
            var s = new GroundFixSkill(new int2(row.X, row.Y), true);
            AIBody.StartSkill(server, player, s, now);
            if (AIBody.Current == s && s.Status == SkillStatus.Running) { Log($"{Me} takes the pit ({row.X},{row.Y}) {row.State}"); return true; }
            if (s.Status != SkillStatus.Failed || s.End == SkillEnd.TargetGone) { Log($"{Me} ({row.X},{row.Y}): {s.Reason} — closed at the first look"); return false; }   // done or water: the row closed, no failure
            // this member leaves it (longer each time the same why); others may take it. The skill's Cleanup notes the failure on a kept row
            // first — then its seconds left are read, else it is noted here
            long secs = book.MemberLeft(Me, row.X, row.Y, unix);
            if (secs == 0) secs = book.MemberFailed(Me, row.X, row.Y, unix, s.Reason);
            Log($"{Me} could not start the fill of ({row.X},{row.Y}): {s.Reason} — not mine for {secs} s");
            if (book.SayOnce($"nofill|{row.X}|{row.Y}|{AIFarmGroundFix.WhyKey(s.Reason)}")) Note($"바닥 고르기 구덩이 ({row.X},{row.Y}): {s.Reason}");
            return false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("groundfix: hook failed (the brain goes on)", e); return false; }
    }

    // the members as the pit fill sees them: each one's own look of the last 3 s (older: busy)
    static List<GroundFixMember> Members(float now)
    {
        var l = new List<GroundFixMember>();
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) { l.Add(new GroundFixMember { Name = a.Name, InWorld = false }); continue; }
            if (_self.TryGetValue(a.Name, out var s) && now - s.at <= SelfFresh) l.Add(s.m);
            else l.Add(new GroundFixMember { Name = a.Name, Busy = true, Running = true });
        }
        return l;
    }

    /// <summary>'/ai baseplan groundpit x y tileset' (testcmds.on): a grounds row on a tile that is a pit now — state pit, was the pit's tileset
    /// as read (else Dirt), to, no owner, the unix now — for the pit fill to take. "" written; else why not (not a pit, an open row already,
    /// a tileset not known).</summary>
    internal static string TestPit(World server, BasePlanRecord rec, int x, int y, string to, long unix)
    {
        if (rec == null) return "기지 설계 기록 없음";
        if (!Enum.TryParse(to ?? "", out Tileset toSet) || !Enum.IsDefined(typeof(Tileset), toSet)) return $"모르는 바닥 '{to}'";
        var open = AIFarmGroundFix.OpenRow(rec.Grounds);
        if (open != null) return $"이미 열린 구덩이 기록이 있음 ({open.X},{open.Y}) {open.State}";
        var top = new AITileReader(server).Top(new int2(x, y));
        if (top.tileType != TileType.pit) return $"({x},{y})는 pit이 아님({top.tileType})";
        string was = ((Tileset)top.tileset).ToString();
        rec.Grounds.Add(AIFarmGroundFix.NewPit(x, y, string.IsNullOrEmpty(was) ? "Dirt" : was, "", unix, to));
        return "";
    }

    /// <summary>AIBody's '/ai stop': this member's hold on its row let go (the row stays open for any member).</summary>
    public static void HostStop()
    {
        try
        {
            var rec = AIBasePlan.MoveRecordAny();
            var row = rec == null ? null : AIFarmGroundFix.OpenRow(rec.Grounds);
            if (!AIFarmGroundFix.Release(row, Me)) return;
            Book(rec).HostStopped(Me, row.X, row.Y, AIBasePlan.Unix);   // not taken by this member again for HostStopSeconds (another member may)
            AIBasePlan.WidenChanged($"GROUNDFIX ({row.X},{row.Y}): {Me} let go by the host (/ai stop) — the row stays open, not this member's for {AIFarmGroundFix.HostStopSeconds} s");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("groundfix: stop failed", e); }
    }

    /// <summary>The plant step's seed ground words: the farm plan's fix tiles still to turn to one of these grounds (0 with the ground fix
    /// off). Words only — the plan view's seed count is not read or changed.</summary>
    internal static int FixesLeftTo(IList<string> grounds)
    {
        try
        {
            if (grounds == null || !AIBasePlan.GroundOn) return 0;
            int n = 0;
            foreach (var f in AIBasePlan.FixesLeft(AIBasePlan.WidenRecord())) if (grounds.Contains(f.To)) n++;
            return n;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("groundfix: the fix tiles left unread", e); return 0; }
    }

    /// <summary>A line for the farm report, said once there (a pit with water, a block not taken, a pit not filled).</summary>
    internal static void Note(string line) { if (!string.IsNullOrEmpty(line)) { _notes.Add(line); Log(line); } }

    /// <summary>The notes not said yet (water, a block not taken, a pit not filled), taken for one member's in-flight report.</summary>
    internal static List<string> TakeNotes(string meId)
    {
        string key = meId ?? "";
        if (_inFlightByMember.TryGetValue(key, out var prev) && prev.Count > 0)
        {
            _notes.InsertRange(0, prev);
            _inFlightByMember.Remove(key);
        }
        var n = new List<string>(_notes);
        _notes.Clear();
        if (n.Count > 0) _inFlightByMember[key] = new List<string>(n);
        return n;
    }

    internal static void NotesSettled(string meId, bool taken)
    {
        string key = meId ?? "";
        if (!_inFlightByMember.TryGetValue(key, out var held)) return;
        _inFlightByMember.Remove(key);
        if (!taken && held.Count > 0) _notes.InsertRange(0, held);
    }

    /// <summary>The farm report's ground fix part (" · …" after the plan's line; "" none): the fix tiles left, the crops cut for blocks, a
    /// the notes (TakeNotes; null none).</summary>
    internal static string ReportPart(BasePlanRecord rec, List<string> notes, World server, Entity player)
    {
        try
        {
            if (rec?.Farm == null) return "";
            var left = AIBasePlan.FixesLeft(rec);
            var targets = new List<string>();
            foreach (var f in left) if (!targets.Contains(f.To)) targets.Add(f.To);
            var cut = new List<string>();
            foreach (var c in rec.Farm.Crops) if (c.Short > 0 && c.Blocks >= 0) cut.Add(c.Need != "" ? c.Need : $"{c.Seed} {c.Short}칸");   // the judgement's words (an older record: the tiles short)
            int count = AIBasePlan.GroundOn ? left.Count : 0;
            string shovelFact = count > 0 ? ShovelFact(server, player, false, out _) : "";
            string line = AIFarmGroundFix.ReportLine(count, targets, cut, notes, shovelFact);
            return line == "" ? "" : " · " + line;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("groundfix: the report part failed", e); return ""; }
    }
}

/// <summary>One fix tile (or one pit left, fillOnly): the row, the walk, the shovel, the fill, the put back, a wall mined.</summary>
public partial class GroundFixSkill : AISkill
{
    enum Ph { Walk, Size, Dig, Fill, Mine }
    const float WalkSeconds = 60f, Hold = 0.12f, Gap = 0.55f, TouchEvery = 1f;
    static readonly StallPolicy WalkPolicy = StallPolicy.HardSeconds(WalkSeconds);
    readonly int2 _t; readonly bool _fillOnly;
    string _to = "", _was = "";
    bool _written, _putBack;
    IReadOnlyList<int2> _wayChecked;   // the planned way last read (a new one: read again)
    Ph _ph, _after;
    int2 _stand;
    readonly AIWalkStep _walk = new AIWalkStep();
    float _touchAt, _pressAt = -1f, _placeAt;
    GroundFixDig _dig; int _shovelSlot = -1;
    ObjectID _shovelId = ObjectID.None;
    AIToolSize.Turner _turn; int _turnAsked; bool _turning;
    PlaceSkill _place; MineSkill _mine;
    WalkFailWords _childWalk; SkillEnd _childEnd; WalkStop _childStop; WalkStopFacts _childStopFacts;
    readonly List<ObjectID> _fills = new List<ObjectID>(); int _fillTry;
    string Me => AIAgent.Cur?.Name ?? "";

    internal bool IsFillOnly => _fillOnly;
    internal bool HoldsPit => _fillOnly || _written;

    public GroundFixSkill(int2 tile, bool fillOnly)
    {
        _t = tile; _fillOnly = fillOnly;
        Name = fillOnly ? "밭 구덩이 메우기" : "밭 바닥 고르기";
        string pfx = fillOnly ? "groundfill:" : "groundfix:";
        SetWorkKey(pfx + $"{tile.x},{tile.y}", FailureWorkKeyFact.AtTile(pfx + "#,#", tile.x, tile.y));
    }

    BasePlanRecord Rec => _fillOnly ? AIBasePlan.MoveRecordAny() : AIBasePlan.WidenRecord();
    BasePlanGround Row { get { var r = Rec; return r?.Grounds.Find(g => g.X == _t.x && g.Y == _t.y && AIFarmGroundFix.IsOpen(g)); } }
    GroundFixBook Book => AIFarmGroundFixRun.Book(Rec);
    void Saved(string what) => AIBasePlan.WidenChanged($"GROUNDFIX ({_t.x},{_t.y}) {Me}: {what}");
    bool Fail(string why, string shape = null) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(why, shape ?? why)); return false; }

    void Subs(World server)
    {
        if (_turning) { AIFarmTurn.Drop("밭 바닥 고르기 종료", Time.realtimeSinceStartup); _turning = false; }
        _turn = null; _turnAsked = 0;
        if (_place != null) { _place.Status = SkillStatus.Cancelled; _place.Cleanup(server); _place = null; }
        if (_mine != null) { _mine.Status = SkillStatus.Cancelled; _mine.Cleanup(server); _mine = null; }
        _walk.Stop();
    }

    // Nearest walkable 4-neighbor stand tile beside target.
    internal static bool TryNearestStand(World server, Entity player, AITileReader tr, float3 pos, int2 target, out int2 stand)
    {
        stand = target;
        float best = float.MaxValue;
        bool ok = false;
        var shut = AIEdge.ShutDoorsNear(server, target, 8);
        HashSet<int2> blocked; try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = null; }
        foreach (var dv in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
        {
            var n = target + dv;
            if (!AIEdge.StandOk(tr, n, blocked, shut)) continue;
            float d = math.distance(pos.xz, (float2)n);
            if (d < best) { best = d; stand = n; ok = true; }
        }
        return ok;
    }

    // a stand beside the tile: a 4-next tile one can stand on, the nearest
    bool StandFor(World server, Entity player, AITileReader tr, float3 pos)
    {
        if (!TryNearestStand(server, player, tr, pos, _t, out int2 stand)) return false;
        _stand = stand;
        return true;
    }

    public override bool Start(World server, Entity player, float now)
    {
        var rec = Rec; var tr = new AITileReader(server); long unix = AIBasePlan.Unix;
        var pos = AIBody.Pos(server, player);
        _touchAt = now;
        if (rec == null) return Fail("기지 설계 기록 없음");
        if (_fillOnly)
        {
            var row = Row;
            if (row == null || !AIFarmGroundFix.Mine(row, Me)) return Fail("맡은 구덩이 없음");
            _to = row.To; _was = row.Was; _written = true;
            var look = AIFarmGroundFix.Look(AIFarmGroundFixRun.Read(server, player, tr, _t));
            if (!Settle(server, player, look, out string why)) return Fail(why);
            if (Status != SkillStatus.Running) return false;
        }
        else
        {
            var fix = rec.Farm?.Fixes.Find(f => f.X == _t.x && f.Y == _t.y);
            if (fix == null || string.IsNullOrEmpty(fix.Value.To)) return Fail("바닥 고르기 칸이 아님");
            _to = fix.Value.To;
            bool shovel = AIFarmGroundFixRun.Shovel(server, player, out ObjectID shovelId, out int damage, out int shovelSlot);
            string why = AIFarmGroundFix.MemberWhy(AIBasePlan.GroundOn, AIBasePlanPlace.InMain(AIBody.TileOf(pos)), shovel, rec.Grounds);
            if (why != "") return Fail(why);
            var read = AIFarmGroundFixRun.Read(server, player, tr, _t);
            why = AIFarmGroundFix.TileWhy(read, _to);
            if (why != "") { if (read.Player || read.Thing) Book.Ban(_t.x, _t.y, unix); return Fail($"({_t.x},{_t.y}) {why}", $"(#,#) {why}"); }
            if (AIFarmGroundFix.TakeOrder(AIFarmGroundFixRun.BlocksOf(server, player, false), _to).Count == 0) return Fail($"가방에 {_to} 블록 없음");
            _shovelSlot = AICraft.HotbarSlotFor(server, player, shovelId, out string swap, shovelSlot);
            if (!string.IsNullOrEmpty(swap)) Facts.Add(swap);
            if (_shovelSlot < 0) return Fail("삽을 손 칸으로 옮길 자리가 없음");
            _shovelId = shovelId;
            _was = read.Ground;
            _dig = new GroundFixDig(AIFarmGroundFix.Expected(_was, damage));
            _after = Ph.Size;
        }
        if (!StandFor(server, player, tr, pos)) { if (!_fillOnly) Book.Ban(_t.x, _t.y, unix); return Fail("설 칸 없음"); }
        _ph = Ph.Walk;
        _walk.Start(server, player, _stand, 0.45f, now, WalkPolicy);
        Facts.Add($"({_t.x},{_t.y}) {_was}→{_to} stand ({_stand.x},{_stand.y})");
        return true;
    }

    // what the tile read says: done / water — the row closed, the skill done; a wall — mined (no pickaxe: the row wall, failed); a pit — filled
    // done: how — "" the first look found it filled (by someone, before this run), else the words of what this run did (filled, a wall mined)
    bool Settle(World server, Entity player, AIFarmGroundFix.Step look, out string why, string how = "")
    {
        why = "";
        var row = Row; var tr = new AITileReader(server);
        switch (look)
        {
            case AIFarmGroundFix.Step.Done:
            {
                var read = AIFarmGroundFixRun.Read(server, player, tr, _t);
                bool misfit = AIFarmGroundFix.Filled(row, read.Ground, _to, Book);
                if (!AIFarm.IsDug(tr, _t)) AIFarmPlotBook.ForgetFilled(_t);   // the filled tile leaves the field now, so the plan view counts it as the hoe's room
                ActGround(server, player, read.Ground);   // the interaction record: the ground turned (AIFarm.Acts.cs)
                Saved($"done now {read.Ground}{(misfit ? $" (not {_to}: left out until the next judgement)" : "")}");
                Status = SkillStatus.Done; Reason = how == "" ? "이미 메워짐" : misfit ? $"{how} — 바닥 {read.Ground}({_to} 아님)" : how; return true;
            }
            case AIFarmGroundFix.Step.Water:
            {
                var wt = tr.Top(_t);
                AIFarmGroundFixRun.Note(AIFarmGroundFix.CloseWater(row, $"{wt.tileType}/{wt.tileset}", Book));
                Saved("water — not filled, closed");
                Status = SkillStatus.Done; Reason = "물이 참 — 메우지 않음"; return true;
            }
            case AIFarmGroundFix.Step.Wall:
            {
                if (!AIFarmGroundFix.WallStood(row, AIBaseWidenRun.PickNow(server, player, Time.realtimeSinceStartup) > AIMiningData.Bare))
                { Saved("a wall — no pickaxe, the row set to wall"); why = "벽이 섬 — 곡괭이 없음"; return false; }
                _after = Ph.Mine; return true;
            }
            default:
                FillsFrom(server, player);
                if (_fills.Count == 0) { why = LavaNow(server) ? "용암 구덩이 — 용암을 받는 블록이 가방에 없음" : "메울 블록이 가방에 없음"; return false; }
                _after = Ph.Fill; return true;
        }
    }

    // the blocks to fill with: the pit fill's order (my bag; to → was → any); after a failure the put back (Core PutBack). A lava pit: only
    // the blocks the game lets on lava
    void FillsFrom(World server, Entity player)
    {
        _fills.Clear(); _fillTry = 0;
        var bag = AIFarmGroundFixRun.BlocksOf(server, player, false);
        if (!_putBack)
        {
            foreach (var b in AIFarmGroundFix.FillOrder(bag, _to, _was)) if (Enum.TryParse(b.Name, out ObjectID id) && !_fills.Contains(id)) _fills.Add(id);
            if (!_fillOnly && _fills.Count > 0)   // a new tile: the target block first, as taken (TakeOrder)
            {
                var take = AIFarmGroundFix.TakeOrder(bag, _to);
                if (take.Count > 0 && Enum.TryParse(take[0].Name, out ObjectID t0)) { _fills.Remove(t0); _fills.Insert(0, t0); }
            }
        }
        else
        {
            bool haveTo = bag.Exists(b => b.Tileset == _to), haveWas = bag.Exists(b => b.Tileset == _was);
            foreach (var ts in AIFarmGroundFix.PutBack(_to, _was, haveTo, haveWas))
            {
                var b = bag.Find(x => x.Tileset == ts && x.Ground);
                if (b.Name == null) b = bag.Find(x => x.Tileset == ts);
                if (b.Name != null && Enum.TryParse(b.Name, out ObjectID id)) _fills.Add(id);
            }
        }
        if (LavaNow(server)) _fills.RemoveAll(id => !AIFillCrossGame.CanGoOnLava(id));
    }

    bool LavaNow(World server) => AIFarmGroundFixRun.LavaAt(new AITileReader(server), _t);

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var row = Row; long unix = AIBasePlan.Unix;
        if (_written && !AIFarmGroundFix.Mine(row, Me)) { Subs(server); _written = false; return Finish(SkillStatus.Cancelled, "다른 멤버가 맡음"); }
        if (now >= _touchAt) { _touchAt = now + TouchEvery; AIFarmGroundFix.Touch(row, Me, unix); }
        var tr = new AITileReader(server);
        var me = AIBody.Pos(server, player);
        switch (_ph)
        {
            case Ph.Walk:
            {
                float2 dir = AIBody.DirTo(me, new float2(_stand.x, _stand.y));
                var ns = _walk.Step(server, player, now, out var walkIn, arriveNow: math.distance(me.xz, new float2(_stand.x, _stand.y)) <= 0.6f, holdSlot: 0, directOk: () => AIEdge.DirectStepOk(server, me, dir), directDir: dir);
                if (ns == WalkStatus.Arrived) { _walk.Stop(); _ph = _after; return BodyInput.Idle; }
                // the walk stays in the base (the main base or a farm zone of the record): a planned way through a tile outside is not walked
                // (the tile left: a new tile 3 min, a pit left by this member at the stop, its report line once); a way planned again is read again
                var way = _walk.Active ? _walk.PathTiles : null;
                if (way != null && !ReferenceEquals(way, _wayChecked))
                {
                    _wayChecked = way;
                    var rec = Rec;
                    foreach (var p in way)
                    {
                        if (AIBasePlan.InBaseOrFarm(rec, p)) continue;
                        Subs(server);
                        string text = $"({_t.x},{_t.y})까지 가는 길이 기지 밖 ({p.x},{p.y})을(를) 지남 — 가지 않음";
                        if (!_fillOnly) Book.Ban(_t.x, _t.y, unix);
                        else if (Book.SayOnce($"way|{_t.x}|{_t.y}")) AIFarmGroundFixRun.Note("바닥 고르기 구덩이 " + text);
                        return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(text, "(#,#)까지 가는 길이 기지 밖 (#,#)을(를) 지남 — 가지 않음", $"({_t.x},{_t.y})"));
                    }
                }
                if (ns == WalkStatus.Failed)
                {
                    Subs(server);
                    if (!_fillOnly) Book.Ban(_t.x, _t.y, unix);
                    return FinishWalkFail(_walk, "설 칸까지 못 감: ");
                }
                return walkIn;
            }
            case Ph.Size:
            {
                var aim = new float2(_t.x, _t.y);
                var face = AIBody.DirTo(me, aim);
                if (!AIInventory.Read(server, player, _shovelSlot, out var held) || held.objectID != _shovelId || PlayerController.ItemIsBroken(held.objectData))
                    return Finish(SkillStatus.Failed, "삽이 바뀌었거나 부서짐");
                var sr = AIFarm.ReadToolRange(server, player, held);
                if (!sr.Read)
                    return Finish(SkillStatus.Failed, "삽 크기를 읽지 못함 — 안전을 위해 파지 않음");
                if (sr.K == 1)
                {
                    if (_turning) { AIFarmTurn.Drop("크기가 이미 1x1", now); _turning = false; }
                    _turn = null; _turnAsked = 0;
                    _ph = Ph.Dig;
                    return new BodyInput { slot = _shovelSlot, face = face, aim = true, hasPoint = true, point = aim };
                }
                if (sr.Max > 1 && !sr.Resizable)
                    return Finish(SkillStatus.Failed, "삽 크기를 1x1로 줄일 수 없음");
                if (_turn == null || _turn.Max != sr.Max) { _turn = new AIToolSize.Turner(1, sr.Max); _turnAsked = 0; }
                var obs = AIFarmTurn.Obs(server, _turnAsked, now, _pressAt);
                obs.read = sr.Read; obs.var = sr.Var; obs.resizable = sr.Resizable;
                var step = _turn.Next(obs);
                if (!string.IsNullOrEmpty(step.Log)) AIPlayerSpikeMod.Log(step.Log);
                if (step.Drop) { AIFarmTurn.Drop("크기가 이미 1x1", now); _turning = false; }
                switch (step.Kind)
                {
                    case AIToolSize.Turner.Kind.Reached:
                        _turn = null; _turnAsked = 0; _turning = false;
                        if (sr.K == 1) _ph = Ph.Dig;
                        return new BodyInput { slot = _shovelSlot, face = face, aim = true, hasPoint = true, point = aim };
                    case AIToolSize.Turner.Kind.Failed:
                        if (_turning) { AIFarmTurn.Drop("삽 크기 조절 실패", now); _turning = false; }
                        _turn = null; _turnAsked = 0;
                        return Finish(SkillStatus.Failed, $"삽 크기를 1x1로 줄이지 못함: {step.Why}");
                    case AIToolSize.Turner.Kind.Ask:
                        _turnAsked = step.Id; _turning = true;
                        return new BodyInput { slot = _shovelSlot, face = face, aim = true, hasPoint = true, point = aim, rotatePress = step.Id, rotateTool = (int)_shovelId };
                    default:
                        return new BodyInput { slot = _shovelSlot, face = face, aim = true, hasPoint = true, point = aim };
                }
            }
            case Ph.Dig:
            {
                var read = AIFarmGroundFixRun.Read(server, player, tr, _t);
                if (read.Pit || read.Water)
                {
                    if (!_written || !AIFarmGroundFix.Mine(row, Me))
                        return Finish(SkillStatus.Failed, read.Water ? "파기 전 물이 참 — 건드리지 않음" : "파기 전 이미 구덩이임 — 건드리지 않음");
                    Saved($"dug ({_dig.Presses} presses)");
                    if (!Settle(server, player, AIFarmGroundFix.Look(read), out string sw)) return Finish(SkillStatus.Failed, sw);
                    if (Status != SkillStatus.Running) return Finish(Status, Reason);
                    _ph = _after; return BodyInput.Idle;
                }
                var aim = new float2(_t.x, _t.y);
                var face = AIBody.DirTo(me, aim);
                if (!AIInventory.Read(server, player, _shovelSlot, out var heldShovel) || heldShovel.objectID != _shovelId || PlayerController.ItemIsBroken(heldShovel.objectData))
                    return Finish(SkillStatus.Failed, "삽이 바뀌었거나 부서짐");
                var sr = AIFarm.ReadToolRange(server, player, heldShovel);
                if (!sr.Read)
                    return Finish(SkillStatus.Failed, "삽 크기를 읽지 못함 — 안전을 위해 파지 않음");
                if (sr.K != 1)
                {
                    if (sr.Max > 1 && sr.Resizable)
                    {
                        _turn = new AIToolSize.Turner(1, sr.Max); _turnAsked = 0;
                        _ph = Ph.Size;
                        return new BodyInput { slot = _shovelSlot, face = face, aim = true, hasPoint = true, point = aim };
                    }
                    return Finish(SkillStatus.Failed, $"삽 크기가 1x1이 아님({sr.K}x{sr.K}) — 안전을 위해 파지 않음");
                }
                _dig.Tick(now);
                if (_pressAt < 0f || now - _pressAt >= Gap)
                {
                    string cut = _pressAt < 0f ? null : _dig.Cut(now);
                    if (cut != null)
                    {
                        bool skip = Book.Cut(_t.x, _t.y, unix);
                        string cutShape = _dig.CutShape(now) ?? cut;
                        return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(
                            $"({_t.x},{_t.y}) {cut} — {(skip ? "이 칸은 건너뜀(땅이 단단함·도구 부족)" : "3분 뒤 다시")}",
                            $"(#,#) {cutShape} — {(skip ? "이 칸은 건너뜀(땅이 단단함·도구 부족)" : "#분 뒤 다시")}",
                            $"({_t.x},{_t.y})"));
                    }
                    bool inBag = AIFarmGroundFix.TakeOrder(AIFarmGroundFixRun.BlocksOf(server, player, false), _to).Count > 0;
                    if (!_written)
                    {
                        var rec = Rec;
                        if (rec == null) return Finish(SkillStatus.Failed, "기지 설계 기록 없음");
                        if (AIFarmGroundFix.OpenRow(rec.Grounds) != null) return Finish(SkillStatus.Failed, "기지에 메우지 않은 구덩이가 있음");
                        string preWhy = AIFarmGroundFix.TileWhy(read, _to);
                        if (preWhy == "" && !inBag) preWhy = "목표 블록이 가방에 없음";
                        if (preWhy != "") { if (read.Player || read.Thing) Book.Ban(_t.x, _t.y, unix); return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"({_t.x},{_t.y}) {preWhy}", $"(#,#) {preWhy}", $"({_t.x},{_t.y})")); }
                        rec.Grounds.Add(AIFarmGroundFix.NewPit(_t.x, _t.y, _was, Me, unix, _to));
                        row = Row;
                        _written = true;
                        Saved($"pit row {_was}→{_to} (presses {_dig.Expected}+{AIFarmGroundFix.PressSlack})");
                    }
                    string why = AIFarmGroundFix.PressWhy(row, Me, read, _to, inBag);
                    if (why != "") { if (read.Player || read.Thing) Book.Ban(_t.x, _t.y, unix); return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"({_t.x},{_t.y}) {why}", $"(#,#) {why}", $"({_t.x},{_t.y})")); }
                    _pressAt = now; _dig.Pressed(now);
                }
                return new BodyInput { slot = _shovelSlot, face = face, aim = true, hasPoint = true, point = aim, secondary = now - _pressAt < Hold };
            }
            case Ph.Fill:
            {
                if (!_written || !AIFarmGroundFix.Mine(row, Me)) { Subs(server); return Finish(SkillStatus.Cancelled, "맡은 구덩이가 아님"); }
                if (_place == null)
                {
                    var look = AIFarmGroundFix.BeforeFill(AIFarmGroundFixRun.Read(server, player, tr, _t));
                    if (look != AIFarmGroundFix.Step.Fill && look != AIFarmGroundFix.Step.Refuse)
                    {
                        if (!Settle(server, player, look, out string sw)) return Finish(SkillStatus.Failed, sw);
                        if (Status != SkillStatus.Running) return Finish(Status, Reason);
                        _ph = _after; return BodyInput.Idle;
                    }
                    if (look == AIFarmGroundFix.Step.Refuse || _fillTry >= _fills.Count) return Stopped();   // a water / pit top over ground or a bridge, or no block left
                    var item = _fills[_fillTry++];
                    _place = new PlaceSkill(item, _t, false, _stand) { FillMode = true, GroundFix = true, Key = $"groundfix-place:{_t.x},{_t.y}", StartTime = now, StartPos = me };
                    _placeAt = now;
                    if (!_place.Start(server, player, now))
                    {
                        var place = _place; _place = null;
                        var lookNow = AIFarmGroundFix.Look(AIFarmGroundFixRun.Read(server, player, tr, _t));
                        if (place.End == SkillEnd.TargetGone || lookNow != AIFarmGroundFix.Step.Fill)
                        {
                            ClearChildWalk();
                            if (!Settle(server, player, lookNow, out string sw)) return Finish(SkillStatus.Failed, sw);
                            if (Status != SkillStatus.Running) return Finish(Status, Reason);
                            _ph = _after; return BodyInput.Idle;
                        }
                        Facts.Add($"fill {item}: {place.Reason}");
                        KeepChildWalk(place, "구덩이를 메우지 못함: ");
                        return Failed(server, player);
                    }
                    return BodyInput.Idle;
                }
                var bi = _place.Tick(server, player, now);
                if (_place.Status == SkillStatus.Running && now - _placeAt <= AIFarmGroundFix.FillSeconds) return bi;
                var endedPlace = _place;
                bool water = endedPlace.WaterStop; string why2 = endedPlace.Reason;
                bool placeWalkFail = endedPlace.Status == SkillStatus.Failed && endedPlace.Walk != null && endedPlace.Walk.Owns(why2);
                var epf = endedPlace.ResolveFailure();
                WalkFailWords pw = placeWalkFail ? WalkFailWords.Carry(endedPlace.Walk, why2, "구덩이를 메우지 못함: ", "", null, null, null, null, epf.Shape, epf.ReasonTarget) : null;
                SkillEnd pe = placeWalkFail ? endedPlace.End : SkillEnd.None;
                WalkStop ps = placeWalkFail ? endedPlace.Stop : WalkStop.None;
                WalkStopFacts pf = placeWalkFail ? endedPlace.StopFacts : null;
                Subs(server);
                var read = AIFarmGroundFixRun.Read(server, player, tr, _t);
                if (water) { ClearChildWalk(); Settle(server, player, AIFarmGroundFix.Step.Water, out _); return Finish(Status, Reason); }
                var after = AIFarmGroundFix.AfterFill(read, _to, AIFarmGroundFix.FillSeconds + 1f);
                if (after == AIFarmGroundFix.After.Done || after == AIFarmGroundFix.After.Misfit) { ClearChildWalk(); Settle(server, player, AIFarmGroundFix.Step.Done, out _, $"({_t.x},{_t.y})을(를) {_to}(으)로 메움"); return Finish(Status, Reason); }
                if (after == AIFarmGroundFix.After.WallStood)
                {
                    ClearChildWalk();
                    if (!Settle(server, player, AIFarmGroundFix.Step.Wall, out string ww)) return Finish(SkillStatus.Failed, ww);
                    _ph = _after; return BodyInput.Idle;
                }
                var lookAfter = AIFarmGroundFix.Look(read);
                if (endedPlace.End == SkillEnd.TargetGone || lookAfter != AIFarmGroundFix.Step.Fill)
                {
                    ClearChildWalk();
                    if (!Settle(server, player, lookAfter, out string sw)) return Finish(SkillStatus.Failed, sw);
                    if (Status != SkillStatus.Running) return Finish(Status, Reason);
                    _ph = _after; return BodyInput.Idle;
                }
                Facts.Add($"fill failed: {why2}");
                _childWalk = pw; _childEnd = pe; _childStop = ps; _childStopFacts = pf;
                return Failed(server, player);
            }
            default:
            {
                if (_mine == null)
                {
                    _mine = new MineSkill(_t, false) { StartTime = now, StartPos = me };
                    if (!_mine.Start(server, player, now))
                    {
                        var mine = _mine; _mine = null;
                        var lookNow = AIFarmGroundFix.Look(AIFarmGroundFixRun.Read(server, player, tr, _t));
                        if (mine.End == SkillEnd.TargetGone || lookNow != AIFarmGroundFix.Step.Wall)
                        {
                            if (!Settle(server, player, lookNow, out string mwNow)) return Finish(SkillStatus.Failed, mwNow);
                            if (Status != SkillStatus.Running) return Finish(Status, Reason);
                            _ph = _after; return BodyInput.Idle;
                        }
                        Saved("a wall — not mined: " + mine.Reason);
                        AIFarmGroundFix.WallStood(row, false);
                        return Finish(SkillStatus.Failed, Carry(mine, "벽을 캐지 못함: "));
                    }
                    return BodyInput.Idle;
                }
                var bi = _mine.Tick(server, player, now);
                if (_mine.Status == SkillStatus.Running) return bi;
                var endedMine = _mine;
                bool mineWalkFail = endedMine.Status == SkillStatus.Failed && endedMine.Walk != null && endedMine.Walk.Owns(endedMine.Reason);
                var emf = endedMine.ResolveFailure();
                WalkFailWords mw0 = mineWalkFail ? WalkFailWords.Carry(endedMine.Walk, endedMine.Reason, "벽을 캐지 못함: ", "", null, null, null, null, emf.Shape, emf.ReasonTarget) : null;
                SkillEnd me0 = mineWalkFail ? endedMine.End : SkillEnd.None;
                WalkStop ms0 = mineWalkFail ? endedMine.Stop : WalkStop.None;
                WalkStopFacts mf0 = mineWalkFail ? endedMine.StopFacts : null;
                _mine.Cleanup(server); _mine = null;
                var look = AIFarmGroundFix.Look(AIFarmGroundFixRun.Read(server, player, tr, _t));
                if (look == AIFarmGroundFix.Step.Wall)
                {
                    AIFarmGroundFix.WallStood(row, false);
                    Saved("the wall still there — the row set to wall");
                    if (mineWalkFail) { Stop = ms0; StopFacts = mf0; return Finish(SkillStatus.Failed, NoteWalk(mw0), me0); }
                    return Finish(SkillStatus.Failed, "벽이 남음");
                }
                if (look == AIFarmGroundFix.Step.Done) { Settle(server, player, look, out _, $"({_t.x},{_t.y}) 벽을 캐 땅이 됨"); return Finish(Status, Reason); }
                if (!Settle(server, player, look, out string mw)) return Finish(SkillStatus.Failed, mw);
                if (Status != SkillStatus.Running) return Finish(Status, Reason);
                _ph = _after; return BodyInput.Idle;
            }
        }
    }

    void ClearChildWalk() { _childWalk = null; _childEnd = SkillEnd.None; _childStop = WalkStop.None; _childStopFacts = null; }
    void KeepChildWalk(AISkill child, string lead)
    {
        if (child != null && child.Walk != null && child.Walk.Owns(child.Reason))
        {
            var cf = child.ResolveFailure();
            _childWalk = WalkFailWords.Carry(child.Walk, child.Reason, lead, "", null, null, null, null, cf.Shape, cf.ReasonTarget);
            _childEnd = child.End; _childStop = child.Stop; _childStopFacts = child.StopFacts;
        }
        else ClearChildWalk();
    }

    // a fill failed: the next block of the list, then (once) the put back; none — Stopped
    BodyInput Failed(World server, Entity player)
    {
        if (_fillTry < _fills.Count) { ClearChildWalk(); return BodyInput.Idle; }
        if (!_putBack) { _putBack = true; FillsFrom(server, player); if (_fills.Count > 0) { ClearChildWalk(); Saved("fill failed — put back"); return BodyInput.Idle; } }
        return Stopped();
    }

    // nothing filled the pit: the fix stops, the row stays open (another member or the next join fills it first) and is left out
    // for this member (FillBanSeconds, longer for the same why; others may take it); the chat line and the report's line once
    BodyInput Stopped()
    {
        Saved("not filled — the row stays open");
        var book = Book;
        if (book.SayOnce($"stop|{_t.x}|{_t.y}")) { AIBaseTidyRun.Tell(AIFarmGroundFix.StopText(_t.x, _t.y)); AIFarmGroundFixRun.Note(AIFarmGroundFix.StopText(_t.x, _t.y)); }
        if (_childWalk != null) { Stop = _childStop; StopFacts = _childStopFacts; return Finish(SkillStatus.Failed, NoteWalk(_childWalk), _childEnd); }
        return Finish(SkillStatus.Failed, "구덩이를 메우지 못함");
    }

    // the row of this tile by the tile now (whoever holds it): a pit, water or a wall — kept (a failed run: this member leaves it); ground — the
    // dig not through or the pit filled: removed
    public override void Cleanup(World server)
    {
        Subs(server);
        try
        {
            var row = Row;
            if (!_written || row == null) return;
            var tr = new AITileReader(server);
            var top = tr.Top(_t);
            bool loaded = tr.Loaded(_t, out bool bare) && !bare;   // not read: the default tile — not taken as ground
            bool ground = loaded && (top.tileType == TileType.ground || top.tileType == TileType.dugUpGround || top.tileType == TileType.wateredGround) && !tr.HasWall(_t, out _, out _, out _);
            bool open = !ground;   // a pit, water, a wall or not read: the row kept
            if (AIFarmGroundFix.OnCancel(true, open) == AIFarmGroundFix.Cancel.Remove)
            {
                Rec?.Grounds.Remove(row);
                Saved("ended on ground — the row removed");
            }
            else if (Status == SkillStatus.Failed && End != SkillEnd.TargetGone) Book.MemberFailed(Me, _t.x, _t.y, AIBasePlan.Unix, Reason);   // this member leaves it; others may take it
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("groundfix: cleanup failed", e); }
    }

    public override string Progress(World server, Entity player) => $"({_t.x},{_t.y}) {_ph}{(_dig != null ? $" 누름 {_dig.Presses}/{_dig.Limit}" : "")}";
}
