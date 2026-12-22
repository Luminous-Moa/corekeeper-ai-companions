// AICook.Share — the base's cooking pots are shared facilities (what is one's own is only the bag and what is worn).
// Every pot a member sees is remembered and used, whoever placed it. A member that puts ingredients in keeps a put record on its
// own memory of that pot; the pot judgement (Core/AIPotUse.cs) reads what the pot holds and every member's record:
//   - another member's dish (or one nobody known put in) cooking: different recipe avoided; same ingredient pair may co-cook
//     via put (joint Mine for active-batch members); finished (inputs empty): anyone takes it
//   - a pot this step needs holding another dish in the output, or one input left with nobody sending: emptied first (clearout),
//     what comes out goes to the bag when this member will use it, else to a shared chest (owed, deposited when the step ends)
//   - what I put no longer in the pot: my cook step ends saying who took it — another member into its bag (not in a chest), into a
//     shared chest (or soon: take where=base), or nobody known (maybe the host; take where=base)
//   - the board: pots go up from this memory (seen ones only); a pot in a shared base only the board knows is remembered, its
//     state unknown, until seen; one seen gone is marked gone on the board
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AICook
{
    internal static Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();   // ms; the offline tests set it
    private static long NowMs => Clock();

    // ------------------------------------------------------------------ known pots

    internal static PotMem KnownPotAt(int2 tile, ObjectID id) =>
        S.pots.TryGetValue(tile, out var memory) && memory.MatchesId(id) ? memory : null;

    public static PotMem Known(PotView v) => v == null ? null : KnownPotAt(v.tile, v.id);

    public static bool IsKnownPot(World server, Entity e)
    {
        var em = server.EntityManager;
        if (!IsPot(server, e) || !em.HasComponent<Unity.Transforms.LocalTransform>(e)) return false;
        var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
        // Only a remembered tile needs an object ID. A partial entity elsewhere has no bearing on the memory.
        return S.pots.TryGetValue(t, out var memory) && memory.MatchesId(em.GetComponentData<ObjectDataCD>(e).objectID);
    }
    public static List<PotMem> KnownPots()
    {
        var res = new List<PotMem>();
        foreach (var m in S.pots.Values)
            if (!AIShare.IsBaseGone(BoardKey(m), m.seenUnix)) res.Add(m);
        return res;
    }

    private static bool MatchesKnown(PotView pot, string where) =>
        Known(pot) != null && (string.IsNullOrEmpty(where) || PotKey(pot) == where);

    private static List<PotView> KnownPotsInView(World server, Entity player, string where = null)
    {
        var pots = PotsInView(server, player);
        pots.RemoveAll(v => !MatchesKnown(v, where));
        return pots;
    }

    private static PotView FirstKnownPotInView(World server, Entity player, string where = null) =>
        PotsInView(server, player).Find(v => MatchesKnown(v, where));

    // in a shared base (a pot farther out is used while in view, but never counted as 'a pot is known' nor walked to)
    private static bool InBase(PotMem m) => AIShare.InSharedBase(m.tile.x, m.tile.y);

    // a pot known in a shared base: no pot is made or placed
    internal static bool KnowsAnyPot()
    {
        foreach (var m in S.pots.Values) if (InBase(m) && !AIShare.IsBaseGone(BoardKey(m), m.seenUnix)) return true;
        return false;
    }

    // ------------------------------------------------------------------ the judgement

    internal static PotState PotStateOf(PotView v) => new PotState
    {
        InA = (int)v.inA, VarA = v.inVarA, NA = v.nA, InB = (int)v.inB, VarB = v.inVarB, NB = v.nB, OutId = (int)v.outId, OutVar = v.outVar, OutN = v.outN,
    };

    // the put records on this pot: mine, and those of the other members in the same world (read without making their slots)
    internal static List<PotRecord> RecordsAt(int2 tile, ObjectID id)
    {
        var res = new List<PotRecord>();
        var mine = KnownPotAt(tile, id)?.rec;
        if (mine != null) res.Add(mine);
        var me = AIAgent.Cur; string world = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(world)) return res;
        foreach (var a in AIAgent.All)
        {
            if (a == me || AIMemory.WorldOfPeek(a) != world) continue;
            var s = a.Peek<State>(AISlot.Cook);
            if (s != null && s.pots.TryGetValue(tile, out var m) && m.MatchesId(id) && m.rec != null) res.Add(m.rec);
        }
        return res;
    }

    internal static bool OtherPuttingAt(int2 tile, ObjectID id)
    {
        var recs = RecordsAt(tile, id);
        string me = AIAgent.Cur.Name;
        long now = NowMs;
        for (int i = 0; i < recs.Count; i++)
            if (recs[i] != null && recs[i].Member != me && recs[i].Putting && AIPotUse.Live(recs[i], now))
                return true;
        return false;
    }

    internal static PotUse UseOf(PotView v) => AIPotUse.Decide(PotStateOf(v), AIAgent.Cur.Name, RecordsAt(v.tile, v.id), NowMs);
    internal static bool Allows(PotView v, string mode) => AIPotUse.Allows(UseOf(v), mode);
    internal static bool OutputMine(PotView v) => AIPotUse.OutputMine(AIAgent.Cur.Name, PotStateOf(v), RecordsAt(v.tile, v.id), NowMs);
    internal static bool HasOtherOutputOwner(PotView v) => AIPotUse.HasOtherOutputOwner(AIAgent.Cur.Name, PotStateOf(v), RecordsAt(v.tile, v.id), NowMs);
    private static string AvoidText(PotView v) { var u = UseOf(v); return u.Kind == PotUseKind.Avoid ? " — 피함: " + u.Why : ""; }
    // /ai cook: the judgement in a word
    private static string UseWord(PotView v)
    {
        var u = UseOf(v);
        return u.Kind == PotUseKind.Mine ? "Mine" : u.Kind == PotUseKind.Use ? "Use" : u.Cooking ? (u.By == "" ? "모름 요리 중" : u.By + " 요리 중") : u.Putting ? u.By + " 넣는 중" : "멈춤";
    }
    // the pots whose output is my dish first (the rest in their order)
    private static List<PotView> MineFirst(List<PotView> pots)
    {
        var res = pots.FindAll(OutputMine);
        foreach (var v in pots) if (!res.Contains(v)) res.Add(v);
        return res;
    }

    // hunger below AIFood.EatBelow, or no food that fills hunger in the bag (no observation at hand: the player's hunger read)
    private static bool NeedsFood(World w, Entity p, AIObservation o)
    {
        int hunger = o != null ? o.hunger : w.EntityManager.HasComponent<HungerCD>(p) ? w.EntityManager.GetComponentData<HungerCD>(p).hunger : -1;
        return hunger >= 0 && hunger < AIFood.EatBelow || AIFood.InBag(w, p).Count == 0;
    }

    // a valid ingredient pair in the bag
    private static bool HasPair(World w, Entity p)
    {
        var ingredients = Ingredients(w, p);
        for (int i = 0; i < ingredients.Count; i++)
            for (int j = i; j < ingredients.Count; j++)
                if ((i != j || ingredients[i].item.amount >= 2) && Predict(w, ingredients[i].item.objectID, ingredients[j].item.objectID) != null) return true;
        return false;
    }

    // ------------------------------------------------------------------ clearout: emptying a pot this step needs

    // The clearout of a pot a put cannot use now: another dish in the output of an empty pot (Use / Mine), or the input a stalled
    // pot still holds (one input left, nobody sending). Only with a pair in the bag to put in after. What comes out: my own dish
    // or an ingredient of the pair this step puts → the bag; anything else → a shared chest.
    private static AICandidate ClearoutRow(World w, Entity p, AIObservation o, string currentKey, PotView pot, LifeSelection goal, bool checkWalk = true)
    {
        if (!HasPair(w, p)) return null;
        var use = UseOf(pot);
        string item = null; bool keep = false;
        if (use.Kind != PotUseKind.Avoid && pot.Empty && pot.outN > 0) { item = "out"; keep = OutputMine(pot); }
        else if (use.Kind == PotUseKind.Avoid && use.Stalled)
        {
            int slot = pot.nA > 0 ? 0 : 1;
            ObjectID id = slot == 0 ? pot.inA : pot.inB; int variation = slot == 0 ? pot.inVarA : pot.inVarB;
            item = "slot" + slot;
            var best = BestPair(w, p);
            bool named = !string.IsNullOrEmpty(goal?.Item) && IngredientMatches(goal.Item, id, variation) || !string.IsNullOrEmpty(goal?.Second) && IngredientMatches(goal.Second, id, variation);
            keep = named || best != null && (best.a == id || best.b == id);
        }
        if (item == null) return null;
        // the goal revision of now: the execution check (AILife.ExecuteStale) refuses a choice made under another goal; no Bind (it would
        // give a mode outside the goal a count of 1)
        var q = new LifeSelection { Branch = "cook", Mode = "clearout", Item = item, Second = keep ? "keep" : "", Where = PotKey(pot), GoalRevision = AIGoals.GoalRevision };
        return ExactCandidateCore(w, p, o, currentKey, q, checkWalk);
    }

    // ------------------------------------------------------------------ put records

    private static void ClearPutBase(PotMem m)
    {
        m.prevRec = null;
        m.putHasBase = false;
        m.putBaseNA = 0;
        m.putBaseNB = 0;
        m.putBaseOutN = 0;
    }

    // CookSkill, right before the first ingredient goes: what this member is putting in (Putting until confirmed)
    internal static void NotePutting(Selection x)
    {
        var m = KnownPotAt(x.Tile, x.PotId); if (m == null) return;
        long now = NowMs;
        m.prevRec = m.rec != null && !m.rec.Putting ? m.rec : null;
        m.putHasBase = x.InputA.objectID != ObjectID.None || x.InputB.objectID != ObjectID.None;
        m.putBaseNA = x.InputA.objectID != ObjectID.None ? x.InputA.amount : 0;
        m.putBaseNB = x.InputB.objectID != ObjectID.None ? x.InputB.amount : 0;
        m.putBaseOutN = x.BeforeOutput.objectID == x.Output && x.BeforeOutput.variation == x.OutputVariation ? x.BeforeOutput.amount : 0;
        long batchStart;
        if (!m.putHasBase && m.putBaseOutN <= 0)
        {
            batchStart = now;
        }
        else
        {
            var curSt = new PotState
            {
                InA = (int)x.InputA.objectID, VarA = x.InputA.variation, NA = m.putBaseNA,
                InB = (int)x.InputB.objectID, VarB = x.InputB.variation, NB = m.putBaseNB,
                OutId = (int)x.BeforeOutput.objectID, OutVar = x.BeforeOutput.variation, OutN = x.BeforeOutput.objectID != ObjectID.None ? x.BeforeOutput.amount : 0,
            };
            batchStart = AIPotUse.ActiveBatchStart(RecordsAt(x.Tile, x.PotId), curSt, now);
            if (batchStart <= 0 && m.prevRec != null && m.prevRec.BatchStartMs > 0) batchStart = m.prevRec.BatchStartMs;
        }
        var r = new PotRecord
        {
            Member = AIAgent.Cur.Name,
            Dish = (int)x.Output,
            DishVar = x.OutputVariation,
            AtMs = now,
            Putting = true,
            BatchStartMs = batchStart,
        };
        if (x.Mode == "put") { r.InA = (int)x.A; r.VarA = x.VarA; r.InB = (int)x.B; r.VarB = x.VarB; }
        else
        {
            bool first = x.TargetSlot == 0;
            r.InA = first ? (int)x.A : (int)x.InputA.objectID; r.VarA = first ? x.VarA : x.InputA.variation;
            r.InB = first ? (int)x.InputB.objectID : (int)x.A; r.VarB = first ? x.InputB.variation : x.VarA;
        }
        m.rec = r; S.lost.Remove(PotKey(m));
        AIPlayerSpikeMod.Log($"COOK: {r.Member} putting into pot ({m.tile.x},{m.tile.y}): {(ObjectID)r.InA}+{(ObjectID)r.InB} → {(ObjectID)r.Dish}");
    }

    // the put was confirmed: a plain record (saved)
    internal static void NoteInserted(Selection x)
    {
        var m = KnownPotAt(x.Tile, x.PotId);
        if (m?.rec == null || !m.rec.Putting) return;
        m.rec.Putting = false; ClearPutBase(m); AIMemory.MarkDirty();
    }

    // Every other end of a put / fill (a failed send or confirm, the skill cancelled): if this attempt moved items in, keep a plain
    // record; otherwise restore any previous plain record (or clear for a new co-cooker).
    internal static void SettlePutting(World w, Selection x, bool confirmedAdded = false)
    {
        var m = KnownPotAt(x.Tile, x.PotId);
        if (m?.rec == null || !m.rec.Putting) return;
        PotView v = null;
        try { if (w != null && w.EntityManager.Exists(x.Pot)) v = Read(w, x.Pot, default); } catch { v = null; }
        Settle(m, v, confirmedAdded);
    }
    private static void Settle(PotMem m, PotView v, bool confirmedAdded = false)
    {
        bool added;
        if (!m.putHasBase)
        {
            added = confirmedAdded || (v != null && (v.nA > 0 && (int)v.inA == m.rec.InA && v.inVarA == m.rec.VarA || v.nB > 0 && (int)v.inB == m.rec.InB && v.inVarB == m.rec.VarB));
        }
        else
        {
            int produced = v != null && (int)v.outId == m.rec.Dish && v.outVar == m.rec.DishVar ? math.max(0, v.outN - m.putBaseOutN) : 0;
            int curA = v != null && (int)v.inA == m.rec.InA && v.inVarA == m.rec.VarA ? v.nA : 0;
            int curB = v != null && (int)v.inB == m.rec.InB && v.inVarB == m.rec.VarB ? v.nB : 0;
            int cookedForA = math.max(produced, math.max(0, m.putBaseNB - curB));
            int cookedForB = math.max(produced, math.max(0, m.putBaseNA - curA));
            bool grew = (curA - m.putBaseNA + cookedForA) > 0 || (curB - m.putBaseNB + cookedForB) > 0;
            added = confirmedAdded || grew;
        }
        AIPlayerSpikeMod.Log($"COOK: {m.rec.Member}'s put into pot ({m.tile.x},{m.tile.y}) ended unconfirmed — {(added ? "its ingredients left in: a plain record" : m.prevRec != null ? "nothing went in: restored prior record" : "nothing went in: no record")}");
        if (added) m.rec.Putting = false; else m.rec = m.prevRec;
        ClearPutBase(m);
        AIMemory.MarkDirty();
    }

    // Observe: a Putting past its limit is settled; what I put no longer in the pot (taken out by someone else) → the record goes and
    // its words wait for my cook step: the dish when the last look had it cooking or out (or nothing was seen yet), the ingredient a
    // half-put pot held otherwise. Not while my own cook skill works this pot (its confirm settles the record).
    private static void SeeRecord(PotMem m, PotView v, PotState before, bool beforeKnown)
    {
        if (m.rec == null) return;
        if (AIBody.Current is CookSkill cs && cs.Status == SkillStatus.Running && cs.OnPot(m.tile)) return;
        if (m.rec.Putting) { if (!AIPotUse.Live(m.rec, NowMs)) Settle(m, v, false); return; }
        if (!AIPotUse.MineGone(m.rec, PotStateOf(v), RecordsAt(m.tile, m.id), NowMs)) return;
        bool dish = !beforeKnown || before.Cooking || before.InputsEmpty || before.OutN > 0 && before.OutId == m.rec.Dish && before.OutVar == m.rec.DishVar;
        ObjectID item = dish ? (ObjectID)m.rec.Dish : before.NA > 0 ? (ObjectID)before.InA : (ObjectID)before.InB;
        int variation = dish ? m.rec.DishVar : before.NA > 0 ? before.VarA : before.VarB;
        var by = TakenBy(PotKey(m), item, variation, m.rec.AtMs);
        S.lost[PotKey(m)] = new Lost { Item = item, Variation = variation, Unix = NowMs / 1000, PutMs = m.rec.AtMs, By = by?.By ?? "", Bag = by != null && !by.Owed };
        AIPlayerSpikeMod.Log($"COOK: my {item} is no longer in pot ({m.tile.x},{m.tile.y}) ({v.Text}); {(by == null ? "taken by someone not known (the host?), maybe into a chest" : by.Owed ? by.By + " took it out into a shared chest" : by.By + " took it into its bag")}");
        m.rec = null; ClearPutBase(m); AIMemory.MarkDirty();
    }

    // what I put that is no longer in a pot, and who took it (By "" not known)
    internal sealed class Lost { public ObjectID Item; public int Variation; public long Unix, PutMs; public string By = ""; public bool Bag; }
    // what this member took out of a pot that was not its own dish (another's or nobody known's output, a stalled input): to its bag,
    // or owed to a shared chest
    internal sealed class Taken { public string Pot = "", By = ""; public ObjectID Item; public int Variation, N; public long AtMs; public bool Owed; }

    // The other member who took this item out of this pot after my put (the latest one; kept LostKeepSeconds), null: no member did.
    private static Taken TakenBy(string pot, ObjectID item, int variation, long putMs)
    {
        Taken best = null; long now = NowMs; var me = AIAgent.Cur; string world = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(world)) return null;
        foreach (var a in AIAgent.All)
        {
            if (a == me || AIMemory.WorldOfPeek(a) != world) continue;
            var s = a.Peek<State>(AISlot.Cook);
            if (s == null) continue;
            foreach (var t in s.taken)
                if (t.Pot == pot && t.Item == item && t.Variation == variation && t.AtMs >= putMs && now - t.AtMs <= LostKeepSeconds * 1000 && (best == null || t.AtMs > best.AtMs)) best = t;
        }
        return best;
    }

    // a take / clear of mine was confirmed: my record goes once nothing of it is left in the pot; a clearout's items not kept for use
    // are owed (a take moves only the step's request, all kept)
    internal static void NoteReceived(World w, Selection x, int received, PotView after)
    {
        var m = KnownPotAt(x.Tile, x.PotId);
        if (m?.rec != null && !m.rec.Putting && (after == null || AIPotUse.MineGone(m.rec, PotStateOf(after), RecordsAt(x.Tile, x.PotId), NowMs)))
        {
            m.rec = null; ClearPutBase(m); S.lost.Remove(PotKey(m)); AIMemory.MarkDirty();
        }
        int owed = x.Clearout && !x.Keep ? received : 0;
        if ((x.FromOther || x.HasOtherOwner) && received > 0)
        {
            long now = NowMs;
            S.taken.RemoveAll(t => now - t.AtMs > LostKeepSeconds * 1000);
            S.taken.Add(new Taken { Pot = x.Where, By = AIAgent.Cur.Name, Item = x.Output, Variation = x.OutputVariation, N = received, AtMs = now, Owed = owed > 0 });
        }
        if (owed <= 0) return;
        try { AIShare.NoteOwed(x.Output.ToString(), owed, x.Where, null, x.Clearout); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("cook: owed note failed", e); }
        if (S.stepOwedRev != AIGoals.GoalRevision) { S.stepOwed.Clear(); S.stepOwedRev = AIGoals.GoalRevision; }
        S.stepOwed.Add((x.Output.ToString(), owed)); S.stepOwedAt = x.Where;
    }

    // the cook step ended well: what it took out for nobody here goes to a shared chest right after (one mark for the step)
    internal static void MarkStepOwedNow()
    {
        var s = S;
        if (s.stepOwed.Count > 0 && s.stepOwedRev == AIGoals.GoalRevision)
        {
            try { AIShare.MarkStepOwed(new List<(string item, int n)>(s.stepOwed), s.stepOwedAt); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("cook: step owed mark failed", e); }
        }
        s.stepOwed.Clear();
    }

    // how long the words of what was taken out of a pot wait for a cook step (as long as a shared share waits for its owner)
    public const long LostKeepSeconds = 600;

    // The words when what I put was taken out of a pot (where: that pot only; item: a take's item only), newest first; none: false.
    // toBag: another member took it into its bag (not in a chest: no chest take is offered)
    internal static bool LostNote(string where, string item, out string text, out bool toBag)
    {
        text = ""; toBag = false;
        long now = NowMs / 1000;
        foreach (var k in new List<string>(S.lost.Keys)) if (now - S.lost[k].Unix > LostKeepSeconds) S.lost.Remove(k);
        string key = null; Lost best = null;
        foreach (var kv in S.lost)
            if ((string.IsNullOrEmpty(where) || kv.Key == where) && (string.IsNullOrEmpty(item) || IngredientMatches(item, kv.Value.Item, kv.Value.Variation)) && (best == null || kv.Value.Unix > best.Unix)) { key = kv.Key; best = kv.Value; }
        if (best == null) return false;
        if (best.By == "")
        {   // the taker's confirm can come after my look: read the others again
            var by = TakenBy(key, best.Item, best.Variation, best.PutMs);
            if (by != null) { best.By = by.By; best.Bag = !by.Owed; }
        }
        string gone = $"내가 넣은 {best.Item}가 솥 {key}에 없음";
        toBag = best.Bag;
        text = best.Bag ? $"{best.By}가 꺼내 가방에 가져감 — {gone}(공용 상자에는 없음)"
            : best.By != "" ? $"{best.By}가 꺼내 공용 상자에 맡김(곧 넣음) — {gone}. 기지 상자에서 찾으려면 take where=base item={best.Item}"
            : $"누가 꺼냄(호스트일 수 있음), 상자에 있을 수 있음 — {gone}. 기지 상자에서 찾으려면 take where=base item={best.Item}";
        return true;
    }
    // the step ended with those words: said once
    internal static void LostSaid() => S.lost.Clear();

    // ------------------------------------------------------------------ the board

    private static string BoardKey(PotMem m) => $"station:{m.id}@{m.tile.x},{m.tile.y}";

    // the pots this member saw itself, with their last look (AIShare.UploadMemory); a pot only the board told of is not sent back
    internal static List<BoardStation> BoardPots(string me)
    {
        var res = new List<BoardStation>();
        foreach (var m in S.pots.Values)
        {
            if (m.heard) continue;
            res.Add(new BoardStation { Key = BoardKey(m), Kind = m.id.ToString(), X = m.tile.x, Y = m.tile.y, SeenBy = me, SeenMs = m.seenUnix * 1000, Pot = true,
                StateKnown = m.last != "", StateMs = m.seenUnix * 1000, Cooking = m.cooking, OutputItem = m.seen.OutN > 0 ? ((ObjectID)m.seen.OutId).ToString() : "", OutputN = m.outN, InputN = m.seen.NA + m.seen.NB });
        }
        return res;
    }

    // H1: a pot in a shared base only the board knows is remembered, its state unknown (a gone mark keeps it off the board)
    private static void HearBoardPots(State s)
    {
        try
        {
            var gone = new List<int2>();
            foreach (var kv in s.pots)
                if (AIShare.IsBaseGone(BoardKey(kv.Value), kv.Value.seenUnix)) gone.Add(kv.Key);
            foreach (var t in gone) { s.pots.Remove(t); AIMemory.MarkDirty(); }
            foreach (var b in AIShare.Board.Stations.Values)
            {
                if (!b.Pot || !AIShare.InSharedBase(b.X, b.Y)) continue;
                var t = new int2(b.X, b.Y);
                if (s.pots.ContainsKey(t) || !Enum.TryParse(b.Kind, out ObjectID id)) continue;
                s.pots[t] = new PotMem { id = id, tile = t, seenUnix = b.SeenMs / 1000, heard = true };
                AIMemory.MarkDirty();
                AIPlayerSpikeMod.Log($"COOK: pot {id} at ({t.x},{t.y}) known from the board ({(string.IsNullOrEmpty(b.SeenBy) ? "base sync" : b.SeenBy)}); state unknown until seen");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("cook: board pots read failed", e); }
    }

    // a pot seen gone: marked gone on the board (not heard back from another member's copy)
    private static void NoteBoardGone(PotMem m)
    {
        try { AIShare.NoteGone(BoardKey(m)); } catch (Exception e) { AIPlayerSpikeMod.LogError("cook: board gone mark failed", e); }
    }
}
