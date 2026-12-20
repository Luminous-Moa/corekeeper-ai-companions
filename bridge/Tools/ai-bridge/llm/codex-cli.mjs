// codex-cli.mjs — the codex way: the pinned Codex CLI binary in Tools/ai-bridge-setup/node_modules (run directly, not
// through npm's node wrapper), run once per call with a CODEX_HOME of its own, the user config ignored, every tool and
// the parts of codex's own prompt that would carry this PC's skills, permissions, collaboration mode, environment and
// project documents turned off. stdin is the brief, a fixed separator and the turn, as they are; the answer is read
// from the -o file in the call's own folder, the token counts and the failure reason from the --json events.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { run } from './run.mjs';
import { result, validMs, runFailure, tail } from './result.mjs';
import { platformProblem, localNoProxy, SETUP_DIR } from './home.mjs';

export const PLATFORM_PKG = '@openai/codex-win32-x64';
export const EXE_IN_PKG = path.join('vendor', 'x86_64-pc-windows-msvc', 'bin', 'codex.exe');
export const SEPARATOR = '\n\n=====\n\n';
export const MIN_SEED_CHARS = 4000;
export const SEED_ACK_PROMPT = '위 안내문을 확인했다. 다음 턴부터 게임 보고가 오면 안내문 규칙과 JSON 형식으로만 답하겠다. 지금은 OK만 출력하라.';
const SEED_CACHE_MAX = 16;
const LOGIN_CMD = 'setup.cmd login codex';

// Where npm puts the platform package's binary in the setup folder (the package is pinned, so is its layout).
export const codexBin = (cliDir = SETUP_DIR) => path.join(cliDir, 'node_modules', ...PLATFORM_PKG.split('/'), EXE_IN_PKG);

// Whether the binary can run here: null when it can, else the detail of a 'spawn' failure.
export function binProblem(bin, plat = process) {
  const f = [].concat(bin)[0];
  return platformProblem(plat) || (f && fs.existsSync(f) ? null : 'spawn: codex 실행 파일 없음 — setup.cmd init');
}

export const codexEnv = ({ home }) => ({ CODEX_HOME: path.join(home, 'codex-home') });

export function codexArgs({ model, effort, outFile }) {
  return ['exec', '-m', model, '-c', `model_reasoning_effort="${effort || 'low'}"`,
    '--skip-git-repo-check', '--ignore-user-config', '--ephemeral', '-s', 'read-only',
    '--disable', 'shell_tool', '--disable', 'computer_use', '--disable', 'browser_use', '--disable', 'apps',
    '-c', 'web_search="disabled"', '-c', 'windows.sandbox="unelevated"',
    '-c', 'skills.include_instructions=false', '-c', 'skills.bundled.enabled=false',
    '-c', 'include_permissions_instructions=false', '-c', 'include_collaboration_mode_instructions=false',
    '-c', 'include_environment_context=false', '-c', 'include_apps_instructions=false', '-c', 'project_doc_max_bytes=0',
    '--color', 'never', '--json', '-o', outFile, '-'];
}

export function codexSeedArgs({ model, effort, outFile }) {
  return codexArgs({ model, effort, outFile }).filter((a) => a !== '--ephemeral');
}

export function codexForkArgs({ model, effort, outFile, threadId }) {
  return ['exec', 'fork', '-m', model, '-c', `model_reasoning_effort="${effort || 'low'}"`,
    '--skip-git-repo-check', '--ignore-user-config', '--ephemeral',
    '--disable', 'shell_tool', '--disable', 'computer_use', '--disable', 'browser_use', '--disable', 'apps',
    '-c', 'web_search="disabled"', '-c', 'windows.sandbox="unelevated"',
    '-c', 'skills.include_instructions=false', '-c', 'skills.bundled.enabled=false',
    '-c', 'include_permissions_instructions=false', '-c', 'include_collaboration_mode_instructions=false',
    '-c', 'include_environment_context=false', '-c', 'include_apps_instructions=false', '-c', 'project_doc_max_bytes=0',
    '--json', '-o', outFile, threadId, '-'];
}

