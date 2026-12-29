// AIBasePlanData — 기지 설계 ①단계 B1 (설계 2026-11-15-기지설계-1단계 design.md 2.1 · 2.2 · 6A.6 · 6A.7, 9장 B1 줄): the world's base
// design as data, AIPlayers/<world>/base-plan.json v1. Unity-free: core-tests BASEPLAN. Nothing in the mod calls this yet (B8 wires
// the game-side state AIBasePlan; no behaviour changes in B1).
//   AIBasePlanSet     the file: {"v":1,"bases":[record…]} — one record per base (the main base first in ①)
//   BasePlanRecord    one base's design: the zones (craft · store · farm · path), the slots, the farm plan (crops with the grounds
//                     they grow on, patches), the widen signals (tries · stuck), the dig jobs (planned · doing · paused · done ·
//                     stopped), the grounds changed (pit · done), walls_seen, warnings
//   Read leniently (설계 2.2 '너그럽게 읽기', S4 8.2 rule): unknown fields are kept and written back (the ②~④ fields: gates, moves,
//   asks …), a field or a list element out of shape is dropped alone with a warning (never the whole file); a base with no
//   base {id, x, y} is dropped alone. Not JSON / no "v": the file is unreadable (kept as .bad by the store). A newer "v": the
//   store reads nothing and never writes over it (Future).
//   OpenDigs(baseId)  S4 6.7: the dig jobs of that base that are 'doing' (planned · paused · done · stopped give nothing)
//   DugRuns(baseId)   S4 FillExempt: the dug runs of all that base's dig jobs, any state, joined without overlap
//   AIBasePlanStore   read (the file, or a whole path.tmp a cut save left) / write (path.tmp then Replace), as AIBaseAreaStore
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class BasePlanZone
{
    public string Id = "", Kind = "", Note = "";
    public readonly List<(int x1, int y1, int x2, int y2)> Rects = new List<(int x1, int y1, int x2, int y2)>();
    // 기지 설계 B7 재검수 꼭 1 (review-b7-2.md): the tiles of the rects that were inside when the design was read (the read's S4
    // range ∪ its dig tiles ∪ the AI's dug tiles) — P4 compares only these. null: not known (a record written before; the brain
    // takes them from the range at its first ready look). Written only when known ("inside")
    public List<(int y, int x0, int x1)> Inside;
    public bool ContainsUsable(int x, int y) => Inside == null ? Contains(x, y) : Inside.Exists(r => r.y == y && x >= r.x0 && x <= r.x1);
    public Dictionary<string, object> Extra;
    public bool Contains(int x, int y) { foreach (var r in Rects) if (x >= r.x1 && x <= r.x2 && y >= r.y1 && y <= r.y2) return true; return false; }
}

public sealed class BasePlanSlot
{
    public const string Free = "free", Placed = "placed", Blocked = "blocked", Bad = "bad";
    public static readonly string[] States = { Free, Placed, Blocked, Bad };
    public string Id = "", Zone = "", Item = "", By = "code", State = Free, Seen = "", PlacedBy = "";
    public int X, Y, W = 1, H = 1;
    public long Unix;
    // ②단계 N1 (AIBasePlanMoveData): use · pair · origin · moved · for_move — written only when set
    public string Use = "", Pair = "", Origin = "", ForMove = "";
    public long Moved;
    public Dictionary<string, object> Extra;
    public bool Covers(int x, int y) => x >= X && y >= Y && x < X + W && y < Y + H;
    public bool CoversOrTouches(int x, int y) =>
        Covers(x, y) || Covers(x - 1, y) || Covers(x + 1, y) || Covers(x, y - 1) || Covers(x, y + 1);
}

// 기지 설계 3판 2.5 · 2.7 (rows): one row of the answer as kept — stations or chests set from (X0,Y0) to (X1,Y1) one a tile, each
// tile's front tile (Front: N y+1 · S y-1 · E x+1 · W x-1) left as an aisle. Kind: make · smelt · cook · station · chest. The row's
// tiles that were placed are the record's slots; the row itself is kept for the next judgement's '앞 설계' line and its aisles
// (BasePlanRecord.KeepsOpen: an AI's own wall does not cover them). Written only when there is one ("rows").
public sealed class BasePlanRow
{
    public string Zone = "", Kind = "";
    public int X0, Y0, X1, Y1;
    public char Front = 'S';
    public Dictionary<string, object> Extra;
    public static int Dx(char f) => f == 'E' ? 1 : f == 'W' ? -1 : 0;
    public static int Dy(char f) => f == 'N' ? 1 : f == 'S' ? -1 : 0;
    public List<(int x, int y)> Tiles()
    {
        var l = new List<(int x, int y)>();
        int len = Math.Max(Math.Abs(X1 - X0), Math.Abs(Y1 - Y0)) + 1, sx = Math.Sign(X1 - X0), sy = Math.Sign(Y1 - Y0);
        for (int i = 0; i < len; i++) l.Add((X0 + sx * i, Y0 + sy * i));
        return l;
    }
    public bool AisleAt(int x, int y)
    {
        int fx = Dx(Front), fy = Dy(Front);
        foreach (var t in Tiles()) if (t.x + fx == x && t.y + fy == y) return true;
        return false;
    }
}

