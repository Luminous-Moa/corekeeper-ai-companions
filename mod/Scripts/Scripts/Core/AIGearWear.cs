// AIGearWear — how worn a held tool / melee weapon is, said in words, and when that calls the upper LLM (2026-11-08 장비 상태,
// work/2026-11/2026-11-08-목표계층-선택지정리/equipment-state.md, session 코어키퍼-AI-캐릭터). Unity-free (Tools/core-tests).
//
// Game rules (decompiled game code): an item with DurabilityCD keeps its durability in ObjectDataCD.amount;
// the maximum is DurabilityCD.maxDurability of the prefab; amount above it is reinforcement (DurabilityCD.IsReinforced, up to
// 2x max: InventoryUtility.CanBeRepaired); amount 0 on a non-stackable durability item is broken (PlayerController.ItemIsBroken).
// The game's bar is a plain gradient with no threshold, so the words below are ours:
//   0             부서짐  — 들고 쳐도 도구·무기 효과 없음
//   1 .. <30%     닳음    — 곧 부서짐 (the same 30% line as the upper-LLM trigger, the user's "30퍼센트 정도")
//   30% .. <max   쓸 만함
//   = max         새것
//   > max         강화됨 (reinforced)
// Items without DurabilityCD get no durability words at all (their amount is not durability: a lantern's 1, a stack's count).
//
// GearWatch (the triggers, user decision 2026-11-08 "내구도 30퍼센트 정도에서 하고 부서졌을때도 하고"): every mining tool and
// melee weapon in the inventory is watched; going under 30% calls once (gear_worn), reaching 0 calls once (gear_broken), per
// item; back at 30% or above (repair) both re-arm. An item moved to another slot keeps its marks (same id, variation, amount);
// an item first seen (start, picked up, taken from a chest) is marked silently with its state now. A call found during a
// fight waits until the fight is over.
using System;
using System.Collections.Generic;

// MiningWeapon (가방상자 실기결함 9, 사용자 결정 2026-11-10): LaserDrillTool / LightningGun — a weapon that also mines walls
// (AIHandCapabilities.IsMiningWeaponId). Its own role and line, in the same form as the pick and melee lines: counting it in
// both would say one item twice (a pick count with a weapon in it), and "근접 무기" is not what it is. Its line says both
// damages and that it mines walls only (a root or an object is passed over by the beam: 실기결함 1).
// Armor (공용생활 6-2 · I12, 사용자 결정 11-08 '착용 칸만, 30%·0%'): worn head / chest / legs armor only (vanity and the bag's
// spare armor are not watched). Its no-effect words are the default ("장비 효과 없음"), so slot words stay as they were.
public enum GearRole { None, Pick, Melee, MiningWeapon, Armor }
public enum WearLevel { NoDurability, Broken, Worn, Usable, Full, Reinforced }

public struct GearItem
{
    public int Slot;
    public string Id;
    public int Variation;
    public GearRole Role;
    public int Amount;
    public int Max;      // DurabilityCD.maxDurability; 0 = no durability
    public bool Held;    // the hand slot holds it now
    // 실기결함 9: the damages the summary says (0 = not known): mining (20 + the remembered / game-data mining bonus, the
    // tunnel planner's figure) for what mines, the weapon's damage for what fights
    public int MineDamage, HitDamage;
    // unusedfix-8c (sim-repair V1): a broken one's repair facts (AIRepairFacts.Words, filled by AIGearState.Read; null / "" none) — said after its
    // durability in me.gear and in the gear_broken alert
    public string Repair;
    public GearItem(int slot, string id, int variation, GearRole role, int amount, int max, bool held = false, int mineDamage = 0, int hitDamage = 0)
    { Slot = slot; Id = id; Variation = variation; Role = role; Amount = amount; Max = max; Held = held; MineDamage = mineDamage; HitDamage = hitDamage; Repair = null; }
    public string Key => $"{Slot}|{Id}|{Variation}";
}

public static partial class AIGearWear
{
    public const int WornPercent = 30;

