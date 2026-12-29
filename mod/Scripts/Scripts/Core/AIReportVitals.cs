// AIReportVitals — pure DTOs, HP stillness tracking, report renderers and body.vitals_facts v1 serializer.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

public sealed class BagHealFood
{
    public string ItemId = "";
    public int Count;
    public string HealInfo = "";
}

public sealed class BaseChestHealFood
{
    public string ItemId = "";
    public int Count;
}

public sealed class BuffPotionFact
{
    public string ItemId = "";
    public int Count;
    public string EffectText = "";
}

public readonly struct BuffCondInput
{
    public readonly int ConditionId;
    public readonly string CondName;
    public readonly int Value;
    public readonly float DurationSec;
    public readonly bool IsNegative;
    public readonly bool IsPermanent;

    public BuffCondInput(int conditionId, string condName, int value, float durationSec, bool isNegative, bool isPermanent)
    {
        ConditionId = conditionId;
        CondName = condName ?? "";
        Value = value;
        DurationSec = durationSec;
        IsNegative = isNegative;
        IsPermanent = isPermanent;
    }
}

public sealed class BaseChestHealInput
{
    public string ItemId = "";
    public int InChest;
    public long OpenedUnix;
    public bool Food;
    public bool Shared;
    public int BoardN;
    public int MineUnseen;
    public int SharedBudget;
}

public sealed class RecoverySupplyItem
{
    public string ItemId;
    public int Total, Variation;
    public int? Available;
    public long OpenedUnix;
    public bool Food;
}

public sealed class RecoverySupplyFact
{
    public string BaseId;
    public bool BagComplete;
    public List<RecoverySupplyItem> Bag = new List<RecoverySupplyItem>();
    public List<RecoverySupplyItem> Chests = new List<RecoverySupplyItem>();
}

public sealed class HpFact
{
    public int Hp, MaxHp, TileX, TileY;
    public bool HasRegenCd;
    public float RegenDelaySec;
    public float RegenPctPer5Sec;
    public float SteadyRegenPerSec;
    public bool SteadyRegenApplies;
    public bool HasHpSample;
    public float StillSeconds;
    public List<BagHealFood> BagHeals = new List<BagHealFood>();
    public List<BaseChestHealFood> BaseChestHealingFoods = new List<BaseChestHealFood>();
    public List<BuffPotionFact> BagBuffPotions = new List<BuffPotionFact>();
    public List<BuffPotionFact> BaseChestBuffPotions = new List<BuffPotionFact>();
}

public sealed class FightFact
{
    public long Id;
    public long Unix;
    public long TimelineSeq;
    public float At, Secs;
    public int AgoSeconds;
    public string TopEnemy = "";
    public Dictionary<string, int> Enemies = new Dictionary<string, int>();
    public Dictionary<string, int> Fell = new Dictionary<string, int>();
    public int Downs, Damage, EndHp, MaxHp;
}

public sealed class DownFact
{
    public long Id;
    public long Unix;
    public bool HasExactUnix;
    public long TimelineSeq;
    public string WallText = "";
    public string DisplayWallToken = "";
    public bool HasSpot;
    public double X, Z;
    public string SpotXText = "";
    public string SpotZText = "";
    public string CauseText = "";
    public string Killer = "";
    public string GoalText = "";
    public List<string> Enemies = new List<string>();
    public string ReportLine = "";
}

public sealed class DownLossFact
{
    private static readonly IReadOnlyDictionary<string, int> EmptyMap = new ReadOnlyDictionary<string, int>(new Dictionary<string, int>());
    private static readonly IReadOnlyList<string> EmptyList = Array.AsReadOnly(new string[0]);

