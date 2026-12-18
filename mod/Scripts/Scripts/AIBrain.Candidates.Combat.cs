// Retreat choices for the shared non-combat R1 interrupt.
using System.Collections.Generic;
using Unity.Mathematics;

public static partial class AIBrain
{
    private sealed partial class CandBuild
    {
        // crossfill2 검수5 M2: the walking retreat kept open by the home map (a pocket's leg, no old edge leg) — the home map's way, the one the walk
        // takes (RetreatSkill.NextLeg), as the option's route: its tiles, its time; null: the map answers no way now
        static TunnelPlan HomeWayPlan(int2 me, int2 spawn)
        {
            var way = AIHomePath.ReadyWay(me, spawn, 4096, out int total, out bool reached);
            if (way == null || way.Count == 0) return null;
            var p = new TunnelPlan { walkOnly = true, partial = !reached, estRestTiles = reached ? 0 : math.max(0, total - way.Count) };
            foreach (var t in way) p.path.Add(new int2(t.x, t.y));
            return p;
        }

        // 모드성능 S2 (설계 3-② 1): the retreat option's route searches (RetreatOptions: OpenPlanC to the retreat point), measured
        // ahead in steps right before it — the same point and condition read the same way (a point that moved by then is
        // searched there as before)
        public IEnumerable<int> CombatRetreatAhead()
        {
            if (o.enemies.Count == 0) yield break;
            int2 spawn = AIBaseInside.RetreatPoint(server, player, out _, out _);
            bool baseIn = AIBaseInside.InShape(spawn);
            bool meIn = baseIn && AIBaseInside.InShape(me);
            if ((math.distance(o.pos.xz, (float2)spawn) > 4f || baseIn && !meIn) && $"retreat:{spawn.x},{spawn.y}" != curKey)
            {
                if (!HasActiveDangerAtLive(server, player, spawn.x, spawn.y, UnityEngine.Time.realtimeSinceStartup))
                    foreach (var step in AheadRetreat(spawn)) yield return step;   // (검수5 I1: OpenPlanC's, and the walk-only plan when the option asks it)
            }
        }

        // At low health (the step rules' R1 line) with no retreat and no near keep-away offered, an enemy with a way here within
        // the R1 stop (DangerEndTiles) — targeting or not — gets a far keep-away: away from every enemy in view until the nearest is
        // DangerEndTiles off (KeepAwaySkill.FarKey). R1 takes it when the way to the retreat point is shut.
        static readonly StepScriptParams _stepP = new StepScriptParams();
        void CombatAwayFar()
        {
            if (o.enemies.Count == 0 || o.maxHealth <= 0 || o.health > o.maxHealth * _stepP.FleeHpStart) return;
            if (lCombat.Exists(c => c.kind == "retreat" || c.kind == "away") || curKey == KeepAwaySkill.FarKey) return;
            SeenEnemy near = null;
            foreach (var x in o.enemies)
                if (x.dist <= _stepP.DangerEndTiles && !AIEdge.LastAssessedNoWay(x.entity) && !AIApproachRules.IsPassing(x.entity) && (near == null || x.dist < near.dist)) near = x;
            if (near == null) return;
            if (!KeepAwaySkill.PickTile(server, player, KeepAwaySkill.FarDist, out int2 to, out _, out _)) return;
            lCombat.Add(new AICandidate { kind = "away", key = KeepAwaySkill.FarKey, tile = to });
        }

