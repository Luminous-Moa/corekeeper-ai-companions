// farm-judge.mjs — multi-turn deep farm planner for POST /v1/judge (kind: "farm_plan" + farm_snapshot).
// Uses upperStrategyEntry / cfg.farmPlan model (default effort medium, 240 s absolute deadline),
// 2 tools only (game via memquery.qGame + cooking buff search, cook_sim via farm-cook 3-item formula),
// Korean prompt/tool boundary, and reverse-maps final seed/ground names back to English ObjectID/Tileset.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { EFFORTS, WAYS, cliName, modelWarning, upperStrategyEntry, upperStrategyEntryProblem } from './llm/table.mjs';
import { STOP_AFTER, createRepeatGuard, usageSum } from './recall-loop.mjs';
import { qGame } from './memquery.mjs';
import { readState as readLastingState, DEFAULT_DIRECTION } from './lasting.mjs';
import { createItemNames, groundKo as defaultGroundKo, groundId as defaultGroundId } from './item-names.mjs';
import { cliErr, errAuth, errLogin, errSpawn } from './protocol.mjs';
import {
  buildOpenWorldView,
  classifyChestItems,
  findCookIngredientsByBuff,
  groupChestCooked,
  seedFactOf,
  seedForCropId,
  simulateCook,
} from './farm-cook.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const DEFAULT_FARM_TIMEOUT_SEC = 240;
export const MAX_FARM_TIMEOUT_SEC = 240;
export const DEFAULT_WRAP_RESERVE_MS = 35_000;
const MIN_TURN_TIMEOUT_MS = 5_000;
const COOK_SIM_MAX_PAIRS = 20;

let cachedFarmBrief = null;
export function loadFarmBrief() {
  if (cachedFarmBrief === null) {
    const f = path.join(HERE, 'farm-brief.md');
    cachedFarmBrief = fs.existsSync(f) ? fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').trim() : '';
  }
  return cachedFarmBrief;
}

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');

// Resolves { way, model, effort, timeoutSec } for deep farm_plan: cfg.farmPlan overrides upperStrategyEntry + medium.
export function resolveFarmPlanEntry(member, cfg = {}, table = null) {
  const fp = isObj(cfg?.farmPlan) ? cfg.farmPlan : {};
  const base = upperStrategyEntry(member, cfg, table);
  const fpWay = str(fp.way);
  const way = fpWay || base.way;
  let model = str(fp.model);
  if (!model) {
    if (fpWay) {
      const baseUpper = isObj(cfg?.upperStrategy) ? cfg.upperStrategy : {};
      const { model: _m, byMember: _bm, ...restUpper } = baseUpper;
      model = upperStrategyEntry(member, { ...cfg, upperStrategy: { ...restUpper, way } }, table).model;
    } else {
      model = base.model;
    }
  }
  const effort = str(fp.effort) || 'medium';
  const rawTimeout = Number(fp.timeoutSec);
  const timeoutSec = rawTimeout > 0
    ? Math.min(MAX_FARM_TIMEOUT_SEC, Math.max(10, rawTimeout))
    : DEFAULT_FARM_TIMEOUT_SEC;
  return { way, model, effort, timeoutSec };
}

// Validates optional cfg.farmPlan at bridge startup; throws a single-line error on invalid config.
export function checkFarmPlanConfig(cfg, table) {
  const fp = cfg?.farmPlan;
  if (fp === undefined || fp === null) return;
  if (!isObj(fp)) throw new Error('설정 farmPlan: 객체가 아님');
  const allowedKeys = ['way', 'model', 'effort', 'timeoutSec'];
  const extra = Object.keys(fp).filter((k) => !allowedKeys.includes(k));
  if (extra.length) throw new Error(`설정 farmPlan: 모르는 칸 ${extra.join(', ')} (${allowedKeys.join(', ')})`);
  if (fp.timeoutSec !== undefined && (!Number.isInteger(fp.timeoutSec) || fp.timeoutSec < 10)) {
    throw new Error(`설정 farmPlan.timeoutSec: 10 이상의 정수여야 함 (${JSON.stringify(fp.timeoutSec)})`);
  }
  if (fp.way !== undefined && !WAYS.includes(fp.way)) {
    throw new Error(`설정 farmPlan.way: 모르는 방식 ${JSON.stringify(fp.way)} (${WAYS.join(', ')})`);
  }
  const members = Object.keys(table?.characters || { claude: 1 });
  for (const id of members) {
    const entry = resolveFarmPlanEntry(id, cfg, table);
    const prob = upperStrategyEntryProblem(entry);
    if (prob) throw new Error(`설정 farmPlan(${id}).${prob}`);
    const warn = modelWarning(entry);
    if (warn) throw new Error(`설정 farmPlan(${id}).model: ${warn}`);
    if (fp.effort && !(EFFORTS[entry.way] || []).includes(fp.effort)) {
      throw new Error(`설정 farmPlan.effort: ${entry.way}에 없는 강도 ${JSON.stringify(fp.effort)}`);
    }
  }
}