    public int Down, AgoSeconds, FellX, FellZ;
    public float At;
    public long Unix;
    public int ItemsCount;
    public IReadOnlyDictionary<string, int> Items = EmptyMap;
    public bool HasRecovery;
    public IReadOnlyDictionary<string, int> Recovered;
    public IReadOnlyDictionary<string, int> Missing;
    public bool HasMissingFullNear;
    public string MissingFullNear = "";
    public string MissingWhy;
    public IReadOnlyList<(string Who, IReadOnlyDictionary<string, int> Items)> PickedBy;
    public bool GraveFound, GraveGone;
    public string GraveState = "";
    public int GraveX, GraveZ, RecoverDowns;
    public float GraveSeen = -1f;
    public IReadOnlyList<string> RecoverBy = EmptyList;

    public static List<DownLossFact> CaptureAll(IList<DownLoss> losses, float nowT, long nowUnix = 0)
    {
        var list = new List<DownLossFact>();
        if (losses == null || losses.Count == 0) return list;
        for (int i = 0; i < losses.Count; i++)
        {
            var l = losses[i];
            if (l == null) continue;
            var recoverBy = new List<string>();
            int recoverDowns = l.GraveFound && !l.Gone ? AIDownLossRules.RecoverSum(losses, l.GraveX, l.GraveZ, recoverBy) : 0;
            int agoSeconds = nowUnix > 0 && l.Unix > 0
                ? (int)Math.Max(0L, nowUnix - l.Unix)
                : (int)(nowT - l.At);
            bool groundLeft = AIDownLossRules.GroundLeft(l);
            IReadOnlyList<(string Who, IReadOnlyDictionary<string, int> Items)> pickedBy = null;
            if (l.PickedBy != null && l.PickedBy.Count > 0)
            {
                var whoKeys = new List<string>(l.PickedBy.Keys);
                whoKeys.Sort(StringComparer.Ordinal);
                var snap = new List<(string, IReadOnlyDictionary<string, int>)>(whoKeys.Count);
                for (int j = 0; j < whoKeys.Count; j++)
                {
                    var map = l.PickedBy[whoKeys[j]];
                    if (map != null && map.Count > 0)
                        snap.Add((whoKeys[j], AIReportVitals.CopyMap(map)));
                }
                if (snap.Count > 0) pickedBy = Array.AsReadOnly(snap.ToArray());
            }
            list.Add(new DownLossFact
            {
                Down = l.Down,
                At = l.At,
                Unix = l.Unix,
                AgoSeconds = agoSeconds,
                FellX = l.X,
                FellZ = l.Z,
                ItemsCount = l.Items?.Count ?? 0,
                Items = AIReportVitals.CopyMap(l.Items),
                HasRecovery = l.Recovered != null,
                Recovered = l.Recovered != null ? AIReportVitals.CopyMap(l.Recovered) : null,
                Missing = l.Recovered != null ? AIReportVitals.CopyMap(l.Missing) : null,
                HasMissingFullNear = groundLeft,
                MissingFullNear = groundLeft ? (l.MissingFullNear ?? "") : "",
                MissingWhy = groundLeft ? l.MissingWhy : null,
                PickedBy = pickedBy,
                GraveFound = l.GraveFound,
                GraveGone = l.Gone,
                GraveState = !l.GraveFound ? "" : (l.Gone ? "없어짐(그 자리에서 더는 보이지 않음)" : "남아 있음(마지막으로 본 때 기준)"),
                GraveX = l.GraveX,
                GraveZ = l.GraveZ,
                GraveSeen = l.GraveSeen,
                RecoverDowns = recoverDowns,
                RecoverBy = Array.AsReadOnly(recoverBy.ToArray()),
            });
        }
        return list;
    }
}

public sealed class GraveAskFact
{
    public string GraveTile = "", Said = "", Reply = "";
    public long AskedUnix, SaidUnix, ReplyUnix;
    public int Times, Downs;
    public bool Heard;
}

public sealed class BossCombatFact
{
    public string BossName = "";
    public int Hp;
    public int MaxHp;
    public float HpPct;
    public int ElapsedSec;
    public int InstantHealPotionsLeft;
    public int ConsecutiveDowns;
    public BossAllowSource AllowSource;
    public bool InArena;
    public int ArenaX;
    public int ArenaY;
    public bool HasEntryTile;
    public int EntryX;
    public int EntryY;
    public float ResetRadius;
}

