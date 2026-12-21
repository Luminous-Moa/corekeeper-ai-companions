// init.mjs — the installation: Windows x64 check, a stop while a bridge answers on its port (npm ci would meet its
// running claude.exe / codex.exe), the bridge home's folders and an empty config.json, npm ci of the
// pinned CLIs and SDKs in the setup folder (on a short PATH, install scripts and optional packages forced on), then the
// binaries checked — a claude.exe left as npm's small placeholder gets claude's own install script once more — and the
// next steps listed. Nothing outside the setup folder and the bridge home is written.
import fs from 'node:fs';
import path from 'node:path';
import { run } from '../../ai-bridge/llm/run.mjs';
import { platformProblem } from '../../ai-bridge/llm/home.mjs';
import { loadSdk } from '../../ai-bridge/llm/api-common.mjs';
import { DEFAULT_PORT, configPath, readConfig, resolvePort } from '../../ai-bridge/llm/table.mjs';
import * as C from '../../ai-bridge/llm/claude-cli.mjs';
import * as X from '../../ai-bridge/llm/codex-cli.mjs';
import { makeHome, shortPath, readJson, cliDirOf } from './common.mjs';

export const NPM_ARGS = ['ci', '--omit=dev', '--include=optional', '--ignore-scripts=false', '--no-audit', '--no-fund'];
const NPM_MS = 60 * 60e3;
export const bridgeUpMsg = (port = DEFAULT_PORT) => `브리지가 켜져 있습니다(127.0.0.1:${port}) — 브리지 창(start-bridge)을 끈 뒤 setup.cmd init을 다시 실행하세요.`;
export const BRIDGE_UP = bridgeUpMsg(DEFAULT_PORT);

// npm as [node, npm-cli.js] next to this node (npm.cmd cannot start without a shell).
export function npmOf(ctx) {
  if (ctx.npm) return [].concat(ctx.npm);
  const cli = path.join(path.dirname(process.execPath), 'node_modules', 'npm', 'bin', 'npm-cli.js');
  return fs.existsSync(cli) ? [process.execPath, cli] : null;
}

function isBridgeHealth(body) {
  return !!body && typeof body === 'object' && !Array.isArray(body)
    && typeof body.ok === 'boolean'
    && !!body.members && typeof body.members === 'object' && !Array.isArray(body.members);
}

// Whether our bridge answers /v1/health on its port (npm ci would meet its running claude.exe / codex.exe).
export async function bridgeUp(url) {
  let target = url;
  if (!target) {
    let port = DEFAULT_PORT;
    try { port = resolvePort(process.env.AI_BRIDGE_PORT, readConfig(process.env).port); } catch { /* fallback to default */ }
    target = `http://127.0.0.1:${port}/v1/health`;
  }
  try {
    const res = await fetch(target, { signal: AbortSignal.timeout(1500) });
    if (res.status !== 200) return false;
    return isBridgeHealth(await res.json());
  } catch { return false; }
}

const tailLines = (s, n) => String(s || '').trim().split(/\r?\n/).filter(Boolean).slice(-n);
const vs = (v, t) => `${v}${v === t ? '' : ` (확인된 판 ${t}과 다름)`}`;

