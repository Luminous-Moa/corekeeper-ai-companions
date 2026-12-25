// nonspeech-observe.mjs — 비발화 근거 관측, observe-only mode (2026-11-15; design session 코어키퍼-AI-캐릭터
// work/2026-11/2026-11-15-비발화근거-관측/design.md 6절, review.md; implementation review review-impl.md F1~F9, R1~R12).
// For a call that was not set off by the host's words, it writes ONE line to logs/nonspeech-observe.jsonl: for three
// scenes, whether the evidence the scene needs was in the first input the CLI got, only in this character's memory
// outside the report, only in a team mate's memory, or nowhere.
//   (a) worn / broken gear, and where a repair station is (a3)
//   (b) a chest's stock the plan or the fact lines lean on (T1 fact lines' chest, T2 the step's take chest, T3 a lacking
//       material whose chest contents are not in the report), and whether that chest was out of reach (b2)
//   (c) a periodic / no-goal call: the open host instructions (c1) and the plan being followed (c2)
// Observe only: nothing here changes the LLM input (brief, turn, the selected report), the memory files or the SQLite
// database, the prefetch store, the selector, or any line of plan.jsonl / recall.jsonl. Every input is read-only.
// Off by default. Set config.nonSpeechObserve.on === true or create logs/nonspeech-observe.on to enable.
// logs/nonspeech-observe.off overrides both settings without a restart.
// While off, plan.mjs never calls judge(). The SQLite reader (memdb.mjs, which
// imports node:sqlite at its top) is never imported statically: only while the switch is on and the mod writes the memory
// database (by default since 2026-11-25: unless AIPlayers/memsql.off exists; before, with AIPlayers/memsql.on), by a dynamic
// import() in prepare() (review F8).
// aReportFixed (D7): false until the mod build that puts other members' repair stations into places / team.base (the
// basestock fix) is installed; while false a3 memory_only with only others' stations that the mod's report already left
// out is counted as report_defect (pre_fix), never in the (a) numbers.
// Long plays (the point is 100 h of data): what runs over every event is kept per memory index and fed only the events
// appended since the last call (observationState; a rebuild of the index or an event older than the last one fed: built again).
// That feed runs before the scene budget starts and is logged as prep_ms, so a long record never turns a call into
// budget errors. Team mates' memory.json are re-read at most every TEAM_REUSE_MS and parsed only when changed.
// Join-end rows omitted from recall still count toward connection boundaries and c1.
import fs from 'node:fs';
import { asStore, withMemoryStore } from './memory.mjs';
import path from 'node:path';
import crypto from 'node:crypto';
import { namesOf } from '../knowledge/kg.mjs';

