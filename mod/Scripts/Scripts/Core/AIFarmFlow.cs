// AIFarmFlow — the order of FarmSkill.Tick for one run over its tiles: the result wait of a press (Press 0.12 s held,
// Wait 0.7 s), the request reached, the checks before a tile's first press, the tile's mode (tool / hit), the walk and
// the arrival (AIFarmApproach), the hand, the 0.25 s aim, the hold-back before a press, the press. Unity-free
// (Unity.Mathematics only), checked offline (Tools/core-tests FarmFlowTests on FakeFarmGame; Out, the act as the body's
// input, FF23).
// farmflow C1 (2026-11-15, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-design-34.md 6절·7절 C1; farmflow-c1-impl.md):
// moved out of FarmSkill.Tick unchanged. The game side (FarmSkill) answers the flow's questions and does its effects
// through IFarmGame — reads of the world (Satisfied, TileStale, the body's offset, the navigator, the hand), the press's
// area and its result (BeginRange / HoeHold / SettleRange / SettleHit / Note) and every log line, word for word as they
// were. The design's FarmObs is this pull interface rather than a struct filled each tick: the old Tick read the world
// only on the branch that needed it (CropsInView, a hotbar swap that moves items), so filling everything each tick would
// change what the game does.
// farmflow C4 (2026-11-15, farmrange-design-34.md 2.6 / 3.5 / 7절 C4; farmflow-c4-impl.md): the size of each press
// (AIFarmSizer: the largest size whose area the judge takes, the turns to it) and the check right before the press
// (IFarmGame.Recheck: the size, the game's start and can-place, the area judged again — Wait / Hold / Skip).
using System;
using Unity.Mathematics;

// farmflow C3 (review S2): Rotate = one rotate press of the held tool (the size stage; BodyInput.rotatePress / rotateTool)
public enum FarmActKind { None, Walk, Select, Aim, Release, Finish, Rotate }
// farmflow C3 (review S2): the size stage's answer for this press — Ready (the tool has the size the press wants), Turn
// (a rotate press this tick), Wait (a turn is out or the cooldown runs: hold the aim, no press), Skip (the size cannot be
// reached: the tile is skipped, the game side said why)
public enum FarmSize { Ready, Turn, Wait, Skip }
// farmflow C2 (review S1): the zero values are no success — a FarmAct left at its default, or of a kind the game side
// does not know, ends the run as failed with a reason (AIFarmFlow.Out), never silently as done
public enum FarmEnd { Failed, Done }
// why a run finished (the game side words it): all tiles, the harvest limit, a harm stop, the request reached, the
// selection stale, the hand (tool / seed gone, no slot); None = not set (a failure, Out), Unknown = an act kind Out does not know
public enum FarmStop { None, AllTiles, Limit, BadStop, Requested, Stale, Hand, Unknown }
public enum FarmNav { Moving, Arrived, Failed }
public enum FarmWalkFail { NoStand, NavFailed, NotReached }
public enum FarmTileMode { Tool, Hit, Skip }
// farmflow C4 (design 3.5): the check right before a press — Press; Wait (the game's start not there yet: aim on, no
// press); Hold (the area changed: not pressed, the size planned again, the aim held again); Skip (HoldMax holds: the
// tile skipped, the game side said why)
public enum FarmCheck { Press, Wait, Hold, Skip }

// Walk output carried through AIFarmFlow, including door-step facing, interact press, and settle nudge.
public struct FarmWalkInput
{
    public float2 Move, Face;
    public int UsePress, Nudge;
}

// what the body does this tick (FarmSkill turns it into a BodyInput)
public struct FarmAct
{
    public FarmActKind Kind;
    public float2 Move;      // Walk: movement direction (slot -1)
    public float2 Face;      // Walk: optional door-step facing
    public int UsePress;     // Walk: optional door interact press id
    public int Nudge;        // Walk: optional settle nudge id
    public bool Press;       // Aim: hold the use (secondary for a tool, primary for a hit)
    public FarmEnd End;      // Finish
    public FarmStop Stop;
    public string Why;       // Finish: the game side's reason (Limit, Stale, Hand)
    public bool Summarize;   // Finish (Hand): the reason goes into the run's summary (else as it is)
    public int RotateId, RotateTool;   // Rotate: the press's id (> 0) and the tool's ObjectID

