// secrets.mjs — the bridge's secret store and the masking of secrets in anything printed or logged.
// secrets.dat (under the bridge home) holds one JSON object {name: {value, saved}} encrypted with Windows DPAPI for the
// current user. Node has no DPAPI, so a fixed Windows PowerShell script does Protect / Unprotect: only base64 crosses
// its stdin and stdout (the console code page cannot break UTF-8 that way) and no secret is ever a command-line
// argument. Error texts carry no secret value and no base64 run.
import fs from 'node:fs';
import path from 'node:path';
import { run } from './run.mjs';

export const SECRET_NAMES = ['anthropic_key', 'openai_key', 'gemini_key', 'celeris_key', 'liquid_key'];
// Legacy secret keys accepted only for removal/migration cleanup (never writable via putSecret).
const LEGACY_SECRET_NAMES = ['claude_token'];

export const secretsFile = (home) => path.join(home, 'secrets.dat');

// On failure the script writes only the innermost exception's type name (ASCII; the console code page garbles messages).
const psScript = (op) => "$ErrorActionPreference = 'Stop'; try { " + [
  'Add-Type -AssemblyName System.Security',
  '$b = [Convert]::FromBase64String([Console]::In.ReadToEnd().Trim())',
  `$o = [System.Security.Cryptography.ProtectedData]::${op}($b, $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)`,
  '[Console]::Out.Write([Convert]::ToBase64String($o))',
].join('; ') + ' } catch { $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }; [Console]::Error.Write($e.GetType().FullName); exit 1 }';

const quiet = (s) => String(s || '').replace(/[A-Za-z0-9+/=]{24,}/g, '[…]').replace(/\s+/g, ' ').trim().slice(0, 200);
const PS_EXE = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');

// DPAPI (CurrentUser) on bytes: op 'Protect' or 'Unprotect'. Throws an Error whose text has no input or output bytes.
export async function dpapi(op, bytes, { exe = PS_EXE, timeoutMs = 30000 } = {}) {
  if (op !== 'Protect' && op !== 'Unprotect') throw new Error(`DPAPI: 모르는 동작 ${op}`);
  if (process.platform !== 'win32') throw new Error('DPAPI: Windows에서만 됨');
  const r = await run({ bin: exe, args: ['-NoProfile', '-NonInteractive', '-Command', psScript(op)], stdin: Buffer.from(bytes).toString('base64'), timeoutMs });
  const out = r.out.trim();
  if (r.spawnError) throw new Error(`DPAPI ${op}: PowerShell을 띄우지 못함 (${quiet(r.spawnError)})`);
  if (r.timedOut) throw new Error(`DPAPI ${op}: 시간 넘김`);
  if (r.code !== 0 || !/^[A-Za-z0-9+/]*={0,2}$/.test(out)) throw new Error(`DPAPI ${op} 실패 (exit ${r.code}) ${quiet(r.err)}`.trim());
  return Buffer.from(out, 'base64');
}

// The stored object ({} when there is no file).
export async function readSecrets(home, opts = {}) {
  const f = secretsFile(home);
  if (!fs.existsSync(f)) return {};
  const blob = Buffer.from(fs.readFileSync(f, 'ascii').trim(), 'base64');
  const plain = await dpapi('Unprotect', blob, opts);
  let data;
  try { data = JSON.parse(plain.toString('utf8')); } catch { throw new Error('secrets.dat: 푼 내용이 JSON이 아님'); }
  if (!data || typeof data !== 'object' || Array.isArray(data)) throw new Error('secrets.dat: 푼 내용이 객체가 아님');
  return data;
}

// Replaces secrets.dat with data (written to a side file, then renamed over the old one).
export async function writeSecrets(home, data, opts = {}) {
  fs.mkdirSync(home, { recursive: true });
  const blob = await dpapi('Protect', Buffer.from(JSON.stringify(data), 'utf8'), opts);
  const f = secretsFile(home), tmp = `${f}.${process.pid}.tmp`;
  fs.writeFileSync(tmp, blob.toString('base64'), 'ascii');
  fs.renameSync(tmp, f);
}

const checkName = (name) => { if (!SECRET_NAMES.includes(name)) throw new Error(`비밀값 이름이 아님: ${String(name).slice(0, 40)} (${SECRET_NAMES.join(', ')})`); };
const today = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };

// Stores one secret (the others kept), with the day it was saved.
export async function putSecret(home, name, value, { saved = today(), ...opts } = {}) {
  checkName(name);
  if (typeof value !== 'string' || !value) throw new Error(`${name}: 빈 값`);
  const data = await readSecrets(home, opts);
  data[name] = { value, saved };
  await writeSecrets(home, data, opts);
}

// Removes one secret (or a legacy secret key during migration cleanup); false when it was not there.
export async function dropSecret(home, name, opts = {}) {
  if (!SECRET_NAMES.includes(name) && !LEGACY_SECRET_NAMES.includes(name)) checkName(name);
  const data = await readSecrets(home, opts);
  if (!(name in data)) return false;
  delete data[name];
  await writeSecrets(home, data, opts);
  return true;
}

export const secretValue = (data, name) => (typeof data?.[name]?.value === 'string' ? data[name].value : null);

export const hasLegacyClaudeToken = (data) => !!secretValue(data, 'claude_token');

// What may be shown about the store: per name, whether it is there and the day it was saved. Never a value.
export function secretStatus(data) {
  return Object.fromEntries(SECRET_NAMES.map((n) => [n, secretValue(data, n) ? { has: true, saved: String(data[n].saved || '') } : { has: false }]));
}

// s with every given secret value and every key-shaped run masked. Non-strings come back as they are.
export function redact(s, values = []) {
  if (typeof s !== 'string') return s;
  let t = s;
  for (const v of [...values].filter((x) => typeof x === 'string' && x).sort((a, b) => b.length - a.length)) t = t.split(v).join('[redacted]');
  return t.replace(/sk-ant-[\w-]{10,}/g, '[redacted]').replace(/sk-(proj-)?[\w-]{20,}/g, '[redacted]').replace(/AIza[0-9A-Za-z_-]{20,}/g, '[redacted]').replace(/Bearer\s+\S+/g, 'Bearer [redacted]')
    .replace(/eyJ[\w-]{10,}\.[\w-]{10,}\.[\w-]{10,}/g, '[redacted]');
}

// redact() bound to the values of a store object (including any unmigrated legacy secret).
export const redactorOf = (data) => {
  const values = [...SECRET_NAMES, ...LEGACY_SECRET_NAMES].map((n) => secretValue(data, n)).filter(Boolean);
  return (s) => redact(s, values);
};
