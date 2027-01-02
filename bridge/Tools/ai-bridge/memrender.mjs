import * as kg from '../knowledge/kg.mjs';
import { displayKo } from './item-names.mjs';
import { BIOME_KO, LINKS, byDist, cellCenter, dist, measuredGot, observedCount, playAt, strip } from './memderive.mjs';
import { isInBaseBounds } from './stock.mjs';

// Importance of an event kind for the index and the order of results (design 4.1: downs first).
// session_end (접속 끝 지시 처리, 2026-11-15): the join's boundary, in the index only while the bridge's lastJoinOrders is on
const IMP = { down: 10, boss_kill: 9, boss_seen: 7, boss_left: 5, boss_absent: 5, down_loss: 4, down_back: 4, item_from: 2, fight: 4, goal_end: 3, area_enter: 2, base_set: 5, item_first: 2, plan_result: 1, goal_start: 1, goal_continue: 0.5, eat: 0.5, back_up: 0.3, session_start: 0, session_end: 0 };
const HALF_LIFE = 3 * 3600;   // play seconds

export function ago(now, play) {
  const s = Math.max(0, now - play);
  if (s < 90) return '방금';
  if (s < 5400) return `${Math.round(s / 60)}분 전`;
  return `${(s / 3600).toFixed(1)}시간 전`;
}

// ---------------------------------------------------------------- 기억 SQLite B12 memTime (design-v3 3.5; v2 4.4 C6~C8; v1 11)
// ctx.memTime === true (the bridge setting memTime, plan.mjs; never set otherwise): real times beside the play ones. Off:
// none of the helpers below is reached, every byte as before. now = the decision's receive time ctx.recvAt (ms; a context
// without one — the memgraph CLI, a replay — the clock now). U1·U3: "오늘 13:45" / "어제 23:10" / "11/14 20:05" by the
// bridge PC's local midnight; no time (0, missing) -> ''.
export const timeOn = (ctx) => ctx?.memTime === true;
export const nowMs = (ctx) => (Number.isFinite(ctx?.recvAt) && ctx.recvAt > 0 ? ctx.recvAt : Date.now());
const p2 = (n) => String(n).padStart(2, '0');
const dayStart = (ms) => { const d = new Date(ms); d.setHours(0, 0, 0, 0); return d.getTime(); };
const prevDay = (ms) => { const d = new Date(dayStart(ms)); d.setDate(d.getDate() - 1); return d.getTime(); };
export function clockU1(unix, now) {
  if (!(unix > 0)) return '';
  const ms = unix * 1000, d = new Date(ms), hm = `${p2(d.getHours())}:${p2(d.getMinutes())}`, day = dayStart(ms);
  if (day === dayStart(now)) return `오늘 ${hm}`;
  if (day === prevDay(now)) return `어제 ${hm}`;   // by the calendar (a 23- or 25-hour day keeps its name)
  return `${d.getMonth() + 1}/${d.getDate()} ${hm}`;
}
// the absolute form of a time (the index head's now, a t range's ends): "11/16 13:45"; withDay: "11/16(월) 13:45"
const WEEK_KO = ['일', '월', '화', '수', '목', '금', '토'];
export function clockAbs(unix, withDay = false) {
  const d = new Date(unix * 1000);
  return `${d.getMonth() + 1}/${d.getDate()}${withDay ? `(${WEEK_KO[d.getDay()]})` : ''} ${p2(d.getHours())}:${p2(d.getMinutes())}`;
}
// 기억고침묶음 1 (사용자 결정 2026-11-25: "몇분 전 같은 기록을 절대시각 기준으로 현재기준으로 자동 수정해서 붙이는건" → 꼴 1번):
// while memTime is on a line carries ONE time, by the real clock — today "방금" / "83분 전" / "3시간 전" (from the real now),
// yesterday "어제 23:10", before "11/14 20:05" (the U1 forms of clockU1). The play time "N분 전" beside it is gone. A record
// without a real time (t 0): its play time as before ("83분 전" of play, nothing added). Off: never reached.
export function clockRel(unix, now) {
  if (!(unix > 0)) return '';
  if (dayStart(unix * 1000) !== dayStart(now)) return clockU1(unix, now);
  const s = Math.max(0, now / 1000 - unix);
  return s < 90 ? '방금' : s < 5400 ? `${Math.round(s / 60)}분 전` : `${Math.round(s / 3600)}시간 전`;
}
// the time of a line: memTime on and the real time known — clockRel; else the play time as before (ago)
const atTime = (ctx, unix, play) => (timeOn(ctx) && unix > 0 ? clockRel(unix, nowMs(ctx)) : ago(ctx.play, play));
// the real time of a play second (B12 unixAtPlay, moved here): the event at that play (else the latest before it) and the
// play since; 0 when no event before it has a time. By a binary search over the timed events in play order (cached per rows)
const playLines = new WeakMap();
export function realAtPlay(ctx, play) {
  const rows = ctx.store.rows(); let hit = playLines.get(rows);
  if (!hit || hit.n !== rows.length) { hit = { n: rows.length, tl: rows.filter((r) => r.t > 0 && !r.late).sort((a, b) => a.play - b.play) }; playLines.set(rows, hit); }
  const tl = hit.tl; let lo = 0, hi = tl.length;   // first index with play > the play asked
  while (lo < hi) { const m = (lo + hi) >> 1; if (tl[m].play <= play) lo = m + 1; else hi = m; }
  const b = lo > 0 ? tl[lo - 1] : null;
  return b ? b.t + (play - b.play) : 0;
}
// 기억고침묶음 1: a time known by its play second only (a row head "- 83분 전", a group's span, the last time of a kind):
// memTime on — its real time by realAtPlay (clockRel), so every "N분 전" of one result is on one clock; off / not known: ago
const atPlay = (ctx, play) => { if (!timeOn(ctx)) return ago(ctx.play, play); const u = realAtPlay(ctx, play); return u > 0 ? clockRel(u, nowMs(ctx)) : ago(ctx.play, play); };
// month/day -> the local midnight (ms) of the latest such day not after now's day; null for no such date (2/30)
export function yearDate(mo, da, now) {
  if (!(Number.isInteger(mo) && Number.isInteger(da) && mo >= 1 && mo <= 12 && da >= 1 && da <= 31)) return null;
  const y0 = new Date(now).getFullYear(), today = dayStart(now);
  for (let y = y0; y >= y0 - 4; y--) {
    const d = new Date(y, mo - 1, da);
    if (d.getMonth() !== mo - 1 || d.getDate() !== da) continue;   // 2/29 of a common year: the leap year before
    if (d.getTime() <= today) return d.getTime();
  }
  return null;
}

// "3분 전" for a unix time of the memory files ('때 모름' when not written, '기록을 시작하기 전' before the first event)
// (기억고침묶음 1: memTime on — the unix time itself by the real clock, clockRel)
const unixAgo = (ctx, unix) => { if (timeOn(ctx) && unix > 0) return clockRel(unix, nowMs(ctx)); const p = playAt(ctx, unix); return !p ? '때 모름' : p.before ? '기록을 시작하기 전' : ago(ctx.play, p.play); };
// "직접 본 적 있음(처음 약 17분 전) · 가방에 든 적 없음" for an o: key in known.json, '' when neither.
// 검수 1 F3: a creature (game type Creature / role creature) gets the seen part only — no bag part, and no "어디서 봤는지는
// 남지 않음": its fights and downs below carry their tiles.
const isCreature = (ctx, k) => { const n = ctx.game?.nodes[k]; return !!n && (n.type === 'Creature' || (n.role || []).includes('creature')); };
// 희귀 자연 채집물 (2026-11-23): places — for a kind whose places the memory keeps (memquery findPlaces), how many are
// remembered now; undefined / null (every other kind, an older memory file, the spatial links off): the tail as before
export function knownNote(ctx, k, places) {
  const base = knownBase(ctx, k);
  if (!base || isCreature(ctx, k)) return base;
  const tail = places == null ? firstSeenPlaces(ctx, k) : places > 0 ? `본 자리 ${places}곳 기억(아래 지금 기억)` : '기억한 자리 0곳(다시 보면 자리를 기억함)';
  return tail ? `${base} — ${tail}` : base;
}
// The memory keeps when a thing was first seen, not where: where this character itself was in its nearest records before
// and after that. A record of another place than its own (a base, an avoided zone, a target, a boss's tile) does not count.
const NOT_MY_PLACE = ['base_set', 'avoid_set', 'avoid_clear', 'act', 'boss_seen', 'boss_kill', 'boss_left', 'boss_absent', 'down_loss', 'down_back', 'item_from'];
export function firstSeenPlaces(ctx, k) {
  const known = ctx.store?.known() ?? ctx.known, id = +k.slice(2), u = known?.seen?.get(id) ?? known?.held?.get(id);
  if (!(u > 0)) return '';
  let a = null, b = null;
  for (const r of ctx.store.rows()) {
    if (!(r.t > 0) || !r.cell || r.unsure || r.late || (r.tile && NOT_MY_PLACE.includes(r.kind))) continue;
    if (r.t <= u) { if (!a || r.t >= a.t) a = r; } else if (!b || r.t < b.t) b = r;
  }
  const one = (r) => `${gapText(r.t - u)} ${tileText(r)} [e:${r.id}]`;
  return a || b ? `처음 본 때 앞뒤 내 자리: ${[a, b].filter(Boolean).map(one).join(' · ')}` : '';
}
// seconds between two records: "3초 전", "22초 뒤", "4시간 전"
export function gapText(s) {
  const n = Math.abs(s);
  return `${n < 90 ? `${Math.round(n)}초` : n < 5400 ? `${Math.round(n / 60)}분` : n < 172800 ? `${Math.round(n / 3600)}시간` : `${Math.round(n / 86400)}일`} ${s <= 0 ? '전' : '뒤'}`;
}
// the seen / held part alone ('' when neither; a creature: the seen part only)
export function knownBase(ctx, k) {
  const known = ctx.store?.known() ?? ctx.known;
  if (!known?.seen || !/^o:\d+$/.test(k)) return '';
  const id = +k.slice(2), s = known.seen.get(id), h = known.held.get(id);
  if (s == null && h == null) return '';
  const when = (u) => { if (timeOn(ctx) && u > 0) return `처음 ${clockRel(u, nowMs(ctx))}`; const p = playAt(ctx, u); return !p ? '때 모름' : p.before ? '기록을 시작하기 전부터' : `처음 약 ${ago(ctx.play, p.play)}`; };   // (기억고침묶음 1: memTime on — the real time)
  if (isCreature(ctx, k)) return `직접 본 적 있음(${when(s ?? h)})`;
  return `직접 본 적 있음(${when(s ?? h)}) · ${h != null ? `가방에 든 적 있음(${when(h)})` : '가방에 든 적 없음'}`;
}

const NOTICE_KO = { say: '모드 알림', error: '모드 오류', status: '모드 상태', command: '명령 대답', game: '게임 알림' };

