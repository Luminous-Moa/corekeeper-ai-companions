import biomes from './biome-ko.json' with { type: 'json' };

// Display-only fallbacks for unmapped ground blocks and raw PugTilemap.Tileset names.
export const GOAL_GROUND_KO = {
  Dirt: '진흙 바닥', Stone: '돌 바닥', Obsidian: '흑요석 바닥', Lava: '용암 돌 바닥', Extras: '기타 지형',
  LarvaHive: '애벌레 군집 바닥', Nature: '풀 바닥', Mold: '곰팡이 바닥', Sea: '해변 모래 바닥',
  Clay: '점토 바닥', Sand: '모래 바닥', Turf: '이끼 바닥', City: '도시 바닥재', Desert: '사막 모래 바닥',
  DesertTemple: '사원 바닥', DesertTemple2: '미로 바닥', Snow: '눈 바닥', Meadow: '초원 바닥',
  DarkStone: '어두운 돌 바닥', Crystal: '크리스털 바닥', Alien: '외계 기술 바닥', GrimyStone: '때 묻은 돌 바닥',
  Eerie: '으스스한 지형', Glass: '유리 바닥', Explosive: '폭발 지형', NaturalExplosive: '자연 폭발 지형',
  ExplosiveForest: '숲 폭발 지형', ExplosiveDesert: '사막 폭발 지형', MAX_VALUE: '미확인 지형',
  Passage: '통로 바닥', Oasis: '오아시스 바닥', Moss: '이끼 덩굴 바닥', Excavation: '발굴지 바닥',
  ExcavationRock: '발굴지 암석 바닥', ExcavationDungeon: '발굴지 던전 바닥',
  ExcavationBorder: '발굴지 경계 바닥', ExcavationVoid: '발굴지 공허 바닥',
  BaseBuildingWood: '나무 건축재', BaseBuildingStone: '돌 건축재', BaseBuildingUnpainted: '무도색 건축재',
  BaseBuildingScarlet: '진홍 건축재', BaseBuildingCoral: '산호 건축재', BaseBuildingGalaxite: '갈락사이트 건축재',
  BaseBuildingMetal: '금속 건축재', BaseBuildingValentine: '밸런타인 건축재', BaseBuildingEaster: '부활절 건축재',
  BaseBuildingMeadow: '초원 건축재', BasebuildingGleamWood: '빛나는 나무 건축재', BaseBuildingExcavation: '발굴지 건축재',
};
for (const [color, ko] of Object.entries({
  Yellow: '노란색', Green: '초록색', Red: '빨간색', Purple: '보라색', Blue: '파란색', Brown: '갈색',
  White: '흰색', Black: '검은색', Orange: '주황색', Pink: '분홍색', Cyan: '하늘색', Grey: '회색', Peach: '복숭아색', Teal: '청록색',
})) {
  GOAL_GROUND_KO['BaseBuilding' + color] = ko + ' 건축재';
  GOAL_GROUND_KO['Glass' + color] = ko + ' 유리 바닥';
}
for (const ts of ['Moss', 'Passage', 'Excavation', 'ExcavationRock', 'ExcavationDungeon', 'ExcavationBorder', 'ExcavationVoid']) {
  GOAL_GROUND_KO['Ground' + ts + 'Block'] = GOAL_GROUND_KO[ts];
}
GOAL_GROUND_KO.GroundOasisblock = GOAL_GROUND_KO.Oasis;

