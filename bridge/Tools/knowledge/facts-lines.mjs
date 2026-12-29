// facts-lines.mjs — Korean lines for the game facts on a graph node (facts-source.mjs put them there).
// Design: work/2026-11/2026-11-10-정보추출/연결-설계.md 3.1 (session 코어키퍼-AI-캐릭터).
//
// One general frame per kind of fact, no branch per object: a bundle's facts are read through a table of groups
// (one output line each) and labelled leaves. A fact key that has no Korean label here is not written for a
// character; the developer view lists it as "원본 키" with its raw value.
//
// The rule for what a character reads (view = kg.openView, null = developer): a line that would be read wrongly is
// worse than no line (review 2026-11-10). So for a character:
//   - only labelled keys; never a key marked dev. dev marks drop tables, chests and spawning (kept closed as before),
//     every key the extraction read only as far as the converter (class-notes level C: the meaning is taken from the
//     field name, the code that uses it was not read), and keys that are only true under a condition we cannot state;
//   - a value that is an enum name appears only through a Korean word table; without a word it is left out
//     (factions are left out altogether: a faction name reads as "hostile" and the hostility table is not extracted);
//   - another object named by a fact shows its name only when that object is open to the character;
//   - a station's recipe conditions only for a seen station, and which boss only when that boss has been seen;
//   - flags that cancel each other are resolved before writing (a disabled attack is not an attack).
// Whether the node's facts are open at all is decided by the caller (kg.factsOpen).

import {
  SPECIAL_PATTERN_MAP,
  CORE_BOSS_PATTERN_MAP,
  SCARAB_BOSS_PATTERN_MAP,
  CICADA_BOSS_PATTERN_MAP,
  hydraPatternKey,
  summonPatternKey,
  hasFought,
  hasPattern,
  hasStaticAttackPattern,
  runtimeRangeMatches,
  hasAttackPattern,
  hasVariant,
  hasMortarShot,
  hasMortarFloor,
  shooterExperiencedProj,
} from './pattern-keys.mjs';

export const BUNDLE_ORDER = ['attacks', 'special', 'behaviour', 'damage', 'tile', 'farm', 'item', 'base'];
const BUNDLE_KO = { attacks: '몬스터 공격', special: '특수 공격', behaviour: '행동', tile: '환경·타일', farm: '농사·생물', item: '아이템 사용', base: '설치물·기지', damage: '피해 계산' };

// Up to three decimals; a small value keeps two significant digits (0.0044 stays 0.0044, not 0).
export const num = (x) => { const v = +x; return String(Math.abs(v) >= 0.1 || v === 0 ? +v.toFixed(3) : +v.toPrecision(2)); };
const get = (o, p) => p.split('.').reduce((a, k) => (a == null ? a : a[k]), o);
const isRef = (v) => v && typeof v === 'object' && !Array.isArray(v) && 'name' in v && ('id' in v || 'v' in v || 'value' in v);
const refId = (v) => v.id ?? v.v ?? v.value;
// words the extraction writes in English for a role or a shape (not game names)
const WORDS = { storage: '보관함', crafter: '자동 제작', movee: '자동화 팔이 옮길 수 있음', mineable: '자동 채굴 대상', miner: '자동 채굴기', mover: '옮기는 장치', consumer: '전기 소비', source: '전기 공급',
  lever: '레버', wire: '전선', logicCircuit: '논리 회로', connector: '연결', gate: '울타리 문', door: '문', circle: '원', rectangle: '사각형' };
// enum names with a Korean word whose meaning is plain; a name without a word is not written for a character
// (TileType names that say what the tile is by themselves. Not chrysalis or groundSlime: the game uses those types
//  for moss, coral, fungus soil, oil … — such a tile is named by its object, see tileName)
const TILE_KO = { ground: '땅바닥', wall: '벽', thinWall: '얇은 벽', water: '물', pit: '구덩이', ore: '광석', floor: '바닥재', bridge: '다리', rug: '깔개', fence: '울타리', roof: '지붕', roofHole: '지붕 구멍', rail: '레일',
  wateredGround: '물 준 땅', dugUpGround: '파낸 땅', smallStones: '작은 돌' };
const PET_KO = { Melee: '근접 공격', Range: '원거리 공격', Buff: '주인 강화' };
const OFFHAND_KO = { Shield: '방패 막기', Dash: '대시', GrapplingHook: '갈고리' };
// (a remark about the extraction by its shape, not by word pieces: "근거리" is not "근거")
const MEMO = /\.cs\b|\.json\b|읽지 않(?:았|음|은)|미확인|추정|확인하지 (?:못|않)|확인 못|찾지 못했|못 찾았|(?:몬스터공격값|몬스터-행동|몬스터-특수공격|환경-타일|농사-생물|아이템-사용|설치물-기지|피해-계산) 묶음|\[근거/;
// Text the extraction wrote for a developer (toolEffect): for a character without code names, file names and notes
// about the extraction. Parentheses that hold such things go, then whole sentences that still hold them.
function plainText(s) {
  let t = String(s).replace(/\s*\[근거[^\]]*\]/g, '');
  for (let i = 0; i < 3; i++) t = t.replace(/\s*\([^()]*\)/g, (m) => (/[A-Za-z]/.test(m) || MEMO.test(m) ? '' : m));
  return t.split(/(?<=\.)\s+/).map((x) => x.trim().replace(/\.$/, '')).filter((x) => x && !/[A-Za-z]{3,}/.test(x) && !MEMO.test(x)).join('. ');
}
const word = (s) => { const t = String(s).replace(/\s*\[근거[^\]]*\]/g, '').trim(); return WORDS[t] || t; };
const unitOf = (key, s) => (s.u != null ? s.u : /TilesPerSec$/.test(key) ? '칸/초' : /Tiles$/.test(key) ? '칸' : /(Sec|Seconds)$/.test(key) ? '초' : /Degrees$/.test(key) ? '도' : '');

// The name of another object a fact points at. A character reads it only when that object is open to it: the Korean
// name, else the game's English name, else the internal name marked as such. One it has not met is "(아직 못 본 것)",
// and an internal object without a game name (an explosion, a projectile, an unseen boss) is left out.
function objName(C, v) {
  const id = refId(v), n = C.g.nodes[`o:${id}`];
  const ko = n?.ko || v.ko, en = n?.en || v.en, name = v.name || n?.name;
  if (!C.view) return ko ? `${ko}(${name || id})` : name || `#${id}`;
  // (a name filled in later from the game's localization — names-extra.json, kg.applyNames: bosses, the Core — does
  //  not make an unmet one appear: such an object is still left out until met, as before it had a name)
  if (!known(C, `o:${id}`)) return ko && !n?.koFrom ? '(아직 못 본 것)' : null;
  return ko || en || (name ? `${name}(내부 이름)` : null);
}
// Open to the character: a monster (dump type Creature) only when seen, like its facts; anything else when open.
function known(C, k) {
  if (!C.view) return true;
  return C.g.nodes[k]?.type === 'Creature' ? !!C.view.seen?.has(k) : C.view.open.has(k);
}
// An object named by its ObjectID name only (a string in the facts): the same rule through the node of that name.
function objByName(C, name) {
  C.byName ||= new Map(Object.entries(C.g.nodes).filter(([k]) => k.startsWith('o:')).map(([, n]) => [n.name, n]));
  const n = C.byName.get(name);
  if (!n) return C.view ? null : String(name);
  return objName(C, { id: n.id, name: n.name });
}
// A tile given as { tileset, tileType[, chance] }. One TileType is used for quite different things (chrysalis for
// moss, coral, fungus soil; groundSlime for slime, acid and oil), so the tile is named by the object the game has
// for that (tileset, tileType) pair — the graph's t: node — under the usual rule for naming another object; without
// such an object, or when it is not open to the character, by the plain word of the type if it has one. "none" is
// no tile: nothing is written (and no chance of it).
function tileName(C, v) {
  const tt = v?.tileType, ts = v?.tileset;
  if (!tt || tt.name === 'none') return null;
  const objs = ts ? (C.g.out?.[`t:${refId(ts)}:${refId(tt)}`]?.tile_is || []).map((e) => e[2]) : [];
  let nm = null;
  if (objs.length === 1) {
    const n = C.g.nodes[objs[0]];
    nm = objName(C, { id: n.id, name: n.name });
    // (a character gets the type's plain word rather than "not met yet" or an internal name, when there is one)
    if (C.view && (nm === '(아직 못 본 것)' || (/\(내부 이름\)$/.test(nm || '') && TILE_KO[tt.name]))) nm = null;
  }
  if (!nm) nm = C.view ? TILE_KO[tt.name] || null : `${TILE_KO[tt.name] || tt.name}${ts ? `(${ts.name}:${tt.name})` : ''}`;
  if (!nm) return null;
  return `${nm}${typeof v.chance === 'number' && v.chance < 1 ? `(확률 ${num(v.chance * 100)}%)` : ''}`;
}
// A boss given by a name of the extraction ("SnakeBoss") or a hydra kind ({name: "Nature"}): the monster node of
// that name, of HydraBoss<kind>, or the only monster whose ObjectID name starts with it (SnakeBoss -> SnakeBossSegment).
// Named under the usual rule: a character reads it only for a boss it has seen.
function bossName(C, v) {
  const name = typeof v === 'string' ? v : v?.name;
  if (!name) return null;
  C.byName ||= new Map(Object.entries(C.g.nodes).filter(([k]) => k.startsWith('o:')).map(([, n]) => [n.name, n]));
  let n = C.byName.get(name) || C.byName.get(`HydraBoss${name}`);
  if (!n) { const l = [...C.byName.values()].filter((x) => x.type === 'Creature' && x.name?.startsWith(name)); if (l.length === 1) n = l[0]; }
  if (!n || n.type !== 'Creature') return C.view ? null : String(name);
  return objName(C, { id: n.id, name: n.name });
}
// An enum name: through the label's word table for a character (no word: left out); the developer sees both.
function enumName(C, v, s) {
  const raw = typeof v === 'string' ? v : v.name ?? String(refId(v));
  const ko = s.ko?.[raw];
  if (C.view) return ko || s.kodef || null;
  return ko ? `${ko}(${raw})` : raw;
}