// "11-15 15:40" of the line's local clock (the file always has it; the unix t when not)
const clockShort = (h) => { const m = /^\d{4}-(\d\d)-(\d\d)T(\d\d):(\d\d)/.exec(h.clock); if (m) return `${m[1]}-${m[2]} ${m[3]}:${m[4]}`; if (!(h.t > 0)) return '시각 모름'; const d = new Date(h.t * 1000), p = (n) => String(n).padStart(2, '0'); return `${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`; };
// "12분 전(11-15 15:40)": its play clock and the real one. Q4 (user decision 2026-11-23): heardOf keeps only the lines said
// while it was in the world (a play on its clock), so no "내가 월드에 없던 때" / "기록을 시작하기 전" line is shown
// B12 D8 (memTime on): the real time (its unix t, else the line's local clock). 기억고침묶음 1: one time — "12분 전" / "어제
// 23:10" / "11/14 20:05" by the real clock (clockRel); a line whose real time is not known: "12분 전(시각 모름)" as before
const heardWhen = (ctx, x) => { if (!timeOn(ctx)) return `${ago(ctx.play, x.play)}(${clockShort(x.h)})`; const u = heardUnix(x.h); return u > 0 ? clockRel(u, nowMs(ctx)) : `${ago(ctx.play, x.play)}(시각 모름)`; };
export function heardUnix(h) {
  let u = h.t > 0 ? h.t : 0;
  // the line's clock: with its offset when it has one ("…+09:00"), else read as this PC's local time (review-7 사5)
  if (!u && /^\d{4}-\d\d-\d\dT\d\d:\d\d/.test(h.clock || '')) { const p = Date.parse(h.clock); if (Number.isFinite(p)) u = p / 1000; }
  return u;
}
// Every record line (event, attempt, heard line, meal) goes through here: while runQueries runs, ctx._mark writes the record's
// real time, its id (an attempt: that of its end event) and, for a failure record, its event id around the text; runQueries takes
// them off again (items). Else the text itself.
const mark = (ctx, text, t, id = '', fail = 0) => (ctx._mark ? ctx._mark(text, t, id, fail) : text);
function heardLine(ctx, x) { return mark(ctx, heardLine0(ctx, x), heardUnix(x.h), `h:${x.h.id}`); }
function heardLine0(ctx, x) {
  const h = x.h, host = ctx.store.meta().hostName;
  // one line each (a B1 section entry): a line break in the words is shown as " / "
  const said = h.text.replace(/\s*[\r\n]+\s*/g, ' / ');
  const to = h.toAll ? '모두' : h.toNames.length ? h.toNames.join('·') : h.to.join('·');
  // a notice: its kind (v2 notice_kind; the game's with its type), and the member it was about when it was a member's
  if (h.notice) {
    const kind = [h.noticeKind ? NOTICE_KO[h.noticeKind] || h.noticeKind : '', h.gameType, h.fromId && h.fromId !== 'mod' && h.fromId !== 'game' && h.fromId !== 'host' ? h.from || h.fromId : ''].filter(Boolean).join(', ');
    return `[h:${h.id}] ${heardWhen(ctx, x)} 채팅창 알림${kind ? `(${kind})` : ''}: "${said}"${to ? ` (${to}에게)` : ''}${h.tile ? ` 자리 타일 ${h.tile.join(',')}` : ''} (게임·모드가 보인 글, 사람의 말 아님)`;
  }
  const who = h.host ? `${h.from && h.from !== '호스트' ? h.from : host || '호스트'}(호스트)가 ${to ? `${to}에게 한 말` : '한 말(아무도 부르지 않음)'}` : `${h.from || h.fromId || '?'}가 한 말`;
  const note = x.toMe ? '나도 불렀지만 내 기록에는 없는 말 — 나에게 전해지지 않았을 수 있음' : h.host ? (to ? '다른 멤버에게 한 말, 나에게 한 지시 아님' : '채팅창에 한 말, 나를 부르지 않음 — 나에게 한 지시 아님') : '다른 멤버의 말';
  return `[h:${h.id}] ${heardWhen(ctx, x)} ${who}: "${said}"${h.tile ? ` 말한 자리 타일 ${h.tile.join(',')}` : ''} (${note})`;
}
const HEARD_HEAD = '내가 듣기만 한 월드 대화 — 나눈 말·받은 지시 아님, 관찰 아님';
const NOTICE_HEAD = '게임·모드가 채팅창에 보인 글, 사람의 말 아님';
// The heard lines as sections: one of the people's lines (들은 말) and, after it, one of the notices
// among them (채팅창 알림: the game's / the mod's lines in the chat window) — a "[…]" header and one "- [h:…] …" entry per line
function heardParts(ctx, what, rows, order) {
  const one = (fam, rs, head) => (rs.length ? sec(`${fam} · ${what} ${rs.length}(${head}, ${order})`, rs.map((x) => heardLine(ctx, x))) : []);
  return [...one('들은 말', rows.filter((x) => !x.notice), HEARD_HEAD), ...one('채팅창 알림', rows.filter((x) => x.notice), NOTICE_HEAD)];
}
const heardSection = (ctx, what, rows) => heardParts(ctx, what, rows, '최근 것부터');
const heardWindow = (ctx, rows) => heardParts(ctx, '이 구간', rows, '시간순');   // a time window's (oldest first)

export function objName(ctx, k) {
  if (k.startsWith('n:')) return k.slice(2);
  const n = ctx.game?.nodes[k];
  if (!n) return k;
  return n.ko ? `${n.ko}(${n.name})` : n.name;
}
const areaName = (a) => (BIOME_KO[a] ? `${BIOME_KO[a]}·${a}` : a);
const keyName = (ctx, k) => (k.startsWith('o:') || k.startsWith('n:') ? objName(ctx, k) : k.startsWith('area:') ? areaName(k.slice(5)) : k.startsWith('p:') ? k.slice(2) : k);

const lv = (c) => (c ? `무기 Lv${c.w ?? '?'}·방어구 Lv${c.a ?? '?'}·최대 체력 ${c.hp ?? '?'}` : '모름');
// a fight's conditions are read when its record closes, some seconds after it was last engaged
const condWhen = (c) => (c.late > 0 ? `싸움이 멎고 ${c.late}초 뒤` : '그때');
function diff(then, now) {
  if (!then) return '그때 조건 모름';
  const r = [];
  const p = (lab, a, b) => (a != null && a >= 0 && b != null && b >= 0 && a !== b ? `${lab} ${a}(지금 ${b})` : a != null && a >= 0 ? `${lab} ${a}` : null);
  const w = p('무기 Lv', then.w, now?.w), a = p('방어구 Lv', then.a, now?.a);
  if (w) r.push(w.replace('Lv ', 'Lv')); if (a) r.push(a.replace('Lv ', 'Lv'));
  if (then.hp > 0) r.push(now?.hp > 0 && Math.abs(now.hp - then.hp) >= Math.max(10, then.hp / 10) ? `최대 체력 ${then.hp}(지금 ${now.hp})` : `최대 체력 ${then.hp}`);
  return r.length ? `${condWhen(then)} ${r.join('·')}` : '그때 조건 모름';
}
function diffShort(then, now) {
  if (!then) return '그때 조건 모름';
  const r = [];
  if (then.w >= 0 && now?.w >= 0 && then.w !== now.w) r.push(`무기 Lv${then.w}(지금 ${now.w})`);
  if (then.a >= 0 && now?.a >= 0 && then.a !== now.a) r.push(`방어구 Lv${then.a}(지금 ${now.a})`);
  if (then.hp > 0 && now?.hp > 0 && Math.abs(now.hp - then.hp) >= Math.max(10, then.hp / 10)) r.push(`최대 체력 ${then.hp}(지금 ${now.hp})`);
  return r.length ? `${condWhen(then)} ${r.join('·')}` : `${condWhen(then)} 장비 지금과 같음`;
}
const tileText = (pl) => (pl ? `${pl.est ? '(장소 추정) ' : ''}타일 ${pl.tile ? pl.tile.join(',') : cellCenter(...pl.cell).join(',') + '(16칸 묶음 가운데)'}` : '장소 모름');

// 쓰러진 원인 (2026-11-11): one cause of a down as the record's d.by gives it
function byText(ctx, b) {
  const what = b.kind === 'explosion' ? `폭발${b.key ? ` ${keyName(ctx, b.key)} ${b.key}` : b.name ? ` ${b.name}` : ''}` : b.kind === 'enemy' ? `${keyName(ctx, b.key)} ${b.key}` : b.kind === 'dot' ? `지속 피해 상태 ${b.name}`
    : b.kind === 'floor' ? `위험 바닥 ${b.name}`
    : b.kind === 'projectile' ? `투사체 ${b.name}` : b.kind === 'hunger' ? '배고픔 0' : '모름';
  return `${what}${b.dmg > 0 ? ` 피해 ${b.dmg}${b.n > 1 ? `(${b.n}번)` : ''}` : ''}`;
}
// The enemy keys a down counts for: with its causes on record, the enemies among them (first = the last hit's);
// an older down, the enemies seen (first = the nearest).
// 검수 1-2: nothing explained it and one kind stood within reach (r.near) — that kind, as 'near' (never 'nearest').

// of the eats in a list, the first one of each meal stays (its line shows the whole meal); other events as they are
function oneMeal(ctx, list) {
  const M = ctx.store.meals(), seen = new Set();
  return list.filter((r) => { if (r.kind !== 'eat') return true; const m = M.of.get(r); if (!m || seen.has(m)) return false; seen.add(m); return true; });
}
// one eat alone: its own food, place and time
const eatLine = (ctx, r) => mealText(ctx, { evs: [r], first: r, last: r, play0: r.play, foods: r.foods || [], n: r.n, secs: r.secs, hunger: r.hunger });
// the line of a list's row: a meal (oneMeal kept its first eat) in one line, any other event as evLine
export function rowLine(ctx, r, read) {
  const m = r.kind === 'eat' && ctx.store.meals().of.get(r);
  return m ? mark(ctx, mealText(ctx, m) + besideText({ kind: 'eat', with: [...new Set(m.evs.flatMap((e) => e.with || []))] }), r.t, `e:${m.evs.length > 1 ? `${r.id}~${m.last.id}` : r.id}`) : evLine(ctx, r, read);
}
function mealText(ctx, m) {
  const f = m.first, many = m.foods.length > 1 || m.n > 1;
  const at = [...new Set(m.evs.map((e) => tileText(ctx.store.place(e))))].join(' / ');   // every place the bites were at
  const inRun = f.run && ctx.store.run(f.run) ? ` · ${ctx.store.run(f.run).key} 중` : f.run ? ' · 목표 중' : '';
  return `[e:${m.evs.length > 1 ? `${f.id}~${m.last.id}` : f.id}] ${atTime(ctx, f.t, m.play0)} 먹음 ${m.foods.map((x) => `${keyName(ctx, x.key)} ${x.key}×${x.n}${x.add > 0 ? `(하나에 배고픔 +${x.add})` : ''}${x.var ? `(변형 ${x.var})` : ''}`).join(', ')}`
    + `${many ? ` · ${Math.round(m.secs)}초 동안 ${m.n}개${m.evs.length > 1 ? `(이어 먹은 ${m.evs.length}번을 한 끼로)` : ''}` : ''}${m.hunger >= 0 ? ` · ${m.evs.length > 1 ? '마지막 입 때' : '먹을 때'} 배고픔 ${m.hunger}` : ''} ${at}${inRun}`;
}

const FACILITY_FAIL_ACTS = new Set(['smelt.put', 'smelt.take', 'cook.fill', 'cook.take', 'craft']);
const PLACE_FAIL_ACTS = new Set(['store', 'take', 'maintain.repair', 'maintain.reinforce', 'maintain.upgrade', 'maintain.salvage']);

function actFailComplete(r) {
  if (!r || r.kind !== 'act' || r.res !== 'fail') return false;
  if (!Number.isSafeInteger(r.id) || r.id <= 0) return false;
  if (typeof r.act !== 'string' || !r.act || typeof r.why !== 'string' || !r.why.trim()) return false;
  if (r.act === 'cook.put') return false;
  if (PLACE_FAIL_ACTS.has(r.act)) {
    return r.whyCode === 'approach_no_path' && !!r.target?.where;
  }
  if (FACILITY_FAIL_ACTS.has(r.act)) {
    return r.whyCode === 'approach_no_path' && !!r.item && !!r.target?.where;
  }
  if (r.act.startsWith('farm.')) {
    return r.target?.type === 'area' ? true : Array.isArray(r.tile) && r.tile.length >= 2;
  }
  return false;
}

