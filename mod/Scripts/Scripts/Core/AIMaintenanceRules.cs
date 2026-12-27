using System;
// Maintenance request and result rules. Game lookups and NetworkTick comparisons stay in AIMaintenance.
public static class AIMaintenanceRules
{
    public const string Modes = "repair/reinforce/upgrade/recover/salvage";
    public static bool Mode(string mode) => InPlace(mode) || mode == "upgrade" || mode == "recover" || mode == "salvage";
    // The modes that leave the item in its slot, post one RepairOrReinforce request and are confirmed by its durability.
    public static bool InPlace(string mode) => AIMaintainPlace.InPlace(mode);
    // An in-place goal over several pieces: the slots it names, or every piece of its kind.
    public static bool BatchInPlace(string mode, int[] slots, bool all) => InPlace(mode) && (slots != null && slots.Length > 0 || all);
    // The durability an in-place request makes: the maximum, or twice the maximum when reinforcing (InventoryUtility.RepairOrReinforce).
    public static int TargetAmount(string mode, int max) => mode == "reinforce" ? 2 * max : max;
    // The mode in the report's words (수리, 강화, 업그레이드 …).
    public static string ModeWord(string mode) => AILifeWords.Mode("maintenance", mode);
    public static string FacilityName(string mode) => AIMaintainPlace.Facility(mode);
    // a maintenance facility kind (the repair station, the upgrade forge): no recipe list, so no crafting station (AIPlaceGoal.IsCraftStation),
    // but a base facility the members use — the shared board carries it (AIShare.UploadMemory → team.base; s015-check 2026-11-15)
    public static bool IsFacility(string kind) => kind == FacilityName("repair") || kind == FacilityName("upgrade");
    public static int CountFor(int count) => count == -1 ? 1 : count;
    public static bool IsUnusedSalvage(string mode, string from) => mode == "salvage" && from == "unused";
    public static int GoalCountFor(string mode, string from, int count) => IsUnusedSalvage(mode, from) ? (count > 0 ? count : -1) : CountFor(count);

    public const string SlotsItemExclusiveWhy = "maintain repair에서 slots와 item은 함께 쓸 수 없음 — slots 또는 item 중 하나만 남기세요";
    public const string ReinforceSlotsItemExclusiveWhy = "maintain reinforce에서 slots와 item은 함께 쓸 수 없음 — slots 또는 item 중 하나만 남기세요";
    public const string SalvageSlotsItemExclusiveWhy = "maintain salvage에서 slots와 item은 함께 쓸 수 없음 — slots 또는 item 중 하나만 남기세요";
    public const string AutoRepairThresholdHint = "(내구도 60% 이상 장비는 slot 또는 slots로 직접 지정)";
    public static string NoAutoRepairTargetWords => "수리 대상 장비가 없음" + AutoRepairThresholdHint;
    public const string NoReinforceTargetWords = "강화할 장비가 없음(주무기·주 곡괭이·입은 방어구·방패가 없거나 이미 강화됨; 다른 장비는 item과 slot, 또는 slots로 지정)";
    public static string UpgradeForm(string item, int slot)
        => string.IsNullOrEmpty(item) || item == "null" || slot < 0
            ? "업그레이드(upgrade)는 item과 slot을 둘 다 지정해야 함(정확한 칸과 그 칸의 물건 이름)"
            : null;
    public static string ReinforceForm(string item, int slot)
        => string.IsNullOrEmpty(item) || item == "null" || slot < 0
            ? "강화(reinforce)는 item과 slot을 둘 다 지정하거나, slots 또는 all:true로 지정해야 함"
            : null;
    public const string ReinforcedFullWords = "지정한 장비가 이미 최대로 강화됨";
    public static string ReinforcedFull(int amount, int max) => $"{ReinforcedFullWords}(내구도 {amount}/최대 {max}, 강화 상한 {TargetAmount("reinforce", max)})";

    public static string Check(PlanStep step)
    {
        if (step == null || step.Do != "maintain") return "장비 정비 목표가 아님";
        string mode = AILifeGoalForm.Text(step.Mode), item = AILifeGoalForm.Text(step.Item), where = AILifeGoalForm.Text(step.Where);
        if (!Mode(mode)) return "정비 mode는 " + Modes + "만 가능";
        if (step.FromInvalid) return "정비 from은 문자열이어야 함";
        if (step.From != null)
        {
            if (mode != "salvage") return "정비 from은 salvage 모드에서만 가능";
            if (step.From != "unused") return "정비 salvage의 from은 \"unused\"만 가능";
        }
        bool fromUnused = IsUnusedSalvage(mode, step.From);
        if (fromUnused)
        {
            if (step.Count < -1 || step.Count == 0 || (step.CountGiven && step.Count < 1))
                return "정비 salvage from:\"unused\"의 count는 1 이상 정수만 가능";
        }
        else
        {
            if (step.Count != -1 && step.Count != 1) return "정비 count는 한 번에 1만 가능";
        }
        if (step.Keep != -1 || AILifeGoalForm.Text(step.Second) != null) return "정비는 keep/second를 받지 않음";
        if (step.Slot < -1) return "정비 slot은 정확 절대 슬롯의 0 이상 정수";
        if (item == AILifeGoalForm.InvalidSelector || where == AILifeGoalForm.InvalidSelector) return "정비 item/where는 문자열이어야 함";
        if (step.SlotsInvalid) return "정비 slots는 1..64개의 중복 없는 0 이상 정수 배열이어야 함";
        if (step.AllInvalid) return "정비 all은 true/false 불리언이어야 함";
        if (!InPlace(mode))
        {
            if (step.All || step.AllGiven) return "정비 all은 repair/reinforce 모드에서만 가능";
            if (mode != "salvage" && step.Slots != null) return "정비 slots는 repair/reinforce/salvage 모드에서만 가능";
        }
        if (step.Slots != null)
        {
            if (step.Slots.Length == 0 || step.Slots.Length > 64) return "정비 slots는 1..64개의 중복 없는 0 이상 정수 배열이어야 함";
            var seen = new System.Collections.Generic.HashSet<int>();
            for (int i = 0; i < step.Slots.Length; i++)
            {
                if (step.Slots[i] < 0 || !seen.Add(step.Slots[i]))
                    return "정비 slots는 1..64개의 중복 없는 0 이상 정수 배열이어야 함";
            }
            if (step.Slot >= 0) return $"maintain {mode}에서 slot과 slots는 함께 쓸 수 없음";
            if (item != null) return mode == "repair" ? SlotsItemExclusiveWhy : mode == "reinforce" ? ReinforceSlotsItemExclusiveWhy : SalvageSlotsItemExclusiveWhy;
            if (step.All) return $"maintain {mode}에서 slots와 all은 함께 쓸 수 없음";
            if (step.CountGiven || step.Count != -1) return $"maintain {mode}에서 slots와 count는 함께 쓸 수 없음";
            if (step.From != null) return "maintain salvage에서 slots와 from은 함께 쓸 수 없음";
        }
        if (InPlace(mode) && step.All)
        {
            if (step.Slot >= 0) return $"maintain {mode}에서 slot과 all은 함께 쓸 수 없음";
            if (step.Slots != null) return $"maintain {mode}에서 slots와 all은 함께 쓸 수 없음";
            if (step.CountGiven || step.Count != -1) return $"maintain {mode}에서 all과 count는 함께 쓸 수 없음";
        }
        if (fromUnused)
        {
            if (step.Slot >= 0) return "maintain salvage에서 from과 slot은 함께 쓸 수 없음";
            if (step.Slots != null) return "maintain salvage에서 slots와 from은 함께 쓸 수 없음";
        }
        if (where != null && !AILifeGoalForm.Facility(where, "station") && !BareStation(where)) return "정비 where는 station:<ObjectID>@x,y(아는 시설이 하나면 station:<ObjectID>)";
        if (mode == "upgrade") return UpgradeForm(item, step.Slot);
        if (mode == "reinforce") return BatchInPlace(mode, step.Slots, step.All) ? null : ReinforceForm(item, step.Slot);
        if (mode == "salvage" && !fromUnused && step.Slots == null) return SalvageForm(item, step.Slot);
        return null;
    }

