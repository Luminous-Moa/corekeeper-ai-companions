using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Networking;

public static partial class AIBasePlan
{
    static UnityWebRequest _req; static JudgeSend _reqSend; static long _reqAt;
    static bool _farmExpandPending;
    static Task<JudgeMap> _build; static JudgeJob _buildJob; static int _buildReadSeq;
    static readonly Dictionary<object, string> _text = new Dictionary<object, string>();   // the prompt of a judged map (made on the worker thread)
    static string _lastText = "";                       // the last map text (show writes it to a file)

    static JudgeJob _readJob; static int _readSeq; static string _readBy;    // the job read last and its reading member (who speaks, 3.7)
    static World _readServer; static Entity _readPlayer; // B8b: the read's server and member (the facts taken when it ends)
    static readonly Dictionary<string, AreaInput> _before = new Dictionary<string, AreaInput>(StringComparer.Ordinal);   // B8b: base id → the last judged map (PrevCode)

    static readonly HashSet<string> _pickNoData = new HashSet<string>(StringComparer.Ordinal);   // review-b8b 확인 2: mining items with no MiningIncrease data (logged once)
    sealed class SlotMatchCache
    {
        public int Frame = -1;
        public PowerNetReport Power;
        public HashSet<string> Demand;
        public World World;
        public void Clear() { Frame = -1; Power = null; Demand = null; World = null; }
    }
    static readonly SlotMatchCache _slotMatchCache = new SlotMatchCache();
    static World _liveServer;

    static void NoteLiveServer(World server)
    {
        if (server != null && server.IsCreated) _liveServer = server;
    }

    static void AttachSlotMatchHooks()
    {
        _slotMatchCache.Clear();
        AIBasePlanSlots.RuntimeMatchProvider = SlotMatchForObj;
    }

    static void DetachSlotMatchHooks()
    {
        _liveServer = null;
        _slotMatchCache.Clear();
        AIBasePlanSlots.RuntimeMatchProvider = null;
    }

    static void EnterJudgeSession()
    {
        _farmExpandPending = false;
        _text.Clear();
        _lastText = "";
        _readJob = null;
        _readSeq = 0;
        _readBy = null;
        AttachSlotMatchHooks();
    }

    // On a world exit the request is released before the runner is dropped. With
    // baseplan.off it stays in flight so Pump can deliver its late reply to the runner.
    static void ReleaseJudgeRequest()
    {
        try { _req?.Dispose(); } catch { }
        _req = null;
        _reqSend = null;
    }

    static void LeaveJudgeSession()
    {
        _farmExpandPending = false;
        _build = null;
        _buildJob = null;
        _buildReadSeq = 0;
        _text.Clear();
        _readJob = null;
        _readSeq = 0;
        _readBy = null;
        _readServer = null;
        _readPlayer = Entity.Null;
        _before.Clear();
        DetachSlotMatchHooks();
    }

    // ------------------------------------------------------------------ driving (AIBaseArea.Drive)

    /// <summary>
    /// AIBaseArea.Drive, before the Tick loop: the base design's reply handed to the runner (Replied — also after the switch went
    /// off, so the runner's request slot is freed: the answer is late then), its map built (MapRead). Nothing when neither is going.
    /// </summary>
    public static void Pump(JudgeFlow flow, long now)
    {
        if (_req != null && _req.isDone) Replied(flow, now);
        if (_build != null && _build.IsCompleted)
        {
            var job = _buildJob; int readSeq = _buildReadSeq; var t = _build; _build = null; _buildJob = null; _buildReadSeq = 0;
            if (flow == null || _brain == null || _brain.Flow != flow) return;
            if (t.IsFaulted) { AIPlayerSpikeMod.LogError("baseplan: map not built", t.Exception); flow.Unread(job, now, "map not built", JudgeFlow.UnreadLongMs, readSeq); return; }
            var jm = t.Result;
            if ((readSeq == 0 || job == null || readSeq == job.ReadSeq) && jm.Payload != null && !string.IsNullOrEmpty(jm.Text)) { if (_text.Count > 8) _text.Clear(); _text[jm.Payload] = jm.Text; _lastText = jm.Text; }
            flow.MapRead(job, jm, now, readSeq);
        }
    }

    /// <summary>
    /// AIBaseArea.Drive, a JudgeDo whose kind is not base_area (6.8): Read (true: a read started or was handed back — the frame's
    /// loop ends, one read start a frame whatever the kind), Send, Accept · StandIn. false: go on with the loop.
    /// </summary>
    public static bool Act(World server, JudgeFlow flow, JudgeDo d, long now)
    {
        bool mine = _brain != null && _brain.Flow == flow;
        switch (d.Act)
        {
            case JudgeAct.Read:
                if (!mine) { flow.Unread(d.Job, now, "the base design is off", JudgeFlow.UnreadLongMs); return true; }
                if (d.Job.Kind == AIBasePlanFlow.FarmPlan) { FarmRead(server, flow, d.Job, now); return true; }   // B10: the farm facts and the ground fit, this frame
                StartRead(server, flow, d.Job, now);
                return true;
            case JudgeAct.Send:
                if (!mine) { flow.Replied(d.Send, new JudgeReply { Http = 0, Detail = "the base design is off" }, now); return false; }
                if (!AIHubPolicyGame.HubOn && d.Send?.Kind == AIBasePlanFlow.FarmPlan.Name)
                {
                    var rec = _set?.Find(d.Send.BaseId);
                    bool aborted = _brain.AbortHubFarmSendIfOff(rec, d.Send, now);
                    if (_brain.TakeChanged()) Save(null);
                    if (aborted) return false;
                }
                Send(d);
                return false;
            default:
                if (server != null) _readServer = server;
                if (mine) Apply(d);
                return false;
        }
    }

    // 3.6 · S4 5장: the read starts at once with the host's entity (AIBaseArea.ReadPlayer: else a joined member's) — no member needs to
    // be in the world; the notices wait for one (SayNotices)
    static void StartRead(World server, JudgeFlow flow, JudgeJob job, long now)
    {
        var player = AIBaseArea.ReadPlayer(server, out string reader);
        if (player == Entity.Null) { flow.Unread(job, now, AIBaseArea.NoReader, JudgeFlow.UnreadMs); return; }
        int readSeq = job.ReadSeq;
        _readJob = job; _readSeq = readSeq; _readBy = reader; _readServer = server; _readPlayer = player;
        bool ok = AIBaseAreaRead.Read(server, player, reader, AIBaseArea.JoinedDoors(), job.BaseId, job.X, job.Y, job.R, (a, rj) => ReadDone(flow, job, a), out string why);
        if (!ok) flow.Unread(job, NowMs, why, why.Contains("칸 종류 표") ? JudgeFlow.UnreadLongMs : JudgeFlow.UnreadMs, readSeq);
    }

