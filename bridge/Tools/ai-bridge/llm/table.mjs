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
export const DECISION_WAYS = ['gemini-decision', 'liquid-decision', 'celeris-decision'];   // answer one multiple-choice question (decision-api.mjs)
export const DECISION_ONLY_ROLES = ['precisionTactic'];
export const DECISION_ROLES = ['exploreDir', 'bossTactic', 'moveTactic', ...DECISION_ONLY_ROLES];   // roles whose question is a multiple-choice pick
const CLAUDE_EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'], OPENAI_EFFORTS = ['none', 'minimal', 'low', 'medium', 'high', 'xhigh'], GEMINI_EFFORTS = ['minimal', 'low', 'medium', 'high', 'xhigh'];
export const EFFORTS = { 'claude-cli': CLAUDE_EFFORTS, 'anthropic-api': CLAUDE_EFFORTS, 'codex-cli': OPENAI_EFFORTS, 'openai-api': OPENAI_EFFORTS, 'gemini-api': GEMINI_EFFORTS, ...Object.fromEntries(DECISION_WAYS.map((w) => [w, ['none']])) };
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

// What is wrong with a way / model / effort, as '<field>: <why>' (null when nothing is). role: the role's name; none for a
// character or the deep thought.
export function entryProblem({ way, model, effort } = {}, role = null) {
  if (DECISION_ONLY_ROLES.includes(role) && !DECISION_WAYS.includes(way))
    return `way: role:${role}은 결정모델(${DECISION_WAYS.join(', ')})만 쓸 수 있음 (받은 값: ${JSON.stringify(way)})`;
  const ways = DECISION_ROLES.includes(role) ? [...WAYS, ...DECISION_WAYS] : WAYS;
  if (DECISION_WAYS.includes(way) && !ways.includes(way)) return `way: ${way}은 ${DECISION_ROLES.map((r) => `role:${r}`).join('·')}에서만 쓸 수 있음 (${ways.join(', ')})`;
  if (!ways.includes(way)) return `way: 모르는 방식 ${JSON.stringify(way)} (${ways.join(', ')})`;
  if (typeof model !== 'string' || !MODEL_RE.test(model)) return `model: 모델 이름이 아님 ${JSON.stringify(model)}`;
  if (!EFFORTS[way].includes(effort)) return `effort: ${way}에 없는 강도 ${JSON.stringify(effort)} (${EFFORTS[way].join(', ')})`;
  return null;
}

function checkEntry(e, where, role) {
  const p = entryProblem(e, role);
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
  for (const g of ['characters', 'roles']) for (const [id, e] of Object.entries(table[g])) checkEntry(e, `${g}.${id}`, g === 'roles' ? id : null);
  return table;
}

// The role a call tag names; null for a character's.
export const roleOf = (tag) => (String(tag || '').startsWith('role:') ? String(tag).slice(5) : null);

// The entry a call tag uses: 'role:<role>' a role, 'judge:<member>' and '<member>' that character; null when none.
export function entryOf(table, tag) {
  const t = String(tag || ''), role = roleOf(t);
  if (role !== null) return table.roles[role] || null;
  return table.characters[t.startsWith('judge:') ? t.slice(6) : t] || null;
}

// The short name the bridge's records and replies carry in their "cli" field.
export const cliName = (way) => ({ 'claude-cli': 'claude', 'codex-cli': 'codex' })[way] || way;

// The ways the table uses, each once.
export const waysOf = (table) => [...new Set([...Object.values(table.characters), ...Object.values(table.roles)].map((e) => e.way))];

export const requiredWaysOf = (table) => waysOf({
  characters: table.characters,
  roles: Object.fromEntries(Object.entries(table.roles).filter(([id]) => !DECISION_ONLY_ROLES.includes(id))),
});

const DEFAULT_UPPER_MEMBERS = ['claude', 'gpt', 'gemini', 'grok'];
const isOpenAiWay = (w) => w === 'codex-cli' || w === 'openai-api';
const isGeminiWay = (w) => w === 'gemini-api';
const trimStr = (v) => (typeof v === 'string' ? v.trim() : '');
const pickExplicit = (...vals) => {
  for (const v of vals) {
    if (v !== undefined && v !== null) return typeof v === 'string' ? v.trim() : v;
  }
  return undefined;
};

// Resolved { way, model, effort } for one member's upperStrategy (deep-thought) session.
export function upperStrategyEntry(member, cfg = {}, table = null) {
  const u = isObj(cfg?.upperStrategy) ? cfg.upperStrategy : {};
  const mOvr = isObj(u.byMember?.[member]) ? u.byMember[member] : {};
  const charWay = table?.characters?.[member]?.way;
  const explicitWay = pickExplicit(mOvr.way, u.way);
  const way = explicitWay !== undefined ? explicitWay : (trimStr(charWay) || 'claude-cli');
  const openAi = isOpenAiWay(way);
  const gemini = isGeminiWay(way);
  const sharedWay = trimStr(u.way);
  const sharedModel = pickExplicit(u.model);
  const modelMatchesWay = typeof sharedModel === 'string' && sharedModel
    ? (sharedWay
      ? sharedWay === way
      : (gemini ? /^gemini-/i.test(sharedModel) : openAi ? !/^(?:claude|gemini)-/i.test(sharedModel) : /^claude-/i.test(sharedModel)))
    : (sharedModel !== undefined);
  const providerModel = gemini ? u.geminiModel : (openAi ? u.codexModel : u.claudeModel);
  const defaultModel = gemini ? 'gemini-4-neon' : (openAi ? 'gpt-6.2-sol' : 'claude-opus-5-6');
  const explicitModel = pickExplicit(mOvr.model, providerModel, modelMatchesWay ? u.model : undefined);
  const model = explicitModel !== undefined ? explicitModel : defaultModel;
  const providerEffort = gemini ? u.geminiEffort : (openAi ? u.codexEffort : u.claudeEffort);
  const explicitEffort = pickExplicit(mOvr.effort, providerEffort, u.effort);
  const effort = explicitEffort !== undefined ? explicitEffort : 'medium';
  return { way, model, effort };
}

// What is wrong with one resolved upperStrategy entry, as '<field>: <why>' (null when valid).
export function upperStrategyEntryProblem(entry) {
  return entryProblem(entry);
}

// Active upperStrategy entries keyed by member id (empty object when upperStrategy is off or has no valid members).
export function upperStrategyEntries(cfg, table = null, { stratOn } = {}) {
  const u = cfg?.upperStrategy;
  const on = typeof stratOn === 'boolean' ? stratOn : !(u === false || (isObj(u) && u.on === false));
  if (!on) return {};
  const uObj = isObj(u) ? u : {};
  const validMembers = table?.characters ? Object.keys(table.characters) : DEFAULT_UPPER_MEMBERS;
  const validSet = new Set(validMembers);
  const members = (Array.isArray(uObj.members) ? uObj.members : validMembers).filter((id) => validSet.has(id));
  const out = {};
  for (const id of members) out[id] = upperStrategyEntry(id, cfg, table);
  return out;
}

// Valid ways used by active upperStrategy config (upperStrategy.way and upperStrategy.byMember[*].way), each once.
export function upperStrategyWays(cfg, table = null, { stratOn } = {}) {
  const entries = upperStrategyEntries(cfg, table, { stratOn });
  const out = new Set();
  for (const e of Object.values(entries)) {
    if (typeof e.way === 'string' && WAYS.includes(e.way)) out.add(e.way);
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
  if ((way === 'gemini-api' || way === 'gemini-decision') && !gemini) return `${model}은 ${way}(Google)의 모델 이름 같지 않음`;
  return null;
}