// who was near at the record, at the end of its line; the kinds whose own words name them ('함께') and one with nobody or no record: none
const NAMES_THEM = ['fight', 'boss_kill', 'area_enter', 'base_set'];
const besideText = (r) => (r.with?.length && !NAMES_THEM.includes(r.kind) ? ` · 곁 ${r.with.map(strip).join('·')}` : '');
function evLine(ctx, r, read) { return mark(ctx, evLine0(ctx, r, read) + besideText(r), r.t, `e:${r.id}`, actFailComplete(r) ? r.id : 0); }
// the place written on the record itself ('' without one: none is guessed)
const ownPlace = (r, label) => (r.cell ? ` · ${label} ${tileText(r)}` : '');
const toWhom = (to) => (to ? ` (상대 ${to})` : '');
const goalWords = (r) => `${toWhom(r.to)}${r.where ? ` · where ${r.where}` : ''}${r.mode ? ` · mode ${r.mode}` : ''}`;
// what a down took and what of it came back, at the end of the down's line: what its grave held, what is confirmed to have come into the
// bag, and the rest (not confirmed: it may still lie there, or have come in unseen)
const countsText = (c) => Object.entries(c).sort(([a], [b]) => (a < b ? -1 : 1)).map(([k, n]) => `${k}×${n}`).join('·');
const hasCounts = (c) => !!c && Object.keys(c).length > 0;
// read.visible (a time range asked for): only the records in it are joined; what is left out is said, never counted as not come back
function lossText(ctx, r, read) {
  const t = ctx.store.losses().of.get(r), inside = !read?.followKinds && read?.visible ? read.visible : () => true;
  const l = t.loss && inside(t.loss) ? t.loss : null, came = t.backs.filter((b) => hasCounts(b.back)), back = came.filter(inside);
  const out = (t.loss && !l) || t.backs.some((b) => !inside(b)), sum = {};
  for (const b of back) for (const [n, c] of Object.entries(b.back)) sum[n] = (sum[n] || 0) + c;
  const parts = [];
  if (l) parts.push(`${!l.grave ? '잃은 것 모름(무덤을 찾지 못함)' : `무덤 ${tileText(ctx.store.place(l))}에 든 것 ${!l.lost ? '모름' : countsText(l.lost) || '없음'}`} [e:${l.id}]`);
  else if (!t.loss) parts.push('잃은 것 기록 없음');
  if (back.length) parts.push(`돌아온 것 ${countsText(sum)} ${back.map((b) => `[e:${b.id}]`).join(' ')}`);
  if (out) parts.push('이 구간 밖의 잃은 것·회수 기록은 뺌');
  else if (hasCounts(t.rest)) parts.push(`돌아온 것이 확인되지 않음 ${countsText(t.rest)}`);
  return ` · ${parts.join(' · ')}`;
}
// where an item came from, as the record confirms it (who broke, killed or made it is not known, but for one made by hand)
function fromText(ctx, r) {
  const { k, key, who, via } = r.from, name = key ? `${keyName(ctx, key)} ${key}` : '', at = r.tile ? `타일 ${r.tile.join(',')}` : '', where = (label) => ` · ${label} ${at || '모름(같은 종류 여럿이 함께)'}`;
  if (k === 'boss' && via === 'chest') return `${name}의 처치 상자 ${at}에서 꺼냄${myTile(r)}`;
  if (k === 'boss' || k === 'enemy') return `${name}에게서 떨어진 것을 주움${where('쓰러진 자리')}`;
  if (k === 'break') return `부서진 ${name}에서 나온 것을 주움${where('부서진 자리')}`;
  if (k === 'grave') return `${who}의 무덤에서 떨어진 것을 주움 · 무덤 자리 ${at}`;
  if (k === 'chest') return `${name} ${at}에서 꺼냄${myTile(r)}`;
  if (k === 'make') return key ? `${name} ${at}에서 만들어진 것` : `맨손으로 만듦 · 만든 자리 ${at}`;
  return `출처 갈래 ${k}${name ? ` ${name}` : ''}${at ? ` ${at}` : ''}`;
}
const myTile = (r) => (r.me ? ` · 그때 내 자리 타일 ${r.me.join(',')}` : '');
const ofDown = (ctx, r) => { const d = ctx.store.losses().of.get(r).down; return d ? ` · 그 쓰러짐 e:${d.id}` : ' · 어느 쓰러짐의 것인지 모름'; };
const UNSURE_NOTE = '자리·길이·함께 불확실(옛 기록: 보스를 떠난 뒤까지 싸움으로 적힘)';
function evLine0(ctx, r, read) {
  const pl = ctx.store.place(r);
  const head = `[e:${r.id}] ${atTime(ctx, r.t, r.play)}`;   // B12 C6 / 기억고침묶음 1: memTime on — the real time alone ("83분 전", "어제 23:10")
  const inRun = r.run && ctx.store.run(r.run) ? ` · ${ctx.store.run(r.run).key} 중` : r.run ? ' · 목표 중' : '';
  switch (r.kind) {
    case 'down': {
      const [n0, ...rest] = r.enemies || [];
      // I5 (2026-11-12): what it was doing as it fell. A down outside any goal attempt says so ('목표 없음'), so the
      // reader does not fill the gap with the attempts around it (실기 4판: "구리 25 캐던 중", wrong); the mod's d.goal /
      // d.doing (record fix R1) when written.
      const doing = `${!r.run ? ` · ${r.goalThen ? `그때 목표 ${r.goalThen}` : '목표 없음'}` : ''}${r.doing ? ` · 하던 일 ${r.doing}` : ''}${r.lastChoice ? ` · 마지막 선택 ${r.lastChoice}` : ''}`;
      if (r.by) return `${head} 쓰러짐(원인: ${r.by.map((b) => byText(ctx, b)).join(', ')}${r.near ? `; 가까이 있던 적(때렸는지는 모름) ${keyName(ctx, r.near)} ${r.near}` : ''}${(r.enemies || []).length ? `; 그때 보이던 적 ${r.enemies.map((k) => keyName(ctx, k)).join('·')}` : ''}) ${tileText(pl)} ${r.area}${inRun}${doing} · ${diff(r.c, ctx.cond)}${lossText(ctx, r, read)}`;
      return `${head} 쓰러짐(${n0 ? `가장 가까움: ${keyName(ctx, n0)} ${n0}` : '원인 모름'}${rest.length ? `, 근처 ${rest.map((k) => keyName(ctx, k)).join('·')}` : ''}) ${tileText(pl)} ${r.area}${inRun}${doing} · ${diff(r.c, ctx.cond)}${lossText(ctx, r, read)}`;
    }
    case 'down_loss': return `${head} ${r.grave ? `쓰러진 뒤 무덤에 든 것 ${!r.lost ? '모름' : countsText(r.lost) || '없음'} · 무덤` : '쓰러져 잃은 것 모름(무덤을 찾지 못함) · 쓰러진 자리'} ${tileText(pl)}${ofDown(ctx, r)}${inRun}`;
    case 'down_back': return `${head} ${r.how === 'open' ? `내 무덤을 엶 · 가방에 들어온 것 ${countsText(r.back) || '없음'}${hasCounts(r.fell) ? ` · 무덤에 남아 떨어진 것 ${countsText(r.fell)}` : ''}` : `내 무덤에서 떨어진 것을 주움 ${countsText(r.back)}`} · 무덤 ${tileText(pl)}${ofDown(ctx, r)}${inRun}`;
    case 'fight':
      return `${head} 싸움${r.unsure ? '' : ` ${Math.round(r.secs)}초`}(${(r.enemies || []).map(([k, n]) => `${keyName(ctx, k)}×${n}`).join(', ')}), 쓰러짐 ${r.downs}${r.with?.length ? `, 함께 ${r.with.join('·')}` : ''}${r.boss ? `, 보스 ${r.boss}` : ''}${r.damage != null ? `, 받은 피해 ${r.damage}, 끝 체력 ${r.endHp}/${r.maxHp}` : ''}${r.fell && Object.keys(r.fell).length ? `, 쓰러진 적 ${Object.entries(r.fell).map(([k, n]) => `${k}×${n}`).join(', ')}(누가 쳤는지 모름)` : ''} ${r.unsure ? `· ${UNSURE_NOTE}` : r.tile ? `싸운 자리 ${tileText(pl)}${r.start && r.start.join() !== r.tile.join() ? `(시작 ${r.start.join(',')})` : ''}${r.bossTile ? ` · 보스 자리 타일 ${r.bossTile.join(',')}` : ''}` : `끝났을 때 서 있던 곳 ${tileText(pl)}`}${inRun} · ${diff(r.c, ctx.cond)}`;
    case 'problem': return `${head} 문제 보고: "${r.text}" (전에 ${ctx.member}가 한 말, 관찰 아님)`;
    case 'order': { const h = r.host || ctx.store.meta().hostName || '호스트';
      // 접속 끝 지시 처리: a close at the join's end is the game's fact, never shown as the character's reading
      const at = ownPlace(r, '그때 내가 있던 자리');
      if (r.atEnd) return `${head} ${h}의 지시 "${r.text}"(${h}가 실제로 한 말) ${r.was}→${r.now} · 접속이 끝나 닫힘${endWhy(r.why)}${at}`;
      return `${head} ${h}의 지시 "${r.text}"(${h}가 실제로 한 말) ${r.was}→${r.now}${r.why ? ` · ${ctx.member}의 해석: "${r.why}" (관찰 아님)` : ''}${at}`; }
    case 'session_start': return `${head} 접속 시작`;
    case 'session_end': return `${head} 접속 끝(${r.reason || '까닭 모름'})${r.closed ? ` · 그때 열린 지시 ${r.closed}개를 닫음` : ''}`;
    case 'chat': return `${head} ${chatText(ctx, r)}${ownPlace(r, r.role === 'me' ? '내가 말한 자리' : '내가 들은 자리')}`;
    // (the tile on a boss record is the boss's; without one the place is where this character stood)
    case 'boss_seen': {
      const showHp = !ctx.view || !r.boss || Boolean(ctx.view.fought?.has?.(r.boss));
      return `${head} 보스를 봄${r.first ? '(처음 봄)' : ''} ${keyName(ctx, r.boss)} ${r.boss}${showHp && r.hp > 0 ? ` · 체력 ${r.hp}${r.max > 0 ? `/${r.max}` : ''}` : ''} · ${r.tile ? '보스가 있던 자리' : '볼 때 내가 서 있던 곳'} ${tileText(pl)}${inRun}`;
    }
    case 'boss_kill': {
      const showHp = !ctx.view || !r.boss || Boolean(ctx.view.fought?.has?.(r.boss));
      return `${head} 보스가 쓰러지는 것을 봄 ${keyName(ctx, r.boss)} ${r.boss}${r.with?.length ? `(${r.meAt ? '그 무렵 ' : ''}함께 ${r.with.join('·')})` : ''} · ${r.tile ? `처치 자리 ${tileText(pl)}` : r.foe ? `처치 자리 모름${r.lastTile ? `, 마지막으로 본 자리 타일 ${r.lastTile.join(',')}` : ''}` : `본 내가 서 있던 곳 ${tileText(pl)}`}${showHp && r.max > 0 ? ` · 최대 체력 ${r.max}` : ''} · 누가 쳤는지 모름${inRun}`;
    }
    case 'boss_left': {
      const showHp = !ctx.view || !r.boss || Boolean(ctx.view.fought?.has?.(r.boss));
      return `${head} 보스와 헤어짐 ${keyName(ctx, r.boss)} ${r.boss} · 마지막으로 본 자리 ${tileText(pl)}${showHp ? ` · 그때 체력 ${r.hp}${r.max > 0 ? `/${r.max}` : ''}` : ''} · 처음 본 사건 e:${r.seen}${inRun}`;
    }
    case 'boss_absent': return `${head} 가 보니 보스 없음${r.boss ? ` ${keyName(ctx, r.boss)} ${r.boss}` : '(어느 보스인지 모름)'} · 본 자리 ${tileText(pl)}${r.me ? ` · 그때 내 자리 타일 ${r.me.join(',')}` : ''}${inRun}`;
    case 'area_enter': return `${head} 지역 들어감 ${areaName(r.area)}${r.first ? '(처음)' : ''} ${tileText(pl)}${r.from ? ` · ${areaName(r.from)}에서` : ''}${r.with?.length ? ` · 함께 ${r.with.join('·')}` : ''}`;
    case 'item_first': return `${head} 처음 손에 넣음 ${keyName(ctx, r.item)} ${r.item}${r.count > 0 ? `×${r.count}` : ''} · ${tileText(pl)}${r.tile && isInBaseBounds(ctx.stock, r.tile[0], r.tile[1]) ? ' · 지금 기지 범위 안' : ''}${inRun}`;
    case 'item_from': return `${head} 얻은 출처 ${keyName(ctx, r.item)}${r.count > 0 ? `×${r.count}` : ''} · ${fromText(ctx, r)}${inRun}`;
    case 'eat': return eatLine(ctx, r);
    case 'base_set': return `${head} ${BASE_WHAT[r.which] || '기지를 정함'}(${r.by}) ${tileText(pl)}`;
    case 'goal_start': return `${head} 목표 시작 ${r.key}×${r.count}(${r.source})${goalWords(r)}${ownPlace(r, '그때 내가 있던 자리')}`;
    case 'goal_continue': return `${head} 같은 목표를 다시 받음 ${r.key}${r.count > 0 ? `×${r.count}` : ''}${r.source ? `(${r.source})` : ''}${goalWords(r)}${ownPlace(r, '그때 내가 있던 자리')}`;
    // (B12: one lines entry, the event's — B11 result 4-10; review-7 중2: the end time is the head's, so only the end place)
    case 'goal_end': { const u = ctx.store.run(r.run); return `${head} ${runLine0(ctx, u, true, read)}`; }
    case 'plan_result': return `${head} 판단 ${r.result}: ${r.decision} ${r.goal}${r.why || r.say ? ` — "${r.why || r.say}" (전에 ${ctx.member}가 한 말, 관찰 아님)` : ''}${r.reason ? ` (버린 까닭: ${r.reason})` : ''}${ownPlace(r, '그때 내가 있던 자리')}`;
    case 'back_up': return `${head} 코어에서 다시 일어남 ${tileText(pl)}${r.hp > 0 ? ` · 체력 ${r.hp}` : ''}`;
    case 'act': return `${head} ${actText(r)}`;
    // review-M2 M-1: the zone, its radius and why (and what it was, how long it was on), not the bare kind
    case 'avoid_set': case 'avoid_clear': {
      if (!LINKS.heard) return `${head} ${r.kind}`;   // (memall: off = f1e55448, the bare kind)
      const at = r.at === 'core' ? '코어' : r.at || '장소 모름', rr = r.r != null ? ` 반경 ${r.r}` : '', why = `(${r.why || '까닭 없음'})`;
      const by = r.report != null && r.report <= 0
        ? ' (자동 만료·기지 정리)'
        : `${r.report != null ? ` · 보고 #${r.report}에 답한 판단` : ''} (위쪽 판단이 정한 것)`;
      if (r.kind === 'avoid_set') return `${head} 피할 곳 정함 ${at}${rr}${why}${r.was ? ` · 전에는${r.was.r != null ? ` 반경 ${r.was.r}` : ''}(${r.was.why || '까닭 없음'})` : ''}${r.zones != null ? ` · 그 뒤 피할 곳 ${r.zones}곳` : ''}${by}`;
      return `${head} 피할 곳 풂 ${at}${rr}${why}${r.held != null ? ` · 걸려 있던 시간 ${r.held < 90 ? `${Math.round(r.held)}초` : r.held < 5400 ? `${Math.round(r.held / 60)}분` : `${(r.held / 3600).toFixed(1)}시간`}` : ''}${r.set ? ` · 정한 때 ${unixAgo(ctx, r.set)}` : ''}${r.zones != null ? ` · 그 뒤 피할 곳 ${r.zones}곳` : ''}${by}`;
    }
    default: return `${head} ${KIND_KO[r.kind] || r.kind}${r.d ? ` ${JSON.stringify(r.d)}` : ''}`;   // a kind without a line of its own: as written
  }
}

