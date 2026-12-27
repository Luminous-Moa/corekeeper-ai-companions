// front.mjs — the memory front: on a host_said report it reads the member's memory for the host's words before the member's call.
//   1. The gate: Celeris says whether the words need memory or game knowledge (GATE; an error or a GATE_RE word counts as needed).
//      Without the gate's key every such report goes on to 2.
//   2. role:front says in its first answer whether the words need a search (end 'none' when not). It asks its queries, gets
//      their results with numbered lines, and ends with its reading and the numbers of the lines that say so.
//   3. place(room) gives the block for the member's turn: the reading and the lines behind it as they are on record. When the
//      reading broke off, the results of its last queries stand there instead; when its first call gave nothing, one line says so.
// Words that name only other members are skipped. The member goes on with its own recall after the block.
// Switches: MEM_FRONT=0, memFront:false or logs/mem-front.off turn it off; MEM_FRONT_CHAT=0, memFrontChat:false or
// logs/mem-front-chat.off leave the chat before the words out; the file switches act without a restart.
// logs/front.jsonl: one line a decision — the gate's values, end, a row per call (rounds), found, times.
import fs from 'node:fs';
import path from 'node:path';
import { SECTION, withMemoryStore, runQueries, queryGuide, nowMs, clockAbs } from './memory.mjs';
import { askRound, contextMeter, createRepeatGuard, firstJson, listed, lookedUp, narrowNote, seenNote, REPEATED, STOP_AFTER } from './recall-loop.mjs';
import { createItemNames, gradeMark } from './item-names.mjs';
import { makeSideBundle, isSideBundle } from './sidefacts.mjs';
import { readGoalFacts } from './goalfacts.mjs';
import { readEventsFacts } from './eventsfacts.mjs';
import * as kg from '../knowledge/kg.mjs';

// N calls at once are averaged; the same request within SHARE_MS shares the batch (the members' reports of one host line
// arrive within seconds of each other).
export const GATE = { PAST_T: 0.5, GAME_T: 0.45, TIMEOUT_MS: 2000, N: 10, N_MAX: 40, SHARE_MS: 30000 };
export const GATE_RE = /또|다시|아까|마저|하던|전에|저번|지난번|처음에/;
const CELERIS = { url: 'https://inference.celeris.ai/celeris-1-decision/v1/decisions', model: 'celeris-1.1-decision' };
// How many of the latest farm goals replantHint names.

// ---------------------------------------------------------------- the host's words of this report
// On host_said, the words this member got: the report's host_order.text — the game's latest
// host instruction to this member, set by AIPlanner.OnHostSaid right before the host_said report (an "/ai goal" order
// is not a chat line and is passed over) —, else the newest host line naming this member or @모두/@all, else the
// newest host line (skipped when it names other members only). Without member: the newest host line. Otherwise none: no front.
const latestOrderOf = (gf) => (gf?.known && gf.latest_order_id > 0 ? gf.orders.get(gf.latest_order_id) || null : null);

export function hostUtterance(report, member = null, members = DEFAULT_MEMBERS, { goalFacts = null, eventsFacts = null, side = null } = {}) {
  const S0 = isSideBundle(side) ? side : null;
  return hostSpeech(report, member, S0 ? S0.goal : readGoalFacts(goalFacts), S0 ? S0.events : null, eventsFacts)?.text ?? '';
}

function hostSpeech(report, member, gf, validatedEf = null, rawEventsFacts = null) {
  if (report?.wake?.trigger !== 'host_said') return null;
  const latest = latestOrderOf(gf);
  if (latest && !latest.is_cmd) {
    const order = String(latest.text || '').trim();
    if (order) return { text: order, addressed: true };
  }
  const ef = validatedEf || readEventsFacts(rawEventsFacts, report);
  if (!ef.known) return null;
  const hosts = [...ef.chat].reverse().filter((x) => x.host === true && x.text);
  if (member) {
    // Core/AIMention.cs Parse and mentions() share the host-mention rule (@ boundary, longest-alias prefix
    // with ASCII word-end guard, same extra/all aliases; char.IsLetterOrDigit vs \p{L}\p{N} token chars),
    // and events_facts v1 always carries to_me as a boolean from Core/AIReportEvents.BridgeJson.
    const mine = hosts.find((x) => x.to_me === true);
    if (mine) return { text: String(mine.text).trim(), addressed: true };
  }
  return hosts.length ? { text: String(hosts[0].text).trim(), addressed: false } : null;
}
// the chat lines before the utterance (both sides; before its newest saying, all lines when it is not in the chat),
// oldest first, the last n (all without it). Inside front.run, ef comes from readEventsFacts(eventsFacts, report) and fails closed
// to [] on events/chat length mismatch; standalone chatLines validates eventsFacts schema without a report object.
function chatLinesFromValidated(ef, utt, n = Infinity) {
  if (!ef?.known) return [];
  const chat = ef.chat.filter((x) => x && x.text);
  let end = chat.length;
  for (let i = chat.length - 1; i >= 0; i--) if (chat[i].host === true && String(chat[i].text).trim() === utt) { end = i; break; }
  return chat.slice(0, end).map((x) => {
    const who = x.from ? (x.is_me ? `${x.from}(나)` : x.from) : (x.host ? '호스트' : '?');
    return `${who}: ${String(x.text).replace(/\s+/g, ' ')}`;
  }).slice(-n);
}
export function chatLines(eventsFacts, utt, n = Infinity) {
  return chatLinesFromValidated(readEventsFacts(eventsFacts), utt, n);
}