    public static FarmAct Walk(FarmWalkInput wi) => new FarmAct { Kind = FarmActKind.Walk, Move = wi.Move, Face = wi.Face, UsePress = wi.UsePress, Nudge = wi.Nudge };
    public static FarmAct Rotate(int id, int tool) => new FarmAct { Kind = FarmActKind.Rotate, RotateId = id, RotateTool = tool };
    public static FarmAct Select() => new FarmAct { Kind = FarmActKind.Select };
    public static FarmAct Aimed(bool press) => new FarmAct { Kind = FarmActKind.Aim, Press = press };
    public static FarmAct Release() => new FarmAct { Kind = FarmActKind.Release };
    public static FarmAct Finish(FarmEnd end, FarmStop stop, string why = null, bool summarize = true) =>
        new FarmAct { Kind = FarmActKind.Finish, End = end, Stop = stop, Why = why, Summarize = summarize };
    public override string ToString() => Kind == FarmActKind.Walk ? $"Walk({Move.x},{Move.y})" : Kind == FarmActKind.Aim ? (Press ? "Aim+press" : "Aim")
        : Kind == FarmActKind.Finish ? $"Finish({End},{Stop},{Why})" : Kind == FarmActKind.Rotate ? $"Rotate#{RotateId}" : Kind.ToString();
}

// farmflow C2 (review T1): what FarmSkill hands the body for an act — the fields of its BodyInput (a game type, so the
// copy into it stays in FarmSkill.Act), or the finish (its status and reason; FarmSkill wraps the reason in its Summary
// when Summarize, which reads the world)
public struct FarmInput
{
    public float2 move, face, point;
    public bool primary, secondary, aim, hasPoint;
    public int slot;
    public int usePress, nudge;
    public int rotatePress, rotateTool;   // farmflow C3: a rotate press (0 = none)
}
public struct FarmOut
{
    public bool Finish;      // else Input
    public FarmInput Input;
    public bool Done;        // Finish: done, else failed
    public FarmStop Stop;
    public string Why;       // Finish: the reason ("" = the summary alone)
    public string WhyShape;  // Finish: structural reason shape (null = same as Why)
    public bool Summarize;   // Finish: Summary(Why) (else Why as it is)
    public bool Unknown;     // Finish: the act was not one Out knows (FarmSkill logs it)
}