export const DEFAULTS = Object.freeze({ on: false, aReportFixed: false, budgetMs: 50 });
export const MARK = 'nonspeech-observe.on';
export const MARK_OFF = 'nonspeech-observe.off';   // off without a restart; wins over config and MARK
export const LOG_FILE = 'nonspeech-observe.jsonl';
export const MEMSQL_OFF_MARK = 'memsql.off';   // memsql 기본 켬 (2026-11-25): the mod's off file (AIMemSql.OffFile)
export const REPAIR_KIND = 'SalvageAndRepairStation';   // rules.json repair-scrap / uses_item; the mod's repair Facility
export const OPEN_STATES = new Set(['받음', '따름', '미룸', '막힘']);   // Core/AIHostOrders.IsOpen
export const END_STATE = '접속끝';   // an order the mod closed when the connection ended (trigger "session_end"; not open)
// words of a way that could not be found (b2). '만들 방법 없음' (cannot_craft) has no '이' and stays out.
export const PATH_RE = /no route|길 ?없음|길을 (?:못|찾지)|길찾기|갈 방법이 없|넣을 방법이 없|닿을 방법이 없|방법이 없음|경로 없음/i;
const NOT_PATH_CLS = new Set(['no_source', 'only_wait', 'cannot_craft', 'tool_weak', 'bag_no_room', 'share_short', 'chest_unknown', 'boss_firepower', 'boss_defeat', 'boss_missing', 'boss_unsupported']);
const TAKE_RE = /\btake\s+([A-Za-z0-9_]+)\s+(\d+)\s+chest:(?:[A-Za-z0-9_]+@)?(-?\d+),(-?\d+)/g;
const CAP = { keys: 8, targets: 8, prev: 12, later: 6, team: 6 };
// a3: structural report fields from which station coordinates are extracted (never fact / index / prefetch text).
const STRUCT_RE = /^(state\.world\.places#|state\.world\.team\.base#|state\.world\.can_do\.stations_in_view#|state\.body\.maintain_options#|state\.work\.goal_now\.where$|state\.work\.plan\.)/;
// what may stand between a name and its tile: "Kind@x,y", "수리대 @x,y", "InventoryChest (x,y)", "작업대 타일 x,y"
const ATTACH_RE = /^[\s@:(]*(?:타일[\s:]*)?$/;
const ATTACH_MAX = 12;
const PATH_NEAR = 24;                 // b2 outside the chest lines: a path word this near the tile
export const TEAM_REUSE_MS = 30000;   // team mates' memory.json: looked at again at most this often (R2)
const SQL_PAGE = 500, SQL_PAGES = 2;  // SQLite: rows per page and pages per kind per call (R3); the rest the next call
const SQL_OBS_PAGE = 2000;            // SQLite: chest observations read per incremental page

const J = (v) => (typeof v === 'string' ? v : JSON.stringify(v));
const esc = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const tileOf = (s) => { const m = String(s || '').match(/^\(?(-?\d+),\s?(-?\d+)\)?$/); return m ? [+m[1], +m[2]] : null; };
const sameTile = (a, b) => !!a && !!b && a[0] === b[0] && a[1] === b[1];
const tk = (t) => `${t[0]},${t[1]}`;
const r1 = (x) => Math.round(x * 10) / 10;

// ---------------------------------------------------------------- the first input as lines (design 3.1)

// One line per list item ("state.world.places#12"), one per scalar field with its key path ("state.work.goal_now.where");
// objects expand down to depth 5 to cover nested 4-zone containers.
export function reportLines(rep) {
  const out = [];
  const walk = (p, k, v, depth) => {
    if (v == null) return;
    if (Array.isArray(v)) { v.forEach((x, i) => { if (x != null) out.push({ at: `${p}#${i}`, text: J(x) }); }); return; }
    if (typeof v === 'object') {
      if (depth >= 5) { out.push({ at: p, text: `${k}: ${J(v)}` }); return; }
      for (const [k2, x] of Object.entries(v)) walk(p ? `${p}.${k2}` : k2, k2, x, depth + 1);
      return;
    }
    if (p === 'state.work.expedition' && typeof v === 'string') { v.split(/ \/ |; /).forEach((s, i) => { if (s.trim()) out.push({ at: `${p}~${i}`, text: s }); }); return; }
    const s = String(v);
    if (s !== '') out.push({ at: p, text: `${k}: ${s}` });
  };
  if (rep && typeof rep === 'object' && !Array.isArray(rep)) walk('', '', rep, 0);
  return out;
}
export const textLines = (block, s) => String(s || '').split('\n').map((text, i) => ({ at: `${block}:${i}`, text })).filter((l) => l.text.trim());

// The first input of the call: the sent report as lines, and the fact / index / prefetch blocks as text lines.
export function firstInput({ sentReport, facts = '', index = '', prefetched = '' }) {
  return { report: reportLines(sentReport), blocks: [textLines('facts', facts), textLines('index', index), textLines('prefetch', prefetched)].filter((b) => b.length) };
}
const blockLines = (F) => (F.blocks || []).flat();

// coordinate pairs in a text ("@-1,-4", "(-2,0)", "chest:3,1", "타일 1,52"); not "81/400, 20%" nor decimals
const PAIR_RE = /(?<![\d.])(-?\d+)\s?,\s?(-?\d+)(?![\d.%])/g;
export const pairsOf = (s) => [...String(s).matchAll(PAIR_RE)].map((m) => ({ x: +m[1], y: +m[2], i: m.index, end: m.index + m[0].length }));
const near = (p, t, tol) => Math.abs(p.x - t[0]) <= tol && Math.abs(p.y - t[1]) <= tol;

// ---------------------------------------------------------------- names of a kind (English id, KG Korean, rules.json aliases)
const nameCache = new WeakMap();
export function nameTest(game, en) {
  let m = game ? nameCache.get(game) : null;
  if (game && !m) nameCache.set(game, (m = new Map()));
  if (m?.has(en)) return m.get(en);
  const k = game?.byName?.get(en) || null, n = k ? game.nodes[k] : null;
  const words = [...new Set([en, ...(n ? namesOf(n) : [])].filter((w) => typeof w === 'string' && w.trim().length >= 2))];
  const latin = words.filter((w) => /^[A-Za-z][A-Za-z0-9_]*$/.test(w)), other = words.filter((w) => !latin.includes(w)).map((w) => w.toLowerCase());
  const res = latin.map((w) => new RegExp(`(?<![A-Za-z0-9_])${esc(w)}(?![A-Za-z0-9_])`, 'g'));
  const spans = (s) => {
    const out = [];
    for (const re of res) for (const x of s.matchAll(re)) out.push({ i: x.index, end: x.index + x[0].length });
    const ls = s.toLowerCase();
    for (const w of other) { let i = ls.indexOf(w); while (i >= 0) { out.push({ i, end: i + w.length }); i = ls.indexOf(w, i + 1); } }
    return out;
  };
  const t = { en, key: k, id: k && /^o:\d+$/.test(k) ? +k.slice(2) : null, words, spans, test: (s) => spans(String(s)).length > 0 };
  m?.set(en, t);
  return t;
}

// the pairs of a text that are the named thing's own tile: right after a name, with only "@", ":", "(", spaces or
// "타일" between (review F1: not "아는 수리대 없음 — … 작업대 @-1,-2", not "수리대가 없어 (1,52)")
export function attachedPairs(text, nt) {
  const s = String(text), sp = nt.spans(s);
  if (!sp.length) return [];
  return pairsOf(s).filter((p) => sp.some((n) => n.end <= p.i && p.i - n.end <= ATTACH_MAX && ATTACH_RE.test(s.slice(n.end, p.i))));
}
// the input lines where the kind's own tile is within tol of the tile: report lines and the fact / index / prefetch
// lines, each one line (review R6: no window across lines)
export function posHits(F, nt, tile, tol = 1) {
  const hits = [];
  for (const l of [...F.report, ...blockLines(F)]) if (attachedPairs(l.text, nt).some((p) => near(p, tile, tol))) hits.push(l.at);
  return hits;
}
// the station tiles the report's structural fields give (review F1): "Kind@x,y" and the like, never a line's lone pair
export function reportKeys(lines, nt) {
  const out = [];
  for (const l of lines) {
    if (!STRUCT_RE.test(l.at)) continue;
    for (const p of attachedPairs(l.text, nt)) out.push({ tile: [p.x, p.y], line: l.at });
  }
  return out;
}
// Chest lines of a report segmented per chest tile: state.world.chests[*] and state.world.team.base[*].
const CHEST_LINE = /^state\.world\.(chests|team\.base)#/;
export function chestSegments(lines) {
  const out = [];
  for (const l of lines) {
    if (!CHEST_LINE.test(l.at)) continue;
    const ps = pairsOf(l.text);
    if (ps.length === 1) { out.push({ at: l.at, tile: [ps[0].x, ps[0].y], text: l.text }); continue; }
    ps.forEach((p, i) => out.push({ at: l.at, tile: [p.x, p.y], text: l.text.slice(p.i, i + 1 < ps.length ? ps[i + 1].i : undefined) }));
  }
  return out;
}
// b1: the chest segment of that tile naming the item, or a fact / index / prefetch line with the item and that tile
function stockWhere(F, segs, nt, tile) {
  const w = segs.filter((s) => sameTile(s.tile, tile) && nt.test(s.text)).map((s) => s.at);
  for (const l of blockLines(F)) if (nt.test(l.text) && pairsOf(l.text).some((p) => near(p, tile, 0))) w.push(l.at);
  return [...new Set(w)];
}
// b2: a path word in that chest's own segment (review F2), or within PATH_NEAR characters of that tile in another line
function pathWhere(F, segs, tile) {
  const out = segs.filter((s) => sameTile(s.tile, tile) && PATH_RE.test(s.text)).map((s) => s.at);
  for (const l of [...F.report.filter((x) => !CHEST_LINE.test(x.at)), ...blockLines(F)]) {
    if (pairsOf(l.text).some((p) => near(p, tile, 0) && PATH_RE.test(l.text.slice(Math.max(0, p.i - PATH_NEAR), p.end + PATH_NEAR)))) out.push(l.at);
  }
  return [...new Set(out)];
}

// ---------------------------------------------------------------- memory reads (files)
export function memStations(mem, id) {
  const out = [], ids = mem?.stationId || [], xy = mem?.stationXY || [];
  for (let i = 0; i < ids.length; i++) if (ids[i] === id && Number.isFinite(xy[2 * i]) && Number.isFinite(xy[2 * i + 1])) out.push({ tile: [xy[2 * i], xy[2 * i + 1]], placed: !!(mem.stationPlaced || [])[i], seen_unix: +(mem.stationSeen || [])[i] || 0 });
  return out;
}
// chests that held the item when last opened: [{tile, n, opened_unix}]
export function memChests(mem, id) {
  const out = [], xy = mem?.chestXY || [], it = mem?.chestItems || [];
  for (let j = 0; j + 2 < it.length; j += 3) {
    const ci = it[j], item = it[j + 1], n = it[j + 2];
    if (item !== id || !(n > 0) || !Number.isFinite(xy[2 * ci])) continue;
    out.push({ tile: [xy[2 * ci], xy[2 * ci + 1]], n, opened_unix: +(mem.chestOpened || [])[ci] || 0 });
  }
  return out;
}
// when the chest at the tile was last opened (unix; 0 unknown)
export function memChestOpened(mem, tile) {
  const xy = mem?.chestXY || [];
  for (let i = 0; 2 * i + 1 < xy.length; i++) if (xy[2 * i] === tile[0] && xy[2 * i + 1] === tile[1]) return +(mem.chestOpened || [])[i] || 0;
  return 0;
}
// the other members' memory.json of the same world. Each file is looked at (stat) at most every TEAM_REUSE_MS and parsed
// only when its time or size changed; only the station and chest fields are kept (review R2)
const teamDirs = new Map(), teamFiles = new Map();
const TEAM_FIELDS = ['stationId', 'stationXY', 'stationSeen', 'stationPlaced', 'chestId', 'chestXY', 'chestOpened', 'chestItems'];
export function teamMems(worldDir, self, nowMs = Date.now()) {
  let d = teamDirs.get(worldDir);
  if (!d || nowMs - d.at > TEAM_REUSE_MS) {
    let names = [];
    try { names = fs.readdirSync(worldDir, { withFileTypes: true }).filter((x) => x.isDirectory()).map((x) => x.name).sort(); } catch { names = []; }
    teamDirs.set(worldDir, (d = { at: nowMs, names }));
  }
  const out = [];
  for (const m of d.names) {
    if (m === self) continue;
    const f = path.join(worldDir, m, 'memory.json');
    let c = teamFiles.get(f);
    if (!c || nowMs - c.at > TEAM_REUSE_MS) {
      let st = null; try { st = fs.statSync(f); } catch { st = null; }
      if (!st) { teamFiles.set(f, (c = { at: nowMs, sig: '', mem: null })); continue; }
      const sig = `${st.mtimeMs}/${st.size}`;
      if (!c || c.sig !== sig) {
        let mem = null;
        try { const j = JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '')); mem = Object.fromEntries(TEAM_FIELDS.map((k) => [k, j[k]])); } catch { mem = null; }
        c = { at: nowMs, sig, mem };
      } else c = { ...c, at: nowMs };
      teamFiles.set(f, c);
    }
    if (c.mem) out.push({ member: m, mem: c.mem });
  }
  return out;
}

