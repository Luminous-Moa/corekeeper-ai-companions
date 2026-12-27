import { HEARD_MATCH_S, LINKS, heardOrder, talkNames } from './memderive.mjs';
import { AIPLAYERS, FileStore, MemIndex } from './memstore.mjs';
import { isSideBundle } from './sidefacts.mjs';
import { readVitalsFacts, tileOf } from './vitalsfacts.mjs';

import path from 'node:path';
// The bridge's memory entry point. All decision consumers use the store-backed API.
export { AIPLAYERS, asStore, findGame, withMemoryStore } from './memstore.mjs';
export { linksFollow, orderLinker, planGoalKeys, talkNames } from './memderive.mjs';
export { B1_HEAD, SECTION, ago, atTime, nowMs, runLine, clockAbs, clockU1, clockRel } from './memrender.mjs';
export { fitRoom, freezeQueries, isSpatialOn, memoryIndex, queryGuide, runQueries, withQueryGuide } from './memquery.mjs';

let heardWarned = '';

// ctx.heard: {list (latest first), named: key -> rows} or null (no file, nothing heard, heard off). Each row: {h (the line),
// play (on this character's clock), toMe (a host line that named it, not in its record), notice}.
// Only lines spoken while this character was in the world (from store.heard()) are kept; own lines and host lines already
// in this character's record are omitted, and the rest are ordered and indexed by game names.
function heardOf(ctx) {
  if (!LINKS.heard) return null;
  const raw = ctx.store.heard();
  if (!raw) return null;
  const me = ctx.member, hit = heardCache.get(raw);
  if (hit && hit.play === ctx.play && hit.game === ctx.game) return hit.v;
  const rows = ctx.store.rows(), mine = rows.filter((r) => r.kind === 'chat' && r.role === 'host');
  // Match whole texts first via map, then file lines truncated at 2000 chars ("…(N자 생략)"), then older 300-char cuts.
  const byText = new Map();
  for (const r of mine) { if (!byText.has(r.text)) byText.set(r.text, []); byText.get(r.text).push(r.t); }
  const CUT = /…\(\d+자 생략\)$/;
  const sameLine = (h) => {
    if ((byText.get(h.text) || []).some((t) => Math.abs(t - h.t) <= HEARD_MATCH_S)) return true;
    const near = mine.filter((r) => Math.abs(r.t - h.t) <= HEARD_MATCH_S);
    if (!near.length) return false;
    if (CUT.test(h.text)) { const a = h.text.replace(CUT, ''); if (near.some((r) => r.text.startsWith(a))) return true; }
    return near.some((r) => { if (!/…(\(\d+자 생략\))?$/.test(r.text)) return false; const a = r.text.replace(/…(\(\d+자 생략\))?$/, ''); return a.length >= 20 && h.text.startsWith(a); });
  };
  // a row as the queries read it (heardRow's shape: a line the store gives was heard, so neither before nor away)
  const row = ({ h, n, play }, toMe) => ({ h, play, before: false, away: false, toMe, notice: h.notice, n });
  const list = [];
  for (const l of raw.lines) {
    const h = l.h;
    if (!h.host && !h.notice && h.fromId === me) continue;
    // a host line with a mention that named it (v2 mention; to_all with nobody in to: no member was in the world)
    const named = h.host && h.mention && (h.to.includes(me) || (h.toAll && !h.to.length));
    if (named && sameLine(h)) continue;
    list.push(row(l, named));
  }
  list.sort(heardOrder);
  // the game names in what was heard (talkNames, as the host's words): what the words named, never what it met
  const named = new Map();
  for (const x of list) {
    if (!x.h._named || x.h._named.game !== ctx.game) x.h._named = { game: ctx.game, keys: talkNames(ctx.game, x.h.text) };
    for (const k of x.h._named.keys) { if (!named.has(k)) named.set(k, []); named.get(k).push(x); }
  }
  // the game / command notices, placed only when asked for (latest first)
  let ex = null;
  const extra = () => ex || (ex = raw.extra().map((l) => row(l, false)).sort(heardOrder));
  // nothing heard (an empty file, only its own lines): null, as without the file — every result stays as before
  const v = list.length || raw.extraCount ? { list, named, extra } : null;
  heardCache.set(raw, { play: ctx.play, game: ctx.game, v });
  return v;
}

