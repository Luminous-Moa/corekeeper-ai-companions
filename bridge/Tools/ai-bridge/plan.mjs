import { PRECISION_TACTIC_BRIEF_TAIL, appendPrecisionTacticBrief, stripPrecisionTacticReport } from './precision-tactic.mjs';
// plan.mjs — executes one POST /v1/plan decision: reserve member (busy) → preflight → validate side facts once →
// memory context → front → strategy → what lasts, the join-end hint, carried failures → what the front read and the prefetch →
// assemble → recallLoop → failRecheck → roleCheck →
// protocol envelope → logs. Reply keys live in protocol.mjs; member checks in preflight.mjs; server/CLIs in bridge.mjs.
// Per-member decision memory (prefetch) lives inside createPlan().
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { createMemoryOpener, extractJoinBoundary, runQueries, freezeQueries, linksFollow, isSpatialOn } from './memory.mjs';
import { wantTilesFor } from './front.mjs';
import { recallLoop, roomChars, PrefetchStore, usageSum } from './recall-loop.mjs';
import { RecentGameStore } from './recent-game.mjs';
import { assemble, applyOneShotStrategy as applyOneShotStrategyBlock } from './assemble.mjs';
import { createItemNames } from './item-names.mjs';
import { collectShown } from './fail-recheck.mjs';
import { createStrategyWatch } from './strategy-watch.mjs';
import { renderBearingFactLine } from './explore-dir.mjs';
import { surfaceAssistantMessage, updateMoveTrack } from './surface-multiturn.mjs';
import { asOfSec, readSideBundle } from './select.mjs';
import { viewForCall } from './select-retrieve.mjs';
import { baseChestKeysOf } from './stock.mjs';
import { isSlim, slimBrief } from './select-brief.mjs';
import { shape as shapeAnswer, dropsText, cliErr, envelope, errUnknownMember, errBusy, errSpawn, errLogin, errAuth } from './protocol.mjs';

const WORLD_RE = /^[0-9a-f]{32}$/;

