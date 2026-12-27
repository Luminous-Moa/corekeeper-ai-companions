import BIOME_KO_FILE from './biome-ko.json' with { type: 'json' };
export const HEARD_MATCH_S = 10, HEARD_ROLES = ['host', 'member', 'notice'];
export const EXTRA_KINDS = ['game', 'command'];
// 기억 SQLite B10 (design-v3 3.3): the mod's notes about the memory database itself (memdb_note shown as a notice of kind memsql)
// are never what a character heard — left out of the heard lines and the notices, as the database read leaves them out
export const OMIT_KINDS = ['memsql'];

// 희귀 자연 채집물 위치 기억 (2026-11-23; design work/2026-11/2026-11-23-희귀채집물/design.md 3.3): the kinds the mod remembers
// at their place (the mod's list: Assets/AIPlayerSpike/Scripts/Core/AIRareFinds.cs Names, checked against this one by
// memgraph.test 희귀 절) — giant mushroom, ancient feather, sea shell, scarab wingcover, amber larva boulder, crystal meteor
// boulder, the seven ore boulders. What they are is never said to the character (P.knowledge): the list only decides
// whether "where it was seen" can be in the memory files at all.
export const RARE_FIND_IDS = new Set([5501, 5616, 5837, 5878, 5606, 5879, 2203, 2204, 2205, 2206, 2207, 2209, 2218]);
// the two the game graph has no Korean / English name for: named as they look (the boulder with an amber larva in it, the
// crystal meteor boulder), so a remembered one is not "an object without a name"
export const FIND_NAMES = { 'o:5606': '호박 애벌레 바위', 'o:5879': '크리스털 운석 바위' };
// 첫채집 (user 2026-11-27): the finds the host keeps to break himself (the mod's AIRareFinds.TellOnlyNames: giant mushroom, amber and
// crystal meteor boulders, the seven ore boulders) — the AI does not choose to break them, so a remembered one says so; the other
// three (sea shell, scarab wingcover, ancient feather: PickFarmNames) it gathers itself. Same split as the mod (core-tests, memgraph.test).
export const TELL_ONLY_FIND_IDS = new Set([5501, 5606, 5879, 2203, 2204, 2205, 2206, 2207, 2209, 2218]);

// Korean names for the biomes (the knowledge graph stores their game identifiers). 기억 SQLite B2 (2026-11-23; design v2
// 3.2 W1, v3 2.1 W1): the table is the shared constant file biome-ko.json — the mod's writer resolves about area: keys
// with the same table (Core/AIMemRules.cs BiomeKo, checked against this file by core-tests MDB-B2). Same keys, same order.
export const BIOME_KO = BIOME_KO_FILE;

// B1 (2026-11-15, 기억앞단-전호출 설계 5-1): what was not linked into the graph, now linked. spatial (B1a): the spatial
// memory (memory.json water / farm / chest contents / placed things / seen times / seen cells, travel-memory.json blocked
// exits, avoid-zones.json) in the near / about / find results. text (B1b): game names in the character's own words,
// decisions and problem reports, and the goal keys of a decision's plan text.
// heard (B4, 기억앞단-전호출 설계 5-1 L9): the world talk file AIPlayers/<world>/chat.jsonl (the mod's M2) read as what this
// character heard — other members' words and the host's words to other members — kept apart from its own talk and the
// host's instructions to it (heardOf). Shown as B1 sections (families 들은 말 · 채팅창 알림, B1_HEAD) at the end of a
// result, never in the old lines; with it the 들은 말 row of the list of an empty about, follow h:, a member only heard as a p: key, and the
// M2 avoid_set / avoid_clear lines (review-M2 M-1). No file (worlds before M2) or an empty one: as before (memgraph.test 12절).
// All three are off until linksFollow turns them on: plan.mjs does so for every decision, before the context.
// AI_MEMGRAPH_LINKS set (not empty) fixes them instead: "spatial,text,heard" all on, "off" all off, a list the named ones.
const LINKS_ENV = String(process.env.AI_MEMGRAPH_LINKS || '').trim().toLowerCase();
export const LINKS_EXPLICIT = !!LINKS_ENV;
export const LINKS = (() => { const on = !LINKS_ENV || LINKS_ENV === 'off' ? [] : LINKS_ENV.split(/[,\s]+/); return { spatial: on.includes('spatial'), text: on.includes('text'), heard: on.includes('heard') }; })();
// the bridge's switch: all links on / off together, unless AI_MEMGRAPH_LINKS fixed them
export function linksFollow(on) { if (LINKS_EXPLICIT) return; LINKS.spatial = LINKS.text = LINKS.heard = !!on; }

// the mod's tile: Unity.Mathematics math.round (to even on .5), AIBody.TileOf
const roundEven = (v) => { const f = Math.floor(v), d = v - f; return d > 0.5 ? f + 1 : d < 0.5 ? f : f % 2 === 0 ? f : f + 1; };
const cellOf = (x, y) => [Math.floor(x / 16), Math.floor(y / 16)];
const cellCenter = (cx, cy) => [cx * 16 + 8, cy * 16 + 8];
// distance from a tile to the nearest tile of a 16-tile cell (0 inside)
const distToCell = (x, y, cx, cy) => {
  const dx = Math.max(cx * 16 - x, 0, x - (cx * 16 + 15)), dy = Math.max(cy * 16 - y, 0, y - (cy * 16 + 15));
  return Math.hypot(dx, dy);
};

// The talk events (the mod writes their place from 2026-11-11 on, and the answer's "about" keys in d.about).
const TALK_KINDS = ['chat', 'order', 'plan_result'];