// one act of the interaction record in a line: "farm.plant HeartBerrySeed 안 됨 (where farm) — 범위 안 심을 빈 칸 0 · 뺀 칸 6(Crystal)"; a tile
// failure names its tile and ground; a ground fix "farm.groundfix 땅 바뀜 (3,4) Crystal→Dirt"
export function actText(r) {
  const s = r.state || {};
  if (r.res === 'ok') return `${r.act} 땅 바뀜${r.tile ? ` (${r.tile[0]},${r.tile[1]})` : ''} ${s.was || '?'}→${s.tileset || '?'}`;
  const why = String(r.why || '').trim();
  const head = `${r.act}${r.item ? ` ${r.item}` : ''} 막힘 (where ${r.target?.where || '정하지 않음'})${why ? ` — ${why}` : ''}`;
  if (r.target?.type === 'area') {
    const n = (s.cutTiles || []).length + (s.cutMore || 0);
    const grounds = s.cut ? Object.keys(s.cut) : [...new Set((s.cutTiles || []).map((t) => t[2]))];
    return n ? `${head} · 뺀 칸 ${n}(${grounds.join('·')})` : head;
  }
  const coord = r.tile ? `(${r.tile[0]},${r.tile[1]})` : '';
  const hasCoord = coord && why.includes(coord);
  const hasGround = s.tileset && why.includes(s.tileset);
  return `${head}${coord && !hasCoord ? ` · 칸 ${coord}` : ''}${s.tileset && !hasGround ? ` 땅 ${s.tileset}` : ''}`;
}

// 접속 끝 지시 처리: the leave's reason in a close's why ("접속이 끝나 지시 목록을 비움(left the hosted game)" -> "(left the hosted game)")
function endWhy(why) { const m = String(why || '').match(/\(([^()]*)\)\s*$/); return m ? `(${m[1]})` : ''; }

// A chat line: the host's words are what was really said; the character's own say is its own words (not an observation).
function chatText(ctx, r) {
  const to = r.all ? '모두' : (r.to || []).join('·');
  if (r.role === 'me') return `${ctx.member}가 한 말: "${r.text}"${to ? ` (${to}에게)` : ''} (내가 한 말, 관찰 아님)`;
  return `${r.from || '?'}가 한 말: "${r.text}"${to ? ` (${to}에게)` : ''} (실제로 한 말)`;
}

// the result words (the mod's AIStepResult.OutcomeWord, the same table): cancelled runs read goal_end.by first,
// falling back to cause only for legacy disk rows without a by key.
const OUT_KO = { completed: '완료', blocked: '막힘', exhausted: '탐험할 곳 없음', cancelled: '취소', replaced: '다른 목표로 바뀜', system: '실행 장애', unknown: '결과 모름', empty: '빈손 꺼내기(완료 아님)' };
const CANCEL_BY_KO = { host: '호스트가 취소', hold: '내려놓음(hold)', code: '코드가 바꿈', upper: '코드가 바꿈', replace: '코드가 바꿈' };
function legacyCancelledWord(cause) {
  const s = String(cause || '');
  if (s === '/ai stop' || s.startsWith('/ai goal')) return CANCEL_BY_KO.host;
  if (s.startsWith('upper LLM hold: ')) return CANCEL_BY_KO.hold;
  return CANCEL_BY_KO.code;
}
export function outWord(outcome, cause, by = undefined) {
  if (outcome !== 'cancelled') return OUT_KO[outcome] || outcome;
  if (by !== undefined) return CANCEL_BY_KO[by] || CANCEL_BY_KO.code;
  return legacyCancelledWord(cause);
}
const CLS_KO = { bag_no_room: '가방·파우치 공간 부족', share_short: '내 몫 부족', chest_no_way: '상자에 가는 길 막힘', chest_unknown: '상자 조작 원인 미확인',
  tool_weak: '도구 부족', no_source: '모을 곳 못 찾음', cannot_craft: '만들 방법 없음', only_wait: '할 행동 없음', no_place: '기지·상자에 갈 곳/넣을 곳 없음',
  no_target: '받는 사람 없음', no_spot: '놓을 칸 없음', no_item: '가방에 없음', stalled: '진척 없음', ground_mismatch: '땅이 씨앗과 안 맞음', held_tiles: '실패해 잠시 빼 둔 칸',
  wrong_where: 'where 자리가 맞지 않음', root_covered: '큰 뿌리가 덮여 있음',
  boss_firepower: '보스전 화력 부족', boss_defeat: '보스전 패배', boss_missing: '보스 못 찾음', boss_unsupported: '미지원 보스' };
// noEndTime (기억고침묶음 1, memTime on only): a row whose head is already the attempt's end time ("- 3시간 전 [r:…]") — the end place
// only, its time not written twice
const ACT_LABEL = { harvest: '수확', plant: '심기', water: '물주기', hoe: '일구기', fill: '물 채운 위치', groundfix: '바닥 변경' };

// Merge adjacent columns only when their complete y intervals match. These are
// past successes, not the x,y evidence used by the failure recheck.
function tileRanges(columns) {
  const ranges = [];
  let previous = new Map();
  for (const x of [...columns.keys()].sort((a, b) => a - b)) {
    const spans = [];
    for (const y of [...columns.get(x)].sort((a, b) => a - b)) {
      const last = spans.at(-1);
      if (last && last[1] + 1 === y) last[1] = y;
      else spans.push([y, y]);
    }
    const current = new Map();
    for (const [lo, hi] of spans) {
      const key = lo + ':' + hi, prev = previous.get(key);
      if (prev && prev.right + 1 === x) { prev.right = x; current.set(key, prev); }
      else {
        const block = { left: x, right: x, lo, hi };
        current.set(key, block);
        ranges.push(block);
      }
    }
    previous = current;
  }
  const axis = (a, b) => a === b ? String(a) : a + '…' + b;
  return ranges.map(r => `x=${axis(r.left, r.right)} y=${axis(r.lo, r.hi)}`);
}

// tiles [[x, y], …] -> Map(x -> Set(y)), each tile once
function columnsOf(tiles) {
  const columns = new Map();
  for (const [x, y] of tiles) { if (!columns.has(x)) columns.set(x, new Set()); columns.get(x).add(y); }
  return columns;
}

function successPlaces(a, show, mixed) {
  const invalid = new Set(a.invalidTiles), valid = a.tiles.filter((_, i) => !invalid.has(i)), columns = columnsOf(valid);
  const known = [...columns.values()].reduce((n, ys) => n + ys.size, 0), duplicate = valid.length - known;
  const bad = invalid.size + (a.skippedTiles || 0);
  const complete = !a.okUnknown && !a.moreUnknown && known + a.tilesMore === a.ok;
  // A legacy count without a tile log still measures progress. An actual
  // disagreement in a recorded list also prevents a remaining-count claim.
  const conflict = !complete && !a.okUnknown && (!a.tilesMissing || a.moreUnknown || a.tilesMore > 0);
  if (!show) return { conflict, text: '' };
  const notes = [];
  if (bad) notes.push(`무효 ${bad}`);
  if (duplicate) notes.push(`중복 ${duplicate}`);
  if (a.moreUnknown) notes.push('초과 수 미상');
  else if (a.tilesMore) notes.push(`기록 초과 ${a.tilesMore}칸`);
  if (!complete) {
    notes.unshift(a.tilesMissing ? '좌표 기록 없음' : `기록 좌표 ${known}곳`);
    notes.push('수량 대조 불가');
    return { conflict, text: ` · 위치 미확정 (${notes.join('·')})` };
  }
  if (!known && !notes.length) return { conflict, text: '' };
  const text = ` · 과거 성공 위치 ${known}곳${notes.length ? ' (' + notes.join('·') + ')' : ''}`;
  if (!known) return { conflict, text };
  const parts = tileRanges(columns);
  if (parts.length === 1) return { conflict, text: text + ' ' + parts[0] };
  // Keep later actions and their counts visible in a capped entry. Mixed
  // attempts and long lists share a single instruction after the actions.
  if (mixed || parts.length >= 10)
    return { conflict, shared: true, text: text + ' ' + parts.map((part, i) => `${i + 1}. ${part}`).join(' / ') };
  return { conflict, text: text + ` (${parts.length}구역, 재작업은 구역별로 farm 단계를 나눠 이 안의 가능한 칸만. 합치면 다른 칸 포함) `
    + parts.map((part, i) => `where${i + 1}: ${part}`).join(' / ') };
}

function confirmedCount(u, read) {
  const link = read.links();
  if (link.uncertain.has(u.run) || link.step.get(u.run)?.count !== u.count) return false;
  return !read.visible || (read.visible(link.starts.get(u.run)) && read.visible(link.plan.get(u.run)));
}

function farmResults(u, read) {
  if (!/^farm(:|$)/.test(u.key)) return '';
  const farm = u.acts?.filter(a => a.act.startsWith('farm.'));
  if (!farm?.length) return read.single ? ' · 동작 기록 미상' : '';
  const groups = new Map();
  for (const a of farm) {
    const key = JSON.stringify([a.act, a.item, a.where]);
    if (!groups.has(key)) groups.set(key, new Map());
    groups.get(key).set(JSON.stringify(a), a);
  }
  const pieces = [];
  let shared = false;
  for (const entries of groups.values()) {
    const [a] = entries.values();
    const mode = a.act.replace(/^farm\./, ''), unit = mode === 'fill' ? '곳' : '칸';
    let label = ACT_LABEL[mode] || a.act;
    if (a.item && (groups.size > 1 || a.item !== u.item)) label += ' ' + a.item;
    if (entries.size > 1) {
      const counts = [...entries.values()].map(v => {
        const success = v.okUnknown && read.multiFarm ? '' : `성공 ${v.okUnknown ? '미상' : v.ok + unit}, `;
        return `${success}실패 ${v.failUnknown ? '미상' : v.fail + '건'}`;
      });
      pieces.push(`${label} 동작별 기록 충돌 (${counts.join(' / ')})`);
      continue;
    }
    const sameGoal = !a.okUnknown && observedCount(u.count) && u.count > 0
      && ['harvest', 'plant', 'water', 'hoe'].includes(mode) && mode === u.mode
      && !u.resets && (u.item || '') === a.item && (u.where || '') === a.where;
    const positions = read.wantTiles || sameGoal ? successPlaces(a, read.wantTiles, groups.size > 1) : null;
    const reasons = [];
    if (sameGoal && a.ok > u.count) reasons.push(`목표 ${u.count}칸 초과`);
    if (sameGoal && !u.invalidRange && u.doneM >= 0 && (u.doneN !== a.ok || u.doneM !== u.count))
      reasons.push(`목표 ${u.count}칸·범위 판정·실적 불일치`);
    if (positions?.conflict && !read.wantTiles) reasons.push('실적·기록 좌표 수 불일치');
    if (a.okUnknown && read.multiFarm) {
      if (!a.failUnknown && a.fail > 0) pieces.push(`${label} 실패 기록 ${a.fail}건`);
      continue;
    }
    let result = a.okUnknown ? '성공 수 미상' : `${a.ok}${unit}`;
    if (sameGoal && !u.invalidRange && !positions.conflict && !reasons.length && confirmedCount(u, read))
      result = `목표 ${a.ok}/${u.count}칸, 목표 기준 ${u.count - a.ok}칸 남음`;
    if (!a.failUnknown && (a.fail > 0 || (read.wantTiles && mode === 'harvest'))) result += `, 실패 기록 ${a.fail}건`;
    if (reasons.length) result += ` (${reasons.join(', ')})`;
    if (positions) result += positions.text;
    if (positions?.shared) shared = true;
    pieces.push(label + ' ' + result);
  }
  if (u.actsFailMore && !u.failMoreUnknown) pieces.push(`별도 실패 기록 초과 ${u.actsFailMore}건`);
  if (shared) pieces.push('구역마다 farm 단계와 where를 나눠 그 안의 가능한 칸만');
  if (read.single && u.count === 0 && /^farm(:|$)/.test(u.key)) pieces.push('목표 수 미지정, 잔여 계산 불가');
  return pieces.length ? ' · ' + pieces.join(' · ') : '';
}

// One note per query, only on a completion that is actually displayed.
function storeLimit(key, read) {
  return /^store(:|$)/.test(key) && read?.firstStore?.() ? ' (단계 기준, 전량·현재 잔량 미확인)' : '';
}

function showDropCause(u, opts) {
  if (!/^drop:/.test(u.key) || !u.cause || opts?.suppressDropCause?.(u)) return '';
  if (u.outcome === 'completed' || u.outcome === 'unknown') return ' · ' + u.cause;
  if (u.outcome === 'blocked' && observedCount(u.moved) && u.moved > 0) return ' · ' + u.cause;
  return '';
}

function runProgress(u, read, opts = null) {
  const drop = showDropCause(u, opts);
  if (!read) return (u.doneM >= 0 ? ` ${u.doneN}/${u.doneM}` : u.got >= 0 ? ` ${u.got}/${u.count}` : '') + drop;
  if (u.start === -1) return ' · 시작량 미확인' + drop;
  const got = measuredGot(u);
  const range = observedCount(u.doneN) && observedCount(u.doneM) && u.doneN <= u.doneM;
  let out = u.invalidRange ? ` · 범위 값 오류 ${observedCount(u.doneN) ? u.doneN : '?'}/${observedCount(u.doneM) ? u.doneM : '?'}`
    : range ? ` ${u.doneN}/${u.doneM}` : got != null && observedCount(u.count) && u.count > 0 ? ` ${got}/${u.count}` : '';
  if (/^(gather|craft):/.test(u.key) && observedCount(u.got)) {
    if (got == null) out += ' · 시작량 미확인';
    else if (!u.count || range) out += ` · 가방 기준 획득 ${got}개`;
  }
  if (/^smelt:/.test(u.key) && observedCount(u.took)) out += ` · 꺼낸 수 ${u.took}`;
  if (/^(give|take|drop):/.test(u.key) && observedCount(u.moved)) out += ` · 옮긴 수 ${u.moved}`;
  if (u.outcome === 'completed') out += storeLimit(u.key, read);
  return out + drop + farmResults(u, read);
}

