// explore-dir.mjs — the far-exploration facts the mod sends (obs_facts.far_explore, and `far` of POST /v1/explore-dir) read
// and put into words: the deep thought's [탐험 방향] block (strategy.mjs) and the one question a small model answers,
// which of the 8 directions to leave for.
//
// Directions d are 0..7, north first and clockwise (45 degrees each), seen from the base point; y grows to the north.
// Times in the facts are unix seconds. The angle the deep thought set lives in its session file and is not in the facts.
import { clockAbs } from './memrender.mjs';
import { firstJson } from './recall-loop.mjs';
import { parseTileXY } from './strategy-watch.mjs';
import { DECISION_WAYS } from './llm/table.mjs';

export const ASKS = {
  leave: '가까이에 탐험할 새 곳이 다 떨어짐',
  blocked: '가다가 길이 막혀 되돌아옴',
  down: '쓰러져 다시 일어남',
  fled: '적에게 밀려 물러남',
  deep: '심층이 방향을 새로 정함',
};
// What a text model gets as the system; a decision model gets RULE as its instructions and the choices apart.
export const RULE = '이 캐릭터가 다음에 탐험하러 갈 방향을 하나 고른다. 심층이 정한 방향이 있으면 그 방향이나 바로 옆 방향으로 넓혀 가는 것이 기본이다. 겪은 일(쓰러짐, 길 막힘), 지금 탐험하는 까닭과 필요한 재료, 몸 상태, 동료가 향하는 쪽을 함께 보고, 분명한 까닭이 있으면 다른 방향을 골라도 된다. 거리는 멀어도 걸어서 갈 수 있다.';
export const SYSTEM = `코어키퍼 캐릭터가 탐험할 방향을 정한다. ${RULE} 답은 {"pick":"c1","why":"한 줄 근거"} JSON 하나만 출력한다.`;

const WORLD_RE = /^[0-9a-f]{32}$/;
export const DIRS = ['북', '북동', '동', '남동', '남', '남서', '서', '북서'];
const REASON_MAX = 120, DEEP_WHY_MAX = 150, ORE_KINDS = 3, LOG_RAW_MAX = 300;
const REPLY_ERRORS = ['timeout', 'login', 'limit', 'server', 'spawn', 'parse', 'aborted'];

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const isInt = Number.isInteger;
const isDir = (d) => isInt(d) && d >= 0 && d <= 7;
const isTile = (p) => Array.isArray(p) && isInt(p[0]) && isInt(p[1]);
const cut = (s, n) => { const t = String(s ?? '').replace(/\s+/g, ' ').trim(); return t.length > n ? `${t.slice(0, n - 1)}…` : t; };

export const isAngle = (v) => isInt(v) && v >= 0 && v <= 359;
// A session's explore_angle as { v: 0..359 | null, at: ms }; null when the session has none.
export const angleOf = (session) => { const a = session?.explore_angle; return isObj(a) && (a.v === null || isAngle(a.v)) && Number.isFinite(a.at) ? { v: a.v, at: a.at } : null; };

// ---------------------------------------------------------------- the facts
// far_explore as { value } or { why } (what is wrong with it). An event of a kind not known here is left out.
export function readFar(raw) {
  const why = farProblem(raw);
  if (why) return { why };
  const last = (e, k) => (e[k] ? { [k]: { n: e[k][0], at: e[k][1], ...(k === 'down' && e[k][2] ? { by: e[k][2] } : {}) } } : {});
  return {
    value: {
      base: { main: raw.base.main, x: raw.base.x, y: raw.base.y },
      at: raw.at, from: raw.from,
      dirs: raw.dirs.map((d) => d && { steps: d[0], x: d[1], y: d[2] }),
      exp: new Map(raw.exp.map((e) => [e.d, { ...last(e, 'down'), ...last(e, 'block'), ...last(e, 'fled') }])),
      events: raw.events.filter((e) => Object.hasOwn(EVENTS, e[0])).map(([kind, x, y, at, d]) => ({ kind, x, y, at, d: isDir(d) ? d : null })),
      mates: raw.mates.map((m) => ({ id: m.id, angle: m.angle ?? null, to: m.to ?? null })),
    },
  };
}

