// gear-sets.mjs — the member's gear sets between its deep thought and the mod: the lines and the list it is shown, and its answer's list as the mod takes it;
// and the line of the slots it wears nothing on.
// Keeps no state and checks no rule: the mod takes a list or says why not (Core/AIGearSetBook.cs).
const PARTS = ['head', 'chest', 'legs', 'necklace', 'ring1', 'ring2', 'offhand'], EMPTY = '비움';
const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);

// sets: gear_facts.deep.sets {lines, book, refused}, with `sent` (strategy.mjs unseenGear): the last list sent, when the mod has not taken it yet.
export function setLines(sets) {
  if (!sets) return [];
  return [
    ...(sets.lines.length ? ['세팅:', ...sets.lines.map((l) => `- ${l}`)] : ['세팅: 없음']),
    ...(sets.refused.length ? [`보낸 세팅 목록을 받아들이지 않음(지금 세팅은 그대로): ${sets.refused.join(' / ')}`] : []),
    ...(sets.sent !== undefined ? ['가장 최근에 보낸 세팅 목록은 몸이 아직 받지 않음. 위는 받기 전의 상태'] : []),
  ];
}

// The slots of a set with nothing on, a line ('': none, or not read). empty: gear_facts.empty_slots
const SLOTS = [['머리', 'head'], ['상의', 'chest'], ['하의', 'legs'], ['목걸이', 'necklace'], ['반지', 'ring1', 'ring2'], ['보조손', 'offhand']];
export function emptySlotLine(empty) {
  const words = SLOTS.flatMap(([word, ...slots]) => {
    const n = slots.filter((s) => empty?.includes(s)).length;
    return n ? [slots.length > 1 ? `${word} ${n}칸` : word] : [];
  });
  return words.length ? `빈 칸: ${words.join(', ')}` : '';
}

// A list with the names of its items (parts, weapon, when[].fight.foe) read by `name`, everything else in it as it is.
function renamed(list, name) {
  if (!Array.isArray(list)) return list;
  const when = (w) => (isObj(w?.fight) && 'foe' in w.fight ? { ...w, fight: { ...w.fight, foe: name(w.fight.foe) } } : w);
  return list.map((s) => (!isObj(s) ? s : {
    ...s,
    ...(isObj(s.parts) ? { parts: Object.fromEntries(Object.entries(s.parts).map(([part, item]) => [part, name(item)])) } : {}),
    ...('weapon' in s ? { weapon: name(s.weapon) } : {}),
    ...(Array.isArray(s.when) ? { when: s.when.map(when) } : {}),
  }));
}

// The list in the answer's own form, one set a line.
export function setsListing(sets, itemNames) {
  const text = (list) => { const l = renamed(list, itemNames.displayOf); return Array.isArray(l) ? `[${l.map((s) => JSON.stringify(s)).join(',\n ')}]` : JSON.stringify(l); };
  if (sets.sent !== undefined) return `[가장 최근에 보낸 세팅 목록 — 몸이 아직 받지 않음]\n${text(sets.sent)}`;
  const list = sets.book.sets.map(({ preset, hand, ...s }) => ({ ...s, parts: Object.fromEntries(PARTS.map((p) => [p, s.parts[p] || EMPTY])) }));
  return `[지금 세팅 목록 — gear_sets에 적는 꼴]\n${text(list)}`
    + (sets.book.sets.some((s) => s.hand) ? '\n"달라진 부위"는 현장이 바꾼 것이라 여기에 없다. 목록에서 그 부위의 품목이 바뀔 때까지 현장의 것을 둔다.' : '');
}

// The answer's gear_sets as the text the mod reads; a name that is not found goes as it was written.
export function setsForMod(list, itemNames) {
  return JSON.stringify({ sets: renamed(list, (x) => { const r = itemNames.resolveOne(x); return r.ok ? r.id : x; }) });
}
