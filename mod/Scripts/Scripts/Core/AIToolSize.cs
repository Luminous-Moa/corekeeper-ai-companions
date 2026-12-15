// AIToolSize — a farm tool's size and the rotate press that changes it. Unity-free (Unity.Mathematics only), checked
// offline (Tools/core-tests FarmRotateTests FF9-FF11, FF35-FF38 on FakeFarmGame and InputSenderModel).
// farmflow C3 (2026-11-15, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-design-34.md 2절·7절 C3; farmflow-c3-impl.md):
// - The game: a Rotate_Pressed of a HoeSlot / WaterCanSlot / SeederSlot turns that slot type's size buffer
//   (EquipmentSlot.ChangeSize 161-168: var = (min(var, x-1) + 1) % x when the prefab's x > 1; 254 = not set yet turns to
//   0, a 1x1); the size of the area is min(var, x-1) + 1 (GetTileSizeFromVariation 176-178). The turn is skipped while the
//   tool is on cooldown (N1, EquipmentUpdateSystem 151-152) or the state takes no interaction (N2, 143-146); the hand of
//   the same tick is the one that turns (N3, SelectedEquipmentChangeSystem runs before).
// - The body sends the bit on one server tick (AIRotateGate, the same rules as the interact press: PressQueue), only on a
//   frame whose reads say the game turns the asked tool (CanRotate), and keeps any use press off while one is out.
// - The asker (Turner) checks the result by the buffer: Applied (one step), Pending (the server has not passed the tick the
//   bit went on), Lost (it has, the buffer is the same: sent again — a turn that came late cannot make two), Odd (anything
//   else: read again and go on from what is there).
using Unity.Mathematics;

public static class AIToolSize
{
    public const int Unset = 254;
    public const float CooldownGuard = 0.45f;   // N1: the hoe's cooldown 0.4 s (can and seeder 0.35) and a frame or two
    public const float PendingMax = 0.5f;       // a sent turn not seen by then is taken as lost (the tick numbers may differ)
    public const int LostMax = 3, OddMax = 2;

    // the tool's size (EquipmentSlot.GetTileSizeFromVariation: min(var, max-1) + 1 when resizable, else the prefab's)
    // (farmrange 1's AIFarmRange.Size, moved here)
    public static int Size(int max, bool resizable, int variation)
    {
        if (max < 1) return 1;
        if (!resizable || max == 1) return max;
        if (variation < 0 || variation >= Unset) return max;   // 254: not set yet (set when the tool is first held)
        return math.min(variation, max - 1) + 1;
    }

    // Confirms active tool size from read metadata; refuses promotion to an exact range when
    // resizable metadata or the equipment size buffer was not read for a multi-tile tool.
    public static bool ResolveRange(int max, bool prefabRead, bool resizable, bool bufferRead, int variation, out int k)
    {
        if (max < 1) { k = -1; return false; }
        if (max == 1) { k = 1; return true; }
        if (!prefabRead) { k = -1; return false; }
        if (!resizable) { k = max; return true; }
        if (!bufferRead || variation < 0) { k = -1; return false; }
        k = Size(max, true, variation);
        return k >= 1;
    }
    // the buffer after one turn (ChangeSize; nothing turns when max <= 1)
    public static int Next(int variation, int max) => max <= 1 ? variation : (math.min(math.max(variation, 0), max - 1) + 1) % max;
    // turns from the buffer to size k (each turn +1, wrapping): (k-1 - cur) mod max, cur = min(var, max-1) (254 = max-1)
    public static int RotationsTo(int variation, int k, int max)
    {
        if (max <= 1 || k < 1 || k > max) return 0;
        int cur = math.min(math.max(variation, 0), max - 1);
        return ((k - 1 - cur) % max + max) % max;
    }

    public enum Turn { Applied, Pending, Lost, Odd }
    // the result of a turn sent on sentTick, read at the server's tick now. Pending until the server is strictly past the
    // tick (whether its tick means the one being run or the last one run, the bit's tick has been run then); only then the
    // buffer is its answer (core-tests FF38 / FF10 before this order: a buffer changed by an earlier turn, or by the first
    // size the game gives a tool when it is first held, read as this turn's answer made a second turn)
    public static Turn Check(int varBefore, int varNow, uint sentTick, uint serverTickNow, int max)
    {
        if ((int)(serverTickNow - sentTick) <= 0) return Turn.Pending;
        return Judge(varBefore, varNow, max);
    }
    // the buffer after the turn's tick: one step on (Applied), the same (Lost), anything else (Odd)
    public static Turn Judge(int varBefore, int varNow, int max) =>
        max > 1 && varNow == Next(varBefore, max) ? Turn.Applied : varNow == varBefore ? Turn.Lost : Turn.Odd;