// I4 (2026-11-12): game object names written in a line of talk -> their o: keys. Longest names first; every place a name
// is found is taken, so a shorter name inside it is not found there again ("구리 모루" is not also "모루").
// 검수 1-4 — a name is a word of the talk, not a piece of one:
// - Hangul: it begins a word (no Hangul / letter / digit just before) and ends one, or is followed by a particle that ends
//   it ("나무를", "철광석이랑"); "고치자", "드릴게", "그림자" are not "고치", "드릴", "그림". A two-letter name ending in a
//   particle letter ("철로") is not taken: "철로 만든" is "철"+"로".
// - Latin: whole word only (not "rail" in "trail", "lever" in "clever").
// - A one-word name that is also the first word of a longer name ("나무" of "나무 곡괭이") is not taken when the next word is
//   a word of the game's names ("나무 갑옷"); one that is the last word of a longer name ("슬라임" of "빨강 슬라임") is not
//   taken right after another word ("일반 슬라임", "빨간 슬라임" are not the material). Missing a name is better than a
//   wrong key.
const squash = (s) => String(s || '').toLowerCase().replace(/\s+/g, '');
const JOSA = '이랑|으로|에서|에게|한테|까지|부터|처럼|보다|하고|이나|이야|이에요|예요|이라도|라도|이|가|은|는|을|를|의|에|께|로|와|과|랑|도|만|나|야|요|들|좀';
const JOSA_END = /[로이가도는은을를의에와과만나야]$/;
// words next to a name that are not part of another name: pointing words, adverbs, counting words (반영 확인 2: "저 나무
// 베어", "그냥 상자에 넣어", "나무 두 개만"). A small word-class list, not a list of names.
const NEAR_OK = new Set(['그', '저', '이', '요', '그런', '저런', '이런', '그냥', '좀', '또', '다시', '더', '빨리', '먼저', '일단', '아까', '지금', '여기', '거기', '저기', '다', '한', '두', '세', '네', '몇', '여러', '많이', '조금', '하나', '둘', '셋', '넷', '모든', '각']);
const esc = (x) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
function talkNameList(game) {
  if (!game) return { list: [], vocab: new Set() };
  if (game._talkNames) return game._talkNames;
  const list = [], vocab = new Set(), first = new Set(), last = new Map();   // last: word -> kinds (creature / thing) of the longer names ending in it
  const kindOf = (n) => ((n.role || []).includes('creature') ? 'creature' : 'thing');
  for (const n of Object.values(game.nodes)) if (n.ko) { const w = n.ko.trim().split(/\s+/); for (const x of w) vocab.add(x); if (w.length > 1) { first.add(w[0]); if (!last.has(w.at(-1))) last.set(w.at(-1), new Set()); last.get(w.at(-1)).add(kindOf(n)); } }
  for (const [k, n] of Object.entries(game.nodes)) {
    if (!k.startsWith('o:')) continue;
    const seen = new Set();
    for (const x of [n.name, n.ko, n.en].filter(Boolean).map((v) => v.trim())) {
      const sq = squash(x); if (seen.has(sq)) continue; seen.add(sq);
      const hangul = /[가-힣]/.test(x);
      if (/^\d+$/.test(sq) || (hangul ? sq.length < 2 : sq.length < 3)) continue;
      // "철로" = "철"+"로" (철 is a word of the game's names); "도도", "대야", "첼로" stay names (반영 확인 2)
      if (hangul && sq.length === 2 && JOSA_END.test(sq) && vocab.has(sq[0])) continue;
      // a bare word whose longer names are another kind of thing ("슬라임": the material; "빨강 슬라임"…: creatures) — which
      // one the talk means is not known: not taken (반영 확인 2: "슬라임 잡자" is not the material)
      if (hangul && !/\s/.test(x) && last.has(x) && [...last.get(x)].some((kd) => kd !== kindOf(n))) continue;
      const body = x.split(/\s+/).map(esc).join('\\s*');
      const re = hangul ? new RegExp(`(?<![가-힣A-Za-z0-9])(${body})(?=(?:${JOSA})?(?![가-힣]))`, 'g') : new RegExp(`(?<![A-Za-z])(${body})(?![A-Za-z])`, 'gi');
      const one = hangul && !/\s/.test(x);
      list.push({ sq, k, re, hangul, isFirst: one && first.has(x), isLast: one && last.has(x) });   // last: Map
    }
  }
  list.sort((a, b) => b.sq.length - a.sq.length);
  return (game._talkNames = { list, vocab });
}
export function talkNames(game, text) {
  const t = String(text || '');
  if (!t.trim() || !game) return [];
  const { list, vocab } = talkNameList(game), st = squash(t);
  const taken = [], keys = [];
  for (const e of list) {
    if (!st.includes(e.sq)) continue;
    let hit = false;
    for (const m of t.matchAll(e.re)) {
      const a = m.index, b = a + m[1].length;
      if (taken.some(([x, y]) => a < y && b > x)) continue;
      if (e.isFirst) { const nx = /^\s+([가-힣]+)/.exec(t.slice(b)); if (nx && vocab.has(nx[1]) && !NEAR_OK.has(nx[1])) continue; }
      // the word just before ("일반 ", "빨간 "): not when it ends in a particle ("나는 슬라임") or is the start
      if (e.isLast) { const pv = /([가-힣]+)\s+$/.exec(t.slice(0, a)); if (pv && !NEAR_OK.has(pv[1]) && !new RegExp(`(?:${JOSA})$`).test(pv[1])) continue; }
      taken.push([a, b]); hit = true;
    }
    if (hit && !keys.includes(e.k)) keys.push(e.k);
  }
  return keys;
}

// B1b L11 (2026-11-15): the goal keys of a plan text, step by step, as the mod writes a goal attempt's key (goal_end d.key):
// "<do> <Item> …" -> do:Item ("maintain BronzeHelm station:…@0,-3 slot=51" -> maintain:BronzeHelm), a step whose second
// word is not an item name -> do ("goto tile:-80,40" -> goto, "cook pot:CookingPot@3,0" -> cook, "store 3" -> store).
// Each key once, in plan order.
export function planGoalKeys(goal) {
  const keys = [];
  for (const st of String(goal || '').split(/\s*→\s*/)) {
    const w = st.trim().split(/\s+/);
    if (!/^[a-z_]+$/.test(w[0] || '')) continue;
    const k = w[0] === 'explore' && w.slice(1).includes('mode=dig')
      ? 'explore:dig'
      : (w[1] && /^[A-Z][A-Za-z0-9_]*$/.test(w[1]) ? `${w[0]}:${w[1]}` : w[0]);
    if (!keys.includes(k)) keys.push(k);
  }
  return keys;
}

