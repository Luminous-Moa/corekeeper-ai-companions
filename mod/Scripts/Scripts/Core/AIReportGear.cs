// AIReportGear — immutable value snapshots and pure renderers for gear, repair station, maintenance and unused-gear report fields.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class GearAlertItemFact
{
    public int Slot;
    public string ItemId = "";
    public int Variation;
    public GearRole Role;
    public bool Broken;
    public int AmountAtEvent, MaxAtEvent;
    public bool HeldAtEvent;
    public long DetectedSeq;
    public long Episode;
    public long FirstUnix;
    public long LastUnix;
    public long DetectedUnix;

    public GearAlertItemFact Clone() => new GearAlertItemFact
    {
        Slot = Slot, ItemId = ItemId ?? "", Variation = Variation, Role = Role,
        Broken = Broken, AmountAtEvent = AmountAtEvent, MaxAtEvent = MaxAtEvent, HeldAtEvent = HeldAtEvent,
        DetectedSeq = DetectedSeq, Episode = Episode,
        FirstUnix = FirstUnix, LastUnix = LastUnix, DetectedUnix = DetectedUnix,
    };
}

public sealed class GearAlertEvent
{
    public long Id;
    public long FirstId;
    public long LastId;
    public long Unix;
    public long TimelineSeq;
    public int GoalRev;
    public string Trigger = "";
    public List<GearAlertItemFact> Items = new List<GearAlertItemFact>();

    public GearAlertEvent Clone()
    {
        var copy = new GearAlertEvent
        {
            Id = Id, FirstId = FirstId, LastId = LastId, Unix = Unix, TimelineSeq = TimelineSeq, GoalRev = GoalRev, Trigger = Trigger ?? "",
        };
        if (Items != null) foreach (var it in Items) if (it != null) copy.Items.Add(it.Clone());
        return copy;
    }
}

public sealed class GearAlertQueue
{
    public readonly List<GearAlertEvent> Pending = new List<GearAlertEvent>();
    public readonly List<GearAlertEvent> InFlight = new List<GearAlertEvent>();

    public bool HasPending => Pending.Count > 0;
    public bool HasInFlight => InFlight.Count > 0;

    public void Add(GearAlertEvent e)
    {
        if (e == null || e.Items == null || e.Items.Count == 0) return;
        MergeInto(Pending, e);
    }

    public List<GearAlertEvent> Take()
    {
        Lost();
        var taken = new List<GearAlertEvent>(Pending.Count);
        foreach (var e in Pending)
        {
            InFlight.Add(e);
            taken.Add(e.Clone());
        }
        Pending.Clear();
        return taken;
    }

    public void Answered() => InFlight.Clear();

    public void Lost()
    {
        if (InFlight.Count == 0) return;
        var merged = new List<GearAlertEvent>(InFlight.Count + Pending.Count);
        foreach (var e in InFlight) MergeInto(merged, e);
        foreach (var e in Pending) MergeInto(merged, e);
        Pending.Clear();
        Pending.AddRange(merged);
        InFlight.Clear();
    }

    public void Clear()
    {
        Pending.Clear();
        InFlight.Clear();
    }

    private static void MergeInto(List<GearAlertEvent> list, GearAlertEvent incoming)
    {
        long inFirstId = incoming.FirstId > 0 ? incoming.FirstId : incoming.Id;
        long inLastId = incoming.LastId > 0 ? incoming.LastId : incoming.Id;
        var added = new List<GearAlertItemFact>();
        for (int ii = 0; ii < incoming.Items.Count; ii++)
        {
            var item = incoming.Items[ii];
            if (item == null) continue;
            long baseUnix = item.DetectedUnix > 0 ? item.DetectedUnix : incoming.Unix;
            long inFirst = item.FirstUnix > 0 ? item.FirstUnix : baseUnix;
            long inLast = item.LastUnix > 0 ? item.LastUnix : (incoming.Unix > 0 ? incoming.Unix : baseUnix);
            bool updated = false;
            for (int li = 0; li < list.Count; li++)
            {
                var existing = list[li];
                for (int i = 0; i < existing.Items.Count; i++)
                {
                    var cur = existing.Items[i];
                    if (cur.Slot == item.Slot && string.Equals(cur.ItemId, item.ItemId, StringComparison.Ordinal) && cur.Variation == item.Variation)
                    {
                        bool newEpisode = item.Episode > 0 && item.Episode != cur.Episode;
                        if (newEpisode)
                        {
                            cur.Broken = item.Broken;
                            cur.AmountAtEvent = item.AmountAtEvent;
                            cur.MaxAtEvent = item.MaxAtEvent;
                            cur.HeldAtEvent = item.HeldAtEvent;
                            cur.Role = item.Role;
                            cur.DetectedSeq = item.DetectedSeq;
                            cur.Episode = item.Episode;
                            cur.DetectedUnix = item.DetectedUnix;
                            cur.FirstUnix = item.FirstUnix > 0 ? item.FirstUnix : baseUnix;
                            cur.LastUnix = item.LastUnix > 0 ? item.LastUnix : baseUnix;
                            bool evBroken = false;
                            for (int k = 0; k < existing.Items.Count; k++)
                                if (existing.Items[k] != null && existing.Items[k].Broken) { evBroken = true; break; }
                            existing.Trigger = evBroken ? "gear_broken" : "gear_worn";
                        }
                        else
                        {
                            cur.Broken = cur.Broken || item.Broken;
                            cur.AmountAtEvent = item.AmountAtEvent;
                            cur.MaxAtEvent = item.MaxAtEvent;
                            cur.HeldAtEvent = item.HeldAtEvent;
                            cur.Role = item.Role;
                            if (item.DetectedSeq > cur.DetectedSeq) cur.DetectedSeq = item.DetectedSeq;
                            cur.FirstUnix = cur.FirstUnix > 0 ? Math.Min(cur.FirstUnix, inFirst) : inFirst;
                            cur.LastUnix = Math.Max(cur.LastUnix, inLast);
                            if (cur.DetectedUnix <= 0) cur.DetectedUnix = item.DetectedUnix;
                            if (cur.Broken) existing.Trigger = "gear_broken";
                        }
                        if (existing.FirstId <= 0) existing.FirstId = existing.Id;
                        if (inFirstId > 0 && (existing.FirstId <= 0 || inFirstId < existing.FirstId)) existing.FirstId = inFirstId;
                        long curLastId = existing.LastId > 0 ? existing.LastId : existing.Id;
                        long nextLastId = Math.Max(curLastId, inLastId);
                        existing.LastId = nextLastId;
                        existing.Id = nextLastId;
                        if (incoming.Unix > existing.Unix) existing.Unix = incoming.Unix;
                        if (incoming.TimelineSeq > existing.TimelineSeq) existing.TimelineSeq = incoming.TimelineSeq;
                        if (incoming.GoalRev > 0) existing.GoalRev = incoming.GoalRev;
                        updated = true;
                        break;
                    }
                }
                if (updated) break;
            }
            if (!updated)
            {
                var cloned = item.Clone();
                if (cloned.FirstUnix <= 0) cloned.FirstUnix = baseUnix;
                if (cloned.LastUnix <= 0) cloned.LastUnix = baseUnix;
                added.Add(cloned);
            }
        }
        if (added.Count > 0)
        {
            bool anyBroken = false;
            for (int i = 0; i < added.Count; i++)
                if (added[i].Broken) { anyBroken = true; break; }
            list.Add(new GearAlertEvent
            {
                Id = inLastId,
                FirstId = inFirstId,
                LastId = inLastId,
                Unix = incoming.Unix,
                TimelineSeq = incoming.TimelineSeq,
                GoalRev = incoming.GoalRev,
                Trigger = anyBroken ? "gear_broken" : (string.IsNullOrEmpty(incoming.Trigger) ? "gear_worn" : incoming.Trigger),
                Items = added,
            });
        }
    }
}

