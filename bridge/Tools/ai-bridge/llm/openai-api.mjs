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

// The request body (exported for the tests and for verify).
export function body({ model, effort, system, turn, turnPrefix = '', cacheKeyHint = '' }) {
  const userContent = turnPrefix
    ? [
      { type: 'input_text', text: turnPrefix, prompt_cache_breakpoint: { mode: 'explicit' } },
      { type: 'input_text', text: turn },
    ]
    : [{ type: 'input_text', text: turn }];
  return {
    model, store: false,
    input: [
      { role: 'developer', content: [{ type: 'input_text', text: system, prompt_cache_breakpoint: { mode: 'explicit' } }] },
      { role: 'user', content: userContent },
    ],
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
export async function call({ model, effort, system, turn, turnPrefix = '', cacheKeyHint = '', timeoutMs, signal, key, cliDir = SETUP_DIR, fetch } = {}) {
  const Client = await loadSdk('openai', cliDir);
  const bad = before({ Client, key, timeoutMs, who: WHO, keyCmd: KEY_CMD, envVar: 'OPENAI_CUSTOM_HEADERS' });
  if (bad) return result(bad, key);
  const lim = limits(timeoutMs, signal);
  let r;
  try {
    r = await client(Client, key, fetch).responses.create(body({ model, effort, system, turn, turnPrefix, cacheKeyHint }), { signal: lim.signal, timeout: timeoutMs });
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
