// memstore-db.mjs — DbStore: one member's records read from the world memory database AIPlayers/<world>/memory.sqlite
// (기억 SQLite 단계 B7, 2026-11-24; design work/2026-11/2026-11-16-기억조회이전/design-v3.md 3.2, design-v2.md 4.1). The
// same contract as FileStore (memstore.mjs): every query, the memory_index, the front and select-retrieve read a DbStore as
// they read a FileStore. Imported only while the read switch memSqlRead is not off (memsql-read.mjs): off, nothing here is
// loaded.
//
// Where each answer comes from (design-v3 3.2):
// - the events (rows, row, byRun, runs, runsByKey, meta, meals, place): the member's exp events in commit order (= the
//   file's order: the mod's main thread -> its feed -> one writer FIFO), each read once into the row cache and turned into
//   the same row the file index makes (MemIndex.add: the payload's meaning — enemies, by, foods, the run summary … — is the
//   same JS; design v2 2.5 "read when needed, never stored"). The relations the writer stored are the database's:
//   the event's things (event_entities roles object / enemy / location / person / mention = the line's ents), what it is
//   about (role about, AIMemRules), the goal keys of a plan (role plan_step), the people there (roles nearby / nearby_host) and
//   its place (event_places: the exact tile and the 16-tile cell). Where the writer's relation differs from what the JS reads in the same line, the database's
//   wins and the row is counted (relDiff: E1 / E2 expect 0).
// - known(): the knowledge grants up to the boundary in the known.json shape (design v1 4.2): seen / held kinds by
//   their ObjectID number (static_json, else the game graph's name), each by its own grants (a held kind is not made seen
//   here — known.json's meaning, review 중요-2: view.seen opens a creature's facts and select-retrieve's "no recipe" line), tiles, drops;
//   a kind of no number is left out of the view and counted (unmapped, v1 D4). viewNote (v1 D6): '공개 지식 기록 없음'
//   without any grant, else ''.
// - memPoints(): the current projections read with the boundary — chests v_chest_current, stations and pots
//   v_station_current, ores tile_marks present — as FileStore's points: {kind, id, x, y, fromPotMemory false}, the same
//   order (kind, ObjectID number, x, y). (The database keeps a cooking pot as a station; memory.json's pot list is not
//   told apart: a pot only in memory.json's potId would be a station point here — G3, none in the real data.)
// - mem(), bases(), base(), play (exp_state.json): the files (F), from the file context of the same decision.
// - spatial(), heard(), nearby(), zoneOf() (B11, work/2026-11/2026-11-24-B묶음6-LINKS-DB/design.md 2.1-2.4): the LINKS
//   sections from the database at the same boundary — readSpatial (the projections, the cells, the exit records folded by
//   AITravel's rules, the zones, the rare finds), readHeard (utterances.line_json through the file path's own line reading,
//   this member's audience rows), readNearby (goal_runs and the end's nearby roles), readTouched (the chests and ores of an attempt). FileStore's shapes and order (sortSpatial).
//
// The boundary S (design v2 4.1): one read transaction at the decision's start takes database_meta.committed_sequence,
// reads every new event, its entities and place, the grants up to S, and the projections (they are updated in place and
// take no S: read in the same transaction, they are as of S). The connection is closed before the model is asked; the
// recall rounds read the store in memory. Row cache key: (database file, member, join-end switch, game) and its
// generation / schema: a changed generation drops the cache (the decision that saw it goes to the files: 'generation').
import { existsSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';
import * as kg from '../knowledge/kg.mjs';
import { FileStore, MemIndex, chatApply, chatClass, extraOf, readFarmPlots, sortSpatial } from './memstore.mjs';
import { talkNames } from './memderive.mjs';

// DbStore reads schema 5 only (design v2 2.3: event_places, the roles, the station view; B11 design 2.3: utterances.line_json).
// A schema-4 file is a fallback (schema); the mod migrates it to 5 at its next open.
export const DB_SCHEMA = 6;   // 6 (B11 재검수): utterances.file_line — the heard lines in the file's order
const ENT_ROLES = ['object', 'enemy', 'location', 'person', 'mention'];
const ENT_PREFIX = { object: 'item', enemy: 'enemy', person: 'player' };

// a database entity (role about) -> the key MemIndex.aboutKey gives the same about key
function aboutKeyOf(index, kind, source, oid) {
  if (kind === 'object_kind') return index.game?.byName.get(source) || (Number.isFinite(oid) ? `o:${oid}` : `n:${source}`);
  if (kind === 'player_name') return `p:${source}`;
  if (kind === 'biome') return `area:${source}`;
  return source;   // mention: the key as written (o:<n> not known, n:<name> not a kind, area:<not a biome>)
}
const same = (a, b) => (a == null && b == null) || (Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((x, i) => x === b[i]));
const num = (v) => (v == null ? null : Number(v));

// The file index's rows and maps, filled from database rows (refresh never reads a file).
export class DbIndex extends MemIndex {
  refresh() { return this; }
  // B11 (design 2.4): the zone an avoid_set / avoid_clear row is about (role zone: the avoid_zone's place as written), else null
  zoneOf(r) { return this.zones?.get(r) ?? null; }
  reset() {
    super.reset();
    this.zones = new WeakMap();
    this.seq = 0;   // the committed_sequence read up to
    this.relDiff = 0; this.relDiffs = [];
    // the gap check (design v1 4.4) over every exp event with a source id, join-end ones too, in commit order
    this.chk = { n: 0, first: null, last: null, holes: [] };
  }

  // one exp event row of the database with its relations: {sid, sess, t, play, kind, run, src, schema, payload, ents,
  // about [keys], plan [keys], with [names] | undefined, place {x, y, cx, cy} | null}
  addDb(e) {
    if (e.sid != null) this.#check(e);
    if (e.schema === 'unparsed/1' || e.sid == null) return;   // the file drops a line it cannot parse; an event without id is not read (v1 4.1)
    let d; try { d = JSON.parse(e.payload); } catch { return; }
    const n = this.ev.length;
    this.add({ id: e.sid, sess: e.sess ?? undefined, t: e.t ?? 0, play: e.play ?? 0, kind: e.kind, run: e.run ?? null, src: e.src ?? undefined, ents: e.ents, with: e.with, d });
    if (this.ev.length === n) return;
    const r = this.ev[n];
    if (e.zone) this.zones.set(r, e.zone);
    // the writer's relations (W1, AIMemRules) in place of the JS reading of the same line
    const about = [];
    for (const k of e.about) if (k && !r.keys.includes(k) && !about.includes(k)) about.push(k);
    // (a boss fight whose place is not known keeps none: r.unsure)
    const place = r.unsure ? null : e.place;
    const tile = place && place.x != null ? [place.x, place.y] : null;
    const cell = place && place.cx != null ? [place.cx, place.cy] : null;
    const plan = r.kind === 'plan_result' ? e.plan : undefined;
    const diff = [];
    if (!same(about, r.about)) diff.push('about');
    if (!same(tile, r.tile)) diff.push('tile');
    if (!same(cell, r.cell)) diff.push('cell');
    if (plan !== undefined && !same(plan, r.planKeys)) diff.push('plan');
    if (!diff.length) return;
    this.relDiff++;
    if (this.relDiffs.length < 20) this.relDiffs.push({ id: r.id, kind: r.kind, diff, js: { about: r.about, tile: r.tile, cell: r.cell, plan: r.planKeys }, db: { about, tile, cell, plan } });
    const pop = (map, keys) => { for (const k of keys) { const l = map.get(k); if (l && l.at(-1) === n) { l.pop(); if (!l.length) map.delete(k); } } };
    const push = (map, keys) => { for (const k of keys) { if (!map.has(k)) map.set(k, []); map.get(k).push(n); } };
    if (diff.includes('about')) {
      pop(this.byEnt, r.about.filter((k) => !r.keys.includes(k)));
      r.about = about;
      push(this.byEnt, about);
      // the names found in the words leave out the event's keys and its about keys (MemIndex.add)
      if (r.named) { pop(this.byNamed, r.named); r.named = talkNames(this.game, r.text).filter((k) => !r.keys.includes(k) && !r.about.includes(k)); push(this.byNamed, r.named); }
      if (r.selfNamed) {
        pop(this.bySelfNamed, r.selfNamed);
        const said = r.kind === 'chat' ? [r.text] : r.kind === 'plan_result' ? [r.why, r.say] : [r.text, typeof d.say === 'string' ? d.say : ''];
        r.selfNamed = [...new Set(said.flatMap((x) => talkNames(this.game, x)))].filter((k) => !r.keys.includes(k) && !r.about.includes(k));
        push(this.bySelfNamed, r.selfNamed);
      }
    }
    if (diff.includes('tile') || diff.includes('cell')) { r.tile = tile; r.cell = cell; }
    if (diff.includes('plan')) { pop(this.byPlanKey, r.planKeys); r.planKeys = plan; push(this.byPlanKey, plan); }
  }

  // design v1 4.4 (B8): the first event is the join's session_start (B1, pre_b1), each next id is the last + 1. A step of
  // +2 onto a session_start is a hole the reader may excuse when the file's line at the missing id says why (memsql-read
  // holeExcused); anything else, a step back included, is a hole (gap)
  #check(e) {
    const c = this.chk, cur = { sid: e.sid, kind: e.kind, sess: e.sess ?? '', seq: e.seq };
    c.n++;
    if (!c.first) c.first = cur;
    const p = c.last;
    if (p && e.sid !== p.sid + 1) c.holes.push({ from: p.sid + 1, to: e.sid - 1, prev: p, next: cur, back: e.sid <= p.sid });
    if (!p || e.sid > p.sid) c.last = cur;   // a step back (an id used again) is one hole; the check goes on from the highest id
  }
}

// ---------------------------------------------------------------- the row cache and the read at a decision's start