// ---------------------------------------------------------------- who the host line names
// AIMention.cs (Core) in JS: "@token" where the token starts with an alias (the longest wins; an English alias needs a
// word end, a Korean one takes a particle: "@클로드야"); "@모두"/"@all"… names every member. Not a mention after a
// letter (a@b). members: { id: { name } } (bridge MEMBERS); the aliases are the name, the id and AIMention.Members' extras.
const MENTION_EXTRA = { claude: ['클로드'], gpt: ['챗지피티', '지피티', 'codex'], gemini: ['제미나이', '제미니'], grok: ['그록'] };
const MENTION_ALL = ['모두', '다들', 'all', 'everyone'];
export const DEFAULT_MEMBERS = { claude: { name: 'Claude' }, gpt: { name: 'ChatGPT' }, gemini: { name: 'Gemini' }, grok: { name: 'Grok' } };
const tokenChar = (c) => /[\p{L}\p{N}_-]/u.test(c);
const asciiWord = (c) => /[A-Za-z0-9_-]/.test(c);
const aliasesOf = (id, m) => [m?.name, id, ...(MENTION_EXTRA[id] || [])].filter(Boolean).map((a) => String(a).toLowerCase());
export function mentions(text, members = DEFAULT_MEMBERS) {
  const table = [...Object.entries(members).map(([id, m]) => ({ id, al: aliasesOf(id, m) })), { id: 'all', al: MENTION_ALL }];
  const ids = new Set(); let all = false;
  const t = String(text || '');
  for (let i = 0; i < t.length; i++) {
    if (t[i] !== '@' || (i > 0 && tokenChar(t[i - 1]))) continue;
    let j = i + 1; while (j < t.length && tokenChar(t[j])) j++;
    const tok = t.slice(i + 1, j).toLowerCase();
    let best = null, len = 0;
    for (const m of table) for (const a of m.al) {
      if (a.length <= len || !tok.startsWith(a)) continue;
      if (tok.length > a.length && /^[\x00-\x7f]+$/.test(a) && asciiWord(tok[a.length])) continue;
      best = m; len = a.length;
    }
    if (best?.id === 'all') all = true; else if (best) ids.add(best.id);
  }
  return { ids: [...ids], all };
}
// the line names members and this one is not among them (and it is not @모두): the front has nothing to do for it
export function namesOthers(text, member, members = DEFAULT_MEMBERS) {
  const m = mentions(text, members);
  return !m.all && m.ids.length > 0 && !m.ids.includes(member) ? m.ids : null;
}

const minePatterns = new WeakMap();
const fallbackMinePattern = /채굴|광석|광맥|(?:돌|옥타린)(?:을|를)?캤던/;

