// common.mjs — what the setup commands share: the context they run in (environment, bridge home, setup folder,
// terminal, child starters — all replaceable in tests), the two gates in front of every command that takes a secret,
// hidden input, clearing the window with its scroll-back, and the short PATH npm and postinstall scripts run with.
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { bridgeHome, resolveCliDir } from '../../ai-bridge/llm/home.mjs';

export const SETUP_DIR = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
export const cliDirOf = (ctx) => ctx.cliDir || resolveCliDir(ctx.env, ctx.setupDir);

// A child on this window's own console (setup-token, codex login, cls): resolves its exit code (null when it did not
// start). bin: a path, or [binary, ...arguments before args].
export function spawnInherit(bin, args, { env, cwd } = {}) {
  const [exe, ...pre] = [].concat(bin);
  return new Promise((resolve) => {
    let child;
    try { child = spawn(exe, [...pre, ...args], { env, cwd, stdio: 'inherit' }); } catch { resolve(null); return; }
    child.on('error', () => resolve(null));
    child.on('close', (code) => resolve(code));
  });
}

// Text read masked with '*' (raw mode); escape sequences and control characters dropped. Input that goes on within
// settleMs after an Enter (a paste broken over lines) is joined to it, so nothing of it is left for the shell. null on
// Ctrl+C.
export function readHidden(ctx, prompt, settleMs = 150) {
  const { stdin, stdout } = ctx;
  stdout.write(prompt);
  return new Promise((resolve) => {
    const chars = [];
    let esc = 0, settle = null, ended = false;   // esc: 1 after ESC, 2 inside "ESC [" until its final letter or ~
    const was = stdin.isRaw;
    const done = (v) => {
      if (ended) return;
      ended = true; clearTimeout(settle); stdin.off('data', on);
      try { stdin.setRawMode?.(!!was); } catch { /* */ }
      stdin.pause(); while (stdin.read?.() != null) { /* drop what is left */ }
      stdout.write('\n'); resolve(v);
    };
    const on = (d) => {
      for (const ch of String(d)) {
        if (esc) { if (esc === 1 && ch === '[') esc = 2; else if (esc === 1 || /[~A-Za-z]/.test(ch)) esc = 0; continue; }
        if (ch === '\x1b') { esc = 1; continue; }
        if (ch === '\u0003') return done(null);
        if (ch === '\r' || ch === '\n') { clearTimeout(settle); settle = setTimeout(() => done(chars.join('').trim()), settleMs); continue; }
        if (ch === '\b' || ch === '\x7f') { if (chars.length) { chars.pop(); stdout.write('\b \b'); } }
        else if (ch >= ' ') { chars.push(ch); stdout.write('*'); if (settle) { clearTimeout(settle); settle = setTimeout(() => done(chars.join('').trim()), settleMs); } }
      }
    };
    try { stdin.setRawMode?.(true); } catch { /* */ }
    stdin.setEncoding?.('utf8');
    stdin.on('data', on);
    stdin.resume();
  });
}

// Reads one line in normal (cooked) console mode so mouse selection and copy stay enabled on Windows before raw input.
// Returns the trimmed line (empty when the user copies then presses Enter), or null on Ctrl+C / EOF.
export function waitLine(ctx, prompt) {
  const { stdin, stdout } = ctx;
  try { stdin.setRawMode?.(false); } catch { /* */ }
  stdout.write(prompt);
  return new Promise((resolve) => {
    let s = '', ended = false;
    const done = (v) => {
      if (ended) return;
      ended = true;
      stdin.off('data', on); stdin.off('end', onEnd); process.off('SIGINT', onInt);
      stdin.pause();
      resolve(v);
    };
    const onEnd = () => done(null);
    const onInt = () => { stdout.write('\n'); done(null); };
    const on = (d) => {
      const str = String(d);
      const nl = str.search(/[\r\n]/);
      if (nl >= 0) return done((s + str.slice(0, nl)).trim());
      s += str;
    };
    stdin.setEncoding?.('utf8');
    stdin.on('data', on);
    stdin.once('end', onEnd);
    process.once('SIGINT', onInt);
    stdin.resume();
  });
}