function farProblem(r) {
  if (!isObj(r)) return 'not an object';
  if (!isObj(r.base) || typeof r.base.main !== 'boolean' || !isInt(r.base.x) || !isInt(r.base.y)) return 'bad base';
  if (!isInt(r.at) || r.at <= 0) return 'bad at';
  if (!isTile(r.from)) return 'bad from';
  if (!Array.isArray(r.dirs) || r.dirs.length !== 8 || !r.dirs.every((d) => d === null || (Array.isArray(d) && d.length === 3 && d.every(isInt) && d[0] >= 0))) return 'bad dirs';
  const count = (v) => v === undefined || (Array.isArray(v) && isInt(v[0]) && v[0] > 0 && isInt(v[1]) && (v[2] == null || typeof v[2] === 'string'));
  if (!Array.isArray(r.exp) || !r.exp.every((e) => isObj(e) && isDir(e.d) && ['down', 'block', 'fled'].every((k) => count(e[k])))) return 'bad exp';
  if (!Array.isArray(r.events) || !r.events.every((e) => Array.isArray(e) && typeof e[0] === 'string' && e.slice(1, 4).length === 3 && e.slice(1, 4).every(isInt))) return 'bad events';
  if (!Array.isArray(r.mates) || !r.mates.every((m) => isObj(m) && typeof m.id === 'string' && (m.angle == null || isAngle(m.angle)) && (m.to == null || isTile(m.to)))) return 'bad mates';
  return null;
}

// ---------------------------------------------------------------- words
export const dirOfAngle = (a) => Math.floor((((a % 360) + 360) % 360 + 22.5) % 360 / 45);
export function bearingFromBase(base, x, y) {
  const bx = Number(base?.x) || 0, by = Number(base?.y) || 0;
  const dx = x - bx, dy = y - by;
  const dist = Math.round(Math.hypot(dx, dy));
  if (dist === 0) return { dist: 0, angle: null, dir: '' };
  const raw = (90 - Math.atan2(dy, dx) * 180 / Math.PI + 360) % 360;
  const angle = Math.round(raw) % 360;
  return { dist, angle, dir: DIRS[dirOfAngle(angle)] };
}
export function extractReportBase(report, stock = null) {
  const b = report?.state?.world?.base;
  if (isObj(b) && typeof b.where === 'string') {
    if (/코어\s*구역|기본값/.test(b.where)) return { main: false, x: 0, y: 0 };
    const xy = parseTileXY(b.where);
    if (xy) return { main: true, x: xy[0], y: xy[1] };
  }
  const bounds = Array.isArray(stock?.baseBounds) ? stock.baseBounds : (Array.isArray(stock?.base_bounds) ? stock.base_bounds : []);
  const mb = bounds.find((it) => isObj(it) && it.id === 'base' && isInt(it.x) && isInt(it.y));
  if (mb) return { main: true, x: mb.x, y: mb.y };
  return { main: false, x: 0, y: 0 };
}

const MOVEMENT_BEARING_DOS = new Set(['goto', 'recover_grave', 'hunt', 'explore']);
const DEEP_COORD_RE = /(?:tile:\s*(-?\d+)\s*,\s*(-?\d+)|\(\s*(-?\d+)\s*,\s*(-?\d+)\s*\))/g;

export function angleDiffDeg(a, b) {
  return Math.round(Math.abs(((a - b) % 360 + 540) % 360 - 180));
}

export function extractGoalCoord(where, base = { main: false, x: 0, y: 0 }) {
  if (typeof where !== 'string') return null;
  const w = where.trim();
  if (!w) return null;
  if (w === 'base' || w === 'base:main') return [Number(base?.x) || 0, Number(base?.y) || 0];
  if (w === 'core') return [0, 0];
  return parseTileXY(w);
}

