// plan.mjs — executes one POST /v1/plan decision: reserve member (busy) → preflight → validate side facts once →
// memory context (index, prefetch, search caps) → front → assemble → recallLoop → failRecheck → roleCheck →
// protocol envelope → logs. Reply keys live in protocol.mjs; member checks in preflight.mjs; server/CLIs in bridge.mjs.
// Per-member decision memory (index, prefetch, search cap state) lives inside createPlan().
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { createMemoryOpener, memoryIndex, runQueries, freezeQueries, linksFollow, isSpatialOn } from './memory.mjs';
import { wantTilesFor } from './front.mjs';
import { recallLoop, PrefetchStore, usageSum, CAP_WORDS } from './recall-loop.mjs';
import { RecentGameStore } from './recent-game.mjs';
import { assemble } from './assemble.mjs';
import { createItemNames } from './item-names.mjs';
import { collectShown } from './fail-recheck.mjs';
import { createStrategyWatch } from './strategy-watch.mjs';
import { stripSurfaceLastingAuthoring } from './surface-multiturn.mjs';
import { asOfSec, readSideBundle } from './select.mjs';
import { viewForCall } from './select-retrieve.mjs';
import { baseChestKeysOf } from './stock.mjs';
import { isSlim, slimBrief } from './select-brief.mjs';
import { shape, dropsText, cliErr, envelope, errUnknownMember, errBusy, errSpawn, errLogin, errAuth } from './protocol.mjs';

const WORLD_RE = /^[0-9a-f]{32}$/;

