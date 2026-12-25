// fail-recheck.mjs — ask once about the member's still-applicable failures missing from this decision's prompt.
// Farm steps use tile and ground evidence. Named facility steps use live NoPath identities and later confirmed access.
// Both include the host's words the member followed and any correction whose success can be attributed to it.
import fs from 'node:fs';
import path from 'node:path';
import { answerFields, composeTurn, firstJson, lastCallSec } from './recall-loop.mjs';
import { takeFields } from './lasting.mjs';
import { shape, goalShape } from './protocol.mjs';
import { readFarmPlots } from './memstore.mjs';
import { clockRel } from './memrender.mjs';
import { isSideBundle } from './sidefacts.mjs';
import { readGoalFacts } from './goalfacts.mjs';
import { itemName, planSteps } from './memderive.mjs';
export { itemName, planSteps };

const FARMISH = (w) => !w || w === 'farm' || w === 'tiles';
export const LIMITS = { perStep: 2, perDecision: 3, tilesShown: 3, unresolved: 2 };
const MODE_KO = { plant: '씨앗 심기', hoe: '밭 일구기', water: '물 주기', harvest: '수확', fill: '물 채우기' };
const WM_GROUND_MISMATCH = 22, WM_NO_STAND = 23;
const NO_STAND_MODES = new Set(['plant', 'water', 'hoe', 'harvest']);

// Read persistent farm rows (GroundMismatch=22, NoStand=23) from way-memory.json (WayMemoryRows v1).
// Returns null if missing or invalid; never throws. Ground names are extracted as strings from blocks[i].
export function readWayMemory(dir) {
  if (!dir) return null;
  const f = path.join(dir, 'way-memory.json');
  try {
    if (!fs.existsSync(f)) return null;
    const d = JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, ''));
    if (!d || d.version !== 1 || !Array.isArray(d.id)) return null;
    const out = [];
    let gi = 0;
    for (let i = 0; i < d.id.length; i++) {
      const gn = d.groundN?.[i] || 0;
      const gStart = gi;
      gi += gn * 3;
      const reason = d.reason?.[i] || 0;
      if (reason !== WM_GROUND_MISMATCH && reason !== WM_NO_STAND) continue;
      const kind = d.kind?.[i] || 0;
      const blocks = String(d.blocks?.[i] || '');
      const words = String(d.words?.[i] || '');
      let tiles = [];
      if (reason === WM_GROUND_MISMATCH) {
        const gm = blocks.match(/^([A-Za-z][A-Za-z0-9_]*)/);
        const groundName = gm ? gm[1] : '';
        if (gn > 0 && Array.isArray(d.ground)) {
          for (let k = 0; k < gn; k++) {
            const idx = gStart + k * 3;
            if (idx + 1 < d.ground.length) tiles.push([d.ground[idx], d.ground[idx + 1], groundName]);
          }
        } else if (kind === 2) {
          tiles.push([d.x?.[i] ?? 0, d.y?.[i] ?? 0, groundName]);
        }
      } else if (kind === 2) {
        tiles.push([d.x?.[i] ?? 0, d.y?.[i] ?? 0, '']);
      }
      if (!tiles.length) continue;
      out.push({
        id: d.id[i], reason, sub: reason === WM_GROUND_MISMATCH ? itemName(d.sub?.[i] || '') : '',
        tiles, firstUnix: d.firstUnix?.[i] || 0, lastUnix: d.lastUnix?.[i] || 0, count: d.count?.[i] || 1,
        blocks, words, released: !!d.released?.[i], releasedUnix: d.releasedUnix?.[i] || 0, releasedBy: String(d.releasedBy?.[i] || ''),
      });
    }
    return out;
  } catch { return null; }
}

function indexWayMem(wayMem) {
  if (!Array.isArray(wayMem)) return null;
  const gm = new Map(), ns = new Map();
  const put = (map, k, r) => {
    const prev = map.get(k);
    if (!prev || r.lastUnix > prev.lastUnix || (r.lastUnix === prev.lastUnix && r.id > prev.id)) map.set(k, r);
  };
  for (const r of wayMem) {
    if (r.reason === WM_GROUND_MISMATCH) {
      for (const t of r.tiles) put(gm, `${r.sub}|${t[0]},${t[1]}`, r);
    } else if (r.reason === WM_NO_STAND) {
      for (const t of r.tiles) put(ns, `${t[0]},${t[1]}`, r);
    }
  }
  return { rows: wayMem, gm, ns };
}

const facilityWhy = why => typeof why === 'string' ? why.replace(/[\u0000-\u001f]+/g, ' ') : '';
const facilityActs = new Set(['smelt.put', 'smelt.take', 'cook.put', 'cook.fill', 'cook.take', 'craft']);
const chestActs = new Set(['store', 'take']);
const maintainActs = new Set(['maintain.repair', 'maintain.reinforce', 'maintain.upgrade', 'maintain.salvage']);
const accessActs = new Set([...facilityActs, ...chestActs, ...maintainActs]);
const INT32_MIN = -0x80000000, INT32_MAX = 0x7fffffff;
const inInt32 = (n) => Number.isInteger(n) && n >= INT32_MIN && n <= INT32_MAX;

export function normalizeChestWhere(w) {
  if (typeof w !== 'string') return '';
  const m = /^chest:(?:[A-Za-z][A-Za-z0-9_]*@)?([+-]?\d+),([+-]?\d+)$/.exec(w);
  if (!m) return '';
  const x = Number(m[1]), y = Number(m[2]);
  return inInt32(x) && inInt32(y) ? `chest:${x},${y}` : '';
}
function parseChestCoords(w) {
  const norm = normalizeChestWhere(w);
  if (!norm) return null;
  const m = /^chest:(-?\d+),(-?\d+)$/.exec(norm);
  return m ? [+m[1], +m[2]] : null;
}
function stationKind(w) {
  if (typeof w !== 'string') return '';
  const m = /^station:([A-Za-z][A-Za-z0-9_]*)(?:@([+-]?\d+),([+-]?\d+))?$/.exec(w);
  return m ? m[1] : '';
}
function maintainStationFor(mode) {
  if (mode === 'repair' || mode === 'reinforce' || mode === 'salvage') return 'SalvageAndRepairStation';
  if (mode === 'upgrade') return 'UpgradeForge';
  return '';
}

const facilityAct = s => s.do === 'craft' && !s.mode ? 'craft' : `${s.do}.${s.mode}`;
const facilityWork = s => `${facilityAct(s)}|${s.item}|${s.second || ''}`;
const facilityKey = s => `${facilityWork(s)}|${s.where}`;
function facilityStep(s) {
  const act = facilityAct(s);
  if (!facilityActs.has(act) || !s.item || (act === 'cook.put' && !s.second)) return false;
  const m = /^(station|pot):[A-Za-z][A-Za-z0-9_]*@(-?\d+),(-?\d+)$/.exec(s.where);
  return !!m && m[1] === (s.do === 'cook' ? 'pot' : 'station') &&
    m.slice(2).every(n => +n >= INT32_MIN && +n <= INT32_MAX);
}
function chestStep(s) {
  return !!s && (s.do === 'store' || s.do === 'take') && !s.mode && !!normalizeChestWhere(s.where);
}
function maintainStep(s) {
  if (!s || s.do !== 'maintain') return false;
  const kind = maintainStationFor(s.mode);
  if (!kind || typeof s.where !== 'string') return false;
  const m = /^station:([A-Za-z][A-Za-z0-9_]*)@([+-]?\d+),([+-]?\d+)$/.exec(s.where);
  return !!m && m[1] === kind && inInt32(Number(m[2])) && inInt32(Number(m[3]));
}
const accessStep = (s) => facilityStep(s) || chestStep(s) || maintainStep(s);
const placeWhere = (s) => chestStep(s) ? normalizeChestWhere(s.where) : s.where;
const placeKey = (s) => chestStep(s) ? `chest|${normalizeChestWhere(s.where)}` : `maintain|${s.where}`;

export function isPersistentFail(f, wayMem = null, noPathLive = null) {
  if (!f) return false;
  if (accessActs.has(f.act)) {
    const { wayId, wayAt } = f.state || {};
    return f.whyCode === 'approach_no_path' && !!facilityWhy(f.why).trim() && !!wayId && !!wayAt && !!noPathLive?.has([wayId, ...wayAt].join(','));
  }
  if (f._wayPersistent) return true;
  if (f.target?.type === 'area') {
    const okCode = !f.whyCode || f.whyCode === '0' || f.whyCode === 'area_done';
    const hasCut = ((f.state?.cutTiles?.length || 0) > 0) || ((f.state?.cutMore || 0) > 0);
    return okCode && hasCut;
  }
  if (!f.tile) return false;
  const ix = Array.isArray(wayMem) ? indexWayMem(wayMem) : wayMem;
  if (!ix) return false;
  const tk = `${f.tile[0]},${f.tile[1]}`;
  const ns = ix.ns.get(tk);
  if (ns && !ns.released) return true;
  if (f.act === 'farm.plant') {
    const seed = itemName(f.item) || itemName(f.stepItem);
    const gm = ix.gm.get(`${seed}|${tk}`);
    if (gm && !gm.released) return true;
  }
  return false;
}

// ---------------------------------------------------------------- steps

// Preserve plan indices when skipping incomparable or protocol-invalid steps.
export function answerSteps(answer) {
  const list = answer?.plan != null ? (Array.isArray(answer.plan) ? answer.plan : []) : answer?.goal && typeof answer.goal === 'object' ? [answer.goal] : [];
  return list.flatMap((g, i) => {
    if (typeof g?.do !== 'string') return [];
    if (['smelt', 'cook', 'craft'].includes(g.do) &&
        (typeof g.where !== 'string' || typeof g.item !== 'string' ||
         (g.mode !== undefined && typeof g.mode !== 'string') || (g.second !== undefined && typeof g.second !== 'string'))) return [];
    if (['store', 'take', 'maintain'].includes(g.do)) {
      const copy = structuredClone(g);
      if (goalShape(copy)) return [];
      const item = copy.item === 'null' ? '' : itemName(copy.item);
      const needsItem = copy.do === 'take' || (copy.do === 'maintain' && (copy.mode === 'reinforce' || copy.mode === 'upgrade' || (copy.mode === 'salvage' && !copy.slots && copy.from !== 'unused')));
      if (needsItem && !item) return [];
      const rawWhere = copy.where == null ? '' : String(copy.where);
      const where = (copy.do === 'store' || copy.do === 'take') ? (normalizeChestWhere(rawWhere) || rawWhere) : rawWhere;
      return [{ i, do: copy.do, mode: copy.mode == null ? '' : String(copy.mode), item, where }];
    }
    return [{ i, do: g.do, mode: g.mode == null ? '' : String(g.mode), item: itemName(g.item),
      ...(g.do === 'cook' && g.mode === 'put' ? { second: itemName(g.second) } : {}), where: g.where == null ? '' : String(g.where) }];
  });
}

const keyItem = (key) => { const k = String(key || ''); const i = k.indexOf(':'); return i < 0 ? '' : itemName(k.slice(i + 1)); };
const keyDo = (key) => String(key || '').split(':')[0];

// ---------------------------------------------------------------- the same work, the place

// Stage-1 facilities require an exact key, action and ordered items.
// Named chests and maintenance stations match by place identity. Farm steps compare mode and optional step item.
export function sameWork(step, f) {
  if (!step || !f) return false;
  if (facilityStep(step)) return facilityAct(step) === f.act && step.where === f.target?.where &&
    step.item === itemName(f.item) && (step.second || '') === itemName(f.second);
  if (chestStep(step)) {
    const w = normalizeChestWhere(step.where);
    return !!w && chestActs.has(f.act) && w === normalizeChestWhere(f.target?.where);
  }
  if (maintainStep(step)) return maintainActs.has(f.act) && step.where === f.target?.where;
  if (!step.mode || f.act !== `farm.${step.mode}`) return false;
  return step.item ? itemName(f.item) === step.item || itemName(f.stepItem) === step.item : !itemName(f.stepItem);
}
const workOf = (f) => `${f.act}|${itemName(f.stepItem) || (f.target?.type === 'area' ? itemName(f.item) : '')}`;

// the mod's where rule (AIFarm.InWhere) over the ledger: farm / tiles / none = a plot of the ledger (plots: Set "x,y"; null: not known)
export function inWhere(x, y, where, plots) {
  const w = String(where || '');
  if (FARMISH(w)) return !!plots && plots.has(`${x},${y}`);
  let m;
  if ((m = w.match(/^tile:([+-]?\d+),([+-]?\d+)$/))) {
    const tx = Number(m[1]), ty = Number(m[2]);
    return inInt32(tx) && inInt32(ty) && x === tx && y === ty;
  }
  if ((m = w.match(/^rect:([+-]?\d+),([+-]?\d+),([+-]?\d+),([+-]?\d+)$/))) {
    const [x1, y1, x2, y2] = m.slice(1).map(Number);
    return inInt32(x1) && inInt32(y1) && inInt32(x2) && inInt32(y2) &&
      x >= Math.min(x1, x2) && x <= Math.max(x1, x2) && y >= Math.min(y1, y2) && y <= Math.max(y1, y2);
  }
  if (w.startsWith('region:')) return (`;${w.slice(7)};`).includes(`;${x},${y};`);
  return false;
}
const whereKey = (w) => (FARMISH(w) ? 'farm' : String(w));
const sameWhere = (a, b) => whereKey(a) === whereKey(b);

