import { potionFlag } from '../knowledge/kg.mjs';
import { isSideBundle } from './sidefacts.mjs';

function supplyLine(place, list, game, view, nowSec) {
  const food = [], potions = [];
  let complete = list.complete;
  for (const row of list.rows) {
    const key = game.byName.get(row.item);
    const potion = key ? potionFlag(game, key, view) : null;
    const age = Number.isFinite(nowSec) && row.openedUnix ? Math.floor(nowSec - row.openedUnix) : null;
    if (potion === null || (age !== null && age < 0)) {
      complete = false;
      continue;
    }
    if (!potion && !row.food) continue;
    const time = !row.openedUnix ? '' : age === null ? `Unix ${row.openedUnix}` : `${age}초 전`;
    (potion ? potions : food).push({ row, time });
  }
  const times = new Set([...food, ...potions].map((entry) => entry.time));
  const commonTime = times.size === 1 ? [...times][0] : '';
  const details = [!complete && '부분 확인', commonTime && `가장 오래된 열람 ${commonTime}`].filter(Boolean);
  const empty = complete ? '0개' : '미확인';
  const format = (items) => items.map(({ row, time }) => {
    const variant = row.variation ? `, 변형 ${row.variation}` : '';
    const opened = time && !commonTime ? `, 가장 오래된 열람 ${time}` : '';
    return `${row.item}(확인 ${row.total}, 가용 ${row.available ?? '미확인'}${variant}${opened})`;
  }).join(', ') || empty;
  return `${place}${details.length ? `(${details.join(', ')})` : ''} — 회복 음식 [${format(food)}] / 치유 물약 [${format(potions)}]`;
}

export function supplyFacts(side, { mem, view, nowSec }) {
  const supply = isSideBundle(side) && side.vitals?.supply;
  if (!supply || !(mem?.game?.byName instanceof Map) || !(view?.open instanceof Set)) return '';
  if (side.stock?.standing && side.stock.standing !== supply.base) return '';
  const bag = supplyLine('가방', supply.bag, mem.game, view, nowSec);
  const chest = supplyLine(`현재 기지 ${supply.base} 상자`, supply.chests, mem.game, view, nowSec);
  return `${bag}\n${chest}`;
}
