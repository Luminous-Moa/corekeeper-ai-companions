// api-common.mjs — what the two API ways share: loading a pinned SDK from the setup folder's node_modules (a copy in a
// folder above does not count), the checks before a request, the time limit joined with the caller's signal, and a
// thrown SDK error turned into the layer's error word.
import path from 'node:path';
import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';
import { SETUP_DIR, insideSetup } from './home.mjs';
import { badLimit, BAD_LIMIT } from './result.mjs';

const loaded = new Map();
// The SDK's client class from <cliDir>/node_modules, or null when it is not installed there.
export async function loadSdk(pkg, cliDir = SETUP_DIR) {
  const key = `${cliDir}|${pkg}`;
  if (loaded.has(key)) return loaded.get(key);
  let Client = null;
  try {
    const file = createRequire(path.join(cliDir, 'package.json')).resolve(pkg);
    if (!insideSetup(file, cliDir)) throw new Error('outside the setup folder');
    const m = await import(pathToFileURL(file).href);
    const d = m.default;
    Client = [d?.default, d, m.OpenAI, m.Anthropic].find((c) => typeof c === 'function' && typeof c.APIError === 'function') || null;
  } catch { Client = null; }
  loaded.set(key, Client);
  return Client;
}

// A thrown SDK error (or an aborted call) as {error, detail, raw}. who: 'Anthropic API' / 'OpenAI API'; keyCmd: the
// setup command that stores the key.
export function fromThrown(e, { who, keyCmd, Client, timedOut, aborted }) {
  const raw = `${e?.name || 'Error'}${e?.status ? ` ${e.status}` : ''}: ${e?.message || e}`;
  if (timedOut || (Client?.APIConnectionTimeoutError && e instanceof Client.APIConnectionTimeoutError)) return { error: 'timeout', detail: `timeout: ${who} 시간 넘김`, raw };
  if (aborted || (Client?.APIUserAbortError && e instanceof Client.APIUserAbortError)) return { error: 'aborted', detail: 'aborted: 호출이 취소됨', raw };
  const s = Number(e?.status) || 0;
  if (s === 401 || s === 403) return { error: 'login', detail: `not logged in: ${who} 키가 거절됨 — ${keyCmd}`, raw };
  if (s === 402) return { error: 'limit', detail: `usage limit: ${who} 결제·크레딧 한도`, raw };
  if (s === 429) return { error: 'limit', detail: `usage limit: ${who} 사용 한도에 걸림`, raw };
  if (s) return { error: 'server', detail: `server error: ${who} 오류(${s})`, raw };
  return { error: 'server', detail: `server error: ${who}에 닿지 못함`, raw };
}

// Checks before any request: a given time limit is usable, the environment's header variable (envVar) names no header the SDK
// sets itself, the SDK is installed, the key is there. null when all are.
export function before({ Client, key, timeoutMs, who, keyCmd, envVar }) {
  if (badLimit(timeoutMs)) return { error: 'spawn', detail: `spawn: ${BAD_LIMIT}` };
  const clash = envVar && envHeaderClash(envVar);
  if (clash) return { error: 'spawn', detail: `spawn: 환경변수 ${envVar}가 SDK 머리(${clash})를 바꿈 — 지우고 다시 시작` };
  if (!Client) return { error: 'spawn', detail: `spawn: ${who} SDK 없음 — setup.cmd init` };
  if (typeof key !== 'string' || !key) return { error: 'login', detail: `not logged in: ${who} 키 없음 — ${keyCmd}` };
  return null;
}

// The time limit (when the call has one; else the SDK's own) and the caller's signal as the SDK's request options; tells
// afterwards which one fired.
export function limits(timeoutMs, signal) {
  const t = timeoutMs === undefined ? null : AbortSignal.timeout(timeoutMs);
  const all = [t, signal].filter(Boolean);
  return {
    options: { ...(all.length ? { signal: AbortSignal.any(all) } : {}), ...(t ? { timeout: timeoutMs } : {}) },
    timedOut: () => !!t?.aborted && !signal?.aborted, aborted: () => !!signal?.aborted,
  };
}

const envHeaderNames = (name, env) => String(env[name] || '').split('\n').map((l) => (l.includes(':') ? l.slice(0, l.indexOf(':')).trim() : '')).filter(Boolean);
const SDK_HEADER = /^(authorization|x-api-key|anthropic-version|content-type|accept|user-agent|openai-organization|openai-project|x-stainless-.*)$/i;

// The first header the SDK sets itself that the variable names (null when none): nulling it would drop the SDK's own.
export const envHeaderClash = (name, env = process.env) => envHeaderNames(name, env).find((h) => SDK_HEADER.test(h)) || null;

// The headers an SDK would add from its *_CUSTOM_HEADERS variable ("Name: value" lines), each set to null: given as
// the client's defaultHeaders they take those headers out again, so nothing of the environment reaches the request.
// A variable that names one of the SDK's own headers is refused before any request (before(), envHeaderClash).
export function noEnvHeaders(name, env = process.env) {
  return Object.fromEntries(envHeaderNames(name, env).filter((h) => !SDK_HEADER.test(h)).map((h) => [h, null]));
}
