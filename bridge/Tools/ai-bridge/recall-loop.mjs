// recall-loop.mjs — the loop inside one plan request: ask the member's CLI; when it answers {"decision":"recall"},
// run its queries on the memory graph and ask again with the results; at most `budget` searches per decision.
// A pure function of its inputs (chat, runQueries, clock), so the tests drive it with a fake chat.
// Design: work/2026-11/2026-11-04-기억-그래프-검색/1-설계.md 5.2·5.3 (revision 2) and the re-check (참고 2).
//
// Rules:
// - The deadline counts from when the bridge got the request (recvAt): checks before the first call are inside it.
// - A search is taken only while (now - recvAt) <= searchWindowMs and the time left is enough for one more call after
//   it (p90 * 2 + reserveSec). Otherwise, and past the budget, the LLM is asked once more "answer now, no more
//   searches" (no queries run). A recall after that is a parse error with a plain-words detail.
// - Every call's time limit: min(maxCallSec, time left - room), where room keeps the last call's share while searches
//   remain. Under minCallSec: no call.
// - When keeping room for a search would leave this call under p90, no room is kept — this call gets
//   min(maxCallSec, time left - marginSec) and is the last one (no search: a recall after it is a parse error).
// - recall / prefetch never go to the mod: the final answer is returned without them; prefetch separately.

import { createItemNames } from './item-names.mjs';

export const CAP_WORDS = '검색은 한 판단에';

// Keep the raw and decoded versions of one reply together, including on a re-ask.
export function answerFields(a, last, calls, itemNames = createItemNames(null), maxQ = 3, { stripStrategy = false } = {}) {
  const { answer, raw, drops, error, prefetch } = itemNames.decodeAnswer(a, maxQ, { stripStrategy });
  // Always replace the earlier request, including when the recheck omitted it.
  const recallKeep = a?.recall_keep === undefined ? null
    : Array.isArray(a.recall_keep) ? a.recall_keep.filter(id => typeof id === 'string') : [];
  let strategySignal = null;
  if (stripStrategy) {
    const alignRaw = typeof a?.strategy_align === 'string' ? a.strategy_align.trim().toLowerCase() : '';
    const sigRaw = typeof a?.strategy_signal === 'string' ? a.strategy_signal.trim().toLowerCase() : '';
    const validAlign = ['follow', 'detour', 'done', 'blocked'].includes(alignRaw) ? alignRaw : '';
    const explicitSig = ['done', 'blocked'].includes(sigRaw) ? sigRaw : '';
    const validSig = ['done', 'blocked'].includes(validAlign) ? validAlign : explicitSig;
    if (validAlign || validSig) {
      strategySignal = {
        align: validSig || validAlign,
        signal: validSig || null,
        note: typeof a?.strategy_note === 'string' ? a.strategy_note.trim() : '',
      };
    }
  }
  return { answer, raw, nameDrops: drops, nameError: error, prefetch, recallKeep, strategySignal, last, callIdx: calls.length - 1 };
}

function allTopJson(text) {
  const t = String(text || '');
  const out = [];
  let i = 0;
  while (i < t.length) {
    const ch = t[i];
    if (ch !== '{' && ch !== '[') { i++; continue; }
    const open = ch, close = ch === '{' ? '}' : ']';
    let depth = 0, inStr = false, esc = false, end = -1;
    for (let k = i; k < t.length; k++) {
      const c = t[k];
      if (inStr) { if (esc) esc = false; else if (c === '\\') esc = true; else if (c === '"') inStr = false; continue; }
      if (c === '"') inStr = true;
      else if (c === open) depth++;
      else if (c === close && --depth === 0) { end = k; break; }
    }
    if (end < 0) break;
    if (open === '{') {
      try {
        const o = JSON.parse(t.slice(i, end + 1));
        if (o && typeof o === 'object' && !Array.isArray(o)) out.push(o);
      } catch { /* skip non-JSON brace block */ }
    }
    i = end + 1;
  }
  return out;
}

export function firstJson(text) {
  const objs = allTopJson(text);
  if (!objs.length) return null;
  for (let i = objs.length - 1; i >= 0; i--) {
    if (typeof objs[i].decision === 'string') return objs[i];
  }
  return objs[0];
}