// a failure's tiles [[x, y, ground]]: a range's tiles left out for their ground (a range failure for the ground only: why_code "0",
// "area_done" or none — a step that could not be done for another cause has no tile), else the target tile with its ground
export function failTiles(f) {
  if (f.target?.type === 'area') return f.whyCode && f.whyCode !== '0' && f.whyCode !== 'area_done' ? [] : (f.state?.cutTiles || []).map((t) => [t[0], t[1], t[2] || '']);
  return f.tile ? [[f.tile[0], f.tile[1], f.state?.tileset || '']] : [];
}

// ---------------------------------------------------------------- the records read once per decision

// rows in their order (pos), the runs' segments (one per goal_start / goal_continue: its where and mode — written on the line, or for an
// older line taken from the plan_result of the report its source names), the open run
export function readRecords(store) {
  const rows = store.rows();
  const pos = new Map(); rows.forEach((r, i) => pos.set(r, i));
  const ends = new Map(), segments = new Map(), segs = [], plansBy = new Map();
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i];
    if (r.kind === 'goal_end' && r.run) ends.set(r.run, i);
    if (r.kind === 'plan_result') { const k = `${r.sess}#${r.report}`; if (!plansBy.has(k)) plansBy.set(k, []); plansBy.get(k).push(i); }
  }
  const startsBy = new Map();   // sess|source|key -> how many goal_starts so far (the k-th run of a report takes its k-th step of that key)
  const last = new Map();       // run -> its latest segment
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i];
    if (r.kind !== 'goal_start' && r.kind !== 'goal_continue') continue;
    if (keyDo(r.key) !== 'farm') {
      if (['smelt', 'cook', 'craft', 'store', 'take', 'maintain'].includes(keyDo(r.key))) {
        if (!segments.has(r.run)) segments.set(r.run, []);
        segments.get(r.run).push(i);
      }
      continue;
    }
    let where = typeof r.where === 'string' ? r.where : null, mode = typeof r.mode === 'string' ? r.mode : null, how = where != null ? 'line' : '';
    if (where == null) {
      const m = String(r.source || '').match(/#(\d+)$/);
      const sk = `${r.sess}|${r.source}|${r.key}`, k = startsBy.get(sk) || 0;
      if (r.kind === 'goal_start') startsBy.set(sk, k + 1);
      const cand = m ? (plansBy.get(`${r.sess}#${+m[1]}`) || []) : [];
      // the plan_result of that report nearest to this line (it may be written just after the goal_start)
      const pi = cand.length ? cand.reduce((a, b) => (Math.abs(b - i) < Math.abs(a - i) ? b : a)) : -1;
      if (pi >= 0) {
        const steps = planSteps(rows[pi].goal).filter((s) => s.do === 'farm' && s.item === keyItem(r.key) && (mode == null || s.mode === mode));
        if (steps.length) { const s = steps[Math.min(k, steps.length - 1)]; where = s.where; mode = mode ?? s.mode; how = 'plan'; }
      }
      if (where == null && r.kind === 'goal_continue' && last.has(r.run)) { const p = last.get(r.run); where = p.where; mode = mode ?? p.mode; how = 'before'; }
    }
    const seg = { run: r.run, sess: r.sess, pos: i, where: where ?? null, mode: mode || '', item: keyItem(r.key), how, end: -1, completed: false };
    if (last.has(r.run)) last.get(r.run).end = i;
    last.set(r.run, seg); segs.push(seg);
  }
  for (const s of segs) {
    if (s.end >= 0) continue;   // a later segment of the same run took over
    const e = ends.get(s.run);
    if (e == null) continue;
    s.end = e;
    const u = store.run(s.run);
    s.completed = u?.outcome === 'completed';
  }
  let open = null;
  for (let i = rows.length - 1; i >= 0; i--) if (rows[i].kind === 'goal_start') { if (!ends.has(rows[i].run)) open = rows[i].run; break; }
  return { rows, pos, segs, open, ends, segments, plansBy };
}

// ---------------------------------------------------------------- stale

function wmLiveMore(f, tiles, cutMore, wm, plots, ix, p) {
  if (cutMore <= 0) return 0;
  if (!wm || !plots) return cutMore;
  const seed = itemName(f.item) || itemName(f.stepItem);
  const listed = new Set(tiles.map((t) => `${t[0]},${t[1]}`));
  const fWhere = f.target?.where || '';
  const ft = f.t || 0;
  const actKey = `${f.act}|${itemName(f.item)}`;
  const extra = new Set();
  for (const r of wm.rows || []) {
    if (r.released || r.reason !== WM_GROUND_MISMATCH || r.sub !== seed) continue;
    if (ft > 0) {
      if (r.lastUnix > 0 && r.lastUnix < ft - 2) continue;
      if (r.firstUnix > 0 && r.firstUnix > ft + 2) continue;
    }
    for (const t of r.tiles || []) {
      const tk = `${t[0]},${t[1]}`;
      if (listed.has(tk) || extra.has(tk)) continue;
      if (!inWhere(t[0], t[1], fWhere, plots)) continue;
      if (ix && (ix.done.get(`${actKey}|${tk}`) ?? -1) > p) continue;
      const g = ix?.ground.get(tk);
      if (g && g.pos > p && t[2] && g.g !== t[2]) continue;
      extra.add(tk);
    }
  }
  return Math.min(cutMore, extra.size);
}

// A later run reaching the same facility clears the access failure regardless of action or item.
// Farm evidence per tile: done there since by the same work (a: an ok tile of a later
// run's acts), its ground changed since (b: the latest ground record of that tile — a ground fix, a later act's reading — is after p and
// says another ground); for the whole failure, the same work done at the same where without a failure of it in between (c). Reads the
// indexes records() made, so one failure costs its tiles. -> {live: [[x,y,g]], changed: [{x,y,from,to}], doneThere, stale, unknownMore}
export function staleOf(rec, f, p, wayMem = null, plots = null) {
  if (accessActs.has(f.act)) {
    const end = rec.ends.get(f.run);
    const w = chestActs.has(f.act) ? normalizeChestWhere(f.target?.where) : f.target?.where;
    return { stale: !f.run || !w || end == null || end <= p || (rec.ix.reached.get(w) ?? -1) > end,
      live: [], changed: [], unknownMore: 0 };
  }
  const tiles = failTiles(f), ix = rec.ix;
  const wm = Array.isArray(wayMem) ? indexWayMem(wayMem) : wayMem;
  const live = [], changed = [];
  const seed = itemName(f.item) || itemName(f.stepItem);
  for (const t of tiles) {
    const tk = `${t[0]},${t[1]}`;
    if ((ix.done.get(`${f.act}|${itemName(f.item)}|${tk}`) ?? -1) > p) continue;
    const g = ix.ground.get(tk);
    if (g && g.pos > p && t[2] && g.g !== t[2]) { changed.push({ x: t[0], y: t[1], from: t[2], to: g.g }); continue; }
    if (wm) {
      if (f.act === 'farm.plant') {
        const wr = wm.gm.get(`${seed}|${tk}`);
        if (wr && wr.released && wr.releasedBy === 'ground' && wr.releasedUnix >= (f.t || 0)) {
          changed.push({ x: t[0], y: t[1], from: t[2], to: '다른 땅' });
          continue;
        }
      }
      const nsr = wm.ns.get(tk);
      if (nsr && nsr.released && nsr.releasedBy === 'map' && nsr.releasedUnix >= (f.t || 0)
        && (f.whyCode === 'no_stand' || String(f.why || '').includes('옆에 설 칸 없음'))) {
        continue;
      }
    }
    live.push(t);
  }
  const doneThere = (ix.clean.get(`${workOf(f)}|${whereKey(f.target?.where)}`) ?? -1) > p;
  const cutMore = f.target?.type === 'area' ? f.state?.cutMore || 0 : 0;
  const unknownMore = wmLiveMore(f, tiles, cutMore, wm, plots, ix, p);
  const stale = doneThere || (tiles.length > 0 && live.length === 0 && unknownMore === 0);
  return { live, changed, doneThere, stale, unknownMore };
}

// ---------------------------------------------------------------- the host chain