// a unix time -> play seconds by the events around it (real time between sessions is not play): null when not known.
// b = the latest event at or before it (of equal times the last in the log), a = the first after it (of equal times the
// first in the log). B1a (2026-11-15): by a binary search over the events sorted by time (stable, so the same b and a as
// the scan it replaced) — the spatial memory asks this for every remembered thing it shows.
const timelines = new WeakMap();
function timeline(store) {
  const rows = store.rows(), hit = timelines.get(rows);
  if (hit && hit.count === rows.length) return hit.records;
  const records = rows.filter(r => r.t > 0 && !r.late).sort((x, y) => x.t - y.t);
  timelines.set(rows, { count: rows.length, records });
  return records;
}
function playAt(ctx, unix) {
  if (!(unix > 0)) return null;
  const tl = timeline(ctx.store);
  let lo = 0, hi = tl.length;   // first index with t > unix
  while (lo < hi) { const m = (lo + hi) >> 1; if (tl[m].t <= unix) lo = m + 1; else hi = m; }
  const b = lo > 0 ? tl[lo - 1] : null, a = lo < tl.length ? tl[lo] : null;
  if (!b) return a ? { before: true } : null;
  return { play: Math.min(b.play + (unix - b.t), a ? a.play : ctx.play) };
}

// review-B4 M-1: was this character in the world when the line was said? Its play then (plays[it], else play when
// play_of is it) counts only when it agrees with its own time line at t: while it plays, its play clock runs with the real
// clock, so its play at t is about b.play + (t - b.t) from its last event before t (b). A member that was not loaded has
// no plays value; one turned off (/ai off: AIExperience.OnReset keeps its record loaded) keeps a stopped play in plays,
// which falls behind that by the time it was off — both are "away", and a line before its first event is "before" (away
// too). Q4 (user decision 2026-11-23): heardOf keeps only the lines it was there for; away / before lines are not shown.
const HEARD_SLACK_S = 60, HEARD_SLACK_SHARE = 0.25;
function tlAround(ctx, unix) {
  const tl = timeline(ctx.store);
  let lo = 0, hi = tl.length;   // first index with t > unix
  while (lo < hi) { const m = (lo + hi) >> 1; if (tl[m].t <= unix) lo = m + 1; else hi = m; }
  return { b: lo > 0 ? tl[lo - 1] : null, a: lo < tl.length ? tl[lo] : null, tl };
}
function heardRow(ctx, h, toMe, n = 0) {
  const me = ctx.member, pv = h.plays[me];
  const pm = pv != null && pv !== '' && Number.isFinite(+pv) && +pv >= 0 ? +pv : h.playOf === me && h.play >= 0 ? h.play : null;
  const { b, a } = tlAround(ctx, h.t);
  let present = false;
  if (pm != null && b && h.t > 0) {
    const exp = b.play + (h.t - b.t), slack = Math.max(HEARD_SLACK_S, HEARD_SLACK_SHARE * (h.t - b.t));
    present = Math.abs(pm - exp) <= slack && (!a || pm <= a.play + HEARD_SLACK_S);
  }
  // said before its first event: before; otherwise not present: away (the real time only)
  return { h, play: present ? pm : null, before: !present && !b && !!a, away: !present, toMe, notice: h.notice, n };
}
// B11 재검수 (review-2 중요-1, HEAD 2026-11-24): the allowed difference H6 — the /ai hold · /ai on boundary — is the lines said
// inside a window around this member's own hold / on / off notices in the chat file (the mod's answers to those commands,
// notice_kind command, from_id the member: AITestControl.Hold "정지(hold) 켬 / 끔", AIPlayerSpikeMod.TurnOn "AI <이름> 켜짐",
// TurnOff "AI <이름> 꺼짐"). A heard line on one side only anywhere else — a long quiet stretch of play too — is a mismatch.
// The windows and why:
// - hold (B13 fix, HEAD 2026-11-24: the database leaves a held member out of the audience at once — its play clock stops,
//   AIChatReplay.ClockRuns — so inside a hold the two agree; only its two edges differ): the start [on - H6_EDGE_S, on +
//   max(HEARD_SLACK_S, δ·share / (1 - share)) + H6_EDGE_S], δ = on - the member's last event before it (the file's time line
//   still calls it there while the time held is within heardRow's slack); the end [off - H6_EDGE_S, max(off +
//   HEARD_SLACK_S, its first event at or after off) + H6_EDGE_S] (the file needs an event after the release, its play fell
//   behind by the time held); and around each of its events inside the hold (HEAD 2026-11-24: a host command's, written with
//   the stopped play) [event - H6_EDGE_S, event + HEARD_SLACK_S + H6_EDGE_S]. A line elsewhere in a hold on one side only is a mismatch;
// - on: [on, on + H6_ON_S] — the member joins ToggleDelaySeconds (3 s) after "/ai on" plus the world load, then its first
//   event (session_start); before that event the file has no time line point for it. 120 s = the slack twice over that;
// - off: [off, off + HEARD_SLACK_S] — the database stops its audience at once (N1), the file only once its play is past the slack.
export const H6_ON_S = 120, H6_EDGE_S = 5;
const HOLD_ON_RE = /정지\(hold\) 켬/, HOLD_OFF_RE = /정지\(hold\) 끔/, ON_RE = /AI .+? 켜짐/, OFF_RE = /AI .+? 꺼짐/;
// store: the member's store (its time line); without it the hold edges are HEARD_SLACK_S wide
function holdWindows(notices, member, store = null) {
  const tl = store ? timeline(store) : [];
  const idx = (t) => { let lo = 0, hi = tl.length; while (lo < hi) { const m = (lo + hi) >> 1; if (tl[m].t <= t) lo = m + 1; else hi = m; } return lo; };   // first with t > t
  const share = HEARD_SLACK_SHARE / (1 - HEARD_SLACK_SHARE);
  const w = []; let open = null;
  // HEAD 2026-11-24: an event of the member inside its hold (a host command's: base_set …, written with the stopped play) makes
  // the file's time line call it there again for about the slack — [event - H6_EDGE_S, event + HEARD_SLACK_S + H6_EDGE_S]
  const inside = (a, b) => { for (let i = idx(a); i < tl.length && tl[i].t < b; i++) w.push([tl[i].t - H6_EDGE_S, tl[i].t + HEARD_SLACK_S + H6_EDGE_S]); };
  for (const h of [...(notices || [])].filter((x) => x && x.notice && x.noticeKind === 'command' && x.fromId === member).sort((a, b) => a.t - b.t)) {
    if (HOLD_ON_RE.test(h.text)) {
      if (open != null) continue;
      open = h.t;
      const i = idx(h.t), b = i > 0 ? tl[i - 1] : null;
      w.push([h.t - H6_EDGE_S, h.t + Math.max(HEARD_SLACK_S, b ? (h.t - b.t) * share : 0) + H6_EDGE_S]);
    } else if (HOLD_OFF_RE.test(h.text)) {
      if (open == null) continue;
      inside(open, h.t);
      open = null;
      let i = idx(h.t - 1e-9); const a = i < tl.length ? tl[i] : null;   // its first event at or after the release
      w.push([h.t - H6_EDGE_S, Math.max(h.t + HEARD_SLACK_S, a ? a.t : 0) + H6_EDGE_S]);
    }
    else if (ON_RE.test(h.text)) w.push([h.t, h.t + H6_ON_S]);
    else if (OFF_RE.test(h.text)) w.push([h.t, h.t + HEARD_SLACK_S]);
  }
  if (open != null) inside(open, Infinity);
  return w;
}
// whether a heard line said at t falls in one of this member's hold / on / off windows (notices: the chat file's command
// notices — store.heard().notices())
function heardNearHold(notices, member, t, store = null) { return t > 0 && holdWindows(notices, member, store).some(([a, b]) => t >= a && t <= b); }
// latest first by the file's own clock (t, the same for every member), the file's order on a tie
const heardOrder = (x, y) => y.h.t - x.h.t || y.n - x.n;
// a heard row in a when window: by its play (heardOf keeps only the lines said while it played — Q4)
const heardIn = (ctx, x, from, to) => x.play != null && x.play >= from && x.play <= to;

