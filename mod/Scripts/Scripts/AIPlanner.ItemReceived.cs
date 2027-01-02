// Wiring for item-received / third-party give-intercept notices and direct @name hold wakes.
using System;
using System.Collections.Generic;
using Unity.Entities;

internal sealed class LightweightWakeState
{
    public long PendingItemReceivedSeq;
    public int DirectChatSeq;
    public string DirectChatSpeaker;
    public bool DirectChatWakeQueued;
    public bool DirectChatConsumed;
    public bool ReaskDirectChatOrigin;

    public void ClearDirectChat()
    {
        DirectChatSeq = 0;
        DirectChatSpeaker = null;
        DirectChatWakeQueued = false;
        DirectChatConsumed = false;
    }

    public void Clear()
    {
        PendingItemReceivedSeq = 0;
        ClearDirectChat();
        ReaskDirectChatOrigin = false;
    }
}

public static partial class AIPlanner
{
    public const string ItemReceivedTrigger = "item_received";
    public const string ChatWakeTrigger = "chat_wake";

    private static readonly DirectMentionWakeTracker _mentionWake = new DirectMentionWakeTracker();

    internal static void OnItemReceived(string fromId, string fromName, string toId, string itemId, int count, float now)
    {
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId) || string.IsNullOrEmpty(itemId) || count <= 0)
            return;
        if (string.Equals(fromId, toId, StringComparison.Ordinal)) return;
        var toAgent = AIAgent.ById(toId);
        if (toAgent == null || !AIPlayerSpikeMod.IsJoined(toAgent)) return;
        using (AIAgent.Enter(toAgent))
        {
            S.ItemReceived.Add(fromId, fromName, itemId, count, now, intercepted: false);
        }
    }

    internal static void OnGiveInterceptedByOther(string fromId, string takerId, string intendedName, string itemId, int count, float now)
    {
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(takerId) || string.IsNullOrEmpty(itemId) || count <= 0)
            return;
        if (string.Equals(fromId, takerId, StringComparison.Ordinal)) return;
        var takerAgent = AIAgent.ById(takerId);
        if (takerAgent == null || !AIPlayerSpikeMod.IsJoined(takerAgent)) return;
        string fromName = MemberNameOf(fromId);
        using (AIAgent.Enter(takerAgent))
        {
            S.ItemReceived.Add(fromId, fromName, itemId, count, now, intercepted: true, intendedName: intendedName);
        }
    }

    internal static void TickItemReceived(World server, Entity player, float now)
    {
        var cur = AIAgent.Cur;
        var ready = S.ItemReceived.DrainReady(now);
        long maxSeq = 0;
        for (int i = 0; i < ready.Count; i++)
        {
            var b = ready[i];
            var copy = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in b.Items) copy[kv.Key] = kv.Value;
            long seq = AddEventRecord(
                EventRecord.BaseWorldItemReceived(b.SenderName, b.Intercepted, b.IntendedName, copy, UnixNow, AIBrain.GoalRevision),
                force: true);
            if (seq > maxSeq) maxSeq = seq;
            AIPlayerSpikeMod.Log($"ITEM-RECV {cur?.Name}: recorded {(b.Intercepted ? "intercept" : "give")} from {b.SenderName} ({b.Items.Count} kind(s), seq={seq})");
        }

        if (maxSeq > 0 && cur != null)
        {
            if (AIGravePickupNotice.ShouldLightweightWake(
                AIPlayerSpikeMod.IsJoined(cur), AITestControl.UpperOff, AITestControl.Held,
                Watching, AIBrain.InCombatNow, S.Delivery != null, S.Inbox.HasPending))
            {
                S.Inbox.Put(new PlanTrigger(ItemReceivedTrigger));
            }
            else if (AIPlayerSpikeMod.IsJoined(cur) && !AITestControl.UpperOff && !AITestControl.Held && Watching && !AIBrain.InCombatNow)
            {
                S.LightweightWake.PendingItemReceivedSeq = Math.Max(S.LightweightWake.PendingItemReceivedSeq, maxSeq);
            }
        }

        long pendSeq = S.LightweightWake.PendingItemReceivedSeq;
        if (pendSeq > 0)
        {
            if (pendSeq <= S.LastAnsweredEventSeq || !Watching || AITestControl.UpperOff || AITestControl.Held || AIBrain.InCombatNow)
            {
                S.LightweightWake.PendingItemReceivedSeq = 0;
            }
            else if (cur != null && AIGravePickupNotice.ShouldLightweightWake(
                AIPlayerSpikeMod.IsJoined(cur), AITestControl.UpperOff, AITestControl.Held,
                Watching, AIBrain.InCombatNow, S.Delivery != null, S.Inbox.HasPending))
            {
                S.LightweightWake.PendingItemReceivedSeq = 0;
                S.Inbox.Put(new PlanTrigger(ItemReceivedTrigger));
            }
        }
    }

    private static bool TryDirectMentionHoldWake(string speakerId, List<string> mentioned, bool mentionAll, int mentionChatSeq, float now)
    {
        if (string.IsNullOrEmpty(speakerId) || mentionChatSeq <= 0) return false;
        if (mentionAll || mentioned.Count != 1 || mentioned[0] == speakerId) return false;
        string targetId = mentioned[0];
        if (_coopBoard.SharesActiveRequest(speakerId, targetId) || _coopBoard.HasPendingAlertsFor(targetId, null)) return false;

        var target = AIAgent.ById(targetId);
        if (!IsPureHeldWatch(target)) return false;
        var st = target.Peek<State>(AISlot.Planner);
        if (st == null || st.CoopAlert.HasPending) return false;

        bool targetAllowed;
        using (AIAgent.Enter(target))
            targetAllowed = !AITestControl.UpperOff && !AITestControl.Held;
        if (!targetAllowed) return false;
        if (!_mentionWake.CanWake(speakerId, targetId, now)) return false;
        if (st.Delivery == null && st.Inbox.HasPending)
        {
            st.LightweightWake.DirectChatSeq = Math.Max(st.LightweightWake.DirectChatSeq, mentionChatSeq);
            if (st.Inbox.Pending.Kind != ChatWakeTrigger)
                st.LightweightWake.DirectChatWakeQueued = false;
            return false;
        }

        st.LightweightWake.DirectChatSeq = Math.Max(st.LightweightWake.DirectChatSeq, mentionChatSeq);
        st.LightweightWake.DirectChatSpeaker = speakerId;
        st.LightweightWake.DirectChatWakeQueued = true;
        st.LightweightWake.DirectChatConsumed = false;
        if (st.Delivery == null)
            st.Inbox.Put(new PlanTrigger(ChatWakeTrigger));
        AIPlayerSpikeMod.Log($"CHAT-WAKE {MemberNameOf(speakerId)} -> {target.Name}: direct @mention queued (inFlight={(st.Delivery != null ? 1 : 0)})");
        return true;
    }

    internal static void TickDirectChatWake(float now)
    {
        var lw = S.LightweightWake;
        if (lw.DirectChatSeq <= 0) return;
        if (lw.DirectChatSeq <= S._chatSeen || !Watching || AITestControl.UpperOff || AITestControl.Held)
        {
            lw.ClearDirectChat();
            return;
        }
        if (S.Delivery != null) return;
        var cur = AIAgent.Cur;
        if (cur == null || !IsPureHeldWatch(cur) || S.CoopAlert.HasPending
            || _coopBoard.HasPendingAlertsFor(cur.Id, null)
            || _coopBoard.SharesActiveRequest(lw.DirectChatSpeaker, cur.Id))
        {
            lw.ClearDirectChat();
            return;
        }
        if (S.Inbox.HasPending) return;
        if (!lw.DirectChatWakeQueued || lw.DirectChatConsumed || !_mentionWake.CanWake(lw.DirectChatSpeaker, cur.Id, now))
        {
            lw.ClearDirectChat();
            return;
        }
        S.Inbox.Put(new PlanTrigger(ChatWakeTrigger));
    }

    private static bool CanDispatchDirectChatWake(float now)
    {
        var cur = AIAgent.Cur;
        var lw = S.LightweightWake;
        if (cur == null) return false;
        if (lw.DirectChatConsumed) return true;
        return !string.IsNullOrEmpty(lw.DirectChatSpeaker) && _mentionWake.CanWake(lw.DirectChatSpeaker, cur.Id, now);
    }

    private static void ConsumeDirectChatWakeOnDispatch(float now)
    {
        var cur = AIAgent.Cur;
        var lw = S.LightweightWake;
        if (cur == null || lw.DirectChatConsumed) return;
        if (!string.IsNullOrEmpty(lw.DirectChatSpeaker) && _mentionWake.TryConsume(lw.DirectChatSpeaker, cur.Id, now))
            lw.DirectChatConsumed = true;
    }

    private static bool ChatWakeSendNow(float now)
    {
        var cur = AIAgent.Cur;
        var lw = S.LightweightWake;
        if (cur == null || !Watching || AITestControl.UpperOff || AITestControl.Held || !IsPureHeldWatch(cur) || !CanDispatchDirectChatWake(now))
        {
            lw.ClearDirectChat();
            return false;
        }
        return true;
    }
}