function acceptedSteps(rec, start, group = null) {
  const report = start.source?.match?.(/#(\d+)$/)?.[1];
  if (!report || start.source !== `llm:${rec.store.member}#${report}`) return [];
  const indices = rec.plansBy.get(`${start.sess}#${report}`) || [];
  const kDo = keyDo(start.key), kItem = keyItem(start.key);
  return indices.map(i => rec.rows[i]).filter(p => p.result === 'accepted' && p.decision === 'set')
    .flatMap(p => planSteps(p.goal))
    .filter(s => group?.placeOnly
      ? s.do === kDo && (!s.item || !kItem || s.item === kItem)
      : s.do === kDo && s.item === kItem);
}

// Ensures a run's confirmed work belongs uniquely to one named step in the final segment.
function attributable(rec, starts, sum, run, group) {
  if (rec.rows[starts[0]].kind !== 'goal_start' || (run.resets ?? 0) !== starts.length - 1) return false;
  if (group?.placeOnly) {
    const normOkWhere = group.placeKind === 'chest' ? normalizeChestWhere(sum.where) : sum.where;
    if (!normOkWhere) return false;
    const okKind = group.placeKind === 'maintain' ? stationKind(normOkWhere) : '';
    const possible = (s) => {
      if (group.placeKind === 'chest') {
        if (s.do !== 'store' && s.do !== 'take') return false;
        return chestStep(s) ? normalizeChestWhere(s.where) === normOkWhere : true;
      }
      if (s.do !== 'maintain' || s.mode === 'recover') return false;
      if (s.mode && `maintain.${s.mode}` !== sum.act) return false;
      if (maintainStep(s)) return s.where === normOkWhere;
      return !s.where || s.where === `station:${okKind}`;
    };
    for (const pos of starts.slice(0, -1)) {
      const steps = acceptedSteps(rec, rec.rows[pos], group);
      if (!steps.length || steps.some(possible)) return false;
    }
    const candidates = acceptedSteps(rec, rec.rows[starts.at(-1)], group).filter(possible);
    if (candidates.length !== 1) return false;
    const only = candidates[0];
    return group.placeKind === 'chest'
      ? chestStep(only) && normalizeChestWhere(only.where) === normOkWhere
      : maintainStep(only) && only.where === normOkWhere;
  }
  const possible = s => (!s.where || s.where === sum.where) && (!s.mode || facilityAct(s) === sum.act);
  for (const pos of starts.slice(0, -1)) {
    const steps = acceptedSteps(rec, rec.rows[pos]);
    if (!steps.length || steps.some(possible)) return false;
  }
  const candidates = acceptedSteps(rec, rec.rows[starts.at(-1)]).filter(possible);
  return candidates.length === 1 && candidates[0].where === sum.where && facilityWork(candidates[0]) === group.work;
}

function facilitySuccess(rec, group, after, plan = null, step = null) {
  const isPlace = !!group.placeOnly;
  const gKind = isPlace && group.placeKind === 'maintain' ? stationKind(group.where) : '';
  const sameDomainDo = (d) => group.placeKind === 'chest' ? (d === 'store' || d === 'take') : d === 'maintain';
  for (const [run, starts] of rec.segments) {
    const pos = starts.at(-1), start = rec.rows[pos], end = rec.ends.get(run);
    if (pos <= after || end == null || end <= pos) continue;
    const u = rec.store.run(run);
    if (isPlace) {
      if (!sameDomainDo(keyDo(start.key))) continue;
      if (plan) {
        if (u?.outcome !== 'completed' || rec.rows[end].sess !== plan.sess
            || start.sess !== plan.sess || start.source !== `llm:${rec.store.member}#${plan.report}`
            || keyDo(start.key) !== step.do) continue;
        const kItem = keyItem(start.key);
        if (step.item && kItem && kItem !== step.item) continue;
      }
      const stepWhere = step ? placeWhere(step) : '';
      const ok = u?.acts?.find((a) => {
        if (a.okUnknown || !(a.ok > 0)) return false;
        if (group.placeKind === 'chest') {
          if (!chestActs.has(a.act)) return false;
          const w = normalizeChestWhere(a.where);
          return !!w && w !== group.where && (!stepWhere || w === stepWhere);
        }
        if (!maintainActs.has(a.act)) return false;
        const w = a.where || '';
        return !!w && w !== group.where && stationKind(w) === gKind && (!stepWhere || w === stepWhere);
      });
      if (!ok) continue;
      if (plan && !attributable(rec, starts, ok, u, group)) continue;
      const okWhere = group.placeKind === 'chest' ? normalizeChestWhere(ok.where) : ok.where;
      return { run, end, where: okWhere, completed: u.outcome === 'completed', facility: true };
    }
    if (plan && (u?.outcome !== 'completed' || rec.rows[end].sess !== plan.sess
        || start.sess !== plan.sess || start.source !== `llm:${rec.store.member}#${plan.report}`
        || keyDo(start.key) !== step.do || keyItem(start.key) !== step.item)) continue;
    const ok = u?.acts?.find(a => a.act === group.act && itemName(a.item) === group.item && a.where !== group.where &&
      a.where && (!step || step.where === a.where) && !a.okUnknown && a.ok > 0);
    if (!ok || !attributable(rec, starts, ok, u, group)) continue;
    return { run, end, where: ok.where, completed: u.outcome === 'completed', facility: true };
  }
  return null;
}

// Followed host words require a matching order and accepted set in the same session.
// A correction needs success elsewhere. Keep unresolved links up to the first correction.
export function hostChain(rec, group, plots) {
  const p0 = group.first, s0 = rec.rows[p0].sess, work = group.work, tiles = group.tiles;
  const otherPlace = (where) => {
    if (group.placeOnly) {
      if (group.placeKind === 'chest') { const w = normalizeChestWhere(where); return !!w && w !== group.where; }
      return !!where && where !== group.where && stationKind(where) === stationKind(group.where);
    }
    return tiles.length ? !tiles.some((t) => inWhere(t[0], t[1], where, plots)) : !sameWhere(where, group.where);
  };
  const stepWork = (s) => {
    if (group.placeOnly) {
      if (group.placeKind === 'chest') return chestStep(s);
      return maintainStep(s) && stationKind(s.where) === stationKind(group.where);
    }
    return group.facility ? facilityStep(s) && facilityWork(s) === work : s.do === 'farm' && `farm.${s.mode}|${s.item}` === work;
  };
  // the segments of that answer: started after its plan_result, or between the order and the plan_result (the mod writes the goal_start
  // of the run the answer set just before its plan_result) — of the plan_result's run when it carries one
  const doneAt = (at, pr, run, where) => rec.segs.find((s) => (s.pos > pr || (s.pos > at && (!run || s.run === run))) && s.completed && s.where != null && s.where === where && `farm.${s.mode}|${s.item}` === work);
  const fixed = [], followed = [];
  for (let i = p0 + 1; i < rec.rows.length; i++) {
    const o = rec.rows[i];
    if (o.kind !== 'order' || o.sess !== s0 || o.now !== '따름') continue;
    let c = -1;
    for (let j = i - 1; j > p0; j--) { const h = rec.rows[j]; if (h.kind === 'chat' && h.role === 'host' && h.sess === s0 && h.text === o.text) { c = j; break; } }
    if (c < 0) continue;
    let pr = -1;
    for (let j = i + 1; j < rec.rows.length; j++) { const q = rec.rows[j]; if (q.kind === 'plan_result' && q.sess === s0 && q.report === o.report) { pr = j; break; } }
    if (pr < 0) continue;
    const plan = rec.rows[pr];
    if (plan.result !== 'accepted' || plan.decision !== 'set') continue;
    const steps = planSteps(plan.goal).filter(stepWork);
    if (!steps.length) continue;
    const link = { chat: rec.rows[c], order: o, plan, step: null, seg: null, at: i };
    for (const s of steps) if (otherPlace(s.where)) { const seg = group.facility ? facilitySuccess(rec, group, i, plan, s) : doneAt(i, pr, plan.run, s.where); if (seg) { link.step = s; link.seg = seg; break; } }
    if (link.seg) fixed.push(link); else followed.push(link);
  }
  const first = fixed.length ? fixed.reduce((a, b) => (a.seg.end <= b.seg.end ? a : b)) : null;
  const until = first ? first.seg.end : Infinity;
  const open = followed.filter((l) => l.at < until).slice(-LIMITS.unresolved);
  let doneElse = null;
  // a segment that ended completed, or whose run did that work there (an ok tile of its acts at that where)
  const okThere = (sg) => (rec.store?.run(sg.run)?.acts || []).some((a) => a.act === `farm.${sg.mode}` && itemName(a.item) === (sg.item || itemName(a.item)) && a.where === sg.where && a.ok > 0);
  if (!first) doneElse = group.facility ? facilitySuccess(rec, group, p0) : rec.segs.find((s) => s.pos > p0 && s.where != null && `farm.${s.mode}|${s.item}` === work && otherPlace(s.where) && (s.completed || okThere(s))) || null;
  return { fixed: first, open, doneElse };
}

// ---------------------------------------------------------------- team time index & lightweight peer scan

function createTimeIx() {
  return { reachedT: new Map(), doneT: new Map(), doneTileT: new Map(), groundT: new Map() };
}

function maxSet(map, k, t) {
  if (t > 0 && (map.get(k) ?? 0) < t) map.set(k, t);
}

function noteGroundT(groundT, x, y, g, t, isFix = false) {
  if (!(t > 0) || !inInt32(x) || !inInt32(y)) return;
  const tk = `${x},${y}`;
  let entry = groundT.get(tk);
  if (!entry) { entry = { fixT: 0, grounds: new Map() }; groundT.set(tk, entry); }
  if (isFix && t > entry.fixT) entry.fixT = t;
  if (g && (entry.grounds.get(g) ?? 0) < t) entry.grounds.set(g, t);
}

function noteGroundPos(groundMap, x, y, g, pos, isFix = false) {
  if (!inInt32(x) || !inInt32(y)) return;
  const tk = `${x},${y}`;
  let entry = groundMap.get(tk);
  if (!entry) { entry = { fixPos: -1, grounds: new Map() }; groundMap.set(tk, entry); }
  if (isFix && pos > entry.fixPos) entry.fixPos = pos;
  if (g && (entry.grounds.get(g) ?? -1) < pos) entry.grounds.set(g, pos);
}

function indexRowIntoTimeIx(timeIx, r, store) {
  if (r.kind === 'act') {
    if (accessActs.has(r.act)) return;
    if (r.act === 'farm.groundfix' && r.res === 'ok' && r.t > 0 && Array.isArray(r.tile)) {
      noteGroundT(timeIx.groundT, r.tile[0], r.tile[1], r.state?.tileset || '', r.t, true);
    }
    if (r.t > 0 && Array.isArray(r.tile) && r.state?.tileset && (r.res === 'ok' || r.target?.type !== 'area')) {
      noteGroundT(timeIx.groundT, r.tile[0], r.tile[1], r.state.tileset, r.t, false);
    }
    if (r.t > 0 && Array.isArray(r.state?.cutTiles)) {
      for (const t of r.state.cutTiles) {
        if (Array.isArray(t) && t[2]) noteGroundT(timeIx.groundT, t[0], t[1], t[2], r.t, false);
      }
    }
    return;
  }
  if (r.kind === 'goal_end' && r.run) {
    const u = store.run(r.run);
    const t0 = u?.t0 > 0 ? u.t0 : 0;
    if (!(t0 > 0) || !Array.isArray(u?.acts)) return;
    for (const a of u.acts) {
      if (accessActs.has(a.act)) {
        if (!a.okUnknown && a.ok > 0) {
          const w = chestActs.has(a.act) ? normalizeChestWhere(a.where) : a.where;
          if (w) maxSet(timeIx.reachedT, w, t0);
        }
        continue;
      }
      if (a.act === 'farm.groundfix') {
        if (!a.okUnknown && a.ok > 0 && Array.isArray(a.tiles)) {
          const inv = a.invalidTiles?.length ? new Set(a.invalidTiles) : null;
          for (let k = 0; k < a.tiles.length; k++) {
            if (inv?.has(k)) continue;
            const t = a.tiles[k];
            if (Array.isArray(t)) noteGroundT(timeIx.groundT, t[0], t[1], t[2] || '', t0, true);
          }
        }
        continue;
      }
      if (typeof a.act === 'string' && a.act.startsWith('farm.') && !a.okUnknown && a.ok > 0 && Array.isArray(a.tiles)) {
        const inv = a.invalidTiles?.length ? new Set(a.invalidTiles) : null;
        const item = itemName(a.item);
        for (let k = 0; k < a.tiles.length; k++) {
          if (inv?.has(k)) continue;
          const t = a.tiles[k];
          if (Array.isArray(t) && inInt32(t[0]) && inInt32(t[1])) {
            const tk = `${t[0]},${t[1]}`;
            maxSet(timeIx.doneT, `${a.act}|${item}|${tk}`, t0);
            maxSet(timeIx.doneTileT, tk, t0);
          }
        }
      }
    }
  }
}

export function scanPeerRecords(store) {
  const rows = store.rows();
  const ends = new Map();
  let open = null;
  for (let i = rows.length - 1; i >= 0; i--) {
    const r = rows[i];
    if (r.kind === 'goal_end' && r.run && !ends.has(r.run)) ends.set(r.run, i);
  }
  for (let i = rows.length - 1; i >= 0; i--) {
    if (rows[i].kind === 'goal_start') {
      if (!ends.has(rows[i].run)) open = rows[i].run;
      break;
    }
  }
  const failPos = [];
  const reached = new Map(), done = new Map(), doneTile = new Map(), ground = new Map();
  const timeIx = createTimeIx();
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i];
    if (r.kind === 'act') {
      if (r.res === 'fail' && r.run && r.run !== open) {
        const end = ends.get(r.run);
        if (end != null && end > i) failPos.push(i);
      }
      if (!accessActs.has(r.act)) {
        if (r.act === 'farm.groundfix' && r.res === 'ok' && Array.isArray(r.tile)) {
          noteGroundPos(ground, r.tile[0], r.tile[1], r.state?.tileset || '', i, true);
        }
        if (Array.isArray(r.tile) && r.state?.tileset && (r.res === 'ok' || r.target?.type !== 'area')) {
          noteGroundPos(ground, r.tile[0], r.tile[1], r.state.tileset, i, false);
        }
        for (const t of r.state?.cutTiles || []) {
          if (Array.isArray(t) && t[2]) noteGroundPos(ground, t[0], t[1], t[2], i, false);
        }
      }
      indexRowIntoTimeIx(timeIx, r, store);
    } else if (r.kind === 'goal_end' && r.run) {
      const u = store.run(r.run);
      for (const a of u?.acts || []) {
        if (accessActs.has(a.act)) {
          const w = chestActs.has(a.act) ? normalizeChestWhere(a.where) : a.where;
          if (w && !a.okUnknown && a.ok > 0) reached.set(w, i);
          continue;
        }
        if (a.act === 'farm.groundfix') {
          if (!a.okUnknown && a.ok > 0 && Array.isArray(a.tiles)) {
            const inv = a.invalidTiles?.length ? new Set(a.invalidTiles) : null;
            for (let k = 0; k < a.tiles.length; k++) {
              if (inv?.has(k)) continue;
              const t = a.tiles[k];
              if (Array.isArray(t)) noteGroundPos(ground, t[0], t[1], t[2] || '', i, true);
            }
          }
          continue;
        }
        if (typeof a.act === 'string' && a.act.startsWith('farm.') && !a.okUnknown && a.ok > 0 && Array.isArray(a.tiles)) {
          const inv = a.invalidTiles?.length ? new Set(a.invalidTiles) : null;
          const item = itemName(a.item);
          for (let k = 0; k < a.tiles.length; k++) {
            if (inv?.has(k)) continue;
            const t = a.tiles[k];
            if (Array.isArray(t) && inInt32(t[0]) && inInt32(t[1])) {
              const tk = `${t[0]},${t[1]}`;
              done.set(`${a.act}|${item}|${tk}`, i);
              doneTile.set(tk, i);
            }
          }
        }
      }
      indexRowIntoTimeIx(timeIx, r, store);
    }
  }
  return { store, rows, ends, open, failPos, ownIx: { reached, done, doneTile, ground }, timeIx };
}

const ownTimeIxCache = new WeakMap();
function ownTimeIxOf(store) {
  if (!store) return null;
  const rows = store.rows();
  const tail = rows.length ? rows[rows.length - 1] : null;
  const hit = ownTimeIxCache.get(store);
  if (hit && hit.rows === rows && hit.len === rows.length && hit.tail === tail) return hit.timeIx;
  const timeIx = createTimeIx();
  for (let i = 0; i < rows.length; i++) indexRowIntoTimeIx(timeIx, rows[i], store);
  ownTimeIxCache.set(store, { rows, len: rows.length, tail, timeIx });
  return timeIx;
}

const peerScanCache = new WeakMap();
function cachedPeerScan(store) {
  const rows = store.rows();
  const tail = rows.length ? rows[rows.length - 1] : null;
  const hit = peerScanCache.get(store);
  if (hit && hit.rows === rows && hit.len === rows.length && hit.tail === tail) return hit.scan;
  const scan = scanPeerRecords(store);
  peerScanCache.set(store, { rows, len: rows.length, tail, scan });
  return scan;
}

export function buildTeamIndex(...timeIxs) {
  const out = createTimeIx();
  for (const ix of timeIxs.flat()) {
    if (!ix) continue;
    for (const [k, t] of ix.reachedT) maxSet(out.reachedT, k, t);
    for (const [k, t] of ix.doneT) maxSet(out.doneT, k, t);
    for (const [k, t] of ix.doneTileT) maxSet(out.doneTileT, k, t);
    for (const [tk, e] of ix.groundT) {
      let cur = out.groundT.get(tk);
      if (!cur) { cur = { fixT: 0, grounds: new Map() }; out.groundT.set(tk, cur); }
      if (e.fixT > cur.fixT) cur.fixT = e.fixT;
      for (const [g, t] of e.grounds) maxSet(cur.grounds, g, t);
    }
  }
  return out;
}

function groundChangedPos(groundMap, tk, pos, failGround) {
  const e = groundMap.get(tk);
  if (!e) return false;
  if (e.fixPos > pos) return true;
  if (failGround) {
    for (const [g, p] of e.grounds) {
      if (g !== failGround && p > pos) return true;
    }
  }
  return false;
}