// the person a heard line is from / to: their shown name or member id (case does not matter); the host by its name
const heardFrom = (ctx, h, name) => { const n = lc(name), host = lc(ctx.store.meta().hostName); return h.notice ? false : h.host ? (!!n && (lc(h.from) === n || (n === host && (h.from === '호스트' || !h.from)) || n === '호스트')) : lc(h.from) === n || lc(h.fromId) === n; };
const heardTo = (h, name) => { const n = lc(name); return !h.host || h.notice ? false : h.toNames.some((x) => lc(x) === n) || h.to.some((x) => lc(x) === n); };
// a heard line's area: the biome of its tile's 16-tile cell as this character's own records give it (an estimate: the file
// has the tile only)
const areaCache = new WeakMap();
function cellAreas(store) {
  const rows = store.rows(), cached = areaCache.get(rows);
  if (cached?.n === rows.length) return cached.m;
  const m = new Map();
  for (const r of rows) if (r.cell && r.area) m.set(r.cell.join(','), r.area);
  areaCache.set(rows, { n: rows.length, m });
  return m;
}
const heardArea = (ctx, h) => (h.tile ? cellAreas(ctx.store).get(cellOf(h.tile[0], h.tile[1]).join(',')) || '' : '');
const heardRows = (ctx, pred) => (ctx.heard ? ctx.heard.list.filter((x) => pred(x.h, x)) : []);
// the game / command notices (EXTRA_KINDS) that pred keeps, latest first; kinds: which of them
const heardExtra = (ctx, pred, kinds = EXTRA_KINDS) => (ctx.heard ? ctx.heard.extra().filter((x) => kinds.includes(x.h.noticeKind) && pred(x.h, x)) : []);

// ---------------------------------------------------------------- names

const lc = (s) => String(s || '').toLowerCase();

const downFoes = (r) => (r.by ? (r.near ? [r.near] : r.by.filter((b) => b.kind === 'enemy' && b.key).map((b) => b.key)) : r.enemies || []);
const downFirst = (r) => (r.by ? (r.by[0]?.kind === 'enemy' ? r.by[0].key : undefined) : (r.enemies || [])[0]);

// 먹은음식-기억 (2026-11-12, HEAD decision after review 1): the mod writes every eat at once; meals are made here, when
// read — eats that follow each other within MEAL_GAP play seconds (any food), at most MEAL_SPAN from the first. Live
// 11-12 (4 characters, 28 eats): the bursts are healing in a fight (≤ 13 s between eats: Claude Mushroom, BombPepper,
// Mushroom within 5 s), lone eats are minutes apart. A list shows one line per meal (oneMeal); counts are per meal.
const MEAL_GAP = 30, MEAL_SPAN = 120;
const mealCache = new WeakMap();
export function mealsOf(store) {
  const rows = store.rows(), cached = mealCache.get(rows);
  if (cached?.n === rows.length) return cached;
  const eats = rows.filter((r) => r.kind === 'eat').sort((a, b) => a.play - b.play || a.id - b.id);
  const list = [], of = new Map();
  let cur = null;
  for (const r of eats) {
    // 반영 확인 R1: a new session opens a new meal (play goes on across sessions, a quit and rejoin is not one meal)
    if (!cur || r.sess !== cur.last.sess || r.play - (cur.last.play + cur.last.secs) > MEAL_GAP || r.play - cur.play0 > MEAL_SPAN) list.push(cur = { evs: [], play0: r.play });
    cur.evs.push(r); cur.last = r; of.set(r, cur);
  }
  for (const m of list) {
    const foods = new Map();
    for (const r of m.evs) for (const x of r.foods) { const k = `${x.key}|${x.var}`; if (foods.has(k)) foods.get(k).n += x.n; else foods.set(k, { ...x }); }
    m.foods = [...foods.values()]; m.n = m.foods.reduce((a, x) => a + x.n, 0); m.first = m.evs[0];
    m.secs = m.last.play + m.last.secs - m.play0; m.hunger = m.last.hunger;
  }
  const value = { n: rows.length, list, of };
  mealCache.set(rows, value);
  return value;
}

