// AITestGear — TEST ONLY bag and gear states of one AI character (치트모드-전투보완 5, 2026-11-10; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-10-치트모드-전투보완). Behind AIPlayers/testcmds.on like the other test commands.
//   /ai <member> give <ObjectID> [count] [slot=N] [lvl=N] [dur=N]
//        without slot/lvl/dur: as before (the first empty slot of the main inventory; an unstackable item gets its
//        full durability). slot=N = that main-inventory slot (0-9 hotbar, 10.. bag), replacing what is there;
//        lvl=N = the item's level (ObjectDataCD.variation); dur=N = the durability of an unstackable item (its amount;
//        0 = broken). lvl= and dur= are refused on a stackable item (a stack's variation is not a level) and lvl= above
//        the game's max level (LevelScaling.GetMaxLevel) is refused.
//   /ai <member> equip <ObjectID> [lvl=N] [dur=N]
//        into the gear slot of its kind (AIInventory.SlotsFor + SlotAllows: the game's ItemMatchesSlot pairs; the
//        first empty one, never a vanity slot). Armor, accessories and the off hand are written into the slot (the
//        game sums the worn conditions from the slot buffer, SummarizeConditionsSystem); a bag, pouch, lantern or pet
//        is given into the bag and swapped in by the game's own request (UIInputAction.InventoryChange / Create.Swap),
//        because the size of the bag and pouches follows the game's own handling.
//   /ai <member> fill [ObjectID]   every empty main-inventory slot gets 1 of the item (default Wood) — "bag full"
//   /ai <member> fill clear        the slots the fills filled, when they still hold that item, give back what the fill
//                                  put in (a stack that grew since keeps the rest; the same or less = emptied)
// Written on the server straight into the character's buffer: it stays in the save (test characters only).
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Entities;
using Unity.Mathematics;

public static class AITestGear
{
    public static void Command(World server, Entity player, string arg, string[] parts)
    {
        var words = new List<string>();
        for (int i = 2; i < parts.Length; i++) words.Add(parts[i]);
        if (arg == "give") Give(server, player, words);
        else if (arg == "equip") Equip(server, player, words);
        else if (arg == "fill") Fill(server, player, words);
    }

    private static bool Item(string name, out ObjectID id) => Enum.TryParse(name, true, out id) && id != ObjectID.None && Enum.IsDefined(typeof(ObjectID), id);

