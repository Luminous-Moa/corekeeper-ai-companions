import {
  BIOME_KO, EXTRA_KINDS, FIND_NAMES, TELL_ONLY_FIND_IDS, HEARD_FIND, HEARD_SHOW, JOSA, LINKS, RARE_FIND_IDS, TALK_KINDS, byDist, cellCenter, dist, distToCell,
  downFirst, downFoes, goalAt, heardArea, heardExtra, heardFrom, heardIn, heardOrder, heardRows,
  heardTo, lc, measuredGot, orderChains, orderLinker, queryOrders, planSteps, playAt, playerRelations, realOf, squash, talkNames
} from './memderive.mjs';
import {
  BASE_DEAD, HEARD_KIND, MINOR, OUT_KO, WIDE_CAP, WIDE_SHARE, ago, areaName, atPlay, atTime, realAtPlay, byText, indexText, playerSection,
  compactLines, evLine, header, heardLine, heardSection, heardWhen,
  heardWindow, keepKind, keepPlace, keyName, knownBase, knownNote, memName, more, objName, oneMeal, runLine,
  score, sec, shortName, unixAgo, avoidSection, chestLine, chestSection, isBaseChest, baseChestCountNote, BASE_CHEST_INSIDE_NOTE,
  CHEST_SEEN_MAX, CHEST_SEEN_CHARS, basePlaceLabel, baseChestFreshness, collectCappedRows, liveBaseCountNote, liveBaseChestLine, liveBaseChestSection,
  exitSections, farmSection, waterSection,
  clockAbs, clockRel, heardUnix, nowMs, timeOn, yearDate, sinceNote, DB_ASIDE
} from './memrender.mjs';

import * as kg from '../knowledge/kg.mjs';
import { itemQueryFields } from './item-names.mjs';
import { createHash, randomUUID } from 'node:crypto';

// Character budgets remain available to replay callers.
export const LIMITS = { index: Infinity, prefetch: Infinity, query: Infinity, search: Infinity };
export { CAPS } from './memrender.mjs';
export const isSpatialOn = () => !!LINKS.spatial;

function baseObjKey(ctx, itemId) {
  if (!itemId) return '';
  return ctx?.store?.objKey?.(itemId) || ctx?.game?.byName?.get(itemId) || '';
}

function liveBaseChests(ctx) {
  const st = ctx?.stock;
  if (!st?.has || st.hasChestDetail !== true || !Array.isArray(st.chests)) return null;
  return st.chests.filter((c) => c.base !== '');
}

// Sorts matched base-chest records by distance and partitions accessible vs no-way entries.
function partitionLiveBase(entries, xy, chestOf = (x) => x) {
  const sorted = [...entries].sort((a, b) => byDist(xy)(chestOf(a), chestOf(b)));
  const acc = [];
  const nw = [];
  for (const e of sorted) (chestOf(e).noway ? nw : acc).push(e);
  return { acc, nw, ordered: [...acc, ...nw] };
}

const newChestCap = () => ({ rows: CHEST_SEEN_MAX, chars: CHEST_SEEN_CHARS });
const outpostIdsOf = (chests) => [...new Set(chests.filter((c) => c.base && c.base !== 'base').map((c) => c.base))];

const CANONICAL_ROLE_WORDS = new Set(['광물', '재료', '음식', '블록', '설치물', '장비', '안씀', '뺌']);
const ROLE_DISPLAY_MAP = { 광물: '광물', 재료: '재료', 음식: '음식', 블록: '블록', 설치물: '설치물', 장비: '장비', 안씀: '안 씀', 뺌: '뺌' };
const ROLE_JOSA_RE = new RegExp(`(?:${JOSA})$`);

function chestRoleTokens(c) {
  const tag = String(c?.role?.tag || '').trim();
  if (!tag) return [];
  const inner = tag.replace(/^\[|\]$/g, '').trim();
  if (!inner) return [];
  const parts = inner.split('·').map((p) => squash(p.replace(/\d+$/, ''))).filter((p) => CANONICAL_ROLE_WORDS.has(p));
  if (!parts.length) return [];
  return parts.length > 1 ? [...parts, parts.join('·')] : parts;
}

function matchCanonicalRoleQuery(rawQuery, baseChests) {
  const cleaned = String(rawQuery || '').replace(/[\[\]()?!.,~…]/g, '').trim();
  if (!cleaned) return null;
  const present = new Set();
  for (const c of baseChests) for (const tok of chestRoleTokens(c)) present.add(tok);
  if (!present.size) return null;
  const sq = squash(cleaned);
  const candidates = [sq];
  const stripped = sq.replace(ROLE_JOSA_RE, '');
  if (stripped && stripped !== sq) candidates.push(stripped);
  for (const cand of candidates) {
    if (!present.has(cand)) continue;
    const parts = cand.split('·');
    if (parts.every((p) => CANONICAL_ROLE_WORDS.has(p))) {
      return { token: cand, display: parts.map((p) => ROLE_DISPLAY_MAP[p] || p).join('·') };
    }
  }
  return null;
}

// Allowed objects for names and suggestions: open in the view ∪ in this character's own memory ∪ opened base chests in this report.
function allowed(ctx) {
  const s = new Set(ctx.store.keys().filter(k => k.startsWith('o:') || k.startsWith('n:')));
  if (ctx.view) for (const k of ctx.view.open) s.add(k);
  if (ctx.stock?.has) {
    for (const c of ctx.stock.chests) {
      if (c.base === '' || c.opened !== true || !c.items) continue;
      for (const [id, n] of Object.entries(c.items)) {
        if (!(n > 0)) continue;
        const k = baseObjKey(ctx, id);
        if (k.startsWith('o:')) s.add(k);
      }
    }
  }
  return s;
}

// A player key that differs from the host's name only in case is the host's key (one block for one person, re-review R2).
const hostKey = (ctx, k) => { const h = ctx.store.meta().hostName; return h && k.startsWith('p:') && lc(k.slice(2)) === lc(h) ? `p:${h}` : k; };

// A target written as n:<name> (the upper LLM writes its "about" keys so: n:CopperOre). The index keeps a game object
// under its o: key (objKey), so the same object must be found here: a name of the game data — the internal name, or the
// Korean / English one as a bare name is — among what this character may see (allowed) gives that o: key, the same as
// the bare name does. A name kept as an n: key in this character's memory (not in the game data) stays that key, and
// so does a name that is neither (an object this character has not seen is not named here).
function nameKeys(ctx, q) {
  if (ctx.store.has(q)) return [q];
  const name = lc(q.slice(2).trim());
  if (!name || !ctx.game) return [q];
  const hit = [...allowed(ctx)].filter((k) => { if (k.startsWith('n:')) return lc(k.slice(2)) === name; if (!k.startsWith('o:')) return false; const n = ctx.game.nodes[k]; return !!n && [n.name, n.ko, n.en].some((x) => x && lc(x) === name); });
  return hit.length ? hit : [q];
}

// A target string -> one or more keys. Keys pass through (o:, n:, area:, b:, tile:, p:/player:, g:, e:, r:). Names are
// looked up in the allowed objects and the biomes; a name that is both (Slime, Larva) gives both.
export function resolveTarget(ctx, q) {
  q = String(q ?? '').trim();
  if (!q) return { keys: [], err: '대상이 비었음' };
  // 이름 꼴 (2026-11-12): a key with its name as lists show it ("o:8500 구리 투구") is the key
  { const m = /^(o:\d+)\s+\S/.exec(q); if (m) q = m[1]; }
  const r = resolveTarget0(ctx, q);
  if (r.keys.length) return r;
  // "구리 모루(CopperAnvil)" (a name with its other name, as the name lists show them): either part
  const m = /^(.+?)\s*\(([^()]+)\)\s*$/.exec(q);
  if (m && !/^(p|player):/.test(q)) for (const x of [m[1], m[2]]) { const r2 = resolveTarget0(ctx, x.trim()); if (r2.keys.length) return r2; }
  return r;
}
function resolveTarget0(ctx, q) {
  if (/^o:\d+$/.test(q)) return allowed(ctx).has(q) ? { keys: [q] } : { keys: [], err: `${q}는 이 캐릭터가 본 적 없거나 기록에 없음` };
  if (/^n:/.test(q)) return { keys: nameKeys(ctx, q) };
  if (/^area:/.test(q)) return { keys: [`area:${q.slice(5)}`] };
  if (/^b:\d+$/.test(q) && ctx.game?.nodes[q]) return { keys: [`area:${ctx.game.nodes[q].name}`] };
  if (/^(p|player):/.test(q)) return { keys: [hostKey(ctx, `p:${q.replace(/^(p|player):/, '').replace(/\s*\([^)]*\)\s*$/, '').trim()}`)] };
  if (/^tile:-?\d+,-?\d+$/.test(q) || /^(g|e|r):/.test(q)) return { keys: [q] };
  if (/^(tile|cell):/.test(q)) return { keys: [], err: `좌표는 tile:x,y(정수 타일 좌표) 꼴로` };
  const ql = lc(q);
  const keys = [];
  for (const [a, ko] of Object.entries(BIOME_KO)) if (lc(a) === ql || lc(ko) === ql || ko.split(/[()·]/).some((x) => x && lc(x) === ql)) keys.push(`area:${a}`);
  if (ctx.store.has(`area:${q}`) && !keys.includes(`area:${q}`)) keys.push(`area:${q}`);
  const al = allowed(ctx);
  const names = (k) => (k.startsWith('n:') ? [k.slice(2)] : (() => { const n = ctx.game?.nodes[k]; return n ? [n.name, n.ko, n.en] : []; })());
  const qs = squash(q);   // spaces do not matter in a name ("구리검" = "구리 검", 2026-11-12)
  const exact = [...al].filter((k) => names(k).some((x) => x && (lc(x) === ql || squash(x) === qs)));
  if (exact.length) keys.push(...exact);
  for (const p of ctx.store.keys()) if (p.startsWith('p:') && lc(p.slice(2)) === ql) keys.push(p);
  const host = ctx.store.meta().hostName;
  if (host && lc(host) === ql) keys.push(`p:${host}`);
  // B4: a member heard in the world talk, by its shown name or member id ("ChatGPT", "gpt")
  if (ctx.heard && !keys.some((k) => k.startsWith('p:'))) { const x = ctx.heard.list.find(({ h }) => !h.host && !h.notice && (lc(h.from) === ql || lc(h.fromId) === ql)); if (x) keys.push(`p:${x.h.from || x.h.fromId}`); }
  if (keys.length) return { keys: [...new Set(keys.map((k) => hostKey(ctx, k)))] };
  const part = [...al].filter((k) => names(k).some((x) => x && (lc(x).includes(ql) || (qs && squash(x).includes(qs)))));
  if (part.length === 1) return { keys: part };
  const sug = (part.length ? part : [...al].filter((k) => names(k).some((x) => x && lc(x).includes(ql))));
  return { keys: [], err: `'${q}'를 이 캐릭터의 기억·본 것에서 찾지 못함${sug.length ? `. 비슷한 것: ${sug.map((k) => `${k} ${keyName(ctx, k)}`).join(', ')}` : ''}` };
}

// ---------------------------------------------------------------- the index the LLM always sees

export function memoryIndex(ctx) {
  const store = ctx.store;
  const enemies = new Map(), places = new Map(), mates = new Map(), foods = new Map();
  let noAreaFights = 0, hasOrders = false;
  // (B12: lastT / cT — the real times of those events, shown only while memTime is on)
  const bump = (m, k, r, f) => { let o = m.get(k); if (!o) m.set(k, o = { k, s: 0, last: -1, lastKind: '', fights: 0, downNear: 0, downNearest: 0, together: 0, cAt: -1, c: null, cKind: '', n: 0 }); o.s += score(ctx, r); o.n++; if (r.play >= o.last) { o.last = r.play; o.lastKind = r.kind; o.lastT = r.t; } if (r.c && r.play >= o.cAt) { o.cAt = r.play; o.c = r.c; o.cKind = r.kind; o.cT = r.t; } f(o); };
  for (const r of store.rows()) {
    if (r.kind === 'fight') {
      for (const [k] of r.enemies || []) bump(enemies, k, r, (o) => o.fights++);
      for (const w of r.with || []) bump(mates, `p:${w.split('(')[0]}`, r, (o) => { o.together++; o.role = w.includes('(AI)') ? 'AI' : w.includes('호스트') ? '호스트' : ''; });
    } else if (r.kind === 'down') {
      const first = downFirst(r);
      (r.by ? [...new Set(downFoes(r))] : r.enemies || []).forEach((k, i) => bump(enemies, k, r, (o) => { o.downNear++; if (r.by ? k === first : i === 0) o.downNearest++; }));
      const pl = store.place(r);
      if (pl) {
        const ck = pl.cell.join(',');
        bump(places, `cell:${ck}`, r, (o) => { o.downs = (o.downs || 0) + 1; o.tile = pl.tile || o.tile || cellCenter(...pl.cell); o.by = r.by ? undefined : (r.enemies || [])[0]; o.why = r.by ? byText(ctx, r.by[0] || { kind: 'unknown' }) : ''; o.area = r.area; });
      }
      if (r.area) bump(places, `area:${r.area}`, r, (o) => (o.downs = (o.downs || 0) + 1));
    } else if (r.kind === 'eat') {
      for (const f of r.foods || []) foods.set(f.key, (foods.get(f.key) || 0) + f.n);
    } else if (r.kind === 'order') {
      hasOrders = true;
    } else if (r.kind === 'boss_seen' || r.kind === 'boss_kill') {
      if (r.boss) bump(enemies, r.boss, r, (o) => { o.boss = true; });
    }
    if (r.kind === 'fight') { const a = store.area(r); if (a) bump(places, `area:${a.area}`, r, (o) => { o.fights = (o.fights || 0) + 1; if (a.est) o.fightsEst = (o.fightsEst || 0) + 1; }); else noAreaFights++; }
    else if (r.kind === 'area_enter' && r.area) bump(places, `area:${r.area}`, r, () => {});
  }
  // the host is a teammate row even with no fight together (requests, talk, things handed over)
  const host = store.meta().hostName;
  for (const r of store.rows()) if (r.kind === 'chat' && r.role === 'host' && r.from) bump(mates, `p:${r.from}`, r, (o) => { o.role = r.from === host ? '호스트' : o.role || ''; });
  if (host && !mates.has(`p:${host}`) && hasOrders) mates.set(`p:${host}`, { k: `p:${host}`, s: 0, last: -1, together: 0, role: '호스트', n: 0 });
  for (const o of mates.values()) {
    const R = playerRelations(ctx, o.k.slice(2));
    o.rel = R; if (R.isHost) o.role = '호스트';
    if (R.last > o.last) { o.last = R.last; if (timeOn(ctx)) o.lastT = realAtPlay(ctx, R.last); }
    o.s += (R.ask.length + R.give.length + R.talk.length) * score(ctx, { kind: 'goal_end', play: R.last });
  }
  return indexText(ctx, { enemies, places, mates, noAreaFights, foods });
}

// ---------------------------------------------------------------- B12 memTime: the t field (when · about · find)
// v2 4.4 C7 (design-v3 3.5; v1 11.3 with the relative words taken out): t: [start, end], absolute times only — "11/16 13:45"
// (that minute, the end through its 59th second), "11/16" (that day 00:00~24:00), unix seconds. The year: the latest not
// after now (ctx.recvAt). Words like 오늘·어제·지금 are refused (err 'arg') with how to write it; no word -> range mapping in
// the code (U2). Ends the other way round are put right and said; one value (not a list) is [it, it]. While memTime is off
// t is not read at all (the bytes of before). Returns null (no t), {err} or {from, to (unix, both inclusive), text, notes}.
const T_ABS = /^\s*(\d{1,2})\s*\/\s*(\d{1,2})(?:\s+(\d{1,2}):(\d{2}))?\s*$/, T_UNIX = /^\s*\d{9,11}(?:\.\d+)?\s*$/;
const T_REL = /오늘|어제|그제|그저께|내일|지금|방금|아까|이따|어젯|오전|오후|아침|저녁|밤|새벽|전|후|today|yesterday|now|ago/i;
const T_HOW = 't는 [시작, 끝] 절대 시각 둘(하나만 쓰면 [그것, 그것]으로 읽음) — "11/16 13:45"(그 분), "11/16"(그날 하루), 유닉스 초. 예: {"q":"when","t":["11/16 09:00","11/16 12:00"]}, 그날 하루는 "t":["11/16"]. 오늘·어제·지금 같은 낱말은 받지 않음 — 절대 시각으로(목차 머리의 지금 시각 참고)';
// unix seconds: a number or digits, 9~11 digits before the point (1e8 <= u < 1e11) — a number out of it ([90, 30], ms) is
// refused like any other form (review-7 중1)
const T_UNIX_MIN = 1e8, T_UNIX_MAX = 1e11;
function tEnd(v, isEnd, now) {
  if (typeof v === 'number' || T_UNIX.test(String(v ?? ''))) { const u = +v; return Number.isFinite(u) && u >= T_UNIX_MIN && u < T_UNIX_MAX ? { u, text: clockAbs(u) } : null; }
  const m = T_ABS.exec(String(v ?? ''));
  if (!m) return null;
  const day = yearDate(+m[1], +m[2], now);
  if (day == null) return null;
  const d = new Date(day);
  if (m[3] == null) { if (isEnd) { d.setDate(d.getDate() + 1); return { u: d.getTime() / 1000 - 0.001, text: `${+m[1]}/${+m[2]} 24:00` }; } return { u: day / 1000, text: `${+m[1]}/${+m[2]} 00:00` }; }
  const h = +m[3], mi = +m[4];
  // "11/24 24:00" (the end the result head writes for a day, review-7 사1): the day's end, or as a start the next day 00:00
  if (h === 24 && mi === 0) { d.setDate(d.getDate() + 1); return { u: d.getTime() / 1000 - (isEnd ? 0.001 : 0), text: `${+m[1]}/${+m[2]} 24:00` }; }
  if (h > 23 || mi > 59) return null;
  d.setHours(h, mi, 0, 0);
  return { u: d.getTime() / 1000 + (isEnd ? 59.999 : 0), text: `${+m[1]}/${+m[2]} ${String(h).padStart(2, '0')}:${m[4]}` };
}
export function tRange(ctx, q) {
  if (!timeOn(ctx) || q.t == null || q.t === '' || (Array.isArray(q.t) && !q.t.length)) return null;
  // A single time, either a scalar or a one-element list, supplies both ends of the range.
  const one = !Array.isArray(q.t) || q.t.length === 1, notes = [], raw = !Array.isArray(q.t) ? [q.t, q.t] : q.t.length === 1 ? [q.t[0], q.t[0]] : q.t;
  if (one) notes.push('t 하나를 [그것, 그것]으로 읽음');
  if (raw.length !== 2) return { err: `t는 둘([시작, 끝])이어야 함. ${T_HOW}` };
  const now = nowMs(ctx), a = tEnd(raw[0], false, now), b = tEnd(raw[1], true, now);
  if (!a || !b) {
    const bad = (!a ? raw[0] : raw[1]), rel = T_REL.test(String(bad ?? ''));
    return { err: `t의 '${String(bad ?? '')}'를 읽지 못함${rel ? '(상대 낱말은 받지 않음)' : ''}. ${T_HOW}` };
  }
  let from = a, to = b;
  if (from.u > to.u) { const a2 = tEnd(raw[1], false, now), b2 = tEnd(raw[0], true, now); from = a2; to = b2; notes.push('앞뒤를 바로잡음'); }
  return { from: from.u, to: to.u, text: `${from.text}~${to.text}`, notes };
}
const inT = (tr, t) => t > 0 && t >= tr.from && t <= tr.to;
// "구간 11/15 00:00~11/16 24:00(실제 시각)[, 앞뒤를 바로잡음][, 시각 모름 N개 뺌]"
// review-chatinc-2: with the database answering (ctx.dbSince), a range before its first record says so — its events are unknown, not none
const tHead = (tr, unknown, ctx = null) => `구간 ${tr.text}(실제 시각${tr.notes.length ? `, ${tr.notes.join(', ')}` : ''}${unknown ? `, 시각 모름 ${unknown}개 뺌` : ''}${ctx?.dbSince && tr.from < ctx.dbSince ? (tr.to < ctx.dbSince ? `, ${sinceNote(ctx)}라 이 구간 사건은 알 수 없음 — ${DB_ASIDE}` : `, ${sinceNote(ctx)}라 그 앞 사건은 없음`) : ''})`;

