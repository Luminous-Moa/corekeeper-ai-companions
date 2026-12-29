// judge.mjs — POST /v1/judge: one LLM call that judges a map or plan (base_area, base_plan, farm_plan).
// - The prompt is the mod's map_text sent unchanged as the one turn; JUDGE_SYS is the fixed system line.
// - No recall loop, no memory index, no prompt selection: one call via the LLM layer under tag "judge:<member>",
//   at most the kind's timeout (judgeCfg; default 150 s, base_plan 240 s) with its effort (base_plan: high, else the table's).
// - One judgement per world at a time (busy key "judge:<world>", 409 busy). It does not block /v1/plan for the member,
//   and a closed connection on /v1/plan or /v1/judge never cancels a judge call (a late answer is logged with gone:true).
// - The reply echoes kind, world, base, map_hash and prompt_rev. raw is the whole text up to RAW_LIMIT (over -> too_long);
//   only the log line keeps a truncated copy (LOG_RAW_MAX) and any redacted detail_raw.
// Log: logs/judge.jsonl (one line per request).
import { cliErr, errUnknownMember, errBusy, errSpawn, errLogin, errAuth } from './protocol.mjs';
import { EFFORTS } from './llm/table.mjs';
import { runFarmJudge } from './farm-judge.mjs';

export const JUDGE_KINDS = ['base_area', 'base_plan', 'farm_plan'];
export const JUDGE_TIMEOUT_SEC = 150;
export const JUDGE_MIN_TIMEOUT_SEC = 10;
export const JUDGE_SYSTEM_MODES = ['default', 'base_plan_tools'];

// The judge call's effort and time limit for a kind: effort from cfg.judgeEffort[kind] else table.characters[member].effort;
// timeoutSec from cfg.judgeTimeoutSecByKind[kind] else cfg.judgeTimeoutSec else 150.
export function judgeCfg(kind, member, cfg, table = null) {
  const base = Number(cfg?.judgeTimeoutSec) > 0 ? Number(cfg.judgeTimeoutSec) : JUDGE_TIMEOUT_SEC;
  const byKind = Number(cfg?.judgeTimeoutSecByKind?.[kind]);
  const own = table?.characters?.[member]?.effort ?? null;
  const effort = cfg?.judgeEffort?.[kind] || own || null;
  return { timeoutSec: byKind > 0 ? byKind : base, effort };
}

// Clamps an optional per-call timeout_sec to [JUDGE_MIN_TIMEOUT_SEC, maxSec] (never exceeding maxSec).
export function resolveTimeoutSec(reqSec, maxSec) {
  if (reqSec == null) return maxSec;
  return Math.min(maxSec, Math.max(JUDGE_MIN_TIMEOUT_SEC, reqSec));
}

// Normalizes adapter usage objects so input/output/cached/cache_write/cost_usd are consistently present.
export function normUsage(u) {
  if (!u || typeof u !== 'object') return null;
  return {
    ...u,
    input: Number(u.input) || 0,
    output: Number(u.output) || 0,
    cached: u.cached == null ? 0 : (Number(u.cached) || 0),
    cache_write: u.cache_write == null ? 0 : (Number(u.cache_write) || 0),
    cost_usd: typeof u.cost_usd === 'number' && Number.isFinite(u.cost_usd) ? u.cost_usd : null,
  };
}

// Checks every configured judgeEffort against each character's way at bridge start; throws one line on mismatch.
export function checkJudgeEffort(cfg, table) {
  const je = cfg?.judgeEffort;
  if (!je || typeof je !== 'object') return;
  for (const [kind, effort] of Object.entries(je)) {
    if (effort == null || effort === '') continue;
    for (const [id, entry] of Object.entries(table?.characters || {})) {
      const allowed = EFFORTS[entry.way] || [];
      if (!allowed.includes(effort)) {
        throw new Error(`설정 judgeEffort.${kind}: ${entry.way}(${id})에 없는 강도 ${JSON.stringify(effort)} (${allowed.join(', ')})`);
      }
    }
  }
}

