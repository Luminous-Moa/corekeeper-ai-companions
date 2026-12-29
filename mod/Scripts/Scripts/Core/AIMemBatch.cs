// AIMemBatch — one write to the world's memory database (기억 통합 SQLite 단계 A·B, 2026-11-15; design
// work/2026-11/2026-11-15-기억통합설계/design.md 9.2): a batch of immutable values made on the main thread from what the
// producers already hand to the record files (ExpRecorder's event line values, a goal run, a chest read, the cells and
// kinds newly seen). The writer thread never reads a live Unity entity: a record holds strings and numbers only.
// - Id: a UUID per batch. Epoch + SourceSeq: the producer epoch (one per AIMemWriter instance) and the accepted number
//   inside it, set when the writer accepts it (a batch handed again keeps its first epoch and number).
// - Hash: the input identity (FNV-1a 64 of the records' canonical text): the same Id with another Hash is refused
//   (design 9.3: a resubmitted batch is compared by UUID and input identity; only the original ACK is returned).
// - Records reference an event of the same batch by its index (EventIndex): observations, goal runs, grants and
//   exposures name their evidence event (design 5.2, 5.4).
// Unity-free (Tools/core-tests MemDbTests).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public abstract class AIMemRec
{
    public abstract string Tag { get; }
    public abstract void Canon(StringBuilder sb);
    protected static void F(StringBuilder sb, string v) { if (v == null) sb.Append('\u0002'); else sb.Append(v.Replace("\u001f", "\u001f\u001f")); sb.Append('\u001f'); }
    protected static void F(StringBuilder sb, long v) { sb.Append(v.ToString(CultureInfo.InvariantCulture)).Append('\u001f'); }
    protected static void F(StringBuilder sb, double v) { sb.Append(v.ToString("R", CultureInfo.InvariantCulture)).Append('\u001f'); }
    protected static void F(StringBuilder sb, bool v) { sb.Append(v ? '1' : '0').Append('\u001f'); }
}

// A personal (Member set) or explicitly shared (Member null) original record. Source "exp": an ExpRecorder event line
// (Session + SourceEventId are the line's sess / id); "mem": made by the memory feed (no source id).
public sealed class AIMemEvent : AIMemRec
{
    public string Member, Source = "exp", Session, Kind, Run, Src, Actor, PayloadSchema = "exp.d/1", PayloadJson = "{}";
    public long SourceEventId;            // 0: none
    public long OccurredUtc, KnownUtc;    // 0: not known (never replaced by the other)
    public double Play = -1;              // the character's play seconds (-1: not known)
    public List<string> Ents = new List<string>();
    // only when this member's run Run is open in the database (its start there, no end yet); else the record is skipped:
    // the unknown end ExpRecorder.Load gives a run it found open, replayed after the attach (review 2026-11-15)
    public bool IfRunOpen;
    public override string Tag => "ev";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, Source); F(sb, Session); F(sb, SourceEventId); F(sb, Kind); F(sb, Run); F(sb, Src); F(sb, Actor); if (IfRunOpen) F(sb, "if-run-open");
        F(sb, OccurredUtc); F(sb, KnownUtc); F(sb, Play); F(sb, PayloadSchema); F(sb, PayloadJson);
        F(sb, Ents.Count); foreach (var e in Ents) F(sb, e);
    }
}

// The character's play session (ExpRecorder.Sess): a row of play_sessions.
public sealed class AIMemSession : AIMemRec
{
    public string Member, Session;
    public long StartedUtc; public double Play;
    public override string Tag => "ss";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, Member); F(sb, Session); F(sb, StartedUtc); F(sb, Play); }
}

