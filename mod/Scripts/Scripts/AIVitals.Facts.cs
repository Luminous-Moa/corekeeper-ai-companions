// AIVitals.Facts — read-only report snapshot builder for HP, fights, downs, losses and grave asks (Core/AIReportVitals), and the key a down's records share.
// Reads only pre-captured ReportFacts values, ECS health/condition components, and AIVitals.State; never calls AIExperience or DownLogFor.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIVitals
{
    internal static void TrackHp(int hp, float now) => AIReportVitals.TrackHp(ref S._hpSeen, ref S._hpSince, hp, now);
    internal static int BurnDotNow => AIAgent.Cur != null ? S.BurnDotNow : 0;
    internal static void SetBurnDotNow(int dot) { if (AIAgent.Cur != null) S.BurnDotNow = dot > 0 ? dot : 0; }

    /// <summary>The last down's event was written under this key.</summary>
    internal static void NameDown(string key) { if (S._downLoss != null) S._downLoss.Key = key; }

    /// <summary>The key of the down that left this grave; null: not known in this connection.</summary>
    internal static string DownKeyOf(Entity grave)
    {
        foreach (var t in TrackedGraves()) if (t.grave == grave) return t.loss.Key;
        return null;
    }

    internal static int MaxActiveDotValue(EntityManager em, Entity player)
    {
        if (player == Entity.Null) return 0;
        int max = 0;
        try
        {
            if (!em.Exists(player) || !em.HasBuffer<ConditionsBuffer>(player)) return 0;
            var cb = em.GetBuffer<ConditionsBuffer>(player, true);
            for (int i = 0; i < cb.Length; i++)
            {
                var c = cb[i].condition;
                if (c.toBeRemoved || c.conditionData.value <= 0) continue;
                if (IsDot(c.conditionData.conditionID.ToString()) && c.conditionData.value > max)
                    max = c.conditionData.value;
            }
        }
        catch { }
        return max;
    }

    internal static bool HasActiveDotCondition(World server, Entity player)
    {
        if (server == null || player == Entity.Null) return false;
        try { return MaxActiveDotValue(server.EntityManager, player) > 0; }
        catch { return false; }
    }

    // Delegates to the single shared healing potion cooldown reader in AICombatArms.
    public static float HealingPotionCooldownLeft(World server, Entity player)
        => AICombatArms.HealingPotionCooldownLeft(server, player);

    // Returns true when id is an instant healing medicine whose shared healing potion cooldown is active.
    public static bool IsInstantHealingPotionOnCooldown(World server, Entity player, ObjectID id, int variation, out float cd)
    {
        cd = 0f;
        if (!StepHealRule.IsMedicine(id.ToString()) || AIItems.HealOverTime(server, id, variation)) return false;
        cd = HealingPotionCooldownLeft(server, player);
        return cd > 0f;
    }

    internal struct DeferredEatHealth
    {
        public ObjectID Id;
        public int HpBefore;
        public bool EnemyNearAtStart;
        public bool FoodHurts;
        public float EatenAt;
        public int FightN;
    }

    public static float LastInstantPotionAteAgo(float now)
        => S._lastInstantPotionAteAt > -900f && now >= S._lastInstantPotionAteAt ? now - S._lastInstantPotionAteAt : -1f;

    public static void ScheduleEatHealthCheck(ObjectID id, int hpBefore, bool enemyNearAtStart, bool foodHurts, float now, int fightN = -1)
    {
        var list = S._pendingEatHealth;
        if (list.Count >= 4) list.RemoveAt(0);
        list.Add(new DeferredEatHealth { Id = id, HpBefore = hpBefore, EnemyNearAtStart = enemyNearAtStart, FoodHurts = foodHurts, EatenAt = now, FightN = fightN });
    }

    internal static bool EnemyNearForEat(World server, Entity player)
    {
        try { var o = AIObservation.Take(server, player, false); return o.enemies.Count > 0 && o.enemies[0].dist <= AIFoodEffectText.HarmEnemyRange; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: eat enemy check failed", e); return true; }
    }

    private static void PumpDeferredEatHealth(World server, Entity player, int curHp, float now)
    {
        var list = S._pendingEatHealth;
        if (list.Count == 0) return;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var item = list[i];
            if (now < item.EatenAt) { list.RemoveAt(i); continue; }
            if (now - item.EatenAt < 1.0f) continue;
            list.RemoveAt(i);
            if (now - item.EatenAt > 5.0f) continue;
            bool near = item.EnemyNearAtStart || EnemyNearForEat(server, player);
            if (item.FightN >= 0)
                AIPlayerSpikeMod.Log($"COMBAT-MEASURE eat after fight=#{item.FightN} id={item.Id}: hp {item.HpBefore}->{curHp} 1 s after eating");
            try { NoteAteHealth(item.Id, item.HpBefore, curHp, near, item.FoodHurts, now); } catch { }
        }
    }

    public static List<DownEntry> RecentDownEntries(int n)
    {
        try
        {
            var log = DownLogFor(AIPlayerSpikeMod.WorldId);
            if (log != null) return log.RecentEntries(n);
        }
        catch { }
        return new List<DownEntry>();
    }

    internal static ReportVitalsFacts VitalsFactsGather(World server, Entity player, ReportFacts f)
    {
        var o = f.O;
        int2 tile = AIBody.TileOf(o.pos);
        var em = server.EntityManager;
        var hp = new HpFact
        {
            Hp = o.health,
            MaxHp = o.maxHealth,
            TileX = tile.x,
            TileY = tile.y,
        };
        if (em.HasComponent<HealthRegenerationCD>(player))
        {
            var r = em.GetComponentData<HealthRegenerationCD>(player);
            hp.HasRegenCd = true;
            hp.RegenDelaySec = r.HealDelayAfterLeavingCombat;
            hp.RegenPctPer5Sec = r.NormalizedHealthIncreasePerFiveSeconds * 100f;
        }
        try
        {
            var run = new List<(string, int, float)>();
            foreach (var c in AIItems.RunningConditions(server, player)) run.Add((c.id.ToString(), c.value, c.left));
            float steady = StepHealRule.SteadyRegenPerSecond(
                EntityUtility.GetConditionEffectValue(ConditionEffect.HealOverTime, player, server),
                EntityUtility.GetConditionEffectValue(ConditionEffect.HealOverTimePercentage, player, server),
                run,
                o.maxHealth,
                EntityUtility.GetConditionValue(ConditionID.IncreasedHealthRegenEffectiveness, player, server),
                EntityUtility.GetConditionValue(ConditionID.Poisoned, player, server) > 0 && EntityUtility.GetConditionValue(ConditionID.ImmuneToPoison, player, server) == 0);
            hp.SteadyRegenPerSec = steady;
            hp.SteadyRegenApplies = steady >= StepHealRule.SteadyRegenSayFrom;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("hp note: the steady regeneration failed", e); }

        var bagHeals = AIItems.HealingInInventory(server, player);
        foreach (var h in bagHeals)
            hp.BagHeals.Add(new BagHealFood { ItemId = h.id.ToString(), Count = h.count, HealInfo = h.info });

        var supply = f.Supply;
        if (supply != null)
        {
            try
            {
                var table = ConditionsTable.GetTable();
                if (table != null && em.HasBuffer<ContainedObjectsBuffer>(player))
                {
                    var candidates = new HashSet<(string, int)>();
                    foreach (var h in bagHeals) candidates.Add((h.id.ToString(), h.variation));
                    supply = AIReportVitals.CaptureBagSupply(supply, f.Stock?.Inventory?.BagSlots,
                        (item, variant) => AIBase.InspectBagSupply(server, table, item, variant, candidates.Contains((item, variant))),
                        AIShare.OwedCount);
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("report: bag recovery supply incomplete", e); }
        }

        if (f.BaseChestHealingFoods != null)
        {
            for (int i = 0; i < f.BaseChestHealingFoods.Count; i++)
            {
                var cf = f.BaseChestHealingFoods[i];
                if (cf != null && cf.Count > 0)
                    hp.BaseChestHealingFoods.Add(new BaseChestHealFood { ItemId = cf.ItemId, Count = cf.Count });
            }
        }
        if (f.BagBuffPotions != null)
        {
            for (int i = 0; i < f.BagBuffPotions.Count; i++)
            {
                var bp = f.BagBuffPotions[i];
                if (bp != null && bp.Count > 0)
                    hp.BagBuffPotions.Add(new BuffPotionFact { ItemId = bp.ItemId, Count = bp.Count, EffectText = bp.EffectText });
            }
        }
        if (f.StandingBase.main && f.BaseChestBuffPotions != null)
        {
            for (int i = 0; i < f.BaseChestBuffPotions.Count; i++)
            {
                var bp = f.BaseChestBuffPotions[i];
                if (bp != null && bp.Count > 0)
                    hp.BaseChestBuffPotions.Add(new BuffPotionFact { ItemId = bp.ItemId, Count = bp.Count, EffectText = bp.EffectText });
            }
        }

        hp.StillSeconds = AIReportVitals.StillSeconds(S._hpSeen, S._hpSince, o.health, f.NowT, out bool hasHpSample);
        hp.HasHpSample = hasHpSample;

        var v = new ReportVitalsFacts
        {
            Unix = f.Unix,
            NowT = f.NowT,
            FightsNowT = f.FightsNowT,
            Hp = hp,
            Supply = supply,
            CanRecoverGrave = f.CanRecoverGrave,
        };

        if (f.HasBossCombat)
        {
            v.HasBossCombat = true;
            v.BossCombat = new BossCombatFact
            {
                BossName = f.BossCombat.BossName ?? "",
                Hp = f.BossCombat.Hp,
                MaxHp = f.BossCombat.MaxHp,
                HpPct = f.BossCombat.HpPct,
                ElapsedSec = (int)Math.Max(0, Math.Round(f.BossCombat.ElapsedSec)),
                InstantHealPotionsLeft = f.BossCombat.InstantHealPotionsLeft,
                ConsecutiveDowns = f.BossCombat.ConsecutiveDowns,
                AllowSource = f.BossCombat.AllowSource,
                InArena = f.BossCombat.InArena,
                ArenaX = f.BossCombat.ArenaTile.x,
                ArenaY = f.BossCombat.ArenaTile.y,
                HasEntryTile = f.BossCombat.HasEntryTile,
                EntryX = f.BossCombat.EntryTile.x,
                EntryY = f.BossCombat.EntryTile.y,
                ResetRadius = f.BossCombatResetRadius,
            };
        }

        if (f.HasCombatFlee && f.CombatFlee.Active && f.CombatFlee.EmergencyOppositeDetour)
        {
            v.HasCombatFlee = true;
            v.CombatFlee = new CombatFleeFact
            {
                Active = true,
                EmergencyOppositeDetour = true,
                AnchorLabel = f.CombatFlee.AnchorLabel ?? "",
                DestX = f.CombatFlee.DestX,
                DestY = f.CombatFlee.DestY,
                ThroughHazard = f.CombatFlee.ThroughHazard,
                ElapsedSec = (int)Math.Max(0, Math.Round(f.CombatFlee.ElapsedSec)),
            };
        }

        if (f.FightTally != null)
            foreach (var kv in f.FightTally) v.FightTally[kv.Key] = (kv.Value.fights, kv.Value.downs);

        var slicedFights = AIFightLog.Slice(f.FightRecords, f.FightsNowT, f.Slim, out int fightsMore, preserveAfterSeq: f.LastAnsweredTimelineSeq);
        v.FightsMore = fightsMore;
        foreach (var rec in slicedFights)
        {
            string topEnemy = "";
            if (rec.Enemies != null)
                foreach (var kv in rec.Enemies) { topEnemy = kv.Key; break; }
            v.Fights.Add(new FightFact
            {
                Id = rec.Id,
                Unix = rec.Unix,
                TimelineSeq = rec.TimelineSeq,
                At = rec.At,
                Secs = rec.Secs,
                AgoSeconds = (int)(f.FightsNowT - rec.At),
                TopEnemy = topEnemy,
                Enemies = rec.Enemies != null ? new Dictionary<string, int>(rec.Enemies) : new Dictionary<string, int>(),
                Fell = rec.Fell != null ? new Dictionary<string, int>(rec.Fell) : new Dictionary<string, int>(),
                Downs = rec.Downs,
                Damage = rec.Damage,
                EndHp = rec.EndHp,
                MaxHp = rec.MaxHp,
            });
        }
        if (v.Fights.Count > 0) v.LastFightMyDowns = v.Fights[v.Fights.Count - 1].Downs;

        int downsMore = 0;
        var downEntries = f.DownEntries ?? new List<DownEntry>();
        var keptDowns = !f.Slim ? downEntries
            : (f.NowUtc != default ? AIReportSlim.Downs(downEntries, f.Now, f.NowUtc, out downsMore, preserveAfterSeq: f.LastAnsweredTimelineSeq) : AIReportSlim.Downs(downEntries, f.Now, new DateTimeOffset(DateTime.SpecifyKind(f.Now, DateTimeKind.Local)), out downsMore, preserveAfterSeq: f.LastAnsweredTimelineSeq));
        v.DownsMore = downsMore;
        foreach (var d in keptDowns)
        {
            if (d == null) continue;
            v.Downs.Add(new DownFact
            {
                Id = d.Id,
                Unix = d.Unix,
                HasExactUnix = d.HasExactUnix,
                TimelineSeq = d.TimelineSeq,
                WallText = d.WallText ?? "",
                DisplayWallToken = d.DisplayWallToken ?? "",
                HasSpot = d.HasSpot,
                X = d.X,
                Z = d.Z,
                SpotXText = d.SpotXText ?? "",
                SpotZText = d.SpotZText ?? "",
                CauseText = d.CauseText ?? "",
                Killer = d.Killer ?? "",
                GoalText = d.GoalText ?? "",
                Enemies = d.Enemies != null ? new List<string>(d.Enemies) : new List<string>(),
                ReportLine = d.ReportLine ?? "",
            });
        }

        v.Losses.AddRange(DownLossFact.CaptureAll(S.Losses, f.NowT, f.Unix));

        foreach (var a in S.Asks)
        {
            if (!a.Open) continue;
            v.OpenRequests.Add(new GraveAskFact
            {
                GraveTile = AIPlaces.TileId(a.X, a.Z),
                Said = a.Said ?? "",
                Reply = a.Reply ?? "",
                AskedUnix = a.Unix,
                SaidUnix = a.SaidUnix,
                ReplyUnix = a.ReplyUnix,
                Times = a.Times,
                Downs = a.Downs,
                Heard = a.Heard,
            });
        }

        return v;
    }
}
