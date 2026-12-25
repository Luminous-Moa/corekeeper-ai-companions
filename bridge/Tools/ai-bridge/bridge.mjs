// ai-bridge — local HTTP bridge (127.0.0.1:8331) between the Core Keeper AI mod and the LLM layer (llm/).
//
// - Each character and role calls through llm/index.mjs according to the character/role table (llm/defaults.json +
//   user config.json). Secrets are decrypted once at start from <AI_BRIDGE_HOME>\secrets.dat via DPAPI; API-key
//   environment variables are stripped at start and child CLIs run in isolated config folders.
// - One plan per member at a time (409 busy); different members run concurrently. Memory recall (recall-loop.mjs)
//   and prompt assembly (assemble.mjs, select.mjs) run inside each /v1/plan deadline (DEADLINE_SEC).
// - API (127.0.0.1:8331):
//   GET  /v1/health            -> {ok, members: {<id>: {...}}, busy, cli_versions?, version_warning?}
//   POST /v1/plan  {member, world, report_id, goal_rev, report} -> {ok, ms, answer|null, raw, error, ..., recall_summary}
//   POST /v1/judge {member, world, kind:"base_area"|"base_plan"|"farm_plan", base:{id,x,y}, map_text, map_hash, prompt_rev, host_notes?, prefix_text?, timeout_sec?, system_mode?}
//                  -> {ok, ms, kind, world, base, map_hash, prompt_rev, answer|null, raw, error, ...}
// - Logs: logs/plan.jsonl, logs/judge.jsonl, logs/recall.jsonl, logs/prompts/ (when dump is on).

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

export function nodeProblem(version = process.versions.node) {
  const major = Number(String(version).split('.')[0]);
  return major >= 24 ? null : `Node 24 이상이 필요합니다(지금 v${version}).`;
}

// Formats codex_helpers events from llm.check() for bridge start console lines.
export function formatCodexHelpers(o) {
  if (o?.event !== 'codex_helpers') return [];
  const lines = [`ai-bridge: codex helpers lock=${o.lock} noLock=${o.noLock}`];
  if (o.warn) lines.push(`ai-bridge: 경고: codex 도우미 폴더(.lock 없음)가 ${o.noLock}개(1000개 초과)`);
  return lines;
}

const LOCAL_HOST_RE = /^(?:127\.0\.0\.1|localhost|\[::1\])(?::(\d{1,5}))?$/i;

// Rejects cross-origin browser requests, DNS rebinding hosts, and non-JSON POST bodies on the local server.
export function httpGuard(req) {
  const host = String(req?.headers?.host || '').trim();
  const hm = LOCAL_HOST_RE.exec(host);
  const hport = hm?.[1] ? Number(hm[1]) : null;
  if (!hm || (hport !== null && (hport < 1 || hport > 65535))) return { status: 403, out: { ok: false, error: 'forbidden', detail: 'bad host' } };
  if (Object.hasOwn(req?.headers || {}, 'origin')) return { status: 403, out: { ok: false, error: 'forbidden', detail: 'origin not allowed' } };
  if (req?.method === 'POST') {
    const media = String(req?.headers?.['content-type'] || '').split(';')[0].trim().toLowerCase();
    if (media !== 'application/json') return { status: 415, out: { ok: false, error: 'unsupported media type', detail: 'Content-Type must be application/json' } };
  }
  return null;
}

export function readTailLines(file, maxBytes = 2 * 1024 * 1024, maxLines = 2000) {
  if (maxBytes <= 0 || maxLines <= 0) return [];
  let fd;
  try { fd = fs.openSync(file, 'r'); }
  catch (err) {
    if (err.code === 'ENOENT') return [];
    throw err;
  }
  try {
    const { size } = fs.fstatSync(fd);
    if (!size) return [];
    const offset = Math.max(0, size - maxBytes);
    const buf = Buffer.alloc(size - offset);
    let read = 0;
    while (read < buf.length) {
      const n = fs.readSync(fd, buf, read, buf.length - read, offset + read);
      if (!n) break;
      read += n;
    }
    const lines = buf.toString('utf8', 0, read).split(/\r?\n/);
    if (offset) lines.shift(); // The first line may start inside a UTF-8 character.
    return lines.filter(Boolean).slice(-maxLines);
  } finally {
    fs.closeSync(fd);
  }
}