async function checkSelectedWayPreflight(entry, { llm = null, preflight = null } = {}) {
  const cli = cliName(entry.way);
  const prob = upperStrategyEntryProblem(entry);
  if (prob) return { ok: false, err: errSpawn(cli, { detail: `farm_plan 설정 오류: ${prob}` }) };
  if (!llm || typeof llm.wayStatus !== 'function') return { ok: true };
  let ws = llm.wayStatus(entry.way);
  if (!ws?.ready && preflight && typeof preflight.recheckWay === 'function' && ws?.error !== 'spawn') {
    ws = (await preflight.recheckWay(entry.way, ws?.error)) || llm.wayStatus(entry.way);
  }
  if (!ws?.ready) {
    const info = { detail: ws?.detail || 'not ready', authNote: ws?.detail || '' };
    if (ws?.error === 'login') return { ok: false, err: errLogin(info) };
    if (ws?.error === 'auth') return { ok: false, err: errAuth(cli, info) };
    return { ok: false, err: errSpawn(cli, info) };
  }
  return { ok: true };
}

// Localizes ground tileset names in AIFarmBeds.MapText legend and outside-zone summary lines.
export function localizeBedMapText(mapText, groundKoFn = defaultGroundKo) {
  if (typeof mapText !== 'string' || !mapText) return '';
  return mapText.split('\n').map((line) => {
    if (line.startsWith('범례: ')) {
      const rest = line.slice('범례: '.length);
      const parts = rest.split(' · ').map((seg) => seg.replace(/^([a-z?]) ([A-Za-z][A-Za-z0-9_]*)(\(괭이 불가\))?$/, (_, ch, ts, suffix = '') => `${ch} ${groundKoFn(ts)}${suffix}`));
      return '범례: ' + parts.join(' · ');
    }
    if (line.startsWith('지도 밖 밭 구역: ')) {
      const rest = line.slice('지도 밖 밭 구역: '.length);
      const parts = rest.split(' · ').map((seg) => seg.replace(/^([A-Za-z][A-Za-z0-9_]*) (\d+칸)$/, (_, ts, cnt) => `${groundKoFn(ts)} ${cnt}`));
      return '지도 밖 밭 구역: ' + parts.join(' · ');
    }
    return line;
  }).join('\n');
}

// Replaces English seed/item IDs and known ground names in retry_note with Korean display names.
export function localizeRetryNote(retryNote, itemNames) {
  const s = str(retryNote);
  if (!s) return '';
  let out = itemNames?.enabled ? itemNames.translateText(s, { protectQuotes: false }) : s;
  const gKo = itemNames?.groundKo || defaultGroundKo;
  out = out.replace(/\b([A-Z][A-Za-z0-9_]+)\b/g, (tok) => {
    const ko = gKo(tok);
    return ko !== tok ? ko : tok;
  });
  return out;
}

function localizeExpandWhy(why, itemNames) {
  const s = str(why);
  if (!s) return '';
  if (s === 'dig_off') return '기지 땅 파기 설정 꺼짐';
  return localizeRetryNote(s, itemNames);
}

const fmtItemsList = (arr, limit = Infinity) => {
  if (!Array.isArray(arr) || !arr.length) return '없음';
  const shown = (Number.isFinite(limit) ? arr.slice(0, limit) : arr).map((x) => `${x.ko} ×${x.count}`).join(', ');
  return Number.isFinite(limit) && arr.length > limit ? `${shown} 외 ${arr.length - limit}종` : shown;
};