// spec: 'label' or ['label', { t, u, omit, dev, each, skip, ko, kodef }]
//   t: 'obj' object reference(s) · 'objname' an ObjectID name · 'pct' ratio shown as % · 'x' multiplier · 'size' [w, h]
//      · 'str' a word of WORDS or text as written · 'text' developer prose (plainText for a character)
//      · 'not' a flag written when false · 'cond' a list of conditions (effect texts)
//   ko: the Korean words of an enum (kodef: what a character reads for a name without a word)
const norm = (spec) => (typeof spec === 'string' ? { l: spec } : { l: spec[0], ...(spec[1] || {}) });

function frag(C, key, v, s) {
  if (v == null || (s.dev && C.view) || (s.omit !== undefined && v === s.omit)) return null;
  const L = s.l, t = s.t, u = unitOf(key, s), P = L ? L + ' ' : '';
  const put = (x) => (x == null || x === '' ? null : `${P}${x}`);
  if (typeof v === 'boolean') return (t === 'not' ? !v : v) ? L : null;
  if (t === 'tile') return put(tileName(C, v));
  if (t === 'boss') return put(bossName(C, v));
  if (t === 'cond') { const l = condList(C, v); return l.length ? put(l.join(' · ')) : null; }
  if (typeof v === 'number') {
    if (t === 'pct' || (!t && /Ratio$/.test(key))) return `${P}${num(v * 100)}%`;
    if (t === 'x') return `${P}×${num(v)}`;
    return `${P}${num(v)}${u}`;
  }
  if (typeof v === 'string') {
    if (t === 'objname') return put(objByName(C, v));
    if (t === 'text') return put(C.view ? plainText(v) : word(v));
    if (s.ko) return put(enumName(C, v, s));
    return t === 'str' ? put(word(v)) : null;
  }
  if (Array.isArray(v)) {
    if (!v.length) return null;
    if (v.every((x) => typeof x === 'number')) {
      if (t === 'size') return `${P}${num(v[0])}×${num(v[1])}칸`;
      return v.length === 2 ? `${P}${v[0] === v[1] ? num(v[0]) : `${num(v[0])}~${num(v[1])}`}${u}` : `${P}${v.map(num).join('·')}${u}`;
    }
    if (v.every((x) => typeof x === 'string')) return t === 'str' ? put(v.map(word).join('·')) : null;
    if (s.each) { const parts = v.filter((x) => !(s.skip && s.skip(x))).map((x) => frags(C, x, s.each).join(', ')).filter(Boolean); return parts.length ? put(parts.map((p) => `(${p})`).join(' ')) : null; }
    const names = v.map((x) => (isRef(x) ? (t === 'obj' ? objName(C, x) : enumName(C, x, s)) : null)).filter(Boolean);
    return names.length ? put([...new Set(names)].join('·')) : null;
  }
  if (isRef(v)) return put(t === 'obj' ? objName(C, v) : enumName(C, v, s));
  return null;
}
const frags = (C, base, leaves) => Object.entries(leaves).map(([p, spec]) => frag(C, p.split('.').pop(), get(base, p), norm(spec))).filter(Boolean);

// Conditions as the game writes them (kg.condText: the tooltip text and unit of the condition).
function condList(C, list) {
  return (list || []).map((e) => {
    const id = e.conditionId ?? e.condition?.id, v = e.scaled?.nominal ?? e.value ?? e.rawValue;
    if (!(id > 0) || v == null) return null;
    if (C.view && !C.g.nodes[`c:${id}`]?.ko) return null;   // no game text for the effect: a character would get a code name
    return C.condText(`c:${id}`, v, e.durationSec > 0 ? e.durationSec : 0);
  }).filter(Boolean);
}
// A condition named by its ConditionID name -> the game's text for it (without the value). No game text: the name
// for the developer, nothing for a character.
function condKo(C, name) {
  C.condByName ||= new Map(Object.entries(C.g.nodes).filter(([k]) => k.startsWith('c:')).map(([, n]) => [n.name, n]));
  const n = C.condByName.get(name);
  return n?.ko ? n.ko.replace(/\s*\{0\}%?/g, '').trim() : C.view ? null : name;
}

// ---------------------------------------------------------------- the tables
// A group: [line label, where (a top key of the bundle's facts, or null = the facts themselves), leaves, options].
// options:
//   dev      developer view only (also a function (C, facts) -> true when it is)
//   not      a pattern of dump types the group is not written for
//   unless   a top key of the facts: when the object has it, the group is not written
//   need     a leaf path: a character gets the line only when that leaf was written
//   pre      (base, C, facts) -> the values to write: where flags cancel or change other keys
//   label    (base) -> the line label, where it depends on the values
//   caveat   { '<unresolved reason>|<class>': text } added to the line when the extraction left that open
//   note     text added to the line (or (base, C) -> text)
// Marked dev below with "C": read only as far as the converter (class-notes key table, level C).

export const ATTACK_KIND = { melee: '근접', jump: '점프', range: '원거리', charge: '돌진', touch: '접촉', explode: '자폭', mortar: '박격포', beam: '광선', ray: '광선',
  damageObject: '물건 부수기', snake: '몸통', bossJump: '보스 점프', boss: '보스' };
const D = { dev: 1 };
// Korean display labels for summoned/spawned combat entities that lack a dump ko name.
export const SUMMON_KO = {
  FireTrap: '화염 함정',
  Napalm: '화염 바닥',
  BirdBossStone: '치유 수정',
  BirdBossBeam: '하늘 광선',
  CoreBossBeam: '광선',
  CoreBossVoidImmuneZone: '공허 안전 지대',
  HydraBossIceShard: '얼음 파편',
  GiantCicadaBossShield: '보호막',
  OctopusTentacle: '촉수',
  NatureWormSegment: '야생 지렁이',
  MovingVoidTrap: '이동하는 공허 함정',
  CoreBossOrb: '코어 구슬',
  AmoebaBomb: '아메바 폭탄',
  DesertCicadaEnemy: '사막 매미',
  RobotBossVoidChaser: '공허 추적체',
};

const VIA_KO = {
  eggHatch: '알 부화',
  mortar: '박격포 착탄',
  hatch: '부화',
  deathSpawn: '사망 시',
  bossSystem: '소환',
  state: '소환',
};

// an object that can deal damage by itself: an enabled attack of the four kinds, or any special-attack fact
export const canHurt = (n) => (
  Boolean(n?.facts?.special)
  || (n?.facts?.attacks?.attacks || []).some((a) => !a.disabled)
  || (n?.variants || []).some((v) => v.var === 0 && (v.b === 'special' || (v.b === 'attacks' && (v.facts?.attacks || []).some((a) => !a.disabled))))
);
const LIVING = /^(Creature|Critter|Pet)$/;   // dump types that are not placed or automated as objects (group option: not)
const LEVEL_NOTE = '피해는 소환·설치될 때의 레벨에 따라 이 값과 다를 수 있음';

