// memsql-read.mjs — the read switch memSqlRead (기억 SQLite 단계 B8, 2026-11-24; design work/2026-11/2026-11-16-기억조회이전/
// design-v3.md 3.3, design-v2.md 5, design.md 4.4·5·6·7). memory.mjs's openMemory calls decide() for a decision while the
// switch is shadow or on; off, this module is never imported.
//
// One decision:
// 1. The files' context is made first, as off does (memory.mjs): the freshness check's F (the file's last event id), the
//    fallback, and the files' part a DbStore keeps (play, mem, bases).
// 2. (B11: the fallback `links` is gone — the LINKS sections come from the database too: DbStore spatial / heard / nearby,
//    work/2026-11/2026-11-24-B묶음6-LINKS-DB/design.md 2.7.)
// 3. The database is read once at the boundary S (memstore-db.mjs readDb) and checked (design v1 4.4, v2 5):
//    missing / open / not_memory_db / not_ready / schema (DbStore reads 5 only) / world / generation / no_member / read /
//    rebuild — from the read; then
//    pre_b1     the member's first event in the database is not a session_start (a database from before B1)
//    gap        a member's event id that is not the last + 1 (incomplete:gap@<id>). Excused (B1 review S4, design-v3 1.1
//               HEAD line, 묶음⑤ review 중요-1): a step of +2 onto a session_start whose missing id is, in the file, the
//               unknown end the Load wrote for the run it found open (the IfRunOpen skip, AIMemFeed.LoadClose), or the
//               join's session_end while the join-end switch is off (the file index leaves it aside too); any other
//               missing line is a hole — a lost session_end with the switch on too (the last-join hint reads it)
//    rejected   a batch of this member rejected since its attach (incomplete:rejected@<seq>; design v2 5, 3.1b)
//    stale      D (the database's last event id) < F: read again after each of WAIT_STEPS_MS (asynchronous); still behind:
//               stale:<F-D> (said "stopped" when the database's last commit is a minute old). No wait when the writer is
//               known stopped (that, or the last decision ended stale at the same D: a writer off for this play)
//    A range in logs/memsql-gap-accept covers a hole inside it (generation, member and kind exact; the range inclusive).
//    A hole (gap / rejected) is accepted, and the decision goes to the database, when the file logs/memsql-gap-accept has
//    its line: "<generation> <member> gap id <a>..<b>" or "<generation> <member> rejected seq <a>..<b>" (design v2 8 Q5;
//    a single number for a..a). The note gives the line to copy.
//    D > F (in the database only: the file lost a line, GoalEndLost) is not a failure: counted (file_lost).
//    A rejected world talk batch (kind utterance) since the attach touches the heard lines only: with LINKS.heard on (the
//    heard lines from the database, B11) it is a hole too (incomplete:rejected@<seq>, the same accept line); off, counted
//    (rejected_shared).
//    pre_line   (B11, LINKS.heard on) an utterance this member heard has no line_json (a row from before schema 5): the
//               heard lines cannot be the file's — the decision from the files, until the database starts again
// 4. shadow: the answer is the files' context; the database's is built and compared (G1 events, G2 knowledge, G3 the
//    remembered points: design v1 7.2, v2 4.5-4). on: the database's context when every check passed, else the files'.
//    on + logs/memsql-read.compare: on, and the same comparison (the other way round).
// 5. One line per decision in logs/memsql-read.jsonl; the console says a member's state when it changes (db, a fallback
//    and its reason); on, the reply carries memdb_note when the state changed (plan.mjs: "[기억] <name>: …", the mod shows it
//    as a chat notice of kind memsql, never read back as heard).
import fs from 'node:fs';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { LINKS, heardNearHold } from './memderive.mjs';
import { memDbPath } from './memdb.mjs';
import { DbStore, readDb } from './memstore-db.mjs';
import { contextOf, memoryIndex } from './memory.mjs';

export const WAIT_STEPS_MS = [25, 50, 100, 200, 250, 375];   // the freshness wait before each read again: short first, 1 s in all (design v1 4.4)
export const STOPPED_S = 60;                   // stale with the last commit older than this: said "stopped"
export const LAG_MAX_S = 5, LAG_MAX_N = 3;     // G1 / G2: a lag past 5 s or 3 decisions in a row is a mismatch (stale)
export const G3_FILE_AHEAD_S = 35;             // G3: memory.json saves every 30 s
export const ACCEPT_FILE = 'memsql-gap-accept', LOG_FILE = 'memsql-read.jsonl';

// the reasons in the chat note (Korean, the user reads them in the game)
const WHY_KO = {
  pre_line: '기억 DB에 스키마 5 전의 들은 말 기록이 있음 — DB를 지우고(-wal·-shm 함께) 새로 시작하면 DB로 답함',
  missing: '기억 DB 파일이 없음', open: '기억 DB를 열지 못함', not_memory_db: '기억 DB가 아님', not_ready: '기억 DB가 아직 준비되지 않음',
  schema: '기억 DB 판이 다름', world: '다른 월드의 기억 DB', generation: '기억 DB가 새로 시작됨(세대 바뀜)', no_member: '기억 DB에 이 멤버 기록이 아직 없음',
  pre_b1: '기억 DB가 접속 시작 기록이 없는 옛 판', gap: '기억 DB 기록에 빠진 곳이 있음', rejected: '기억 DB가 기록 묶음을 거부함',
  talk_pending: '기억 DB가 옛 대화를 아직 넣는 중', cells_pending: '기억 DB가 탐색한 지도를 아직 넣는 중', stale: '기억 DB가 뒤처짐', stopped: '기억 DB 기록이 멈춘 듯함', read: '기억 DB를 읽다 실패함', rebuild: '기억 DB 기록을 되살리지 못함',
};