export function runLine(ctx, u, noEndTime = false, read = null, opts = null) { return mark(ctx, runLine0(ctx, u, noEndTime, read, opts), u?.t1 > 0 ? u.t1 : u?.t0, !u ? '' : u.ev != null ? `e:${u.ev}` : `r:${u.run}`); }
const ACT_KO = { store: '넣기', take: '꺼내기', craft: '만들기', 'smelt.put': '화로에 넣기', 'smelt.take': '화로에서 꺼내기', 'cook.put': '솥에 넣기', 'cook.take': '솥에서 꺼내기', 'cook.fill': '솥 채우기',
  'maintain.repair': '수리', 'maintain.reinforce': '강화', 'maintain.upgrade': '업그레이드', 'maintain.salvage': '분해' };
// what an attempt did besides farming: the act, its item and where (how many times is the act's cells, not the items: not said)
function actsDone(u) {
  const l = (u.acts || []).filter((a) => !a.act.startsWith('farm.')).map((a) => [ACT_KO[a.act] || a.act, a.item, a.where].filter(Boolean).join(' ') + (a.fail > 0 ? `(실패 ${a.fail})` : ''));
  return l.length ? ` · 한 일: ${l.join(', ')}` : '';
}
// why an attempt that is not completed ended (a drop's own rule: showDropCause)
const endCause = (u) => (u.outcome === 'completed' || !u.cause || /^drop:/.test(u.key) ? '' : ` — ${u.cause.replace(/^실행기 막힘: /, '')}`);
function runLine0(ctx, u, noEndTime = false, read = null, opts = null) {
  if (!u) return '(목표 기록 없음)';
  const out = outWord(u.outcome, u.cause, u.by);
  const tool = u.c && u.c.t != null ? ` · 그때 캐는 도구 Lv${u.c.t}${ctx.cond?.t != null && ctx.cond.t !== u.c.t ? `(지금 ${ctx.cond.t})` : ''}` : '';
  const progress = runProgress(u, read, opts), n = /^ [\d.?/-]+(?= |$)/.exec(progress)?.[0] || '';   // the count (" 3/5") stays beside the outcome, the cause after it
  return `[r:${u.run}] ${u.key}${u.count ? `×${u.count}` : ''}${toWhom(u.to)} → ${out}${u.cls ? `(${CLS_KO[u.cls] || u.cls})` : ''}${n}${endCause(u)}${progress.slice(n.length)}${actsDone(u)}, ${Math.round(u.secs / 60)}분${u.downs ? `, 쓰러짐 ${u.downs}(${u.downBy.map((k) => keyName(ctx, k)).join('·')})` : ''}${u.area ? `, ${u.area}` : ''}${u.source ? `, ${u.source}` : ''}${tool}${timeOn(ctx) ? runEnd(ctx, u, noEndTime) : ''}`;
}
// B12 C6 (memTime on; v1 11.2): where the attempt ended — its end event's place, as placedNote finds it (an exact tile; a
// cell's centre "(16칸 묶음 가운데)"; a guessed one "(장소 추정)"), nothing when unknown — then ", 끝 3시간 전" (t1, else t0; 기억고침묶음 1: clockRel)
function runEnd(ctx, u, noEndTime = false) {
  const end = u.ev != null ? ctx.store.row(u.ev) : null, pl = end ? ctx.store.place(end) : null;
  const at = pl ? ` · 끝날 때 서 있던 자리 tile:${(pl.tile || cellCenter(...pl.cell)).join(',')}${pl.tile ? '' : '(16칸 묶음 가운데)'}${pl.est ? '(장소 추정)' : ''}` : '';
  const t = u.t1 > 0 ? u.t1 : u.t0 > 0 ? u.t0 : 0;
  return `${at}${t && !noEndTime ? `, 끝 ${clockRel(t, nowMs(ctx))}` : ''}`;
}

const score = (ctx, r) => (IMP[r.kind] ?? 1) * (r.kind === 'fight' && r.downs ? 2 : 1) * Math.pow(0.5, Math.max(0, ctx.play - r.play) / HALF_LIFE);

function chainSummary(ctx, rs, read) {
  const by = {}; for (const u of rs) by[u.outcome] = (by[u.outcome] || 0) + 1;
  const keys = new Map();
  for (const u of [...rs].sort((a, b) => a.play1 - b.play1)) { const o = keys.get(u.key) || { n: 0, by: {}, last: null }; o.n++; o.by[u.outcome] = (o.by[u.outcome] || 0) + 1; o.last = u; keys.set(u.key, o); }
  // each goal with the attempt id of its latest attempt ([r:…]: {"q":"follow","id":"r:…"} opens it)
  const kl = [...keys].map(([k, o]) => {
    const result = o.n > 1
      ? `${o.n}번(${Object.entries(o.by).map(([x, n]) => `${OUT_KO[x] || x} ${n}`).join('·')})${o.by.completed ? storeLimit(k, read) : ''}`
      : `${OUT_KO[o.last.outcome] || o.last.outcome}${runProgress(o.last, read)}`;
    return `${k} ${result} [r:${o.last.run}]`;
  });
  const last = [...rs].sort((a, b) => b.play1 - a.play1)[0];
  return `시도 ${rs.length}(${Object.entries(by).map(([o, n]) => `${OUT_KO[o] || o} ${n}`).join(', ')}) · 목표별: ${kl.join(', ')} · 마지막: ${runLine(ctx, last, false, read)}`;
}

function episodeLine(ctx, ep, name) {
  if (ep.length === 1) return evLine(ctx, ep[0]);
  const en = new Map(), others = new Set(), goals = new Set(), places = new Set();
  let downs = 0, secs = 0;
  for (const f of ep) {
    for (const [k, n] of f.enemies || []) en.set(k, (en.get(k) || 0) + n);
    for (const w of f.with || []) if (strip(w) !== name) others.add(strip(w));
    downs += f.downs || 0; secs += f.secs || 0;
    const u = f.run && ctx.store.run(f.run); if (u) goals.add(u.key);
    places.add(tileText(ctx.store.place(f)));
  }
  const span = Math.max(1, Math.round((ep.at(-1).play - ep[0].play) / 60));
  return mark(ctx, '', ep[0].t) + mark(ctx, `${atTime(ctx, ep.at(-1).t, ep.at(-1).play)} 싸움 묶음 ${ep.length}번(${span}분 사이, 싸운 시간 ${Math.round(secs)}초): ${[...en].map(([k, n]) => `${keyName(ctx, k)}×${n}`).join(', ')}, 쓰러짐 ${downs}${others.size ? `, 함께 ${[...others].join('·')}` : ''} · ${[...places].join(' / ')}${goals.size ? ` · ${[...goals].join('·')} 중` : ''} · 사건 ${ep.map((f) => `e:${f.id}`).join(',')}({"q":"follow","id":"e:번호"}로 하나씩)`, ep.at(-1).t);
}

// ---------------------------------------------------------------- kinds
// 제작쪽 실기결함 2 (2026-11-13): the world's bases — what a base_set record changed (its d.which; older records: '기지를 정함')
const BASE_WHAT = { main: '본 기지를 정함', main_core: '본 기지를 코어로 되돌림', outpost: '전초기지를 더함', outpost_removed: '전초기지를 뺌' };
const KIND_KO = { down: '쓰러짐', fight: '싸움', goal_end: '목표 끝', goal_start: '목표 시작', goal_continue: '같은 목표 다시', order: '지시', chat: '말', plan_result: '판단', item_first: '처음 얻음', item_from: '얻은 출처', eat: '먹음', area_enter: '지역 들어감', back_up: '다시 일어남', boss_seen: '보스 봄', boss_kill: '보스 쓰러짐', boss_left: '보스와 헤어짐', boss_absent: '보스 없음', down_loss: '쓰러져 잃은 것', down_back: '무덤에서 돌아온 것', base_set: '기지 정함', problem: '문제 보고', act: '행동', avoid_set: '피할 곳 정함', avoid_clear: '피할 곳 풂', session_start: '접속 시작', session_end: '접속 끝' };
export const kindCounts = (list) => { const by = new Map(); for (const r of list) by.set(r.kind, (by.get(r.kind) || 0) + 1); return [...by].map(([k, n]) => `${KIND_KO[k] || k} ${n}`).join(' · '); };
const timeSpan = (ctx, list) => {
  const ts = list.map((r) => r.t).filter((t) => t > 0);
  if (!ts.length || !timeOn(ctx)) return '';
  const a = clockAbs(Math.max(...ts)), b = clockAbs(Math.min(...ts));
  return ` · ${a === b ? a : `${a}~${a.split(' ')[0] === b.split(' ')[0] ? b.split(' ')[1] : b}`}`;
};
// Events by kind, the kinds with the fewest first and each kind's latest first, under "[처음 얻음 37 · 12/20 14:02~10:31]".
// more: sections already drawn, {kind, n, lines}, put in the same order
export function kindGroups(ctx, list, draw, more = []) {
  const by = new Map();
  for (const r of list) { if (!by.has(r.kind)) by.set(r.kind, []); by.get(r.kind).push(r); }
  const groups = [...by].map(([kind, rs]) => ({ kind, n: rs.length, draw: () => [`[${KIND_KO[kind] || kind} ${rs.length}${timeSpan(ctx, rs)}]`, ...rs.sort((a, b) => b.play - a.play || b.id - a.id).map(draw)] }));
  return [...groups, ...more].sort((a, b) => a.n - b.n || (IMP[b.kind] ?? 1) - (IMP[a.kind] ?? 1) || (a.kind < b.kind ? -1 : 1)).flatMap((g) => g.lines || g.draw());
}

