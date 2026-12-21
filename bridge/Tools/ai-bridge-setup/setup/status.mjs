// status.mjs — one look at the installation, no secret value shown: the table, then for each way whether it can be
// used (binary and its version against tested-versions.json, login / token with the day it was saved, key there or
// not), and the last verify. Runs auth status / login status of the CLIs the table uses; no model is called.
import path from 'node:path';
import { createLlm } from '../../ai-bridge/llm/index.mjs';
import { makeTable, readConfig, waysOf } from '../../ai-bridge/llm/table.mjs';
import { readSecrets, secretStatus } from '../../ai-bridge/llm/secrets.mjs';
import { readJson, cliDirOf } from './common.mjs';
import { tableLines, warningLines } from './table-cmd.mjs';
import { portLine } from './port-cmd.mjs';

// The expected end of a setup-token token: the same day a year after it was saved (null when the day is not a date).
const yearAfter = (d) => (/^\d{4}-\d{2}-\d{2}$/.test(d) ? `${Number(d.slice(0, 4)) + 1}${d.slice(4)}` : null);

export async function status(ctx) {
  let table, secrets = {};
  try {
    const cfg = readConfig(ctx.env);
    table = makeTable(cfg);
    ctx.out(`포트: ${portLine(cfg.port, true)}`);
  } catch (e) { ctx.out(e.message); return 1; }
  try { secrets = await readSecrets(ctx.home); } catch (e) { ctx.out(`비밀값을 읽지 못함: ${e.message}`); }
  const st = secretStatus(secrets);
  const tested = readJson(path.join(ctx.setupDir, 'tested-versions.json'), {});
  const llm = createLlm({ table, secrets, home: ctx.home, cliDir: cliDirOf(ctx), bins: ctx.bins });
  const used = waysOf(table);
  const checked = await llm.check();
  const ver = await llm.versions();
  ctx.out('표:');
  for (const l of tableLines(table)) ctx.out(l);
  ctx.out('연결:');
  const binLine = (way) => (ver[way] ? `실행 파일 ${ver[way]}(${ver[way] === tested[way] ? '확인된 판' : `확인 안 된 판, 확인된 판 ${tested[way] || '없음'}`})` : '실행 파일 없음');
  const login = (way) => (!used.includes(way) ? '표에서 안 씀' : checked[way].ok ? '로그인 확인됨' : checked[way].detail);
  let tok = '토큰 없음';
  if (st.claude_token.has) {
    const until = yearAfter(st.claude_token.saved);
    tok = `토큰 있음(받은 날 ${st.claude_token.saved}${until ? `, 만료 예상 ${until}` : ''})`;
    if (until && new Date(`${until}T00:00:00`).getTime() - ctx.now().getTime() < 30 * 86400e3) tok += ' — 만료가 30일 안: setup.cmd login claude';
  }
  ctx.out(`  claude-cli: ${binLine('claude-cli')}, ${tok}, ${login('claude-cli')}`);
  ctx.out(`  codex-cli: ${binLine('codex-cli')}, ${used.includes('codex-cli') && checked['codex-cli'].ok ? 'ChatGPT 로그인' : login('codex-cli')}`);
  ctx.out(`  anthropic-api: SDK ${ver['@anthropic-ai/sdk'] || '없음'}, 키 ${st.anthropic_key.has ? `있음(받은 날 ${st.anthropic_key.saved})` : '없음'}`);
  ctx.out(`  openai-api: SDK ${ver.openai || '없음'}, 키 ${st.openai_key.has ? `있음(받은 날 ${st.openai_key.saved})` : '없음'}`);
  ctx.out(`  celeris: 키 ${st.celeris_key.has ? '있음' : '없음(기억 앞단은 늘 "필요"로 돎)'}`);
  const v = readJson(path.join(ctx.home, 'verified-versions.json'));
  const stale = v ? ['claude-cli', 'codex-cli'].filter((w) => v[w] && v[w] !== ver[w]) : [];
  ctx.out(`순정 확인: ${v ? `${v.date} (claude-cli ${v['claude-cli'] || '-'}, codex-cli ${v['codex-cli'] || '-'})${stale.length ? ` — 지금 깔린 판과 다름(${stale.join(', ')}): setup.cmd verify --yes` : ''}` : '안 함 (setup.cmd verify --yes)'}`);
  const notReady = used.filter((w) => !checked[w].ok), warn = warningLines(table);
  for (const l of warn) ctx.out(l);
  ctx.out(notReady.length ? `준비 안 됨: ${notReady.join(', ')}` : warn.length ? '연결은 준비됨, 모델 확인 필요(위 경고)' : '모든 연결 준비됨');
  return notReady.length || warn.length ? 1 : 0;
}
