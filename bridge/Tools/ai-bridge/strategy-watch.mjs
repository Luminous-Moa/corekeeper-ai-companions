// strategy-watch.mjs — recall-condition ("떠올릴 때") matcher & single-round follow-up recheck attached to Opus memos.
// Lives on strategy-memos.jsonl entries (`memo.watch`) with no arbitrary count cap:
//   - Keyed by normalized action verbs (`do`) and game/spatial/person graph keys (`o:*`, `cell:*`, `area:*`, `p:*`).
//   - Lifecycle follows memo `supersedes`, goal-bound `scope: "goal"` (`goal_id`), and optional `expires_play_sec`.
//   - Re-asks Sonnet at most once per active memo within a surface session before the HTTP reply reaches the mod,
//     automatically discarding the first answer's `say` when replaced.
import { answerFields, composeTurn, firstJson } from './recall-loop.mjs';
import { takeFields } from './lasting.mjs';
import { shape } from './protocol.mjs';
import { BIOME_KO } from './memderive.mjs';
import { displayKo, normKey } from './item-names.mjs';

export const VALID_WATCH_DO = new Set([
  'gather', 'craft', 'smelt', 'store', 'take', 'give', 'drop', 'place',
  'equip', 'unequip', 'hold', 'use', 'farm', 'cook', 'goto', 'home',
  'maintain', 'explore', 'follow', 'recover_grave', 'sleep', 'look', 'sort_chest', 'hunt', 'pickup', 'clear_floor',
]);
export const WATCH_UNCHANGED_COOLDOWN_PLAY_SEC = 900;

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
const cut = (s, n) => {
  const t = String(s || '').replace(/\s+/g, ' ').trim();
  return t.length > n ? `${t.slice(0, n - 1)}…` : t;
};

export function supersedesIdsOf(val) {
  const raw = Array.isArray(val) ? val : (typeof val === 'string' ? val.split(/[\s,]+/) : []);
  const out = [];
  for (const tok of raw) {
    const t = str(tok);
    if (!/^m:?\d+$/i.test(t)) continue;
    const id = `m${t.replace(/^m:?/i, '')}`;
    if (!out.includes(id)) out.push(id);
  }
  return out;
}

export function isMemoCooledDown(memoId, byId, cdMap, visited = new Set()) {
  if (!memoId || !cdMap?.size || visited.has(memoId)) return false;
  visited.add(memoId);
  try {
    if (cdMap.has(memoId)) return true;
    const parents = supersedesIdsOf(byId?.get(memoId)?.supersedes);
    return parents.length > 0 && parents.every((p) => isMemoCooledDown(p, byId, cdMap, visited));
  } finally {
    visited.delete(memoId);
  }
}

export function tileToCell(x, y) {
  if (!Number.isFinite(x) || !Number.isFinite(y)) return null;
  return `cell:${Math.floor(x / 16)},${Math.floor(y / 16)}`;
}

export function parseTileXY(raw) {
  const s = str(raw);
  if (!s) return null;
  const m = /@([+-]?\d+)\s*,\s*([+-]?\d+)/.exec(s)
    || /(?:tile|chest|pot|station|boss|ore|water|area|rect|line|base):\s*([+-]?\d+)\s*,\s*([+-]?\d+)/i.exec(s)
    || /\(\s*([+-]?\d+)\s*,\s*([+-]?\d+)\s*\)/.exec(s)
    || /^\s*([+-]?\d+)\s*,\s*([+-]?\d+)(?:\s|$)/.exec(s);
  if (!m) return null;
  const x = Number(m[1]), y = Number(m[2]);
  return Number.isSafeInteger(x) && Number.isSafeInteger(y) ? [x, y] : null;
}

function parseCellsFromWhere(raw) {
  const s = str(raw);
  if (!s) return { cells: [], destCell: null };
  const box = /^(?:rect|line):\s*([+-]?\d+)\s*,\s*([+-]?\d+)\s*,\s*([+-]?\d+)\s*,\s*([+-]?\d+)/i.exec(s);
  if (box) {
    const coords = [Number(box[1]), Number(box[2]), Number(box[3]), Number(box[4])];
    if (coords.every(Number.isSafeInteger)) {
      const c1x = Math.floor(coords[0] / 16), c1y = Math.floor(coords[1] / 16);
      const c2x = Math.floor(coords[2] / 16), c2y = Math.floor(coords[3] / 16);
      const loX = Math.min(c1x, c2x), hiX = Math.max(c1x, c2x);
      const loY = Math.min(c1y, c2y), hiY = Math.max(c1y, c2y);
      const cells = [];
      for (let cx = loX; cx <= hiX && cells.length < 64; cx++) {
        for (let cy = loY; cy <= hiY && cells.length < 64; cy++) {
          cells.push(`cell:${cx},${cy}`);
        }
      }
      const endCell = `cell:${c2x},${c2y}`;
      if (!cells.includes(endCell)) cells.push(endCell);
      return { cells, destCell: endCell };
    }
  }
  const one = parseTileXY(s);
  const c = one ? tileToCell(one[0], one[1]) : null;
  return { cells: c ? [c] : [], destCell: c };
}