// deps from bridge.mjs: member table and config, call(member, brief, turn, sec) LLM layer, game graph, brief builder,
// busy set (shared with health), preflight.check, logs, CLI latency (lat, p90Sec), and deadline.
// selector (select.mjs, optional): prompt selection via assemble.mjs before reportTurn; promptDump(o): prompt dump hook.
// lastJoin (optional): {on(), maxGapHours()} — includes join-end records in memory index and adds lastjoin.mjs block.
// nsobs (nonspeech-observe.mjs, optional): non-speech observation logging when enabled.
// memRead (optional): memSqlRead {mode(), compare(), logsDir, state} — off uses files; shadow/on routes via memsql-read.mjs.
// lasting (lasting.mjs, optional): appends lasting block to turn and extracts standing/direction/project/project_why out of
// answers before protocol validation (never forwarded to the mod).
// roleCheck (role-check.mjs, optional; needs lasting): checks standing additions and may re-ask once inside the decision.
// failRecheck (fail-recheck.mjs, optional): checks set answers against prior failed farm/facility work and may re-ask once
// before roleCheck; carries unasked facts into the member's next turn.
// memTime (optional): true enables wall-clock time formatting (ctx.memTime) and logs mem_time: true.
// sceneRecord (scene-record.mjs, optional): records raw body, memory cut, blocks, and built prompt to logs/scenes/.
export function createPlan({ MEMBERS, cfg, call, game, briefFor, busy, preflight, log, recallLog, lat, p90Sec, DEADLINE_SEC, selector = null, promptDump = null, front = null, lastJoin = null, nsobs = null, memRead = null, memTime = false, lasting = null, roleCheck = null, failRecheck = null, strategy = null, surface = null, sceneRecord = null, onSideWarnings = null, multiMember = undefined }) {
  const explicitMultiMember = typeof multiMember === 'boolean' ? multiMember : undefined;
  const resolveMultiMember = (body, worldValid) => {
    if (typeof body?.multi_member === 'boolean') return body.multi_member;
    if (explicitMultiMember !== undefined) return explicitMultiMember;
    if (worldValid && cfg?.aiPlayers) {
      try {
        const raw = fs.readFileSync(path.join(cfg.aiPlayers, body.world, 'settings.json'), 'utf8').replace(/^\uFEFF/, '');
        const d = JSON.parse(raw);
        if (Array.isArray(d?.members)) {
          const unique = new Set(d.members.filter((id) => typeof id === 'string' && Object.hasOwn(MEMBERS, id)));
          return unique.size > 1;
        }
      } catch { /* absent or unreadable settings.json falls back to report-based hasCoopTeam */ }
    }
    return undefined;
  };
  const openMemory = createMemoryOpener(viewForCall, undefined, memRead);
  const itemNames = createItemNames(game);
  const memberNames = Object.fromEntries(Object.entries(MEMBERS).map(([id, m]) => [id, m.name]));
  let lastJoinMod = null;      // lastjoin.mjs, imported the first time the switch is on
  const prefetches = new PrefetchStore(cfg.prefetchTtlMin * 60000);   // (world/member) -> {queries (frozen), atMs}
  const recentGame = new RecentGameStore();
  const capHitLast = new Set();          // (world/member) whose last decision ended on the search cap (the next one: no searches)
  const strategyWatch = strategy ? createStrategyWatch({ strategy, game }) : null;

  return async function plan(body, recvAt = Date.now(), aborted = () => false, signal = null) {
    const member = body.member || 'claude';
    if (!Object.hasOwn(MEMBERS, member)) return errUnknownMember(MEMBERS);
    if (busy.has(member)) return errBusy();
    busy.add(member);   // reserved before the checks, so a second report of the same member waits (409)
    let restorePrefetch;
    try {
      // ---- preflight (preflight.mjs): login, subscription, usage
      const m = await preflight.check(member);
      const cli = MEMBERS[member].cli;
      if (!m.found) return errSpawn(cli, m);
      if (!m.login) return errLogin(m);
      if (!m.subscriptionOk) return errAuth(cli, m);
      // Slim reports insert brief-slim.md into the memory section (select.mjs does the same on selected briefs).
      const briefOf = () => (isSlim(body.report) ? slimBrief(briefFor(member)) : briefFor(member));
      // ---- validate raw side facts once for this decision boundary (raw body stays untouched for sceneRecord)
      const report = body.report || {};
      const side = readSideBundle(body, report);
      // ---- memory context: this character's index and context (the world id is checked before it goes into a path)
      let ctx = null, index = '', pfUsed = null, memNote = '';
      const blk = {};   // the prefetched blocks one by one (pf, front, lastjoin and its inputs, failCarried) for assemble and the scene record
      const pk = `${body.world}/${member}`;
      // Read joinEnd once per call; openMemory rebuilds the incremental index when joinEnd changes.
      const joinEnd = !!lastJoin?.on();
      const worldValid = WORLD_RE.test(String(body.world || ''));
      if (worldValid) {
        try {
          // Enable memgraph spatial/text/heard links only when the new front path is active (unless AI_MEMGRAPH_LINKS overrides).
          linksFollow(!!front?.on());
          ctx = openMemory({ root: cfg.aiPlayers, world: body.world, member, game, report, side, recvAt, joinEnd,
            includeReportView: !!(game && selector?.switches().facts), reportId: body.report_id });
          if (ctx && typeof ctx.then === 'function') ctx = await ctx;   // memSqlRead shadow/on returns a Promise
          if (memTime === true && ctx) ctx.memTime = true;   // set before memoryIndex so now = ctx.recvAt
          if (ctx) { ctx.baseChests = baseChestKeysOf(side.stock); ctx.stock = side.stock; }
          if (cfg.memoryIndex) index = memoryIndex(ctx);
        } catch (e) { ctx = null; memNote = `memory: ${String(e.message || e).slice(0, 120)}`; }
      } else memNote = 'memory: world id not usable';
      // ---- share the decision's search limits with the front, including its cut-entry hints
      const trig = report.wake?.trigger;
      const tl = Array.isArray(report.timeline) ? report.timeline : [];
      const lastRejected = tl
        .flatMap((ev) => (ev?.kind === 'answer_rejected' ? [ev.reason]
          : ev?.kind === 'my_decision' && Array.isArray(ev.effects)
            ? ev.effects.filter((e) => e?.kind === 'answer_partial_rejected').map((e) => e.detail)
            : []))
        .filter((s) => typeof s === 'string' && s)
        .join(' / ');
      const capRetry = capHitLast.has(pk) || (trig === 'retry' && lastRejected.includes(CAP_WORDS));
      // A smelt_overlap merged into another trigger keeps that trigger's rule.
      const overlap = trig === 'smelt_overlap';
      const noSearch = !cfg.recall || !ctx || capRetry || overlap;
      const budget = cfg.recall ? (cfg.recallBudget?.[member] ?? 2) : 0;
      // A retry must not take the reservation just made for the following decision.
      const searchable = !noSearch && budget > 0;
      const numbered = Number.isSafeInteger(body.report_id) && Number.isSafeInteger(body.goal_rev);
      const recent = numbered && worldValid ? recentGame.begin(pk, body, searchable ? ctx : null) : null;
      if (recent?.restart) prefetches.take(pk);
      const pf = searchable && !recent?.retry ? prefetches.take(pk) : null;
      let pfFailRefs = [];
      if (pf) {
        restorePrefetch = () => prefetches.giveBack(pk, pf);
        const r = runQueries(ctx, pf.queries, recent?.queryOptions);
        blk.pf = `prefetched (지난 판단 ${Math.round((Date.now() - pf.atMs) / 60000)}분 전에 미리 찾음: ${pf.queries.map((q) => q?.q).join(', ')}, 그 답은 적용 여부 모름)\n${r.text}`;
        pfFailRefs = Array.isArray(r.failRefs) ? r.failRefs : [];
        pfUsed = { queries: pf.queries, log: r.log };
      }
      blk.recentGame = recent?.display() || '';
      // ---- memory front (front.mjs): builds optional prefetched memory block after pf.
      let frontLog = null, frontFailRefs = [];
      if (front?.on()) {
        if (ctx && !aborted()) {
          const frontRecall = !noSearch && budget > 0;
          const fr = await front.run({ member, name: MEMBERS[member].name, world: body.world, reportId: body.report_id, ctx, report, side, recallOk: frontRecall, signal });
          frontLog = fr.log;
          if (fr.block) {
            blk.front = fr.block;
            frontFailRefs = Array.isArray(fr.failRefs) ? fr.failRefs : [];
          }
        } else front.skip({ member, world: body.world, reportId: body.report_id, report, side, why: !ctx ? (memNote || 'no memory context') : 'aborted' });
      }
      const noSearchWhy = !cfg.recall ? '기억 찾아보기가 꺼져 있다' : !ctx ? '이번에는 기억을 읽을 수 없다' : capRetry ? '직전 판단이 검색 상한에서 끝나 이번 다시 묻기에는 검색이 없다' : '제련 겹침 판단은 보고의 timeline(smelt_overlap) 사실로 한다';
      capHitLast.delete(pk);
      const searchNote = noSearch ? `이번 판단에는 기억 찾아보기(recall)를 쓸 수 없다(${noSearchWhy}).` : `이번 판단의 기억 찾아보기(recall): 최대 ${budget}번.`;
      // ---- upper strategy (strategy.mjs, optional): off by default; reads latest brief or runs once on initial auto_on.
      let stratIn = null;
      if (strategy?.on(member)) {
        try {
          stratIn = await strategy.beforePlan({ body, ctx, member, memberName: MEMBERS[member].name, recvAt, signal });
        } catch (e) {
          console.error(`strategy.beforePlan: ${String(e?.message || e).slice(0, 200)}`);
          stratIn = null;
        }
      }
      // ---- lasting (lasting.mjs): read once per decision; requires no memory context.
      const lastingOn = !!lasting?.usable(body.world);
      let lastingIn = null;
      if (lastingOn) {
        try { lastingIn = lasting.read({ world: body.world, member, nowMs: recvAt, hostName: ctx?.store.meta().hostName || '', ...(stratIn?.omitProject ? { omitProject: true } : {}) }); }
        catch (e) { lastingIn = { block: '', skipWords: null, log: { shown: false, error: String(e?.message || e).slice(0, 200) } }; }
      }
      // ---- join-end hint (lastjoin.mjs): placed after pf and front without affecting select's prefetched flag.
      let lastJoinLog;
      if (joinEnd) {
        try {
          if (ctx) {
            lastJoinMod = lastJoinMod || await import('./lastjoin.mjs');
            blk.lastjoinIn = { maxGapHours: lastJoin.maxGapHours(), skipWords: lastingIn?.skipWords || null };
            const lj = lastJoinMod.lastJoinHint({ ev: ctx.store.rows(), report, nowSec: asOfSec(body, recvAt), maxGapHours: blk.lastjoinIn.maxGapHours, hostName: ctx.store.meta().hostName, skipWords: blk.lastjoinIn.skipWords, side });
            lastJoinLog = lj.log;
            if (lj.block) blk.lastjoin = lj.block;
          } else lastJoinLog = { e: null, items: 0, given: false, skipped_why: 'no_ctx' };
        } catch (e) { lastJoinLog = { e: null, items: 0, given: false, skipped_why: 'error', error: String(e?.message || e).slice(0, 200) }; }
      }
      // ---- carried past failures (fail-recheck.mjs): placed at the end of prefetched blocks.
      let peerStoresCache = null;
      const getPeerStores = worldValid ? () => {
        if (peerStoresCache) return peerStoresCache;
        const out = new Map();
        for (const peerId of Object.keys(MEMBERS)) {
          if (peerId === member) continue;
          try {
            const s = openMemory.peerStore({ root: cfg.aiPlayers, world: body.world, member: peerId, game, joinEnd });
            if (s) out.set(peerId, s);
          } catch { /* isolate one peer's read error from the reporter and other peers */ }
        }
        peerStoresCache = out;
        return out;
      } : null;
      const failOn = !!failRecheck?.on(member);
      let failCarriedRefs = [];
      if (failOn) {
        const c = failRecheck.takeCarried(pk, { peerBaseLive: side.world.peerBaseLive, ctx, getPeerStores });
        blk.failCarried = c.text || '';
        failCarriedRefs = Array.isArray(c.refs) ? c.refs : [];
      }
      const resultChain = failOn && ctx?.store
        ? (failRecheck.resultChain?.({ ctx, report, side, nowSec: asOfSec(body, recvAt), hostName: ctx.store.meta().hostName || '' }) || '')
        : '';
      // ---- prompt selection and first turn assembly (assemble.mjs): keeps brief fixed as system prompt and puts varying parts at the turn head.
      let surfOn = !!(surface?.on(member, MEMBERS[member].way) && worldValid);
      if (!surfOn) surface?.noteOffCall?.(body.world, member);
      const canRecall = !noSearch && budget > 0 && isSpatialOn();
      const callMultiMember = resolveMultiMember(body, worldValid);
      const surfaceLastingBlock = stratIn?.active ? '' : (lastingIn?.block || '');
      const A = assemble({ selector, body, itemNames, brief: briefOf(), index, searchNote, ...((stratIn?.block && !stratIn?.active) ? { strategy: stratIn.block } : {}), lasting: surfaceLastingBlock, resultChain, blocks: blk },
        { pk, report, view: ctx?.view || null, name: MEMBERS[member].name, hostName: ctx?.store.meta().hostName || '', recall: !!index || !noSearch, canRecall, mem: ctx, nowSec: asOfSec(body, recvAt), side, multiMember: callMultiMember });
      const { sel, selErr, turnBody, facts, prefetched } = A;
      const applyOneShotStrategy = (b, t) => {
        if (!stratIn?.active) return [b, t];
        const stripped = stripSurfaceLastingAuthoring(b).trimEnd();
        const nextBrief = stratIn.systemTail ? `${stripped}\n\n${stratIn.systemTail.trim()}\n` : `${stripped}\n`;
        const pNames = new Set([...itemNames.protectedNames(report), ...Object.values(memberNames), ctx?.store.meta().hostName || ''].filter(Boolean));
        const sBlock = stratIn.block
          ? (itemNames?.enabled ? itemNames.translateText(stratIn.block, { protectedNames: pNames }) : stratIn.block)
          : '';
        const nextTurn = sBlock ? `${sBlock}\n\n${t}` : t;
        return [nextBrief, nextTurn];
      };
      let [brief, baseTurn] = surfOn ? [A.brief, A.turn] : applyOneShotStrategy(A.brief, A.turn);
      let surfPrep = null;
      if (surfOn) {
        try {
          const allRows = ctx?.store?.rows ? ctx.store.rows() : [];
          const joinSess = allRows.length ? String(allRows.at(-1)?.sess || '') : '';
          const excludedRows = ctx?.store?.observationRows?.()?.excluded || (ctx?.store?.filtered ? ctx.store.filtered() : []);
          let sessionEndId = 0;
          for (const row of allRows) if (row?.kind === 'session_end' && row.id > sessionEndId) sessionEndId = row.id;
          for (const row of excludedRows) if (row?.kind === 'session_end' && row.id > sessionEndId) sessionEndId = row.id;
          surfPrep = surface.prepareTurn({
            body,
            member,
            memberName: MEMBERS[member].name,
            way: MEMBERS[member].way,
            hostName: ctx?.store.meta().hostName || '',
            nowSec: asOfSec(body, recvAt),
            sw: selector ? selector.switches() : { cut: false, facts: false },
            cutForced: sel?.search?.forced || new Map(),
            itemNames,
            index,
            prefetched,
            searchNote,
            facts,
            stratIn,
            lasting: surfaceLastingBlock,
            joinSess,
            sessionEndId,
          });
          brief = surfPrep.system;
          baseTurn = surfPrep.turn;
        } catch (e) {
          console.error(`surface.prepareTurn fallback to one-shot: ${String(e?.message || e).slice(0, 200)}`);
          surface?.noteOffCall?.(body.world, member);
          surfOn = false;
          surfPrep = null;
          [brief, baseTurn] = applyOneShotStrategy(A.brief, A.turn);
        }
      }
      const stripStrategy = !!(stratIn?.active || surfOn);
      if (onSideWarnings) {
        onSideWarnings({
          stock: side.stock.warning || '',
          goal_facts: side.goal.warning || '',
          events_facts: side.events.warning || '',
          gear_facts: side.gear.warning || '',
          vitals_facts: side.vitals.warning || '',
          world_facts: side.world.warning || '',
          obs_facts: side.obs.warning || '',
        });
      }
      // ---- non-speech observation (nonspeech-observe.mjs): read-only judgment on the built first input, written after CLI calls.
      let nsLine = null;
      if (nsobs?.on() && trig !== 'host_said') {
        try {
          const nsIn = { member, world: body.world, reportId: body.report_id, goalRev: body.goal_rev, report, sentReport: turnBody.report || {}, facts, index, prefetched, search: sel ? sel.search : null, selLog: sel ? sel.log : null, baseTurn, ctx, nowSec: recvAt / 1000 };
          if (ctx) { await nsobs.prepare(); nsLine = nsobs.judge(nsIn); } else nsLine = nsobs.skipLine(nsIn, memNote || 'no memory context');
        } catch { nsLine = null; }
      }
      const sysHash = crypto.createHash('sha256').update(brief).digest('hex').slice(0, 8);   // system prompt cache fingerprint
      if (promptDump) { try { promptDump({ member, world: body.world, report_id: body.report_id, trigger: trig, brief, turn: baseTurn, sys_hash: sysHash, select: sel ? sel.log : { on: false, error: selErr || undefined } }); } catch { /* the dump never stops a decision */ } }
      if (sceneRecord?.on()) {
        try {
          sceneRecord.write({ body, recvAt, member, name: MEMBERS[member].name, ctx, joinEnd, memTime: memTime === true, memoryIndex: !!cfg.memoryIndex,
            select: { on: !!sel, error: selErr || undefined, switches: sel ? sel.log.switches : selector?.switches() || null, recall: !!index || !noSearch, canRecall, multiMember: callMultiMember, hostName: ctx?.store.meta().hostName || '', log: sel ? sel.log : null },
            blocks: { index, ...blk, searchNote, ...(stratIn?.block ? { strategy: stratIn.block } : {}), ...(stratIn?.systemTail ? { strategy_system_tail: stratIn.systemTail } : {}), lasting: surfaceLastingBlock, resultChain },
            ...(surfPrep ? { surface: { turn_idx: surfPrep.turnIdx, is_delta: surfPrep.isDelta, rotated: surfPrep.rotated, rotate_reason: surfPrep.rotateReason } } : {}),
            out: { brief, turn: baseTurn, sys_hash: sysHash } });
        } catch (e) { console.error(`scene-record: ${String(e?.message || e).slice(0, 200)}`); }   // the record never stops a decision
      }
      // ---- the LLM calls (recall-loop.mjs)
      let surfCallCount = 0;
      let liveResumeId = surfPrep?.resumeId || '';
      let liveApiMessages = surfPrep ? [...surfPrep.priorApiMessages] : [];
      let recoveredFresh = false;
      let lastSentChars = baseTurn.length;
      const surfIsCli = surfPrep?.way === 'claude-cli' || surfPrep?.way === 'codex-cli';
      const surfIsApi = surfPrep?.way === 'anthropic-api' || surfPrep?.way === 'openai-api' || surfPrep?.way === 'gemini-api';
      const chat = surfOn ? async (turn, sec, meta = {}) => {
        restorePrefetch = null;
        const isFirstCall = surfCallCount === 0;
        surfCallCount++;
        let actualTurn = (!isFirstCall && meta?.followUp) ? meta.followUp : (isFirstCall ? baseTurn : turn);
        lastSentChars = actualTurn.length;
        const mkOpts = (resId, msgs) => ({
          ...(signal ? { signal } : {}),
          ...((surfPrep.workDir || surfIsApi) ? {
            session: {
              ...(surfPrep.workDir ? { dir: surfPrep.workDir } : {}),
              persist: true,
              resumeId: surfIsCli ? (resId || '') : '',
              cacheTtl: surfPrep.cacheTtl,
              messages: surfIsApi ? msgs : null,
            },
          } : {}),
        });
        let reply = await call(member, brief, actualTurn, sec, mkOpts(liveResumeId, liveApiMessages));
        if (!reply.ok && isFirstCall && surfPrep.isDelta && surfIsCli && liveResumeId && !['login', 'limit', 'aborted', 'timeout', 'refusal'].includes(reply.error)) {
          const remSec = Math.floor(Math.min(sec, (recvAt + DEADLINE_SEC * 1000 - Date.now()) / 1000 - 3));
          if (remSec >= 8) {
            recoveredFresh = true;
            liveResumeId = '';
            liveApiMessages = [];
            baseTurn = surfPrep.rebuildFreshBaseline();
            actualTurn = baseTurn;
            lastSentChars = actualTurn.length;
            reply = await call(member, brief, actualTurn, remSec, mkOpts('', []));
          }
        }
        if (reply.ok) {
          recent?.delivered();
          if (reply.session_id) liveResumeId = reply.session_id;
          if (surfIsApi) {
            liveApiMessages = [
              ...liveApiMessages,
              { role: 'user', content: actualTurn },
              {
                role: 'assistant',
                content: String(reply.text || '').trim(),
                ...(Array.isArray(reply.raw_parts) && reply.raw_parts.length ? { parts: reply.raw_parts } : {}),
              },
            ];
          }
        }
        return reply;
      } : async (turn, sec) => {
        restorePrefetch = null;   // consumed at the first CLI attempt, including a failed one
        const reply = await call(member, brief, turn, sec, signal ? { signal } : {});
        if (reply.ok) recent?.delivered();
        return reply;
      };
      const protectedNames = [...itemNames.protectedNames(report), ...Object.values(memberNames), ctx?.store.meta().hostName || ''];
      const loop = await recallLoop({
        chat, itemNames, protectedNames, stripStrategy,
        runQueries: (qs, o) => {
          const prevMode = ctx?.baseChestRecallMode;
          if (ctx) ctx.baseChestRecallMode = 'full';
          try {
            return runQueries(ctx, qs, { ...o, ...recent?.queryOptions,
              wantTiles: !aborted() && wantTilesFor(report, member, MEMBERS, { side, signal, game: ctx?.game }) });
          } finally {
            if (ctx) ctx.baseChestRecallMode = prevMode;
          }
        },
        baseTurn, recvAt, ...(stratIn?.syncMs > 0 ? { searchStartAt: recvAt + stratIn.syncMs } : {}), deadlineMs: DEADLINE_SEC * 1000, budget, p90Sec: p90Sec(member), aborted, noSearch, noSearchWhy,
      });
      // ---- past-failure recheck (fail-recheck.mjs): re-asks once when chosen farm/facility work has unshown prior failures.
      const actionSigOf = (ans) => JSON.stringify({ d: ans?.decision || '', g: ans?.goal || null, p: ans?.plan || null });
      const initialStrategySignal = loop.strategySignal || null;
      const initialActionSig = initialStrategySignal ? actionSigOf(loop.answer) : '';
      const shown = failOn ? collectShown({
        world: body.world,
        member,
        reportRefs: A.failRefs,
        reportNoWayChests: A.noWayChests,
        pfRefs: pfFailRefs,
        frontRefs: frontFailRefs,
        carriedRefs: failCarriedRefs,
        rounds: loop.rounds,
      }) : null;
      const fail = failOn ? await failRecheck.run({ loop, chat, itemNames, protectedNames, stripStrategy, baseTurn, budget, recvAt, deadlineMs: DEADLINE_SEC * 1000, p90Sec: p90Sec(member), aborted, shown,
        noPathLive: side.world.noPathLive, peerBaseLive: side.world.peerBaseLive, memberNames, getPeerStores,
        member, world: body.world, key: pk, ctx, reportId: body.report_id, trigger: trig, hostName: ctx?.store.meta().hostName || '' }) : null;
      // ---- Opus memo recall-condition recheck (strategy-watch.mjs): re-asks once when chosen action/target/place matches an active memo watch.
      const watchSessionTag = surfOn && surfPrep
        ? (recoveredFresh ? surfPrep.recoverySessionTag : surfPrep.sessionTag)
        : `oneshot:${crypto.randomUUID()}`;
      const runWatchOnce = (turnSeed) => strategyWatch.run({
        loop, chat, itemNames, protectedNames, stripStrategy,
        baseTurn: turnSeed, budget,
        recvAt, deadlineMs: DEADLINE_SEC * 1000, p90Sec: p90Sec(member), aborted,
        world: body.world, member, key: pk, ctx, report, reportId: body.report_id, goalRev: body.goal_rev,
        currentGoalId: stratIn?.briefId || null, sessionTag: watchSessionTag,
        memberNames, hostName: ctx?.store.meta().hostName || '',
      });
      let watchRes = (stratIn?.active && strategyWatch)
        ? await runWatchOnce(fail?.facts ? `${baseTurn}\n${fail.facts}` : baseTurn)
        : null;
      // ---- role check (role-check.mjs): checks standing additions and may re-ask once inside this decision. Never throws.
      const postWatchBaseTurn = [baseTurn, fail?.facts, watchRes?.followUp].filter(Boolean).join('\n');
      const role = (!stratIn?.active && lastingOn && roleCheck?.on()) ? await roleCheck.run({ loop, chat, itemNames, protectedNames, stripStrategy, baseTurn: postWatchBaseTurn, budget, recvAt, deadlineMs: DEADLINE_SEC * 1000, p90Sec: p90Sec(member), aborted, signal,
        member, name: MEMBERS[member].name, world: body.world, key: pk, report, side, reportId: body.report_id, hostName: ctx?.store.meta().hostName || '' }) : null;
      if (!loop.strategySignal && initialStrategySignal && actionSigOf(loop.answer) === initialActionSig) {
        loop.strategySignal = initialStrategySignal;
      }
      // ---- after the loop: latency, prefetch, answer validation (protocol.mjs shape/cliErr)
      for (const c of loop.calls) if (c.ok && c.ms) lat[member].push(c.ms);
      const r = loop.last || { ok: false, text: '', ms: 0, detail: loop.detail || '' };
      const answer = loop.answer || null;
      const lastingFields = lasting && answer ? lasting.take(answer) : null;   // before shape() and the envelope: never to the mod
      if (stratIn?.active && lasting && loop.raw && typeof loop.raw === 'object') lasting.take(loop.raw);
      const countIsDropped = [];   // count_is and invalid maintain.where values stripped by shape() (logged; answer is kept)
      const shapeDrops = [...(loop.nameDrops || [])];
      const bad = loop.error ? null : (loop.nameError || shape(answer, countIsDropped, shapeDrops));
      if (selector && answer) { try { selector.note(pk, answer); } catch { /* never fails a decision */ } }   // after shape(): normalized goal kinds bring their usage sections with the next reports
      const error = loop.error === 'cli' ? cliErr(r.detail || '', r.error) : loop.error ? loop.error : bad ? 'parse' : null;
      if (loop.capHit && error === 'parse') capHitLast.add(pk);
      let usage = usageSum(loop.calls) || r.usage;   // all calls of this decision (each sends the whole prompt again)
      // A reservation or extension belongs to the same numbered answer the game expects.
      const matches = (n, expected) => Number.isInteger(expected) && (n === expected || (typeof n === 'string' && /^[-+]?\d+$/.test(n.trim()) && Number(n) === expected));
      const accepted = !error && !aborted() && matches(answer?.for?.report, body.report_id) && matches(answer?.for?.goal_rev, body.goal_rev);
      recent?.finish(accepted ? loop.recallKeep : []);
      // Freeze prefetch queries to current tile, play time, and wall clock (when memTime is enabled) for the next decision.
      if (accepted && cfg.recall && ctx && !recent?.retry && loop.prefetch?.length) prefetches.put(pk, freezeQueries(loop.prefetch, { tile: ctx.tile, play: ctx.play, ...(ctx.memTime === true ? { realNow: (ctx.recvAt > 0 ? ctx.recvAt : Date.now()) / 1000 } : {}) }));
      // Apply lasting fields on accepted replies and mark shown lasting notes once any CLI call succeeded.
      let lastingLog, lastingApplied = null;
      if (lastingOn) {
        if (stratIn?.active) {
          lastingLog = { shown: false, managed_by: 'strategy' };
        } else {
          lastingLog = { ...(lastingIn?.log || { shown: false }) };
          try {
            if (lastingIn?.block && loop.calls.some((c) => c.ok)) lasting.shown(pk);
            if (!error && lastingFields && !aborted()) Object.assign(lastingLog, lastingApplied = lasting.apply({ world: body.world, member, key: pk, fields: lastingFields, report, side, reportId: body.report_id, trigger: trig, hostName: ctx?.store.meta().hostName || '', nowSec: recvAt / 1000, say: typeof answer?.say === 'string' && !!answer.say.trim() }));
          } catch (e) { lastingLog.error = String(e?.message || e).slice(0, 200); }
        }
      }
      const roleLog = role ? role.done(lastingApplied, !error && !aborted()) : undefined;   // after the apply: the check kept on what stayed, the log line
      const failLog = fail ? fail.done(!error && !aborted()) : undefined;   // the past-failure line (whether the answer went to the mod)
      const watchLog = watchRes?.log?.matched?.length ? watchRes.log : undefined;
      let surfLog;
      if (surfOn && surfPrep) {
        try {
          const reaskNoTime = Boolean(failLog?.not_asked === 'no_time' || watchLog?.not_asked === 'no_time' || roleLog?.not_asked === 'no_time');
          const reaskFellBack = !!((failLog?.reasked && !failLog?.reask_ok) || (watchLog?.reasked && !watchLog?.reask_ok) || watchLog?.not_asked === 'no_time' || (roleLog?.reasked && !roleLog?.reask_ok));
          const reaskSayDiscarded = Boolean(watchLog?.say_discarded && (!watchLog?.reask_ok || watchLog?.not_asked === 'no_time'));
          const anyCallFailed = loop.calls.some((c) => !c.ok);
          const latestCallWithUsage = [...loop.calls].reverse().find((c) => c.usage)?.usage || r.usage || null;
          surfLog = surface.finishTurn(surfPrep, {
            ok: !error && !aborted(),
            accepted,
            answer,
            cliSessionId: liveResumeId,
            apiMessages: liveApiMessages,
            lastCallUsage: latestCallWithUsage,
            recoveredFresh,
            anyCallFailed,
            reaskFellBackToFirst: reaskFellBack,
            reaskNoTime,
            reaskSayDiscarded,
            peerFailRecheckShown: !!fail?.peerAsked || String(blk.failCarried || '').includes('지난 동료 실패 사실'),
            aborted: aborted(),
            report: body,
          });
          if (surfLog?.delta_cost_usd != null && usage && typeof usage.cost_usd === 'number') {
            usage = { ...usage, session_cost_usd: latestCallWithUsage?.cost_usd, cost_usd: surfLog.delta_cost_usd };
          }
        } catch (e) {
          console.error(`surface.finishTurn: ${String(e?.message || e).slice(0, 200)}`);
        }
      }
      if (strategy?.on(member)) {
        try {
          strategy.afterPlan({ body, ctx, side, recallRounds: loop.rounds, member, memberName: MEMBERS[member].name, recvAt, accepted, answer, strategySignal: loop.strategySignal || null, stratId: stratIn?.briefId || null, stratVersion: stratIn?.version || null, lastingApplied });
        } catch (e) { console.error(`strategy.afterPlan: ${String(e?.message || e).slice(0, 200)}`); }
      }
      const totalMs = Date.now() - recvAt;
      const lastTurnChars = surfOn ? lastSentChars : (loop.calls.length ? loop.calls[loop.calls.length - 1].chars : baseTurn.length);
      // ---- the reply (protocol.mjs) and the logs
      const memdbNote = ctx?.memdbNote ? `[기억] ${MEMBERS[member].name}: ${ctx.memdbNote}` : undefined;   // memSqlRead state-change notice (on mode only)
      const shapeDropped = !error ? dropsText(shapeDrops) : undefined;   // capped at 8 lines + '외 n개' by dropsText()
      const out = envelope({ error, member, cli, r, totalMs, body, answer, bad, loop, brief, lastTurnChars, usage, index, pfUsed, memdbNote, shapeDropped });
      // The envelope normally echoes the CLI's original text, even on a parse error.
      const rawHasExtra = loop.recallKeep != null || String(r.text || '').includes('recall_keep')
        || Boolean(stratIn?.active && lastingFields != null)
        || (stripStrategy && (loop.strategySignal != null || /"(?:strategy_align|strategy_signal|strategy_note)"/.test(String(r.text || ''))));
      if (rawHasExtra) out.raw = loop.raw ? JSON.stringify(loop.raw).slice(0, 1500) : '';
      if (memdbNote) ctx.memdbSent?.(!aborted());   // keep the notice for the next decision if the mod closed the connection
      log({ member, cli, model: r.model, ms: totalMs, ok: out.ok, error, world: body.world, report_id: body.report_id, goal_rev: body.goal_rev, trigger: trig,
        turn_chars: out.turn_chars, prompt_chars: out.prompt_chars, answer_chars: out.answer_chars, sys_chars: brief.length, sys_hash: sysHash, usage,
        item_names: itemNames.enabled ? { call_idx: error ? null : loop.callIdx ?? null, raw: loop.raw, drops: loop.nameDrops?.length || 0, error: loop.nameError || undefined } : undefined,
        rounds: loop.rounds.length, recall: loop.rounds.map((x, i) => ({ round: i + 1, queries: x.log, ms: x.ms })), calls: loop.calls, prefetch_used: !!pfUsed, front: frontLog ? { need: frontLog.need, why: frontLog.why, queries: frontLog.queries, inject_chars: frontLog.inject_chars, ms: frontLog.total_ms, err: frontLog.query_gen_err || frontLog.gate_err || frontLog.error, mode: frontLog.mode, fallback: frontLog.fallback, parallel_drop: frontLog.parallel_drop } : undefined,
        index_chars: index.length, select: sel ? sel.log : { on: false, error: selErr || undefined }, total_ms: totalMs, deadline_hit: loop.deadlineHit, cap_hit: loop.capHit, no_search: noSearch, mem_note: memNote || undefined, mem_src: ctx?.memSrc, count_is_dropped: countIsDropped.some((x) => !x.field) ? countIsDropped.filter((x) => !x.field) : undefined, maintain_where_dropped: countIsDropped.some((x) => x.field === 'where') ? countIsDropped.filter((x) => x.field === 'where') : undefined, shape_dropped: shapeDropped,
        answer: answer && { decision: answer.decision, goal: answer.goal, plan: answer.plan, order: answer.order, orders: answer.orders, problem: answer.problem, say: answer.say, step: answer.step, extra: answer.extra, avoid: answer.avoid, base: answer.base, plan_pref: answer.plan_pref, farm_plan: answer.farm_plan, about: answer.about, help: answer.help, valuable: answer.valuable, lock: answer.lock, gear: answer.gear, gone: answer.gone, coop: answer.coop }, prefetch: loop.prefetch || undefined,
        ...(lastJoinLog ? { last_join: lastJoinLog } : {}), ...(memTime === true ? { mem_time: true } : {}), ...(lastingLog ? { lasting: lastingLog } : {}), ...(roleLog ? { role_check: roleLog } : {}), ...(failLog ? { fail_recheck: failLog } : {}), ...(watchLog ? { strategy_watch: watchLog } : {}), ...(stratIn?.active ? { strategy: { brief_id: stratIn.briefId, brief_rev: stratIn.briefRev, ...(stratIn.syncMs ? { sync_ms: stratIn.syncMs } : {}), ...(loop.strategySignal ? { align: loop.strategySignal.align, signal: loop.strategySignal.signal } : {}) } } : {}), ...(surfLog ? { surface: surfLog } : {}), ...(r.detail_raw ? { detail_raw: r.detail_raw } : {}) });
      if (nsLine) nsobs.write(nsLine, { loop, answer, error });
      if (loop.rounds.length || pfUsed || index) recallLog({ member, world: body.world, report_id: body.report_id, index, prefetched: pfUsed ? prefetched : undefined,
        rounds: loop.rounds.map((x) => ({ request: x.request, why: x.why, result: x.result })), prefetch: loop.prefetch || undefined });
      return { status: 200, out };
    } finally {
      restorePrefetch?.();   // ended before any CLI attempt, preserving the original reservation timestamp
      busy.delete(member);
    }
  };
}
