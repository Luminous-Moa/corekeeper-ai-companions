import * as kg from '../knowledge/kg.mjs';
import { displayKo } from './item-names.mjs';
import { BIOME_KO, HEARD_SHOW, LINKS, NOTICE_KEEP, byDist, cellCenter, dist, measuredGot, observedCount, playAt, strip } from './memderive.mjs';
import { isInBaseBounds } from './stock.mjs';

// Importance of an event kind for the index and the order of results (design 4.1: downs first).
// session_end (접속 끝 지시 처리, 2026-11-15): the join's boundary, in the index only while the bridge's lastJoinOrders is on
const IMP = { down: 10, boss_kill: 9, boss_seen: 7, fight: 4, goal_end: 3, area_enter: 2, base_set: 5, item_first: 2, plan_result: 1, goal_start: 1, goal_continue: 0.5, eat: 0.5, back_up: 0.3, session_start: 0, session_end: 0 };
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
// U2-a (front capEntries): the time of a line read back as unix seconds by the same now — the head of an event line
// ("[e:12] 83분 전 …", "[e:12] 어제 23:10 …", "[e:12] 11/14 20:05 …") or the end of an attempt line (", 끝 3시간 전"); the
// year of "11/14": the latest not after now, as t reads it. null when the line has none. "83분 전" / "방금" of a record
// without a real time (its play time) reads as today's real time too (the text does not tell them apart); a play time in
// hours ("1.5시간 전") does not read.
const TAG_T = '(방금|(\\d+)분 전|(\\d+)시간 전|어제 (\\d{2}):(\\d{2})|(\\d{1,2})\\/(\\d{1,2}) (\\d{2}):(\\d{2}))';
const TAG_HEAD = new RegExp(`^\\[e:\\d+(?:~\\d+)?\\] ${TAG_T}(?= )`), TAG_END = new RegExp(`, 끝 ${TAG_T}(?=$|[ ;·,])`, 'g');
export function tagUnix(line, now) {
  let m = TAG_HEAD.exec(line);
  if (!m && /^\[r:/.test(line)) for (const x of line.matchAll(TAG_END)) m = x;   // the attempt line's last ", 끝 …"
  if (!m) return null;
  const at = (base, h, mi) => { if (base == null) return null; const d = new Date(base); d.setHours(+h, +mi, 0, 0); return d.getTime() / 1000; };
  if (m[1] === '방금') return Math.floor(now / 1000);
  if (m[2] != null) return Math.floor(now / 1000) - +m[2] * 60;
  if (m[3] != null) return Math.floor(now / 1000) - +m[3] * 3600;
  if (m[4] != null) return at(prevDay(now), m[4], m[5]);
  return at(yearDate(+m[6], +m[7], now), m[8], m[9]);
}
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
  const tail = places == null ? '어디서 봤는지는 남지 않음' : places > 0 ? `본 자리 ${places}곳 기억(아래 지금 기억)` : '기억한 자리 0곳(다시 보면 자리를 기억함)';
  return `${base} — ${tail}`;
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
// B11 (N2, design 2.5): with ctx._lines open (runQuery, memTime on only) every event, attempt and heard line drawn is also
// collected as {text, kind, id|run|h, t, play}; never otherwise (the default result object has no lines)
function heardLine(ctx, x) { const t = heardLine0(ctx, x); if (ctx._lines) ctx._lines.push({ text: t, kind: 'heard', h: x.h.id, t: x.h.t, play: x.play ?? null }); return t; }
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
// The heard lines as B1 sections (memall 2026-11-15, the B1 section rule of 검수 review-B1 상-1): one section of the
// people's lines (family 들은 말) and, after it, one of the notices among them (family 채팅창 알림: the game's / the mod's
// lines in the chat window) — "[들은 말 · <what> N(…, 최근 것부터[, 10개만 — 더 보려면 …])]" and one "- [h:…] …" entry per
// line; what is left out is counted in the header, never as an entry. At the end of the query's result (b1), after the B1
// sections of the same key; the old result (up to the first section header) stays as it was.
// cap: how many of each (the latest), Infinity for all; how: the queries that list the rest
const HEARD_MORE = '{"q":"when","ago_min":[분,분],"kind":"heard"} 또는 {"q":"find","text":"낱말"}';
// lost (review-B4 L-4): the game / command notices no longer kept (only the latest NOTICE_KEEP are), said in the notice
// header when the query looked among them — never read as "no notice then"
export const more = (n, shown, how) => (n > shown ? `, ${shown}개만${how ? ` — 더 보려면 ${how}` : ''}` : '');
const lostNote = (lost) => (lost > 0 ? `, 그 밖 오래된 알림 ${lost}개는 남기지 않음(게임·명령 알림은 최근 ${NOTICE_KEEP}개만)` : '');
function heardSection(ctx, what, rows, cap = HEARD_SHOW, how = HEARD_MORE, lost = 0) {
  const one = (fam, rs, head, h, ls = 0) => (rs.length || ls ? [`[${fam} · ${what} ${rs.length}(${head}, 최근 것부터${more(rs.length, cap, h)}${lostNote(ls)})]`, ...rs.slice(0, cap).map((x) => `- ${heardLine(ctx, x)}`)] : []);
  return [...one('들은 말', rows.filter((x) => !x.notice), HEARD_HEAD, how), ...one('채팅창 알림', rows.filter((x) => x.notice), NOTICE_HEAD, how.replace('"kind":"heard"', '"kind":"notice"'), lost)];
}
// a time window's heard lines (oldest first): per section the latest cap, the earlier ones counted in the header — without a
// kind HEARD_SHOW (with the kind that lists them), with "kind":"heard"/"notice" HEARD_KIND (game notices may be hundreds an
// hour)
const HEARD_KIND = 50;
function heardWindow(ctx, rows, cap = HEARD_SHOW, lost = 0) {
  const one = (fam, rs, head, kind, ls = 0) => {
    if (!rs.length && !ls) return [];
    const shown = rs.slice(-cap), cut = rs.length - shown.length;
    return sec(`${fam} · 이 구간 ${rs.length}(${head}, 시간순${cut ? `, 최근 ${shown.length}개만 — 앞쪽 ${cut}개는 ${cap === HEARD_SHOW ? `같은 구간에 "kind":"${kind}"로 모두` : '더 좁은 ago_min'}` : ''}${lostNote(ls)})`, shown.map((x) => heardLine(ctx, x)), true);
  };
  return [...one('들은 말', rows.filter((x) => !x.notice), HEARD_HEAD, 'heard'), ...one('채팅창 알림', rows.filter((x) => x.notice), NOTICE_HEAD, 'notice', lost)];
}

export function objName(ctx, k) {
  if (k.startsWith('n:')) return k.slice(2);
  const n = ctx.game?.nodes[k];
  if (!n) return k;
  return n.ko ? `${n.ko}(${n.name})` : n.name;
}
const areaName = (a) => (BIOME_KO[a] ? `${BIOME_KO[a]}·${a}` : a);
const keyName = (ctx, k) => (k.startsWith('o:') || k.startsWith('n:') ? objName(ctx, k) : k.startsWith('area:') ? areaName(k.slice(5)) : k.startsWith('p:') ? k.slice(2) : k);

const lv = (c) => (c ? `무기 Lv${c.w ?? '?'}·방어구 Lv${c.a ?? '?'}·최대 체력 ${c.hp ?? '?'}` : '모름');
function diff(then, now) {
  if (!then) return '그때 조건 모름';
  const r = [];
  const p = (lab, a, b) => (a != null && a >= 0 && b != null && b >= 0 && a !== b ? `${lab} ${a}(지금 ${b})` : a != null && a >= 0 ? `${lab} ${a}` : null);
  const w = p('무기 Lv', then.w, now?.w), a = p('방어구 Lv', then.a, now?.a);
  if (w) r.push(w.replace('Lv ', 'Lv')); if (a) r.push(a.replace('Lv ', 'Lv'));
  if (then.hp > 0) r.push(now?.hp > 0 && Math.abs(now.hp - then.hp) >= Math.max(10, then.hp / 10) ? `최대 체력 ${then.hp}(지금 ${now.hp})` : `최대 체력 ${then.hp}`);
  return r.length ? `그때 ${r.join('·')}` : '그때 조건 모름';
}
function diffShort(then, now) {
  if (!then) return '그때 조건 모름';
  const r = [];
  if (then.w >= 0 && now?.w >= 0 && then.w !== now.w) r.push(`무기 Lv${then.w}(지금 ${now.w})`);
  if (then.a >= 0 && now?.a >= 0 && then.a !== now.a) r.push(`방어구 Lv${then.a}(지금 ${now.a})`);
  if (then.hp > 0 && now?.hp > 0 && Math.abs(now.hp - then.hp) >= Math.max(10, then.hp / 10)) r.push(`최대 체력 ${then.hp}(지금 ${now.hp})`);
  return r.length ? `그때 ${r.join('·')}` : '그때 장비 지금과 같음';
}
const tileText = (pl) => (pl ? `${pl.est ? '(장소 추정) ' : ''}타일 ${pl.tile ? pl.tile.join(',') : cellCenter(...pl.cell).join(',') + '(16칸 묶음 가운데)'}` : '장소 모름');

// 쓰러진 원인 (2026-11-11): one cause of a down as the record's d.by gives it
function byText(ctx, b) {
  const what = b.kind === 'explosion' ? `폭발${b.key ? ` ${keyName(ctx, b.key)} ${b.key}` : b.name ? ` ${b.name}` : ''}` : b.kind === 'enemy' ? `${keyName(ctx, b.key)} ${b.key}` : b.kind === 'dot' ? `지속 피해 상태 ${b.name}`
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
function mealLine(ctx, r) {
  const m = ctx.store.meals().of.get(r) || { evs: [r], first: r, last: r, play0: r.play, foods: r.foods || [], n: r.n, secs: r.secs, hunger: r.hunger };
  const f = m.first, many = m.foods.length > 1 || m.n > 1, pl = ctx.store.place(f);
  const inRun = f.run && ctx.store.run(f.run) ? ` · ${ctx.store.run(f.run).key} 중` : f.run ? ' · 목표 중' : '';
  return `[e:${m.evs.length > 1 ? `${f.id}~${m.last.id}` : f.id}] ${atTime(ctx, f.t, m.play0)} 먹음 ${m.foods.map((x) => `${keyName(ctx, x.key)} ${x.key}×${x.n}${x.add > 0 ? `(하나에 배고픔 +${x.add})` : ''}${x.var ? `(변형 ${x.var})` : ''}`).join(', ')}`
    + `${many ? ` · ${Math.round(m.secs)}초 동안 ${m.n}개${m.evs.length > 1 ? `(이어 먹은 ${m.evs.length}번을 한 끼로)` : ''}` : ''}${m.hunger >= 0 ? ` · ${m.evs.length > 1 ? '마지막 입 때' : '먹을 때'} 배고픔 ${m.hunger}` : ''} ${tileText(pl)}${inRun}`;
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

function evLine(ctx, r, read) {
  const t = evLine0(ctx, r, read);
  const clean = read?.unmarkFarm?.(t) ?? t;
  if (ctx._lines) ctx._lines.push({ text: clean, kind: 'event', id: r.id, t: r.t, play: r.play });
  return read?.markFailRef && actFailComplete(r) ? read.markFailRef(r.id, t) : t;
}
function evLine0(ctx, r, read) {
  const now = ctx.play, pl = ctx.store.place(r);
  const head = `[e:${r.id}] ${atTime(ctx, r.t, r.play)}`;   // B12 C6 / 기억고침묶음 1: memTime on — the real time alone ("83분 전", "어제 23:10")
  const inRun = r.run && ctx.store.run(r.run) ? ` · ${ctx.store.run(r.run).key} 중` : r.run ? ' · 목표 중' : '';
  switch (r.kind) {
    case 'down': {
      const [n0, ...rest] = r.enemies || [];
      // I5 (2026-11-12): what it was doing as it fell. A down outside any goal attempt says so ('목표 없음'), so the
      // reader does not fill the gap with the attempts around it (실기 4판: "구리 25 캐던 중", wrong); the mod's d.goal /
      // d.doing (record fix R1) when written.
      const doing = `${!r.run ? ` · ${r.goalThen ? `그때 목표 ${r.goalThen}` : '목표 없음'}` : ''}${r.doing ? ` · 하던 일 ${r.doing}` : ''}${r.lastChoice ? ` · 마지막 선택 ${r.lastChoice}` : ''}`;
      if (r.by) return `${head} 쓰러짐(원인: ${r.by.map((b) => byText(ctx, b)).join(', ')}${r.near ? `; 가까이 있던 적(때렸는지는 모름) ${keyName(ctx, r.near)} ${r.near}` : ''}${(r.enemies || []).length ? `; 그때 보이던 적 ${r.enemies.map((k) => keyName(ctx, k)).join('·')}` : ''}) ${tileText(pl)} ${r.area}${inRun}${doing} · ${diff(r.c, ctx.cond)}`;
      return `${head} 쓰러짐(${n0 ? `가장 가까움: ${keyName(ctx, n0)} ${n0}` : '원인 모름'}${rest.length ? `, 근처 ${rest.map((k) => keyName(ctx, k)).join('·')}` : ''}) ${tileText(pl)} ${r.area}${inRun}${doing} · ${diff(r.c, ctx.cond)}`;
    }
    case 'fight':
      return `${head} 싸움 ${Math.round(r.secs)}초(${(r.enemies || []).map(([k, n]) => `${keyName(ctx, k)}×${n}`).join(', ')}), 쓰러짐 ${r.downs}${r.with?.length ? `, 함께 ${r.with.join('·')}` : ''}${r.boss ? `, 보스 ${r.boss}` : ''}${r.damage != null ? `, 받은 피해 ${r.damage}, 끝 체력 ${r.endHp}/${r.maxHp}` : ''}${r.fell && Object.keys(r.fell).length ? `, 쓰러진 적 ${Object.entries(r.fell).map(([k, n]) => `${k}×${n}`).join(', ')}(누가 쳤는지 모름)` : ''} ${tileText(pl)}${inRun} · ${diff(r.c, ctx.cond)}`;
    case 'problem': return `${head} 문제 보고: "${r.text}" (전에 ${ctx.member}가 한 말, 관찰 아님)`;
    case 'order': { const h = r.host || ctx.store.meta().hostName || '호스트';
      // 접속 끝 지시 처리: a close at the join's end is the game's fact, never shown as the character's reading
      if (r.atEnd) return `${head} ${h}의 지시 "${r.text}"(${h}가 실제로 한 말) ${r.was}→${r.now} · 접속이 끝나 닫힘${endWhy(r.why)}`;
      return `${head} ${h}의 지시 "${r.text}"(${h}가 실제로 한 말) ${r.was}→${r.now}${r.why ? ` · ${ctx.member}의 해석: "${r.why}" (관찰 아님)` : ''}`; }
    case 'session_end': return `${head} 접속 끝(${r.reason || '까닭 모름'})${r.closed ? ` · 그때 열린 지시 ${r.closed}개를 닫음` : ''}`;
    case 'chat': return `${head} ${chatText(ctx, r)}`;
    case 'boss_seen': return `${head} 보스를 봄 ${keyName(ctx, r.boss)} ${r.boss} ${tileText(pl)}`;
    case 'boss_kill': return `${head} 보스가 쓰러지는 것을 봄 ${keyName(ctx, r.boss)}${r.with?.length ? `(함께 ${r.with.join('·')})` : ''}`;
    case 'area_enter': return `${head} 지역 들어감 ${areaName(r.area)}${r.first ? '(처음)' : ''}${r.with?.length ? ` 함께 ${r.with.join('·')}` : ''}`;
    case 'item_first': return `${head} 처음 얻음 ${keyName(ctx, r.item)} ${r.item}`;
    case 'eat': return mealLine(ctx, r);
    case 'base_set': return `${head} ${BASE_WHAT[r.which] || '기지를 정함'}(${r.by}) ${tileText(pl)}`;
    case 'goal_start': return `${head} 목표 시작 ${r.key}×${r.count}(${r.source})`;
    case 'goal_continue': return `${head} 같은 목표를 다시 받음 ${r.key}`;
    // (B12: one lines entry, the event's — B11 result 4-10; review-7 중2: the end time is the head's, so only the end place)
    case 'goal_end': { const u = ctx.store.run(r.run); return `${head} ${runLine0(ctx, u, true, read)}`; }
    case 'plan_result': return `${head} 판단 ${r.result}: ${r.decision} ${r.goal}${r.why || r.say ? ` — "${r.why || r.say}" (전에 ${ctx.member}가 한 말, 관찰 아님)` : ''}${r.reason ? ` (버린 까닭: ${r.reason})` : ''}`;
    case 'back_up': return `${head} 코어에서 다시 일어남`;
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
    default: return `${head} ${r.kind}`;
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

function successPlaces(a, show, mixed) {
  const columns = new Map();
  const invalid = new Set(a.invalidTiles);
  let known = 0, duplicate = 0;
  for (const [i, [x, y]] of a.tiles.entries()) {
    if (invalid.has(i)) continue;
    if (!columns.has(x)) columns.set(x, new Set());
    const ys = columns.get(x);
    if (ys.has(y)) duplicate++;
    else { ys.add(y); known++; }
  }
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

function progressText(read, value) {
  return value && read?.markFarm ? read.markFarm(value) : value;
}

// One note per query, only on a completion that is actually displayed.
function storeLimit(key, read) {
  return /^store(:|$)/.test(key) && read?.firstStore?.() ? progressText(read, ' (단계 기준, 전량·현재 잔량 미확인)') : '';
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
  return out + drop + progressText(read, farmResults(u, read));
}

export function runLine(ctx, u, noEndTime = false, read = null, opts = null) { const t = runLine0(ctx, u, noEndTime, read, opts); if (ctx._lines && u) ctx._lines.push({ text: read?.unmarkFarm?.(t) ?? t, kind: 'run', run: u.run, t: u.t1 ?? null, play: u.play1 ?? null }); return t; }
function runLine0(ctx, u, noEndTime = false, read = null, opts = null) {
  if (!u) return '(목표 기록 없음)';
  const out = outWord(u.outcome, u.cause, u.by);
  const tool = u.c && u.c.t != null ? ` · 그때 캐는 도구 Lv${u.c.t}${ctx.cond?.t != null && ctx.cond.t !== u.c.t ? `(지금 ${ctx.cond.t})` : ''}` : '';
  return `[r:${u.run}] ${u.key}${u.count ? `×${u.count}` : ''} → ${out}${u.cls ? `(${CLS_KO[u.cls] || u.cls})` : ''}${runProgress(u, read, opts)}, ${Math.round(u.secs / 60)}분${u.downs ? `, 쓰러짐 ${u.downs}(${u.downBy.map((k) => keyName(ctx, k)).join('·')})` : ''}${u.area ? `, ${u.area}` : ''}${u.source ? `, ${u.source}` : ''}${tool}${timeOn(ctx) ? runEnd(ctx, u, noEndTime) : ''}`;
}
// B12 C6 (memTime on; v1 11.2): where the attempt ended — its end event's place, as placedNote finds it (an exact tile; a
// cell's centre "(16칸 묶음 가운데)"; a guessed one "(장소 추정)"), nothing when unknown — then ", 끝 3시간 전" (t1, else t0; 기억고침묶음 1: clockRel)
function runEnd(ctx, u, noEndTime = false) {
  const end = u.ev != null ? ctx.store.row(u.ev) : null, pl = end ? ctx.store.place(end) : null;
  const at = pl ? ` · 끝 자리 tile:${(pl.tile || cellCenter(...pl.cell)).join(',')}${pl.tile ? '' : '(16칸 묶음 가운데)'}${pl.est ? '(장소 추정)' : ''}` : '';
  const t = u.t1 > 0 ? u.t1 : u.t0 > 0 ? u.t0 : 0;
  return `${at}${t && !noEndTime ? `, 끝 ${clockRel(t, nowMs(ctx))}` : ''}`;
}

const score = (ctx, r) => (IMP[r.kind] ?? 1) * (r.kind === 'fight' && r.downs ? 2 : 1) * Math.pow(0.5, Math.max(0, ctx.play - r.play) / HALF_LIFE);

const CHAIN_KEYS = 12;
function chainSummary(ctx, rs, read) {
  const by = {}; for (const u of rs) by[u.outcome] = (by[u.outcome] || 0) + 1;
  const keys = new Map();
  for (const u of [...rs].sort((a, b) => a.play1 - b.play1)) { const o = keys.get(u.key) || { n: 0, by: {}, last: null }; o.n++; o.by[u.outcome] = (o.by[u.outcome] || 0) + 1; o.last = u; keys.set(u.key, o); }
  // each goal with the attempt id of its latest attempt ([r:…]: {"q":"follow","id":"r:…"} opens it)
  const kl = [...keys].slice(0, CHAIN_KEYS).map(([k, o]) => {
    const result = o.n > 1
      ? `${o.n}번(${Object.entries(o.by).map(([x, n]) => `${OUT_KO[x] || x} ${n}`).join('·')})${o.by.completed ? storeLimit(k, read) : ''}`
      : `${OUT_KO[o.last.outcome] || o.last.outcome}${runProgress(o.last, read)}`;
    return `${k} ${result} [r:${o.last.run}]`;
  });
  const last = [...rs].sort((a, b) => b.play1 - a.play1)[0];
  return `시도 ${rs.length}(${Object.entries(by).map(([o, n]) => `${OUT_KO[o] || o} ${n}`).join(', ')}) · 목표별: ${kl.join(', ')}${keys.size > CHAIN_KEYS ? ` 외 ${keys.size - CHAIN_KEYS}` : ''} · 마지막: ${runLine(ctx, last, false, read)}`;
}

function episodeLine(ctx, ep, name) {
  if (ep.length === 1) return evLine(ctx, ep[0]);
  const now = ctx.play, en = new Map(), others = new Set(), goals = new Set(), places = new Set();
  let downs = 0, secs = 0;
  for (const f of ep) {
    for (const [k, n] of f.enemies || []) en.set(k, (en.get(k) || 0) + n);
    for (const w of f.with || []) if (strip(w) !== name) others.add(strip(w));
    downs += f.downs || 0; secs += f.secs || 0;
    const u = f.run && ctx.store.run(f.run); if (u) goals.add(u.key);
    places.add(tileText(ctx.store.place(f)));
  }
  const span = Math.max(1, Math.round((ep.at(-1).play - ep[0].play) / 60));
  return `${atTime(ctx, ep.at(-1).t, ep.at(-1).play)} 싸움 묶음 ${ep.length}번(${span}분 사이, 싸운 시간 ${Math.round(secs)}초): ${[...en].map(([k, n]) => `${keyName(ctx, k)}×${n}`).join(', ')}, 쓰러짐 ${downs}${others.size ? `, 함께 ${[...others].join('·')}` : ''} · ${[...places].join(' / ')}${goals.size ? ` · ${[...goals].join('·')} 중` : ''} · 사건 ${ep.map((f) => `e:${f.id}`).join(',')}({"q":"follow","id":"e:번호"}로 하나씩)`;
}

// ---------------------------------------------------------------- wide results
// Above WIDE_CAP, summarize minor events by kind and suggest narrower queries.
// Keep up to KEEP_MAX individual lines by priority, including orders, chat, decisions and goal outcomes.
// Keep all find matches. For about-player results only fight episodes are limited to the latest SEC_CAP.
const WIDE_CAP = 25, KEEP_MAX = 100, SEC_CAP = 10, WIDE_SHARE = 0.3;
// 제작쪽 실기결함 2 (2026-11-13): the world's bases — what a base_set record changed (its d.which; older records: '기지를 정함')
const BASE_WHAT = { main: '본 기지를 정함', main_core: '본 기지를 코어로 되돌림', outpost: '전초기지를 더함', outpost_removed: '전초기지를 뺌' };
const KIND_KO = { down: '쓰러짐', fight: '싸움', goal_end: '목표 끝', goal_start: '목표 시작', goal_continue: '같은 목표 다시', order: '지시', chat: '말', plan_result: '판단', item_first: '처음 얻음', eat: '먹음', area_enter: '지역 들어감', back_up: '다시 일어남', boss_seen: '보스 봄', boss_kill: '보스 쓰러짐', base_set: '기지 정함', problem: '문제 보고', avoid_set: '피할 곳 정함', avoid_clear: '피할 곳 풂', session_end: '접속 끝' };
// 검수 1-2: goal_start is counted too (its attempt's goal_end line says it); what stays is ranked here by tier first —
// downs, a new instruction, the host's words (and bosses, the base, problem reports) / goal ends, the other instruction
// changes, first items / plan answers, the character's own words — then by score (the index's IMP puts a new
// instruction at 1, beside the plan answers: e:5 '구리 풀세트' fell out of play2 [30,0])
// avoid_set / avoid_clear (M2 L8) are not minor: few (one per changed zone of an answer), and each is a decision that
// explains where the character would not go ("왜 거기 안 가?"); the cleared ones are kept nowhere else (avoid-zones.json
// has the zones on now only). Ranked with the decisions (tier 2).
// 접속 끝 지시 처리 (only while joinEnd): session_end is minor like session_start; a close at the join's end (받음→접속끝 too)
// is not a new instruction: tier 1
const MINOR = ['fight', 'area_enter', 'back_up', 'goal_continue', 'session_start', 'goal_start', 'session_end'];
const tierOf = (r) => (r.kind === 'down' || r.kind === 'boss_seen' || r.kind === 'boss_kill' || r.kind === 'base_set' || r.kind === 'problem' || (r.kind === 'order' && r.was === '받음' && !r.atEnd) || (r.kind === 'chat' && r.role === 'host') ? 0
  : r.kind === 'goal_end' || r.kind === 'goal_start' || r.kind === 'order' || r.kind === 'item_first' ? 1 : 2);
const keepKind = (r) => !MINOR.includes(r.kind);
// list: events in the order to show. Returns the lines (all of them when within cap).
// keep: which kinds stay lines (an area key: goal ends there are many and say little about the place — counted)
const keepPlace = (r) => keepKind(r) && r.kind !== 'goal_end' && r.kind !== 'goal_start';
// near show (near-선택조회 검수 문제 1·2·3, HEAD 결정): named — the lines of the minor kinds the show named (the latest
// WIDE_CAP of each), kept outside the KEEP_MAX ranking, so other sections asked with them never push them out; keep stays
// keepKind, so the going-on attempt's goal_start rule holds as without show; dropEmpty — no count line when nothing is
// left to count. Without them (no show, the other callers): as before, byte for byte.
function compactLines(ctx, list, hint, cap = WIDE_CAP, keep = keepKind, { named = null, dropEmpty = false, fold = null, read } = {}) {
  if (list.length <= cap) return list.map((r) => evLine(ctx, r, read));
  // the start of an attempt with no end yet (going on) has no goal_end line to stand for it: it stays (Q6 [10,0])
  let shown = list.filter((r) => !named?.has(r) && !fold?.counted.has(r) && (keep(r) || (keep === keepKind && r.kind === 'goal_start' && r.run && !ctx.store.run(r.run))));
  if (shown.length > KEEP_MAX) {
    const tier = (r) => fold?.priority.has(r) ? -1 : tierOf(r);
    shown.sort((a, b) => tier(a) - tier(b) || score(ctx, b) - score(ctx, a) || b.play - a.play);
    shown.length = KEEP_MAX;
  }
  const s = new Set(named ? [...shown, ...named] : shown), rest = list.filter((r) => !s.has(r)), by = {};
  for (const r of rest) { const n = r.kind === 'chat' ? (r.role === 'me' ? '내 말' : '말') : (!LINKS.heard && (r.kind === 'avoid_set' || r.kind === 'avoid_clear') ? r.kind : KIND_KO[r.kind] || r.kind); by[n] = (by[n] || 0) + 1; }
  const rows = list.filter((r) => s.has(r));
  if (fold) {
    const group = (r) => named?.has(r) ? 0 : fold.priority.has(r) ? 1 : 2;
    rows.sort((a, b) => group(a) - group(b));
  }
  const lines = rows.map((r) => evLine(ctx, r, read));
  return dropEmpty && !rest.length ? lines : [...lines, `(줄 ${list.length}개 가운데 ${rest.length}개는 종류만 셈: ${Object.entries(by).map(([n, c]) => `${n} ${c}`).join(', ')}${fold ? '' : ' — ' + hint})`];
}
const capRows = (rows, hint) => (rows.length <= SEC_CAP ? rows : [...rows.slice(0, SEC_CAP), `  (그 밖 오래된 ${rows.length - SEC_CAP}개 — ${hint})`]);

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

// 기억 SQLite B11 (N5, design 2.4): + the families 곁 (the people near at a shown attempt's end) and 이어짐 (follow e:'s avoid
// zone and attempt end), given by a DbStore only (FileStore has no nearby / zoneOf): the file path never has them
export const B1_HEAD = /^\[(지금 기억|내 말|계획|들은 말|채팅창 알림|곁|이어짐) · .*\]$/;
const sec = (head, entries, always = false) => (entries.length || always ? [`[${head}]`, ...entries.map((e) => `- ${e}`)] : []);

export { CLS_KO, HEARD_KIND, MINOR, OUT_KO, WIDE_CAP, WIDE_SHARE, areaName, atPlay, atTime, byText, capRows, chainSummary, compactLines, diffShort, episodeLine, evLine, heardLine, heardSection, heardWhen, heardWindow, keepKind, keepPlace, keyName, oneMeal, score, sec, shortName, unixAgo };

function candidateRuns(rs, read, count) {
  if (!rs?.length) return '';
  const last = new Map();
  for (const u of rs) if (!last.has(u.key) || u.play1 > last.get(u.key).play1) last.set(u.key, u);
  const items = [...last.values()].map(u => `${u.key} ${outWord(u.outcome, u.cause, u.by)}${runProgress(u, read)} [r:${u.run}]`);
  return ` · 후보${count ? ' ' + rs.length : ''}(귀속 미확정, 목표별 마지막): ${items.join(', ')}`;
}

export function playerSection(ctx, k, R, heard, read) {
  const name = k.slice(2), now = ctx.play;
  const role = R.isHost ? '(호스트)' : '';
  const last = R.lastT > 0 ? atTime(ctx, R.lastT, R.last) : R.last >= 0 ? atPlay(ctx, R.last) : '-';
  const sum = `${k} ${name}${role}: 부탁받은 일 ${R.ask.length} · 주고받은 것 ${R.give.length} · 함께 한 일 ${R.together.length} · 나눈 말 ${R.talk.length} · 함께 싸움 ${R.fights.length}(묶음 ${R.episodes.length})${R.marked.length ? ` · 이 사람을 다룬 기록 ${R.marked.length}` : ''} · 마지막 ${last}`;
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
  // I7: the fight episodes keep their latest SEC_CAP rows (newest first); every other section is kept whole
  const lines = [...sec('부탁받은 일', askRows), ...sec('주고받은 것', giveRows), ...sec('함께 한 일', togRows), ...sec('나눈 말', talkRows), ...sec('함께 싸움', capRows(fightRows, '{"q":"when","ago_min":[분,분],"kind":"fight"}'), `${R.fights.length}(묶음 ${R.episodes.length})`)];
  // shown only when there is one (older records have none: their output stays as it was)
  if (R.marked.length) lines.push(...sec('이 사람을 다룬 기록', R.marked.map((t) => `- ${evLine(ctx, t.r, read)}`)));
  // B4: what this character heard this person say, or the host say to this person (world talk file) — B1 sections (b1)
  // after all the old text, never in its counts (나눈 말 etc.); no file: as before
  const b1 = heardSection(ctx, `${k} ${name}${role}가 한 말·${name}에게 한 말`, heard);
  return { text: `${sum}\n${lines.join('\n')}`, hits: R.ask.length + R.give.length + R.together.length + R.talk.length + R.fights.length + R.marked.length + heard.length, b1 };
}

const FAC_SHOW = 4;   // seen facilities without a recipe list named in the index's game-knowledge line (the rest: a count)
export const CAPS = { enemies: Infinity, places: Infinity, mates: Infinity };
export function indexText(ctx, { enemies, places, mates, noAreaFights, foods }) {
  const store = ctx.store, now = ctx.play;
  // conditions of an enemy row: the latest of its events that has them (old fights have none; nothing is borrowed silently)
  const condOf = (o) => (!o.c ? '그때 조건 모름' : o.cAt === o.last ? diffShort(o.c, ctx.cond) : `${atTime(ctx, o.cT, o.cAt)} ${o.cKind === 'down' ? '쓰러짐' : o.cKind} ${diffShort(o.c, ctx.cond)}`);
  const lastOf = (o) => atTime(ctx, o.lastT, o.last);   // B12 C6 / 기억고침묶음 1: memTime on — "마지막 35분 전" by the real clock
  const top = (m, n) => [...m.values()].sort((a, b) => b.s - a.s).slice(0, n);
  const te = top(enemies, CAPS.enemies), tm = top(mates, CAPS.mates);
  // Include both area and exact/down places; scores change ordering, not availability.
  const tp = top(places, places.size);
  // B12 C8 (memTime on): the first line is the real time now, "지금 11/16(월) 14:02" (a query's t is written from it)
  const head = `${timeOn(ctx) ? `지금 ${clockAbs(nowMs(ctx) / 1000, true)}\n` : ''}memory_index (${header(ctx).split(' / ')[0]}${ctx.dbSince ? `. ${sinceNote(ctx)}("기록 없음"은 그때부터 0건 — ${DB_ASIDE})` : ''}${ctx.game ? '' : '. 게임 자료 없음(이름은 ObjectID 이름만, game 질의 안 됨)'}${noAreaFights ? `. 장소를 모르는 옛 싸움 ${noAreaFights}개는 장소 칸에 없음` : ''}. 전체 항목(점수순): 적 ${te.length}/전체 ${enemies.size}종, 장소 ${tp.length}/전체 ${places.size}곳, 동료 ${tm.length}/전체 ${mates.size}명. 목표별 결과는 experience. 목차에 없어도 기록이 있을 수 있음)`;
  const sec = [];
  if (te.length) sec.push(['적', te.map((o) => ` ${o.k} ${objName(ctx, o.k)}${o.boss ? '(보스)' : ''} · 싸움 ${o.fights}·쓰러질 때 근처 ${o.downNear}(가장 가까움 ${o.downNearest}) · 마지막 ${lastOf(o)} · ${condOf(o)}`)]);
  if (tp.length) sec.push(['장소', tp.map((o) => o.k.startsWith('cell:')
    ? ` tile:${o.tile.join(',')} · 쓰러짐 ${o.downs || 0}${o.why ? `(원인 ${o.why})` : o.by ? `(가장 가까움 ${keyName(ctx, o.by)})` : ''} ${o.area || ''} · 마지막 ${lastOf(o)}`
    : ` ${o.k} ${areaName(o.k.slice(5))} · 쓰러짐 ${o.downs || 0}·싸움 ${o.fights || 0}${o.fightsEst ? `(그중 장소 추정 ${o.fightsEst})` : ''} · 마지막 ${lastOf(o)}`)]);
  if (tm.length) sec.push(['동료', tm.map((o) => ` ${o.k}${o.role ? ` (${o.role})` : ''} · 부탁받은 일 ${o.rel.ask.length}·주고받은 것 ${o.rel.give.length}·함께 한 일 ${o.rel.together.length}·나눈 말 ${o.rel.talk.length}·함께 싸움 ${o.rel.fights.length}(묶음 ${o.rel.episodes.length}) · 마지막 ${o.last >= 0 ? lastOf(o) : '-'} · {"q":"about","target":"${o.k}"}로 봄`)]);
  // 먹은음식-기억 (2026-11-12): what it ate, one row (foods by count, the latest meal). Before '게임 지식': that section
  // must stay last (front.mjs splitIndex puts it in the cached system).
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

const CHEST_ITEMS = 8, WATER_SHOW = 3, DEAD_SHOW = 3;
export const BASE_DEAD = 8;
const DIR_KO = { E: '동', W: '서', N: '북', S: '남' };
// 검수 하-3: chestOpened is also written when the chest was read again without opening it (AIBase.NoteButtonChests) —
// "안을 본 때", what was inside then. Every chest is shared: the line does not say who placed it
export function chestLine(ctx, c, xy) {
  const it = c.items, opened = c.opened > 0;
  const what = !opened ? '안을 본 적 없음' : !it.length ? `안을 본 때 ${unixAgo(ctx, c.opened)}: 비어 있었음`
    : `안을 본 때 ${unixAgo(ctx, c.opened)}: ${it.slice(0, CHEST_ITEMS).map((x) => `${shortName(ctx, x.key)}×${x.n}`).join(', ')}${it.length > CHEST_ITEMS ? ` 외 ${it.length - CHEST_ITEMS}종` : ''}`;
  return `tile:${c.x},${c.y} ${shortName(ctx, c.key)}(${xy ? `거리 ${Math.round(dist(xy, c.x, c.y))}, ` : ''}${c.slots > 0 ? `${c.slots}칸 중 빈 칸 ${c.free}, ` : ''}${what}) · 마지막으로 본 때 ${unixAgo(ctx, c.seen)}`;
}
// the bodies of water nearest first: one entry each
export function waterSection(ctx, xy, pools, tileCount, origin = '') {
  const near = pools.map((p) => { let t = null, d = Infinity; for (const w of p.tiles) { const e = dist(xy, w.x, w.y); if (e < d || (e === d && (w.x < t.x || (w.x === t.x && w.y < t.y)))) { d = e; t = w; } } return { p, t, d }; }).sort((a, b) => a.d - b.d || a.t.x - b.t.x || a.t.y - b.t.y);
  const entries = near.slice(0, WATER_SHOW).map(({ p, t, d }) => `tile:${t.x},${t.y}(거리 ${Math.round(d)}, 이 물가 ${p.tiles.length}칸, 마지막으로 본 때 ${unixAgo(ctx, p.seen)})`);
  return sec(`지금 기억 · 물 ${tileCount}칸(물가 ${pools.length}곳, ${origin}가까운 순${more(pools.length, WATER_SHOW)})`, entries);
}
const exitText = (e, xy) => `tile:${e.x},${e.y}에서 ${DIR_KO[e.dir] || e.dir}쪽(${e.outcome}, ${e.visits}번 감${xy ? `, 거리 ${Math.round(dist(xy, e.x, e.y))}` : ''})`;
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
export function exitSections(blocked, dead, xy, order, show, how, home0 = false) {
  const far = home0 ? dead : dead.filter((e) => !e.home), home = dead.length - far.length;
  return [...sec(`지금 기억 · 막힌 길 ${blocked.length}곳(가다가 막힌 출구: 고른 출구가 막힘·사라짐, 고른 쪽 끝이 막힘·이어지는 통로 없음·통로가 여럿, 지나온 통로로 도는 순환, 이동 실패 — ${order}, 때는 남지 않음${more(blocked.length, show, how)})`, blocked.slice(0, show).map((e) => exitText(e, xy))),
    ...sec(`지금 기억 · 막다른 길 ${dead.length}곳(통로 끝 — ${order}${home ? `, 코어·기지 ${BASE_DEAD}칸 안의 ${home}곳은 셈만 — 보려면 {"q":"near","place":"base","radius":${BASE_DEAD}}` : ''}${more(far.length, DEAD_SHOW, how)})`, far.slice(0, DEAD_SHOW).map((e) => exitText(e, xy)), dead.length > 0)];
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

export const CHEST_SEEN_MAX = 30, CHEST_SEEN_CHARS = 4000, CHEST_UNSEEN_MAX = 40;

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

export function collectCappedRows(items, cap, format) {
  const rows = [];
  for (const item of items) {
    const line = format(item);
    if (cap.rows <= 0 || cap.chars - line.length < 0) break;
    rows.push(line);
    cap.rows--;
    cap.chars -= line.length;
  }
  return rows;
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
      : `${entries.slice(0, CHEST_ITEMS).map(([id, n]) => `${baseItemLabel(ctx, id)}×${n}`).join(', ')}${entries.length > CHEST_ITEMS ? ` 외 ${entries.length - CHEST_ITEMS}종` : ''}`;
  }
  return `${place} ${roleTag}${idText}(${meta.join(', ')}): ${body}`;
}

export function liveBaseChestSection(ctx, chests, xy, cap = { rows: CHEST_SEEN_MAX, chars: CHEST_SEEN_CHARS }, titlePrefix = '지금 기억 · 기지 상자', outposts = []) {
  if (!Array.isArray(chests) || !chests.length) return [];
  const accessible = chests.filter((c) => !c.noway);
  const noway = chests.filter((c) => c.noway);
  const ordered = [...accessible, ...noway];
  const rows = collectCappedRows(ordered, cap, (c) => liveBaseChestLine(ctx, c, xy));
  if (!rows.length) return [liveBaseCountNote(ordered, outposts)];
  const cut = ordered.length - rows.length;
  const note = `접근 가능 ${accessible.length}개${noway.length ? `, 가는 길 없음 ${noway.length}개` : ''}, 가까운 순${cut > 0 ? `, ${rows.length}개만 — 더 보려면 더 작은 radius 또는 {"q":"find","text":"품목명"}` : ''}`;
  return sec(`${titlePrefix} ${ordered.length}개(${note})`, rows);
}

// near show + chest: outside chests up to CHEST_SEEN_MAX / CHEST_SEEN_CHARS (shared cap when supplied).
export function chestSection(ctx, ch, xy, cap = null, skipBaseNote = false) {
  if (!ch.length) return [];
  const outside = ch.filter((c) => !isBaseChest(ctx, c)), baseCount = ch.length - outside.length;
  if (!outside.length) return !skipBaseNote && baseCount > 0 ? [baseChestCountNote(baseCount)] : [];
  const seen = outside.filter((c) => c.opened > 0), unseen = outside.filter((c) => !(c.opened > 0));
  const lim = cap || { rows: CHEST_SEEN_MAX, chars: CHEST_SEEN_CHARS };
  const rows = collectCappedRows(seen, lim, (c) => chestLine(ctx, c, xy));
  const nSeen = rows.length, cut = seen.length - nSeen, us = unseen.slice(0, CHEST_UNSEEN_MAX);
  let oldest = 0; for (const c of unseen) if (c.seen > 0 && (!oldest || c.seen < oldest)) oldest = c.seen;
  if (unseen.length) rows.push(`안을 본 적 없음 ${unseen.length}개(가까운 순, 자리만${unseen.length > us.length ? `, ${us.length}개만` : ''}): ${us.map((c) => `tile:${c.x},${c.y}`).join(' · ')}${unseen.length > us.length ? ` 외 ${unseen.length - us.length}개` : ''} · 마지막으로 본 때(가장 오래된 것) ${oldest ? unixAgo(ctx, oldest) : '때 모름'}`);
  const res = sec(`지금 기억 · 상자 ${outside.length}개(가까운 순 — 안을 본 ${seen.length}개는 내용까지${cut ? `, ${nSeen}개만 — 더 보려면 더 작은 radius, 또는 물건으로 {"q":"find","text":"물건 이름"}` : ''}${unseen.length ? `, 안을 본 적 없는 ${unseen.length}개는 자리만 한 줄로` : ''})`, rows);
  if (!skipBaseNote && baseCount > 0) res.push(baseChestCountNote(baseCount));
  return res;
}