// the game side of a farm run for the current tile (FarmSkill; FakeFarmGame in core-tests)
public interface IFarmGame
{
    bool Attacking { get; }          // the run or this tile hits (FarmSkill.Attacking: the selection's Attack or TileHit)
    bool HasSelection { get; }
    int Requested { get; }           // the selection's request, 0 = none
    int Done { get; }                // the confirmed work so far
    string BadStop { get; }          // a harm stopped the run (set by the result reads)
    string HarvestLimit();           // harvest: the explicit maximum reached (observed once); null = go on
    bool Satisfied();                // the tile needs nothing (dug / watered / harvested / planted / can full)
    bool SeederPlanted();            // a seeder target planted by an earlier press of this run
    void CountSeeded();
    string TileStale(out bool byThisRun);
    bool StaleUnseen { get; }        // the last TileStale: the tile is out of view (its state not known)
    void SkipStale(string why, bool doneByOther);   // a changed tile left for this run: someone else did its work (doneByOther) or it changed without harm
    bool ByRunSet();                 // a press of this run did this act on the tile
    void DoneByArea();               // noted as this run's work by the tool's area
    void NeedsNothing();
    FarmTileMode TileMode();         // once per tile: a RootPlant of a hoe harvest is hit (Skip: no hand to hit with)
    float2 Off(bool reread);         // |tile - body| per axis; reread = the body's position read again (after a walk)
    bool StartWalk();                // a stand found and the navigator started; false = no stand
    FarmNav WalkTick(bool arriveNow, out FarmWalkInput wi);
    void StopWalk();
    void WalkFail(FarmWalkFail why);
    int Hand(out FarmAct fail);      // the hotbar slot to hold; fail.Kind == Finish when there is none
    bool HoldBack();                 // the press's area read; true = not pressed (harmful), the tile skipped
    void Pressed();                  // a press went out (a hit's crop and its 3x3 read)
    void SettledDone();              // the target done after a press: its area settled, noted, logged
    bool SettleWait();               // the wait ended without the target done: its area settled; true = something changed
    void GaveUp();                   // NoChangeCap presses in a row changed nothing: logged, left out
    void NewTile();                  // the game side's per-tile state reset
    // farmflow C3 (review S2): the size stage before the aim — the held tool turned to the size this press wants. Turn:
    // rotateId / tool for this tick's rotate press (the game side checks each turn by the size buffer); Skip: not
    // reachable, the tile is skipped (the game side notes why). FarmSkill answers Ready (C4 picks sizes)
    FarmSize Size(float now, out int rotateId, out int tool);
    // farmflow C4 (design 3.5): the check right before the press, after the 0.25 s aim (and before the hold-back)
    FarmCheck Recheck(float now);
}

public sealed class AIFarmFlow
{
    public const float Press = 0.12f, Wait = 0.7f, AimHold = 0.25f;
    private readonly int _count;
    private readonly AIFarmApproach _approach = new AIFarmApproach();   // farmrange 6: walk / re-aim per tile
    private bool _tileModeSet;
    private int _byOther;   // tiles someone else did (a member or the host): skipped
    private int _already;   // tiles that needed nothing at their turn

    public int Index { get; private set; }
    public int Presses { get; private set; }
    public int Slot { get; private set; } = -1;
    public float TileAt { get; private set; }
    public float PressAt { get; private set; } = -1f;
    public bool NavOn { get; private set; }
    public bool TileHit { get; private set; }   // farmfix B: this tile (a RootPlant of a hoe harvest) is hit
    public AIFarmApproach Approach => _approach;

    public const string OtherDid = "다른 쪽이 이미 함";
    public AIFarmFlow(int count) { _count = count; }

