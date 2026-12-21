// verify.mjs — the purity check of the CLI ways the table uses on this PC: one real call each (with the host's
// consent, --yes) through the bridge's own layer (llm/index.mjs, the same environment, arguments and pinned binaries as the bridge)
// with a local pass-through proxy in front. From the request body it reports whether the brief and the turn arrived
// byte for byte, how many other text chunks the CLI added and how long they are, and whether an e-mail address or
// codex's skills / environment / collaboration / permission parts are among them, with the cache read and the time.
// When every checked way passes, the checked ways' versions are written to <home>\verified-versions.json. The bridge itself has none of this (the proxy exists only in this run).
import fs from 'node:fs';
import path from 'node:path';
import { createLlm } from '../ai-bridge/llm/index.mjs';
import { makeTable, readConfig, waysOf } from '../ai-bridge/llm/table.mjs';
import { readSecrets, redactorOf } from '../ai-bridge/llm/secrets.mjs';
import { SEPARATOR } from '../ai-bridge/llm/codex-cli.mjs';
import { startProxy } from './setup/proxy.mjs';
import { cliDirOf } from './setup/common.mjs';

export const UPSTREAM = { claude: 'https://api.anthropic.com', codex: 'https://chatgpt.com' };
export const SAMPLE = {
  brief: '# 설치 확인\n이것은 브리지 설치를 확인하는 짧은 지시다. 답은 JSON 한 줄로만 쓴다.\n',
  turn: '## 지금\n확인용 질문이다. {"ok":true} 한 줄만 답한다.',   // ends without a line break, as the bridge's turns do
};
const EMAIL = /[\w.+-]+@[\w-]+\.[\w.]+/;
const MARKERS = ['<skills_instructions>', '<environment_context>', '<collaboration_mode>', '<permissions instructions>'];
const textsOf = (content) => (typeof content === 'string' ? [content] : (content || []).map((c) => c?.text).filter((t) => typeof t === 'string'));

// What a claude /v1/messages body carried besides the brief and the turn.
export function claudeReport(j, brief, turn) {
  const sys = (j?.system || []).map((s) => (typeof s === 'string' ? s : s?.text)).filter((t) => typeof t === 'string');
  const msgs = (j?.messages || []).flatMap((m) => textsOf(m.content));
  const extra = [...sys, ...msgs].filter((t) => t !== brief && t !== turn);
  return { same: sys.includes(brief) && msgs.includes(turn), extra: extra.map((t) => t.length), email: extra.some((t) => EMAIL.test(t)), markers: [] };
}

// What a codex /responses body carried besides brief + separator + turn.
export function codexReport(j, brief, turn) {
  const all = [...(typeof j?.instructions === 'string' ? [j.instructions] : []), ...(j?.input || []).flatMap((m) => textsOf(m.content))];
  const joined = brief + SEPARATOR + turn;
  const extra = all.filter((t) => t !== joined);
  return { same: all.includes(joined), extra: extra.map((t) => t.length), email: extra.some((t) => EMAIL.test(t)), markers: MARKERS.filter((m) => extra.some((t) => t.includes(m))) };
}

const WAYS = [['claude-cli', 'claude', '/v1/messages', claudeReport], ['codex-cli', 'codex', '/responses', codexReport]];

export async function verify(ctx, args = []) {
  if (!args.includes('--yes')) {
    ctx.out('verify는 표가 쓰는 CLI 방식(claude·codex)을 한 번씩 실제로 부릅니다(구독 한도를 조금 씀). 호스트가 동의하면 setup.cmd verify --yes');
    return 2;
  }
  const opt = (k) => { const i = args.indexOf(k); return i >= 0 ? args[i + 1] : null; };
  const brief = opt('--brief') ? fs.readFileSync(opt('--brief'), 'utf8') : SAMPLE.brief;
  const turn = opt('--turn') ? fs.readFileSync(opt('--turn'), 'utf8') : SAMPLE.turn;
  let table, secrets = {};
  try { table = makeTable(readConfig(ctx.env)); } catch (e) { ctx.out(e.message); return 1; }
  try { secrets = await readSecrets(ctx.home); } catch (e) { ctx.out(`비밀값을 읽지 못함: ${e.message}`); return 1; }
  const used = waysOf(table), todo = WAYS.filter(([way]) => used.includes(way));
  for (const [way] of WAYS) if (!used.includes(way)) ctx.out(`${way}: 표에서 안 씀`);
  if (!todo.length) { ctx.out('표에 CLI 방식이 없어 확인할 것이 없습니다.'); return 0; }
  const hide = redactorOf(secrets);
  const upstream = { ...UPSTREAM, ...(ctx.upstream || {}) };
  const px = { claude: await startProxy({ upstream: upstream.claude, keep: opt('--keep') }), codex: await startProxy({ upstream: upstream.codex, keep: opt('--keep') }) };
  const llm = createLlm({ table, secrets, home: ctx.home, cliDir: cliDirOf(ctx), bins: ctx.bins, proxy: { claude: px.claude.url, codex: px.codex.url } });
  const ver = await llm.versions();
  const pass = {};
  try {
    for (const [way, name, suffix, report] of todo) {
      const e = [...Object.values(table.characters), ...Object.values(table.roles)].find((x) => x.way === way);
      const r = await llm.call({ tag: `verify:${name}`, way, model: e.model, effort: e.effort, system: brief, turn, timeoutMs: 120e3 });
      const reps = px[name].posts.filter((p) => p.path.split('?')[0].endsWith(suffix) && p.json).map((p) => report(p.json, brief, turn));
      const rep = reps.find((x) => x.same) || reps[0];
      const email = reps.some((x) => x.email), markers = [...new Set(reps.flatMap((x) => x.markers))];
      pass[way] = r.ok && !!rep?.same && !email && !markers.length;
      const parts = [r.ok ? '답 받음' : `호출 실패(${r.detail})`, `요청 ${reps.length}건`];
      if (rep) parts.push(rep.same ? 'brief·turn 바이트 같음' : 'brief·turn이 그대로 오지 않음', `끼운 글 ${rep.extra.length}덩어리 ${rep.extra.reduce((a, b) => a + b, 0).toLocaleString('en-US')}자`,
        email ? '이메일 있음' : '이메일 없음', ...(name === 'codex' ? [markers.length ? `있으면 안 되는 덩어리: ${markers.join(', ')}` : 'skills·환경·협업·권한 없음'] : []));
      if (r.usage) parts.push(`cache read ${r.usage.cached ?? 0}`);
      parts.push(`${r.ms}ms`);
      ctx.out(hide(`${way} ${ver[way] || '?'}: ${parts.join(', ')} → ${pass[way] ? '통과' : '실패'}`));
    }
  } finally { await px.claude.close(); await px.codex.close(); }
  ctx.out('API 방식(anthropic-api, openai-api)은 이 확인에 들지 않습니다.');
  if (todo.some(([way]) => !pass[way])) return 1;
  const rec = { ...Object.fromEntries(todo.map(([way]) => [way, ver[way]])), date: ctx.today() };
  fs.writeFileSync(path.join(ctx.home, 'verified-versions.json'), JSON.stringify(rec, null, 2) + '\n');
  ctx.out(`순정 확인 통과: ${path.join(ctx.home, 'verified-versions.json')}`);
  return 0;
}