    // The slot value of an item: an unstackable item's amount is its durability (dur= or the full one), a stackable
    // one's is the count; lvl= is the variation.
    private static bool Value(ObjectID id, AITestRules.ItemArgs a, out ContainedObjectsBuffer value, out string why)
    {
        value = default; why = null;
        ObjectInfo info = PugDatabase.GetObjectInfo(id);
        bool stack = info == null || info.isStackable;
        // 검수 반영 9: no dur= / lvl= on a stackable item, lvl at most the game's max level
        string no = AITestRules.ItemArgsProblem(stack, a, LevelScaling.GetMaxLevel());
        if (no != null) { why = $"{id}은(는) {no}"; return false; }
        int amount = stack ? a.Count : a.Durability >= 0 ? a.Durability : info.initialAmount;
        value = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, amount = amount, variation = math.max(0, a.Level) } };
        return true;
    }

    private static void Give(World server, Entity player, List<string> words)
    {
        const string usage = "사용법: /ai give <ObjectID> [개수] [slot=N] [lvl=N] [dur=N]";
        if (!AITestRules.ParseItemArgs(words, true, out var a, out string err)) { AIPlayerSpikeMod.Reply($"{usage}{(words.Count > 0 ? " — " + err : "")}"); return; }
        if (!Item(a.Item, out ObjectID gid)) { AIPlayerSpikeMod.Reply(usage); return; }
        if (!Value(gid, a, out var value, out string why)) { AIPlayerSpikeMod.Reply($"[시험용] {why}"); return; }
        var em = server.EntityManager;
        int mainStart = AIInventory.MainStart(server, player), mainEnd = AIInventory.MainEnd(server, player);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int amount = value.objectData.amount;
        if (a.Slot >= 0)
        {
            if (a.Slot < mainStart || a.Slot >= math.min(mainEnd, buf.Length)) { AIPlayerSpikeMod.Reply($"[시험용] slot={a.Slot}은(는) 본 가방 범위({mainStart}~{mainEnd - 1}) 밖 — 넣지 않음. 장비 칸은 /ai equip"); return; }
            var old = buf[a.Slot];
            var s = old; s.objectData = value.objectData; s.auxDataIndex = 0; buf[a.Slot] = s;
            AIPlayerSpikeMod.Log($"TEST-ONLY give item={gid} amount={amount} slot={a.Slot} lvl={value.objectData.variation} replaced={old.objectID}");
            AIPlayerSpikeMod.Reply($"[시험용] {gid} x{amount}{(value.objectData.variation > 0 ? $" 레벨 {value.objectData.variation}" : "")} → {AIAgent.Cur.Name} 가방 {a.Slot}번 칸{(old.objectID != ObjectID.None ? $" (있던 {old.objectID} 덮어씀)" : "")}");
            return;
        }
        // the first empty slot of the main inventory (hotbar + bag), as before (N8, 재실기 2026-11-09)
        for (int i = mainStart; i < math.min(mainEnd, buf.Length); i++)
        {
            if (buf[i].objectID != ObjectID.None) continue;
            var s = buf[i]; s.objectData = value.objectData; s.auxDataIndex = 0; buf[i] = s;
            if (a.Level < 0 && a.Durability < 0) AIPlayerSpikeMod.Log($"TEST-ONLY give: {gid} x{amount} into AI slot {i}");
            else AIPlayerSpikeMod.Log($"TEST-ONLY give item={gid} amount={amount} slot={i} lvl={value.objectData.variation} replaced=None");
            AIPlayerSpikeMod.Reply($"[시험용] {gid} x{amount}{(value.objectData.variation > 0 ? $" 레벨 {value.objectData.variation}" : "")} → {AIAgent.Cur.Name} 가방 {i}번 칸");
            return;
        }
        AIPlayerSpikeMod.Log($"TEST-ONLY give: {gid} not given, no empty slot in the main inventory {mainStart}..{mainEnd - 1}");
        AIPlayerSpikeMod.Reply($"[시험용] 본 가방({mainStart}~{mainEnd - 1}번 칸)에 빈 칸 없음 — 넣지 않음");
    }

    private static void Equip(World server, Entity player, List<string> words)
    {
        const string usage = "사용법: /ai equip <ObjectID> [lvl=N] [dur=N]";
        if (!AITestRules.ParseItemArgs(words, false, out var a, out string err)) { AIPlayerSpikeMod.Reply($"{usage}{(words.Count > 0 ? " — " + err : "")}"); return; }
        if (!Item(a.Item, out ObjectID id)) { AIPlayerSpikeMod.Reply(usage); return; }
        if (!Value(id, a, out var value, out string why)) { AIPlayerSpikeMod.Reply($"[시험용] {why}"); return; }
        ObjectInfo info = PugDatabase.GetObjectInfo(id);
        if (info == null) { AIPlayerSpikeMod.Reply($"[시험용] {id} 정보 없음"); return; }
        var em = server.EntityManager;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        var slots = AIInventory.SlotsFor(server, player, SlotAct.Wear);
        var gear = new List<(string name, string type, bool empty)>();
        foreach (var g in slots) gear.Add((g.name, g.type.ToString(), g.slot >= 0 && g.slot < buf.Length && buf[g.slot].objectID == ObjectID.None));
        int pick = AITestRules.EquipSlot(info.objectType.ToString(), gear);
        if (pick < 0 || slots[pick].slot < 0 || slots[pick].slot >= buf.Length) { AIPlayerSpikeMod.Reply($"[시험용] {id}({info.objectType})은(는) 장비 칸에 넣는 물품이 아님 — 넣지 않음. 가방에는 /ai give"); return; }
        string name = slots[pick].name; int slot = slots[pick].slot;
        // the same rule the wear choices use (AIInventory.SlotAllows: a gear slot takes only its own kind)
        string no = AIInventory.SlotAllows(server, player, slot, value);
        if (no != null) { AIPlayerSpikeMod.Reply($"[시험용] {id}을(를) {name} 칸에 넣을 수 없음: {no}"); return; }
        string lvl = value.objectData.variation > 0 ? $" 레벨 {value.objectData.variation}" : "";
        if (AITestRules.EquipWritesSlot(name))
        {
            var old = buf[slot];
            var s = old; s.objectData = value.objectData; s.auxDataIndex = 0; buf[slot] = s;
            AIPlayerSpikeMod.Log($"TEST-ONLY equip item={id} gear={name} slot={slot} amount={value.objectData.amount} lvl={value.objectData.variation} how=write replaced={old.objectID}");
            AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} {name} 칸에 {id}{lvl} 착용(내구 {value.objectData.amount}){(old.objectID != ObjectID.None ? $", 있던 {old.objectID}은(는) 없앰" : "")}");
            return;
        }
        // bag, pouch, lantern, pet: into the first empty bag slot (else hotbar), then the game's own swap with the gear slot
        int mainStart = AIInventory.MainStart(server, player), mainEnd = math.min(AIInventory.MainEnd(server, player), buf.Length);
        int from = -1;
        for (int pass = 0; pass < 2 && from < 0; pass++)
            for (int i = pass == 0 ? math.max(mainStart, 10) : mainStart; i < mainEnd && from < 0; i++)
                if (buf[i].objectID == ObjectID.None) from = i;
        if (from < 0) { AIPlayerSpikeMod.Reply($"[시험용] 본 가방에 빈 칸이 없어 {id}을(를) 넣고 {name} 칸과 바꿀 수 없음 — 넣지 않음"); return; }
        { var s = buf[from]; s.objectData = value.objectData; s.auxDataIndex = 0; buf[from] = s; }
        bool queued = AICraft.QueueInventoryChange(server, player, Create.Swap(player, player, from, slot));
        AIPlayerSpikeMod.Log($"TEST-ONLY equip item={id} gear={name} slot={slot} amount={value.objectData.amount} lvl={value.objectData.variation} how=swap from={from} queued={queued}");
        AIPlayerSpikeMod.Reply(queued
            ? $"[시험용] {AIAgent.Cur.Name} {id}{lvl}을(를) 가방 {from}번 칸에 넣고 {name} 칸과 교환 요청(다음 서버 틱에 게임이 처리)"
            : $"[시험용] {id}{lvl}을(를) 가방 {from}번 칸에 넣었지만 {name} 칸과의 교환 요청을 넣지 못함(UIActionBuffer)");
    }

    private static void Fill(World server, Entity player, List<string> words)
    {
        const string usage = "사용법: /ai fill [ObjectID] (본 가방 빈 칸을 1개씩 채움, 기본 Wood) · /ai fill clear (채운 칸 비우기)";
        var agent = AIAgent.Cur;
        var em = server.EntityManager;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int mainStart = AIInventory.MainStart(server, player), mainEnd = math.min(AIInventory.MainEnd(server, player), buf.Length);
        if (words.Count == 1 && (words[0].Equals("clear", StringComparison.OrdinalIgnoreCase) || words[0] == "비우기"))
        {
            // 검수 반영 2: only what the fill put in is taken (a stack the AI added to keeps the rest)
            int cleared = 0, kept = 0, reduced = 0;
            foreach (var (slot, item, amount) in agent.TestFill)
            {
                ObjectInfo fi = PugDatabase.GetObjectInfo((ObjectID)item);
                int left = slot < 0 || slot >= buf.Length ? -1 : AITestRules.FillClearLeft((int)buf[slot].objectID, buf[slot].amount, item, amount, fi == null || fi.isStackable);
                if (left < 0) { kept++; continue; }   // moved or used since: left alone
                var s = buf[slot];
                if (left == 0) { s.objectData = new ObjectDataCD(); s.auxDataIndex = 0; cleared++; }
                else { var od = s.objectData; od.amount = left; s.objectData = od; reduced++; }
                buf[slot] = s;
            }
            agent.TestFill.Clear();
            AIPlayerSpikeMod.Log($"TEST-ONLY fill clear slots={cleared} changed={kept} reduced={reduced}");
            AIPlayerSpikeMod.Reply($"[시험용] {agent.Name} 채운 칸 {cleared}칸 비움{(reduced > 0 ? $", 그 사이 더 쌓인 {reduced}칸은 채운 수량만 뺌" : "")}{(kept > 0 ? $"(그 사이 바뀐 {kept}칸은 그대로 둠)" : "")}");
            return;
        }
        ObjectID id = ObjectID.Wood;
        if (words.Count > 1 || words.Count == 1 && !Item(words[0], out id)) { AIPlayerSpikeMod.Reply(usage); return; }
        int n = 0;
        for (int i = mainStart; i < mainEnd; i++)
        {
            if (buf[i].objectID != ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id);
            int put = info != null && !info.isStackable ? info.initialAmount : 1;
            var s = buf[i]; s.objectData = new ObjectDataCD { objectID = id, amount = put }; s.auxDataIndex = 0; buf[i] = s;
            AITestRules.FillRemember(agent.TestFill, i, (int)id, put); n++;   // 재검수 R6: a slot filled again is listed once
        }
        AIPlayerSpikeMod.Log($"TEST-ONLY fill item={id} slots={n} range={mainStart}..{mainEnd - 1}");
        AIPlayerSpikeMod.Reply($"[시험용] {agent.Name} 본 가방({mainStart}~{mainEnd - 1}) 빈 칸 {n}칸을 {id}(으)로 채움. 비우기: /ai {agent.Id} fill clear");
    }
}
