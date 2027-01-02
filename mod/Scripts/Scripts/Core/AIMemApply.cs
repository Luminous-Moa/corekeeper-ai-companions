using System;
using System.Collections.Generic;
using System.Globalization;

// the work of one transaction: ids of the events made so far, entity cache (dropped with the transaction)
internal sealed class AIMemApply
{
    private readonly AISqlite _c; private readonly long _seq, _now;
    private readonly Dictionary<int, long> _eventIds = new Dictionary<int, long>();
    private readonly HashSet<int> _inserted = new HashSet<int>();   // the records of the batch whose event this transaction made (3.1a-1: rows beside an event only then)
    private readonly Dictionary<string, long> _ent = new Dictionary<string, long>();
    private readonly HashSet<string> _members = new HashSet<string>();
    private readonly Dictionary<int, string> _packages;
    // chatinc: the writer's time line cache and the talk part's chunk (AIMemDb's; none: no cache, the default chunk)
    private readonly AIChatReplay.TimeLineCache _timeLines;
    private readonly int _chunkLines; private readonly long _chunkBytes;
    private readonly Dictionary<(string member, string coordSys, string state, int cellSize), HashSet<long>> _cellsSyncCache;
    private readonly int _cellsChunk; private readonly int _backfillChunk;
    public AIMemApply(AISqlite connection, long seq, long now, Dictionary<int, string> packages, AIChatReplay.TimeLineCache timeLines = null,
        int chunkLines = AIMemDb.TalkChunkLinesDefault, long chunkBytes = AIMemDb.TalkChunkBytesDefault,
        Dictionary<(string member, string coordSys, string state, int cellSize), HashSet<long>> cellsSyncCache = null,
        int cellsChunk = AIMemDb.CellsChunkDefault, int backfillChunk = AIMemDb.BackfillChunkDefault)
    {
        _c = connection; _seq = seq; _now = now; _packages = packages; _timeLines = timeLines;
        _chunkLines = Math.Max(1, chunkLines); _chunkBytes = Math.Max(1, chunkBytes);
        _cellsSyncCache = cellsSyncCache; _cellsChunk = Math.Max(1, cellsChunk); _backfillChunk = Math.Max(1, backfillChunk);
    }

    public void Do(AIMemBatch b, int i)
    {
        switch (b.Records[i])
        {
            case AIMemEvent e: { var r = Event(e); _eventIds[i] = r.id; if (r.change == EventChange.Inserted) _inserted.Add(i); break; }
            case AIMemSession s: Session(s.Member, s.Session, s.StartedUtc, s.Play); break;
            case AIMemGoalRun g: GoalRun(g); break;
            case AIMemChest ch: Chest(ch, _eventIds[ch.EventIndex]); break;
            case AIMemCells ce: Cells(ce, _eventIds[ce.EventIndex]); break;
            case AIMemGrant gt: Grant(gt, _eventIds[gt.EventIndex]); break;
            case AIMemUtterance u: Utterance(u); break;
            case AIMemExposure x: Exposure(x); break;
            case AIMemExit x: Exit(x, _eventIds[x.EventIndex], _inserted.Contains(x.EventIndex)); break;
            case AIMemStation st: Station(st, _eventIds[st.EventIndex]); break;
            case AIMemPlaced pl: Placed(pl, _eventIds[pl.EventIndex], _inserted.Contains(pl.EventIndex)); break;
            case AIMemMarks tm: Marks(tm, _eventIds[tm.EventIndex]); break;
            case AIMemSnapshot sn: Snapshot(sn); break;
            case AIMemTalk tk: Talk(tk); break;
            case AIMemCellsSync cs: CellsSync(cs); break;
            case AIMemExpBackfill bf: ExpBackfill(bf); break;
            case AIMemFind fd: Find(fd, _eventIds[fd.EventIndex]); break;
            case AIMemExpSync es: ExpSync(es); break;
            case AIMemCatalogImport cat: Catalog(cat, _packages.TryGetValue(i, out string text) ? text : null); break;
            default: throw new AIMemInvalid("unknown record " + b.Records[i].GetType().Name);
        }
    }

    private void Member(string m)
    {
        if (m == null || !_members.Add(m)) return;
        _c.Run("INSERT OR IGNORE INTO members(member_id, first_sequence) VALUES(?, ?)", m, _seq);
    }

    private void Session(string m, string sess, long utc, double play)
    {
        if (m == null || string.IsNullOrEmpty(sess)) return;
        Member(m);
        _c.Run("INSERT OR IGNORE INTO play_sessions(member_id, session_id, started_utc, started_play, first_sequence) VALUES(?,?,?,?,?)",
            m, sess, utc == 0 ? (object)null : utc, play < 0 ? (object)null : play, _seq);
    }

    public long Entity(string kind, string scope, string sourceId, string name = null, string staticJson = null)
    {
        string key = kind + "\u001f" + scope + "\u001f" + sourceId;
        if (_ent.TryGetValue(key, out long id))
        {
            // the cache of this transaction: an event's "item:X" may have made X without its number just before the
            // record that knows it (a chest's KindId, a grant) — the number and the conflict check still apply (review 2)
            Created = false;
            if (kind == "object_kind" && staticJson != null) KindNumber(id, staticJson);
            return id;
        }
        id = _c.ScalarLong("SELECT entity_id FROM entities WHERE kind = ? AND scope = ? AND catalog_id = '' AND source_id = ?", -1, kind, scope, sourceId);
        if (id < 0)
        {
            _c.Run("INSERT INTO entities(kind, scope, catalog_id, source_id, name, static_json, created_sequence) VALUES(?,?,'',?,?,?,?)", kind, scope, sourceId, name ?? sourceId, staticJson, _seq);
            id = _c.LastInsertRowId;
            Created = true;
        }
        else
        {
            Created = false;
            if (kind == "object_kind" && staticJson != null) KindNumber(id, staticJson);
        }
        _ent[key] = id;
        return id;
    }
    public bool Created;   // the last Entity call made the row