export function extractDeepTargetCoord(stratBrief) {
  if (!isObj(stratBrief)) return null;
  const texts = [];
  if (typeof stratBrief.goal === 'string' && stratBrief.goal.trim()) texts.push(stratBrief.goal);
  if (Array.isArray(stratBrief.roadmap)) {
    for (const step of stratBrief.roadmap) {
      if (typeof step === 'string' && step.trim()) texts.push(step);
    }
  }
  for (const text of texts) {
    for (const m of text.matchAll(DEEP_COORD_RE)) {
      const x = Number(m[1] ?? m[3]);
      const y = Number(m[2] ?? m[4]);
      if (isInt(x) && isInt(y) && Math.abs(x) <= 50000 && Math.abs(y) <= 50000) return [x, y];
    }
  }
  return null;
}

export function renderBearingFactLine({ report, stock = null, goal = null, stratBrief = null } = {}) {
  const goalDo = goal?.known ? (goal.plan_now?.do || goal.now?.do || '') : '';
  if (!MOVEMENT_BEARING_DOS.has(goalDo)) return '';
  const currXY = parseTileXY(report?.state?.body?.me?.tile);
  if (!currXY) return '';
  const base = extractReportBase(report, stock);
  const baseLabel = base.main ? '본 기지' : '코어';
  const where = report?.state?.work?.goal_now?.where || '';

  if (goalDo !== 'explore') {
    const targetXY = extractGoalCoord(where, base);
    if (!targetXY) return '';
    const relB = bearingFromBase({ x: currXY[0], y: currXY[1] }, targetXY[0], targetXY[1]);
    if (relB.angle === null) return '';
    const baseB = bearingFromBase(base, targetXY[0], targetXY[1]);
    const basePart = baseB.angle !== null ? ` (${baseLabel}(${base.x},${base.y}) 기준 ${baseB.dir}쪽 ${baseB.angle}°)` : '';
    return `[방위 사실] 현재 위치 (${currXY[0]},${currXY[1]}) · 목표 (${targetXY[0]},${targetXY[1]})은 현재에서 ${relB.dir}쪽(${relB.angle}°), ${relB.dist}칸${basePart} (좌표축 +x=동, +y=북)`;
  }

  const currB = bearingFromBase(base, currXY[0], currXY[1]);
  const currBaseText = currB.angle !== null
    ? `${baseLabel}(${base.x},${base.y})에서 ${currB.dir}쪽(${currB.angle}°), ${currB.dist}칸`
    : `${baseLabel}(${base.x},${base.y}) 위치`;
  const angM = /angle:(\d+)/i.exec(String(where || ''));
  const exploreAngle = angM ? (Number(angM[1]) % 360) : null;
  const explorePart = exploreAngle !== null ? ` · 탐험 희망 방향 ${exploreAngle}°(${DIRS[dirOfAngle(exploreAngle)]}쪽)` : '';
  const deepXY = extractDeepTargetCoord(stratBrief);
  let deepPart = '';
  if (deepXY) {
    const deepFromCurr = bearingFromBase({ x: currXY[0], y: currXY[1] }, deepXY[0], deepXY[1]);
    if (deepFromCurr.angle !== null) {
      const deepFromBase = bearingFromBase(base, deepXY[0], deepXY[1]);
      const deepBasePart = deepFromBase.angle !== null
        ? ` (${baseLabel} 기준 ${deepFromBase.dir}쪽 ${deepFromBase.angle}°${exploreAngle !== null ? `, 탐험 희망 방향과 ${angleDiffDeg(exploreAngle, deepFromBase.angle)}° 차이` : ''})`
        : '';
      deepPart = ` · 심층 목표 (${deepXY[0]},${deepXY[1]})은 현재에서 ${deepFromCurr.dir}쪽(${deepFromCurr.angle}°), ${deepFromCurr.dist}칸${deepBasePart}`;
    }
  }
  return `[방위 사실] 현재 위치 (${currXY[0]},${currXY[1]}), ${currBaseText}${explorePart}${deepPart} (좌표축 +x=동, +y=북)`;
}
const dirFrom = (base, x, y) => { const b = bearingFromBase(base, x, y); return b.angle === null ? dirOfAngle(90) : dirOfAngle(b.angle); };
const tile = (x, y) => `(${x},${y})`;
const named = (d) => `${DIRS[d]}(${d * 45}도)`;
const ago = (at, nowMs) => { const m = Math.max(1, Math.round((nowMs / 1000 - at) / 60)); return m < 60 ? `${m}분 전` : `${Math.round(m / 60)}시간 전`; };
const sameDay = (a, b) => new Date(a).toDateString() === new Date(b).toDateString();
const clock = (sec, nowMs) => { const t = clockAbs(sec); return sameDay(sec * 1000, nowMs) ? t.slice(t.indexOf(' ') + 1) : t; };
const basePoint = (b) => `기준점은 ${b.main ? '본 기지' : '코어'} ${tile(b.x, b.y)}이고`;