    public static WearLevel Level(int amount, int max)
    {
        if (max <= 0) return WearLevel.NoDurability;
        if (amount <= 0) return WearLevel.Broken;
        if ((long)amount * 100 < (long)max * WornPercent) return WearLevel.Worn;
        if (amount < max) return WearLevel.Usable;
        return amount == max ? WearLevel.Full : WearLevel.Reinforced;
    }
    public static WearLevel Level(GearItem g) => Level(g.Amount, g.Max);
    // A weapon's damage at its durability: above the maximum the game uses WeaponDamageCD.GetDamage(true), ×1.15 rounded to the nearest (halves to even).
    public static int WeaponDamage(int damage, int amount, int max)
        => Level(amount, max) == WearLevel.Reinforced ? (int)Math.Round((double)(float)(damage * 1.15f), MidpointRounding.ToEven) : damage;
    public static int Percent(int amount, int max) => max <= 0 ? 0 : (int)Math.Max(0L, (long)amount * 100 / max);
    // 사용자 플레이 3 D (2부 2215~2218 Claude: it made a new WoodHelm (slot 12, 45/45) and CopperSword (slot 10, 250/250) and gave the old
    // ones of slots 2 (4/45, "곧 부서짐") and 3 (233/250) — the give rows went lowest slot first and the rule takes the first): the order
    // of the slots a give / drop offers. Durability items by how much of it is left (amount / max), more first; then the rest; a
    // tie keeps the slot order. slots: (slot, amount, max durability — 0 when the item has none).
    public static List<int> GiveOrder(IList<(int slot, int amount, int max)> slots)
    {
        var l = new List<(int slot, int amount, int max)>(slots ?? new List<(int, int, int)>());
        l.Sort((a, b) =>
        {
            bool da = a.max > 0, db = b.max > 0;
            if (da != db) return da ? -1 : 1;
            if (da) { int c = ((long)b.amount * a.max).CompareTo((long)a.amount * b.max); if (c != 0) return c; }
            return a.slot.CompareTo(b.slot);
        });
        return l.ConvertAll(x => x.slot);
    }
    // 검수 반영 4 (impl-4-review 5): a drop (throwing away) goes the other way — durability items with the least left first, then the
    // rest; a tie keeps the slot order
    public static List<int> DropOrder(IList<(int slot, int amount, int max)> slots)
    {
        var l = new List<(int slot, int amount, int max)>(slots ?? new List<(int, int, int)>());
        l.Sort((a, b) =>
        {
            bool da = a.max > 0, db = b.max > 0;
            if (da != db) return da ? -1 : 1;
            if (da) { int c = ((long)a.amount * b.max).CompareTo((long)b.amount * a.max); if (c != 0) return c; }
            return a.slot.CompareTo(b.slot);
        });
        return l.ConvertAll(x => x.slot);
    }
    public static bool Usable(GearItem g) { var l = Level(g); return l != WearLevel.NoDurability && l != WearLevel.Broken; }   // works (worn included)
    public static bool Good(GearItem g) { var l = Level(g); return l == WearLevel.Usable || l == WearLevel.Full || l == WearLevel.Reinforced; }   // 30% or more

    public static string RoleName(GearRole r) => r == GearRole.Pick ? "캐는 도구" : r == GearRole.Melee ? "근접 무기" : r == GearRole.MiningWeapon ? "캐는 무기" : r == GearRole.Armor ? "방어구" : "장비";
    private static string NoEffect(GearRole r) => r == GearRole.Pick ? "들고 쳐도 도구 효과 없음(캐기는 맨손 수준)" : r == GearRole.Melee ? "들고 쳐도 무기 효과 없음(맨손 공격 수준)" : r == GearRole.MiningWeapon ? "들고 써도 무기·캐기 효과 없음" : "장비 효과 없음";
    // 실기결함 9: the damage facts, one form for every item of a role (unknown said as such)
    private static string Mine(GearItem g) => g.MineDamage > 0 ? $"캐기 피해 {g.MineDamage}(추정)" : "캐기 피해 모름(아직 들어 보지 않음)";
    private static string Hit(GearItem g) => g.HitDamage > 0 ? $"무기 피해 {g.HitDamage}" : "무기 피해 모름";
    public static string DamageText(GearItem g) => g.Role == GearRole.Pick ? " · " + Mine(g) : g.Role == GearRole.Melee ? " · " + Hit(g) : g.Role == GearRole.MiningWeapon ? " · " + Mine(g) + " · " + Hit(g) : "";
    public const string MiningWeaponNote = "무기이면서 벽을 캠(광선은 벽 칸에서 멈춰 뿌리·물체는 지나침; 뿌리·물체는 캐는 도구로)";