const caches = new Map();   // `${file}|${member}|${joinEnd}` -> {generation, schema, game, index (DbIndex), grants}

function stmt(db, sql) { return db.prepare(sql); }

// The exp events after the cache's end up to S, with their entity rows and place, into the index.
// When an exp_backfill snapshot commits, the index rebuilds once in source_event_id order so filled gaps align cleanly.
function readEvents(db, c, member, S) {
  if (c.index.seq > 0) {
    const bf = stmt(db, `SELECT EXISTS(SELECT 1 FROM events WHERE scope = 'member' AND member_id = ? AND kind = 'state_snapshot'
      AND committed_sequence > ? AND committed_sequence <= ? AND json_extract(payload_json, '$.part') = 'exp_backfill') AS x`).get(member, c.index.seq, S);
    if (bf && bf.x === 1) {
      const rebuilds = (c.index.rebuilds || 0) + 1;
      c.index.reset();
      c.index.rebuilds = rebuilds;
    }
  }
  const hasBackfill = c.index.seq === 0 && stmt(db, `SELECT EXISTS(SELECT 1 FROM events WHERE member_id = ? AND kind = 'state_snapshot'
    AND committed_sequence <= ? AND json_extract(payload_json, '$.part') = 'exp_backfill') AS x`).get(member, S)?.x === 1;
  const orderSql = hasBackfill
    ? 'ORDER BY CASE WHEN e.source_event_id IS NULL THEN 1 ELSE 0 END, e.source_event_id, e.committed_sequence, e.event_id'
    : 'ORDER BY e.committed_sequence, e.event_id';
  const evs = stmt(db, `SELECT e.event_id, e.session_id, e.source_event_id, e.kind, e.run_id, e.src, e.occurred_utc, e.play, e.payload_schema, e.payload_json, e.committed_sequence,
      p.x, p.y, p.cx, p.cy
    FROM events e LEFT JOIN event_places p ON p.event_id = e.event_id
    WHERE e.scope = 'member' AND e.member_id = ? AND e.source = 'exp' AND e.committed_sequence > ? AND e.committed_sequence <= ?
    ${orderSql}`).all(member, c.index.seq, S);
  if (!evs.length) { c.index.seq = S; return 0; }
  const rel = new Map();
  for (const r of stmt(db, `SELECT ee.event_id, ee.role, en.kind, en.source_id, json_extract(en.static_json, '$.object_id') AS oid
      FROM events e JOIN event_entities ee ON ee.event_id = e.event_id JOIN entities en ON en.entity_id = ee.entity_id
      WHERE e.scope = 'member' AND e.member_id = ? AND e.source = 'exp' AND e.committed_sequence > ? AND e.committed_sequence <= ?
        AND ee.role IN ('object', 'enemy', 'location', 'person', 'mention', 'about', 'plan_step', 'zone', 'nearby', 'nearby_host')
      ORDER BY ee.event_id, ee.ord`).all(member, c.index.seq, S)) {
    const id = Number(r.event_id);
    let x = rel.get(id); if (!x) rel.set(id, x = { ents: [], about: [], plan: [], with: [], zone: null });
    if (ENT_ROLES.includes(r.role)) x.ents.push(`${ENT_PREFIX[r.role] || (r.kind === 'biome' ? 'area' : r.kind === 'cell16' ? 'cell' : r.kind)}:${r.source_id}`);
    else if (r.role === 'about') x.about.push(aboutKeyOf(c.index, r.kind, r.source_id, num(r.oid)));
    else if (r.role === 'zone') x.zone ??= r.source_id;   // B11 (design 2.4): kept apart from the ents (no JS reading to compare with)
    else if (r.role === 'nearby' || r.role === 'nearby_host') x.with.push(`${r.source_id}${r.role === 'nearby_host' ? '(호스트)' : '(AI)'}`);
    else x.plan.push(r.source_id);
  }
  for (const e of evs) {
    const x = rel.get(Number(e.event_id)) || { ents: [], about: [], plan: [], with: [], zone: null };
    const people = x.with.length && e.kind !== 'goal_end' ? x.with : undefined;   // none: as the payload says it (an empty list, an older record). A goal_end's are its attempt's (readNearby)
    c.index.addDb({ sid: num(e.source_event_id), sess: e.session_id, t: num(e.occurred_utc), play: num(e.play), kind: e.kind, run: e.run_id, src: e.src,
      schema: e.payload_schema, payload: e.payload_json, seq: Number(e.committed_sequence), ents: x.ents, about: x.about, plan: x.plan, with: people, zone: x.zone,
      place: e.x == null && e.cx == null ? null : { x: num(e.x), y: num(e.y), cx: num(e.cx), cy: num(e.cy) } });
  }
  c.index.seq = S;
  return evs.length;
}

// The grants up to S (append only: read on from the last one) -> known.json's shape and the view (design v1 4.2)
function readKnown(db, c, member, S, game) {
  const g = c.grants;
  for (const r of stmt(db, `SELECT g.grant_id, g.grant_type, g.known_utc, g.known_sequence, e.kind, e.source_id, json_extract(e.static_json, '$.object_id') AS oid
      FROM knowledge_grants g JOIN entities e ON e.entity_id = g.target_entity
      WHERE g.member_id = ? AND g.known_sequence > ? AND g.known_sequence <= ? ORDER BY g.known_sequence, g.grant_id`).all(member, g.seq, S)) {
    g.n++;
    const t = r.known_utc == null ? 0 : Number(r.known_utc);
    if (r.kind === 'object_kind' && (r.grant_type === 'seen' || r.grant_type === 'held' || r.grant_type === 'fought')) {
      let id = num(r.oid);
      if (!Number.isFinite(id)) { const k = game?.byName.get(r.source_id); id = k ? +k.slice(2) : null; }
      if (!Number.isFinite(id)) { g.unmapped.add(r.source_id); continue; }
      if (r.grant_type === 'seen') { if (!g.seen.has(id)) g.seen.set(id, t); }
      else if (r.grant_type === 'held') { if (!g.held.has(id)) g.held.set(id, t); }
      else if (!g.fought.has(id)) g.fought.set(id, t);
    } else if (r.kind === 'creature_pattern' && r.grant_type === 'pattern') {
      const s = String(r.source_id || '');
      if (s && !g.patterns.has(s)) g.patterns.set(s, t);
    } else if (r.kind === 'creature_variant' && r.grant_type === 'variant') {
      const s = String(r.source_id || '');
      if (s && !g.variants.has(s)) g.variants.set(s, t);
    } else if (r.kind === 'tile_kind' && r.grant_type === 'tile') { if (!g.tiles.includes(r.source_id)) g.tiles.push(r.source_id); }
    else if (r.kind === 'drop_pair' && r.grant_type === 'drop') {
      const [s, i] = String(r.source_id).split(':').map(Number);
      if (Number.isFinite(s) && Number.isFinite(i) && !g.drops.some((x) => x[0] === s && x[1] === i)) g.drops.push([s, i]);
    }
  }
  g.seq = S;
  const sig = `${g.n}|${g.seen.size}|${g.held.size}|${g.fought.size}|${g.patterns.size}|${g.variants.size}|${g.tiles.length}|${g.drops.length}`;
  if (g.known && g.sig === sig && g.game === game) return g.known;
  const input = {
    seenId: [...g.seen.keys()], seenAt: [...g.seen.values()],
    heldId: [...g.held.keys()], heldAt: [...g.held.values()],
    foughtId: [...g.fought.keys()], foughtAt: [...g.fought.values()],
    patterns: [...g.patterns.keys()], patternsAt: [...g.patterns.values()],
    variants: [...g.variants.keys()], variantsAt: [...g.variants.values()],
    tiles: [...g.tiles], dropSrc: g.drops.map((x) => x[0]), dropItem: g.drops.map((x) => x[1]),
  };
  g.known = {
    seen: new Map(g.seen), held: new Map(g.held), fought: new Map(g.fought),
    patterns: new Map(g.patterns), variants: new Map(g.variants),
    input, view: game ? kg.openView(game, input) : null, viewNote: g.n ? '' : '공개 지식 기록 없음',
  };
  g.sig = sig; g.game = game;
  return g.known;
}