// What happened toward one direction, as the parts of a line.
function expParts(e, nowMs, item) {
  const last = (v) => `(마지막 ${ago(v.at, nowMs)})`;
  return !e ? [] : [
    ...(e.down ? [`${e.down.by ? `${item(e.down.by)}에게 ` : ''}${e.down.n}번 쓰러짐${last(e.down)}`] : []),
    ...(e.block ? [`길이 막혀 되돌아옴 ${e.block.n}번${last(e.block)}`] : []),
    ...(e.fled ? [`적에게 밀려 물러남 ${e.fled.n}번${last(e.fled)}`] : []),
  ];
}

// kind -> [the words in the deep thought's block, the words in the question]. toward: the direction it was heading for.
const EVENTS = {
  pick: [(e, d) => `${DIRS[d]}(${d * 45}) 쪽을 고름`, (e, d) => `${named(d)}으로 고름, 목적지 ${tile(e.x, e.y)}`],
  widen: [(e, d) => `정해진 방향에 갈 수 있는 새 땅이 없어 ${DIRS[d]}(${d * 45}) 쪽까지 넓힘`, (e, d) => `정해진 방향에 갈 수 있는 새 땅이 없어 ${named(d)} 쪽 ${tile(e.x, e.y)}까지 넓혀 고름`],
  arrived: [(e) => `${tile(e.x, e.y)} 도착`, (e, d) => `${DIRS[d]}쪽 ${tile(e.x, e.y)}에 도착`],
  blocked: [(e) => `${tile(e.x, e.y)}에서 길이 막힘`, (e, d, to) => `${toward(d, to)} ${tile(e.x, e.y)}에서 길이 막혀 더 가지 못함`],
  fled: [(e) => `${tile(e.x, e.y)}에서 물러남`, (e, d, to) => `${toward(d, to)} ${tile(e.x, e.y)}에서 적에게 밀려 물러남`],
  down: [(e) => `${tile(e.x, e.y)}에서 쓰러짐`, (e, d, to) => `${toward(d, to)} ${tile(e.x, e.y)}에서 쓰러짐`],
};
const toward = (d, to) => `${DIRS[d]}쪽${to ? ` ${tile(to.x, to.y)}` : ''}으로 가다`;

