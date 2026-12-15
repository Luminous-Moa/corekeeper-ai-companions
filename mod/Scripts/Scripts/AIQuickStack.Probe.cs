using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

// Test-only probe (/ai <member> qsprobe ...) gated by AIPlayers/testcmds.on: a slot's lock toggled, dropped, swapped and the
// press, each read back in live play. (What a save writes of a round's locks is the product's own: AIQuickStack.ShouldMaskCarriedLocks.)
public static class AIQuickStackProbe
{
    public static void Command(World server, Entity player, string[] parts, float now)
    {
        string sub = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "info";
        if (sub == "info") { LogInfo(server, player); return; }
        if (sub == "lock" && parts.Length >= 4 && int.TryParse(parts[3], out int lockSlot) && lockSlot >= 0)
        {
            AIBody.StartSkill(server, player, new QsProbeSkill(QsProbeMode.Lock, lockSlot), now);
            return;
        }
        if (sub == "abort" && parts.Length >= 4 && int.TryParse(parts[3], out int abortSlot) && abortSlot >= 0)
        {
            AIBody.StartSkill(server, player, new QsProbeSkill(QsProbeMode.Abort, abortSlot), now);
            return;
        }
        if (sub == "qs")
        {
            AIBody.StartSkill(server, player, new QsProbeSkill(QsProbeMode.QuickStack, -1), now);
            return;
        }
        if (sub == "drop" && parts.Length >= 4 && int.TryParse(parts[3], out int dropSlot) && dropSlot >= 0)
        {
            AIBody.StartSkill(server, player, new QsProbeSkill(QsProbeMode.Drop, dropSlot), now);
            return;
        }
        if (sub == "swap" && parts.Length >= 5 && int.TryParse(parts[3], out int s1) && s1 >= 0 && int.TryParse(parts[4], out int s2) && s2 >= 0)
        {
            AIBody.StartSkill(server, player, new QsProbeSkill(QsProbeMode.Swap, s1, s2), now);
            return;
        }
        AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> qsprobe [info | lock <slot> | abort <slot> | drop <slot> | swap <s1> <s2> | qs]");
    }

    internal static string LockedList(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<LockedObjectsBuffer>(player)) return "no-buffer";
        var locked = em.GetBuffer<LockedObjectsBuffer>(player, true);
        var idx = new List<int>();
        for (int i = 0; i < locked.Length; i++) if (locked[i].Value) idx.Add(i);
        return string.Join(",", idx);
    }

    internal static bool ReadLocked(World server, Entity player, int slot, out bool val)
    {
        val = false;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<LockedObjectsBuffer>(player)) return false;
        var locked = em.GetBuffer<LockedObjectsBuffer>(player, true);
        if (slot < 0 || slot >= locked.Length) return false;
        val = locked[slot].Value;
        return true;
    }

    internal static bool Consumed(World server, Entity player, NetworkTick postedTick, InventoryChangeData change, out NetworkTick curTick, out NetworkTick appliedTick, out bool pending)
        => AIQuickStack.Consumed(server, player, postedTick, change, out curTick, out appliedTick, out pending);

    private static void LogInfo(World server, Entity player)
    {
        var em = server.EntityManager;
        bool hasLocked = em.HasBuffer<LockedObjectsBuffer>(player);
        int lockLen = hasLocked ? em.GetBuffer<LockedObjectsBuffer>(player, true).Length : -1;
        int contLen = em.HasBuffer<ContainedObjectsBuffer>(player) ? em.GetBuffer<ContainedObjectsBuffer>(player, true).Length : -1;
        int mainStart = AIInventory.MainStart(server, player);
        int mainEnd = AIInventory.MainEnd(server, player);
        var pouches = AIInventory.Pouches(server, player);
        var pText = new List<string>();
        int lastPouch = -1;
        foreach (var p in pouches) { pText.Add($"{p.provider}:{p.start}..{p.end - 1}"); lastPouch = p.end - 1; }
        var players = new List<string>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                bool auto = em.HasComponent<InventoryAutoTransferEnabledCD>(e);
                string tag = e == player ? "ai" : "other";
                players.Add($"{tag}({e.Index}:autoTransfer={auto})");
            }
        string line = $"QSPROBE-INFO hasLocked={hasLocked} lockLen={lockLen} contLen={contLen} main={mainStart}..{mainEnd - 1} pouches=[{string.Join(",", pText)}] lastPouch={lastPouch} locked=[{LockedList(server, player)}] players=[{string.Join(",", players)}]";
        AIPlayerSpikeMod.Log(line);
        AIPlayerSpikeMod.Reply("[시험용] " + line);
    }
}