public sealed class ShortageItemFact
{
    public string ItemId = "";
    public int Need, Have, Lack;
    public int Bag;   // the main bag's count (me.bag) when Have was judged
}

public sealed class MaintenanceShortageFact
{
    public long Unix;
    public int GoalRev;
    public string Mode = "", TargetItemId = "", Where = "";
    public int TargetSlot = -1;
    public List<ShortageItemFact> Items = new List<ShortageItemFact>();

    public MaintenanceShortageFact Clone()
    {
        var copy = new MaintenanceShortageFact
        {
            Unix = Unix, GoalRev = GoalRev, Mode = Mode ?? "", TargetItemId = TargetItemId ?? "",
            Where = Where ?? "", TargetSlot = TargetSlot,
        };
        if (Items != null) foreach (var it in Items) if (it != null) copy.Items.Add(new ShortageItemFact { ItemId = it.ItemId ?? "", Need = it.Need, Have = it.Have, Lack = it.Lack, Bag = it.Bag });
        return copy;
    }
}

public sealed class HandSnapshot
{
    public string ItemId = "";
    public int Slot = -1, Variation;
    public int Amount, Max;
    public GearRole Role;
    public int FillAmount, FillMax;
    public bool IsHandTool = true;
    public WearLevel Wear => AIGearWear.Level(Amount, Max);
}

public sealed class GearItemFact
{
    public int Slot;
    public string ItemId = "";
    public int Variation;
    public GearRole Role;
    public int Amount, Max;
    public bool Held;
    public int MineDamage, HitDamage;
    public int RepairCost = -1;
}

public sealed class GearInventorySnapshot
{
    public List<GearItemFact> Items = new List<GearItemFact>();
    public List<string> WornItemIds = new List<string>();
    public List<string> EmptySlots;   // the parts a gear set has (GearParts) with nothing on; null: not read
    public List<int> BrokenBagSlots = new List<int>();
    public bool HasDamagedGear;
}

public sealed class BuildMatFact
{
    public string ItemId = "";
    public int Need, Bag, Shared;
}

public sealed class RepairStationSnapshot
{
    public bool HasKnown;
    public int KnownX, KnownY;
    public bool BoardStationInBase, MemoryStationInBase;
    public bool StationInMyBag;
    public int ScrapBag, ScrapShared, ScrapGraves;
    public string ScrapGraveAt = "";
    public List<BuildMatFact> BuildRecipe = new List<BuildMatFact>();
}

public sealed class GearCaseFact
{
    public string ItemId = "";
    public string PlaceKind = "";
    public string PlaceWords = "";   // the slot's own words (a preset not worn); "" the words of PlaceKind
    public bool OfSet;               // a slot of a preset that holds a gear set
    public int Slot = -1, Amount, Max;
    public bool Armor;
    public int RepairScrap = -1;
    public bool RepairByGame;
    public int SalvageScrap = -1;
    public List<(string ItemId, int Min, int Max)> SalvageBack = new List<(string, int, int)>();
    public List<BuildMatFact> NewCost = new List<BuildMatFact>();
    public string NewAt = "";
}

public sealed class MaintainOptionsSnapshot
{
    public bool ShowFull;
    public List<GearCaseFact> Cases = new List<GearCaseFact>();
    public List<SalvageOption> SalvageCandidates = new List<SalvageOption>();
    public int UnusedSalvageCount;
    public int UnusedSalvageScrap;
    public List<string> UnusedSalvageSamples = new List<string>();
}

public sealed class MaintenanceSlotFact
{
    public string Kind = "";
    public string Mode = "", Where = "";
    public int SourceSlot = -1, InputSlot = -1;
    public string ItemId = "";
    public int ItemVariation, ItemAmount, ItemMax, ItemQuantity;
    public GearRole ItemRole;
    public int ItemFillAmount, ItemFillMax;
    public bool PutConfirmed, Upgraded, TakeConfirmed, Posted;
    public string Observation = "", Lost = "", AutoNote = "";
    public int RetainRunId;
    public string Leftover;   // the gear left in the own upgrade slot, in words (null: a request's own record)
}

public sealed class MaintenanceStateSnapshot
{
    public MaintenanceSlotFact Pending, Repair, Salvage;
    public MaintenanceResultFact Result;
}

public sealed class FirstRepairSnapshot
{
    public char Form;
    public string ChestKey = "";
    public int ChestN;
    public bool Carry => Form == 'F' || Form == 'b' || Form == 'c';
}

public sealed class UnusedGearDraft
{
    public GearFacts Facts;
    public List<string> KindOrder = new List<string>();
    public List<List<GearPiece>> KeptByKind = new List<List<GearPiece>>();
    public List<int> CutByKind = new List<int>();
    public List<GearPiece> Asked = new List<GearPiece>();
    public List<string> AskedKeys = new List<string>();
    public string Sig = "";
    public int Chars;
    public bool Short;   // one line per piece asked about, nothing compared: KindOrder holds "short" alone, KeptByKind that one list
}

public sealed class UnusedGearSnapshot
{
    public GearFacts Facts;
    public List<string> KindOrder = new List<string>();
    public List<List<GearPiece>> KeptByKind = new List<List<GearPiece>>();
    public List<int> CutByKind = new List<int>();
    public List<string> AskedKeys = new List<string>();
    public Dictionary<string, int> BrokenRepairCosts = new Dictionary<string, int>(StringComparer.Ordinal);
    public bool Short;
}

public sealed class BagTidyDraft
{
    public UnusedGearDraft UnusedGear;
}

public sealed class MeBagDeferEntry
{
    public string Item { get; }
    public int Count { get; }

    public MeBagDeferEntry(string item, int count)
    {
        Item = item ?? "";
        Count = count;
    }
}

public sealed class StoredSpecialEntry
{
    public string Item { get; }
    public int Count { get; }
    public string Where { get; }

    public StoredSpecialEntry(string item, int count, string where)
    {
        Item = item ?? "";
        Count = count;
        Where = where ?? "";
    }
}

public sealed class MeBodyFacts
{
    private static readonly IReadOnlyList<(string Item, int Count)> EmptyBag = Array.AsReadOnly(new (string, int)[0]);
    private static readonly IReadOnlyList<MeBagDeferEntry> EmptyDefer = Array.AsReadOnly(new MeBagDeferEntry[0]);
    private static readonly IReadOnlyList<StoredSpecialEntry> EmptyStored = Array.AsReadOnly(new StoredSpecialEntry[0]);

    public static readonly MeBodyFacts Empty = new MeBodyFacts(0, 0, 0, null, "", null, null);

    public int Hunger { get; }
    public int CoreDist { get; }
    public int EnemiesInView { get; }
    public IReadOnlyList<(string Item, int Count)> BagItems { get; }
    public string BagOutside { get; }
    public IReadOnlyList<MeBagDeferEntry> BagDefer { get; }
    public IReadOnlyList<StoredSpecialEntry> StoredSpecial { get; }
    public int BagFree { get; }
    public int BagTotal { get; }

