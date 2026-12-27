// stock.mjs — the mod's chest stock beside the report (body.stock, Scripts/AIChestStock.cs BridgeJson; never in the prompt).
// The mod counts every scope itself (Core/AIStockScope.cs); the bridge picks the scope its fact lines need and adds nothing up:
//   know   아는 상자 합(남의 몫 포함) — the chests a take with no where takes from; a chest with no way left out (noway), a chest
//          no one read inside listed by place (unseen)
// The judgement of a need against the bag and one scope's count is the mod's AIStockJudge, the same table
// (Tools/core-tests/fixtures/stock-judge-table.json) runs both (test/stock.test.mjs, core-tests STK-4).
// A body without stock, or with another version (an older mod, a replayed record): no chest is counted, the fact line says the
// count is not known ('상자 수 모름') and judges no shortage from the chests, and readStock says why (the selection log's warning).
// The report's text is never read instead.

import { readSide, markSide, isSide } from './sidefacts.mjs';

export const STOCK_NONE = '상자 수 모름';
export const STOCK_V = 2;   // the body.stock version this bridge reads (Core/AIReportStock.BridgeJson)
export const NOWAY_MARK = '가는 길 없는 상자';
export const UNSEEN_MARK = '안을 모르는 상자';
const UNSEEN_SHOWN = 3;

const at = (c) => `(${Array.isArray(c?.at) ? c.at.join(',') : '?'})`;

// "안을 모르는 상자 2개((8,-6) (-32,-1))" — at most 3 places, the rest counted (AIStockScope.UnseenWords)
export function unseenWords(unseen) {
  const l = Array.isArray(unseen) ? unseen : [];
  if (!l.length) return '';
  return `${UNSEEN_MARK} ${l.length}개(${l.slice(0, UNSEEN_SHOWN).map(at).join(' ')}${l.length > UNSEEN_SHOWN ? ` 외 ${l.length - UNSEEN_SHOWN}개` : ''})`;
}

// AIStockJudge.Judge: met (the bag alone) / take (the bag and the scope) / short (lack), the unseen chests said when not met
export function judge(need, bag, n, unseen) {
  need = Math.max(0, +need || 0); bag = Math.max(0, +bag || 0); n = Math.max(0, +n || 0);
  if (bag >= need) return { verdict: 'met', lack: 0, words: '→ 충족' };
  const u = unseenWords(unseen), tail = u ? ` · ${u}` : '';
  if (bag + n >= need) return { verdict: 'take', lack: 0, words: `→ 꺼내면 충족${tail}` };
  return { verdict: 'short', lack: need - bag - n, words: `→ ${need - bag - n}개 모자람${tail}` };
}

const isInt32 = (v) => Number.isInteger(v) && v >= -0x80000000 && v <= 0x7fffffff;
const str = (v, fallback = '') => (typeof v === 'string' ? v : fallback);
const VALID_ROLE_KINDS = new Set(['none', 'keep', 'unused', 'groups']);
const VALID_ROLE_GROUPS = new Set(['mineral', 'block', 'material', 'food', 'gear', 'placeable']);

function parseNoWayShown(raw) {
  const empty = { base: [], chests: [] };
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return empty;
  if (!Array.isArray(raw.base) || !Array.isArray(raw.chests)) return empty;
  const base = [];
  for (const row of raw.base) {
    if (!Array.isArray(row) || row.length !== 2 || !isInt32(row[0]) || !isInt32(row[1])) return empty;
    base.push([row[0], row[1]]);
  }
  const chests = [];
  for (const row of raw.chests) {
    if (!Array.isArray(row) || row.length !== 3 || !isInt32(row[0]) || !isInt32(row[1]) || !Number.isInteger(row[2]) || row[2] < 0) return empty;
    chests.push([row[0], row[1], row[2]]);
  }
  return { base, chests };
}