const events = (out) => String(out).split('\n').map((l) => { try { return JSON.parse(l); } catch { return null; } }).filter((j) => j && typeof j === 'object');

export function threadIdOf(out) {
  const e = events(out).find((j) => j.type === 'thread.started' && typeof j.thread_id === 'string' && j.thread_id);
  return e ? e.thread_id : null;
}

// Subtract cumulative seed session usage from a forked turn's usage when Codex reports cumulative totals.
export function deltaUsage(raw, seedUsage) {
  if (!raw || !seedUsage) return raw;
  if (raw.input < seedUsage.input) return raw;
  const sub = (a, b) => (a == null ? null : Math.max(0, a - (b || 0)));
  return {
    input: sub(raw.input, seedUsage.input),
    cached: sub(raw.cached, seedUsage.cached),
    cache_write: raw.cache_write,
    output: sub(raw.output, seedUsage.output),
    reasoning: sub(raw.reasoning, seedUsage.reasoning),
  };
}

const seedCache = new Map();
const inFlightSeeds = new Map();
export function clearSeedCache() {
  seedCache.clear();
  for (const entry of inFlightSeeds.values()) entry.ac.abort();
  inFlightSeeds.clear();
}

const seedKeyOf = (bin, home, model, effort, system) => {
  const h = crypto.createHash('sha256').update(system, 'utf8').digest('hex');
  return `${JSON.stringify([].concat(bin))}\0${home}\0${model}\0${effort || 'low'}\0${h}`;
};

function touchSeed(key, val) {
  seedCache.delete(key);
  seedCache.set(key, val);
  while (seedCache.size > SEED_CACHE_MAX) {
    const oldest = seedCache.keys().next().value;
    seedCache.delete(oldest);
  }
}

function waitInFlight(key, entry, deadline, signal) {
  if (signal?.aborted) return Promise.resolve({ aborted: true });
  const rem = deadline - Date.now();
  if (rem <= 0) return Promise.resolve({ timedOut: true });
  entry.refs++;
  let settled = false;
  return new Promise((resolve) => {
    const releaseWaiter = (cancelIfEmpty, cancelOutcome) => {
      if (settled) return false;
      settled = true;
      clearTimeout(timer);
      if (signal) signal.removeEventListener('abort', onAbort);
      entry.refs = Math.max(0, entry.refs - 1);
      if (cancelIfEmpty && entry.refs === 0) {
        if (inFlightSeeds.get(key) === entry) inFlightSeeds.delete(key);
        entry.ac.abort();
        entry.promise.finally(() => resolve(cancelOutcome));
        return false;
      }
      return true;
    };
    const onAbort = () => { if (releaseWaiter(true, { aborted: true })) resolve({ aborted: true }); };
    const timer = setTimeout(() => { if (releaseWaiter(true, { timedOut: true })) resolve({ timedOut: true }); }, rem);
    if (signal) signal.addEventListener('abort', onAbort, { once: true });
    entry.promise.then(
      (outcome) => { if (releaseWaiter(false)) resolve(outcome); },
      () => { if (releaseWaiter(false)) resolve({ fallback: true }); },
    );
  });
}