    public MeBodyFacts(
        int hunger,
        int coreDist,
        int enemiesInView,
        IReadOnlyList<(string Item, int Count)> bagItems,
        string bagOutside,
        IReadOnlyList<MeBagDeferEntry> bagDefer,
        IReadOnlyList<StoredSpecialEntry> storedSpecial,
        int bagFree = 0,
        int bagTotal = 0)
    {
        Hunger = hunger;
        CoreDist = coreDist;
        EnemiesInView = enemiesInView;
        BagItems = CopyBag(bagItems);
        BagOutside = bagOutside ?? "";
        BagDefer = CopyDefer(bagDefer);
        StoredSpecial = CopyStored(storedSpecial);
        BagFree = bagFree;
        BagTotal = bagTotal;
    }

    private static IReadOnlyList<(string Item, int Count)> CopyBag(IReadOnlyList<(string Item, int Count)> src)
    {
        if (src == null || src.Count == 0) return EmptyBag;
        var arr = new (string, int)[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = (src[i].Item ?? "", src[i].Count);
        return Array.AsReadOnly(arr);
    }

    private static IReadOnlyList<MeBagDeferEntry> CopyDefer(IReadOnlyList<MeBagDeferEntry> src)
    {
        if (src == null || src.Count == 0) return EmptyDefer;
        var arr = new MeBagDeferEntry[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i] != null ? new MeBagDeferEntry(src[i].Item, src[i].Count) : new MeBagDeferEntry("", 0);
        return Array.AsReadOnly(arr);
    }

    private static IReadOnlyList<StoredSpecialEntry> CopyStored(IReadOnlyList<StoredSpecialEntry> src)
    {
        if (src == null || src.Count == 0) return EmptyStored;
        var arr = new StoredSpecialEntry[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i] != null ? new StoredSpecialEntry(src[i].Item, src[i].Count, src[i].Where) : new StoredSpecialEntry("", 0, "");
        return Array.AsReadOnly(arr);
    }
}

public sealed class ReportGearFacts
{
    public List<GearAlertEvent> AlertEvents = new List<GearAlertEvent>();
    public MaintenanceShortageFact Shortage;
    public HandSnapshot Hand = new HandSnapshot();
    public GearInventorySnapshot Inventory = new GearInventorySnapshot();
    public RepairStationSnapshot RepairStation = new RepairStationSnapshot();
    public MaintainOptionsSnapshot MaintainOptions = new MaintainOptionsSnapshot();
    public List<ReinforcePieceFact> ReinforceOptions;   // null or empty: the report has no reinforce_options
    public MaintenanceStateSnapshot Maintenance = new MaintenanceStateSnapshot();
    public FirstRepairSnapshot FirstRepair = new FirstRepairSnapshot();
    public UnusedGearSnapshot UnusedGear;
    public GearSlotHistorySnapshot SlotHistory;
    public DeepGearFacts Deep;   // for the member's deep thought only: in the bridge's side value, never in the report text (null: no ledger or bag read)
    public GearCalcFacts Calc;   // … and what its gear calculator reads (null: the deep thought off, or not read)
}

public static class AIReportGear
{
    public const int SideV = 2;

    public static bool MatchesHeldMaintenance(MaintenanceShortageFact shortage, IReadOnlyList<SideStep> planSteps)
    {
        if (shortage == null || planSteps == null) return false;
        if (!AIMaintenanceRules.CostGoal(true, shortage.Mode)) return false;
        if (shortage.TargetSlot < 0) return false;
        for (int i = 0; i < planSteps.Count; i++)
        {
            var st = planSteps[i];
            if (st == null || !string.Equals(st.At, "held", StringComparison.Ordinal)) continue;
            if (!string.Equals(st.Do, "maintain", StringComparison.Ordinal)) continue;
            if (!string.Equals(st.Mode, shortage.Mode, StringComparison.Ordinal)) continue;
            if (st.Slot != shortage.TargetSlot) continue;
            if (!string.IsNullOrEmpty(st.Item) && !string.IsNullOrEmpty(shortage.TargetItemId)
                && !string.Equals(st.Item, shortage.TargetItemId, StringComparison.Ordinal))
                continue;
            return true;
        }
        return false;
    }

    public static bool ShouldCarryShortage(int use, MaintenanceShortageFact lastShortage, int lastResultRev, IReadOnlyList<SideStep> planSteps)
        => lastShortage != null
           && lastShortage.GoalRev == lastResultRev
           && (use == AIMaintenanceRules.LastShow || MatchesHeldMaintenance(lastShortage, planSteps));

    public static RepairCtx ToRepairCtx(RepairStationSnapshot rs)
    {
        var ctx = new RepairCtx();
        if (rs == null) return ctx;
        ctx.ScrapBag = rs.ScrapBag;
        ctx.ScrapShared = rs.ScrapShared;
        ctx.ScrapGraves = rs.ScrapGraves;
        ctx.StationKey = rs.HasKnown ? AIRepairFacts.StationKey(rs.KnownX, rs.KnownY) : "";
        ctx.StationInBag = rs.StationInMyBag;
        if (rs.BuildRecipe != null)
            foreach (var m in rs.BuildRecipe)
                ctx.Build.Add((m.ItemId, m.Need, m.Bag, m.Shared));
        return ctx;
    }

    public static string PlaceText(string placeKind, int slot)
    {
        switch (placeKind)
        {
            case "head": return "머리 착용";
            case "chest": return "몸 착용";
            case "legs": return "다리 착용";
            case "bag":
            case "hand":
            case "":
            case null:
                return "슬롯 " + slot.ToString(CultureInfo.InvariantCulture);
            default:
                return "착용 " + placeKind;
        }
    }

    public static string FormatBuildMats(IList<BuildMatFact> mats, string sep = ", ")
    {
        if (mats == null || mats.Count == 0) return "";
        var parts = new List<string>(mats.Count);
        foreach (var m in mats)
            parts.Add($"{m.ItemId} {m.Need}({AIRepairFacts.Have(m.Bag, m.Shared, 0)})");
        return string.Join(sep, parts);
    }

    public static string HandText(HandSnapshot h)
    {
        if (h == null || string.IsNullOrEmpty(h.ItemId)) return "맨손";
        string st = h.Max > 0 ? AIGearWear.StateText(h.Amount, h.Max, h.Role)
            : h.FillMax > 0 ? $"채움 {h.FillAmount}/{h.FillMax}" : null;
        string notWeapon = !h.IsHandTool ? " (무기 아님)" : "";
        return (st == null ? h.ItemId : $"{h.ItemId} — {st}") + notWeapon;
    }