// deps from bridge.mjs: member table and config, call(member, brief, turn, opts) LLM layer, game graph, brief builder,
// busy set (shared with health), preflight.check and logs. A decision has no time limit: it ends with its answer, a failed
// call, or the mod closing the connection (aborted / signal).
// selector (select.mjs, optional): prompt selection via assemble.mjs before reportTurn; promptDump(o): prompt dump hook.
// lastJoin (optional): {on(), maxGapHours()} — includes join-end records in the memory's rows and adds lastjoin.mjs block.
// nsobs (nonspeech-observe.mjs, optional): non-speech observation logging when enabled.
// memRead (optional): memSqlRead {mode(), compare(), logsDir, state} — off uses files; shadow/on routes via memsql-read.mjs.
// lasting (lasting.mjs, optional): appends lasting block to turn and extracts standing/direction/project/project_why out of
// answers before protocol validation (never forwarded to the mod).
// roleCheck (role-check.mjs, optional; needs lasting): checks standing additions and may re-ask once inside the decision.
// failRecheck (fail-recheck.mjs, optional): checks set answers against prior failed farm/facility work and may re-ask once
// before roleCheck; carries unasked facts into the member's next turn.
// memTime (optional): true enables wall-clock time formatting (ctx.memTime) and logs mem_time: true.
// sceneRecord (scene-record.mjs, optional): records raw body, memory cut, blocks, and built prompt to logs/scenes/.
export function createPlan({ llm = null, MEMBERS, cfg, call, game, briefFor, busy, preflight, log, recallLog, selector = null, promptDump = null, front = null, lastJoin = null, nsobs = null, memRead = null, memTime = false, lasting = null, roleCheck = null, failRecheck = null, strategy = null, hub = null, surface = null, sceneRecord = null, onSideWarnings = null, multiMember = undefined }) {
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
  const strategyWatch = strategy ? createStrategyWatch({ strategy, game }) : null;
  const oneShotMoveTracks = new Map();
  let nextPlanReqSeq = 0;

  return async function plan(rawBody, recvAt = Date.now(), aborted = () => false, signal = null) {
    const member = rawBody.member || 'claude';
    if (!Object.hasOwn(MEMBERS, member)) return errUnknownMember(MEMBERS);
    if (busy.has(member)) return errBusy();
    busy.add(member);   // reserved before the checks, so a second report of the same member waits (409)
    const reqSeq = ++nextPlanReqSeq;
    let restorePrefetch;
    try {
      // ---- preflight (preflight.mjs): login, subscription, usage
      await llm?.refreshSecretsIfChanged?.();
      const ptReady = Boolean(llm?.status?.('role:precisionTactic')?.ready);
      const cleanReport = ptReady ? rawBody.report : stripPrecisionTacticReport(rawBody.report);
      const body = cleanReport === rawBody.report ? rawBody : { ...rawBody, report: cleanReport };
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
      let ctx = null, pfUsed = null, memNote = '';
      const blk = {};   // the prefetched blocks one by one (pf, front, lastjoin and its inputs, failCarried) for assemble and the scene record
      const pk = `${body.world}/${member}`;
      // Read joinEnd once per call; openMemory rebuilds the incremental index when joinEnd changes.
      const joinEnd = !!lastJoin?.on();
      const worldValid = WORLD_RE.test(String(body.world || ''));
      if (worldValid) {
        try {
          linksFollow(true);   // spatial, text and heard links, unless AI_MEMGRAPH_LINKS sets them
          ctx = openMemory({ root: cfg.aiPlayers, world: body.world, member, game, report, side, recvAt, joinEnd,
            includeReportView: !!(game && selector?.switches().facts), reportId: body.report_id });
          if (ctx && typeof ctx.then === 'function') ctx = await ctx;   // memSqlRead shadow/on returns a Promise
          if (memTime === true && ctx) ctx.memTime = true;
          if (ctx) { ctx.baseChests = baseChestKeysOf(side.stock); ctx.stock = side.stock; }
        } catch (e) { ctx = null; memNote = `memory: ${String(e.message || e).slice(0, 120)}`; }
      } else memNote = 'memory: world id not usable';
      const trig = report.wake?.trigger;
      const noSearch = !cfg.recall || !ctx;
      const numbered = Number.isSafeInteger(body.report_id) && Number.isSafeInteger(body.goal_rev);
      const recent = numbered && worldValid ? recentGame.begin(pk, body, noSearch ? null : ctx) : null;
      if (recent?.restart) prefetches.take(pk);
      const pf = !noSearch && !recent?.retry ? prefetches.take(pk) : null;
      if (pf) restorePrefetch = () => prefetches.giveBack(pk, pf);
      // ---- memory front (front.mjs): reads the memory for the host's words before the member's call; its block is placed below
      let fr = null;
      if (front?.on()) {
        if (ctx && !aborted()) fr = await front.run({ member, name: MEMBERS[member].name, world: body.world, reportId: body.report_id, ctx, report, side, itemNames, recallOk: !noSearch, signal });
        else front.skip({ member, world: body.world, reportId: body.report_id, report, side, why: !ctx ? (memNote || 'no memory context') : 'aborted' });
      }
      const noSearchWhy = !cfg.recall ? '기억 찾아보기가 꺼져 있다' : '이번에는 기억을 읽을 수 없다';
      const searchNote = noSearch ? `이번 판단에는 기억 찾아보기(recall)를 쓸 수 없다(${noSearchWhy}).` : '';
      // ---- upper strategy (strategy.mjs, optional): off by default; reads latest brief or runs once on initial auto_on.
      let stratIn = null;
      if (strategy?.on(member)) {
        try {
          stratIn = await strategy.beforePlan({ body, ctx, side, member, memberName: MEMBERS[member].name, recvAt, signal });
        } catch (e) {
          console.error(`strategy.beforePlan: ${String(e?.message || e).slice(0, 200)}`);
          stratIn = null;
        }
      }
      // ---- the conversation this call goes into (surface-multiturn.mjs)
      let surfOn = !!(surface?.on(member, MEMBERS[member].way) && worldValid);
      if (!surfOn) surface?.noteOffCall?.(body.world, member);
      const join = extractJoinBoundary(ctx?.store);
      const prevMoveTrackInMem = worldValid ? (oneShotMoveTracks.get(pk) || null) : null;
      const surfArgs = surfOn ? { precisionTacticReady: ptReady, body, member, memberName: MEMBERS[member].name, way: MEMBERS[member].way, sw: selector ? selector.switches() : { cut: false, facts: false }, itemNames, stock: side.stock, goal: side.goal, externalMoveTrack: prevMoveTrackInMem, stratIn, joinSess: join.joinSess, sessionEndId: join.sessionEndId ?? 0 } : null;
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
      // ---- what the front read and what the last answer reserved, as much as fits in that conversation beside what else this turn holds
      const surfaceLastingBlock = stratIn?.active ? '' : (lastingIn?.block || '');
      const surfaceTurn = (o) => surface.prepareTurn({ ...surfArgs, hostName: ctx?.store.meta().hostName || '', nowSec: asOfSec(body, recvAt), searchNote, lasting: surfaceLastingBlock, ...o });
      let pfFailRefs = [], frontFailRefs = [], room = Infinity;
      if (fr || pf) {
        let held = { tokens: 0, chars: briefOf().length + JSON.stringify(report).length };
        if (surfOn) try { const p = surfaceTurn({ prefetched: [blk.lastjoin, blk.failCarried].filter(Boolean).join('\n\n') }); held = { tokens: p.held.tokens, chars: p.held.chars + p.turn.length }; } catch { /* the turn itself meets the same error and says it */ }
        room = roomChars(held.tokens, held.chars);
      }
      if (fr) ({ block: blk.front, failRefs: frontFailRefs } = fr.place(room));
      if (pf) {
        const r = runQueries(ctx, pf.queries, { ...recent?.queryOptions, room: Math.max(0, room - (blk.front || '').length) });
        blk.pf = `prefetched (지난 판단 ${Math.round((Date.now() - pf.atMs) / 60000)}분 전에 미리 찾음: ${pf.queries.map((q) => q?.q).join(', ')}, 그 답은 적용 여부 모름)\n${r.text}`;
        pfFailRefs = Array.isArray(r.failRefs) ? r.failRefs : [];
        pfUsed = { queries: pf.queries, log: r.log };
      }
      blk.recentGame = recent?.display() || '';
      // ---- prompt selection and first turn assembly (assemble.mjs): keeps brief fixed as system prompt and puts varying parts at the turn head.
      const canRecall = !noSearch && isSpatialOn();
      const callMultiMember = resolveMultiMember(body, worldValid);
      const computeOneShotMoveLine = () => {
        const moveRes = updateMoveTrack(worldValid ? (oneShotMoveTracks.get(pk) || null) : null, {
          report,
          stock: side.stock,
          goal: side.goal,
          goalRev: body.goal_rev,
          joinSess: join.joinSess,
          sessionEndId: join.sessionEndId ?? 0,
        });
        if (worldValid) oneShotMoveTracks.set(pk, moveRes.nextTrack);
        return moveRes.line || '';
      };
      const computeOneShotBearing = () => renderBearingFactLine({
        report,
        stock: side.stock,
        goal: side.goal,
        stratBrief: stratIn?.active ? (stratIn.brief || null) : null,
      });
      let effectiveResultChain = surfOn
        ? resultChain
        : [resultChain, computeOneShotMoveLine()].filter(Boolean).join('\n');
      if (!surfOn) blk.bearing = computeOneShotBearing();
      const runAssemble = (rc) => assemble(
        { selector, body, itemNames, brief: briefOf(), searchNote, ...((stratIn?.block && !stratIn?.active) ? { strategy: stratIn.block } : {}), lasting: surfaceLastingBlock, resultChain: rc, blocks: blk },
        { pk, report, view: ctx?.view || null, name: MEMBERS[member].name, hostName: ctx?.store.meta().hostName || '', recall: !noSearch, canRecall, mem: ctx, nowSec: asOfSec(body, recvAt), side, multiMember: callMultiMember },
      );
      let A = runAssemble(effectiveResultChain);
      let { sel, selErr, turnBody, facts, prefetched } = A;
      const applyOneShotStrategy = (b, t) => {
        if (!stratIn?.active) return [b, t];
        const pNames = new Set([...itemNames.protectedNames(report), ...Object.values(memberNames), ctx?.store.meta().hostName || ''].filter(Boolean));
        const res = applyOneShotStrategyBlock({ brief: b, turn: t, strategy: stratIn.block || '', systemTail: stratIn.systemTail || '', itemNames, protectedNames: pNames });
        return [res.brief, res.turn];
      };
      let [brief, baseTurn] = surfOn ? [A.brief, A.turn] : applyOneShotStrategy(A.brief, A.turn);
      let surfPrep = null;
      if (surfOn) {
        try {
          surfPrep = surfaceTurn({ cutForced: sel?.search?.forced || new Map(), prefetched, facts });
          if (worldValid && surfPrep?.moveTrack) oneShotMoveTracks.set(pk, surfPrep.moveTrack);
          brief = surfPrep.system;
          baseTurn = surfPrep.turn;
        } catch (e) {
          console.error(`surface.prepareTurn fallback to one-shot: ${String(e?.message || e).slice(0, 200)}`);
          surface?.noteOffCall?.(body.world, member);
          surfOn = false;
          surfPrep = null;
          effectiveResultChain = [resultChain, computeOneShotMoveLine()].filter(Boolean).join('\n');
          blk.bearing = computeOneShotBearing();
          A = runAssemble(effectiveResultChain);
          ({ sel, selErr, turnBody, facts, prefetched } = A);
          [brief, baseTurn] = applyOneShotStrategy(A.brief, A.turn);
        }
      }
      if (!surfOn) brief = appendPrecisionTacticBrief(brief, ptReady);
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
          const nsIn = { member, world: body.world, reportId: body.report_id, goalRev: body.goal_rev, report, sentReport: turnBody.report || {}, facts, prefetched, search: sel ? sel.search : null, selLog: sel ? sel.log : null, baseTurn, ctx, nowSec: recvAt / 1000 };
          if (ctx) { await nsobs.prepare(); nsLine = nsobs.judge(nsIn); } else nsLine = nsobs.skipLine(nsIn, memNote || 'no memory context');
        } catch { nsLine = null; }
      }
      const sysHash = crypto.createHash('sha256').update(brief).digest('hex').slice(0, 8);   // system prompt cache fingerprint
      if (promptDump) { try { promptDump({ member, world: body.world, report_id: body.report_id, trigger: trig, brief, turn: baseTurn, sys_hash: sysHash, select: sel ? sel.log : { on: false, error: selErr || undefined } }); } catch { /* the dump never stops a decision */ } }
      if (sceneRecord?.on()) {
        try {
          sceneRecord.write({ body, recvAt, member, name: MEMBERS[member].name, ctx, joinEnd, memTime: memTime === true,
            select: { on: !!sel, error: selErr || undefined, switches: sel ? sel.log.switches : selector?.switches() || null, recall: !noSearch, canRecall, multiMember: callMultiMember, hostName: ctx?.store.meta().hostName || '', log: sel ? sel.log : null },
            blocks: { ...blk, searchNote, ...(ptReady ? { precision_system_tail: PRECISION_TACTIC_BRIEF_TAIL } : {}), ...(stratIn?.block ? { strategy: stratIn.block } : {}), ...(stratIn?.systemTail ? { strategy_system_tail: stratIn.systemTail } : {}), lasting: surfaceLastingBlock, resultChain: effectiveResultChain },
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
      const chat = surfOn ? async (turn, meta = {}) => {
        restorePrefetch = null;
        const isFirstCall = surfCallCount === 0;
        surfCallCount++;
        let actualTurn = (!isFirstCall && meta?.followUp) || turn;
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
        let reply = await call(member, brief, actualTurn, mkOpts(liveResumeId, liveApiMessages));
        if (!reply.ok && isFirstCall && surfPrep.isDelta && surfIsCli && liveResumeId && !['login', 'limit', 'aborted', 'timeout', 'refusal'].includes(reply.error)) {
          recoveredFresh = true;
          liveResumeId = '';
          liveApiMessages = [];
          const tail = turn.slice(baseTurn.length);   // what the loop put after the first turn
          baseTurn = surfPrep.rebuildFreshBaseline();
          actualTurn = baseTurn + tail;
          lastSentChars = actualTurn.length;
          reply = await call(member, brief, actualTurn, mkOpts('', []));
        }
        if (reply.ok) {
          recent?.delivered();
          if (reply.session_id) liveResumeId = reply.session_id;
          if (surfIsApi) {
            liveApiMessages = [
              ...liveApiMessages,
              { role: 'user', content: actualTurn },
              surfaceAssistantMessage(reply, ptReady),
            ];
          }
        }
        return reply;
      } : async (turn) => {
        restorePrefetch = null;   // consumed at the first CLI attempt, including a failed one
        const reply = await call(member, brief, turn, signal ? { signal } : {});
        if (reply.ok) recent?.delivered();
        return reply;
      };
      const protectedNames = [...itemNames.protectedNames(report), ...Object.values(memberNames), ctx?.store.meta().hostName || ''];
      const loop = await recallLoop({
        chat, itemNames, protectedNames, stripStrategy,
        runQueries: (qs, o) => {
          return runQueries(ctx, qs, { ...o, ...recent?.queryOptions,
            wantTiles: !aborted() && wantTilesFor(report, member, MEMBERS, { side, signal, game: ctx?.game }) });
        },
        baseTurn, held: surfPrep?.held || { tokens: 0, chars: brief.length }, aborted, noSearch, noSearchWhy,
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
      const fail = failOn ? await failRecheck.run({ loop, chat, itemNames, protectedNames, stripStrategy, baseTurn, aborted, shown,
        noPathLive: side.world.noPathLive, peerBaseLive: side.world.peerBaseLive, memberNames, getPeerStores,
        member, world: body.world, key: pk, ctx, reportId: body.report_id, trigger: trig, hostName: ctx?.store.meta().hostName || '' }) : null;
      // ---- Opus memo recall-condition recheck (strategy-watch.mjs): re-asks once when chosen action/target/place matches an active memo watch.
      const watchSessionTag = surfOn && surfPrep
        ? (recoveredFresh ? surfPrep.recoverySessionTag : surfPrep.sessionTag)
        : `oneshot:${crypto.randomUUID()}`;
      const runWatchOnce = (turnSeed) => strategyWatch.run({
        loop, chat, itemNames, protectedNames, stripStrategy,
        baseTurn: turnSeed,
        aborted,
        world: body.world, member, key: pk, ctx, report, reportId: body.report_id, goalRev: body.goal_rev,
        currentGoalId: stratIn?.briefId || null, sessionTag: watchSessionTag,
        memberNames, hostName: ctx?.store.meta().hostName || '',
      });
      let watchRes = (stratIn?.active && strategyWatch)
        ? await runWatchOnce(fail?.facts ? `${baseTurn}\n${fail.facts}` : baseTurn)
        : null;
      // ---- role check (role-check.mjs): checks standing additions and may re-ask once inside this decision. Never throws.
      const postWatchBaseTurn = [baseTurn, fail?.facts, watchRes?.followUp].filter(Boolean).join('\n');
      const role = (!stratIn?.active && lastingOn && roleCheck?.on()) ? await roleCheck.run({ loop, chat, itemNames, protectedNames, stripStrategy, baseTurn: postWatchBaseTurn, aborted, signal,
        member, name: MEMBERS[member].name, world: body.world, key: pk, report, side, reportId: body.report_id, hostName: ctx?.store.meta().hostName || '' }) : null;
      if (!loop.strategySignal && initialStrategySignal && actionSigOf(loop.answer) === initialActionSig) {
        loop.strategySignal = initialStrategySignal;
      }
      // ---- after the loop: prefetch, answer validation (protocol.mjs shape/cliErr)
      const r = loop.last || { ok: false, text: '', ms: 0, detail: loop.detail || '' };
      const answer = loop.answer || null;
      const hideTactic = !ptReady && (loop.raw?.tactic !== undefined || /"tactic"\s*:/.test(r.text || ''));
      if (hideTactic && loop.raw) delete loop.raw.tactic;
      const lastingFields = lasting && answer ? lasting.take(answer) : null;   // before shape() and the envelope: never to the mod
      if (stratIn?.active && lasting && loop.raw && typeof loop.raw === 'object') lasting.take(loop.raw);
      const countIsDropped = [];   // count_is and invalid maintain.where / explore angle values stripped by shape() (logged; answer is kept)
      const shapeDrops = [...(loop.nameDrops || [])];
      const shape = (ans, warnings, dropped) => shapeAnswer(ans, warnings, dropped, { precisionTacticReady: ptReady });
      const bad = loop.error ? null : (loop.nameError || shape(answer, countIsDropped, shapeDrops));
      if (selector && answer) { try { selector.note(pk, answer); } catch { /* never fails a decision */ } }   // after shape(): normalized goal kinds bring their usage sections with the next reports
      const error = loop.error === 'cli' ? cliErr(r.detail || '', r.error) : loop.error ? loop.error : bad ? 'parse' : null;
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
            if (accepted && lastingFields) Object.assign(lastingLog, lastingApplied = lasting.apply({ world: body.world, member, key: pk, fields: lastingFields, report, side, reportId: body.report_id, trigger: trig, hostName: ctx?.store.meta().hostName || '', nowSec: recvAt / 1000, say: typeof answer?.say === 'string' && !!answer.say.trim() }));
          } catch (e) { lastingLog.error = String(e?.message || e).slice(0, 200); }
        }
      }
      const roleLog = role ? role.done(lastingApplied, !error && !aborted()) : undefined;   // after the apply: the check kept on what stayed, the log line
      const failLog = fail ? fail.done(!error && !aborted()) : undefined;   // the past-failure line (whether the answer went to the mod)
      const watchLog = (watchRes?.log?.matched?.length || watchRes?.log?.cooldown_skipped?.length) ? watchRes.log : undefined;
      let surfLog;
      if (surfOn && surfPrep) {
        try {
          const reaskFellBack = !!((failLog?.reasked && !failLog?.reask_ok) || (watchLog?.reasked && !watchLog?.reask_ok) || (roleLog?.reasked && !roleLog?.reask_ok));
          const reaskSayDiscarded = Boolean(watchLog?.say_discarded && !watchLog?.reask_ok);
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
          strategy.afterPlan({ body, rawReport: rawBody.report, ctx, side, recallRounds: loop.rounds, member, memberName: MEMBERS[member].name, recvAt, accepted, answer, strategySignal: loop.strategySignal || null, stratId: stratIn?.briefId || null, stratVersion: stratIn?.version || null, lastingApplied, watchLog: watchLog || null });
        } catch (e) { console.error(`strategy.afterPlan: ${String(e?.message || e).slice(0, 200)}`); }
      }
      if (hub && worldValid) {
        try {
          hub.afterPlan({ world: body.world, member, body, report, side, recvAt, reqSeq });
        } catch (e) { console.error(`hub.afterPlan: ${String(e?.message || e).slice(0, 200)}`); }
      }
      const totalMs = Date.now() - recvAt;
      const lastTurnChars = surfOn ? lastSentChars : (loop.calls.length ? loop.calls[loop.calls.length - 1].chars : baseTurn.length);
      // ---- the reply (protocol.mjs) and the logs
      const memdbNote = ctx?.memdbNote ? `[기억] ${MEMBERS[member].name}: ${ctx.memdbNote}` : undefined;   // memSqlRead state-change notice (on mode only)
      const shapeDropped = !error ? dropsText(shapeDrops) : undefined;   // capped at 8 lines + '외 n개' by dropsText()
      let deep = null;
      try { deep = strategy?.deepReply({ world: body.world, member, applied: side.gear?.deep?.applied ?? 0, retreatApplied: side.goal?.retreat_deep?.applied ?? 0 }) ?? null; } catch (e) { console.error(`strategy.deepReply: ${String(e?.message || e).slice(0, 200)}`); }
      let hubOut = null;
      try { hubOut = hub?.hubReply({ world: body.world, appliedRev: side.world?.hub?.appliedRev ?? -1, farmApplied: side.world?.farm?.deep?.applied ?? 0 }) ?? null; } catch (e) { console.error(`hub.hubReply: ${String(e?.message || e).slice(0, 200)}`); }
      const out = envelope({ error, member, cli, r, totalMs, body, answer, bad, loop, brief, lastTurnChars, usage, pfUsed, memdbNote, shapeDropped, deep, hub: hubOut });
      if (ptReady) out.precision_tactic = true;
      // The envelope normally echoes the CLI's original text, even on a parse error.
      const rawHasExtra = loop.recallKeep != null || String(r.text || '').includes('recall_keep')
        || Boolean(stratIn?.active && lastingFields != null)
        || (stripStrategy && (loop.strategySignal != null || /"(?:strategy_align|strategy_signal|strategy_note)"/.test(String(r.text || ''))));
      if (rawHasExtra || hideTactic) out.raw = loop.raw ? JSON.stringify(loop.raw).slice(0, 1500) : '';
      if (memdbNote) ctx.memdbSent?.(!aborted());   // keep the notice for the next decision if the mod closed the connection
      log({ member, cli, model: r.model, ms: totalMs, ok: out.ok, error, world: body.world, report_id: body.report_id, goal_rev: body.goal_rev, trigger: trig,
        turn_chars: out.turn_chars, prompt_chars: out.prompt_chars, answer_chars: out.answer_chars, sys_chars: brief.length, sys_hash: sysHash, usage,
        item_names: itemNames.enabled ? { call_idx: error ? null : loop.callIdx ?? null, raw: loop.raw, drops: loop.nameDrops?.length || 0, error: loop.nameError || undefined } : undefined,
        rounds: loop.rounds.length, recall: loop.rounds.map((x, i) => ({ round: i + 1, queries: x.log, ms: x.ms })), calls: loop.calls, prefetch_used: !!pfUsed, front: fr?.log ? { need: fr.log.need, why: fr.log.why, end: fr.log.end, calls: fr.log.rounds?.length, block_chars: fr.log.block_chars, ms: fr.log.total_ms, err: fr.log.err || fr.log.gate_err, skipped: fr.log.skipped } : undefined,
        select: sel ? sel.log : { on: false, error: selErr || undefined }, total_ms: totalMs, recall_end: loop.end, no_search: noSearch, mem_note: memNote || undefined, mem_src: ctx?.memSrc, count_is_dropped: countIsDropped.some((x) => !x.field) ? countIsDropped.filter((x) => !x.field) : undefined, maintain_where_dropped: countIsDropped.some((x) => x.field === 'where') ? countIsDropped.filter((x) => x.field === 'where') : undefined, angle_dropped: countIsDropped.some((x) => x.field === 'angle') ? countIsDropped.filter((x) => x.field === 'angle') : undefined, shape_dropped: shapeDropped,
        answer: answer && { decision: answer.decision, goal: answer.goal, plan: answer.plan, order: answer.order, orders: answer.orders, problem: answer.problem, say: answer.say, step: answer.step, extra: answer.extra, avoid: answer.avoid, base: answer.base, plan_pref: answer.plan_pref, farm_plan: answer.farm_plan, about: answer.about, help: answer.help, valuable: answer.valuable, lock: answer.lock, hotbar: answer.hotbar, gear: answer.gear, gone: answer.gone, coop: answer.coop, retreat: answer.retreat, tactic: answer.tactic }, prefetch: loop.prefetch || undefined,
        ...(lastJoinLog ? { last_join: lastJoinLog } : {}), ...(memTime === true ? { mem_time: true } : {}), ...(lastingLog ? { lasting: lastingLog } : {}), ...(roleLog ? { role_check: roleLog } : {}), ...(failLog ? { fail_recheck: failLog } : {}), ...(watchLog ? { strategy_watch: watchLog } : {}), ...(stratIn?.active ? { strategy: { brief_id: stratIn.briefId, brief_rev: stratIn.briefRev, ...(stratIn.syncMs ? { sync_ms: stratIn.syncMs } : {}), ...(loop.strategySignal ? { align: loop.strategySignal.align, signal: loop.strategySignal.signal } : {}) } } : {}), ...(surfLog ? { surface: surfLog } : {}), ...(r.detail_raw ? { detail_raw: r.detail_raw } : {}) });
      if (nsLine) nsobs.write(nsLine, { loop, answer, error });
      if (loop.rounds.length || pfUsed) recallLog({ member, world: body.world, report_id: body.report_id, prefetched: pfUsed ? prefetched : undefined,
        rounds: loop.rounds.map((x) => ({ request: x.request, why: x.why, result: x.result })), prefetch: loop.prefetch || undefined });
      return { status: 200, out };
    } finally {
      restorePrefetch?.();   // ended before any CLI attempt, preserving the original reservation timestamp
      busy.delete(member);
    }
  };
}