let modeSaid = '';
let catalogId;   // the bridge's game graph as a memcatalog id (memcatalog.mjs packageOf), once

function memberState(read, world, member) {
  const k = `${world}/${member}`;
  if (!read.state.has(k)) read.state.set(k, { state: undefined, holes: new Map(), lagN: 0, g3AheadN: 0 });
  return read.state.get(k);
}

// logs/memsql-gap-accept: [{generation, member, kind, unit, a, b}]
export function readAccept(logsDir) {
  let text = '';
  try { text = fs.readFileSync(path.join(logsDir, ACCEPT_FILE), 'utf8'); } catch { return []; }
  const out = [];
  for (const l of text.split(/\r?\n/)) {
    const m = /^\s*(\S+)\s+(\S+)\s+(gap|rejected)\s+(id|seq)\s+(\d+)(?:\.\.(\d+))?\s*$/.exec(l);
    if (m) out.push({ generation: m[1], member: m[2], kind: m[3], unit: m[4], a: +m[5], b: m[6] != null ? +m[6] : +m[5] });
  }
  return out;
}
const accepted = (acc, generation, member, kind, a, b) => acc.some((x) => x.generation === generation && x.member === member && x.kind === kind && x.unit === (kind === 'gap' ? 'id' : 'seq') && x.a <= a && b <= x.b);
export const acceptLine = (generation, member, kind, a, b) => `${generation} ${member} ${kind} ${kind === 'gap' ? 'id' : 'seq'} ${a === b ? a : `${a}..${b}`}`;

// the file's event with this id (rows, or the join-end ones the index left out: held true)
function fileEvent(fileStore, id) {
  const ix = fileStore.index, r = ix.ev.find((x) => x.id === id);
  if (r) return { kind: r.kind, sess: r.sess, held: false };
  const e = (ix.held || []).find((x) => x.id === id);
  return e ? { kind: e.kind, sess: e.sess || '', held: true } : null;
}
// design v1 4.4 ①, narrowed (B1 review S4; 묶음⑤ review 중요-1, HEAD): +2 onto a session_start, the missing line
// - the Load's unknown end of the run it found open (a goal_end of the new session, written just before its session_start:
//   the IfRunOpen skip, by design), or
// - the join's session_end, only while the join-end switch is off (the file index left that line aside too: no row, no
//   query and no last-join hint reads it). With the switch on (the bridge's default) the line is a row the last-join hint
//   reads ("지난 접속에서 못 끝낸 호스트 지시"): its loss is a hole — that decision (the next join's first) goes to the files.
export function holeExcused(fileStore, h) {
  if (h.back || h.from !== h.to || h.next.kind !== 'session_start') return '';
  const f = fileEvent(fileStore, h.from);
  if (!f) return '';
  if (f.kind === 'session_end') return f.held ? 'session_end' : '';
  if (f.kind === 'goal_end' && f.sess === h.next.sess) return 'load_close';
  return '';
}
// the file's last event id (rows and the join-end ones)
export function fileLastId(fileStore) {
  const ix = fileStore.index;
  return Math.max(ix.ev.length ? ix.ev.at(-1).id : -Infinity, ix.held?.length ? ix.held.at(-1).id : -Infinity);
}

// The checks after a read: {why, at, detail, F, D, holes [{kind, a, b, excused|accepted}]} (why '' = passed)
// heard (B11): the decision reads the heard lines from the database (LINKS.heard): a rejected world talk batch is a hole of
// this member's too, and a heard row without its chat file line (pre_line) sends the decision to the files
function check(r, fileStore, acc, member, heard = false, spatial = false) {
  const chk = r.cache.index.chk, gen = r.boundary.generation, holes = [];
  const F = fileLastId(fileStore), D = chk.last ? chk.last.sid : -Infinity;
  let why = '', at = null, detail = '';
  if (chk.first.kind !== 'session_start') { why = 'pre_b1'; detail = `first ${chk.first.kind} id ${chk.first.sid}`; }
  for (const h of chk.holes) {
    const a = h.back ? h.next.sid : h.from, b = h.back ? h.prev.sid : h.to, x = { kind: 'gap', a, b, seq: h.next.seq };
    const ex = holeExcused(fileStore, h);
    if (ex) x.excused = ex; else if (accepted(acc, gen, member, 'gap', a, b)) x.accepted = true;
    holes.push(x);
    if (!why && !x.excused && !x.accepted) { why = 'gap'; at = a; detail = h.back ? `id ${h.next.sid} after ${h.prev.sid}` : `id ${a === b ? a : `${a}..${b}`}`; }
  }
  for (const j of r.rejected) {
    const x = { kind: 'rejected', a: j.seq, b: j.seq, batch: j.kind, reason: j.reason };
    if (accepted(acc, gen, member, 'rejected', j.seq, j.seq)) x.accepted = true;
    holes.push(x);
    if (!why && !x.accepted) { why = 'rejected'; at = j.seq; detail = `seq ${j.seq} (${j.kind})`; }
  }
  if (heard) for (const j of r.rejectedShared) {
    const x = { kind: 'rejected', a: j.seq, b: j.seq, batch: j.kind, shared: true };
    if (accepted(acc, gen, member, 'rejected', j.seq, j.seq)) x.accepted = true;
    holes.push(x);
    if (!why && !x.accepted) { why = 'rejected'; at = j.seq; detail = `seq ${j.seq} (${j.kind}, shared)`; }
  }
  if (!why && heard && r.preLine) { why = 'pre_line'; detail = `${r.preLine}`; }
  // chatinc: the talk part still putting the chat file's old lines in (in chunks): its heard lines are only the first part
  if (!why && heard && r.talkPending) { why = 'talk_pending'; detail = `${r.talkPending} bytes`; }
  // cells_sync: chunked spatial_cells attach sync still running (done:false): wait for final chunk before answering spatial queries from DB
  if (!why && spatial && r.cellsPending) { why = 'cells_pending'; detail = `${r.cellsPending} cells`; }
  if (!why && D < F) { why = 'stale'; detail = `${F - D}`; }
  return { why, at, detail, F, D, holes };
}

