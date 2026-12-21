// secrets-cmd.mjs — the commands that put a secret in (login claude, login codex, key) and the one that takes it out
// (forget). The first three run only in the user's own terminal (the two gates, common.mjs) and stop before starting
// anything otherwise. A token or key is read hidden (whitespace and surrounding quotes taken off), stored with DPAPI
// (llm/secrets.mjs) and never printed; a store that cannot be read or written is one line, not a stack.
import { childEnv } from '../../ai-bridge/llm/run.mjs';
import { putSecret, dropSecret } from '../../ai-bridge/llm/secrets.mjs';
import * as C from '../../ai-bridge/llm/claude-cli.mjs';
import * as X from '../../ai-bridge/llm/codex-cli.mjs';
import { gatesOpen, clearWindow, makeHome, cleanSecret, storeLine, cliDirOf } from './common.mjs';

const claudeBinOf = (ctx) => ctx.bins.claude || C.claudeBin(cliDirOf(ctx));
const codexBinOf = (ctx) => ctx.bins.codex || X.codexBin(cliDirOf(ctx));
export const TOKEN_RE = /^sk-ant-oat[\w-]{20,}$/;
const TOKEN_FALLBACK_RE = /^\S{20,}$/;
const KEYS = { anthropic: 'anthropic_key', openai: 'openai_key', celeris: 'celeris_key' };
export const FORGET = { claude: 'claude_token', ...KEYS };
export const CLOSE_LINE = '토큰이 이 창 위쪽에 남아 있지 않은지 확인하고 창을 닫아 주세요.';

// login claude: setup-token on this window (browser approval; the token shows here once), the token pasted hidden,
// stored, then auth status with the token. Once setup-token has shown the token, every way out — stored, Ctrl+C,
// three wrong pastes, a store that cannot be written — clears the window and its scroll-back and ends with CLOSE_LINE.
async function loginClaude(ctx) {
  const bin = claudeBinOf(ctx);
  const bad = C.binProblem(bin);
  if (bad) { ctx.out(bad.replace(/^spawn: /, '')); return 1; }
  makeHome(ctx.home);
  ctx.out('claude setup-token을 띄웁니다. 브라우저에서 승인하면 이 창에 토큰이 한 번 나옵니다.');
  const code = await ctx.spawnInherit(bin, ['setup-token'], { env: childEnv(ctx.env, C.claudeEnv({ home: ctx.home, withToken: false })), cwd: ctx.home });
  if (code !== 0) { ctx.out(`claude setup-token이 실패함(exit ${code}). 다시 실행해 주세요.`); return 1; }
  const said = [];
  let token = null, stored = false, fallback = false;
  const onInt = () => { /* Ctrl+C outside the hidden input: finish below, then clear */ };
  process.on('SIGINT', onInt);
  try {
    // Turn off any mouse-tracking modes setup-token's TUI may have left on, then pause in normal console mode
    // so the user can select and copy the token before raw hidden input disables Windows QuickEdit selection.
    ctx.stdout.write('\x1b[?1000l\x1b[?1002l\x1b[?1003l\x1b[?1006l');
    const pre = await ctx.waitLine(ctx, '위에 나온 sk-ant-oat… 토큰 전체를 먼저 복사(드래그 후 우클릭 또는 Ctrl+Shift+C)한 뒤 Enter를 누르세요: ');
    if (pre === null) {
      said.push('그만둠.');
    } else {
      const pt = cleanSecret(pre);
      if (TOKEN_RE.test(pt)) token = pt;
      for (let i = 0; i < 3 && !token; i++) {
        const v = await ctx.readHidden(ctx, '복사한 토큰을 붙여 넣고(우클릭 또는 Ctrl+V, 화면에 안 보임) Enter: ');
        if (v === null) { said.push('그만둠.'); break; }
        const t = cleanSecret(v);
        if (TOKEN_RE.test(t)) token = t;
        else if (TOKEN_FALLBACK_RE.test(t) && !/[^\S\r\n]/.test(String(v).trim())) {
          said.push('경고: 예상 토큰 앞머리(sk-ant-oat…)와 다르지만 로그인 확인 후 저장합니다.');
          fallback = true;
          token = t;
        }
        else if (i < 2) ctx.out('토큰 꼴이 아닙니다(sk-ant-oat…로 시작). 다시 붙여 넣으세요.');
        else said.push('토큰 꼴이 세 번 맞지 않아 그만둠.');
      }
    }
    if (token && !fallback) {
      try { await putSecret(ctx.home, 'claude_token', token, { saved: ctx.today() }); stored = true; } catch (e) { said.push(storeLine(ctx, e)); }
    }
  } finally {
    process.off('SIGINT', onInt);
    await clearWindow(ctx);
  }
  for (const l of said) ctx.out(l);
  if (!stored && !fallback) { ctx.out(CLOSE_LINE); return 1; }
  const st = await C.authStatus({ bin, home: ctx.home, token });
  if (fallback) {
    if (!st.ok) { ctx.out(`로그인 확인이 안 돼 저장하지 않았습니다(기존 토큰 유지): ${st.detail}. ${CLOSE_LINE}`); return 1; }
    try { await putSecret(ctx.home, 'claude_token', token, { saved: ctx.today() }); }
    catch (e) { ctx.out(storeLine(ctx, e)); ctx.out(CLOSE_LINE); return 1; }
  }
  ctx.out(st.ok ? `claude 로그인 확인됨. ${CLOSE_LINE}` : `토큰은 저장했지만 로그인 확인이 안 됨: ${st.detail}. ${CLOSE_LINE}`);
  return st.ok ? 0 : 1;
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

// key anthropic|openai|celeris: the key pasted hidden and stored. Not tried against the service (verify does that).
export async function key(ctx, [what]) {
  if (!KEYS[what]) { ctx.out(`쓰는 법: setup.cmd key ${Object.keys(KEYS).join(' | ')}`); return 1; }
  if (!gatesOpen(ctx)) return 2;
  for (let i = 0; i < 3; i++) {
    const v = await ctx.readHidden(ctx, `${what} 키를 붙여 넣으세요(화면에 안 보임): `);
    if (v === null) { ctx.out('그만둠.'); return 1; }
    const k = cleanSecret(v);
    if (k.length >= 10) {
      try { await putSecret(ctx.home, KEYS[what], k, { saved: ctx.today() }); } catch (e) { ctx.out(storeLine(ctx, e)); return 1; }
      ctx.out(`${what} 키 저장됨(받은 날 ${ctx.today()}).`);
      return 0;
    }
    ctx.out(i < 2 ? '키 꼴이 아닙니다(10자 이상). 다시 붙여 넣으세요.' : '키 꼴이 세 번 맞지 않아 그만둠.');
  }
  return 1;
}

// forget claude|anthropic|openai|celeris: one secret taken out.
export async function forget(ctx, [what]) {
  if (!FORGET[what]) { ctx.out(`쓰는 법: setup.cmd forget ${Object.keys(FORGET).join(' | ')}`); return 1; }
  let gone;
  try { gone = await dropSecret(ctx.home, FORGET[what]); } catch (e) { ctx.out(storeLine(ctx, e)); return 1; }
  ctx.out(gone ? `${what} 지움.` : `${what}: 저장된 것 없음.`);
  return 0;
}