// ---------------------------------------------------------------- 기억DB 빠르게 (2026-11-26; work/2026-11/2026-11-26-기억DB-확장성-
// 조사.md 2.4-A, 4.3): the chest / station / tile mark projections kept in the row cache and read on, in place of the views
// v_chest_current / v_station_current / v_*_obs and the tile_marks reads every decision did (on 100 h of play 0.85 s a decision).
// What the views say, per member and tile (occupancy_key), comes from the member's observations folded in id order:
// - an observation is never changed or removed (AIMemApply: INSERT only) and its id is past every one read before (INTEGER
//   PRIMARY KEY, no deletes): the new ones are id > the last id of the table read (the first read: the member's, by its index);
// - per view (v_station_obs: an observation of a station; v_chest_obs: of a chest, or an absence naming none) and tile: the last
//   look (last_oid), the last absence (gone_oid), the instances looked at since that absence (the placed MAX) and, for chests,
//   each instance's newest contents look since it (v_chest_alternatives' MAX); per chest instance its newest contents look
//   (contents_oid: newest > gone_oid, else none);
// - entity rows never change but an object kind's ObjectID number, set once where it was missing (AIMemApply.KindNumber): a kind
//   read without one is read again each decision; instance_of links are only added (INSERT OR IGNORE): read on by link_id; the
//   placed roles come with the events of their own transaction only ("Only beside an event this transaction made"): an
//   instance's placing events up to its first look are read then, the later ones with the new events (event_id past the last);
// - tile_marks rows are upserted in place, but every change sets change_sequence or last_seen_sequence to its batch (Marks /
//   SnapTiles): the rows past the last read's sequence are read again (the member's rows, by the primary key).
// The lists given out are made again each decision (the projections are small) or, for the tile marks, when one of their rows
// changed; their order is the old reads': every list is sorted (sortSpatial, the points' sort) on keys unique per tile.
const OBS_COLS = 'o.observation_id AS id, o.entity_id AS e, o.aspect AS a, o.observed_utc AS t, o.via, o.x, o.y, o.span_w AS w, o.span_h AS h, o.occupancy_key AS occ, o.slots, o.free, en.kind AS ek, en.name AS en';
const inJson = (ids) => JSON.stringify([...ids]);
function readProj(db, c, member, game, S) {
  const p = c.proj ??= { oid: 0, ev: 0, link: 0, names: new Map(), occ: { station: new Map(), chest: new Map() }, maxC: new Map(), finds: new Map(), hasFindObs: false, ent: new Map(), kinds: new Map(), looks: new Map(),
    marks: { seq: -1, rows: { ore: new Map(), water: new Map(), farm: new Map() }, out: {} } };
  const cold = p.oid === 0 && p.ev === 0;
  // the observations
  const fresh = [];
  const obs = cold ? stmt(db, `SELECT ${OBS_COLS} FROM observations o LEFT JOIN entities en ON en.entity_id = o.entity_id WHERE o.member_id = ? ORDER BY o.observation_id`).all(member)
    : stmt(db, `SELECT ${OBS_COLS} FROM observations o LEFT JOIN entities en ON en.entity_id = o.entity_id WHERE o.observation_id > ? AND +o.member_id = ? ORDER BY o.observation_id`).all(p.oid, member);
  for (const o of obs) {
    if (o.ek === 'find' && o.e != null) {
      p.hasFindObs = true;
      if (!p.ent.has(o.e)) { let nm = p.names.get(o.en); if (nm === undefined) p.names.set(o.en, nm = o.en); p.ent.set(o.e, { name: nm, links: [], P: undefined }); fresh.push(o.e); }
      let f = p.finds.get(o.e);
      if (!f) p.finds.set(o.e, (f = { present: false, x: null, y: null, w: undefined, h: undefined, first: null, seen: null, sized: null }));
      if (o.a === 'absence') { f.present = false; f.x = null; f.y = null; f.w = undefined; f.h = undefined; f.first = null; f.seen = null; f.sized = null; }
      else if (o.a === 'presence') {
        const t = o.t == null ? null : Number(o.t);
        if (t != null && (f.first == null || t < f.first)) f.first = t;
        if (f.w !== o.w || f.h !== o.h) { f.w = o.w; f.h = o.h; f.sized = t; }
        else if (t != null && (f.sized == null || t < f.sized)) f.sized = t;
        f.x = o.x; f.y = o.y; f.seen = o.t; f.present = true;
      } else f.present = false;
      continue;
    }
    const view = o.ek === 'station' ? 'station' : o.ek === 'chest' || (o.e == null && o.a === 'absence') ? 'chest' : null;
    if (!view) continue;
    if (o.e != null && !p.ent.has(o.e)) { let nm = p.names.get(o.en); if (nm === undefined) p.names.set(o.en, nm = o.en); p.ent.set(o.e, { name: nm, links: [], P: undefined }); fresh.push(o.e); }
    if (view === 'chest' && o.a === 'contents' && o.e != null && !(p.maxC.get(o.e) >= o.id)) p.maxC.set(o.e, o.id);
    if (o.occ == null) continue;
    let st = p.occ[view].get(o.occ);
    if (!st) p.occ[view].set(o.occ, st = { last: null, gone: 0, since: null, alt: null });
    st.last = { id: o.id, e: o.e, a: o.a, t: o.t, via: o.via, x: o.x, y: o.y, slots: o.slots, free: o.free };
    if (o.a === 'absence') { st.gone = o.id; st.since = null; st.alt = null; continue; }
    (st.since ??= new Set()).add(o.e);
    if (view === 'chest' && o.a === 'contents') (st.alt ??= new Map()).set(o.e, o.id);
  }
  const top = (sql) => stmt(db, sql).get().m;
  p.oid = Math.max(p.oid, top('SELECT MAX(observation_id) AS m FROM observations') ?? 0);
  // the instances' kinds (instance_of) and placing events: an instance first looked at now with what it has so far, then what is new
  for (let i = 0; i < fresh.length; i += 500) {
    const part = inJson(fresh.slice(i, i + 500));
    for (const r of stmt(db, `SELECT from_entity AS f, to_entity AS t FROM entity_links WHERE member_id = '' AND from_entity IN (SELECT value FROM json_each(?)) AND relation = 'instance_of' ORDER BY link_id`).all(part)) p.ent.get(r.f).links.push(r.t);
    for (const r of stmt(db, `SELECT pe.entity_id AS e, MAX(COALESCE(pv.occurred_utc, 0)) AS t FROM event_entities pe JOIN events pv ON pv.event_id = pe.event_id AND pv.member_id = ?
        WHERE pe.entity_id IN (SELECT value FROM json_each(?)) AND pe.role = 'placed' GROUP BY pe.entity_id`).all(member, part)) p.ent.get(r.e).P = Number(r.t);
  }
  if (!cold) {
    for (const r of stmt(db, `SELECT from_entity AS f, to_entity AS t FROM entity_links WHERE link_id > ? AND +member_id = '' AND +relation = 'instance_of' ORDER BY link_id`).all(p.link)) {
      const x = p.ent.get(r.f); if (x && !x.links.includes(r.t)) x.links.push(r.t);
    }
    for (const r of stmt(db, `SELECT pe.entity_id AS e, COALESCE(pv.occurred_utc, 0) AS t FROM events pv JOIN event_entities pe ON pe.event_id = pv.event_id AND pe.role = 'placed'
        WHERE pv.event_id > ? AND +pv.member_id = ?`).all(p.ev, member)) {
      const x = p.ent.get(r.e); if (x && !(x.P >= Number(r.t))) x.P = Number(r.t);
    }
  }
  p.link = Math.max(p.link, top('SELECT MAX(link_id) AS m FROM entity_links') ?? 0);
  p.ev = Math.max(p.ev, top('SELECT MAX(event_id) AS m FROM events') ?? 0);
  // the tile marks changed since the last read
  const M = p.marks, mchanged = new Set();
  // (the change event's kind is read for an ore only: the attach snapshot's ore is a point of the snapshot — readPoints)
  for (const r of stmt(db, `SELECT t.coord_sys AS cs, t.mark, t.x, t.y, t.state, t.what_entity AS w, t.change_utc AS cu, t.last_seen_utc AS lu,
        CASE WHEN t.mark = 'ore' THEN (SELECT ce.kind FROM events ce WHERE ce.event_id = t.change_event) END AS ck
      FROM tile_marks t WHERE t.member_id = ?1 AND (t.change_sequence > ?2 OR t.last_seen_sequence > ?2)`).all(member, M.seq)) {
    if (!M.rows[r.mark]) continue;
    // (kept small: 155,000 water tiles on 100 h of play. An ore: the tile, present or gone, the kind entity, the two times, made by the
    // snapshot. Water / a plot present: the very {x, y, t} readSpatial gives (t its last look / its change); gone: the tile and when)
    const T = (v) => (v == null ? 0 : Number(v));
    M.rows[r.mark].set(r.cs === 'world' ? `${r.x},${r.y}` : `${r.cs}|${r.x},${r.y}`, r.mark === 'ore' ? { x: r.x, y: r.y, s: r.state === 'present', w: r.w, cu: r.cu, lu: r.lu, snap: r.ck === 'state_snapshot' }
      : r.state === 'present' ? { x: Number(r.x), y: Number(r.y), t: T(r.mark === 'water' ? r.lu : r.cu) } : { x: r.x, y: r.y, gone: true, cu: r.cu });
    mchanged.add(r.mark);
  }
  // (the next read's rows: changed in a batch past S — every row this read sees was written at or before it)
  M.seq = S;
  for (const m of mchanged) { delete M.out[`${m}|present`]; delete M.out[`${m}|gone`]; delete M.out[`${m}|list`]; }
  // the kinds: every entity an instance link, a tile mark or a chest's items name; one with no ObjectID number read again
  const want = new Set();
  for (const x of p.ent.values()) for (const k of x.links) if (!p.kinds.has(k)) want.add(k);
  for (const m of mchanged) if (m === 'ore') for (const r of M.rows[m].values()) if (r.w != null && !p.kinds.has(r.w)) want.add(r.w);
  for (const [k, v] of p.kinds) if (v && v.oid == null) want.add(k);
  let kindsChanged = false;
  const got = new Set();
  for (let i = 0, ids = [...want]; i < ids.length; i += 500) {
    for (const r of stmt(db, `SELECT entity_id AS id, kind, source_id AS sid, json_extract(static_json, '$.object_id') AS oid FROM entities WHERE entity_id IN (SELECT value FROM json_each(?))`).all(inJson(ids.slice(i, i + 500)))) {
      got.add(r.id);
      const old = p.kinds.get(r.id);
      if (!old || old.oid !== r.oid) { if (old) kindsChanged = true; p.kinds.set(r.id, { id: r.id, kind: r.kind, sid: r.sid, oid: r.oid }); }
    }
  }
  for (const k of want) if (!got.has(k) && !p.kinds.has(k)) p.kinds.set(k, null);   // (no such entity: the LEFT JOIN's nothing)
  if (kindsChanged) for (const st of ['present', 'gone', 'list']) delete M.out[`ore|${st}`];   // (an ore's number: its kind's)
  return { p };
}