const heardCache = new WeakMap();

export function context({ root = AIPLAYERS, world, member, game, index, tile = null }, project = ctx => ctx) {
  return contextOf(FileStore.open({ root, world, member, game, index }), { world, member, game, tile }, project);
}

// One decision's context over a store (FileStore or DbStore). heard=false omits heard lines.
export function contextOf(store, { world, member, game, tile = null }, project = ctx => ctx, heard = true) {
  const { play, lastCond: cond } = store.meta();
  const { view, viewNote } = store.known();
  const ctx = project({ dir: store.dir, world, member, store, game, view, viewNote, play, cond, tile });
  if (!heard) { ctx.heard = null; return ctx; }
  // Heard read errors lose heard lines only and keep the decision context usable.
  try { ctx.heard = heardOf(ctx); } catch (e) { ctx.heard = null; const why = String(e?.message || e).slice(0, 200); if (heardWarned !== why) { heardWarned = why; console.error(`[memgraph] heard lines not read: ${why}`); } }
  return ctx;
}

// The join a character's record is in: its last session, and the last end of a session written (rows left out of recall too).
const JOIN_BOUNDARY_CACHE = new WeakMap();

export function extractJoinBoundary(store) {
  if (typeof store?.rows !== 'function') return { hasStore: false, joinSess: '', sessionEndId: null, allRows: [] };
  const allRows = store.rows() || [];
  const excludedRows = store.observationRows?.()?.excluded || (typeof store.filtered === 'function' ? store.filtered() : []);
  const lastRowId = allRows.length ? (allRows.at(-1)?.id ?? allRows.length) : 0;
  const lastExclId = Array.isArray(excludedRows) && excludedRows.length ? (excludedRows.at(-1)?.id ?? excludedRows.length) : 0;
  const lastSess = allRows.length ? String(allRows.at(-1)?.sess || '') : '';
  const cached = JOIN_BOUNDARY_CACHE.get(store);
  if (cached && cached.rowsLen === allRows.length && cached.lastRowId === lastRowId
    && cached.exclLen === (Array.isArray(excludedRows) ? excludedRows.length : 0)
    && cached.lastExclId === lastExclId && cached.joinSess === lastSess) {
    return { hasStore: true, joinSess: cached.joinSess, sessionEndId: cached.sessionEndId, allRows };
  }
  let sessionEndId = 0;
  for (let i = allRows.length - 1; i >= 0; i--) {
    const row = allRows[i];
    if (row?.kind === 'session_end' && Number.isInteger(row.id)) {
      if (row.id > sessionEndId) sessionEndId = row.id;
      break;
    }
  }
  if (Array.isArray(excludedRows)) {
    for (let i = excludedRows.length - 1; i >= 0; i--) {
      const row = excludedRows[i];
      if (row?.kind === 'session_end' && Number.isInteger(row.id)) {
        if (row.id > sessionEndId) sessionEndId = row.id;
        break;
      }
    }
  }
  JOIN_BOUNDARY_CACHE.set(store, {
    rowsLen: allRows.length,
    lastRowId,
    exclLen: Array.isArray(excludedRows) ? excludedRows.length : 0,
    lastExclId,
    joinSess: lastSess,
    sessionEndId,
  });
  return { hasStore: true, joinSess: lastSess, sessionEndId, allRows };
}

// How many people are in the world as the report says it: this character, its team, the host, and anyone else on the screen.
// null without a report.
function playersOf(report) {
  const w = report?.state?.world;
  if (!w) return null;
  const team = (w.team?.members || []).map((m) => m.name), others = (w.visible_players || []).filter((p) => p?.name && !team.includes(p.name) && p.name !== w.host?.name);
  return 1 + team.length + (w.host?.in_world ? 1 : 0) + others.length;
}
// the largest health of each boss as last seen: key -> {max, t}
function hpSeenOf(store) {
  const m = new Map();
  for (const r of store.rows({ kinds: ['boss_seen', 'boss_kill'] })) if (r.boss && r.max > 0 && !(m.get(r.boss)?.t > r.t)) m.set(r.boss, { max: r.max, t: r.t });
  return m;
}