// B13 live G1: an index that differs by its heard lines alone (g1 index_heard) is H6 when G4 found its one-side heard lines
// to be H6 (the member's hold / on / off windows) or newer in the files (heard_ahead, as G4 counts them), with no heard
// mismatch; else a mismatch (G4 found no one-side line, or a mismatch of its own there)
export function g1Heard(a, b) {
  if (!a?.index_heard) return a;
  // (fix-review 사소-2: kinds gets H6 only — the live tally counts any other kind name as outside the list; the files' newer
  // lines alone are a direction, as G4's file_ahead: index_heard_ahead)
  // (fix-review 사소-4: this leans on the index's heard row counting the same heard().lines G4 compares line by line)
  if ((b?.kinds?.H6 || b?.heard_ahead) && !b.heard_mismatch) { if (b.kinds?.H6) a.kinds = { ...(a.kinds || {}), H6: 1 }; else a.index_heard_ahead = true; }
  else { a.mismatch = (a.mismatch || 0) + 1; a.first ??= 'memory_index (heard lines)'; }
  return a;
}

// G1 (design v1 7.2, events): the files' and the database's rows aligned on (sess, id). window: file rows before the
// database's first (the database began at the attach, v1 D1); common: both have them, compared whole; lag: the file's
// newer rows; file_lost: the database's rows the file lacks at its end. With nothing outside the common part the indexes
// themselves (keys, runs, the host's name, the latest play and condition) and the memory_index (LINKS off) are compared.
function g1(fileCtx, dbCtx, r) {
  const F = fileCtx.store.index.ev, D = dbCtx.store.index.ev, key = (r) => `${r.sess}|${r.id}`;
  const out = { window: 0, common: 0, lag: 0, file_lost: 0, mismatch: 0 };
  if (!D.length) { out.lag = F.length; return out; }
  const pos = new Map(F.map((r, i) => [key(r), i]));
  let j = pos.get(key(D[0]));
  if (j === undefined) { out.mismatch++; out.first = `database first row ${key(D[0])} not in the file`; return out; }
  out.window = j;
  let i = 0;
  for (; i < D.length && j < F.length; i++, j++) {
    if (key(D[i]) !== key(F[j])) { out.mismatch++; out.first ??= `order: file ${key(F[j])} / database ${key(D[i])}`; break; }
    if (JSON.stringify(D[i]) !== JSON.stringify(F[j])) { out.mismatch++; out.first ??= `row ${key(F[j])} differs`; }
    out.common++;
  }
  out.lag = F.length - j; out.file_lost = D.length - i;
  if (out.lag) { const t = F[j].t, now = Math.max(...F.slice(j).map((r) => r.t || 0)); out.lag_s = t > 0 ? Math.max(0, now - t) : 0; }
  if (!out.window && !out.lag && !out.file_lost && !out.mismatch) {
    const a = fileCtx.store.index, b = dbCtx.store.index;
    const maps = (x) => JSON.stringify(['byEnt', 'byNamed', 'bySelfNamed', 'byPlanKey', 'byRun', 'byKey'].map((m) => [...x[m]].map(([k, v]) => [k, v.length])));
    const rest = (x) => JSON.stringify([[...x.runs.values()], x.hostName(), x.maxPlay, x.lastCond]);
    if (maps(a) !== maps(b)) { out.mismatch++; out.first ??= 'index keys'; }
    if (rest(a) !== rest(b)) { out.mismatch++; out.first ??= 'runs / host / play / condition'; }
    {
      // the database's events with the files' view, known, play, mem and bases (v1 7.2 G1); B11: always (the index's heard
      // row comes from the database too)
      const s = new DbStore(r, { ...fileCtx.store.state });
      s.state.play = fileCtx.store.state.play; s.known = () => fileCtx.store.known(); s.memPoints = () => fileCtx.store.memPoints();
      const both = { ...dbCtx, store: s, view: fileCtx.view, viewNote: fileCtx.viewNote, play: fileCtx.play };
      // B13 live G1: the index's heard row counts the heard lines — a line on one side only (G4's H6, or its mismatch) changes
      // it. With the files' heard lines in its place an index the same again differs by those lines alone: index_heard, which
      // compare() leaves to G4's verdict on them (g1Heard); any other difference is a mismatch here
      const fi = memoryIndex(fileCtx);
      if (fi !== memoryIndex(both)) {
        if (fi === memoryIndex({ ...both, heard: fileCtx.heard })) out.index_heard = true;
        else { out.mismatch++; out.first ??= 'memory_index'; }
      }
      out.index = true;
    }
  }
  return out;
}

