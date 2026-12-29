// decision-api.mjs — one multiple-choice question to a decision model through Node's built-in fetch (no SDK, no retry).
// system is the question's instructions, turn the text it is asked about and choices the answers to pick from
// ([{code, text}]). The answer comes back as the text a chat model would write: {"pick":"c3","why":"확률 0.71"}.
// Address and key are given in code; the key goes in a header and is masked in all error text.
import { fromThrown, limits } from './api-common.mjs';
import { result, badLimit, BAD_LIMIT } from './result.mjs';

export const SERVICES = {
  'gemini-decision': {
    who: 'Gemini 결정모델', secret: 'gemini_key', keyCmd: 'setup.cmd key gemini', url: 'https://generativelanguage.googleapis.com/v1beta/decisions',
    textField: 'input', headers: (key) => ({ 'x-goog-api-key': key }),
  },
  'liquid-decision': {
    who: 'Liquid 결정모델', secret: 'liquid_key', keyCmd: 'setup.cmd key liquid', url: 'https://api.liquid.ai/decisions/v1/systemone',
    textField: 'state', headers: (key) => ({ Authorization: `Bearer ${key}` }),
  },
  'celeris-decision': {
    who: 'Celeris 결정모델', secret: 'celeris_key', keyCmd: 'setup.cmd key celeris', url: 'https://inference.celeris.ai/celeris-1-decision/v1/decisions',
    textField: 'input', headers: (key) => ({ Authorization: `Bearer ${key}` }), shape: 'array',
  },
};

// The request body (exported for the tests).
export function body({ way, model, system, turn, choices }) {
  const S = SERVICES[way];
  if (S.shape === 'array') {
    return {
      model, [S.textField]: turn,
      questions: [{ name: 'm', type: 'choice', instructions: system, choices: choices.map((c) => ({ value: c.code, description: c.text })) }],
    };
  }
  return {
    model, [S.textField]: turn,
    questions: { m: { type: 'choice', instructions: system, criteria: Object.fromEntries(choices.map((c) => [c.code, c.text])) } },
  };
}

// Whether a call could be made now (no request): the key is there.
export function ready({ way, key } = {}) {
  const { who, keyCmd } = SERVICES[way];
  return typeof key === 'string' && key ? { ok: true, error: null, detail: '' } : { ok: false, error: 'login', detail: `not logged in: ${who} 키 없음 — ${keyCmd}` };
}

// One call. Resolves {ok, text, usage, error, detail, detail_raw}; never throws. usage is null: the services' form of it is not known.
export async function call({ way, model, system, turn, choices, timeoutMs, signal, key, fetch: fetchFn = globalThis.fetch } = {}) {
  const S = SERVICES[way];
  if (badLimit(timeoutMs)) return result({ error: 'spawn', detail: `spawn: ${BAD_LIMIT}` }, key);
  if (!Array.isArray(choices) || !choices.length) return result({ error: 'spawn', detail: `spawn: ${S.who}에 줄 선택지 없음` }, key);
  const r = ready({ way, key });
  if (!r.ok) return result(r, key);
  const lim = limits(timeoutMs, signal);
  const failed = (e) => result(fromThrown(e, { who: S.who, keyCmd: S.keyCmd, timedOut: lim.timedOut(), aborted: lim.aborted() }), key);
  let res, raw;
  try {
    res = await fetchFn(S.url, {
      method: 'POST', headers: { 'content-type': 'application/json', ...S.headers(key) }, body: JSON.stringify(body({ way, model, system, turn, choices })),
      redirect: 'error', ...(lim.options.signal ? { signal: lim.options.signal } : {}),
    });
    raw = await res.text();
  } catch (e) { return failed(e); }
  // Google answers a wrong key with 400 API_KEY_INVALID.
  if (!res.ok) return failed({ name: 'HTTP', status: res.status === 400 && /API_KEY_INVALID|API key not valid/i.test(raw) ? 401 : res.status, message: raw });
  let a;
  try {
    const j = JSON.parse(raw);
    if (S.shape === 'array') {
      const arr = Array.isArray(j?.answers) ? j.answers : [];
      a = arr.find((x) => x?.name === 'm') || arr[0];
    } else {
      a = j?.answers?.m;
    }
  } catch { return result({ error: 'server', detail: `server error: ${S.who} 응답 JSON 오류`, raw }, key); }
  if (typeof a?.choice !== 'string' || !a.choice) return result({ error: 'empty', detail: `empty: ${S.who} 답이 비어 있음`, raw }, key);
  const p = S.shape === 'array'
    ? (Array.isArray(a.probabilities) ? a.probabilities.find((x) => x?.value === a.choice)?.probability : undefined)
    : a.probabilities?.[a.choice];
  return result({ text: JSON.stringify({ pick: a.choice, why: Number.isFinite(p) ? `확률 ${p.toFixed(2)}` : '' }) }, key);
}