function groundChangedTime(groundT, tk, failT, failGround) {
  if (!(failT > 0)) return false;
  const e = groundT.get(tk);
  if (!e) return false;
  if (e.fixT > failT) return true;
  if (failGround) {
    for (const [g, t] of e.grounds) {
      if (g !== failGround && t > failT) return true;
    }
  }
  return false;
}

function hasPeerNoPath(peerBaseLive) {
  if (!peerBaseLive?.peers?.size) return false;
  for (const p of peerBaseLive.peers.values()) if (p.noPath?.size) return true;
  return false;
}

function accessStepCoords(step) {
  if (chestStep(step)) return parseChestCoords(step.where);
  const m = /^(?:station|pot):[A-Za-z][A-Za-z0-9_]*@([+-]?\d+),([+-]?\d+)$/.exec(String(step.where || ''));
  return m ? [Number(m[1]), Number(m[2])] : null;
}

function peerFarmTileMatchesStep(step, x, y, baseIdx, activeBase, plots) {
  const w = String(step.where || '');
  if (!w || baseIdx < 0) return false;
  if (w === 'farm' || w === 'tiles') {
    if (baseIdx !== activeBase) return false;
    return step.mode === 'hoe' ? true : (plots ? plots.has(`${x},${y}`) : true);
  }
  return inWhere(x, y, w, plots);
}

function stepsIntersectPeerBaseLive(steps, peerBaseLive, plots) {
  if (!peerBaseLive?.peers?.size || !steps?.length) return false;
  let noPathCoords = null;
  for (const step of steps) {
    if (accessStep(step)) {
      const xy = accessStepCoords(step);
      if (!xy) continue;
      if (!noPathCoords) {
        noPathCoords = new Set();
        for (const p of peerBaseLive.peers.values()) {
          for (const entry of p.noPath || []) {
            const c = entry.indexOf(',');
            if (c >= 0) noPathCoords.add(entry.slice(c + 1));
          }
        }
      }
      if (noPathCoords.has(`${xy[0]},${xy[1]}`)) return true;
      continue;
    }
    if (step.do === 'farm' && step.mode && step.where) {
      for (const p of peerBaseLive.peers.values()) {
        if (step.mode === 'plant' && p.farmGm?.some(([x, y, seed, baseIdx]) =>
          (!step.item || seed === step.item) && peerFarmTileMatchesStep(step, x, y, baseIdx, peerBaseLive.activeBase, plots))) {
          return true;
        }
        if (NO_STAND_MODES.has(step.mode)
          && p.farmNs?.some(([x, y, baseIdx]) => peerFarmTileMatchesStep(step, x, y, baseIdx, peerBaseLive.activeBase, plots))) {
          return true;
        }
      }
    }
  }
  return false;
}

// ---------------------------------------------------------------- the groups of a decision

// readRecords and the indexes staleOf reads, once per decision (each a pass over the rows and the ended runs):
//   reached facility -> the latest goal_end position with confirmed work there
//   ground  tile -> its latest ground record {pos, g} (a ground fix's ok act or sum, an act's reading of its tile or its left-out tiles)
//   done    act|item|tile -> the latest goal_end position whose run's acts did that tile
//   clean   work|where -> the latest start of a completed segment of that work and where with no failure of that work inside
export function records(store) {
  const rec = readRecords(store), ground = new Map(), done = new Map(), clean = new Map(), reached = new Map(), failsBy = new Map();
  const seeGround = (x, y, g, pos) => { if (g) ground.set(`${x},${y}`, { pos, g }); };
  rec.rows.forEach((r, i) => {
    if (r.kind === 'act') {
      if (accessActs.has(r.act)) return;
      if (r.tile && r.state?.tileset && (r.res === 'ok' || r.target?.type !== 'area')) seeGround(r.tile[0], r.tile[1], r.state.tileset, i);
      for (const t of r.state?.cutTiles || []) seeGround(t[0], t[1], t[2], i);
      if (r.res === 'fail') { const w = workOf(r); if (!failsBy.has(w)) failsBy.set(w, []); failsBy.get(w).push(i); }
    } else if (r.kind === 'goal_end' && r.run) {
      for (const a of store.run(r.run)?.acts || []) {
        if (accessActs.has(a.act)) {
          const w = chestActs.has(a.act) ? normalizeChestWhere(a.where) : a.where;
          if (w && !a.okUnknown && a.ok > 0) reached.set(w, i);
          continue;
        }
        if (a.act === 'farm.groundfix') for (const t of a.tiles) seeGround(t[0], t[1], t[2], i);
        else for (const t of a.tiles) done.set(`${a.act}|${itemName(a.item)}|${t[0]},${t[1]}`, i);
      }
    }
  });
  for (const sg of rec.segs) {
    if (!sg.completed || sg.where == null) continue;
    const w = `farm.${sg.mode}|${sg.item}`, fl = failsBy.get(w) || [];
    // the first failure of that work at or after the segment's start (positions ascend): inside when before its end
    let lo = 0, hi = fl.length; while (lo < hi) { const m = (lo + hi) >> 1; if (fl[m] < sg.pos) lo = m + 1; else hi = m; }
    if (lo < fl.length && fl[lo] <= sg.end) continue;
    const k = `${w}|${whereKey(sg.where)}`;
    if ((clean.get(k) ?? -1) < sg.pos) clean.set(k, sg.pos);
  }
  rec.ix = { ground, done, clean, reached }; rec.store = store;
  return rec;
}

// the ledger's plots as a Set "x,y" (null: no ledger)
export function plotSet(plots) { if (!Array.isArray(plots) || !plots.length) return null; return new Set(plots.map((p) => `${p.x},${p.y}`)); }

const isNoStandRow = (row) => row.whyCode === 'no_stand' || String(row.why || '').includes('옆에 설 칸 없음');

function collectOwnGroups(store, steps, { plots = null, rec = records(store), wayMem = undefined, persistentOnly = true, noPathLive = null, cap = false, withChain = false } = {}) {
  const out = [];
  const ownUsed = new Set();
  const ownFarmTiles = new Set();
  const wmRows = wayMem === undefined ? (steps.some(s => s.do === 'farm') ? readWayMemory(store?.dir) : null) : wayMem;
  const wmIdx = indexWayMem(wmRows);
  const fails = [];
  rec.rows.forEach((r, i) => { if (r.kind === 'act' && r.res === 'fail' && r.run !== rec.open) fails.push(i); });
  if (fails.length || wmRows?.length) {
    let farms = 0;
    for (const step of steps) {
      if (accessStep(step)) {
        const isPlace = chestStep(step) || maintainStep(step);
        const pKind = chestStep(step) ? 'chest' : maintainStep(step) ? 'maintain' : '';
        const w = isPlace ? placeWhere(step) : step.where;
        const key = isPlace ? placeKey(step) : facilityKey(step);
        if (!noPathLive?.size || ownUsed.has(key)) continue;
        const matches = [];
        for (const pos of fails) {
          const row = rec.rows[pos];
          if (!sameWork(step, row) || !isPersistentFail(row, null, noPathLive)) continue;
          const state = staleOf(rec, row, pos);
          if (!state.stale) matches.push({ row, pos, ...state });
        }
        if (!matches.length) continue;
        const g = isPlace
          ? { source: 'own', facility: true, placeOnly: true, placeKind: pKind, step, key, act: matches.at(-1).row.act, item: step.item, where: w,
              work: key, fails: matches, tiles: [], first: matches[0].pos, last: matches.at(-1).pos }
          : { source: 'own', facility: true, placeOnly: false, step, key, act: facilityAct(step), item: step.item, where: step.where,
              work: facilityWork(step), fails: matches, tiles: [], first: matches[0].pos, last: matches.at(-1).pos };
        ownUsed.add(key);
        if (withChain) g.chain = hostChain(rec, g, plots);
        out.push(g);
        continue;
      }
      if (step.do !== 'farm' || !step.mode) continue;
      const by = new Map();
      for (const i of fails) {
        const f = rec.rows[i];
        if (!sameWork(step, f)) continue;
        if (persistentOnly && !isPersistentFail(f, wmIdx)) continue;
        const k = `${f.act}|${itemName(f.item)}|${f.target?.where || ''}`;
        if (!by.has(k)) by.set(k, []);
        by.get(k).push(i);
      }
      const groups = [];
      const covered = new Set();
      for (const [k, list] of by) {
        if (cap && ownUsed.has(k)) continue;
        const g0 = rec.rows[list[0]];
        const gf = [];
        for (const i of list) { const s = staleOf(rec, rec.rows[i], i, wmIdx, plots); if (!s.stale) gf.push({ row: rec.rows[i], pos: i, ...s }); }
        if (!gf.length) continue;
        const tiles = [], seen = new Set();
        for (const x of gf) for (const t of x.live) { const tk = `${t[0]},${t[1]}`; if (!seen.has(tk)) { seen.add(tk); tiles.push(t); } }
        const relevant = tiles.length ? (FARMISH(step.where) && !plots ? FARMISH(g0.target?.where) : tiles.some((t) => inWhere(t[0], t[1], step.where, plots)))
          : sameWhere(step.where, g0.target?.where);
        if (!relevant) continue;
        for (const t of tiles) covered.add(`${t[0]},${t[1]}`);
        groups.push({ source: 'own', step, key: k, act: g0.act, item: itemName(g0.item), where: g0.target?.where || '', work: workOf(g0), fails: gf, tiles, first: gf[0].pos, last: gf[gf.length - 1].pos });
      }
      if (wmRows?.length) {
        const tileInStep = (x, y) => (FARMISH(step.where) && !plots ? true : inWhere(x, y, step.where, plots));
        const addWayGroup = (reason, rows, targetType) => {
          const tiles = [], seen = new Set();
          const contribTiles = new Map();
          let latest = null;
          for (const r of rows) {
            for (const t of r.tiles) {
              const tk = `${t[0]},${t[1]}`;
              if (covered.has(tk) || seen.has(tk) || !tileInStep(t[0], t[1])) continue;
              seen.add(tk); tiles.push(t);
              if (!contribTiles.has(r)) contribTiles.set(r, []);
              contribTiles.get(r).push([t[0], t[1], t[2] || '']);
              if (!latest || r.lastUnix > latest.lastUnix || (r.lastUnix === latest.lastUnix && r.id > latest.id)) latest = r;
            }
          }
          if (!tiles.length || !latest) return;
          const wk = step.where || '';
          const item = reason === WM_GROUND_MISMATCH ? latest.sub : (step.item || '');
          const k = `farm.${step.mode}|${item}|${wk}|wm${reason}`;
          if (cap && ownUsed.has(k)) return;
          const why = latest.blocks || latest.words || (reason === WM_NO_STAND ? '옆에 설 칸 없음' : '땅이 씨앗과 안 맞음');
          const wm = {
            id: `wm:${latest.id}`,
            lastUnix: latest.lastUnix || 0,
            count: latest.count || 1,
            reason,
            act: `farm.${step.mode}`,
            item,
            sub: latest.sub || '',
            where: wk,
            targetType,
            why,
            tiles: contribTiles.get(latest) || [],
          };
          const row = {
            id: `wm:${latest.id}`, run: '', t: latest.lastUnix, act: `farm.${step.mode}`,
            item, stepItem: item,
            target: { type: targetType, name: wk || '공용 밭', where: wk },
            tile: [tiles[0][0], tiles[0][1]],
            state: targetType === 'area' ? { cutTiles: tiles } : {},
            why,
            _wayPersistent: true,
            _wm: wm,
          };
          groups.push({
            source: 'own', step, key: k, act: row.act, item, where: wk, work: `farm.${step.mode}|${item}`,
            fails: [{ row, pos: -1, live: tiles, changed: [], doneThere: false, stale: false, unknownMore: 0 }],
            tiles, first: -1, last: -1,
          });
        };
        if (step.mode === 'plant') {
          const gmLive = wmRows.filter((r) => !r.released && r.reason === WM_GROUND_MISMATCH && (step.item ? r.sub === step.item : !r.sub));
          addWayGroup(WM_GROUND_MISMATCH, gmLive, 'area');
        }
        if (NO_STAND_MODES.has(step.mode)) {
          const nsLive = wmRows.filter((r) => !r.released && r.reason === WM_NO_STAND);
          addWayGroup(WM_NO_STAND, nsLive, 'tile');
        }
      }
      groups.sort((a, b) => b.last - a.last);
      const stepWork = `farm.${step.mode}|${step.item || ''}`;
      const picked = cap ? groups.slice(0, LIMITS.perStep) : groups;
      for (const g of picked) {
        if (cap && farms >= LIMITS.perDecision) break;
        farms++;
        if (cap) ownUsed.add(g.key);
        for (const t of g.tiles) {
          ownFarmTiles.add(`${g.work}|${t[0]},${t[1]}`);
          ownFarmTiles.add(`${stepWork}|${t[0]},${t[1]}`);
        }
        if (withChain) g.chain = g.first >= 0 ? hostChain(rec, g, plots) : { fixed: null, open: [], doneElse: null };
        out.push(g);
      }
    }
  }
  return { groups: out, rec, ownUsed, ownFarmTiles };
}

