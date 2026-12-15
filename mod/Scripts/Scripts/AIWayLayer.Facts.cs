// Game-side conversion from TunnelPlan to Core WayValue, live way lookup, and chest errand route text.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal static partial class AIWayLayer
{
    internal static class Facts
    {
        internal static WayValue? FromPlan(TunnelPlan plan, float now, Func<int2, ObjectID, bool> isPlaced = null)
        {
            if (plan == null) return null;
            int natural = 0, placed = 0, root = 0, objects = 0;
            foreach (var w in plan.walls)
            {
                if (plan.breaks.TryGetValue(w.p, out var b))
                {
                    if (b.kind == PathBreak.RootTile) { root++; continue; }
                    if (b.kind == PathBreak.Object) { objects++; continue; }
                }
                if (isPlaced != null && isPlaced(w.p, w.obj)) placed++;
                else natural++;
            }
            var walls = new WayWalls(natural, placed, root, objects);
            float knownDigSec = AIMoveEstimate.Seconds(0, plan.totalHits);
            float fillSecEach = (AIFillCross.FillCost - 1) / AIMoveEstimate.WalkSpeed;
            int fillCount = plan.fills.Count;
            if (!plan.partial)
                return AIWayRules.FromKnown(plan.path.Count, walls, knownDigSec, fillCount, fillSecEach, now);
            WayCut cut = plan.gateFront && (!plan.FrontAtEdge || plan.nearFront) ? WayCut.UnseenFront : WayCut.WindowEdge;
            return AIWayRules.FromPartial(plan.path.Count, walls, knownDigSec, fillCount, fillSecEach, cut, plan.estRestTiles, now);
        }

        internal static WayValue? WayTo(World server, Entity player, AICandidate target, float now)
        {
            if (server == null || !server.IsCreated) return null;
            if (target == null || !target.hasTile) return null;
            if (AIBrain.TryCachedPlan(server, player, target.tile, out var cached))
                return FromPlan(cached, now);
            return null;
        }

        internal struct ResumeSnap
        {
            public ResumeTarget Target;
            public WayValue? Way;
            public int2 From;
            public bool HasFrom;
            public float CapturedAt;
        }

        private static readonly Dictionary<string, ResumeSnap> _resume = new Dictionary<string, ResumeSnap>(StringComparer.Ordinal);
        private static string Key() => AIAgent.InScope?.Id ?? "";

        private static bool TryBodyTile(World server, Entity player, out int2 tile)
        {
            tile = default;
            if (server == null || !server.IsCreated || player == Entity.Null || !server.EntityManager.Exists(player)) return false;
            tile = AIBody.TileOf(AIBody.Pos(server, player));
            return true;
        }

        internal static void StoreResume(World server, Entity player, ResumeTarget target, WayValue? way, float now)
        {
            string k = Key();
            if (string.IsNullOrEmpty(k)) return;
            bool hasFrom = TryBodyTile(server, player, out int2 from);
            _resume[k] = new ResumeSnap { Target = target, Way = way, From = from, HasFrom = hasFrom, CapturedAt = now };
        }

        internal static void RefreshResume(World server, Entity player, ResumeTarget target, AICandidate suspended, float now)
        {
            string k = Key();
            if (string.IsNullOrEmpty(k)) return;
            bool hasFrom = TryBodyTile(server, player, out int2 from);
            if (server != null && server.IsCreated && suspended != null && suspended.hasTile
                && AIBrain.TryCachedPlan(server, player, suspended.tile, out var cached))
            {
                _resume[k] = new ResumeSnap { Target = target, Way = FromPlan(cached, now), From = from, HasFrom = hasFrom, CapturedAt = now };
                return;
            }
            if (target != null && _resume.TryGetValue(k, out var prev)
                && prev.Target != null && prev.Target.Key == target.Key && prev.Way.HasValue
                && now - prev.CapturedAt < 5f
                && (!hasFrom || !prev.HasFrom || math.cmax(math.abs(from - prev.From)) <= 2))
            {
                _resume[k] = new ResumeSnap { Target = target, Way = prev.Way, From = prev.From, HasFrom = prev.HasFrom, CapturedAt = prev.CapturedAt };
                return;
            }
            _resume[k] = new ResumeSnap { Target = target, Way = null, From = from, HasFrom = hasFrom, CapturedAt = now };
        }

        internal static bool ReadResume(out ResumeSnap snap) => _resume.TryGetValue(Key(), out snap);
        internal static void ClearResume()
        {
            string k = Key();
            if (string.IsNullOrEmpty(k)) return;
            _resume.Remove(k);
        }

        internal static string ErrandRouteWords(World server, Entity player, int2 chestTile, TunnelPlan plan)
        {
            var wv = FromPlan(plan, Time.realtimeSinceStartup);
            string text = wv.HasValue ? WayWords.Describe(wv.Value) : $"아는 길 {plan.path.Count}칸";
            if (plan.partial)
            {
                string note = Memory.InRangePlanNoneNote(chestTile);
                if (!string.IsNullOrEmpty(note)) text += "; " + note;
            }
            return text;
        }
    }
}