public sealed class BasePlanCrop
{
    public string Seed = "", Why = "";
    public int Tiles;
    public readonly List<string> Ground = new List<string>();   // the ground items the seed grows on (the code adds them, 5.4)
    // B10 (5.2 바닥 붙이기): the tiles cut because no ground or block could hold them (0: none) and the blocks of its ground the
    // members had then (F6: more blocks now → judged again; -1: not cut). Written only when cut ("short", "blocks")
    public int Short, Blocks = -1;
    public string Need = "";   // cut for blocks: the blocks short and what they would give, the host's bag apart (the judgement's words; "need", written only when set)
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanPatch
{
    public string Seed = "";
    public readonly List<(int y, int x0, int x1)> Runs = new List<(int y, int x0, int x1)>();
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanFarmExpand
{
    public int NeedTiles;
    public readonly List<string> PreferGrounds = new List<string>();
    public string Why = "";
    public bool Asked;
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanFarmDeepReq
{
    public string Member = "";
    public long At;
    public string Why = "";
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanFarmDeep
{
    public long LastRunUnix;
    public long LastAttemptMaxAt;
    public readonly SortedDictionary<string, long> Applied = new SortedDictionary<string, long>(StringComparer.Ordinal);
    public readonly List<BasePlanFarmDeepReq> Pending = new List<BasePlanFarmDeepReq>();
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanFarmExpandBlock
{
    public bool Blocked;
    public string Why = "";
    public bool DigOff;
    public int Pick;
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanFarm
{
    public long Unix;
    public string By = "", InputHash = "", Why = "";
    public int PromptRev, Total;
    public readonly List<BasePlanCrop> Crops = new List<BasePlanCrop>();
    public readonly List<string> KeepSeeds = new List<string>();
    public readonly List<BasePlanPatch> Patches = new List<BasePlanPatch>();
    // B10 (4.2 F2, review-b0-b6 좋음 5): the seed kinds the judge saw — a kind the answer left out of crops and keep_seeds does
    // not call F2 again. Written only when there is one ("seen")
    public readonly List<string> Seen = new List<string>();
    // the answer's beds kept (seed and ground checked, the rects as given; a refit cuts them again) and the fix tiles in bed order the
    // ground fix digs and fills. Written only when there is one ("beds", "fixes")
    public readonly List<FarmBed> Beds = new List<FarmBed>();
    public readonly List<FarmBedFix> Fixes = new List<FarmBedFix>();
    public BasePlanFarmExpand Expand;
    public string ZoneCoordHash = "";
    public int ZoneTileCount;
    public string LastF10Hash = "";
    public readonly List<string> LastWarnings = new List<string>();
    public Dictionary<string, object> Extra;
    // review-b11 확인 5: a same point design moved the farm zones — the patches were dropped (the zone for every crop) and the ground
    // fit is made again at the next farm goal read (AIBasePlan.FarmPlanAt → AIBasePlanFlow.RefitFarm). Not written: after a restart the
    // patches stay dropped (the zone for every crop), still right
    public bool Refit;
}

public sealed class BasePlanSignal
{
    public string Key = "";
    public int N, Tries;
    public long Unix;
    public bool Stuck;
    // B7 (설계 4.3 '신호가 풀렸나 세기'): the widen judgement applied for it — Wait: its dig job (counted once that job is done or
    // stopped after trying); Judged: its try is not counted yet (the next count does it when the signal still stands). Written
    // only when set ("await", "judged")
    public string Wait = "";
    public bool Judged;
    // 재검수 꼭 4: the stuck notice of this key was said — not again until the host or a gear change releases it (a release by
    // the S4 Rev and stuck again: a log line only). Written only when set ("said")
    public bool Said;
    // 재검수 HEAD 결정 5: why it is stuck — dig_off (the widen answer could not dig: baseplan-dig.off) is released when digging is
    // on again; "" any other. Written only when set ("stuck_why")
    public const string DigOff = "dig_off";
    public string StuckWhy = "";
    // review-b8b 확인 2 (HEAD): the best pickaxe (BaseDigFacts.BestDamage's value) when it went stuck — a gear change releases it only
    // when the members' best is higher than this now; 0: not known (an older record, or no member then: the next gear look takes
    // the value it sees). Written only when set ("stuck_pick")
    public int Pick;
    // review-b9-fix 확인 A · C (HEAD): written by the B9 hook (NoteSlot: no free slot of the size) and not counted yet — recorded only
    // (no P3 before B13; a new design drops it). The S-slot count (Signals, B13) takes it over. Written only when set ("recorded")
    public bool Recorded;
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanSkip { public int X, Y; public string Why = ""; public Dictionary<string, object> Extra; }
/// <summary>기지 넓히기 R 꼭1: a tile whose put-back was cut off — its block (Item), the host told once (Said).</summary>
public sealed class BasePlanPutBack { public int X, Y; public string Item = ""; public bool Said; public Dictionary<string, object> Extra;
    // R 고침 2 꼭2: a dug tile not judged yet (the skill was cut in MineSkill's 3 s pickup wait) — the next turn judges the breach first
    public bool Check; }

public sealed class BasePlanDig
{
    // 설계 6A.6: planned (made, nobody dug yet) · doing (someone claimed or dug within 2 min) · paused (nobody for 2 min) ·
    // done (todo empty) · stopped (no dug for 30 min, the host stopped it, the base moved, a breach not closed)
    public const string Planned = "planned", Doing = "doing", Paused = "paused", Done = "done", Stopped = "stopped";
    public static readonly string[] States = { Planned, Doing, Paused, Done, Stopped };
    public string Id = "", For = "", State = Planned;
    public int Gen;
    public long Unix, LastDugUnix;
    public readonly List<(int y, int x0, int x1)> Todo = new List<(int y, int x0, int x1)>();
    public readonly List<(int y, int x0, int x1)> Dug = new List<(int y, int x0, int x1)>();
    public readonly List<BasePlanSkip> Skip = new List<BasePlanSkip>();
    public readonly Dictionary<string, int> ByMember = new Dictionary<string, int>(StringComparer.Ordinal);
    // B7 (사용자 결정 2026-11-15, digs 항목의 user_walls): the todo tiles whose answer item said user_walls false — a person's wall
    // there is kept right before a hit too (Recheck); empty (the field absent): every tile on, a person's wall dug
    public readonly List<(int y, int x0, int x1)> KeepUserWalls = new List<(int y, int x0, int x1)>();
    // B7 (설계 4.3 고침 3 N3): why a stopped job stopped — no_worker · host · moved · redesigned are no try of the widening (the signal's tries
    // stay); tools · skipped · breach are. "" for the other states; written only when set ("stop_why")
    public const string NoWorker = "no_worker", ByHost = "host", Moved = "moved", Redesigned = "redesigned", Tools = "tools", AllSkipped = "skipped", Breach = "breach";
    public string StopWhy = "";
    public bool Open => State == Planned || State == Doing || State == Paused;
    public bool Tried => State == Done || State == Stopped && (StopWhy == Tools || StopWhy == AllSkipped || StopWhy == Breach);
    // 기지 넓히기 R 꼭1 (review-1): a dug tile that opened to the outside whose put-back (the same block) was cut off (danger, a fight, a stop) —
    // still open, not dug: the next turn puts it back first, never takes it as 'open already'. Written only when there is one ("put_back")
    public readonly List<BasePlanPutBack> PutBack = new List<BasePlanPutBack>();
    // 기지 넓히기 1차 X1 (plan-6 3.1 '새 필드', AIBaseWidenData.cs): the steps after the dig — each written only when set (an old file reads
    // and writes back the same bytes). Phase: dig (absent) · seal · door · edge · store, while the job is open
    public string Phase = AIBaseWiden.PhDig;
    public long PhaseUnix; public bool PhaseSaid;                 // when the phase began; its 30 min notice said (seal)
    public bool Snap;                                              // area · base0 · rim0 made with the job (an old job: none — AIBaseWiden.AreaOf · Base0Of)
    public readonly List<(int y, int x0, int x1)> Area = new List<(int y, int x0, int x1)>(), Base0 = new List<(int y, int x0, int x1)>(), Rim0 = new List<(int y, int x0, int x1)>();
    public bool DoorsSnap;                                         // exits0 · parts0 seen (made with the job, or an old dig job's at its first read)
    public readonly List<WidenDoor> Exits0 = new List<WidenDoor>(), Parts0 = new List<WidenDoor>();
    public readonly List<(int y, int x0, int x1)> Opened = new List<(int y, int x0, int x1)>();
    public int SealShort;                                          // seal: blocks short (P4 waits); 0 none
    public bool HasBlockChest; public int BlockChestX, BlockChestY;
    public readonly List<WidenLostDoor> LostDoors = new List<WidenLostDoor>();
    public readonly List<WidenPartDoor> PartDoors = new List<WidenPartDoor>();
    public long DoorStart;
    public readonly List<(int x, int y)> DoorTried = new List<(int x, int y)>();
    public readonly List<WidenPull> Pulls = new List<WidenPull>();
    public readonly List<WidenLeftOpen> LeftOpen = new List<WidenLeftOpen>();
    public readonly List<WidenFail> Fails = new List<WidenFail>();
    public readonly List<(int y, int x0, int x1)> Reseal = new List<(int y, int x0, int x1)>();
    public bool Resealed;
    public long FailUnix;
    public bool DoorsJudged;                                       // X2 (HEAD 2026-11-19): lost_doors · part_doors judged at the seal's start (empty results too)
    public bool Broken;                                           // not written: a new field was out of shape (kept as read in Extra)
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanGround
{
    public const string Pit = "pit", Done = "done", Wall = "wall", Water = "water";   // pit · wall open (one a base); done · water closed
    public int X, Y;
    public string Was = "", To = "", Now = "", State = Pit, By = "";
    public long Unix;
    public Dictionary<string, object> Extra;
}

// S4 6.7 (기지범위 design-s4.md): what AIBaseArea.FillExempt reads — one 'doing' dig job's tiles
public sealed class OpenDig
{
    public string Id = "";
    public readonly List<(int y, int x0, int x1)> Todo = new List<(int y, int x0, int x1)>();
    public readonly List<(int y, int x0, int x1)> Dug = new List<(int y, int x0, int x1)>();
}

public sealed class BaseWallAccess
{
    static readonly (int x, int y)[] Sides = { (1, 0), (-1, 0), (0, 1), (0, -1) };
    readonly BasePlanRecord _layout;
    readonly Func<int, int, bool> _inside, _walk, _stand, _reserved;
    readonly Dictionary<(int x, int y), bool> _walked = new Dictionary<(int x, int y), bool>();
    (int x, int y)? _root;
    HashSet<(int x, int y)> _before;

    public BaseWallAccess(BasePlanRecord layout, Func<int, int, bool> inside, Func<int, int, bool> walk,
        Func<int, int, bool> stand, Func<int, int, bool> reserved)
    {
        _layout = layout;
        _inside = inside; _walk = walk; _stand = stand; _reserved = reserved;
    }

    public bool Blocks(int ax, int ay, int w = 1, int h = 1)
    {
        bool removesInside = false;
        var touched = new HashSet<BasePlanSlot>();
        for (int x = ax; x < ax + w; x++)
            for (int y = ay; y < ay + h; y++)
            {
                if (_reserved(x, y) || _layout != null && (x == _layout.BaseX && y == _layout.BaseY || _layout.KeepsOpen(x, y))) return true;
                if (_layout == null || !Walks(x, y)) continue;
                removesInside |= _inside(x, y);
                foreach (var s in _layout.Slots)
                    if (BasePlanRecord.UsableSlot(s) && s.CoversOrTouches(x, y)) touched.Add(s);
            }
        if (!removesInside && touched.Count == 0) return false;
        if (_before == null)
        {
            _root = Root();
            _before = Reach();
        }
        bool Cut(int x, int y) => ax <= x && x < ax + w && ay <= y && y < ay + h;
        if (removesInside && Splits(ax, ay, w, h, Cut)) return true;
        foreach (var slot in touched)
            if (!SlotStand(slot, _before, Cut)) return true;
        return false;
    }

    bool Walks(int x, int y)
    {
        if (!_walked.TryGetValue((x, y), out bool pass))
            _walked[(x, y)] = pass = _walk(x, y) && !_layout.Slots.Exists(s => BasePlanRecord.UsableSlot(s) && s.Covers(x, y));
        return pass;
    }

    (int, int)? Root()
    {
        // The base anchor may itself hold the Core, a bed, or another object.
        for (int r = 0; r <= 3; r++)
            for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++)
                {
                    if (Math.Abs(dx) + Math.Abs(dy) != r) continue;
                    int x = _layout.BaseX + dx, y = _layout.BaseY + dy;
                    if (_inside(x, y) && Walks(x, y)) return (x, y);
                }
        return null;
    }

    HashSet<(int x, int y)> Reach()
    {
        var seen = new HashSet<(int x, int y)>();
        if (!_root.HasValue) return seen;
        var q = new Queue<(int x, int y)>();
        seen.Add(_root.Value);
        q.Enqueue(_root.Value);
        while (q.Count > 0)
        {
            var t = q.Dequeue();
            foreach (var d in Sides)
            {
                int x = t.x + d.x, y = t.y + d.y;
                if (_inside(x, y) && Walks(x, y) && seen.Add((x, y))) q.Enqueue((x, y));
            }
        }
        return seen;
    }

    // If the old neighbours of the footprint can still reach one another, the old interior stays connected.
    bool Splits(int ax, int ay, int w, int h, Func<int, int, bool> cut)
    {
        var rim = new HashSet<(int x, int y)>();
        (int x, int y) start = default;
        for (int x = ax; x < ax + w; x++)
            for (int y = ay; y < ay + h; y++)
            {
                if (!_before.Contains((x, y))) continue;
                foreach (var d in Sides)
                {
                    var t = (x: x + d.x, y: y + d.y);
                    if (!cut(t.x, t.y) && _before.Contains(t) && rim.Add(t)) start = t;
                }
            }
        if (rim.Count <= 1) return false;
        var seen = new HashSet<(int x, int y)> { start };
        var q = new Queue<(int x, int y)>();
        rim.Remove(start);
        q.Enqueue(start);
        while (q.Count > 0)
        {
            var t = q.Dequeue();
            foreach (var d in Sides)
            {
                var next = (x: t.x + d.x, y: t.y + d.y);
                if (cut(next.x, next.y) || !_before.Contains(next) || !seen.Add(next)) continue;
                rim.Remove(next);
                if (rim.Count == 0) return false;
                q.Enqueue(next);
            }
        }
        return true;
    }

    bool SlotStand(BasePlanSlot slot, HashSet<(int x, int y)> reachable, Func<int, int, bool> cut)
    {
        bool Open(int x, int y) => !cut(x, y) && reachable.Contains((x, y)) && _stand(x, y);
        for (int x = slot.X; x < slot.X + slot.W; x++)
            if (Open(x, slot.Y - 1) || Open(x, slot.Y + slot.H)) return true;
        for (int y = slot.Y; y < slot.Y + slot.H; y++)
            if (Open(slot.X - 1, y) || Open(slot.X + slot.W, y)) return true;
        return false;
    }
}

public sealed class BasePlanRecord
{
    // 3판 4.7 G5: a row's front tiles (its aisles) too — an AI's own dirt wall does not cover them
    public bool KeepsOpen(int x, int y) =>
        Zones.Exists(z => (z.Kind == "path" || z.Kind == "farm") && z.ContainsUsable(x, y)) ||
        Slots.Exists(s => UsableSlot(s) && s.Covers(x, y)) || Rows.Exists(r => r.AisleAt(x, y));
    internal static bool UsableSlot(BasePlanSlot s) => s.State == BasePlanSlot.Free || s.State == BasePlanSlot.Placed;
    public string BaseId = "base";
    // AreaRev · AreaSource: the S4 range the design was read on (B7 검수 꼭 1: the read's, not the answer time's). AreaRev is S4's
    // Rev (AIBaseArea.Rev), a count of one game session from 0 — saved, it means nothing after a restart (꼭 2: the brain compares
    // it only for P4 by the shapes and takes the session's Rev; the stuck release is a Rev change seen in the session)
    public int BaseX, BaseY, Gen, PromptRev, AreaRev;
    public string Source = "", By = "", InputFile = "", MapHash = "", AreaSource = "";
    public long Unix;
    public readonly List<BasePlanZone> Zones = new List<BasePlanZone>();
    public readonly List<BasePlanSlot> Slots = new List<BasePlanSlot>();
    public readonly List<BasePlanRow> Rows = new List<BasePlanRow>();   // 3판 2.7: the answer's rows kept (written only when there is one)
    // 3판 2.2-8: the judgement whose answer made this design (this game session only, not written) — a turn 2 that replaces the
    // turn 1 of the same judgement keeps the members' holds (AIBasePlanPlace)
    public int JudgeId;
    public BasePlanFarm Farm;                                    // null: no farm plan yet
    public BasePlanFarmDeep FarmDeep;                            // null: no deep farm request state yet
    public BasePlanFarmExpandBlock FarmExpandBlock;              // null: farm expansion not blocked
    public readonly List<BasePlanSignal> Signals = new List<BasePlanSignal>();
    public readonly List<BasePlanDig> Digs = new List<BasePlanDig>();
    public readonly List<BasePlanGround> Grounds = new List<BasePlanGround>();
    public long WallsSeenUnix; public string WallsSeenHash = ""; public bool HasWallsSeen;
    public readonly List<BasePlanMove> Moves = new List<BasePlanMove>();            // ②단계 N1: the objects to move (AIBasePlanMoveData)
    public readonly List<BasePlanMoveAsk> Asks = new List<BasePlanMoveAsk>();       // ②단계 N1: the move questions
    public readonly List<AskedObject> AskedObjects = new List<AskedObject>();       // ②단계 N1: a host's objects asked once (3.3-2)
    public int MovesLeft; public bool P7;                                             // ②단계 N6 (3.1 확인4): the design's objects not fitting it left out of its moves; P7 asked once
    // the main base's design was made before any member joined: the first S-slot after it (a member's item with no slot of its size)
    // designs again once instead of widening (P3); cleared then
    public bool Members0;
    public readonly List<string> Warnings = new List<string>();
    public readonly List<WidenDoorWait> DoorWait = new List<WidenDoorWait>();      // 기지 넓히기 1차 X1 (plan-6 3.7): exit door spots left open
    public readonly List<WidenDoorStore> DoorStore = new List<WidenDoorStore>();   // 기지 넓히기 1차 X1 (plan-6 3.9 하1): leftover doors still to put in a chest
    public Dictionary<string, object> Extra;                      // fields ① does not know (②~④: gates, moves, asks …), kept as read
    public Dictionary<string, object> BaseExtra, InputExtra, WallsSeenExtra;   // 검수 G5: the unknown fields inside base, input, walls_seen

    public bool AtPoint(int x, int y) => BaseX == x && BaseY == y;
    public BasePlanZone Zone(string id) => Zones.Find(z => z.Id == id);
    public BasePlanDig Dig(string id) => Digs.Find(d => d.Id == id);
    public BasePlanSignal Signal(string key) => Signals.Find(s => s.Key == key);
}

public sealed class AIBasePlanSet
{
    public const int Version = 1;
    public const string FileName = "base-plan.json";
    public static string RelPath(string world) => System.IO.Path.Combine("AIPlayers", world ?? "", FileName);
    public readonly List<BasePlanRecord> Bases = new List<BasePlanRecord>();
    public int PrefSeq;
    public bool HasPrefBase;
    public int PrefBaseX, PrefBaseY;
    public readonly List<BasePlanPref> Prefs = new List<BasePlanPref>();
    public Dictionary<string, object> Extra;

    public BasePlanRecord Find(string baseId) => Bases.Find(b => b.BaseId == baseId);
    public void Put(BasePlanRecord r) { int i = Bases.FindIndex(b => b.BaseId == r.BaseId); if (i < 0) Bases.Add(r); else Bases[i] = r; }
    public void SetPrefBase(int x, int y) { HasPrefBase = true; PrefBaseX = x; PrefBaseY = y; }
    public List<string> PrefTexts()
    {
        var l = new List<string>(Prefs.Count);
        foreach (var p in Prefs) if (p != null && !string.IsNullOrEmpty(p.Text)) l.Add(p.Text);
        return l;
    }
    public List<string> PrefTextsFor(int x, int y)
        => HasPrefBase && (PrefBaseX != x || PrefBaseY != y) ? new List<string>() : PrefTexts();
    public List<BasePlanPrefView> PrefViews()
    {
        if (Prefs.Count == 0) return null;
        var l = new List<BasePlanPrefView>(Prefs.Count);
        foreach (var p in Prefs) if (p != null && !string.IsNullOrEmpty(p.Id) && !string.IsNullOrEmpty(p.Text)) l.Add(new BasePlanPrefView(p.Id, p.Text));
        return l.Count > 0 ? l : null;
    }

    // S4 6.7: only the 'doing' dig jobs of that base (copies: the caller may keep them across frames)
    public List<OpenDig> OpenDigs(string baseId)
    {
        var l = new List<OpenDig>();
        var r = Find(baseId);
        if (r == null) return l;
        foreach (var d in r.Digs)
        {
            if (d.State != BasePlanDig.Doing && !(d.Open && d.Phase != AIBaseWiden.PhDig)) continue;   // 기지 넓히기 1차 X3 (plan-6 3.1): a job after its dig, paused too (its dug tiles stay out of the edge fill)
            var o = new OpenDig { Id = d.Id };
            o.Todo.AddRange(d.Todo); o.Dug.AddRange(d.Dug);
            l.Add(o);
        }
        return l;
    }

    // S4 FillExempt (기지 범위 쪽 요청 2026-11-15): the dug runs of every dig job of that base, whatever its state (planned · doing ·
    // paused · done · stopped) — with basearea off S4's PinTiles keeps nothing, so a finished job's dug tiles must still be kept
    // out of the members' edge filling. Joined without overlap: one run per row stretch, rows by y then x (AIBasePlanRules.ToRuns)
    public List<(int y, int x0, int x1)> DugRuns(string baseId)
    {
        // 검수 좋음 6: the runs are merged as spans (never spread into tiles), so a broken long run cannot stall or fill memory
        var rows = new SortedDictionary<int, List<(long lo, long hi)>>();
        var r = Find(baseId);
        if (r != null)
            foreach (var d in r.Digs)
                foreach (var run in d.Dug)
                {
                    if (!rows.TryGetValue(run.y, out var l)) rows[run.y] = l = new List<(long lo, long hi)>();
                    l.Add((Math.Min(run.x0, run.x1), Math.Max(run.x0, run.x1)));
                }
        var outRuns = new List<(int y, int x0, int x1)>();
        foreach (var kv in rows)
        {
            kv.Value.Sort((p, q) => p.lo != q.lo ? p.lo.CompareTo(q.lo) : p.hi.CompareTo(q.hi));
            long lo = kv.Value[0].lo, hi = kv.Value[0].hi;
            for (int i = 1; i < kv.Value.Count; i++)
            {
                var sp = kv.Value[i];
                if (sp.lo <= hi + 1) { if (sp.hi > hi) hi = sp.hi; continue; }
                outRuns.Add((kv.Key, (int)lo, (int)hi)); lo = sp.lo; hi = sp.hi;
            }
            outRuns.Add((kv.Key, (int)lo, (int)hi));
        }
        return outRuns;
    }

    // ------------------------------------------------------------------ write

    public string Write()
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version).Append(",\n\"bases\":[");
        for (int i = 0; i < Bases.Count; i++) { sb.Append(i > 0 ? ",\n" : "\n"); WriteRecord(sb, Bases[i]); }
        sb.Append("\n]");
        if (PrefSeq > 0) sb.Append(",\n\"pref_seq\":").Append(I(PrefSeq));
        if (Prefs.Count > 0 && HasPrefBase) sb.Append(",\n\"pref_base\":{\"x\":").Append(I(PrefBaseX)).Append(",\"y\":").Append(I(PrefBaseY)).Append('}');
        if (Prefs.Count > 0)
        {
            sb.Append(",\n\"prefs\":[");
            for (int i = 0; i < Prefs.Count; i++)
            {
                var p = Prefs[i];
                sb.Append(i > 0 ? ",\n " : "\n ").Append("{\"id\":").Append(ExpJson.S(p.Id)).Append(",\"text\":").Append(ExpJson.S(p.Text));
                BPJson.Extra(sb, p.Extra);
                sb.Append('}');
            }
            sb.Append("\n]");
        }
        BPJson.Extra(sb, Extra);
        sb.Append("}\n");
        return sb.ToString();
    }

    static void WriteRecord(StringBuilder sb, BasePlanRecord b)
    {
        sb.Append("{\"base\":{\"id\":").Append(ExpJson.S(b.BaseId)).Append(",\"x\":").Append(I(b.BaseX)).Append(",\"y\":").Append(I(b.BaseY));
        BPJson.Extra(sb, b.BaseExtra); sb.Append('}');
        sb.Append(",\"gen\":").Append(I(b.Gen)).Append(",\"source\":").Append(ExpJson.S(b.Source)).Append(",\"by\":").Append(ExpJson.S(b.By))
          .Append(",\"unix\":").Append(L(b.Unix)).Append(",\"prompt_rev\":").Append(I(b.PromptRev));
        sb.Append(",\"input\":{\"file\":").Append(ExpJson.S(b.InputFile)).Append(",\"map_hash\":").Append(ExpJson.S(b.MapHash));
        BPJson.Extra(sb, b.InputExtra); sb.Append('}');
        sb.Append(",\"area_rev\":").Append(I(b.AreaRev)).Append(",\"area_source\":").Append(ExpJson.S(b.AreaSource));
        sb.Append(",\n \"zones\":[");
        for (int i = 0; i < b.Zones.Count; i++)
        {
            var z = b.Zones[i];
            sb.Append(i > 0 ? "," : "").Append("{\"id\":").Append(ExpJson.S(z.Id)).Append(",\"kind\":").Append(ExpJson.S(z.Kind)).Append(",\"rects\":[");
            for (int j = 0; j < z.Rects.Count; j++) sb.Append(j > 0 ? "," : "").Append('[').Append(I(z.Rects[j].x1)).Append(',').Append(I(z.Rects[j].y1)).Append(',').Append(I(z.Rects[j].x2)).Append(',').Append(I(z.Rects[j].y2)).Append(']');
            sb.Append(']');
            if (z.Note != "") sb.Append(",\"note\":").Append(ExpJson.S(z.Note));
            if (z.Inside != null) sb.Append(",\"inside\":").Append(Runs(z.Inside));          // 재검수 꼭 1: only when known (an older file reads the same)
            BPJson.Extra(sb, z.Extra); sb.Append('}');
        }
        sb.Append("],\n \"slots\":[");
        for (int i = 0; i < b.Slots.Count; i++)
        {
            var s = b.Slots[i];
            sb.Append(i > 0 ? ",\n  " : "").Append("{\"id\":").Append(ExpJson.S(s.Id)).Append(",\"zone\":").Append(ExpJson.S(s.Zone)).Append(",\"item\":").Append(ExpJson.S(s.Item))
              .Append(",\"x\":").Append(I(s.X)).Append(",\"y\":").Append(I(s.Y)).Append(",\"w\":").Append(I(s.W)).Append(",\"h\":").Append(I(s.H))
              .Append(",\"by\":").Append(ExpJson.S(s.By)).Append(",\"state\":").Append(ExpJson.S(s.State)).Append(",\"seen\":").Append(ExpJson.S(s.Seen))
              .Append(",\"placed_by\":").Append(ExpJson.S(s.PlacedBy)).Append(",\"unix\":").Append(L(s.Unix));
            BasePlanMoveJson.WriteSlot(sb, s);   // ②단계 N1: only the fields set
            BPJson.Extra(sb, s.Extra); sb.Append('}');
        }
        sb.Append(']');
        if (b.Rows.Count > 0)   // 3판 2.7: only when there is one (an older file reads and writes the same)
        {
            sb.Append(",\n \"rows\":[");
            for (int i = 0; i < b.Rows.Count; i++)
            {
                var r = b.Rows[i];
                sb.Append(i > 0 ? "," : "").Append("{\"zone\":").Append(ExpJson.S(r.Zone)).Append(",\"kind\":").Append(ExpJson.S(r.Kind))
                  .Append(",\"from\":[").Append(I(r.X0)).Append(',').Append(I(r.Y0)).Append("],\"to\":[").Append(I(r.X1)).Append(',').Append(I(r.Y1)).Append("],\"front\":").Append(ExpJson.S(r.Front.ToString()));
                BPJson.Extra(sb, r.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
        sb.Append(",\n \"farm_plan\":");
        if (b.Farm == null) sb.Append("null");
        else
        {
            var f = b.Farm;
            sb.Append("{\"unix\":").Append(L(f.Unix)).Append(",\"by\":").Append(ExpJson.S(f.By)).Append(",\"prompt_rev\":").Append(I(f.PromptRev)).Append(",\"input_hash\":").Append(ExpJson.S(f.InputHash));
            sb.Append(",\"crops\":[");
            for (int i = 0; i < f.Crops.Count; i++)
            {
                var c = f.Crops[i];
                sb.Append(i > 0 ? "," : "").Append("{\"seed\":").Append(ExpJson.S(c.Seed)).Append(",\"tiles\":").Append(I(c.Tiles)).Append(",\"why\":").Append(ExpJson.S(c.Why)).Append(",\"ground\":").Append(ExpJson.Arr(c.Ground));
                if (c.Short > 0) { sb.Append(",\"short\":").Append(I(c.Short)); if (c.Blocks >= 0) sb.Append(",\"blocks\":").Append(I(c.Blocks)); if (c.Blocks >= 0 && c.Need != "") sb.Append(",\"need\":").Append(ExpJson.S(c.Need)); }   // B10: only when cut; review-b10 꼭 1: blocks only when cut for blocks (F6)
                BPJson.Extra(sb, c.Extra); sb.Append('}');
            }
            sb.Append("],\"total\":").Append(I(f.Total)).Append(",\"keep_seeds\":").Append(ExpJson.Arr(f.KeepSeeds)).Append(",\"why\":").Append(ExpJson.S(f.Why)).Append(",\"patches\":[");
            for (int i = 0; i < f.Patches.Count; i++)
            {
                var p = f.Patches[i];
                sb.Append(i > 0 ? "," : "").Append("{\"seed\":").Append(ExpJson.S(p.Seed)).Append(",\"runs\":").Append(Runs(p.Runs));
                BPJson.Extra(sb, p.Extra); sb.Append('}');
            }
            sb.Append(']');
            if (f.Seen.Count > 0) sb.Append(",\"seen\":").Append(ExpJson.Arr(f.Seen));   // B10: only when there is one
            if (f.Beds.Count > 0)
            {
                sb.Append(",\"beds\":[");
                for (int i = 0; i < f.Beds.Count; i++)
                {
                    var bd = f.Beds[i];
                    sb.Append(i > 0 ? "," : "").Append("{\"seed\":").Append(ExpJson.S(bd.Seed)).Append(",\"ground\":").Append(ExpJson.S(bd.Ground)).Append(",\"rects\":[");
                    for (int j = 0; j < bd.Rects.Count; j++) { var q = bd.Rects[j]; sb.Append(j > 0 ? "," : "").Append('[').Append(I(q.x1)).Append(',').Append(I(q.y1)).Append(',').Append(I(q.x2)).Append(',').Append(I(q.y2)).Append(']'); }
                    sb.Append(']'); BPJson.Extra(sb, bd.Extra); sb.Append('}');
                }
                sb.Append(']');
            }
            if (f.Fixes.Count > 0)
            {
                sb.Append(",\"fixes\":[");
                for (int i = 0; i < f.Fixes.Count; i++)
                {
                    var fx = f.Fixes[i];
                    sb.Append(i > 0 ? "," : "").Append("{\"x\":").Append(I(fx.X)).Append(",\"y\":").Append(I(fx.Y)).Append(",\"was\":").Append(ExpJson.S(fx.Was))
                      .Append(",\"to\":").Append(ExpJson.S(fx.To)).Append(",\"seed\":").Append(ExpJson.S(fx.Seed)).Append('}');
                }
                sb.Append(']');
            }
            if (f.Expand != null)
            {
                var ex = f.Expand;
                sb.Append(",\"expand\":{\"need_tiles\":").Append(I(ex.NeedTiles))
                  .Append(",\"prefer_grounds\":").Append(ExpJson.Arr(ex.PreferGrounds))
                  .Append(",\"why\":").Append(ExpJson.S(ex.Why));
                if (ex.Asked) sb.Append(",\"asked\":true");
                BPJson.Extra(sb, ex.Extra);
                sb.Append('}');
            }
            if (!string.IsNullOrEmpty(f.ZoneCoordHash)) sb.Append(",\"zone_coord_hash\":").Append(ExpJson.S(f.ZoneCoordHash));
            if (f.ZoneTileCount > 0) sb.Append(",\"zone_tile_count\":").Append(I(f.ZoneTileCount));
            if (!string.IsNullOrEmpty(f.LastF10Hash)) sb.Append(",\"last_f10_hash\":").Append(ExpJson.S(f.LastF10Hash));
            if (f.LastWarnings.Count > 0) sb.Append(",\"last_warnings\":").Append(ExpJson.Arr(f.LastWarnings));
            BPJson.Extra(sb, f.Extra); sb.Append('}');
        }
        sb.Append(",\n \"signals\":[");
        for (int i = 0; i < b.Signals.Count; i++)
        {
            var s = b.Signals[i];
            sb.Append(i > 0 ? "," : "").Append("{\"key\":").Append(ExpJson.S(s.Key)).Append(",\"n\":").Append(I(s.N)).Append(",\"unix\":").Append(L(s.Unix))
              .Append(",\"tries\":").Append(I(s.Tries)).Append(",\"stuck\":").Append(s.Stuck ? "true" : "false");
            if (s.Wait != "") sb.Append(",\"await\":").Append(ExpJson.S(s.Wait));   // B7: only when set (an old file reads the same)
            if (s.Judged) sb.Append(",\"judged\":true");
            if (s.Said) sb.Append(",\"said\":true");                                       // 재검수 꼭 4 / HEAD 결정 5: only when set
            if (s.StuckWhy != "") sb.Append(",\"stuck_why\":").Append(ExpJson.S(s.StuckWhy));
            if (s.Pick > 0) sb.Append(",\"stuck_pick\":").Append(I(s.Pick));               // review-b8b 확인 2: only when set
            if (s.Recorded) sb.Append(",\"recorded\":true");                                // review-b9-fix 확인 A · C: only when set
            BPJson.Extra(sb, s.Extra); sb.Append('}');
        }
        sb.Append("],\n \"digs\":[");
        for (int i = 0; i < b.Digs.Count; i++)
        {
            var d = b.Digs[i];
            sb.Append(i > 0 ? ",\n  " : "").Append("{\"id\":").Append(ExpJson.S(d.Id)).Append(",\"for\":").Append(ExpJson.S(d.For)).Append(",\"gen\":").Append(I(d.Gen)).Append(",\"unix\":").Append(L(d.Unix))
              .Append(",\"state\":").Append(ExpJson.S(d.State)).Append(",\"todo\":").Append(Runs(d.Todo)).Append(",\"dug\":").Append(Runs(d.Dug)).Append(",\"skip\":[");
            for (int j = 0; j < d.Skip.Count; j++)
            {
                var k = d.Skip[j];
                sb.Append(j > 0 ? "," : "").Append("{\"x\":").Append(I(k.X)).Append(",\"y\":").Append(I(k.Y)).Append(",\"why\":").Append(ExpJson.S(k.Why));
                BPJson.Extra(sb, k.Extra); sb.Append('}');
            }
            sb.Append("],\"by_member\":{");
            var names = new List<string>(d.ByMember.Keys); names.Sort(StringComparer.Ordinal);
            for (int j = 0; j < names.Count; j++) sb.Append(j > 0 ? "," : "").Append(ExpJson.S(names[j])).Append(':').Append(I(d.ByMember[names[j]]));
            sb.Append("},\"last_dug_unix\":").Append(L(d.LastDugUnix));
            if (d.KeepUserWalls.Count > 0) sb.Append(",\"keep_user_walls\":").Append(Runs(d.KeepUserWalls));   // B7: only when some item said off (an old file reads the same)
            if (d.StopWhy != "") sb.Append(",\"stop_why\":").Append(ExpJson.S(d.StopWhy));
            if (d.PutBack.Count > 0)   // 기지 넓히기 R 꼭1: only when there is one (an old file reads the same)
            {
                sb.Append(",\"put_back\":[");
                for (int j = 0; j < d.PutBack.Count; j++) { var p = d.PutBack[j]; sb.Append(j > 0 ? "," : "").Append("{\"x\":").Append(I(p.X)).Append(",\"y\":").Append(I(p.Y)).Append(",\"item\":").Append(ExpJson.S(p.Item)); if (p.Said) sb.Append(",\"said\":true"); if (p.Check) sb.Append(",\"check\":true"); BPJson.Extra(sb, p.Extra); sb.Append('}'); }
                sb.Append(']');
            }
            WidenJson.WriteDig(sb, d);   // 기지 넓히기 1차 X1: each new field only when set
            BPJson.Extra(sb, d.Extra); sb.Append('}');
        }
        sb.Append("],\n \"grounds\":[");
        for (int i = 0; i < b.Grounds.Count; i++)
        {
            var g = b.Grounds[i];
            sb.Append(i > 0 ? "," : "").Append("{\"x\":").Append(I(g.X)).Append(",\"y\":").Append(I(g.Y)).Append(",\"was\":").Append(ExpJson.S(g.Was)).Append(",\"now\":").Append(ExpJson.S(g.Now));
            if (g.To != "") sb.Append(",\"to\":").Append(ExpJson.S(g.To));
            sb.Append(",\"state\":").Append(ExpJson.S(g.State)).Append(",\"by\":").Append(ExpJson.S(g.By)).Append(",\"unix\":").Append(L(g.Unix));
            BPJson.Extra(sb, g.Extra); sb.Append('}');
        }
        sb.Append("],\n \"walls_seen\":");
        if (b.HasWallsSeen) { sb.Append("{\"unix\":").Append(L(b.WallsSeenUnix)).Append(",\"map_hash\":").Append(ExpJson.S(b.WallsSeenHash)); BPJson.Extra(sb, b.WallsSeenExtra); sb.Append('}'); } else sb.Append("null");
        sb.Append(",\"warnings\":").Append(ExpJson.Arr(b.Warnings));
        BasePlanMoveJson.WriteRecord(sb, b);   // ②단계 N1: moves · asks · asked_objects, only when not empty
        WidenJson.WriteRecord(sb, b);          // 기지 넓히기 1차 X1: door_wait · door_store, only when not empty
        if (b.FarmDeep != null && (b.FarmDeep.LastRunUnix > 0 || b.FarmDeep.LastAttemptMaxAt > 0 || b.FarmDeep.Applied.Count > 0 || b.FarmDeep.Pending.Count > 0 || b.FarmDeep.Extra != null))
        {
            var fd = b.FarmDeep;
            sb.Append(",\n \"farm_deep\":{\"last_run_unix\":").Append(L(fd.LastRunUnix));
            if (fd.LastAttemptMaxAt > 0) sb.Append(",\"last_attempt_max_at\":").Append(L(fd.LastAttemptMaxAt));
            sb.Append(",\"applied\":{");
            bool firstApp = true;
            foreach (var kv in fd.Applied)
            {
                if (!firstApp) sb.Append(',');
                firstApp = false;
                sb.Append(ExpJson.S(kv.Key)).Append(':').Append(L(kv.Value));
            }
            sb.Append("},\"pending\":[");
            for (int i = 0; i < fd.Pending.Count; i++)
            {
                var p = fd.Pending[i];
                sb.Append(i > 0 ? "," : "").Append("{\"member\":").Append(ExpJson.S(p.Member)).Append(",\"at\":").Append(L(p.At)).Append(",\"why\":").Append(ExpJson.S(p.Why));
                BPJson.Extra(sb, p.Extra);
                sb.Append('}');
            }
            sb.Append(']');
            BPJson.Extra(sb, fd.Extra);
            sb.Append('}');
        }
        if (b.FarmExpandBlock != null && (b.FarmExpandBlock.Blocked || b.FarmExpandBlock.Extra != null))
        {
            var eb = b.FarmExpandBlock;
            sb.Append(",\n \"farm_expand_blocked\":{\"blocked\":").Append(eb.Blocked ? "true" : "false").Append(",\"why\":").Append(ExpJson.S(eb.Why));
            if (eb.DigOff) sb.Append(",\"dig_off\":true");
            if (eb.Pick > 0) sb.Append(",\"pick\":").Append(I(eb.Pick));
            BPJson.Extra(sb, eb.Extra);
            sb.Append('}');
        }
        BPJson.Extra(sb, b.Extra);
        sb.Append('}');
    }

    // ------------------------------------------------------------------ read

    public enum ReadResult { Ok, Unreadable, Future }

    // Unreadable: not JSON, no whole "v" number, no bases list. Future: a "v" above Version (read nothing, never written over).
    // Ok: read; warnings say each field / element / base dropped alone.
    public static ReadResult TryRead(string text, out AIBasePlanSet set, List<string> warnings = null)
    {
        set = null;
        Dictionary<string, object> d = null;
        try { d = string.IsNullOrWhiteSpace(text) ? null : ExpJson.Parse(text) as Dictionary<string, object>; } catch { d = null; }
        if (d == null || !(d.TryGetValue("v", out var vv) && vv is double v && v == Math.Floor(v))) return ReadResult.Unreadable;
        if (v > Version) return ReadResult.Future;
        if (v < 1 || !(d.TryGetValue("bases", out var bv) && bv is List<object> bl)) return ReadResult.Unreadable;
        var s = new AIBasePlanSet { Extra = BPJson.Unknown(d, "v", "bases", "pref_seq", "pref_base", "prefs") };
        var w = warnings ?? new List<string>();
        for (int i = 0; i < bl.Count; i++)
        {
            if (!(bl[i] is Dictionary<string, object> b)) { w.Add($"bases[{i}]: 객체가 아님 — 버림"); continue; }
            var r = ReadRecord(b, w, $"bases[{i}]");
            if (r == null) continue;
            if (s.Find(r.BaseId) != null) { w.Add($"bases[{i}]: 기지 id '{r.BaseId}'가 둘 — 뒤의 것 버림"); continue; }
            s.Bases.Add(r);
        }
        ReadPrefs(d, s, w);
        set = s;
        return ReadResult.Ok;
    }

    static void ReadPrefs(Dictionary<string, object> d, AIBasePlanSet s, List<string> w)
    {
        if (d.TryGetValue("pref_seq", out var psv) && psv != null)
        {
            if (Num(psv, out int ps) && ps >= 0 && ps <= AIBasePlanPrefs.MaxSeq) s.PrefSeq = ps;
            else { w.Add($"pref_seq가 0..{AIBasePlanPrefs.MaxSeq} 정수가 아님 — 0으로"); s.PrefSeq = 0; }
        }
        if (d.TryGetValue("pref_base", out var pbv) && pbv != null)
        {
            if (pbv is Dictionary<string, object> pbd && Int(pbd, "x", out int pbx) && Int(pbd, "y", out int pby))
                s.SetPrefBase(pbx, pby);
            else
            {
                s.HasPrefBase = false;
                w.Add("pref_base가 정수 {x,y} 객체가 아님 — 버림");
            }
        }
        int maxIdNum = 0;
        if (d.TryGetValue("prefs", out var prv) && prv != null)
        {
            if (!(prv is List<object> prl))
            {
                w.Add("prefs가 목록이 아님 — 버림");
            }
            else
            {
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < prl.Count; i++)
                {
                    if (!(prl[i] is Dictionary<string, object> pd)) { w.Add($"prefs[{i}]: 객체가 아님 — 버림"); continue; }
                    string rawId = pd.TryGetValue("id", out var idv) ? idv as string : null;
                    string id = AIBasePlanPrefs.NormalizeId(rawId);
                    if (id == null || !AIBasePlanPrefs.TryParseIdNum(id, out int idNum)) { w.Add($"prefs[{i}]: id가 틀림 — 버림"); continue; }
                    string rawText = pd.TryGetValue("text", out var tv) ? tv as string : null;
                    string text = AIBasePlanPrefs.NormalizeText(rawText, out bool trunc);
                    if (text.Length == 0) { w.Add($"prefs[{i}] ({id}): text가 비어 있음 — 버림"); continue; }
                    if (trunc) w.Add($"prefs[{i}] ({id}): text가 {AIBasePlanPrefs.MaxTextLen}자를 넘어 자름");
                    if (seenIds.Contains(id)) { w.Add($"prefs[{i}]: 중복 id '{id}' — 버림"); continue; }
                    if (s.Prefs.Exists(existing => AIBasePlanPrefs.SameText(existing.Text, text))) { w.Add($"prefs[{i}] ({id}): 중복 내용 — 버림"); continue; }
                    seenIds.Add(id);
                    s.Prefs.Add(new BasePlanPref { Id = id, Text = text, Extra = BPJson.Unknown(pd, "id", "text") });
                    if (idNum > maxIdNum) maxIdNum = idNum;
                }
                if (s.Prefs.Count > AIBasePlanPrefs.MaxItems)
                {
                    int drop = s.Prefs.Count - AIBasePlanPrefs.MaxItems;
                    s.Prefs.RemoveRange(0, drop);
                    w.Add($"prefs가 {AIBasePlanPrefs.MaxItems}건을 넘어 앞쪽 {drop}건 버림");
                }
            }
        }
        s.PrefSeq = Math.Min(AIBasePlanPrefs.MaxSeq, Math.Max(s.PrefSeq, maxIdNum));
    }

    static readonly string[] RecordKeys = { "base", "gen", "source", "by", "unix", "prompt_rev", "input", "area_rev", "area_source", "zones", "slots", "rows", "farm_plan", "farm_deep", "farm_expand_blocked", "signals", "digs", "grounds", "walls_seen", "warnings", "moves", "asks", "asked_objects", "moves_left", "p7", "door_wait", "door_store", "members0" };

    static BasePlanRecord ReadRecord(Dictionary<string, object> b, List<string> w, string at)
    {
        var bo = ExpJson.GetO(b, "base");
        if (bo == null || !Int(bo, "x", out int bx) || !Int(bo, "y", out int by) || ExpJson.GetS(bo, "id") == "") { w.Add($"{at}: base {{id, x, y}}가 없거나 틀림 — 그 기지 버림"); return null; }
        var r = new BasePlanRecord { BaseId = ExpJson.GetS(bo, "id"), BaseX = bx, BaseY = by, Extra = BPJson.Unknown(b, RecordKeys), BaseExtra = BPJson.Unknown(bo, "id", "x", "y") };
        at = $"기지 {r.BaseId}";
        r.Gen = IntOr(b, "gen", w, at); r.PromptRev = IntOr(b, "prompt_rev", w, at); r.AreaRev = IntOr(b, "area_rev", w, at);
        r.Unix = LongOr(b, "unix", w, at);
        r.Source = StrOr(b, "source", w, at); r.By = StrOr(b, "by", w, at); r.AreaSource = StrOr(b, "area_source", w, at);
        if (b.TryGetValue("input", out var iv) && iv != null)
        {
            if (iv is Dictionary<string, object> io) { r.InputFile = ExpJson.GetS(io, "file"); r.MapHash = ExpJson.GetS(io, "map_hash"); r.InputExtra = BPJson.Unknown(io, "file", "map_hash"); }
            else w.Add($"{at}: input가 객체가 아님 — 버림");
        }
        foreach (var o in List(b, "zones", w, at))
        {
            var z = Zone(o);
            if (z == null) { w.Add($"{at}: zones 한 칸이 틀림 — 그 구역 버림"); continue; }
            r.Zones.Add(z);
        }
        foreach (var o in List(b, "slots", w, at))
        {
            var s = Slot(o);
            if (s == null) { w.Add($"{at}: slots 한 칸이 틀림 — 그 자리 버림"); continue; }
            r.Slots.Add(s);
        }
        foreach (var o in List(b, "rows", w, at))
        {
            var rw = Row(o);
            if (rw == null) { w.Add($"{at}: rows 한 칸이 틀림 — 그 줄 버림"); continue; }
            r.Rows.Add(rw);
        }
        if (b.TryGetValue("farm_plan", out var fv) && fv != null)
        {
            if (fv is Dictionary<string, object> fd) r.Farm = Farm(fd, w, at);
            else w.Add($"{at}: farm_plan이 객체가 아님 — 버림");
        }
        foreach (var o in List(b, "signals", w, at))
        {
            if (!(o is Dictionary<string, object> sd) || ExpJson.GetS(sd, "key") == "" || !OptInt(sd, "n", out int n) || !OptInt(sd, "tries", out int tries) || !OptLong(sd, "unix", out long su)
                || sd.TryGetValue("stuck", out var st) && !(st is bool) || sd.TryGetValue("judged", out var jv) && jv != null && !(jv is bool)
                || sd.TryGetValue("await", out var av) && av != null && !(av is string)
                || sd.TryGetValue("said", out var yv) && yv != null && !(yv is bool) || sd.TryGetValue("stuck_why", out var wyv) && wyv != null && !(wyv is string)
                || !OptInt(sd, "stuck_pick", out int spk) || sd.TryGetValue("recorded", out var rcv) && rcv != null && !(rcv is bool)) { w.Add($"{at}: signals 한 칸이 틀림 — 그 신호 버림"); continue; }
            r.Signals.Add(new BasePlanSignal { Key = ExpJson.GetS(sd, "key"), N = n, Tries = tries, Unix = su, Stuck = st is bool sb && sb, Wait = av as string ?? "", Judged = jv is bool jb && jb,
                                               Said = yv is bool yb && yb, StuckWhy = wyv as string ?? "", Pick = Math.Max(0, spk), Recorded = rcv is bool rb && rb,
                                               Extra = BPJson.Unknown(sd, "key", "n", "unix", "tries", "stuck", "await", "judged", "said", "stuck_why", "stuck_pick", "recorded") });
        }
        foreach (var o in List(b, "digs", w, at))
        {
            var d = Dig(o);
            if (d == null) { w.Add($"{at}: digs 한 칸이 틀림 — 그 캐기 일감 버림"); continue; }
            r.Digs.Add(d);
        }
        foreach (var o in List(b, "grounds", w, at))
        {
            if (!(o is Dictionary<string, object> gd) || !Int(gd, "x", out int gx) || !Int(gd, "y", out int gy) || !OptLong(gd, "unix", out long gu)) { w.Add($"{at}: grounds 한 칸이 틀림 — 버림"); continue; }
            string state = ExpJson.GetS(gd, "state");
            if (state != BasePlanGround.Pit && state != BasePlanGround.Done && state != BasePlanGround.Wall && state != BasePlanGround.Water) { w.Add($"{at}: grounds ({gx},{gy})의 state '{state}'를 모름 — 버림"); continue; }
            r.Grounds.Add(new BasePlanGround { X = gx, Y = gy, Was = ExpJson.GetS(gd, "was"), To = ExpJson.GetS(gd, "to"), Now = ExpJson.GetS(gd, "now"), State = state, By = ExpJson.GetS(gd, "by"), Unix = gu, Extra = BPJson.Unknown(gd, "x", "y", "was", "to", "now", "state", "by", "unix") });
        }
        if (b.TryGetValue("walls_seen", out var wv) && wv != null)
        {
            if (wv is Dictionary<string, object> wd && OptLong(wd, "unix", out long wu)) { r.HasWallsSeen = true; r.WallsSeenUnix = wu; r.WallsSeenHash = ExpJson.GetS(wd, "map_hash"); r.WallsSeenExtra = BPJson.Unknown(wd, "unix", "map_hash"); }
            else w.Add($"{at}: walls_seen이 틀림 — 버림");
        }
        if (b.TryGetValue("warnings", out var wl) && wl != null)
        {
            if (wl is List<object> l) { foreach (var x in l) if (x is string ws) r.Warnings.Add(ws); }
            else w.Add($"{at}: warnings가 목록이 아님 — 버림");
        }
        BasePlanMoveJson.ReadRecord(b, r, w, at);   // ②단계 N1: moves · asks · asked_objects (each out of shape dropped alone), then the for_move read safety
        WidenJson.ReadRecord(b, r, w, at);          // 기지 넓히기 1차 X1: door_wait · door_store (each out of shape dropped alone)
        if (b.TryGetValue("farm_deep", out var fdv) && fdv != null)
        {
            if (fdv is Dictionary<string, object> fdd) r.FarmDeep = ReadFarmDeep(fdd, w, at);
            else w.Add($"{at}: farm_deep이 객체가 아님 — 버림");
        }
        if (b.TryGetValue("farm_expand_blocked", out var febv) && febv != null)
        {
            if (febv is Dictionary<string, object> febd) r.FarmExpandBlock = ReadFarmExpandBlock(febd, w, at);
            else w.Add($"{at}: farm_expand_blocked가 객체가 아님 — 버림");
        }
        return r;
    }

    static BasePlanZone Zone(object o)
    {
        if (!(o is Dictionary<string, object> d) || ExpJson.GetS(d, "id") == "" || ExpJson.GetS(d, "kind") == "") return null;
        var z = new BasePlanZone { Id = ExpJson.GetS(d, "id"), Kind = ExpJson.GetS(d, "kind"), Note = ExpJson.GetS(d, "note"), Extra = BPJson.Unknown(d, "id", "kind", "rects", "note", "inside") };
        if (!(d.TryGetValue("rects", out var rv) && rv is List<object> rl)) return null;
        foreach (var x in rl)
        {
            if (!(x is List<object> p) || p.Count != 4 || !Num(p[0], out int x1) || !Num(p[1], out int y1) || !Num(p[2], out int x2) || !Num(p[3], out int y2) || x2 < x1 || y2 < y1) return null;
            z.Rects.Add((x1, y1, x2, y2));
        }
        // 재검수 꼭 1: "inside" absent (an older file) or out of shape → not known (null: the brain takes it from the range again)
        if (d.TryGetValue("inside", out var iv) && iv != null) z.Inside = ReadRuns(d, "inside");
        return z;
    }

    static BasePlanRow Row(object o)
    {
        if (!(o is Dictionary<string, object> d) || ExpJson.GetS(d, "kind") == "") return null;
        if (!(d.TryGetValue("from", out var fo) && fo is List<object> f && f.Count == 2 && Num(f[0], out int x0) && Num(f[1], out int y0))) return null;
        if (!(d.TryGetValue("to", out var to) && to is List<object> t && t.Count == 2 && Num(t[0], out int x1) && Num(t[1], out int y1))) return null;
        string front = ExpJson.GetS(d, "front");
        if (front.Length != 1 || "NSEW".IndexOf(front[0]) < 0 || x0 != x1 && y0 != y1 || Math.Abs((long)x1 - x0) > MaxRunSpan || Math.Abs((long)y1 - y0) > MaxRunSpan) return null;
        return new BasePlanRow { Zone = ExpJson.GetS(d, "zone"), Kind = ExpJson.GetS(d, "kind"), X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Front = front[0], Extra = BPJson.Unknown(d, "zone", "kind", "from", "to", "front") };
    }

    static BasePlanSlot Slot(object o)
    {
        if (!(o is Dictionary<string, object> d) || ExpJson.GetS(d, "id") == "" || !Int(d, "x", out int x) || !Int(d, "y", out int y)) return null;
        if (!OptInt(d, "w", out int sw, 1) || !OptInt(d, "h", out int sh, 1) || sw < 1 || sh < 1 || !OptLong(d, "unix", out long su)) return null;
        string state = d.ContainsKey("state") ? ExpJson.GetS(d, "state") : BasePlanSlot.Free;
        if (Array.IndexOf(BasePlanSlot.States, state) < 0) return null;
        var slot = new BasePlanSlot
        {
            Id = ExpJson.GetS(d, "id"), Zone = ExpJson.GetS(d, "zone"), Item = ExpJson.GetS(d, "item"), X = x, Y = y, W = sw, H = sh,
            By = d.ContainsKey("by") ? ExpJson.GetS(d, "by") : "code", State = state, Seen = ExpJson.GetS(d, "seen"), PlacedBy = ExpJson.GetS(d, "placed_by"), Unix = su,
            Extra = BPJson.Unknown(d, "id", "zone", "item", "x", "y", "w", "h", "by", "state", "seen", "placed_by", "unix", "use", "pair", "origin", "moved", "for_move"),   // ②단계 N1: its fields read below
        };
        if (!BasePlanMoveJson.ReadSlot(d, slot)) return null;
        // 3판 2.7: an older design's chest slot beside a generic station slot ('?': closed till a station came there — gone in 3판) is
        // read as an open chest slot with no use
        if (slot.Use == "?") slot.Use = "";
        return slot;
    }

    static BasePlanFarm Farm(Dictionary<string, object> d, List<string> w, string at)
    {
        var f = new BasePlanFarm { By = ExpJson.GetS(d, "by"), InputHash = ExpJson.GetS(d, "input_hash"), Why = ExpJson.GetS(d, "why"), Extra = BPJson.Unknown(d, "unix", "by", "prompt_rev", "input_hash", "crops", "total", "keep_seeds", "why", "patches", "seen", "beds", "fixes", "expand", "zone_coord_hash", "zone_tile_count", "last_f10_hash", "last_warnings", "f7_asked") };   // f7_asked: not read — left out when written again
        at += " farm_plan";
        f.Unix = LongOr(d, "unix", w, at); f.PromptRev = IntOr(d, "prompt_rev", w, at); f.Total = IntOr(d, "total", w, at);
        foreach (var o in List(d, "crops", w, at))
        {
            if (!(o is Dictionary<string, object> c) || ExpJson.GetS(c, "seed") == "" || !OptInt(c, "tiles", out int tiles) || c.TryGetValue("ground", out var gv) && gv != null && !(gv is List<object>)
                || !OptInt(c, "short", out int shortBy) || !OptInt(c, "blocks", out int blocks, -1))
            { w.Add($"{at}: crops 한 칸이 틀림 — 버림"); continue; }
            var crop = new BasePlanCrop { Seed = ExpJson.GetS(c, "seed"), Tiles = tiles, Why = ExpJson.GetS(c, "why"), Short = Math.Max(0, shortBy), Blocks = shortBy > 0 ? blocks : -1, Need = shortBy > 0 && blocks >= 0 ? ExpJson.GetS(c, "need") : "", Extra = BPJson.Unknown(c, "seed", "tiles", "why", "ground", "short", "blocks", "need") };
            crop.Ground.AddRange(ExpJson.GetSA(c, "ground"));
            f.Crops.Add(crop);
        }
        if (d.TryGetValue("keep_seeds", out var kv) && kv != null) { if (kv is List<object>) f.KeepSeeds.AddRange(ExpJson.GetSA(d, "keep_seeds")); else w.Add($"{at}: keep_seeds가 목록이 아님 — 버림"); }
        if (d.TryGetValue("seen", out var sv) && sv != null) { if (sv is List<object>) f.Seen.AddRange(ExpJson.GetSA(d, "seen")); else w.Add($"{at}: seen이 목록이 아님 — 버림"); }   // B10
        foreach (var o in List(d, "patches", w, at))
        {
            var p = o as Dictionary<string, object>;
            var runs = p == null ? null : ReadRuns(p, "runs");
            if (p == null || ExpJson.GetS(p, "seed") == "" || runs == null) { w.Add($"{at}: patches 한 칸이 틀림 — 버림"); continue; }
            var patch = new BasePlanPatch { Seed = ExpJson.GetS(p, "seed"), Extra = BPJson.Unknown(p, "seed", "runs") };
            patch.Runs.AddRange(runs);
            f.Patches.Add(patch);
        }
        foreach (var o in List(d, "beds", w, at))
        {
            var bd = o as Dictionary<string, object>;
            var bed = bd == null || ExpJson.GetS(bd, "seed") == "" ? null : new FarmBed { Seed = ExpJson.GetS(bd, "seed"), Ground = ExpJson.GetS(bd, "ground"), Extra = BPJson.Unknown(bd, "seed", "ground", "rects") };
            bool ok = bed != null && bd.TryGetValue("rects", out var rv) && rv is List<object> rl && rl.Count > 0;
            if (ok)
                foreach (var r in (List<object>)bd["rects"])
                {
                    if (!(r is List<object> q) || q.Count != 4 || !AIBasePlanSet.Num(q[0], out int x1) || !AIBasePlanSet.Num(q[1], out int y1) || !AIBasePlanSet.Num(q[2], out int x2) || !AIBasePlanSet.Num(q[3], out int y2)) { ok = false; break; }
                    bed.Rects.Add((x1, y1, x2, y2));
                }
            if (!ok) { w.Add($"{at}: beds 한 칸이 틀림 — 버림"); continue; }
            f.Beds.Add(bed);
        }
        foreach (var o in List(d, "fixes", w, at))
        {
            if (!(o is Dictionary<string, object> fd) || !Int(fd, "x", out int fx) || !Int(fd, "y", out int fy) || ExpJson.GetS(fd, "to") == "") { w.Add($"{at}: fixes 한 칸이 틀림 — 버림"); continue; }
            f.Fixes.Add(new FarmBedFix(fx, fy, ExpJson.GetS(fd, "was"), ExpJson.GetS(fd, "to"), ExpJson.GetS(fd, "seed")));
        }
        if (d.TryGetValue("expand", out var ev) && ev != null)
        {
            if (ev is Dictionary<string, object> ed && Int(ed, "need_tiles", out int nt) && nt >= 1 && nt <= 400
                && (!ed.TryGetValue("prefer_grounds", out var pgv) || pgv == null || pgv is List<object>)
                && (!ed.TryGetValue("why", out var ewv) || ewv == null || ewv is string)
                && (!ed.TryGetValue("asked", out var eav) || eav == null || eav is bool))
            {
                var ex = new BasePlanFarmExpand
                {
                    NeedTiles = nt,
                    Why = ExpJson.GetS(ed, "why"),
                    Asked = ed.TryGetValue("asked", out var av) && av is bool ab && ab,
                    Extra = BPJson.Unknown(ed, "need_tiles", "prefer_grounds", "why", "asked"),
                };
                foreach (var pg in ExpJson.GetSA(ed, "prefer_grounds"))
                {
                    string t = (pg ?? "").Trim();
                    if (t != "" && !ex.PreferGrounds.Contains(t)) ex.PreferGrounds.Add(t);
                }
                f.Expand = ex;
            }
            else w.Add($"{at}: expand가 틀림 — 버림");
        }
        f.ZoneCoordHash = StrOr(d, "zone_coord_hash", w, at);
        f.ZoneTileCount = Math.Max(0, IntOr(d, "zone_tile_count", w, at));
        f.LastF10Hash = StrOr(d, "last_f10_hash", w, at);
        if (d.TryGetValue("last_warnings", out var lwv) && lwv != null)
        {
            if (lwv is List<object>) f.LastWarnings.AddRange(ExpJson.GetSA(d, "last_warnings"));
            else w.Add($"{at}: last_warnings가 목록이 아님 — 버림");
        }
        return f;
    }

    static BasePlanFarmDeep ReadFarmDeep(Dictionary<string, object> d, List<string> w, string at)
    {
        at += " farm_deep";
        var fd = new BasePlanFarmDeep
        {
            LastRunUnix = Math.Max(0, LongOr(d, "last_run_unix", w, at)),
            LastAttemptMaxAt = Math.Max(0, LongOr(d, "last_attempt_max_at", w, at)),
            Extra = BPJson.Unknown(d, "last_run_unix", "last_attempt_max_at", "applied", "pending"),
        };
        if (d.TryGetValue("applied", out var av) && av != null)
        {
            if (av is Dictionary<string, object> am)
            {
                foreach (var kv in am)
                {
                    if (kv.Value is double dv && dv >= 0 && dv == Math.Floor(dv)) fd.Applied[kv.Key] = (long)dv;
                    else w.Add($"{at}: applied['{kv.Key}']가 음이 아닌 정수가 아님 — 버림");
                }
            }
            else w.Add($"{at}: applied가 객체가 아님 — 버림");
        }
        foreach (var o in List(d, "pending", w, at))
        {
            if (!(o is Dictionary<string, object> pd) || ExpJson.GetS(pd, "member") == "" || !OptLong(pd, "at", out long pat) || pat <= 0
                || pd.TryGetValue("why", out var wv) && wv != null && !(wv is string))
            {
                w.Add($"{at}: pending 한 칸이 틀림 — 버림");
                continue;
            }
            fd.Pending.Add(new BasePlanFarmDeepReq
            {
                Member = ExpJson.GetS(pd, "member"),
                At = pat,
                Why = ExpJson.GetS(pd, "why"),
                Extra = BPJson.Unknown(pd, "member", "at", "why"),
            });
        }
        return fd;
    }

    static BasePlanFarmExpandBlock ReadFarmExpandBlock(Dictionary<string, object> d, List<string> w, string at)
    {
        at += " farm_expand_blocked";
        bool blocked = d.TryGetValue("blocked", out var bv) && bv is bool bb && bb;
        bool digOff = d.TryGetValue("dig_off", out var dv) && dv is bool db && db;
        return new BasePlanFarmExpandBlock
        {
            Blocked = blocked,
            Why = StrOr(d, "why", w, at),
            DigOff = digOff,
            Pick = Math.Max(0, IntOr(d, "pick", w, at)),
            Extra = BPJson.Unknown(d, "blocked", "why", "dig_off", "pick"),
        };
    }

    static BasePlanDig Dig(object o)
    {
        if (!(o is Dictionary<string, object> d) || ExpJson.GetS(d, "id") == "") return null;
        string state = ExpJson.GetS(d, "state");
        if (Array.IndexOf(BasePlanDig.States, state) < 0) return null;
        var todo = ReadRuns(d, "todo"); var dug = ReadRuns(d, "dug"); var keepUser = ReadRuns(d, "keep_user_walls");
        if (todo == null || dug == null || keepUser == null || !OptInt(d, "gen", out int gen) || !OptLong(d, "unix", out long unix) || !OptLong(d, "last_dug_unix", out long last)) return null;
        if (d.TryGetValue("stop_why", out var sw) && sw != null && !(sw is string)) return null;
        var g = new BasePlanDig { Id = ExpJson.GetS(d, "id"), For = ExpJson.GetS(d, "for"), Gen = gen, Unix = unix, State = state, LastDugUnix = last, StopWhy = sw as string ?? "",
                                  Extra = BPJson.Unknown(d, "id", "for", "gen", "unix", "state", "todo", "dug", "skip", "by_member", "last_dug_unix", "keep_user_walls", "stop_why", "put_back") };
        if (g.Extra != null) foreach (var k in WidenJson.DigKeys) g.Extra.Remove(k);   // 기지 넓히기 1차 X1: read below (one out of shape goes back into Extra)
        if (g.Extra != null && g.Extra.Count == 0) g.Extra = null;
        WidenJson.ReadDig(d, g);
        g.Todo.AddRange(todo); g.Dug.AddRange(dug); g.KeepUserWalls.AddRange(keepUser);
        if (d.TryGetValue("skip", out var sv) && sv != null)
        {
            if (!(sv is List<object> sl)) return null;
            foreach (var x in sl)
            {
                if (!(x is Dictionary<string, object> k) || !Int(k, "x", out int kx) || !Int(k, "y", out int ky)) return null;
                g.Skip.Add(new BasePlanSkip { X = kx, Y = ky, Why = ExpJson.GetS(k, "why"), Extra = BPJson.Unknown(k, "x", "y", "why") });
            }
        }
        if (d.TryGetValue("by_member", out var mv) && mv != null)
        {
            if (!(mv is Dictionary<string, object> md)) return null;
            foreach (var kv in md) { if (!Num(kv.Value, out int c)) return null; g.ByMember[kv.Key] = c; }
        }
        if (d.TryGetValue("put_back", out var pb) && pb != null)   // 기지 넓히기 R 꼭1
        {
            if (!(pb is List<object> pl)) return null;
            foreach (var x in pl)
            {
                if (!(x is Dictionary<string, object> k) || !Int(k, "x", out int px) || !Int(k, "y", out int py)) return null;
                g.PutBack.Add(new BasePlanPutBack { X = px, Y = py, Item = ExpJson.GetS(k, "item"), Said = k.TryGetValue("said", out var sd) && sd is bool sb2 && sb2, Check = k.TryGetValue("check", out var ck) && ck is bool cb && cb, Extra = BPJson.Unknown(k, "x", "y", "item", "said", "check") });
            }
        }
        if (AIBaseWiden.SealFlow) AIBaseWiden.PutBackToOpened(g);   // 기지 넓히기 1차 X6 (plan-6 3.1): an older build's put_back read once into opened · area
        return g;
    }

    // [[y,x0,x1],…] (x1 ≥ x0); null: out of shape (a missing field is an empty list)
    public const int MaxRunSpan = 2 * 128;   // x1 - x0 of a run at most: the tile reader's diameter (S4 6.9 MaxRadius 128)
    static List<(int y, int x0, int x1)> ReadRuns(Dictionary<string, object> d, string k)
    {
        if (!d.TryGetValue(k, out var v) || v == null) return new List<(int y, int x0, int x1)>();
        return ReadRunsValue(v);
    }
    internal static List<(int y, int x0, int x1)> ReadRunsValue(object v)
    {
        var l = new List<(int y, int x0, int x1)>();
        if (!(v is List<object> rl)) return null;
        foreach (var t in rl)
        {
            if (!(t is List<object> p) || p.Count != 3 || !Num(p[0], out int y) || !Num(p[1], out int x0) || !Num(p[2], out int x1) || x1 < x0 || (long)x1 - x0 > MaxRunSpan) return null;   // 검수 좋음 6: longer than the tile reader reaches: broken
            l.Add((y, x0, x1));
        }
        return l;
    }

    // a list field: absent or null → none; not a list → none and a warning
    static List<object> List(Dictionary<string, object> d, string k, List<string> w, string at)
    {
        if (!d.TryGetValue(k, out var v) || v == null) return new List<object>();
        if (v is List<object> l) return l;
        w.Add($"{at}: {k}가 목록이 아님 — 버림");
        return new List<object>();
    }
    static int IntOr(Dictionary<string, object> d, string k, List<string> w, string at)
    {
        if (!d.TryGetValue(k, out var v) || v == null) return 0;
        if (Num(v, out int n)) return n;
        w.Add($"{at}: {k}가 정수가 아님 — 0으로"); return 0;
    }
    static long LongOr(Dictionary<string, object> d, string k, List<string> w, string at)
    {
        if (!d.TryGetValue(k, out var v) || v == null) return 0;
        if (v is double x && x == Math.Floor(x)) return (long)x;
        w.Add($"{at}: {k}가 정수가 아님 — 0으로"); return 0;
    }
    static string StrOr(Dictionary<string, object> d, string k, List<string> w, string at)
    {
        if (!d.TryGetValue(k, out var v) || v == null) return "";
        if (v is string s) return s;
        w.Add($"{at}: {k}가 글이 아님 — 빈 글로"); return "";
    }
    static bool OptInt(Dictionary<string, object> d, string k, out int v, int def = 0) { v = def; return !d.TryGetValue(k, out var o) || o == null || Num(o, out v); }
    static bool OptLong(Dictionary<string, object> d, string k, out long v) { v = 0; if (!d.TryGetValue(k, out var o) || o == null) return true; if (!(o is double x) || x != Math.Floor(x)) return false; v = (long)x; return true; }
    internal static bool Num(object o, out int v) { v = 0; if (!(o is double d) || d != Math.Floor(d) || Math.Abs(d) > int.MaxValue) return false; v = (int)d; return true; }
    static bool Int(Dictionary<string, object> d, string k, out int v) { v = 0; return d.TryGetValue(k, out var o) && Num(o, out v); }
    internal static string Runs(List<(int y, int x0, int x1)> l)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < l.Count; i++) sb.Append(i > 0 ? "," : "").Append('[').Append(I(l[i].y)).Append(',').Append(I(l[i].x0)).Append(',').Append(I(l[i].x1)).Append(']');
        return sb.Append(']').ToString();
    }
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
}

// JSON helpers of the base-plan files: the unknown fields of an object kept as read, and any parsed value written again
public static class BPJson
{
    // the fields of d not in known (null: none) — in the order read
    public static Dictionary<string, object> Unknown(Dictionary<string, object> d, params string[] known)
    {
        Dictionary<string, object> x = null;
        foreach (var kv in d)
        {
            if (Array.IndexOf(known, kv.Key) >= 0) continue;
            if (x == null) x = new Dictionary<string, object>(StringComparer.Ordinal);
            x[kv.Key] = kv.Value;
        }
        return x;
    }
    // ,"key":value for each kept field
    public static void Extra(StringBuilder sb, Dictionary<string, object> extra)
    {
        if (extra == null) return;
        foreach (var kv in extra) { sb.Append(',').Append(ExpJson.S(kv.Key)).Append(':'); Value(sb, kv.Value); }
    }
    // a value as ExpJson.Parse gives it (object map, list, string, double, bool, null)
    public static void Value(StringBuilder sb, object v)
    {
        switch (v)
        {
            case null: sb.Append("null"); break;
            case string s: sb.Append(ExpJson.S(s)); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case double d: sb.Append(d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture)); break;
            case List<object> l: sb.Append('['); for (int i = 0; i < l.Count; i++) { if (i > 0) sb.Append(','); Value(sb, l[i]); } sb.Append(']'); break;
            case Dictionary<string, object> o:
            {
                sb.Append('{'); bool first = true;
                foreach (var kv in o) { if (!first) sb.Append(','); first = false; sb.Append(ExpJson.S(kv.Key)).Append(':'); Value(sb, kv.Value); }
                sb.Append('}'); break;
            }
            default: sb.Append(ExpJson.S(Convert.ToString(v, CultureInfo.InvariantCulture))); break;
        }
    }
}

public static class AIBasePlanStore
{
    // 재검수 G10: Bad — the file did not read, it was kept as path.bad and no whole path.tmp was there: an empty value is given (the
    // caller may go on writing), but what the file held is not known (the placed-wall ledger then gives no ledger to the dig rules)
    public enum Load { Read, None, Unreadable, Future, Bad }
    // Read: the file (or a whole path.tmp a cut save left). None: no file yet (an empty set, saving is fine). Unreadable: an IO
    // failure — keep nothing, save nothing, read again in 5 s (설계 2.1). Future: a newer "v" — read nothing and never write over it.
    // A file that reads but is not v1 JSON is kept as path.bad and the set starts empty (logged), as bases.json and base-areas.json.
    public static Load TryLoad(string path, AIBaseAreaFiles io, out AIBasePlanSet set, List<string> warnings = null) =>
        LoadFile(path, io, t => (AIBasePlanSet.TryRead(t, out var s, warnings), s), () => new AIBasePlanSet(), "BASEPLAN", out set);

    // the read rule of both world files (base-plan.json, placed-walls.json, B2): tag heads the log lines
    public static Load LoadFile<T>(string path, AIBaseAreaFiles io, Func<string, (AIBasePlanSet.ReadResult res, T value)> read, Func<T> empty, string tag, out T value) where T : class
    {
        value = null;
        try
        {
            bool bad = false;
            if (io.Exists(path))
            {
                var r = read(io.Read(path));
                if (r.res == AIBasePlanSet.ReadResult.Ok) { value = r.value; return Load.Read; }
                if (r.res == AIBasePlanSet.ReadResult.Future) { io.Log?.Invoke($"{tag}: {path} is of a newer version; not read, never written over"); return Load.Future; }
                io.Move(path, path + ".bad"); bad = true;
                io.Log?.Invoke($"{tag}: {path} unreadable; kept as {path}.bad");
            }
            if (io.Exists(path + ".tmp"))
            {
                var r = read(io.Read(path + ".tmp"));
                if (r.res == AIBasePlanSet.ReadResult.Ok)
                {
                    io.Move(path + ".tmp", path);
                    io.Log?.Invoke($"{tag}: read from {path}.tmp (a save cut short)");
                    value = r.value; return Load.Read;
                }
                if (r.res == AIBasePlanSet.ReadResult.Future)
                {
                    io.Log?.Invoke($"{tag}: {path}.tmp is of a newer version; not read, never written over");
                    return Load.Future;
                }
            }
            if (bad) io.Log?.Invoke($"{tag}: no whole {path}.tmp either; starts empty");
            value = empty();
            return bad ? Load.Bad : Load.None;
        }
        catch (Exception e)
        {
            value = null;
            io.Log?.Invoke($"{tag}: {path} not read now ({e.GetType().Name}: {e.Message}); not written over, read again later");
            return Load.Unreadable;
        }
    }

    // the text made on the game thread (S4 8.1: never the live set on a worker thread), then path.tmp → Replace (Move when no path yet)
    public static bool SaveText(string path, string text, AIBaseAreaFiles io, string tag = null)
    {
        try
        {
            string tmp = path + ".tmp";
            io.Write(tmp, text);
            if (io.Exists(path)) io.Replace(tmp, path); else io.Move(tmp, path);
            return true;
        }
        catch (Exception e)
        {
            string logTag = !string.IsNullOrEmpty(tag) ? tag : (path ?? "").EndsWith(AIPlacedWalls.FileName, StringComparison.Ordinal) ? "PLACEDWALLS" : "BASEPLAN";
            io.Log?.Invoke($"{logTag}: not saved to {path} ({e.GetType().Name}: {e.Message})"); return false;
        }
    }
    public static bool Save(string path, AIBasePlanSet set, AIBaseAreaFiles io) => SaveText(path, set.Write(), io);
}