// G2 (design v1 7.2 G2, v2 4.5-4 / re-check new 2): the kinds known. A kind in the file only: older than the database's
// first event (window, v1 D1) or newer than its last commit (lag), else a mismatch. In the database only: newer than the
// newest time inside known.json (db_ahead: the file is saved every 30 s, v1 D2), else a mismatch. Tiles and drops: sets.
export function g2(fileStore, dbStore, r) {
  const f = fileStore.known(), d = dbStore.known(), out = { window: 0, lag: 0, db_ahead: 0, mismatch: 0 };
  if (!f?.seen || !d?.seen) return { skip: !f?.seen ? 'no known.json' : 'no grants' };
  const first = dbStore.index.ev[0]?.t || 0, last = r.lastCommitUtc || 0;
  const parts = ['seen', 'held', 'fought', 'patterns', 'variants'];
  let M = 0;
  for (const part of parts) {
    const m = f[part];
    if (m) for (const t of m.values()) if (t > M) M = t;
  }
  const empty = new Map();
  for (const part of parts) {
    const fm = f[part] || empty, dm = d[part] || empty;
    for (const [id, t] of fm) if (!dm.has(id)) { if (t && t < first) out.window++; else if (!t || t >= last) out.lag++; else { out.mismatch++; out.first ??= `${part} ${id} in the file only`; } }
    for (const [id, t] of dm) if (!fm.has(id)) { if (t > M) out.db_ahead++; else { out.mismatch++; out.first ??= `${part} ${id} in the database only`; } }
  }
  const set = (a) => JSON.stringify([...new Set((a || []).map(String))].sort());
  out.tiles = set(f.input?.tiles) === set(d.input?.tiles); out.drops = set((f.input?.dropSrc || []).map((s, i) => `${s}:${f.input.dropItem[i]}`)) === set((d.input?.dropSrc || []).map((s, i) => `${s}:${d.input.dropItem[i]}`));
  return out;
}

// B13 재실기 R2 (HEAD 2026-11-24): when the database knows gone a thing the files still have (a station / chest absence, an ore /
// water / farm mark gone; by its kind's number too, fix2-review 사소-4) — else null
const goneTime = (gone, kind, id, xy) => gone?.get(`${kind}|${id ?? ''}|${xy}`) ?? gone?.get(`${kind}||${xy}`) ?? null;
// B13 재실기 R2 (HEAD 2026-11-24): "the database knows first" (H8 exits, db_ahead cells and gone things) is judged by the file's
// own last save (its mtime, taken before its read: FileStore.savedAt) — a database event at or after that save less
// SAVE_SLACK_S (the record writer's queue: the snapshot is made before the file is written) is one the file cannot have yet;
// an event before the save that still differs is a mismatch. No fixed window (the travel file is saved only while a travel skill
// runs, memory.json only when dirty).
export const SAVE_SLACK_S = 3, AGES_KEPT = 50;
const after = (t, saved) => t + SAVE_SLACK_S > saved;
const savedOf = (store, name) => (typeof store?.savedAt === 'function' ? Number(store.savedAt(name)) || 0 : 0);
// fix2-review 중요-1 (HEAD 2026-11-24): the judge of one comparison part. out.saved: the files' last saves as read (unix s); every
// event let through as db_ahead / H8 leaves its age (now - event: out.ahead_ages, the first AGES_KEPT; ahead_n all of them). A
// file that does not exist (saved 0) lets nothing through: file_missing. final (the shadow after the game ended: no file is
// saved any more): an event after the save is one the file never got: file_never_saved — its own count, never an allowed kind
// nor db_ahead (the live verdict is HEAD's). judge(t, 'mem' | 'travel', what): true db_ahead / H8, 'counted' counted here,
// false not ahead (the caller's mismatch)
function aheadJudge(out, saved, { final = false, nowSec = Date.now() / 1000 } = {}) {
  out.saved = { mem: saved.mem ? +saved.mem.toFixed(1) : 0, travel: saved.travel ? +saved.travel.toFixed(1) : 0 };
  return (t, file, what) => {
    if (t == null) return false;
    if (t > nowSec + SAVE_SLACK_S) { out.future = (out.future || 0) + 1; return false; }   // fix3-review 사소-1: a clock / unit error — a mismatch
    const sv = saved[file];
    if (!(sv > 0)) { out.file_missing = (out.file_missing || 0) + 1; out.first_missing ??= what; return 'counted'; }
    if (!after(t, sv)) return false;
    if (final) { out.file_never_saved = (out.file_never_saved || 0) + 1; out.first_never_saved ??= what; return 'counted'; }
    out.ahead_n = (out.ahead_n || 0) + 1;
    if ((out.ahead_ages ??= []).length < AGES_KEPT) out.ahead_ages.push(Math.max(0, Math.round(nowSec - t)));
    return true;
  };
}

// G3 (design v2 4.5-4): memory.json's points (stations, pots, chests, ores) against the database's current ones. Only the
// items seen at least 1 s before the newest time inside memory.json (M) are compared on both sides; newer differences are
// counted by direction — db_ahead (normal: memory.json is saved every 30 s), file_ahead (the database behind) — and an item
// the game forgot but the attach snapshot keeps is db_ahead(snapshot) (W12; never a mismatch).
export function g3(fileStore, r, opts = {}) {
  const memSaved = savedOf(fileStore, 'memory.json');
  const m = fileStore.mem();
  if (!m) return { skip: 'no memory.json' };
  const file = new Map();
  const add = (kind, ids, xy, seen) => { for (let i = 0; i < (ids || []).length; i++) if (Array.isArray(xy) && Number.isFinite(+xy[2 * i + 1])) { const k = `${kind}|${+ids[i]}|${+xy[2 * i]},${+xy[2 * i + 1]}`; file.set(k, Math.max(file.get(k) || 0, +(seen || [])[i] || 0)); } };
  add('station', m.stationId, m.stationXY, m.stationSeen); add('station', m.potId, m.potXY, m.potSeen);
  add('chest', m.chestId, m.chestXY, m.chestSeen); add('ore', m.oreId, m.oreXY, m.oreSeen);
  let M = 0; for (const t of file.values()) if (t > M) M = t;
  const db = r.pointTimes, out = { compared: 0, file_ahead: 0, db_ahead: 0, db_ahead_snapshot: 0, mismatch: 0 };
  const judge = aheadJudge(out, { mem: memSaved }, opts);
  for (const [k, t] of file) {
    const x = db.get(k);
    if (x) { if (t < M - 1) out.compared++; continue; }
    const [gk, gid] = k.split('|'), j = judge(goneTime(r.goneAt, gk, gid, k.slice(k.lastIndexOf('|') + 1)), 'mem', k);
    if (j === true) { out.db_ahead++; out.db_ahead_gone = (out.db_ahead_gone || 0) + 1; continue; }
    if (j === 'counted') continue;
    if (t < M - 1) { out.mismatch++; out.first ??= `${k} in memory.json only`; } else out.file_ahead++;
  }
  for (const [k, x] of db) if (!file.has(k)) { if (x.snapshot) out.db_ahead_snapshot++; else if ((x.t || 0) < M - 1) { out.mismatch++; out.first ??= `${k} in the database only`; } else out.db_ahead++; }
  out.file_ahead_s = out.file_ahead ? Math.max(0, Math.floor(Date.now() / 1000) - M) : 0;
  return out;
}