    // the body's gate on one frame (design 2.2): the server holds the asked tool in the slot this input carries, its slot
    // type turns a size, the state takes a tool use, and the input does not change the hand this frame (the server's hand
    // would be the last tick's). null = may go out; else why not. The cooldown is the asker's (CooldownGuard; Lost).
    public static string CanRotate(int heldId, int heldSlot, int inputSlot, int askSlot, int tool, bool sizedSlot, bool stateOk)
    {
        if (askSlot >= 0 && askSlot != inputSlot) return $"the hand changes this frame (slot {inputSlot} -> {askSlot})";
        if (heldSlot != inputSlot) return $"the server holds slot {heldSlot}, the input slot {inputSlot}";
        if (heldId != tool) return $"the server holds {heldId}, not the tool {tool}";
        if (!sizedSlot) return "the held slot type turns no size";
        if (!stateOk) return "the player state takes no tool use";
        return null;
    }

    // the asker of one size: turns the tool to Target by rotate presses, one at a time, each checked by the buffer
    public sealed class Turner
    {
        public struct Obs
        {
            public float now;
            public bool read;            // the tool and its buffer read (the hand still holds it)
            public int var;              // the slot type's size buffer
            public bool resizable;
            public bool tickRead; public uint serverTick;   // the server's NetworkTime.ServerTick
            public int nextId;           // the id a new turn gets (the body's)
            public bool sent; public uint sentTick;          // the body sent the asked id, on that tick
            public string dropped;       // the body dropped the asked id unsent ("" / null = not)
            public float lastPressAt;    // the asker's last use press (-1 = none known: the test command)
        }
        public enum Kind { Wait, Ask, Reached, Failed }
        // Drop: the turn asked is not sent yet and no longer wanted (the size is there already): the asker drops it at the
        // body (AIBody.DropRotate), else it would go out later
        public struct Step { public Kind Kind; public int Id; public string Log; public string Why; public bool Drop; }

        public readonly int Target, Max;
        public int Asked, Applied, Lost, Odd;
        int _phase;   // 0 idle, 1 asked (the body has not sent it), 2 sent (checking)
        int _id, _varBefore; uint _sentTick; float _sentSeen = -1f, _waitUntil = -1f;
        public Turner(int target, int max) { Target = target; Max = max; }
        public int Cap => (Max - 1) + LostMax + OddMax;

        public Step Next(Obs o)
        {
            if (!o.read) return Fail("도구 크기를 읽지 못함(손의 도구가 바뀌었거나 없음)");
            if (Max <= 1 || !o.resizable) return Size(Max, o.resizable, o.var) == Target ? new Step { Kind = Kind.Reached } : Fail("크기를 바꿀 수 없는 도구");
            if (Target < 1 || Target > Max) return Fail($"크기 {Target}는 이 도구에 없음(1~{Max})");
            int k = Size(Max, true, o.var);
            if (_phase == 1)
            {
                if (!string.IsNullOrEmpty(o.dropped)) { _phase = 0; return Fail($"rotate #{_id} dropped unsent by the body: {o.dropped}", $"FARM TOOL: size not reached {k} → {Target}: rotate #{_id} dropped unsent by the body ({o.dropped})"); }
                if (!o.sent)
                {
                    // the buffer right before the bit goes out (the body sends it after this read, on this frame or a later
                    // one): the first size the game gives a tool held the first time comes in while the gate waits for the hand
                    _varBefore = o.var;
                    if (k == Target) { _phase = 0; return new Step { Kind = Kind.Reached, Drop = true, Log = $"FARM TOOL: size {k} already (var {o.var}) — rotate #{_id} not sent, dropped" }; }
                    return new Step { Kind = Kind.Ask, Id = _id };
                }
                _sentTick = o.sentTick; _sentSeen = o.now; _phase = 2;
            }
            if (_phase == 2)
            {
                uint now = o.tickRead ? o.serverTick : _sentTick;   // no tick read: only the time limit below
                var c = Check(_varBefore, o.var, _sentTick, now, Max);
                if (c == Turn.Pending && o.now - _sentSeen > PendingMax) c = Judge(_varBefore, o.var, Max);   // not past its tick in 0.5 s: the buffer decides
                int was = Size(Max, true, _varBefore);
                switch (c)
                {
                    case Turn.Pending: return new Step { Kind = Kind.Wait };
                    case Turn.Applied:
                        Applied++; _phase = 0;
                        string line = $"FARM TOOL: size {was} → {k} after {(int)(now - _sentTick)} ticks (rotate #{_id} on server tick {_sentTick}, var {_varBefore} -> {o.var})";
                        if (k == Target) return new Step { Kind = Kind.Reached, Log = line };
                        return new Step { Kind = Kind.Wait, Log = line };
                    case Turn.Lost:
                        Lost++; _phase = 0; _waitUntil = o.now + CooldownGuard;   // most likely the cooldown (N1): the next after the longest one
                        string lost = $"FARM TOOL: rotate #{_id} lost (server tick {now}, sent on {_sentTick}, var {o.var} unchanged: cooldown, state or a late input) — {(Lost > LostMax ? "given up" : "sent again")} (lost {Lost}/{LostMax})";
                        if (Lost > LostMax) return Fail($"회전이 {Lost}번 먹히지 않음", lost + $"; FARM TOOL: size not reached {k} → {Target}");
                        return new Step { Kind = Kind.Wait, Log = lost };
                    default:
                        Odd++; _phase = 0;
                        string odd = $"FARM TOOL: size odd after rotate #{_id}: var {_varBefore} -> {o.var} (one turn is {AIToolSize.Next(_varBefore, Max)}) — read again, size {k}";
                        if (Odd > OddMax) return Fail($"크기가 예상과 다르게 {Odd}번 바뀜", odd + $"; FARM TOOL: size not reached {k} → {Target}");
                        if (k == Target) return new Step { Kind = Kind.Reached, Log = odd };
                        return new Step { Kind = Kind.Wait, Log = odd };
                }
            }
            if (k == Target) return new Step { Kind = Kind.Reached };
            if (Asked >= Cap) return Fail($"회전 {Asked}번으로 크기 {Target}에 닿지 못함", $"FARM TOOL: size not reached {k} → {Target} after {Asked} rotate(s)");
            if (o.now < _waitUntil || o.lastPressAt >= 0f && o.now - o.lastPressAt < CooldownGuard) return new Step { Kind = Kind.Wait };
            _id = o.nextId; _varBefore = o.var; _phase = 1; Asked++;
            return new Step { Kind = Kind.Ask, Id = _id };
        }
        static Step Fail(string why, string log = null) => new Step { Kind = Kind.Failed, Why = why, Log = log };
    }
}