// the chests' contents looks (the observation's time, slots, free and items in slot order), read once each (an observation and
// its items are never changed) and kept while a current chest names them
function looksOf(db, P, cids) {
  const p = P.p, need = [...cids].filter((id) => !p.looks.has(id));
  for (let i = 0; i < need.length; i += 500) {
    const part = inJson(need.slice(i, i + 500));
    for (const r of stmt(db, 'SELECT observation_id AS id, observed_utc AS t, slots, free FROM observations WHERE observation_id IN (SELECT value FROM json_each(?))').all(part)) p.looks.set(r.id, { t: r.t, slots: r.slots, free: r.free, items: [] });
    const kinds = new Set();
    for (const r of stmt(db, 'SELECT observation_id AS id, amount AS n, kind_entity AS k FROM observation_items WHERE observation_id IN (SELECT value FROM json_each(?)) ORDER BY observation_id, slot').all(part)) { p.looks.get(r.id)?.items.push([r.k, r.n]); if (!p.kinds.has(r.k)) kinds.add(r.k); }
    if (kinds.size) {
      for (const r of stmt(db, `SELECT entity_id AS id, kind, source_id AS sid, json_extract(static_json, '$.object_id') AS oid FROM entities WHERE entity_id IN (SELECT value FROM json_each(?))`).all(inJson(kinds))) p.kinds.set(r.id, { id: r.id, kind: r.kind, sid: r.sid, oid: r.oid });
      for (const k of kinds) if (!p.kinds.has(k)) p.kinds.set(k, null);
    }
  }
  for (const id of p.looks.keys()) if (!cids.has(id)) p.looks.delete(id);
  return p.looks;
}

// the current things of one view as the views' rows joined to their instance links (LEFT JOIN entity_links l … LEFT JOIN
// entities k … AND k.kind = 'object_kind': one row per link, none — one row with no kind), each with what the reads take
function curRows(P, view) {
  const p = P.p, out = [];
  for (const [occ, st] of p.occ[view]) {
    const o = st.last;
    if (!o || o.a === 'absence') continue;
    const x = p.ent.get(o.e), ks = x.links.length ? x.links.map((k) => { const v = p.kinds.get(k); return v && v.kind === 'object_kind' ? v : null; }) : [null];
    let co = null, alt = null;
    if (view === 'chest') {
      const mc = p.maxC.get(o.e); co = mc != null && mc > st.gone ? mc : null;
      if (st.alt) for (const [e, id] of st.alt) if (e !== o.e && (alt == null || id > alt)) alt = id;
    }
    for (const k of ks) {
      let placed = null;
      if (k && st.since) for (const e of st.since) { const y = p.ent.get(e); if (y && y.P !== undefined && y.links.includes(k.id) && (placed == null || y.P > placed)) placed = y.P; }
      out.push({ occ, o, name: x.name, kname: k ? k.sid : null, oid: k ? k.oid : null, co, alt, placed });
    }
  }
  return out;
}
// the tile marks of one kind and state, as rows (kind entity read), kept until one of them or (ores) a kind's number changes
function markRows(P, mark, state) {
  const p = P.p, key = `${mark}|${state}`;
  if (p.marks.out[key]) return p.marks.out[key];
  const out = [];
  for (const r of p.marks.rows[mark].values()) if ((mark === 'ore' ? r.s : !r.gone) === (state === 'present')) { const k = mark === 'ore' && r.w != null ? p.kinds.get(r.w) : null; out.push({ x: r.x, y: r.y, cu: r.cu, lu: r.lu, snap: r.snap, kname: k ? k.sid : null, oid: k ? k.oid : null }); }
  return (p.marks.out[key] = out);
}
// the farm and water lists of readSpatial ({x, y, t}: a plot's time its change, water's its last look), ordered by (x, y) once —
// sortSpatial sorts them again in place (already in order) and nothing else changes them (memquery.mjs spatial reads them)
function markLists(P) {
  const out = P.p.marks.out, byXY = (a, b) => a.x - b.x || a.y - b.y;
  for (const mark of ['water']) {
    if (out[`${mark}|list`]) continue;
    const l = [];
    for (const r of P.p.marks.rows[mark].values()) if (!r.gone) l.push(r);   // (the kept {x, y, t} itself: nothing changes them)
    out[`${mark}|list`] = l.sort(byXY);
  }
  return { water: out['water|list'] };
}

// the current chests, stations and ores (projections; read with S in the same transaction) as FileStore's points, and
// beside them each point's last look (unix s) and whether the attach snapshot made it (G3: memsql-read.mjs)
// (기억DB 빠르게: from the projections kept above. The times' Map is read by key only — memsql-read.mjs g3: db.get, and its
// loop over the database's points counts and names the first difference in the log line — so its order is not the old read's)
function readPoints(P, game) {
  const idOf = (oid, name) => { if (oid != null && Number.isFinite(Number(oid))) return Number(oid); const k = game?.byName.get(name); return k ? +k.slice(2) : null; };
  const points = [], times = new Map();
  const put = (p, t, snapshot) => { points.push(p); times.set(`${p.kind}|${p.id}|${p.x},${p.y}`, { t: t == null ? 0 : Number(t), snapshot: !!snapshot }); };
  for (const view of ['chest', 'station']) for (const r of curRows(P, view)) {
    const id = idOf(r.oid, r.kname ?? r.name);
    if (id != null && r.o.x != null && r.o.y != null) put({ kind: view, id, x: Number(r.o.x), y: Number(r.o.y), fromPotMemory: false }, r.o.t, r.o.via === 'attach_snapshot');
  }
  for (const r of markRows(P, 'ore', 'present')) {
    const id = r.kname == null ? 0 : idOf(r.oid, r.kname);   // an ore of no kind (ObjectID.None) is 0, as memory.json writes it
    if (id != null) put({ kind: 'ore', id, x: Number(r.x), y: Number(r.y), fromPotMemory: false }, r.lu, r.snap);
  }
  points.sort((a, b) => (a.kind < b.kind ? -1 : a.kind > b.kind ? 1 : 0) || a.id - b.id || a.x - b.x || a.y - b.y);
  return { points, times };
}

// B13 재실기 R2 (HEAD 2026-11-24): what the database knows gone now and since when — a station / chest tile whose last look is an
// absence, an ore / water / farm tile mark gone — as `${kind}|${ObjectID number}|x,y` -> unix s (fix2-review 사소-4: the kind too;
// '' when the absence names none — water, a plot, a chest tile seen empty). G3 / G4: a thing the files still have, gone in the
// database after the file's last save, is db_ahead (memsql-read.mjs aheadJudge)
// (기억DB 빠르게: from the projections kept above; the Map is read by key only — memsql-read.mjs goneTime — so its order is not the old read's)
function readGone(P, game) {
  const idOf = (oid, name) => { if (oid != null && Number.isFinite(Number(oid))) return Number(oid); const k = name != null ? game?.byName.get(name) : null; return k ? +k.slice(2) : ''; };
  const m = new Map(), p = P.p;
  for (const view of ['station', 'chest']) {
    for (const st of p.occ[view].values()) {
      const o = st.last;
      if (!o || o.a !== 'absence' || o.x == null || o.y == null) continue;
      const x = o.e == null ? null : p.ent.get(o.e), ks = x && x.links.length ? x.links.map((k) => { const v = p.kinds.get(k); return v && v.kind === 'object_kind' ? v : null; }) : [null];
      for (const k of ks) m.set(`${view}|${!k || (k.sid == null && k.oid == null) ? '' : idOf(k.oid, k.sid)}|${Number(o.x)},${Number(o.y)}`, Number(o.t || 0));
    }
  }
  for (const mark of ['ore', 'water']) for (const r of markRows(P, mark, 'gone'))
    m.set(`${mark}|${mark === 'ore' ? (r.kname == null ? 0 : idOf(r.oid, r.kname)) : ''}|${Number(r.x)},${Number(r.y)}`, Number(r.cu || 0));
  return m;
}

// ---------------------------------------------------------------- B11: the LINKS sections' sources (design work/2026-11/
// 2026-11-24-B묶음6-LINKS-DB/design.md 2.1-2.4; design-v3 3.4). Read in the decision's one read transaction (the boundary S).

const EXIT_KEY = /^g:(-?\d+),(-?\d+):([EWNS])$/;
export const EXIT_PLACEHOLDER = '결과 확인 전에 기록이 끊김';   // AITravel.NoteExitTaken's outcome of a take with no result yet
export const MAX_EXIT_RECORDS = 2000;                          // AITravel.MaxExitRecords (TrimExits)
const jp = (s) => { try { return JSON.parse(s); } catch { return null; } };