// A goal run's start / continue / end (the goal_runs projection; design 5.3: replaced / cancelled / unknown are kept
// apart from a failure). End carries ExpRun.ToJson() as it is in goals.jsonl.
public sealed class AIMemGoalRun : AIMemRec
{
    public string Member, RunId, Phase, Key, GoalKind, Item, To, Source, SourceRaw, Outcome, Cls, Cause, SummaryJson;
    public int Count, Got = -1, Took = -1, Moved = -1;
    public int EventIndex = -1;
    public bool IfRunOpen;   // as AIMemEvent.IfRunOpen: applied only to a run the database has open
    // 기억 SQLite B3 W2 (design v2 3.2 W2, v3 2.1 W2): an end's people near (AIMemFeed.NearbyNow, as AITeammates.NearbyNames
    // gives them: "name(AI)" / "name(호스트)", nearest first). NearbyKnown: they were looked at (even none) — goal_runs
    // nearby_known 1 and one nearby role per name on the end's event; false: not recorded (0, no rows)
    public bool NearbyKnown;
    public List<string> Nearby = new List<string>();
    public override string Tag => "gr";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); if (IfRunOpen) F(sb, "if-run-open"); F(sb, Member); F(sb, RunId); F(sb, Phase); F(sb, Key); F(sb, GoalKind); F(sb, Item); F(sb, To); F(sb, Source); F(sb, SourceRaw);
        F(sb, Outcome); F(sb, Cls); F(sb, Cause); F(sb, SummaryJson); F(sb, Count); F(sb, Got); F(sb, Took); F(sb, Moved); F(sb, EventIndex);
        if (NearbyKnown) { F(sb, "nearby"); F(sb, Nearby.Count); foreach (var n in Nearby) F(sb, n); }
    }
}

// One look at a chest (design 3.1, 5.2, 6): Aspect "contents" (opened, or read again after a recipe button: Via says
// which), "presence" (seen in view: its place and existence, not its contents), "absence" (its tile seen without it).
// InstanceKey: the mod's id of the real object (the ECS entity of this play: a new play is a new key — design 3.1: an
// object seen again whose sameness is not confirmed is a new instance, linked as an alternative at the same place).
public sealed class AIMemChest : AIMemRec
{
    public string Member, InstanceKey, KindName, Aspect, Via;
    public int KindId, X, Y, Slots = -1, Free = -1;
    public bool Complete;
    public long ObservedUtc;
    public List<KeyValuePair<string, int>> Items = new List<KeyValuePair<string, int>>();   // kind name, amount (contents only)
    public List<int> ItemIds = new List<int>();                                            // the kinds' ObjectID numbers (same order; 0 = not known)
    public int EventIndex = -1;
    public override string Tag => "ch";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, InstanceKey); F(sb, KindName); F(sb, KindId); F(sb, Aspect); F(sb, Via); F(sb, X); F(sb, Y); F(sb, Slots); F(sb, Free);
        F(sb, Complete); F(sb, ObservedUtc); F(sb, EventIndex); F(sb, Items.Count);
        for (int i = 0; i < Items.Count; i++) { F(sb, Items[i].Key); F(sb, Items[i].Value); F(sb, i < ItemIds.Count ? ItemIds[i] : 0); }
    }
}

// 기억 SQLite B3 W8 (design v2 3.2 W8, v3 2.1 W8): the exit an exit_result event (its EventIndex) is about — the exit
// node (Key: travel-memory's exit key "g:x,y:D") by the role exit, and the event's place (the gate tile, its 16-tile cell).
public sealed class AIMemExit : AIMemRec
{
    public string Member, Key;
    public int X, Y;
    public int EventIndex = -1;
    public override string Tag => "xr";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, Member); F(sb, Key); F(sb, X); F(sb, Y); F(sb, EventIndex); }
}

// 기억 SQLite B3 W7 / B4 W6 (design v2 2.1 station, 3.2 W6 W7): one look at a crafting station or a cooking pot, as AIMemChest
// is for a chest without contents — Aspect presence (Via in_view: seen; placed: this member just placed it) or absence (its
// tile seen without that kind twice: the instance this member last saw there of that kind; none known: no observation).
// InstanceKey: this play's ECS entity (AIMemSql.Key), the same identity rule as a chest (R3).
public sealed class AIMemStation : AIMemRec
{
    public string Member, InstanceKey, KindName, Aspect, Via;
    public int KindId, X, Y;
    public long ObservedUtc;
    public int EventIndex = -1;
    public override string Tag => "sn";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, InstanceKey); F(sb, KindName); F(sb, KindId); F(sb, Aspect); F(sb, Via); F(sb, X); F(sb, Y); F(sb, ObservedUtc); F(sb, EventIndex);
    }
}