    // The level and the numbers of one durability item, e.g. "부서짐(내구도 0/최대 120)", "닳음(내구도 12/120, 10%)",
    // "쓸 만함(내구도 70/120, 58%)". Null when the item has no durability.
    public static string StateFacts(int amount, int max)
    {
        switch (Level(amount, max))
        {
            case WearLevel.Broken: return $"부서짐(내구도 0/최대 {max})";
            case WearLevel.Worn: return $"닳음(내구도 {amount}/{max}, {Percent(amount, max)}%)";
            case WearLevel.Usable: return $"쓸 만함(내구도 {amount}/{max}, {Percent(amount, max)}%)";
            case WearLevel.Full: return $"새것(내구도 {amount}/{max})";
            case WearLevel.Reinforced: return $"강화됨(내구도 {amount}/최대 {max}, 강화분 {amount - max})";
            default: return null;
        }
    }
    // The full words for one durability item: StateFacts and, broken or worn, what that means, e.g. "부서짐(내구도 0/최대 120)
    // — 들고 쳐도 도구 효과 없음(캐기는 맨손 수준)", "닳음(내구도 12/120, 10%) — 곧 부서짐". Null when the item has no durability.
    public static string StateText(int amount, int max, GearRole role = GearRole.None)
    {
        string facts = StateFacts(amount, max);
        switch (Level(amount, max))
        {
            case WearLevel.Broken: return facts + " — " + NoEffect(role);
            case WearLevel.Worn: return facts + " — 곧 부서짐";
            default: return facts;
        }
    }
    public static string StateText(GearItem g) => StateText(g.Amount, g.Max, g.Role);

    public static string StateShape(int amount, int max, GearRole role = GearRole.None)
    {
        switch (Level(amount, max))
        {
            case WearLevel.Broken: return "부서짐(내구도 #/최대 #) — " + NoEffect(role);
            case WearLevel.Worn: return "닳음(내구도 #/#, #%) — 곧 부서짐";
            case WearLevel.Usable: return "쓸 만함(내구도 #/#, #%)";
            case WearLevel.Full: return "새것(내구도 #/#)";
            case WearLevel.Reinforced: return "강화됨(내구도 #/최대 #, 강화분 #)";
            default: return null;
        }
    }

    private static string Named(GearItem g) => $"{g.Id}[슬롯 {g.Slot}{(g.Held ? ", 손" : "")}]";

    // One line per role for the report's me and the action model's input, e.g.
    // "쓸 수 있는 캐는 도구 없음 — 2개 모두 부서짐; 캐기는 맨손 수준: WoodMiningPick[슬롯 0, 손] 부서짐(…), WoodMiningPick[슬롯 12] 부서짐(…)".
    public const string PickLessWithMiningWeapon = "벽은 캐는 무기로 캠, 뿌리·물체 캐기는 맨손 수준";
    public const string RepairTailHead = "부서진 것 수리(하나마다): ";
    public static string RoleSummary(GearRole role, IList<GearItem> items, bool repair = true)
    {
        var mine = new List<GearItem>();
        foreach (var g in items) if (g.Role == role && g.Max > 0) mine.Add(g);
        string name = RoleName(role);
        bool beamMines = false; foreach (var g in items) if (g.Role == GearRole.MiningWeapon && g.Max > 0 && Usable(g)) beamMines = true;
        string without = role == GearRole.Pick ? (beamMines ? PickLessWithMiningWeapon : "캐기는 맨손 수준") : role == GearRole.MiningWeapon ? "캐기·공격은 다른 도구·무기나 맨손으로" : role == GearRole.Armor ? "그 부위 방어 효과 없음" : "공격은 맨손 수준";
        if (mine.Count == 0) return $"{name} 없음 — {without}";
        string shared = repair ? SharedRepair(mine) : null;
        var parts = mine.ConvertAll(g => $"{Named(g)} {(Level(g) == WearLevel.Broken ? "부서짐" + AIRepairFacts.Bracket($"내구도 0/최대 {g.Max}", !repair || g.Repair == shared ? "" : g.Repair) : StateText(g))}{DamageText(g)}");
        int working = mine.FindAll(Usable).Count;
        string head = working == 0
            ? $"쓸 수 있는 {name} 없음 — {(mine.Count == 1 ? "가진 1개가 부서짐" : $"{mine.Count}개 모두 부서짐")}; {without}"
            : $"{name} {mine.Count}개 중 쓸 수 있는 것 {working}개{(mine.FindAll(Good).Count == 0 ? " — 모두 닳아 곧 부서짐" : "")}";
        if (role == GearRole.MiningWeapon) head += " — " + MiningWeaponNote;
        return head + ": " + string.Join(", ", parts) + (shared == null ? "" : "; " + RepairTailHead + WithoutHead(shared));
    }
    private static string SharedRepair(List<GearItem> mine)
    {
        string shared = null;
        int broken = 0;
        foreach (var g in mine)
        {
            if (Level(g) != WearLevel.Broken) continue;
            broken++;
            if (string.IsNullOrEmpty(g.Repair)) return null;
            if (shared == null) shared = g.Repair;
            else if (!string.Equals(shared, g.Repair, StringComparison.Ordinal)) return null;
        }
        return broken >= 2 ? shared : null;
    }
    private static string WithoutHead(string repair) => repair.StartsWith(AIRepairFacts.Head, StringComparison.Ordinal) ? repair.Substring(AIRepairFacts.Head.Length) : repair;
    public static string Summary(IList<GearItem> items, bool repair = true)
    {
        string s = RoleSummary(GearRole.Pick, items, repair) + " / " + RoleSummary(GearRole.Melee, items, repair);
        foreach (var g in items) if (g.Role == GearRole.MiningWeapon && g.Max > 0) { s += " / " + RoleSummary(GearRole.MiningWeapon, items, repair); break; }
        if (ArmorTrouble(items)) s += " / " + RoleSummary(GearRole.Armor, items, repair);
        return s;
    }
    public static bool ArmorTrouble(IList<GearItem> items) { foreach (var g in items) if (g.Role == GearRole.Armor && g.Max > 0 && !Good(g)) return true; return false; }
    // Only when something is worn or broken (the action model's input stays short otherwise); "" when all is well.
    public static string TroubleSummary(IList<GearItem> items)
    {
        var lines = new List<string>();
        foreach (var role in new[] { GearRole.Pick, GearRole.Melee, GearRole.MiningWeapon, GearRole.Armor })
        {
            bool trouble = false;
            foreach (var g in items) if (g.Role == role && g.Max > 0 && !Good(g)) trouble = true;
            if (trouble) lines.Add(RoleSummary(role, items));
        }
        return string.Join(" / ", lines);
    }

