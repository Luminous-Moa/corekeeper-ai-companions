// status.mjs — one look at the installation, no secret value shown: the table, then for each way whether it can be
// used (binary and its version against tested-versions.json, CLI login status, API keys there or not). Runs auth
// status / login status of the CLIs the table uses; no model is called.
import fs from 'node:fs';
import path from 'node:path';
import { createLlm } from '../../ai-bridge/llm/index.mjs';
import { makeTable, readConfig, waysOf, requiredWaysOf, upperStrategyEntries, upperStrategyEntryProblem, modelWarning, WAYS } from '../../ai-bridge/llm/table.mjs';
import { readSecrets, secretStatus, hasLegacyClaudeToken } from '../../ai-bridge/llm/secrets.mjs';
import { readJson, cliDirOf } from './common.mjs';
import { formatTableRow, tableLines, warningLines } from './table-cmd.mjs';
import { portLine } from './port-cmd.mjs';

export async function status(ctx) {
  let cfg, table, secrets = {}, secretsBad = false;
  try {
    cfg = readConfig(ctx.env);
    table = makeTable(cfg);
    ctx.out(`포트: ${portLine(cfg.port, true)}`);
  } catch (e) { ctx.out(e.message); return 1; }
  try { secrets = await readSecrets(ctx.home); } catch (e) { secretsBad = true; ctx.out(`비밀값을 읽지 못함: ${e.message}`); }
  const st = secretStatus(secrets);
  const tested = readJson(path.join(ctx.setupDir, 'tested-versions.json'), {});
  const llm = createLlm({ table, secrets, home: ctx.home, cliDir: cliDirOf(ctx), bins: ctx.bins });
  const logsDir = ctx.env?.AI_BRIDGE_LOGS ? path.resolve(ctx.env.AI_BRIDGE_LOGS) : path.join(ctx.home, 'logs');
  const stratOff = fs.existsSync(path.join(logsDir, 'upper-strategy.off'));
  const stratOnFile = fs.existsSync(path.join(logsDir, 'upper-strategy.on'));
  const stratOn = stratOff ? false : stratOnFile ? true : undefined;
  const stratEntries = upperStrategyEntries(cfg, table, { stratOn });
  const stratWays = [...new Set(
    Object.values(stratEntries).map((e) => e.way).filter((w) => typeof w === 'string' && WAYS.includes(w)),
  )];
  const used = [...new Set([...waysOf(table), ...stratWays])];
  const checked = await llm.check(used);
  const ver = await llm.versions();
  ctx.out('표:');
  for (const l of tableLines(table)) ctx.out(l);
  const stratProblems = [];
  const stratWarns = [];
  if (Object.keys(stratEntries).length) {
    ctx.out('심층:');
    for (const [id, e] of Object.entries(stratEntries)) {
      const prob = upperStrategyEntryProblem(e);
      ctx.out(`${formatTableRow(id, e)}${prob ? ` [설정 오류: ${prob}]` : ''}`);
      if (prob) stratProblems.push(`심층.${id}(${prob})`);
      else {
        const mw = modelWarning(e);
        if (mw) stratWarns.push(`경고: 심층.${id} — ${mw}`);
      }
    }
  }
  ctx.out('연결:');
  const binLine = (way) => (ver[way] ? `실행 파일 ${ver[way]}(${ver[way] === tested[way] ? '확인된 판' : `확인 안 된 판, 확인된 판 ${tested[way] || '없음'}`})` : '실행 파일 없음');
  const login = (way) => (!used.includes(way) ? '표에서 안 씀' : checked[way].ok ? '로그인 확인됨' : checked[way].detail);
  ctx.out(`  claude-cli: ${binLine('claude-cli')}, ${login('claude-cli')}`);
  ctx.out(`  codex-cli: ${binLine('codex-cli')}, ${used.includes('codex-cli') && checked['codex-cli'].ok ? 'ChatGPT 로그인' : login('codex-cli')}`);
  ctx.out(`  anthropic-api: SDK ${ver['@anthropic-ai/sdk'] || '없음'}, 키 ${st.anthropic_key.has ? `있음(받은 날 ${st.anthropic_key.saved})` : '없음'}`);
  ctx.out(`  openai-api: SDK ${ver.openai || '없음'}, 키 ${st.openai_key.has ? `있음(받은 날 ${st.openai_key.saved})` : '없음'}`);
  ctx.out(`  gemini-api: 내장 fetch, 키 ${st.gemini_key.has ? `있음(받은 날 ${st.gemini_key.saved})` : '없음'}`);
  ctx.out(`  liquid-decision: 내장 fetch, 키 ${st.liquid_key.has ? `있음(받은 날 ${st.liquid_key.saved})` : '없음'}`);
  ctx.out(`  celeris: 키 ${st.celeris_key.has ? `있음(기억 앞단·celeris-decision 공용${st.celeris_key.saved ? `, 받은 날 ${st.celeris_key.saved}` : ''})` : '없음(기억 앞단은 늘 "필요"로 돌며 celeris-decision 사용 불가)'}`);
  if (hasLegacyClaudeToken(secrets)) {
    ctx.out('참고: 예전 claude_token이 secrets.dat에 남아 있습니다 — setup.cmd login claude로 다시 로그인하면 자동 정리됩니다(setup.cmd forget claude는 현재 claude 로그인도 함께 해제합니다).');
  }
  const pt = llm.status('role:precisionTactic');
  ctx.out(`  정밀행동 (role:precisionTactic): ${pt.ready ? `활성 (${pt.model})` : '비활성 (키 없음 — 자동 숨김)'}`);
  const required = [...new Set([...requiredWaysOf(table), ...stratWays])];
  const notReady = [...required.filter((w) => !checked[w].ok), ...stratProblems];
  const warn = [...warningLines(table), ...stratWarns];
  for (const l of warn) ctx.out(l);
  if (secretsBad) {
    if (notReady.length) ctx.out(`준비 안 됨: ${notReady.join(', ')}`);
    ctx.out('준비 안 됨: 비밀값 저장소(secrets.dat)를 열지 못함 — 위 오류를 해결하세요');
    return 1;
  }
  ctx.out(notReady.length ? `준비 안 됨: ${notReady.join(', ')}` : warn.length ? '연결은 준비됨, 모델 확인 필요(위 경고)' : '모든 연결 준비됨');
  return notReady.length || warn.length ? 1 : 0;
}