// ---------------------------------------------------------------- what a down took and what came back
// The mod's down_loss and down_back records joined to their down by its key ("<session>.<event>"). An opening without a key (the
// character had joined again since) belongs to the earlier loss at its grave's tile that held exactly the same things, when there is
// just one and no opening of it is known; else it stands alone. of: a record (down, down_loss, down_back) -> its joined one.
const lossCache = new WeakMap();
const sameCounts = (a, b) => { const k = Object.keys(a); return k.length === Object.keys(b).length && k.every((n) => a[n] === b[n]); };
export function lossesOf(store) {
  const rows = store.rows(), cached = lossCache.get(rows);
  if (cached?.n === rows.length) return cached;
  const of = new Map(), byDown = new Map(), byOpen = new Map(), losses = [];
  const opening = (t) => t.backs.find((b) => b.how === 'open');
  const make = () => ({ down: null, loss: null, backs: [] });
  const ofDown = (key) => { let t = byDown.get(key); if (!t) byDown.set(key, t = make()); return t; };
  for (const r of rows) {
    const key = `${r.sess}.${r.id}`;
    let t = null;
    if (r.kind === 'down') { t = ofDown(key); t.down = r; }
    else if (r.kind === 'down_loss') { t = r.down ? ofDown(r.down) : make(); t.loss = r; losses.push(t); }
    else if (r.kind === 'down_back') {
      if (r.down) t = ofDown(r.down);
      else if (r.open) t = byOpen.get(r.open);
      else if (r.how === 'open' && r.had && r.tile) {
        const like = losses.filter((x) => x.loss.grave && x.loss.lost && x.loss.tile?.join() === r.tile.join() && sameCounts(x.loss.lost, r.had));
        if (like.length === 1 && !opening(like[0])) t = like[0];
      }
      t ??= make();
      t.backs.push(r);
      if (r.how === 'open') byOpen.set(key, t);
    }
    if (t) of.set(r, t);
  }
  for (const t of of.values()) {
    if (t.back) continue;
    t.back = {};
    for (const b of t.backs) for (const [n, c] of Object.entries(b.back)) t.back[n] = (t.back[n] || 0) + c;
    const had = opening(t)?.had || t.loss?.lost;   // what there was to come back; null: not known
    t.rest = had ? Object.fromEntries(Object.entries(had).map(([n, c]) => [n, c - (t.back[n] || 0)]).filter(([, c]) => c > 0)) : null;
  }
  const value = { n: rows.length, of };
  lossCache.set(rows, value);
  return value;
}

// ---------------------------------------------------------------- what this character did with one player (호스트-기억)
// One graph, read by relation: the host's requests (their words -> the plan -> the result), things handed over, things
// done together (base, areas, bosses, following), talk, and fights grouped into episodes. Old logs (no recipient, no
// host name on orders) are linked through the host's name the fights recorded and the answer that set the goal.

const strip = (w) => String(w || '').replace(/\s*\([^)]*\)\s*$/, '').trim();
export const itemName = (s) => { const t = s == null ? '' : String(s); const i = t.indexOf('#v'); const n = i < 0 ? t : t.slice(0, i); return n === 'all' || n === 'ground' || n === 'null' ? '' : n; };