export const GROUPS = {
  special: [
    ['보스', 'boss', { isMainStoryBoss: ['주요 보스', D], chestOnDeath: ['죽으면 나오는 상자', { t: 'obj', dev: 1 }], optionalChest: ['추가 상자', { t: 'obj', dev: 1 }] }],
    ['격노', 'enrage', { enterAtHealthRatio: '체력이 이 비율 이하가 되면 격노', leaveAtHealthRatio: '이 비율 이상으로 회복하면 풀림', stateSec: '격노에 들어가는 연출' }],
    ['단계 전환', 'phase', { phase1AtHealthRatio: '체력이 이 비율 이하가 되면 다음 단계', transitionSec: '전환 시간', invulnerableSec: '전환 중 무적' }],
    ['취약 단계', 'vulnerable', { anticipationSec: '취약 효과가 붙은 뒤 취약 단계까지', vulnerableSec: '취약한 시간', endSec: '끝난 뒤 마무리 시간', leaveAfterHealthRatioLost: ['체력을 이만큼 잃으면 일찍 끝남', { t: 'pct' }],
      pushbackRadiusTiles: ['밀어내는 반지름', { omit: 0 }], destroyTilesWithinTiles: ['주변 타일을 부수는 반지름', { omit: 0 }] }],
    // (the damage is the converter's formula and passed the extraction's calculation check: a verified value, like
    //  the damage of the four attack kinds — review P3. "Converter only" closes keys whose meaning is a guess.)
    ['보스 점프', 'slimeJump', { damage: '착지 피해', anticipationSec: '예고', enragedAnticipationSec: '격노 때 예고', maxAirSec: '공중에 있는 시간(최대)', enragedMaxAirSec: '격노 때 공중 시간(최대)', landSec: '착지 뒤 굳는 시간' },
      { pre: (b, C) => (C.view && C.type === 'Creature' && !hasPattern(C.view, C.k, 'enrage') ? { ...b, enragedAnticipationSec: null, enragedMaxAirSec: null } : b) }],
    ['박격포', 'mortarShot', { shootAtSelf: '대상이 아니라 자기 자리에 쏨', damage: '탄 한 발의 피해', tileDamage: '타일 피해', 'projectile.impactRadiusTiles': '착탄 반지름', anticipationSec: '첫 발까지 예고', impactAfterLaunchSec: '발사 뒤 착탄까지',
      cooldownSec: '쿨다운', _halfWhenEnraged: '격노 중에는 쿨다운이 절반', shotsPerUse: ['한 번에 쏘는 탄', { u: '발' }], secBetweenShots: ['발사 묶음 사이 간격', { u: '초', omit: 0 }], spreadTiles: '대상 둘레로 흩어지는 거리', targetDistanceTiles: '쏠 수 있는 대상 거리',
      onlyInCombat: '전투 중에만', onlyWhenHealthRatioAtMost: ['체력이 이 비율 이하일 때만', { t: 'pct', omit: 1 }], hitsTiles: '타일도 부숨', projectile: ['탄', { t: 'obj' }] },
      // max scatter 0: no scatter. 0 shots: the projectile and its count are set at run time (the caveat says so).
      // The cooldown halves while enraged: said only for an object that has an enrage state (and when enrage is experienced).
      { pre: (b, C, f) => {
        let proj = b.projectile;
        if (C.view && C.type === 'Creature' && proj?.id > 0 && !hasPattern(C.view, C.k, `mortar:${proj.id}`)) {
          const rm = (C.node?.facts?.special?.runtimeMortars || []).find((x) => x.id > 0 && hasPattern(C.view, C.k, `mortar:${x.id}`));
          proj = rm ? { id: rm.id, name: rm.name } : null;
        }
        return { ...b, projectile: proj, spreadTiles: Array.isArray(b.spreadTiles) && !(b.spreadTiles[1] > 0) ? null : b.spreadTiles, shotsPerUse: Array.isArray(b.shotsPerUse) && !(b.shotsPerUse[1] > 0) ? null : b.shotsPerUse,
          _halfWhenEnraged: !!f.enrage && b.cooldownSec != null && (!C.view || C.type !== 'Creature' || hasPattern(C.view, C.k, 'enrage')) };
      },
        caveat: { 'runtime_override_by_boss_system|ShootMortarProjectileStateAuthoring': '보스 시스템이 실행 중에 탄·피해·시간 값을 바꾸므로 이 값대로가 아닐 수 있음', 'projectile_not_set_statically|ShootMortarProjectileStateAuthoring': '탄은 실행 중에 정해져 여기서는 알 수 없음' } }],
    ['박격포 탄', 'mortarProjectile', { radiusTiles: '착탄 반지름', hitTiles: '타일도 부숨(쏘는 쪽 설정이 우선)', isMagic: '마법 피해', bypassMaxDamagePerHit: '상대의 한 번 피해 상한을 무시', pushback: ['밀침(원본 값)', { omit: 0, dev: 1 }],
      napalmOnLand: ['착탄 자리에 남기는 것', { t: 'obj' }], spawnTilesOnLand: ['착탄 자리에 생기는 타일', { t: 'tile' }] },
      { pre: (b, C) => (!C.view || hasMortarFloor(C.view, C.g, C.k) ? b : { ...b, napalmOnLand: null, spawnTilesOnLand: null }) }],
    ['자폭', 'explodeState', { damage: '피해', tileDamage: '타일 피해', 'explosion.radiusTiles': '폭발 반지름', _onlyOnDeath: '죽을 때만 터짐', _noTracker: ['주변을 살피는 장치가 없어 거리·체력 조건 없이 자폭 상태에 들어감', D],
      proximityFuse: '가까이 오면 터짐', triggerWithinTiles: '이 거리 안에 오면 자폭 상태 시작', fuseSec: '자폭 상태에 들어간 뒤 터지기까지', _afterHurt: '조금이라도 맞은 뒤에만',
      onlyWhenHealthRatioBelow: ['체력이 이 비율 미만일 때만', { t: 'pct' }], explodeOnDeath: '죽을 때도 폭발' },
      // - without the proximity fuse it only blows up on death: the approach distance and health ratio do not apply;
      // - with the fuse but without a nearby-entities tracker on the object (the behaviour bundle has no detectRadius
      //   for it) the game enters the explode state at once, whatever the distance and health (ExplodeStateRequest,
      //   special-attack class-notes): the distance and health pieces are not written;
      // - a ratio of 1 means "once hurt at all" (class-notes), not "below 100%".
      { pre: (b, C) => {
        if (!b.proximityFuse) return { ...b, proximityFuse: null, triggerWithinTiles: null, fuseSec: null, onlyWhenHealthRatioBelow: null, explodeOnDeath: null, _onlyOnDeath: !!b.explodeOnDeath };
        if (C.node?.facts?.behaviour?.detectRadius == null) return { ...b, proximityFuse: null, triggerWithinTiles: null, onlyWhenHealthRatioBelow: null, _noTracker: true };
        return b.onlyWhenHealthRatioBelow === 1 ? { ...b, onlyWhenHealthRatioBelow: null, _afterHurt: true } : b;
      } }],
    // (ignoreExploding: when it goes off this Explosive makes no explosion — another component does, if any)
    ['폭발물', 'explosive', { ignoreExploding: ['터질 때 이 폭발물은 폭발을 만들지 않음', D], damage: '피해', tileDamage: '타일 피해', 'explosion.radiusTiles': '폭발 반지름', explosionDelaySec: '터진 뒤 피해까지' },
      { dev: (C, f) => !!f.explosive?.ignoreExploding,
        caveat: { 'damage_per_level_entity|ExplosiveAuthoring': LEVEL_NOTE, 'damage_mismatch|ExplosiveAuthoring': '타일 피해는 계산 값과 원본 값이 달라 확실하지 않음' } }],
    ['폭발', 'explosion', { radiusTiles: '반지름', damageDefault: ['기본 피해(터뜨린 쪽 값이 덮어씀)', D], tileDamageDefault: ['기본 타일 피해(터뜨린 쪽 값이 덮어씀)', D] }],
    ['부딪히면 폭발', 'explodeOnImpact', { damage: '피해', triggerWithinTiles: '쫓다가 이 거리 안에 닿으면 터지고 자신은 죽음', tileRadiusTiles: '터진 자리에 바닥 타일을 까는 반지름', spawnTiles: ['까는 타일', { t: 'tile' }] }],
    ['연쇄 폭발', 'sequenceExplosive', { triggerOnDeath: '죽은 뒤에 시작', initialDelaySec: '시작 뒤 폭발을 만들기까지',
      charges: ['폭발', { each: { count: ['수', { u: '개' }], ringRadiusTiles: '중심에서 거리', explodesAfterTriggerSec: '시작 신호 뒤 피해까지', 'explosion.radiusTiles': '폭발 반지름' } }] }],
    ['접촉 공격', 'touch', { damage: '피해', cooldownAfterHitSec: '맞힌 뒤 쿨다운', hitRadiusTiles: '판정 반지름' }, D],   // C
    ['지속 피해', 'continuous', { damage: '한 번 맞을 때 피해', hitRadiusTiles: '판정 반지름', pollSec: '못 맞혔을 때 다시 검사하는 간격', cooldownAfterHitSec: '맞힌 뒤 더해지는 쿨다운', isMagic: '마법 피해', isRanged: '원거리 피해',
      requiresElectricity: '전기가 들어와야 함' }, { caveat: { 'damage_per_level_entity|AttackContinuouslyAuthoring': LEVEL_NOTE } }],
    ['벽·물건 부수기', 'damageObject', { creatureDamage: '생물 피해(근접 공격이 따로 있으면 그 값이 쓰임)', tileDamage: '타일 피해', anticipationSec: ['예고', D], hitRadiusTiles: '생물 피해 판정 반지름' }],
    ['몸통(뱀)', 'snake', { damageDisabled: '마디에 닿아도 피해 없음(이동만)', damage: '마디에 닿으면 피해', segmentHitRadiusTiles: '마디 판정 반지름', engageWithinTiles: ['가장 가까운 플레이어가 이 거리 안이면 전투', { omit: 0 }], targeting: ['대상 고르기', D] },
      { pre: (b) => (b.damageDisabled ? { ...b, damage: null, segmentHitRadiusTiles: null } : b) }],
    ['애벌레 보스', 'bossLarva', { damage: '피해' }, D],   // C
    ['부화', 'hatch', { spawns: ['나오는 것', { t: 'obj' }], spawnCount: ['수', { u: '마리' }], hatchSec: '부화를 시작한 뒤 나오기까지' }],
    // (healPerSec: read up to the System. The level rule gives an amount per second; a percent mode would be % of max
    //  health — no object uses it, and one that did is left to the developer view)
    ['다른 몬스터 치유', 'healOther', { healPerSec: ['초당 치유량', { u: '' }], _healRaw: ['초당 치유(퍼센트 방식일 수 있음)', { u: '', dev: 1 }], anticipationSec: '치유 전 예고', healSec: '치유가 이어지는 시간', cooldownSec: '쿨다운', reachTiles: '치유가 닿는 거리' },
      { pre: (b) => (b.healRule === 'level' || b.healRule === 'authored' ? b : { ...b, healPerSec: null, _healRaw: b.healPerSec }) }],
    ['주변 치유', 'healNearby', { active: ['꺼져 있음', { t: 'not', dev: 1 }], healPerSec: ['초당 치유', { u: '' }], radiusTiles: '반지름', targetFaction: ['대상 진영', D] }, { dev: (C, f) => f.healNearby?.active === false }],
    ['순간이동', 'teleport', { cooldownSec: '쿨다운', startSec: ['사라지는 시간', D], endSec: ['나타나는 시간', D], distanceFromPlayerTiles: ['플레이어에게서 나타나는 거리', D], onlyBackToSpawn: '처음 자리로만 돌아감' }],
    ['방패', 'shield', { widthDegrees: '정면으로 막는 각도', startsActive: ['처음부터 켜짐', D] }],
    ['광선(회전)', 'ray', { damage: '한 번 맞을 때 피해', introSec: '나타나기 전 예고', hitIntervalSec: '피해 간격', activeSec: '유지 시간', activeSecIsInfinite: '전기가 끊길 때까지 유지', lengthTiles: '길이', radiusTiles: '굵기(반지름)',
      rotateDegreesPerSec: ['회전', { u: '도/초', omit: 0, dev: 1 }] }],
    ['광선', 'beam', { startSec: '시작 시간', loopSec: '유지 시간', endSec: '끝나는 시간', startDamageDelaySec: '피해가 시작되기까지' }, D],   // C
    ['새 보스', 'birdBoss', { landSec: '착지 시간', 'beamSpawn.cooldownSec': '광선 소환 쿨다운', 'stoneSpawn.cooldownSec': '돌 소환 쿨다운', 'stoneSpawn.stateSec': '돌 소환 상태 시간' }, D],   // C
    ['문어 보스', 'octopusBoss', { appearSec: '나타나는 시간', 'tentacleSpawn.cooldownSec': '촉수 소환 쿨다운', 'tentacleSpawn.stateSec': '촉수 소환 상태 시간' }, D],   // C
    ['풍뎅이 보스', 'scarabBoss', { chargeDamage: '돌진 피해', chargeCooldownSec: ['돌진 쿨다운', D], buryDurationSec: ['땅에 숨는 시간', { u: '초', dev: 1 }], unearthDurationSec: ['땅에서 나오는 시간', { u: '초', dev: 1 }] },
      { pre: (b, C) => {
        if (!C.view || C.type !== 'Creature') return b;
        const o = { ...b };
        for (const [f, pat] of Object.entries(SCARAB_BOSS_PATTERN_MAP)) if (!hasPattern(C.view, C.k, pat)) o[f] = null;
        return o;
      } }],
    ['히드라', 'hydra', { type: ['종류', D], 'damages.buriedAppear': ['땅속에서 솟을 때 주변 피해', { omit: 0 }], 'damages.beam': ['광선 박격포 탄 피해', { omit: 0 }], 'damages.stalactiteMortar': ['종유석 박격포 피해', { omit: 0 }],
      'damages.shockwave': ['충격파 박격포 피해', { omit: 0 }], 'damages.iceShardMortar': ['얼음 파편 박격포 피해', { omit: 0 }], 'damages.lavaMortar': ['용암 박격포 피해', { omit: 0 }], 'damages.nilipedeMortar': ['소환 박격포 피해', { omit: 0 }],
      buriedCooldownSec: ['땅속 전투 상태 쿨다운', D] },
      { pre: (b, C) => {
        if (!C.view || C.type !== 'Creature') return b;
        const d = b.damages ? { ...b.damages } : null;
        if (d) for (const dk of Object.keys(d)) {
          const pat = hydraPatternKey(dk, b.type?.name || C.k);
          if (!pat || !hasPattern(C.view, C.k, pat)) d[dk] = null;
        }
        return { ...b, damages: d };
      } }],
    ['코어 보스', 'coreBoss', { whirlwindProjectileDamage: '회오리 탄 피해', homingTriangleProjectileDamage: '유도 삼각 탄 피해', orbCount: ['구슬', { u: '개', dev: 1 }], orbDistanceTiles: ['구슬 거리', D] },
      { pre: (b, C) => {
        if (!C.view || C.type !== 'Creature') return b;
        const o = { ...b };
        for (const [f, pat] of Object.entries(CORE_BOSS_PATTERN_MAP)) if (!hasPattern(C.view, C.k, pat)) o[f] = null;
        return o;
      } }],
    ['벽 보스', 'wallBoss', { attackSec: '공격 시간', vulnerableSec: '취약한 시간', totalSegments: ['마디', { u: '개' }] }, D],   // C
    ['거대 매미', 'giantCicada', { armSlamDamage: '팔 내려치기 피해', armSlamAnticipationSec: ['예고', D], 'stages.count': ['단계', { u: '개' }], 'stages.transitionSec': ['단계 전환 시간', D] },
      { pre: (b, C) => {
        if (!C.view || C.type !== 'Creature') return b;
        const o = { ...b };
        if (!hasPattern(C.view, C.k, CICADA_BOSS_PATTERN_MAP.armSlamDamage)) { o.armSlamDamage = null; o.armSlamAnticipationSec = null; }
        if (!hasPattern(C.view, C.k, CICADA_BOSS_PATTERN_MAP['stages.count'])) o.stages = null;
        return o;
      } }],
    ['전기 구슬', 'electricOrb', { loopSec: '유지 시간', bounceOnWalls: '벽에 튕김' }, D],   // C
    ['범위 공격', 'aoe', { radiusTiles: '반지름', attackSec: ['공격이 이어지는 시간', { omit: 0 }], hitIntervalSec: ['피해 간격', { omit: 0 }] }],
    ['코어 보스 소환', 'coreBossSpawn', { activateWithinTiles: '플레이어가 이 거리 안이면 켜짐', spawnSec: '나오는 시간' }, D],   // C
    ['피해 구역', 'spawnAreaDamage', { areaDamageObject: ['남기는 것', { t: 'obj' }] }, D],   // C
  ],
  behaviour: [
    ['움직임', null, { speedTilesPerSec: '걷기', isFlying: '날아다니는 것으로 분류됨', immuneToPushBack: '밀려나지 않음', wanderTilesPerSec: '배회할 때', wanderWalkDistance: ['배회 한 번 거리', { u: '칸' }], wanderIdleSec: '배회 사이 멈춤',
      roamTilesPerSec: '정해진 길을 돌 때' },
      { pre: (b, C) => (C.view && C.type === 'Creature' && !hasFought(C.view, C.k) ? { ...b, immuneToPushBack: null } : b) }],
    ['쫓기', null, { chaseDisabled: '쫓지 않음', chaseTilesPerSec: '쫓는 속도', chaseStartDistance: ['쫓기 시작 거리', { u: '칸' }], chaseNeedsClearLine: '사이에 가로막는 것이 없어야 시작', chaseNeedsPath: '갈 길이 있어야 시작',
      chaseNeverGivesUp: '포기하지 않음', chaseGiveUpAfterSec: '포기까지', chaseRetryCooldownSec: '포기 뒤 다시 쫓기까지', chaseStartDelaySec: ['시작 전 대기', { omit: 0 }], chasePauseSec: ['쫓다가 멈추는 시간', { omit: 0 }],
      keepDistance: ['대상과 유지하는 거리', { u: '칸' }], sideStepDistance: ['이 거리 안이면 옆걸음', { u: '칸', omit: 0 }], chasePlayerTilesPerSec: '플레이어를 쫓는 속도', chasePlayerMinDistance: ['플레이어가 이만큼 떨어져야 쫓음', { u: '칸' }] },
      // Whom it chases is not in the extraction (behaviour tags unresolved; the enemy mark is on cattle too). For a
      // creature with no attack of its own (cattle, mounts, merchants) the line would read as "chases the player":
      // developer view only. For the others the line says that the target is not known.
      { dev: (C) => !canHurt(C.node), note: (b) => (b.chaseDisabled ? null : '무엇을 쫓는지는 자료에 없음'),
        pre: (b) => { const o = { ...b }; if (o.chaseDisabled) for (const k of Object.keys(o)) { if (/^(chase(?!Disabled)|keepDistance|sideStep)/.test(k)) o[k] = null; } if (o.chaseNeverGivesUp) o.chaseGiveUpAfterSec = o.chaseRetryCooldownSec = null; return o; } }],
    ['인식·전투', null, { faction: ['진영', D], isEnemy: ['적 표지(체력 식·난이도 배수에 쓰임, 적대 여부가 아님)', D], detectRadius: ['주변을 찾는 반지름', { u: '칸' }], combatRadius: ['전투 반지름 보정(반지름 − 0.5)', { u: '칸', dev: 1 }],
      idleNearPlayerDistance: ['가장 가까운 플레이어가 이 거리 안이면 멈춰 있음', { u: '칸' }], idleInCombatWhenHurtPlayerDistance: ['체력이 가득이 아니고 플레이어가 이 거리 안이면 전투 대기', { u: '칸' }],
      forceCombatNearSpawnPointDistance: ['처음 자리에서 이 거리 안에 플레이어가 있으면 전투 상태', { u: '칸' }], leaveCombatDelaySec: '전투 상태가 풀리기까지',
      followObject: ['따라다니는 것', { t: 'obj', dev: 1 }], followDistance: ['따라가는 거리', { u: '칸', dev: 1 }] }],
    ['체력', null, { maxHealth: '최대(보통 난이도)', maxHealthHard: '어려움', maxHealthCasual: '캐주얼', healthRegenPercentPerFiveSec: ['5초마다 최대 체력의 이만큼 회복', { u: '%', omit: 0 }], healthRegenDelayAfterCombatSec: '전투가 끝나고 회복 시작까지',
      healthRegenInCombat: '전투 중에도 회복', healthPerPlayerScaling: ['인원이 늘 때 체력 증가 반영 비율', { t: 'x' }] },
      // a creature's largest health is said by kg.mjs healthText alone: these four are the developer's
      { pre: (b, C) => ({ ...b, ...(b.healthRegenPercentPerFiveSec ? {} : { healthRegenDelayAfterCombatSec: null, healthRegenInCombat: null }), ...(C.view && C.type === 'Creature' ? { maxHealth: null, maxHealthHard: null, maxHealthCasual: null, healthPerPlayerScaling: null } : {}) }) }],
    ['받는 피해', null, { damageReduction: ['맞을 때마다 깎이는 피해', { omit: 0 }], maxDamagePerHit: '한 번에 받는 피해 상한(폭발 피해에는 적용되지 않음)', _capLifts: '돌진형이라 기절 중이거나 돌진이 부딪힌 동안은 이 상한이 풀림', minDamagePerHit: ['한 번에 받는 피해 하한', { omit: 0 }],
      reductionIgnoredWhenDrilled: '드릴 피해에는 감소 없음', immuneToRangedDamage: '원거리 공격은 피해 0', cantBeAttackedByNonPlayers: '플레이어 것이 아닌 공격은 맞지 않음', _firstFrameOnly: ['공격 불가 표지는 생긴 뒤 한 프레임뿐', D],
      nonHittable: '플레이어의 거리 기반 겨냥 대상에서 빠짐' },
      { pre: (b, C) => ({ ...b, cantBeAttackedByNonPlayers: b.cantBeAttackedOnlyFirstFrame ? null : b.cantBeAttackedByNonPlayers, _firstFrameOnly: !!(b.cantBeAttackedByNonPlayers && b.cantBeAttackedOnlyFirstFrame),
        _capLifts: b.maxDamagePerHit != null && (C.node?.facts?.attacks?.attacks || []).some((a) => a.kind === 'charge' && !a.disabled) && (!C.view || C.type !== 'Creature' || hasPattern(C.view, C.k, 'charge')) }) }],
    ['잠', null, { sleepAfterAwakeSec: '전투 중이 아니고 체력이 가득일 때 이만큼 지나면 잠듦', sleepDurationSec: '자는 시간', _sleepsUntilWoken: '정해진 시간 없이 깨울 때까지 잠(전투·피해·체력 감소로 깸)', sleepWakeUpSec: '깨는 데 걸리는 시간',
      sleepWakeByPlayerDistance: ['보이는 플레이어가 이 거리 안에 오면 깸', { u: '칸', omit: 0 }], sleepStaysAwakeWhilePlayerVisible: '플레이어가 보이면 잠들지 않음' },
      { pre: (b) => (Array.isArray(b.sleepDurationSec) && !(b.sleepDurationSec[1] > 0) ? { ...b, sleepDurationSec: null, _sleepsUntilWoken: true } : b) }],
    ['덤불에 숨기', null, { bushStaySec: '덤불에 머무는 시간', bushPeekSec: ['내다보는 시간', D] }],
  ],
  damage: [
    ['처음부터 가진 효과', null, { initialConditions: ['', { t: 'cond' }] }],
    ['효과를 받지 않는 것', null, { cantBeAffectedByHealing: '다른 개체의 치유', cantBeAffectedByEnvironment: '환경(타일) 효과', cantBeAffectedByAuras: '오라' }, D],   // C
  ],
  tile: [
    ['타일', 'tile', { tileType: ['종류', { ko: TILE_KO }], tileset: ['세트', D] }],
    ['타일 성질', 'tileTraits', { walkable: '걸을 수 있음', wallLike: '벽처럼 막음', damageableTile: '피해를 받는 타일' }],
    ['부수기', null, { indestructible: '공격 대상이 아님(부술 수 없음)', 'destructible.requiresDrill': '부수려면 드릴이 필요', diggable: '삽으로 파냄', removedByWater: '물뿌리개로 지워짐', damageableObject: ['피해 대상 표지', D],
      spawnTileOnDeath: ['부서지면 얹히는 타일', { t: 'tile' }], convertToTile: ['생기면 이 타일이 되고 물체는 사라짐', { t: 'tile' }] }],
    ['발밑 조건(안 맞으면 부서짐)', 'mustStandOn', { requiredTileObject: ['이 위에만 있음', { t: 'obj' }], anyWalkableTile: '걸을 수 있는 타일 위', water: '물 위', lava: '용암 위', pit: '구덩이 위' }],
    ['면역 구역', 'immunityZone', { shape: ['모양', { t: 'str' }], radius: ['반지름', { u: '칸' }], halfWidth: ['가로 반', { u: '칸' }], halfHeight: ['세로 반', { u: '칸' }], coveredTiles: ['덮는 칸', { u: '칸' }] },
      { pre: (b) => (b.shape === 'rectangle' ? { ...b, radius: null } : { ...b, halfWidth: null, halfHeight: null }) }],   // a rectangle does not use the radius
    ['면역 구역 끄기', 'disablesImmuneZoneOnUse', { removesZone: '쓰면 면역 구역을 걷음', destroyedAfterSec: '쓰고 부서지기까지' }],
    ['불 번짐', 'fireSpreader', { spreadIntervalSec: '둘레의 기름 바닥으로 불을 옮기는 간격', targetTile: ['옮겨 붙는 타일', { t: 'tile' }], spawnsOnIgnite: ['불이 붙으면 생기는 것', { t: 'obj' }] }],
    ['불 붙음', 'ignitable', { spawnOnIgnited: ['불이 붙으면 그 자리에 생기는 것', { t: 'obj' }] }],
    ['컨베이어', 'conveyor', { requiresElectricity: '전기가 들어와야 움직임' }],
    ['밀고 당기는 힘', 'forceField', { _pushes: '반지름 안의 대상을 밀어냄', _pulls: '반지름 안의 대상을 끌어당김', _pushesWhenOn: '켜진 동안 반지름 안의 대상을 밀어냄', _pullsWhenOn: '켜진 동안 반지름 안의 대상을 끌어당김',
      _mixed: '평소 힘과 켜진 동안 더해지는 힘의 방향이 반대(켜진 동안의 방향은 정해지지 않음)', radiusTiles: '반지름', activeDurationSec: ['켜져 있는 시간', { u: '초', omit: 0 }], inactiveDurationSec: ['꺼져 있는 시간', { u: '초', omit: 0 }] },
      // force > 0 pushes away from the source, < 0 pulls (class-notes). force is always on; forceDuringActivation ×
      // a curve is added while active. Only the active one: "while on". Both with opposite signs: the direction
      // while on depends on the curve, which is not read here, so only the standing direction is told.
      { pre: (b) => { const f = b.force || 0, a = b.forceDuringActivation || 0; const mixed = f && a && Math.sign(f) !== Math.sign(a);
        return { ...b, _pushes: f > 0, _pulls: f < 0, _pushesWhenOn: !f && a > 0, _pullsWhenOn: !f && a < 0, _mixed: !!mixed }; } }],
    ['물 공급', 'waterSource', { _is: '물뿌리개·양동이로 물을 뜰 수 있음', waterTileset: ['물 세트', D] }, { pre: (b) => ({ ...b, _is: true }) }],
    ['폭발이 퍼뜨리는 타일', null, { spawnTileOnExplosion: ['', { t: 'tile' }], 'spawnTileOnExplosion.durationSec': '퍼뜨리는 시간' }, { need: ['spawnTileOnExplosion'] }],
  ],
  farm: [
    ['자람', null, { growthStages: ['마지막 성장 단계 번호', { u: '' }], secondsPerStage: ['한 단계에(물 준 땅 위에서만 흐름)', { u: '초' }], secondsToFinalStage: ['다 자라기까지(물 준 땅 위 시간)', { u: '초' }], growsOnlyOnWateredGround: '물 준 땅에서만 자람',
      turnsIntoPlant: ['자라면 되는 식물', { t: 'obj' }], plantSecondsToFinalStage: ['그 식물이 수확할 수 있게 되기까지(물 준 땅 위 시간)', { u: '초' }], totalSecondsToHarvest: ['심고 수확까지(물 준 땅 위에서만 흐르는 시간)', { u: '초' }],
      resultHarvestObject: ['수확물', { t: 'obj' }], harvestObject: ['수확물', { t: 'obj' }], harvestAmountBase: ['기본 수확량', { u: '개' }], grownFromSeeds: ['씨앗', { t: 'obj' }], flowerOfPlant: ['이것을 수확물로 내는 식물', { t: 'obj', dev: 1 }],
      extractsTo: ['추출기로 분해하면', { t: 'obj' }] }],
    ['담는 양', null, { maxFullness: '가득 찼을 때의 양(물 등, 개수가 아님)' }],
    ['가축', null, { eatReachTiles: '먹이에 닿는 거리', secondsPerMeal: ['한 끼에(먹이까지 가는 시간 제외)', { u: '초' }], maxFoodUntilFull: ['이만큼 먹으면 더 먹지 않음', { u: '끼' }], breedMealsRequired: ['번식에 필요한 누적 끼니', { u: '끼' }],
      breedPartnerWithinTiles: '짝이 이 거리 안에 있어야 번식', babyObject: ['새끼', { t: 'obj' }], evolvesInto: ['자라면', { t: 'obj' }], mealsToEvolve: ['자라는 데 필요한 누적 끼니', { u: '끼' }], dumpCanCraft: ['내는 것(뽑기 자료)', { t: 'obj', dev: 1 }],
      saddledInto: ['안장을 얹으면', { t: 'obj', dev: 1 }] }],
    ['펫·소환수', null, { petType: ['펫 종류', { ko: PET_KO }], minionDamageMultiplier: ['소환수 피해 배수', { t: 'x' }], canMoveToCommandedPosition: '지시한 자리로 감' }],
    ['탈것', null, { rideSpeedMultiplier: ['탔을 때 플레이어 이동 속도 배수', { t: 'x' }], saddleSpeedMultiplier: ['이 안장을 단 탈것의 추가 배수', { t: 'x' }], rideSpeedWithDefaultSaddle: ['기본 안장으로 탔을 때 배수', { t: 'x' }], rammingDamage: '들이받기 기본 피해',
      defaultSaddle: ['기본 안장', { t: 'obj', dev: 1 }] }],
    // which boss a bait draws: told when the character has seen that boss; without it the line says nothing.
    // (the region is developer-only: the biome names have no Korean words here)
    ['미끼', null, { 'baitAttracts.boss': ['끌어들이는 보스', { t: 'boss' }], 'baitAttracts.hydraType': ['끌어들이는 보스', { t: 'boss' }], baitBiome: ['유효한 지역', D], baitRangeTiles: '땅속을 움직이는 보스가 이 거리 안에 있어야 끌림' },
      { need: ['baitAttracts.boss', 'baitAttracts.hydraType'] }],
  ],
  item: [
    ['도구', null, { toolKind: ['종류', { t: 'str', dev: 1 }], toolAreaTiles: ['효과 영역 최대', { t: 'size' }], toolCooldownSec: '쓰는 간격', toolWaterPerUse: '한 번에 쓰는 물', toolEffect: ['하는 일', { t: 'text' }] }],
    ['쓰기', null, { cooldownSec: ['쿨다운', { omit: 0 }], castTime: ['시전 시간', { u: '초', omit: 0 }], manaCost: '쓸 때마다 기본 마나', warmupSec: '첫 공격까지 예열', isPotion: '물약', summonsBosses: ['소환 자리 가까이에 두면 부를 수 있는 보스', { t: 'obj' }],
      commandsMinions: '소환수에게 공격을 명령함', cantBeSold: '팔 수 없음' }],
    ['내구도', null, { maxDurability: '최대' }],
    ['무기 판정', null, { meleeHitLengthTiles: '근접 길이', meleeHitWidthTiles: '근접 너비', beamDistanceTiles: ['광선 최대 길이', D], rangeProjectile: ['쏘는 탄', { t: 'obj', dev: 1 }], rangeExtraProjectiles: ['추가 탄', { u: '발' }],
      rangeSpreadAngle: ['추가 탄이 퍼지는 각도', { u: '도', dev: 1 }] }],
    ['탄', null, { projSpeedRaw: '속도(원본 값)', projLifetimeSec: '수명', projDamageRadius: ['판정 반지름', { u: '칸' }], projPiercesEnemies: '적을 뚫고 지나감', projMaxBounceCount: ['벽에서 튕기는 최대 횟수', { u: '번', omit: 0 }],
      projHitEverySec: ['지속 피해 간격', { omit: 0 }], projFiredBy: ['쏘는 무기', { t: 'obj' }] }, D],   // C
    ['빛', null, { lightHeldRange: '손에 들면 밝히는 범위', 'lightTable.range': '탁자 위에 올려두면 밝히는 범위' }],
    ['요리', null, { ingredientType: ['재료 종류', D], turnsIntoFood: ['혼자 요리하면', { t: 'obj', dev: 1 }], cookedEffects: ['요리 재료로 넣으면 음식에 주는 효과', { t: 'cond' }] }],
    ['보조손', null, { offHandMechanic: ['방식', { ko: OFFHAND_KO }], offHandCooldownSec: ['쿨다운', { omit: 0 }], 'offHandShieldTimers.parryWindowSec': '쳐내기 창', 'offHandShieldTimers.minShieldSec': '최소 막기 시간' },
      { pre: (b) => (b.offHandCooldownSec === b.cooldownSec ? { ...b, offHandCooldownSec: null } : b) }],   // the same cooldown is already on the 쓰기 line
  ],
  base: [
    ['놓기', 'placement', { size: ['크기', { t: 'size' }], onlyOnObjects: ['이 위에만', { t: 'obj' }] }, { not: LIVING }],
    ['보관 칸', 'inventory', { slots: ['칸 수', { u: '칸' }], oneItemPerSlot: ['칸마다 하나씩', D], usableByNearbyCrafting: ['가까운 제작대가 재료로 꺼내 씀', D], cantAddItems: ['넣을 수 없음', D],
      randomLootTable: ['처음 든 것(드롭 표)', { dev: 1 }], initialItems: ['처음 든 것', { dev: 1, each: { item: ['', { t: 'obj' }], amount: ['', { u: '개' }] } }] }],
    ['자동화', 'automation', { roles: ['역할', { t: 'str' }], requiresPowerWhenElectric: '전기가 필요', 'miner.damage': '한 번 칠 때 채굴 피해', 'miner.hitIntervalSeconds': ['채굴 간격', { u: '초' }], 'mover.moveSeconds': ['옮기는 시간', { u: '초' }],
      crafterSlots: ['자동 제작 칸', { u: '칸' }] }, { not: LIVING }],
    ['전기', 'electricity', { roles: ['역할', { t: 'str' }], sourceEnergy: ['공급량', { omit: 0 }], needsPower: '전기를 받아야 동작', maxPathTiles: '공급원에서 전기가 닿는 길이', isLever: ['레버', D], isWire: ['전선', D], blocksElectricity: ['전기를 막음', D] }],
    ['제작', 'crafting', { includedBuildings: ['이 제작대의 레시피도 함께 씀', { t: 'obj' }], incinerateSeconds: ['태우는 시간', { u: '초' }], 'extract.extractSeconds': ['추출 시간', { u: '초' }] }],
    ['보스 소환 자리', 'summonArea', { boss: ['보스', { t: 'obj' }], summonItems: ['필요한 물건', { t: 'obj' }], optionalBoss: ['다른 보스', { t: 'obj' }], optionalSummonItems: ['그 보스에 필요한 물건', { t: 'obj' }],
      itemMustBeWithinTiles: '물건을 이 거리 안 바닥에 놓음', totalSecondsBeforeSpawn: ['놓은 뒤 나오기까지', { u: '초' }], damageRadiusTiles: '나올 때 주변 개체에 피해를 주는 반지름', damageToEntities: '그 피해(플레이어에게는 0)' }],
    ['탐지', 'scanner', { objectToScan: ['찾는 것', { t: 'obj' }], summonInsteadOfScan: '찾는 대신 부름' }],
    // a seen merchant's goods: an item is named only when open; blank slots are not goods. The extraction's
    // "quantity" is the amount, or the item's initial amount when the amount is 1 — whether that is the stock is not
    // known, so the number is developer-only. (where a merchant appears is spawning: developer-only)
    ['상인', 'merchant', { items: ['파는 것', { skip: (x) => x.blank || x.stocked === false, each: { item: ['', { t: 'obj' }], quantity: ['수량 값', { u: '', dev: 1 }], requirement: ['', { ko: {}, kodef: '조건을 채워야 나옴' }] } }],
      restockSecondsRange: ['다시 채워지는 간격', { u: '초' }], spawnsInRoomWith: ['새로 오려면 방에 있어야 하는 것', { t: 'obj', dev: 1 }] }],
    ['자판기', 'vendingMachine', { slots: ['칸 수', { u: '칸' }], items: ['든 것', { dev: 1, each: { item: ['', { t: 'obj' }] } }] }],
    ['포탈', 'portal', { activatesAfterSeconds: ['놓인 뒤 켜지기까지', { u: '초' }] }, { unless: 'waypoint' }],
    ['웨이포인트', 'waypoint', { activationDistanceTiles: '플레이어가 이 거리 안에 와야 켜짐', activatesAfterSeconds: ['놓인 뒤 이만큼 지나야 켜질 수 있음', { u: '초' }], isCoreWaypoint: '코어 웨이포인트(켜진 포탈이 하나라도 있으면 켜짐)' }],
    ['보스 석상', 'bossStatue', { acceptsCrystal: ['넣는 수정', { t: 'obj' }], loadUpSeconds: ['넣은 뒤 충전 시간', { u: '초' }], outputSourceEnergy: '충전되면 내는 전기' }],
    ['침대', 'bed', { isBed: '침대', roomMaxTiles: ['방으로 치는 최대 면적', { u: '칸' }] }],
    ['문', 'door', { type: ['종류', { t: 'str' }] }],
    ['스프링클러', 'sprinkler', { radiusTiles: '반지름', area: ['범위', { t: 'str' }], intervalSecondsRange: ['물 주는 간격', { u: '초' }] }],
    ['이벤트 단말', 'eventTerminal', { radiusTiles: '구역 반지름(안에 플레이어가 있어야 타이머가 줄어듦)', startTimerSeconds: ['시작할 때 타이머(0이 되면 성공)', { u: '초' }], durationSeconds: ['타이머가 이 값에 닿으면 실패', { u: '초' }],
      lootTable: ['보상(드롭 표)', { dev: 1 }] }],
    ['재료로 넣기', 'recipeInput', { produces: ['만들어지는 것', { t: 'obj' }], amount: ['수', { u: '개' }], requiresNearbyObject: ['가까이 있어야 하는 것', { t: 'obj' }] }, D],
    ['전기가 들어오면', 'poweredState', { activationSeconds: ['켜지는 데', { u: '초' }], deactivationSeconds: ['전기가 모자라면 꺼지는 데', { u: '초' }] }],
    ['가까이 가면 터짐', 'proximityTrigger', { radiusTiles: '반지름', delaySeconds: ['들어온 뒤 터지기까지', { u: '초' }] }],
    ['시즌', 'season', { belongsTo: '시즌', removeFromWorldWhenOutOfSeason: '시즌이 아니면 사라짐' }, D],
    ['파는 칸', 'sellSlots', { slots: ['칸 수', { u: '칸' }] }],
    ['코어', 'theCore', { isCore: '코어 본체' }],
    ['영혼 구슬', 'soulOrb', { soul: '영혼' }, D],
  ],
};

