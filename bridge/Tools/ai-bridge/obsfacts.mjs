// obsfacts.mjs — reads the mod's body.obs_facts v1 side value (Core/AIReportObs.BridgeJson) under sidefacts.mjs.
// Carries item IDs omitted from craft_needed due to confirmed plan.short overlap so knowledge opening uses structured values only.
// far_explore (optional) is read by explore-dir.mjs; a wrong one is left out with a warning and the other values stay.
import { readSide, markSide } from './sidefacts.mjs';
import { readFar } from './explore-dir.mjs';

export const OBS_FACTS_V = 1;

function parseObsV1(raw) {
  if (!Array.isArray(raw.suppressed_craft_items)) return { why: 'invalid suppressed_craft_items' };
  const suppressedCraftItems = [];
  for (const item of raw.suppressed_craft_items) {
    if (typeof item !== 'string') return { why: 'invalid suppressed_craft_items entry' };
    if (item) suppressedCraftItems.push(item);
  }
  const far = raw.far_explore == null ? {} : readFar(raw.far_explore);
  return { value: { suppressedCraftItems, farExplore: far.value ?? null, warning: far.why ? `body.obs_facts far_explore ${far.why}: 먼 탐험 사실을 알 수 없음` : '' } };
}

export function readObsFacts(raw) {
  const r = readSide({ obs_facts: raw }, 'obs_facts', {
    v: OBS_FACTS_V,
    parse: parseObsV1,
    unknown: '관측 생략 제작 부족 품목을 알 수 없음',
  });
  if (!r.known) {
    return markSide('obs_facts', { known: false, suppressedCraftItems: [], farExplore: null, warning: r.warning }, { provided: raw != null });
  }
  return markSide('obs_facts', { known: true, ...r.value }, { provided: raw != null });
}
