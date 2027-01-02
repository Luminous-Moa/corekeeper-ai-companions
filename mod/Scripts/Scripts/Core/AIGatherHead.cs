// AIGatherHead — the exploration heading (갈래 유지, 2026-11-12; user decision "그렇게 해": keep a picked way
// by code, and score the ways by code — no decision model, no LLM). Unity-free (core-tests GSD, GHW, GWM).
// 이동탐험 커밋 2 (2026-11-13): this is the move side's now — a part of MoveScriptState (Core/AIMoveScript.cs), one class
// above the gather script, which uses it through MoveScriptState.ExploreStep as before. The file keeps its name (core-tests
// GHW reads it by name); the rules, the words and the numbers are as they were.
//
// Ground: user play 3 (11-12 evening, evidence-user-play3/Player.log, @Grok t=537~541): a wood step with no wood in view;
// the corridor run asked for an exit in two small spaces side by side (128, 129) and the script answered each ask with the
// exit whose way to new ground was shortest right then — 15,-3 out of 128 into 129, then 14,-5 out of 129 back into 128,
// and so on every 0.5-1 s (5 turns), until the wander watch (실기 3) left both exits out and the script dug out. 실기 6판
// B2r: travel_turn picked in turn 6 times in 5 s. The exits' verdict reads "what a walk from this gate reaches" without
// the space it was asked from being forbidden, so every gate of a space "leads" to the same new ground at about the same
// cost, and the cheapest one flips as the body moves a few tiles.
//
// The heading: a walk-new pick sets a head — the cell of new ground its verdict found (FX, FY). While a head is held the
// next asks for an exit are answered with the exit on the shortest way to that cell (the gate's steps from the body +
// the steps from the gate to the head, the wiring's exact walk on the observed map; the straight line when it was not
// measured), not with the cheapest way to any new ground — a few tiles of difference elsewhere do not turn it. The head
// follows its new ground as cells are seen (a row's new ground within HeadMatchTiles of the head becomes the head).
// It is let go when:
//   - reached: the body within HeadArriveTiles of the head;
//   - not offered: no usable walk-new exit's new ground is within HeadMatchTiles of the head (seen to its end, or the
//     exit left out: the wander watch, a dead end, enemies);
//   - blocked: the exploration run failed (its new ground is given up for HeadDropSeconds); or no usable exit is on the way
//     to it (실기 10판 B3, OnWay: the exits left reach it only back through the space they are offered for — the one that
//     goes on is left out or not offered), given up the same;
//   - too long: HeadMaxSeconds since the body last really got on toward it — the way left shorter than before, or
//     HeadArriveTiles walked along its direction (given up for HeadDropSeconds; a given-up head leaves no "direction it
//     went", and an exit that only leads to a given-up ground is walked without setting it as the head again);
//   - something else took over: a goal target (visible or remembered), the danger retreat, a dig or a known exit, the
//     script was away (a fight, the switch).
// Without a head the walk-new exits are scored (lower is better): the way's steps + VisitTiles per time that exit was
// gone through, − DirTiles × how well its new ground lies in the direction the last head went (cos, ≥ 0), − ResTiles ×
// how well it lies toward the cell that pulls (cos, ≥ 0; the caller's ExploreAsk.Hint — the gather script: the nearest
// remembered goal target, not one behind an explosive wall or left out for a tool-short wall), + BackTiles when it is the latest exit picked before the last pick (A → B → A; never the exit being
// followed) within BackSeconds, + GiveUpTiles when its new ground is within HeadMatchTiles of a head given up.
// The knowledge graph's "where an item is found" is not scored: the mod's game facts (Core/AIGameFacts.cs) have no such
// table (monsters, conditions, step effects, names only) and the observed map keeps walkable / blocked / unseen per cell,
// no biome — noted in gatherdir-impl-1.md.
// Rows without a verdict cell (HasFrontier false: the earlier tests) are picked as
// before (the shortest way to new ground), and no head is set.
// Ground given up is the member's failure memory's (MoveScriptState.Way): it outlives the state (another goal reads it), the
// move rules' and the gather script's alike.
using System;
using System.Collections.Generic;