// keys never listed as "원본 키" (the graph has them elsewhere, or they are bulk tables)
const RAW_SKIP = { damage: ['conditions', 'randomChanceConditions'], item: ['consumeEffects', 'weaponDamageByLevelDump', 'manaCostByLevel', 'inventoryExtraSizeByLevel', 'melodyListener'], attacks: ['classes'], special: [], behaviour: [], tile: [], farm: ['mutationTable', 'petTalentPool'], base: [] };

// ---------------------------------------------------------------- per-kind frames

// Monster attacks (monster-attacks.json): one line per attack with a summary — kind, damage, tell, length, hit time,
// cooldown, range. The other attack classes (touch, explosion, mortar, boss…) are told by the special-attack bundle.
// The difficulty factor (hard ×2, casual ×0.5) belongs to these four kinds of an object with the enemy mark only, so
// it is written on those lines, not as a heading over the special attacks.
function attackLines(C, f, used, k) {
  const lines = [];
  used.add('attacks');
  used.add('runtimeProjectiles');
  for (const fk of ['level', 'enemy', 'noAttack']) used.add(fk);
  const isCreature = C.type === 'Creature';
  const fought = !C.view || !isCreature || hasFought(C.view, k);
  if (fought) {
    const head = [];
    if (f.level != null) head.push(`레벨 ${f.level}`);
    // "no attack" means none of the four kinds; said only when the special bundle has no other damage for the object
    if (f.noAttack && !C.node?.facts?.special) head.push('근접·점프·원거리·돌진 공격이 없음');
    if (head.length) lines.push(`전투: ${head.join(', ')}`);
  }
  for (const a of f.attacks || []) {
    if (a.noSummary) continue;
    if (a.disabled) { if (!C.view) lines.push(`공격(${ATTACK_KIND[a.kind] || a.kind}): 꺼져 있어 쓰이지 않음(원본 disabled)`); continue; }
    if (C.view && isCreature && !hasAttackPattern(C.view, k, a, C.node)) continue;
    const p = [];
    p.push(a.damage != null ? `피해 ${a.damage}${f.enemy ? '(보통 난이도; 어려움 2배·캐주얼 절반)' : ''}` : '피해 모름');
    if (a.tell != null) p.push(`예고 ${num(a.tell)}초`);
    if (a.active != null) p.push(`공격 길이 ${num(a.active)}초`);
    if (a.hitAt != null) p.push(`시작 뒤 ${num(a.hitAt)}초에 맞음`);
    if (a.end) p.push(`끝난 뒤 굳음 ${num(a.end)}초`);
    if (Array.isArray(a.cooldown)) p.push(`쿨다운 ${a.cooldown[0] === a.cooldown[1] ? num(a.cooldown[0]) : `${num(a.cooldown[0])}~${num(a.cooldown[1])}`}초`);
    if (a.kind === 'charge') p.push(a.range ? `대상이 ${num(a.range)}칸 안이면 돌진` : '돌진 시작 거리 제한 없음');
    else if (Array.isArray(a.range)) p.push(a.range[1] == null ? `사거리 ${num(a.range[0])}칸 이상(상한 없음)` : `사거리 ${num(a.range[0])}~${num(a.range[1])}칸`);
    else if (a.range != null) p.push(`사거리 ${num(a.range)}칸`);
    if (a.hitRadius != null) p.push(`판정 반지름 ${num(a.hitRadius)}칸`);
    if (a.hits > 1) p.push(a.kind === 'range' ? `한 번에 ${a.hits}발` : `${a.hits}연타`);
    if (a.charge?.moveSpeedMultiplier != null) p.push(`돌진 속도 배수 ×${num(a.charge.moveSpeedMultiplier)}`);
    if (a.projectile) {
      const staticMatch = !C.view || !isCreature || hasStaticAttackPattern(C.view, k, a);
      const rtIds = staticMatch ? [] : runtimeRangeMatches(C.view, k, C.node);
      const projIds = staticMatch ? [a.projectile.id] : rtIds;
      for (const pid of projIds) {
        const pr = C.g.nodes[`o:${pid}`]?.facts?.attacks?.projectile;
        const bits = pr ? [pr.speedRaw != null ? `속도(게임 내부 값) ${num(pr.speedRaw)}` : null, pr.lifetimeSec != null ? `수명 ${num(pr.lifetimeSec)}초` : null, pr.damageRadius != null ? `판정 반지름 ${num(pr.damageRadius)}칸` : null].filter(Boolean) : [];
        p.push(`탄${C.view ? '' : ` o:${pid}`}${bits.length ? `(${bits.join(', ')})` : ''}`);
      }
    }
    lines.push(`공격(${ATTACK_KIND[a.kind] || a.kind}): ${p.join(', ')}`);
  }
  if (f.projectile) {
    used.add('projectile');
    const pr = f.projectile;
    const by = [...new Set([...(pr.usedBy || []).map((u) => `o:${String(u).split(':')[0]}`), ...(C.node?.shotBy || [])])];
    const who = by
      .filter((sk) => (!C.view ? true : shooterExperiencedProj(C.g, sk, k, C.view)))
      .map((sk) => objName(C, { id: C.g.nodes[sk]?.id, name: C.g.nodes[sk]?.name }))
      .filter(Boolean);
    lines.push(`몬스터가 쏘는 탄: ${[pr.speedRaw != null ? `속도(게임 내부 값) ${num(pr.speedRaw)}` : null, pr.lifetimeSec != null ? `수명 ${num(pr.lifetimeSec)}초` : null, pr.damageRadius != null ? `판정 반지름 ${num(pr.damageRadius)}칸` : null,
      who.length ? `쏘는 것 ${who.join('·')}` : null].filter(Boolean).join(', ')}`);
  }
  return lines;
}