// G4 (B11 design 2.7): spatial() and heard() of the two stores part by part. An item seen at least 1 s before the newest time
// inside memory.json (M; the chat file's newest line for heard) is compared on both sides; a newer one is counted by direction
// (db_ahead / file_ahead), as G3. Allowed differences are counted by kind, never a mismatch: H1 (unconfirmed contents), H5 /
// H7 (only the last-seen time differs), H6 (a heard line on one side only). Anything else is a mismatch.
// H8 (B11 review 중요-2, HEAD 2026-11-24): the exits — the database knows a take / result at once, travel-memory.json is saved
// only while a travel skill runs: an exit whose newest event is after the file's last save (SAVE_SLACK_S; B13 재실기 R2, HEAD) is
// H8; any other exit difference is a mismatch.
// H6 (review 중요-1; B13 fix: a hold's two edges only): a heard line on one side only is H6 only inside the member's own hold
// edges / on / off windows (memderive heardNearHold with its time line, the chat file's command notices); elsewhere a mismatch.
const GONE_KIND = { stations: 'station', chests: 'chest', ores: 'ore', water: 'water' };
// fix3-review 중요-1 (HEAD 2026-11-25): the time of the database event that made a both-sides difference — only the fields an
// event of their own sets: a chest's items / opened (its contents look: opened, newer than the file's), slots / free (only when
// its contents look gave them; slots of another look — the snapshot's — have no change time), placed (the newest placing event) for chests and stations, a find's first / w / h (its first look after an
// absence: first, newer than the file's; w / h the first look of that size since then — B13 네 번째 실기). Every differing field needs its time; the earliest of them is judged (all after the
// save). Any other field, a field of no known time, or a newer seen alone: null — a mismatch
const CHANGE_FIELDS = { chests: { items: 'opened', opened: 'opened', slots: 'slots', free: 'slots', placed: 'placed' }, stations: { placed: 'placed' }, finds: { first: 'first', w: 'size', h: 'size' } };
function changeTime(k, p, q, at) {
  const fields = CHANGE_FIELDS[k];
  if (!fields || !at) return null;
  let t = Infinity;
  for (const f of new Set([...Object.keys(p), ...Object.keys(q)])) {
    if (f === 'seen' || f === 't' || JSON.stringify(p[f]) === JSON.stringify(q[f])) continue;
    const src = fields[f], v = src ? at[src] : null;
    if (v == null || !(v > 0)) return null;
    if ((src === 'opened' || src === 'first') && !(v > (+p[src] || 0))) return null;   // the database's look newer than the file's
    if (src === 'slots' && !(v > (+p.opened || 0))) return null;   // (fix4 검수 사소: slots of an opening — that opening newer than the file's opened)
    t = Math.min(t, v);
  }
  return Number.isFinite(t) ? t : null;
}
const MEM_PARTS = new Set(['stations', 'ores', 'chests', 'water', 'finds', 'noDamage']);   // memory.json's (the db_ahead_changed rule)
const G4_PARTS = ['stations', 'ores', 'chests', 'water', 'exits', 'avoid', 'finds', 'noDamage'];   // farm: the world's farm-plots.json, read the same by both stores
export function g4(fileStore, dbStore, nowSec = Date.now() / 1000, opts = {}) {
  const out = { compared: 0, db_ahead: 0, file_ahead: 0, kinds: {}, mismatch: 0 };
  const add = (k) => { out.kinds[k] = (out.kinds[k] || 0) + 1; };
  // the files' save times first, then their contents (fix2-review 사소-1: a save between the two makes a file look older, never newer)
  const travelSaved = savedOf(fileStore, 'travel-memory.json'), memSaved = savedOf(fileStore, 'memory.json');
  let a, b;
  try { a = fileStore.spatial(); b = dbStore.spatial(); } catch (e) { return { skip: String(e.message || e).slice(0, 120) }; }
  const exitAt = dbStore.exitTimes?.() || new Map();
  const judge = aheadJudge(out, { mem: memSaved, travel: travelSaved }, { ...opts, nowSec });
  // H8 (B13 재실기 R2, HEAD): the exit's newest event is after travel-memory.json's last save (not a fixed 15 s: the file is saved
  // only while a travel skill runs — grok's aborted exit 77 s with no save)
  // fix2-review 사소-5: and the database's record the newer one (more visits or a later seq) when both have the exit
  const h8 = (q, p) => (q && exitAt.has(q.key) && (!p || q.seq > p.seq || q.visits > p.visits) ? judge(exitAt.get(q.key), 'travel', `exits ${q.key}`) : false);
  const T = (p) => p.seen ?? p.t ?? p.seq ?? 0;
  const gone = dbStore.goneTimes?.() || new Map(), changeAt = dbStore.changeTimes?.() || new Map();
  let M = 0; for (const k of G4_PARTS) for (const p of a[k] || []) if (k !== 'exits' && k !== 'avoid' && T(p) > M) M = T(p);
  for (const k of G4_PARTS) {
    const id = (p) => (k === 'exits' ? p.key : k === 'avoid' ? `${p.x},${p.y}` : `${p.kind || ''}|${p.id ?? ''}|${p.x},${p.y}`);
    const fa = new Map((a[k] || []).map((p) => [id(p), p])), fb = new Map((b[k] || []).map((p) => [id(p), p]));
    const ahead = (p) => k !== 'exits' && k !== 'avoid' && T(p) >= M - 1;
    for (const [key, p] of fa) {
      const q = fb.get(key);
      if (!q) {
        const j = GONE_KIND[k] ? judge(goneTime(gone, GONE_KIND[k], p.id, `${p.x},${p.y}`), 'mem', `${k} ${key}`) : false;
        if (j === true) { out.db_ahead++; out.db_ahead_gone = (out.db_ahead_gone || 0) + 1; } else if (j !== 'counted') { if (ahead(p)) out.file_ahead++; else { out.mismatch++; out.first ??= `${k} ${key} in the files only`; } }
        continue;
      }
      if (k === 'exits' && JSON.stringify(p) !== JSON.stringify(q)) { const j = h8(q, p); if (j === true) { add('H8'); continue; } if (j === 'counted') continue; }
      const { i, ...x } = p, { unconfirmed, ...y } = q;
      if (JSON.stringify(x) === JSON.stringify(y)) { out.compared++; if (unconfirmed) add('H1'); continue; }
      const nt = (o) => JSON.stringify({ ...o, seen: 0, t: 0 });
      if (nt(x) === nt(y)) { add(k === 'water' ? 'H5' : 'H7'); continue; }
      // B13 세 번째 실기 (HEAD 2026-11-25): a thing both have but changed in the database after memory.json's last save (a chest
      // opened: its contents; a station placed …) — the database's newest look newer than the file's, and after the save — is
      // db_ahead (db_ahead_changed), by the same file-save rule (aheadJudge: its age kept, file_missing, after the game
      // file_never_saved); else a mismatch. memory.json's parts only (the exits are H8, the avoid zones avoid-zones.json's)
      if (MEM_PARTS.has(k)) {
        const t = changeTime(k, x, y, changeAt.get(`${y.kind}|${y.id}|${y.x},${y.y}`));
        const j = t == null ? false : judge(t, 'mem', `${k} ${key}`);
        if (j === true) { out.db_ahead++; out.db_ahead_changed = (out.db_ahead_changed || 0) + 1; continue; }
        if (j === 'counted') continue;
      }
      out.mismatch++; out.first ??= `${k} ${key} differs`;
    }
    for (const [key, q] of fb) if (!fa.has(key)) { if (ahead(q)) { out.db_ahead++; continue; } const j = k === 'exits' ? h8(q, null) : false; if (j === true) add('H8'); else if (j !== 'counted') { out.mismatch++; out.first ??= `${k} ${key} in the database only`; } }
  }
  // Observed tiles (1x1 seen): travel-memory.json is saved every 10 s / move end, while the database gets new tiles on observe.
  const cellAt = dbStore.cellTimes?.() || new Map();
  {
    const fa = a.seen || new Set(), fb = b.seen || new Set();
    const old = [];
    for (const c of fb) if (!fa.has(c)) { const j = judge(cellAt.get(`seen|${c}`) ?? null, 'travel', `cells seen ${c}`); if (j === true) out.db_ahead++; else if (j !== 'counted') old.push(c); }
    if (old.length) { out.mismatch++; out.first ??= `cells seen ${old[0]} in the database only before travel-memory.json's save (${old.length})`; }
    const only = [...fa].filter((c) => !fb.has(c));
    if (only.length) { out.mismatch++; out.first ??= `cells seen ${only[0]} in the files only (${only.length})`; }
  }
  if (!!a.findsKept !== !!b.findsKept) { out.mismatch++; out.first ??= 'findsKept'; }
  let ha, hb;
  try { ha = fileStore.heard(); hb = dbStore.heard(); } catch { out.heard = "not read"; return out; }   // (LINKS.heard off: not read)
  const lines = (h) => new Map((h?.lines || []).map((l) => [l.h.id, l]));
  const la = lines(ha), lb = lines(hb), lastT = Math.max(ha?.lastT || 0, 0);
  const notices = ha?.notices?.() || [];
  const hm = () => { out.mismatch++; out.heard_mismatch = (out.heard_mismatch || 0) + 1; };   // (B13: g1Heard reads heard_mismatch / heard_ahead)
  const oneSide = (h, where) => { if (heardNearHold(notices, fileStore.member, h.t, fileStore)) add('H6'); else { hm(); out.first ??= `heard ${h.id} in the ${where} only`; } };
  for (const [k, l] of la) { const m = lb.get(k); if (!m) { if (l.h.t >= lastT - 1) { out.file_ahead++; out.heard_ahead = (out.heard_ahead || 0) + 1; } else oneSide(l.h, 'files'); continue; } if (JSON.stringify({ ...l.h, _named: 0 }) !== JSON.stringify({ ...m.h, _named: 0 }) || l.play !== m.play) { hm(); out.first ??= `heard ${k} differs`; } else out.compared++; }
  for (const [k, m] of lb) if (!la.has(k)) oneSide(m.h, 'database');
  return out;
}

