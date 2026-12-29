// AIFarmFetch — unified chest fetch entry point for the farm step script.
// Keeps seed and ground-fix block failure ledgers strictly separate, binds each
// fetch/walk candidate to a single (item, chestTile) pair, and verifies main-slot increase on
// TakeSkill completion via execution receipts captured at actual skill start.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;

public enum FarmFetchLedger
{
    Seed,
    Block,
}

public sealed class FarmFetchOffer
{
    public AICandidate Candidate;
    public string ItemName = "";
    public ObjectID ItemId = ObjectID.None;
    public int ChestX;
    public int ChestY;
    public int SeedRank = int.MaxValue;
}

public static class AIFarmFetch
{
    sealed class PendingReceipt
    {
        public World Server;
        public Entity Player;
        public int GoalRev;
        public FarmFetchLedger Ledger;
        public string ItemName = "";
        public ObjectID ItemId = ObjectID.None;
        public int ChestX;
        public int ChestY;
        public int BeforeMain = -1;
    }

    sealed class Box
    {
        public readonly FarmFetchBook BlockBook = new FarmFetchBook();
        public readonly Dictionary<AISkill, PendingReceipt> Receipts = new Dictionary<AISkill, PendingReceipt>();
        public readonly Dictionary<AISkill, (int rev, int2 tile)> PlantOutWalks = new Dictionary<AISkill, (int rev, int2 tile)>();
    }

    static readonly ConditionalWeakTable<AIAgent, Box> Boxes = new ConditionalWeakTable<AIAgent, Box>();
    static Box Mine => AIAgent.Cur == null ? null : Boxes.GetValue(AIAgent.Cur, _ => new Box());

    internal static int MainItemCount(World w, Entity p, ObjectID id)
    {
        if (w == null || !w.IsCreated || p == Entity.Null || id == ObjectID.None) return 0;
        if (!w.EntityManager.Exists(p)) return 0;
        int sum = 0;
        int start = AIInventory.MainStart(w, p);
        int end = AIInventory.MainEnd(w, p);
        for (int i = start; i < end; i++)
        {
            if (AIInventory.Read(w, p, i, out var x) && x.objectID == id && x.amount > 0)
                sum += x.amount;
        }
        return sum;
    }

    internal static bool IsBlocked(FarmFetchLedger ledger, string item, int cx, int cy)
    {
        int rev = AIGoals.GoalRevision;
        if (ledger == FarmFetchLedger.Seed)
            return AIFarmSeedFetch.IsChestBlocked(rev, item, cx, cy);
        var box = Mine;
        if (box == null) return false;
        var book = box.BlockBook;
        return book.IsChestBlocked(rev, item, cx, cy, AITravel.MapRev, AIChestWay.Ver);
    }

    internal static void NoteNoFetch(FarmFetchLedger ledger, string item, int cx, int cy, string why, bool isRoute = false)
    {
        int rev = AIGoals.GoalRevision;
        if (ledger == FarmFetchLedger.Seed)
        {
            AIFarmSeedFetch.NoteNoFetchChest(rev, item, cx, cy, why, isRoute);
            return;
        }
        var box = Mine;
        if (box == null) return;
        var book = box.BlockBook;
        book.NoFetchChest(rev, item, cx, cy, why, isRoute, AITravel.MapRev, AIChestWay.Ver);
    }

    // Records the execution receipt ONLY when the skill actually starts (single settler per AISkill object).
    internal static void NoteStarted(World server, Entity player, AISkill skill, FarmFetchLedger ledger, string key, string itemName, ObjectID itemId, int cx, int cy)
    {
        var box = Mine;
        if (box == null || skill == null || string.IsNullOrEmpty(itemName)) return;
        int rev = AIGoals.GoalRevision;
        int beforeMain = skill is TakeSkill && itemId != ObjectID.None ? MainItemCount(server, player, itemId) : -1;
        box.Receipts[skill] = new PendingReceipt
        {
            Server = server,
            Player = player,
            GoalRev = rev,
            Ledger = ledger,
            ItemName = itemName,
            ItemId = itemId,
            ChestX = cx,
            ChestY = cy,
            BeforeMain = beforeMain,
        };
        AIPlayerSpikeMod.Log($"FARM FETCH START: {ledger} {itemName} chest=({cx},{cy}) key={key ?? skill.Key ?? ""} beforeMain={beforeMain}");
    }