    public static string FormatAlertEvent(ReportGearFacts f, GearAlertEvent ev)
    {
        if (f == null || ev == null || ev.Items == null || ev.Items.Count == 0) return "";
        var parts = new List<string>(ev.Items.Count);
        if (f.Inventory == null)
        {
            for (int ii = 0; ii < ev.Items.Count; ii++)
            {
                var it = ev.Items[ii];
                if (it == null) continue;
                string role = AIGearWear.RoleName(it.Role);
                string held = it.HeldAtEvent ? ", 손" : "";
                string wasState = WasStateFacts(it);
                parts.Add($"{role} {it.ItemId}[슬롯 {it.Slot}{held}] {wasState} 감지 (현재 가방 상태를 읽지 못함)");
            }
            return string.Join(" / ", parts);
        }
        var ctx = ToRepairCtx(f.RepairStation);
        var inv = f.Inventory.Items ?? new List<GearItemFact>();
        var currentItems = ToGearItems(inv, ctx);
        for (int ii = 0; ii < ev.Items.Count; ii++)
        {
            var it = ev.Items[ii];
            if (it == null) continue;
            GearItemFact cur = FindCurrent(inv, it, f.SlotHistory);
            if (cur != null)
            {
                var curLevel = AIGearWear.Level(cur.Amount, cur.Max);
                if (curLevel != WearLevel.Broken && curLevel != WearLevel.Worn)
                {
                    parts.Add(RenderClearedAlert(it, cur, inv, f.SlotHistory));
                }
                else
                {
                    bool broken = curLevel == WearLevel.Broken;
                    var gi = ToGearItem(cur, broken ? ctx : null);
                    parts.Add(AIGearWear.AlertText(gi, broken, currentItems));
                }
            }
            else
            {
                var gi = new GearItem(it.Slot, it.ItemId, it.Variation, it.Role, it.AmountAtEvent, it.MaxAtEvent, it.HeldAtEvent);
                if (it.Broken) gi.Repair = AIRepairFacts.Words(AIGearWords.Repair(it.ItemId), ctx);
                parts.Add(AIGearWear.AlertText(gi, it.Broken, currentItems, missingFromBag: true));
            }
        }
        return string.Join(" / ", parts);
    }

    public static string GearAlertField(ReportGearFacts f)
    {
        if (f == null || f.AlertEvents == null || f.AlertEvents.Count == 0) return "";
        var parts = new List<string>(f.AlertEvents.Count);
        for (int ei = 0; ei < f.AlertEvents.Count; ei++)
        {
            string line = FormatAlertEvent(f, f.AlertEvents[ei]);
            if (!string.IsNullOrEmpty(line)) parts.Add(line);
        }
        return string.Join(" / ", parts);
    }