// A pasted token or key as stored: no whitespace or line breaks anywhere (neither kind has any), one pair of
// surrounding quotes taken off.
export const cleanSecret = (v) => String(v ?? '').replace(/\s+/g, '').replace(/^(["'])(.*)\1$/, '$2');

// The one line for a secret store that cannot be read or written (DPAPI of another user / PC, PowerShell blocked).
export const storeLine = (ctx, e) => `비밀값 저장소를 열지 못함: ${e?.message || e} — 다른 사용자·PC의 파일이면 ${ctx.home}\\secrets.dat을 지우고 다시 넣으세요.`;

export function makeCtx(over = {}) {
  const ctx = {
    env: process.env, setupDir: SETUP_DIR, stdin: process.stdin, stdout: process.stdout, bins: {}, npm: null,
    spawnInherit, waitLine: (c, p) => waitLine(c, p), readHidden: (c, p) => readHidden(c, p), now: () => new Date(), ...over,
  };
  ctx.home = over.home || bridgeHome(ctx.env);
  ctx.out = over.out || ((line) => ctx.stdout.write(`${line}\n`));
  ctx.today = () => today(ctx.now());
  return ctx;
}

// An environment variable by name without case (a copied environment object loses Windows' own lookup).
export const envGet = (env, name) => { const k = Object.keys(env || {}).find((x) => x.toLowerCase() === name.toLowerCase()); return k ? env[k] : undefined; };

export const today = (d = new Date()) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;

// Environment variables agent tools leave in the processes they start.
// (TERM=dumb, which codex's shell tool sets, counts as one too: a person's PowerShell window does not have it.)
export const AGENT_MARKERS = ['CLAUDECODE', 'CLAUDE_CODE_ENTRYPOINT', 'CODEX_SANDBOX', 'CODEX_SANDBOX_NETWORK_DISABLED', 'CODEX_CI', 'CODEX_THREAD_ID', 'ANTIGRAVITY_AGENT'];
export const GATE_LINE = '이 명령은 사용자가 자기 PowerShell 창에서 직접 실행해야 합니다(에이전트·편집기 터미널이 아닌 새 창).';

// The two gates of a command that takes a secret: a terminal on both stdin and stdout, and no agent marker. Prints the
// one line and gives false when either fails (the caller exits 2 before starting anything).
export function gatesOpen(ctx) {
  const tty = !!(ctx.stdin.isTTY && ctx.stdout.isTTY);
  const marked = AGENT_MARKERS.some((k) => !!envGet(ctx.env, k)) || envGet(ctx.env, 'TERM') === 'dumb';
  if (tty && !marked) return true;
  ctx.out(GATE_LINE);
  return false;
}

// Clears the visible window and its scroll-back: the VT sequences (Windows Terminal, conhost with VT), then cls on
// this console (conhost keeps its scroll-back in the screen buffer that cls clears).
export async function clearWindow(ctx) {
  ctx.stdout.write('\x1b[H\x1b[2J\x1b[3J');
  const comspec = envGet(ctx.env, 'ComSpec') || path.join(envGet(ctx.env, 'SystemRoot') || 'C:\\Windows', 'System32', 'cmd.exe');
  await ctx.spawnInherit(comspec, ['/d', '/c', 'cls'], { env: ctx.env });
}

// PATH for npm and postinstall scripts: node's folder and Windows' own (a very long PATH keeps cmd.exe from finding node).
export function shortPath(env = process.env) {
  const win = envGet(env, 'SystemRoot') || 'C:\\Windows';
  return [path.dirname(process.execPath), path.join(win, 'System32'), win, path.join(win, 'System32', 'WindowsPowerShell', 'v1.0')].join(';');
}

// The bridge home's folders (made if missing): claude-config, codex-home, work.
export function makeHome(home) {
  for (const d of ['', 'claude-config', 'codex-home', 'work']) fs.mkdirSync(path.join(home, d), { recursive: true });
}

export const readJson = (f, dflt = null) => { try { return JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '')); } catch { return dflt; } };
