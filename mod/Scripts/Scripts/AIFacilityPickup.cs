// Suppresses non-target auto-pickup during base facility recovery and selectively promotes target drops via ForcePickUp.
using System;
using System.Collections.Generic;
using Math = System.Math;
using ECS.Components.Interaction;
using Inventory;
using PlayerState;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

[DisableAutoCreation]
[UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
[UpdateBefore(typeof(PickUpItemSystem))]
public sealed partial class FacilityPickupSuppressPreSystem : SystemBase
{
    private EntityQuery _networkTimeQuery;
    private EntityQuery _databaseQuery;
    private EntityQuery _worldInfoQuery;
    private EntityQuery _physicsQuery;
    private EntityQuery _subMapQuery;
    private EntityQuery _playerGhostQuery;
    private EntityQuery _dropQuery;

    private ComponentLookup<ObjectCategoryTagsCD> _objectTagsLookup;
    private ComponentLookup<OverrideLegendaryForSlotRequirementsCD> _overrideTrashedLookup;
    private ComponentLookup<DirectionCD> _directionLookup;
    private ComponentLookup<ObjectDataCD> _objectDataLookup;
    private ComponentLookup<InventoryAutoTransferEnabledCD> _autoTransferLookup;
    private ComponentLookup<DoorCD> _doorLookup;
    private ComponentLookup<AffectObjectWhenMelodyPlayedCD> _melodyLookup;
    private ComponentLookup<BlockInteractionCD> _blockInteractionLookup;

    private bool _hasTileAccessor;
    private TileAccessor _tileAccessor;

    internal EntityQuery DatabaseQuery => _databaseQuery;
    internal EntityQuery WorldInfoQuery => _worldInfoQuery;
    internal EntityQuery PhysicsQuery => _physicsQuery;
    internal EntityQuery SubMapQuery => _subMapQuery;
    internal EntityQuery PlayerGhostQuery => _playerGhostQuery;
    internal EntityQuery DropQuery => _dropQuery;

    internal ComponentLookup<ObjectCategoryTagsCD> ObjectTagsLookup => _objectTagsLookup;
    internal ComponentLookup<OverrideLegendaryForSlotRequirementsCD> OverrideTrashedLookup => _overrideTrashedLookup;
    internal ComponentLookup<DirectionCD> DirectionLookup => _directionLookup;
    internal ComponentLookup<ObjectDataCD> ObjectDataLookup => _objectDataLookup;
    internal ComponentLookup<InventoryAutoTransferEnabledCD> AutoTransferLookup => _autoTransferLookup;
    internal ComponentLookup<DoorCD> DoorLookup => _doorLookup;
    internal ComponentLookup<AffectObjectWhenMelodyPlayedCD> MelodyLookup => _melodyLookup;
    internal ComponentLookup<BlockInteractionCD> BlockInteractionLookup => _blockInteractionLookup;
    internal TileAccessor TileAccessor => _tileAccessor;

    protected override void OnCreate()
    {
        _networkTimeQuery = GetEntityQuery(ComponentType.ReadOnly<NetworkTime>());
        _databaseQuery = GetEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>());
        _worldInfoQuery = GetEntityQuery(ComponentType.ReadOnly<WorldInfoCD>());
        _physicsQuery = GetEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>());
        _subMapQuery = GetEntityQuery(ComponentType.ReadOnly<SubMapRegistry>());
        _playerGhostQuery = GetEntityQuery(ComponentType.ReadOnly<PlayerGhost>());
        _dropQuery = GetEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadWrite<PickUpItemCD>(),
                ComponentType.ReadOnly<ContainedObjectsBuffer>(),
                ComponentType.ReadOnly<LocalTransform>(),
            },
            None = new[] { ComponentType.ReadOnly<EntityDestroyedCD>() },
        });

        _objectTagsLookup = CheckedStateRef.GetComponentLookup<ObjectCategoryTagsCD>(true);
        _overrideTrashedLookup = CheckedStateRef.GetComponentLookup<OverrideLegendaryForSlotRequirementsCD>(true);
        _directionLookup = CheckedStateRef.GetComponentLookup<DirectionCD>(true);
        _objectDataLookup = CheckedStateRef.GetComponentLookup<ObjectDataCD>(true);
        _autoTransferLookup = CheckedStateRef.GetComponentLookup<InventoryAutoTransferEnabledCD>(true);
        _doorLookup = CheckedStateRef.GetComponentLookup<DoorCD>(true);
        _melodyLookup = CheckedStateRef.GetComponentLookup<AffectObjectWhenMelodyPlayedCD>(true);
        _blockInteractionLookup = CheckedStateRef.GetComponentLookup<BlockInteractionCD>(true);
    }

    internal void UpdateLookups()
    {
        _objectTagsLookup.Update(ref CheckedStateRef);
        _overrideTrashedLookup.Update(ref CheckedStateRef);
        _directionLookup.Update(ref CheckedStateRef);
        _objectDataLookup.Update(ref CheckedStateRef);
        _autoTransferLookup.Update(ref CheckedStateRef);
        _doorLookup.Update(ref CheckedStateRef);
        _melodyLookup.Update(ref CheckedStateRef);
        _blockInteractionLookup.Update(ref CheckedStateRef);
    }

    internal void EnsureTileAccessor()
    {
        if (!_hasTileAccessor)
        {
            _tileAccessor = new TileAccessor(this);
            _hasTileAccessor = true;
        }
        else
        {
            _tileAccessor.Update(this);
        }
    }

    protected override void OnUpdate()
    {
        if (!AIFacilityPickup.IsManagedWorld(World, out bool isServer)) return;
        AIFacilityPickup.RestoreAll(World, EntityManager);
        if (_databaseQuery.IsEmptyIgnoreFilter) return;
        NetworkTime networkTime = default;
        _networkTimeQuery.TryGetSingleton(out networkTime);
        if (!FacilityPickupRules.IsPickUpTick(networkTime.ServerTick.IsValid, networkTime.ServerTick.TickIndexForValidTick)) return;
        AIFacilityPickup.OnPreUpdate(this, isServer);
    }

    protected override void OnStopRunning()
    {
        AIFacilityPickup.RestoreAll(World, EntityManager);
    }

    protected override void OnDestroy()
    {
        _hasTileAccessor = false;
        AIFacilityPickup.RestoreAll(World, EntityManager);
    }
}