public abstract partial class MoveScriptState
{
    // the head
    bool _headOn; float _headX, _headY, _headAt, _headDx, _headDy, _lastDx, _lastDy; bool _hasLastDir; int _headTurns;
    float _refX, _refY, _bestLeft;   // 검수 1-3: where the body was when the clock last started, and the shortest way left so far
    string _headDropWhy = "", _dropNote = "";   // the last let-go (kept) and the one not yet said on a pick
    // 실기 11판 B3 1차 (972.8~977.2, 224 ↔ 235 18 picks in 4.4 s): the heads let go as 'not offered' within HeadAgainSeconds
    readonly List<(float t, float x, float y)> _offDrops = new List<(float, float, float)>();
    public bool HeadOn => _headOn;
    public float HeadX => _headX;
    public float HeadY => _headY;
    public float HeadAt => _headAt;
    public int HeadTurns => _headTurns;
    public string HeadDropWhy => _headDropWhy;
    // 커밋 2b (채집 손 규칙 설계 A4): the head's clock is put off by the seconds the caller spent on something that is not the
    // exploration (the gather script: mining an ore outside the goal on the way) — those seconds do not count toward
    // HeadMaxSeconds. Nothing without a head; nothing else of the head changes.
    protected void HoldHeadClock(float seconds) { if (_headOn && seconds > 0f) _headAt += seconds; }
    public bool GaveUpNear(float x, float y, float now, MoveScriptParams P) => GivenUpFor(x, y, now, P) > 0f;
    bool GaveUpNear(float x, float y, MoveFacts f, MoveScriptParams P, bool readOnly) => GivenUpFor(x, y, f.Now, P, readOnly ? f : null) > 0f;
    // The ground given up is the failure memory's (ground records within HeadMatchTiles, the space it lies in kept): given up for
    // SideNone or DarkEnd — FloorSeconds, then until the ring around it changes; for anything else — HeadLost (HeadDropSeconds).
    // GivenUpFor: the seconds left of a give-up within HeadMatchTiles (+∞: until its evidence changes; 0: none)
    protected void GiveUpGround(float x, float y, WayReason why, string words, float now, MoveScriptParams P)
    {
        int gx = (int)Math.Round(x), gy = (int)Math.Round(y); var me = NowAt(now);
        bool side = why == WayReason.SideNone || why == WayReason.DarkEnd;
        var ev = side ? WayRing.Of(me, new[] { (gx, gy) }, Way.P.SideRing, true) : new WayEvidence();
        ev.From = me.Body; ev.FromKnown = WayNowAt.BodyKnown(me); ev.FromRoom = me.Room; ev.PlaceRoom = _roomAt != null ? _roomAt(gx, gy) : 0;
        NoteWay(WayPlace.Ground(gx, gy, P.HeadMatchTiles, $"head:{gx},{gy}"), side ? why : WayReason.HeadLost, "", ev, words, now);
    }
    protected float GivenUpFor(float x, float y, float now, MoveScriptParams P, MoveFacts preview = null)
    {
        if (preview != null && preview.PreviewGiveUpHead && NearGiveUpCell(x, y, HeadX, HeadY, P))
            return Math.Max(P.HeadDropSeconds, 0.001f);
        var place = WayPlace.Ground((int)Math.Round(x), (int)Math.Round(y), 0f);
        var v = preview != null
            ? (preview.Way ?? Way).PeekAsk(WayChooser.Code, place, new WayNowAt(preview.WayNow ?? _wayNow, preview.Now))
            : Way.Ask(WayChooser.Code, place, NowAt(now));
        return v.Skip ? Math.Max(v.ReleaseIn, 0.001f) : 0f;
    }

    // reason: why the ground is given up (the failure memory's reason: a failed walk, too long — HeadLost; the side seen with no way
    // on — SideNone; the unseen end — DarkEnd)
    protected void DropHead(string why, float now, bool giveUp, MoveScriptParams P, WayReason reason = WayReason.HeadLost)
    {
        if (!_headOn) return;
        _headOn = false; _headDropWhy = why ?? ""; _dropNote = _headDropWhy; _headTurns = 0;
        // 검수 1-2: a head given up (blocked, not reached) leaves no "direction it went" — the next pick gets no bonus toward it
        if (giveUp) { GiveUpGround(_headX, _headY, reason, _headDropWhy, now, P); _hasLastDir = false; }
        else { _lastDx = _headDx; _lastDy = _headDy; _hasLastDir = _headDx != 0f || _headDy != 0f; }
    }
    bool FindRecentOffDrop(float gx, float gy, float now, MoveScriptParams P, out float prevAge)
    {
        prevAge = -1f;
        if (P.HeadAgainSeconds <= 0f) return false;
        foreach (var d in _offDrops)
            if (now - d.t <= P.HeadAgainSeconds && Tiles(d.x, d.y, gx, gy) <= P.HeadAgainTiles)
                prevAge = Math.Max(prevAge, now - d.t);
        return prevAge >= 0f;
    }

