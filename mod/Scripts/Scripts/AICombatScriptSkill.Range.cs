// CombatScriptSkill — 전투 전종 R 몸 앞당김 (2026-11-23): the straight shot's side step and the oblique approach (전투 전종 설계 개정 2,
// 3.3 'R 곧은 탄'). The step is Core/AICombatRange.cs (a pure step); here the reads into it — the shooter's range state (S/AIRangeRead.cs
// through the sense), the walk map, my walk — the shooter picked, the walk and the lines.
//   - Fight (S/AICombatScriptSkill.cs): over the fighting body's output (a ⑦r fight, the hold, the flight tried again) — the dodge
//     replaces its move and lets go of the primary; while no shot is on, an approach toward the shooter is turned ObliqueDeg off the line
//   - the flight (AICombatScriptSkill.Flee.cs): the dodge comes before the walk and before the ranged walk away (a shot from behind)
// Lines (설계 6.3 'dodge kind='; Tools/combat-script-tally.mjs counts them):
//   COMBAT-SCRIPT dodge kind=range go …    the first frame a dodge walks for a shot (start=early|shot|locked, pick, forced, the gap)
//   COMBAT-SCRIPT dodge kind=range end …   once per shot that was aimed at me or flew within reach of me, after it passed and the hit
//                                         watch (RangeHitWatch) is over: moved, the gap at the shot and at the pass, hit (drop ≥ RangeHitDrop)
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    private const float RangeHitWatch = 0.65f;   // the hit shows on my health within ~0.2 s of the shot reaching me (the hit delay) + margin
    private const int RangeHitDrop = 20;         // a drop this large in the watch is the shot's (a burn tick is 13 [측정])
    private readonly RangeDodgeMemory _rm = new RangeDodgeMemory();
    private Entity _rShooter = Entity.Null; private int _rShotSeen = -1;
    private readonly System.Collections.Generic.Dictionary<Entity, int> _rSeenBy = new System.Collections.Generic.Dictionary<Entity, int>();   // 검수 8 S23: the last shot taken of each shooter
    private RangeDodgeOut _rLast;   // 검수 8 I3: this frame's dodge (Hold, the move) for the arbitration
    // 실기 8e42de5a 결함 2 · 3: my health between calls (a drop is seen even when this frame's hurt flag was taken by another branch), the
    // tracked shot's line and my gap to it over the last frames (the gap at the moment of the hit = the sample one hit delay before the drop)
    private int _rLastHp = -1; private V2 _rFrom, _rDir; private float _rHitGap = -1f, _rHitAt = -1f, _rLastCallAt = -99f, _rEarliest; private string _rSkip = "";
    private readonly float[] _rGapT = new float[32], _rGapV = new float[32]; private int _rGapN;
    private float GapAt(float t)
    {
        float best = -1f, bd = float.MaxValue;
        for (int k = 0; k < Math.Min(_rGapN, _rGapT.Length); k++) { float d = Math.Abs(_rGapT[k] - t); if (d < bd) { bd = d; best = _rGapV[k]; } }
        return best;
    }

    private float RangeHitGap(bool confirmedRec, float recAt, float recMeX, float recMeY, float now)
    {
        if (confirmedRec)
            return Math.Abs(AICombatRange.LineGap(_rFrom, _rDir, new V2(recMeX, recMeY), out _));
        return GapAt(now);
    }
    private bool _rTrack, _rMoved, _rForced, _rHit; private string _rPick = "", _rBody = "", _rStart = ""; private float _rGap0, _rShotAt; private int _rShotN, _rE, _rDrop;
    private bool _rOwed; private float _rOwedUntil, _rPassGap;
    private string _rHitText = ShotTrail.None;   // the shot and me on the frame the hit was seen (ShotTrail)
    private bool _rPre, _rPreForced; private float _rPreAt; private string _rPreStart = "", _rPrePick = "";   // a walk started in a wind-up, for the shot that follows
    private bool _rSaid;
    private readonly System.Collections.Generic.List<LiveProjectile> _rLiveProjs = new System.Collections.Generic.List<LiveProjectile>(8);
    private readonly ProjectileLagTail _rLiveTail = new ProjectileLagTail();
    private RangeLiveOut _rLiveLast;
    private int _rLiveSide;
    private bool _rLastLive;
    private bool _rLiveDodgeOn;
    private bool _rLiveReadOk = true;
    internal bool HasLiveEnemyProjectile => _rLiveLast.Active;
    internal bool LiveProjectileReadOk => _rLiveReadOk;

    // a straight shooter the dodge watches: the record's range shot is straight and the entity's state too (not read yet: the record's word)
    internal static bool Shooter(AICombatSense.Foe f)
        => f != null && f.Kind != null && f.Kind.Known && f.Kind.RangeP != null && f.Kind.RangeP.Straight && (f.RangeStraight || !f.RangeRead);

    // The dodge of this frame (one call a frame). true: the body is the dodge's — `move` (zero: stand, clear of the line until it passed)
    private bool RangeDodge(World server, Entity player, float now, AICombatSense.Reads sense, string body, out float2 move)
    {
        move = float2.zero;
        var P = CombatScriptParams.Default;
        // 결함 2 · 3: the gap sample of this frame, and a drop since the last call (≥ RangeHitDrop: the shot's) while a shot is tracked
        int hpNow = sense.Hp, dropSeen = _rLastHp > 0 && hpNow >= 0 && hpNow < _rLastHp ? _rLastHp - hpNow : 0; _rLastHp = hpNow;
        if (_rTrack || _rOwed)
        {
            var meV = new V2(sense.Me.x, sense.Me.z);
            int k = _rGapN++ % _rGapT.Length; _rGapT[k] = now; _rGapV[k] = Math.Abs(AICombatRange.LineGap(_rFrom, _rDir, meV, out _));
            if (!_rHit)
            {
                bool confirmedRec = _st.ClaimRangeRecHit(_rE, _rShotAt - 0.05f, out long recTick, out float recAt, out float recMeX, out float recMeY);
                if (confirmedRec || (dropSeen > 0 && now >= _rShotAt - 0.05f))
                {
                    int dropForShot = dropSeen > 0 ? dropSeen : Math.Max(0, sense.Drop);
                    bool realHurt = confirmedRec || sense.LastHurtAt >= _rLastCallAt - 1e-4f;
                    bool otherMelee = false;
                    bool otherRecHit = false;
                    if (!confirmedRec)
                    {
                        for (int ri = 0; ri < sense.Measure.FrameRecHits.Count; ri++)
                            if (sense.Measure.FrameRecHits[ri].foeId != _rE) { otherRecHit = true; break; }
                        if (!otherRecHit && sense.Measure.LastHitFoe >= 0 && sense.Measure.LastHitFoe != _rE)
                            otherRecHit = true;
                        foreach (var of in sense.Foes) if (of.E.Index != _rE && of.Dist <= of.Zone + 0.5f && (of.Phase == 2 || of.Phase == 1 && of.PhaseLeft >= 0f && of.PhaseLeft < 0.3f)) otherMelee = true;
                    }
                    int dotTick = sense.ActiveDotTick > 0 ? sense.ActiveDotTick : P.RangedDotTick;
                    if (AICombatRange.ShotHit(dropForShot, realHurt, now - _rShotAt, _rEarliest, otherMelee, sense.DotSeen > 0 || sense.ActiveDotTick > 0, dotTick, RangeHitDrop, out string skip, confirmedShooter: confirmedRec, otherAttacker: otherRecHit))
                    {
                        _rHit = true; _rDrop = dropForShot; _rHitAt = (confirmedRec && recAt >= 0f ? recAt : now) - _rShotAt; _rHitGap = RangeHitGap(confirmedRec, recAt, recMeX, recMeY, now);
                        _rHitText = confirmedRec ? sense.Trail.Kept(_rE, recTick) : sense.Trail.At(now, sense.Me.x, sense.Me.z, _rE, 0L);
                    }
                    else if (dropForShot >= RangeHitDrop && _rSkip == "") _rSkip = skip + dropForShot;   // a large drop left out: why (on the end line)
                }
            }
        }
        _rLastCallAt = now;
        RangeEndLine(now, sense);
        // the shooter: the one whose shot / early walk is under way, else the most urgent — a shot that comes at me, a wind-up aimed at me
        AICombatSense.Foe f = null;
        if (_rShooter != Entity.Null && (_rm.Active || _rm.HasLine && !_rm.Passed)) sense.By.TryGetValue(_rShooter, out f);
        if (f == null)
        {
            float bestT = float.MaxValue;
            foreach (var c in sense.Foes)
            {
                if (!Shooter(c) || c.Dist > c.Kind.RangeP.RangeMax + 3f) continue;
                float t = float.MaxValue;
                if (c.RangePhase == RangePhase.Shot && c.ShotN > 0 && c.ShotN != (_rSeenBy.TryGetValue(c.E, out int seen) ? seen : -1) && c.ShotHasLine)
                {
                    float gap = Math.Abs(AICombatRange.LineGap(new V2(c.ShotFrom.x, c.ShotFrom.y), new V2(c.ShotDir.x, c.ShotDir.y), new V2(sense.Me.x, sense.Me.z), out float along));
                    if (gap < c.Kind.RangeP.Need + c.Kind.RangeP.ReactPad && along > -0.5f) t = 0f;   // 검수 8 I3: only a line that passes within reach of me
                }
                else if (c.RangePhase == RangePhase.Windup && c.RangeAimMe) t = Math.Max(0f, c.RangeLeft);
                if (t < bestT) { bestT = t; f = c; }
            }
            if (f != null && f.E != _rShooter) { _rShooter = f.E; int keep = _rm.ObliqueSide; _rm.Reset(); _rm.ObliqueSide = keep; _rm.ShotN = _rSeenBy.TryGetValue(f.E, out int s0) ? s0 : -1; _rShotSeen = _rm.ShotN; }
        }
        _rLast = default;
        _rLiveLast = default;
        _rLastLive = false;
        _rLiveReadOk = AICombatBossRead.CollectEnemyProjectiles(server, sense.Me, 18f, _rLiveProjs);
        sense.Trail.Frame(now, sense.Tick, sense.TickRate, _rLiveProjs);
        var meV2 = new V2(sense.Me.x, sense.Me.z);
        float hitLagSec = sense.ProjHitLagSec;
        if (_rLiveReadOk) _rLiveTail.Merge(now, hitLagSec, meV2, sense.BodyRadius, _rLiveProjs);
        float walkNow = P.Walk * sense.MySlow;
        float swingLeftNow = SwingRest(server, player);
        CombatGround liveGround = _rLiveProjs.Count > 0 ? GroundNow(server, player, sense, now) : null;

        if (f == null)
        {
            bool hasLiveNoShooter = _rLiveProjs.Count > 0 && AICombatRange.EvaluateLiveProjectiles(meV2, sense.BodyRadius, walkNow, swingLeftNow, liveGround, _rLiveProjs, ref _rLiveSide, out _rLiveLast, hitLagSec: hitLagSec, stepLook: P.StepLook);
            if (hasLiveNoShooter && _rLiveLast.Dodging)
            {
                _rLastLive = true;
                _rLast = new RangeDodgeOut
                {
                    Dodging = true,
                    Hold = _rLiveLast.Hold,
                    MoveX = _rLiveLast.MoveX,
                    MoveY = _rLiveLast.MoveY,
                    Need = _rLiveLast.Need,
                    Gap = _rLiveLast.Gap,
                    ImpactIn = _rLiveLast.ImpactIn,
                    Forced = _rLiveLast.Forced,
                    Pick = _rLiveLast.Pick,
                };
                if (_rLast.Hold || math.lengthsq(new float2(_rLast.MoveX, _rLast.MoveY)) <= 1e-6f) _rLiveDodgeOn = false;
                if (!_rLast.Waits) _st.Dodging = true;
                move = new float2(_rLast.MoveX, _rLast.MoveY);
                return true;
            }
            _rLiveDodgeOn = false;
            return false;
        }
        var R = f.Kind.RangeP;
        bool windup = f.RangePhase == RangePhase.Windup;
        var i = new RangeShotIn
        {
            Now = now, Me = meV2, Shooter = new V2(f.Pos.x, f.Pos.z),
            Phase = f.RangePhase, WindupLeft = f.RangeLeft, AimMe = f.RangeAimMe, Locked = f.RangeLocked, Final = f.RangeFinal,
            LineFrom = windup ? new V2(f.RangeFrom.x, f.RangeFrom.y) : new V2(f.ShotFrom.x, f.ShotFrom.y),
            LineDir = windup ? new V2(f.RangeDir.x, f.RangeDir.y) : new V2(f.ShotDir.x, f.ShotDir.y),
            HasLine = windup ? f.RangeHasLine : f.ShotHasLine,
            ShotN = f.ShotN, ShotAge = Math.Max(0f, now - f.ShotAt),
            Walk = walkNow, Body = sense.BodyRadius, Ground = liveGround ?? GroundNow(server, player, sense, now), SwingLeft = swingLeftNow, HitLagSec = hitLagSec,
        };
        int shotBefore = _rm.ShotN;
        var prevFrom = _rm.From; var prevDir = _rm.Dir; bool prevHadLine = _rm.HasLine;
        var o = AICombatRange.Step(i, _rm, R);
        // Prevent premature table-based Passed while the shooter's live projectile entity is still approaching me.
        if (o.Passed && prevHadLine && AICombatRange.HasLiveProjectileForOwner(meV2, sense.BodyRadius, _rLiveProjs, f.E.Index, hitLagSec))
        {
            _rm.Passed = false;
            _rm.HasLine = true;
            _rm.From = prevFrom;
            _rm.Dir = prevDir;
            o.Passed = false;
            o.Dodging = true;
            o.Hold = true;
        }
        if (_rm.ShotN != shotBefore)
        {
            // a new shot: tracked for its end line; a walk started in its wind-up (early, locked) counts as its dodge
            _rShotSeen = _rm.ShotN; _rSeenBy[f.E] = _rm.ShotN;
            if (_rTrack && !_rOwed) RangeOwe(now, -1f);   // the shot before never passed in view: its line now
            if (_rOwed) { _rOwedUntil = now; RangeEndLine(now, sense); }   // … and one still in its hit watch is written before this one is tracked
            bool pre = _rPre && now - _rPreAt <= R.Tell + 0.5f; _rPre = false;
            _rTrack = true; _rMoved = pre; _rStart = pre ? _rPreStart : ""; _rPick = pre ? _rPrePick : ""; _rForced = pre && _rPreForced;
            _rBody = body; _rGap0 = Math.Abs(_rm.Gap0); _rShotAt = _rm.ShotAt; _rShotN = f.ShotN; _rE = f.E.Index; _rHit = false; _rDrop = 0; _rHitText = ShotTrail.None;
            _rFrom = _rm.From; _rDir = _rm.Dir; _rHitGap = -1f; _rHitAt = -1f; _rGapN = 0; _rSkip = "";
            AICombatRange.LineGap(_rFrom, _rDir, meV2, out float al0);   // 재실기 결함 2: how far along the line I am (its spawn point is _rFrom)
            _rEarliest = AICombatRange.EarliestHit(Math.Max(0f, al0) + R.SpawnAhead, R, sense.BodyRadius);
        }
        if (o.Go)
        {
            string start = o.Early ? "early" : o.Back ? "back" : windup && f.RangeLocked && !f.RangeFinal ? "locked" : "shot";
            if (_rTrack && !_rOwed && !windup) { if (!_rMoved) { _rMoved = true; _rStart = start; _rPick = o.Pick; _rForced = o.Forced; } }
            else { _rPre = true; _rPreAt = now; _rPreStart = start; _rPrePick = o.Pick; _rPreForced = o.Forced; }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT dodge kind=range go fight=#{_st.FightN} e={f.E.Index} {f.Name} #{(windup ? f.ShotN + 1 : f.ShotN)} body={body} start={start} pick={o.Pick} forced={(o.Forced ? 1 : 0)} dist={f.Dist:F2} gap={o.Gap:F2} need={o.Need:F2} impactIn={o.ImpactIn:F2} windupLeft={f.RangeLeft:F2} locked={(f.RangeLocked ? 1 : 0)} walk={i.Walk:F2} hp={sense.Hp}");
            _st.RangeDodges++; if (o.Forced) _st.RangeForced++;
        }
        if (o.Passed && _rTrack && !_rOwed) RangeOwe(now, o.PassGap);
        if (!_rSaid && (o.Go || o.Dodging))
        {
            _rSaid = true;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=range-dodge kind={f.Id} e={f.E.Index} {R.Text()} early={(AICombatRange.Close(f.Dist, R, i.Walk, i.Body) ? 1 : 0)}@{f.Dist:F1} straightState={(f.RangeStraight ? 1 : 0)} locked={(f.RangeLocked ? 1 : 0)} (설계 3.3 R 앞당김)");
        }
        // Live in-flight projectiles take precedence for multi-shot clearance and holding clear until real pass/despawn.
        bool hasCommit = _rm.Active && _rm.HasLine && !_rm.Passed && _rm.Side != 0;
        V2 commitDir = hasCommit ? _rm.Dir : default;
        int commitSide = hasCommit ? _rm.Side : 0;
        bool hasLiveThreat = _rLiveProjs.Count > 0 && AICombatRange.EvaluateLiveProjectiles(meV2, sense.BodyRadius, walkNow, swingLeftNow, liveGround, _rLiveProjs, ref _rLiveSide, out _rLiveLast, commitDir, commitSide, hitLagSec, P.StepLook);
        if (hasLiveThreat && _rLiveLast.Dodging)
        {
            if (!_rLiveLast.Hold)
            {
                _rLastLive = true;
                o.Dodging = true;
                o.Hold = false;
                o.Back = false;
                o.MoveX = _rLiveLast.MoveX;
                o.MoveY = _rLiveLast.MoveY;
                o.Need = _rLiveLast.Need;
                o.Gap = _rLiveLast.Gap;
                o.ImpactIn = _rLiveLast.ImpactIn;
                o.Forced = _rLiveLast.Forced;
                o.Pick = _rLiveLast.Pick;
            }
            else
            {
                _rLiveDodgeOn = false;
                bool shooterLiveHold = f != null && AICombatRange.HasLiveProjectileForOwner(meV2, sense.BodyRadius, _rLiveProjs, f.E.Index, hitLagSec);
                if (!o.Dodging || shooterLiveHold)
                {
                    _rLastLive = true;
                    o.Dodging = true;
                    o.Hold = true;
                    o.Back = false;
                    o.MoveX = 0f;
                    o.MoveY = 0f;
                    o.Need = _rLiveLast.Need;
                    o.Gap = _rLiveLast.Gap;
                    o.ImpactIn = _rLiveLast.ImpactIn;
                }
            }
        }
        else _rLiveDodgeOn = false;
        _rLast = o;
        if (!o.Dodging) return false;
        if (!o.Waits) _st.Dodging = true;   // P2 (I9a): a safety refusal waits for the dodge's end (검수 8 I3: not while only holding clear / keeping off)
        move = new float2(o.MoveX, o.MoveY);
        return true;
    }

    // The dodge of this frame for a body that may come after another one that asked already (RangeDodge itself runs once a frame).
    private bool RangeDodgeOnce(World server, Entity player, float now, AICombatSense.Reads sense, string body, out float2 move)
    {
        if (_rLastCallAt != now) return RangeDodge(server, player, now, sense, body, out move);
        move = new float2(_rLast.MoveX, _rLast.MoveY);
        return _rLast.Dodging;
    }

    private void NoteLiveDodgeUsed(string body, int hp)
    {
        if (_rLiveDodgeOn || !_rLastLive || _rLast.Hold) return;
        _rLiveDodgeOn = true;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT dodge kind=live go fight=#{_st.FightN} count={_rLiveLast.Count} body={body} pick={_rLast.Pick} forced={(_rLast.Forced ? 1 : 0)} gap={AIFmt.F(_rLast.Gap, 2)} need={AIFmt.F(_rLast.Need, 2)} impactIn={AIFmt.F(_rLast.ImpactIn, 2)} hp={hp}");
    }

    // The one rule of a step while a shot comes at me (after this frame's RangeDodge). In its line, so that it has to be walked out of now: only a
    // step that gets me out of it, judged as the shot's own dodge is. Clear of it already: no step into it until it has passed. backToo: the
    // distance kept from a shooter that still winds up is kept too. _rMet: who shot what it leaves me in or walks me into (entity index, -1 not known).
    private readonly List<int> _rMet = new List<int>();
    private bool ShotLets(World server, Entity player, AICombatSense.Reads sense, float now, float2 move, bool backToo = true)
    {
        _rMet.Clear();
        float walk = RealWalkNow(server, player, sense, now);
        bool walksOut = _rLast.Dodging && !_rLast.Waits && (_rLastLive || _rm.HasLine) && _rLast.MoveX * _rLast.MoveX + _rLast.MoveY * _rLast.MoveY > 1e-6f;
        if (!walksOut) return RangeKeepsClear(sense, move, backToo, walk, _rMet);
        var me = new V2(sense.Me.x, sense.Me.z); var way = new V2(move.x, move.y);
        var g = GroundNow(server, player, sense, now);
        if (_rLastLive) return AICombatRange.LiveWalksOut(me, way, sense.BodyRadius, walk, g, _rLiveProjs, _rLiveLast, _rMet, sense.ProjHitLagSec, CombatScriptParams.Default.StepLook);
        bool outOf = AICombatRange.WalksOut(me, way, _rm.From, _rm.Dir, _rLast.Need, g, walk, Math.Max(0f, _rLast.ImpactIn));
        if (!outOf) _rMet.Add(_rShooter.Index);
        return RangeKeepsClear(sense, move, true, walk, _rMet) && outOf;
    }

    // What the shots take on a step: nothing on one ShotLets lets me take, else the largest one hit (its burn too) among those of the shots it
    // leaves me in or walks me into. One that is not reckoned weighs more than any other attack.
    private const int ShotHitUnread = 9999;
    private int ShotCost(World server, Entity player, AICombatSense.Reads sense, float now, float2 move, bool backToo = true)
    {
        if (ShotLets(server, player, sense, now, move, backToo)) return 0;
        int most = 0;
        foreach (int owner in _rMet) most = Math.Max(most, ShotHitOf(server, player, sense, now, owner));
        return most > 0 ? most : ShotHitUnread;
    }

    // One hit of a shot by who shot it, looked up once a frame.
    private readonly Dictionary<int, int> _rOwnerHit = new Dictionary<int, int>(); private float _rOwnerHitAt = -99f;
    private int ShotHitOf(World server, Entity player, AICombatSense.Reads sense, float now, int owner)
    {
        if (_rOwnerHitAt != now) { _rOwnerHitAt = now; _rOwnerHit.Clear(); }
        if (_rOwnerHit.TryGetValue(owner, out int hit)) return hit;
        foreach (var f in sense.Foes) if (f.E.Index == owner) { hit = OneHitOf(server, player, f, now, burn: true); break; }
        return _rOwnerHit[owner] = hit > 0 ? hit : ShotHitUnread;
    }

    // My real walk speed now (AICombatSense.RealWalk; not read: the walk by my slow alone), read once a frame.
    private float _walkNow, _walkNowAt = -99f;
    private float RealWalkNow(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        if (_walkNowAt == now) return _walkNow;
        _walkNowAt = now;
        float walk = AICombatSense.RealWalk(server, player);
        return _walkNow = walk >= 0f ? walk : CombatScriptParams.Default.Walk * sense.MySlow;
    }

    // 검수 8 I3: holding clear of a line — does a walk along the move keep me out of it (true with no line held). walk: my speed (below 0: by my
    // slow alone); met: who shot each line it does not keep me out of is added
    private bool RangeKeepsClear(AICombatSense.Reads sense, float2 move, bool backToo = true, float walk = -1f, List<int> met = null)
    {
        float walkNow = walk >= 0f ? walk : CombatScriptParams.Default.Walk * sense.MySlow;
        bool clear = _rLiveProjs.Count == 0 || AICombatRange.LiveKeepsClear(new V2(sense.Me.x, sense.Me.z), new V2(move.x, move.y), walkNow, sense.BodyRadius, _rLiveProjs, AICombatRange.HoldLook, met, sense.ProjHitLagSec);
        if (!clear && met == null || _rLastLive || _rLast.Back && !backToo) return clear;
        bool line = !_rLast.Dodging || !_rLast.Waits
           || (_rLast.Back ? math.lengthsq(move) < 1e-8f || math.distance(sense.Me.xz + math.normalize(move) * (walkNow * AICombatRange.HoldLook), new float2(_rm.ShooterAt.x, _rm.ShooterAt.y)) >= _rLast.BackDist   // 결함 1: keeping off a wind-up
           : AICombatRange.KeepsClear(new V2(sense.Me.x, sense.Me.z), new V2(move.x, move.y), walkNow, _rm.From, _rm.Dir, _rLast.Need, AICombatRange.HoldLook));
        if (!line && met != null) met.Add(_rShooter.Index);
        return clear && line;
    }

    // 검수 9 S29: my swing's rest (0 none / not read)
    private static float SwingRest(World server, Entity player) { try { AIMotion.Swing(server, player, out float left, out _, out _); return Math.Max(0f, left); } catch { return 0f; } }
    // 검수 9 I4: the melee target's hit — seconds to it while its wind-up runs (-1 none / not read), and its reach
    private static float MeleeIn(AICombatSense.Foe t) => t != null && t.Phase == 1 && t.PhaseLeft >= 0f ? t.PhaseLeft + CombatScriptParams.Default.VictimHitDelay : -1f;

    private void RangeOwe(float now, float passGap) { _rOwed = true; _rOwedUntil = now + RangeHitWatch; _rPassGap = passGap; }
    internal void FlushRangeNow(float now) => RangeFlush(now);

    // the skill ends: a shot still tracked (or its hit watch) writes its end line now
    private void RangeFlush(float now)
    {
        if (_rTrack || _rOwed)
        {
            var sense = AICombatSense.Cur;
            if (!_rHit && _st.ClaimRangeRecHit(_rE, _rShotAt - 0.05f, out long recTick, out float recAt, out float recMeX, out float recMeY))
            {
                _rHit = true;
                _rHitText = sense != null ? sense.Trail.Kept(_rE, recTick) : ShotTrail.None;
                _rDrop = sense != null ? Math.Max(0, sense.Drop) : 0;
                _rHitAt = (recAt >= 0f ? recAt : now) - _rShotAt;
                _rHitGap = RangeHitGap(true, recAt, recMeX, recMeY, now);
            }
            if (!_rOwed) { _rOwed = true; _rPassGap = -1f; }
            _rOwedUntil = now;
            RangeEndLine(now, sense);
        }
        var flushSense = AICombatSense.Cur;
        int flushHp = flushSense != null ? flushSense.Hp : -1;
        _st.FlushPendingRangeRecHits((foeId, recTick) =>
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT dodge kind=range end fight=#{_st.FightN} e={foeId} #0 body=untracked moved=0 start=untracked pick=- forced=0 gap0=- gap=- hit=1 drop=0 hitGap=- hitAt=- earliest=- {(flushSense != null ? flushSense.Trail.Kept(foeId, recTick) : ShotTrail.None)} hp={flushHp} (shots {_st.RangeShots}, hits {_st.RangeHits})"));
        _rLiveTail.Clear();
    }

    // the end line once the hit watch after the pass is over (a hit in the watch is counted on the way)
    private void RangeEndLine(float now, AICombatSense.Reads sense)
    {
        if (!_rOwed) return;
        if (now < _rOwedUntil) return;
        _rOwed = false; _rTrack = false;
        if (_rHit) _st.RangeHits++;
        _st.RangeShots++;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT dodge kind=range end fight=#{_st.FightN} e={_rE} #{_rShotN} body={_rBody} moved={(_rMoved ? 1 : 0)} start={(_rStart == "" ? "-" : _rStart)} pick={(_rPick == "" ? "-" : _rPick)} forced={(_rForced ? 1 : 0)} gap0={_rGap0:F2} gap={(_rPassGap >= 0f ? _rPassGap.ToString("F2") : "-")} hit={(_rHit ? 1 : 0)} drop={_rDrop} hitGap={(_rHitGap >= 0f ? _rHitGap.ToString("F2") : "-")} hitAt={(_rHitAt >= 0f ? _rHitAt.ToString("F2") : "-")} earliest={_rEarliest:F2}{(_rSkip != "" ? " dropLeftOut=" + _rSkip : "")}{(_rHit ? " " + _rHitText : "")} hp={sense.Hp} (shots {_st.RangeShots}, hits {_st.RangeHits})");
    }

    // over the fighting body's output (a ⑦r fight, the hold, the flight tried again): the dodge, else the oblique approach toward a shooter
    private void RangeOver(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, ref CombatBodyOut o, string body)
    {
        if (RangeDodge(server, player, now, sense, body, out _))
        {
            // When this frame's dodge/hold came from live in-flight projectiles, arbitrate directly against _rLiveProjs (never stale _rm).
            if (_rLastLive)
            {
                if (o.State == CombatBodyState.Dodge)
                {
                    if (_rLast.Hold && !RangeKeepsClear(sense, new float2(o.MoveX, o.MoveY)))
                    {
                        float meleeIn = MeleeIn(target);
                        if (meleeIn >= 0f && meleeIn - Math.Max(0f, _rLast.ImpactIn) - AICombatRange.PassWait >= AICombatRange.MeleeOutSeconds)
                        {
                            o.MoveX = 0f; o.MoveY = 0f;
                        }
                    }
                    return;
                }
                if (!_rLast.Hold)
                {
                    NoteLiveDodgeUsed(body, sense.Hp);
                    o.MoveX = _rLast.MoveX; o.MoveY = _rLast.MoveY; o.Primary = false;
                    if (_rLast.MoveX * _rLast.MoveX + _rLast.MoveY * _rLast.MoveY > 1e-8f) { o.FaceX = _rLast.MoveX; o.FaceY = _rLast.MoveY; }
                    return;
                }
                if (!RangeKeepsClear(sense, new float2(o.MoveX, o.MoveY))) { o.MoveX = 0f; o.MoveY = 0f; }
                return;
            }
            // 검수 8 I3: one input of the body and the shot's dodge (Core AICombatRange.Arbitrate) — the melee body's own dodge first, the body's
            // walk and swing on while they keep me clear of the line
            var pick = AICombatRange.Arbitrate(_rLast, _rm, new V2(sense.Me.x, sense.Me.z), CombatScriptParams.Default.Walk * sense.MySlow, o.State == CombatBodyState.Dodge, new V2(o.MoveX, o.MoveY), o.Primary,
                target != null, target != null ? new V2(target.Pos.x, target.Pos.z) : new V2(0f, 0f), out V2 mv, out bool prim, MeleeIn(target), target != null ? target.Zone : 0f, GroundNow(server, player, sense, now));
            if (_rLast.Go && pick == AICombatRange.OverPick.Range) { _turn = 0; StopWalk(); }   // 검수 8 S25: a turn left from an earlier walk does not bend the side step
            o.MoveX = mv.x; o.MoveY = mv.y; o.Primary = prim;
            if ((pick == AICombatRange.OverPick.Range || pick == AICombatRange.OverPick.Slide) && mv.Len > 1e-4f) { o.FaceX = mv.x; o.FaceY = mv.y; }
            return;
        }
        if (target == null || !Shooter(target) || body != "fight") return;
        float mx = o.MoveX, my = o.MoveY;
        if (mx * mx + my * my < 1e-6f) return;
        float tx = target.Pos.x - sense.Me.x, tz = target.Pos.z - sense.Me.z, tl = math.sqrt(tx * tx + tz * tz);
        if (tl < 1e-4f || (mx * tx + my * tz) / (tl * math.sqrt(mx * mx + my * my)) < 0.7f) return;   // only a walk toward it
        var w = AICombatRange.Oblique(new V2(sense.Me.x, sense.Me.z), new V2(target.Pos.x, target.Pos.z), _rm.ObliqueSide, GroundNow(server, player, sense, now), target.Kind.RangeP, CombatScriptParams.Default.StepLook, out int side);
        _rm.ObliqueSide = side;
        o.MoveX = w.x; o.MoveY = w.y;
    }

    // Re-checks the final walked move against an active range Hold so Walk/WalkToAttack turns cannot step back into the shot line.
    private void GuardFinalRangeHold(AICombatSense.Reads sense, AICombatSense.Foe target, bool bodyDodging, ref float2 move)
    {
        if (!_rLast.Dodging || !_rLast.Hold || math.lengthsq(move) <= 1e-6f) return;
        if (RangeKeepsClear(sense, move)) return;
        if (bodyDodging)
        {
            float meleeIn = MeleeIn(target);
            if (meleeIn < 0f || meleeIn - Math.Max(0f, _rLast.ImpactIn) - AICombatRange.PassWait < AICombatRange.MeleeOutSeconds)
                return;
        }
        move = float2.zero;
        StopWalk();
    }

    // Updates live projectile/tail state and applies lateral dodge or Hold re-entry guard for jump/charge 1:1 bodies.
    private void ApplyLiveRangeOverFinal(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, string body, bool primaryDodging, ref BodyInput bi)
    {
        if (!RangeDodgeOnce(server, player, now, sense, body, out float2 rMove)) return;
        if (!_rLast.Waits && math.lengthsq(rMove) > 1e-6f)
        {
            if (!primaryDodging || target == null || math.dot(rMove, sense.Me.xz - target.Pos.xz) >= 0f)
            {
                NoteLiveDodgeUsed(body, sense.Hp);
                bi.move = Walk(server, player, sense, rMove, now, 3);
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                bi.primary = false;
            }
            return;
        }
        if (_rLast.Hold && !primaryDodging && math.lengthsq(bi.move) > 1e-6f && !RangeKeepsClear(sense, bi.move))
        {
            bi.move = float2.zero;
            StopWalk();
        }
    }
}
