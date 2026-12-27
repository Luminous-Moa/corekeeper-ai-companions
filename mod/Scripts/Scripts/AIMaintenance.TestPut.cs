// TEST ONLY /ai <member> salvput <slot> (분해대 되찾기 실기 꾸밈, 2026-11-26; with AIPlayers/testcmds.on only): the first half of a
// salvage run — the exact bag item put into an empty slot of the nearest SalvageAndRepairStation in view within reach (no walk), by
// the same normal MoveAmount as the salvage put (AIMaintenance.SalvagePut), and NO salvage request. The record it leaves is the
// one a salvage stopped after its put leaves: PutConfirmed, last request "put" — what the code's take back (AIBrain.SalvTake.cs)
// and the report's salvage line start from. No goal is set; the record's request has no life selection. The put is seen by the
// same observer (ObserveSalvagePut through ObservePending); a put not seen ends the record as before (SalvagePutFailed).
// Lines: "TEST-ONLY salvput …", the skill's end.
using Inventory;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIMaintenance
{
    // null and the started record's run, or why nothing was put
    internal static string TestOnlyPut(World world, Entity player, int slot, out long run, out string log)
        => TestOnlyPut(world, player, slot, out run, out log, out _);
    internal static string TestOnlyPut(World world, Entity player, int slot, out long run, out string log, out string whyShape)
    {
        run = 0; log = $"slot={slot}"; whyShape = null;
        var s = Sync(world, player); ObservePending(world, player, s);
        if (s.Salvage != null) { string m = $"이미 분해 기록이 있음 — {SalvageText(s.Salvage)}"; whyShape = "이미 분해 기록이 있음 — 분해 기록"; return m; }
        if (s.Repair != null || s.Pending != null && s.Pending.Posted && QueueReady(world, player, s.Pending, false) != null) { whyShape = "다른 자기 정비 요청의 처리가 남아 있음"; return whyShape; }
        if (!AIInventory.Read(world, player, slot, out var item) || item.objectID == ObjectID.None) { whyShape = "#번 칸에 물품 없음"; return $"{slot}번 칸에 물품 없음"; }
        if (AIInventory.Info(item)?.isStackable != false) { whyShape = $"#번 칸 {item.objectID}: 쌓이는 물품(분해대 넣기 확인은 쌓이지 않는 물건만)"; return $"{slot}번 칸 {AIInventory.Text(item)}: 쌓이는 물품(분해대 넣기 확인은 쌓이지 않는 물건만)"; }
        whyShape = AIMaintenanceRules.SalvagePlace(AIInventory.IsCarried(world, player, slot), AIInventory.Can(world, player, slot, SlotAct.Wear), false, false); if (whyShape != null) return whyShape;
        if (!AIInventory.CanRemove(world, player, slot)) { whyShape = "#번 칸 꺼내기 제한"; return $"{slot}번 칸 꺼내기 제한"; }
        float3 me = AIBody.Pos(world, player);
        Entity station = Entity.Null; int2 tile = default; float best = float.MaxValue;
        foreach (var st in Stations(world, player, "salvage"))   // in view (Station)
        {
            float d = math.distance(me.xz, (float2)st.tile);
            if (d < best) { best = d; station = st.entity; tile = st.tile; }
        }
        if (station == Entity.Null) { whyShape = "보이는 분해대(SalvageAndRepairStation) 없음"; return whyShape; }
        if (best > AICraft.StationRange) { whyShape = $"가장 가까운 분해대 station:SalvageAndRepairStation@#,#가 #칸 — #칸 안에 서서 다시(이 명령은 걷지 않음)"; return $"가장 가까운 분해대 {Where(ObjectID.SalvageAndRepairStation, tile)}가 {best:F1}칸 — {AICraft.StationRange:F0}칸 안에 서서 다시(이 명령은 걷지 않음)"; }
        if (!SalvageInventory(world, station, out int start, out int size, out string why)) { whyShape = why; return why; }
        int input = AIMaintenanceRules.SalvageInputSlot(start, size, i => AIInventory.Read(world, station, i, out var x) && x.objectID == ObjectID.None);
        if (input < 0 || !AIInventory.Read(world, station, input, out var beforeInput)) { whyShape = "분해대 보관 칸에 빈칸 없음"; return whyShape; }
        why = AIInventory.SlotAllows(world, station, input, item); if (why != null) { whyShape = "분해대 칸: " + why; return whyShape; }
        why = AIInventory.Gate(world, player); if (why != null) { whyShape = why; return why; }
        string where = Where(ObjectID.SalvageAndRepairStation, tile);
        var request = new MaintenanceRequest { Mode = "salvage", World = world, Owner = AIAgent.Cur.Id, Player = player, SourceSlot = slot, SourceGear = false, BeforeItem = item, BeforeInput = beforeInput, Station = station, Tile = tile, Where = where, InputSlot = input };
        request.Key = $"maintain:salvtest:{player.Index}.{player.Version}:s{slot}:{Identity(item)}:{station.Index}.{station.Version}:i{input}";
        request.NormalizedKey = $"maintain:salvtest:#:s#:{IdentityShape(item)}:#:i#";
        var p = new Pending { Run = ++s.NextRun, Request = request, Current = item };
        request.PendingRun = p.Run;
        var move = new AIInventoryMove { mode = "salvage_put", key = request.Key + ":put", normalizedKey = request.NormalizedKey + ":put", label = "[시험용] 정확 물건 분해대 빈칸 투입1", fromEntity = player, toEntity = station, from = slot, to = input, count = 1, beforeFrom = item, beforeTo = beforeInput, chest = station, goal = null, maintenance = request };
        why = Barrier(world, player, s.Pending, move); if (why != null) { whyShape = why; return why; }
        var change = Create.MoveAmount(player, slot, station, input, start + size, 1, false);
        if (!AICraft.QueueInventoryChange(world, player, change, out var tick, out why)) { whyShape = why; return why; }
        s.Salvage = p;
        p.PutMove = move;
        p.RecordPost(tick, change, "put");
        SetSlotObservation(p, "[시험용 salvput] 분해대 투입 요청 게시(분해 요청은 보내지 않음); 처리/양쪽 이동 미확인");
        run = p.Run;
        log = $"slot={slot} item={item.objectID} where='{where}' input={input} run={p.Run}";
        return null;
    }
    // the put's state for the test skill: settled = seen (put) or the record ended (the observer's words in why)
    internal static bool TestOnlyPutSeen(World world, Entity player, long run, out bool put, out string text)
    {
        var s = Sync(world, player); ObservePending(world, player, s);
        var p = s.Salvage;
        if (p == null || p.Run != run) { put = false; text = s.LastResult; return true; }
        put = p.PutConfirmed; text = SalvageText(p);
        return put;
    }
    // Corrupts or clears the player's upgrade slot for a live put-confirmed pending without modifying s.Pending.
    public static string TestOnlyCorruptPending(World world, Entity player, out string log, string mode = "empty")
    {
        if (!AIBody.TestCommandsOn) { log = "result='test commands off'"; return "시험용 명령이 꺼져 있음"; }
        mode = string.IsNullOrEmpty(mode) ? "empty" : mode.Trim().ToLowerInvariant();
        if (mode != "empty" && mode != "dirty")
        {
            log = $"mode={mode} result='invalid mode'";
            return "사용법: /ai <멤버> maintlost [empty|dirty]";
        }
        var s = Sync(world, player);
        ObservePending(world, player, s);
        var p = s.Pending;
        if (p == null)
        {
            log = "result='no pending'";
            return "자기 pending 없음";
        }
        if (!p.PutConfirmed)
        {
            log = $"run={p.Run} result='put not confirmed'";
            return "투입 확인된 자기 pending 없음";
        }
        if (p.TakeConfirmed)
        {
            log = $"run={p.Run} result='already take confirmed'";
            return "이미 회수 확인된 pending에는 적용할 수 없음";
        }
        string qWait = QueueReady(world, player, p, false);
        if (qWait != null)
        {
            log = $"run={p.Run} result='queue pending'";
            return "처리 중인 정비 요청이 남아 있어 적용할 수 없음: " + qWait;
        }
        if (mode == "empty" && p.PostedKind == "take")
        {
            log = $"run={p.Run} mode=empty result='posted take'";
            return "take 게시 뒤 빈 칸은 정상 회수로 판정되므로 dirty 모드를 사용하세요(/ai <멤버> maintlost dirty)";
        }
        int slot = p.Request.InputSlot;
        int upg = AIInventory.UpgradeSlot(world, player);
        if (slot < 0 || slot != upg)
        {
            log = $"run={p.Run} slot={slot} upg={upg} result='upgrade slot mismatch'";
            return $"자기 업그레이드 칸 불일치(pending={slot}, 현재={upg})";
        }
        if (!AIInventory.Read(world, player, slot, out var cur) || !SameObject(cur, p.Current))
        {
            log = $"run={p.Run} slot={slot} result='original item not in upgrade slot'";
            return "업그레이드 칸에 원래 pending 장비가 없어 적용할 수 없음";
        }
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player))
        {
            log = $"run={p.Run} slot={slot} result='no inventory buffer'";
            return "플레이어 인벤토리 버퍼 없음";
        }
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        if (slot >= buf.Length)
        {
            log = $"run={p.Run} slot={slot} len={buf.Length} result='slot out of range'";
            return $"업그레이드 칸 {slot}이 버퍼 범위({buf.Length}) 밖";
        }
        var prev = buf[slot];
        if (mode == "empty")
        {
            buf[slot] = default(ContainedObjectsBuffer);
            log = $"run={p.Run} mode=empty slot={slot} was={prev.objectID} now=empty";
            return $"pending run{p.Run} 업그레이드 칸 {slot}을 {AIInventory.Text(prev)} → 빈 칸으로 비움(s.Pending 무변경)";
        }
        var cell = prev;
        cell.objectData = new ObjectDataCD { objectID = ObjectID.WallDirtBlock, amount = 1 };
        cell.auxDataIndex = 0;
        buf[slot] = cell;
        log = $"run={p.Run} mode=dirty slot={slot} was={prev.objectID} now={ObjectID.WallDirtBlock}x1";
        return $"pending run{p.Run} 업그레이드 칸 {slot}을 {AIInventory.Text(prev)} → WallDirtBlock 1개로 덮어씀(s.Pending 무변경)";
    }
}