    // farmflow C2 (review T1, S1): an act as the body's input or the run's end, as FarmSkill.Act made it in C1 (each case
    // the old Tick's BodyInput / Finish): slot = the held hand (Slot), me = the body (xz), tile = the current target,
    // attacking = the run or the tile hits (a swing: primary, no point; a tool: secondary at the tile's centre),
    // requested / badStop = the words of those two ends. An unknown kind, or a finish without its reason, fails.
    public static FarmOut Out(FarmAct a, int slot, float2 me, int2 tile, bool attacking, int requested, string badStop)
    {
        switch (a.Kind)
        {
            case FarmActKind.Walk: return new FarmOut { Input = new FarmInput { move = a.Move, face = a.Face, usePress = a.UsePress, nudge = a.Nudge, slot = -1 } };
            case FarmActKind.Select: return new FarmOut { Input = new FarmInput { slot = slot, face = DirTo(me, (float2)tile) } };   // select first
            case FarmActKind.Aim:
                return new FarmOut { Input = attacking
                    ? new FarmInput { slot = slot, face = DirTo(me, (float2)tile), aim = true, primary = a.Press }
                    : new FarmInput { slot = slot, face = DirTo(me, (float2)tile), aim = true, hasPoint = true, point = (float2)tile, secondary = a.Press } };
            case FarmActKind.Release: return new FarmOut { Input = new FarmInput { slot = slot } };   // release between targets
            // farmflow C3 (review S2): the size stage's rotate press — the hand held, facing the tile, no use press (the body
            // keeps one off while a rotate is out too); an id <= 0 is no press: failed below
            case FarmActKind.Rotate:
                if (a.RotateId <= 0) break;
                return new FarmOut { Input = new FarmInput { slot = slot, face = DirTo(me, (float2)tile), rotatePress = a.RotateId, rotateTool = a.RotateTool } };
            case FarmActKind.Finish:
                var o = new FarmOut { Finish = true, Done = a.End == FarmEnd.Done, Stop = a.Stop, Summarize = true };
                switch (a.Stop)
                {
                    case FarmStop.AllTiles: o.Why = a.Why ?? ""; break;
                    case FarmStop.BadStop: o.Why = badStop; break;
                    case FarmStop.Requested: o.Why = $"요청 {requested}칸에 닿음(범위 누름 포함)"; o.WhyShape = "요청 #칸에 닿음(범위 누름 포함)"; break;
                    case FarmStop.Limit: case FarmStop.Stale: case FarmStop.Hand: o.Why = a.Why; o.Summarize = a.Summarize; break;
                    default: o.Done = false; o.Unknown = true; o.Why = $"농사 흐름이 끝난 까닭이 없음({a.Stop}) — 실패로 멈춤"; break;
                }
                if (o.WhyShape == null) o.WhyShape = o.Why;
                return o;
        }
        return new FarmOut { Finish = true, Done = false, Stop = FarmStop.Unknown, Unknown = true, Summarize = true, Why = $"농사 흐름이 모르는 행동({a.Kind})을 냄 — 실패로 멈춤" };
    }
    // AIBody.DirTo: the unit direction from the body to a point (zero = keep the facing)
    public static float2 DirTo(float2 from, float2 to)
    {
        float2 d = to - from;
        return math.lengthsq(d) > 1e-6f ? math.normalize(d) : float2.zero;
    }
    public void Start(float now) { TileAt = now; }