public sealed class CombatFleeFact
{
    public bool Active;
    public bool EmergencyOppositeDetour;
    public string AnchorLabel = "";
    public int DestX;
    public int DestY;
    public bool ThroughHazard;
    public int ElapsedSec;
}

public sealed class ReportVitalsFacts
{
    public long Unix;
    public float NowT, FightsNowT;
    public HpFact Hp = new HpFact();
    public RecoverySupplyFact Supply;
    public bool CanRecoverGrave;
    public bool HasBossCombat;
    public BossCombatFact BossCombat;
    public bool HasCombatFlee;
    public CombatFleeFact CombatFlee;
    public List<FightFact> Fights = new List<FightFact>();
    public int FightsMore, LastFightMyDowns;
    public Dictionary<string, (int Fights, int Downs)> FightTally = new Dictionary<string, (int, int)>();
    public List<DownFact> Downs = new List<DownFact>();
    public int DownsMore;
    public List<DownLossFact> Losses = new List<DownLossFact>();
    public List<GraveAskFact> OpenRequests = new List<GraveAskFact>();
}

public static class AIReportVitals
{
    public const int SideV = 1;

    public static void TrackHp(ref int seen, ref float since, int hp, float now)
    {
        if (hp != seen) { seen = hp; since = now; }
    }

    public static float StillSeconds(int seen, float since, int hp, float now, out bool hasSample)
    {
        hasSample = seen != -1 && seen == hp;
        return hasSample ? Math.Max(0f, now - since) : 0f;
    }

    public static string MeHp(ReportVitalsFacts f)
    {
        var hp = f?.Hp;
        return hp == null ? "0/0" : $"{hp.Hp}/{hp.MaxHp}";
    }