function parseRole(raw) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw) || typeof raw.kind !== 'string') return null;
  const kind = raw.kind === 'spare' ? 'none' : raw.kind;
  if (!VALID_ROLE_KINDS.has(kind)) return null;
  const groups = Array.isArray(raw.groups)
    ? raw.groups.filter((g) => typeof g === 'string' && VALID_ROLE_GROUPS.has(g))
    : [];
  const tag = typeof raw.tag === 'string' ? raw.tag : '';
  return { kind, groups, tag };
}

function parseItemsObj(raw) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const out = {};
  for (const [k, v] of Object.entries(raw)) {
    if (typeof k !== 'string' || !k || !Number.isInteger(v) || v < 0) return null;
    if (v > 0) out[k] = v;
  }
  return out;
}

function parseBases(scopes) {
  const bases = new Map();
  for (const [scope, raw] of Object.entries(scopes)) {
    if (!scope.startsWith('base:') || !raw || typeof raw !== 'object' || Array.isArray(raw)) continue;
    if (!raw.items || typeof raw.items !== 'object' || Array.isArray(raw.items)) continue;
    const baseId = scope.slice('base:'.length);
    bases.set(baseId, {
      scope,
      label: str(raw.label),
      summed: Number.isInteger(raw.summed) && raw.summed >= 0 ? raw.summed : 0,
      stale: Boolean(raw.stale),
      items: raw.items,
      unseen: Array.isArray(raw.unseen) ? raw.unseen : [],
      noway: Array.isArray(raw.noway) ? raw.noway : [],
    });
  }
  return bases;
}

function parseBaseLines(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [];
  for (const x of raw) {
    if (!x || typeof x !== 'object' || Array.isArray(x)) continue;
    if (typeof x.base !== 'string' || !x.base || !Number.isInteger(x.line) || x.line < 0) continue;
    if (typeof x.head !== 'string' || !x.head) continue;
    if (x.tail !== undefined && typeof x.tail !== 'string') continue;
    out.push({ base: x.base, line: x.line, head: x.head, tail: x.tail || '' });
  }
  return out;
}

function parseBaseBounds(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [];
  for (const b of raw) {
    if (!b || typeof b !== 'object' || Array.isArray(b)) continue;
    if (typeof b.id !== 'string' || !b.id || !isInt32(b.x) || !isInt32(b.y) || !Number.isInteger(b.r) || b.r < 0) continue;
    const boxes = [];
    if (Array.isArray(b.boxes)) {
      for (const box of b.boxes) {
        if (Array.isArray(box) && box.length === 4 && box.every(isInt32)) boxes.push([box[0], box[1], box[2], box[3]]);
      }
    }
    out.push({ id: b.id, x: b.x, y: b.y, r: b.r, boxes });
  }
  return out;
}

function parseTargeted(raw) {
  const out = new Set();
  if (!Array.isArray(raw)) return out;
  for (const row of raw) {
    if (Array.isArray(row) && row.length === 2 && isInt32(row[0]) && isInt32(row[1])) {
      out.add(`${row[0]},${row[1]}`);
    }
  }
  return out;
}

function parseTargetedTakes(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [];
  for (const row of raw) {
    if (!row || typeof row !== 'object' || Array.isArray(row)) continue;
    if (typeof row.item !== 'string' || !row.item || !isInt32(row.x) || !isInt32(row.y)) continue;
    out.push({ item: row.item, x: row.x, y: row.y });
  }
  return out;
}