    public FarmAct Step(IFarmGame g, float now)
    {
        if (Index >= _count) return g.Done == 0 && _byOther > 0 && _byOther + _already == _count ? FarmAct.Finish(FarmEnd.Done, FarmStop.AllTiles, OtherDid) : FarmAct.Finish(g.Done > 0 ? FarmEnd.Done : FarmEnd.Failed, FarmStop.AllTiles);
        string limit = g.HarvestLimit();
        if (limit != null) return FarmAct.Finish(FarmEnd.Failed, FarmStop.Limit, limit);
        // a press is out: wait for the result before anything else
        if (PressAt >= 0f)
        {
            if (g.Satisfied())
            {
                g.SettledDone();
                if (g.BadStop != null) return FarmAct.Finish(FarmEnd.Failed, FarmStop.BadStop);
                return Next(g, now);
            }
            if (now - PressAt < Press) return FarmAct.Aimed(true);
            if (now - PressAt < Wait) return FarmAct.Aimed(false);
            bool changed = g.SettleWait();
            if (g.BadStop != null) return FarmAct.Finish(FarmEnd.Failed, FarmStop.BadStop);
            // farmfix A P1 (base14e2 live run fha: a hit swung 26 times at (-79,31) without a change, 28 s until the
            // upper changed the goal): NoChangeCap presses in a row that changed nothing give the tile up (Core AIFarmApproach.GiveUp)
            if (_approach.GiveUp(changed)) { g.GaveUp(); return Next(g, now); }
            PressAt = -1f;   // press again
        }
        // farmrange 2: a press's area can do more than the chosen tile; once the confirmed work reaches the request, no
        // more presses (a big hoe digs only up to the goal's count, user 2026-11-14 Q3)
        if (g.Requested > 0 && g.Done >= g.Requested) return FarmAct.Finish(FarmEnd.Done, FarmStop.Requested);
        if (Presses == 0 && g.HasSelection)
        {
            // a seeder press plants its whole area: a target planted by an earlier press of this run is this run's work
            if (g.SeederPlanted()) { g.CountSeeded(); return Next(g, now); }
            // farmhoe / farmrange 2: a chosen tile a press of this run changed is this run's work (Core/AIFarmHoeRule.Judge)
            string stale = g.TileStale(out bool byThisRun);
            // review M1: counted only when the tile got this act's work (Satisfied); otherwise it is pressed as usual
            if (byThisRun && g.Satisfied()) { g.DoneByArea(); return Next(g, now); }
            if (stale != null)
            {
                // a tile whose state is not known ends the run; a tile someone else changed is skipped and the run goes on
                if (g.StaleUnseen) return FarmAct.Finish(g.Done > 0 ? FarmEnd.Done : FarmEnd.Failed, FarmStop.Stale, stale);
                bool other = g.Satisfied();
                if (other) _byOther++;
                g.SkipStale(stale, other);
                return Next(g, now);
            }
        }
        if (Presses == 0 && g.ByRunSet() && g.Satisfied()) { g.DoneByArea(); return Next(g, now); }
        if (Presses == 0 && g.Satisfied()) { _already++; g.NeedsNothing(); return Next(g, now); }
        // farmfix B (base14e2 live run L8): a RootPlant is no hoe target; a hoe harvest hits it instead, decided once per tile
        if (!_tileModeSet)
        {
            _tileModeSet = true;
            var mode = g.TileMode();
            if (mode == FarmTileMode.Skip) return Next(g, now);
            if (mode == FarmTileMode.Hit) TileHit = true;
        }
        // within reach of the tile (the game's aim box is 1.25 tiles around the player for a 1x1 tool)
        // farmrange 6 (base14e live run: a fill 320 s without a press): after an arrival the walk threshold is the
        // arrival's, so a body that stopped 1.2-1.5 tiles away does not walk again every tick; the aim is held again
        // (0.25 s, farmrange 5 H1: walking sends no aim) only after a walk that moved, once per arrival.
        // farmfix A P2 (base14e2 live run fha): a hit stands on a side neighbour, the crop ahead within the swing
        // (AIFarmApproach.InHit), the walk's tolerance HitTolerance
        bool hit = g.Attacking;
        float2 off = g.Off(false);
        bool needWalk = _approach.NeedWalk(off, hit);
        if (needWalk || NavOn)
        {
            if (!NavOn)
            {
                if (!g.StartWalk()) { g.WalkFail(FarmWalkFail.NoStand); return Next(g, now); }
                NavOn = true;
            }
            var st = g.WalkTick(!needWalk, out var wi);
            if (st == FarmNav.Failed) { g.StopWalk(); NavOn = false; g.WalkFail(FarmWalkFail.NavFailed); return Next(g, now); }
            if (st == FarmNav.Moving) { _approach.Moving(); return FarmAct.Walk(wi); }
            g.StopWalk(); NavOn = false;
            if (!_approach.Arrive(g.Off(true), hit, out bool reAim) && needWalk) { g.WalkFail(FarmWalkFail.NotReached); return Next(g, now); }
            if (reAim) TileAt = now;
        }
        // tool / seed in a hotbar slot (re-checked per tile: a swap may have moved it)
        int slot = g.Hand(out FarmAct fail);
        if (fail.Kind == FarmActKind.Finish) return fail;
        if (slot != Slot) { Slot = slot; TileAt = now; return FarmAct.Select(); }   // select first
        // farmflow C3 (review S2): the size stage — after the hand (never on the frame that changes it: design 2.2 rule 5),
        // before the aim; the aim is held again from the last turn (the 0.25 s and the hold-back see the new size)
        var size = g.Size(now, out int rotateId, out int rotateTool);
        if (size == FarmSize.Skip) return Next(g, now);
        if (size == FarmSize.Turn) { TileAt = now; return FarmAct.Rotate(rotateId, rotateTool); }
        if (size == FarmSize.Wait) { TileAt = now; return FarmAct.Aimed(false); }
        if (now - TileAt < AimHold) return FarmAct.Aimed(false);
        // farmflow C4 (design 3.5): the size, the game's start and the area again right before the press
        var check = g.Recheck(now);
        if (check == FarmCheck.Wait) return FarmAct.Aimed(false);
        if (check == FarmCheck.Hold) { TileAt = now; return FarmAct.Aimed(false); }
        if (check == FarmCheck.Skip) return Next(g, now);
        // farmfix B: a hoe press whose predicted action would harm its area is not pressed: the tile is skipped
        if (g.HoldBack()) return Next(g, now);
        Presses++;
        PressAt = now;
        g.Pressed();
        return FarmAct.Aimed(true);
    }

