// claude-cli.mjs — the claude way: the pinned Claude Code CLI in Tools/ai-bridge-setup/node_modules, run once per call
// with a configuration folder of its own (nothing of the PC's ~/.claude), authenticated via official `claude auth login`
// stored in that dedicated CLAUDE_CONFIG_DIR, the prompt cache at 5 minutes and every update path off. The brief goes
// in a file in the call's folder, the turn on stdin, both as they are. claudeEnv() is also what setup uses for
// `auth login` / `auth logout` / `auth status` / `--version`.
import fs from 'node:fs';
import path from 'node:path';
import { run } from './run.mjs';
import { result, badLimit, BAD_LIMIT, runFailure, tail } from './result.mjs';
import { platformProblem, SETUP_DIR } from './home.mjs';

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
export function claudeEnv({ home, cacheTtl = '5m' }) {
  return {
    CLAUDE_CONFIG_DIR: path.join(home, 'claude-config'),
    CLAUDE_CODE_PROMPT_CACHE_TTL: cacheTtl || '5m',
    DISABLE_UPDATES: '1',
  };
}

export function claudeArgs({ model, effort, sysFile, sessionId = '', persist = false }) {
  const sessArgs = sessionId ? ['--resume', sessionId] : persist ? [] : ['--no-session-persistence'];
  return ['-p', '--model', model, '--tools', '', '--strict-mcp-config', ...sessArgs,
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
  if (LOGIN_RE.test(text)) return { error: 'login', detail: `not logged in: claude 로그인이 만료됨 — ${LOGIN_CMD}` };
  if (LIMIT_RE.test(text)) return { error: 'limit', detail: 'usage limit: claude 사용 한도에 걸림' };
  return null;
}

// One call in cwd (the call's own folder). Resolves {ok, text, usage, error, detail, detail_raw}; never throws.
// bin: the binary, or [binary, ...arguments before the CLI's own] (tests run a node script that way).
// turnPrefix: when non-empty, appended to system.md so Claude Code CLI's 5m system prompt cache covers it across rounds.
export async function call({ bin = claudeBin(), model, effort, system, turn, turnPrefix = '', session = null, timeoutMs, signal, cwd, home } = {}) {
  if (badLimit(timeoutMs)) return result({ error: 'spawn', detail: `spawn: ${BAD_LIMIT}` });
  if (!cwd || !home) return result({ error: 'spawn', detail: 'spawn: 호출 폴더 없음' });
  const missing = binProblem(bin);
  if (missing) return result({ error: 'spawn', detail: missing });
  const sysFile = path.join(cwd, 'system.md');
  const sysText = turnPrefix ? `${system}\n\n${turnPrefix}` : system;
  fs.writeFileSync(sysFile, sysText);
  const sessionId = typeof session?.resumeId === 'string' ? session.resumeId.trim() : '';
  const persist = !!(session?.persist || sessionId);
  const cacheTtl = session?.cacheTtl || '5m';
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, ...claudeArgs({ model, effort, sysFile, sessionId, persist })], stdin: turn, cwd, addEnv: claudeEnv({ home, cacheTtl }), timeoutMs, signal });
  const failed = runFailure(r, 'claude');
  if (failed) return result(failed);
  let j = null; try { j = JSON.parse(r.out); } catch { /* not the json result */ }
  const raw = `exit ${r.code}; ${tail(j ? String(j.result ?? j.subtype ?? '') : r.out, 290)}; ${tail(r.err, 290)}`;
  const usage = usageOf(j);
  const sidOut = persist ? { session_id: typeof j?.session_id === 'string' && j.session_id ? j.session_id : (sessionId || null) } : {};
  if (j?.type === 'result' && j.is_error) {
    const why = failureOf(`${j.result ?? ''} ${j.subtype ?? ''} ${r.err}`) || { error: 'server', detail: 'server error: claude 호출이 오류로 끝남' };
    return { ...result({ ...why, raw }), usage, ...sidOut };
  }
  if (j?.type !== 'result' || r.code !== 0) {
    const why = failureOf(`${r.out} ${r.err}`) || { error: 'spawn', detail: `spawn: claude가 결과 없이 끝남(exit ${r.code})` };
    return { ...result({ ...why, raw }), usage, ...sidOut };
  }
  const text = String(j.result ?? '');
  if (!text.trim()) return { ...result({ error: 'empty', detail: 'empty: claude 답이 비어 있음', raw }), usage, ...sidOut };
  return { ...result({ text, usage }), ...sidOut };
}

// `claude auth status` in the bridge's dedicated CLAUDE_CONFIG_DIR: ok when loggedIn === true.
export async function authStatus({ bin = claudeBin(), home, cwd = home, timeoutMs = 20000 } = {}) {
  const missing = binProblem(bin);
  if (missing) return { ok: false, error: 'spawn', detail: missing };
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, 'auth', 'status'], cwd, addEnv: claudeEnv({ home }), timeoutMs });
  const failed = runFailure(r, 'claude auth status');
  if (failed) return { ok: false, error: failed.error, detail: failed.detail };
  let j = null; try { j = JSON.parse(r.out); } catch { /* */ }
  if (j && typeof j.loggedIn === 'boolean') {
    return j.loggedIn
      ? { ok: true, error: null, detail: '' }
      : { ok: false, error: 'login', detail: `not logged in: claude 로그인 필요 — ${LOGIN_CMD}` };
  }
  const why = failureOf(`${r.out} ${r.err}`);
  if (why) return { ok: false, ...why };
  return { ok: false, error: 'server', detail: `server error: claude auth status 응답을 읽지 못함(exit ${r.code})` };
}

// The installed version ("2.1.335"), or null.
export async function version({ bin = claudeBin(), home, cwd = home, timeoutMs = 20000 } = {}) {
  if (binProblem(bin)) return null;
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, '--version'], cwd, addEnv: claudeEnv({ home }), timeoutMs });
  return (r.out.match(/\d+\.\d+\.\d+[\w.-]*/) || [null])[0];
}
