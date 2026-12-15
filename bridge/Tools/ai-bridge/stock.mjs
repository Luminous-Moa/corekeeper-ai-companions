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

// body.stock -> { has, know: {label, items, noway, unseen}, outsideLines: [{line, items}], stations: [{key, kind, id, x, y, inView}],
// chests: [{key, id, x, y, base}], nowayShown: {base, chests}, warning }. Read by the side-value rule (sidefacts.mjs readSide): missing,
// another version or no know scope -> nothing counted, empty lists, and the warning says why. Report text is never read as a fallback.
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
    const know = { label: String(k.label || '아는 상자 합(남의 몫 포함)'), items: k.items, noway: k.noway, unseen: k.unseen };
    const outsideLines = s.outside_lines.map((x) => ({ line: +x?.line, items: x?.items && typeof x.items === 'object' ? x.items : {} })).filter((x) => Number.isInteger(x.line) && x.line >= 0);
    const stations = s.stations.filter((x) => x && typeof x === 'object' && typeof x.id === 'string' && x.id)
      .map((x) => ({ key: String(x.key || ''), kind: String(x.kind || ''), id: x.id, x: Number.isFinite(+x.x) ? +x.x : 0, y: Number.isFinite(+x.y) ? +x.y : 0, inView: Boolean(x.in_view) }));
    const chests = s.chests.filter((x) => x && typeof x === 'object' && Number.isFinite(+x.x) && Number.isFinite(+x.y))
      .map((x) => ({ key: String(x.key || ''), id: String(x.id || ''), x: +x.x, y: +x.y, base: String(x.base || '') }));
    const nowayShown = s.noway_shown === undefined ? { base: [], chests: [] } : parseNoWayShown(s.noway_shown);
    return { value: { know, outsideLines, stations, chests, nowayShown } };
  } });
  return markSide('stock', {
    has: r.known,
    know: r.known ? r.value.know : null,
    outsideLines: r.known ? r.value.outsideLines : [],
    stations: r.known ? r.value.stations : [],
    chests: r.known ? r.value.chests : [],
    nowayShown: r.known ? r.value.nowayShown : { base: [], chests: [] },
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

// placed facility keys for hostKnowledge: chests return all known chest keys from body.stock.chests; other facilities use stationsOf.
export function placedOf(st, nm) {
  if (!st?.has || !nm) return [];
  if (/Chest$/.test(nm)) return [...new Set(st.chests.map((c) => c.key).filter(Boolean))];
  return stationsOf(st, nm);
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