    // Tracks a script-started PlantOutWalk by AISkill object so Done/Cancelled consumes it cleanly without cross-key pollution.
    internal static void NotePlantOutWalkStarted(AISkill skill, int2 tile)
    {
        var box = Mine;
        if (box == null || skill == null) return;
        box.PlantOutWalks[skill] = (AIGoals.GoalRevision, tile);
    }

    // Called from FarmScriptEnded on every skill end (Done, Failed, Cancelled) to settle and consume the execution receipt.
    internal static void Ended(AISkill skill)
    {
        var box = Mine;
        if (box == null || skill == null) return;
        if (box.PlantOutWalks.TryGetValue(skill, out var walk))
        {
            box.PlantOutWalks.Remove(skill);
            if (walk.rev == AIGoals.GoalRevision && skill.Status == SkillStatus.Failed)
                AIFarmSeedFetch.NoteNoWalk(walk.rev, walk.tile, skill.Reason);
        }
        if (!box.Receipts.TryGetValue(skill, out var r)) return;
        box.Receipts.Remove(skill);
        if (r.GoalRev != AIGoals.GoalRevision) return;

        if (skill.Status == SkillStatus.Done && skill is TakeSkill && r.BeforeMain >= 0 && r.ItemId != ObjectID.None)
        {
            int afterMain = MainItemCount(r.Server, r.Player, r.ItemId);
            if (afterMain <= r.BeforeMain)
            {
                const string why = "꺼냈으나 메인 가방에 들어오지 않음";
                NoteNoFetch(r.Ledger, r.ItemName, r.ChestX, r.ChestY, why, isRoute: false);
                AIPlayerSpikeMod.Log($"FARM FETCH: {r.Ledger} {r.ItemName} at ({r.ChestX},{r.ChestY}) done but main bag unchanged ({r.BeforeMain}->{afterMain}) — excluded for this step");
            }
            return;
        }

        if (skill.Status == SkillStatus.Failed)
        {
            bool isRoute = FarmFetchBook.IsRouteSkillFailure(
                skill is TunnelSkill,
                skill.IsWalkSkill,
                skill.Walk != null && skill.Walk.Owns(skill.Reason ?? ""),
                skill.End,
                skill.Stop);
            NoteNoFetch(r.Ledger, r.ItemName, r.ChestX, r.ChestY, skill.Reason, isRoute);
            AIPlayerSpikeMod.Log($"FARM FETCH: {r.Ledger} {r.ItemName} at ({r.ChestX},{r.ChestY}) failed ({skill.Reason}, route={isRoute}) — excluded for this step");
        }
    }

    // Builds direct Take/walk candidates for ranked chest seed choices (single seed + single chest binding).
    internal static void SeedFetchCandidates(
        World w, Entity p, AIObservation o, string curKey,
        IReadOnlyList<FarmSeedChoice> ranked, bool planOnly,
        List<FarmFetchOffer> offers, out bool anyRunning, out bool budgetExhausted, out bool bagFullAny)
    {
        anyRunning = false;
        budgetExhausted = false;
        bagFullAny = false;
        if (ranked == null || ranked.Count == 0) return;

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        int tries = 0;
        for (int i = 0; i < ranked.Count; i++)
        {
            var ch = ranked[i];
            if (ch.Source != FarmSeedSource.Chest || string.IsNullOrEmpty(ch.Seed)) continue;
            if (IsBlocked(FarmFetchLedger.Seed, ch.Seed, ch.ChestX, ch.ChestY)) continue;
            if (!Enum.TryParse(ch.Seed, out ObjectID seedId) || seedId == ObjectID.None) continue;
            if (!AIBody.BagHasRoomFor(w, p, seedId))
            {
                bagFullAny = true;
                continue;
            }
            if (tries >= 8)
            {
                budgetExhausted = true;
                break;
            }
            tries++;
            int cx = ch.ChestX, cy = ch.ChestY;
            string why = planOnly
                ? $"밭 계획 칸에 심을 {ch.Seed}이 {ch.Need}개 모자람"
                : $"밭에 심을 {ch.Seed}이 {ch.Need}개 모자람";
            var got = AIBase.ItemTakeCandidates(w, p, o, curKey,
                id => id == seedId, ch.Need, why, true,
                c => c != null && c.tile.x == cx && c.tile.y == cy && (!planOnly || AIFarmSeedFetch.Counted(c)),
                out bool run, out bool bud, out string noRouteWhy);
            if (run) anyRunning = true;
            if (bud) budgetExhausted = true;
            if (got.Count > 0)
            {
                var cand = got[0];
                if (seenKeys.Add(cand.key ?? ""))
                {
                    offers.Add(new FarmFetchOffer
                    {
                        Candidate = cand,
                        ItemName = ch.Seed,
                        ItemId = seedId,
                        ChestX = cx,
                        ChestY = cy,
                        SeedRank = ch.Rank,
                    });
                }
            }
            else if (!run && !bud)
            {
                string routeWhy = FarmFetchBook.RouteBlockedWords(ch.Seed, ch.Count, 1, cx, cy, noRouteWhy);
                NoteNoFetch(FarmFetchLedger.Seed, ch.Seed, cx, cy, routeWhy, isRoute: true);
                AIPlayerSpikeMod.Log($"FARM FETCH: {routeWhy} — excluded chest ({cx},{cy}) until route changes");
            }
        }
    }

