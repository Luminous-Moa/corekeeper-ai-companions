// goalfacts.mjs — reads the mod's body.goal_facts v6 side value (Core/AIReportGoal.BridgeJson; never in the prompt):
// the running goal (including slot), the last end (with where, outcome, in_timeline, move_blocked, and items),
// stopped plan metadata, all shown failure references, active plan current step, first recent ended entry,
// last decision values, plan steps, latest order id, and host orders.
//   {v:6,
//    now:{do,item,count,mode,slot}|null,
//    last:{do,item,mode,where,slot,outcome,in_timeline,answer_report,move_blocked,items}|null,
//    stopped:{at_do,at_item,answer_report,move_blocked,items}|null,
//    shown_fail_refs:[{id}],
//    plan_now:{do,item}|null,
//    recent_first:{do,item}|null,
//    last_decision:{report,head,why}|null,
//    plan:[{do,item,count,count_is,mode,slot,at:"next"|"held"|"left"}],
//    latest_order_id:int,
//    orders:[{id,state,text,is_cmd,ago_s,unix,goal:{do,item,count}|null,line?:string}]}
// Missing, mismatched version, or malformed fields return known: false with a warning and never fall back to report text.

import { readSide, markSide } from './sidefacts.mjs';

export const GOAL_FACTS_V = 6;

const isStr = (x) => typeof x === 'string';
const isInt = (x) => Number.isInteger(x);
const isNum = (x) => typeof x === 'number' && Number.isFinite(x);
const isBool = (x) => typeof x === 'boolean';
const isObj = (x) => !!x && typeof x === 'object' && !Array.isArray(x);
const isNonEmptyStrList = (x) => Array.isArray(x) && x.every((s) => typeof s === 'string' && s.length > 0);
const isNonNegIntList = (x) => Array.isArray(x) && x.every((n) => Number.isInteger(n) && n >= 0);
const VALID_PLAN_AT = new Set(['next', 'left', 'held']);

function parseFailRefs(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [], seen = new Set();
  for (const item of raw) {
    if (!isObj(item) || !Number.isSafeInteger(item.id) || item.id <= 0 || seen.has(item.id)) continue;
    seen.add(item.id);
    out.push({ id: item.id });
  }
  return out;
}

function readOptionalMaintFields(src, dst, allowRepairSlots) {
  if ('slots' in src && src.slots !== undefined) {
    if (!isNonNegIntList(src.slots)) return false;
    dst.slots = [...src.slots];
  }
  if ('all' in src && src.all !== undefined) {
    if (!isBool(src.all)) return false;
    dst.all = src.all;
  }
  if ('from' in src && src.from !== undefined) {
    if (!isStr(src.from) || src.from.length === 0) return false;
    dst.from = src.from;
  }
  if (allowRepairSlots && 'repair_slots' in src && src.repair_slots !== undefined) {
    if (!isNonNegIntList(src.repair_slots)) return false;
    dst.repair_slots = [...src.repair_slots];
  }
  return true;
}