// Builds the initial Korean prompt from farm_snapshot, retry_note, lasting.json, and openWorldView.
export function buildFarmFirstTurn({ snap, retryNote = '', world = '', game = null, itemNames = null, aiPlayers = '', openView = null } = {}) {
  const names = itemNames || createItemNames(game);
  const disp = (id) => (id ? names.displayOf(id) : '');
  const gKo = (ts) => (names.groundKo ? names.groundKo(ts) : defaultGroundKo(ts));
  const lines = [];

  lines.push('[계기·요청]');
  const triggerText = localizeRetryNote(str(snap?.trigger), names) || '밭 계획';
  lines.push(`계기: ${triggerText} · 멤버 ${Number(snap?.member_count) || (Array.isArray(snap?.members) ? snap.members.length : 1)}명`);
  const deepReqs = Array.isArray(snap?.deep_requests) ? snap.deep_requests.filter((r) => isObj(r) && str(r.why)) : [];
  if (deepReqs.length) {
    lines.push('심층 요청 사유:');
    for (const r of deepReqs) lines.push(`- ${str(r.member) || '동료'}: ${str(r.why)}`);
  }

  lines.push('');
  lines.push('[호스트 선호 (최우선)]');
  const prefs = Array.isArray(snap?.prefs) ? snap.prefs.map((p) => str(p)).filter(Boolean) : [];
  lines.push(prefs.length ? prefs.map((p) => `- ${p}`).join('\n') : '- 없음');

  const lastingState = aiPlayers && world ? readLastingState(aiPlayers, world).state : null;
  if (isObj(lastingState)) {
    const dirText = str(lastingState.direction?.text) || DEFAULT_DIRECTION;
    const roleLines = [];
    if (isObj(lastingState.members)) {
      for (const [mid, mobj] of Object.entries(lastingState.members)) {
        const list = Array.isArray(mobj?.standing) ? mobj.standing.map((x) => str(x?.text)).filter(Boolean) : [];
        if (list.length) roleLines.push(`- ${mid}: ${list.join(' / ')}`);
      }
    }
    lines.push('');
    lines.push('[팀 공동 방향·역할]');
    lines.push(`- 공동 방향: ${dirText}`);
    for (const rl of roleLines) lines.push(rl);
  }

  lines.push('');
  lines.push('[밭 구역·확장 상태]');
  const roomTxt = snap?.farm_room === -2 ? '모름' : Number(snap?.farm_room) < 0 ? '아직 없음' : `${snap.farm_room}칸`;
  const regionList = Array.isArray(snap?.region_grounds) && snap.region_grounds.length
    ? snap.region_grounds.map(gKo).join(', ')
    : '없음';
  lines.push(`- 현재 밭 구역 자리: ${roomTxt} · 땅 파기: ${snap?.dig_on ? '켬' : '끔'} · 바닥 교체: ${snap?.ground_on ? `켬(최대 ${snap?.max_fixes ?? 40}칸)` : '끔'}`);
  lines.push(`- 밭 주변 바닥: ${regionList}`);
  const expStatus = str(snap?.expand_status) || 'none';
  const expWhy = localizeExpandWhy(snap?.expand_why, names);
  lines.push(`- 확장 상태: ${expStatus}${expWhy ? ` (${expWhy})` : ''}`);

  if (isObj(snap?.prev_plan)) {
    const pp = snap.prev_plan;
    lines.push('');
    lines.push('[이전 밭 계획]');
    const prevCrops = Array.isArray(pp.crops) ? pp.crops.map((c) => `${disp(c.seed)} ${c.tiles}칸`).join(', ') : '';
    lines.push(`- 작물: ${prevCrops || '없음'}`);
    if (Array.isArray(pp.keep_seeds) && pp.keep_seeds.length) {
      lines.push(`- 보관 씨앗: ${pp.keep_seeds.map(disp).join(', ')}`);
    }
    if (Array.isArray(pp.beds) && pp.beds.length) {
      for (const b of pp.beds) {
        const rects = Array.isArray(b.rects) ? b.rects.map((r) => `[${r.join(',')}]`).join(', ') : '';
        const doneTxt = typeof b.done === 'number' && Number.isFinite(b.done) ? ` · 완료 ${b.done}칸` : '';
        lines.push(`- 이전 배치: ${disp(b.seed)} · ${b.ground ? gKo(b.ground) : '(바닥 안 바꿈)'} · ${rects}${doneTxt}`);
      }
    }
    if (isObj(pp.expand)) {
      const pg = Array.isArray(pp.expand.prefer_grounds) ? pp.expand.prefer_grounds.map(gKo).join(', ') : '';
      lines.push(`- 이전 확장 요청: 목표 ${pp.expand.need_tiles}칸${pg ? `, 선호 바닥 [${pg}]` : ''}${pp.expand.why ? `, 이유: ${pp.expand.why}` : ''}`);
    }
    if (str(pp.why)) lines.push(`- 이전 이유: ${str(pp.why)}`);
  }

  const prevWarnings = Array.isArray(snap?.prev_warnings) ? snap.prev_warnings.map((w) => str(w)).filter(Boolean) : [];
  if (prevWarnings.length) {
    lines.push('');
    lines.push('[이전 채택 경고]');
    for (const w of prevWarnings) lines.push(`- ${localizeRetryNote(w, names)}`);
  }

  lines.push('');
  lines.push('[보유 씨앗 (모든 씨앗 성장 시간 600초)]');
  const seeds = Array.isArray(snap?.seeds) ? snap.seeds : [];
  if (!seeds.length) {
    lines.push('- 보유 씨앗 없음');
  } else {
    for (const s of seeds) {
      if (!isObj(s) || !str(s.seed)) continue;
      const sf = game ? seedFactOf(game, s.seed, openView) : null;
      const seedLabel = sf?.seedKo || disp(s.seed);
      const cropLabel = sf?.cropKo || (s.crop ? disp(s.crop) : '?');
      const groundsArr = Array.isArray(s.grounds) && s.grounds.length ? s.grounds : (sf?.grounds || []);
      const groundLabel = groundsArr.length ? groundsArr.map(gKo).join('·') : '모름';
      const parts = [
        `${seedLabel} (가방 ${s.bag ?? 0}, 상자 ${s.chest ?? 0}, 심김 ${s.planted ?? 0}) → ${cropLabel}`,
        `허용 흙: ${groundLabel}`,
      ];
      if (sf?.soloCookTexts?.length) parts.push(`단독 요리: ${sf.soloCookTexts.join(', ')}`);
      if (sf?.craftUses?.length) parts.push(`열린 제작 용도: ${sf.craftUses.join(', ')}`);
      if (sf?.rootSpreads || s.root_spreads) parts.push('[큰 뿌리 번식]');
      lines.push(`- ${parts.join(' | ')}`);
    }
  }

  lines.push('');
  lines.push('[기지 창고 재고]');
  const classified = game ? classifyChestItems(game, snap?.chest_items, openView) : { crops: [], goldenCrops: [], potions: [], craftedConsumables: [], nonCropCookIngredients: [] };
  const cookedGrouped = game ? groupChestCooked(game, snap?.cooked, openView) : { groups: [], totalCount: 0, lines: [] };
  const unloaded = Number(snap?.unloaded_chests) || 0;
  lines.push(`- 수확물: ${fmtItemsList(classified.crops)}`);
  if (classified.goldenCrops.length) lines.push(`- 금색 작물: ${fmtItemsList(classified.goldenCrops)}`);
  if (cookedGrouped.lines.length) {
    lines.push(`- 완성 요리 (총 ${cookedGrouped.totalCount}개${unloaded > 0 ? `, 미로드 상자 ${unloaded}개 제외` : ''}):`);
    for (const cl of cookedGrouped.lines) lines.push(`  · ${cl}`);
  } else {
    lines.push(`- 완성 요리: 없음${unloaded > 0 ? ` (미로드 상자 ${unloaded}개 제외)` : ''}`);
  }
  lines.push(`- 물약: ${fmtItemsList(classified.potions)}`);
  lines.push(`- 폭탄·열린 연금술/제작 소모품: ${fmtItemsList(classified.craftedConsumables)}`);
  lines.push(`- 비작물 요리 재료: ${fmtItemsList(classified.nonCropCookIngredients)}`);

  if (isObj(snap?.blocks) && Object.keys(snap.blocks).length) {
    const blkParts = [];
    for (const [ts, b] of Object.entries(snap.blocks)) {
      if (!isObj(b)) continue;
      const usable = (Number(b.chest) || 0) + (Number(b.bag) || 0);
      const host = Number(b.host) || 0;
      const detail = [];
      if (Number(b.chest) > 0) detail.push(`상자 ${b.chest}`);
      if (Number(b.bag) > 0) detail.push(`멤버 가방 ${b.bag}`);
      if (host > 0) detail.push(`호스트 가방 ${host}는 못 씀`);
      blkParts.push(`${gKo(ts)} ${usable}개${detail.length ? `(${detail.join(', ')})` : ''}`);
    }
    if (blkParts.length) lines.push(`- 바닥 교체 블록: ${blkParts.join(' · ')}`);
  }

  lines.push('');
  lines.push('[본 기지 제작대]');
  const stations = Array.isArray(snap?.stations) && snap.stations.length
    ? [...new Set(snap.stations.map(disp))]
    : [];
  lines.push(stations.length ? stations.join(', ') : '없음');

  if (str(snap?.bed_map_text)) {
    lines.push('');
    lines.push('[밭 구역 지도]');
    lines.push(localizeBedMapText(snap.bed_map_text, gKo));
  }

  const localizedRetry = localizeRetryNote(retryNote, names);
  if (localizedRetry) {
    lines.push('');
    lines.push('[재질의 / 1회 확인 안내]');
    lines.push(localizedRetry);
  }

  return lines.join('\n');
}