// The first turn: the report (as before), the memory index and what was looked up ahead (when there is any).
// facts: lines the prompt selection found for this call (select.mjs); '' leaves the turn as it was before.
// lead: the varying part of the brief (select-brief.mjs), put before everything else. numberLast: the line with the
// report and goal_rev numbers goes to the end, beside the "for" line that repeats them (the turn then starts with the
// most stable prefix for prompt caching).
// lasting: the block of lasting.mjs ("오래 가는 것"), after the search note and before the last blank line — just above
// the lines that ask for the answer, with numberLast or without.
// None given: the turn is the same bytes as before.
export function reportTurn(b, { index = '', prefetched = '', searchNote = '', facts = '', lead = '', numberLast = false, strategy = '', lasting = '' } = {}) {
  const num = `보고 번호 ${b.report_id}, 목표 수정 번호 ${b.goal_rev}.`;
  const gear = b.report?.state?.body?.tidy_ask?.gear;
  const tidy = Array.isArray(gear) && gear.length
    ? '이번 보고에 tidy_ask가 있으니 답에 "gear"(tidy_ask.gear의 u번호마다 keep|share|unused)도 넣는다.'
    : null;
  return [
    ...(lead ? [lead, ''] : []),
    ...(numberLast ? [] : [num]),
    '이번 구간 보고(JSON):',
    JSON.stringify(b.report),
    ...(facts ? ['', facts] : []),
    ...(index ? ['', index] : []),
    ...(prefetched ? ['', prefetched] : []),
    ...(searchNote ? ['', searchNote] : []),
    ...(strategy ? ['', strategy] : []),
    ...(lasting ? ['', lasting] : []),
    '',
    ...(numberLast ? [num] : []),
    `답은 JSON 하나만. "for"에는 {"report": ${b.report_id}, "goal_rev": ${b.goal_rev}}를 그대로 넣는다.`,
    ...(tidy ? [tidy] : []),
  ].join('\n');
}

// The text of one call: the first turn, then every search so far, then what is allowed now.
export function composeTurn(baseTurn, rounds, { searchesLeft, budget, forceFinal, forceWhy }) {
  const parts = [baseTurn];
  rounds.forEach((r, i) => {
    parts.push(`\n너의 검색 요청 (${i + 1}/${budget}): ${JSON.stringify(r.request)}`);
    parts.push(`검색 결과:\n${r.result}`);
  });
  if (forceFinal) parts.push(`\n${forceWhy || '검색은 더 할 수 없다.'} 지금까지 받은 것으로 set/keep/hold/ask 중 하나를 답한다. recall은 쓰지 않는다.`);
  else if (rounds.length) parts.push(`\n남은 검색: ${searchesLeft}번. 같은 것을 다시 찾지 않는다. 충분하면 set/keep/hold/ask로 답한다.`);
  return parts.join('\n');
}

// Follow-up text for stateful multi-turn sessions where earlier rounds are already in the session history.
export function composeFollowUp(newRounds, { startIdx = 0, searchesLeft, budget, forceFinal, forceWhy }) {
  const parts = [];
  newRounds.forEach((r, i) => {
    parts.push(`너의 검색 요청 (${startIdx + i + 1}/${budget}): ${JSON.stringify(r.request)}`);
    parts.push(`검색 결과:\n${r.result}`);
  });
  if (forceFinal) parts.push(`${forceWhy || '이번 차례의 추가 검색 한도에 도달했다.'} 지금까지 확인한 내용으로 set/keep/hold/ask 중 하나를 답할 차례다.`);
  else if (newRounds.length) parts.push(`남은 검색 가능 횟수: ${searchesLeft}번. 이미 확인한 내용은 위 결과를 참고하고, 충분하면 set/keep/hold/ask로 답한다.`);
  return parts.join('\n');
}

