// claude-cli.mjs — the claude way: the pinned Claude Code CLI in Tools/ai-bridge-setup/node_modules, run once per call
// with a configuration folder of its own (nothing of the PC's ~/.claude), the setup-token token in its environment
// only, the prompt cache at 5 minutes and every update path off. The brief goes in a file in the call's folder, the
// turn on stdin, both as they are. claudeEnv() is also what setup uses for setup-token / auth status / --version.
import fs from 'node:fs';
import path from 'node:path';
import { run } from './run.mjs';
import { result, validMs, runFailure, tail } from './result.mjs';
import { platformProblem, localNoProxy, SETUP_DIR } from './home.mjs';

export const BIN_REL = path.join('node_modules', '@anthropic-ai', 'claude-code', 'bin', 'claude.exe');
const SHELL_MAX = 1 << 20;   // a claude.exe this small is npm's placeholder: the postinstall did not link the real one
const LOGIN_CMD = 'setup.cmd login claude';

export const claudeBin = (cliDir = SETUP_DIR) => path.join(cliDir, BIN_REL);

// Whether the binary can run here and is real: null when it is, else the detail of a 'spawn' failure.
export function binProblem(bin, plat = process) {
  const f = [].concat(bin)[0];
  const p = platformProblem(plat);
  if (p) return p;
  if (!f || !fs.existsSync(f)) return 'spawn: claude 실행 파일 없음 — setup.cmd init';
  if (typeof bin === 'string' && fs.statSync(f).size < SHELL_MAX) return 'spawn: claude 실행 파일이 연결되지 않음 — setup.cmd init';
  return null;
}

// The variables a claude child gets on top of the whitelist.
export function claudeEnv({ home, token = null, withToken = true }) {
  return {
    CLAUDE_CONFIG_DIR: path.join(home, 'claude-config'),
    CLAUDE_CODE_PROMPT_CACHE_TTL: '5m',
    DISABLE_UPDATES: '1',
    ...(withToken && token ? { CLAUDE_CODE_OAUTH_TOKEN: token } : {}),
  };
}

export function claudeArgs({ model, effort, sysFile }) {
  return ['-p', '--model', model, '--tools', '', '--strict-mcp-config', '--no-session-persistence',
    '--setting-sources', '', '--system-prompt-file', sysFile, ...(effort ? ['--effort', effort] : []), '--output-format', 'json'];
}

// usage in the layer's form: input = the whole prompt (cache reads and writes included).
export function usageOf(j) {
  const u = j?.usage;
  if (!u) return null;
  const n = (x) => Number(x) || 0;
  const cached = n(u.cache_read_input_tokens), write = n(u.cache_creation_input_tokens);
  return {
    input: n(u.input_tokens) + cached + write, cached, cache_write: write, output: n(u.output_tokens), reasoning: null,
    ...(typeof j.total_cost_usd === 'number' ? { cost_usd: j.total_cost_usd } : {}), ...(j.duration_api_ms != null ? { api_ms: n(j.duration_api_ms) } : {}),
  };
}

const LOGIN_RE = /\b401\b|\/login|not logged in|invalid api key|oauth token|token (has )?expired|authenticat/i;
const LIMIT_RE = /usage limit|rate[ _-]?limit|\b429\b|hit your limit|limit reached|out of extra usage|quota/i;
// A failure text (the result of an is_error run, or stderr) as {error, detail}.
export function failureOf(text) {
  if (LOGIN_RE.test(text)) return { error: 'login', detail: `not logged in: claude 토큰이 만료됨 — ${LOGIN_CMD}` };
  if (LIMIT_RE.test(text)) return { error: 'limit', detail: 'usage limit: claude 사용 한도에 걸림' };
  return null;
}