[DisableAutoCreation]
[UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
[UpdateAfter(typeof(PickUpItemSystem))]
[UpdateBefore(typeof(EndPredictedSimulationSystemGroup))]
public sealed partial class FacilityPickupSuppressPostSystem : SystemBase
{
    protected override void OnCreate()
    {
    }

    protected override void OnUpdate()
    {
        AIFacilityPickup.OnPostUpdate(World, EntityManager);
    }

    protected override void OnStopRunning()
    {
        AIFacilityPickup.RestoreAll(World, EntityManager);
    }

    protected override void OnDestroy()
    {
        AIFacilityPickup.RestoreAll(World, EntityManager);
    }
}

public static class AIFacilityPickup
{
    private enum PromoteKind
    {
        Facility = 0,
        DigFill = 1,
        Give = 2,
        ExpeditionAllowed = 3,
    }

    private struct SavedPlayer
    {
        public Entity Entity;
        public int OrigCond;
        public float OrigDist;
    }

    private struct SavedGiveDrop
    {
        public Entity Entity;
        public PickUpItemCD Original;
    }

    private struct SavedSelfDrop
    {
        public Entity Entity;
        public Entity TargetEntity;
        public PickUpItemState ExpectedState;
    }

    private struct PromotedFacility
    {
        public Entity Entity;
        public AIAgent Agent;
        public Entity TargetEntity;
        public FacilityDrop Drop;
        public FacilityGone Line;
    }

    private struct AllowedFacility
    {
        public int PriorityRank;
        public FacilityDrop Drop;
        public FacilityGone Line;
    }

    private struct PendingPromotion
    {
        public Entity Entity;
        public SuppressedEntry Entry;
        public PromoteKind Kind;
        public PickUpItemCD Original;
        public ObjectID ItemId;
        public float3 ItemPos;
        public int PriorityRank;
        public float DistSq;
        public int Amount;
        public FacilityDrop FacilityDrop;
        public FacilityGone FacilityLine;
    }

    private struct InFlightFacility
    {
        public Entity Entity;
        public PickUpItemCD PickUp;
        public int PriorityRank;
        public float DistSq;
        public int Amount;
        public FacilityDrop Drop;
        public FacilityGone Line;
    }

    private struct CandidateMeta
    {
        public SuppressedEntry Entry;
        public PromoteKind Kind;
        public AllowedFacility Facility;
        public float DistSq;
    }

    private struct NonSuppressedPlayer
    {
        public Entity Entity;
        public float3 PlayerPos;
        public float3 PickupPos;
        public float OrigDist;
        public float OrigDistSq;
    }

    private sealed class SuppressedEntry
    {
        public SuppressMode Mode;
        public AIAgent Agent;
        public Entity ServerEntity;
        public FacilityPickupDecision Decision;
        public ObjectID GoalItem;
        public bool HasDigFillMine;
        public ObjectID DigFillWallObj;
        public int2 DigFillTile;
        public AISkill RunningSkill;
        public Dictionary<Entity, AllowedFacility> AllowedFacilityMap;
        public bool Active;
        public float OrigDist;
        public float3 PlayerPos;
        public float3 PickupPos;
        public int Hunger = -1;
        public int InFlightOrPickedFacilityCount;
        public int InFlightOrPickedDigFillCount;
        public int RemainingFacilityCap;
        public int RemainingDigFillCap;
        public ObjectID ActiveGiveItem;
        public readonly HashSet<ObjectID> ClientAllowedExtraItems = new HashSet<ObjectID>();
        public readonly HashSet<ObjectID> ClientBlockedItems = new HashSet<ObjectID>();
        public readonly List<(float2 xz, ObjectID id)> ClientAllowedDropSpots = new List<(float2, ObjectID)>();
        public readonly List<InFlightFacility> InFlightFacilities = new List<InFlightFacility>();
        public readonly List<PendingPromotion> FacilityWins = new List<PendingPromotion>();
        public readonly List<PendingPromotion> DigFillWins = new List<PendingPromotion>();
        public readonly List<PendingPromotion> ExpeditionWins = new List<PendingPromotion>();
    }

    private sealed class ClientSuppressEntry
    {
        public SuppressMode Mode;
        public Unity.Entities.Hash128 PlayerGuid;
        public bool AllowTargetFacilityPickup;
        public ObjectID GoalItem;
        public bool AllowDigFillPickup;
        public ObjectID DigFillWallObj;
        public ObjectID ActiveGiveItem;
        public readonly HashSet<ObjectID> ExtraAllowedItems = new HashSet<ObjectID>();
        public readonly HashSet<ObjectID> BlockedItems = new HashSet<ObjectID>();
        public readonly List<(float2 xz, ObjectID id)> AllowedDropSpots = new List<(float2, ObjectID)>();

        public bool IsAllowedItem(ObjectID id)
        {
            if (id == ObjectID.None) return false;
            if (AllowTargetFacilityPickup && id == GoalItem) return true;
            if (AllowDigFillPickup && id == DigFillWallObj) return true;
            if (ActiveGiveItem != ObjectID.None && id == ActiveGiveItem) return true;
            return ExtraAllowedItems.Contains(id);
        }

        public bool IsExpeditionDropAllowed(ObjectID id, float2 dropXz)
        {
            if (id == ObjectID.None) return false;
            if (!BlockedItems.Contains(id)) return true;
            for (int i = 0; i < AllowedDropSpots.Count; i++)
            {
                var spot = AllowedDropSpots[i];
                if (spot.id == id && FacilityPickupRules.IsWithinClientAllowedSpot(dropXz.x, dropXz.y, spot.xz.x, spot.xz.y))
                    return true;
            }
            return false;
        }
    }

    private static World _serverWorld;
    private static World _clientWorld;
    private static bool _serverBroken;
    private static bool _clientBroken;

    private static readonly List<SavedPlayer> _serverSavedPlayers = new List<SavedPlayer>();
    private static readonly List<SavedPlayer> _clientSavedPlayers = new List<SavedPlayer>();
    private static readonly List<SuppressedEntry> _suppressed = new List<SuppressedEntry>();
    private static readonly List<SuppressedEntry> _mode2Candidates = new List<SuppressedEntry>();
    private static readonly Dictionary<Entity, SuppressedEntry> _suppressedByEntity = new Dictionary<Entity, SuppressedEntry>();
    private static readonly List<NonSuppressedPlayer> _nonSuppressedPlayers = new List<NonSuppressedPlayer>();
    private static readonly HashSet<Entity> _nativeForcedDrops = new HashSet<Entity>();
    private static readonly List<PromotedFacility> _promotedFacilities = new List<PromotedFacility>();
    private static readonly List<SavedGiveDrop> _savedGiveDrops = new List<SavedGiveDrop>();
    private static readonly List<SavedSelfDrop> _savedSelfDrops = new List<SavedSelfDrop>();
    private static readonly List<ClientSuppressEntry> _clientSnapshot = new List<ClientSuppressEntry>();
    private static readonly Dictionary<Entity, ClientSuppressEntry> _clientMatched = new Dictionary<Entity, ClientSuppressEntry>();
    private static readonly List<FacilityPickupCandidate> _dropCandidates = new List<FacilityPickupCandidate>();
    private static readonly List<CandidateMeta> _dropCandidateMeta = new List<CandidateMeta>();
    private static readonly List<PendingPromotion> _givePromotions = new List<PendingPromotion>();
    private static readonly List<PendingPromotion> _finalPromotions = new List<PendingPromotion>();
    private static readonly List<Entity> _staleNativeDrops = new List<Entity>();
    private static readonly Dictionary<string, (bool suppress, FacilitySuppressReason reason)> _lastLogState =
        new Dictionary<string, (bool suppress, FacilitySuppressReason reason)>(StringComparer.Ordinal);

    /// <summary>Registers the pre/post suppression systems once per active server and client world.</summary>
    public static void Frame(World server, World client)
    {
        if (server != null && server.IsCreated && _serverWorld != server)
        {
            _serverWorld = server;
            _serverBroken = false;
            ClearServerRuntimeState();
            try
            {
                RegisterSystems(server);
            }
            catch (Exception e)
            {
                MarkBroken(true, e);
            }
        }
        if (client != null && client.IsCreated && _clientWorld != client)
        {
            _clientWorld = client;
            _clientBroken = false;
            _clientSavedPlayers.Clear();
            _clientMatched.Clear();
            try
            {
                RegisterSystems(client);
            }
            catch (Exception e)
            {
                MarkBroken(false, e);
            }
        }
    }

    public static void Clear()
    {
        _serverWorld = null;
        _clientWorld = null;
        _serverBroken = false;
        _clientBroken = false;
        ClearServerRuntimeState();
        _clientSavedPlayers.Clear();
        _clientMatched.Clear();
    }

    internal static bool IsManagedWorld(World world, out bool isServer)
    {
        if (world != null && world == _serverWorld)
        {
            isServer = true;
            return !_serverBroken;
        }
        if (world != null && world == _clientWorld)
        {
            isServer = false;
            return !_clientBroken;
        }
        isServer = false;
        return false;
    }

    private static void ClearServerRuntimeState()
    {
        _serverSavedPlayers.Clear();
        _suppressed.Clear();
        _mode2Candidates.Clear();
        _suppressedByEntity.Clear();
        _nonSuppressedPlayers.Clear();
        _nativeForcedDrops.Clear();
        _promotedFacilities.Clear();
        _savedGiveDrops.Clear();
        _savedSelfDrops.Clear();
        _clientSnapshot.Clear();
        _lastLogState.Clear();
    }

    private static void RegisterSystems(World world)
    {
        bool added = false;
        var simulation = world.GetOrCreateSystemManaged<PredictedSimulationSystemGroup>();
        if (world.GetExistingSystemManaged<FacilityPickupSuppressPreSystem>() == null)
        {
            var pre = world.GetOrCreateSystemManaged<FacilityPickupSuppressPreSystem>();
            simulation.AddSystemToUpdateList(pre);
            added = true;
        }
        if (world.GetExistingSystemManaged<FacilityPickupSuppressPostSystem>() == null)
        {
            var post = world.GetOrCreateSystemManaged<FacilityPickupSuppressPostSystem>();
            simulation.AddSystemToUpdateList(post);
            added = true;
        }
        if (added) simulation.SortSystems();
    }

    private static void MarkBroken(bool isServer, Exception e)
    {
        if (isServer)
        {
            if (_serverBroken) return;
            _serverBroken = true;
            _clientSnapshot.Clear();
        }
        else
        {
            if (_clientBroken) return;
            _clientBroken = true;
        }
        AIPlayerSpikeMod.LogError("facility pickup: off for this world", e);
    }

    internal static void OnPreUpdate(FacilityPickupSuppressPreSystem pre, bool isServer)
    {
        var world = pre.World;
        var em = pre.EntityManager;
        try
        {
            if (!isServer)
            {
                RunClientPre(pre, em);
                return;
            }
            RunServerPre(pre, world, em);
        }
        catch (Exception e)
        {
            try { RestoreAll(world, em); } catch { }
            MarkBroken(isServer, e);
        }
    }

    internal static void OnPostUpdate(World world, EntityManager em)
    {
        if (!IsManagedWorld(world, out bool isServer)) return;
        var savedPlayers = isServer ? _serverSavedPlayers : _clientSavedPlayers;
        if (savedPlayers.Count == 0 && (!isServer || (_promotedFacilities.Count == 0 && _savedGiveDrops.Count == 0 && _savedSelfDrops.Count == 0)))
            return;
        try
        {
            if (isServer && _promotedFacilities.Count > 0)
            {
                em.CompleteAllTrackedJobs();
                for (int i = 0; i < _promotedFacilities.Count; i++)
                {
                    var p = _promotedFacilities[i];
                    if (!em.Exists(p.Entity) || !em.HasComponent<PickUpItemCD>(p.Entity)) continue;
                    var cur = em.GetComponentData<PickUpItemCD>(p.Entity);
                    if ((cur.state == PickUpItemState.IsBeingPickedUp || cur.state == PickUpItemState.HasBeenPickedUp)
                        && cur.targetEntity == p.TargetEntity)
                    {
                        using (AIAgent.Enter(p.Agent))
                            AIPlaceGoal.NotePickedDrop(p.Drop, p.Line);
                    }
                }
                _promotedFacilities.Clear();
            }
            RestoreAll(world, em);
        }
        catch (Exception e)
        {
            try { RestoreAll(world, em); } catch { }
            MarkBroken(isServer, e);
        }
    }

    internal static void RestoreAll(World world, EntityManager em)
    {
        if (world == null) return;
        bool isServer = world == _serverWorld;
        bool isClient = world == _clientWorld;
        if (!isServer && !isClient) return;

        var savedPlayers = isServer ? _serverSavedPlayers : _clientSavedPlayers;
        bool hasWork = savedPlayers.Count > 0
            || (isServer && (_savedGiveDrops.Count > 0 || _savedSelfDrops.Count > 0 || _promotedFacilities.Count > 0));
        if (!hasWork) return;

        if (world.IsCreated)
        {
            em.CompleteAllTrackedJobs();
            RestoreSavedPlayers(em, savedPlayers);
            if (isServer)
            {
                for (int i = 0; i < _savedGiveDrops.Count; i++)
                {
                    var d = _savedGiveDrops[i];
                    if (!em.Exists(d.Entity) || !em.HasComponent<PickUpItemCD>(d.Entity)) continue;
                    var cur = em.GetComponentData<PickUpItemCD>(d.Entity);
                    if (cur.state == PickUpItemState.None || cur.state == PickUpItemState.ForcePickUp)
                        em.SetComponentData(d.Entity, d.Original);
                }
                for (int i = 0; i < _savedSelfDrops.Count; i++)
                {
                    var d = _savedSelfDrops[i];
                    if (!em.Exists(d.Entity) || !em.HasComponent<PickUpItemCD>(d.Entity)) continue;
                    var cur = em.GetComponentData<PickUpItemCD>(d.Entity);
                    if (cur.state == PickUpItemState.None)
                    {
                        cur.state = d.ExpectedState;
                        cur.targetEntity = d.TargetEntity;
                        cur.ignoreRayChecksForPickup = false;
                        cur.allowPullLootToDeadPlayer = false;
                        em.SetComponentData(d.Entity, cur);
                    }
                }
            }
        }

        savedPlayers.Clear();
        if (isServer)
        {
            _savedGiveDrops.Clear();
            _savedSelfDrops.Clear();
            _promotedFacilities.Clear();
        }
    }

    private static void RestoreSavedPlayers(EntityManager em, List<SavedPlayer> savedPlayers)
    {
        for (int i = savedPlayers.Count - 1; i >= 0; i--)
        {
            var s = savedPlayers[i];
            if (!em.Exists(s.Entity)) continue;
            if (em.HasBuffer<SummarizedConditionsBuffer>(s.Entity))
            {
                var buf = em.GetBuffer<SummarizedConditionsBuffer>(s.Entity);
                if (buf.Length > FacilityPickupRules.IncreasedPickUpRadiusIndex)
                {
                    var elem = buf[FacilityPickupRules.IncreasedPickUpRadiusIndex];
                    elem.value = s.OrigCond;
                    buf[FacilityPickupRules.IncreasedPickUpRadiusIndex] = elem;
                }
            }
            if (em.HasComponent<AutoPickUpItemCD>(s.Entity))
            {
                var auto = em.GetComponentData<AutoPickUpItemCD>(s.Entity);
                auto.pickupDistance = s.OrigDist;
                em.SetComponentData(s.Entity, auto);
            }
        }
        savedPlayers.Clear();
    }

    private static void RunClientPre(FacilityPickupSuppressPreSystem pre, EntityManager em)
    {
        if (_clientSnapshot.Count == 0) return;
        em.CompleteAllTrackedJobs();
        _clientMatched.Clear();

        using (var players = pre.PlayerGhostQuery.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < players.Length; i++)
            {
                Entity e = players[i];
                if (!em.Exists(e) || !em.HasComponent<AutoPickUpItemCD>(e) || !em.HasBuffer<SummarizedConditionsBuffer>(e)) continue;
                var guid = em.GetComponentData<PlayerGhost>(e).playerGuid;
                ClientSuppressEntry matched = null;
                for (int j = 0; j < _clientSnapshot.Count; j++)
                {
                    if (_clientSnapshot[j].PlayerGuid.Equals(guid))
                    {
                        matched = _clientSnapshot[j];
                        break;
                    }
                }
                if (matched == null) continue;
                var buf = em.GetBuffer<SummarizedConditionsBuffer>(e);
                if (buf.Length <= FacilityPickupRules.IncreasedPickUpRadiusIndex) continue;
                int origCond = buf[FacilityPickupRules.IncreasedPickUpRadiusIndex].value;
                float origDist = FacilityPickupRules.CalcPickupDistance(origCond);
                _clientSavedPlayers.Add(new SavedPlayer { Entity = e, OrigCond = origCond, OrigDist = origDist });
                var elem = buf[FacilityPickupRules.IncreasedPickUpRadiusIndex];
                elem.value = FacilityPickupRules.SuppressConditionValue;
                buf[FacilityPickupRules.IncreasedPickUpRadiusIndex] = elem;
                _clientMatched[e] = matched;
            }
        }

        if (_clientMatched.Count == 0 || pre.DropQuery.IsEmptyIgnoreFilter) return;

        using (var drops = pre.DropQuery.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < drops.Length; i++)
            {
                Entity d = drops[i];
                var pickUp = em.GetComponentData<PickUpItemCD>(d);
                if (pickUp.state != PickUpItemState.IsBeingPickedUp) continue;
                if (!_clientMatched.TryGetValue(pickUp.targetEntity, out var snap)) continue;
                var contained = em.GetBuffer<ContainedObjectsBuffer>(d, true);
                ObjectID id = contained.Length > 0 ? contained[0].objectID : ObjectID.None;
                if (snap.Mode == SuppressMode.ExpeditionSkip)
                {
                    float3 dropPos = em.GetComponentData<LocalTransform>(d).Position;
                    if (id != ObjectID.None && snap.IsExpeditionDropAllowed(id, dropPos.xz)) continue;
                }
                else
                {
                    if (id != ObjectID.None && snap.IsAllowedItem(id)) continue;
                }

                pickUp.state = PickUpItemState.None;
                pickUp.targetEntity = Entity.Null;
                pickUp.ignoreRayChecksForPickup = false;
                pickUp.allowPullLootToDeadPlayer = false;
                pickUp.additionalDistanceMoved = 0f;
                pickUp.distanceWhenStartingPickUp = 0f;
                pickUp.targetPrevPosVisually = default;
                pickUp.additionalDistanceMovedVisually = 0f;
                pickUp.distanceWhenStartingPickUpVisually = 0f;
                em.SetComponentData(d, pickUp);
            }
        }
    }

    private static void RunServerPre(FacilityPickupSuppressPreSystem pre, World server, EntityManager em)
    {
        _suppressed.Clear();
        _mode2Candidates.Clear();
        _suppressedByEntity.Clear();
        _clientSnapshot.Clear();

        var ledger = AIFacilityBook.PeekBasesKnown() ? AIFacilityBook.PeekLedger() : null;
        for (int i = 0; i < AIAgent.All.Length; i++)
        {
            var a = AIAgent.All[i];
            using (AIAgent.Enter(a))
            {
                bool joined = AIPlayerSpikeMod.IsJoined(a);
                Entity p = joined ? AIPlayerSpikeMod.ServerPlayerOf(a) : Entity.Null;
                bool alive = joined && IsPlayerAlive(em, p);
                bool inCombat = AIBrain.CombatModeOn || AIBrain.InCombatNow || AIBrain._sd
                    || AIBrain.CombatScriptInCharge || AIBrain.CombatScriptRecoveryWait
                    || AIDetonate.Locked || AIDetonate.Waiting || AITestControl.Held;

                AISkill cur = AIBody.PeekCurrent();
                bool running = cur != null && cur.Status == SkillStatus.Running;
                string skillName = !running ? null
                    : cur is BaseStepSkill ? "BaseStepSkill"
                    : cur is MaintenanceStationSkill ? "MaintenanceStationSkill"
                    : cur.GetType().Name;
                bool isGiveInv = running && cur is InventorySkill inv && inv.IsGiveMode;
                bool skillDisqualified = FacilityPickupRules.IsSkillDisqualified(skillName, isGiveInv);

                int digWallObjRaw = 0;
                int2 digWallTile = default;
                AISkill runningSkill = running ? cur : null;
                bool hasDigFillMine = runningSkill != null && runningSkill.TryGetActiveDigFillMine(out digWallObjRaw, out digWallTile);
                ObjectID digWallObj = (ObjectID)digWallObjRaw;

                AIGoal g = AIGoals.PeekGoal(a);
                GoalKind kind = g != null && g.IsReal ? g.kind : GoalKind.None;
                ObjectID goalItem = g != null ? g.item : ObjectID.None;

                bool isShape = false;
                bool placingDone = false;
                bool goalMatchesRecovery = false;
                bool immediateNextRecovery = false;
                int remainingToPlace = 0;
                int remainingToPickUp = 0;
                PlaceTarget placeTarget = null;
                (FacilityDrop drop, FacilityGone line) went = default;

                if (kind == GoalKind.Place && alive
                    && AIPlaceGoal.TryReadRecoveryPlace(server, p, out isShape, out placingDone, out int placed, out string placeBaseId, out placeTarget, out went))
                {
                    string itemName = goalItem == ObjectID.None ? "" : goalItem.ToString();
                    goalMatchesRecovery = !isShape && ledger != null
                        && FacilityPickupRules.HasOpenRecoveryLine(ledger, itemName, placeBaseId, a.Name, AIBaseStockReader.BaseOf);
                    int want = Math.Max(1, g.count);
                    remainingToPlace = Math.Max(0, want - placed);
                    AIBody.InventoryCounts(server, p).TryGetValue(goalItem, out int haveInBag);
                    remainingToPickUp = Math.Max(0, remainingToPlace - haveInBag);
                    immediateNextRecovery = AIPlanner.NextPutsBack(g);
                }

                bool hasPrepPath = false;
                bool isRecoveryTransition = false;
                if (ledger != null && (kind == GoalKind.None || FacilityPickupRules.IsPrepGoalKind(kind)))
                    AIPlanner.PeekRecoveryPrep(a, g, ledger, out hasPrepPath, out isRecoveryTransition);

                var input = new FacilityPickupInput
                {
                    Joined = joined,
                    EntityAlive = alive,
                    InCombatOrSurvival = inCombat,
                    SkillDisqualified = skillDisqualified,
                    GoalKind = kind,
                    IsShapePlace = isShape,
                    PlacingDoneOrContents = placingDone,
                    GoalMatchesRecoveryLine = goalMatchesRecovery,
                    RemainingToPlace = remainingToPlace,
                    RemainingToPickUp = remainingToPickUp,
                    ImmediateNextRecoveryPlace = immediateNextRecovery,
                    HasPrepPathToRecovery = hasPrepPath,
                    IsRecoveryPlanTransition = isRecoveryTransition,
                };
                var dec = FacilityPickupRules.Evaluate(in input);
                LogStateChange(a.Name, dec);

                if (!dec.Suppress)
                {
                    if (joined && alive && !AITestControl.Held && AIHubPolicyGame.HasAnyActiveSkip
                        && em.HasComponent<LocalTransform>(p))
                    {
                        float3 candPos = em.GetComponentData<LocalTransform>(p).Position;
                        if (!AIShare.InMainBase(candPos.x, candPos.z))
                        {
                            _mode2Candidates.Add(new SuppressedEntry
                            {
                                Mode = SuppressMode.ExpeditionSkip,
                                Agent = a,
                                ServerEntity = p,
                                GoalItem = goalItem,
                                HasDigFillMine = hasDigFillMine,
                                DigFillWallObj = digWallObj,
                                DigFillTile = digWallTile,
                                RunningSkill = runningSkill,
                            });
                        }
                    }
                    continue;
                }

                Dictionary<Entity, AllowedFacility> allowedMap = null;
                if (dec.AllowTargetFacilityPickup && placeTarget != null && goalItem != ObjectID.None)
                {
                    var dropsToPick = AIPlaceGoal.PeekDropsToPick(server, p, goalItem, placeTarget);
                    if (dropsToPick.Count > 0)
                    {
                        allowedMap = new Dictionary<Entity, AllowedFacility>(dropsToPick.Count);
                        Entity wentEntity = went.drop != null ? AIFacilityBook.EntityOf(went.drop) : Entity.Null;
                        for (int idx = 0; idx < dropsToPick.Count; idx++)
                        {
                            Entity de = AIFacilityBook.EntityOf(dropsToPick[idx].drop);
                            if (de == Entity.Null || allowedMap.ContainsKey(de)) continue;
                            int rank = wentEntity != Entity.Null && de == wentEntity ? -1 : idx;
                            allowedMap[de] = new AllowedFacility
                            {
                                PriorityRank = rank,
                                Drop = dropsToPick[idx].drop,
                                Line = dropsToPick[idx].line,
                            };
                        }
                    }
                }

                var entry = new SuppressedEntry
                {
                    Mode = SuppressMode.FacilityRecovery,
                    Agent = a,
                    ServerEntity = p,
                    Decision = dec,
                    GoalItem = goalItem,
                    HasDigFillMine = hasDigFillMine,
                    DigFillWallObj = digWallObj,
                    DigFillTile = digWallTile,
                    RunningSkill = runningSkill,
                    AllowedFacilityMap = allowedMap,
                };
                _suppressed.Add(entry);
            }
        }

        if (_suppressed.Count == 0 && _mode2Candidates.Count == 0)
        {
            _nativeForcedDrops.Clear();
            return;
        }

        em.CompleteAllTrackedJobs();
        pre.UpdateLookups();
        var database = pre.DatabaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>();
        bool guestMode = !pre.WorldInfoQuery.IsEmptyIgnoreFilter && pre.WorldInfoQuery.GetSingleton<WorldInfoCD>().guestMode;
        var sourceObserver = server.GetExistingSystemManaged<InventoryDeliverySourceObservationSystem>();

        if (_mode2Candidates.Count > 0)
        {
            if (!pre.DropQuery.IsEmptyIgnoreFilter)
            {
                using (var preDrops = pre.DropQuery.ToEntityArray(Allocator.Temp))
                {
                    for (int c = 0; c < _mode2Candidates.Count; c++)
                    {
                        var cand = _mode2Candidates[c];
                        Entity cp = cand.ServerEntity;
                        if (!em.Exists(cp) || !em.HasComponent<AutoPickUpItemCD>(cp) || !em.HasBuffer<SummarizedConditionsBuffer>(cp) || !em.HasComponent<LocalTransform>(cp))
                            continue;
                        var cbuf = em.GetBuffer<SummarizedConditionsBuffer>(cp, true);
                        if (cbuf.Length <= FacilityPickupRules.IncreasedPickUpRadiusIndex)
                            continue;
                        float3 cPlayerPos = em.GetComponentData<LocalTransform>(cp).Position;
                        if (AIShare.InMainBase(cPlayerPos.x, cPlayerPos.z))
                            continue;
                        float cOrigDist = FacilityPickupRules.CalcPickupDistance(cbuf[FacilityPickupRules.IncreasedPickUpRadiusIndex].value);
                        float cOrigDistSq = cOrigDist > 0f ? cOrigDist * cOrigDist : 0f;
                        float3 cPickupPos = GetPickupPosition(cp, cPlayerPos, database, pre.DirectionLookup, pre.ObjectDataLookup, pre.AutoTransferLookup);
                        int cHunger = em.HasComponent<HungerCD>(cp) ? em.GetComponentData<HungerCD>(cp).hunger : -1;
                        cand.Hunger = cHunger;

                        bool hasSkippedDrop = false;
                        for (int dIdx = 0; dIdx < preDrops.Length; dIdx++)
                        {
                            Entity de = preDrops[dIdx];
                            var contained = em.GetBuffer<ContainedObjectsBuffer>(de, true);
                            if (contained.Length == 0 || contained[0].objectID == ObjectID.None) continue;
                            var pickUp = em.GetComponentData<PickUpItemCD>(de);
                            if (pickUp.state == PickUpItemState.HasBeenPickedUp) continue;
                            float3 itemPos = em.GetComponentData<LocalTransform>(de).Position;
                            bool targetingMe = pickUp.targetEntity == cp
                                && (pickUp.state == PickUpItemState.IsBeingPickedUp || pickUp.state == PickUpItemState.ForcePickUp);
                            bool inRadius = cOrigDist > 0f && math.lengthsq(cPickupPos.xz - itemPos.xz) <= cOrigDistSq;
                            if (!targetingMe && !inRadius) continue;
                            ObjectID objId = contained[0].objectID;
                            if (IsMode2DigOrPullAllowed(cand, de, objId, itemPos, out _)) continue;
                            if (AIHubPolicyGame.ShouldSkipExpeditionItem(server, cand.Agent, cp, cPlayerPos, itemPos, de, objId, cHunger, null, sourceObserver))
                            {
                                hasSkippedDrop = true;
                                break;
                            }
                        }

                        if (hasSkippedDrop)
                            _suppressed.Add(cand);
                    }
                }
            }
            _mode2Candidates.Clear();
        }

        if (_suppressed.Count == 0)
        {
            _nativeForcedDrops.Clear();
            return;
        }

        for (int i = 0; i < _suppressed.Count; i++)
        {
            var entry = _suppressed[i];
            Entity p = entry.ServerEntity;
            if (!em.Exists(p) || !em.HasComponent<AutoPickUpItemCD>(p) || !em.HasBuffer<SummarizedConditionsBuffer>(p) || !em.HasComponent<LocalTransform>(p))
                continue;
            var buf = em.GetBuffer<SummarizedConditionsBuffer>(p);
            if (buf.Length <= FacilityPickupRules.IncreasedPickUpRadiusIndex) continue;

            int origCond = buf[FacilityPickupRules.IncreasedPickUpRadiusIndex].value;
            float origDist = FacilityPickupRules.CalcPickupDistance(origCond);
            entry.Active = true;
            entry.OrigDist = origDist;
            entry.PlayerPos = em.GetComponentData<LocalTransform>(p).Position;
            entry.PickupPos = GetPickupPosition(p, entry.PlayerPos, database, pre.DirectionLookup, pre.ObjectDataLookup, pre.AutoTransferLookup);
            if (entry.Mode == SuppressMode.ExpeditionSkip && entry.Hunger < 0 && em.HasComponent<HungerCD>(p))
                entry.Hunger = em.GetComponentData<HungerCD>(p).hunger;
            _suppressedByEntity[p] = entry;

            _serverSavedPlayers.Add(new SavedPlayer { Entity = p, OrigCond = origCond, OrigDist = origDist });
            var elem = buf[FacilityPickupRules.IncreasedPickUpRadiusIndex];
            elem.value = FacilityPickupRules.SuppressConditionValue;
            buf[FacilityPickupRules.IncreasedPickUpRadiusIndex] = elem;
        }

        if (_suppressedByEntity.Count == 0)
        {
            _nativeForcedDrops.Clear();
            return;
        }

        PruneNativeForcedDrops(em);

        if (!pre.DropQuery.IsEmptyIgnoreFilter)
        {
            bool hasLosContext = !pre.PhysicsQuery.IsEmptyIgnoreFilter && !pre.SubMapQuery.IsEmptyIgnoreFilter;
            CollisionWorld collisionWorld = default;
            if (hasLosContext)
            {
                collisionWorld = pre.PhysicsQuery.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
                pre.EnsureTileAccessor();
            }

            CollectNonSuppressedPlayers(pre, em, database, guestMode);

            using (var drops = pre.DropQuery.ToEntityArray(Allocator.Temp))
            {
                // Pass 1A: record game-native ForcePickUp, count HasBeenPickedUp, back up own drop block states.
                for (int i = 0; i < drops.Length; i++)
                {
                    Entity d = drops[i];
                    var contained = em.GetBuffer<ContainedObjectsBuffer>(d, true);
                    if (contained.Length == 0 || contained[0].objectID == ObjectID.None) continue;
                    var pickUp = em.GetComponentData<PickUpItemCD>(d);
                    if (!_suppressedByEntity.TryGetValue(pickUp.targetEntity, out var entry)) continue;

                    ObjectID objId = contained[0].objectID;
                    float3 itemPos = em.GetComponentData<LocalTransform>(d).Position;

                    if (pickUp.state == PickUpItemState.ForcePickUp)
                    {
                        if (entry.Mode == SuppressMode.ExpeditionSkip)
                        {
                            bool allowForce = false;
                            if (IsMode2DigOrPullAllowed(entry, d, objId, itemPos, out bool forceDigFill))
                            {
                                allowForce = true;
                                if (forceDigFill) entry.InFlightOrPickedDigFillCount++;
                            }
                            else if (!AIHubPolicyGame.ShouldSkipExpeditionItem(server, entry.Agent, entry.ServerEntity, entry.PlayerPos, itemPos, d, objId, entry.Hunger, null, sourceObserver))
                            {
                                allowForce = true;
                            }

                            if (allowForce)
                            {
                                _nativeForcedDrops.Add(d);
                                entry.ClientAllowedDropSpots.Add((itemPos.xz, objId));
                            }
                            else
                            {
                                CancelInFlightPickUp(em, d, pickUp);
                                entry.ClientBlockedItems.Add(objId);
                            }
                        }
                        else
                        {
                            _nativeForcedDrops.Add(d);
                            entry.ClientAllowedExtraItems.Add(objId);
                        }
                    }
                    else if (pickUp.state == PickUpItemState.HasBeenPickedUp)
                    {
                        if (entry.Decision.AllowTargetFacilityPickup && objId == entry.GoalItem)
                            entry.InFlightOrPickedFacilityCount += Math.Max(1, contained[0].amount);
                        if (entry.HasDigFillMine && objId == entry.DigFillWallObj
                            && math.distance(itemPos.xz, (float2)entry.DigFillTile) <= FacilityPickupRules.DigFillDropRadius)
                            entry.InFlightOrPickedDigFillCount++;
                    }
                    else if (pickUp.state == PickUpItemState.BlockPickupUntilReEnterStart
                        || pickUp.state == PickUpItemState.BlockPickupUntilReEnterHasMovedAway)
                    {
                        float distSq = math.lengthsq(entry.PlayerPos.xz - itemPos.xz);
                        var curBlock = pickUp.state == PickUpItemState.BlockPickupUntilReEnterStart
                            ? SelfDropBlockState.Start
                            : SelfDropBlockState.HasMovedAway;
                        var nextBlock = FacilityPickupRules.NextSelfDropBlock(curBlock, distSq, entry.OrigDist);
                        if (nextBlock != SelfDropBlockState.None)
                        {
                            _savedSelfDrops.Add(new SavedSelfDrop
                            {
                                Entity = d,
                                TargetEntity = entry.ServerEntity,
                                ExpectedState = nextBlock == SelfDropBlockState.Start
                                    ? PickUpItemState.BlockPickupUntilReEnterStart
                                    : PickUpItemState.BlockPickupUntilReEnterHasMovedAway,
                            });
                        }
                    }
                }

                // Pass 1B: validate in-flight IsBeingPickedUp drops and cancel non-target or excess ones.
                for (int i = 0; i < drops.Length; i++)
                {
                    Entity d = drops[i];
                    var contained = em.GetBuffer<ContainedObjectsBuffer>(d, true);
                    if (contained.Length == 0 || contained[0].objectID == ObjectID.None) continue;
                    var pickUp = em.GetComponentData<PickUpItemCD>(d);
                    if (pickUp.state != PickUpItemState.IsBeingPickedUp) continue;
                    if (!_suppressedByEntity.TryGetValue(pickUp.targetEntity, out var entry)) continue;

                    ObjectID objId = contained[0].objectID;
                    float3 itemPos = em.GetComponentData<LocalTransform>(d).Position;

                    if (entry.Mode == SuppressMode.ExpeditionSkip)
                    {
                        bool allowedMode2 = false;
                        if (IsMode2DigOrPullAllowed(entry, d, objId, itemPos, out bool inFlightDigFill))
                        {
                            allowedMode2 = true;
                            if (inFlightDigFill) entry.InFlightOrPickedDigFillCount++;
                        }
                        else if (_nativeForcedDrops.Contains(d)
                            || !AIHubPolicyGame.ShouldSkipExpeditionItem(server, entry.Agent, entry.ServerEntity, entry.PlayerPos, itemPos, d, objId, entry.Hunger, null, sourceObserver))
                        {
                            allowedMode2 = true;
                        }

                        if (allowedMode2)
                        {
                            entry.ClientAllowedDropSpots.Add((itemPos.xz, objId));
                        }
                        else
                        {
                            CancelInFlightPickUp(em, d, pickUp);
                            entry.ClientBlockedItems.Add(objId);
                        }
                        continue;
                    }

                    if (entry.Decision.AllowTargetFacilityPickup
                        && entry.AllowedFacilityMap != null && entry.AllowedFacilityMap.TryGetValue(d, out var af))
                    {
                        entry.InFlightFacilities.Add(new InFlightFacility
                        {
                            Entity = d,
                            PickUp = pickUp,
                            PriorityRank = af.PriorityRank,
                            DistSq = math.lengthsq(entry.PickupPos.xz - itemPos.xz),
                            Amount = Math.Max(1, contained[0].amount),
                            Drop = af.Drop,
                            Line = af.Line,
                        });
                        continue;
                    }

                    bool allowed = false;
                    if (entry.HasDigFillMine && objId == entry.DigFillWallObj
                        && math.distance(itemPos.xz, (float2)entry.DigFillTile) <= FacilityPickupRules.DigFillDropRadius
                        && entry.InFlightOrPickedDigFillCount < 1)
                    {
                        allowed = true;
                        entry.InFlightOrPickedDigFillCount++;
                    }
                    else if (entry.RunningSkill != null
                        && entry.RunningSkill.HasDugCellFor((int)objId, itemPos.xz, FacilityPickupRules.DigFillDropRadius))
                    {
                        allowed = true;
                        entry.ClientAllowedExtraItems.Add(objId);
                    }
                    else if (sourceObserver != null
                        && sourceObserver.TryGetActiveGiveRecipient(d, out Entity giveRecip)
                        && giveRecip == entry.ServerEntity)
                    {
                        allowed = true;
                        entry.ActiveGiveItem = objId;
                    }
                    else if (_nativeForcedDrops.Contains(d) || RootPull.IsClaimed(entry.Agent, d))
                    {
                        allowed = true;
                        entry.ClientAllowedExtraItems.Add(objId);
                    }

                    if (!allowed)
                        CancelInFlightPickUp(em, d, pickUp);
                }

                for (int i = 0; i < _suppressed.Count; i++)
                {
                    var entry = _suppressed[i];
                    if (entry.InFlightFacilities.Count > 0)
                    {
                        entry.InFlightFacilities.Sort((a, b) =>
                        {
                            int c = a.PriorityRank.CompareTo(b.PriorityRank);
                            return c != 0 ? c : a.DistSq.CompareTo(b.DistSq);
                        });
                        for (int k = 0; k < entry.InFlightFacilities.Count; k++)
                        {
                            var item = entry.InFlightFacilities[k];
                            if (entry.InFlightOrPickedFacilityCount < entry.Decision.MaxTargetPickups)
                            {
                                entry.InFlightOrPickedFacilityCount += item.Amount;
                                if (item.Drop != null)
                                {
                                    using (AIAgent.Enter(entry.Agent))
                                        AIPlaceGoal.NotePickedDrop(item.Drop, item.Line);
                                }
                            }
                            else
                            {
                                CancelInFlightPickUp(em, item.Entity, item.PickUp);
                            }
                        }
                        entry.InFlightFacilities.Clear();
                    }
                    entry.RemainingFacilityCap = Math.Max(0, entry.Decision.MaxTargetPickups - entry.InFlightOrPickedFacilityCount);
                    entry.RemainingDigFillCap = Math.Max(0, 1 - entry.InFlightOrPickedDigFillCount);
                }

                // Pass 2: collect promotion candidates with range, bag room, LOS, non-suppressed yield, and contention checks.
                _givePromotions.Clear();
                _finalPromotions.Clear();

                for (int i = 0; i < drops.Length; i++)
                {
                    Entity d = drops[i];
                    var contained = em.GetBuffer<ContainedObjectsBuffer>(d, true);
                    if (contained.Length == 0 || contained[0].objectID == ObjectID.None) continue;
                    var pickUp = em.GetComponentData<PickUpItemCD>(d);
                    if (pickUp.state == PickUpItemState.IsBeingPickedUp
                        || pickUp.state == PickUpItemState.HasBeenPickedUp
                        || pickUp.state == PickUpItemState.ForcePickUp)
                        continue;

                    ObjectDataCD objData = contained[0].objectData;
                    ObjectID objId = objData.objectID;
                    float3 itemPos = em.GetComponentData<LocalTransform>(d).Position;

                    SelfDropBlockState reEnterBlockState = pickUp.state == PickUpItemState.BlockPickupUntilReEnterStart
                        ? SelfDropBlockState.Start
                        : pickUp.state == PickUpItemState.BlockPickupUntilReEnterHasMovedAway
                            ? SelfDropBlockState.HasMovedAway
                            : SelfDropBlockState.None;
                    bool isReEnterBlocked = reEnterBlockState != SelfDropBlockState.None;
                    Entity reEnterBlockedDropper = isReEnterBlocked ? pickUp.targetEntity : Entity.Null;

                    if (isReEnterBlocked
                        && sourceObserver != null
                        && sourceObserver.TryGetActiveGiveRecipient(d, out Entity giveRecip))
                    {
                        if (_suppressedByEntity.TryGetValue(giveRecip, out var giveEntry)
                            && pickUp.targetEntity != giveEntry.ServerEntity)
                        {
                            if (giveEntry.Mode != SuppressMode.ExpeditionSkip)
                                giveEntry.ActiveGiveItem = objId;
                            if (CanPromoteCandidate(pre, em, giveEntry, objData, itemPos, database, guestMode, hasLosContext, collisionWorld, out float distSq)
                                && !(giveEntry.Mode == SuppressMode.ExpeditionSkip
                                    && ShouldYieldToNonSuppressed(pre, em, SuppressMode.ExpeditionSkip, false, objData, itemPos, distSq, database, hasLosContext, collisionWorld, reEnterBlockedDropper, reEnterBlockState)))
                            {
                                giveEntry.ActiveGiveItem = objId;
                                if (giveEntry.Mode == SuppressMode.ExpeditionSkip)
                                    giveEntry.ClientAllowedDropSpots.Add((itemPos.xz, objId));
                                _givePromotions.Add(new PendingPromotion
                                {
                                    Entity = d,
                                    Entry = giveEntry,
                                    Kind = PromoteKind.Give,
                                    Original = pickUp,
                                    ItemId = objId,
                                    ItemPos = itemPos,
                                    DistSq = distSq,
                                    Amount = Math.Max(1, contained[0].amount),
                                });
                            }
                        }
                        continue;
                    }

                    if (pickUp.state != PickUpItemState.None && !isReEnterBlocked) continue;

                    _dropCandidates.Clear();
                    _dropCandidateMeta.Clear();

                    for (int s = 0; s < _suppressed.Count; s++)
                    {
                        var entry = _suppressed[s];
                        if (!entry.Active) continue;

                        if (entry.Mode == SuppressMode.ExpeditionSkip)
                        {
                            if (isReEnterBlocked && entry.ServerEntity == pickUp.targetEntity) continue;
                            if (entry.OrigDist <= 0f) continue;
                            float rawDistSq = math.lengthsq(entry.PickupPos.xz - itemPos.xz);
                            if (!(rawDistSq < entry.OrigDist * entry.OrigDist)) continue;

                            bool isMode2DigOrPull = IsMode2DigOrPullAllowed(entry, d, objId, itemPos, out bool isMode2Dig);

                            if (!isMode2DigOrPull
                                && AIHubPolicyGame.ShouldSkipExpeditionItem(server, entry.Agent, entry.ServerEntity, entry.PlayerPos, itemPos, d, objId, entry.Hunger, null, sourceObserver))
                            {
                                entry.ClientBlockedItems.Add(objId);
                                continue;
                            }

                            if (!CanPromoteCandidate(pre, em, entry, objData, itemPos, database, guestMode, hasLosContext, collisionWorld, out float m2DistSq))
                                continue;

                            entry.ClientAllowedDropSpots.Add((itemPos.xz, objId));
                            _dropCandidates.Add(new FacilityPickupCandidate
                            {
                                DistSq = m2DistSq,
                                AgentIndex = entry.Agent.Index,
                            });
                            _dropCandidateMeta.Add(new CandidateMeta
                            {
                                Entry = entry,
                                Kind = isMode2Dig ? PromoteKind.DigFill : PromoteKind.ExpeditionAllowed,
                                Facility = default,
                                DistSq = m2DistSq,
                            });
                            continue;
                        }

                        if (isReEnterBlocked) continue;

                        AllowedFacility facInfo = default;
                        bool isFac = entry.Decision.AllowTargetFacilityPickup
                            && entry.RemainingFacilityCap > 0
                            && entry.AllowedFacilityMap != null
                            && entry.AllowedFacilityMap.TryGetValue(d, out facInfo);
                        bool isDig = !isFac
                            && entry.HasDigFillMine
                            && entry.RemainingDigFillCap > 0
                            && objId == entry.DigFillWallObj
                            && math.distance(itemPos.xz, (float2)entry.DigFillTile) <= FacilityPickupRules.DigFillDropRadius;
                        if (!isFac && !isDig) continue;

                        if (!CanPromoteCandidate(pre, em, entry, objData, itemPos, database, guestMode, hasLosContext, collisionWorld, out float distSq))
                            continue;

                        _dropCandidates.Add(new FacilityPickupCandidate
                        {
                            DistSq = distSq,
                            AgentIndex = entry.Agent.Index,
                        });
                        _dropCandidateMeta.Add(new CandidateMeta
                        {
                            Entry = entry,
                            Kind = isFac ? PromoteKind.Facility : PromoteKind.DigFill,
                            Facility = facInfo,
                            DistSq = distSq,
                        });
                    }

                    if (_dropCandidates.Count == 0) continue;

                    int winIdx = FacilityPickupRules.SelectContentionWinner(_dropCandidates);
                    if (winIdx < 0) continue;

                    var win = _dropCandidateMeta[winIdx];
                    float bestAiDistSq = _dropCandidates[winIdx].DistSq;
                    if (ShouldYieldToNonSuppressed(pre, em, win.Entry.Mode, win.Kind == PromoteKind.DigFill, objData, itemPos, bestAiDistSq, database, hasLosContext, collisionWorld, reEnterBlockedDropper, reEnterBlockState))
                        continue;

                    var promo = new PendingPromotion
                    {
                        Entity = d,
                        Entry = win.Entry,
                        Kind = win.Kind,
                        Original = pickUp,
                        ItemId = objId,
                        ItemPos = itemPos,
                        PriorityRank = win.Kind == PromoteKind.Facility ? win.Facility.PriorityRank : 0,
                        DistSq = win.DistSq,
                        Amount = Math.Max(1, contained[0].amount),
                        FacilityDrop = win.Facility.Drop,
                        FacilityLine = win.Facility.Line,
                    };
                    if (win.Kind == PromoteKind.Facility) win.Entry.FacilityWins.Add(promo);
                    else if (win.Kind == PromoteKind.DigFill) win.Entry.DigFillWins.Add(promo);
                    else win.Entry.ExpeditionWins.Add(promo);
                }

                // Apply per-AI caps in priority order.
                for (int i = 0; i < _givePromotions.Count; i++)
                    _finalPromotions.Add(_givePromotions[i]);

                for (int i = 0; i < _suppressed.Count; i++)
                {
                    var entry = _suppressed[i];
                    if (entry.FacilityWins.Count > 0 && entry.RemainingFacilityCap > 0)
                    {
                        entry.FacilityWins.Sort((a, b) =>
                        {
                            int c = a.PriorityRank.CompareTo(b.PriorityRank);
                            return c != 0 ? c : a.DistSq.CompareTo(b.DistSq);
                        });
                        int rem = entry.RemainingFacilityCap;
                        for (int k = 0; k < entry.FacilityWins.Count && rem > 0; k++)
                        {
                            var winPromo = entry.FacilityWins[k];
                            _finalPromotions.Add(winPromo);
                            rem -= winPromo.Amount;
                        }
                    }
                    if (entry.DigFillWins.Count > 0 && entry.RemainingDigFillCap > 0)
                    {
                        entry.DigFillWins.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
                        int take = Math.Min(entry.RemainingDigFillCap, entry.DigFillWins.Count);
                        for (int k = 0; k < take; k++)
                            _finalPromotions.Add(entry.DigFillWins[k]);
                    }
                    if (entry.ExpeditionWins.Count > 0)
                    {
                        entry.ExpeditionWins.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
                        for (int k = 0; k < entry.ExpeditionWins.Count; k++)
                            _finalPromotions.Add(entry.ExpeditionWins[k]);
                    }
                }

                // Pass 3: apply ForcePickUp and record post-pickup follow-up tracking.
                for (int i = 0; i < _finalPromotions.Count; i++)
                {
                    var promo = _finalPromotions[i];
                    if (promo.Kind == PromoteKind.Give
                        || promo.Original.state == PickUpItemState.BlockPickupUntilReEnterStart
                        || promo.Original.state == PickUpItemState.BlockPickupUntilReEnterHasMovedAway)
                    {
                        _savedGiveDrops.Add(new SavedGiveDrop { Entity = promo.Entity, Original = promo.Original });
                    }
                    else if (promo.Kind == PromoteKind.Facility)
                    {
                        _promotedFacilities.Add(new PromotedFacility
                        {
                            Entity = promo.Entity,
                            Agent = promo.Entry.Agent,
                            TargetEntity = promo.Entry.ServerEntity,
                            Drop = promo.FacilityDrop,
                            Line = promo.FacilityLine,
                        });
                    }

                    var next = promo.Original;
                    next.state = PickUpItemState.ForcePickUp;
                    next.targetEntity = promo.Entry.ServerEntity;
                    next.ignoreRayChecksForPickup = false;
                    next.allowPullLootToDeadPlayer = false;
                    em.SetComponentData(promo.Entity, next);

                    int2 tile = AIBody.TileOf(promo.ItemPos);
                    string kindText = promo.Kind == PromoteKind.Facility ? "facility"
                        : promo.Kind == PromoteKind.DigFill ? "digfill"
                        : promo.Kind == PromoteKind.ExpeditionAllowed ? "expedition"
                        : "give";
                    AIPlayerSpikeMod.Log($"FACILITY-PICKUP {promo.Entry.Agent.Name} force {promo.ItemId} ({tile.x},{tile.y}) kind={kindText}");
                }
            }
        }

        // Publish immutable per-tick snapshot for the client world prediction guard.
        for (int i = 0; i < _suppressed.Count; i++)
        {
            var entry = _suppressed[i];
            if (!entry.Active || !em.HasComponent<PlayerGhost>(entry.ServerEntity)) continue;
            var snap = new ClientSuppressEntry
            {
                Mode = entry.Mode,
                PlayerGuid = em.GetComponentData<PlayerGhost>(entry.ServerEntity).playerGuid,
                AllowTargetFacilityPickup = entry.Decision.AllowTargetFacilityPickup,
                GoalItem = entry.GoalItem,
                AllowDigFillPickup = entry.HasDigFillMine,
                DigFillWallObj = entry.DigFillWallObj,
                ActiveGiveItem = entry.ActiveGiveItem,
            };
            if (entry.Mode == SuppressMode.ExpeditionSkip)
            {
                foreach (var blocked in entry.ClientBlockedItems)
                    snap.BlockedItems.Add(blocked);
                for (int k = 0; k < entry.ClientAllowedDropSpots.Count; k++)
                    snap.AllowedDropSpots.Add(entry.ClientAllowedDropSpots[k]);
            }
            else
            {
                foreach (var extra in entry.ClientAllowedExtraItems)
                    snap.ExtraAllowedItems.Add(extra);
            }
            _clientSnapshot.Add(snap);
        }
    }

    private static bool IsMode2DigOrPullAllowed(
        SuppressedEntry entry,
        Entity dropEntity,
        ObjectID objId,
        float3 itemPos,
        out bool isActiveDigFillMine)
    {
        if (entry.HasDigFillMine
            && entry.InFlightOrPickedDigFillCount < 1
            && objId == entry.DigFillWallObj
            && math.distance(itemPos.xz, (float2)entry.DigFillTile) <= FacilityPickupRules.DigFillDropRadius)
        {
            isActiveDigFillMine = true;
            return true;
        }
        isActiveDigFillMine = false;
        if (entry.RunningSkill != null)
        {
            if (entry.RunningSkill.HasDugCellFor((int)objId, itemPos.xz, FacilityPickupRules.DigFillDropRadius))
                return true;
            if (entry.RunningSkill.TryGetActiveRootTile(out int2 rootTile)
                && math.distance(itemPos.xz, (float2)rootTile) <= FacilityPickupRules.ActiveRootDropRadius)
                return true;
        }
        if (RootPull.IsClaimed(entry.Agent, dropEntity))
            return true;
        return false;
    }

    private static void CancelInFlightPickUp(EntityManager em, Entity d, PickUpItemCD pickUp)
    {
        pickUp.state = PickUpItemState.None;
        pickUp.targetEntity = Entity.Null;
        pickUp.ignoreRayChecksForPickup = false;
        pickUp.allowPullLootToDeadPlayer = false;
        pickUp.additionalDistanceMoved = 0f;
        pickUp.distanceWhenStartingPickUp = 0f;
        em.SetComponentData(d, pickUp);
    }

    private static void PruneNativeForcedDrops(EntityManager em)
    {
        if (_nativeForcedDrops.Count == 0) return;
        _staleNativeDrops.Clear();
        foreach (var e in _nativeForcedDrops)
        {
            if (!em.Exists(e) || !em.HasComponent<PickUpItemCD>(e))
            {
                _staleNativeDrops.Add(e);
                continue;
            }
            var st = em.GetComponentData<PickUpItemCD>(e).state;
            if (st != PickUpItemState.ForcePickUp && st != PickUpItemState.IsBeingPickedUp)
                _staleNativeDrops.Add(e);
        }
        for (int i = 0; i < _staleNativeDrops.Count; i++)
            _nativeForcedDrops.Remove(_staleNativeDrops[i]);
    }

    private static void CollectNonSuppressedPlayers(FacilityPickupSuppressPreSystem pre, EntityManager em, PugDatabase.DatabaseBankCD database, bool guestMode)
    {
        _nonSuppressedPlayers.Clear();
        using (var players = pre.PlayerGhostQuery.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < players.Length; i++)
            {
                Entity e = players[i];
                if (_suppressedByEntity.ContainsKey(e)) continue;
                if (!IsPlayerAlive(em, e)) continue;
                if (guestMode && em.GetComponentData<PlayerGhost>(e).adminPrivileges <= 0) continue;
                if (!em.HasComponent<AutoPickUpItemCD>(e) || !em.HasComponent<LocalTransform>(e) || !em.HasBuffer<SummarizedConditionsBuffer>(e)) continue;
                var buf = em.GetBuffer<SummarizedConditionsBuffer>(e, true);
                if (buf.Length <= FacilityPickupRules.IncreasedPickUpRadiusIndex) continue;
                float origDist = FacilityPickupRules.CalcPickupDistance(buf[FacilityPickupRules.IncreasedPickUpRadiusIndex].value);
                if (origDist <= 0f) continue;
                float3 pos = em.GetComponentData<LocalTransform>(e).Position;
                float3 pickupPos = GetPickupPosition(e, pos, database, pre.DirectionLookup, pre.ObjectDataLookup, pre.AutoTransferLookup);
                _nonSuppressedPlayers.Add(new NonSuppressedPlayer
                {
                    Entity = e,
                    PlayerPos = pos,
                    PickupPos = pickupPos,
                    OrigDist = origDist,
                    OrigDistSq = origDist * origDist,
                });
            }
        }
    }

    private static bool CanPromoteCandidate(
        FacilityPickupSuppressPreSystem pre,
        EntityManager em,
        SuppressedEntry entry,
        ObjectDataCD objData,
        float3 itemPos,
        PugDatabase.DatabaseBankCD database,
        bool guestMode,
        bool hasLosContext,
        CollisionWorld collisionWorld,
        out float distSq)
    {
        distSq = float.MaxValue;
        Entity ai = entry.ServerEntity;
        if (guestMode && (!em.HasComponent<PlayerGhost>(ai) || em.GetComponentData<PlayerGhost>(ai).adminPrivileges <= 0))
            return false;
        if (entry.OrigDist <= 0f) return false;
        distSq = math.lengthsq(entry.PickupPos.xz - itemPos.xz);
        if (!(distSq < entry.OrigDist * entry.OrigDist)) return false;
        if (!HasRoomForObject(em, ai, database, pre.ObjectTagsLookup, pre.OverrideTrashedLookup, objData))
            return false;
        if (!hasLosContext) return false;
        if (LineOfSightUtility.IsLineOfSightBlocked(
            entry.PlayerPos,
            itemPos.xz,
            collisionWorld,
            pre.DoorLookup,
            pre.MelodyLookup,
            pre.BlockInteractionLookup,
            pre.TileAccessor))
            return false;
        return true;
    }

    private static bool ShouldYieldToNonSuppressed(
        FacilityPickupSuppressPreSystem pre,
        EntityManager em,
        SuppressMode mode,
        bool isDigFill,
        ObjectDataCD objData,
        float3 itemPos,
        float bestAiDistSq,
        PugDatabase.DatabaseBankCD database,
        bool hasLosContext,
        CollisionWorld collisionWorld,
        Entity reEnterBlockedDropper = default,
        SelfDropBlockState reEnterBlockState = SelfDropBlockState.None)
    {
        for (int i = 0; i < _nonSuppressedPlayers.Count; i++)
        {
            var other = _nonSuppressedPlayers[i];
            if (reEnterBlockState != SelfDropBlockState.None
                && other.Entity != Entity.Null
                && other.Entity == reEnterBlockedDropper)
            {
                float dropperPlayerDistSq = math.lengthsq(other.PlayerPos.xz - itemPos.xz);
                if (FacilityPickupRules.IsDropperBlockedThisTick(reEnterBlockState, dropperPlayerDistSq, other.OrigDist))
                    continue;
            }
            float otherDistSq = math.lengthsq(other.PickupPos.xz - itemPos.xz);
            if (!FacilityPickupRules.ShouldYieldToNonSuppressedRule(mode, isDigFill, otherDistSq, bestAiDistSq, other.OrigDistSq))
                continue;
            if (!HasRoomForObject(em, other.Entity, database, pre.ObjectTagsLookup, pre.OverrideTrashedLookup, objData)) continue;
            if (!hasLosContext) continue;
            if (LineOfSightUtility.IsLineOfSightBlocked(
                other.PlayerPos,
                itemPos.xz,
                collisionWorld,
                pre.DoorLookup,
                pre.MelodyLookup,
                pre.BlockInteractionLookup,
                pre.TileAccessor))
                continue;
            return true;
        }
        return false;
    }

    private static bool HasRoomForObject(
        EntityManager em,
        Entity player,
        PugDatabase.DatabaseBankCD database,
        ComponentLookup<ObjectCategoryTagsCD> objectTagsLookup,
        ComponentLookup<OverrideLegendaryForSlotRequirementsCD> overrideTrashedLookup,
        ObjectDataCD objData)
    {
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)
            || !em.HasBuffer<InventoryBuffer>(player)
            || !em.HasBuffer<InventorySlotRequirementBuffer>(player))
            return false;
        Entity primaryPrefab = PugDatabase.GetPrimaryPrefabEntity(objData.objectID, database.databaseBankBlob, objData.variation);
        objectTagsLookup.TryGetComponent(primaryPrefab, out var objTags);
        return InventoryUtility.HasRoomForObject(
            database,
            em.GetBuffer<ContainedObjectsBuffer>(player, true),
            em.GetBuffer<InventoryBuffer>(player, true),
            em.GetBuffer<InventorySlotRequirementBuffer>(player, true),
            overrideTrashedLookup,
            objTags,
            objData.objectID,
            objData.variation);
    }

    private static float3 GetPickupPosition(
        Entity entity,
        float3 transformPos,
        PugDatabase.DatabaseBankCD database,
        ComponentLookup<DirectionCD> directionLookup,
        ComponentLookup<ObjectDataCD> objectDataLookup,
        ComponentLookup<InventoryAutoTransferEnabledCD> autoTransferLookup)
    {
        directionLookup.TryGetComponent(entity, out var dir);
        objectDataLookup.TryGetComponent(entity, out var objData);
        return PickUpSystemHelpers.GetPickupPosition(
            entity,
            transformPos,
            objData.objectID,
            objData.variation,
            dir.direction,
            database,
            autoTransferLookup);
    }

    private static bool IsPlayerAlive(EntityManager em, Entity p)
    {
        if (p == Entity.Null || !em.Exists(p)) return false;
        if (em.HasComponent<EntityDestroyedCD>(p) && em.IsComponentEnabled<EntityDestroyedCD>(p)) return false;
        if (em.HasComponent<HealthCD>(p) && em.GetComponentData<HealthCD>(p).health <= 0) return false;
        if (em.HasComponent<PlayerStateCD>(p) && PlayerController.IsDyingOrDead(em.GetComponentData<PlayerStateCD>(p))) return false;
        return true;
    }

    private static void LogStateChange(string member, FacilityPickupDecision dec)
    {
        if (!_lastLogState.TryGetValue(member, out var prev))
        {
            _lastLogState[member] = (dec.Suppress, dec.Reason);
            if (!dec.Suppress) return;
        }
        else if (prev.suppress == dec.Suppress && prev.reason == dec.Reason)
        {
            return;
        }
        else
        {
            _lastLogState[member] = (dec.Suppress, dec.Reason);
        }
        AIPlayerSpikeMod.Log($"FACILITY-PICKUP {member} suppress={(dec.Suppress ? "on" : "off")} reason={dec.Reason}");
    }
}