// ---------------------------------------------------------------- the values a record keeps (follow e:)
// One line of what the record holds besides the lines above it, in words. A field with no words here is shown by its key;
// a condition (c, c0 …) is written by lv; '' : nothing to say (none, or a number that only links records already shown).
const has = (v) => v != null && v !== '' && v !== -1 && !(Array.isArray(v) && !v.length) && !(typeof v === 'object' && !Array.isArray(v) && !Object.keys(v).length);
const lvText = (label) => (v) => (v && (v.wlv != null || v.alv != null || v.hp != null) ? `${label} ${lv({ w: v.wlv, a: v.alv, hp: v.hp })}` : '');
const clockText = (label) => (v) => (v > 0 ? `${label} ${clockAbs(v)}` : '');
const secsText = (v) => `${Math.round(v * 10) / 10}초`;
// the tiles an act of an attempt succeeded on (acts[].tiles)
const actTiles = (a) => {
  const ranges = tileRanges(columnsOf((Array.isArray(a.tiles) ? a.tiles : []).filter((t) => Array.isArray(t) && Number.isInteger(t[0]) && Number.isInteger(t[1]))));
  return ranges.length ? `(${ranges.join(' / ')}${a.tiles_more > 0 ? ` / 자리를 적지 않은 ${a.tiles_more}칸` : ''})` : '';
};
const tileWords = (v) => (Array.isArray(v) ? `타일 ${v.join(',')}` : JSON.stringify(v));
const LEFT_KO = { unseen: '60초 동안 못 봄', gone: '보스가 사라짐(처치는 확인하지 못함)', leave: '접속이 끝남' };
const FIELD_KO = {
  report: (v, d) => (d.trigger === 'session_end' ? `그때의 마지막 보고 ${v}` : v > 0 ? `보고 ${v}에 답함` : ''), last_report: (v, d) => (v === d.report ? '' : `그때의 마지막 보고 ${v}`),
  trigger: (v) => `계기 ${v}`, id: (v) => `지시 ${v}번`, note: (v) => `메모 "${v}"`, ago_s: (v) => `지시를 받고 ${secsText(v)} 뒤`, reason: (v) => `까닭 "${v}"`, why: (v, d, r) => (r.kind === 'boss_left' ? `헤어진 까닭 ${LEFT_KO[v] || v}` : `까닭 "${v}"`), say: (v) => `한 말 "${v}"`, text: (v) => `글 "${v}"`,
  about: (v) => `다룬 것 ${v.join('·')}`, host: (v) => `그때 호스트 ${v}`, from: (v) => `${v}에서`, role: () => '', all: (v) => (v ? '모두에게' : ''), to: (v) => `상대 ${Array.isArray(v) ? v.join('·') : v}`, with: (v) => `곁에 있던 사람 ${v.join('·')}`, together: (v) => (v ? '' : '혼자'),
  secs: (v, d, r) => (r.kind === 'plan_result' ? `판단에 걸린 시간 ${secsText(v)}` : `걸린 시간 ${secsText(v)}`), recall: (v) => `그 판단이 찾아본 것 ${v}`,
  had: (v) => `열기 직전 무덤에 있던 것 ${countsText(v)}`, open: (v, d, r) => { const t = r.sess && v.startsWith(`${r.sess}.`) ? `e:${v.slice(r.sess.length + 1)}` : v; return `그 무덤을 연 사건 ${t}`; },
  me_at: (v) => `내 자리와 함께 있던 사람은 ${clockAbs(v.t)}의 것(쓰러진 순간의 것은 모름)`,
  tile: tileWords, me: (v) => `그때 내가 서 있던 ${tileWords(v)}`, at: (v) => (typeof v === 'object' ? '' : `자리 ${v}`), xy: tileWords, r: (v) => `반경 ${v}`,
  c: lvText('그때'), c0: lvText('시작할 때'), c1: lvText('끝날 때'), cdown: lvText('쓰러질 때'),
  run: () => '', sess: () => '', key: () => '', kind: () => '', v: () => '', clock: () => '', ev0: () => '', ev1: () => '', play0: () => '', play1: () => '', play: (v) => `그때까지 플레이 ${(v / 3600).toFixed(1)}시간`,
  item: (v) => `물건 ${v}`, count: (v) => `수 ${v}`, step_item: (v) => `단계의 물건 ${v}`, second: (v) => `함께 넣은 물건 ${v}`, start: (v) => `시작할 때 이미 ${v}개`, resets: (v) => (v > 0 ? `하는 동안 다시 받음 ${v}번` : ''),
  source: (v) => `세운 쪽 ${v}`, source_raw: (v) => `세운 쪽 ${v}`, by: (v) => `끝낸 쪽 ${typeof v === 'string' ? v : JSON.stringify(v)}`, outcome: (v) => `결과 ${v}`, cls: (v) => `갈래 ${v}`, cause: (v, d, r) => `${r.kind === 'down' ? '쓰러진' : '끝난'} 까닭 "${v}"`, got: (v) => `얻은 수 ${v}`, moved: (v) => `옮긴 수 ${v}`, took: (v) => `꺼낸 수 ${v}`,
  done_n: (v, d) => `범위에서 한 칸 ${v}/${d.done_m}`, done_m: () => '', downs: (v) => (v > 0 ? `쓰러짐 ${v}` : ''), down_by: (v) => `쓰러뜨린 것 ${v.join('·')}`, area: (v) => `지역 ${v}`, mode: (v) => `mode ${v}`, where: (v) => `where ${v}`,
  cmiss: (v) => `모자란 재료 ${v}개`, cst: (v) => ['만드는 제작대를 모름', '만드는 제작대를 기억함', '만드는 제작대가 곁에 있음'][v] || `제작대 상태 ${v}`, ps: (v) => (v ? '기지 설계에 놓을 자리 있음' : '기지 설계에 놓을 자리 없음'),
  t0: clockText('시작'), t1: clockText('끝'), orders_set: (v) => `시작할 때 따르던 지시 ${v.map((n) => `${n}번`).join('·')}`, orders_end: (v) => `끝날 때 따르던 지시 ${v.map((n) => `${n}번`).join('·')}`,
  acts: (v) => v.map((a) => `${[ACT_KO[a.act] || ACT_LABEL[String(a.act).replace(/^farm\./, '')] || a.act, a.item, a.where].filter(Boolean).join(' ')} 된 칸 ${a.ok ?? '?'}${actTiles(a)}·안 된 것 ${a.fail ?? '?'}`).join(', '), acts_fail_more: (v) => `더 있던 실패 ${v}건`,
  blocked: (v) => `지나며 막힌 길 ${v.map((b) => `tile:${(b.tile || []).join(',')}에서 ${DIR_KO[b.dir] || b.dir}쪽(${b.why}, ${b.steps}걸음, ${clockAbs(b.t)})`).join(', ')}`,
  boss: (v) => `보스 ${v}`, seen: (v) => `처음 본 사건 e:${v}`, last_tile: (v, d) => (d.tile ? `마지막으로 본 보스 자리 ${tileWords(v)}` : ''), foe: (v) => `같은 보스 실체 표지 ${v}`, hp: (v) => `체력 ${v}`, last_hp: (v) => `마지막으로 본 체력 ${v}`, max: (v) => `최대 체력 ${v}`, first: (v) => (v ? '처음' : ''), enemies: (v) => `적 ${Array.isArray(v) ? v.join('·') : Object.entries(v).map(([k, n]) => `${k}×${n}`).join('·')}`, damage: (v) => `받은 피해 ${v}`, end_hp: (v, d) => `끝 체력 ${v}/${d.max_hp}`, max_hp: () => '', fell: (v) => `쓰러진 적 ${Object.entries(v).map(([k, n]) => `${k}×${n}`).join('·')}`,
  near: (v) => `가까이 있던 적 ${v}`, goal: (v) => `목표 ${v}`, doing: (v) => `하던 일 ${v}`, last: (v) => `마지막 선택 ${v}`, n: (v) => `${v}개`, add: (v) => `하나에 배고픔 +${v}`, hunger: (v) => `배고픔 ${v}`, var: (v) => `변형 ${v}`,
  set: clockText('정한 때'), held_s: (v) => `걸려 있던 시간 ${secsText(v)}`, zones: (v) => `그 뒤 피할 곳 ${v}곳`, was: (v) => (typeof v === 'object' ? `전에는 반경 ${v.r}(${v.why})` : `앞 상태 ${v}`), now: (v) => `뒤 상태 ${v}`, which: (v) => `기지 갈래 ${v}`,
  act: () => '', res: () => '', why_code: (v) => `까닭 갈래 ${v}`, detail: (v) => `자세한 것 "${v}"`, skill: (v) => `실행한 것 ${v}`, target: (v) => (has(v.where) || has(v.name) ? `겨눈 곳 ${[v.name, v.where].filter(Boolean).join(' ')}` : ''),
  state: (v) => `겨눈 곳의 상태 ${JSON.stringify(v)}`, decision: () => '', result: () => '', closed: (v) => (v > 0 ? `닫은 지시 ${v}개` : ''), orders: (v) => `그때 열린 지시 ${v.map((n) => (typeof n === 'number' ? `${n}번` : JSON.stringify(n))).join('·')}`, goal_runs: () => '', repaired: () => '',   // (the loader's own counts: the database does not keep them)
};
// what the record's own line (evLine) says already, by kind
const LINE_SAYS = {
  down: ['enemies', 'by', 'near', 'tile', 'doing', 'last', 'c', 'with'], down_loss: ['down', 'grave', 'tile', 'lost', 'with'], down_back: ['down', 'how', 'tile', 'back', 'fell', 'with'], fight: ['c', 'c_at', 'enemies', 'with', 'secs', 'downs', 'boss', 'damage', 'end_hp', 'fell', 'tile', 'start', 'boss_tile'], order: ['text', 'was', 'now', 'why', 'host', 'tile', 'with'], problem: ['text', 'with'],
  session_end: ['reason', 'closed'], chat: ['from', 'role', 'text', 'to', 'all', 'tile', 'with'], boss_seen: ['boss', 'hp', 'max', 'first', 'tile', 'with'], boss_kill: ['boss', 'with', 'max', 'tile', 'note'],
  boss_left: ['boss', 'hp', 'max', 'tile', 'seen', 'with'], boss_absent: ['boss', 'tile', 'me', 'with'], area_enter: ['area', 'from', 'first', 'with', 'tile'],
  item_first: ['item', 'count', 'tile', 'with'], item_from: ['item', 'count', 'src', 'tile', 'with'], eat: ['item', 'n', 'add', 'hunger', 'var', 'tile', 'with'], base_set: ['by', 'which', 'tile'], goal_start: ['count', 'source', 'where', 'mode', 'to', 'tile', 'with'], goal_continue: ['count', 'source', 'where', 'mode', 'to', 'tile', 'with'],
  goal_end: ['item', 'count', 'outcome', 'cls', 'downs', 'down_by', 'area', 'source', 'to', 'by', 'tile', 't1'], plan_result: ['decision', 'result', 'goal', 'reason', 'tile', 'with'], back_up: ['hp', 'tile', 'with'],
  act: ['item', 'why', 'tile', 'with'], avoid_set: ['at', 'tile', 'r', 'why', 'was', 'zones', 'report', 'with'], avoid_clear: ['at', 'tile', 'r', 'why', 'set', 'held_s', 'zones', 'report', 'with'],
};
// the kinds that keep who was near: nobody there, and a record that does not say (an older one), are told apart
const KEEPS_NEAR = ['goal_start', 'goal_continue', 'plan_result', 'chat', 'order', 'problem', 'eat', 'act', 'item_first', 'item_from', 'down', 'down_loss', 'down_back', 'back_up', 'area_enter', 'boss_seen', 'boss_kill', 'boss_left', 'boss_absent', 'avoid_set', 'avoid_clear', 'base_set'];
// read: how the record's own line was written (wantTiles: it holds the tiles itself)
export function storedLine(ctx, r, d, read = {}) {
  if (!d) return '';
  const said = new Set(LINE_SAYS[r.kind] || Object.keys(r.d || {}));   // (a kind without a line of its own shows its fields whole)
  if (r.kind === 'plan_result') said.add(d.why ? 'why' : 'say');
  if (r.kind === 'goal_end' && r.run) { const line = runLine0(ctx, ctx.store.run(r.run), true, { ...PLAIN_READ, wantTiles: !!read.wantTiles }); if (d.outcome !== 'completed' || line.includes(` · ${d.cause}`)) said.add('cause'); if (line.includes('과거 성공 위치') || !(d.acts || []).some((a) => String(a.act).startsWith('farm.'))) said.add('acts'); for (const k of ['took', 'moved']) if (line.includes(k === 'took' ? '꺼낸 수' : '옮긴 수')) said.add(k); }
  if (r.kind === 'item_from' && (r.from.k === 'chest' || r.from.via === 'chest')) said.add('me');
  if ((r.kind === 'boss_seen' || r.kind === 'boss_kill' || r.kind === 'boss_left') && ctx.view && r.boss && !ctx.view.fought?.has?.(r.boss)) {
    said.add('hp'); said.add('last_hp'); said.add('max');
  }
  const out = [];
  if (r.unsure) {
    const u = r.unsure;
    if (u.cell) out.push(`싸움이 끝난 것으로 적힌 때 내가 서 있던 16칸 (${u.cell.join(',')}) 묶음(싸운 자리 아님)`);
    if (u.with?.length) out.push(`그 사이 곁에 있던 사람(함께 싸웠는지 모름) ${u.with.map(strip).join(', ')}`);
    if (u.secs > 0) out.push(`적힌 길이 ${u.secs}초(떠난 뒤까지 셈)`);
    said.add('together');
  }
  for (const [k, v] of Object.entries(d)) {
    if (said.has(k) || !has(v)) continue;
    let w;
    try { w = Object.hasOwn(FIELD_KO, k) ? FIELD_KO[k](v, d, r) : `뜻을 적지 않은 값 ${k}=${JSON.stringify(v)}`; } catch { w = `${k}=${JSON.stringify(v)}`; }
    if (w) out.push(w);
  }
  if (KEEPS_NEAR.includes(r.kind) && !d.with?.length) out.push(Array.isArray(d.with) ? '곁에 아무도 없음' : '곁 기록 없음');
  const l = out.filter(Boolean);
  return l.length ? `저장된 값: ${l.join(' · ')}` : '';
}
const PLAIN_READ = { wantTiles: false, links: () => ({ uncertain: new Set(), step: new Map(), starts: new Map(), plan: new Map() }) };

// memsql 읽기 기본 켬 (사용자 결정 2026-11-25: 옛 기록은 옮기지 않고, DB로 답할 때 DB 기록이 시작된 때를 보임; design (d)): a context the
// memory database answers (ctx.dbSince: when this member's first batch was committed — memsql-read sets it on the on path
// only) says its range starts then, and "no record" is "none since then" (sinceNote). The files' context: as before.
// review-chatinc-2 중요-1: only what it lived through starts then — the attach's talk part put in the whole chat file, so heard
// lines from before are there: the words say "겪은 일" and that heard lines older than that are there too.
// r5fix (R5 live D1): the report's own downs (recent_downs, from deaths.log) come apart from the database and may be older too:
// the range is "기억 DB의 겪은 일", and DB_ASIDE says what may be older — the same words in every place (index head, result head,
// the "no record" lines, a t range's head)
export const DB_ASIDE = '보고의 쓰러짐 기록·들은 말은 그 전 것도 있음';
export const sinceNote = (ctx) => (ctx.dbSince ? `기억 DB의 겪은 일은 ${clockAbs(ctx.dbSince)}부터` : '');
export function header(ctx) {
  return `지금: ${lv(ctx.cond)}${ctx.cond?.t != null ? `·캐는 도구 Lv${ctx.cond.t}` : ''}${ctx.tile ? `, 타일 ${ctx.tile.join(',')}` : ''}, 플레이 ${(ctx.play / 3600).toFixed(1)}시간 / 범위: ${ctx.dbSince ? `이 캐릭터의 기억 DB 기록 ${ctx.store.meta().count}개(${sinceNote(ctx)} — ${DB_ASIDE})` : `이 캐릭터의 전 기간 기록 ${ctx.store.meta().count}개`} / ${ctx.game ? '게임 자료 있음' : '게임 자료 없음(이름은 ObjectID 이름만)'}${ctx.viewNote ? ` / ${ctx.viewNote}` : ''}${timeOn(ctx) ? ` / 지금 시각 ${clockAbs(nowMs(ctx) / 1000, true)}` : ''}`;
}

