import { DEFAULT_PORT, configPath, readConfig, resolvePort } from '../../ai-bridge/llm/table.mjs';
import { writeConfig } from './table-cmd.mjs';

const valid = (n) => Number.isInteger(n) && n >= 1 && n <= 65535;
const url = (n) => `http://127.0.0.1:${n}`;

export function portLine(n, status = false) {
  if (n === undefined) return `${DEFAULT_PORT} (기본)`;
  try {
    const p = resolvePort('', n);
    return `${p} (${status ? url(p) : 'config.json'})`;
  } catch {
    throw new Error('config.json의 port 값이 잘못되었습니다. setup.cmd port reset으로 초기화하세요.');
  }
}

export function port(ctx, args) {
  const [arg] = args;
  const reset = arg === 'reset' || arg === 'default';
  if (args.length > 1 || (args.length && !reset && (!/^\d+$/.test(arg) || !valid(Number(arg))))) {
    ctx.out('쓰는 법: setup.cmd port [1~65535 정수|reset]');
    return 1;
  }
  try {
    const cfg = readConfig(ctx.env);
    if (!args.length) {
      ctx.out(`브리지 포트: ${portLine(cfg.port)}`);
      return 0;
    }
    if (reset) delete cfg.port;
    else cfg.port = Number(arg);
    writeConfig(configPath(ctx.env), cfg);
    ctx.out(reset ? '브리지 포트를 기본값(8331)으로 되돌렸습니다.'
      : `브리지 포트를 ${cfg.port}으로 설정했습니다 (${url(cfg.port)}). 브리지와 게임을 다시 켜면 적용됩니다.`);
    return 0;
  } catch (e) { ctx.out(e.message); return 1; }
}