// The deep thought's block. far: readFar()'s value, or null (then only the line about a bad answer, or '').
// angle: angleOf(); bad: the explore_angle of the last answer that was not taken, as it was written.
export function renderDeepBlock({ far, angle = null, bad = '', names = {}, nowMs, item = (s) => s }) {
  const badLine = bad ? `직전 답의 explore_angle ${bad}은 0~359 정수나 null이 아니어서 쓰지 않았다. 앞의 값이 이어진다.` : '';
  if (!far) return badLine;
  const exp = DIRS.map((n, d) => [n, expParts(far.exp.get(d), nowMs, item)]).filter(([, p]) => p.length).map(([n, p]) => `${n} — ${p.join(', ')}`);
  const since = angle ? far.events.filter((e) => e.at * 1000 >= angle.at).map((e) => `${clock(e.at, nowMs)} ${EVENTS[e.kind][0](e, e.d ?? dirFrom(far.base, e.x, e.y))}`) : [];
  const set = angle && angle.v !== null ? `${angle.v}(${DIRS[dirOfAngle(angle.v)]}), ${clock(angle.at / 1000, nowMs)}에 정함.` : '없음(떠날 때마다 상황을 보고 고른다)';
  const mates = far.mates.map((m) => {
    const d = m.to && dirFrom(far.base, ...m.to);
    return `${names[m.id] || m.id} 정한 각도 ${m.angle ?? '없음'}${m.to ? `, 지금 ${DIRS[d]}(${d * 45}) 쪽 ${tile(...m.to)}으로 가는 중` : ''}`;
  });
  return [
    ...(badLine ? [badLine] : []),
    '[탐험 방향]',
    `${basePoint(far.base)} 각도는 여기서 잰다(0=북, 시계 방향: 90=동, 180=남, 270=서). 아래는 ${clock(far.at, nowMs)}에 ${tile(...far.from)}에서 기억한 길로 걸어서 닿는, 아직 보지 않은 땅 가운데 방향마다 가장 가까운 곳이다. 그 너머에 무엇이 있는지는 아직 아무도 모른다.`,
    `- ${far.dirs.map((g, d) => `${DIRS[d]}(${d * 45}) ${g ? `${g.steps}걸음 ${tile(g.x, g.y)}` : '걸어서 닿는 새 땅 없음'}`).join(' · ')}`,
    ...(exp.length ? [`겪은 일: ${exp.join(' · ')}`] : []),
    `지금 정한 각도: ${set}${since.length ? `${angle.v === null ? '.' : ''} 그 뒤 ${since.join(', ')}.` : ''}`,
    ...(mates.length ? [`동료: ${mates.join(' · ')}`] : []),
    '"explore_angle": 앞으로 넓혀 갈 방향을 정하거나 바꿀 때 답에 넣는 칸. 0~359 정수, 또는 정하지 않은 상태로 되돌리는 null. 생략하면 지금 값이 이어진다. 이 값은 현장 판단의 글을 거치지 않고 몸이 바로 쓴다. 가까이에 탐험할 곳이 다 떨어지면 떠날 방향을 그때마다 작은 모델이 하나 고르는데, 이 각도와 바로 옆이 기본이고 쓰러짐·막힘·필요한 재료 같은 까닭이 있으면 다른 쪽을 고르기도 한다. 몸은 고른 쪽의 가장 가까운 새 땅까지 기억한 길로 걸어간다. 호스트가 말한 방향은 현장 판단이 목표에 적으며 이 값보다 앞선다. roadmap·cautions에 글로만 적은 방향은 몸에 닿지 않는다.',
  ].join('\n');
}

// ---------------------------------------------------------------- the question
// What is wrong with the POST body (null when nothing is); far is read apart (readFar).
function bodyProblem(b, names) {
  if (!isObj(b)) return 'no body';
  if (b.v !== 1) return `v ${b.v} (reads v 1)`;
  if (!Object.hasOwn(names, String(b.member))) return `member must be one of ${Object.keys(names).join(', ')}`;
  if (!WORLD_RE.test(String(b.world || ''))) return 'world must be the 32-hex world guid';
  if (!isInt(b.ask_id)) return 'ask_id must be an integer';
  if (!isInt(b.limit_ms) || b.limit_ms <= 0) return 'limit_ms must be a positive integer';
  if (!Object.hasOwn(ASKS, String(b.ask))) return `ask must be one of ${Object.keys(ASKS).join(', ')}`;
  if (!isObj(b.me) || !isInt(b.me.x) || !isInt(b.me.y) || !['hp', 'max_hp', 'hunger'].every((k) => Number.isFinite(b.me[k]))) return 'me needs x, y, hp, max_hp, hunger';
  if (b.reason != null && typeof b.reason !== 'string') return 'reason must be a string';
  if (!Array.isArray(b.needs) || !b.needs.every((n) => isObj(n) && typeof n.item === 'string' && n.item && (n.n == null || isInt(n.n)))) return 'bad needs';
  if (b.last != null && (!isObj(b.last) || !isDir(b.last.d) || !isInt(b.last.at))) return 'bad last';
  if (!Array.isArray(b.ores) || !b.ores.every((o) => Array.isArray(o) && isDir(o[0]) && typeof o[1] === 'string' && o[1] && isInt(o[2]) && isInt(o[3]))) return 'bad ores';
  return null;
}