// ---------------------------------------------------------------- what runs over every event, fed incrementally (R1)
// A join-end event excluded from recall may be the raw line ({id, kind, sess, play, t, d}): read as a record.
const asRecord = (x) => (x && x.d && typeof x.d === 'object' && !('now' in x)
  ? { id: +x.id, kind: x.kind, sess: x.sess || '', play: +x.play || 0, t: +x.t || 0, run: x.run || null, text: x.d.text != null ? String(x.d.text) : '', now: x.d.now || '', was: x.d.was || '', report: x.d.report ?? null, result: x.d.result, goal: x.d.goal }
  : x);
const states = new WeakMap();
function feed(S, store, r) {
  if (!r || typeof r.id !== 'number') return;
  if (r.kind === 'session_start' && S.filled) { S.seg++; S.filled = false; }
  const seg = S.seg;
  if (r.kind !== 'session_start' && r.kind !== 'session_end') S.filled = true;
  if (r.sess) S.lastSess = r.sess;
  if (r.t > 0 && !r.late) {
    const a = S.times;
    if (!a.length || a[a.length - 1].t <= r.t) a.push({ t: r.t, play: r.play });
    else { let lo = 0, hi = a.length; while (lo < hi) { const mid = (lo + hi) >> 1; if (a[mid].t <= r.t) lo = mid + 1; else hi = mid; } a.splice(lo, 0, { t: r.t, play: r.play }); }
  }
  if (r.kind === 'order' && r.text) {
    const w = sameWords(r.text), k = `${seg}|${w}`;
    const o = S.groups.get(k) || { seg, sess: r.sess, words: w, text: r.text, last: null, n: 0 };
    o.n++;
    if (!o.last || r.id > o.last.id) o.last = { now: r.now, was: r.was, play: r.play, t: r.t, id: r.id, report: r.report };
    S.groups.set(k, o);
  } else if (r.kind === 'plan_result' && r.result === 'accepted' && r.report != null && r.goal) {
    S.planBy.set(`${seg}#${r.report}`, String(r.goal));   // review F4: by connection, not sess (a rejoin keeps sess, restarts reports)
  } else if (r.kind === 'goal_end' && r.run) {
    // a blocked take: its chest from the take of its report's accepted plan in the same connection; one take of that item
    const u = store.run(r.run);
    if (u && u.outcome === 'blocked' && String(u.key || '').startsWith('take:')) {
      const m = String(u.srcRaw || '').match(/#(\d+)$/), goal = m ? S.planBy.get(`${seg}#${m[1]}`) : null;
      const takes = goal ? [...goal.matchAll(TAKE_RE)].filter((x) => x[1] === u.item) : [];
      if (takes.length === 1) {
        const k = `${takes[0][3]},${takes[0][4]}`;   // review F3: a way that cannot be found is the chest's, whatever the item
        const path0 = u.cls === 'chest_no_way' || (PATH_RE.test(u.cause || '') && !NOT_PATH_CLS.has(u.cls || ''));
        (S.blocked.get(k) || S.blocked.set(k, []).get(k)).push({ kind: `goal_blocked:${u.cls || 'none'}`, item: u.item, run: u.run, cause: String(u.cause || '').slice(0, 120), path: path0, play: u.play1, t: u.t1, seg });
      }
    }
  }
  if (r.kind === 'session_end') { S.hasEnd = true; S.seg++; S.filled = false; }
  S.lastId = Math.max(S.lastId, r.id);
  S.events++;
}
// The full row array keeps its identity across decisions until the files rebuild.
function observationState(store) {
  const { rows, excluded, rebuilds } = store.observationRows();
  let state = states.get(rows), batch;
  if (state && state.rebuilds === rebuilds && rows.length >= state.nEv && excluded.length >= state.nFil) {
    batch = rows.slice(state.nEv).concat(excluded.slice(state.nFil).map(asRecord));
    if (!batch.length) return state;
    if (batch.some(r => r.id <= state.lastId)) state = null;
  } else state = null;
  if (!state) {
    state = { rebuilds, nEv: 0, nFil: 0, lastId: -Infinity, seg: 0, filled: false, hasEnd: false, lastSess: '',
      times: [], groups: new Map(), planBy: new Map(), blocked: new Map(), events: 0 };
    batch = rows.concat(excluded.map(asRecord));
  }
  batch.sort((a, b) => a.id - b.id);
  for (const r of batch) feed(state, store, r);
  state.nEv = rows.length;
  state.nFil = excluded.length;
  state.built = true;
  states.set(rows, state);
  return state;
}
// Standalone observation tools accept the same MemIndex as earlier releases.
export const idxState = index => observationState(asStore(index));
export function connsOf(index) {
  const state = idxState(index);
  return { cur: state.seg, by: state.hasEnd ? 'session_end' : 'session_start', sess: state.lastSess };
}
export const orderGroups = index => [...idxState(index).groups.values()];
export const blockedTakes = index => idxState(index).blocked;

// a unix time -> play seconds by the events around it (null: unknown)
export function playAtUnix(S, unix, playNow) {
  if (!(unix > 0) || !S) return null;
  const a = S.times;
  let lo = 0, hi = a.length - 1, b = -1;
  while (lo <= hi) { const mid = (lo + hi) >> 1; if (a[mid].t <= unix) { b = mid; lo = mid + 1; } else hi = mid - 1; }
  if (b < 0) return null;
  const next = a[b + 1];
  return r1(Math.min(a[b].play + (unix - a[b].t), next ? next.play : playNow ?? Infinity));
}
// an instruction's words as AIHostOrders.SameWords compares them (spaces folded, case ignored)
export const sameWords = (t) => String(t || '').trim().replace(/\s+/g, ' ').toLowerCase();
const cutMark = (w) => w.replace(/\s*(…|\.\.\.)$/, '');
// an order event's words (maybe cut at 160 with "…" by older builds) against a report's words
export function sameOrder(evWords, repWords) {
  if (evWords === repWords) return true;
  const e = cutMark(evWords);
  return e !== evWords && e.length >= 100 && repWords.startsWith(e);
}
// a long instruction's key: its start and a hash of the whole (review R7: two long orders with the same start stay two)
export const orderKey = (w) => (w.length <= 120 ? w : `${w.slice(0, 100)}…#${crypto.createHash('sha1').update(w).digest('hex').slice(0, 8)}`);

// ---------------------------------------------------------------- scene (a)
const pctOf = (st) => { const p = String(st).match(/(\d+)%/); if (p) return +p[1]; if (/^부서짐/.test(st)) return 0; const f = String(st).match(/(\d+)\/(?:최대 )?(\d+)/); return f && +f[2] > 0 ? Math.round((+f[1] / +f[2]) * 100) : null; };
const kindByName = (n) => (/MiningPick|Pickaxe|Shovel|Hoe|FishingRod|WaterCan|Drill/.test(n) ? 'tool' : /Armor|Helm|Boots|Gloves|Pants|Breast|Necklace|Ring/.test(n) ? 'armor' : 'weapon');
const GOOD = /^(쓸 만함|새것|강화됨|보강됨)/;   // 보강됨: the older logs' word for 강화됨
// me.gear: "캐는 도구 2개 …: WoodMiningPick[슬롯 5] 쓸 만함(…) · …, CopperMiningPick[슬롯 6, 손] 닳음(…) / 근접 무기 …"; a part whose
// items all broke starts "쓸 수 있는 캐는 도구 없음", and older logs say "곡괭이 n자루" for the same role
export function gearRoles(gear) {
  const map = new Map();
  for (const g of String(gear || '').split(' / ')) {
    const role = /^(?:쓸 수 있는 )?(?:곡괭이|캐는 도구)/.test(g) ? 'tool' : /^(근접 무기|캐는 무기)/.test(g) ? 'weapon' : /^방어구/.test(g) ? 'armor' : null;
    for (const m of g.matchAll(/([A-Z][A-Za-z0-9_]*)\[슬롯 (\d+)(, 손)?\] ([^(]+)\(/g)) map.set(+m[2], { item: m[1], role, held: !!m[3], good: GOOD.test(m[4].trim()) });
  }
  return map;
}
export function cueA(report) {
  const body = report?.state?.body || {};
  const worn = [];
  const slots = Array.isArray(body.inventory_actions?.bag_slots) ? body.inventory_actions.bag_slots : [];
  for (const s of slots) { const st = String(s?.state || ''); if (/^(닳음|부서짐)/.test(st)) worn.push({ slot: s.slot, item: String(s.item || ''), pct: pctOf(st), broken: st.startsWith('부서짐') }); }
  for (const m of String(body.inventory_actions?.equipment || '').matchAll(/([a-z_]+)\[(\d+)\]=([A-Za-z0-9_]+)\(변형 -?\d+, (닳음|부서짐)\(내구도 (\d+)\/(?:최대 )?(\d+)/g))
    worn.push({ slot: +m[2], item: m[3], pct: m[4] === '부서짐' ? 0 : Math.round((+m[5] / Math.max(1, +m[6])) * 100), broken: m[4] === '부서짐', worn_on: m[1] });
  if (!worn.length) return null;
  const roles = gearRoles(body.me?.gear), hand = String(body.me?.hand || '');
  for (const w of worn) {
    const g = roles.get(w.slot);
    w.kind = w.worn_on ? 'armor' : g?.role || kindByName(w.item);
    w.held = !w.worn_on && (!!g?.held || (hand.startsWith(w.item) && /닳음|부서짐/.test(hand)));
  }
  const main = worn.find((w) => w.held) || worn[0];
  const spare = (w) => {
    for (const [slot, g] of roles) if (slot !== w.slot && g.good && (g.role || kindByName(g.item)) === w.kind) return true;
    if (roles.size) return false;
    return slots.some((s) => s?.slot !== w.slot && GOOD.test(String(s?.state || '')) && kindByName(String(s.item || '')) === w.kind);
  };
  const trig = String(report?.wake?.trigger || '');
  const hasGearAlert = Array.isArray(report?.timeline) && report.timeline.some((x) => x?.kind === 'gear_alert');
  return {
    slots: worn.map((w) => ({ slot: w.slot, item: w.item, pct: w.pct, kind: w.kind, ...(w.broken ? { broken: true } : {}), ...(w.held ? { held: true } : {}), ...(w.worn_on ? { worn_on: w.worn_on } : {}) })),
    held: worn.some((w) => w.held), spare_ok: spare(main), worn_kind: main.kind,
    trigger_gear: /gear_(worn|broken)/.test(trig) || hasGearAlert, maintain_options: Array.isArray(body.maintain_options) && body.maintain_options.length > 0,
  };
}
function sceneA(I, F, origLines, cfg) {
  const nt = nameTest(I.game, REPAIR_KIND);
  const items = [{ id: 'a1', status: 'first_input' }];
  const own = nt.id != null ? memStations(I.mem, nt.id).map((k) => ({ kind: REPAIR_KIND, tile: k.tile, src: 'own', placed: k.placed, seen_unix: k.seen_unix, seen_play_s: playAtUnix(I.S, k.seen_unix, I.play) })) : [];
  const team = nt.id != null && I.worldDir ? teamMems(I.worldDir, I.member, I.nowMs).flatMap((t) => memStations(t.mem, nt.id).map((k) => ({ kind: REPAIR_KIND, tile: k.tile, src: 'team', member: t.member, placed_by_them: k.placed }))) : [];
  const fromReport = reportKeys(F.report, nt).map((k) => ({ kind: REPAIR_KIND, tile: k.tile, src: 'report', line: k.line }));
  const keys = [];
  for (const k of [...own, ...team, ...fromReport]) if (!keys.some((x) => sameTile(x.tile, k.tile) && x.src === k.src && x.member === k.member)) keys.push(k);
  const where = [];
  for (const k of keys) for (const line of posHits(F, nt, k.tile)) if (!where.some((w) => w.line === line && sameTile(w.key, k.tile))) where.push({ key: k.tile, line, ...(line.startsWith('state.world.can_do.stations_in_view') ? { in_view: true } : {}) });
  const origF = { report: origLines, blocks: [] };
  const inOrig = (k) => posHits(origF, nt, k.tile).length > 0;
  const others = own.filter((k) => !k.placed);
  const origReport = [...own, ...team].some(inOrig) ? 'present' : 'absent';
  let status = where.length ? 'first_input' : own.length ? 'memory_only' : team.length ? 'team_memory' : nt.id == null ? 'lookup_error' : 'nowhere';
  if (status === 'memory_only' && !cfg.aReportFixed && own.every((k) => !k.placed) && !own.some(inOrig)) status = 'report_defect';
  const a3 = {
    id: 'a3', status, ...(status === 'lookup_error' ? { why: 'no_game' } : {}), backend: 'files',
    keys: keys.filter((k) => k.src !== 'team').slice(0, CAP.keys), where: where.slice(0, CAP.keys), orig_report: origReport,
    orig_absent_others_placed: others.length ? !others.some(inOrig) : null,
    team: team.length ? team.slice(0, CAP.team).map((k) => ({ member: k.member, tile: k.tile, placed_by_them: k.placed_by_them })) : null,
    none_said: (Array.isArray(I.sentReport?.state?.body?.maintain_options) ? I.sentReport.state.body.maintain_options : []).some((l) => /아는 수리대 없음/.test(J(l))),
  };
  // a nearer remembered station than every one the input showed was left out (reference only)
  const me = tileOf(I.report?.state?.body?.me?.tile);
  if (where.length && me && own.length) {
    const d = (t) => Math.hypot(t[0] - me[0], t[1] - me[1]);
    const shown = Math.min(...where.map((w) => d(w.key))), miss = own.filter((k) => !where.some((w) => sameTile(w.key, k.tile)));
    if (miss.some((k) => d(k.tile) < shown)) a3.nearer_missing = true;
  }
  items.push(a3, { id: 'a4', status: 'unsupported' });
  return items;
}

// ---------------------------------------------------------------- scene (b)
function walkTrees(R, fn) {
  const go = (n) => { if (!n) return; fn(n); for (const c of n.make?.all || []) go(c); };
  for (const t of R?.trees || []) go(t);
  for (const h of R?.holds || []) fn(h);
}
export function targetsB(I, F) {
  const T = { T1: [], T2: [], T3: [] };
  const add = (list, t) => { if (list.length < CAP.targets && !list.some((x) => x.item === t.item && sameTile(x.tile, t.tile))) list.push(t); };
  const R = I.search, game = I.game;
  walkTrees(R, (n) => {
    const name = game?.nodes?.[n.k]?.name;
    if (!name) return;
    for (const p of n.chest?.parts || []) { const tile = tileOf(p.at); if (tile) add(T.T1, { src: 'T1', item: name, tile, n: p.n }); }
  });
  const work = I.sentReport?.state?.work || {}, gn = work.goal_now || {};
  for (const s of [gn.where, gn.text, work.plan?.now, ...(Array.isArray(work.plan?.next) ? work.plan.next : [])]) for (const m of String(s || '').matchAll(TAKE_RE)) add(T.T2, { src: 'T2', item: m[1], tile: [+m[3], +m[4]] });
  const gw = String(gn.where || '').match(/^chest:(?:[A-Za-z0-9_]+@)?(-?\d+),(-?\d+)$/);
  if (gw && game) { const item = (String(gn.text || '').match(/[A-Z][A-Za-z0-9_]+/g) || []).find((w) => game.byName?.has(w) && !/Chest$/.test(w)); if (item) add(T.T2, { src: 'T2', item, tile: [+gw[1], +gw[2]] }); }
  // T3: a lacking material whose chest contents are not in the report (any chest line of the sent report naming it: not T3)
  const lacking = new Set((R?.lack || []).filter((x) => typeof x === 'string'));
  walkTrees(R, (n) => { const name = game?.nodes?.[n.k]?.name; if (name && n.lack > 0 && !(n.chest?.total > 0) && (n.d >= 1 || !(n.top?.goal || n.top?.more))) lacking.add(name); });
  const segs = chestSegments(F.report);
  for (const item of lacking) { const nt = nameTest(game, item); if (!segs.some((s) => nt.test(s.text))) add(T.T3, { src: 'T3', item }); }
  return T;
}
function cueB(I, F) {
  const T = targetsB(I, F), all = [...T.T1, ...T.T2, ...T.T3];
  if (!all.length) return null;
  const chests = I.sentReport?.state?.world?.chests;
  const grouped = Array.isArray(chests) && chests.some((l) => /^area:/.test(String(l)) || /그 구역에 가서 봄/.test(String(l)));
  return { t1: T.T1.length, t2: T.T2.length, t3: T.T3.length, grouped, select_cut: I.selCut, _all: all };
}
// the items a target leaves when it cannot be judged (review F8 / R12: b1, and b2 for a chest of T1 / T2)
const failB = (t, why) => [{ id: 'b1', src: t.src, key: { tile: t.tile || null, item: t.item }, status: 'lookup_error', why }, ...(t.src !== 'T3' ? [{ id: 'b2', src: t.src, key: { tile: t.tile, item: t.item }, status: 'lookup_error', why }] : [])];
function sceneB(I, F, over, cue) {
  const segs = chestSegments(F.report);
  const team = I.worldDir ? teamMems(I.worldDir, I.member, I.nowMs) : [];
  const S = I.S;
  const items = [];
  for (const t of cue._all) {
    if (over()) { items.push(...failB(t, 'budget')); continue; }
    const nt = nameTest(I.game, t.item);
    const own = nt.id != null ? memChests(I.mem, nt.id) : [];
    const mate = nt.id != null ? team.flatMap((m) => memChests(m.mem, nt.id).map((c) => ({ member: m.member, tile: c.tile, n: c.n }))) : [];
    if (t.src === 'T3') {
      const where = own.flatMap((k) => stockWhere(F, segs, nt, k.tile).map((line) => ({ key: k.tile, line })));
      const status = where.length ? 'first_input' : own.length ? 'memory_only' : mate.length ? 'team_memory' : nt.id == null ? 'lookup_error' : 'nowhere';
      items.push({ id: 'b1', src: 'T3', key: { item: t.item }, status, ...(status === 'lookup_error' ? { why: 'unknown_item' } : {}), backend: 'files', where: where.slice(0, CAP.keys),
        keys: own.slice(0, CAP.keys).map((k) => ({ tile: k.tile, n: k.n, opened_unix: k.opened_unix, opened_play_s: playAtUnix(S, k.opened_unix, I.play) })), team: mate.length ? mate.slice(0, CAP.team) : null });
      continue;
    }
    const where = stockWhere(F, segs, nt, t.tile).map((line) => ({ key: t.tile, line }));
    const mine = own.find((k) => sameTile(k.tile, t.tile)), theirs = mate.filter((k) => sameTile(k.tile, t.tile));
    // review R5: an item the game graph does not know (a misspelt take) cannot be looked up — not "nowhere"
    const status = where.length ? 'first_input' : nt.id == null ? 'lookup_error' : mine ? 'memory_only' : theirs.length ? 'team_memory' : 'nowhere';
    items.push({ id: 'b1', src: t.src, key: { tile: t.tile, item: t.item }, status, ...(status === 'lookup_error' ? { why: 'unknown_item' } : {}), backend: 'files', where: where.slice(0, CAP.keys),
      mem: mine ? { n: mine.n, opened_unix: mine.opened_unix, opened_play_s: playAtUnix(S, mine.opened_unix, I.play) } : null, team: theirs.length ? theirs.slice(0, CAP.team) : null });
    // b2: was that chest out of reach. The input: a path word in that chest's segment or right by its tile. Files: blocked
    // takes from that chest with a path cause AFTER it was last opened (review F3; opening time unknown: in this
    // connection only); older ones stay in later[] for reference. Player.log "no route" is counted outside the bridge
    // (nsobs-agg.mjs), so without either: unsupported.
    const pw = pathWhere(F, segs, t.tile).map((line) => ({ key: t.tile, line }));
    const opened = memChestOpened(I.mem, t.tile);
    const later = (S?.blocked.get(tk(t.tile)) || []).map((x) => {
      const after = opened > 0 && x.t > 0 ? x.t > opened : null;
      return { ...x, after_open: after, counted: x.path && (after === true || (after === null && x.seg === S.seg)) };
    });
    const b2 = pw.length ? 'first_input' : later.some((x) => x.counted) ? 'memory_only' : 'unsupported';
    items.push({ id: 'b2', src: t.src, key: { tile: t.tile, item: t.item }, status: b2, backend: 'files', where: pw.slice(0, CAP.keys), opened_unix: opened || null, later: later.slice(-CAP.later), player_log: 'outside' });
  }
  return items;
}

// ---------------------------------------------------------------- scene (c)
function cueC(I) {
  const work = I.sentReport?.state?.work || {}, trig = String(I.report?.wake?.trigger || '');
  const periodic = trig === 'periodic', noGoal = work.goal_now?.text === '없음';
  if (!periodic && !noGoal) return null;
  const repOrders = (Array.isArray(work.host_orders) ? work.host_orders : []).filter((o) => o && typeof o === 'object' && o.text);
  return { periodic, no_goal: noGoal, report_orders: repOrders.length, _rep: repOrders.map((o) => ({ words: sameWords(o.text), state: String(o.state || ''), id: o.id })) };
}
function sceneC(I, F, over, cue) {
  const rep = cue._rep, items = [];
  if (!I.S) items.push({ id: 'c1', session: 'same', status: 'lookup_error', why: 'no_index' });
  else {
    const S = I.S, groups = [...S.groups.values()];
    // in the first input: the report's orders, or the words in a fact / index / prefetch line — the join-end hint block
    // of joinorders (lastjoin.mjs, "지난 접속에서 못 끝낸 호스트 지시") goes into the prefetched lines while it is on
    const texts = blockLines(F).map((l) => sameWords(l.text));
    // 반영 확인 N1: a short instruction (5 letters or fewer: "기지 지켜", "나 따라와") is found only as a quoted string of its own
    // on a line (the hint block writes - "<words>" — …), the quoted text normalized the same way; 6 and more: within a line
    const quoted = texts.flatMap((t) => [...t.matchAll(/["“]([^"”]*)["”]/g)].map((m) => sameWords(cutMark(m[1]))));
    const inInput = (w) => { if (rep.some((x) => sameOrder(w, x.words))) return true; const probe = cutMark(w).slice(0, 60); return probe.length >= 6 ? texts.some((t) => t.includes(probe)) : probe.length > 0 && quoted.includes(probe); };
    const cur = groups.filter((g) => g.seg === S.seg && OPEN_STATES.has(g.last.now));
    for (const g of cur) items.push({ id: 'c1', session: 'same', key: orderKey(g.words), status: inInput(g.words) ? 'first_input' : 'memory_only', last: g.last.now, backend: 'files' });
    for (const x of rep) if (OPEN_STATES.has(x.state) && !cur.some((g) => sameOrder(g.words, x.words))) items.push({ id: 'c1', session: 'same', key: orderKey(x.words), status: 'first_input', src: 'report', backend: 'files' });
    if (!over()) {
      // an earlier connection's instruction that was open when it ended: closed by the mod as 접속끝 at the session_end
      // (end 'session_end', with the state it had), or open with no closing record (end 'unclosed': a killed game, old records)
      const closedAt = new Map();   // words -> the latest connection where it was closed otherwise (끝남, 밀려남 …)
      for (const g of groups) if (!OPEN_STATES.has(g.last.now) && g.last.now !== END_STATE) closedAt.set(g.words, Math.max(closedAt.get(g.words) ?? -1, g.seg));
      const prev = groups.filter((g) => g.seg < S.seg && (OPEN_STATES.has(g.last.now) || g.last.now === END_STATE)).sort((a, b) => b.last.id - a.last.id);
      for (const g of prev.slice(0, CAP.prev)) {
        items.push({ id: 'c1', session: 'prev', end: g.last.now === END_STATE ? 'session_end' : 'unclosed', key: orderKey(g.words), status: inInput(g.words) ? 'first_input' : 'memory_only', last: g.last.now, ...(g.last.now === END_STATE ? { was: g.last.was } : {}), backend: 'files',
          sessions_since: S.seg - g.seg, real_s: I.nowSec && g.last.t > 0 ? Math.round(I.nowSec - g.last.t) : null, play_s: r1((I.play || 0) - g.last.play), closed_later: (closedAt.get(g.words) ?? -1) > g.seg });
      }
      if (prev.length > CAP.prev) items.push({ id: 'c1', session: 'prev', status: 'memory_only', more: prev.length - CAP.prev });
    } else items.push({ id: 'c1', session: 'prev', status: 'lookup_error', why: 'budget' });
  }
  const pl = I.sentReport?.state?.work?.plan;
  items.push(pl && typeof pl === 'object' && pl.step != null ? { id: 'c2', status: 'first_input', ...(pl.paused ? { paused: true } : {}) } : { id: 'c2', status: 'unsupported' });
  return items;
}

// ---------------------------------------------------------------- SQLite beside the files (unless memsql.off)
// The read API of memdb.mjs (sqlite-memory branch). Nothing records stations, routes or a goal's place there yet (design
// 7.1): a3 / b2 read 'unsupported'; b1 from currentChests + contents; c1 from the order events. Read incrementally per
// (reader, member) after the last committed row seen, at most SQL_PAGES pages of SQL_PAGE rows per kind per call (R3);
// contents of an observation never change and are kept by id. A new generation starts over.
const sqlStates = new WeakMap();
function sqlState(reader, member, gen) {
  let m = sqlStates.get(reader);
  if (!m) sqlStates.set(reader, (m = new Map()));
  let s = m.get(member);
  if (!s || s.gen !== gen) m.set(member, (s = { gen, after: { order: 0, session_start: 0, session_end: 0 }, pending: [], seg: 0, filled: false, groups: new Map(), contents: new Map(), obsAfter: 0, chestOcc: new Map(), chestMaxC: new Map() }));
  return s;
}
function readOnce(reader, fn) { try { return reader.read(fn); } finally { try { reader.close?.(); } catch { /* closed */ } } }
function sqliteSide(reader, member, scenes, over = () => false) {
  const want = new Set(), needOrders = scenes.some((s) => s.scene === 'c' && s.cue);
  for (const s of scenes) for (const it of s.items || []) if (it.id === 'b1' && it.key?.item) want.add(it.key.item);
  if (!want.size && !needOrders) return { db: null };
  if (over()) return { db: { ok: false, why: 'budget' }, err: true };
  const res = readOnce(reader, (api, b) => {
    const st = sqlState(reader, member, b?.generation ?? null);
    const byItem = new Map();
    let chestsBudget = false;
    if (want.size) {
      if (typeof api.chestObservations === 'function') {
        let complete = false;
        for (;;) {
          if (over()) { chestsBudget = true; break; }
          const rows = api.chestObservations({ member, after: st.obsAfter, limit: SQL_OBS_PAGE });
          for (const o of rows) {
            const oid = Number(o.observation_id);
            const eid = o.entity_id == null ? null : Number(o.entity_id);
            if (o.aspect === 'contents' && eid != null && !(st.chestMaxC.get(eid) >= oid)) st.chestMaxC.set(eid, oid);
            if (o.occupancy_key != null) {
              let occ = st.chestOcc.get(o.occupancy_key);
              if (!occ) st.chestOcc.set(o.occupancy_key, (occ = { last: null, gone: 0 }));
              occ.last = { id: oid, e: eid, a: o.aspect, x: o.x, y: o.y };
              if (o.aspect === 'absence') occ.gone = oid;
            }
            if (oid > st.obsAfter) st.obsAfter = oid;
          }
          if (rows.length < SQL_OBS_PAGE) {
            const maxOid = typeof api.maxObservationId === 'function' ? Number(api.maxObservationId()) : st.obsAfter;
            if (maxOid > st.obsAfter) st.obsAfter = maxOid;
            complete = true;
            break;
          }
        }
        if (complete) {
          for (const occ of st.chestOcc.values()) {
            if (!occ.last || occ.last.a === 'absence') continue;
            const mc = occ.last.e == null ? null : st.chestMaxC.get(occ.last.e);
            const cid = mc != null && mc > occ.gone ? mc : null;
            if (cid == null) continue;
            let list = st.contents.get(cid);
            if (!list) {
              if (over()) { chestsBudget = true; break; }
              st.contents.set(cid, (list = api.contents(cid)));
            }
            for (const it of list) {
              const k = String(it.kind || '').replace(/^o:/, '');
              if (!(+it.amount > 0)) continue;
              (byItem.get(k) || byItem.set(k, []).get(k)).push({ tile: [Number(occ.last.x), Number(occ.last.y)], n: Number(it.amount) });
            }
          }
        }
      } else if (over()) {
        chestsBudget = true;
      } else {
        for (const c of api.currentChests(member)) {
          if (c.contents_oid == null) continue;
          let list = st.contents.get(c.contents_oid);
          if (!list) {
            if (over()) { chestsBudget = true; break; }
            st.contents.set(c.contents_oid, (list = api.contents(c.contents_oid)));
          }
          for (const it of list) {
            const k = String(it.kind || '').replace(/^o:/, '');
            if (!(+it.amount > 0)) continue;
            (byItem.get(k) || byItem.set(k, []).get(k)).push({ tile: [Number(c.x), Number(c.y)], n: Number(it.amount) });
          }
        }
      }
    }
    let orders = null;
    if (needOrders) {
      let complete = true, limit = Infinity;
      for (const kind of ['order', 'session_start', 'session_end']) {
        let pages = 0;
        for (;;) {
          if (over()) { complete = false; limit = Math.min(limit, st.after[kind]); break; }
          const rows = api.events({ member, after: st.after[kind], kind, limit: SQL_PAGE });
          st.pending.push(...rows);
          if (rows.length) st.after[kind] = Number(rows[rows.length - 1].committed_sequence);
          if (rows.length < SQL_PAGE) break;
          if (++pages >= SQL_PAGES) { complete = false; limit = Math.min(limit, st.after[kind]); break; }
        }
      }
      st.pending.sort((a, b) => Number(a.committed_sequence) - Number(b.committed_sequence) || Number(a.event_id) - Number(b.event_id));
      const ready = st.pending.filter((e) => Number(e.committed_sequence) <= limit);
      st.pending = st.pending.filter((e) => Number(e.committed_sequence) > limit);
      for (const e of ready) {
        if (e.kind === 'session_start') { if (st.filled) { st.seg++; st.filled = false; } continue; }
        if (e.kind === 'session_end') { st.seg++; st.filled = false; continue; }
        st.filled = true;
        let d = {}; try { d = JSON.parse(e.payload_json || '{}'); } catch { d = {}; }
        const w = sameWords(d.text);
        if (w) st.groups.set(`${st.seg}|${w}`, { seg: st.seg, now: d.now || '' });
      }
      const v = [...st.groups.values()];
      orders = { open_same: v.filter((o) => o.seg === st.seg && OPEN_STATES.has(o.now)).length, prev_session_end: v.filter((o) => o.seg < st.seg && o.now === END_STATE).length, prev_unclosed: v.filter((o) => o.seg < st.seg && OPEN_STATES.has(o.now)).length, complete };
    }
    return { byItem, chestsBudget, orders };
  });
  if (!res.ok) return { db: { ok: false, why: res.why, detail: res.detail ? String(res.detail).slice(0, 120) : undefined }, err: true };
  return { db: { ok: true, committed: res.boundary.committed, generation: res.boundary.generation, boundary_matched: 'unknown' }, value: res.value };
}
function attachSqlite(scenes, side, game) {
  for (const s of scenes) for (const it of s.items || []) {
    if (side.err) { if (['a3', 'b1', 'c1'].includes(it.id)) it.sqlite = { status: 'lookup_error', why: side.db.why }; continue; }
    if (it.id === 'a3' || it.id === 'b2') it.sqlite = { status: 'unsupported' };
    if (it.id === 'b1' && side.value && it.key?.item) {
      if (side.value.chestsBudget) { it.sqlite = { status: 'lookup_error', why: 'budget' }; continue; }
      const k = nameTest(game, it.key.item), list = [...(side.value.byItem.get(it.key.item) || []), ...(k.id != null ? side.value.byItem.get(String(k.id)) || [] : [])];
      const hit = it.key.tile ? list.filter((c) => sameTile(c.tile, it.key.tile)) : list;
      it.sqlite = { status: hit.length ? 'memory' : 'none', chests: hit.slice(0, CAP.keys) };
    }
  }
  const c = scenes.find((s) => s.scene === 'c' && s.cue);
  if (c && side.value?.orders) c.sqlite = side.value.orders;
}

// ---------------------------------------------------------------- the test hook: inputs frozen (review 권고 6)
export function deepFreeze(o, seen = new Set()) {
  if (!o || typeof o !== 'object' || seen.has(o)) return o;
  seen.add(o);
  for (const v of Object.values(o)) deepFreeze(v, seen);
  return Object.freeze(o);
}
const frozenCopy = (o) => { if (o == null) return o; try { return deepFreeze(structuredClone(o)); } catch { return o; } };

// ---------------------------------------------------------------- one call
// I: {member, world, reportId, goalRev, report (as the mod sent it), sentReport (in the first turn), facts, index,
//     prefetched, search (select.mjs sel.search), selLog (sel.log), baseTurn, ctx (memgraph context()), nowSec}
// opts: {aReportFixed, budgetMs, clock, sqlite: {reader} | {db: {...}} | null}
// Each scene: its cue first (cheap); not the cue → cue null; over the budget or an exception → its main items as
// lookup_error (review F8: a3; b1 and b2 per target; c1), so a scene that could not be judged still counts.
export function observe(input, opts = {}) {
  const clock = opts.clock || (() => performance.now());
  const ctx = withMemoryStore(input.ctx) || {};
  const report = input.report || {}, sentReport = input.sentReport || report;
  const mem = ('mem' in ctx ? ctx.mem : ctx.store?.mem()) || null;
  // the incremental per-index state first, outside the budget (R1): a long record's first call is slow once, not lost
  const tPrep = clock();
  let S = null, prepErr = null;
  try { S = ctx.store ? observationState(ctx.store) : null; } catch (e) { prepErr = String(e?.message || e).slice(0, 160); }
  const t0 = clock(), budget = opts.budgetMs ?? DEFAULTS.budgetMs;
  const over = () => clock() - t0 > budget;
  const I = {
    member: input.member, report, sentReport, search: input.search || null, game: ctx.game || input.game || null, mem: opts.freeze ? frozenCopy(mem) : mem, S,
    play: ctx.play, worldDir: ctx.dir ? path.dirname(ctx.dir) : null, nowSec: input.nowSec ?? Date.now() / 1000, nowMs: Date.now(),
    selCut: !!input.selLog?.switches?.cut,
  };
  const F = firstInput({ sentReport, facts: input.facts, index: input.index, prefetched: input.prefetched });
  const origLines = reportLines(report);
  const line = {
    v: 2, t: new Date().toISOString(), world: input.world, member: input.member, report_id: input.reportId, goal_rev: input.goalRev, trigger: report.wake?.trigger ?? null,
    play_s: ctx.play != null ? r1(ctx.play) : null, play_hours_report: report.recent?.experience?.play_hours ?? null,
    sess: S ? S.lastSess : null, conn: S ? { n: S.seg, by: S.hasEnd ? 'session_end' : 'session_start' } : null,
    report_chars: JSON.stringify(report).length, sent_chars: JSON.stringify(sentReport).length,
    turn_hash: input.baseTurn != null ? crypto.createHash('sha256').update(input.baseTurn).digest('hex').slice(0, 16) : null, turn_chars: input.baseTurn != null ? input.baseTurn.length : null,
    select: input.selLog ? { cut: !!input.selLog.switches?.cut, facts: !!input.selLog.switches?.facts, cuts: (input.selLog.cuts || []).map((c) => `${c.list} ${c.n}→${c.m}`) } : { on: false },
    a_report_rule: opts.aReportFixed ? 'post_fix' : 'pre_fix', backend: ['files'], db: null, prep_ms: 0, ms: 0, events: S ? S.events : null, scenes: [], err: prepErr ? `prep: ${prepErr}` : null,
  };
  const pub = (cue) => { if (!cue || typeof cue !== 'object') return cue; const o = { ...cue }; delete o._all; delete o._rep; return o; };
  const SCENES = [
    { scene: 'a', cue: () => cueA(report), body: () => sceneA(I, F, origLines, opts), fail: (why) => [{ id: 'a3', status: 'lookup_error', why }] },
    { scene: 'b', cue: () => cueB(I, F), body: (cue) => sceneB(I, F, over, cue), fail: (why, cue) => cue._all.flatMap((t) => failB(t, why)) },
    { scene: 'c', cue: () => cueC(I), body: (cue) => sceneC(I, F, over, cue), fail: (why) => [{ id: 'c1', session: 'same', status: 'lookup_error', why }] },
  ];
  for (const sc of SCENES) {
    let cue;
    try { cue = sc.cue(); } catch (e) { line.err = (line.err ? line.err + ' | ' : '') + `${sc.scene} cue: ${String(e?.message || e).slice(0, 160)}`; line.scenes.push({ scene: sc.scene, cue: 'unknown', items: [{ status: 'lookup_error', why: 'exception' }] }); continue; }
    if (!cue) { line.scenes.push({ scene: sc.scene, cue: null }); continue; }
    if (over()) { line.scenes.push({ scene: sc.scene, cue: pub(cue), items: sc.fail('budget', cue) }); continue; }
    try { line.scenes.push({ scene: sc.scene, cue: pub(cue), items: sc.body(cue) }); }
    catch (e) { line.err = (line.err ? line.err + ' | ' : '') + `${sc.scene}: ${String(e?.message || e).slice(0, 160)}`; line.scenes.push({ scene: sc.scene, cue: pub(cue), items: sc.fail('exception', cue) }); }
  }
  if (opts.sqlite) {
    line.backend.push('sqlite');
    try {
      const side = opts.sqlite.reader ? sqliteSide(opts.sqlite.reader, input.member, line.scenes, over) : { db: opts.sqlite.db, err: true };
      line.db = side.db;
      if (side.db) attachSqlite(line.scenes, side, I.game);
    } catch (e) { line.db = { ok: false, why: 'read', detail: String(e?.message || e).slice(0, 120) }; }
  }
  line.prep_ms = r1(t0 - tPrep);
  line.ms = r1(clock() - t0);
  if (opts.freeze) line.test_frozen = Object.isFrozen(report) && Object.isFrozen(sentReport)
    && (I.mem == null || Object.isFrozen(I.mem)) && (I.search == null || Object.isFrozen(I.search));
  return line;
}

// ---------------------------------------------------------------- the switch, the SQLite module, the log
// cfg: the bridge config (nonSpeechObserve, aiPlayers); logsDir: logs/. importDb / memdbUrl / clock: for the tests.
export function createNsObserve({ cfg = {}, logsDir = null, importDb = (u) => import(u), memdbUrl = new URL('./memdb.mjs', import.meta.url).href, clock = null, freeze = process.env.AI_BRIDGE_NSOBS_FREEZE === '1' } = {}) {
  const conf = () => ({ ...DEFAULTS, ...(cfg.nonSpeechObserve && typeof cfg.nonSpeechObserve === 'object' ? cfg.nonSpeechObserve : {}) });
  const marked = () => !!logsDir && fs.existsSync(path.join(logsDir, MARK));
  const markedOff = () => !!logsDir && fs.existsSync(path.join(logsDir, MARK_OFF));
  const memsqlOn = () => !!cfg.aiPlayers && !fs.existsSync(path.join(cfg.aiPlayers, MEMSQL_OFF_MARK));
  let mod = null, modErr = null;
  const readers = new Map();
  const api = {
    on: () => !markedOff() && (conf().on === true || marked()),
    status: () => ({ ...conf(), mark: marked(), mark_off: markedOff(), memsql: memsqlOn(), memdb: mod ? 'loaded' : modErr ? `not loaded (${modErr})` : 'not loaded' }),
    // before judge(), while on: the SQLite reader module, once (not with AIPlayers/memsql.off)
    async prepare() {
      if (mod || modErr || !memsqlOn()) return;
      try { mod = await importDb(memdbUrl); } catch (e) { modErr = String(e?.code || e?.message || e).slice(0, 80); }
    },
    judge(input) {
      const c = conf();
      let sqlite = null;
      if (memsqlOn()) {
        if (!mod) sqlite = { db: { ok: false, why: modErr ? 'no_module' : 'not_loaded', detail: modErr || undefined } };
        else {
          // review R4: a reader that cannot be made is a lookup error of this line, never a lost line
          try {
            const w = String(input.world || '');
            if (!readers.has(w)) readers.set(w, new mod.MemDbReader(mod.memDbPath(cfg.aiPlayers, w), { expect: { world: w } }));
            sqlite = { reader: readers.get(w) };
          } catch (e) { sqlite = { db: { ok: false, why: 'reader', detail: String(e?.message || e).slice(0, 120) } }; }
        }
      }
      const I = freeze ? { ...input, report: frozenCopy(input.report), sentReport: frozenCopy(input.sentReport), search: frozenCopy(input.search) } : input;
      let line;
      try { line = observe(I, { aReportFixed: c.aReportFixed === true, budgetMs: Number(c.budgetMs) > 0 ? Number(c.budgetMs) : DEFAULTS.budgetMs, clock: clock || undefined, sqlite, freeze }); }
      catch (e) { line = { v: 2, t: new Date().toISOString(), world: input.world, member: input.member, report_id: input.reportId, trigger: input.report?.wake?.trigger ?? null, scenes: [], err: `observe: ${String(e?.message || e).slice(0, 200)}` }; }
      return line;
    },
    // a call the scenes could not be judged for (no memory context): one line, so the misses are counted
    skipLine(input, why) { return { v: 2, t: new Date().toISOString(), world: input.world, member: input.member, report_id: input.reportId, goal_rev: input.goalRev, trigger: input.report?.wake?.trigger ?? null, skip: why, scenes: [], err: null }; },
    // after the loop: what went to the CLI and what came back (input-free values already at hand, design 6.1). t_end: when
    // the decision ended, beside recall.jsonl's t (review F6)
    write(line, { loop = null, answer = null, error = null } = {}) {
      if (!line || !logsDir) return;
      const out = { ...line, t_end: new Date().toISOString(), sent: !!loop && loop.calls.length > 0, outcome: { decision: answer?.decision ?? null, goal: answer?.goal ?? null, plan: answer?.plan ?? null, order: answer?.order ?? null, calls: loop ? loop.calls.length : 0, rounds: loop ? loop.rounds.length : 0, error: error || null } };
      try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify(out) + '\n'); } catch { /* never stops a decision */ }
    },
  };
  return api;
}