const cellAreaCache = new WeakMap();
function cellAreasFromCtx(ctx) {
  const rows = ctx?.store?.rows?.();
  if (!Array.isArray(rows) || !rows.length) return new Map();
  let cached = cellAreaCache.get(rows);
  if (!cached || cached.n > rows.length) {
    cached = { n: 0, m: new Map() };
    cellAreaCache.set(rows, cached);
  }
  for (; cached.n < rows.length; cached.n++) {
    const r = rows[cached.n];
    // `base_set` records target base cell alongside the setter's standing biome, which can differ when setting a remote base.
    if (!r?.area || r.kind === 'base_set') continue;
    let ck = null;
    if (Array.isArray(r.cell) && r.cell.length >= 2) ck = `cell:${r.cell[0]},${r.cell[1]}`;
    else {
      const pl = ctx.store.place?.(r);
      if (Array.isArray(pl?.cell) && pl.cell.length >= 2) ck = `cell:${pl.cell[0]},${pl.cell[1]}`;
      else if (Array.isArray(pl?.tile) && pl.tile.length >= 2) ck = tileToCell(pl.tile[0], pl.tile[1]);
      else if (Number.isFinite(pl?.x) && Number.isFinite(pl?.y)) ck = tileToCell(pl.x, pl.y);
    }
    if (ck) cached.m.set(ck, `area:${r.area}`);
  }
  return cached.m;
}

// Parses raw `watch` object from Opus JSON before link normalization.
export function parseRawWatch(raw) {
  if (!isObj(raw)) return null;
  const rawDo = Array.isArray(raw.do) ? raw.do : (typeof raw.do === 'string' ? [raw.do] : []);
  const doList = [...new Set(rawDo.map((d) => str(d).toLowerCase()).filter((d) => VALID_WATCH_DO.has(d)))];
  const rawTargets = Array.isArray(raw.targets)
    ? raw.targets
    : (Array.isArray(raw.keys) ? raw.keys : (typeof raw.targets === 'string' ? [raw.targets] : []));
  const targets = rawTargets.map((t) => str(t)).filter(Boolean);
  const note = cut(str(raw.note || raw.when || raw.why), 200);
  const scope = str(raw.scope).toLowerCase() === 'goal' ? 'goal' : 'always';
  const ttlMin = Number(raw.ttl_min);
  return {
    do: doList,
    targets,
    ...(note ? { note } : {}),
    scope,
    ...(Number.isFinite(ttlMin) && ttlMin > 0 ? { ttlMin } : {}),
  };
}

// Normalizes a parsed watch against verified game/spatial/person keys and binds goal/time lifecycle metadata.
export function normalizeMemoWatch(parsedWatch, normalizeLinksFn, linkEnv, { goalId = null, playSec = 0 } = {}) {
  if (!isObj(parsedWatch)) return null;
  const isMatchableKey = (k) => k.startsWith('o:') || k.startsWith('cell:') || k.startsWith('area:') || k.startsWith('p:');
  const keys = parsedWatch.targets?.length
    ? normalizeLinksFn(parsedWatch.targets, linkEnv).filter(isMatchableKey)
    : [];
  // When Opus explicitly named targets that all failed verification (e.g. unseen spoiler item), drop the watch rather than broadening it.
  if (parsedWatch.targets?.length && !keys.length) return null;
  const doList = Array.isArray(parsedWatch.do) ? parsedWatch.do.filter((d) => VALID_WATCH_DO.has(d)) : [];
  if (!doList.length && !keys.length) return null;

  const scope = (parsedWatch.scope === 'goal' && goalId) ? 'goal' : 'always';
  const note = str(parsedWatch.note);
  const out = {
    ...(doList.length ? { do: doList } : {}),
    ...(keys.length ? { keys } : {}),
    ...(note ? { note } : {}),
    scope,
    ...(scope === 'goal' && goalId ? { goal_id: goalId } : {}),
    ...(parsedWatch.ttlMin > 0 ? { expires_play_sec: Math.round((Number(playSec) || 0) + parsedWatch.ttlMin * 60) } : {}),
  };
  return out;
}

export function isWatchDropped(memo) {
  return Number.isInteger(memo?.watch_dropped_at_rev) && memo.watch_dropped_at_rev > 0;
}

