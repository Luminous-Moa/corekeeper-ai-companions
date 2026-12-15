import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { parseArgs } from 'node:util';

const STEAM = 'C:\\Program Files (x86)\\Steam';

export function parseLibraryFoldersVdf(text) {
  return [...text.matchAll(/"path"\s+"([^"]+)"/gi)].map((m) => m[1].replaceAll('\\\\', '\\'));
}

function defaultSteamRoots() {
  const roots = [STEAM];
  if (process.platform === 'win32') {
    try {
      const result = execFileSync('reg.exe', ['query', 'HKCU\\Software\\Valve\\Steam', '/v', 'SteamPath'],
        { windowsHide: true, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
      const steamPath = result.match(/SteamPath\s+REG_SZ\s+(.+)/i)?.[1].trim();
      if (steamPath) roots.push(steamPath);
    } catch { /* Steam may not be registered. */ }
  }
  return roots;
}

export function findCoreKeeperDir({ gameArg, env = process.env, steamRoots, fsImpl = fs } = {}) {
  const gameAt = (root) => path.join(root, 'steamapps', 'common', 'Core Keeper');
  const valid = (dir) => !!dir
    && fsImpl.existsSync(path.join(dir, 'CoreKeeper_Data/StreamingAssets/Conf/ID/ObjectID.json'))
    && fsImpl.existsSync(path.join(dir, '..', '..', 'appmanifest_1621690.acf'));
  if (gameArg !== undefined) return valid(gameArg) ? gameArg : null;
  for (const dir of [env.CORE_KEEPER_DIR, gameAt(STEAM)]) if (valid(dir)) return dir;
  for (const root of steamRoots ?? defaultSteamRoots()) {
    let text;
    try { text = fsImpl.readFileSync(path.join(root, 'steamapps', 'libraryfolders.vdf'), 'utf8'); }
    catch { continue; }
    for (const lib of parseLibraryFoldersVdf(text)) {
      const dir = gameAt(lib);
      if (valid(dir)) return dir;
    }
  }
  return null;
}

export function defaultAiPlayersDir(env = process.env) {
  return path.join(env.USERPROFILE || os.homedir(), 'AppData', 'LocalLow', 'Pugstorm', 'Core Keeper', 'AIPlayers');
}

export async function kgBuild(ctx, rest) {
  let args;
  try {
    args = parseArgs({ args: rest, options: {
      game: { type: 'string' }, dump: { type: 'string' }, 'no-catalog': { type: 'boolean' },
    } }).values;
  } catch {
    ctx.out('쓰는 법: setup.cmd kg-build [--game <폴더>] [--dump <파일>] [--no-catalog]');
    return 1;
  }
  if (args.game !== undefined && !args.game.trim()) {
    ctx.out('쓰는 법: setup.cmd kg-build [--game <폴더>] [--dump <파일>] [--no-catalog]');
    return 1;
  }
  const game = findCoreKeeperDir({ gameArg: args.game, env: ctx.env });
  if (!game) {
    ctx.out('Core Keeper 설치 폴더를 찾지 못했습니다. --game "<설치 폴더>"로 지정해 주세요.');
    return 1;
  }
  const players = defaultAiPlayersDir(ctx.env);
  const dump = args.dump || path.join(players, 'knowledge-dump.json');
  if (!fs.existsSync(dump)) {
    ctx.out('knowledge-dump.json이 없습니다. 게임 월드 채팅에 /ai kgdump 를 한 번 입력한 뒤 다시 실행하세요.');
    return 1;
  }

  const data = path.join(ctx.home, 'knowledge');
  const catalog = path.join(players, 'memsql-catalog');
  const tool = (name) => path.join(ctx.setupDir, '..', 'knowledge', name);
  // Child output includes the build ID, graph counts and catalog ID.
  const runNode = ctx.runNode ?? ((script, argv) => ctx.spawnInherit(process.execPath, [script, ...argv], { env: ctx.env }));
  if (await runNode(tool('build.mjs'), ['--game', game, '--dump', dump, '--data', data]) !== 0) {
    ctx.out('게임 지식 구축에 실패했습니다.');
    return 1;
  }
  const currentPath = path.join(data, 'current.txt');
  const buildId = fs.existsSync(currentPath) ? fs.readFileSync(currentPath, 'utf8').trim() : '';
  const extraOut = buildId ? path.join(data, buildId, 'names-extra.json') : path.join(data, 'names-extra.json');
  const rootExtra = path.join(data, 'names-extra.json');
  const clearStaleExtra = () => {
    for (const target of rootExtra === extraOut ? [extraOut] : [extraOut, rootExtra]) {
      try { fs.rmSync(target, { force: true }); }
      catch (err) { ctx.out(`참고: 기존 추가 이름 파일 정리를 건너뜁니다(${target}: ${err?.code || err?.message || err}).`); }
    }
  };
  if (fs.existsSync(path.join(game, 'CoreKeeper_Data', 'resources.assets'))) {
    const extraCode = await runNode(tool('names-extra.mjs'), ['--data', data, '--game', game, '--out', extraOut]);
    if (extraCode !== 0) {
      clearStaleExtra();
      ctx.out('참고: 보스 등 추가 이름 추출을 건너뛰고 계속 진행합니다.');
    }
  } else {
    clearStaleExtra();
  }
  if (!args['no-catalog'] && await runNode(tool('memcatalog.mjs'), ['--data', data, '--out', catalog]) !== 0) {
    ctx.out('게임 지식은 구축했으나 카탈로그 생성에 실패했습니다.');
    return 1;
  }
  ctx.out(`게임 지식 구축 완료: ${data}`);
  if (!args['no-catalog']) ctx.out(`카탈로그: ${catalog}`);
  return 0;
}