function resolveIngredientInput(raw, game, itemNames) {
  const s = str(raw);
  if (!s) return null;
  if (itemNames?.enabled) {
    const r = itemNames.resolveOne(s);
    if (r?.ok && r.id) return r.id;
  }
  return s;
}

// Dispatches a single tool call (`game` or `cook_sim`). No `check_plan` tool exists.
export function runFarmToolCall(callObj, { game = null, openView = null, itemNames = null } = {}) {
  if (!isObj(callObj)) return { ok: false, text: '도구 호출이 객체가 아님' };
  const tool = str(callObj.tool || callObj.name).toLowerCase();
  const names = itemNames || createItemNames(game);

  if (tool === 'game') {
    if (!game) return { ok: false, text: '게임 데이터가 없어 game 도구를 쓸 수 없음' };
    const op = str(callObj.op).toLowerCase();
    const rawTarget = str(callObj.target ?? callObj.query ?? callObj.name);
    const normQ = names.enabled ? names.normalizeRecall([{ q: 'game', op, target: rawTarget }])[0] : { q: 'game', op, target: rawTarget };
    const ctx = { game, view: openView };
    const res = qGame(ctx, { op, target: normQ?.target ?? rawTarget }, { extraFind: findCookIngredientsByBuff });
    const text = names.enabled ? names.translateText(res.text || '', { protectQuotes: false }) : (res.text || '');
    return { ok: !res.err, tool: 'game', op, target: rawTarget, hits: res.hits || 0, text };
  }

  if (tool === 'cook_sim') {
    if (!game) return { ok: false, text: '게임 데이터가 없어 cook_sim 도구를 쓸 수 없음' };
    const pairs = Array.isArray(callObj.pairs) ? callObj.pairs : [];
    if (!pairs.length) return { ok: false, tool: 'cook_sim', text: 'cook_sim에는 pairs: [["재료1", "재료2"]]가 필요함' };
    const shown = pairs.slice(0, COOK_SIM_MAX_PAIRS);
    const omitted = pairs.length - shown.length;
    const outLines = [];
    for (const p of shown) {
      if (!Array.isArray(p) || p.length < 2) {
        outLines.push(`- 잘못된 조합 항목: ${JSON.stringify(p)}`);
        continue;
      }
      const aId = resolveIngredientInput(p[0], game, names);
      const bId = resolveIngredientInput(p[1], game, names);
      const rarity = p[2] ?? callObj.rarity ?? null;
      const sim = simulateCook(game, aId, bId, { view: openView, rarity });
      const aLabel = aId ? names.displayOf(aId) : p[0];
      const bLabel = bId ? names.displayOf(bId) : p[1];
      outLines.push(sim.ok ? `- ${sim.summary}` : `- ${aLabel} + ${bLabel}: ${sim.detail}`);
    }
    if (omitted > 0) outLines.push(`- 외 ${omitted}쌍 생략 (한 번에 최대 ${COOK_SIM_MAX_PAIRS}쌍까지 계산)`);
    return { ok: true, tool: 'cook_sim', count: shown.length, text: outLines.join('\n') };
  }

  return { ok: false, tool, text: `알 수 없는 도구 '${tool}'. 쓸 수 있는 도구는 game, cook_sim 두 가지뿐임` };
}