internal enum QsProbeMode { Lock, Abort, QuickStack, Drop, Swap }

internal sealed class QsProbeSkill : AISkill
{
    private readonly QsProbeMode _mode;
    private readonly int _slot;
    private readonly int _slot2;
    private int _step;
    private bool _beforeLock;
    private ObjectID _beforeId;
    private int _beforeAmt;
    private NetworkTick _postedTick;
    private InventoryChangeData _change;
    private float _postedAt, _consumedAt;
    private readonly List<(int slot, ObjectID id, int amount, bool locked)> _snap = new List<(int, ObjectID, int, bool)>();

    public QsProbeSkill(QsProbeMode mode, int slot, int slot2 = -1) { _mode = mode; _slot = slot; _slot2 = slot2; Name = "[시험용] qsprobe"; }

    public override bool Start(World server, Entity player, float now)
    {
        if (_mode == QsProbeMode.QuickStack)
        {
            _snap.Clear();
            foreach (int s in AIInventory.CarriedSlots(server, player))
                if (AIInventory.Read(server, player, s, out var x) && x.objectID != ObjectID.None)
                {
                    AIQuickStackProbe.ReadLocked(server, player, s, out bool lk);
                    _snap.Add((s, x.objectID, x.amount, lk));
                }
            _change = Create.QuickStackToNearbyChests(player);
            if (!AICraft.QueueInventoryChange(server, player, _change, out _postedTick, out string why))
            {
                string err = $"QSPROBE-QS queue-failed: {why}";
                AIPlayerSpikeMod.Log(err); AIPlayerSpikeMod.Reply("[시험용] " + err);
                Status = SkillStatus.Failed; Reason = err; return false;
            }
            _postedAt = now; _step = 1;
            AIPlayerSpikeMod.Log($"QSPROBE-QS posted tick={_postedTick.TickIndexForValidTick} snapCount={_snap.Count}");
            return true;
        }

        if (_mode == QsProbeMode.Drop)
        {
            AIQuickStackProbe.ReadLocked(server, player, _slot, out _beforeLock);
            if (AIInventory.Read(server, player, _slot, out var cur)) { _beforeId = cur.objectID; _beforeAmt = cur.amount; }
            _change = Create.DropAllItemsAt(player, _slot, AIBody.Pos(server, player), player);
            if (!AICraft.QueueInventoryChange(server, player, _change, out _postedTick, out string whyD))
            {
                string err = $"QSPROBE-DROP slot={_slot} queue-failed: {whyD}";
                AIPlayerSpikeMod.Log(err); AIPlayerSpikeMod.Reply("[시험용] " + err);
                Status = SkillStatus.Failed; Reason = err; return false;
            }
            _postedAt = now; _step = 1;
            AIPlayerSpikeMod.Log($"QSPROBE-DROP posted slot={_slot} item={_beforeId}x{_beforeAmt} lock={_beforeLock} tick={_postedTick.TickIndexForValidTick}");
            return true;
        }

        if (_mode == QsProbeMode.Swap)
        {
            _change = Create.Swap(player, player, _slot, _slot2);
            if (!AICraft.QueueInventoryChange(server, player, _change, out _postedTick, out string whyS))
            {
                string err = $"QSPROBE-SWAP {_slot}<->{_slot2} queue-failed: {whyS}";
                AIPlayerSpikeMod.Log(err); AIPlayerSpikeMod.Reply("[시험용] " + err);
                Status = SkillStatus.Failed; Reason = err; return false;
            }
            _postedAt = now; _step = 1;
            AIPlayerSpikeMod.Log($"QSPROBE-SWAP posted {_slot}<->{_slot2} tick={_postedTick.TickIndexForValidTick}");
            return true;
        }

        if (!AIQuickStackProbe.ReadLocked(server, player, _slot, out _beforeLock))
        {
            string err = $"QSPROBE-{_mode} invalid slot={_slot}";
            AIPlayerSpikeMod.Log(err); AIPlayerSpikeMod.Reply("[시험용] " + err);
            Status = SkillStatus.Failed; Reason = err; return false;
        }
        _change = Create.ToggleLock(player, _slot);
        if (!AICraft.QueueInventoryChange(server, player, _change, out _postedTick, out string why2))
        {
            string err = $"QSPROBE-{_mode} slot={_slot} queue-failed: {why2}";
            AIPlayerSpikeMod.Log(err); AIPlayerSpikeMod.Reply("[시험용] " + err);
            Status = SkillStatus.Failed; Reason = err; return false;
        }
        _postedAt = now; _step = 1;
        AIPlayerSpikeMod.Log($"QSPROBE-{_mode} posted slot={_slot} before={_beforeLock} tick={_postedTick.TickIndexForValidTick}");
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_mode == QsProbeMode.QuickStack)
        {
            if (_step == 1)
            {
                if (AIQuickStackProbe.Consumed(server, player, _postedTick, _change, out var cur, out var app, out bool pend))
                { _consumedAt = now; _step = 2; AIPlayerSpikeMod.Log($"QSPROBE-QS consumed cur={cur.TickIndexForValidTick} app={app.TickIndexForValidTick}"); }
                else if (now - _postedAt > 3f)
                    return DoneFail($"QSPROBE-QS consume-timeout pend={pend}");
                return BodyInput.Idle;
            }
            if (now - _consumedAt < 2f) return BodyInput.Idle;
            var diffs = new List<string>();
            foreach (var r in _snap)
            {
                AIInventory.Read(server, player, r.slot, out var after);
                AIQuickStackProbe.ReadLocked(server, player, r.slot, out bool afterLock);
                int aAmt = after.objectID == r.id ? after.amount : 0;
                if (aAmt != r.amount || r.locked)
                    diffs.Add($"s{r.slot}:{r.id}(lk={r.locked}->{afterLock} amt={r.amount}->{aAmt})");
            }
            string msg = $"QSPROBE-QS done diffs=[{string.Join(" ", diffs)}] locked=[{AIQuickStackProbe.LockedList(server, player)}]";
            AIPlayerSpikeMod.Log(msg); AIPlayerSpikeMod.Reply("[시험용] " + msg);
            return Finish(SkillStatus.Done, msg);
        }