export const MAP_TEXT_MAX = 120000;
export const FARM_SNAPSHOT_MAX = 262144;
export const RETRY_NOTE_MAX = 8000;
export const JUDGE_SYS = '도구를 쓰지 말고, 이 대화의 글만 보고 판단한다. 글이 정한 꼴의 답 하나만 쓴다.';
export const JUDGE_SYS_BASE_PLAN_TOOLS = '이 대화의 글과 게임 도구 결과만 보고 판단한다. 외부 명령·파일 접근 없이, 글이 정한 꼴의 단일 JSON 객체 하나만 답한다({"action":"tools","calls":[...]}, {"action":"commit","why":"..."}, 또는 최종 설계 JSON {"zones":[...],...}).';
const WORLD_RE = /^[0-9a-f]{32}$/;
export const RAW_LIMIT = 64 * 1024;
const LOG_RAW_MAX = 4000;

const bad = (detail) => ({ status: 400, out: { ok: false, error: 'bad request', detail } });

// Validates request fields (null when valid).
export function checkRequest(b) {
  if (!b || typeof b !== 'object') return 'no body';
  if (!JUDGE_KINDS.includes(b.kind)) return `kind must be one of ${JUDGE_KINDS.join(', ')}`;
  if (!WORLD_RE.test(String(b.world || ''))) return 'world must be the 32-hex world guid';
  if (!b.base || typeof b.base !== 'object' || !Number.isInteger(b.base.x) || !Number.isInteger(b.base.y)) return 'base needs integer x and y';
  if (typeof b.map_text !== 'string' || !b.map_text.trim()) return 'map_text missing';
  if (b.prefix_text != null && typeof b.prefix_text !== 'string') return 'prefix_text must be a string';
  const prefixLen = typeof b.prefix_text === 'string' ? b.prefix_text.length : 0;
  if (b.map_text.length > MAP_TEXT_MAX) return `map_text over ${MAP_TEXT_MAX} chars`;
  if (prefixLen + b.map_text.length > MAP_TEXT_MAX) return `prefix_text + map_text over ${MAP_TEXT_MAX} chars`;
  if (b.timeout_sec != null && (!Number.isInteger(b.timeout_sec) || b.timeout_sec <= 0)) return 'timeout_sec must be a positive integer';
  if (b.system_mode != null && !JUDGE_SYSTEM_MODES.includes(b.system_mode)) return `system_mode must be one of ${JUDGE_SYSTEM_MODES.join(', ')}`;
  if (typeof b.map_hash !== 'string' || !b.map_hash) return 'map_hash missing';
  if (!Number.isInteger(b.prompt_rev)) return 'prompt_rev must be an integer';
  if (b.host_notes != null && (!Array.isArray(b.host_notes) || b.host_notes.some((s) => typeof s !== 'string'))) return 'host_notes must be strings';
  if (b.farm_snapshot !== undefined && b.farm_snapshot !== null) {
    if (b.kind !== 'farm_plan') return 'farm_snapshot is only allowed for kind farm_plan';
    if (typeof b.farm_snapshot !== 'object' || Array.isArray(b.farm_snapshot)) return 'farm_snapshot must be an object';
    if (Buffer.byteLength(JSON.stringify(b.farm_snapshot), 'utf8') > FARM_SNAPSHOT_MAX) return `farm_snapshot over ${FARM_SNAPSHOT_MAX} bytes`;
  }
  if (b.retry_note !== undefined && b.retry_note !== null) {
    if (typeof b.retry_note !== 'string') return 'retry_note must be a string';
    if (b.retry_note.length > RETRY_NOTE_MAX) return `retry_note over ${RETRY_NOTE_MAX} chars`;
  }
  return null;
}

