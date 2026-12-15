// facts-rules.mjs — which rules of the game-fact extraction a character may read, and in what text.
// (review 2026-11-10, three rounds) The user's decision — a monster never seen, drop tables and spawn places stay
// closed — weighs more than "rule nodes are open to everyone". So an extracted rule is developer-only by default.
// A character reads a rule only when all of this holds:
//   1. it is on OPEN_RULES: a general rule that names no particular monster or boss, gives no monster's numbers and
//      says nothing of spawn places or conditions, chests, drops or a merchant's goods;
//   2. its character text is clean: no file path, no remark about the extraction, no monster name, chest, loot,
//      drop or spawn word;
//   3. it can be read: the text is not mostly code names (READABLE below). Putting such rules into plain words is a
//      later step; until then they are developer-only.
// The character text is the extraction's own text. Nothing in a formula is reworded: only whole parentheses and
// whole sentences that are remarks about the extraction are left out (the cuts are kept on the node as pubCut and
// test/facts.test.mjs checks that every cut is such a whole piece), plus the few edits listed in PUB_EDIT.
// The notes (참고) often hold a condition of the rule ("not for placed objects", "pets are excluded"): their
// sentences are kept, except the ones that are remarks about the extraction.

// Not listed, by reason:
//   farm   critter.spawn, critter.cap, critter.catch.machine (where and which critters appear), bait.boss (bosses)
//   base   craft-prerequisites (which bosses), merchant-spawn, boss-statue, boss-spawn, boss-summon, event-terminal
//          (bosses, spawning, reward chest), tick-rate (a note about the extraction itself)
//   item   item-cast (drops, boss scanning), item-consume-level (a note about the extraction), item-melody (drops),
//          item-boss-summon
//   damage R10 (its point is "no such timer was found"), U01–U05 (unverified)
//   tile   spawn-tile-on-death, spawn-tile-on-explosion (their field names are the spawn word), immune-zone-effects
//          (rests on a variable the extraction did not read), mineable-diggable (component names with the loot word)
export const OPEN_RULES = {
  farm: ['grow.water', 'grow.final', 'cattle.eat', 'cattle.meal', 'cattle.breed', 'cattle.evolve', 'critter.catch.net', 'fish.skill', 'fish.eat', 'flower.eat', 'pet.level', 'pet.damage', 'pet.xp', 'pet.follow',
    'minion.base', 'mount.speed', 'mount.ram', 'root.spread'],
  base: ['craft-time', 'automation-miner', 'automation-power', 'electricity-spread', 'portal-waypoint', 'room-detect'],
  item: ['item-use-slot', 'item-cooldown', 'item-mana', 'item-warmup', 'item-durability', 'item-durability-base', 'item-weapon-damage', 'item-melee-hitbox', 'item-range-shots', 'item-eat', 'item-cooking',
    'item-offhand', 'item-extra-inventory', 'item-tools', 'item-siphon'],
  damage: ['R01', 'R02', 'R03', 'R04', 'R05', 'R06', 'R07', 'R08', 'R09', 'R11', 'R12', 'R13', 'R14', 'R15', 'R16', 'R17', 'R18', 'R19', 'R20', 'R21', 'R22', 'R23', 'R24', 'R25', 'R26', 'R27', 'R28', 'R29'],
  tile: ['step-effects', 'mold-floor', 'surface-override', 'step-excluded', 'slippery-nonplayer', 'adjacent-water', 'tile-damage', 'immune-zone-mark', 'disable-immune-zone', 'conveyor', 'force-field', 'fire-spread',
    'crack-level', 'remove-tile-on-death', 'convert-to-tile', 'ensure-ground', 'must-stand-on', 'act-as-destructible', 'variation-on-damage', 'water-interaction', 'tile-effect', 'tile-type-table'],
};
// The only edits to an extraction text (by "<bundle key>:<rule id>"):
//   replace  a clause that names a boss, said without the name;
//   title    the title narrowed to what was verified;  scope  what the rule does not cover, said once.
export const PUB_EDIT = {
  'damage:R08': { replace: [['상대가 WallBoss 가 아닐 때', '일부 보스 제외']] },
  'damage:R01': { title: '플레이어가 맞을 때 피해가 처리되는 순서(플레이어 피격을 등록하는 함수)', scope: '몬스터의 모든 공격이 이 순서를 거치는지는 확인되지 않았다' },
};
// Rules where the word 상자 is the shape of a hit box, not a chest.
export const BOX_SHAPE = new Set(['item:item-melee-hitbox', 'farm:critter.catch.net']);

