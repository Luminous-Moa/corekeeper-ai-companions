// ai-bridge — local HTTP bridge (127.0.0.1:8331) between the Core Keeper AI mod and the LLM layer (llm/).
//
// - Each character and role calls through llm/index.mjs according to the character/role table (llm/defaults.json +
//   user config.json). Secrets are decrypted at start and on file changes from <AI_BRIDGE_HOME>\secrets.dat via DPAPI; API-key
//   environment variables are stripped at start and child CLIs run in isolated config folders.
// - One plan per member at a time (409 busy); different members run concurrently. Memory recall (recall-loop.mjs)
//   and prompt assembly (assemble.mjs, select.mjs) run inside /v1/plan. The answer has no time limit; the mod closing the
//   connection cancels the calls it is waiting for.
// - API (127.0.0.1:8331):
//   GET  /v1/health            -> {ok, members: {<id>: {...}}, busy, cli_versions?, version_warning?}
//   POST /v1/plan  {member, world, report_id, goal_rev, report} -> {ok, ms, answer|null, raw, error, ..., recall_summary}
//   POST /v1/judge {member, world, kind:"base_area"|"base_plan"|"farm_plan", base:{id,x,y}, map_text, map_hash, prompt_rev, host_notes?, prefix_text?, timeout_sec?, system_mode?}
//                  -> {ok, ms, kind, world, base, map_hash, prompt_rev, answer|null, raw, error, ...}
//   POST /v1/explore-dir {v:1, member, world, ask_id, limit_ms, ask, me, reason, needs, last, far, ores}
//                  -> {ok:true, ask_id, dir:0..7, why, ms, way, model} or {ok:false, ask_id, error, detail} (the mod closing the connection ends the call)
//   POST /v1/boss-tactic {v:1, member, world, ask_id, fight_n, limit_ms, trigger, boss, me, path, arena, recent, allowed_blocks}
//                  -> {ok:true, ask_id, fight_n, block, hold_sec, why, ms, way, model} or {ok:false, ask_id, fight_n, error, detail}
//   POST /v1/move-tactic {v:1, member, world, ask_id, goal_rev, limit_ms, trigger, goal, me, options, recent, allowed_blocks}
//                  -> {ok:true, block, hold_sec, why, ask_id, goal_rev, ms, way, model} or {ok:false, error, detail, ask_id, goal_rev, ms, way, model}
//   POST /v1/precision-tactic {v:1, member, world, ask_id, goal_rev, tactic_seq, limit_ms, tactic, situation, choices}
// - Logs: logs/plan.jsonl, logs/judge.jsonl, logs/explore-dir.jsonl, logs/boss-tactic.jsonl, logs/move-tactic.jsonl, logs/precision-tactic.jsonl, logs/recall.jsonl, logs/prompts/ (when dump is on).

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
    { AIPLAYERS, findGame, withQueryGuide },
    { createPreflight },
    { createPlan },
    { createSelector },
    { createFront },
    { createNsObserve, MARK: MARK_NSOBS, MARK_OFF: MARK_NSOBS_OFF },
    { errNotFound, errBridge },
    { createJudge, checkJudgeEffort },
    { checkFarmPlanConfig, resolveFarmPlanEntry },
    { createLasting },
    { createRoleCheck },
    { createFailRecheck, OFF_FILE: FAIL_RECHECK_OFF },
    { createStrategy, MARK_ON: STRAT_ON, MARK_OFF: STRAT_OFF },
    { createHub, checkHubConfig, MARK_OFF: HUB_OFF },
    { createSurfaceMultiturn, MARK_ON: SURF_ON, MARK_OFF: SURF_OFF },
    { createItemNames },
    { createExploreDir },
    { createBossTactic },
    { createMoveTactic },
    { createPrecisionTactic },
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
    import('./farm-judge.mjs'),
    import('./lasting.mjs'),
    import('./role-check.mjs'),
    import('./fail-recheck.mjs'),
    import('./strategy.mjs'),
    import('./hub.mjs'),
    import('./surface-multiturn.mjs'),
    import('./item-names.mjs'),
    import('./explore-dir.mjs'),
    import('./boss-tactic.mjs'),
    import('./move-tactic.mjs'),
    import('./precision-tactic.mjs'),
    import('./llm/index.mjs'),
    import('./llm/table.mjs'),
    import('./llm/secrets.mjs'),
    import('./llm/home.mjs'),
  ]);

  const HERE = path.dirname(fileURLToPath(import.meta.url));
  const HOME = bridgeHome();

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
    recall: true,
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
    checkFarmPlanConfig(cfg, table);
    checkHubConfig(cfg, table);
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

  const briefRaw = withQueryGuide(fs.readFileSync(path.join(HERE, 'brief.md'), 'utf8'));
  const briefFor = (id) => briefRaw.split('{{name}}').join(MEMBERS[id].name);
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
  // o.timeoutSec: only for a call that has a limit of its own (/v1/judge); without it run.mjs ends a process that hangs.
  const call = FAKE_CHAT
    ? (member, system, turn, o = {}) => FAKE_CHAT(member, system, turn, o)
    : (member, system, turn, o = {}) => llm.call({
      tag: o.tag ?? member, ...table.characters[member], ...(o.effort ? { effort: o.effort } : {}),
      ...(o.signal ? { signal: o.signal } : {}),
      ...(o.turnPrefix ? { turnPrefix: o.turnPrefix } : {}),
      ...(o.cacheKeyHint ? { cacheKeyHint: o.cacheKeyHint } : {}),
      ...(o.noSeed ? { noSeed: true } : {}),
      ...(o.session ? { session: o.session } : {}),
      ...(o.timeoutSec !== undefined ? { timeoutMs: Math.round(o.timeoutSec * 1000) } : {}),
      system, turn,
    });

  const { game, dir: gameDir, looked: gameLooked } = findGame(cfg.kgData || undefined);
  console.log(game ? `ai-bridge: game graph ${gameDir} (${Object.keys(game.nodes).length} nodes, build ${game.game?.steamBuildId ?? '?'})`
    : `ai-bridge: game graph NOT FOUND (looked in ${gameLooked.join(' ; ')}): no game queries, object names only. Set kgData in config.json`);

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
    selector = createSelector({ game, briefRaw, cfg, logsDir: LOGS, multiMember });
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

  const frontOpen = llm ? (member, world, system) => llm.open({ tag: 'role:front', ...table.roles.front, system, dir: path.join(HOME, 'front-work', `${world}-${member}`) }) : null;
  const front = createFront({ cfg, logsDir: LOGS, members: MEMBERS, open: frontOpen });
  { const fs0 = front.status(), fSt = llm ? llm.status('role:front') : { ready: false, detail: 'fake' };
    console.log(`ai-bridge: memory front ${front.on() ? 'ON' : 'off'} (default on; env MEM_FRONT=0, config memFront:false or file mem-front.off in ${LOGS} turns it off), chat lines ${front.chatOn() ? 'on' : 'off'} (MEM_FRONT_CHAT=0 / memFrontChat / mem-front-chat.off)${fs0.gate_decision ? ', gate input with the latest decision (MEM_FRONT_GATE_DECISION)' : ''}, Celeris key ${fs0.key ? 'found' : 'NOT FOUND (the gate counts every host line as needed)'}, front LLM ${fSt.ready ? `${fSt.way} ${fSt.model} ready` : `NOT READY (${fSt.detail || 'no llm'})`}, gate ${fs0.gate_n} calls averaged (MEM_FRONT_GATE_N / memFrontGateN), need at past>=${fs0.past_t} or game>=${fs0.game_t} (memFrontPastT / memFrontGameT), input ${fs0.gate_who} (memFrontGateWho), gate chat ${fs0.gate_chat} lines (memFrontGateChat)`); }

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
  const hubLlmCall = llm ? (o) => llm.call(o) : async () => ({ ok: false, error: 'spawn', detail: 'no hub llm', text: '', usage: null });
  const memberNames = Object.fromEntries(Object.entries(MEMBERS).map(([id, m]) => [id, m.name]));
  const itemNames = createItemNames(game);
  const strategy = createStrategy({
    root: cfg.aiPlayers, logsDir: LOGS, home: HOME, cfg, table, names: memberNames, game, itemNames,
    llmCall: strategyLlmCall,
    precisionTacticReady: llm ? async () => {
      await llm.refreshSecretsIfChanged();
      return Boolean(llm.status('role:precisionTactic')?.ready);
    } : null,
    wayReady: llm ? (w) => llm.wayStatus(w) : null,
    wayRecheck: (!FAKE_CHAT && llm) ? (w) => preflight.recheckWay(w) : null,
    lastingOn: () => lasting.on(),
  });
  const hub = createHub({
    root: cfg.aiPlayers, logsDir: LOGS, home: HOME, cfg, table, names: memberNames, game, itemNames,
    llmCall: hubLlmCall,
    wayReady: llm ? (w) => llm.wayStatus(w) : null,
    wayRecheck: (!FAKE_CHAT && llm) ? (w) => preflight.recheckWay(w) : null,
    strategyOnFn: (id) => strategy.on(id),
    lastingOn: () => lasting.on(),
  });
  strategy.setHub(hub);
  if (!FAKE_CHAT && llm) {
    const tableWays = new Set(waysOf(table));
    const farmWays = [
      cfg.farmPlan?.way,
      ...Object.keys(MEMBERS).map((id) => resolveFarmPlanEntry(id, cfg, table).way),
    ];
    const hubWays = hub.on() ? [hub.settings().way] : [];
    const extraWays = [...new Set([
      ...Object.keys(MEMBERS)
        .filter((id) => strategy.on(id))
        .map((id) => strategy.settings(id).way),
      ...farmWays,
      ...hubWays,
    ].filter((w) => WAYS.includes(w) && !tableWays.has(w)))];
    if (extraWays.length) await llm.check(extraWays);
  }
  const activeStratMembers = Object.keys(MEMBERS).filter((id) => strategy.on(id));
  if (activeStratMembers.length) {
    const stratDesc = activeStratMembers.map((id) => {
      const s = strategy.status(id);
      return `${id}:${s.way}/${s.model}(${s.effort})${s.ready ? '' : `[not-ready:${s.detail || s.error}]`}`;
    }).join(', ');
    console.log(`ai-bridge: upper strategy ON (${stratDesc}; files ${STRAT_ON}/${STRAT_OFF} in ${LOGS})`);
  }
  {
    const hs = hub.status();
    if (hs.on) {
      console.log(`ai-bridge: hub ON (${hs.way}/${hs.model}(${hs.effort})${hs.ready ? '' : `[not-ready:${hs.detail || hs.error}]`}; file ${HUB_OFF} in ${LOGS})`);
    } else {
      console.log(`ai-bridge: hub OFF (config hub.on or files ${HUB_OFF}/${STRAT_OFF} in ${LOGS})`);
    }
  }
  const surface = createSurfaceMultiturn({ root: cfg.aiPlayers, logsDir: LOGS, home: HOME, cfg, table, briefRaw });
  if (Object.keys(MEMBERS).some((id) => surface.on(id))) {
    console.log(`ai-bridge: surface multiturn ON (${Object.keys(MEMBERS).filter((id) => surface.on(id)).join(',')}; files ${SURF_ON}/${SURF_OFF} in ${LOGS})`);
  }
  const plan = createPlan({ llm, MEMBERS, cfg, call, game, briefFor, busy, preflight, log, recallLog, selector, promptDump, front, lastJoin, nsobs, memRead, memTime: true, lasting, roleCheck, failRecheck, strategy, hub, surface, sceneRecord, onSideWarnings, multiMember });
  const judgeLog = (o) => fs.appendFileSync(path.join(LOGS, 'judge.jsonl'), JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const judge = createJudge({ MEMBERS, cfg, table, call, llm, game, itemNames, home: HOME, aiPlayers: cfg.aiPlayers, busy, preflight, log: judgeLog });
  const exploreLog = (o) => fs.appendFileSync(path.join(LOGS, 'explore-dir.jsonl'), JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const exploreDir = createExploreDir({ llm: llm || { call: async () => ({ ok: false, error: 'spawn', detail: 'no llm', text: '', usage: null }) }, table, strategy, itemNames, names: memberNames, log: exploreLog });
  { const e = table.roles.exploreDir, st = llm ? llm.status('role:exploreDir') : { ready: false, detail: 'fake' };
    console.log(`ai-bridge: explore direction ${e.way} ${e.model} ${e.effort} ${st.ready ? 'ready' : `NOT READY (${st.detail})`}, log explore-dir.jsonl in ${LOGS}`); }
  const bossTacticLog = (o) => fs.appendFileSync(path.join(LOGS, 'boss-tactic.jsonl'), JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const bossTactic = createBossTactic({ llm: llm || { call: async () => ({ ok: false, error: 'spawn', detail: 'no llm', text: '', usage: null }) }, table, names: memberNames, log: bossTacticLog });
  { const e = table.roles.bossTactic, st = llm ? llm.status('role:bossTactic') : { ready: false, detail: 'fake' };
    console.log(`ai-bridge: boss tactic ${e.way} ${e.model} ${e.effort} ${st.ready ? 'ready' : `NOT READY (${st.detail})`}, log boss-tactic.jsonl in ${LOGS}`); }
  const moveTacticLog = (o) => fs.appendFileSync(path.join(LOGS, 'move-tactic.jsonl'), JSON.stringify({ ts: new Date().toISOString(), ...o }) + '\n');
  const moveTactic = createMoveTactic({ llm: llm || { call: async () => ({ ok: false, error: 'spawn', detail: 'no llm', text: '', usage: null }) }, table, names: memberNames, log: moveTacticLog });
  { const e = table.roles.moveTactic, st = llm ? llm.status('role:moveTactic') : { ready: false, detail: 'fake' };
    console.log(`ai-bridge: move tactic ${e.way} ${e.model} ${e.effort} ${st.ready ? 'ready' : `NOT READY (${st.detail})`}, log move-tactic.jsonl in ${LOGS}`); }
  const precisionTacticLog = (o) => fs.appendFileSync(path.join(LOGS, 'precision-tactic.jsonl'), JSON.stringify({ t: new Date().toISOString(), ...o }) + '\n');
  const precisionTactic = createPrecisionTactic({ llm, table, names: memberNames, log: precisionTacticLog });
  { const e = table.roles.precisionTactic, st = llm?.status('role:precisionTactic');
    console.log(`ai-bridge: precision tactic ${e.way} ${e.model} ${e.effort} ${st?.ready ? 'ready' : `off (${st?.detail || 'no key'})`}, log precision-tactic.jsonl in ${LOGS}`); }

  const server = http.createServer(async (req, res) => {
    const send = (status, o) => { res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(o)); };
    try {
      const blocked = httpGuard(req);
      if (blocked) return send(blocked.status, blocked.out);
      if (req.method === 'GET' && req.url === '/v1/health') {
        await llm?.refreshSecretsIfChanged();
        return send(200, health());
      }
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
        const isFarmMulti = body?.kind === 'farm_plan' && body?.farm_snapshot && typeof body.farm_snapshot === 'object' && !Array.isArray(body.farm_snapshot);
        const reqAc = isFarmMulti ? new AbortController() : null;
        let finished = false, gone = false;
        res.on('close', () => {
          if (finished) return;
          gone = true;
          reqAc?.abort();
        });
        const { status, out } = await judge(body, recvAt, () => gone, reqAc?.signal || null);
        finished = true;
        return send(status, out);
      }
      if (req.method === 'POST' && req.url === '/v1/explore-dir') {
        const parts = [];
        for await (const c of req) parts.push(typeof c === 'string' ? Buffer.from(c) : c);
        let body = null;
        try { body = JSON.parse(Buffer.concat(parts).toString('utf8')); } catch { /* not JSON: refused as no body */ }
        const reqAc = new AbortController();
        res.on('close', () => { if (!res.writableEnded) reqAc.abort(); });
        const { status, out } = await exploreDir(body, { signal: reqAc.signal });
        return send(status, out);
      }
      if (req.method === 'POST' && req.url === '/v1/boss-tactic') {
        const parts = [];
        for await (const c of req) parts.push(typeof c === 'string' ? Buffer.from(c) : c);
        let body = null;
        try { body = JSON.parse(Buffer.concat(parts).toString('utf8')); } catch { /* not JSON: refused as no body */ }
        const reqAc = new AbortController();
        res.on('close', () => { if (!res.writableEnded) reqAc.abort(); });
        const { status, out } = await bossTactic(body, { signal: reqAc.signal });
        return send(status, out);
      }
      if (req.method === 'POST' && (req.url === '/v1/move-tactic' || req.url === '/v1/precision-tactic')) {
        const parts = [];
        for await (const c of req) parts.push(typeof c === 'string' ? Buffer.from(c) : c);
        let body = null;
        try { body = JSON.parse(Buffer.concat(parts).toString('utf8')); } catch { /* not JSON: refused as no body */ }
        const reqAc = new AbortController();
        res.on('close', () => { if (!res.writableEnded) reqAc.abort(); });
        const pick = req.url === '/v1/precision-tactic' ? precisionTactic : moveTactic;
        const { status, out } = await pick(body, { signal: reqAc.signal });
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
    const stratPart = strategy.on(id)
      ? (() => {
        const s = strategy.status(id);
        return ` | upper ${s.way} ${s.model} ${s.effort} upper_ready=${s.ready}${!s.ready && s.detail ? ` (${s.detail})` : ''}`;
      })()
      : '';
    console.log(`ai-bridge: ${id} (${m.way || m.cli} ${m.model || '-'} ${m.effort || '-'}) ready=${m.ok}${m.detail ? ' ' + m.detail : ''}${stratPart}`);
  }
  if (!FAKE_CHAT) {
    if (h.version_warning) console.log(`ai-bridge: 경고: ${h.version_warning} — setup.cmd init`);
    for (const [g, entries] of [['characters', table.characters], ['roles', table.roles]]) {
      for (const [id, entry] of Object.entries(entries)) {
        const w = modelWarning(entry);
        if (w) console.log(`ai-bridge: 경고: ${g}.${id}: ${w}`);
      }
    }
    for (const id of activeStratMembers) {
      const s = strategy.status(id);
      if (s.ready) {
        const w = modelWarning(s);
        if (w) console.log(`ai-bridge: 경고: upperStrategy.${id}: ${w}`);
      }
    }
  }
  log({ event: 'start', members: startMembers, health: h, game_graph: gameDir, recall: !!cfg.recall, prompt_select: !!selector?.on(), prompt_select_switches: selector?.switches() || null, prompt_select_brief: selector?.brief || null, mem_front: front.on(), mem_front_chat: front.chatOn(), mem_front_status: front.status(), characters: table.characters, roles: table.roles, cli_versions: h.cli_versions || null });
  server.on('error', (e) => {
    console.error(e?.code === 'EADDRINUSE' ? `ai-bridge: 포트 ${PORT}이 이미 사용 중입니다 — 브리지가 이미 켜져 있는지 확인하세요.` : `ai-bridge: 서버 시작 실패: ${e?.message || e}`);
    process.exit(1);
  });
  server.listen(PORT, '127.0.0.1', () => {
    if (!FAKE_CHAT && llm) {
      llm.pruneSeeds({ protectThreadIds: new Set([...strategy.activeCliSessionIds(), ...hub.activeCliSessionIds()]) });
    }
    // a front or farm-plan conversation is not used past the bridge that opened it: remove residual work dirs and CLI project records
    try { fs.rmSync(path.join(HOME, 'farm-work'), { recursive: true, force: true }); } catch { /* none yet, or held */ }
    const cliProjects = path.join(HOME, 'claude-config', 'projects');
    try {
      for (const d of fs.readdirSync(cliProjects)) {
        if (d.includes('-front-work-') || d.includes('-farm-work-')) {
          fs.rmSync(path.join(cliProjects, d), { recursive: true, force: true });
        }
      }
    } catch { /* none yet, or held */ }
    console.log(`ai-bridge listening on http://127.0.0.1:${server.address().port}`);
  });
}

if (isMain()) await start();
