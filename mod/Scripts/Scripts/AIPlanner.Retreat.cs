// AIPlanner.Retreat — per-member retreat parameter adapter, lightweight death zero-clear persistence, and cached params.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

public static partial class AIPlanner
{
    private const string RetreatZeroClearFile = "retreat-zero-cleared.json";

    static AIPlanner()
    {
        CombatRetreatStepHook.PolicyOf = PolicyFor;
    }

    private static RetreatPolicyStore StoreFor(string memberId)
    {
        var agent = !string.IsNullOrEmpty(memberId) ? AIAgent.ById(memberId) : AIAgent.InScope;
        return agent != null ? StateOf(agent).Retreat : null;
    }

    private static string RetreatZeroClearPath(string worldId, string memberId)
    {
        if (string.IsNullOrEmpty(worldId) || string.IsNullOrEmpty(memberId)) return null;
        return Path.Combine(UnityEngine.Application.persistentDataPath, "AIPlayers", worldId, memberId, RetreatZeroClearFile);
    }

    internal static void EnsureRetreatLoaded()
    {
        var agent = AIAgent.InScope;
        if (agent == null) return;
        string world = AIPlayerSpikeMod.WorldId ?? "";
        string memberId = agent.Id ?? "";
        if (string.IsNullOrEmpty(world) || string.IsNullOrEmpty(memberId)) return;
        var store = StateOf(agent).Retreat;
        if (string.Equals(store.LoadedWorld, world, StringComparison.Ordinal)) return;
        store.LoadedWorld = world;
        string path = RetreatZeroClearPath(world, memberId);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            var obj = ExpJson.Parse(raw) as Dictionary<string, object>;
            if (obj == null) return;
            long deepAt = ExpJson.GetL(obj, "deep_at");
            long zeroAt = ExpJson.GetL(obj, "zero_cleared_at");
            string[] keys = Array.Empty<string>();
            if (obj.TryGetValue("cleared_keys", out var kv) && kv is List<object> kl && kl.Count > 0)
            {
                var list = new List<string>(kl.Count);
                for (int i = 0; i < kl.Count; i++)
                    if (kl[i] is string s && !string.IsNullOrEmpty(s)) list.Add(s);
                keys = list.ToArray();
            }
            store.RestorePersistedZeroClear(deepAt, zeroAt, keys);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception e)
        {
            AIPlayerSpikeMod.Log("PLANNER: retreat-zero-cleared read failed (" + e.GetType().Name + ")");
        }
    }

    private static void SaveRetreatZeroClear(string worldId, string memberId, long deepAt, long zeroClearedAt, string[] clearedKeys)
    {
        string path = RetreatZeroClearPath(worldId, memberId);
        if (string.IsNullOrEmpty(path)) return;
        var sb = new StringBuilder(128);
        sb.Append("{\"deep_at\":").Append(deepAt.ToString(CultureInfo.InvariantCulture))
          .Append(",\"zero_cleared_at\":").Append(zeroClearedAt.ToString(CultureInfo.InvariantCulture))
          .Append(",\"cleared_keys\":[");
        if (clearedKeys != null)
        {
            for (int i = 0; i < clearedKeys.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(clearedKeys[i]).Append('"');
            }
        }
        sb.Append("]}\n");
        string tmp = path + "." + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            try { File.Replace(tmp, path, null); }
            catch (FileNotFoundException) { File.Move(tmp, path); }
        }
        catch (Exception e)
        {
            try { File.Delete(tmp); } catch { }
            AIPlayerSpikeMod.Log("PLANNER: retreat-zero-cleared write failed (" + e.GetType().Name + ")");
        }
    }

    internal static void TakeDeepRetreat(DeepReply deep)
    {
        EnsureRetreatLoaded();
        if (deep == null || !deep.HasRetreat || AIAgent.InScope == null) return;
        var store = S.Retreat;
        if (store.TakeDeep(deep.RetreatAt, deep.RetreatSceneAt, deep.RetreatClear, in deep.Retreat, out bool clearedPersistedZero))
        {
            if (clearedPersistedZero)
            {
                SaveRetreatZeroClear(AIPlayerSpikeMod.WorldId ?? "", AIAgent.InScope.Id ?? "", 0, 0, Array.Empty<string>());
            }
            string summary = store.ReportLine;
            AIPlayerSpikeMod.Log($"PLANNER: deep retreat applied at={deep.RetreatAt} clear={(deep.RetreatClear ? 1 : 0)} eff='{(string.IsNullOrEmpty(summary) ? "default" : summary)}'");
        }
    }

    internal static void ApplySurfaceRetreatOnSet(PlanAnswer an, string src, float meX, float meZ, InFlightReport delivery, int curDowns)
    {
        EnsureRetreatLoaded();
        if (AIAgent.InScope == null) return;
        var store = S.Retreat;
        if (delivery != null && (store.DownSeq != delivery.RetreatDownSeqAtGather || curDowns != delivery.Downs)) return;
        bool inBase = AIWayLayer.Memory.InBase(meX, meZ);
        bool hasRetreat = an != null && an.HasRetreat;
        bool clear = an != null && an.RetreatClear;
        var patch = an != null ? an.Retreat : default(CombatRetreatPatch);
        store.ApplySurfaceOnSet(hasRetreat, clear, in patch, src, inBase, delivery != null ? delivery.RetreatDownSeqAtGather : -1);
    }

    internal static void ApplySurfaceRetreatOnKeep(PlanAnswer an, string bindSrc, float meX, float meZ, InFlightReport delivery, int curDowns)
    {
        EnsureRetreatLoaded();
        if (AIAgent.InScope == null || an == null || !an.HasRetreat) return;
        var store = S.Retreat;
        if (delivery != null && (store.DownSeq != delivery.RetreatDownSeqAtGather || curDowns != delivery.Downs)) return;
        if (string.IsNullOrEmpty(bindSrc)) return;
        bool inBase = AIWayLayer.Memory.InBase(meX, meZ);
        store.ApplySurfaceOnKeep(true, an.RetreatClear, in an.Retreat, bindSrc, inBase, delivery != null ? delivery.RetreatDownSeqAtGather : -1);
    }

    internal static void OnGoalClearedRetreat(string clearedSource)
    {
        if (AIAgent.InScope == null) return;
        bool ownedByPlan = !string.IsNullOrEmpty(clearedSource)
            && (S.Plan.Owns(clearedSource) || string.Equals(clearedSource, S.Plan.KeepsSource, StringComparison.Ordinal));
        S.Retreat.OnGoalCleared(clearedSource, ownedByPlan);
    }

    internal static void OnGoalSetRetreat(string newSource)
    {
        if (AIAgent.InScope == null) return;
        bool ownedByPlan = !string.IsNullOrEmpty(newSource)
            && (S.Plan.Owns(newSource) || string.Equals(newSource, S.Plan.KeepsSource, StringComparison.Ordinal));
        S.Retreat.OnGoalSet(newSource, ownedByPlan);
    }

    internal static void OnPlanEndedRetreat(string endedSource = null)
    {
        if (AIAgent.InScope == null) return;
        S.Retreat.OnPlanEnded(endedSource);
    }

    internal static void TickRetreatBaseLatch(float meX, float meZ, float now)
    {
        EnsureRetreatLoaded();
        if (AIAgent.InScope == null) return;
        var store = S.Retreat;
        if (now - store.LastBaseLatchAt < 0.5f) return;
        store.LastBaseLatchAt = now;
        if (store.Surface.IsEmpty) return;
        bool inBase = AIWayLayer.Memory.InBase(meX, meZ);
        if (store.TickBaseLatch(inBase))
            AIPlayerSpikeMod.Log("PLANNER: surface retreat cleared on return to main base");
    }

    internal static void OnPlayerDownRetreatReset(long downUnixMs)
    {
        EnsureRetreatLoaded();
        if (AIAgent.InScope == null) return;
        var store = S.Retreat;
        if (store.OnPlayerDown(downUnixMs, out var clearedKeys) && clearedKeys.Length > 0)
        {
            SaveRetreatZeroClear(AIPlayerSpikeMod.WorldId ?? "", AIAgent.InScope.Id ?? "", store.ClearedDeepAt, store.DeathClearedZeroAt, clearedKeys);
            var parts = new string[clearedKeys.Length];
            for (int i = 0; i < clearedKeys.Length; i++) parts[i] = clearedKeys[i] + "=0";
            string detail = string.Join(", ", parts) + " 해제(기본값 복귀)";
            long evUnix = downUnixMs > 0 ? downUnixMs / 1000L : UnixNow;
            AddEventRecord(EventRecord.PolicyRetreatDeathCleared(detail, evUnix), force: true);
            AIPlayerSpikeMod.Log($"PLANNER: player down cleared deep zero retreat keys ({detail})");
        }
    }

    // Pure read-only accessors for report gathering (zero side effects).
    internal static string RetreatReportSummary()
        => AIAgent.InScope != null ? S.Retreat.ReportLine : "";

    internal static CombatRetreatDeepFacts RetreatDeepFactsNow()
        => AIAgent.InScope != null ? CombatRetreatDeepFacts.SnapshotOf(S.Retreat) : null;

    internal static CombatRetreatPolicy? PolicyFor(string memberId)
    {
        var store = StoreFor(memberId);
        return store != null ? store.Effective : (CombatRetreatPolicy?)null;
    }

    internal static CombatScriptParams CombatParamsFor(string memberId)
        => StoreFor(memberId)?.CombatParams ?? CombatScriptParams.Default;

    internal static CombatScriptParams ApplyRetreatToParams(string memberId, CombatScriptParams baseParams)
        => StoreFor(memberId)?.ApplyToParams(baseParams) ?? (baseParams ?? CombatScriptParams.Default);

    internal static StepScriptParams StepParamsFor(string memberId)
        => StoreFor(memberId)?.StepParams ?? RetreatPolicyStore.DefaultStepParamsShared;

    internal static FightSpotParams FightSpotParamsFor(string memberId)
        => StoreFor(memberId)?.FightSpotParams ?? FightSpotParams.Default;
}
