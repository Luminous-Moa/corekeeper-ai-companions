// vitalsfacts.mjs — reads the mod's body.vitals_facts v1 side value (Core/AIReportVitals.BridgeJson) under sidefacts.mjs.
// Missing, mismatched version, or malformed required fields return known: false with a warning and never fall back to report text.
import { readSide, markSide } from './sidefacts.mjs';

export const VITALS_FACTS_V = 1;

const isPair = (a) => Array.isArray(a) && a.length === 2 && Number.isFinite(a[0]) && Number.isFinite(a[1]);
const isIntPair = (a) => Array.isArray(a) && a.length === 2 && Number.isInteger(a[0]) && Number.isInteger(a[1]);
const int32 = (n) => Number.isInteger(n) && n >= -2147483648 && n <= 2147483647;

function supplyList(rows, complete, bag) {
  if (!Array.isArray(rows)) return { rows: [], complete: false };
  const byItem = new Map();
  for (const row of rows) {
    if (typeof row?.item !== 'string' || !row.item || (bag && !int32(row.variation))) continue;
    const { item, variation, total, available, food, opened_unix } = row;
    const key = bag ? `${item}:${variation}` : item;
    if (byItem.has(key) || !int32(total) || total <= 0 || typeof food !== 'boolean'
      || (available !== null && (!int32(available) || available < 0 || available > total))
      || (!bag && (!Number.isSafeInteger(opened_unix) || opened_unix <= 0))) {
      byItem.set(key, null);
      continue;
    }
    byItem.set(key, { item, total, available, food, ...(bag ? { variation } : { openedUnix: opened_unix }) });
  }
  const valid = [...byItem.values()].filter(Boolean);
  return { rows: valid, complete: complete === true && valid.length === rows.length };
}

function parseSupply(s) {
  if (typeof s?.base !== 'string' || !/^(?:base|tile:-?\d+,-?\d+)$/.test(s.base)) return null;
  if (!Array.isArray(s.bag) && !Array.isArray(s.chests)) return null;
  return {
    base: s.base,
    bag: supplyList(s.bag, s.bag_complete, true),
    chests: supplyList(s.chests, s.chests_complete, false),
  };
}

function parseVitalsV1(raw) {
  if (!raw.hp || typeof raw.hp !== 'object' || Array.isArray(raw.hp) || !Number.isFinite(raw.hp.now) || !Number.isFinite(raw.hp.max)) {
    return { why: 'invalid hp' };
  }
  if (typeof raw.can_recover_grave !== 'boolean') return { why: 'invalid can_recover_grave' };
  if (!Array.isArray(raw.fights)) return { why: 'invalid fights' };
  if (!Array.isArray(raw.downs)) return { why: 'invalid downs' };
  if (!Array.isArray(raw.losses)) return { why: 'invalid losses' };
  if (!Array.isArray(raw.open_requests)) return { why: 'invalid open_requests' };
  const tile = raw.hp.tile == null ? null : (isPair(raw.hp.tile) ? [raw.hp.tile[0], raw.hp.tile[1]] : null);
  const supply = parseSupply(raw.supply);
  return {
    value: {
      hp: { now: raw.hp.now, max: raw.hp.max },
      tile,
      canRecoverGrave: raw.can_recover_grave,
      fights: raw.fights,
      lastFightDowns: Number.isFinite(raw.last_fight_downs) ? raw.last_fight_downs : 0,
      downs: raw.downs,
      losses: raw.losses,
      openRequests: raw.open_requests,
      ...(supply ? { supply } : {}),
    },
  };
}