// ---------------------------------------------------------------- queries

const ranked = (ctx, list) => [...list].sort((a, b) => score(ctx, b) - score(ctx, a) || b.play - a.play);

function qAbout(ctx, q, opts) {
  // B12 (memTime on): t — the thing's events and attempts of that real-time range only (the [ ] sections at the end are the
  // memory as it is now, and the heard lines, as without t). 기억고침묶음 5 (사용자 결정 2026-11-25 "2번은 그렇게 하자"; B13 T3: about
  // p:Luminous t 11/13 gave today's 25 lines, the answer an unfounded "11/13에 쓰러짐"): a p: target is filtered by t too — every
  // section (부탁받은 일 … 함께 싸움, 들은 말) of the range only, "…와 겪은 일 0개" when none; tile: / g: / e: / r: — never read
  // silently: err 'arg' with the query that does it (ABOUT_NO_T)
  const tr = tRange(ctx, q);
  if (tr?.err) return { text: tr.err, hits: 0, err: 'arg' };
  const t = resolveTarget(ctx, q.target);
  if (!t.keys.length) return { text: t.err, hits: 0, err: 'target' };
  if (tr) { const no = t.keys.find((k) => /^(tile|g|e|r):/.test(k)); if (no) return { text: ABOUT_NO_T(no, q.t), hits: 0, err: 'arg' }; }
  if (tr) opts = { ...opts, visible: r => inT(tr, r.t) };
  const parts = [], b1 = [];   // B1: the sections of every key, after all the old parts
  let hits = 0, tUnk = 0, tPlayer = 0, farmKey;
  const tf = (l, tOf) => { if (!tr) return l; tUnk += l.filter((x) => !(tOf(x) > 0)).length; return l.filter((x) => inT(tr, tOf(x))); };
  for (const k of t.keys) {
    let linked;
    if (k.startsWith('tile:')) linked = qNear(ctx, { place: k }, opts);
    else if (k.startsWith('g:')) {
      linked = qGoal(ctx, { key: k }, null, opts);
      if (t.keys.length === 1 && typeof q.target === 'string' && q.target.trim() === k) farmKey = linked.farmKey;
    }
    else if (k.startsWith('e:') || k.startsWith('r:')) linked = qFollow(ctx, { id: k }, opts);
    else if (k.startsWith('p:')) {
      const name = k.slice(2);
      let heard = heardRows(ctx, h => heardFrom(ctx, h, name) || heardTo(h, name)), R = playerRelations(ctx, name, opts.links(), opts.visible);
      if (tr) {   // 기억고침묶음 5: the person's rows of the range (each by its own real time; not known: counted, left out)
        tPlayer++;
        const tOf = (x) => x.t > 0 ? x.t : x.r?.t > 0 ? x.r.t : x.u?.t1 > 0 ? x.u.t1 : x.direct?.t1 > 0 ? x.direct.t1 : realAtPlay(ctx, x.play);
        const keep = (l, f) => l.filter((x) => { const u = f(x); if (!(u > 0)) { tUnk++; return false; } return inT(tr, u); });
        const ep = R.episodes.map((e) => keep(e, (f) => f.t)).filter((e) => e.length);
        // The order's last state may be outside this window. Select actual
        // transitions first so neither its first note nor a later close leaks.
        const ask = R.ask.flatMap(a => {
          if (a.direct) return keep([a], tOf);
          const orders = keep(a.g.orders, o => o.t);
          if (!orders.length) return [];
          const row = orders.at(-1);
          const g = { orders, text: row.text, cmd: /^\/ai goal\b/.test(row.text) };
          const rs = keep(a.rs, u => u.t1);
          return [{ g, t: row.t, play: row.play, rs, chained: rs.filter(u => opts.links().chained.has(u.run)).length,
            candidates: keep(a.candidates || [], u => u.t1), plans: keep(a.plans, p => p.t) }];
        }).sort((a, b) => b.play - a.play);
        R = { ...R, ask, give: keep(R.give, tOf), together: keep(R.together, tOf), talk: keep(R.talk, tOf), marked: keep(R.marked, tOf), episodes: ep, fights: ep.flat() };
        const all = [...R.ask, ...R.give, ...R.together, ...R.talk, ...R.marked, ...R.fights];
        R.last = all.length ? Math.max(...all.map(x => x.play)) : -1;
        if (all.length) R.lastT = Math.max(...all.map(tOf));
        heard = keep(heard, (x) => heardUnix(x.h));
        if (!all.length && !heard.length) { parts.push(`${k} ${name}${R.isHost ? '(호스트)' : ''}: 이 구간에 겪은 일 0개(부탁받은 일·주고받은 것·함께 한 일·나눈 말·함께 싸움·들은 말 모두 이 구간에 없음)`); continue; }
      }
      linked = playerSection(ctx, k, R, heard, opts);
    }
    if (linked) {
      parts.push(linked.text);
      hits += linked.hits;
      b1.push(...(linked.b1 || []));
      continue;
    }
    let evs = oneMeal(ctx, ctx.store.byKey(k).filter((r) => r.kind !== 'goal_start' && r.kind !== 'goal_continue'));
    // I4: the host's words / instructions that named it (an object this character may see: resolveTarget gave it)
    const named = ctx.store.named(k).filter((r) => !evs.includes(r));
    evs = tf([...evs, ...named], (r) => r.t);
    let estFights = 0;
    if (k.startsWith('area:')) { const a = k.slice(5); const extra = tf(ctx.store.rows().filter((r) => r.kind === 'fight' && !r.area && ctx.store.area(r)?.area === a), (r) => r.t); estFights = extra.length; evs = [...evs, ...extra]; }
    const runsAbout = tf([...ctx.store.runs()].filter((u) => k === ctx.store.objKey(u.item)), (u) => (u.t1 > 0 ? u.t1 : u.t0));
    hits += evs.length + runsAbout.length;
    const fights = evs.filter((r) => r.kind === 'fight'), downsAll = evs.filter((r) => r.kind === 'down');
    // 쓰러진 원인: a down with its causes on record counts for an enemy only when the enemy is among them (it is still listed)
    const downs = k.startsWith('area:') ? downsAll : downsAll.filter((r) => !r.by || r.near === k || r.by.some((b) => b.key === k));
    const nearest = downs.filter((r) => downFirst(r) === k).length, blew = downsAll.filter((r) => r.by && r.by.some((b) => b.kind === 'explosion' && b.key === k)).length;
    const hpNote = k.startsWith('o:') && ctx.game?.nodes[k]?.hp ? `(체력 ${ctx.game.nodes[k].hp})` : '';
    const last = evs.length ? atPlay(ctx, Math.max(...evs.map((r) => r.play))) : '-';   // (기억고침묶음 1: memTime on — real)
    let sum = `${k} ${keyName(ctx, k)}${hpNote}: `;
    if (k.startsWith('area:')) sum += `쓰러짐 ${downs.length} · 싸움 ${fights.length}${estFights ? `(그중 장소 추정 ${estFights})` : ''} · 기록 ${evs.length} · 마지막 ${last}`;
    else {
      // 먹은음식-기억: the meals with it (count of this food only) and what known.json says it saw / held
      const MS = ctx.store.meals(), eats = evs.filter((r) => r.kind === 'eat'), ate = eats.reduce((a, r) => a + (MS.of.get(r)?.foods || r.foods || []).filter((f) => f.key === k).reduce((x, f) => x + f.n, 0), 0);
      sum += `싸움 ${fights.length}(쓰러짐 있던 싸움 ${fights.filter((f) => f.downs).length}) · 쓰러질 때 근처 ${downs.length - blew}, 가장 가까운 적 ${nearest}${blew ? ` · 이것의 폭발로 쓰러짐 ${blew}` : ''}${runsAbout.length ? ` · 이것을 목표로 한 시도 ${runsAbout.length}` : ''}${eats.length ? ` · 먹음 ${eats.length}번(${ate}개)` : ''} · 마지막 ${last}`;
    }
    const seen = knownNote(ctx, k, findPlaces(ctx, k));
    if (seen) sum += ` · ${seen}`;
    // B1b L10: the character's own words / decisions / problem reports that named it (the latest SELF_SHOW, the rest
    // counted); B1a: where it is remembered now and the chests it was in — sections after all the old parts. (Those
    // events are never in evs: selfNamed leaves out the event's own keys and about keys, and byNamed is the host's only.)
    const self = LINKS.text ? ctx.store.selfNamed(k).sort((a, b) => b.play - a.play || b.id - a.id) : [];
    const mine = [...sec(`내 말 · ${k} ${shortName(ctx, k)} — 이것이 나온 내가 한 말·판단·문제 보고 ${self.length}(관찰 아님, 최근 것부터${more(self.length, SELF_SHOW, `{"q":"find","text":"${shortName(ctx, k)}"} 또는 {"q":"when","ago_min":[분,분],"kind":"plan_result|chat|problem"}`)})`, self.slice(0, SELF_SHOW).map((r) => evLine(ctx, r))), ...spatialAbout(ctx, k)];
    hits += self.length + b1Count(mine) - Math.min(self.length, SELF_SHOW);
    // B4: what it heard others say naming it (an object) or said where it is (an area: by the speaker's tile, the area its
    // own records give that cell) — B1 sections after this key's own (never in the old parts or their counts)
    const heard = !ctx.heard ? [] : k.startsWith('area:') ? heardRows(ctx, (h) => heardArea(ctx, h) === k.slice(5)) : (ctx.heard.named.get(k) || []);
    hits += heard.length;
    b1.push(...mine, ...heardSection(ctx, k.startsWith('area:') ? `${k} ${keyName(ctx, k)} — 말한 자리가 이 지역(말한 이의 타일을 내 기록의 같은 16칸 묶음 지역으로 추정)` : `${k} ${shortName(ctx, k)} — 이것이 나온 말`, heard));
    b1.push(...nearbySection(ctx, runsAbout));   // B11: the people near at those attempts' ends (a DbStore only)
    if (!evs.length && !runsAbout.length) { parts.push(tr ? `${k} ${keyName(ctx, k)}: 이 구간에 사건 기록 없음${noneSince(ctx)}${seen ? ` · ${seen}` : ''}` : seen ? `${k} ${keyName(ctx, k)}: 사건 기록 없음${noneSince(ctx)} · ${seen}` : `${k} ${keyName(ctx, k)}: 기록 없음(${sinceNote(ctx) ? `${sinceNote(ctx)} — ` : ''}겪지 않았다는 뜻이지 안전하다는 뜻은 아님)`); continue; }
    // I7: an area key on a third of all events (the one area played in) — the main lines and the rest counted
    const wide = k.startsWith('area:') && evs.length > WIDE_CAP && ctx.store.count(k) > WIDE_SHARE * ctx.store.meta().count;   // the key's share of all events (goal starts included)
    // aboutdup (2026-11-18): an attempt aimed at it was shown twice — its goal_end event line ("[e:N] 언제 [r:…] …", in
    // evs: the end event carries the item) and its attempt line ("[r:…] …" + the placing note). The event line holds the
    // whole attempt line (evLine goal_end = runLine of the same run) plus its e: id and its time, so it stays and takes
    // the placing note; the attempt line is kept only for an attempt whose end event is not among those lines (an end
    // without the item in its ents; the wide area list, which lists only some events, keeps them all as before).
    const endEv = new Map(evs.filter((r) => r.kind === 'goal_end').map((r) => [r.id, r]));
    const runOf = new Map(wide ? [] : runsAbout.filter((u) => endEv.has(u.ev) && ctx.store.run(endEv.get(u.ev).run) === u).map((u) => [u.ev, u]));
    const evLines = wide ? compactLines(ctx, ranked(ctx, evs), '이 지역은 거의 모든 기록에 붙음 — 좁히려면 {"q":"near","place":"tile:x,y"} 또는 {"q":"when","ago_min":[분,분],"kind":"종류"}', WIDE_CAP, keepPlace, { read: opts }) : ranked(ctx, evs).map((r) => (runOf.has(r.id) ? `${evLine(ctx, r, opts)}${placedNote(ctx, runOf.get(r.id))}` : evLine(ctx, r, opts)));
    const lines = [...evLines, ...runsAbout.filter((u) => !runOf.has(u.ev)).sort((a, b) => b.play1 - a.play1).map((u) => `${runLine(ctx, u, false, opts)}${placedNote(ctx, u)}`)];
    parts.push(`${sum}\n${lines.join('\n')}`);
  }
  if (tr) parts.unshift(`(${tHead(tr, tUnk, ctx)} — ${tPlayer === t.keys.length ? 'p: 대상은 칸마다(들은 말 포함) 이 구간의 것만' : `사건·시도 줄만 이 구간, 끝의 [ ] 칸은 그대로${tPlayer ? '; p: 대상은 칸마다(들은 말 포함) 이 구간의 것만' : ''}`})`);
  return { text: parts.join('\n'), hits, b1, ...(farmKey ? { farmKey } : {}) };
}

// 기억고침묶음 5 (나): about's targets that t does not filter — said, with the query that answers it (t is never dropped silently).
// tile: is near's (a place: what is there now and what happened there, no time field); g: is goal's (the attempts of a goal —
// those of a time are when's goal ends); e: / r: are one record each (its time is on its line)
function ABOUT_NO_T(k, t) {
  const tv = JSON.stringify(t);
  const how = k.startsWith('tile:') ? `그 자리는 t 없이 {"q":"about","target":"${k}"}나 {"q":"near","place":"${k}"}, 그때 일은 {"q":"when","t":${tv}}`
    : k.startsWith('g:') ? `그 목표의 그때 시도는 {"q":"when","t":${tv},"kind":"goal"}(그 구간 모든 목표의 끝 — 이 키의 줄을 골라 봄), 전 기간은 t 없이 {"q":"goal","key":"${k}"}`
    : `t 없이 {"q":"follow","id":"${k}"}로 봄(때는 그 줄에 있음), 그때 일은 {"q":"when","t":${tv}}`;
  return `about ${k}: 이 대상은 시각(t)으로 거를 수 없음${/^[er]:/.test(k) ? '(한 기록)' : ''} — ${how}`;
}

// 기억고침묶음 6 (사용자 결정 2026-11-25; 2026-11-25-goal질의-0개-원인.md 4절 안 1·안 2): the goal verbs as the mod writes the keys
// (Core/AIGoalKinds.cs: wire name, ExperienceItem — always: "<verb>:<item>", when: with an item only, none: never — and its
// HostWords; goalkey.test checks this table against that file), and the verb words that mean one of them (GOAL_VERB_ALIAS)
export const GOAL_VERBS = Object.freeze({
  gather: ['always', []], explore: ['none', ['탐험', 'explore']], follow: ['none', ['따라와', 'follow']], craft: ['always', ['만들기', 'craft']],
  store: ['when', ['보관', 'store']], home: ['when', ['기지로', 'home']], farm: ['when', ['농사', '밭', 'farm']], cook: ['when', ['요리', 'cook']],
  goto: ['when', ['가기', 'goto']], place: ['when', ['놓기', 'place']], equip: ['always', ['장착', 'equip']], unequip: ['when', ['벗기', 'unequip']],
  hold: ['always', ['들기', 'hold']], take: ['always', ['꺼내기', 'take']], drop: ['always', ['내려놓기', 'drop']], give: ['always', ['건네기', 'give']],
  maintain: ['when', []], smelt: ['when', []], recover_grave: ['none', ['무덤', 'recover_grave']], sleep: ['none', []], use: ['always', []],
  look: ['none', []], sort_chest: ['none', []], hunt: ['when', ['사냥', '보스', 'hunt']],
});
export const GOAL_VERB_ALIAS = Object.freeze({ hoe: 'farm', stash: 'store', mine: 'gather' });
// 2차 검수 반영 (review-2 중요-1, HEAD 2026-11-25): the verbs whose goal takes no item in the mod (AIGoalKinds GoalItemMode.None;
// goalkey.test checks it) — only to these does a verb word's key drop its item as a last guess (hoe:CopperHoe → farm). store and
// the other item-taking verbs never do (store without an item is '모두 넣기', another goal: stash:Furnace is not g:store)
export const GOAL_ITEMLESS = Object.freeze(['explore', 'follow', 'home', 'farm', 'cook', 'goto', 'recover_grave', 'sleep', 'look', 'sort_chest']);
const verbOf = (w) => (GOAL_VERBS[w] ? w : GOAL_VERB_ALIAS[w] || Object.keys(GOAL_VERBS).find((v) => GOAL_VERBS[v][1].includes(w)) || null);
// a goal key with no attempt, no attempt going on and no plan: the keys it may have meant, each kept only when it has a
// record — (1) a verb that takes no item (or this value is not an item name): the verb alone (explore:160,31 → explore);
// (2) a verb word of the same verb (hoe → farm, stash → store, mine → gather, the mod's HostWords); (3) the game graph's
// item: what a smelting gives from this material (smelt:CopperOre → smelt:CopperBar), a processing station's output under
// craft (craft:CopperBar → smelt:CopperBar), a plant's seed (farm:HeartBerryPlant → farm:HeartBerrySeed). Verbs of another
// meaning (give ↔ store) are never joined — the same item's other verb keys are only listed.
function goalKeyFix(ctx, key) {
  const g = ctx.game, [v0, ...rest] = key.split(':'), item = rest.join(':'), v = verbOf(v0);
  if (v === 'explore' && item.toLowerCase() === 'dig') return null;
  const byName = (n) => (g ? Object.keys(g.nodes).find((k) => /^o:\d+$/.test(k) && g.nodes[k].name === n) : null);
  const isItem = (n) => (g ? !!byName(n) : /^[A-Z][A-Za-z0-9_]*$/.test(n));
  const cands = [], bare = [];   // bare: the verb alone as a last guess (hoe:CopperHoe → farm when farm:CopperHoe has no record)
  const add = (k, l = cands) => { if (k && k !== key && !cands.includes(k) && !bare.includes(k)) l.push(k); };
  if (v) {
    const mode = GOAL_VERBS[v][0];
    if (!item) add(v);
    else if (mode === 'none' || (mode === 'when' && !isItem(item))) add(v);
    else { add(`${v}:${item}`); if (v !== v0 && GOAL_ITEMLESS.includes(v)) add(v, bare); }
    if (item && g) {
      const ik = byName(item), nm = (k) => g.nodes[k]?.name;
      const process = (k) => kg.recipeOf(g, k, null).at.some((a) => a.kind === 'process');   // every ProcessResources station: the mod's smelt goal runs at any of them (AISmelt; review-3)
      if (ik && v === 'smelt') for (const e of g.out[ik]?.ingredient || []) if (process(e[2]) && nm(e[2])) add(`smelt:${nm(e[2])}`);
      if (ik && v === 'craft' && process(ik)) add(`smelt:${item}`);
      if (v === 'farm' && /Plant$/.test(item) && byName(item.replace(/Plant$/, 'Seed'))) add(`farm:${item.replace(/Plant$/, 'Seed')}`);   // (review-2 사소-1: farm only — take:식물 may mean its fruit)
    }
  }
  const tried = (k) => ctx.store.runsByKey(k).length, planned = (k) => (LINKS.text ? ctx.store.plans(k).length : 0);
  const has = (k) => tried(k) || planned(k), f1 = cands.filter(has), found = f1.length ? f1 : bare.filter(has);
  const say = (k) => `g:${k}(${tried(k) ? `시도 ${tried(k)}` : `판단 ${planned(k)}번`})`;
  const keys = new Set([...ctx.store.runKeys(), ...(LINKS.text ? ctx.store.planKeys() : [])]);
  const other = item ? [...keys].filter((k) => { const [kv, ...kr] = k.split(':'); return kr.join(':') === item && kv !== v0 && kv !== v && !found.includes(k); }).sort() : [];
  const notes = [];
  if (!v) notes.push(`${v0}는 목표 동사가 아님 — 있는 동사: ${Object.keys(GOAL_VERBS).join('·')}`);
  if (found.length > 1) notes.push(`뜻이 가까운 목표 키(하나로 정하지 않음): ${found.map(say).join(', ')}`);
  if (other.length) notes.push(`같은 물건의 목표 키: ${other.map(say).join(', ')}`);
  return { to: found.length === 1 ? found[0] : null, notes };
}

