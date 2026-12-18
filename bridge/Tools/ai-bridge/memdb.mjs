// memdb.mjs — the bridge's read-only view of a world's memory database AIPlayers/<world-id>/memory.sqlite
// (기억 통합 SQLite 단계 A, 2026-11-15; design work/2026-11/2026-11-15-기억통합설계/design.md 9.2 5, 10.4).
// The mod's AIMemWriter (Core/AIMemWriter.cs) is the only writer; this module opens the file with node:sqlite
// DatabaseSync({ readOnly: true }) and never writes. Nothing in the bridge calls it yet (recall / prefetch are stage D):
// it is the reading contract the later stages use.
// - boundary(): world, generation, schema, committed_sequence — the read boundary the writer moves in the same
//   transaction as the rows, so everything with committed_sequence <= it is there and nothing after it is.
// - read(fn): one short read transaction (BEGIN … COMMIT) around fn(api): every query inside sees one snapshot and one
//   boundary (never held open while a model answers).
// - expect: { world, generation } — a reader that saw a generation before gets { ok:false, why:'generation' } when the
//   memory was started again (a cursor of the old generation is not continued). A missing file: { ok:false, why:'missing' }
//   (not ready — never "no memory"); a newer schema: 'schema'; another world's file: 'world'.
// - the R3 views: currentChests / alternatives / stock read v_chest_current, v_chest_alternatives, v_stock_current —
//   per member and tile only the newest instance's newest contents are counted; older instances of unconfirmed sameness
//   at the same tile come back as alternatives, never added.
// - stage C (2026-11-15, impl-c.md): schema 2 adds the game-knowledge catalog; the boundary also says the active catalog
//   (null: none imported yet — not ready). An A·B file (schema 1) is still read (it has no catalog: not ready). The
//   member-scoped catalog queries are memdb-catalog.mjs; all(sql) / get(sql) let it read inside the same snapshot.
import { existsSync } from 'node:fs';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';

export const SCHEMA_VERSION = 6;   // 6 (B11 재검수): utterances.file_line (the line's place in chat.jsonl). 3: catalog_activations.game_version; 4 (기억 SQLite B2): event_places, tile_marks, utterance_audience, new columns and views; 5 (기억 SQLite B11): utterances.line_json (the chat file's line as written) — added only, the queries here read none of them. An older file (1-4: one the mod has not opened since, it migrates at its open) is still read; a newer one is refused (why schema). Raised before the mod writes 5 (B11 design 2.3, R3: nonspeech-observe reads with this reader)

export function memDbPath(aiPlayersRoot, worldId) { return path.join(aiPlayersRoot, String(worldId), 'memory.sqlite'); }

export class MemDbReader {
  constructor(file, { expect = {}, timeoutMs = 1000 } = {}) {
    this.file = file; this.expect = { ...expect }; this.timeoutMs = timeoutMs; this.db = null;
  }

  // { ok:true } or { ok:false, why, detail }
  open() {
    if (this.db) return { ok: true };
    if (!existsSync(this.file)) return { ok: false, why: 'missing', detail: this.file };
    try { this.db = new DatabaseSync(this.file, { readOnly: true, timeout: this.timeoutMs }); }
    catch (e) { return { ok: false, why: 'open', detail: e.message }; }
    const b = this.#meta();
    if (!b.ok) { this.close(); return b; }
    return { ok: true };
  }

