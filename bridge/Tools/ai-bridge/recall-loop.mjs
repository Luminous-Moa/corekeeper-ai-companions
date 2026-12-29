// recall-loop.mjs — the loop inside one plan request: ask the member's CLI; when it answers {"decision":"recall"},
// run its queries on the memory graph and ask again with the results, as many times as it asks.
// A pure function of its inputs (chat, runQueries), so the tests drive it with a fake chat.
//
// Rules:
// - The loop has no time limit: it goes on until the LLM answers, a call fails or the mod closes the connection.
// - The call after two rounds in a row that asked only what was already given, or of which nothing fitted in the conversation,
//   is the last one: the LLM is told to answer now. A recall in reply to that call is a parse error with a plain-words detail.
// - Results are put in while they fit in the model's context (roomChars); a query left out is named and may be asked again.
// - recall / prefetch never go to the mod: the final answer is returned without them; prefetch separately.

import { createItemNames } from './item-names.mjs';

// The model's context the bridge fills at most (tokens), and the tokens a character is counted as when measured ahead.
const CONTEXT_TOKENS = 180000, TOKENS_PER_CHAR = 0.9;
// How many characters of results still fit: usedTokens the conversation holds, chars about to be put in beside the results.
export const roomChars = (usedTokens, chars, limit = CONTEXT_TOKENS) => Math.max(0, Math.floor((limit - usedTokens) / TOKENS_PER_CHAR) - chars);
// What a conversation holds: the tokens its last call was counted as (input + output), and the characters since then (all of
// a call that came back without a usage).
export function contextMeter({ tokens = 0, chars = 0, limit } = {}) {
  return {
    took(usage, sent, got) {
      const n = (usage?.input || 0) + (usage?.output || 0);
      if (n > 0) { tokens = n; chars = 0; } else chars += sent + got;
    },
    room: (extra = 0) => roomChars(tokens, chars + extra, limit),
    estimate: () => tokens + Math.ceil(chars * TOKENS_PER_CHAR),
  };
}

// Which queries of this decision already have their result in the conversation. A query is known by its JSON after the names are
// made one (normalize) and by its page; only what was really put in is noted (sent). split: the new ones of a round and
// the rest; repeats counts the rounds in a row that had nothing new, misses the rounds in a row that were run and of which
// nothing fitted. Either at STOP_AFTER: the next call is the last one.
export const STOP_AFTER = 2;
export function createRepeatGuard(normalize = (q) => q) {
  const done = new Set();
  const keyOf = (q) => {
    const n = normalize(q);
    if (!n || typeof n !== 'object' || Array.isArray(n)) return JSON.stringify(n);
    const { page, _nameError, ...rest } = n;
    return JSON.stringify([rest, page == null || page === '' ? 1 : Number(page)]);
  };
  const guard = {
    repeats: 0,
    misses: 0,
    split(queries) {
      const fresh = queries.filter((q) => !done.has(keyOf(q))), seen = queries.filter((q) => done.has(keyOf(q)));
      guard.repeats = fresh.length || !seen.length ? 0 : guard.repeats + 1;
      return { fresh, seen };
    },
    // after a run: the queries put in whole, and whether anything was put in at all
    sent(queries, any = queries.length > 0) { for (const q of queries) done.add(keyOf(q)); guard.misses = any ? 0 : guard.misses + 1; },
  };
  return guard;
}
// One reply's recall, asked: its new queries run (run(queries, seen) -> what runQueries gives) and noted. A recall that is no list of
// queries is one thing asked: it runs as written and its result says how to ask. -> { fresh, seen, res, put }: the new ones, those
// already given, the result (null: nothing new), the new ones that went in
export function askRound(guard, itemNames, recall, run) {
  const list = Array.isArray(recall) && recall.length > 0, { fresh, seen } = guard.split(list ? recall : [recall ?? null]);
  if (!fresh.length) return { fresh, seen, res: null, put: [] };
  const res = run(list ? itemNames.normalizeRecall(fresh) : recall, seen), items = res.items || [];
  const put = fresh.filter((_, i) => !items.length || items[i]?.sent);
  guard.sent(put);
  return { fresh, seen, res, put };
}
export const listed = (qs) => qs.map((q) => JSON.stringify(q)).join(', ');
export const seenNote = (qs) => `이미 위에 있음: ${listed(qs)}`;
export const narrowNote = (qs) => `결과가 이번 대화에 남은 자리보다 커서 하나도 싣지 못했다: ${listed(qs)}. 더 좁게(kind·show·t·radius, 더 짧은 번호 범위) 물으면 실린다.`;

