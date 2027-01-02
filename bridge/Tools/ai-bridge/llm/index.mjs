// index.mjs — the one place the bridge calls an LLM through. createLlm() gets the table, the secrets (decrypted once
// at start), the bridge home and the setup folder; call() picks the way the caller names, runs it in a folder of its
// own (<home>\work\<tag made safe>\<random id>, removed when the call ends, so calls with the same tag never share a
// brief or an answer file), keeps the call under its tag until it ends so cancel(tag) ends exactly the calls with
// that tag, and masks every secret in the detail texts. call() never throws.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import * as C from './claude-cli.mjs';
import * as X from './codex-cli.mjs';
import * as A from './anthropic-api.mjs';
import * as O from './openai-api.mjs';
import * as G from './gemini-api.mjs';
import * as D from './decision-api.mjs';
import { redactorOf, secretValue, readSecrets, secretsFile } from './secrets.mjs';
import { bridgeHome, SETUP_DIR, resolveRuntimeCliDir } from './home.mjs';
import { badLimit, BAD_LIMIT, DETAIL_MAX, RAW_MAX } from './result.mjs';
import { entryOf, entryProblem, roleOf, waysOf, WAYS, DECISION_WAYS } from './table.mjs';

export const safeTag = (tag) => String(tag).replace(/[^A-Za-z0-9_-]/g, '-');
const clip = (s, n) => (s.length > n ? s.slice(0, n - 1) + '…' : s);