        if (_mode == QsProbeMode.Drop)
        {
            if (!AIQuickStackProbe.Consumed(server, player, _postedTick, _change, out var curD, out var appD, out bool pendD))
                return now - _postedAt > 3f ? DoneFail($"QSPROBE-DROP slot={_slot} consume-timeout pend={pendD}") : BodyInput.Idle;
            AIInventory.Read(server, player, _slot, out var afterD);
            AIQuickStackProbe.ReadLocked(server, player, _slot, out bool afterLockD);
            string msgD = $"QSPROBE-DROP slot={_slot} item={_beforeId}x{_beforeAmt}->{afterD.objectID}x{afterD.amount} lock={_beforeLock}->{afterLockD} applied={appD.TickIndexForValidTick} cur={curD.TickIndexForValidTick} locked=[{AIQuickStackProbe.LockedList(server, player)}]";
            AIPlayerSpikeMod.Log(msgD); AIPlayerSpikeMod.Reply("[시험용] " + msgD);
            return Finish(SkillStatus.Done, msgD);
        }

        if (_mode == QsProbeMode.Swap)
        {
            if (!AIQuickStackProbe.Consumed(server, player, _postedTick, _change, out var curS, out var appS, out bool pendS))
                return now - _postedAt > 3f ? DoneFail($"QSPROBE-SWAP {_slot}<->{_slot2} consume-timeout pend={pendS}") : BodyInput.Idle;
            AIInventory.Read(server, player, _slot, out var a1);
            AIInventory.Read(server, player, _slot2, out var a2);
            AIQuickStackProbe.ReadLocked(server, player, _slot, out bool l1);
            AIQuickStackProbe.ReadLocked(server, player, _slot2, out bool l2);
            string msgS = $"QSPROBE-SWAP done s{_slot}={a1.objectID}x{a1.amount}(lk={l1}) s{_slot2}={a2.objectID}x{a2.amount}(lk={l2}) applied={appS.TickIndexForValidTick}";
            AIPlayerSpikeMod.Log(msgS); AIPlayerSpikeMod.Reply("[시험용] " + msgS);
            return Finish(SkillStatus.Done, msgS);
        }

