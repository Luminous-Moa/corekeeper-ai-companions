// front.mjs — on host_said reports the memory front runs three steps before the member's call.
//   1. Asks the Celeris gate whether the host's words need memory or game knowledge.
//      The default thresholds are past >= 0.5 or game >= 0.45. Gate errors and matches in GATE_RE
//      also trigger a search.
//   2. Calls role:front to generate queries when needed (default: claude-cli, claude-sonnet-5-5, effort low).
//      The system prompt holds only the member-independent shared rules so every member shares one cache and new
//      discoveries never invalidate it. The turn includes the memory index, the character name, the game section,
//      known game names, recent chat and the host's words (or [지금 상황]).
//      The front accepts up to MEM_MAX memory queries and K_MAX game queries.
//      On failure it can use fallbackQueries when memFrontFallback is on.
//   3. Runs the queries against the member's context and adds one block of results to the turn.
//      The member can still request its own recall when allowed.
// The bridge enables memFront by default. MEM_FRONT=0 or logs/mem-front.off disables the front.
// The front omits the recall hint when the member cannot search.
// MEM_FRONT=1 or memFront:true enables the front. The file switch takes effect without a restart.
// MEM_FRONT_CHAT=0, memFrontChat:false or logs/mem-front-chat.off removes recent chat from the query prompt.
//
// logs/front.jsonl records gate values, verdicts, generated queries, timings, injected character counts and skips.
// Its query_gen_* fields describe the query generation call for the configured front model, including token usage.
// The gate reads CELERIS_API_KEY from the process environment and removes it from process.env.
//
// Gate and query handling
//   A. The gate averages concurrent calls (MEM_FRONT_GATE_N / memFrontGateN, default GATE.N = 10).
//      Calls still pending at GATE.TIMEOUT_MS are dropped. If none succeed the gate reports an error.
//      Identical requests within GATE.SHARE_MS share a batch. By default the input identifies the member by id.
//      memFrontGateWho:'neutral' uses 'AI 캐릭터' so members can share the same batch for a host line.
//      memFrontGateChat adds earlier chat lines to the gate input (default 0).
//      memFrontPastT / memFrontGameT or MEM_FRONT_PAST_T / MEM_FRONT_GAME_T set the thresholds.
//   B. The front builds the query prompt before acquiring a slot. Time spent waiting counts toward the timeout.
//      If less than QUERY_GEN.MIN_LEFT_MS remains, the call fails as busy.
//   C. The log keeps the first 600 characters of the query response. The parser reads every JSON object.
//      If any object has recall, the parser uses the recall and game lists from those objects.
//      Otherwise it accepts game and memory lists and bare query objects.
//   D. the same member, world, host_order id and host line (normalized) within REUSE_MS (env MEM_FRONT_REUSE_SEC /
//      config memFrontReuseSec): the earlier verdict and queries are used again (the search runs anew), logged as
//      reuse. A new saying of the same words gets a new order id: judged anew.
//   E. the host's words are the ones this member got (hostUtterance: host_order.text, else the newest line naming it or
//      @모두/@all); only when there is none and the newest host line names other members (@name, not this member, not
//      @모두/@all): skip the gate and query generation and log the skip (Core/AIMention.cs Parse).
//   F. the instruction says to check an earlier hand-over with the goal key g:give:<item>, not about p:<host>.
// memFrontAll extends the gate and query generation to non-speech reports. It is off by default.
// the switch memFrontAll (env MEM_FRONT_ALL=1 / config memFrontAll:true; MEM_FRONT_ALL=0 wins; the file
// logs/mem-front-all.off turns it off without a restart; needs the front itself on). Off (default): speech only.
// Speech and situation share the unified system prompt, fallback queries, count caps, safety net, configurable
// query timeout and QUERY_GEN.MAX_ALL.
// memFrontCode (MEM_FRONT_CODE=1 / config memFrontCode:true / logs/mem-front-code.off) is off by default.
// For non-speech reports it skips both the gate and the query model. Only CODE_TRIGGERS (memFrontCodeTriggers)
// get local queries from codeQueries, subject to count caps.
// memFrontAll takes precedence over memFrontCode.
// memFrontAll on, every upper-LLM call gets the front:
//   - a report that is not the host's words (the "situation": periodic, goal_stalled, plan_done, goal_done, back_up, …)
//     is judged by its own gate input (situationText, ≤ 600 chars, no chat lines) and questions (kind past/now/routine
//     + game; the choice order reversed in half of the N calls), thresholds memFrontSitPastT / memFrontSitGameT (env
//     MEM_FRONT_SIT_PAST_T / MEM_FRONT_SIT_GAME_T), default 0.3 / 0.3.
//   - by default the gate runs first. Only a need verdict or a gate error triggers query generation.
//     With memFrontParallel:true or MEM_FRONT_PARALLEL=1 both calls start together. A negative verdict
//     discards the generated queries (parallel_drop).
//   - the query prompt: the index, character name, game section, known names, a [지금 상황] block (≤ 3000 chars),
//     the last chat lines, and "계기: …" last; the system is ONE shared instruction for every member and both turns
//     (querySystemAll: both paragraphs, the B1 links and the B4 heard lines, with no per-member name or view data);
//   - if query generation fails (busy, timeout, parse, usage limit), fallbackQueries picks queries by trigger.
//     The block marks them as defaults. Set memFrontFallback:false or MEM_FRONT_FALLBACK=0 to disable them.
//   - the same situation again within SIT.REUSE_MS (memFrontSitReuseSec; same member, world, goal, why_ended, plan step,
//     host order id, and the same trigger or a retry) reuses the queries, the search runs anew;
//   - smelt_overlap is skipped. Up to QUERY_GEN.MAX_ALL (3) query calls run concurrently.
//   - COUNT_N (memFrontN) limits entries per query kind and section. SAFE_MAX (memFrontSafeMax, default 40000)
//     caps the total character count. The log marks this cut as safe_cut.
//   - memFrontQuerySec sets the query timeout (default 8 s).
//   - front.jsonl records mode, trigger, fallback, parallel_drop, count_cut and safe_cut.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { withMemoryStore, memoryIndex, runQueries, B1_HEAD, talkNames, sentenceNames, withTimeHelp, nowMs, tagUnix, clockRel } from './memory.mjs';
import { makeSideBundle, isSideBundle } from './sidefacts.mjs';
import { readGoalFacts } from './goalfacts.mjs';
import { readEventsFacts } from './eventsfacts.mjs';
import { readGearFacts } from './gearfacts.mjs';
import { readVitalsFacts, openGraves, lastFightEnemy, lastFellTile, lastDownKiller } from './vitalsfacts.mjs';
import * as kg from '../knowledge/kg.mjs';

// N 10: the flip rate over 106 gold/play keys (id input) was 0 from N=3 on at 0.5/0.45 and 0.94 % at N=10 for 0.7/0.5
// (one key sat on the threshold); 10 calls at once take as long as one (about 0.2 s
// warm, 0.6 s on new connections; 160 at once still all 200, 320 got 429s). SHARE_MS: the members' reports of one host
// line arrive within a few seconds (front.jsonl 11-12: 0~25 s apart).
export const GATE = { PAST_T: 0.5, GAME_T: 0.45, TIMEOUT_MS: 2000, N: 10, N_MAX: 40, SHARE_MS: 30000 };
// D: a member's report of the same host instruction again — the game's resend (11-12: grok #27/#28 1.5 min apart after
// a 52 s CLI timeout; claude #52/#53 9 s and #55/#56 14 s, the answer thrown away as old and asked again; each pair one
// host_order id). 180 s covers one member call at
// its longest (90 s) and the resend, and is short enough that words said again minutes later are judged anew.
export const REUSE_MS = 180000;
// MAX_ALL (B2): with every call on the front, one slot per member (three members calling at once never wait as busy)
export const QUERY_GEN = { TIMEOUT_MS: 8000, MAX: 2, MAX_ALL: 3, MIN_LEFT_MS: 2500, HARD_EXTRA_MS: 2000, CACHE_WARM_MS: 270000 };
// B2: the situation path. PAST_T / GAME_T: the starting thresholds, leaning to "need" (design 1-2; the new gold sets
// them). REUSE_MS covers repeated situations. TEXT_MAX limits gate input and STATE_MAX limits the query prompt's
// [지금 상황] block. EV_GATE and EV_QUERY limit the event lines in each.
export const SIT = { PAST_T: 0.3, GAME_T: 0.3, REUSE_MS: 60000, TEXT_MAX: 600, STATE_MAX: 3000, EV_GATE: 2, EV_QUERY: 5 };
// the triggers the situation path skips: smelt_overlap (smeltoverlap d7e6f77d: every fact in the report, search off)
export const SIT_SKIP = new Set(['smelt_overlap']);
// Default cap for capParts callers that do not pass an explicit limit.
export const INJECT_MAX = 15000;
// B2 (user 11-15): with memFrontAll on, the count cap (COUNT_N) bounds the block; this character cap is only the safety
// net for an abnormal result (the 11-15 results under the count cap: max 24.1k), logged as safe_cut when it cuts
export const SAFE_MAX = 40000;
const MARK_RESERVE = 50, QUERY_HEAD_MAX = 400;
export const CHAT_LINES = 6;
const MEM_MAX = 3, K_MAX = 3;
export const GATE_RE = /또|다시|아까|마저|하던|전에|저번|지난번|처음에/;
const CELERIS = { url: 'https://inference.celeris.ai/celeris-1-decision/v1/decisions', model: 'celeris-1.1-decision' };

// ---------------------------------------------------------------- the host's words of this report
// On host_said, the words this member got (frontfix review, 2026-11-12): the report's host_order.text — the game's latest
// host instruction to this member, set by AIPlanner.OnHostSaid right before the host_said report (an "/ai goal" order
// is not a chat line and is passed over) —, else the newest host line naming this member or @모두/@all, else the
// newest host line (front E then skips it when it names other members). Without member: the newest host line (the
// rule of 4d1948e2). The chat holds every member's lines: a report built late (the member busy) can have newer lines
// to others after its own (grok #27/#28 of 11-12: host_order '@모두 나 거대 버섯…', newest '@Claude 수리하면…').
// Otherwise none: no front.
const OPEN_ORDER_STATES = new Set(['받음', '따름', '미룸', '막힘']);
const latestOrderOf = (gf) => (gf?.known && gf.latest_order_id > 0 ? gf.orders.get(gf.latest_order_id) || null : null);
const openOrdersOf = (gf) => (gf?.known ? [...gf.orders.values()].filter((o) => o.id !== gf.latest_order_id && OPEN_ORDER_STATES.has(o.state)).reverse() : []);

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
// oldest first, at most n. Inside front.run, ef comes from readEventsFacts(eventsFacts, report) and fails closed
// to [] on events/chat length mismatch; standalone chatLines validates eventsFacts schema without a report object.
function chatLinesFromValidated(ef, utt, n = CHAT_LINES) {
  if (!ef?.known) return [];
  const chat = ef.chat.filter((x) => x && x.text);
  let end = chat.length;
  for (let i = chat.length - 1; i >= 0; i--) if (chat[i].host === true && String(chat[i].text).trim() === utt) { end = i; break; }
  return chat.slice(0, end).map((x) => {
    const who = x.from ? (x.is_me ? `${x.from}(나)` : x.from) : (x.host ? '호스트' : '?');
    return `${who}: ${String(x.text).replace(/\s+/g, ' ')}`;
  }).slice(-n);
}
export function chatLines(eventsFacts, utt, n = CHAT_LINES) {
  return chatLinesFromValidated(readEventsFacts(eventsFacts), utt, n);
}

// ---------------------------------------------------------------- E. who the host line names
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