export function readVitalsFacts(raw) {
  const r = readSide({ vitals_facts: raw }, 'vitals_facts', {
    v: VITALS_FACTS_V,
    parse: parseVitalsV1,
    unknown: '체력·싸움·쓰러짐·무덤 값을 알 수 없음',
  });
  if (!r.known) {
    return markSide('vitals_facts', {
      known: false,
      warning: r.warning,
      hp: { now: 0, max: 0 },
      tile: null,
      canRecoverGrave: false,
      fights: [],
      lastFightDowns: 0,
      downs: [],
      losses: [],
      openRequests: [],
    }, { provided: raw != null });
  }
  return markSide('vitals_facts', { known: true, warning: '', ...r.value }, { provided: raw != null });
}

export function hpRatio(vf) {
  return vf?.known && vf.hp?.max > 0 ? vf.hp.now / vf.hp.max : null;
}

export function tileOf(vf) {
  return vf?.known && isPair(vf.tile) ? [vf.tile[0], vf.tile[1]] : null;
}

export function downsNearFromVitals(vf, { radius = 6, hours = 24, trigger = '' } = {}) {
  const total = vf?.known && Array.isArray(vf.downs) ? vf.downs.length : 0;
  if (!vf?.known || !Array.isArray(vf.downs) || !vf.downs.length) {
    return { n: 0, recent: 0, total, idx: [], tied: false };
  }
  const pts = [];
  for (let i = 0; i < vf.downs.length; i++) {
    const d = vf.downs[i];
    if (!d || !isPair(d.spot)) continue;
    const wall = typeof d.wall === 'string' ? d.wall : '';
    const ms = Number.isFinite(d.unix) && d.unix > 0 ? d.unix * 1000 : (wall ? Date.parse(wall) : NaN);
    pts.push({ i, wall, ms, x: d.spot[0], y: d.spot[1] });
  }
  if (!pts.length) return { n: 0, recent: 0, total, idx: [], tied: false };
  const last = pts[pts.length - 1];
  const near = pts.filter((p) => Math.hypot(p.x - last.x, p.y - last.y) <= radius);
  const recent = near.filter((p) => Number.isFinite(p.ms) && Number.isFinite(last.ms) && last.ms - p.ms <= hours * 3600000);
  const me = tileOf(vf);
  const tied = trigger === 'back_up' || (vf.lastFightDowns > 0) || !!(me && Math.hypot(me[0] - last.x, me[1] - last.y) <= radius);
  return {
    n: near.length,
    recent: recent.length,
    total,
    at: `${Math.round(last.x)},${Math.round(last.y)}`,
    radius,
    first: near[0].wall,
    last: last.wall,
    tied,
    idx: (recent.length >= 2 ? recent : near).map((p) => p.i),
  };
}

export function openGraves(vf) {
  if (!vf?.known || !Array.isArray(vf.losses)) return [];
  const out = [];
  for (const l of vf.losses) {
    const g = l?.grave;
    if (!g || !g.found || g.gone || !isPair(g.at)) continue;
    out.push({
      at: `tile:${Math.round(g.at[0])},${Math.round(g.at[1])}`,
      itemsCount: Number.isInteger(l.items_count) && l.items_count >= 0 ? l.items_count : 0,
    });
  }
  return out;
}

export function lastFightEnemy(vf) {
  if (!vf?.known || !Array.isArray(vf.fights) || !vf.fights.length) return '';
  const f = vf.fights[vf.fights.length - 1];
  if (typeof f?.top_enemy === 'string' && f.top_enemy) return f.top_enemy;
  if (f?.enemies && typeof f.enemies === 'object') {
    for (const k of Object.keys(f.enemies)) if (k) return k;
  }
  return '';
}

export function lastFellTile(vf) {
  if (!vf?.known || !Array.isArray(vf.losses) || !vf.losses.length) return '';
  const l = vf.losses[vf.losses.length - 1];
  if (!isIntPair(l?.fell)) return '';
  return `tile:${l.fell[0]},${l.fell[1]}`;
}

export function lastDownKiller(vf) {
  if (!vf?.known || !Array.isArray(vf.downs) || !vf.downs.length) return '';
  const d = vf.downs[vf.downs.length - 1];
  return typeof d?.killer === 'string' ? d.killer : '';
}
