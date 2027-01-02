// gemini-api.mjs — one generateContent call through Node's built-in fetch (no external SDK, no retry).
// The brief is systemInstruction and the turn (or multi-turn session.messages) is contents; thinkingConfig.thinkingLevel
// carries effort. Implicit caching is automatic on Gemini 2.5+/4 models (no explicit cache creation call).
// Credentials and endpoint are passed directly in code so environment variables (GEMINI_API_KEY, GOOGLE_API_KEY) never
// influence the request; the key is sent in the x-goog-api-key header (never in the URL) and masked in all error text.
import { result, badLimit, BAD_LIMIT } from './result.mjs';

export const BASE_URL = 'https://generativelanguage.googleapis.com/v1beta';
const WHO = 'Gemini API', KEY_CMD = 'setup.cmd key gemini';
const REFUSAL_REASONS = new Set(['SAFETY', 'RECITATION', 'PROHIBITED_CONTENT', 'SPII', 'BLOCKLIST', 'IMAGE_SAFETY']);

export const endpoint = (model) => `${BASE_URL}/models/${encodeURIComponent(model)}:generateContent`;

// The request body (exported for the tests).
export function body({ effort, system, turn, turnPrefix = '', session = null, responseMimeType = '' }) {
  const history = Array.isArray(session?.messages)
    ? session.messages.filter((m) => m && (m.role === 'user' || m.role === 'assistant')
      && (typeof m.content === 'string' || (m.role === 'assistant' && Array.isArray(m.parts) && m.parts.length > 0)))
    : [];
  let contents;
  if (history.length) {
    const effectiveTurn = turnPrefix ? `${turnPrefix}\n\n${turn}` : turn;
    contents = [
      ...history.map((m) => (m.role === 'assistant'
        ? { role: 'model', parts: (Array.isArray(m.parts) && m.parts.length) ? m.parts : [{ text: m.content }] }
        : { role: 'user', parts: [{ text: m.content }] })),
      { role: 'user', parts: [{ text: effectiveTurn }] },
    ];
  } else {
    contents = [{
      role: 'user',
      parts: turnPrefix ? [{ text: turnPrefix }, { text: turn }] : [{ text: turn }],
    }];
  }
  return {
    ...(system ? { systemInstruction: { parts: [{ text: system }] } } : {}),
    contents,
    ...(effort || responseMimeType ? {
      generationConfig: {
        ...(effort ? { thinkingConfig: { thinkingLevel: effort } } : {}),
        ...(responseMimeType ? { responseMimeType } : {}),
      },
    } : {}),
  };
}

// usage in the layer's form. input is promptTokenCount (includes cachedContentTokenCount); cache_write is 0 (implicit cache).
// output includes thoughtsTokenCount (reasoning) to match Anthropic/OpenAI output-token semantics.
export function usageOf(u) {
  if (!u) return null;
  const n = (x) => Number(x) || 0;
  const reasoning = n(u.thoughtsTokenCount);
  return {
    input: n(u.promptTokenCount),
    cached: n(u.cachedContentTokenCount),
    cache_write: 0,
    output: n(u.candidatesTokenCount) + reasoning,
    reasoning,
  };
}

// Excludes thought parts (thought: true) so internal reasoning never mixes into answer text.
const textOf = (r) => {
  const parts = r?.candidates?.[0]?.content?.parts;
  if (!Array.isArray(parts)) return '';
  return parts
    .filter((p) => p && p.thought !== true && typeof p.text === 'string')
    .map((p) => p.text)
    .join('');
};

// Whether a call could be made now (no request, no external SDK): the key is there.
export async function ready({ key } = {}) {
  if (typeof key !== 'string' || !key) return { ok: false, error: 'login', detail: `not logged in: ${WHO} 키 없음 — ${KEY_CMD}` };
  return { ok: true, error: null, detail: '' };
}

function classifyHttpError(status, statusText, rawText) {
  let j = null;
  try { j = rawText ? JSON.parse(rawText) : null; } catch { /* plain text error body */ }
  const errMsg = j?.error?.message || rawText || statusText || '';
  const errStatus = j?.error?.status || '';
  const errReason = Array.isArray(j?.error?.details) ? (j.error.details.find((d) => d?.reason)?.reason || '') : '';
  const raw = `HTTP ${status}${errStatus ? ` ${errStatus}` : ''}: ${errMsg}`.trim();
  const isInvalidKey = status === 401 || status === 403
    || (status === 400 && (errReason === 'API_KEY_INVALID' || /API_KEY_INVALID|API key not valid/i.test(raw)));
  if (isInvalidKey) return { error: 'login', detail: `not logged in: ${WHO} 키가 거절됨 — ${KEY_CMD}`, raw };
  if (status === 402) return { error: 'limit', detail: `usage limit: ${WHO} 결제·크레딧 한도`, raw };
  if (status === 429) return { error: 'limit', detail: `usage limit: ${WHO} 사용 한도에 걸림`, raw };
  return { error: 'server', detail: `server error: ${WHO} 오류(${status}${errStatus ? ` ${errStatus}` : ''})`, raw };
}