function qGoal(ctx, q, fixedFrom = null, opts = {}) {
  let key = String(q.key || '').replace(/^g:/, '');
  if (!ctx.store.runsByKey(key).length) { const k2 = key.replace(/^([a-z_]+):n:\s*/, '$1:'); if (ctx.store.runsByKey(k2).length || (LINKS.text && !ctx.store.plans(key).length && ctx.store.plans(k2).length)) key = k2; }   // g:gather:n:CopperOre: the goal keys carry the bare name
  if (!key) return { text: 'goal 질의에는 key가 필요(예: {"q":"goal","key":"g:gather:CopperOre"})', hits: 0, err: 'arg' };
  const runs = ctx.store.runsByKey(key);
  let list = runs.sort((a, b) => b.play1 - a.play1);
  if (q.before != null && Number.isFinite(+q.before)) list = list.filter((u) => beforeOk(ctx, u.t1 > 0 ? u.t1 : u.t0, u.play1, +q.before));
  // I3 (2026-11-12): the attempt of this goal going on now (a start with no end yet, nothing started after it) — a goal
  // result used to show ended attempts only (기억 점검 Q6: '구리 몇 개 캤어?' while it was still mining)
  const goingOn = q.before != null ? null : (() => { const g = goalAt(ctx, Infinity); return g && g.key === key && !ctx.store.run(g.run) ? g : null; })();
  if (!list.length && !goingOn) {
    // 기억고침묶음 6: nothing under the key at all (no attempt, none going on, no plan) — the key it plainly meant, read and said
    // ("(목표 키를 고쳐 읽음: g:A→g:B)" as fixFields' line), when exactly one such key has a record; else the notes after the result
    const fix = !runs.length && !fixedFrom && !(LINKS.text && ctx.store.plans(key).length) ? goalKeyFix(ctx, key) : null;
    if (fix?.to) { const r = qGoal(ctx, { ...q, key: `g:${fix.to}` }, key, opts); return { ...r, text: `(목표 키를 고쳐 읽음: g:${key}→g:${fix.to})\n${r.text}` }; }
    const near = [...ctx.store.runKeys()].filter((k) => k.split(':')[0] === key.split(':')[0]);
    // B1b: planned, never tried — the decisions, and (검수 하-6) the goal keys of the same kind that were only planned
    const pl = planLines(ctx, key, new Set(), q.before), doW = key.split(':')[0];
    const only = LINKS.text ? [...ctx.store.planKeys()].filter((k) => k !== key && k.split(':')[0] === doW && !ctx.store.runsByKey(k).length).sort() : [];
    const b1 = [...pl.lines, ...sec(`계획 · 계획에만 있고 시도는 없는 ${doW} 목표 키 ${only.length}`, only.map((k) => `g:${k}(판단 ${ctx.store.plans(k).length}번)`))];
    return { text: `g:${key}: 기록 없음${noneSince(ctx)}${near.length ? `. 있는 목표 키: ${near.map((k) => `g:${k}`).join(', ')}` : ''}${fix?.notes.length ? `. ${fix.notes.join('. ')}` : ''}${relatedHarvest(ctx, fixedFrom || key, list, q.before, opts)}`, hits: pl.n, b1 };
  }
  const by = {}; for (const u of list) by[u.outcome] = (by[u.outcome] || 0) + 1;
  // I3: attempts of this goal one after another with only short other work between (a pickaxe made, a grave opened):
  // one piece of work cut by what came in between (구리 25 시도 7개). Shown as groups, each group's first attempt opened.
  const groups = goalGroups(ctx, list);
  // 검색 결과 보강 (2026-11-12): the latest GOAL_DETAIL attempts and the first one also show what happened inside them
  // (runDetail); the others stay one line each, as before.
  const detail = new Set([...list.slice(0, GOAL_DETAIL), list.at(-1), ...groups.map((g) => g.runs[0])].filter(Boolean));
  const link = detail.size || goingOn ? opts.links() : null;
  const multiFarm = list.length > 1 && /^farm(:|$)/.test(key);
  const read = { ...opts, single: list.length === 1, multiFarm };
  if (q.before != null) read.visible = r => beforeOk(ctx, r.t, r.play, +q.before);
  const farmActsOf = (u) => (u.acts || []).filter((a) => String(a.act || '').startsWith('farm.'));
  const missing = multiFarm ? list.filter((u) => !farmActsOf(u).length).length : 0;
  const unknown = multiFarm ? list.filter((u) => farmActsOf(u).some((a) => a.okUnknown)).length : 0;
  const more = list.length > detail.size ? ` · 시작·지시·쓰러짐은 최근 ${GOAL_DETAIL}개와 처음 시도${groups.length ? '·묶음의 첫 시도' : ''}만` : '';
  const sum = `g:${key}: 시도 ${list.length}${goingOn ? '+진행 중 1' : ''}(${Object.entries(by).map(([o, n]) => `${OUT_KO[o] || o} ${n}`).join(', ')}), 최신 먼저${more}${missing ? ` · 동작 기록 미상 ${missing}건` : ''}${unknown ? ` · 성공 수 미상 ${unknown}건` : ''}`;
  const gl = groups.map((g) => `묶음: 이어서 한 시도 ${g.runs.length}번(${atPlay(ctx, g.runs[0].play0 || g.runs[0].play1)}~${atPlay(ctx, g.runs.at(-1).play1)}${g.got > 0 ? `, 얻은 수 합 ${g.got}` : ''}${g.between.length ? `, 사이에 끼어든 일 ${g.between.join('·')}` : ''}) ${g.runs.map((u) => `r:${u.run}`).join(',')}`);
  const lines = [...gl, ...(goingOn ? [`- 진행 중 [r:${goingOn.run}] ${key}×${goingOn.count ?? '?'} · 시작 ${atTime(ctx, goingOn.t, goingOn.play)}`, ...runDetail(ctx, { run: goingOn.run, key }, link)] : []),
    // (기억고침묶음 1: memTime on — the head is the end's real time, not written twice)
    ...list.flatMap((u) => [`- ${atTime(ctx, u.t1, u.play1)} ${runLine(ctx, u, true, read)}`, ...(detail.has(u) ? runDetail(ctx, u, link, q.before) : [])])];
  // B1b L11: the decisions whose plan held this goal (not the ones already shown as an attempt's '· 판단')
  const pl = planLines(ctx, key, new Set([...detail, ...(goingOn ? [{ run: goingOn.run }] : [])].map((u) => link?.plan.get(u.run) || link?.candidatePlan.get(u.run)).filter(Boolean)), q.before);
  const farmKey = opts.collectFarmKey && !fixedFrom && list.length && typeof q.key === 'string'
    && q.key.replace(/^g:/, '') === key && /^farm(?::[A-Za-z0-9_]+)?$/.test(key);
  return { text: `${sum}\n${lines.join('\n')}${relatedHarvest(ctx, fixedFrom || key, list, q.before, opts)}`, hits: list.length + (goingOn ? 1 : 0) + pl.n, b1: [...pl.lines, ...nearbySection(ctx, list)],
    ...(farmKey ? { farmKey: key } : {}) };
}

// 기억 SQLite B11 (design 2.4, N5; design-v3 3.4-3): the people near at the end of each shown attempt, as the B1 family 곁 at
// the end of the result (never in the old lines, J2; not counted in hits). The store's nearby(run) (DbStore: goal_runs
// nearby_known and the end's nearby / nearby_host roles; FileStore has none: no section, the file path's bytes the same).
function nearbySection(ctx, runs) {
  if (!(LINKS.spatial || LINKS.text || LINKS.heard) || typeof ctx.store.nearby !== 'function' || !runs.length) return [];
  const vals = runs.map((u) => [u, ctx.store.nearby(u.run)]);
  if (!vals.some(([, v]) => v)) return [];
  return sec(`곁 · 보인 시도 ${runs.length}개의 끝날 때 곁(10타일 안, 그때 기준)`, vals.map(([u, v]) => (!v || !v.known ? `r:${u.run} 곁 기록 없음` : `r:${u.run} 끝날 때 곁: ${v.names.length ? v.names.join('·') : '아무도 없음'}`)));
}

// B1b L11 (2026-11-15): the decisions whose plan held a goal (byPlanKey), the latest GOAL_PLANS of them, the rest counted
// — the decision and its why. 검수 하-4: the decisions not taken (set-refused, dropped, failed) are among them, each line
// says its result. shown: plan events already on the page (an attempt's '· 판단').
const GOAL_PLANS = 3;
// goal's before (minutes): by the play clock; 기억고침묶음 1 — memTime on, by the real clock for a record with a real time (as
// its line shows it), the play clock otherwise
const beforeOk = (ctx, t, play, min) => (timeOn(ctx) && t > 0 ? t <= nowMs(ctx) / 1000 - min * 60 : play <= ctx.play - min * 60);
function planLines(ctx, key, shown, before) {
  if (!LINKS.text) return { lines: [], n: 0 };
  let ps = ctx.store.plans(key).filter((r) => !shown.has(r));
  if (before != null && Number.isFinite(+before)) ps = ps.filter((r) => beforeOk(ctx, r.t, r.play, +before));
  if (!ps.length) return { lines: [], n: 0 };
  ps.sort((a, b) => b.play - a.play || b.id - a.id);
  const [doW, item] = key.split(':');
  return { n: ps.length, lines: sec(`계획 · g:${key} — 이 목표가 계획에 든 판단 ${ps.length}(받지 않은 판단도 결과와 함께, 최근 것부터${shown.size ? ", 위 시도의 '· 판단' 말고" : ''}${more(ps.length, GOAL_PLANS, `{"q":"find","text":"${item ? `${doW} ${item}` : doW}"}`)})`, ps.slice(0, GOAL_PLANS).map((r) => evLine(ctx, r))) };
}

// ---------------------------------------------------------------- inside one goal attempt (검색 결과 보강, 2026-11-12)
// A goal attempt's line (runLine) is its end only. The 11-09/11-11 recall tests missed what happened inside it: its start,
// the downs on the way, the instruction it came from. runDetail shows those under the attempt, from links the records
// already have: the run's own events (byRun) and the instruction -> answer -> goal links of orderLinker (the same rule
// the about-player query uses). Nothing is guessed from time alone.
const SELF_SHOW = 5;   // B1b L10: the character's own lines naming a thing, shown in about (latest first)
const GOAL_DETAIL = 3;   // attempts (latest first) shown with their inside, besides the first attempt
const DETAIL_DOWNS = 3;  // downs of one attempt written out; the rest counted, with the follow query that lists them

// Only detailed recall qualifies the associations. The table of contents and
// recipe selection continue to use their own existing orderLinker results.
function runLinks(ctx) {
  const store = ctx.store, linker = orderLinker(store), { groups, section, owner, commands } = queryOrders(store, linker);
  const rows = store.rows(), order = new Map(), plan = new Map(), step = new Map(), chained = new Set(), uncertain = new Set();
  const starts = new Map(), continued = new Set(), candidatePlan = new Map(), candidateOrder = new Map();
  const positions = new Map(), open = new Set(), concurrent = new Map();
  const inherited = new Set(), mayBind = new Set();
  let chains;
  for (const [i, r] of rows.entries()) {
    positions.set(r, i);
    if (section.get(r) !== section.get(rows[i - 1])) { open.clear(); inherited.clear(); }
    if (r.kind === 'order') {
      if (r.now === '따름') open.add(owner.get(r));
      else open.delete(owner.get(r));
      // A repeated legacy instruction inherits "따름" without a new event
      // (AIHostOrders.Add). It can be attached silently by a later keep.
      if (r.was === '따름' || r.now === '따름') {
        const words = lc(r.text).trim().replace(/\s+/g, ' ');
        if (!r.oid && r.was === '따름' && r.now === '밀려남') inherited.add(words);
        else inherited.delete(words);
      }
    }
    if (r.kind === 'goal_start') {
      starts.set(r.run, starts.has(r.run) ? null : r);
      if (open.size > 1) concurrent.set(r.run, [...open]);
      if (inherited.size) mayBind.add(r.run);
    }
    if (r.kind === 'goal_continue') continued.add(r.run);
  }
  for (const u of linker.runs) {
    const start = starts.get(u.run), end = store.row(u.ev), part = section.get(end);
    if (!end || end.run !== u.run || !part || end.sess !== u.sess || start === null) continue;
    if (start && (section.get(start)?.join !== part.join || start.id >= end.id || start.key !== u.key || start.play > end.play)) continue;
    const ids = u.ordersSet, last = u.ordersEnd, numbered = ids !== undefined || last !== undefined;
    const sameId = ids?.length === 1 && last?.length === 1 && ids[0] === last[0];
    const changed = !!u.resets || continued.has(u.run) || u.start === -1;
    const others = concurrent.get(u.run);
    const possibleBind = !!others || (!numbered && mayBind.has(u.run));
    // Keep the execution as evidence under each visible candidate. An empty array
    // identifies no instruction; missing or malformed arrays are not a text match.
    const defer = (legacy = []) => {
      uncertain.add(u.run);
      const possible = numbered ? [...(ids || []), ...(last || [])].map(id => part.ids.get(id)) : legacy;
      for (const g of new Set(possible)) {
        if (!g || section.get(g.orders[0]) !== part) continue;
        const first = g.orders[0];
        if (first.id > end.id) {
          // A replacement starts before the previous command's close is logged.
          // The close belongs to the new run's envelope, not necessarily its command.
          if (!g.cmd || u.source !== 'host' || u.outcome !== 'replaced' || first.was !== '따름'
            || first.now !== '멈춤' || !legacy.includes(g) || first.play < end.play || first.play - end.play > 5) continue;
          candidateOrder.set(u.run, first);
        }
        (g.candidates ??= []).push(u);
      }
    };
    if (start && section.get(start) !== part) {
      // A gap prevents confirmation. Only the end section's own numbers
      // can identify candidates, and only inside the same visible join.
      if (numbered && start.source === u.srcRaw && (u.srcRaw === 'host' || String(u.srcRaw).startsWith('llm:' + ctx.member + '#'))) defer();
      continue;
    }
    let g, o;
    if (u.source === 'host') {
      const matches = (commands.get(u.run) || []).filter(x => section.get(x.orders[0]) === part);
      g = numbered ? part.ids.get(ids?.[0]) : matches.length === 1 ? matches[0] : null;
      if (!numbered && !g) continue;
      // The command is sometimes first recorded at its close. Even with an ID
      // it must fit the original item and time window, and not have closed earlier.
      if (!g?.cmd || !matches.includes(g) || changed || g.conflict || (numbered && (!sameId || !start))
        || (start && (start.source !== 'host' || start.count !== u.count
          || g.orders.some(x => x.id < start.id && x.now !== '따름')
          || hasOtherOrder(rows, positions.get(start), positions.get(end), g, part, owner, null, possibleBind)))) {
        defer(matches);
        continue;
      }
      o = g.orders.find(x => x.now === '따름') || g.orders[0];
    } else {
      if (!u.sess || !u.srcRaw.startsWith('llm:' + ctx.member + '#') || (start && start.source !== u.srcRaw)) continue;
      const ps = (linker.planBy.get(linker.runReport(u)) || []).filter(p => section.get(p) === part);
      if (ps.length !== 1 || ps[0].result !== 'accepted' || ps[0].decision !== 'set'
        || u.srcRaw !== 'llm:' + ctx.member + '#' + ps[0].report) {
        if (numbered) defer();
        continue;
      }
      const p = ps[0], matching = start && !changed ? matchingSteps(p.goal, u, start) : [];
      if (matching.length === 1) {
        plan.set(u.run, p);
        step.set(u.run, matching[0]);
      } else candidatePlan.set(u.run, p);
      const direct = part.follows.get(p.report) || [];
      if (numbered) {
        if (ids?.length === 0 && last?.length === 0) continue;
        g = part.ids.get(ids?.[0]);
      } else if (others || direct.length > 1) {
        defer(others || direct.map(r => owner.get(r)));
        continue;
      } else if (direct.length === 1) g = owner.get(direct[0]);
      else if (start) {
        // Only legacy attempts without a direct report link need the full order history.
        chains ??= orderChains(store, linker);
        g = owner.get(chains.byRun.get(u.run)?.fol);
      }
      if (!g || g.cmd || !start) {
        if (numbered || g) defer([g]);
        continue;
      }
      o = g.orders.findLast(x => x.id <= start.id);
      if (!o || section.get(o) !== part || o.now !== '따름' || o.play > start.play || g.conflict || g.orders[0].was !== '받음') {
        defer([g]);
        continue;
      }
      if (!plan.has(u.run) || (!numbered && (o.report !== p.report || !direct.includes(o)))) {
        if (!numbered) candidateOrder.set(u.run, o);
        defer([g]);
        continue;
      }
      const release = numbered && ids?.length === 1 && last?.length === 0;
      if ((numbered && o.report !== p.report && (o.id >= p.id || direct.length))
        || hasOtherOrder(rows, positions.get(start), positions.get(end), g, part, owner, p, possibleBind || release)) {
        defer([g]);
        continue;
      }
      if (numbered && !sameId) {
        // A single explicit close can explain the empty end set. This relates the
        // instruction to the attempt but never assigns its whole result to it.
        if (release && !others) {
          const changes = g.orders.filter(r => r.id > start.id && r.id < end.id);
          const close = changes[0];
          if (changes.length === 1 && close.oid === ids[0] && close.was === '따름'
            && ['끝남', '멈춤'].includes(close.now) && close.play >= start.play && close.play <= end.play) order.set(u.run, o);
        }
        defer();
        continue;
      }
    }
    order.set(u.run, o);
    g.rs.push(u);
    if (!g.cmd && o.report !== plan.get(u.run).report) { chained.add(u.run); g.chained++; }
  }
  return { linker, groups, starts, order, plan, step, chained, uncertain, owner, candidateOrder, candidatePlan };
}

