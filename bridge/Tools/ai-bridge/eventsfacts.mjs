// eventsfacts.mjs — reads the mod's body.events_facts v2 side value (Core/AIReportEvents.BridgeJson; never in the prompt):
// chat-only structured entries matched by chat id (Seq) against report.timeline[kind="chat"] and report.recent.chat.
//   {v:2,
//    chat:[{id, from, from_real, host, is_me, to_me, text}]}
// Missing, mismatched version, malformed fields, or report chat id mismatch return known: false with a warning
// and never fall back to report text.

import { readSide, markSide, isSide, sideMeta } from './sidefacts.mjs';

export const EVENTS_FACTS_V = 2;

const isStr = (x) => typeof x === 'string';
const isInt = (x) => Number.isInteger(x);
const isBool = (x) => typeof x === 'boolean';
const isObj = (x) => !!x && typeof x === 'object' && !Array.isArray(x);

function reportChatIds(report) {
  if (report.timeline !== undefined && !Array.isArray(report.timeline)) {
    return { ok: false, why: 'timeline is not an array' };
  }
  if (report.recent !== undefined && report.recent !== null && !isObj(report.recent)) {
    return { ok: false, why: 'recent is not an object' };
  }
  if (report.recent?.chat !== undefined && !Array.isArray(report.recent.chat)) {
    return { ok: false, why: 'recent.chat is not an array' };
  }
  const ids = new Set();
  let count = 0;
  const take = (entry) => {
    if (!isObj(entry) || !isInt(entry.id) || entry.id < 0 || ids.has(entry.id)) return false;
    ids.add(entry.id);
    count++;
    return true;
  };
  if (Array.isArray(report.recent?.chat)) {
    for (const c of report.recent.chat) {
      if (!take(c)) return { ok: false, why: 'recent.chat has invalid or duplicate id' };
    }
  }
  if (Array.isArray(report.timeline)) {
    for (const ev of report.timeline) {
      if (isObj(ev) && ev.kind === 'chat') {
        if (!take(ev)) return { ok: false, why: 'timeline chat has invalid or duplicate id' };
      }
    }
  }
  return { ok: true, ids, count };
}

export function readEventsFacts(eventsFacts, report = null) {
  const r = readSide({ events_facts: eventsFacts }, 'events_facts', {
    v: EVENTS_FACTS_V,
    unknown: 'chat values not known',
    parse: (x) => {
      if (!Array.isArray(x.chat)) return { why: 'has no chat list' };
      const chat = [];
      const seenIds = new Set();
      for (const c of x.chat) {
        if (!isObj(c) || !isInt(c.id) || c.id < 0 || seenIds.has(c.id) || !isStr(c.from) || !isBool(c.from_real) || !isBool(c.host) || !isBool(c.is_me) || !isBool(c.to_me) || !isStr(c.text)) {
          return { why: 'has invalid chat entry' };
        }
        seenIds.add(c.id);
        chat.push({
          id: c.id,
          from: c.from,
          from_real: c.from_real,
          host: c.host,
          is_me: c.is_me,
          to_me: c.to_me,
          text: c.text,
        });
      }
      return { value: { chat } };
    },
  });
  const meta = { provided: eventsFacts != null };
  if (!r.known) return markSide('events_facts', { known: false, chat: [], warning: r.warning }, meta);
  if (report) {
    const rep = reportChatIds(report);
    if (!rep.ok) {
      return markSide('events_facts', {
        known: false,
        chat: [],
        warning: `body.events_facts ${rep.why}: chat values not known`,
      }, meta);
    }
    if (r.value.chat.length !== rep.count || r.value.chat.some((c) => !rep.ids.has(c.id))) {
      return markSide('events_facts', {
        known: false,
        chat: [],
        warning: `body.events_facts chat id mismatch (${r.value.chat.length} vs ${rep.count}): chat values not known`,
      }, meta);
    }
  }
  return markSide('events_facts', { known: true, ...r.value, warning: '' }, meta);
}

// Derives a post-cut validated events_facts reading by filtering chat entries to surviving chat ids in the final report.
export function sliceEventsFacts(ef, report) {
  if (!isSide('events_facts', ef)) return markSide('events_facts', { known: false, chat: [], warning: '' });
  if (!ef.known || !report) return ef;
  const rep = reportChatIds(report);
  if (!rep.ok) {
    return markSide('events_facts', {
      known: false,
      chat: [],
      warning: `body.events_facts ${rep.why}: chat values not known`,
    }, { ...sideMeta(ef) });
  }
  const chat = ef.chat.filter((c) => rep.ids.has(c.id));
  return markSide('events_facts', { known: true, chat, warning: '' }, { ...sideMeta(ef) });
}
