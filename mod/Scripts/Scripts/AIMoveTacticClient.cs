// Asynchronous UnityWebRequest client and per-agent active block holder for POST /v1/move-tactic (AISlot.MoveTactic).
using System;
using System.Text;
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
        public string PendingBouncedKey = "";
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

    internal static bool CanAskBridge(int goalRev, int curX, int curY, float now)
        => AIPlanner.UpperUsable() && S.Book.CanAskBridge(goalRev, curX, curY, now);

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

    internal static void ApplyBlock(
        MoveTacticBlock block,
        int holdSec,
        int askId,
        int goalRev,
        bool fromBridge,
        string reason,
        string bouncedKey,
        float now)
    {
        var s = S;
        int clamped = MoveTacticBook.ClampHold(holdSec);
        s.Active = new MoveTacticActiveState
        {
            Block = block,
            StartedAt = now,
            Until = now + clamped,
            AskId = askId,
            GoalRev = goalRev,
            FromBridge = fromBridge,
            Reason = reason ?? "",
            BouncedKey = bouncedKey ?? "",
        };
        s.Book.ClearLastFailure();
        AIPlayerSpikeMod.Log($"MOVE-TACTIC apply {Who} goalRev={goalRev} id={askId} block={MoveTacticJson.BlockToWire(block)} hold={clamped}s src={(fromBridge ? "bridge" : "fallback")} why=\"{reason}\"");
    }

    internal static void CancelActiveBlock(string why)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || s.Active.Block == MoveTacticBlock.None) return;
        var prev = s.Active.Block;
        s.Active = default;
        AIPlayerSpikeMod.Log($"MOVE-TACTIC cancel-block {Who} prev={MoveTacticJson.BlockToWire(prev)} why=\"{why}\"");
    }

    internal static void NoteBlockFailed(string shortWhy, float now)
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null || !s.Active.IsActive(now)) return;
        var blk = s.Active.Block;
        s.Book.RecordBlockFailed(blk, shortWhy, now);
        s.Active = default;
        AIPlayerSpikeMod.Log($"MOVE-TACTIC block-failed {Who} block={MoveTacticJson.BlockToWire(blk)} why=\"{shortWhy}\"");
    }

    internal static bool TryRequest(
        int goalRev,
        string worldGuid,
        string approachKey,
        int curX,
        int curY,
        MoveTacticTrigger trigger,
        byte allowedMask,
        in MoveTacticSnapshot snap,
        string bouncedKey,
        float now)
    {
        if (!AIPlanner.UpperUsable()) return false;
        EnsureWorld(worldGuid);
        var s = S;
        if (!s.Book.CanAskBridge(goalRev, curX, curY, now)) return false;

        int askId = s.Book.BeginRequest(now, goalRev, worldGuid, approachKey, curX, curY, trigger, allowedMask);
        var reqSnap = snap;
        reqSnap.AskId = askId;
        reqSnap.GoalRev = goalRev;
        reqSnap.LimitMs = MoveTacticBook.RequestLimitMs;
        reqSnap.Trigger = trigger;
        reqSnap.AllowedMask = allowedMask;
        s.LastSnap = reqSnap;
        s.LastAllowedMask = allowedMask;
        s.PendingBouncedKey = bouncedKey ?? "";

        string body = MoveTacticJson.SerializeRequest(in reqSnap);
        AbortRequestOnly(s);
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

        if (inCombat || wasDown)
        {
            AbortForCurrent();
            outcome = MoveTacticBook.ReplyOutcome.IgnoredCancelled;
            why = inCombat ? "combat" : "down";
            return false;
        }

        if (curGoalRev != s.Book.PendingGoalRev
            || !string.Equals(curWorldGuid ?? "", s.Book.PendingWorldGuid, StringComparison.Ordinal)
            || !string.Equals(curApproachKey ?? "", s.Book.PendingApproachKey, StringComparison.Ordinal))
        {
            AIPlayerSpikeMod.Log($"MOVE-TACTIC stale-drop {Who} goalRev={curGoalRev} id={askId} pendingGoalRev={s.Book.PendingGoalRev}");
            AbortRequestOnly(s);
            s.Book.DropPending();
            return false;
        }

        if (s.Book.IsTimedOut(now))
        {
            AbortRequestOnly(s);
            outcome = s.Book.TakeReply(null, curGoalRev, curWorldGuid, curApproachKey, curAllowedMask, now, out block, out holdSec, out why);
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

    internal static void AbortForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.MoveTactic);
        if (s == null) return;
        AbortRequestOnly(s);
        s.Book.CancelPending();
        s.Book.ClearAllFailures();
        s.Active = default;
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
            s.Active = default;
        }
        a.Slots[AISlot.MoveTactic] = null;
    }

    private static void AbortRequestOnly(State s)
    {
        if (s.Req == null) return;
        try { s.Req.Abort(); s.Req.Dispose(); } catch { }
        s.Req = null;
    }
}