// 희귀 자연 채집물 (design work/2026-11/2026-11-23-희귀채집물/design.md 3.1): one look at a rare natural find — the find node of
// its kind and base tile (entities.kind 'find', source "<ObjectID>:<x>,<y>", instance_of its kind), occupancy_key
// AIMemFeed.FindKey, its footprint W x H as span (absence: W = H = 0, the last presence's span). Aspect presence | absence.
public sealed class AIMemFind : AIMemRec
{
    public string Member, KindName, Aspect;
    public int KindId, X, Y, W, H;
    public long ObservedUtc;
    public int EventIndex = -1;
    public override string Tag => "fd";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, KindName); F(sb, KindId); F(sb, X); F(sb, Y); F(sb, W); F(sb, H); F(sb, Aspect); F(sb, ObservedUtc); F(sb, EventIndex);
    }
}

// 기억 SQLite B3 W7 (design v2 3.2 W7, v3 2.1 W7, D6): what an object_placed event (its EventIndex) placed — the chest or
// station node by the role placed. A station also gets its presence observation via placed (AIMemStation); a chest's is
// the contents read via placed that AIBase.NoteOpened sends (AIMemChest). Never made for an object moved here (D6).
public sealed class AIMemPlaced : AIMemRec
{
    public string Member, Object, InstanceKey, KindName;   // Object: chest | station
    public int KindId, X, Y;
    public long ObservedUtc;
    public int EventIndex = -1;
    public override string Tag => "pl";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, Member); F(sb, Object); F(sb, InstanceKey); F(sb, KindName); F(sb, KindId); F(sb, X); F(sb, Y); F(sb, ObservedUtc); F(sb, EventIndex); }
}

// 기억 SQLite B4 W4 W5 (design v2 2.3 tile_marks, 3.2 W4 W5): ore / water tiles and farm plots of one mark, as one tick
// saw them (the tile_marks projection, upserted, the evidence event EventIndex). Each item: State present (newly seen, its
// kind changed, seen again after gone), gone (forgotten by the game), seen (seen again unchanged: last_seen only — a row
// the database does not have yet is made present). What: the ore's kind (ObjectID name; null: none / not an ore).
public sealed class AIMemMarks : AIMemRec
{
    public sealed class Item
    {
        public int X, Y, WhatId, Tileset = -1;   // Tileset -1: not known
        public string State, What;
    }
    public string Member, CoordSys = "world", Mark;   // Mark: ore | water | farm
    public long ObservedUtc;
    public int EventIndex = -1;
    public List<Item> Items = new List<Item>();
    public override string Tag => "tm";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, CoordSys); F(sb, Mark); F(sb, ObservedUtc); F(sb, EventIndex); F(sb, Items.Count);
        foreach (var i in Items) { F(sb, i.X); F(sb, i.Y); F(sb, i.State); F(sb, i.What); F(sb, i.WhatId); F(sb, i.Tileset); }
    }
}

// Cells newly seen in view (1x1 tiles by default; cell size and coordinate system are explicit).
public sealed class AIMemCells : AIMemRec
{
    public string Member, CoordSys = "world", State;   // State: seen
    public int CellSize = 1;
    public List<int> Cells = new List<int>();          // x0, y0, x1, y1, …
    public long ObservedUtc;
    public int EventIndex = -1;
    public override string Tag => "ce";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, CoordSys); F(sb, State); F(sb, CellSize); F(sb, ObservedUtc); F(sb, EventIndex); F(sb, Cells.Count);
        foreach (var c in Cells) F(sb, c);
    }
}

// What the character came to know of a game kind and how (design 5.1 knowledge_grants, 8.1: seen / held kept apart).
// Catalog "" until the catalog (stage C) binds the kind to a catalog version.
public sealed class AIMemGrant : AIMemRec
{
    public string Member, TargetKind = "object_kind", Target, GrantType, Catalog = "";
    public int TargetId;
    public long KnownUtc;
    public int EventIndex = -1;
    public override string Tag => "gt";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, Member); F(sb, TargetKind); F(sb, Target); F(sb, TargetId); F(sb, GrantType); F(sb, Catalog); F(sb, KnownUtc); F(sb, EventIndex); }
}