// A remark about the extraction, by its shape (not by word pieces: "근거리" is not "근거", "길을 못 찾고" is the
// game's behaviour): a source file, "not read / not verified / estimated", "checked in N cases", a pointer to
// another bundle, to the checks or to where the extraction put something.
export const RULE_MEMO = new RegExp([
  '[\\w./-]+\\.(?:cs|json|mjs)\\b', '\\bdump\\b', 'unverified',
  '읽지 않(?:았|음|은)', '미확인', '추정', '확인하지 (?:못|않)', '확인 못', '확인됨', '확인은', '까지 확인', '줄만 확인', '찾지 못했', '못 찾았', '못 찾음', '못 찾아 ',
  '이번 추출', '이 보고서', '(?:몬스터공격값|몬스터-행동|몬스터-특수공격|환경-타일|농사-생물|아이템-사용|설치물-기지|피해-계산|이|같은) 묶음', '검사 \\d', '\\d+건 (?:모두|일치)', '\\d+/\\d+로 확인',
  '\\[근거', '근거와 ', '코드상', '에 담음', '에 담았다', '호출문', '실측',
].join('|'));
// Chests, loot, drops, spawning. "spawn" as a word of a name (SpawnState, spawnChance, ToSpawn), not inside
// another word: the player's own Respawn is not spawning.
const CLOSED_WORD = /loot|드롭|스폰/i;
export const hasSpawnWord = (t) => String(t).split(/[^A-Za-z]+/).some((tok) => tok.split(/(?<=[a-z])(?=[A-Z])/).some((w) => /^spawn(?:s|ed|ing|er)?$/i.test(w)));
export function closedWord(t, boxShape = false) {
  if (CLOSED_WORD.test(t)) return CLOSED_WORD.exec(t)[0];
  if (hasSpawnWord(t)) return 'spawn';
  if (!boxShape && /상자/.test(t)) return '상자';
  return null;
}
// The ObjectID, Korean and English names of every monster (dump type Creature) and of anything named …Boss….
export function bannedNames(G) {
  // (a name in Latin letters is matched as a whole word: "Larva" is a monster, "LarvaHive" a tile set)
  const ascii = new Set(), other = new Set(), conds = [];
  const esc = (x) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  for (const [k, n] of Object.entries(G.nodes)) {
    if (k.startsWith('c:') && n.name) conds.push(n.name);
    if (!k.startsWith('o:') || !(n.type === 'Creature' || /Boss/.test(n.name || ''))) continue;
    for (const s of [n.name, n.ko, n.en]) if (s && s.length >= 2) (/^[\x20-\x7e]+$/.test(s) ? ascii : other).add(s);
  }
  // ConditionID names are effect names, not events: "ChanceOnCritToSpawnThunderBeam" is not about spawning
  conds.sort((a, b) => b.length - a.length);
  return { ascii: ascii.size ? new RegExp(`\\b(${[...ascii].map(esc).join('|')})\\b`) : null, other: [...other], conds: conds.length ? new RegExp(`\\b(${conds.map(esc).join('|')})\\b`, 'g') : null };
}
// Why a character must not read this text, or null.
export function ruleTextDirty(t, banned, boxShape = false) {
  if (RULE_MEMO.test(t)) return `memo: ${RULE_MEMO.exec(t)[0]}`;
  const w = closedWord(banned.conds ? t.replace(banned.conds, '') : t, boxShape);
  if (w) return `closed word: ${w}`;
  if (banned.ascii && banned.ascii.test(t)) return `name: ${banned.ascii.exec(t)[0]}`;
  const o = banned.other.find((s) => t.includes(s));
  return o ? `name: ${o}` : null;
}

// Whether a text can be read by the upper LLM (review 2026-11-10, P1), mechanically, on the whole character text
// (title and body): closed when Latin letters are 45% or more of all its characters, or when it holds 10 or more
// different code names (a Latin word written like code: camelCase, or with a dot or an underscore).
export const READABLE = { latinShare: 0.45, codeNames: 10 };
export function readability(t) {
  const latin = (t.match(/[A-Za-z]/g) || []).length;
  const names = new Set((t.match(/[A-Za-z_][A-Za-z0-9_.]*[A-Za-z0-9_]/g) || []).filter((w) => /[a-z][A-Z]|[._]/.test(w)));
  const share = t.length ? latin / t.length : 0;
  return { share, names: names.size, ok: share < READABLE.latinShare && names.size < READABLE.codeNames };
}

// The parts of a text that are remarks about the extraction: whole parentheses (innermost first), then whole
// sentences. Returns the text without them and the pieces cut, in the order they were cut.
const sentences = (t) => t.split(/(?<=[.。])\s+/);
export function cutMemos(text) {
  let t = String(text || '');
  const cut = [];
  for (let i = 0; i < 4; i++) t = t.replace(/\s*\([^()]*\)/g, (m) => { if (!RULE_MEMO.test(m)) return m; cut.push(m.trim()); return ''; });
  const kept = sentences(t).filter((s) => { if (!s.trim()) return false; if (!RULE_MEMO.test(s)) return true; cut.push(s.trim()); return false; });
  return { text: kept.join(' ').trim(), cut };
}

// The character text of one rule: { pub, cut } or { why } when it stays developer-only.
export function ruleForCharacter(key, id, title, body, notes, banned) {
  const edit = PUB_EDIT[`${key}:${id}`] || {};
  const b = cutMemos(body);
  let text = b.text;
  for (const [from, to] of edit.replace || []) { if (!text.includes(from)) return { why: `edit does not apply: ${from}` }; text = text.split(from).join(to); }
  // notes: a table written as JSON is data, not a condition of the rule
  const n = notes && !/^\s*[[{]/.test(notes) ? cutMemos(notes) : { text: '', cut: notes ? [String(notes).trim()] : [] };
  if (!text) return { why: 'nothing left of the text' };
  const pub = `${edit.title || title} — ${text}${n.text ? ` (조건·예외: ${n.text})` : ''}${edit.scope ? ` (범위: ${edit.scope})` : ''}`;
  const dirty = ruleTextDirty(`${title} ${text} ${n.text}`, banned, BOX_SHAPE.has(`${key}:${id}`));
  if (dirty) return { why: dirty };
  const r = readability(pub);
  if (!r.ok) return { why: `unreadable: Latin ${Math.round(r.share * 100)}%, code names ${r.names}` };
  return { pub, cut: [...b.cut, ...n.cut] };
}