export function isWatchActive(memo, { currentGoalId = null, playSec = null } = {}) {
  const w = memo?.watch;
  if (!isObj(w)) return false;
  if (isWatchDropped(memo)) return false;
  const hasDo = Array.isArray(w.do) && w.do.length > 0;
  const hasKeys = Array.isArray(w.keys) && w.keys.length > 0;
  if (!hasDo && !hasKeys) return false;
  if (w.scope === 'goal' && w.goal_id && currentGoalId && w.goal_id !== currentGoalId) return false;
  if (w.scope === 'goal' && w.goal_id && !currentGoalId) return false;
  if (Number.isFinite(w.expires_play_sec) && Number.isFinite(playSec) && playSec >= w.expires_play_sec) return false;
  return true;
}

export function formatWatchRemaining(watch, { active = null, dropped = false, inactiveReason = '', playSec = null, currentGoalId = null } = {}) {
  if (!isObj(watch)) return '';
  if (inactiveReason) return inactiveReason;
  if (dropped === true) return '알람 해제됨';
  if (Boolean(currentGoalId && watch.scope === 'goal' && watch.goal_id && watch.goal_id !== currentGoalId)) return '목표 만료';
  if (Number.isFinite(watch.expires_play_sec)) {
    if (Number.isFinite(playSec)) {
      const remSec = watch.expires_play_sec - playSec;
      if (remSec <= 0) return '시한 지남';
      const remMin = Math.ceil(remSec / 60);
      if (remMin < 60) return `남은 ${remMin}분`;
      if (remMin % 60 === 0) return `남은 ${remMin / 60}시간`;
      return `남은 ${Math.floor(remMin / 60)}시간 ${remMin % 60}분`;
    }
    return '시한 있음';
  }
  if (watch.scope === 'goal') return '';
  return '무기한';
}

export function formatWatchTag(watch, keyLabelFn = (k) => k, { active = null, dropped = false, inactiveReason = '', playSec = null, currentGoalId = null } = {}) {
  if (!isObj(watch)) return '';
  const parts = [];
  if (inactiveReason) {
    parts.push(inactiveReason);
  } else if (dropped === true) {
    parts.push('알람 해제됨');
  } else if (active === false) {
    parts.push('만료');
  }
  if (watch.do?.length) parts.push(`행동:${watch.do.join('·')}`);
  if (watch.keys?.length) parts.push(`대상:${watch.keys.map((k) => keyLabelFn(k)).join('·')}`);
  if (watch.scope === 'goal' && watch.goal_id) parts.push(`${watch.goal_id} 동안`);
  if (!inactiveReason && dropped !== true) {
    const rem = formatWatchRemaining(watch, { active, dropped, playSec, currentGoalId });
    if (rem) parts.push(rem);
  }
  if (watch.note) parts.push(watch.note);
  return parts.join(' | ');
}

export function watchDedupKey(watch, basePlaySec = 0) {
  if (!isObj(watch)) return null;
  const doList = Array.isArray(watch.do) ? [...watch.do].sort() : [];
  const keyList = Array.isArray(watch.keys) ? [...watch.keys].sort() : [];
  const ttlMin = Number.isFinite(watch.expires_play_sec)
    ? Math.max(0, Math.round((watch.expires_play_sec - (Number(basePlaySec) || 0)) / 60))
    : null;
  return JSON.stringify({
    do: doList,
    keys: keyList,
    note: str(watch.note),
    scope: watch.scope === 'goal' ? 'goal' : 'always',
    goal_id: watch.scope === 'goal' ? str(watch.goal_id) : '',
    ttl_min: ttlMin,
  });
}

// What a Deep-Thought memo is, said wherever a memo's words are shown.
export const MEMO_NOTE = '당시 내 기록, 관찰 사실 아님';