function matchingSteps(text, u, start) {
  const raw = String(text || '').split(/\s*→\s*/);
  const steps = planSteps(text);
  if (raw.length !== steps.length || start.count !== u.count) return [];
  return steps.filter((s, i) => {
    if (s.do !== u.key.split(':')[0] || s.item !== (u.item || '')) return false;
    if (s.item && u.key !== s.do + ':' + s.item) return false;
    if (/#v\d+/.test(raw[i]) || (s.count && s.count !== u.count)) return false;
    if ([start.mode, u.mode].some(m => m && s.mode && s.mode !== m)) return false;
    if ([start.where, u.where].some(w => w && s.where && s.where !== w)) return false;
    if (s.do === 'give' && (!s.where || (u.to && lc(s.where) !== lc(u.to)) || (start.to && lc(s.where) !== lc(start.to)))) return false;
    if (s.do === 'farm' && u.count > 0 && (!s.mode || s.count !== u.count || /(?:^|\s)count=(?!\d+(?:\s|$))/.test(raw[i]))) return false;
    return true;
  });
}

function hasOtherOrder(rows, begin, end, group, part, owner, initial, possibleBind) {
  for (let i = begin + 1; i < end; i++) {
    const r = rows[i];
    if (r.kind === 'order') {
      if (owner.get(r) === group) {
        if (r.now === '밀려남' || (r.now === '따름' && !(group.cmd && r === group.orders[0]))) return true;
      } else if (r.now === '따름' || r.was === '따름') return true;
    } else if (r.kind === 'plan_result' && r !== initial && r.result === 'accepted' && ['keep', 'ask', 'set'].includes(r.decision)) {
      // BindKeepFollow may attach an already-followed order without a state event.
      if (possibleBind || part.follows.get(r.report)?.some(x => owner.get(x) !== group)) return true;
    }
  }
  return false;
}

// A crop named in the instruction is not a crop observation. Keep direct hits
// and key correction intact, including the time limit on every extra source.
function relatedHarvest(ctx, key, list, before, read) {
  const m = /^farm:(?:n:)?([^:]+)$/.exec(key);
  if (!m || list.some(u => u.acts?.some(a => a.act === 'farm.harvest'))) return '';
  const names = [...allowed(ctx)].filter(k => k.startsWith('o:') && ctx.game?.nodes[k]?.name === m[1]);
  if (names.length !== 1) return '';
  const eligible = r => before == null || (Number.isFinite(+before) && beforeOk(ctx, r.t, r.play, +before));
  const found = [];
  for (const u of ctx.store.runsByKey('farm')) {
    if (u.item || !u.acts?.some(a => a.act === 'farm.harvest' && !a.item)) continue;
    const link = read.links();
    const o = link.order.get(u.run), p = link.plan.get(u.run);
    if (!o || !p || link.step.get(u.run)?.mode !== 'harvest') continue;
    if (!o.named?.includes(names[0]) && !talkNames(ctx.game, o.text).includes(names[0])) continue;
    const evs = ctx.store.byRun(u.run), start = evs.find(r => r.kind === 'goal_start'), end = ctx.store.row(u.ev);
    if (![start, o, p, end].every(eligible)) continue;
    const state = link.owner.get(o).orders.findLast(r => r.id >= o.id && r.id <= u.ev && eligible(r));
    const hold = evs.find(r => r.kind === 'plan_result' && r.result === 'accepted' && r.decision === 'hold' && r.id < u.ev && eligible(r));
    const tail = state && state !== o ? ` → ${state.now} e:${state.id}` : '';
    const why = (hold ? ` · hold e:${hold.id}` : '') + (link.uncertain.has(u.run) ? ' · 실적 귀속 미확정' : '');
    found.push(`- ${atTime(ctx, u.t1, u.play1)} 지시 e:${o.id} ${o.now}${tail} · 시작 e:${start.id} · 채택 e:${p.id}${why} · 끝 e:${u.ev} ${runLine(ctx, u, true, read)}`);
  }
  return found.length ? `\n[관련 실행 · 지시의 품목 ${memName(ctx, names[0])}, 실행 품목 미기록 · 직접 일치에 미포함]\n${found.reverse().join('\n')}` : '';
}

function recallOptions(ctx, opts) {
  let link;
  return { ...opts, wantTiles: opts.wantTiles === true, links: () => (link ??= runLinks(ctx)) };
}

function runDetail(ctx, u, link, before = null) {
  const visible = r => before == null || beforeOk(ctx, r.t, r.play, +before);
  const evs = ctx.store.byRun(u.run).filter(visible);
  const out = [];
  const start = evs.find((r) => r.kind === 'goal_start');
  if (start) out.push(`  · 시작 ${evLine(ctx, start)}`);
  const placed = placedNote(ctx, u);
  if (placed) out.push(`  ${placed.slice(1)}`);
  const o = link?.order.get(u.run) || link?.candidateOrder.get(u.run);
  const p = link?.plan.get(u.run) || link?.candidatePlan.get(u.run);
  if (o && visible(o) && (!p || visible(p))) {
    const label = link.candidateOrder.has(u.run) ? (link.owner.get(o).cmd ? '교체 때 닫힌 명령(귀속 미확정)' : '당시 열린 부탁(귀속 미확정)')
      : link.uncertain.has(u.run) ? '실행 중 종료된 지시(실적 귀속 미확정)' : link.chained.has(u.run) ? '지시(따르던 중 이어 세운 목표)' : '지시';
    out.push(`  · ${label} ${evLine(ctx, o)}`);
  } else if (link?.uncertain.has(u.run)) out.push('  · 부탁별 귀속 미확정');
  if (p && visible(p)) out.push(`  · ${link.candidatePlan.has(u.run) ? '같은 보고(단계 미확정)' : '판단'} ${evLine(ctx, p)}`);
  const downs = evs.filter((r) => r.kind === 'down');
  for (const r of downs.slice(0, DETAIL_DOWNS)) out.push(`  · ${evLine(ctx, r)}`);
  if (downs.length > DETAIL_DOWNS) out.push(`  · 그 밖 쓰러짐 ${downs.length - DETAIL_DOWNS}번({"q":"follow","id":"r:${u.run}","rel":"down"})`);
  const fights = evs.filter((r) => r.kind === 'fight');
  if (fights.length) out.push(`  · 싸움 ${fights.length}번({"q":"follow","id":"r:${u.run}","rel":"fight"})`);
  return out;
}

// I3: consecutive attempts of one goal (list: latest first) whose gaps hold only short other work: GROUP_GAP s at most
// between one's end and the next one's start, other attempts in the gap together GROUP_OTHER s at most. Groups of 2+.
const GROUP_GAP = 600, GROUP_OTHER = 300;
function goalGroups(ctx, list) {
  if (list.length < 2) return [];
  const asc = [...list].sort((a, b) => a.play1 - b.play1), all = [...ctx.store.runs()];
  const s0 = (u) => u.play0 || u.play1 - u.secs;
  const out = []; let cur = [asc[0]], between = new Set(), other = 0;
  const flush = () => {
    if (cur.length < 2) return;
    const values = cur.map(measuredGot);
    out.push({ runs: cur, between: [...between], got: values.includes(null) ? null : values.reduce((a, n) => a + n, 0) });
  };
  for (let i = 1; i < asc.length; i++) {
    const a = cur.at(-1), b = asc[i], gap = s0(b) - a.play1;
    const mid = all.filter((u) => u.key !== a.key && u.sess === a.sess && s0(u) >= a.play1 - 1 && u.play1 <= s0(b) + 1);
    const t = mid.reduce((x, u) => x + (u.secs || 0), 0);
    // 검수 1-5: only an attempt cut before it was done (not completed: replaced, blocked …) goes on in the next one; work
    // that was finished and then done again is two pieces of work (81 of 111 grouped otherwise)
    if (a.outcome !== 'completed' && b.sess === a.sess && gap <= GROUP_GAP && other + t <= GROUP_OTHER) { cur.push(b); mid.forEach((u) => between.add(u.key)); other += t; }
    else { flush(); cur = [b]; between = new Set(); other = 0; }
  }
  flush();
  return out.reverse();
}

// I8 (2026-11-12): events and the spatial memory (memory.json). The index knew places only as coordinates on events; the
// character's remembered stations were read by the near query alone. Now a placing attempt names where the thing it
// placed is remembered (the same thing at its place: an exact link). 검수 1-3 (HEAD decision): memory.json is the memory
// as it is now, so it is not put on past events (a base set 25 minutes later was shown around an earlier down) — no
// "around" on downs or fights. (travel-memory.json is not read: its areas are numbers without names.)
const PLACE_NEAR = 24;

function placedNote(ctx, u) {
  if (!String(u.key || '').startsWith('place:') || !ctx.game) return '';
  const k = ctx.game.byName.get(u.item); if (!k) return '';
  const id = +k.slice(2), end = ctx.store.row(u.ev), pl = end && ctx.store.place(end);
  if (!pl) return '';
  const at = pl.tile || cellCenter(...pl.cell);
  // (B7a: no remembered point — memory.json missing or empty — is the old "no memory.json": nothing to name)
  const points = ctx._memPts ??= ctx.store.memPoints()
    .filter(p => Number.isFinite(p.x)).map(({ id, x, y, kind }) => ({ id, x, y, kind }));
  if (!points.length) return '';
  const c = points.filter((p) => p.id === id && p.kind !== 'ore').map((p) => ({ p, d: Math.hypot(p.x - at[0], p.y - at[1]) })).filter((x) => x.d <= PLACE_NEAR).sort((a, b) => a.d - b.d)[0];
  return c ? ` · 놓은 자리(기억한 ${shortName(ctx, k)}) 타일 ${c.p.x},${c.p.y}` : '';
}

// ---------------------------------------------------------------- the spatial memory (B1a, 2026-11-15)
// 설계 5-1 L1~L4, L6, L7·L8 (the index side): what memory.json, travel-memory.json and avoid-zones.json hold, read when a
// query needs it. It is the memory as it is now (검수 1-3), never put on past events. Coordinates are game tiles
// (memory.json's seen / visited are 4x4-tile cells, AIMemory.CellSize; the travel exits' g:x,y is the gate tile,
// AITravel.Cell = the tile). Times are the files' unix seconds read as play time (playAt).
//
// B1 sections (검수 review-B1 상-1, 2026-11-15): what B1 adds to a result is never mixed into the old lines. It comes
// after all of them, at the very end of the query's result, as sections — a header line "[<family> · <what>]" and one
// entry per line "- …", the most useful first (nearest / latest); what is left out is counted in the header. Families:
// 지금 기억 (the spatial memory), 내 말 (its own words that named a thing), 계획 (the decisions' plan text), and B4's
// 들은 말 (the world talk it only heard) and 채팅창 알림 (the game's / the mod's lines in the chat window) — memall
// 2026-11-15: the heard lines follow the same rule (heardSection, heardWindow). The old result is then the result up to
// the first such header, byte for byte; the front end's cap can count entries per section.

const CHEST_SHOW = 8, EXIT_SHOW = 6, FIND_EXITS = 10, POINT_SHOW = 3;
// The outcomes of a taken exit (AITravel Halt texts and exit outcomes) that are kept, in two kinds:
// - 막힌 길 (the way chosen while exploring did not go through): the outcomes C# ExpBlocked.Outcomes (AIExpCore.cs) counts
//   as blocked, but the dead end (the second kind below) — "고른 출구가 사라짐" (AITravel: the exit not seen in the analysis
//   any more, 검수 하-2), "고른 쪽 끝에 이어지는 통로 없음" / "고른 쪽 끝에서 통로가 여럿" (the side chosen seen whole: no
//   corridor / more than one on; 막힘 말 나누기 3ce85b54·13f4100d, 2026-11-15~16), "이동 실패로 멈춤" (the path finding
//   failed — an enemy in the way may also do it), "이미 지나온 통로로 되돌아오는 순환" (AITravelRules.LoopHalt: the
//   corridor loops back, no new end) — and the words records written before 2026-11-16 keep: "고른 출구가 막힘", "고른 쪽
//   끝이 막힘".
// - 막다른 길: "막다른 길(통로 끝 또는 막힘)", a corridor that ends. 검수 중-2: most of them are the short corridors between
//   the chests and stations of the base, and "막혔다던 곳" means the first kind; so they are listed apart, after it, and
//   those within BASE_DEAD tiles of the core or a base are only counted.
// Not kept: "공간 N로 이어짐" (went on), "갈래에서 멈춤" / "통로를 확인하지 못해 멈춤" / "앞이 보이지 않아 멈춤" (stopped to
// ask, not blocked), "지도가 바뀌어 고른 출구를 다시 못 찾음" (AITravelRules.RelostHalt: the analysis changed, no wall was
// read — not blocked, a63d0e62), "결과 전에 …" / "결과 확인 전에 …" (no result).
export const BLOCKED_RE = /고른 출구가 막힘|고른 쪽 끝이 막힘|고른 쪽 끝에 이어지는 통로 없음|고른 쪽 끝에서 통로가 여럿|고른 출구가 사라짐|이동 실패|이미 지나온 통로로 되돌아오는 순환/, DEAD_RE = /막다른/;

const maxOf = (a, f) => { let m = 0; for (const x of a) { const v = f(x); if (v > m) m = v; } return m; };   // 검수 하-1: no spread (a pool of 130k tiles)
// B7a (design-v3 3.1): the lists come from the store (store.spatial(): FileStore from the files, DbStore from the
// database); what both share stays here — the unnamed-thing filter, the bodies of water, the blocked / dead split and the
// dead ends by the core and the bases (store.base()) — and the result is kept per decision (ctx._sp).
export function spatial(ctx) {
  if (ctx._sp !== undefined) return ctx._sp;
  const sp = ctx.store.spatial();
  // a remembered thing without a Korean / English name (the boss statues) is not shown, as the near stations line does
  const named = (p) => { const nd = ctx.game?.nodes[p.key]; return !(nd && !nd.ko && !nd.en); };
  const stations = sp.stations.filter(named), { ores, chests, farm, water, exits, avoid } = sp;
  // 희귀 자연 채집물: every remembered find (named or not: FIND_NAMES), whether the memory keeps their places, no-damage hits
  const finds = sp.finds || [];
  ctx._findsKept = !!sp.findsKept; ctx._noDamage = sp.noDamage || [];
  // water tiles touching (8 ways) make one body of water (물가), seen when its tile seen last was
  const wAt = new Map(water.map((w, i) => [`${w.x},${w.y}`, i])), wOf = new Array(water.length).fill(-1), pools = [];
  for (let i = 0; i < water.length; i++) {
    if (wOf[i] >= 0) continue;
    const pool = { tiles: [] }, q = [i]; wOf[i] = pools.length;
    while (q.length) { const j = q.pop(), w = water[j]; pool.tiles.push(w); for (let dx = -1; dx <= 1; dx++) for (let dy = -1; dy <= 1; dy++) { const k = wAt.get(`${w.x + dx},${w.y + dy}`); if (k != null && wOf[k] < 0) { wOf[k] = pools.length; q.push(k); } } }
    pool.seen = maxOf(pool.tiles, (w) => w.t); pools.push(pool);
  }
  const blocked = exits.filter((e) => BLOCKED_RE.test(e.outcome)), dead = exits.filter((e) => !BLOCKED_RE.test(e.outcome) && DEAD_RE.test(e.outcome));
  // the core and the bases (bases.json main and outposts, else this member's own base): where dead ends are only counted
  const homes = [[0, 0]], { world: B, own } = ctx.store.base();
  if (B) for (const b of [B.main, ...(B.outposts || [])]) { if (b && Number.isFinite(+b.x) && Number.isFinite(+b.y)) homes.push([+b.x, +b.y]); }
  else if (own) homes.push([+own[0], +own[1]]);
  for (const e of dead) e.home = homes.some((h) => dist(h, e.x, e.y) <= BASE_DEAD);
  const any = stations.length || ores.length || chests.length || farm.length || water.length || exits.length || avoid.length || sp.seen.size || finds.length;
  return (ctx._sp = any ? { stations, ores, chests, farm, water, pools, seen: sp.seen, blocked, dead, avoid, finds } : null);
}
// 희귀 자연 채집물 (design 3.3): a find kind's places remembered now — null when the memory cannot say (not a find kind, the
// spatial links off, or a memory file that does not keep their places: an older mod's), else the count (0: none now)
function findPlaces(ctx, k) {
  if (!LINKS.spatial || !/^o:\d+$/.test(k) || !RARE_FIND_IDS.has(+k.slice(2))) return null;
  const S = spatial(ctx);
  if (!ctx._findsKept) return null;
  return S ? S.finds.filter((p) => p.key === k).length : 0;
}
// a find's name: the game's (as memName), else the look of the two the graph leaves unnamed (FIND_NAMES)
const findName = (ctx, k) => (ctx.game?.nodes[k]?.ko || ctx.game?.nodes[k]?.en ? memName(ctx, k) : FIND_NAMES[k] || memName(ctx, k));
const findShort = (ctx, k) => ctx.game?.nodes[k]?.ko || FIND_NAMES[k] || memName(ctx, k);
// what the character itself met there: hit without damage (AIMemory.NoDamageAt; the entity's tile in or by the footprint)
function findHit(ctx, p) {
  const nd = (ctx._noDamage || []).filter((n) => n.id === p.id && n.x >= p.x - 1 && n.x <= p.x + p.w && n.y >= p.y - 1 && n.y <= p.y + p.h);
  return nd.length ? `, ${unixAgo(ctx, Math.max(...nd.map((n) => n.t)))} 쳐도 체력이 줄지 않았음` : '';
}
const findSize = (p) => (p.w * p.h > 1 ? `, ${p.w}x${p.h}` : '');
// 첫채집: a find the host keeps to break himself — the AI leaves it (a fact of the rule, not a way of saying it)
const findTell = (p) => (TELL_ONLY_FIND_IDS.has(p.id) ? ', 호스트가 직접 캘 것(스스로 캐지 않음)' : '');
// where "nearest" is measured from when the query names no place (find, about): here, else the main base, else the core
function fromPoint(ctx) {
  if (ctx.tile) return { xy: ctx.tile, name: '지금 위치' };
  const b = placePoint(ctx, 'base');
  return b.err ? { xy: [0, 0], name: '코어' } : { xy: b.xy, name: b.name.replace(/ 타일 .*$/, '') };
}
// near: spatial sections for rad around xy. Live base chests from ctx.stock work even when personal spatial memory S is empty.
function spatialNear(ctx, xy, rad, sel = null) {
  if (!LINKS.spatial) return [];
  const S = spatial(ctx);
  const liveBase = liveBaseChests(ctx);
  if (!S && liveBase === null) return [];
  const inR = (p) => dist(xy, p.x, p.y) <= rad, out = [], on = (k) => !sel || sel.has(k);
  if (S && on('ore')) {
    const last = new Map();
    for (const o of S.ores) if (inR(o)) { const v = last.get(o.key) || { n: 0, t: 0 }; v.n++; if (o.seen > v.t) v.t = o.seen; last.set(o.key, v); }
    out.push(...sec(`지금 기억 · 광석을 마지막으로 본 때 ${last.size}종`, [...last].map(([k, v]) => `${shortName(ctx, k)} ${v.t > 0 ? unixAgo(ctx, v.t) : '때 모름'}(둘레 ${v.n}곳)`)));
  }
  if (S && on('find')) {
    const fs = S.finds.filter(inR).sort(byDist(xy));
    out.push(...sec(`지금 기억 · 희귀 채집물 ${fs.length}곳(가까운 순)`, fs.map((p) => `${findShort(ctx, p.key)} ${p.key} tile:${p.x},${p.y}(거리 ${Math.round(dist(xy, p.x, p.y))}${findSize(p)}, 마지막으로 본 때 ${unixAgo(ctx, p.seen)}${findHit(ctx, p)}${findTell(p)})`)));
  }
  if (on('chest')) {
    if (liveBase !== null) {
      const outside = S ? S.chests.filter((c) => inR(c) && !isBaseChest(ctx, c)).sort(byDist(xy)) : [];
      const baseInR = liveBase.filter(inR).sort(byDist(xy));
      const outposts = outpostIdsOf(liveBase);
      if (sel) {
        const cap = newChestCap();
        if (outside.length) out.push(...chestSection(ctx, outside, xy, cap, true));
        if (baseInR.length) {
          if (ctx.baseChestRecallMode === 'narrow') out.push(liveBaseCountNote(baseInR, outposts));
          else out.push(...liveBaseChestSection(ctx, baseInR, xy, cap, '지금 기억 · 기지 상자', outposts));
        }
      } else {
        if (outside.length) out.push(...sec(`지금 기억 · 상자 ${outside.length}개(가까운 순${more(outside.length, CHEST_SHOW, '더 작은 radius, 또는 물건으로 {"q":"find","text":"물건 이름"}')})`, outside.slice(0, CHEST_SHOW).map((c) => chestLine(ctx, c, xy))));
        if (baseInR.length) out.push(liveBaseCountNote(baseInR, outposts));
      }
    } else if (S) {
      const ch = S.chests.filter(inR).sort(byDist(xy));
      if (sel) out.push(...chestSection(ctx, ch, xy));
      else {
        const outside = ch.filter((c) => !isBaseChest(ctx, c)), baseCount = ch.length - outside.length;
        if (outside.length) out.push(...sec(`지금 기억 · 상자 ${outside.length}개(가까운 순${more(outside.length, CHEST_SHOW, '더 작은 radius, 또는 물건으로 {"q":"find","text":"물건 이름"}')})`, outside.slice(0, CHEST_SHOW).map((c) => chestLine(ctx, c, xy))));
        if (baseCount > 0) out.push(baseChestCountNote(baseCount));
      }
    }
  }
  if (!S) return out;
  const f = on('farm') ? S.farm.filter(inR) : [];
  if (f.length) out.push(...farmSection(ctx, f, xy));
  const pools = on('water') ? S.pools.filter((p) => p.tiles.some(inR)) : [];
  if (pools.length) out.push(...waterSection(ctx, xy, pools, S.water.filter(inR).length));
  if (on('blocked') || on('dead_end')) {
    const blocked = on('blocked') ? S.blocked.filter(inR).sort(byDist(xy)) : [];
    const dead = on('dead_end') ? S.dead.filter(inR).sort(byDist(xy)) : [];
    out.push(...exitSections(blocked, dead, xy, '가까운 순', EXIT_SHOW, '더 작은 radius', rad <= BASE_DEAD));
  }
  if (on('avoid')) {
    const zs = S.avoid.filter((z) => dist(xy, z.x, z.y) <= rad + z.r).sort(byDist(xy));
    out.push(...avoidSection(ctx, zs, xy));
  }
  if (on('visited') && S.seen.size) {
    const key = `${Math.floor(xy[0])},${Math.floor(xy[1])}`;
    const here = S.seen.has(key) ? '본 적 있음' : '본 적 없음';
    const inCells = (set) => {
      let n = 0;
      for (const k of set) {
        const comma = k.indexOf(',');
        const cx = Number(k.slice(0, comma)), cy = Number(k.slice(comma + 1));
        if (dist(xy, cx, cy) <= rad) n++;
      }
      return n;
    };
    out.push(...sec('지금 기억 · 가 본 적(타일 기준, 때는 남지 않음)', [`이 자리 ${here} · 둘레 칸 가운데 본 ${inCells(S.seen)}`]));
  }
  return out;
}

// about o:<thing>: remembered places and live base chest holdings (works even when personal spatial memory S is empty).
function spatialAbout(ctx, k) {
  if (!LINKS.spatial || !/^o:\d+$/.test(k)) return [];
  const S = spatial(ctx);
  const liveBase = liveBaseChests(ctx);
  if (!S && liveBase === null) return [];
  const fp = fromPoint(ctx), xy = fp.xy;
  const isFind = !!S?.finds.some((p) => p.key === k);
  const nm = `${k} ${isFind ? findShort(ctx, k) : shortName(ctx, k)}`;
  const out = [];
  if (S) {
    const at = [...S.stations, ...S.ores, ...S.finds].filter((p) => p.key === k).sort(byDist(xy));
    const csAll = S.chests.filter((c) => c.key === k).sort(byDist(xy));
    const cs = csAll.filter((c) => !isBaseChest(ctx, c)), csBase = csAll.length - cs.length;
    const insideAll = S.chests.map((c) => ({ c, n: c.items.filter((x) => x.key === k).reduce((a, x) => a + x.n, 0) })).filter((x) => x.n > 0).sort((a, b) => byDist(xy)(a.c, b.c));
    const inside = insideAll.filter((x) => !isBaseChest(ctx, x.c)), insideBase = insideAll.length - inside.length;
    out.push(
      ...sec(`지금 기억 · ${nm} 기억한 자리 ${at.length}곳(${fp.name}에서 가까운 순${more(at.length, POINT_SHOW, `{"q":"near","place":"tile:x,y"}`)})`, at.slice(0, POINT_SHOW).map((p) => (p.kind === 'find' ? `tile:${p.x},${p.y}(거리 ${Math.round(dist(xy, p.x, p.y))}${findSize(p)}, 처음 본 때 ${unixAgo(ctx, p.first)}, 마지막으로 본 때 ${unixAgo(ctx, p.seen)}${findHit(ctx, p)}${findTell(p)})` : `tile:${p.x},${p.y}(거리 ${Math.round(dist(xy, p.x, p.y))}, 마지막으로 본 때 ${unixAgo(ctx, p.seen)})`))),
      ...sec(`지금 기억 · ${nm} 기억한 이 상자 ${cs.length}개(${fp.name}에서 가까운 순${more(cs.length, CHEST_SHOW, `{"q":"near","place":"tile:x,y"}`)})`, cs.slice(0, CHEST_SHOW).map((c) => chestLine(ctx, c, xy))),
      ...(liveBase === null && csBase > 0 ? [baseChestCountNote(csBase)] : []),
      ...sec(`지금 기억 · ${nm} — 이것이 든 상자 ${inside.length}곳(합 ${inside.reduce((a, x) => a + x.n, 0)}개, 안을 본 때의 내용, ${fp.name}에서 가까운 순)`, inside.map(({ c, n }) => `tile:${c.x},${c.y} ${shortName(ctx, c.key)}에 ${n}개(거리 ${Math.round(dist(xy, c.x, c.y))}, 안을 본 때 ${unixAgo(ctx, c.opened)})`)),
      ...(liveBase === null && insideBase > 0 ? [BASE_CHEST_INSIDE_NOTE] : []),
    );
  }
  if (liveBase !== null) {
    const cap = newChestCap();
    const outposts = outpostIdsOf(liveBase);
    const baseOwn = liveBase.filter((c) => baseObjKey(ctx, c.id) === k).sort(byDist(xy));
    if (baseOwn.length) {
      if (ctx.baseChestRecallMode === 'narrow') out.push(liveBaseCountNote(baseOwn, outposts));
      else out.push(...liveBaseChestSection(ctx, baseOwn, xy, cap, `지금 기억 · ${nm} 기지 상자`, outposts));
    }
    const baseHold = [];
    for (const c of liveBase) {
      if (c.opened !== true || !c.items) continue;
      let total = 0;
      for (const [itemId, n] of Object.entries(c.items)) {
        if (n > 0 && baseObjKey(ctx, itemId) === k) total += n;
      }
      if (total > 0) baseHold.push({ c, n: total });
    }
    if (baseHold.length) {
      const { acc, nw, ordered } = partitionLiveBase(baseHold, xy, (x) => x.c);
      const accSum = acc.reduce((a, x) => a + x.n, 0);
      const nwSum = nw.reduce((a, x) => a + x.n, 0);
      const summary = `[기지 상자 보유 ${shortName(ctx, k)} — 접근 가능 ${acc.length}곳 합 ${accSum}개${nw.length ? `, 가는 길 없음 ${nw.length}곳 합 ${nwSum}개` : ''} — 상세는 {"q":"about","target":"${k}"}]`;
      if (ctx.baseChestRecallMode === 'narrow') {
        out.push(summary);
      } else {
        const rows = collectCappedRows(ordered, cap, ({ c, n }) => {
          const place = basePlaceLabel(c.base);
          const roleTag = c.role?.tag ? `${c.role.tag} ` : '';
          const idText = c.key || `chest:${c.id || 'InventoryChest'}@${c.x},${c.y}`;
          return `${place} ${roleTag}${idText}에 ${n}개(거리 ${Math.round(dist(xy, c.x, c.y))}, ${baseChestFreshness(ctx, c)}${c.noway ? ', 가는 길 없음' : ''})`;
        });
        if (!rows.length) {
          out.push(summary);
        } else {
          const head = `지금 기억 · ${nm} — 기지 상자 보유 ${ordered.length}곳(접근 가능 ${acc.length}곳 합 ${accSum}개${nw.length ? `, 가는 길 없음 ${nw.length}곳 합 ${nwSum}개` : ''}, ${fp.name}에서 가까운 순)`;
          out.push(...sec(head, rows));
        }
      }
    }
  }
  return out;
}

// find: what of the spatial memory the words name — a remembered thing or what was in a chest by its name, water,
// fields, blocked ways, avoided places by a word (or by an exit outcome / an avoid reason containing the words)
const MEM_WORDS = {
  water: ['물', '물가', '웅덩이', '호수', '연못', '수원', 'water'],
  farm: ['밭', '텃밭', '농장', '농사', '경작', 'farm'],
  blocked: ['막힘', '막힌', '막혔', '막혀', '막히', '막다른', '막다', 'blocked', 'deadend'],
  avoid: ['피할', '피해야', '피하', '회피', '위험한곳', '위험지역', 'avoid'],
};
const JOSA_ONLY = new RegExp(`^(?:${JOSA})*$`);
// the whole words (spaces taken out) or one of them: "물 어디" is water, "물건" is not
const memWord1 = (ts, kind) => MEM_WORDS[kind].some((w) => ts === w || (ts.startsWith(w) && JOSA_ONLY.test(ts.slice(w.length))) || (w.length >= 2 && ts.includes(w)));
const memWord = (t, kind) => memWord1(squash(t), kind) || String(t).toLowerCase().split(/\s+/).filter(Boolean).some((x) => memWord1(x, kind));
// review-B1 반영 확인 2 (memall): the names a sentence holds, the most complete first. talkNames finds "버섯" in "버섯 모자
// 어디"; but its next word "모자" goes on a longer name — "버섯인간 모자": every word of the sentence's run is the start of
// (or starts with) the name's word in turn. Such a run of 2–4 words names that thing, and a name found inside the run with
// fewer words is dropped ("구리 주괴 상자 어디": no name of 3 words fits, 구리 주괴 stays).
const nameWords = new WeakMap();   // game -> [[key, [words]]] of the Korean names of 2–4 words
export function sentenceNames(game, t, found) {
  const out = new Set(found);
  if (!game?.nodes) return out;
  let list = nameWords.get(game);
  if (!list) { list = []; for (const [k, n] of Object.entries(game.nodes)) { const w = lc(n?.ko || '').split(/\s+/).filter(Boolean); if (k.startsWith('o:') && w.length >= 2 && w.length <= 4) list.push([k, w]); } nameWords.set(game, list); }
  const tok = lc(t).split(/\s+/).filter(Boolean), fit = (a, b) => a.startsWith(b) || b.startsWith(a);
  const runs = [];
  for (const [k, w] of list) for (let i = 0; i + w.length <= tok.length; i++) if (w.every((x, j) => fit(tok[i + j], x))) runs.push({ k, i, n: w.length });
  if (!runs.length) return out;
  const wordsAt = (k) => { const w = lc(game.nodes[k]?.ko || '').split(/\s+/).filter(Boolean); for (let i = 0; w.length && i + w.length <= tok.length; i++) if (w.every((x, j) => fit(tok[i + j], x))) return { i, n: w.length }; return null; };
  for (const k of found) { const at = wordsAt(k); if (at && runs.some((r) => r.k !== k && r.n > at.n && r.i <= at.i && at.i + at.n <= r.i + r.n)) out.delete(k); }
  const most = Math.max(...runs.map((r) => r.n));
  for (const r of runs) if (r.n === most) out.add(r.k);
  return out;
}
function spatialFind(ctx, t, inc) {
  if (!LINKS.spatial) return [];
  const S = spatial(ctx);
  const liveBase = liveBaseChests(ctx);
  if (!S && liveBase === null) return findKnown(ctx, t, inc);
  const fp = fromPoint(ctx), xy = fp.xy, out = [];
  const said = sentenceNames(ctx.game, t, talkNames(ctx.game, t));
  const nameHit = (k) => { if (said.has(k)) return true; const n = ctx.game?.nodes[k]; return [shortName(ctx, k), FIND_NAMES[k], ...(n ? [n.name, n.ko, n.en] : [])].some((x) => x && inc(x)); };
  let chestObjectHit = false;
  if (S) {
    const groups = new Map();
    for (const p of [...S.stations, ...S.ores, ...S.chests, ...S.finds]) if (nameHit(p.key)) { if (!groups.has(p.key)) groups.set(p.key, []); groups.get(p.key).push(p); }
    let baseChestTotal = 0;
    for (const [k, ps] of groups) {
      ps.sort(byDist(xy));
      const chest = ps[0].kind === 'chest';
      if (chest) {
        chestObjectHit = true;
        const outside = ps.filter((p) => !isBaseChest(ctx, p)), baseCount = ps.length - outside.length;
        if (outside.length) {
          const last = maxOf(outside, (p) => p.seen);
          out.push(...sec(`지금 기억 · 기억한 ${memName(ctx, k)} ${k} ${outside.length}곳(${fp.name}에서 가까운 순${more(outside.length, CHEST_SHOW, `{"q":"near","place":"tile:x,y"}`)}) · 마지막으로 본 때 ${unixAgo(ctx, last)}`,
            outside.slice(0, CHEST_SHOW).map((p) => chestLine(ctx, p, xy))));
        }
        baseChestTotal += baseCount;
        continue;
      }
      const last = maxOf(ps, (p) => p.seen);
      out.push(...sec(`지금 기억 · 기억한 ${ps[0].kind === 'find' ? findName(ctx, k) : memName(ctx, k)} ${k} ${ps.length}곳(${fp.name}에서 가까운 순${more(ps.length, POINT_SHOW, `{"q":"near","place":"tile:x,y"}`)}) · 마지막으로 본 때 ${unixAgo(ctx, last)}`,
        ps.slice(0, POINT_SHOW).map((p) => `tile:${p.x},${p.y}(거리 ${Math.round(dist(xy, p.x, p.y))}${p.kind === 'find' ? findTell(p) : ''})`)));
    }
    if (liveBase === null && baseChestTotal > 0) out.push(baseChestCountNote(baseChestTotal));
    const insideAll = S.chests.map((c) => ({ c, it: c.items.filter((x) => nameHit(x.key)) })).filter((x) => x.it.length).sort((a, b) => byDist(xy)(a.c, b.c));
    const inside = insideAll.filter((x) => !isBaseChest(ctx, x.c)), insideBase = insideAll.length - inside.length;
    out.push(...sec(`지금 기억 · 상자 안 ${inside.length}곳(안을 본 때의 내용, ${fp.name}에서 가까운 순${more(inside.length, CHEST_SHOW)})`, inside.slice(0, CHEST_SHOW).map(({ c, it }) => `tile:${c.x},${c.y} ${shortName(ctx, c.key)}에 ${it.map((x) => `${shortName(ctx, x.key)} ${x.key}×${x.n}`).join(', ')}(거리 ${Math.round(dist(xy, c.x, c.y))}, 안을 본 때 ${unixAgo(ctx, c.opened)})`)));
    if (liveBase === null && insideBase > 0) out.push(BASE_CHEST_INSIDE_NOTE);
  }
  if (liveBase !== null) {
    const cap = newChestCap();
    const outposts = outpostIdsOf(liveBase);
    const baseChestKindHit = chestObjectHit || liveBase.some((c) => { const k = baseObjKey(ctx, c.id); return k && nameHit(k); });
    if (baseChestKindHit && liveBase.length) out.push(liveBaseCountNote(liveBase, outposts));

    // Item search inside live base chests via objKey -> nameHit (and direct ObjectID match).
    const baseHits = [];
    for (const c of liveBase) {
      if (c.opened !== true || !c.items) continue;
      const it = [];
      for (const [itemId, n] of Object.entries(c.items)) {
        if (!(n > 0)) continue;
        const k = baseObjKey(ctx, itemId);
        if ((k && nameHit(k)) || inc(itemId)) it.push([itemId, n]);
      }
      if (it.length) baseHits.push({ c, it });
    }
    if (baseHits.length) {
      const { acc, nw, ordered } = partitionLiveBase(baseHits, xy, (x) => x.c);
      const summary = `[기지 상자 안 일치 ${ordered.length}곳(접근 가능 ${acc.length}곳${nw.length ? `, 가는 길 없음 ${nw.length}곳` : ''}) — 상세는 {"q":"find","text":${JSON.stringify(t)}}]`;
      if (ctx.baseChestRecallMode === 'narrow') {
        out.push(summary);
      } else {
        const rows = collectCappedRows(ordered, cap, ({ c, it }) => liveBaseChestLine(ctx, c, xy, it));
        if (!rows.length) {
          out.push(summary);
        } else {
          out.push(...sec(`지금 기억 · 기지 상자 안 ${ordered.length}곳(접근 가능 ${acc.length}곳${nw.length ? `, 가는 길 없음 ${nw.length}곳` : ''}, ${fp.name}에서 가까운 순)`, rows));
        }
      }
    }

    // Exact canonical role-word match against live base chests' actual role.tag words.
    const roleMatch = matchCanonicalRoleQuery(t, liveBase);
    if (roleMatch) {
      const matchedChests = liveBase.filter((c) => chestRoleTokens(c).includes(roleMatch.token)).sort(byDist(xy));
      if (matchedChests.length) {
        if (ctx.baseChestRecallMode === 'narrow') {
          out.push(liveBaseCountNote(matchedChests, outposts));
        } else {
          out.push(...liveBaseChestSection(ctx, matchedChests, xy, cap, `지금 기억 · 기지 상자 [${roleMatch.display}]`, outposts));
        }
      }
    }
  }
  if (S) {
    if (S.water.length && memWord(t, 'water')) out.push(...waterSection(ctx, xy, S.pools, S.water.length, `${fp.name}에서 `));
    if (S.farm.length && memWord(t, 'farm')) out.push(...farmSection(ctx, S.farm, xy));
    const word = memWord(t, 'blocked'), latest = (a, b) => b.seq - a.seq;
    const bl = (word ? [...S.blocked] : S.blocked.filter((e) => inc(e.outcome))).sort(latest), de = (word ? [...S.dead] : S.dead.filter((e) => inc(e.outcome))).sort(latest);
    if (bl.length || de.length) out.push(...exitSections(bl, de, xy, `최근에 겪은 것부터, 거리는 ${fp.name}에서`, FIND_EXITS, '{"q":"near","place":"tile:x,y"}로 그 둘레'));
    const zs = (memWord(t, 'avoid') ? [...S.avoid] : S.avoid.filter((z) => inc(z.why))).sort(byDist(xy));
    out.push(...avoidSection(ctx, zs, xy));
  }
  out.push(...findKnown(ctx, t, inc, nameHit));
  return out;
}
// 희귀 자연 채집물 (design 3.3 find; the gap the 11-23 giant mushroom study found: find never said "seen"): the find kinds
// the words name that this character saw or held (known.json), apart from their places — every one (no cap: the words name
// a few). 검수 중요-2 (HEAD): for any memory file — a giant mushroom seen before the places were kept is said too; a memory
// whose known.json has no find kind the words name gives no section (as before).
function findKnown(ctx, t, inc, nameHit) {
  if (!nameHit) {
    const said = sentenceNames(ctx.game, t, talkNames(ctx.game, t));
    nameHit = (k) => { if (said.has(k)) return true; const n = ctx.game?.nodes[k]; return [shortName(ctx, k), FIND_NAMES[k], ...(n ? [n.name, n.ko, n.en] : [])].some((x) => x && inc(x)); };
  }
  const lines = [];
  for (const id of [...RARE_FIND_IDS].sort((a, b) => a - b)) {
    const k = `o:${id}`, base = nameHit(k) ? knownBase(ctx, k) : '';
    if (base) lines.push(`${k} ${findShort(ctx, k)}: ${base}`);
  }
  return sec(`지금 기억 · 본 적 있는 것 ${lines.length}(자리와 별개, 직접 본 적·가방에 든 적)`, lines);
}

function placePoint(ctx, place) {
  const p = String(place ?? 'here').trim();
  if (p === 'here') return ctx.tile ? { xy: ctx.tile, name: `지금 위치 타일 ${ctx.tile.join(',')}` } : { err: '지금 위치를 모름(보고에 me.tile 없음)' };
  if (p === 'core') return { xy: [0, 0], name: '코어' };
  if (p === 'base') {
    // the world's main base (bases.json: main null = the core); a world without that file yet: this member's own record as before
    const { world, own: b } = ctx.store.base();
    if (world) { const m = world.main; return m && Number.isInteger(m.x) && Number.isInteger(m.y) ? { xy: [m.x, m.y], name: `본 기지 타일 ${m.x},${m.y}` } : { xy: [0, 0], name: '본 기지(코어) 타일 0,0' }; }
    return b ? { xy: [b[0], b[1]], name: `기지 타일 ${b[0]},${b[1]}` } : { err: '기지가 정해지지 않음' };
  }
  const m = p.match(/^tile:(-?\d+),(-?\d+)$/);
  if (m) return { xy: [+m[1], +m[2]], name: `타일 ${m[1]},${m[2]}` };
  // near-선택조회 (review 고칠 점 3): a tile with decimals — the [지금 상황] 마지막 쓰러짐 line's (-61.7,10.6) — rounded
  // (before, an error; a whole tile is read above as it always was)
  const md = p.match(/^tile:(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)$/);
  if (md) { const x = Math.round(+md[1]) || 0, y = Math.round(+md[2]) || 0; return { xy: [x, y], name: `타일 ${x},${y}` }; }
  if (/^(area:|b:)/.test(p) || BIOME_KO[p]) { const t = resolveTarget(ctx, p); return t.keys.length ? { area: t.keys[0].slice(5), name: areaName(t.keys[0].slice(5)) } : { err: t.err }; }
  return { err: `place는 here·base·core·tile:x,y(타일 좌표)·area:이름 가운데 하나` };
}

const FARM_FOLD_SKIP_ACTS = new Set(['store', 'take', 'maintain.repair', 'maintain.reinforce', 'maintain.upgrade', 'maintain.salvage']);

// Only the goal ends already inside this near result are candidates. Item or plan overlap keeps
// a line in play, without asserting that the tasks belonged to the same order.
function farmFold(ctx, evs, key) {
  const priority = new Set(), counted = new Set(), items = new Set(), plans = new Set();
  if (key.includes(':')) items.add(key.slice(5));
  const candidates = [];
  let harvest = false;
  for (const r of evs) {
    if (r.kind !== 'goal_end') continue;
    const u = ctx.store.run(r.run);
    if (!u || typeof u.key !== 'string' || u.key !== r.key || u.ev !== r.id) continue;
    const [verb, item] = u.key.split(':');
    if (!Object.hasOwn(GOAL_VERBS, verb)) continue;
    const ids = [item, u.item, ...(u.acts || []).filter((a) => !FARM_FOLD_SKIP_ACTS.has(a.act)).map((a) => a.item)].filter(Boolean);
    const plan = u.sess && /^llm:[^#\s]+#\d+$/.test(u.srcRaw) ? u.sess + '|' + u.srcRaw : '';
    if (verb === 'farm') {
      priority.add(r);
      if (u.acts?.some((a) => a.act === 'farm.harvest')) harvest = true;
      for (const id of ids) items.add(id);
      if (plan) plans.add(plan);
    } else if (plan && ids.length) candidates.push({ r, ids, plan });
  }
  if (!harvest || !items.size || !plans.size) return null;
  for (const { r, ids, plan } of candidates) {
    if (!plans.has(plan) && !ids.some((id) => items.has(id))) counted.add(r);
  }
  return counted.size ? { priority, counted } : null;
}

function qNear(ctx, q, opts) {
  const { nearFarmKey } = opts;
  const pt = placePoint(ctx, q.place);
  if (pt.err) return { text: pt.err, hits: 0, err: 'place' };
  const rad = q.radius != null && Number.isFinite(+q.radius) && +q.radius >= 0 ? +q.radius : 32;
  const inside = [];
  for (const r of ctx.store.rows()) {
    if (opts.followKinds && !opts.followKinds.has(r.kind)) continue;
    // a line of talk or a host instruction (chat / order) counts only with the place recorded on it (2026-11-11 기억 연결:
    // the mod writes it from then on); older ones have none and stay out, as before (no place guessed from the other
    // events of their run). The upper LLM's own decisions (plan_result) are not listed by place.
    // (review-M2 M-1: a zone set / cleared with a tile is listed where the zone is — the cleared ones are in no memory file)
    if (!['down', 'fight', 'boss_seen', 'boss_kill', 'base_set', 'area_enter', 'goal_end', 'eat'].includes(r.kind) && !((r.kind === 'chat' || r.kind === 'order') && r.cell) && !(LINKS.heard && (r.kind === 'avoid_set' || r.kind === 'avoid_clear') && r.tile)) continue;
    if (pt.area) { const a = ctx.store.area(r); if (a?.area === pt.area) inside.push(r); continue; }
    const pl = ctx.store.place(r);
    if (!pl) continue;
    const d = pl.tile ? Math.hypot(pl.tile[0] - pt.xy[0], pl.tile[1] - pt.xy[1]) : distToCell(pt.xy[0], pt.xy[1], pl.cell[0], pl.cell[1]);
    if (d <= rad) inside.push(r);
  }
  const extra = [];
  if (pt.xy) {
    const ores = new Map(), sts = [];
    for (const point of ctx.store.memPoints()) {
      const { kind, id, x, y } = point;
      if (point.fromPotMemory || kind === 'chest' || !(Math.hypot(x - pt.xy[0], y - pt.xy[1]) <= rad)) continue;
      if (kind === 'ore') {
        ores.set(id, (ores.get(id) || 0) + 1);
      } else {
        const key = 'o:' + id, node = ctx.game?.nodes[key];
        if (!node || node.ko || node.en) sts.push(memName(ctx, key) + ' 타일 ' + x + ',' + y);
      }
    }
    if (ores.size) extra.push(`기억한 광석: ${[...ores].map(([id, n]) => `${memName(ctx, `o:${id}`)} ${n}곳`).join(', ')}`);
    if (sts.length) extra.push(`기억한 제작대: ${sts.join(', ')}`);
  }
  // near show (2026-11-18 near-선택조회): sh null = no show, everything as before (byte for byte); else sel = the sections asked
  const sh = nearShow(q.show), sel = sh?.names || null;
  const b1 = pt.xy ? spatialNear(ctx, pt.xy, rad, sel && new Set(NEAR_SPATIAL.filter((k) => sel.has(k)))) : [];   // B1a: after all the old lines (검수 하-7: with or without memory.json)
  { const one = oneMeal(ctx, inside); inside.length = 0; inside.push(...one); }   // 먹은음식-기억: one line per meal
  const by = {}, est = {};
  for (const r of inside) { by[r.kind] = (by[r.kind] || 0) + 1; if (ctx.store.place(r)?.est || (pt.area && !r.area)) est[r.kind] = (est[r.kind] || 0) + 1; }
  // B4: heard lines said in the circle (the speaker's tile) or in the area (the cell's area by its own records)
  const heard = heardRows(ctx, (h) => (pt.area ? heardArea(ctx, h) === pt.area : !!h.tile && Math.hypot(h.tile[0] - pt.xy[0], h.tile[1] - pt.xy[1]) <= rad));
  let sum = `${pt.name}${pt.area ? '' : ` 둘레 ${rad}타일`}: ${Object.entries(by).map(([k, n]) => `${k} ${n}${est[k] ? `(장소 추정 ${est[k]})` : ''}`).join(', ') || `기록 없음(${sinceNote(ctx) ? `${sinceNote(ctx)} — ` : ''}겪지 않았다는 뜻이지 안전하다는 뜻은 아님)`}`;
  // show: the events of the kinds asked (events = all, the rules of now); a minor kind asked by name (fight, area) keeps
  // its latest WIDE_CAP as lines (review 고칠 점 6: never the KEEP_MAX 100 lines of fights), the rest counted as now —
  // outside the KEEP_MAX ranking (검수 1: with goal asked too, the goal ends filled the 100 and no fight line was left)
  let evs = inside, ext = extra, named = null, notes = [];
  if (sel) {
    const kinds = new Set([...sel].flatMap((k) => NEAR_EVENTS[k] || [])), all = sel.has('events');
    evs = inside.filter((r) => all || kinds.has(r.kind));
    named = new Set();
    for (const k of MINOR) if (kinds.has(k)) for (const r of evs.filter((x) => x.kind === k).sort((a, b) => b.play - a.play).slice(0, WIDE_CAP)) named.add(r);
    ext = extra.filter((l) => (l.startsWith('기억한 광석') && sel.has('ore')) || (l.startsWith('기억한 제작대') && sel.has('station')));
    // the summary keeps every kind's count; it says which sections are shown and, for each event kind left out, when the
    // last one was (review 고칠 점 7: "is it worth a look again" without the lines)
    const last = {};
    for (const r of inside) if (!(all || kinds.has(r.kind)) && !(last[r.kind] >= r.play)) last[r.kind] = r.play;
    const left = Object.keys(by).filter((k) => last[k] != null);
    sum += ` · 고른 칸만(show): ${[...sel].join(', ')} — 다른 칸은 뺌(보려면 show에 더하거나 show 없이 다시)${left.length ? `; 뺀 사건의 마지막 때: ${left.map((k) => `${k} ${atPlay(ctx, last[k])}`).join(', ')}` : ''}${!LINKS.spatial && NEAR_SPATIAL.some((k) => sel.has(k)) ? ' (지금 기억 칸 꺼짐)' : ''}`;
  }
  if (sh?.read.length) notes.push(`(show를 고쳐 읽음: ${sh.read.join(', ')})`);
  if (sh?.unknown.length) notes.push(`(show의 ${sh.unknown.map((x) => `'${x}'`).join(', ')}는 모르는 칸 — 뺌${sel ? '' : ', 남는 칸이 없어 모든 칸을 냄'}; 쓸 수 있는 것: ${NEAR_SHOW.join(', ')})`);
  // I7: many events in the circle (the base and its surroundings) — the main ones, the rest counted
  const fold = nearFarmKey && sel?.has('goal') && !sel.has('events') && !sh.unknown.length && evs.length > WIDE_CAP
    && (q.radius == null || (Number.isFinite(+q.radius) && +q.radius >= 0)) ? farmFold(ctx, evs, nearFarmKey) : null;
  const lines = [...notes, ...ext, ...compactLines(ctx, ranked(ctx, evs), '더 작은 radius 또는 {"q":"when","ago_min":[분,분],"kind":"종류"}', WIDE_CAP, keepKind, sel ? { named, dropEmpty: true, fold, read: opts } : { read: opts })];
  // B4: the heard lines as B1 sections, after the B1a ones (hits: the B1a entries and every heard line)
  const nB1 = b1Count(b1), heardOn = !sel || sel.has('heard');
  if (heardOn) b1.push(...heardSection(ctx, pt.area ? `${pt.name} — 말한 자리가 이 지역(내 기록의 같은 16칸 묶음 지역으로 추정)` : `${pt.name} 둘레 ${rad}타일 — 말한 자리가 이 둘레`, heard));
  const r = { text: `${sum}\n${lines.join('\n')}`.trim(), hits: evs.length + ext.length + nB1 + (heardOn ? heard.length : 0), b1 };
  return sel ? { ...r, show: [...sel] } : r;
}

// near show (2026-11-18 near-선택조회 설계 1절 + 검토 고칠 점 4): which sections a near gives. The sections of the
// spatial memory (B1a), the event kinds around the place, and the heard lines (들은 말 and 채팅창 알림 together).
// Read: a list or one string, split at , · | and spaces; English names, the event kinds' own names as the summary line
// and when's kind write them (goal_end, chat, …), the Korean names; plural s. Unknown values are dropped and said; none
// left (or [] / '') = no show: everything, as before.
export const NEAR_SPATIAL = ['chest', 'station', 'ore', 'find', 'water', 'farm', 'blocked', 'dead_end', 'avoid', 'visited'];   // find: 희귀 자연 채집물 (2026-11-23)
const NEAR_EVENTS = { down: ['down'], fight: ['fight', 'boss_seen', 'boss_kill'], goal: ['goal_end'], talk: ['chat', 'order'], eat: ['eat'], area: ['area_enter'], avoid: ['avoid_set', 'avoid_clear'], base_set: ['base_set'] };
export const NEAR_SHOW = [...NEAR_SPATIAL, 'down', 'fight', 'goal', 'talk', 'eat', 'area', 'base_set', 'events', 'heard'];
const SHOW_ALIAS = {
  goal_end: 'goal', goal_start: 'goal', chat: 'talk', order: 'talk', area_enter: 'area', boss_seen: 'fight', boss_kill: 'fight', boss: 'fight',
  avoid_set: 'avoid', avoid_clear: 'avoid', notice: 'heard', deadend: 'dead_end', 'dead-end': 'dead_end', event: 'events',
  상자: 'chest', 제작대: 'station', 광석: 'ore', 물: 'water', 물가: 'water', 밭: 'farm', 막힌길: 'blocked', 막다른길: 'dead_end', 피할곳: 'avoid',
  가본적: 'visited', 쓰러짐: 'down', 싸움: 'fight', 목표: 'goal', 말: 'talk', 지시: 'talk', 먹음: 'eat', 지역: 'area', 사건: 'events', 들은말: 'heard',
  채팅창알림: 'heard', 기지정함: 'base_set', 채집물: 'find', 희귀: 'find', 희귀채집물: 'find',
};
// the Korean names written with a space, read as one word before the split at spaces
const SHOW_SPACED = /막힌 길|막다른 길|피할 곳|가 본 적|가본 적|들은 말|채팅창 알림|기지 정함|희귀 채집물/g;
export function nearShow(v) {
  if (v == null || v === '' || (Array.isArray(v) && !v.length)) return null;
  const toks = (Array.isArray(v) ? v : [v]).flatMap((x) => String(x ?? '').replace(SHOW_SPACED, (m) => m.replace(/\s/g, '')).split(/[,·|\s]+/)).map((x) => x.trim()).filter(Boolean);
  const names = new Set(), unknown = [], read = [];
  for (const t of toks) {
    const l = t.toLowerCase();
    const s1 = l.endsWith('s') ? l.slice(0, -1) : '';   // plural: chests, dead-ends, deadends (검수 5)
    const k = NEAR_SHOW.includes(l) ? l : SHOW_ALIAS[l] || SHOW_ALIAS[t] || (s1 && NEAR_SHOW.includes(s1) ? s1 : SHOW_ALIAS[s1] || null);
    if (!k) { if (!unknown.includes(t)) unknown.push(t); continue; }
    if (k !== t && !read.includes(`${t}→${k}`)) read.push(`${t}→${k}`);
    names.add(k);
  }
  if (!toks.length) return null;
  return { names: names.size ? names : null, unknown, read };
}

function qWhen(ctx, q, opts) {
  // B12 (memTime on): t — the events and heard lines of that real-time range (with ago_min too: both); without ago_min the
  // whole play range. Off: tRange is null and nothing below reads t.
  const tr = tRange(ctx, q);
  if (tr?.err) return { text: tr.err, hits: 0, err: 'arg' };
  let from, to, rFrom = null, rTo = null;
  if (Array.isArray(q.play)) {   // frozen prefetch: absolute play seconds (and, frozen while memTime was on, the real window)
    [from, to] = q.play;
    if (timeOn(ctx) && Array.isArray(q.real) && q.real.length === 2 && q.real.every((x) => Number.isFinite(x))) [rFrom, rTo] = q.real;
  } else if (tr && q.ago_min == null) { from = -Infinity; to = Infinity; }
  else {
    const a = q.ago_min;
    if (!Array.isArray(a) || a.length !== 2 || !a.every((x) => Number.isFinite(+x))) return { text: 'when의 ago_min은 [시작 분 전, 끝 분 전] 숫자 둘(예: [90, 30])', hits: 0, err: 'arg' };
    const [x, y] = a.map(Number);
    from = ctx.play - Math.max(x, y) * 60; to = ctx.play - Math.min(x, y) * 60;
    // 기억고침묶음 1 (memTime on): ago_min by the real clock, as the lines show it — minutes before the real now; a record without
    // a real time by its play time (as it is shown)
    if (timeOn(ctx)) { const n = nowMs(ctx) / 1000; rFrom = n - Math.max(x, y) * 60; rTo = n - Math.min(x, y) * 60; }
  }
  const real = rFrom != null;
  const inAgo = !real ? (r) => r.play >= from && r.play <= to : (r) => (r.t > 0 ? r.t >= rFrom && r.t <= rTo : r.play >= from && r.play <= to);
  // 기억고침묶음 3 (가)(나): kind — fixFields read near's event section names already (goal → goal_end, …; events → no kind);
  // a name it still does not know is err 'arg' with the names it takes (before: no line matched, '사건 0개' and nothing said)
  const kinds = q.kind ? String(q.kind).split(/[|,]/).map((x) => x.trim()).filter(Boolean) : null;
  if (kinds) { const known = whenKnown(ctx), bad = kinds.filter((k) => !known.has(k)); if (bad.length) return { text: `when의 kind ${bad.map((x) => `'${x}'`).join(', ')}: 이런 종류는 없음. 쓸 수 있는 것: ${WHEN_KIND_HELP}`, hits: 0, err: 'arg' }; }
  let tUnk = 0;
  const inTr = !tr ? () => true : (t) => { if (!(t > 0)) { tUnk++; return false; } return inT(tr, t); };
  const list = oneMeal(ctx, ctx.store.rows().filter((r) => inAgo(r) && r.kind !== 'session_start' && r.kind !== 'session_end' && (!kinds || kinds.includes(r.kind)) && inTr(r.t)));
  opts = { ...opts, visible: r => inAgo(r) && (!tr || inT(tr, r.t)) };
  // B4: the heard lines of the window (not with a kind filter that does not name "heard"), in time order, apart
  // (kind "heard": the people's lines, "notice": the chat window's notices — then every kind, the game's and the command
  // answers too)
  // (Q4, 2026-11-23: only lines said while it was in the world are kept, each by its play — heardIn; 기억고침묶음 1: with the
  // real window, a line with a real time by it)
  const inAgoH = !real ? (h, x) => heardIn(ctx, x, from, to) : (h, x) => { const u = heardUnix(h); return u > 0 ? x.play != null && u >= rFrom && u <= rTo : heardIn(ctx, x, from, to); };
  const inWin = !tr ? inAgoH : (h, x) => inAgoH(h, x) && inT(tr, h.t);
  const heard = [...heardRows(ctx, (h, x) => inWin(h, x) && (!kinds || kinds.includes(x.notice ? 'notice' : 'heard'))), ...(kinds?.includes('notice') ? heardExtra(ctx, inWin) : [])].sort(heardOrder).reverse();
  const span = !real ? `${ago(ctx.play, from)}~${ago(ctx.play, to)}` : `${clockRel(rFrom, nowMs(ctx))}~${clockRel(rTo, nowMs(ctx))}(실제 시각)`;
  const sum = !tr ? `${span}: 사건 ${list.length}개, 시간순`
    : `${tHead(tr, tUnk, ctx)}${Number.isFinite(from) ? ` · ${span}과 겹치는 것` : ''}: 사건 ${list.length}개, 시간순`;
  // 검색 결과 보강 (2026-11-12): what it was doing as the window began — the start of the goal attempt going on then,
  // which lies before the window. Not with a kind filter (the question then is about those kinds only). (B12 t: the play at
  // the range's start, when the records know it; 기억고침묶음 1: the real window's start too)
  const from1 = real ? playAt(ctx, rFrom)?.play ?? from : from;
  const gAt = !tr ? from1 : Math.max(Number.isFinite(from) ? from1 : -Infinity, playAt(ctx, tr.from)?.play ?? -Infinity);
  const g = kinds ? null : goalAt(ctx, gAt);
  const pre = g ? [`(이 구간 앞에 시작해 이어지던 목표) ${evLine(ctx, g)}`] : [];
  // I7: a window without a kind and many lines — the main ones in time order, the rest counted
  const body = kinds ? list.map((r) => evLine(ctx, r, opts)) : compactLines(ctx, list, '종류만 보려면 같은 구간에 "kind":"fight|plan_result|chat" 등, 또는 더 좁은 ago_min', WIDE_CAP, keepKind, { read: opts });
  // without a kind (a wide window: the main events are compacted too), the latest HEARD_SHOW of each section and the rest
  // counted with the query that lists them all; with "kind":"heard" / "notice", every one
  // (review-B4 L-4: a notice window that reaches back past the oldest game / command notice kept says how many are gone;
  // memsmallfix review 하-2: the oldest kept in the file, before the Q4 filter — not the oldest one it was there for)
  const lostW = (() => { if (!kinds?.includes('notice') || !ctx.heard || !ctx.heard.lost()) return 0; const t0 = ctx.heard.extraFrom(), r0 = real ? rFrom : realOf(ctx, from), f = tr ? Math.max(tr.from, Number.isFinite(from) ? r0 ?? -Infinity : -Infinity) : r0; return t0 != null && f != null && f < t0 ? ctx.heard.lost() : 0; })();
  const hl = heardWindow(ctx, heard, kinds ? HEARD_KIND : HEARD_SHOW, lostW);
  // the heard lines: B1 sections after the old text as it was (its last line too: empty when no event was in the window)
  return { text: `${sum}\n${[...pre, ...body].join('\n')}`, hits: list.length + heard.length, b1: hl };
}

// 기억고침묶음 3: when's kind names — the records' own event kinds (as written, and any kind the store holds), heard / notice, and
// near's event sections (NEAR_EVENTS, read by fixFields into the kinds they mean)
const WHEN_OWN = ['down', 'fight', 'boss_seen', 'boss_kill', 'goal_start', 'goal_end', 'goal_continue', 'area_enter', 'base_set', 'item_first', 'plan_result', 'eat', 'back_up', 'chat', 'order', 'problem', 'avoid_set', 'avoid_clear', 'heard', 'notice'];
const WHEN_KIND_HELP = 'down, fight, goal, talk, eat, area, avoid, base_set, events(거르지 않음), heard(들은 말), notice(채팅창 알림) — near의 사건 칸 이름. 기록의 종류 이름(goal_end, goal_start, chat, order, plan_result, item_first, boss_seen …)도 됨';
function whenKnown(ctx) { const k = new Set(WHEN_OWN); for (const r of ctx.store.rows()) k.add(r.kind); return k; }
// the value of when's kind read (fixFields): a near event section name -> the kinds it means (NEAR_EVENTS; "fight" = fight and the
// boss lines, as near shows them), "events" -> no kind at all, a name with an obvious meaning (plural s, the Korean names of
// near's sections, boss, event) -> that one; each reading said (vnotes). A name not known is left as it is (qWhen: err 'arg').
// (검수 반영 사소-6: '말' could be talk or heard — not read; '지시' is order alone; 'boss' the boss lines alone)
const WHEN_ALIAS = { boss: 'boss_seen|boss_kill', event: 'events', 쓰러짐: 'down', 싸움: 'fight', 목표: 'goal', 대화: 'talk', 지시: 'order', 먹음: 'eat', 지역: 'area', 사건: 'events', 들은말: 'heard', 채팅창알림: 'notice', 알림: 'notice', 피할곳: 'avoid', 기지정함: 'base_set', 판단: 'plan_result' };
function whenKindRead(v, notes) {
  const toks = String(v).replace(/들은 말|채팅창 알림|피할 곳|기지 정함/g, (m) => m.replace(/\s/g, '')).split(/[|,·\s]+/).map((x) => x.trim()).filter(Boolean);
  const out = []; let all = false;
  for (const t of toks) {
    const l = t.toLowerCase(), s1 = l.endsWith('s') && l !== 'events' ? l.slice(0, -1) : '';
    const name = NEAR_EVENTS[l] || l === 'events' || WHEN_OWN.includes(l) ? l : WHEN_ALIAS[l] || WHEN_ALIAS[t] || (s1 && (NEAR_EVENTS[s1] || WHEN_OWN.includes(s1)) ? s1 : s1 && WHEN_ALIAS[s1]) || null;
    if (!name) { out.push(t); continue; }
    if (name === 'events') { all = true; notes.push(`kind ${t}→거르지 않음(모든 사건)`); continue; }
    const ks = NEAR_EVENTS[name] || [name];
    if (name !== t || (!WHEN_OWN.includes(name) && ks.join() !== name)) notes.push(`kind ${t}→${ks.join('|')}`);
    for (const k of ks) if (!out.includes(k)) out.push(k);
  }
  return all ? null : out.join('|');
}

function qFollow(ctx, q, opts) {
  const id = String(q.id || '');
  const rel = q.rel ? String(q.rel).split(/[|,]/) : null;
  const kinds = rel && new Set(rel);
  if (kinds?.has('goal')) kinds.add('goal_end');
  if (kinds) opts = { ...opts, followKinds: kinds, visible: r => kinds.has(r.kind) };
  const read = { ...opts, single: true };
  const showEnd = !kinds || kinds.has('goal_end');
  let m;
  if ((m = id.match(/^e:(\d+)$/))) {
    const r = ctx.store.row(+m[1]);
    if (!r) return { text: `${id} 없음(이 캐릭터의 사건 번호 ${ctx.store.meta().firstId ?? '-'}~${ctx.store.meta().lastId ?? '-'})`, hits: 0, err: 'id' };
    if (kinds && !kinds.has(r.kind)) {
      const u = showEnd && r.run && ctx.store.run(r.run);
      return u ? { text: runLine(ctx, u, false, read), hits: 1 } : { text: `${id} 지정한 관계 없음`, hits: 0 };
    }
    const al = (r.named || []).length || (LINKS.text && (r.selfNamed || []).length) ? allowed(ctx) : null;
    const lines = [evLine(ctx, r, read), ...r.keys.map((k) => `이어짐: ${k} ${keyName(ctx, k)}`), ...(r.about || []).map((k) => `다룬 것: ${k} ${keyName(ctx, k)}`),
      ...(r.named || []).filter((k) => al.has(k)).map((k) => `말에 나온 것: ${k} ${keyName(ctx, k)}`)];
    if (r.run && showEnd) lines.push(`목표 시도: r:${r.run} ${ctx.store.run(r.run) ? runLine(ctx, ctx.store.run(r.run), false, read) : '(진행 중이거나 끝 기록 없음)'}`);
    // B1b: names in its own words (L10; what it may see only) and the goals of the plan (L11, {"q":"goal","key":"g:…"}
    // opens each), as sections after the old lines
    const sn = LINKS.text ? (r.selfNamed || []).filter((k) => al.has(k)) : [], pk = LINKS.text ? r.planKeys || [] : [];
    // B11 (design 2.4): 이어짐 — the avoid zone of an avoid_set / avoid_clear (the zone role) and the people near at the end of
    // the attempt it belongs to (a DbStore only: zoneOf / nearby)
    const ij = [];
    if ((LINKS.spatial || LINKS.text || LINKS.heard) && typeof ctx.store.zoneOf === 'function') {
      const z = ctx.store.zoneOf(r);
      if (z) ij.push(`피할 곳: ${z}`);
      const nb = r.run && showEnd ? ctx.store.nearby(r.run) : null;
      if (nb) ij.push(`r:${r.run} ${nb.known ? `끝날 때 곁: ${nb.names.length ? nb.names.join('·') : '아무도 없음'}` : '곁 기록 없음'}`);
    }
    return { text: lines.join('\n'), hits: 1, b1: [...sec(`내 말 · 이 말에 나온 것 ${sn.length}`, sn.map((k) => `${k} ${keyName(ctx, k)}`)), ...sec(`계획 · 이 판단의 계획에 든 목표 ${pk.length}`, pk.map((k) => `g:${k}`)), ...sec(`이어짐 · 이 사건의 피할 곳·시도 끝 곁 ${ij.length}`, ij)] };
  }
  if ((m = id.match(/^r:(.+)$/))) {
    const l = ctx.store.byRun(m[1]).filter((r) => !kinds || kinds.has(r.kind));
    if (!l.length) return { text: `${id} 없음`, hits: 0, err: 'id' };
    // I9 (2026-11-12): the talk bound to the attempt is talk said during it, not talk about it — shown apart
    // 검수 1 (고치면 좋을 것): the answer that set this attempt is shown first, marked, not among the talk during it
    const u = ctx.store.run(m[1]), link = u && !rel ? opts.links() : null;
    const setBy = link?.plan.get(u.run), instruction = link?.order.get(u.run);
    const talk = rel ? [] : l.filter((r) => TALK_KINDS.includes(r.kind) && r !== setBy && r !== instruction);
    const acts = l.filter((r) => !talk.includes(r) && r !== setBy && r !== instruction);
    const lines = [];
    if (setBy) lines.push(`(이 시도를 세운 판단) ${evLine(ctx, setBy)}`);
    if (instruction) lines.push(`(${link.uncertain.has(u.run) ? '실행 중 종료된 지시, 실적 귀속 미확정' : '이 시도의 지시'}) ${evLine(ctx, instruction)}`);
    else if (link?.uncertain.has(u.run)) lines.push('(부탁별 귀속 미확정)');
    for (const r of acts) lines.push(evLine(ctx, r, read));
    if (talk.length) lines.push(`[그 시도 중에 한 말·판단 ${talk.length} — 그 시도에 관한 말이라는 뜻은 아님]`, ...talk.map((r) => evLine(ctx, r, read)));
    return { text: lines.join('\n'), hits: l.length, b1: nearbySection(ctx, u && showEnd ? [u] : []) };
  }
  // B4: one heard line ([h:<sess>.<seq>] of the 들은 말 sections): the line, who said it to whom, the names in it
  if (ctx.heard && (m = id.match(/^h:(.+)$/))) {
    const x = ctx.heard.list.find((y) => y.h.id === m[1]) || ctx.heard.extra().find((y) => y.h.id === m[1]);
    if (!x) return { text: `${id} 없음(들은 말 ${ctx.heard.list.length}개 가운데 없음: 내가 한 말·나에게 온 지시는 들은 말이 아니라 내 기록의 e:번호이고, 내가 월드에 없던 때의 말은 들은 말에 넣지 않음)`, hits: 0, err: 'id' };
    const h = x.h, al = allowed(ctx), area = heardArea(ctx, h);
    const lines = [heardLine(ctx, x), h.notice ? `채팅창 알림: 게임·모드가 보인 글, 사람의 말 아님${h.from ? `(보인 쪽 ${h.from})` : ''}${h.source ? ` · 낸 곳 ${h.source}` : ''}` : `말한 이: p:${h.host ? (h.from && h.from !== '호스트' ? h.from : ctx.store.meta().hostName || '호스트') : h.from || h.fromId}${h.host ? '(호스트)' : ''}`,
      ...(h.host ? [`들은 이(불린 멤버): ${h.toAll ? '모두 ' : ''}${h.toNames.join('·') || h.to.join('·') || '없음(@ 없이 한 말)'}`] : []),
      // (기억고침묶음 1: memTime on with the real time known — heardWhen is that real time alone, written once (검수 반영 사소-1))
      timeOn(ctx) && heardUnix(h) > 0 ? `때: ${heardWhen(ctx, x)}` : `때: 내 플레이 시계로 ${heardWhen(ctx, x)} · 실제 시각 ${h.clock || '모름'}`,
      ...(area ? [`말한 자리의 지역(내 기록으로 추정): area:${area} ${areaName(area)}`] : []),
      ...(h._named?.keys || []).filter((k) => al.has(k)).map((k) => `말에 나온 것: ${k} ${keyName(ctx, k)}`)];
    return { text: lines.join('\n'), hits: 1 };
  }
  const t = resolveTarget(ctx, id);
  if (!t.keys.length) return { text: t.err, hits: 0, err: 'target' };
  if (t.keys[0].startsWith('tile:')) return qNear(ctx, { place: t.keys[0] }, opts);
  // memory relations only: game relations of an o: node are shown by the game query
  const l = oneMeal(ctx, t.keys.flatMap((k) => ctx.store.byKey(k)).filter((r) => !rel || rel.includes(r.kind) || (rel.includes('goal') && r.kind === 'goal_end')));
  return { text: `${t.keys.map((k) => `${k} ${keyName(ctx, k)}`).join(', ')}의 기억 관계 ${l.length}개(최신 먼저)\n${[...l].sort((a, b) => b.play - a.play).map((r) => evLine(ctx, r, opts)).join('\n')}`, hits: l.length };
}

const oneLine = text => text.replace(/\s+/g, ' ').trim();

// A successful search may include an unrelated, unopened key in the same search string.
function publicGameText(ctx, text) {
  if (!ctx.view) return false;
  for (const [key] of text.matchAll(/\b(?:o:\d+|r:[\w.-]+)/g)) {
    if (key.startsWith('o:') ? !ctx.view.open.has(key) : !kg.ruleKeys(ctx.game, ctx.view).includes(key)) return false;
  }
  return true;
}

function gameResult(op, target, lines, summary) {
  const signature = createHash('sha256').update(JSON.stringify(lines)).digest('hex');
  return { op, target, summary: oneLine(summary), signature };
}

export function currentGameResult(ctx, entry) {
  if (!ctx?.game || !ctx.view) return false;
  const { op, target } = entry;
  let current;
  const r = runQuery(ctx, { q: 'game', op, target }, { onGameResult: result => { current = result; } });
  return !r.err && !!current && current.target === target && current.signature === entry.signature && current.summary === entry.summary;
}

function firstFindTitle(ctx, lines) {
  for (const line of lines) {
    const key = /^(?:찾음\(열린 것만\): |\s+)(o:\d+)\s/.exec(line)?.[1];
    if (key && ctx.view.open.has(key)) return objName(ctx, key);
    const set = /^\s+(?:Lv-?\d+ )?세트 ([^(]+)/.exec(line);
    if (set) return set[1].trim();
  }
  return '';
}

function qGame(ctx, q, { autoSpeech = false, ruleHistory, onGameResult } = {}) {
  if (!ctx.game) return { text: '게임 자료 없음: game 질의를 할 수 없음', hits: 0, err: 'nodata' };
  const op = q.op;
  if (!['how', 'uses', 'station', 'find', 'rule'].includes(op)) return { text: 'game의 op는 how(얻는 법)·uses(쓰임·효과·세트·업그레이드)·station(제작대 목록)·find(이름·장착 칸·효과 낱말·세트로 찾기)·rule(게임 규칙: 스폰·기지 안전·적 길·벽 부수기, target은 낱말)', hits: 0, err: 'arg' };
  const view = ctx.view;   // never null here
  let target = String(q.target ?? '').trim();
  if (op === 'rule') {   // general game rules: open to every character, target optional (none: the list)
    const lines = kg.rule(ctx.game, target, view, { compactMiss: true });
    if (!lines.length) {
      if (autoSpeech) return { text: '이 낱말에 맞는 공개 규칙 없음', hits: 0 };
      const last = ruleHistory?.last;
      const prior = last ? ` 직전 성공 '${last.target}'${last.title ? ` (첫 제목 ‘${last.title}’)` : ''}.` : '';
      return { text: `게임 규칙 '${oneLine(target)}' 0건.${prior} 목차는 game.rule의 target을 비워서 조회.`, hits: 0 };
    }
    const hits = lines.filter((l) => l.startsWith('r:')).length;
    if (!autoSpeech && target && hits) {
      const key = lines[0].split(' ')[0];
      const title = oneLine(ctx.game.nodes[key]?.title || '');
      const visible = publicGameText(ctx, target);
      if (ruleHistory) ruleHistory.last = visible ? { target: oneLine(target), title } : null;
      if (visible) onGameResult?.(gameResult(op, target, lines, `${hits}건 표시 · 첫 규칙 ${title || key}`));
    }
    return { text: [`게임 규칙${target ? ` '${target}'` : ''} (rules.json, 수준: 게임 데이터·웹·사용자·추정)`, ...lines.map((l) => `  ${l}`)].join('\n'), hits };
  }
  if (!target) return { text: 'game 질의에는 target이 필요', hits: 0, err: 'arg' };
  // n:<name> (the form the answer's about keys use) is that name here: the game graph is asked by name, inside the view as before
  target = target.split(/([,，、])/).map((x) => x.replace(/^(\s*)n:\s*(?=\S)/, '$1')).join('');
  if (op === 'find') {   // names, equipment slots, effect words, sets (kg.search); open things only
    const r = kg.search(ctx.game, target, view);
    if (!autoSpeech && onGameResult && r.hits && publicGameText(ctx, target)) {
      const title = firstFindTitle(ctx, r.lines);
      onGameResult(gameResult(op, target, r.lines, `${r.hits}건${title ? ` · 첫 결과 ${title}` : ''}`));
    }
    return { text: r.lines.join('\n'), hits: r.hits };
  }
  const answer = ({ key, lines, ...r }) => {
    if (!autoSpeech && onGameResult && key && lines.length && ctx.game.nodes[key]) {
      const recipe = op === 'how' && lines.find(l => l.startsWith('만드는 곳:'));
      const summary = `${objName(ctx, key)} · ${recipe || lines[0]}`;
      if (publicGameText(ctx, summary)) onGameResult(gameResult(op, key, lines, summary));
    }
    return r;
  };
  // several targets in one query ("o:8672, o:8758" or names with commas): each one's answer, up to GAME_MULTI
  const targets = target.split(/[,，、]/).map((x) => x.trim()).filter(Boolean);
  // station too (2026-11-12: 'station "구리 작업대, 구리 모루"' was one name and failed); the same thing named twice
  // ("빨강 슬라임,AggressiveSlimeBlob") is answered once
  if (targets.length > 1) {
    const listMax = Math.max(3, Math.floor(kg.QUERY_LINES / Math.min(targets.length, GAME_MULTI)));
    const seen = new Set();
    const rs = targets.slice(0, GAME_MULTI).map((t) => gameOne(ctx, op, t, view, listMax)).filter((r) => { const h = r.text.split('\n')[0]; if (seen.has(h)) return false; seen.add(h); return true; }).map(answer);
    if (targets.length > GAME_MULTI) rs.push({ text: `(대상 ${targets.length}개 가운데 앞의 ${GAME_MULTI}개만 함)`, hits: 0 });
    return { text: rs.map((r) => r.text).join('\n'), hits: rs.reduce((a, r) => a + r.hits, 0), err: rs.every((r) => r.err) ? rs[0].err : undefined };
  }
  return answer(gameOne(ctx, op, target, view));
}
const GAME_MULTI = 6;
// (반영 확인 1: not '본 적 없는 것' — the character may have said the thing itself, e.g. 폭발벽 in play2)
const closedText = (target) => `'${target}'를 하나로 정하지 못함 (열린 것 가운데 없음)\n이 캐릭터의 열린 게임 지식에 없음(열리지 않음)`;

function gameOne(ctx, op, target, view, listMax = kg.LIST_MAX) {
  if (op !== 'station') {
    const set = kg.namedSet(ctx.game, target, view);
    if (set) return { text: kg.setLine(ctx.game, set, view), hits: 1 };
  }
  // "o:8662 팬더리움 …" (a key with its name, as lists show them): the key
  const km = /^(o:\d+)(\s|$)/.exec(target);
  let k = km ? km[1] : /^\d+$/.test(target) ? `o:${target}` : kg.resolve(ctx.game, target, view);
  // 2026-11-12: "구리 모루(CopperAnvil)" (a name with its other name, as the name lists show them) — either part; and a
  // name written without / with other spaces ("구리검") — the open object whose name is the same without spaces
  if (!k) { const pm = /^(.+?)\s*\(([^()]+)\)\s*$/.exec(target); if (pm) k = kg.resolve(ctx.game, pm[1].trim(), view) || kg.resolve(ctx.game, pm[2].trim(), view); }
  if (!k) { const ts = squash(target); const hit = ts ? [...view.open].filter((x) => x.startsWith('o:') && kg.namesOf(ctx.game.nodes[x] || {}).some((n) => squash(n) === ts)) : []; if (hit.length === 1) k = hit[0]; }
  // 범위 밖 안내 (검수 1, 고르게): whatever form the name had (key, number, internal name, Korean name, a name not in the
  // game), what is not open answers in the same two lines
  if (k && !view.open.has(k) && !(op === 'station' && k === 'o:6000')) return { text: closedText(target), hits: 0, err: 'target' };
  if (!k && op !== 'station' && kg.isListWord(ctx.game, target)) {
    // a slot or set word, not a name ('반지' with uses, trial 2026-11-09): answer as find does. Names that match
    // several things keep the list of similar names below (review 2026-11-10: '광석').
    const r = kg.search(ctx.game, target, view, { max: listMax });
    if (r.hits) return { text: [`'${target}'는 이름 하나가 아니라 목록으로 답함(find와 같음)`, ...r.lines].join('\n'), hits: r.hits };
  }
  // a rule word ('강화', '업그레이드'): point at the rules too (review: 'uses 강화' gave '강화된 공업용 상자' only)
  const rs = kg.rulesForWord(ctx.game, target, view);
  const ruleNote = rs.length ? [`'${target}'는 게임 규칙 낱말: ${rs.map((r) => `${r} ${kg.ruleLine(ctx.game, r, view)}`).join(' / ')}`] : [];
  if (!k) {
    const c = kg.find(ctx.game, target, view);
    // 범위 밖 안내: nothing open by that name — the same two lines (nothing about the thing itself); a name that is a
    // game object is not a rule word (no rule sentence on its words); a rule word keeps its rule note after them
    if (!c.length) {
      const thing = kg.resolve(ctx.game, target, null) || (!ruleNote.length && kg.find(ctx.game, target, null).length);
      return { text: [closedText(target), ...(thing ? [] : ruleNote)].join('\n'), hits: thing ? 0 : ruleNote.length, err: !thing && ruleNote.length ? undefined : 'target' };
    }
    return { text: [`'${target}'를 하나로 정하지 못함. 비슷한 것: ${c.map((x) => `${x} ${objName(ctx, x)}`).join(', ')}`, ...ruleNote].join('\n'), hits: ruleNote.length, err: ruleNote.length ? undefined : 'target' };
  }
  const lines = kg[op](ctx.game, k, view);
  const exact = kg.namesOf(ctx.game.nodes[k] || {}).some((x) => x.toLowerCase() === target.toLowerCase()) || /^(o:)?d+/.test(target);
  return { text: [`${k} ${objName(ctx, k)} (${op}, 이 캐릭터가 본 범위)`, ...lines.map((l) => `  ${l}`), ...(exact ? [] : ruleNote)].join('\n'), hits: lines.length, key: k, lines };
}

function qFind(ctx, q, opts) {
  const t = lc(q.text);
  if (!t) return { text: 'find의 text는 비어 있을 수 없음', hits: 0, err: 'arg' };
  // B12 (memTime on): t — the matched events of that real-time range only (the [ ] sections at the end as without it)
  const tr = tRange(ctx, q);
  if (tr?.err) return { text: tr.err, hits: 0, err: 'arg' };
  if (tr) opts = { ...opts, visible: r => inT(tr, r.t) };
  // spaces do not matter (2026-11-12: "구리검" finds "구리 검" and the other way round)
  const ts = squash(t), inc = (x) => { const s = lc(x); return s.includes(t) || (!!ts && squash(s).includes(ts)); };
  const m2off = (r) => !LINKS.heard && (r.kind === 'avoid_set' || r.kind === 'avoid_clear');   // (memall: off = f1e55448, which read no fields of them)
  const hit = (r) => [r.text, r.from, r.cause, m2off(r) ? null : r.why, r.say, r.reason, r.key, r.goal, r.kind, m2off(r) ? null : r.what].some((x) => x && inc(x)) || r.keys.some((k) => inc(keyName(ctx, k))) || (r.about || []).some((k) => inc(keyName(ctx, k)));
  let tUnk = 0;
  const l = oneMeal(ctx, ctx.store.rows().filter(!tr ? hit : (r) => { if (!hit(r)) return false; if (!(r.t > 0)) { tUnk++; return false; } return inT(tr, r.t); }));
  const said = l.filter((r) => (r.src === 'llm' || r.kind === 'plan_result') && !(r.kind === 'chat' && r.role === 'host')), obs = l.filter((r) => !said.includes(r));
  const b1 = spatialFind(ctx, t, inc), nB1 = b1Count(b1);   // B1a: the spatial memory the words name, as sections after all the old lines
  // B4: heard lines with the word (in the words, or the speaker / the members it was said to), latest first, as B1
  // sections after the B1a ones; the game's notices too (a word asked for), never the answers to /ai commands
  // (the latest HEARD_FIND: a common word is in hundreds of heard lines, unlike the character's own events)
  const hw = (h) => inc(h.text) || inc(h.from) || h.toNames.some(inc);
  const heard = [...heardRows(ctx, hw), ...heardExtra(ctx, (h) => inc(h.text), ['game'])].sort(heardOrder);
  b1.push(...heardSection(ctx, `'${String(q.text).replace(/\s+/g, ' ')}' 낱말이 든 것`, heard, HEARD_FIND, '더 좁은 낱말, 또는 {"q":"about","target":"p:말한 이"}·{"q":"when","ago_min":[분,분],"kind":"heard"}', heard.some((x) => x.notice && EXTRA_KINDS.includes(x.h.noticeKind)) ? ctx.heard.lost() : 0));
  return { text: `${tr ? `(${tHead(tr, tUnk, ctx)} — 사건 줄만 이 구간, 끝의 [ ] 칸은 그대로)\n` : ''}'${q.text}': 관찰 ${obs.length}, 전에 한 말 ${said.length}\n${[...ranked(ctx, obs), ...ranked(ctx, said)].map((r) => evLine(ctx, r, opts)).join('\n')}`, hits: l.length + nB1 + heard.length, b1 };
}

const Q = { about: qAbout, goal: qGoal, near: qNear, when: qWhen, follow: qFollow, game: qGame, find: qFind };
export const QUERY_NAMES = Object.keys(Q);

// I6 (2026-11-12): a field written under another name is read as the right one (실기 4판: goal with "target", follow with
// "target" cost a second round of 13~26 s). Only when the right field is missing; the reading is said in one line.
const FIELD_ALIAS = {
  ...itemQueryFields,
  near: { place: ['target', 'tile', 'at', 'where', 'key'], radius: ['r', 'range', 'dist', 'distance'], show: ['sections', 'include', 'only', 'kinds', 'kind'] },   // show: near-선택조회
  find: { text: ['target', 'query', 'word', 'key', 'name', 'q2'] },
  when: { ago_min: ['ago', 'minutes', 'min', 'range', 'ago_mins'] },
};
function fixFields(q) {
  const al = FIELD_ALIAS[q.q];
  if (!al) return { q, notes: [], vnotes: [] };
  const c = { ...q }, notes = [], vnotes = [];
  for (const [right, wrongs] of Object.entries(al)) {
    if (c[right] != null && c[right] !== '') continue;
    const w = wrongs.find((x) => c[x] != null && c[x] !== '');
    if (w) { c[right] = c[w]; delete c[w]; notes.push(`${w}→${right}`); }
  }
  // a place / id written as a bare value: [x, y] or "x,y" -> tile:x,y; 123 -> e:123
  if (c.q === 'near' && Array.isArray(c.place) && c.place.length === 2) { c.place = `tile:${Math.round(+c.place[0])},${Math.round(+c.place[1])}`; notes.push('place 좌표→tile:x,y'); }
  else if (c.q === 'near' && typeof c.place === 'string' && /^\s*-?\d+\s*,\s*-?\d+\s*$/.test(c.place)) { c.place = `tile:${c.place.replace(/\s/g, '')}`; notes.push('place 좌표→tile:x,y'); }
  // near-선택조회 (review 고칠 점 3): "-61.7,10.6" (the 마지막 쓰러짐 line's numbers) rounded to the tile (before: an error)
  else if (c.q === 'near' && typeof c.place === 'string' && /^\s*-?\d+(\.\d+)?\s*,\s*-?\d+(\.\d+)?\s*$/.test(c.place)) { const [x, y] = c.place.split(',').map((n) => Math.round(+n) || 0); c.place = `tile:${x},${y}`; notes.push('place 좌표→tile:x,y'); }
  if (c.q === 'follow' && (typeof c.id === 'number' || /^\d+$/.test(String(c.id ?? '')))) { c.id = `e:${c.id}`; notes.push('id 번호→e:번호'); }
  // 기억고침묶음 3 (다): values too — when's kind by near's names (whenKindRead), said apart as "(값을 고쳐 읽음: …)"
  if (c.q === 'when' && c.kind != null && c.kind !== '') { const k = whenKindRead(c.kind, vnotes); if (k == null) delete c.kind; else if (k !== '' && k !== String(c.kind)) c.kind = k; }
  return { q: c, notes, vnotes };
}

// B1 (검수 review-B1 상-1): a query function gives its old result as text and the B1 sections apart (b1: the section
// lines, B1_HEAD headers and "- " entries); here they go after the old result, so that is the text up to the first header.
const b1Count = (b1) => (b1 || []).filter((l) => l.startsWith('- ')).length;
function withB1(r) {
  if (!r || !r.b1) return r;
  const { b1, ...o } = r;
  return b1.length ? { ...o, text: `${o.text}${o.text.endsWith('\n') || !o.text ? '' : '\n'}${b1.join('\n')}` } : o;
}

// One query -> {text, hits, err}. Never throws. sections false (memall: the front's old path while memFrontNew is off):
// the old result only, without the B1 / B4 sections — the text the result had before them, byte for byte (memgraph-compat)
// 기억 SQLite B11 (N2, design 2.5; U10: runQueries keeps only text and its log fields, so lines is never serialised): with
// ctx.memTime === true (B12's switch; never true before it) the result carries lines — every event, attempt and heard line
// drawn ({text, kind, id|run|h, t, play}; near's show filter applies by itself: a line not drawn is not there)
export function runQuery(ctx, q, opts = {}) {
  if (ctx?.memTime !== true) return runQuery0(ctx, q, opts);
  const before = ctx._lines; ctx._lines = [];
  try { const r = runQuery0(ctx, q, opts); return { ...r, lines: ctx._lines }; }
  finally { ctx._lines = before; }
}
function runQuery0(ctx, q, opts = {}) {
  if (q?._nameError) return { text: typeof q._nameError === 'string' ? q._nameError : '품목 이름을 확인할 수 없음', hits: 0, err: 'name' };
  if (!opts.links) opts = recallOptions(ctx, opts);
  // A goal may be prepared before an earlier near. Each result is capped
  // independently, so a completion in one cannot consume another's note.
  let storeNoted = false;
  opts = { ...opts, firstStore() { if (storeNoted) return false; storeNoted = true; return true; } };
  const { sections = true } = opts;
  try {
    if (!q || typeof q !== 'object' || Array.isArray(q)) return { text: '질의는 {"q": 이름, ...} 꼴의 객체', hits: 0, err: 'shape' };
    const f = Q[q.q];
    if (!f) return { text: `모르는 q '${q.q}'. 쓸 수 있는 것: ${QUERY_NAMES.join(', ')}`, hits: 0, err: 'q' };
    const fx = fixFields(q);
    const r0 = f === qGoal ? qGoal(ctx, fx.q, null, opts) : f(ctx, fx.q, opts);
    const r = sections ? withB1(r0) : (({ b1, ...o }) => o)(r0 || {});
    // (기억고침묶음 3 (다): a value read another way is said on its own line, after the field names')
    const head = `${fx.notes.length ? `(칸 이름을 고쳐 읽음: ${fx.notes.join(', ')})\n` : ''}${fx.vnotes.length ? `(값을 고쳐 읽음: ${fx.vnotes.join(', ')})\n` : ''}`;
    return head ? { ...r, text: `${head}${r.text}`, ...(fx.notes.length ? { fixed: fx.notes } : {}), ...(fx.vnotes.length ? { fixed_values: fx.vnotes } : {}) } : r;
  } catch (e) { return { text: `질의를 처리하지 못함: ${String(e.message || e)}`, hits: 0, err: 'error' }; }
}

// 기억 SQLite B11 (design 2.6; design-v3 3.4-5): the sentences for the new fields (곁, 이어짐), put nowhere yet (the first-call
// instructions and brief.md are not changed). B12 (D9, design-v3 3.5): t — put into the when line of the first-call
// instructions (front.mjs QUERY_SYS_1111 / QUERY_SYS_ALL) and of brief.md (bridge.mjs) while memTime is on only (withTimeHelp)
export const QUERY_HELP = Object.freeze({
  nearby: 'goal·about·follow r: 결과 끝의 [곁 · …] 섹션: 보인 시도마다 끝날 때 10타일 안에 있던 사람(호스트는 "(호스트)"), "아무도 없음", 기록이 없으면 "곁 기록 없음".',
  follow_links: 'follow e: 결과 끝의 [이어짐 · …] 섹션: 그 사건이 다룬 피할 곳과 그 사건이 속한 시도 끝의 곁.',
  t: '실제 시각 구간으로 좁히려면 when·about·find에 "t": ["11/16 09:00", "11/16 12:00"]를 더한다(ago_min 없이 t만 써도 된다). t는 절대 시각만 받는다: "11/16 13:45"(그 분), "11/16"(그날 하루), 유닉스 초. 값 하나만 쓰면(["11/16"]) 그 분·그날 하루 전체다. 오늘·어제·지금 같은 낱말은 받지 않으니 목차 머리의 지금 시각을 보고 날짜로 쓴다. 결과 줄의 때는 실제 시각 기준이다: 83분 전·3시간 전(오늘), 어제 23:10, 11/14 20:05. when의 ago_min·goal의 before도 지금 실제 시각에서 잰다',
});
// the t sentence after the when line of an instruction text (the first line starting with `start`); the text unchanged when
// that line is not there (a test checks every place has it)
export function withTimeHelp(text, start) {
  const i = text.indexOf(`\n${start}`);
  if (i < 0) return text;
  const e = text.indexOf('\n', i + 1);
  return `${text.slice(0, e < 0 ? text.length : e)}. ${QUERY_HELP.t}${e < 0 ? '' : text.slice(e)}`;
}

// memsql 읽기 기본 켬 (design (d)): "(11/25 02:07부터)" after a "no record" when the database answers (ctx.dbSince), else nothing
const noneSince = (ctx) => (ctx.dbSince ? `(${sinceNote(ctx)})` : '');

// A typed goal result is the only source of the focus key. Keep the answers in their original
// slots so a near before its goal gets the same evidence without running any query twice.
function farmQueries(ctx, selected, opts) {
  let near = -1;
  const goals = [];
  for (const [i, q] of selected.entries()) {
    if (!q || q.t != null || q.before != null || q.ago_min != null) return null;
    if (q.q === 'game') continue;
    if (q.q === 'near' && near < 0) near = i;
    else if (q.q === 'goal' || q.q === 'about') goals.push(i);
    else return null;
  }
  if (near < 0 || !goals.length) return null;
  const results = [];
  for (const i of goals) results[i] = runQuery(ctx, selected[i], { ...opts, collectFarmKey: true });
  const key = results[goals[0]].farmKey;
  if (key && goals.every((i) => results[i].farmKey === key)) {
    results[near] = runQuery(ctx, selected[near], { ...opts, nearFarmKey: key });
  }
  return results;
}

function stripFailRefMarks(text, refTag, refEnd) {
  const lines = text.split('\n');
  const lineRefs = new Map();
  const ids = new Set();
  const out = [];
  for (let i = 0; i < lines.length; i++) {
    const l = lines[i];
    if (!l.includes(refTag)) { out.push(l); continue; }
    let clean = '', pos = 0;
    const rowIds = [];
    while (true) {
      const a = l.indexOf(refTag, pos);
      if (a < 0) { clean += l.slice(pos); break; }
      clean += l.slice(pos, a);
      const idStart = a + refTag.length;
      const colon = l.indexOf(':', idStart);
      const b = colon >= 0 ? l.indexOf(refEnd, colon + 1) : -1;
      if (colon < 0 || b < 0) { clean += l.slice(a); break; }
      const id = Number(l.slice(idStart, colon));
      if (Number.isSafeInteger(id) && id > 0) { rowIds.push(id); ids.add(id); }
      clean += l.slice(colon + 1, b);
      pos = b + refEnd.length;
    }
    out.push(clean);
    if (rowIds.length) lineRefs.set(i, [...new Set(rowIds)]);
  }
  return { text: out.join('\n'), lineRefs, ids };
}

// Query count is a call-budget policy; result text is never cut to a character budget.
export function runQueries(ctx, queries, { maxQ = 3, sections = true, autoSpeech = false, foldFarmGoals = false, wantTiles = false, farmSummaries = null, ruleHistory = {}, onGameResult } = {}) {
  const list = Array.isArray(queries) ? queries : [];
  const log = [], parts = [];
  if (!list.length) return { text: 'recall은 질의 객체 1~3개의 배열(예: [{"q":"about","target":"o:3050"}])', log: [{ q: null, err: 'empty', hits: 0, chars: 0 }], failRefs: [], partRefs: [] };
  const head = header(ctx);
  const selected = list.slice(0, maxQ), opts = recallOptions(ctx, { sections, autoSpeech, wantTiles, ruleHistory, onGameResult });
  const refTag = `\u0000FR:${randomUUID()}:`;
  const refEnd = '\u0000/FR';
  opts.markFailRef = (id, line) => `${refTag}${id}:${line}${refEnd}`;
  // Only the renderer's new farm progress is excluded from the failure evidence. Keep its offsets
  // through the query's own joins, even when a host message has exactly the same words.
  let marker, offset = head.length;
  const spans = [];
  const partRefs = [];
  const failIdSet = new Set();
  if (farmSummaries) {
    opts.markFarm = value => {
      marker ??= randomUUID();
      return marker + value + marker;
    };
    opts.unmarkFarm = line => marker ? line.replaceAll(marker, '') : line;
  }
  const prepared = autoSpeech && foldFarmGoals ? farmQueries(ctx, selected, opts) : null;
  selected.forEach((q, i) => {
    const r = prepared?.[i] ?? runQuery(ctx, q, opts);
    const title = `(${i + 1}) ${JSON.stringify(q?._nameError ? { ...q, _nameError: undefined } : q)}\n`;
    const stripped = stripFailRefMarks(r.text, refTag, refEnd);
    let t = stripped.text;
    for (const id of stripped.ids) failIdSet.add(id);
    const shifted = new Map();
    for (const [li, rowIds] of stripped.lineRefs) shifted.set(li + 1, rowIds);
    partRefs.push(shifted);
    if (marker && t.includes(marker)) {
      const pieces = t.split(marker);
      let pos = offset + 1 + title.length;
      for (const [j, piece] of pieces.entries()) {
        if (j % 2) spans.push([pos, pos + piece.length]);
        pos += piece.length;
      }
      t = pieces.join('');
    }
    parts.push(title + t);
    offset += 1 + title.length + t.length;
    log.push({ q: q?.q ?? null, target: q?.target ?? q?.key ?? q?.place ?? q?.id ?? q?.text ?? null, hits: r.hits, chars: t.length, err: r.err || null, ...(r.show ? { show: r.show } : {}) });   // show: the sections a near gave (near-선택조회 규칙 6)
  });
  if (list.length > maxQ) parts.push(`(질의 ${list.length}개 가운데 앞의 ${maxQ}개만 함. 한 번에 ${maxQ}개까지)`);
  const text = `${head}\n${parts.join('\n')}`;
  if (spans.length) farmSummaries.push({ text, spans });
  const failRefs = [...failIdSet].map((id) => ({ id }));
  return { text, log, failRefs, partRefs };
}

// ---------------------------------------------------------------- prefetch: freeze "here" and relative times at the
// moment the answer carried them (re-check R2-2).
// 기억고침묶음 1: realNow (unix seconds; plan.mjs gives it while memTime is on only) — when's ago_min frozen to the real window
// too (real: [from, to]), read only while memTime is on (qWhen); absent: as before
export function freezeQueries(queries, { tile, play, realNow }) {
  return (Array.isArray(queries) ? queries : []).slice(0, 3).map((q) => {
    if (!q || typeof q !== 'object') return q;
    const c = { ...q };
    if (c.q === 'near' && (c.place == null || c.place === 'here') && tile) c.place = `tile:${tile[0]},${tile[1]}`;
    if (c.q === 'when' && Array.isArray(c.ago_min) && c.ago_min.every((x) => Number.isFinite(+x))) {
      const [x, y] = c.ago_min.map(Number);
      c.play = [play - Math.max(x, y) * 60, play - Math.min(x, y) * 60]; delete c.ago_min;
      if (Number.isFinite(realNow)) c.real = [realNow - Math.max(x, y) * 60, realNow - Math.min(x, y) * 60];
    }
    return c;
  });
}