async function ensureSeed({ key, bin, model, effort, system, deadline, signal, home }) {
  if (signal?.aborted) return { aborted: true };
  if (deadline - Date.now() <= 0) return { timedOut: true };
  const cached = seedCache.get(key);
  if (cached) {
    touchSeed(key, cached);
    return { seed: cached };
  }
  let entry = inFlightSeeds.get(key);
  if (entry?.ac.signal.aborted) entry = null;
  if (!entry) {
    const ac = new AbortController();
    entry = { ac, refs: 0, promise: null };
    inFlightSeeds.set(key, entry);
    const [exe, ...pre] = [].concat(bin);
    const seedDir = path.join(home, 'codex-seed-cwd');
    const seedOut = path.join(seedDir, `seed-${crypto.randomUUID()}.txt`);
    entry.seedOut = seedOut;
    const args = codexSeedArgs({ model, effort, outFile: seedOut });
    const seedTimeout = 45000;
    entry.promise = (async () => {
      try {
        fs.mkdirSync(seedDir, { recursive: true });
        const r = await run({ bin: exe, args: [...pre, ...args], stdin: system + SEPARATOR + SEED_ACK_PROMPT, cwd: seedDir, addEnv: codexEnv({ home }), timeoutMs: seedTimeout, signal: ac.signal });
        if (r.aborted) return { aborted: true };
        if (r.timedOut || r.spawnErr) return { fallback: true };
        if (r.code === 0) {
          const threadId = threadIdOf(r.out);
          if (!threadId) return { fallback: true };
          const seed = { threadId, usage: usageOf(r.out) };
          touchSeed(key, seed);
          return { seed };
        }
        const parsed = parseRunResult(r, seedOut);
        if (parsed.error === 'login' || parsed.error === 'limit') return { fatal: parsed };
        return { fallback: true };
      } catch {
        return { fallback: true };
      } finally {
        try { fs.rmSync(seedOut, { force: true }); } catch { /* */ }
        if (inFlightSeeds.get(key) === entry) inFlightSeeds.delete(key);
      }
    })();
  }
  return waitInFlight(key, entry, deadline, signal);
}

// usage in the layer's form: codex counts the cache reads inside input_tokens and reports no cache writes.
export function usageOf(out) {
  const u = events(out).filter((j) => j.type === 'turn.completed' && j.usage).map((j) => j.usage).pop();
  if (!u) return null;
  const n = (x) => Number(x) || 0;
  return { input: n(u.input_tokens), cached: n(u.cached_input_tokens), cache_write: null, output: n(u.output_tokens), reasoning: n(u.reasoning_output_tokens) };
}

// Why a failed run failed, from the --json events ('' when none say): the last 'turn.failed', else the last 'error'
// that is not a reconnect notice (codex reports a passing reconnect as an 'error' event and may still succeed).
export function errorOf(out) {
  let failed = '', error = '';
  for (const j of events(out)) {
    if (j.type === 'turn.failed') failed = String(j.error?.message ?? JSON.stringify(j.error ?? j));
    else if (j.type === 'error' && !/^\s*reconnecting\b/i.test(String(j.message ?? ''))) error = String(j.message ?? JSON.stringify(j));
  }
  return failed || error;
}

const LOGIN_RE = /\b401\b|unauthorized|not logged in|log ?in again|refresh token|access token|token (has )?expired|authenticat/i;
const LIMIT_RE = /usage limit|rate[ _-]?limit|\b429\b|hit your (usage )?limit|limit reached|quota|too many requests/i;
export function failureOf(text) {
  if (LOGIN_RE.test(text)) return { error: 'login', detail: `not logged in: codex 로그인이 풀림 — ${LOGIN_CMD}` };
  if (LIMIT_RE.test(text)) return { error: 'limit', detail: 'usage limit: codex 사용 한도에 걸림' };
  return null;
}

function parseRunResult(r, outFile, seedUsage = null) {
  const failed = runFailure(r, 'codex');
  if (failed) return result(failed);
  let text = '';
  try { text = fs.readFileSync(outFile, 'utf8'); } catch { /* no answer file */ }
  const usage = deltaUsage(usageOf(r.out), seedUsage);
  if (r.code === 0 && text.trim()) return result({ text, usage });
  // a failure: the events say why; stderr (codex's own log lines) only when they do not
  const why = errorOf(r.out);
  const raw = `exit ${r.code}; ${tail(why, 290)}; ${tail(r.err, 290)}`;
  const f = (why ? failureOf(why) : failureOf(r.err))
    || (why ? { error: 'server', detail: 'server error: codex 호출이 오류로 끝남' }
      : r.code === 0 ? { error: 'empty', detail: 'empty: codex 답이 비어 있음' } : { error: 'spawn', detail: `spawn: codex가 실패함(exit ${r.code})` });
  return { ...result({ ...f, raw }), usage };
}