function resolveSeedId(raw, { game = null, itemNames = null, knownSeeds = null } = {}) {
  const s = str(raw);
  if (!s) return { ok: false, reason: '빈 씨앗 이름' };
  if (knownSeeds && knownSeeds.has(s)) return { ok: true, id: s };
  if (knownSeeds) {
    for (const ks of knownSeeds) if (ks.toLowerCase() === s.toLowerCase()) return { ok: true, id: ks };
  }
  if (itemNames?.enabled) {
    const r = itemNames.resolveOne(s);
    if (r?.ok && r.id) {
      if (/Seed$/.test(r.id) || (knownSeeds && knownSeeds.has(r.id))) return { ok: true, id: r.id };
      if (game) {
        const mapped = seedForCropId(game, r.id);
        if (mapped) return { ok: true, id: mapped };
      }
    }
  }
  if (game) {
    const direct = seedForCropId(game, s);
    if (direct) return { ok: true, id: direct };
  }
  if (/^[A-Za-z][A-Za-z0-9_]*Seed$/.test(s)) return { ok: true, id: s };
  return { ok: false, reason: `알 수 없는 씨앗 이름 '${s}'` };
}

// Reverse-maps Korean seed and ground names in the model's final JSON into English ObjectID / Tileset names.
export function mapFarmAnswerToEnglish(obj, { game = null, itemNames = null, snap = null } = {}) {
  if (!isObj(obj)) return { ok: false, errors: ['최종 답이 JSON 객체가 아님'] };
  if (!Array.isArray(obj.crops)) return { ok: false, errors: ['crops 배열이 없음'] };
  const names = itemNames || createItemNames(game);
  const gId = names?.groundId || defaultGroundId;
  const knownSeeds = new Set((Array.isArray(snap?.seeds) ? snap.seeds : []).map((s) => str(s?.seed)).filter(Boolean));
  const errors = [];

  const crops = [];
  for (let i = 0; i < obj.crops.length; i++) {
    const c = obj.crops[i];
    if (!isObj(c)) { errors.push(`crops[${i}]가 객체가 아님`); continue; }
    const rs = resolveSeedId(c.seed, { game, itemNames: names, knownSeeds });
    if (!rs.ok) { errors.push(`crops[${i}].seed: ${rs.reason}`); continue; }
    crops.push({
      seed: rs.id,
      tiles: c.tiles,
      ...(typeof c.why === 'string' && c.why.trim() ? { why: c.why.trim() } : {}),
    });
  }

  const keep_seeds = [];
  if (obj.keep_seeds != null) {
    if (!Array.isArray(obj.keep_seeds)) {
      errors.push('keep_seeds가 배열이 아님');
    } else {
      for (let i = 0; i < obj.keep_seeds.length; i++) {
        const rs = resolveSeedId(obj.keep_seeds[i], { game, itemNames: names, knownSeeds });
        if (!rs.ok) { errors.push(`keep_seeds[${i}]: ${rs.reason}`); continue; }
        if (!keep_seeds.includes(rs.id)) keep_seeds.push(rs.id);
      }
    }
  }

  let beds;
  if (obj.beds != null) {
    if (!Array.isArray(obj.beds)) {
      errors.push('beds가 배열이 아님');
    } else {
      beds = [];
      for (let i = 0; i < obj.beds.length; i++) {
        const b = obj.beds[i];
        if (!isObj(b)) { errors.push(`beds[${i}]가 객체가 아님`); continue; }
        const rs = resolveSeedId(b.seed, { game, itemNames: names, knownSeeds });
        if (!rs.ok) { errors.push(`beds[${i}].seed: ${rs.reason}`); continue; }
        let ground = '';
        if (b.ground != null) {
          if (typeof b.ground !== 'string') { errors.push(`beds[${i}].ground가 문자열이 아님`); continue; }
          if (b.ground.trim() !== '') {
            const resolvedGround = gId(b.ground);
            if (!resolvedGround) { errors.push(`beds[${i}].ground: 알 수 없는 바닥 이름 '${b.ground}'`); continue; }
            ground = resolvedGround;
          }
        }
        if (b.rects != null && !Array.isArray(b.rects)) {
          errors.push(`beds[${i}].rects가 배열이 아님`);
          continue;
        }
        beds.push({
          seed: rs.id,
          ...(ground ? { ground } : {}),
          rects: Array.isArray(b.rects) ? b.rects : [],
        });
      }
    }
  }

  let expand;
  if (obj.expand != null) {
    if (!isObj(obj.expand)) {
      errors.push('expand가 객체가 아님');
    } else {
      const prefer_grounds = [];
      if (obj.expand.prefer_grounds != null) {
        if (!Array.isArray(obj.expand.prefer_grounds)) {
          errors.push('expand.prefer_grounds가 배열이 아님');
        } else {
          for (let i = 0; i < obj.expand.prefer_grounds.length; i++) {
            const rawG = obj.expand.prefer_grounds[i];
            if (typeof rawG !== 'string' || !rawG.trim()) {
              errors.push(`expand.prefer_grounds[${i}]: 문자열 바닥 이름이 아님`);
              continue;
            }
            const rg = gId(rawG);
            if (!rg) { errors.push(`expand.prefer_grounds[${i}]: 알 수 없는 바닥 이름 '${rawG}'`); continue; }
            if (!prefer_grounds.includes(rg)) prefer_grounds.push(rg);
          }
        }
      }
      let expWhy = '';
      if (obj.expand.why != null) {
        if (typeof obj.expand.why !== 'string') {
          errors.push('expand.why가 문자열이 아님');
        } else {
          expWhy = obj.expand.why.trim().slice(0, 200);
        }
      }
      expand = {
        need_tiles: obj.expand.need_tiles,
        prefer_grounds,
        why: expWhy,
      };
    }
  }

  if (errors.length) return { ok: false, errors };
  const mapped = {
    crops,
    ...(beds !== undefined ? { beds } : {}),
    keep_seeds,
    ...(expand !== undefined ? { expand } : {}),
    why: typeof obj.why === 'string' ? obj.why.trim() : '',
  };
  return { ok: true, mapped };
}

