// AIFarmRoots — a big root over a plot of the field (Core AIFarmRoot). The snapshot puts such a plot in view into Snap.roots, not into the
// lists to water or plant (a plot with a crop stays a crop plot: Snap.rootCrops names the root); the farm goal offers its cut with the
// root cut (the "root" action, RootSkill) and stays open while one is left to cut. What leaves a covered plot out of this goal step —
// a cut that failed (alone or in a gather group), covered again after AIFarmRootRule.MaxCuts cuts, a body that cannot hold what cuts a
// root (the same hand rule as the option assembly) — is one count (FarmRootBook.Sort) the end, the options and the end words read.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;

public static class AIFarmRoots
{
    public const int MaxOptions = 3;   // cut options offered at once, nearest first
    sealed class Box { public readonly FarmRootBook Book = new FarmRootBook(); }
    static readonly ConditionalWeakTable<AIAgent, Box> Boxes = new ConditionalWeakTable<AIAgent, Box>();
    static FarmRootBook Book => Boxes.GetValue(AIAgent.Cur, _ => new Box()).Book;

    /// <summary>A plot read now is covered by a big root (a tile to cut): in view, a big root on it, no crop.</summary>
    public static bool Covered(AITileReader tr, int2 t, bool inView, bool crop) => AIFarmRootRule.Covered(inView, inView && !crop && RootSkill.IsRoot(tr, t), crop);

    /// <summary>Take's read of a plot in view: a covered plot goes to Snap.roots (true: not watered, planted or harvested); a crop plot
    /// with a big root on it to Snap.rootCrops and is tended as a crop plot (false).</summary>
    public static bool Read(AITileReader tr, int2 t, bool crop, AIFarm.Snap s)
    {
        if (!RootSkill.IsRoot(tr, t)) return false;
        if (!AIFarmRootRule.Covered(true, true, crop)) { s.rootCrops.Add(t); return false; }
        s.roots.Add(t);
        return true;
    }

    /// <summary>Why the body cannot hold what cuts a root now (the option assembly's canMine and canRoot: AIBrain BodyCan), null: it can.</summary>
    public static string NoHand(World w, Entity p)
    {
        if (!AIBody.CanHold(w, p, true, out _, out string mine)) return string.IsNullOrEmpty(mine) ? "곡괭이도 빈 손 칸도 없음" : mine;
        if (!AIBody.CanHold(w, p, true, out _, out string root, wall: false)) return string.IsNullOrEmpty(root) ? "뿌리를 칠 곡괭이도 빈 손 칸도 없음" : root;
        return null;
    }

    static void Sort(AIFarm.Snap s, List<int2> cut, List<(int2 t, string why)> left)
    {
        if (s != null) Book.Sort(AIGoals.GoalRevision, s.roots, s.rootNoHand, cut, left, AIEdge.IsProtectedRoot);
    }

    public static void Sort(IEnumerable<int2> covered, string noHand, List<int2> cut, List<(int2 t, string why)> left)
    {
        if (covered != null) Book.Sort(AIGoals.GoalRevision, covered, noHand, cut, left, AIEdge.IsProtectedRoot);
    }

    public const string UnreachableRootWhy = "도달 불가(막힘)";

    /// <summary>The covered plots in view still to cut in this goal step (filtered to reachable outer cuttable roots when resolved on Snap).</summary>
    public static List<int2> ToCut(AIFarm.Snap s)
    {
        if (s?.rootsCuttable != null) return new List<int2>(s.rootsCuttable);
        var l = new List<int2>(); Sort(s, l, null); return l;
    }

    /// <summary>Populates Snap.rootsCuttable and Snap.rootsIsolated using the unified in-view door-aware reachability criterion.</summary>
    internal static void ResolveSnap(World server, Entity player, float3 pos, AITileReader tr, AIFarm.Snap s)
    {
        if (s == null) return;
        var rawCut = new List<int2>();
        Sort(s, rawCut, null);
        var iso = new List<int2>();
        s.rootsCuttable = rawCut.Count > 0
            ? ResolveOuterCuttable(server, player, pos, tr, s.crops, rawCut, s.rootNoHand, isolated: iso)
            : new List<int2>();
        s.rootsIsolated = iso;
    }

    /// <summary>Captures covered plots left out of this goal step (including isolated unreachable roots) and crop plots with roots as structured lists.</summary>
    public static void LeftAndCrops(AIFarm.Snap s, out List<(int2 t, string why)> left, out List<int2> rootCrops)
    {
        left = new List<(int2 t, string why)>();
        rootCrops = new List<int2>();
        if (s == null) return;
        Sort(s, null, left);
        if (s.rootsIsolated != null && s.rootsIsolated.Count > 0)
            for (int i = 0; i < s.rootsIsolated.Count; i++)
                left.Add((s.rootsIsolated[i], UnreachableRootWhy));
        if (s.rootCrops != null && s.rootCrops.Count > 0) rootCrops.AddRange(s.rootCrops);
    }

    /// <summary>The covered plots left out of this goal step and why, and the crop plots with a root, for the end words; "" with none.</summary>
    public static string LeftFact(AIFarm.Snap s)
    {
        if (s == null) return "";
        LeftAndCrops(s, out var left, out var crops);
        return FarmRootWords.Left(left) + FarmRootWords.OnCrop(crops);
    }

