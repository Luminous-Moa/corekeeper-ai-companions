// sidefacts.mjs — one rule for reading a side value: a value the mod sends beside the report in the POST body (body.stock,
// …), never in the prompt. The value carries its version (v); the bridge reads only the version it knows. A body without the
// value, with another version, or with a value its parse cannot use: the value is not known ('unknown') and the reader gets a
// warning (the selection log's). The report's text is never read instead.
//
//   readSide(body, key, { v, parse, unknown })
//     body     the POST body (or any object holding the value under key)
//     key      the value's field in the body ('stock')
//     v        the version this bridge reads
//     parse    (value) -> { value } (known) or { why } (not usable: why is said in the warning)
//     unknown  what the warning says is not known ('chest counts not known')
//   -> { known: true, value, warning: '' } or { known: false, value: null, warning }

export const UNKNOWN = 'unknown';

const SIDE_MARK = Symbol('sidefacts.validated');
const SIDE_META = Symbol('sidefacts.meta');
const BUNDLE_MARK = Symbol('sidefacts.bundle');

export function readSide(body, key, { v, parse = (x) => ({ value: x }), unknown = 'not known' } = {}) {
  const x = body && typeof body === 'object' ? body[key] : undefined;
  const none = (why) => ({ known: false, state: UNKNOWN, value: null, warning: `body.${key} ${why}: ${unknown}` });
  if (!x || typeof x !== 'object') return none('missing');
  if (x.v !== v) return none(`v ${x.v} (reads v ${v})`);
  const r = parse(x) || {};
  if (r.why) return none(r.why);
  return { known: true, state: 'known', value: r.value, warning: '' };
}

// Tags a validated reader output with an unforgeable symbol so internal consumers never guess from wire `.known`.
export function markSide(kind, value, meta = null) {
  Object.defineProperty(value, SIDE_MARK, { value: kind, enumerable: false });
  if (meta) Object.defineProperty(value, SIDE_META, { value: meta, enumerable: false });
  return value;
}

export function isSide(kind, value) {
  return !!value && typeof value === 'object' && value[SIDE_MARK] === kind;
}

export function sideMeta(value) {
  return value && typeof value === 'object' ? value[SIDE_META] || null : null;
}

// Tags a per-call validated side-fact bundle created at a call boundary (never trusted from raw wire input).
export function makeSideBundle(parts) {
  const bundle = {
    stock: parts.stock,
    goal: parts.goal,
    events: parts.events,
    gear: parts.gear,
    vitals: parts.vitals,
    world: parts.world,
    obs: parts.obs,
  };
  Object.defineProperty(bundle, BUNDLE_MARK, { value: true, enumerable: false });
  return bundle;
}

export function isSideBundle(value) {
  return !!value && typeof value === 'object' && value[BUNDLE_MARK] === true;
}
