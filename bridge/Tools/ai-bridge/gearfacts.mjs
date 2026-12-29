// gearfacts.mjs — reads the mod's body.gear_facts side value (Core/AIReportGear.BridgeJson) under sidefacts.mjs.
// Missing or mismatched version returns known: false with a warning and never falls back to report text.

import { readSide, markSide } from './sidefacts.mjs';

export const GEAR_FACTS_V = 2;

const isObj = (x) => !!x && typeof x === 'object' && !Array.isArray(x);
const str = (x) => (typeof x === 'string' ? x : '');
const int = (x, def = 0) => (Number.isInteger(x) ? x : def);

const EMPTY = () => ({
  known: false,
  hand: { item: '', slot: -1, wear: 'none', broken: false, worn: false },
  worn: [],
  emptySlots: null,   // null: not read
  usablePicks: null,
  brokenSlots: new Set(),
  hasDamagedGear: null,
  alert: { has: false, trigger: '', items: [] },
  repairStation: { known: false, x: 0, y: 0, inBag: false, inBase: false },
  maintainOptions: { shown: false, count: 0 },
  maintenance: { hasPending: false, pendingKind: '', hasSalvage: false, hasRepair: false },
  shortages: null,
  firstRepair: { shown: false, field: '' },
  deep: null,
  calc: null,
});

export function readGearFacts(gearFacts) {
  const r = readSide({ gear_facts: gearFacts }, 'gear_facts', {
    v: GEAR_FACTS_V,
    unknown: 'gear values not known',
    parse: (x) => {
      if (!isObj(x.hand)) return { why: 'has no hand' };
      if (!Array.isArray(x.worn)) return { why: 'has no worn list' };
      if (!Number.isInteger(x.usable_picks)) return { why: 'has no usable_picks' };
      if (!Array.isArray(x.broken_bag_slots)) return { why: 'has no broken_bag_slots list' };
      if (x.has_damaged_gear !== null && typeof x.has_damaged_gear !== 'boolean') return { why: 'has invalid has_damaged_gear' };
      if (!isObj(x.alert)) return { why: 'has no alert' };
      if (!isObj(x.repair_station)) return { why: 'has no repair_station' };
      if (!isObj(x.maintain_options)) return { why: 'has no maintain_options' };
      if (!isObj(x.maintenance)) return { why: 'has no maintenance' };
      if (x.shortages !== null && (!isObj(x.shortages) || !Array.isArray(x.shortages.list))) return { why: 'has invalid shortages' };
      if (!isObj(x.first_repair)) return { why: 'has no first_repair' };
      const hand = {
        item: str(x.hand.item),
        slot: int(x.hand.slot, -1),
        wear: str(x.hand.wear) || 'none',
        broken: !!x.hand.broken,
        worn: !!x.hand.worn,
      };
      const worn = x.worn.filter((s) => typeof s === 'string' && s);
      const emptySlots = Array.isArray(x.empty_slots) ? x.empty_slots.filter((s) => typeof s === 'string' && s) : null;
      const brokenSlots = new Set(x.broken_bag_slots.filter((n) => Number.isInteger(n)));
      const alert = {
        has: !!x.alert.has,
        trigger: str(x.alert.trigger),
        items: Array.isArray(x.alert.items) ? x.alert.items.filter((s) => typeof s === 'string' && s) : [],
      };
      const repairStation = {
        known: !!x.repair_station.known,
        x: int(x.repair_station.x, 0),
        y: int(x.repair_station.y, 0),
        inBag: !!x.repair_station.in_bag,
        inBase: !!x.repair_station.in_base,
      };
      const maintainOptions = {
        shown: !!x.maintain_options.shown,
        count: int(x.maintain_options.count, 0),
      };
      const maintenance = {
        hasPending: !!x.maintenance.has_pending,
        pendingKind: str(x.maintenance.pending_kind),
        hasSalvage: !!x.maintenance.has_salvage,
        hasRepair: !!x.maintenance.has_repair,
      };
      const shortages = x.shortages ? {
        mode: str(x.shortages.mode),
        item: str(x.shortages.item),
        slot: int(x.shortages.slot, -1),
        list: x.shortages.list
          .filter((s) => isObj(s) && typeof s.item === 'string' && s.item)
          .map((s) => ({ item: s.item, need: int(s.need, 0), have: int(s.have, 0), lack: int(s.lack, 0), bag: int(s.bag, int(s.have, 0)) })),
      } : null;
      const firstRepair = {
        shown: !!x.first_repair.shown,
        field: str(x.first_repair.field),
      };
      const deep = isObj(x.deep) ? x.deep : null;   // for the member's deep thought only (strategy.mjs)
      const calc = isObj(x.calc) ? x.calc : null;   // for its gear calculator (gear-calc.mjs)
      return { value: { hand, worn, emptySlots, usablePicks: x.usable_picks, brokenSlots, hasDamagedGear: x.has_damaged_gear, alert, repairStation, maintainOptions, maintenance, shortages, firstRepair, deep, calc } };
    },
  });
  return markSide('gear_facts', r.known ? { known: true, ...r.value, warning: '' } : { ...EMPTY(), warning: r.warning }, { provided: gearFacts != null });
}