// One call in cwd (the call's own folder). Resolves {ok, text, usage, error, detail, detail_raw}; never throws.
// bin: the binary, or [binary, ...arguments before the CLI's own] (tests run a node script that way).
// proxy: a local recording proxy's address (setup's verify only): codex sends its requests there, uncompressed.
// useSeed: reuse a per-(model,effort,system) seed session via `exec fork --ephemeral` so OpenAI caches the system prompt.
// noSeed: skip ensureSeed even when useSeed is true (used by judge:* to avoid 45s seed overhead and /v1/plan seed eviction).
export async function call({ bin = codexBin(), model, effort, system, turn, turnPrefix = '', noSeed = false, timeoutMs, signal, cwd, home, proxy, useSeed = false } = {}) {
  if (!validMs(timeoutMs)) return result({ error: 'spawn', detail: 'spawn: 시간 한도 없음' });
  if (!cwd || !home) return result({ error: 'spawn', detail: 'spawn: 호출 폴더 없음' });
  const missing = binProblem(bin);
  if (missing) return result({ error: 'spawn', detail: missing });
  if (signal?.aborted) return result({ error: 'aborted', detail: 'aborted: 호출이 취소됨' });
  const outFile = path.join(cwd, 'reply.txt');
  const [exe, ...pre] = [].concat(bin);
  const addEnv = { ...codexEnv({ home }), ...(proxy ? { NO_PROXY: localNoProxy() } : {}) };
  const deadline = Date.now() + timeoutMs;
  const effectiveTurn = turnPrefix ? `${turnPrefix}\n\n${turn}` : turn;

  const runDirect = async (ms) => {
    const args = codexArgs({ model, effort, outFile });
    if (proxy) args.splice(1, 0, '-c', `openai_base_url="${proxy}/backend-api/codex"`, '--disable', 'enable_request_compression');
    const r = await run({ bin: exe, args: [...pre, ...args], stdin: system + SEPARATOR + effectiveTurn, cwd, addEnv, timeoutMs: ms, signal });
    return parseRunResult(r, outFile);
  };

  if (useSeed && !noSeed && !proxy && typeof system === 'string' && system.length >= MIN_SEED_CHARS) {
    const key = seedKeyOf(bin, home, model, effort, system);
    const ensured = await ensureSeed({ key, bin, model, effort, system, deadline, signal, home });
    if (ensured.aborted) return result({ error: 'aborted', detail: 'aborted: 호출이 취소됨' });
    if (ensured.timedOut) return result({ error: 'timeout', detail: 'timeout: codex 호출 시간 초과' });
    if (ensured.fatal) return ensured.fatal;
    const seed = ensured.seed;
    const remAfterSeed = deadline - Date.now();
    if (seed && remAfterSeed > 500) {
      const fArgs = codexForkArgs({ model, effort, outFile, threadId: seed.threadId });
      const r = await run({ bin: exe, args: [...pre, ...fArgs], stdin: effectiveTurn, cwd, addEnv, timeoutMs: remAfterSeed, signal });
      const res = parseRunResult(r, outFile, seed.usage);
      if (res.ok || res.error === 'aborted' || res.error === 'timeout' || res.error === 'login' || res.error === 'limit') return res;
      if (seedCache.get(key) === seed) seedCache.delete(key);
      try { fs.rmSync(outFile, { force: true }); } catch { /* */ }
    }
    const rem = deadline - Date.now();
    if (signal?.aborted) return result({ error: 'aborted', detail: 'aborted: 호출이 취소됨' });
    if (rem <= 500) return result({ error: 'timeout', detail: 'timeout: codex 호출 시간 초과' });
    return runDirect(rem);
  }

  return runDirect(timeoutMs);
}