    // Expands unreachable inner candidate roots to reachable outer cuttable roots via 4-way BFS using unified door-aware stand reachability.
    internal static List<int2> ResolveOuterCuttable(World server, Entity player, float3 pos, AITileReader tr, Dictionary<int2, AIFarm.Crop> crops, IEnumerable<int2> covered, string noHand, Func<int2, bool> canReachStand = null, List<int2> isolated = null)
    {
        if (covered == null || noHand != null || tr == null || !tr.Ok) return new List<int2>();
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        int2 meTile = AIBody.TileOf(pos);
        var shut = AIEdge.ShutDoorsNear(server, meTile, 30);
        if (canReachStand == null)
        {
            var doorReach = AIWayLayer.Cell.ReachInViewDoors(tr, pos, meTile, blocked);
            canReachStand = st => st.Equals(meTile) || doorReach.Contains((st.x, st.y));
        }
        bool IsReachable(int2 rt) => RootSkill.TryStandFor(tr, blocked, shut, pos, rt, out _, canReachStand);
        int rev = AIGoals.GoalRevision;
        var book = Book;
        bool IsCuttable(int2 t) => AIVision.CanSee(pos, t)
            && RootSkill.IsRoot(tr, t)
            && !AIEdge.IsProtectedRoot(t)
            && (crops == null || !crops.ContainsKey(t))
            && book.LeftOut(rev, t) == null;
        return AIFarmRootRule.ResolveOuterCuttable(covered, IsCuttable, IsReachable, isolated: isolated);
    }

    /// <summary>Sorts range roots with the same unified outer-reachability resolution used for candidates and Snap.ToCut.</summary>
    internal static void SortReachable(World server, Entity player, float3 pos, Dictionary<int2, AIFarm.Crop> crops, IEnumerable<int2> covered, string noHand, List<int2> cut, List<(int2 t, string why)> left)
    {
        var rawCut = new List<int2>();
        Sort(covered, noHand, rawCut, left);
        if (rawCut.Count == 0) return;
        var iso = new List<int2>();
        var resolved = ResolveOuterCuttable(server, player, pos, new AITileReader(server), crops, rawCut, noHand, isolated: iso);
        cut?.AddRange(resolved);
        if (left != null)
            for (int i = 0; i < iso.Count; i++) left.Add((iso[i], UnreachableRootWhy));
    }

    // Script-path root candidate builder: does not mark Offered during candidate build;
    // NoteOffered is called only when the RootSkill actually starts.
    internal static void ScriptCandidatesFor(World w, Entity p, AIObservation o, string curKey, IEnumerable<int2> covered, string noHand, List<AICandidate> result)
    {
        var cut = new List<int2>();
        Sort(covered, noHand, cut, null);
        EmitCandidates(w, p, o, curKey, cut, result);
    }

    internal static void NoteOffered(int2 t)
    {
        if (AIAgent.Cur == null) return;
        Book.Offered(AIGoals.GoalRevision, t);
    }

    static void EmitCandidates(World w, Entity p, AIObservation o, string curKey, List<int2> cut, List<AICandidate> result)
    {
        if (cut.Count == 0) return;
        cut.Sort((a, c) => math.distance(o.pos.xz, (float2)a).CompareTo(math.distance(o.pos.xz, (float2)c)));
        int n = 0;
        foreach (var t in cut)
        {
            if (n >= MaxOptions) break;
            string key = $"root:{t.x},{t.y}";
            if (key == curKey || result.Exists(c => c.key == key)) continue;
            n++;
            result.Add(new AICandidate { kind = "root", key = key, tile = t, progress = true });
        }
    }

    /// <summary>A root cut has ended — the farm goal's own option (AIBrain.OnSkillEnded) or a member of a gather group (GatherSkill's
    /// child): for a plot the farm goal offered, done counts a cut, failed leaves the plot out of this goal step.</summary>
    public static void Ended(AISkill skill)
    {
        if (!(skill is RootSkill) || AIAgent.Cur == null || !TileOf(skill.Key, out var t)) return;
        if (skill.Status == SkillStatus.Done || skill.End == SkillEnd.TargetGone)
            AIFarm.ReleaseAccessHoldsAfterRootCut(t);
        int rev = AIGoals.GoalRevision; var b = Book;
        if (!b.WasOffered(rev, t)) return;
        if (skill.Status == SkillStatus.Done)
        {
            b.Cut(rev, t);
            AIPlayerSpikeMod.Log($"FARM: root over plot ({t.x},{t.y}) cut ({b.Cuts(rev, t)}/{AIFarmRootRule.MaxCuts} in this goal step)");
        }
        else if (skill.Status == SkillStatus.Failed)
        {
            if (skill.End == SkillEnd.TargetGone)
            {
                AIPlayerSpikeMod.Log($"FARM: root over plot ({t.x},{t.y}) already gone (TargetGone) — not marked failed");
                return;
            }
            b.Fail(rev, t, skill.Reason);
            AIPlayerSpikeMod.Log($"FARM: root over plot ({t.x},{t.y}) not cut: {skill.Reason} — left out of this goal step's counts");
        }
    }

    static bool TileOf(string key, out int2 t)
    {
        t = default;
        if (key == null || !key.StartsWith("root:", System.StringComparison.Ordinal)) return false;
        var parts = key.Substring(5).Split(',');
        return parts.Length == 2 && int.TryParse(parts[0], out t.x) && int.TryParse(parts[1], out t.y);
    }
}