function collectPeerGroups(steps, { plots = null, ownStore = null, ownUsed = new Set(), ownFarmTiles = new Set(), peerBaseLive = null, peerStores = null, member = '', memberNames = null } = {}) {
  const peerOut = [];
  if (!peerBaseLive?.peers?.size || !peerStores?.size) return peerOut;
  const peerScans = new Map();
  for (const [peerId, ps] of peerStores) {
    if (!ps || peerId === member) continue;
    peerScans.set(peerId, cachedPeerScan(ps));
  }
  const teamIx = buildTeamIndex(ownTimeIxOf(ownStore), [...peerScans.values()].map(s => s.timeIx));
  const peerFarmMaps = new Map();
  for (const [peerId, pLive] of peerBaseLive.peers) {
    if (peerId === member || !peerScans.has(peerId)) continue;
    const gmByKey = new Map();
    for (const [x, y, seed, baseIdx] of pLive.farmGm || []) gmByKey.set(`${seed}|${x},${y}`, baseIdx);
    const nsByTile = new Map();
    for (const [x, y, baseIdx] of pLive.farmNs || []) nsByTile.set(`${x},${y}`, baseIdx);
    peerFarmMaps.set(peerId, { gmByKey, nsByTile });
  }
  const peerAccessUsed = new Set();
  const peerFarmUsed = new Set();
  for (const step of steps) {
    if (accessStep(step)) {
      const isPlace = chestStep(step) || maintainStep(step);
      const pKind = chestStep(step) ? 'chest' : maintainStep(step) ? 'maintain' : '';
      const w = isPlace ? placeWhere(step) : step.where;
      const baseKey = isPlace ? placeKey(step) : facilityKey(step);
      if (ownUsed.has(baseKey) || peerAccessUsed.has(baseKey)) continue;
      const matches = [];
      for (const [peerId, peerLive] of peerBaseLive.peers) {
        if (peerId === member || !peerLive.noPath?.size) continue;
        const scan = peerScans.get(peerId);
        if (!scan || !scan.failPos.length) continue;
        for (const pos of scan.failPos) {
          const row = scan.rows[pos];
          if (!sameWork(step, row) || !isPersistentFail(row, null, peerLive.noPath)) continue;
          const end = scan.ends.get(row.run);
          const normW = chestActs.has(row.act) ? normalizeChestWhere(row.target?.where) : row.target?.where;
          if (!normW || end == null || end <= pos) continue;
          if ((scan.ownIx.reached.get(normW) ?? -1) > end) continue;
          if (row.t > 0 && (teamIx.reachedT.get(normW) ?? 0) > row.t) continue;
          matches.push({ row, pos, end, peerId, live: [], changed: [], unknownMore: 0, stale: false });
        }
      }
      if (!matches.length) continue;
      matches.sort((a, b) =>
        (a.row.t || 0) - (b.row.t || 0)
        || (a.peerId < b.peerId ? 1 : a.peerId > b.peerId ? -1 : 0)
        || (Number(a.row.id) || 0) - (Number(b.row.id) || 0));
      const latest = matches.at(-1);
      const peerMember = latest.peerId;
      const peerName = memberNames?.[peerMember] || peerMember;
      const key = `peer|${peerMember}|${baseKey}`;
      const g = isPlace
        ? { source: 'peer', peerMember, peerName, facility: true, placeOnly: true, placeKind: pKind, step, key, baseKey,
            act: latest.row.act, item: step.item, where: w, work: baseKey, fails: matches, tiles: [],
            first: matches[0].pos, last: latest.pos, latestT: latest.row.t || 0,
            chain: { fixed: null, open: [], doneElse: null } }
        : { source: 'peer', peerMember, peerName, facility: true, placeOnly: false, step, key, baseKey,
            act: facilityAct(step), item: step.item, where: step.where, work: facilityWork(step), fails: matches, tiles: [],
            first: matches[0].pos, last: latest.pos, latestT: latest.row.t || 0,
            chain: { fixed: null, open: [], doneElse: null } };
      peerAccessUsed.add(baseKey);
      peerOut.push(g);
      continue;
    }
    if (step.do !== 'farm' || !step.mode || !step.where) continue;
    const allowNs = NO_STAND_MODES.has(step.mode);
    if (step.mode !== 'plant' && !allowNs) continue;
    const stepWork = `farm.${step.mode}|${step.item || ''}`;
    const bestByTile = new Map();
    for (const [peerId, maps] of peerFarmMaps) {
      const scan = peerScans.get(peerId);
      if (!scan || !scan.failPos.length) continue;
      if (step.mode !== 'plant' && !maps.nsByTile.size) continue;
      if (step.mode === 'plant' && !maps.gmByKey.size && !maps.nsByTile.size) continue;
      for (const pos of scan.failPos) {
        const row = scan.rows[pos];
        if (!sameWork(step, row)) continue;
        const noStand = isNoStandRow(row);
        const rowSeed = itemName(row.item) || itemName(row.stepItem);
        const rowWork = workOf(row);
        for (const t of failTiles(row)) {
          const x = t[0], y = t[1], failGround = t[2] || '';
          const tk = `${x},${y}`;
          if (ownFarmTiles.has(`${stepWork}|${tk}`) || ownFarmTiles.has(`${rowWork}|${tk}`) || peerFarmUsed.has(`${stepWork}|${tk}`)) continue;
          let reasonKind = '', baseIdx = -1;
          if (noStand) {
            if (!allowNs || !maps.nsByTile.has(tk)) continue;
            reasonKind = 'ns';
            baseIdx = maps.nsByTile.get(tk);
          } else if (step.mode === 'plant' && row.act === 'farm.plant') {
            if (!maps.gmByKey.has(`${rowSeed}|${tk}`)) continue;
            reasonKind = 'gm';
            baseIdx = maps.gmByKey.get(`${rowSeed}|${tk}`);
          } else continue;
          if (!peerFarmTileMatchesStep(step, x, y, baseIdx, peerBaseLive.activeBase, plots)) continue;
          if (reasonKind === 'ns') {
            if ((scan.ownIx.doneTile.get(tk) ?? -1) > pos) continue;
          } else {
            if ((scan.ownIx.done.get(`${row.act}|${itemName(row.item)}|${tk}`) ?? -1) > pos) continue;
          }
          if (groundChangedPos(scan.ownIx.ground, tk, pos, failGround)) continue;
          if (row.t > 0) {
            if (reasonKind === 'ns') {
              if ((teamIx.doneTileT.get(tk) ?? 0) > row.t) continue;
            } else {
              if ((teamIx.doneT.get(`${row.act}|${itemName(row.item)}|${tk}`) ?? 0) > row.t) continue;
            }
            if (groundChangedTime(teamIx.groundT, tk, row.t, failGround)) continue;
          }
          const tileSeed = reasonKind === 'gm' ? rowSeed : '';
          const cand = { peerId, reasonKind, seed: tileSeed, baseIdx, tile: [x, y, failGround], row, pos, t: row.t || 0 };
          const cur = bestByTile.get(tk);
          if (!cur || cand.t > cur.t || (cand.t === cur.t && (cand.peerId < cur.peerId || (cand.peerId === cur.peerId && cand.pos > cur.pos)))) {
            bestByTile.set(tk, cand);
          }
        }
      }
    }
    if (!bestByTile.size) continue;
    const buckets = new Map();
    for (const [tk, cand] of bestByTile) {
      peerFarmUsed.add(`${stepWork}|${tk}`);
      const bk = `${cand.peerId}|${cand.reasonKind}|${cand.seed}`;
      let b = buckets.get(bk);
      if (!b) {
        b = { peerMember: cand.peerId, reasonKind: cand.reasonKind, seed: cand.seed, tiles: [], tileMeta: [], rowMap: new Map(), baseIdx: cand.baseIdx, latestT: 0 };
        buckets.set(bk, b);
      }
      b.tiles.push(cand.tile);
      b.tileMeta.push({ x: cand.tile[0], y: cand.tile[1], ground: cand.tile[2] || '', failT: cand.t, baseIdx: cand.baseIdx, peerId: cand.peerId, seed: cand.seed, run: cand.row.run, pos: cand.pos, row: cand.row });
      if (!b.rowMap.has(cand.pos)) b.rowMap.set(cand.pos, { row: cand.row, pos: cand.pos, live: [], changed: [], unknownMore: 0, stale: false });
      b.rowMap.get(cand.pos).live.push(cand.tile);
      if (cand.t > b.latestT) b.latestT = cand.t;
    }
    const stepGroups = [];
    for (const b of buckets.values()) {
      const fails = [...b.rowMap.values()].sort((a, c) => (a.row.t || 0) - (c.row.t || 0) || a.pos - c.pos);
      if (!fails.length) continue;
      const latest = fails.at(-1);
      const peerName = memberNames?.[b.peerMember] || b.peerMember;
      const item = b.reasonKind === 'gm' ? (step.item || b.seed) : (step.item || '');
      const key = `peer|${b.peerMember}|farm.${step.mode}|${item}|${b.reasonKind}`;
      stepGroups.push({
        source: 'peer', peerMember: b.peerMember, peerName,
        facility: false, placeOnly: false, reasonKind: b.reasonKind,
        step, key, act: `farm.${step.mode}`, item, where: step.where || '',
        work: `farm.${step.mode}|${item}`, baseIdx: b.baseIdx,
        fails, tiles: b.tiles, tileMeta: b.tileMeta,
        first: fails[0].pos, last: latest.pos, latestT: b.latestT,
        chain: { fixed: null, open: [], doneElse: null },
      });
    }
    stepGroups.sort((a, b) => b.latestT - a.latestT || (a.peerMember < b.peerMember ? -1 : a.peerMember > b.peerMember ? 1 : 0));
    peerOut.push(...stepGroups);
  }
  return peerOut;
}

const groupPickId = (g) => (g.source === 'peer' && !g.facility ? `${g.key}|${g.where}|${g.step.i}` : g.key);

function selectFreshGroups(fresh) {
  const ordered = [
    ...fresh.filter(g => g.source !== 'peer' && !g.facility),
    ...fresh.filter(g => g.source !== 'peer' && g.facility),
    ...fresh.filter(g => g.source === 'peer' && !g.facility),
    ...fresh.filter(g => g.source === 'peer' && g.facility),
  ];
  const out = [];
  const farmPerStep = new Map();
  const pickedIds = new Set();
  for (const g of ordered) {
    if (out.length >= LIMITS.perDecision) break;
    const pid = groupPickId(g);
    if (pickedIds.has(pid)) continue;
    if (!g.facility) {
      const n = farmPerStep.get(g.step) || 0;
      if (n >= LIMITS.perStep) continue;
      farmPerStep.set(g.step, n + 1);
    }
    pickedIds.add(pid);
    out.push(g);
  }
  return out;
}

// Keep the capped farm selection and all matching facility groups for the member's own records.
export function failGroups(store, steps, { plots = null, rec = records(store), wayMem = undefined, persistentOnly = true, noPathLive = null } = {}) {
  return collectOwnGroups(store, steps, { plots, rec, wayMem, persistentOnly, noPathLive, cap: true, withChain: true }).groups;
}

// ---------------------------------------------------------------- structured prompt exposure

const validActId = (id) => Number.isSafeInteger(id) && id > 0;
const validWmTile = (t) => Array.isArray(t) && t.length >= 2 && Number.isSafeInteger(t[0]) && Number.isSafeInteger(t[1]);

function addActRefs(set, refs) {
  if (!Array.isArray(refs)) return;
  for (const r of refs) {
    if (r && typeof r === 'object' && r.peer) continue;
    const id = typeof r === 'number' ? r : r?.id;
    if (validActId(id)) set.add(id);
  }
}

function addWmRefs(list, refs, expectedWorld, expectedMember) {
  if (!Array.isArray(refs)) return;
  for (const r of refs) {
    const wm = r?.wm;
    if (!wm || typeof wm !== 'object') continue;
    if (typeof wm.id !== 'string' || !/^wm:\d+$/.test(wm.id)) continue;
    if (expectedWorld && wm.world && wm.world !== expectedWorld) continue;
    if (expectedMember && wm.member && wm.member !== expectedMember) continue;
    if (!Array.isArray(wm.tiles) || !wm.tiles.length) continue;
    const tiles = wm.tiles.filter(validWmTile).map((t) => [t[0], t[1], String(t[2] || '')]);
    if (!tiles.length) continue;
    list.push({
      world: wm.world || expectedWorld || '',
      member: wm.member || expectedMember || '',
      id: wm.id,
      lastUnix: Number.isFinite(wm.lastUnix) ? wm.lastUnix : 0,
      count: Number.isFinite(wm.count) ? wm.count : 0,
      reason: wm.reason,
      act: String(wm.act || ''),
      item: String(wm.item || ''),
      sub: String(wm.sub || ''),
      where: String(wm.where || ''),
      targetType: String(wm.targetType || ''),
      why: String(wm.why || ''),
      tiles,
    });
  }
}

