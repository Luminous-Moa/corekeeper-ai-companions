// Asynchronous UnityWebRequest client and per-agent active block holder for POST /v1/move-tactic (AISlot.MoveTactic).
using System;
using System.Text;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Networking;

internal static class AIMoveTacticClient
{
    internal sealed class State
    {
        public readonly MoveTacticBook Book = new MoveTacticBook();
        public MoveTacticActiveState Active;
        public UnityWebRequest Req;
        public string WorldGuid = "";
        public MoveTacticSnapshot LastSnap;
        public byte LastAllowedMask;
        public List<int2> PendingHoeTargets, ActiveHoeTargets;
        public int PendingFledSpotId = -1;
        public Action StopOnAbort;
        public string PendingBouncedKey = "";
        public string PendingDirectWalkKey = "";
        public string ApplyingSkillKey = "";
    }

    private static State S => AIAgent.Cur.Get<State>(AISlot.MoveTactic);
    private static string Who => "@" + (AIAgent.Cur?.Id ?? "");

    internal static void EnsureWorld(string worldGuid)
    {
        if (string.IsNullOrEmpty(worldGuid)) return;
        var s = S;
        if (string.Equals(s.WorldGuid, worldGuid, StringComparison.Ordinal)) return;
        if (!string.IsNullOrEmpty(s.WorldGuid))
            ResetForCurrent();
        S.WorldGuid = worldGuid;
    }