// the body's rotate press (AIBody's State; the input sender sets its bit): the interact press's rules (PressQueue: one
// server tick per id, a new id only when the last went out, dropped when its skill ends or after WaitMax unsent), its
// gate (CanRotate's answer, read on each frame it waits) and the tick it went out on (the asker's check)
public sealed class AIRotateGate
{
    public readonly PressQueue q = new PressQueue();
    public int tool;              // the ObjectID the asker turns
    public bool ok;               // this frame's gate (CanRotate)
    public string why = "";       // why not, for the drop's words
    public int sentId; public uint sentTick;
    public int lastDropId; public string lastDropWhy = "";
    public bool Flying => q.asked > q.done;
    public bool Sending => Flying && q.tick != 0;
    public int NextId => q.asked + 1;

    public void Ask(int id, int askTool, float now) { if (id > 0 && q.Ask(id, now)) { tool = askTool; ok = false; why = ""; } }
    public void Gate(string notOk) { ok = notOk == null; why = notOk ?? ""; }
    // the input sender, with the tick the input goes to: whether the bit is on it (first: it starts now)
    public bool Bit(uint t, out bool first)
    {
        bool b = q.Bit(t, ok, out first);
        if (first) { sentId = q.asked; sentTick = t; }
        return b;
    }
    public bool Sent(int id, out uint tick) { tick = sentTick; return id > 0 && id == sentId; }
    public string DroppedWhy(int id) => id != 0 && id == lastDropId ? lastDropWhy : "";
    // the body's input while a turn is out: no use press (a press on its tick would work with the new size: HoeSlot 29-35;
    // before it, with the old), and no hand change while its tick is being sent
    public void Shield(ref bool primary, ref bool secondary, ref int slot, int curSlot)
    {
        if (!Flying) return;
        primary = false; secondary = false;
        if (Sending && slot >= 0 && slot != curSlot) slot = -1;
    }
    // drops a turn not sent yet; the log line, or null when there was none (one being sent goes on)
    public string Drop(string why, float now)
    {
        if (!q.Waiting) return null;
        string waited = AIFmt.F(now - q.askedAt, 1);
        lastDropId = q.asked;
        lastDropWhy = $"회전 #{q.asked}을 보내지 못하고 버림({why}, {waited}초 기다림)";
        q.done = q.asked;
        return $"BODY: rotate press #{q.asked} dropped unsent: {why} (waited {waited}s)";
    }
    // the wait's limit (PressQueue.WaitMax)
    public string CheckWait(float now) => q.Waiting && now - q.askedAt > PressQueue.WaitMax ? Drop($"{AIFmt.F(PressQueue.WaitMax, 1)}초 동안 게임이 돌릴 상태가 아님: {why}", now) : null;
}