// One call in cwd (the call's own folder). Resolves {ok, text, usage, error, detail, detail_raw}; never throws.
// bin: the binary, or [binary, ...arguments before the CLI's own] (tests run a node script that way).
// proxy: a local recording proxy's address (setup's verify only), as ANTHROPIC_BASE_URL.
// turnPrefix: when non-empty, appended to system.md so Claude Code CLI's 5m system prompt cache covers it across rounds.
export async function call({ bin = claudeBin(), model, effort, system, turn, turnPrefix = '', timeoutMs, signal, cwd, home, token, proxy } = {}) {
  if (!validMs(timeoutMs)) return result({ error: 'spawn', detail: 'spawn: 시간 한도 없음' }, token);
  if (!cwd || !home) return result({ error: 'spawn', detail: 'spawn: 호출 폴더 없음' }, token);
  const missing = binProblem(bin);
  if (missing) return result({ error: 'spawn', detail: missing }, token);
  if (!token) return result({ error: 'login', detail: `not logged in: claude 토큰 없음 — ${LOGIN_CMD}` }, token);
  const sysFile = path.join(cwd, 'system.md');
  const sysText = turnPrefix ? `${system}\n\n${turnPrefix}` : system;
  fs.writeFileSync(sysFile, sysText);
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, ...claudeArgs({ model, effort, sysFile })], stdin: turn, cwd, addEnv: { ...claudeEnv({ home, token }), ...(proxy ? { ANTHROPIC_BASE_URL: proxy, NO_PROXY: localNoProxy() } : {}) }, timeoutMs, signal });
  const failed = runFailure(r, 'claude', [token]);
  if (failed) return result(failed, token);
  let j = null; try { j = JSON.parse(r.out); } catch { /* not the json result */ }
  const raw = `exit ${r.code}; ${tail(j ? String(j.result ?? j.subtype ?? '') : r.out, 290, [token])}; ${tail(r.err, 290, [token])}`;
  const usage = usageOf(j);
  if (j?.type === 'result' && j.is_error) {
    const why = failureOf(`${j.result ?? ''} ${j.subtype ?? ''} ${r.err}`) || { error: 'server', detail: 'server error: claude 호출이 오류로 끝남' };
    return { ...result({ ...why, raw }, token), usage };
  }
  if (j?.type !== 'result' || r.code !== 0) {
    const why = failureOf(`${r.out} ${r.err}`) || { error: 'spawn', detail: `spawn: claude가 결과 없이 끝남(exit ${r.code})` };
    return { ...result({ ...why, raw }, token), usage };
  }
  const text = String(j.result ?? '');
  if (!text.trim()) return { ...result({ error: 'empty', detail: 'empty: claude 답이 비어 있음', raw }, token), usage };
  return result({ text, usage }, token);
}

// `claude auth status` with the bridge's own environment: ok only when logged in by the setup-token token.
export async function authStatus({ bin = claudeBin(), home, token, cwd = home, timeoutMs = 20000 } = {}) {
  const missing = binProblem(bin);
  if (missing) return { ok: false, error: 'spawn', detail: missing };
  if (!token) return { ok: false, error: 'login', detail: `not logged in: claude 토큰 없음 — ${LOGIN_CMD}` };
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, 'auth', 'status'], cwd, addEnv: claudeEnv({ home, token }), timeoutMs });
  const failed = runFailure(r, 'claude auth status', [token]);
  if (failed) return { ok: false, error: failed.error, detail: failed.detail };
  let j = null; try { j = JSON.parse(r.out); } catch { /* */ }
  if (!j?.loggedIn) return { ok: false, error: 'login', detail: `not logged in: claude 토큰이 만료됨 — ${LOGIN_CMD}` };
  if (j.authMethod !== 'oauth_token') return { ok: false, error: 'auth', detail: `claude가 브리지 토큰으로 로그인하지 않음 — ${LOGIN_CMD}` };
  return { ok: true, error: null, detail: '' };
}

// The installed version ("2.1.335"), or null.
export async function version({ bin = claudeBin(), home, cwd = home, timeoutMs = 20000 } = {}) {
  if (binProblem(bin)) return null;
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, '--version'], cwd, addEnv: claudeEnv({ home, withToken: false }), timeoutMs });
  return (r.out.match(/\d+\.\d+\.\d+[\w.-]*/) || [null])[0];
}
