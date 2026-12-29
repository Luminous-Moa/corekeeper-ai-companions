// Asynchronous UnityWebRequest client for POST /v1/boss-tactic using per-agent AISlot.BossTactic state.
using System;
using System.Text;
using Unity.Entities;
using UnityEngine.Networking;

internal static class AIBossTacticClient
{
    internal sealed class State
    {
        public readonly BossTacticBook Book = new BossTacticBook();
        public UnityWebRequest Req;
        public Entity PendingBoss;
        public string WorldGuid = "";
    }

    private static State S => AIAgent.Cur.Get<State>(AISlot.BossTactic);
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
        var s = a?.Peek<State>(AISlot.BossTactic);
        return s != null && s.Book.HasPending;
    }

    internal static int PendingAskIdForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.BossTactic);
        return s != null && s.Book.HasPending ? s.Book.PendingAskId : 0;
    }

    internal static bool CanAskBridge(float now)
        => AIPlanner.UpperUsable() && S.Book.CanAskBridge(now);

    internal static bool CanUseFallback(float now)
        => S.Book.CanUseFallback(now);

    internal static void NoteFallbackUsed(float now)
        => S.Book.NoteFallbackUsed(now);

    internal static bool TryRequest(
        Entity boss,
        int fightN,
        BossTacticTrigger trigger,
        byte allowedMask,
        in BossTacticSnapshot snap,
        float now)
    {
        if (!AIPlanner.UpperUsable()) return false;
        EnsureWorld(snap.World);
        var s = S;
        if (!s.Book.CanAskBridge(now)) return false;

        int askId = s.Book.BeginRequest(now, fightN, boss.Index, trigger, allowedMask);
        s.PendingBoss = boss;

        var reqSnap = snap;
        reqSnap.AskId = askId;
        reqSnap.FightN = fightN;
        reqSnap.LimitMs = (int)(BossTacticBook.RequestTimeoutSeconds * 1000f);
        string body = BossTacticJson.SerializeRequest(in reqSnap);

        AbortRequestOnly(s);
        var req = new UnityWebRequest(AIPlanner.BridgeUrl + "/v1/boss-tactic", "POST");
        req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
        req.downloadHandler = new DownloadHandlerBuffer();
        req.SetRequestHeader("Content-Type", "application/json");
        req.timeout = (int)BossTacticBook.RequestTimeoutSeconds + 2;
        req.SendWebRequest();
        s.Req = req;

        AIPlayerSpikeMod.Log($"BOSS-TACTIC send {Who} fight=#{fightN} id={askId} trigger={BossTacticJson.TriggerToWire(trigger)} chars={body.Length}");
        return true;
    }

    internal static bool Poll(
        Entity curBoss,
        int curFightN,
        byte currentAllowedMask,
        float now,
        out BossTacticBook.ReplyOutcome outcome,
        out BossTacticBlock block,
        out int holdSec,
        out BossTacticTrigger pendingTrigger,
        out int askId,
        out string why)
    {
        outcome = BossTacticBook.ReplyOutcome.IgnoredStale;
        block = BossTacticBlock.None;
        holdSec = 0;
        pendingTrigger = BossTacticTrigger.None;
        askId = 0;
        why = "";

        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.BossTactic);
        if (s == null || !s.Book.HasPending)
        {
            if (s != null && s.Req != null) AbortRequestOnly(s);
            return false;
        }

        pendingTrigger = s.Book.PendingTrigger;
        askId = s.Book.PendingAskId;
        int pendingFightN = s.Book.PendingFightN;
        float sentAt = s.Book.PendingSentAt;

        if (curBoss != s.PendingBoss || curFightN != pendingFightN)
        {
            AIPlayerSpikeMod.Log($"BOSS-TACTIC stale-drop {Who} fight=#{curFightN} id={askId} pendingFight=#{pendingFightN}");
            AbortRequestOnly(s);
            s.Book.DropPending();
            s.PendingBoss = Entity.Null;
            return false;
        }

        if (s.Book.IsTimedOut(now))
        {
            AbortRequestOnly(s);
            s.Book.CompleteTimeout(now);
            s.PendingBoss = Entity.Null;
            outcome = BossTacticBook.ReplyOutcome.FailedFallback;
            why = "timeout";
            AIPlayerSpikeMod.Log($"BOSS-TACTIC timeout {Who} fight=#{curFightN} id={askId} fails={s.Book.ConsecutiveFails}");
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

            BossTacticReply reply;
            if (code == 409)
                reply = new BossTacticReply { Ok = false, AskId = askId, FightN = curFightN, HttpStatus = 409, Error = "busy" };
            else if (result == UnityWebRequest.Result.Success)
                reply = BossTacticJson.ParseReply(text, code);
            else
                reply = new BossTacticReply { Ok = false, AskId = askId, FightN = curFightN, HttpStatus = code, Error = code > 0 ? "http" + code : "server" };

            float elapsedMs = (now - sentAt) * 1000f;
            outcome = s.Book.CompleteReply(reply, curFightN, curBoss.Index, currentAllowedMask, now, out block, out holdSec, out why);
            if (s.Book.HasPending) s.Book.DropPending();
            s.PendingBoss = Entity.Null;

            if (outcome == BossTacticBook.ReplyOutcome.Accepted)
                AIPlayerSpikeMod.Log($"BOSS-TACTIC done {Who} fight=#{curFightN} id={askId} block={BossTacticJson.BlockToWire(block)} hold={holdSec}s ms={elapsedMs:F0} way={reply?.Way} model={reply?.Model} why=\"{why}\"");
            else if (outcome == BossTacticBook.ReplyOutcome.IgnoredBusy)
                AIPlayerSpikeMod.Log($"BOSS-TACTIC busy {Who} fight=#{curFightN} id={askId}");
            else if (outcome == BossTacticBook.ReplyOutcome.IgnoredStale)
                AIPlayerSpikeMod.Log($"BOSS-TACTIC stale {Who} fight=#{curFightN} id={askId} why={why}");
            else if (outcome == BossTacticBook.ReplyOutcome.FailedFallback)
                AIPlayerSpikeMod.Log($"BOSS-TACTIC fail {Who} fight=#{curFightN} id={askId} err={why} fails={s.Book.ConsecutiveFails}");
            return true;
        }

        return false;
    }

    internal static void AbortForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        var s = a?.Peek<State>(AISlot.BossTactic);
        if (s == null) return;
        AbortRequestOnly(s);
        s.Book.DropPending();
        s.PendingBoss = Entity.Null;
    }

    internal static void ResetForCurrent()
    {
        var a = AIAgent.InScope ?? AIAgent.Cur;
        if (a == null) return;
        var s = a.Peek<State>(AISlot.BossTactic);
        if (s != null)
        {
            AbortRequestOnly(s);
            s.Book.Reset();
        }
        a.Slots[AISlot.BossTactic] = null;
    }

    private static void AbortRequestOnly(State s)
    {
        if (s.Req == null) return;
        try { s.Req.Abort(); s.Req.Dispose(); } catch { }
        s.Req = null;
    }
}