    // the next tile: the per-tile state starts again; the hand is released between targets
    private FarmAct Next(IFarmGame g, float now)
    {
        if (NavOn) { g.StopWalk(); NavOn = false; }
        Index++; Presses = 0; PressAt = -1f; TileAt = now; _approach.NewTile();
        _tileModeSet = false; TileHit = false;   // farmfix A·B: per tile
        g.NewTile();
        return FarmAct.Release();
    }
}

// farmflow C4 (2026-11-15, farmrange-design-34.md 2.6 / 2.4 / 3.5; farmflow-c4-impl.md): one tile's press size and the
// check before its press, for a tool whose size turns (resizable, max > 1; any other press is as before: Ready / Press).
// - Plan: k from the largest to 1 (fill: its size now, then 1), the area Start(t, k) judged (AIFarmRange.Judge); the
//   first k it takes. The cells are read once for the square all the k's areas fit in (read(s0, side), sliced). None
//   takes it: Skip (the tile skipped, why = every k's refusal).
// - Turn: k is not the size now -> AIToolSize.Turner (a rotate press at a time, checked by the buffer); not reached ->
//   the size there is judged: it takes the area -> pressed at that size, else Skip (no press at a size not judged).
// - Recheck at the press: the size is the plan's, the game's start (PlacementCD, last tick) is the plan's start and it
//   can place (else Wait up to StartWait, then a hold), the area judged again does the planned act with a gain. A hold
//   plans again (the next frame: maybe another size); HoldMax holds skip the tile.
public sealed class AIFarmSizer
{
    public const int HoldMax = 3;
    public const float StartWait = 0.5f;
    public struct Tool { public bool Read; public int Max, Var, K; public bool Resizable; }
    public struct Plan { public int K; public int2 S; public AIFarmRange.Verdict V; public string Note; }
    // Log: a line as it is (the turner's FARM TOOL lines); Skip: Why, NoPlan = no size takes the area (Why = each k's refusal)
    public struct Step { public FarmSize Size; public int RotateId; public string Log; public bool Drop; public string Why; public string WhyShape; public bool NoPlan; }

    readonly AIFarmRange.Purpose _p;
    Plan _plan; bool _has; AIToolSize.Turner _turn; int _asked, _holds; float _waitFrom = -1f;
    public AIFarmSizer(AIFarmRange.Purpose p) { _p = p; }
    public AIFarmRange.Purpose Purpose => _p;
    public bool HasPlan => _has;
    public Plan Current => _plan;
    public int Holds => _holds;
    public int Asked => _asked;          // the id of the last rotate asked (the body's sent / dropped reads)
    public bool Turning => _turn != null;
    public bool Active(Tool t) => _p != AIFarmRange.Purpose.None && t.Read && t.Resizable && t.Max > 1;
    public void NewTile() { _has = false; _turn = null; _asked = 0; _holds = 0; _waitFrom = -1f; }

    // the square every planned k's area at t fits in
    public static void Box(int2 t, int max, out int2 s0, out int side)
    {
        int2 lo = t, hi = t;
        for (int k = 1; k <= math.max(1, max); k++) { var s = AIFarmRange.Start((float2)t, k); lo = math.min(lo, s); hi = math.max(hi, s + (k - 1)); }
        s0 = lo; side = math.max(hi.x - lo.x, hi.y - lo.y) + 1;
    }