function extractToolCalls(obj) {
  if (!isObj(obj)) return null;
  if (Array.isArray(obj.tool_calls) && obj.tool_calls.length > 0) return obj.tool_calls;
  if (typeof obj.tool === 'string' && obj.tool.trim()) return [obj];
  return null;
}

function canonicalToolKey(c) {
  if (!isObj(c)) return c;
  const tool = str(c.tool || c.name).toLowerCase();
  if (tool === 'game') return { tool, op: str(c.op).toLowerCase(), target: str(c.target ?? c.query ?? c.name).toLowerCase() };
  if (tool === 'cook_sim') {
    const pairs = Array.isArray(c.pairs)
      ? c.pairs.map((p) => (Array.isArray(p) ? p.map((x) => str(String(x ?? '')).toLowerCase()) : p))
      : [];
    return { tool, pairs };
  }
  return { tool, raw: JSON.stringify(c) };
}

function cleanupFarmWork(home, workId) {
  if (!home || !workId) return;
  try { fs.rmSync(path.join(home, 'farm-work', workId), { recursive: true, force: true, maxRetries: 5, retryDelay: 100 }); } catch { /* best-effort */ }
  const cliProjects = path.join(home, 'claude-config', 'projects');
  try {
    for (const d of fs.readdirSync(cliProjects)) {
      if (d.includes(`-farm-work-${workId}`)) {
        fs.rmSync(path.join(cliProjects, d), { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
      }
    }
  } catch { /* none yet or held */ }
}

// Runs the multi-turn deep farm planner with 2 tools, repeat guard, deadline + wrap turn, and temp dir cleanup.
export async function runFarmJudge({
  body,
  member,
  cfg = {},
  table = null,
  llm = null,
  call = null,
  game = null,
  itemNames = null,
  home = null,
  aiPlayers = '',
  preflight = null,
  recvAt = Date.now(),
  oneObjectFn,
  openSession = null,
  wrapReserveMs = DEFAULT_WRAP_RESERVE_MS,
  now = () => Date.now(),
  aborted = () => false,
  signal = null,
} = {}) {
  const entry = resolveFarmPlanEntry(member, cfg, table);
  const timeoutSec = body?.timeout_sec != null
    ? Math.min(MAX_FARM_TIMEOUT_SEC, entry.timeoutSec, Math.max(10, Number(body.timeout_sec)))
    : Math.min(MAX_FARM_TIMEOUT_SEC, entry.timeoutSec);

  if (!openSession) {
    const pre = await checkSelectedWayPreflight(entry, { llm, preflight });
    if (!pre.ok) return { preflightError: pre.err };
  }

  const names = itemNames || createItemNames(game);
  const snap = body.farm_snapshot;
  const openView = game
    ? buildOpenWorldView(game, {
      aiPlayers: aiPlayers || cfg?.aiPlayers || '',
      world: body.world,
      liveStations: snap?.stations,
      ownedSeeds: snap?.seeds,
    })
    : null;

  const system = loadFarmBrief();
  const firstTurn = buildFarmFirstTurn({
    snap,
    retryNote: body.retry_note || '',
    world: body.world,
    game,
    itemNames: names,
    aiPlayers: aiPlayers || cfg?.aiPlayers || '',
    openView,
  });

  const workId = crypto.randomUUID();
  const workDir = home ? path.join(home, 'farm-work', workId) : null;
  if (workDir) fs.mkdirSync(workDir, { recursive: true });

  const deadlineMs = recvAt + timeoutSec * 1000;
  const guard = createRepeatGuard(canonicalToolKey);

  let session;
  if (typeof openSession === 'function') {
    session = openSession({ tag: `judge-farm:${member}`, ...entry, system, dir: workDir, noSeed: true });
  } else if (llm && typeof llm.open === 'function') {
    session = llm.open({ tag: `judge-farm:${member}`, way: entry.way, model: entry.model, effort: entry.effort, system, dir: workDir, noSeed: true });
  } else if (typeof call === 'function') {
    const transcript = [];
    session = {
      async say(turn, { timeoutMs, signal: turnSignal } = {}) {
        const joined = transcript.length ? `${transcript.join('\n\n')}\n\n${turn}` : turn;
        const r = await call(member, system, joined, {
          timeoutSec: Math.max(1, Math.ceil((timeoutMs || 30_000) / 1000)),
          tag: `judge-farm:${member}`,
          effort: entry.effort,
          noSeed: true,
          ...(turnSignal ? { signal: turnSignal } : {}),
        });
        if (r?.ok) transcript.push(turn, String(r.text || ''));
        return r;
      },
    };
  } else {
    cleanupFarmWork(home, workId);
    return {
      ok: false, error: 'spawn', detail: 'no llm session available',
      way: entry.way, cli: cliName(entry.way), model: entry.model, effort: entry.effort,
      answer: null, raw: '', usage: null, rounds: 0, toolCalls: 0, toolCallNames: [], promptChars: system.length + firstTurn.length, answerChars: 0,
    };
  }

  const callUsages = [];
  const toolCallNames = [];
  let rounds = 0;
  let toolCallsCount = 0;
  let promptChars = system.length;
  let answerChars = 0;
  let lastRaw = '';
  let lastModel = entry.model;
  let lastEffort = entry.effort;
  let detailRaw = '';
  let nextTurn = firstTurn;
  let lastToolResultBlock = '';
  let wrapped = false;
  let mappingRetried = false;
  let parseRetried = false;

  const isAborted = () => Boolean((typeof aborted === 'function' && aborted()) || signal?.aborted);
  const mkRes = (extra) => ({
    way: entry.way,
    cli: cliName(entry.way),
    model: lastModel,
    effort: lastEffort,
    usage: usageSum(callUsages),
    rounds,
    toolCalls: toolCallsCount,
    toolCallNames,
    promptChars,
    answerChars,
    detailRaw,
    ...extra,
  });

  try {
    for (;;) {
      if (isAborted()) {
        return mkRes({ ok: false, error: 'aborted', detail: '모드가 연결을 끊음', answer: null, raw: '' });
      }
      const remTotal = deadlineMs - now();
      if (remTotal <= 0) {
        return mkRes({
          ok: false, error: 'timeout', detail: `farm_plan timeout after ${timeoutSec} s`,
          answer: null, raw: lastRaw,
        });
      }

      const turnTimeoutMs = wrapped
        ? Math.max(MIN_TURN_TIMEOUT_MS, remTotal)
        : Math.max(MIN_TURN_TIMEOUT_MS, remTotal > wrapReserveMs ? (remTotal - wrapReserveMs) : remTotal);

      rounds++;
      promptChars += nextTurn.length;
      const r = await session.say(nextTurn, { timeoutMs: turnTimeoutMs, signal });
      if (r?.usage) callUsages.push({ usage: r.usage });
      if (r?.model) lastModel = r.model;
      if (r?.effort) lastEffort = r.effort;
      if (r?.detail_raw) detailRaw = r.detail_raw;

      if (isAborted()) {
        return mkRes({ ok: false, error: 'aborted', detail: '모드가 연결을 끊음', answer: null, raw: '' });
      }

      if (!r?.ok) {
        const errCode = cliErr(r?.detail || '', r?.error);
        if (!wrapped && errCode === 'timeout' && (toolCallsCount > 0 || rounds > 1) && (deadlineMs - now()) >= 10_000) {
          wrapped = true;
          nextTurn = lastToolResultBlock
            ? `[도구 결과]\n${lastToolResultBlock}\n\n[마감 안내]\n이전 검색 턴이 시간 초과되었습니다. 위 결과와 지금까지 확인한 정보만 바탕으로 도구 호출 없이 최종 밭 계획 JSON 객체 하나만 출력하세요.`
            : '[마감 안내]\n이전 검색 턴이 시간 초과되었습니다. 지금까지 확인한 정보만 바탕으로 도구 호출 없이 최종 밭 계획 JSON 객체 하나만 출력하세요.';
          continue;
        }
        return mkRes({
          ok: false,
          error: errCode,
          detail: String(r?.detail || 'farm_plan llm error').slice(0, 300),
          answer: null,
          raw: String(r?.text || ''),
        });
      }

      lastToolResultBlock = '';
      const text = String(r.text || '');
      lastRaw = text;
      answerChars += text.length;
      const parsed = oneObjectFn(text);

      if (!parsed.obj) {
        if (!wrapped && !parseRetried && (deadlineMs - now()) > wrapReserveMs) {
          parseRetried = true;
          nextTurn = `[형식 오류] ${parsed.why}. 단일 JSON 객체 하나만 출력하세요.`;
          continue;
        }
        return mkRes({
          ok: false, error: 'parse', detail: parsed.why || 'JSON 객체 파싱 실패',
          answer: null, raw: '', logRaw: text,
        });
      }

      const calls = extractToolCalls(parsed.obj);
      if (calls) {
        if (wrapped) {
          return mkRes({
            ok: false, error: 'parse', detail: '마감 턴에서도 도구 호출이 반환됨',
            answer: null, raw: '', logRaw: text,
          });
        }
        if (isAborted()) {
          return mkRes({ ok: false, error: 'aborted', detail: '모드가 연결을 끊음', answer: null, raw: '' });
        }
        if (deadlineMs - now() <= wrapReserveMs) {
          wrapped = true;
          nextTurn = '[마감 안내]\n남은 시간이 부족해 추가 도구 호출을 종료합니다. 지금까지 확인한 정보만 바탕으로 도구 호출 없이 최종 밭 계획 JSON 객체 하나만 출력하세요.';
          continue;
        }

        const { fresh, seen } = guard.split(calls);
        if (!fresh.length) {
          if (guard.repeats >= STOP_AFTER) {
            wrapped = true;
            nextTurn = '[조회 반복 종료]\n이미 실행한 도구 호출이 반복되어 추가 조회를 마칩니다. 지금까지 확인한 결과로 도구 호출 없이 최종 밭 계획 JSON 객체 하나만 출력하세요.';
          } else {
            nextTurn = '[조회 안내]\n이미 조회한 동일한 도구 호출이 반복되어 생략했습니다. 새 조회가 필요하면 다른 인자로 호출하고, 충분하면 최종 밭 계획 JSON을 출력하세요.';
          }
          continue;
        }

        const resultLines = [];
        for (const c of fresh) {
          if (isAborted()) {
            return mkRes({ ok: false, error: 'aborted', detail: '모드가 연결을 끊음', answer: null, raw: '' });
          }
          toolCallsCount++;
          const res = runFarmToolCall(c, { game, openView, itemNames: names });
          toolCallNames.push(res.tool || str(c?.tool || c?.name).toLowerCase() || 'unknown');
          const header = res.tool === 'game' ? `[game:${res.op} ${res.target}]` : `[${res.tool || 'tool'}]`;
          resultLines.push(`${header}\n${res.text}`);
        }
        guard.sent(fresh, true);
        if (seen.length) resultLines.push(`(이미 조회해 생략한 중복 호출 ${seen.length}건)`);

        lastToolResultBlock = resultLines.join('\n\n');
        if (deadlineMs - now() <= wrapReserveMs) {
          wrapped = true;
          nextTurn = `[도구 결과]\n${lastToolResultBlock}\n\n[마감 안내]\n남은 시간이 부족하므로 위 결과를 반영해 도구 호출 없이 최종 밭 계획 JSON 객체 하나만 출력하세요.`;
        } else {
          nextTurn = `[도구 결과]\n${lastToolResultBlock}\n\n필요하면 추가 도구를 호출하거나, 충분하면 최종 밭 계획 JSON 객체 하나만 출력하세요.`;
        }
        continue;
      }

      const mappedRes = mapFarmAnswerToEnglish(parsed.obj, { game, itemNames: names, snap });
      if (!mappedRes.ok) {
        if (!wrapped && !mappingRetried && (deadlineMs - now()) > wrapReserveMs) {
          mappingRetried = true;
          nextTurn = `[이름·형식 오류]\n- ${mappedRes.errors.join('\n- ')}\n입력에 나온 정확한 한글 씨앗명·바닥명으로 수정해 최종 밭 계획 JSON 객체 하나만 다시 출력하세요.`;
          continue;
        }
        return mkRes({
          ok: false, error: 'parse', detail: mappedRes.errors.join('; ').slice(0, 300),
          answer: null, raw: '', logRaw: text,
        });
      }

      const rawOut = JSON.stringify(mappedRes.mapped);
      return mkRes({
        ok: true,
        error: null,
        detail: null,
        answer: mappedRes.mapped,
        raw: rawOut,
      });
    }
  } finally {
    cleanupFarmWork(home, workId);
  }
}
