// setup.mjs — the Core Keeper AI bridge's install and login commands (setup.cmd runs it). Node 24 is checked before
// anything else is loaded. List commands with setup.cmd help.
import { pathToFileURL } from 'node:url';

export const COMMANDS = {
  init: '고정 판 CLI·SDK 설치(npm ci)와 전용 폴더',
  status: '표와 연결마다 준비 상태(값 없이)',
  port: '[번호|reset] — 브리지 포트 보기·바꾸기 (기본 8331)',
  'kg-build': '[--game <폴더>] [--dump <파일>] [--no-catalog] — 내 PC 게임으로 지식 구축',
  set: '<캐릭터|role:front|role:roleCheck|role:exploreDir|role:bossTactic|role:moveTactic|role:precisionTactic> <방식> [모델] [강도] — 표 고치기',
  login: 'claude | codex [--device-auth] — 사용자가 자기 창에서',
  key: 'anthropic | openai | gemini | celeris | liquid — 사용자가 자기 창에서',
  forget: 'claude(로그아웃·옛 토큰 정리) | anthropic | openai | gemini | celeris | liquid — 인증/비밀값 지우기',
};

export function nodeProblem(version = process.versions.node) {
  const major = Number(String(version).split('.')[0]);
  return major >= 24 ? null : `Node 24 이상이 필요합니다(지금 v${version}).`;
}

// Runs one command; resolves its exit code. ctx: common.mjs makeCtx (tests give their own).
export async function main(argv, ctx = null) {
  const bad = nodeProblem();
  if (bad) { console.log(bad); return 1; }
  const { makeCtx } = await import('./setup/common.mjs');
  const c = ctx || makeCtx();
  const [cmd, ...rest] = argv;
  if (!cmd || cmd === 'help' || !COMMANDS[cmd]) {
    if (cmd && cmd !== 'help') c.out(`모르는 명령: ${cmd}`);
    for (const [k, v] of Object.entries(COMMANDS)) c.out(`  setup.cmd ${k.padEnd(8)} ${v}`);
    return cmd && cmd !== 'help' ? 1 : 0;
  }
  const mod = {
    init: () => import('./setup/init.mjs').then((m) => m.init), status: () => import('./setup/status.mjs').then((m) => m.status),
    set: () => import('./setup/table-cmd.mjs').then((m) => m.set),
    port: () => import('./setup/port-cmd.mjs').then((m) => m.port),
    'kg-build': () => import('./setup/kg-build.mjs').then((m) => m.kgBuild),
    login: () => import('./setup/secrets-cmd.mjs').then((m) => m.login), key: () => import('./setup/secrets-cmd.mjs').then((m) => m.key),
    forget: () => import('./setup/secrets-cmd.mjs').then((m) => m.forget),
  }[cmd];
  return (await mod())(c, rest);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) process.exitCode = await main(process.argv.slice(2));
