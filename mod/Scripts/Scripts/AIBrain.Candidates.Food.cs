// Supplies healing choices before hunger food and chest supplies.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Networking;

public static partial class AIBrain
{
    private sealed partial class CandBuild
    {
        public void Healing()
        {
            if (o.health < o.maxHealth)
            {
                foreach (var hi in AIItems.HealingInInventory(server, player))
                {
                    string k = $"eat:{hi.id}";
                    if (k == curKey) continue;
                    lCombat.Add(new AICandidate { kind = "eat", key = k, itemId = hi.id, itemVariation = hi.variation, combatHeal = true, healOverTime = AIItems.HealOverTime(server, hi.id, hi.variation) });
                }
            }
        }

        public void Food()
        {
            // Hunger food / own-chest supplies remain choices with no goal and during combat too.
            lLife = new List<AICandidate>();
            try { lLife = AIFood.Candidates(server, player, o, curKey, lCombat); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: food candidates failed", e); }
            // hungry with no food in the bag (먹거리 자급): visible food sources are offered below (break / pick up)
            foodNeed = false;
            { try { foodNeed = AIFood.NeedsFood(server, player, o); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: food need failed", e); } }
            S._foodNeedNow = foodNeed;   // review 고칠 것-3
        }
    }
}