function mineExcludeRe(game) {
  if (!game?.nodes) return fallbackMinePattern;
  if (minePatterns.has(game)) return minePatterns.get(game);
  const terms = new Set();
  for (const [k, n] of Object.entries(game.nodes)) {
    if (!k.startsWith('o:') || !Array.isArray(n?.role) || !n.role.includes('ore') || typeof n.ko !== 'string') continue;
    const name = n.ko.replace(/\s+/g, '');
    const stem = name.replace(/광석$/, '');
    if (name) terms.add(name);
    if (stem) terms.add(stem);
  }
  let pattern = fallbackMinePattern;
  if (terms.size) {
    for (const word of ['돌', '옥타린']) terms.add(word);
    const names = [...terms].sort((a, b) => b.length - a.length)
      .map(s => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|');
    pattern = new RegExp('채굴|광석|광맥|(?:' + names + ')(?:을|를)?캤던');
  }
  minePatterns.set(game, pattern);
  return pattern;
}

// A quantity, even a number of tiles, doesn't ask for the positions of those tiles.
function farmLocation(sentence, game) {
  const s = sentence.replace(/\s+/g, '');
  if (!s || mineExcludeRe(game).test(s)) return false;
  // A request to avoid planting on past tiles still needs them. Declining the location itself does not.
  if (/(?:위치|좌표|어딘지|곳|자리|(?:어디|어느)[^,;]*(?:는지|은지|인지|을지))(?:는|도|은|를|을)?(?:(?:(?:알려|말해|보여)줄)?필요(?:[가는]?없|하지않)|안(?:알려|말해|보여|표시해)|말고|빼|제외|묻지|됐(?:고|어))/.test(s)) return false;
  if (/(?:알려주|알리|말하|말해주|표시하|보여주|찾아주)지(?:는)?(?:마|말|않)/.test(s)) return false;
  const sow = /심(?:어|었|은|자|을|기|는|고|지(?:마|말))/.test(s);
  const crop = /밭|작물|씨앗|열매|베리/.test(s);
  const action = sow || /수확|거두|거둔|거뒀|거둬|물(?:을)?(?:주|준|줘|줬)|일구|일군/.test(s);
  if ((crop || action || s.includes('농사')) && /어디(?!까지|에?(?:보관|넣))|어느(?:밭|칸)|위치|좌표/.test(s)) return true;
  if (/어디까지|몇칸|얼마나|몇개|칸수|개수|수량|수확량|양만/.test(s)) return false;
  if (/(?:거둔|거뒀던|수확한|수확했던|심은|심었던|물(?:을)?준|일군)(?:곳|자리|칸|밭)/.test(s)) return true;
  if (/캤던(?:곳|자리|칸|밭)/.test(s)) return sow || crop;
  return /그(?:자리|곳)/.test(s) && action;
}

// The front already checked its addressee. Direct recall also works with the front switched off.
export function wantTilesFor(report, member, members = DEFAULT_MEMBERS, { goalFacts, eventsFacts, side = null, signal, addressedText, game } = {}) {
  if (report?.wake?.trigger !== 'host_said' || signal?.aborted) return false;
  const text = addressedText ?? hostUtterance(report, member, members, { goalFacts, eventsFacts, side });
  if (!text || (addressedText == null && namesOthers(text, member, members))) return false;
  return text.split(/[.!?。！？\r\n]+/).some(sentence => farmLocation(sentence, game));
}

// Only a single request to replant on harvested tiles may narrow a nearby goal history.
const GROUND_NOTE = /^(?:크리스탈|[\p{L}\p{N}_-]+\s*(?:블록|바닥|땅))\s*(?:에서는|에선)\s*못\s*심어\.\s*/u;
const REPLANT = /^(?:네가\s*)?(?:거둔|거뒀던|수확한|수확했던|캤던)\s*(?:곳|자리|칸|밭)에\s*(?:다시\s*)?심어(?:\s*(?:줘|봐))?[.!]?$/;
function replantOnly(text, member, members) {
  const at = /^@([\p{L}\p{N}_-]+)\s+/u.exec(text);
  if (at && !aliasesOf(member, members[member]).includes(at[1].toLowerCase())) return false;
  const body = at ? text.slice(at[0].length) : text;
  return REPLANT.test(body.replace(GROUND_NOTE, ''));
}

// ---------------------------------------------------------------- the gate
// T: the thresholds in use ({ p, g }; config memFrontPastT / memFrontGameT), the GATE defaults when not given
export function verdict({ ok, pPast, pGame }, utt, T = { p: GATE.PAST_T, g: GATE.GAME_T }) {
  const wordPass = GATE_RE.test(utt);
  if (!ok) return { need: true, why: 'gate-error', wordPass };
  if (pPast >= T.p) return { need: true, why: 'past', wordPass };
  if (pGame >= T.g) return { need: true, why: 'game', wordPass };
  if (wordPass) return { need: true, why: 'words', wordPass };
  return { need: false, why: 'no', wordPass };
}
export function gateQuestions(member) {
  return [
    { type: 'choice', name: 'kind', instructions: `${member}가 이 말에 알맞게 대답하거나 따르려면 무엇이 필요한가?`, choices: [
      { value: 'past', description: '전에 있었던 일(싸움·쓰러짐·해 본 목표·받은 부탁·만든 것·간 곳·함께 한 일·건넨 것 등)을 떠올려야 한다. 겪어 봤는지, 있었는지를 묻는 말도 여기에 든다.' },
      { value: 'now', description: '지금 상태나 지금 보이는 것만으로 된다(지금 체력·가방 같은 지금 상태, 지금 바로 할 짧은 행동).' },
      { value: 'chat', description: '인사·감사·칭찬·잡담이라 기억이 필요 없다.' },
    ] },
    { type: 'predicate', name: 'game', instructions: '이 말에 알맞게 대답하거나 따르려면 게임 지식(물건을 얻는 법·재료·제작대에서 만드는 것·장비 효과·몬스터 정보·게임 규칙)을 봐야 하는가? 인사·감사·잡담이거나, 지금 상태나 지난 일만 묻는 말이면 아니다.' },
  ];
}
export const gateInput = (member, host, utt) => `Core Keeper 게임 속 AI 캐릭터 ${member}에게 ${host}(호스트)가 방금 이렇게 말했다: "${utt}"`;
// who the gate input names when it names no member (memFrontGateWho 'neutral')
export const NEUTRAL = 'AI 캐릭터';
export const gateInputNeutral = (host, utt) => `Core Keeper 게임 속 AI 캐릭터에게 ${host}(호스트)가 방금 이렇게 말했다: "${utt}"`;
// The member's latest decision (its goal and why, short) after the host's words, so "@ChatGPT 이제 자율행동" is judged with
// what it was doing. Off by default (MEM_FRONT_GATE_DECISION=1 / config memFrontGateDecision:true).
export const GATE_DECISION_MAX = 160;
// Formats "<head> — <why>" when it fits GATE_DECISION_MAX; otherwise keeps why first ("<why> ← <head>").
function decisionLineFromValidated(gf) {
  const ld = gf?.known ? gf.last_decision : null;
  if (!ld) return '';
  const head = clip1(ld.head, Infinity), w0 = clip1(ld.why, Infinity);
  if (!head && !w0) return '';
  if (!w0) return clip1(`${head} —`, GATE_DECISION_MAX);
  const full = `${head} — ${w0}`;
  if (full.length <= GATE_DECISION_MAX) return full;
  const why = clip1(w0, 100), room = GATE_DECISION_MAX - why.length - 3;
  return room >= 20 ? `${why} ← ${clip1(head, room)}` : why;
}
export function decisionLine(goalFacts) {
  return decisionLineFromValidated(readGoalFacts(goalFacts));
}
export function gateRequest({ member, host, utt, neutral = false, chat = [], decision = '' }) {
  const said = neutral ? gateInputNeutral(host, utt) : gateInput(member, host, utt);
  const base = decision ? `${said}\n${neutral ? NEUTRAL : member}의 바로 앞 판단(목표와 까닭): ${decision}` : said;
  return { input: chat.length ? `[바로 앞 대화] 오래된 것부터\n${chat.join('\n')}\n\n${base}` : base, questions: gateQuestions(neutral ? NEUTRAL : member) };
}
const clip1 = (s, n) => { s = String(s ?? '').replace(/\s+/g, ' ').trim(); return s.length > n ? s.slice(0, n - 1) + '…' : s; };

const avg = (a) => a.reduce((s, x) => s + x, 0) / a.length;
const sdOf = (a) => { const m = avg(a); return Math.sqrt(avg(a.map((x) => (x - m) ** 2))); };
// n single gate answers → one: the mean of the ones that came back ({ ok, pPast, pGame, ps }), their spread, how many
export function gateMean(rs, n = rs.length) {
  const good = rs.filter((r) => r && r.ok && Number.isFinite(r.pPast) && Number.isFinite(r.pGame));
  const err = rs.find((r) => r && !r.ok)?.err || '';
  if (!good.length) return { ok: false, err: err || 'no answer', n, got: 0, pPast: 1, pGame: 1, ps: {} };
  const ps = {};
  for (const k of new Set(good.flatMap((r) => Object.keys(r.ps || {})))) { const v = good.map((r) => r.ps?.[k]).filter((x) => Number.isFinite(x)); if (v.length) ps[k] = +avg(v).toFixed(3); }
  return { ok: true, err: good.length < n ? err : '', n, got: good.length, pPast: avg(good.map((r) => r.pPast)), pGame: avg(good.map((r) => r.pGame)), sdPast: sdOf(good.map((r) => r.pPast)), sdGame: sdOf(good.map((r) => r.pGame)), ps };
}

let celerisKey;
// read once, then removed from process.env so the members' CLIs (spawned later from this process) never inherit it
export function celerisKeyOf() {
  if (celerisKey !== undefined) return celerisKey;
  const v = process.env.CELERIS_API_KEY || '';
  delete process.env.CELERIS_API_KEY;
  return (celerisKey = v);
}
// the gate's answers as numbers, or null when the shape is not the one asked for (an error: needed)
export function gateValues(j) {
  const answers = {}; for (const a of Array.isArray(j?.answers) ? j.answers : []) if (a && a.name) answers[a.name] = a;
  const probs = answers.kind?.probabilities;
  if (!Array.isArray(probs) || !probs.length) return null;
  const ps = {};
  for (const p of probs) { if (!p || typeof p.value !== 'string' || typeof p.probability !== 'number' || !Number.isFinite(p.probability)) return null; ps[p.value] = p.probability; }
  const game = answers.game?.probability;
  if (typeof ps.past !== 'number' || typeof game !== 'number' || !Number.isFinite(game)) return null;
  return { ps, pPast: ps.past, pGame: game };
}
const scrub = (s) => { s = String(s || ''); const k = celerisKey; return k ? s.split(k).join('[redacted]') : s; };

// one Decisions call: { input, questions } → { ok, pPast, pGame, ps, ms, err }; signal: the batch's abort (its time limit)
async function celerisGate({ input, questions }, { signal } = {}) {
  const t0 = Date.now();
  const k = celerisKeyOf();
  if (!k) return { ok: false, err: 'no CELERIS_API_KEY', ms: 0, pPast: 1, pGame: 1, ps: {} };
  let status = 0, j = null, err = '';
  try {
    const r = await fetch(CELERIS.url, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + k }, body: JSON.stringify({ model: CELERIS.model, input, questions }), signal });
    status = r.status; const t = await r.text();
    try { j = JSON.parse(t); } catch { err = t.slice(0, 200); }
    if (status !== 200) err = j?.error?.message || err || `HTTP ${status}`;
  } catch (e) { err = e?.name === 'AbortError' ? 'timeout' : String(e?.message || e).slice(0, 200); }
  const gv = status === 200 && !err ? gateValues(j) : null;
  if (status === 200 && !err && !gv) err = 'shape';
  const ok = !!gv;
  return { ok, err: scrub(err), ms: Date.now() - t0, pPast: ok ? gv.pPast : 1, pGame: ok ? gv.pGame : 1, ps: gv?.ps || {} };
}