export async function recallLoop({
  chat,                      // async (turnText, timeoutSec, meta?) -> {ok, text, ms, detail, usage}
  runQueries,                // (queries) -> {text, log}
  itemNames = createItemNames(null), protectedNames = [],
  stripStrategy = false,
  baseTurn,                  // the first turn (report, memory_index, prefetched)
  recvAt,                    // ms: when the bridge got the request
  searchStartAt = recvAt,    // ms: start of the search window (shifted when a synchronous pre-step ran before this loop)
  now = () => Date.now(),
  deadlineMs = 120000,
  budget = 2,                // searches per decision for this member
  maxQ = 3,
  searchWindowMs = 30000,
  p90Sec = 10,
  reserveSec = 10,
  maxCallSec = 90,
  minCallSec = 8,
  marginSec = 3,
  aborted = () => false,
  noSearch = false,          // no searches in this decision (the mod's retry after a cap parse, no memory, recall off)
  noSearchWhy = '',
}) {
  const deadline = recvAt + deadlineMs;
  const rounds = [];         // {request, result, log, ms}
  const calls = [];          // {ms, ok, timeoutSec, chars}
  let searchesLeft = noSearch ? 0 : budget;
  let forceFinal = false, forceWhy = '', capHit = false, deadlineHit = false, sentRoundIdx = 0;
  const out = (o) => ({ rounds, calls, searches: rounds.length, capHit, deadlineHit, ...o });

  for (;;) {
    if (aborted()) return out({ error: 'aborted', detail: '모드가 연결을 끊음' });
    const left = (deadline - now()) / 1000;
    const canStillSearch = searchesLeft > 0 && !forceFinal;
    const room = canStillSearch ? p90Sec + reserveSec : marginSec;
    let s = Math.min(maxCallSec, left - room);
    if (canStillSearch && s < Math.max(p90Sec, minCallSec)) {   // no room for a search worth its time: this call is the last
      s = Math.min(maxCallSec, left - marginSec);
      forceFinal = true; forceWhy = '남은 시간이 모자라 검색은 더 할 수 없다.';
    }
    s = Math.floor(s);
    if (s < minCallSec) { deadlineHit = true; return out({ error: 'timeout', detail: `판단 마감(${Math.round(deadlineMs / 1000)}초)까지 남은 시간이 모자람` }); }
    const turn = composeTurn(baseTurn, rounds, { searchesLeft, budget, forceFinal, forceWhy });
    const followUp = calls.length > 0
      ? composeFollowUp(rounds.slice(sentRoundIdx), { startIdx: sentRoundIdx, searchesLeft, budget, forceFinal, forceWhy })
      : null;
    sentRoundIdx = rounds.length;
    for (const rd of rounds) rd.sent = true;
    const r = await chat(turn, s, { followUp });
    calls.push({ ms: r.ms, ok: r.ok, timeoutSec: s, chars: turn.length, usage: r.usage || null });
    if (aborted()) return out({ error: 'aborted', detail: '모드가 연결을 끊음', last: r });
    if (!r.ok) return out({ error: 'cli', last: r });
    const a = firstJson(r.text);
    if (!a || a.decision !== 'recall') {
      if (!a) return out({ answer: null, last: r });
      return out(answerFields(a, r, calls, itemNames, maxQ, { stripStrategy }));
    }
    // a recall
    if (forceFinal) {
      const why = forceWhy.replace(/\.$/, '').replace(/ 검색은 더 할 수 없다$/, '');
      return out({ answer: null, error: 'parse', detail: `검색할 수 없는데 recall을 보냄(${why}). 지금까지 받은 것으로 set/keep/hold/ask 중 하나로 답한다`, last: r });
    }
    const leftNow = (deadline - now()) / 1000;
    const why = noSearch ? `${noSearchWhy || '이번 판단에는 검색을 할 수 없다'}. 검색은 더 할 수 없다.`
      : searchesLeft <= 0 ? `${CAP_WORDS} ${budget}번까지다. 검색은 더 할 수 없다.`
      : now() - searchStartAt > searchWindowMs ? '판단을 시작한 지 오래되어 검색은 더 할 수 없다.'
        : leftNow < p90Sec * 2 + reserveSec ? '남은 시간이 모자라 검색은 더 할 수 없다.' : '';
    if (why) { forceFinal = true; forceWhy = why; if (!noSearch && searchesLeft <= 0) capHit = true; continue; }
    const t0 = now();
    const res = runQueries(itemNames.normalizeRecall(a.recall), { maxQ });
    const result = itemNames.translateText(res.text, { protectedNames });
    rounds.push({ request: a.recall, result, log: res.log, ms: now() - t0, why: typeof a.why === 'string' ? a.why : '', failRefs: Array.isArray(res.failRefs) ? res.failRefs : [], sent: false });
    searchesLeft--;
  }
}

// The time limit (s) of one more call after which no search follows, with `left` seconds to the deadline: the loop's own
// numbers for such a call (maxCallSec, marginSec). 0 when it would be under minCallSec (no call).
export function lastCallSec(left, { maxCallSec = 90, minCallSec = 8, marginSec = 3 } = {}) {
  const s = Math.floor(Math.min(maxCallSec, left - marginSec));
  return s >= minCallSec ? s : 0;
}

// A short summary of what was looked up, for the mod's plan_result event: no quotes, no "error"/"answer" words
// (the mod reads the bridge reply by hand: the first "error": / "answer": key wins).
export function recallSummary(rounds, prefetchUsed) {
  const items = rounds.flatMap((r) => (r.log || []).map((l) => `${l.q || '?'} ${l.target == null ? '' : typeof l.target === 'string' ? l.target : JSON.stringify(l.target)}${l.err ? '(틀림)' : `(${l.hits})`}`.trim()));
  const s = `${prefetchUsed ? '미리 찾음 씀; ' : ''}${items.join('; ')}`.replace(/["\\]/g, '').replace(/\berror\b|\banswer\b/gi, '');
  return s;
}

// What an answer asked to look up for the next decision, per (world, member): used once and dropped (re-check R2-1),
// kept when a request ended before any CLI call, dropped after ttl.
export class PrefetchStore {
  constructor(ttlMs = 30 * 60000, now = () => Date.now()) { this.m = new Map(); this.ttl = ttlMs; this.now = now; }
  put(key, queries) {
    if (!Array.isArray(queries) || !queries.length) return;
    // A no-search decision may have left the prior reservation waiting. Keep its original expiry.
    const pending = this.m.get(key);
    if (pending && this.now() - pending.atMs <= this.ttl) return;
    this.m.set(key, { queries: queries.slice(0, 3), atMs: this.now() });
  }
  take(key) {
    const p = this.m.get(key);
    if (!p) return null;
    this.m.delete(key);
    return this.now() - p.atMs <= this.ttl ? p : null;
  }
  giveBack(key, p) { if (p && !this.m.has(key)) this.m.set(key, p); }
}

// Sum of the numeric usage fields over the calls of one decision (each call sends the whole prompt again).
export function usageSum(calls) {
  const t = {};
  for (const c of calls || []) for (const [k, v] of Object.entries(c.usage || {})) if (typeof v === 'number') t[k] = (t[k] || 0) + v;
  return Object.keys(t).length ? t : null;
}