  #meta() {
    let row;
    try { row = this.db.prepare('SELECT world_id, generation_id, schema_version, committed_sequence, ready, active_catalog FROM database_meta WHERE id = 1').get(); }
    catch (e) { return { ok: false, why: 'not_memory_db', detail: e.message }; }
    if (!row || row.ready !== 1) return { ok: false, why: 'not_ready' };
    if (row.schema_version > SCHEMA_VERSION) return { ok: false, why: 'schema', detail: `schema ${row.schema_version} > ${SCHEMA_VERSION}` };
    if (this.expect.world && row.world_id !== this.expect.world) return { ok: false, why: 'world', detail: row.world_id };
    if (this.expect.generation && row.generation_id !== this.expect.generation) return { ok: false, why: 'generation', detail: `${this.expect.generation} -> ${row.generation_id}` };
    return { ok: true, world: row.world_id, generation: row.generation_id, schema: row.schema_version, committed: Number(row.committed_sequence), activeCatalog: row.active_catalog ?? null };
  }

  // the boundary now (its own short read)
  boundary() {
    const o = this.open(); if (!o.ok) return o;
    return this.#meta();
  }

  // fn(api, boundary) inside one read transaction; returns { ok, boundary, value } or { ok:false, why }
  read(fn) {
    const o = this.open(); if (!o.ok) return o;
    this.db.exec('BEGIN');
    try {
      const b = this.#meta();
      if (!b.ok) return b;
      if (!this.expect.generation) this.expect.generation = b.generation;   // later reads keep to this generation
      return { ok: true, boundary: b, value: fn(this.#api(b), b) };
    } catch (e) {
      return { ok: false, why: 'read', detail: e.message };
    } finally {
      try { this.db.exec('COMMIT'); } catch { /* the read transaction ends with the statement anyway */ }
    }
  }

  #api(b) {
    const db = this.db;
    const upTo = (seq) => (seq == null ? b.committed : Math.min(seq, b.committed));
    return {
      // a member's events in commit order after `after`, up to the boundary (or upTo when given: an older cursor)
      events: ({ member, after = 0, upToSeq, limit = 1000, kind } = {}) => db.prepare(
        `SELECT event_id, member_id, session_id, source, source_event_id, kind, run_id, src, occurred_utc, known_utc, play, committed_sequence, payload_json
           FROM events WHERE member_id IS ? AND committed_sequence > ? AND committed_sequence <= ? ${kind ? 'AND kind = ?' : ''}
           ORDER BY committed_sequence, event_id LIMIT ?`).all(...[member ?? null, after, upTo(upToSeq), ...(kind ? [kind] : []), limit]),
      eventEntities: (eventId) => db.prepare(
        `SELECT ee.ord, ee.role, e.kind, e.scope, e.source_id FROM event_entities ee JOIN entities e ON e.entity_id = ee.entity_id WHERE ee.event_id = ? ORDER BY ee.ord`).all(eventId),
      goalRuns: (member) => db.prepare(
        `SELECT g.run_id, g.goal_key, g.goal_kind, g.outcome, g.cls, g.cause, g.got, g.took, g.moved, g.continues, g.start_sequence, g.end_sequence, e.source_id AS target
           FROM goal_runs g LEFT JOIN entities e ON e.entity_id = g.target_entity WHERE g.member_id = ? ORDER BY COALESCE(g.start_sequence, g.end_sequence)`).all(member),
      currentChests: (member) => db.prepare(
        `SELECT c.occupancy_key, c.x, c.y, c.entity_id, c.contents_oid, o.observed_utc AS contents_utc, o.complete, o.via
           FROM v_chest_current c LEFT JOIN observations o ON o.observation_id = c.contents_oid WHERE c.member_id = ? ORDER BY c.occupancy_key`).all(member),
      // chest observations (and chest-tile absences naming no instance) in observation_id order after `after`, up to upToSeq
      chestObservations: ({ member, after = 0, upToSeq, limit = 2000 } = {}) => (after > 0
        ? db.prepare(
          `SELECT o.observation_id, o.entity_id, o.aspect, o.occupancy_key, o.x, o.y, o.observed_utc, o.complete, o.via
             FROM observations o LEFT JOIN entities e ON e.entity_id = o.entity_id
             WHERE o.observation_id > ? AND +o.member_id = ? AND o.committed_sequence <= ?
               AND (e.kind = 'chest' OR (o.entity_id IS NULL AND o.aspect = 'absence'))
             ORDER BY o.observation_id LIMIT ?`).all(after, member, upTo(upToSeq), limit)
        : db.prepare(
          `SELECT o.observation_id, o.entity_id, o.aspect, o.occupancy_key, o.x, o.y, o.observed_utc, o.complete, o.via
             FROM observations o LEFT JOIN entities e ON e.entity_id = o.entity_id
             WHERE o.member_id = ? AND o.committed_sequence <= ?
               AND (e.kind = 'chest' OR (o.entity_id IS NULL AND o.aspect = 'absence'))
             ORDER BY o.observation_id LIMIT ?`).all(member, upTo(upToSeq), limit)),
      maxObservationId: (upToSeq) => Number(db.prepare('SELECT observation_id AS m FROM observations WHERE committed_sequence <= ? ORDER BY observation_id DESC LIMIT 1').get(upTo(upToSeq))?.m ?? 0),
      contents: (observationId) => db.prepare(
        `SELECT i.slot, e.source_id AS kind, i.amount FROM observation_items i JOIN entities e ON e.entity_id = i.kind_entity WHERE i.observation_id = ? ORDER BY i.slot`).all(observationId),
      alternatives: (member) => db.prepare(
        `SELECT a.occupancy_key, a.current_entity, a.alt_entity, a.alt_contents_oid FROM v_chest_alternatives a WHERE a.member_id = ? ORDER BY a.occupancy_key`).all(member),
      // independent stock of a kind (tiles summed, one instance per tile) and what is uncertain beside it
      stock: (member, kindName) => {
        const row = db.prepare('SELECT amount, places FROM v_stock_current WHERE member_id = ? AND kind_name = ?').get(member, kindName);
        const alts = db.prepare(
          `SELECT a.occupancy_key, SUM(i.amount) AS amount FROM v_chest_alternatives a JOIN observation_items i ON i.observation_id = a.alt_contents_oid
             JOIN entities e ON e.entity_id = i.kind_entity WHERE a.member_id = ? AND e.source_id = ? GROUP BY a.occupancy_key, a.alt_entity`).all(member, kindName);
        const unknown = db.prepare('SELECT COUNT(*) AS n FROM v_chest_current WHERE member_id = ? AND contents_oid IS NULL').get(member).n;
        return { amount: row ? Number(row.amount) : 0, places: row ? Number(row.places) : 0, alternatives: alts.map(r => ({ at: r.occupancy_key, amount: Number(r.amount) })), unknownContents: Number(unknown) };
      },
      cells: (member, state) => db.prepare('SELECT cx, cy, cell_size, first_sequence, last_sequence FROM spatial_cells WHERE member_id = ? AND state = ? ORDER BY cx, cy').all(member, state),
      grants: (member) => db.prepare(
        `SELECT e.source_id AS target, g.grant_type, g.catalog_id, g.known_sequence, g.evidence_event FROM knowledge_grants g JOIN entities e ON e.entity_id = g.target_entity
           WHERE g.member_id = ? ORDER BY g.known_sequence, e.source_id`).all(member),
      // utterances this member was given (delivered receipts only: prepared / uncertain / failed are not knowledge)
      exposures: (member, { delivered = true } = {}) => db.prepare(
        `SELECT exposure_id, utterance_id, state, exposed_utc, state_sequence FROM utterance_exposure WHERE member_id = ? ${delivered ? "AND state = 'delivered'" : ''} ORDER BY state_sequence`).all(member),
      batches: () => db.prepare('SELECT batch_uuid, producer_epoch, source_seq, committed_sequence, status, kind FROM write_batches ORDER BY committed_sequence').all(),
      // read-only SQL inside this snapshot (the connection is readOnly: a write throws)
      all: (sql, ...args) => db.prepare(sql).all(...args),
      get: (sql, ...args) => db.prepare(sql).get(...args),
      count: (table) => Number(db.prepare(`SELECT COUNT(*) AS n FROM ${table.replace(/[^a-z_]/g, '')}`).get().n),
    };
  }

  close() { try { this.db?.close(); } catch { /* closed */ } this.db = null; }
}
