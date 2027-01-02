// World-scoped runtime synchronization, auto-release evaluation, world_facts.hub capture,
// and expedition item skip judgement for the base hub policy.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIHubPolicyGame
{
    private static string _worldId = "";
    private static bool _loaded;
    private static bool _futureVersion;
    private static bool _hubOn;
    private static HubPolicyState _state = new HubPolicyState();
    private static bool _hasLastStamp;
    private static HubAutoReleaseStamp _lastStamp;
    private static bool _stockReady;

    private static readonly Dictionary<string, int> _sharedStock = new Dictionary<string, int>(StringComparer.Ordinal);
    private static readonly List<(string Item, int Current, int ResumeBelow)> _newlyReleasedScratch = new List<(string, int, int)>();
    private static readonly List<AIAgent> _joinedScratch = new List<AIAgent>(4);

    public static bool HubOn => _hubOn;
    public static bool HasAnyActiveSkip => _loaded && _state.HasActiveSkip(_hubOn);

    public static bool IsActiveSkip(string itemName) =>
        _loaded && _state.IsSkippedItem(_hubOn, itemName);

    private static string PolicyPath(string worldId) =>
        Path.Combine(Application.persistentDataPath, "AIPlayers", worldId, HubPolicyStore.FileName);

    public static bool EnsureLoaded(string worldId)
    {
        if (string.IsNullOrEmpty(worldId)) return false;
        if (_loaded && string.Equals(_worldId, worldId, StringComparison.Ordinal)) return true;

        if (_loaded && !string.IsNullOrEmpty(_worldId))
        {
            try { AIRecords.Writer.WaitPath(PolicyPath(_worldId), 5000); } catch { }
        }

        ClearMemoryOnly();
        _worldId = worldId;
        _loaded = true;

        string path = PolicyPath(worldId);
        try
        {
            AIRecords.WaitPath(path, "hub-policy.load");
            if (new FileInfo(path).Exists)
            {
                string text = File.ReadAllText(path, Encoding.UTF8);
                var res = HubPolicyStore.LoadPolicy(text, out var loadedState);
                if (res == HubPolicyLoadResult.Ok)
                {
                    _state = loadedState;
                }
                else if (res == HubPolicyLoadResult.FutureVersion)
                {
                    _futureVersion = true;
                    _state = new HubPolicyState();
                    AIPlayerSpikeMod.Log($"[HUB] hub-policy.json has newer version; keeping read-only fallback for world={worldId}");
                }
                else if (res == HubPolicyLoadResult.Corrupt)
                {
                    _state = new HubPolicyState();
                    AIPlayerSpikeMod.Log($"[HUB] hub-policy.json unreadable; starting empty for world={worldId}");
                }
            }
        }
        catch (Exception e)
        {
            _state = new HubPolicyState();
            AIPlayerSpikeMod.LogError("hub: failed to load hub-policy.json", e);
        }

        _hubOn = _state.InitialHubOn;
        if (_hubOn)
        {
            AIPlayerSpikeMod.Log($"[HUB] loaded policy world={worldId} rev={_state.Rev} skip={_state.SkipOrder.Count} released={_state.Released.Count}");
        }
        return true;
    }

    public static void Reset()
    {
        if (!_loaded && string.IsNullOrEmpty(_worldId)) return;
        if (!string.IsNullOrEmpty(_worldId))
        {
            try { AIRecords.Writer.WaitPath(PolicyPath(_worldId), 5000); } catch { }
        }
        ClearMemoryOnly();
    }

    private static void ClearMemoryOnly()
    {
        _worldId = "";
        _loaded = false;
        _futureVersion = false;
        _hubOn = false;
        _state = new HubPolicyState();
        _hasLastStamp = false;
        _lastStamp = default;
        _stockReady = false;
        _sharedStock.Clear();
        _newlyReleasedScratch.Clear();
        _joinedScratch.Clear();
    }

    private static void SaveCurrentWorld()
    {
        if (!_loaded || string.IsNullOrEmpty(_worldId) || _futureVersion) return;
        try
        {
            string path = PolicyPath(_worldId);
            string json = HubPolicyStore.WriteJson(_state);
            AIRecords.Writer.Replace(path, json, AIRecordWriter.Utf8);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("hub: failed to save hub-policy.json", e);
        }
    }

    public static void TakeBridgeHub(World server, HubReply hub)
    {
        if (hub == null) return;
        string worldId = AIPlayerSpikeMod.WorldIdNow ?? AIPlayerSpikeMod.WorldId;
        if (!string.IsNullOrEmpty(worldId))
            EnsureLoaded(worldId);

        if (!hub.On)
        {
            if (_hubOn) _hasLastStamp = false;
            _hubOn = false;
            AIBasePlan.ClearPendingHubFarmRequests();
            return;
        }

        if (!_hubOn) _hasLastStamp = false;
        _hubOn = true;

        if (_loaded && hub.Rev > _state.Rev && hub.HasSkip)
        {
            IReadOnlyList<HubSkipRule> rules = hub.HasSkipArray ? hub.Skip : null;
            if (_state.ApplyBridge(hub.Rev, rules, hub.KeepSkip))
            {
                _hasLastStamp = false;
                SaveCurrentWorld();
                AIPlayerSpikeMod.Log($"[HUB] policy rev={_state.Rev} skip={_state.SkipOrder.Count} active={_state.ActiveCount} keep_skip={(hub.KeepSkip ? 1 : 0)}");
            }
        }

        if (hub.FarmReqAt > 0 && !string.IsNullOrWhiteSpace(hub.FarmReqWhy))
        {
            AIBasePlan.TakeHubFarmRequest(server, hub);
        }
    }

    public static void Frame(World server)
    {
        string worldId = AIPlayerSpikeMod.WorldIdNow;
        if (server == null || !server.IsCreated || string.IsNullOrEmpty(worldId)) return;
        EnsureLoaded(worldId);
        TickAutoRelease(worldId);
    }

    private static void TickAutoRelease(string worldId)
    {
        bool basesLoaded = AIBase.BasesLoaded(worldId);
        var sharedBases = AIShare.SharedBases();
        ShareBase mainBase = AIShareBases.Main(sharedBases);
        string mainId = !string.IsNullOrEmpty(mainBase.Id) ? mainBase.Id : "base";

        BaseStockBase st = basesLoaded ? AIBaseStockReader.State.Get(mainId) : null;
        int curVer = basesLoaded ? (st != null ? AIBaseStockReader.State.Ver : -1) : -2;

        int unopenedMainCount = 0;
        int openedMainCount = 0;
        if (basesLoaded)
        {
            foreach (var c in AIShare.Board.Chests.Values)
            {
                if (c == null) continue;
                if (!string.Equals(AIBaseStockReader.BaseOf(c.X, c.Y), mainId, StringComparison.Ordinal)) continue;
                if (!c.Opened) unopenedMainCount++;
                else openedMainCount++;
            }
        }

        _joinedScratch.Clear();
        int noWayStamp = 0;
        foreach (var a in AIPlayerSpikeMod.Joined())
        {
            _joinedScratch.Add(a);
            using (AIAgent.Enter(a))
            {
                unchecked
                {
                    noWayStamp = (noWayStamp * 397) ^ ((a.Index + 1) * 17) ^ AIChestWay.Ver;
                }
            }
        }

        var curStamp = new HubAutoReleaseStamp
        {
            HubOn = _hubOn,
            StockVer = curVer,
            PolicyRev = _state.Rev,
            UnopenedMainCount = unopenedMainCount,
            OpenedMainCount = openedMainCount,
            NoWayStamp = noWayStamp,
        };
        if (AIHubPolicy.CanSkipAutoReleaseTick(in curStamp, in _lastStamp, _hasLastStamp))
            return;

        _lastStamp = curStamp;
        _hasLastStamp = true;

        bool stockReady = AIHubPolicy.IsStockReady(basesLoaded, st, unopenedMainCount, openedMainCount);

        _stockReady = stockReady;
        _sharedStock.Clear();

        if (!stockReady) return;

        foreach (var c in AIShare.Board.Chests.Values)
        {
            if (c == null || !c.Opened) continue;
            if (!string.Equals(AIBaseStockReader.BaseOf(c.X, c.Y), mainId, StringComparison.Ordinal)) continue;

            if (_joinedScratch.Count > 0)
            {
                bool allNoWay = true;
                var tile = new int2(c.X, c.Y);
                for (int i = 0; i < _joinedScratch.Count; i++)
                {
                    using (AIAgent.Enter(_joinedScratch[i]))
                    {
                        if (!AIChestWay.Of(tile).NoWay)
                        {
                            allNoWay = false;
                            break;
                        }
                    }
                }
                if (allNoWay) continue;
            }

            foreach (var kv in c.Items)
            {
                if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
                _sharedStock.TryGetValue(kv.Key, out int prev);
                _sharedStock[kv.Key] = prev + kv.Value;
            }
        }

        if (_hubOn && _state.Rev > 0 && _state.ActiveCount > 0)
        {
            _newlyReleasedScratch.Clear();
            if (AIHubPolicy.EvaluateAutoRelease(_state, _hubOn, true, _sharedStock, _newlyReleasedScratch))
            {
                SaveCurrentWorld();
                for (int i = 0; i < _newlyReleasedScratch.Count; i++)
                {
                    var rel = _newlyReleasedScratch[i];
                    AIPlayerSpikeMod.Log($"[HUB] auto-release {rel.Item}: main stock {rel.Current} < resume_below {rel.ResumeBelow} (rev={_state.Rev})");
                }
            }
        }
    }

    internal static WorldHubFacts CaptureWorldFacts(World server)
    {
        Dictionary<string, int> stockCopy = null;
        if (_stockReady)
        {
            stockCopy = new Dictionary<string, int>(_sharedStock.Count, StringComparer.Ordinal);
            foreach (var kv in _sharedStock)
            {
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0)
                    stockCopy[kv.Key] = kv.Value;
            }
        }

        var gearNeeded = new List<string>();
        if (server != null && server.IsCreated)
        {
            try
            {
                foreach (var g in AIGearSets.Needed(server))
                {
                    if (!string.IsNullOrEmpty(g))
                        gearNeeded.Add(g);
                }
                gearNeeded.Sort(StringComparer.Ordinal);
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError("hub: gear needed capture failed", e);
            }
        }

        var mainStations = new List<string>();
        string worldId = AIPlayerSpikeMod.WorldIdNow ?? AIPlayerSpikeMod.WorldId;
        if (!string.IsNullOrEmpty(worldId) && AIBase.BasesLoaded(worldId))
        {
            try
            {
                var sharedBases = AIShare.SharedBases();
                ShareBase mainBase = AIShareBases.Main(sharedBases);
                string mainId = !string.IsNullOrEmpty(mainBase.Id) ? mainBase.Id : AIWorldBaseSet.MainId;
                var stSeen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var st in AIShare.BaseBoardStations(s => s != null && AIBaseStockReader.BaseOf(s.X, s.Y) == mainId))
                {
                    if (!string.IsNullOrEmpty(st.Kind) && stSeen.Add(st.Kind))
                        mainStations.Add(st.Kind);
                }
                mainStations.Sort(StringComparer.Ordinal);
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError("hub: main stations capture failed", e);
            }
        }

        return new WorldHubFacts
        {
            AppliedRev = _loaded ? _state.Rev : 0,
            Released = _loaded ? _state.SortedReleased() : new List<string>(),
            StockReady = _stockReady,
            SharedStock = stockCopy,
            GearNeeded = gearNeeded,
            MainStations = mainStations,
        };
    }

    internal static bool ShouldSkipExpeditionItem(
        World server,
        AIAgent agent,
        Entity player,
        float3 agentPos,
        float3 dropPos,
        Entity dropEntity,
        ObjectID itemId,
        int hunger,
        ICollection<ObjectID> buildWanted = null,
        InventoryDeliverySourceObservationSystem sourceObserver = null)
    {
        var checkInput = new HubSkipCheckInput
        {
            ValidContext = itemId != ObjectID.None && agent != null && server != null && server.IsCreated,
        };
        if (!checkInput.ValidContext)
            return AIHubPolicy.ShouldSkipPure(in checkInput);

        string itemName = itemId.ToString();
        checkInput.ItemName = itemName;
        checkInput.DropX = dropPos.x;
        checkInput.DropZ = dropPos.z;
        checkInput.IsActiveSkip = IsActiveSkip(itemName);
        if (!checkInput.IsActiveSkip)
            return AIHubPolicy.ShouldSkipPure(in checkInput);

        checkInput.AgentInMainBase = AIShare.InMainBase(agentPos.x, agentPos.z);
        checkInput.DropInMainBase = AIShare.InMainBase(dropPos.x, dropPos.z);
        checkInput.IsActiveGiveToMe = dropEntity != Entity.Null
            && sourceObserver != null
            && sourceObserver.TryGetActiveGiveRecipient(dropEntity, out Entity recip)
            && recip == player;
        checkInput.IsOwnBoatRecovery = AIBoatRules.IsSupportedBoat((int)itemId)
            && AIBoat.IsOwnBoatDropNear(agent, itemId, dropPos, UnityEngine.Time.realtimeSinceStartup);
        checkInput.IsOwnGraveOriginDrop = dropEntity != Entity.Null
            && AIDeathWatch.Told(server, dropEntity, out var org)
            && org != null
            && org.Grave != Entity.Null
            && org.Owner == agent;
        if (!AIHubPolicy.ShouldSkipPure(in checkInput))
            return false;

        using (AIAgent.Enter(agent))
        {
            var g = AIGoals.Goal;
            bool hasRealGoal = g != null && g.IsReal;
            GoalKind gKind = hasRealGoal ? g.kind : GoalKind.None;
            string gItem = hasRealGoal && g.item != ObjectID.None ? g.item.ToString() : "";
            string gSecond = hasRealGoal ? (g.second ?? "") : "";
            bool gHasTile = false;
            int gx = 0, gy = 0;
            if (hasRealGoal && (gKind == GoalKind.Pickup || gKind == GoalKind.Grave))
                gHasTile = AIHubPolicy.ParseGoalTile(g.where, out gx, out gy);

            checkInput.HasRealGoal = hasRealGoal;
            checkInput.GoalKind = gKind;
            checkInput.GoalItem = gItem;
            checkInput.GoalSecond = gSecond;
            checkInput.GoalHasTile = gHasTile;
            checkInput.GoalX = gx;
            checkInput.GoalY = gy;

            var tracked = AIVitals.TrackedGraves();
            for (int i = 0; i < tracked.Count; i++)
            {
                if (AIHubPolicy.TrackedGraveDropProtected(tracked[i].loss, itemName, dropPos.x, dropPos.z))
                {
                    checkInput.TrackedGraveProtected = true;
                    break;
                }
            }

            checkInput.IsWantedNow = buildWanted != null ? buildWanted.Contains(itemId) : AIBrain.IsWantedNow(itemId);
            checkInput.IsBaseMissing = AIBase.HasMissing(itemId);
            checkInput.IsInKeepsPlan = AIHubPolicy.KeepsPlanUsesItem(AIPlanner.Cur?.Plan, itemName);
            checkInput.IsUnderActiveLimit = AIHubPolicy.IsUnderActiveLimit(AIExpedition.ActiveLimits(), itemName);
            checkInput.IsFollowedHostOrderItem = AIHubPolicy.HasFollowedHostOrderItem(AIPlanner.Cur?.Orders, itemName);
            checkInput.IsBagLocked = AIPlanner.LockSync().KeepOf(itemName) != 0;
            checkInput.IsHotbarPinned = AIPlanner.HotbarPinSync().IsPinned(itemName);

            if (player != Entity.Null && AIHubPolicy.ShouldSkipPure(in checkInput))
            {
                checkInput.IsUnfilledExtraGoal = AIHubPolicy.HasUnfilledExtraGoal(AIPlanner.ExtraGoalsNow(server, player), itemName);
                checkInput.AgentNeedsGearSetItem = !checkInput.IsUnfilledExtraGoal && AIGearSets.AgentNeedsItem(server, agent, player, itemName);
                if (!checkInput.IsUnfilledExtraGoal && !checkInput.AgentNeedsGearSetItem)
                {
                    checkInput.NeedsHungerFoodNow = AIFood.NeedsFood(server, player, hunger);
                    checkInput.IsEdibleHungerFood = checkInput.NeedsHungerFoodNow && AIFood.HungerAdd(server, itemId, 0) > 0;
                }
            }

            return AIHubPolicy.ShouldSkipPure(in checkInput);
        }
    }

    internal static bool ShouldSkipRecoveryDrop(
        World server,
        Entity player,
        float3 dropPos,
        Entity dropEntity,
        ObjectID itemId)
    {
        if (!HasAnyActiveSkip || itemId == ObjectID.None || server == null || !server.IsCreated || player == Entity.Null)
            return false;
        var em = server.EntityManager;
        if (!em.Exists(player))
            return false;
        AIAgent agent = AIAgent.Cur ?? AIPlayerSpikeMod.AiAgentOf(player);
        if (agent == null)
            return false;
        float3 agentPos = AIBody.Pos(server, player);
        int hunger = em.HasComponent<HungerCD>(player) ? em.GetComponentData<HungerCD>(player).hunger : -1;
        var sourceObserver = server.GetExistingSystemManaged<InventoryDeliverySourceObservationSystem>();
        return ShouldSkipExpeditionItem(server, agent, player, agentPos, dropPos, dropEntity, itemId, hunger, null, sourceObserver);
    }

    // None of the drops seen there will come into the bag (AIHubPolicy.NoDropComesIn). sawNonSkipped: one the policy does not leave, with room or not.
    internal static bool AllVisibleDropsSkippedNear(
        World server,
        Entity player,
        float2 center,
        float radius,
        out bool sawSkipped,
        out bool sawNonSkipped,
        HashSet<Entity> ignoreEntities = null)
    {
        sawSkipped = false;
        sawNonSkipped = false;
        if (server == null || !server.IsCreated || player == Entity.Null)
            return false;
        var em = server.EntityManager;
        if (!em.Exists(player))
            return false;
        if (!HasAnyActiveSkip && AIBody.BagEmptySlots(server, player) != 0)   // an empty slot takes any drop
            return false;
        AIAgent agent = AIAgent.Cur ?? AIPlayerSpikeMod.AiAgentOf(player);
        if (agent == null)
            return false;

        float3 agentPos = AIBody.Pos(server, player);
        int hunger = em.HasComponent<HungerCD>(player) ? em.GetComponentData<HungerCD>(player).hunger : -1;
        var sourceObserver = server.GetExistingSystemManaged<InventoryDeliverySourceObservationSystem>();
        var drops = new List<(Entity e, float3 pos, ObjectID id, int variation)>();

        using (var query = em.CreateEntityQuery(
            ComponentType.ReadOnly<PickUpItemCD>(),
            ComponentType.ReadOnly<ContainedObjectsBuffer>(),
            ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < entities.Length; i++)
            {
                Entity e = entities[i];
                if (ignoreEntities != null && ignoreEntities.Contains(e)) continue;
                var pickUp = em.GetComponentData<PickUpItemCD>(e);
                if (pickUp.state == PickUpItemState.HasBeenPickedUp) continue;
                float3 pos = em.GetComponentData<LocalTransform>(e).Position;
                if (math.distance(pos.xz, center) > radius) continue;
                if (!AIVision.CanSee(agentPos, pos.xz)) continue;
                var contents = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                if (contents.Length == 0 || contents[0].objectID == ObjectID.None) continue;
                bool pulledToOther = (pickUp.state == PickUpItemState.IsBeingPickedUp || pickUp.state == PickUpItemState.ForcePickUp)
                    && pickUp.targetEntity != Entity.Null && pickUp.targetEntity != player;
                if (pulledToOther) continue;
                drops.Add((e, pos, contents[0].objectID, contents[0].variation));
            }
        }
        return AIHubPolicy.NoDropComesIn(drops,
            d => ShouldSkipExpeditionItem(server, agent, player, agentPos, d.pos, d.e, d.id, hunger, null, sourceObserver),
            d => AIRootFast.UnitsRoom(RootPull.RoomUnits(server, player, d.id, d.variation), () => AIBody.BagHasRoomFor(server, player, d.id)), out sawSkipped, out sawNonSkipped);
    }
}