// a plan_result's goal text (the mod's PlanStep.Text joined by " → ": "farm HeartBerrySeed 18 rect:-18,-5,-12,1 mode=plant",
// "farm farm mode=harvest count=20", "farm rect:-18,-5,-12,1 mode=hoe count=18") -> [{do, item, count, where, mode}]. The where is the
// first plain word after do / item / count and before any key=value word.
export function planSteps(text) {
  const out = [];
  for (const st of String(text || '').split(/\s*→\s*/)) {
    const w = st.trim().split(/\s+/).filter(Boolean);
    if (!w.length || !/^[a-z_]+$/.test(w[0])) continue;
    const s = { do: w[0], item: '', count: 0, where: '', mode: '' };
    let i = 1, kv = false, second;
    if (w[i] && /^[A-Z][A-Za-z0-9_]*(#v\d+)?$/.test(w[i])) { s.item = itemName(w[i]); i++; if (w[i] && /^\d+$/.test(w[i])) { s.count = +w[i]; i++; } }
    for (; i < w.length; i++) {
      const m = w[i].match(/^([a-z_]+)=(.*)$/);
      if (m) { kv = true; if (m[1] === 'mode') s.mode = m[2]; else if (m[1] === 'second') second = itemName(m[2]); else if (m[1] === 'count') s.count = parseInt(m[2], 10) || s.count; continue; }
      if (!kv && !s.where) s.where = w[i];
    }
    if (s.do === 'cook' && s.mode === 'put' && second) s.second = second;
    out.push(s);
  }
  return out;
}

export const observedCount = (v) => Number.isInteger(v) && v >= 0 && v <= 0x7fffffff;

// A blocked step that never started can have a positive got calculated against -1.
export function measuredGot(u) {
  if (!observedCount(u.got) || u.start === -1) return null;
  if (/^(gather|craft):/.test(u.key) && !observedCount(u.start)) return null;
  return u.got;
}

const withHas = (r, name) => (r.with || []).some((w) => lc(strip(w)) === lc(name));
const keyHas = (r, name) => r.keys.some((k) => k.startsWith('p:') && lc(k.slice(2)) === lc(name));
const givesIn = (goal) => [...String(goal || '').matchAll(/give\s+(\S+)\s+\d+\s+([^\s→]+)/g)].map((m) => [m[1], m[2]]);
const EPISODE_GAP = 300;   // play seconds between two fights that still make one episode

// An instruction -> the answers that took it up -> the goals those answers set, with their results. One rule for the
// about-player query (playerRelations) and for the fact lines of prompt selection (select-retrieve.mjs orderInGraph).
// of(g): g = {text, orders (the order events of one instruction, oldest first), cmd (a /ai goal instruction)}.
export function orderLinker(store) {
  const planBy = new Map();
  for (const r of store.rows()) if (r.kind === 'plan_result' && r.report != null) { const k = `${r.sess}#${r.report}`; if (!planBy.has(k)) planBy.set(k, []); planBy.get(k).push(r); }
  const runReport = (u) => { const m = String(u.srcRaw || '').match(/#(\d+)$/); return m ? `${u.sess}#${m[1]}` : null; };
  const runs = [...store.runs()];
  const of = (g) => {
    const took = new Set(g.orders.filter((o) => o.now === '따름' && o.report != null).map((o) => `${o.sess}#${o.report}`));
    const plans = [...took].flatMap((k) => planBy.get(k) || []).filter((p) => p.result === 'accepted' && p.goal);
    // a /ai goal instruction's own goal run (source host, review S1, re-review R1): it started when the order first
    // became 따름; an order made as 따름 (no such event) has the run that ended when the order's state first changed.
    // The item in the words ("나무(Wood) 3개") must be the run's. Back-to-back goals do not take each other's runs.
    const item = (g.text.match(/\(([A-Za-z0-9_]+)\)/) || [])[1] || '';
    const fol = g.orders.find((o) => o.now === '따름'), first = g.orders[0];
    const ofCmd = (u) => g.cmd && u.source === 'host' && u.sess === first.sess && (!item || u.item === item)
      && (fol ? Math.abs(u.play0 - fol.play) <= 5 : Math.abs(u.play1 - first.play) <= 5);
    const rs = runs.filter((u) => took.has(runReport(u)) || ofCmd(u)).sort((a, b) => a.play1 - b.play1);
    return { took, plans, rs };
  };
  return { planBy, runReport, runs, of };
}

// I1 (2026-11-12): the attempts set while an instruction was being followed. An instruction followed (따름) stays the
// character's task until it ends (끝남·막힘·멈춤 …); the answers after the first one (plan_done: the last goal ended, set
// the next) carry no order event, so the report link of orderLinker reaches only the first answer's goals (기억 점검:
// 구리 풀세트 3/32). Here an LLM-set attempt (source_raw llm…#N) that began inside the span of exactly one followed
// instruction of its session belongs to it. Two instructions followed at once: the attempt gets none (a missing link is
// better than a wrong one). /ai goal instructions keep orderLinker's own link. Returns
// {byRun: run -> {key (sess|text), fol (the 따름 event that opened the span)}, byGroup: key -> [runs]}.
export function orderChains(store, linker = null) {
  const groups = new Map();
  for (const r of store.rows()) if (r.kind === 'order' && !/^\/ai goal\b/.test(r.text)) {
    const k = `${r.sess}|${r.text}`;
    if (!groups.has(k)) groups.set(k, []);
    groups.get(k).push(r);
  }
  const spans = [];   // {key, sess, a, b, fol}
  // 검수 1-1: only an instruction that itself set goals (orderLinker: a goal set in the report that followed it) opens a
  // span — words followed without a goal of their own ("@Gemini", a font test) do not take the attempts after them
  const L = linker || orderLinker(store);
  // Without /ai goal, L.of(g).rs is nonempty exactly when a followed report set a run.
  const reports = new Set(L.runs.map(L.runReport));
  for (const [key, os] of groups) {
    if (!os.some(o => o.now === '따름' && o.report != null && reports.has(`${o.sess}#${o.report}`))) continue;
    let open = null;
    for (const o of [...os].sort((x, y) => x.play - y.play || x.id - y.id)) {
      if (o.now === '따름') { if (!open) open = { key, sess: o.sess, a: o.play, b: Infinity, fol: o }; }
      else if (open) { open.b = o.play; spans.push(open); open = null; }
    }
    if (open) spans.push(open);
  }
  const startOf = new Map();
  for (const r of store.rows()) if (r.kind === 'goal_start' && r.run && !startOf.has(r.run)) startOf.set(r.run, r.play);
  const byRun = new Map(), byGroup = new Map();
  if (!spans.length) return { byRun, byGroup };
  for (const u of store.runs()) {
    if (!/^llm.*#\d+$/.test(String(u.srcRaw || ''))) continue;
    const s = startOf.get(u.run) ?? u.play0;
    if (!Number.isFinite(s) || !(s > 0)) continue;
    const hit = spans.filter((p) => p.sess === u.sess && s >= p.a && s < p.b);   // 검수 1-1: an attempt begun as it ended is not its
    const ks = new Set(hit.map((p) => p.key));
    if (ks.size !== 1) continue;
    const p = hit[0];
    byRun.set(u.run, { key: p.key, fol: p.fol });
    if (!byGroup.has(p.key)) byGroup.set(p.key, []);
    byGroup.get(p.key).push(u);
  }
  return { byRun, byGroup };
}

// Detailed recall sees only the visible contiguous part of a join. The same process may
// leave and re-enter with the same sess. A closing order is still on the old side.
export function queryOrders(store, linker) {
  const groups = new Map(), section = new Map(), owner = new Map();
  let part, prev;
  for (const r of store.rows()) {
    const joined = !prev || prev.sess !== r.sess || prev.id >= r.id || prev.kind === 'session_end' || r.kind === 'session_start';
    if (joined || prev.id + 1 !== r.id) {
      part = { join: joined ? r : part.join, ids: new Map(), legacy: new Map(), follows: new Map() };
    }
    prev = r;
    section.set(r, part);
    if (r.kind !== 'order') continue;
    const old = part.legacy.get(r.text);
    // A join-end id was written even when the original instruction had no id.
    let g = r.oid ? part.ids.get(r.oid) : old;
    if (!g && r.atEnd && old?.orders.at(-1).now === r.was) g = old;
    if (!g || (!r.oid && (r.was === '받음' || g.orders.at(-1).now !== r.was))) {
      g = { text: r.text, orders: [], cmd: /^\/ai goal\b/.test(r.text), plans: [], rs: [], chained: 0 };
      groups.set(r.id, g);
      if (r.oid) part.ids.set(r.oid, g);
      else part.legacy.set(r.text, g);
    }
    const last = g.orders.at(-1);
    if (r.oid === null || (last && (last.now !== r.was || last.text !== r.text || (last.host && r.host && last.host !== r.host)))) g.conflict = true;
    g.orders.push(r);
    owner.set(r, g);
    if (r.now === '따름' && r.report != null) {
      if (!part.follows.has(r.report)) part.follows.set(r.report, []);
      part.follows.get(r.report).push(r);
    }
  }
  const commands = new Map();
  for (const g of groups.values()) {
    const first = g.orders[0];
    if (g.cmd) {
      for (const u of linker.of(g).rs) if (!linker.runReport(u)) {
        if (!commands.has(u.run)) commands.set(u.run, []);
        commands.get(u.run).push(g);
      }
    }
    for (const o of g.orders) if (o.now === '따름' && o.report != null) {
      const ps = (linker.planBy.get(`${o.sess}#${o.report}`) || []).filter(p => section.get(p) === section.get(first));
      if (ps.length === 1 && ps[0].result === 'accepted' && ps[0].decision === 'set' && ps[0].goal && !g.plans.includes(ps[0])) g.plans.push(ps[0]);
    }
  }
  return { groups, section, owner, commands };
}

export function playerRelations(ctx, name, links = null, visible = null) {
  const store = ctx.store, host = store.meta().hostName, isHost = !!name && !!host && lc(name) === lc(host), pk = `p:${name}`;
  // a name as a record wrote it: "host"/"호스트" is the host; case does not matter (the game's recipient match, review F2)
  const same = (w, n) => { w = String(w || '').trim(); if (/^(host|호스트)$/i.test(w)) w = host; return !!w && lc(w) === lc(n); };
  const L = links?.linker || orderLinker(store), { planBy, runReport, runs } = L;
  const recipient = (u) => {
    if (links && !String(u.key).startsWith('give:')) return '';
    if (u.to) return u.to;
    if (!String(u.key).startsWith('give:')) return '';
    // A plan can give the same item to different people. Only the single
    // step matched to this run can supply a missing recipient during recall.
    if (links) {
      const step = links.step.get(u.run);
      if (step?.do !== 'give' || (visible && (!visible(links.starts.get(u.run)) || !visible(links.plan.get(u.run))))) return '';
      return step.where;
    }
    for (const p of planBy.get(runReport(u)) || []) for (const [it, who] of givesIn(p.goal)) if (it === u.item) return who;
    return '';
  };

  // 부탁받은 일: one row per instruction (same words in one session), with the answers that took it up and their goals
  const ask = [], answered = [];
  const usedRuns = new Set();
  if (isHost) {
    const groups = links?.groups || new Map();
    if (!links) for (const r of store.rows()) if (r.kind === 'order' && (!r.host || same(r.host, name))) {
      const k = `${r.sess}|${r.text}`;
      if (!groups.has(k)) groups.set(k, { text: r.text, orders: [], cmd: /^\/ai goal\b/.test(r.text) });
      groups.get(k).orders.push(r);
    }
    const CH = links ? null : orderChains(store);
    for (const [gk, g] of groups) {
      if (g.orders.some(o => o.host && !same(o.host, name))) continue;
      // I2 (2026-11-12): words only answered (받음→답함, a question or small talk) were not a request: they stay under
      // 나눈 말 (the host's chat line), not 부탁받은 일.
      // 검수 1-6: an older record without the host's chat lines (1109-a66) keeps the words as the order line under 나눈 말
      if (!g.cmd && g.orders.every((o) => o.now === '답함')) { answered.push(g); continue; }
      const { plans, rs } = links ? g : L.of(g);
      // I1: and the attempts set while it was being followed
      const more = (CH?.byGroup.get(gk) || []).filter((u) => !rs.includes(u));
      const all = more.length ? [...rs, ...more].sort((a, b) => a.play1 - b.play1) : rs;
      all.forEach((u) => usedRuns.add(u.run));
      g.candidates?.forEach(u => usedRuns.add(u.run));
      ask.push({ play: Math.max(...g.orders.map((o) => o.play)), g, plans, rs: all, chained: links ? g.chained : more.length,
        ...(g.candidates?.length ? { candidates: g.candidates } : {}) });
    }
    for (const u of runs) if (u.source === 'host' && !usedRuns.has(u.run)) ask.push({ play: u.play1, direct: u });
  }
  // 주고받은 것
  const give = runs.filter((u) => same(recipient(u), name)).map((u) => ({ play: u.play1, u }));
  // 함께 한 일
  const together = [];
  for (const r of store.rows()) {
    if (r.kind === 'base_set' && ((isHost && (r.by === '호스트' || same(r.host, name))) || withHas(r, name))) together.push({ play: r.play, r, what: isHost && (r.by === '호스트' || same(r.host, name)) ? `${name}가 기지를 정해 줌` : '기지를 정할 때 곁에 있었음' });
    else if ((r.kind === 'area_enter' || r.kind === 'boss_seen' || r.kind === 'boss_kill') && withHas(r, name)) together.push({ play: r.play, r });
  }
  for (const u of runs) if (u.key === 'follow' && (u.to ? same(u.to, name) : isHost)) together.push({ play: u.play1, u, what: `${name}를 따라다님` });
  // 나눈 말
  // the host's words that were an instruction are shown once, under 부탁받은 일 (review S5)
  const asked = ask.filter((a) => a.g).map((a) => ({ sess: a.g.orders[0].sess, t: a.g.text.replace(/…$/, '') }));
  const wasAsked = (r) => asked.some((x) => x.sess === r.sess && (x.t === r.text || (x.t.length >= 100 && r.text.startsWith(x.t))));
  const talk = store.rows().filter((r) => r.kind === 'chat' && ((r.role === 'host' && same(r.from, name) && !wasAsked(r)) || (r.role !== 'host' && (keyHas(r, name) || same(r.host, name) || (r.to || []).some((t) => same(t, name)))))).map((r) => ({ play: r.play, r }));
  // 검수 1-6: answered-only words whose host chat line is not in the record (older records): the order line stands for them
  for (const g of answered) { const o = g.orders[0]; if (!store.rows().some((r) => r.kind === 'chat' && r.role === 'host' && r.sess === o.sess && r.text === o.text)) talk.push({ play: o.play, r: o }); }
  // 함께 싸움, grouped into episodes
  const fights = store.rows().filter((r) => r.kind === 'fight' && (keyHas(r, name) || withHas(r, name))).sort((a, b) => a.play - b.play || a.id - b.id);
  const episodes = [];
  for (const f of fights) {
    const last = episodes.at(-1);
    if (last && f.play - last.at(-1).play <= EPISODE_GAP) last.push(f); else episodes.push([f]);
  }
  const byNew = (a, b) => b.play - a.play;
  // what fell out of this person's grave and was picked up: with 이 사람을 다룬 기록
  const ofGrave = store.rows().filter((r) => r.kind === 'item_from' && r.from.k === 'grave' && keyHas(r, name));
  // 곁에 있던 일: the records that say this person was near, but those shown above and those of its grave
  const shown = new Set([...[...together, ...talk].map((x) => x.r), ...ofGrave]);
  const beside = store.rows().filter((r) => r.kind !== 'fight' && r.kind !== 'base_set' && !shown.has(r) && withHas(r, name)).map((r) => ({ play: r.play, r }));
  // 곁에서 한 일: the attempts at whose end this person was near (detailed recall, a store that has the people near)
  const nearKept = !!links && !!store.hasNearby?.();
  const near = nearKept ? runs.filter((u) => store.nearby(u.run)?.names.some((w) => same(strip(w), name))).map((u) => ({ play: u.play1, u })) : [];
  // the old boss fights that may have been together: counted only
  const unsure = fightsUnsure(store).filter((r) => r.unsure.with.some((w) => same(strip(w), name)));
  const all = [...ask, ...give, ...together, ...talk, ...near, ...beside, ...ofGrave].map((x) => x.play).concat(fights.map((f) => f.play));
  // 이 사람을 다룬 기록: what an answer marked as about this person (d.about p:<name>) — the say, the instruction change and
  // the decision alike, none of them counted as talk with the person. A line already under 나눈 말 is not shown twice.
  const inTalk = new Set(talk.map((x) => x.r));
  const marked = [...store.rows().filter((r) => (r.about || []).some((k) => k.startsWith('p:') && lc(k.slice(2)) === lc(name)) && !inTalk.has(r)), ...ofGrave].map((r) => ({ play: r.play, r }));
  return { name, isHost, ask: ask.sort(byNew), give: give.sort(byNew), together: together.sort(byNew), talk: talk.sort(byNew), fights, episodes: episodes.reverse(), marked: marked.sort(byNew), near: near.sort(byNew), nearKept, beside: beside.sort(byNew), unsure, last: all.length ? Math.max(...all) : -1 };
}

// The goal attempt going on when play time `at` came: one attempt runs at a time, so the latest start before `at`; none
// when that attempt had ended by then (검수 1 S1: an older start without an end is never reached past a later one).
function goalAt(ctx, at) {
  let last = null;
  for (const r of ctx.store.rows()) if (r.kind === 'goal_start' && r.run && r.play < at && (!last || r.play > last.play)) last = r;
  const u = last && ctx.store.run(last.run);
  return last && !(u && u.play1 < at) ? last : null;
}

// A boss fight written without the tile it was fought on: the record ran on after the boss was left, so its place, the
// people in it and its length are not the fight's.
export const oldBossFight = (e) => e.kind === 'fight' && !!e.d?.boss && !Array.isArray(e.d.tile);
export const fightsUnsure = (store) => store.rows().filter((r) => r.unsure);

export function placeOf(store, r) {
  if (r.unsure) return null;
  if (r.cell) return { cell: r.cell, tile: r.tile, area: r.area, est: false };
  if (!r.run) return null;
  const l = store.byRun(r.run);
  let best = null, bd = Infinity;
  for (const o of l) { const dd = Math.abs(o.id - r.id) - (o.tile ? 0.5 : 0); if (o.cell && o !== r && dd < bd) { bd = dd; best = o; } }   // nearest by id, an exact tile wins a tie
  return best ? { cell: best.cell, tile: best.tile, area: best.area, est: true } : null;
}

export function areaOf(store, r) {
  if (r.area) return { area: r.area, est: false };
  const p = store.place(r), a = p?.area || (r.cell && cellAreas(store).get(r.cell.join(',')));   // else the area its 16-tile cell has in this character's records
  return a ? { area: a, est: true } : null;
}

export { JOSA, TALK_KINDS, cellCenter, cellOf, distToCell, downFirst, downFoes, goalAt, heardArea, heardExtra, heardFrom, heardIn, heardNearHold, heardOrder, heardRow, heardRows, heardTo, lc, playAt, roundEven, squash, strip };

export function hostName(frequencies) {
  let best = '', n = 0;
  for (const [k, v] of frequencies) if (v > n) { best = k; n = v; }
  return best;
}

export const dist = (xy, x, y) => Math.hypot(x - xy[0], y - xy[1]);
export const byDist = (xy) => (a, b) => dist(xy, a.x, a.y) - dist(xy, b.x, b.y) || a.x - b.x || a.y - b.y;