// 기억 SQLite B6 W12 (design v2 3.2 W12, 8 Q1; design-v3 2.1 W12, J7): what the game holds of one member when it is attached
// ("접속 때 지니던 기억"), handed as values once per attach — Part memory: the remembered ores, water tiles, own farm plots,
// crafting stations and pots, chests (with their last contents); Part avoid: the avoid zones in force. Never the event
// history. The writer thread puts in only what the database's current state lacks or holds otherwise (AIMemApply.Snapshot:
// all of it on the member's first attach in this database generation, the differences after); Seen is the game's own
// time for the item (memory.json's seen / since / opened), not the attach.
public sealed class AIMemSnapshot : AIMemRec
{
    public sealed class Tile { public string Mark, What; public int X, Y, WhatId, Tileset = -1; public long Seen; }   // Mark ore | water | farm; What: an ore's kind (null: none)
    public sealed class Thing
    {
        public string Object, KindName;   // Object chest | station (a pot is a station)
        public int KindId, X, Y, Slots = -1, Free = -1;
        public long Seen, Opened;          // Opened > 0: a chest's contents as last read then (Items)
        public bool Placed;                // this member placed it (memory.json's placed)
        public List<KeyValuePair<string, int>> Items = new List<KeyValuePair<string, int>>();
        public List<int> ItemIds = new List<int>();
    }
    public sealed class Zone { public string At, Why; public int X, Y, R; public bool HasTile; public long Set; }
    public string Member, Part;   // Part memory | avoid | travel
    public bool Live;             // B11 R5: a part sent during the play (AIMemSql.AvoidChanged), not at the attach
    public long Utc;              // when it was taken
    public readonly List<Tile> Tiles = new List<Tile>();
    public readonly List<Thing> Things = new List<Thing>();
    public readonly List<Zone> Zones = new List<Zone>();
    // 기억 SQLite B11 (design work/2026-11/2026-11-24-B묶음6-LINKS-DB/design.md 2.2, 3.2; HEAD decisions 2 and the H2/H3 one):
    // Part memory also carries the rare finds (AIRareFindBook: First / Seen as the game holds them), FindsKept (the book's
    // Ever: memory.json keeps the finds' arrays), the objects hit without damage (NoDamage) and the seen / visited cells;
    // Part travel the exit records as AITravel holds them (travel-memory.json's exitKeys … exitSeq) and its ExitSeq.
    public sealed class FindSnap { public string KindName; public int KindId, X, Y, W = 1, H = 1; public long First, Seen; }
    public sealed class NoDamageSnap { public string KindName; public int KindId, X, Y; public long Seen; }
    public sealed class ExitSnap { public string Key, Outcome; public int Steps, Visits, Seq; }
    public readonly List<FindSnap> Finds = new List<FindSnap>();
    public bool FindsKept;
    public readonly List<NoDamageSnap> NoDamage = new List<NoDamageSnap>();
    public readonly List<int> Seen = new List<int>();   // observed tile coordinates x0, y0, x1, y1 … (Part travel)
    public int HeldSeenCells;   // held seen-cell count when cells are synced separately via AIMemCellsSync
    public readonly List<int> ImmuneOresGone = new List<int>();   // immune wall tile coordinates x0, y0 … (Part memory; clears stale SQLite present ores)
    public readonly List<string> PurgedStationKinds = new List<string>();   // non-station object kinds (e.g. cattle) purged from current SQLite station rows on attach
    public int CellSize = 1;
    public readonly List<ExitSnap> Exits = new List<ExitSnap>();
    public int ExitSeq;
    public override string Tag => "snap";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, Part); F(sb, Utc); F(sb, Live);
        F(sb, Tiles.Count); foreach (var t in Tiles) { F(sb, t.Mark); F(sb, t.X); F(sb, t.Y); F(sb, t.What); F(sb, t.WhatId); F(sb, t.Tileset); F(sb, t.Seen); }
        F(sb, Things.Count);
        foreach (var t in Things)
        {
            F(sb, t.Object); F(sb, t.KindName); F(sb, t.KindId); F(sb, t.X); F(sb, t.Y); F(sb, t.Seen); F(sb, t.Opened); F(sb, t.Placed); F(sb, t.Slots); F(sb, t.Free);
            F(sb, t.Items.Count); foreach (var kv in t.Items) { F(sb, kv.Key); F(sb, kv.Value); }
            F(sb, t.ItemIds.Count); foreach (var n in t.ItemIds) F(sb, n);
        }
        F(sb, Zones.Count); foreach (var z in Zones) { F(sb, z.At); F(sb, z.X); F(sb, z.Y); F(sb, z.HasTile); F(sb, z.R); F(sb, z.Why); F(sb, z.Set); }
        F(sb, Finds.Count); foreach (var f in Finds) { F(sb, f.KindName); F(sb, f.KindId); F(sb, f.X); F(sb, f.Y); F(sb, f.W); F(sb, f.H); F(sb, f.First); F(sb, f.Seen); }
        F(sb, FindsKept);
        F(sb, NoDamage.Count); foreach (var n in NoDamage) { F(sb, n.KindName); F(sb, n.KindId); F(sb, n.X); F(sb, n.Y); F(sb, n.Seen); }
        F(sb, Seen.Count); foreach (var c in Seen) F(sb, c);
        if (HeldSeenCells > 0) F(sb, HeldSeenCells);
        F(sb, CellSize);
        F(sb, Exits.Count); foreach (var x in Exits) { F(sb, x.Key); F(sb, x.Outcome); F(sb, x.Steps); F(sb, x.Visits); F(sb, x.Seq); }
        F(sb, ExitSeq);
        if (ImmuneOresGone.Count > 0) { F(sb, ImmuneOresGone.Count); foreach (var c in ImmuneOresGone) F(sb, c); }
        if (PurgedStationKinds.Count > 0) { F(sb, PurgedStationKinds.Count); foreach (var k in PurgedStationKinds) F(sb, k); }
    }
}

