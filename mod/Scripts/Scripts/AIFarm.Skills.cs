// Farm work on a list of tiles, one kind per action (FarmSkill): hoe new plots, plant a seed, water, fill the can (one
// water tile), harvest ripe crops. For each tile: walk next to it when not within reach, hold the tool / seed in a
// hotbar slot, aim at the tile (ClientInput.wasAiming + mouseOrJoystickWorldPoint) and press the secondary use briefly
// (one game action per press: hoe cooldown 0.4 s, can 0.35 s), then watch the tile / bag for the result (up to 4
// presses). A held hoe would flatten the plot it just dug, so it is never held.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public partial class FarmSkill : AISkill, ILifeResult, IFarmGame, IFailureFacts
{
    private readonly string _act;
    private readonly List<int2> _tiles;
    private readonly ObjectID _item;
    private readonly AIWalkStep _walk = new AIWalkStep();
    // farmflow C1 (2026-11-15, farmrange-design-34.md 7절 C1): the order of Tick is Core AIFarmFlow (walk / re-aim per
    // tile by its AIFarmApproach, the press and its wait, the next tile); this class answers it through IFarmGame. The
    // old names below read the flow's state, so the lines that use them stay as they were.
    private readonly AIFarmFlow _flow;
    private int _i => _flow.Index;
    private int _presses => _flow.Presses;
    private int _slot => _flow.Slot;
    private float _tileAt => _flow.TileAt;
    private bool _navOn => _flow.NavOn;
    private bool _tileHit => _flow.TileHit;
    private readonly AIFarm.Selection _selection;
    private int _boundSlot = -1;
    private readonly List<int> _sourceSlots = new List<int>();
    private int _sourceIndex, _sourceUsed;
    private Dictionary<string, int> _mainBefore;
    public int ConfirmedWork => _done;
    internal string ActMode => _act;
    internal void CollectRemainingTiles(HashSet<int2> dst)
    {
        if (dst == null || _tiles == null || Status != SkillStatus.Running) return;
        for (int i = math.max(0, _i); i < _tiles.Count; i++) dst.Add(_tiles[i]);
    }
    // the tiles this run did its act on, each counted once (ConfirmedWork is their count)
    internal IReadOnlyCollection<int2> CountedTiles => _counted;
    public int RequestedWork => _selection?.Offered ?? _tiles.Count;
    public int ConfirmedReceived { get; private set; }
    public string ResultStage => _act == "harvest" ? "harvested_tiles_and_main_inventory" : "changed_tiles";
    private int _done, _attackSlot = -1;
    // farmfix B: a RootPlant target of a hoe harvest is hit instead (_tileHit, decided once per tile by the flow)
    private Entity _hitCrop = Entity.Null;   // farmfix A P1: the hit crop and its health at the press (a hit that only hurt it is a change)
    private int _hitHp = -1;
    private bool Attacking => _selection != null && _selection.Attack || _tileHit;
    private bool Seeding => _selection != null && _selection.Seeder;
    internal bool SeederBlocked { get; private set; }
    private Dictionary<ObjectID, int> _invBefore;
    private readonly TileFailures _fails;   // the tiles this run could not do, by cause (the summary, the failure report and the repeat key read it)
    private string _detail, _stopWhy = "", _stopWhyShape = "";   // the summary's reason without its count head, and the run's stop words (Summary)
    private string _badStopShape;
    private FailureReasonFact? _lastHarvestLimit;

    public FarmSkill(string act, List<int2> tiles, ObjectID item)
    {
        _act = act; _tiles = tiles == null ? new List<int2>() : new List<int2>(tiles); _item = item;
        _flow = new AIFarmFlow(_tiles.Count);
        _fails = new TileFailures(act == "hoe" ? "일굴 칸" : act == "plant" ? "심을 칸" : act == "water" ? "물 줄 칸" : act == "fill" ? "물 뜰 칸" : act == "harvest" ? "거둘 칸" : "밭 칸");
        ActWire();   // the interaction record: the failed tiles' ground and their act facts (AIFarm.Acts.cs)
        Name = act == "hoe" ? "밭 일구기" : act == "plant" ? "씨앗 심기" : act == "water" ? "물 주기" : act == "fill" ? "물 채우기" : act == "harvest" ? "거두기" : "밭 일";
        if (_tiles.Count > 0) SetWorkKey($"farm:{act}:{_tiles[0].x},{_tiles[0].y}", FailureWorkKeyFact.AtTile($"farm:{act}:#,#", _tiles[0].x, _tiles[0].y));
        else SetWorkKey($"farm:{act}", FailureWorkKeyFact.Plain($"farm:{act}"));
    }

    public FarmSkill(AIFarm.Selection selection) : this(selection?.Mode ?? "", selection?.Tiles, selection == null ? ObjectID.None : selection.Item.objectID)
    {
        _selection = selection; _boundSlot = selection?.SourceSlot ?? -1;
        if (selection != null && !string.IsNullOrEmpty(selection.Key))
            SetWorkKey(selection.Key, selection.WorkKey.HasValue ? selection.WorkKey : FailureWorkKeyFact.Plain(selection.Key));
        if (selection != null) _sourceSlots.AddRange(selection.SourceSlots);
    }
    private static Dictionary<string, int> MainCounts(World w, Entity p)
    {
        var counts = new Dictionary<string, int>();
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
            if (AIInventory.Read(w, p, i, out var item) && item.objectID != ObjectID.None)
            { string key = item.objectID + "#v" + item.variation; counts.TryGetValue(key, out int n); counts[key] = n + AIInventory.Quantity(item); }
        return counts;
    }
    private void Received(World w, Entity p)
    {
        if (_act != "harvest" || _mainBefore == null) return;
        int n = 0;
        foreach (var pair in MainCounts(w, p))
        {
            bool produce = _selection == null;
            if (_selection != null) foreach (var tile in _selection.Before) if (tile.HarvestId != ObjectID.None && pair.Key.StartsWith(tile.HarvestId + "#v", StringComparison.Ordinal)) { produce = true; break; }
            if (!produce) continue;
            _mainBefore.TryGetValue(pair.Key, out int before); n += math.max(0, pair.Value - before);
        }
        ConfirmedReceived = n;
    }
    public override bool Start(World server, Entity player, float now)
    {
        if (_tiles.Count == 0) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed("대상 칸이 없음")); return false; }
        if (_act == "harvest") foreach (var tile in _tiles)
        {
            var limit = AIGathering.HarvestLimitFact(server, player, tile, "FarmSkill.Start harvest");
            if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); Status = SkillStatus.Failed; SetFailure(limit.Value); return false; }
        }
        if (_selection != null)
        {
            var stale = AIFarm.SelectionStaleFact(server, player, _selection);
            if (stale.HasValue) { Status = SkillStatus.Failed; SetFailure(stale.Value); return false; }
        }
        _mainBefore = MainCounts(server, player);
        string with;
        if (Attacking)
        {
            // 검수 1 F2: a crop is an object — hit with the attack weapon, but never a beam weapon (its ray passes over it)
            _attackSlot = AIBody.ObjectHitSlot(server, player, out with, out string swap, out string beamFact);
            if (!string.IsNullOrEmpty(swap)) Facts.Add(swap);
            if (beamFact != "") Facts.Add(beamFact);
            if (_attackSlot < 0) { Status = SkillStatus.Failed; Reason = AIBody.CanHitObject(server, player, out _, out string noHold) ? "손에 들 빈 칸이나 무기가 없음" : noHold; return false; }
        }
        else
        {
            ObjectID hold = HeldItem(server, player);
            if (hold == ObjectID.None) { Status = SkillStatus.Failed; Reason = _act == "plant" && !Seeding ? $"가방에 {_item}이(가) 없음" : _act == "hoe" || _act == "harvest" ? "괭이가 없음" : Seeding ? "씨앗 뿌리개가 없음" : "물뿌리개가 없음"; return false; }
            with = hold.ToString();
        }
        _invBefore = AIBody.InventoryCounts(server, player);
        Facts.Add($"{_act} tiles [{string.Join(" ", _tiles.ConvertAll(t => $"({t.x},{t.y})"))}] with {with}{(Attacking ? " (hit to harvest)" : Seeding ? " (seeder)" : "")}");
        _flow.Start(now);
        AIFarm.BumpFarmAttempt();
        AIFarm.RegisterActiveSkill(AIAgent.Cur?.Id, this);
        return true;
    }

    private ObjectID HeldItem(World server, Entity player)
    {
        if (_selection != null)
        {
            if (_act == "plant" && _sourceSlots.Count > 0 && !_selection.Seeder)
            {
                while (_sourceIndex < _sourceSlots.Count)
                {
                    var before = _selection.SourceItems[_sourceIndex];
                    _boundSlot = _sourceSlots[_sourceIndex];
                    if (!AIInventory.Read(server, player, _boundSlot, out var seed)) return ObjectID.None;
                    int remaining = before.amount - _sourceUsed;
                    if (remaining == 0)
                    {
                        if (seed.objectID != ObjectID.None && (!AIInventory.Identity(seed, before) || seed.amount != 0)) return ObjectID.None;
                        _sourceIndex++; _sourceUsed = 0; continue;
                    }
                    return AIInventory.Identity(seed, before) && seed.amount == remaining ? seed.objectID : ObjectID.None;
                }
                return ObjectID.None;
            }
            if (!AIInventory.Read(server, player, _boundSlot, out var item) || !AIInventory.Identity(item, _selection.Item)) return ObjectID.None;
            if (_act == "plant") return item.amount > 0 ? item.objectID : ObjectID.None;
            return !PlayerController.ItemIsBroken(item.objectData) ? item.objectID : ObjectID.None;
        }
        if (_act == "plant") { AIBody.InventoryCounts(server, player).TryGetValue(_item, out int c); return c > 0 ? _item : ObjectID.None; }
        if (_act == "hoe" || _act == "harvest") return AIFarm.Hoe(server, player);
        return AIFarm.WaterCan(server, player, out var id, out _, out _, out _) ? id : ObjectID.None;
    }

    // The target needs nothing (already dug / planted / watered / harvested / can full).
    private bool Satisfied(World server, Entity player, int2 t)
    {
        var tr = new AITileReader(server);
        switch (_act)
        {
            case "hoe": return AIFarm.IsDug(tr, t);
            case "plant": return AIFarm.CropsInView(server, AIBody.Pos(server, player)).ContainsKey(t);
            case "water": return AIFarm.IsWatered(tr, t);
            case "fill":
                if (_selection != null) return AIInventory.Read(server, player, _boundSlot, out var selected) && AIInventory.Identity(selected, _selection.Item) && selected.amount > _selection.Item.amount;
                return AIFarm.WaterCan(server, player, out _, out int w, out int mx, out _) && mx > 0 && w >= mx;
            case "harvest":
                var cr = AIFarm.CropsInView(server, AIBody.Pos(server, player));
                return !cr.TryGetValue(t, out var c) || !c.ripe;
        }
        return true;
    }

    // Result of the last press on this target (for the summary and memory).
    // Review L5: a seeder plants the first seed of the player's buffer, and moving the tool into the hand can change that
    // order. A crop of another kind on a target is not this choice's work: it is told, not counted.
    private bool WrongSeed(World server, Entity player, int2 t)
    {
        if (!Seeding || _selection.SeedItems.Count == 0) return false;
        var want = AIFarm.SeedHarvest(server, _selection.SeedItems[0]); if (want == ObjectID.None) return false;
        if (!AIFarm.CropsInView(server, AIBody.Pos(server, player)).TryGetValue(t, out var crop) || crop.harvest == ObjectID.None || crop.harvest == want) return false;
        ObserveOnce("seeder-other-seed:" + t, $"({t.x},{t.y})에 고른 종자({_selection.SeedItems[0].objectID})가 아닌 다른 작물({crop.id})이 심김 — 씨앗 뿌리개는 가방 앞쪽 첫 종자를 씀; 이 칸은 작업으로 세지 않음");
        return true;
    }
    private void Note(World server, Entity player, int2 t)
    {
        if (_act == "plant" && WrongSeed(server, player, t)) return;
        if (_act == "hoe") AIFarm.NotePlot(t);
        if (!_counted.Add(t)) return;   // farmhoe 3 M1 / farmrange 2: a tile counts once (a press's side change was counted at its press)
        if (_act == "harvest") AIFarm.NoteHarvest(1);
        if (_act == "plant" && _selection != null && !_selection.Seeder) _sourceUsed++;
        _done++;
        ActOk(t);   // the interaction record: an ok tile of the goal run
    }

    // farmflow C1: the order is AIFarmFlow.Step; the reads and effects it asks for are below (IFarmGame), each the old
    // Tick's statements for that step, word for word, with the old Tick's locals (server, player, now, t, me, hit)
    public override BodyInput Tick(World server, Entity player, float now)
    {
        float3 me = AIBody.Pos(server, player);
        Received(server, player);
        _w = server; _p = player; _now = now; _me = me;
        return Act(server, player, _flow.Step(this, now));
    }
    private World _w;
    private Entity _p;
    private float _now;
    private float3 _me;   // the body's position this tick (read again after a walk: IFarmGame.Off)
    private int2 T => _tiles[_i];

    // the flow's act as the body's input; a finish words its reason as the old Tick did (farmflow C2, review T1·S1: the
    // conversion is Core AIFarmFlow.Out, tested in core-tests FF23; here only the copy into BodyInput and the Summary,
    // which read game types / the world). An act Out does not know ends the run as failed, logged.
    private BodyInput Act(World server, Entity player, FarmAct a)
    {
        if (SeederBlocked) return Finish(_done > 0 ? SkillStatus.Done : SkillStatus.Failed, Summary(server, player, _badStop, _badStopShape));
        if (_flow.PressAt >= 0f) _lastPressAt = _flow.PressAt;   // farmflow C4: the last use press (a turn waits out its cooldown)
        var o = AIFarmFlow.Out(a, _slot, _me.xz, _i < _tiles.Count ? T : default, Attacking, _selection != null ? _selection.Requested : 0, _badStop);
        if (!o.Finish)
            return new BodyInput { move = o.Input.move, face = o.Input.face, primary = o.Input.primary, secondary = o.Input.secondary, slot = o.Input.slot, aim = o.Input.aim, hasPoint = o.Input.hasPoint, point = o.Input.point,
                usePress = o.Input.usePress, nudge = o.Input.nudge, rotatePress = o.Input.rotatePress, rotateTool = o.Input.rotateTool };
        if (o.Unknown) AIPlayerSpikeMod.Log($"SKILL {Name}: farm flow gave {a} — run failed ({o.Why})");
        string whyShape = o.Stop == FarmStop.Limit && _lastHarvestLimit.HasValue ? _lastHarvestLimit.Value.Shape
            : o.Stop == FarmStop.BadStop && _badStopShape != null ? _badStopShape
            : o.WhyShape ?? o.Why;
        if (!o.Done) PrepareFailure(whyShape);
        return Finish(o.Done ? SkillStatus.Done : SkillStatus.Failed, o.Summarize ? Summary(server, player, o.Why) : o.Why);
    }

    bool IFarmGame.Attacking => Attacking;
    bool IFarmGame.HasSelection => _selection != null;
    int IFarmGame.Requested => _selection != null ? _selection.Requested : 0;
    int IFarmGame.Done => _done;
    string IFarmGame.BadStop => _badStop;
    bool IFarmGame.Satisfied() => Satisfied(_w, _p, T);
    string IFarmGame.HarvestLimit()
    {
        if (_act != "harvest") return null;
        World server = _w; Entity player = _p; int2 t = T;
        _lastHarvestLimit = AIGathering.HarvestLimitFact(server, player, t, "FarmSkill.Tick harvest 입력 전");
        if (_lastHarvestLimit.HasValue) ObserveOnce("explicit-max", _lastHarvestLimit.Value.Text);
        return _lastHarvestLimit?.Text;
    }
    void IFarmGame.SettledDone()
    {
        World server = _w; Entity player = _p; float now = _now; int2 t = T;
        SettleRange(server, player, now, true);
        SettleHit(server, player, t);
        Note(server, player, t);
        AIPlayerSpikeMod.Log($"SKILL {Name}: ({t.x},{t.y}) done after {_presses} press(es), {now - _tileAt:F1}s");
    }
    bool IFarmGame.SettleWait()
    {
        World server = _w; Entity player = _p; float now = _now; int2 t = T;
        bool changed = SettleRange(server, player, now, false) | HitChanged(server, player, t);
        SettleHit(server, player, t);
        return changed;
    }
    void IFarmGame.GaveUp()
    {
        int2 t = T;
        var blocker = AITileBlocker.InspectTile(_w, _p, t, _act);
        string baseWhy = $"{_presses}번 눌러도 변화 없음(연달아 {AIFarmApproach.NoChangeCap}번)";
        string why = AITileBlockerRules.FormatFailureDetail(baseWhy, blocker);
        string blockLabel = AITileBlockerRules.FormatFailureDetail("눌러도 칸 상태가 바뀌지 않음", blocker);
        AIPlayerSpikeMod.Log($"SKILL {Name}: ({t.x},{t.y}) given up after {_presses} press(es): {AIFarmApproach.NoChangeCap} in a row changed nothing{(Attacking ? " (hit)" : "")}{(blocker.IsBlocked ? " [" + blocker.Reason + "]" : "")}");
        _fails.Add(t.x, t.y, blockLabel, why, key: "눌러도 칸 상태가 바뀌지 않음", whyCode: "no_change");
        AIFarm.NoteFarmFail(_act, t, WayReason.FarmNoChange, why, blockLabel);
        ObserveOnce("farm-no-change:" + t, $"({t.x},{t.y}) {_presses}번 눌렀으나 상태 변화 확인 안 됨{(blocker.IsBlocked ? " — " + blocker.Reason : "")} — 연달아 {AIFarmApproach.NoChangeCap}번이라 그 칸을 {AIFarm.FarmFailSeconds(_act, t):F0}초 빼고 다음 칸으로");
    }
    // a seeder press plants its whole area: a target planted by an earlier press of this run is this run's work,
    // not a changed tile
    bool IFarmGame.SeederPlanted() { World server = _w; Entity player = _p; int2 t = T; return Seeding && _i < _selection.Before.Count && !_selection.Before[_i].HasCrop && Satisfied(server, player, t); }
    void IFarmGame.CountSeeded()
    {
        World server = _w; Entity player = _p; int2 t = T;
        { if (!WrongSeed(server, player, t) && _counted.Add(t)) { _done++; ActOk(t); } AIPlayerSpikeMod.Log($"SKILL {Name}: ({t.x},{t.y}) planted by the seeder's area"); }
    }
    // farmhoe (2026-11-14) / farmrange 2: a press works on its whole area; a chosen tile a press of this run changed
    // (dug, watered, harvested, planted) is this run's work (Core/AIFarmHoeRule.Judge), the same as the seeder's area above
    string IFarmGame.TileStale(out bool byThisRun) { World server = _w; Entity player = _p; var r = AIFarm.TileStale(server, player, _selection, _i, _run, out byThisRun); _staleUnseen = r == AIFarm.StaleUnseenWhy; return r; }
    private bool _staleUnseen;
    bool IFarmGame.StaleUnseen => _staleUnseen;
    void IFarmGame.SkipStale(string why, bool doneByOther) { int2 t = T; AIPlayerSpikeMod.Log(doneByOther ? $"SKILL {Name}: ({t.x},{t.y}) {AIFarmFlow.OtherDid} — skipped" : $"SKILL {Name}: ({t.x},{t.y}) changed without harm ({why}) — skipped"); }
    bool IFarmGame.ByRunSet() { int2 t = T; return _act == "hoe" && _run.Dug.Contains(t) || _act == "water" && _run.Watered.Contains(t) || _act == "harvest" && _run.Harvested.Contains(t); }
    void IFarmGame.DoneByArea() { World server = _w; Entity player = _p; int2 t = T; Note(server, player, t); AIPlayerSpikeMod.Log($"SKILL {Name}: ({t.x},{t.y}) done by the tool's area (an earlier press of this run)"); }
    void IFarmGame.NeedsNothing() { int2 t = T; AIPlayerSpikeMod.Log($"SKILL {Name}: ({t.x},{t.y}) needs nothing (already)"); }
    // farmfix B (base14e2 live run L8): a RootPlant is no hoe target (PlacementHandlerDigging 151: the hoe takes the dug
    // ground under it, so a press there dug up the unripe plants beside it, the next flattened the field); a hoe
    // harvest hits it instead (Core AIFarmRange.ByHit; its health, PlayerController.OnHarvest), decided once per tile
    FarmTileMode IFarmGame.TileMode()
    {
        World server = _w; Entity player = _p; int2 t = T;
        if (_act == "harvest" && _selection != null && !_selection.Attack)
        {
            var cell = AIFarm.ReadRange(server, player, t, 1, false);
            if (cell.Length == 1 && AIFarmRange.ByHit(cell[0]))
            {
                // farmfix R3 (review): the hand is found per RootPlant tile (the hoe may since sit in the slot an earlier
                // one emptied) and never by moving the hoe's hotbar slot into the bag (keep)
                _attackSlot = AIBody.ObjectHitSlot(server, player, out string with, out string hitSwap, out string beamFact, _boundSlot >= 0 && _boundSlot < 10 ? _boundSlot : -1);
                if (!string.IsNullOrEmpty(hitSwap)) Facts.Add(hitSwap);
                if (beamFact != "") Facts.Add(beamFact);
                if (_attackSlot >= 0 && _attackSlot == _boundSlot) _attackSlot = -1;   // the hoe's own slot is no hand to hit with
                if (_attackSlot < 0)
                {
                    string why = "RootPlant은 괭이로 못 거두는데(게임 규칙) 쳐서 거둘 손 칸이 없음";
                    _fails.Add(t.x, t.y, why, whyCode: "no_hand"); AIFarm.NoteFarmFail(_act, t, WayReason.FarmHold, why);
                    return FarmTileMode.Skip;
                }
                Facts.Add($"({t.x},{t.y}) {(ObjectID)cell[0].CropId}: 괭이 대상이 아님(게임 규칙) — 손 칸 {_attackSlot}{(with != "" ? " " + with : "")}(으)로 쳐서 거둠");
                AIPlayerSpikeMod.Log($"SKILL {Name}: ({t.x},{t.y}) {(ObjectID)cell[0].CropId} is no hoe target: hit to harvest with slot {_attackSlot}");
                return FarmTileMode.Hit;
            }
        }
        return FarmTileMode.Tool;
    }
    float2 IFarmGame.Off(bool reread)
    {
        World server = _w; Entity player = _p; int2 t = T;
        if (reread) _me = AIBody.Pos(server, player);
        return math.abs((float2)t - _me.xz);
    }
    bool IFarmGame.StartWalk()
    {
        World server = _w; Entity player = _p; float now = _now; int2 t = T; float3 me = _me; bool hit = Attacking;
        if (!AIFarm.StandFor(server, player, new AITileReader(server), me, t, out int2 stand, hit)) return false;
        _walk.Start(server, player, stand, hit ? AIFarmApproach.HitTolerance : 0.45f, now);
        return true;
    }
    FarmNav IFarmGame.WalkTick(bool arriveNow, out FarmWalkInput wi)
    {
        var st = _walk.Step(_w, _p, _now, out var bi, arriveNow: arriveNow, holdSlot: -1);
        wi = new FarmWalkInput { Move = bi.move, Face = bi.face, UsePress = bi.usePress, Nudge = bi.nudge };
        return st == WalkStatus.Failed ? FarmNav.Failed : st == WalkStatus.Moving ? FarmNav.Moving : FarmNav.Arrived;
    }
    void IFarmGame.StopWalk() => _walk.Stop();
    void IFarmGame.WalkFail(FarmWalkFail kind)
    {
        int2 t = T; bool hit = Attacking;
        if (kind == FarmWalkFail.NoStand) WalkFail(t, $"옆에 설 칸 없음{(hit ? "(칠 때는 상하좌우 옆 칸만)" : "")}", noStand8: !hit);
        else if (kind == FarmWalkFail.NavFailed && _walk.NoWay != null)
        {
            var nw = _walk.NoWay; bool facts = !nw.Failed && !nw.MapConnects;
            WalkFail(t, "가지 못함: 길 없음", nw.ShortText(), facts ? (nw.Reached > 1 ? nw.Closest : nw.Start) : ((int, int)?)null, facts ? nw.BlockTiles : null, "가지 못함: 길 없음[" + nw.KeyKind + "]", facts ? nw.KindWords : "");
        }
        else if (kind == FarmWalkFail.NavFailed) WalkFail(t, "가지 못함", _walk.FailReason);
        else WalkFail(t, $"옆에 닿지 못함{(hit ? " (휘두름이 닿는 자리 아님)" : "")}");
    }
    // tool / seed in a hotbar slot (re-checked per tile: a swap may have moved it)
    int IFarmGame.Hand(out FarmAct fail)
    {
        World server = _w; Entity player = _p;
        fail = default;
        string swap = "";
        int slot;
        if (Attacking) slot = _attackSlot;
        else
        {
            ObjectID hold = HeldItem(server, player);
            if (hold == ObjectID.None) { fail = FarmAct.Finish(_done > 0 ? FarmEnd.Done : FarmEnd.Failed, FarmStop.Hand, _act == "plant" && !Seeding ? "씨앗이 떨어짐" : "도구가 없어짐"); return -1; }
            slot = _selection == null ? AICraft.HotbarSlotFor(server, player, hold, out swap) : SelectedHotbar(server, player, out swap);
            if (slot < 0) { fail = FarmAct.Finish(FarmEnd.Failed, FarmStop.Hand, $"{hold}을(를) 손 칸에 놓을 수 없음", false); return -1; }
        }
        if (!string.IsNullOrEmpty(swap)) AIPlayerSpikeMod.Log($"SKILL {Name}: {swap}");
        if (slot < 0) { fail = FarmAct.Finish(FarmEnd.Failed, FarmStop.Hand, "손에 들 칸이 없음", false); return -1; }
        return slot;
    }
    bool IFarmGame.HoldBack()
    {
        World server = _w; Entity player = _p; float now = _now; int2 t = T;
        if (RangeAct) BeginRange(server, player, t, now);
        // Pre-press Seeder guard for 1x1 / non-resizable seeders (and double-check after Hand swap).
        if (Seeding && !SeederPrePressCheck(server, player, _rangeStart, _rangeK, _rangeBefore, _rangeExact, out string seedWhy))
        {
            SeederBlocked = true;
            _badStop = $"씨앗 뿌리개 누르기 직전 검증 실패({seedWhy}) — 손 심기로 전환";
            _rangeBefore = null;
            AIPlayerSpikeMod.Log($"FARM SEEDER HOLD: at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] {seedWhy} — 0 presses, falling back to hand plant");
            return true;
        }
        // farmfix B: a hoe press whose predicted action would harm its area (DIG_UP over unripe plants or floor, FLATTEN;
        // Core AIFarmRange.HoeHarm) is not pressed: the tile is skipped and left out of the options for a while (there is
        // no size change yet; the hoe's harvest and hoeing stay as they are)
        string harm = HoeHold(out string harmAt);
        if (harm != null)
        {
            AIPlayerSpikeMod.Log($"FARM HOLD: {_act} at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] R ({_rangeStart.x},{_rangeStart.y}) k{_rangeK} predicted {_rangePredict}: would harm {harm} [{harmAt}] — not pressed, tile skipped");
            _rangeBefore = null;
            string why = $"괭이 {_rangeK}x{_rangeK} 범위 누름이 {harm}({harmAt}) — 누르지 않고 건너뜀";
            _fails.Add(t.x, t.y, $"괭이 {_rangeK}x{_rangeK} 범위 누름이 {harm}(누르지 않고 건너뜀)", "해칠 칸 " + harmAt, key: $"괭이 #x# 범위 누름이 {harm}(누르지 않고 건너뜀)", whyCode: "harm");
            AIFarm.NoteFarmFail(_act, t, WayReason.FarmHold, why);
            return true;
        }
        return false;
    }
    void IFarmGame.Pressed() { World server = _w; Entity player = _p; int2 t = T; NoteHit(server, player, t); }
    void IFarmGame.NewTile()
    {
        _hitCrop = Entity.Null; _hitHp = -1; _hitAround = null;   // farmfix A·B: per tile
        // farmflow C4: a turn asked for the last tile and not sent yet is dropped (else it turns the tool later); the plan is per tile
        if (_sizer != null && _sizer.Turning) AIFarmTurn.Drop("다음 칸으로 감", _now);
        _sizer?.NewTile();
        _fixedGuard.NewTile();
    }
    // farmflow C4 (2026-11-15, farmrange-design-34.md 2.6 / 3.5 / 7절 C4): the size of each press — Core AIFarmSizer plans
    // the largest size whose area the judge takes (AIFarmRange.Judge on the area's cells with the extras), turns the tool
    // to it (AIToolSize.Turner on the body's rotate reads, AIFarmTurn) and checks the area right before the press
    // (Recheck). A tool whose size does not turn (1x1) is pressed as before (Ready, Press; the hold-back stays).
    private AIFarmSizer _sizer;
    private readonly AIFarmFixedStartGuard _fixedGuard = new AIFarmFixedStartGuard();
    private AIFarmSizer Sizer => _sizer ?? (_sizer = new AIFarmSizer(AIFarmRange.PurposeOf(_act, Seeding)));
    private float _lastPressAt = -1f;
    private AIFarmRange.Cell[] _preRead;   // the recheck's read of the area, used by the press's BeginRange of the same frame
    private float _preReadAt = -1f;
    private int2 _preS; private int _preK;
    private bool PressRemovable => _act == "water" || _act == "fill";
    // the area with the extras for the plan and the recheck; a failed read is null (the judge refuses it: not read)
    private AIFarmRange.Cell[] PressRead(World server, Entity player, int2 s, int k)
    {
        try { return AIFarm.ReadRange(server, player, s, k, PressRemovable, true); }
        catch (Exception e) { if (!_rangeErr) { _rangeErr = true; AIPlayerSpikeMod.LogError($"SKILL {Name}: range read for the size failed (logged once per run)", e); } return null; }
    }
    // the held tool's size and the game's start (ReadToolRange of the hand's slot)
    private AIFarmSizer.Tool PressTool(World server, Entity player, out ObjectID id, out AIFarm.ToolRange r)
    {
        id = ObjectID.None; r = default;
        if (_slot >= 0 && AIInventory.Read(server, player, _slot, out var held) && held.objectID != ObjectID.None) { id = held.objectID; r = AIFarm.ReadToolRange(server, player, held); }
        return new AIFarmSizer.Tool { Read = r.Read, Max = r.Max, Resizable = r.Resizable, Var = r.Var, K = r.K };
    }
    // the judge's context: the request's tiles left (hoe, seeder), the water, the selection's area and the field (hoe)
    private AIFarmRange.JudgeCtx PressCtx(World server, Entity player, int2 t, int max)
    {
        bool limit = _selection != null && _selection.Requested > 0 && (_act == "hoe" || Seeding);
        bool water = PressRemovable && AIFarm.WaterCan(server, player, out _, out int wl, out _, out _) && wl > 0;
        var sel = _selection;
        IFarmField field = null;
        if (_act == "hoe") { AIFarmSizer.Box(t, max, out var s0, out int side); field = AIFarm.FieldRule(server, player, s0 - 1, side + 2); }
        // farmdefect 2: the area holds the water's size too (a can of size 2+ waters every dry dug tile of its square)
        var ctx = new AIFarmRange.JudgeCtx { Left = limit ? math.max(0, _selection.Requested - _done) : -1, HasWater = water, InArea = _act == "hoe" || _act == "water" ? (Func<int2, bool>)(n => AIFarm.InSelectionArea(sel, n)) : null, Field = field };
        if (Seeding)
        {
            ctx.InArea = n => AIFarm.InSelectionArea(sel, n);
            ctx.PatchOk = AIFarm.SeederPatchPredicate(server, player, sel);
        }
        return ctx;
    }

    // Verifies exact tool range, post-Hand-swap FirstSeederSeed ID/variation, available count >= effective gain, and area/patch Judge right before pressing.
    private bool SeederPrePressCheck(World server, Entity player, int2 start, int k, AIFarmRange.Cell[] cells, bool rangeExact, out string why)
    {
        why = "";
        if (!Seeding || _selection == null || _selection.SeedItems.Count == 0) return true;
        var expected = _selection.SeedItems[0];
        string expectedKey = $"{expected.objectID}#v{expected.variation}";
        bool hasFirst = AIFarm.FirstSeederSeedPublic(server, player, out ObjectID firstId, out int firstVar, out int totalCount);
        string actualKey = hasFirst ? $"{firstId}#v{firstVar}" : "";
        AIFarmRange.Verdict verdict = default;
        if (rangeExact && hasFirst && string.Equals(expectedKey, actualKey, StringComparison.Ordinal))
        {
            var readCells = cells ?? PressRead(server, player, start, k);
            verdict = AIFarmRange.Judge(AIFarmRange.Purpose.Seed, readCells, start, k, PressCtx(server, player, T, math.max(1, k)));
        }
        return AIFarmRange.SeederPrePressAllowed(rangeExact, hasFirst, expectedKey, actualKey, totalCount, verdict, out why);
    }
    FarmSize IFarmGame.Size(float now, out int rotateId, out int tool)
    {
        rotateId = 0; tool = 0;
        if (!RangeAct) return FarmSize.Ready;   // a hit, planting by hand: no area
        World server = _w; Entity player = _p; int2 t = T;
        var ht = PressTool(server, player, out var id, out _);
        if (Seeding && !ht.Read)
        {
            SeederBlocked = true;
            _badStop = "씨앗 뿌리개 효과 범위를 읽지 못함 — 손 심기로 전환";
            AIPlayerSpikeMod.Log($"FARM SEEDER SIZE: at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] tool range unread — 0 presses, falling back to hand plant");
            return FarmSize.Skip;
        }
        var sz = Sizer;
        if (!sz.Active(ht)) return FarmSize.Ready;
        // review M-1: the plan's reads (the area with the extras, the field's doors and objects) in the HITCH section farm.size
        var st = sz.Size(t, ht, (s, k) => { using (AIFrameProf.S("farm.size")) return PressRead(server, player, s, k); }, () => { using (AIFrameProf.S("farm.size")) return PressCtx(server, player, t, ht.Max); }, () => AIFarmTurn.Obs(server, sz.Asked, now, _lastPressAt));
        if (!string.IsNullOrEmpty(st.Log)) AIPlayerSpikeMod.Log(st.Log);
        if (st.Drop) AIFarmTurn.Drop("크기가 이미 맞음", now);
        if (st.Size == FarmSize.Turn) { rotateId = st.RotateId; tool = (int)id; }
        if (st.Size == FarmSize.Skip)
        {
            if (Seeding)
            {
                SeederBlocked = true;
                _badStop = $"씨앗 뿌리개 크기·패치 검증 실패({st.Why}) — 손 심기로 전환";
                _badStopShape = $"씨앗 뿌리개 크기·패치 검증 실패({st.WhyShape ?? st.Why}) — 손 심기로 전환";
                AIPlayerSpikeMod.Log($"FARM SEEDER SIZE: at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] {st.Why} — 0 presses, falling back to hand plant");
                return FarmSize.Skip;
            }
            AIPlayerSpikeMod.Log($"FARM HOLD: {_act} at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] {id} max {ht.Max} k {ht.K}: {(st.NoPlan ? $"size plan none ({st.Why})" : st.Why)} — not pressed, tile skipped");
            string why = st.NoPlan ? $"{id} 크기 1~{ht.Max} 모두 막힘({st.Why}) — 누르지 않고 건너뜀" : st.Why;
            if (st.NoPlan) _fails.Add(t.x, t.y, $"{id} 크기 1~{ht.Max} 모두 막힘(누르지 않고 건너뜀)", st.Why, key: $"{id} 크기 #~# 모두 막힘(누르지 않고 건너뜀)", whyCode: "size"); else _fails.Add(t.x, t.y, why, key: st.WhyShape ?? why, whyCode: "no_reach");
            AIFarm.NoteFarmFail(_act, t, WayReason.FarmSize, why);
        }
        return st.Size;
    }
    FarmCheck IFarmGame.Recheck(float now)
    {
        _preRead = null;
        if (!RangeAct) return FarmCheck.Press;
        World server = _w; Entity player = _p; int2 t = T;
        FarmCheck c;
        string why;
        int2 logStart;
        int logK;
        string logKind;
        if (_sizer == null || !_sizer.HasPlan)
        {
            PressTool(server, player, out _, out var fr);
            if (!fr.Read || fr.K < 1 || !fr.GameStartRead) return FarmCheck.Press;
            logStart = AIFarmRange.Start((float2)t, fr.K);
            logK = fr.K;
            logKind = "fixed-start";
            c = _fixedGuard.Check(now, logStart, fr.GameStartRead, fr.GameStart, fr.GameCanPlace, out why);
            if (c == FarmCheck.Press || c == FarmCheck.Wait) return c;
        }
        else
        {
            var ht = PressTool(server, player, out _, out var r);
            var plan = _sizer.Current;
            logStart = plan.S;
            logK = plan.K;
            logKind = "recheck";
            AIFarmRange.Cell[] cells = null;
            // review M-1: the recheck's reads in the HITCH section farm.recheck (only once the size and the game's start are right)
            Func<AIFarmRange.Cell[]> read = () => { using (AIFrameProf.S("farm.recheck")) return cells = PressRead(server, player, plan.S, plan.K); };
            c = _sizer.Recheck(now, ht, read, () => { using (AIFrameProf.S("farm.recheck")) return PressCtx(server, player, t, ht.Max); }, r.GameStartRead, r.GameStart, r.GameCanPlace, out why);
            if (c == FarmCheck.Press)
            {
                if (Seeding && !SeederPrePressCheck(server, player, plan.S, plan.K, cells, r.Read, out string seedWhy))
                {
                    SeederBlocked = true;
                    _badStop = $"씨앗 뿌리개 누르기 직전 검증 실패({seedWhy}) — 손 심기로 전환";
                    AIPlayerSpikeMod.Log($"FARM SEEDER RECHECK: at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] R ({plan.S.x},{plan.S.y}) k{plan.K} {seedWhy} — 0 presses, falling back to hand plant");
                    return FarmCheck.Skip;
                }
                _preRead = cells; _preReadAt = now; _preS = plan.S; _preK = plan.K; return c;
            }
            if (c == FarmCheck.Wait) return c;
        }
        AIPlayerSpikeMod.Log($"FARM PRESS #{_presses + 1} {_act} at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] R ({logStart.x},{logStart.y}) k{logK} hold ({logKind}: {why}) — not pressed{(c == FarmCheck.Skip ? $", tile skipped after {AIFarmSizer.HoldMax} holds" : logKind == "fixed-start" ? ", re-aiming" : ", size planned again")}");
        if (c == FarmCheck.Skip)
        {
            if (Seeding)
            {
                SeederBlocked = true;
                _badStop = $"씨앗 뿌리개 누르기 직전 확인 실패({why}) — 손 심기로 전환";
                AIPlayerSpikeMod.Log($"FARM SEEDER RECHECK SKIP: at ({t.x},{t.y}) [{_i + 1}/{_tiles.Count}] {why} — 0 presses, falling back to hand plant");
                return FarmCheck.Skip;
            }
            string w = $"누르기 직전 확인에서 {AIFarmSizer.HoldMax}번 멈춤(마지막: {why}) — 건너뜀";
            _fails.Add(t.x, t.y, $"누르기 직전 확인에서 {AIFarmSizer.HoldMax}번 멈춰 건너뜀", "마지막: " + why, key: "누르기 직전 확인에서 #번 멈춰 건너뜀", whyCode: "hold");
            AIFarm.NoteFarmFail(_act, t, WayReason.FarmSize, w);
        }
        return c;
    }

    // farmfix B: the harm a hoe press over the range just read would do (only with the exact range: the old 3x3 window is
    // not the press's area); harmAt = its tiles
    private string HoeHold(out string harmAt)
    {
        harmAt = "";
        if (_act != "hoe" && _act != "harvest" || Attacking) return null;
        if (_rangeBefore == null || !_rangeExact)
        {
            // farmfix R8 (review): not fixed — said once per run when the press goes without the check
            if (!_holdUnchecked) { _holdUnchecked = true; AIPlayerSpikeMod.Log($"FARM HOLD: {_act} check skipped ({(_rangeBefore == null ? "range read failed" : "tool range not read, old 3x3 window")}) — pressed as before (logged once per run)"); }
            return null;
        }
        var at = new List<int>();
        string harm = AIFarmRange.HoeHarm(_rangeBefore, at);
        if (harm == null) return null;
        var tiles = AIFarmRange.Tiles(_rangeStart, _rangeK);
        harmAt = string.Join(" ", at.ConvertAll(i => i < tiles.Count ? $"({tiles[i].x},{tiles[i].y})" : "?"));
        return harm;
    }
    private bool _holdUnchecked;
    // farmfix R4 (review): a tile the walk could not stand by is left out for a while too (the same tile was chosen again)
    // key: what makes two tiles the same cause (TileFailures); kinds: what was met, shown with the cause (also in the held tiles' words)
    private void WalkFail(int2 t, string cause, string detail = "", (int x, int y)? reached = null, IEnumerable<(int x, int y)> blocking = null, string key = null, string kinds = "", bool noStand8 = false)
    {
        _fails.Add(t.x, t.y, cause, detail, reached, blocking, key, kinds, whyCode: "no_reach");
        string shown = string.IsNullOrEmpty(kinds) ? cause : $"{cause}(막는 것: {kinds})";
        AIFarm.NoteFarmFail(_act, t, noStand8 ? WayReason.NoStand : WayReason.FarmHold, detail == "" ? shown : shown + ": " + detail, shown, accessFail: true, blocking: blocking);
    }
    // farmfix A P1: a hit's change — the crop gone or replaced, or its health lower than at the press.
    // farmfix R2 (review): the 3x3 around the hit crop read at the press too (SettleHit compares it)
    private void NoteHit(World server, Entity player, int2 t)
    {
        _hitCrop = Entity.Null; _hitHp = -1; _hitAround = null;
        if (!Attacking) return;
        try { _hitAround = AIFarm.ReadRange(server, player, t - 1, 3, false); } catch { _hitAround = null; }
        if (!AIFarm.CropsInView(server, AIBody.Pos(server, player)).TryGetValue(t, out var c)) return;
        _hitCrop = c.e; _hitHp = Hp(server, c.e);
    }
    private AIFarmRange.Cell[] _hitAround;
    // farmfix R2 (review: a hit that took another crop left no warning): an unripe plant around the hit crop gone after the
    // swing stops the run with a warning and leaves the tile out, as a harmful tool press does
    private void SettleHit(World server, Entity player, int2 t)
    {
        if (_hitAround == null) return;
        var before = _hitAround; _hitAround = null;
        AIFarmRange.Cell[] after;
        try { after = AIFarm.ReadRange(server, player, t - 1, 3, false); } catch { return; }
        var r = AIFarmRange.Diff(before, after);
        var tiles = AIFarmRange.Tiles(t - 1, 3);
        if (AIFarmRange.HitHarm(r, tiles, t).Count == 0) return;   // farmflow C2 (N3): the target's own crop gone is its harvest
        _badStop = "쳐서 거두기가 이웃을 상하게 함(덜 자란 작물 사라짐) — 멈춤";
        Facts.Add($"쳐서 거두기 ({t.x},{t.y}) 둘레 3x3: {AIFarmRange.Text(r, tiles)}");
        AIPlayerSpikeMod.Log($"FARM WARNING: hit #{_presses} at ({t.x},{t.y}) (hit harvest): {AIFarmRange.Text(r, tiles)} — run stopped");
        AIFarm.NoteFarmFail(_act, t, WayReason.FarmHarm, "쳐서 거두기가 덜 자란 작물 사라짐 — 멈춘 칸");
    }
    private bool HitChanged(World server, Entity player, int2 t)
    {
        if (!Attacking || _hitCrop == Entity.Null) return false;
        if (!AIFarm.CropsInView(server, AIBody.Pos(server, player)).TryGetValue(t, out var c) || c.e != _hitCrop) return true;
        return _hitHp >= 0 && Hp(server, c.e) < _hitHp;
    }
    private static int Hp(World w, Entity e) => w.EntityManager.HasComponent<HealthCD>(e) ? w.EntityManager.GetComponentData<HealthCD>(e).health : -1;

    // farmrange 1-2 (2026-11-14, farmrange-design.md 1-2단계; replaces farmhoe's 3x3 window): a press of a farm tool works
    // on its whole area R (k x k from the formula's start for the aimed tile, Core AIFarmRange.Start; farmrange 5 H1). At
    // the press: the held tool's size (AIFarm.ReadToolRange: prefab max, resizable, the player's size buffer), the game's
    // start (PlacementCD.bestPositionToPlaceAt, last tick's: compared only, DIFFERS), R read cell by cell, the action predicted
    // (logged only: stage 1 does not hold a press back). At the press's result (the target done, or the wait over before
    // the next press): R read again, Core AIFarmRange.Diff. When the press did its work (dug or harvested for the hoe,
    // watered for a can, planted for a seeder; the game does the whole area in one call) every change of that kind in R is
    // this run's: kept for the per-tile check (_run), dug tiles noted as plots, harvests noted (any owner: user 2026-11-14,
    // the hoe's harvest counts), and counted as work once (_counted) when the change is the run's act and inside the
    // selection's area (N1). A harm in R (a floor tile dug up, dug ground flattened, an unripe plant gone, something
    // removed by water) stops the run with a warning. When the range is not read, the old window stands: the 3x3 around
    // the target, taken only when the target itself changed. One line per press, at most PressLogs per run.
    private bool RangeAct => !Attacking && (_act == "hoe" || _act == "harvest" || _act == "water" || _act == "fill" || _act == "plant" && Seeding);
    private AIFarmRange.Cell[] _rangeBefore;
    private int2 _rangeStart, _rangeTarget;
    private int _rangeK;
    private bool _rangeExact, _rangeRemovable;
    private float _rangeAt;
    private string _rangeNote = "", _rangePredict = "";
    private string _badStop;
    private int _pressLogs;
    private const int PressLogs = 24;
    private readonly AIFarm.RunSets _run = new AIFarm.RunSets();
    private readonly HashSet<int2> _counted = new HashSet<int2>();
    private void BeginRange(World server, Entity player, int2 t, float now)
    {
        _rangeBefore = null;
        try
        {
            AIFarm.ToolRange r = default;
            if (_slot >= 0 && AIInventory.Read(server, player, _slot, out var held) && held.objectID != ObjectID.None) r = AIFarm.ReadToolRange(server, player, held);
            int2 formula = r.Read && r.K >= 1 ? AIFarmRange.Start((float2)t, r.K) : t;
            if (r.Read && r.K >= 1)
            {
                // review H1: R is the formula's start for this press's aim (the tile); the game's PlacementCD is last
                // tick's and is only compared (DIFFERS) — if the formula proves wrong in play, decide again
                _rangeK = r.K; _rangeExact = true;
                _rangeStart = formula;
                _rangeNote = $"{r} | start formula ({formula.x},{formula.y}) game {(r.GameStartRead ? $"({r.GameStart.x},{r.GameStart.y}) can {(r.GameCanPlace ? 1 : 0)}" : "?")}{(r.GameStartRead && !r.GameStart.Equals(formula) ? " DIFFERS" : "")}"
                    + (AIFarmRange.Inside(_rangeStart, _rangeK, t) ? "" : " TARGET OUTSIDE");
            }
            else
            {
                _rangeK = 3; _rangeExact = false; _rangeStart = t - 1;   // the old window
                _rangeNote = $"{r} | old 3x3 window";
            }
            _rangeTarget = t; _rangeAt = now;
            _rangeRemovable = _act == "water" || _act == "fill";
            // farmflow C4: the size's plan on the press line; the recheck's read of this frame is the area before
            if (_sizer != null && _sizer.HasPlan && _rangeExact) _rangeNote += $" | {_sizer.Current.Note}";
            bool pre = _preRead != null && _preReadAt == now && _preS.Equals(_rangeStart) && _preK == _rangeK;
            _rangeBefore = pre ? _preRead : AIFarm.ReadRange(server, player, _rangeStart, _rangeK, _rangeRemovable);
            if (_act == "hoe" || _act == "harvest") _rangePredict = AIFarmRange.PredictHoe(_rangeBefore).ToString();
            else if (_act == "water" || _act == "fill") _rangePredict = AIFarmRange.PredictCan(_rangeBefore, AIFarm.WaterCan(server, player, out _, out int wl, out _, out _) && wl > 0).ToString();
            else _rangePredict = $"Seed {AIFarmRange.PredictSeed(_rangeBefore)}";
        }
        catch (Exception e) { _rangeBefore = null; if (!_rangeErr) { _rangeErr = true; AIPlayerSpikeMod.LogError($"SKILL {Name}: range read at the press failed (logged once per run)", e); } }
    }
    private bool _rangeErr;   // review L4: a range read failure is logged once per run
    // returns whether anything in the press's area changed (farmfix A P1)
    private bool SettleRange(World server, Entity player, float now, bool targetDone)
    {
        if (_rangeBefore == null) return false;
        var before = _rangeBefore; _rangeBefore = null;
        AIFarmRange.Cell[] after;
        try { after = AIFarm.ReadRange(server, player, _rangeStart, _rangeK, _rangeRemovable); }
        catch (Exception e) { if (!_rangeErr) { _rangeErr = true; AIPlayerSpikeMod.LogError($"SKILL {Name}: range read at the result failed (logged once per run)", e); } return false; }
        var tiles = AIFarmRange.Tiles(_rangeStart, _rangeK);
        var r = AIFarmRange.Diff(before, after);
        int ti = tiles.IndexOf(_rangeTarget);
        bool work = _rangeExact ? AIFarmRange.DidWork(r, _act, Seeding)
            : ti >= 0 && (r.Dug.Contains(ti) || r.Harvested.Contains(ti) || r.Watered.Contains(ti) || r.Planted.Contains(ti));
        // review L2: only the changes of this press's kind (a hoe press harvests or digs; a can waters; a seeder plants)
        var take = work ? AIFarmRange.Taken(r, _act, Seeding) : new AIFarmRange.Result();
        int noted = 0, counted = 0, harvested = 0;
        foreach (int i in take.Dug)
        {
            var n = tiles[i]; if (n.Equals(_rangeTarget)) continue;
            _run.Dug.Add(n);
            if (!AIFarm.IsPlot(n)) { AIFarm.NotePlot(n); noted++; }
            if (_act == "hoe" && AIFarm.InSelectionArea(_selection, n) && _counted.Add(n)) { _done++; counted++; ActOk(n); }
        }
        foreach (int i in take.Harvested)
        {
            var n = tiles[i]; if (n.Equals(_rangeTarget) && _act == "harvest") continue;   // the target's harvest is noted by Note
            _run.Harvested.Add(n); AIFarm.NoteHarvest(1); harvested++;   // the hoe's harvest counts, any owner (user 2026-11-14)
            if (_act == "harvest" && AIFarm.InSelectionArea(_selection, n) && _counted.Add(n)) { _done++; counted++; ActOk(n); }
        }
        foreach (int i in take.Watered)
        {
            var n = tiles[i]; if (n.Equals(_rangeTarget)) continue;
            _run.Watered.Add(n);
            if (_act == "water" && AIFarm.InSelectionArea(_selection, n) && _counted.Add(n)) { _done++; counted++; ActOk(n); }
        }
        foreach (int i in take.Planted)
        {
            var n = tiles[i]; if (n.Equals(_rangeTarget)) continue;
            _run.Planted.Add(n);
            if (Seeding && AIFarm.InSelectionArea(_selection, n) && !WrongSeed(server, player, n) && _counted.Add(n)) { _done++; counted++; ActOk(n); }
        }
        if (r.Bad && _rangeExact)   // in the old 3x3 window a change may be no press's (logged on the press line only)
        {
            // review L5: the same reason for the same kind of harm (no tiles: the repeat check compares reasons); the tiles go to the facts
            _badStop = $"범위 누름이 밭·바닥을 상하게 함({r.BadKinds()}) — 멈춤";
            Facts.Add($"상한 범위 R ({_rangeStart.x},{_rangeStart.y}) {_rangeK}x{_rangeK}: {AIFarmRange.Text(r, tiles)}");
            AIPlayerSpikeMod.Log($"FARM WARNING: press #{_presses} at ({_rangeTarget.x},{_rangeTarget.y}) R ({_rangeStart.x},{_rangeStart.y}) k{_rangeK} predicted {_rangePredict}: {AIFarmRange.Text(r, tiles)} — run stopped");
            // farmfix B (base14e2 live run L8: the same tile chosen again at once, its press flattened the field)
            AIFarm.NoteFarmFail(_act, _rangeTarget, WayReason.FarmHarm, $"범위 누름이 {r.BadKinds()} — 멈춘 칸");
        }
        if (r.Warn && _rangeExact)   // HEAD (review L3·L7): warn only, watched in play
            AIPlayerSpikeMod.Log($"FARM WARNING: press #{_presses} at ({_rangeTarget.x},{_rangeTarget.y}) R ({_rangeStart.x},{_rangeStart.y}) k{_rangeK}: "
                + $"{(r.WaterRemoved.Count > 0 ? "removed by water [" + string.Join(" ", r.WaterRemovedIds.ConvertAll(id => ((ObjectID)id).ToString())) + "] " : "")}{(r.SlimeGone.Count > 0 ? $"ground slime gone {r.SlimeGone.Count} " : "")}— not stopped");
        if (_pressLogs < PressLogs)
            AIPlayerSpikeMod.Log($"FARM PRESS #{_presses} {_act} at ({_rangeTarget.x},{_rangeTarget.y}) [{_i + 1}/{_tiles.Count}] after {now - _rangeAt:F2}s: {_rangeNote} | R ({_rangeStart.x},{_rangeStart.y}) k{_rangeK} | predicted {_rangePredict} | "
                + $"result {AIFarmRange.Text(r, tiles)} | target {(targetDone ? "done" : "not done")}, {(work ? $"taken: noted plots {noted}, harvests {harvested}, counted {counted}" : r.Any ? "not taken (the press did not do its work)" : "no change")}");
        else if (_pressLogs == PressLogs) AIPlayerSpikeMod.Log($"SKILL {Name}: further press lines of this run left out ({PressLogs} written)");
        _pressLogs++;
        return r.Any;
    }

    // Same hotbar preparation as AICraft, bound to the observed source instead of another item of the same id.
    private int SelectedHotbar(World w, Entity p, out string swap)
    {
        swap = "";
        if (_boundSlot >= 0 && _boundSlot < 10) return _boundSlot;
        var buffer = w.EntityManager.GetBuffer<ContainedObjectsBuffer>(p);
        int hot = -1;
        for (int i = 0; i < 10 && i < buffer.Length; i++) if (buffer[i].objectID == ObjectID.None) { hot = i; break; }
        if (hot < 0) for (int i = math.min(9, buffer.Length - 1); i >= 0; i--)
        {
            var info = PugDatabase.GetObjectInfo(buffer[i].objectID, buffer[i].variation);
            if (info == null || info.objectType != ObjectType.MiningPick && info.objectType != ObjectType.MeleeWeapon) { hot = i; break; }
        }
        if (hot < 0) return -1;
        var held = buffer[hot]; AIQuickStack.SwapSlots(w.EntityManager, p, buffer, hot, _boundSlot);
        AIMaintenance.NoteSwap(hot, held, _boundSlot, buffer[hot]);
        for (int i = 0; i < _sourceSlots.Count; i++)
            if (i != _sourceIndex && _sourceSlots[i] == hot) _sourceSlots[i] = _boundSlot;
        if (_sourceIndex < _sourceSlots.Count) _sourceSlots[_sourceIndex] = hot;
        swap = $"선택한 종자/도구 슬롯 {_boundSlot} → 손 슬롯 {hot}"; _boundSlot = hot;
        return hot;
    }
    // A hit harvest swings the primary use at the crop (BreakSkill-style aim); every other farm act uses the held tool /
    // seed on the aimed tile with the secondary use (farmflow C2: AIFarmFlow.Out's Aim).

    private string Summary(World server, Entity player, string why = "", string whyShape = null)
    {
        string w = "";
        if (AIFarm.WaterCan(server, player, out var cid, out int water, out int mx, out _)) w = $", 물뿌리개 {water}/{mx}";
        Received(server, player);
        int req = _selection?.Requested ?? _tiles.Count;
        _stopWhy = why ?? "";
        _stopWhyShape = whyShape ?? _stopWhy;
        var parts = new List<string>();
        if (_stopWhy != "") parts.Add(_stopWhy);
        if (_fails.Count > 0) parts.Add(_fails.Text());
        parts.Add($"가방 {AIBody.InventoryDiff(_invBefore ?? new Dictionary<ObjectID, int>(), AIBody.InventoryCounts(server, player))}{w}");
        _detail = string.Join(" · ", parts);
        string doneWord = _act == "hoe" ? "일군 칸" : _act == "plant" ? "심은 칸" : _act == "water" ? "물 준 칸" : _act == "fill" ? "물을 뜬 칸" : _act == "harvest" ? "거둔 칸" : "일한 칸";
        return $"이번 실행: 고를 때 남은 요청 {req}칸 중 {_tiles.Count}칸을 골라 시도, {doneWord} {_done}, 가방에 받은 것 {ConfirmedReceived}개 · {_detail}";
    }
    // IFailureFacts: the run's failure as structure (before a summary — a failed start — the reason text as it is)
    public string FailShape => _detail == null ? ResolveFailure().Shape : (Name + " " + _stopWhyShape) + "|" + _fails.Shape;
    public IReadOnlyList<string> FailTargets => _detail == null ? null : _fails.Tiles;
    public string FailDetail => _detail ?? Reason;
    public string FailSummary => _detail != null && _fails.Count > 0 ? _fails.Summary() : AIFailureText.CleanReason(_stopWhy != "" ? _stopWhy : Reason);
    public bool PartlyFailed => _detail != null && _fails.Count > 0;

    public override string Progress(World server, Entity player) => $"{_i}/{_tiles.Count}칸{(_navOn ? ", 다음 칸으로 가는 중" : "")}";
    public override void Cleanup(World server) { AIFarm.UnregisterActiveSkill(this); _walk.Stop(); }
}
