using System;

internal static class AIMemSchema
{
    public const int SchemaVersion = 6;   // 5 (기억 SQLite B11): utterances.line_json; 6 (B11 재검수): utterances.file_line

    // ------------------------------------------------------------------ schema 1

    public const string Schema1 = @"
CREATE TABLE database_meta(
  id INTEGER PRIMARY KEY CHECK(id = 1),
  world_id TEXT NOT NULL,
  generation_id TEXT NOT NULL,
  schema_version INTEGER NOT NULL,
  active_catalog TEXT,
  committed_sequence INTEGER NOT NULL DEFAULT 0,
  created_utc INTEGER NOT NULL,
  ready INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE write_batches(
  batch_uuid TEXT PRIMARY KEY,
  producer_epoch TEXT NOT NULL,
  source_seq INTEGER NOT NULL,
  input_hash TEXT NOT NULL,
  committed_sequence INTEGER NOT NULL UNIQUE,
  member_id TEXT,
  kind TEXT NOT NULL,
  records INTEGER NOT NULL,
  status TEXT NOT NULL DEFAULT 'applied' CHECK(status IN ('applied','rejected')),
  reason TEXT,
  committed_utc INTEGER NOT NULL,
  UNIQUE(producer_epoch, source_seq)
);
CREATE TABLE members(
  member_id TEXT PRIMARY KEY,
  first_sequence INTEGER NOT NULL
);
CREATE TABLE entities(
  entity_id INTEGER PRIMARY KEY,
  kind TEXT NOT NULL,
  scope TEXT NOT NULL,
  catalog_id TEXT NOT NULL DEFAULT '',
  source_id TEXT NOT NULL,
  name TEXT,
  static_json TEXT CHECK(static_json IS NULL OR json_valid(static_json)),
  created_sequence INTEGER NOT NULL,
  UNIQUE(kind, scope, catalog_id, source_id)
);
CREATE INDEX ix_entities_name ON entities(name);
CREATE INDEX ix_entities_source ON entities(source_id, kind);
CREATE TABLE play_sessions(
  member_id TEXT NOT NULL REFERENCES members(member_id),
  session_id TEXT NOT NULL,
  started_utc INTEGER,
  started_play REAL,
  first_sequence INTEGER NOT NULL,
  PRIMARY KEY(member_id, session_id)
);
CREATE TABLE events(
  event_id INTEGER PRIMARY KEY,
  scope TEXT NOT NULL CHECK(scope IN ('member','shared')),
  member_id TEXT REFERENCES members(member_id),
  session_id TEXT,
  source TEXT NOT NULL,
  source_event_id INTEGER,
  kind TEXT NOT NULL,
  actor TEXT,
  run_id TEXT,
  src TEXT,
  occurred_utc INTEGER,
  known_utc INTEGER,
  play REAL,
  committed_sequence INTEGER NOT NULL,
  payload_schema TEXT NOT NULL,
  payload_json TEXT NOT NULL CHECK(json_valid(payload_json)),
  CHECK((scope = 'member') = (member_id IS NOT NULL)),
  FOREIGN KEY(member_id, session_id) REFERENCES play_sessions(member_id, session_id)
);
CREATE UNIQUE INDEX ux_events_source ON events(member_id, source, session_id, source_event_id) WHERE source_event_id IS NOT NULL;
CREATE INDEX ix_events_member_seq ON events(scope, member_id, committed_sequence);
CREATE INDEX ix_events_member_kind ON events(member_id, kind, occurred_utc);
CREATE INDEX ix_events_run ON events(member_id, run_id);
CREATE TABLE event_entities(
  event_id INTEGER NOT NULL REFERENCES events(event_id),
  ord INTEGER NOT NULL,
  entity_id INTEGER NOT NULL REFERENCES entities(entity_id),
  role TEXT NOT NULL,
  PRIMARY KEY(event_id, ord)
);
CREATE INDEX ix_ee_entity ON event_entities(entity_id, role, event_id);
CREATE TABLE goal_runs(
  member_id TEXT NOT NULL REFERENCES members(member_id),
  run_id TEXT NOT NULL,
  goal_key TEXT,
  goal_kind TEXT,
  target_entity INTEGER REFERENCES entities(entity_id),
  to_name TEXT,
  source TEXT,
  source_raw TEXT,
  count INTEGER,
  continues INTEGER NOT NULL DEFAULT 0,
  start_event INTEGER REFERENCES events(event_id),
  end_event INTEGER REFERENCES events(event_id),
  outcome TEXT,
  cls TEXT,
  cause TEXT,
  got INTEGER,
  took INTEGER,
  moved INTEGER,
  summary_json TEXT CHECK(summary_json IS NULL OR json_valid(summary_json)),
  start_sequence INTEGER,
  end_sequence INTEGER,
  PRIMARY KEY(member_id, run_id)
);
CREATE INDEX ix_goal_runs_state ON goal_runs(member_id, outcome, target_entity);
CREATE TABLE observations(
  observation_id INTEGER PRIMARY KEY,
  member_id TEXT NOT NULL REFERENCES members(member_id),
  entity_id INTEGER REFERENCES entities(entity_id),
  aspect TEXT NOT NULL CHECK(aspect IN ('contents','presence','absence')),
  evidence_event INTEGER NOT NULL REFERENCES events(event_id),
  observed_utc INTEGER NOT NULL,
  complete INTEGER NOT NULL,
  via TEXT,
  coord_sys TEXT NOT NULL DEFAULT 'world',
  x INTEGER,
  y INTEGER,
  span_w INTEGER NOT NULL DEFAULT 1,
  span_h INTEGER NOT NULL DEFAULT 1,
  occupancy_key TEXT,
  identity TEXT NOT NULL CHECK(identity IN ('first','session','unconfirmed','after_absence','stable')),
  alt_of INTEGER REFERENCES observations(observation_id),
  slots INTEGER,
  free INTEGER,
  committed_sequence INTEGER NOT NULL,
  CHECK(aspect = 'absence' OR entity_id IS NOT NULL)
);
CREATE INDEX ix_obs_entity ON observations(member_id, entity_id, aspect, observation_id);
CREATE INDEX ix_obs_occ ON observations(member_id, occupancy_key, aspect, observation_id);
CREATE INDEX ix_obs_tile ON observations(member_id, coord_sys, x, y);
CREATE TABLE observation_items(
  observation_id INTEGER NOT NULL REFERENCES observations(observation_id),
  slot INTEGER NOT NULL,
  kind_entity INTEGER NOT NULL REFERENCES entities(entity_id),
  amount INTEGER NOT NULL,
  state_json TEXT,
  PRIMARY KEY(observation_id, slot)
);
CREATE INDEX ix_obs_items_kind ON observation_items(kind_entity, observation_id);
CREATE TABLE entity_links(
  link_id INTEGER PRIMARY KEY,
  member_id TEXT NOT NULL DEFAULT '',
  from_entity INTEGER NOT NULL REFERENCES entities(entity_id),
  relation TEXT NOT NULL,
  to_entity INTEGER NOT NULL REFERENCES entities(entity_id),
  evidence_observation INTEGER REFERENCES observations(observation_id),
  committed_sequence INTEGER NOT NULL,
  UNIQUE(member_id, from_entity, relation, to_entity)
);
CREATE INDEX ix_links_to ON entity_links(to_entity, relation);
CREATE TABLE spatial_cells(
  member_id TEXT NOT NULL REFERENCES members(member_id),
  coord_sys TEXT NOT NULL,
  cell_size INTEGER NOT NULL,
  cx INTEGER NOT NULL,
  cy INTEGER NOT NULL,
  state TEXT NOT NULL CHECK(state IN ('seen','visited')),
  first_event INTEGER NOT NULL REFERENCES events(event_id),
  last_event INTEGER NOT NULL REFERENCES events(event_id),
  first_sequence INTEGER NOT NULL,
  last_sequence INTEGER NOT NULL,
  first_utc INTEGER,
  last_utc INTEGER,
  PRIMARY KEY(member_id, coord_sys, cell_size, cx, cy, state)
);
CREATE TABLE knowledge_grants(
  grant_id INTEGER PRIMARY KEY,
  member_id TEXT NOT NULL REFERENCES members(member_id),
  catalog_id TEXT NOT NULL DEFAULT '',
  target_entity INTEGER NOT NULL REFERENCES entities(entity_id),
  grant_type TEXT NOT NULL,
  evidence_event INTEGER NOT NULL REFERENCES events(event_id),
  known_utc INTEGER,
  known_sequence INTEGER NOT NULL,
  UNIQUE(member_id, catalog_id, target_entity, grant_type)
);
CREATE INDEX ix_grants_seq ON knowledge_grants(member_id, known_sequence);
CREATE TABLE utterances(
  utterance_id TEXT PRIMARY KEY,
  space TEXT NOT NULL,
  from_name TEXT,
  to_name TEXT,
  role TEXT NOT NULL CHECK(role IN ('host','member','notice')),
  text TEXT NOT NULL,
  cut INTEGER NOT NULL DEFAULT 0,
  at_utc INTEGER,
  src_session TEXT,
  src_seq INTEGER,
  committed_sequence INTEGER NOT NULL
);
CREATE INDEX ix_utt_space ON utterances(space, at_utc);
CREATE INDEX ix_utt_from ON utterances(from_name, at_utc);
CREATE TABLE utterance_exposure(
  exposure_id TEXT NOT NULL,
  utterance_id TEXT NOT NULL REFERENCES utterances(utterance_id),
  member_id TEXT NOT NULL REFERENCES members(member_id),
  request_id TEXT,
  in_talk INTEGER NOT NULL DEFAULT 0,
  addressed INTEGER NOT NULL DEFAULT 0,
  state TEXT NOT NULL CHECK(state IN ('prepared','delivered','failed','uncertain')),
  part_hash TEXT,
  part_range TEXT,
  evidence TEXT,
  prepared_sequence INTEGER,
  state_sequence INTEGER NOT NULL,
  exposed_utc INTEGER,
  exposure_event INTEGER REFERENCES events(event_id),
  PRIMARY KEY(exposure_id, utterance_id)
);
CREATE INDEX ix_exposure_member ON utterance_exposure(member_id, state, state_sequence);
CREATE INDEX ix_exposure_utt ON utterance_exposure(utterance_id, member_id);
CREATE VIEW v_chest_current AS
WITH last AS (
  SELECT member_id, occupancy_key, MAX(observation_id) AS oid FROM observations WHERE occupancy_key IS NOT NULL GROUP BY member_id, occupancy_key),
gone AS (
  SELECT member_id, occupancy_key, MAX(observation_id) AS oid FROM observations WHERE aspect = 'absence' AND occupancy_key IS NOT NULL GROUP BY member_id, occupancy_key),
cur AS (
  SELECT o.member_id, o.occupancy_key, o.entity_id, o.x, o.y, o.observation_id AS last_oid, COALESCE(g.oid, 0) AS gone_oid
  FROM last l JOIN observations o ON o.observation_id = l.oid
  LEFT JOIN gone g ON g.member_id = l.member_id AND g.occupancy_key = l.occupancy_key
  WHERE o.aspect <> 'absence')
SELECT cur.member_id, cur.occupancy_key, cur.entity_id, cur.x, cur.y, cur.last_oid, cur.gone_oid,
  (SELECT MAX(c.observation_id) FROM observations c
     WHERE c.member_id = cur.member_id AND c.entity_id = cur.entity_id AND c.aspect = 'contents' AND c.observation_id > cur.gone_oid) AS contents_oid
FROM cur;
CREATE VIEW v_chest_alternatives AS
SELECT cur.member_id, cur.occupancy_key, cur.entity_id AS current_entity, a.entity_id AS alt_entity, MAX(a.observation_id) AS alt_contents_oid
FROM v_chest_current cur
JOIN observations a ON a.member_id = cur.member_id AND a.occupancy_key = cur.occupancy_key AND a.aspect = 'contents'
  AND a.entity_id <> cur.entity_id AND a.observation_id > cur.gone_oid
GROUP BY cur.member_id, cur.occupancy_key, a.entity_id;
CREATE VIEW v_stock_current AS
SELECT cur.member_id, e.source_id AS kind_name, i.kind_entity, SUM(i.amount) AS amount, COUNT(DISTINCT cur.occupancy_key) AS places
FROM v_chest_current cur
JOIN observation_items i ON i.observation_id = cur.contents_oid
JOIN entities e ON e.entity_id = i.kind_entity
GROUP BY cur.member_id, i.kind_entity;
";

    // ------------------------------------------------------------------ schema 2 (stage C: the game-knowledge catalog)
    // catalog_versions: one imported, immutable catalog version (the package's id, game build, data hash, the file's
    //   SHA-256, sources / unresolved as the knowledge graph has them, counts, the kind links). complete = 1 is set last,
    //   in the import's own transaction, so a version is never seen half made.
    // catalog_nodes: the graph's nodes as they are (node_json: the whole node — names, type, role, facts, rule text and
    //   pub …); an object kind ("o:<ObjectID>") is linked to the common object_kind entity of its ObjectID name
    //   (kind_entity) when the entity's known ObjectID number is the same (design 3.1, 5.1: the same name with another
    //   number is not linked; kind_conflicts_json says which).
    // catalog_relations: the graph's edges [relation, from, to, attrs] in their order (design 5.1: a recipe's materials
    //   are the ingredient edges into one result, all needed — kept as they are, not spread into alternatives).
    // catalog_activations: which version is active from which committed sequence (database_meta.active_catalog is the
    //   newest): a record keeps the catalog that was active when it was committed (design 8.3).
    // v_chest_obs (HEAD decision 2026-11-15): the chest observations alone — an observation of a chest instance, or an
    //   absence that names no instance (AIMemSql.ChestGone's tile seen empty). occupancy_key stays the physical tile
    //   ("tile:x,y", no namespace per kind), so when another kind of object (a station, later) is observed on the same
    //   tile it is not a chest here: the three chest views and the R3 lookups of Chest() read v_chest_obs, never every
    //   observation of the tile. (A different-kind object seen on a chest's tile is direct evidence the chest is not there:
    //   for the stage that adds such a producer; not an identity merge.) The views of schema 1 are made again on it.
    public const string Schema2 = @"
DROP VIEW IF EXISTS v_stock_current;
DROP VIEW IF EXISTS v_chest_alternatives;
DROP VIEW IF EXISTS v_chest_current;
CREATE VIEW v_chest_obs AS
SELECT o.* FROM observations o LEFT JOIN entities e ON e.entity_id = o.entity_id
WHERE e.kind = 'chest' OR (o.entity_id IS NULL AND o.aspect = 'absence');
CREATE VIEW v_chest_current AS
WITH last AS (
  SELECT member_id, occupancy_key, MAX(observation_id) AS oid FROM v_chest_obs WHERE occupancy_key IS NOT NULL GROUP BY member_id, occupancy_key),
gone AS (
  SELECT member_id, occupancy_key, MAX(observation_id) AS oid FROM v_chest_obs WHERE aspect = 'absence' AND occupancy_key IS NOT NULL GROUP BY member_id, occupancy_key),
cur AS (
  SELECT o.member_id, o.occupancy_key, o.entity_id, o.x, o.y, o.observation_id AS last_oid, COALESCE(g.oid, 0) AS gone_oid
  FROM last l JOIN observations o ON o.observation_id = l.oid
  LEFT JOIN gone g ON g.member_id = l.member_id AND g.occupancy_key = l.occupancy_key
  WHERE o.aspect <> 'absence')
SELECT cur.member_id, cur.occupancy_key, cur.entity_id, cur.x, cur.y, cur.last_oid, cur.gone_oid,
  (SELECT MAX(c.observation_id) FROM observations c
     WHERE c.member_id = cur.member_id AND c.entity_id = cur.entity_id AND c.aspect = 'contents' AND c.observation_id > cur.gone_oid) AS contents_oid
FROM cur;
CREATE VIEW v_chest_alternatives AS
SELECT cur.member_id, cur.occupancy_key, cur.entity_id AS current_entity, a.entity_id AS alt_entity, MAX(a.observation_id) AS alt_contents_oid
FROM v_chest_current cur
JOIN v_chest_obs a ON a.member_id = cur.member_id AND a.occupancy_key = cur.occupancy_key AND a.aspect = 'contents'
  AND a.entity_id <> cur.entity_id AND a.observation_id > cur.gone_oid
GROUP BY cur.member_id, cur.occupancy_key, a.entity_id;
CREATE VIEW v_stock_current AS
SELECT cur.member_id, e.source_id AS kind_name, i.kind_entity, SUM(i.amount) AS amount, COUNT(DISTINCT cur.occupancy_key) AS places
FROM v_chest_current cur
JOIN observation_items i ON i.observation_id = cur.contents_oid
JOIN entities e ON e.entity_id = i.kind_entity
GROUP BY cur.member_id, i.kind_entity;
CREATE TABLE catalog_versions(
  catalog_id TEXT PRIMARY KEY,
  format TEXT NOT NULL,
  game_build TEXT,
  app_version TEXT,
  game_json TEXT CHECK(game_json IS NULL OR json_valid(game_json)),
  data_hash TEXT NOT NULL,
  file_sha256 TEXT NOT NULL,
  source_file TEXT,
  sources_json TEXT CHECK(sources_json IS NULL OR json_valid(sources_json)),
  unresolved_json TEXT CHECK(unresolved_json IS NULL OR json_valid(unresolved_json)),
  nodes INTEGER NOT NULL DEFAULT 0,
  relations INTEGER NOT NULL DEFAULT 0,
  object_kinds INTEGER NOT NULL DEFAULT 0,
  kinds_linked INTEGER NOT NULL DEFAULT 0,
  kind_conflicts_json TEXT CHECK(kind_conflicts_json IS NULL OR json_valid(kind_conflicts_json)),
  dangling INTEGER NOT NULL DEFAULT 0,
  complete INTEGER NOT NULL DEFAULT 0 CHECK(complete IN (0, 1)),
  import_event INTEGER REFERENCES events(event_id),
  imported_sequence INTEGER NOT NULL,
  imported_utc INTEGER NOT NULL
);
CREATE TABLE catalog_nodes(
  catalog_id TEXT NOT NULL REFERENCES catalog_versions(catalog_id),
  node_key TEXT NOT NULL,
  node_type TEXT NOT NULL,
  object_id INTEGER,
  name TEXT,
  ko TEXT,
  en TEXT,
  kind_entity INTEGER REFERENCES entities(entity_id),
  node_json TEXT NOT NULL,
  PRIMARY KEY(catalog_id, node_key)
);
CREATE INDEX ix_cnodes_entity ON catalog_nodes(kind_entity, catalog_id);
CREATE INDEX ix_cnodes_name ON catalog_nodes(catalog_id, name);
CREATE TABLE catalog_relations(
  catalog_id TEXT NOT NULL REFERENCES catalog_versions(catalog_id),
  rel_ord INTEGER NOT NULL,
  rel TEXT NOT NULL,
  from_key TEXT NOT NULL,
  to_key TEXT NOT NULL,
  attrs_json TEXT,
  PRIMARY KEY(catalog_id, rel_ord)
);
CREATE INDEX ix_crel_from ON catalog_relations(catalog_id, from_key, rel);
CREATE INDEX ix_crel_to ON catalog_relations(catalog_id, to_key, rel);
CREATE TABLE catalog_activations(
  committed_sequence INTEGER PRIMARY KEY,
  catalog_id TEXT NOT NULL REFERENCES catalog_versions(catalog_id),
  previous TEXT,
  activated_utc INTEGER NOT NULL
);
";

    // schema 3 (review 2, 2026-11-16): the running game's version kept with each activation (AIMemCatalogImport.GameVersion).
    // A schema-2 database (made by the first stage-C build) gets the column at its next open; its rows stay.
    public const string Schema3 = @"
ALTER TABLE catalog_activations ADD COLUMN game_version TEXT;
";

    // schema 4 (기억 SQLite 단계 B2, 2026-11-23; design work/2026-11/2026-11-16-기억조회이전/design-v2.md 2.1-2.4, design-v3.md
    // 2.2): the relations the bridge's MemIndex / memall made from the files, kept as rows by the writer.
    // - event_places: an event's place, facts only (AIMemRules: the exact tile and how — d.tile / a down's cause —, the
    //   16-tile cell and how — ents / d.c / the tile). No row: the line says neither. Never an estimate.
    // - tile_marks (B4): ore / water tiles seen and farm plots, the member's current state (a projection, upserted; each
    //   change has its evidence event). utterance_audience (B5): who of the attached members was there when a line was said.
    // - utterances.x / y / notice_kind (B5), goal_runs.nearby_known (B3: 1 = the people near at the end were looked at,
    //   even none; 0 = not recorded).
    // - v_station_obs / v_station_current (B4): crafting stations and pots as v_chest_obs / v_chest_current are for chests
    //   (entities.kind 'station'; the same occupancy rule: the newest observation per member and tile, gone after an
    //   absence that names a station instance).
    // - ix_batches_member_status: the reader counts this member's rejected batches (design v2 5: a rejected batch is a hole).
    // New entity kinds and roles need no DDL: mention / goal_key / avoid_zone entities, about / plan_step / zone roles (B2,
    // AIMemRules), nearby / exit / placed (B3).
    public const string Schema4 = @"
CREATE TABLE event_places(
  event_id INTEGER PRIMARY KEY REFERENCES events(event_id),
  member_id TEXT,
  coord_sys TEXT NOT NULL DEFAULT 'world',
  x INTEGER,
  y INTEGER,
  tile_how TEXT CHECK(tile_how IN ('d.tile','cause')),
  cx INTEGER,
  cy INTEGER,
  cell_how TEXT CHECK(cell_how IN ('ents.cell','c.cell','tile')),
  committed_sequence INTEGER NOT NULL
);
CREATE INDEX ix_places_cell ON event_places(member_id, cx, cy);
CREATE INDEX ix_places_tile ON event_places(member_id, x, y);
CREATE TABLE tile_marks(
  member_id TEXT NOT NULL REFERENCES members(member_id),
  coord_sys TEXT NOT NULL DEFAULT 'world',
  mark TEXT NOT NULL CHECK(mark IN ('ore','water','farm')),
  x INTEGER NOT NULL,
  y INTEGER NOT NULL,
  what_entity INTEGER REFERENCES entities(entity_id),
  tileset INTEGER,
  state TEXT NOT NULL CHECK(state IN ('present','gone')),
  first_event INTEGER NOT NULL REFERENCES events(event_id),
  first_sequence INTEGER NOT NULL,
  first_utc INTEGER,
  change_event INTEGER NOT NULL REFERENCES events(event_id),
  change_sequence INTEGER NOT NULL,
  change_utc INTEGER,
  last_seen_utc INTEGER,
  last_seen_sequence INTEGER,
  PRIMARY KEY(member_id, coord_sys, mark, x, y)
);
CREATE INDEX ix_marks_what ON tile_marks(member_id, mark, what_entity);
CREATE TABLE utterance_audience(
  utterance_id TEXT NOT NULL REFERENCES utterances(utterance_id),
  member_id TEXT NOT NULL REFERENCES members(member_id),
  relation TEXT NOT NULL CHECK(relation IN ('said','addressed','present')),
  play REAL,
  committed_sequence INTEGER NOT NULL,
  PRIMARY KEY(utterance_id, member_id)
);
CREATE INDEX ix_audience_member ON utterance_audience(member_id, committed_sequence);
ALTER TABLE utterances ADD COLUMN x INTEGER;
ALTER TABLE utterances ADD COLUMN y INTEGER;
ALTER TABLE utterances ADD COLUMN notice_kind TEXT;
ALTER TABLE goal_runs ADD COLUMN nearby_known INTEGER NOT NULL DEFAULT 0;
CREATE INDEX ix_batches_member_status ON write_batches(member_id, status);
CREATE VIEW v_station_obs AS
SELECT o.* FROM observations o JOIN entities e ON e.entity_id = o.entity_id
WHERE e.kind = 'station';
CREATE VIEW v_station_current AS
WITH last AS (
  SELECT member_id, occupancy_key, MAX(observation_id) AS oid FROM v_station_obs WHERE occupancy_key IS NOT NULL GROUP BY member_id, occupancy_key),
gone AS (
  SELECT member_id, occupancy_key, MAX(observation_id) AS oid FROM v_station_obs WHERE aspect = 'absence' AND occupancy_key IS NOT NULL GROUP BY member_id, occupancy_key)
SELECT o.member_id, o.occupancy_key, o.entity_id, o.x, o.y, o.observation_id AS last_oid, COALESCE(g.oid, 0) AS gone_oid, o.observed_utc, o.via
FROM last l JOIN observations o ON o.observation_id = l.oid
LEFT JOIN gone g ON g.member_id = l.member_id AND g.occupancy_key = l.occupancy_key
WHERE o.aspect <> 'absence';
";

    // ------------------------------------------------------------------ schema 5 (기억 SQLite B11)

    // B11 (design work/2026-11/2026-11-24-B묶음6-LINKS-DB/design.md 2.3, 3.1; HEAD decision 1): the chat file's line as written
    // (AIChatFile.Json, no line break; W9 hands it over with the line), so the bridge reads a heard line from the database as
    // from the file (the same chatLine). A row from before (a migrated schema-4 database) keeps NULL: no fill — the bridge
    // answers a heard-lines decision of a member with such a row from the files (fallback pre_line).
    public const string Schema5 = @"
ALTER TABLE utterances ADD COLUMN line_json TEXT CHECK(line_json IS NULL OR json_valid(line_json));
";

    // ------------------------------------------------------------------ schema 6 (기억 SQLite B11 재검수, HEAD 2026-11-24)

    // review-2 사소-1: the order of the heard lines is their place in chat.jsonl, never their clock — file_line, the line's
    // number in the file (0 = the first line; the attach snapshot's talk part numbers every line up to the file's size at the
    // attach, the ones it puts in and the ones already there). A line written live after it keeps NULL: its place is the commit
    // order after every numbered line (W9 hands lines over in the file's order). No fill (the next talk part numbers them).
    public const string Schema6 = @"
ALTER TABLE utterances ADD COLUMN file_line INTEGER;
";

    // Indexed by the schema version being upgraded. Fill runs in the same transaction as the DDL.
    private static readonly (string sql, Action<AISqlite> fill)[] Migrations =
    {
        (null, null), (Schema2, null), (Schema3, null), (Schema4, AIMemRules.FillSchema4), (Schema5, null), (Schema6, null)
    };

    // B2 (design v2 3.1b '이전·채움 실패'): a migration that fails (its DDL or its fill) is not tried again for ever as a failed
    // open: the transaction is rolled back (the file stays the schema it was) and the database is REFUSED for this play
    // (AIMemDbRefused: the writer is off, said once). Only a busy / locked database (another connection's lock) is thrown
    // as it is, for the writer to try again.
    internal static void Migrate(AISqlite connection, int from)
    {
        connection.Exec("BEGIN IMMEDIATE");
        try
        {
            for (int v = from; v < SchemaVersion; v++)
            {
                if (v < 1 || v >= Migrations.Length) throw new AIMemDbRefused($"no migration from schema {v}");
                var step = Migrations[v];
                connection.Exec(step.sql);
                step.fill?.Invoke(connection);
            }
            connection.Run("UPDATE database_meta SET schema_version = ? WHERE id = 1", SchemaVersion);
            connection.Exec("COMMIT");
        }
        catch (Exception e)
        {
            try { connection.Exec("ROLLBACK"); } catch { }
            if (e is AIMemDbRefused || (e is AISqliteException se && se.Busy)) throw;
            throw new AIMemDbRefused($"the migration from schema {from} to {SchemaVersion} failed ({e.GetType().Name}: {e.Message}); rolled back, the file is left at schema {from}");
        }
    }
}