        public void RetreatOptions()
        {
            using (AIFrameProf.S("cand.combat.threat")) AIEdge.ObserveAnyThreat(server, player, o.enemies, Settings().combatRange);
            inCombat = AICombatChoices.On;
            // one keep-away option for the whole fight (away from every enemy in view), whichever enemy is nearest
            if (o.enemies.Count > 0 && o.enemies[0].dist < 4.5f)
            {
                string k = KeepAwaySkill.NearKey;
                if (k != curKey && KeepAwaySkill.PickTile(server, player, 5f, out int2 to, out _, out _))
                    lCombat.Add(new AICandidate { kind = "away", key = k, tile = to });
            }
            if (o.enemies.Count > 0)
            {
                // the retreat point is a walkable tile (AIBaseInside.RetreatPoint) — with the main base's range, inside it (through a
                // door when the AI is outside); without, the Chebyshev-2 ring round the base point (its (0,-2) first). The spawn pad tiles
                // (round the core) are never the point: the game's path search does not reach them.
                int2 spawn; string rlabel; EnemyReach rhow;
                using (AIFrameProf.S("cand.combat.retreat")) spawn = AIBaseInside.RetreatPoint(server, player, out rlabel, out rhow);
                bool baseIn = AIBaseInside.InShape(spawn);
                bool meIn = baseIn && AIBaseInside.InShape(me);
                string k = $"retreat:{spawn.x},{spawn.y}";
                if ((math.distance(o.pos.xz, (float2)spawn) > 4f || baseIn && !meIn) && k != curKey)
                {
                    if (HasActiveDangerAtLive(server, player, spawn.x, spawn.y, UnityEngine.Time.realtimeSinceStartup))
                    {
                        CombatAwayFar();
                        return;
                    }
                    // 검수 F1: the retreat only walks — the open known route (nothing to mine or break), even when breaking a
                    // jar or a root object on the way would be shorter; the dig plan only tells what blocks when there is none
                    var rp = OpenPlanC(server, player, spawn, out string rwhy);
                    // crossfill2 검수5 I1 (HEAD 결정 2026-11-25): a leg into a pocket (ShutLeg: the known ground ends at water / walls) goes
                    // back to the old edge gate's leg (the dig plan's when it walks open, else the walk-only plan's); the walk takes the
                    // same (RetreatSkill.OldLeg, TunnelPlan.RetreatWalk)
                    if (rp != null && rp.ShutLeg) rp = TunnelPlan.RetreatWalk(rp, () => PlanC(server, player, spawn, out _, walkOnly: true));
                    // crossfill2 F1 (실기 3 P1:2410→2416): a pocket's leg with no old edge leg is no open way unless the home map, which the retreat
                    // walks, has one (else the walk failed at once: "길 없음")
                    var walk = rp;   // the pocket's end is used in the blocked note
                    var homeRoute = rp != null && rp.ShutLeg ? HomeWayPlan(me, spawn) : null;
                    bool homeWay = homeRoute != null;
                    if (homeWay) rp = homeRoute;
                    bool hasOpenPlan = TunnelPlan.WalkOpen(rp, false) && rp.Open && rp.path.Count > 0;
                    bool needsWaypoint = RetreatSkill.NeedsKnownFirstLeg(o.pos, spawn);
                    bool openWay = hasOpenPlan && (!rp.partial && !needsWaypoint
                        || RetreatSkill.TryKnownWaypoint(server, tr, o.pos, objB, me, (me, rp.path), out _));
                    if (!openWay) rp = PlanC(server, player, spawn, out rwhy);
                    bool doorWay = !openWay && !needsWaypoint && baseIn && !meIn && rhow.kind == ReachKind.Door;
                    if (openWay || doorWay)
                        lCombat.Add(new AICandidate { kind = "retreat", key = k, tile = spawn, targetLabel = rlabel, retreatInside = baseIn, retreatRoute = (me, openWay ? rp.path : null), progress = AIBaseGuard.CountsAsGoalProgress("retreat") });   // 모드성능 S4: a far retreat point — the first leg here (the walk itself reads the home map)
                    else blocks.Add($"{(baseIn ? "기지 안으로 물러나기" : "코어로 물러나기")} ({spawn.x},{spawn.y}): {(walk != null && walk.ShutLeg ? $"열린 길 없음(아는 땅 끝 ({walk.gate.x},{walk.gate.y})에서 막힘: {walk.frontWords})" : hasOpenPlan ? "지금 걸음을 시작할 아는 구간 없음" : rp == null ? rwhy : $"열린 길 없음({rp.BlockCount()})")}{(baseIn ? $"; {AIBaseGuard.ReachText(rhow, false)}" : "")}");
                    // crossfill2 (사용자 결정 2026-11-25 "물러나기 할때도 필요하면 메우면서 가는게 빠르면 그렇게"): the retreat that fills
                    // water / pits (no wall mined, nothing broken: digFillOnly) when that way's time (the fills counted: EstimatedSeconds) is shorter than
                    // the open way round, or there is none; the blocks checked as any fill plan (PlanJob: too few → the plan without fills, no fill tile)
                    if (!doorWay && !(cur is TunnelSkill rft && !rft.IsFastWalk && rft.FillRetreat && rft.Key == $"dig:{spawn.x},{spawn.y}"))   // crossfill2 F3: running, it is the "continue" (CombatChoices), no second copy
                    {
                        // crossfill2 검수5 M3: the same rule — a pocket's leg goes back to its old edge leg when that mines and breaks nothing
                        // (the fill walk takes the same: TunnelSkill.NextStep); none: the pocket's leg stays (it fills on to the known ground's end and
                        // looks again there). Far leg off: the plan as before
                        var fp = (openWay ? PlanC(server, player, spawn, out _) : rp)?.RetreatLeg;
                        if (TunnelPlan.FillRetreat(fp, openWay ? rp : null))   // (crossfill2 F2: the same rule, run by merge-search crossfill C10)
                            lCombat.Add(new AICandidate { kind = "dig", key = $"dig:{spawn.x},{spawn.y}", tile = spawn, targetLabel = rlabel, digFillOnly = true, progress = AIBaseGuard.CountsAsGoalProgress("retreat") });
                    }
                }
            }
            CombatAwayFar();
        }
    }
}