// Collects structured failure references actually delivered to the model in this decision.
export function collectShown({ world = '', member = '', reportRefs = [], reportNoWayChests = [], pfRefs = [], frontRefs = [], carriedRefs = [], rounds = [] } = {}) {
  const actIds = new Set();
  const peerActIds = new Set();
  const peerFarmTiles = new Set();
  const noWayChests = new Set();
  const wmRefs = [];
  addActRefs(actIds, reportRefs);
  addActRefs(actIds, pfRefs);
  addActRefs(actIds, frontRefs);
  for (const w of Array.isArray(reportNoWayChests) ? reportNoWayChests : []) {
    const nw = normalizeChestWhere(w);
    if (nw) noWayChests.add(nw);
  }
  for (const r of Array.isArray(carriedRefs) ? carriedRefs : []) {
    if (!r || typeof r !== 'object') continue;
    if (world && r.world && r.world !== world) continue;
    if (member && r.member && r.member !== member) continue;
    if (typeof r.peer === 'string' && r.peer) {
      if (validActId(r.id)) {
        if (Array.isArray(r.tiles) && r.tiles.length) {
          for (const t of r.tiles) {
            if (validWmTile(t)) peerFarmTiles.add(`${r.peer}:${r.id}:${t[0]},${t[1]}`);
          }
        } else {
          peerActIds.add(`${r.peer}:${r.id}`);
        }
      }
      continue;
    }
    if (validActId(r.id)) actIds.add(r.id);
    if (r.wm) addWmRefs(wmRefs, [r], world, member);
  }
  for (const rd of Array.isArray(rounds) ? rounds : []) {
    if (!rd || rd.sent !== true) continue;
    addActRefs(actIds, rd.failRefs);
  }
  return { world: String(world || ''), member: String(member || ''), actIds, peerActIds, peerFarmTiles, noWayChests, wmRefs };
}

function wmMatches(ref, cur, world, member) {
  if (!ref || !cur) return false;
  if (world && ref.world && ref.world !== world) return false;
  if (member && ref.member && ref.member !== member) return false;
  if (ref.id !== cur.id || ref.lastUnix !== cur.lastUnix || ref.count !== cur.count) return false;
  if (ref.reason !== cur.reason || ref.act !== cur.act || ref.item !== cur.item || ref.sub !== cur.sub) return false;
  if (ref.where !== cur.where || ref.targetType !== cur.targetType || ref.why !== cur.why) return false;
  const curTiles = new Set(cur.tiles.map((t) => `${t[0]},${t[1]}|${t[2] || ''}`));
  return ref.tiles.some((t) => curTiles.has(`${t[0]},${t[1]}|${t[2] || ''}`));
}

// Checks whether a failure group's effective record is backed by structured exposure evidence.
export function isGroupShown(shown, group, { world = '', member = '' } = {}) {
  if (!shown || !group) return false;
  if (world && shown.world && shown.world !== world) return false;
  if (member && shown.member && shown.member !== member) return false;
  if (group.source === 'peer') {
    if (group.placeKind === 'chest' && shown.noWayChests instanceof Set && shown.noWayChests.has(group.where)) return true;
    if (group.facility) {
      return (group.fails || []).some((f) => {
        const pid = f.peerId || group.peerMember;
        return !!pid && validActId(f.row?.id) && shown.peerActIds instanceof Set && shown.peerActIds.has(`${pid}:${f.row.id}`);
      });
    }
    if (!group.tiles?.length) return false;
    const byTile = new Map();
    for (const f of group.fails || []) {
      const pid = f.peerId || group.peerMember;
      if (!pid || !validActId(f.row?.id)) continue;
      for (const t of f.live || []) byTile.set(`${t[0]},${t[1]}`, `${pid}:${f.row.id}`);
    }
    for (const t of group.tiles) {
      const tk = `${t[0]},${t[1]}`;
      const key = byTile.get(tk);
      if (!key) return false;
      const covered = (shown.peerActIds instanceof Set && shown.peerActIds.has(key))
        || (shown.peerFarmTiles instanceof Set && shown.peerFarmTiles.has(`${key}:${tk}`));
      if (!covered) return false;
    }
    return true;
  }
  if (group.placeOnly) {
    if (group.placeKind === 'chest' && shown.noWayChests instanceof Set && shown.noWayChests.has(group.where)) return true;
    return (group.fails || []).some((f) => validActId(f.row?.id) && shown.actIds instanceof Set && shown.actIds.has(f.row.id));
  }
  const latest = group.fails?.at(-1)?.row;
  if (!latest) return false;
  if (validActId(latest.id)) {
    return shown.actIds instanceof Set ? shown.actIds.has(latest.id) : false;
  }
  if (latest._wm && Array.isArray(shown.wmRefs) && shown.wmRefs.length) {
    return shown.wmRefs.some((ref) => wmMatches(ref, latest._wm, world || shown.world, member || shown.member));
  }
  return false;
}

const items = s => s.second ? `${s.item} + ${s.second}` : s.item;
const operation = s => s.do === 'craft' ? '만들기' : s.mode;
function facilityLine(step, why) {
  const label = { smelt: '제련', cook: '요리', craft: '제작' }[step.do];
  return `${label} ${operation(step)} ${items(step)}(${step.where}): 시설까지 가지 못함 — 모드가 본 까닭 "${facilityWhy(why)}".`;
}

function placeFactLine(row) {
  const item = itemName(row.item);
  const why = facilityWhy(row.why);
  if (chestActs.has(row.act)) {
    const w = normalizeChestWhere(row.target?.where);
    const verb = row.act === 'store' ? '넣기' : '꺼내기';
    return `상자 ${verb}${item ? ' ' + item : ''}(${w}): 상자까지 가지 못함 — 모드가 본 까닭 "${why}".`;
  }
  const verb = { 'maintain.repair': '수리', 'maintain.reinforce': '강화', 'maintain.upgrade': '업그레이드', 'maintain.salvage': '분해' }[row.act] || row.act;
  const w = row.target?.where || '';
  return `정비 ${verb}${item ? ' ' + item : ''}(${w}): 시설까지 가지 못함 — 모드가 본 까닭 "${why}".`;
}
// ---------------------------------------------------------------- the words

export function when(t, nowSec) {
  if (!(t > 0)) return '때 모름';
  return clockRel(t, nowSec * 1000) || '때 모름';
}
const some = (tiles, n = LIMITS.tilesShown) => `${tiles.slice(0, n).map((t) => `(${t[0]},${t[1]})`).join(' ')}${tiles.length > n ? ` 외 ${tiles.length - n}칸` : ''}`;
const stepWords = (s) => facilityStep(s)
  ? `${s.do} ${operation(s)} ${items(s)} (${s.where})`
  : chestStep(s)
    ? `${s.do}${s.item ? ` ${s.item}` : ''} (${normalizeChestWhere(s.where)})`
    : maintainStep(s)
      ? `${s.do} ${s.mode}${s.item ? ` ${s.item}` : ''} (${s.where})`
      : `${s.do} ${s.mode}${s.item ? ` ${s.item}` : ''} (where ${s.where || '정하지 않음'})`;

function countReusableCandidates(shownTiles, where) {
  const w = String(where || '').trim();
  if (!w.startsWith('rect:') && !w.startsWith('tile:')) return shownTiles.size;
  let n = 0;
  for (const tk of shownTiles) {
    const [x, y] = tk.split(',').map(Number);
    if (inWhere(x, y, w, null)) n++;
  }
  return n;
}

// shown: the tiles and the changed grounds the block already wrote by their coordinates, and the chain's links it wrote (a later group
// says "위 기록과 같은" for them instead of writing them again; a tile told only in "외 n칸" is not one of them)
const listed = (tiles, n = LIMITS.tilesShown) => tiles.slice(0, n);
function groupLine(g, store, nowSec, shown) {
  const last = g.fails[g.fails.length - 1].row;
  if (g.source === 'peer') {
    const tag = `[${g.peerName || g.peerMember}, ${when(last.t, nowSec)}]`;
    if (g.placeOnly) return { text: `- ${tag} ${placeFactLine(last)}`, shownTiles: null };
    if (g.facility) return { text: `- ${tag} ${facilityLine(g.step, last.why)}`, shownTiles: null };
    const mode = String(g.act || '').replace(/^farm\./, '');
    const modeLabel = MODE_KO[mode] || g.act;
    const shownTiles = new Set((g.tiles || []).map((t) => `${t[0]},${t[1]}`));
    if (g.reasonKind === 'gm') {
      const grounds = [...new Set(g.tiles.map((t) => t[2]).filter(Boolean))];
      const groundDesc = grounds.length ? `${grounds.join('·')} 땅` : '맞지 않는 땅';
      const sg = last.state?.seedGrounds;
      const seedGroundsSuffix = sg?.length ? ` ${g.item || '그 씨앗'}이(가) 자라는 땅: ${sg.join('·')}` : '';
      return { text: `- ${tag} 공용 밭 ${some(g.tiles, Infinity)} ${modeLabel}${g.item ? ` ${g.item}` : ''}: 실패 — ${groundDesc}이라 심지 못함.${seedGroundsSuffix}`, shownTiles };
    }
    return { text: `- ${tag} 공용 밭 ${some(g.tiles, Infinity)} ${modeLabel}${g.item ? ` ${g.item}` : ''}: 실패 — 옆에 설 칸 없음.`, shownTiles };
  }
  if (g.placeOnly) return { text: `- ${when(last.t, nowSec)} ${placeFactLine(last)}`, shownTiles: null };
  if (g.facility) return { text: `- ${when(last.t, nowSec)} ${facilityLine(g.step, last.why)}`, shownTiles: null };
  const times = [...new Set(g.fails.map((x) => when(x.row.t, nowSec)))];
  const mode = String(g.act || '').replace(/^farm\./, '');
  const modeLabel = MODE_KO[mode] || g.act;
  let s = `- ${times.join('·')} ${modeLabel}${g.item ? ` ${g.item}` : ''}(${g.where || '정하지 않음'}): `;
  let shownTiles = new Set();
  if (last.target?.type === 'area') {
    s += `범위 ${last.target.name || g.where}에서 막힘 — 모드가 본 까닭 "${last.why}".`;
    const more = g.fails.reduce((a, x) => Math.max(a, x.unknownMore || 0), 0);
    if (g.tiles.length) {
      const grounds = [...new Set(g.tiles.map((t) => t[2]).filter(Boolean))];
      const prevCandidateCount = countReusableCandidates(shown.tiles, g.where);
      const fresh = [], reused = [];
      for (const t of g.tiles) {
        if (shown.tiles.has(`${t[0]},${t[1]}`)) reused.push(t);
        else fresh.push(t);
      }
      const again = reused.length;
      for (const t of listed(fresh)) {
        const tk = `${t[0]},${t[1]}`;
        shown.tiles.add(tk);
        shownTiles.add(tk);
      }
      if (again > 0 && again === prevCandidateCount) {
        for (const t of reused) shownTiles.add(`${t[0]},${t[1]}`);
      }
      const list = [fresh.length ? some(fresh) : '', again ? `위 기록과 같은 칸 ${again}칸` : ''].filter(Boolean).join(', ');
      s += ` 땅이 맞지 않아 뺀 칸: ${list}${more ? `(기록에 없는 ${more}칸 더)` : ''}${grounds.length ? `, ${grounds.length === 1 ? `모두 ${grounds[0]}` : `땅 ${grounds.join('·')}`}` : ''}.`;
    } else if (more) s += ` 땅이 맞지 않아 뺀 칸 ${more}칸(좌표 기록 없음, 지금도 그런지 모름).`;
    const sg = last.state?.seedGrounds;
    if (sg?.length) s += ` ${g.item || '그 씨앗'}이(가) 자라는 땅: ${sg.join('·')}`;
  } else {
    const printed = listed(g.tiles);
    for (const t of printed) {
      const tk = `${t[0]},${t[1]}`;
      shown.tiles.add(tk);
      shownTiles.add(tk);
    }
    s += `칸 ${some(g.tiles)}에서 막힘 — 모드가 본 까닭 "${last.why}"${last.state?.tileset ? `(땅 ${last.state.tileset})` : ''}.`;
  }
  const all = g.fails.flatMap((x) => x.changed), ck = (c) => `${c.x},${c.y}|${c.to}`;
  const changed = all.filter((c) => !shown.changed.has(ck(c))), same = all.length - changed.length;
  for (const c of listed(changed)) shown.changed.add(ck(c));
  const told = changed.length ? `${listed(changed).map((c) => `(${c.x},${c.y}) 땅 ${c.to}로 바뀜`).join(', ')}${changed.length > LIMITS.tilesShown ? ` 외 ${changed.length - LIMITS.tilesShown}칸` : ''}` : '';
  const words = [told, same ? `위 기록과 같은 칸 ${same}칸` : ''].filter(Boolean).join(', ');
  if (words) s += `\n  지금 달라짐: ${words}`;
  return { text: s, shownTiles };
}

function segWords(seg, store) {
  if (seg.facility) return `${seg.completed ? '완료' : '완료 아님'}: ${seg.where}에서 작업 성공`;
  const u = store.run(seg.run);
  const a = (u?.acts || []).find((x) => x.where === seg.where && x.act === `farm.${seg.mode}`);
  const ts = a && Object.keys(a.tilesets || {}).length ? `(땅 ${Object.entries(a.tilesets).map(([k, n]) => `${k} ${n}칸`).join(', ')})` : '';
  const verb = { plant: '심음', hoe: '일굼', water: '물 줌', harvest: '거둠', fill: '물 뜸' }[seg.mode] || '함';
  const done = a ? `${seg.where}에서 ${a.ok}칸 ${verb}${ts}` : `${seg.where}에서 끝남`;
  return `${seg.completed ? '완료' : '완료 아님'}: ${done}`;
}

