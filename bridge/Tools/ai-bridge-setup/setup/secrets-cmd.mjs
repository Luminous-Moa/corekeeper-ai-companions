// secrets-cmd.mjs — the commands that authenticate or store a secret (login claude, login codex, key) and the one
// that clears it (forget). The first three run only in the user's own terminal (the two gates, common.mjs) and stop
// before starting anything otherwise. API keys are read hidden (whitespace and surrounding quotes taken off), stored
// with DPAPI (llm/secrets.mjs) and never printed; a store that cannot be read or written is one line, not a stack.
import fs from 'node:fs';
import path from 'node:path';
import { run, childEnv } from '../../ai-bridge/llm/run.mjs';
import { putSecret, dropSecret, redact } from '../../ai-bridge/llm/secrets.mjs';
import * as C from '../../ai-bridge/llm/claude-cli.mjs';
import * as X from '../../ai-bridge/llm/codex-cli.mjs';
import { gatesOpen, makeHome, cleanSecret, storeLine, cliDirOf } from './common.mjs';

const claudeBinOf = (ctx) => ctx.bins.claude || C.claudeBin(cliDirOf(ctx));
const codexBinOf = (ctx) => ctx.bins.codex || X.codexBin(cliDirOf(ctx));
const KEYS = { anthropic: 'anthropic_key', openai: 'openai_key', gemini: 'gemini_key', celeris: 'celeris_key', liquid: 'liquid_key' };
export const FORGET = { claude: 'claude', ...KEYS };

// login claude: official `claude auth login` in the bridge's dedicated CLAUDE_CONFIG_DIR, then `claude auth status`.
async function loginClaude(ctx) {
  const bin = claudeBinOf(ctx);
  const bad = C.binProblem(bin);
  if (bad) { ctx.out(bad.replace(/^spawn: /, '')); return 1; }
  makeHome(ctx.home);
  const code = await ctx.spawnInherit(bin, ['auth', 'login'], { env: childEnv(ctx.env, C.claudeEnv({ home: ctx.home })), cwd: ctx.home });
  const st = await C.authStatus({ bin, home: ctx.home });
  if (code !== 0) {
    ctx.out(st.ok
      ? `claude 새 로그인은 완료되지 않았고 기존 로그인이 유지됩니다(exit ${code ?? '실행 실패'}).`
      : `claude 로그인 확인 안 됨(exit ${code ?? '실행 실패'}): ${st.detail}`);
    return 1;
  }
  if (!st.ok) {
    ctx.out(`claude 로그인 확인 안 됨(exit 0): ${st.detail}`);
    return 1;
  }
  try {
    if (await dropSecret(ctx.home, 'claude_token')) ctx.out('예전 claude_token을 정리했습니다.');
  } catch (e) {
    ctx.out('claude 로그인은 확인됐지만 비밀값 저장소를 열지 못해 예전 claude_token 정리를 마치지 못했습니다.');
    ctx.out(storeLine(ctx, e));
    ctx.out('위 저장소 문제를 해결한 뒤 브리지를 시작해 주세요.');
    return 1;
  }
  ctx.out('claude 로그인 확인됨. 브리지가 켜져 있으면 다시 시작해 주세요.');
  return 0;
}

// login codex: codex login in the bridge's own CODEX_HOME (browser approval; --device-auth passes on), then login status.
async function loginCodex(ctx, rest) {
  const bin = codexBinOf(ctx);
  const bad = X.binProblem(bin);
  if (bad) { ctx.out(bad.replace(/^spawn: /, '')); return 1; }
  makeHome(ctx.home);
  const code = await ctx.spawnInherit(bin, ['login', ...rest.filter((a) => a === '--device-auth')], { env: childEnv(ctx.env, X.codexEnv({ home: ctx.home })), cwd: ctx.home });
  const st = await X.loginStatus({ bin, home: ctx.home });
  ctx.out(st.ok ? 'codex 로그인 확인됨(ChatGPT).' : `codex 로그인 확인 안 됨(exit ${code}): ${st.detail}`);
  return st.ok ? 0 : 1;
}

export async function login(ctx, [what, ...rest]) {
  if (what !== 'claude' && what !== 'codex') { ctx.out('쓰는 법: setup.cmd login claude | login codex [--device-auth]'); return 1; }
  if (!gatesOpen(ctx)) return 2;
  return what === 'claude' ? loginClaude(ctx) : loginCodex(ctx, rest);
}