function summonTargetLabel(C, s) {
  if (s.tile) {
    const tt = s.tile.tileType, ts = s.tile.tileset;
    if (!tt || tt.name === 'none') return null;
    const objs = ts ? (C.g.out?.[`t:${refId(ts)}:${refId(tt)}`]?.tile_is || []).map((e) => e[2]) : [];
    const objNode = objs.length === 1 ? C.g.nodes[objs[0]] : null;
    if (!C.view) {
      if (objNode?.ko) return `${objNode.ko}(${objNode.name})`;
      return `${TILE_KO[tt.name] || tt.name}${ts ? `(${ts.name}:${tt.name})` : ''}`;
    }
    return objNode?.ko || TILE_KO[tt.name] || null;
  }
  if (!(s.id > 0)) return null;
  const n = C.g.nodes[`o:${s.id}`];
  const name = s.name || n?.name || '';
  if (!C.view) {
    const ko = n?.ko || SUMMON_KO[name];
    return ko ? `${ko}(${name || s.id})` : name || `#${s.id}`;
  }
  return n?.ko || SUMMON_KO[name] || null;
}

function summonLines(C, f, used, k) {
  used.add('summons');
  used.add('runtimeMortars');
  const list = f.summons;
  if (!Array.isArray(list) || !list.length) return [];
  const items = [];
  for (const s of list) {
    if (C.view && !hasPattern(C.view, k, s.patternKey)) continue;
    const label = summonTargetLabel(C, s);
    if (!label) continue;
    const via = VIA_KO[s.via] || '소환';
    const bits = [];
    if (s.var > 0) bits.push(`변종 ${s.var}`);
    if (s.guaranteed) {
      const cnt = Array.isArray(s.amount) ? (s.amount[0] === s.amount[1] ? `${s.amount[0]}` : `${s.amount[0]}~${s.amount[1]}`) : '1';
      bits.push(`항상 추가 ${cnt}${s.kind === 'creature' ? '마리' : '개'}`);
    } else if (Array.isArray(s.amount) && s.amount.length === 2) {
      const cnt = s.amount[0] === s.amount[1] ? `${s.amount[0]}` : `${s.amount[0]}~${s.amount[1]}`;
      if (s.amount[0] !== 1 || s.amount[1] !== 1) bits.push(`${cnt}${s.kind === 'creature' ? '마리' : '개'}`);
    }
    if (typeof s.chance === 'number' && s.chance < 1) bits.push(`확률 ${num(s.chance * 100)}%`);
    items.push(`${via} ${label}${bits.length ? `(${bits.join(', ')})` : ''}`);
  }
  return items.length ? [`소환·생성물: ${items.join(' / ')}`] : [];
}