// body.stock -> { has, know, bases, standing, baseLines, baseBounds, targeted, targetedTakes, outsideLines, stations, chests,
// nowayShown, hasChestDetail, warning }. Missing, another version or no know scope -> nothing counted and empty lists.
// Optional metadata never invalidates has/know.
export function readStock(stock) {
  const scopesCount = stock && typeof stock === 'object' && stock.scopes && typeof stock.scopes === 'object' ? Object.keys(stock.scopes).length : 0;
  const r = readSide({ stock }, 'stock', { v: STOCK_V, unknown: 'chest counts not known', parse: (s) => {
    const k = s.scopes && typeof s.scopes === 'object' && s.scopes.know && typeof s.scopes.know === 'object' ? s.scopes.know : null;
    if (!k) return { why: 'has no know scope' };
    if (!k.items || typeof k.items !== 'object' || Array.isArray(k.items)) return { why: 'has invalid know.items' };
    if (!Array.isArray(k.noway)) return { why: 'has no know.noway list' };
    if (!Array.isArray(k.unseen)) return { why: 'has no know.unseen list' };
    if (!Array.isArray(s.outside_lines)) return { why: 'has no outside_lines list' };
    if (!Array.isArray(s.stations)) return { why: 'has no stations list' };
    if (!Array.isArray(s.chests)) return { why: 'has no chests list' };
    const know = { label: typeof k.label === 'string' && k.label ? k.label : '아는 상자 합(남의 몫 포함)', items: k.items, noway: k.noway, unseen: k.unseen };
    const bases = parseBases(s.scopes);
    const standing = str(s.standing);
    const baseLines = parseBaseLines(s.base_lines);
    const baseBounds = parseBaseBounds(s.base_bounds);
    const targeted = parseTargeted(s.targeted);
    const targetedTakes = parseTargetedTakes(s.targeted_takes);
    const outsideLines = s.outside_lines
      .map((x) => {
        const at = Array.isArray(x?.at) && x.at.length === 2 && isInt32(x.at[0]) && isInt32(x.at[1]) ? [x.at[0], x.at[1]] : null;
        return { ...(at ? { at } : {}), line: +x?.line, items: x?.items && typeof x.items === 'object' ? x.items : {} };
      })
      .filter((x) => Number.isInteger(x.line) && x.line >= 0);
    const stations = s.stations.filter((x) => x && typeof x === 'object' && typeof x.id === 'string' && x.id)
      .map((x) => ({ key: str(x.key), kind: str(x.kind), id: x.id, x: Number.isFinite(+x.x) ? +x.x : 0, y: Number.isFinite(+x.y) ? +x.y : 0, inView: Boolean(x.in_view) }));
    const chests = s.chests.filter((x) => x && typeof x === 'object' && Number.isFinite(+x.x) && Number.isFinite(+x.y))
      .map((x) => ({
        key: str(x.key),
        id: str(x.id),
        x: +x.x,
        y: +x.y,
        base: str(x.base),
        opened: typeof x.opened === 'boolean' ? x.opened : null,
        free: Number.isInteger(x.free) && x.free >= 0 ? x.free : null,
        slots: Number.isInteger(x.slots) && x.slots >= 0 ? x.slots : null,
        openedUnix: Number.isFinite(x.opened_unix) && x.opened_unix >= 0 ? Math.floor(x.opened_unix) : 0,
        noway: typeof x.noway === 'boolean' ? x.noway : false,
        fromTable: typeof x.from_table === 'boolean' ? x.from_table : false,
        tableLive: typeof x.table_live === 'boolean' ? x.table_live : false,
        tableStale: typeof x.table_stale === 'boolean' ? x.table_stale : false,
        promptVisible: typeof x.prompt_visible === 'boolean' ? x.prompt_visible : true,
        bossReward: Boolean(x.boss_reward),
        role: parseRole(x.role),
        items: parseItemsObj(x.items),
      }));
    const nowayShown = s.noway_shown === undefined ? { base: [], chests: [] } : parseNoWayShown(s.noway_shown);
    const baseChests = chests.filter((c) => c.base !== '');
    const hasChestDetail = baseLines.length > 0
      && baseChests.every((c) => typeof c.opened === 'boolean' && (!(c.opened && !c.noway) || c.items !== null));
    return { value: { know, bases, standing, baseLines, baseBounds, targeted, targetedTakes, outsideLines, stations, chests, nowayShown, hasChestDetail } };
  } });
  return markSide('stock', {
    has: r.known,
    know: r.known ? r.value.know : null,
    bases: r.known ? r.value.bases : new Map(),
    standing: r.known ? r.value.standing : '',
    baseLines: r.known ? r.value.baseLines : [],
    baseBounds: r.known ? r.value.baseBounds : [],
    targeted: r.known ? r.value.targeted : new Set(),
    targetedTakes: r.known ? r.value.targetedTakes : [],
    outsideLines: r.known ? r.value.outsideLines : [],
    stations: r.known ? r.value.stations : [],
    chests: r.known ? r.value.chests : [],
    nowayShown: r.known ? r.value.nowayShown : { base: [], chests: [] },
    hasChestDetail: r.known ? r.value.hasChestDetail : false,
    warning: r.warning,
  }, { provided: stock != null, scopesCount });
}