// Extracts the single strict JSON object from a reply text (matching Core AIBaseAreaRules.Object).
function balanced(t, i) {
  let depth = 0, str = false;
  for (let j = i; j < t.length; j++) {
    const c = t[j];
    if (str) { if (c === '\\') j++; else if (c === '"') str = false; continue; }
    if (c === '"') str = true;
    else if (c === '{') depth++;
    else if (c === '}' && --depth === 0) return j;
  }
  return -1;
}
function wellFormed(t, p) {
  const skip = (q) => { while (q < t.length && /\s/.test(t[q])) q++; return q; };
  const str = (q) => { q++; while (q < t.length) { const c = t[q]; if (c === '\\') { q += 2; continue; } if (c === '"') return q + 1; if (c < ' ' && c !== '\t') return -1; q++; } return -1; };
  const value = (q) => {
    q = skip(q);
    if (q >= t.length) return -1;
    const c = t[q];
    if (c === '{' || c === '[') {
      const close = c === '{' ? '}' : ']'; q = skip(q + 1);
      if (q < t.length && t[q] === close) return q + 1;
      for (;;) {
        if (c === '{') {
          q = skip(q);
          if (t[q] !== '"' || (q = str(q)) < 0) return -1;
          q = skip(q);
          if (t[q] !== ':') return -1;
          q++;
        }
        if ((q = value(q)) < 0) return -1;
        q = skip(q);
        if (q >= t.length) return -1;
        if (t[q] === ',') { q++; continue; }
        if (t[q] === close) return q + 1;
        return -1;
      }
    }
    if (c === '"') return str(q);
    for (const w of ['true', 'false', 'null']) if (t.startsWith(w, q)) return q + w.length;
    const s = q;
    if (t[q] === '-') q++;
    while (q < t.length && /[0-9.eE+-]/.test(t[q])) q++;
    return q > s && /[0-9]/.test(t[q - 1]) ? q : -1;
  };
  const e = value(p);
  return e < 0 ? -1 : skip(e);
}
const tabsInStrings = (s) => { let o = '', str = false; for (let i = 0; i < s.length; i++) { const c = s[i]; if (str && c === '\\') { o += c + (s[i + 1] ?? ''); i++; continue; } if (c === '"') str = !str; o += str && c === '\t' ? '\\t' : c; } return o; };
export function oneObject(raw) {
  const t = String(raw ?? '');
  if (!t.trim()) return { obj: null, why: '빈 답' };
  let whole = 0, found = null, broken = false;
  for (let i = 0; i < t.length; i++) {
    if (t[i] !== '{') continue;
    const end = balanced(t, i);
    if (end < 0) continue;
    const s = t.slice(i, end + 1);
    if (wellFormed(s, 0) === s.length) { whole++; found = s; i = end; } else broken = true;
  }
  if (whole > 1) return { obj: null, why: 'JSON 객체가 둘 이상' };
  if (whole === 0) return { obj: null, why: broken ? 'JSON 문법이 틀림' : 'JSON 객체가 아님' };
  try { return { obj: JSON.parse(tabsInStrings(found)), why: '' }; } catch (e) { return { obj: null, why: `JSON 값을 읽지 못함 (${String(e.message).slice(0, 60)})` }; }
}