    static bool NearGiveUpCell(float fx, float fy, float gx, float gy, MoveScriptParams P)
        => Tiles((int)Math.Round(fx), (int)Math.Round(fy), (int)Math.Round(gx), (int)Math.Round(gy)) <= P.HeadMatchTiles;

    // 실기 11판 B3 1차 (seg-on-gs1-b3-try1.log 972.8~977.2): in 235 no exit led to (-3,-52) and the head was let go; in 224 the
    // score set the same ground again at once (a plain let-go gives nothing up), and so on 18 times. A head let go plainly
    // (not offered, or no exit on the way measured to where it was) is remembered HeadAgainSeconds; the same ground let go
    // so again within that time is given up. Normal scenes of 9·10·11판 never let one ground go so twice within 20 s (impl-2.md).
    void LetGoOrGiveUp(string what, float now, MoveScriptParams P)
    {
        _offDrops.RemoveAll(d => now - d.t > P.HeadAgainSeconds);
        bool again = FindRecentOffDrop(_headX, _headY, now, P, out float prev);
        string was = again ? $" — {prev:F1}초 전에도 같은 갈래를 이렇게 놓음, {P.HeadDropSeconds:F0}초 뺌" : "";
        if (P.HeadAgainSeconds > 0f) _offDrops.Add((now, _headX, _headY));
        DropHead(what + was, now, again, P);
    }
    void SetHead(MoveRow r, float now, MoveFacts f)
    {
        _headOn = true; _headX = r.FX; _headY = r.FY; _headAt = now; _headTurns = 0; _refX = f.X; _refY = f.Y; _bestLeft = float.MaxValue;
        float dx = r.FX - f.X, dy = r.FY - f.Y, d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d > 0.01f) { _headDx = dx / d; _headDy = dy / d; } else { _headDx = 0f; _headDy = 0f; }
    }

    // cos of the angle between (ax, ay) and (bx, by); 0 for a zero vector
    static float Cos(float ax, float ay, float bx, float by)
    {
        float la = (float)Math.Sqrt(ax * ax + ay * ay), lb = (float)Math.Sqrt(bx * bx + by * by);
        return la < 0.01f || lb < 0.01f ? 0f : (ax * bx + ay * by) / (la * lb);
    }
    static float GateSteps(MoveRow r) => r.GateSteps >= 0 ? r.GateSteps : r.Dist;
    // the steps from the body to the head through this exit: the gate's steps + the gate's walk to the head (measured by
    // the wiring; the straight line from the gate when not)
    // 검수 1-1 (impl-1-review.md 고치면 좋음 1): the gate's way without the space it is offered for when measured (ToHeadOut) —
    // an exit that reaches the head back through that space within HeadDetourTiles no longer ranks before the one that goes on
    float ViaHead(MoveRow r, float hx, float hy) => GateSteps(r) + HeadSteps(r, hx, hy);
    float HeadSteps(MoveRow r, float hx, float hy) => r.ToHeadOut >= 0 ? r.ToHeadOut : r.ToHead >= 0 ? r.ToHead : Tiles(r.X, r.Y, hx, hy);
    // 실기 10판 B3: on the way to the held head — the gate reaches it without coming back through the space the exit is offered
    // for, at most HeadDetourTiles longer than the body's own way there. Not measured (no ToHeadOut, or the body's way not
    // known): on the way, as before.
    static bool OnWay(MoveRow r, MoveFacts f, MoveScriptParams P)
    {
        if (f.HeadWalk < 0 || r.ToHeadOut == -1) return true;
        if (f.RelaxDetourDry) return r.ToHeadOut >= 0;
        return r.ToHeadOut >= 0 && GateSteps(r) + r.ToHeadOut <= f.HeadWalk + P.HeadDetourTiles;
    }

    protected int WalkNewPick<TRow>(IList<TRow> rows, List<int> cands, MoveFacts f, MoveScriptParams P, (float x, float y)? hint, (float x, float y)? dest, out string rule, out string why, bool mutate, out bool extraGiveUp, out float exGx, out float exGy) where TRow : MoveRow
    {
        rule = "R6c-걸어서새곳"; why = "";
        extraGiveUp = false; exGx = 0f; exGy = 0f;
        if (cands.Count == 0) return -1;
        bool cells = false; foreach (int i in cands) if (rows[i].HasFrontier) { cells = true; break; }
        if (!P.HeadKeep || !cells)
        {
            int w = -1; foreach (int i in cands) if (w < 0 || rows[i].Path < rows[w].Path) w = i;
            return w;
        }
        float now = f.Now;
        bool headOn = _headOn; float hx = _headX, hy = _headY;
        bool hasLastDir = _hasLastDir; float lastDx = _lastDx, lastDy = _lastDy;
        if (!mutate && f.PreviewGiveUpHead) { headOn = false; hasLastDir = false; }
        // ---- a head held: arrived, too old, still offered?
        if (headOn && ((!mutate && f.PreviewDropHead) || Tiles(f.X, f.Y, hx, hy) <= P.HeadArriveTiles))
        {
            if (mutate) DropHead($"갈래 끝({_headX:F0},{_headY:F0})에 닿음", now, false, P);
            headOn = false; lastDx = _headDx; lastDy = _headDy; hasLastDir = _headDx != 0f || _headDy != 0f;
        }
        float headAt = mutate ? _headAt : _headAt + f.PreviewHeadHold;
        if (headOn && now - headAt > P.HeadMaxSeconds)
        {
            if (mutate) DropHead($"갈래({_headX:F0},{_headY:F0})를 {now - _headAt:F0}초 따라가도 못 닿음 — {P.HeadDropSeconds:F0}초 뺌", now, true, P);
            headOn = false; hasLastDir = false; extraGiveUp = true; exGx = hx; exGy = hy;
        }
        if (headOn)
        {
            int m = -1; float md = float.MaxValue;
            foreach (int i in cands) { var r = rows[i]; if (!r.HasFrontier) continue; float d = Tiles(r.FX, r.FY, hx, hy); if (d < md) { md = d; m = i; } }
            if (m < 0 || md > P.HeadMatchTiles)
            {
                bool again = FindRecentOffDrop(hx, hy, now, P, out _);
                if (mutate) LetGoOrGiveUp($"갈래({_headX:F0},{_headY:F0})로 가는 출구가 더 없음", now, P);
                headOn = false;
                if (again) { hasLastDir = false; extraGiveUp = true; exGx = hx; exGy = hy; }
                else { lastDx = _headDx; lastDy = _headDy; hasLastDir = _headDx != 0f || _headDy != 0f; }
            }
            else
            {
                bool moved = Tiles(rows[m].FX, rows[m].FY, hx, hy) > P.HeadArriveTiles;
                hx = rows[m].FX; hy = rows[m].FY;
                if (mutate) { _headX = hx; _headY = hy; }
                int best = -1; float bc = float.MaxValue;
                foreach (int i in cands) { if (!OnWay(rows[i], f, P)) continue; float c = ViaHead(rows[i], hx, hy); if (c < bc) { bc = c; best = i; } }
                if (best < 0 && moved)
                {
                    bool again = FindRecentOffDrop(hx, hy, now, P, out _);
                    if (mutate) LetGoOrGiveUp($"갈래({_headX:F0},{_headY:F0})로 이어 가는 출구가 이번 판단에 안 보임 — 갈래 끝이 {md:F0}칸 옮겨 가 옛 자리로 잰 값", now, P);
                    headOn = false;
                    if (again) { hasLastDir = false; extraGiveUp = true; exGx = hx; exGy = hy; }
                    else { lastDx = _headDx; lastDy = _headDy; hasLastDir = _headDx != 0f || _headDy != 0f; }
                }
                else if (best < 0)
                {
                    bool hazardDeferredOnBranch = false;
                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        var rr = rows[ri];
                        if (rr.Kind != "explore" && rr.Kind != "travel_turn") continue;
                        if (!TryGetDefer(rr.ExKey, now, out var hdef) || hdef.Kind != DeferKind.HazardExit) continue;
                        if (!rr.HasFrontier || Tiles(rr.FX, rr.FY, hx, hy) <= P.HeadMatchTiles) { hazardDeferredOnBranch = true; break; }
                    }
                    if (!hazardDeferredOnBranch)
                    {
                        if (mutate)
                        {
                            int back = -1; foreach (int i in cands) if (back < 0 || ViaHead(rows[i], hx, hy) < ViaHead(rows[back], hx, hy)) back = i;
                            var b = rows[back];
                            DropHead($"갈래({_headX:F0},{_headY:F0})로 이어 가는 출구가 빠졌거나 없음 — 남은 출구는 이 공간을 되돌아 지나야 닿음(출구 {b.X:F0},{b.Y:F0}: {GateSteps(b):F0} + {(b.ToHeadOut >= 0 ? b.ToHeadOut + "칸" : "길 없음")}, 몸에서 바로 {f.HeadWalk}칸) — {P.HeadDropSeconds:F0}초 뺌", now, true, P);
                        }
                        headOn = false; hasLastDir = false; extraGiveUp = true; exGx = hx; exGy = hy;
                    }
                }
                else
                {
                    if (mutate)
                    {
                        float dx = _headX - _refX, dy = _headY - _refY, hl = (float)Math.Sqrt(dx * dx + dy * dy);
                        float along = hl > 0.01f ? ((f.X - _refX) * dx + (f.Y - _refY) * dy) / hl : 0f;
                        if (bc < _bestLeft - 1f || along >= P.HeadArriveTiles) { _headAt = now; _refX = f.X; _refY = f.Y; }
                        _bestLeft = Math.Min(_bestLeft, bc);
                        _headTurns++;
                        rule = "R6c-갈래유지";
                        why = $"정한 갈래 끝({_headX:F0},{_headY:F0}, {now - _headAt:F0}초 전 정함)으로 가는 길이 가장 짧은 출구(출구까지 {GateSteps(rows[best]):F0} + 갈래 끝까지 {(rows[best].ToHeadOut >= 0 || rows[best].ToHead >= 0 ? HeadSteps(rows[best], hx, hy).ToString("F0") : $"직선 {Tiles(rows[best].X, rows[best].Y, _headX, _headY):F0}")}칸) — 다른 출구가 조금 가까워 보여도 바꾸지 않음";
                    }
                    return best;
                }
            }
        }
        // ---- no head: score the walk-new exits
        bool res = hint.HasValue; float rx = res ? hint.Value.x : 0f, ry = res ? hint.Value.y : 0f;
        string twoAgo = PreviousExitKey(f, P, readOnly: !mutate);
        int pick = -1; float ps = float.MaxValue; string pwhy = "";
        foreach (int i in cands)
        {
            var r = rows[i];
            float s = r.Path, vis = 0f, dir = 0f, toRes = 0f, back = 0f, gave = 0f, toDest = 0f;
            if (r.Visits > 0) vis = P.VisitTiles * r.Visits;
            if (r.HasFrontier)
            {
                float fx = r.FX - f.X, fy = r.FY - f.Y;
                if (hasLastDir) dir = P.DirTiles * Math.Max(0f, Cos(fx, fy, lastDx, lastDy));
                if (res) toRes = P.ResTiles * Math.Max(0f, Cos(fx, fy, rx - f.X, ry - f.Y));
                if (GaveUpNear(r.FX, r.FY, f, P, readOnly: !mutate) || (!mutate && extraGiveUp && NearGiveUpCell(r.FX, r.FY, exGx, exGy, P))) gave = P.GiveUpTiles;
            }
            if (twoAgo != null && r.ExKey == twoAgo) back = P.BackTiles;
            if (dest.HasValue) toDest = (P is MoveRunParams mp ? mp.DestTiles : 1f) * Tiles(r.HasFrontier ? r.FX : r.X, r.HasFrontier ? r.FY : r.Y, dest.Value.x, dest.Value.y);
            s += vis - dir - toRes + back + gave + toDest;
            if (s < ps)
            {
                ps = s; pick = i;
                if (mutate) pwhy = $"새 곳까지 {r.Path}칸{(vis > 0 ? $" + 다녀간 {r.Visits}번 {vis:F0}" : "")}{(dir > 0 ? $" − 가던 방향 {dir:F0}" : "")}{(toRes > 0 ? $" − 기억한 목표 대상 쪽 {toRes:F0}" : "")}{(back > 0 ? $" + 방금 나온 출구 {back:F0}" : "")}{(gave > 0 ? " + 포기한 갈래 근처" : "")}{(dest.HasValue ? $" + 목적지까지 직선 {toDest:F0}" : "")} = 점수 {s:F0}";
            }
        }
        if (!mutate) return pick;
        var pr = rows[pick]; string before = _dropNote; _dropNote = "";
        bool gaveUpPick = pr.HasFrontier && GaveUpNear(pr.FX, pr.FY, now, P);
        if (pr.HasFrontier && !gaveUpPick && !headOn) SetHead(pr, now, f);
        why = $"출구 {cands.Count}개 가운데 점수가 가장 낮은 것({pwhy}){(gaveUpPick ? " — 포기한 갈래 끝 근처로만 이어져 갈래로 정하지 않음" : pr.HasFrontier ? $" — 갈래 끝({pr.FX:F0},{pr.FY:F0})으로 정하고 닿을 때까지 유지" : "")}{(before != "" ? $" [앞 갈래: {before}]" : "")}";
        return pick;
    }
}