// ---------------------------------------------------------------- the names it has seen, the farm hint
// o:keys by number (then text)
const byKey = (a, b) => (+a.slice(2) || 0) - (+b.slice(2) || 0) || (a < b ? -1 : a > b ? 1 : 0);
function listedObject(game, id) {
  if (typeof id !== 'string' || !id.startsWith('o:') || id === 'o:6000') return null;
  const node = game.nodes[id];
  return node?.type === 'PlayerType' ? null : node;
}
export function nameList(ctx) {
  const g = ctx.game, view = ctx.view, out = [];
  if (!g || !view) return '';
  for (const k of [...view.open].sort(byKey)) {
    const n = listedObject(g, k);
    if (!n) continue;
    out.push(`${k} ${kg.nameOf(g, k)}${n.en ? ` / ${n.en}` : ''}${view.stations?.has(k) ? ' (제작대)' : ''}${gradeMark(n)}`);
  }
  return out.join('\n');
}
// Both stores yield ended attempts in record order. The distinct keys are named, newest first.
function replantHint({ store, game, view }) {
  const recent = [];
  for (const u of store.runs()) {
    if (!u.run || typeof u.key !== 'string') continue;
    let key = 'g:farm';
    if (u.key !== 'farm') {
      if (!u.key.startsWith('farm:') || typeof u.item !== 'string') continue;
      const id = game?.byName?.get(u.item);
      const name = listedObject(game, id)?.name;
      if (name !== u.item || !/^[A-Za-z][A-Za-z0-9_]*$/.test(name) || u.key !== 'farm:' + name
        || (!view?.open?.has(id) && !store.has(id))) continue;
      key += ':' + name;
    }
    const i = recent.indexOf(key);
    if (i === 0) continue;
    if (i > 0) recent.splice(i, 1);
    recent.unshift(key);
  }
  if (!recent.length || (recent.length === 1 && recent[0] === 'g:farm'))
    return '[농사 위치] 지난 수확지는 {"q":"goal","key":"g:farm"}으로 먼저 확인한다. 성공한 칸은 농사 실행 기록에 있다.';
  return '[농사 위치] 수확과 그 뒤의 심기가 서로 다른 실행일 수 있다. 최근 농사 목표를 각각 {"q":"goal","key":"목표 키"}로 확인한다. ' + recent.join(', ');
}