// a remembered thing's name for the reader: Korean, else English, else its key — never the internal name alone (the boss
// statues 4101~4103 have neither)
// (with a Korean name: as objName shows it, 'ko(Name)'; the placing note: the Korean name alone)
export const memName = (ctx, k) => { const n = ctx.game?.nodes[k]; return n?.ko ? objName(ctx, k) : n?.en || `${k}(이름 없는 물체)`; };
const shortName = (ctx, k) => displayKo(ctx.game?.nodes[k]) || memName(ctx, k);

// a section's head ("[지금 기억 · …]", "[처치 상자 · …]"): not a record line ([e:…], [r:…], [h:…])
export const SECTION = /^\[(?![erh]:)/;
// 기억 SQLite B11 (N5, design 2.4): + the families 곁 (the people near at a shown attempt's end) and 이어짐 (follow e:'s avoid
// zone and attempt end), given by a DbStore only (FileStore has no nearby / zoneOf): the file path never has them
export const B1_HEAD = /^\[(지금 기억|내 말|계획|들은 말|채팅창 알림|곁|이어짐) · .*\]$/;
const sec = (head, entries, always = false) => (entries.length || always ? [`[${head}]`, ...entries.map((e) => `- ${e}`)] : []);

export { CLS_KO, OUT_KO, areaName, atPlay, atTime, byText, chainSummary, diffShort, episodeLine, evLine, heardLine, heardSection, heardWhen, heardWindow, keyName, oneMeal, score, sec, shortName, unixAgo };

function candidateRuns(rs, read, count) {
  if (!rs?.length) return '';
  const last = new Map();
  for (const u of rs) if (!last.has(u.key) || u.play1 > last.get(u.key).play1) last.set(u.key, u);
  const items = [...last.values()].map(u => `${u.key} ${outWord(u.outcome, u.cause, u.by)}${runProgress(u, read)} [r:${u.run}]`);
  return ` · 후보${count ? ' ' + rs.length : ''}(귀속 미확정, 목표별 마지막): ${items.join(', ')}`;
}

const BESIDE_LINES = ['down', 'boss_seen', 'boss_kill', 'boss_left', 'boss_absent', 'area_enter'];
export function playerSection(ctx, k, R, heard, read) {
  const name = k.slice(2);
  const role = R.isHost ? '(호스트)' : '';
  const last = R.lastT > 0 ? atTime(ctx, R.lastT, R.last) : R.last >= 0 ? atPlay(ctx, R.last) : '-';
  const sum = `${k} ${name}${role}: 부탁받은 일 ${R.ask.length} · 주고받은 것 ${R.give.length} · 함께 한 일 ${R.together.length} · 나눈 말 ${R.talk.length} · 함께 싸움 ${R.fights.length}(묶음 ${R.episodes.length})${R.marked.length ? ` · 이 사람을 다룬 기록 ${R.marked.length}` : ''}${R.nearKept ? ` · 곁에서 한 일 ${R.near.length}` : ''}${R.beside.length ? ` · 곁에 있던 일 ${R.beside.length}` : ''} · 마지막 ${last}${R.unsure.length ? ` · 함께였는지 불확실한 옛 보스 싸움 ${R.unsure.length}개는 뺌` : ''}`;
  const sec = (title, rows, n = `${rows.length}`) => [`[${title} ${n}]`, ...(rows.length ? rows : ['  (기록 없음)'])];
  const askRows = R.ask.map((a) => {
    if (a.direct) return `- ${atPlay(ctx, a.play)} ${name}가 직접 건 목표: ${runLine(ctx, a.direct, true, read)}`;   // (기억고침묶음 1: a.play = the attempt's end)
    const o = a.g.orders, states = [o[0].was, ...o.map((x) => x.now)].filter((s, i, l) => s && s !== l[i - 1]).join('→') + (o.some((x) => x.atEnd) ? '(접속이 끝나 닫힘)' : '');
    // the character's reading is its own words; the program's state notes ("goal done") are not shown as one — nor a
    // close at the join's end (접속 끝 지시 처리 F2: its why is the game's, and Korean)
    const why = (o.find((x) => !x.atEnd && x.now === '따름' && /[가-힣]/.test(x.why)) || o.find((x) => !x.atEnd && /[가-힣]/.test(x.why)))?.why;
    const said = a.g.cmd ? `${name}가 명령으로 건 목표 "${a.g.text.replace(/^\/ai goal\s*/, '')}"` : `"${a.g.text}"(${name}가 실제로 한 말)`;
    const when = a.t > 0 ? atTime(ctx, a.t, a.play) : atPlay(ctx, a.play);
    const none = a.t > 0 ? '이 구간에 확정된 시도 없음' : a.candidates?.length ? '확정된 시도 없음' : '이 지시로 시작한 목표 기록 없음';
    return `- ${when} ${said} · ${states}${why ? ` · ${ctx.member}의 해석: "${why}" (관찰 아님)` : ''}`
      + `${a.plans.length ? ` · 세운 목표: ${a.plans.map((p) => p.goal).join(' / ')}` : ''} · 결과: ${a.chained ? `(따르는 동안 이어 세운 목표 ${a.chained}개 포함) ${chainSummary(ctx, a.rs, read)}` : a.rs.length ? a.rs.map((u) => runLine(ctx, u, false, read)).join('; ') : none}`
      + `${candidateRuns(a.candidates, read, !a.rs.length)} · 사건 ${o.map((x) => `e:${x.id}`).join(',')}`;
  });
  const giveRows = R.give.map((g) => `- ${atPlay(ctx, g.play)} ${name}에게 건넴: ${runLine(ctx, g.u, g.play === g.u?.play1, read)}`);
  const togRows = R.together.map((t) => t.u ? `- ${atPlay(ctx, t.play)} ${t.what}: ${runLine(ctx, t.u, t.play === t.u.play1, read)}` : `- ${t.what ? `${evLine(ctx, t.r)} · ${t.what}` : evLine(ctx, t.r)}`);
  const talkRows = R.talk.map((t) => `- ${evLine(ctx, t.r)}`);
  const fightRows = R.episodes.map((ep) => `- ${episodeLine(ctx, ep, name)}`);
  const lines = [...sec('부탁받은 일', askRows), ...sec('주고받은 것', giveRows), ...sec('함께 한 일', togRows), ...sec('나눈 말', talkRows), ...sec('함께 싸움', fightRows, `${R.fights.length}(묶음 ${R.episodes.length})`)];
  // shown only when there is one (older records have none: their output stays as it was)
  if (R.marked.length) lines.push(...sec('이 사람을 다룬 기록', R.marked.map((t) => `- ${evLine(ctx, t.r, read)}`)));
  // 곁에서 한 일: the attempts at whose end this person was within 10 tiles (the database keeps it, the files do not)
  if (R.nearKept) lines.push(...sec('곁에서 한 일', R.near.map((x) => `- ${atPlay(ctx, x.play)} ${runLine(ctx, x.u, x.play === x.u.play1, read)}`), `${R.near.length} · 끝날 때 10타일 안에 있던 시도`));
  else lines.push('[곁에서 한 일] 곁 기록은 이 조회에 없음');
  // 곁에 있던 일: the rare kinds by line, the common ones (words, decisions, goals …) counted; only with some
  if (R.beside.length) {
    const rare = R.beside.filter((x) => BESIDE_LINES.includes(x.r.kind)), rest = R.beside.filter((x) => !rare.includes(x)).map((x) => x.r);
    lines.push(...sec('곁에 있던 일', [...rare.map((x) => `- ${evLine(ctx, x.r, read)}`), ...(rest.length ? [`- 수만 셈: ${kindCounts(rest)}`] : [])], `${R.beside.length}`));
  }
  // B4: what this character heard this person say, or the host say to this person (world talk file) — B1 sections (b1)
  // after all the old text, never in its counts (나눈 말 etc.); no file: as before
  const b1 = heardSection(ctx, `${k} ${name}${role}가 한 말·${name}에게 한 말`, heard);
  return { text: `${sum}\n${lines.join('\n')}`, hits: R.ask.length + R.give.length + R.together.length + R.talk.length + R.fights.length + R.marked.length + R.near.length + R.beside.length + heard.length, b1 };
}

const FAC_SHOW = 4;   // seen facilities without a recipe list named in the index's game-knowledge line (the rest: a count)
export function indexText(ctx, { enemies, places, mates, noAreaFights, foods }) {
  const store = ctx.store, now = ctx.play;
  // conditions of an enemy row: the latest of its events that has them (old fights have none; nothing is borrowed silently)
  const condOf = (o) => (!o.c ? '그때 조건 모름' : o.cAt === o.last ? diffShort(o.c, ctx.cond) : `${atTime(ctx, o.cT, o.cAt)} ${o.cKind === 'down' ? '쓰러짐' : o.cKind} ${diffShort(o.c, ctx.cond)}`);
  const lastOf = (o) => atTime(ctx, o.lastT, o.last);   // B12 C6 / 기억고침묶음 1: memTime on — "마지막 35분 전" by the real clock
  // every one of them; scores change the order only
  const top = (m) => [...m.values()].sort((a, b) => b.s - a.s);
  const te = top(enemies), tm = top(mates), tp = top(places);
  // B12 C8 (memTime on): the first line is the real time now, "지금 11/16(월) 14:02" (a query's t is written from it)
  const head = `${timeOn(ctx) ? `지금 ${clockAbs(nowMs(ctx) / 1000, true)}\n` : ''}memory_index (${header(ctx).split(' / ')[0]}${ctx.dbSince ? `. ${sinceNote(ctx)}("기록 없음"은 그때부터 0건 — ${DB_ASIDE})` : ''}${ctx.game ? '' : '. 게임 자료 없음(이름은 ObjectID 이름만, game 질의 안 됨)'}${noAreaFights ? `. 장소를 모르는 옛 싸움 ${noAreaFights}개는 장소 칸에 없음` : ''}. 전체 항목(점수순): 적 ${te.length}/전체 ${enemies.size}종, 장소 ${tp.length}/전체 ${places.size}곳, 동료 ${tm.length}/전체 ${mates.size}명. 목표별 결과는 experience. 목차에 없어도 기록이 있을 수 있음)`;
  const sec = [];
  if (te.length) sec.push(['적', te.map((o) => ` ${o.k} ${objName(ctx, o.k)}${o.boss ? '(보스)' : ''} · 싸움 ${o.fights}·쓰러질 때 근처 ${o.downNear}(가장 가까움 ${o.downNearest}) · 마지막 ${lastOf(o)} · ${condOf(o)}`)]);
  if (tp.length) sec.push(['장소', tp.map((o) => o.k.startsWith('cell:')
    ? ` tile:${o.tile.join(',')} · 쓰러짐 ${o.downs || 0}${o.why ? `(원인 ${o.why})` : o.by ? `(가장 가까움 ${keyName(ctx, o.by)})` : ''} ${o.area || ''} · 마지막 ${lastOf(o)}`
    : ` ${o.k} ${areaName(o.k.slice(5))} · 쓰러짐 ${o.downs || 0}·싸움 ${o.fights || 0}${o.fightsEst ? `(그중 장소 추정 ${o.fightsEst})` : ''} · 마지막 ${lastOf(o)}`)]);
  if (tm.length) sec.push(['동료', tm.map((o) => ` ${o.k}${o.role ? ` (${o.role})` : ''} · 부탁받은 일 ${o.rel.ask.length}·주고받은 것 ${o.rel.give.length}·함께 한 일 ${o.rel.together.length}·나눈 말 ${o.rel.talk.length}·함께 싸움 ${o.rel.fights.length}(묶음 ${o.rel.episodes.length}) · 마지막 ${o.last >= 0 ? lastOf(o) : '-'} · {"q":"about","target":"${o.k}"}로 봄`)]);
  // what it ate, one row (foods by count, the latest meal), before '게임 지식'
  if (foods.size) {
    const ml = store.meals().list, meals = ml.length, lastEat = meals ? ml[meals - 1].last.play : -1, lastEatT = meals ? ml[meals - 1].last.t : 0;
    sec.push(['먹은 것', [` ${[...foods].sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1)).map(([k, n]) => `${k} ${objName(ctx, k)} ${n}개`).join(', ')} · 먹은 때 ${meals}번(30초 안에 이어 먹은 것은 한 번) · 마지막 ${atTime(ctx, lastEatT, lastEat)} · {"q":"about","target":"o:키"}나 {"q":"find","text":"먹"}로 봄`]]);
  }
  // B4: what it heard in the world talk, one row (by speaker; the host's lines to other members apart), only with some
  if (ctx.heard?.list.length) {
    const by = new Map(), host = store.meta().hostName;
    const ppl = ctx.heard.list.filter((x) => !x.notice), nt = ctx.heard.list.length - ppl.length;
    for (const { h } of ppl) { const k = h.host ? `${h.from && h.from !== '호스트' ? h.from : host || '호스트'}(호스트)` : h.from || h.fromId; by.set(k, (by.get(k) || 0) + 1); }
    const lx = ppl[0] || ctx.heard.list[0];
    sec.push(['들은 말', [` 월드 대화에서 듣기만 한 말 ${ppl.length}줄${by.size ? `(${[...by].sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1)).map(([k, n]) => `${k} ${n}`).join('·')})` : ''}${nt ? ` · 채팅창 알림 ${nt}줄(게임·모드의 글)` : ''} · 마지막 ${heardWhen(ctx, lx)} · 나눈 말·받은 지시 아님 · {"q":"about","target":"p:말한 이"}나 {"q":"find","text":"낱말"}로 봄`]]);
  }
  if (ctx.view && ctx.game) {
    const nRec = (k) => (ctx.game.in[k]?.crafted_at || []).length;
    // memcache review 1 F2: ties by number, so the same open set gives the same line whatever order known.json had
    const st = [...ctx.view.stations].filter((k) => k !== 'o:6000').sort((a, b) => nRec(b) - nRec(a) || +a.slice(2) - +b.slice(2));
    // facilities without a recipe list that it has seen (repair station, upgrade station, chests …): no station by
    // the rule above, but not unknown either. Those one works at first, storage after; FAC_SHOW by name, the rest counted.
    const works = (k) => (ctx.game.nodes[k]?.facts?.base?.crafting || (ctx.game.nodes[k]?.facts?.base?.inventory?.slotRules || []).length ? 0 : 1);
    const fac = [...ctx.view.open].filter((k) => ctx.view.seen?.has(k) && !nRec(k) && kg.isFacility(ctx.game, k)).sort((a, b) => works(a) - works(b) || +a.slice(2) - +b.slice(2));
    const facN = timeOn(ctx) ? Infinity : FAC_SHOW;   // B12 C8 (memTime on): every one by name (the index has no caps)
    const facText = fac.length ? ` · 레시피 목록이 없는 시설 ${fac.length}종(${fac.slice(0, facN).map((k) => `${k} ${objName(ctx, k)}`).join(', ')}${fac.length > facN ? ` 외 ${fac.length - facN}` : ''})` : '';
    const rules = kg.ruleKeys(ctx.game, ctx.view);
    sec.push(['게임 지식', [` 본 적 있는 제작대 ${st.length}종${st.length ? `(${st.map((k) => `${k} ${objName(ctx, k)}`).join(', ')})` : ''}${facText} · 보이는 레시피 ${ctx.view.recipes.size} · 열린 물체 ${ctx.view.open.size} — 지식일 뿐 지금 쓸 수 있는 제작대가 아님(그건 places·화면 제작대) · game 질의로 봄`,
      ...(rules.length ? [` 게임 규칙 ${rules.length}개(적이 생기는 바닥·기지 안전·적의 길·벽 부수기·방어물 재료 등, 누구나 봄) · {"q":"game","op":"rule","target":"낱말"}로 봄`] : [])]]);
  }
  return [head, ...sec.flatMap(([name, lines]) => [name, ...lines])].join('\n');
}