    // B7 검수 꼭 1: the read's end (the game thread) — the input and the look taken in this one frame, the map built on a worker thread
    static void ReadDone(JudgeFlow flow, JudgeJob job, AreaInput a)
    {
        if (_brain == null || _brain.Flow != flow) return;
        int readSeq = job == _readJob ? _readSeq : job.ReadSeq;
        if (readSeq > 0 && readSeq != job.ReadSeq) return;
        if (a == null) { flow.Unread(job, NowMs, "the read stopped"); return; }
        AIPlacedObjectBook.ForgetRead(a);   // 기지 설계 ②단계 N0: the placed-object ledger's rows inside this read with no object of their item now dropped (always on; never throws)
        AIBase.BasesLoaded(_world);
        var look = LookNow();
        var input = InputOf(a, job, look);
        var ask = AskOf(job, a, input);
        string notReady = look.AreaOn ? AIBasePlanFlow.AreaReady(look) : "";
        bool s1 = !look.AreaOn;
        _before.TryGetValue(job.BaseId ?? Main, out var before);
        string beforePath = Path.Combine(Dir(_world), InputFileOf(job.BaseId));
        _buildJob = job;
        _buildReadSeq = readSeq;
        _build = Task.Run(() =>
        {
            if (notReady != "") return new JudgeMap { CanJudge = false, Why = notReady };
            // B8b: evidence 4 (open on the map before, a wall now) — the last judged map, from memory or its file (read here, off the game thread)
            if (input.DigFacts != null && input.DigFacts.PrevCode == null) { var b = before ?? Before(beforePath); if (b != null) input.DigFacts.PrevCode = (x, y) => b.At(x, y); }
            // HEAD 결정 4: basearea off — the S1 map's base-point zone; none there: not judged (the runner rests 10 s → 1 · 5 · 15 · 60 min, no call)
            if (s1 && AIBaseAreaMap.Build(a).BaseZone < 0) return new JudgeMap { CanJudge = false, Why = "기지 지점 구역 없음(S1 지도)" };
            return AIBasePlanFlow.MapOf(input, look, ask);
        });
    }