// One call. Resolves {ok, text, usage, error, detail, detail_raw}; never throws. fetch: tests only.
export async function call({ model, effort, system, turn, turnPrefix = '', session = null, responseMimeType = '', timeoutMs, signal, key, fetch: fetchFn = globalThis.fetch } = {}) {
  if (badLimit(timeoutMs)) return result({ error: 'spawn', detail: `spawn: ${BAD_LIMIT}` }, key);
  if (typeof key !== 'string' || !key) return result({ error: 'login', detail: `not logged in: ${WHO} 키 없음 — ${KEY_CMD}` }, key);
  if (typeof fetchFn !== 'function') return result({ error: 'spawn', detail: `spawn: ${WHO} fetch 없음` }, key);
  const ac = new AbortController();
  let timedOut = false;
  const timer = timeoutMs === undefined ? null : setTimeout(() => {
    timedOut = true;
    ac.abort(new DOMException('The operation was aborted due to timeout', 'TimeoutError'));
  }, Math.min(timeoutMs, 2147483647));
  const sig = signal ? AbortSignal.any([ac.signal, signal]) : ac.signal;
  let res, rawText;
  try {
    res = await fetchFn(endpoint(model), {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'x-goog-api-key': key },
      body: JSON.stringify(body({ effort, system, turn, turnPrefix, session, responseMimeType })),
      redirect: 'error',
      signal: sig,
    });
    rawText = await res.text();
  } catch (e) {
    const raw = `${e?.name || 'Error'}${e?.cause?.code ? ` (${e.cause.code})` : ''}: ${e?.message || e}`;
    if (timedOut && !signal?.aborted) return result({ error: 'timeout', detail: `timeout: ${WHO} 시간 넘김`, raw }, key);
    if (signal?.aborted) return result({ error: 'aborted', detail: 'aborted: 호출이 취소됨', raw }, key);
    return result({ error: 'server', detail: `server error: ${WHO}에 닿지 못함`, raw }, key);
  } finally {
    clearTimeout(timer);
  }
  if (!res.ok) return result(classifyHttpError(res.status, res.statusText, rawText), key);
  let j;
  try {
    j = JSON.parse(rawText);
  } catch {
    return result({ error: 'server', detail: `server error: ${WHO} 응답 JSON 오류`, raw: rawText }, key);
  }
  const usage = usageOf(j?.usageMetadata);
  const blockReason = j?.promptFeedback?.blockReason;
  if (blockReason) {
    return { ...result({ error: 'refusal', detail: `refusal: 모델이 이 판단을 거절함 (${blockReason})`, raw: JSON.stringify(j.promptFeedback) }, key), usage };
  }
  const cand = j?.candidates?.[0];
  const finishReason = cand?.finishReason;
  if (REFUSAL_REASONS.has(finishReason)) {
    return { ...result({ error: 'refusal', detail: `refusal: 모델이 이 판단을 거절함 (${finishReason})`, raw: JSON.stringify({ finishReason, safetyRatings: cand?.safetyRatings ?? null }) }, key), usage };
  }
  const text = textOf(j);
  if (finishReason !== 'STOP') {
    const reasonTag = finishReason || 'none';
    if (!text.trim()) {
      return { ...result({ error: 'empty', detail: `empty: ${WHO} 답이 비어 있음`, raw: `finishReason ${reasonTag}` }, key), usage };
    }
    return { ...result({ error: 'server', detail: `server error: ${WHO} 응답이 중간에 끊김 (${reasonTag})`, raw: `finishReason ${reasonTag}: ${text}` }, key), usage };
  }
  if (!text.trim()) {
    return { ...result({ error: 'empty', detail: `empty: ${WHO} 답이 비어 있음`, raw: `finishReason ${finishReason}` }, key), usage };
  }
  const rawParts = Array.isArray(cand?.content?.parts) && cand.content.parts.length ? cand.content.parts : null;
  return { ...result({ text, usage }, key), ...(rawParts ? { raw_parts: rawParts } : {}) };
}
