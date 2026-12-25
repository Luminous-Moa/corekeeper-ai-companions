// table.mjs — which way, model and effort each character and each role calls with. The defaults are defaults.json (in
// git); the user's config.json (under the bridge home, or AI_BRIDGE_CONFIG) may replace fields of a character or role
// under "characters" / "roles", and every field left out keeps its default. A wrong entry is an Error with one line
// saying what to fix: the bridge stops on it.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { bridgeHome } from './home.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const WAYS = ['claude-cli', 'codex-cli', 'anthropic-api', 'openai-api', 'gemini-api'];
const CLAUDE_EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'], OPENAI_EFFORTS = ['none', 'minimal', 'low', 'medium', 'high', 'xhigh'], GEMINI_EFFORTS = ['minimal', 'low', 'medium', 'high', 'xhigh'];
export const EFFORTS = { 'claude-cli': CLAUDE_EFFORTS, 'anthropic-api': CLAUDE_EFFORTS, 'codex-cli': OPENAI_EFFORTS, 'openai-api': OPENAI_EFFORTS, 'gemini-api': GEMINI_EFFORTS };
const FIELDS = ['way', 'model', 'effort'];
export const MODEL_RE = /^[A-Za-z0-9][\w.:-]*$/;   // never a leading '-' (it would read as a CLI flag)

// The table in git: {characters, roles, ways}, a fresh copy each time.
export const defaults = () => JSON.parse(fs.readFileSync(path.join(HERE, 'defaults.json'), 'utf8'));

// Where the user's settings are: AI_BRIDGE_CONFIG, else <bridge home>\config.json.
export const configPath = (env = process.env) => env.AI_BRIDGE_CONFIG || path.join(bridgeHome(env), 'config.json');

export const DEFAULT_PORT = 8331;
export function resolvePort(envPort, cfgPort) {
  const raw = String(envPort ?? '').trim();
  if (raw) {
    if (/^\d+$/.test(raw) && Number(raw) <= 65535) return Number(raw);
    throw new Error(`잘못된 포트 값(AI_BRIDGE_PORT=${envPort})`);
  }
  if (cfgPort === undefined) return DEFAULT_PORT;
  if (Number.isInteger(cfgPort) && cfgPort >= 1 && cfgPort <= 65535) return cfgPort;
  throw new Error(`잘못된 포트 값(config.port=${JSON.stringify(cfgPort)})`);
}

// The user's settings object ({} when there is no file).
export function readConfig(env = process.env) {
  const f = configPath(env);
  if (!fs.existsSync(f)) return {};
  let cfg;
  try { cfg = JSON.parse(fs.readFileSync(f, 'utf8').replace(/^﻿/, '')); } catch (e) { throw new Error(`설정 파일을 읽지 못함: ${f}: ${e.message}`); }
  if (!cfg || typeof cfg !== 'object' || Array.isArray(cfg)) throw new Error(`설정 파일이 JSON 객체가 아님: ${f}`);
  return cfg;
}

const isObj = (o) => !!o && typeof o === 'object' && !Array.isArray(o);

// What is wrong with a way / model / effort, as '<field>: <why>' (null when nothing is).
export function entryProblem({ way, model, effort } = {}) {
  if (!WAYS.includes(way)) return `way: 모르는 방식 ${JSON.stringify(way)} (${WAYS.join(', ')})`;
  if (typeof model !== 'string' || !MODEL_RE.test(model)) return `model: 모델 이름이 아님 ${JSON.stringify(model)}`;
  if (!EFFORTS[way].includes(effort)) return `effort: ${way}에 없는 강도 ${JSON.stringify(effort)} (${EFFORTS[way].join(', ')})`;
  return null;
}

function checkEntry(e, where) {
  const p = entryProblem(e);
  if (p) throw new Error(`설정 ${where}.${p}`);
}