    /// <summary>The base_plan input of a read (B8a: the area-input, the range, the dug tiles, the signal, the plan before, NoDig).</summary>
    static BasePlanInput InputOf(AreaInput a, JudgeJob job, BasePlanLook look)
    {
        var input = new BasePlanInput
        {
            Area = a, Signal = _brain.SignalOf(job.BaseId), NoDig = !DigOn,
            ForMainBase = job.BaseId == Main && job.Why != JudgeWhy.Test && job.Only == null,   // 3판 2.3 (S10): the main base's own judgement
            RichFacts = true,
            TwoLineRuler = true,
        };
        if (input.Signal == SignalNow.MembersKey) { input.Signal = ""; input.MembersJoined = true; }   // the redesign of a design made before any member
        input.Redesign = job.Why == JudgeWhy.HostAgain && string.IsNullOrEmpty(input.Signal) && !input.MembersJoined;
        var r = look.AreaOn ? AIBaseArea.Range(job.BaseId) : null;
        if (r != null) input.Range = new HashSet<(int x, int y)>(r.Inside);   // a copy: the worker thread reads it
        if (_set != null && AIBase.BasesLoaded(_world) && look.X == job.X && look.Y == job.Y) input.HostNotes.AddRange(_set.PrefTextsFor(job.X, job.Y));
        var rec = _set?.Find(job.BaseId);
        if (rec != null)
        {
            foreach (var run in _set.DugRuns(job.BaseId)) for (int x = Math.Min(run.x0, run.x1); x <= Math.Max(run.x0, run.x1); x++) input.Dug.Add((x, run.y));
            if (rec.AtPoint(job.X, job.Y))
            {
                input.Previous = CopyOf(rec);   // a copy: the worker thread reads it
                input.FarmLines.AddRange(AIFarmPlanFacts.PlanLines(rec.Farm));   // B10: the farm plan's total and each crop's ground
            }
        }
        // 사용자 결정 2026-11-22 "초반에는 확장 없이": the main base's first design (no design before at its point, no widening signal) — open tiles only
        input.FirstDesign = AIBasePlanFlow.FirstDesign(input);
        foreach (var m in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(m)) input.Members++;
        foreach (var m in AIAgent.All) { var st = AIPlayerSpikeMod.StateOf(m)._stage; if (st != AIPlayerSpikeMod.Stage.Disabled && st != AIPlayerSpikeMod.Stage.Stopped) input.MembersComing++; }   // the members turned on (not off, not stopped)
        using (AIFrameProf.S("baseplan.tiles")) Facts(input, a, job);   // B8b (plan-b8 7장 4): the overlay and the dig facts, this frame
        NearMoveFacts(input);   // ②단계 N5: the switches, the ledger and the chests' insides (both switches off: nothing — ①'s input)
        if (input.ForMainBase)
        {
            try { FacilityFacts(input, a, _readServer); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: facility demand read failed", e); }
        }
        AIFirstRepair.PlanInput(input.ToPlace, job.BaseId);   // 수리대 챙기기 S2 (설계 1.2): the main base's ToPlace gets SalvageAndRepairStation while none was ever placed (firstrepair.off: nothing)
        PopulateRichFacts(input, a, _readServer);   // full chest stock facts (all chests, separated from 60s movable-empty check) + ECS PowerRole & device facts (after ToPlace)
        return input;
    }

    static void FacilityFacts(BasePlanInput input, AreaInput a, World server)
    {
        if (server == null || !server.IsCreated) return;
        bool Near((int x, int y) t)
        {
            long dx = (long)t.x - a.baseX, dy = (long)t.y - a.baseY;
            return dx * dx + dy * dy <= 20 * 20 && (input.Range == null || input.Range.Contains(t));
        }
        var installed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in a.objects)
            if (o.tiles.Exists(Near)) installed.Add(o.id);
        var demand = new List<(ObjectID item, string member, bool goal)>();
        if (input.Members == 0) StarterDemand(server, demand);   // no member yet: the early stations the host can make, the host's bag
        foreach (var m in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(m)) continue;
            using (AIAgent.Enter(m))
            {
                var player = AIPlayerSpikeMod.ServerPlayerOf(m);
                if (player == Entity.Null) continue;
                var goal = AIGoals.Goal;
                bool placing = goal != null && goal.kind == GoalKind.Place;
                bool committingItem = placing || goal != null && goal.kind == GoalKind.Craft;
                bool installation = committingItem;
                if (placing && AIPlaces.Parse(goal.where, out var at, out _))
                {
                    var me = AIBody.Pos(server, player);
                    installation = at.Kind == "plan" || at.Kind == "base" && AIBase.StandingBase(me).main ||
                        at.Kind == "here" && AIBasePlanPlace.InMain(AIBody.TileOf(me));
                }
                if (installation && AIBasePlanPlace.BaseItem(server, goal.item)) demand.Add((goal.item, m.Name, true));
                foreach (var item in AIBody.InventoryCounts(server, player))
                    if (item.Value > 0 && (!committingItem || goal.item != item.Key) && AIBasePlanPlace.BaseItem(server, item.Key))
                        demand.Add((item.Key, m.Name, false));
            }
        }
        int Priority(ObjectID id) => AIBasePlanRules.DemandRank(AIBase.IsChestItem(server, id), id == AIFirstRepair.Station, AICook.IsPotItem(server, id), AISmelt.IsProcessStation(server, id));
        demand.Sort((p, q) =>
        {
            int n = Priority(p.item).CompareTo(Priority(q.item));
            if (n != 0) return n;
            n = q.goal.CompareTo(p.goal);
            if (n != 0) return n;
            n = p.item.CompareTo(q.item);
            return n != 0 ? n : string.CompareOrdinal(p.member, q.member);
        });
        foreach (var d in demand)
        {
            if (input.FacilityDemand.Count == 10) break;
            string item = d.item.ToString();
            bool chest = AIBase.IsChestItem(server, d.item);
            string use = chest ? "store" : RowKindOf(item, server);   // 3판 2.5 (S8): the row kind
            input.FacilityDemand.Add($"{item} {use} ({(d.member == Starter ? Starter : d.member + " " + (d.goal ? "목표" : "가방"))})");
            if (d.item == AIFirstRepair.Station || installed.Contains(item) && !chest || input.ToPlace.Exists(x => x.item == item)) continue;
            if (input.Previous?.Slots.Exists(s => s.State == BasePlanSlot.Free && s.Item == item) == true) continue;
            var size = AIPlaceSpot.SizeOf(d.item);
            input.ToPlace.Add((item, size.x, size.y));
        }
        var book = input.Ledger ?? AIPlacedObjectBook.Ledger(_world);
        foreach (var o in a.objects)
        {
            if (input.TemporaryFacilities.Count == 6) break;
            if (o.kind != "station" && o.kind != "chest" && o.kind != "pot") continue;
            if (o.tiles.Count == 0 || o.tiles.Exists(Near)) continue;
            var box = AIBasePlanMap.Box(o.tiles);
            var owner = book?.At(box.x0, box.y0);
            if (owner?.Origin == AIPlacedObjects.Ai && owner.Item == o.id)
                input.TemporaryFacilities.Add($"{o.id} ({owner.X},{owner.Y}) {owner.By}");
        }
    }

    const string Starter = "초반 기본";
    const int StarterMax = 6;
    // a design made before any member joined: the base items the host's hand recipes make and one step on (the recipes of those
    // stations' prefabs) — at most StarterMax, as "(초반 기본)" — and the base items in the host's bag, as "(호스트 가방)"
    static void StarterDemand(World server, List<(ObjectID item, string member, bool goal)> demand)
    {
        try
        {
            var em = server.EntityManager;
            var host = AIBody.HostEntity(server);
            if (host == Entity.Null || !em.Exists(host)) return;
            foreach (var item in AIBody.InventoryCounts(server, host))
                if (item.Value > 0 && AIBasePlanPlace.BaseItem(server, item.Key)) demand.Add((item.Key, "호스트", false));
            var first = new List<ObjectID>();
            foreach (var id in AICraft.HandRecipes(server, host)) if (AIBasePlanPlace.BaseItem(server, id) && !first.Contains(id)) first.Add(id);
            var all = new List<ObjectID>(first);
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
                if (q.CalculateEntityCount() == 1)
                {
                    var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                    foreach (var id in first)
                    {
                        Entity p = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                        if (p == Entity.Null || !em.HasBuffer<CanCraftObjectsBuffer>(p)) continue;
                        var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
                        for (int i = 0; i < b.Length; i++) if (AIBasePlanPlace.BaseItem(server, b[i].objectID) && !all.Contains(b[i].objectID)) all.Add(b[i].objectID);
                    }
                }
            int n = 0;
            foreach (var id in all) { if (n == StarterMax) break; if (demand.Exists(d => d.item == id)) continue; demand.Add((id, Starter, false)); n++; }
            Log($"facility demand before any member: {n} early station(s) the host can make, host bag {demand.FindAll(d => d.member == "호스트").Count}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: early station demand failed (none given)", e); }
    }

    /// <summary>
    /// B8b (고침 6): what the read gives besides the area-input — the overlay (AIBasePlanFacts: tilled, crop, not hoeable, the ground's
    /// tileset; rails are the area-input's), CraftableCatalog (the read's recipe catalogue), PlacedBy (the team board's stations an AI
    /// placed), DigFacts (the ledger — null while not read or broken: nothing dug —, the walls the members remember placing, the
    /// window's wall tilesets' data · explosive · made rows, the best pickaxe, the immune tiles; PrevCode: the last judged map, set on
    /// the worker thread). KeepWall · UserWall are not given (B4's rule draws them). Game calls only here: the Funcs are table lookups.
    /// </summary>
    static void Facts(BasePlanInput input, AreaInput a, JudgeJob job)
    {
        var server = _readServer; var player = _readPlayer;
        if (server == null || !server.IsCreated || player == Entity.Null) { Log("read facts: no reading player (no overlay, no dig facts: nothing dug)"); return; }
        try { AIBaseStockReader.ReadDue(server, "plan"); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: base stock read failed", e); }   // the shared chest table filled before any member reads it
        // review-b8b 좋음 7 (HEAD): a game call that throws ends in 'no facts' (no overlay, every object unknown, nothing dug) and the
        // judgement goes on — not the whole read stopped
        try { FactsRead(input, a, job, server, player); }
        catch (Exception e)
        {
            input.Tiles.Clear(); input.PlacedBy.Clear(); input.CraftableCatalog = -1; input.DigFacts = null;
            AIPlayerSpikeMod.LogError($"baseplan: read facts {job.BaseId} failed — judged with no facts (no overlay, every object unknown, nothing dug)", e);
        }
    }

    static void FactsRead(BasePlanInput input, AreaInput a, JudgeJob job, World server, Entity player)
    {
        var craftable = AIObjects.Craftable(server, player);   // the read's catalogue (built once a world: AIBaseAreaRead.Start made it)
        bool catalogue = AIObjects.CraftableComplete;          // review-b8b 확인 3 (HEAD): a part only (building it threw) → not read
        input.CraftableCatalog = catalogue ? craftable.Count : -1;
        var tr = new AITileReader(server);
        var boxes = AIBasePlanFacts.ReadBoxes(input);
        var crops = AIBasePlanFacts.CropTiles(a);
        var tiles = AIBasePlanFacts.TilesToRead(a, boxes, crops);
        var readOk = new HashSet<(int x, int y)>();             // review-b8b 좋음 5: the tiles whose layers were read (ImmuneRead)
        var immune = tr.Ok ? AIBasePlanFacts.Overlay(input, tiles, crops, (x, y) => CellOf(server, player, tr, x, y), readOk) : new HashSet<(int x, int y)>();
        try
        {
            var st = new List<(int x, int y, string by)>();
            foreach (var s in AIShare.Board.Stations.Values) st.Add((s.X, s.Y, s.PlacedBy));
            AIBasePlanFacts.PlacedBy(input, st);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: placed-by read failed (none given)", e); }
        // the dig facts: the ledger read (and its gone walls dropped) first
        AIPlacedWallBook.ForgetGone(server);
        var ledger = AIPlacedWallBook.Ledger(_world);
        var remembered = new HashSet<(int x, int y)>();
        foreach (var m in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(m)) continue;
            try { using (AIAgent.Enter(m)) AIEdge.RememberedWallTiles(remembered); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: remembered walls read failed", e); }
        }
        try { AIEdge.SharedRememberedWallTiles(remembered); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: shared remembered walls read failed", e); }
        int pick = BestPick(server);   // review-b8b 확인 2: the best mining item the members in the world carry now (no buff, no member who left)
        var rows = new Dictionary<string, AIBasePlanFacts.WallRow>(StringComparer.Ordinal);
        foreach (var ts in AIBasePlanFacts.WallTilesets(a, boxes))
        {
            var row = new AIBasePlanFacts.WallRow();
            if (Enum.TryParse(ts, out Tileset set))
            {
                row.Known = AIWallData.TryGet(server, (int)set, out row.Health, out row.Reduction, out ObjectID obj);
                if (obj != ObjectID.None) { row.Explosive = AIWallData.IsExplosive(server, obj); row.Made = AIBasePlanFacts.MadeWall(obj.ToString(), craftable.Contains(obj)); }
            }
            rows[ts] = row;
        }
        // review-b8b 좋음 5 (HEAD): the tile reader not ready → the immune layers not known → no dig facts (nothing dug); a dig tile
        // whose layers were not read (past the read boxes, not loaded) is not dug (ImmuneRead). 확인 3: a part catalogue → the made
        // walls not known → no dig facts either
        string noDig = !tr.Ok ? "칸 읽기 도구 준비 안 됨(보호 칸 모름)" : !catalogue ? "레시피 목록을 다 읽지 못함(만든 벽 모름)" : "";
        input.DigFacts = noDig != "" ? null : AIBasePlanFacts.DigFacts(ledger, remembered, rows, pick, immune, null, readOk);
        Log($"read facts {job.BaseId}: overlay {input.Tiles.Count}/{tiles.Count} tiles in {boxes.Count} box(es), immune {immune.Count} of {readOk.Count} read, crops {crops.Count}; craftable {(catalogue ? input.CraftableCatalog.ToString() : "not read (a part only)")}; placed by {input.PlacedBy.Count}; ledger {(ledger == null ? AIPlacedWallBook.State : ledger.Count + " wall(s)")}, remembered {remembered.Count}, wall tilesets {rows.Count}, best pickaxe {pick}{(noDig != "" ? "; no dig facts: " + noDig : "")}");
    }

    /// <summary>
    /// B8b · review-b8b 확인 2 (HEAD): the best mining item the members in the world carry now — AIMiningData.Bare (bare hands, the game's base
    /// mining damage) + the item's own MiningIncrease (its equip conditions, as AITunnel.DataMiningBonus reads a mining weapon's): every
    /// working mining item a member has (not only the one in the hand: a sword ↔ pickaxe swap does not move it). No food or ring buff
    /// (the item's data, not the player's summed conditions). A member who left is not counted; nothing is kept from before. 0 with no
    /// member in the world: AIMiningData.Bare (bare hands). A mining item with no MiningIncrease data counts as bare hands (logged once): the lower side.
    /// </summary>
    static int BestPick(World server)
    {
        int best = 0;
        if (server == null || !server.IsCreated) return 0;
        bool any = false;
        foreach (var m in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(m)) any = true;
        if (!any) return AIMiningData.Bare;
        foreach (var m in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(m)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(m);
            if (p == Entity.Null) continue;
            best = Math.Max(best, OwnedPick(server, p));
        }
        return best;
    }

    static int OwnedPick(World server, Entity player)
    {
        int best = AIMiningData.Bare;
        int lasting = LastingMining(server, player);   // review-b9 확인 7 (HEAD): skill · talents · worn gear count, timed buffs do not
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return best + lasting;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            for (int i = 0; i < buf.Length; i++)
            {
                var item = buf[i];
                var info = AIInventory.Info(item);
                if (info == null || !AIHandCapabilities.Mines(info.objectType.ToString(), item.objectID.ToString()) || PlayerController.ItemIsBroken(item.objectData)) continue;
                if (AIMiningData.ItemMiningData(server, item.objectID, item.variation, out int bonus, out _, out _) && bonus > 0) best = Math.Max(best, AIHandCapabilities.Gross(AIMiningData.Bare, bonus));
                else if (_pickNoData.Add(item.objectID.ToString())) Log($"pickaxe {item.objectID}: no MiningIncrease in its data — counted as bare hands ({AIMiningData.Bare})");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: pickaxe read failed (bare hands)", e); }
        return best + lasting;
    }

    // review-b9 확인 7 (HEAD): the member's lasting MiningIncrease — the player's summed conditions (SummarizedConditionsBuffer: skill,
    // talents, worn gear such as a ring, the item in the hand, timed conditions) less the timed ones (ConditionsBuffer: food, potions)
    // and less the hand's own item (its own MiningIncrease is OwnedPick's per item: a sword ↔ pickaxe swap does not move the value).
    // MiningPercentageIncrease is not counted (the lower side); a read that throws → 0 (the lower side).
    internal static int LastingMining(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(player)) return 0;
            int sum = EntityUtility.GetConditionValue(ConditionID.MiningIncrease, player, server);
            int timed = 0;
            if (em.HasBuffer<ConditionsBuffer>(player))
            {
                var cb = em.GetBuffer<ConditionsBuffer>(player, true);
                for (int i = 0; i < cb.Length; i++) if (cb[i].condition.conditionData.conditionID == ConditionID.MiningIncrease) timed += cb[i].condition.conditionData.value;
            }
            int hand = 0;
            if (em.HasComponent<EquippedObjectCD>(player))
            {
                var held = em.GetComponentData<EquippedObjectCD>(player).containedObject;
                if (held.objectID != ObjectID.None && AIMiningData.ItemMiningData(server, held.objectID, held.variation, out int hb, out _, out _) && hb > 0) hand = hb;
            }
            return Math.Max(0, sum - timed - hand);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: lasting mining read failed (0)", e); return 0; }
    }

    // one tile for the overlay (AITileReader: one pass over its layers; the hoe's list as AIFarm's)
    static PlanCellRead CellOf(World server, Entity player, AITileReader tr, int x, int y)
    {
        var p = new Unity.Mathematics.int2(x, y);
        var r = new PlanCellRead { Loaded = tr.Loaded(p, out _) };
        if (!r.Loaded) return r;
        tr.Read(p, out AITileReader.Cell c);
        r.Dug = c.HasDug; r.Immune = c.HasImmune;
        r.TopGround = c.Top.tileType == TileType.ground;
        r.TopDug = c.Top.tileType == TileType.dugUpGround || c.Top.tileType == TileType.wateredGround;
        if (r.TopGround || r.TopDug) r.TopTileset = ((Tileset)c.Top.tileset).ToString();
        if (r.TopGround) r.Hoeable = AIFarm.HoeableKnown(server, player, c.Top.tileset);
        return r;
    }

    // B8b: the last judged map of the base (PrevCode, evidence 4) — kept from the last save, else its file (the worker thread)
    static AreaInput Before(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return AreaInput.TryRead(File.ReadAllText(path, Encoding.UTF8), out var b, out _) ? b : null;
        }
        catch { return null; }
    }

    static BasePlanRecord CopyOf(BasePlanRecord rec)
    {
        var one = new AIBasePlanSet(); one.Put(rec);
        return AIBasePlanSet.TryRead(one.Write(), out var back) == AIBasePlanSet.ReadResult.Ok ? back.Find(rec.BaseId) : null;
    }

    // the answer's slot sizes (prefabTileSize) — read on the game thread (the answer is read in Pump → JudgeFlow.Replied).
    // ②단계 B-fix 1x1: the generic station slot is the game's commonest station size of the read (its stations and pots + the first
    // two stations, AIBasePlanRules.StationSizeOf), worked out here once on the game thread; nothing known: 1×1
    static BasePlanAsk AskOf(JudgeJob job, AreaInput a, BasePlanInput input = null)
    {
        Func<string, (int w, int h)?> sizeOf = item => Enum.TryParse(item ?? "", out ObjectID id) && id != ObjectID.None ? (AIPlaceSpot.SizeOf(id).x, AIPlaceSpot.SizeOf(id).y) : ((int w, int h)?)null;
        var rec = _set?.Find(job.BaseId);
        int farmTotal = rec?.Farm?.Total ?? 0;
        if (input?.Signal == SignalNow.FarmKey && rec?.Farm?.Expand != null)
            farmTotal = Math.Max(farmTotal, rec.Farm.Expand.NeedTiles);
        return new BasePlanAsk
        {
            FarmTotal = farmTotal,
            SizeOf = sizeOf,
            StationSize = AIBasePlanRules.StationSizeOf(a?.objects, sizeOf),
            RowKindOf = RowKinds(a, input),   // 3판 2.5: the row kinds worked out here, on the game thread (Check reads them on the worker thread)
        };
    }

    // 3판 2.5: the row kind of each base item the check may name (the read's stations and pots, the stations to place, the first two) —
    // worked out on the game thread; another item: by name
    static Func<string, string> RowKinds(AreaInput a, BasePlanInput input)
    {
        var server = _readServer;
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var items = new List<string>(AIBasePlanRules.FirstStations) { "CookingPot", AIFirstRepair.Station.ToString() };
        if (a != null) foreach (var o in a.objects) if (o != null && (o.kind == "station" || o.kind == "pot") && o.id != "") items.Add(o.id);
        if (input != null) foreach (var p in input.ToPlace) items.Add(p.item);   // 수리대 챙기기 (검수 하-7): the stations to place get their kind as placing does
        foreach (var item in items) if (!kinds.ContainsKey(item)) kinds[item] = RowKindOf(item, server);
        return item => item != null && kinds.TryGetValue(item, out var k) ? k : AIBasePlanRules.RowKindByName(item);
    }

    // 기지범위 구현 3 (P4): the placed-object ledger for LookNow (an AI member's facility out of the range) — read here, beside the
    // read's own ledger uses, so AIBasePlan.cs does not name the book. Null when not read or broken; never throws (AIPlacedObjectBook.Ledger)
    static AIPlacedObjects PlacedLedger() => AIPlacedObjectBook.Ledger(_world);

    // ②단계 N5 (2.4 · 3.2 · 5.1): the move and near facts of the read, on the game thread — the two switches (both off: nothing set, so
    // the brief, the facts, the hash and the fill are ①'s and the ledger is not read), the time, the placed-object ledger (its
    // rows of this moment: the worker thread and the answer's check read them), and each
    // chest's inside as the team board says it within 60 s (AIBasePlanMove.ChestFact; not on the board or older: not known → not moved)
    static void NearMoveFacts(BasePlanInput input)
    {
        input.Move = MoveOn;
        if (!input.Move) return;
        input.Now = UnixSec;
        try { input.Ledger = AIPlacedObjectBook.Ledger(_world)?.RowsNow(); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: placed-object ledger read failed (none given)", e); }
        try
        {
            long now = NowMs;
            foreach (var c in AIShare.Board.Chests.Values)
            {
                var f = AIBasePlanMove.ChestFact(c, now);
                if (f != null) input.ObjFacts[(c.X, c.Y)] = f;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: chest facts read failed (none given: no chest moved)", e); }
    }

    // Populates BasePlanInput with full AIBaseStock/AIShare.Board.Chests stock facts (not truncated at 10, separated from
    // the 60s empty-movable check) and ECS PowerRole / walkable-power / automation device facts.
    static void PopulateRichFacts(BasePlanInput input, AreaInput a, World server)
    {
        if (input == null || a == null) return;
        try
        {
            long nowMs = NowMs;
            foreach (var c in AIShare.Board.Chests.Values)
            {
                if (c == null) continue;
                if (input.Range != null && !input.Range.Contains((c.X, c.Y))) continue;
                var stock = new ChestStockFact
                {
                    X = c.X, Y = c.Y, Opened = c.Opened,
                    AgeSec = c.OpenedMs > 0 ? (int)Math.Max(0, (nowMs - c.OpenedMs) / 1000L) : 0,
                };
                var movableFact = AIBasePlanMove.ChestFact(c, nowMs);
                stock.EmptyMovable60s = movableFact != null && movableFact.InnerKnown && movableFact.Inner == 0;
                var bag = new List<(string item, int n)>();
                foreach (var kv in c.Items)
                {
                    if (kv.Value <= 0) continue;
                    stock.Items[kv.Key] = kv.Value;
                    stock.Total += kv.Value;
                    bag.Add((kv.Key, kv.Value));
                }
                bag.Sort((p, q) => q.n != p.n ? q.n.CompareTo(p.n) : string.CompareOrdinal(p.item, q.item));
                for (int i = 0; i < bag.Count && i < 6; i++) stock.TopItems.Add(bag[i]);
                if (bag.Count > 0)
                {
                    var grouped = new List<(string item, int n)>(bag.Count);
                    foreach (var it in bag)
                    {
                        string g = null;
                        if (ChestGroupOf != null && Enum.TryParse(it.item, out ObjectID oid) && oid != ObjectID.None)
                            try { g = ChestGroupOf(oid); } catch { g = null; }
                        grouped.Add((string.IsNullOrEmpty(g) ? it.item : g, it.n));
                    }
                    stock.Group = AIBasePlanGroups.Majority(grouped) ?? "";
                }
                input.ChestStocks.Add(stock);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: rich chest stock facts read failed", e); }

        if (server == null || !server.IsCreated) return;
        try
        {
            var elecActive = new Dictionary<(int x, int y, ObjectID id), bool>();
            var em = server.EntityManager;
            var elecDesc = new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Pug.Automation.ElectricityCD>(),
                    ComponentType.ReadOnly<ObjectDataCD>(),
                    ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(),
                },
                None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            };
            using (var eq = em.CreateEntityQuery(elecDesc))
            using (var ents = eq.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    var e = ents[i];
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    var eid = em.GetComponentData<ObjectDataCD>(e).objectID;
                    var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
                    bool powered = em.GetComponentData<Pug.Automation.ElectricityCD>(e).hasEnoughElectricityToPowerStuff;
                    var key = (t.x, t.y, eid);
                    if (!elecActive.TryGetValue(key, out bool had) || (!had && powered))
                        elecActive[key] = powered;
                }
            }
            void RecordRole(string itemName)
            {
                if (string.IsNullOrEmpty(itemName) || input.PowerRoles.ContainsKey(itemName)) return;
                if (Enum.TryParse(itemName, out ObjectID oid) && oid != ObjectID.None)
                    input.PowerRoles[itemName] = AIPlaceGoal.PowerRoleOf(server, oid);
            }
            foreach (var o in a.objects)
            {
                if (o == null || string.IsNullOrEmpty(o.id) || o.tiles.Count == 0) continue;
                RecordRole(o.id);
                var box = AIBasePlanMap.Box(o.tiles);
                bool hasOid = Enum.TryParse(o.id, out ObjectID oid) && oid != ObjectID.None;
                bool walkPow = hasOid && AIPlaceGoal.IsWalkablePower(server, oid) || AIFacilityRules.WalkablePowerByName(o.id);
                if (walkPow) foreach (var t in o.tiles) input.WalkablePowerTiles.Add(t);
                if (AIFacilityRules.IsWireByName(o.id)) foreach (var t in o.tiles) input.Wires.Add(t);
                else if (AIFacilityRules.IsAncientWireByName(o.id)) foreach (var t in o.tiles) input.AncientWires.Add(t);
                var role = input.PowerRoleOf(o.id);
                string cat = null;
                if (AIFacilityRules.IsWireByName(o.id)) cat = "wire";
                else if (AIFacilityRules.IsAncientWireByName(o.id)) cat = "ancient_wire";
                else if (o.id.IndexOf("Sprinkler", StringComparison.OrdinalIgnoreCase) >= 0) cat = "sprinkler";
                else if (o.id.IndexOf("Portal", StringComparison.OrdinalIgnoreCase) >= 0 || o.id == "WayPoint") cat = "portal";
                else if (o.id.IndexOf("Conveyor", StringComparison.OrdinalIgnoreCase) >= 0 || o.id.IndexOf("RobotArm", StringComparison.OrdinalIgnoreCase) >= 0
                    || o.id.IndexOf("Drill", StringComparison.OrdinalIgnoreCase) >= 0 || o.id.IndexOf("Logic", StringComparison.OrdinalIgnoreCase) >= 0
                    || o.id.IndexOf("Delay", StringComparison.OrdinalIgnoreCase) >= 0) cat = "automation";
                if (cat != null)
                {
                    bool active = false;
                    if (hasOid)
                        foreach (var t in o.tiles)
                            if (elecActive.TryGetValue((t.x, t.y, oid), out bool powered) && powered) { active = true; break; }
                    input.Devices.Add(new DeviceFact { X = box.x0, Y = box.y0, Id = o.id, Category = cat, PowerRole = role, WalkablePower = walkPow, Active = active });
                }
            }
            foreach (var p in input.ToPlace) RecordRole(p.item);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: rich power/device facts read failed", e); }
    }

    static SlotMatchOptions SlotMatchForObj(object serverObj, IList<BasePlanSlot> slots, string item, int w, int h, string use, bool forSignalCheck)
        => SlotMatchFor(serverObj as World, slots, item, w, h, use, forSignalCheck);

    internal static SlotMatchOptions SlotMatchFor(World server, IList<BasePlanSlot> slots, string item, int w, int h, string use, bool forSignalCheck = false)
    {
        server = server ?? _liveServer ?? _readServer ?? _slotMatchCache.World;
        var look = LookNow();
        var rec = CurrentWorldLoaded ? _set.Find(look.BaseId) : null;
        if (rec != null && !rec.AtPoint(look.X, look.Y)) rec = null;
        string key = !string.IsNullOrEmpty(item) ? AIBasePlanSlots.Key(item, Math.Max(1, w), Math.Max(1, h), use) : null;
        try
        {
            if (server != null && server.IsCreated)
            {
                RefreshSlotMatchCache(server, rec, look);
                var pNet = _slotMatchCache.Power;
                bool hasPower = pNet != null && pNet.GeneratorCount > 0;
                var reserved = AIBasePlanSlots.CollectReservedUses(rec, slots, _slotMatchCache.Demand);
                return new SlotMatchOptions
                {
                    HasPowerSource = hasPower,
                    AllowUnpoweredFallback = !hasPower || (!forSignalCheck && AIBasePlanSlots.PowerFallbackAllowed(rec, key)),
                    IsPowered = hasPower ? (Func<BasePlanSlot, bool>)(sl => AIBasePlanSlots.SlotIsPowered(pNet, sl)) : null,
                    ReservedUses = reserved.Count > 0 ? reserved : null,
                };
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: live slot match options read failed (record fallback)", e); }
        return AIBasePlanSlots.OptionsForRecord(rec, key, forSignalCheck: forSignalCheck);
    }

    static void RefreshSlotMatchCache(World server, BasePlanRecord rec, BasePlanLook look)
    {
        int frame = Time.frameCount;
        if (_slotMatchCache.Frame == frame && ReferenceEquals(_slotMatchCache.World, server) && _slotMatchCache.Power != null) return;
        _slotMatchCache.Frame = frame;
        _slotMatchCache.World = server;
        _slotMatchCache.Power = ReadLivePowerNet(server, rec, look);
        _slotMatchCache.Demand = ReadLiveDemandUses(server);
    }

    static PowerNetReport ReadLivePowerNet(World server, BasePlanRecord rec, BasePlanLook look)
    {
        var nodes = new List<PowerNode>();
        var genTiles = new List<Unity.Mathematics.int2>();
        var seen = new HashSet<(int x, int y, string id)>();
        bool InBase(int x, int y) => look?.InRange != null ? look.InRange(x, y) : Math.Abs(x - look.X) <= 32 && Math.Abs(y - look.Y) <= 32;
        var em = server.EntityManager;
        var elecDesc = new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<Pug.Automation.ElectricityCD>(),
                ComponentType.ReadOnly<ObjectDataCD>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(),
            },
            None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        };
        using (var eq = em.CreateEntityQuery(elecDesc))
        using (var ents = eq.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < ents.Length; i++)
            {
                var e = ents[i];
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                var oid = em.GetComponentData<ObjectDataCD>(e).objectID;
                var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
                if (!InBase(t.x, t.y)) continue;
                var elec = em.GetComponentData<Pug.Automation.ElectricityCD>(e);
                string name = oid.ToString();
                if (AIPlaceGoal.IsPowerSourceFacility(server, oid) || (elec.sourceEnergy > 1 && !elec.blocksElectricityOnSpecificVariation))
                {
                    if (seen.Add((t.x, t.y, name)))
                    {
                        nodes.Add(new PowerNode
                        {
                            X = t.x, Y = t.y, Id = name, Role = PowerRole.Source,
                            SourceEnergy = elec.sourceEnergy > 0 ? elec.sourceEnergy : AIFacilityRules.DefaultSourceEnergy,
                            WalkablePower = AIPlaceGoal.IsWalkablePower(server, oid) || AIFacilityRules.WalkablePowerByName(name),
                        });
                        genTiles.Add(t);
                    }
                }
                else if (AIFacilityRules.IsWireByName(name))
                {
                    if (seen.Add((t.x, t.y, "ElectricalWire")))
                        nodes.Add(new PowerNode { X = t.x, Y = t.y, Id = "ElectricalWire", IsWire = true, WalkablePower = true });
                }
            }
        }
        if (rec?.Slots != null)
            foreach (var s in rec.Slots)
            {
                if (s == null || s.State != BasePlanSlot.Placed) continue;
                string name = !string.IsNullOrEmpty(s.Seen) ? s.Seen : s.Item;
                var role = s.Use == "power_src" ? PowerRole.Source : AIFacilityRules.PowerRoleByName(name);
                if (role == PowerRole.Source && seen.Add((s.X, s.Y, name)))
                {
                    nodes.Add(new PowerNode { X = s.X, Y = s.Y, Id = name, Role = PowerRole.Source, WalkablePower = AIFacilityRules.WalkablePowerByName(name) });
                    genTiles.Add(new Unity.Mathematics.int2(s.X, s.Y));
                }
            }
        if (genTiles.Count > 0)
        {
            var pseudoWires = new HashSet<(int x, int y)>();
            using (var pq = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PseudoTileCD>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            }))
            using (var pents = pq.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < pents.Length; i++)
                {
                    var e = pents[i];
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    if (em.GetComponentData<PseudoTileCD>(e).tileType != TileType.circuitPlate) continue;
                    var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
                    pseudoWires.Add((t.x, t.y));
                }
            }
            var tr = new AITileReader(server);
            var layerBuf = new List<TileCD>(8);
            var visited = new HashSet<(int x, int y)>();
            var q = new Queue<(int x, int y, int d)>();
            for (int i = 0; i < genTiles.Count; i++)
            {
                var gt = (genTiles[i].x, genTiles[i].y);
                if (visited.Add(gt)) q.Enqueue((gt.x, gt.y, 0));
            }
            int[] dxs = { 1, -1, 0, 0 }, dys = { 0, 0, 1, -1 };
            while (q.Count > 0 && visited.Count < 1024)
            {
                var cur = q.Dequeue();
                if (cur.d >= AIFacilityRules.MaxWireHops) continue;
                for (int k = 0; k < 4; k++)
                {
                    int nx = cur.x + dxs[k], ny = cur.y + dys[k];
                    if (!visited.Add((nx, ny))) continue;
                    var pt = new Unity.Mathematics.int2(nx, ny);
                    bool isWire = pseudoWires.Contains((nx, ny))
                        || (tr.Ok && HasCircuitPlateTile(tr, pt, layerBuf));
                    if (!isWire) continue;
                    if (seen.Add((nx, ny, "ElectricalWire")))
                        nodes.Add(new PowerNode { X = nx, Y = ny, Id = "ElectricalWire", IsWire = true, WalkablePower = true });
                    q.Enqueue((nx, ny, cur.d + 1));
                }
            }
        }
        return AIFacilityRules.EvaluatePower(nodes);
    }

    static bool HasCircuitPlateTile(AITileReader tr, Unity.Mathematics.int2 tile, List<TileCD> buf)
    {
        buf.Clear();
        tr.Read(tile, out _, buf);
        for (int i = 0; i < buf.Count; i++)
            if (buf[i].tileType == TileType.circuitPlate) return true;
        return false;
    }

    static HashSet<string> ReadLiveDemandUses(World server)
    {
        var uses = new HashSet<string>(StringComparer.Ordinal);
        if (server == null || !server.IsCreated) return uses;
        try
        {
            foreach (var m in AIAgent.All)
            {
                if (!AIPlayerSpikeMod.IsJoined(m)) continue;
                using (AIAgent.Enter(m))
                {
                    var player = AIPlayerSpikeMod.ServerPlayerOf(m);
                    if (player == Entity.Null) continue;
                    var goal = AIGoals.Goal;
                    if (goal != null && (goal.kind == GoalKind.Place || goal.kind == GoalKind.Craft) && AIBasePlanPlace.BaseItem(server, goal.item))
                    {
                        string u = RowKindOf(goal.item.ToString(), server);
                        if (AIBasePlanSlots.IsDedicatedUse(u)) uses.Add(u);
                    }
                    foreach (var kv in AIBody.InventoryCounts(server, player))
                        if (kv.Value > 0 && AIBasePlanPlace.BaseItem(server, kv.Key))
                        {
                            string u = RowKindOf(kv.Key.ToString(), server);
                            if (AIBasePlanSlots.IsDedicatedUse(u)) uses.Add(u);
                        }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: live slot demand read failed", e); }
        return uses;
    }

    // POST /v1/judge (S3 contract): the prompt made on the worker thread + the runner's retry note (AIBasePlanFlow.Body)
    static void Send(JudgeDo d)
    {
        if (!AIHubPolicyGame.HubOn && _brain != null && d?.Send?.Kind == AIBasePlanFlow.FarmPlan.Name)
        {
            var rec = _set?.Find(d.Send.BaseId);
            bool aborted = _brain.AbortHubFarmSendIfOff(rec, d.Send, NowMs);
            if (_brain.TakeChanged()) Save(null);
            if (aborted) return;
        }
        string text = d.Send.Map != null && _text.TryGetValue(d.Send.Map, out var t) ? t : d.Send.Map is BasePlanJudgeMap bm && bm.Grid != null ? AIBasePlanMap.Prompt(bm.Grid)
            : d.Send.Map is FarmPlanJudgeMap fm && fm.Input != null ? AIFarmPlanRules.Prompt(fm.Input, fm.Fit) : "";
        string body = AIBasePlanFlow.Body(d.Send, _world, text);
        if (d.Send.Map is FarmPlanJudgeMap fmSnap && !string.IsNullOrEmpty(fmSnap.SnapshotJson))
        {
            var extra = new StringBuilder();
            extra.Append(",\"farm_snapshot\":").Append(fmSnap.SnapshotJson);
            if (!string.IsNullOrEmpty(d.Send.Retry))
                extra.Append(",\"retry_note\":").Append(ExpJson.S(d.Send.Retry));
            if (body.EndsWith("}", StringComparison.Ordinal))
                body = body.Substring(0, body.Length - 1) + extra.ToString() + "}";
        }
        _req = new UnityWebRequest(AIPlanner.BridgeUrl + "/v1/judge", "POST");
        _req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
        _req.downloadHandler = new DownloadHandlerBuffer();
        _req.SetRequestHeader("Content-Type", "application/json");
        // base_plan and multi-turn farm_plan share the 260 s request timeout (bridge 240 s < mod 260 s < runner 280 s)
        _req.timeout = (d.Send.Kind == AIBasePlanFlow.BasePlan.Name || d.Send.Kind == AIBasePlanFlow.FarmPlan.Name) ? (int)AIBasePlanFlow.BasePlanRequestSec : 160;
        _req.SendWebRequest();
        _reqSend = d.Send; _reqAt = NowMs;
        Log($"send #{d.Send.Seq} {d.Send.Kind} chars={body.Length}");
    }

    // the reply as S4's (a 429 is a failed call like any other: the runner's Classify — no 85 % skip, B7 검수 꼭 3)
    static void Replied(JudgeFlow flow, long now)
    {
        var req = _req; var s = _reqSend; _req = null; _reqSend = null;
        string text = req.downloadHandler != null ? req.downloadHandler.text : "";
        var result = req.result; long code = req.responseCode; string err = req.error;
        req.Dispose();
        bool noConnection = result == UnityWebRequest.Result.ConnectionError && code == 0;
        bool timedOut = noConnection && (err ?? "").IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0;
        var reply = noConnection ? new JudgeReply { Http = 0, TimedOut = timedOut, Detail = err ?? "" } : JudgeReply.Of((int)code, text, false);
        Log($"reply #{s?.Seq} ms={now - _reqAt} http={(noConnection ? 0 : code)}{(noConnection ? " (" + err + ")" : "")}");
        flow?.Replied(s, reply, now);
    }

    // Accept · StandIn: brain.Done (Current(d) first, the read's range in the record) → saved, the judged map file first
    static void Apply(JudgeDo d)
    {
        if (_set == null) { Log($"{d.Act} #{d.Job?.Id} dropped: base-plan.json not read"); return; }
        var read = d.Map as BasePlanJudgeMap;
        bool plan = d.Job?.Kind == AIBasePlanFlow.BasePlan;
        bool accept = d.Act == JudgeAct.Accept && plan;
        bool ended = plan && (accept && !d.Partial || d.Act == JudgeAct.Close);   // 3판 2.2-7: the judgement's end (its dig job made then)
        var rec = _brain.Done(_set, d, LookNow(), UnixSec, (accept || d.Act == JudgeAct.Close) && read?.Input?.Area != null ? InputFileOf(read.Input.Area.baseId) : "");
        TellFarmAskDone();
        if (accept && d.Verdict is BasePlanVerdict nv && nv.Moves.Count > 0)   // ②단계 N5 (5.2): the moves read
            foreach (var m in nv.Moves) Log($"move plan {m.Id} {m.Item} ent({m.EntX},{m.EntY}) → {m.To} owner={m.Owner} origin={m.Origin} state={m.State}");
        if (rec == null) return;
        _mrFrame = -1;
        if (d.Act == JudgeAct.Accept && d.Job?.Kind == AIBasePlanFlow.FarmPlan
            && rec.Farm?.Expand != null && !rec.Farm.Expand.Asked && rec.FarmExpandBlock?.Blocked != true)
            _farmExpandPending = true;
        if (accept) { _waitTicks++; AIBasePlanPlace.OnDesignAccepted(_readServer, rec.Slots, rec.JudgeId); }   // B9 (H1): a design came — the base items waiting for it make progress and get notified
        // 기지 넓히기 W2: the dig job this answer made is dug on the map and facts it was checked on (a restart reads them again: DigInput)
        if (ended) RememberJudgedDig(rec, read);
        Save(accept || d.Act == JudgeAct.Close ? read : null);
    }

    // 3.7: the brain's notices in chat — the member who read the job (still in the world), else the first in the world; with no
    // member in the world they wait (NoticesHeld at most, the oldest dropped first) for the first one to join; a notice with NoUpper
    // says that when the speaking member's upper LLM cannot take words, read when said
    const int NoticesHeld = 8;
    static void SayNotices()
    {
        if (_brain == null || _brain.Notices.Count == 0) return;
        AIAgent who = AIAgent.ById(_readBy);
        if (who == null || !AIPlayerSpikeMod.IsJoined(who)) { who = null; foreach (var a in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(a)) { who = a; break; } }
        if (who == null)
        {
            while (_brain.Notices.Count > NoticesHeld) { Log($"notice dropped (no member in the world, {NoticesHeld} held): {_brain.Notices[0].Key}"); _brain.Notices.RemoveAt(0); }
            return;
        }
        bool upper; using (AIAgent.Enter(who)) upper = AIPlanner.UpperUsable();   // the speaking member's upper LLM, when said
        foreach (var n in _brain.Notices) AIPlanner.SayFor(who, upper || n.NoUpper == "" ? n.Text : n.NoUpper);
        _brain.Notices.Clear();
    }
}