function resolveObjectKey(rawName, game) {
  const q = str(rawName).replace(/#v\d+$/i, '').trim();
  if (!q || !game?.nodes) return null;
  if (/^o:\d+$/.test(q) && game.nodes[q]) return q;
  if (game.byName?.has(q)) return game.byName.get(q);
  const ql = q.toLowerCase(), qn = normKey(q);
  for (const [k, n] of Object.entries(game.nodes)) {
    if (!k.startsWith('o:') || !n) continue;
    const cands = [n.name, n.ko, displayKo(n), n.en, ...(Array.isArray(n.alias) ? n.alias : [])].filter(Boolean);
    if (cands.some((c) => c.toLowerCase() === ql || normKey(c) === qn)) return k;
  }
  return null;
}

function collectKnownCellsForObject(objKey, { report, ctx, game }) {
  const cells = new Set();
  if (!objKey) return cells;
  const node = game?.nodes?.[objKey];
  const names = node ? [node.name, node.ko, displayKo(node), node.en].filter(Boolean) : [];

  // 1. Live report.state.world.places lines (e.g. "boss:BossLarva@-50,182 ...", "ore:CopperOre@-128,-28 ...")
  const places = Array.isArray(report?.state?.world?.places) ? report.state.world.places : [];
  for (const line of places) {
    const s = String(line || '');
    const pref = /(?:^|\s)[a-z]+:([^@\s]+)(?:@|\s|$)/i.exec(s);
    const hitExact = pref ? resolveObjectKey(pref[1], game) === objKey : false;
    if (hitExact || (!pref && names.some((nm) => nm && new RegExp(`(?<![A-Za-z가-힣])${nm.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?![A-Za-z가-힣])`, 'i').test(s)))) {
      const xy = parseTileXY(s);
      const c = xy ? tileToCell(xy[0], xy[1]) : null;
      if (c) cells.add(c);
    }
  }

  // 2. Spatial memory (memPoints + rare finds + optional spatial()) and recent event places for remote gather/hunt targets
  if (ctx?.store) {
    try {
      const pts = ctx.store.memPoints?.() || [];
      for (const pt of Array.isArray(pts) ? pts : []) {
        const k = pt?.key || (pt?.id ? `o:${pt.id}` : null);
        if (k === objKey && Number.isFinite(pt?.x) && Number.isFinite(pt?.y)) {
          const c = tileToCell(pt.x, pt.y);
          if (c) cells.add(c);
        }
      }
      const rawMem = ctx.store.mem?.();
      if (Array.isArray(rawMem?.findId) && Array.isArray(rawMem?.findXY)) {
        for (let i = 0; i < rawMem.findId.length && 2 * i + 1 < rawMem.findXY.length; i++) {
          if (`o:${rawMem.findId[i]}` === objKey) {
            const c = tileToCell(Number(rawMem.findXY[2 * i]), Number(rawMem.findXY[2 * i + 1]));
            if (c) cells.add(c);
          }
        }
      }
    } catch { /* memPoints/mem lookup is best-effort */ }
    if (!cells.size) {
      try {
        const sp = ctx._watchSpatial ?? (ctx._watchSpatial = ctx.store.spatial?.() || null);
        if (sp) {
          for (const list of [sp.ores, sp.finds, sp.stations]) {
            for (const it of Array.isArray(list) ? list : []) {
              const k = it?.key || (it?.id ? `o:${it.id}` : null) || (it?.kind ? resolveObjectKey(it.kind, game) : null);
              if (k === objKey && Number.isFinite(it?.x) && Number.isFinite(it?.y)) {
                const c = tileToCell(it.x, it.y);
                if (c) cells.add(c);
              }
            }
          }
        }
      } catch { /* DbStore.spatial throws when LINKS.spatial is off; covered by memPoints + mem above */ }
    }
    try {
      const rows = ctx.store.rows ? ctx.store.rows() : [];
      for (let i = rows.length - 1, seen = 0; i >= 0 && seen < 200; i--, seen++) {
        const r = rows[i];
        const rKeys = [...(r?.keys || []), ...(r?.ents || [])];
        if (!rKeys.includes(objKey)) continue;
        const pl = ctx.store.place?.(r);
        if (Array.isArray(pl?.cell) && pl.cell.length >= 2) cells.add(`cell:${pl.cell[0]},${pl.cell[1]}`);
        else if (Array.isArray(pl?.tile) && pl.tile.length >= 2) {
          const c = tileToCell(pl.tile[0], pl.tile[1]);
          if (c) cells.add(c);
        } else if (Number.isFinite(pl?.x) && Number.isFinite(pl?.y)) {
          const c = tileToCell(pl.x, pl.y);
          if (c) cells.add(c);
        }
      }
    } catch { /* event place lookup is best-effort */ }
  }
  return cells;
}

function resolveBaseCells(report, ctx, meTileXY = null) {
  let mainCell = null;
  let outpostCellNearMe = null;
  try {
    const sb = ctx?.store?.base?.();
    if (sb?.world) {
      const main = sb.world.main;
      // In bases.json v1, `main: null` explicitly means the Core at (0,0) (see memquery.mjs placePoint).
      mainCell = (main && Number.isInteger(main.x) && Number.isInteger(main.y))
        ? tileToCell(main.x, main.y)
        : tileToCell(0, 0);
      if (meTileXY && Array.isArray(sb.world.outposts)) {
        for (const op of sb.world.outposts) {
          if (Number.isFinite(op?.x) && Number.isFinite(op?.y) && Math.hypot(op.x - meTileXY[0], op.y - meTileXY[1]) <= 32) {
            outpostCellNearMe = tileToCell(op.x, op.y);
            break;
          }
        }
      }
    } else if (Array.isArray(sb?.own) && sb.own.length >= 2) {
      mainCell = tileToCell(Number(sb.own[0]), Number(sb.own[1]));
    }
  } catch { /* best-effort store base lookup */ }

  if (!mainCell) {
    const b = report?.state?.world?.base;
    if (Array.isArray(b) && b.length >= 2) mainCell = tileToCell(Number(b[0]), Number(b[1]));
    else if (typeof b === 'string') {
      const xy = parseTileXY(b);
      if (xy) mainCell = tileToCell(xy[0], xy[1]);
    } else if (isObj(b)) {
      for (const cand of [b.where, b.tile, b.at, b.main]) {
        if (Array.isArray(cand) && cand.length >= 2) { mainCell = tileToCell(Number(cand[0]), Number(cand[1])); break; }
        const xy = parseTileXY(cand);
        if (xy) { mainCell = tileToCell(xy[0], xy[1]); break; }
      }
    }
  }
  return { mainCell, outpostCellNearMe };
}

function resolveExplicitBiomeKey(whereStr) {
  const s = str(whereStr);
  if (!s) return null;
  const raw = /^area:\s*(.+)$/i.test(s) ? s.replace(/^area:\s*/i, '').trim() : s;
  if (/^-?\d+\s*,\s*-?\d+$/.test(raw) || raw.includes('@') || raw.includes(':')) return null;
  const ql = raw.toLowerCase();
  for (const [en, ko] of Object.entries(BIOME_KO)) {
    if (en.toLowerCase() === ql || ko.toLowerCase() === ql || ko.split(/[()·]/).some((x) => x && x.trim().toLowerCase() === ql)) {
      return `area:${en}`;
    }
  }
  return null;
}

// Extracts per-step { do, keys: Set } from a `decision: "set"` answer.
export function extractAnswerStepTargets(answer, {
  report = null, ctx = null, game = null, knownPeople = [], memberNames = {}, hostName = '',
} = {}) {
  if (!isObj(answer) || answer.decision !== 'set') return [];
  const rawSteps = Array.isArray(answer.plan) && answer.plan.length
    ? answer.plan
    : (isObj(answer.goal) ? [answer.goal] : []);
  if (!rawSteps.length) return [];

  const cellAreas = cellAreasFromCtx(ctx);
  const meTileXY = Array.isArray(ctx?.tile) && ctx.tile.length >= 2
    ? [Number(ctx.tile[0]), Number(ctx.tile[1])]
    : parseTileXY(report?.state?.body?.me?.tile);
  const meCell = meTileXY ? tileToCell(meTileXY[0], meTileXY[1]) : null;
  const rawBiome = str(report?.state?.world?.biome || report?.state?.body?.me?.biome);
  const fallbackMeArea = rawBiome ? resolveExplicitBiomeKey(rawBiome) : null;
  const { mainCell: baseCell, outpostCellNearMe } = resolveBaseCells(report, ctx, meTileXY);

  const personByAlias = new Map();
  const effectiveHost = str(hostName || report?.state?.world?.host?.name || ctx?.store?.meta?.()?.hostName);
  if (effectiveHost) {
    personByAlias.set('host', effectiveHost);
    personByAlias.set('호스트', effectiveHost);
    personByAlias.set(effectiveHost.toLowerCase(), effectiveHost);
  }
  for (const [id, disp] of Object.entries(memberNames || {})) {
    const d = str(disp);
    if (!d) continue;
    personByAlias.set(str(id).toLowerCase(), d);
    personByAlias.set(d.toLowerCase(), d);
  }
  for (const p of knownPeople) {
    const d = str(p);
    if (d && !personByAlias.has(d.toLowerCase())) personByAlias.set(d.toLowerCase(), d);
  }

  const addCellWithArea = (keys, cellKey) => {
    if (!cellKey) return;
    keys.add(cellKey);
    const mappedArea = cellAreas.get(cellKey) || (cellKey === meCell ? fallbackMeArea : null);
    if (mappedArea) keys.add(mappedArea);
  };

  let cursorCell = meCell;
  const out = [];
  for (const st of rawSteps) {
    if (!isObj(st)) continue;
    const stepDo = str(st.do).toLowerCase();
    if (!stepDo) continue;
    const keys = new Set();

    const itemKey = st.item ? resolveObjectKey(st.item, game) : null;
    if (itemKey) keys.add(itemKey);
    const secondKey = st.second ? resolveObjectKey(st.second, game) : null;
    if (secondKey) keys.add(secondKey);

    const whereStr = str(st.where);
    const whereLow = whereStr.toLowerCase();
    const parsedWhere = whereStr ? parseCellsFromWhere(whereStr) : { cells: [], destCell: null };
    if (stepDo === 'home') {
      const homeDest = baseCell || tileToCell(0, 0);
      addCellWithArea(keys, homeDest);
      cursorCell = homeDest;
    } else if (whereStr) {
      const prefixHead = /^([A-Za-z]+):([^@]+?)(?:@|$)/.exec(whereStr);
      if (prefixHead) {
        const wObj = resolveObjectKey(prefixHead[2], game);
        if (wObj) keys.add(wObj);
      }
      if (whereLow === 'core') {
        const coreCell = tileToCell(0, 0);
        addCellWithArea(keys, coreCell);
        if (stepDo === 'goto') cursorCell = coreCell;
      } else if (whereLow === 'base') {
        const targetBase = (stepDo === 'place' && outpostCellNearMe && cursorCell === meCell)
          ? outpostCellNearMe
          : (baseCell || cursorCell);
        addCellWithArea(keys, targetBase);
        if (stepDo === 'goto' && targetBase) cursorCell = targetBase;
      } else if (parsedWhere.cells.length) {
        for (const c of parsedWhere.cells) addCellWithArea(keys, c);
        if (parsedWhere.destCell && (stepDo === 'goto' || stepDo === 'explore' || stepDo === 'gather' || stepDo === 'hunt' || stepDo === 'pickup' || stepDo === 'clear_floor')) {
          cursorCell = parsedWhere.destCell;
        }
      } else {
        addCellWithArea(keys, cursorCell);
      }
      const personHit = personByAlias.get(whereStr.replace(/^(?:p|player):\s*/i, '').trim().toLowerCase());
      if (personHit) keys.add(`p:${personHit}`);
      const explicitArea = resolveExplicitBiomeKey(whereStr);
      if (explicitArea) keys.add(explicitArea);
    } else {
      addCellWithArea(keys, cursorCell);
      if (stepDo === 'follow' && effectiveHost) keys.add(`p:${effectiveHost}`);
    }

    // For gather/hunt without explicit coordinates, include known spatial cells (and their mapped biomes) of the target object.
    if ((stepDo === 'gather' || stepDo === 'hunt') && itemKey && !parsedWhere.cells.length) {
      for (const c of collectKnownCellsForObject(itemKey, { report, ctx, game })) addCellWithArea(keys, c);
    }
    if (stepDo === 'hunt' && !itemKey && !parsedWhere.cells.length) {
      for (const k of [...keys]) {
        if (k.startsWith('o:')) {
          for (const c of collectKnownCellsForObject(k, { report, ctx, game })) addCellWithArea(keys, c);
        }
      }
    }

    out.push({ do: stepDo, keys });
  }
  return out;
}

export function matchWatchMemos(activeMemosList, stepTargets, { currentGoalId = null, playSec = null, askedMemoIds = null } = {}) {
  if (!Array.isArray(activeMemosList) || !activeMemosList.length || !Array.isArray(stepTargets) || !stepTargets.length) return [];
  const matched = [];
  for (const m of activeMemosList) {
    if (!m?.id || (askedMemoIds && askedMemoIds.has(m.id))) continue;
    if (!isWatchActive(m, { currentGoalId, playSec })) continue;
    const w = m.watch;
    const hasDo = Array.isArray(w.do) && w.do.length > 0;
    const hasKeys = Array.isArray(w.keys) && w.keys.length > 0;
    const hit = stepTargets.some((st) => {
      const doOk = !hasDo || w.do.includes(st.do);
      const keyOk = !hasKeys || w.keys.some((k) => st.keys.has(k));
      return doOk && keyOk;
    });
    if (hit) matched.push(m);
  }
  return matched;
}

export function buildWatchFollowUp(firstRawOrAnswer, matchedMemos, reportId, { keyLabelFn = (k) => k, playSec = null, currentGoalId = null } = {}) {
  const firstText = typeof firstRawOrAnswer === 'string' ? firstRawOrAnswer.trim() : JSON.stringify(firstRawOrAnswer);
  const memoLines = matchedMemos.map((m) => {
    const tag = formatWatchTag(m.watch, keyLabelFn, { playSec, currentGoalId });
    const cond = m.watch?.note ? ` — 살펴볼 점: ${m.watch.note}` : '';
    return `- [기억 ${m.id}${m.situation ? ` · ${m.situation}` : ''}${tag ? ` (${tag})` : ''}] ${m.text}${cond}`;
  });
  return [
    `방금 고른 답: ${firstText}`,
    '',
    `이 행동·대상과 연결해 남겨 둔 심층 메모가 있다(${MEMO_NOTE}):`,
    ...memoLines,
    '앞선 답은 아직 게임에 전해지지 않았고, 이번에 다시 쓰는 답만 전해진다.',
    `지금 현장 상황과 호스트 부탁을 함께 보아 방금 답을 그대로 진행할지, 다른 행동·대상이나 피할 곳(avoid)으로 조정할지 판단해 말(say)과 부탁 처리(order·orders)가 있으면 포함하여 보고 #${reportId}의 최종 답 JSON 하나만 전체로 다시 쓴다(decision은 set·keep·hold·ask 가운데 하나로 적는다).`,
  ].join('\n');
}

const matchesInt = (n, expected) => Number.isInteger(expected)
  && (n === expected || (typeof n === 'string' && /^[-+]?\d+$/.test(n.trim()) && Number(n) === expected));

function hasHelpGraveSituation(report, answer) {
  if (answer?.help === true || str(answer?.help).toLowerCase() === 'grave') return true;
  const losses = report?.state?.body?.lost_on_down;
  if (!Array.isArray(losses)) return false;
  return losses.some((g) => g?.grave && !String(g.grave.state || '').startsWith('없어짐') && Number(g.grave.recover_downs) >= 3);
}

function isHostReplyOrOrderAnswer(report, answer) {
  const trig = str(report?.wake?.trigger);
  if (trig === 'host_said' || trig === 'host_goal') return true;
  if (str(answer?.order)) return true;
  if (isObj(answer?.orders) && Object.keys(answer.orders).length > 0) return true;
  return false;
}

function stableJson(val) {
  if (val === null || typeof val !== 'object') return JSON.stringify(val);
  if (Array.isArray(val)) return `[${val.map((v) => (v === undefined || typeof v === 'function' || typeof v === 'symbol' ? 'null' : stableJson(v))).join(',')}]`;
  const keys = Object.keys(val).filter((k) => val[k] !== undefined && typeof val[k] !== 'function' && typeof val[k] !== 'symbol').sort();
  return `{${keys.map((k) => `${JSON.stringify(k)}:${stableJson(val[k])}`).join(',')}}`;
}

export function createStrategyWatch({ strategy, game = null } = {}) {
  // Per `${world}/${member}` tracking of memos already re-asked in the current surface session and
  // memos that recently passed with no plan change (`changed: false`) within the same goal.
  const sessionAsked = new Map();
  const unchangedCooldown = new Map();

  return {
    async run({
      loop, chat, itemNames = null, protectedNames = [], stripStrategy = true, baseTurn = '',
      aborted = () => false,
      world, member, key, ctx = null, report = null, reportId, goalRev = null, currentGoalId = null,
      sessionTag = '', memberNames = {}, hostName = '',
    }) {
      const log = { matched: [], reasked: false };
      if (!strategy?.on?.(member) || !loop?.answer || loop.error || aborted()) return { log };
      const first = loop.answer;
      if (first.decision !== 'set') return { log };

      const bundle = typeof strategy.memoBundleFor === 'function'
        ? strategy.memoBundleFor(world, member)
        : { active: [], all: [] };
      const activeList = Array.isArray(bundle?.active) ? bundle.active : [];
      const allMemos = Array.isArray(bundle?.all) ? bundle.all : activeList;
      const pk = key || `${world}/${member}`;
      const byId = new Map();
      for (const m of allMemos) if (m?.id) byId.set(m.id, m);
      const cdMap = unchangedCooldown.get(pk);
      if (cdMap) {
        for (const mid of [...cdMap.keys()]) {
          const m = byId.get(mid);
          if (isWatchDropped(m) || (Number.isInteger(m?.dropped_at_rev) && m.dropped_at_rev > 0)) {
            cdMap.delete(mid);
          }
        }
        if (!cdMap.size) unchangedCooldown.delete(pk);
      }
      if (!activeList.length) return { log };

      const playSec = ctx?.store?.meta?.()?.play ?? ctx?.play ?? null;
      if (!activeList.some((m) => isWatchActive(m, { currentGoalId, playSec }))) return { log };

      const knownPeople = [...Object.values(memberNames || {}), hostName].filter(Boolean);
      const stepTargets = extractAnswerStepTargets(first, { report, ctx, game, knownPeople, memberNames, hostName });
      if (!stepTargets.length) return { log };

      const tag = sessionTag || `oneshot:${reportId}`;
      let state = sessionAsked.get(pk);
      if (!state || state.sessionTag !== tag) {
        state = { sessionTag: tag, memoIds: new Set() };
        sessionAsked.set(pk, state);
      }

      const normGoalId = str(currentGoalId);
      const canUseCooldown = normGoalId !== '' && Number.isFinite(playSec) && playSec >= 0;
      const liveCdMap = unchangedCooldown.get(pk);
      if (canUseCooldown && liveCdMap) {
        for (const [mid, rec] of liveCdMap) {
          if (rec.goalId !== normGoalId || playSec < rec.playSec || (playSec - rec.playSec) >= WATCH_UNCHANGED_COOLDOWN_PLAY_SEC) {
            liveCdMap.delete(mid);
          }
        }
        if (!liveCdMap.size) unchangedCooldown.delete(pk);
      }

      const rawMatched = matchWatchMemos(activeList, stepTargets, {
        currentGoalId,
        playSec,
        askedMemoIds: state.memoIds,
      });
      if (!rawMatched.length) return { log };

      let matched = rawMatched;
      const cooldownSkipped = [];
      if (canUseCooldown && liveCdMap?.size > 0) {
        matched = [];
        for (const m of rawMatched) {
          if (isMemoCooledDown(m.id, byId, liveCdMap)) cooldownSkipped.push(m.id);
          else matched.push(m);
        }
      }
      if (cooldownSkipped.length) log.cooldown_skipped = cooldownSkipped;
      if (!matched.length) return { log };

      // Matches C# AIPlanRules.DropRefusedRetrySay preservation boundaries: when a watch re-ask cannot complete and falls back
      // to `first`, preserve immediate speech for host triggers/order replies (`order`/`orders`), problem reports, and 3-down help graves;
      // discard premature autonomous speech only.
      const discardUnvettedFirstSay = () => {
        if (!str(first.say)) return;
        if (isHostReplyOrOrderAnswer(report, first) || str(first.problem) || hasHelpGraveSituation(report, first)) return;
        delete first.say;
        if (isObj(loop.raw) && 'say' in loop.raw) delete loop.raw.say;
        log.say_discarded = true;
      };

      log.matched = matched.map((m) => m.id);
      const keyLabelFn = (k) => (strategy.keyLabel ? strategy.keyLabel(k) : k);
      const rawFollowUp = buildWatchFollowUp(loop.raw ?? first, matched, reportId, { keyLabelFn, playSec, currentGoalId });
      const followUp = itemNames?.enabled
        ? itemNames.translateText(rawFollowUp, { protectedNames, protectQuotes: false })
        : rawFollowUp;
      const turn0 = composeTurn(baseTurn, loop.rounds || []);
      const fullTurn = `${turn0}\n\n${followUp}`;

      const r2 = await chat(fullTurn, { followUp });
      loop.calls.push({ ms: r2?.ms, ok: !!r2?.ok, chars: followUp.length, usage: r2?.usage || null, strategy_watch_reask: true });
      log.reasked = true;
      log.reask_ms = r2?.ms ?? null;
      if (aborted()) {
        log.reask_ok = false;
        log.reask_error = 'aborted';
        return { log };
      }

      const a2 = r2?.ok ? firstJson(r2.text) : null;
      const next = a2 && a2.decision !== 'recall' ? answerFields(a2, r2, loop.calls, itemNames, { stripStrategy }) : null;
      const probe = next && !next.nameError ? structuredClone(next.answer) : null;
      if (probe) takeFields(probe);
      const bad2 = probe ? shape(probe, [], []) : next?.nameError;
      const forOk = next?.answer && matchesInt(next.answer?.for?.report, reportId) && (goalRev == null || matchesInt(next.answer?.for?.goal_rev, goalRev));
      if (!a2 || a2.decision === 'recall' || bad2 || !forOk) {
        log.reask_ok = false;
        log.reask_error = !r2?.ok
          ? String(r2?.detail || 'failed').slice(0, 160)
          : !a2 ? 'parse' : a2.decision === 'recall' ? 'recall' : bad2 ? `shape: ${bad2}` : 'for_mismatch';
        discardUnvettedFirstSay();
        return { log };
      }

      log.reask_ok = true;
      for (const m of matched) state.memoIds.add(m.id);
      const beforePlanSig = stableJson({ d: first.decision, g: first.goal || null, p: first.plan || null });
      Object.assign(loop, next);
      const afterPlanSig = stableJson({ d: next.answer?.decision, g: next.answer?.goal || null, p: next.answer?.plan || null });
      log.changed = beforePlanSig !== afterPlanSig;
      if (!log.changed && canUseCooldown) {
        let map = unchangedCooldown.get(pk);
        if (!map) {
          map = new Map();
          unchangedCooldown.set(pk, map);
        }
        for (const m of matched) map.set(m.id, { goalId: normGoalId, playSec });
      } else if (log.changed) {
        const map = unchangedCooldown.get(pk);
        if (map) {
          for (const m of matched) map.delete(m.id);
          if (!map.size) unchangedCooldown.delete(pk);
        }
      }
      log.say_discarded = Boolean(first.say && first.say !== next.answer?.say);
      return { log, followUp };
    },
  };
}