function chainLines(g, store, nowSec, hostName, shown, display = s => s) {
  if (g.source === 'peer') return [];
  const c = g.chain, out = [];
  const again = (l, kind) => { const k = `${kind}|${l.chat.id}|${l.seg?.run || ''}`; if (shown.links.has(k)) return true; shown.links.add(k); return false; };
  const host = hostName ? `호스트(${hostName})` : '호스트';
  const said = (l) => `${when(l.chat.t, nowSec)} "${l.chat.text}" — 따름(보고 ${l.order.report})`;
  if (c.fixed || c.open.length) {
    out.push(`- 그 뒤 ${host}가 너에게 한 말과 네가 적은 지시 상태:`);
    if (c.fixed) out.push(again(c.fixed, 'fixed') ? `  · 바로잡아 성공으로 이어진 말: 위 기록에 적은 보고 ${c.fixed.order.report}의 말과 같음.`
      : `  · 바로잡아 성공으로 이어진 말: ${said(c.fixed)}. 그 답의 계획 "${display(stepText(c.fixed.step))}" → ${display(segWords(c.fixed.seg, store))}.`);
    for (const l of c.open) out.push(again(l, 'open') ? `  · 따랐으나 그때 해결 못 함: 위 기록에 적은 보고 ${l.order.report}의 말과 같음.` : `  · 따랐으나 그때 해결 못 함: ${said(l)}. 그 답의 계획 "${display(l.plan.goal)}"`);
  } else if (c.doneElse) {
    const k = `done|${c.doneElse.run}`;
    out.push(shown.links.has(k) ? '- 그 뒤 같은 일이 된 기록: 위 기록에 적은 것과 같음' : `- 그 뒤 같은 일이 된 기록: ${display(segWords(c.doneElse, store))}`);
    shown.links.add(k);
  }
  return out;
}

function endedFarmStep(goalFacts, side = null) {
  const gf = isSideBundle(side) ? side.goal : (goalFacts ? readGoalFacts(goalFacts) : { known: false, last: null });
  if (!gf.known || !gf.last) return null;
  const last = gf.last;
  if (last.in_timeline !== true || last.outcome !== 'blocked' || last.do !== 'farm' || !last.mode) return null;
  return { do: 'farm', mode: last.mode, item: itemName(last.item), where: last.where || '' };
}

export function resultHostChain({ store, report, goalFacts = null, side = null, nowSec = Date.now() / 1000, hostName = '' } = {}) {
  if (!store || !report) return '';
  const step = endedFarmStep(goalFacts, side);
  if (!step) return '';
  const plots = plotSet(readFarmPlots(store.dir));
  const wayMem = readWayMemory(store.dir);
  const groups = failGroups(store, [step], { plots, wayMem, persistentOnly: false });
  const withChain = groups.filter((g) => g.chain && (g.chain.fixed || g.chain.open.length || g.chain.doneElse));
  if (!withChain.length) return '';
  const shown = { tiles: new Set(), changed: new Set(), links: new Set() };
  const lines = ['끝난 농사 막힘 결과와 이어진 호스트 말 사슬(이번 보고의 농사 막힘 결과와 같은 자리·일의 지난 기록):'];
  for (const g of withChain) lines.push(...chainLines(g, store, nowSec, hostName, shown));
  return lines.join('\n');
}
const stepText = (s) => `${s.do}${s.item ? ` ${s.item}` : ''}${s.count ? ` ${s.count}` : ''}${s.where ? ` ${s.where}` : ''}${s.mode ? ` mode=${s.mode}` : ''}${s.second ? ` second=${s.second}` : ''}`;

// Renders the facts block together with structured exposure refs for the groups actually shown.
export function renderFacts(groups, { store, nowSec = Date.now() / 1000, hostName = '', carried = false, world = '', member = '', display = s => s } = {}) {
  const lines = [];
  const refs = [];
  if (carried) {
    const allPeer = groups.length > 0 && groups.every((g) => g.source === 'peer');
    lines.push(allPeer
      ? '지난 판단에서 묻지 못한 지난 동료 실패 사실(기지 안 참고) — 그 판단의 답이 고른 계획과 같은 일·자리에서 동료가 전에 안 된 기록이다:'
      : '지난 판단에서 묻지 못한 지난 실패 사실 — 그 판단의 답이 고른 계획과 같은 일에서 전에 안 된 기록이다:');
  }
  const buckets = [], shown = { tiles: new Set(), changed: new Set(), links: new Set() };
  for (const g of groups) {
    const src = g.source === 'peer' ? 'peer' : 'own';
    let b = buckets.find((x) => x.step === g.step && x.source === src);
    if (!b) { b = { step: g.step, source: src, gs: [] }; buckets.push(b); }
    b.gs.push(g);
  }
  for (const { step, source, gs } of buckets) {
    const kindWord = gs[0]?.placeOnly ? '자리' : '일';
    const words = display(stepWords(step));
    lines.push(source === 'peer'
      ? `지난 동료 실패 사실(기지 안 참고 — 네 경험이 아니며 위치·도구에 따라 다를 수 있음) — 앞선 답의 단계 "${words}"과 같은 ${kindWord}에서 동료가 전에 안 된 기록이 있다. 모드가 기록한 사실이고, 이번 보고에는 없던 것이다:`
      : `지난 실패 사실 — 앞선 답의 단계 "${words}"과 같은 ${kindWord}에서 전에 안 된 기록이 있다. 모드가 기록한 사실과 호스트가 한 말이고, 이번 보고에는 없던 것이다:`);
    for (const g of gs) {
      const rendered = groupLine(g, store, nowSec, shown);
      lines.push(display(rendered.text));
      lines.push(...chainLines(g, store, nowSec, hostName, shown, display));
      const scope = { ...(world ? { world } : {}), ...(member ? { member } : {}) };
      if (g.source === 'peer') {
        if (g.facility) {
          const latestEntry = g.fails.at(-1);
          const pid = latestEntry?.peerId || g.peerMember;
          if (pid && validActId(latestEntry?.row?.id)) {
            refs.push({ peer: pid, id: latestEntry.row.id, ...scope });
          }
        } else {
          for (const f of g.fails || []) {
            const pid = f.peerId || g.peerMember;
            if (!pid || !validActId(f.row?.id)) continue;
            const tiles = (f.live || []).map((t) => [t[0], t[1]]);
            if (tiles.length) refs.push({ peer: pid, id: f.row.id, tiles, ...scope });
          }
        }
        continue;
      }
      const latestEntry = g.fails.at(-1);
      const latest = latestEntry?.row;
      if (validActId(latest?.id)) {
        const liveTiles = latestEntry?.live || [];
        const covered = g.facility
          || (liveTiles.length > 0
            ? liveTiles.some((t) => rendered.shownTiles?.has(`${t[0]},${t[1]}`))
            : latest.target?.type === 'area');
        if (covered) {
          refs.push({ id: latest.id, ...scope });
        }
      } else if (latest?._wm && rendered.shownTiles?.size) {
        const keptTiles = latest._wm.tiles.filter((t) => rendered.shownTiles.has(`${t[0]},${t[1]}`));
        if (keptTiles.length) {
          refs.push({
            wm: { ...latest._wm, ...scope, tiles: keptTiles },
            ...scope,
          });
        }
      }
    }
  }
  return { text: lines.join('\n'), refs };
}

export function factsText(groups, opts = {}) {
  return renderFacts(groups, opts).text;
}

export const REASK_END = '앞선 답은 아직 게임에 전해지지 않았고, 다시 쓴 답만 전해진다. 이 사실을 보고 계획을 고치거나, 그대로 가도 되면 앞선 답을 그대로 다시 쓴다(JSON 하나, say·order·standing·direction·project를 포함한 답 전체). recall은 쓰지 않는다.';
// what is added to the member's turn when it is asked once more (the facts block between its first answer and the request)
export function reaskText(answer, facts) {
  return ['', `너의 앞선 답: ${JSON.stringify(answer)}`, facts, REASK_END].join('\n');
}

// Whether the new answer keeps the failed facility work or farm location (kept_place in the log).
export function keptPlace(answer, groups, plots, activeBase = 0) {
  const steps = answerSteps(answer);
  return groups.some((g) => steps.some((s) => {
    if (g.facility) return sameWork(s, g.fails.at(-1).row);
    if (s.do !== 'farm' || !s.mode || `farm.${s.mode}|${s.item}` !== g.work) return false;
    if (g.source === 'peer') {
      if (!s.where) return false;
      if (s.where === 'farm' || s.where === 'tiles') return g.baseIdx === activeBase;
      return g.tiles.some((t) => inWhere(t[0], t[1], s.where, plots));
    }
    return g.tiles.length ? g.tiles.some((t) => inWhere(t[0], t[1], s.where, plots)) : sameWhere(s.where, g.where);
  }));
}

// ---------------------------------------------------------------- one decision

export const LOG_FILE = 'fail-recheck.jsonl';
export const OFF_FILE = 'fail-recheck.off';
export const CARRY_TTL_MS = 30 * 60000;
const LASTING_KEYS = ['standing', 'direction', 'project', 'project_why'];
const stepsOf = (a) => ({ goal: a?.goal ?? null, plan: a?.plan ?? null });