// ---------------------------------------------------------------- the reading's texts
// The same for every member and decision; what differs is in the first turn.
const HOW_TO_READ = `줄을 읽는 법:
- "처음 손에 넣음"은 이 캐릭터의 가방에 그 물건이 처음 들어온 때와 자리다. 주운 것, 상자에서 꺼낸 것, 받은 것이 모두 들어간다.
- "보스가 쓰러지는 것을 봄"이 처치를 직접 본 기록이다. 처치 상자의 자리는 처치 뒤에 그 상자를 얻거나 본 자리다.
- "불확실"이 붙은 값은 어림이다. 들은 말, 내가 한 말, 판단, 심층 메모는 말이고 관찰이 아니다.
- "기록 없음"은 이 캐릭터가 겪은 기록이 0건이라는 뜻이다.`;
export const FRONT_SYSTEM = `너는 Core Keeper 게임 속 AI 캐릭터의 기억을 찾는다. 호스트가 캐릭터에게 한 말을 받아, 기억이나 게임 지식을 찾아야 하는 말인지 정하고, 찾아야 하면 찾아서 근거가 되는 줄을 고른다. 대답과 행동은 그다음 판단이 한다.

차례에는 캐릭터 이름, 지금 시각, 이 캐릭터가 본 게임 물건 이름, 바로 앞 대화, 호스트의 말이 온다. 호스트는 별명이나 줄임말로 말하기도 한다. 이름 목록과 앞 대화로 무엇을 가리키는지 읽고, 둘 이상으로 읽히면 함께 찾아본다.

먼저 찾아야 하는 말인지 정한다. 그다음 판단은 지금 체력·가방·장비·기지 상자·목표·둘레와 바로 앞 대화를 이미 보고 있다.
- 찾을 것이 없는 말: 인사, 칭찬, 바로 하면 되는 지시, 지금 상태를 묻는 말. {"decision":"none"}
- 찾아야 하는 말: 지난 일과 그 까닭·때·자리, 전에 주고받거나 부탁한 것, 겪은 적이 있는지, 지난 일을 어림해서 하는 말, 물건·적·만드는 법 같은 게임 지식. {"decision":"recall","recall":[질의, …]}
어느 쪽인지 애매하면 찾는다.
답은 언제나 JSON 하나다.

질의 수와 차례 수에는 제한이 없다. 함께 볼 수 있는 것은 한 번에 묻는다. 결과의 줄 앞에는 번호가 붙어 온다. 근거가 되는 줄의 번호와 답을 적어 마친다.
{"decision":"answer","found":"답","lines":["1.3","2.5-2.7"]}
found에는 말이 가리킨 것이 기록의 무엇인지와, 고른 줄이 말해 주는 답을 자리·때·수까지 적는다. 고른 줄은 기록 그대로 함께 전해지므로, 줄에 이미 있는 자세한 사정은 옮기지 않는다.
lines에는 말에 답이 되는 줄과, 그 답이 어디까지 확실한지 보여 주는 줄을 함께 고른다. 맞는 줄이 없으면 비운다.
답이 될 줄이 없고 이어 볼 이름·사건·때·자리가 결과에 있으면 recall로 더 찾는다.

이어 찾는 길:
- 사건 줄의 e:번호를 follow로 열면 앞뒤 사건과 저장된 값이 모두 나온다.
- 물건의 about에는 처음 얻은 자리와 처음 본 때 앞뒤의 내 자리가 나온다.
- 보스의 about에는 그 보스의 처치 상자를 얻거나 본 기록이 함께 나온다.
- 자리는 near, 때는 when, 사람은 about p:이름이다.
${HOW_TO_READ}

${queryGuide()}`;

// The first turn: who, when, the names it has seen, the talk before, the host's words.
export function firstTurn(ctx, { name = '', utt, host, chat = [], hint = '' }) {
  const names = nameList(ctx);
  return [
    ...(name ? [`캐릭터: ${name}`] : []),
    `지금 시각: ${clockAbs(nowMs(ctx) / 1000, true)}.${ctx.dbSince ? ` 겪은 일의 기록은 ${clockAbs(ctx.dbSince)}부터 있다.` : ''}`,
    ...(names ? [`[게임 물건 이름] 이 캐릭터가 본 것\n${names}`] : []),
    ...(chat.length ? [`[바로 앞 대화] 오래된 것부터\n${chat.join('\n')}`] : []),
    ...(hint ? [hint] : []),
    `${host}(호스트): ${utt}`,
  ].join('\n');
}

// What follows a round of results; LAST: the call that has to answer, and why.
const MORE = '근거가 되는 줄 번호와 답을 적어 answer로 마친다. 답이 될 줄이 없고 이어 볼 것이 있으면 recall로 더 찾는다.';
const LAST = {
  repeat: () => '같은 질의가 이어져, 지금까지 찾은 것으로 answer를 적을 차례다.',
  context: (qs) => `이번 대화에 실을 수 있는 글이 다 차서, 지금까지 찾은 것으로 answer를 적을 차례다. 싣지 못한 질의: ${listed(qs)}.`,
};