// Tiles: what standing on the tile does (stepEffects): the condition in the game's words, how long, what prevents it.
function stepLines(C, f, used) {
  used.add('stepEffects');
  const l = (f.stepEffects || []).filter((e) => !C.view || C.g.nodes[`c:${e.condition?.id}`]?.ko).map((e) => {
    const t = C.condText(`c:${e.condition?.id}`, e.value, e.durationSec > 0 ? e.durationSec : 0);
    const immune = (e.unlessHas || []).map((x) => condKo(C, x)).filter(Boolean);
    const more = [e.valueNote && !C.view ? `값 ${e.valueNote}` : null, immune.length ? `이 효과가 있으면 걸리지 않음: ${immune.join('·')}` : null, e.exclude ? `제외 ${e.exclude}` : null, e.note && !C.view ? e.note : null].filter(Boolean);
    return `${t}${more.length ? `(${more.join('; ')})` : ''}`;
  });
  return l.length ? [`밟고 있으면: ${l.join(' · ')}`] : [];
}

// Stations: the recipes that are open only on a condition (CraftingPrerequisites; any one condition is enough).
// A character reads them only for a station it has seen, and only as "some recipes need a condition": which boss
// must be beaten is told only for a boss the character has seen (an unseen boss stays unnamed).
// (the flag names of CraftingPrerequisites put into Korean words; the game's own boss names are not in the extraction)
const BOSS_KO = { birdBoss: '새 보스', octopusBoss: '문어 보스', scarabBoss: '풍뎅이 보스', hydraBossNature: '자연 히드라 보스', hydraBossSea: '바다 히드라 보스', hydraBossDesert: '사막 히드라 보스' };
const bossNode = (C, flag) => { C.byName ||= new Map(Object.entries(C.g.nodes).filter(([k]) => k.startsWith('o:')).map(([, n]) => [n.name, n])); return C.byName.get(flag[0].toUpperCase() + flag.slice(1)); };
function craftLines(C, f, used, k) {
  const c = f.crafting;
  if (!c) return [];
  used.add('crafting.recipes');
  if (C.view && !C.view.stations.has(k)) return [];
  const cond = (c.recipes || []).filter((r) => r.availableIf?.length);
  if (!cond.length) return [];
  if (C.view) {
    // any one condition opens the recipe, so every alternative is said ("… 또는 …"); a boss the character has not
    // seen is "아직 못 본 보스", never its name
    const by = new Map();
    for (const r of cond) {
      const parts = r.availableIf.map((a) => {
        if (a.kind === 'contentBundleAbsent') return '어떤 콘텐츠 묶음이 꺼져 있을 때';
        if (a.kind === 'contentBundlePresent') return '어떤 콘텐츠 묶음이 켜져 있을 때';
        if (a.kind !== 'bossKilled') return '다른 조건';
        const b = bossNode(C, a.boss);
        const nm = b && known(C, `o:${b.id}`) ? objName(C, { id: b.id, name: b.name }) : null;
        return `${nm || '아직 못 본 보스'}를 잡은 세계`;
      });
      const t = [...new Set(parts)].join(' 또는 ');
      by.set(t, (by.get(t) || 0) + 1);
    }
    return [`제작이 열리는 조건: 조건을 채워야 열리는 레시피가 ${cond.length}개 더 있음 — ${[...by].map(([t, n]) => `${n}개는 ${t}`).join(' / ')}`];
  }
  const by = new Map();
  for (const r of cond) {
    const t = r.availableIf.map((a) => (a.kind === 'bossKilled' ? `${BOSS_KO[a.boss] || a.boss}(${a.boss})를 잡은 세계` : a.kind === 'contentBundleAbsent' ? '어떤 콘텐츠 묶음이 꺼져 있을 때(묶음 이름은 모름)'
      : a.kind === 'contentBundlePresent' ? '어떤 콘텐츠 묶음이 켜져 있을 때(묶음 이름은 모름)' : a.kind)).join(' 또는 ');
    if (!by.has(t)) by.set(t, []);
    by.get(t).push(objName(C, r) || r.name);
  }
  return [...by].map(([t, names]) => `제작이 열리는 조건: ${[...new Set(names)].join('·')} — ${t}`);
}