// The exit records as travel-memory.json holds them (B11, HEAD: H2 / H3 / H4 removed): the member's latest part-travel
// snapshot (the game's records then, whole) and after it every exit_taken / exit_result event, by AITravel's own rules —
// a take makes the record (outcome the placeholder) when there is none, then visits + 1 and seq = ++ExitSeq; a result of an
// exit with no record changes nothing, an aborted one of 0 steps only over the placeholder, else outcome, steps and
// seq = ++ExitSeq. Exported for the tests (the rule table against the C#).
// resultAt, run: when the outcome shown was taken in and in which attempt. A snapshot starts the records again without them:
// an exit whose outcome and steps are the ones held before it goes on with its own.
function applyExitEvents(state, events, max = MAX_EXIT_RECORDS) {
  for (const e of events) {
    const d = typeof e.payload === 'string' ? jp(e.payload) : e.payload;
    if (!d) continue;
    if (e.kind === 'state_snapshot') {
      if (d.part !== 'travel') continue;
      const before = state.recs;
      state.recs = new Map(); state.counter = Number(d.exit_seq) || 0;
      for (const x of Array.isArray(d.exits) ? d.exits : []) if (Array.isArray(x) && typeof x[0] === 'string') {
        const r = { outcome: String(x[1] ?? ''), steps: +x[2] || 0, visits: +x[3] || 0, seq: +x[4] || 0 }, old = before.get(x[0]);
        if (old?.resultAt != null && old.outcome === r.outcome && old.steps === r.steps) { r.resultAt = old.resultAt; r.run = old.run; }
        state.recs.set(x[0], r);
      }
    } else if (e.kind === 'exit_taken') {
      const key = String(d.key || ''); if (!key) continue;
      let r = state.recs.get(key);
      if (!r) {
        state.recs.set(key, r = { outcome: EXIT_PLACEHOLDER, steps: 0, visits: 0, seq: 0 });
        while (state.recs.size > max) { let oldest = null, seq = Infinity; for (const [k, v] of state.recs) if (v.seq < seq) { seq = v.seq; oldest = k; } state.recs.delete(oldest); }
      }
      r.visits++; r.seq = ++state.counter; if (e.t != null) r.t = Number(e.t);
    } else if (e.kind === 'exit_result') {
      const r = state.recs.get(String(d.key || ''));
      if (!r) continue;
      const steps = +d.steps || 0;
      if (d.aborted === true && steps === 0 && r.outcome !== EXIT_PLACEHOLDER) continue;
      r.outcome = String(d.outcome ?? ''); r.steps = steps; r.seq = ++state.counter; if (e.t != null) r.t = Number(e.t);
      r.resultAt = e.t != null ? Number(e.t) : null; r.run = e.run || null;
    }
  }
}
function materializeExits(recs) {
  const out = [];
  out.at = new Map(); out.results = new Map();
  for (const [key, r] of recs) { const m = EXIT_KEY.exec(key); if (m) { out.push({ key, x: +m[1], y: +m[2], dir: m[3], outcome: r.outcome, steps: r.steps, visits: r.visits, seq: r.seq }); if (r.t != null) out.at.set(key, r.t); if (r.resultAt != null) out.results.set(key, { t: r.resultAt, run: r.run }); } }
  return out;
}
export function foldExits(events, max = MAX_EXIT_RECORDS) {
  const state = { recs: new Map(), counter: 0 };
  applyExitEvents(state, events, max);
  return materializeExits(state.recs);
}

// Exits folded in the row cache: every exit event and part-travel snapshot from the first one, then what is new.
const EXIT_EVENTS = `SELECT kind, payload_json AS payload, occurred_utc AS t, run_id AS run FROM events`;
const EXIT_KINDS = `source = 'mem' AND (kind IN ('exit_taken', 'exit_result') OR (kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'travel'))`;
function readExits(db, c, member, S) {
  const ex = c.exits ??= { lastEid: 0, recs: new Map(), counter: 0, out: null };
  const rows = ex.lastEid
    ? stmt(db, `${EXIT_EVENTS} WHERE event_id > ? AND +member_id = ? AND ${EXIT_KINDS} AND committed_sequence <= ? ORDER BY committed_sequence, event_id`).all(ex.lastEid, member, S)
    : stmt(db, `${EXIT_EVENTS} WHERE member_id = ? AND kind IN ('exit_taken', 'exit_result', 'state_snapshot') AND ${EXIT_KINDS} AND committed_sequence <= ? ORDER BY committed_sequence, event_id`).all(member, S);
  ex.lastEid = Math.max(ex.lastEid, Number(stmt(db, 'SELECT COALESCE(MAX(event_id), 0) AS m FROM events').get().m) || 0);
  if (rows.length || !ex.out) { applyExitEvents(ex, rows); ex.out = materializeExits(ex.recs); }
  const copy = ex.out.slice();
  copy.at = ex.out.at; copy.results = ex.out.results;
  return copy;
}

// Observed tiles (1x1, state='seen') and each tile's first time, kept in the row cache and updated in place by rowid.
function readCells(db, c, member) {
  let cc = c.cells;
  if (!cc || cc.cellSize !== 1) cc = c.cells = { cellSize: 1, rid: 0, seen: new Set(), cellAt: new Map() };
  const rows = cc.rid
    ? stmt(db, `SELECT rowid AS rid, cx, cy, first_utc FROM spatial_cells WHERE rowid > ? AND +member_id = ? AND cell_size = 1 AND coord_sys = 'world' AND state = 'seen'`).all(cc.rid, member)
    : stmt(db, `SELECT rowid AS rid, cx, cy, first_utc FROM spatial_cells WHERE member_id = ? AND cell_size = 1 AND coord_sys = 'world' AND state = 'seen'`).all(member);
  for (const r of rows) {
    const k = `${Number(r.cx)},${Number(r.cy)}`;
    cc.seen.add(k);
    if (r.first_utc != null) cc.cellAt.set(`seen|${k}`, Number(r.first_utc));
  }
  const max = stmt(db, 'SELECT MAX(rowid) AS m FROM spatial_cells').get().m;
  if (max != null && max > cc.rid) cc.rid = max;
  return { seen: cc.seen, cellAt: cc.cellAt };
}

// the spatial lists in FileStore.spatial's shape (memstore.mjs memSpatial; design 2.1, 2.2), ordered by the same sortSpatial
// (기억DB 빠르게: the stations, chests, ores, farm and water from the projections kept in the row cache — readProj)
function readSpatial(db, c, member, game, S, P) {
  const idOf = (oid, name) => { if (oid != null && Number.isFinite(Number(oid))) return Number(oid); const k = game?.byName.get(name); return k ? +k.slice(2) : null; };
  const T = (v) => (v == null ? 0 : Number(v));
  // 놓음 이어짐 (design 2.1): placed when any instance of the same kind seen on the tile since its last absence has the placed role
  // on an event of this member (an instance node is the world's: another member's placing is not this one's)
  // (fix3-review 중요-1: the newest placing event's time — placed = it is not NULL, the same truth as the EXISTS of before)
  // (기억DB 빠르게: curRows' placed — the instances of the tile looked at since its last absence, of the row's kind, their placing)
  const stations = [];
  // (fix3-review 중요-1) the time of the database event that set each field a comparison may find different — never serialised
  // (기억DB 빠르게: read by key only — memsql-read.mjs g4 changeAt.get — so its order is not the old read's)
  const changeAt = new Map(), at = (kind, id, x, y, o) => changeAt.set(`${kind}|${id}|${x},${y}`, o);
  for (const r of curRows(P, 'station')) {
    const id = idOf(r.oid, r.kname ?? r.name), x = r.o.x, y = r.o.y;
    if (id != null && x != null && y != null) { stations.push({ kind: 'station', id, key: `o:${id}`, x: Number(x), y: Number(y), seen: T(r.o.t), placed: r.placed != null }); at('station', id, Number(x), Number(y), { placed: r.placed == null ? null : Number(r.placed) }); }
  }
  const ores = [];
  for (const r of markRows(P, 'ore', 'present')) {
    const id = r.kname == null ? 0 : idOf(r.oid, r.kname);
    if (id != null) ores.push({ kind: 'ore', id, key: `o:${id}`, x: Number(r.x), y: Number(r.y), seen: T(r.lu), placed: false });
  }
  const chests = [], cur = curRows(P, 'chest');
  const looks = looksOf(db, P, new Set(cur.map((r) => r.co ?? r.alt).filter((x) => x != null)));
  for (const r of cur) {
    const id = idOf(r.oid, r.kname ?? r.name), lo = r.o;
    if (id == null || lo.x == null || lo.y == null) continue;
    const cid = r.co ?? r.alt, ch = { kind: 'chest', id, key: `o:${id}`, x: Number(lo.x), y: Number(lo.y), seen: T(lo.t), placed: r.placed != null, opened: 0, slots: 0, free: 0, items: [] };
    const chAt = { placed: r.placed == null ? null : Number(r.placed), opened: null, slots: null };
    at('chest', id, Number(lo.x), Number(lo.y), chAt);
    // the slots of the last look when it has them, else the contents'. B13 네 번째 실기: when that last look IS a contents look (the
    // chest just opened: last_oid = contents_oid — gemini rep4·44·45·46) the look that gave slots / free is that opening: its
    // time. A look of another aspect (the snapshot's presence) has no change time: a difference there is a mismatch
    if (lo.slots != null) { ch.slots = T(lo.slots); ch.free = T(lo.free); if (lo.a === 'contents') chAt.slots = T(lo.t); }
    if (cid != null) {
      const o = looks.get(cid);
      ch.opened = T(o?.t);
      chAt.opened = ch.opened;
      if (lo.slots == null) { ch.slots = T(o?.slots); ch.free = T(o?.free); chAt.slots = ch.opened; }
      for (const [kid, n] of o?.items || []) { const kk = P.p.kinds.get(kid); if (!kk) continue; const k = idOf(kk.oid, kk.sid); if (k != null && Number(n) > 0) ch.items.push({ key: `o:${k}`, n: Number(n) }); }
      ch.items.sort((a, b) => b.n - a.n || +a.key.slice(2) - +b.key.slice(2));
      if (r.co == null) ch.unconfirmed = true;   // H1: the contents of another instance on the tile (maybe the same chest)
    }
    chests.push(ch);
  }
  const { water } = markLists(P), farm = [];   // the field: the world's farm-plots.json (DbStore.spatial)
  // (B13 fix-review 중요-1: each cell's first time beside the sets — G4's db_ahead window, cellTimes())
  const { seen, cellAt } = readCells(db, c, member);
  const exits = readExits(db, c, member, S);
  // avoid: per zone its newest zone event (exp avoid_set / avoid_clear, the snapshot's avoid_set) up to S, in force when avoid_set
  const avoid = [];
  for (const r of stmt(db, `SELECT e.kind, e.payload_json AS p FROM entities z JOIN event_entities ee ON ee.entity_id = z.entity_id AND ee.role = 'zone'
      JOIN events e ON e.event_id = ee.event_id
      WHERE z.kind = 'avoid_zone' AND z.scope = ? AND e.member_id = ? AND e.committed_sequence <= ?
        AND e.event_id = (SELECT e2.event_id FROM event_entities ee2 JOIN events e2 ON e2.event_id = ee2.event_id
          WHERE ee2.entity_id = z.entity_id AND ee2.role = 'zone' AND e2.member_id = ? AND e2.committed_sequence <= ?
          ORDER BY COALESCE(e2.occurred_utc, 0) DESC, CASE WHEN e2.source = 'mem' AND json_extract(e2.payload_json, '$.snapshot') = 1 THEN 0 WHEN e2.source = 'exp' AND e2.source_event_id IS NOT NULL THEN 1 ELSE 2 END DESC, COALESCE(e2.source_event_id, 0) DESC, e2.event_id DESC LIMIT 1)`).all(`member:${member}`, member, S, member, S)) {
    if (r.kind !== 'avoid_set') continue;
    const d = jp(r.p); if (!d) continue;
    const xy = Array.isArray(d.tile) ? d.tile : Array.isArray(d.xy) ? d.xy : null;   // R5: a named place's tile is xy (the snapshot's)
    if (!xy || !Number.isFinite(+xy[0]) || !Number.isFinite(+xy[1])) continue;
    avoid.push({ x: +xy[0], y: +xy[1], r: +d.r || 0, why: String(d.why || ''), set: +d.set || 0 });
  }
  // finds now (from incremental readProj state), findsKept, noDamage
  const finds = [];
  for (const [eid, f] of P.p.finds) {
    if (!f.present) continue;
    const x = P.p.ent.get(eid);
    if (!x) continue;
    for (const lid of x.links) {
      const k = P.p.kinds.get(lid);
      if (!k) continue;
      const id = idOf(k.oid, k.sid);
      if (id != null) {
        finds.push({ kind: 'find', id, key: `o:${id}`, x: Number(f.x), y: Number(f.y), w: Math.max(1, T(f.w)), h: Math.max(1, T(f.h)), first: T(f.first), seen: T(f.seen), placed: false });
        at('find', id, Number(f.x), Number(f.y), { first: T(f.first), size: f.sized == null ? null : T(f.sized) });
      }
    }
  }
  let findsKept = P.p.hasFindObs;
  if (!findsKept) {
    const kept = stmt(db, `SELECT json_extract(payload_json, '$.finds_kept') AS b FROM events WHERE member_id = ? AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'memory' AND committed_sequence <= ? ORDER BY event_id DESC LIMIT 1`).get(member, S);
    findsKept = Number(kept?.b) === 1;
  }
  const noDamage = [], ndAt = new Map();
  for (const r of stmt(db, `SELECT json_extract(payload_json, '$.id') AS id, json_extract(payload_json, '$.tile[0]') AS x, json_extract(payload_json, '$.tile[1]') AS y, json_extract(payload_json, '$.seen') AS t
      FROM events WHERE member_id = ? AND source = 'mem' AND kind = 'no_damage' AND committed_sequence <= ? ORDER BY event_id`).all(member, S)) {
    const k = `${r.id}|${r.x},${r.y}`, t = T(r.t), at = ndAt.get(k);
    if (at) { if (t > at.t) at.t = t; continue; }
    const n = { id: Number(r.id), x: Number(r.x), y: Number(r.y), t }; ndAt.set(k, n); noDamage.push(n);
  }
  const exitAt = exits.at, exitResults = exits.results;
  const sp = sortSpatial({ stations, ores, chests, farm, water, seen, exits, avoid, finds, findsKept, noDamage });
  sp.exits.at = exitAt; sp.exits.results = exitResults;
  Object.defineProperty(sp, 'cellAt', { value: cellAt, enumerable: false });
  Object.defineProperty(sp, 'changeAt', { value: changeAt, enumerable: false });   // not part of the lists (never copied or serialised)
  return sp;
}