    // Aggregates confirmed base-chest item counts while deducting each item's shared quota budget once across chests.
    public static Dictionary<string, int> SumConfirmedBaseChestItems(IList<BaseChestHealInput> entries)
    {
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        if (entries == null || entries.Count == 0) return totals;
        var remBudget = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e == null || string.IsNullOrEmpty(e.ItemId) || e.InChest <= 0) continue;
            int allowed;
            if (!e.Shared)
            {
                allowed = e.InChest;
            }
            else
            {
                if (!remBudget.TryGetValue(e.ItemId, out int rem))
                    rem = Math.Max(0, e.SharedBudget);
                int boardN = Math.Max(0, e.BoardN);
                int outside = Math.Max(0, e.InChest - boardN);
                int sharedInChest = e.InChest - outside;
                int gone = AIShareRules.MineGone(e.InChest, boardN, e.MineUnseen);
                if (gone > 0) rem = Math.Max(0, rem - gone);
                int takeShared = Math.Min(sharedInChest, rem);
                rem -= takeShared;
                remBudget[e.ItemId] = rem;
                allowed = outside + takeShared;
            }
            if (allowed <= 0) continue;
            totals[e.ItemId] = (totals.TryGetValue(e.ItemId, out int cur) ? cur : 0) + allowed;
        }
        return totals;
    }

    // Aggregates confirmed base-chest healing foods while deducting each item's shared quota budget once across chests.
    public static List<BaseChestHealFood> SumBaseChestHealingFoods(IList<BaseChestHealInput> entries, int maxItems = 6)
    {
        var totals = SumConfirmedBaseChestItems(entries);
        if (totals.Count == 0) return null;
        var res = new List<BaseChestHealFood>(totals.Count);
        foreach (var kv in totals) res.Add(new BaseChestHealFood { ItemId = kv.Key, Count = kv.Value });
        res.Sort((a, b) =>
        {
            int d = b.Count.CompareTo(a.Count);
            return d != 0 ? d : string.CompareOrdinal(a.ItemId, b.ItemId);
        });
        if (maxItems > 0 && res.Count > maxItems) res.RemoveRange(maxItems, res.Count - maxItems);
        return res;
    }

    public static List<RecoverySupplyItem> ChestSupply(List<BaseChestHealInput> entries)
    {
        var rows = new Dictionary<string, RecoverySupplyItem>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!rows.TryGetValue(e.ItemId, out var row))
                rows[e.ItemId] = row = new RecoverySupplyItem
                {
                    ItemId = e.ItemId, Available = 0, Food = e.Food, OpenedUnix = e.OpenedUnix
                };
            row.Total += e.InChest;
            row.OpenedUnix = Math.Min(row.OpenedUnix, e.OpenedUnix);
        }
        var allowed = SumBaseChestHealingFoods(entries, maxItems: 0);
        if (allowed != null)
            foreach (var a in allowed) rows[a.ItemId].Available = a.Count;
        return new List<RecoverySupplyItem>(rows.Values);
    }

    public static RecoverySupplyFact CaptureBagSupply(RecoverySupplyFact source, IList<StockBagSlotFact> slots,
        Func<string, int, (bool known, bool safeHeal, bool food)> inspect, Func<string, int> owedCount)
    {
        if (slots == null) return source;
        var supply = new RecoverySupplyFact { BaseId = source.BaseId, Chests = source.Chests };
        var items = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            if (!items.TryGetValue(slot.Item, out var variants))
                items[slot.Item] = variants = new Dictionary<int, int>();
            variants.TryGetValue(slot.Variation, out int n);
            variants[slot.Variation] = n + slot.Count;
        }
        bool complete = true;
        foreach (var item in items)
        {
            int? owed = null;
            int total = 0;
            foreach (int n in item.Value.Values) total += n;
            foreach (var variant in item.Value)
            {
                var effect = inspect(item.Key, variant.Key);
                if (!effect.known) { complete = false; continue; }
                if (!effect.safeHeal || variant.Value <= 0) continue;
                if (!owed.HasValue) owed = Math.Max(0, owedCount(item.Key));
                int? available = Math.Max(0, variant.Value - owed.Value);
                if (owed > 0 && owed < total && item.Value.Count > 1) available = null;
                supply.Bag.Add(new RecoverySupplyItem
                {
                    ItemId = item.Key, Variation = variant.Key, Total = variant.Value, Available = available, Food = effect.food
                });
            }
        }
        supply.BagComplete = complete;
        return supply;
    }

    public static string MeTile(ReportVitalsFacts f)
    {
        var hp = f?.Hp;
        return hp == null ? "0,0" : $"{hp.TileX},{hp.TileY}";
    }

    // Evaluates whether an edible item's conditions qualify as a timed positive buff potion and formats its Korean effect summary.
    public static bool TryFormatBuffPotionSpec(
        bool isEatable,
        bool isCooked,
        int hunger,
        bool heals,
        bool hurts,
        IReadOnlyList<BuffCondInput> conds,
        out string effectText)
    {
        effectText = "";
        if (!isEatable || isCooked || hunger > 0 || heals || hurts) return false;
        if (conds == null || conds.Count == 0) return false;
        var buffs = new List<(string Text, int Sec)>(conds.Count);
        for (int i = 0; i < conds.Count; i++)
        {
            var c = conds[i];
            if (c.IsNegative || c.IsPermanent) return false;
            if (c.DurationSec <= 0f || c.Value == 0) continue;
            var cw = AIGearWords.Cond(c.ConditionId);
            if (cw != null && cw.Hide) continue;
            string text = AIGearWords.Text(c.CondName, c.Value, cw);
            int sec = Math.Max(1, (int)Math.Round(c.DurationSec));
            buffs.Add((text, sec));
        }
        if (buffs.Count == 0) return false;
        bool sameSec = true;
        int firstSec = buffs[0].Sec;
        for (int i = 1; i < buffs.Count; i++)
        {
            if (buffs[i].Sec != firstSec) { sameSec = false; break; }
        }
        if (sameSec)
        {
            var texts = new string[buffs.Count];
            for (int i = 0; i < buffs.Count; i++) texts[i] = buffs[i].Text;
            effectText = $"{string.Join("·", texts)}, {firstSec}초";
        }
        else
        {
            var parts = new string[buffs.Count];
            for (int i = 0; i < buffs.Count; i++) parts[i] = $"{buffs[i].Text}({buffs[i].Sec}초)";
            effectText = string.Join("·", parts);
        }
        return true;
    }

    private static List<string> FormatBuffPotionList(IList<BuffPotionFact> list)
    {
        var parts = new List<string>();
        if (list == null || list.Count == 0) return parts;
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            if (b != null && b.Count > 0 && !string.IsNullOrEmpty(b.ItemId))
                parts.Add(string.IsNullOrEmpty(b.EffectText) ? $"{b.ItemId} {b.Count}" : $"{b.ItemId} {b.Count}({b.EffectText})");
        }
        return parts;
    }

    public static string HpNote(ReportVitalsFacts f)
    {
        var hp = f?.Hp ?? new HpFact();
        string regen;
        if (hp.HasRegenCd)
        {
            regen = hp.RegenPctPer5Sec > 0f
                ? $"싸움에서 벗어나 {hp.RegenDelaySec.ToString("F0", CultureInfo.InvariantCulture)}초 뒤부터 5초마다 최대 체력의 {hp.RegenPctPer5Sec.ToString("F0", CultureInfo.InvariantCulture)}%씩 저절로 참"
                : "가만히 있거나 기지에 있어도 저절로 차지 않음(자연 회복 0)";
        }
        else
        {
            regen = "가만히 있거나 기지에 있어도 저절로 차지 않음(이 캐릭터에는 자연 회복이 없음)";
        }
        if (hp.SteadyRegenApplies)
        {
            regen = $"이 캐릭터 고유의 자연 회복은 없지만, 지금 걸린 상태 효과(장비·근처 아군의 효과 등, 음식·물약의 지속 회복은 빼고)로 1초마다 약 {hp.SteadyRegenPerSec.ToString("0.#", CultureInfo.InvariantCulture)}씩 참(분당 약 {(hp.SteadyRegenPerSec * 60f).ToString("F0", CultureInfo.InvariantCulture)})";
        }
        string bagHeal;
        if (hp.BagHeals == null || hp.BagHeals.Count == 0)
        {
            bagHeal = "없음";
        }
        else
        {
            var parts = new List<string>(hp.BagHeals.Count);
            foreach (var h in hp.BagHeals) parts.Add($"{h.ItemId} {h.Count}({h.HealInfo})");
            bagHeal = string.Join(", ", parts);
        }
        string chestHeal = "";
        if (hp.Hp < hp.MaxHp && (hp.BagHeals == null || hp.BagHeals.Count == 0)
            && hp.BaseChestHealingFoods != null && hp.BaseChestHealingFoods.Count > 0)
        {
            var cparts = new List<string>(hp.BaseChestHealingFoods.Count);
            for (int i = 0; i < hp.BaseChestHealingFoods.Count; i++)
            {
                var cf = hp.BaseChestHealingFoods[i];
                if (cf != null && cf.Count > 0 && !string.IsNullOrEmpty(cf.ItemId))
                    cparts.Add($"{cf.ItemId} {cf.Count}");
            }
            if (cparts.Count > 0) chestHeal = $" 기지 상자 회복 음식: {string.Join(", ", cparts)}.";
        }
        string still = hp.Hp < hp.MaxHp && hp.HasHpSample && hp.StillSeconds >= 60f
            ? $" 지금 체력은 {(hp.StillSeconds / 60f).ToString("F0", CultureInfo.InvariantCulture)}분째 {hp.Hp}에서 그대로."
            : "";
        var bagBuffParts = FormatBuffPotionList(hp.BagBuffPotions);
        var chestBuffParts = FormatBuffPotionList(hp.BaseChestBuffPotions);
        string buffNote = "";
        if (bagBuffParts.Count > 0)
            buffNote += $" 가방의 버프 물약(전투 규칙 자동 미사용, 직접 use): {string.Join(", ", bagBuffParts)}.";
        if (chestBuffParts.Count > 0)
        {
            string label = bagBuffParts.Count > 0
                ? "본 기지 상자 가용 버프 물약(동료 몫 제외, 직접 take 후 use)"
                : "본 기지 상자 가용 버프 물약(동료 몫 제외, 전투 규칙 자동 미사용·직접 take 후 use)";
            buffNote += $" {label}: {string.Join(", ", chestBuffParts)}.";
        }
        return $"체력은 {regen}. 가방의 회복 음식: {bagHeal}.{chestHeal}{still}{buffNote}";
    }

    public static IReadOnlyDictionary<string, int> CopyMap(IDictionary<string, int> src)
    {
        var copy = new Dictionary<string, int>();
        if (src != null)
            foreach (var kv in src) copy[kv.Key] = kv.Value;
        return new ReadOnlyDictionary<string, int>(copy);
    }

    public static string FormatDownLine(DownFact d)
    {
        if (d == null) return "";
        string wallDisplay = !string.IsNullOrEmpty(d.DisplayWallToken) ? d.DisplayWallToken : (d.WallText ?? "");
        if (!string.IsNullOrEmpty(d.SpotXText) || !string.IsNullOrEmpty(d.SpotZText) || !string.IsNullOrEmpty(d.CauseText))
            return AIDownLog.FormatReportLine(wallDisplay, d.HasSpot, d.SpotXText, d.SpotZText, d.X, d.Z, d.CauseText);
        if (!string.IsNullOrEmpty(d.ReportLine)) return d.ReportLine;
        if (d.HasSpot && !string.IsNullOrEmpty(wallDisplay))
            return AIDownLog.FormatReportLine(wallDisplay, true, d.SpotXText, d.SpotZText, d.X, d.Z, d.CauseText);
        return "";
    }

    public static string LostOnDownJson(ReportVitalsFacts f, Func<string, string> esc)
    {
        if (f == null || f.Losses == null || f.Losses.Count == 0) return "[]";
        return AIDownLossRules.Json(f.Losses, f.NowT, esc ?? (s => s ?? ""));
    }

    public static string OpenRequestsField(ReportVitalsFacts f, Func<string, string> esc)
    {
        if (f == null || f.OpenRequests == null || f.OpenRequests.Count == 0) return "";
        string j = AIGraveAsk.Json(f.OpenRequests, f.Unix, esc ?? (s => s ?? ""));
        return j == "" ? "" : $"\"open_requests\":{j},";
    }

    // Formats the active allowed boss combat summary for state.body.boss_combat; returns null when inactive.
    public static string BossCombatLine(ReportVitalsFacts f)
    {
        if (f == null || !f.HasBossCombat || f.BossCombat == null) return null;
        var b = f.BossCombat;
        float clamped = float.IsNaN(b.HpPct) || float.IsInfinity(b.HpPct) ? 0f : Math.Max(0f, Math.Min(1f, b.HpPct));
        int pct = (int)Math.Round(clamped * 100f);
        string allowKo;
        switch (b.AllowSource)
        {
            case BossAllowSource.HostEngaged: allowKo = "호스트 교전"; break;
            case BossAllowSource.SelfHunt: allowKo = "직접 사냥"; break;
            case BossAllowSource.AllyHunt: allowKo = "동료 사냥 가세"; break;
            default: allowKo = "허용"; break;
        }
        float entrySafeRadius = (AICombatBoss.IsFinite(b.ResetRadius) && b.ResetRadius > 0f ? b.ResetRadius : 20f)
            + AICombatBoss.ExplicitRetreatExitMarginTiles;
        bool showEntry = b.HasEntryTile && AICombatBoss.IsBossRetreatGoal(
            isHome: false,
            hasDestTile: true,
            destX: b.EntryX,
            destY: b.EntryY,
            arenaX: b.ArenaX,
            arenaY: b.ArenaY,
            resetRadius: entrySafeRadius);
        string bossName = string.IsNullOrEmpty(b.BossName) ? "보스" : b.BossName;
        string arenaText = b.InArena ? "보스방 안" : "보스방 밖";
        string entryPart = showEntry ? $" · 진입 안전 자리 tile:{b.EntryX},{b.EntryY}" : "";
        return $"{bossName} HP {b.Hp}/{b.MaxHp}({pct}%) · 경과 {Math.Max(0, b.ElapsedSec)}초 · 내 즉시 치유 물약 {Math.Max(0, b.InstantHealPotionsLeft)}개 · 연속 쓰러짐 {Math.Max(0, b.ConsecutiveDowns)}회 · 허용 {allowKo} · {arenaText}{entryPart}";
    }

    // Formats the active emergency opposite-detour flee summary for state.body.combat_flee; returns null otherwise.
    public static string CombatFleeLine(ReportVitalsFacts f)
    {
        if (f == null || !f.HasCombatFlee || f.CombatFlee == null || !f.CombatFlee.Active || !f.CombatFlee.EmergencyOppositeDetour)
            return null;
        var cf = f.CombatFlee;
        string anchor = string.IsNullOrEmpty(cf.AnchorLabel) ? "" : $", 선택 앵커 {cf.AnchorLabel}";
        string hazard = cf.ThroughHazard ? ", 위험 지대 통과 중" : "";
        return $"비상 반대 우회 진행 중(원래 진행 방향 막힘 → tile:{cf.DestX},{cf.DestY} 방향{anchor}, 경과 {Math.Max(0, cf.ElapsedSec)}초{hazard})";
    }

    public static string BridgeJson(ReportVitalsFacts f, Func<string, string> esc)
    {
        if (f == null) return "{\"v\":0}";
        string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        string L(long n) => n.ToString(CultureInfo.InvariantCulture);
        string B(bool b) => b ? "true" : "false";
        string S(string s) => "\"" + (esc == null ? (s ?? "") : esc(s ?? "")) + "\"";
        string F(double v) => double.IsNaN(v) || double.IsInfinity(v) ? "0" : v.ToString(CultureInfo.InvariantCulture);
        string F1(float v) => float.IsNaN(v) || float.IsInfinity(v) ? "0" : Math.Round(v, 1).ToString(CultureInfo.InvariantCulture);

        void AppendMap(StringBuilder dst, Dictionary<string, int> map)
        {
            dst.Append('{');
            if (map != null)
            {
                bool first = true;
                foreach (var kv in map)
                {
                    if (!first) dst.Append(',');
                    first = false;
                    dst.Append(S(kv.Key)).Append(':').Append(N(kv.Value));
                }
            }
            dst.Append('}');
        }

        var hp = f.Hp ?? new HpFact();
        var sb = new StringBuilder();
        void AppendSupplyItems(List<RecoverySupplyItem> items, bool bag)
        {
            sb.Append('[');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var row = items[i];
                sb.Append("{\"item\":").Append(S(row.ItemId))
                  .Append(",\"total\":").Append(N(row.Total))
                  .Append(",\"available\":").Append(row.Available.HasValue ? N(row.Available.Value) : "null")
                  .Append(",\"food\":").Append(B(row.Food));
                if (bag) sb.Append(",\"variation\":").Append(N(row.Variation));
                else sb.Append(",\"opened_unix\":").Append(L(row.OpenedUnix));
                sb.Append('}');
            }
            sb.Append(']');
        }
        sb.Append("{\"v\":").Append(N(SideV));
        sb.Append(",\"unix\":").Append(L(f.Unix));
        sb.Append(",\"hp\":{\"now\":").Append(N(hp.Hp))
          .Append(",\"max\":").Append(N(hp.MaxHp))
          .Append(",\"tile\":[").Append(N(hp.TileX)).Append(',').Append(N(hp.TileY)).Append("]}");
        sb.Append(",\"can_recover_grave\":").Append(B(f.CanRecoverGrave));

        sb.Append(",\"fights\":[");
        if (f.Fights != null)
        {
            for (int i = 0; i < f.Fights.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var ff = f.Fights[i];
                sb.Append("{\"unix\":").Append(L(ff.Unix))
                  .Append(",\"ago_s\":").Append(N(ff.AgoSeconds))
                  .Append(",\"secs\":").Append(F1(ff.Secs))
                  .Append(",\"top_enemy\":").Append(S(ff.TopEnemy))
                  .Append(",\"enemies\":");
                AppendMap(sb, ff.Enemies);
                sb.Append(",\"fell\":");
                AppendMap(sb, ff.Fell);
                sb.Append(",\"downs\":").Append(N(ff.Downs))
                  .Append(",\"damage\":").Append(N(ff.Damage))
                  .Append(",\"end_hp\":").Append(N(ff.EndHp))
                  .Append(",\"max_hp\":").Append(N(ff.MaxHp)).Append('}');
            }
        }
        sb.Append("],\"last_fight_downs\":").Append(N(f.LastFightMyDowns));

        sb.Append(",\"downs\":[");
        if (f.Downs != null)
        {
            for (int i = 0; i < f.Downs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var d = f.Downs[i];
                sb.Append("{\"unix\":").Append(L(d.Unix))
                  .Append(",\"wall\":").Append(S(d.WallText))
                  .Append(",\"spot\":");
                if (d.HasSpot) sb.Append('[').Append(F(d.X)).Append(',').Append(F(d.Z)).Append(']');
                else sb.Append("null");
                sb.Append(",\"killer\":").Append(S(d.Killer))
                  .Append(",\"enemies\":[");
                if (d.Enemies != null)
                {
                    for (int k = 0; k < d.Enemies.Count; k++)
                    {
                        if (k > 0) sb.Append(',');
                        sb.Append(S(d.Enemies[k]));
                    }
                }
                sb.Append("]}");
            }
        }
        sb.Append(']');

        sb.Append(",\"losses\":[");
        if (f.Losses != null)
        {
            for (int i = 0; i < f.Losses.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var l = f.Losses[i];
                sb.Append("{\"down\":").Append(N(l.Down))
                  .Append(",\"ago_s\":").Append(N(l.AgoSeconds))
                  .Append(",\"fell\":[").Append(N(l.FellX)).Append(',').Append(N(l.FellZ)).Append(']')
                  .Append(",\"items_count\":").Append(N(l.ItemsCount))
                  .Append(",\"grave\":{\"found\":").Append(B(l.GraveFound))
                  .Append(",\"gone\":").Append(B(l.GraveGone))
                  .Append(",\"state\":").Append(S(l.GraveState))
                  .Append(",\"at\":");
                if (l.GraveFound) sb.Append('[').Append(N(l.GraveX)).Append(',').Append(N(l.GraveZ)).Append(']');
                else sb.Append("null");
                sb.Append("}}");
            }
        }
        sb.Append(']');

        sb.Append(",\"open_requests\":[");
        if (f.OpenRequests != null)
        {
            for (int i = 0; i < f.OpenRequests.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var r = f.OpenRequests[i];
                sb.Append("{\"grave\":").Append(S(r.GraveTile))
                  .Append(",\"times\":").Append(N(r.Times))
                  .Append(",\"downs\":").Append(N(r.Downs))
                  .Append(",\"heard\":").Append(B(r.Heard)).Append('}');
            }
        }
        sb.Append(']');
        var supply = f.Supply;
        if (!string.IsNullOrEmpty(supply?.BaseId))
        {
            sb.Append(",\"supply\":{\"base\":").Append(S(supply.BaseId))
              .Append(",\"bag_complete\":").Append(B(supply.BagComplete))
              .Append(",\"bag\":");
            AppendSupplyItems(supply.Bag, true);
            sb.Append(",\"chests_complete\":false,\"chests\":");
            AppendSupplyItems(supply.Chests, false);
            sb.Append('}');
        }
        sb.Append('}');
        return sb.ToString();
    }
}