// 기억 SQLite B11 검수 중요-1 (HEAD 2026-11-24): the attach snapshot's talk part — the world chat file's lines the database does
// not have yet (said before it took the world's talk), read by the writer thread from ChatPath (shared: the game appends to
// it) and put in as utterances with line_json, the audience this member alone by the time line rule of its own event files
// in MemberDir (Core/AIChatReplay.cs, the bridge's heardRow). Never a line written live (W9 decided its audience then).
public sealed class AIMemTalk : AIMemRec
{
    public string Member, ChatPath, MemberDir;
    public long Utc, ChatBytes;   // ChatBytes (B11 재검수): the chat file's size at the attach — the talk part reads up to it
    public override string Tag => "talk";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, Member); F(sb, ChatPath); F(sb, MemberDir); F(sb, Utc); F(sb, ChatBytes); }
}

// Chunked sync of observed tile coordinates on attach (spatial_cells): skips cells already in DB and commits missing
// cells in bounded chunks so a large world map never blocks the single writer thread.
public sealed class AIMemCellsSync : AIMemRec
{
    public string Member, CoordSys = "world", State = "seen", Digest;
    public int CellSize = 1, Offset;
    public long Utc;
    public int[] Cells;   // x0, y0, x1, y1 ... (shared immutable array across chunks)
    public override string Tag => "cs";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, CoordSys); F(sb, State); F(sb, CellSize); F(sb, Utc); F(sb, Offset);
        F(sb, Cells != null ? Cells.Length : 0); F(sb, Digest ?? ComputeDigest(Cells));
    }

    public static string ComputeDigest(int[] cells)
    {
        ulong h = 14695981039346656037UL;
        if (cells != null)
            for (int i = 0; i < cells.Length; i++)
            {
                uint v = (uint)cells[i];
                h ^= v & 0xff; h *= 1099511628211UL;
                h ^= (v >> 8) & 0xff; h *= 1099511628211UL;
                h ^= (v >> 16) & 0xff; h *= 1099511628211UL;
                h ^= (v >> 24) & 0xff; h *= 1099511628211UL;
            }
        return h.ToString("x16");
    }
}

// Auto-backfill of missing exp event IDs inside [minId..maxId] from the member's events*.jsonl files on attach.
public sealed class AIMemExpBackfill : AIMemRec
{
    public string Member, MemberDir;
    public long Utc;
    public override string Tag => "bf";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, Member); F(sb, MemberDir); F(sb, Utc); }
}