// The deep thought's lines. hint: strategy.exploreHint().
function deepLines(hint) {
  const set = hint?.on && hint.angle && hint.angle.v !== null ? `${DIRS[dirOfAngle(hint.angle.v)]}(${hint.angle.v}도)` : '아직 없음';
  const goal = hint?.on ? cut(hint.goal, Infinity) : '', why = hint?.on ? cut(hint.why, DEEP_WHY_MAX) : '';
  return [`심층이 정한 방향: ${set}${goal ? `. 심층의 지금 방향: ${goal}` : ''}`, ...(why ? [`심층의 까닭: ${why}`] : [])];
}

// The facts of the question in words, up to the list of choices.
export function situationText({ body, far, hint, names, nowMs, item }) {
  const { me } = body, home = far.base.main ? '기지' : '코어';
  const need = body.needs.map((n) => `${item(n.item)}${n.n != null ? ` ${n.n}개` : ''}`).join(', ') || '따로 없음';
  const needed = new Set(body.needs.map((n) => n.item));
  let firstOre = true;
  const oresOf = (d) => {
    const list = body.ores.filter((o) => o[0] === d).sort((a, b) => needed.has(b[1]) - needed.has(a[1]) || b[2] - a[2]).slice(0, ORE_KINDS);
    if (!list.length) return [];
    return [`본 광석 ${list.map(([, id, n, near]) => { const at = `(${firstOre ? '가장 가까운 곳 ' : ''}${near}칸)`; firstOre = false; return `${item(id)} ${n}곳${at}`; }).join(', ')}`];
  };
  let to = null;   // the destination of the walk an event belongs to
  const events = far.events.map((e) => {
    const words = EVENTS[e.kind][1](e, e.d ?? dirFrom(far.base, e.x, e.y), to);
    to = e.kind === 'pick' ? e : null;
    return `${ago(e.at, nowMs)}: ${words}`;
  });
  return [
    '[나]',
    `이름: ${names[body.member]}`,
    `상태: 체력 ${Math.round(me.hp)}/${Math.round(me.max_hp)}, 배고픔 ${Math.round(me.hunger)}/100(높을수록 배부름)`,
    ...(cut(body.reason, REASON_MAX) ? [`지금 탐험하는 까닭: ${cut(body.reason, REASON_MAX)}`] : []),
    `지금 필요한 재료: ${need}`,
    '',
    '[탐험 상황]',
    `${basePoint(far.base)} 방향은 ${home}에서 본 방향이다. 0도=북, 시계 방향.`,
    `내 위치: ${tile(me.x, me.y)}, ${home}에서 ${DIRS[dirFrom(far.base, me.x, me.y)]}쪽 ${bearingFromBase(far.base, me.x, me.y).dist}칸`,
    ...deepLines(hint),
    ...(body.last ? [`앞서 고른 방향: ${named(body.last.d)}, ${ago(body.last.at, nowMs)}`] : []),
    `지금 묻는 까닭: ${ASKS[body.ask]}`,
    '',
    '[방향마다 겪은 일]',
    ...DIRS.map((n, d) => `${n}: ${[...expParts(far.exp.get(d), nowMs, item), ...oresOf(d)].join(', ') || '특별한 일 없음'}`),
    ...(far.mates.length ? ['', '[동료가 향하는 쪽]', ...far.mates.map((m) => `${names[m.id] || m.id}: ${m.to ? `${named(dirFrom(far.base, ...m.to))} 쪽 ${tile(...m.to)}으로 가는 중` : '먼 탐험 중이 아님'}`)] : []),
    ...(events.length ? ['', '[지금까지 있었던 일 — 오래된 것부터]', ...events] : []),
  ].join('\n');
}