export const normKey = s => s.toLowerCase().replace(/[\s\p{Cc}"“”]/gu, '');

const TILESET_CANON_LC = new Map();
export const TILESET_BY_GROUND_KO = new Map();
{
  const shortCounts = new Map();
  const shortEntries = [];
  for (const [ts, ko] of Object.entries(GOAL_GROUND_KO)) {
    if (ts.startsWith('Ground') || ts === 'MAX_VALUE') continue;
    TILESET_CANON_LC.set(ts.toLowerCase(), ts);
    const fullKey = normKey(ko);
    if (!TILESET_BY_GROUND_KO.has(fullKey)) TILESET_BY_GROUND_KO.set(fullKey, ts);
    const short = ko.replace(/\s*바닥재?$/, '').trim();
    if (short && short !== ko) {
      const sk = normKey(short);
      shortCounts.set(sk, (shortCounts.get(sk) || 0) + 1);
      shortEntries.push([sk, ts]);
    }
  }
  for (const [sk, ts] of shortEntries) {
    if (shortCounts.get(sk) === 1 && !TILESET_BY_GROUND_KO.has(sk)) {
      TILESET_BY_GROUND_KO.set(sk, ts);
    }
  }
}

export function groundKo(tileset) {
  if (typeof tileset !== 'string') return tileset;
  const s = tileset.trim();
  if (!s) return tileset;
  if (Object.hasOwn(GOAL_GROUND_KO, s)) return GOAL_GROUND_KO[s];
  const canon = TILESET_CANON_LC.get(s.toLowerCase());
  return canon && Object.hasOwn(GOAL_GROUND_KO, canon) ? GOAL_GROUND_KO[canon] : tileset;
}

export function groundId(name) {
  if (typeof name !== 'string') return null;
  const s = name.trim();
  if (!s) return null;
  const canon = TILESET_CANON_LC.get(s.toLowerCase());
  if (canon) return canon;
  return TILESET_BY_GROUND_KO.get(normKey(s)) || null;
}

const DISAMBIGUATE = new Map([
  ['WallTurfBlock', '이끼 블록(토양)'],
  ['WallMossBlock', '이끼 블록(이끼)'],
  ['InvisibleTrailerWallThin', 'Invisible Trailer Wall(얇음)'],
  ['InvisibleTrailerWallFull', 'Invisible Trailer Wall(두꺼움)'],
]);

export const displayKo = n => DISAMBIGUATE.get(n?.name) || n?.ko;

// An item's grade from the game data's rarity; a creature has none. Common (0) and uncommon (1) are shown without one.
const RARE = 2, EPIC = 3;
export const LEGENDARY = 4;
const GRADE_KO = { [RARE]: '희귀', [EPIC]: '에픽', [LEGENDARY]: '전설' };
export const gradeOf = n => (n?.type !== 'Creature' && GRADE_KO[n?.rarity]) || '';
// The grade after a name in a list; GRADE_MARK is that mark at the end of a name written back.
export const gradeMark = n => gradeOf(n) && ` (${gradeOf(n)})`;
const GRADE_MARK = new RegExp(`\\s*\\((?:${Object.values(GRADE_KO).join('|')})\\)$`);
export const itemQueryFields = {
  about: { target: ['key', 'id', 'name', 'item', 'text', 'place'] },
  goal: { key: ['target', 'id', 'goal', 'name'] },
  follow: { id: ['target', 'key', 'event', 'run', 'e', 'item'] },
  game: { target: ['name', 'item', 'key', 'text', 'id'] },
};
export const findQueryFields = { text: ['target', 'query', 'word', 'key', 'name', 'q2'] };
const trim = s => s.replace(/^[\s\u0085]+|[\s\u0085]+$/g, '');
const ITEM_NAME = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;
const itemVerbs = new Set('gather craft smelt cook store take drop give place equip unequip hold use farm hunt maintain clear_floor'.split(' '));

// The fields holding words to look for, not one item's name.
function wordFields(q) {
  if (q.q === 'find') return ['text', ...findQueryFields.text];
  return q.q === 'game' && q.op === 'find' ? ['target', ...itemQueryFields.game.target] : [];
}

function queryFields(q) {
  if (!Object.hasOwn(itemQueryFields, q.q) || (q.q === 'game' && ['rule', 'find'].includes(q.op))) return [];
  const [[primary, aliases]] = Object.entries(itemQueryFields[q.q]);
  return [primary, ...aliases];
}

function itemPosition(left, right) {
  if (right.startsWith(' 적용 안 됨')) return true;
  if (/\b(?:(?:station|chest|pot|ore|boss|warp|n|g:[a-z_]+):|second=)$/.test(left)) return true;
  const verb = /\b([a-z_]+)(?::|\s+)$/.exec(left);
  if (verb && itemVerbs.has(verb[1])) return true;
  return !right.startsWith('에서') && !/지대\)·\s*$/.test(left)
    && (/^(?:\s+x?\d+|\s*[+→]|:|\[슬롯)/.test(right) || /→\s*$/.test(left));
}

function protectedNames(report) {
  const w = report?.state?.world;
  return [w?.host?.name, ...[w?.team?.members, w?.visible_players]
    .flatMap(xs => Array.isArray(xs) ? xs.map(x => x?.name) : [])].filter(Boolean);
}

const protectedFields = new Set([
  'state.work.tactic.intent', 'state.work.tactic.anchor', 'state.world.can_do.tactic',
  'state.world.host.name', 'state.world.visible_players[].name', 'state.world.team.members[].name',
  'state.world.team.coop[].by', 'state.world.team.coop[].what', 'state.world.team.coop[].where',
  'state.world.team.coop[].to', 'state.world.team.coop[].partners',
  'state.world.team.coop[].responses[].who', 'state.world.team.coop[].responses[].note',
  'state.world.team.coop[].progress[].who',
  'recent.chat[].who', 'recent.chat[].text', 'recent.chat[].to',
  'state.work.host_orders[].text', 'state.work.host_orders[].note', 'state.body.open_requests[].reply',
  'state.work.avoid[].why', 'state.work.extra[].why', 'state.world.base.plan_prefs[].text',
  'state.body.lost_on_down[].picked_by[].who',
]);
const itemMaps = new Set(['state.body.me.bag', 'state.body.lost_on_down[].items', 'state.body.lost_on_down[].picked_by[].items', 'state.world.can_do.craft', 'state.world.can_do.craft_short', 'state.world.can_do.smelt']);
const itemFields = new Set([
  'state.work.extra[].item', 'state.world.team.coop[].item',
  'state.body.inventory_actions.bag_slots[].item', 'state.body.inventory_actions.chest_ids[].desc',
  'state.body.me.bag_slots[].item', 'state.world.can_do.gather[]', 'recent.ended[].item',
  'timeline[].ended_counts.item', 'state.world.farm.hoe', 'state.body.chest_ids[].desc',
]);

export function createItemNames(game) {
  const knownIdsLc = new Map(), idToDisplay = new Map(), idToRawKo = new Map();
  const displayToId = new Map(), ambiguous = new Map();
  for (const [key, n] of Object.entries(game?.nodes || {})) {
    if (!key.startsWith('o:') || !n.name) continue;
    knownIdsLc.set(n.name.toLowerCase(), n.name);
    if (!n.ko) continue;
    const display = displayKo(n);
    idToDisplay.set(n.name, display);
    idToRawKo.set(n.name, n.ko);
    if (display !== n.ko) {
      const k = normKey(n.ko);
      if (!ambiguous.has(k)) ambiguous.set(k, []);
      ambiguous.get(k).push(display);
    }
    for (const form of [display, ...(n.koForms || []), ...(n.alias || [])]) displayToId.set(normKey(form), n.name);
  }
  const biomeClash = new Set(Object.keys(biomes).filter(k => idToDisplay.has(k)));
  const displayOf = id => idToDisplay.get(id) || id;

  const nodeOf = id => game?.nodes[game.byName?.get(id)];
  // A bag slot with its item's grade beside the name.
  function gradedSlot(slot) {
    const grade = gradeOf(nodeOf(slot?.item));
    return grade ? { ...slot, grade } : slot;
  }

  // The legendary and epic items in the base chests whose inside is known (stock.mjs readStock), those with no way too, as
  // { base id: { place, items } }; a base with none is left out. null: the stock is not known.
  function baseGrades(stock) {
    if (!game || !stock?.has) return null;
    const grades = {};
    for (const [base, { label }] of stock.bases) {
      const ids = [...new Set(stock.chests.filter(c => c.base === base && c.opened).flatMap(c => Object.keys(c.items || {})))].sort();
      const items = [LEGENDARY, EPIC].map(rarity => GRADE_KO[rarity]).map(grade => [grade, ids.filter(id => gradeOf(nodeOf(id)) === grade)])
        .filter(([, l]) => l.length).map(([grade, l]) => `${grade} — ${l.map(displayOf).join('·')}`).join(' / ');
      if (items) grades[base] = { place: label.replace(/ 상자 합$/, ''), items };
    }
    return grades;
  }
  // The lines of what differs between two baseGrades, by base id (from {}: a line for each base).
  function baseGradeLines(prev, curr) {
    const line = (place, items) => `${place} 상자의 전설·에픽 물건: ${items}`;
    return [...Object.entries(curr).filter(([base, g]) => prev[base]?.place !== g.place || prev[base].items !== g.items).map(([, g]) => line(g.place, g.items)),
      ...Object.entries(prev).filter(([base]) => !curr[base]).map(([, g]) => line(g.place, '지금 아는 상자 내용에는 없음'))];
  }

  function translateText(text, { protectedNames = [], protectQuotes = true } = {}) {
    if (!game || !text || typeof text !== 'string') return text;
    const names = protectedNames instanceof Set ? protectedNames : new Set(protectedNames);
    const reserved = (id, left) => names.has(id) || /\b(?:area|p):$/.test(left);

    function translate(s) {
      // Collapse a labelled ID before scanning individual tokens.
      let start = 0, result = '';
      for (const m of s.matchAll(/\(([A-Za-z][A-Za-z0-9_]{1,63})\)/g)) {
        const id = m[1], display = idToDisplay.get(id);
        if (!display || names.has(id)) continue;
        const before = s.slice(start, m.index);
        const candidates = [display, idToRawKo.get(id), id].sort((a, b) => b.length - a.length);
        for (const label of candidates) {
          if (!before.endsWith(label)) continue;
          const left = before.slice(0, -label.length);
          if (/[가-힣A-Za-z0-9_]$/.test(left) || reserved(id, left)) continue;
          result += left + display;
          start = m.index + m[0].length;
          break;
        }
      }
      return (result + s.slice(start)).replace(/\b[A-Za-z][A-Za-z0-9_]{0,63}\b/g, (id, at, all) => {
        if (!idToDisplay.has(id)) return id;
        const left = all.slice(0, at);
        if (reserved(id, left) || (biomeClash.has(id) && !itemPosition(left, all.slice(at + id.length)))) return id;
        return displayOf(id);
      });
    }
    // A query written as JSON: its item fields translated, everything else in it as it is.
    function translateQuery(json) {
      try {
        const q = JSON.parse(json);
        for (const k of queryFields(q)) if (typeof q[k] === 'string') q[k] = translate(q[k]);
        return JSON.stringify(q);
      } catch { return json; }
    }
    if (!protectQuotes) return translate(text);
    return text.split('\n').map(line => {
      // Speech is stored verbatim, including any quotes typed by the speaker.
      const speech = /(?:한 말(?:\(아무도 부르지 않음\))?|채팅창 알림(?:\([^)]*\))?|문제 보고): "/.exec(line);
      if (speech) {
        const from = speech.index + speech[0].length, end = line.lastIndexOf('"');
        if (end >= from) return translate(line.slice(0, from)) + line.slice(from, end) + translate(line.slice(end));
      }
      let start = 0, out = '';
      for (const m of line.matchAll(/\{(?=[^{}]*"q"\s*:)(?:[^{}"]|"(?:\\.|[^"\\])*")*\}|".*?"(?= — (?:따름\(보고|그때 )|\([^(]*가 실제로 한 말\)| (?:\([^)]*에게\) )?\((?:실제로 한 말|내가 한 말|관찰 아님))|"(?:\\.|[^"\\])*"|“[^”]*”/g)) {
        const left = line.slice(0, m.index), query = m[0][0] === '{';
        if (!query && (/(?:세운 목표|그 답의 계획|앞선 답의 단계|건 목표|모드가 본 까닭) $/.test(left) || !/[A-Za-z]/.test(m[0]))) continue;
        out += translate(line.slice(start, m.index)) + (query ? translateQuery(m[0]) : m[0]);
        start = m.index + m[0].length;
      }
      return out + translate(line.slice(start));
    }).join('\n');
  }

  // baseLines: lines that follow team.base's own (baseGradeLines).
  function translateReport(report, opts = {}) {
    if (!game) return report;
    const names = new Set(opts.protectedNames ?? protectedNames(report));
    const show = v => translateText(v, { protectedNames: names });
    const item = v => idToDisplay.get(v) || translateText(v, { protectQuotes: false });
    function visit(v, path) {
      if (typeof v === 'string') {
        if (path === 'state.body.hotbar') return v.replace(/\b[A-Za-z][A-Za-z0-9_]{0,63}\b/g, id => idToDisplay.get(id) || id);
        if (path.startsWith('state.work.goal_ground.')) {
          // Glass is also an item ID. In terrain and seed conditions it denotes the tileset.
          const terrain = path.endsWith('.ground') || path.endsWith('.seed_fit');
          const text = translateText(v, { protectedNames: terrain ? ['Glass'] : [] });
          return text.replace(/\bplan:[\w-]+|(벽 )?\b([A-Za-z]\w*)\b/g, (token, wall, id) => {
            if (!Object.hasOwn(GOAL_GROUND_KO, id)) return token;
            const ko = GOAL_GROUND_KO[id];
            return wall ? wall + ko.replace(/ 바닥재?$/, '') : ko;
          });
        }
        if (path.startsWith('state.world.can_do.craft_short.') && path.endsWith('[]')) {
          return item(v);
        }
        if (itemFields.has(path)) return item(v);
        if (path === 'timeline[].effects[].detail') return translateText(v, { protectedNames: names, protectQuotes: false });
        return show(v);
      }
      if (Array.isArray(v)) {
        const shown = v.map(x => visit(x, path + '[]'));
        return path === 'state.world.team.base' ? [...shown, ...(opts.baseLines || [])] : shown;
      }
      if (!v || typeof v !== 'object') return v;
      if (path === 'state.body.inventory_actions.bag_slots[]') v = gradedSlot(v);
      return Object.fromEntries(Object.entries(v).map(([k, value]) => {
        const field = path ? path + '.' + k : k;
        const keep = protectedFields.has(field) || (path === 'timeline[]' &&
          ((v.kind === 'chat' && ['who', 'text', 'to'].includes(k))
            || (v.kind === 'coop_event' && ['id', 'text'].includes(k))
            || (v.kind === 'my_decision' && k === 'why')));
        return [itemMaps.has(path) ? item(k) : k, keep ? structuredClone(value) : visit(value, field)];
      }));
    }
    return visit(report, '');
  }

  function resolveOne(raw) {
    const pass = { ok: true, id: raw };
    if (!game || typeof raw !== 'string') return pass;
    const s = trim(raw);
    if (!s || s === 'null') return pass;
    return resolveName(bareName(s));
  }

  // A name without the grade a list shows after it; one whose own name ends so (푸딩(희귀)) stays whole.
  const bareName = s => (GRADE_MARK.test(s) && !resolveName(s).ok ? s.replace(GRADE_MARK, '') : s);

  function resolveName(s) {
    const [, base, variant] = /^(.+?)(#v\d+)$/.exec(s) || [null, s, ''];
    const known = knownIdsLc.get(base.toLowerCase());
    if (known) return { ok: true, id: known + variant };
    const key = normKey(base);
    if (ambiguous.has(key)) return { ok: false, reason: 'ambiguous', choices: [...ambiguous.get(key)] };
    const id = displayToId.get(key) || (ITEM_NAME.test(base) && base);
    return id ? { ok: true, id: id + variant } : { ok: false, reason: 'unknown' };
  }

  function resolvePlaceToken(raw) {
    if (!game || typeof raw !== 'string') return { ok: true, id: raw };
    const s = raw.trim();
    const prefix = /^(station|chest|pot|ore|boss|warp):/i.exec(s);
    if (!prefix) return { ok: true, id: s };
    const kind = prefix[1].toLowerCase(), rest = s.slice(prefix[0].length);
    if (kind === 'chest' && /^[+-]?\d+,\s*[+-]?\d+$/.test(rest)) return { ok: true, id: 'chest:' + rest };
    const m = /^([^@]+)@\s*([+-]?\d+)\s*,\s*([+-]?\d+)$/.exec(rest) || (kind === 'station' && /^([^@]+)$/.exec(rest));
    if (!m) return { ok: false, reason: 'place', rawName: s };
    const rawName = m[1].trim(), r = resolveOne(rawName);
    if (!r.ok) return { ...r, rawName };
    if (!ITEM_NAME.test(r.id)) return { ok: false, reason: 'place', rawName };
    return { ok: true, id: kind + ':' + r.id + (m[2] ? '@' + m[2] + ',' + m[3] : '') };
  }

  function explain(value, r) {
    const name = String(r.rawName ?? value).slice(0, 100);
    if (r.choices) return '‘' + name + '’은 여러 품목에 해당함. 다음 중 하나를 씀: ' + r.choices.join(', ');
    if (r.reason === 'place') return '장소 ‘' + name + '’의 이름과 좌표를 보고에 나온 형태로 씀';
    return '알 수 없는 품목 ‘' + name + '’. 보고·기억에 나온 이름을 그대로 씀';
  }

  function normalizeRecall(qs) {
    if (!game || !Array.isArray(qs)) return qs;
    return qs.map(input => {
      if (!input || typeof input !== 'object' || Array.isArray(input)) return input;
      const q = { ...input };
      delete q._nameError;
      const words = wordFields(q).find(k => q[k] != null && q[k] !== '');
      if (words && typeof q[words] === 'string') q[words] = bareName(q[words]);
      const field = queryFields(q).find(k => q[k] != null && q[k] !== '');
      if (!field || typeof q[field] !== 'string') return q;
      function target(raw) {
        const s = trim(raw);
        if (/^(?:o|p|player|area|tile|cell|b|e|r|h):|^\d+$/.test(s)) return s;
        let prefix = '', name = s;
        if (s.startsWith('n:')) {
          prefix = 'n:';
          name = s.slice(2);
        } else if (q.q === 'goal' || q.q === 'about' || q.q === 'follow') {
          const m = /^(g:)?([a-z_]+):(?:n:\s*)?(.+)$/.exec(s);
          if (m) {
            if (!itemVerbs.has(m[2])) return s;
            prefix = (q.q === 'about' ? 'g:' : m[1] || '') + m[2] + ':';
            name = m[3];
          } else if (q.q === 'goal') return s;
        }
        const r = resolveOne(trim(name));
        if (!r.ok) {
          if (prefix || r.reason === 'ambiguous') q._nameError ||= explain(name, r);
          return prefix ? raw : bareName(s);
        }
        return prefix + r.id.replace(/#v\d+$/, '');
      }
      q[field] = q.q === 'game' ? q[field].split(/[,，、]/).map(target).join(', ') : target(q[field]);
      return q;
    });
  }

  function decodeAnswer(a, { stripStrategy = false } = {}) {
    const raw = a && typeof a === 'object' ? { ...a } : a;
    if (raw && typeof raw === 'object') {
      delete raw.recall; delete raw.prefetch; delete raw.recall_keep;
      if (stripStrategy) { delete raw.strategy_align; delete raw.strategy_signal; delete raw.strategy_note; }
    }
    const answer = structuredClone(raw);
    const prefetch = Array.isArray(a?.prefetch) ? normalizeRecall(a.prefetch) : null;
    const drops = [];
    let error = null;
    if (!answer) return { answer, raw, drops, error, prefetch };
    if (!game) {
      for (const key of ['lock', 'hotbar']) byItem(key, name => ({ ok: true, id: name }));
      return { answer, raw, drops, error, prefetch };
    }

    // answer[key] ({ item: value }) with its names read by resolve, one entry an item
    function byItem(key, resolve) {
      const value = answer[key];
      if (!value || typeof value !== 'object' || Array.isArray(value)) return;
      const items = new Map();
      const valid = v => typeof v === 'boolean' || (key === 'lock' && Number.isInteger(v) && v >= 0 && v <= 9999);
      for (const [name, v] of Object.entries(value)) {
        const r = resolve(name);
        if (!r.ok) { drops.push(key + ' ' + explain(name, r)); continue; }
        const id = key === 'lock' || key === 'hotbar' ? r.id.replace(/#v\d+$/, '') : r.id;   // locks and pins include all variations
        if (items.has(id)) {
          if (!valid(items.get(id)) && valid(v)) items.set(id, v);
          drops.push(key + ' ‘' + id + '’ 중복 품목 뺌');
        } else items.set(id, v);
      }
      if (items.size) answer[key] = Object.fromEntries(items);
      else delete answer[key];
    }
    function convert(obj, field, path, required = false) {
      if (typeof obj?.[field] !== 'string') return true;
      const value = obj[field];
      const r = field === 'where' || field === 'at' ? resolvePlaceToken(value) : resolveOne(value);
      if (r.ok) { obj[field] = r.id; return true; }
      const message = path + '.' + field + ' ' + explain(value, r);
      if (required) error ||= message;
      else drops.push(message);
      return false;
    }
    if (answer.decision === 'set') {
      const steps = answer.plan ?? [answer.goal];
      if (Array.isArray(steps)) steps.forEach((step, i) => {
        const fields = step?.do === 'follow' ? ['item', 'second'] : ['item', 'second', 'where'];
        for (const field of fields) convert(step, field, answer.plan == null ? 'goal' : 'plan[' + i + ']', true);
      });
    }
    for (const key of ['extra', 'avoid', 'base']) {
      const value = answer[key];
      if (key === 'base' && value && !Array.isArray(value)) {
        if (!convert(value, 'at', key)) delete answer[key];
      } else if (Array.isArray(value) && value.length) {
        answer[key] = value.filter((e, i) => convert(e, key === 'extra' ? 'item' : 'at', key + '[' + i + ']'));
        if (!answer[key].length) delete answer[key];
      }
    }
    if (answer.coop != null) {
      const coopOpenHelp = (e) => e && typeof e === 'object' && !Array.isArray(e)
        && typeof e.op === 'string' && e.op.trim().toLowerCase() === 'open'
        && typeof e.kind === 'string' && e.kind.trim().toLowerCase() === 'help';
      if (Array.isArray(answer.coop)) {
        if (answer.coop.length) {
          answer.coop = answer.coop.filter((e, i) => !coopOpenHelp(e) || convert(e, 'item', 'coop[' + i + ']'));
          if (!answer.coop.length) delete answer.coop;
        }
      } else if (coopOpenHelp(answer.coop)) {
        if (!convert(answer.coop, 'item', 'coop')) delete answer.coop;
      }
    }
    for (const key of ['valuable', 'lock', 'hotbar']) byItem(key, resolveOne);
    if (Array.isArray(answer.about)) {
      const keys = new Set();
      for (const value of answer.about) {
        const s = typeof value === 'string' ? trim(value) : '';
        if (!s.startsWith('n:')) { keys.add(value); continue; }
        const name = trim(s.slice(2)), r = resolveOne(name);
        if (r.ok) keys.add('n:' + r.id.replace(/#v\d+$/, ''));
        else drops.push('about ' + explain(name, r));
      }
      if (keys.size) answer.about = [...keys];
      else delete answer.about;
    }
    return { answer, raw, drops, error, prefetch };
  }

  return { enabled: !!game, displayOf, groundKo, groundId, gradedSlot, baseGrades, baseGradeLines, protectedNames, translateText, translateReport, resolveOne, resolvePlaceToken, normalizeRecall, decodeAnswer };
}