    // The trigger text for one item, with the spare ones of the same role, e.g.
    // "곡괭이 WoodMiningPick[슬롯 0, 손] 0% 부서짐 — 효과 없음(내구도 0/최대 120); 가방에 쓸 만한 같은 종류 없음".
    public static string AlertText(GearItem g, bool broken, IList<GearItem> items, bool missingFromBag = false)
    {
        var spare = new List<string>();
        foreach (var x in items) if (x.Role == g.Role && x.Key != g.Key && Usable(x)) spare.Add($"{Named(x)} {Percent(x.Amount, x.Max)}%");
        string what = broken ? $"0% 부서짐 — 효과 없음(내구도 0/최대 {g.Max}){(string.IsNullOrEmpty(g.Repair) ? "" : " — " + g.Repair)}" : $"{Percent(g.Amount, g.Max)}% 닳음 — 곧 부서짐(내구도 {g.Amount}/{g.Max})";
        string missing = missingFromBag ? " (지금 가방에 없음)" : "";
        return $"{RoleName(g.Role)} {Named(g)} {what}{missing}; " + (spare.Count == 0 ? "가방에 쓸 만한 같은 종류 없음" : $"가방에 쓸 수 있는 같은 종류 {spare.Count}개 더({string.Join(", ", spare)})");
    }

    // Returns true when another item of the same non-armor role has >=30% durability.
    // Worn armor slots (head/chest/legs) all share GearRole.Armor and are not interchangeable spares.
    public static bool HasHealthySpare(int slot, string itemId, int variation, GearRole role, IList<GearItem> items)
    {
        if (items == null || role == GearRole.None || role == GearRole.Armor) return false;
        string selfKey = $"{slot}|{itemId ?? ""}|{variation}";
        for (int i = 0; i < items.Count; i++)
        {
            var x = items[i];
            if (x.Role == role && x.Key != selfKey && Good(x)) return true;
        }
        return false;
    }