export const BASE_DEAD = 8;
const DIR_KO = { E: '동', W: '서', N: '북', S: '남' };
// 검수 하-3: chestOpened is also written when the chest was read again without opening it (AIBase.NoteButtonChests) —
// "안을 본 때", what was inside then. Every chest is shared: the line does not say who placed it
export function chestLine(ctx, c, xy) {
  const it = c.items, opened = c.opened > 0;
  const what = !opened ? '안을 본 적 없음' : !it.length ? `안을 본 때 ${unixAgo(ctx, c.opened)}: 비어 있었음`
    : `안을 본 때 ${unixAgo(ctx, c.opened)}: ${it.map((x) => `${shortName(ctx, x.key)}×${x.n}`).join(', ')}`;
  return `tile:${c.x},${c.y} ${shortName(ctx, c.key)}(${xy ? `거리 ${Math.round(dist(xy, c.x, c.y))}, ` : ''}${c.slots > 0 ? `${c.slots}칸 중 빈 칸 ${c.free}, ` : ''}${what}) · 마지막으로 본 때 ${unixAgo(ctx, c.seen)}`;
}
// the bodies of water nearest first: one entry each
export function waterSection(ctx, xy, pools, tileCount, origin = '') {
  const near = pools.map((p) => { let t = null, d = Infinity; for (const w of p.tiles) { const e = dist(xy, w.x, w.y); if (e < d || (e === d && (w.x < t.x || (w.x === t.x && w.y < t.y)))) { d = e; t = w; } } return { p, t, d }; }).sort((a, b) => a.d - b.d || a.t.x - b.t.x || a.t.y - b.t.y);
  const entries = near.map(({ p, t, d }) => `tile:${t.x},${t.y}(거리 ${Math.round(d)}, 이 물가 ${p.tiles.length}칸, 마지막으로 본 때 ${unixAgo(ctx, p.seen)})`);
  return sec(`지금 기억 · 물 ${tileCount}칸(물가 ${pools.length}곳, ${origin}가까운 순)`, entries);
}
// (when the outcome shown was found and in which attempt: a store that keeps it)
const exitText = (ctx, e, xy) => {
  const got = ctx.store.exitResults?.().get(e.key);
  return `tile:${e.x},${e.y}에서 ${DIR_KO[e.dir] || e.dir}쪽(${e.outcome}, ${e.steps}걸음, ${e.visits}번 감, ${got ? `결과 난 때 ${clockAbs(got.t)}${got.run ? `, r:${got.run} 중` : ''}` : '때 모름'}${xy ? `, 거리 ${Math.round(dist(xy, e.x, e.y))}` : ''})`;
};
export function avoidSection(ctx, zones, xy) {
  return sec(`지금 기억 · 피할 곳 ${zones.length}곳(위쪽 판단이 정한 것)`, zones.map(z => `tile:${z.x},${z.y} 반경 ${z.r}(${z.why || '까닭 없음'}, 정한 때 ${unixAgo(ctx, z.set)}${xy && dist(xy, z.x, z.y) <= z.r ? ', 이 자리가 그 안' : ''})`));
}
export function farmSection(ctx, f, xy) {
  let a = 0, b = 0; for (const x of f) if (x.t > 0) { if (!a || x.t < a) a = x.t; if (x.t > b) b = x.t; }
  const n = [...f].sort(byDist(xy))[0];
  return sec(`지금 기억 · 밭 ${f.length}칸`, [`가장 가까운 tile:${n.x},${n.y}(거리 ${Math.round(dist(xy, n.x, n.y))}) · 일군 때 ${a ? (unixAgo(ctx, a) === unixAgo(ctx, b) ? unixAgo(ctx, a) : `${unixAgo(ctx, a)}~${unixAgo(ctx, b)}`) : '때 모름'}`]);
}
// 막힌 길 and 막다른 길 (검수 중-2): the first in full, the dead ends after it with the base ones counted only
// home (review-B1 반영 확인 4, memall): a near of radius <= BASE_DEAD lists the dead ends by the core / a base too (else they
// are only counted, and no query listed them)
export function exitSections(ctx, blocked, dead, xy, order, home0 = false) {
  const far = home0 ? dead : dead.filter((e) => !e.home), home = dead.length - far.length;
  return [...sec(`지금 기억 · 막힌 길 ${blocked.length}곳(가다가 막힌 출구: 고른 출구가 막힘·사라짐, 고른 쪽 끝이 막힘·이어지는 통로 없음·통로가 여럿, 지나온 통로로 도는 순환, 이동 실패 — ${order})`, blocked.map((e) => exitText(ctx, e, xy))),
    ...sec(`지금 기억 · 막다른 길 ${dead.length}곳(통로 끝 — ${order}${home ? `, 코어·기지 ${BASE_DEAD}칸 안의 ${home}곳은 셈만 — 보려면 {"q":"near","place":"base","radius":${BASE_DEAD}}` : ''})`, far.map((e) => exitText(ctx, e, xy)), dead.length > 0)];
}

const stockChestBaseMap = new WeakMap();

function stockBaseAt(st, xy) {
  if (!st?.has || !Array.isArray(st.chests)) return undefined;
  let map = stockChestBaseMap.get(st);
  if (!map) {
    map = new Map();
    for (const c of st.chests) {
      const k = `${c.x},${c.y}`;
      if (!map.has(k) || c.base !== '') map.set(k, c.base !== '');
    }
    stockChestBaseMap.set(st, map);
  }
  return map.get(xy);
}

// Base chests are omitted from spatial chest memory so live body.stock (or team.base) is the single source of truth.
// When a tile is present in ctx.stock.chests, its base flag is authoritative; base_bounds only suppresses tiles absent from stock.
export function isBaseChest(ctx, c) {
  if (!c) return false;
  const xy = `${c.x},${c.y}`;
  const known = stockBaseAt(ctx?.stock, xy);
  if (known !== undefined) return known;
  if (ctx?.baseChests?.has(xy)) return true;
  return isInBaseBounds(ctx?.stock, c.x, c.y);
}
export const baseChestCountNote = (n) => `[기지 상자 ${n}개 — 최신 내용은 이번 보고의 team.base·chests 참고]`;
export const BASE_CHEST_INSIDE_NOTE = '[기지 상자 내용은 이번 보고의 team.base·chests 참고]';

export function basePlaceLabel(baseId) {
  return !baseId || baseId === 'base' ? '본 기지' : `전초기지 ${baseId}`;
}

export function baseChestFreshness(ctx, c) {
  const kind = c.fromTable && c.tableLive
    ? (c.tableStale ? '기지 표·오래됨' : '기지 표')
    : '열람 기억';
  return c.openedUnix > 0 ? `${kind}, ${unixAgo(ctx, c.openedUnix)}` : kind;
}

export function baseItemLabel(ctx, itemId, withKey = false) {
  const k = ctx?.store?.objKey?.(itemId) || ctx?.game?.byName?.get(itemId) || '';
  if (!k) return itemId;
  const name = shortName(ctx, k);
  return withKey ? `${name} ${k}` : name;
}

export function liveBaseCountNote(chests, outposts = []) {
  const list = Array.isArray(chests) ? chests : [];
  const mainN = list.filter((c) => c.base === 'base').length;
  const outN = list.length - mainN;
  const parts = [];
  if (mainN > 0) parts.push(`본 기지 ${mainN}개`);
  if (outN > 0) parts.push(`전초기지 ${outN}개`);
  const scopeDesc = parts.length ? `(${parts.join(', ')})` : '';
  const outHint = outposts.length ? ` · 전초기지는 {"q":"near","place":"${outposts[0]}","show":["chest"]}` : '';
  return `[기지 상자 ${list.length}개${scopeDesc} — 상세는 {"q":"near","place":"base","show":["chest"]}${outHint}]`;
}

export function liveBaseChestLine(ctx, c, xy, matchedItems = null) {
  const place = basePlaceLabel(c.base);
  const roleTag = c.role?.tag ? `${c.role.tag} ` : '';
  const idText = c.key || `chest:${c.id || 'InventoryChest'}@${c.x},${c.y}`;
  const meta = [];
  if (xy) meta.push(`거리 ${Math.round(dist(xy, c.x, c.y))}`);
  if (c.slots != null && c.slots > 0 && c.free != null) meta.push(`${c.slots}칸 중 빈 칸 ${c.free}`);
  meta.push(baseChestFreshness(ctx, c));
  if (c.noway) meta.push('가는 길 없음');
  let body;
  if (!c.opened) {
    body = '안을 아직 못 봄';
  } else if (Array.isArray(matchedItems)) {
    body = matchedItems.map(([id, n]) => `${baseItemLabel(ctx, id, true)}×${n}`).join(', ');
  } else if (!c.items || typeof c.items !== 'object') {
    body = '내용 확인 안 됨';
  } else {
    const entries = Object.entries(c.items).filter(([, n]) => n > 0).sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1));
    body = !entries.length
      ? '비어 있음'
      : entries.map(([id, n]) => `${baseItemLabel(ctx, id)}×${n}`).join(', ');
  }
  return `${place} ${roleTag}${idText}(${meta.join(', ')}): ${body}`;
}

export function liveBaseChestSection(ctx, chests, xy, titlePrefix = '지금 기억 · 기지 상자') {
  if (!Array.isArray(chests) || !chests.length) return [];
  const accessible = chests.filter((c) => !c.noway);
  const noway = chests.filter((c) => c.noway);
  const ordered = [...accessible, ...noway];
  const rows = ordered.map((c) => liveBaseChestLine(ctx, c, xy));
  const note = `접근 가능 ${accessible.length}개${noway.length ? `, 가는 길 없음 ${noway.length}개` : ''}, 가까운 순`;
  return sec(`${titlePrefix} ${ordered.length}개(${note})`, rows);
}

// near show + chest: the chests outside the base
export function chestSection(ctx, ch, xy, skipBaseNote = false) {
  if (!ch.length) return [];
  const outside = ch.filter((c) => !isBaseChest(ctx, c)), baseCount = ch.length - outside.length;
  if (!outside.length) return !skipBaseNote && baseCount > 0 ? [baseChestCountNote(baseCount)] : [];
  const seen = outside.filter((c) => c.opened > 0), unseen = outside.filter((c) => !(c.opened > 0));
  const rows = seen.map((c) => chestLine(ctx, c, xy));
  let oldest = 0; for (const c of unseen) if (c.seen > 0 && (!oldest || c.seen < oldest)) oldest = c.seen;
  if (unseen.length) rows.push(`안을 본 적 없음 ${unseen.length}개(가까운 순, 자리만): ${unseen.map((c) => `tile:${c.x},${c.y}`).join(' · ')} · 마지막으로 본 때(가장 오래된 것) ${oldest ? unixAgo(ctx, oldest) : '때 모름'}`);
  const res = sec(`지금 기억 · 상자 ${outside.length}개(가까운 순 — 안을 본 ${seen.length}개는 내용까지${unseen.length ? `, 안을 본 적 없는 ${unseen.length}개는 자리만 한 줄로` : ''})`, rows);
  if (!skipBaseNote && baseCount > 0) res.push(baseChestCountNote(baseCount));
  return res;
}