// `codex login status` in the bridge's CODEX_HOME: ok only for a ChatGPT login.
export async function loginStatus({ bin = codexBin(), home, cwd = home, timeoutMs = 20000 } = {}) {
  const missing = binProblem(bin);
  if (missing) return { ok: false, error: 'spawn', detail: missing };
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, 'login', 'status'], cwd, addEnv: codexEnv({ home }), timeoutMs });
  const failed = runFailure(r, 'codex login status');
  if (failed) return { ok: false, error: failed.error, detail: failed.detail };
  const t = `${r.out}\n${r.err}`;
  if (/not logged in/i.test(t) || !/logged in/i.test(t)) return { ok: false, error: 'login', detail: `not logged in: codex 로그인 없음 — ${LOGIN_CMD}` };
  if (!/using chatgpt/i.test(t)) return { ok: false, error: 'auth', detail: `codex가 ChatGPT 로그인이 아님 — ${LOGIN_CMD}` };
  return { ok: true, error: null, detail: '' };
}

// The installed version ("0.167.0-alpha.4.1"), or null.
export async function version({ bin = codexBin(), home, cwd = home, timeoutMs = 20000 } = {}) {
  if (binProblem(bin)) return null;
  const [exe, ...pre] = [].concat(bin);
  const r = await run({ bin: exe, args: [...pre, '--version'], cwd, addEnv: codexEnv({ home }), timeoutMs });
  return (r.out.match(/\d+\.\d+\.\d+[\w.-]*/) || [null])[0];
}

// codex's helper folders under <codex-home>\tmp\arg0-windows, counted (never touched): with / without a .lock file.
// warn when the folders without one pass 1000 (each makes codex's start slower).
export function helperDirs(home) {
  const dir = path.join(home, 'codex-home', 'tmp', 'arg0-windows');
  let lock = 0, noLock = 0;
  try {
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) if (e.isDirectory()) { if (fs.existsSync(path.join(dir, e.name, '.lock'))) lock++; else noLock++; }
  } catch { /* no folder yet */ }
  return { lock, noLock, warn: noLock > 1000 };
}

const ROLLOUT_FILE_RE = /^rollout-.*\.jsonl$/i;
const SEED_TMP_RE = /^seed-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.txt$/i;
const YEAR_DIR_RE = /^\d{4}$/;
const TWO_DIGIT_DIR_RE = /^\d{2}$/;

// Resolve a nested directory strictly under `home` without traversing any symlink/junction.
function safeSubdir(home, ...segments) {
  let homeReal;
  try {
    const hst = fs.lstatSync(home);
    if (hst.isSymbolicLink() || !hst.isDirectory()) return null;
    homeReal = fs.realpathSync(home);
  } catch { return null; }
  let cur = home;
  for (const seg of segments) {
    cur = path.join(cur, seg);
    try {
      const st = fs.lstatSync(cur);
      if (st.isSymbolicLink() || !st.isDirectory()) return null;
      const real = fs.realpathSync(cur);
      const rel = path.relative(homeReal, real);
      if (!rel || rel.startsWith('..') || path.isAbsolute(rel)) return null;
    } catch { return null; }
  }
  return cur;
}

