// result.mjs — one call's result as every way gives it back to index.mjs: ok, the answer, usage, the layer's error
// word, a detail line the bridge's cliErr() reads (timeout / not logged in / usage limit / other, at most 120
// characters) and a raw tail for the bridge's own logs (at most 600). Secrets are masked before anything is cut.
import { redact } from './secrets.mjs';

export const DETAIL_MAX = 120, RAW_MAX = 600;

export const validMs = (ms) => typeof ms === 'number' && Number.isFinite(ms) && ms > 0;
const clip = (s, n) => (s.length > n ? s.slice(0, n - 1) + '…' : s);

// One call's result (index.mjs adds ms, way, model, effort). key: the secret the call had, masked in both texts.
export function result({ text = '', usage = null, error = null, detail = '', raw = '' }, key) {
  const hide = (s) => redact(String(s || ''), key ? [key] : []).replace(/\s+/g, ' ').trim();
  return { ok: !error, text: error ? '' : text, usage, error, detail: error ? clip(hide(detail), DETAIL_MAX) : '', detail_raw: error ? clip(hide(raw), RAW_MAX) : '' };
}

// The last n characters of s with the secrets masked first (masking after the cut would miss a cut-through secret).
export const tail = (s, n, values = []) => redact(String(s || ''), values).slice(-n);

// A CLI child that did not end on its own (run.mjs) as {error, detail, raw}; null when it did. who: the CLI's name,
// values: the secrets the child had.
export function runFailure(r, who, values = []) {
  if (r.spawnError) return { error: 'spawn', detail: `spawn: ${who} 실행 실패`, raw: tail(r.spawnError, RAW_MAX, values) };
  if (r.timedOut) return { error: 'timeout', detail: `timeout: ${who} 시간 넘김`, raw: tail(r.err, RAW_MAX, values) };
  if (r.aborted) return { error: 'aborted', detail: 'aborted: 호출이 취소됨', raw: '' };
  return null;
}