function overlay(base, user, group) {
  if (user === undefined) return base;
  if (!isObj(user)) throw new Error(`설정 ${group}: 객체가 아님`);
  const out = { ...base };
  for (const [id, e] of Object.entries(user)) {
    if (!(id in base)) throw new Error(`설정 ${group}.${id}: 모르는 이름 (${Object.keys(base).join(', ')})`);
    if (!isObj(e)) throw new Error(`설정 ${group}.${id}: 객체가 아님`);
    const extra = Object.keys(e).filter((k) => !FIELDS.includes(k));
    if (extra.length) throw new Error(`설정 ${group}.${id}: 모르는 칸 ${extra.join(', ')} (${FIELDS.join(', ')})`);
    out[id] = { ...base[id], ...e };
  }
  return out;
}

// The table the bridge uses: defaults with the user's characters / roles laid over, every entry checked.
export function makeTable(userCfg = {}, base = defaults()) {
  const table = { characters: overlay(base.characters, userCfg?.characters, 'characters'), roles: overlay(base.roles, userCfg?.roles, 'roles') };
  for (const g of ['characters', 'roles']) for (const [id, e] of Object.entries(table[g])) checkEntry(e, `${g}.${id}`);
  return table;
}

// The entry a call tag uses: 'role:<role>' a role, 'judge:<member>' and '<member>' that character; null when none.
export function entryOf(table, tag) {
  const t = String(tag || '');
  if (t.startsWith('role:')) return table.roles[t.slice(5)] || null;
  return table.characters[t.startsWith('judge:') ? t.slice(6) : t] || null;
}

// The short name the bridge's records and replies carry in their "cli" field.
export const cliName = (way) => ({ 'claude-cli': 'claude', 'codex-cli': 'codex' })[way] || way;

// The ways the table uses, each once.
export const waysOf = (table) => [...new Set([...Object.values(table.characters), ...Object.values(table.roles)].map((e) => e.way))];

// Valid ways used by active upperStrategy config (upperStrategy.way and upperStrategy.byMember[*].way), each once.
export function upperStrategyWays(cfg, table = null, { stratOn } = {}) {
  const u = cfg?.upperStrategy;
  const on = typeof stratOn === 'boolean' ? stratOn : (u === true || (isObj(u) && u.on === true));
  if (!on) return [];
  const uObj = isObj(u) ? u : {};
  const validMembers = table?.characters ? Object.keys(table.characters) : ['claude', 'gpt', 'gemini', 'grok'];
  const validSet = new Set(validMembers);
  const members = (Array.isArray(uObj.members) ? uObj.members : validMembers).filter((id) => validSet.has(id));
  if (!members.length) return [];
  const out = new Set();
  const add = (w) => { if (typeof w === 'string' && WAYS.includes(w.trim())) out.add(w.trim()); };
  for (const id of members) {
    const mOvr = isObj(uObj.byMember?.[id]) ? uObj.byMember[id] : null;
    add(mOvr?.way ?? uObj.way ?? table?.characters?.[id]?.way);
  }
  return [...out];
}

// Characters and roles share the way's default model and effort when setup omits the model.
export function wayDefault(_group, _id, way, base = defaults()) {
  return { ...base.ways?.[way] };
}

// A model whose name does not look like the way's company (Anthropic: claude-…; Google: gemini-…; OpenAI: neither),
// as one line; null when it looks right. A warning only: model names may change.
export function modelWarning({ way, model } = {}) {
  const m = String(model || '');
  const claude = /^claude-/i.test(m);
  const gemini = /^gemini-/i.test(m);
  if ((way === 'claude-cli' || way === 'anthropic-api') && !claude) return `${model}은 ${way}(Anthropic)의 모델 이름 같지 않음`;
  if ((way === 'codex-cli' || way === 'openai-api') && (claude || gemini)) return `${model}은 ${way}(OpenAI)의 모델 이름 같지 않음`;
  if (way === 'gemini-api' && !gemini) return `${model}은 ${way}(Google)의 모델 이름 같지 않음`;
  return null;
}