// ---------------------------------------------------------------- the block for the member's turn
const BLOCK_HEAD = '[먼저 찾은 기억]';
const str = (v) => (typeof v === 'string' ? v.trim() : '');
// "2.4", "3.2-3.4", "3.2-4" -> the lines of asked (the items of runQueries, query 1 first) as Map(query number -> Set(line
// number)); bad: how many of them name no line
export function pickLines(lines, asked) {
  const picked = new Map();
  let bad = 0;
  for (const x of (Array.isArray(lines) ? lines : [lines]).flatMap((v) => (typeof v === 'string' ? v.replace(/\s*[-~–]\s*/g, '-').split(/[,\s]+/).filter(Boolean) : v == null ? [] : [v]))) {
    const m = /^(\d+)\.(\d+)(?:-(?:(\d+)\.)?(\d+))?$/.exec(typeof x === 'string' ? x : ''), q = m && +m[1], a = m && +m[2], b = m && +(m[4] ?? m[2]);
    const n = m ? asked[q - 1]?.lines.length || 0 : 0;
    if (!m || (m[3] && +m[3] !== q) || a < 1 || b < a || b > n) bad++;
    for (let i = Math.max(1, a); m && (!m[3] || +m[3] === q) && i <= Math.min(b, n); i++) picked.set(q, (picked.get(q) || new Set()).add(i));
  }
  return { picked, bad };
}
const numbersOf = (text) => (text.match(/\[[erh]:[^\]]+\]/g) || []).join(' ');   // "[e:5] 3분 전 [r:s.2] …" -> "[e:5] [r:s.2]"
// The picked lines as they are on record, under their queries, from the first as many as fit in room characters. An indented line
// comes with the line it belongs to, a "- " line with its section's head. n: how many of them went in, left: how many did not;
// fails: the failure events in the lines given. A record stands whole once: where it comes again, by its number.
function evidence(picked, asked, room) {
  const given = [], fails = new Set();   // given: one [query number, its line numbers] each
  let n = 0, left = 0, used = 0;
  for (const q of [...picked.keys()].sort((a, b) => a - b)) {
    const { q: query, lines } = asked[q - 1], keep = new Set();
    for (const i of [...picked.get(q)].sort((a, b) => a - b)) {
      const add = new Set([i]);
      let at = i;
      const up = (is) => { let k = at - 1; while (k >= 1 && !is(lines[k - 1].text)) k--; if (k >= 1) add.add(at = k); };
      if (/^\s/.test(lines[at - 1].text)) up((t) => !/^\s/.test(t));
      if (lines[at - 1].text.startsWith('- ')) up((t) => SECTION.test(t));
      const size = [...add].reduce((a, k) => a + (keep.has(k) ? 0 : lines[k - 1].text.length + 1), keep.size ? 0 : JSON.stringify(query).length + 1);
      if (left || used + size > room) { left++; continue; }
      used += size; n++;
      for (const k of add) keep.add(k);
    }
    if (keep.size) given.push([q, [...keep].sort((a, b) => a - b)]);
  }
  const out = [], shown = new Set();
  const once = ({ text, recs }) => {   // a line with each record of it that stands above already as its number
    let s = '', pos = 0;
    for (const { id, from, to } of recs) {
      if (!shown.has(id)) { shown.add(id); continue; }
      s += `${text.slice(pos, from)}${numbersOf(text.slice(from, to))} (위에 실음)`; pos = to;
    }
    return s + text.slice(pos);
  };
  for (const [q, at] of given) {
    const { q: query, lines } = asked[q - 1];
    out.push(JSON.stringify(query));
    for (const i of at) { out.push(once(lines[i - 1])); for (const id of lines[i - 1].fails) fails.add(id); }
  }
  return { text: out.join('\n'), n, left, failRefs: [...fails].map((id) => ({ id })) };
}
const MORE_RECALL = '더 필요하면 recall로 이어 찾는다.';
const LEFT_OUT = (n) => `(이번 대화에 남은 자리가 모자라 근거 ${n}줄은 싣지 못함)`;
// answer: the front's last answer; asked: the items of all its queries; log: their log lines; room: the characters left for the block
export function readBlock(answer, asked, log, recallOk = true, room = Infinity) {
  const { picked, bad } = pickLines(answer.lines, asked);
  const found = str(answer.found), qs = lookedUp(log);
  const blockOf = (ev) => [
    `${BLOCK_HEAD} 앞단이 호스트의 방금 말에 맞춰 기억을 찾아, 근거가 되는 줄을 골랐다.`,
    HOW_TO_READ,
    ...(found ? [`풀이(앞단의 해석): ${found}`] : []),
    ...(ev.n || ev.left ? [`근거(기록 그대로):${ev.n ? `\n${ev.text}` : ''}${ev.left ? `\n${LEFT_OUT(ev.left)}` : ''}`] : []),
    ...(ev.n || ev.left ? [] : ['맞는 줄은 찾지 못했다.']),
    ...(qs.length ? [`찾아본 질의: ${qs.join(' · ')}`] : []),
    ...(recallOk ? [MORE_RECALL] : []),
  ].join('\n');
  const ev = evidence(picked, asked, room - blockOf({ n: 0, left: 9999 }).length - 1);
  return { block: blockOf(ev), failRefs: ev.failRefs, found, lines_n: ev.n, lines_left: ev.left || undefined, lines_bad: bad };
}
// The block when there is no answer: the head of the results as they came, or the one line for a front that got none
const RAW_HEAD = `${BLOCK_HEAD} 앞단이 호스트의 방금 말에 맞춰 찾다가 멈췄다. 아래는 마지막 질의의 결과 그대로이고, 골라 읽은 것이 아니다.`;
const NOT_READ = `${BLOCK_HEAD} 앞단이 이번에는 기억을 찾지 못했다.`;