// The same order for the same seed.
function shuffle(list, seed) {
  const a = [...list];
  let z = Math.imul(seed, 2654435761) >>> 0;
  for (let i = a.length - 1; i > 0; i--) { z = (Math.imul(z, 1103515245) + 12345) >>> 0; const k = (z >>> 8) % (i + 1); [a[i], a[k]] = [a[k], a[i]]; }
  return a;
}

// The directions with new ground in reach, shuffled by ask_id: [{ code: 'c1', dir, text }].
export const choicesOf = (far, askId) => shuffle(far.dirs.map((g, d) => ({ g, d })).filter(({ g }) => g), askId)
  .map(({ g, d }, i) => ({ code: `c${i + 1}`, dir: d, text: `${named(d)}: 가장 가까운 안 본 땅까지 ${g.steps}걸음 ${tile(g.x, g.y)}` }));

// names: { member id: the name shown }. strategy.exploreHint({world, member}) gives the deep thought's direction.
// log(obj): one line per question asked. Returns (body, { signal }) -> { status, out }; signal ends the model call.
export function createExploreDir({ llm, table, strategy, itemNames, names, log = () => {}, now = Date.now }) {
  const item = (s) => itemNames?.translateText(s) ?? s;
  return async function exploreDir(body, { signal } = {}) {
    const bad = (detail) => ({ status: 400, out: { ok: false, ...(isInt(body?.ask_id) ? { ask_id: body.ask_id } : {}), error: 'bad request', detail } });
    const why = bodyProblem(body, names);
    if (why) return bad(why);
    const { value: far, why: farWhy } = readFar(body.far);
    if (farWhy) return bad(`far: ${farWhy}`);
    const choices = choicesOf(far, body.ask_id);
    if (!choices.length) return bad('far: no direction to choose');

    const entry = table.roles.exploreDir, t0 = now();
    const situation = situationText({ body, far, hint: strategy?.exploreHint({ world: body.world, member: body.member }), names, nowMs: t0, item });
    const decision = DECISION_WAYS.includes(entry.way);
    const system = decision ? RULE : SYSTEM;
    const turn = decision ? situation : `${situation}\n\n[고를 수 있는 방향]\n${choices.map((c) => `${c.code}: ${c.text}`).join('\n')}`;
    const r = await llm.call({ tag: 'role:exploreDir', ...entry, system, turn, ...(decision ? { choices: choices.map(({ code, text }) => ({ code, text })) } : {}), timeoutMs: body.limit_ms, ...(signal ? { signal } : {}) });
    const ms = now() - t0;
    const answer = r.ok ? firstJson(r.text) : null, pick = choices.find((c) => c.code === answer?.pick);
    const error = !r.ok ? (REPLY_ERRORS.includes(r.error) ? r.error : 'parse') : pick ? null : 'parse';
    const detail = !r.ok ? r.detail : pick ? '' : `목록의 방향을 고른 답이 아님: ${cut(r.text, 80)}`;
    const whyText = pick && typeof answer.why === 'string' ? cut(answer.why, 200) : '';
    log({ member: body.member, world: body.world, ask_id: body.ask_id, ask: body.ask, ...entry, system, turn, choices, raw: String(r.text || '').slice(0, LOG_RAW_MAX),
      dir: pick ? pick.dir : null, why: whyText, ms, usage: r.usage ?? null, error, ...(detail ? { detail } : {}), ...(r.detail_raw ? { detail_raw: r.detail_raw } : {}), gone: !!signal?.aborted });
    return { status: 200, out: error ? { ok: false, ask_id: body.ask_id, error, detail }
      : { ok: true, ask_id: body.ask_id, dir: pick.dir, why: whyText, ms, way: entry.way, model: entry.model } };
  };
}