// key anthropic|openai|gemini|celeris|liquid: the key pasted hidden and stored (not tried against the service).
export async function key(ctx, [what]) {
  if (!KEYS[what]) { ctx.out(`쓰는 법: setup.cmd key ${Object.keys(KEYS).join(' | ')}`); return 1; }
  if (!gatesOpen(ctx)) return 2;
  for (let i = 0; i < 3; i++) {
    const v = await ctx.readHidden(ctx, `${what} 키를 붙여 넣으세요(화면에 안 보임): `);
    if (v === null) { ctx.out('그만둠.'); return 1; }
    const k = cleanSecret(v);
    if (k.length >= 10) {
      try { await putSecret(ctx.home, KEYS[what], k, { saved: ctx.today() }); } catch (e) { ctx.out(storeLine(ctx, e)); return 1; }
      ctx.out(`${what} 키 저장됨(받은 날 ${ctx.today()}). 브리지가 켜져 있으면 다시 시작해 주세요.`);
      return 0;
    }
    ctx.out(i < 2 ? '키 꼴이 아닙니다(10자 이상). 다시 붙여 넣으세요.' : '키 꼴이 세 번 맞지 않아 그만둠.');
  }
  return 1;
}

// forget claude|anthropic|openai|gemini|celeris|liquid: logs out claude (and cleans any legacy claude_token) or drops one key.
export async function forget(ctx, [what]) {
  if (!FORGET[what]) { ctx.out(`쓰는 법: setup.cmd forget ${Object.keys(FORGET).join(' | ')}`); return 1; }
  if (what === 'claude') {
    const bin = claudeBinOf(ctx);
    const bad = C.binProblem(bin);
    let loggedOut = false, logoutOk = true, logoutMsg = '';
    if (!bad) {
      const [exe, ...pre] = [].concat(bin);
      const cwd = fs.existsSync(ctx.home) ? ctx.home : undefined;
      const r = await run({ bin: exe, args: [...pre, 'auth', 'logout'], cwd, addEnv: C.claudeEnv({ home: ctx.home }), parentEnv: ctx.env, timeoutMs: 20000 });
      if (r.spawnError || r.timedOut || r.aborted) {
        logoutOk = false;
        const reason = redact(String(r.spawnError || (r.timedOut ? '시간 넘김' : '취소됨')), []).replace(/\s+/g, ' ').trim().slice(0, 120);
        logoutMsg = `claude 로그아웃 실패: ${reason}`;
      } else {
        const combined = `${r.out} ${r.err}`;
        if (r.code !== 0 && !/not logged in|already logged out/i.test(combined)) {
          logoutOk = false;
          const detail = redact(combined, []).replace(/\s+/g, ' ').trim().slice(0, 120) || '출력 없음';
          logoutMsg = `claude 로그아웃 실패(exit ${r.code}): ${detail}`;
        } else {
          loggedOut = true;
        }
      }
    } else if (fs.existsSync(path.join(ctx.home, 'claude-config'))) {
      logoutOk = false;
      logoutMsg = `claude 실행 파일이 없어 CLI 로그아웃은 수행하지 못했습니다(${bad.replace(/^spawn: /, '')}) — 재설치 후 setup.cmd forget claude를 다시 실행하세요.`;
    }
    let gone = false, tokenErr = '';
    try { gone = await dropSecret(ctx.home, 'claude_token'); } catch (e) { tokenErr = storeLine(ctx, e); }
    if (logoutOk && !tokenErr) {
      if (loggedOut && gone) ctx.out('claude 로그아웃 및 예전 claude_token 지움.');
      else if (loggedOut) ctx.out('claude 로그아웃함.');
      else if (gone) ctx.out('예전 claude_token 지움(claude 실행 파일 없음).');
      else ctx.out('claude: 실행 파일 및 저장된 예전 토큰 없음.');
      return 0;
    }
    if (logoutMsg) ctx.out(logoutMsg);
    else if (loggedOut) ctx.out('claude 로그아웃함.');
    if (tokenErr) ctx.out(tokenErr);
    else if (gone) ctx.out('예전 claude_token 지움.');
    return 1;
  }
  let gone;
  try { gone = await dropSecret(ctx.home, FORGET[what]); } catch (e) { ctx.out(storeLine(ctx, e)); return 1; }
  ctx.out(gone ? `${what} 지움.` : `${what}: 저장된 것 없음.`);
  return 0;
}