// What the health lines of the game graph read: how many play, the boss health seen. (A copy: the view is shared between decisions.)
export function withHealth(ctx, players = null) {
  const hpSeen = hpSeenOf(ctx.store);
  if (ctx.view && (players || hpSeen.size)) ctx.view = { ...ctx.view, players, hpSeen };
  return ctx;
}

// Give each bridge instance its own incremental indexes. A changed join-end
// setting requires replaying the file under that setting.
// read (optional): memSqlRead {mode() 'off' | 'shadow' | 'on', compare(), logsDir, state}. Off uses FileStore directly;
// shadow/on delegates to memsql-read.mjs and returns a Promise resolving to the context with memSrc and memdbNote.
let sqlRead = null;
export function createMemoryOpener(viewForCall, project, read = null) {
  const indexes = new Map();
  const peerIndexes = new Map();
  function openMemory({ root = AIPLAYERS, world, member, game, tile, report, vitalsFacts = null, goalFacts = null, eventsFacts = null, obsFacts = null, side = null, recvAt, includeReportView = true, joinEnd = false, reportId }) {
    const mode = read ? read.mode() : 'off', t0 = mode === 'off' ? 0 : performance.now();
    const dir = path.join(root, world, member);
    let index = indexes.get(dir);
    if (!index || index.joinEnd !== joinEnd || index.game !== game) {
      index = new MemIndex(dir, game, { joinEnd });
      indexes.set(dir, index);
    }
    const S0 = isSideBundle(side) ? side : null;
    if (tile === undefined) tile = tileOf(S0 ? S0.vitals : readVitalsFacts(vitalsFacts));
    // view0 / widened: the view before the report widened it, and whether it did (scene-record.mjs keeps both)
    const widen = (c) => {
      c.view0 = c.view; c.widened = false;
      if (includeReportView && report && game && c.view && viewForCall) {
        try {
          c.view = S0 ? viewForCall(game, c.view, report, null, null, null, S0) : viewForCall(game, c.view, report, goalFacts, eventsFacts, obsFacts);
          c.widened = true;
        } catch { /* keep the file's last usable view */ }
      }
      return withHealth(c, playersOf(report));
    };
    // fileCut: the files' index of this decision (rows and last id), beside a database context (scene-record.mjs keeps it)
    const fileCut = (c) => { if (c) c.fileCut = { count: index.ev.length, lastId: index.ev.at(-1)?.id ?? null }; return c; };
    // When mode==='on' without compare, defer FileStore known/view/heard construction unless memsql-read falls back to files.
    if (mode === 'on' && !read.compare?.()) {
      const store = FileStore.open({ root, world, member, game, index }, { known: false });
      const lite = { dir: store.dir, world, member, store, game, play: store.state.play, tile };
      const fullFile = () => { FileStore.completeKnown(store.state, game); const c = contextOf(new FileStore(index, store.state), { world, member, game, tile }, project); c.recvAt = recvAt; return widen(c); };
      const filesMs = performance.now() - t0;
      return (sqlRead ??= import('./memsql-read.mjs')).then((m) => m.decide({ read, mode, fileCtx: lite, fullFile, root, world, member, game, tile, joinEnd, recvAt, reportId, project, widen, filesMs })).then(fileCut);
    }
    const ctx = context({ root, world, member, game, index, tile }, project);
    ctx.recvAt = recvAt;
    widen(ctx);
    if (mode === 'off') return ctx;
    const filesMs = performance.now() - t0;
    return (sqlRead ??= import('./memsql-read.mjs')).then((m) => m.decide({ read, mode, fileCtx: ctx, root, world, member, game, tile: ctx.tile, joinEnd, recvAt, reportId, project, widen, filesMs })).then(fileCut);
  }
  // Reads another member's events.jsonl in an isolated incremental index without touching own decision state or SQLite.
  openMemory.peerStore = function peerStore({ root = AIPLAYERS, world, member, game, joinEnd = false }) {
    const dir = path.join(root, world, member);
    let index = peerIndexes.get(dir);
    if (!index || index.joinEnd !== joinEnd || index.game !== game) {
      index = new MemIndex(dir, game, { joinEnd });
      peerIndexes.set(dir, index);
    }
    index.refresh();
    if (!index.ev.length) return null;
    return new FileStore(index, { dir, world, member });
  };
  return openMemory;
}