// Keep the raw and decoded versions of one reply together, including on a re-ask.
export function answerFields(a, last, calls, itemNames = createItemNames(null), { stripStrategy = false } = {}) {
  const { answer, raw, drops, error, prefetch } = itemNames.decodeAnswer(a, { stripStrategy });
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

// The first turn: the report and what was looked up ahead (when there is any).
// time: the report's real time in words, on the first line ('' when lead has it already).
// facts: lines the prompt selection found for this call (select.mjs); '' leaves the turn as it was before.
// lead: the varying part of the brief (select-brief.mjs), put before everything else. numberLast: the line with the
// report and goal_rev numbers goes to the end, beside the "for" line that repeats them (the turn then starts with the
// most stable prefix for prompt caching).
// lasting: the block of lasting.mjs ("오래 가는 것"), after the search note and before the last blank line — just above
// the lines that ask for the answer, with numberLast or without.
export function reportTurn(b, { time = '', bearing = '', prefetched = '', searchNote = '', facts = '', lead = '', numberLast = false, strategy = '', lasting = '' } = {}) {
  const num = `보고 번호 ${b.report_id}, 목표 수정 번호 ${b.goal_rev}.`;
  const gear = b.report?.state?.body?.tidy_ask?.gear;
  const tidy = Array.isArray(gear) && gear.length
    ? '이번 보고에 tidy_ask가 있으니 답에 "gear"(tidy_ask.gear의 u번호마다 keep|share|unused)도 넣는다.'
    : null;
  return [
    ...(time ? [`[보고 시각: ${time}]`, ...(bearing ? [bearing] : []), ''] : (bearing ? [bearing, ''] : [])),
    ...(lead ? [lead, ''] : []),
    ...(numberLast ? [] : [num]),
    '이번 구간 보고(JSON):',
    JSON.stringify(b.report),
    ...(facts ? ['', facts] : []),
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

// The searches so far as text: the request and its result, one after another (a round with nothing to show is left out).
const roundParts = (rounds) => rounds.filter((r) => r.result).flatMap((r) => [`너의 검색 요청: ${JSON.stringify(r.request)}`, `검색 결과:\n${r.result}`]);

// The text of one call: the first turn, then every search so far, then what is asked now (tail).
export function composeTurn(baseTurn, rounds, tail = '') {
  const parts = roundParts(rounds).map((p, i) => (i % 2 ? p : `\n${p}`));
  return [baseTurn, ...parts, ...(tail ? [`\n${tail}`] : [])].join('\n');
}

// Follow-up text for stateful multi-turn sessions where earlier rounds are already in the session history.
export const composeFollowUp = (newRounds, tail = '') => [...roundParts(newRounds), ...(tail ? [tail] : [])].join('\n');

export const REPEATED = '이 질의의 결과는 위에 있다. 다른 질의로 더 찾거나, 찾은 것으로 답한다.';
const SEARCH_ON = '더 찾아볼 것이 있으면 recall로 이어 찾고, 충분하면 set/keep/hold/ask로 답한다.';
// The last call of a decision: what it is told, and why in plain words when it asks for a search all the same.
const LAST = {
  repeat: () => ({ say: '같은 질의가 이어져, 지금까지 찾은 것으로 set/keep/hold/ask 중 하나를 답할 차례다.', why: '같은 질의가 이어짐' }),
  context: (qs) => ({ say: `이번 대화에 실을 수 있는 글이 다 찼다. 지금까지 찾은 것으로 set/keep/hold/ask 중 하나를 답할 차례다. 싣지 못한 질의: ${listed(qs)}.`, why: '이번 대화에 실을 수 있는 글이 다 참' }),
  off: (why) => ({ say: `${why}. 지금까지 받은 것으로 set/keep/hold/ask 중 하나를 답할 차례다.`, why }),
};

export async function recallLoop({
  chat,                      // async (turnText, {followUp}) -> {ok, text, ms, detail, usage}
  runQueries,                // (queries, {room}) -> {text, log, items, failRefs}
  itemNames = createItemNames(null), protectedNames = [],
  stripStrategy = false,
  baseTurn,                  // the first turn (report, prefetched)
  held = {},                 // {tokens, chars}: what the conversation holds before this turn, the system text's characters
  aborted = () => false,
  noSearch = false,          // no searches in this decision (no memory, recall off)
  noSearchWhy = '',
}) {
  const rounds = [];         // {request, result, log, items, ms, why, failRefs, sent}
  const calls = [];          // {ms, ok, chars, usage}
  const guard = createRepeatGuard((q) => itemNames.normalizeRecall([q])[0]);
  const meter = contextMeter({ tokens: held.tokens, chars: (held.chars || 0) + baseTurn.length });
  let last = null, end = 'answer', sentRoundIdx = 0;
  const makeLast = (kind, arg) => { end = kind; last = LAST[kind](arg); };
  const out = (o) => ({ rounds, calls, searches: rounds.filter((r) => r.log.length).length, end, ...o });

  for (;;) {
    if (aborted()) return out({ end: 'aborted', error: 'aborted', detail: '모드가 연결을 끊음' });
    const tail = last ? last.say : rounds.length && !rounds.at(-1).repeat ? SEARCH_ON : '';
    const turn = composeTurn(baseTurn, rounds, tail);
    const followUp = calls.length > 0 ? composeFollowUp(rounds.slice(sentRoundIdx), tail) : null;
    sentRoundIdx = rounds.length;
    for (const rd of rounds) rd.sent = true;
    const r = await chat(turn, { followUp });
    calls.push({ ms: r.ms, ok: r.ok, chars: turn.length, usage: r.usage || null });
    if (aborted()) return out({ end: 'aborted', error: 'aborted', detail: '모드가 연결을 끊음', last: r });
    if (!r.ok) return out({ end: 'error', error: 'cli', last: r });
    meter.took(r.usage, (followUp ?? '').length, String(r.text || '').length);
    const a = firstJson(r.text);
    if (!a) return out({ end: 'error', answer: null, last: r });
    if (a.decision !== 'recall') return out(answerFields(a, r, calls, itemNames, { stripStrategy }));
    if (last) return out({ answer: null, error: 'parse', detail: `답할 차례에 recall을 보냄(${last.why}). 지금까지 받은 것으로 set/keep/hold/ask 중 하나로 답한다`, last: r });
    if (noSearch) { makeLast('off', noSearchWhy || '이번 판단에는 기억 찾아보기를 쓸 수 없다'); continue; }
    const round = { request: a.recall, result: '', log: [], items: [], ms: 0, why: typeof a.why === 'string' ? a.why : '', failRefs: [], sent: false };
    rounds.push(round);
    const t0 = Date.now(), noteOf = (seen) => (seen.length ? `\n${seenNote(seen)}` : '');
    const { fresh, seen, res, put } = askRound(guard, itemNames, a.recall, (qs, had) => runQueries(qs, { room: meter.room(JSON.stringify(a.recall ?? null).length + noteOf(had).length + SEARCH_ON.length) }));
    if (!res) {
      round.repeat = true;
      if (guard.repeats >= STOP_AFTER) makeLast('repeat'); else round.result = REPEATED;
      continue;
    }
    const note = noteOf(seen);
    Object.assign(round, { log: res.log, items: res.items || [], ms: Date.now() - t0, failRefs: Array.isArray(res.failRefs) ? res.failRefs : [] });
    if (put.length) round.result = itemNames.translateText(res.text + note, { protectedNames }); else if (guard.misses >= STOP_AFTER) makeLast('context', fresh);
    else round.result = narrowNote(fresh) + note;
  }
}

// What log lines (runQueries) looked up, one short text a query: "about o:3020(9)". Those not put in are left out.
export const lookedUp = (log) => (log || []).filter((l) => l.sent !== false).map((l) => `${l.q || '?'} ${l.target == null ? '' : typeof l.target === 'string' ? l.target : JSON.stringify(l.target)}${l.page > 1 ? ` ${l.page}쪽` : ''}${l.err ? '(틀림)' : `(${l.hits})`}`.trim());

// A short summary of what was looked up, for the mod's plan_result event: no quotes, no "error"/"answer" words
// (the mod reads the bridge reply by hand: the first "error": / "answer": key wins).
export function recallSummary(rounds, prefetchUsed) {
  const items = rounds.flatMap((r) => lookedUp(r.log));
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
    this.m.set(key, { queries, atMs: this.now() });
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