// on(): the switch (config failRecheck.on and logs/fail-recheck.off, read on every call); members: the members asked (null: all).
// One decision (run): a set answer with farm or named facility work -> its failure groups (failGroups) -> those not in this decision's
// prompt -> asked once more when one more call fits (lastCallSec >= the member's p90), else the facts go into the member's next turn
// (carried: once, within CARRY_TTL_MS, in the bridge's memory only). The second answer replaces the first only when it is an answer
// (no recall) that passes the answer's shape check; else the first stays and the facts go to the next turn. Never throws.
export function createFailRecheck({ on = () => true, logAnswer = () => false, members = null, logsDir = null, now = () => Date.now() }) {
  const shouldLogAnswer = typeof logAnswer === 'function' ? logAnswer : () => false;
  const carry = new Map();   // world/member -> {atMs, nowSec, hostName, memberNames, world, member, hasPeer, ownFull, entries}
  const write = (o) => { if (!logsDir) return; try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify({ t: new Date(now()).toISOString(), ...o }) + '\n'); } catch { /* the log never stops a decision */ } };
  const brief = (L) => {
    const peerGroups = L.groups.filter((g) => g.source === 'peer').length;
    return {
      groups: L.groups.length,
      ...(peerGroups > 0 ? { peer_groups: peerGroups } : {}),
      present: L.present, reasked: !!L.reasked, reask_ok: L.reask_ok, reask_ms: L.reask_ms,
      not_asked: L.not_asked, changed: L.changed, kept_place: L.kept_place,
      facts_chars: L.facts_chars, find_ms: L.find_ms, next_turn: L.next_turn || undefined, error: L.error,
    };
  };
  const makeCarry = (left, { store, nowSec, hostName, memberNames, world, member }) => {
    const ownGroups = left.filter((g) => g.source !== 'peer');
    const ownFull = ownGroups.length ? renderFacts(ownGroups, { store, nowSec, hostName, carried: true, world, member }) : { text: '', refs: [] };
    const hasPeer = left.some((g) => g.source === 'peer');
    const entries = left.map((g) => {
      if (g.source !== 'peer') {
        const r = renderFacts([g], { store, nowSec, hostName, carried: false, world, member });
        return { source: 'own', blockText: r.text, refs: r.refs };
      }
      return { source: 'peer', group: g };
    });
    return { atMs: now(), nowSec, hostName, memberNames, world, member, hasPeer, ownFull, entries };
  };
  const takeCarried = (key, opts = null) => {
    const c = carry.get(key);
    if (!c) return { text: '', refs: [] };
    carry.delete(key);
    if (now() - c.atMs > CARRY_TTL_MS) return { text: '', refs: [] };
    if (!c.hasPeer) return { text: c.ownFull.text, refs: c.ownFull.refs };
    try {
      const { peerBaseLive = null, ctx = null, getPeerStores = null } = opts || {};
      let scansBuilt = false, peerScans = null, teamIx = null;
      const ensureScans = () => {
        if (scansBuilt) return { peerScans, teamIx };
        scansBuilt = true;
        peerScans = new Map();
        const peerStores = typeof getPeerStores === 'function' ? getPeerStores() : null;
        if (peerStores?.size) {
          for (const [peerId, ps] of peerStores) if (ps) peerScans.set(peerId, cachedPeerScan(ps));
        }
        teamIx = buildTeamIndex(ownTimeIxOf(ctx?.store), [...peerScans.values()].map((s) => s.timeIx));
        return { peerScans, teamIx };
      };
      const rowPos = (scan, row, prevPos) => {
        if (!scan) return -1;
        const r = scan.rows[prevPos];
        if (r && r.id === row.id && r.run === row.run) return prevPos;
        return scan.rows.findIndex((x) => x.id === row.id && x.run === row.run);
      };
      const kept = [];
      for (const entry of c.entries) {
        if (entry.source !== 'peer') { kept.push(entry); continue; }
        const g = entry.group;
        if (g.facility) {
          const normW = g.placeKind === 'chest' ? normalizeChestWhere(g.where) : g.where;
          const liveFails = g.fails.filter((f) => {
            const peerLive = peerBaseLive?.peers?.get(f.peerId);
            const { wayId, wayAt } = f.row.state || {};
            return !!peerLive && !!wayId && !!wayAt && !!peerLive.noPath?.has([wayId, ...wayAt].join(','));
          });
          if (!liveFails.length) continue;
          const { peerScans: scans, teamIx: tix } = ensureScans();
          const activeFails = liveFails.filter((f) => {
            const scan = scans.get(f.peerId);
            if (scan) {
              const end = scan.ends.get(f.row.run);
              if (end != null && (scan.ownIx.reached.get(normW) ?? -1) > end) return false;
            }
            const failT = f.row.t || 0;
            if (failT > 0 && (tix.reachedT.get(normW) ?? 0) > failT) return false;
            return true;
          });
          if (!activeFails.length) continue;
          const latest = activeFails.at(-1);
          const peerMember = latest.peerId;
          const peerName = c.memberNames?.[peerMember] || (peerMember === g.peerMember ? g.peerName : peerMember);
          const rebuilt = {
            ...g,
            peerMember,
            peerName,
            act: g.placeOnly ? latest.row.act : g.act,
            fails: activeFails,
          };
          const rendered = renderFacts([rebuilt], { store: null, nowSec: c.nowSec, hostName: c.hostName, carried: false, world: c.world, member: c.member });
          kept.push({ source: 'peer', blockText: rendered.text, refs: rendered.refs });
          continue;
        }
        const checkActiveBase = g.where === 'farm' || g.where === 'tiles';
        const tileList = g.tileMeta || [];
        const liveTiles = tileList.filter((t) => {
          const peerLive = peerBaseLive?.peers?.get(t.peerId);
          if (!peerLive) return false;
          if (g.reasonKind === 'gm') {
            const seed = t.seed || g.item;
            return (peerLive.farmGm || []).some(([gx, gy, s, b]) =>
              gx === t.x && gy === t.y && s === seed && (!checkActiveBase || b === peerBaseLive.activeBase));
          }
          return (peerLive.farmNs || []).some(([nx, ny, b]) =>
            nx === t.x && ny === t.y && (!checkActiveBase || b === peerBaseLive.activeBase));
        });
        if (!liveTiles.length) continue;
        const { peerScans: scans, teamIx: tix } = ensureScans();
        const surviving = liveTiles.filter((t) => {
          const tk = `${t.x},${t.y}`;
          const scan = scans.get(t.peerId);
          if (scan) {
            const curPos = rowPos(scan, t.row, t.pos);
            if (curPos >= 0) {
              if (g.reasonKind === 'ns') {
                if ((scan.ownIx.doneTile.get(tk) ?? -1) > curPos) return false;
              } else {
                if ((scan.ownIx.done.get(`${t.row.act}|${itemName(t.row.item)}|${tk}`) ?? -1) > curPos) return false;
              }
              if (groundChangedPos(scan.ownIx.ground, tk, curPos, t.ground)) return false;
            }
          }
          if (t.failT > 0) {
            if (g.reasonKind === 'ns') {
              if ((tix.doneTileT.get(tk) ?? 0) > t.failT) return false;
            } else {
              if ((tix.doneT.get(`${t.row.act}|${itemName(t.row.item)}|${tk}`) ?? 0) > t.failT) return false;
            }
            if (groundChangedTime(tix.groundT, tk, t.failT, t.ground)) return false;
          }
          return true;
        });
        if (!surviving.length) continue;
        const byRow = new Map();
        for (const st of surviving) {
          let ent = byRow.get(st.pos);
          if (!ent) {
            ent = { row: st.row, pos: st.pos, peerId: st.peerId, live: [], changed: [], unknownMore: 0, stale: false };
            byRow.set(st.pos, ent);
          }
          ent.live.push([st.x, st.y, st.ground]);
        }
        const rebuiltFails = [...byRow.values()].sort((a, b) => (a.row.t || 0) - (b.row.t || 0) || a.pos - b.pos);
        const rebuilt = {
          ...g,
          tiles: surviving.map((t) => [t.x, t.y, t.ground]),
          fails: rebuiltFails,
        };
        const rendered = renderFacts([rebuilt], { store: null, nowSec: c.nowSec, hostName: c.hostName, carried: false, world: c.world, member: c.member });
        kept.push({ source: 'peer', blockText: rendered.text, refs: rendered.refs });
      }
      if (!kept.length) return { text: '', refs: [] };
      if (kept.every((e) => e.source !== 'peer')) return { text: c.ownFull.text, refs: c.ownFull.refs };
      const allPeer = kept.every((e) => e.source === 'peer');
      const head = allPeer
        ? '지난 판단에서 묻지 못한 지난 동료 실패 사실(기지 안 참고) — 그 판단의 답이 고른 계획과 같은 일·자리에서 동료가 전에 안 된 기록이다:'
        : '지난 판단에서 묻지 못한 지난 실패 사실 — 그 판단의 답이 고른 계획과 같은 일에서 전에 안 된 기록이다:';
      return { text: [head, ...kept.map((e) => e.blockText)].join('\n'), refs: kept.flatMap((e) => e.refs) };
    } catch {
      return { text: c.ownFull.text, refs: c.ownFull.refs };
    }
  };
  return {
    on: (member) => !!on() && (!members || members.includes(member)),
    // the facts a decision could not ask about, for this member's next turn (taken once; peer items are revalidated before injection)
    takeCarried,
    carried(key, opts = null) {
      return takeCarried(key, opts).text;
    },
    resultChain({ ctx, report, goalFacts = null, side = null, nowSec = now() / 1000, hostName = '' } = {}) {
      try { return ctx?.store ? resultHostChain({ store: ctx.store, report, goalFacts, side, nowSec, hostName }) : ''; }
      catch { return ''; }
    },
    async run({ loop, chat, itemNames, protectedNames, stripStrategy = false, baseTurn, budget = 0, recvAt, deadlineMs, p90Sec = 10, aborted = () => false, member, world, key = `${world}/${member}`, ctx = null, reportId = null, trigger, hostName = '', shown = null, noPathLive = null, peerBaseLive = null, memberNames = null, getPeerStores = null }) {
      const first = loop?.answer;
      if (!first || loop.error || loop.nameError || first.decision !== 'set' || !ctx?.store) return null;
      const firstProbe = structuredClone(first);
      takeFields(firstProbe);
      if (shape(firstProbe, [], [])) return null;
      const hasAnyNoPath = (noPathLive?.size || 0) > 0 || hasPeerNoPath(peerBaseLive);
      const steps = answerSteps(first).filter((s) => (s.do === 'farm' && s.mode) || (hasAnyNoPath && accessStep(s)));
      if (!steps.length) return null;
      const L = { member, world, report_id: reportId, trigger,
        steps: steps.map((s) => facilityStep(s) ? facilityKey(s) : (chestStep(s) || maintainStep(s)) ? placeKey(s) : `${s.mode} ${s.item || '-'} ${s.where || '-'}`),
        groups: [], reasked: false };
      const t0 = now();
      let groups, plots, own;
      const shownCache = new Map();
      const isShown = (g) => {
        if (shownCache.has(g)) return shownCache.get(g);
        const hit = isGroupShown(shown, g, { world, member });
        shownCache.set(g, hit);
        return hit;
      };
      try {
        plots = steps.some(s => s.do === 'farm') ? plotSet(readFarmPlots(ctx.store.dir)) : null;
        own = collectOwnGroups(ctx.store, steps, { plots, noPathLive, cap: false, withChain: false });
        const ownPickedCount = own.groups.length
          ? selectFreshGroups(own.groups.filter((g) => !isShown(g))).length
          : 0;
        let peerGroups = [];
        if (ownPickedCount < LIMITS.perDecision && peerBaseLive?.peers?.size > 0 && typeof getPeerStores === 'function'
          && stepsIntersectPeerBaseLive(steps, peerBaseLive, plots)) {
          const peerStores = getPeerStores();
          if (peerStores?.size) {
            peerGroups = collectPeerGroups(steps, {
              plots, ownStore: ctx.store, ownUsed: own.ownUsed, ownFarmTiles: own.ownFarmTiles,
              peerBaseLive, peerStores, member, memberNames,
            });
          }
        }
        groups = [...own.groups, ...peerGroups];
      } catch (e) { L.error = String(e?.message || e).slice(0, 200); write(L); return null; }
      L.find_ms = now() - t0;
      if (!groups.length) return null;
      const logGroups = groups => groups.map((g) => ({
        key: g.key,
        source: g.source === 'peer' ? 'peer' : 'own',
        ...(g.source === 'peer' ? { peer_member: g.peerMember } : {}),
        step: g.step.i,
        runs: [...new Set(g.fails.map((x) => x.row.run))],
        ids: g.fails.map((x) => x.row.id),
        tiles: g.tiles.length,
        changed: g.fails.reduce((a, x) => a + x.changed.length, 0),
        unknown_more: g.fails.reduce((a, x) => a + x.unknownMore, 0),
        chain: g.source === 'peer' ? null : (g.chain.fixed ? { fixed: g.chain.fixed.chat.id, run: g.chain.fixed.seg.run } : g.chain.doneElse ? { done_else: g.chain.doneElse.run } : null),
        open: g.source === 'peer' ? [] : g.chain.open.map((l) => l.chat.id),
      }));
      const handle = {
        facts: null, peerAsked: false, log: L,
        done(went = true) {
          L.went = !!went;
          write(L);
          return brief(L);
        },
      };
      const gone = () => { if (!aborted()) return false; loop.error = 'aborted'; loop.detail = '모드가 연결을 끊음'; delete loop.answer; L.not_asked = L.not_asked || 'aborted'; return true; };
      try {
        const turn0 = composeTurn(baseTurn, loop.rounds || [], { searchesLeft: 0, budget, forceFinal: false });
        const seen = new Set(groups.filter(g => isShown(g)));
        const seenIds = new Set();
        const seenUnique = new Set();
        for (const g of groups) {
          if (!seen.has(g)) continue;
          const pid = groupPickId(g);
          if (seenIds.has(pid)) continue;
          seenIds.add(pid);
          seenUnique.add(g);
        }
        const fresh = groups.filter(g => !seen.has(g));
        const selected = new Set(selectFreshGroups(fresh));
        for (const g of groups) {
          if (g.source !== 'peer' && !g.chain && (seenUnique.has(g) || selected.has(g))) {
            g.chain = g.first >= 0 ? hostChain(own.rec, g, plots) : { fixed: null, open: [], doneElse: null };
          }
        }
        L.groups = logGroups(groups.filter(g => seenUnique.has(g) || selected.has(g)));
        L.present = seenUnique.size;
        const left = groups.filter(g => selected.has(g));
        if (!left.length) { L.not_asked = 'present'; return handle; }
        const nowSec = (ctx.recvAt > 0 ? ctx.recvAt : now()) / 1000;
        const display = s => itemNames ? itemNames.translateText(s, { protectedNames, protectQuotes: false }) : s;
        const facts = renderFacts(left, { store: ctx.store, nowSec, hostName, world, member, display }).text;
        L.facts_chars = facts.length; L.asked_groups = left.map((g) => g.key);
        L.facts_text = facts;   // the block as the member reads it (fail-recheck.jsonl only; the prompt dump keeps the first turn)
        const deadline = recvAt + deadlineMs;
        const sec = lastCallSec((deadline - now()) / 1000);
        if (!sec || sec < p90Sec) {
          L.not_asked = 'no_time'; L.left_s = Math.round((deadline - now()) / 1000);
          carry.set(key, makeCarry(left, { store: ctx.store, nowSec, hostName, memberNames, world, member })); L.next_turn = true;
          return handle;
        }
        const followUp = reaskText(loop.raw ?? first, facts).trimStart();
        const turn = `${turn0}\n${reaskText(loop.raw ?? first, facts)}`;
        const r2 = await chat(turn, sec, { followUp });
        loop.calls.push({ ms: r2?.ms, ok: !!r2?.ok, timeoutSec: sec, chars: turn.length, usage: r2?.usage || null, fail_reask: true });
        L.reasked = true; L.reask_ms = r2?.ms;
        handle.peerAsked = left.some((g) => g.source === 'peer');
        if (gone()) return handle;
        const a2 = r2?.ok ? firstJson(r2.text) : null;
        // the second answer passes the same shape check as any answer to the mod (on a copy, without the lasting fields)
        const next = a2 && a2.decision !== 'recall' ? answerFields(a2, r2, loop.calls, itemNames, 3, { stripStrategy }) : null;
        const probe = next && !next.nameError ? structuredClone(next.answer) : null;
        if (probe) takeFields(probe);
        const bad2 = probe ? shape(probe, [], []) : next?.nameError;
        if (!a2 || a2.decision === 'recall' || bad2) {
          L.reask_ok = false; L.reask_error = !r2?.ok ? String(r2?.detail || 'failed').slice(0, 200) : !a2 ? 'parse' : bad2 ? `shape: ${bad2}` : 'recall';
          carry.set(key, makeCarry(left, { store: ctx.store, nowSec, hostName, memberNames, world, member })); L.next_turn = true;
          return handle;
        }
        L.reask_ok = true;
        Object.assign(loop, next);
        const { answer } = next;
        handle.facts = facts;
        try { if (shouldLogAnswer()) L.reask_answer = String(r2.text || '').slice(0, 2000); } catch {}
        L.first = stepsOf(first); L.final = stepsOf(answer);
        L.changed = JSON.stringify(L.first) !== JSON.stringify(L.final) || first.decision !== answer.decision;
        L.kept_place = keptPlace(answer, left, plots, peerBaseLive?.activeBase ?? 0);
        const lastingDiff = LASTING_KEYS.filter((k) => JSON.stringify(first[k] ?? null) !== JSON.stringify(answer[k] ?? null));
        if (lastingDiff.length) L.lasting_diff = lastingDiff;
        return handle;
      } catch (e) { L.error = String(e?.message || e).slice(0, 200); return handle; }
    },
  };
}
