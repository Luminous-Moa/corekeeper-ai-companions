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
