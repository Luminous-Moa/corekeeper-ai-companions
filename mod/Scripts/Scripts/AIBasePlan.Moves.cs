using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

public static partial class AIBasePlan
{
    // ------------------------------------------------------------------ ②단계 N8 the moves' record, for AIBaseTidyRun · AIPlace · the filters

    // review-D 확인7: the move records read once a frame (the hook of every member, the filters and the skill ask many times a frame);
    // dropped at every save (a new record put in)
    static int _mrFrame = -1; static BasePlanRecord _mrHere, _mrAny;
    static void MoveRecords()
    {
        if (_mrFrame == Time.frameCount) return;
        _mrFrame = Time.frameCount; _mrHere = null; _mrAny = null;
        if (!CurrentWorldLoaded) return;
        _mrAny = _set.Find(Main);
        if (_mrAny == null || !On) return;
        var l = LookNow();
        if (_mrAny.AtPoint(l.X, l.Y)) _mrHere = _mrAny;
    }
    /// <summary>The main base's record of this base point (null: none, not read, another point, baseplan.off) — new moves are taken from it.</summary>
    internal static BasePlanRecord MoveRecord() { MoveRecords(); return _mrHere; }
    /// <summary>review-D 꼭3: the main base's record whatever its base point or baseplan.off (while its state is kept: OffRestoring) — a move
    /// struck or carried goes on from it to put the object back on its own tile.</summary>
    internal static BasePlanRecord MoveRecordAny() { MoveRecords(); return _mrAny; }
    internal static BasePlanMove MoveById(string id) => MoveRecordAny()?.Moves.Find(m => m.Id == id);
    static bool Joined(string name) { foreach (var a in AIAgent.All) if (a.Name == name) return AIPlayerSpikeMod.IsJoined(a); return false; }
    /// <summary>review-D 확인8: no write of base-plan.json going on or waiting (the last change is in the file).</summary>
    internal static bool SaveSettled => Writes.Settled;
    /// <summary>review-D 확인6: a move of item struck or carried by a member in the base now — another placing of item waits (no second one).</summary>
    public static bool MovingNow(string item, string except)
    {
        try { var rec = MoveRecordAny(); return rec != null && rec.Moves.Exists(m => m.Item == item && AIBasePlanMove.Going(m) && m.Phase != "check" && m.Phase != "walk" && m.Phase != "seek" && (m.Carrier != "" ? m.Carrier : m.Worker) != except); }
        catch { return false; }
    }
    /// <summary>A move's step changed: logged and the record saved now (4.6: the file says where it is — a restart goes on from it).</summary>
    // 기지 설계 3판 검수 중요 1: a move's change may free a design slot (its old tile, a for_move mark) — the deferrals with a slot now end
    internal static void MoveChanged(string what) { Log(what); AIBasePlanPlace.SlotFreed(); if (_set != null) Save(null); }