function compare(fileCtx, dbCtx, r, st) {
  const t0 = performance.now();
  // fix2-review 중요-1: read.final — the shadow after the game ended (final-shadow): what the files never got is file_never_saved
  const final = !!st.final;
  const out = { g1: g1(fileCtx, dbCtx, r), g2: g2(fileCtx.store, dbCtx.store, r), g3: g3(fileCtx.store, r, { final }), g4: g4(fileCtx.store, dbCtx.store, Date.now() / 1000, { final }) };
  for (const k of ['file_missing', 'file_never_saved']) { const n = (out.g3[k] || 0) + (out.g4[k] || 0); if (n) out[k] = n; }
  if (final) out.final = true;
  g1Heard(out.g1, out.g4);
  // a lag past LAG_MAX_S or LAG_MAX_N decisions in a row: mismatch (stale) — a stopped writer never hides as a lag
  st.lagN = out.g1.lag ? st.lagN + 1 : 0;
  if (out.g1.lag && (st.lagN > LAG_MAX_N || (out.g1.lag_s || 0) > LAG_MAX_S)) out.g1.mismatch_stale = true;
  st.g3AheadN = out.g3.file_ahead ? st.g3AheadN + 1 : 0;
  if (out.g3.file_ahead && (st.g3AheadN >= LAG_MAX_N || out.g3.file_ahead_s > G3_FILE_AHEAD_S)) out.g3.mismatch_stale = true;
  out.mismatch = (out.g1.mismatch || 0) + (out.g2.mismatch || 0) + (out.g3.mismatch || 0) + (out.g4.mismatch || 0) + (out.g1.mismatch_stale ? 1 : 0) + (out.g3.mismatch_stale ? 1 : 0);
  out.ms = +(performance.now() - t0).toFixed(2);
  return out;
}

