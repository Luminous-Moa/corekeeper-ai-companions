// anthropic-api.mjs — one Messages API call with the official SDK (pinned in Tools/ai-bridge-setup), no retry.
// The brief is the one system block and carries the only cache point (5 minute TTL); the turn is the one user message;
// thinking adaptive, effort as the table gives it. A refusal is a failure (no fallback model). The client is made
// with every credential and address given in code, so nothing of the environment (ANTHROPIC_AUTH_TOKEN, a profile,
// ANTHROPIC_BASE_URL, ANTHROPIC_CUSTOM_HEADERS) chooses where, as whom or with what the call goes; its logging and
// tracing are off.
import { loadSdk, fromThrown, before, limits, noEnvHeaders } from './api-common.mjs';
import { result } from './result.mjs';
import { SETUP_DIR } from './home.mjs';

export const BASE_URL = 'https://api.anthropic.com';
export const MAX_TOKENS = 16000;
const WHO = 'Anthropic API', KEY_CMD = 'setup.cmd key anthropic';

// The request body (exported for the tests).
export function body({ model, effort, system, turn, turnPrefix = '', session = null }) {
  const ttl = session?.cacheTtl === '1h' ? { ttl: '1h' } : {};
  const cacheCtrl = { type: 'ephemeral', ...ttl };
  const history = Array.isArray(session?.messages) ? session.messages.filter((m) => m && (m.role === 'user' || m.role === 'assistant') && typeof m.content === 'string') : [];
  let messages;
  if (history.length) {
    messages = history.map((m, idx) => (idx === history.length - 1
      ? { role: m.role, content: [{ type: 'text', text: m.content, cache_control: cacheCtrl }] }
      : { role: m.role, content: m.content }));
    messages.push({ role: 'user', content: turn });
  } else {
    const content = turnPrefix
      ? [
        { type: 'text', text: turnPrefix, cache_control: cacheCtrl },
        { type: 'text', text: turn },
      ]
      : turn;
    messages = [{ role: 'user', content }];
  }
  return {
    model, max_tokens: MAX_TOKENS,
    system: [{ type: 'text', text: system, cache_control: cacheCtrl }],
    messages,
    thinking: { type: 'adaptive' },
    ...(effort ? { output_config: { effort } } : {}),
  };
}

export function client(Client, key, fetch) {
  return new Client({
    apiKey: key, authToken: null, baseURL: BASE_URL, maxRetries: 0,
    logLevel: 'off', openTelemetry: { traces: false, propagation: false }, defaultHeaders: noEnvHeaders('ANTHROPIC_CUSTOM_HEADERS'),
    ...(fetch ? { fetch } : {}),
  });
}

// usage in the layer's form: input = the whole prompt (cache reads and writes included).
export function usageOf(u) {
  if (!u) return null;
  const n = (x) => Number(x) || 0;
  const cached = n(u.cache_read_input_tokens), write = n(u.cache_creation_input_tokens);
  return { input: n(u.input_tokens) + cached + write, cached, cache_write: write, output: n(u.output_tokens), reasoning: null };
}

// Whether a call could be made now (no request): the SDK is installed and the key is there.
export async function ready({ key, cliDir = SETUP_DIR } = {}) {
  const bad = before({ Client: await loadSdk('@anthropic-ai/sdk', cliDir), key, timeoutMs: 1, who: WHO, keyCmd: KEY_CMD, envVar: 'ANTHROPIC_CUSTOM_HEADERS' });
  return bad ? { ok: false, error: bad.error, detail: bad.detail } : { ok: true, error: null, detail: '' };
}

// One call. Resolves {ok, text, usage, error, detail, detail_raw}; never throws. fetch: tests only.
export async function call({ model, effort, system, turn, turnPrefix = '', session = null, timeoutMs, signal, key, cliDir = SETUP_DIR, fetch } = {}) {
  const Client = await loadSdk('@anthropic-ai/sdk', cliDir);
  const bad = before({ Client, key, timeoutMs, who: WHO, keyCmd: KEY_CMD, envVar: 'ANTHROPIC_CUSTOM_HEADERS' });
  if (bad) return result(bad, key);
  const lim = limits(timeoutMs, signal);
  let m;
  try {
    m = await client(Client, key, fetch).messages.create(body({ model, effort, system, turn, turnPrefix, session }), { signal: lim.signal, timeout: timeoutMs });
  } catch (e) {
    return result(fromThrown(e, { who: WHO, keyCmd: KEY_CMD, Client, timedOut: lim.timedOut(), aborted: lim.aborted() }), key);
  }
  const usage = usageOf(m?.usage);
  if (m?.stop_reason === 'refusal') {
    const why = m.stop_details?.category ? ` (${m.stop_details.category})` : '';
    return { ...result({ error: 'refusal', detail: `refusal: 모델이 이 판단을 거절함${why}`, raw: JSON.stringify(m.stop_details ?? null) }, key), usage };
  }
  const text = (m?.content || []).filter((b) => b?.type === 'text').map((b) => b.text).join('');
  if (!text.trim()) return { ...result({ error: 'empty', detail: `empty: ${WHO} 답이 비어 있음`, raw: `stop_reason ${m?.stop_reason}` }, key), usage };
  return result({ text, usage }, key);
}