// Remove old rollout session files under <home>/codex-home/sessions/YYYY/MM/DD and orphaned seed-<uuid>.txt files under <home>/codex-seed-cwd.
// Never follows symlinks/junctions (including on root folders) and never throws. Active and in-flight seeds are protected.
export function pruneOldSeeds(home, options) {
  const out = { removed: 0, kept: 0, dirsRemoved: 0, seedTmpRemoved: 0 };
  if (!home || typeof home !== 'string') return out;
  const opts = options && typeof options === 'object' ? options : {};
  const maxAgeMs = opts.maxAgeMs ?? 24 * 60 * 60 * 1000;
  const maxKeep = opts.maxKeep ?? 20;
  const nowMs = Number.isFinite(opts.nowMs) ? opts.nowMs : Date.now();
  const keepCap = Number.isFinite(maxKeep) && maxKeep >= 0 ? Math.floor(maxKeep) : 20;
  const ageLimit = Number.isFinite(maxAgeMs) && maxAgeMs >= 0 ? maxAgeMs : 24 * 60 * 60 * 1000;
  const activeTids = new Set([...seedCache.values()].map((s) => s?.threadId).filter(Boolean));
  const hasInFlight = inFlightSeeds.size > 0;
  const activeSeedOuts = new Set([...inFlightSeeds.values()].map((e) => e?.seedOut).filter(Boolean));

  const sessionsRoot = safeSubdir(home, 'codex-home', 'sessions');
  if (sessionsRoot) {
    const found = [];
    const dayDirs = [], monthDirs = [], yearDirs = [];
    const listDirs = (dir, re) => {
      try {
        return fs.readdirSync(dir, { withFileTypes: true })
          .filter((e) => !e.isSymbolicLink() && e.isDirectory() && re.test(e.name))
          .map((e) => path.join(dir, e.name));
      } catch { return []; }
    };
    for (const yDir of listDirs(sessionsRoot, YEAR_DIR_RE)) {
      yearDirs.push(yDir);
      for (const mDir of listDirs(yDir, TWO_DIGIT_DIR_RE)) {
        monthDirs.push(mDir);
        for (const dDir of listDirs(mDir, TWO_DIGIT_DIR_RE)) {
          dayDirs.push(dDir);
          let files;
          try { files = fs.readdirSync(dDir, { withFileTypes: true }); } catch { continue; }
          for (const e of files) {
            if (e.isSymbolicLink() || !e.isFile() || !ROLLOUT_FILE_RE.test(e.name)) continue;
            const full = path.join(dDir, e.name);
            try {
              const st = fs.lstatSync(full);
              if (!st.isSymbolicLink() && st.isFile()) found.push({ full, name: e.name, mtimeMs: st.mtimeMs });
            } catch { /* vanished */ }
          }
        }
      }
    }
    found.sort((a, b) => b.mtimeMs - a.mtimeMs);
    let keptNonActive = 0;
    for (const item of found) {
      let isActive = false;
      for (const tid of activeTids) {
        if (item.name.endsWith(`-${tid}.jsonl`) || item.name === `rollout-${tid}.jsonl`) { isActive = true; break; }
      }
      if (!isActive && hasInFlight && nowMs - item.mtimeMs < 60_000) isActive = true;
      if (isActive) { out.kept++; continue; }
      const tooOld = nowMs - item.mtimeMs > ageLimit;
      const overCap = keptNonActive >= keepCap;
      if (tooOld || overCap) {
        try { fs.unlinkSync(item.full); out.removed++; } catch { out.kept++; }
      } else {
        keptNonActive++;
        out.kept++;
      }
    }
    for (const group of [dayDirs, monthDirs, yearDirs]) {
      for (const dir of group) {
        try {
          if (fs.readdirSync(dir).length === 0) {
            fs.rmdirSync(dir);
            out.dirsRemoved++;
          }
        } catch { /* non-empty or busy */ }
      }
    }
  }

  const seedDir = safeSubdir(home, 'codex-seed-cwd');
  if (seedDir) {
    try {
      for (const e of fs.readdirSync(seedDir, { withFileTypes: true })) {
        if (e.isSymbolicLink() || !e.isFile() || !SEED_TMP_RE.test(e.name)) continue;
        const full = path.join(seedDir, e.name);
        if (activeSeedOuts.has(full)) continue;
        try {
          const st = fs.lstatSync(full);
          if (!st.isSymbolicLink() && st.isFile() && nowMs - st.mtimeMs > ageLimit) {
            fs.unlinkSync(full);
            out.seedTmpRemoved++;
          }
        } catch { /* vanished */ }
      }
    } catch { /* no seedDir yet */ }
  }
  return out;
}