    // Returns true when a maintain repair selector unambiguously covers the given gear slot/item.
    // Matches AIMaintenanceScript: slots/all/slot selectors cover matching targets; single-target (!all, slot<0)
    // repairs only one ranked item, so it covers slot only when slot is the unique matching repairable item in currentItems.
    public static bool RepairSelectorCovers(int slot, string itemId, bool all, int targetSlot, int[] targetSlots, string targetItem, IList<GearItem> currentItems = null)
    {
        if (targetSlots != null && targetSlots.Length > 0)
        {
            for (int i = 0; i < targetSlots.Length; i++) if (targetSlots[i] == slot) return true;
            return false;
        }
        string normItem = AILifeGoalForm.Text(targetItem);
        if (normItem != null)
        {
            int hash = normItem.IndexOf('#');
            if (hash >= 0) normItem = normItem.Substring(0, hash);
            if (normItem.Length == 0) normItem = null;
        }
        if (all) return normItem == null || string.Equals(normItem, itemId ?? "", StringComparison.OrdinalIgnoreCase);
        if (targetSlot >= 0) return targetSlot == slot && (normItem == null || string.Equals(normItem, itemId ?? "", StringComparison.OrdinalIgnoreCase));
        if (normItem != null)
        {
            if (!string.Equals(normItem, itemId ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            if (currentItems == null) return false;
            int matching = 0; bool selfFound = false;
            for (int i = 0; i < currentItems.Count; i++)
            {
                var x = currentItems[i];
                if (x.Max <= 0 || !AIMaintenanceScript.NeedsExplicitRepair(x.Amount, x.Max)) continue;
                if (!string.Equals(normItem, x.Id ?? "", StringComparison.OrdinalIgnoreCase)) continue;
                matching++;
                if (x.Slot == slot) selfFound = true;
            }
            return selfFound && matching == 1;
        }
        if (currentItems == null) return false;
        int autoMatching = 0; bool autoSelf = false;
        for (int i = 0; i < currentItems.Count; i++)
        {
            var x = currentItems[i];
            if (x.Max <= 0 || !AIMaintenanceScript.NeedsAutoRepair(x.Amount, x.Max)) continue;
            autoMatching++;
            if (x.Slot == slot) autoSelf = true;
        }
        return autoSelf && autoMatching == 1;
    }

    // Returns true when the active goal or any remaining active plan step schedules a repair or a reinforcement covering slot/itemId.
    // When activeRepairSlots is non-null, it is the live executor queue for the running repair goal and is authoritative for that goal.
    // A reinforcement of all takes the main gear only: which pieces is known from its queue once it runs, so before that it covers none.
    public static bool RepairPlanCovers(
        int slot,
        string itemId,
        bool goalIsRepair,
        bool goalAll,
        int goalSlot,
        int[] goalSlots,
        string goalItem,
        IList<PlanStep> planSteps,
        int fromIndex,
        int[] activeRepairSlots = null,
        IList<GearItem> currentItems = null,
        bool goalReinforces = false)
    {
        if (goalIsRepair)
        {
            if (activeRepairSlots != null)
            {
                for (int i = 0; i < activeRepairSlots.Length; i++) if (activeRepairSlots[i] == slot) return true;
            }
            else if (!(goalReinforces && goalAll) && RepairSelectorCovers(slot, itemId, goalAll, goalSlot, goalSlots, goalItem, currentItems))
            {
                return true;
            }
        }
        if (planSteps == null) return false;
        for (int i = Math.Max(0, fromIndex); i < planSteps.Count; i++)
        {
            var step = planSteps[i];
            if (step == null || step.Do != "maintain" || !AIMaintenanceRules.InPlace(step.Mode)) continue;
            if (step.Mode == "reinforce" && step.All) continue;
            bool named = step.Slot >= 0 || step.Slots != null && step.Slots.Length > 0;   // its pieces, at their slots now
            if (named ? AISlotPins.Names(step, slot) && RepairSelectorCovers(slot, itemId, false, slot, null, step.Item) : RepairSelectorCovers(slot, itemId, step.All, -1, null, step.Item, currentItems))
                return true;
        }
        return false;
    }

    // Filters pending gear alerts before waking the upper LLM:
    // suppresses items already covered by a repair plan (worn or broken) and worn items with a healthy spare.
    public static List<GearAlertItemFact> FilterWakeAlerts(
        IList<GearAlertItemFact> pending,
        IList<GearItem> currentItems,
        Func<GearAlertItemFact, bool> inRepairPlan,
        out string trigger)
    {
        trigger = null;
        var kept = new List<GearAlertItemFact>();
        if (pending == null || pending.Count == 0) return kept;
        bool anyBroken = false;
        for (int i = 0; i < pending.Count; i++)
        {
            var ev = pending[i];
            if (inRepairPlan != null && inRepairPlan(ev)) continue;
            if (!ev.Broken && HasHealthySpare(ev.Slot, ev.ItemId, ev.Variation, ev.Role, currentItems)) continue;
            if (ev.Broken) anyBroken = true;
            kept.Add(ev);
        }
        if (kept.Count > 0) trigger = anyBroken ? "gear_broken" : "gear_worn";
        return kept;
    }
}

public sealed class GearWatch
{
    private sealed class Mark { public bool Worn, Broken; public long Episode; }
    private readonly GearSlotHistoryRing _history;
    private Dictionary<string, Mark> _marks = new Dictionary<string, Mark>();
    private Dictionary<string, GearItem> _last = new Dictionary<string, GearItem>();
    private Dictionary<string, GearItem> _obsNow = new Dictionary<string, GearItem>();
    private Dictionary<string, Mark> _obsMarks = new Dictionary<string, Mark>();
    private readonly Dictionary<string, string> _obsFrom = new Dictionary<string, string>();
    private readonly HashSet<string> _obsClaimed = new HashSet<string>();
    private readonly Dictionary<string, string> _obsMovedTo = new Dictionary<string, string>();
    private readonly List<(GearItem item, bool broken, long detectedSeq, long episode, long detectedUnix)> _pending = new List<(GearItem, bool, long, long, long)>();
    private readonly List<(GearItem item, bool broken, long detectedSeq, long episode, long detectedUnix)> _suppressed = new List<(GearItem, bool, long, long, long)>();
    private long _nextEpisode;
    public int PendingCount => _pending.Count;
    public int SuppressedCount => _suppressed.Count;
    public bool HasPendingOrSuppressed => _pending.Count > 0 || _suppressed.Count > 0;
    public bool Deferred;   // the last TryTake found pending calls during a fight

    public GearWatch(GearSlotHistoryRing history = null) { _history = history; }

    private void ClearObservationBuffers()
    {
        _obsNow.Clear();
        _obsMarks.Clear();
        _obsFrom.Clear();
        _obsClaimed.Clear();
        _obsMovedTo.Clear();
    }

    public void Clear()
    {
        ClearObservationBuffers();
        _marks.Clear(); _last.Clear(); _pending.Clear(); _suppressed.Clear(); Deferred = false; _nextEpisode = 0;
    }
    // the most durability use takes from one item between two looks (1 s; one hit is 1) — a bigger drop in the same slot is
    // another item or a swap, matched by amount first
    public const int WearPerLook = 5;

    // Looks at the inventory now; new calls go to the pending list and held suppressed items follow slot moves or clear on repair/removal.
    public void Observe(IList<GearItem> items, long nowUnix = 0)
    {
        long curSeq = _history != null ? _history.CurrentSeq : 0;
        ClearObservationBuffers();
        var now = _obsNow;
        for (int i = 0; i < items.Count; i++)
        {
            var g = items[i];
            if (g.Role != GearRole.None && g.Max > 0) now[g.Key] = g;
        }
        // which item seen last time each one is: the same slot with the same amount, else the same slot with the same id /
        // variation a little lower (worn by use since the last look, 검수 작은 것 1), else the same id / variation / amount
        // in another slot (moved or swapped), else the same slot with another amount (repaired, bigger change); else new.
        // 검수 작은 것 1: a worn pick B of the same kind leaving the bag while the held pick A wears onto B's amount (36 -> 35)
        // took B's mark on the old order, and A's first fall under 30% never called.
        var from = _obsFrom; var claimed = _obsClaimed;
        foreach (var kv in now) if (_last.TryGetValue(kv.Key, out var p) && p.Amount == kv.Value.Amount) { from[kv.Key] = kv.Key; claimed.Add(kv.Key); }
        foreach (var kv in now)
            if (!from.ContainsKey(kv.Key) && _last.TryGetValue(kv.Key, out var p) && !claimed.Contains(kv.Key) && p.Id == kv.Value.Id && p.Variation == kv.Value.Variation
                && p.Amount > kv.Value.Amount && p.Amount - kv.Value.Amount <= WearPerLook) { from[kv.Key] = kv.Key; claimed.Add(kv.Key); }
        foreach (var kv in now)
        {
            if (from.ContainsKey(kv.Key)) continue;
            foreach (var pkv in _last)
            {
                var p = pkv.Value;
                if (!claimed.Contains(pkv.Key) && p.Id == kv.Value.Id && p.Variation == kv.Value.Variation && p.Amount == kv.Value.Amount) { from[kv.Key] = pkv.Key; claimed.Add(pkv.Key); break; }
            }
        }
        foreach (var kv in now) if (!from.ContainsKey(kv.Key) && _last.ContainsKey(kv.Key) && !claimed.Contains(kv.Key)) { from[kv.Key] = kv.Key; claimed.Add(kv.Key); }
        var marks = _obsMarks;
        foreach (var kv in now)
        {
            var g = kv.Value; var level = AIGearWear.Level(g);
            Mark m = null;
            if (from.TryGetValue(kv.Key, out string pk)) _marks.TryGetValue(pk, out m);
            if (m == null) m = new Mark { Worn = level == WearLevel.Worn || level == WearLevel.Broken, Broken = level == WearLevel.Broken };   // first seen: silently
            marks[kv.Key] = m;
            if (level != WearLevel.Worn && level != WearLevel.Broken) { m.Worn = false; m.Broken = false; m.Episode = 0; continue; }   // 30% or more: re-armed
            if (level == WearLevel.Broken && !m.Broken) { if (m.Episode == 0) m.Episode = ++_nextEpisode; m.Broken = true; m.Worn = true; Put(g, true, curSeq, m.Episode, nowUnix); }
            else if (level == WearLevel.Worn && !m.Worn) { if (m.Episode == 0) m.Episode = ++_nextEpisode; m.Worn = true; Put(g, false, curSeq, m.Episode, nowUnix); }
        }
        if (_suppressed.Count > 0)
        {
            var movedTo = _obsMovedTo;
            foreach (var kv in from) movedTo[kv.Value] = kv.Key;
            int kept = 0;
            for (int i = 0; i < _suppressed.Count; i++)
            {
                var sp = _suppressed[i];
                if (!movedTo.TryGetValue(sp.item.Key, out string nk) || !now.TryGetValue(nk, out var cur)) continue;
                var curLevel = AIGearWear.Level(cur);
                if (curLevel != WearLevel.Worn && curLevel != WearLevel.Broken) continue;
                long seq = cur.Slot == sp.item.Slot ? sp.detectedSeq : curSeq;
                _suppressed[kept++] = (cur, sp.broken, seq, sp.episode, sp.detectedUnix);
            }
            _suppressed.RemoveRange(kept, _suppressed.Count - kept);
        }
        _obsMarks = _marks;
        _marks = marks;
        _obsNow = _last;
        _last = now;
        // Only the current snapshot belongs in the captured GearWatch state.
        ClearObservationBuffers();
    }
    private void Put(GearItem g, bool broken, long detectedSeq, long episode, long nowUnix)
    {
        for (int i = 0; i < _pending.Count; i++)
        {
            if (_pending[i].item.Key == g.Key)
            {
                var prev = _pending[i];
                _pending[i] = prev.episode == episode
                    ? (g, prev.broken || broken, detectedSeq, episode, prev.detectedUnix > 0 ? prev.detectedUnix : nowUnix)
                    : (g, broken, detectedSeq, episode, nowUnix);
                return;
            }
        }
        _pending.Add((g, broken, detectedSeq, episode, nowUnix));
    }

    // The call to make now: trigger gear_broken when any pending item broke, else gear_worn; the text joins every pending
    // item (with the spare ones from items). False while inCombat (kept for after the fight) or when nothing waits.
    public bool TryTake(bool inCombat, IList<GearItem> items, out string trigger, out string text)
    {
        trigger = null; text = null;
        if (_pending.Count == 0) { Deferred = false; return false; }
        if (inCombat) { Deferred = true; return false; }
        bool anyBroken = _pending.Exists(p => p.broken);
        trigger = anyBroken ? "gear_broken" : "gear_worn";
        text = string.Join(" / ", _pending.ConvertAll(p => AIGearWear.AlertText(Fresh(p.item, items), p.broken, items)));

        _pending.Clear(); Deferred = false;
        return true;
    }

    private GearAlertItemFact BuildEventFact((GearItem item, bool broken, long detectedSeq, long episode, long detectedUnix) p, IList<GearItem> items)
    {
        var g = p.item;
        bool changedAfter = _history != null && _history.HasChangeAfter(g.Slot, p.detectedSeq);
        if (!changedAfter && items != null)
        {
            for (int j = 0; j < items.Count; j++)
            {
                var cur = items[j];
                if (cur.Key == g.Key)
                {
                    var curLevel = AIGearWear.Level(cur.Amount, cur.Max);
                    if (cur.Amount < g.Amount && (curLevel == WearLevel.Worn || curLevel == WearLevel.Broken))
                        g = cur;
                    break;
                }
            }
        }
        bool itemBroken = p.broken || g.Amount <= 0;
        return new GearAlertItemFact
        {
            Slot = g.Slot,
            ItemId = g.Id ?? "",
            Variation = g.Variation,
            Role = g.Role,
            Broken = itemBroken,
            AmountAtEvent = g.Amount,
            MaxAtEvent = g.Max,
            HeldAtEvent = g.Held,
            DetectedSeq = p.detectedSeq,
            Episode = p.episode,
            DetectedUnix = p.detectedUnix,
        };
    }

    public bool TryTakeEvents(bool inCombat, IList<GearItem> items, out string trigger, out List<GearAlertItemFact> evItems)
    {
        trigger = null; evItems = null;
        if (_pending.Count == 0) { Deferred = false; return false; }
        if (inCombat) { Deferred = true; return false; }
        evItems = new List<GearAlertItemFact>(_pending.Count);
        bool anyBroken = false;
        for (int i = 0; i < _pending.Count; i++)
        {
            var ev = BuildEventFact(_pending[i], items);
            if (ev.Broken) anyBroken = true;
            evItems.Add(ev);
        }
        trigger = anyBroken ? "gear_broken" : "gear_worn";
        _pending.Clear(); Deferred = false;
        return true;
    }

    // Evaluates pending and previously suppressed gear alerts against current repair plan and healthy spares.
    // Suppressed items remain held across ticks and wake once if their suppression condition clears before repair/removal.
    public bool TakeWakeEvents(
        bool inCombat,
        IList<GearItem> items,
        Func<GearAlertItemFact, bool> inRepairPlan,
        out string trigger,
        out List<GearAlertItemFact> evItems,
        out List<GearAlertItemFact> newlySuppressed)
    {
        trigger = null; evItems = null; newlySuppressed = null;
        if (_pending.Count == 0 && _suppressed.Count == 0) { Deferred = false; return false; }
        if (inCombat)
        {
            if (_pending.Count > 0) Deferred = true;
            return false;
        }
        var combined = new List<(GearItem item, bool broken, long detectedSeq, long episode, long detectedUnix, bool wasSuppressed)>(_suppressed.Count + _pending.Count);
        for (int i = 0; i < _suppressed.Count; i++)
        {
            var sp = _suppressed[i];
            combined.Add((sp.item, sp.broken, sp.detectedSeq, sp.episode, sp.detectedUnix, true));
        }
        for (int i = 0; i < _pending.Count; i++)
        {
            var p = _pending[i];
            int idx = combined.FindIndex(x => x.item.Key == p.item.Key);
            if (idx >= 0)
            {
                var prev = combined[idx];
                bool nextBroken = prev.broken || p.broken;
                bool keepLogged = prev.wasSuppressed && prev.episode == p.episode && prev.broken == nextBroken;
                combined[idx] = prev.episode == p.episode
                    ? (p.item, nextBroken, p.detectedSeq, p.episode, prev.detectedUnix > 0 ? prev.detectedUnix : p.detectedUnix, keepLogged)
                    : (p.item, p.broken, p.detectedSeq, p.episode, p.detectedUnix, false);
            }
            else
            {
                combined.Add((p.item, p.broken, p.detectedSeq, p.episode, p.detectedUnix, false));
            }
        }
        _pending.Clear();
        _suppressed.Clear();
        Deferred = false;

        var wake = new List<GearAlertItemFact>();
        var newly = new List<GearAlertItemFact>();
        bool anyBroken = false;
        for (int i = 0; i < combined.Count; i++)
        {
            var c = combined[i];
            var ev = BuildEventFact((c.item, c.broken, c.detectedSeq, c.episode, c.detectedUnix), items);
            bool suppressed = (inRepairPlan != null && inRepairPlan(ev))
                || (!ev.Broken && AIGearWear.HasHealthySpare(ev.Slot, ev.ItemId, ev.Variation, ev.Role, items));
            if (suppressed)
            {
                _suppressed.Add((c.item, ev.Broken, c.detectedSeq, c.episode, c.detectedUnix));
                if (!c.wasSuppressed) newly.Add(ev);
            }
            else
            {
                if (ev.Broken) anyBroken = true;
                wake.Add(ev);
            }
        }
        if (newly.Count > 0) newlySuppressed = newly;
        if (wake.Count == 0) return false;
        evItems = wake;
        trigger = anyBroken ? "gear_broken" : "gear_worn";
        return true;
    }
    public void DropPending() { _pending.Clear(); _suppressed.Clear(); Deferred = false; }
    // Keeps the repair text attached to the matching item key from the current read when present.
    static GearItem Fresh(GearItem seen, IList<GearItem> items) { if (items != null) foreach (var x in items) if (x.Key == seen.Key && !string.IsNullOrEmpty(x.Repair)) { seen.Repair = x.Repair; return seen; } return seen; }
}