// 사용자 결정 2026-11-26 (memnote; review-chatinc-2's quiet first-start states taken back): every state that sends a decision to
// the files — no file yet, no row of the member yet, not ready, the old talk still going in, as much as gap, rejected, stale,
// schema, … — is said in the game's chat at once when it changes (and in the logs), and so is the way back to db after it
// the chat note never carries a file's whole path (사소-1): the database file named by its name
export const noPath = (s) => String(s).replace(/(?:[A-Za-z]:)?[\\/][^:()"\n]*?(memory\.sqlite(?:-wal|-shm)?)/g, '$1');
// missing: its detail is the file's whole path — the name only, whatever the folders hold (parentheses, colons: review memnote 사소-1)
export const noteDetail = (why, detail) => !detail ? detail : why === 'missing' ? String(detail).split(/[\\/]/).pop() : noPath(detail);
function note(why, detail, accept) {
  const ko = WHY_KO[why] || why;
  detail = noteDetail(why, detail);
  return `기억 DB를 못 읽어 파일 기억으로 답함(${ko}${detail ? `: ${detail}` : ''})${accept ? ` — 이 구멍을 받아들이려면 logs\\${ACCEPT_FILE}에 한 줄: ${accept}` : ''}`;
}

// fullFile (기억DB 빠르게, memory.mjs openMemory: on without compare): fileCtx is then the files' index and state only (store,
// tile); fullFile() makes the files' whole context on that same state — for a decision the files answer (a fallback) or compare
export async function decide({ read, mode, fileCtx, fullFile = null, root, world, member, game, tile, joinEnd, recvAt, reportId, project, widen, filesMs }) {
  const st = memberState(read, world, member), logsDir = read.logsDir;
  const line = { ts: new Date().toISOString(), world, member, report_id: reportId, mode, src: 'files' };
  const ms = { files_ctx: +(filesMs || 0).toFixed(2) };
  let whole = fullFile ? null : fileCtx;
  const files = () => { if (!whole) { const t = performance.now(); whole = fullFile(); ms.files_full = +(performance.now() - t).toFixed(2); } return whole; };
  let ctx = null, why = '', detail = '', at = null, r = null, chk = null, waited = 0, dbCtx = null, cmp = null;
  if (modeSaid !== mode) { modeSaid = mode; console.log(`ai-bridge: memory sqlite read ${mode}${read.compare?.() ? ' + compare' : ''}`); }
  try {
    {
      const file = memDbPath(root, world), acc = readAccept(logsDir), heardOn = !!LINKS.heard, spatialOn = !!LINKS.spatial;
      const t0 = performance.now();
      // B11 review 사소-5: the LINKS sources this decision reads, and none once its checks send it to the files
      const links = { spatial: spatialOn, heard: heardOn, nearby: !!(spatialOn || LINKS.text || heardOn) };
      const gate = (x) => !check(x, fileCtx.store, acc, member, heardOn, spatialOn).why;
      r = readDb({ file, world, member, game, joinEnd, links, gate });
      ms.db_first = +(performance.now() - t0).toFixed(2);   // the first read as a whole (db_open / db_build / db_links: parts of the last one)
      if (r.ok) {
        chk = check(r, fileCtx.store, acc, member, heardOn, spatialOn);
        // review 사소-2: no wait when the writer has stopped — its last commit older than STOPPED_S, or the last decision ended
        // stale at the same D (a writer off for this play: queue full, gave up) — the files at once
        const stopped = chk.why === 'stale' && ((r.lastCommitUtc && recvAt / 1000 - r.lastCommitUtc > STOPPED_S) || st.staleD === chk.D);
        const tw = performance.now();
        for (const step of stopped ? [] : WAIT_STEPS_MS) {
          if (chk.why !== 'stale') break;
          await sleep(step); waited += step;
          const again = readDb({ file, world, member, game, joinEnd, links, gate });
          if (!again.ok) { r = again; chk = null; break; }
          r = again; chk = check(r, fileCtx.store, acc, member, heardOn, spatialOn);
        }
        if (waited) ms.db_wait = +(performance.now() - tw).toFixed(2);   // the waits as they took, with their reads
      }
      st.staleD = r.ok && chk?.why === 'stale' ? chk.D : undefined;
      ms.db = +(performance.now() - t0).toFixed(2);
      if (r.ms) Object.assign(ms, r.ms);
      if (!r.ok) { why = r.why; detail = r.detail || ''; }
      else {
        why = chk.why; detail = chk.detail; at = chk.at;
        if (why === 'stale' && r.lastCommitUtc && recvAt / 1000 - r.lastCommitUtc > STOPPED_S) { detail = `${chk.detail}개, 마지막 기록 ${Math.round((recvAt / 1000 - r.lastCommitUtc) / 60)}분 전`; line.stopped = true; }
        else if (why === 'stale') detail = `${chk.detail}개`;
        // the database's context (with the files' state of this decision: play from exp_state, mem, bases)
        const tb = performance.now();
        const store = new DbStore(r, fileCtx.store.state);
        dbCtx = widen(contextOf(store, { world, member, game, tile }, project, !r.talkPending));   // B11: the heard lines from the database (chatinc: none while talk_pending — not read)
        dbCtx.recvAt = recvAt;
        ms.db_ctx = +(performance.now() - tb).toFixed(2);
        if (!why && (mode === 'shadow' || read.compare?.())) { st.final = typeof read.final === 'function' ? !!read.final() : !!read.final; cmp = compare(files(), dbCtx, r, st); ms.compare = cmp.ms; }
        // (d): the database's context says when its records start (the member's first committed batch): the result head and
        // "no record" lines say "<date>부터" (memrender sinceNote) — on the on path only (shadow and compare read the plain one)
        if (!why && mode === 'on') { ctx = dbCtx; line.src = 'db'; if (r.since) ctx.dbSince = r.since; }
      }
    }
  } catch (e) {
    why = 'read'; detail = String(e?.message || e).slice(0, 200); ctx = null; line.src = 'files';
  }
  ctx ??= files();
  // the log line (design v1 7.1)
  if (why) line.fallback = why + (at != null ? `@${at}` : '');
  if (r?.boundary) line.boundary = { generation: r.boundary.generation, committed: r.boundary.committed, schema: r.boundary.schema, active_catalog: r.boundary.activeCatalog ?? undefined };
  if (r?.ok) {
    const ix = r.cache.index;
    line.checks = { F: Number.isFinite(chk?.F) ? chk.F : null, D: Number.isFinite(chk?.D) ? chk.D : null, waited_ms: waited, holes: chk?.holes.length ? chk.holes : undefined };
    line.n = { files_ev: fileCtx.store.index.ev.length, db_ev: ix.ev.length, new_ev: r.newEvents, grants: r.cache.grants.n, unmapped: r.cache.grants.unmapped.size, file_lost: chk && chk.D > chk.F ? chk.D - chk.F : 0,
      rel_diff: ix.relDiff, rejected_shared: r.rejectedShared.length, pre_line: r.preLine || 0, rebuilds: ix.rebuilds };
    if (ix.relDiff) line.rel_diffs = ix.relDiffs.slice(0, 3);
    if (r.boundary.activeCatalog) line.catalog_match = r.boundary.activeCatalog === (catalogId ??= await catalogOf(game));
  }
  if (why && detail) line.detail = detail;
  line.ms = ms;
  if (cmp) line.cmp = cmp;
  // a hole found the first time: its range and when, once (design v2 5 re-check new 1)
  for (const h of chk?.holes || []) {
    const k = `${r.boundary.generation}|${h.kind}|${h.a}..${h.b}`;
    if (!st.holes.has(k)) { st.holes.set(k, line.ts); (line.new_holes ??= []).push({ ...h, accept: acceptLine(r.boundary.generation, member, h.kind, h.a, h.b) }); }
  }
  try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify(line) + '\n'); } catch { /* the log never stops a decision */ }
  // the state: console on a change (every mode), the chat note on a change (on only)
  const src = line.src === 'db' ? 'db' : mode === 'on' ? `file:${why || 'shadow'}` : 'file';
  const stateNow = mode === 'shadow' ? (why ? `checks:${why}` : 'checks ok') : src;
  if (st.mode !== mode) { st.mode = mode; st.state = undefined; }   // another mode: its first state is said only when not the usual one
  ctx.memSrc = src;
  if (stateNow !== st.state) {
    const before = st.state;
    st.state = stateNow;
    if (before !== undefined || stateNow !== 'db' && stateNow !== 'checks ok') console.log(`memory sqlite: ${world.slice(0, 8)}/${member} ${mode === 'shadow' ? `shadow ${stateNow}` : src === 'db' ? 'back to db' : `files fallback (${why}${detail ? `: ${detail}` : ''})`}`);
    if (mode === 'on' && (before !== undefined || src !== 'db')) {
      const hole = chk?.holes.find((h) => !h.excused && !h.accepted && h.kind === why);
      // every fallback is told in the chat (사용자 결정 2026-11-26); "돌아옴" after a fallback the chat was told of (st.chatFallback)
      if (src === 'db') { if (st.chatFallback) { ctx.memdbNote = '기억 DB 읽기 돌아옴'; st.chatFallback = false; } }
      else { ctx.memdbNote = note(why === 'stale' && line.stopped ? 'stopped' : why, detail, hole ? acceptLine(r.boundary.generation, member, hole.kind, hole.a, hole.b) : ''); st.chatFallback = true; }
    }
  }
  // review 사소-3: a note whose reply did not reach the mod (plan.mjs: the connection was closed — the mod gave up waiting)
  // rides on the next decision of this member once, unless a newer note took its place
  if (mode === 'on' && !ctx.memdbNote && st.owed) ctx.memdbNote = st.owed;
  st.owed = undefined;
  if (ctx.memdbNote) { const n = ctx.memdbNote; ctx.memdbSent = (delivered) => { if (!delivered) st.owed = n; }; }
  return ctx;
}

async function catalogOf(game) {
  if (!game) return null;
  try { const { packageOf } = await import('../knowledge/memcatalog.mjs'); return packageOf(game).id; } catch { return null; }
}
