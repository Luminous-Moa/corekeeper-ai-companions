// AIMemFeed — one member's side of the memory database writer (기억 통합 SQLite 단계 B, 2026-11-15; design
// work/2026-11/2026-11-15-기억통합설계/design.md 4, 5, 9.2). The producers hand it the values they already give the
// record files — ExpRecorder's event line (id, sess, t, play, kind, run, ents, src, d), a goal run's start / continue /
// end, a chest read, newly seen cells, newly seen / held kinds — and it makes AIMemBatch records of them (strings and
// numbers only; nothing here reads the game). Records of one moment go in one batch (Begin / End: a goal end's event
// and its run summary; an observation tick's cells, chests and kinds), so they are committed together or not at all.
// Every observation, cell and grant names its evidence event of the same batch.
// The feed never reads the old files (design 11.3: a new database starts empty — no MigrateLegacy, no known prefill,
// no bases seed, no event recovery): what reaches it is only what happens from the moment it is attached.
// Unity-free (Tools/core-tests MemDbTests).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AIMemFeed : IExpSink
{
    public readonly AIMemWriter Writer;
    public readonly string Member;   // null: shared records only (utterances)
    // Supplied by the game when goal-end records gain nearby-player evidence.
    public Func<IList<string>> NearbyNow { get; set; }

    private AIMemBatch _open;
    private int _depth;
    public int Posted { get; private set; }

    public AIMemFeed(AIMemWriter writer, string member) { Writer = writer; Member = member; }

    // records until the matching End go in one batch (nested: the outermost End posts it)
    public void Begin(string kind)
    {
        if (_depth++ == 0) _open = new AIMemBatch(Member, kind);
    }

    public void End()
    {
        if (_depth == 0) return;
        if (--_depth > 0) return;
        var b = _open; _open = null;
        if (b != null && b.Records.Count > 0) { Writer.Post(b); Posted++; }
    }

    // the batch a record goes into: the open one, or one of its own (posted at once)
    private AIMemBatch Batch(string kind, out bool own)
    {
        own = _depth == 0;
        return own ? new AIMemBatch(Member, kind) : _open;
    }
    private void Done(AIMemBatch b, bool own) { if (own && b.Records.Count > 0) { Writer.Post(b); Posted++; } }

    private static string I(long v) => v.ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ experience (ExpRecorder)

    // The play session the feed was attached in (a row of play_sessions even before its first event).
    public void Session(string sess, long utc, double play)
    {
        var b = Batch("session", out bool own);
        b.Add(new AIMemSession { Member = Member, Session = sess, StartedUtc = utc, Play = play });
        Done(b, own);
    }

    // ExpRecorder.Event: the values of the line it appended to events.jsonl (t is the event's time: observed by the
    // character, so occurred = known; a told event of the future would set them apart)
    public void ExpEvent(long id, string sess, long t, double play, string kind, string run, IList<string> ents, string src, string dJson)
    {
        if (Writer.Off) return;   // the database is off this play: no batch made to be dropped
        var b = Batch("exp", out bool own);
        var e = new AIMemEvent
        {
            Member = Member, Source = "exp", Session = sess, SourceEventId = id, Kind = kind, Run = run, Src = src ?? "game",
            OccurredUtc = t, KnownUtc = t, Play = play, PayloadSchema = "exp.d/1", PayloadJson = string.IsNullOrEmpty(dJson) ? "{}" : dJson,
        };
        if (ents != null) foreach (var x in ents) if (!string.IsNullOrEmpty(x)) e.Ents.Add(x);
        b.Add(e);
        Done(b, own);
    }

    // A goal run (phase start / continue / end) with the event of the same batch that carries it (the newest event of
    // that run: goal_start / goal_continue / goal_end)
    public void GoalRun(string phase, string run, string key, string goalKind, string item, string to, string source, string sourceRaw, int count,
        string outcome = null, string cls = null, string cause = null, int got = -1, int took = -1, int moved = -1, string summaryJson = null)
    {
        var b = Batch("goal", out bool own);
        int ev = -1;
        for (int i = b.Records.Count - 1; i >= 0; i--)
            if (b.Records[i] is AIMemEvent e && e.Run == run) { ev = i; break; }
        var g = new AIMemGoalRun
        {
            Member = Member, RunId = run, Phase = phase, Key = key, GoalKind = goalKind, Item = item, To = to, Source = source, SourceRaw = sourceRaw, Count = count,
            Outcome = outcome, Cls = cls, Cause = cause, Got = got, Took = took, Moved = moved, SummaryJson = summaryJson, EventIndex = ev,
        };
        if (phase == "end") Near(g, outcome);
        b.Add(g);
        Done(b, own);
    }

    // 기억 SQLite B3 W2 (design v2 3.2 W2, v3 2.1 W2): the people near at a run's end, asked of NearbyNow only for an end
    // whose outcome is known (unknown: a reset / a leave — not at the end the run had; LoadClose never asks). The supplier
    // answers null when the member asked is not the one acting now (AIExperience.NearbyNow): not recorded (nearby_known 0),
    // and so does one that throws. A name list, even empty, is recorded (nearby_known 1).
    private void Near(AIMemGoalRun g, string outcome)
    {
        var f = NearbyNow;
        if (f == null || string.IsNullOrEmpty(outcome) || outcome == "unknown") return;
        IList<string> names;
        try { names = f(); } catch { return; }
        if (names == null) return;
        g.NearbyKnown = true;
        foreach (var n in names) if (!string.IsNullOrEmpty(n)) g.Nearby.Add(n);
    }

    // ExpRecorder.ReplayLoadClose (review 2026-11-15): the unknown end ExpRecorder.Load gave a run it found open — its
    // goal_end event (this session's, with its own id) and the run's end, one batch, both applied only when the database
    // has that run open (IfRunOpen: its start was recorded in an earlier play). A run the database never started stays
    // out, and so does everything else Load did (design 11.3).
    public void LoadClose(long id, string sess, long t, double play, string run, IList<string> ents, string dJson, string key, string goalKind, string item, string to,
        string source, string sourceRaw, int count, string outcome, string cls, string cause, int got, int took, int moved, string summaryJson)
    {
        if (Writer.Off || string.IsNullOrEmpty(run)) return;
        var b = new AIMemBatch(Member, "goal");
        var e = new AIMemEvent
        {
            Member = Member, Source = "exp", Session = sess, SourceEventId = id, Kind = "goal_end", Run = run, Src = "game",
            OccurredUtc = t, KnownUtc = t, Play = play, PayloadSchema = "exp.d/1", PayloadJson = string.IsNullOrEmpty(dJson) ? "{}" : dJson, IfRunOpen = true,
        };
        if (ents != null) foreach (var x in ents) if (!string.IsNullOrEmpty(x)) e.Ents.Add(x);
        int ev = b.Add(e);
        b.Add(new AIMemGoalRun
        {
            Member = Member, RunId = run, Phase = "end", Key = key, GoalKind = goalKind, Item = item, To = to, Source = source, SourceRaw = sourceRaw, Count = count,
            Outcome = outcome, Cls = cls, Cause = cause, Got = got, Took = took, Moved = moved, SummaryJson = summaryJson, EventIndex = ev, IfRunOpen = true,
        });
        Writer.Post(b); Posted++;
    }

    // ExpRecorder.ReplayLoadStart (기억 SQLite B1, 2026-11-23; design v1 4.1, D3): the session_start line Load wrote before
    // the attach, as the event row its line would have made (same id, session, t, play; src game, no ents, no run), with d
    // only {"play":…}. After the LoadClose batch, so the database keeps the file's order (the unknown end, then
    // session_start); always applied (not IfRunOpen). It makes the database's record of each join start with it
    // (the bridge's check pre_b1, design v1 4.4).
    public void LoadStart(long id, string sess, long t, double play, string dJson)
        => ExpEvent(id, sess, t, play, "session_start", null, null, "game", dJson);

    // ------------------------------------------------------------------ observations (AIMemory / AIBase / AIKnowledge)

    // One look at a chest. aspect contents (via opened / reread / placed), presence (in view), absence (its tile without
    // it). items: kind name and amount as read (complete: the whole inventory was read). run: the goal run open then (null: none, or a look
    // in passing).
    public void Chest(string instanceKey, string kindName, int kindId, int x, int y, string aspect, string via, bool complete, long utc,
        int slots = -1, int free = -1, IList<KeyValuePair<string, int>> items = null, IList<int> itemIds = null, string run = null)
    {
        var b = Batch("chest", out bool own);
        var sb = new StringBuilder();
        sb.Append("{\"chest\":").Append(AIMemJson.S(kindName)).Append(",\"tile\":[").Append(I(x)).Append(',').Append(I(y)).Append("],\"aspect\":").Append(AIMemJson.S(aspect))
          .Append(",\"via\":").Append(AIMemJson.S(via ?? "")).Append(",\"complete\":").Append(complete ? "true" : "false");
        if (aspect == "contents")
        {
            sb.Append(",\"slots\":").Append(I(slots)).Append(",\"free\":").Append(I(free)).Append(",\"items\":[");
            for (int i = 0; items != null && i < items.Count; i++) { if (i > 0) sb.Append(','); sb.Append('[').Append(AIMemJson.S(items[i].Key)).Append(',').Append(I(items[i].Value)).Append(']'); }
            sb.Append(']');
        }
        sb.Append('}');
        string kind = aspect == "contents" ? (via == "reread" ? "chest_reread" : via == "placed" ? "chest_placed" : "chest_opened") : aspect == "presence" ? "chest_seen" : "chest_gone";
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = kind, Run = string.IsNullOrEmpty(run) ? null : run, Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.chest/1", PayloadJson = sb.ToString() };
        if (!string.IsNullOrEmpty(kindName)) e.Ents.Add("item:" + kindName);
        int ev = b.Add(e);
        var c = new AIMemChest { Member = Member, InstanceKey = instanceKey, KindName = kindName, KindId = kindId, X = x, Y = y, Aspect = aspect, Via = via, Complete = complete, ObservedUtc = utc, Slots = slots, Free = free, EventIndex = ev };
        if (items != null) foreach (var kv in items) c.Items.Add(kv);
        if (itemIds != null) foreach (var n in itemIds) c.ItemIds.Add(n);
        b.Add(c);
        Done(b, own);
    }

    // 기억 SQLite B3 W8 (design v2 3.2 W8, v3 2.1 W8, J10): a result of an exit the travel skill took (AITravel.NoteExitResult,
    // every outcome; cls: AIMemRules.ExitClass of it) — an exit_result event (source mem, the open goal run's, payload mem.exit/1
    // {key, tile, dir, outcome, class, steps, aborted}, location the gate's 16-tile cell) and its exit node and place. B11 (HEAD:
    // H2 / H3 removed): every result is written, an exit left before a step (aborted, 0 steps) too — the reader keeps or drops
    // it by travel-memory's own rule (kept only over the "결과 확인 전에 기록이 끊김" placeholder of a take with no result yet).
    public void Exit(string key, int x, int y, string dir, string outcome, string cls, int steps, bool aborted, string run, long utc)
    {
        if (Writer.Off || string.IsNullOrEmpty(key)) return;
        var b = Batch("exit", out bool own);
        string d = "{\"key\":" + AIMemJson.S(key) + ",\"tile\":[" + I(x) + "," + I(y) + "],\"dir\":" + AIMemJson.S(dir ?? "") + ",\"outcome\":" + AIMemJson.S(outcome ?? "")
            + ",\"class\":" + AIMemJson.S(cls ?? "") + ",\"steps\":" + I(steps) + ",\"aborted\":" + (aborted ? "true" : "false") + "}";
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = "exit_result", Run = string.IsNullOrEmpty(run) ? null : run, Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.exit/1", PayloadJson = d };
        e.Ents.Add("cell:" + I(FloorDiv(x, 16)) + "," + I(FloorDiv(y, 16)));
        int ev = b.Add(e);
        b.Add(new AIMemExit { Member = Member, Key = key, X = x, Y = y, EventIndex = ev });
        Done(b, own);
    }
    private static long FloorDiv(int v, int n) => (long)Math.Floor((double)v / n);

    // 기억 SQLite B11 (HEAD: H2 / H3 / H4 removed): the travel skill took an exit outward (AITravel.NoteExitTaken, where the
    // file counts Visits) — an exit_taken event (source mem, the open goal run's, payload mem.exit/1 {key, tile, dir, taken}) and
    // its exit node and place. With exit_result the reader counts visits and orders the exits as travel-memory.json does.
    public void ExitTaken(string key, int x, int y, string dir, string run, long utc)
    {
        if (Writer.Off || string.IsNullOrEmpty(key)) return;
        var b = Batch("exit", out bool own);
        string d = "{\"key\":" + AIMemJson.S(key) + ",\"tile\":[" + I(x) + "," + I(y) + "],\"dir\":" + AIMemJson.S(dir ?? "") + ",\"taken\":true}";
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = "exit_taken", Run = string.IsNullOrEmpty(run) ? null : run, Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.exit/1", PayloadJson = d };
        e.Ents.Add("cell:" + I(FloorDiv(x, 16)) + "," + I(FloorDiv(y, 16)));
        int ev = b.Add(e);
        b.Add(new AIMemExit { Member = Member, Key = key, X = x, Y = y, EventIndex = ev });
        Done(b, own);
    }

    // 기억 SQLite B11 (design 2.2-b): an object hit without damage (AIMemory.NoteNoDamage) — a no_damage event (source mem,
    // mem.nodamage/1 {object, id, tile, seen}); the same as the attach snapshot writes for memory.json's noDmg* (without snapshot)
    public void NoDamage(string kindName, int kindId, int x, int y, long utc)
    {
        if (Writer.Off || kindId <= 0) return;
        var b = Batch("nodamage", out bool own);
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = "no_damage", Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.nodamage/1", PayloadJson = AIMemApply.NoDamageJson(kindName, kindId, x, y, utc, false) };
        if (!string.IsNullOrEmpty(kindName)) e.Ents.Add("item:" + kindName);
        b.Add(e);
        Done(b, own);
    }

    // 기억 SQLite B3 W7 (design v2 3.2 W7, v3 2.1 W7, D6): this member placed a chest / a station (a pot is a station) —
    // PlaceSkill's confirm of it. obj: chest | station. moved (AIBasePlan.MovedOrigin): an object moved here and put down
    // again — not a placing of this member's (memory.json keeps no placed for it either): nothing at all (no event, no placed
    // role, no observation; the next observation's presence alone takes it in). Else one object_placed event (source mem, the
    // open goal run's) with the placed role to the object's node, and for a station its presence observation via placed.
    // The same object placed again in the same second (a second confirm of one placing) is written once.
    private string _placedLast; private long _placedLastAt;
    public void Placed(string obj, string instanceKey, string kindName, int kindId, int x, int y, bool moved, string run, long utc)
    {
        if (moved || Writer.Off || string.IsNullOrEmpty(instanceKey)) return;
        if (_placedLast == instanceKey && _placedLastAt == utc) return;
        _placedLast = instanceKey; _placedLastAt = utc;
        var b = Batch("placed", out bool own);
        string d = "{\"object\":" + AIMemJson.S(obj) + ",\"kind\":" + AIMemJson.S(kindName) + ",\"tile\":[" + I(x) + "," + I(y) + "]}";
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = "object_placed", Run = string.IsNullOrEmpty(run) ? null : run, Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.placed/1", PayloadJson = d };
        if (!string.IsNullOrEmpty(kindName)) e.Ents.Add("item:" + kindName);
        int ev = b.Add(e);
        b.Add(new AIMemPlaced { Member = Member, Object = obj, InstanceKey = instanceKey, KindName = kindName, KindId = kindId, X = x, Y = y, ObservedUtc = utc, EventIndex = ev });
        if (obj == "station")
            b.Add(new AIMemStation { Member = Member, InstanceKey = instanceKey, KindName = kindName, KindId = kindId, X = x, Y = y, Aspect = "presence", Via = "placed", ObservedUtc = utc, EventIndex = ev });
        Done(b, own);
    }

    // 기억 SQLite B4 W6 (design v2 3.2 W6): a look at a crafting station / a pot — presence (in view) or absence (its tile seen
    // without that kind twice; instanceKey null). One event (station_seen / station_gone, mem.station/1) and its observation.
    public void Station(string instanceKey, string kindName, int kindId, int x, int y, string aspect, string via, long utc)
    {
        var b = Batch("station", out bool own);
        string d = "{\"station\":" + AIMemJson.S(kindName) + ",\"tile\":[" + I(x) + "," + I(y) + "],\"aspect\":" + AIMemJson.S(aspect) + ",\"via\":" + AIMemJson.S(via ?? "") + "}";
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = aspect == "absence" ? "station_gone" : "station_seen", Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.station/1", PayloadJson = d };
        if (!string.IsNullOrEmpty(kindName)) e.Ents.Add("item:" + kindName);
        int ev = b.Add(e);
        b.Add(new AIMemStation { Member = Member, InstanceKey = instanceKey, KindName = kindName, KindId = kindId, X = x, Y = y, Aspect = aspect, Via = via, ObservedUtc = utc, EventIndex = ev });
        Done(b, own);
    }

    // 희귀 자연 채집물 (design work/2026-11/2026-11-23-희귀채집물/design.md 3.1 'memsql 켬'): a rare natural find's instance —
    // its kind and base tile, the same thing in every play (no ECS entity: the database keeps one node per place and kind)
    public static string FindKey(int kindId, int x, int y) => "find:" + I(kindId) + ":" + I(x) + "," + I(y);

    // a look at a rare natural find — presence (in view; its size w x h) or absence (forgotten: its footprint seen without it on
    // two scans; size 0 = the last presence's). One event (find_seen / find_gone, mem.find/1) and its observation.
    public void Find(string kindName, int kindId, int x, int y, int w, int h, string aspect, long utc)
    {
        var b = Batch("find", out bool own);
        string d = "{\"find\":" + AIMemJson.S(kindName) + ",\"tile\":[" + I(x) + "," + I(y) + "]" + (w > 0 && h > 0 ? ",\"size\":[" + I(w) + "," + I(h) + "]" : "") + ",\"aspect\":" + AIMemJson.S(aspect) + "}";
        var e = new AIMemEvent { Member = Member, Source = "mem", Kind = aspect == "absence" ? "find_gone" : "find_seen", Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.find/1", PayloadJson = d };
        if (!string.IsNullOrEmpty(kindName)) e.Ents.Add("item:" + kindName);
        int ev = b.Add(e);
        b.Add(new AIMemFind { Member = Member, KindName = kindName, KindId = kindId, X = x, Y = y, W = w, H = h, Aspect = aspect, ObservedUtc = utc, EventIndex = ev });
        Done(b, own);
    }

    // 기억 SQLite B4 W4 W5 (design v2 3.2 W4 W5): ore / water tiles or farm plots of one mark as this tick saw them — one
    // event: tiles_changed (the changed items listed) when anything changed, else tiles_seen (the count only, v2 하3) — and its
    // AIMemMarks. Nothing when there is no item. run: the goal run open then, on a change only. why: their marks end as "gone" though this
    // member did not see the ore go — "immune": the wall cannot be damaged, no longer ore to gather; "shared": a teammate saw it go.
    public void Marks(string mark, IList<AIMemMarks.Item> items, long utc, string run = null, string why = null)
    {
        if (items == null || items.Count == 0) return;
        var b = Batch("tiles", out bool own);
        var sb = new StringBuilder("{\"mark\":").Append(AIMemJson.S(mark));
        if (why != null) sb.Append(",\"why\":").Append(AIMemJson.S(why));
        int seen = 0, changed = 0;
        foreach (var i in items) if (i.State == "seen") seen++; else changed++;
        if (changed > 0)
        {
            sb.Append(",\"changes\":[");
            bool first = true;
            foreach (var i in items)
            {
                if (i.State == "seen") continue;
                if (!first) sb.Append(','); first = false;
                sb.Append('[').Append(I(i.X)).Append(',').Append(I(i.Y)).Append(',').Append(AIMemJson.S(i.State)).Append(',').Append(AIMemJson.S(i.What)).Append(']');
            }
            sb.Append(']');
        }
        sb.Append(",\"seen\":").Append(I(seen)).Append('}');
        int ev = b.Add(new AIMemEvent { Member = Member, Source = "mem", Kind = changed > 0 ? "tiles_changed" : "tiles_seen", Run = changed > 0 && !string.IsNullOrEmpty(run) ? run : null, Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.tiles/1", PayloadJson = sb.ToString() });
        var m = new AIMemMarks { Member = Member, Mark = mark, ObservedUtc = utc, EventIndex = ev };
        m.Items.AddRange(items);
        b.Add(m);
        Done(b, own);
    }

    // 기억 SQLite B6 W12 (design v2 3.2 W12, v3 2.1 W12): what the game held at the attach (one part), a batch of its own; the
    // writer decides what of it the database still lacks
    public void Snapshot(AIMemSnapshot s)
    {
        if (s == null || Writer.Off) return;
        var b = new AIMemBatch(Member, "snapshot");
        s.Member = Member;
        b.Add(s);
        Writer.Post(b); Posted++;
    }

    // 기억 SQLite B11 R5 (HEAD 2026-11-24): zones the upper LLM set at named places during the play, with their tiles (Part avoid,
    // Live) — in the batch open now when there is one (after the avoid_set exp events it follows), else a batch of its own
    public void AvoidLive(AIMemSnapshot s)
    {
        if (s == null || Writer.Off || s.Zones.Count == 0) return;
        var b = Batch("snapshot", out bool own);
        s.Member = Member; s.Live = true;
        b.Add(s);
        Done(b, own);
    }

    // 기억 SQLite B11 review 중요-1 (HEAD 2026-11-24): the attach snapshot's talk part — the writer thread reads the world chat
    // file (chatPath) and this member's event files (memberDir) and puts in the lines the database lacks (AIMemApply.Talk).
    // A batch of its own (the file is read on the writer thread, never here).
    public void TalkSnapshot(string chatPath, string memberDir, long utc, long chatBytes)
    {
        if (Writer.Off || string.IsNullOrEmpty(chatPath)) return;
        _talk = new AIMemTalk { Member = Member, ChatPath = chatPath, MemberDir = memberDir, Utc = utc, ChatBytes = chatBytes };
        PostTalk();
    }

    // chatinc (memsql 읽기 기본 켬 준비 2.5, HEAD 2026-11-25): the writer read one chunk of the talk part and the file has more up
    // to the attach's size (the ACK's More): the next chunk, with the same values, at the end of the queue — so the other
    // members' batches pass in between, and the writer's own loop is as it was. Only for the last talk batch this feed posted;
    // never once the writer is off. True: posted. (The game calls it from its Pump's ACKs only, not while flushing or stopping.)
    private AIMemTalk _talk;
    private string _talkBatch;
    public bool TalkAgain(AIMemAck a)
    {
        if (!a.More || _talk == null || a.BatchId != _talkBatch || Writer.Off) return false;
        PostTalk();
        return true;
    }

    private void PostTalk()
    {
        var t = _talk;
        var b = new AIMemBatch(Member, "snapshot");
        b.Add(new AIMemTalk { Member = Member, ChatPath = t.ChatPath, MemberDir = t.MemberDir, Utc = t.Utc, ChatBytes = t.ChatBytes });
        _talkBatch = b.Id;
        Writer.Post(b); Posted++;
    }

    // Chunked attach sync of observed cells (spatial_cells): checks existing rows on the writer thread and inserts only missing cells in chunks.
    private int[] _cellsSyncArr;
    private string _cellsSyncDigest, _cellsSyncState, _cellsSyncBatch;
    private int _cellsSyncSize;
    private long _cellsSyncUtc;
    public void CellsSnapshot(int[] cells, long utc, int cellSize = 1, string state = "seen")
    {
        if (Writer.Off || cells == null || cells.Length < 2) return;
        _cellsSyncArr = cells;
        _cellsSyncDigest = AIMemCellsSync.ComputeDigest(cells);
        _cellsSyncState = state ?? "seen";
        _cellsSyncSize = cellSize;
        _cellsSyncUtc = utc;
        PostCellsSync(0);
    }

    public bool CellsAgain(AIMemAck a)
    {
        if (!a.More || _cellsSyncArr == null || a.BatchId != _cellsSyncBatch || Writer.Off) return false;
        if (a.NextOffset < 0 || a.NextOffset * 2 >= _cellsSyncArr.Length) return false;
        PostCellsSync(a.NextOffset);
        return true;
    }

    public void CellsDone(AIMemAck a)
    {
        if (!a.More && a.BatchId == _cellsSyncBatch) { _cellsSyncArr = null; _cellsSyncDigest = null; }
    }

    private void PostCellsSync(int offset)
    {
        var b = new AIMemBatch(Member, "cells_sync");
        b.Add(new AIMemCellsSync { Member = Member, State = _cellsSyncState, CellSize = _cellsSyncSize, Utc = _cellsSyncUtc, Offset = offset, Cells = _cellsSyncArr, Digest = _cellsSyncDigest });
        _cellsSyncBatch = b.Id;
        Writer.Post(b); Posted++;
    }

    // Attach-time backfill of missing exp event IDs from events*.jsonl on the writer thread.
    private string _backfillDir, _backfillBatch;
    private long _backfillUtc;
    public void ExpBackfill(string memberDir, long utc)
    {
        if (Writer.Off || string.IsNullOrEmpty(memberDir)) return;
        _backfillDir = memberDir;
        _backfillUtc = utc;
        PostExpBackfill();
    }

    public bool BackfillAgain(AIMemAck a)
    {
        if (!a.More || _backfillDir == null || a.BatchId != _backfillBatch || Writer.Off) return false;
        PostExpBackfill();
        return true;
    }

    private void PostExpBackfill()
    {
        var b = new AIMemBatch(Member, "exp_backfill");
        b.Add(new AIMemExpBackfill { Member = Member, MemberDir = _backfillDir, Utc = _backfillUtc });
        _backfillBatch = b.Id;
        Writer.Post(b); Posted++;
    }

    // Cells newly seen in view (pairs x, y of cellSize-tile cells)
    public void Cells(string state, IList<int> cells, long utc, int cellSize = 1)
    {
        if (cells == null || cells.Count < 2) return;
        var b = Batch("cells", out bool own);
        var sb = new StringBuilder("{\"state\":").Append(AIMemJson.S(state)).Append(",\"cell_size\":").Append(I(cellSize)).Append(",\"cells\":[");
        for (int i = 0; i + 1 < cells.Count; i += 2) { if (i > 0) sb.Append(','); sb.Append('[').Append(I(cells[i])).Append(',').Append(I(cells[i + 1])).Append(']'); }
        sb.Append("]}");
        int ev = b.Add(new AIMemEvent { Member = Member, Source = "mem", Kind = state == "visited" ? "cells_visited" : "cells_seen", Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.cells/1", PayloadJson = sb.ToString() });
        var c = new AIMemCells { Member = Member, State = state, CellSize = cellSize, ObservedUtc = utc, EventIndex = ev };
        foreach (var v in cells) c.Cells.Add(v);
        b.Add(c);
        Done(b, own);
    }

    // Kinds this member came to know (grantType seen: in view; held: in the bag or the hand), with the event they are
    // known by. names / ids in the same order (id 0: not known).
    public void Known(string grantType, IList<string> names, IList<int> ids, long utc, string targetKind = "object_kind")
    {
        if (names == null || names.Count == 0) return;
        var b = Batch("known", out bool own);
        int ev = b.Add(new AIMemEvent
        {
            Member = Member, Source = "mem", Kind = "known_" + grantType, Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.known/1",
            PayloadJson = "{\"type\":" + AIMemJson.S(grantType) + ",\"kinds\":" + AIMemJson.Arr(names) + "}",
        });
        for (int i = 0; i < names.Count; i++)
            b.Add(new AIMemGrant { Member = Member, TargetKind = targetKind, Target = names[i], TargetId = ids != null && i < ids.Count ? ids[i] : 0, GrantType = grantType, KnownUtc = utc, EventIndex = ev });
        Done(b, own);
    }

    // One observation tick's kinds (AIMemSql.Known, called from AIKnowledge.Note): ids in view (objects, enemies, items) and
    // in the hand or the bag, each in the tick's order (0: none, left out); name(id) the kind's name. known.json's rule
    // (AIKnowledge.Note): a kind in view is seen; a kind in the hand or the bag is held AND seen — its Held(id) calls Seen(id) —
    // so it gets both grants here at the same moment, seen in the file's order (B13 live G2: the database had the held grant
    // only, and the bridge's DbStore reads seen from the seen grants alone, as known.json's meaning wants for
    // AIKnowledge.Prefill's held-only kinds). seen / held: this play's sets (each kind once per play and type).
    public void KnownTick(IList<int> viewIds, IList<int> heldIds, Func<int, string> name, HashSet<int> seen, HashSet<int> held, long utc)
    {
        List<string> sn = null, hn = null; List<int> si = null, hi = null;
        void Add(int id, HashSet<int> set, ref List<string> n, ref List<int> i)
        {
            if (id == 0 || !set.Add(id)) return;
            if (n == null) { n = new List<string>(); i = new List<int>(); }
            n.Add(name(id)); i.Add(id);
        }
        for (int k = 0; viewIds != null && k < viewIds.Count; k++) Add(viewIds[k], seen, ref sn, ref si);
        for (int k = 0; heldIds != null && k < heldIds.Count; k++) { Add(heldIds[k], held, ref hn, ref hi); Add(heldIds[k], seen, ref sn, ref si); }
        if (sn != null) Known("seen", sn, si, utc);
        if (hn != null) Known("held", hn, hi, utc);
    }

    // B13 다섯 번째 실기 (HEAD 2026-11-25): the kinds / tiles AIKnowledge noted in this play before the database attached (its first
    // observation tick runs before AIExperience.Rec attaches the feed — gemini RootPlant, grok LarvaBossStatue / LockedCopperChest
    // were in known.json, not in the database), at their own times, by the live rule (KnownTick: a held kind is seen too), into this
    // play's sets so the hooks after write none of them again. kinds: (id, held, unix) in the order noted; tiles: ("tileset:type", unix)
    public void KnownBefore(IList<(int id, bool held, long t)> kinds, IList<(string tile, long t)> tiles, Func<int, string> name, HashSet<int> seen, HashSet<int> held, HashSet<string> tilesKnown)
    {
        var times = new SortedSet<long>();
        if (kinds != null) foreach (var k in kinds) times.Add(k.t);
        if (tiles != null) foreach (var x in tiles) times.Add(x.t);
        foreach (long t in times)
        {
            var v = new List<int>(); var h = new List<int>(); var tl = new List<string>();
            if (kinds != null) foreach (var k in kinds) if (k.t == t) (k.held ? h : v).Add(k.id);
            if (tiles != null) foreach (var x in tiles) if (x.t == t && tilesKnown.Add(x.tile)) tl.Add(x.tile);
            // fix5-review 사소-1: a throw in between never leaves the batch open (this member's later records would only pile up)
            Begin("observe");
            try { KnownTick(v, h, name, seen, held, t); if (tl.Count > 0) Known("tile", tl, null, t, "tile_kind"); }
            finally { End(); }
        }
    }

    public void SeenOne(string name, int id, long utc)
    {
        if (id == 0 || string.IsNullOrEmpty(name)) return;
        Known("seen", new[] { name }, new[] { id }, utc);
    }

    public void Fought(string name, int id, long utc)
    {
        if (id == 0 || string.IsNullOrEmpty(name)) return;
        Known("fought", new[] { name }, new[] { id }, utc);
    }

    public void Pattern(string key, long utc)
    {
        if (string.IsNullOrEmpty(key)) return;
        Known("pattern", new[] { key }, null, utc, "creature_pattern");
    }

    public void Variant(string key, long utc)
    {
        if (string.IsNullOrEmpty(key)) return;
        Known("variant", new[] { key }, null, utc, "creature_variant");
    }

    // Syncs persisted creature experience grants on attach idempotently (writer thread inserts only missing grants).
    public void ExperienceSync(
        IList<(int id, long t)> seenEntries,
        IList<(int id, long t)> fought,
        IList<(string key, long t)> patterns,
        IList<(string key, long t)> variants,
        Func<int, string> name,
        HashSet<int> seen,
        HashSet<int> foughtSet,
        HashSet<string> patternsSet,
        HashSet<string> variantsSet)
    {
        var rec = new AIMemExpSync { Member = Member };
        if (seenEntries != null)
        {
            for (int k = 0; k < seenEntries.Count; k++)
            {
                var x = seenEntries[k];
                if (x.id <= 0) continue;
                seen.Add(x.id);
                rec.Seen.Add((name(x.id), x.id, x.t));
            }
        }
        if (fought != null)
        {
            for (int k = 0; k < fought.Count; k++)
            {
                var x = fought[k];
                if (x.id <= 0) continue;
                foughtSet.Add(x.id);
                rec.Fought.Add((name(x.id), x.id, x.t));
                if (seen.Add(x.id)) rec.Seen.Add((name(x.id), x.id, x.t));
            }
        }
        if (patterns != null)
        {
            for (int k = 0; k < patterns.Count; k++)
            {
                var x = patterns[k];
                if (string.IsNullOrEmpty(x.key)) continue;
                patternsSet.Add(x.key);
                rec.Patterns.Add((x.key, x.t));
                if (AICreaturePatternKey.TryParsePattern(x.key, out int cid, out _) && seen.Add(cid))
                    rec.Seen.Add((name(cid), cid, x.t));
            }
        }
        if (variants != null)
        {
            for (int k = 0; k < variants.Count; k++)
            {
                var x = variants[k];
                if (string.IsNullOrEmpty(x.key)) continue;
                variantsSet.Add(x.key);
                rec.Variants.Add((x.key, x.t));
                if (AICreaturePatternKey.TryParseVariant(x.key, out int cid, out _, out _) && seen.Add(cid))
                    rec.Seen.Add((name(cid), cid, x.t));
            }
        }
        if (rec.Seen.Count == 0 && rec.Fought.Count == 0 && rec.Patterns.Count == 0 && rec.Variants.Count == 0) return;
        var b = Batch("exp_sync", out bool own);
        b.Add(rec);
        Done(b, own);
    }

    // A game-knowledge catalog version (stage C): a shared batch of its own (no member), imported by the writer thread
    // from the package file (AIMemCatalogImport). The accepted number, 0 when the writer drops it.
    public static long PostCatalog(AIMemWriter w, AIMemCatalogImport package)
    {
        if (w == null || package == null) return 0;
        var b = new AIMemBatch(null, "catalog");
        b.Add(package);
        return w.Post(b);
    }

    // ------------------------------------------------------------------ utterances and exposure receipts (design 9.1, R2)

    public void Utterance(string id, string space, string from, string to, string role, string text, long atUtc, string srcSession = null, long srcSeq = 0, bool cut = false)
    {
        var b = Batch("utterance", out bool own);
        b.Add(new AIMemUtterance { UtteranceId = id, Space = space ?? "world", From = from, To = to, Role = role, Text = text, AtUtc = atUtc, SrcSession = srcSession, SrcSeq = srcSeq, Cut = cut });
        Done(b, own);
    }

    // 기억 SQLite B5 W9 (design v2 3.2 W9, v3 2.1 W9): one line of the world's chat file, on the world feed (Member null: a
    // shared batch of its own, posted at once).
    public void Utter(AIMemUtterance u)
    {
        if (u == null || Writer.Off) return;   // the database is off this play: no batch made to be dropped
        var b = Batch("utterance", out bool own);
        b.Add(u);
        Done(b, own);
    }

    // A receipt from the trusted bridge boundary: state prepared (the input is about to be sent: not known), delivered
    // (the input reached the model: known from atUtc), failed, uncertain. Sent again with the same exposure id after a
    // lost ACK it changes nothing (design 9.1 4). Not wired to the bridge in this stage.
    public void Exposure(string exposureId, string utteranceId, string state, string requestId, long atUtc, string evidence = null, string partHash = null, string range = null, bool inTalk = false, bool addressed = false)
    {
        // always a batch of its own (review 2026-11-15): a receipt the writer rejects (an unknown utterance, another
        // member's, out of reach) never takes the records of an open observation or goal batch with it
        var b = new AIMemBatch(Member, "exposure"); const bool own = true;
        b.Add(new AIMemExposure { Member = Member, ExposureId = exposureId, UtteranceId = utteranceId, State = state, RequestId = requestId, AtUtc = atUtc, Evidence = evidence, PartHash = partHash, Range = range, InTalk = inTalk, Addressed = addressed });
        Done(b, own);
    }
}

// B13 재실기 R2 (2026-11-24): when an instance in view is written again (its presence look). The key is the instance AND its
// tile: a station that walks — the creatures with recipes (Moolin 1300, Bambuck 1302, Strolly Poly 1303, Kelple 1307, Dodo
// 1309, Drohmble 1311, Orex 1313, the Seasonal Merchant 3904: CanCraftObjectsBuffer, AICraft.StationsInView) — is
// remembered by AIMemory at every new tile at once (ObserveStations: "station Cow seen at (33,76); remembered"), so the
// database writes a look there at once too; on the same tile only every `every` seconds, as before (PresenceEverySecs).
// fix2-review 중요-2 (HEAD 2026-11-24): the last write per (instance, tile) — an animal going back and forth between two tiles is
// written once per tile every `every` seconds, never every tick. Keys older than `every` (due again anyway) are cleared when the
// map has doubled since the last clearing or 4 x every seconds passed, so it does not grow without end.
public sealed class AIMemPresence
{
    private readonly Dictionary<(string key, int x, int y), long> _last = new Dictionary<(string, int, int), long>();
    private int _pruneAt = 256; private long _pruned = long.MinValue;
    public int Count => _last.Count;
    // true (and noted) when this look is to be written
    public bool Due(string key, int x, int y, long utc, double every)
    {
        if (key == null) return true;
        var k = (key, x, y);
        if (_last.TryGetValue(k, out long l) && utc - l < every) return false;
        _last[k] = utc;
        Prune(utc, every);
        return true;
    }
    // a look written by another path (a placing's presence)
    public void Saw(string key, int x, int y, long utc) { if (key != null) _last[(key, x, y)] = utc; }
    private void Prune(long utc, double every)
    {
        if (_pruned == long.MinValue) _pruned = utc;
        if (_last.Count < _pruneAt && utc - _pruned < 4 * every) return;
        var old = new List<(string, int, int)>();
        foreach (var kv in _last) if (utc - kv.Value >= every) old.Add(kv.Key);
        foreach (var k in old) _last.Remove(k);
        _pruned = utc; _pruneAt = Math.Max(256, 2 * _last.Count);
    }
}

// Suppresses duplicate chest contents writes within the same Unix second when the tile, slot counts,
// and sorted item counts are unchanged. Placed reads are always recorded.
public sealed class AIMemChestReadGuard
{
    private struct Entry
    {
        public long Unix;
        public int X, Y, Slots, Free;
        public string Sig;
    }

    private readonly Dictionary<string, Entry> _last = new Dictionary<string, Entry>();

    public static string BuildSignature(IReadOnlyList<int> ids, IReadOnlyList<KeyValuePair<string, int>> items)
    {
        if (ids == null || items == null) return "";
        int n = Math.Min(ids.Count, items.Count);
        if (n == 0) return "";
        bool sorted = true;
        for (int i = 1; i < n; i++)
            if (ids[i] < ids[i - 1]) { sorted = false; break; }
        int[] order = null;
        if (!sorted)
        {
            order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(order, (a, b) => ids[a] < ids[b] ? -1 : ids[a] > ids[b] ? 1 : 0);
        }
        var sb = new StringBuilder(n * 8);
        for (int i = 0; i < n; i++)
        {
            int idx = order == null ? i : order[i];
            if (i > 0) sb.Append(',');
            sb.Append(ids[idx].ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(items[idx].Value.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public bool ShouldRecord(string entityKey, string via, long unix, int x, int y, int slots, int free, IReadOnlyList<int> ids, IReadOnlyList<KeyValuePair<string, int>> items)
    {
        if (string.IsNullOrEmpty(entityKey)) return true;
        string sig = BuildSignature(ids, items);
        var cur = new Entry { Unix = unix, X = x, Y = y, Slots = slots, Free = free, Sig = sig };
        if (!string.Equals(via, "placed", StringComparison.Ordinal)
            && _last.TryGetValue(entityKey, out var prev)
            && prev.Unix == unix && prev.X == x && prev.Y == y && prev.Slots == slots && prev.Free == free && string.Equals(prev.Sig, sig, StringComparison.Ordinal))
            return false;
        _last[entityKey] = cur;
        return true;
    }

    public void ClearTile(int x, int y)
    {
        if (_last.Count == 0) return;
        List<string> drop = null;
        foreach (var kv in _last)
            if (kv.Value.X == x && kv.Value.Y == y) (drop ?? (drop = new List<string>())).Add(kv.Key);
        if (drop != null) foreach (var k in drop) _last.Remove(k);
    }
}
