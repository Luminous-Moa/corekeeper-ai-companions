// openai-api.mjs — one Responses API call with the official SDK (pinned in Tools/ai-bridge-setup), no retry, nothing
// stored on the server. The brief is the developer message and carries the only explicit cache point (top-level
// instructions cannot hold one); the turn is the one user message. A refusal is a failure. The client is made with
// every credential and address given in code (OPENAI_BASE_URL, OPENAI_ORG_ID, OPENAI_PROJECT_ID, OPENAI_ADMIN_KEY and
// the headers of OPENAI_CUSTOM_HEADERS in the environment are not used); its logging is off.
import crypto from 'node:crypto';
import { loadSdk, fromThrown, before, limits, noEnvHeaders } from './api-common.mjs';
import { result } from './result.mjs';
import { SETUP_DIR } from './home.mjs';

export const BASE_URL = 'https://api.openai.com/v1';
const WHO = 'OpenAI API', KEY_CMD = 'setup.cmd key openai';

export const cacheKey = (system, turnPrefix = '', cacheKeyHint = '') => {
  const src = turnPrefix || cacheKeyHint ? `${system}\0${turnPrefix}\0${cacheKeyHint}` : system;
  return 'ckai-' + crypto.createHash('sha256').update(src, 'utf8').digest('hex').slice(0, 16);
};

// The request body (exported for the tests).
// With `mode: 'explicit'`, OpenAI disables implicit caching and writes up to 4 explicit breakpoints per request:
// stateless calls keep 1 breakpoint on `developer` (2 with `turnPrefix`), while persistent multi-turn sessions also mark
// the current user turn so each newly sent turn is cached immediately instead of being billed uncached now + cache-write next turn.
export function body({ model, effort, system, turn, turnPrefix = '', cacheKeyHint = '', session = null }) {
  const history = Array.isArray(session?.messages)
    ? session.messages.filter((m) => m && (m.role === 'user' || m.role === 'assistant') && typeof m.content === 'string')
    : [];
  const persistSession = Boolean(session?.persist || history.length);
  const bp = { prompt_cache_breakpoint: { mode: 'explicit' } };
  let input;
  if (history.length) {
    let lastUserIdx = -1;
    for (let i = history.length - 1; i >= 0; i--) {
      if (history[i].role === 'user') { lastUserIdx = i; break; }
    }
    const priorItems = history.map((m, idx) => (m.role === 'user'
      ? {
        role: 'user',
        content: [{
          type: 'input_text',
          text: m.content,
          ...(idx === lastUserIdx ? bp : {}),
        }],
      }
      : { role: 'assistant', content: m.content }));
    const effectiveTurn = turnPrefix ? `${turnPrefix}\n\n${turn}` : turn;
    input = [
      { role: 'developer', content: [{ type: 'input_text', text: system, ...bp }] },
      ...priorItems,
      { role: 'user', content: [{ type: 'input_text', text: effectiveTurn, ...bp }] },
    ];
  } else {
    const turnItem = persistSession ? { type: 'input_text', text: turn, ...bp } : { type: 'input_text', text: turn };
    const userContent = turnPrefix
      ? [
        { type: 'input_text', text: turnPrefix, ...bp },
        turnItem,
      ]
      : [turnItem];
    input = [
      { role: 'developer', content: [{ type: 'input_text', text: system, ...bp }] },
      { role: 'user', content: userContent },
    ];
  }
  return {
    model, store: false,
    input,
    ...(effort ? { reasoning: { effort } } : {}),
    prompt_cache_options: { mode: 'explicit', ttl: '30m' },
    prompt_cache_key: cacheKey(system, turnPrefix, cacheKeyHint),
  };
}

export function client(Client, key, fetch) {
  return new Client({
    apiKey: key, adminAPIKey: null, organization: null, project: null, baseURL: BASE_URL, maxRetries: 0, logLevel: 'off',
    defaultHeaders: noEnvHeaders('OPENAI_CUSTOM_HEADERS'),
    ...(fetch ? { fetch } : {}),
  });
}

// usage in the layer's form. input is the API's input_tokens as it is.
export function usageOf(u) {
  if (!u) return null;
  const n = (x) => Number(x) || 0;
  return {
    input: n(u.input_tokens), cached: n(u.input_tokens_details?.cached_tokens), cache_write: n(u.input_tokens_details?.cache_write_tokens),
    output: n(u.output_tokens), reasoning: n(u.output_tokens_details?.reasoning_tokens),
  };
}

const textOf = (r) => {
  if (typeof r?.output_text === 'string' && r.output_text) return r.output_text;
  return (r?.output || []).filter((o) => o?.type === 'message').flatMap((o) => o.content || []).filter((c) => c?.type === 'output_text').map((c) => c.text).join('');
};
const refusalOf = (r) => (r?.output || []).filter((o) => o?.type === 'message').flatMap((o) => o.content || []).find((c) => c?.type === 'refusal') || null;

// Whether a call could be made now (no request): the SDK is installed and the key is there.
export async function ready({ key, cliDir = SETUP_DIR } = {}) {
  const bad = before({ Client: await loadSdk('openai', cliDir), key, timeoutMs: 1, who: WHO, keyCmd: KEY_CMD, envVar: 'OPENAI_CUSTOM_HEADERS' });
  return bad ? { ok: false, error: bad.error, detail: bad.detail } : { ok: true, error: null, detail: '' };
}

// One call. Resolves {ok, text, usage, error, detail, detail_raw}; never throws. fetch: tests only.
export async function call({ model, effort, system, turn, turnPrefix = '', cacheKeyHint = '', session = null, timeoutMs, signal, key, cliDir = SETUP_DIR, fetch } = {}) {
  const Client = await loadSdk('openai', cliDir);
  const bad = before({ Client, key, timeoutMs, who: WHO, keyCmd: KEY_CMD, envVar: 'OPENAI_CUSTOM_HEADERS' });
  if (bad) return result(bad, key);
  const lim = limits(timeoutMs, signal);
  let r;
  try {
    r = await client(Client, key, fetch).responses.create(body({ model, effort, system, turn, turnPrefix, cacheKeyHint, session }), { signal: lim.signal, timeout: timeoutMs });
  } catch (e) {
    return result(fromThrown(e, { who: WHO, keyCmd: KEY_CMD, Client, timedOut: lim.timedOut(), aborted: lim.aborted() }), key);
  }
  const usage = usageOf(r?.usage);
  const refusal = refusalOf(r);
  if (refusal) return { ...result({ error: 'refusal', detail: 'refusal: 모델이 이 판단을 거절함', raw: String(refusal.refusal || '') }, key), usage };
  if (r?.status === 'failed' || r?.error) return { ...result({ error: 'server', detail: `server error: ${WHO} 응답 실패`, raw: JSON.stringify(r?.error ?? r?.status) }, key), usage };
  const text = textOf(r);
  if (!text.trim()) return { ...result({ error: 'empty', detail: `empty: ${WHO} 답이 비어 있음`, raw: `status ${r?.status} ${JSON.stringify(r?.incomplete_details ?? null)}` }, key), usage };
  return result({ text, usage }, key);
}