// A shared utterance as said (design 5.2 utterances): not anyone's personal knowledge by itself.
// 기억 SQLite B5 (design v2 2.3, 3.2 W9; v3 2.1 W9, N1): + where the speaker stood (HasTile, X, Y), a notice line's kind
// (NoticeKind: the chat file's notice_kind, null for a host / member line) and its audience — who of the members attached to
// the database was in the world, its clock running, when the line was said (utterance_audience: said / addressed /
// present, with that member's play seconds then). Shared: the batch has no member; each audience row names its member.
public sealed class AIMemUtterance : AIMemRec
{
    public string UtteranceId, Space = "world", From, To, Role, Text, SrcSession, NoticeKind;
    // 기억 SQLite B11 (schema 5, design work/2026-11/2026-11-24-B묶음6-LINKS-DB/design.md 2.3, 3.3): the chat file's line as
    // written (AIChatFile.Json, no line break) — the bridge reads a heard line from it as from the file (null: not given)
    public string LineJson;
    public long AtUtc, SrcSeq;
    public bool Cut;   // the producer cut the text (the 2000-char cap): not the whole original
    public bool HasTile; public int X, Y;
    public sealed class Hearer { public string Member, Relation; public double Play = -1; }
    public readonly List<Hearer> Audience = new List<Hearer>();
    public override string Tag => "ut";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, UtteranceId); F(sb, Space); F(sb, From); F(sb, To); F(sb, Role); F(sb, Text); F(sb, SrcSession); F(sb, AtUtc); F(sb, SrcSeq); F(sb, Cut);
        F(sb, NoticeKind); F(sb, HasTile); F(sb, X); F(sb, Y); F(sb, LineJson);
        F(sb, Audience.Count); foreach (var h in Audience) { F(sb, h.Member); F(sb, h.Relation); F(sb, h.Play); }
    }
}

// A receipt about an utterance given to a member's input (design 5.2 utterance_exposure, 9.1 R2): prepared (not known),
// delivered (known from AtUtc: the writer makes the personal event when the receipt first becomes delivered, so a
// receipt sent again never makes a second one), failed, uncertain (never counted as known).
public sealed class AIMemExposure : AIMemRec
{
    public string Member, ExposureId, UtteranceId, RequestId, State, PartHash, Range, Evidence;
    public long AtUtc;
    public bool InTalk, Addressed;   // the member was in the talk / the utterance was addressed to it (when it was said)
    public override string Tag => "ex";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member); F(sb, ExposureId); F(sb, UtteranceId); F(sb, RequestId); F(sb, State); F(sb, PartHash); F(sb, Range); F(sb, Evidence);
        F(sb, AtUtc); F(sb, InTalk); F(sb, Addressed);
    }
}

// A game-knowledge catalog version to import into the database (기억 통합 SQLite 단계 C, 2026-11-15; design 5.1, 8.3,
// 9.1, 11.2). The package is the knowledge graph the bridge already loads (Tools/knowledge/memcatalog.mjs exports
// kg.loadGraph — graph.json with the extra names — as one JSON file); the record carries only its catalog id, path and
// the SHA-256 of its bytes (from the package folder's current.txt). The writer thread reads and checks the file and
// imports it in ONE transaction (nodes, relations, the object kinds linked to the common object_kind entities, then
// complete = 1 and the activation), so a reader sees the old active catalog (or none: not ready) until the commit and
// never a part of it. A package that does not match (missing, other bytes, another id, not the format, counts that
// do not add up) is rejected (resolved without rows): it can never succeed, and by R1 it would stop the database.
public sealed class AIMemCatalogImport : AIMemRec
{
    public const string Format = "ck-memcatalog/1";
    public const string Folder = "memsql-catalog";   // AIPlayers/memsql-catalog/{current.txt, <catalog id>.json}
    public string CatalogId, PackagePath, Sha256;
    // The running game's Application.version. A mismatch warns only when both versions are known.
    public string GameVersion;
    public bool Activate = true;
    public override string Tag => "cat";
    public override void Canon(StringBuilder sb) { F(sb, Tag); F(sb, CatalogId); F(sb, PackagePath); F(sb, Sha256); F(sb, Activate); F(sb, GameVersion); }

    // The package named by <dir>/current.txt ("<catalog id> <sha256 of the file>"), or null (why says what is missing).
    // Reads only that small text file (the package itself is read by the writer thread).
    public static AIMemCatalogImport FromFolder(string dir, out string why)
    {
        why = null;
        string cur = System.IO.Path.Combine(dir ?? "", "current.txt");
        if (!System.IO.File.Exists(cur)) { why = "no " + cur; return null; }
        string[] p = System.IO.File.ReadAllText(cur).Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 2 || p[0].IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || p[0].Contains("..") || p[1].Length != 64) { why = cur + " is not \"<catalog id> <sha256>\""; return null; }
        return new AIMemCatalogImport { CatalogId = p[0], Sha256 = p[1].ToLowerInvariant(), PackagePath = System.IO.Path.Combine(dir, p[0] + ".json") };
    }
}