    /// <summary>4.5: PlaceSkill's confirm of item at tile is a person's object being moved here (or put back) — its records written as a
    /// person's (not this member's). The switches and the record as they are now.</summary>
    public static bool MovedOrigin(Unity.Mathematics.int2 tile, ObjectID item)
    {
        try { return AIBasePlanMove.MovedOrigin(MoveRecordAny(), tile.x, tile.y, item.ToString()); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: moved-origin read failed (as before)", e); return false; }
    }

    /// <summary>PlaceSkill's confirm of item at tile is a base design move's placing (its target or its own tile), whoever's the object is.</summary>
    internal static bool PlacedByMove(Unity.Mathematics.int2 tile, ObjectID item) => AIBasePlanMove.PlacedByMove(MoveRecordAny(), tile.x, tile.y, item.ToString());

    /// <summary>4.6: how many of item the member carries for a move (struck or carried, not placed yet) — left out of its deposits, tidy and
    /// other placing (the bag rules unchanged: the lists that make steps leave it out).</summary>
    // Plus what this member's open repair / reinforce goal is about to spend of item (AIMaintenance.RepairKeep, 0 for any other item) — every tidy path
    // reads this count as 'not tidied' (T1 · T2 · T3 · ⑥ and the share deposit), so the fetched materials stay for the request
    public static int Carried(string member, string item) => CarriedForMove(member, item) + AIMaintenance.RepairKeep(member, item);
    static int CarriedForMove(string member, string item)
    {
        try
        {
            var rec = MoveRecordAny();
            if (rec == null) { int k = 0; foreach (var h in _offHeld) if (h.member == member && h.item == item) k++; return k; }   // review-CD2 확인5: baseplan.off dropped the state
            if (string.IsNullOrEmpty(member)) return 0;
            int n = 0;
            foreach (var m in rec.Moves) if (m.Item == item && AIBasePlanMove.Held(m) && (m.Carrier == member || m.Carrier == "" && m.Worker == member) && m.Phase != "check" && m.Phase != "walk" && m.Phase != "seek") n++;
            return n;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: carried read failed (none)", e); return 0; }
    }

    /// <summary>4.6: a dropped item of a move being looked for (its object struck, near its tile) — other members leave it to the search.</summary>
    public static bool MoveDropAt(Unity.Mathematics.int2 t, ObjectID item)
    {
        try
        {
            var rec = MoveRecordAny(); if (rec == null) return false;
            foreach (var m in rec.Moves)
                if (m.Item == item.ToString() && AIBasePlanMove.Going(m) && (m.Phase == "break" || m.Phase == "collect" || m.Phase == "search" || m.Phase == "seek" || m.Phase == "restore" && m.State == BasePlanMove.Doing) && Math.Abs(t.x - m.EntX) <= 4 && Math.Abs(t.y - m.EntY) <= 4) return true;
            return false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move drop read failed (none)", e); return false; }
    }

    // ------------------------------------------------------------------ ②단계 N7 묻기 (3.3 · 3.3-2)

    public const string MoveHelp = "/ai <멤버> base 옮기기 [목록|번호|취소|다시]";
    static bool _moveWasOn = true;

    static void EndMovesForPlanOff(BasePlanRecord rec, string reason)
    {
        if (rec == null) return;
        var ids = AIBasePlanMove.SwitchOff(rec, UnixSec);
        foreach (var id in ids) Log($"move {id} ended or put back ({reason})");
        if (ids.Count > 0) Save(null);
    }

    // the frame (Frame, after the look; the switch on): the move switch turned off → the moves ended (open dropped, carried put back) and
    // the questions closed (5.1); a question a day old or its member gone → closed (3.3); a question opened when it may (CanOpen: one a
    // base with the base area's, the host in the game — then it counts as shown, 고침 4)
    static void MoveAskTick(World server, BasePlanRecord rec)
    {
        if (rec == null) return;
        long unix = UnixSec; bool moveOn = MoveOn, changed = false;
        if (_moveWasOn && !moveOn) { foreach (var id in AIBasePlanMove.SwitchOff(rec, unix)) Log($"move {id} ended or put back (baseplan-move.off)"); changed = true; }
        _moveWasOn = moveOn;
        // review-C 확인3 · review-D 꼭2: a move paused 30 min is cancelled (its target mark let go)
        foreach (var m in rec.Moves) if (AIBasePlanMove.PauseIfLong(rec, m, unix)) { Log($"move {m.Id} paused 30 min → cancelled ({m.Fail})"); changed = true; }
        foreach (var q in AIBasePlanAsk.Expire(rec, unix, id => { var a = AIAgent.ById(id); return a != null && AIPlayerSpikeMod.IsJoined(a); }))
        { Log($"ask closed {q.Id} {q.Why}"); changed = true; }
        bool hostIn = false;
        try { hostIn = server != null && server.IsCreated && AIBody.HostEntity(server) != Entity.Null; } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: host read failed (not asked)", e); }
        string why = AIBasePlanAsk.CanOpen(rec, moveOn, hostIn, AIBaseArea.AskOpen(rec.BaseId));
        if (why == "")
        {
            AIAgent who = null;
            foreach (var x in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(x)) { who = x; break; }
            if (who == null) { if (changed) Save(null); return; }
            var q = AIBasePlanAsk.Open(rec, who.Id, unix, true);
            if (q != null)
            {
                bool core = false;   // the words from the base point (기지 지점)
                Log($"ask open {q.Id} kind=move [{string.Join(",", q.Moves)}] by {who.Name}");
                foreach (var line in AIBasePlanAsk.Lines(rec, q, who.Name, rec.BaseX, rec.BaseY, core)) AIPlanner.SayFor(who, line);
                changed = true;
            }
        }
        else if (why == "basearea q open" && rec.Moves.Exists(m => m.State == BasePlanMove.Planned && m.Owner == BasePlanMove.OwnerUnknown)) { if (_deferSaid.Add(rec.BaseId)) Log("ask deferred (basearea q open)"); }
        if (changed) Save(null);
    }
    static readonly HashSet<string> _deferSaid = new HashSet<string>(StringComparer.Ordinal);

    // 확인2 · 꼭 N1: AIBaseArea.BeforeAreaAsk — the base area question opens next: this base's open move question yields (not asked, 고침 4)
    static void YieldAsks(string baseId)
    {
        try
        {
            var rec = _set?.Find(baseId ?? Main);
            if (rec == null) return;
            var closed = AIBasePlanAsk.Yield(rec, UnixSec);
            if (closed.Count == 0) return;
            foreach (var q in closed)
            {
                Log($"ask yield {q.Id} (area ask)");
                var who = AIAgent.ById(q.By);
                if (who != null && AIPlayerSpikeMod.IsJoined(who)) AIPlanner.SayFor(who, AIBasePlanAsk.YieldLine);
            }
            Save(null);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move question yield failed", e); }
    }

    /// <summary>
    /// 3.3 (AIPlayerSpikeMod.TryHandleMention, after the base area's; in that member's scope): a host's @line while the base has a move
    /// question open — review-C 확인10 (HEAD): whichever member the line names, it is the answer to that question, said back by the member
    /// who asked. An answer, a question to confirm, a mixed line, a 'which number?', an ask-back are handled here (null: not handed on);
    /// anything else goes on as it is. Outside a question: '(물건) 옮겨도 돼' releases that one host's object (3.3-2, review-C 확인7). @모두
    /// lines are not answers. The switches off: the text as it is.
    /// </summary>
    public static string HostSaid(World server, Entity player, AIAgent a, string text, bool all = false)
    {
        if (all || a == null || text == null || !On || !MoveOn || _set == null || _world == null) return text;
        var rec = _set.Find(Main);
        if (rec == null) return text;
        if (_heardText == text && _heardFrame == Time.frameCount) return null;   // one line to two members: taken once
        long unix = UnixSec;
        var q = rec.Asks.Find(x => x.State == BasePlanMoveAsk.Open);
        if (q == null)
        {
            var row = AIBasePlanAsk.ReleaseOf(text, rec);
            if (row == null) return text;
            int n = AIBasePlanMove.Release(rec, row.Item, unix, row.X, row.Y);
            Log($"heard release {row.Item} ({row.X},{row.Y}) '{text}' ({n})");
            AIPlanner.SayFor(a, $"알겠어요 — 그 {AIBasePlanAsk.NameWith(row.Item, "는")} 다음 설계 때 묻지 않고 옮길게요.");
            Save(null);
            _heardText = text; _heardFrame = Time.frameCount;
            return null;
        }
        return Heard(rec, q, text, unix, true);
    }

    /// <summary>review-C 확인10 (HEAD): a host line naming no member (AIPlayerSpikeMod.TryHandleMention, world chat) while the base has a move
    /// question open — taken as its answer when it is one (a number with yes / no, a question to confirm, a mixed line); nothing else of it
    /// (no 'which number?' for a line said to nobody). The switches off, no question: nothing.</summary>
    public static void HostLine(string text)
    {
        try
        {
            if (text == null || !On || !MoveOn || _set == null || _world == null || _world != AIPlayerSpikeMod.WorldId) return;
            var rec = _set.Find(Main);
            var q = rec?.Asks.Find(x => x.State == BasePlanMoveAsk.Open);
            if (q == null) return;
            Heard(rec, q, text, UnixSec, false);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: host line (no member named) failed", e); }
    }
    static string _heardText; static int _heardFrame = -1;

    // the line read against the open question q; said back by its asking member (else the first member in the world). named: the line
    // named a member (a 'which number?' and an ask-back only then)
    static string Heard(BasePlanRecord rec, BasePlanMoveAsk q, string text, long unix, bool named)
    {
        var asker = AIAgent.ById(q.By);
        if (asker == null || !AIPlayerSpikeMod.IsJoined(asker)) foreach (var x in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(x)) { asker = x; break; }
        void Say(string line) { if (asker != null) AIPlanner.SayFor(asker, line); }
        var h = AIBasePlanAsk.Classify(text, q, rec.Moves);
        switch (h.Kind)
        {
            case MoveHeardKind.Answer:
            {
                var done = AIBasePlanAsk.Apply(rec, q, h, unix);
                Log($"heard {q.Id} {string.Join(" ", done.ConvertAll(id => id + (h.Verdicts.TryGetValue(id, out bool y) && y ? ":yes" : ":no")))}{(h.Only ? " (only)" : "")}{(named ? "" : " (no member named)")} '{text}'");
                Say(AIBasePlanAsk.Received(q, h, rec, done));
                Save(null);
                _heardText = text; _heardFrame = Time.frameCount;
                return null;
            }
            case MoveHeardKind.Question:
                Log($"heard {q.Id} question-mark '{text}' → confirm");
                if (AIBasePlanAsk.Reask(q, unix)) { Say(AIBasePlanAsk.ConfirmLine(AIBasePlanAsk.Nos(q, h))); Save(null); }
                _heardText = text; _heardFrame = Time.frameCount;
                return null;
            case MoveHeardKind.Mixed:
                Log($"heard {q.Id} mixed '{text}' → asked again by number (no yes taken)");
                if (AIBasePlanAsk.Reask(q, unix)) { Say(AIBasePlanAsk.MixedLine); Save(null); }
                _heardText = text; _heardFrame = Time.frameCount;
                return null;
            case MoveHeardKind.NoPoint:
                if (!named) return text;
                Log($"heard nopoint '{text}' → reask");
                if (AIBasePlanAsk.Reask(q, unix)) { Say(AIBasePlanAsk.WhichLine); Save(null); }
                return text;   // the line goes on as it is (꼭2: not taken as an answer)
            case MoveHeardKind.AskBack:
                if (!named) return text;
                Log($"heard {q.Id} askback '{text}'");
                foreach (var id in h.Refs) { var m = rec.Moves.Find(x => x.Id == id); if (m != null) Say(AIBasePlanAsk.AskBackLine(rec, m)); }
                _heardText = text; _heardFrame = Time.frameCount;
                return null;
            default:
                if (named) Log($"heard other '{text}'");
                return text;
        }
    }

    /// <summary>'/ai base 옮기기 다시' (3.3-2 풀림): every host's object asked once may be asked again (the ok rows stay).</summary>
    public static void MoveHostCommand(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 4 ? parts[3].ToLowerInvariant() : "";
        if (!CurrentWorldLoaded) { AIPlayerSpikeMod.Reply("기지 설계: 아직 읽지 못함(조금 뒤 다시)"); return; }
        var rec = _set.Find(LookNow().BaseId);
        if (sub == "다시" && rec != null)
        {
            int n = AIBasePlanMove.Release(rec, null, UnixSec);
            Log($"moves asked-once released by the host ({n})");
            AIPlayerSpikeMod.Reply($"기지 옮기기: 한 번 물었던 물건 {n}개를 다음 설계 때 다시 물을게요");
            Save(null);
            return;
        }
        // ②단계 N9 (4.1 ④): '/ai <멤버> base 옮기기 목록 | <번호> | 취소' — the list of the moves open, a move given to this member now, every
        // open move ended (one going on is put back)
        if (rec != null && (sub == "" || sub == "목록"))
        {
            var open = rec.Moves.FindAll(m => !m.Ended);
            AIPlayerSpikeMod.Reply(open.Count == 0 ? "기지 옮기기: 열린 옮기기 없음 · " + MoveHelp
                : "기지 옮기기: " + string.Join(" · ", open.ConvertAll(m => $"{open.IndexOf(m) + 1}. {AIBasePlanAsk.NameOf(m.Item)} {m.State}{(m.Carrier != "" && !Joined(m.Carrier) ? $" {m.Carrier}가 들고 나감(돌아오면 이어 감)" : m.Worker != "" ? " " + m.Worker : "")}{(m.NextTry > UnixSec ? $" 다시 {(m.NextTry - UnixSec + 59) / 60}분 뒤" : "")}")));
            return;
        }
        if (rec != null && int.TryParse(sub, out int k))
        {
            var open = rec.Moves.FindAll(m => !m.Ended);
            if (k < 1 || k > open.Count) { AIPlayerSpikeMod.Reply($"기지 옮기기: {k}번이 없음(열린 옮기기 {open.Count}개)"); return; }
            var m = open[k - 1];
            if (m.State != BasePlanMove.Ok && m.State != BasePlanMove.OkKept) { AIPlayerSpikeMod.Reply($"기지 옮기기: {k}번은 지금 {m.State} — 승낙받은(ok) 것만 시킬 수 있음"); return; }
            m.Worker = AIAgent.Cur?.Name ?? "";
            Log($"move {m.Id} given to {m.Worker} by the host"); Save(null);
            AIPlayerSpikeMod.Reply($"기지 옮기기: {AIBasePlanAsk.NameWith(m.Item, "를")} {m.Worker}가 다음 일 사이에 옮길게요");
            return;
        }
        if (rec != null && sub == "취소")
        {
            // review-C 확인6 · review-D 확인3 (HEAD): the yes taken back too (ok · free rows → no), then every open move ended
            var ids = AIBasePlanMove.Cancel(rec, UnixSec);
            Log($"moves cancelled by the host: {string.Join(",", ids)} (yes taken back)"); Save(null);
            AIPlayerSpikeMod.Reply($"기지 옮기기: {ids.Count}개를 그만둠 · 승낙도 거둠(들고 있던 것은 원래 자리에 되놓음)");
            return;
        }
        AIPlayerSpikeMod.Reply("기지 옮기기: " + MoveHelp);
    }
}