// table: from table.mjs makeTable(). secrets: the readSecrets() object. bins / apiFetch: tests only (a stand-in
// binary, as a path or [binary, ...arguments]; a fetch for the SDKs). log(obj): what check() found worth a line.
export function createLlm({ table, secrets = {}, home = bridgeHome(), cliDir = resolveRuntimeCliDir({ ...process.env, AI_BRIDGE_HOME: home }, SETUP_DIR), log = () => {}, bins = {}, apiFetch, codexSeed = true } = {}) {
  const bin = { claude: bins.claude ?? C.claudeBin(cliDir), codex: bins.codex ?? X.codexBin(cliDir) };
  let curSecrets = secrets, hide = redactorOf(curSecrets);
  const modified = () => fs.statSync(secretsFile(home), { throwIfNoEntry: false })?.mtimeMs ?? 0;
  let stamp = modified(), refreshing = null;
  async function refreshSecretsIfChanged() {
    if (refreshing) return refreshing;
    const next = modified();
    if (next === stamp) return;
    refreshing = readSecrets(home).then(async (data) => {
      curSecrets = data;
      hide = redactorOf(data);
      await check(DECISION_WAYS);
      stamp = next;
    }).finally(() => { refreshing = null; });
    return refreshing;
  }
  const running = new Map();   // tag -> Set of AbortController
  const checked = new Map();   // way -> {ok, error, detail}
  const active = new Set();    // the call folders in use
  const decisionKey = (way) => secretValue(curSecrets, D.SERVICES[way].secret);

  const ways = {
    'claude-cli': (o, cwd) => C.call({ ...o, bin: bin.claude, cwd, home }),
    'codex-cli': (o, cwd) => X.call({ ...o, bin: bin.codex, cwd, home, useSeed: codexSeed && !o.noSeed }),
    'anthropic-api': (o) => A.call({ ...o, key: secretValue(curSecrets, 'anthropic_key'), cliDir, fetch: apiFetch }),
    'openai-api': (o) => O.call({ ...o, key: secretValue(curSecrets, 'openai_key'), cliDir, fetch: apiFetch }),
    'gemini-api': (o) => G.call({ ...o, key: secretValue(curSecrets, 'gemini_key'), fetch: apiFetch }),
    ...Object.fromEntries(DECISION_WAYS.map((way) => [way, (o) => D.call({ ...o, way, key: decisionKey(way), fetch: apiFetch })])),
  };

  // {tag, way, model, effort, system, turn, turnPrefix?, cacheKeyHint?, responseMimeType?, noSeed?, session?, choices?, timeoutMs?, signal?} -> {ok, text, ms, model, effort, way, usage, error, detail, detail_raw, session_id?}
  // choices ([{code, text}]): the answers of a decision model's question; the other ways do not read it.
  async function call({ tag, way, model, effort, system, turn, turnPrefix = '', cacheKeyHint = '', responseMimeType = '', noSeed = false, session = null, choices, timeoutMs, signal } = {}) {
    const t0 = Date.now();
    const out = (r) => ({
      ok: !r.error, text: r.error ? '' : r.text, ms: Date.now() - t0, model, effort, way, usage: r.usage ?? null, error: r.error || null,
      detail: clip(String(hide(r.detail || '')), DETAIL_MAX), detail_raw: clip(String(hide(r.detail_raw || '')), RAW_MAX),
      ...(r.session_id !== undefined ? { session_id: r.session_id } : {}),
      ...(!r.error && Array.isArray(r.raw_parts) && r.raw_parts.length ? { raw_parts: r.raw_parts } : {}),
    });
    const bad = (detail) => out({ error: 'spawn', detail: `spawn: ${detail}` });
    if (typeof tag !== 'string' || !tag) return bad('꼬리표 없음');
    const wrong = entryProblem({ way, model, effort }, roleOf(tag));
    if (wrong) return bad(`표 밖 값 — ${wrong}`);
    if (badLimit(timeoutMs)) return bad(BAD_LIMIT);
    if (typeof system !== 'string' || typeof turn !== 'string') return bad('system·turn이 글이 아님');
    if (typeof turnPrefix !== 'string') return bad('turnPrefix가 글이 아님');
    if (typeof cacheKeyHint !== 'string') return bad('cacheKeyHint가 글이 아님');
    if (typeof responseMimeType !== 'string') return bad('responseMimeType가 글이 아님');
    const ac = new AbortController();
    const onAbort = () => ac.abort();
    if (signal?.aborted) ac.abort(); else signal?.addEventListener('abort', onAbort, { once: true });
    if (!running.has(tag)) running.set(tag, new Set());
    running.get(tag).add(ac);
    const keepDir = !!(way.endsWith('-cli') && session?.dir);
    const dir = way.endsWith('-cli') ? (keepDir ? session.dir : path.join(home, 'work', safeTag(tag), crypto.randomUUID())) : null;
    try {
      if (dir) { fs.mkdirSync(dir, { recursive: true }); if (!keepDir) active.add(dir); }
      return out(await ways[way]({ model, effort, system, turn, turnPrefix, cacheKeyHint, ...(responseMimeType ? { responseMimeType } : {}), noSeed: !!noSeed, ...(session ? { session } : {}), ...(choices ? { choices } : {}), timeoutMs, signal: ac.signal }, dir));
    } catch (e) {
      return out({ error: 'spawn', detail: 'spawn: 브리지 안 오류', detail_raw: String(e?.stack || e) });
    } finally {
      signal?.removeEventListener('abort', onAbort);
      const set = running.get(tag); set?.delete(ac); if (set && !set.size) running.delete(tag);
      if (dir && !keepDir) { active.delete(dir); try { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 }); } catch { /* a file still held: check() counts what is left */ } }
    }
  }

  // One conversation, a turn at a time: say(turn, {timeoutMs?, signal?}) -> call()'s result. dir: the folder a CLI keeps the
  // conversation under. A turn that failed is not part of it, and nothing is tried again here.
  function open({ tag, way, model, effort, system, dir, cacheTtl = '5m', noSeed = false }) {
    const cli = way.endsWith('-cli'), messages = [];
    let resumeId = '';
    return {
      async say(turn, { timeoutMs, signal } = {}) {
        const session = cli ? { dir, persist: true, resumeId, cacheTtl } : { persist: true, cacheTtl, messages: [...messages] };
        const r = await call({ tag, way, model, effort, system, turn, noSeed, session, timeoutMs, signal });
        if (r.ok && cli) resumeId = r.session_id || resumeId;
        else if (r.ok) messages.push({ role: 'user', content: turn }, { role: 'assistant', content: r.text.trim(), ...(r.raw_parts ? { parts: r.raw_parts } : {}) });
        return r;
      },
    };
  }

  // Ends the calls whose tag is exactly this one; how many.
  function cancel(tag) {
    const set = running.get(tag);
    if (!set) return 0;
    for (const ac of set) ac.abort();
    return set.size;
  }

  // Whether a way could be used now (no child, no request): what check() found for it, else whether its binary /
  // key is there. error: null, 'spawn', 'login' or 'auth'.
  function wayStatus(way) {
    if (!WAYS.includes(way) && !DECISION_WAYS.includes(way)) return { way: way ?? null, ready: false, error: 'spawn', detail: `모르는 방식: ${way}` };
    const fail = (error, detail) => ({ error, detail });
    let s = null;
    if (checked.has(way)) s = checked.get(way).ok ? null : checked.get(way);
    else if (way === 'claude-cli') {
      const p = C.binProblem(bin.claude);
      s = p ? fail('spawn', p) : null;
    } else if (way === 'codex-cli') {
      const p = X.binProblem(bin.codex);
      s = p ? fail('spawn', p) : null;
    } else if (way === 'anthropic-api') s = secretValue(curSecrets, 'anthropic_key') ? null : fail('login', 'not logged in: Anthropic API 키 없음 — setup.cmd key anthropic');
    else if (way === 'gemini-api') s = secretValue(curSecrets, 'gemini_key') ? null : fail('login', 'not logged in: Gemini API 키 없음 — setup.cmd key gemini');
    else if (DECISION_WAYS.includes(way)) { const d = D.ready({ way, key: decisionKey(way) }); s = d.ok ? null : fail(d.error, d.detail); }
    else s = secretValue(curSecrets, 'openai_key') ? null : fail('login', 'not logged in: OpenAI API 키 없음 — setup.cmd key openai');
    return { way, ready: !s, error: s ? s.error : null, detail: s ? hide(s.detail) : '' };
  }

  // Whether the connection of a character, role or call tag could be used now (no child, no request): what check()
  // found for its way, else whether its binary / key is there. error: null, 'spawn', 'login' or 'auth'.
  function status(key) {
    const e = entryOf(table, key);
    if (!e) return { way: null, model: null, effort: null, ready: false, error: 'spawn', detail: `표에 없음: ${key}` };
    const ws = wayStatus(e.way);
    return { way: e.way, model: e.model, effort: e.effort, ready: ws.ready, error: ws.error, detail: ws.detail };
  }

  // Call folders under <home>\work that no running call uses (left when a folder could not be removed); counted only.
  function leftover() {
    const w = path.join(home, 'work');
    let n = 0;
    try { for (const t of fs.readdirSync(w)) for (const d of fs.readdirSync(path.join(w, t))) if (!active.has(path.join(w, t, d))) n++; } catch { /* no work folder yet */ }
    return n;
  }

  // Each way the table uses (or only the given ways), checked once (login status for CLIs, SDK and key for APIs): {way: {ok, error, detail}}.
  async function check(onlyWays = null) {
    fs.mkdirSync(home, { recursive: true });
    if (!onlyWays) {
      const left = leftover();
      if (left) log({ event: 'work_left', calls: left });
    }
    const targetWays = Array.isArray(onlyWays) ? [...new Set(onlyWays)] : waysOf(table);
    const res = {};
    for (const way of targetWays) {
      let r;
      if (way === 'claude-cli') r = await C.authStatus({ bin: bin.claude, home });
      else if (way === 'codex-cli') {
        r = await X.loginStatus({ bin: bin.codex, home });
        if (!onlyWays) {
          const h = X.helperDirs(home);
          log({ event: 'codex_helpers', ...h });
        }
      } else if (way === 'gemini-api') r = await G.ready({ key: secretValue(curSecrets, 'gemini_key') });
      else if (DECISION_WAYS.includes(way)) r = D.ready({ way, key: decisionKey(way) });
      else r = await (way === 'anthropic-api' ? A : O).ready({ key: secretValue(curSecrets, way === 'anthropic-api' ? 'anthropic_key' : 'openai_key'), cliDir });
      r = { ok: !!r.ok, error: r.ok ? null : (r.error || 'login'), detail: hide(r.detail || '') };
      checked.set(way, r);
      res[way] = r;
    }
    return res;
  }

  // The installed versions: the two CLIs (--version) and the two SDKs (their package.json); null when not there.
  async function versions() {
    const sdk = (p) => { try { return JSON.parse(fs.readFileSync(path.join(cliDir, 'node_modules', p, 'package.json'), 'utf8')).version || null; } catch { return null; } };
    fs.mkdirSync(home, { recursive: true });
    return { 'claude-cli': await C.version({ bin: bin.claude, home }), 'codex-cli': await X.version({ bin: bin.codex, home }), '@anthropic-ai/sdk': sdk('@anthropic-ai/sdk'), openai: sdk('openai') };
  }

  // Bridge-startup only: prune old codex seed/session files once the bridge owns its port (never called by read-only check/status).
  function pruneSeeds(options) {
    const hasCodexFiles = fs.existsSync(path.join(home, 'codex-home', 'sessions')) || fs.existsSync(path.join(home, 'codex-seed-cwd'));
    if (!waysOf(table).includes('codex-cli') && !hasCodexFiles) return { removed: 0, kept: 0, dirsRemoved: 0, seedTmpRemoved: 0 };
    const p = X.pruneOldSeeds(home, options);
    if (p.removed > 0 || p.dirsRemoved > 0 || p.seedTmpRemoved > 0) log({ event: 'codex_seeds_pruned', ...p });
    return p;
  }

  return { call, open, cancel, status, wayStatus, check, refreshSecretsIfChanged, versions, pruneSeeds };
}