export function readGoalFacts(goalFacts) {
  const r = readSide({ goal_facts: goalFacts }, 'goal_facts', {
    v: GOAL_FACTS_V,
    unknown: 'goal values not known',
    parse: (x) => {
      if (!('now' in x) || (x.now !== null && (!isObj(x.now) || !isStr(x.now.do) || !isStr(x.now.item) || !isInt(x.now.count) || !isStr(x.now.mode) || !isInt(x.now.slot)))) {
        return { why: 'has no now' };
      }
      if (!('last' in x) || (x.last !== null && (!isObj(x.last) || !isStr(x.last.do) || !isStr(x.last.item) || !isStr(x.last.mode) || !isStr(x.last.where) || !isInt(x.last.slot) || !isStr(x.last.outcome) || !isBool(x.last.in_timeline) || !isInt(x.last.answer_report) || !isBool(x.last.move_blocked) || !isNonEmptyStrList(x.last.items)))) {
        return { why: 'has no last' };
      }
      if (!('stopped' in x) || (x.stopped !== null && (!isObj(x.stopped) || !isStr(x.stopped.at_do) || !isStr(x.stopped.at_item) || !isInt(x.stopped.answer_report) || !isBool(x.stopped.move_blocked) || !isNonEmptyStrList(x.stopped.items)))) {
        return { why: 'has invalid stopped' };
      }
      if (!Array.isArray(x.shown_fail_refs) || !x.shown_fail_refs.every((item) => isObj(item) && Number.isSafeInteger(item.id) && item.id > 0)) {
        return { why: 'has invalid shown_fail_refs' };
      }
      if (!('plan_now' in x) || (x.plan_now !== null && (!isObj(x.plan_now) || !isStr(x.plan_now.do) || !isStr(x.plan_now.item) || ('second' in x.plan_now && x.plan_now.second !== undefined && !isStr(x.plan_now.second))))) {
        return { why: 'has invalid plan_now' };
      }
      if (!('recent_first' in x) || (x.recent_first !== null && (!isObj(x.recent_first) || !isStr(x.recent_first.do) || !isStr(x.recent_first.item)))) {
        return { why: 'has invalid recent_first' };
      }
      if (!('last_decision' in x) || (x.last_decision !== null && (!isObj(x.last_decision) || !isInt(x.last_decision.report) || !isStr(x.last_decision.head) || !isStr(x.last_decision.why)))) {
        return { why: 'has invalid last_decision' };
      }
      if (!Array.isArray(x.plan)) return { why: 'has no plan list' };
      if (!('latest_order_id' in x) || !isInt(x.latest_order_id)) return { why: 'has invalid latest_order_id' };
      if (!Array.isArray(x.orders)) return { why: 'has no orders list' };

      const now = x.now
        ? { do: x.now.do, item: x.now.item, count: x.now.count, mode: x.now.mode, slot: x.now.slot, second: '' }
        : null;
      if (now && 'second' in x.now && x.now.second !== undefined) {
        if (!isStr(x.now.second)) return { why: 'has no now' };
        now.second = x.now.second;
      }
      if (now && !readOptionalMaintFields(x.now, now, true)) return { why: 'has no now' };
      const lastFailRefs = x.last ? parseFailRefs(x.last.fail_refs) : [];
      const last = x.last
        ? {
            do: x.last.do,
            item: x.last.item,
            mode: x.last.mode,
            where: x.last.where,
            slot: x.last.slot,
            outcome: x.last.outcome,
            in_timeline: x.last.in_timeline,
            answer_report: x.last.answer_report,
            move_blocked: x.last.move_blocked,
            items: [...x.last.items],
            ...(lastFailRefs.length ? { fail_refs: lastFailRefs } : {}),
          }
        : null;
      if (last && !readOptionalMaintFields(x.last, last, false)) return { why: 'has no last' };
      const stopFailRefs = x.stopped ? parseFailRefs(x.stopped.fail_refs) : [];
      const stopped = x.stopped
        ? {
            at_do: x.stopped.at_do,
            at_item: x.stopped.at_item,
            answer_report: x.stopped.answer_report,
            move_blocked: x.stopped.move_blocked,
            items: [...x.stopped.items],
            ...(stopFailRefs.length ? { fail_refs: stopFailRefs } : {}),
          }
        : null;
      const shown_fail_refs = parseFailRefs(x.shown_fail_refs);
      const plan_now = x.plan_now
        ? { do: x.plan_now.do, item: x.plan_now.item, second: x.plan_now.second ?? '' }
        : null;
      const recent_first = x.recent_first
        ? { do: x.recent_first.do, item: x.recent_first.item }
        : null;
      const last_decision = x.last_decision
        ? {
            report: x.last_decision.report,
            head: x.last_decision.head,
            why: x.last_decision.why,
          }
        : null;

      const plan = [];
      for (const s of x.plan) {
        if (!isObj(s) || !isStr(s.do) || !isStr(s.item) || !isInt(s.count) || !isStr(s.count_is) || !isStr(s.mode) || !isInt(s.slot) || !isStr(s.at) || !VALID_PLAN_AT.has(s.at)) {
          return { why: 'has invalid plan step' };
        }
        const entry = {
          do: s.do,
          item: s.item,
          count: s.count,
          count_is: s.count_is,
          mode: s.mode,
          slot: s.slot,
          at: s.at,
          second: '',
        };
        if ('second' in s && s.second !== undefined) {
          if (!isStr(s.second)) return { why: 'has invalid plan step' };
          entry.second = s.second;
        }
        if (!readOptionalMaintFields(s, entry, false)) return { why: 'has invalid plan step' };
        plan.push(entry);
      }

      const orders = new Map();
      for (const o of x.orders) {
        if (!isObj(o) || !isInt(o.id) || !isStr(o.state) || !isStr(o.text) || !isBool(o.is_cmd) || !isNum(o.ago_s) || !isNum(o.unix) || !('goal' in o)) {
          return { why: 'has invalid order entry' };
        }
        if ('line' in o && o.line !== undefined && !isStr(o.line)) {
          return { why: 'has invalid order entry' };
        }
        let goal = null;
        if (o.goal !== null) {
          if (!isObj(o.goal) || !isStr(o.goal.do) || !isStr(o.goal.item) || !isInt(o.goal.count)) {
            return { why: 'has invalid order entry' };
          }
          goal = { do: o.goal.do, item: o.goal.item, count: o.goal.count };
        }
        orders.set(o.id, {
          id: o.id,
          state: o.state,
          text: o.text,
          is_cmd: o.is_cmd,
          ago_s: o.ago_s,
          unix: o.unix,
          goal,
          line: typeof o.line === 'string' ? o.line : '',
        });
      }

      let retreat_deep = null;
      if ('retreat_deep' in x && x.retreat_deep !== undefined && x.retreat_deep !== null) {
        const rd = x.retreat_deep;
        if (!isObj(rd)
          || !Number.isSafeInteger(rd.applied) || rd.applied < 0
          || !Number.isSafeInteger(rd.zero_cleared_at) || rd.zero_cleared_at < 0
          || ('cleared_keys' in rd && rd.cleared_keys !== undefined && !isNonEmptyStrList(rd.cleared_keys))) {
          return { why: 'has invalid retreat_deep' };
        }
        retreat_deep = {
          applied: rd.applied,
          zero_cleared_at: rd.zero_cleared_at,
          ...(Array.isArray(rd.cleared_keys) ? { cleared_keys: [...rd.cleared_keys] } : {}),
        };
      }

      return { value: { now, last, stopped, shown_fail_refs, plan_now, recent_first, last_decision, plan, latest_order_id: x.latest_order_id, orders, retreat_deep } };
    },
  });
  return markSide('goal_facts', r.known
    ? { known: true, ...r.value, warning: '' }
    : {
        known: false,
        now: null,
        last: null,
        stopped: null,
        shown_fail_refs: [],
        plan_now: null,
        recent_first: null,
        last_decision: null,
        plan: [],
        latest_order_id: 0,
        orders: new Map(),
        retreat_deep: null,
        warning: r.warning,
      }, { provided: goalFacts != null });
}
