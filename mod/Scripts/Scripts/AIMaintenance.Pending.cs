using System.Collections.Generic;
using Inventory;
using Unity.Entities;
using Unity.NetCode;

public static partial class AIMaintenance
{
    internal sealed class Pending
    {
        public long Run;
        public MaintenanceRequest Request;
        public ContainedObjectsBuffer Current;
        public ContainedObjectsBuffer ReceivedItem { get; private set; }
        public bool PutConfirmed { get; private set; }
        public bool TakeConfirmed { get; private set; }
        public bool Upgraded;
        // The gear found in the own upgrade slot with no request of this session behind it, in words; null: a request's own record.
        public string Leftover { get; private set; }
        public NetworkTick PostedTick { get; private set; }
        public bool Posted { get; private set; }
        public int PostedRev { get; private set; } = -1;
        public string PostedKind { get; private set; } = "";
        public CraftActionData Craft { get; private set; }
        public InventoryChangeData Change { get; private set; }
        public AIInventoryMove PutMove, TakeMove;
        public string Observation = "";
        public int RetainRunId;
        public readonly Dictionary<ObjectID, int> MaterialsBefore = new Dictionary<ObjectID, int>();
        // The cost items the bag alone could not pay when the request was posted: what the station's chests held of them, and those chests.
        public readonly Dictionary<ObjectID, int> NearBefore = new Dictionary<ObjectID, int>();
        public List<Entity> NearChests;
        public bool DrewNear => NearBefore.Count > 0;
        // Material deltas frozen when the level change was seen so a later repair or pickup does not enter them.
        public MaintenanceMaterialDelta[] MaterialDeltas;
        // Recovery became impossible as seen now (the player's own upgrade slot no longer holds the item; D5 2026-11-10:
        // the item never sits in the forge, so a missing forge does not lose it).
        public string Lost;
        // True only when the most recent observation directly confirmed loss rather than holding due to read or slot mismatch.
        public bool LostFresh;
        // A repair was posted while this upgrade's level change was not seen yet: its material use may be in MaterialFact.
        public bool RepairBeforeLevel;
        // Review-2 N4: the own take was processed and the item came to this player but the exact receipt slot no longer
        // shows it (moved, worn, stored right after). The pending ends with this fact instead of staying forever.
        public string OwnTakeDone;
        // Review-3 R2: how many of the exact item the player held when the take was posted, and whether one more was
        // ever seen on the player after it. Only that seen arrival makes the take "received"; otherwise it is a loss.
        public int HeldBeforeTake;
        public bool TakeArrivedSeen;
        // 분해대 되찾기 자동 (2026-11-25): the takes the code started for this put that failed, when the last one failed and
        // why, and the words of the last verdict for the report's salvage line (AIMaintenanceRules.AutoTakeNote; "" = none)
        public int AutoFails, AutoFailRev;   // 검수 하-4: the goal revision of the fails (a new goal counts again)
        public int AutoFailsAll;             // 재검수 하-R2: every failure of this put (any goal)
        public int AutoLetGos, AutoLetGoRev; // 재검수 하-R1: takes let go for danger / a fight, under that goal revision
        public float AutoLetGoAt;
        public float AutoFailAt;
        public string AutoLastFail = "", AutoNote = "";
        public JudgedEntry Mark;   // a salvage: the gear ledger's record of the item put (null: none)

        // The record of gear the own upgrade slot holds: it is there, and nothing is known of its level change or its costs.
        internal static Pending InSlot(long run, MaintenanceRequest request, string name)
            => new Pending { Run = run, Request = request, Current = request.BeforeItem, PutConfirmed = true, Leftover = name };

        internal void RecordPost(NetworkTick tick, InventoryChangeData change, string kind)
        {
            Change = change;
            RecordPost(tick, kind);
        }
        internal void RecordPost(NetworkTick tick, CraftActionData craft)
        {
            Craft = craft;
            RecordPost(tick, "craft");
        }
        private void RecordPost(NetworkTick tick, string kind)
        {
            Posted = true;
            PostedRev = AIGoals.GoalRevision;
            PostedTick = tick;
            PostedKind = kind;
        }
        internal void SetObservation(string obs)
        {
            Observation = obs ?? "";
            RetainRunId = 0;
        }
        internal void RetainSalvageInput()
        {
            PostedKind = "put";
            SetObservation("분해 요청 처리 뒤에도 분해대 칸에 넣은 그대로 있음; 되찾기 가능");
        }
        internal void ConfirmForgePut(World world)
        {
            PutConfirmed = true;
            if (AIInventory.Read(world, Request.Player, Request.InputSlot, out var put)) Current = put;
            NoteGearMove(Request.SourceSlot, Request.BeforeItem, GearSlotChangeKind.MovedToStation);
        }
        internal void ConfirmSalvagePut(ContainedObjectsBuffer put, string seenOnlyInStation = null)
        {
            PutConfirmed = true; Current = put;
            SetObservation(seenOnlyInStation ?? "투입의 가방 칸 감소/분해대 칸 증가1 확인");
            if (Request != null) NoteGearMove(Request.SourceSlot, Request.BeforeItem, GearSlotChangeKind.MovedToStation);
        }
        internal bool ConfirmForgeTake(World world, AIInventoryMove move)
        {
            if (!AIInventory.Read(world, move.toEntity, move.to, out var received) || !move.MatchesEquipmentReceipt(received) || !move.beforeFrom.EqualsExact(Current)) return false;
            ReceivedItem = received;
            TakeConfirmed = true;
            NoteGearMove(move.to, received, GearSlotChangeKind.TakenFromStation);
            return true;
        }
    }
}