    // Builds direct Take/walk candidate for ground-fix blocks matching targetTileset.
    internal static bool GroundFixBlockCandidate(
        World w, Entity p, AIObservation o, string curKey,
        int2 fixTile, string targetTileset, IList<GroundFixBlock> blocks,
        out FarmFetchOffer offer, out bool anyRunning, out bool budgetExhausted, out bool bagFull,
        int needCount = 1)
    {
        offer = null;
        anyRunning = false;
        budgetExhausted = false;
        bagFull = false;
        var order = AIFarmGroundFix.TakeOrder(blocks, targetTileset);
        if (order.Count == 0) return false;

        for (int oi = 0; oi < order.Count; oi++)
        {
            string name = order[oi].Name;
            if (!Enum.TryParse(name, out ObjectID want) || want == ObjectID.None) continue;
            int bagRoom = RootPull.RoomUnits(w, p, want, 0);
            if (bagRoom < 0) bagRoom = AIBody.BagHasRoomFor(w, p, want) ? 1 : 0;
            int ask = FarmGroundFixBatchRules.AskCount(needCount, bagRoom, out bool itemBagFull);
            if (itemBagFull) { bagFull = true; continue; }

            var chests = new List<AIBase.ChestMem>();
            foreach (var c in AIBase.KnownChests())
            {
                if (!AIFarmSeedFetch.CountedReachable(c)) continue;
                if (!c.items.TryGetValue(want, out int cnt) || cnt <= 0) continue;
                if (IsBlocked(FarmFetchLedger.Block, name, c.tile.x, c.tile.y)) continue;
                chests.Add(c);
            }
            chests.Sort((a, b) =>
            {
                a.items.TryGetValue(want, out int cntA);
                b.items.TryGetValue(want, out int cntB);
                return FarmGroundFixBatchRules.CompareChestPriority(
                    cntA, math.distance(o.pos.xz, (float2)a.tile), a.tile.x, a.tile.y,
                    cntB, math.distance(o.pos.xz, (float2)b.tile), b.tile.x, b.tile.y,
                    ask);
            });

            for (int ci = 0; ci < chests.Count; ci++)
            {
                int cx = chests[ci].tile.x, cy = chests[ci].tile.y;
                var got = AIBase.ItemTakeCandidates(w, p, o, curKey,
                    id => id == want, ask, $"밭 바닥 고르기 ({fixTile.x},{fixTile.y})에 쓸 {name}이 기지 상자에 있음", true,
                    c => c != null && c.tile.x == cx && c.tile.y == cy && AIFarmSeedFetch.CountedReachable(c),
                    out bool run, out bool bud, out string nrWhy);
                if (run) anyRunning = true;
                if (bud) budgetExhausted = true;
                if (got.Count > 0)
                {
                    var cand = got[0];
                    offer = new FarmFetchOffer
                    {
                        Candidate = cand,
                        ItemName = name,
                        ItemId = want,
                        ChestX = cx,
                        ChestY = cy,
                    };
                    return true;
                }
                if (!run && !bud)
                    NoteNoFetch(FarmFetchLedger.Block, name, cx, cy, nrWhy, isRoute: true);
            }
        }
        return false;
    }
}
