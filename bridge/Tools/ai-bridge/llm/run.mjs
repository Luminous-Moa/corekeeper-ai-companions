// run.mjs — one child process of the LLM layer. The child's environment is built from a whitelist (nothing else of the
// bridge's environment reaches it) plus the variables its way adds; stdin is written once (a child that ends before it
// reads is not a crash); the time limit (HANG_MS for a caller that has none) or an AbortSignal kills the whole process
// tree; the call resolves exactly once, at the latest graceMs after the kill or after the child's exit even when 'close'
// never comes (a grandchild that outlives the tree kill can hold the pipes open). Never throws.
import { spawn } from 'node:child_process';
import path from 'node:path';

// Variables a child may see from the bridge's environment (names compared without case, as Windows does).
export const PASS_ENV = [
  'SystemRoot', 'SystemDrive', 'windir', 'ComSpec', 'PATHEXT', 'PATH', 'TEMP', 'TMP',
  'USERPROFILE', 'USERNAME', 'USERDOMAIN', 'COMPUTERNAME', 'HOMEDRIVE', 'HOMEPATH',
  'LOCALAPPDATA', 'APPDATA', 'ProgramData', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432',
  'CommonProgramFiles', 'ALLUSERSPROFILE', 'PUBLIC', 'PROCESSOR_ARCHITECTURE', 'NUMBER_OF_PROCESSORS', 'OS',
  'HTTP_PROXY', 'HTTPS_PROXY', 'NO_PROXY', 'ALL_PROXY',
  'NODE_EXTRA_CA_CERTS', 'SSL_CERT_FILE',
  'CLAUDE_CODE_GIT_BASH_PATH',
];
const PASS = new Set(PASS_ENV.map((k) => k.toLowerCase()));

// The child's environment: the whitelisted variables of parent, then add (a value of null or undefined removes the name).
export function childEnv(parent = process.env, add = {}) {
  const env = {};
  for (const [k, v] of Object.entries(parent || {})) if (v != null && PASS.has(k.toLowerCase())) env[k] = String(v);
  for (const [k, v] of Object.entries(add || {})) {
    for (const old of Object.keys(env)) if (old.toLowerCase() === k.toLowerCase()) delete env[old];
    if (v != null) env[k] = String(v);
  }
  return env;
}

const TASKKILL = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'taskkill.exe');
const ended = (child) => child.exitCode !== null || child.signalCode !== null;

// Ends a process and every process it started that is still its descendant. A child that has already ended gets
// nothing (its pid may belong to another process by now).
export function killTree(child) {
  try {
    if (!child?.pid || ended(child)) return;
    if (process.platform === 'win32') {
      const k = spawn(TASKKILL, ['/pid', String(child.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore' });
      k.on('error', () => { /* taskkill missing: nothing more to do */ });
    } else child.kill('SIGKILL');
  } catch { /* already gone */ }
}

// A child still running after this long is taken as hung. It is no limit on an answer: the CLIs end by themselves when
// their connection dies, and the longest answer so far took 88 s.
export const HANG_MS = 30 * 60000;
// A call's time limit (ms) is optional; one that is given has to be a usable number.
export const badLimit = (ms) => ms !== undefined && !(typeof ms === 'number' && Number.isFinite(ms) && ms > 0);
export const BAD_LIMIT = '시간 한도가 올바르지 않음';

// One child. Resolves {code, out, err, ms, timedOut, aborted, noClose, spawnError}:
//   code: exit code (null when killed), out / err: stdout / stderr as UTF-8 text,
//   timedOut: the limit killed it, aborted: the signal killed it (or was already aborted: then nothing ran),
//   noClose: the call ended without 'close', spawnError: why the child did not start (null when it did).
export function run({ bin, args = [], stdin = '', cwd, addEnv = {}, parentEnv = process.env, timeoutMs = HANG_MS, signal, graceMs = 2000 } = {}) {
  const t0 = Date.now();
  const base = { code: null, out: '', err: '', ms: 0, timedOut: false, aborted: false, noClose: false, spawnError: null };
  if (badLimit(timeoutMs)) return Promise.resolve({ ...base, spawnError: BAD_LIMIT });
  if (signal?.aborted) return Promise.resolve({ ...base, aborted: true });
  return new Promise((resolve) => {
    const outs = [], errs = [];
    let done = false, child = null, timer = null, grace = null, code = null, timedOut = false, aborted = false;
    const onAbort = () => { if (done || !child || ended(child)) return; aborted = true; stop(); };
    const finish = (o) => {
      if (done) return;
      done = true;
      clearTimeout(timer); clearTimeout(grace);
      signal?.removeEventListener('abort', onAbort);
      for (const st of [child?.stdin, child?.stdout, child?.stderr]) try { st?.destroy(); } catch { /* closed */ }
      resolve({ ...base, code, out: Buffer.concat(outs).toString('utf8'), err: Buffer.concat(errs).toString('utf8'), ms: Date.now() - t0, timedOut, aborted, ...o });
    };
    const later = () => { if (!grace) grace = setTimeout(() => finish({ noClose: true, code: timedOut || aborted ? null : code }), graceMs); };
    const stop = () => { killTree(child); later(); };
    try {
      child = spawn(bin, args, { cwd, env: childEnv(parentEnv, addEnv), windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    } catch (e) { finish({ spawnError: String(e?.message || e) }); return; }
    child.on('error', (e) => { if (!child.pid) finish({ spawnError: String(e?.message || e) }); });
    child.stdout.on('data', (d) => outs.push(d));
    child.stderr.on('data', (d) => errs.push(d));
    for (const s of [child.stdin, child.stdout, child.stderr]) s.on('error', () => { /* the child ended first: 'close' reports it */ });
    // the child ended: its own limit no longer applies; 'close' (the pipes) is waited for graceMs at most
    child.on('exit', (c) => { code = c; clearTimeout(timer); later(); });
    child.on('close', (c) => { code = timedOut || aborted ? null : c; finish({}); });
    timer = setTimeout(() => { timedOut = true; stop(); }, timeoutMs);
    signal?.addEventListener('abort', onAbort, { once: true });
    try { child.stdin.end(stdin == null ? undefined : Buffer.from(String(stdin), 'utf8')); } catch { /* 'error' and 'close' report it */ }
  });
}
