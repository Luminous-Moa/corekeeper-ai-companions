// AIGearSets — a member's gear sets in the game (their rules: Core/AIGearSetBook.cs): the file, the change of the worn preset, the swaps that fill
// the presets between the plan's steps and while idle, the field's own choices, the chest takes of the idle work and the test command.
// A member with no gear-sets.json does nothing here. The one place that changes the book and asks for another preset (AIBody.AskPreset).
using System;
using System.Collections.Generic;
using System.IO;
using Inventory;
using PugTilemap;
using Unity.Entities;
using UnityEngine;

public static class AIGearSets
{
    // Where this character's sets are kept for the world now (installed by the runtime; null: not kept on disk).
    public static Func<string> SetPath = () => null;

    private const float SwapWaitSeconds = 2f, SlotRestSeconds = 60f, AskWaitSeconds = 2f, LookSeconds = 0.5f, ChestLookSeconds = 30f, ItemRestSeconds = 120f;

    private sealed class Sent { public int From, To; public ContainedObjectsBuffer WasFrom, WasTo; public InventorySwapProgress Swap; public Unity.NetCode.NetworkTick Tick; public float At; }
    private sealed class State
    {
        public World World; public Entity Player; public string WorldId = "";
        public GearSetBook Book = new GearSetBook();
        public bool Kept;                  // a file was read or a list received
        public GearSetJudge Rule = new GearSetJudge();
        public GearSetPick Pick;           // the set the field chose
        public float AskedAt = -99f;       // … and when its change was asked for
        public Sent Out;                   // the swap waiting for its confirmation
        public Dictionary<int, float> SlotRest = new Dictionary<int, float>();
        public Dictionary<ObjectID, string> Wanted;   // every item some set wants (null: made at the next look)
        public float NextLook = -99f; public int LookRev = -1;
        public bool OnMold; public float MoldAt = -99f;
        public float ChestAt = -99f;
        public Dictionary<string, float> ItemRest = new Dictionary<string, float>(StringComparer.Ordinal);
        public List<string> Refused;       // why the last list received was not taken (null: it was, or none came)
    }
    private static readonly Dictionary<AIAgent, State> States = new Dictionary<AIAgent, State>();
    private static State Cur => AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s) ? s : null;
    // This character's sets, read from disk when the world or its body changed.
    private static State Sync(World server, Entity player)
    {
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (States.TryGetValue(AIAgent.Cur, out var s) && ReferenceEquals(s.World, server) && s.Player == player && s.WorldId == world) return s;
        States[AIAgent.Cur] = s = new State { World = server, Player = player, WorldId = world };
        try
        {
            string path = SetPath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.WaitPath(path, 5000);   // a save of this file still queued is on disk first
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return s;
            var book = GearSetBook.TryRead(File.ReadAllText(path));
            if (book == null) { AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name}: file unreadable, no sets, kept as it is until a new list: {path}"); return s; }
            s.Book = book; s.Kept = true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: file not read, no sets", e); }
        return s;
    }
    private static void Changed(State s)
    {
        s.Wanted = null; s.NextLook = -99f;
        try
        {
            string path = SetPath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.Replace(path, s.Book.Write(), AIRecordWriter.Utf8);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: file not saved", e); }
    }

    // Before AIPlanner.Tick: a step that ended this frame has its first swap out before the next one starts.
    internal static void Tick(World server, Entity player, float now)
    {
        var s = Sync(server, player); if (!s.Kept) return;
        bool settled = Settle(server, player, now, s);
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<HealthCD>(player) || em.GetComponentData<HealthCD>(player).health <= 0) return;
        Judge(server, player, now);
        if (settled) Fill(server, player, now, s);
    }

    // ---- what others ask
    internal static bool HasSet(int preset) => NameOf(preset) != "";
    // the name of the set on that preset ("" none); a report reads it
    internal static string NameOf(int preset)
    {
        var s = Cur;
        if (s != null) foreach (var set in s.Book.Sets) if (set.Preset == preset) return set.Name;
        return "";
    }
    // the preset an equip that names this set puts into: -1 no name (the worn gear), -2 no such set (no slot)
    internal static int PresetOf(string name) => string.IsNullOrEmpty(name) ? -1 : Cur?.Book.Named(name)?.Preset ?? -2;
    internal static bool HasSets => Cur != null && Cur.Book.Sets.Count > 0;
    // the report's gear_sets: a line per set in their order (null: no set). Reads only
    internal static List<string> ReportLines(World server, Entity player) => HasSets ? Lines(server, player, true) : null;
    // the deep thought's side of a report: the same lines without the slots' pieces, the list itself and why the last one was not taken (null: not known)
    internal static DeepSetFacts DeepFacts(World server, Entity player)
    {
        var s = Cur; var lines = s == null ? null : Lines(server, player, false);
        return lines == null ? null : new DeepSetFacts { Lines = lines, Book = s.Book.Write(), Refused = s.Refused ?? new List<string>() };
    }
    // a line per set in their order; slots: with what the slots of a set not worn hold, a broken weapon in the bag counted as here (null: failed)
    private static List<string> Lines(World server, Entity player, bool slots)
    {
        var s = Cur;
        try
        {
            var f = Look(server, player, Time.realtimeSinceStartup, s, WantedOf(s.Book), AIPlanner.GearStepsLeft(AIPlanner.GearStepDone));
            var (filled, kept, _) = GearSetFill.FromBag(f);
            int worn = AIInventory.ActivePreset(server, player); var lines = new List<string>();
            foreach (var set in s.Book.Sets)
            {
                var pieces = new List<string>();
                if (slots) foreach (var x in AIInventory.PresetSlots(server, player, set.Preset))
                    if (AIInventory.Read(server, player, x.slot, out var item) && item.objectID != ObjectID.None) pieces.Add(AIReportStock.WornPiece(AIGearState.WornSlot(x.name, x.slot, item, AIInventory.Quantity(item))));
                bool weapon = slots ? Enum.TryParse(set.Weapon, out ObjectID arm) && AIInventory.Available(server, player, arm) > 0 : Unbroken(server, player, set.Weapon);
                lines.Add(GearSetReport.Line(set, set.Preset == worn, s.Pick?.Set == set.Name ? "골라 입음" : s.Rule.Rule == set.Name ? s.Rule.Why : "", f.Slots, filled, kept, weapon, pieces));
            }
            return lines;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: the report's lines failed", e); return null; }
    }
    // this member's sets, in their order
    internal static List<(string name, bool worn, GearSet set)> SetsNow(World server, Entity player)
    {
        var l = new List<(string name, bool worn, GearSet set)>(); var s = Cur; if (s == null) return l;
        int worn = AIInventory.ActivePreset(server, player);
        foreach (var set in s.Book.Sets) l.Add((set.Name, set.Preset == worn, set));
        return l;
    }
    // what the sets of the other members in the world still wait for, a name for each piece
    internal static List<string> Awaited(World server) => AwaitedBy(server, false);
    // the item names the sets of every member in the world wait for
    internal static HashSet<string> Needed(World server) => new HashSet<string>(AwaitedBy(server, true), StringComparer.Ordinal);

    // true when this specific member's gear sets still lack itemName (piece or unbroken weapon).
    internal static bool AgentNeedsItem(World server, AIAgent agent, Entity player, string itemName)
    {
        if (server == null || !server.IsCreated || agent == null || player == Entity.Null || string.IsNullOrEmpty(itemName))
            return false;
        if (!server.EntityManager.Exists(player)) return false;
        using (AIAgent.Enter(agent))
        {
            var s = Sync(server, player);
            if (!s.Kept || s.Book.Sets.Count == 0) return false;
            var missing = MissingOf(server, player, Time.realtimeSinceStartup, s);
            for (int i = 0; i < missing.Count; i++)
            {
                if (string.Equals(missing[i], itemName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
    // own: the member in scope too
    private static List<string> AwaitedBy(World server, bool own)
    {
        var l = new List<string>(); float now = Time.realtimeSinceStartup;
        foreach (var a in AIPlayerSpikeMod.Joined())
        {
            if (!own && a == AIAgent.Cur || !States.TryGetValue(a, out var s) || !ReferenceEquals(s.World, server) || s.Book.Sets.Count == 0) continue;
            var player = AIPlayerSpikeMod.ServerPlayerOf(a); if (!server.EntityManager.Exists(player)) continue;
            using (AIAgent.Enter(a)) l.AddRange(MissingOf(server, player, now, s));
        }
        return l;
    }
    // what this member's sets wait for: the pieces in no slot of their own once the fill is done and not in the bag, and the weapons with no unbroken one in the bag
    private static List<string> MissingOf(World server, Entity player, float now, State s)
        => GearSetFill.Missing(Look(server, player, now, s, Wanted(s), null), weapon => Unbroken(server, player, weapon));
    private static bool Unbroken(World server, Entity player, string weapon) => Enum.TryParse(weapon, out ObjectID id) && AICombatArms.SpareCount(server, player, (int)id, -1) > 0;
    // the worn set's weapon (null: none)
    internal static string WeaponNow { get { var s = Cur; string w = s == null || s.Book.Sets.Count == 0 ? "" : s.Book.On(AIBody.PresetSent)?.Weapon; return string.IsNullOrEmpty(w) ? null : w; } }
    // a swap waits for its confirmation and no fight runs: the next step waits
    internal static bool Filling => Cur?.Out != null && !Fighting;
    private static bool Fighting => AICombatChoices.On || AIBrain.InCombatNow;

    // ---- a list received: always the whole one. false: nothing changed, why has every reason
    internal static bool Apply(World server, Entity player, string json, List<string> why)
    {
        var s = Sync(server, player); string was = s.Kept ? s.Book.Write() : null;
        if (!s.Book.Receive(json, Worn(server, player), Item, why)) { s.Refused = why; return false; }
        s.Refused = null;
        if (s.Pick != null && s.Book.Named(s.Pick.Set) == null) s.Pick = null;
        if (s.Book.Write() == was) return true;
        s.Kept = true; Changed(s);
        AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} sets {s.Book.Write()}");
        return true;
    }
    // a received plan: a set chosen in the last step of the plan before is kept for this one, any other choice ends
    internal static void PlanReceived(string source) { var s = Cur; if (s?.Pick != null && !s.Pick.Holds(source)) s.Pick = null; }
    private static (string id, string type) Item(string name)
        => AIBrain.TryDeclaredItemPublic(name, out ObjectID id, out _) ? (id.ToString(), PugDatabase.GetObjectInfo(id)?.objectType.ToString() ?? "") : (null, "");

    // ---- which preset
    // the preset worn: the one the input asks for, before the first input the body's own
    private static int Worn(World server, Entity player) => AIBody.PresetSent >= 0 ? AIBody.PresetSent : AIInventory.ActivePreset(server, player);
    private static void Wear(State s, World server, Entity player, GearSet to, string why)
    {
        AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} switch {s.Book.On(Worn(server, player))?.Name ?? "-"}->{to.Name} why='{why}' combat={(AICombatChoices.On ? 1 : 0)}");
        AIBody.AskPreset(to.Preset);
    }
    // true: the worn set was changed
    internal static bool Judge(World server, Entity player, float now)
    {
        try
        {
            var s = Sync(server, player); if (!s.Kept || s.Book.Sets.Count == 0) return false;
            var g = AIGoals.Goal;
            if (s.Pick != null && !s.Pick.Holds(AIPlanner.Cur.Plan.KeepsSource)) s.Pick = null;
            bool own = g.kind == GoalKind.Unequip || g.kind == GoalKind.Equip && (string.IsNullOrEmpty(g.gearSet) || g.item == ObjectID.None);
            var f = Conditions(server, player, now, s);
            f.Held = s.Pick != null || own; f.Worn = Worn(server, player);
            f.Ready = x => GearSetFill.Ready(x, SlotsOf(server, player, x.Preset));
            var to = s.Rule.Next(s.Book, f, out string why); if (to == null) return false;
            Wear(s, server, player, to, why);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: the look at the conditions failed (nothing changed)", e); return false; }
    }
    private static GearSetNow Conditions(World server, Entity player, float now, State s)
    {
        var em = server.EntityManager; var h = em.GetComponentData<HealthCD>(player);
        AIBrain.GearSetFight(out bool on, out int threats, out var foes, out bool boss, out bool helping);
        var f = new GearSetNow { Now = now, Fight = on, Threats = threats, Boss = boss, Helping = helping, Hp = h.health, MaxHp = AIExperience.MaxHp(em, player, h), Do = AIGoalKinds.Of(AIGoals.Goal.kind)?.WireName ?? "", Area = AIExperience.AreaNow };
        if (foes != null && Uses(s, w => w.Foe != "")) { f.Foes = new HashSet<string>(StringComparer.Ordinal); foreach (var id in foes) f.Foes.Add(id.ToString()); }
        if (Uses(s, w => w.Area.Contains(GearSetBook.Mold)))
        {
            if (now >= s.MoldAt)
            {
                s.MoldAt = now + LookSeconds;
                var top = new AITileReader(server).Top(AIBody.TileOf(AIBody.Pos(server, player)));
                s.OnMold = top.tileType == TileType.ground && top.tileset == (int)Tileset.Mold;
            }
            f.OnMold = s.OnMold;
        }
        return f;
    }
    private static bool Uses(State s, Predicate<GearSetWhen> what) => s.Book.Sets.Exists(x => x.When.Exists(what));

    // ---- the field's choice of a whole set (an equip with a set alone)
    internal static bool PickOnly(AIGoal g) => g != null && g.kind == GoalKind.Equip && g.item == ObjectID.None && !string.IsNullOrEmpty(g.gearSet);
    internal static bool PickOnly(PlanStep st) => st != null && st.Do == AIGoalKinds.Of(GoalKind.Equip).WireName && !string.IsNullOrEmpty(st.GearSet) && AIInventoryGoalForm.NoItem(st.Item);
    // null: there is a set of that name
    internal static string CheckName(World world, Entity player, string name)
    {
        var sets = Sync(world, player).Book;
        return sets.Sets.Count == 0 ? "세팅이 아직 없음" : sets.Named(name) != null ? null : $"'{name}' 세팅 없음. 지금 세팅: {string.Join(", ", sets.Sets.ConvertAll(x => x.Name))}";
    }
    // null: it can be worn now. A set the bag completes marks the step as short (AIStepShort); the steps of the plan before do not count
    internal static string CheckPick(World world, Entity player, string name)
    {
        if (CheckName(world, player, name) is string none) return none;
        var s = Sync(world, player); var set = s.Book.Named(name);
        var slots = SlotsOf(world, player, set.Preset);
        if (GearSetFill.Ready(set, slots)) return null;
        if (CanReady(world, player, s, set, null)) AIStepShort.Mark();
        return $"'{set.Name}'은 준비 중: {GearSetFill.NotReadyText(set, slots)}";
    }
    // the fill would make this set ready, the plan's steps left kept their gear
    internal static bool CanReady(World server, Entity player, string name)
    {
        var s = Sync(server, player); var set = s.Kept ? s.Book.Named(name) : null;
        if (set == null || !CanReady(server, player, s, set, AIPlanner.GearStepsLeft(AIPlanner.GearStepDone))) return false;
        s.NextLook = -99f;   // the fill looks at the next tick, before the step that waits for it
        return true;
    }
    private static bool CanReady(World server, Entity player, State s, GearSet set, List<PlanStep> left)
        => !Fighting && AIInventory.Gate(server, player) == null && GearSetFill.CanReady(Look(server, player, Time.realtimeSinceStartup, s, Wanted(s), left), set);
    // the goal was set: the change is asked for at once, a fight or not
    internal static void Picked(World world, Entity player, AIGoal g)
    {
        if (!PickOnly(g)) return;
        var s = Sync(world, player); var set = s.Book.Named(g.gearSet); if (set == null) return;
        if (Worn(world, player) != set.Preset) Wear(s, world, player, set, "골라 입음");
        s.Rule.Keep(null, null); s.AskedAt = Time.realtimeSinceStartup;
        s.Pick = new GearSetPick { Set = set.Name, Source = g.source ?? "", UntilNext = !AIPlanner.Cur.Plan.HasNext };
    }
    // the words when the body wears it now (null: not yet)
    internal static string PickDone(World world, Entity player, string name)
    {
        var set = Cur?.Book.Named(name);
        return set != null && AIInventory.TryActivePreset(world, player, out int preset) && preset == set.Preset ? $"세팅 '{set.Name}'으로 갈아입음" : null;
    }
    // the change was asked for a moment ago and is not seen yet
    internal static bool PickWaits(AIGoal g)
        => PickOnly(g) && Cur is State s && Time.realtimeSinceStartup - s.AskedAt < AskWaitSeconds && PickDone(s.World, s.Player, g.gearSet) == null;

    // ---- the field put on or took off a piece: what the slots hold now is its choice
    internal static void NoteHand(World world, Entity player, AIGoal g)
    {
        if (g == null || g.kind != GoalKind.Unequip && (g.kind != GoalKind.Equip || g.item == ObjectID.None)) return;
        try
        {
            var s = Sync(world, player); if (!s.Kept) return;
            var set = string.IsNullOrEmpty(g.gearSet) ? s.Book.On(AIInventory.ActivePreset(world, player)) : s.Book.Named(g.gearSet);
            if (set == null) return;
            bool off = g.kind == GoalKind.Unequip, place = !string.IsNullOrEmpty(g.where) && g.where != "null" || off && g.slot >= 0;
            if (!GearSetBook.NoteHand(set, off, g.item.ToString(), x => AIInventory.WantsSlot(g.where, x.Part) && (!off || g.slot < 0 || g.slot == x.Slot), !place, SlotsOf(world, player, set.Preset))) return;
            Changed(s);
            AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} hand {set.Name}: {HandText(set)}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: the field's choice was not noted", e); }
    }
    private static string HandText(GearSet set)
    {
        var l = new List<string>(); foreach (var h in set.Hand) l.Add($"{GearParts.Name(h.Key)} {(h.Value == "" ? "비움" : h.Value)}");
        return l.Count == 0 ? "-" : string.Join(", ", l);
    }

    // ---- the fill
    private static List<GearSlotNow> SlotsOf(World server, Entity player, int preset)
    {
        var l = new List<GearSlotNow>();
        foreach (var x in AIInventory.PresetSlots(server, player, preset))
            if (AIInventory.Read(server, player, x.slot, out var item)) l.Add(new GearSlotNow { Slot = x.slot, Part = x.name, Preset = preset, Thing = item.objectID == ObjectID.None ? null : Thing(item, item.objectID.ToString()) });
        return l;
    }
    private static GearThing Thing(ContainedObjectsBuffer x, string name) => new GearThing { Item = name, Variation = x.variation, Dur = x.amount, Broken = PlayerController.ItemIsBroken(x.objectData) };
    private static readonly GearThing Other = new GearThing { Free = false };   // a bag slot holding something no set wants
    private static Dictionary<ObjectID, string> WantedOf(GearSetBook book)
    {
        var all = new Dictionary<ObjectID, string>();
        foreach (var set in book.Sets) foreach (var part in GearParts.All) if (Enum.TryParse(set.Want(part), out ObjectID id) && id != ObjectID.None) all[id] = set.Want(part);
        return all;
    }
    private static Dictionary<ObjectID, string> Wanted(State s) => s.Wanted ?? (s.Wanted = WantedOf(s.Book));
    // every preset's slots and the main bag; left: the plan's steps whose gear stays in the bag (null: none)
    private static GearFillState Look(World server, Entity player, float now, State s, Dictionary<ObjectID, string> wanted, List<PlanStep> left)
    {
        var f = new GearFillState { Sets = s.Book.Sets, Worn = Worn(server, player) };
        for (int k = 0, n = AIInventory.PresetCount(server, player); k < n; k++) f.Slots.AddRange(SlotsOf(server, player, k));
        foreach (var r in s.SlotRest) if (now < r.Value) f.Rest.Add(r.Key);
        for (int i = AIInventory.MainStart(server, player), end = AIInventory.MainEnd(server, player); i < end; i++)
        {
            if (!AIInventory.Read(server, player, i, out var x)) continue;
            GearThing t = null;
            if (x.objectID != ObjectID.None && wanted.TryGetValue(x.objectID, out string name)) { t = Thing(x, name); t.Free = Free(x, name, i, left); }
            else if (x.objectID != ObjectID.None) t = Other;
            f.Bag.Add(new GearSlotNow { Slot = i, Thing = t });
        }
        return f;
    }
    private static bool Free(ContainedObjectsBuffer x, string name, int slot, List<PlanStep> left)
    {
        var mark = AIPlanner.UnusedMark(x.objectID, x.variation, slot);
        if (mark != null && (mark.Value == global::Judge.Unused || mark.Value == global::Judge.Share)) return false;
        var p = new GearPiece { Item = name, Variation = x.variation, Amount = x.amount, Max = AIGearState.MaxDurability(x), At = GearAt.Bag, Slot = slot };
        return left == null || !GearSetFill.StepKeeps(p, left);
    }

    // the first look at once, before the tick that starts the step waiting for it
    internal static void FillNow(World server, Entity player, float now)
    {
        try { var s = Sync(server, player); if (s.Kept) Fill(server, player, now, s); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: the fill did not begin", e); }
    }
    private static void Fill(World server, Entity player, float now, State s)
    {
        if (s.Out != null || AIGoals.Goal.IsReal || AIBody.Current != null && AIBody.Current.Key != "wait" && !AIBody.TailRunning || Fighting || AIInventory.Gate(server, player) != null || AIMaintenance.Waiting(server, player)) return;
        if (now < s.NextLook && s.LookRev == AIGoals.GoalRevision) return;
        s.NextLook = now + LookSeconds; s.LookRev = AIGoals.GoalRevision;
        var left = AIPlanner.GearStepsLeft(AIPlanner.GearStepDone);
        if (!GearSetFill.Next(Look(server, player, now, s, Wanted(s), left), out var swap)) return;
        // the ledger's marks follow their pieces to the slots they are in now, then it is chosen again
        if (swap.From.Preset < 0 && AIPlanner.UnusedMatch(server, player) != null && !GearSetFill.Next(Look(server, player, now, s, Wanted(s), left), out swap)) return;
        int from = swap.From.Slot, to = swap.To.Slot;
        bool Mine(int slot) => AIInventory.Can(server, player, slot, SlotAct.WearSet) || AIInventory.IsMain(server, player, slot);
        if (!Mine(from) || !Mine(to) || !AIInventory.Read(server, player, from, out var a) || !AIInventory.Read(server, player, to, out var b)) return;
        if (!AICraft.QueueInventoryChange(server, player, Create.Swap(player, player, from, to), out var tick, out string why)) { Failed(server, player, now, s, from, to, a, why); return; }
        var exchange = new InventorySwapProgress(AIInventory.Stamp(a), AIInventory.Stamp(b)); exchange.RequestedOnce();
        s.Out = new Sent { From = from, To = to, WasFrom = a, WasTo = b, Swap = exchange, Tick = tick, At = now };
    }
    // false: the swap out just now failed (none more this tick)
    private static bool Settle(World server, Entity player, float now, State s)
    {
        var o = s.Out; if (o == null) return true;
        bool done = AICraft.UIActionSettled(server, player, o.Tick);
        if (!done && now - o.At < SwapWaitSeconds) return true;
        s.Out = null;
        if (!done || !AIInventory.Read(server, player, o.From, out var a) || !AIInventory.Read(server, player, o.To, out var b) || !o.Swap.Observe(AIInventory.Stamp(a), AIInventory.Stamp(b)))
        { Failed(server, player, now, s, o.From, o.To, o.WasFrom, done ? "두 칸이 바뀌지 않음" : "처리되지 않음"); return false; }
        AIMaintenance.NoteSwap(o.From, o.WasFrom, o.To, o.WasTo);
        AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} fill {AIInventory.SlotName(server, player, o.To)} {o.WasFrom.objectID} <- {AIInventory.SlotName(server, player, o.From)}");
        if (s.Book.Sets.Count == 0) AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} clear left={LeftBehind(server, player)}");
        s.NextLook = -99f;
        return true;
    }
    private static void Failed(World server, Entity player, float now, State s, int from, int to, ContainedObjectsBuffer what, string why)
    {
        s.SlotRest[to] = now + SlotRestSeconds;
        AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} fill failed {AIInventory.SlotName(server, player, to)} {what.objectID} <- {AIInventory.SlotName(server, player, from)}: {why} (that slot rests {SlotRestSeconds:F0}s)");
    }
    private static int LeftBehind(World server, Entity player)
    {
        int n = 0, worn = Worn(server, player);
        for (int k = 0; k < AIInventory.PresetCount(server, player); k++) if (k != worn) n += SlotsOf(server, player, k).FindAll(x => x.Thing != null).Count;
        return n;
    }

    // ---- the idle work: a piece or weapon the sets wait for (MissingOf), out of a chest of the main base (null: none now)
    internal static IdleUnusedPick ChestTake(World server, Entity player, float now)
    {
        try
        {
            var s = Sync(server, player);
            if (!s.Kept || s.Book.Sets.Count == 0 || now < s.ChestAt || !AITestSwitches.ChestSortActive || AIBody.BagEmptySlots(server, player) < 1) return null;
            s.ChestAt = now + ChestLookSeconds;
            var missing = new List<string>();
            foreach (string want in MissingOf(server, player, now, s))
                if (!missing.Contains(want) && !(s.ItemRest.TryGetValue(want, out float until) && now < until)) missing.Add(want);
            if (missing.Count == 0) return null;
            var pieces = AIUnusedGearFacts.Read(server, player, true, out _).LedgerPieces();
            foreach (string item in missing)
            {
                GearPiece best = null;
                foreach (var p in pieces)
                    if (p.At == GearAt.Chest && p.Item == item && p.Usable && (best == null || GearSetFill.Before(p.Variation, p.Amount, p.Slot, best.Variation, best.Amount, best.Slot))) best = p;
                if (best == null) continue;
                s.ItemRest[item] = now + ItemRestSeconds;
                AIPlayerSpikeMod.Log($"GEARSET {AIAgent.Cur.Name} take {item} from {best.Chest} slot {best.Slot}");
                return new IdleUnusedPick { Item = item, From = $"chest:{best.X},{best.Y}", Slot = best.Slot, Variation = best.Variation, Dur = best.Amount, GearKey = best.Key };
            }
            return null;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: the chest take failed (none this look)", e); return null; }
    }

    // TEST ONLY /ai <member> gearset load <name> | show | clear
    internal static void Command(World server, Entity player, string[] parts)
    {
        string sub = parts.Length > 2 ? parts[2] : "", who = AIAgent.Cur.Name;
        if (sub == "load" && parts.Length > 3)
        {
            string path = Path.Combine(Application.persistentDataPath, "AIPlayers", "scripts", Path.GetFileName(parts[3]) + ".json");
            if (!File.Exists(path)) { AIPlayerSpikeMod.Reply($"[시험용] {path} 없음"); return; }
            var why = new List<string>();
            bool took = Apply(server, player, File.ReadAllText(path), why);
            AIPlayerSpikeMod.Log($"GEARSET {who} load {parts[3]} -> {(took ? "taken" : "refused: " + string.Join(" / ", why))}");
            AIPlayerSpikeMod.Reply($"[시험용] {who} 세팅 {(took ? "받음: " + string.Join(", ", Cur.Book.Sets.ConvertAll(x => x.Name)) : "거절: " + string.Join(" / ", why))}");
        }
        else if (sub == "clear")
        {
            Apply(server, player, "{\"sets\":[]}", new List<string>()); int n = LeftBehind(server, player);
            AIPlayerSpikeMod.Log($"GEARSET {who} clear left={n}");
            AIPlayerSpikeMod.Reply($"[시험용] {who} 세팅을 모두 지움. 안 입은 칸에 남은 물건 {n}개");
        }
        else if (sub == "show")
        {
            string text = Show(server, player, Time.realtimeSinceStartup);
            AIPlayerSpikeMod.Log($"GEARSET {who} show " + text.Replace("\n", " |"));
            AIPlayerSpikeMod.Reply(text);
        }
        else AIPlayerSpikeMod.Reply("사용법: /ai <멤버> gearset load <이름> | show | clear");
    }
    private static string Show(World server, Entity player, float now)
    {
        var s = Sync(server, player); var f = Conditions(server, player, now, s); int worn = Worn(server, player);
        var l = new List<string> { $"세팅 {(s.Kept ? s.Book.Sets.Count + "개" : "파일 없음")} · 입은 프리셋 {worn + 1} · Rule={(s.Rule.Rule == "" ? "-" : s.Rule.Rule)} · 고른 세팅={(s.Pick == null ? "-" : $"{s.Pick.Set}({s.Pick.Source}{(s.Pick.UntilNext ? ", 다음까지" : "")})")}" };
        foreach (var set in s.Book.Sets)
        {
            var slots = SlotsOf(server, player, set.Preset); bool ready = GearSetFill.Ready(set, slots);
            l.Add($"{set.Name}{(set.Default ? "(기본)" : "")} 프리셋 {set.Preset + 1} {(ready ? "준비됨" : "준비 중(" + GearSetFill.NotReadyText(set, slots) + ")")} · 조건 {(set.When.Count == 0 ? "-" : set.WhenText() + (set.Met(f) != null ? " (맞음)" : ""))} · hand {HandText(set)}{(set.Weapon == "" ? "" : " · 무기 " + set.Weapon)}");
        }
        for (int k = 0; k < AIInventory.PresetCount(server, player); k++)
            l.Add($"프리셋 {k + 1}: " + string.Join(", ", SlotsOf(server, player, k).ConvertAll(x => $"{x.Part}[{x.Slot}]={(x.Thing == null ? "-" : x.Thing.Item + (x.Thing.Broken ? "(부서짐)" : ""))}")));
        l.Add($"싸움 {(f.Fight ? "켬" : "끔")} 위협 {f.Threats}{(f.Boss ? " 보스" : "")}{(f.Helping ? " 돕기" : "")} · 체력 {f.Hp}/{f.MaxHp} · 하는 일 {(f.Do == "" ? "-" : f.Do)} · 지역 {(f.Area == "" ? "-" : f.Area)}{(f.OnMold ? "+Mold" : "")}");
        return string.Join("\n", l);
    }
}