// The heard lines (design 2.3): every utterance up to S as its chat file line (line_json) through the file path's own
// chatTake / chatLine / extraOf, in commit order (= the file's: one writer FIFO, Wrote before the append), read on from the
// cache's end; the member's audience rows say which it heard (the file path's time line rule, D2), its play then from the
// line (plays[me], else play when play_of is it), else the row's. preLine: an utterance this member heard has no line_json (a
// row from before schema 5: the heard decision answers from the files, pre_line).
// B11 재검수 (review-2 사소-1, HEAD 2026-11-24): the order is the lines' place in chat.jsonl, never their clock — file_line
// (schema 6: an attach snapshot's talk part numbers every line up to the file's size then), and after every numbered line the
// ones not numbered yet in commit order (written live after the last talk part: W9 hands them over in the file's order). So a
// clock set back or a tie in one second keeps the file's order. A talk part
// committed since the last read (it numbers and puts in lines before ones already read) makes the list read again from the start.
// 기억DB 빠르게 (2026-11-26; work/2026-11/2026-11-26-기억DB-확장성-조사.md 2.4-B, 4.3): the same lists, read by what is new only.
// - new rows by rowid (utterances has no committed_sequence index: the old WHERE read the whole table every decision). The
//   writer only appends rows and never deletes one, and it commits database_meta's sequence in the batch that writes them, so
//   the rows of a read are those with a rowid up to the last one it saw and the next read's new ones are rowid > it; in commit
//   order a row's committed_sequence never falls as its rowid grows.
// - the talk part's check through members (ix_events_member_kind; the old one was a scan of every event).
// - every row read once (chatClass) and kept in rowid order with its file_line; a talk part only numbers rows that had no
//   file_line (AIMemApply.Talk: "... WHERE file_line IS NULL") and adds rows, so "again from the start" is: the new rows and the
//   numbers of the rows that had none, merged into the numbered order, then the kept rows put in again (chatApply's rules) in the
//   old ORDER BY's order (file_line IS NULL, file_line, committed_sequence, rowid — the sequence follows the rowid). A notice kept
//   as text is not kept here (a big chat file is mostly the game's notices): they are read again by rowid. The audience rows are never changed or removed (ON
//   CONFLICT DO NOTHING), nor is a row's line_json: they are read on, not again.
function readHeard(db, c, member, S) {
  const fresh = (ver) => ({ seq: 0, rid: 0, c: { offset: 0, lines: [], extra: [], ids: new Set() }, aud: new Map(), preLine: 0, ver,
    R: { rid: [], fl: [], kind: [], pay: [] }, num: [], nul: [], numNew: [] });
  let u = c.utt ??= fresh(0);
  const talkSince = u.seq > 0 && db.prepare(`SELECT EXISTS(SELECT 1 FROM members m CROSS JOIN events e ON e.member_id = m.member_id AND e.kind = 'state_snapshot'
      WHERE e.committed_sequence > ?1 AND e.committed_sequence <= ?2 AND json_extract(e.payload_json, '$.part') = 'talk')
    OR EXISTS(SELECT 1 FROM events e WHERE e.member_id IS NULL AND e.kind = 'state_snapshot' AND e.committed_sequence > ?1 AND e.committed_sequence <= ?2 AND json_extract(e.payload_json, '$.part') = 'talk') AS x`).get(u.seq, S).x === 1;
  // a row kept: its rowid, file_line, kind and what the kind needs again — the line as read (1), the id (3, 4), nothing (0, 2)
  const R = u.R, keep = (r) => { const i = R.rid.length, [k, p] = r.line_json == null ? [0, null] : chatClass(r.line_json); R.rid.push(r.rid); R.fl.push(r.fl); R.kind.push(k); R.pay.push(k === 1 ? p : k === 3 ? p : k === 4 ? p[0] : null); return [i, k, p]; };
  const byFl = (a, b) => R.fl[a] - R.fl[b] || R.rid[a] - R.rid[b];
  let changed = false;
  if (u.seq === 0 || talkSince) {
    // (again) from the start: the rows that had no file_line, as they are now; the new rows; the numbered order merged
    const now = new Map();
    for (let i = 0; i < u.nul.length; i += 500) {
      const part = u.nul.slice(i, i + 500);
      for (const r of stmt(db, `SELECT rowid AS rid, file_line AS fl FROM utterances WHERE rowid IN (SELECT value FROM json_each(?))`).all(JSON.stringify(part.map((p) => R.rid[p])))) now.set(r.rid, r.fl);
    }
    const added = [], nul = [];
    for (const p of u.nul) { const fl = now.get(R.rid[p]); if (fl != null) { R.fl[p] = fl; added.push(p); } else nul.push(p); }
    for (const p of u.numNew) added.push(p);
    for (const r of stmt(db, `SELECT rowid AS rid, file_line AS fl, line_json FROM utterances WHERE rowid > ? AND committed_sequence > 0 AND committed_sequence <= ? ORDER BY rowid`).all(u.rid, S)) {
      const [p] = keep(r); u.rid = r.rid; (r.fl == null ? nul : added).push(p);
    }
    added.sort(byFl);
    const num = [];
    for (let i = 0, j = 0; i < u.num.length || j < added.length;) num.push(j >= added.length || (i < u.num.length && byFl(u.num[i], added[j]) <= 0) ? u.num[i++] : added[j++]);
    const v = { ...fresh(u.ver + 1), seq: u.seq, rid: u.rid, aud: u.aud, preLine: u.preLine, R, num, nul };
    // chatApply on every row in that order: the lines as they are; the notices by their place only, then their text
    const cc = v.c, kept = [];
    for (const list of [num, nul]) for (const p of list) {
      const k = R.kind[p], pay = R.pay[p];
      if (k === 1) { if (!cc.ids.has(pay.id)) { cc.ids.add(pay.id); cc.lines.push(pay); } }
      else if (k === 2 || (k === 4 && !cc.ids.has(pay))) kept.push(p);
    }
    const text = new Map();
    for (let i = 0; i < kept.length; i += 500) for (const r of stmt(db, `SELECT rowid AS rid, line_json FROM utterances WHERE rowid IN (SELECT value FROM json_each(?))`).all(JSON.stringify(kept.slice(i, i + 500).map((p) => R.rid[p])))) text.set(r.rid, r.line_json);
    cc.extra = kept.map((p) => text.get(R.rid[p]));
    u = c.utt = v; changed = true;
  } else {
    // read on: the new rows in the old ORDER BY's order, put after the lines read before (as the old read on did)
    const rows = stmt(db, `SELECT rowid AS rid, file_line AS fl, line_json FROM utterances WHERE rowid > ? AND committed_sequence > 0 AND committed_sequence <= ? ORDER BY file_line IS NULL, file_line, committed_sequence, rowid`).all(u.rid, S);
    const ps = new Array(rows.length);
    for (const i of rows.map((_, i) => i).sort((a, b) => rows[a].rid - rows[b].rid)) { const r = rows[i], kp = keep(r); u.rid = r.rid; ps[i] = kp; (r.fl == null ? u.nul : u.numNew).push(kp[0]); }
    for (const [, k, p] of ps) chatApply(u.c, k, p);
    if (rows.length) changed = true;
  }
  const aud = stmt(db, `SELECT a.utterance_id AS id, a.play, u.line_json IS NULL AS nul FROM utterance_audience a JOIN utterances u ON u.utterance_id = a.utterance_id
      WHERE a.member_id = ? AND a.committed_sequence > ? AND a.committed_sequence <= ?`).all(member, u.seq, S);
  for (const a of aud) { if (!u.aud.has(a.id)) u.aud.set(a.id, a.play == null ? null : Number(a.play)); if (a.nul) u.preLine++; }
  if (changed || aud.length) u.ver++;
  u.seq = S;
  return u;
}
// chatinc (memsql 읽기 기본 켬 준비 2.6, HEAD 2026-11-25): the member's last talk part up to S says its read of chat.jsonl is not
// done (cursor.done false: the first read of a long file goes in chunks, AIMemApply.Talk) — its heard lines are the file's
// first part only: "<bytes>/<to>" (memsql-read: the decision from the files, talk_pending), else null
function readTalkPending(db, member, S) {
  const t = stmt(db, `SELECT json_extract(payload_json, '$.cursor.done') AS done, json_extract(payload_json, '$.cursor.bytes') AS b, json_extract(payload_json, '$.cursor.to') AS t FROM events
      WHERE member_id = ? AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'talk' AND committed_sequence <= ? ORDER BY event_id DESC LIMIT 1`).get(member, S);
  return t && t.done === 0 ? `${t.b}/${t.t}` : null;
}
function readCellsPending(db, member, S) {
  const t = stmt(db, `SELECT json_extract(payload_json, '$.done') AS done, json_extract(payload_json, '$.next') AS n, json_extract(payload_json, '$.total') AS tot FROM events
      WHERE member_id = ? AND kind = 'state_snapshot' AND json_extract(payload_json, '$.part') = 'travel_cells' AND committed_sequence <= ? ORDER BY event_id DESC LIMIT 1`).get(member, S);
  return t && t.done === 0 ? `${t.n}/${t.tot}` : null;
}
function heardOfDb(u, member) {
  if (u.raw && u.raw.ver === u.ver) return u.raw.v;
  const c = u.c, playOf = (h) => {
    const pv = h.plays[member];
    if (pv != null && pv !== '' && Number.isFinite(+pv) && +pv >= 0) return +pv;
    if (h.playOf === member && h.play >= 0) return h.play;
    const a = u.aud.get(h.id); return a == null ? null : a;
  };
  const lines = [];
  let lastT = 0;
  for (const [n, h] of c.lines.entries()) { if (h.t > lastT) lastT = h.t; if (u.aud.has(h.id)) lines.push({ h, n, play: playOf(h) }); }
  let ex = null;
  const v = {
    lines, lastT, extraCount: c.extra.length,
    extra: () => ex || (ex = extraOf(c).map((h, n) => ({ h, n })).filter(({ h }) => u.aud.has(h.id)).map(({ h, n }) => ({ h, n, play: playOf(h) }))),
    notices: () => extraOf(c),   // every game / command notice (H6 windows, as FileStore)
  };
  u.raw = { ver: u.ver, v };
  return v;
}