        if (_step == 1)
        {
            if (!AIQuickStackProbe.Consumed(server, player, _postedTick, _change, out var cur, out var app, out bool pend))
                return now - _postedAt > 3f ? DoneFail($"QSPROBE-{_mode} slot={_slot} consume-timeout pend={pend}") : BodyInput.Idle;
            AIQuickStackProbe.ReadLocked(server, player, _slot, out bool after1);
            if (_mode == QsProbeMode.Lock)
            {
                string msg = $"QSPROBE-LOCK slot={_slot} {_beforeLock}->{after1} posted={_postedTick.TickIndexForValidTick} applied={app.TickIndexForValidTick} cur={cur.TickIndexForValidTick}";
                AIPlayerSpikeMod.Log(msg); AIPlayerSpikeMod.Reply("[시험용] " + msg);
                return Finish(SkillStatus.Done, msg);
            }
            // Abort mode: immediately abort after first post, wait for consumption, then unlock if locked.
            if (!after1)
            {
                string msg = $"QSPROBE-ABORT slot={_slot} after1=False locked=[{AIQuickStackProbe.LockedList(server, player)}]";
                AIPlayerSpikeMod.Log(msg); AIPlayerSpikeMod.Reply("[시험용] " + msg);
                return Finish(SkillStatus.Done, msg);
            }
            _change = Create.ToggleLock(player, _slot);
            if (!AICraft.QueueInventoryChange(server, player, _change, out _postedTick, out string why))
                return DoneFail($"QSPROBE-ABORT unlock-queue-failed: {why}");
            _postedAt = now; _step = 2;
            AIPlayerSpikeMod.Log($"QSPROBE-ABORT after1=True unlocking slot={_slot} tick={_postedTick.TickIndexForValidTick}");
            return BodyInput.Idle;
        }

        if (!AIQuickStackProbe.Consumed(server, player, _postedTick, _change, out var cur2, out var app2, out bool pend2))
            return now - _postedAt > 3f ? DoneFail($"QSPROBE-ABORT unlock-timeout pend={pend2}") : BodyInput.Idle;
        AIQuickStackProbe.ReadLocked(server, player, _slot, out bool after2);
        string done = $"QSPROBE-ABORT done slot={_slot} after2={after2} applied={app2.TickIndexForValidTick} locked=[{AIQuickStackProbe.LockedList(server, player)}]";
        AIPlayerSpikeMod.Log(done); AIPlayerSpikeMod.Reply("[시험용] " + done);
        return Finish(SkillStatus.Done, done);
    }

    private BodyInput DoneFail(string msg)
    {
        AIPlayerSpikeMod.Log(msg); AIPlayerSpikeMod.Reply("[시험용] " + msg);
        return Finish(SkillStatus.Failed, msg);
    }
}