// known station/pot keys for an object id from body.stock.stations; when only seen in view without a tile key, returns ['화면에 보임'].
export function stationsOf(st, nm) {
  if (!st?.has || !nm) return [];
  const matched = st.stations.filter((s) => s.id === nm);
  const keys = [...new Set(matched.map((s) => s.key).filter(Boolean))];
  if (keys.length) return keys;
  return matched.some((s) => !s.key && s.inView) ? ['화면에 보임'] : [];
}

// placed facility keys for hostKnowledge: chests return only prompt-visible chest keys; other facilities use stationsOf.
export function placedOf(st, nm) {
  if (!st?.has || !nm) return [];
  if (/Chest$/.test(nm)) return [...new Set(st.chests.filter((c) => c.promptVisible !== false).map((c) => c.key).filter(Boolean))];
  return stationsOf(st, nm);
}

// whether tile (x, y) lies inside any base's structured bounds (boxes when present, else radius r).
export function isInBaseBounds(st, x, y) {
  if (!st?.has || !Array.isArray(st.baseBounds) || !st.baseBounds.length) return false;
  if (!Number.isFinite(x) || !Number.isFinite(y)) return false;
  for (const b of st.baseBounds) {
    if (b.boxes && b.boxes.length > 0) {
      for (const [x1, y1, x2, y2] of b.boxes) {
        const loX = x1 <= x2 ? x1 : x2, hiX = x1 <= x2 ? x2 : x1;
        const loY = y1 <= y2 ? y1 : y2, hiY = y1 <= y2 ? y2 : y1;
        if (x >= loX && x <= hiX && y >= loY && y <= hiY) return true;
      }
      continue;
    }
    const dx = x - b.x, dy = y - b.y;
    if (dx * dx + dy * dy <= b.r * b.r) return true;
  }
  return false;
}

// tile coordinate set ("x,y") of base chests from an already-validated stock reading; null when unknown.
export function baseChestKeysOf(st) {
  if (!isSide('stock', st) || !st.has) return null;
  const set = new Set();
  for (const c of st.chests) if (c.base !== '') set.add(`${c.x},${c.y}`);
  return set;
}

// tile coordinate set ("x,y") of chests belonging to a base (c.base !== ''); null when body.stock is missing or another version.
export function baseChestKeys(stock) {
  return baseChestKeysOf(readStock(stock));
}

// one item in the know scope: { total, noway: [{at, n}], unseen, label } (total: the mod's count as it is)
export function inKnow(st, name) {
  if (!st?.has) return { total: 0, noway: [], unseen: [], label: '', none: true };
  const n = +st.know.items[name] || 0;
  const noway = st.know.noway.map((c) => ({ at: c.at, n: +(c.items || {})[name] || 0 })).filter((c) => c.n > 0);
  return { total: Math.max(0, n), noway, unseen: st.know.unseen, label: st.know.label };
}

// "아는 상자 합(남의 몫 포함)에 22" / "…에 없음; 가는 길 없는 상자 (31,16)에 5"; no stock: STOCK_NONE
export function knowText(c) {
  if (!c || c.none) return STOCK_NONE;
  const noway = c.noway.length ? `; ${NOWAY_MARK} ${c.noway.map((x) => `${at(x)}에 ${x.n}`).join('·')}` : '';
  return `${c.label}에 ${c.total > 0 ? c.total : '없음'}${noway}`;
}