    // An object kind made earlier without its ObjectID number (an event's "item:X" came first) gets the number when a
    // record knows it (review 2026-11-15), so the catalog's number check has something to compare. A catalog version
    // that linked this kind under ANOTHER number than the game now reports is unlinked there and the conflict named
    // (kind_conflicts_json, kinds_linked): the game and that catalog disagree about the kind (design 3.1, 8.3).
    private readonly HashSet<string> _numbered = new HashSet<string>();   // (entity, number) already checked in this transaction
    private void KindNumber(long id, string staticJson)
    {
        if (!_numbered.Add(id.ToString(CultureInfo.InvariantCulture) + "|" + staticJson)) return;
        long n = _c.ScalarLong("SELECT json_extract(?, '$.object_id')", -1, staticJson);
        if (n <= 0) return;
        _c.Run("UPDATE entities SET static_json = json_set(COALESCE(static_json, '{}'), '$.object_id', ?) WHERE entity_id = ? AND (static_json IS NULL OR json_extract(static_json, '$.object_id') IS NULL)", n, id);
        foreach (var r in _c.Rows("SELECT catalog_id, object_id FROM catalog_nodes WHERE kind_entity = ? AND object_id IS NOT ?", id, n))
        {
            _c.Run("UPDATE catalog_nodes SET kind_entity = NULL WHERE catalog_id = ? AND kind_entity = ?", r[0], id);
            _c.Run(@"UPDATE catalog_versions SET kinds_linked = kinds_linked - 1,
  kind_conflicts_json = json_insert(COALESCE(kind_conflicts_json, '[]'), '$[#]', json_object('kind', (SELECT source_id FROM entities WHERE entity_id = ?1), 'catalog_object_id', ?2, 'recorded_object_id', ?3, 'at_sequence', ?4))
WHERE catalog_id = ?5", id, r[1] == null ? (object)null : long.Parse(r[1], CultureInfo.InvariantCulture), n, _seq, r[0]);
        }
    }

    // "item:CopperBar" and "enemy:X" -> (object_kind, game: one entity per game ObjectID, design 3.2), "area:X" -> (biome, game),
    // "cell:3,4" -> (cell16, world), "player:X" -> (player_name, world: a name, not an account), else (prefix, world)
    private long EntOf(string ent, out string role)
    {
        int k = ent.IndexOf(':');
        string p = k > 0 ? ent.Substring(0, k) : "label", v = k > 0 ? ent.Substring(k + 1) : ent;
        switch (p)
        {
            case "item": role = "object"; return Entity("object_kind", "game", v);
            case "enemy": role = "enemy"; return Entity("object_kind", "game", v);
            case "area": role = "location"; return Entity("biome", "game", v);
            case "cell": role = "location"; return Entity("cell16", "world", v);
            case "player": role = "person"; return Entity("player_name", "world", v);
            default: role = "mention"; return Entity(p, "world", v);
        }
    }

    // a text that is not JSON (a producer's mistake, a NaN) is kept as {"unparsed": text}: a CHECK failure would fail the
    // batch on every retry and, by R1, stop the whole database behind it
    private bool Valid(string j) => string.IsNullOrEmpty(j) || _c.ScalarLong("SELECT json_valid(?)", 0, j) == 1;
    private string Json(string j) => string.IsNullOrEmpty(j) ? "{}" : Valid(j) ? j : "{\"unparsed\":" + AIMemJson.S(j) + "}";

    private bool RunOpen(string member, string run) => member != null && !string.IsNullOrEmpty(run)
        && _c.Scalar("SELECT 1 FROM goal_runs WHERE member_id = ? AND run_id = ? AND start_sequence IS NOT NULL AND outcome IS NULL", member, run) != null;

    internal enum EventChange { Inserted, Existing, Skipped }

    internal (EventChange change, long id) Event(AIMemEvent e)
    {
        if (e.IfRunOpen && !RunOpen(e.Member, e.Run)) return (EventChange.Skipped, -1);   // a run the database never started (or ended): nothing
        Member(e.Member);
        if (e.Session != null) Session(e.Member, e.Session, e.OccurredUtc, e.Play);
        if (e.SourceEventId != 0)
        {
            // the same source event already here (sent in another batch): the one row stays (design 5.4)
            long old = _c.ScalarLong("SELECT event_id FROM events WHERE member_id IS ? AND source = ? AND session_id IS ? AND source_event_id = ?", -1, e.Member, e.Source, e.Session, e.SourceEventId);
            if (old >= 0) return (EventChange.Existing, old);
        }
        _c.Run("INSERT INTO events(scope, member_id, session_id, source, source_event_id, kind, actor, run_id, src, occurred_utc, known_utc, play, committed_sequence, payload_schema, payload_json) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            e.Member == null ? "shared" : "member", e.Member, e.Session, e.Source ?? "mem", e.SourceEventId == 0 ? (object)null : e.SourceEventId, e.Kind, e.Actor, e.Run, e.Src,
            e.OccurredUtc == 0 ? (object)null : e.OccurredUtc, e.KnownUtc == 0 ? (object)null : e.KnownUtc, e.Play < 0 ? (object)null : e.Play, _seq,
            Valid(e.PayloadJson) ? (e.PayloadSchema ?? "mem/1") : "unparsed/1", Json(e.PayloadJson));
        long id = _c.LastInsertRowId;
        int ord = 0;
        using (var ins = _c.Prepare("INSERT INTO event_entities(event_id, ord, entity_id, role) VALUES(?,?,?,?)"))
        {
            if (!string.IsNullOrEmpty(e.Run) && e.Member != null)
            {
                long run = Entity("goal_run", "member:" + e.Member, e.Run);
                ins.Again().Bind(1, id).Bind(2, ord++).Bind(3, run).Bind(4, "goal_run").Step();
            }
            foreach (var x in e.Ents)
            {
                if (string.IsNullOrEmpty(x)) continue;
                long ent = EntOf(x, out string role);
                ins.Again().Bind(1, id).Bind(2, ord++).Bind(3, ent).Bind(4, role).Step();
            }
        }
        // B2 (design v2 3.1a-1, 3.2 W1): an experience event's place, about, plan steps and zone — only for a row this
        // transaction made (Existing / Skipped above never get here, so a resent event adds nothing twice)
        if (e.Source == "exp") Derive(id, e.Member, e.Kind, e.Ents, e.PayloadJson, ord, people: true);
        return (EventChange.Inserted, id);
    }

    // AIMemRules on one experience event, written as rows beside it: event_places (its committed_sequence = the event's,
    // this transaction's), and the about / plan_step / zone roles after its entity rows (ord on from ord). Nothing when the
    // payload is not JSON. The 3 -> 4 fill calls it too (with each old event's sequence). people: the people there (d.with) too, a
    // nearby / nearby_host role each in the order written.
    internal void Derive(long eventId, string member, string kind, IList<string> ents, string dJson, int ord, bool people = false)
    {
        var r = AIMemRules.Derive(kind, ents, dJson, KindOfNumber);
        if (r == null) return;
        if (r.Place != null)
        {
            var p = r.Place;
            _c.Run("INSERT INTO event_places(event_id, member_id, coord_sys, x, y, tile_how, cx, cy, cell_how, committed_sequence) VALUES(?,?,'world',?,?,?,?,?,?,?)",
                eventId, member, Num(p.X), Num(p.Y), p.TileHow, Num(p.Cx), Num(p.Cy), p.CellHow, _seq);
        }
        if (r.About.Count == 0 && r.PlanSteps.Count == 0 && (r.Zone == null || member == null) && (!people || r.With.Count == 0)) return;
        using (var ins = _c.Prepare("INSERT INTO event_entities(event_id, ord, entity_id, role) VALUES(?,?,?,?)"))
        {
            foreach (var a in r.About)
            {
                string scope = a.Kind == "object_kind" || a.Kind == "biome" ? "game" : "world";   // as EntOf: player names and mentions are the world's
                ins.Again().Bind(1, eventId).Bind(2, ord++).Bind(3, Entity(a.Kind, scope, a.Source)).Bind(4, "about").Step();
            }
            foreach (var k in r.PlanSteps) ins.Again().Bind(1, eventId).Bind(2, ord++).Bind(3, Entity("goal_key", "game", k)).Bind(4, "plan_step").Step();
            if (r.Zone != null && member != null) ins.Again().Bind(1, eventId).Bind(2, ord++).Bind(3, Entity("avoid_zone", "member:" + member, r.Zone)).Bind(4, "zone").Step();
            if (people) foreach (var n in r.With) ins.Again().Bind(1, eventId).Bind(2, ord++).Bind(3, Entity("player_name", "world", AIMemRules.NearbyName(n))).Bind(4, AIMemRules.NearbyRole(n)).Step();
        }
    }

    // a whole number as an integer (the INTEGER columns), another as it is (the JS keeps 3.5 as 3.5), none as NULL
    private static object Num(double? v) => !v.HasValue ? null : v.Value == Math.Floor(v.Value) && Math.Abs(v.Value) < 9e15 ? (object)(long)v.Value : v.Value;

    // o:<n> of an about key: the object kind whose ObjectID number is n (a record or the catalog told it: static_json);
    // the first made when (wrongly) two have it. Not there (B2 review S1: an object kind made by an event's item:X before the
    // catalog was imported keeps static_json NULL — the import links it by catalog_nodes.kind_entity only): the active
    // catalog's object node of that number, its linked kind (else its name). Null: not known (the key stays a mention)
    private string KindOfNumber(long n) => _c.Scalar("SELECT source_id FROM entities WHERE kind = 'object_kind' AND scope = 'game' AND catalog_id = '' AND json_extract(static_json, '$.object_id') = ? ORDER BY entity_id LIMIT 1", n)
        ?? _c.Scalar(@"SELECT COALESCE((SELECT e.source_id FROM entities e WHERE e.entity_id = n.kind_entity), n.name) FROM catalog_nodes n
WHERE n.catalog_id = (SELECT active_catalog FROM database_meta WHERE id = 1) AND n.node_type = 'o' AND n.object_id = ? AND COALESCE(n.name, '') <> '' LIMIT 1", n);

    private long? EventIdOf(AIMemGoalRun g)
    {
        if (g.EventIndex < 0) return null;
        return _eventIds.TryGetValue(g.EventIndex, out long id) && id >= 0 ? id : (long?)null;
    }

    private void GoalRun(AIMemGoalRun g) => GoalRun(g, EventIdOf(g), g.EventIndex >= 0 && _inserted.Contains(g.EventIndex));

    private void GoalRun(AIMemGoalRun g, long? evId, bool evInserted)
    {
        if (g.IfRunOpen && !RunOpen(g.Member, g.RunId)) return;
        Member(g.Member);
        object ev = evId.HasValue ? (object)evId.Value : null;
        object target = string.IsNullOrEmpty(g.Item) ? null : (object)Entity("object_kind", "game", g.Item);
        Entity("goal_run", "member:" + g.Member, g.RunId);
        _c.Run("INSERT OR IGNORE INTO goal_runs(member_id, run_id) VALUES(?, ?)", g.Member, g.RunId);
        if (g.Phase == "start")
            _c.Run("UPDATE goal_runs SET goal_key=?, goal_kind=?, target_entity=?, to_name=?, source=?, source_raw=?, count=?, start_event=?, start_sequence=? WHERE member_id=? AND run_id=? AND start_sequence IS NULL",
                g.Key, g.GoalKind, target, string.IsNullOrEmpty(g.To) ? null : g.To, g.Source, g.SourceRaw, g.Count, ev, _seq, g.Member, g.RunId);
        else if (g.Phase == "continue")
            _c.Run("UPDATE goal_runs SET continues = continues + 1, count = ?, source = COALESCE(?, source), source_raw = COALESCE(?, source_raw) WHERE member_id=? AND run_id=? AND outcome IS NULL",
                g.Count, g.Source, g.SourceRaw, g.Member, g.RunId);
        else if (g.Phase == "end")
        {
            // a run ends once (goals.jsonl: an ended run is never written twice); -1 stays -1 (not known, not 0)
            int ended = _c.Run("UPDATE goal_runs SET outcome=?, cls=?, cause=?, got=?, took=?, moved=?, summary_json=?, end_event=?, end_sequence=?, goal_key=COALESCE(goal_key, ?), goal_kind=COALESCE(goal_kind, ?), target_entity=COALESCE(target_entity, ?), source=COALESCE(source, ?) WHERE member_id=? AND run_id=? AND outcome IS NULL",
                g.Outcome ?? "unknown", g.Cls, g.Cause, g.Got, g.Took, g.Moved, string.IsNullOrEmpty(g.SummaryJson) ? null : Json(g.SummaryJson), ev, _seq, g.Key, g.GoalKind, target, g.Source, g.Member, g.RunId);
            if (ended == 1 && g.NearbyKnown && ev != null && evInserted) Nearby(g, (long)ev);
        }
        else throw new AIMemInvalid("goal run phase " + g.Phase);
    }

    // 기억 SQLite B3 W2 (design v2 2.2 nearby, 3.1a-1, v3 2.1 W2): the people near at the end — goal_runs.nearby_known 1 and,
    // on the end's event (made by this transaction: a resent end adds nothing), one nearby role per person after its other
    // rows, nearest first: the player_name entity of the name without the "(AI)" / "(호스트)" AITeammates puts after it (the
    // same entity as the events' player:<name>). A run that did not end here (ended before, skipped) gets nothing.
    // 묶음④ (bundle-3 review 중요-1, HEAD decision): the role says who was the host at that moment — nearby_host for the
    // "(호스트)" name, nearby for an AI (AIMemRules.NearbyRole); a reader takes both by role LIKE 'nearby%'.
    private void Nearby(AIMemGoalRun g, long endEvent)
    {
        _c.Run("UPDATE goal_runs SET nearby_known = 1 WHERE member_id = ? AND run_id = ?", g.Member, g.RunId);
        int ord = NextOrd(endEvent);
        var seen = new HashSet<string>();
        using (var ins = _c.Prepare("INSERT INTO event_entities(event_id, ord, entity_id, role) VALUES(?,?,?,?)"))
            foreach (var n in g.Nearby)
            {
                string name = AIMemRules.NearbyName(n);
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
                ins.Again().Bind(1, endEvent).Bind(2, ord++).Bind(3, Entity("player_name", "world", name)).Bind(4, AIMemRules.NearbyRole(n)).Step();
            }
    }

    // a chest / station node no observation names yet (made by its object_placed event): its first look is still the first
    private bool Unseen(long entity) => _c.ScalarLong("SELECT EXISTS(SELECT 1 FROM observations WHERE member_id IN (SELECT member_id FROM members) AND entity_id = ?)", 0, entity) == 0;   // by any member (as Created); per member for ix_obs_entity

    // the ord after an event's rows (its goal_run, ents and derived roles)
    private int NextOrd(long eventId) => (int)_c.ScalarLong("SELECT COALESCE(MAX(ord) + 1, 0) FROM event_entities WHERE event_id = ?", 0, eventId);

    private void Chest(AIMemChest ch, long evidence)
    {
        Member(ch.Member);
        string occ = $"tile:{ch.X},{ch.Y}";
        long? ent = null; string identity = "first"; object altOf = null; long otherEnt = -1;
        if (ch.Aspect == "absence")
        {
            // the tile seen without the chest: about the instance this member last saw there (none: the tile alone)
            var last = _c.Rows("SELECT entity_id FROM v_chest_obs WHERE member_id = ? AND occupancy_key = ? AND aspect <> 'absence' ORDER BY observation_id DESC LIMIT 1", ch.Member, occ);
            if (last.Count == 1 && last[0][0] != null) ent = long.Parse(last[0][0], CultureInfo.InvariantCulture);
            identity = "session";
        }
        else
        {
            long kind = Entity("object_kind", "game", ch.KindName ?? "", null, ch.KindId != 0 ? $"{{\"object_id\":{ch.KindId}}}" : null);
            ent = Entity("chest", "world", ch.InstanceKey, ch.KindName);
            bool made = Created || Unseen(ent.Value);   // B3 W7: an object_placed event may have made the node a moment before its first look
            _c.Run("INSERT OR IGNORE INTO entity_links(member_id, from_entity, relation, to_entity, committed_sequence) VALUES('', ?, 'instance_of', ?, ?)", ent.Value, kind, _seq);
            if (!made) identity = "session";
            else
            {
                var last = _c.Rows("SELECT observation_id, aspect, entity_id FROM v_chest_obs WHERE member_id = ? AND occupancy_key = ? ORDER BY observation_id DESC LIMIT 1", ch.Member, occ);
                if (last.Count == 1)
                {
                    if (last[0][1] == "absence") identity = "after_absence";
                    else if (last[0][2] != null && long.Parse(last[0][2], CultureInfo.InvariantCulture) != ent.Value)
                    {
                        identity = "unconfirmed";
                        otherEnt = long.Parse(last[0][2], CultureInfo.InvariantCulture);
                        altOf = _c.ScalarLong("SELECT MAX(observation_id) FROM observations WHERE member_id = ? AND entity_id = ?", -1, ch.Member, otherEnt);
                    }
                }
            }
        }
        _c.Run("INSERT INTO observations(member_id, entity_id, aspect, evidence_event, observed_utc, complete, via, coord_sys, x, y, occupancy_key, identity, alt_of, slots, free, committed_sequence) VALUES(?,?,?,?,?,?,?,'world',?,?,?,?,?,?,?,?)",
            ch.Member, ent.HasValue ? (object)ent.Value : null, ch.Aspect, evidence, ch.ObservedUtc, ch.Complete, ch.Via, ch.X, ch.Y, occ, identity, altOf,
            ch.Slots < 0 ? (object)null : ch.Slots, ch.Free < 0 ? (object)null : ch.Free, _seq);
        long oid = _c.LastInsertRowId;
        if (otherEnt >= 0)
            _c.Run("INSERT OR IGNORE INTO entity_links(member_id, from_entity, relation, to_entity, evidence_observation, committed_sequence) VALUES(?, ?, 'same_occupancy_unconfirmed', ?, ?, ?)", ch.Member, ent.Value, otherEnt, oid, _seq);
        if (ch.Aspect != "contents") return;
        using (var ins = _c.Prepare("INSERT INTO observation_items(observation_id, slot, kind_entity, amount) VALUES(?,?,?,?)"))
            for (int i = 0; i < ch.Items.Count; i++)
            {
                int oidNum = i < ch.ItemIds.Count ? ch.ItemIds[i] : 0;
                long kind = Entity("object_kind", "game", ch.Items[i].Key, null, oidNum != 0 ? $"{{\"object_id\":{oidNum}}}" : null);
                ins.Again().Bind(1, oid).Bind(2, i).Bind(3, kind).Bind(4, ch.Items[i].Value).Step();
            }
    }

    // 기억 SQLite B3 W8 (design v2 2.2 exit, 3.2 W8): an exit_result's exit node (the role exit after its rows) and its place
    // (the gate tile from the payload, its 16-tile cell from that tile). Only beside an event this transaction made.
    private void Exit(AIMemExit x, long evidence, bool inserted)
    {
        if (!inserted || x.Member == null) return;
        Member(x.Member);
        long ent = Entity("exit", "world", x.Key);
        _c.Run("INSERT INTO event_entities(event_id, ord, entity_id, role) VALUES(?,?,?,'exit')", evidence, NextOrd(evidence), ent);
        _c.Run("INSERT INTO event_places(event_id, member_id, coord_sys, x, y, tile_how, cx, cy, cell_how, committed_sequence) VALUES(?,?,'world',?,?,'d.tile',?,?,'tile',?)",
            evidence, x.Member, x.X, x.Y, (long)Math.Floor(x.X / 16.0), (long)Math.Floor(x.Y / 16.0), _seq);
    }

    // 기억 SQLite B3 W7 (design v2 2.2 placed, 3.2 W7): an object_placed event's object — the chest / station node of this
    // play's instance (instance_of its kind) by the role placed. Only beside an event this transaction made.
    private void Placed(AIMemPlaced p, long evidence, bool inserted)
    {
        if (!inserted) return;
        Member(p.Member);
        long kind = Entity("object_kind", "game", p.KindName ?? "", null, p.KindId != 0 ? $"{{\"object_id\":{p.KindId}}}" : null);
        long ent = Entity(p.Object, "world", p.InstanceKey, p.KindName);
        _c.Run("INSERT OR IGNORE INTO entity_links(member_id, from_entity, relation, to_entity, committed_sequence) VALUES('', ?, 'instance_of', ?, ?)", ent, kind, _seq);
        _c.Run("INSERT INTO event_entities(event_id, ord, entity_id, role) VALUES(?,?,?,'placed')", evidence, NextOrd(evidence), ent);
    }

    // 기억 SQLite B3 W7 / B4 W6 (design v2 2.1 station, 3.2 W6): one look at a station, as Chest() for a chest (the same
    // occupancy and identity rules R3, v_station_obs in place of v_chest_obs), without contents. An absence is of the instance
    // of that kind this member last saw at the tile; none known: no observation (an absence without a station instance would
    // read as a chest tile's absence in v_chest_obs — design-v3 B2 note 8).
    private void Station(AIMemStation st, long evidence)
    {
        Member(st.Member);
        string occ = $"tile:{st.X},{st.Y}";
        long? ent = null; string identity = "first"; object altOf = null; long otherEnt = -1;
        if (st.Aspect == "absence")
        {
            if (st.Via == "purge")
            {
                // Purge clears a tile only when the newest station observation on that tile is still that kind (never hides a real station on top).
                var top = _c.Rows(@"SELECT o.entity_id, o.aspect, k.source_id FROM v_station_obs o
LEFT JOIN entity_links l ON l.from_entity = o.entity_id AND l.relation = 'instance_of' AND l.member_id = ''
LEFT JOIN entities k ON k.entity_id = l.to_entity AND k.kind = 'object_kind'
WHERE o.member_id = ? AND o.occupancy_key = ? ORDER BY o.observation_id DESC LIMIT 1", st.Member, occ);
                if (top.Count != 1 || top[0][0] == null || top[0][1] == "absence" || top[0][2] != (st.KindName ?? "")) return;
                ent = long.Parse(top[0][0], CultureInfo.InvariantCulture);
                identity = "session";
            }
            else
            {
                var last = _c.Rows(@"SELECT o.entity_id FROM v_station_obs o JOIN entity_links l ON l.from_entity = o.entity_id AND l.relation = 'instance_of'
JOIN entities k ON k.entity_id = l.to_entity AND k.kind = 'object_kind' AND k.source_id = ?
WHERE o.member_id = ? AND o.occupancy_key = ? AND o.aspect <> 'absence' ORDER BY o.observation_id DESC LIMIT 1", st.KindName ?? "", st.Member, occ);
                if (last.Count != 1 || last[0][0] == null) return;
                ent = long.Parse(last[0][0], CultureInfo.InvariantCulture);
                identity = "session";
            }
        }
        else
        {
            long kind = Entity("object_kind", "game", st.KindName ?? "", null, st.KindId != 0 ? $"{{\"object_id\":{st.KindId}}}" : null);
            ent = Entity("station", "world", st.InstanceKey, st.KindName);
            bool made = Created || Unseen(ent.Value);
            _c.Run("INSERT OR IGNORE INTO entity_links(member_id, from_entity, relation, to_entity, committed_sequence) VALUES('', ?, 'instance_of', ?, ?)", ent.Value, kind, _seq);
            if (!made) identity = "session";
            else
            {
                var last = _c.Rows("SELECT observation_id, aspect, entity_id FROM v_station_obs WHERE member_id = ? AND occupancy_key = ? ORDER BY observation_id DESC LIMIT 1", st.Member, occ);
                if (last.Count == 1)
                {
                    if (last[0][1] == "absence") identity = "after_absence";
                    else if (last[0][2] != null && long.Parse(last[0][2], CultureInfo.InvariantCulture) != ent.Value
                        && SameKind(long.Parse(last[0][2], CultureInfo.InvariantCulture), kind))
                    {
                        // 묶음④ (bundle-3 review 사소-2, HEAD decision): the same station kind only — another kind on the tile is
                        // another object, never "maybe the same one under a new key"; its look stays first
                        identity = "unconfirmed";
                        otherEnt = long.Parse(last[0][2], CultureInfo.InvariantCulture);
                        altOf = _c.ScalarLong("SELECT MAX(observation_id) FROM observations WHERE member_id = ? AND entity_id = ?", -1, st.Member, otherEnt);
                    }
                }
            }
        }
        _c.Run("INSERT INTO observations(member_id, entity_id, aspect, evidence_event, observed_utc, complete, via, coord_sys, x, y, occupancy_key, identity, alt_of, committed_sequence) VALUES(?,?,?,?,?,1,?,'world',?,?,?,?,?,?)",
            st.Member, ent.Value, st.Aspect, evidence, st.ObservedUtc, st.Via, st.X, st.Y, occ, identity, altOf, _seq);
        if (otherEnt >= 0)
            _c.Run("INSERT OR IGNORE INTO entity_links(member_id, from_entity, relation, to_entity, evidence_observation, committed_sequence) VALUES(?, ?, 'same_occupancy_unconfirmed', ?, ?, ?)", st.Member, ent.Value, otherEnt, _c.LastInsertRowId, _seq);
    }

    // an instance's kind (its instance_of link) is this object kind
    private bool SameKind(long instance, long kind) => _c.ScalarLong("SELECT EXISTS(SELECT 1 FROM entity_links WHERE member_id = '' AND from_entity = ? AND relation = 'instance_of' AND to_entity = ?)", 0, instance, kind) == 1;

    // 희귀 자연 채집물 (design work/2026-11/2026-11-23-희귀채집물/design.md 3.1): one look at a rare natural find. The node is the
    // kind at its base tile (the same in every play: no session identity); identity first for this member's first look, after_absence
    // after its absence, else stable. A presence's span is its footprint; an absence takes the span of this member's last
    // presence of it (1x1 when none). occupancy_key "find:<ObjectID>:<x>,<y>" (never a chest or station tile key: their views
    // read entities of their own kind only).
    // via (B11): in_view (a look of the game) or attach_snapshot (the attach snapshot's find, SnapFind)
    private void Find(AIMemFind f, long evidence, string via = "in_view")
    {
        Member(f.Member);
        long kind = Entity("object_kind", "game", f.KindName ?? "", null, f.KindId != 0 ? $"{{\"object_id\":{f.KindId}}}" : null);
        long ent = Entity("find", "world", $"{f.KindId}:{f.X},{f.Y}", f.KindName);
        _c.Run("INSERT OR IGNORE INTO entity_links(member_id, from_entity, relation, to_entity, committed_sequence) VALUES('', ?, 'instance_of', ?, ?)", ent, kind, _seq);
        string occ = AIMemFeed.FindKey(f.KindId, f.X, f.Y);
        var last = _c.Rows("SELECT aspect, span_w, span_h FROM observations WHERE member_id = ? AND entity_id = ? ORDER BY observation_id DESC LIMIT 1", f.Member, ent);
        string identity = last.Count == 0 ? "first" : last[0][0] == "absence" ? "after_absence" : "stable";
        long w = f.W, h = f.H;
        if (f.Aspect == "absence")
        {
            var lp = _c.Rows("SELECT span_w, span_h FROM observations WHERE member_id = ? AND entity_id = ? AND aspect = 'presence' ORDER BY observation_id DESC LIMIT 1", f.Member, ent);
            w = lp.Count == 1 ? long.Parse(lp[0][0], CultureInfo.InvariantCulture) : 1; h = lp.Count == 1 ? long.Parse(lp[0][1], CultureInfo.InvariantCulture) : 1;
            if (identity == "after_absence") identity = "stable";
        }
        _c.Run("INSERT INTO observations(member_id, entity_id, aspect, evidence_event, observed_utc, complete, via, coord_sys, x, y, span_w, span_h, occupancy_key, identity, committed_sequence) VALUES(?,?,?,?,?,1,?,'world',?,?,?,?,?,?,?)",
            f.Member, ent, f.Aspect, evidence, f.ObservedUtc, via, f.X, f.Y, w, h, occ, identity, _seq);
    }

    // 기억 SQLite B4 W4 W5 (design v2 2.3 tile_marks, 3.2 W4 W5): the member's ore / water / farm tiles, a projection upserted
    // per tile with this batch's evidence event. present / seen: the tile is there now — first_* when the row is made,
    // change_* when it is made or its state or ore kind changes, last_seen_* always (what / tileset as seen). gone: state gone
    // and change_* (a row the database never had is made gone: the game forgot a tile it knew from before the attach); its
    // kind and last_seen stay.
    private void Marks(AIMemMarks tm, long evidence)
    {
        Member(tm.Member);
        using (var up = _c.Prepare(@"INSERT INTO tile_marks(member_id, coord_sys, mark, x, y, what_entity, tileset, state, first_event, first_sequence, first_utc, change_event, change_sequence, change_utc, last_seen_utc, last_seen_sequence)
VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, 'present', ?8, ?9, ?10, ?8, ?9, ?10, ?10, ?9)
ON CONFLICT(member_id, coord_sys, mark, x, y) DO UPDATE SET
  change_event = CASE WHEN state <> 'present' OR what_entity IS NOT excluded.what_entity THEN excluded.change_event ELSE change_event END,
  change_sequence = CASE WHEN state <> 'present' OR what_entity IS NOT excluded.what_entity THEN excluded.change_sequence ELSE change_sequence END,
  change_utc = CASE WHEN state <> 'present' OR what_entity IS NOT excluded.what_entity THEN excluded.change_utc ELSE change_utc END,
  state = 'present', what_entity = excluded.what_entity, tileset = COALESCE(excluded.tileset, tileset),
  last_seen_utc = excluded.last_seen_utc, last_seen_sequence = excluded.last_seen_sequence"))
        using (var gone = _c.Prepare(@"INSERT INTO tile_marks(member_id, coord_sys, mark, x, y, what_entity, tileset, state, first_event, first_sequence, first_utc, change_event, change_sequence, change_utc)
VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, 'gone', ?8, ?9, ?10, ?8, ?9, ?10)
ON CONFLICT(member_id, coord_sys, mark, x, y) DO UPDATE SET state = 'gone', change_event = excluded.change_event, change_sequence = excluded.change_sequence, change_utc = excluded.change_utc
WHERE state <> 'gone'"))
            foreach (var i in tm.Items)
            {
                object what = null;
                if (!string.IsNullOrEmpty(i.What)) what = Entity("object_kind", "game", i.What, null, i.WhatId != 0 ? $"{{\"object_id\":{i.WhatId}}}" : null);
                var st = i.State == "gone" ? gone : up;
                st.Again().Bind(1, tm.Member).Bind(2, tm.CoordSys ?? "world").Bind(3, tm.Mark).Bind(4, i.X).Bind(5, i.Y).Bind(6, what).Bind(7, i.Tileset < 0 ? null : (object)i.Tileset)
                  .Bind(8, evidence).Bind(9, _seq).Bind(10, tm.ObservedUtc).Step();
            }
    }

    // 기억 SQLite B6 W12 (design v2 3.2 W12, 8 Q1; design-v3 2.1 W12): what the game held at the attach, as one state_snapshot
    // event (source mem, payload mem.snapshot/1 {part, first, held{…}, written{…}}) and, with it as evidence, only what the
    // database's current state lacks or holds otherwise — first: no state_snapshot of this part for the member yet in this
    // database (its generation): everything goes in; after that the differences only. Additions only: what the game no
    // longer holds is never taken out here (a real absence does that).
    // - tile_marks: a tile with no row: present, first / change / last seen at the game's time (Seen); a row gone or of
    //   another ore kind: present again, change_* this event — unless the database's change is newer than Seen (it saw the
    //   tile since); present with the same kind: nothing.
    // - stations / chests: none of that kind current on the tile (latest row of v_station_obs / v_chest_obs and instance_of) and the
    //   tile's newest observation not newer than the game's time for it (묶음④ review 사소-1, the tiles' rule): an
    //   observation via attach_snapshot of the instance snap:<kind>@x,y (the R3 rules of Station / Chest: a later look by an
    //   ECS key on the tile is unconfirmed, never added); a chest whose contents were read: contents at that time, else
    //   presence; placed (memory.json's): the placed role on this event.
    // - avoid zones: a zone whose newest zone event is not an avoid_set of the same radius and why: an avoid_set event of
    //   source mem (payload as the exp event's + snapshot:true; its place and zone role by AIMemRules.Derive as for exp).
    private void Snapshot(AIMemSnapshot s)
    {
        Member(s.Member);
        bool first = _c.ScalarLong("SELECT EXISTS(SELECT 1 FROM events WHERE member_id = ? AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = ? AND json_extract(payload_json, '$.live') IS NULL)", 0, s.Member, s.Part) == 0;   // (a live part, B11 R5, is not an attach's)
        int ores = 0, water = 0, farm = 0, stations = 0, chests = 0;
        foreach (var t in s.Tiles) { if (t.Mark == "ore") ores++; else if (t.Mark == "water") water++; else farm++; }
        foreach (var t in s.Things) { if (t.Object == "chest") chests++; else stations++; }
        string held = $"{{\"ore\":{ores},\"water\":{water},\"farm\":{farm},\"station\":{stations},\"chest\":{chests},\"zone\":{s.Zones.Count}";
        string extra = "";
        if (s.Part == "memory")
        {
            held += $",\"find\":{s.Finds.Count},\"nodamage\":{s.NoDamage.Count}";
            extra = ",\"finds_kept\":" + (s.FindsKept ? "true" : "false");
        }
        else if (s.Part == "travel")
        {
            int heldSeen = s.Seen.Count > 0 ? s.Seen.Count / 2 : s.HeldSeenCells;
            held += $",\"exit\":{s.Exits.Count},\"seen\":{heldSeen}";
            var sb = new System.Text.StringBuilder(",\"exits\":[");
            for (int i = 0; i < s.Exits.Count; i++)
            {
                var x = s.Exits[i];
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(AIMemJson.S(x.Key)).Append(',').Append(AIMemJson.S(x.Outcome ?? "")).Append(',').Append(x.Steps.ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(x.Visits.ToString(CultureInfo.InvariantCulture)).Append(',').Append(x.Seq.ToString(CultureInfo.InvariantCulture)).Append(']');
            }
            sb.Append("],\"exit_seq\":").Append(s.ExitSeq.ToString(CultureInfo.InvariantCulture));
            extra = sb.ToString();
        }
        held += "}";
        long ev = Event(new AIMemEvent
        {
            Member = s.Member, Source = "mem", Kind = "state_snapshot", Src = "game", OccurredUtc = s.Utc, KnownUtc = s.Utc, PayloadSchema = "mem.snapshot/1",
            PayloadJson = $"{{\"part\":{AIMemJson.S(s.Part)},\"first\":{(first ? "true" : "false")}{(s.Live ? ",\"live\":true" : "")},\"held\":{held}{extra}}}",
        }).id;
        int wTiles = SnapTiles(s, ev), wThings = 0, wZones = 0;
        foreach (var t in s.Things) if (SnapThing(s.Member, t, ev)) wThings++;
        wThings += SnapPurgeStations(s, ev);
        foreach (var z in s.Zones) if (SnapZone(s.Member, z, s.Utc, s.Live)) wZones++;
        string written = $"{{\"tiles\":{wTiles},\"objects\":{wThings},\"zones\":{wZones}";
        if (s.Part == "memory")
        {
            int wFinds = 0, wNoDmg = 0;
            foreach (var f in s.Finds) if (SnapFind(s.Member, f, ev)) wFinds++;
            foreach (var n in s.NoDamage) if (SnapNoDamage(s.Member, n, s.Utc)) wNoDmg++;
            written += $",\"finds\":{wFinds},\"nodamage\":{wNoDmg}";
        }
        else if (s.Part == "travel")
        {
            int wCells = SnapCells(s.Member, "seen", s.Seen, ev, s.Utc, s.CellSize);
            written += $",\"cells\":{wCells}";
        }
        _c.Run("UPDATE events SET payload_json = json_set(payload_json, '$.written', json(?)) WHERE event_id = ?", written + "}", ev);
    }

    // B11 (design 2.2-a): a rare find the game holds — nothing when the database's newest look at that find node for this
    // member is a presence (it knows it) or newer than the game's Seen (it looked since: 묶음④ 사소-1's rule); else presence
    // looks via attach_snapshot at First (identity first / after_absence) and at Seen (stable) — one when they are the same —
    // so the reader's "now" (first presence after the last absence, newest presence) gives the game's First and Seen.
    private bool SnapFind(string member, AIMemSnapshot.FindSnap f, long ev)
    {
        if (string.IsNullOrEmpty(f.KindName) || f.KindId <= 0) return false;
        var last = _c.Rows(@"SELECT o.aspect, o.observed_utc FROM entities e JOIN observations o ON o.entity_id = e.entity_id
WHERE e.kind = 'find' AND e.scope = 'world' AND e.catalog_id = '' AND e.source_id = ? AND o.member_id = ? ORDER BY o.observation_id DESC LIMIT 1", $"{f.KindId}:{f.X},{f.Y}", member);
        if (last.Count == 1 && (last[0][0] == "presence" || (last[0][1] != null && long.Parse(last[0][1], CultureInfo.InvariantCulture) > f.Seen))) return false;
        int w = Math.Max(1, f.W), h = Math.Max(1, f.H);
        Find(new AIMemFind { Member = member, KindName = f.KindName, KindId = f.KindId, X = f.X, Y = f.Y, W = w, H = h, Aspect = "presence", ObservedUtc = f.First }, ev, "attach_snapshot");
        if (f.Seen != f.First) Find(new AIMemFind { Member = member, KindName = f.KindName, KindId = f.KindId, X = f.X, Y = f.Y, W = w, H = h, Aspect = "presence", ObservedUtc = f.Seen }, ev, "attach_snapshot");
        return true;
    }

    // B11 (design 2.2-b): an object the game remembers hitting without damage — a no_damage event (source mem, mem.nodamage/1
    // {object, id, tile, seen, snapshot}) unless one of the same (id, tile) is there with occurred_utc >= Seen
    private bool SnapNoDamage(string member, AIMemSnapshot.NoDamageSnap n, long utc)
    {
        if (_c.ScalarLong(@"SELECT EXISTS(SELECT 1 FROM events WHERE member_id = ? AND source = 'mem' AND kind = 'no_damage' AND json_extract(payload_json, '$.id') = ?
  AND json_extract(payload_json, '$.tile[0]') = ? AND json_extract(payload_json, '$.tile[1]') = ? AND occurred_utc >= ?)", 0, member, n.KindId, n.X, n.Y, n.Seen) == 1) return false;
        NoDamageEvent(member, n.KindName, n.KindId, n.X, n.Y, n.Seen, true);
        return true;
    }

    internal static string NoDamageJson(string kindName, int kindId, int x, int y, long seen, bool snapshot)
        => "{\"object\":" + AIMemJson.S(kindName ?? "") + ",\"id\":" + kindId.ToString(CultureInfo.InvariantCulture) + ",\"tile\":[" + x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture)
           + "],\"seen\":" + seen.ToString(CultureInfo.InvariantCulture) + (snapshot ? ",\"snapshot\":true" : "") + "}";

    private void NoDamageEvent(string member, string kindName, int kindId, int x, int y, long seen, bool snapshot)
    {
        var e = new AIMemEvent { Member = member, Source = "mem", Kind = "no_damage", Src = "game", OccurredUtc = seen, KnownUtc = seen, PayloadSchema = "mem.nodamage/1", PayloadJson = NoDamageJson(kindName, kindId, x, y, seen, snapshot) };
        if (!string.IsNullOrEmpty(kindName)) e.Ents.Add("item:" + kindName);
        Event(e);
    }

    private HashSet<long> LoadExistingCells(string member, string coordSys, int cellSize, string state)
    {
        long cnt = _c.ScalarLong("SELECT COUNT(*) FROM spatial_cells WHERE member_id = ? AND coord_sys = ? AND cell_size = ? AND state = ?", 0, member, coordSys, cellSize, state);
        if (cnt <= 0) return new HashSet<long>();
        var have = new HashSet<long>((int)Math.Min(cnt, int.MaxValue));
        using (var sel = _c.Prepare("SELECT cx, cy FROM spatial_cells WHERE member_id = ? AND coord_sys = ? AND cell_size = ? AND state = ?"))
        {
            sel.Bind(1, member).Bind(2, coordSys).Bind(3, cellSize).Bind(4, state);
            while (sel.Step())
                have.Add(((long)(int)sel.Long(0) << 32) ^ (uint)(int)sel.Long(1));
        }
        return have;
    }

    private bool LastCellsSyncPending(string member) => _c.ScalarLong(
        "SELECT COALESCE((SELECT json_extract(payload_json, '$.done') = 0 FROM events WHERE scope = 'member' AND member_id = ? AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'travel_cells' ORDER BY event_id DESC LIMIT 1), 0)",
        0, member) == 1;

    private void CloseCellsSyncPending(AIMemCellsSync cs, int next, int total)
    {
        Event(new AIMemEvent
        {
            Member = cs.Member, Source = "mem", Kind = "state_snapshot", Src = "game", OccurredUtc = cs.Utc, KnownUtc = cs.Utc, PayloadSchema = "mem.snapshot/1",
            PayloadJson = $"{{\"part\":\"travel_cells\",\"offset\":{cs.Offset},\"next\":{next},\"total\":{total},\"done\":true,\"written\":{{\"cells\":0}}}}",
        });
    }

    private int InsertMissingCells(string member, string coordSys, string state, List<int> missing, long ev, long utc, int cellSize)
    {
        if (missing.Count < 2) return 0;
        long before = _c.ScalarLong("SELECT total_changes()", 0);
        using (var ins = _c.Prepare(@"INSERT INTO spatial_cells(member_id, coord_sys, cell_size, cx, cy, state, first_event, last_event, first_sequence, last_sequence, first_utc, last_utc)
VALUES(?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(member_id, coord_sys, cell_size, cx, cy, state) DO NOTHING"))
            for (int i = 0; i + 1 < missing.Count; i += 2)
                ins.Again().Bind(1, member).Bind(2, coordSys).Bind(3, cellSize).Bind(4, missing[i]).Bind(5, missing[i + 1]).Bind(6, state).Bind(7, ev).Bind(8, ev).Bind(9, _seq).Bind(10, _seq).Bind(11, utc).Bind(12, utc).Step();
        return (int)(_c.ScalarLong("SELECT total_changes()", before) - before);
    }

    // Observed tile coordinates the travel snapshot holds that the database lacks; additions only (pre-diffed via covering index).
    private int SnapCells(string member, string state, List<int> cells, long ev, long utc, int cellSize)
    {
        if (cells.Count < 2) return 0;
        var have = LoadExistingCells(member, "world", cellSize, state);
        var missing = new List<int>();
        for (int i = 0; i + 1 < cells.Count; i += 2)
        {
            int x = cells[i], y = cells[i + 1];
            long k = ((long)x << 32) ^ (uint)y;
            if (have.Add(k)) { missing.Add(x); missing.Add(y); }
        }
        return InsertMissingCells(member, "world", state, missing, ev, utc, cellSize);
    }

    // Chunked attach sync of observed cells (spatial_cells): skips cells already committed and inserts missing cells in bounded chunks.
    private void CellsSync(AIMemCellsSync cs)
    {
        Member(cs.Member);
        if (cs.Cells == null || cs.Cells.Length < 2)
        {
            if (LastCellsSyncPending(cs.Member)) CloseCellsSyncPending(cs, 0, 0);
            return;
        }
        int total = cs.Cells.Length / 2;
        var ck = (cs.Member, cs.CoordSys, cs.State, cs.CellSize);
        if (cs.Offset >= total)
        {
            _cellsSyncCache?.Remove(ck);
            if (LastCellsSyncPending(cs.Member)) CloseCellsSyncPending(cs, total, total);
            return;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        HashSet<long> have;
        if (cs.Offset > 0 && _cellsSyncCache != null && _cellsSyncCache.TryGetValue(ck, out var cached)) have = cached;
        else have = LoadExistingCells(cs.Member, cs.CoordSys, cs.CellSize, cs.State);
        var missing = new List<int>();
        var chunkSeen = new HashSet<long>();
        int p = cs.Offset;
        while (p < total && missing.Count < _cellsChunk * 2)
        {
            int x = cs.Cells[p * 2], y = cs.Cells[p * 2 + 1];
            long k = ((long)x << 32) ^ (uint)y;
            if (!have.Contains(k) && chunkSeen.Add(k)) { missing.Add(x); missing.Add(y); }
            p++;
        }
        while (p < total)
        {
            long k = ((long)cs.Cells[p * 2] << 32) ^ (uint)cs.Cells[p * 2 + 1];
            if (!have.Contains(k)) break;
            p++;
        }
        int written = 0;
        if (missing.Count > 0)
        {
            long ev = Event(new AIMemEvent
            {
                Member = cs.Member, Source = "mem", Kind = "state_snapshot", Src = "game", OccurredUtc = cs.Utc, KnownUtc = cs.Utc, PayloadSchema = "mem.snapshot/1",
                PayloadJson = $"{{\"part\":\"travel_cells\",\"offset\":{cs.Offset},\"next\":{p},\"total\":{total},\"done\":{(p >= total ? "true" : "false")}}}",
            }).id;
            written = InsertMissingCells(cs.Member, cs.CoordSys, cs.State, missing, ev, cs.Utc, cs.CellSize);
            _c.Run("UPDATE events SET payload_json = json_set(payload_json, '$.written', json(?)) WHERE event_id = ?", $"{{\"cells\":{written}}}", ev);
        }
        else if (p >= total && LastCellsSyncPending(cs.Member))
        {
            CloseCellsSyncPending(cs, p, total);
        }
        if (p < total)
        {
            More = true; NextOffset = p;
            if (_cellsSyncCache != null) _cellsSyncCache[ck] = have;
        }
        else _cellsSyncCache?.Remove(ck);
        Note = $"MEMSQL: cells sync {cs.Member}: checked {cs.Offset}..{p} of {total}, inserted {written}, {sw.ElapsedMilliseconds} ms{(More ? ", more to come" : "")}";
    }

    // Skips rotated event files (events-<ts>-<maxId>.jsonl) whose max event ID is strictly below minGap.
    private static bool RotatedFileBelowMinGap(string path, long minGap)
    {
        string name = System.IO.Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || !name.StartsWith("events-", StringComparison.Ordinal) || !name.EndsWith(".jsonl", StringComparison.Ordinal)) return false;
        int dot = name.Length - 6;
        int dash = name.LastIndexOf('-', dot - 1);
        if (dash <= 7 || dash + 1 >= dot) return false;
        for (int i = 7; i < dash; i++) if (name[i] < '0' || name[i] > '9') return false;
        for (int i = dash + 1; i < dot; i++) if (name[i] < '0' || name[i] > '9') return false;
        return long.TryParse(name.Substring(dash + 1, dot - dash - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long rotMax) && rotMax < minGap;
    }

    // Auto-backfill of missing exp event IDs inside [minId..maxId] from the member's events*.jsonl files on attach.
    private void ExpBackfill(AIMemExpBackfill bf)
    {
        Member(bf.Member);
        var ids = new List<long>();
        using (var sel = _c.Prepare("SELECT source_event_id FROM events WHERE scope = 'member' AND member_id = ? AND source = 'exp' AND source_event_id IS NOT NULL ORDER BY source_event_id"))
        {
            sel.Bind(1, bf.Member);
            while (sel.Step()) ids.Add(sel.Long(0));
        }
        if (ids.Count < 2) return;
        var have = new HashSet<long>(ids.Count);
        long minGap = long.MaxValue, maxGap = long.MinValue, gapCount = 0;
        long prev = ids[0];
        have.Add(prev);
        for (int i = 1; i < ids.Count; i++)
        {
            long cur = ids[i];
            have.Add(cur);
            if (cur > prev + 1)
            {
                if (minGap == long.MaxValue) minGap = prev + 1;
                maxGap = cur - 1;
                gapCount += cur - prev - 1;
            }
            if (cur > prev) prev = cur;
        }
        if (gapCount == 0) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var files = AIChatReplay.EventFiles(bf.MemberDir);
        int filled = 0;
        long minFilled = long.MaxValue, maxFilled = long.MinValue;
        var filledIds = new HashSet<long>();
        foreach (string ep in files)
        {
            if (RotatedFileBelowMinGap(ep, minGap)) continue;
            foreach (string line in AIChatReplay.SharedLines(ep))
            {
                if (!TryExtractEventId(line, out long quickId) || quickId < minGap || quickId > maxGap || have.Contains(quickId) || filledIds.Contains(quickId)) continue;
                object parsed; try { parsed = AIMemRules.Js.Parse(line); } catch { continue; }
                var dRoot = parsed as Dictionary<string, object>;
                if (dRoot == null) continue;
                long id = JsLong(dRoot, "id");
                if (id != quickId || id < minGap || id > maxGap || have.Contains(id) || filledIds.Contains(id)) continue;
                string sess = JsStr(dRoot, "sess");
                string kind = JsStr(dRoot, "kind");
                if (string.IsNullOrEmpty(sess) || string.IsNullOrEmpty(kind)) continue;
                Dictionary<string, object> dMap = null;
                string dJson = "{}";
                if (dRoot.TryGetValue("d", out var dObj))
                {
                    dMap = dObj as Dictionary<string, object>;
                    if (dMap == null) continue;
                    dJson = ExtractRawField(line, "d");
                    if (string.IsNullOrEmpty(dJson) || dJson[0] != '{' || !Valid(dJson)) continue;
                }
                if (filled >= _backfillChunk) { More = true; break; }
                string run = JsStr(dRoot, "run");
                string src = JsStr(dRoot, "src") ?? "game";
                long t = JsLong(dRoot, "t");
                double play = JsDouble(dRoot, "play", -1);
                var ev = new AIMemEvent
                {
                    Member = bf.Member, Source = "exp", Session = sess, SourceEventId = id, Kind = kind, Run = run, Src = src,
                    OccurredUtc = t, KnownUtc = t, Play = play, PayloadSchema = "exp.d/1", PayloadJson = dJson,
                };
                if (dRoot.TryGetValue("ents", out var entsObj) && entsObj is List<object> entsList)
                    foreach (var x in entsList) if (x is string xs && !string.IsNullOrEmpty(xs)) ev.Ents.Add(xs);
                var r = Event(ev);
                if (r.change == EventChange.Inserted)
                {
                    filled++;
                    filledIds.Add(id);
                    if (id < minFilled) minFilled = id;
                    if (id > maxFilled) maxFilled = id;
                    if (!string.IsNullOrEmpty(run) && (kind == "goal_start" || kind == "goal_continue" || kind == "goal_end"))
                        BackfillGoalRun(bf.Member, kind, run, id, ev.Ents, dMap, dJson, r.id);
                }
            }
            if (More) break;
        }
        // If rotation occurred mid-scan while gaps remain, schedule one follow-up pass to pick up the rotated file.
        if (!More && filled < gapCount)
        {
            var filesNow = AIChatReplay.EventFiles(bf.MemberDir);
            var seenFiles = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
            foreach (var f in filesNow) if (!seenFiles.Contains(f)) { More = true; break; }
        }
        if (filled > 0)
        {
            Event(new AIMemEvent
            {
                Member = bf.Member, Source = "mem", Kind = "state_snapshot", Src = "game", OccurredUtc = bf.Utc, KnownUtc = bf.Utc, PayloadSchema = "mem.snapshot/1",
                PayloadJson = $"{{\"part\":\"exp_backfill\",\"filled\":{filled},\"min_id\":{minFilled},\"max_id\":{maxFilled},\"done\":{(More ? "false" : "true")}}}",
            });
            Note = $"MEMSQL: exp backfill {bf.Member}: filled {filled} missing event(s) (id {minFilled}..{maxFilled}, {sw.ElapsedMilliseconds} ms){(More ? ", more to come" : "")}";
        }
        else
        {
            Note = $"MEMSQL: exp backfill {bf.Member}: {gapCount} missing id(s) not found in event files (first id {minGap}, {sw.ElapsedMilliseconds} ms){(More ? ", retrying after file rotation" : "")}";
        }
    }

    internal static string NormalizeGoalKind(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (raw == "sort_chest") return "sortchest";
        if (raw == "recover_grave") return "grave";
        if (raw == "maintain") return "maintenance";
        if (raw == "clear_floor") return "clearfloor";
        return raw;
    }

    private void BackfillGoalRun(string member, string kind, string run, long sourceEventId, List<string> ents, Dictionary<string, object> d, string dJson, long evId)
    {
        if (d == null) return;
        string key = JsStr(d, "key") ?? "";
        string goalKind = JsStr(d, "kind");
        if (string.IsNullOrEmpty(goalKind) && !string.IsNullOrEmpty(key)) { int c = key.IndexOf(':'); goalKind = c > 0 ? key.Substring(0, c) : key; }
        goalKind = NormalizeGoalKind(goalKind);
        string item = JsStr(d, "item") ?? "";
        if (string.IsNullOrEmpty(item) && ents != null)
            foreach (var x in ents) if (x.StartsWith("item:", StringComparison.Ordinal)) { item = x.Substring(5); break; }
        string to = JsStr(d, "to") ?? "";
        string srcRaw = JsStr(d, "source_raw") ?? JsStr(d, "source") ?? "";
        string source = JsStr(d, "source");
        if (string.IsNullOrEmpty(source) || (!string.Equals(source, "llm", StringComparison.Ordinal) && !string.Equals(source, "host", StringComparison.Ordinal)))
            source = srcRaw.StartsWith("llm", StringComparison.Ordinal) ? "llm" : "host";
        int count = (int)JsLong(d, "count");
        if (kind == "goal_start")
        {
            Member(member);
            object target = string.IsNullOrEmpty(item) ? null : (object)Entity("object_kind", "game", item);
            Entity("goal_run", "member:" + member, run);
            _c.Run("INSERT OR IGNORE INTO goal_runs(member_id, run_id) VALUES(?, ?)", member, run);
            _c.Run(@"UPDATE goal_runs SET goal_key = COALESCE(NULLIF(goal_key, ''), ?), goal_kind = COALESCE(NULLIF(goal_kind, ''), ?), target_entity = COALESCE(target_entity, ?),
  to_name = COALESCE(to_name, ?), source = CASE WHEN continues > 0 AND source IS NOT NULL THEN source ELSE COALESCE(NULLIF(source, ''), ?) END,
  source_raw = CASE WHEN continues > 0 AND source_raw IS NOT NULL THEN source_raw ELSE COALESCE(NULLIF(source_raw, ''), ?) END,
  count = CASE WHEN continues > 0 THEN count ELSE ? END, start_event = ?, start_sequence = ?
WHERE member_id = ? AND run_id = ? AND start_sequence IS NULL",
                key, goalKind, target, string.IsNullOrEmpty(to) ? null : to, source, srcRaw, count, evId, _seq, member, run);
            return;
        }
        if (kind == "goal_continue")
        {
            Member(member);
            Entity("goal_run", "member:" + member, run);
            _c.Run("INSERT OR IGNORE INTO goal_runs(member_id, run_id) VALUES(?, ?)", member, run);
            bool hasLater = _c.ScalarLong(
                "SELECT EXISTS(SELECT 1 FROM events WHERE scope = 'member' AND member_id = ? AND source = 'exp' AND run_id = ? AND kind = 'goal_continue' AND source_event_id > ?)",
                0, member, run, sourceEventId) == 1;
            if (hasLater)
                _c.Run("UPDATE goal_runs SET continues = continues + 1 WHERE member_id = ? AND run_id = ?", member, run);
            else
                _c.Run("UPDATE goal_runs SET continues = continues + 1, count = ?, source = COALESCE(?, source), source_raw = COALESCE(?, source_raw) WHERE member_id = ? AND run_id = ?",
                    count, string.IsNullOrEmpty(source) ? null : source, string.IsNullOrEmpty(srcRaw) ? null : srcRaw, member, run);
            return;
        }
        var g = new AIMemGoalRun
        {
            Member = member, RunId = run, Key = key, GoalKind = goalKind, Item = item, To = to,
            Source = source, SourceRaw = srcRaw, Count = count,
            Phase = "end",
            Outcome = JsStr(d, "outcome") ?? "unknown",
            Cls = JsStr(d, "cls"),
            Cause = JsStr(d, "cause"),
            Got = d.ContainsKey("got") ? (int)JsLong(d, "got") : -1,
            Took = d.ContainsKey("took") ? (int)JsLong(d, "took") : -1,
            Moved = d.ContainsKey("moved") ? (int)JsLong(d, "moved") : -1,
            SummaryJson = dJson,
        };
        GoalRun(g, evId, true);
    }

    private static string JsStr(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out var v) ? v as string : null;
    private static long JsLong(Dictionary<string, object> d, string k)
    {
        if (d == null || !d.TryGetValue(k, out var v) || v == null) return 0;
        if (v is double dv) return (long)dv;
        if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)) return n;
        return 0;
    }
    private static double JsDouble(Dictionary<string, object> d, string k, double dflt)
        => d != null && d.TryGetValue(k, out var v) && v is double dv ? dv : dflt;

    // Fast pre-filter for top-level exact integer "id" in a JSONL event line before full parsing.
    internal static bool TryExtractEventId(string line, out long id)
    {
        id = 0;
        string raw = ExtractRawField(line, "id");
        if (string.IsNullOrEmpty(raw)) return false;
        int s = raw[0] == '-' ? 1 : 0;
        if (s >= raw.Length) return false;
        for (int i = s; i < raw.Length; i++) if (raw[i] < '0' || raw[i] > '9') return false;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
    }

    // Extracts the raw JSON value substring of a top-level field (e.g. "d" or "id") from a JSON object line.
    internal static string ExtractRawField(string line, string fieldName)
    {
        if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(fieldName)) return null;
        int i = 0, n = line.Length;
        while (i < n && line[i] != '{') i++;
        if (i >= n) return null;
        int depth = 0;
        bool inStr = false;
        while (i < n)
        {
            char c = line[i];
            if (inStr) { if (c == '\\') { i += 2; continue; } if (c == '"') inStr = false; i++; continue; }
            if (c == '"')
            {
                if (depth == 1 && i + 1 + fieldName.Length < n && line[i + 1 + fieldName.Length] == '"'
                    && string.CompareOrdinal(line, i + 1, fieldName, 0, fieldName.Length) == 0)
                {
                    int j = i + 2 + fieldName.Length;
                    while (j < n && (line[j] == ' ' || line[j] == '\t')) j++;
                    if (j < n && line[j] == ':')
                    {
                        j++;
                        while (j < n && (line[j] == ' ' || line[j] == '\t')) j++;
                        int valStart = j;
                        if (valStart >= n) return null;
                        char vc = line[valStart];
                        if (vc == '{' || vc == '[')
                        {
                            int vd = 0; bool vs = false;
                            while (j < n)
                            {
                                char ch = line[j];
                                if (vs) { if (ch == '\\') { j += 2; continue; } if (ch == '"') vs = false; j++; continue; }
                                if (ch == '"') vs = true;
                                else if (ch == '{' || ch == '[') vd++;
                                else if (ch == '}' || ch == ']') { vd--; if (vd == 0) return line.Substring(valStart, j - valStart + 1); }
                                j++;
                            }
                            return null;
                        }
                        if (vc == '"')
                        {
                            j++;
                            while (j < n) { if (line[j] == '\\') { j += 2; continue; } if (line[j] == '"') return line.Substring(valStart, j - valStart + 1); j++; }
                            return null;
                        }
                        while (j < n && line[j] != ',' && line[j] != '}' && line[j] != ' ' && line[j] != '\t' && line[j] != '\r' && line[j] != '\n') j++;
                        int valEnd = j;
                        while (j < n && (line[j] == ' ' || line[j] == '\t' || line[j] == '\r' || line[j] == '\n')) j++;
                        if (valEnd == valStart || j >= n || (line[j] != ',' && line[j] != '}')) return null;
                        return line.Substring(valStart, valEnd - valStart);
                    }
                }
                inStr = true; i++; continue;
            }
            if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']') depth--;
            i++;
        }
        return null;
    }

    private int SnapTiles(AIMemSnapshot s, long ev)
    {
        int n = 0;
        if (s.ImmuneOresGone.Count > 1)
        {
            long before = _c.ScalarLong("SELECT total_changes()", 0);
            using (var clr = _c.Prepare(@"UPDATE tile_marks SET state = 'gone', change_event = ?4, change_sequence = ?5, change_utc = ?6
WHERE member_id = ?1 AND coord_sys = 'world' AND mark = 'ore' AND x = ?2 AND y = ?3 AND state = 'present'"))
                for (int i = 0; i + 1 < s.ImmuneOresGone.Count; i += 2)
                {
                    clr.Again().Bind(1, s.Member).Bind(2, s.ImmuneOresGone[i]).Bind(3, s.ImmuneOresGone[i + 1])
                      .Bind(4, ev).Bind(5, _seq).Bind(6, s.Utc > 0 ? (object)s.Utc : null).Step();
                }
            n += (int)(_c.ScalarLong("SELECT total_changes()", before) - before);
        }
        if (s.Tiles.Count == 0) return n;
        using (var get = _c.Prepare("SELECT state, what_entity, change_utc FROM tile_marks WHERE member_id = ? AND coord_sys = 'world' AND mark = ? AND x = ? AND y = ?"))
        using (var ins = _c.Prepare(@"INSERT INTO tile_marks(member_id, coord_sys, mark, x, y, what_entity, tileset, state, first_event, first_sequence, first_utc, change_event, change_sequence, change_utc, last_seen_utc, last_seen_sequence)
VALUES(?1, 'world', ?2, ?3, ?4, ?5, ?6, 'present', ?7, ?8, ?9, ?7, ?8, ?9, ?9, ?8)"))
        using (var upd = _c.Prepare(@"UPDATE tile_marks SET state = 'present', what_entity = ?5, tileset = COALESCE(?6, tileset), change_event = ?7, change_sequence = ?8, change_utc = ?9,
  last_seen_utc = MAX(COALESCE(last_seen_utc, 0), ?9), last_seen_sequence = ?8 WHERE member_id = ?1 AND coord_sys = 'world' AND mark = ?2 AND x = ?3 AND y = ?4"))
            foreach (var t in s.Tiles)
            {
                object what = null;
                if (!string.IsNullOrEmpty(t.What)) what = Entity("object_kind", "game", t.What, null, t.WhatId != 0 ? $"{{\"object_id\":{t.WhatId}}}" : null);
                string state = null; long? whatNow = null; long changed = 0;
                var r = get.Again().Bind(1, s.Member).Bind(2, t.Mark).Bind(3, t.X).Bind(4, t.Y);
                if (r.Step()) { state = r.Text(0); whatNow = r.IsNull(1) ? (long?)null : r.Long(1); changed = r.IsNull(2) ? 0 : r.Long(2); }
                var st = state == null ? ins : upd;
                if (state != null)
                {
                    bool same = state == "present" && whatNow == (long?)what;
                    if (same || changed > t.Seen) continue;   // held as it is, or the database saw the tile since
                }
                st.Again().Bind(1, s.Member).Bind(2, t.Mark).Bind(3, t.X).Bind(4, t.Y).Bind(5, what).Bind(6, t.Tileset < 0 ? null : (object)t.Tileset)
                  .Bind(7, ev).Bind(8, _seq).Bind(9, t.Seen > 0 ? (object)t.Seen : null).Step();
                n++;
            }
        return n;
    }

    private bool SnapThing(string member, AIMemSnapshot.Thing t, long ev)
    {
        string occ = $"tile:{t.X},{t.Y}", obsView = t.Object == "station" ? "v_station_obs" : "v_chest_obs";
        var cur = _c.Rows($"SELECT aspect, entity_id FROM {obsView} WHERE member_id = ? AND occupancy_key = ? ORDER BY observation_id DESC LIMIT 1", member, occ);
        bool there = cur.Count == 1 && cur[0][0] != "absence" && cur[0][1] != null
            && _c.ScalarLong(@"SELECT EXISTS(SELECT 1 FROM entity_links l JOIN entities k ON k.entity_id = l.to_entity
WHERE l.member_id = '' AND l.from_entity = ? AND l.relation = 'instance_of' AND k.kind = 'object_kind' AND k.scope = 'game' AND k.source_id = ?)",
                0, long.Parse(cur[0][1], CultureInfo.InvariantCulture), t.KindName) == 1;
        if (there) return false;   // the database holds that kind there now
        // 묶음④ review 사소-1: as for tiles — the database looked at the tile (any kind, an absence too) after the game's time
        // for the thing (its seen, or its contents' read): the game's memory is the older one, nothing put back
        long newest = _c.ScalarLong("SELECT COALESCE((SELECT observed_utc FROM observations WHERE member_id = ? AND occupancy_key = ? ORDER BY observation_id DESC LIMIT 1), 0)", 0, member, occ);
        if (newest > Math.Max(t.Seen, t.Opened)) return false;
        string key = $"snap:{t.KindName}@{t.X},{t.Y}";
        if (t.Object == "station")
            Station(new AIMemStation { Member = member, InstanceKey = key, KindName = t.KindName, KindId = t.KindId, X = t.X, Y = t.Y, Aspect = "presence", Via = "attach_snapshot", ObservedUtc = t.Seen }, ev);
        else
        {
            bool opened = t.Opened > 0;
            // B11 (design 2.1): the slots the game holds go with the look even when its contents were never read (memory.json
            // keeps them), and an opened chest last seen at another time than its read gets a presence look at that time after
            // the contents — the reader's "last seen" and "opened" are then the game's
            var c = new AIMemChest { Member = member, InstanceKey = key, KindName = t.KindName, KindId = t.KindId, X = t.X, Y = t.Y, Aspect = opened ? "contents" : "presence", Via = "attach_snapshot",
                Complete = true, ObservedUtc = opened ? t.Opened : t.Seen, Slots = t.Slots, Free = t.Free };
            if (opened) { c.Items.AddRange(t.Items); c.ItemIds.AddRange(t.ItemIds); }
            Chest(c, ev);
            if (opened && t.Seen != t.Opened)
                Chest(new AIMemChest { Member = member, InstanceKey = key, KindName = t.KindName, KindId = t.KindId, X = t.X, Y = t.Y, Aspect = "presence", Via = "attach_snapshot",
                    Complete = true, ObservedUtc = t.Seen, Slots = t.Slots, Free = t.Free }, ev);
        }
        if (t.Placed) _c.Run("INSERT INTO event_entities(event_id, ord, entity_id, role) VALUES(?,?,?,'placed')", ev, NextOrd(ev), Entity(t.Object, "world", key, t.KindName));
        return true;
    }

    // Clears stale current station rows whose kind is marked purged (e.g., cattle) without touching tiles where another station is on top.
    private int SnapPurgeStations(AIMemSnapshot s, long ev)
    {
        if (s.PurgedStationKinds == null || s.PurgedStationKinds.Count == 0) return 0;
        var kinds = new HashSet<string>(s.PurgedStationKinds, StringComparer.Ordinal);
        var rows = _c.Rows(@"SELECT o.entity_id, o.x, o.y, o.occupancy_key, k.source_id
FROM v_station_current o
JOIN entity_links l ON l.from_entity = o.entity_id AND l.relation = 'instance_of' AND l.member_id = ''
JOIN entities k ON k.entity_id = l.to_entity AND k.kind = 'object_kind'
WHERE o.member_id = ?", s.Member);
        int n = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            string kindName = rows[i][4];
            if (string.IsNullOrEmpty(kindName) || !kinds.Contains(kindName)) continue;
            long ent = long.Parse(rows[i][0], CultureInfo.InvariantCulture);
            int x = int.Parse(rows[i][1], CultureInfo.InvariantCulture);
            int y = int.Parse(rows[i][2], CultureInfo.InvariantCulture);
            string occ = rows[i][3];
            _c.Run("INSERT INTO observations(member_id, entity_id, aspect, evidence_event, observed_utc, complete, via, coord_sys, x, y, occupancy_key, identity, alt_of, committed_sequence) VALUES(?,?,'absence',?,?,1,'purge','world',?,?,?,'session',NULL,?)",
                s.Member, ent, ev, s.Utc, x, y, occ, _seq);
            n++;
        }
        return n;
    }

    // live (B11 R5): the zone set during the play (AIMemSql.AvoidChanged), not the attach's: marked live instead of snapshot
    private bool SnapZone(string member, AIMemSnapshot.Zone z, long utc, bool live = false)
    {
        long zone = Entity("avoid_zone", "member:" + member, z.At);
        var last = _c.Rows(@"SELECT e.kind, json_extract(e.payload_json, '$.r'), json_extract(e.payload_json, '$.why'), json_type(e.payload_json, '$.xy') FROM event_entities ee JOIN events e ON e.event_id = ee.event_id
WHERE ee.entity_id = ? AND ee.role = 'zone' AND e.member_id = ? ORDER BY COALESCE(e.occurred_utc, 0) DESC, CASE WHEN e.source = 'mem' AND json_extract(e.payload_json, '$.snapshot') = 1 THEN 0 WHEN e.source = 'exp' AND e.source_event_id IS NOT NULL THEN 1 ELSE 2 END DESC, COALESCE(e.source_event_id, 0) DESC, e.event_id DESC LIMIT 1", zone, member);
        // B11 (design R5 / U12): a zone at a named place (no tile in its at) has its tile only in avoid-zones.json (x, y): the
        // snapshot's avoid_set carries it as xy, and one whose newest event lacks it (an exp avoid_set: d has no tile then) is set
        // again with it, so the reader gives the zone the file gives
        if (last.Count == 1 && last[0][0] == "avoid_set" && last[0][1] == z.R.ToString(CultureInfo.InvariantCulture) && (last[0][2] ?? "") == (z.Why ?? "") && (z.HasTile || last[0][3] == "array")) return false;
        string d = "{\"at\":" + AIMemJson.S(z.At) + (z.HasTile ? ",\"tile\":[" + z.X.ToString(CultureInfo.InvariantCulture) + "," + z.Y.ToString(CultureInfo.InvariantCulture) + "]" : ",\"xy\":[" + z.X.ToString(CultureInfo.InvariantCulture) + "," + z.Y.ToString(CultureInfo.InvariantCulture) + "]")
            + ",\"r\":" + z.R.ToString(CultureInfo.InvariantCulture) + ",\"why\":" + AIMemJson.S(z.Why ?? "") + ",\"set\":" + z.Set.ToString(CultureInfo.InvariantCulture) + (live ? ",\"live\":true}" : ",\"snapshot\":true}");
        var e = new AIMemEvent { Member = member, Source = "mem", Kind = "avoid_set", Src = "game", OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "exp.d/1", PayloadJson = d };
        if (z.HasTile) e.Ents.Add("cell:" + Math.Floor(z.X / 16.0).ToString(CultureInfo.InvariantCulture) + "," + Math.Floor(z.Y / 16.0).ToString(CultureInfo.InvariantCulture));
        long id = Event(e).id;
        Derive(id, member, e.Kind, e.Ents, d, NextOrd(id));   // the place and the zone role, as AIMemRules gives an exp avoid_set
        return true;
    }

    private void Cells(AIMemCells ce, long evidence)
    {
        Member(ce.Member);
        using (var up = _c.Prepare(@"INSERT INTO spatial_cells(member_id, coord_sys, cell_size, cx, cy, state, first_event, last_event, first_sequence, last_sequence, first_utc, last_utc)
VALUES(?,?,?,?,?,?,?,?,?,?,?,?)
ON CONFLICT(member_id, coord_sys, cell_size, cx, cy, state) DO UPDATE SET last_event = excluded.last_event, last_sequence = excluded.last_sequence, last_utc = excluded.last_utc"))
            for (int i = 0; i + 1 < ce.Cells.Count; i += 2)
                up.Again().Bind(1, ce.Member).Bind(2, ce.CoordSys).Bind(3, ce.CellSize).Bind(4, ce.Cells[i]).Bind(5, ce.Cells[i + 1]).Bind(6, ce.State)
                  .Bind(7, evidence).Bind(8, evidence).Bind(9, _seq).Bind(10, _seq).Bind(11, ce.ObservedUtc).Bind(12, ce.ObservedUtc).Step();
    }

    private void Grant(AIMemGrant g, long evidence)
    {
        Member(g.Member);
        long t = Entity(g.TargetKind ?? "object_kind", "game", g.Target, null, g.TargetId != 0 ? $"{{\"object_id\":{g.TargetId}}}" : null);
        // the first time stays (known_sequence / known_utc of the first evidence)
        _c.Run("INSERT OR IGNORE INTO knowledge_grants(member_id, catalog_id, target_entity, grant_type, evidence_event, known_utc, known_sequence) VALUES(?,?,?,?,?,?,?)",
            g.Member, g.Catalog ?? "", t, g.GrantType, evidence, g.KnownUtc == 0 ? (object)null : g.KnownUtc, _seq);
    }

    // Applies only creature experience grants missing from knowledge_grants; inserts 0 events when already synced.
    private void ExpSync(AIMemExpSync s)
    {
        if (s == null || string.IsNullOrEmpty(s.Member)) return;
        Member(s.Member);
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in _c.Rows(
            "SELECT e.kind, e.source_id, g.grant_type FROM knowledge_grants g JOIN entities e ON e.entity_id = g.target_entity WHERE g.member_id = ? AND g.catalog_id = '' AND g.grant_type IN ('seen','fought','pattern','variant')",
            s.Member))
        {
            existing.Add(r[0] + "\u001f" + r[1] + "\u001f" + r[2]);
        }

        var times = new SortedSet<long>();
        var missSeen = new List<(string Name, int Id, long Utc)>();
        var missFought = new List<(string Name, int Id, long Utc)>();
        var missPat = new List<(string Key, long Utc)>();
        var missVar = new List<(string Key, long Utc)>();
        var batchSeen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var x in s.Seen)
        {
            if (x.Id <= 0 || string.IsNullOrEmpty(x.Name)) continue;
            string ek = "object_kind\u001f" + x.Name + "\u001fseen";
            if (existing.Contains(ek) || !batchSeen.Add(ek)) continue;
            missSeen.Add(x); times.Add(x.Utc);
        }
        foreach (var x in s.Fought)
        {
            if (x.Id <= 0 || string.IsNullOrEmpty(x.Name)) continue;
            string ek = "object_kind\u001f" + x.Name + "\u001ffought";
            if (existing.Contains(ek) || !batchSeen.Add(ek)) continue;
            missFought.Add(x); times.Add(x.Utc);
        }
        foreach (var x in s.Patterns)
        {
            if (string.IsNullOrEmpty(x.Key)) continue;
            string ek = "creature_pattern\u001f" + x.Key + "\u001fpattern";
            if (existing.Contains(ek) || !batchSeen.Add(ek)) continue;
            missPat.Add(x); times.Add(x.Utc);
        }
        foreach (var x in s.Variants)
        {
            if (string.IsNullOrEmpty(x.Key)) continue;
            string ek = "creature_variant\u001f" + x.Key + "\u001fvariant";
            if (existing.Contains(ek) || !batchSeen.Add(ek)) continue;
            missVar.Add(x); times.Add(x.Utc);
        }
        if (times.Count == 0) return;

        void Emit(string grantType, string targetKind, List<string> names, List<int> ids, long utc)
        {
            if (names == null || names.Count == 0) return;
            var ev = Event(new AIMemEvent
            {
                Member = s.Member, Source = "mem", Kind = "known_" + grantType, Src = "game",
                OccurredUtc = utc, KnownUtc = utc, PayloadSchema = "mem.known/1",
                PayloadJson = "{\"type\":" + AIMemJson.S(grantType) + ",\"kinds\":" + AIMemJson.Arr(names) + "}",
            });
            for (int i = 0; i < names.Count; i++)
                Grant(new AIMemGrant { Member = s.Member, TargetKind = targetKind, Target = names[i], TargetId = ids != null && i < ids.Count ? ids[i] : 0, GrantType = grantType, KnownUtc = utc }, ev.id);
        }

        foreach (long t in times)
        {
            List<string> sn = null, fn = null, pl = null, vl = null;
            List<int> si = null, fi = null;
            foreach (var x in missSeen) if (x.Utc == t) { if (sn == null) { sn = new List<string>(); si = new List<int>(); } sn.Add(x.Name); si.Add(x.Id); }
            foreach (var x in missFought) if (x.Utc == t) { if (fn == null) { fn = new List<string>(); fi = new List<int>(); } fn.Add(x.Name); fi.Add(x.Id); }
            foreach (var x in missPat) if (x.Utc == t) { if (pl == null) pl = new List<string>(); pl.Add(x.Key); }
            foreach (var x in missVar) if (x.Utc == t) { if (vl == null) vl = new List<string>(); vl.Add(x.Key); }
            Emit("seen", "object_kind", sn, si, t);
            Emit("fought", "object_kind", fn, fi, t);
            Emit("pattern", "creature_pattern", pl, null, t);
            Emit("variant", "creature_variant", vl, null, t);
        }
    }

    // 기억 SQLite B11 검수 중요-1 (HEAD 2026-11-24): the attach snapshot's talk part. One state_snapshot event (part talk, payload
    // {lines, new, heard}) and, for each line of the chat file the bridge reads: a line the database has not got — the
    // utterance (line_json the line) with this member's audience row when its time line says it was there; a line an earlier
    // talk part put in (its committed_sequence is a talk part's) — this member's audience row only (DO NOTHING when there);
    // a line written live (W9) — nothing (its audience was decided then). The same line twice: one row (the id is the key).
    // chatinc (memsql 읽기 기본 켬 준비 design 2.2-2.5, HEAD 2026-11-25): read on from this member's cursor, not from the file's
    // start. The cursor is on the member's last talk event (payload cursor: bytes = just after the last line taken, line = the
    // next line's number, tail_id / tail_hash = the line before bytes, to = the attach's size, done) — schema 6 as it was.
    // - No cursor (the member's first talk part in this database, an old talk event without one): from the start.
    // - The file shorter than bytes, or the line before bytes not the one taken (another byte there, another hash): from the
    //   start again ("talk cursor reset"); what is there already is never put in twice (the rules above), so a whole read
    //   again is the read of before.
    // - Nothing new (no whole line between bytes and the attach's size), or no chat file: no event; the event files not read.
    // - One batch takes at most ChunkLines lines / ChunkBytes bytes (the first read of a long file); its cursor says done
    //   false and More tells the feed to post the next chunk (AIMemFeed.TalkAgain), so the other batches pass in between.
    // - A line after the cursor whose id the database has at an earlier place (file_line before the read's first line): left
    //   out, as the whole read's "the first only" did.
    // chatinc: this member's last talk event's cursor — bytes, line, tail_hash, tail_id, done (1 / 0 / null), from — or null
    private string[] LastTalkCursor(string member)
    {
        var r = _c.Rows("SELECT json_extract(payload_json, '$.cursor.bytes'), json_extract(payload_json, '$.cursor.line'), json_extract(payload_json, '$.cursor.tail_hash'), json_extract(payload_json, '$.cursor.tail_id'), json_extract(payload_json, '$.cursor.done'), json_extract(payload_json, '$.cursor.from') FROM events WHERE member_id = ? AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'talk' ORDER BY event_id DESC LIMIT 1", member);
        return r.Count == 1 ? r[0] : null;
    }

    // review-chatinc 사소-3: a short talk event that closes a read left half way (nothing read: written 0, done true, why)
    private void TalkDoneEvent(AIMemTalk t, string from, string bytes, string line, string tailId, string tailHash, string why)
    {
        string cursor = "{\"from\":" + from + ",\"bytes\":" + bytes + ",\"line\":" + line + ",\"tail_id\":" + (tailId != null ? AIMemJson.S(tailId) : "null") + ",\"tail_hash\":" + AIMemJson.S(tailHash ?? "")
            + ",\"to\":" + t.ChatBytes.ToString(CultureInfo.InvariantCulture) + ",\"done\":true,\"reset\":" + AIMemJson.S(why) + "}";
        Event(new AIMemEvent { Member = t.Member, Source = "mem", Kind = "state_snapshot", Src = "game", OccurredUtc = t.Utc, KnownUtc = t.Utc, PayloadSchema = "mem.snapshot/1",
            PayloadJson = "{\"part\":\"talk\",\"first\":true,\"written\":{\"lines\":0,\"new\":0,\"heard\":0},\"cursor\":" + cursor + "}" });
    }

    public bool More;      // chatinc / cells_sync / exp_backfill: stopped at chunk limit; more chunks to come
    public int NextOffset; // cells_sync: next pair offset when More is true
    public string Note;    // writer note for the log
    private void Talk(AIMemTalk t)
    {
        Member(t.Member);
        string path = t.ChatPath;
        long fileLen;
        try
        {
            var fi = string.IsNullOrEmpty(path) ? null : new System.IO.FileInfo(path);
            if (fi == null || !fi.Exists)
            {
                Note = $"MEMSQL: talk part {t.Member}: no chat file (nothing read)";
                // review-chatinc 사소-3: a read left half way (done false) ends here — the bridge never waits for it (talk_pending)
                var c0 = LastTalkCursor(t.Member);
                if (c0 != null && c0[4] == "0") { TalkDoneEvent(t, c0[5] ?? "0", c0[0], c0[1], c0[3], c0[2], "no file"); Note += "; the half-way read closed (done)"; }
                return;
            }
            fileLen = fi.Length;
        }
        catch (Exception e) { Note = $"MEMSQL: talk part {t.Member}: the chat file not read ({e.GetType().Name})"; return; }
        long limit = Math.Min(t.ChatBytes, fileLen);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // the cursor: this member's last talk event
        long from = 0; int fromLine = 0; string reset = null;
        var cur = LastTalkCursor(t.Member);
        if (cur != null && cur[0] != null && cur[1] != null)
        {
            long cb = long.Parse(cur[0], CultureInfo.InvariantCulture); int cn = int.Parse(cur[1], CultureInfo.InvariantCulture);
            byte[] tail;
            if (fileLen < cb) reset = "file shorter";
            else if ((tail = AIChatReplay.TailBefore(path, cb)) == null || AIChatReplay.LineHash(tail) != cur[2]) reset = "file changed";
            else { from = cb; fromLine = cn; }
        }
        int lines = 0, added = 0, heard = 0, taken = 0;
        long end = from; int endLine = fromLine; byte[] lastRaw = null; string lastLine = null; long ev;
        using (var it = AIChatReplay.SharedLineSpans(path, limit, from, fromLine).GetEnumerator())
        {
            if (!it.MoveNext())
            {
                Note = $"MEMSQL: talk part {t.Member}: nothing new (cursor at byte {from}, line {fromLine}; size at the attach {t.ChatBytes}){(reset != null ? "; talk cursor reset (" + reset + ")" : "")}";
                // review-chatinc 사소-3: a read left half way (done false) with nothing left to read (the file cut to the cursor or to
                // no whole line) is closed by a short talk event (done true, written 0): the bridge never waits for it for ever
                if (cur != null && cur[4] == "0")
                {
                    if (reset != null) TalkDoneEvent(t, "0", "0", "0", null, AIChatReplay.LineHash(new byte[0]), reset);
                    else TalkDoneEvent(t, cur[0], cur[0], cur[1], cur[3], cur[2], "nothing more");
                    Note += "; the half-way read closed (done)";
                }
                return;
            }
            var tl = _timeLines != null ? _timeLines.Get(t.MemberDir ?? "") : AIChatReplay.TimeLine(AIChatReplay.EventFiles(t.MemberDir ?? ""));
            var talkSeqs = new HashSet<long>();
            foreach (var r in _c.Rows("SELECT committed_sequence FROM events WHERE member_id IN (SELECT member_id FROM members) AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'talk'")) talkSeqs.Add(long.Parse(r[0], CultureInfo.InvariantCulture));
            ev = Event(new AIMemEvent { Member = t.Member, Source = "mem", Kind = "state_snapshot", Src = "game", OccurredUtc = t.Utc, KnownUtc = t.Utc, PayloadSchema = "mem.snapshot/1",
                PayloadJson = "{\"part\":\"talk\",\"first\":true}" }).id;
            talkSeqs.Add(_seq);
            var seen = new HashSet<string>();
            // B11 재검수: up to the file's size at the attach (ChatBytes; after it the live path's), each line's place in the file
            // (file_line, schema 6) kept — on the lines put in and on the ones already there without it
            using (var aud = _c.Prepare("INSERT INTO utterance_audience(utterance_id, member_id, relation, play, committed_sequence) VALUES(?,?,?,?,?) ON CONFLICT(utterance_id, member_id) DO NOTHING"))
            using (var place = _c.Prepare("UPDATE utterances SET file_line = ? WHERE utterance_id = ? AND file_line IS NULL"))
                do
                {
                    var s = it.Current;
                    if (taken > 0 && (taken >= _chunkLines || end - from >= _chunkBytes)) { More = true; break; }
                    taken++; end = s.End; endLine = s.N + 1; lastRaw = s.Raw; lastLine = s.Line;
                    var u = AIChatReplay.FromFileLine(s.Line, m => m == t.Member, m => tl, out _);
                    if (u == null || !seen.Add(u.UtteranceId)) continue;
                    var at = _c.Rows("SELECT committed_sequence, file_line FROM utterances WHERE utterance_id = ?", u.UtteranceId);
                    // chatinc: the same id at a line before this read's first (a read before took it there): the first only
                    if (fromLine > 0 && at.Count == 1 && at[0][1] != null && long.Parse(at[0][1], CultureInfo.InvariantCulture) < fromLine) continue;
                    lines++;
                    if (!string.IsNullOrEmpty(u.LineJson) && _c.ScalarLong("SELECT json_valid(?)", 0, u.LineJson) != 1) continue;
                    if (at.Count == 0) { Utterance(u); added++; heard += u.Audience.Count; }
                    else if (talkSeqs.Contains(long.Parse(at[0][0], CultureInfo.InvariantCulture)))
                        foreach (var h in u.Audience) { aud.Again().Bind(1, u.UtteranceId).Bind(2, h.Member).Bind(3, h.Relation).Bind(4, h.Play < 0 ? null : (object)h.Play).Bind(5, _seq).Step(); heard++; }
                    // (a line written live keeps its audience; its place is still numbered)
                    place.Again().Bind(1, s.N).Bind(2, u.UtteranceId).Step();
                }
                while (it.MoveNext());
        }
        string tailId = null;
        try { if (AIMemRules.Js.Parse(lastLine) is Dictionary<string, object> d && d.TryGetValue("id", out var v)) tailId = v as string; } catch { }
        string cursor = "{\"from\":" + from.ToString(CultureInfo.InvariantCulture) + ",\"bytes\":" + end.ToString(CultureInfo.InvariantCulture) + ",\"line\":" + endLine.ToString(CultureInfo.InvariantCulture)
            + ",\"tail_id\":" + (tailId != null ? AIMemJson.S(tailId) : "null") + ",\"tail_hash\":\"" + AIChatReplay.LineHash(AIChatReplay.TailWindow(lastRaw)) + "\",\"to\":" + t.ChatBytes.ToString(CultureInfo.InvariantCulture)
            + ",\"done\":" + (More ? "false" : "true") + (reset != null ? ",\"reset\":" + AIMemJson.S(reset) : "") + "}";
        _c.Run("UPDATE events SET payload_json = json_set(payload_json, '$.written', json(?), '$.cursor', json(?)) WHERE event_id = ?", $"{{\"lines\":{lines},\"new\":{added},\"heard\":{heard}}}", cursor, ev);
        Note = $"MEMSQL: talk part {t.Member}: lines {fromLine}..{endLine - 1} (bytes {from}..{end} of {limit}), new {added}, heard {heard}, {sw.ElapsedMilliseconds} ms{(More ? ", more to come (the next chunk is posted)" : "")}{(reset != null ? "; talk cursor reset (" + reset + ")" : "")}";
    }

    // 기억 SQLite B5 (design v2 3.1a-2, 3.2 W9; v3 2.1 W9): the line (once: a line sent again keeps its first row) with where
    // its speaker stood and its notice kind, then its audience rows — a projection (the member's row made first; a row
    // already there stays: DO NOTHING). The feed gives only members attached to this writer and running then (N1).
    // B11 (schema 5): the chat file's line as written (line_json; checked as JSON before the batch, AIMemDb.Check).
    private void Utterance(AIMemUtterance u)
    {
        _c.Run("INSERT OR IGNORE INTO utterances(utterance_id, space, from_name, to_name, role, text, cut, at_utc, src_session, src_seq, committed_sequence, x, y, notice_kind, line_json) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            u.UtteranceId, u.Space ?? "world", u.From, u.To, u.Role, u.Text ?? "", u.Cut, u.AtUtc == 0 ? (object)null : u.AtUtc, u.SrcSession, u.SrcSeq == 0 ? (object)null : u.SrcSeq, _seq,
            u.HasTile ? (object)u.X : null, u.HasTile ? (object)u.Y : null, u.NoticeKind, string.IsNullOrEmpty(u.LineJson) ? null : u.LineJson);
        if (u.Audience.Count == 0) return;
        using (var ins = _c.Prepare("INSERT INTO utterance_audience(utterance_id, member_id, relation, play, committed_sequence) VALUES(?,?,?,?,?) ON CONFLICT(utterance_id, member_id) DO NOTHING"))
            foreach (var h in u.Audience)
            {
                Member(h.Member);
                ins.Again().Bind(1, u.UtteranceId).Bind(2, h.Member).Bind(3, h.Relation).Bind(4, h.Play < 0 ? null : (object)h.Play).Bind(5, _seq).Step();
            }
    }

    // prepared -> delivered / failed / uncertain; delivered is final (a receipt sent again, or a later failure, changes
    // nothing and never makes a second event). The personal event is made when it first becomes delivered: occurred =
    // when the utterance was said, known = when it was given to the member's input (design 7, 9.1).
    private void Exposure(AIMemExposure x)
    {
        Member(x.Member);
        var cur = _c.Rows("SELECT state FROM utterance_exposure WHERE exposure_id = ? AND utterance_id = ?", x.ExposureId, x.UtteranceId);
        string was = cur.Count == 1 ? cur[0][0] : null;
        if (was == "delivered" || was == "failed") return;   // final states: a late receipt changes nothing (failed = a sure failure, review 2026-11-15)
        object evId = null;
        if (x.State == "delivered")
        {
            var u = _c.Rows("SELECT at_utc, from_name FROM utterances WHERE utterance_id = ?", x.UtteranceId);
            long said = u.Count == 1 && u[0][0] != null ? long.Parse(u[0][0], CultureInfo.InvariantCulture) : 0;
            var e = new AIMemEvent
            {
                Member = x.Member, Source = "mem", Kind = "utterance_exposed", Src = "bridge", OccurredUtc = said, KnownUtc = x.AtUtc, PayloadSchema = "mem.exposure/1",
                PayloadJson = "{\"exposure_id\":" + AIMemJson.S(x.ExposureId) + ",\"utterance_id\":" + AIMemJson.S(x.UtteranceId) + ",\"request_id\":" + AIMemJson.S(x.RequestId ?? "")
                    + ",\"range\":" + AIMemJson.S(x.Range ?? "") + ",\"part_hash\":" + AIMemJson.S(x.PartHash ?? "") + ",\"evidence\":" + AIMemJson.S(x.Evidence ?? "") + "}",
            };
            if (u.Count == 1 && !string.IsNullOrEmpty(u[0][1])) e.Ents.Add("player:" + u[0][1]);
            evId = Event(e).id;
        }
        if (was == null)
            _c.Run("INSERT INTO utterance_exposure(exposure_id, utterance_id, member_id, request_id, in_talk, addressed, state, part_hash, part_range, evidence, prepared_sequence, state_sequence, exposed_utc, exposure_event) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                x.ExposureId, x.UtteranceId, x.Member, x.RequestId, x.InTalk, x.Addressed, x.State, x.PartHash, x.Range, x.Evidence,
                x.State == "prepared" ? (object)_seq : null, _seq, x.State == "delivered" ? (object)x.AtUtc : null, evId);
        else
            _c.Run("UPDATE utterance_exposure SET state = ?, evidence = COALESCE(?, evidence), part_hash = COALESCE(?, part_hash), part_range = COALESCE(?, part_range), state_sequence = ?, exposed_utc = ?, exposure_event = ? WHERE exposure_id = ? AND utterance_id = ?",
                x.State == "prepared" ? was : x.State, x.Evidence, x.PartHash, x.Range, _seq, x.State == "delivered" ? (object)x.AtUtc : null, evId, x.ExposureId, x.UtteranceId);
    }

    // A catalog version (stage C; checked by CheckCatalog): the version row (complete 0), its nodes and relations as the
    // package has them, an object_kind entity for every object kind (the common id that observations and grants
    // already use: one per ObjectID name), the links, the counts, complete = 1, then the activation — all in this
    // batch's one transaction. text null: the version is here already (same bytes): only the activation.
    private void Catalog(AIMemCatalogImport c, string text)
    {
        string id = c.CatalogId;
        if (text != null)
        {
            long ev = Event(new AIMemEvent
            {
                Member = null, Source = "mem", Kind = "catalog_imported", Src = "writer", OccurredUtc = _now, KnownUtc = _now, PayloadSchema = "mem.catalog/1",
                PayloadJson = "{\"catalog_id\":" + AIMemJson.S(id) + ",\"file_sha256\":" + AIMemJson.S(c.Sha256.ToLowerInvariant()) + ",\"package\":" + AIMemJson.S(System.IO.Path.GetFileName(c.PackagePath)) + "}",
            }).id;
            _c.Run(@"INSERT INTO catalog_versions(catalog_id, format, game_build, app_version, game_json, data_hash, file_sha256, source_file, sources_json, unresolved_json, complete, import_event, imported_sequence, imported_utc)
VALUES(?1, json_extract(?2, '$.format'), CAST(json_extract(?2, '$.game.steamBuildId') AS TEXT), json_extract(?2, '$.game.appVersion'), json_extract(?2, '$.game'), json_extract(?2, '$.data_hash'),
  ?3, ?4, json_extract(?2, '$.sources'), json_extract(?2, '$.unresolved'), 0, ?5, ?6, ?7)",
                id, text, c.Sha256.ToLowerInvariant(), System.IO.Path.GetFileName(c.PackagePath), ev, _seq, _now);
            _c.Run(@"INSERT INTO catalog_nodes(catalog_id, node_key, node_type, object_id, name, ko, en, node_json)
SELECT ?1, key, substr(key, 1, instr(key, ':') - 1), CASE WHEN key LIKE 'o:%' THEN json_extract(value, '$.id') END,
  json_extract(value, '$.name'), json_extract(value, '$.ko'), json_extract(value, '$.en'), value FROM json_each(?2, '$.nodes')", id, text);
            _c.Run(@"INSERT INTO catalog_relations(catalog_id, rel_ord, rel, from_key, to_key, attrs_json)
SELECT ?1, key, json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]'), CASE WHEN json_type(value, '$[3]') = 'object' THEN json_extract(value, '$[3]') END
FROM json_each(?2, '$.edges')", id, text);
            _c.Run(@"INSERT OR IGNORE INTO entities(kind, scope, catalog_id, source_id, name, static_json, created_sequence)
SELECT 'object_kind', 'game', '', name, name, json_object('object_id', object_id), ?2 FROM catalog_nodes WHERE catalog_id = ?1 AND node_type = 'o' AND name IS NOT NULL AND name <> ''", id, _seq);
            // same ObjectID name and (when the entity knows one) the same ObjectID number: the same kind (design 3.1)
            _c.Run(@"UPDATE catalog_nodes SET kind_entity = (SELECT e.entity_id FROM entities e WHERE e.kind = 'object_kind' AND e.scope = 'game' AND e.catalog_id = '' AND e.source_id = catalog_nodes.name
  AND (e.static_json IS NULL OR json_extract(e.static_json, '$.object_id') IS NULL OR json_extract(e.static_json, '$.object_id') = catalog_nodes.object_id))
WHERE catalog_id = ?1 AND node_type = 'o'", id);
            string conflicts = _c.Scalar(@"SELECT json_group_array(json_object('kind', n.name, 'catalog_object_id', n.object_id, 'recorded_object_id', json_extract(e.static_json, '$.object_id')))
FROM catalog_nodes n JOIN entities e ON e.kind = 'object_kind' AND e.scope = 'game' AND e.catalog_id = '' AND e.source_id = n.name
WHERE n.catalog_id = ?1 AND n.node_type = 'o' AND n.kind_entity IS NULL", id);
            _c.Run(@"UPDATE catalog_versions SET
  nodes = (SELECT COUNT(*) FROM catalog_nodes WHERE catalog_id = ?1),
  relations = (SELECT COUNT(*) FROM catalog_relations WHERE catalog_id = ?1),
  object_kinds = (SELECT COUNT(*) FROM catalog_nodes WHERE catalog_id = ?1 AND node_type = 'o'),
  kinds_linked = (SELECT COUNT(*) FROM catalog_nodes WHERE catalog_id = ?1 AND node_type = 'o' AND kind_entity IS NOT NULL),
  kind_conflicts_json = CASE WHEN ?2 = '[]' THEN NULL ELSE ?2 END,
  dangling = (SELECT COUNT(*) FROM catalog_relations r WHERE r.catalog_id = ?1 AND (
    NOT EXISTS(SELECT 1 FROM catalog_nodes n WHERE n.catalog_id = ?1 AND n.node_key = r.from_key) OR NOT EXISTS(SELECT 1 FROM catalog_nodes n WHERE n.catalog_id = ?1 AND n.node_key = r.to_key))),
  complete = 1
WHERE catalog_id = ?1", id, conflicts ?? "[]");
        }
        if (!c.Activate) return;
        string prev = _c.Scalar("SELECT active_catalog FROM database_meta WHERE id = 1");
        if (prev == id && _c.Scalar("SELECT game_version FROM catalog_activations ORDER BY committed_sequence DESC LIMIT 1") == c.GameVersion) return;
        if (_c.ScalarLong("SELECT complete FROM catalog_versions WHERE catalog_id = ?", 0, id) != 1) throw new AIMemInvalid("catalog " + id + " is not complete: not activated");
        _c.Run("INSERT INTO catalog_activations(committed_sequence, catalog_id, previous, game_version, activated_utc) VALUES(?,?,?,?,?)", _seq, id, prev, c.GameVersion, _now);
        _c.Run("UPDATE database_meta SET active_catalog = ? WHERE id = 1", id);
    }
}
