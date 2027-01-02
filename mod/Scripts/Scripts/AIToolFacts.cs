// AIToolFacts — the tool facts of a blocked step (AIToolPick words): the best tool of a kind this character can make now
// (AICraftChain.Craftable), the best known one with no place to make it and its chain, a broken one of the kind it carries and
// that piece's repair words. Scores: mining bonus then efficiency (Mining), item level (Hoe), water capacity (WaterCan), digging damage (Shovel).
using System;
using System.Collections.Generic;
using Unity.Entities;

internal static class AIToolFacts
{
    // The step's words for a missing farm tool; related: the tool it names and a broken one carried.
    internal static string Missing(World server, Entity player, ToolKind k, out List<string> related, bool head = true)
    {
        related = new List<string>();
        try
        {
            var c = AICraft.ChainInputFor(server, player); var made = AICraftChain.Craftable(c);
            ToolOption? best = null;
            string fbId = "", fbChain = "";
            if (BestCraftable(c, made, server, k, out var b)) best = b;
            else Fallback(c, made, server, k, -1, out fbId, out fbChain);
            string broken = Broken(server, player, k, out int slot);
            string repair = broken != "" ? AIMaintenance.RepairWords(server, player, slot) : "";
            related = AIStepResult.CleanRelatedItems(new[] { best.HasValue ? best.Value.Id : fbId, broken });
            return AIToolPick.MissingWords(k, best, fbId, fbChain, broken, repair, head);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("tool facts failed", e); related = new List<string>(); }
        return k == ToolKind.Shovel && !head ? "" : $"{AIToolPick.KindWord(k)} 없음";
    }

    // The step's words when the mining tool cannot break a wall of reduction needRed, with the same tool and damage the build
    // judged it by (AITunnel.PlannedDamage; haveGross: that damage); a tool to make is priced the same way (base + its bonus + the
    // lasting bonus). related: the better tool, the known one and a broken one carried.
    internal static string MiningShort(World server, Entity player, int needRed, out List<string> related, out int haveGross)
    {
        related = new List<string>();
        haveGross = 0;
        try
        {
            haveGross = AITunnel.PlannedDamage(server, player, out _, out _, out string tool);
            string haveId = tool == "맨손" ? "" : tool;
            int lasting = AIBasePlan.LastingMining(server, player);
            var c = AICraft.ChainInputFor(server, player); var made = AICraftChain.Craftable(c);
            ToolOption? better = null;
            int betterGross = 0, bestScore = -1;
            if (BestCraftable(c, made, server, ToolKind.Mining, out var b))
            {
                bestScore = b.Score1;
                int bg = AIHandCapabilities.Gross(AIMiningData.Bare, b.Score1, lasting);
                if (bg > haveGross) { better = b; betterGross = bg; }
            }
            string fbId = "", fbChain = "";
            if (!better.HasValue || betterGross <= needRed) Fallback(c, made, server, ToolKind.Mining, Math.Max(haveGross - AIMiningData.Bare - lasting, bestScore), out fbId, out fbChain);
            string broken = Broken(server, player, ToolKind.Mining, out int slot);
            string repair = broken != "" ? AIMaintenance.RepairWords(server, player, slot) : "";
            related = AIStepResult.CleanRelatedItems(new[] { better.HasValue ? better.Value.Id : "", fbId, broken });
            return AIToolPick.ShortWords(haveId, haveGross, needRed, better, betterGross, fbId, fbChain, broken, repair);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("tool facts failed", e); related = new List<string>(); }
        return "지금 가진 캐는 도구로 못 캠";
    }