const CUSTOM = { attacks: [attackLines], special: [summonLines], tile: [stepLines], base: [craftLines] };

// ---------------------------------------------------------------- one bundle's lines

function flatten(v, p, out) {
  if (v == null) return;
  if (Array.isArray(v) || isRef(v) || typeof v !== 'object') { out.push([p, v]); return; }
  for (const [k, x] of Object.entries(v)) flatten(x, p ? `${p}.${k}` : k, out);
}
const isDev = (opt, C, facts) => (typeof opt.dev === 'function' ? opt.dev(C, facts) : !!opt.dev);

export function bundleLines(C, key, facts, k) {
  if (!facts) return [];
  const ctx = C.k === k ? C : { ...C, k };
  const isCreature = ctx.type === 'Creature';
  const fought = !ctx.view || !isCreature || hasFought(ctx.view, k);
  if (ctx.view && isCreature && key === 'damage' && !fought) return [];
  const used = new Set(), lines = [];
  for (const f of CUSTOM[key] || []) lines.push(...f(ctx, facts, used, k));
  for (const [label, at, leaves, opt = {}] of GROUPS[key] || []) {
    const raw = at ? facts[at] : facts;
    if (raw == null) continue;
    for (const p of Object.keys(leaves)) if (!p.startsWith('_')) used.add(at ? `${at}.${p}` : p);
    if (typeof raw !== 'object' || (ctx.view && isDev(opt, ctx, facts)) || (opt.not && opt.not.test(ctx.type || '')) || (opt.unless && facts[opt.unless] != null)) continue;
    if (ctx.view && isCreature) {
      if (key === 'behaviour' && !fought && label !== '움직임') continue;
      if (key === 'special') {
        if (at && SPECIAL_PATTERN_MAP[at] && !hasPattern(ctx.view, k, SPECIAL_PATTERN_MAP[at])) continue;
        if (at === 'mortarShot' && !hasMortarShot(ctx.view, k, raw, ctx.node)) continue;
        if (at === 'hatch' && raw.spawns?.id > 0 && !hasPattern(ctx.view, k, summonPatternKey(raw.spawns.id, raw.spawns.variation || 0, raw.spawns.name))) continue;
      }
    }
    const base = opt.pre ? opt.pre(raw, ctx, facts) : raw;
    const fr = frags(ctx, base, leaves).map((x) => x.trim());
    if (!fr.length) continue;
    if (ctx.view && opt.need && ![].concat(opt.need).some((p) => frag(ctx, p.split('.').pop(), get(base, p), norm(leaves[p])) != null)) continue;
    const notes = [typeof opt.note === 'function' ? opt.note(base, ctx) : opt.note, ...Object.entries(opt.caveat || {}).filter(([rk]) => ctx.gaps?.has(`${key}|${rk}`)).map(([, t]) => t)].filter(Boolean);
    lines.push(`${label}: ${fr.join(', ')}${notes.length ? ` (${notes.join('; ')})` : ''}`);
  }
  if (!ctx.view && !ctx.noRaw) {
    const all = [];
    flatten(facts, '', all);
    const skip = RAW_SKIP[key] || [];
    const rest = all.filter(([p, v]) => ![...used].some((u) => p === u || p.startsWith(`${u}.`)) && !skip.some((s) => p === s || p.startsWith(`${s}.`)) && !(Array.isArray(v) && !v.length));
    if (rest.length) {
      let s = rest.map(([p, v]) => `${p}=${typeof v === 'object' ? JSON.stringify(v).slice(0, 90) : v}`).join('; ');
      if (s.length > 900) s = `${s.slice(0, 900)}… (${rest.length}개, 전체는 facts.mjs)`;
      lines.push(`원본 키(개발자 시점, ${BUNDLE_KO[key]}): ${s}`);
    }
  }
  return lines;
}

