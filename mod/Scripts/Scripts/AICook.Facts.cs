// AICook.Facts — single-pass gather capture for cook report fields and can_do.cook (Core/AIReportWorld).
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AICook
{
    private static bool HasValidMainPair(World server, Entity player)
    {
        var idByName = new Dictionary<string, ObjectID>(StringComparer.Ordinal);
        var mainSlots = new List<(string id, int count)>();
        for (int i = AIInventory.MainStart(server, player); i < AIInventory.MainEnd(server, player); i++)
        {
            if (!AIInventory.Read(server, player, i, out var x) || x.amount <= 0 || !IsIngredient(server, x.objectID)) continue;
            string name = x.objectID.ToString();
            idByName[name] = x.objectID;
            mainSlots.Add((name, x.amount));
        }

        var predCache = new Dictionary<(ObjectID, ObjectID), bool>();
        bool IsValidPair(string aName, string bName)
        {
            if (!idByName.TryGetValue(aName, out var a) || !idByName.TryGetValue(bName, out var b)) return false;
            var key = (a, b);
            if (!predCache.TryGetValue(key, out bool valid))
            {
                valid = Predict(server, a, b) != null;
                predCache[key] = valid;
            }
            return valid;
        }

        AIReportWorld.SelectCookPairs(mainSlots, IsValidPair, out bool hasValidMainPair);
        return hasValidMainPair;
    }

    internal static CookFacts CaptureReport(World server, Entity player, Dictionary<ObjectID, int> invAll, int bagFoodCount, int hungerFromObs, long nowUnix)
    {
        var fullBag = new List<(string id, int count)>();
        if (invAll != null)
        {
            foreach (var kv in invAll)
            {
                if (kv.Value <= 0 || !IsIngredient(server, kv.Key)) continue;
                fullBag.Add((kv.Key.ToString(), kv.Value));
            }
        }

        fullBag.Sort((a, b) => string.CompareOrdinal(a.id, b.id));
        bool hasValidMainPair = HasValidMainPair(server, player);

        var inView = KnownPotsInView(server, player);
        var inViewFacts = new List<CookInViewPotFact>(inView.Count);
        foreach (var v in inView)
        {
            var u = UseOf(v);
            inViewFacts.Add(new CookInViewPotFact
            {
                X = v.tile.x,
                Y = v.tile.y,
                OutN = v.outN,
                Empty = v.Empty,
                UseKind = u.Kind,
                OutputMine = OutputMine(v),
                Look = v.Look,
                Avoid = PotUse.AvoidCopy(u),
            });
        }

        var memFacts = new List<CookMemPotFact>(S.pots.Count);
        foreach (var m in S.pots.Values)
        {
            memFacts.Add(new CookMemPotFact
            {
                X = m.tile.x,
                Y = m.tile.y,
                SeenUnix = m.seenUnix,
                Last = m.lastLook?.Copy(),
                Avoid = PotUse.AvoidCopy(m.avoidUse),
                OutN = m.outN,
                Busy = m.busy,
            });
        }

        int cookHunger = server.EntityManager.HasComponent<HungerCD>(player) ? hungerFromObs : -1;
        bool hungry = AIReportWorld.IsHungryForCook(cookHunger, AIFood.EatBelow, bagFoodCount);
        AIReportWorld.EvaluateCookPots(inViewFacts, memFacts, hungry, hasValidMainPair, out bool canCook, out bool hasOutput);

        return new CookFacts
        {
            Ingredients = fullBag,
            InViewPots = inViewFacts,
            MemPots = memFacts,
            CanCook = canCook,
            HasOutput = hasOutput,
        };
    }

    internal static bool CanCookNow(World server, Entity player)
    {
        if (HasValidMainPair(server, player)) return true;

        var inView = KnownPotsInView(server, player);
        var inViewFacts = new List<CookInViewPotFact>(inView.Count);
        foreach (var v in inView)
        {
            var u = UseOf(v);
            inViewFacts.Add(new CookInViewPotFact
            {
                X = v.tile.x,
                Y = v.tile.y,
                OutN = v.outN,
                Empty = v.Empty,
                UseKind = u.Kind,
                OutputMine = OutputMine(v),
            });
        }

        var memFacts = new List<CookMemPotFact>(S.pots.Count);
        foreach (var m in S.pots.Values)
        {
            memFacts.Add(new CookMemPotFact
            {
                X = m.tile.x,
                Y = m.tile.y,
                Avoid = PotUse.AvoidCopy(m.avoidUse),
                OutN = m.outN,
                Busy = m.busy,
            });
        }

        int cookHunger = server.EntityManager.HasComponent<HungerCD>(player) ? server.EntityManager.GetComponentData<HungerCD>(player).hunger : -1;
        bool hungry = AIReportWorld.IsHungryForCook(cookHunger, AIFood.EatBelow, AIFood.InBag(server, player).Count);
        AIReportWorld.EvaluateCookPots(inViewFacts, memFacts, hungry, false, out bool canCook, out _);
        return canCook;
    }
}
