// select-report.mjs — selects which entries of large report lists go into the prompt.
// Everything is carried as it is except the list fields in LISTS, and those only when their text is over BIG_CHARS:
// then the code keeps the lines that match a name or a tile of the situation (the orders, the goal, the plan, timeline …),
// the near ones and the recent ones, plus the lines the condition search asked for (select-retrieve.mjs).
// Object arrays (recent.chat, recent.fights, recent.downs) record dropped counts via recent.*_more integers instead of
// appending a trailing string mark; other cut lists append a mark as the last element. timeline is never cut.

export const BIG_CHARS = 2500;
export const HIT_CAP = 15;

const dist = (t) => { const m = String(t).match(/, (\d+)칸/); return m ? +m[1] : 1e9; };
const firstN = (a, n) => a.slice(0, n).map((_, i) => i);
const lastN = (a, n) => a.map((_, i) => i).slice(-n);

function getAt(obj, path) {
  let cur = obj;
  for (const k of path) {
    if (cur == null || typeof cur !== 'object') return undefined;
    cur = cur[k];
  }
  return cur;
}

function setAt(obj, path, value) {
  if (!path.length) return value;
  const [head, ...rest] = path;
  const base = obj && typeof obj === 'object' && !Array.isArray(obj) ? obj : {};
  return { ...base, [head]: rest.length ? setAt(base[head], rest, value) : value };
}

// id, 4-zone path in the report, and the entries kept without any match (indexes into the list)
export const LISTS = [
  { id: 'chat', path: ['recent', 'chat'], morePath: ['recent', 'chat_more'], base: (a) => [...lastN(a, 8), ...a.map((x, i) => (x?.host === true ? i : -1)).filter((i) => i >= 0).slice(-4)] },
  { id: 'recent_fights', path: ['recent', 'fights'], morePath: ['recent', 'fights_more'], base: (a) => lastN(a, 4) },
  { id: 'recent_downs', path: ['recent', 'downs'], morePath: ['recent', 'downs_more'], base: (a) => lastN(a, 6) },
  { id: 'chests', path: ['state', 'world', 'chests'], base: (a) => [...firstN(a, 8), ...a.map((x, i) => (typeof x === 'string' && x.startsWith('방금 열어 본 상자:') ? i : -1)).filter((i) => i >= 0)] },   // nearest first; preserve JustLooked tail
  { id: 'places', path: ['state', 'world', 'places'], base: (a) => placesBase(a), mark: (a, idx) => placesMark(a, idx) },
  { id: 'exp.recent', path: ['recent', 'experience', 'recent'], base: (a) => firstN(a, 12) },   // newest first
  { id: 'exp.by_goal', path: ['recent', 'experience', 'by_goal'], base: (a) => [...a.map((x, i) => (x && x.block !== undefined && x.block !== '없음' ? i : -1)).filter((i) => i >= 0).slice(0, 8), ...firstN(a, 4)] },
  // Secondary safety caps on top of AIShareBoard.FitTeam budgets.
  { id: 'team.members', path: ['state', 'world', 'team', 'members'], base: (a) => firstN(a, 4) },
  { id: 'team.shared', path: ['state', 'world', 'team', 'shared'], base: (a) => firstN(a, 6) },
  // Secondary safety cap on maintain_options lines; preserve the 안 씀 gear salvage candidate summary line.
  { id: 'maintain_options', path: ['state', 'body', 'maintain_options'], base: (a) => [...firstN(a, 4), ...a.map((x, i) => (typeof x === 'string' && x.startsWith('본 기지 상자의 안 씀 장비 분해 후보:') ? i : -1)).filter((i) => i >= 0)] },
  { id: 'exp_field', path: ['state', 'work', 'expedition', 'near'], base: (a) => firstN(a, 10) },
];

// Places by kind: station, chest, pot, door, base, core, and farm lines always stay; only ore, water, and high-volume
// kinds are capped to their nearest entries.
export const PLACE_ORE = 6, PLACE_WATER = 2, PLACE_OTHER = 40;
const placeKind = (x) => { const t = String(x), m = t.match(/^([a-z_]+):([A-Za-z0-9]+)?/); return !m ? 'fixed' : m[1] === 'ore' ? `ore:${m[2] || ''}` : m[1]; };
const placeCap = (k) => (k === 'fixed' || k === 'warp' ? Infinity : k.startsWith('ore:') ? PLACE_ORE : k === 'water' ? PLACE_WATER : PLACE_OTHER);
function placesBase(a) {
  const by = new Map();
  a.forEach((x, i) => { const k = placeKind(x); (by.get(k) || by.set(k, []).get(k)).push(i); });
  const keep = [];
  for (const [k, idx] of by) keep.push(...[...idx].sort((p, q) => dist(a[p]) - dist(a[q]) || p - q).slice(0, placeCap(k)));
  return keep;
}
function placesMark(a, idx) {
  const all = {}, kept = {}, on = new Set(idx);
  a.forEach((x, i) => { const k = placeKind(x); all[k] = (all[k] || 0) + 1; if (on.has(i)) kept[k] = (kept[k] || 0) + 1; });
  const cutKinds = Object.keys(all).filter((k) => (kept[k] || 0) < all[k]).map((k) => `${k} ${all[k]}개 중 ${kept[k] || 0}개`);
  return `(전체 ${a.length}개 중 ${idx.length}개만 실음: ${cutKinds.join(', ')}. 다른 종류는 모두 실음. 나머지 ${a.length - idx.length}개는 이번 입력에서 생략됨)`;
}