    // the size stage of this tile's press. read(s, k) = the area's cells (x-major, with the kinds the judge needs), ctx =
    // the judge's context, turn = the body's rotate reads (now, server tick, sent / dropped of Asked, next id, last press);
    // each is called only when needed (a plan, a turn)
    public Step Size(int2 t, Tool tool, Func<int2, int, AIFarmRange.Cell[]> read, Func<AIFarmRange.JudgeCtx> ctx, Func<AIToolSize.Turner.Obs> turn)
    {
        if (!Active(tool)) return new Step { Size = FarmSize.Ready };
        if (!_has)
        {
            string why;
            if (!MakePlan(t, tool, read, ctx(), out _plan, out why))
                return new Step { Size = FarmSize.Skip, Why = why, NoPlan = true };
            _has = true;
        }
        if (_turn == null && _plan.K == tool.K) return new Step { Size = FarmSize.Ready };
        if (_turn == null) _turn = new AIToolSize.Turner(_plan.K, tool.Max);
        var o = turn(); o.read = tool.Read; o.var = tool.Var; o.resizable = tool.Resizable;
        var st = _turn.Next(o);
        var res = new Step { Log = st.Log, Drop = st.Drop, Size = FarmSize.Wait };
        switch (st.Kind)
        {
            case AIToolSize.Turner.Kind.Ask: _asked = st.Id; res.Size = FarmSize.Turn; res.RotateId = st.Id; break;
            case AIToolSize.Turner.Kind.Reached: _turn = null; res.Size = FarmSize.Ready; break;
            case AIToolSize.Turner.Kind.Failed:
            {
                _turn = null;
                // design 2.4: the size there is judged; pressed at it when it takes the area, never at a size not judged
                int k = tool.K; var s = AIFarmRange.Start((float2)t, k);
                var v = k >= 1 ? AIFarmRange.Judge(_p, read(s, k), s, k, ctx()) : default;
                if (v.Ok)
                {
                    _plan = new Plan { K = k, S = s, V = v, Note = _plan.Note + $"; k{_plan.K} not reached ({st.Why}): k{k} used" };
                    res.Size = FarmSize.Ready;
                }
                else
                {
                    _has = false;
                    res.Size = FarmSize.Skip;
                    res.Why = $"크기 {_plan.K}에 닿지 못함({st.Why}) — 지금 크기 {k}도 막힘({v.Why})";
                    res.WhyShape = $"크기 #에 닿지 못함({st.Why}) — 지금 크기 #도 막힘({v.Why})";
                }
                break;
            }
        }
        return res;
    }

    bool MakePlan(int2 t, Tool tool, Func<int2, int, AIFarmRange.Cell[]> read, AIFarmRange.JudgeCtx ctx, out Plan plan, out string why)
    {
        plan = default; why = null;
        var ks = new System.Collections.Generic.List<int>();
        if (_p == AIFarmRange.Purpose.Fill) { ks.Add(math.clamp(tool.K, 1, tool.Max)); if (!ks.Contains(1)) ks.Add(1); }   // design 3.3: fill keeps its size, else 1
        else for (int k = tool.Max; k >= 1; k--) ks.Add(k);
        Box(t, tool.Max, out var s0, out int side);
        var box = read(s0, side);
        var refused = new System.Collections.Generic.List<string>();
        foreach (int k in ks)
        {
            var s = AIFarmRange.Start((float2)t, k);
            var v = AIFarmRange.Judge(_p, AIFarmRange.Slice(box, s0, side, s, k), s, k, ctx);
            if (!v.Ok) { refused.Add($"k{k} refused: {v.Why}"); continue; }
            plan = new Plan { K = k, S = s, V = v, Note = $"size plan k{k}" + (refused.Count > 0 ? $" ({string.Join(", ", refused)})" : "") };
            return true;
        }
        why = string.Join(", ", refused);
        return false;
    }