    private static string WasStateFacts(GearAlertItemFact it)
    {
        if (it.MaxAtEvent > 0)
        {
            string s = AIGearWear.StateFacts(it.Broken ? 0 : it.AmountAtEvent, it.MaxAtEvent);
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return it.Broken ? "부서짐" : "닳음";
    }

    private static string RenderClearedAlert(GearAlertItemFact it, GearItemFact cur, List<GearItemFact> inv, GearSlotHistorySnapshot history)
    {
        string head = $"{AIGearWear.RoleName(cur.Role)} {cur.ItemId}[슬롯 {cur.Slot}{(cur.Held ? ", 손" : "")}]";
        string wasShort = it.Broken ? "부서짐" : "닳음";
        string nowState = AIGearWear.StateFacts(cur.Amount, cur.Max) ?? $"내구도 {cur.Amount}/{cur.Max}";
        var resolved = AIGearSlotHistory.ResolveClearedAlert(it, history);
        if (resolved.Kind == ClearedAlertKind.Repaired)
            return $"{head} {wasShort} 감지 뒤 수리됨({nowState})";
        if (resolved.Kind == ClearedAlertKind.ReplacedOut)
        {
            var ch = resolved.Change;
            if (ch.Kind == GearSlotChangeKind.StoredToChest)
                return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 상자에 보관)";
            if (ch.Kind == GearSlotChangeKind.Dropped)
                return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 버림/전달)";
            if (ch.Kind == GearSlotChangeKind.MovedToStation)
                return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 정비 시설 칸으로 옮김)";
            if (ch.Kind == GearSlotChangeKind.MovedInBag && ch.OtherSlot >= 0)
            {
                GearItemFact moved = FindInSlot(inv, ch.OtherSlot, it.ItemId, it.Variation);
                if (moved != null)
                {
                    if (moved.Amount <= it.AmountAtEvent)
                    {
                        string movedState = AIGearWear.StateFacts(moved.Amount, moved.Max) ?? $"내구도 {moved.Amount}/{moved.Max}";
                        return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 슬롯 {ch.OtherSlot}로 옮김({movedState}))";
                    }
                    return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 슬롯 {ch.OtherSlot}로 옮김)";
                }
                if (cur.Role == GearRole.Armor)
                    return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 슬롯 {ch.OtherSlot}로 옮김)";
                return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; 이전 조각은 슬롯 {ch.OtherSlot}로 옮겼으나 지금 그 칸에 없음)";
            }
            return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState})";
        }
        if (resolved.Kind == ClearedAlertKind.ReplacedIn)
        {
            string fromText = resolved.Change.Kind == GearSlotChangeKind.TakenFromStation
                ? "정비 시설에서 회수한 장비로 바뀜"
                : "상자에서 꺼낸 장비로 바뀜";
            return $"{head} {wasShort} 감지 뒤 교체됨(지금 칸 {nowState}; {fromText})";
        }
        string wasFacts = WasStateFacts(it);
        return $"{head} {wasFacts} 감지 뒤 지금은 이 칸 내구도가 {nowState} 상태로 바뀜";
    }

    private static GearItemFact FindInSlot(List<GearItemFact> inv, int slot, string itemId, int variation)
    {
        if (inv == null || slot < 0) return null;
        for (int i = 0; i < inv.Count; i++)
        {
            var x = inv[i];
            if (x != null && x.Slot == slot && string.Equals(x.ItemId, itemId, StringComparison.Ordinal) && x.Variation == variation)
                return x;
        }
        return null;
    }

    private static GearItemFact FindCurrent(List<GearItemFact> inv, GearAlertItemFact ev, GearSlotHistorySnapshot history)
    {
        if (ev.Slot >= 0)
        {
            var atSlot = FindInSlot(inv, ev.Slot, ev.ItemId, ev.Variation);
            if (atSlot != null) return atSlot;
        }
        var departure = AIGearSlotHistory.ResolveSlotDeparture(ev, history);
        if (departure.Kind == SlotDepartureKind.DepartedBag)
            return null;
        GearItemFact fallback = null;
        for (int i = 0; i < inv.Count; i++)
        {
            var x = inv[i];
            if (x == null || !string.Equals(x.ItemId, ev.ItemId, StringComparison.Ordinal) || x.Variation != ev.Variation || x.Max <= 0)
                continue;
            var lv = AIGearWear.Level(x.Amount, x.Max);
            if (lv != WearLevel.Worn && lv != WearLevel.Broken) continue;
            if (ev.Broken == (lv == WearLevel.Broken)) return x;
            if (fallback == null) fallback = x;
        }
        return fallback;
    }

    public static string GearSummary(ReportGearFacts f)
    {
        if (f == null || f.Inventory == null) return "장비 상태를 읽지 못함";
        bool suppressRepair = f.MaintainOptions != null && f.MaintainOptions.ShowFull && f.MaintainOptions.Cases != null && f.MaintainOptions.Cases.Count > 0;
        var ctx = suppressRepair ? null : ToRepairCtx(f.RepairStation);
        var items = ToGearItems(f.Inventory.Items, ctx);
        return AIGearWear.Summary(items, !suppressRepair);
    }

    private static GearItem ToGearItem(GearItemFact g, RepairCtx ctx)
    {
        var item = new GearItem(g.Slot, g.ItemId, g.Variation, g.Role, g.Amount, g.Max, g.Held, g.MineDamage, g.HitDamage);
        if (ctx != null && g.Max > 0 && g.Amount <= 0)
            item.Repair = AIRepairFacts.Words(AIRepairFacts.PickCost(g.RepairCost, AIGearWords.Repair(g.ItemId)), ctx);
        return item;
    }

    private static List<GearItem> ToGearItems(IList<GearItemFact> src, RepairCtx ctx)
    {
        var list = new List<GearItem>(src?.Count ?? 0);
        if (src != null)
            foreach (var g in src)
                if (g != null) list.Add(ToGearItem(g, ctx));
        return list;
    }

    public static List<string> MaintainOptionsLines(ReportGearFacts f)
    {
        var lines = new List<string>();
        if (f?.MaintainOptions == null || !f.MaintainOptions.ShowFull || f.MaintainOptions.Cases == null || f.MaintainOptions.Cases.Count == 0)
            return lines;
        var rs = f.RepairStation ?? new RepairStationSnapshot();
        var have = new ScrapHave { Bag = rs.ScrapBag, Shared = rs.ScrapShared, Graves = rs.ScrapGraves, GraveAt = rs.ScrapGraveAt ?? "" };
        string repairAt = rs.HasKnown ? $"@{rs.KnownX},{rs.KnownY}" : rs.StationInMyBag ? AIRepairFacts.InBagWords : "";
        string build = !rs.HasKnown && repairAt == "" ? FormatBuildMats(rs.BuildRecipe, ", ") : "";
        var cases = new List<GearCase>(f.MaintainOptions.Cases.Count);
        foreach (var c in f.MaintainOptions.Cases)
        {
            if (c == null) continue;
            string back = "";
            if (c.SalvageBack != null && c.SalvageBack.Count > 0)
            {
                var bp = new List<string>(c.SalvageBack.Count);
                foreach (var x in c.SalvageBack)
                    bp.Add(x.ItemId + " " + (x.Min == x.Max ? x.Min.ToString(CultureInfo.InvariantCulture) : x.Min.ToString(CultureInfo.InvariantCulture) + "~" + x.Max.ToString(CultureInfo.InvariantCulture)));
                back = string.Join(", ", bp);
            }
            cases.Add(new GearCase
            {
                Id = c.ItemId ?? "",
                Place = string.IsNullOrEmpty(c.PlaceWords) ? PlaceText(c.PlaceKind, c.Slot) : c.PlaceWords,
                OfSet = c.OfSet,
                Amount = c.Amount,
                Max = c.Max,
                Armor = c.Armor,
                RepairScrap = c.RepairScrap,
                RepairByGame = c.RepairByGame,
                RepairAt = repairAt,
                SalvageScrap = c.SalvageScrap,
                SalvageBack = back,
                NewCost = FormatBuildMats(c.NewCost, ", "),
                NewAt = c.NewAt ?? "",
            });
        }
        var cands = f.MaintainOptions.SalvageCandidates ?? new List<SalvageOption>();
        foreach (var c in cases) lines.Add(AIGearCompare.Line(c, have, cands, build));
        string set = AIGearCompare.SetLine(cases, have, cands);
        if (set != "") lines.Add(set);
        if (f.MaintainOptions.UnusedSalvageCount > 0)
        {
            string samples = "";
            if (f.MaintainOptions.UnusedSalvageSamples != null && f.MaintainOptions.UnusedSalvageSamples.Count > 0)
            {
                samples = ", " + string.Join("·", f.MaintainOptions.UnusedSalvageSamples)
                    + (f.MaintainOptions.UnusedSalvageCount > f.MaintainOptions.UnusedSalvageSamples.Count ? " 등" : "");
            }
            lines.Add($"본 기지 상자의 안 씀 장비 분해 후보: {f.MaintainOptions.UnusedSalvageCount}개(예상 ScrapPart +{f.MaintainOptions.UnusedSalvageScrap}{samples}) — maintain salvage from:\"unused\"로 꺼내 분해");
        }
        return lines;
    }

    public static string MaintainOptionsField(ReportGearFacts f, Func<string, string> esc)
    {
        if (f == null) return "";
        var lines = MaintainOptionsLines(f);
        if (lines.Count == 0) return "";
        return "\"maintain_options\":[" + string.Join(",", lines.ConvertAll(l => "\"" + (esc == null ? l : esc(l)) + "\"")) + "],";
    }

    public static string SlotItemText(MaintenanceSlotFact p)
    {
        if (p == null || string.IsNullOrEmpty(p.ItemId)) return "빈칸";
        string st = p.ItemMax > 0 ? AIGearWear.StateText(p.ItemAmount, p.ItemMax, p.ItemRole)
            : p.ItemFillMax > 0 ? $"채움 {p.ItemFillAmount}/{p.ItemFillMax}" : null;
        return $"{p.ItemId}(변형 {p.ItemVariation}, {(st == null ? "" : st + ", ")}개수 {p.ItemQuantity})";
    }

    public static string RenderLost(MaintenanceSlotFact p)
    {
        if (p == null || string.IsNullOrEmpty(p.Lost)) return "";
        string what = $"자기 pending 장비 {SlotItemText(p)}(원래 슬롯 {p.SourceSlot}, 투입 {(p.PutConfirmed ? "확인" : "미확인")}, 레벨 변화 {(p.Upgraded ? "확인" : "미확인")})를 {p.Where}에서 돌려받을 수 없음: {p.Lost}(직접 보고 확인)";
        return what + ". 자기 업그레이드 칸은 이 캐릭터의 칸이라 다른 플레이어가 꺼낼 수 없음; 어디로 갔는지는 확인 못 함";
    }

    public static string ShortageHint(string mode, bool scrapShort, ChestBlock block = null)
        => !AIRepairFacts.NeedsMaterials(block) ? ""
            : AIMaintenanceRules.InPlace(mode) && scrapShort
            ? "상자 꺼내기·장비 분해(maintain salvage)로 폐품 조각 확보 필요"
            : "상자 꺼내기/준비 필요";

    public static string RenderPending(MaintenanceSlotFact p)
    {
        if (p == null) return null;
        string posted = p.Posted ? "요청 처리 대기 중" : "게시된 요청 없음";
        string lost = string.IsNullOrEmpty(p.Lost) ? "" : " " + RenderLost(p);
        if (p.Leftover != null) return $"네 업그레이드 칸에 {p.Leftover}이(가) 남아 있음 — 어디서든 maintain recover로 가방에 꺼낼 수 있고, 꺼내기 전에는 다른 장비를 업그레이드할 수 없음{(string.IsNullOrEmpty(p.Observation) ? "" : ". " + p.Observation)}{lost}";
        // A reinforcement stays in its slot and changes no level: only where it is and how far its request got.
        if (p.Mode == "reinforce") return $"진행 중 정비({AIMaintenanceRules.ModeWord(p.Mode)}, {p.Where}, 칸 {p.SourceSlot}): {posted}. {p.Observation}{lost}";
        return $"진행 중 정비({p.Mode}, {p.Where}, 원래 슬롯 {p.SourceSlot}): 투입 {(p.PutConfirmed ? "양쪽 확인" : "미확인")}, 레벨 변화 {(p.Upgraded ? "확인" : "미확인")}, 가방 회수 {(p.TakeConfirmed ? "확인" : "미확인")}, {posted}. {p.Observation}{lost}";
    }

    public static string RenderSalvage(MaintenanceSlotFact p)
    {
        if (p == null) return null;
        string posted = p.Posted ? "요청 처리 대기 중" : "게시된 요청 없음";
        string put = p.PutConfirmed ? "양쪽 확인(물건은 분해대 칸에 있음)" : "미확인";
        string auto = string.IsNullOrEmpty(p.AutoNote) ? "" : " " + p.AutoNote;
        return $"진행 중 분해({p.Where}, 원래 슬롯 {p.SourceSlot}, {SlotItemText(p)}): 분해대 칸 {p.InputSlot} 투입 {put}, {posted}. {p.Observation}{auto}";
    }

    public static string MaintenanceOngoingText(ReportGearFacts f)
    {
        var m = f?.Maintenance;
        if (m == null) return "";
        var parts = new List<string>(3);
        if (m.Pending != null) parts.Add(RenderPending(m.Pending));
        if (m.Repair != null) parts.Add(RenderPending(m.Repair));
        if (m.Salvage != null) parts.Add(RenderSalvage(m.Salvage));
        return parts.Count == 0 ? "" : string.Join(" / ", parts);
    }

    public static string MaintenanceResultText(ReportGearFacts f)
    {
        var m = f?.Maintenance;
        if (m == null || m.Result == null || m.Result.Kind == MaintenanceResultKind.None) return "";
        return AIMaintenanceFacts.SuppressRetainDuplicate(m) ? "" : AIMaintenanceFacts.RenderResult(m.Result);
    }

    public static string MaintenanceObservationField(ReportGearFacts f)
    {
        var m = f?.Maintenance;
        if (m == null) return AIMaintenanceRules.ReportText(null, null, null, "");
        string last = AIMaintenanceFacts.SuppressRetainDuplicate(m) ? "" : AIMaintenanceFacts.RenderResult(m.Result);
        return AIMaintenanceRules.ReportText(
            m.Pending == null ? null : RenderPending(m.Pending),
            m.Repair == null ? null : RenderPending(m.Repair),
            m.Salvage == null ? null : RenderSalvage(m.Salvage),
            last);
    }

    public static string FirstRepairField(ReportGearFacts f, Func<string, string> esc)
    {
        if (f == null) return "";
        var fr = f.FirstRepair;
        if (fr == null) return "";
        string field = AIFirstRepairRules.FieldOf(fr.Form);
        if (string.IsNullOrEmpty(field)) return "";
        var mats = new List<FirstRepairMat>();
        if (f.RepairStation?.BuildRecipe != null)
            foreach (var m in f.RepairStation.BuildRecipe)
                mats.Add(new FirstRepairMat { Item = m.ItemId, Need = m.Need, Bag = m.Bag, Shared = m.Shared });
        IList<FirstRepairMat> useMats = mats.Count > 0 ? (IList<FirstRepairMat>)mats : AIFirstRepairRules.DefaultRecipe;
        string text;
        switch (fr.Form)
        {
            case 'F': text = AIFirstRepairRules.TextF(useMats); break;
            case 'b': text = AIFirstRepairRules.TextFb; break;
            case 'c': text = AIFirstRepairRules.TextFc(fr.ChestKey, fr.ChestN); break;
            case 'N': text = AIFirstRepairRules.TextN(useMats); break;
            default: return "";
        }
        return $"\"{field}\":\"{(esc == null ? text : esc(text))}\",";
    }

    // Selects unused-gear pieces per kind and applies the LineChars cap once, fixing the u1..uk order before rendering.
    public static UnusedGearDraft SelectUnusedGear(GearFacts f, Func<GearPiece, bool> ask)
    {
        var res = new UnusedGearDraft { Facts = f };
        if (f == null || f.Pieces == null) return res;
        var kinds = new List<string>();
        foreach (var p in f.Pieces) if (p != null && p.Kind != "" && !kinds.Contains(p.Kind) && ask != null && ask(p)) kinds.Add(p.Kind);
        kinds.Sort(StringComparer.Ordinal);
        int u = 0;
        var sig = new List<string>();
        foreach (var kind in kinds)
        {
            if (res.KindOrder.Count >= AIUnusedGear.LinesMax) break;
            var all = f.Pieces.FindAll(p => p != null && p.Kind == kind && !(p.Guard && p.Owner == f.Me && p.At == GearAt.Bag));
            all.Sort(UnusedOrder);
            var asked = new HashSet<GearPiece>();
            foreach (var p in all) if (ask(p)) asked.Add(p);
            int best = AIUnusedGear.KindBest(f.Pieces, kind);
            var items = LevelCounts(all);
            var keep = new List<GearPiece>(all);
            int cut = 0;
            string line = RenderUnusedKindLine(f, kind, all, keep, asked, u, items, best, cut, null);
            while (line.Length > AIUnusedGear.LineChars && keep.Count > 0)
            {
                int i = keep.FindLastIndex(p => !asked.Contains(p));
                if (i < 0) i = keep.Count - 1;
                keep.RemoveAt(i);
                cut++;
                line = RenderUnusedKindLine(f, kind, all, keep, asked, u, items, best, cut, null);
            }
            if (!keep.Exists(asked.Contains)) continue;
            res.KindOrder.Add(kind);
            res.KeptByKind.Add(keep);
            res.CutByKind.Add(cut);
            res.Chars += line.Length;
            foreach (var p in keep)
            {
                if (asked.Contains(p)) { res.Asked.Add(p); res.AskedKeys.Add(p.Key); u++; sig.Add(p.Key + ":" + AIUnusedGear.DurWord(p.Amount, p.Max)); }
                else sig.Add("~" + p.Key + ":" + AIUnusedGear.DurWord(p.Amount, p.Max));
            }
        }
        sig.Sort(StringComparer.Ordinal);
        res.Sig = string.Join(",", sig);
        return res;
    }

    // Selects at most AIUnusedAsk.GearMax pieces for the question that compares nothing: by kind, within it as UnusedOrder.
    public static UnusedGearDraft SelectShortGear(GearFacts f, Func<GearPiece, bool> ask)
    {
        var res = new UnusedGearDraft { Facts = f, Short = true };
        var list = f.Pieces.FindAll(p => ask(p));
        list.Sort((a, b) => { int d = string.CompareOrdinal(a.Kind, b.Kind); return d != 0 ? d : UnusedOrder(a, b); });
        if (list.Count > AIUnusedAsk.GearMax) list.RemoveRange(AIUnusedAsk.GearMax, list.Count - AIUnusedAsk.GearMax);
        if (list.Count == 0) return res;
        res.KindOrder.Add("short"); res.KeptByKind.Add(list); res.CutByKind.Add(0);
        var sig = new List<string>();
        foreach (var p in list)
        {
            res.Asked.Add(p); res.AskedKeys.Add(p.Key); res.Chars += ShortGearLine(p, res.Asked.Count, f.Me, null).Length;
            sig.Add(p.Key + ":" + AIUnusedGear.DurWord(p.Amount, p.Max));
        }
        sig.Sort(StringComparer.Ordinal);
        res.Sig = string.Join(",", sig);
        return res;
    }
    private static string ShortGearLine(GearPiece p, int u, string me, Func<GearPiece, string> repairOf)
    {
        bool priced = repairOf != null && p.Max > 0 && p.Amount <= 0;
        return AIUnusedGear.PieceText(p, u, me, false, -1, priced, priced ? repairOf(p) : null) + (p.Value < 0 && p.Effects.Count == 0 && p.Use == "" ? " (용도 정보 없음)" : "");
    }

    // Renders the already-selected unused-gear lines with repair words from RepairStationSnapshot without re-cutting LineChars.
    public static List<string> UnusedGearLines(ReportGearFacts f)
    {
        var lines = new List<string>();
        var u = f?.UnusedGear;
        if (u?.Facts == null || u.KindOrder == null || u.KindOrder.Count == 0) return lines;
        var ctx = ToRepairCtx(f.RepairStation);
        var askedKeys = new HashSet<string>(u.AskedKeys ?? new List<string>(), StringComparer.Ordinal);
        Func<GearPiece, string> repairOf = p =>
        {
            if (p == null || p.Max <= 0 || p.Amount > 0) return "";
            int cost = u.BrokenRepairCosts != null && u.BrokenRepairCosts.TryGetValue(p.Key, out int c) ? c : -1;
            return AIRepairFacts.Words(AIRepairFacts.PickCost(cost, AIGearWords.Repair(p.Item)), ctx);
        };
        if (u.Short)
        {
            foreach (var p in u.KeptByKind[0]) lines.Add(ShortGearLine(p, lines.Count + 1, u.Facts.Me, repairOf));
            return lines;
        }
        int seq = 0;
        for (int ki = 0; ki < u.KindOrder.Count && ki < u.KeptByKind.Count; ki++)
        {
            string kind = u.KindOrder[ki];
            var keep = u.KeptByKind[ki];
            int cut = ki < u.CutByKind.Count ? u.CutByKind[ki] : 0;
            var all = u.Facts.Pieces.FindAll(p => p != null && p.Kind == kind && !(p.Guard && p.Owner == u.Facts.Me && p.At == GearAt.Bag));
            all.Sort(UnusedOrder);
            int best = AIUnusedGear.KindBest(u.Facts.Pieces, kind);
            var items = LevelCounts(all);
            var asked = new HashSet<GearPiece>();
            foreach (var p in keep) if (askedKeys.Contains(p.Key)) asked.Add(p);
            lines.Add(RenderUnusedKindLine(u.Facts, kind, all, keep, asked, seq, items, best, cut, repairOf));
            foreach (var p in keep) if (asked.Contains(p)) seq++;
        }
        return lines;
    }

    public static string MeField(MeBodyFacts me, ReportVitalsFacts vitals, ReportGearFacts gear, Func<string, string> esc)
    {
        var m = me ?? MeBodyFacts.Empty;
        string E(string s) => esc == null ? (s ?? "") : esc(s ?? "");
        var sb = new StringBuilder();
        sb.Append("\"me\":{\"hp\":\"").Append(AIReportVitals.MeHp(vitals))
          .Append("\",\"hunger\":").Append(m.Hunger)
          .Append(",\"hand\":\"").Append(E(HandText(gear?.Hand)))
          .Append("\",\"core_dist\":").Append(m.CoreDist)
          .Append(",\"tile\":\"").Append(AIReportVitals.MeTile(vitals))
          .Append("\",\"bag\":{");
        if (m.BagItems != null)
        {
            for (int i = 0; i < m.BagItems.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(E(m.BagItems[i].Item)).Append("\":").Append(m.BagItems[i].Count);
            }
        }
        sb.Append("},");
        if (m.BagTotal > 0)
            sb.Append("\"bag_free\":\"").Append(m.BagFree).Append('/').Append(m.BagTotal).Append("\",");
        if (!string.IsNullOrEmpty(m.BagOutside))
            sb.Append("\"bag_outside\":\"").Append(E(m.BagOutside)).Append("\",");
        if (m.BagDefer != null && m.BagDefer.Count > 0)
        {
            var pairs = new List<(string item, int n)>(m.BagDefer.Count);
            for (int i = 0; i < m.BagDefer.Count; i++)
            {
                var d = m.BagDefer[i];
                if (d != null) pairs.Add((d.Item, d.Count));
            }
            string text = AIChestSortDefer.BagText(pairs);
            if (text != "") sb.Append("\"bag_defer\":\"").Append(E(text)).Append("\",");
        }
        sb.Append("\"enemies_in_view\":").Append(m.EnemiesInView).Append(',');
        if (m.StoredSpecial != null && m.StoredSpecial.Count > 0)
        {
            var tuples = new List<(string item, int n, string where)>(m.StoredSpecial.Count);
            for (int i = 0; i < m.StoredSpecial.Count; i++)
            {
                var st = m.StoredSpecial[i];
                if (st != null) tuples.Add((st.Item, st.Count, st.Where));
            }
            string line = AIBagTidy.StoredLine(tuples);
            if (line != "") sb.Append("\"stored_special\":\"").Append(E(line)).Append("\",");
        }
        sb.Append("\"gear\":\"").Append(E(GearSummary(gear))).Append("\"},");
        return sb.ToString();
    }

    public static string BagTidyJson(BagTidyDraft draft, ReportGearFacts gear, Func<string, string> esc)
    {
        if (draft?.UnusedGear == null) return "";
        string E(string s) => esc == null ? (s ?? "") : esc(s ?? "");
        var gearLines = UnusedGearLines(gear);
        if (gearLines.Count == 0) return "";
        var quoted = new List<string>(gearLines.Count);
        foreach (string line in gearLines) quoted.Add($"\"{E(line)}\"");
        return $"\"tidy_ask\":{{\"gear\":[{string.Join(",", quoted)}]}},";
    }

    internal static int UnusedOrder(GearPiece a, GearPiece b)
    {
        int d = b.Value.CompareTo(a.Value); if (d != 0) return d;
        d = b.Effects.Count.CompareTo(a.Effects.Count); if (d != 0) return d;
        d = b.Level.CompareTo(a.Level); if (d != 0) return d;
        d = b.Percent.CompareTo(a.Percent); if (d != 0) return d;
        return string.CompareOrdinal(a.Key, b.Key);
    }

    private static Dictionary<string, HashSet<int>> LevelCounts(List<GearPiece> all)
    {
        var items = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var p in all)
        {
            if (!items.TryGetValue(p.Item, out var lv)) items[p.Item] = lv = new HashSet<int>();
            lv.Add(p.Level);
        }
        return items;
    }

    private static string RenderUnusedKindLine(GearFacts f, string kind, List<GearPiece> all, List<GearPiece> keep, HashSet<GearPiece> asked,
        int firstU, Dictionary<string, HashSet<int>> items, int best, int cut, Func<GearPiece, string> repairOf)
    {
        bool anyEffect = all.Exists(p => p.Effects.Count > 0);
        bool anyUse = all.Exists(p => p.Value < 0 && p.Effects.Count == 0 && p.Use != "");
        int usable = 0;
        foreach (var p in f.Pieces) if (p != null && p.Kind == kind && p.Usable) usable++;
        string head = $"{kind}({(best >= 0 ? (all.Find(p => p.Value >= 0)?.ValueWord ?? "값") + " 값 큰 순" : "효과 순")}): ";
        string tail = $". 쓸 수 있는 {kind} {usable}개 / AI 멤버 {f.Members.Count}명. {AIUnusedGear.MembersBest(f, kind)}{(anyEffect ? "" : best < 0 ? (anyUse ? "" : ". " + AIUnusedGear.NoUseWords) : ". 효과 없음")}";
        var sb = new StringBuilder(head);
        int k = firstU;
        int lastV = int.MinValue;
        bool first = true;
        int Rank(GearPiece p) => p.Value >= 0 ? p.Value : -1 - p.Effects.Count;
        var askedFlags = new bool[keep.Count];
        for (int i = 0; i < keep.Count; i++) askedFlags[i] = asked.Contains(keep[i]);
        var displayed = AIUnusedGear.CompactComparePieces(keep, askedFlags, repairOf);
        for (int i = 0; i < displayed.Count; i++)
        {
            var entry = displayed[i];
            var p = entry.Piece;
            if (!first) sb.Append(Rank(p) == lastV ? " · " : " > ");
            first = false;
            lastV = Rank(p);
            int u = asked.Contains(p) ? ++k : 0;
            bool showLevel = items.TryGetValue(p.Item, out var lv) && lv.Count > 1;
            bool hasOverride = repairOf != null && p.Max > 0 && p.Amount <= 0;
            string repair = hasOverride ? repairOf(p) : null;
            sb.Append(AIUnusedGear.PieceText(p, u, f.Me, showLevel, best, hasOverride, repair, entry.Count));
        }
        return sb.Append(tail).Append(cut > 0 ? AIUnusedGear.CutWords(cut) : "").ToString();
    }

    public static string WearWord(WearLevel level)
    {
        switch (level)
        {
            case WearLevel.Broken: return "broken";
            case WearLevel.Worn: return "worn";
            case WearLevel.Usable: return "usable";
            case WearLevel.Full: return "full";
            case WearLevel.Reinforced: return "reinforced";
            default: return "none";
        }
    }

    public static string BridgeJson(ReportGearFacts f, Func<string, string> esc)
    {
        if (f == null) return "{\"v\":0}";
        string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        string B(bool b) => b ? "true" : "false";
        string S(string s) => "\"" + (esc == null ? (s ?? "") : esc(s ?? "")) + "\"";
        var sb = new StringBuilder();
        var h = f.Hand ?? new HandSnapshot();
        var wear = string.IsNullOrEmpty(h.ItemId) ? WearLevel.NoDurability : h.Wear;
        sb.Append("{\"v\":").Append(N(SideV));
        sb.Append($",\"hand\":{{\"item\":{S(h.ItemId)},\"slot\":{N(h.Slot)},\"wear\":{S(WearWord(wear))},\"broken\":{B(wear == WearLevel.Broken)},\"worn\":{B(wear == WearLevel.Worn)}}}");
        var inv = f.Inventory ?? new GearInventorySnapshot();
        var wornIds = inv.WornItemIds;
        sb.Append(",\"worn\":[");
        if (wornIds != null)
            for (int i = 0; i < wornIds.Count; i++) { if (i > 0) sb.Append(','); sb.Append(S(wornIds[i])); }
        int usablePicks = 0;
        if (inv.Items != null)
            foreach (var it in inv.Items)
                if (it != null && it.Role == GearRole.Pick && AIGearWear.Usable(new GearItem(it.Slot, it.ItemId, it.Variation, it.Role, it.Amount, it.Max, it.Held)))
                    usablePicks++;
        sb.Append("],\"empty_slots\":").Append(inv.EmptySlots == null ? "null" : "[" + string.Join(",", inv.EmptySlots.ConvertAll(x => S(x))) + "]");
        sb.Append(",\"usable_picks\":").Append(N(usablePicks));
        var brokenSlots = inv.BrokenBagSlots;
        sb.Append(",\"broken_bag_slots\":[");
        if (brokenSlots != null)
            for (int i = 0; i < brokenSlots.Count; i++) { if (i > 0) sb.Append(','); sb.Append(N(brokenSlots[i])); }
        sb.Append("],\"has_damaged_gear\":").Append(f.Inventory == null ? "null" : B(f.Inventory.HasDamagedGear));
        var alertItems = new List<string>();
        string alertTrigger = "";
        if (f.AlertEvents != null)
        {
            foreach (var ev in f.AlertEvents)
            {
                if (ev == null) continue;
                if (ev.Trigger == "gear_broken" || alertTrigger == "") alertTrigger = ev.Trigger ?? "";
                if (ev.Items != null) foreach (var it in ev.Items) if (it != null && !string.IsNullOrEmpty(it.ItemId)) alertItems.Add(it.ItemId);
            }
        }
        sb.Append($",\"alert\":{{\"has\":{B(alertItems.Count > 0)},\"trigger\":{S(alertTrigger)},\"items\":[");
        for (int i = 0; i < alertItems.Count; i++) { if (i > 0) sb.Append(','); sb.Append(S(alertItems[i])); }
        var rs = f.RepairStation ?? new RepairStationSnapshot();
        bool inBase = rs.BoardStationInBase || rs.MemoryStationInBase;
        sb.Append($"]}},\"repair_station\":{{\"known\":{B(rs.HasKnown)},\"x\":{N(rs.KnownX)},\"y\":{N(rs.KnownY)},\"in_bag\":{B(rs.StationInMyBag)},\"in_base\":{B(inBase)}}}");
        var mo = f.MaintainOptions ?? new MaintainOptionsSnapshot();
        bool moShown = mo.ShowFull && mo.Cases != null && mo.Cases.Count > 0;
        sb.Append($",\"maintain_options\":{{\"shown\":{B(moShown)},\"count\":{N(moShown ? mo.Cases.Count : 0)}}}");
        var m = f.Maintenance ?? new MaintenanceStateSnapshot();
        sb.Append($",\"maintenance\":{{\"has_pending\":{B(m.Pending != null)},\"pending_kind\":{S(m.Pending?.Kind ?? "")},\"has_salvage\":{B(m.Salvage != null)},\"has_repair\":{B(m.Repair != null)}}}");
        sb.Append(",\"shortages\":");
        if (f.Shortage == null || f.Shortage.Items == null || f.Shortage.Items.Count == 0)
        {
            sb.Append("null");
        }
        else
        {
            sb.Append($"{{\"mode\":{S(f.Shortage.Mode)},\"item\":{S(f.Shortage.TargetItemId)},\"slot\":{N(f.Shortage.TargetSlot)},\"list\":[");
            for (int i = 0; i < f.Shortage.Items.Count; i++)
            {
                var si = f.Shortage.Items[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"item\":{S(si.ItemId)},\"need\":{N(si.Need)},\"have\":{N(si.Have)},\"lack\":{N(si.Lack)},\"bag\":{N(si.Bag)}}}");
            }
            sb.Append("]}");
        }
        var fr = f.FirstRepair ?? new FirstRepairSnapshot();
        string frField = AIFirstRepairRules.FieldOf(fr.Form);
        sb.Append($",\"first_repair\":{{\"shown\":{B(frField != "")},\"field\":{S(frField)}}}");
        if (f.Deep != null)
        {
            string L(long n) => n.ToString(CultureInfo.InvariantCulture);
            string Lines(List<DeepGearLine> l) => string.Join(",", l.ConvertAll(x => $"{{\"id\":\"g{N(x.N)}\",\"item\":{ExpJson.S(x.Item)},\"text\":{ExpJson.S(x.Text)}" + (x.Judged > 0 ? ",\"judged\":" + L(x.Judged) : "") + "}"));   // a text has its second line
            var dg = f.Deep; string first = dg.First ? ",\"first\":true" : "";
            sb.Append($",\"deep\":{{\"seen\":{L(dg.Seen)},\"at\":{L(dg.At)},\"next\":{N(dg.Next)},\"applied\":{L(dg.Applied)}{first},\"new\":[{Lines(dg.New)}],\"bag\":{{\"line\":{ExpJson.S(dg.BagLine)},\"items\":[{Lines(dg.Bag)}]}}");
            if (dg.Stock != null) sb.Append($",\"stock\":{{\"line\":{ExpJson.S(dg.Stock.Line)},\"pieces\":{N(dg.Stock.Pieces)},\"items\":[{Lines(dg.Stock.Items)}]}}");
            if (dg.Sets != null) sb.Append($",\"sets\":{{\"lines\":{ExpJson.Arr(dg.Sets.Lines)},\"book\":{dg.Sets.Book},\"refused\":{ExpJson.Arr(dg.Sets.Refused)}}}");
            sb.Append('}');
        }
        if (f.Calc != null) sb.Append(",\"calc\":").Append(f.Calc.Json(esc));
        sb.Append('}');
        return sb.ToString();
    }
}