// TEST ONLY: the skill of /ai <member> salvput <slot> — posts the put once (Start) and waits for it to be seen (at most 5 s; the
// record then stays with the observer, which ends it as a failed put if it is never seen)
public sealed class SalvagePutTestSkill : AISkill
{
    private readonly int _slot;
    private long _run;
    public SalvagePutTestSkill(int slot) { _slot = slot; Name = "[시험용] 분해대에 넣어 두기"; string rawKey = "salvput:" + slot; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "salvput:#")); }
    public override bool Start(World server, Entity player, float now)
    {
        string why = AIMaintenance.TestOnlyPut(server, player, _slot, out _run, out string log, out string whyShape);
        AIPlayerSpikeMod.Log($"TEST-ONLY salvput {log}{(why == null ? " posted" : " refused: " + why)}");
        if (why != null) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(why, whyShape ?? why)); AIPlayerSpikeMod.Reply("[시험용] salvput 못 함: " + why); return false; }
        return true;
    }
    public override BodyInput Tick(World server, Entity player, float now)
    {
        bool settled = AIMaintenance.TestOnlyPutSeen(server, player, _run, out bool put, out string text);
        if (settled)
        {
            AIPlayerSpikeMod.Reply("[시험용] salvput " + (put ? "넣어 둠(분해 요청 없음): " : "넣기 확인 못 함: ") + text);
            return Finish(put ? SkillStatus.Done : SkillStatus.Failed, text);
        }
        if (now - StartTime > 5f) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("넣기 처리 확인 5초 넘음(기록은 관측기가 정리) — " + text, "넣기 처리 확인 #초 넘음(기록은 관측기가 정리) — 분해 기록"));
        return BodyInput.Idle;
    }
}