// ---------------------------------------------------------------- 1. the gate
// T: the thresholds in use ({ p, g }; config memFrontPastT / memFrontGameT), the GATE defaults when not given
export function verdict({ ok, pPast, pGame }, utt, T = { p: GATE.PAST_T, g: GATE.GAME_T }) {
  const wordPass = GATE_RE.test(utt);
  if (!ok) return { need: true, why: 'gate-error', wordPass };
  if (pPast >= T.p) return { need: true, why: 'past', wordPass };
  if (pGame >= T.g) return { need: true, why: 'game', wordPass };
  if (wordPass) return { need: true, why: 'words', wordPass };
  return { need: false, why: 'no', wordPass };
}
// the 11-12 sim gateK: the same input and questions, byte for byte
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
// A (measured, off by default): the input without the member's name, and the chat lines before the host line
export const NEUTRAL = 'AI 캐릭터';
export const gateInputNeutral = (host, utt) => `Core Keeper 게임 속 AI 캐릭터에게 ${host}(호스트)가 방금 이렇게 말했다: "${utt}"`;
// memall (user decision 11-15, off by default — MEM_FRONT_GATE_DECISION=1 / config memFrontGateDecision:true): the
// member's latest decision (its goal and why, short) after the host's words, so "@ChatGPT 이제 자율행동" is judged with
// what it was doing ("주석 3개 더 캐면 주석 검"). Off: the input byte for byte as before. The gate (Celeris) has no cache;
// The system prompt and turn for query generation stay the same.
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
// ---------------------------------------------------------------- B2: the situation (a report that is not the host's words)
// each trigger as one Korean line (design 1-1); an unknown trigger is named as it is
export const TRIGGER_KO = {
  host_said: '호스트가 말하거나 지시했다',
  goal_stalled: '목표가 막혔다', plan_step_failed: '계획의 한 단계가 실패했다', plan_step_unused: '계획의 한 단계가 쓰이지 않고 끝났다',
  back_up: '쓰러졌다가 코어에서 다시 일어났다', fight_end: '싸움이 끝났다',
  plan_done: '계획을 다 마쳤다', goal_done: '목표를 이뤘다', goal_end: '목표가 끝났다',
  action_replan: '하던 일 중에 코드가 다시 판단을 청했다(까닭은 최근 일의 끝 줄)', periodic: '정해진 때가 되어 하던 일을 다시 본다',
  gear_worn: '장비가 닳아 곧 부서진다', gear_broken: '장비가 부서졌다', smelt_ready: '넣어 둔 가공이 다 됐다',
  rare_find: '호스트가 직접 캐도록 남겨 두는 희귀 채집물을 처음 봤거나, 길을 뚫다가 그런 것을 부숴 얻었다',
  retry: '앞의 답이 받아들여지지 않아 다시 묻는다',
  station_taken: '앞의 답에서 남이 먼저 맡았거나 기지에 이미 생긴 시설 단계를 게임 쪽이 뺐다',
};
export const triggerKo = (t) => TRIGGER_KO[t] || `계기 ${t || '없음'}`;
const clip1 = (s, n) => { s = String(s ?? '').replace(/\s+/g, ' ').trim(); return s.length > n ? s.slice(0, n - 1) + '…' : s; };
const goalTextOf = (r) => { const g = r?.state?.work?.goal_now?.text; return g && g !== '없음' ? g : ''; };
// the plan as one line: the stopped step and why, or the step now (k/n) and the next ones
function planLine(p, n = 160) {
  if (!p || typeof p !== 'object') return '';
  if (p.stopped) return clip1(`${p.stopped.at || '?'} — ${p.stopped.why || ''}${Array.isArray(p.stopped.left) && p.stopped.left.length ? ` / 남은 단계: ${p.stopped.left.join(' → ')}` : ''}`, n);
  if (p.now) return clip1(`${p.step ?? '?'}/${p.of ?? '?'} ${p.now}${Array.isArray(p.next) && p.next.length ? ` → ${p.next.join(' → ')}` : ''}${p.paused ? ' (멈춤)' : ''}`, n);
  return '';
}
const orderLine = (o, n = 120) => o && o.text ? clip1(`${o.text} (상태 ${o.state || '?'}${Number.isFinite(o.ago_s) ? `, ${o.ago_s}초 전` : ''})`, n) : '';
const tlOf = (r) => (Array.isArray(r?.timeline) ? r.timeline : []);
const tlByKind = (r, kind) => tlOf(r).filter((x) => x && x.kind === kind);
const lastStepEndOf = (r) => { const ends = tlByKind(r, 'step_end'); return ends.length ? ends[ends.length - 1] : null; };
const stepEndDetail = (se) => (!se ? '' : [se.outcome, se.handling, se.what, se.where, se.basis].filter(Boolean).join(' · '));
const entryTextOf = (x) => (typeof x === 'string' ? x : (x && typeof x.text === 'string' ? x.text : ''));
function timelineLine(ev) {
  if (!ev || typeof ev !== 'object') return '';
  if (typeof ev.text === 'string' && ev.text) return ev.text;
  if (ev.kind === 'answer_rejected') return `직전 답 거절: ${ev.reason || ''}`;
  if (ev.kind === 'step_end') {
    const detail = stepEndDetail(ev);
    return `${ev.step || ev.goal || '단계 끝'}${detail ? ` — ${detail}` : ''}`;
  }
  if (ev.kind === 'host_stop') {
    const effs = Array.isArray(ev.effects)
      ? ev.effects.map((e) => [e?.kind, e?.target, e?.state, e?.detail].filter(Boolean).join(' ')).filter(Boolean).join(', ')
      : '';
    return `호스트 멈춤${effs ? `: ${effs}` : ''}`;
  }
  if (ev.kind === 'failure_group') {
    if (ev.more_groups || ev.more_count) return `그 밖 실패 ${ev.more_groups || 0}종 ${ev.more_count || 0}건`;
    return `${ev.skill || '실패'} ${ev.count || 1}회: ${ev.reason || ''}`;
  }
  return '';
}
const EV_SKIP_KINDS = new Set(['chat', 'my_decision', 'gear_alert', 'smelt_alert', 'find_alert', 'fight', 'down']);
const evLines = (r, k) => tlOf(r).filter((x) => x && !EV_SKIP_KINDS.has(x.kind)).map(timelineLine).filter(Boolean).slice(-k);
function lastFightText(r) {
  const tlF = tlByKind(r, 'fight');
  if (tlF.length) return entryTextOf(tlF[tlF.length - 1]);
  const recF = Array.isArray(r?.recent?.fights) ? r.recent.fights : [];
  return recF.length ? entryTextOf(recF[recF.length - 1]) : '';
}
function lastDownText(r) {
  const tlD = tlByKind(r, 'down');
  if (tlD.length) return entryTextOf(tlD[tlD.length - 1]);
  const recD = Array.isArray(r?.recent?.downs) ? r.recent.downs : [];
  return recD.length ? entryTextOf(recD[recD.length - 1]) : '';
}
// Gate input for a situation, at most SIT.TEXT_MAX chars (chat lines omitted).
export function situationText(report, member, { goalFacts = null, side = null } = {}) {
  const S0 = isSideBundle(side) ? side : null;
  const gf = S0 ? S0.goal : readGoalFacts(goalFacts);
  const r = report || {}, trig = r.wake?.trigger || '', work = r.state?.work || {}, me = r.state?.body?.me || {};
  const L = [`Core Keeper 게임 속 AI 캐릭터 ${member}가 다음 할 일을 정하려 한다.`, `계기: ${triggerKo(trig)}(${trig || '?'}).`];
  const now = goalTextOf(r), lastSe = lastStepEndOf(r);
  const last = lastSe ? (lastSe.step || lastSe.goal || '') : '', why = stepEndDetail(lastSe);
  const g = [now ? `지금 목표: ${clip1(now, 90)}` : '지금 목표: 없음', last ? `방금 끝난 목표: ${clip1(last, 70)}${why ? ` — ${clip1(why, 60)}` : ''}` : ''].filter(Boolean).join(' / ');
  L.push(g);
  const pl = planLine(work.plan, 130); if (pl) L.push(`계획: ${pl}`);
  const ho = orderLine(latestOrderOf(gf), 100); if (ho) L.push(`호스트의 가장 최근 지시: ${ho}`);
  const ev = evLines(r, SIT.EV_GATE).map((x) => clip1(x, 90)); if (ev.length) L.push(`최근 일: ${ev.join(' / ')}`);
  const body = [me.hp ? `체력 ${me.hp}` : '', me.hunger != null ? `배고픔 ${me.hunger}` : '', Number.isFinite(me.core_dist) ? `코어에서 ${me.core_dist}칸` : '', trig === 'back_up' ? '쓰러졌다가 막 일어남' : ''].filter(Boolean).join(', ');
  if (body) L.push(`몸: ${body}`);
  const t = L.join('\n');
  return t.length > SIT.TEXT_MAX ? t.slice(0, SIT.TEXT_MAX) : t;
}
// design 1-1: the situation's questions; flip: the choices in reverse order (half of the N calls, 11-14 sim)
export function situationQuestions(member, flip = false) {
  const choices = [
    { value: 'past', description: '전에 겪은 일(같은 목표를 해 본 결과·막힌 까닭, 쓰러진 곳과 원인, 받은 부탁의 진행, 둔 곳·본 곳)을 떠올려야 다음 할 일을 잘 정할 수 있다.' },
    { value: 'now', description: '보고에 있는 지금 상태만으로 다음 할 일을 정할 수 있다.' },
    { value: 'routine', description: '하던 계획을 그대로 이어 가면 되어 따로 볼 것이 없다.' },
  ];
  return [
    { type: 'choice', name: 'kind', instructions: `${member}가 다음 할 일을 잘 정하려면 무엇이 필요한가?`, choices: flip ? [...choices].reverse() : choices },
    { type: 'predicate', name: 'game', instructions: '다음 할 일을 정하려면 게임 지식(물건을 얻는 법·재료·제작대에서 만드는 것·장비 효과·몬스터 정보·게임 규칙)을 봐야 하는가?' },
  ];
}
// Builds n situation gate requests from one input, reversing choices in the second half.
export function situationRequests(member, report, n, { goalFacts = null, eventsFacts = null, side = null } = {}) {
  const input = situationText(report, member, { goalFacts, eventsFacts, side }), keep = n - Math.floor(n / 2);
  return Array.from({ length: n }, (_, i) => ({ input, questions: situationQuestions(member, i >= keep) }));
}
// no word rule (the words are the host's); gate error → need
export function verdictSit({ ok, pPast, pGame }, T = { p: SIT.PAST_T, g: SIT.GAME_T }) {
  if (!ok) return { need: true, why: 'gate-error' };
  if (pPast >= T.p) return { need: true, why: 'past' };
  if (pGame >= T.g) return { need: true, why: 'game' };
  return { need: false, why: 'no' };
}
// [지금 상황] turn block (<= SIT.STATE_MAX): current goal, open orders, body, and recent timeline facts.
export function situationState(report, { vitalsFacts = null, goalFacts = null, side = null } = {}) {
  const S0 = isSideBundle(side) ? side : null;
  const gf = S0 ? S0.goal : readGoalFacts(goalFacts);
  const r = report || {}, trig = r.wake?.trigger || '', work = r.state?.work || {}, me = r.state?.body?.me || {}, rec = r.recent || {};
  const L = [`계기: ${triggerKo(trig)}(${trig || '?'})`];
  const gn = work.goal_now || {};
  L.push(`지금 목표: ${goalTextOf(r) ? clip1(`${gn.text}${gn.by ? ` (정한 쪽 ${gn.by}${Number.isFinite(gn.for_s) ? `, ${gn.for_s}초째` : ''})` : ''}`, 300) : '없음'}`);
  if (work.step && typeof work.step === 'object') L.push(`단계 진행: ${clip1(JSON.stringify(work.step), 160)}`);
  const pl = planLine(work.plan, 400); if (pl) L.push(`계획: ${pl}`);
  if (work.plan?.dropped?.steps?.length) L.push(`계획에서 빠진 단계: ${clip1(work.plan.dropped.steps.join(' → '), 200)}`);
  if (Array.isArray(work.extra) && work.extra.length) L.push(`곁목표: ${clip1(work.extra.map((x) => `${x.item} ${x.have ?? 0}/${x.count ?? '?'}${x.filled ? '(채움)' : ''}`).join(', '), 240)}`);
  const lastSe = lastStepEndOf(r);
  if (lastSe) {
    const last = lastSe.step || lastSe.goal || '';
    if (last) L.push(`방금 끝난 목표: ${clip1(last, 200)}`);
    const why = stepEndDetail(lastSe);
    if (why) L.push(`끝난 까닭: ${clip1(why, 240)}`);
  }
  if (Array.isArray(rec.ended) && rec.ended[0]) { const e = rec.ended[0]; L.push(`마지막으로 끝난 목표 결과: ${clip1(`${e.do} ${e.item || ''} ${e.count ?? ''} → ${e.end}${e.got != null ? `, 얻음 ${e.got}` : ''}${Number.isFinite(e.ago_s) ? `, ${e.ago_s}초 전` : ''}`, 160)}`); }
  const ld = gf.known ? gf.last_decision : null;
  if (ld && (ld.head || ld.why)) L.push(`지난 판단: ${clip1(ld.head, 300)}${ld.why ? ` — ${ld.why}` : ''}`);
  const ev = evLines(r, SIT.EV_QUERY).map((x) => `- ${clip1(x, 220)}`); if (ev.length) L.push('최근 일(오래된 것부터):', ...ev);
  const latestOrder = latestOrderOf(gf);
  const ho = orderLine(latestOrder, 240); if (ho) L.push(`호스트의 가장 최근 지시: ${latestOrder.id != null ? `#${latestOrder.id} ` : ''}${ho}`);
  const open = openOrdersOf(gf).filter((o) => o && o.text);
  if (open.length) L.push(`열린 호스트 지시: ${clip1(open.map((o) => `#${o.id} ${o.text} (${o.state || '?'})`).join(' / '), 300)}`);
  L.push(`몸: ${[me.hp ? `체력 ${me.hp}` : '', me.hunger != null ? `배고픔 ${me.hunger}` : '', me.hand ? `손 ${clip1(me.hand, 80)}` : '', Number.isFinite(me.core_dist) ? `코어에서 ${me.core_dist}칸` : '', me.tile ? `tile:${me.tile}` : ''].filter(Boolean).join(', ') || '모름'}`);
  const gearAlert = tlByKind(r, 'gear_alert').map((x) => x.text).filter(Boolean).join(' / ');
  if (gearAlert) L.push(`장비 알림: ${clip1(gearAlert, 200)}`);
  const smeltAlert = tlByKind(r, 'smelt_alert').map((x) => x.text).filter(Boolean).join(' / ');
  if (smeltAlert) L.push(`가공 알림: ${clip1(smeltAlert, 200)}`);
  const findAlert = tlByKind(r, 'find_alert').map((x) => x.text).filter(Boolean).join(' / ');
  if (findAlert) L.push(`희귀 채집물 알림: ${clip1(findAlert, 600)}`);
  const lastFight = lastFightText(r);
  if (lastFight) L.push(`마지막 싸움: ${clip1(lastFight, 200)}`);
  const lastDown = trig === 'back_up' ? lastDownText(r) : '';
  if (lastDown) L.push(`마지막 쓰러짐: ${clip1(lastDown, 240)}`);
  const graves = openGraves(S0 ? S0.vitals : readVitalsFacts(vitalsFacts));
  if (graves.length) L.push(`남은 무덤: ${clip1(graves.map((g) => `${g.at}(${g.itemsCount}종)`).join(', '), 160)}`);
  const t = L.join('\n');
  return t.length > SIT.STATE_MAX ? t.slice(0, SIT.STATE_MAX) : t;
}
// the goal key a situation is about (g:do:Item, as goal_end writes it): stopped step -> plan_now -> recent_first
const GOAL_DO_RE = /^[a-z_]+$/;
const GOAL_ITEM_RE = /^[A-Z][A-Za-z0-9_]*$/;
const cleanGoalDo = (s) => { const t = String(s || '').trim(); return GOAL_DO_RE.test(t) ? t : ''; };
const cleanGoalItem = (s) => { const t = String(s || '').trim(); return GOAL_ITEM_RE.test(t) ? t : ''; };
function goalStepOfValidated(gf) {
  if (!gf?.known) return { do: '', item: '', mode: '' };
  if (gf.stopped) {
    const d = cleanGoalDo(gf.stopped.at_do);
    if (d) return { do: d, item: cleanGoalItem(gf.stopped.at_item), mode: d === 'explore' && gf.last?.do === 'explore' ? (gf.last.mode || '') : '' };
  }
  if (gf.plan_now) {
    const d = cleanGoalDo(gf.plan_now.do);
    if (d) return { do: d, item: cleanGoalItem(gf.plan_now.item), mode: d === 'explore' && gf.now?.do === 'explore' ? (gf.now.mode || '') : '' };
  }
  if (gf.now?.do === 'explore' && gf.now?.mode === 'dig') {
    return { do: 'explore', item: '', mode: 'dig' };
  }
  if (gf.recent_first) {
    const d = cleanGoalDo(gf.recent_first.do);
    if (d) return { do: d, item: cleanGoalItem(gf.recent_first.item), mode: '' };
  }
  return { do: '', item: '', mode: '' };
}
function goalKeyOfValidated(gf) {
  const s = goalStepOfValidated(gf);
  if (s.do === 'explore' && s.mode === 'dig') return 'g:explore:dig';
  return s.do ? `g:${s.do}${s.item ? `:${s.item}` : ''}` : '';
}
export function goalKeyOf(goalFacts) {
  return goalKeyOfValidated(readGoalFacts(goalFacts));
}
// When query generation fails, pick queries from the trigger (memory first, then game). The host parameter supplies
// the host's name for about p:<host> (an open order, or the host's words)
// memall (review-B2 하-4): the host's words lead too — a find of the first game name they hold (its Korean name), else of
// their first content word (not an @name, not a common word), after about p:<host> and the goal
const FIND_STOP = new Set(['어디', '어디야', '어디에', '뭐', '뭐야', '뭐해', '왜', '이제', '지금', '그거', '거기', '여기', '저기', '이거', '저거', '좀', '다시', '그럼', '그래', '다들', '모두', '우리', '나랑', '너', '너는', '있어', '없어', '했어', '해줘', '줘', '해', '할', '수', '있어?', '알아', '몰라']);
export function speechFind(utt, game = null) {
  const t = String(utt || '').replace(/@\S+/g, ' ').trim();
  if (!t) return '';
  // (review-merge 하-7: the most complete name of the sentence, as find does — "버섯 모자" is 버섯인간 모자)
  const ks = game ? [...sentenceNames(game, t, talkNames(game, t))] : [];
  const k = ks.sort((a, b) => (game.nodes[b]?.ko || '').length - (game.nodes[a]?.ko || '').length)[0] || null, n = k ? game.nodes[k] : null;
  if (n?.ko || n?.name) return n.ko || n.name;
  const w = t.split(/\s+/).map((x) => x.replace(/[?!.,~…]+$/g, '')).find((x) => x.length >= 2 && !FIND_STOP.has(x));
  return w || '';
}
// A stop selects its near sections from structured goal_facts (move_blocked -> ways around; otherwise chests and stations).
// A down queries the downs, fights, and avoided places where it fell. Gear queries stations and chests.
const SHOW_MOVE = ['blocked', 'dead_end', 'avoid', 'down'], SHOW_STORE = ['chest', 'station'], SHOW_DOWN = ['down', 'fight', 'avoid'], SHOW_GEAR = ['station', 'chest'];
const isMoveStop = (gf) => !!(gf.known && (gf.last?.move_blocked || gf.stopped?.move_blocked));
function knownGraphNames(game) {
  if (!game?.nodes) return null;
  return game._frontNames ||= (() => {
    const m = new Map();
    for (const [k, n] of Object.entries(game.nodes))
      if (k.startsWith('o:') && n?.name && !m.has(n.name)) m.set(n.name, k);
    return m;
  })();
}
function stopItems(gf, game) {
  if (!gf.known) return [];
  const en = knownGraphNames(game);
  if (!en) return [];
  const out = [];
  for (const src of [gf.last?.items, gf.stopped?.items]) {
    if (!Array.isArray(src)) continue;
    for (const it of src)
      if (typeof it === 'string' && en.has(it) && !out.includes(it)) out.push(it);
  }
  return out;
}
const stopShow = (gf) => [...(isMoveStop(gf) ? SHOW_MOVE : SHOW_STORE)];
export function fallbackQueries(report, { host = '', speech = false, utt = '', game = null, gearFacts = null, vitalsFacts = null, goalFacts = null, side = null } = {}) {
  const S0 = isSideBundle(side) ? side : null;
  const r = report || {}, t = r.wake?.trigger, gf = S0 ? S0.goal : readGoalFacts(goalFacts), key = goalKeyOfValidated(gf), mq = [], kq = [];
  const add = (q) => { const k = JSON.stringify(q); if (![...mq, ...kq].some((x) => JSON.stringify(x) === k)) (q.q === 'game' ? kq : mq).push(q); };
  const latestOrder = latestOrderOf(gf);
  const openOrder = openOrdersOf(gf).some((o) => o && o.text) || (latestOrder && ['받음', '따름'].includes(latestOrder.state));
  if (speech) { if (host) add({ q: 'about', target: `p:${host}` }); if (key) add({ q: 'goal', key }); const w = speechFind(utt, game); if (w) add({ q: 'find', text: w }); }
  else if (['goal_stalled', 'plan_step_failed', 'plan_step_unused'].includes(t)) { if (key) add({ q: 'goal', key }); add({ q: 'near', place: 'here', radius: 24, show: stopShow(gf) }); }
  else if (t === 'back_up') { const vf = S0 ? S0.vitals : readVitalsFacts(vitalsFacts); add({ q: 'near', place: lastFellTile(vf) || 'here', radius: 32, show: [...SHOW_DOWN] }); add({ q: 'when', ago_min: [30, 0], kind: 'down' }); }
  else if (t === 'fight_end') { const e = lastFightEnemy(S0 ? S0.vitals : readVitalsFacts(vitalsFacts)); if (e) add({ q: 'about', target: e }); if (key) add({ q: 'goal', key }); }
  else if (t === 'rare_find') add({ q: 'near', place: 'here', radius: 24, show: ['find'] });
  else if (t === 'gear_worn' || t === 'gear_broken') { const gfGear = S0 ? S0.gear : readGearFacts(gearFacts); const g = gfGear.known ? (gfGear.alert.items[0] || gfGear.hand.item) : ''; if (g) { add({ q: 'goal', key: `g:craft:${g}` }); add({ q: 'game', op: 'how', target: g }); } add({ q: 'near', place: 'base', radius: 32, show: [...SHOW_GEAR] }); }
  else if (key) add({ q: 'goal', key });
  if (!speech && openOrder && host) add({ q: 'about', target: `p:${host}` });
  return [...mq.slice(0, MEM_MAX), ...kq.slice(0, K_MAX)];
}

// Local code-only query selection for non-speech triggers in CODE_TRIGGERS (no gate or query-gen call).
export const CODE_TRIGGERS = ['goal_stalled', 'plan_step_failed', 'plan_step_unused', 'action_replan', 'back_up'];
// the queries of the code path for one report ([] when the trigger is not one of `triggers`); game: the game graph
// (ctx.game) to keep only names it knows
export function codeQueries(report, { game = null, triggers = CODE_TRIGGERS, gearFacts = null, vitalsFacts = null, goalFacts = null, side = null } = {}) {
  const r = report || {}, t = r.wake?.trigger;
  if (!triggers.includes(t)) return [];
  const S0 = isSideBundle(side) ? side : null;
  const gf = S0 ? S0.goal : readGoalFacts(goalFacts);
  const mq = [], kq = [];
  const add = (q) => { const k = JSON.stringify(q); if (![...mq, ...kq].some((x) => JSON.stringify(x) === k)) (q.q === 'game' ? kq : mq).push(q); };
  const key = goalKeyOfValidated(gf);
  if (key && t !== 'back_up') add({ q: 'goal', key });   // back_up: the down first, the goal last
  if (['goal_stalled', 'plan_step_failed', 'plan_step_unused'].includes(t)) {
    const step = goalStepOfValidated(gf);
    for (const it of stopItems(gf, game)) if (it !== step.item) add({ q: 'about', target: it });
    if (isMoveStop(gf)) add({ q: 'near', place: 'here', radius: 16, show: [...SHOW_MOVE] });
  } else if (t === 'action_replan') {
    const step = goalStepOfValidated(gf);
    if (step.item && ['gather', 'craft', 'smelt', 'cook'].includes(step.do)) add({ q: 'game', op: 'how', target: step.item });
    const gfGear = S0 ? S0.gear : readGearFacts(gearFacts);
    if (gfGear.known && (gfGear.hand.worn || gfGear.hand.broken || gfGear.alert.has)) add({ q: 'about', target: 'SalvageAndRepairStation' });
  } else if (t === 'back_up') {
    const vf = S0 ? S0.vitals : readVitalsFacts(vitalsFacts);
    const fell = lastFellTile(vf);
    add({ q: 'near', place: fell || 'here', radius: 24, show: [...SHOW_DOWN] });
    const enemy = lastDownKiller(vf);
    if (enemy) add({ q: 'about', target: enemy });
    add({ q: 'when', ago_min: [30, 0], kind: 'down' });
    if (key) add({ q: 'goal', key });
  }
  return [...mq.slice(0, MEM_MAX), ...kq.slice(0, K_MAX)];
}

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
// the gate's answers as numbers, or null when the shape is not the one asked for (review 1: treated as an error → need)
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

// ---------------------------------------------------------------- 2. generate memory and game queries
const GAME_ADD = '필요하면 그 캐릭터가 본 범위의 게임 지식도 함께 꺼낸다. '
  + 'game: how 얻는 법·재료·만드는 곳, uses 쓰임·효과·몬스터 정보, station 그 제작대에서 만들 수 있는 것(레시피 목록), find 이름·장착 칸·효과 낱말·세트로 찾기(\'반지\', \'근접 무기\'), rule 게임 규칙(target은 낱말). target은 쉼표로 여럿. '
  + '물건을 만들어 달라는 말이면 그 물건의 how를, 여러 조각을 함께 말하면 그 조각들이나 그것들을 만드는 제작대의 station을, 장비 종류로 물으면 find를, 게임의 원리로 물으면 rule을 쓴다. '
  + "예: '나무 활 만들 수 있어?' → {\"q\":\"game\",\"op\":\"how\",\"target\":\"나무 활\"} / '요리 솥에서 뭐 만들어?' → {\"q\":\"game\",\"op\":\"station\",\"target\":\"요리 솥\"} / '바지 좋은 거 있어?' → {\"q\":\"game\",\"op\":\"find\",\"target\":\"바지\"} / '벽 부수는 적 있어?' → {\"q\":\"game\",\"op\":\"rule\",\"target\":\"벽\"}. "
  + `game 질의는 기억 질의와 따로 ${K_MAX}개까지 쓴다. 게임 지식이 필요 없으면 쓰지 않는다.`;
const PROMPT2 = 'game의 target은 [게임 물건 이름] 목록에 있는 이름(한국어나 영어)이나 o:키를 그대로 쓴다. 사람이 쓴 말이 목록 이름과 다르면 가장 가까운 목록 이름으로 바꿔 쓴다. station은 질의 하나에 제작대 하나만 쓴다. '
  + "무엇을 가리키는지 기억을 봐야 아는 말('아까 그거', '하던 거')이면 첫 고르기에서 기억을 찾고, 두 번째 고르기에서 그 물건의 game 질의를 쓴다."
  + ' 앞서 건넸는지 확인할 때는 {"q":"about","target":"p:호스트"} 대신 goal 질의 {"q":"goal","key":"g:give:CopperSword"}를 쓴다(물건은 [게임 물건 이름]의 괄호 안 영어 이름).';
export const WHEN_ALL = '- {"q": "when", "ago_min"';
// B2 (design 1-3): ONE static system for both turns and all members — the host's words and the situation — so one
// cache serves all. The query lines name what B1a/B1b linked into the graph (memgraph 'current memory' rows of near /
// about / find, the plan decisions of goal, follow's names) and the B4 heard lines (about p:<speaker> / find).
// Per-member name, game summary, and known item names are appended in the turn via turnViewParts().
const QUERY_SYS_ALL = () => `너는 Core Keeper 게임 속 AI 캐릭터다. 다음 행동을 정하기 전에, 보고 밖에 저장된 이 캐릭터의 기억에서 무엇을 찾아볼지 정한다. 지금은 찾을 것만 정한다. 대답이나 행동은 다음 차례에 검색 결과와 게임 보고를 함께 받아서 한다.
차례는 두 가지다.
- 차례 끝 줄이 "<이름>(호스트): 말"이면 호스트가 방금 너에게 한 말을 받은 것이다. 이 말에 대답하거나 따르기 전에 찾을 것을 정한다.
- 차례에 [지금 상황]이 있고 끝 줄이 "계기: …"이면 호스트의 말 없이 다음 할 일을 정하는 차례다. 게임 보고에는 지금 상태와 짧은 최근분만 있고, 지난 기록(전에 해 본 목표와 막힌 까닭, 쓰러진 곳과 원인, 받은 부탁의 진행, 둔 곳·본 곳, 막혔던 길, 피할 곳)은 여기서 찾아야만 보인다. 지난 기록이 다음 할 일을 바꿀 수 있으면 찾는다.
차례에 memory_index(목차), 캐릭터 이름, [본 게임 지식 요약], [게임 물건 이름] 목록이 붙는다. 이 캐릭터가 이 월드에서 겪은 적·장소·동료의 요약이다. 적·장소·동료 칸은 상한 없이 모두 점수순으로 실린다. 목표 시도·물건·상자·광석처럼 목차에 칸이 없는 기록은 아래 질의로 찾는다.

답은 JSON 하나만 쓴다:
{"decision": "recall", "recall": [{"q": "about", "target": "o:3050"}], "why": "짧게"}
한 번에 질의 3개까지. 필요한 것은 한 번에 함께 묻는다. 검색은 이번 한 번뿐이다.
- {"q": "about", "target": "o:3050"} — about target: 목차의 키(o:3050, area:Larva, tile:-80,112, p:이름)나 이름 → 그 대상과 겪은 일. 결과 끝의 칸에 물건이면 그 물건이 든 상자 자리와 개수(안을 본 때의 내용), 광석·제작대면 기억한 자리와 마지막으로 본 때, 내 말·판단·문제 보고에 나온 것, 들은 말에 나온 것도 붙는다
- 플레이어(p:이름이나 캐릭터 이름)의 about은 그 사람과 겪은 일을 칸으로 나눠 보여 준다: 부탁받은 일(그 사람이 실제로 한 말 → 세운 목표 → 결과), 주고받은 것, 함께 한 일, 나눈 말, 함께 싸움(이어진 싸움은 묶음), 그리고 끝에 들은 말(그 사람이 다른 멤버에게나 모두에게 한 말, 호스트가 그 사람에게 한 말). 캐릭터 이름이나 멤버 id만 써도 된다
- {"q": "goal", "key": "g:gather:CopperOre"} — goal key: g:gather:CopperOre 꼴 → 그 목표를 해 본 시도들(전 기간)과 그 목표를 계획에 넣은 판단(시도가 없어도 나온다). before: n분 전보다 앞의 것만. 동사: gather·craft·smelt·store·take·give·drop·place·equip·unequip·hold·farm·cook·goto·home·maintain·explore·follow·recover_grave(뒤 셋은 물건 없음)
- {"q": "near", "place": "base", "radius": 32, "show": ["chest", "station"]} — near place: here·base·core·tile:x,y(타일 좌표)·area:이름, radius 양의 정수, show 볼 칸 → 그 둘레에서 show에 적은 칸만 나온다. 지금 기억 칸: chest(상자와 안을 본 때의 내용), station(제작대, 내가 놓은 것), ore(기억한 광석), find(본 희귀 자연 채집물 자리), water(가까운 물가), farm(밭), blocked(가 보고 막혔던 길), dead_end(막다른 길), avoid(피할 곳), visited(가 본 적이 있는지). 둘레의 사건 칸: down(쓰러짐), fight(싸움), goal(목표 결과), talk(그 자리에서 나눈 말·받은 지시), eat(먹음), area(지역 들어감), events(사건 전부), heard(그 자리에서 들은 말·채팅창 알림). 이번에 필요한 칸만 적는다. show를 빼면 모든 칸이 나온다(기지 둘레는 쌓인 사건만 1만 자가 넘는다)
- {"q": "when", "ago_min": [90, 30], "kind": "down"} — when ago_min: [90, 30] → 90분 전~30분 전 사건과 그 구간의 들은 말(kind로 거를 수 있음 — near의 사건 칸 이름과 같다. "kind": "heard"면 들은 말만, "notice"면 채팅창 알림만)
- {"q": "follow", "id": "e:12"} — follow id: e:번호·r:시도·h:들은 말·o:·area:·tile: (rel: down|fight|goal 등) → 그 기록에 이어진 것(판단이면 계획에 든 목표, 내 말이면 나온 물건, h:이면 그 한 줄의 말한 이·때·나온 것)
- {"q": "game", "op": "how", "target": "이름"} — game op: how(얻는 법)·uses(쓰임·효과·세트·업그레이드)·station(제작대 목록)·find(이름, 장착 칸·효과 낱말·세트: '반지', '근접 무기', '반지 치명', '세트'), target → 이 캐릭터가 본 범위의 게임 지식. target은 쉼표로 여럿
  ${GAME_ADD} ${PROMPT2}
- {"q": "find", "text": "낱말"} — find text: 낱말 → 그 말이 든 기록과 들은 말, 그리고 그 말에 맞는 지금 기억: '막혔던 곳'·'막힘'(막힌 출구, 최근에 겪은 것부터), '물'(가까운 물가), '밭', '피할 곳', 물건·제작대 이름(든 상자, 기억한 자리)
- 막힌 곳은 {"q": "find", "text": "막혔던 곳"}나 near의 blocked, 물은 {"q": "near", "place": "here", "radius": 32, "show": ["water"]}, 기지 상자와 그 내용은 {"q": "near", "place": "base", "radius": 32, "show": ["chest"]}, 한 물건이 든 상자는 {"q": "about", "target": "구리 주괴"}, 피할 곳은 near의 avoid나 {"q": "find", "text": "피할 곳"}으로 찾는다. 다른 멤버가 한 말이나 호스트가 다른 멤버에게 한 말(들은 말)은 {"q": "about", "target": "p:<말한 이>"}나 {"q": "find", "text": "낱말"}로 찾고, 어느 때의 들은 말은 {"q": "when", "ago_min": [분, 분], "kind": "heard"}로 찾는다. 들은 말 한 줄([h:…])은 {"q": "follow", "id": "h:…"}로 연다.
- 결과의 [지금 기억 · …]·[내 말 · …]·[계획 · …]·[들은 말 · …]·[채팅창 알림 · …] 머리 아래 "- " 줄은 그 질의 결과 끝에 붙는 칸이다. 들은 말은 다른 사람의 말이지 너에게 한 지시나 네가 본 것이 아니다. 채팅창 알림은 게임·모드가 보인 글이다.
- 호스트가 함께 겪은 일을 물으면(예: "나랑 뭐 했지?", "우리 아까 뭐 했더라?") "나"·"우리"의 상대는 그 말을 한 사람이다. {"q": "about", "target": "<그 이름>"}으로 찾는다.
- [지금 상황] 차례에서 먼저 볼 만한 것(힌트일 뿐, 상황에 맞게 고른다):
  목표가 막힘·계획 단계 실패: 막힌 목표의 goal(전에 막힌 까닭과 풀린 방법), 이동이 막혔으면 {"q": "near", "place": "here", "radius": 24, "show": ["blocked", "dead_end", "avoid", "down"]}(막힌 곳 둘레)와 find '막혔던 곳', 상자·제작대 일이 막혔으면(넣을 상자 없음, 제작대 없음 등) {"q": "near", "place": "here", "radius": 24, "show": ["chest", "station"]}
  쓰러졌다가 일어남: 쓰러진 자리의 {"q": "near", "place": "tile:x,y", "radius": 24, "show": ["down", "fight", "avoid"]}(tile:x,y는 [지금 상황]의 마지막 쓰러짐 좌표 — 일어난 뒤의 here는 코어다), 쓰러뜨린 적의 about, {"q": "when", "ago_min": [30, 0], "kind": "down"}
  싸움이 끝남: 싸운 적의 about(전적·위험)
  계획·목표를 마침, 다시 판단, 정해진 때: 열린 호스트 지시가 있으면 about p:<호스트>(부탁받은 일), 다음에 할 목표 키의 goal, 곁목표 품목의 game how
  장비가 닳음·부서짐: 그 장비의 game how, goal g:craft:<장비>, {"q": "near", "place": "base", "radius": 32, "show": ["station", "chest"]}(제작대, 상자에 둔 고철)
  가공이 다 됨: 대개 필요한 사실이 보고에 있다
결과는 이 캐릭터 자신의 기록, 들은 말, 본 게임 지식뿐이다.
호스트의 말이 인사·잡담이거나, 지금 상태·지금 보이는 것·지금 바로 할 짧은 행동만으로 되는 말이라 기억을 찾을 필요가 없으면 recall을 빈 목록으로 둔다: {"decision": "recall", "recall": [], "why": "짧게"}
[지금 상황] 차례에서는 하던 계획을 그대로 이어 가면 되고 필요한 사실이 [지금 상황]에 다 있을 때만 recall을 빈 목록으로 둔다.`;
export function querySystemAll(_name = '', { time = false } = {}) {
  return time ? withTimeHelp(QUERY_SYS_ALL(), WHEN_ALL) : QUERY_SYS_ALL();
}
function turnViewParts(name, { game = '', names = '' } = {}) {
  return (name ? `\n\n캐릭터: ${name}` : '') + (game ? `\n\n[본 게임 지식 요약]\n${game}` : '') + (names ? `\n\n[게임 물건 이름] 이 캐릭터가 본 범위(이 밖의 것은 아직 모름)\n${names}` : '');
}
// Builds the situation turn: shared static system prompt; per-call turn carries memory index, character name,
// game view, [지금 상황], recent chat, and trigger.
function situationParts(ctx, name, report, { chat = [], side = null, vitalsFacts = null, goalFacts = null, eventsFacts = null } = {}) {
  const { mem, game } = splitIndex(memoryIndex(ctx));
  const system = querySystemAll('', { ...(ctx.memTime === true ? { time: true } : {}) });
  const turn = mem + turnViewParts(name, { game, names: nameList(ctx) }) + `\n\n[지금 상황]\n${situationState(report, { vitalsFacts, goalFacts, eventsFacts, side })}` + (chat.length ? `\n\n[바로 앞 대화] 오래된 것부터\n${chat.join('\n')}` : '') + `\n\n계기: ${triggerKo(report?.wake?.trigger)}. 다음 할 일을 정하기 전에 무엇을 찾아볼지 정한다.`;
  return { system, turn };
}
// the memory index split at its game-knowledge section (it depends only on the view): { mem, game }. This leans on
// memgraph memoryIndex pushing '게임 지식' as its LAST section (every row starts with a space, so no row equals the
// head); front.test.mjs checks the split.
const GAME_SEC = '\n게임 지식\n';
export function splitIndex(text) {
  const i = text.lastIndexOf(GAME_SEC);
  return i < 0 ? { mem: text, game: '' } : { mem: text.slice(0, i), game: text.slice(i + GAME_SEC.length) };
}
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
    out.push(`${k} ${kg.nameOf(g, k)}${n.en ? ` / ${n.en}` : ''}${view.stations?.has(k) ? ' (제작대)' : ''}`);
  }
  return out.join('\n');
}
// Both stores yield ended attempts in record order. Keep only the newest distinct keys that can be queried together.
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
    if (recent.length > MEM_MAX) recent.pop();
  }
  if (!recent.length || (recent.length === 1 && recent[0] === 'g:farm'))
    return '[농사 위치] 지난 수확지는 {"q":"goal","key":"g:farm"}으로 먼저 확인한다. 성공한 칸은 농사 실행 기록에 있다.';
  return '[농사 위치] 수확과 그 뒤의 심기가 서로 다른 실행일 수 있다. 최근 농사 목표를 각각 {"q":"goal","key":"목표 키"}로 확인한다. ' + recent.join(', ');
}
// Shared static system prompt across all members and turns; per-member name, game summary, and known names sit in turn.
function queryParts(ctx, name, utt, { chat = [], replant = false } = {}) {
  const host = ctx.store.meta().hostName || '호스트';
  const { mem, game } = splitIndex(memoryIndex(ctx));
  const system = querySystemAll('', { ...(ctx.memTime === true ? { time: true } : {}) });
  const hint = replant ? '\n\n' + replantHint(ctx) : '';
  const turn = mem + turnViewParts(name, { game, names: nameList(ctx) }) + (chat.length ? `\n\n[바로 앞 대화] 오래된 것부터\n${chat.join('\n')}` : '') + hint + `\n\n${host}(호스트): ${utt}`;
  return { system, turn };
}
// Standalone callers also pass index-only replay contexts.
const replaySituationParts = (ctx, ...args) => situationParts(withMemoryStore(ctx), ...args);
const replayQueryParts = (ctx, ...args) => queryParts(withMemoryStore(ctx), ...args);
export { replaySituationParts as situationParts, replayQueryParts as queryParts };
export function queryTurn(ctx, utt, opt = {}) { return replayQueryParts(ctx, '', utt, opt).turn; }
export const sysHash = (s) => crypto.createHash('sha1').update(s).digest('hex').slice(0, 8);
export { firstJson } from './recall-loop.mjs';
// C: every top-level JSON object in the text, in order (```json fences dropped; text between them skipped)
export function allJson(text) {
  const t = String(text || '').replace(/```(?:json)?/g, '');
  const out = [];
  let i = t.indexOf('{');
  while (i >= 0) {
    let depth = 0, inStr = false, esc = false, end = -1;
    for (let k = i; k < t.length; k++) {
      const c = t[k];
      if (inStr) { if (esc) esc = false; else if (c === '\\') esc = true; else if (c === '"') inStr = false; continue; }
      if (c === '"') inStr = true;
      else if (c === '{') depth++;
      else if (c === '}' && --depth === 0) { end = k; break; }
    }
    if (end < 0) break;
    try { const o = JSON.parse(t.slice(i, end + 1)); if (o && typeof o === 'object' && !Array.isArray(o)) out.push(o); } catch { /* not JSON: go on after it */ }
    i = t.indexOf('{', end + 1);
  }
  return out;
}
const isQuery = (q) => q && typeof q === 'object' && !Array.isArray(q) && typeof q.q === 'string';
// review 1 F1: only the fields that hold queries — recall, the game lists (game, knowledge, game_queries: an item with
// op and no q is a game query) and, only when no object of the answer has recall, the memory lists (memory, mem,
// queries) and an object that is itself a query. Any other list ("rejected", "considered", …) and an example inside
// the prose after an answer with recall are not queries.
const GAME_KEY = /^(game|knowledge|game_?quer(?:y|ies))$/i, MEM_KEY = /^(memory|mem|memory_?quer(?:y|ies)|queries)$/i;
function queriesOf(o, withRecall) {
  if (!withRecall) { if (isQuery(o)) return { found: true, list: [o] }; }
  else if (!Array.isArray(o.recall)) return { found: false, list: [] };
  let found = false; const list = [];
  for (const [k, v] of Object.entries(o)) {
    if (!Array.isArray(v)) continue;
    const game = GAME_KEY.test(k);
    if (k !== 'recall' && !game && (withRecall || !MEM_KEY.test(k))) continue;
    const qs = v.map((q) => isQuery(q) ? q : game && q && typeof q === 'object' && !Array.isArray(q) && typeof q.op === 'string' ? { q: 'game', ...q } : null).filter(Boolean);
    if (k === 'recall') { found = true; list.unshift(...qs); } else if (qs.length) { found = true; list.push(...qs); }
  }
  return { found, list };
}
// {"recall":[...]} (or several objects, or lists under other fields) → memory queries (first MEM_MAX) and game queries
// (first K_MAX), repeats dropped; null when no object has recall or a query list. answer: one object or a list of them
export function splitQueries(answer) {
  const objs = (Array.isArray(answer) ? answer : [answer]).filter((o) => o && typeof o === 'object' && !Array.isArray(o));
  let found = false; const seen = new Set(), list = [];
  const withRecall = objs.some((o) => Array.isArray(o.recall));
  for (const o of objs) {
    const r = queriesOf(o, withRecall); found ||= r.found;
    for (const q of r.list) { const k = JSON.stringify(q); if (!seen.has(k)) { seen.add(k); list.push(q); } }
  }
  if (!found) return null;
  return { mq: list.filter((q) => q.q !== 'game').slice(0, MEM_MAX), kq: list.filter((q) => q.q === 'game').slice(0, K_MAX), all: list.length };
}

// a counting gate: at most `max` at once; acquire(ms) gives up after ms (resolves false). max: a number, or (B2) a
// function read at every acquire and release (QUERY_GEN.MAX_ALL while memFrontAll is on)
export function slots(max) {
  let used = 0; const wait = [];
  const cap = typeof max === 'function' ? max : () => max;
  return {
    get used() { return used; },
    acquire(ms) {
      if (used < cap()) { used++; return Promise.resolve(true); }
      return new Promise((resolve) => {
        const w = { resolve, timer: setTimeout(() => { const i = wait.indexOf(w); if (i >= 0) wait.splice(i, 1); resolve(false); }, Math.max(0, ms)) };
        wait.push(w);
      });
    },
    release() { const w = used <= cap() ? wait.shift() : null; if (w) { clearTimeout(w.timer); w.resolve(true); } else used = Math.max(0, used - 1); },
  };
}

// ---------------------------------------------------------------- 3. the block for the turn
// parts of a runQueries text: the head line(s) before "(1) {", then one part per query
export function splitParts(text) {
  const idx = []; const re = /^\(\d+\) \{/gm; let m;
  while ((m = re.exec(text))) idx.push(m.index);
  if (!idx.length) return { head: text, parts: [] };
  return { head: text.slice(0, idx[0]).replace(/\n+$/, ''), parts: idx.map((s, i) => text.slice(s, i + 1 < idx.length ? idx[i + 1] : undefined).replace(/\n+$/, '')) };
}
const markText = (dropped, recallOk, tail) => `  …(줄임: ${tail ? '앞쪽(오래된) ' : ''}${dropped}자 생략${recallOk ? ', 더 보려면 recall로 이 질의를 다시' : ''})`;
// B2 count cap (user 11-15 "최근 정보는 일정 숫자까지만 상한을 둬서 주입하자"): while memFrontAll is on, a query part keeps
// at most COUNT_N[kind] entries per section instead of the character cut. An entry is a "[e:…]" or "- …" line with its
// indented continuation lines ("  · 싸움 3번…" under a goal attempt); a section is a run of entries between other lines
// (a "[부탁받은 일 8]" head, a summary line). memgraph's order is kept: about / near / find / goal / follow list the
// newest (near: the downs first) on top → the first N; when lists in time order → the last N. The dropped ones become
// one line "(그 밖 K개 …)". Not counted (memgraph caps them already, so no double cap): the '[지금 기억 …]' section of
// find and about, a section whose head says "최근 n개" (B1b: own words 5, plan decisions 3), memgraph's own overflow
// lines ("- 외 91곳", "- (그 밖 6개 …)"), and game parts. The defaults come from the 11-15 real results (impl-B2.md).
// aboutdup (2026-11-18): about's attempt line "[r:…] …" (an attempt aimed at the thing whose end event is not among the
// event lines) is an entry too, counted with the event lines above it. It was read as a section head before, so none was
// counted (11-15 about o:1001: 65 passed whole). No other query starts a line with "[r:" (goal's are "- …").
export const COUNT_N = { about: 20, near: 100, when: 100, find: 30, goal: 10, follow: 10 };
// 기억 SQLite B12 U2-a (design-v3 3.5; v1 11.5): while memTime is on, a counted about / find section over its COUNT_N keeps
// its top `top` entries (score order) and then spreads the rest of its room over `bins` equal slices of the real-time range
// of the others (each slice's best first, round by round), entries without a time only with room left; kept in their own
// order, and the "(그 밖 K개는 줄임 …)" line says the range of what was left out ("빠진 때 11/14 20:05~3시간 전", "시각 모름
// M개"). The times are the lines' own (memrender tagUnix — the head of an event line, the end of an attempt line — by the decision's now). The B1 sections are not counted
// (as before), so only the event / attempt lines ([e: / [r:) are spread. cutPart stays the safety net. config memTimeCut
// {top, bins}; memTime off: never used, the first-N rule as before.
export const MEM_TIME_CUT = { top: 3, bins: 4 };
const SPAN_SHOW = 4;
export function spreadKeep(run, m, { top = MEM_TIME_CUT.top, bins = MEM_TIME_CUT.bins, now = Date.now() } = {}) {
  const tOf = run.map((e) => tagUnix(e[0], now)), sel = new Set();
  for (let i = 0; i < Math.min(top, m, run.length); i++) sel.add(i);
  const rest = run.map((_, i) => i).filter((i) => !sel.has(i)), timed = rest.filter((i) => tOf[i] != null);
  if (timed.length && sel.size < m) {
    let lo = Infinity, hi = -Infinity;
    for (const i of timed) { if (tOf[i] < lo) lo = tOf[i]; if (tOf[i] > hi) hi = tOf[i]; }
    const B = Array.from({ length: bins }, () => []), w = (hi - lo) / bins;
    for (const i of timed) B[w > 0 ? Math.min(bins - 1, Math.floor((tOf[i] - lo) / w)) : 0].push(i);
    for (let r = 0; sel.size < m; r++) { let any = false; for (const b of B) { if (sel.size >= m) break; if (r < b.length) { sel.add(b[r]); any = true; } } if (!any) break; }
  }
  for (const i of rest) { if (sel.size >= m) break; if (tOf[i] == null) sel.add(i); }
  const gone = run.map((_, i) => i).filter((i) => !sel.has(i)), gt = gone.map((i) => tOf[i]).filter((t) => t != null), unk = gone.length - gt.length;
  // the left-out times as spans that hold no kept line (review-7 사2): sorted by time, a kept line between two left-out ones
  // starts a new span; at most SPAN_SHOW spans named, the rest counted
  const kt = [...sel].map((i) => tOf[i]).filter((t) => t != null), gs = [...gt].sort((x, y) => x - y), spans = [];
  for (const t of gs) { const s = spans.at(-1); if (s && !kt.some((k) => k > s.b && k < t)) s.b = t; else spans.push({ a: t, b: t }); }
  const one = (s) => `${clockRel(s.a, now)}${s.b > s.a && clockRel(s.b, now) !== clockRel(s.a, now) ? `~${clockRel(s.b, now)}` : ''}`;   // 기억고침묶음 1: the lines' own form
  const range = spans.length ? `빠진 때 ${spans.slice(0, SPAN_SHOW).map(one).join(', ')}${spans.length > SPAN_SHOW ? ` 외 ${spans.length - SPAN_SHOW}구간` : ''}` : '';
  const note = range || unk ? ` — ${[range, unk ? `시각 모름 ${unk}개` : ''].filter(Boolean).join(', ')}` : '';
  return { kept: run.filter((_, i) => sel.has(i)), k: gone.length, note };
}
const ENTRY_RE = /^(\[e:\d+\]|\[r:[^\]\s]+\] |- )/, OWN_OVER_RE = /^- (외 |\(그 밖)/, CONT_RE = /^\s+\S/;
// memall (review-B2 중-2): one entry over ENTRY_MAX chars (an "부탁받은 일" row of a long-open host order: its state chain
// and every goal set under it, up to 4.9k) keeps its start and its end (the row ends with its event ids "· 사건 e:…"), the
// middle cut with the ids it held (e:, r:, g:) named so it can be followed. Counted entries only (the B1 / B4 sections are
// memgraph's, capped there). MEM_FRONT_ENTRY_MAX / memFrontEntryMax; 0 / off: none.
export const ENTRY_MAX = 1500;
const ENTRY_BOUNDARY = /[\s,;→·]/;
const ENTRY_HEAD = 900, ENTRY_TAIL = 300, ID_RE = /\b(?:e:\d+|r:[\w.:-]+|g:[\w:.-]+)/g;
export function capEntry(e, max = ENTRY_MAX, recallOk = true) {
  const t = e.join('\n');
  if (!Number.isFinite(max) || t.length <= max) return { e, cut: 0 };
  // review-merge 하-2: cut at a token boundary (a space, "," ";" "→" "·"), never inside an id (e:12345 → e:12 would
  // name another event): the head ends before its last boundary, the tail starts after its first one
  const h0 = Math.min(ENTRY_HEAD, Math.floor(max * 0.6)), t0 = t.length - Math.min(ENTRY_TAIL, Math.floor(max * 0.2));
  const BND = ENTRY_BOUNDARY;
  let head = h0; while (head > h0 - 120 && head > 0 && !BND.test(t[head - 1])) head--; if (!BND.test(t[head - 1] || ' ')) head = h0;
  let tl = t0; while (tl < t0 + 120 && tl < t.length && !BND.test(t[tl - 1])) tl++; if (!BND.test(t[tl - 1] || ' ')) tl = t0;
  const tail = t.length - tl;
  const mid = t.slice(head, t.length - tail), ids = [...new Set(mid.match(ID_RE) || [])];
  const named = ids.length ? `, 그 안의 ${ids.slice(0, 12).join(',')}${ids.length > 12 ? ` 외 ${ids.length - 12}개` : ''}` : '';
  return { e: (t.slice(0, head) + ` …(이 항목 ${mid.length}자 줄임${named}${recallOk ? ' — follow나 recall로 봄' : ''})… ` + t.slice(t.length - tail)).split('\n'), cut: mid.length };
}
// find (review-B2 하-1): its event lines are what it saw (관찰), then what it said (전에 한 말) — two parts of one run, each
// ranked by score; counted apart so a wide word keeps both: its own words at least floor(n/3) when there are that many
const FIND_HEAD_RE = /^'.*': 관찰 (\d+), 전에 한 말 (\d+)$/;
function linesToRefSpans(lines, lineRefs, limitLen) {
  if (!lineRefs || !lineRefs.size) return [];
  const spans = [];
  let offset = 0;
  for (let i = 0; i < lines.length; i++) {
    const end = offset + lines[i].length;
    const ids = lineRefs.get(i);
    if (ids?.length && end <= limitLen) spans.push({ start: offset, end, ids });
    offset = end + 1;
  }
  return spans;
}

// time (B12 U2-a): {top, bins, now} while memTime is on — about / find spread their kept entries over time (spreadKeep);
// null (memTime off, every other caller): the first m, byte for byte as before
export function capEntries(part, kind, n, recallOk = true, entryMax = ENTRY_MAX, time = null, lineRefs = null) {
  if (!Number.isFinite(n) || n < 0 || kind === 'game') return { text: part, dropped: 0, sections: 0, ...(lineRefs ? { lineRefs } : {}) };
  const lines = part.split('\n'), out = [];
  const outRefs = lineRefs ? new Map() : null;
  const entryRefs = lineRefs ? new Map() : null;
  const pushLine = (l, ids) => {
    if (outRefs && ids?.length) outRefs.set(out.length, ids);
    out.push(l);
  };
  const pushEntry = (e) => {
    const er = entryRefs?.get(e);
    for (let k = 0; k < e.length; k++) pushLine(e[k], er?.[k]);
  };
  let dropped = 0, sections = 0, exempt = false, i = 0, findObs = null, cutChars = 0;
  const more = recallOk ? ' — 더 보려면 recall로 이 질의를 다시' : '';
  const spread = !!time && (kind === 'about' || kind === 'find');
  const keep = (run, m, last = false) => {   // the first m entries (last: and the run's last one, goal's first attempt)
    if (run.length <= m) { for (const e of run) pushEntry(e); return; }
    // (review-merge 하-1: last kept at m + 1 too — the first attempt is the run's last, one more than the cap)
    if (last && run.length === m + 1) { for (const e of run) pushEntry(e); return; }
    // review-7 중3: the event / attempt lines only ([e: · [r:, as design-v3 3.5) — p: about's "- " rows keep the first m
    if (spread && /^\[(e|r):/.test(run[0]?.[0] || '')) { const s = spreadKeep(run, m, time); sections++; dropped += s.k; for (const e of s.kept) pushEntry(e); out.push(`(그 밖 ${s.k}개는 줄임${s.note}${more})`); return; }
    const k = run.length - m - (last ? 1 : 0);
    sections++; dropped += k;
    for (const e of run.slice(0, m)) pushEntry(e);
    out.push(`(그 밖 ${k}개는 줄임${more})`);
    if (last) pushEntry(run[run.length - 1]);
  };
  while (i < lines.length) {
    const l = lines[i];
    if (kind === 'find' && findObs == null) { const m = FIND_HEAD_RE.exec(l); if (m) findObs = +m[1]; }
    if (!ENTRY_RE.test(l) || OWN_OVER_RE.test(l)) {
      // a section head. memall: a B1 / B4 section (memgraph B1_HEAD: 지금 기억 · 내 말 · 계획 · 들은 말 · 채팅창 알림) is its own
      // section and never counted here — memgraph caps each one already (its header says what it left out), and the plan
      // goals of one decision (follow e:, up to 14) are one list (review-B1 반영 확인 3)
      if (/^\[(?!e:)/.test(l)) exempt = B1_HEAD.test(l) || /^\[지금 기억/.test(l) || /최근 \d+개/.test(l);
      pushLine(l, lineRefs?.get(i)); i++; continue;
    }
    if (l.startsWith('[e:') || l.startsWith('[r:')) exempt = false;   // event (and attempt) lines after a '[지금 기억]' block (find) are counted again
    const run = [];   // one section: its entries, each with its continuation lines
    while (i < lines.length && ENTRY_RE.test(lines[i]) && !OWN_OVER_RE.test(lines[i])) {
      const e = [lines[i]], eRefs = entryRefs ? [lineRefs.get(i) || null] : null;
      i++;
      while (i < lines.length && CONT_RE.test(lines[i]) && !ENTRY_RE.test(lines[i])) {
        e.push(lines[i]);
        if (eRefs) eRefs.push(lineRefs.get(i) || null);
        i++;
      }
      if (entryRefs) entryRefs.set(e, eRefs);
      run.push(e);
    }
    if (exempt) { for (const e of run) pushEntry(e); continue; }
    for (let j = 0; j < run.length; j++) {
      const orig = run[j];
      const c = capEntry(orig, entryMax, recallOk);
      run[j] = c.e;
      cutChars += c.cut;
      if (entryRefs && c.cut === 0 && entryRefs.has(orig)) entryRefs.set(c.e, entryRefs.get(orig));
    }
    if (kind === 'find' && findObs != null && run[0]?.[0].startsWith('[e:')) {
      // the first event run of find: 관찰 (the first findObs entries), then 전에 한 말
      const obs = run.slice(0, findObs), said = run.slice(findObs), sKeep = Math.min(said.length, Math.max(Math.floor(n / 3), n - obs.length));
      keep(obs, n - sKeep); keep(said, sKeep); findObs = -1; continue;
    }
    if (run.length <= n) { for (const e of run) pushEntry(e); continue; }
    if (kind === 'when') { const k = run.length - n; sections++; dropped += k; out.push(`(앞쪽 그 밖 ${k}개는 줄임${more})`); for (const e of run.slice(-n)) pushEntry(e); }
    else keep(run, n, kind === 'goal');   // goal (review-B2 하-3): the first attempt (the run's last, with its inside) stays
  }
  return { text: out.join('\n'), dropped, sections, entry_cut: cutChars, ...(outRefs ? { lineRefs: outRefs } : {}) };
}
// one part cut to at most `share` chars. when (oldest first): the query line and its summary line, then the newest
// lines that fit; the others (about, find, …): the first lines that fit. The mark is always inside the share.
export function cutPart(p, share, kind, recallOk = true, lineRefs = null) {
  if (p.length <= share) {
    return { text: p, dropped: 0, ...(lineRefs ? { refSpans: linesToRefSpans(p.split('\n'), lineRefs, p.length) } : {}) };
  }
  const lines = p.split('\n');
  const tail = kind === 'when';
  const headN = tail ? Math.min(2, lines.length) : 0;
  const keepHead = lines.slice(0, headN), rest = lines.slice(headN);
  const keepHeadIdx = Array.from({ length: headN }, (_, idx) => idx);
  const budget = share - MARK_RESERVE;
  let len = keepHead.reduce((a, l) => a + l.length + 1, 0);
  const kept = [], keptIdx = [];
  if (tail) { for (let i = rest.length - 1; i >= 0; i--) { if (len + rest[i].length + 1 > budget) break; kept.unshift(rest[i]); keptIdx.unshift(headN + i); len += rest[i].length + 1; } }
  else { for (let i = 0; i < rest.length; i++) { const l = rest[i]; if (len + l.length + 1 > budget) break; kept.push(l); keptIdx.push(headN + i); len += l.length + 1; } }
  const dropped = Math.max(0, p.length - len);
  const mark = markText(dropped, recallOk, tail);
  const outLines = tail ? [...keepHead, mark, ...kept] : [...keepHead, ...kept, mark];
  const outIdx = tail ? [...keepHeadIdx, -1, ...keptIdx] : [...keepHeadIdx, ...keptIdx, -1];
  let text = outLines.join('\n');
  if (text.length > share) text = text.slice(0, Math.max(0, share));   // only when even the kept head is over the share
  let refSpans;
  if (lineRefs) {
    const outRefs = new Map();
    for (let k = 0; k < outIdx.length; k++) {
      const orig = outIdx[k];
      if (orig >= 0 && lineRefs.has(orig)) outRefs.set(k, lineRefs.get(orig));
    }
    refSpans = linesToRefSpans(outLines, outRefs, text.length);
  }
  return { text, dropped, ...(refSpans ? { refSpans } : {}) };
}
// every part gets an even share of what is left (small parts first, whole); the result is at most `max` chars
export function capParts(head, parts, max = INJECT_MAX, kinds = [], recallOk = true, partRefs = null) {
  const total = head.length + parts.reduce((a, p) => a + p.length + 1, 0);
  if (total <= max) {
    const text = [head, ...parts].join('\n');
    if (!partRefs) return { text, cut: 0 };
    const refSpans = [];
    let offset = head.length + 1;
    for (let i = 0; i < parts.length; i++) {
      for (const sp of linesToRefSpans(parts[i].split('\n'), partRefs[i], parts[i].length)) {
        refSpans.push({ start: offset + sp.start, end: offset + sp.end, ids: sp.ids });
      }
      offset += parts[i].length + 1;
    }
    return { text, cut: 0, refSpans };
  }
  const h = head.length > max ? head.slice(0, max) : head;
  let room = Math.max(0, max - h.length), cut = 0;
  const sorted = parts.map((p, i) => ({ p, i })).sort((a, b) => a.p.length - b.p.length);
  const out = new Array(parts.length);
  const outSpans = partRefs ? new Array(parts.length) : null;
  sorted.forEach(({ p, i }, k) => {
    const share = Math.floor(room / (sorted.length - k)) - 1;   // -1: the line break before it
    if (share <= 0) { out[i] = ''; if (outSpans) outSpans[i] = []; cut += p.length; return; }
    const c = cutPart(p, share, kinds[i], recallOk, partRefs?.[i] || null);
    out[i] = c.text; if (outSpans) outSpans[i] = c.refSpans || []; cut += c.dropped; room -= c.text.length + 1;
  });
  const keptParts = [];
  const refSpans = partRefs ? [] : null;
  let offset = h.length;
  for (let i = 0; i < out.length; i++) {
    if (out[i] === '') continue;
    const partOffset = offset + 1;
    keptParts.push(out[i]);
    if (refSpans) {
      for (const sp of outSpans[i] || []) {
        if (partOffset + sp.end <= max) refSpans.push({ start: partOffset + sp.start, end: partOffset + sp.end, ids: sp.ids });
      }
    }
    offset = partOffset + out[i].length;
  }
  const text = [h, ...keptParts].join('\n');
  return { text: text.length > max ? text.slice(0, max) : text, cut, ...(refSpans ? { refSpans } : {}) };
}
// If new progress displaced a failure, preserve the original entries. Only whole additions that
// fit in the remaining room survive. The ordinary caps still decide which rows can be shown.
function withProgressBudget(row, space) {
  let text = '', from = 0;
  const spans = [];
  for (const [a, b] of row.spans) {
    text += row.text.slice(from, a);
    if (b - a <= space) {
      spans.push([text.length, text.length + b - a]);
      text += row.text.slice(a, b);
      space -= b - a;
    }
    from = b;
  }
  text += row.text.slice(from);
  return { text, spans };
}
function reserveFailureRows(row, fit, room, capped, store) {
  const shown = new Set(capped.text.split('\n'));
  const lostFailure = row.text.split('\n').some(line => {
    const id = /^\[e:(\d+)\] /.exec(line);
    if (!id || shown.has(line)) return false;
    const event = store.row(+id[1]);
    return event?.kind === 'act' && event.res === 'fail';
  });
  if (!lostFailure) return null;
  let kept = withProgressBudget(row, 0), result = fit(kept.text);
  const ids = text => new Set(text.match(/^\[e:\d+\] /gm));
  const required = [...ids(result.capped.text)];
  const keepsRows = text => { const present = ids(text); return required.every(id => present.has(id)); };
  if (keepsRows(capped.text)) return null;
  const extra = withProgressBudget(row, room - result.capped.text.length);
  if (extra.spans.length) {
    const candidate = fit(extra.text);
    if (keepsRows(candidate.capped.text)) { kept = extra; result = candidate; }
  }
  result.capped.cut += row.text.length - kept.text.length;
  Object.assign(row, kept);
  return result;
}

// B2 opt: situation (the trigger in Korean: the block is about the next decision, not the host's words), fallback (the
// code's default queries when query generation fails). Without opt: the bytes of before.
export function blockOf(queries, text, recallOk = true, { situation = '', fallback = false, code = false } = {}) {
  let qs = queries.map((q) => JSON.stringify(q)).join(' ');
  if (qs.length > QUERY_HEAD_MAX) qs = qs.slice(0, QUERY_HEAD_MAX - 1) + '…';
  const more = recallOk ? ' 모자라면 recall로 더 찾는다.' : '';
  if (!situation && !fallback && !code) return `[미리 찾은 기억·게임 지식] 호스트의 방금 말에 맞춰 코드가 먼저 찾아 둔 것이다(질의: ${qs}). 이 말과 관계없으면 쓰지 않는다.${more}\n${text}`;
  const what = situation ? `지금 상황(계기: ${situation})` : '호스트의 방금 말';
  const how = code ? `코드가 계기에 따라 정한 기본 검색이다(질의: ${qs})` : fallback ? `코드가 고른 기본 검색이다(질의 고르기가 실패해 계기에 따라 정한 질의: ${qs})` : `코드가 먼저 찾아 둔 것이다(질의: ${qs})`;
  return `[미리 찾은 기억·게임 지식] ${what}에 맞춰 ${how}. ${situation ? '다음 할 일과' : '이 말과'} 관계없으면 쓰지 않는다.${more}\n${text}`;
}

// ---------------------------------------------------------------- the front, one per bridge
// readKey: read CELERIS_API_KEY now (and take it out of process.env) — off in tests that pass their own gate
// members: { id: { name } } (bridge MEMBERS) for E's mention rule. gate (tests): one Decisions call,
// ({ input, questions }, { signal }) → { ok, pPast, pGame, ps, ms, err }; the front makes N of them
export function createFront({ cfg = {}, logsDir, env = process.env, gate = null, call = null, now = Date.now, readKey = !gate, members = DEFAULT_MEMBERS }) {
  const mark = (f) => !!logsDir && fs.existsSync(path.join(logsDir, f));
  // B2: every upper-LLM call (MEM_FRONT_ALL=0 wins over config memFrontAll:true; the file turns it off without a restart)
  const allOn = () => env.MEM_FRONT_ALL !== '0' && (env.MEM_FRONT_ALL === '1' || cfg.memFrontAll === true) && !mark('mem-front-all.off');
  // For non-speech reports, memFrontAll uses the gate and query model and takes precedence over
  // memFrontCode, which selects queries locally.
  const codeOn = () => env.MEM_FRONT_CODE !== '0' && (env.MEM_FRONT_CODE === '1' || cfg.memFrontCode === true) && !mark('mem-front-code.off');
  const codeTriggers = (() => { const raw = env.MEM_FRONT_CODE_TRIGGERS !== undefined && env.MEM_FRONT_CODE_TRIGGERS !== '' ? env.MEM_FRONT_CODE_TRIGGERS : cfg.memFrontCodeTriggers; const l = Array.isArray(raw) ? raw : typeof raw === 'string' ? raw.split(/[,\s]+/) : null; return l ? l.map(String).filter(Boolean) : [...CODE_TRIGGERS]; })();
  const querySlots = slots(QUERY_GEN.MAX_ALL);
  const hasKey = readKey ? !!celerisKeyOf() : null;
  const gateFn = gate || celerisGate;
  const callQueryModel = call || (async () => ({ ok: false, text: '', ms: 0, err: '호출 없음' }));
  // MEM_FRONT=0 wins over config memFront:true; MEM_FRONT=1 or memFront:true turns it on
  const on = () => env.MEM_FRONT !== '0' && (env.MEM_FRONT === '1' || cfg.memFront === true) && !mark('mem-front.off');
  const chatOn = () => env.MEM_FRONT_CHAT !== '0' && cfg.memFrontChat !== false && !mark('mem-front-chat.off');
  // A·B·D settings, read once (env first, then config); a value out of range keeps the default
  const num = (e, c, def, okv) => { const raw = env[e] ?? cfg[c]; const v = Number(raw); return raw !== undefined && raw !== null && raw !== '' && Number.isFinite(v) && okv(v) ? v : def; };
  const gateN = Math.floor(num('MEM_FRONT_GATE_N', 'memFrontGateN', GATE.N, (v) => v >= 1 && v <= GATE.N_MAX));
  const T = { p: num('MEM_FRONT_PAST_T', 'memFrontPastT', GATE.PAST_T, (v) => v >= 0 && v <= 1), g: num('MEM_FRONT_GAME_T', 'memFrontGameT', GATE.GAME_T, (v) => v >= 0 && v <= 1) };
  // who the gate input names: 'id' (claude, gpt, …: the input of 4d1948e2 and the 11-12 sim), 'name' (the in-game name),
  // 'neutral' ('AI 캐릭터': the members then share one batch per host line)
  const gateWho = ['id', 'name', 'neutral'].includes(env.MEM_FRONT_GATE_WHO || cfg.memFrontGateWho) ? (env.MEM_FRONT_GATE_WHO || cfg.memFrontGateWho) : 'id';
  const gateChatN = Math.floor(num('MEM_FRONT_GATE_CHAT', 'memFrontGateChat', 0, (v) => v >= 0 && v <= 20));
  const reuseMs = num('MEM_FRONT_REUSE_SEC', 'memFrontReuseSec', REUSE_MS / 1000, (v) => v >= 0 && v <= 3600) * 1000;
  // B2 settings (read once; they act only while memFrontAll is on)
  const TS = { p: num('MEM_FRONT_SIT_PAST_T', 'memFrontSitPastT', SIT.PAST_T, (v) => v >= 0 && v <= 1), g: num('MEM_FRONT_SIT_GAME_T', 'memFrontSitGameT', SIT.GAME_T, (v) => v >= 0 && v <= 1) };
  const parallel = env.MEM_FRONT_PARALLEL !== undefined && env.MEM_FRONT_PARALLEL !== '' ? env.MEM_FRONT_PARALLEL === '1' : cfg.memFrontParallel === true;   // off by default (user 11-15)
  const fallbackOn = env.MEM_FRONT_FALLBACK !== undefined && env.MEM_FRONT_FALLBACK !== '' ? env.MEM_FRONT_FALLBACK !== '0' : cfg.memFrontFallback !== false;
  const sitReuseMs = num('MEM_FRONT_SIT_REUSE_SEC', 'memFrontSitReuseSec', SIT.REUSE_MS / 1000, (v) => v >= 0 && v <= 3600) * 1000;
  // MEM_FRONT_QUERY_SEC / memFrontQuerySec sets the query timeout (3..30 s).
  // Environment overrides config. Within each source prefer the current name over its legacy alias.
  const querySec = Number(env.MEM_FRONT_QUERY_SEC ?? env.MEM_FRONT_OPUS_SEC ?? cfg.memFrontQuerySec ?? cfg.memFrontOpusSec);
  const queryTimeoutMs = querySec >= 3 && querySec <= 30 ? querySec * 1000 : QUERY_GEN.TIMEOUT_MS;
  const queryLimitMs = () => queryTimeoutMs;
  const cacheWarmMs = num('MEM_FRONT_CACHE_WARM_SEC', 'memFrontCacheWarmSec', QUERY_GEN.CACHE_WARM_MS / 1000, (v) => v >= 0 && v <= 3600) * 1000;
  const warmAt = new Map();
  const warming = new Map();
  const isWarm = (sh) => {
    if (cacheWarmMs <= 0) return true;
    const t = warmAt.get(sh);
    return t !== undefined && (now() - t) < cacheWarmMs;
  };
  const waitPromise = (p, ms, sig) => {
    if (sig?.aborted) return Promise.resolve('aborted');
    if (ms <= 0) return Promise.resolve('timeout');
    return new Promise((resolve) => {
      let done = false;
      const finish = (v) => {
        if (done) return;
        done = true;
        clearTimeout(timer);
        sig?.removeEventListener('abort', onAbort);
        resolve(v);
      };
      const onAbort = () => finish('aborted');
      const timer = setTimeout(() => finish('timeout'), ms);
      sig?.addEventListener('abort', onAbort, { once: true });
      p.then(() => finish('done'), () => finish('done'));
    });
  };
  // Count cap per query kind (MEM_FRONT_N "about:8,near:30" / config memFrontN {about: 8, …}; off / -1: not counted);
  // character cap is only the safety net, logged when it cuts (MEM_FRONT_SAFE_MAX / memFrontSafeMax, default SAFE_MAX;
  // 0 / off: none; under 1000: default).
  const countN = (() => {
    const o = { ...COUNT_N }, raw = env.MEM_FRONT_N !== undefined && env.MEM_FRONT_N !== '' ? env.MEM_FRONT_N : cfg.memFrontN;
    const pairs = typeof raw === 'string' ? raw.split(/[,\s]+/).filter(Boolean).map((x) => x.split(':')) : raw && typeof raw === 'object' ? Object.entries(raw) : [];
    for (const [k, v] of pairs) { if (!k) continue; const t = String(v).trim().toLowerCase(); if (t === 'off' || t === '-1' || t === 'infinity') o[k] = Infinity; else { const n = Number(t); if (Number.isInteger(n) && n >= 0 && n <= 1000) o[k] = n; } }
    return o;
  })();
  const safeMax = (() => {
    const raw = env.MEM_FRONT_SAFE_MAX !== undefined && env.MEM_FRONT_SAFE_MAX !== '' ? env.MEM_FRONT_SAFE_MAX : cfg.memFrontSafeMax;
    if (raw === 0 || raw === false || /^(0|off|none|false)$/i.test(String(raw ?? '').trim())) return Infinity;
    const v = Number(raw); return Number.isFinite(v) && v >= 1000 ? Math.floor(v) : SAFE_MAX;
  })();
  // memall (review-B2 중-2): one counted entry over this many chars keeps its start, its end and the ids in between
  // (MEM_FRONT_ENTRY_MAX / memFrontEntryMax; 0 / off: none; under 300: the default)
  const entryMax = (() => {
    const raw = env.MEM_FRONT_ENTRY_MAX !== undefined && env.MEM_FRONT_ENTRY_MAX !== '' ? env.MEM_FRONT_ENTRY_MAX : cfg.memFrontEntryMax;
    if (raw === 0 || raw === false || /^(0|off|none|false)$/i.test(String(raw ?? '').trim())) return Infinity;
    const v = Number(raw); return Number.isFinite(v) && v >= 300 ? Math.floor(v) : ENTRY_MAX;
  })();
  // B12 U2-a: config memTimeCut {top: 0..50, bins: 1..20} (a value out of range keeps the default); acts while memTime is on
  const memTimeCut = (() => { const o = { ...MEM_TIME_CUT }, c = cfg.memTimeCut; if (c && typeof c === 'object') { if (Number.isInteger(c.top) && c.top >= 0 && c.top <= 50) o.top = c.top; if (Number.isInteger(c.bins) && c.bins >= 1 && c.bins <= 20) o.bins = c.bins; } return o; })();
  // memall (user decision 11-15): the member's latest decision in the host-speech gate input (decisionLine); off by default,
  // MEM_FRONT_GATE_DECISION=0 wins over the config; logs/mem-front-gate-decision.off turns it off without a restart
  const gateDecOn = () => env.MEM_FRONT_GATE_DECISION !== '0' && (env.MEM_FRONT_GATE_DECISION === '1' || cfg.memFrontGateDecision === true) && !mark('mem-front-gate-decision.off');
  const settings = { gate_n: gateN, past_t: T.p, game_t: T.g, gate_who: gateWho, gate_chat: gateChatN, reuse_s: reuseMs / 1000 };
  const allSettings = { sit_past_t: TS.p, sit_game_t: TS.g, parallel, fallback: fallbackOn, sit_reuse_s: sitReuseMs / 1000, query_gen_max: QUERY_GEN.MAX_ALL, query_gen_s: queryTimeoutMs / 1000, cache_warm_s: cacheWarmMs / 1000, count_n: Object.fromEntries(Object.entries(countN).map(([k, v]) => [k, v === Infinity ? 'off' : v])), safe_max: safeMax === Infinity ? 'off' : safeMax, entry_max: entryMax === Infinity ? 'off' : entryMax };
  const status = () => ({ key: hasKey, ...settings, ...(gateDecOn() ? { gate_decision: true } : {}), ...(allOn() ? { all: true } : {}), ...(codeOn() ? { code: true, code_triggers: codeTriggers } : {}), ...allSettings });
  const logFile = logsDir ? path.join(logsDir, 'front.jsonl') : null;
  const write = (o) => { if (!logFile) return; try { fs.appendFileSync(logFile, JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n'); } catch { /* the log never stops a decision */ } };
  // a host_said decision the front did not run on (no memory context, the connection closed): one line. B2 (on): any
  // decision the situation path would have run on, too
  const skip = ({ member, world, reportId, report, goalFacts = null, eventsFacts = null, side = null, why }) => {
    const utt = hostUtterance(report, member, members, { goalFacts, eventsFacts, side });
    const trig = report?.wake?.trigger;
    if (utt) write({ member, world, report_id: reportId, utt: utt.slice(0, 300), skipped: why, mode: 'speech', trigger: trig });
    else if ((allOn() ? !SIT_SKIP.has(trig) : codeOn() && codeTriggers.includes(trig)) && trig) write({ member, world, report_id: reportId, mode: allOn() ? 'situation' : 'code', trigger: trig, skipped: why });
  };

  // A: N gate calls at once under one time limit (a call that ignores the abort still ends the batch at the limit);
  // the same request within GATE.SHARE_MS shares the batch in flight (with the neutral input: all members of a line).
  // B2: req may be a list (one request per call: the situation's reversed choices); one request is the bytes of before.
  const batches = new Map();   // request text -> { t, p }
  function gateBatch(req) {
    const reqs = Array.isArray(req) ? req : [req];
    const key = reqs.map((q) => q.input + '\u0000' + JSON.stringify(q.questions)).join('\u0001'), t = now();
    for (const [k, b] of batches) if (t - b.t > GATE.SHARE_MS) batches.delete(k);
    const had = batches.get(key);
    if (had) return { p: had.p, shared: true };
    const p = (async () => {
      const t1 = Date.now();
      const ctl = new AbortController();
      let timer; const limit = new Promise((res) => { timer = setTimeout(() => { ctl.abort(); res({ ok: false, err: 'timeout' }); }, GATE.TIMEOUT_MS); });
      const one = (_, i) => Promise.race([Promise.resolve().then(() => gateFn(reqs[i % reqs.length], { signal: ctl.signal })).catch((e) => ({ ok: false, err: String(e?.message || e).slice(0, 200) })), limit]);
      const rs = await Promise.all(Array.from({ length: gateN }, one));
      clearTimeout(timer);
      return { ...gateMean(rs, gateN), ms: Date.now() - t1 };
    })();
    batches.set(key, { t, p });
    return { p, shared: false };
  }
  const gateLog = (g, b) => ({ past: +(g.pPast ?? 0).toFixed(3), game: +(g.pGame ?? 0).toFixed(3), ps: g.ps, gate_n: g.n, gate_got: g.got, past_sd: g.sdPast === undefined ? undefined : +g.sdPast.toFixed(3), game_sd: g.sdGame === undefined ? undefined : +g.sdGame.toFixed(3), gate_ms: g.ms, gate_err: g.err || undefined, gate_shared: b.shared || undefined });
  // Keep the gate verdict and generated queries for a repeated host line for REUSE_MS.
  const memo = new Map();   // world|member|words -> { t, reportId, p: Promise<decision | null> }
  const normUtt = (s) => String(s).normalize('NFC').toLowerCase().replace(/\s+/g, ' ').replace(/[\s.!?~…]+$/, '').trim();

  // Generate queries from the system prompt and turn. Return { ok, qs, why } and write the log fields into L.
  // When a sys_hash cache is cold and another call is already warming it, wait for that call within remaining time.
  // ok false: busy, a failed call or no query list in the answer (L.query_gen_err says which)
  async function askQueries(system, turn, L, signal = null) {
    const sh = sysHash(system);
    Object.assign(L, { sys_chars: system.length, sys_hash: sh, turn_chars: turn.length });
    if (signal?.aborted) { L.query_gen_err = 'aborted'; return { ok: false }; }
    const tw = now(), lim = queryLimitMs();
    let warmDone = null, warmToken = null;
    while (!isWarm(sh)) {
      const inflight = warming.get(sh);
      if (inflight) {
        const waitBudget = lim - (now() - tw) - QUERY_GEN.MIN_LEFT_MS;
        if (waitBudget < 0) { L.wait_ms = now() - tw; L.query_gen_err = 'busy'; return { ok: false }; }
        const w = await waitPromise(inflight, waitBudget, signal);
        if (w === 'aborted' || signal?.aborted) { L.wait_ms = now() - tw; L.query_gen_err = 'aborted'; return { ok: false }; }
        if (w === 'timeout' || lim - (now() - tw) < QUERY_GEN.MIN_LEFT_MS) { L.wait_ms = now() - tw; L.query_gen_err = 'busy'; return { ok: false }; }
        continue;
      }
      warmToken = new Promise((res) => { warmDone = res; });
      warming.set(sh, warmToken);
      break;
    }
    try {
      const acquireBudget = lim - (now() - tw) - QUERY_GEN.MIN_LEFT_MS;
      const got = acquireBudget >= 0 ? await querySlots.acquire(acquireBudget) : false;
      L.wait_ms = now() - tw;
      if (!got) { L.query_gen_err = 'busy'; return { ok: false }; }
      if (signal?.aborted) { querySlots.release(); L.query_gen_err = 'aborted'; return { ok: false }; }
      const left = lim - L.wait_ms;
      if (left < QUERY_GEN.MIN_LEFT_MS) { querySlots.release(); L.query_gen_err = 'busy'; return { ok: false }; }
      let r;
      try { r = await callQueryModel(system, turn, left, signal ? { signal } : undefined); } finally { querySlots.release(); }
      L.query_gen_ms = r.ms; if (r.usage) L.query_gen_usage = r.usage;
      if (!r.ok) { L.query_gen_err = r.err; if (r.detail_raw) L.query_gen_err_raw = r.detail_raw; return { ok: false }; }
      L.query_gen_raw = String(r.text).slice(0, 600);   // C
      const objs = allJson(r.text);
      const sq = splitQueries(objs);
      if (!sq) { L.query_gen_err = 'parse'; return { ok: false }; }
      if (cacheWarmMs > 0) warmAt.set(sh, now());
      if (objs.length > 1) L.query_gen_objects = objs.length;
      if (sq.all > sq.mq.length + sq.kq.length) L.query_gen_over = sq.all - sq.mq.length - sq.kq.length;   // over MEM_MAX / K_MAX
      return { ok: true, qs: [...sq.mq, ...sq.kq], why: String(objs.find((o) => o.why)?.why || '').slice(0, 200) };
    } finally {
      if (warmDone) {
        if (warming.get(sh) === warmToken) warming.delete(sh);
        warmDone();
      }
    }
  }

  // Return the gate verdict and generated queries for one host line. A null qs means no query response.
  // Keep the decision for reuse if the gate answered and any requested query generation succeeded.
  // all (B2): the one system of both turns
  async function decide({ member, name, ctx, report, side, utt, host, replant, L, signal = null }) {
    let v = { need: true, why: 'no-key' }, keep = true;
    if (hasKey !== false) {
      const gateChat = gateChatN > 0 ? chatLinesFromValidated(side.events, utt, gateChatN) : [];
      const decision = gateDecOn() ? decisionLineFromValidated(side.goal) : '';
      const req = gateRequest({ member: gateWho === 'name' ? (name || member) : member, host, utt, neutral: gateWho === 'neutral', chat: gateChat, decision });
      const b = gateBatch(req);
      const g = await b.p;
      v = verdict(g, utt, T);
      keep = g.ok;
      Object.assign(L, gateLog(g, b), { gate_who: gateWho === 'id' ? undefined : gateWho, gate_chat: gateChat.length || undefined, gate_decision: decision ? true : undefined, word: v.wordPass || undefined });
    }
    Object.assign(L, { need: v.need, why: v.why });
    if (!v.need) return { v, qs: null, keep };
    const chat = chatOn() ? chatLinesFromValidated(side.events, utt) : [];
    L.chat_lines = chat.length;
    // Build prompt parts before acquiring a query slot so errors here never leak a slot.
    const { system, turn } = queryParts(ctx, name, utt, { chat, replant });
    const o = await askQueries(system, turn, L, signal);
    if (!o.ok) return { v, qs: null, keep: false, failed: true };
    return { v, qs: o.qs, why: o.why, keep };
  }
  // Situation gate + query-gen flow (sequential by default; parallel starts queries alongside the gate and drops on "no").
  async function decideSit({ member, name, ctx, report, side, L, signal = null }) {
    const chat = chatOn() ? chatLinesFromValidated(side.events, '') : [];
    const partsOf = () => situationParts(ctx, name, report, { chat, side });
    const O = {};
    const queryPromise = parallel ? (() => { const p = partsOf(); return askQueries(p.system, p.turn, O, signal); })() : null;
    if (queryPromise) queryPromise.catch(() => {});   // a throw in the dropped call is not unhandled
    let v = { need: true, why: 'no-key' }, keep = true;
    if (hasKey !== false) {
      const reqs = situationRequests(gateWho === 'name' ? (name || member) : member, report, gateN, { side });
      const b = gateBatch(reqs);
      const g = await b.p;
      v = verdictSit(g, TS);
      keep = g.ok;
      Object.assign(L, gateLog(g, b), { gate_flip: Math.floor(gateN / 2) || undefined });
    }
    Object.assign(L, { need: v.need, why: v.why, parallel: parallel || undefined });
    if (!v.need) { if (queryPromise) L.parallel_drop = true; return { v, qs: null, keep }; }
    L.chat_lines = chat.length;
    const tw = now();
    const o = await (queryPromise || (() => { const p = partsOf(); return askQueries(p.system, p.turn, O, signal); })());
    if (queryPromise) L.query_gen_wait_ms = now() - tw;   // time spent waiting for queries after the gate
    Object.assign(L, O);
    if (!o.ok) return { v, qs: null, keep: false, failed: true };
    return { v, qs: o.qs, why: o.why, keep };
  }
  // Situation decision reuse key across resends/retries within SIT.REUSE_MS.
  const sitMemo = new Map();
  const sitKey = (world, member, r, gf) => {
    const work = r?.state?.work || {};
    const lastSe = lastStepEndOf(r);
    const endedName = lastSe ? (lastSe.step || lastSe.goal || '') : '';
    const endedWhy = stepEndDetail(lastSe);
    return [world, member, goalTextOf(r) || endedName, endedWhy, planLine(work.plan, 400), gf?.known && gf.latest_order_id > 0 ? gf.latest_order_id : ''].map(String).join('|');
  };

  // a decision (memo'd) → { d, reused } with L filled; the memo entry is settled with the decision when it is kept
  async function decided(map, key, ms, reportId, L, sameAs, fn) {
    for (const [k, m] of map) if (now() - m.t > ms) map.delete(k);
    const prev = ms > 0 ? map.get(key) : null;
    let d = prev && sameAs(prev) ? await prev.p : null;
    if (d) return { d, prev };
    let settle = () => {};
    const entry = { t: now(), reportId, trigger: L.trigger, p: new Promise((res) => { settle = res; }) };
    if (ms > 0) map.set(key, entry);
    try { d = await fn(); }
    finally {
      const keep = d?.keep ? { ...d, L: { past: L.past, game: L.game } } : null;
      if (!keep && map.get(key) === entry) map.delete(key);
      settle(keep);
    }
    return { d, prev: null };
  }

  // returns { block: '' | text, log, failRefs }; never throws. recallOk false: this decision cannot search (the block says nothing of recall)
  async function run({ member, name, world, reportId, ctx: inputCtx, report, goalFacts = null, eventsFacts = null, gearFacts = null, vitalsFacts = null, side = null, recallOk = true, signal = null }) {
    const ctx = withMemoryStore(inputCtx);
    const t0 = now();
    const L = { member, world, report_id: reportId };
    try {
      const all = allOn();
      const S0 = isSideBundle(side) ? side : makeSideBundle({
        stock: null,
        goal: readGoalFacts(goalFacts),
        events: readEventsFacts(eventsFacts, report),
        gear: readGearFacts(gearFacts),
        vitals: readVitalsFacts(vitalsFacts),
        world: null,
        obs: null,
      });
      const gf = S0.goal;
      const speech = hostSpeech(report, member, gf, S0.events);
      const utt = speech?.text ?? '';
      const trigger = report?.wake?.trigger;
      // In code mode, use local queries for selected non-speech triggers and skip both model calls.
      const code = !utt && !all && codeOn() && !!trigger && codeTriggers.includes(trigger) && !SIT_SKIP.has(trigger);
      // off: only the host's words. all: every report but the skipped triggers. code: the code triggers
      if (!ctx || (!utt && !code && (!all || !trigger || SIT_SKIP.has(trigger)))) return { block: '', log: null, failRefs: [] };
      const sit = !utt;
      Object.assign(L, { mode: code ? 'code' : sit ? 'situation' : 'speech', trigger });
      const host = ctx.store.meta().hostName || '호스트';
      let d, prev, wantTiles = false, replant = false;
      if (code) {
        const cq = codeQueries(report, { game: ctx.game, triggers: codeTriggers, side: S0 });
        d = { v: { need: cq.length > 0, why: 'code' }, qs: cq, code: true };
        Object.assign(L, { need: d.v.need, why: 'code' });
      } else if (!sit) {
        L.utt = utt.slice(0, 300);
        // a line for other members only — nothing to look up for this one
        const others = namesOthers(utt, member, members);
        if (others) { L.skipped = 'names-other'; L.to = others; L.total_ms = now() - t0; write(L); return { block: '', log: L, failRefs: [] }; }
        wantTiles = wantTilesFor(report, member, members, { addressedText: utt, signal, game: ctx.game });
        replant = wantTiles && speech.addressed && replantOnly(utt, member, members);
        // the same words again within the window → the earlier decision (waited for when still running)
        const latestOrder = latestOrderOf(gf);
        const oid = latestOrder && String(latestOrder.text || '').trim() === utt ? latestOrder.id : '';
        const mk = `${world}|${member}|${oid}|${normUtt(utt)}`;
        ({ d, prev } = await decided(memo, mk, reuseMs, reportId, L, () => true, () => decide({ member, name, ctx, report, side: S0, utt, host, replant, L, signal })));
        if (prev) Object.assign(L, { past: d.L.past, game: d.L.game, need: d.v.need, why: d.v.why, word: d.v.wordPass || undefined, reuse: { report_id: prev.reportId, ago_ms: now() - prev.t, queries: !!d.qs } });
      } else {
        // Reuse recent situation decision for the same trigger or a retry of it.
        ({ d, prev } = await decided(sitMemo, sitKey(world, member, report, gf), sitReuseMs, reportId, L, (p) => p.trigger === trigger || trigger === 'retry', () => decideSit({ member, name, ctx, report, side: S0, L, signal })));
        if (prev) Object.assign(L, { past: d.L.past, game: d.L.game, need: d.v.need, why: d.v.why, reuse: { report_id: prev.reportId, ago_ms: now() - prev.t, queries: !!d.qs, trigger: prev.trigger } });
      }
      if (signal?.aborted) { L.total_ms = now() - t0; write(L); return { block: '', log: L, failRefs: [] }; }
      let qs = d.v.need ? d.qs : null, fallback = false;
      // If query generation failed, use default queries for this trigger when fallback is enabled.
      if (fallbackOn && d.v.need && !qs && d.failed) { qs = fallbackQueries(report, { host, speech: !sit, utt: sit ? '' : utt, game: ctx?.game || null, side: S0 }); fallback = qs.length > 0; if (fallback) L.fallback = true; }
      if (!d.v.need || !qs) { L.total_ms = now() - t0; write(L); return { block: '', log: L, failRefs: [] }; }
      L.queries = qs; L.query_gen_why = (!fallback && d.why) || undefined;
      if (!qs.length) { L.self_filtered = true; L.total_ms = now() - t0; write(L); return { block: '', log: L, failRefs: [] }; }
      const tq = now();
      const summaries = [];
      const prevMode = ctx.baseChestRecallMode;
      ctx.baseChestRecallMode = 'narrow';
      let res;
      try {
        res = runQueries(ctx, qs, { maxQ: qs.length, sections: true, autoSpeech: !sit, foldFarmGoals: replant, wantTiles, farmSummaries: summaries });
      } finally {
        ctx.baseChestRecallMode = prevMode;
      }
      const bo = sit || fallback ? { situation: sit ? triggerKo(trigger) : '', fallback, code: !!d.code } : undefined;
      const kinds = qs.map((q) => q.q);
      const tc = ctx.memTime === true ? { ...memTimeCut, now: nowMs(ctx) } : null;
      const max = safeMax;
      const prefixLen = blockOf(qs, '', recallOk, bo).length;
      const room = max - prefixLen;
      const fit = text => {
        const { head, parts } = splitParts(text);
        const counted = { dropped: 0, sections: 0, entry: 0 };
        const pRefs = [];
        const ps = parts.map((p, i) => {
          const refsIn = res.partRefs?.[i] || null;
          const c = capEntries(p, kinds[i], countN[kinds[i]] ?? Infinity, recallOk, entryMax, tc, refsIn);
          counted.dropped += c.dropped; counted.sections += c.sections; counted.entry += c.entry_cut || 0;
          pRefs.push(c.lineRefs || null);
          return c.text;
        });
        return { ps, counted, capped: capParts(head, ps, room, kinds, recallOk, pRefs) };
      };
      let { ps, counted, capped } = fit(res.text);
      if (summaries.length && capped.cut) {
        const restored = reserveFailureRows(summaries[0], fit, room, capped, ctx.store);
        if (restored) ({ ps, counted, capped } = restored);
      }
      if (capped.cut) {
        const kept = new Set(capped.text.split('\n')), lost = { old: 0, sections: 0 };
        for (const p of ps) { let sec = false; for (const l of p.split('\n')) { if (B1_HEAD.test(l)) sec = true; else if (!l.startsWith('- ')) sec = false; if (!kept.has(l)) lost[sec ? 'sections' : 'old']++; } }
        L.safe_cut_lost = lost;
      }
      let block = blockOf(qs, capped.text, recallOk, bo);
      if (block.length > max) block = block.slice(0, max);   // never: capParts keeps to room; the last guard
      const failRefs = [];
      const seenRefIds = new Set();
      for (const sp of capped.refSpans || []) {
        if (prefixLen + sp.end > block.length) continue;
        for (const id of sp.ids) {
          if (!seenRefIds.has(id)) { seenRefIds.add(id); failRefs.push({ id }); }
        }
      }
      Object.assign(L, { query_ms: now() - tq, result_chars: res.text.length, inject_chars: block.length, inject_max: max === Infinity ? 0 : max, cut_chars: capped.cut || undefined, count_cut: counted?.dropped || undefined, count_sections: counted?.sections || undefined, entry_cut: counted?.entry || undefined, safe_cut: capped.cut ? true : undefined, recall_ok: recallOk ? undefined : false, results: res.log, total_ms: now() - t0 });
      write(L);
      return { block, log: L, failRefs };
    } catch (e) {
      L.error = String(e?.message || e).slice(0, 200); L.total_ms = now() - t0; write(L);
      return { block: '', log: L, failRefs: [] };
    }
  }
  return { on, allOn, codeOn, chatOn, run, skip, status, slots: querySlots };
}