// ---------------------------------------------------------------- the front, one per bridge
// readKey: read CELERIS_API_KEY now (and take it out of process.env) — off in tests that pass their own gate
// members: { id: { name } } (bridge MEMBERS) for the mention rule. gate (tests): one Decisions call,
// ({ input, questions }, { signal }) → { ok, pPast, pGame, ps, ms, err }; the front makes N of them
// open(member, world, system): a new conversation with role:front, { say(turn, { signal }) → llm call result }
export function createFront({ cfg = {}, logsDir, env = process.env, gate = null, open = null, now = Date.now, readKey = !gate, members = DEFAULT_MEMBERS }) {
  const mark = (f) => !!logsDir && fs.existsSync(path.join(logsDir, f));
  const hasKey = readKey ? !!celerisKeyOf() : null;
  const gateFn = gate || celerisGate;
  // MEM_FRONT=0 wins over config memFront:true; MEM_FRONT=1 or memFront:true turns it on
  const on = () => env.MEM_FRONT !== '0' && (env.MEM_FRONT === '1' || cfg.memFront === true) && !mark('mem-front.off');
  const chatOn = () => env.MEM_FRONT_CHAT !== '0' && cfg.memFrontChat !== false && !mark('mem-front-chat.off');
  // the gate's settings, read once (env first, then config); a value out of range keeps the default
  const num = (e, c, def, okv) => { const raw = env[e] ?? cfg[c]; const v = Number(raw); return raw !== undefined && raw !== null && raw !== '' && Number.isFinite(v) && okv(v) ? v : def; };
  const gateN = Math.floor(num('MEM_FRONT_GATE_N', 'memFrontGateN', GATE.N, (v) => v >= 1 && v <= GATE.N_MAX));
  const T = { p: num('MEM_FRONT_PAST_T', 'memFrontPastT', GATE.PAST_T, (v) => v >= 0 && v <= 1), g: num('MEM_FRONT_GAME_T', 'memFrontGameT', GATE.GAME_T, (v) => v >= 0 && v <= 1) };
  // who the gate input names: 'id' (claude, gpt, …), 'name' (the in-game name),
  // 'neutral' ('AI 캐릭터': the members then share one batch per host line)
  const gateWho = ['id', 'name', 'neutral'].includes(env.MEM_FRONT_GATE_WHO || cfg.memFrontGateWho) ? (env.MEM_FRONT_GATE_WHO || cfg.memFrontGateWho) : 'id';
  const gateChatN = Math.floor(num('MEM_FRONT_GATE_CHAT', 'memFrontGateChat', 0, (v) => v >= 0 && v <= 20));
  // the member's latest decision in the host-speech gate input (decisionLine); off by default,
  // MEM_FRONT_GATE_DECISION=0 wins over the config; logs/mem-front-gate-decision.off turns it off without a restart
  const gateDecOn = () => env.MEM_FRONT_GATE_DECISION !== '0' && (env.MEM_FRONT_GATE_DECISION === '1' || cfg.memFrontGateDecision === true) && !mark('mem-front-gate-decision.off');
  const status = () => ({ key: hasKey, gate_n: gateN, past_t: T.p, game_t: T.g, gate_who: gateWho, gate_chat: gateChatN, ...(gateDecOn() ? { gate_decision: true } : {}) });
  const logFile = logsDir ? path.join(logsDir, 'front.jsonl') : null;
  const write = (o) => { if (!logFile) return; try { fs.appendFileSync(logFile, JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n'); } catch { /* the log never stops a decision */ } };
  // a host_said decision the front did not run on (no memory context, the connection closed): one line
  const skip = ({ member, world, reportId, report, goalFacts = null, eventsFacts = null, side = null, why }) => {
    const utt = hostUtterance(report, member, members, { goalFacts, eventsFacts, side });
    if (utt) write({ member, world, report_id: reportId, utt: utt.slice(0, 300), skipped: why });
  };

  // N gate calls at once under one time limit (a call that ignores the abort still ends the batch at the limit);
  // the same request within GATE.SHARE_MS shares the batch in flight (with the neutral input: all members of a line).
  const batches = new Map();   // request text -> { t, p }
  function gateBatch(req) {
    const key = `${req.input}\u0000${JSON.stringify(req.questions)}`, t = now();
    for (const [k, b] of batches) if (t - b.t > GATE.SHARE_MS) batches.delete(k);
    const had = batches.get(key);
    if (had) return { p: had.p, shared: true };
    const p = (async () => {
      const t1 = Date.now();
      const ctl = new AbortController();
      let timer; const limit = new Promise((res) => { timer = setTimeout(() => { ctl.abort(); res({ ok: false, err: 'timeout' }); }, GATE.TIMEOUT_MS); });
      const one = () => Promise.race([Promise.resolve().then(() => gateFn(req, { signal: ctl.signal })).catch((e) => ({ ok: false, err: String(e?.message || e).slice(0, 200) })), limit]);
      const rs = await Promise.all(Array.from({ length: gateN }, one));
      clearTimeout(timer);
      return { ...gateMean(rs, gateN), ms: Date.now() - t1 };
    })();
    batches.set(key, { t, p });
    return { p, shared: false };
  }
  const gateLog = (g, b) => ({ past: +(g.pPast ?? 0).toFixed(3), game: +(g.pGame ?? 0).toFixed(3), ps: g.ps, gate_n: g.n, gate_got: g.got, past_sd: g.sdPast === undefined ? undefined : +g.sdPast.toFixed(3), game_sd: g.sdGame === undefined ? undefined : +g.sdGame.toFixed(3), gate_ms: g.ms, gate_err: g.err || undefined, gate_shared: b.shared || undefined });

  // Whether the host's words need the memory read; the verdict goes into L.
  async function needed({ member, name, side, utt, host, L }) {
    let v = { need: true, why: 'no-key' };
    if (hasKey !== false) {
      const chat = gateChatN > 0 ? chatLinesFromValidated(side.events, utt, gateChatN) : [];
      const decision = gateDecOn() ? decisionLineFromValidated(side.goal) : '';
      const b = gateBatch(gateRequest({ member: gateWho === 'name' ? (name || member) : member, host, utt, neutral: gateWho === 'neutral', chat, decision }));
      const g = await b.p;
      v = verdict(g, utt, T);
      Object.assign(L, gateLog(g, b), { gate_who: gateWho === 'id' ? undefined : gateWho, gate_chat: chat.length || undefined, gate_decision: decision ? true : undefined, word: v.wordPass || undefined });
    }
    Object.assign(L, { need: v.need, why: v.why });
    return v.need;
  }

  // One conversation: asks, reads the results, asks on, until it answers -> { end, answer, asked, log }, or { end, queries } when
  // it broke off: the last queries whose results it got (none: end 'failed').
  async function readOn({ conv, turn, ctx, wantTiles, itemNames, signal, L }) {
    const guard = createRepeatGuard((q) => itemNames.normalizeRecall([q])[0]);
    const meter = contextMeter({ chars: FRONT_SYSTEM.length });
    const asked = [], log = [];
    let last = null, got = null;
    const broke = (err) => { L.err = String(err).slice(0, 200); return got ? { end: 'error', queries: got } : { end: 'failed' }; };
    for (;;) {
      if (signal?.aborted) return { end: 'aborted' };
      const row = { queries: [], hits: [], chars: 0, query_ms: 0, call_ms: 0 };
      L.rounds.push(row);
      let r;
      try { r = await conv.say(turn, { signal }); } catch (e) { r = { ok: false, detail: String(e?.message || e) }; }
      const { input, cached, cache_write, output } = r.usage || {};
      Object.assign(row, { call_ms: r.ms ?? 0, input, cached, cache_write, output });
      if (signal?.aborted) return { end: 'aborted' };
      if (!r.ok) { if (r.detail_raw) L.err_raw = r.detail_raw; return broke(r.detail || r.error || 'call'); }
      meter.took(r.usage, turn.length, r.text.length);
      const a = firstJson(r.text);
      if (a?.decision === 'none' || a?.decision === 'answer') return log.length || str(a.found) ? { end: last || 'answer', answer: a, asked, log } : { end: 'none' };
      if (a?.decision !== 'recall' || last) return broke(`parse: ${last ? `asked on at the last call (${last})` : String(r.text).slice(0, 160)}`);
      const t0 = now(), parts = [];
      const { fresh, seen, res, put } = askRound(guard, itemNames, a.recall, (qs, had) => runQueries(ctx, qs, { wantTiles, number: asked.length + 1, room: meter.room((had.length ? seenNote(had).length : 0) + MORE.length + 2) }));
      let lastArg = null;
      if (!res) { if (guard.repeats >= STOP_AFTER) last = 'repeat'; else parts.push(REPEATED); } else {
        const items = res.items.filter((x) => x.sent);
        asked.push(...res.items); if (res.items.length) log.push(...res.log);
        Object.assign(row, { queries: res.items.map((x) => (x.sent ? x.q : { q: x.q, sent: false })), hits: res.log.map((x) => x.hits), chars: res.text.length, query_ms: now() - t0 });
        if (items.length) got = items.map((x) => x.q);
        if (put.length) parts.push(res.text); else if (guard.misses >= STOP_AFTER) { last = 'context'; lastArg = fresh; } else parts.push(narrowNote(fresh));
        if (seen.length) parts.push(seenNote(seen));
      }
      turn = [...parts, ...(last ? [LAST[last](lastArg)] : fresh.length ? [MORE] : [])].join('\n');
    }
  }

  // -> { log, place(room) }; neither throws. place: { block, failRefs } for the member's turn, with room characters left in its
  // conversation, and writes the log line. log null: not the host's words.
  // recallOk false: this decision cannot search (the block says nothing of recall).
  async function run({ member, name, world, reportId, ctx: inputCtx, report, goalFacts = null, eventsFacts = null, side = null, itemNames = createItemNames(null), recallOk = true, signal = null }) {
    const t0 = now(), nothing = { block: '', failRefs: [] };
    const L = { member, world, report_id: reportId };
    let ctx, utt = '', wantTiles = false, res = null;
    try {
      ctx = withMemoryStore(inputCtx);
      const S0 = isSideBundle(side) ? side : makeSideBundle({ stock: null, goal: readGoalFacts(goalFacts), events: readEventsFacts(eventsFacts, report), gear: null, vitals: null, world: null, obs: null });
      const speech = ctx ? hostSpeech(report, member, S0.goal, S0.events) : null;
      utt = speech?.text ?? '';
      if (!utt) return { log: null, place: () => nothing };
      L.utt = utt.slice(0, 300);
      const others = namesOthers(utt, member, members);
      if (others) Object.assign(L, { skipped: 'names-other', to: others });
      else {
        const host = ctx.store.meta().hostName || '호스트';
        if (await needed({ member, name, side: S0, utt, host, L }) && !signal?.aborted) {
          L.rounds = [];
          wantTiles = wantTilesFor(report, member, members, { addressedText: utt, signal, game: ctx.game });
          const hint = wantTiles && speech.addressed && replantOnly(utt, member, members) ? replantHint(ctx) : '';
          const turn = firstTurn(ctx, { name, utt, host, chat: chatOn() ? chatLinesFromValidated(S0.events, utt) : [], hint });
          res = open ? await readOn({ conv: open(member, world, FRONT_SYSTEM), turn, ctx, wantTiles, itemNames, signal, L }) : { end: 'failed' };
        }
        if (signal?.aborted) res = { end: 'aborted' };
      }
    } catch (e) { L.err = String(e?.message || e).slice(0, 200); res = L.need ? { end: 'failed' } : null; }
    if (res) L.end = res.end;
    L.total_ms = now() - t0;
    const place = (room = Infinity) => {
      let out = nothing;
      try {
        if (res?.answer) {
          const { block, failRefs, ...said } = readBlock(res.answer, res.asked, res.log, recallOk, room);
          Object.assign(L, said);
          out = { block, failRefs };
        } else if (res?.end === 'error') {
          const tail = recallOk ? `\n${MORE_RECALL}` : '';
          const r = runQueries(ctx, res.queries, { wantTiles, room: room - RAW_HEAD.length - tail.length - 1 });
          L.queries = res.queries;
          out = { block: `${RAW_HEAD}\n${r.text}${tail}`, failRefs: r.failRefs };
        } else if (res?.end === 'failed') out = { block: `${NOT_READ}${recallOk ? ' 필요하면 recall로 직접 찾는다.' : ''}`, failRefs: [] };
      } catch (e) { L.err = String(e?.message || e).slice(0, 200); }
      L.block_chars = out.block.length;
      write(L);
      return out;
    };
    return { log: L, place };
  }
  return { on, chatOn, run, skip, status };
}
