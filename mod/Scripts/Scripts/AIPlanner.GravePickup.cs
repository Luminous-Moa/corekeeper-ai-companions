// Wiring for real-time reporting when an AI or host picks up items dropped from another player's grave.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIPlanner
{
    public const string GravePickupTrigger = "grave_pickup";

    // Records grave pickup on the picker (1.8s coalescer) and on the grave owner when in line of sight.
    internal static void OnOtherGravePicked(World server, AIAgent pickerAi, string pickerName, Entity pickerEntity,
        AIAgent ownerAi, string ownerName, Entity graveEntity, int[] graveTile, Dictionary<string, int> items)
    {
        if (items == null || items.Count == 0 || graveTile == null || graveTile.Length < 2) return;
        int gx = graveTile[0], gy = graveTile[1];

        if (pickerAi != null)
        {
            string ownerKey = ownerAi != null ? ownerAi.Id : "host";
            string displayOwner = string.IsNullOrEmpty(ownerName) ? "호스트" : ownerName;
            using (AIAgent.Enter(pickerAi))
            {
                S.GravePickup.Add(ownerKey, displayOwner, gx, gy, items, Time.realtimeSinceStartup);
            }
        }

        if (ownerAi != null && server != null && server.IsCreated)
        {
            var em = server.EntityManager;
            Entity ownerEntity = AIPlayerSpikeMod.ServerPlayerOf(ownerAi);
            if (ownerEntity != Entity.Null && em.Exists(ownerEntity) && em.HasComponent<LocalTransform>(ownerEntity)
                && AITeammates.IsTargetAlive(server, ownerEntity))
            {
                float3 ownerPos = em.GetComponentData<LocalTransform>(ownerEntity).Position;
                bool seesGrave = AIVision.CanSee(ownerPos, new float2(gx, gy));
                bool seesPicker = pickerEntity != Entity.Null && em.Exists(pickerEntity) && em.HasComponent<LocalTransform>(pickerEntity)
                    && AIVision.CanSee(ownerPos, em.GetComponentData<LocalTransform>(pickerEntity).Position.xz);
                if (seesGrave || seesPicker)
                {
                    string who = string.IsNullOrEmpty(pickerName) ? (pickerAi == null ? "호스트" : "동료") : pickerName;
                    using (AIAgent.Enter(ownerAi))
                    {
                        AIVitals.NoteOtherGravePicked(graveEntity, gx, gy, who, items);
                        AIPlayerSpikeMod.Log($"GRAVE {ownerAi.Name}: {who} picked up {items.Count} kind(s) from grave ({gx},{gy}) in view");
                    }
                }
            }
        }
    }

    // Flushes ready coalesced batches into the picker's timeline and queues a lightweight wake when idle.
    internal static void TickGravePickup(World server, Entity player, float now)
    {
        var ready = S.GravePickup.DrainReady(now);
        if (ready.Count == 0) return;
        var cur = AIAgent.Cur;
        for (int i = 0; i < ready.Count; i++)
        {
            var b = ready[i];
            var copy = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in b.Items) copy[kv.Key] = kv.Value;
            AddEventRecord(EventRecord.BaseWorldGravePicked(b.OwnerName, b.GraveX, b.GraveY, copy, UnixNow, AIBrain.GoalRevision), force: true);
            AIPlayerSpikeMod.Log($"GRAVE-PICKUP {cur?.Name}: recorded {b.OwnerName} grave ({b.GraveX},{b.GraveY}) {b.Items.Count} kind(s)");
        }
        if (cur != null && AIGravePickupNotice.ShouldLightweightWake(
            AIPlayerSpikeMod.IsJoined(cur), AITestControl.UpperOff, AITestControl.Held,
            Watching, AIBrain.InCombatNow, S.Delivery != null, S.Inbox.HasPending))
        {
            S.Inbox.Put(new PlanTrigger(GravePickupTrigger));
        }
    }

    // Re-verifies watching and combat state right before dispatching a queued lightweight trigger.
    private static bool LightweightCombatSendNow(string trigger, float now)
    {
        if (!Watching || AITestControl.UpperOff || AITestControl.Held) return false;
        if (AIBrain.InCombatNow)
        {
            _pendingTrigger = trigger;
            _retryAt = math.max(_retryAt, now + 2f);
            return false;
        }
        return true;
    }
}

public static partial class AIVitals
{
    public static void NoteOtherGravePicked(Entity graveEntity, int graveX, int graveY, string pickerName, IDictionary<string, int> items)
    {
        var loss = AIGrave.LostRecord(TrackedGraves(), graveEntity, new int2(graveX, graveY), includeGone: true);
        if (loss != null) AIDownLossRules.NotePickedBy(loss, pickerName, items);
    }

    public static Dictionary<string, int> NoteReturnedFromPicker(string pickerName, string itemId, int count)
        => AIDownLossRules.ReturnFromPicker(S.Losses, pickerName, itemId, count);
}

public static partial class AIInventory
{
    // True while another AI agent is actively running a give skill targeting recipient.
    internal static bool HasIncomingGive(Entity recipient)
    {
        if (recipient == Entity.Null) return false;
        var all = AIAgent.All;
        if (all == null) return false;
        for (int i = 0; i < all.Length; i++)
        {
            var a = all[i];
            if (a == null || ReferenceEquals(a, AIAgent.Cur)) continue;
            using (AIAgent.Enter(a))
            {
                if (AIBody.Current is InventorySkill inv && inv.Status == SkillStatus.Running && inv.IsGiveTo(recipient))
                    return true;
            }
        }
        return false;
    }
}