export async function init(ctx, args = []) {
  const plat = platformProblem(ctx.platform || process);
  if (plat) { ctx.out(plat.replace(/^spawn: /, '')); return 1; }
  const npmRun = !args.includes('--skip-npm');
  if (npmRun) {
    let port = DEFAULT_PORT;
    try {
      port = resolvePort(ctx.env?.AI_BRIDGE_PORT, readConfig(ctx.env).port);
    } catch (e) {
      ctx.out(e.message);
      return 1;
    }
    const healthUrl = `http://127.0.0.1:${port}/v1/health`;
    if (await (ctx.bridgeUp || bridgeUp)(healthUrl)) { ctx.out(bridgeUpMsg(port)); return 1; }
  }
  makeHome(ctx.home);
  const cfg = configPath(ctx.env);
  if (!fs.existsSync(cfg)) { fs.writeFileSync(cfg, '{}\n'); ctx.out(`빈 설정을 만듦: ${cfg}`); }
  const env = { PATH: shortPath(ctx.env) };
  const installDir = cliDirOf(ctx);
  if (npmRun) {
    const npm = npmOf(ctx);
    if (!npm) { ctx.out('npm을 찾지 못함 — Node 24 설치(npm 포함)를 확인하세요.'); return 1; }
    if (installDir !== ctx.setupDir) {
      fs.mkdirSync(installDir, { recursive: true });
      for (const f of ['package.json', 'package-lock.json']) {
        const src = path.join(ctx.setupDir, f);
        if (fs.existsSync(src)) fs.copyFileSync(src, path.join(installDir, f));
      }
    }
    ctx.out('npm ci: 고정 판 claude·codex CLI와 SDK를 받습니다(처음에는 몇 분, 약 0.9GB).');
    const r = await run({ bin: npm[0], args: [...npm.slice(1), ...NPM_ARGS], cwd: installDir, addEnv: env, timeoutMs: NPM_MS });
    if (r.spawnError || r.timedOut || r.code !== 0) {
      ctx.out(`npm ci 실패(${r.spawnError || (r.timedOut ? '1시간 넘김 — 다시 실행하면 받은 것은 npm 캐시에서 이어집니다' : `exit ${r.code}`)}):`);
      for (const l of tailLines(r.err || r.out, 8)) ctx.out(`  ${l}`);
      return 1;
    }
    if (/allowScripts|install-scripts/i.test(r.err + r.out)) ctx.out('참고: npm이 설치 스크립트 허용 경고를 냈습니다. 아래 실행 파일 확인을 봅니다.');
  }
  const claude = ctx.bins.claude || C.claudeBin(installDir), codex = ctx.bins.codex || X.codexBin(installDir);
  let cp = C.binProblem(claude), why = '';
  const installCjs = path.join(installDir, 'node_modules', '@anthropic-ai', 'claude-code', 'install.cjs');
  if (cp && /연결되지 않음/.test(cp)) {
    if (!fs.existsSync(installCjs)) why = 'claude 패키지의 설치 스크립트가 없음 — 위 npm ci 출력을 확인하세요';
    else {
      ctx.out('claude 실행 파일이 껍데기뿐이라 claude의 설치 스크립트를 한 번 더 돌립니다.');
      const r = await run({ bin: process.execPath, args: [installCjs], cwd: path.dirname(installCjs), addEnv: env, timeoutMs: 5 * 60e3 });
      cp = C.binProblem(claude);
      if (cp) why = `설치 스크립트를 다시 돌려도 실행 파일이 연결되지 않음(exit ${r.code ?? r.spawnError}): ${tailLines(r.err || r.out, 3).join(' / ') || '출력 없음'}`;
    }
  }
  const xp = X.binProblem(codex);
  const sdks = [['@anthropic-ai/sdk', await loadSdk('@anthropic-ai/sdk', installDir)], ['openai', await loadSdk('openai', installDir)]];
  const tested = readJson(path.join(ctx.setupDir, 'tested-versions.json'), {});
  const cv = cp ? null : await C.version({ bin: claude, home: ctx.home }), xv = xp ? null : await X.version({ bin: codex, home: ctx.home });
  ctx.out(`claude: ${cp ? why || cp.replace(/^spawn: /, '') : vs(cv, tested['claude-cli'])}`);
  ctx.out(`codex: ${xp ? `${xp.replace(/^spawn: /, '')} — 위 npm ci 출력을 확인하세요` : vs(xv, tested['codex-cli'])}`);
  for (const [p, ok] of sdks) ctx.out(`${p}: ${ok ? '있음' : '없음'}`);
  if (cp || xp || sdks.some(([, ok]) => !ok)) return 1;
  ctx.out('init 끝. 다음: setup.cmd status → (사용자) setup.cmd login claude / login codex → (선택, 사용자) setup.cmd key … → setup.cmd status');
  return 0;
}