// The people near at each run's end (design 2.4; goal_runs.nearby_known, the end event's nearby / nearby_host roles):
// run -> {known, names (ord order; the host "이름(호스트)")}; a run with no ended goal_runs row: none
// 기억DB 빠르게 (조사 2.4-A): kept in the row cache and read on. A run's row is made at its start and ended once (AIMemApply
// GoalRun: "… WHERE … outcome IS NULL"), its nearby_known and the end event's nearby roles in that same transaction, and no row
// is removed: the rows read are the new ones (rowid past the last read) and the ones still open at the last read (by rowid).
// The Map is the same object from decision to decision (DbStore.nearby reads it by run only, memstore-db.mjs DbStore.nearby).
function readNearby(db, member, S, c) {
  const nb = c.nearby ??= { rid: 0, open: [], m: new Map() };
  const rows = nb.rid ? stmt(db, `SELECT rowid AS rid, run_id, nearby_known, end_event, end_sequence FROM goal_runs WHERE rowid > ? AND +member_id = ?`).all(nb.rid, member)
    : stmt(db, `SELECT rowid AS rid, run_id, nearby_known, end_event, end_sequence FROM goal_runs WHERE member_id = ?`).all(member);
  if (nb.open.length) rows.unshift(...stmt(db, `SELECT rowid AS rid, run_id, nearby_known, end_event, end_sequence FROM goal_runs WHERE rowid IN (SELECT value FROM json_each(?))`).all(JSON.stringify(nb.open)));
  const max = stmt(db, 'SELECT MAX(rowid) AS m FROM goal_runs').get().m;
  if (max != null && max > nb.rid) nb.rid = max;
  const m = nb.m, byEnd = new Map(), open = [];
  for (const r of rows) {
    if (r.end_sequence == null || Number(r.end_sequence) > S) { open.push(r.rid); continue; }
    const v = { known: Number(r.nearby_known) === 1, names: [] }; m.set(r.run_id, v); if (r.end_event != null) byEnd.set(Number(r.end_event), v);
  }
  nb.open = open;
  if (byEnd.size) for (const r of stmt(db, `SELECT ee.event_id, ee.role, en.source_id FROM event_entities ee JOIN entities en ON en.entity_id = ee.entity_id
      WHERE ee.event_id IN (SELECT value FROM json_each(?)) AND ee.role IN ('nearby', 'nearby_host') ORDER BY ee.event_id, ee.ord`).all(JSON.stringify([...byEnd.keys()]))) {
    const v = byEnd.get(Number(r.event_id)); if (v) v.names.push(r.role === 'nearby_host' ? `${r.source_id}(호스트)` : String(r.source_id));
  }
  return m;
}

// What a member saw of chests and ores while an attempt was open: the mem events that carry a run (the mod: a chest opened, read again,
// placed or seen gone; ore tiles new, of another kind or gone), run -> [{kind, d}] in commit order. Kept in the row cache and read on.
const TOUCHED = `('chest_opened', 'chest_reread', 'chest_placed', 'chest_gone', 'tiles_changed')`;
function readTouched(db, member, S, c) {
  const tc = c.touched ??= { seq: 0, m: new Map() };
  const cols = 'SELECT kind, run_id, payload_json FROM events WHERE', tail = `AND source = 'mem' AND run_id IS NOT NULL AND committed_sequence <= ? ORDER BY committed_sequence, event_id`;
  const rows = tc.seq ? stmt(db, `${cols} scope = 'member' AND member_id = ? AND committed_sequence > ? AND +kind IN ${TOUCHED} ${tail}`).all(member, tc.seq, S)
    : stmt(db, `${cols} member_id = ? AND kind IN ${TOUCHED} ${tail}`).all(member, S);
  for (const r of rows) { let l = tc.m.get(r.run_id); if (!l) tc.m.set(r.run_id, l = []); l.push({ kind: r.kind, d: JSON.parse(r.payload_json) }); }
  tc.seq = S;
  return tc.m;
}