    internal static bool HasPendingForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null && s.Book.HasPending;
    }

    internal static byte LastAllowedMaskForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null ? s.LastAllowedMask : (byte)0;
    }

    internal static MoveTacticAskGate CheckAskGate(int goalRev, int curX, int curY, bool hasDest, float goalDist, float now)
        => S.Book.CheckAskGate(goalRev, curX, curY, hasDest, goalDist, now, AIPlanner.UpperUsable());

    internal static float NextAllowedAtForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null ? s.Book.NextAllowedAt : -999f;
    }

    internal static bool CanBypassReplanGapForFuse(int goalRev)
        => S.Book.CanBypassReplanGapForFuse(goalRev);

    internal static void NoteFuseReplanSent(int goalRev)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        s?.Book.NoteFuseReplanSent(goalRev);
    }

    internal static bool IsFuseReplanActiveForCurrent(float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null && s.Active.IsActive(now) && s.Active.Block == MoveTacticBlock.ReplanUpper
            && (s.Active.Reason == "fuse-same-spot" || s.Active.Reason == "fuse-no-progress");
    }

    internal static bool CanUseFallback(float now)
        => S.Book.CanUseFallback(now);

    internal static void NoteFallbackUsed(float now)
        => S.Book.NoteFallbackUsed(now);

    internal static bool HasRecentFailure(float now, out MoveTacticBlock block, out string why)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s != null && s.Book.HasRecentFailure(now))
        {
            block = s.Book.LastFailedBlock;
            why = s.Book.LastFailedWhy ?? "";
            return true;
        }
        block = MoveTacticBlock.None;
        why = "";
        return false;
    }

    internal static bool HasRecentBlockFailure(MoveTacticBlock block, float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null && s.Book.HasRecentBlockFailure(block, now);
    }

    internal static MoveTacticBlock ActiveBlockForCurrent(float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || !s.Active.IsActive(now)) return MoveTacticBlock.None;
        return s.Active.Block;
    }

    internal static string ActiveBouncedKeyForCurrent(float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || !s.Active.IsActive(now)) return "";
        return s.Active.BouncedKey ?? "";
    }

    internal static float ActiveBlockStartedAtForCurrent(float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || !s.Active.IsActive(now)) return -1f;
        return s.Active.StartedAt;
    }

    internal static string PendingBouncedKeyForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null && s.Book.HasPending ? (s.PendingBouncedKey ?? "") : "";
    }

    internal static MoveTacticSnapshot LastSnapForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null ? s.LastSnap : default;
    }

    internal static bool IsBreachFloorActiveForCurrent(float now)
        => ActiveBlockForCurrent(now) == MoveTacticBlock.BreachFloor;

    internal static bool IsBreachFloorActiveForCurrent()
        => IsBreachFloorActiveForCurrent(Time.realtimeSinceStartup);

    private static State CurrentState => (AIAgent.InScope ?? AIAgent.Cur)?.Peek<State>(AISlot.MoveTactic);
    internal static int ActiveFledSpotIdForCurrent(float now)
    {
        var s = CurrentState;
        return s != null && s.Active.IsActive(now) ? s.Active.FledSpotId : -1;
    }
    internal static int ActiveFledPushSpotIdForCurrent(float now)
        => ActiveBlockForCurrent(now) == MoveTacticBlock.FledPush ? ActiveFledSpotIdForCurrent(now) : -1;
    internal static List<int2> ActiveHoeTargetsForCurrent() => CurrentState?.ActiveHoeTargets;
    internal static List<int2> PendingHoeTargetsForCurrent() => CurrentState?.PendingHoeTargets;
    internal static int PendingFledSpotIdForCurrent() => CurrentState?.PendingFledSpotId ?? -1;

    private static bool Expired(MoveTacticBlock block, float now)
    {
        var s = CurrentState;
        return s != null && s.Active.Block == block && now >= s.Active.Until;
    }
    internal static bool IsHoeFloorExpired(float now) => Expired(MoveTacticBlock.HoeFloor, now);
    internal static bool IsFledPushExpired(float now) => Expired(MoveTacticBlock.FledPush, now);
    internal static bool IsFledWaitExpired(float now) => Expired(MoveTacticBlock.FledWait, now);
    internal static bool ExpireHoeFloorIfTimedOut(float now)
    {
        if (!IsHoeFloorExpired(now)) return false;
        Fail(CurrentState, "이동 바닥 괭이질 상한 25초 초과", now);
        return true;
    }
    internal static bool ExpireFledWaitIfTimedOut(float now)
    {
        if (!IsFledWaitExpired(now)) return false;
        Fail(CurrentState, "도주 구역 대기 상한 15초 초과(미해제)", now);
        return true;
    }
    internal static bool ExpireFledPushIfTimedOut(float now)
    {
        if (!IsFledPushExpired(now)) return false;
        CancelActiveBlock("fled_push 상한 20초 초과");
        return true;
    }

    private static void ClearActive(State s)
    {
        s.Active = default;
        s.ActiveHoeTargets = null;
        s.PendingDirectWalkKey = "";
        s.StopOnAbort = null;
    }

    internal static void ApplyBlock(
        MoveTacticBlock block,
        int holdSec,
        int askId,
        int goalRev,
        bool fromBridge,
        string reason,
        string bouncedKey,
        float now, List<int2> hoeTargets = null, int fledSpotId = -1, Action stopOnAbort = null)
    {
        var s = S;
        int clamped = MoveTacticBook.ClampHold(holdSec);
        float holdDur = block == MoveTacticBlock.DetourDry ? MoveTacticBook.DetourDryExploreMaxSeconds
            : block == MoveTacticBlock.HoeFloor ? MoveTacticBook.HoeFloorMaxSeconds
            : block == MoveTacticBlock.FledPush ? MoveTacticBook.FledPushMaxSeconds
            : block == MoveTacticBlock.FledWait ? MoveTacticBook.FledWaitMaxSeconds : clamped;
        s.ActiveHoeTargets = block == MoveTacticBlock.HoeFloor ? hoeTargets : null;
        s.StopOnAbort = stopOnAbort;
        s.Active = new MoveTacticActiveState
        {
            Block = block,
            FledSpotId = fledSpotId,
            StartedAt = now,
            Until = now + holdDur,
            AskId = askId,
            GoalRev = goalRev,
            FromBridge = fromBridge,
            Reason = reason ?? "",
            BouncedKey = bouncedKey ?? "",
        };
        s.PendingDirectWalkKey = "";
        s.Book.ClearLastFailure();
        AIPlayerSpikeMod.Log($"MOVE-TACTIC apply {Who} goalRev={goalRev} id={askId} block={MoveTacticJson.BlockToWire(block)} hold={(int)holdDur}s src={(fromBridge ? "bridge" : "fallback")} why=\"{reason}\"");
    }

    internal static void SetApplyingSkillKey(string key)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s != null) s.ApplyingSkillKey = key ?? "";
    }

    internal static string ApplyingSkillKeyForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null ? (s.ApplyingSkillKey ?? "") : "";
    }

    internal static void NoteDetourDryDirectWalkPending(string key)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || s.Active.Block != MoveTacticBlock.DetourDry) return;
        s.PendingDirectWalkKey = key ?? "";
    }

    internal static void ClearDetourDryDirectWalkPending(string key = null)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || string.IsNullOrEmpty(s.PendingDirectWalkKey)) return;
        if (key == null || string.Equals(s.PendingDirectWalkKey, key, StringComparison.Ordinal))
            s.PendingDirectWalkKey = "";
    }

    internal static void TryExtendDetourDryForPendingDirectWalk(string key)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || s.Active.Block != MoveTacticBlock.DetourDry) return;
        if (string.IsNullOrEmpty(key) || !string.Equals(s.PendingDirectWalkKey, key, StringComparison.Ordinal)) return;
        s.PendingDirectWalkKey = "";
        ExtendDetourDryForDirectWalk();
    }

    internal static void ExtendDetourDryForDirectWalk()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || s.Active.Block != MoveTacticBlock.DetourDry) return;
        s.PendingDirectWalkKey = "";
        if (float.IsPositiveInfinity(s.Active.Until)) return;
        s.Active.Until = float.PositiveInfinity;
        AIPlayerSpikeMod.Log($"MOVE-TACTIC extend-detour-direct {Who} goalRev={s.Active.GoalRev} id={s.Active.AskId}");
    }

    internal static bool IsDetourDryDirectWalkActiveForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null && s.Active.Block == MoveTacticBlock.DetourDry && float.IsPositiveInfinity(s.Active.Until);
    }

    internal static bool IsDetourDryExpired(float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        return s != null && s.Active.Block == MoveTacticBlock.DetourDry
            && !float.IsPositiveInfinity(s.Active.Until)
            && now >= s.Active.Until;
    }

    internal static bool ExpireDetourDryIfTimedOut(float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || s.Active.Block != MoveTacticBlock.DetourDry
            || float.IsPositiveInfinity(s.Active.Until)
            || now < s.Active.Until)
            return false;
        const string why = "마른 우회 탐험 상한 25초 초과";
        s.Book.RecordBlockFailed(MoveTacticBlock.DetourDry, why, now);
        ClearActive(s);
        AIPlayerSpikeMod.Log($"MOVE-TACTIC block-failed {Who} block=detour_dry why=\"{why}\"");
        return true;
    }

    internal static void CancelActiveBlock(string why)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || s.Active.Block == MoveTacticBlock.None) return;
        var prev = s.Active.Block;
        ClearActive(s);
        AIPlayerSpikeMod.Log($"MOVE-TACTIC cancel-block {Who} prev={MoveTacticJson.BlockToWire(prev)} why=\"{why}\"");
    }

    internal static void NoteBlockFailed(string shortWhy, float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || !s.Active.IsActive(now)) return;
        Fail(s, shortWhy, now);
    }

    private static void Fail(State s, string shortWhy, float now)
    {
        var blk = s.Active.Block;
        s.Book.RecordBlockFailed(blk, shortWhy, now);
        ClearActive(s);
        AIPlayerSpikeMod.Log($"MOVE-TACTIC block-failed {Who} block={MoveTacticJson.BlockToWire(blk)} why=\"{shortWhy}\"");
    }

    internal static bool TryRequest(
        int goalRev,
        string worldGuid,
        string approachKey,
        int curX,
        int curY,
        bool hasDest,
        float goalDist,
        MoveTacticTrigger trigger,
        byte allowedMask,
        in MoveTacticSnapshot snap,
        string bouncedKey,
        float now, List<int2> hoeTargets = null)
    {
        if (!AIPlanner.UpperUsable()) return false;
        EnsureWorld(worldGuid);
        var s = S;
        if (s.Book.CheckAskGate(goalRev, curX, curY, hasDest, goalDist, now, true) != MoveTacticAskGate.Allowed) return false;

        int askId = s.Book.BeginRequest(now, goalRev, worldGuid, approachKey, curX, curY, trigger, allowedMask, hasDest, goalDist);
        var reqSnap = snap;
        reqSnap.AskId = askId;
        reqSnap.GoalRev = goalRev;
        reqSnap.LimitMs = MoveTacticBook.RequestLimitMs;
        reqSnap.Trigger = trigger;
        reqSnap.AllowedMask = allowedMask;
        s.LastSnap = reqSnap;
        s.LastAllowedMask = allowedMask;
        AbortRequestOnly(s);
        s.PendingBouncedKey = bouncedKey ?? "";
        s.PendingHoeTargets = hoeTargets;
        s.PendingFledSpotId = snap.FledPresent ? snap.FledSpotId : -1;

        string body = MoveTacticJson.SerializeRequest(in reqSnap);
        var req = new UnityWebRequest(AIPlanner.BridgeUrl + "/v1/move-tactic", "POST");
        req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
        req.downloadHandler = new DownloadHandlerBuffer();
        req.SetRequestHeader("Content-Type", "application/json");
        req.timeout = (int)MoveTacticBook.RequestTimeoutSeconds + 2;
        req.SendWebRequest();
        s.Req = req;

        AIPlayerSpikeMod.Log($"MOVE-TACTIC send {Who} goalRev={goalRev} id={askId} trigger={MoveTacticJson.TriggerToWire(trigger)} chars={body.Length}");
        return true;
    }

    private static void ClearPendingData(State s)
    {
        s.PendingBouncedKey = "";
        s.PendingHoeTargets = null;
        s.PendingFledSpotId = -1;
    }

    internal static bool Poll(
        int curGoalRev,
        string curWorldGuid,
        string curApproachKey,
        byte curAllowedMask,
        bool inCombat,
        bool wasDown,
        float now,
        out MoveTacticBook.ReplyOutcome outcome,
        out MoveTacticBlock block,
        out int holdSec,
        out int askId,
        out string why,
        out string bouncedKey,
        out MoveTacticSnapshot lastSnap)
    {
        outcome = MoveTacticBook.ReplyOutcome.IgnoredStale;
        block = MoveTacticBlock.None;
        holdSec = 0;
        askId = 0;
        why = "";
        bouncedKey = "";
        lastSnap = default;

        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || !s.Book.HasPending)
        {
            if (s != null && s.Req != null) AbortRequestOnly(s);
            return false;
        }

        askId = s.Book.PendingAskId;
        float sentAt = s.Book.PendingSentAt;
        bouncedKey = s.PendingBouncedKey ?? "";
        lastSnap = s.LastSnap;

        bool sameGoal = curGoalRev == s.Book.PendingGoalRev
            && string.Equals(curWorldGuid ?? "", s.Book.PendingWorldGuid, StringComparison.Ordinal)
            && string.Equals(curApproachKey ?? "", s.Book.PendingApproachKey, StringComparison.Ordinal);
        if (inCombat || wasDown)
        {
            AbortForCurrent(clearBlockFailures: wasDown || !sameGoal);
            outcome = MoveTacticBook.ReplyOutcome.IgnoredCancelled;
            why = inCombat ? "combat" : "down";
            return false;
        }

        if (!sameGoal)
        {
            AIPlayerSpikeMod.Log($"MOVE-TACTIC stale-drop {Who} goalRev={curGoalRev} id={askId} pendingGoalRev={s.Book.PendingGoalRev}");
            AbortRequestOnly(s);
            s.Book.DropPending();
            ClearPendingData(s);
            return false;
        }

        if (s.Book.IsTimedOut(now))
        {
            AbortRequestOnly(s);
            outcome = s.Book.TakeReply(null, curGoalRev, curWorldGuid, curApproachKey, curAllowedMask, now, out block, out holdSec, out why);
            ClearPendingData(s);
            AIPlayerSpikeMod.Log($"MOVE-TACTIC timeout {Who} goalRev={curGoalRev} id={askId}");
            return true;
        }

        if (s.Req != null && s.Req.isDone)
        {
            var req = s.Req;
            s.Req = null;
            string text = req.downloadHandler != null ? req.downloadHandler.text : "";
            var result = req.result;
            long code = req.responseCode;
            req.Dispose();

            MoveTacticReply reply;
            if (code == 409)
                reply = new MoveTacticReply { Ok = false, AskId = askId, GoalRev = curGoalRev, HttpStatus = 409, Error = "busy" };
            else if (result == UnityWebRequest.Result.Success)
                reply = MoveTacticJson.ParseReply(text, code);
            else
                reply = new MoveTacticReply { Ok = false, AskId = askId, GoalRev = curGoalRev, HttpStatus = code, Error = code > 0 ? "http" + code : "server" };

            float elapsedMs = (now - sentAt) * 1000f;
            outcome = s.Book.TakeReply(reply, curGoalRev, curWorldGuid, curApproachKey, curAllowedMask, now, out block, out holdSec, out why);
            if (s.Book.HasPending) s.Book.DropPending();
            ClearPendingData(s);

            if (outcome == MoveTacticBook.ReplyOutcome.Accepted)
                AIPlayerSpikeMod.Log($"MOVE-TACTIC done {Who} goalRev={curGoalRev} id={askId} block={MoveTacticJson.BlockToWire(block)} hold={holdSec}s ms={elapsedMs:F0} way={reply?.Way} model={reply?.Model} why=\"{why}\"");
            else if (outcome == MoveTacticBook.ReplyOutcome.IgnoredCancelled)
                AIPlayerSpikeMod.Log($"MOVE-TACTIC cancelled {Who} goalRev={curGoalRev} id={askId} why={why}");
            else if (outcome == MoveTacticBook.ReplyOutcome.IgnoredStale)
                AIPlayerSpikeMod.Log($"MOVE-TACTIC stale {Who} goalRev={curGoalRev} id={askId} why={why}");
            else if (outcome == MoveTacticBook.ReplyOutcome.FailedFallback)
                AIPlayerSpikeMod.Log($"MOVE-TACTIC fail {Who} goalRev={curGoalRev} id={askId} err={why}");
            return true;
        }

        return false;
    }

    internal static void AbortForCurrent(bool clearBlockFailures = true)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null) return;
        AbortRequestOnly(s);
        s.Book.CancelPending();
        ClearPendingData(s);
        if (clearBlockFailures) s.Book.ClearAllFailures();
        else s.Book.ClearLastFailure();
        StopAndClear(s);
        s.ApplyingSkillKey = "";
    }

    internal static void ResetForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        if (a == null) return;
        var s = a.Peek<State>(AISlot.MoveTactic);
        if (s != null)
        {
            AbortRequestOnly(s);
            s.Book.Reset();
            StopAndClear(s);
            s.ApplyingSkillKey = "";
        }
        a.Slots[AISlot.MoveTactic] = null;
    }

    private static void StopAndClear(State s)
    {
        var stop = s.StopOnAbort;
        ClearActive(s);
        stop?.Invoke();
    }

    private static void AbortRequestOnly(State s)
    {
        if (s.Req == null) return;
        try { s.Req.Abort(); s.Req.Dispose(); } catch { }
        s.Req = null;
    }
}