const text = (x) => (typeof x === 'string' ? x : JSON.stringify(x));
const J = (v) => (v == null ? '' : typeof v === 'string' ? v : JSON.stringify(v));

// Timeline kinds aligned with situation tokens (decisions, rejections, step ends, alerts, failures, observations).
const SITUATION_TL = new Set([
  'my_decision', 'answer_rejected', 'step_end',
  'gear_alert', 'smelt_alert', 'failure_group',
  'goal_observation', 'execution_observation',
]);

// Names (ObjectID spelling) and tiles in the situation: orders, goal, plan, relevant timeline entries, hand, and bag.
export function situationTokens(r, skip = []) {
  const work = r?.state?.work || {};
  const body = r?.state?.body || {};
  const tl = Array.isArray(r?.timeline) ? r.timeline.filter((x) => x && SITUATION_TL.has(x.kind)) : [];
  const t = J([
    work.host_orders,
    work.goal_now?.text,
    work.goal_now?.running,
    work.step,
    work.plan,
    work.craft_needed,
    work.goal_status,
    work.execution,
    tl,
    body.me?.hand,
    Object.keys(body.me?.bag && typeof body.me.bag === 'object' ? body.me.bag : {}),
  ]);
  const no = new Set(['Core', 'Keeper', 'Claude', 'ChatGPT', 'Gemini', 'Grok', ...skip.filter(Boolean)]);
  const names = [...new Set(t.match(/[A-Z][A-Za-z]{3,}/g) || [])].filter((x) => !no.has(x));
  const tiles = [...new Set((t.match(/-?\d+,\s?-?\d+/g) || []).map((x) => x.replace(/\s/g, '')))];
  const nameRe = names.map((n) => new RegExp(`(?<![A-Za-z])${n}(?![A-Za-z])`)), tileRe = tiles.map((c) => new RegExp(`(?<![\\d.-])${c.replace(/[-]/g, '\\-')}(?![\\d.])`));
  return { names, tiles, hit: (s) => nameRe.some((re) => re.test(s)), hitTile: (s) => tileRe.some((re) => re.test(s)) };
}

export const cutMark = (n, m) => `(전체 ${n}개 중 ${m}개만 실음. 나머지 ${n - m}개는 이번 입력에서 생략됨)`;

function keepSet(items, base, tok, forced) {
  const keep = new Set(base);
  // a tile names one line, a name may be on many: each has its own cap, so a common name does not crowd a tile out
  let hits = 0, tiles = 0;
  for (let i = 0; i < items.length && tiles < HIT_CAP; i++) if (tok.hitTile(text(items[i]))) { keep.add(i); tiles++; }
  for (let i = 0; i < items.length && hits < HIT_CAP; i++) if (tok.hit(text(items[i]))) { keep.add(i); hits++; }
  for (const i of forced || []) if (i >= 0 && i < items.length) keep.add(i);
  return [...keep].filter((i) => i >= 0 && i < items.length).sort((a, b) => a - b);
}

const isModCountLine = (x) => typeof x === 'string' && x.startsWith('(') && x.endsWith(')');

// forced: Map(list id -> indexes the search wants kept). Returns the report to send (the input is not changed)
// and the cut lists [{id, n, m, chars, kept, idx}].
export function cutReport(report, { forced = new Map(), skipNames = [] } = {}) {
  const tok = situationTokens(report, skipNames);
  let out = { ...report };
  const cuts = [];
  for (const L of LISTS) {
    const list = getAt(report, L.path);
    if (!Array.isArray(list) || list.length < 2) continue;
    const chars = JSON.stringify(list).length;
    if (chars <= BIG_CHARS) continue;
    const keepModTail = !L.morePath && !L.mark && isModCountLine(list[list.length - 1]);
    const work = keepModTail ? list.slice(0, -1) : list;
    if (work.length < 2) continue;
    const idx = keepSet(work, L.base(work), tok, forced.get(L.id));
    if (idx.length >= work.length) continue;
    let cut;
    if (L.morePath) {
      cut = idx.map((i) => work[i]);
    } else {
      cut = [...idx.map((i) => work[i]), L.mark ? L.mark(work, idx) : cutMark(work.length, idx.length)];
      if (keepModTail) cut.push(list[list.length - 1]);
    }
    const kept = JSON.stringify(cut).length;
    if (kept >= chars) continue;
    out = setAt(out, L.path, cut);
    if (L.morePath) {
      const prevMore = getAt(out, L.morePath);
      const nextMore = (Number.isInteger(prevMore) && prevMore > 0 ? prevMore : 0) + (work.length - idx.length);
      out = setAt(out, L.morePath, nextMore);
    }
    cuts.push({ id: L.id, n: work.length, m: idx.length, chars, kept, idx });
  }
  return { report: out, cuts };
}

// The list a forced index refers to (the search reads the same lists before they are cut).
export function listItems(report, id) {
  const L = LISTS.find((x) => x.id === id);
  if (!L) return [];
  const v = getAt(report, L.path);
  return Array.isArray(v) ? v.map(text) : [];
}