// Idempotent creature experience sync on attach: only missing knowledge_grants emit evidence events on the writer thread.
public sealed class AIMemExpSync : AIMemRec
{
    public string Member;
    public readonly List<(string Name, int Id, long Utc)> Seen = new List<(string, int, long)>();
    public readonly List<(string Name, int Id, long Utc)> Fought = new List<(string, int, long)>();
    public readonly List<(string Key, long Utc)> Patterns = new List<(string, long)>();
    public readonly List<(string Key, long Utc)> Variants = new List<(string, long)>();
    public override string Tag => "exs";
    public override void Canon(StringBuilder sb)
    {
        F(sb, Tag); F(sb, Member);
        F(sb, Seen.Count); foreach (var x in Seen) { F(sb, x.Name); F(sb, x.Id); F(sb, x.Utc); }
        F(sb, Fought.Count); foreach (var x in Fought) { F(sb, x.Name); F(sb, x.Id); F(sb, x.Utc); }
        F(sb, Patterns.Count); foreach (var x in Patterns) { F(sb, x.Key); F(sb, x.Utc); }
        F(sb, Variants.Count); foreach (var x in Variants) { F(sb, x.Key); F(sb, x.Utc); }
    }
}

public sealed class AIMemBatch
{
    public readonly string Id;
    public readonly string Member;   // the owner of the personal records (null: shared records only)
    public readonly string Kind;     // what made it (exp, chest, cells, known, exposure, utterance, test …): said in write_batches
    public string Epoch;             // set at accept
    public long SourceSeq;           // set at accept
    public int ReadFailures;         // the writer's: tries its catalog package could not be read (locked); not part of the input
    public readonly List<AIMemRec> Records = new List<AIMemRec>();
    private string _hash;

    public AIMemBatch(string member, string kind, string id = null)
    {
        Member = member; Kind = kind ?? "";
        Id = id ?? Guid.NewGuid().ToString("N");
    }

    public int Add(AIMemRec r) { Records.Add(r); _hash = null; return Records.Count - 1; }

    // the input identity: the records only (not the epoch / number, which a resubmission keeps anyway)
    public string Hash
    {
        get
        {
            if (_hash != null) return _hash;
            var sb = new StringBuilder();
            sb.Append(Member ?? "\u0002").Append('\u001e').Append(Kind).Append('\u001e');
            foreach (var r in Records) { r.Canon(sb); sb.Append('\u001e'); }
            var b = Encoding.UTF8.GetBytes(sb.ToString());
            ulong h = 14695981039346656037UL;
            foreach (var x in b) { h ^= x; h *= 1099511628211UL; }
            return _hash = h.ToString("x16") + ":" + b.Length.ToString(CultureInfo.InvariantCulture);
        }
    }
}

// The writer's answer after a commit (design 9.2 4: the original batch id and the DB's committed sequence). Duplicate:
// the batch was committed before (a resubmission after a commit whose ACK was lost) — nothing was applied again.
public struct AIMemAck
{
    public string BatchId, Epoch, Member, Kind;
    public long SourceSeq, Committed;
    public bool Duplicate;
    public string Rejected;   // not null: resolved without data (a reference the writer found missing: why); its sequence number is used
    public bool Conflict;     // the same batch id came again with other records: nothing applied, the first one stands (Committed: its number)
    public bool More;         // chatinc / cells_sync / exp_backfill: stopped at chunk limit — the feed posts the next chunk
    public int NextOffset;    // cells_sync: next pair offset when More is true
    public override string ToString() => $"ack {BatchId} {Epoch}#{SourceSeq} -> {Committed}{(Duplicate ? " (already committed)" : "")}{(Conflict ? " (CONFLICT: other records under a committed id)" : "")}{(Rejected != null ? " (rejected: " + Rejected + ")" : "")}{(More ? " (more to come)" : "")}";
}

// JSON strings for the payloads the memory feed makes (the same escapes as ExpJson.S; kept here so the database files
// need nothing else of the mod)
public static class AIMemJson
{
    public static string S(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c); break;
            }
        }
        return sb.Append('"').ToString();
    }

    public static string Arr(IEnumerable<string> xs)
    {
        var sb = new StringBuilder("[");
        bool first = true;
        if (xs != null) foreach (var x in xs) { if (!first) sb.Append(','); first = false; sb.Append(S(x)); }
        return sb.Append(']').ToString();
    }
}