// How many labels a character can and cannot read (for the README and reports): [open, developer-only].
export function labelCount() {
  let open = 0, dev = 0;
  for (const groups of Object.values(GROUPS)) for (const [, , leaves, opt = {}] of groups) for (const spec of Object.values(leaves)) {
    if (opt.dev === 1 || norm(spec).dev) dev++; else open++;
  }
  return [open, dev];
}

// ---------------------------------------------------------------- a node's lines

const VARIANT_MAX_DEV = 24;

// g, k: the graph and the node key. view: the character's open view or null. condText(c, v, d): kg.condText bound to g.
export function factLines(g, k, view, { condText }) {
  const n = g.nodes[k];
  if (!n || (!n.facts && !n.variants)) return [];
  // gaps: what the extraction left unresolved on this object, as "<bundle>|<reason>|<class>" (for the caveats)
  const C = { g, view, condText, type: n.type, node: n, k, gaps: new Set((n.gaps || []).map(([b, , r, cls]) => `${b}|${r}|${cls || ''}`)) };
  const lines = [], base = {};
  for (const b of BUNDLE_ORDER) { base[b] = bundleLines(C, b, n.facts?.[b], k); lines.push(...base[b]); }
  let shownPattern = (base.attacks || []).some((l) => l.startsWith('공격(')) || (base.special || []).length > 0;
  // variations and duplicate sources: never merged into the node's own values
  const vl = [];
  const groups = new Map();
  for (const v of n.variants || []) { const gk = `${v.b}|${v.var}|${v.dup ? 'dup' : ''}`; if (!groups.has(gk)) groups.set(gk, []); groups.get(gk).push(v); }
  const byVar = new Map();
  const V = { ...C, noRaw: true };   // variants: the labelled lines only
  for (const [gk, list] of groups) {
    const [b, vr, dup] = gk.split('|');
    const varNum = Number(vr);
    if (view && n.type === 'Creature' && varNum > 0 && !hasVariant(view, k, varNum)) continue;
    if (dup) {
      const each = list.map((v) => bundleLines(V, b, v.facts, k).join(' / '));
      const same = each.every((x) => x === each[0]);
      if (!each.some(Boolean)) continue;
      if (b === 'special' || (b === 'attacks' && each.some((x) => x.includes('공격(')))) shownPattern = true;
      vl.push(`${BUNDLE_KO[b]}${+vr ? ` 변종 ${vr}` : ''}: 원본이 ${list.length}개라 값을 하나로 정하지 않음${same ? ` — 모두 같은 값: ${each[0]}` : ''}`);
      if (same && !+vr && !n.facts?.[b]) base[b] = bundleLines(V, b, list[0].facts, k);   // the other variations are told against it
      if (!same) list.forEach((v, i) => vl.push(`  원본 ${i + 1}${view ? '' : `(${v.src})`}: ${each[i] || '(쓸 줄 없음)'}`));   // a character never gets a sourceKey
    } else {
      const diff = list.flatMap((v) => bundleLines(V, b, v.facts, k)).filter((l) => !(base[b] || []).includes(l));
      if (diff.length && (b === 'special' || (b === 'attacks' && diff.some((l) => l.startsWith('공격('))))) shownPattern = true;
      if (!byVar.has(vr)) byVar.set(vr, []);
      byVar.get(vr).push(...diff);
    }
  }
  for (const [vr, diff] of [...byVar].sort((a, b) => a[0] - b[0])) {
    if (diff.length) vl.push(`변종 ${vr}(기본과 다른 줄): ${diff.join(' / ')}`);
    else if (!view) vl.push(`변종 ${vr}: 기본과 같음`);
  }
  const max = view ? Infinity : VARIANT_MAX_DEV;
  lines.push(...vl.slice(0, max));
  if (vl.length > max) lines.push(`(변종·원본 줄 ${vl.length - max}개 더: facts.mjs로 봄)`);
  if (view && n.type === 'Creature' && canHurt(n)) {
    if (!hasFought(view, k)) {
      lines.push(shownPattern
        ? '전투 정보: 아직 직접 싸워 보지 않아 체력·방어력·전투 행동은 모름 (직접 목격한 공격·패턴만 표시됨)'
        : '전투 정보: 아직 직접 싸워 보지 않아 체력·방어력·전투 행동·공격·패턴·변종은 모름');
    } else {
      lines.push(shownPattern ? '전투 정보: 직접 겪은 공격·패턴만 표시됨' : '전투 정보: 직접 겪은 공격·특수 패턴 없음');
    }
  }
  if (!view) {
    if (n.gaps?.length) lines.push(`미해결(개발자 시점): ${[...new Set(n.gaps.map(([b, vr, r]) => `${BUNDLE_KO[b]}${vr ? ` 변종 ${vr}` : ''} ${r}`))].join(', ')}`);
    const src = [...new Set(Object.values(n.factSrc || {}))];
    if (src.length) lines.push(`원본 sourceKey(개발자 시점): ${src.join(', ')}`);
  }
  return lines;
}