    // what a batch salvage of the 안 씀 gear leaves in the chests, in words ("" nothing). deepKept: [안 씀] pieces the deep thought keeps · locked: marked
    // pieces in other chests left alone now (lockedWhy: which chests and why) · noSalvage: marked pieces that cannot be salvaged
    public static string SalvageLeftWords(int deepKept, int locked, string lockedWhy, int noSalvage)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (deepKept > 0) parts.Add($"심층이 남긴 {deepKept}개는 [안 씀] 상자에 둠");
        if (locked > 0) parts.Add($"다른 상자의 {locked}개는 지금 꺼내지 않음({lockedWhy})");
        if (noSalvage > 0) parts.Add($"분해할 수 없는 {noSalvage}개는 그대로 둠(전설 장비·하나뿐인 도구 등)");
        return string.Join(" · ", parts);
    }

    // ------------------------------------------------------------------ salvage (분해, 2026-11-11)
    // The game destroys the item and gives ScrapPart plus a part of its recipe materials (InventoryUtility.SalvageAll /
    // TrySalvageObject :1205-1345). It cannot be undone, so the goal names the item AND the exact bag slot, both.
    public static string SalvageForm(string item, int slot)
        => string.IsNullOrEmpty(item) || slot < 0 ? "분해(salvage)는 되돌릴 수 없어 item과 slot을 둘 다 지정해야 함(가방의 정확한 칸과 그 칸의 물건 이름)" : null;
    // Whether the slot's item is the one the goal named (name before "#"); null when it is.
    public static string SalvageTarget(string goalItem, int goalSlot, string slotItem, int slot)
        => SalvageTarget(goalItem, goalSlot, slotItem, slot, out _);
    public static string SalvageTarget(string goalItem, int goalSlot, string slotItem, int slot, out string shape)
    {
        if (string.IsNullOrEmpty(goalItem) || goalSlot < 0) { string w = SalvageForm(goalItem, goalSlot); shape = w; return w; }
        if (slot != goalSlot)
        {
            shape = "분해 목표의 칸은 #(고른 칸 #) — 다른 칸의 물건을 분해하지 않음";
            return $"분해 목표의 칸은 {goalSlot}(고른 칸 {slot}) — 다른 칸의 물건을 분해하지 않음";
        }
        if (goalItem.Split('#')[0] == slotItem) { shape = null; return null; }
        string shown = string.IsNullOrEmpty(slotItem) || slotItem == "None" ? "아무것도 없음" : slotItem;
        shape = $"분해 목표의 칸 #에 {shown}(목표는 {goalItem}) — 다른 물건을 분해하지 않음";
        return $"분해 목표의 칸 {goalSlot}에 {shown}(목표는 {goalItem}) — 다른 물건을 분해하지 않음";
    }
    // Where the item may be when it is salvaged: a bag or pouch slot that is not the hand. A worn piece is taken off
    // first and the held thing put away first (separate, visible decisions; a salvage never strips the AI by itself).
    // chosenTool: the slot is the pick or the weapon this character works with (AIInventory's chosen hand records).
    public static string SalvagePlace(bool carried, bool worn, bool held, bool chosenTool)
        => worn ? "착용 중인 장비는 분해하지 않음(먼저 벗어 가방 칸에 둔 뒤 그 칸을 지정)"
            : !carried ? "분해는 가방·파우치 칸의 물건만 가능"
            : held ? "손에 든 물건은 분해하지 않음(다른 것을 든 뒤 그 칸을 지정)"
            : chosenTool ? "지금 주 도구로 쓰는 곡괭이·무기는 분해하지 않음(다른 것을 hold로 주 도구로 든 뒤 그 칸을 지정)" : null;
    // What the game salvages, the narrower of its two checks: the station UI (InventoryHandler.CanSalvage :462-478: levelled
    // or tagged CanBeSalvaged, never Legendary) and the server (TrySalvageObject :1274-1279: tagged, or not stackable and
    // levelled and not Legendary). A stack is left out (the server would salvage the whole stack of a tagged item).
    public static string SalvageKind(bool stackable, bool levelled, bool taggedSalvageable, bool legendary)
        => stackable ? "쌓이는 물품은 분해하지 않음"
            : legendary ? "전설 등급은 분해할 수 없음"
            : !levelled && !taggedSalvageable ? "게임이 분해 대상으로 치지 않는 물품(레벨 있는 장비·분해 가능 표시 물품만)" : null;
    // ScrapPart of one item: InventoryUtility.GetScrapPartsValue(salvaging: true) :1249-1263 — max(1, round(level × 2 ×
    // repairCostMultiplier × 2)); 1 when the item has no durability or level data. Durability left does not change it.
    public static int SalvageScrap(bool hasDurabilityAndLevel, int level, float repairCostMultiplier)
        => !hasDurabilityAndLevel ? 1 : (int)Math.Max(1.0, Math.Round((double)((float)(level * 2) * (repairCostMultiplier * 2f)), MidpointRounding.ToEven));
    // A recipe material back: recipe amount × lerp(0.3, 0.49, durability left / max, at most 1) × salvageMultiplier; the
    // fraction is a chance of one more (TrySalvageObject :1283-1300, Constants.cs:231-233). min..max of that.
    public static void SalvageMaterial(int recipeAmount, int durability, int maxDurability, float salvageMultiplier, out int min, out int max)
    {
        float t = maxDurability > 0 ? Math.Min((float)durability / maxDurability, 1f) : 1f;
        if (t < 0f) t = 0f;
        // each step kept in single precision as the game's Burst code does (the casts stop a wider intermediate)
        float share = (float)(0.3f + (float)((0.49f - 0.3f) * t));
        share = (float)(share * salvageMultiplier);
        float v = (float)(recipeAmount * share);
        min = Math.Max(0, (int)v); max = (float)(v % 1f) > 0f ? min + 1 : min;
    }
    // Done only by what is seen: the item left the station slot it was put into and the bag's ScrapPart went up.
    public static int SalvageConfirmed(bool inputEmptied, int scrapBefore, int scrapAfter)
        => inputEmptied && scrapAfter > scrapBefore ? 1 : 0;
    // The station slot the item is put into: the first empty one of the station's own inventory range.
    public static int SalvageInputSlot(int start, int size, Func<int, bool> empty)
    {
        for (int i = start; i < start + size; i++) if (empty(i)) return i;
        return -1;
    }

    // ---- 검수(2026-11-11) 뒤 보강
    // Room for what the salvage gives, looked at BEFORE anything is posted. The game makes the materials first, then the
    // ScrapPart (TrySalvageObject inside the loop, CreateObject(…, 0, ScrapPart) after it, InventoryUtility.cs:1214-1221);
    // each goes onto a stack of its kind or into an empty slot, else it is dropped at the feet (CreateObject :416-428).
    // emptyAfterPut: empty main-bag slots once the item has left the bag. Every material that can come (max > 0) and
    // has no stack to join needs a slot of its own, and so does the ScrapPart when no stack of it has room.
    [ThreadStatic] public static string LastRoomShape;
    public static string SalvageRoom(int emptyAfterPut, bool scrapStackHasRoom, int materialsWithoutStack)
        => SalvageRoom(emptyAfterPut, scrapStackHasRoom, materialsWithoutStack, out _);
    public static string SalvageRoom(int emptyAfterPut, bool scrapStackHasRoom, int materialsWithoutStack, out string shape)
    {
        int need = (scrapStackHasRoom ? 0 : 1) + Math.Max(0, materialsWithoutStack);
        if (need <= emptyAfterPut) { shape = null; LastRoomShape = null; return null; }
        shape = $"분해 결과물이 가방에 들어갈 자리가 모자람(새 칸 #개 필요: 폐품 조각 {(scrapStackHasRoom ? "기존 묶음에 합쳐짐" : "#칸")}, 묶음 없는 반환 재료 #종; 분해 뒤 빈칸 #개) — 넘치면 게임이 발밑에 떨어뜨리므로 가방을 비운 뒤 분해";
        LastRoomShape = shape;
        return $"분해 결과물이 가방에 들어갈 자리가 모자람(새 칸 {need}개 필요: 폐품 조각 {(scrapStackHasRoom ? "기존 묶음에 합쳐짐" : "1칸")}, 묶음 없는 반환 재료 {Math.Max(0, materialsWithoutStack)}종; 분해 뒤 빈칸 {emptyAfterPut}개) — 넘치면 게임이 발밑에 떨어뜨리므로 가방을 비운 뒤 분해";
    }
    // The last usable pick or weapon is not salvaged, hold record or not: usable = not broken. A broken one may go.
    // othersUsable: other not-broken items of the same use (mining / weapon) in the bag, pouches and hand.
    public static string SalvageLastTool(bool mines, bool weapon, bool broken, int otherUsableMiners, int otherUsableWeapons)
    {
        if (broken) return null;
        if (mines && otherUsableMiners <= 0) return "하나뿐인 쓸 수 있는 곡괭이(캐는 도구)는 분해하지 않음(다른 쓸 수 있는 것을 먼저 마련; 부서진 것은 분해 가능)";
        if (weapon && otherUsableWeapons <= 0) return "하나뿐인 쓸 수 있는 무기는 분해하지 않음(다른 쓸 수 있는 것을 먼저 마련; 부서진 것은 분해 가능)";
        return null;
    }
    // The exact item (id, level, durability, aux identity, update count) seen in the slot when the goal was set is the
    // only thing that goal salvages: the same name in the same slot later is another item.
    public static string SalvagePinned(bool pinKnown, bool sameExact)
        => !pinKnown ? "이 분해 목표가 설 때 잡은 대상 기록이 없음 — 분해하지 않음(지금 가방을 보고 item·slot으로 목표를 다시 내야 함)"
            : sameExact ? null : "그 칸의 물건이 분해 목표가 설 때의 그 물건이 아님(같은 이름의 다른 물건이거나 상태가 바뀜) — 분해하지 않음(지금 가방을 보고 목표를 다시 내야 함)";

    // What one salvage run does next, from what is seen now. The skill and the observer both decide by this (the game
    // reads and the posting stay in AIMaintenance). Order of the facts = order of the run:
    //   put posted → put processed → put seen (bag slot down, station slot up) → salvage posted → processed → gone / scrap up.
    public struct SalvageFacts
    {
        public bool Closed;          // this goal already had its one salvage request (posted, or the item seen gone)
        public bool GoalNames;       // the current goal still names this item and slot
        public bool Room;            // the results fit the bag (SalvageRoom)
        public bool PutPosted, PutProcessed, PutSeen;
        public bool ExactInStation;  // the station slot holds exactly what was put
        public bool SalvagePosted, SalvageProcessed;
        public bool ItemGone, ScrapUp;
    }
    public const string StepPut = "put", StepWaitPut = "wait_put", StepPutFailed = "put_failed", StepPost = "post", StepWaitSalvage = "wait_salvage",
        StepDone = "done", StepUnconfirmed = "unconfirmed", StepRefuseClosed = "refuse_closed", StepRefuseGoal = "refuse_goal", StepRefuseRoom = "refuse_room", StepRefuseChanged = "refuse_changed";
    public static string SalvageNext(SalvageFacts f)
    {
        // once the salvage request is out nothing is ever posted again for it: wait, then say what is seen
        if (f.SalvagePosted) return !f.SalvageProcessed ? StepWaitSalvage : f.ItemGone && f.ScrapUp ? StepDone : StepUnconfirmed;
        if (f.Closed) return StepRefuseClosed;
        if (!f.PutPosted) return !f.GoalNames ? StepRefuseGoal : !f.Room ? StepRefuseRoom : StepPut;
        if (!f.PutSeen) return !f.PutProcessed ? StepWaitPut : StepPutFailed;
        // the item sits in the station slot: the request goes only for the goal that still names it, on exactly that item
        return !f.GoalNames ? StepRefuseGoal : !f.ExactInStation ? StepRefuseChanged : !f.Room ? StepRefuseRoom : StepPost;
    }
    // After the run: does the goal that asked for it go on? done → completed by the seen change; unconfirmed → closed as
    // it is (never completed, never taken up again with the same item and slot); else it stays.
    public static bool SalvageCloses(string step) => step == StepDone || step == StepUnconfirmed;
    // The goal-end sentence of an unconfirmed salvage (AIGoals.CheckDone): outcome "unknown", never "completed".
    public const string SalvageUnconfirmedWhy = "salvage request processed: result not fully confirmed";
    // Whether the current goal takes up the item already put into the station: it names that item and slot, it has not
    // had its request yet, and the item it fixed when it was set is that put item — or its slot was empty then (the item
    // was already in the station). A goal set while ANOTHER item of that name sat in the slot means that other item.
    public static bool SalvageResumes(bool namesPutItemAndSlot, bool closed, bool pinKnown, bool pinIsThePutItem)
        => namesPutItemAndSlot && !closed && (!pinKnown || pinIsThePutItem);
    // A put item is offered back to the bag when the current goal is not the one that takes its salvage up again.
    public static bool SalvageOfferReturn(bool putSeen, bool salvagePosted, bool inFlight, bool goalResumesIt)
        => putSeen && !salvagePosted && !inFlight && !goalResumesIt;

    // ---- 검수(2026-11-15, review-cb1f3617) 뒤 보강: the decisions the C# wiring made by itself are rules here (core-tests run
    // them; AIMaintenance only reads the game and fills the facts).
    // M2 / L3: may the item already put into the station be salvaged under the current goal? The goal takes it up
    // (SalvageResumes), its put is seen and the record's last request is that put, and — looked at again now, not only at
    // the first put — it is not the last usable pick or weapon the character carries. null = it may; else the reason.
    public struct SalvageResumeFacts
    {
        public bool Closed;                 // this goal already had its one salvage request
        public bool PutSeenIdle;            // the put is seen on both sides and the record's last request is that put
        public bool NamesPutItemAndSlot, PinKnown, PinIsThePutItem;
        public string LastTool;             // SalvageLastTool(Seen) for the put item against what is carried now
    }
    public const string ResumeNotThisGoal = "분해대에 넣어 둔 물건은 지금 목표의 분해 대상이 아님 — 먼저 가방으로 되찾아야 새 분해 가능(분해대 가까이에서 프로그램이 자동으로 되찾음)";
    public static string SalvageResumeWhy(SalvageResumeFacts f)
        => f.Closed ? "이 목표의 분해 요청은 이미 나갔음 — 이 목표로는 다시 넣거나 분해하지 않음"
            : !f.PutSeenIdle ? "게시한 분해대 요청의 처리·결과 확인 대기"
            : !SalvageResumes(f.NamesPutItemAndSlot, false, f.PinKnown, f.PinIsThePutItem) ? ResumeNotThisGoal
            : f.LastTool;
    // M3: a salvage goal set now takes up the parked item (its own checks, SalvageResumeWhy) only when the goal's slot does
    // not hold an item of that name; when it does, that slot's item is the goal's item and gets every check of a new
    // request (place, last usable pick / weapon, kind; fixed exactly — durability included — when the goal is set).
    public static bool SalvageGoalResumes(bool parkedNamesItemAndSlot, bool slotHoldsThatName) => parkedNamesItemAndSlot && !slotHoldsThatName;
    // 실기 결함 후보 1 (2026-11-26, PL:2478): the processed put is seen when the chosen station slot (empty before) holds exactly the
    // put item and — both sides counted (the bag slot down by it, the station slot up by it), or the bag slot no longer holds that
    // item. The second: the bag slot was filled by something else right after the put (a pickup), so the two-sided count could not
    // agree; the item is in the station all the same. Before, that ended the record (SalvagePutFailed) and the item stayed in the
    // station with no record — no take back, no report. Not seen (the put failed as before): the station slot does not hold it
    // exactly, or the bag slot still holds it.
    public static bool SalvagePutSeen(bool bothSidesCounted, bool stationHoldsExact, bool bagSlotStillHolds)
        => stationHoldsExact && (bothSidesCounted || !bagSlotStillHolds);

    // ---- 분해대 되찾기 자동 (2026-11-25, 사용자 결정 "코드가 할 수 있는 간단한 일은 코드가 한다"): an item put into the
    // station and left there was taken back only when the decision model (Celeris) chose '되찾기', and that model is asked
    // only for the goals the step scripts do not own — after a gather / craft / explore goal the item stayed in the station.
    // Now the code takes it back by itself (the same take: AIMaintenance.ReturnCandidate → SalvageReturnSkill, its guards)
    // at a step boundary under ANY goal that does not take that salvage up, when the station is near and in view.
    // The game side fills the facts (AIMaintenance.AutoTake, AIBrain.SalvTake.cs); the verdict is here.
    public const float AutoTakeNearTiles = 12f;      // body to the station tile: a short walk, inside a base; farther the item waits there
    public const float AutoTakeRetrySeconds = 30f;   // after a failed take the next try waits this long (from the last failure, any goal: 재검수 하-R2)
    public const int AutoTakeMaxFails = 3;           // failed takes under one goal, then the code stops for that goal (the report says so)
    public const int AutoTakeMaxFailsAll = 6;        // 재검수 하-R2: failed takes of one put over every goal, then the code stops for that put
    public const float AutoTakeLimitSeconds = 30f;   // a take skill started by the code that runs longer is stopped (counted as a failure)
    public const float AutoTakeLetGoWaitSeconds = 10f;   // 재검수 하-R1: after a take was let go for danger / a fight, no start this long
    public const int AutoTakeMaxLetGos = 3;          // 재검수 하-R1: takes let go under one goal, then the code stops for that goal
    public const string AutoTakeNone = "none", AutoTakeContinuing = "continuing", AutoTakeOff = "off", AutoTakeGaveUp = "gaveup",
        AutoTakeBagFull = "bagfull", AutoTakeFar = "far", AutoTakeBusy = "busy", AutoTakeWait = "wait", AutoTakeGo = "go",
        AutoTakeHostStop = "hoststop",   // 검수 중-2: the host's /ai stop — not started until a new goal is set
        AutoTakeGaveUpAll = "gaveupall", AutoTakeDanger = "danger", AutoTakeLetGoWait = "letgowait", AutoTakeLetGoOut = "letgoout";   // 재검수 하-R1·R2·R3
    public struct AutoTakeFacts
    {
        public bool On;                     // the switch (AITestSwitches.SalvTake: salvtake.off turns it off)
        public bool PutSeen;                // the put is seen on both sides and the record's last request is that put
        public bool SalvagePosted, InFlight;   // the salvage request went out / a posted request is not processed yet
        public bool GoalResumes;            // the goal now takes that salvage up: a salvage goal of the put item and slot with
                                            // SalvageResumeWhy(its facts) == null (AIMaintenance.ResumesIt — the same rule as the
                                            // choice, the revalidation and the model's take-back offer)
        public bool StationSeen;            // the station at the record's tile, in view
        public bool ItemThere;              // the station slot holds the put item exactly
        public bool BagRoom;                // the bag takes it (an empty slot)
        public float Dist;                  // body to the station tile
        public bool Busy;                   // a skill runs, a fight, an open bag menu / life list / gather list, a blast wait
        public bool Danger;                 // 재검수 하-R3: AIBaseTidyRun.Danger (an enemy within 8 tiles, hit in the last 10 s, health under half); read only when the rest says go
        public bool HostStopped;            // 검수 중-2: the host said /ai stop and no goal was set since (AIBrain.SalvTakeHostStop)
        public int Fails;                   // takes the code started for this put that failed (Failed only, under the goal of now: 검수 하-4)
        public int FailsAll;                // 재검수 하-R2: … over every goal
        public float SinceFail;             // seconds since the last failure (any goal; meaningful while FailsAll > 0)
        public int LetGos;                  // 재검수 하-R1: takes let go for danger / a fight under the goal of now
        public float SinceLetGo;            // seconds since the last let-go (meaningful while LetGos > 0)
    }
    // The order: nothing to take (no idle put, a request out) → the goal takes it up → off → the host stopped → gave up (this
    // goal, then every goal) → let go too often → the bag full → far / out of view → the item not there as put (the observer
    // settles that) → busy now → danger → waiting after a failure → waiting after a let-go → go.
    public static string AutoTake(AutoTakeFacts f)
    {
        if (!SalvageOfferReturn(f.PutSeen, f.SalvagePosted, f.InFlight, f.GoalResumes)) return f.PutSeen && !f.SalvagePosted && !f.InFlight && f.GoalResumes ? AutoTakeContinuing : AutoTakeNone;
        if (!f.On) return AutoTakeOff;
        if (f.HostStopped) return AutoTakeHostStop;
        if (f.FailsAll >= AutoTakeMaxFailsAll) return AutoTakeGaveUpAll;
        if (f.Fails >= AutoTakeMaxFails) return AutoTakeGaveUp;
        if (f.LetGos >= AutoTakeMaxLetGos) return AutoTakeLetGoOut;
        if (!f.BagRoom) return AutoTakeBagFull;
        if (!f.StationSeen || f.Dist > AutoTakeNearTiles) return AutoTakeFar;
        if (!f.ItemThere) return AutoTakeNone;
        if (f.Busy) return AutoTakeBusy;
        if (f.Danger) return AutoTakeDanger;
        if (f.FailsAll > 0 && f.SinceFail < AutoTakeRetrySeconds) return AutoTakeWait;
        if (f.LetGos > 0 && f.SinceLetGo < AutoTakeLetGoWaitSeconds) return AutoTakeLetGoWait;
        return AutoTakeGo;
    }
    // The words the report's salvage line (AIMaintenance.SalvageText) carries for the verdict ("" = none): the upper LLM
    // reads why the item still sits in the station instead of the code trying again and again.
    // 검수 하-3: far and out of view said apart (a station near behind a wall, or broken, is not "farther than 12 tiles").
    public static string AutoTakeNote(string verdict, float dist, bool seen, string lastFail)
        => verdict == AutoTakeOff ? "자동 되찾기 꺼짐(salvtake.off)"
            : verdict == AutoTakeHostStop ? "호스트가 멈춤(/ai stop) — 새 목표가 설 때까지 자동 되찾기 안 함"
            : verdict == AutoTakeGaveUpAll ? $"자동 되찾기를 이 물건에 대해 모두 {AutoTakeMaxFailsAll}번 실패(마지막: {lastFail}) — 프로그램은 더 시도하지 않음"
            : verdict == AutoTakeGaveUp ? $"자동 되찾기 {AutoTakeMaxFails}번 실패(마지막: {lastFail}) — 이 목표 동안 프로그램은 더 시도하지 않음"
            : verdict == AutoTakeLetGoOut ? $"되찾으러 가다가 위험(적 근처/최근 맞음/체력 절반 미만)으로 {AutoTakeMaxLetGos}번 멈춤 — 이 목표 동안 프로그램은 더 시도하지 않음"
            : verdict == AutoTakeBagFull ? "가방에 빈칸이 없어 자동 되찾기를 못 함 — 가방에 빈칸이 생기면 프로그램이 되찾음"
            : verdict == AutoTakeFar && dist > AutoTakeNearTiles ? $"분해대가 {dist:F0}칸 떨어져 있어 지금은 두고 감 — 분해대 {AutoTakeNearTiles:F0}칸 안에서 보이면 프로그램이 되찾음"
            : verdict == AutoTakeFar && !seen ? $"분해대가 {dist:F0}칸 안에 있지만 지금 보이지 않음(벽 뒤이거나 분해대가 없어졌을 수 있음) — 보이면 프로그램이 되찾음"
            : verdict == AutoTakeDanger ? "위험(적 근처/최근 맞음/체력 절반 미만)이라 자동 되찾기를 미룸 — 위험이 지나면 프로그램이 되찾음"
            : verdict == AutoTakeWait ? $"자동 되찾기 실패(마지막: {lastFail}) — {AutoTakeRetrySeconds:F0}초 뒤 다시 시도"
            : verdict == AutoTakeLetGoWait ? $"되찾으러 가다가 위험(적 근처/최근 맞음/체력 절반 미만)으로 멈춤 — {AutoTakeLetGoWaitSeconds:F0}초 뒤 다시 시도"
            : verdict == AutoTakeBusy || verdict == AutoTakeGo ? "지금 하던 행동이 끝나면 프로그램이 자동으로 되찾음"
            : "";
    // 검수 중-1·하-4·하-5: the brain hook's own steps (AIBrain.SalvTake.cs) as rules.
    // A take the code started, every frame while it runs: a fight (the brain's combat flags) or danger (AIBaseTidyRun.Danger:
    // an enemy within 8 tiles, hit in the last 10 s, health under half — the hook in front of the combat watch reads it
    // itself, as the base-design hooks do) lets it go — the skill stopped so the brain's watches run from the next frame;
    // over AutoTakeLimitSeconds it is stopped once (counted as a failure then).
    public const string RunKeep = "keep", RunLetGo = "letgo", RunLimit = "limit";
    public static string AutoTakeRunning(bool fight, bool danger, float ranSeconds)
        => fight || danger ? RunLetGo : ranSeconds > AutoTakeLimitSeconds ? RunLimit : RunKeep;
    // Whether the end of that take counts as a failed try: only a failure of the take itself. A cancel (a goal change,
    // /ai stop, a reconnect, the fight let-go above) is no failure; the time limit was counted when it stopped the skill.
    public static bool AutoTakeEndCounts(bool failed, bool countedAlready) => failed && !countedAlready;
    // The failed tries count under one goal: a new goal (revision) starts the count again.
    public static int AutoTakeFailsNow(int fails, int failRev, int goalRev) => fails > 0 && failRev != goalRev ? 0 : fails;
    // The salvage request (step 2) goes out only when every fact allows it; the first reason in the run's order otherwise.
    // Looked at right before posting: the item is in the station, so the last-tool rule counts the bag without it.
    public struct SalvagePostFacts
    {
        public bool GoalNames, Closed;      // the current goal is the one this request was chosen for and names it; it had no request yet
        public string Station;              // SalvageLive ?? the station inventory ?? the inventory gate (null = fine)
        public bool PutSeen, PrevProcessed, ExactInStation;
        public string Kind, Room, LastTool;
    }
    public static string SalvagePostWhy(SalvagePostFacts f)
        => !f.GoalNames || f.Closed ? "분해 목표(item·slot)가 바뀌었거나 이 목표의 분해 요청이 이미 나갔음; 분해하지 않음(물건은 분해대 칸에 남음)"
            : f.Station ?? (!f.PutSeen ? "자기 투입 미확인; 분해 요청 없음"
            : !f.PrevProcessed ? "직전 자기 요청 처리 미확인; 분해 요청 없음"
            : !f.ExactInStation ? "게시 직전 분해대 칸의 물건이 넣은 것과 다름; 분해하지 않음"
            : f.Kind ?? f.Room ?? (f.LastTool == null ? null : f.LastTool + "(물건은 분해대 칸에 남음; '되찾기'로 가방에 되돌릴 수 있음)"));
    // M1: how a processed salvage request is settled. done → the goal completes; the item seen exactly as put still in the
    // station slot (not salvaged) → the record goes back to "put and left there", so the take back is offered (the goal is
    // still closed: it never posts again); anything else → the record ends with what is seen.
    public const string SettleDone = "done", SettleKeepPut = "keep_put", SettleEnd = "end";
    public static string SalvageSettle(bool done, bool stationRead, bool gone, bool exactInStation)
        => done ? SettleDone : stationRead && !gone && exactInStation ? SettleKeepPut : SettleEnd;
    // M1 (wording): the item left the station slot and the bag's ScrapPart did not go up. Room was looked at right before
    // the request, so a full bag is only the reason when there is no room now; else someone else took or salvaged it.
    public static string SalvageNoScrapWhy(bool scrapRoomNow, bool slotEmptyNow, string slotNow)
        => "물건은 분해대 칸에서 사라졌지만 가방의 폐품 조각 증가를 보지 못함 — "
            + (!scrapRoomNow ? "지금 가방에 폐품 조각이 들어갈 자리(빈칸·묶음)가 없음: 요청 뒤 처리 사이에 가방이 차서 게임이 발밑에 떨어뜨렸을 수 있음(발밑을 확인)"
            : !slotEmptyNow ? $"분해대 그 칸에 지금 다른 물건({slotNow})이 있음: 다른 사람이나 다른 AI가 꺼내고 다른 것을 넣었을 수 있음(분해대와 주변 사람을 직접 확인)"
            : "요청 직전에 결과물 자리를 확인했고 지금도 자리가 있어 가방이 차서 떨어진 것으로 보기 어려움: 다른 사람이나 다른 AI가 그 물건을 꺼냈거나 분해대 버튼으로 분해했을 수 있음(분해대 주변 사람, 발밑을 확인)");
    // L2: a salvage goal set again with the same item, slot and where while this character's request for the old one is
    // out and not settled takes that request over (its result completes or closes the new goal; it never posts again) —
    // not when the new goal fixed another item of that name in the slot (it means that item, M3).
    public static bool SalvageTakesOver(bool requestOutUnsettled, bool sameItemAndSlot, bool whereMatches, bool pinsAnotherItem) => requestOutUnsettled && sameItemAndSlot && whereMatches && !pinsAnotherItem;
    // M5 of the review (the C# count was under no test): SalvageRoom from the main bag as seen. slot(i) for i < slots:
    // id (0 = empty), amount, stackable. freed: the put will empty one of these slots (the item's own). A stack "has room"
    // when the most that can come still fits under the game's 9999 (CreateObject :411-412); the smallest stack of a kind.
    public static string SalvageRoomSeen(int slots, Func<int, (int id, int amount, bool stackable)> slot, bool freed, int scrapId, int scrap, int parts, Func<int, (int id, int max)> part)
        => SalvageRoomSeen(slots, slot, freed, scrapId, scrap, parts, part, out _);
    public static string SalvageRoomSeen(int slots, Func<int, (int id, int amount, bool stackable)> slot, bool freed, int scrapId, int scrap, int parts, Func<int, (int id, int max)> part, out string shape)
    {
        int empty = 0; var smallest = new System.Collections.Generic.Dictionary<int, int>();
        for (int i = 0; i < slots; i++)
        {
            var x = slot(i);
            if (x.id == 0) { empty++; continue; }
            if (!x.stackable) continue;
            if (!smallest.TryGetValue(x.id, out int have) || x.amount < have) smallest[x.id] = x.amount;
        }
        if (freed) empty++;
        bool scrapRoom = smallest.TryGetValue(scrapId, out int scrapHave) && scrapHave + scrap <= 9999;
        int without = 0;
        for (int j = 0; j < parts; j++)
        {
            var p = part(j);
            if (p.id != scrapId && p.max > 0 && !(smallest.TryGetValue(p.id, out int n) && n + p.max <= 9999)) without++;
        }
        return SalvageRoom(empty, scrapRoom, without, out shape);
    }
    // M6 of the review: SalvageLastTool from what is carried. other(i) for i < slots: whether that slot counts at all (not
    // the item's own slot, not empty), and its broken / mines / weapon. A broken other one is not usable.
    public static string SalvageLastToolSeen(bool mines, bool weapon, bool broken, int slots, Func<int, (bool counts, bool broken, bool mines, bool weapon)> other)
    {
        if (!mines && !weapon) return null;
        int miners = 0, weapons = 0;
        for (int i = 0; i < slots; i++)
        {
            var o = other(i);
            if (!o.counts || o.broken) continue;
            if (o.mines) miners++;
            if (o.weapon) weapons++;
        }
        return SalvageLastTool(mines, weapon, broken, miners, weapons);
    }

    // 가방상자 실기결함 2 (2026-11-10): the upper answer "station:UpgradeForge" (no tile; the report's stations_in_view gave
    // names only) was refused and the goal went on without a where, so no direct choice was ever made. A kind without a tile
    // is taken; the mod fills the tile when exactly one such station is known (ResolveWhere).
    public static bool BareStation(string where)
    {
        if (where == null || !where.StartsWith("station:", StringComparison.Ordinal) || where.Length <= 8 || where.IndexOf('@') >= 0) return false;
        for (int i = 8; i < where.Length; i++) if (!char.IsLetterOrDigit(where[i]) && where[i] != '_') return false;
        return true;
    }
    // Resolves the maintenance station where selector: exact coordinate stays as given; bare or empty resolves to
    // the sole known station when 1 exists, passes bare through when 2 or more exist, and fails when 0 exist.
    public static string ResolveWhere(string where, string facility, System.Collections.Generic.IEnumerable<string> known, out string why)
    {
        why = null;
        string kind = "station:" + facility;
        if (!string.IsNullOrEmpty(where) && where.IndexOf('@') >= 0) return where;
        if (!string.IsNullOrEmpty(where) && where != kind) { why = $"정비 시설 종류가 다름(정비에 맞는 시설 {kind}, 지정 {where})"; return null; }
        var list = new System.Collections.Generic.List<string>();
        if (known != null) foreach (var k in known) if (k != null && k.StartsWith(kind + "@", StringComparison.Ordinal) && !list.Contains(k)) list.Add(k);
        if (list.Count == 1) return list[0];
        if (list.Count >= 2) return string.IsNullOrEmpty(where) ? kind : where;
        why = $"정비 시설 {facility}이(가) 현재 관측·기억에 없음(가서 보거나 놓아야 함)";
        return null;
    }
    public static bool WhereMatches(string goalWhere, string choiceWhere)
    {
        if (string.IsNullOrEmpty(goalWhere) || string.IsNullOrEmpty(choiceWhere) || goalWhere == choiceWhere) return true;
        return BareStation(goalWhere) && choiceWhere.StartsWith(goalWhere + "@", StringComparison.Ordinal);
    }
    // Preserves a bare station kind without pinning it to coordinates so execution selects dynamically.
    public static string GoalWhere(string where, string facility, System.Collections.Generic.IEnumerable<string> known)
        => where;
    // 가방상자 실기결함 2: a slot-given maintenance goal keeps the item it named when it was set (AIGoals.SetGoal fills it):
    // after the AI wore the IronHelm of slot 12 the slot held its CopperHelm, and the goal would have upgraded that instead.
    public static string SlotItemChanged(string goalItem, string slotItem, int slot)
        => SlotItemChanged(goalItem, slotItem, slot, out _);
    public static string SlotItemChanged(string goalItem, string slotItem, int slot, out string shape)
    {
        if (string.IsNullOrEmpty(goalItem) || goalItem.Split('#')[0] == slotItem) { shape = null; return null; }
        string shown = string.IsNullOrEmpty(slotItem) || slotItem == "None" ? "아무것도 없음" : slotItem;
        shape = $"정비 목표의 장비 칸 #에 이제 {shown}(목표를 정할 때 {goalItem}) — 다른 장비를 정비하지 않음; {goalItem}이(가) 있는 칸으로 목표를 다시 정해야 함";
        return $"정비 목표의 장비 칸 {slot}에 이제 {shown}(목표를 정할 때 {goalItem}) — 다른 장비를 정비하지 않음; {goalItem}이(가) 있는 칸으로 목표를 다시 정해야 함";
    }

    public static int RepairConfirmed(bool sameIdentity, int beforeAmount, int afterAmount, int expectedMax)
        => sameIdentity && expectedMax > 0 && beforeAmount < expectedMax && afterAmount == expectedMax ? 1 : 0;
    // A reinforcement is seen when the durability rose above the maximum; wear since the request may have taken it below twice the maximum.
    public static int ReinforceConfirmed(bool sameIdentity, int beforeAmount, int afterAmount, int max)
        => sameIdentity && max > 0 && afterAmount > beforeAmount && afterAmount > max && afterAmount <= TargetAmount("reinforce", max) ? 1 : 0;
    // expected: the durability the in-place request makes (TargetAmount).
    public static int InPlaceConfirmed(string mode, bool sameIdentity, int beforeAmount, int afterAmount, int expected)
        => mode == "reinforce" ? ReinforceConfirmed(sameIdentity, beforeAmount, afterAmount, expected / 2) : RepairConfirmed(sameIdentity, beforeAmount, afterAmount, expected);

    public static int UpgradeConfirmed(bool sameIdentity, int observedLevel, int expectedLevel, bool receivedMain)
        => sameIdentity && expectedLevel > 0 && observedLevel == expectedLevel && receivedMain ? 1 : 0;

    // Old UIActionBuffer history is not evidence of an unconsumed request. The caller checks the matching consumer queue.
    public static string RecoveryReady(bool currentTickNewer, bool appliedTickAtOrAfter, bool matchingQueuePending, bool observedExactInput)
        => currentTickNewer && appliedTickAtOrAfter && !matchingQueuePending && observedExactInput
            ? null : "요청 처리 미확인; 회수 대기";

    // 가방상자 실기4 결함 9 (정비 B·C: the sword came back to slot 11 / 10, not its own 13 / 14 — the first empty main slot, which
    // can be a hotbar slot): the recovered item goes back to the slot it was put from when that is a main bag slot, empty
    // now and allowed for the item; else the first fitting main slot (-1 none), as before
    public static int RecoverySlot(int sourceSlot, bool sourceIsMain, bool sourceEmpty, bool sourceAllows, int firstFit)
        => sourceSlot >= 0 && sourceIsMain && sourceEmpty && sourceAllows ? sourceSlot : firstFit;

    public static bool RecoveryCompletesUpgrade(bool observedUpgrade, bool sameGoalReference, int pendingGoalRevision, int currentGoalRevision)
        => observedUpgrade && sameGoalReference && pendingGoalRevision == currentGoalRevision;

    // What the own upgrade slot says of a record that no request of this session made: an unread slot or the same gear keeps it as it is
    // (none stays none), other gear makes a new one, and an empty slot or a stackable thing leaves none.
    public const int LeftoverKeep = 0, LeftoverNone = 1, LeftoverMake = 2;
    public static int LeftoverStep(bool slotRead, bool slotGear, bool sameAsRecord)
        => !slotRead || sameAsRecord ? LeftoverKeep : slotGear ? LeftoverMake : LeftoverNone;
    public const string UpgradeSlotUnclear = "자기 업그레이드 칸을 읽지 못했거나 장비가 아닌 물품이 들어 있음";

    // Classifies an upgrade pending record after its posted request is processed:
    // 0 = intact (clear Lost), 1 = own take settled (ownTakeDone), 2 = unrecoverable loss (lostReason).
    public static int JudgePendingLoss(
        bool sameItem, bool postedTake, bool arrivedSeen, bool heldNow, bool slotEmpty,
        string itemText, string slotItemText, out string ownTakeDone, out string lostReason)
    {
        ownTakeDone = null;
        lostReason = null;
        if (sameItem) return 0;
        if (postedTake)
        {
            if (arrivedSeen || heldNow)
            {
                ownTakeDone = heldNow
                    ? $"자기 회수 요청 처리 확인, 장비 {itemText}가 이 캐릭터에게 들어온 것을 봄(지금 지님)"
                    : $"자기 회수 요청 처리 확인, 장비 {itemText}가 이 캐릭터에게 들어온 것을 봤고 그 뒤 옮겨짐(옮긴 곳은 이 기록으로 확인하지 않음)";
                return 1;
            }
            if (slotEmpty)
            {
                ownTakeDone = "자기 회수 요청 처리 확인, 자기 업그레이드 칸 비어 있음(회수됨; 이후 이동은 이 기록으로 확인하지 않음)";
                return 1;
            }
            lostReason = $"자기 회수 요청은 처리됐지만 장비가 이 캐릭터에게 들어온 것을 보지 못함(자기 업그레이드 칸에 다른 물건 {slotItemText})";
            return 2;
        }
        lostReason = slotEmpty ? "자기 업그레이드 칸이 비어 있음" : $"자기 업그레이드 칸에 다른 물건({slotItemText})";
        return 2;
    }

    public const int PendingLossHold = -1, PendingLossNormal = 0, PendingLossTakeDone = 1, PendingLossConfirmed = 2;

    // Applies one observation to pending loss state: holds preserve pending without confirming loss,
    // normal/take-done observations clear Lost, and only direct loss observations set LostFresh.
    public static int StepPendingLoss(
        bool canObserve, bool slotMatches, bool readOk,
        bool sameItem, bool postedTake, bool arrivedSeen, bool heldNow, bool slotEmpty,
        string itemText, string slotItemText,
        ref string lost, ref bool lostFresh, out string ownTakeDone)
    {
        ownTakeDone = null;
        lostFresh = false;
        if (!canObserve)
        {
            lost = null;
            return PendingLossNormal;
        }
        if (!slotMatches || !readOk)
            return PendingLossHold;
        int verdict = JudgePendingLoss(sameItem, postedTake, arrivedSeen, heldNow, slotEmpty, itemText, slotItemText, out ownTakeDone, out string nextLost);
        if (verdict == 1)
        {
            lost = null;
            return PendingLossTakeDone;
        }
        if (verdict == 0 || nextLost == null)
        {
            lost = null;
            return PendingLossNormal;
        }
        lost = nextLost;
        lostFresh = true;
        return PendingLossConfirmed;
    }

    // ------------------------------------------------------------------ 결함 8 (base14g 실기 2026-11-15, defect8.md)
    // The maintenance line of the report (AIMaintenance.Report) carries the last result sentence (State.LastResult) with
    // the goal revision it was written under (State.LastResultRev). A sentence of another goal is not this goal's fact:
    // the salvage sentence of C-2 went out in the first report of the new repair goal of B and held the place of its
    // "ScrapPart 1개 부족(main 0/1)". Whether the sentence goes in:
    //   - written under the goal revision of now: shown;
    //   - a repair / reinforce / upgrade maintenance goal runs (the modes that read a cost): judged again at once (ExactCandidate)
    //     — then shown only if that judgement wrote it (a candidate found writes nothing: nothing old is shown);
    //   - no goal runs and the sentence is of the goal that just ended (its revision is one before now: the clear
    //     counts one): shown — the bridge takes that latest goal's shortage as the one of now (lackfix N1);
    //   - else (another goal, or older): not shown. The pending / repair / salvage records are shown apart, whatever the goal.
    public const int LastShow = 0, LastRecheck = 1, LastHide = 2;
    public static bool CostGoal(bool maintenanceGoal, string mode) => maintenanceGoal && (InPlace(mode) || mode == "upgrade");
    public static int LastResultUse(int textRev, int goalRev, bool goalRuns, bool costGoal, bool rechecked)
    {
        if (textRev == goalRev) return LastShow;
        if (costGoal) return rechecked ? LastHide : LastRecheck;
        return !goalRuns && textRev >= 0 && textRev == goalRev - 1 ? LastShow : LastHide;
    }
    // 검수 권고 1: the revision a record's settling sentence is written with — the goal revision its last request was posted
    // under (a record is settled by the observer when it is seen, maybe under a later goal), the revision of now when the
    // record's goal is the one of now, or when the post revision is not known
    public static int RecordResultRev(int postedRev, int nowRev, bool forGoalNow)
        => forGoalNow || postedRev < 0 || postedRev > nowRev ? nowRev : postedRev;
    // what maintenance supports, after the line in the action model's input (AIBrain.BuildInput adds it; the upper LLM reads it in its brief)
    public const string ReportTail = ". 일반 수리/단일 레벨 업그레이드/물건 하나 분해(salvage)만 지원; 임시 pending은 월드 재입장 뒤 복원되지 않음";
    // pending / repair / salvage: the record sentences (null when there is none); last: the result sentence as LastResultUse let it.
    // The line ends without its last full stop: the trailing spaces and one '.' of the last part are taken off (ReportTail brings
    // its own ". ")
    public static string ReportText(string pending, string repair, string salvage, string last)
    {
        string body = ((pending == null ? "자기 pending 없음. " : pending + " ") + (repair == null ? "" : repair + " ") + (salvage == null ? "" : salvage + " ") + last).TrimEnd();
        if (body.EndsWith(".", StringComparison.Ordinal)) body = body.Substring(0, body.Length - 1);
        return "장비 정비: " + body;
    }
    // the action model's line with nothing pending and no last result (AIInputTrim.DropMaintenanceLine leaves it out of that input)
    public const string IdleReport = "장비 정비: 자기 pending 없음" + ReportTail;
}