// One decision's read of the database: {ok:false, why, detail} or {ok:true, store-making parts, info}.
// why: missing (no file) · open · not_memory_db · not_ready · schema (not 4) · world · generation (the cache's generation
// changed: the cache is dropped and built again; this decision goes to the files) · no_member · read (an SQLite error,
// busy past timeoutMs) · rebuild (a row that could not be made).
// fileState: the file context's state of the same decision (FileStore.state: dir, play, mem, bases, statePlay …).
// links (B11 review 사소-5, HEAD 2026-11-24): which LINKS sources to read — {spatial, heard, nearby}, all by default (the
// tests' contract); the read switch passes the decision's LINKS. gate(r): called with the read's checks material (heard
// read first when asked: pre_line needs it) before the spatial and nearby reads; false (a fallback is decided) skips them.
// A source not read is null and its store method throws (a call that slipped past LINKS shows).
export function readDb({ file, world, member, game, joinEnd = false, timeoutMs = 1000, links = { spatial: true, heard: true, nearby: true }, gate = null }) {
  if (!existsSync(file)) return { ok: false, why: 'missing', detail: file };
  let db;
  const tf = performance.now();
  try { db = new DatabaseSync(file, { readOnly: true, timeout: timeoutMs }); }
  catch (e) { return { ok: false, why: 'open', detail: String(e.message || e).slice(0, 200) }; }
  const t0 = performance.now();
  const ms = { db_file: +(t0 - tf).toFixed(2) };   // opening the file; db_close: the COMMIT and the close (set in finally, on the result's own ms)
  try {
    db.exec('BEGIN');
    let meta;
    try { meta = db.prepare('SELECT world_id, generation_id, schema_version, committed_sequence, ready, active_catalog FROM database_meta WHERE id = 1').get(); }
    catch (e) { return { ok: false, why: 'not_memory_db', detail: String(e.message || e).slice(0, 200) }; }
    if (!meta || meta.ready !== 1) return { ok: false, why: 'not_ready' };
    const boundary = { world: meta.world_id, generation: meta.generation_id, schema: Number(meta.schema_version), committed: Number(meta.committed_sequence), activeCatalog: meta.active_catalog ?? null };
    if (boundary.schema !== DB_SCHEMA) return { ok: false, why: 'schema', detail: `schema ${boundary.schema} (DbStore reads ${DB_SCHEMA})`, boundary };
    if (world && boundary.world !== world) return { ok: false, why: 'world', detail: boundary.world, boundary };
    const key = `${file}|${member}|${!!joinEnd}`;
    let c = caches.get(key), generation = false;
    if (c && (c.generation !== boundary.generation || c.schema !== boundary.schema)) { generation = true; c = null; }
    if (c && c.game !== game) c = null;   // the names (objKey) follow the game graph: built again, as the file opener does
    if (!c) {
      const rebuilds = (caches.get(key)?.index.rebuilds || 0);
      const index = new DbIndex(file, game, { joinEnd });
      index.rebuilds = rebuilds + 1;
      c = { generation: boundary.generation, schema: boundary.schema, game, index, grants: { seq: 0, n: 0, seen: new Map(), held: new Map(), fought: new Map(), patterns: new Map(), variants: new Map(), tiles: [], drops: [], unmapped: new Set(), known: null } };
      caches.set(key, c);
    }
    const S = boundary.committed;
    const m = db.prepare('SELECT first_sequence FROM members WHERE member_id = ?').get(member);
    const tRead = performance.now();
    let newEvents = 0;
    try { newEvents = readEvents(db, c, member, S); }
    catch (e) { caches.delete(key); return { ok: false, why: e instanceof SyntaxError || e instanceof TypeError ? 'rebuild' : 'read', detail: String(e.message || e).slice(0, 200), boundary }; }
    const known = readKnown(db, c, member, S, game);
    let P;
    try { P = readProj(db, c, member, game, S); } catch (e) { caches.delete(key); throw e; }
    const { points, times: pointTimes } = readPoints(P, game);
    const goneAt = readGone(P, game);
    const first = m ? Number(m.first_sequence) : null;
    const rejected = m ? db.prepare(`SELECT committed_sequence AS seq, kind, reason FROM write_batches WHERE member_id = ? AND status = 'rejected' AND committed_sequence >= ? ORDER BY committed_sequence`).all(member, first)
      .map((r) => ({ seq: Number(r.seq), kind: r.kind, reason: String(r.reason || '').slice(0, 160) })) : [];
    const rejectedShared = m ? db.prepare(`SELECT committed_sequence AS seq, kind FROM write_batches WHERE member_id IS NULL AND status = 'rejected' AND kind = 'utterance' AND committed_sequence >= ? ORDER BY committed_sequence`).all(first)
      .map((r) => ({ seq: Number(r.seq), kind: r.kind })) : [];
    const lastCommit = db.prepare('SELECT committed_utc FROM write_batches ORDER BY committed_sequence DESC LIMIT 1').get();
    // (d): when this member's records in the database start — the commit of its first batch (members.first_sequence)
    const sinceRow = m ? db.prepare('SELECT committed_utc FROM write_batches WHERE committed_sequence = ?').get(first) : null;
    ms.db_build = +(performance.now() - tRead).toFixed(2); ms.db_open = +(tRead - t0).toFixed(2);
    if (generation) return { ok: false, why: 'generation', detail: `${boundary.generation}`, boundary, ms };
    if (!m || !c.index.chk.n) return { ok: false, why: 'no_member', boundary, ms };
    const r = { ok: true, boundary, cache: c, known, points, pointTimes, goneAt, spatial: null, heard: null, preLine: 0, cellsPending: null, nearby: null, touched: null, rejected, rejectedShared, lastCommitUtc: lastCommit ? Number(lastCommit.committed_utc) : null, since: sinceRow ? Number(sinceRow.committed_utc) : null, newEvents, ms };
    // B11 (design 2.1-2.4): the LINKS sections' sources at the same boundary — only those the decision reads, and none when
    // the checks already send it to the files
    const tSp = performance.now();
    // chatinc: talkPending — the talk part still putting the old lines in (the decision goes to the files: talk_pending). Then the
    // heard lines are not read (review-chatinc 사소-1: each chunk is a talk part, which makes them read again from the start — 0.6-3.5 s
    // a decision on 50-200 MB); DbStore.heard() says so if asked (memsql-read builds that context without them)
    // (기억DB 빠르게: the parts kept in the row cache and read on — a read that fails half way drops the cache, as readEvents' does)
    try {
      if (links.heard && !(r.talkPending = readTalkPending(db, member, S))) { const utt = readHeard(db, c, member, S); r.heard = heardOfDb(utt, member); r.preLine = utt.preLine; }
      if (links.spatial) r.cellsPending = readCellsPending(db, member, S);
      if (!gate || gate(r)) {
        if (links.spatial) r.spatial = readSpatial(db, c, member, game, S, P);
        if (links.nearby) { r.nearby = readNearby(db, member, S, c); r.touched = readTouched(db, member, S, c); }
      }
    } catch (e) { caches.delete(key); throw e; }
    ms.db_links = +(performance.now() - tSp).toFixed(2);
    return r;
  } catch (e) {
    return { ok: false, why: 'read', detail: String(e.message || e).slice(0, 200) };
  } finally {
    const tc = performance.now();
    try { db.exec('COMMIT'); } catch { /* the read ends with the statement anyway */ }
    try { db.close(); } catch { /* closed */ }
    ms.db_close = +(performance.now() - tc).toFixed(2);
  }
}

// tests: forget every row cache (a new database at the same path)
export function _dropCaches() { caches.clear(); }

// The store over a read: FileStore's methods on the database's index, the database's known and points, the files' state
// (dir, member, world, mem, bases, chat file) of the same decision with play = max(the database's latest play, exp_state).
export class DbStore extends FileStore {
  constructor(read, fileState) {
    const index = read.cache.index;
    const statePlay = Number.isFinite(fileState?.statePlay) ? fileState.statePlay : null;
    super(index, { ...fileState, play: statePlay == null ? index.maxPlay : Math.max(index.maxPlay, statePlay), known: undefined, view: undefined, viewNote: undefined });
    this.db = { boundary: read.boundary, known: read.known, points: read.points, spatial: read.spatial, heard: read.heard, talkPending: read.talkPending, cellsPending: read.cellsPending, nearby: read.nearby, touched: read.touched, goneAt: read.goneAt };
  }
  known() { return this.db.known; }
  memPoints() { return this.db.points; }
  // B11 (design 2.1-2.4; design-v3 3.4): the LINKS sections from the database, read at the decision's boundary.
  // spatial(): FileStore.spatial's lists (a copy each call: the query marks the dead ends on them); heard(): FileStore.heard's
  // shape (the same object for the decision, as heardOf's cache expects of a store); nearby(run): {known, names} or null.
  spatial() { const s = this.db.spatial; if (!s) throw new Error(this.db.cellsPending ? `DbStore.spatial: not read (the cells sync still putting spatial_cells in: ${this.db.cellsPending})` : 'DbStore.spatial: not read for this decision (LINKS.spatial off at its start)'); return { ...s, farm: readFarmPlots(this.dir), exits: s.exits.map((e) => ({ ...e })) }; }
  heard() { const h = this.db.heard; if (h == null) throw new Error(this.db.talkPending ? `DbStore.heard: not read (the talk part still putting the chat file in: ${this.db.talkPending})` : 'DbStore.heard: not read for this decision (LINKS.heard off at its start)'); return h && (h.lines.length || h.extraCount) ? h : null; }   // nothing heard: null (as no world talk file)
  nearby(run) { return this.db.nearby?.get(run) ?? null; }
  touched(run) { return this.db.touched?.get(run) ?? []; }   // [{kind, d}]: the chests and ores seen while the attempt was open
  hasNearby() { return !!this.db.nearby; }   // read for this decision
  // (G4: the exit records' newest event times, the H8 window)
  exitTimes() { return this.db.spatial?.exits?.at || new Map(); }
  // exit key -> {t, run}: when the outcome shown was taken in (unix s) and the attempt it was in
  exitResults() { return this.db.spatial?.exits?.results || new Map(); }
  // the event's own fields (d) as the database has them, read from the file each time; null when not there or not readable
  raw(id) {
    const r = this.row(id);
    if (!r) return null;
    let db;
    try {
      db = new DatabaseSync(this.index.dir, { readOnly: true, timeout: 1000 });
      const e = db.prepare(`SELECT payload_json AS p FROM events WHERE member_id = ? AND source = 'exp' AND session_id = ? AND source_event_id = ?`).get(this.member, r.sess, id);
      return e ? JSON.parse(e.p) : null;
    } catch { return null; } finally { try { db?.close(); } catch { /* closed */ } }
  }
  // (G4: a cell's first time in the database, `${state}|cx,cy` -> unix s — the db_ahead window of the cells)
  cellTimes() { return this.db.spatial?.cellAt || new Map(); }
  // (G4, fix3-review 중요-1: `${kind}|${id}|x,y` -> {placed, opened, slots, first}: when the database's event set that field)
  changeTimes() { return this.db.spatial?.changeAt || new Map(); }
  // (G3 / G4, B13 R2: `${kind}|${id}|x,y` -> since when the database knows it gone)
  goneTimes() { return this.db.goneAt || new Map(); }
  zoneOf(r) { return this.index.zoneOf?.(r) ?? null; }
  exits() { throw new Error('DbStore.exits: the travel file is read by FileStore only'); }
  avoidZones() { throw new Error('DbStore.avoidZones: the avoid file is read by FileStore only'); }
}