    // The options of the kind that can be made now (a place known: the hand, a station in view, remembered, on the base board, in the bag).
    static List<ToolOption> Candidates(ChainInput c, Dictionary<string, ChainPlace> made, World server, ToolKind k)
    {
        var l = new List<ToolOption>();
        foreach (var kv in made)
        {
            if (!Enum.TryParse(kv.Key, out ObjectID id) || !OfKind(id, 0, k)) continue;
            var p = kv.Value;
            Score(server, id, 0, k, out int s1, out float s2);
            l.Add(new ToolOption { Id = kv.Key, Score1 = s1, Score2 = s2, PlaceWords = AICraftChain.PlaceText(p), Mats = c.Mats != null ? c.Mats(kv.Key) : new List<(string Item, int Need, int Have)>() });
        }
        return l;
    }

    static bool BestCraftable(ChainInput c, Dictionary<string, ChainPlace> made, World server, ToolKind k, out ToolOption best)
    {
        var l = Candidates(c, made, server, k);
        int i = AIToolPick.Best(l);
        best = i >= 0 ? l[i] : default;
        return i >= 0;
    }

    // The best known (open) tool of the kind with no place to make it now and a score above aboveScore1, and the chain to it.
    static bool Fallback(ChainInput c, Dictionary<string, ChainPlace> made, World server, ToolKind k, int aboveScore1, out string id, out string chain)
    {
        id = ""; chain = "";
        var l = new List<ToolOption>();
        foreach (var item in c.Open)
        {
            if (made.ContainsKey(item) || !Enum.TryParse(item, out ObjectID oid) || !OfKind(oid, 0, k)) continue;
            Score(server, oid, 0, k, out int s1, out float s2);
            if (s1 > aboveScore1) l.Add(new ToolOption { Id = item, Score1 = s1, Score2 = s2 });
        }
        int b = AIToolPick.Best(l);
        if (b < 0) return false;
        id = l[b].Id;
        var links = AICraftChain.Find(c, id, out bool unknown, out string stuck, out bool stuckLoop);
        chain = AICraftChain.Words(id, links, unknown, stuck, stuckLoop);
        return true;
    }

    // The broken piece of the kind among the carried slots with the highest Score1 (its id, "" none); slot: its bag slot.
    internal static string Broken(World server, Entity player, ToolKind k, out int slot)
    {
        slot = -1;
        string best = "";
        int bestScore = int.MinValue;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return best;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        foreach (int i in AIInventory.CarriedSlots(server, player))
        {
            if (i < 0 || i >= buf.Length || buf[i].objectID == ObjectID.None) continue;
            if (!PlayerController.ItemIsBroken(buf[i].objectData) || !OfKind(buf[i].objectID, buf[i].variation, k)) continue;
            Score(server, buf[i].objectID, buf[i].variation, k, out int s1, out _);
            if (s1 > bestScore) { bestScore = s1; best = buf[i].objectID.ToString(); slot = i; }
        }
        return best;
    }

    internal static bool OfKind(ObjectID id, int variation, ToolKind k)
    {
        if (k == ToolKind.Mining) return AIMiningData.IsMiningItem(id);
        ObjectInfo info = null;
        try { info = PugDatabase.GetObjectInfo(id, variation); } catch { return false; }
        if (info == null) return false;
        if (k == ToolKind.Shovel) return info.objectType == ObjectType.Shovel;
        return info.objectType == (k == ToolKind.Hoe ? ObjectType.Hoe : ObjectType.WaterCan);
    }

    static void Score(World server, ObjectID id, int variation, ToolKind k, out int s1, out float s2)
    {
        s2 = 0f;
        if (k == ToolKind.Mining)
        {
            AIMiningData.ItemMiningData(server, id, variation, out int bonus, out float cooldown, out _);
            s1 = bonus;
            s2 = AIHandCapabilities.MiningEfficiency(AIMiningData.Bare, bonus, cooldown);
        }
        else if (k == ToolKind.Hoe)
        {
            var em = server.EntityManager;
            AIGameData.LevelEntity(em, AIGameData.PrimaryPrefab(em, id, variation), variation, out int level);
            s1 = level;
        }
        else if (k == ToolKind.Shovel) s1 = AIFarmGroundFixRun.ShovelDamage(server, id, variation);
        else s1 = AIFarm.CanCapacity(server, id);
    }
}