const isMain = () => {
  if (!process.argv[1]) return false;
  const a = path.resolve(process.argv[1]), b = fileURLToPath(import.meta.url);
  return process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;
};

export { resolvePort } from './llm/table.mjs';

async function start() {
  const badNode = nodeProblem();
  if (badNode) {
    console.error(badNode);
    process.exit(1);
  }

  for (const k of [
    'ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'ANTHROPIC_PROFILE', 'ANTHROPIC_BASE_URL', 'ANTHROPIC_CUSTOM_HEADERS',
    'CLAUDE_CODE_OAUTH_TOKEN',
    'OPENAI_API_KEY', 'OPENAI_BASE_URL', 'OPENAI_ORG_ID', 'OPENAI_PROJECT_ID', 'OPENAI_ADMIN_KEY', 'OPENAI_CUSTOM_HEADERS',
    'GEMINI_API_KEY', 'GOOGLE_API_KEY', 'XAI_API_KEY',
  ]) delete process.env[k];

  const [
    { default: http },
    { AIPLAYERS, findGame, withTimeHelp },
    { createPreflight },
    { createPlan },
    { createSelector },
    { createFront },
    { createNsObserve, MARK: MARK_NSOBS, MARK_OFF: MARK_NSOBS_OFF },
    { errNotFound, errBridge },
    { createJudge, checkJudgeEffort },
    { createLasting },
    { createRoleCheck },
    { createFailRecheck, OFF_FILE: FAIL_RECHECK_OFF },
    { createStrategy, MARK_ON: STRAT_ON, MARK_OFF: STRAT_OFF },
    { createSurfaceMultiturn, MARK_ON: SURF_ON, MARK_OFF: SURF_OFF },
    { createItemNames },
    { createLlm },
    { configPath, readConfig, makeTable, cliName, waysOf, WAYS, modelWarning, resolvePort },
    { readSecrets, secretValue },
    { bridgeHome, SETUP_DIR, resolveRuntimeCliDir },
  ] = await Promise.all([
    import('node:http'),
    import('./memory.mjs'),
    import('./preflight.mjs'),
    import('./plan.mjs'),
    import('./select.mjs'),
    import('./front.mjs'),
    import('./nonspeech-observe.mjs'),
    import('./protocol.mjs'),
    import('./judge.mjs'),
    import('./lasting.mjs'),
    import('./role-check.mjs'),
    import('./fail-recheck.mjs'),
    import('./strategy.mjs'),
    import('./surface-multiturn.mjs'),
    import('./item-names.mjs'),
    import('./llm/index.mjs'),
    import('./llm/table.mjs'),
    import('./llm/secrets.mjs'),
    import('./llm/home.mjs'),
  ]);

  const HERE = path.dirname(fileURLToPath(import.meta.url));
  const HOME = bridgeHome();
  const DEADLINE_SEC = 120;

  const NAMES = { claude: 'Claude', gpt: 'ChatGPT', gemini: 'Gemini', grok: 'Grok' };

  const cfgFile = configPath();
  let userCfg, table, PORT;
  try {
    userCfg = readConfig();
    PORT = resolvePort(process.env.AI_BRIDGE_PORT, userCfg.port);
    table = makeTable(userCfg, undefined, cfgFile);
  } catch (e) {
    console.error(`ai-bridge: ${e.message}`);
    process.exit(1);
  }

  // TEST ONLY: AI_BRIDGE_FAKE_CHAT=<module> replaces llm calls and skips secret/version/login checks.
  const FAKE_CHAT = process.env.AI_BRIDGE_FAKE_CHAT ? (await import(pathToFileURL(path.resolve(process.env.AI_BRIDGE_FAKE_CHAT)).href)).default : null;

  const cfg = {
    judgeEffort: { base_plan: 'high' },
    judgeTimeoutSecByKind: { base_plan: 240 },
    memoryIndex: true,
    recall: true,
    recallBudget: { claude: 2, gpt: 2, gemini: 2, grok: 2 },
    prefetchTtlMin: 30,
    promptSelect: true,
    selectCut: true,
    selectFacts: true,
    selectBrief: true,
    nonSpeechObserve: { on: false, aReportFixed: false, budgetMs: 50 },
    promptDump: false,
    memFront: true,
    memSqlRead: 'on',
    lastJoinOrders: { on: true, maxGapHours: 72 },
    lasting: { on: true },
    failRecheck: { on: true, members: null },
    roleCheck: { on: true, timeoutSec: 12 },
    kgData: null,
    aiPlayers: AIPLAYERS,
    ...userCfg,
  };

  try {
    checkJudgeEffort(cfg, table);
  } catch (e) {
    console.error(`ai-bridge: ${e.message}`);
    process.exit(1);
  }

  const MEMBERS = Object.fromEntries(Object.entries(NAMES).map(([id, name]) => [id, {
    cli: cliName(table.characters[id].way), way: table.characters[id].way, name,
  }]));
  const envMembersRaw = process.env.AI_BRIDGE_MEMBERS;
  const startMembers = [...new Set((envMembersRaw || Object.keys(MEMBERS).join(',')).split(',').map((x) => x.trim()).filter((x) => Object.hasOwn(MEMBERS, x)))];
  // Only pin multiMember when AI_BRIDGE_MEMBERS explicitly configures startup membership; otherwise plan.mjs resolves per world/request.
  const multiMember = envMembersRaw ? startMembers.length > 1 : undefined;

  let secrets = {};
  if (!FAKE_CHAT) {
    try {
      secrets = await readSecrets(HOME);
    } catch (e) {
      console.error(`ai-bridge: 비밀값을 읽지 못함: ${e.message}`);
      process.exit(1);
    }
    const celKey = secretValue(secrets, 'celeris_key');
    if (celKey && !process.env.CELERIS_API_KEY) process.env.CELERIS_API_KEY = celKey;
  }

  const briefTpl = fs.readFileSync(path.join(HERE, 'brief.md'), 'utf8');
  const briefMode0 = (t, withIndex) => t.replace(/\[\[index\]\]([\s\S]*?)\[\[\/index\]\]/g, withIndex ? '$1' : '').replace(/\[\[noindex\]\]([\s\S]*?)\[\[\/noindex\]\]/g, withIndex ? '' : '$1');
  const briefMode = (t, withIndex) => withTimeHelp(briefMode0(t, withIndex), '- when ago_min:');
  const briefFor = (id) => briefMode(briefTpl, !!cfg.memoryIndex).split('{{name}}').join(MEMBERS[id].name);
  const LOGS = process.env.AI_BRIDGE_LOGS ? path.resolve(process.env.AI_BRIDGE_LOGS) : path.join(HOME, 'logs');
  fs.mkdirSync(LOGS, { recursive: true });
  const logFile = path.join(LOGS, 'plan.jsonl');
  const log = (o) => fs.appendFileSync(logFile, JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const recallLog = (o) => fs.appendFileSync(path.join(LOGS, 'recall.jsonl'), JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const llmLog = (o) => {
    log(o);
    for (const line of formatCodexHelpers(o)) console.log(line);
  };

  const llm = FAKE_CHAT ? null : createLlm({ table, secrets, home: HOME, cliDir: resolveRuntimeCliDir(process.env, SETUP_DIR), log: llmLog });
  const call = FAKE_CHAT
    ? (member, system, turn, sec, o = {}) => FAKE_CHAT(member, system, turn, sec, o)
    : (member, system, turn, sec, o = {}) => llm.call({
      tag: o.tag ?? member, ...table.characters[member], ...(o.effort ? { effort: o.effort } : {}),
      ...(o.signal ? { signal: o.signal } : {}),
      ...(o.turnPrefix ? { turnPrefix: o.turnPrefix } : {}),
      ...(o.cacheKeyHint ? { cacheKeyHint: o.cacheKeyHint } : {}),
      ...(o.noSeed ? { noSeed: true } : {}),
      ...(o.session ? { session: o.session } : {}),
      system, turn, timeoutMs: Math.round(sec * 1000),
    });

  const { game, dir: gameDir, looked: gameLooked } = findGame(cfg.kgData || undefined);
  console.log(game ? `ai-bridge: game graph ${gameDir} (${Object.keys(game.nodes).length} nodes, build ${game.game?.steamBuildId ?? '?'})`
    : `ai-bridge: game graph NOT FOUND (looked in ${gameLooked.join(' ; ')}): no game queries, object names only. Set kgData in config.json`);

  // Latency p90 per member from the last 20 calls of the member's current way.
  const lat = Object.fromEntries(Object.keys(MEMBERS).map((id) => [id, []]));
  try {
    for (const l of readTailLines(logFile)) {
      let o; try { o = JSON.parse(l); } catch { continue; }
      if (!o.member || !Object.hasOwn(MEMBERS, o.member) || !o.ok || o.cli !== MEMBERS[o.member].cli) continue;
      if (Array.isArray(o.calls)) { for (const c of o.calls) if (c.ok && c.ms) lat[o.member].push(c.ms); } else if (typeof o.ms === 'number') lat[o.member].push(o.ms);
    }
  } catch { /* no log yet */ }
  const P90_DEFAULT = { claude: 10, codex: 15, 'anthropic-api': 10, 'openai-api': 10, 'gemini-api': 10 };
  function p90Sec(id) {
    const l = lat[id].slice(-20).filter((x) => x > 0).sort((a, b) => a - b);
    const v = l.length >= 5 ? l[Math.min(l.length - 1, Math.ceil(l.length * 0.9) - 1)] / 1000 : P90_DEFAULT[MEMBERS[id]?.cli];
    return Number.isFinite(v) && v > 0 ? v : 10;
  }

  const busy = new Set();
  const sideWarnings = new Map();
  const warnedSide = new Map();
  const onSideWarnings = (ws) => {
    for (const [k, w] of Object.entries(ws || {})) {
      if (w) {
        sideWarnings.set(k, w);
        if (warnedSide.get(k) !== w) {
          warnedSide.set(k, w);
          console.log(`ai-bridge: 경고: 모드와 브리지 판이 어긋남 — ${w} (모드와 브리지를 같은 판으로 맞춰 주세요)`);
        }
      } else sideWarnings.delete(k);
    }
  };
  let cliVersions = null, testedVersions = null;
  if (!FAKE_CHAT) {
    await llm.check();
    cliVersions = await llm.versions();
    try { testedVersions = JSON.parse(fs.readFileSync(path.join(SETUP_DIR, 'tested-versions.json'), 'utf8').replace(/^\uFEFF/, '')); } catch { testedVersions = {}; }
  }
  const preflight = createPreflight({ MEMBERS, llm, busy, fake: !!FAKE_CHAT, versions: cliVersions, testedVersions, sideWarnings });
  if (!FAKE_CHAT) preflight.markChecked();
  const { health } = preflight;

  let selector = null;
  try {
    selector = createSelector({ game, briefRaw: briefMode(briefTpl, !!cfg.memoryIndex), cfg, logsDir: LOGS, multiMember });
    console.log(`ai-bridge: prompt selection ${selector.on() ? 'ON' : 'off'} ${JSON.stringify(selector.switches())} (config promptSelect / selectCut / selectFacts / selectBrief, or the files prompt-select.off / select-cut.off / select-facts.off / select-brief.off in ${LOGS}); brief split ${selector.brief.ok ? 'ok' : 'NOT USED — ' + selector.brief.why}${selector.brief.notes.length ? ' / ' + selector.brief.notes.join(' / ') : ''}`);
  } catch (e) { console.log(`ai-bridge: prompt selection NOT STARTED (${String(e.message || e).slice(0, 200)}): every call sends everything`); }
  const dumpDir = path.join(LOGS, 'prompts');
  const promptDumpOn = () => cfg.promptDump === true || fs.existsSync(path.join(LOGS, 'prompt-dump.on'));
  const promptDump = (o) => {
    if (!promptDumpOn()) return;
    fs.mkdirSync(dumpDir, { recursive: true });
    const name = `${new Date().toISOString()}-${o.member}-r${o.report_id}-${o.trigger || 'x'}.txt`.replace(/[^A-Za-z0-9.-]+/g, '_');
    const head = [`# member ${o.member} world ${o.world} report ${o.report_id} trigger ${o.trigger}`, `# select ${JSON.stringify(o.select)}`,
      `# brief ${o.brief.length} chars (sys ${o.sys_hash || '-'}), turn ${o.turn.length} chars (the first turn; a recall adds its results after it)`];
    fs.writeFileSync(path.join(dumpDir, name), [...head, '===== BRIEF =====', o.brief, '===== TURN =====', o.turn, ''].join('\n'));
  };

  const frontCall = llm ? async (system, turn, ms, o) => {
    const r = await llm.call({
      tag: 'role:front', ...table.roles.front,
      ...(o ? { model: o.model || table.roles.front.model, effort: o.effort || table.roles.front.effort, ...(o.signal ? { signal: o.signal } : {}) } : {}),
      system, turn, timeoutMs: ms,
    });
    return { ...r, err: r.ok ? '' : r.detail };
  } : null;
  const front = createFront({ cfg, logsDir: LOGS, members: MEMBERS, call: frontCall });
  { const fs0 = front.status(), fSt = llm ? llm.status('role:front') : { ready: false, detail: 'fake' };
    console.log(`ai-bridge: memory front ${front.on() ? 'ON' : 'off'} (default on; env MEM_FRONT=0, config memFront:false or file mem-front.off in ${LOGS} turns it off), chat lines ${front.chatOn() ? 'on' : 'off'} (MEM_FRONT_CHAT=0 / memFrontChat / mem-front-chat.off), cap per section by count (${Object.entries(fs0.count_n || {}).map(([k, v]) => `${k} ${v}`).join(', ')}; MEM_FRONT_N), one entry ${fs0.entry_max} chars, safety net ${fs0.safe_max} chars${fs0.gate_decision ? ', gate input with the latest decision (MEM_FRONT_GATE_DECISION)' : ''}, Celeris key ${fs0.key ? 'found' : 'NOT FOUND (the gate counts every host line as needed)'}, front LLM ${fSt.ready ? `${fSt.way} ${fSt.model} ready` : `NOT READY (${fSt.detail || 'no llm'})`}, gate ${fs0.gate_n} calls averaged (MEM_FRONT_GATE_N / memFrontGateN), need at past>=${fs0.past_t} or game>=${fs0.game_t} (memFrontPastT / memFrontGameT), input ${fs0.gate_who} (memFrontGateWho), gate chat ${fs0.gate_chat} lines (memFrontGateChat), reuse ${fs0.reuse_s} s (memFrontReuseSec)`); }

  const lastJoin = {
    on: () => !fs.existsSync(path.join(LOGS, 'last-join-orders.off'))
      && (cfg.lastJoinOrders?.on !== false || fs.existsSync(path.join(LOGS, 'last-join-orders.on'))),
    maxGapHours: () => (+cfg.lastJoinOrders?.maxGapHours > 0 ? +cfg.lastJoinOrders.maxGapHours : 72),
  };
  console.log(`ai-bridge: last-join orders ${lastJoin.on() ? 'ON' : 'off'} (config lastJoinOrders.on, default on; file last-join-orders.off / .on in ${LOGS}), max gap ${lastJoin.maxGapHours()} h`);

  const nsobs = createNsObserve({ cfg, logsDir: LOGS });
  if (nsobs.on()) { const s = nsobs.status(); console.log(`ai-bridge: nonspeech observe ${nsobs.on() ? 'ON' : 'off'} (config nonSpeechObserve.on, default off; file ${MARK_NSOBS_OFF} / ${MARK_NSOBS} in ${LOGS}), aReportFixed ${s.aReportFixed}, budget ${s.budgetMs} ms, memory database ${s.memsql ? 'on (the default: no AIPlayers/memsql.off; SQLite read beside the files)' : 'off (AIPlayers/memsql.off found: files only)'}`); }

  const memRead = {
    mode: () => (fs.existsSync(path.join(LOGS, 'memsql-read.off')) ? 'off' : fs.existsSync(path.join(LOGS, 'memsql-read.on')) ? 'on'
      : fs.existsSync(path.join(LOGS, 'memsql-read.shadow')) ? 'shadow' : ['off', 'shadow', 'on'].includes(cfg.memSqlRead) ? cfg.memSqlRead : 'on'),
    compare: () => fs.existsSync(path.join(LOGS, 'memsql-read.compare')),
    logsDir: LOGS, state: new Map(),
  };

  const lasting = createLasting({ root: cfg.aiPlayers, logsDir: LOGS, names: Object.fromEntries(Object.entries(MEMBERS).map(([id, m]) => [id, m.name])),
    on: () => cfg.lasting?.on !== false && !fs.existsSync(path.join(LOGS, 'lasting.off')) });
  console.log(`ai-bridge: lasting state ${lasting.on() ? 'ON' : 'off'} (config lasting.on, default on; file lasting.off in ${LOGS}), file <AIPlayers>/<world>/lasting.json`);

  const FAKE_ROLE_CHECK = process.env.AI_BRIDGE_FAKE_ROLE_CHECK ? (await import(pathToFileURL(path.resolve(process.env.AI_BRIDGE_FAKE_ROLE_CHECK)).href)).default : null;
  const roleCall = FAKE_ROLE_CHECK || (llm ? async (system, turn, ms, { model, effort, signal } = {}) => {
    const r = await llm.call({
      tag: 'role:roleCheck', way: table.roles.roleCheck.way,
      model: model || table.roles.roleCheck.model, effort: effort || table.roles.roleCheck.effort,
      ...(signal ? { signal } : {}),
      system, turn, timeoutMs: ms,
    });
    return { ...r, err: r.ok ? '' : r.detail };
  } : null);
  const roleCheck = createRoleCheck({
    lasting, logsDir: LOGS,
    cfg: { ...cfg.roleCheck, model: table.roles.roleCheck.model, effort: table.roles.roleCheck.effort },
    call: roleCall,
    on: () => cfg.roleCheck?.on !== false && !fs.existsSync(path.join(LOGS, 'role-check.off')),
  });
  console.log(`ai-bridge: role check ${roleCheck.on() ? 'ON' : 'off'} (config roleCheck.on, default on; file role-check.off in ${LOGS}), model ${roleCheck.settings().model} effort ${roleCheck.settings().effort}, limit ${roleCheck.settings().timeoutSec} s, list role-check-list.md`);

  const failRecheck = createFailRecheck({ logsDir: LOGS, logAnswer: () => promptDumpOn() || sceneRecord.on(), members: Array.isArray(cfg.failRecheck?.members) ? cfg.failRecheck.members : null,
    on: () => cfg.failRecheck?.on !== false && !fs.existsSync(path.join(LOGS, FAIL_RECHECK_OFF)) });
  console.log(`ai-bridge: fail recheck ${cfg.failRecheck?.on !== false && !fs.existsSync(path.join(LOGS, FAIL_RECHECK_OFF)) ? 'ON' : 'off'} (config failRecheck.on, default on; file ${FAIL_RECHECK_OFF} in ${LOGS}), members ${Array.isArray(cfg.failRecheck?.members) ? cfg.failRecheck.members.join(',') : 'all'}`);

  const { createSceneRecord } = await import('./scene-record.mjs');
  const sceneCliVersions = cliVersions ? { 'claude-cli': cliVersions['claude-cli'] ?? null, 'codex-cli': cliVersions['codex-cli'] ?? null } : null;
  const sceneRecord = createSceneRecord({ logsDir: LOGS, cfg, here: HERE, gameDir, game, cliVersions: sceneCliVersions });
  const FAKE_STRATEGY = process.env.AI_BRIDGE_FAKE_STRATEGY ? (await import(pathToFileURL(path.resolve(process.env.AI_BRIDGE_FAKE_STRATEGY)).href)).default : null;
  const strategyLlmCall = FAKE_STRATEGY
    || (llm ? (o) => llm.call(o) : async () => ({ ok: false, error: 'spawn', detail: 'no strategy llm', text: '', usage: null }));
  const memberNames = Object.fromEntries(Object.entries(MEMBERS).map(([id, m]) => [id, m.name]));
  const strategy = createStrategy({ root: cfg.aiPlayers, logsDir: LOGS, home: HOME, cfg, table, names: memberNames, game, itemNames: createItemNames(game), llmCall: strategyLlmCall, wayReady: llm ? (w) => llm.wayStatus(w) : null });
  if (!FAKE_CHAT && llm) {
    const tableWays = new Set(waysOf(table));
    const extraStratWays = [...new Set(
      Object.keys(MEMBERS)
        .filter((id) => strategy.on(id))
        .map((id) => strategy.settings(id).way)
        .filter((w) => WAYS.includes(w) && !tableWays.has(w)),
    )];
    if (extraStratWays.length) await llm.check(extraStratWays);
  }
  if (Object.keys(MEMBERS).some((id) => strategy.on(id))) {
    console.log(`ai-bridge: upper strategy ON (${Object.keys(MEMBERS).filter((id) => strategy.on(id)).join(',')}; files ${STRAT_ON}/${STRAT_OFF} in ${LOGS})`);
  }
  const surface = createSurfaceMultiturn({ root: cfg.aiPlayers, logsDir: LOGS, home: HOME, cfg, table, briefRaw: briefMode(briefTpl, !!cfg.memoryIndex) });
  if (Object.keys(MEMBERS).some((id) => surface.on(id))) {
    console.log(`ai-bridge: surface multiturn ON (${Object.keys(MEMBERS).filter((id) => surface.on(id)).join(',')}; files ${SURF_ON}/${SURF_OFF} in ${LOGS})`);
  }
  const plan = createPlan({ MEMBERS, cfg, call, game, briefFor, busy, preflight, log, recallLog, lat, p90Sec, DEADLINE_SEC, selector, promptDump, front, lastJoin, nsobs, memRead, memTime: true, lasting, roleCheck, failRecheck, strategy, surface, sceneRecord, onSideWarnings, multiMember });
  const judgeLog = (o) => fs.appendFileSync(path.join(LOGS, 'judge.jsonl'), JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const judge = createJudge({ MEMBERS, cfg, table, call, busy, preflight, log: judgeLog });

  const server = http.createServer(async (req, res) => {
    const send = (status, o) => { res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(o)); };
    try {
      const blocked = httpGuard(req);
      if (blocked) return send(blocked.status, blocked.out);
      if (req.method === 'GET' && req.url === '/v1/health') return send(200, health());
      if (req.method === 'POST' && req.url === '/v1/plan') {
        const recvAt = Date.now();
        const parts = [];
        for await (const c of req) parts.push(typeof c === 'string' ? Buffer.from(c) : c);
        const raw = Buffer.concat(parts).toString('utf8');
        const body = JSON.parse(raw || '{}');
        const reqAc = new AbortController();
        let finished = false, gone = false;
        res.on('close', () => {
          if (finished) return;
          gone = true;
          reqAc.abort();
          const member = body.member || 'claude';
          if (llm && Object.hasOwn(MEMBERS, member)) llm.cancel(member);
        });
        const { status, out } = await plan(body, recvAt, () => gone, reqAc.signal);
        finished = true;
        return send(status, out);
      }
      if (req.method === 'POST' && req.url === '/v1/judge') {
        const recvAt = Date.now();
        const parts = [];
        for await (const c of req) parts.push(typeof c === 'string' ? Buffer.from(c) : c);
        const body = JSON.parse(Buffer.concat(parts).toString('utf8') || '{}');
        let finished = false, gone = false;
        res.on('close', () => { if (!finished) gone = true; });
        const { status, out } = await judge(body, recvAt, () => gone);
        finished = true;
        return send(status, out);
      }
      const nf = errNotFound();
      send(nf.status, nf.out);
    } catch (e) {
      const be = errBridge(e);
      send(be.status, be.out);
    }
  });

  const h = health();
  for (const id of startMembers) {
    const m = h.members[id];
    console.log(`ai-bridge: ${id} (${m.way || m.cli} ${m.model || '-'} ${m.effort || '-'}) ready=${m.ok}${m.detail ? ' ' + m.detail : ''}`);
  }
  if (!FAKE_CHAT) {
    if (h.version_warning) console.log(`ai-bridge: 경고: ${h.version_warning} — setup.cmd init`);
    for (const [g, entries] of [['characters', table.characters], ['roles', table.roles]]) {
      for (const [id, entry] of Object.entries(entries)) {
        const w = modelWarning(entry);
        if (w) console.log(`ai-bridge: 경고: ${g}.${id}: ${w}`);
      }
    }
  }
  log({ event: 'start', members: startMembers, health: h, game_graph: gameDir, memory_index: !!cfg.memoryIndex, recall: !!cfg.recall, prompt_select: !!selector?.on(), prompt_select_switches: selector?.switches() || null, prompt_select_brief: selector?.brief || null, mem_front: front.on(), mem_front_chat: front.chatOn(), mem_front_status: front.status(), characters: table.characters, roles: table.roles, cli_versions: h.cli_versions || null });
  server.on('error', (e) => {
    console.error(e?.code === 'EADDRINUSE' ? `ai-bridge: 포트 ${PORT}이 이미 사용 중입니다 — 브리지가 이미 켜져 있는지 확인하세요.` : `ai-bridge: 서버 시작 실패: ${e?.message || e}`);
    process.exit(1);
  });
  server.listen(PORT, '127.0.0.1', () => {
    if (!FAKE_CHAT && llm) llm.pruneSeeds({ protectThreadIds: strategy.activeCliSessionIds() });
    console.log(`ai-bridge listening on http://127.0.0.1:${server.address().port}`);
  });
}

if (isMain()) await start();