// deps from bridge.mjs: member table, config, llm table, call(member, sys, turn, {timeoutSec, ...}), llm, game, itemNames, home, aiPlayers, busy set, preflight, judge log.
export function createJudge({ MEMBERS, cfg, table = null, call, llm = null, game = null, itemNames = null, home = null, aiPlayers = null, busy, preflight, log }) {
  return async function judge(body, recvAt = Date.now(), aborted = () => false, signal = null) {
    const member = body?.member || 'claude';
    if (!Object.hasOwn(MEMBERS, member)) return errUnknownMember(MEMBERS);
    const why = checkRequest(body);
    if (why) return bad(why);
    const key = `judge:${body.world}`;
    if (busy.has(key)) { log({ kind: body.kind, member, world: body.world, ok: false, error: 'busy', map_hash: body.map_hash }); return errBusy(); }
    busy.add(key);
    const echo = { kind: body.kind, world: body.world, base: { id: body.base.id ?? 'base', x: body.base.x, y: body.base.y }, map_hash: body.map_hash, prompt_rev: body.prompt_rev };
    let timer;
    try {
      if (body.kind === 'farm_plan' && body.farm_snapshot && typeof body.farm_snapshot === 'object' && !Array.isArray(body.farm_snapshot)) {
        const fr = await runFarmJudge({
          body, member, cfg, table, llm, call, game, itemNames, home,
          aiPlayers: aiPlayers ?? cfg?.aiPlayers ?? '',
          preflight, recvAt, oneObjectFn: oneObject,
          aborted, signal,
        });
        if (fr.preflightError) return fr.preflightError;
        const ms = Date.now() - recvAt;
        const text = String(fr.raw || '');
        const logText = String(fr.logRaw ?? text);
        const tooLong = text.length > RAW_LIMIT;
        const error = fr.error || (tooLong ? 'too_long' : null);
        const detail = error === 'too_long' ? `answer ${text.length} chars > ${RAW_LIMIT}` : (error ? fr.detail : null);
        const usage = normUsage(fr.usage);
        const out = {
          ok: !error, member, cli: fr.cli, model: fr.model, effort: fr.effort, ms, ...echo,
          answer: error ? null : fr.answer, raw: tooLong ? '' : text, error, detail,
          prompt_chars: fr.promptChars || 0, answer_chars: fr.answerChars || text.length, usage,
        };
        log({
          ...echo, member, cli: fr.cli, way: fr.way, model: fr.model, effort: fr.effort, ok: out.ok, error, detail: out.detail, ms,
          gone: aborted() || undefined, farm_multiturn: true, rounds: fr.rounds, tool_calls: fr.toolCalls,
          tool_call_names: Array.isArray(fr.toolCallNames) ? fr.toolCallNames : [],
          has_expand: Boolean(!error && fr.answer?.expand),
          prompt_chars: out.prompt_chars, answer_chars: out.answer_chars, usage, host_notes: body.host_notes,
          raw: logText.slice(0, LOG_RAW_MAX), raw_cut: logText.length > LOG_RAW_MAX || undefined,
          ...(fr.detailRaw ? { detail_raw: fr.detailRaw } : {}),
        });
        return { status: 200, out };
      }
      const { timeoutSec: maxTimeoutSec, effort } = judgeCfg(body.kind, member, cfg, table);
      const timeoutSec = resolveTimeoutSec(body.timeout_sec, maxTimeoutSec);
      const sysMode = body.system_mode || 'default';
      const sys = sysMode === 'base_plan_tools' ? JUDGE_SYS_BASE_PLAN_TOOLS : JUDGE_SYS;
      const turnPrefix = typeof body.prefix_text === 'string' ? body.prefix_text : '';
      const m = await preflight.check(member);
      const cli = MEMBERS[member].cli;
      if (!m.found) return errSpawn(cli, m);
      if (!m.login) return errLogin(m);
      if (!m.subscriptionOk) return errAuth(cli, m);
      const turn = body.map_text;
      const callOpts = {
        timeoutSec,
        tag: `judge:${member}`,
        noSeed: true,
        ...(effort ? { effort } : {}),
        ...(turnPrefix ? { turnPrefix } : {}),
        ...(body.map_hash ? { cacheKeyHint: body.map_hash } : {}),
      };
      const req = call(member, sys, turn, callOpts);
      // Backup timeout past the LLM layer's 2 s child-close grace so the layer's own timeout resolves first.
      const limit = new Promise((res) => { timer = setTimeout(() => res({ ok: false, text: '', ms: timeoutSec * 1000, detail: `judge timeout after ${timeoutSec} s` }), timeoutSec * 1000 + 3000); });
      const r = (await Promise.race([Promise.resolve(req).catch((e) => ({ ok: false, text: '', ms: 0, detail: String(e?.message || e) })), limit])) || { ok: false, text: '', detail: 'no result' };
      clearTimeout(timer);
      const ms = Date.now() - recvAt;
      const text = String(r.text || '');
      const tooLong = text.length > RAW_LIMIT;
      const parsed = r.ok && !tooLong ? oneObject(text) : { obj: null, why: '' };
      const error = !r.ok ? cliErr(r.detail || '', r.error) : tooLong ? 'too_long' : parsed.obj ? null : 'parse';
      const errWhy = error === 'too_long' ? `answer ${text.length} chars > ${RAW_LIMIT}`
        : r.ok ? parsed.why : String(r.detail || '').slice(0, 300);
      const usage = normUsage(r.usage);
      const out = {
        ok: !error, member, cli, model: r.model, effort: r.effort ?? effort, ms, ...echo,
        answer: error ? null : parsed.obj, raw: tooLong ? '' : text, error,
        detail: error ? errWhy : null,
        prompt_chars: sys.length + turnPrefix.length + turn.length, answer_chars: String(r.text || '').length, usage,
      };
      log({ ...echo, member, cli, model: r.model, effort: r.effort ?? effort, ok: out.ok, error, detail: out.detail, ms, gone: aborted() || undefined, prompt_chars: out.prompt_chars,
        answer_chars: out.answer_chars, usage, host_notes: body.host_notes, raw: text.slice(0, LOG_RAW_MAX), raw_cut: text.length > LOG_RAW_MAX || undefined,
        ...(turnPrefix ? { prefix_chars: turnPrefix.length } : {}),
        ...(sysMode !== 'default' ? { system_mode: sysMode } : {}),
        ...(body.timeout_sec != null ? { timeout_sec: timeoutSec } : {}),
        ...(r.detail_raw ? { detail_raw: r.detail_raw } : {}) });
      return { status: 200, out };
    } finally {
      clearTimeout(timer);
      busy.delete(key);
    }
  };
}