    // the check right before the press (design 3.5); read = the plan's area read now, ctx = the judge's (both only once the
    // size and the game's start are right). Press when there is no plan (a tool without sizes). why = the hold's or the
    // skip's words (Wait: what it waits for)
    public FarmCheck Recheck(float now, Tool tool, Func<AIFarmRange.Cell[]> read, Func<AIFarmRange.JudgeCtx> ctx, bool startRead, int2 gameStart, bool gameCan, out string why)
    {
        why = null;
        if (!Active(tool) || !_has) return FarmCheck.Press;
        if (tool.K != _plan.K) return Held($"size k{tool.K}, the plan's k{_plan.K}", out why);
        if (startRead && (!gameStart.Equals(_plan.S) || !gameCan))
        {
            string at = $"the game's start ({gameStart.x},{gameStart.y}) can {(gameCan ? 1 : 0)}, the plan's ({_plan.S.x},{_plan.S.y})";
            if (_waitFrom < 0f) _waitFrom = now;
            if (now - _waitFrom < StartWait) { why = at; return FarmCheck.Wait; }
            return Held(at + $" after {AIFmt.F(StartWait, 1)}s", out why);
        }
        _waitFrom = -1f;
        var v = AIFarmRange.Judge(_p, read(), _plan.S, _plan.K, ctx());
        if (!v.Ok) return Held($"{_plan.V.Action} -> {v.Why}", out why);
        if (v.Action != _plan.V.Action) return Held($"{_plan.V.Action} -> {v.Action}", out why);
        if (v.Gain <= 0) return Held($"{v.Action} with nothing to do", out why);
        return FarmCheck.Press;
    }
    FarmCheck Held(string what, out string why)
    {
        _holds++; _has = false; _turn = null; _waitFrom = -1f;
        why = what;
        return _holds >= HoldMax ? FarmCheck.Skip : FarmCheck.Hold;
    }
}

// Waits before pressing a fixed-size (non-resizable) farm tool until PlacementCD.bestPositionToPlaceAt matches the
// aimed tile formula and can place, preventing 1-tick stale-aim presses from hitting a previous tile (e.g. flattening an empty plot).
public sealed class AIFarmFixedStartGuard
{
    public const int HoldMax = AIFarmSizer.HoldMax;
    public const float StartWait = AIFarmSizer.StartWait;
    int _holds;
    float _waitFrom = -1f;

    public int Holds => _holds;
    public void NewTile() { _holds = 0; _waitFrom = -1f; }

    public FarmCheck Check(float now, int2 expectedStart, bool startRead, int2 gameStart, bool gameCan, out string why)
    {
        why = null;
        if (!startRead || (gameStart.Equals(expectedStart) && gameCan))
        {
            _waitFrom = -1f;
            return FarmCheck.Press;
        }
        string at = $"the game's start ({gameStart.x},{gameStart.y}) can {(gameCan ? 1 : 0)}, the target ({expectedStart.x},{expectedStart.y})";
        if (_waitFrom < 0f) _waitFrom = now;
        if (now - _waitFrom < StartWait) { why = at; return FarmCheck.Wait; }
        _holds++;
        _waitFrom = -1f;
        why = at + $" after {AIFmt.F(StartWait, 1)}s";
        return _holds >= HoldMax ? FarmCheck.Skip : FarmCheck.Hold;
    }
}

public enum FarmSeedStack { Use, Next, Lost }

// The chosen seed slot at the next tile of a hand planting run. remaining: the seeds the slot had when chosen minus the
// ones this run planted from it. Dropped seeds of the same kind can join the slot while the run is on, so more than
// remaining is still this slot's seed; fewer means something else took them.
public static class AIFarmSeedStack
{
    public static FarmSeedStack Judge(bool sameSeed, int amount, int remaining)
    {
        if (sameSeed && amount > 0 && amount >= remaining) return FarmSeedStack.Use;
        return remaining <= 0 ? FarmSeedStack.Next : FarmSeedStack.Lost;
    }
}
